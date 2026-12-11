using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace MinecraftSessionTool;

// Avalonia port of src/MainWindow.xaml.cs so Windows and Linux share one identical interface.
public partial class MainWindow : Window
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly HttpClient AvatarClient = CreateAvatarClient();
    private static readonly Dictionary<string, Task<Bitmap?>> AvatarCache = new();
    private LinuxRelease? linuxRelease;
    private static readonly string CurrentVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.1";
    private string? updateUrl;
    private bool isUpdatePreview;
    private int versionEggClicks;
    private long versionEggLastClick;
    private string? latestAvailableVersion;
    private AppRelease? availableRelease;
    private CancellationTokenSource? updateCancellation;
    private bool updateInProgress;
    private bool updaterRestarting;
    private bool closeAfterUpdateCancel;
    internal string? StartupUpdateMessage { get; set; }

    private List<SavedAccount> accounts = new();
    private SavedAccount? gameAccount;

    private List<SavedProxy> proxies = new();
    private readonly HashSet<string> checkingProxyIds = new();
    private readonly SessionActivityLog activityLog;
    private CancellationTokenSource? proxyTestCts;
    private bool isTestingProxies;

    private CancellationTokenSource? cancellation;
    private bool busy;
    private bool importingFiles;
    private string? batchProgressPrefix;
    private bool closeAfterCancellation;
    private TaskCompletionSource<bool>? pendingConfirmation;

    public MainWindow() : this(null, null, true) { }

    internal MainWindow(string? initialFile, SessionActivityLog? injectedLog = null, bool checkForUpdates = true)
    {
        activityLog = injectedLog ?? new SessionActivityLog();
        InitializeComponent();
        TitleVersionText.Text = "v" + CurrentVersion;
        AuthorVersionText.Text = $"v{CurrentVersion}  ·  AGPL-3.0";
        if (Screens.Primary is { } screen)
        {
            var workArea = screen.WorkingArea.Size.ToSize(screen.Scaling);
            MinWidth = Math.Min(MinWidth, Math.Max(320, workArea.Width - 24));
            MinHeight = Math.Min(MinHeight, Math.Max(320, workArea.Height - 24));
            Width = Math.Min(Width, workArea.Width - 24);
            Height = Math.Min(Height, workArea.Height - 24);
        }
        WireWindowEvents();
        UpdateSharedToolbar();
        foreach (var entry in activityLog.Entries) AppendLogEntry(entry);
        AddLog(ActivityEvent.AppStarted);

        bool initialLoaded = false;
        Loaded += async (_, _) =>
        {
            if (checkForUpdates) _ = CheckForUpdatesAsync();
            if (StartupUpdateMessage != null) ShowNotice(StartupUpdateMessage);
            ReloadAccountsList();
            ReloadProxyList();

            if (initialLoaded) return;
            initialLoaded = true;

            if (!string.IsNullOrWhiteSpace(initialFile) && File.Exists(initialFile))
            {
                await ImportFileAsync(initialFile);
            }
            else
            {
                var adjacent = Path.Combine(AppContext.BaseDirectory, "cookies.txt");
                if (File.Exists(adjacent) && accounts.Count == 0)
                {
                    await ImportFileAsync(adjacent);
                }
            }
        };
    }

    private static IBrush Brush(string resourceKey) => DesktopApp.ThemeBrush(resourceKey);

    private void WireWindowEvents()
    {
        Closed += (_, _) => noticeTimer.Stop();
        Closed += (_, _) => gameProxyOperation?.Cancel();
        // The title bar is ours on every OS: drag it like a native one, keep its buttons clickable.
        WindowDecorationProperties.SetElementRole(TitleBar, WindowDecorationsElementRole.TitleBar);
        WindowDecorationProperties.SetElementRole(NavigationBar, WindowDecorationsElementRole.TitleBar);
        WindowDecorationProperties.SetElementRole(NavCookieBtn, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(NavProxyBtn, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(NavLogsBtn, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(SearchBox, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(GalleryFilterToggle, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(OpenFolderButton, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(AuthorButton, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(CaptionButtons, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(UpdateBadge, WindowDecorationsElementRole.User);
        WindowDecorationProperties.SetElementRole(VersionEggTarget, WindowDecorationsElementRole.User);
        VersionEggTarget.PointerPressed += VersionEgg_Click;
        // If a platform refuses client-side decorations (e.g. some X11 window managers, WSLg), bring
        // the native frame back; otherwise BorderOnly would leave no way to move or close the window.
        void SyncChrome()
        {
            bool extended = IsExtendedIntoWindowDecorations;
            CaptionButtons.IsVisible = extended;
            if (!extended && WindowDecorations != WindowDecorations.Full) WindowDecorations = WindowDecorations.Full;
        }
        PropertyChanged += (_, e) => { if (e.Property == IsExtendedIntoWindowDecorationsProperty) SyncChrome(); };
        Opened += (_, _) => SyncChrome();

        Closing += Window_Closing;
        LayoutRoot.SizeChanged += LayoutRoot_SizeChanged;
        AccountsListContainer.SizeChanged += (_, e) =>
            UpdateGalleryColumns(e.NewSize.Width);
        AddHandler(KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, Window_DragOver);
        AddHandler(DragDrop.DragLeaveEvent, Window_DragLeave);
        AddHandler(DragDrop.DropEvent, Window_Drop);
    }

    private static HttpClient CreateAvatarClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MinecraftAccountManager/1.0");
        return client;
    }

    // Avalonia has no URL image source; fetch avatars once and reuse them.
    private static Task<Bitmap?> LoadAvatarAsync(string id, int size)
    {
        if (AppContext.GetData("MinecraftAccountManager.PreviewDirectory") != null)
            return Task.FromResult<Bitmap?>(null);
        var url = $"https://mc-heads.net/avatar/{Uri.EscapeDataString(id)}/{size}";
        lock (AvatarCache)
        {
            if (AvatarCache.TryGetValue(url, out var cached)) return cached;
            var task = FetchAvatarAsync(url);
            AvatarCache[url] = task;
            // Failed downloads are forgotten so the next render can retry.
            _ = task.ContinueWith(done =>
            {
                if (done.Result != null) return;
                lock (AvatarCache)
                    if (AvatarCache.TryGetValue(url, out var current) && current == done) AvatarCache.Remove(url);
            }, TaskScheduler.Default);
            return task;
        }
    }

    private static async Task<Bitmap?> FetchAvatarAsync(string url)
    {
        try
        {
            var bytes = await AvatarClient.GetByteArrayAsync(url);
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static void OpenExternal(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    #region Update Checker
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var release = await AppUpdater.CheckAsync(CurrentVersion, timeout.Token);
            if (release == null) return;
            if (OperatingSystem.IsLinux())
            {
                // If there is no matching Linux package, the badge still links to the release page.
                try { linuxRelease = await CheckLinuxReleaseAsync(timeout.Token); }
                catch (Exception ex) { linuxRelease = null; LogError(ActivityEvent.UpdateFailed, ex); }
            }
            availableRelease = release;
            latestAvailableVersion = release.Tag;
            updateUrl = release.PageUrl;
            if (!isUpdatePreview)
            {
                UpdateBadgeText.Text = $"Cập nhật v{release.Tag}";
                UpdateBadge.IsVisible = true;
                AddLog(ActivityEvent.UpdateAvailable);
            }
        }
        catch (Exception ex) { LogError(ActivityEvent.UpdateFailed, ex); }
    }

    private static async Task<LinuxRelease?> CheckLinuxReleaseAsync(CancellationToken token)
    {
        if (LinuxPackageUpdater.DetectFormat() is not { } format) return null;
        using var client = AppUpdater.CreateClient();
        var json = await client.GetStringAsync("https://api.github.com/repos/GauCandy/Minecraft_Acccout_Manager/releases/latest", token);
        return LinuxPackageUpdater.Parse(json, Version.Parse(CurrentVersion), format);
    }

    private bool HasInstaller => OperatingSystem.IsLinux() ? linuxRelease != null : availableRelease?.Asset != null;
    private long InstallerSize => OperatingSystem.IsLinux() ? linuxRelease?.Size ?? 0 : availableRelease?.Asset?.Size ?? 0;

    private void UpdateBadge_Click(object sender, RoutedEventArgs e)
    {
        if (!isUpdatePreview && availableRelease == null) return;
        var sample = NextPreviewVersion();
        UpdateVersionText.Text = $"v{CurrentVersion}  →  v{(isUpdatePreview ? sample : availableRelease!.Tag)}";
        UpdatePreviewLabel.IsVisible = isUpdatePreview;
        UpdateDescription.Text = isUpdatePreview
            ? "Đây là bản xem thử. Bạn có thể chạy mô phỏng để xem tiến trình; app không tải hay thay file thật."
            : OperatingSystem.IsLinux() ? "App tải bộ cài để bạn cập nhật bằng trình quản lý gói. Dữ liệu đã lưu được giữ nguyên."
            : "App sẽ tải bản mới, tự thay phiên bản hiện tại và mở lại. Cookie và proxy đã lưu của bạn được giữ nguyên.";
        UpdateNotesText.Text = isUpdatePreview
            ? "• Giao diện thông báo mới, rõ ràng hơn\n• Tải và cài bản mới ngay trong ứng dụng\n• Đây là nội dung minh họa, không phải bản phát hành thật."
            : string.IsNullOrWhiteSpace(availableRelease!.Notes) ? "Tác giả chưa thêm ghi chú cho bản phát hành này." : availableRelease.Notes;
        UpdateDownloadBar.IsVisible = false;
        UpdateDownloadBar.Value = 0;
        UpdateDownloadText.Text = isUpdatePreview ? "Xem trước toàn bộ thao tác mà không khởi động lại app."
            : HasInstaller ? $"Dung lượng tải: {InstallerSize / 1048576d:0.#} MB." + (linuxRelease?.Format switch
            {
                LinuxPackageFormat.Arch => " Cài gói bằng pacman sau khi tải xong.",
                LinuxPackageFormat.Debian => " Bộ cài .deb sẽ mở sau khi kiểm tra SHA256.",
                _ => " App mở lại khi cập nhật xong."
            })
            : "Bản này chưa có gói cập nhật tự động phù hợp. Bạn có thể mở trang GitHub để tải thủ công.";
        InstallUpdateButton.Content = isUpdatePreview ? "Chạy thử cập nhật" : !HasInstaller ? "Mở trang tải về" : OperatingSystem.IsLinux() ? "Tải bộ cài" : "Cập nhật và mở lại";
        InstallUpdateButton.IsEnabled = true;
        UpdateLaterButton.Content = "Để sau";
        UpdateLaterButton.IsEnabled = true;
        UpdateOverlay.IsVisible = true;
        InstallUpdateButton.Focus();
    }

    private static string NextPreviewVersion()
    {
        var current = Version.Parse(CurrentVersion);
        return new Version(current.Major, current.Minor, Math.Max(0, current.Build) + 1).ToString();
    }

    private void UpdateLater_Click(object sender, RoutedEventArgs e)
    {
        if (updateInProgress) { updateCancellation?.Cancel(); return; }
        UpdateOverlay.IsVisible = false;
        UpdateBadge.Focus();
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (updateInProgress) return;
        if (busy || importingFiles || isTestingProxies || checkingProxyIds.Count != 0)
        {
            UpdateDownloadText.Text = "App đang xử lý cookie hoặc proxy. Bạn chờ thao tác đó xong rồi cập nhật nhé.";
            return;
        }
        if (!isUpdatePreview && !HasInstaller)
        {
            try { OpenExternal(availableRelease?.PageUrl ?? AppUpdater.ReleasesUrl); }
            catch { UpdateDownloadText.Text = "Chưa mở được trình duyệt. Bạn có thể ghé GitHub của dự án để tải bản mới."; }
            return;
        }
        var preview = isUpdatePreview;
        var release = availableRelease;
        updateInProgress = true;
        using var source = new CancellationTokenSource();
        updateCancellation = source;
        InstallUpdateButton.IsEnabled = false;
        UpdateLaterButton.Content = "Dừng tải";
        UpdateDownloadBar.IsVisible = true;
        UpdateDownloadBar.Value = 0;
        string? workDirectory = null;
        try
        {
            if (preview)
            {
                for (int step = 0; step <= 100; step += 4)
                {
                    source.Token.ThrowIfCancellationRequested();
                    UpdateDownloadBar.Value = step;
                    UpdateDownloadText.Text = step < 80 ? $"Đang mô phỏng tải bản mới… {step}%" : "Đang mô phỏng kiểm tra và chuẩn bị mở lại…";
                    await Task.Delay(70, source.Token);
                }
                UpdateDownloadText.Text = "Hoàn tất xem thử ♡ Với bản cập nhật thật, app sẽ tự mở lại ở bước này. Không có file nào được thay đổi.";
                InstallUpdateButton.Content = "Chạy thử lại";
                return;
            }
            AddLog(ActivityEvent.UpdateDownloadStarted);
            if (OperatingSystem.IsLinux())
            {
                UpdateDownloadBar.IsIndeterminate = true;
                using var client = AppUpdater.CreateClient();
                var package = await LinuxPackageUpdater.DownloadAsync(linuxRelease!, client,
                    new Progress<string>(message => { if (updateInProgress && !source.IsCancellationRequested) UpdateDownloadText.Text = message; }), source.Token);
                AddLog(ActivityEvent.UpdateDownloadFinished, ActivityLevel.Success);
                if (linuxRelease!.Format == LinuxPackageFormat.Arch)
                {
                    string quotedPath = "'" + package.Replace("'", "'\"'\"'") + "'";
                    UpdateDownloadText.Text = $"Đã kiểm tra SHA256. Chạy lệnh sau rồi mở lại app.\nsudo pacman -U {quotedPath}";
                }
                else
                {
                    OpenExternal(package);
                    UpdateDownloadText.Text = "Đã kiểm tra SHA256 và mở bộ cài. Cài xong, đóng và mở lại app nhé.";
                }
                return;
            }
            workDirectory = AppUpdater.CreateWorkDirectory();
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (!updateInProgress || source.IsCancellationRequested) return;
                UpdateDownloadBar.Value = value.Percent;
                UpdateDownloadText.Text = $"Đang tải… {value.Percent:0}%  ·  {value.Received / 1048576d:0.#} / {value.Total / 1048576d:0.#} MB";
            });
            var downloaded = await AppUpdater.DownloadAsync(release!, workDirectory, progress, source.Token);
            source.Token.ThrowIfCancellationRequested();
            AddLog(ActivityEvent.UpdateDownloadFinished, ActivityLevel.Success);
            UpdateDownloadText.Text = "File đã được kiểm tra. Đang chuẩn bị mở lại ứng dụng…";
            UpdateLaterButton.IsEnabled = false;
            await AppUpdater.StartInstallerAsync(workDirectory, downloaded, release!, source.Token);
            updaterRestarting = true;
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
        }
        catch (OperationCanceledException)
        {
            AddLog(ActivityEvent.UpdateCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);
            UpdateDownloadText.Text = "Đã dừng tải. Bản hiện tại vẫn giữ nguyên, bạn có thể thử lại bất cứ lúc nào.";
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.UpdateFailed, ex);
            UpdateDownloadText.Text = ex is HttpRequestException ? "Chưa tải được bản cập nhật. Bạn kiểm tra mạng rồi thử lại nhé."
                : ex is UnauthorizedAccessException ? "App chưa có quyền ghi vào thư mục hiện tại. Bạn có thể chuyển app sang thư mục của mình rồi thử lại."
                : ex is InvalidDataException ? "Bản tải về chưa vượt qua kiểm tra. Chưa thay file ứng dụng; bạn có thể thử lại hoặc tải từ GitHub."
                : "Chưa cài được bản cập nhật. Bản hiện tại vẫn được giữ nguyên; bạn có thể xem mã lỗi trong Nhật ký.";
        }
        finally
        {
            updateInProgress = false;
            updateCancellation = null;
            UpdateDownloadBar.IsIndeterminate = false;
            InstallUpdateButton.IsEnabled = true;
            UpdateLaterButton.IsEnabled = true;
            UpdateLaterButton.Content = "Đóng";
            if (!preview && !updaterRestarting && workDirectory != null) _ = AppUpdater.CleanupAsync(workDirectory);
            if (closeAfterUpdateCancel && !updaterRestarting) Close();
        }
    }
    #endregion
    #region Navigation (Categories)
    private void NavCookie_Click(object sender, RoutedEventArgs e)
    {
        SwitchCategory(isCookie: true);
    }

    private void NavProxy_Click(object sender, RoutedEventArgs e) => SwitchCategory(isCookie: false);

    private void NavLogs_Click(object sender, RoutedEventArgs e) => SwitchCategory(2);

    private void SwitchCategory(bool isCookie) => SwitchCategory(isCookie ? 0 : 1);

    private int workspaceCategory;
    private string accountSearch = "";
    private string proxySearch = "";

    private void SwitchCategory(int category)
    {
        GalleryFilterToggle.Flyout?.Hide();
        workspaceCategory = category;
        CookieView.IsVisible = category == 0;
        ProxyView.IsVisible = category == 1;
        LogsView.IsVisible = category == 2;
        SetNavState(NavCookieBtn, category == 0);
        SetNavState(NavProxyBtn, category == 1);
        SetNavState(NavLogsBtn, category == 2);
        UpdateSharedToolbar();
        if (category == 1) ReloadProxyList();
        if (category == 2) RefreshLogMetadata();
    }

    private void UpdateSharedToolbar()
    {
        bool accountsVisible = workspaceCategory == 0;
        bool proxiesVisible = workspaceCategory == 1;
        GalleryFilters.IsVisible = accountsVisible || proxiesVisible;
        GallerySearch.IsVisible = GalleryFilters.IsVisible;
        AccountToolbarHost.IsVisible = accountsVisible;
        AddAccountButton.IsVisible = accountsVisible;
        ProxyToolbarActions.IsVisible = proxiesVisible;
        ProxyBulkToolbar.IsVisible = proxiesVisible;
        GalleryFilterChoices.IsVisible = accountsVisible;
        ProxyStatusFilter.IsVisible = proxiesVisible;
        UpdateAccountFilterLayout(LayoutRoot.Bounds.Width);
        if (!GalleryFilters.IsVisible) return;
        UpdateFilterCaption();

        SearchBox.PlaceholderText = proxiesVisible ? "Tìm theo địa chỉ hoặc loại proxy…" : "Tìm theo tên hoặc tag…";
        Avalonia.Automation.AutomationProperties.SetName(SearchBox, proxiesVisible ? "Tìm proxy" : "Tìm tài khoản");
        SearchBox.Text = proxiesVisible ? proxySearch : accountSearch;
    }

    private void UpdateFilterCaption()
    {
        int active = workspaceCategory == 1
            ? (ProxyStatusFilter.SelectedIndex > 0 ? 1 : 0)
            : (StatusFilterBox.SelectedIndex > 0 ? 1 : 0) + (TagFilterBox.SelectedIndex > 0 ? 1 : 0)
                + (SortBox.SelectedIndex > 0 ? 1 : 0);
        GalleryFilterToggle.Content = active == 0 ? "Bộ lọc ▾" : $"Bộ lọc ({active}) ▾";
    }

    private void SharedSearch_TextChanging(object? sender, TextChangingEventArgs e)
    {
        string text = (sender as TextBox)?.Text ?? "";
        if (workspaceCategory == 0 && text != accountSearch)
        {
            accountSearch = text;
            FiltersChanged();
        }
        else if (workspaceCategory == 1 && text != proxySearch)
        {
            proxySearch = text;
            ProxyFiltersChanged();
        }
    }

    // Used by --smoke-ui: press every text-driven action with untouched (null) inputs, which crashed
    // the first Avalonia port because Avalonia leaves TextBox.Text null where WPF used "".
    internal void ExerciseEmptyInputs()
    {
        var args = new RoutedEventArgs();
        BulkTag_Click(this, args);
        tagOverlayTargets = accounts.Select(a => a.Id).Take(1).ToList();
        ApplyTagOverlay(true);
        ApplyTagOverlay(false);
        TagOverlay.IsVisible = false;
        AddManualProxy_Click(this, args);
        AddProxies_Click(this, args);
        ImportApply_Click(this, args);
    }

    // Used by --smoke-ui screenshots only.
    internal void ShowPreview(int category, string? overlay)
    {
        SwitchCategory(category);
        foreach (var name in new[] { "ImportOverlay", "AuthorOverlay", "ProxyAddOverlay", "GameOverlay", "GameProxyOverlay" })
            if (this.FindControl<Control>(name) is { } control) control.IsVisible = name == overlay;
        if (overlay == "ImportOverlay") ShowImport(ImportMode.Microsoft);
        if (overlay == "GameProxyOverlay") ShowGameProxyPreview();
        if (overlay == "GameOverlay")
        {
            GameOverlaySubtitle.Text = "Tài khoản: Steve";
            SetGameStatus("Bấm Connect Client để đưa tài khoản vào client đã chọn.");
            GameClientBox.ItemsSource = new[] { new GameProcess("12345", "Minecraft 1.21.11", "1.21.11") };
            GameClientBox.SelectedIndex = 0;
        }
    }

    internal void ShowProgressPreview()
    {
        ReportProgress("Kiểm tra proxy", 18, 40);
        ShowNotice("Đã xóa 4 proxy lỗi.", success: true);
    }

    internal void ShowRefreshFailurePreview() =>
        AppendRefreshFailure(ActivityFailure.ProxyTunnel, null, ActivityEvent.MicrosoftConnecting,
            [new LogIssue("SamplePlayer", SessionActivityLog.FailureLabel(ActivityFailure.ProxyTunnel))]);

    // Colours live in the "nav"/"selected" styles of MainWindow.axaml.
    private static void SetNavState(Button border, bool selected) => border.Classes.Set("selected", selected);
    #endregion

    #region Cookie Processing (Import / Refresh)
    private sealed record LogIssue(string Item, string Reason);
    private enum ImportStage { Reading, Processing, Saving }

    private static string DescribeImportFailure(Exception error, ImportStage stage)
    {
        if (stage == ImportStage.Reading)
            return error switch
            {
                FileNotFoundException => "Không tìm thấy file.",
                DirectoryNotFoundException => "Thư mục chứa file không còn tồn tại.",
                PathTooLongException => "Đường dẫn file quá dài.",
                UnauthorizedAccessException => "Không có quyền đọc file.",
                IOException io when OperatingSystem.IsWindows() && (io.HResult & 0xffff) is 32 or 33 => "File đang bị chương trình khác khóa.",
                _ => "Không đọc được dữ liệu từ file."
            };

        if (stage == ImportStage.Saving)
            return error switch
            {
                UnauthorizedAccessException => "Không có quyền ghi vào thư mục lưu tài khoản.",
                IOException io when OperatingSystem.IsWindows() && (io.HResult & 0xffff) is 39 or 112 => "Ổ đĩa lưu tài khoản đã hết chỗ.",
                _ => "Không ghi được tài khoản vào kho lưu trữ."
            };

        // Keep raw exceptions, request details and file contents out of the UI.
        return SessionActivityLog.ClassifyFailure(error) switch
        {
            ActivityFailure.Timeout or ActivityFailure.Canceled => "Hết thời gian chờ dịch vụ phản hồi.",
            ActivityFailure.ProxyAuthentication => "Proxy từ chối xác thực (HTTP 407). Kiểm tra tên đăng nhập và mật khẩu proxy.",
            ActivityFailure.ProxyBlocked => "Yêu cầu bị từ chối (HTTP 403).",
            ActivityFailure.ProxyTunnel => "Không thiết lập được đường hầm kết nối qua proxy.",
            ActivityFailure.RateLimited => "Dịch vụ giới hạn yêu cầu (HTTP 429).",
            ActivityFailure.Dns => "Không phân giải được tên miền của dịch vụ hoặc proxy.",
            ActivityFailure.Connection => "Không kết nối được dịch vụ hoặc proxy.",
            ActivityFailure.Tls => "Không thiết lập được kết nối bảo mật TLS.",
            ActivityFailure.Network => error is HttpRequestException { StatusCode: { } code }
                ? $"Yêu cầu thất bại (HTTP {(int)code})." : "Kết nối mạng bị gián đoạn.",
            ActivityFailure.RemoteService => $"Dịch vụ gặp lỗi (HTTP {SessionActivityLog.GetHttpStatus(error)}).",
            ActivityFailure.AuthenticationRequired => "Cookie hết hạn, bị thu hồi hoặc tài khoản cần xác minh Microsoft.",
            ActivityFailure.InvalidInput => "File không chứa cookie đăng nhập Microsoft hợp lệ.",
            ActivityFailure.NoGameLicense => "Tài khoản chưa sở hữu Minecraft Java.",
            ActivityFailure.InvalidServiceResponse => "Dữ liệu đăng nhập hoặc hồ sơ trả về không hợp lệ.",
            _ => "Bước xử lý chưa hoàn tất. Không có nguyên nhân cụ thể hơn."
        };
    }

    private async Task ImportFilesAsync(IEnumerable<string> paths)
    {
        if (busy || importingFiles) return;
        var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return;

        importingFiles = true;

        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);

        var proxyAddresses = ProxyStore.GetCandidates()
            .Select(p => p.Address)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var availableProxies = new System.Collections.Concurrent.ConcurrentQueue<string>(proxyAddresses);
        int maxConcurrency = Math.Min(files.Length, Math.Max(1, proxyAddresses.Length));
        using var semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        var issuesByFile = new LogIssue?[files.Length];
        var refreshTokensByFile = new string[]?[files.Length];
        var importedAccountIds = new HashSet<string>(StringComparer.Ordinal);
        bool galleryNeedsRefresh = false;
        var galleryRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void RefreshImportedAccounts()
        {
            if (!galleryNeedsRefresh) return;
            galleryNeedsRefresh = false;
            UpdateAccountGallery();
        }
        galleryRefresh.Tick += (_, _) => RefreshImportedAccounts();
        galleryRefresh.Start();
        int completed = 0;
        bool hasFailures = false;
        const string operation = "Nhập file tài khoản";
        ReportProgress(operation, 0, files.Length);
        activityLog.Trace("Import", $"Started. Files: {files.Length}; concurrency: {maxConcurrency}.");

        try
        {
            var tasks = files.Select(async (filePath, index) =>
            {
                string fileName = Path.GetFileName(filePath);
                string diagnostic = $"Import {index + 1}/{files.Length}";
                var stage = ImportStage.Reading;
                bool fileSaved = false;
                try
                {
                    await semaphore.WaitAsync(source.Token);
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested)
                {
                    return;
                }
                try
                {
                    if (closeAfterCancellation || source.IsCancellationRequested) return;

                    activityLog.Trace(diagnostic, $"Reading {fileName}.");
                    string text = StripMicrosoftCookieLabel(await File.ReadAllTextAsync(filePath, source.Token));
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        issuesByFile[index] = new(fileName, "File trống hoặc chỉ chứa khoảng trắng.");
                        activityLog.Trace(diagnostic, "File is empty or whitespace.");
                        return;
                    }
                    if (!IsCookieText(text))
                    {
                        var tokens = ReadRefreshImportTokens(text);
                        if (tokens.Length == 0) issuesByFile[index] = new(fileName, "Không thấy refresh token hợp lệ. Mỗi dòng một mã.");
                        else refreshTokensByFile[index] = tokens;
                        return;
                    }

                    stage = ImportStage.Processing;
                    string? proxyAddr = null;
                    SessionResult? result = null;
                    int maxProxyAttempts = proxyAddresses.Length > 1 ? 3 : 1;
                    for (int pAttempt = 0; pAttempt < maxProxyAttempts; pAttempt++)
                    {
                        // The file concurrency gate guarantees one available lease per active request.
                        bool leased = availableProxies.TryDequeue(out proxyAddr);
                        if (proxyAddresses.Length > 0 && !leased)
                            throw new InvalidOperationException("Không có proxy rảnh.");
                        activityLog.Trace(diagnostic, $"Attempt {pAttempt + 1}/{maxProxyAttempts}. Route: {(leased ? "proxy" : "direct")}.");
                        var progress = new Progress<string>(message =>
                        {
                            activityLog.Trace(diagnostic, message);
                            if (!source.IsCancellationRequested && importingFiles && ReferenceEquals(cancellation, source)
                                && (message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)))
                                _ = Dispatcher.UIThread.InvokeAsync(() => ShowNotice($"[{completed}/{files.Length}] {fileName}: {message}", error: true));
                        });

                        try
                        {
                            result = await SessionService.CreateFromTextAsync(text, progress, source.Token, proxyAddr);
                            break;
                        }
                        catch (Exception pEx) when (!source.IsCancellationRequested && proxyAddr != null && pAttempt + 1 < maxProxyAttempts && (pEx is HttpRequestException || pEx is TaskCanceledException))
                        {
                            activityLog.TraceException(diagnostic + " · switching proxy", pEx);
                            _ = Dispatcher.UIThread.InvokeAsync(() => ShowNotice($"[{completed}/{files.Length}] {fileName}: Proxy lỗi, đang đổi proxy thử lại ({pAttempt + 2}/{maxProxyAttempts})..."));
                        }
                        finally
                        {
                            if (leased) availableProxies.Enqueue(proxyAddr!);
                        }
                    }
                    if (result == null) throw new InvalidOperationException("Không thể xử lý tài khoản.");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        stage = ImportStage.Saving;
                        var saved = CookieStore.Upsert(result.Username, result.FormattedUuid, text, result.AccessToken, fileName, proxyAddr);
                        fileSaved = true;
                        importedAccountIds.Add(saved.Id);
                        int existing = accounts.FindIndex(account => account.Id == saved.Id);
                        if (existing >= 0) accounts[existing] = saved;
                        else accounts.Add(saved);
                        galleryNeedsRefresh = true;
                        activityLog.Trace(diagnostic, "Account saved.");
                    });
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested)
                {
                    activityLog.Trace(diagnostic, $"Canceled during {stage}.");
                }
                catch (Exception ex)
                {
                    activityLog.TraceException($"{diagnostic} · {stage}", ex);
                    issuesByFile[index] = new(fileName, DescribeImportFailure(ex, stage));
                }
                finally
                {
                    semaphore.Release();
                    if (fileSaved || issuesByFile[index] != null || refreshTokensByFile[index] != null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            completed++;
                            ReportProgress(operation, completed, files.Length);
                        });
                    }
                }
            });

            await Task.WhenAll(tasks);

            var issues = issuesByFile.OfType<LogIssue>().ToArray();
            hasFailures = issues.Length > 0;
            if (importedAccountIds.Count > 0 || hasFailures || completed < files.Length)
            {
                var summary = activityLog.RecordImportBatch(importedAccountIds.Count, issues.Length, files.Length - completed);
                AppendLogEntry(summary, issues);
                if (!closeAfterCancellation)
                {
                    bool success = summary.Level == ActivityLevel.Success;
                    ShowNotice(summary.Message + (hasFailures ? " · Xem Nhật ký" : ""), error: !success, success: success);
                }
            }
        }
        finally
        {
            if (ReferenceEquals(cancellation, source)) cancellation = null;
            FinishProgress(operation);
            batchProgressPrefix = null;
            galleryRefresh.Stop();
            importingFiles = false;
            SetBusy(false);
            if (!closeAfterCancellation) RefreshImportedAccounts();
            if (closeAfterCancellation) Close();
        }
        if (!source.IsCancellationRequested && !closeAfterCancellation)
        {
            var tokens = refreshTokensByFile.OfType<string[]>().SelectMany(entries => entries).Distinct(StringComparer.Ordinal).ToArray();
            if (tokens.Length > 0) await ImportRefreshTokensAsync(tokens);
        }
    }
    private async Task<bool> ImportFileAsync(string filePath)
    {
        if (busy) return false;
        if (!File.Exists(filePath))
        {
            AddLog(ActivityEvent.FileReadFailed, ActivityLevel.Warning, ActivityFailure.FileAccess);
            ShowNotice("Không tìm thấy file trên máy.", error: true);
            return false;
        }

        try
        {
            string text = await File.ReadAllTextAsync(filePath);
            return await ImportMicrosoftTextAsync(text, Path.GetFileName(filePath));
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.FileReadFailed, ex);
            ShowNotice("Chưa đọc được file. Bạn kiểm tra file và quyền truy cập rồi thử lại nhé.", error: true);
            return false;
        }
    }

    private async Task<bool> ProcessCookieTextAsync(string cookieText, string sourceName)
    {
        if (busy) return false;
        if (string.IsNullOrWhiteSpace(cookieText))
        {
            AddLog(ActivityEvent.InputRejected, ActivityLevel.Warning, ActivityFailure.InvalidInput);
            ShowNotice("Nội dung cookie trống. Vui lòng kiểm tra lại file hoặc clipboard.", error: true);
            return false;
        }

        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        var operationTimer = Stopwatch.StartNew();
        ShowNotice($"{batchProgressPrefix}Đang đăng nhập Microsoft & xác thực Minecraft…");

        var progress = new Progress<string>(message =>
        {
            if (!busy || source.IsCancellationRequested) return;
            LogProgress(message);
            bool isRateLimit = message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
            if (isRateLimit || !string.IsNullOrEmpty(batchProgressPrefix))
            {
                ShowNotice($"{batchProgressPrefix}{message}", error: isRateLimit);
            }
        });

        try
        {
            var proxy = ProxyStore.GetNextRotatingProxy();
            string? proxyAddr = proxy?.Address;
            if (!string.IsNullOrEmpty(proxyAddr))
            {
                AddLog(ActivityEvent.ProxySelected);
            }
            var result = await SessionService.CreateFromTextAsync(cookieText, progress, source.Token, proxyAddr);

            // Lưu vào CookieStore tại ~/minecraft_cookie_manager/accounts.json
            var saved = CookieStore.Upsert(result.Username, result.FormattedUuid, cookieText, result.AccessToken, sourceName, proxyAddr);

            ReloadAccountsList(saved.Id);

            AddLog(ActivityEvent.CookieSaved, ActivityLevel.Success, durationMs: operationTimer.ElapsedMilliseconds);

            ShowNotice($"Đã thêm tài khoản {result.Username}.", success: true);
            return true;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);
            ShowNotice("Đã hủy xử lý cookie.");
            return false;
        }
        catch (Exception ex)
        {
            var message = ex is MicrosoftRefreshRevokedException ? ex.Message : FriendlyFailure(ex);
            LogError(ActivityEvent.ProcessingFailed, ex, operationTimer.ElapsedMilliseconds);
            ShowNotice(message, error: true);
            return false;
        }
        finally
        {
            cancellation = null;
            SetBusy(false);
            if (closeAfterCancellation) Close();
        }
    }

    /// <summary>Refresh one account's NFA and copy the new one. <paramref name="expiredCopy"/>: started by copying an expired code.</summary>
    private async Task RefreshAccountAsync(SavedAccount account, bool expiredCopy)
    {
        if (busy || importingFiles) return;
        if (!account.CanRefresh)
        {
            ShowNotice("Tài khoản này không có cookie hoặc phiên Microsoft để làm mới.", error: true);
            return;
        }

        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        var operationTimer = Stopwatch.StartNew();
        ShowNotice(expiredCopy ? $"Mã NFA của {account.Username} đã hết hạn, đang lấy mã mới rồi sao chép…" : "Đang làm mới phiên…");

        var progress = new Progress<string>(message =>
        {
            if (!busy || source.IsCancellationRequested) return;
            LogProgress(message);
            bool isRateLimit = message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
            if (isRateLimit || !string.IsNullOrEmpty(batchProgressPrefix))
            {
                ShowNotice($"{batchProgressPrefix}{message}", error: isRateLimit);
            }
        });

        try
        {
            var proxy = ProxyStore.GetNextRotatingProxy();
            string? proxyAddr = proxy?.Address;
            if (!string.IsNullOrEmpty(proxyAddr))
            {
                AddLog(ActivityEvent.ProxySelected);
            }
            var result = await RefreshAccountCoreAsync(account, proxyAddr, progress, source.Token);
            CookieStore.UpdateStatus(account.Id, "Hoạt động", result.AccessToken, proxyAddr);
            ReloadAccountsList(account.Id);

            AddLog(ActivityEvent.SessionRefreshed, ActivityLevel.Success, durationMs: operationTimer.ElapsedMilliseconds);

            if (await TryCopyAsync(result.AccessToken))
            {
                if (expiredCopy)
                {
                    AddLog(ActivityEvent.TokenCopied, ActivityLevel.Success);
                    FindTile(account.Id)?.ShowCopyResult("Đã chép ✓");
                }
                ShowNotice(expiredCopy ? $"Mã cũ đã hết hạn — đã làm mới và sao chép mã NFA mới của {account.Username}."
                                       : "Đã làm mới phiên và sao chép token.", success: true);
            }
            else
                ShowNotice(expiredCopy ? "Đã làm mới mã nhưng clipboard đang bận. Bấm sao chép lại nhé." : "Đã làm mới phiên.", success: !expiredCopy, error: expiredCopy);
        }
        catch (Exception ex)
        {
            // Chỉ đánh dấu "Hết hạn" khi thật sự là lỗi xác thực; rate limit / mất mạng chỉ là lỗi tạm thời.
            bool expired = SessionActivityLog.ClassifyFailure(ex) == ActivityFailure.AuthenticationRequired;
            if (expired) CookieStore.UpdateStatus(account.Id, "Hết hạn");
            ReloadAccountsList(account.Id);

            var msg = ex is MicrosoftRefreshRevokedException ? ex.Message : FriendlyFailure(ex);
            LogError(ActivityEvent.RefreshFailed, ex, operationTimer.ElapsedMilliseconds);
            ShowNotice($"Làm mới thất bại: {msg}", error: true);
        }
        finally
        {
            cancellation = null;
            SetBusy(false);
            if (closeAfterCancellation) Close();
        }
    }

    /// <summary>Làm mới 1 tài khoản: ưu tiên refresh token Microsoft, nếu đã chết thì quay về cookie.</summary>
    private static async Task<SessionResult> RefreshAccountCoreAsync(
        SavedAccount acc, string? proxyAddr, IProgress<string> progress, CancellationToken ct,
        bool retryOnRateLimit = true)
    {
        var latest = string.IsNullOrEmpty(acc.RefreshToken) ? null : CookieStore.LoadAll().FirstOrDefault(saved => saved.Id == acc.Id);
        if (!string.IsNullOrEmpty(latest?.RefreshToken))
        {
            string previous = latest.RefreshToken;
            try
            {
                var ms = await MicrosoftAuthService.RefreshSessionAsync(previous, progress, ct, proxyAddr,
                    replacement => CookieStore.SaveRefreshReplacement(acc.Id, previous, replacement));
                return ms.Session;
            }
            catch (MicrosoftRefreshRevokedException) when (!string.IsNullOrWhiteSpace(acc.RawCookies))
            {
                // Refresh token đã chết nhưng vẫn còn cookie — thử làm mới bằng cookie.
            }
        }
        if (string.IsNullOrWhiteSpace(acc.RawCookies)) throw new MicrosoftRefreshRevokedException();
        return await SessionService.CreateFromTextAsync(acc.RawCookies, progress, ct, proxyAddr, retryOnRateLimit);
    }

    #region Bulk selection / refresh / tags
    private readonly HashSet<string> selectedIds = new();
    private bool bulkRunning;
    private List<string> tagOverlayTargets = new();

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        AddAccountButton.ContextMenu?.Open(AddAccountButton);
    }

    private Border MakeChip(string text, string background, string foreground, double fontSize = 9.5, Action? onRemove = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = text, FontSize = fontSize, FontWeight = FontWeight.SemiBold, Foreground = Brush(foreground), VerticalAlignment = VerticalAlignment.Center });
        if (onRemove != null)
        {
            var x = new TextBlock { Text = "×", FontSize = fontSize + 2, Foreground = Brush(foreground), Margin = new Thickness(6, -1, 0, 0), Cursor = HandCursor, VerticalAlignment = VerticalAlignment.Center, [ToolTip.TipProperty] = "Gỡ tag" };
            x.PointerPressed += (_, e) => { e.Handled = true; onRemove(); };
            row.Children.Add(x);
        }
        return new Border { Background = Brush(background), CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 3, 8, 3), Child = row };
    }

    private async void ClearAllAccounts_Click(object sender, RoutedEventArgs e)
    {
        if (busy || importingFiles) return;
        var ids = CookieStore.LoadAll().Select(account => account.Id).ToArray();
        await DeleteAccountsAsync(ids, "Xóa tất cả tài khoản?", "Xóa tất cả");
    }

    private async void DeleteSelectedAccounts_Click(object? sender, RoutedEventArgs e)
    {
        if (busy || importingFiles) return;
        var ids = GetSelectedAccounts().Select(account => account.Id).ToArray();
        await DeleteAccountsAsync(ids, "Xóa tài khoản đã chọn?", "Xóa mục đã chọn");
    }

    private async Task DeleteAccountsAsync(string[] ids, string title, string action)
    {
        if (ids.Length == 0 || !await ConfirmDeletionAsync(title,
            $"{ids.Length} tài khoản sẽ bị xóa khỏi danh sách. Thao tác này không thể hoàn tác.", action)) return;
        if (!CookieStore.TryDeleteMany(ids, out int removed))
        {
            ShowNotice("Chưa lưu được thay đổi.", error: true);
            return;
        }
        selectedIds.ExceptWith(ids);
        ReloadAccountsList();
        if (removed > 0) AddLog(ActivityEvent.AccountRemoved, ActivityLevel.Success, itemCount: removed);
        ShowNotice($"Đã xóa {removed} tài khoản.", success: true);
    }

    private void BulkTag_Click(object sender, RoutedEventArgs e)
    {
        if (busy || selectedIds.Count == 0) return;
        tagOverlayTargets = selectedIds.ToList();
        TagOverlayTitle.Text = $"Tag cho {tagOverlayTargets.Count} tài khoản";
        TagOverlayInput.Clear();
        TagOverlaySuggestions.Children.Clear();
        foreach (var tag in accounts.SelectMany(a => a.Tags ?? new()).Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase))
        {
            var chip = MakeChip("🏷 " + tag, "MoonRaised", "MoonAccent", 10.5);
            chip.Cursor = HandCursor;
            chip.Margin = new Thickness(0, 0, 5, 5);
            chip.PointerPressed += (_, _) =>
            {
                var current = (TagOverlayInput.Text ?? "").Split(',', ';').Select(CookieStore.NormalizeTag).OfType<string>().ToList();
                if (!current.Contains(tag, StringComparer.OrdinalIgnoreCase)) current.Add(tag);
                TagOverlayInput.Text = string.Join(", ", current);
                TagOverlayInput.CaretIndex = TagOverlayInput.Text.Length;
            };
            TagOverlaySuggestions.Children.Add(chip);
        }
        TagOverlay.IsVisible = true;
        TagOverlayInput.Focus();
    }

    private void ApplyTagOverlay(bool add)
    {
        var tags = (TagOverlayInput.Text ?? "").Split(',', ';').Select(CookieStore.NormalizeTag).OfType<string>().ToList();
        if (tags.Count == 0) { ShowNotice("Hãy nhập ít nhất một tag.", error: true); return; }
        if (add) CookieStore.UpdateTags(tagOverlayTargets, tags, Array.Empty<string>());
        else CookieStore.UpdateTags(tagOverlayTargets, Array.Empty<string>(), tags);
        TagOverlay.IsVisible = false;
        ReloadAccountsList(gameAccount?.Id);
        ShowNotice($"Đã {(add ? "gắn" : "gỡ")} tag cho {tagOverlayTargets.Count} tài khoản.", success: true);
    }

    private void TagOverlayApply_Click(object sender, RoutedEventArgs e) => ApplyTagOverlay(true);
    private void TagOverlayRemove_Click(object sender, RoutedEventArgs e) => ApplyTagOverlay(false);
    private void TagOverlayCancel_Click(object sender, RoutedEventArgs e) => TagOverlay.IsVisible = false;
    private void TagOverlayInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyTagOverlay(true);
        e.Handled = true;
    }

    private async void BulkCopy_Click(object sender, RoutedEventArgs e)
    {
        if (busy || selectedIds.Count == 0) return;
        var tokens = accounts.Where(a => selectedIds.Contains(a.Id) && !string.IsNullOrEmpty(a.AccessToken))
            .Select(a => a.AccessToken!).ToList();
        if (tokens.Count == 0)
        {
            ShowNotice("Các tài khoản đã chọn chưa có token. Hãy làm mới token trước.", error: true);
            return;
        }
        bool copied = await TryCopyAsync(string.Join(Environment.NewLine, tokens));
        AddLog(copied ? ActivityEvent.TokenCopied : ActivityEvent.ClipboardFailed, copied ? ActivityLevel.Success : ActivityLevel.Warning, itemCount: tokens.Count);
        int missing = selectedIds.Count - tokens.Count;
        ShowNotice(copied
            ? $"Đã sao chép {tokens.Count} token (mỗi dòng một token)" + (missing > 0 ? $" · {missing} tài khoản chưa có token." : ".")
            : "Clipboard đang bận.", success: copied, error: !copied);
    }

    private sealed class RefreshProgress : IProgress<string>
    {
        public ActivityEvent? Step { get; set; }

        public void Report(string message)
        {
            if (message == "Đọc hồ sơ người chơi") Step = ActivityEvent.ProfileReading;
            else if (SessionActivityLog.ProgressEvent(message) is { } step &&
                step is ActivityEvent.CookiesReading or ActivityEvent.MicrosoftConnecting or ActivityEvent.XboxVerifying or ActivityEvent.SessionFetching)
                Step = step;
        }
    }

    private Button? activeRefreshButton;

    private async void BulkRefresh_Click(object sender, RoutedEventArgs e) =>
        await StartBulkRefreshAsync(accounts.Where(a => selectedIds.Contains(a.Id)), BulkRefreshButton,
            "Các tài khoản đã chọn không có cookie hoặc phiên Microsoft để làm mới.");

    private async void RefreshAllAccounts_Click(object sender, RoutedEventArgs e) =>
        await StartBulkRefreshAsync(accounts, RefreshAllAccountsButton, "Chưa có tài khoản làm mới được.");

    private async void RefreshExpiredAccounts_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTimeOffset.UtcNow;
        await StartBulkRefreshAsync(accounts.Where(a => IsExpiredAccount(a, now)), RefreshExpiredAccountsButton,
            "Chưa có tài khoản hết hạn còn dữ liệu để làm mới.");
    }

    internal static bool IsExpiredAccount(SavedAccount account, DateTimeOffset now) =>
        GameInjector.TokenExpiry(account.AccessToken) is { } expires
            ? expires <= now
            : string.Equals(account.Status, "Hết hạn", StringComparison.Ordinal);

    private async Task StartBulkRefreshAsync(IEnumerable<SavedAccount> candidates, Button trigger, string emptyMessage)
    {
        if (bulkRunning) { cancellation?.Cancel(); return; }
        if (busy || importingFiles) return;

        var targets = candidates.Where(a => a.CanRefresh).ToList();
        if (targets.Count == 0)
        {
            ShowNotice(emptyMessage);
            return;
        }

        // Mỗi proxy là một "làn" riêng: N proxy → làm mới N tài khoản cùng lúc. Không có proxy thì dùng IP máy, chạy tuần tự.
        var lanes = ProxyStore.GetCandidates().Select(p => (string?)p.Address).ToList();
        if (lanes.Count == 0) lanes.Add(null);
        int workers = Math.Min(lanes.Count, targets.Count);

        using var source = new CancellationTokenSource();
        cancellation = source;
        bulkRunning = true;
        activeRefreshButton = trigger;
        var originalLabel = trigger.Content;
        SetBusy(true);
        trigger.Content = "⏹ Dừng";
        BulkRefreshButton.Content = "⏹ Dừng";
        var timer = Stopwatch.StartNew();

        int finished = 0, ok = 0, failed = 0;
        const int accountTimeoutSeconds = 45;
        var failures = new Dictionary<(ActivityFailure Reason, int? HttpStatus, ActivityEvent? Step), List<LogIssue>>();
        void ShowProgress() => ReportProgress("Làm mới tài khoản", finished, targets.Count);
        ShowProgress();

        var queue = new System.Collections.Concurrent.ConcurrentQueue<SavedAccount>(targets);

        // Chạy trên luồng UI (await giữ SynchronizationContext) nên cập nhật UI an toàn; chỉ phần mạng là bất đồng bộ.
        async Task Worker(string? proxyAddr)
        {
            while (!source.IsCancellationRequested && queue.TryDequeue(out var acc))
            {
                var progress = new RefreshProgress();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(accountTimeoutSeconds));
                try
                {
                    var result = await RefreshAccountCoreAsync(acc, proxyAddr, progress, deadline.Token,
                        retryOnRateLimit: false);
                    deadline.Token.ThrowIfCancellationRequested();
                    progress.Step = ActivityEvent.SessionSaving;
                    CookieStore.UpdateStatus(acc.Id, "Hoạt động", result.AccessToken, proxyAddr);
                    ok++;
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    bool timedOut = ex is OperationCanceledException && deadline.IsCancellationRequested;
                    var failure = timedOut ? ActivityFailure.Timeout : SessionActivityLog.ClassifyFailure(ex);
                    if (failure == ActivityFailure.AuthenticationRequired) CookieStore.UpdateStatus(acc.Id, "Hết hạn");
                    var group = (failure, SessionActivityLog.GetHttpStatus(ex), progress.Step);
                    if (!failures.TryGetValue(group, out var accountsWithFailure))
                        failures.Add(group, accountsWithFailure = []);
                    string reason = timedOut ? $"Vượt quá {accountTimeoutSeconds} giây cho một tài khoản"
                        : SessionActivityLog.FailureLabel(failure);
                    accountsWithFailure.Add(new LogIssue(acc.Username, reason));
                    failed++;
                }
                finished++;
                ShowProgress();
            }
        }

        try
        {
            await Task.WhenAll(lanes.Take(workers).Select(Worker));
        }
        finally
        {
            bool canceled = source.IsCancellationRequested;
            FinishProgress("Làm mới tài khoản");
            cancellation = null;
            bulkRunning = false;
            activeRefreshButton = null;
            trigger.Content = originalLabel;
            BulkRefreshButton.Content = "⚡ Làm mới";
            SetBusy(false);
            ReloadAccountsList(gameAccount?.Id);

            if (ok > 0) AddLog(ActivityEvent.SessionRefreshed, ActivityLevel.Success, durationMs: timer.ElapsedMilliseconds, itemCount: ok);
            foreach (var (group, affectedAccounts) in failures.OrderByDescending(pair => pair.Value.Count))
                AppendRefreshFailure(group.Reason, group.HttpStatus, group.Step, affectedAccounts);
            if (canceled) AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);

            string summary = $"{(canceled ? "Đã dừng" : "Xong")}: làm mới {ok}/{targets.Count} tài khoản";
            if (failed > 0) summary += $" · {failed} lỗi, xem Nhật ký";
            if (canceled && finished < targets.Count) summary += $" · {targets.Count - finished} chưa hoàn tất";
            ShowNotice(summary + ".", success: failed == 0 && !canceled, error: failed > 0);
            if (closeAfterCancellation) Close();
        }
    }

    private void AppendRefreshFailure(ActivityFailure reason, int? httpStatus, ActivityEvent? step, IReadOnlyList<LogIssue> accountsWithFailure)
    {
        var entry = activityLog.Record(ActivityEvent.RefreshFailed, ActivityLevel.Error, reason, httpStatus,
            itemCount: accountsWithFailure.Count, step: step);
        AppendLogEntry(entry, accountsWithFailure, "Tài khoản", "tài khoản lỗi");
    }
    #endregion

    #region Import dialogs
    private enum ImportMode { Microsoft, Nfa }
    private ImportMode importMode = ImportMode.Microsoft;

    private void OpenMicrosoftImport_Click(object sender, RoutedEventArgs e) => ShowImport(ImportMode.Microsoft);
    private void OpenNfaImport_Click(object sender, RoutedEventArgs e) => ShowImport(ImportMode.Nfa);


    private void ShowImport(ImportMode mode)
    {
        if (busy || importingFiles) return;
        importMode = mode;
        (ImportTitle.Text, ImportDescription.Text, ImportWarning.Text) = mode switch
        {
            ImportMode.Microsoft => ("Nhập cookie/refresh token",
                "Dán cookie, refresh token Microsoft hoặc chọn file. Refresh token dùng mỗi dòng một mã.",
                "Nếu Microsoft cấp refresh token mới, app sẽ lưu ngay để dùng cho lần làm mới sau."),
            _ => ("Nhập NFA",
                "Dán mã phiên Minecraft hoặc chọn file .txt từ nút Xuất NFA. Mỗi dòng một mã.",
                "Tài khoản chỉ nhập bằng NFA dùng được đến khi mã hết hạn. Hãy giữ mã riêng tư.")
        };
        ToolTip.SetTip(ImportFileButton, mode == ImportMode.Microsoft ? "Chọn file cookie/refresh token (.txt / .json / .cookies)" : "Chọn file văn bản (.txt)");
        ImportInput.Clear();
        ImportOverlay.IsVisible = true;
        ImportInput.Focus();
    }

    private void ImportCancel_Click(object sender, RoutedEventArgs e)
    {
        ImportInput.Clear();
        ImportOverlay.IsVisible = false;
    }

    private async void ImportPaste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard != null && await Clipboard.TryGetTextAsync() is { } text) ImportInput.Text = text;
        }
        catch { ShowNotice("Clipboard đang bận.", error: true); }
    }

    private async void ImportApply_Click(object sender, RoutedEventArgs e)
    {
        string text = ImportInput.Text ?? "";
        var mode = importMode;
        ImportInput.Clear();
        ImportOverlay.IsVisible = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            AddLog(ActivityEvent.InputRejected, ActivityLevel.Warning, ActivityFailure.InvalidInput);
            ShowNotice(mode == ImportMode.Nfa ? "Chưa có mã NFA để nhập." : "Chưa có cookie hoặc refresh token để nhập.", error: true);
            return;
        }

        if (mode == ImportMode.Nfa)
        {
            await ImportNfaAsync(text);
            return;
        }

        await ImportMicrosoftTextAsync(text, "Cookie dán");
    }

    private async Task<bool> ImportMicrosoftTextAsync(string text, string sourceName)
    {
        text = StripMicrosoftCookieLabel(text);
        if (IsCookieText(text)) return await ProcessCookieTextAsync(text, sourceName);
        var tokens = ReadRefreshImportTokens(text);
        if (tokens.Length == 0)
        {
            AddLog(ActivityEvent.InputRejected, ActivityLevel.Warning, ActivityFailure.InvalidInput);
            ShowNotice("Không thấy refresh token hợp lệ nào. Mỗi dòng một token, không chứa khoảng trắng.", error: true);
            return false;
        }
        return await ImportRefreshTokensAsync(tokens) > 0;
    }

    private async void ImportChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var mode = importMode;
        if (mode == ImportMode.Microsoft)
        {
            ImportInput.Clear();
            ImportOverlay.IsVisible = false;
            ChooseFile_Click(sender, e);
            return;
        }

        const string label = "NFA";
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Chọn file {label}",
                FileTypeFilter = [new FilePickerFileType("File văn bản (*.txt)") { Patterns = ["*.txt"] }]
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync();
            if (ImportOverlay.IsVisible && importMode == mode)
                ImportInput.Text = text;
        }
        catch (Exception)
        {
            AddLog(ActivityEvent.FileReadFailed, ActivityLevel.Error, ActivityFailure.FileAccess);
            ShowNotice($"Không đọc được file {label}. Kiểm tra quyền đọc hoặc dán nội dung vào ô nhập.", error: true);
        }
    }

    private async Task<int> ImportRefreshTokensAsync(IReadOnlyList<string> tokens)
    {
        if (busy || importingFiles) return 0;
        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        var timer = Stopwatch.StartNew();
        int ok = 0, rejected = 0, failed = 0;
        bool limited = false;
        string? lastId = null;
        try
        {
            for (int i = 0; i < tokens.Count && !source.IsCancellationRequested; i++)
            {
                ShowNotice($"Đang nhập refresh token {i + 1}/{tokens.Count}…");
                var progress = new Progress<string>();
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(source.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(45));
                    string? proxyAddr = ProxyStore.GetNextRotatingProxy()?.Address;
                    var saved = await ImportRefreshTokenAsync(tokens[i], proxyAddr, progress, deadline.Token);
                    lastId = saved.Id;
                    ok++;
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { break; }
                catch (MicrosoftRefreshRevokedException) { rejected++; }
                catch (Exception ex)
                {
                    var reason = SessionActivityLog.ClassifyFailure(ex);
                    AddLog(ActivityEvent.ProcessingFailed, ActivityLevel.Error, reason);
                    failed++;
                    if (reason == ActivityFailure.RateLimited)
                    {
                        limited = true;
                        break;
                    }
                }
            }
        }
        finally
        {
            bool canceled = source.IsCancellationRequested;
            cancellation = null;
            SetBusy(false);
            ReloadAccountsList(lastId ?? gameAccount?.Id);
            if (ok > 0) AddLog(ActivityEvent.RefreshTokenImported, ActivityLevel.Success, durationMs: timer.ElapsedMilliseconds, itemCount: ok);
            if (rejected > 0) AddLog(ActivityEvent.ProcessingFailed, ActivityLevel.Error, ActivityFailure.AuthenticationRequired, itemCount: rejected);
            if (canceled) AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);

            string summary = $"{(canceled ? "Đã dừng" : "Xong")}: thêm {ok}/{tokens.Count} tài khoản";
            if (rejected > 0) summary += $" · {rejected} token sai, hết hạn hoặc bị thu hồi";
            if (failed > 0) summary += $" · {failed} chưa lấy được phiên Minecraft. Có thể dán lại mã ban đầu để thử tiếp";
            if (limited) summary += " · đã dừng do HTTP 429";
            ShowNotice(summary + ".", success: failed + rejected == 0 && !canceled, error: failed + rejected > 0);
            if (closeAfterCancellation) Close();
        }
        return ok;
    }
    #endregion

    #region Microsoft Login (device code)
    private DeviceCodeInfo? loginCode;

    private async void MicrosoftLogin_Click(object sender, RoutedEventArgs e)
    {
        if (busy || importingFiles) return;

        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        var operationTimer = Stopwatch.StartNew();
        ShowNotice("Đang lấy mã đăng nhập Microsoft…");

        LoginCodeText.Text = "••••••••";
        LoginInstructionText.Text = "Đang lấy mã đăng nhập…";
        LoginStatusText.Text = "Đang kết nối Microsoft…";
        LoginCopyButton.IsEnabled = LoginOpenButton.IsEnabled = false;
        LoginOverlay.IsVisible = true;

        var progress = new Progress<string>(message =>
        {
            if (!busy || source.IsCancellationRequested) return;
            LogProgress(message);
            bool isRateLimit = message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
            if (isRateLimit || !string.IsNullOrEmpty(batchProgressPrefix))
            {
                ShowNotice($"{batchProgressPrefix}{message}", error: isRateLimit);
            }
        });

        try
        {
            var proxy = ProxyStore.GetNextRotatingProxy();
            string? proxyAddr = proxy?.Address;
            if (!string.IsNullOrEmpty(proxyAddr)) AddLog(ActivityEvent.ProxySelected);

            AddLog(ActivityEvent.MicrosoftConnecting);
            var info = await MicrosoftAuthService.RequestDeviceCodeAsync(proxyAddr, source.Token);
            loginCode = info;
            LoginCodeText.Text = info.UserCode;
            LoginInstructionText.Text = "Mở trang Microsoft, nhập mã bên dưới và đăng nhập bằng tài khoản Minecraft của bạn.";
            LoginStatusText.Text = "Đang chờ bạn xác nhận trên trình duyệt…";
            LoginCopyButton.IsEnabled = LoginOpenButton.IsEnabled = true;
            await TryCopyAsync(info.UserCode);
            OpenLoginPage();

            var tokens = await MicrosoftAuthService.WaitForLoginAsync(info, proxyAddr, source.Token);
            loginCode = null;
            LoginInstructionText.Text = "Đã xác nhận. Đang lấy token Minecraft…";
            LoginStatusText.Text = "Vui lòng đợi trong giây lát…";
            LoginCopyButton.IsEnabled = LoginOpenButton.IsEnabled = false;

            var result = await MicrosoftAuthService.ExchangeAsync(tokens.AccessToken, tokens.RefreshToken, progress, source.Token, proxyAddr);
            var s = result.Session;
            var saved = CookieStore.Upsert(s.Username, s.FormattedUuid, "", s.AccessToken, "Đăng nhập Microsoft", proxyAddr, result.RefreshToken);
            ReloadAccountsList(saved.Id);

            AddLog(ActivityEvent.CookieSaved, ActivityLevel.Success, durationMs: operationTimer.ElapsedMilliseconds);
            ShowNotice(await TryCopyAsync(s.AccessToken) ? "Đã thêm tài khoản và sao chép token." : "Đã thêm tài khoản.", success: true);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);
            ShowNotice("Đã hủy đăng nhập Microsoft.");
        }
        catch (Exception ex)
        {
            string message = ex switch
            {
                InvalidDataException or MicrosoftRefreshRevokedException => ex.Message,
                TimeoutException { Message: MicrosoftAuthService.DeviceCodeExpiredText } => ex.Message,
                _ => FriendlyFailure(ex)
            };
            LogError(ActivityEvent.ProcessingFailed, ex, operationTimer.ElapsedMilliseconds);
            ShowNotice(message, error: true);
        }
        finally
        {
            loginCode = null;
            LoginOverlay.IsVisible = false;
            cancellation = null;
            SetBusy(false);
            if (closeAfterCancellation) Close();
        }
    }

    private void OpenLoginPage()
    {
        if (loginCode == null || !MicrosoftAuthService.IsMicrosoftUri(loginCode.VerificationUriComplete)) return;
        try { Process.Start(new ProcessStartInfo(loginCode.VerificationUriComplete) { UseShellExecute = true }); }
        catch { LoginStatusText.Text = $"Không mở được trình duyệt. Hãy tự vào {loginCode.VerificationUri} và nhập mã."; }
    }

    private void OpenLoginPage_Click(object sender, RoutedEventArgs e) => OpenLoginPage();

    private async void CopyLoginCode_Click(object sender, RoutedEventArgs e)
    {
        if (loginCode != null && await TryCopyAsync(loginCode.UserCode)) LoginStatusText.Text = "Đã sao chép mã. Đang chờ bạn xác nhận…";
    }

    private void CancelLogin_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    #endregion

    #endregion

    #region Drop & File Dialog & Paste
    private static string[] DroppedFiles(DragEventArgs e) =>
        e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray() ?? [];

    private void Window_DragOver(object? sender, DragEventArgs e)
    {
        var files = DroppedFiles(e);
        bool canDrop = !busy && !importingFiles && files.Length > 0 && files.All(File.Exists);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.IsVisible = canDrop;
        e.Handled = true;
    }

    private void Window_DragLeave(object? sender, DragEventArgs e) => DropOverlay.IsVisible = false;

    private async void Window_Drop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        var files = DroppedFiles(e);
        e.Handled = true;
        if (!busy && !importingFiles && files.Length > 0)
        {
            await ImportFilesAsync(files);
        }
    }

    private static readonly FilePickerFileType[] CookieFileTypes =
    [
        new("File cookie/refresh token") { Patterns = ["*.txt", "*.json", "*.cookies"] },
        new("Cookie Netscape (*.txt)") { Patterns = ["*.txt"] },
        new("Cookie JSON (*.json)") { Patterns = ["*.json"] },
        new("Tất cả file (*.*)") { Patterns = ["*"] }
    ];

    private async void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        if (busy || importingFiles) return;
        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Chọn file cookie/refresh token",
                FileTypeFilter = CookieFileTypes,
                AllowMultiple = true
            });
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.FileReadFailed, ex);
            ShowNotice("Chưa mở được hộp thoại chọn file. Bạn có thể kéo thả file vào cửa sổ.", error: true);
            return;
        }
        var paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length > 0) await ImportFilesAsync(paths);
    }

    private Task<IStorageFile?> PickSaveFileAsync(string title, string suggestedName, params FilePickerFileType[] types) =>
        StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            FileTypeChoices = types,
            ShowOverwritePrompt = true
        });

    // Writes through the storage API so portal/sandboxed files (no local path on Linux) still work.
    private static async Task WriteTextAsync(IStorageFile file, string text)
    {
        await using var stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        await writer.WriteAsync(text);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        CookieStore.OpenFolder();
        ShowNotice("Đã mở thư mục lưu trữ.", success: true);
    }
    #endregion

    #region Copy & Visibility
    // Avalonia's clipboard is async; report the real outcome so notices and logs stay truthful.
    private async Task<bool> TryCopyAsync(string text)
    {
        if (Clipboard == null) return false;
        try
        {
            await Clipboard.SetTextAsync(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Copy an account's NFA. A token that has expired (or is about to) is refreshed first, and the
    /// fresh one is copied, so nobody is handed a dead code.
    /// </summary>
    private async Task CopyTokenOfAsync(SavedAccount account)
    {
        if (busy && !importingFiles) return;
        string? token = account.AccessToken;
        bool usable = GameInjector.TokenStillValid(token, TimeSpan.FromMinutes(2))
                      || (!string.IsNullOrEmpty(token) && GameInjector.TokenExpiry(token) == null); // unreadable: trust it
        if (!usable && account.CanRefresh)
        {
            if (importingFiles)
            {
                FindTile(account.Id)?.ShowCopyResult("Chờ làm mới");
                ShowNotice("Mã cần làm mới. Thử sao chép lại khi lượt nhập kết thúc.", error: true);
                return;
            }
            await RefreshAccountAsync(account, expiredCopy: true); // copies the new token itself
            return;
        }
        if (string.IsNullOrEmpty(token))
        {
            ShowNotice("Tài khoản chưa có mã NFA và không có cookie/phiên Microsoft để làm mới.", error: true);
            return;
        }
        bool copied = await TryCopyAsync(token);
        AddLog(copied ? ActivityEvent.TokenCopied : ActivityEvent.ClipboardFailed, copied ? ActivityLevel.Success : ActivityLevel.Warning);
        FindTile(account.Id)?.ShowCopyResult(!copied ? "Thử lại" : usable ? "Đã chép ✓" : "Mã hết hạn");
        if (!copied) ShowNotice("Clipboard đang bận. Bạn thử lại nhé.", error: true);
        else if (!usable) ShowNotice("Đã sao chép, nhưng mã này đã hết hạn và tài khoản không làm mới được.", error: true);
        else ShowNotice($"Đã sao chép mã NFA của {account.Username}.", success: true);
    }

    /// <summary>NFA state for display: text plus foreground/background colours.</summary>
    private static (string Text, string Fg, string Bg) TokenState(string? token)
    {
        if (string.IsNullOrEmpty(token)) return ("Chưa có NFA", "MoonMuted", "MoonRaised");
        if (GameInjector.TokenExpiry(token) is not { } exp) return ("Có NFA", "MoonAccent", "MoonRaised");
        var left = exp - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) return ("NFA hết hạn", "MoonDanger", "MoonDangerSurface");
        string text = left.TotalHours >= 1 ? $"NFA còn {(int)left.TotalHours} giờ" : $"NFA còn {Math.Max(1, (int)left.TotalMinutes)} phút";
        return left < TimeSpan.FromHours(1) ? (text, "MoonWarning", "MoonWarningSurface") : (text, "MoonSuccess", "MoonSuccessSurface");
    }
    private static string ConvertCookiesToJson(string rawCookies)
    {
        string trimmed = rawCookies.Trim();
        if (trimmed.StartsWith("[") || trimmed.StartsWith("{"))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
                return System.Text.Json.JsonSerializer.Serialize(doc.RootElement, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            catch { return rawCookies; }
        }

        var list = new List<Dictionary<string, object>>();
        using var reader = new StringReader(rawCookies);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string clean = line.Trim();
            if (string.IsNullOrEmpty(clean)) continue;
            if (clean.StartsWith("#HttpOnly_")) clean = clean.Substring(10);
            else if (clean.StartsWith("#")) continue;

            var parts = clean.Split('\t');
            if (parts.Length < 7) continue;

            long exp = DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeSeconds();
            if (long.TryParse(parts[4], out var parsedExp) && parsedExp > 0) exp = parsedExp;

            var item = new Dictionary<string, object>
            {
                ["domain"] = parts[0],
                ["hostOnly"] = !parts[0].StartsWith("."),
                ["httpOnly"] = parts[1].Equals("TRUE", StringComparison.OrdinalIgnoreCase),
                ["path"] = parts[2],
                ["secure"] = parts[3].Equals("TRUE", StringComparison.OrdinalIgnoreCase),
                ["expirationDate"] = exp,
                ["name"] = parts[5],
                ["value"] = parts[6]
            };
            list.Add(item);
        }
        return System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private SavedAccount[] GetSelectedAccounts() => accounts.Where(a => selectedIds.Contains(a.Id)).ToArray();

    private void UpdateExportButtons()
    {
        var selected = GetSelectedAccounts();
        BulkExportCookieButton.IsEnabled = !busy && selected.Any(a => !string.IsNullOrWhiteSpace(a.RawCookies));
        BulkExportNfaButton.IsEnabled = !busy && selected.Any(a => !string.IsNullOrWhiteSpace(a.AccessToken));
    }

    private async void BulkExportCookie_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var selected = GetSelectedAccounts();
        var withCookies = selected.Where(a => !string.IsNullOrWhiteSpace(a.RawCookies)).ToArray();
        if (withCookies.Length == 0) return;

        try
        {
            if (withCookies.Length == 1)
            {
                var account = withCookies[0];
                bool json = IsCookieJson(account.RawCookies);
                FilePickerFileType[] types = json
                    ? [new("Cookie JSON") { Patterns = ["*.json"] }]
                    : [new("Cookie văn bản") { Patterns = ["*.txt"] }, new("Cookie JSON") { Patterns = ["*.json"] }];
                var file = await PickSaveFileAsync("Xuất cookie", CookieFileName(account, json), types);
                if (file == null) return;
                var content = !json && file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? ConvertCookiesToJson(account.RawCookies) : account.RawCookies;
                await WriteTextAsync(file, content);
            }
            else
            {
                var file = await PickSaveFileAsync("Xuất cookie đã chọn", "minecraft-cookies.zip",
                    new FilePickerFileType("Tệp ZIP") { Patterns = ["*.zip"] });
                if (file == null) return;
                await using var stream = await file.OpenWriteAsync();
                if (stream.CanSeek) stream.SetLength(0);
                await WriteCookieArchiveAsync(stream, withCookies);
            }
            int skipped = selected.Length - withCookies.Length;
            AddLog(ActivityEvent.CookieExported, ActivityLevel.Success, itemCount: withCookies.Length);
            ShowNotice($"Đã xuất cookie của {withCookies.Length} tài khoản" + (skipped > 0 ? $" · {skipped} tài khoản không có cookie." : "."), success: true);
        }
        catch (Exception ex)
        {
            AddLog(ActivityEvent.FileReadFailed, ActivityLevel.Error, SessionActivityLog.ClassifyFailure(ex));
            ShowNotice("Chưa xuất được cookie. Kiểm tra quyền ghi và thử lại.", error: true);
        }
    }

    internal static async Task WriteCookieArchiveAsync(Stream target, IReadOnlyList<SavedAccount> accounts)
    {
        using var archive = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true);
        for (int i = 0; i < accounts.Count; i++)
        {
            var account = accounts[i];
            var entry = archive.CreateEntry($"{i + 1:D3}_{CookieFileName(account, IsCookieJson(account.RawCookies))}");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync(account.RawCookies);
        }
    }

    private static bool IsCookieJson(string value) =>
        value.TrimStart().StartsWith('[') || value.TrimStart().StartsWith('{');

    private static string CookieFileName(SavedAccount account, bool json)
    {
        string name = string.Concat(account.Username.Take(60).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return $"{(name.Length > 0 ? name : "account")}_cookies.{(json ? "json" : "txt")}";
    }

    private async void BulkExportNfa_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var selected = GetSelectedAccounts();
        var now = DateTimeOffset.UtcNow;
        var codes = selected.Where(a => !string.IsNullOrWhiteSpace(a.AccessToken) && !IsExpiredAccount(a, now))
            .Select(a => a.AccessToken!).ToArray();
        if (codes.Length == 0)
        {
            ShowNotice("Không có NFA còn hạn để xuất. Hãy làm mới tài khoản trước.", error: true);
            return;
        }
        try
        {
            var file = await PickSaveFileAsync("Xuất NFA đã chọn", "minecraft-nfa.txt",
                new FilePickerFileType("File văn bản") { Patterns = ["*.txt"] });
            if (file == null) return;
            await WriteTextAsync(file, string.Join(Environment.NewLine, codes));
            int skipped = selected.Length - codes.Length;
            AddLog(ActivityEvent.NfaExported, ActivityLevel.Success, itemCount: codes.Length);
            ShowNotice($"Đã xuất {codes.Length} NFA" + (skipped > 0 ? $" · bỏ qua {skipped} tài khoản chưa có NFA hoặc đã hết hạn." : "."), success: true);
        }
        catch (Exception ex)
        {
            AddLog(ActivityEvent.FileReadFailed, ActivityLevel.Error, SessionActivityLog.ClassifyFailure(ex));
            ShowNotice("Chưa xuất được NFA. Kiểm tra quyền ghi và thử lại.", error: true);
        }
    }

    private void StarRepo_Click(object sender, RoutedEventArgs e)
    {
        string targetUrl = "https://github.com/GauCandy/Minecraft_Acccout_Manager";
        try
        {
            OpenExternal(targetUrl);
            ShowNotice("Đã mở GitHub. Cảm ơn bạn đã ghé thăm ♡", success: true);

        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.UnexpectedFailure, ex);
            ShowNotice("Chưa mở được trình duyệt. Bạn có thể ghé GitHub của dự án để xem nhé.", error: true);
        }
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        activityLog.Clear();
        LogEntries.Children.Clear();
        AddLog(ActivityEvent.LogsCleared);
    }
    #endregion

    #region Proxy Manager View & Operations
    private const int ProxiesPerPage = 36;
    private readonly HashSet<string> selectedProxyIds = [];
    private List<SavedProxy> filteredProxies = [];
    private int proxyPage;
    private bool proxyGalleryReady;

    private void ReloadProxyList()
    {
        proxies = ProxyStore.LoadAll();
        CategoryProxyCount.Text = proxies.Count.ToString();
        proxyGalleryReady = true;
        RefreshProxyGallery();
    }

    private static bool ProxyHasFailed(SavedProxy proxy) =>
        proxy.FailureKind is not (ProxyCheckFailure.None or ProxyCheckFailure.Canceled);

    private void RefreshProxyGallery()
    {
        if (workspaceCategory == 1) UpdateFilterCaption();
        string term = proxySearch.Trim();
        filteredProxies = proxies.Where(proxy =>
        {
            bool matchesStatus = ProxyStatusFilter.SelectedIndex switch
            {
                1 => proxy.Status == "Hoạt động",
                2 => ProxyHasFailed(proxy),
                3 => proxy.Status != "Hoạt động" && !ProxyHasFailed(proxy),
                _ => true
            };
            return matchesStatus && (term.Length == 0 ||
                ProxyStore.GetDisplayAddress(proxy.Address).Contains(term, StringComparison.OrdinalIgnoreCase));
        }).ToList();
        selectedProxyIds.IntersectWith(filteredProxies.Select(proxy => proxy.Id));
        RenderProxyPage();
    }

    private void RenderProxyPage()
    {
        int total = filteredProxies.Count;
        int pages = Math.Max(1, (total + ProxiesPerPage - 1) / ProxiesPerPage);
        proxyPage = Math.Clamp(proxyPage, 0, pages - 1);
        int start = proxyPage * ProxiesPerPage;
        ProxyListContainer.Children.Clear();
        foreach (var proxy in filteredProxies.Skip(start).Take(ProxiesPerPage))
            ProxyListContainer.Children.Add(CreateProxyCard(proxy));
        UpdateProxyColumns(ProxyListContainer.Bounds.Width);
        EmptyProxyPlaceholder.IsVisible = total == 0;
        EmptyProxyTitle.Text = proxies.Count == 0 ? "Chưa có proxy" : "Không tìm thấy proxy";
        EmptyProxyHint.Text = proxies.Count == 0 ? "Bấm Thêm proxy để nhập danh sách." : "Thử địa chỉ khác hoặc đổi bộ lọc.";
        string range = total == 0 ? "0 kết quả" : $"{start + 1}–{Math.Min(start + ProxiesPerPage, total)} / {total} proxy";
        ProxyPageSummaryText.Text = $"{range}  ·  {proxies.Count(p => p.Status == "Hoạt động")} hoạt động trong kho";
        ProxyPageNavigation.IsVisible = pages > 1;
        ProxyPageText.Text = $"Trang {proxyPage + 1}/{pages}";
        PreviousProxyPageButton.IsEnabled = proxyPage > 0;
        NextProxyPageButton.IsEnabled = proxyPage + 1 < pages;
        UpdateProxySelection();
    }

    private void ProxyList_SizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateProxyColumns(e.NewSize.Width);

    private void UpdateProxyColumns(double width) =>
        ProxyListContainer.Columns = GalleryColumnCount(width, filteredProxies.Count);

    private void ProxyFiltersChanged()
    {
        if (!proxyGalleryReady) return;
        proxyPage = 0;
        RefreshProxyGallery();
        ProxyScroll.Offset = default;
    }

    private void ProxyStatusFilter_Changed(object? sender, SelectionChangedEventArgs e) => ProxyFiltersChanged();
    private void PreviousProxyPage_Click(object? sender, RoutedEventArgs e) => MoveProxyPage(-1);
    private void NextProxyPage_Click(object? sender, RoutedEventArgs e) => MoveProxyPage(1);

    private void MoveProxyPage(int delta)
    {
        proxyPage += delta;
        RenderProxyPage();
        ProxyScroll.Offset = default;
    }

    private void ProxySelectAll_Click(object? sender, RoutedEventArgs e)
    {
        if (selectedProxyIds.Count == filteredProxies.Count) selectedProxyIds.Clear();
        else selectedProxyIds.UnionWith(filteredProxies.Select(proxy => proxy.Id));
        RenderProxyPage();
        ProxySelectAll.Focus();
    }

    private void UpdateProxySelection()
    {
        int count = selectedProxyIds.Count;
        ProxySelectAll.IsEnabled = filteredProxies.Count > 0;
        ProxySelectAll.IsChecked = count == 0 ? false : count == filteredProxies.Count ? true : null;
        ProxySelectedCountText.Text = $"Đã chọn {count} proxy";
        ProxySelectionActions.IsVisible = count > 0;
        ProxyPageSummaryText.IsVisible = count == 0;
        TestSelectedProxiesButton.IsEnabled = !isTestingProxies;
    }

    private async void DeleteSelectedProxies_Click(object? sender, RoutedEventArgs e)
    {
        var ids = selectedProxyIds.ToHashSet();
        if (ids.Count == 0 || !await ConfirmDeletionAsync("Xóa proxy đã chọn?", $"Xóa {ids.Count} proxy khỏi thư viện?", "Xóa proxy")) return;
        var stored = ProxyStore.LoadAll();
        int removed = stored.RemoveAll(proxy => ids.Contains(proxy.Id));
        if (!ProxyStore.SaveAll(stored))
        {
            ShowNotice("Chưa lưu được thay đổi.", error: true);
            return;
        }
        AddLog(ActivityEvent.ProxyRemoved, ActivityLevel.Success, itemCount: removed);
        ReloadProxyList();
        ShowNotice($"Đã xóa {removed} proxy.", success: true);
    }

    private Border CreateProxyCard(SavedProxy proxy)
    {
        var card = new Border
        {
            Background = Brush("MoonSurface"),
            BorderBrush = Brush("MoonBorder"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Height = 148,
            Margin = new Thickness(5)
        };

        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(12, 10, 10, 7)
        };
        var proxyAddress = ProxyStore.GetDisplayAddress(proxy.Address);
        var body = new Button
        {
            Content = grid,
            Classes = { "proxy-body" },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        void SetSelectedStyle()
        {
            bool selected = selectedProxyIds.Contains(proxy.Id);
            card.Background = Brush(selected ? "MoonSelected" : "MoonSurface");
            card.BorderBrush = Brush(selected ? "MoonAccent" : "MoonBorder");
            card.BorderThickness = new Thickness(selected ? 2 : 1);
            Avalonia.Automation.AutomationProperties.SetName(body, $"{(selected ? "Bỏ chọn" : "Chọn")} {proxyAddress}");
        }
        body.Click += (_, _) =>
        {
            if (!selectedProxyIds.Remove(proxy.Id)) selectedProxyIds.Add(proxy.Id);
            SetSelectedStyle();
            UpdateProxySelection();
        };
        SetSelectedStyle();
        layout.Children.Add(body);

        var info = new StackPanel { Spacing = 3, Margin = new Thickness(0, 2, 6, 0) };
        var addr = new TextBlock
        {
            Text = proxyAddress,
            TextWrapping = TextWrapping.NoWrap,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush("MoonText"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var meta = new TextBlock
        {
            Text = proxy.LastChecked.HasValue
                ? $"Đã kiểm tra: {proxy.LastChecked.Value.ToLocalTime():dd/MM HH:mm:ss}  ·  Độ trễ: {proxy.LatencyText}"
                : "Chưa kiểm tra",
            FontSize = 11,
            Foreground = Brush("MoonMuted"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var clientIds = ClientsWithProxy(proxy.Id);
        if (clientIds.Count == 0) info.Children.Add(addr);
        else
        {
            var title = new DockPanel();
            var linked = MakeChip("Đã gắn", "MoonSuccessSurface", "MoonSuccess", 10);
            linked.Margin = new Thickness(6, 0, 0, 0);
            ToolTip.SetTip(linked, $"Client: {string.Join(", ", clientIds)}. Dùng cho kết nối server mới.");
            DockPanel.SetDock(linked, Dock.Right);
            title.Children.Add(linked);
            title.Children.Add(addr);
            info.Children.Add(title);
        }
        info.Children.Add(meta);
        ToolTip.SetTip(info, addr.Text);
        grid.Children.Add(info);

        var (statusBackground, statusForeground) = proxy.Status switch
        {
            "Hoạt động" => ("MoonSuccessSurface", "MoonSuccess"),
            "Chưa kiểm tra" or "Đã hủy" => ("MoonRaised", "MoonMuted"),
            _ when proxy.FailureKind is ProxyCheckFailure.Blocked or ProxyCheckFailure.RateLimited or ProxyCheckFailure.RemoteError
                => ("MoonWarningSurface", "MoonWarning"),
            _ => ("MoonDangerSurface", "MoonDanger")
        };
        var statusBadge = new Border
        {
            Background = Brush(statusBackground),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var statusText = new TextBlock
        {
            Text = checkingProxyIds.Contains(proxy.Id) ? "Đang kiểm tra…" : proxy.Status,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 150,
            Foreground = Brush(statusForeground)
        };
        statusBadge.Child = statusText;
        Grid.SetRow(statusBadge, 1);
        grid.Children.Add(statusBadge);

        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 7 };
        var testBtn = new Button
        {
            Content = "Kiểm tra",
            IsEnabled = !isTestingProxies && !checkingProxyIds.Contains(proxy.Id),
            [ToolTip.TipProperty] = "Kiểm tra kết nối qua proxy tới Minecraft",
            Padding = new Thickness(10, 0),
            FontSize = 11,
            Height = 32,
            BorderBrush = Brush("MoonBorder"),
            Background = Brush("MoonSurface")
        };
        testBtn.Click += async (_, _) =>
        {
            if (isTestingProxies || !checkingProxyIds.Add(proxy.Id)) return;
            testBtn.IsEnabled = false;
            statusText.Text = "Đang kiểm tra…";
            AddLog(ActivityEvent.ProxyCheckStarted, itemCount: 1);
            try
            {
                await ProxyStore.TestProxyAsync(proxy);
                bool saveFailed = PersistProxyResult(proxy);
                LogProxyResult(proxy);
                ShowNotice(saveFailed ? "Đã kiểm tra nhưng chưa lưu được kết quả. Bạn kiểm tra quyền thư mục lưu trữ rồi thử lại nhé." : proxy.ErrorDescription,
                    error: saveFailed || proxy.FailureKind != ProxyCheckFailure.None, success: !saveFailed && proxy.FailureKind == ProxyCheckFailure.None);
            }
            finally
            {
                checkingProxyIds.Remove(proxy.Id);
                ReloadProxyList();
            }
        };
        var delBtn = new Button
        {
            Content = "Xóa",
            Padding = new Thickness(10, 0),
            FontSize = 11,
            Height = 32,
            Background = Brushes.Transparent,
            Foreground = Brush("MoonDanger")
        };
        delBtn.Click += (_, _) =>
        {
            ProxyStore.Delete(proxy.Id);
            AddLog(ActivityEvent.ProxyRemoved, ActivityLevel.Success);
            ReloadProxyList();
            ShowNotice("Đã xóa proxy khỏi kho.", success: true);
        };
        if (ProxyStore.CreateWebProxy(proxy.Address) is System.Net.WebProxy { Address.Scheme: "socks5" })
        {
            var attach = new Button
            {
                Content = "Gắn vào game", FontSize = 11, Padding = new Thickness(10, 0), Height = 32,
                Background = Brush("MoonSelected"),
                [ToolTip.TipProperty] = "Gắn proxy này vào Minecraft đang mở"
            };
            Avalonia.Automation.AutomationProperties.SetName(attach, $"Gắn proxy {addr.Text} vào Minecraft");
            attach.Click += async (_, _) => await OpenGameProxyAsync(proxy);
            actions.Children.Add(attach);
            Grid.SetColumn(testBtn, 1);
        }
        actions.Children.Add(testBtn);
        Grid.SetColumn(delBtn, 3);
        actions.Children.Add(delBtn);
        ToolTip.SetTip(statusBadge, proxy.LastChecked.HasValue ? proxy.ErrorDescription : "Chưa kiểm tra");
        var footer = new Border
        {
            Child = actions,
            Background = Brush("MoonInset"),
            CornerRadius = new CornerRadius(0, 0, 10, 10),
            Padding = new Thickness(9, 6),
            Margin = new Thickness(1)
        };
        Grid.SetRow(footer, 1);
        layout.Children.Add(footer);
        card.Child = layout;
        return card;
    }

    private void OpenProxyAdd_Click(object sender, RoutedEventArgs e)
    {
        ProxyAddOverlay.IsVisible = true;
        if (ProxyManualForm.IsVisible) ProxyHostInput.Focus();
        else ProxyInputText.Focus();
    }

    private void CloseProxyAdd_Click(object sender, RoutedEventArgs e)
    {
        ProxyAddOverlay.IsVisible = false;
        OpenProxyAddButton.Focus();
    }

    private void ProxyManualMode_Click(object sender, RoutedEventArgs e)
    {
        ProxyManualModeButton.Background = Brush("MoonSelected");
        ProxyBulkModeButton.Background = Brush("MoonRaised");
        ProxyManualForm.IsVisible = true;
        ProxyBulkInput.IsVisible = ProxyBulkActions.IsVisible = false;
        ProxyHostInput.Focus();
    }

    private void ProxyBulkMode_Click(object sender, RoutedEventArgs e)
    {
        ProxyBulkModeButton.Background = Brush("MoonSelected");
        ProxyManualModeButton.Background = Brush("MoonRaised");
        ProxyManualForm.IsVisible = false;
        ProxyBulkInput.IsVisible = ProxyBulkActions.IsVisible = true;
        ProxyInputText.Focus();
    }

    private void AddManualProxy_Click(object sender, RoutedEventArgs e)
    {
        var host = (ProxyHostInput.Text ?? "").Trim().Trim('[', ']');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            ShowNotice("Nhập địa chỉ IP hoặc tên miền, không kèm giao thức hay cổng.", error: true);
            ProxyHostInput.Focus();
            return;
        }
        if (!int.TryParse((ProxyPortInput.Text ?? "").Trim(), out var port) || port is < 1 or > 65535)
        {
            ShowNotice("Cổng phải là số từ 1 đến 65535.", error: true);
            ProxyPortInput.Focus();
            return;
        }
        var user = ProxyUserInput.Text ?? "";
        var password = ProxyPasswordInput.Text ?? "";
        if (user.Length == 0 && password.Length > 0)
        {
            ShowNotice("Vui lòng nhập tên đăng nhập khi dùng mật khẩu.", error: true);
            ProxyUserInput.Focus();
            return;
        }
        var scheme = ProxyHttp.IsChecked == true ? "http" : ProxyHttps.IsChecked == true ? "https" : "socks5";
        var authority = host.Contains(':') ? $"[{host}]" : host;
        var credentials = user.Length == 0 ? "" : $"{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(password)}@";
        var address = $"{scheme}://{credentials}{authority}:{port}";
        if (ProxyStore.CreateWebProxy(address) == null)
        {
            ShowNotice("Thông tin proxy chưa hợp lệ. Kiểm tra lại các ô đã nhập.", error: true);
            return;
        }
        var added = ProxyStore.AddFromText(address);
        if (added == 0)
        {
            ShowNotice("Proxy đã tồn tại hoặc chưa lưu được. Thông tin đã nhập được giữ lại.", error: true);
            return;
        }
        AddLog(ActivityEvent.ProxyAdded, ActivityLevel.Success, itemCount: added);
        ProxyHostInput.Clear();
        ProxyPortInput.Clear();
        ProxyUserInput.Clear();
        ProxyPasswordInput.Clear();
        ReloadProxyList();
        ShowNotice("Đã lưu proxy. Bấm kiểm tra để kiểm tra kết nối.", success: true);
    }

    private void AddProxies_Click(object sender, RoutedEventArgs e)
    {
        string text = ProxyInputText.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            AddLog(ActivityEvent.InputRejected, ActivityLevel.Warning, ActivityFailure.InvalidInput);
            ShowNotice("Vui lòng nhập hoặc dán danh sách proxy vào ô.", error: true);
            return;
        }
        int added = ProxyStore.AddFromText(text);
        AddLog(ActivityEvent.ProxyAdded, added > 0 ? ActivityLevel.Success : ActivityLevel.Warning, itemCount: added);
        ProxyInputText.Clear();
        ReloadProxyList();
        ShowNotice($"Đã thêm thành công {added} proxy vào kho lưu trữ.", success: true);
    }

    private async void PasteProxies_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard != null && await Clipboard.TryGetTextAsync() is { } text && !string.IsNullOrWhiteSpace(text))
            {
                ProxyInputText.Text = text;
                ShowNotice("Đã dán danh sách từ Clipboard. Bấm '+ Lưu Proxy' để lưu.", success: true);
            }
        }
        catch (Exception)
        {
            ShowNotice("Clipboard đang bận. Bạn vui lòng thử lại.", error: true);
        }
    }

    private async void DeleteDeadProxies_Click(object sender, RoutedEventArgs e) => await RemoveFailedProxiesAsync();

    private async Task RemoveFailedProxiesAsync()
    {
        var failedIds = ProxyStore.LoadAll().Where(ProxyHasFailed).Select(proxy => proxy.Id).ToHashSet();
        if (failedIds.Count == 0)
        {
            ShowNotice("Không có proxy lỗi để xóa.");
            return;
        }
        if (!await ConfirmDeletionAsync("Xóa tất cả proxy lỗi?",
            $"Sẽ xóa {failedIds.Count} proxy đã kiểm tra và báo lỗi. Thao tác này không thể hoàn tác.",
            "Xóa proxy lỗi")) return;

        var current = ProxyStore.LoadAll();
        int removed = current.RemoveAll(proxy => failedIds.Contains(proxy.Id) && ProxyHasFailed(proxy));
        if (removed == 0)
        {
            ShowNotice("Các proxy đã chọn không còn báo lỗi.");
            return;
        }
        if (!ProxyStore.SaveAll(current))
        {
            ShowNotice("Không lưu được thay đổi. Danh sách proxy chưa được cập nhật.", error: true);
            return;
        }
        AddLog(ActivityEvent.ProxyRemoved, ActivityLevel.Success, itemCount: removed);
        ReloadProxyList();
        ShowNotice($"Đã xóa {removed} proxy lỗi.", success: true);
    }

    private async void ClearAllProxies_Click(object sender, RoutedEventArgs e)
    {
        if (proxies.Count == 0) return;
        if (await ConfirmDeletionAsync("Xóa tất cả proxy?", $"Toàn bộ {proxies.Count} proxy sẽ được xóa khỏi danh sách đã lưu. Thao tác này không thể hoàn tác.", "Xóa tất cả"))
        {
            if (!ProxyStore.SaveAll([]))
            {
                ShowNotice("Không lưu được thay đổi. Danh sách proxy chưa được cập nhật.", error: true);
                return;
            }
            AddLog(ActivityEvent.ProxiesCleared, ActivityLevel.Success);
            ReloadProxyList();
            ShowNotice("Đã xóa toàn bộ proxy.", success: true);
        }
    }

    internal async Task ExerciseFailedProxyDeleteCancellationAsync()
    {
        var before = ProxyStore.LoadAll().Select(proxy => proxy.Id).ToArray();
        var pending = RemoveFailedProxiesAsync();
        if (!ConfirmationOverlay.IsVisible || !ConfirmationMessage.Text!.Contains("10 proxy", StringComparison.Ordinal))
            throw new InvalidOperationException("Failed proxy deletion did not show the confirmation and count.");
        CancelConfirmation_Click(this, new RoutedEventArgs());
        await pending;
        if (ConfirmationOverlay.IsVisible || !before.SequenceEqual(ProxyStore.LoadAll().Select(proxy => proxy.Id)))
            throw new InvalidOperationException("Canceling proxy deletion changed the stored list.");
    }

    private async void TestAllProxies_Click(object sender, RoutedEventArgs e)
    {
        if (isTestingProxies) { proxyTestCts?.Cancel(); return; }
        await TestProxyBatchAsync(proxies.ToArray());
    }

    private async void TestSelectedProxies_Click(object? sender, RoutedEventArgs e)
    {
        if (!isTestingProxies)
            await TestProxyBatchAsync(filteredProxies.Where(proxy => selectedProxyIds.Contains(proxy.Id)).ToArray());
    }

    private async Task TestProxyBatchAsync(SavedProxy[] snapshot)
    {
        if (checkingProxyIds.Count != 0)
        {
            ShowNotice("Đang kiểm tra một proxy. Bạn chờ thao tác đó xong rồi kiểm tra tất cả nhé.");
            return;
        }
        if (snapshot.Length == 0) { ShowNotice("Chưa có proxy nào để kiểm tra.", error: true); return; }
        isTestingProxies = true;
        TestAllProxiesBtn.Content = "⛔ Dừng kiểm tra";
        RenderProxyPage();
        using var source = new CancellationTokenSource();
        proxyTestCts = source;
        var token = source.Token;
        AddLog(ActivityEvent.ProxyCheckStarted, itemCount: snapshot.Length);
        ReportProgress("Kiểm tra proxy", 0, snapshot.Length);
        int storageFailures = 0, checkedCount = 0;
        using var limit = new SemaphoreSlim(8);
        try
        {
            var tasks = snapshot.Select(async proxy =>
            {
                await limit.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    await ProxyStore.TestProxyAsync(proxy, token);
                    if (!token.IsCancellationRequested)
                    {
                        if (PersistProxyResult(proxy)) Interlocked.Increment(ref storageFailures);
                        LogProxyResult(proxy);
                        ReportProgress("Kiểm tra proxy", ++checkedCount, snapshot.Length);
                        ReloadProxyList();
                    }
                }
                finally { limit.Release(); }
            });
            await Task.WhenAll(tasks);
            token.ThrowIfCancellationRequested();
            ShowNotice(storageFailures == 0 ? $"Đã kiểm tra xong {snapshot.Length} proxy!"
                : "Đã kiểm tra nhưng có kết quả chưa lưu được. Bạn kiểm tra quyền thư mục lưu trữ nhé.", error: storageFailures > 0, success: storageFailures == 0);
        }
        catch (OperationCanceledException)
        {
            AddLog(ActivityEvent.ProxyCheckCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);
            ShowNotice("Đã dừng kiểm tra proxy.");
        }
        finally
        {
            isTestingProxies = false;
            FinishProgress("Kiểm tra proxy");
            TestAllProxiesBtn.Content = "Kiểm tra tất cả";
            proxyTestCts = null;
            ReloadProxyList();
        }
    }

    // Returns true only for a storage problem, not for an intentionally discarded stale/deleted result.
    private bool PersistProxyResult(SavedProxy result)
    {
        if (ProxyStore.SaveTestResult(result)) return false;
        var current = ProxyStore.LoadAll().FirstOrDefault(p => p.Id == result.Id);
        if (current == null || current.Address != result.Address || current.LastChecked > result.LastChecked) return false;
        AddLog(ActivityEvent.ProxyResultNotSaved, ActivityLevel.Warning, ActivityFailure.FileAccess);
        return true;
    }
    private void LogProxyResult(SavedProxy proxy)
    {
        var failure = proxy.FailureKind switch
        {
            ProxyCheckFailure.None => ActivityFailure.None,
            ProxyCheckFailure.InvalidAddress => ActivityFailure.InvalidInput,
            ProxyCheckFailure.Timeout => ActivityFailure.Timeout,
            ProxyCheckFailure.AuthRequired => ActivityFailure.ProxyAuthentication,
            ProxyCheckFailure.Blocked => ActivityFailure.ProxyBlocked,
            ProxyCheckFailure.RateLimited => ActivityFailure.RateLimited,
            ProxyCheckFailure.RemoteError => ActivityFailure.RemoteService,
            ProxyCheckFailure.Dns => ActivityFailure.Dns,
            ProxyCheckFailure.Connection => ActivityFailure.Connection,
            ProxyCheckFailure.Tls => ActivityFailure.Tls,
            ProxyCheckFailure.Tunnel => ActivityFailure.ProxyTunnel,
            ProxyCheckFailure.Canceled => ActivityFailure.Canceled,
            _ => ActivityFailure.Unexpected
        };
        AddLog(failure == ActivityFailure.None ? ActivityEvent.ProxyCheckPassed : ActivityEvent.ProxyCheckFailed,
            failure == ActivityFailure.None ? ActivityLevel.Success : ActivityLevel.Error,
            failure, proxy.LastHttpStatus, proxy.LatencyMs >= 0 ? proxy.LatencyMs : null);
    }
    #endregion

    #region Connect account to a running game
    private bool gameInjecting;
    private int gameDialogRevision;
    private string? gameJdk;

    private async Task OpenGameForAccountAsync(SavedAccount account)
    {
        if ((busy && !importingFiles) || gameInjecting || GameOverlay.IsVisible) return;
        gameAccount = account;
        GameClientBox.ItemsSource = Array.Empty<GameProcess>();
        GameOverlaySubtitle.Text = $"Tài khoản: {(string.IsNullOrWhiteSpace(account.Username) ? "(chưa có tên)" : account.Username)}";
        GameLogBorder.IsVisible = false;
        GameOverlay.IsVisible = true;
        GameCloseButton.Focus();
        await ScanGamesAsync();
    }

    private void GameRescan_Click(object sender, RoutedEventArgs e)
    {
        if (gameInjecting || gameAccount == null) return;
        _ = ScanGamesAsync();
    }

    private async void GameConnect_Click(object sender, RoutedEventArgs e)
    {
        if (gameAccount is { } account && gameJdk is { } jdk && GameClientBox.SelectedItem is GameProcess game)
            await InjectIntoAsync(account, jdk, game);
    }

    private void GameClientSelection_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (GameConnectButton != null) UpdateGameClientButtons();
    }

    private void UpdateGameClientButtons()
    {
        GameClientBox.IsEnabled = !gameInjecting && GameClientBox.ItemCount > 0;
        GameConnectButton.IsEnabled = GameClientBox.IsEnabled && GameClientBox.SelectedItem is GameProcess;
    }

    private void GameClose_Click(object sender, RoutedEventArgs e)
    {
        if (gameInjecting) return;
        gameDialogRevision++;
        GameOverlay.IsVisible = false;
        var tile = FindTile(gameAccount?.Id);
        gameAccount = null;
        if (tile != null) tile.FocusGameButton(); else SearchBox.Focus();
    }

    private async Task ScanGamesAsync()
    {
        int revision = ++gameDialogRevision;
        var previous = GameClientBox.SelectedItem as GameProcess;
        GameClientBox.ItemsSource = Array.Empty<GameProcess>();
        UpdateGameClientButtons();
        GameLogBorder.IsVisible = false;
        GameRescanButton.IsEnabled = false;
        GameProgress.IsVisible = true;
        SetGameStatus("Đang tìm Java (JDK) và game đang mở…");

        if (!GameInjector.AgentAvailable)
        {
            GameProgress.IsVisible = false;
            GameRescanButton.IsEnabled = true;
            SetGameStatus("Thiếu thành phần đưa tài khoản vào game (mc-session-agent.jar). Hãy cài lại app từ bộ cài mới nhất.");
            return;
        }

        var jdk = gameJdk = GameInjector.FindJdkBin();
        if (jdk == null)
        {
            GameProgress.IsVisible = false;
            GameRescanButton.IsEnabled = true;
            SetGameStatus("Chưa tìm thấy JDK trên máy. Tính năng này cần một bộ JDK (Java 17 trở lên) để kết nối vào game. "
                + "Bạn cài Temurin/Adoptium JDK rồi bấm “Quét lại”.");
            return;
        }

        List<GameProcess> games;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            games = await GameInjector.FindGamesAsync(jdk, cts.Token);
        }
        catch (Exception ex)
        {
            if (revision != gameDialogRevision) return;
            GameProgress.IsVisible = false;
            GameRescanButton.IsEnabled = true;
            LogError(ActivityEvent.UnexpectedFailure, ex);
            SetGameStatus("Chưa quét được tiến trình game. Bạn thử lại nhé.");
            return;
        }

        if (revision != gameDialogRevision) return;
        GameProgress.IsVisible = false;
        GameRescanButton.IsEnabled = true;

        if (games.Count == 0)
        {
            SetGameStatus("Không thấy Minecraft đang mở. Hãy mở game tới màn hình chính rồi bấm “Quét lại”.");
            return;
        }

        GameClientBox.ItemsSource = games;
        GameClientBox.SelectedItem = games.Count == 1 ? games[0] : games.FirstOrDefault(game => game.Pid == previous?.Pid);
        UpdateGameClientButtons();
        SetGameStatus(GameClientBox.SelectedItem is GameProcess ? "" : "Chọn cửa sổ Minecraft muốn đưa tài khoản vào.");
    }

    private async Task InjectIntoAsync(SavedAccount account, string jdkBin, GameProcess game)
    {
        if (gameInjecting) return;
        if (string.IsNullOrWhiteSpace(account.Uuid))
        {
            SetGameStatus("Tài khoản này chưa có UUID, không đưa vào game được. Hãy làm mới tài khoản trước.");
            return;
        }
        gameInjecting = true;
        UpdateGameClientButtons();
        GameRescanButton.IsEnabled = false;
        GameCloseButton.IsEnabled = false;
        GameProgress.IsVisible = true;
        GameLogBorder.IsVisible = false;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            // A server login only works with a live token. Reuse the saved one while it has time left;
            // refresh (a slow Microsoft round trip) only when it is missing or about to expire.
            string? token = account.AccessToken;
            if (account.CanRefresh && !GameInjector.TokenStillValid(token, TimeSpan.FromMinutes(10)))
            {
                SetGameStatus("Đang làm mới mã đăng nhập cho tài khoản…");
                try
                {
                    string? proxyAddr = ProxyStore.GetNextRotatingProxy()?.Address;
                    var progress = new Progress<string>(message => activityLog.Trace("Game account refresh", message));
                    var result = await RefreshAccountCoreAsync(account, proxyAddr, progress, cts.Token);
                    token = result.AccessToken;
                    CookieStore.UpdateStatus(account.Id, "Hoạt động", result.AccessToken, proxyAddr);
                    ReloadAccountsList(account.Id);
                }
                catch (Exception ex)
                {
                    LogError(ActivityEvent.RefreshFailed, ex);
                    if (string.IsNullOrEmpty(token))
                    {
                        SetGameStatus("Chưa làm mới được mã đăng nhập và tài khoản chưa có mã cũ. Bạn kiểm tra cookie/refresh token rồi thử lại.");
                        return;
                    }
                }
            }
            if (string.IsNullOrEmpty(token))
            {
                SetGameStatus("Tài khoản chưa có mã đăng nhập (token). Hãy làm mới tài khoản trước.");
                return;
            }

            SetGameStatus($"Đang đưa tài khoản vào {game.Label}…");
            string windowTitle = account.Username + GameInjector.WindowTitleSuffix;
            byte[]? windowIcon = await BuildWindowIconAsync(account);
            var inject = await GameInjector.InjectAsync(jdkBin, game.Pid, account.Username, account.Uuid, token,
                windowTitle, windowIcon, cts.Token);

            GameLogText.Text = string.IsNullOrWhiteSpace(inject.Log) ? (inject.Ok ? "Hoàn tất." : "Không rõ lý do.") : inject.Log;
            GameLogBorder.IsVisible = true;
            if (inject.Ok)
            {
                SetGameStatus($"✓ Đã đưa {account.Username} vào game. Vào server ngay bây giờ sẽ dùng tài khoản này.");
                var updated = game with { Label = GameInjector.GameLabel(account.Username, game.Version) };
                GameClientBox.ItemsSource = GameClientBox.Items.OfType<GameProcess>()
                    .Select(client => client.Pid == game.Pid ? updated : client).ToList();
                GameClientBox.SelectedItem = updated;
                AddLog(ActivityEvent.TokenCopied, ActivityLevel.Success);
                ShowNotice($"Đã đưa {account.Username} vào game đang mở.", success: true);
            }
            else
            {
                SetGameStatus("Chưa đưa được tài khoản vào game. Xem chi tiết bên dưới.");
                AddLog(ActivityEvent.ProcessingFailed, ActivityLevel.Warning, ActivityFailure.Unexpected);
            }
        }
        catch (OperationCanceledException)
        {
            SetGameStatus("Quá thời gian chờ khi đưa tài khoản vào game. Bạn thử lại nhé.");
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.UnexpectedFailure, ex);
            SetGameStatus("Có lỗi khi đưa tài khoản vào game. Bạn thử lại nhé.");
        }
        finally
        {
            gameInjecting = false;
            UpdateGameClientButtons();
            GameRescanButton.IsEnabled = true;
            GameCloseButton.IsEnabled = true;
            GameProgress.IsVisible = false;
        }
    }

    /// <summary>The account's skin face as packed RGBA icon data for the game window, or null if unavailable.</summary>
    private static async Task<byte[]?> BuildWindowIconAsync(SavedAccount account)
    {
        string skinId = !string.IsNullOrWhiteSpace(account.Uuid) ? account.Uuid : account.Username;
        if (string.IsNullOrWhiteSpace(skinId)) return null;
        try
        {
            var bitmap = await LoadAvatarAsync(skinId, 64);
            if (bitmap == null) return null;
            int w = bitmap.PixelSize.Width, h = bitmap.PixelSize.Height;
            if (w <= 0 || h <= 0 || w > 512 || h > 512) return null;

            var pixels = new byte[w * h * 4];
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
            try { bitmap.CopyPixels(new PixelRect(0, 0, w, h), pin.AddrOfPinnedObject(), pixels.Length, w * 4); }
            finally { pin.Free(); }

            // Avalonia hands back BGRA unless the bitmap says RGBA; GLFW wants straight RGBA.
            bool bgra = bitmap.Format != Avalonia.Platform.PixelFormats.Rgba8888;
            bool premultiplied = bitmap.AlphaFormat == Avalonia.Platform.AlphaFormat.Premul;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (bgra) (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
                byte a = pixels[i + 3];
                if (premultiplied && a is > 0 and < 255)
                    for (int c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, pixels[i + c] * 255 / a);
            }
            return GameInjector.PackIcon(pixels, w, h);
        }
        catch
        {
            return null; // the icon is cosmetic; never block the account swap over it
        }
    }

    private void SetGameStatus(string message)
    {
        GameStatusText.Text = message;
        GameStatusText.IsVisible = message.Length > 0;
    }
    #endregion

    #region UI Helpers & Logging
    private void SetBusy(bool value)
    {
        busy = value;
        foreach (var tile in AccountsListContainer.Children.OfType<AccountTile>())
            tile.SetActionsAvailable(!value || importingFiles);
        WorkProgress.IsVisible = value;
        WorkProgress.IsIndeterminate = value;
        AddAccountButton.IsEnabled = !value;
        BulkRefreshButton.IsEnabled = !value || bulkRunning;
        RefreshAllAccountsButton.IsEnabled = !value || activeRefreshButton == RefreshAllAccountsButton;
        RefreshExpiredAccountsButton.IsEnabled = !value || activeRefreshButton == RefreshExpiredAccountsButton;
        BulkCopyButton.IsEnabled = !value;
        BulkTagButton.IsEnabled = !value;
        BulkDeleteAccountsButton.IsEnabled = !value;
        SelectAllCheck.IsEnabled = !value;
        UpdateExportButtons();
    }

    private static string FriendlyFailure(Exception exception) => SessionActivityLog.ClassifyFailure(exception) switch
    {
        ActivityFailure.Timeout => "Kết nối mất quá nhiều thời gian. Bạn thử lại nhé.",
        ActivityFailure.Canceled => "Thao tác đã được dừng.",
        ActivityFailure.InvalidInput => "Dữ liệu chưa hợp lệ. Bạn kiểm tra lại file hoặc định dạng proxy nhé.",
        ActivityFailure.AuthenticationRequired => "Cookie đã hết hạn hoặc tài khoản cần xác minh. Bạn đăng nhập lại rồi thử nhé.",
        ActivityFailure.NoGameLicense => "Tài khoản chưa có quyền sử dụng Minecraft Java.",
        ActivityFailure.FileAccess => "Chưa truy cập được file. Bạn kiểm tra quyền thư mục rồi thử lại nhé.",
        ActivityFailure.ProxyAuthentication => "Proxy yêu cầu xác thực. Bạn kiểm tra tài khoản và mật khẩu proxy nhé.",
        ActivityFailure.ProxyBlocked => "Dịch vụ đích đang từ chối truy cập qua proxy này.",
        ActivityFailure.RateLimited => "IP hiện tại đang bị rate limit (HTTP 429). Bạn chờ vài phút hoặc đổi IP/Proxy rồi thử lại nhé.",
        ActivityFailure.InvalidServiceResponse => "Dịch vụ trả về dữ liệu chưa hợp lệ. Bạn thử lại nhé.",
        ActivityFailure.Network or ActivityFailure.Dns or ActivityFailure.Connection or ActivityFailure.Tls or ActivityFailure.ProxyTunnel
            => "Chưa kết nối được dịch vụ. Bạn kiểm tra mạng, loại proxy và cổng kết nối nhé.",
        _ => "Thao tác chưa hoàn tất. Bạn có thể xuất log trong mục Nhật ký để báo lỗi."
    };
    private void LogProgress(string message)
    {
        activityLog.Trace("Progress", message);
        var step = SessionActivityLog.ProgressEvent(message);
        if (step.HasValue) AddLog(step.Value);
    }

    private void LogError(ActivityEvent evt, Exception exception, long? durationMs = null)
    {
        activityLog.TraceException(evt.ToString(), exception);
        AddLog(evt, ActivityLevel.Error, SessionActivityLog.ClassifyFailure(exception), SessionActivityLog.GetHttpStatus(exception), durationMs);
    }

    private void AddLog(ActivityEvent evt, ActivityLevel level = ActivityLevel.Info,
        ActivityFailure failure = ActivityFailure.None, int? httpStatus = null,
        long? durationMs = null, int? itemCount = null, ActivityEvent? step = null)
        => AppendLogEntry(activityLog.Record(evt, level, failure, httpStatus, durationMs, itemCount, step));

    private void AppendLogEntry(ActivityEntry entry, IReadOnlyList<LogIssue>? issues = null,
        string itemHeading = "Tên file", string itemDescription = "file lỗi")
    {
        bool follow = LogScroll.ScrollBarMaximum.Y - LogScroll.Offset.Y < 20;
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("58,*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(8, 9)
        };
        row.Children.Add(new TextBlock { Text = entry.Time.ToLocalTime().ToString("HH:mm:ss"), Foreground = Brush("MoonMuted"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var message = new TextBlock { Text = entry.Message, FontSize = 13, Foreground = Brush("MoonText"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(message, 1);
        row.Children.Add(message);

        var details = new StackPanel();
        if (entry.Failure != ActivityFailure.None || entry.HttpStatus != null || entry.DurationMs != null || entry.ItemCount != null)
            details.Children.Add(new TextBlock { Text = entry.Detail, FontSize = 11, Foreground = Brush("MoonMuted"), Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
        if (issues is { Count: > 0 })
        {
            // Item names and their reasons are available only in the current UI session.
            details.Children.Add(BuildIssueDetails(issues, itemHeading, itemDescription));
        }
        Grid.SetRow(details, 1);
        Grid.SetColumn(details, 1);
        Grid.SetColumnSpan(details, 2);
        row.Children.Add(details);

        var (label, background, ink) = entry.Level switch
        {
            ActivityLevel.Error => ("Lỗi", "MoonDangerSurface", "MoonDanger"),
            ActivityLevel.Warning => ("Cảnh báo", "MoonWarningSurface", "MoonWarning"),
            ActivityLevel.Success => ("Thành công", "MoonSuccessSurface", "MoonSuccess"),
            _ => ("Thông tin", "MoonRaised", "MoonMuted")
        };
        var badge = MakeChip(label, background, ink, 11);
        badge.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(badge, 2);
        row.Children.Add(badge);
        ToolTip.SetTip(row, entry.Detail);
        LogEntries.Children.Add(new Border { Child = row, BorderThickness = new Thickness(0,0,0,1), BorderBrush = Brush("MoonBorder") });
        while (LogEntries.Children.Count > SessionActivityLog.MaxEntries) LogEntries.Children.RemoveAt(0);
        RefreshLogMetadata();
        if (follow) LogScroll.ScrollToEnd();
    }

    private Control BuildIssueDetails(IReadOnlyList<LogIssue> issues, string itemHeading, string itemDescription)
    {
        const int visibleCount = 6;
        var rows = new StackPanel();
        rows.Children.Add(IssueRow(itemHeading, "Nguyên nhân", isHeader: true));
        foreach (var issue in issues.Take(visibleCount))
            rows.Children.Add(IssueRow(issue.Item, issue.Reason));

        if (issues.Count > visibleCount)
        {
            var more = new StackPanel { IsVisible = false };
            string showMore = $"Xem thêm {issues.Count - visibleCount} {itemDescription}";
            var toggle = new Button
            {
                Content = showMore, HorizontalAlignment = HorizontalAlignment.Left,
                Foreground = Brush("MoonAccent"), Background = Brush("MoonRaised"),
                Padding = new Thickness(10, 5), Margin = new Thickness(0, 6, 0, 0)
            };
            toggle.Click += (_, _) =>
            {
                if (more.Children.Count == 0)
                    foreach (var issue in issues.Skip(visibleCount))
                        more.Children.Add(IssueRow(issue.Item, issue.Reason));
                more.IsVisible = !more.IsVisible;
                toggle.Content = more.IsVisible ? "Thu gọn" : showMore;
            };
            rows.Children.Add(toggle);
            rows.Children.Add(more);
        }

        return new Border
        {
            Child = rows, Background = Brush("MoonInset"), CornerRadius = new CornerRadius(7),
            Padding = new Thickness(12, 4), Margin = new Thickness(0, 8, 0, 1)
        };
    }

    private Control IssueRow(string name, string reason, bool isHeader = false)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), ColumnSpacing = 14 };
        row.ColumnDefinitions[0].MaxWidth = 300;
        TextBlock Cell(string value)
        {
            TextBlock cell = isHeader ? new TextBlock() : new SelectableTextBlock();
            cell.Text = value;
            cell.Foreground = Brush(isHeader ? "MoonMuted" : "MoonText");
            cell.FontSize = isHeader ? 11 : 12;
            cell.FontWeight = isHeader ? FontWeight.SemiBold : FontWeight.Normal;
            cell.TextWrapping = TextWrapping.Wrap;
            return cell;
        }
        row.Children.Add(Cell(name));
        var explanation = Cell(reason);
        Grid.SetColumn(explanation, 1);
        row.Children.Add(explanation);
        return new Border
        {
            Child = row, Padding = new Thickness(0, 6),
            BorderBrush = Brush("MoonBorder"), BorderThickness = new Thickness(0, isHeader ? 0 : 1, 0, 0)
        };
    }

    private void RefreshLogMetadata()
    {
        int count = activityLog.Entries.Count;
        CategoryLogCount.Text = count.ToString();
        LogSessionText.Text = $"{count} sự kiện";
        ToolTip.SetTip(LogSessionText, $"Phiên {activityLog.SessionId}");
    }

    private async void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = await PickSaveFileAsync("Xuất nhật ký debug", $"minecraft-debug-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                new FilePickerFileType("Nhật ký (*.txt)") { Patterns = ["*.txt"] });
            if (file == null) return;
            await WriteTextAsync(file, activityLog.ToDebugReport());
            AddLog(ActivityEvent.LogExported, ActivityLevel.Success);
            ShowNotice("Đã xuất nhật ký.", success: true);
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.FileReadFailed, ex);
            ShowNotice("Chưa xuất được nhật ký. Hãy chọn thư mục có quyền ghi.", error: true);
        }
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(activityLog.DirectoryPath);
            OpenExternal(activityLog.DirectoryPath);
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.FileReadFailed, ex);
            ShowNotice("Chưa mở được thư mục nhật ký.", error: true);
        }
    }

    internal void RecordUnhandledException(Exception exception)
    {
        activityLog.TraceException(nameof(ActivityEvent.UnexpectedFailure), exception);
        var entry = activityLog.Record(ActivityEvent.UnexpectedFailure, ActivityLevel.Error,
            SessionActivityLog.ClassifyFailure(exception), SessionActivityLog.GetHttpStatus(exception));
        Dispatcher.UIThread.Post(() => AppendLogEntry(entry));
    }

    internal void RecordShutdown() => activityLog.Record(ActivityEvent.AppClosed);
    private readonly DispatcherTimer noticeTimer = new();
    private readonly Dictionary<string, (int Done, int Total)> runningProgress = new();

    private void ReportProgress(string operation, int done, int total)
    {
        runningProgress[operation] = (done, total);
        RenderProgress(operation, done, total);
    }

    private void FinishProgress(string operation)
    {
        runningProgress.Remove(operation);
        if (runningProgress.Count == 0) FloatingProgress.IsVisible = false;
        else
        {
            var next = runningProgress.Last();
            RenderProgress(next.Key, next.Value.Done, next.Value.Total);
        }
    }

    private void RenderProgress(string operation, int done, int total)
    {
        FloatingProgressTitle.Text = operation;
        FloatingProgressCount.Text = $"{done}/{total}";
        FloatingProgressBar.Maximum = total;
        FloatingProgressBar.Value = done;
        FloatingProgress.IsVisible = true;
    }

    private void HideNotice(object? sender, EventArgs e)
    {
        noticeTimer.Stop();
        FloatingNotice.IsVisible = false;
    }

    private void ShowNotice(string message, bool error = false, bool success = false)
    {
        NoticeText.Text = message;
        NoticeIcon.Foreground = Brush(error ? "MoonWarning" : success ? "MoonSuccess" : "MoonAccent");
        NoticeIcon.Text = error ? "!" : success ? "✓" : "●";
        FloatingNotice.IsVisible = true;
        noticeTimer.Stop();
        noticeTimer.Interval = TimeSpan.FromSeconds(error ? 7 : 4);
        noticeTimer.Tick -= HideNotice;
        noticeTimer.Tick += HideNotice;
        noticeTimer.Start();
    }

    private void Window_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (updaterRestarting) return;
        if (updateInProgress)
        {
            e.Cancel = true;
            closeAfterUpdateCancel = true;
            updateCancellation?.Cancel();
            return;
        }
        if (!busy) return;
        e.Cancel = true;
        closeAfterCancellation = true;
        cancellation?.Cancel();
    }

    private async Task<bool> ConfirmDeletionAsync(string title, string message, string action)
    {
        if (pendingConfirmation != null) return false;
        var completion = new TaskCompletionSource<bool>();
        pendingConfirmation = completion;
        var previousFocus = FocusManager?.GetFocusedElement();
        ConfirmationTitle.Text = title;
        ConfirmationMessage.Text = message;
        ConfirmationDeleteButton.Content = action;
        ConfirmationOverlay.IsVisible = true;
        ConfirmationCancelButton.Focus();
        try { return await completion.Task; }
        finally
        {
            ConfirmationOverlay.IsVisible = false;
            pendingConfirmation = null;
            previousFocus?.Focus();
        }
    }

    private void CancelConfirmation_Click(object sender, RoutedEventArgs e) => pendingConfirmation?.TrySetResult(false);
    private void AcceptConfirmation_Click(object sender, RoutedEventArgs e) => pendingConfirmation?.TrySetResult(true);
    private void VersionEgg_Click(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (updateInProgress) return;
        var now = Stopwatch.GetTimestamp();
        if (versionEggLastClick == 0 || Stopwatch.GetElapsedTime(versionEggLastClick, now) > TimeSpan.FromSeconds(2))
            versionEggClicks = 0;
        versionEggLastClick = now;
        if (++versionEggClicks < 5) return;
        versionEggClicks = 0;
        ToggleUpdatePreview();
    }
    private void ToggleUpdatePreview()
    {
        isUpdatePreview = !isUpdatePreview;
        AddLog(isUpdatePreview ? ActivityEvent.UpdatePreviewEnabled : ActivityEvent.UpdatePreviewDisabled);
        if (isUpdatePreview)
        {
            var current = Version.Parse(CurrentVersion);
            var sample = new Version(current.Major, current.Minor, Math.Max(0, current.Build) + 1);
            UpdateBadgeText.Text = $"Cập nhật v{sample}";
            UpdateBadge.IsVisible = true;
            ToolTip.SetTip(UpdateBadge, "Đang xem thử giao diện thông báo cập nhật");
            ShowNotice("Bạn tìm thấy easter egg rồi ♡ Bấm nút cập nhật màu cam để xem thử. Bấm phiên bản 5 lần nữa để tắt.");
        }
        else
        {
            UpdateBadgeText.Text = latestAvailableVersion == null ? "Có bản mới" : $"Cập nhật v{latestAvailableVersion}";
            UpdateBadge.IsVisible = !(latestAvailableVersion == null);
            ToolTip.SetTip(UpdateBadge, "Nhấp để xem bản cập nhật mới");
            ShowNotice("Đã tắt xem thử. Thông báo cập nhật trở về trạng thái thực tế.");
        }

    }
    private void OpenAuthor_Click(object sender, RoutedEventArgs e)
    {
        AuthorOverlay.IsVisible = true;
        AuthorCloseButton.Focus();
    }

    private void CloseAuthor_Click(object sender, RoutedEventArgs e)
    {
        AuthorOverlay.IsVisible = false;
        AuthorButton.Focus();
    }

    private void AuthorBackdrop_MouseDown(object sender, PointerPressedEventArgs e)
    {
        if (e.Source == AuthorOverlay) CloseAuthor_Click(sender, e);
    }

    private void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && GameProxyOverlay.IsVisible)
        {
            CloseGameProxy_Click(sender, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && ProxyAddOverlay.IsVisible)
        {
            CloseProxyAdd_Click(this, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && ImportOverlay.IsVisible)
        {
            ImportCancel_Click(this, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && GameOverlay.IsVisible)
        {
            if (!gameInjecting) GameClose_Click(this, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && TagOverlay.IsVisible)
        {
            TagOverlay.IsVisible = false;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && LoginOverlay.IsVisible)
        {
            cancellation?.Cancel();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && ConfirmationOverlay.IsVisible)
        {
            pendingConfirmation?.TrySetResult(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && UpdateOverlay.IsVisible)
        {
            UpdateLater_Click(this, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && AuthorOverlay.IsVisible)
        {
            CloseAuthor_Click(this, e);
            e.Handled = true;
            return;
        }
    }
    private void GitHubCredit_Click(object sender, RoutedEventArgs e)
    {
        try { OpenExternal("https://github.com/GauCandy"); }
        catch { ShowNotice("Truy cập github.com/GauCandy trên trình duyệt."); }
    }

    private void LayoutRoot_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        FolderLabel.IsVisible = e.NewSize.Width >= 760;
        double navControlsWidth = FolderLabel.IsVisible ? 565 : 452;
        GallerySearch.Width = Math.Clamp(e.NewSize.Width - navControlsWidth, 88, 330);
        LayoutRoot.Classes.Set("compact", e.NewSize.Width < 770 || e.NewSize.Height < 620);
        UpdateAccountFilterLayout(e.NewSize.Width);
    }

    private void UpdateAccountFilterLayout(double width)
    {
        bool stackActions = width < 640;
        Grid.SetRow(AccountToolbarHost, stackActions ? 1 : 0);
        Grid.SetColumnSpan(AccountToolbarHost, stackActions ? 3 : 1);
        bool stackProxyActions = width < 1080;
        Grid.SetRow(ProxyBulkToolbar, stackProxyActions ? 1 : 0);
        Grid.SetColumnSpan(ProxyBulkToolbar, stackProxyActions ? 3 : 1);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    #endregion
}


















