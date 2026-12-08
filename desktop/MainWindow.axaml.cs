using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
    private SavedAccount? currentAccount;
    private SessionResult? currentSession;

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

    private static IBrush Brush(string color) => SolidColorBrush.Parse(color);

    private void WireWindowEvents()
    {
        // The title bar is ours on every OS: drag it like a native one, keep its buttons clickable.
        WindowDecorationProperties.SetElementRole(TitleBar, WindowDecorationsElementRole.TitleBar);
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
                // A failed .deb lookup must not hide the badge; the dialog then offers the release page.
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

    // Linux installs from the release's .deb asset; Windows keeps the self-replacing updater.
    private static async Task<LinuxRelease?> CheckLinuxReleaseAsync(CancellationToken token)
    {
        using var client = AppUpdater.CreateClient();
        var json = await client.GetStringAsync("https://api.github.com/repos/GauCandy/Minecraft_Acccout_Manager/releases/latest", token);
        return LinuxPackageUpdater.Parse(json, Version.Parse(CurrentVersion));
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
            : "App sẽ tải bản mới, tự thay phiên bản hiện tại và mở lại. Cookie và proxy đã lưu của bạn được giữ nguyên.";
        UpdateNotesText.Text = isUpdatePreview
            ? "• Giao diện thông báo mới, rõ ràng hơn\n• Tải và cài bản mới ngay trong ứng dụng\n• Đây là nội dung minh họa, không phải bản phát hành thật."
            : string.IsNullOrWhiteSpace(availableRelease!.Notes) ? "Tác giả chưa thêm ghi chú cho bản phát hành này." : availableRelease.Notes;
        UpdateDownloadBar.IsVisible = false;
        UpdateDownloadBar.Value = 0;
        UpdateDownloadText.Text = isUpdatePreview ? "Xem trước toàn bộ thao tác mà không khởi động lại app."
            : HasInstaller ? $"Dung lượng tải: {InstallerSize / 1048576d:0.#} MB." + (OperatingSystem.IsLinux() ? " Bộ cài .deb sẽ mở sau khi kiểm tra SHA256." : " App mở lại khi cập nhật xong.")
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
                OpenExternal(package);
                UpdateDownloadText.Text = "Đã kiểm tra SHA256 và mở bộ cài. Cài xong, đóng và mở lại app nhé.";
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
    private void NavCookie_Click(object sender, PointerPressedEventArgs e) => SwitchCategory(isCookie: true);

    private void NavProxy_Click(object sender, PointerPressedEventArgs e) => SwitchCategory(isCookie: false);

    private void NavLogs_Click(object sender, PointerPressedEventArgs e) => SwitchCategory(2);

    private void SwitchCategory(bool isCookie) => SwitchCategory(isCookie ? 0 : 1);

    private void SwitchCategory(int category)
    {
        CookieView.IsVisible = category == 0;
        ProxyView.IsVisible = category == 1;
        LogsView.IsVisible = category == 2;
        SetNavState(NavCookieBtn, category == 0);
        SetNavState(NavProxyBtn, category == 1);
        SetNavState(NavLogsBtn, category == 2);
        if (category == 1) ReloadProxyList();
        if (category == 2) RefreshLogMetadata();
    }

    // Used by --smoke-ui: press every text-driven action with untouched (null) inputs, which crashed
    // the first Avalonia port because Avalonia leaves TextBox.Text null where WPF used "".
    internal void ExerciseEmptyInputs()
    {
        var args = new RoutedEventArgs();
        AddTag_Click(this, args);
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
        foreach (var name in new[] { "ImportOverlay", "AuthorOverlay", "ProxyAddOverlay" })
            if (this.FindControl<Control>(name) is { } control) control.IsVisible = name == overlay;
        if (overlay == "ImportOverlay") ShowImport(ImportMode.Cookie);
    }

    // Colours live in the "nav"/"selected" styles of MainWindow.axaml.
    private static void SetNavState(Border border, bool selected) => border.Classes.Set("selected", selected);
    #endregion

    #region Account Storage & List Rendering
    private void ReloadAccountsList(string? selectId = null)
    {
        accounts = CookieStore.LoadAll();
        foreach (var a in accounts) a.Tags ??= new();
        // Bộ lọc không còn tag nào khớp, hoặc tài khoản cần chọn đang bị lọc ẩn → bỏ lọc.
        if (tagFilter != null && !accounts.Any(a => HasTag(a, tagFilter))) tagFilter = null;
        if (tagFilter != null && selectId != null && !accounts.Any(a => a.Id == selectId && HasTag(a, tagFilter))) tagFilter = null;
        var visible = VisibleAccounts();
        selectedIds.IntersectWith(visible.Select(a => a.Id));

        AccountsCountText.Text = accounts.Count.ToString();
        CategoryCookieCount.Text = accounts.Count.ToString();
        AccountsListContainer.Children.Clear();

        bool filtering = !string.IsNullOrWhiteSpace(searchTerm) || tagFilter != null;
        EmptyAccountsPlaceholder.IsVisible = visible.Count == 0;
        if (accounts.Count == 0)
        {
            EmptyListTitle.Text = "Chưa có tài khoản nào";
            EmptyListHint.Text = "Bấm '+ Thêm tài khoản' ở góc trên, hoặc thả file cookie vào cửa sổ.";
        }
        else if (filtering)
        {
            EmptyListTitle.Text = "Không có tài khoản khớp";
            EmptyListHint.Text = "Thử xóa từ khóa tìm kiếm hoặc bỏ lọc tag.";
        }

        SavedAccount? targetSelect = null;

        foreach (var acc in visible)
        {
            if (selectId != null && acc.Id == selectId) targetSelect = acc;

            var card = CreateAccountCard(acc);
            AccountsListContainer.Children.Add(card);
        }

        RebuildTagFilter();
        UpdateSelectionUI();

        if (targetSelect != null)
        {
            SelectAccount(targetSelect);
        }
        else if (currentAccount != null && visible.Any(a => a.Id == currentAccount.Id))
        {
            SelectAccount(visible.First(a => a.Id == currentAccount.Id));
        }
        else if (visible.Count > 0)
        {
            SelectAccount(visible[0]);
        }
        else
        {
            SelectAccount(null);
        }
    }

    private Border CreateAccountCard(SavedAccount acc)
    {
        bool isSelected = currentAccount != null && currentAccount.Id == acc.Id;

        var card = new Border
        {
            Background = Brush(isSelected ? "#F4ECFA" : "#FFFFFF"),
            BorderBrush = Brush(isSelected ? "#B697D6" : "#EBE3F2"),
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 10, 10, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = HandCursor,
            Tag = acc
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var selectBox = new CheckBox
        {
            IsChecked = selectedIds.Contains(acc.Id),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 4, 0),
            [ToolTip.TipProperty] = "Chọn tài khoản này"
        };
        selectBox.Click += (_, _) =>
        {
            if (selectBox.IsChecked == true) selectedIds.Add(acc.Id); else selectedIds.Remove(acc.Id);
            UpdateSelectionUI();
        };
        Grid.SetColumn(selectBox, 0);
        grid.Children.Add(selectBox);

        // Avatar Skin Container
        var avatarBorder = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = Brush(isSelected ? "#EDE2F7" : "#F3EDF9"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 10, 0),
            ClipToBounds = true
        };

        var avatarGrid = new Grid();
        var fallbackIcon = new TextBlock
        {
            Text = "👤",
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush("#8C72B2")
        };
        avatarGrid.Children.Add(fallbackIcon);

        string skinId = !string.IsNullOrWhiteSpace(acc.Uuid) ? acc.Uuid : acc.Username;
        if (!string.IsNullOrWhiteSpace(skinId))
        {
            var avatarImg = new Image { Width = 36, Height = 36, Stretch = Stretch.UniformToFill, IsVisible = false };
            RenderOptions.SetBitmapInterpolationMode(avatarImg, BitmapInterpolationMode.None);
            avatarGrid.Children.Add(avatarImg);
            _ = ShowAvatarAsync();
            async Task ShowAvatarAsync()
            {
                var bitmap = await LoadAvatarAsync(skinId, 32);
                if (bitmap == null) return;
                avatarImg.Source = bitmap;
                avatarImg.IsVisible = true;
                fallbackIcon.IsVisible = false;
            }
        }

        avatarBorder.Child = avatarGrid;
        Grid.SetColumn(avatarBorder, 1);
        grid.Children.Add(avatarBorder);

        // Account Details Info
        var info = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center
        };

        var row1 = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left };
        string? accountType = acc.SourceName switch
        {
            "Đăng nhập Microsoft" => "Microsoft",
            "Refresh token" => "Refresh token",
            _ when !string.IsNullOrWhiteSpace(acc.RawCookies) => "Cookie",
            _ when !string.IsNullOrWhiteSpace(acc.RefreshToken) => "Refresh token",
            _ => null
        };
        if (accountType != null)
        {
            var typeBadge = MakeChip(accountType, "#EFE7F6", "#6C4CA7", 9.5);
            typeBadge.Padding = new Thickness(5, 1, 5, 1);
            typeBadge.Margin = new Thickness(6, 0, 0, 0);
            typeBadge.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(typeBadge, Dock.Right);
            row1.Children.Add(typeBadge);
        }

        var nameText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(acc.Username) ? "(Chưa có tên)" : acc.Username,
            FontSize = 13,
            FontWeight = FontWeight.Bold,
            Foreground = Brush("#332A42"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        row1.Children.Add(nameText);

        var statusBadge = new Border
        {
            Background = Brush(acc.StatusBgColor),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0)
        };
        var statusText = new TextBlock
        {
            Text = acc.Status,
            FontSize = 9,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(acc.StatusColor)
        };
        statusBadge.Child = statusText;
        info.Children.Add(row1);
        var statusRow = new Grid { Height = 18, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusBadge.HorizontalAlignment = HorizontalAlignment.Left;
        statusBadge.Margin = new Thickness(0);
        ToolTip.SetTip(statusBadge, $"Cập nhật: {acc.LastRefreshedText}");
        statusRow.Children.Add(statusBadge);
        info.Children.Add(statusRow);

        if (!string.IsNullOrEmpty(acc.LastProxyUsed))
        {
            var proxyPill = new TextBlock
            {
                Text = $"🌐 {ProxyStore.GetDisplayAddress(acc.LastProxyUsed)}",
                [ToolTip.TipProperty] = $"Proxy đã dùng: {ProxyStore.GetDisplayAddress(acc.LastProxyUsed)}",
                TextWrapping = TextWrapping.NoWrap,
                FontSize = 9.5,
                Foreground = Brush("#7C5CB7"),
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            info.Children.Add(proxyPill);
        }

        if (acc.Tags is { Count: > 0 })
        {
            var tagLabel = new TextBlock
            {
                Text = acc.Tags.Count == 1 ? acc.Tags[0] : $"{acc.Tags.Count} tag",
                FontSize = 9,
                Foreground = Brush("#7756A8"),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 68,
                VerticalAlignment = VerticalAlignment.Center
            };
            var tagBadge = new Border
            {
                Child = tagLabel,
                Background = Brush("#EFE7F6"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                [ToolTip.TipProperty] = string.Join(", ", acc.Tags)
            };
            Grid.SetColumn(tagBadge, 1);
            statusRow.Children.Add(tagBadge);
        }
        Grid.SetColumn(info, 2);
        grid.Children.Add(info);

        card.Child = grid;

        card.PointerPressed += (_, _) => SelectAccount(acc);

        card.PointerEntered += (_, _) =>
        {
            if (currentAccount?.Id != acc.Id) card.Background = Brush("#FAF6FD");
        };
        card.PointerExited += (_, _) =>
        {
            if (currentAccount?.Id != acc.Id) card.Background = Brush("#FFFFFF");
        };

        return card;
    }

    private void SelectAccount(SavedAccount? acc)
    {
        currentAccount = acc;
        RenderTagChips();
        var cookieInfo = CookieExpiryInfo.Read(acc?.RawCookies, DateTimeOffset.UtcNow);
        CookieSummaryText.Text = cookieInfo.Summary;
        CookieExpiryText.Text = cookieInfo.ExpiryText(DateTimeOffset.UtcNow);

        // Cập nhật giao diện card list được chọn
        foreach (var child in AccountsListContainer.Children)
        {
            if (child is Border b && b.Tag is SavedAccount item)
            {
                bool sel = acc != null && item.Id == acc.Id;
                b.Background = Brush(sel ? "#F4ECFA" : "#FFFFFF");
                b.BorderBrush = Brush(sel ? "#B697D6" : "#EBE3F2");
                b.BorderThickness = new Thickness(sel ? 1.5 : 1);
            }
        }

        // Trạng thái trống bên phải khi chưa chọn tài khoản nào.
        DetailEmptyState.IsVisible = acc == null;
        DetailContent.IsVisible = !(acc == null);

        if (acc == null)
        {
            currentSession = null;
            ActiveInitialText.Text = "✿";
            ActiveInitialText.IsVisible = true;
            ActiveAvatarImage.IsVisible = false;
            ActiveAvatarImage.Source = null;
            ActiveAccountTitle.Text = "Chưa chọn tài khoản";
            ActiveAccountSubtitle.Text = "Chọn tài khoản bên trái hoặc nhập cookie mới";

            UuidField.Text = "Chưa có";
            TokenPassword.Text = "";
            TokenField.Clear();
            TokenPlaceholder.IsVisible = true;
            TokenPassword.IsVisible = TokenField.IsVisible = false;
            RevealToken.IsChecked = false;
            RevealToken.IsEnabled = false;
            RefreshButton.IsEnabled = false;
            DeleteButton.IsEnabled = false;
            CopyTokenButton.IsEnabled = false;
            ExportCookieButton.IsEnabled = false;
            return;
        }

        ActiveAccountTitle.Text = string.IsNullOrWhiteSpace(acc.Username) ? "(Chưa có tên)" : acc.Username;
        ActiveStatusText.Text = acc.Status;
        ActiveStatusBadge.Background = Brush(acc.StatusBgColor);
        ActiveStatusText.Foreground = Brush(acc.StatusColor);
        string proxyUsedStr = !string.IsNullOrEmpty(acc.LastProxyUsed) ? $"  ·  Proxy: {ProxyStore.GetDisplayAddress(acc.LastProxyUsed)}" : "";
        ActiveAccountSubtitle.Text = $"Cập nhật lúc: {acc.LastRefreshedText}  ·  Nguồn: {(string.IsNullOrEmpty(acc.SourceName) ? "Trực tiếp" : acc.SourceName)}{proxyUsedStr}";

        UuidField.Text = acc.FormattedUuid;

        // Cập nhật Avatar skin 64px trong chi tiết tài khoản
        string skinIdentifier = !string.IsNullOrWhiteSpace(acc.Uuid) ? acc.Uuid : acc.Username;
        ActiveAvatarImage.IsVisible = false;
        ActiveAvatarImage.Source = null;
        ActiveInitialText.IsVisible = true;
        ActiveInitialText.Text = acc.InitialLetter;
        if (!string.IsNullOrWhiteSpace(skinIdentifier)) _ = ShowActiveAvatarAsync();
        async Task ShowActiveAvatarAsync()
        {
            var bitmap = await LoadAvatarAsync(skinIdentifier, 64);
            if (bitmap == null || currentAccount?.Id != acc.Id) return;
            ActiveAvatarImage.Source = bitmap;
            ActiveAvatarImage.IsVisible = true;
            ActiveInitialText.IsVisible = false;
        }

        string token = acc.AccessToken ?? "";
        TokenPassword.Text = token;
        TokenField.Text = token;

        bool hasToken = !string.IsNullOrEmpty(token);
        TokenPlaceholder.IsVisible = !(hasToken);
        TokenPassword.IsVisible = hasToken && RevealToken.IsChecked != true;
        TokenField.IsVisible = hasToken && RevealToken.IsChecked == true;

        RevealToken.IsEnabled = hasToken;
        CopyTokenButton.IsEnabled = hasToken;
        bool canExportCookie = !string.IsNullOrEmpty(acc.RawCookies) && string.IsNullOrEmpty(acc.RefreshToken);
        ExportCookieButton.IsEnabled = canExportCookie;
        ExportCookieButton.IsVisible = canExportCookie;
        RefreshButton.IsEnabled = !busy && acc.CanRefresh;
        DeleteButton.IsEnabled = !busy;

        string formattedUuidClean = (acc.Uuid ?? "").Replace("-", "");
        currentSession = hasToken
            ? new SessionResult(acc.Username, formattedUuidClean, token)
            : null;
    }
    #endregion

    #region Cookie Processing (Import / Refresh)
    private async Task ImportFilesAsync(IEnumerable<string> paths)
    {
        if (busy || importingFiles) return;
        var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return;

        importingFiles = true;
        ImportResultsList.Children.Clear();
        ImportResultsPanel.IsVisible = true;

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

        int completed = 0, passed = 0, failed = 0;
        SetStatus($"Đang xử lý ({maxConcurrency} luồng)", "#F0E9F8", "#8868AA");
        ShowNotice($"[0/{files.Length}] Đang bắt đầu nhập {files.Length} file ({maxConcurrency} luồng)...");

        try
        {
            var tasks = files.Select(async filePath =>
            {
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

                    string fileName = Path.GetFileName(filePath);
                    if (!File.Exists(filePath))
                    {
                        Interlocked.Increment(ref failed);
                        int done = Interlocked.Increment(ref completed);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            AddLog(ActivityEvent.FileReadFailed, ActivityLevel.Warning, ActivityFailure.FileAccess);
                            AddImportResult(fileName, false, "Không tìm thấy file trên máy.");
                            ShowNotice($"[{done}/{files.Length}] Đang xử lý...");
                        });
                        return;
                    }

                    string text = await File.ReadAllTextAsync(filePath, source.Token);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        Interlocked.Increment(ref failed);
                        int done = Interlocked.Increment(ref completed);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            AddLog(ActivityEvent.InputRejected, ActivityLevel.Warning, ActivityFailure.InvalidInput);
                            AddImportResult(fileName, false, "Nội dung cookie trống.");
                            ShowNotice($"[{done}/{files.Length}] Đang xử lý...");
                        });
                        return;
                    }

                    string? proxyAddr = null;
                    SessionResult? result = null;
                    int maxProxyAttempts = proxyAddresses.Length > 1 ? 3 : 1;
                    for (int pAttempt = 0; pAttempt < maxProxyAttempts; pAttempt++)
                    {
                        // The file concurrency gate guarantees one available lease per active request.
                        bool leased = availableProxies.TryDequeue(out proxyAddr);
                        if (proxyAddresses.Length > 0 && !leased)
                            throw new InvalidOperationException("Không có proxy rảnh.");
                        var progress = new Progress<string>(message =>
                        {
                            if (source.IsCancellationRequested) return;
                            _ = Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                LogProgress(message);
                                if (message.Contains("429", StringComparison.Ordinal) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                                {
                                    ShowNotice($"[{completed}/{files.Length}] {fileName}: {message}", error: true);
                                }
                            });
                        });

                        try
                        {
                            result = await SessionService.CreateFromTextAsync(text, progress, source.Token, proxyAddr);
                            break;
                        }
                        catch (Exception pEx) when (!source.IsCancellationRequested && proxyAddr != null && pAttempt + 1 < maxProxyAttempts && (pEx is HttpRequestException || pEx is TaskCanceledException))
                        {
                            _ = Dispatcher.UIThread.InvokeAsync(() => ShowNotice($"[{completed}/{files.Length}] {fileName}: Proxy lỗi, đang đổi proxy thử lại ({pAttempt + 2}/{maxProxyAttempts})..."));
                        }
                        finally
                        {
                            if (leased) availableProxies.Enqueue(proxyAddr!);
                        }
                    }
                    if (result == null) throw new InvalidOperationException("Không thể xử lý tài khoản.");
                    Interlocked.Increment(ref passed);
                    int okDone = Interlocked.Increment(ref completed);

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var saved = CookieStore.Upsert(result.Username, result.FormattedUuid, text, result.AccessToken, fileName, proxyAddr);
                        ReloadAccountsList(saved.Id);
                        AddLog(ActivityEvent.CookieSaved, ActivityLevel.Success);
                        AddImportResult(fileName, true, $"Đã thêm tài khoản {result.Username}");
                        ShowNotice($"[{okDone}/{files.Length}] Đã thêm {result.Username}...", success: true);
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    int errDone = Interlocked.Increment(ref completed);
                    string reason = ex.Message;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        LogError(ActivityEvent.ProcessingFailed, ex);
                        AddImportResult(Path.GetFileName(filePath), false, reason);
                        ShowNotice($"[{errDone}/{files.Length}] {Path.GetFileName(filePath)}: {reason}", error: true);
                    });
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);

            if (!closeAfterCancellation)
            {
                SetStatus(failed == 0 ? "Thành công" : "Hoàn tất", failed == 0 ? "#EDF4E8" : "#FCF0F5", failed == 0 ? "#6E8A61" : "#B46C89");
                ShowNotice($"Đã nhập {passed}/{files.Length} file" + (failed > 0 ? $" · {failed} file chưa thành công. Xem Nhật ký để biết thêm." : "."), error: failed > 0, success: failed == 0);
            }
        }
        finally
        {
            if (ReferenceEquals(cancellation, source)) cancellation = null;
            SetBusy(false);
            batchProgressPrefix = null;
            importingFiles = false;
            if (failed > 0 && !closeAfterCancellation) SwitchCategory(2);
        }
    }
    // Filenames remain local UI-only; exported/persisted activity logs never read this control.
    private void AddImportResult(string fileName, bool success, string reason)
    {
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = (success ? "✓  " : "✕  ") + fileName, FontWeight = FontWeight.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush(success ? "#789567" : "#B46C89") });
        text.Children.Add(new TextBlock { Text = reason, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brush("#A18AAF"), Margin = new Thickness(17, 5, 0, 0) });
        ImportResultsList.Children.Add(new Border { Child = text, Background = Brush(success ? "#F3F7EF" : "#FCF0F5"), CornerRadius = new CornerRadius(9), Padding = new Thickness(11, 9, 11, 9), Margin = new Thickness(0, 0, 0, 7) });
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
            return await ProcessCookieTextAsync(text, Path.GetFileName(filePath));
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
        SetStatus("Đang xử lý cookie", "#F0E9F8", "#8868AA");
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
            SetStatus("Thành công", "#EDF4E8", "#6E8A61");

            ShowNotice($"Đã thêm tài khoản {result.Username}.", success: true);
            return true;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            SetStatus("Đã hủy", "#F2EDF8", "#8C799F");
            AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);
            ShowNotice("Đã hủy xử lý cookie.");
            return false;
        }
        catch (Exception ex)
        {
            var message = ex is MicrosoftRefreshRevokedException ? ex.Message : FriendlyFailure(ex);
            SetStatus("Lỗi cookie", "#FBEAF0", "#B16A84");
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

    private async void RefreshCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (busy || importingFiles || currentAccount == null) return;
        if (!currentAccount.CanRefresh)
        {
            ShowNotice("Tài khoản này không có cookie hoặc phiên Microsoft để làm mới.", error: true);
            return;
        }

        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        var operationTimer = Stopwatch.StartNew();
        SetStatus("Đang làm mới token", "#F0E9F8", "#8868AA");
        ShowNotice("Đang làm mới phiên…");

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
            var (result, newRefresh) = await RefreshAccountCoreAsync(currentAccount, proxyAddr, progress, source.Token);
            CookieStore.UpdateStatus(currentAccount.Id, "Hoạt động", result.AccessToken, proxyAddr, newRefresh);
            ReloadAccountsList(currentAccount.Id);

            AddLog(ActivityEvent.SessionRefreshed, ActivityLevel.Success, durationMs: operationTimer.ElapsedMilliseconds);
            SetStatus("Hoạt động", "#EDF4E8", "#6E8A61");

            if (await TryCopyAsync(result.AccessToken))
                ShowNotice("Đã làm mới phiên và sao chép token.", success: true);
            else
                ShowNotice("Đã làm mới phiên.", success: true);
        }
        catch (Exception ex)
        {
            // Chỉ đánh dấu "Hết hạn" khi thật sự là lỗi xác thực; rate limit / mất mạng chỉ là lỗi tạm thời.
            bool expired = SessionActivityLog.ClassifyFailure(ex) == ActivityFailure.AuthenticationRequired;
            if (expired) CookieStore.UpdateStatus(currentAccount.Id, "Hết hạn");
            ReloadAccountsList(currentAccount.Id);

            var msg = ex is MicrosoftRefreshRevokedException ? ex.Message : FriendlyFailure(ex);
            if (expired) SetStatus("Hết hạn", "#FFF1E5", "#D35400");
            else SetStatus("Chưa làm mới được", "#FBEAF0", "#B16A84");
            LogError(ActivityEvent.RefreshFailed, ex, operationTimer.ElapsedMilliseconds);
            ShowNotice($"Làm mới thất bại: {msg}", error: true);
        }
        finally
        {
            cancellation = null;
            SetBusy(false);
        }
    }

    /// <summary>Làm mới 1 tài khoản: ưu tiên refresh token Microsoft, nếu đã chết thì quay về cookie.</summary>
    private static async Task<(SessionResult Result, string? NewRefresh)> RefreshAccountCoreAsync(
        SavedAccount acc, string? proxyAddr, IProgress<string> progress, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(acc.RefreshToken))
        {
            try
            {
                var ms = await MicrosoftAuthService.RefreshSessionAsync(acc.RefreshToken, progress, ct, proxyAddr);
                return (ms.Session, ms.RefreshToken);
            }
            catch (MicrosoftRefreshRevokedException) when (!string.IsNullOrWhiteSpace(acc.RawCookies))
            {
                // Refresh token đã chết nhưng vẫn còn cookie — thử làm mới bằng cookie.
            }
        }
        if (string.IsNullOrWhiteSpace(acc.RawCookies)) throw new MicrosoftRefreshRevokedException();
        var result = await SessionService.CreateFromTextAsync(acc.RawCookies, progress, ct, proxyAddr);
        return (result, null);
    }

    #region Bulk selection / refresh / tags
    private readonly HashSet<string> selectedIds = new();
    private string? tagFilter;
    private string searchTerm = "";
    private bool bulkRunning;
    private List<string> tagOverlayTargets = new();

    private static bool HasTag(SavedAccount acc, string tag)
        => acc.Tags?.Contains(tag, StringComparer.OrdinalIgnoreCase) == true;

    private List<SavedAccount> VisibleAccounts()
    {
        IEnumerable<SavedAccount> q = accounts;
        if (!string.IsNullOrEmpty(tagFilter)) q = q.Where(a => HasTag(a, tagFilter));
        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var term = searchTerm.Trim();
            q = q.Where(a =>
                a.Username.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (a.Tags?.Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)) == true));
        }
        return q.ToList();
    }

    private void UpdateSelectionUI()
    {
        var visible = VisibleAccounts();
        int selectedVisible = visible.Count(a => selectedIds.Contains(a.Id));
        AccountsToolbar.IsVisible = accounts.Count > 0;
        SelectAllCheck.IsChecked = visible.Count > 0 && selectedVisible == visible.Count ? true : selectedVisible == 0 ? false : null;
        ListCountText.Text = $"{visible.Count} tài khoản";
        BulkSelectedText.Text = $"Đã chọn {selectedIds.Count} tài khoản";
        BulkActionsPanel.IsVisible = selectedIds.Count > 0;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        searchTerm = SearchBox.Text ?? "";
        ReloadAccountsList(currentAccount?.Id);
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        selectedIds.Clear();
        foreach (var child in AccountsListContainer.Children)
            if (child is Border { Child: Grid g } && g.Children.OfType<CheckBox>().FirstOrDefault() is { } cb)
                cb.IsChecked = false;
        UpdateSelectionUI();
    }

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        AddAccountButton.ContextMenu?.Open(AddAccountButton);
    }

    private void ProxyBadge_Click(object sender, PointerPressedEventArgs e) => SwitchCategory(1);

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var visible = VisibleAccounts();
        bool selectAll = !(visible.Count > 0 && visible.All(a => selectedIds.Contains(a.Id)));
        foreach (var acc in visible)
        {
            if (selectAll) selectedIds.Add(acc.Id); else selectedIds.Remove(acc.Id);
        }
        foreach (var child in AccountsListContainer.Children)
            if (child is Border { Tag: SavedAccount a, Child: Grid g } && g.Children.OfType<CheckBox>().FirstOrDefault() is { } cb)
                cb.IsChecked = selectedIds.Contains(a.Id);
        UpdateSelectionUI();
    }

    private void RebuildTagFilter()
    {
        TagFilterPanel.Children.Clear();
        var counts = accounts.SelectMany(a => a.Tags ?? new()).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        TagFilterPanel.IsVisible = counts.Count > 0;
        if (counts.Count == 0) return;

        void Add(string label, string? value, bool active)
        {
            var chip = MakeChip(label, active ? "#8864BD" : "#EFE7F6", active ? "#FFFFFF" : "#6C4CA7", 10.5);
            chip.Cursor = HandCursor;
            chip.Margin = new Thickness(0, 0, 5, 5);
            chip.PointerPressed += (_, _) =>
            {
                tagFilter = active ? null : value;
                ReloadAccountsList(currentAccount?.Id);
            };
            TagFilterPanel.Children.Add(chip);
        }

        Add($"Tất cả ({accounts.Count})", null, tagFilter == null);
        foreach (var g in counts)
            Add($"🏷 {g.Key} ({g.Count()})", g.Key, string.Equals(tagFilter, g.Key, StringComparison.OrdinalIgnoreCase));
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

    private void RenderTagChips()
    {
        TagChipsPanel.Children.Clear();
        TagSuggestionsPanel.Children.Clear();
        TagSuggestionsPanel.IsVisible = false;
        AddTagButton.IsEnabled = currentAccount != null;
        TagInputBox.IsEnabled = currentAccount != null;
        if (currentAccount == null) return;
        var acc = currentAccount;
        var existing = new HashSet<string>(acc.Tags ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var suggestions = CookieStore.LoadAll()
            .SelectMany(a => a.Tags ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(t => !existing.Contains(t))
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (suggestions.Count > 0)
        {
            TagSuggestionsPanel.IsVisible = true;
            TagSuggestionsPanel.Children.Add(new TextBlock { Text = "Đề xuất:", FontSize = 10.5, Foreground = Brush("#9A84AD"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 4) });
            foreach (string sug in suggestions)
            {
                var btn = new Button { Content = "+ " + sug, FontSize = 10.5, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 5, 4), Background = Brush("#F3EEF9"), Foreground = Brush("#6C4CA7"), BorderThickness = new Thickness(0), Cursor = HandCursor };
                btn.Click += (_, _) => { CookieStore.UpdateTags(new[] { acc.Id }, new[] { sug }, Array.Empty<string>()); ReloadAccountsList(acc.Id); };
                TagSuggestionsPanel.Children.Add(btn);
            }
        }
        if (acc.Tags == null || acc.Tags.Count == 0)
        {
            TagChipsPanel.Children.Add(new TextBlock { Text = "Chưa có tag nào.", FontSize = 11, Foreground = Brush("#AA93B7") });
            return;
        }
        foreach (var tag in acc.Tags.ToList())
        {
            var chip = MakeChip("🏷 " + tag, "#E6DAF2", "#6C4CA7", 10.5, () =>
            {
                CookieStore.UpdateTags(new[] { acc.Id }, Array.Empty<string>(), new[] { tag });
                ReloadAccountsList(acc.Id);
            });
            chip.Margin = new Thickness(0, 0, 5, 5);
            TagChipsPanel.Children.Add(chip);
        }
    }

    private async void ClearAllAccounts_Click(object sender, RoutedEventArgs e)
    {
        var accounts = CookieStore.LoadAll();
        if (busy || importingFiles || accounts.Count == 0) return;
        if (await ConfirmDeletionAsync("Xóa tất cả tài khoản?", $"Toàn bộ {accounts.Count} tài khoản sẽ bị xóa khỏi danh sách. Thao tác này không thể hoàn tác.", "Xóa tất cả"))
        {
            foreach (var acc in accounts) CookieStore.Delete(acc.Id);
            selectedIds.Clear();
            ReloadAccountsList(null);
            ShowNotice("Đã xóa toàn bộ tài khoản.", success: true);
        }
    }

    private void AddTag_Click(object sender, RoutedEventArgs e)
    {
        if (currentAccount == null) return;
        var tags = (TagInputBox.Text ?? "").Split(',', ';').Select(CookieStore.NormalizeTag).OfType<string>().ToList();
        if (tags.Count == 0) return;
        CookieStore.UpdateTags(new[] { currentAccount.Id }, tags, Array.Empty<string>());
        TagInputBox.Clear();
        ReloadAccountsList(currentAccount.Id);
    }

    private void TagInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        AddTag_Click(sender, e);
        e.Handled = true;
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
            var chip = MakeChip("🏷 " + tag, "#EFE7F6", "#6C4CA7", 10.5);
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
        ReloadAccountsList(currentAccount?.Id);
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

    private async void BulkRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (bulkRunning) { cancellation?.Cancel(); return; }
        if (busy || importingFiles) return;

        var targets = accounts.Where(a => selectedIds.Contains(a.Id) && a.CanRefresh).ToList();
        if (targets.Count == 0)
        {
            ShowNotice("Các tài khoản đã chọn không có cookie hoặc phiên Microsoft để làm mới.", error: true);
            return;
        }

        // Mỗi proxy là một "làn" riêng: N proxy → làm mới N tài khoản cùng lúc. Không có proxy thì dùng IP máy, chạy tuần tự.
        var lanes = ProxyStore.GetCandidates().Select(p => (string?)p.Address).ToList();
        if (lanes.Count == 0) lanes.Add(null);
        int workers = Math.Min(lanes.Count, targets.Count);

        using var source = new CancellationTokenSource();
        cancellation = source;
        bulkRunning = true;
        SetBusy(true);
        BulkRefreshButton.Content = "⏹ Dừng";
        var timer = Stopwatch.StartNew();
        SetStatus("Đang làm mới hàng loạt", "#F0E9F8", "#8868AA");

        int finished = 0, ok = 0, failed = 0, limited = 0;
        void ShowProgress() => ShowNotice($"Đang làm mới {finished}/{targets.Count} tài khoản · {workers} luồng" + (lanes[0] == null ? " (IP máy)" : " (proxy)") + "…");
        ShowProgress();

        var queue = new System.Collections.Concurrent.ConcurrentQueue<SavedAccount>(targets);
        var silent = new Progress<string>(_ => { });

        // Chạy trên luồng UI (await giữ SynchronizationContext) nên cập nhật UI an toàn; chỉ phần mạng là bất đồng bộ.
        async Task Worker(string? proxyAddr)
        {
            while (!source.IsCancellationRequested && queue.TryDequeue(out var acc))
            {
                try
                {
                    var (result, newRefresh) = await RefreshAccountCoreAsync(acc, proxyAddr, silent, source.Token);
                    CookieStore.UpdateStatus(acc.Id, "Hoạt động", result.AccessToken, proxyAddr, newRefresh);
                    ok++;
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    var failure = SessionActivityLog.ClassifyFailure(ex);
                    if (failure == ActivityFailure.AuthenticationRequired) CookieStore.UpdateStatus(acc.Id, "Hết hạn");
                    if (failure == ActivityFailure.RateLimited) limited++;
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
            cancellation = null;
            bulkRunning = false;
            BulkRefreshButton.Content = "⚡ Làm mới";
            SetBusy(false);
            ReloadAccountsList(currentAccount?.Id);

            if (ok > 0) AddLog(ActivityEvent.SessionRefreshed, ActivityLevel.Success, durationMs: timer.ElapsedMilliseconds, itemCount: ok);
            if (failed > 0) AddLog(ActivityEvent.RefreshFailed, ActivityLevel.Error, limited > 0 ? ActivityFailure.RateLimited : ActivityFailure.Unexpected, itemCount: failed);
            if (canceled) AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);

            string summary = $"{(canceled ? "Đã dừng" : "Xong")}: làm mới {ok}/{targets.Count} tài khoản";
            if (failed > 0) summary += $" · {failed} lỗi";
            if (limited > 0) summary += $" ({limited} bị giới hạn tạm thời (HTTP 429) — thử lại sau vài phút)";
            SetStatus(failed == 0 ? "Thành công" : "Có lỗi", failed == 0 ? "#EDF4E8" : "#FFF1E5", failed == 0 ? "#6E8A61" : "#D35400");
            ShowNotice(summary + ".", success: failed == 0 && !canceled, error: failed > 0);
            if (closeAfterCancellation) Close();
        }
    }
    #endregion

    #region Import dialogs (cookie / refresh token)
    private enum ImportMode { Cookie, RefreshToken }
    private ImportMode importMode = ImportMode.Cookie;

    private void OpenCookieImport_Click(object sender, RoutedEventArgs e) => ShowImport(ImportMode.Cookie);
    private void OpenRefreshImport_Click(object sender, RoutedEventArgs e) => ShowImport(ImportMode.RefreshToken);


    private void ShowImport(ImportMode mode)
    {
        if (busy || importingFiles) return;
        importMode = mode;
        bool cookie = mode == ImportMode.Cookie;
        ImportTitle.Text = cookie ? "Nhập cookie" : "Nhập refresh token";
        ImportDescription.Text = cookie
            ? "Dán cookie đăng nhập Microsoft (Netscape .txt hoặc JSON) hoặc chọn file. App đổi sang mã NFA và thêm tài khoản. Cũng có thể kéo thả file vào cửa sổ."
            : "Dán refresh token Microsoft, mỗi dòng một token. App đổi từng token sang mã NFA và thêm vào danh sách. Token phải lấy từ luồng đăng nhập Minecraft (cùng loại app này dùng).";
        ImportWarning.Text = cookie
            ? "Cookie là thông tin nhạy cảm: người giữ nó có thể lấy mã NFA mới bất cứ lúc nào. Chỉ nhập cookie của tài khoản bạn có quyền dùng."
            : "Refresh token là thông tin nhạy cảm: người giữ nó có thể lấy mã NFA mới bất cứ lúc nào. Chỉ nhập token của tài khoản bạn có quyền dùng.";
        ImportFileButton.IsVisible = cookie;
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
            ShowNotice(mode == ImportMode.Cookie ? "Chưa có cookie để nhập." : "Chưa có refresh token để nhập.", error: true);
            return;
        }

        if (mode == ImportMode.Cookie)
        {
            await ProcessCookieTextAsync(text, "Cookie dán");
            return;
        }

        var tokens = text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 20 && !t.Contains(' ') && !t.Contains('\t'))
            .Distinct(StringComparer.Ordinal)
            .Take(200)
            .ToList();
        if (tokens.Count == 0)
        {
            AddLog(ActivityEvent.InputRejected, ActivityLevel.Warning, ActivityFailure.InvalidInput);
            ShowNotice("Không thấy refresh token hợp lệ nào. Mỗi dòng một token, không chứa khoảng trắng.", error: true);
            return;
        }
        await ImportRefreshTokensAsync(tokens);
    }

    private async void ImportChooseFile_Click(object sender, RoutedEventArgs e)
    {
        ImportInput.Clear();
        ImportOverlay.IsVisible = false;
        ChooseFile_Click(sender, e);
        await Task.CompletedTask;
    }

    private async Task ImportRefreshTokensAsync(List<string> tokens)
    {
        if (busy || importingFiles) return;
        using var source = new CancellationTokenSource();
        cancellation = source;
        SetBusy(true);
        var timer = Stopwatch.StartNew();
        SetStatus("Đang nhập refresh token", "#F0E9F8", "#8868AA");
        var silent = new Progress<string>(_ => { });
        int ok = 0, failed = 0, limited = 0;
        string? lastId = null;
        try
        {
            for (int i = 0; i < tokens.Count && !source.IsCancellationRequested; i++)
            {
                ShowNotice($"Đang nhập refresh token {i + 1}/{tokens.Count}…");
                try
                {
                    string? proxyAddr = ProxyStore.GetNextRotatingProxy()?.Address;
                    var ms = await MicrosoftAuthService.RefreshSessionAsync(tokens[i], silent, source.Token, proxyAddr);
                    var s = ms.Session;
                    var saved = CookieStore.Upsert(s.Username, s.FormattedUuid, "", s.AccessToken, "Refresh token", proxyAddr, ms.RefreshToken);
                    lastId = saved.Id;
                    ok++;
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (SessionActivityLog.ClassifyFailure(ex) == ActivityFailure.RateLimited) limited++;
                    failed++;
                }
            }
        }
        finally
        {
            bool canceled = source.IsCancellationRequested;
            cancellation = null;
            SetBusy(false);
            ReloadAccountsList(lastId ?? currentAccount?.Id);
            if (ok > 0) AddLog(ActivityEvent.CookieSaved, ActivityLevel.Success, durationMs: timer.ElapsedMilliseconds, itemCount: ok);
            if (failed > 0) AddLog(ActivityEvent.ProcessingFailed, ActivityLevel.Error, limited > 0 ? ActivityFailure.RateLimited : ActivityFailure.AuthenticationRequired, itemCount: failed);
            if (canceled) AddLog(ActivityEvent.ProcessingCanceled, ActivityLevel.Warning, ActivityFailure.Canceled);

            string summary = $"{(canceled ? "Đã dừng" : "Xong")}: thêm {ok}/{tokens.Count} tài khoản";
            if (failed > 0) summary += $" · {failed} token lỗi (sai, hết hạn hoặc đã bị thu hồi)";
            if (limited > 0) summary += $" · {limited} bị giới hạn tạm thời (HTTP 429), thử lại sau vài phút";
            SetStatus(failed == 0 ? "Thành công" : "Có lỗi", failed == 0 ? "#EDF4E8" : "#FFF1E5", failed == 0 ? "#6E8A61" : "#D35400");
            ShowNotice(summary + ".", success: failed == 0 && !canceled, error: failed > 0);
            if (closeAfterCancellation) Close();
        }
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
        SetStatus("Đang đăng nhập Microsoft", "#F0E9F8", "#8868AA");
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
            SetStatus("Thành công", "#EDF4E8", "#6E8A61");
            ShowNotice(await TryCopyAsync(s.AccessToken) ? "Đã thêm tài khoản và sao chép token." : "Đã thêm tài khoản.", success: true);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            SetStatus("Đã hủy", "#F2EDF8", "#8C799F");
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
            SetStatus("Lỗi đăng nhập", "#FBEAF0", "#B16A84");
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

    private async void DeleteCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (currentAccount == null) return;

        var account = currentAccount;
        if (await ConfirmDeletionAsync("Xóa cookie này?", $"Cookie của “{account.Username}” sẽ được xóa khỏi danh sách đã lưu. Bạn sẽ cần nhập lại cookie nếu muốn dùng tài khoản này sau đó.", "Xóa cookie"))
        {
            string deletedName = account.Username;
            CookieStore.Delete(account.Id);
            currentAccount = null;
            ReloadAccountsList();
            ShowNotice("Đã xóa tài khoản.", success: true);
            AddLog(ActivityEvent.AccountRemoved, ActivityLevel.Success);
        }
    }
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
        new("File Cookie (*.txt;*.json;*.cookies)") { Patterns = ["*.txt", "*.json", "*.cookies"] },
        new("Cookie Netscape (*.txt)") { Patterns = ["*.txt"] },
        new("Cookie JSON (*.json)") { Patterns = ["*.json"] },
        new("Tất cả file (*.*)") { Patterns = ["*"] }
    ];

    private async void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        if (busy || importingFiles) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Chọn file cookie Minecraft",
            FileTypeFilter = CookieFileTypes,
            AllowMultiple = true
        });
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
    private void RevealToken_Changed(object sender, RoutedEventArgs e)
    {
        if (currentAccount == null) return;
        bool isRevealed = RevealToken.IsChecked == true;
        TokenField.IsVisible = isRevealed;
        TokenPassword.IsVisible = !(isRevealed);
    }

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

    private async void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        if (currentAccount?.AccessToken == null) return;
        bool copied = await TryCopyAsync(currentAccount.AccessToken);
        AddLog(copied ? ActivityEvent.TokenCopied : ActivityEvent.ClipboardFailed, copied ? ActivityLevel.Success : ActivityLevel.Warning);
        ShowNotice(copied ? "Đã sao chép token." : "Clipboard đang bận. Bạn thử lại nhé.", success: copied);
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

    private async void ExportCookie_Click(object sender, RoutedEventArgs e)
    {
        if (currentAccount == null || string.IsNullOrWhiteSpace(currentAccount.RawCookies))
        {
            ShowNotice("Tài khoản chưa có dữ liệu cookie để xuất.", error: true);
            return;
        }

        var account = currentAccount;
        try
        {
            var file = await PickSaveFileAsync($"Xuất file Cookie cho {account.Username}", $"{account.Username}_cookies.txt",
                new("File Cookie Netscape (*.txt)") { Patterns = ["*.txt"] },
                new("File Cookie JSON (*.json)") { Patterns = ["*.json"] },
                new("Tất cả file (*.*)") { Patterns = ["*"] });

            if (file != null)
            {
                string exportContent = file.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? ConvertCookiesToJson(account.RawCookies)
                    : account.RawCookies;
                await WriteTextAsync(file, exportContent);
                await TryCopyAsync(account.RawCookies);
                ShowNotice("Đã xuất cookie.", success: true);
                AddLog(ActivityEvent.CookieExported, ActivityLevel.Success);
            }
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.FileReadFailed, ex);
            ShowNotice("Chưa xuất được cookie. Bạn chọn thư mục có quyền ghi rồi thử lại nhé.", error: true);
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

    private async void CopyUsername_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(ActiveAccountTitle.Text) || ActiveAccountTitle.Text == "Chưa chọn tài khoản") return;
        bool copied = await TryCopyAsync(ActiveAccountTitle.Text);
        AddLog(copied ? ActivityEvent.UsernameCopied : ActivityEvent.ClipboardFailed, copied ? ActivityLevel.Success : ActivityLevel.Warning);
        ShowNotice(copied ? "Đã sao chép tên người chơi." : "Clipboard đang bận.", success: copied);
    }

    private async void CopyUuid_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(UuidField.Text) || UuidField.Text.Contains("Chưa") || UuidField.Text.Contains("Sẽ hiển thị")) return;
        bool copied = await TryCopyAsync(UuidField.Text);
        AddLog(copied ? ActivityEvent.UuidCopied : ActivityEvent.ClipboardFailed, copied ? ActivityLevel.Success : ActivityLevel.Warning);
        ShowNotice(copied ? "Đã sao chép UUID." : "Clipboard đang bận.", success: copied);
    }
    private void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        activityLog.Clear();
        ImportResultsList.Children.Clear();
        ImportResultsPanel.IsVisible = false;
        LogEntries.Children.Clear();
        AddLog(ActivityEvent.LogsCleared);
    }
    #endregion

    #region Proxy Manager View & Operations
    private void UpdateProxyPoolUI()
    {
        if (ProxyPoolBadge == null || ProxyPoolText == null || ProxyPoolIcon == null) return;
        int count = proxies.Count;
        if (ProxyBenefitText != null)
            ProxyBenefitText.Text = count > 0
                ? $"Đang có {count} proxy: làm mới đa luồng, tối đa {count} tài khoản cùng lúc."
                : "Chưa có proxy: app dùng IP máy và làm mới lần lượt từng tài khoản (đơn luồng).";
        if (count > 0)
        {
            ProxyPoolBadge.Background = Brush("#EDF7EE");
            ProxyPoolText.Text = $"{count} Proxy";
            ProxyPoolText.Foreground = Brush("#4E8C5C");
            ProxyPoolIcon.Text = "🛡️";
            ToolTip.SetTip(ProxyPoolBadge, $"{count} proxy: làm mới đa luồng, tối đa {count} tài khoản cùng lúc.");
        }
        else
        {
            ProxyPoolBadge.Background = Brush("#F1EAF7");
            ProxyPoolText.Text = "IP máy";
            ProxyPoolText.Foreground = Brush("#85719B");
            ProxyPoolIcon.Text = "🌐";
            ToolTip.SetTip(ProxyPoolBadge, "Chưa có proxy: dùng IP máy, làm mới đơn luồng.");
        }
    }

    private void ReloadProxyList()
    {
        proxies = ProxyStore.LoadAll();
        CategoryProxyCount.Text = proxies.Count.ToString();
        ProxyTotalCountText.Text = $"{proxies.Count} proxy";
        int activeCount = proxies.Count(p => p.Status == "Hoạt động");
        ProxyLiveSummaryText.Text = $"{activeCount} hoạt động";
        UpdateProxyPoolUI();

        EmptyProxyPlaceholder.IsVisible = proxies.Count == 0;
        ProxyListContainer.Children.Clear();

        foreach (var p in proxies)
        {
            ProxyListContainer.Children.Add(CreateProxyCard(p));
        }
    }

    private Border CreateProxyCard(SavedProxy proxy)
    {
        var card = new Border
        {
            Background = Brush("#FFFFFF"),
            BorderBrush = Brush("#EBE3F2"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var addr = new TextBlock
        {
            Text = ProxyStore.GetDisplayAddress(proxy.Address),
            TextWrapping = TextWrapping.NoWrap,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush("#3E354D"),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var meta = new TextBlock
        {
            Text = proxy.LastChecked.HasValue
                ? $"Đã test: {proxy.LastChecked.Value.ToLocalTime():dd/MM HH:mm:ss}  ·  Độ trễ: {proxy.LatencyText}"
                : "Chưa kiểm tra",
            FontSize = 10,
            Foreground = Brush("#9D8FA8"),
            Margin = new Thickness(0, 2, 0, 0)
        };
        info.Children.Add(addr);
        info.Children.Add(meta);
        Grid.SetColumn(info, 0);
        grid.Children.Add(info);

        var statusBadge = new Border
        {
            Background = Brush(proxy.StatusBgColor),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };
        var statusText = new TextBlock
        {
            Text = proxy.Status,
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(proxy.StatusColor)
        };
        statusBadge.Child = statusText;
        Grid.SetColumn(statusBadge, 1);
        grid.Children.Add(statusBadge);

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        var testBtn = new Button
        {
            Content = "⚡ Kiểm tra",
            IsEnabled = !isTestingProxies && !checkingProxyIds.Contains(proxy.Id),
            [ToolTip.TipProperty] = "Kiểm tra kết nối qua proxy tới Minecraft",
            Padding = new Thickness(7, 3, 7, 3),
            FontSize = 10,
            Margin = new Thickness(0, 0, 4, 0)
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
            Content = "🗑",
            Padding = new Thickness(6, 3, 6, 3),
            FontSize = 10,
            Classes = { "danger" }
        };
        delBtn.Click += (_, _) =>
        {
            ProxyStore.Delete(proxy.Id);
            AddLog(ActivityEvent.ProxyRemoved, ActivityLevel.Success);
            ReloadProxyList();
            ShowNotice("Đã xóa proxy khỏi kho.", success: true);
        };
        actions.Children.Add(testBtn);
        actions.Children.Add(delBtn);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions[2].Width = new GridLength(0);
        Grid.SetRow(actions, 1);
        Grid.SetColumnSpan(actions, 3);
        ToolTip.SetTip(statusBadge, proxy.LastChecked.HasValue ? proxy.ErrorDescription : "Chưa kiểm tra");
        grid.Children.Add(actions);

        card.Child = grid;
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
        ProxyManualModeButton.Background = new SolidColorBrush(Color.FromRgb(220, 203, 239));
        ProxyBulkModeButton.Background = new SolidColorBrush(Color.FromRgb(241, 235, 248));
        ProxyManualForm.IsVisible = true;
        ProxyBulkInput.IsVisible = ProxyBulkActions.IsVisible = false;
        ProxyHostInput.Focus();
    }

    private void ProxyBulkMode_Click(object sender, RoutedEventArgs e)
    {
        ProxyBulkModeButton.Background = new SolidColorBrush(Color.FromRgb(220, 203, 239));
        ProxyManualModeButton.Background = new SolidColorBrush(Color.FromRgb(241, 235, 248));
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

    private void DeleteDeadProxies_Click(object sender, RoutedEventArgs e)
    {
        var all = ProxyStore.LoadAll();
        var alive = all.Where(p => p.FailureKind == ProxyCheckFailure.None).ToList();
        int removed = all.Count - alive.Count;
        if (removed == 0)
        {
            ShowNotice("Không có proxy dead nào để xóa.");
            return;
        }
        ProxyStore.SaveAll(alive);
        ReloadProxyList();
        ShowNotice($"Đã xóa {removed} proxy dead.", success: true);
    }

    private async void ClearAllProxies_Click(object sender, RoutedEventArgs e)
    {
        if (proxies.Count == 0) return;
        if (await ConfirmDeletionAsync("Xóa tất cả proxy?", $"Toàn bộ {proxies.Count} proxy sẽ được xóa khỏi danh sách đã lưu. Thao tác này không thể hoàn tác.", "Xóa tất cả"))
        {
            ProxyStore.ClearAll();
            AddLog(ActivityEvent.ProxiesCleared, ActivityLevel.Success);
            ReloadProxyList();
            ShowNotice("Đã xóa toàn bộ proxy.", success: true);
        }
    }

    private async void TestAllProxies_Click(object sender, RoutedEventArgs e)
    {
        if (isTestingProxies) { proxyTestCts?.Cancel(); return; }
        if (checkingProxyIds.Count != 0)
        {
            ShowNotice("Đang kiểm tra một proxy. Bạn chờ thao tác đó xong rồi kiểm tra tất cả nhé.");
            return;
        }
        var snapshot = proxies.ToArray();
        if (snapshot.Length == 0) { ShowNotice("Chưa có proxy nào để kiểm tra.", error: true); return; }
        isTestingProxies = true;
        TestAllProxiesBtn.Content = "⛔ Dừng kiểm tra";
        using var source = new CancellationTokenSource();
        proxyTestCts = source;
        var token = source.Token;
        AddLog(ActivityEvent.ProxyCheckStarted, itemCount: snapshot.Length);
        ShowNotice($"Đang kiểm tra {snapshot.Length} proxy kết nối tới Minecraft…");
        int storageFailures = 0;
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
            TestAllProxiesBtn.Content = "⚡ Kiểm tra tất cả";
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

    #region UI Helpers & Logging
    private void SetBusy(bool value)
    {
        busy = value;
        WorkProgress.IsVisible = value;
        WorkProgress.IsIndeterminate = value;
        RefreshButton.IsEnabled = !value && currentAccount != null && currentAccount.CanRefresh;
        AddAccountButton.IsEnabled = !value;
        BulkRefreshButton.IsEnabled = !value || bulkRunning;
        BulkCopyButton.IsEnabled = !value;
        BulkTagButton.IsEnabled = !value;
        SelectAllCheck.IsEnabled = !value;
        DeleteButton.IsEnabled = !value && currentAccount != null;
        ExportCookieButton.IsEnabled = !value && currentAccount != null && !string.IsNullOrEmpty(currentAccount.RawCookies);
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
        var step = SessionActivityLog.ProgressEvent(message);
        if (step.HasValue) AddLog(step.Value);
    }

    private void LogError(ActivityEvent evt, Exception exception, long? durationMs = null)
        => AddLog(evt, ActivityLevel.Error, SessionActivityLog.ClassifyFailure(exception), SessionActivityLog.GetHttpStatus(exception), durationMs);

    private void AddLog(ActivityEvent evt, ActivityLevel level = ActivityLevel.Info,
        ActivityFailure failure = ActivityFailure.None, int? httpStatus = null,
        long? durationMs = null, int? itemCount = null)
        => AppendLogEntry(activityLog.Record(evt, level, failure, httpStatus, durationMs, itemCount));

    private void AppendLogEntry(ActivityEntry entry)
    {
        bool follow = LogScroll.ScrollBarMaximum.Y - LogScroll.Offset.Y < 20;
        var row = new Grid { Margin = new Thickness(8, 10, 8, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(13) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(new TextBlock { Text = entry.Time.ToLocalTime().ToString("HH:mm:ss"), FontSize = 10, Foreground = Brush("#B09CBE"), Margin = new Thickness(0, 2, 0, 0) });
        var color = entry.Level switch
        {
            ActivityLevel.Error => "#C67C96", ActivityLevel.Warning => "#CBA268",
            ActivityLevel.Success => "#8EAC7D", _ => "#B59BCC"
        };
        var dot = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = Brush(color), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0) };
        Grid.SetColumn(dot, 1);
        row.Children.Add(dot);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = entry.Message, FontSize = 12, Foreground = Brush("#705883"), TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = entry.Detail, FontSize = 10, Foreground = Brush("#AA94B8"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
        Grid.SetColumn(text, 2);
        row.Children.Add(text);
        LogEntries.Children.Add(row);
        while (LogEntries.Children.Count > SessionActivityLog.MaxEntries) LogEntries.Children.RemoveAt(0);
        RefreshLogMetadata();
        if (follow) LogScroll.ScrollToEnd();
    }

    private void RefreshLogMetadata()
    {
        int count = activityLog.Entries.Count;
        CategoryLogCount.Text = count.ToString();
        LogSessionText.Text = $"Phiên {activityLog.SessionId}  ·  {count} sự kiện";
        LogStatusText.Text = activityLog.CanPersist
            ? "Log được lưu trên máy, giữ tối đa 10 phiên gần nhất. Chỉ xuất và gửi khi bạn chủ động chọn."
            : "Chưa ghi được log ra ổ đĩa. Phiên này vẫn xem và xuất được trong ứng dụng.";
    }

    private async void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        var file = await PickSaveFileAsync("Xuất log an toàn để báo lỗi", $"minecraft-report-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            new FilePickerFileType("Nhật ký (*.txt)") { Patterns = ["*.txt"] });
        if (file == null) return;
        try
        {
            await WriteTextAsync(file, activityLog.ToReport());
            AddLog(ActivityEvent.LogExported, ActivityLevel.Success);
            LogStatusText.Text = "Đã xuất log. Bạn có thể đính kèm tệp khi báo lỗi; app không tự tải tệp lên mạng.";
        }
        catch (Exception ex)
        {
            LogError(ActivityEvent.FileReadFailed, ex);
            LogStatusText.Text = "Chưa xuất được log. Bạn thử chọn thư mục có quyền ghi nhé.";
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
            LogStatusText.Text = "Chưa mở được thư mục log. Bạn vẫn có thể dùng nút xuất log.";
        }
    }

    internal void RecordUnhandledException(Exception exception)
    {
        var entry = activityLog.Record(ActivityEvent.UnexpectedFailure, ActivityLevel.Error,
            SessionActivityLog.ClassifyFailure(exception), SessionActivityLog.GetHttpStatus(exception));
        Dispatcher.UIThread.Post(() => AppendLogEntry(entry));
    }

    internal void RecordShutdown() => activityLog.Record(ActivityEvent.AppClosed);
    private void SetStatus(string text, string background, string foreground)
    {
        ActiveStatusText.Text = text;
        ActiveStatusBadge.Background = Brush(background);
        ActiveStatusText.Foreground = Brush(foreground);
    }

    private void ShowNotice(string message, bool error = false, bool success = false)
    {
        NoticeText.Text = message;
        NoticeBorder.Background = Brush(error ? "#FBEAF0" : success ? "#EDF4E8" : "#F2EDF8");
        NoticeText.Foreground = NoticeIcon.Foreground = Brush(error ? "#B16A84" : success ? "#6E8A61" : "#8C799F");
        NoticeIcon.Text = error ? "!" : success ? "✓" : "♡";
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
        }
    }
    private void GitHubCredit_Click(object sender, RoutedEventArgs e)
    {
        try { OpenExternal("https://github.com/GauCandy"); }
        catch { ShowNotice("Truy cập github.com/GauCandy trên trình duyệt."); }
    }

    private void LayoutRoot_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var SidebarColumn = MainWorkspace.ColumnDefinitions[0];
        var AccountsColumn = AccountWorkspace.ColumnDefinitions[0];
        var compact = e.NewSize.Width < 1000;
        SidebarColumn.Width = new GridLength(compact ? 164 : 200);
        var narrow = e.NewSize.Width < 900;
        AccountsColumn.MaxWidth = narrow ? double.PositiveInfinity : 440;
        AccountsColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(compact ? 250 : 320);
        AccountWorkspace.ColumnDefinitions[1].Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        AccountWorkspace.RowDefinitions[1].Height = narrow ? new GridLength(1.3, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(AccountDetailPane, narrow ? 1 : 0);
        Grid.SetColumn(AccountDetailPane, narrow ? 0 : 1);


    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    #endregion
}


















