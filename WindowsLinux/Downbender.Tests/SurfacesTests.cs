using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

// The tray, completion notices, clipboard offer, downbender:// links and browser picker: what
// macOS does in the menu bar, the Dock and its settings, checked without Windows.
internal static partial class Tests
{
    private static async Task TestSurfaces()
    {
        try
        {
            TestDeepLinks();
            await TestLinkForwarding();
            TestBrowserKeys();
            TestMediaLinks();
            TestTrayMenu();
            TestNotifier();
            TestToastFormat();
            await TestSurfacesWindow();
            await TestExtensionDialog();
        }
        finally
        {
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    private static void TestDeepLinks()
    {
        var add = DeepLink.Parse("downbender://add?url=https%3A%2F%2Fexample.org%2Fwatch%3Fv%3D1%26list%3D2");
        Check(add is { Kind: DeepLinkKind.Add } && add.Url!.AbsoluteUri == "https://example.org/watch?v=1&list=2",
            "Read the link of downbender://add?url=…, as on macOS");
        Check(DeepLink.Parse($"downbender://add?url=https%3A%2F%2Fexample.org%2F&ack={Guid.NewGuid()}") is { Kind: DeepLinkKind.Add }
            && DeepLink.Parse("downbender://add?url=https%3A%2F%2Fexample.org%2F&ack=nope") == null,
            "Accept the macOS ack id, and only a valid one");
        Check(DeepLink.Parse("DOWNBENDER://ADD/?url=https://example.org/a") is { Url.AbsoluteUri: "https://example.org/a" },
            "Accept any letter case and a trailing slash");
        string[] refused =
        [
            "downbender://add?url=file%3A%2F%2F%2FC%3A%2FWindows%2Fwin.ini",
            "downbender://add?url=javascript%3Aalert(1)",
            "downbender://add?url=ftp%3A%2F%2Fexample.org%2Fa",
            "downbender://add?url=https%3A%2F%2Fuser%3Apass%40example.org%2F",
            "downbender://add?url=",
            "downbender://add",
            "downbender://add?url=https%3A%2F%2Fa.org%2F&url=https%3A%2F%2Fb.org%2F",
            "downbender://add/extra?url=https%3A%2F%2Fexample.org%2F",
            "downbender://add:8080?url=https%3A%2F%2Fexample.org%2F",
            "downbender://evil?url=https%3A%2F%2Fexample.org%2F",
            "https://add?url=https%3A%2F%2Fexample.org%2F",
            "downbender://add?url=https://example.org/a b",
            "downbender://add?url=https%3A%2F%2Fexample.org%2Fa%20b%0A--smoke-test",
            "downbender://add?url=%E0%A4%A",
            "downbender://show?now=1",
            "downbender://reveal?id=../../file",
            $"downbender://reveal?id={Guid.NewGuid()}&id={Guid.NewGuid()}",
            "",
        ];
        Check(refused.All(text => DeepLink.Parse(text) == null), "Refuse local paths, other schemes, credentials and malformed links");
        Check(DeepLink.FromArguments(["downbender://show"]) == DeepLink.ShowWindow
            && DeepLink.FromArguments(["downbender://add?url=https://example.org/\"", "--smoke-test"]) == null
            && DeepLink.FromArguments(["--smoke-test"]) == null && DeepLink.FromArguments([]) == null,
            "Take a link only as the single argument, so a quote in it cannot add others");
        var url = Links.Parse("https://example.org/a?b=1&c=d e");
        var job = Guid.NewGuid();
        Check(DeepLink.Parse(DeepLink.Add(url).ToString())?.Url == url && DeepLink.Parse(DeepLink.Reveal(job).ToString())?.Job == job
            && DeepLink.Parse(DeepLink.ShowWindow.ToString()) == DeepLink.ShowWindow, "Write links that read back the same");
        Check(UrlScheme.Command(@"C:\Users\Ana\AppData\Local\NaztiRS.Downbender\current\Downbender.exe")
              == "\"C:\\Users\\Ana\\AppData\\Local\\NaztiRS.Downbender\\current\\Downbender.exe\" \"%1\"",
            "Register the scheme with the link as one quoted argument");
    }

    private static async Task TestLinkForwarding()
    {
        string pipe = "DownbenderLinkTest" + Guid.NewGuid().ToString("N")[..10];
        var received = new List<DeepLink>();
        int shown = 0;
        bool accept = true;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = RunningCopy.ListenAsync(() => shown++, stop.Token, pipe, link =>
        {
            lock (received) received.Add(link);
            return accept;
        });
        var add = DeepLink.Add(Links.Parse("https://example.org/clip?x=1&y=2"));
        Check(await RunningCopy.TryOpenAsync(add, pipe) && received.Single() == add && shown == 0,
            "Hand a downbender:// link to the running copy");
        var reveal = DeepLink.Reveal(Guid.NewGuid());
        Check(await RunningCopy.TryOpenAsync(reveal, pipe) && received[^1] == reveal, "Forward a notification's click");
        accept = false;
        Check(!await RunningCopy.TryOpenAsync(add, pipe), "Report a link the window could not take");
        Check(await RunningCopy.TryShowAsync(pipe) && shown == 1, "Still answer a plain second launch");

        // Anything that reaches the pipe is checked again.
        using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(2000);
            byte[] text = Encoding.UTF8.GetBytes("downbender://add?url=file%3A%2F%2F%2Fetc%2Fpasswd");
            var request = new byte[5 + text.Length];
            request[0] = 2;
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(1), text.Length);
            text.CopyTo(request, 5);
            await client.WriteAsync(request);
            var answer = new byte[1];
            await client.ReadExactlyAsync(answer);
            Check(answer[0] == 0 && received.Count == 3, "Refuse an invalid link sent straight to the pipe");
        }
        stop.Cancel();
        try { await server; } catch (OperationCanceledException) { }

        // A copy from before links were forwarded hangs up on them; it is asked to come forward instead.
        string old = "DownbenderOldCopy" + Guid.NewGuid().ToString("N")[..10];
        var older = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using var listener = new NamedPipeServerStream(old, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await listener.WaitForConnectionAsync();
                var request = new byte[1];
                await listener.ReadExactlyAsync(request);
                if (request[0] != 1) continue;
                await listener.WriteAsync(new byte[] { 1 });
                await listener.FlushAsync();
                return true;
            }
            return false;
        });
        Check(await RunningCopy.TryOpenAsync(add, old) && await older, "Fall back to showing an older running copy");
    }

    private sealed class MemoryRegistry : IHostRegistry
    {
        public readonly Dictionary<string, string> Keys = new(StringComparer.OrdinalIgnoreCase);
        public string? Get(string key) => Keys.GetValueOrDefault(key);
        public void Set(string key, string value) => Keys[key] = value;
        public void Delete(string key) => Keys.Remove(key);
    }

    private static void TestBrowserKeys()
    {
        var registry = new MemoryRegistry();
        string folder = Path.Combine(Root, "bridge"), manifest = Path.Combine(folder, "host.json");
        string exe = Path.Combine(Root, "Downbender.exe"), moved = Path.Combine(Root, "moved", "Downbender.exe");
        string Key(string browser) => BrowserBridge.Key(browser);
        bool On(ExtensionBrowser browser) => BrowserBridge.IsConnected(browser, registry, manifest);

        BrowserBridge.Register(true, registry, manifest, exe);
        Check(On(ExtensionBrowser.Chrome) && On(ExtensionBrowser.Edge) && !On(ExtensionBrowser.Brave) && !On(ExtensionBrowser.Chromium)
            && BrowserBridge.Registration(manifest, exe) == BridgeRegistration.Current,
            "Connect Chrome and Edge as before when nothing is connected");
        BrowserBridge.Connect(ExtensionBrowser.Brave, registry, manifest, exe);
        Check(registry.Get(Key("Chromium")) == manifest && registry.Get(Key(@"BraveSoftware\Brave-Browser")) == manifest
            && On(ExtensionBrowser.Chromium), "Register Brave where it looks first, which Chromium shares");
        BrowserBridge.Disconnect(ExtensionBrowser.Chrome, registry, manifest);
        Check(!On(ExtensionBrowser.Chrome) && On(ExtensionBrowser.Edge) && File.Exists(manifest), "Disconnect one browser only");
        BrowserBridge.Register(true, registry, manifest, moved);
        Check(!On(ExtensionBrowser.Chrome) && On(ExtensionBrowser.Brave)
            && JsonDocument.Parse(File.ReadAllText(manifest)).RootElement.GetProperty("path").GetString() == moved,
            "Move the connection to this copy without reconnecting what was disconnected");
        registry.Set(Key(@"Microsoft\Edge"), Path.Combine(Root, "other.json"));
        BrowserBridge.Disconnect(ExtensionBrowser.Edge, registry, manifest);
        Check(registry.Get(Key(@"Microsoft\Edge")) == Path.Combine(Root, "other.json"), "Leave a key that points elsewhere");
        BrowserBridge.Disconnect(ExtensionBrowser.Chromium, registry, manifest);
        Check(!On(ExtensionBrowser.Brave) && registry.Get(Key("Chromium")) == null && !File.Exists(manifest)
            && registry.Get(Key(@"BraveSoftware\Brave-Browser")) == manifest,
            "Remove the manifest with the last connected browser");
        BrowserBridge.Connect(ExtensionBrowser.Chromium, registry, manifest, exe);
        BrowserBridge.Register(false, registry, manifest, exe);
        Check(!registry.Keys.ContainsValue(manifest) && !File.Exists(manifest), "Disconnect every browser at once");

        var chrome = BrowserBridge.Info(ExtensionBrowser.Chrome);
        var chromium = BrowserBridge.Info(ExtensionBrowser.Chromium);
        string[] roots = [@"C:\Program Files", @"C:\Program Files (x86)", @"C:\Users\Ana\AppData\Local"];
        var present = new HashSet<string> { Path.Combine(roots[2], chromium.Program), @"D:\Apps\Google\Chrome\Application\chrome.exe" };
        Check(BrowserBridge.Locate(chromium, roots, present.Contains, []) == Path.Combine(roots[2], chromium.Program)
            && BrowserBridge.Locate(chrome, roots, present.Contains, [@"D:\Apps\Google\Chrome\Application\chrome.exe"])
               == @"D:\Apps\Google\Chrome\Application\chrome.exe"
            && BrowserBridge.Locate(chrome, roots, present.Contains, [@"C:\Users\Ana\AppData\Local\Chromium\Application\chrome.exe"]) == null,
            "Find browsers in their folders or among Windows' registered browsers, without mixing up Chrome and Chromium");
        Check(BrowserBridge.ProgramOf("\"C:\\Program Files\\BraveSoftware\\Brave-Browser\\Application\\brave.exe\" --profile")
              == @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe"
            && BrowserBridge.ProgramOf(@"C:\Chromium\chrome.exe --x") == @"C:\Chromium\chrome.exe" && BrowserBridge.ProgramOf("\"") == null,
            "Read the program of a browser's open command");
        Check(BrowserBridge.Supported.Select(b => b.Name).SequenceEqual(["Google Chrome", "Brave", "Microsoft Edge", "Chromium"]),
            "Offer the browsers in the macOS order");
    }

    private static void TestMediaLinks()
    {
        string?[] videos =
        [
            "https://www.youtube.com/watch?v=abc", " https://youtu.be/abc \n", "https://www.youtube.com/shorts/xyz",
            "https://music.youtube.com/watch?list=1&v=abc", "https://vimeo.com/123", "https://x.com/user/status/1",
            "https://www.tiktok.com/@a/video/1", "https://clips.twitch.tv/clip", "https://www.reddit.com/r/a/comments/b"
        ];
        string?[] others =
        [
            null, "", "https://www.youtube.com/watch", "https://www.youtube.com/watch?v=", "https://youtu.be/",
            "https://www.youtube.com/shorts/", "https://www.youtube.com/@channel", "https://vimeo.com/", "https://example.org/video.mp4",
            "Look: https://youtu.be/abc", "file:///C:/video.mp4", "https://user:pw@vimeo.com/1"
        ];
        Check(videos.All(text => MediaLinks.Detect(text) != null) && others.All(text => MediaLinks.Detect(text) == null),
            "Offer only video links from the sites macOS knows");
        var watcher = new ClipboardWatcher();
        Check(watcher.Check("https://youtu.be/one") != null && watcher.Check("https://youtu.be/one") == null
            && watcher.Check("plain text") == null && watcher.Check("https://youtu.be/one") == null
            && watcher.Check("https://youtu.be/two") != null && watcher.Check("https://youtu.be/one") != null,
            "Never offer the same clipboard link twice in a row");
        Check(ClipboardWatcher.Title(new Uri("https://www.reddit.com/archive.zip")) == "File link detected"
            && ClipboardWatcher.Title(new Uri("https://youtu.be/one")) == "Video link detected", "Name the prompt as on macOS");
    }

    private static Download Running(string title, double? percent, TransferState state = TransferState.Active)
    {
        var job = Stored(title, state);
        job.Progress = new(percent, "");
        return job;
    }

    private static void TestTrayMenu()
    {
        var jobs = new List<Download> { Running("A", 50), Running("B", null, TransferState.Queued) };
        var summary = QueueSummary.Of(jobs);
        Check(summary.Percent == 25 && summary.Text == "1 downloading · 1 queued"
            && summary.ToolTip == "Downbender — 1 downloading · 1 queued · 25%", "Summarise the queue like the macOS menu bar");
        Check(QueueSummary.Of([Running("A", null)]).Percent == null && QueueSummary.Of([Stored("F", TransferState.Failed)]).Text == "1 failed"
            && QueueSummary.Of([Stored("F", TransferState.Failed), Running("P", 30, TransferState.Paused)]).Text == "1 paused"
            && QueueSummary.Of([]).Text == "Idle" && QueueSummary.Of([]).ToolTip == "Downbender", "Word idle, failed and paused queues");
        Check(QueueSummary.Status(Running("A", 44.6)) == "45% downloaded" && QueueSummary.Status(Running("A", null)) == "Downloading…"
            && QueueSummary.Status(Running("P", 30, TransferState.Paused)) == "Paused at 30%"
            && QueueSummary.Status(Stored("D", TransferState.Complete)) == "Done", "Describe each download as on macOS");

        var empty = TrayMenu.Build([], null);
        Check(empty[0] is { Enabled: false } && empty.Any(e => e.Header == "No downloads")
            && empty.Any(e => e.Header == "Paste or drop a link in Downbender to begin.")
            && empty.Select(e => e.Header).Contains("Open Downbender") && empty.Select(e => e.Header).Contains("Downloads")
            && empty[^1] is { Header: "Quit", Command: TrayCommand.Quit } && !empty.Any(e => e.Header == "Pause all"),
            "Show the empty state, the app actions and Quit");

        var done = Stored("Finished_clip", TransferState.Complete);
        done.FilePath = Path.Combine(Root, "Finished_clip.mp4");
        var paused = Running("Waiting", 30, TransferState.Paused);
        var notice = new CompletionNotice(Guid.NewGuid(), done.Id, done.Title, true, done.FilePath);
        var menu = TrayMenu.Build([done, paused], notice);
        var row = menu.Single(e => e.Header.StartsWith("Finished_clip"));
        Check(menu[1].Header == "Download complete: Finished_clip"
            && menu[1].Children!.Select(c => c.Command).SequenceEqual([TrayCommand.NoticeAction, TrayCommand.DismissNotices])
            && menu[1].Children![0].Header == "Show in folder", "Show the completion notice with its action and Dismiss");
        Check(row.Children is [{ Header: "Show in folder", Command: TrayCommand.Reveal } reveal] && reveal.Job == done.Id
            && menu.Any(e => e.Header == "Waiting  —  Paused at 30%"), "List downloads; finished ones offer Show in folder");
        Check(menu.Single(e => e.Header == "Pause all").Enabled == false && menu.Single(e => e.Header == "Resume all").Enabled
            && menu.Single(e => e.Header == "Clear finished").Enabled, "Offer the batch actions that apply");
        Check(TrayMenu.Build([done], null).Count(e => e.Command is TrayCommand.PauseAll or TrayCommand.ResumeAll) == 0
            && TrayMenu.Build([done], null).Any(e => e.Command == TrayCommand.ClearFinished)
            && TrayMenu.Build([Stored("F", TransferState.Failed)], null).Any(e => e.Command == TrayCommand.ClearFinished),
            "Offer only Clear finished when nothing runs");
        var many = Enumerable.Range(0, 13).Select(i => Stored("Job " + i, TransferState.Paused)).ToList();
        Check(TrayMenu.Build(many, null).Any(e => e.Header == "3 more in Downbender…"), "Keep the menu short");
        Check(TrayMenu.State(QueueSummary.Of(jobs), notice) == TrayState.Active
            && TrayMenu.State(QueueSummary.Of([done]), notice) == TrayState.Finished
            && TrayMenu.State(QueueSummary.Of([done]), notice with { Success = false }) == TrayState.Failed
            && TrayMenu.State(QueueSummary.Of([done]), null) == TrayState.Idle, "Pick the icon for the state");
        Check(TrayMenu.Short(new string('x', 80)).Length == 48 && TrayMenu.Short("a\n  b") == "a b", "Shorten long titles");
    }

    private sealed class FakeToasts : INotificationSink
    {
        public readonly List<ToastContent> Shown = [];
        public int Cleared;
        public bool Accept = true;
        public bool Show(ToastContent content)
        {
            Shown.Add(content);
            return Accept;
        }
        public void Clear() => Cleared++;
    }

    private static Download Finished(string title, bool success)
    {
        var job = Stored(title, success ? TransferState.Complete : TransferState.Failed);
        if (success) job.FilePath = Path.Combine(Root, title + ".mp4");
        return job;
    }

    private static void TestNotifier()
    {
        var preferences = new Preferences();
        var toasts = new FakeToasts();
        var sounds = new List<bool>();
        var later = new List<Action>();
        var revealed = new List<string>();
        int attention = 0, opened = 0;
        bool active = false;
        var notifier = new Notifier(preferences)
        {
            IsActive = () => active, PlaySound = sounds.Add, System = toasts, RequestAttention = () => attention++,
            OpenApp = () => opened++, Reveal = revealed.Add, FileExists = path => path.EndsWith("Kept.mp4"),
            Later = (_, action) => later.Add(action)
        };
        notifier.DownloadFinished(Finished("First", true));
        notifier.DownloadFinished(Finished("Second", true));
        notifier.DownloadFinished(Finished("Broken", false));
        Check(notifier.Notices.Count == 3 && notifier.Current!.Title == "Broken" && attention == 3 && later.Count == 1
            && toasts.Shown.Count == 0 && sounds.Count == 0, "Gather completions in the background into one notification");
        later[0]();
        Check(toasts.Shown is [{ Heading: "2 downloads complete · 1 failed" } batch] && batch.Body == "Broken (failed)\nSecond\nFirst"
            && batch.Launch == DeepLink.ShowWindow && !batch.Silent, "Notify once for the batch, newest first");

        active = true;
        notifier.DownloadFinished(Finished("Front", true));
        notifier.DownloadFinished(Finished("Front failed", false));
        Check(sounds.SequenceEqual([true, false]) && toasts.Shown.Count == 1 && later.Count == 1,
            "Play the success or failure sound while the window is in front");
        active = false;
        preferences.Notifications = false;
        notifier.DownloadFinished(Finished("Quiet", true));
        Check(sounds.Count == 3 && later.Count == 1, "Play the sound instead when notifications are off");
        preferences.Notifications = true;
        preferences.Sounds = false;
        notifier.DownloadFinished(Finished("Silent", true));
        later[^1]();
        Check(sounds.Count == 3 && toasts.Shown[^1].Silent, "Keep notifications silent when sounds are off");
        preferences.Sounds = true;
        toasts.Accept = false;
        notifier.DownloadFinished(Finished("Refused", false));
        later[^1]();
        Check(sounds[^1] == false && sounds.Count == 4, "Fall back to the sound when Windows refuses the notification");
        Check(notifier.Notices.Count == Notifier.Limit, "Keep at most five notices");

        toasts.Accept = true;
        int shown = toasts.Shown.Count;
        notifier.DownloadFinished(Finished("Dismissed", true));
        notifier.DismissAll();
        later[^1]();
        Check(notifier.Current == null && toasts.Cleared == 1 && toasts.Shown.Count == shown,
            "Dismissing the banner drops the stack and Downbender's notifications");
        var paused = Stored("Paused", TransferState.Paused);
        notifier.DownloadFinished(paused);
        notifier.DownloadFinished(Stored("Cancelled", TransferState.Cancelled));
        Check(notifier.Current == null, "Never notify pauses or cancellations");

        var kept = Finished("Kept", true);
        notifier.DownloadFinished(kept);
        notifier.PerformPrimaryAction(notifier.Current!);
        notifier.DownloadFinished(Finished("Moved", true));
        notifier.PerformPrimaryAction(notifier.Current!);
        Check(revealed.SequenceEqual([kept.FilePath!]) && opened == 1 && notifier.Current == null,
            "Show the file when it is still there, otherwise open Downbender");
        notifier.DownloadFinished(kept);
        notifier.Forget(kept.Id);
        Check(notifier.Current == null, "Forget a notice once its notification was clicked");

        var one = Notifier.Compose([new CompletionNotice(Guid.NewGuid(), kept.Id, "Clip", true, kept.FilePath)]);
        var failed = Notifier.Compose([new CompletionNotice(Guid.NewGuid(), kept.Id, "Clip", false, null)]);
        Check(one is { Heading: "Download complete", Body: "Clip", ActionTitle: "Show in folder" } && one.Launch == DeepLink.Reveal(kept.Id)
            && failed is { Heading: "Download failed", ActionTitle: "Open Downbender" } && failed.Action == DeepLink.ShowWindow,
            "Word single notifications as on macOS");
        var five = Notifier.Compose(Enumerable.Range(0, 5).Select(i => new CompletionNotice(Guid.NewGuid(), Guid.NewGuid(), "T" + i, true, "x")).ToList());
        Check(five.Heading == "5 downloads complete" && five.Body.EndsWith("and 2 more"), "Summarise a long batch");
    }

    private static void TestToastFormat()
    {
        var content = new ToastContent("Download complete", "Tom & Jerry <1>", DeepLink.Reveal(Guid.Empty), "Show in folder",
            DeepLink.Reveal(Guid.Empty), Silent: true);
        var xml = System.Xml.Linq.XElement.Parse(ToastFormat.Xml(content));
        Check(xml.Attribute("activationType")?.Value == "protocol" && xml.Attribute("launch")?.Value == DeepLink.Reveal(Guid.Empty).ToString()
            && xml.Descendants("text").Select(t => t.Value).SequenceEqual(["Download complete", "Tom & Jerry <1>"])
            && xml.Element("actions")!.Element("action")!.Attribute("arguments")!.Value.StartsWith("downbender://reveal?id=")
            && xml.Element("audio")?.Attribute("silent")?.Value == "true", "Write the notification XML with escaped titles");
        using var icon = new MemoryStream();
        using (var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Downbender/App.ico"))) stream.CopyTo(icon);
        byte[] bytes = icon.ToArray();
        Check(ToastFormat.PngInIcon(bytes) is [0x89, (byte)'P', (byte)'N', (byte)'G', ..] && ToastFormat.PngInIcon(bytes[..30]) == null
            && ToastFormat.PngInIcon([]) == null, "Take the notification icon out of App.ico, and refuse a damaged one");
    }

    private static async Task TestSurfacesWindow()
    {
        var session = new Session { Accepted = true, Folder = Root };
        var job = Running("Clip", 40);
        session.Jobs.Add(job);
        var window = Open(session);
        var preferences = new Preferences();
        var toasts = new FakeToasts();
        var surfaces = new Surfaces(window, session, preferences, system: false, notifications: toasts);
        Dispatcher.UIThread.RunJobs();
        Check(surfaces.Banner != null, "Attach the completion banner to the window");
        var banner = surfaces.Banner!;
        Check(!banner.IsVisible && surfaces.Tray.Entries.Any(e => e.Header == "Clip  —  40% downloaded")
            && surfaces.Tray.Menu.Items.Count == surfaces.Tray.Entries.Count && surfaces.Tray.State == TrayState.Active
            && !surfaces.Tray.IsVisible && !surfaces.HidesOnClose,
            "Fill the tray menu from the queue; tests keep the icon hidden");

        // A failed analysis card and a cancelled download never notify; a finished run does, once.
        session.Jobs.Add(new Download
        {
            Url = Links.Parse("https://example.org/broken"), Title = "https://example.org/broken", Folder = Root,
            Format = new(Output.Video), State = TransferState.Failed, NeedsAnalysis = true
        });
        session.Jobs.Add(Stored("Stopped", TransferState.Cancelled));
        surfaces.Poll();
        Check(surfaces.Notifier.Notices.Count == 0 && !banner.IsVisible, "Notify nothing for failed analyses and cancellations");
        job.State = TransferState.Complete;
        job.FilePath = Path.Combine(Root, "Clip.mp4");
        window.OnFinished(job);
        surfaces.Poll();
        surfaces.Poll();
        window.UpdateLayout();
        Check(surfaces.Notifier.Notices.Count == 1, "One notice per finished download, from the queue alone");
        Check(banner.IsVisible && surfaces.Notifier.Current?.Title == "Clip" && surfaces.Tray.State == TrayState.Finished
            && banner.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Download complete")
            && ButtonIn(banner, "Show in folder") != null, "Show the completion banner and the finished tray icon");
        // A real click through the window: hit testing reads the last rendered frame.
        window.CaptureRenderedFrame()?.Dispose();
        var dismiss = banner.GetVisualDescendants().OfType<Button>()
            .Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Dismiss notification");
        var point = dismiss.TranslatePoint(new Point(dismiss.Bounds.Width / 2, dismiss.Bounds.Height / 2), window)!.Value;
        var linkBox = Control<TextBox>(window, "Address");
        var rows = Control<ListBox>(window, "Rows");
        double bannerTop = banner.TranslatePoint(default, window)!.Value.Y;
        double rowsBottom = rows.TranslatePoint(new Point(0, rows.Bounds.Height), window)!.Value.Y;
        Check(bannerTop > linkBox.TranslatePoint(new Point(0, linkBox.Bounds.Height), window)!.Value.Y
            && bannerTop + banner.Bounds.Height <= rowsBottom + 1 && rows.Padding.Bottom >= banner.Bounds.Height,
            "Float the banner over the bottom of the queue, clear of the link box, with room to scroll the last row past it");
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Check(!banner.IsVisible && surfaces.Notifier.Current == null && surfaces.Tray.State == TrayState.Idle && rows.Padding.Bottom == 0,
            "Dismiss the banner with its X, above the window controls");
        job.State = TransferState.Complete;
        window.OnFinished(job);
        Dispatcher.UIThread.RunJobs();
        dismiss.Focus(NavigationMethod.Tab);
        Click(dismiss);
        Dispatcher.UIThread.RunJobs();
        Check(!banner.IsVisible && linkBox.IsFocused, "Give the keyboard back to the link box when the banner closes under it");

        window.Hide();
        surfaces.Execute(TrayCommand.OpenApp, Guid.Empty);
        Check(window.IsVisible, "Open Downbender brings back a window hidden in the tray");
        var item = surfaces.Tray.Menu.Items.OfType<NativeMenuItem>().First(i => (string?)i.Header == "Open Downbender");
        window.Hide();
        var bridge = item.GetType().GetInterfaces().SelectMany(i => i.GetMethods()).FirstOrDefault(m => m.Name == "RaiseClicked");
        bridge?.Invoke(item, null);
        Check(bridge == null || window.IsVisible, "The tray menu's Open Downbender shows the window");
        window.Show();

        // The clipboard: offered once, Ignore keeps nothing, Download reviews it like a browser link.
        var address = Control<TextBox>(window, "Address");
        address.Text = "https://example.org/typed";
        await window.Clipboard!.SetTextAsync("https://vimeo.com/42");
        var offer = surfaces.OfferClipboardAsync();
        await Settle();
        Check(DialogTitle(window) == "Video link detected", "Offer a copied video link when the window comes forward");
        Click(ButtonIn(window.OwnedWindows[0], "Ignore"));
        await offer;
        await Settle();
        await surfaces.OfferClipboardAsync();
        Check(window.OwnedWindows.Count == 0 && address.Text == "https://example.org/typed", "Ignore it and never ask again for it");
        await window.Clipboard.SetTextAsync("https://youtu.be/next");
        preferences.WatchClipboard = false;
        await surfaces.OfferClipboardAsync();
        Check(window.OwnedWindows.Count == 0, "Stay quiet when clipboard watching is off");
        preferences.WatchClipboard = true;
        offer = surfaces.OfferClipboardAsync();
        await Settle();
        Click(ButtonIn(window.OwnedWindows[0], "Download"));
        await offer;
        await Settle();
        Check(address.Text!.EndsWith("https://youtu.be/next") && address.Text.StartsWith("https://example.org/typed"),
            "Download hands the link to the window's review, below what the user typed");

        Check(surfaces.Handle(DeepLink.Add(Links.Parse("https://example.org/from-app"))) && address.Text!.EndsWith("https://example.org/from-app"),
            "Take downbender://add links like links from the browser");
        window.Hide();
        Check(surfaces.Handle(DeepLink.Reveal(Guid.NewGuid())) && window.IsVisible, "Show the window for a download that is gone");
        Check(RunningCopy.Received == null, "Leave the running-copy handler to the real app");
        surfaces.Dispose();
        Close(window);
    }

    private sealed class FakeExtensionHost : IExtensionHost
    {
        public string ExtensionFolder => Path.Combine(Root, "ChromeExtension");
        public bool HasExtension { get; set; } = true;
        public List<ExtensionBrowser> Installed = [ExtensionBrowser.Chrome, ExtensionBrowser.Edge];
        public readonly HashSet<ExtensionBrowser> On = [];
        public readonly List<string> Calls = [];
        public Exception? Failure;
        /// <summary>How many times the dialog read the browsers (each check).</summary>
        public int Checks;
        public IReadOnlyList<ExtensionBrowser> Browsers()
        {
            Interlocked.Increment(ref Checks);
            return Installed;
        }
        public bool IsConnected(ExtensionBrowser browser) => On.Contains(browser);
        /// <summary>Which browser each one falls back to; empty unless a test sets it.</summary>
        public readonly Dictionary<ExtensionBrowser, ExtensionBrowser> Fallback = [];
        public ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser) =>
            !On.Contains(browser) && Fallback.TryGetValue(browser, out var via) && On.Contains(via) ? via : null;
        public void Connect(ExtensionBrowser browser)
        {
            if (Failure != null) throw Failure;
            On.Add(browser);
            Calls.Add("connect " + browser);
        }
        public void Disconnect(ExtensionBrowser browser)
        {
            On.Remove(browser);
            Calls.Add("disconnect " + browser);
        }
        public void OpenExtensionsPage(ExtensionBrowser browser) => Calls.Add("page " + browser);
        public void ShowFolder() => Calls.Add("folder");
    }

    private static List<string> Texts(Window dialog) =>
        dialog.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();

    private static async Task TestExtensionDialog()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        var host = new FakeExtensionHost { HasExtension = false };
        int listening = 0, stopped = 0;
        var shown = BrowserExtensionDialog.ShowAsync(window, () => listening++, () => stopped++, host);
        Check(await Until(() => window.OwnedWindows.Count == 1 && Texts(window.OwnedWindows[0]).Contains("Extension unavailable")),
            "Say the extension is unavailable when its folder is missing");
        var dialog = window.OwnedWindows[0];
        Check(DialogTitle(window) == "Browser extension" && Texts(dialog).Any(t => t.Contains("ChromeExtension folder is missing")),
            "Explain what is missing");
        host.HasExtension = true;
        Click(ButtonIn(dialog, "Try again"));
        Check(await Until(() => Texts(dialog).Contains("Browser")), "Try again checks once more");
        var picker = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        Check(picker.ItemCount == 2 && (string?)picker.SelectedItem == "Google Chrome" && ButtonIn(dialog, "Install extension") != null,
            "Pick among the installed browsers");
        Click(ButtonIn(dialog, "Install extension"));
        await Settle();
        Check(host.Calls.SequenceEqual(["connect Chrome", "folder", "page Chrome"]) && listening == 1
            && Texts(dialog).Any(t => t.Contains("Load unpacked")) && ButtonIn(dialog, "Disconnect") != null,
            "Install connects the browser, shows the folder and opens its extensions page");
        picker.SelectedIndex = 1;
        await Settle();
        Check(ButtonIn(dialog, "Install extension") != null, "Each browser has its own connection");
        host.Failure = new IOException("Registry is locked.");
        Click(ButtonIn(dialog, "Install extension"));
        await Settle();
        Check(Texts(dialog).Contains("Extension unavailable") && Texts(dialog).Contains("Registry is locked."), "Report a failed install");
        host.Failure = null;
        Click(ButtonIn(dialog, "Try again"));
        await Settle();
        Check(host.On.SetEquals([ExtensionBrowser.Chrome, ExtensionBrowser.Edge]) && listening == 2, "Try again retries the install");
        Click(ButtonIn(dialog, "Disconnect"));
        await Settle();
        Check(host.On.SetEquals([ExtensionBrowser.Chrome]) && stopped == 0, "Keep listening while another browser is connected");
        picker = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
        picker.SelectedIndex = 0;
        await Settle();
        Click(ButtonIn(dialog, "Disconnect"));
        await Settle();
        Check(host.On.Count == 0 && stopped == 1 && ButtonIn(dialog, "Install extension") != null, "Stop listening after the last browser");
        Click(ButtonIn(dialog, "Close"));
        await Settle();
        await shown;

        host.Installed = [];
        shown = BrowserExtensionDialog.ShowAsync(window, null, null, host);
        Check(await Until(() => window.OwnedWindows.Count == 1
                && Texts(window.OwnedWindows[0]).Contains("Install Google Chrome, Brave, Microsoft Edge, or Chromium first")),
            "Ask for a supported browser when none is installed");
        window.OwnedWindows[0].Close();
        await Settle();
        await shown;
        Close(window);
    }
}
