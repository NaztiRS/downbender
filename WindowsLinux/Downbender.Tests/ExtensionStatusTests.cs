using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;

// The browser extension's three states: what the native host notes when Downbender Companion
// reaches it, how it tells which browser called, what the dialog says for each browser, and what
// an uninstall cleans up.
internal static partial class Tests
{
    private static async Task TestExtensionStatus()
    {
        TestSignalFile();
        TestSignalStates();
        TestSignalCaller();
        TestSignalUninstall();
        await TestSignalHost();
        await TestSignalDialog();
    }

    private sealed class SignalRegistry : IHostRegistry
    {
        public readonly Dictionary<string, string> Keys = new(StringComparer.OrdinalIgnoreCase);
        public string? Get(string key) => Keys.GetValueOrDefault(key);
        public void Set(string key, string value) => Keys[key] = value;
        public void Delete(string key) => Keys.Remove(key);
    }

    private static void TestSignalFile()
    {
        string folder = Path.Combine(Root, "signals"), exe = Path.Combine(Root, "Downbender.exe");
        var signals = new ExtensionSignals(Path.Combine(folder, ExtensionSignals.FileName));
        signals.Forget((_, _) => true);
        Check(signals.Read().Count == 0 && !Directory.Exists(folder), "Read nothing heard, and create nothing, before the extension speaks");
        var first = DateTimeOffset.UtcNow;
        signals.Heard(ExtensionBrowser.Chrome, exe, first);
        Check(signals.Get(ExtensionBrowser.Chrome) is { } chrome && chrome.Seen == first && chrome.Program == exe
            && signals.Get(ExtensionBrowser.Edge) == null, "Note when the extension reached which copy, per browser");
        File.WriteAllText(signals.Location, "{\"Chrome\": {\"seen\": \"2026-");
        Check(signals.Read().Count == 0, "Treat a damaged file as nothing heard");
        signals.Heard(ExtensionBrowser.Edge, exe, first);
        Check(signals.Read().Keys.SequenceEqual(["Edge"])
            && JsonDocument.Parse(File.ReadAllText(signals.Location)).RootElement.TryGetProperty("Edge", out _),
            "Replace a damaged file with the next note");
        File.WriteAllText(signals.Location, """
            {"Chrome": {"seen": "2026-12-01T10:00:00+00:00", "program": "C:\\D\\Downbender.exe"},
             "Edge": 5, "Brave": {"seen": "yesterday"}, "Unknown": []}
            """);
        Check(signals.Read() is { Count: 1 } kept && kept["Chrome"].Seen == new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero)
            && kept["Chrome"].Program == @"C:\D\Downbender.exe", "Keep the readable entries of a partly damaged file");
        // Hosts of several browsers can start together, at login for example: no note may be lost.
        ExtensionBrowser?[] callers = [ExtensionBrowser.Chrome, ExtensionBrowser.Brave, ExtensionBrowser.Edge, ExtensionBrowser.Chromium, null];
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i => signals.Heard(callers[i % callers.Length], exe, DateTimeOffset.UtcNow));
        Check(signals.Read().Keys.Order().SequenceEqual(["Brave", "Chrome", "Chromium", "Edge", "Unknown"])
            && signals.Read().Values.All(s => s.Program == exe), "Keep every browser's note when hosts write at the same time");
        Check(Directory.GetFiles(folder).Select(f => Path.GetFileName(f)).SequenceEqual([ExtensionSignals.FileName]),
            "Leave no temporary or lock file behind");
        signals.Forget((key, _) => key != "Edge");
        Check(signals.Read().Keys.SequenceEqual(["Edge"]), "Forget the chosen browsers only");
        signals.Forget((_, _) => true);
        Check(!File.Exists(signals.Location), "Remove the file with its last entry");
    }

    private static void TestSignalStates()
    {
        var registry = new SignalRegistry();
        string manifest = Path.Combine(Root, "status-bridge", "host.json");
        string exe = Path.Combine(Root, "status", "Downbender.exe"), moved = Path.Combine(Root, "status-moved", "Downbender.exe");
        var signals = ExtensionSignals.Beside(manifest);
        ExtensionStatus State(ExtensionBrowser browser) => BrowserBridge.Status(browser, registry, manifest);
        var later = DateTimeOffset.UtcNow.AddMinutes(1);

        Check(BrowserBridge.Supported.All(b => State(b.Id) == ExtensionStatus.NotSetUp), "Nothing is set up before Downbender registers itself");
        BrowserBridge.Connect(ExtensionBrowser.Chrome, registry, manifest, exe);
        Check(State(ExtensionBrowser.Chrome) == ExtensionStatus.Waiting && State(ExtensionBrowser.Edge) == ExtensionStatus.Waiting
            && State(ExtensionBrowser.Brave) == ExtensionStatus.Waiting,
            "A registration alone, also one reached through Chrome's key, waits for the extension instead of saying connected");
        signals.Heard(ExtensionBrowser.Chrome, exe, later);
        Check(State(ExtensionBrowser.Chrome) == ExtensionStatus.Connected && State(ExtensionBrowser.Edge) == ExtensionStatus.Waiting,
            "Connected only for the browser the extension spoke from");
        signals.Heard(ExtensionBrowser.Edge, exe, later);
        Check(State(ExtensionBrowser.Edge) == ExtensionStatus.Connected, "A browser on Chrome's connection is connected once its own extension speaks");
        BrowserBridge.Connect(ExtensionBrowser.Chrome, registry, manifest, exe);
        BrowserBridge.Register(true, registry, manifest, exe);
        Check(State(ExtensionBrowser.Chrome) == ExtensionStatus.Connected && State(ExtensionBrowser.Edge) == ExtensionStatus.Connected,
            "Registering the same copy again keeps what the extension said");
        // What the window does on startup when another copy registered the browsers.
        BrowserBridge.Register(true, registry, manifest, moved);
        Check(BrowserBridge.Registration(manifest, moved) == BridgeRegistration.Current
            && State(ExtensionBrowser.Chrome) == ExtensionStatus.Waiting && State(ExtensionBrowser.Edge) == ExtensionStatus.Waiting,
            "Taking over another copy's registration waits for the extension again");
        signals.Heard(ExtensionBrowser.Chrome, moved, later);
        Check(State(ExtensionBrowser.Chrome) == ExtensionStatus.Connected, "The extension reaching this copy connects it again");
        signals.Heard(null, moved, later);
        Check(State(ExtensionBrowser.Edge) == ExtensionStatus.Waiting && BrowserBridge.HeardUnidentified(ExtensionBrowser.Edge, manifest) == later,
            "A browser Downbender cannot identify connects none, but can be mentioned");

        BrowserBridge.Connect(ExtensionBrowser.Edge, registry, manifest, moved);
        signals.Heard(ExtensionBrowser.Edge, moved, later);
        Check(State(ExtensionBrowser.Edge) == ExtensionStatus.Connected, "Connect Edge on its own key");
        BrowserBridge.Disconnect(ExtensionBrowser.Edge, registry, manifest);
        Check(State(ExtensionBrowser.Edge) == ExtensionStatus.Waiting && signals.Get(ExtensionBrowser.Edge) == null
            && State(ExtensionBrowser.Chrome) == ExtensionStatus.Connected,
            "Disconnecting a browser forgets what its extension said, and only that");
        BrowserBridge.Disconnect(ExtensionBrowser.Chrome, registry, manifest);
        Check(BrowserBridge.Supported.All(b => State(b.Id) == ExtensionStatus.NotSetUp) && !File.Exists(signals.Location),
            "Disconnecting the last browser forgets everything the extension said");

        // A note left from an earlier setup (say, the registry was cleaned by another tool).
        signals.Heard(ExtensionBrowser.Brave, moved, later);
        BrowserBridge.Connect(ExtensionBrowser.Brave, registry, manifest, moved);
        Check(State(ExtensionBrowser.Brave) == ExtensionStatus.Waiting && State(ExtensionBrowser.Chromium) == ExtensionStatus.Waiting
            && State(ExtensionBrowser.Edge) == ExtensionStatus.Waiting, "A browser set up from scratch waits even if an earlier setup heard from it");
        signals.Heard(null, moved, DateTimeOffset.UtcNow.AddMinutes(-5));
        Check(BrowserBridge.HeardUnidentified(ExtensionBrowser.Brave, manifest) == null,
            "Do not mention an unidentified browser heard before this one was set up");
        signals.Heard(null, moved, later);
        Check(BrowserBridge.HeardUnidentified(ExtensionBrowser.Brave, manifest) == later, "Mention one heard since");
        BrowserBridge.Register(false, registry, manifest, moved);
        Check(registry.Keys.Count == 0 && !File.Exists(manifest) && !File.Exists(signals.Location),
            "Disconnecting every browser forgets every note");
    }

    private sealed class SignalProcesses : IProcessLookup
    {
        public int Current => 100;
        public readonly Dictionary<long, int> Windows = [];
        public readonly Dictionary<int, int> Parents = [];
        public readonly Dictionary<int, ProcessImage> Images = [];
        public bool Broken;
        public int? OwnerOf(long window) => Broken ? throw new InvalidOperationException() : Windows.TryGetValue(window, out int owner) ? owner : null;
        public int? ParentOf(int process) => Broken ? throw new InvalidOperationException() : Parents.TryGetValue(process, out int parent) ? parent : null;
        public ProcessImage? Image(int process) => Images.GetValueOrDefault(process);
    }

    private static void TestSignalCaller()
    {
        string[] Args(string window) => [@"C:\Downbender\Downbender.exe", BrowserBridge.Origin, "--parent-window=" + window];
        var chrome = new ProcessImage("chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Google Chrome");
        var edge = new ProcessImage("msedge.exe", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", "Microsoft Edge");
        var cmd = new ProcessImage("cmd.exe", @"C:\Windows\System32\cmd.exe", "Microsoft® Windows® Operating System");

        var direct = new SignalProcesses { Parents = { [100] = 10 }, Images = { [10] = edge } };
        Check(BrowserCaller.Identify(Args("0"), direct) == ExtensionBrowser.Edge, "Identify the browser that started the host directly");
        var shell = new SignalProcesses { Parents = { [100] = 50, [50] = 10 }, Images = { [50] = cmd, [10] = chrome } };
        Check(BrowserCaller.Identify(Args("0"), shell) == ExtensionBrowser.Chrome, "Look past cmd.exe, which Chrome may start the host through");
        var window = new SignalProcesses { Windows = { [1234] = 20 }, Images = { [20] = new("brave.exe", null, "Brave Browser") } };
        Check(BrowserCaller.Identify(Args("1234"), window) == ExtensionBrowser.Brave, "Identify the browser by the owner of its --parent-window");
        window.Windows[1234] = 30;
        window.Images[30] = new("explorer.exe");
        window.Parents[100] = 10;
        window.Images[10] = edge;
        Check(BrowserCaller.Identify(Args("1234"), window) == ExtensionBrowser.Edge, "Fall back to the parent when the window tells nothing");
        Check(BrowserCaller.Classify(new("chrome.exe", @"D:\Apps\ungoogled-chromium\chrome.exe", "Chromium")) == ExtensionBrowser.Chromium
            && BrowserCaller.Classify(new("CHROME.EXE", @"C:\Users\Ana\AppData\Local\Chromium\Application\chrome.exe")) == ExtensionBrowser.Chromium
            && BrowserCaller.Classify(new("chrome.exe", @"C:\Users\Ana\AppData\Local\Google\Chrome\Application\chrome.exe")) == ExtensionBrowser.Chrome
            && BrowserCaller.Classify(new("chrome.exe", @"D:\Portable\GoogleChromePortable\App\Chrome-bin\chrome.exe", "Google Chrome"))
               == ExtensionBrowser.Chrome,
            "Tell Google Chrome from Chromium, which both run chrome.exe");
        Check(BrowserCaller.Classify(new("vivaldi.exe", null, "Vivaldi")) == null
            && BrowserCaller.Classify(new("chrome.exe", @"D:\Supermium\chrome.exe", "Supermium")) == null
            && BrowserCaller.Classify(new("chrome.exe")) == null && BrowserCaller.Identify(Args("0"), new SignalProcesses()) == null
            && BrowserCaller.Identify(Args("77"), new SignalProcesses { Broken = true }) == null,
            "Call a browser it cannot tell, or a failed lookup, unidentified instead of guessing");
        Check(BrowserCaller.ParentWindow(Args("4242")) == 4242 && BrowserCaller.ParentWindow(Args("0")) == null
            && BrowserCaller.ParentWindow(Args("-5")) == null, "Read Chrome's --parent-window handle");
        Check(BrowserBridge.HostCallOf([@"C:\D\Downbender.exe", BrowserBridge.Origin, "--parent-window=0"]) is { } call
            && Path.GetFileName(call.Signals.Location) == ExtensionSignals.FileName
            && BrowserBridge.HostCallOf(Environment.GetCommandLineArgs()) == null
            && BrowserBridge.HostCallOf([@"C:\D\Downbender.exe", "--smoke-test"]) == null,
            "Take notes only in a host a browser started, never in the app or these tests");
    }

    private static void TestSignalUninstall()
    {
        string install = Path.Combine(Root, "uninstall", "NaztiRS.Downbender"), current = Path.Combine(install, "current");
        Directory.CreateDirectory(current);
        Check(BrowserBridge.InstallFolder(current + Path.DirectorySeparatorChar, File.Exists) == current,
            "Without Velopack's Update.exe the program's own folder is the one going");
        File.WriteAllText(Path.Combine(install, "Update.exe"), "");
        Check(BrowserBridge.InstallFolder(current + Path.DirectorySeparatorChar, File.Exists) == install, "Uninstall the whole folder Velopack installed");

        string exe = Path.Combine(current, "Downbender.exe"), older = Path.Combine(install, "app-1.8.0", "Downbender.exe");
        string other = Path.Combine(Root, "uninstall", "Portable", "Downbender.exe"), deleted = Path.Combine(Root, "uninstall", "Deleted", "Downbender.exe");
        foreach (string program in new[] { exe, older, other })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(program)!);
            File.WriteAllText(program, "");
        }
        var registry = new SignalRegistry();
        string manifest = Path.Combine(Root, "uninstall", "Data", "host.json");
        var signals = ExtensionSignals.Beside(manifest);
        bool Removes(string registered)
        {
            BrowserBridge.Connect(ExtensionBrowser.Chrome, registry, manifest, registered);
            BrowserBridge.Connect(ExtensionBrowser.Brave, registry, manifest, registered);
            signals.Heard(ExtensionBrowser.Chrome, registered, DateTimeOffset.UtcNow);
            signals.Heard(ExtensionBrowser.Edge, exe, DateTimeOffset.UtcNow);
            return BrowserBridge.Uninstall(install, registry, manifest, exe, File.Exists);
        }
        bool Gone() => registry.Keys.Count == 0 && !File.Exists(manifest) && !File.Exists(signals.Location);
        Check(Removes(exe) && Gone(), "Uninstalling removes this copy's registration and every note");
        Check(Removes(older) && Gone(), "Also a registration another program in the same folder left");
        Check(Removes(deleted) && Gone(), "Also one whose program no longer exists");
        Check(!Removes(other) && registry.Keys.Count == 3 && BrowserBridge.Registration(manifest, other) == BridgeRegistration.Current
            && signals.Get(ExtensionBrowser.Chrome)?.Program == other && signals.Get(ExtensionBrowser.Edge) == null,
            "Leave another existing copy's registration and notes, forgetting only what this copy heard");
        BrowserBridge.Register(false, registry, manifest, other);
        registry.Set(BrowserBridge.Key(@"Google\Chrome"), manifest);
        Check(BrowserBridge.Uninstall(install, registry, manifest, exe, File.Exists) && registry.Keys.Count == 0,
            "Remove keys left pointing at a manifest that is gone");
    }

    private static async Task TestSignalHost()
    {
        // Nobody listens on this pipe: the window is closed.
        string pipe = "DownbenderSignals" + Guid.NewGuid().ToString("N")[..10];
        string exe = Path.Combine(Root, "host-notes", "Downbender.exe");
        var signals = new ExtensionSignals(Path.Combine(Root, "host-notes", ExtensionSignals.FileName));
        async Task<JsonElement> Send(object message, Func<ExtensionBrowser?> browser)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(message);
            using var input = new MemoryStream([.. BitConverter.GetBytes(json.Length), .. json]);
            using var output = new MemoryStream();
            await BrowserBridge.RunHostAsync(input, output, pipe, new HostCall(browser, exe, signals));
            using var reply = JsonDocument.Parse(output.ToArray().AsMemory(4));
            return reply.RootElement.Clone();
        }

        var installed = await Send(new { command = "extension-installed" }, () => ExtensionBrowser.Edge);
        Check(installed.GetProperty("ok").GetBoolean() && signals.Get(ExtensionBrowser.Edge)?.Program == exe,
            "Note the extension's install signal for the browser that sent it");
        var closed = await Send(new { command = "enqueue", url = "https://example.org/video" }, () => ExtensionBrowser.Brave);
        Check(!closed.GetProperty("ok").GetBoolean() && signals.Get(ExtensionBrowser.Brave) != null, "Note a link too, even while the window is closed");
        await Send(new { command = "enqueue", url = "file:///C:/secret.txt" }, () => ExtensionBrowser.Chromium);
        await Send(new { command = "something-else" }, () => ExtensionBrowser.Chromium);
        Check(signals.Get(ExtensionBrowser.Chromium) == null, "Note nothing for an invalid message");
        var failing = await Send(new { command = "extension-installed" }, () => throw new InvalidOperationException("No snapshot"));
        Check(failing.GetProperty("ok").GetBoolean() && signals.Get(null) != null,
            "Still answer when the browser cannot be identified, and note it as unidentified");

        // A lookup that hangs must not hold the answer back.
        using var gate = new ManualResetEventSlim();
        var clock = Stopwatch.StartNew();
        var answered = await Send(new { command = "extension-installed" }, () =>
        {
            gate.Wait(TimeSpan.FromSeconds(20));
            return ExtensionBrowser.Chromium;
        });
        Check(answered.GetProperty("ok").GetBoolean() && clock.Elapsed < TimeSpan.FromSeconds(3) && signals.Get(ExtensionBrowser.Chromium) == null,
            "Answer the browser without waiting for the note");
        gate.Set();
        for (int i = 0; i < 500 && signals.Get(ExtensionBrowser.Chromium) == null; i++) await Task.Delay(10);
        Check(signals.Get(ExtensionBrowser.Chromium) != null, "Write the note once the browser is known");
    }

    private sealed class SignalHost : IExtensionHost
    {
        public string ExtensionFolder => Path.Combine(Root, "ChromeExtension");
        public bool HasExtension => true;
        public readonly HashSet<ExtensionBrowser> Registered = [], Heard = [];
        public readonly Dictionary<ExtensionBrowser, ExtensionBrowser> Via = [];
        public DateTimeOffset? Unidentified;
        public IReadOnlyList<ExtensionBrowser> Browsers() => [ExtensionBrowser.Chrome, ExtensionBrowser.Edge];
        public bool IsConnected(ExtensionBrowser browser) => Registered.Contains(browser);
        public ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser) =>
            !Registered.Contains(browser) && Via.TryGetValue(browser, out var via) && Registered.Contains(via) ? via : null;
        public ExtensionStatus Status(ExtensionBrowser browser) =>
            !IsConnected(browser) && ConnectedThrough(browser) == null ? ExtensionStatus.NotSetUp
            : Heard.Contains(browser) ? ExtensionStatus.Connected : ExtensionStatus.Waiting;
        public DateTimeOffset? HeardUnidentified(ExtensionBrowser browser) => Unidentified;
        public void Connect(ExtensionBrowser browser)
        {
            Registered.Add(browser);
            Heard.Remove(browser);
        }
        public void Disconnect(ExtensionBrowser browser)
        {
            Registered.Remove(browser);
            Heard.Remove(browser);
        }
        public void OpenExtensionsPage(ExtensionBrowser browser) { }
        public void ShowFolder() { }
    }

    private static async Task TestSignalDialog()
    {
        var owner = new Window { Width = 900, Height = 700 };
        owner.Show();
        var host = new SignalHost();
        List<string> Lines(Window dialog) =>
            dialog.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToList();
        Button? Action(Window dialog, string text) =>
            dialog.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && b.Content as string == text);
        async Task<bool> Shows(Func<bool> condition)
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(15); !condition(); await Task.Delay(10))
            {
                if (DateTime.UtcNow > deadline) return false;
                Dispatcher.UIThread.RunJobs();
            }
            return true;
        }
        async Task<Window> OpenDialog()
        {
            // The Windows steps (AppData, the Folder box); LinuxTests checks the Linux ones.
            _ = BrowserExtensionDialog.ShowAsync(owner, null, null, host, linux: false);
            Check(await Shows(() => owner.OwnedWindows.Count == 1), "Open the browser extension dialog");
            return owner.OwnedWindows[0];
        }
        async Task CloseDialog(Window dialog)
        {
            dialog.Close();
            await Shows(() => owner.OwnedWindows.Count == 0);
        }
        // Coming back from the browser checks again.
        void Back(Window dialog)
        {
            owner.Activate();
            dialog.Activate();
        }
        const string NotSetUp = BrowserExtensionDialog.NotSetUpText, Waiting = BrowserExtensionDialog.WaitingText;
        const string Connected = BrowserExtensionDialog.ConnectedText;

        var dialog = await OpenDialog();
        Check(await Shows(() => Lines(dialog).Contains(NotSetUp) && Action(dialog, "Install extension") != null),
            "Say a browser without a registration is not set up");
        Action(dialog, "Install extension")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(await Shows(() => Lines(dialog) is var lines && lines.Contains(Waiting) && !lines.Contains(Connected)
                && lines.Any(t => t.Contains("Developer mode") && t.Contains("Load unpacked") && t.Contains("Its path is copied") && t.Contains("Folder box"))),
            "Right after Install, wait for the extension instead of saying connected");
        host.Heard.Add(ExtensionBrowser.Chrome);
        Back(dialog);
        Check(await Shows(() => Lines(dialog) is var lines && lines.Contains(Connected) && !lines.Contains(Waiting)) && Action(dialog, "Disconnect") != null,
            "Say connected once the extension reaches Downbender from that browser");
        await CloseDialog(dialog);

        // The reported bug: registered, the extension never loaded, the dialog closed and opened again.
        host.Heard.Clear();
        host.Via[ExtensionBrowser.Edge] = ExtensionBrowser.Chrome;
        host.Unidentified = DateTimeOffset.UtcNow;
        dialog = await OpenDialog();
        Check(await Shows(() => Lines(dialog) is var lines && lines.Contains(Waiting) && !lines.Contains(Connected)
                && lines.Any(t => t.Contains("Load unpacked") && t.Contains("Show folder copies its path"))
                && lines.Any(t => t.Contains("could not identify"))) && Action(dialog, "Disconnect") != null,
            "Opening the dialog again still waits for an extension that never spoke");
        dialog.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 1;
        Check(await Shows(() => Lines(dialog) is var lines && lines.Contains(Waiting)
                && lines.Any(t => t.StartsWith("Microsoft Edge uses the connection of Google Chrome."))) && Action(dialog, "Disconnect") == null,
            "A browser on another one's connection waits for its own extension too");
        host.Heard.Add(ExtensionBrowser.Edge);
        Back(dialog);
        Check(await Shows(() => Lines(dialog) is var lines && lines.Contains(Connected)
                && lines.Any(t => t.StartsWith("Microsoft Edge uses the connection of Google Chrome, so"))),
            "Say connected through Chrome's connection once Edge's extension speaks");
        dialog.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 0;
        await Shows(() => Action(dialog, "Disconnect") != null);
        Action(dialog, "Disconnect")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(await Shows(() => Lines(dialog).Contains(NotSetUp) && Action(dialog, "Install extension") != null),
            "Disconnecting goes back to not set up");
        await CloseDialog(dialog);
        owner.Close();
        Dispatcher.UIThread.RunJobs();
    }
}
