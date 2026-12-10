using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace MinecraftSessionTool;

public partial class AccountTile : UserControl
{
    private static readonly (string Background, string Ink)[] AvatarColors =
    [
        ("#354941", "#BCD7C8"), ("#494238", "#DDC9A9"), ("#443E4C", "#D2C2E1"),
        ("#374451", "#BBD0E1"), ("#4A3D45", "#DFC0CF"), ("#354749", "#B9D4D6")
    ];

    public AccountTile() => InitializeComponent();

    private readonly bool hasSession;
    internal SavedAccount? Account { get; }
    private IDisposable? resetCopyLabel;

    internal AccountTile(SavedAccount account, bool chosen, string expiry, string expiryColor,
        Task<Bitmap?> avatar, Action open, Action<bool> select, Action chooseGame, Action copy) : this()
    {
        Account = account;
        string name = string.IsNullOrWhiteSpace(account.Username) ? "(Chưa có tên)" : account.Username;
        PlayerName.Text = name;
        ToolTip.SetTip(PlayerName, name);
        SourceLabel.Text = account.SourceName switch
        {
            "Đăng nhập Microsoft" => "Microsoft",
            _ when !string.IsNullOrEmpty(account.RawCookies) => "Cookie",
            _ when !string.IsNullOrEmpty(account.RefreshToken) => "Refresh token",
            _ when !string.IsNullOrWhiteSpace(account.SourceName) => account.SourceName,
            _ => "Minecraft"
        };
        var color = AvatarColors[name.Aggregate(0, (hash, c) => (hash * 31 + c) % 997) % AvatarColors.Length];
        AvatarWell.Background = SolidColorBrush.Parse(color.Background);
        Initial.Text = account.InitialLetter;
        Initial.Foreground = SolidColorBrush.Parse(color.Ink);
        _ = ShowAvatarAsync(avatar);

        StatusLabel.Text = account.Status;
        var (statusBackground, statusForeground) = account.Status switch
        {
            "Hoạt động" => ("MoonSuccessSurface", "MoonSuccess"),
            "Hết hạn" => ("MoonDangerSurface", "MoonDanger"),
            _ => ("MoonRaised", "MoonMuted")
        };
        StatusLabel.Foreground = StatusDot.Fill = DesktopApp.ThemeBrush(statusForeground);
        StatusPill.Background = DesktopApp.ThemeBrush(statusBackground);
        ExpiryLabel.Text = expiry;
        ExpiryLabel.Foreground = DesktopApp.ThemeBrush(expiryColor);
        TagsLabel.Text = account.Tags.Count switch
        {
            0 => "",
            1 => "# " + account.Tags[0],
            _ => $"# {account.Tags[0]}  +{account.Tags.Count - 1}"
        };
        if (account.Tags.Count > 0) ToolTip.SetTip(TagsLabel, string.Join(", ", account.Tags));
        AutomationProperties.SetName(OpenButton, $"Xem {name}");
        AutomationProperties.SetName(SelectBox, $"Chọn {name}");
        AutomationProperties.SetName(GameButton, $"Đổi sang {name} trong game đang mở");
        AutomationProperties.SetName(CopyButton, $"Sao chép mã NFA của {name}");
        OpenButton.Click += (_, _) => open();
        SelectBox.Click += (_, _) => select(SelectBox.IsChecked == true);
        hasSession = !string.IsNullOrEmpty(account.AccessToken) || account.CanRefresh;
        GameButton.Click += (_, _) => chooseGame();
        CopyButton.Click += (_, _) => copy();
        SetSelected(chosen);
    }

    private async Task ShowAvatarAsync(Task<Bitmap?> avatar)
    {
        if (await avatar is { } bitmap) Skin.Source = bitmap;
    }

    internal void FocusOpenButton() => OpenButton.Focus();
    internal void FocusGameButton() => GameButton.Focus();

    internal void SetActionsAvailable(bool available)
        => GameButton.IsEnabled = CopyButton.IsEnabled = available && hasSession;

    internal void ShowCopyResult(string label)
    {
        resetCopyLabel?.Dispose();
        CopyLabel.Text = label;
        resetCopyLabel = DispatcherTimer.RunOnce(() => CopyLabel.Text = "Sao chép NFA", TimeSpan.FromSeconds(2));
    }

    internal void SetSelected(bool selected)
    {
        SelectBox.IsChecked = selected;
        OpenButton.Classes.Set("chosen", selected);
    }
}
