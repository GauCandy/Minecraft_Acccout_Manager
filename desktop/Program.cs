using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace MinecraftSessionTool;

internal static class DesktopProgram
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args.FirstOrDefault() == "--apply-update")
            return AppUpdater.RunInstaller(args);
        if (args.Contains("--self-test")) return DesktopChecks.RunAsync().GetAwaiter().GetResult();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<DesktopApp>()
        .UsePlatformDetect().WithInterFont()
        // Same bundled font everywhere: without this Linux falls back to DejaVu/Noto via fontconfig.
        .With(new FontManagerOptions
        {
            DefaultFamilyName = UiFont.Name,
            // Bundled monochrome emoji (like WPF draws them), so icons never depend on the OS emoji font.
            FontFallbacks = [new FontFallback { FontFamily = UiFont.Emoji }]
        })
        .LogToTrace();
}

internal static class UiFont
{
    internal const string Name = "fonts:Inter#Inter";
    internal static readonly FontFamily Family = new(Name);
    internal static readonly FontFamily Emoji = new("avares://MinecraftAccountManager/Assets/Fonts#Noto Emoji");
}

internal sealed class DesktopApp : Application
{
    private static readonly Dictionary<string, ImmutableSolidColorBrush> MoonlightBrushes = new()
    {
        ["MoonCanvas"] = MoonBrush("#282A32"),
        ["MoonSurface"] = MoonBrush("#343640"),
        ["MoonInset"] = MoonBrush("#2C2E37"),
        ["MoonRaised"] = MoonBrush("#3C3F4A"),
        ["MoonBorder"] = MoonBrush("#464852"),
        ["MoonControlBorder"] = MoonBrush("#777D8A"),
        ["MoonText"] = MoonBrush("#ECE8DF"),
        ["MoonMuted"] = MoonBrush("#B4B5C0"),
        ["MoonAccent"] = MoonBrush("#D9B77C"),
        ["MoonOnAccent"] = MoonBrush("#30271D"),
        ["MoonHover"] = MoonBrush("#3A3D47"),
        ["MoonSelected"] = MoonBrush("#414857"),
        ["MoonSuccess"] = MoonBrush("#A1CABC"),
        ["MoonSuccessSurface"] = MoonBrush("#30453F"),
        ["MoonWarning"] = MoonBrush("#E3AF7B"),
        ["MoonWarningSurface"] = MoonBrush("#4B3C31"),
        ["MoonDanger"] = MoonBrush("#DEACB0"),
        ["MoonDangerSurface"] = MoonBrush("#4A363D")
    };

    private static ImmutableSolidColorBrush MoonBrush(string color) => new(Color.Parse(color));

    internal static IBrush ThemeBrush(string resourceKey) => MoonlightBrushes[resourceKey];

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        foreach (var (key, brush) in MoonlightBrushes)
            Resources[key] = brush;

        var theme = new FluentTheme();
        theme.Palettes[ThemeVariant.Dark] = new ColorPaletteResources
        {
            Accent = MoonlightBrushes["MoonAccent"].Color,
            BaseHigh = MoonlightBrushes["MoonText"].Color,
            BaseMedium = MoonlightBrushes["MoonMuted"].Color,
            ChromeLow = MoonlightBrushes["MoonSurface"].Color,
            ChromeMedium = MoonlightBrushes["MoonRaised"].Color,
            ChromeHigh = MoonlightBrushes["MoonBorder"].Color,
            ListLow = MoonlightBrushes["MoonRaised"].Color,
            ListMedium = MoonlightBrushes["MoonSelected"].Color,
            RegionColor = MoonlightBrushes["MoonCanvas"].Color,
            ErrorText = MoonlightBrushes["MoonDanger"].Color
        };
        Styles.Add(theme);

        // Fluent templates read this resource; pin it so no OS font sneaks in.
        Resources["ContentControlThemeFontFamily"] = UiFont.Family;
        Styles.Add(new Style(x => x.Is<TopLevel>())
        {
            Setters = { new Setter(TemplatedControl.FontFamilyProperty, UiFont.Family) }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            string? file = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--cleanup-update" && i + 1 < args.Length && OperatingSystem.IsWindows())
                    _ = AppUpdater.CleanupAsync(args[++i]);
                else if (!args[i].StartsWith('-')) file ??= args[i];
            }
            var smoke = args.FirstOrDefault(a => a.StartsWith("--smoke-ui="));
            if (smoke != null)
            {
                var profile = Directory.CreateTempSubdirectory("mcm-preview-").FullName;
                AppContext.SetData("MinecraftAccountManager.PreviewDirectory", profile);
                CookieStore.SaveAll([new SavedAccount { Username = "SamplePlayer", Tags = ["Bạn bè"], Status = "Hoạt động" },
                    new SavedAccount { Username = "DemoPlayer", Tags = ["Dự phòng"], Status = "Hết hạn" }]);
                ProxyStore.SaveAll(Enumerable.Range(1, 40).Select(i => new SavedProxy
                {
                    Address = $"socks5://192.0.2.{i}:1080",
                    Status = i % 4 == 0 ? "Lỗi kết nối" : i % 4 == 1 ? "Chưa kiểm tra" : "Hoạt động",
                    FailureKind = i % 4 == 0 ? ProxyCheckFailure.Connection : ProxyCheckFailure.None,
                    LastChecked = i % 4 == 1 ? null : DateTime.UtcNow,
                    LatencyMs = i % 4 is 2 or 3 ? 35 + i * 4 : -1
                }).ToList());
            }
            var window = new MainWindow(file, checkForUpdates: smoke == null);
            if (args.Contains("--updated")) window.StartupUpdateMessage = "Đã cập nhật thành công. Chào mừng bạn quay lại ♡";
            if (args.Contains("--update-failed")) window.StartupUpdateMessage = "Chưa cài được bản cập nhật. App đã mở lại bản trước đó; bạn có thể thử lại sau.";
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception exception) window.RecordUnhandledException(exception);
            };
            TaskScheduler.UnobservedTaskException += (_, e) => window.RecordUnhandledException(e.Exception);
            desktop.Exit += (_, _) => window.RecordShutdown();
            desktop.MainWindow = window;
            if (smoke != null)
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        await DesktopChecks.RenderAsync(window, smoke[11..]);
                        desktop.Shutdown();
                    }
                    catch (Exception ex) { Console.Error.WriteLine(ex); desktop.Shutdown(1); }
                };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
