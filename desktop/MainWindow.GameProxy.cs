using System.Net;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MinecraftSessionTool;

public partial class MainWindow
{
    private sealed record ClientRoute(string Label, WebProxy? Proxy, string? SavedId = null)
    {
        public override string ToString() => Label;
    }
    private sealed record AppliedClientProxy(string SavedId, string Label);

    private readonly Dictionary<(int ProcessId, DateTime StartedAtUtc), AppliedClientProxy> appliedClientProxies = new();
    private CancellationTokenSource? gameProxyOperation;
    private string? gameProxyJdk;

    internal void ShowGameProxyPreview()
    {
        GameProxyClientBox.ItemsSource = new[]
        {
            new ProxyGameClient(12701, DateTime.UtcNow, "Prism", "SamplePlayer 26.2"),
            new ProxyGameClient(12702, DateTime.UtcNow, "Prism", "DemoPlayer 1.21.11")
        };
        GameProxyClientBox.SelectedIndex = 0;
        var example = new ClientRoute("SOCKS5 · 192.0.2.2:1080", new WebProxy("socks5://192.0.2.2:1080"));
        GameProxyRouteChoices.IsVisible = false;
        GameProxyRouteSummary.IsVisible = true;
        GameProxyRouteSummary.Text = example.Label;
        GameProxyRouteBox.ItemsSource = new[] { example };
        GameProxyRouteBox.SelectedIndex = 0;
        GameProxyApplyButton.IsEnabled = true;
        GameProxyStatusText.Text = "Proxy sẽ dùng khi vào máy chủ tiếp theo.";
    }

    private async void OpenGameProxy_Click(object sender, RoutedEventArgs e) => await OpenGameProxyAsync();

    private async Task OpenGameProxyAsync(SavedProxy? fromCard = null)
    {
        var routes = new List<ClientRoute> { new("Kết nối trực tiếp (gỡ proxy)", null) };
        foreach (var saved in proxies)
        {
            if (ProxyStore.CreateWebProxy(saved.Address) is not WebProxy { Address.Scheme: "socks5" } socks) continue;
            var uri = socks.Address!;
            string host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.IdnHost}]" : uri.IdnHost;
            routes.Add(new ClientRoute($"SOCKS5 · {host}:{uri.Port}", socks, saved.Id));
        }
        GameProxyClientBox.ItemsSource = Array.Empty<ProxyGameClient>();
        GameProxyRouteBox.ItemsSource = routes;
        var choice = fromCard == null
            ? (selectedProxyIds.Count == 1 ? routes.FirstOrDefault(route => route.SavedId != null && selectedProxyIds.Contains(route.SavedId)) : null)
            : routes.FirstOrDefault(route => route.SavedId == fromCard.Id);
        if (fromCard != null && choice == null)
        {
            ShowNotice("Chỉ có thể gắn proxy SOCKS5 còn trong thư viện.", error: true);
            return;
        }
        GameProxyRouteBox.SelectedItem = choice;
        GameProxyRouteChoices.IsVisible = fromCard == null;
        GameProxyRouteSummary.IsVisible = fromCard != null;
        GameProxyRouteSummary.Text = choice?.Label;
        GameProxyOverlay.IsVisible = true;
        GameProxyCloseButton.Focus();
        await ScanGameProxyClientsAsync();
    }

    private void CloseGameProxy_Click(object? sender, RoutedEventArgs e)
    {
        if (gameProxyOperation != null) return;
        GameProxyOverlay.IsVisible = false;
        ProxyGameOpenButton.Focus();
    }

    private async void ScanGameProxy_Click(object sender, RoutedEventArgs e) => await ScanGameProxyClientsAsync();

    private async Task ScanGameProxyClientsAsync()
    {
        if (gameProxyOperation != null) return;
        GameProxyStatusText.Text = "Đang tìm Minecraft Java…";
        if (!GameInjector.ProxyAgentAvailable)
        {
            GameProxyStatusText.Text = "Bản app này thiếu agent định tuyến.";
            UpdateGameProxyButtons();
            return;
        }
        gameProxyJdk = GameInjector.FindJdkBin();
        if (gameProxyJdk == null)
        {
            GameProxyStatusText.Text = "Chưa tìm thấy JDK có java và jps. Hãy cài JDK rồi quét lại.";
            UpdateGameProxyButtons();
            return;
        }

        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        gameProxyOperation = source;
        var previous = GameProxyClientBox.SelectedItem as ProxyGameClient;
        GameProxyClientBox.ItemsSource = Array.Empty<ProxyGameClient>();
        UpdateGameProxyButtons();
        try
        {
            var clients = await GameInjector.FindProxyClientsAsync(gameProxyJdk, source.Token);
            var running = clients.Select(client => client.Identity).ToHashSet();
            bool removed = false;
            foreach (var old in appliedClientProxies.Keys.Where(client => !running.Contains(client)).ToArray())
                removed |= appliedClientProxies.Remove(old);
            if (removed) RenderProxyPage();
            GameProxyClientBox.ItemsSource = clients;
            if (clients.Count == 1) GameProxyClientBox.SelectedIndex = 0;
            else GameProxyClientBox.SelectedItem = clients.FirstOrDefault(client => client.Identity == previous?.Identity);
            GameProxyStatusText.Text = clients.Count == 0
                ? "Chưa tìm thấy Minecraft đang chạy. Mở Minecraft Java rồi bấm Quét lại."
                : GameProxyRouteSummary.IsVisible
                    ? "Proxy sẽ dùng khi vào máy chủ tiếp theo."
                    : "Chọn client và đường mạng. Kết nối server tiếp theo sẽ dùng cấu hình này.";
        }
        catch (OperationCanceledException) { GameProxyStatusText.Text = "Quét client quá thời gian chờ."; }
        catch (Exception) { GameProxyStatusText.Text = "Không quét được client. Kiểm tra JDK và thử lại."; }
        finally
        {
            gameProxyOperation = null;
            UpdateGameProxyButtons();
        }
    }

    private async void ApplyGameProxy_Click(object sender, RoutedEventArgs e)
    {
        if (gameProxyOperation != null || gameProxyJdk == null || GameProxyClientBox.SelectedItem is not ProxyGameClient client ||
            GameProxyRouteBox.SelectedItem is not ClientRoute route) return;

        using var source = new CancellationTokenSource();
        gameProxyOperation = source;
        UpdateGameProxyButtons();
        GameProxyStatusText.Text = "Đang kiểm tra màn hình chờ và áp dụng…";
        try
        {
            var result = await GameInjector.SetClientProxyAsync(gameProxyJdk, client, route.Proxy, source.Token);
            GameProxyStatusText.Text = result.Log;
            if (result.Ok)
            {
                if (route.SavedId is { } id) appliedClientProxies[client.Identity] = new(id, route.Label);
                else appliedClientProxies.Remove(client.Identity);
                RenderProxyPage();
                ShowNotice(route.Proxy == null ? $"Đã gỡ proxy khỏi client {client.ProcessId}."
                    : $"Đã gắn proxy cho client {client.ProcessId}. Vào Multiplayer để dùng kết nối mới.", success: true);
            }
        }
        catch (OperationCanceledException) { GameProxyStatusText.Text = "Client chưa trả kết quả. Quay lại menu rồi thử lại."; }
        catch (Exception) { GameProxyStatusText.Text = "Không áp dụng được. Kiểm tra client Minecraft và JDK rồi thử lại."; }
        finally
        {
            gameProxyOperation = null;
            UpdateGameProxyButtons();
        }
    }

    private void GameProxySelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (GameProxyApplyButton != null) UpdateGameProxyButtons();
    }

    private void UpdateGameProxyButtons()
    {
        bool idle = gameProxyOperation == null;
        GameProxyApplyButton.IsEnabled = idle && gameProxyJdk != null &&
            GameProxyClientBox.SelectedItem is ProxyGameClient && GameProxyRouteBox.SelectedItem is ClientRoute;
        GameProxyApplyButton.Content = GameProxyRouteBox.SelectedItem is ClientRoute { Proxy: null } ? "Gỡ proxy" : "Gắn proxy";
        GameProxyScanButton.IsEnabled = GameProxyCloseButton.IsEnabled = idle;
        GameProxyClientBox.IsEnabled = idle && GameProxyClientBox.ItemCount > 0;
        GameProxyRouteBox.IsEnabled = idle && GameProxyRouteBox.ItemCount > 0;
        bool hasApplied = GameProxyClientBox.SelectedItem is ProxyGameClient client &&
            appliedClientProxies.TryGetValue(client.Identity, out _);
        GameProxyAppliedInfo.IsVisible = hasApplied;
        GameProxyAppliedInfo.Text = GameProxyClientBox.SelectedItem is ProxyGameClient chosen &&
            appliedClientProxies.TryGetValue(chosen.Identity, out var applied)
            ? $"Đã gắn: {applied.Label} · Dùng cho kết nối server mới"
            : null;
    }

    private IReadOnlyList<int> ClientsWithProxy(string savedId) => appliedClientProxies
        .Where(pair => pair.Value.SavedId == savedId).Select(pair => pair.Key.ProcessId).ToArray();
}
