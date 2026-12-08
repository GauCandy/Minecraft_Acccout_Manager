using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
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
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
        // Pin the accent instead of inheriting the OS one (pink/blue/etc. differ per machine and per OS).
        var accent = Color.Parse("#7C5CB7");
        Resources["SystemAccentColor"] = accent;
        Resources["SystemAccentColorDark1"] = Color.Parse("#6F4FA6");
        Resources["SystemAccentColorDark2"] = Color.Parse("#5E3D8E");
        Resources["SystemAccentColorDark3"] = Color.Parse("#49306F");
        Resources["SystemAccentColorLight1"] = Color.Parse("#8864BD");
        Resources["SystemAccentColorLight2"] = Color.Parse("#B697D6");
        Resources["SystemAccentColorLight3"] = Color.Parse("#DCCBEF");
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
