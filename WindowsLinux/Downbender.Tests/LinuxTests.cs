using Avalonia.Controls;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

// Linux behaviour, tested through injected environment, paths and fakes so it runs on macOS too.
internal static partial class Tests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    // Linux paths and behaviour: run on Linux and macOS, not on Windows, where Path.Combine uses \.
    private static async Task TestLinux()
    {
        if (OperatingSystem.IsWindows()) return;
        TestLinuxPaths();
        TestLinuxFileManager();
        TestDesktopEntry();
        TestExtensionCopy();
        TestLinuxStartup();
        TestLinuxBrowserFolders();
        TestLinuxBrowserSearch();
        TestLinuxCaller();
        TestLinuxNotifications();
        TestLinuxDesktopDetails();
        TestLinuxCookies();
        TestLinuxEngine();
        await Task.CompletedTask;
    }

    private static void TestLinuxBrowserFolders()
    {
        string config = Path.Combine(Root, "xdg-config"), manifest = Path.Combine(Root, "linux-bridge", "com.naztirs.downbender.json");
        var registry = new LinuxHostFolders(config);
        string chromeKey = Path.Combine(config, "google-chrome", "NativeMessagingHosts", "com.naztirs.downbender.json");
        const string launcher = "/home/a/D.AppImage", moved = "/home/a/Moved.AppImage";
        string? ManifestPath() =>
            System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest)).RootElement.GetProperty("path").GetString();

        Check(registry.Keys(ExtensionBrowser.Brave).SequenceEqual([
                Path.Combine(config, "BraveSoftware", "Brave-Browser", "NativeMessagingHosts", "com.naztirs.downbender.json")])
              && registry.Fallbacks(ExtensionBrowser.Edge).Length == 0, "Look where each Linux browser reads its native hosts");

        BrowserBridge.Connect(ExtensionBrowser.Chrome, registry, manifest, launcher);
        Check(File.ResolveLinkTarget(chromeKey, returnFinalTarget: false)?.FullName == manifest && ManifestPath() == launcher,
            "Link Chrome's native host folder to Downbender's manifest");
        Check(BrowserBridge.IsConnected(ExtensionBrowser.Chrome, registry, manifest)
              && BrowserBridge.Status(ExtensionBrowser.Chrome, registry, manifest) == ExtensionStatus.Waiting,
            "Wait for the extension once Chrome is set up on Linux");
        BrowserBridge.Connect(ExtensionBrowser.Brave, registry, manifest, launcher);
        Check(BrowserBridge.ConnectedThrough(ExtensionBrowser.Chromium, registry, manifest) == null
              && !BrowserBridge.IsConnected(ExtensionBrowser.Chromium, registry, manifest),
            "Never count Brave's registration for Chromium on Linux");

        Check(BrowserBridge.Registration(manifest, moved) == BridgeRegistration.Moved, "Notice that the AppImage moved");
        BrowserBridge.Register(true, registry, manifest, moved);
        Check(BrowserBridge.Registration(manifest, moved) == BridgeRegistration.Current && ManifestPath() == moved,
            "Point the browsers at the AppImage where it is now");

        BrowserBridge.Disconnect(ExtensionBrowser.Chrome, registry, manifest);
        BrowserBridge.Disconnect(ExtensionBrowser.Brave, registry, manifest);
        Check(new FileInfo(chromeKey) is { Exists: false, LinkTarget: null } && !File.Exists(manifest),
            "Remove the links and the manifest with the last browser");

        Directory.CreateDirectory(Path.GetDirectoryName(chromeKey)!);
        File.WriteAllText(chromeKey, "{}");
        Check(!BrowserBridge.IsConnected(ExtensionBrowser.Chrome, registry, manifest), "Ignore another program's file at Chrome's key");
        BrowserBridge.Connect(ExtensionBrowser.Chrome, registry, manifest, launcher);
        Check(File.ResolveLinkTarget(chromeKey, false)?.FullName == manifest, "Replace that file with Downbender's link");

        Check(BrowserBridge.HostCallOf(["Downbender", BrowserBridge.Origin], Env(("APPIMAGE", launcher)))?.Program == launcher,
            "Note the AppImage, not its mount, when a browser starts the helper");
    }

    // An update brings a new extension inside the AppImage: the copy the browser loads follows on the
    // next start, without anyone opening the Browser extension dialog.
    private static void TestLinuxStartup()
    {
        string folder = Path.Combine(Root, "linux-startup"), bundled = Path.Combine(folder, "app", "ChromeExtension");
        string stable = Path.Combine(folder, "data", "ChromeExtension"), dataHome = Path.Combine(folder, "share");
        Directory.CreateDirectory(bundled);
        File.WriteAllText(Path.Combine(bundled, "manifest.json"), "{\"version\":\"1\"}");
        LinuxStartup.Integrate("/home/a/D.AppImage", dataHome, Path.Combine(folder, "config"), () => [1], _ => { }, bundled, stable);
        Check(File.Exists(Path.Combine(dataHome, "applications", "downbender.desktop"))
              && File.ReadAllText(Path.Combine(stable, "manifest.json")) == "{\"version\":\"1\"}", "Set up the menu entry and the extension copy on start");
        File.WriteAllText(Path.Combine(bundled, "manifest.json"), "{\"version\":\"2\"}");
        LinuxStartup.Integrate("/home/a/D.AppImage", dataHome, Path.Combine(folder, "config"), () => [1], _ => { }, bundled, stable);
        Check(File.ReadAllText(Path.Combine(stable, "manifest.json")) == "{\"version\":\"2\"}",
            "Bring an updated extension to the browser's copy on the next start");
    }

    private static void TestExtensionCopy()
    {
        string bundled = Path.Combine(Root, "bundled-extension"), target = Path.Combine(Root, "stable-extension");
        Directory.CreateDirectory(Path.Combine(bundled, "icons"));
        File.WriteAllText(Path.Combine(bundled, "manifest.json"), "{\"version\":\"1\"}");
        File.WriteAllText(Path.Combine(bundled, "content.js"), "one");
        File.WriteAllText(Path.Combine(bundled, "icons", "16.png"), "png");
        string[] Listing(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f)).Where(f => f != ".downbender-source").Order().ToArray();

        Check(ExtensionCopy.Ensure(bundled, target) == target && Listing(target).SequenceEqual(Listing(bundled))
              && File.ReadAllText(Path.Combine(target, "manifest.json")) == "{\"version\":\"1\"}",
            "Copy the browser extension to a folder that survives restarts");
        string stamp = Path.Combine(target, ".downbender-source");
        var stamped = File.GetLastWriteTimeUtc(stamp);
        ExtensionCopy.Ensure(bundled, target);
        Check(File.GetLastWriteTimeUtc(stamp) == stamped, "Leave an up-to-date extension copy alone");

        File.WriteAllText(Path.Combine(bundled, "content.js"), "two");
        File.Delete(Path.Combine(bundled, "icons", "16.png"));
        Check(ExtensionCopy.Ensure(bundled, target) == target && Listing(target).SequenceEqual(Listing(bundled))
              && File.ReadAllText(Path.Combine(target, "content.js")) == "two",
            "Refresh the extension copy in place after an update");

        Directory.Delete(bundled, recursive: true);
        ExtensionCopy.Ensure(bundled, target);
        Check(File.ReadAllText(Path.Combine(target, "content.js")) == "two", "Keep the extension copy when the app has none");
    }

    // Checks that need Avalonia's UI thread (bitmaps, windows); run inside the headless session.
    private static async Task TestLinuxInterface()
    {
        if (OperatingSystem.IsWindows()) return;
        using (var icon = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(DesktopEntry.MenuIcon())))
            Check(icon.PixelSize == new Avalonia.PixelSize(256, 256), "Give the app menu a 256 px icon");
        await TestLinuxExtensionDialog();
        TestTrayHost();
    }

    // GNOME without the AppIndicator extension shows no tray: hiding there would lose the window.
    private static void TestTrayHost()
    {
        var session = new Session { Accepted = true, Folder = Root };
        var window = Open(session);
        var preferences = new Preferences { ShowTrayIcon = true, CloseToTray = true };
        using (var without = new Surfaces(window, session, preferences, system: false, trayHost: () => false))
        {
            without.Tray.IsVisible = true;
            Check(!without.HidesOnClose, "Close instead of hiding when the desktop shows no tray");
        }
        using (var without = new Surfaces(window, session, preferences, system: false, trayHost: () => false))
        {
            without.Tray.IsVisible = true;
            Check(!without.UserClose(WindowCloseReason.WindowClosing, programmatic: false), "Let the close quit when there is no tray");
        }
        using (var with = new Surfaces(window, session, preferences, system: false, trayHost: () => true))
        {
            with.Tray.IsVisible = true;
            Check(with.HidesOnClose, "Hide in the tray when the desktop shows one");
            Check(!with.UserClose(WindowCloseReason.WindowClosing, programmatic: true)
                  && !with.UserClose(WindowCloseReason.ApplicationShutdown, programmatic: false),
                "Quit when the app or the session closes the window");
            Check(with.UserClose(WindowCloseReason.WindowClosing, programmatic: false), "Take the user's close to hide the window");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Check(!window.IsVisible, "Hide the window in the tray on the user's close");
        }
        Close(window);
    }

    private sealed class LinuxFakeHost(params ExtensionBrowser[] installed) : IExtensionHost
    {
        public readonly HashSet<ExtensionBrowser> Registered = [];
        public string ExtensionFolder => Path.Combine(Root, "stable-extension");
        public bool HasExtension => true;
        public bool SnapOnly { get; init; }
        public IReadOnlyList<ExtensionBrowser> Browsers() => installed;
        public bool IsConnected(ExtensionBrowser browser) => Registered.Contains(browser);
        public ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser) => null;
        public ExtensionStatus Status(ExtensionBrowser browser) =>
            Registered.Contains(browser) ? ExtensionStatus.Waiting : ExtensionStatus.NotSetUp;
        public void Connect(ExtensionBrowser browser) => Registered.Add(browser);
        public void Disconnect(ExtensionBrowser browser) => Registered.Remove(browser);
        public void OpenExtensionsPage(ExtensionBrowser browser) { }
        public void ShowFolder() { }
    }

    private static async Task TestLinuxExtensionDialog()
    {
        var owner = new Avalonia.Controls.Window { Width = 900, Height = 700 };
        owner.Show();
        Task shown = Task.CompletedTask;
        async Task<Avalonia.Controls.Window> Open(IExtensionHost host)
        {
            shown = BrowserExtensionDialog.ShowAsync(owner, null, null, host, linux: true);
            Check(await Until(() => owner.OwnedWindows.Count == 1), "Open the browser extension dialog on Linux");
            return owner.OwnedWindows[0];
        }
        async Task Close(Avalonia.Controls.Window dialog)
        {
            dialog.Close();
            await shown;
        }

        var snap = await Open(new LinuxFakeHost { SnapOnly = true });
        Check(await Until(() => Texts(snap).Any(t => t.StartsWith("Chromium installed as a Snap can't talk to Downbender."))),
            "Explain that a Snap browser cannot use the extension");
        await Close(snap);

        var dialog = await Open(new LinuxFakeHost(ExtensionBrowser.Chrome));
        var install = await Until(() => dialog.GetVisualDescendants().OfType<Avalonia.Controls.Button>()
            .Any(b => b.IsEffectivelyVisible && b.Content as string == "Install extension"));
        dialog.GetVisualDescendants().OfType<Avalonia.Controls.Button>().First(b => b.Content as string == "Install extension")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Check(install && await Until(() => Texts(dialog).Any(t => t.Contains("Ctrl+L"))),
            "Tell Linux users how to reach the hidden extension folder");
        Check(!Texts(dialog).Any(t => t.Contains("AppData") || t.Contains("Windows") || t.Contains("File Explorer")),
            "Keep Windows words out of the Linux extension dialog");
        await Settle();
        await Close(dialog);
        owner.Close();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    private static void TestLinuxEngine()
    {
        if (OperatingSystem.IsWindows()) return;
        const DesktopSystem linux = DesktopSystem.Linux;
        var x64 = System.Runtime.InteropServices.Architecture.X64;
        Check(EngineUpdater.SelectAsset(["yt-dlp_linux.zip", "yt-dlp_linux", "yt-dlp_win.zip"], x64, linux) == new EngineAsset("yt-dlp_linux.zip", true)
              && EngineUpdater.SelectAsset(["yt-dlp_linux", "yt-dlp_win.zip"], x64, linux) == new EngineAsset("yt-dlp_linux", false)
              && EngineUpdater.SelectAsset(["yt-dlp_linux_aarch64.zip"], System.Runtime.InteropServices.Architecture.Arm64, linux)
                 == new EngineAsset("yt-dlp_linux_aarch64.zip", true)
              && EngineUpdater.ExecutableFor(linux) == "yt-dlp", "Pick yt-dlp's Linux build, the directory build first");

        // yt-dlp_linux.zip holds yt-dlp_linux beside _internal (checked against the 2026.12.12 release).
        string folder = Path.Combine(Root, "linux-engine"), archive = Path.Combine(folder, "yt-dlp_linux.zip");
        Directory.CreateDirectory(folder);
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry("yt-dlp_linux").Open())) writer.Write("#!/bin/sh\n");
            using (var writer = new StreamWriter(zip.CreateEntry("_internal/base_library.zip").Open())) writer.Write("x");
        }
        string target = Path.Combine(folder, "2026.12.12");
        EngineUpdater.Unpack(archive, new EngineAsset("yt-dlp_linux.zip", true), target, linux);
        string program = Path.Combine(target, "yt-dlp");
        Check(File.Exists(program) && Directory.Exists(Path.Combine(target, "_internal")) && !File.Exists(Path.Combine(target, "yt-dlp_linux"))
              && File.GetUnixFileMode(program).HasFlag(UnixFileMode.UserExecute), "Install yt-dlp's Linux build as an executable yt-dlp");
        string single = Path.Combine(folder, "yt-dlp_linux"), singleTarget = Path.Combine(folder, "single");
        File.WriteAllText(single, "#!/bin/sh\n");
        EngineUpdater.Unpack(single, new EngineAsset("yt-dlp_linux", false), singleTarget, linux);
        Check(File.GetUnixFileMode(Path.Combine(singleTarget, "yt-dlp")).HasFlag(UnixFileMode.UserExecute),
            "Install the single-file Linux build as an executable yt-dlp");

        const DesktopSystem system = DesktopSystem.Linux;
        Check(ErrorHints.For("OSError: [Errno 36] File name too long: 'x'", system) is
              { Title: "The folder's path is too long", ActionId: ErrorHints.ChooseFolder } deep && !deep.Detail.Contains("Windows")
              && ErrorHints.For("PermissionError: [Errno 13] Permission denied: 'x'", system) is
              { Title: "Downbender can't write to this folder" } denied && !denied.Detail.Contains("Windows"),
            "Explain folder problems on Linux without blaming Windows");
        Check(ErrorHints.For("ERROR: cannot decrypt v11 cookies: no key found", system)!.Detail.Contains("keyring"),
            "Pass the system on to the cookie hints");
        Check(SettingsWindow.TrayNoteFor(system) == "Closing the window keeps downloads going from the tray icon, when the desktop shows one."
              && !SettingsWindow.CookiesNoteFor(system).Contains("Windows")
              && SettingsWindow.TrayNoteFor(DesktopSystem.Windows) == "Closing the window keeps downloads going from the notification area."
              && SettingsWindow.CookiesNoteFor(DesktopSystem.Windows).EndsWith("Firefox works best on Windows."),
            "Word the settings notes for each system");

        Check(DiagnosticReport.Sanitize("ERROR: /media/ana/USB/a.mp4") == "ERROR: <path>"
              && DiagnosticReport.Sanitize("ERROR: /mnt/data/a.mp4") == "ERROR: <path>"
              && DiagnosticReport.Sanitize("ERROR: /run/media/ana/USB/a.mp4") == "ERROR: <path>", "Hide removable drives' paths, which name the user");
    }

    private static void TestLinuxCookies()
    {
        const DesktopSystem linux = DesktopSystem.Linux;
        Check(Cookies.Installed(p => p == "/home/a/snap/firefox/common/.mozilla/firefox", linux, "/home/a").Select(b => b.Id)
              .SequenceEqual(["firefox"]), "Find Firefox installed as a Snap");
        Check(Cookies.Installed(p => p == "/home/a/.config/mozilla/firefox", linux, "/home/a").Select(b => b.Id).SequenceEqual(["firefox"])
              && Cookies.Installed(p => p == "/home/a/snap/chromium/common/chromium", linux, "/home/a").Count == 0,
            "List only the profile folders yt-dlp reads on Linux");
        Check(Cookies.Installed(p => p == "/home/a/.config/google-chrome" || p == "/home/a/.mozilla/firefox", linux, "/home/a")
              .Select(b => b.Id).SequenceEqual(["firefox", "chrome"]), "Find the Linux browsers' profile folders");
        Check(Cookies.For(linux).All(b => b.Support == CookieSupport.Works && b.Warning == null)
              && Cookies.Find("chrome", linux)!.Label == "Google Chrome" && Cookies.Find("firefox", linux)!.Label == "Firefox · recommended",
            "Promise no Windows trouble with cookies on Linux");
        Check(Cookies.DescribeFailure("ERROR: cannot decrypt v11 cookies: no key found", linux) is
              { ActionId: ErrorHints.OpenSettingsCookies } keyring && keyring.Detail.Contains("keyring") && !keyring.Detail.Contains("Windows"),
            "Explain a locked keyring on Linux");
        Check(Cookies.DescribeFailure("ERROR: database is locked (cookie)", linux) is
              { Title: "Close your browser first", ActionId: ErrorHints.Retry } locked && !locked.Detail.Contains("Windows"),
            "Explain a busy cookie file without Windows words");
    }

    private static void TestLinuxDesktopDetails()
    {
        // M2: the desktop answers later; the queue never waits for it.
        var job = Guid.NewGuid();
        var content = new ToastContent("Download complete", "Clip", DeepLink.ShowWindow, "Show in folder", DeepLink.Reveal(job));
        var answer = new TaskCompletionSource<uint>();
        DeepLink? opened = null;
        var sink = new FreedesktopNotifications((_, _) => answer.Task, _ => { }, link => opened = link, markup: true);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Check(sink.Show(content) && clock.Elapsed < TimeSpan.FromSeconds(1), "Show a notification without waiting for the desktop");
        answer.SetResult(7);
        sink.OnAction(7, "action");
        Check(opened == DeepLink.Reveal(job), "Follow a notification's button once the desktop numbered it");
        sink.Available = false;
        Check(!sink.Show(content), "Fall back to the sound when the desktop has no notifications");

        LinuxTray.Seen(":1.42");
        bool shown = LinuxTray.HostAvailable();
        LinuxTray.Seen("");
        Check(shown && !LinuxTray.HostAvailable(), "Follow the tray as the desktop shows and hides it");

        // M8: the extension folder never moves on Linux.
        Check(MainWindow.MovedNotice(linux: true) == "Downbender moved, so the browser connection now uses this copy."
              && MainWindow.MovedNotice(linux: false).Contains("Show folder"), "Word the moved notice for each system");

        // M9: what Downbender starts must not run inside the AppImage's mount.
        var start = LinuxDesktop.StartInfo(["xdg-open", "/home/a/Downloads"], Env(("HOME", "/home/a"), ("APPDIR", "/tmp/.mount_x"),
            ("PATH", "/tmp/.mount_x/usr/bin:/usr/local/bin:/usr/bin")));
        Check(start.WorkingDirectory == "/home/a" && start.Environment["PATH"] == "/usr/local/bin:/usr/bin"
              && !start.Environment.ContainsKey("APPIMAGE") && !start.Environment.ContainsKey("APPDIR")
              && !start.Environment.ContainsKey("OWD") && !start.Environment.ContainsKey("ARGV0")
              && start.ArgumentList.SequenceEqual(["/home/a/Downloads"]) && !start.UseShellExecute,
            "Start programs outside the AppImage's mount and variables");
    }

    private static void TestLinuxNotifications()
    {
        var job = Guid.NewGuid();
        var content = new ToastContent("Download complete", "Clip", DeepLink.ShowWindow, "Show in folder", DeepLink.Reveal(job));
        Check(FreedesktopNotifications.Actions(content).SequenceEqual(["default", "Open Downbender", "action", "Show in folder"]),
            "Offer the notification's click and its button to the desktop");
        Check(FreedesktopNotifications.Target(content, "default") == DeepLink.ShowWindow
              && FreedesktopNotifications.Target(content, "action") == DeepLink.Reveal(job)
              && FreedesktopNotifications.Target(content, "other") == null, "Follow the notification's click and its button");

        var hostile = content with { Body = "<a href=\"https://evil.example\">Clip</a> & <img src=x>" };
        Check(FreedesktopNotifications.Body(hostile, markup: true) == "&lt;a href=\"https://evil.example\"&gt;Clip&lt;/a&gt; &amp; &lt;img src=x&gt;"
              && FreedesktopNotifications.Body(hostile, markup: false) == hostile.Body,
            "Show a download's title as text, never as the notification's markup");

        const string complete = "/usr/share/sounds/freedesktop/stereo/complete.oga";
        const string warning = "/usr/share/sounds/freedesktop/stereo/dialog-warning.oga";
        string[] dirs = ["/usr/local/bin", "/usr/bin"];
        Func<string, bool> Has(params string[] files) => files.Contains;
        Check(LinuxSounds.Command(true, Has("/usr/bin/pw-play", "/usr/bin/paplay", complete), dirs)!
              .SequenceEqual(["/usr/bin/pw-play", complete]), "Play the completion sound with PipeWire first");
        Check(LinuxSounds.Command(false, Has("/usr/bin/paplay", warning), dirs)!.SequenceEqual(["/usr/bin/paplay", warning]),
            "Play the failure sound with PulseAudio");
        Check(LinuxSounds.Command(true, Has("/usr/bin/canberra-gtk-play", complete), dirs)!
              .SequenceEqual(["/usr/bin/canberra-gtk-play", "-f", complete]), "Fall back to the desktop's sound player");
        Check(LinuxSounds.Command(true, Has(complete), dirs) == null && LinuxSounds.Command(true, Has("/usr/bin/pw-play"), dirs) == null,
            "Stay silent without a player or a sound");
    }

    private static void TestLinuxCaller()
    {
        // Downbender (100) ← AppRun ← the AppImage's runtime ← Chrome.
        var chain = new SignalProcesses();
        chain.Parents[100] = 101;
        chain.Parents[101] = 102;
        chain.Parents[102] = 103;
        chain.Images[101] = new("AppRun", "/tmp/.mount_x/AppRun");
        chain.Images[102] = new("Downbender-linux-x64.AppImage", "/home/a/Downbender-linux-x64.AppImage");
        chain.Images[103] = new("chrome", "/opt/google/chrome/chrome");
        Check(BrowserCaller.Identify(["Downbender", BrowserBridge.Origin], chain) == ExtensionBrowser.Chrome,
            "Look past the AppImage's launchers to the browser that started the helper");
        Check(BrowserCaller.Classify(new("chromium", "/usr/lib/chromium/chromium")) == ExtensionBrowser.Chromium
              && BrowserCaller.Classify(new("chrome", "/usr/lib/chromium/chrome")) == ExtensionBrowser.Chromium
              && BrowserCaller.Classify(new("brave", "/opt/brave.com/brave/brave")) == ExtensionBrowser.Brave
              && BrowserCaller.Classify(new("msedge", "/opt/microsoft/msedge/msedge")) == ExtensionBrowser.Edge,
            "Recognise Chromium, Brave and Edge by their Linux programs");

        string proc = Path.Combine(Root, "proc");
        Directory.CreateDirectory(Path.Combine(proc, "123"));
        File.WriteAllText(Path.Combine(proc, "123", "stat"), "123 (chrome (x)) S 77 123 123 0 -1 4194560");
        File.CreateSymbolicLink(Path.Combine(proc, "123", "exe"), "/opt/google/chrome/chrome");
        var lookup = new LinuxProcessLookup(proc);
        Check(lookup.ParentOf(123) == 77 && lookup.ParentOf(999) == null, "Read a process's parent from /proc");
        Check(lookup.Image(123) == new ProcessImage("chrome", "/opt/google/chrome/chrome") && lookup.OwnerOf(5) == null,
            "Read a process's program from /proc");
        Directory.CreateDirectory(Path.Combine(proc, "124"));
        File.CreateSymbolicLink(Path.Combine(proc, "124", "exe"), "/opt/google/chrome/chrome (deleted)");
        Check(lookup.Image(124) == new ProcessImage("chrome", "/opt/google/chrome/chrome"),
            "Recognise a browser that was updated while it runs");
    }

    private static void TestLinuxBrowserSearch()
    {
        Check(BrowserBridge.LocateLinux(BrowserBridge.Info(ExtensionBrowser.Chrome), ["/usr/bin"], p => p == "/usr/bin/google-chrome-stable")
              == "/usr/bin/google-chrome-stable", "Find Chrome on the PATH");
        Check(BrowserBridge.LocateLinux(BrowserBridge.Info(ExtensionBrowser.Chromium), ["/snap/bin"], _ => true) == null,
            "Pass over Snap browsers, which cannot start Downbender");

        // Ubuntu's chromium-browser package installs a script that starts the Chromium Snap.
        string folder = Path.Combine(Root, "snap-wrappers");
        Directory.CreateDirectory(folder);
        string wrapper = Path.Combine(folder, "chromium-browser"), link = Path.Combine(folder, "chromium"), real = Path.Combine(folder, "chrome");
        File.WriteAllText(wrapper, "#!/bin/sh\nexec /snap/bin/chromium \"$@\"\n");
        File.CreateSymbolicLink(link, "/snap/bin/chromium");
        File.WriteAllBytes(real, [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1]);
        Check(BrowserBridge.LeadsToSnap(wrapper) && BrowserBridge.LeadsToSnap(link) && !BrowserBridge.LeadsToSnap(real),
            "Recognise a program that only starts a Snap");
        Check(BrowserBridge.LocateLinux(BrowserBridge.Info(ExtensionBrowser.Chromium), [folder], File.Exists) == null,
            "Pass over Ubuntu's chromium-browser, which starts the Snap");
    }

    private static void TestDesktopEntry()
    {
        Check(DesktopEntry.Quote("/home/a b/Down\"bender$1%.AppImage") == "\"/home/a b/Down\\\\\"bender\\\\$1%%.AppImage\"",
            "Quote the launcher in Exec as the Desktop Entry specification requires");
        Check(DesktopEntry.Quote("/a\\b`c") == "\"/a\\\\\\\\b\\\\`c\"", "Escape backslashes and backticks in Exec");
        Check(DesktopEntry.Content("/opt/D.AppImage").Split('\n', StringSplitOptions.RemoveEmptyEntries).SequenceEqual([
                "[Desktop Entry]", "Type=Application", "Name=Downbender", "Comment=Download manager for video, audio and files",
                "Exec=\"/opt/D.AppImage\" %u", "Icon=downbender", "Terminal=false", "Categories=Network;FileTransfer;",
                "MimeType=x-scheme-handler/downbender;", "StartupWMClass=Downbender"
            ]), "Describe Downbender for the app menu and downbender:// links");

        string data = Path.Combine(Root, "xdg-data"), config = Path.Combine(Root, "xdg-mime-config");
        var commands = new List<string[]>();
        byte[] icon = [1, 2, 3];
        bool first = DesktopEntry.Install("/home/a/D.AppImage", data, config, () => icon, commands.Add);
        string entry = Path.Combine(data, "applications", "downbender.desktop");
        Check(first && File.Exists(entry) && File.ReadAllBytes(Path.Combine(data, "icons", "hicolor", "256x256", "apps", "downbender.png"))
              .SequenceEqual(icon), "Install the desktop entry and its icon");
        Check(commands.Count == 2
              && commands[0].SequenceEqual(["xdg-mime", "default", "downbender.desktop", "x-scheme-handler/downbender"])
              && commands[1].SequenceEqual(["update-desktop-database", Path.Combine(data, "applications")]),
            "Make Downbender the handler of downbender:// links");
        Check(DesktopEntry.Install("/home/a/D.AppImage", data, config, () => icon, commands.Add) && commands.Count == 4,
            "Ask again for the link handler when the desktop did not record it");
        // What xdg-mime writes once it worked.
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "mimeapps.list"), "[Default Applications]\nx-scheme-handler/downbender=downbender.desktop\n");
        Check(!DesktopEntry.Install("/home/a/D.AppImage", data, config, () => icon, commands.Add) && commands.Count == 4,
            "Leave an unchanged desktop entry alone");
        Check(DesktopEntry.Install("/home/a/Apps/D.AppImage", data, config, () => icon, commands.Add) && commands.Count == 6
              && File.ReadAllText(entry).Contains("Exec=\"/home/a/Apps/D.AppImage\" %u"),
            "Follow the AppImage when it moves");
        Check(!DesktopEntry.Install("/home/a/Apps/D\nX.AppImage", data, config, () => icon, commands.Add)
              && File.ReadAllText(entry).Contains("Exec=\"/home/a/Apps/D.AppImage\" %u") && commands.Count == 6,
            "Never write a desktop entry for a path with a line break");
    }

    private static void TestLinuxFileManager()
    {
        Check(LinuxFileManager.FileUri("/home/a/My Videos/clip #1.mp4") == "file:///home/a/My%20Videos/clip%20%231.mp4",
            "Hand the file manager a file URI with every special character escaped");
        Check(LinuxFileManager.OpenCommand("/home/a/Downloads").SequenceEqual(["xdg-open", "/home/a/Downloads"]),
            "Open folders with the desktop's default file manager");
    }

    private static void TestLinuxPaths()
    {
        Check(Desktop.Launcher(Env(("APPIMAGE", "/home/a/Apps/Downbender-linux-x64.AppImage")), "/tmp/.mount_x/Downbender")
              == "/home/a/Apps/Downbender-linux-x64.AppImage", "Register the AppImage file, not its temporary mount");
        Check(Desktop.Launcher(Env(), "/opt/d/Downbender") == "/opt/d/Downbender", "Register the program itself outside an AppImage");
        Check(Desktop.Launcher(Env(("APPIMAGE", "")), "/opt/d/Downbender") == "/opt/d/Downbender", "Treat an empty APPIMAGE as unset");
        Check(LinuxPaths.ConfigHome(Env(("HOME", "/home/a"))) == "/home/a/.config", "Default the config folder to ~/.config");
        Check(LinuxPaths.ConfigHome(Env(("HOME", "/home/a"), ("XDG_CONFIG_HOME", "/x/cfg"))) == "/x/cfg",
            "Use XDG_CONFIG_HOME when it is set");
        Check(LinuxPaths.ConfigHome(Env(("HOME", "/home/a"), ("XDG_CONFIG_HOME", "cfg"))) == "/home/a/.config",
            "Ignore a relative XDG_CONFIG_HOME");
        Check(LinuxPaths.DataHome(Env(("HOME", "/home/a"))) == "/home/a/.local/share", "Default the data folder to ~/.local/share");
        Check(LinuxPaths.DataHome(Env(("HOME", "/home/a"), ("XDG_DATA_HOME", "/x/data"))) == "/x/data",
            "Use XDG_DATA_HOME when it is set");
    }
}
