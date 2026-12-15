using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

// Window, dialog and browser-bridge behaviour that can be checked without Windows.
internal static partial class Tests
{
    private static Download Stored(string title, TransferState state) => new()
    {
        Title = title, Folder = Root, Url = Links.Parse("https://example.org/" + Uri.EscapeDataString(title)),
        Format = new(Output.File), State = state
    };

    private static readonly List<Window> Opened = [];

    private static MainWindow Open(Session session, string? path = null)
    {
        var window = new MainWindow(session, path);
        Opened.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static T Control<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    // A button by its text, or by the tooltip of an icon button (the queue rows' Pause, Resume, Retry…).
    private static Button ButtonIn(Visual root, string text) =>
        root.GetVisualDescendants().OfType<Button>().First(b => (b.Content as string == text || ToolTip.GetTip(b) as string == text)
            && b.IsEffectivelyVisible);

    /// <summary>The row button of <paramref name="job"/> whose tooltip is <paramref name="tip"/> (Pause, Resume, Remove from list…).</summary>
    private static Button RowButton(Visual root, Download job, string tip) =>
        root.GetVisualDescendants().OfType<Button>().First(b => ToolTip.GetTip(b) as string == tip && b.DataContext == job);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task Settle()
    {
        for (int i = 0; i < 3; i++)
        {
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string? DialogTitle(Window window) =>
        window.OwnedWindows.Count == 1 ? AutomationProperties.GetName(window.OwnedWindows[0]) : null;

    private static void Close(Window window)
    {
        foreach (var dialog in window.OwnedWindows.ToList()) dialog.Close();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task TestInterface()
    {
        try
        {
            await TestEnter();
            await TestDialogKeys();
            await TestBrowserInbox();
            await TestBusyCheck();
            TestFocus();
            TestProcessingRow();
            TestScreenFit();
            await TestClosing();
            TestDamagedQueue();
        }
        finally
        {
            // A failed check must not leave dialogs open: the headless session would never finish.
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    private static async Task TestEnter()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        var address = Control<TextBox>(window, "Address");
        address.Text = "file:///private";
        address.CaretIndex = address.Text.Length;
        address.Focus();
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await Settle();
        Check(Control<TextBlock>(window, "Message").Text?.Contains("HTTPS") == true && address.Text?.Contains('\n') != true,
            "Enter in the link box submits instead of adding a line");
        address.Text = "https://example.org/a";
        address.CaretIndex = address.Text.Length;
        window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, "\r");
        await Settle();
        Check(address.Text?.Contains('\n') == true && window.OwnedWindows.Count == 0,
            "Shift+Enter starts a new line without submitting");
        Close(window);
    }

    private static async Task TestDialogKeys()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        var answer = Prompts.Ask(window, "Question", "Text", "Cancel", "Continue");
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Single();
        Check(dialog.FocusManager?.GetFocusedElement() is Button { Content: "Continue", IsDefault: true },
            "Dialogs focus the default button when they open");
        dialog.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Settle();
        Check(answer.IsCompleted && answer.Result == "Cancel", "Esc chooses the cancel action");

        answer = Prompts.Ask(window, "Question", "Text", "Cancel", "Continue");
        Dispatcher.UIThread.RunJobs();
        window.OwnedWindows.Single().KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await Settle();
        Check(answer.IsCompleted && answer.Result == "Continue", "Enter chooses the default action");

        var session = new Session { Accepted = true, Folder = Root };
        session.Jobs.Add(Stored("Paused", TransferState.Paused));
        Close(window);
        window = Open(session);
        Click(Control<Button>(window, "CancelAll"));
        Dispatcher.UIThread.RunJobs();
        window.OwnedWindows.Single().KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await Settle();
        Check(session.Jobs[0].IsPaused, "Enter keeps downloads in the destructive cancel dialog");
        Close(window);
    }

    private static async Task TestBrowserInbox()
    {
        var session = new Session { Accepted = true, Folder = Root };
        session.Jobs.Add(Stored("Paused", TransferState.Paused));
        var window = Open(session);
        Click(Control<Button>(window, "CancelAll"));
        Dispatcher.UIThread.RunJobs();
        Check(DialogTitle(window) == "Cancel unfinished downloads?", "Open a dialog before the browser link arrives");

        var answer = window.AcceptFromBrowser(new Uri("https://example.org/clip.mp4"));
        Dispatcher.UIThread.RunJobs();
        Check(answer == BridgeAnswer.Accepted && window.OwnedWindows.Count == 1,
            "A browser link waits instead of stacking a second dialog");
        Check(window.AcceptFromBrowser(new Uri("https://example.org/clip.mp4")) == BridgeAnswer.Accepted,
            "The same link sent twice is accepted once");
        for (int i = 0; i < 19; i++) window.AcceptFromBrowser(new Uri($"https://example.org/extra{i}.mp4"));
        Check(window.AcceptFromBrowser(new Uri("https://example.org/one-too-many.mp4")) == BridgeAnswer.Busy,
            "Limit how many browser links can wait");

        window.OwnedWindows.Single().KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Settle();
        Check(DialogTitle(window) == "Choose how to save this link" && window.RaiseDialogs,
            "Review the waiting link once the dialog closes, raised like a browser request");
        var address = Control<TextBox>(window, "Address");
        Check(address.Text?.Split('\n').Length == 20, "Keep every waiting link in order for the review");

        // Each waiting link gets its own review; closing one dialog skips only that link.
        int reviews = 0;
        while (window.OwnedWindows.Count == 1 && reviews < 25)
        {
            reviews++;
            window.OwnedWindows[0].Close();
            await Settle();
        }
        Check(reviews == 20 && window.OwnedWindows.Count == 0 && !window.RaiseDialogs && address.IsEnabled
            && string.IsNullOrEmpty(address.Text), "Review every waiting link, one dialog at a time");

        // With text in the box, a new browser link is added below it, never submitted with it.
        address.Text = "https://example.org/typed";
        window.AcceptFromBrowser(new Uri("https://example.org/late.mp4"));
        Dispatcher.UIThread.RunJobs();
        Check(window.OwnedWindows.Count == 0 && address.Text!.EndsWith("https://example.org/late.mp4")
            && address.Text.StartsWith("https://example.org/typed"), "Add a browser link below text the user is typing");
        Close(window);
    }

    // While a link is checked, here a direct file whose server never answers, the buttons that
    // open other dialogs wait: a dialog opened then would end up under the review.
    private static async Task TestBusyCheck()
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            var session = new Session { Accepted = true, Folder = Root };
            session.Jobs.Add(Stored("Paused", TransferState.Paused));
            var window = Open(session);
            Check(AutomationProperties.GetLiveSetting(Control<TextBlock>(window, "Message")) == AutomationLiveSetting.Polite
                && AutomationProperties.GetLiveSetting(Control<TextBlock>(window, "UpdateText")) == AutomationLiveSetting.Polite,
                "Screen readers announce notices and the update bar");
            var address = Control<TextBox>(window, "Address");
            address.Text = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/file.zip";
            Click(Control<Button>(window, "Execute"));
            await Settle();
            Check(DialogTitle(window) == "Unencrypted link", "Ask before checking an HTTP link");
            Click(ButtonIn(window.OwnedWindows.Single(), "Continue"));
            await Settle();
            // Settings holds what the window's Browser extension and Updates buttons did; the gear waits too.
            var buttons = new[] { "FolderButton", "SettingsButton", "CancelAll", "RestartButton" }
                .Select(name => Control<Button>(window, name)).ToList();
            Check(window.OwnedWindows.Count == 0 && NoticeText(window) == "Checking 127.0.0.1…"
                && buttons.All(b => !b.IsEffectivelyEnabled), "Disable the buttons that open dialogs while a link is checked");
            foreach (var button in buttons.Take(3)) Click(button);
            window.KeyPress(Key.OemComma, RawInputModifiers.Control, PhysicalKey.Comma, ",");
            await Settle();
            Check(window.OwnedWindows.Count == 0, "Open no other dialog while a link is checked");

            Click(Control<Button>(window, "Dismiss"));
            Check(await Until(() => buttons.All(b => b.IsEffectivelyEnabled)) && window.OwnedWindows.Count == 0,
                "Enable those buttons again once the check stops");
            Click(Control<Button>(window, "CancelAll"));
            Dispatcher.UIThread.RunJobs();
            Check(DialogTitle(window) == "Cancel unfinished downloads?", "Open dialogs again after the check");
            Close(window);
        }
        finally { server.Stop(); }
    }

    private static TransferQueue QueueOf(MainWindow window) =>
        (TransferQueue)typeof(MainWindow).GetField("queue", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

    private static void TestFocus()
    {
        var session = new Session { Accepted = true, Folder = Root };
        session.Jobs.Add(Stored("First", TransferState.Paused));
        session.Jobs.Add(Stored("Second", TransferState.Cancelled));
        session.Jobs.Add(Stored("Third", TransferState.Failed));
        var window = Open(session);
        var resume = ButtonIn(window, "Resume");
        resume.Focus(NavigationMethod.Tab);
        QueueOf(window).Add([Stored("Arrived", TransferState.Paused)]);
        Dispatcher.UIThread.RunJobs();
        Check(window.FocusManager?.GetFocusedElement() == resume && Control<ListBox>(window, "Rows").ItemCount == 4,
            "Keep the keyboard focus when a new download arrives");

        var remove = RowButton(window, session.Jobs[1], "Remove from list");
        Check(AutomationProperties.GetName(remove) == "Remove: Second" && AutomationProperties.GetName(resume) == "Resume: First",
            "Name row buttons after their download");
        var item = Control<ListBox>(window, "Rows").ContainerFromIndex(0)!;
        Check(AutomationProperties.GetName(item) == "First, Paused", "Name each row by title and state");
        remove.Focus(NavigationMethod.Tab);
        Click(remove);
        Dispatcher.UIThread.RunJobs();
        var focused = window.FocusManager?.GetFocusedElement() as Button;
        Check(session.Jobs.Count == 3 && focused?.DataContext == session.Jobs[1] && focused.IsEffectivelyVisible,
            "Move the focus to the next row after removing the focused one");
        Close(window);
    }

    private static void TestProcessingRow()
    {
        var session = new Session { Accepted = true, Folder = Root };
        var converting = Stored("Converting", TransferState.Active);
        converting.Progress = new(null, "Converting audio…", Processing: true);
        session.Jobs.Add(converting);
        var window = Open(session);
        var action = ButtonIn(window, "Finishing…");
        Check(!action.IsEnabled && !Control<Button>(window, "PauseAll").IsEnabled,
            "Disable pausing while FFmpeg writes the final file");
        Close(window);
    }

    private static void TestScreenFit()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        // 1366×768 at 125 % with a 40 px taskbar.
        var area = new PixelRect(0, 0, 1366, 728);
        window.FitTo(area, 1.25, place: true);
        double bottom = window.Position.Y + (window.Height + 40) * 1.25;
        Check(window.Height < 650 && window.Position.Y >= 0 && bottom <= area.Height + 1,
            "Fit the window and its notice bar inside a short working area");
        // 1280×720 at 150 %: less than the normal minimum height is available.
        window.FitTo(new PixelRect(0, 0, 1280, 680), 1.5, place: true);
        Check(window.Height <= 680 / 1.5 && window.MinHeight <= window.Height && window.Position.Y >= 0,
            "Lower the minimum height when the screen is shorter than it");
        Close(window);
    }

    private static async Task TestClosing()
    {
        string path = Path.Combine(Root, "closing.json");
        var idle = Open(new Session { Accepted = true, Folder = Root }, path);
        bool closed = false;
        idle.Closed += (_, _) => closed = true;
        idle.Close();
        Check(closed, "Close at once when nothing is running");

        var session = new Session { Accepted = true, Folder = Root };
        session.Jobs.Add(Stored("Busy", TransferState.Active));
        var window = Open(session, path);
        Check(!window.KeepOpenWhileStopping(WindowCloseReason.ApplicationShutdown)
            && Session.Load(path).Jobs.Single().IsPaused, "Never veto a Windows shutdown; save the queue paused");
        Close(window);

        session = new Session { Accepted = true, Folder = Root };
        session.Jobs.Add(Stored("Busy", TransferState.Active));
        window = Open(session, path);
        closed = false;
        window.Closed += (_, _) => closed = true;
        Check(window.KeepOpenWhileStopping(WindowCloseReason.WindowClosing), "Wait for running downloads when the user closes");
        for (int i = 0; i < 50 && !closed; i++) await Settle();
        Check(closed && session.Jobs[0].IsPaused, "Close after the running downloads stopped");
    }

    private static void TestDamagedQueue()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Root, "damaged")).FullName;
        string path = Path.Combine(folder, "queue.json");
        File.WriteAllBytes(path, new byte[64]);
        var (session, notice) = App.OpenQueue(path);
        var copies = Directory.GetFiles(folder).Where(file => Path.GetFileName(file) != "queue.json").ToList();
        Check(session.Jobs.Count == 0 && notice?.Contains("damaged") == true && copies.Count == 1
            && notice.Contains(copies[0]) && File.ReadAllBytes(copies[0]).Length == 64,
            "Keep a copy of a damaged queue and say so instead of claiming Downbender is open");
        new Session { Accepted = true, Folder = Root }.Save(path);
        Check(App.OpenQueue(path).Notice == null, "Open a healthy queue without a notice");
    }

    private static async Task TestRunningCopy()
    {
        string pipe = "DownbenderShowTest" + Guid.NewGuid().ToString("N")[..10];
        int shown = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = RunningCopy.ListenAsync(() => Interlocked.Increment(ref shown), stop.Token, pipe);
        Check(await RunningCopy.TryShowAsync(pipe) && shown == 1, "Bring the open window forward when Downbender is opened again");
        Check(await RunningCopy.TryShowAsync(pipe) && shown == 2, "Answer every later launch too");
        stop.Cancel();
        try { await server; } catch (OperationCanceledException) { }
        var started = DateTime.UtcNow;
        Check(!await RunningCopy.TryShowAsync(pipe, 500) && DateTime.UtcNow - started < TimeSpan.FromSeconds(5),
            "Give up quickly when no window answers, so the new copy explains instead");
        Check(RunningCopy.PipeName.StartsWith("Downbender-show-") && RunningCopy.PipeName != BrowserBridge.PipeName,
            "Use a pipe of its own, named after this user's data folder");
    }

    private static async Task TestBridge()
    {
        string pipe = "DownbenderTest" + Guid.NewGuid().ToString("N")[..10];
        int requests = 0;
        async Task<JsonElement> Host(string url)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { command = "enqueue", url });
            using var input = new MemoryStream([.. BitConverter.GetBytes(json.Length), .. json]);
            using var output = new MemoryStream();
            await BrowserBridge.RunHostAsync(input, output, pipe);
            using var reply = JsonDocument.Parse(output.ToArray().AsMemory(4));
            return reply.RootElement.Clone();
        }

        // A previous pipe instance still held by a slow host must not end the bridge.
        var blocker = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var answers = new Queue<BridgeAnswer>([BridgeAnswer.Accepted, BridgeAnswer.Busy, BridgeAnswer.Closing]);
        Exception? trouble = null;
        int instances = 0;
        var server = BrowserBridge.ListenAsync(_ => answers.Dequeue(), stop.Token, e => trouble = e, pipe,
            () => Interlocked.Increment(ref instances));
        // Each host waits for a fresh pipe instance. On macOS and Linux a pipe is a socket that
        // accepts a connection before the previous instance is gone, and closing that instance then
        // drops the new connection, which made "closing" fail now and then; Windows waits instead.
        async Task<JsonElement> Next(string url)
        {
            int wanted = ++requests;
            for (int i = 0; i < 500 && Volatile.Read(ref instances) < wanted; i++) await Task.Delay(10);
            return await Host(url);
        }
        await Task.Delay(400);
        Check(!server.IsCompleted && Volatile.Read(ref instances) == 0, "Keep listening while the pipe name is still taken");
        blocker.Dispose();

        var accepted = await Next("https://example.org/video");
        Check(accepted.GetProperty("ok").GetBoolean() && !accepted.GetProperty("confirmed").GetBoolean()
            && accepted.GetProperty("review").GetBoolean(), "Tell the extension the link waits for review");
        var busy = await Next("https://example.org/video");
        Check(!busy.GetProperty("ok").GetBoolean() && busy.GetProperty("message").GetString()!.Contains("busy"),
            "Explain a busy window to the extension");
        var closing = await Next("https://example.org/video");
        Check(!closing.GetProperty("ok").GetBoolean() && closing.GetProperty("message").GetString()!.Contains("closing"),
            "Explain a closing window to the extension");
        Check(trouble == null, "Do not report a short pipe outage");
        stop.Cancel();
        try { await server; } catch (OperationCanceledException) { }

        string manifest = Path.Combine(Root, "host.json");
        string exe = Path.Combine(Root, "Downbender.exe");
        Check(BrowserBridge.Registration(manifest, exe) == BridgeRegistration.Off, "No manifest means no browser connection");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new { path = exe }));
        Check(BrowserBridge.Registration(manifest, exe) == BridgeRegistration.Current, "Recognise this copy's registration");
        Check(BrowserBridge.Registration(manifest, Path.Combine(Root, "new", "Downbender.exe")) == BridgeRegistration.Moved,
            "Detect a registration left by another copy");
        File.WriteAllText(manifest, "{");
        Check(BrowserBridge.Registration(manifest, exe) == BridgeRegistration.Moved, "Repair an unreadable registration");
    }
}
