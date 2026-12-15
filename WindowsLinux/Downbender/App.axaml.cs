using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Downbender.Core;
using Velopack;

namespace Downbender;

public partial class App : Application
{
    // The downbender:// link this process was opened with, handled once the window is open.
    private static DeepLink? startupLink;

    /// <summary>
    /// The settings, loaded once at startup (Preferences.Load) and shared: MainWindow receives them
    /// in its constructor, and the settings window, tray and notifications use this same instance.
    /// Unsaved defaults in tests and the startup check.
    /// </summary>
    public Preferences Preferences { get; private set; } = new();

    internal static App? Instance => Current as App;

    [STAThread]
    public static int Main(string[] args)
    {
        // The browser starts this exe as its messaging host with the extension's origin as the first
        // argument. Velopack never does, and its startup code must stay off the host's stdout,
        // which belongs to the browser, so the host is the one thing checked before it.
        if (args is [BrowserBridge.Origin, ..])
        {
            // The helper's answers show in the extension: in the language Downbender uses.
            try { Tr.Use(Preferences.Load(Preferences.DefaultPath).Language); }
            catch (Exception) { }
            BrowserBridge.RunHostAsync(Console.OpenStandardInput(), Console.OpenStandardOutput()).GetAwaiter().GetResult();
            return 0;
        }
        // Velopack starts the app with its own arguments while installing, updating and
        // uninstalling; Run() handles them and exits before any window opens. vpk refuses to pack an
        // app that doesn't call it from Main. Applying a downloaded update on startup is off: it
        // would restart before the window appears and, from a second launch, could stop the copy
        // that is already running downloads. MainWindow applies updates on restart or exit instead.
        var velopack = VelopackApp.Build().SetAutoApplyOnStartup(false).OnRestarted(AppUpdater.Restarted);
        // FastCallback hooks end the process right after them and are stopped after 30 seconds.
        if (OperatingSystem.IsWindows()) velopack = velopack.OnBeforeUninstallFastCallback(_ => Uninstalling());
        velopack.Run();
        // Windows and Linux (the desktop entry's %u) open downbender:// links, from other apps or
        // Downbender's notifications, with the link as the only argument; anything else is not a link.
        startupLink = DeepLink.FromArguments(args);
        // Opened again from the Start menu, the app menu or the desktop while it runs: bring the open window
        // forward, or hand it the link, and stop here, before a second window appears.
        if (Desktop.Integrated && args is not ["--smoke-test"] && RunningCopy.ShowRunning(startupLink)) return 0;
        return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }

    // Uninstalling keeps the user's queue in %LOCALAPPDATA%\Downbender but removes what only this
    // installation used: its browser registration and the yt-dlp updates it downloaded. Nothing
    // here may fail the uninstall.
    private static void Uninstalling()
    {
        if (OperatingSystem.IsWindows())
        {
            // The browser connection goes if it starts this copy, anything in its folder or a program
            // that is gone; another existing copy (a portable one) that took it over keeps it.
            try { BrowserBridge.Uninstall(BrowserBridge.InstallFolder(AppContext.BaseDirectory, File.Exists)); }
            catch (Exception) { }
            // The same for downbender://, which only goes if it still opens this copy.
            try { UrlScheme.Unregister(); }
            catch (Exception) { }
            WindowsToasts.Forget();
        }
        // Moving first proves no yt-dlp is running from it (Windows refuses to move a folder in
        // use), so a half-deleted engine is never left behind for another copy to start.
        string engine = EngineUpdater.DefaultRoot, removed = engine + "-removed-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.Move(engine, removed);
            Directory.Delete(removed, recursive: true);
        }
        catch (Exception) { }
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args is ["--smoke-test"])
            {
                var window = new MainWindow();
                window.Opened += (_, _) => Dispatcher.UIThread.Post(window.Close, DispatcherPriority.Background);
                desktop.MainWindow = window;
            }
            else desktop.MainWindow = Open(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static Window Open(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // The messages shown before the settings are read follow the system's language.
        Tr.Use(Tr.SystemCode);
        string root = RunningCopy.DataFolder;
        FileStream guard;
        try
        {
            Directory.CreateDirectory(root);
            guard = File.Open(RunningCopy.LockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        // Main already asked the open window to come forward; it did not answer in time.
        catch (IOException error) when (RunningCopy.IsLocked(error))
        {
            return Message(Tr.T("Downbender is already open. Switch to its window, or close it and try again."));
        }
        catch (Exception error)
        {
            return Message(Tr.T("Downbender cannot use its data folder:\n{0}\n\n{1}", root, error.Message));
        }
        desktop.Exit += (_, _) => guard.Dispose();
        string path = Path.Combine(root, "queue.json");
        MainWindow window;
        Session session;
        try
        {
            string? notice;
            (session, notice) = OpenQueue(path);
            // yt-dlp updates are Windows and Linux builds. Elsewhere (development) the bundled copy is used as is.
            var engine = Desktop.Integrated
                ? new EngineUpdater(MediaClient.BundledYtDlp(MainWindow.Tools),
                    platform: DesktopSystems.Current)
                : null;
            var app = Instance!;
            app.Preferences = Preferences.Load(Preferences.DefaultPath);
            // English or Spanish for this run, before any window is built.
            Tr.Use(app.Preferences.Language);
            window = new MainWindow(session, path, notice, new AppUpdater(), engine, app.Preferences) { Live = true };
        }
        catch (Exception error)
        {
            return Message(Tr.T("Downbender cannot read its saved queue:\n{0}\n\n{1}", path, error.Message));
        }
        // Follows this copy if Downbender moved, like the browser connection.
        if (OperatingSystem.IsWindows())
        {
            try { UrlScheme.Register(); }
            catch (Exception) { }
        }
        else if (OperatingSystem.IsLinux() && Desktop.Launcher() is { } launcher)
        {
            // The app menu entry (which also makes downbender:// links open this copy) and the
            // extension copy the browser loads, refreshed after an update.
            LinuxStartup.Integrate(launcher, LinuxPaths.DataHome(), LinuxPaths.ConfigHome(), DesktopEntry.MenuIcon, LinuxDesktop.Start,
                LinuxExtensionHost.BundledFolder, LinuxExtensionHost.StableFolder);
        }
        // The tray icon, completion notices, clipboard offer and links of the real window.
        var surfaces = new Surfaces(window, session, Instance!.Preferences, system: true, startupLink);
        startupLink = null;
        desktop.Exit += (_, _) => surfaces.Dispose();
        return window;
    }

    // A damaged queue never keeps Downbender from starting: Core keeps a copy of the old file and
    // describes what it recovered, and the window shows that once.
    internal static (Session Session, string? Notice) OpenQueue(string path)
    {
        var load = Session.Open(path);
        return (load.Session, load.Notice);
    }

    private static Window Message(string text) => new()
    {
        Title = "Downbender", Width = 460, SizeToContent = SizeToContent.Height, // i18n: keep
        Content = new TextBlock { Margin = new Thickness(24), TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = text }
    };
}
