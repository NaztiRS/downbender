using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;

// Regressions found by the reviews of the macOS parity work: closing to the tray, dialogs on a
// hidden window, found versus downloaded updates, the extension dialog's focus and shared
// connections, the banner's place and focus, retries, the MP4 profile, name formats, redaction,
// unreadable settings, a failing completion handler and a damaged nightly.
internal static partial class Tests
{
    private static async Task TestHardening()
    {
        try
        {
            await TestCloseToTray();
            await TestHiddenReview();
            await TestFoundAndReady();
            TestDecisiveErrors();
            TestMp4Profile();
            TestTemplateHoles();
            TestRedactionEdges();
            TestUnreadableSettings();
            await TestFailingNotice();
            await TestBrokenNightly();
            TestSharedConnections();
            await TestExtensionKeyboard();
        }
        finally
        {
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    // An installed copy (1.9.1) reading releases from `feed`.
    private static AppUpdater InstalledApp(string name, AppFeed feed)
    {
        string root = Path.Combine(Root, name), current = Path.Combine(root, "current"), packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(packages);
        string updater = Path.Combine(root, "Update.exe");
        File.WriteAllText(updater, "");
        var locator = new TestVelopackLocator("NaztiRS.Downbender", "1.9.1", packages, current, root, updater, "win",
            NullVelopackLogger.Instance, null!, Path.Combine(current, "Downbender.exe"));
        return new AppUpdater(new UpdateManager(feed, null, locator));
    }

    private static async Task TestCloseToTray()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        Check(Surfaces.OnClose(window, toTray: false) == Surfaces.CloseAction.Close
            && Surfaces.OnClose(window, toTray: true) == Surfaces.CloseAction.Hide, "Close, or hide in the tray, as the settings say");
        window.OpenSettings();
        Dispatcher.UIThread.RunJobs();
        Check(window.OwnedWindows.OfType<SettingsWindow>().Any(s => s.IsVisible) && Surfaces.OnClose(window, toTray: true) == Surfaces.CloseAction.Hide,
            "Hide in the tray with Settings open instead of quitting and pausing downloads");
        Surfaces.HideInTray(window);
        Dispatcher.UIThread.RunJobs();
        Check(!window.IsVisible && !window.OwnedWindows.Any(w => w.IsVisible), "Close Settings with the window it belongs to");
        window.Show();
        var ask = ((IQueueSurface)window).Ask("Question", "A dialog waiting for an answer.", "OK");
        Dispatcher.UIThread.RunJobs();
        Check(Surfaces.OnClose(window, toTray: true) == Surfaces.CloseAction.ShowDialog, "Bring a waiting dialog forward instead of hiding it");
        window.OwnedWindows.Single().Close();
        await ask;
        Close(window);
    }

    private static async Task TestHiddenReview()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                await answer.Task.WaitAsync(stop.Token);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2048\r\nContent-Type: application/zip\r\nConnection: close\r\n\r\n"u8.ToArray(), stop.Token);
                await stream.WriteAsync(new byte[2048], stop.Token);
            }
        });
        try
        {
            var window = Open(new Session { Accepted = true, Folder = Root });
            window.OpenSettings();
            Dispatcher.UIThread.RunJobs();
            var settings = window.OwnedWindows.OfType<SettingsWindow>().Single();
            var extension = settings.FindControl<Button>("BrowserExtension")!;
            Control<TextBox>(window, "Address").Text = $"http://{listener.LocalEndpoint}/file.zip";
            Click(Control<Button>(window, "Execute"));
            await Settle();
            Click(ButtonIn(window.OwnedWindows.OfType<Window>().Single(w => w is not SettingsWindow), "Continue"));
            await Settle();
            Check(settings.Reviewing && !extension.IsEnabled, "Tell open Settings that a link is being checked");
            settings.Close();
            // Closed to the tray while the link is checked.
            window.Hide();
            answer.SetResult();
            Check(await Until(() => window.IsVisible && window.OwnedWindows.Count == 1) && !NoticeText(window).Contains("non-visible"),
                "Bring a window hidden in the tray back for the review of the link it was checking");
            window.OwnedWindows.Single().Close();
            await Settle();
            window.Hide();
            var ask = ((IQueueSurface)window).Ask("Question", "Asked while hidden.", "OK");
            Dispatcher.UIThread.RunJobs();
            Check(window.IsVisible && window.OwnedWindows.Count == 1, "Show the window again for any dialog it needs while hidden");
            window.OwnedWindows.Single().Close();
            await ask;
            Close(window);
        }
        finally
        {
            stop.Cancel();
            try { await server; } catch (OperationCanceledException) { }
        }
    }

    private static async Task TestFoundAndReady()
    {
        var feed = new AppFeed { Version = "1.10.0" };
        var app = InstalledApp("found-and-ready", feed);
        await app.DownloadAvailableAsync();
        var session = new Session { Accepted = true, Folder = Root };
        var preferences = new Preferences();
        var window = new MainWindow(session, null, null, app, null, preferences);
        Opened.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var text = Control<TextBlock>(window, "UpdateText");
        var restartButton = Control<Button>(window, "RestartButton");
        string ReadyHelp() => AutomationProperties.GetHelpText(restartButton) ?? "";
        Check(app.ReadyVersion == "1.10.0" && text.Text == "Downbender was updated"
            && ReadyHelp() == "Downbender 1.10.0 installs when you restart, or when you quit Downbender."
            && ToolTip.GetTip(restartButton) as string == ReadyHelp(),
            "Say an update installs when Downbender quits, since closing the window may only hide it");
        Check(((IQueueSurface)window).UpdateReady
            && TrayMenu.Build([], null, updateReady: true).SkipWhile(e => e.Command != TrayCommand.Restart).Select(e => e.Command)
                .SequenceEqual([TrayCommand.Restart, TrayCommand.Quit])
            && !TrayMenu.Build([], null, updateReady: true, canRestart: false).Single(e => e.Command == TrayCommand.Restart).Enabled
            && TrayMenu.Build([], null).All(e => e.Command != TrayCommand.Restart), "Offer Restart to update in the tray while an update waits");
        using (var surfaces = new Surfaces(window, session, preferences, system: false))
        {
            session.Jobs.Add(Stored("Long video", TransferState.Active));
            window.Hide();
            surfaces.Execute(TrayCommand.Restart, Guid.Empty);
            Dispatcher.UIThread.RunJobs();
            Check(window.IsVisible && DialogTitle(window) == "Restart to finish updating?"
                && surfaces.Tray.Entries.Single(e => e.Command == TrayCommand.Restart) is { Enabled: false },
                "The tray's Restart to update asks first while downloads run, in a window brought back");
            window.OwnedWindows.Single().KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await Settle();
            session.Jobs.Clear();
        }

        var settings = new SettingsWindow(preferences, session, null, app);
        settings.Show(window);
        Dispatcher.UIThread.RunJobs();
        var action = settings.FindControl<Button>("UpdateAction")!;
        var extension = settings.FindControl<Button>("BrowserExtension")!;
        settings.Reviewing = true;
        Check((string?)action.Content == "Restart Downbender" && !action.IsEnabled && !extension.IsEnabled
            && ToolTip.GetTip(extension) is string reason && reason.Contains("reviewed"),
            "Settings says why Restart and Browser extension wait while a link is reviewed");
        settings.Reviewing = false;
        Check(action.IsEnabled && extension.IsEnabled && ToolTip.GetTip(extension) == null, "Enable them again after the review");

        feed.Version = "1.11.0";
        await app.CheckAsync(download: false);
        Dispatcher.UIThread.RunJobs();
        Check(app is { ReadyVersion: "1.10.0", AvailableVersion: "1.11.0" } && text.Text == "Downbender v1.11.0 is available"
            && Control<Button>(window, "UpdateNowButton").IsVisible && !Control<Button>(window, "RestartButton").IsVisible
            && settings.FindControl<TextBlock>("UpdateDetail")!.Text == "Downbender v1.9.1 → v1.11.0" && (string?)action.Content == "Update now",
            "Offer a newer version found while an older one waits, instead of calling it ready");
        Click(Control<Button>(window, "LaterButton"));
        Check(text.Text == "Downbender was updated" && ReadyHelp().StartsWith("Downbender 1.10.0 installs")
            && Control<Button>(window, "RestartButton").IsVisible, "Name the downloaded version, not the found one, in the ready text");
        settings.Close();
        Close(window);
    }

    private static void TestDecisiveErrors()
    {
        string privateVideo = "WARNING: [youtube] abc: Unable to download format 18: HTTP Error 403: Forbidden\n"
            + "ERROR: [youtube] abc: Private video. Sign in if you've been granted access to this video";
        string unsupported = "[debug] ffmpeg version N-118403-g0e7c2a6287 Copyright (c) 2000-2025\nERROR: Unsupported URL: https://example.org/page";
        Check(!ErrorHints.IsTransient(ErrorHints.Decisive(privateVideo)) && !ErrorHints.IsTransient(ErrorHints.Decisive(unsupported))
            && ErrorHints.IsTransient(ErrorHints.Decisive("WARNING: slow\nERROR: unable to download video data: HTTP Error 403: Forbidden"))
            && ErrorHints.IsTransient(ErrorHints.Decisive("[Errno 11001] getaddrinfo failed")),
            "Judge a retry by yt-dlp's ERROR lines, not by the warnings and debug lines before them");
    }

    private static void TestMp4Profile()
    {
        var media = new MediaClient(Root, null, new Preferences());
        var job = new Download { Title = "Clip", Folder = Root, Url = Links.Parse("https://www.youtube.com/watch?v=abc"), Format = new(Output.Video, 1080) };
        string Selector(MediaClient.Attempt? attempt = null) { var args = media.Arguments(job, attempt); return args[args.IndexOf("-f") + 1]; }
        Check(Selector() == "bv*[height=1080][vcodec^=avc1]+ba[ext=m4a]/bv*[height<=1080][vcodec^=avc1]+ba[ext=m4a]/b[height<=1080][ext=mp4]/b[height<=1080]"
            && Selector(new(SavedAsMkv: true)) == "bv[height=1080]+ba/b[height=1080]/bv[height<=1080]+ba/b[height<=1080]",
            "Use the macOS MP4 profile, so a site without AVC1 falls back to MKV instead of merging VP9 into MP4");
    }

    private static void TestTemplateHoles()
    {
        const string expansion = "Home and environment-variable expansion are not allowed.";
        Check(NameTemplates.ValidationMessage("%(title)s %%TEMP%%.%(ext)s") == expansion
            && NameTemplates.ValidationMessage("%(title)s - %(id)s %%USERPROFILE%%.%(ext)s") == null
            && NameTemplates.ValidationMessage("%(title)s %%USERPROFILE%%.%(ext)s") == expansion
            && NameTemplates.ValidationMessage("%(title)s - 100%%.%(ext)s") == null
            && NameTemplates.ValidationMessage("100%% %(title)s.%(ext)s") == null,
            "Refuse a literal % that Windows would read as an environment variable, and only that");
        string title = new('t', 170);
        Check(NameTemplates.Bounded("%(title)200s.%(ext)s", 150, title) == "%(title)100.100s.%(ext)s"
            && NameTemplates.Bounded("%(title)-30s.%(ext)s", 150, title) == "%(title)-30.100s.%(ext)s",
            "Never pad a field past the room it was given");
        Check(NameTemplates.Bounded("%(title).200s.%(ext)s", 150, title) == "%(title).100s.%(ext)s"
            && NameTemplates.Bounded("%(title)S.%(ext)s", 150, title) == "%(title).100S.%(ext)s"
            && NameTemplates.Bounded("%(title).40s.%(ext)s", 150, title) == "%(title).40s.%(ext)s",
            "Fit explicit precisions and sanitized titles instead of blaming the folder");
        Check(NameTemplates.Bounded("%(id)s %(channel_id)s %(uploader_id).50s.%(ext)s", 150, title)
              == "%(id).32s %(channel_id).32s %(uploader_id).32s.%(ext)s", "Bound identifiers too");
    }

    private static void TestRedactionEdges()
    {
        string runaway = "Cannot open '" + "/tmp" + string.Concat(Enumerable.Repeat("/folder", 40)) + " and more";
        var watch = Stopwatch.StartNew();
        string cleaned = DiagnosticReport.Sanitize(runaway);
        Check(watch.ElapsedMilliseconds < 1000 && !cleaned.Contains("/folder/folder"), "Redact an unclosed quoted path without stalling");
        string share = DiagnosticReport.Sanitize(@"PermissionError: [Errno 13] Permission denied: '\\\\NAS\\rey\\Downloads\\clip.mp4'");
        string plainShare = DiagnosticReport.Sanitize(@"Could not open \\NAS\rey\Downloads\clip.mp4 for writing");
        string apostrophe = DiagnosticReport.Sanitize("ERROR: unable to open for writing: \"C:\\\\Users\\\\Rey O'Brien\\\\Videos\\\\clip.mp4\"");
        Check(!share.Contains("NAS") && !share.Contains("rey") && !plainShare.Contains("rey") && !apostrophe.Contains("Brien")
            && apostrophe.Contains("<path>"), "Remove network shares as Python prints them, and paths with an apostrophe");
    }

    private static void TestUnreadableSettings()
    {
        if (OperatingSystem.IsWindows()) return;
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "unreadable-settings")).FullName, "settings.json");
        new Preferences { CookiesBrowser = "firefox", DefaultQuality = "v720" }.Save(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            var preferences = Preferences.Load(path);
            preferences.DefaultQuality = "v1080";
            preferences.Save();
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Check(preferences.ReadError != null && preferences.CookiesBrowser == null && !preferences.WasDamaged
                && Preferences.Load(path) is { CookiesBrowser: "firefox", DefaultQuality: "v720" },
                "Keep a settings file that couldn't be read instead of overwriting it with the defaults");
            File.SetUnixFileMode(path, UnixFileMode.None);
            var window = new MainWindow(new Session { Accepted = true, Folder = Root }, null, preferences: Preferences.Load(path));
            Opened.Add(window);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Check(NoticeText(window).StartsWith("Downbender couldn't read its saved settings"), "Say the settings couldn't be read");
            Close(window);
        }
        finally { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    private sealed class InstantTransfer : ITransfer
    {
        public Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token) =>
            Task.FromResult(Path.Combine(Root, job.Title));
        public void Discard(Download job) { }
    }

    private static async Task TestFailingNotice()
    {
        var session = new Session { Accepted = true, Folder = Root, Parallelism = 1 };
        var queue = new TransferQueue(session, new InstantTransfer());
        queue.Finished += _ => throw new InvalidOperationException("The notification could not be shown.");
        Download first = Job("first.zip"), second = Job("second.zip");
        queue.Add([first, second]);
        Check(await Until(() => second.IsComplete) && first.IsComplete && !queue.Idle.IsFaulted,
            "Start the next download even when a completion notice fails");
    }

    private static async Task TestBrokenNightly()
    {
        var feed = new ChannelFeed();
        string root = Path.Combine(Root, "engine-broken-nightly");
        string bundled = UpdaterBundled(root, "2026.12.12");
        EngineUpdater Engine() => new(bundled, root, new HttpClient(feed), UpdaterFakeVersion, new UpdaterClock(), Architecture.X64);
        var engine = Engine();
        feed.Publish(nightly: true, "2026.12.14.235905", UpdaterEngineZip("2026.12.14.235905"), prerelease: true);
        await engine.InstallNightlyAsync();
        string damaged = engine.NightlyExecutablePath!;
        // As after an antivirus quarantined part of it: still there, but it no longer runs.
        File.WriteAllText(damaged, "Traceback: No module named 'yt_dlp'");
        engine = Engine();
        var preferences = new Preferences { EngineChannel = Preferences.NightlyChannel };
        var window = new MainWindow(new Session { Accepted = true, Folder = Root }, null, null, null, engine, preferences);
        Opened.Add(window);
        window.Show();
        var (info, path) = await MediaOf(window).ResolveAsync(Preferences.NightlyChannel, default);
        Dispatcher.UIThread.RunJobs();
        Check(info.Channel == Preferences.StableChannel && path == engine.ExecutablePath && preferences.EngineChannel == Preferences.StableChannel
            && NoticeText(window) == "Nightly couldn't launch or report its version. Stable is active.",
            "Run with stable when the nightly no longer starts, and switch the saved choice back as macOS does");
        var result = await engine.InstallNightlyAsync();
        Check(result.Status == EngineUpdateStatus.Updated && engine.NightlyExecutablePath != damaged
            && await engine.ValidateNightlyAsync() == "2026.12.14.235905", "Install a damaged nightly again even when it is the latest");
        Close(window);
    }

    private static void TestSharedConnections()
    {
        var registry = new MemoryRegistry();
        string manifest = Path.Combine(Root, "shared-bridge", "host.json"), exe = Path.Combine(Root, "Downbender.exe");
        ExtensionBrowser? Through(ExtensionBrowser browser) => BrowserBridge.ConnectedThrough(browser, registry, manifest);
        BrowserBridge.Connect(ExtensionBrowser.Chrome, registry, manifest, exe);
        Check(Through(ExtensionBrowser.Edge) == ExtensionBrowser.Chrome && Through(ExtensionBrowser.Brave) == ExtensionBrowser.Chrome
            && Through(ExtensionBrowser.Chromium) == ExtensionBrowser.Chrome && Through(ExtensionBrowser.Chrome) == null,
            "See which browsers reach Downbender through Chrome's connection");
        BrowserBridge.Connect(ExtensionBrowser.Edge, registry, manifest, exe);
        Check(Through(ExtensionBrowser.Edge) == null, "A browser with its own connection uses only that one");
        BrowserBridge.Disconnect(ExtensionBrowser.Edge, registry, manifest);
        BrowserBridge.Connect(ExtensionBrowser.Brave, registry, manifest, exe);
        Check(Through(ExtensionBrowser.Edge) == ExtensionBrowser.Chromium, "Follow Edge's order: Chromium's key before Chrome's");
        registry.Set(BrowserBridge.Key(@"Microsoft\Edge"), Path.Combine(Root, "other.json"));
        Check(Through(ExtensionBrowser.Edge) == null, "A key of its own pointing elsewhere hides the others");
    }

    private static async Task TestExtensionKeyboard()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        var host = new FakeExtensionHost();
        var shown = BrowserExtensionDialog.ShowAsync(window, null, null, host);
        Check(await Until(() => window.OwnedWindows.Count == 1 && Texts(window.OwnedWindows[0]).Contains("Browser")), "Open the extension dialog");
        var dialog = window.OwnedWindows[0];
        IInputElement? Focused() => dialog.FocusManager?.GetFocusedElement();
        Check(await Until(() => Focused() is ComboBox), "Start the keyboard on the browser picker, not on the window behind");
        ((ComboBox)Focused()!).SelectedIndex = 1;
        await Settle();
        Check(Focused() is ComboBox { SelectedIndex: 1 } picker && dialog.GetLogicalDescendants().Contains(picker), "Keep the keyboard on the picker after choosing a browser");
        var install = ButtonIn(dialog, "Install extension");
        install.Focus(NavigationMethod.Tab);
        Click(install);
        await Settle();
        Check(Focused() is Button { Content: "Show folder" }, "Keep the keyboard on the dialog's actions after installing");
        var before = Focused();
        int checks = host.Checks;
        window.Activate();
        dialog.Activate();
        // The check runs on the thread pool, which a busy machine may start late: wait for it, then
        // let its answer reach the dialog.
        bool checkedAgain = await Until(() => host.Checks > checks);
        await Settle();
        Check(checkedAgain && ReferenceEquals(Focused(), before) && dialog.GetLogicalDescendants().Contains((Avalonia.Controls.Control)before!),
            "Coming back with nothing changed keeps the dialog and its focus as they were");
        Click(ButtonIn(dialog, "Disconnect"));
        await Settle();
        Check(host.On.Count == 0 && ButtonIn(dialog, "Install extension") != null, "Disconnect the browser shown");
        dialog.Close();
        await shown;

        host.On.Add(ExtensionBrowser.Chrome);
        host.Fallback[ExtensionBrowser.Edge] = ExtensionBrowser.Chrome;
        shown = BrowserExtensionDialog.ShowAsync(window, null, null, host);
        Check(await Until(() => window.OwnedWindows.Count == 1 && Texts(window.OwnedWindows[0]).Contains("Connected")), "Open it again");
        dialog = window.OwnedWindows[0];
        dialog.GetLogicalDescendants().OfType<ComboBox>().Single().SelectedIndex = 1;
        await Settle();
        Check(Texts(dialog).Any(t => t.StartsWith("Microsoft Edge uses the connection of Google Chrome")) 
            && !dialog.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible && b.Content is "Disconnect"),
            "Show a browser that reaches Downbender through another one's connection as connected");
        dialog.Close();
        await shown;
        Close(window);
    }
}
