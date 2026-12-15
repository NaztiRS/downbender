using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender.Core;

namespace Downbender;

public partial class MainWindow : Window
{
    private const int InboxLimit = 20;
    private readonly Session session;
    private readonly string? sessionPath;
    private readonly string? startupNotice;
    private readonly DirectClient direct = new();
    private readonly MediaClient media;
    private readonly TransferQueue queue;
    // Null in the designer, the startup check and tests that do not exercise updates.
    private readonly AppUpdater? appUpdates;
    private readonly EngineUpdater? engineUpdates;
    // Ends the update checks when the window closes.
    private readonly CancellationTokenSource updates = new();
    // Ends the listener that brings this window forward when Downbender is opened again.
    private readonly CancellationTokenSource showRequests = new();
    // Bound once so row containers, and the keyboard focus inside them, survive queue changes.
    private readonly ObservableCollection<Download> rows = [];
    // Links from the browser that arrived while the window was busy with a review or a dialog.
    private readonly List<Uri> inbox = [];
    private CancellationTokenSource? analysis;
    private Task? intake;
    private CancellationTokenSource? browser;
    private int modals;
    private bool closing;
    private bool stopped;
    // Windows is signing out or shutting down: don't start Velopack's updater now.
    private bool sessionEnding;
    // Closing to apply a downloaded update and start again.
    private bool restarting;
    private bool updateLater;
    private bool checkingApp;
    private bool updatingEngine;

    /// <summary>Folder of the bundled yt-dlp, FFmpeg, FFprobe and Deno (see scripts/bundle-windows.py).</summary>
    internal static string Tools => Path.Combine(AppContext.BaseDirectory, "tools");

    // True while the current review started from the browser, so its dialogs come to the front.
    internal bool RaiseDialogs { get; private set; }

    /// <summary>
    /// The installed or portable app's own window, set only by App. It connects the browser
    /// extension, answers a second launch and checks for updates. Tests open windows with a
    /// saved queue too, and must not take over the real browser connection of the machine.
    /// </summary>
    internal bool Live { get; init; }

    // Isolated window for the designer and packaged startup check.
    public MainWindow() : this(new Session { Accepted = true }, null) { }

    public MainWindow(Session session, string? sessionPath, string? notice = null,
        AppUpdater? appUpdates = null, EngineUpdater? engineUpdates = null)
    {
        this.session = session;
        this.sessionPath = sessionPath;
        startupNotice = notice;
        this.appUpdates = appUpdates;
        this.engineUpdates = engineUpdates;
        // An updated yt-dlp is picked up by the next process; running downloads keep theirs.
        media = new(Tools, engineUpdates is { } engine ? () => engine.ExecutablePath : null);
        queue = new(session, new TransferEngine(direct, media));
        InitializeComponent();
        // The TextBox inserts a new line for Enter before bubbling handlers run, so listen while tunnelling.
        Address.AddHandler(KeyDownEvent, AddressKeyDown, RoutingStrategies.Tunnel);
        Rows.ItemsSource = rows;
        BrowserButton.IsVisible = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "ChromeExtension"));
        Limit.ItemsSource = new[] { 1, 2, 3, 4 };
        Limit.SelectedItem = session.Parallelism;
        queue.Changed += Refresh;
        Refresh();
        if (Screens.Primary is { } screen) FitTo(screen.WorkingArea, screen.Scaling, place: false);
        if (appUpdates != null) appUpdates.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshUpdates);
        RefreshUpdates();
        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (analysis == null && e.DataTransfer.TryGetText() is string text)
            {
                Address.Text = text;
                Submit();
            }
        });
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
            FitTo(screen.WorkingArea, screen.Scaling, place: true);
        // Before the first-run terms, so opening Downbender again raises them too.
        if (Live && OperatingSystem.IsWindows()) ListenForShowRequests();
        if (!session.Accepted)
        {
            var answer = await Ask("Before you start",
                "Only download content you have the right to save. You are responsible for what you download and how you use it. Files may be harmful. Downbender is provided as-is, without warranty.",
                "Quit", "I understand");
            if (answer != "I understand") { Close(); return; }
            session.Accepted = true;
            try
            {
                using var downloads = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
                if (downloads?.TryGetLocalPath() is string folder) session.Folder = folder;
            }
            catch (Exception error) { ShowNotice("Could not locate Downloads. " + error.Message); }
            Refresh();
        }
        var notices = new List<string>();
        // Opening Downbender.exe from inside the ZIP in Explorer extracts that file alone.
        if (OperatingSystem.IsWindows() && Live && MissingTools(Tools))
            notices.Add("Downbender's tools are missing, so media downloads won't work. If you opened it from the ZIP, "
                + "right-click the ZIP, choose Extract All, and open Downbender.exe from the extracted folder.");
        if (startupNotice != null) notices.Add(startupNotice);
        else if (AppUpdater.RestartedVersion is string version) notices.Add($"Downbender was updated to {version}.");
        if (notices.Count > 0) ShowNotice(string.Join(" ", notices));
        if (Live)
        {
            if (OperatingSystem.IsWindows()) ConnectBrowserOnStart();
            StartUpdateChecks();
        }
        Address.Focus();
    }

    // Keeps the whole window, including the title bar and the notice bar at the bottom, inside the
    // screen's working area. High scaling on small laptops leaves less than the default height.
    internal void FitTo(PixelRect area, double scaling, bool place)
    {
        if (area.Width <= 0 || area.Height <= 0 || scaling <= 0) return;
        var chrome = FrameSize is Size frame && frame.Height > ClientSize.Height ? frame - ClientSize : new Size(16, 40);
        double width = area.Width / scaling - chrome.Width, height = area.Height / scaling - chrome.Height;
        bool resized = false;
        if (Height > height)
        {
            MinHeight = Math.Min(MinHeight, height);
            Height = height;
            resized = true;
        }
        if (Width > width)
        {
            MinWidth = Math.Min(MinWidth, width);
            Width = width;
            resized = true;
        }
        if (!place) return;
        var size = new PixelSize((int)Math.Ceiling((Width + chrome.Width) * scaling), (int)Math.Ceiling((Height + chrome.Height) * scaling));
        int x = Position.X, y = Position.Y;
        if (resized)
        {
            x = area.X + Math.Max(0, (area.Width - size.Width) / 2);
            y = area.Y + Math.Max(0, (area.Height - size.Height) / 2);
        }
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - size.Width));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - size.Height));
        if (x != Position.X || y != Position.Y) Position = new PixelPoint(x, y);
    }

    private bool Working =>
        analysis != null || intake is { IsCompleted: false } || session.Jobs.Any(j => j.IsActive || j.Stopping);

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (KeepOpenWhileStopping(e.CloseReason)) e.Cancel = true;
    }

    // Returns true when the window must stay open until running work has stopped.
    internal bool KeepOpenWhileStopping(WindowCloseReason reason)
    {
        if (stopped) return false;
        // Windows asks every app before signing out or shutting down. Vetoing here shows the
        // "this app is preventing shutdown" screen, so stop and save synchronously instead.
        // Avalonia 11 reports WM_QUERYENDSESSION as ApplicationShutdown (it never passes
        // OSShutdown on Windows), and Downbender never shuts its lifetime down itself, so both
        // reasons mean the session is ending.
        bool ending = reason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown;
        sessionEnding |= ending;
        if (ending || !Working)
        {
            StopNow();
            return false;
        }
        if (!closing)
        {
            closing = true;
            Header.IsEnabled = Body.IsEnabled = false;
            _ = CloseWhenStoppedAsync();
        }
        // Closing again while a conversion finishes means "quit now"; that job redoes it next time.
        else QuitNow();
        return true;
    }

    private void QuitNow()
    {
        if (queue.Finishing.Count > 0) _ = queue.ShutdownAsync(interrupt: true);
    }

    private void StopNow()
    {
        closing = stopped = true;
        updates.Cancel();
        browser?.Cancel();
        analysis?.Cancel();
        // Cancelling a worker kills its yt-dlp process tree at once, conversions included; Open
        // restores unfinished jobs paused and an interrupted conversion is redone on resume.
        _ = queue.ShutdownAsync(interrupt: true);
        Save();
        direct.Dispose();
    }

    private async Task CloseWhenStoppedAsync()
    {
        updates.Cancel();
        RefreshUpdates();
        browser?.Cancel();
        analysis?.Cancel();
        var stopping = queue.ShutdownAsync();
        if (queue.Finishing.Count is int finishing and > 0)
        {
            ShowNotice(finishing == 1
                ? "Finishing a conversion before closing. Quit now to redo it next time."
                : $"Finishing {finishing} conversions before closing. Quit now to redo them next time.");
            Dismiss.Content = "Quit now";
        }
        await Task.WhenAll(stopping, intake ?? Task.CompletedTask);
        if (stopped) return;
        direct.Dispose();
        stopped = true;
        Save();
        Dispatcher.UIThread.Post(Close);
    }

    private void Save()
    {
        if (sessionPath == null || !session.Accepted) return;
        try { session.Save(sessionPath); }
        catch (Exception error) { ShowNotice("Cannot save the queue. " + error.Message); }
    }

    private void Refresh()
    {
        SyncRows();
        string Count(TransferState state) => session.Jobs.Count(j => j.State == state).ToString("00");
        Total.Text = session.Jobs.Count.ToString("00");
        TotalLabel.Text = session.Jobs.Count == 1 ? "job total" : "jobs total";
        ActiveCount.Text = Count(TransferState.Active);
        QueuedCount.Text = Count(TransferState.Queued);
        PausedCount.Text = Count(TransferState.Paused);
        CompleteCount.Text = Count(TransferState.Complete);
        FailedCount.Text = Count(TransferState.Failed);
        PauseAll.IsEnabled = session.Jobs.Any(j => j.CanPause);
        ResumeAll.IsEnabled = session.Jobs.Any(j => j.IsPaused);
        RefreshDialogButtons();
        Clear.IsEnabled = session.Jobs.Any(j => j.State is TransferState.Complete or TransferState.Cancelled && !j.Stopping);
        Empty.IsVisible = session.Jobs.Count == 0;
        FolderName.Text = Path.GetFileName(session.Folder.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } name
            ? name + "  …" : session.Folder;
        ToolTip.SetTip(FolderButton, session.Folder);
        AutomationProperties.SetName(FolderButton, "Output folder: " + session.Folder);
        Save();
    }

    // While a link is checked or reviewed, the buttons that open other dialogs wait. A dialog
    // opened during the check would end up under the review, and the review would keep the
    // folder it started with; the review has its own "Change folder…".
    private void RefreshDialogButtons()
    {
        bool idle = analysis == null;
        FolderButton.IsEnabled = UpdatesButton.IsEnabled = BrowserButton.IsEnabled = RestartButton.IsEnabled = idle;
        CancelAll.IsEnabled = idle && session.Jobs.Any(j => j.CanCancel);
    }

    // Applies insertions, removals and moves instead of replacing the list, which would recreate
    // every row and drop the keyboard focus.
    private void SyncRows()
    {
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!session.Jobs.Contains(rows[i])) rows.RemoveAt(i);
        for (int i = 0; i < session.Jobs.Count; i++)
        {
            var job = session.Jobs[i];
            if (i < rows.Count && ReferenceEquals(rows[i], job)) continue;
            int found = rows.IndexOf(job);
            if (found >= 0) rows.Move(found, i);
            else rows.Insert(i, job);
        }
    }

    private void FocusRow(int index)
    {
        if (rows.Count == 0)
        {
            Address.Focus(NavigationMethod.Tab);
            return;
        }
        var row = Rows.ContainerFromIndex(Math.Clamp(index, 0, rows.Count - 1));
        var button = row?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        if (button != null) button.Focus(NavigationMethod.Tab);
        else Rows.Focus(NavigationMethod.Tab);
    }

    private void ShowNotice(string text)
    {
        Message.Text = text;
        Notice.IsVisible = true;
        Dismiss.Content = analysis == null ? "Dismiss" : "Stop";
    }

    private void DismissClicked(object? sender, RoutedEventArgs e)
    {
        if (closing) QuitNow();
        analysis?.Cancel();
        Notice.IsVisible = false;
    }

    private void AddressChanged(object? sender, TextChangedEventArgs e) =>
        Execute.IsEnabled = analysis == null && !string.IsNullOrWhiteSpace(Address.Text);

    // Enter sends the links; Shift+Enter keeps the TextBox behaviour and starts a new line.
    private void AddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        Submit();
    }

    private void ExecuteClicked(object? sender, RoutedEventArgs e) => Submit();

    private void Submit()
    {
        if (closing || !session.Accepted || analysis != null || modals > 0 || string.IsNullOrWhiteSpace(Address.Text)) return;
        intake = SubmitAsync(Address.Text);
    }

    private async Task SubmitAsync(string input)
    {
        using var source = analysis = new();
        Execute.IsEnabled = Address.IsEnabled = false;
        RefreshDialogButtons();
        var pending = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        string? failure = null;
        try
        {
            var urls = pending.Select(Links.Parse).ToList();
            foreach (var url in urls)
            {
                source.Token.ThrowIfCancellationRequested();
                ShowNotice($"Checking {url.Host}…");
                var jobs = await ReviewAsync(url, source.Token);
                source.Token.ThrowIfCancellationRequested();
                if (jobs is { Count: > 0 })
                {
                    session.Folder = jobs[0].Folder;
                    queue.Add(jobs);
                }
                pending.RemoveAt(0);
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) { failure = error.Message; }
        finally
        {
            analysis = null;
            RaiseDialogs = false;
            RefreshDialogButtons();
            Address.IsEnabled = true;
            Address.Text = string.Join(Environment.NewLine, pending);
            Execute.IsEnabled = pending.Count > 0;
            // While closing, the notice explains the wait; the stopped analysis has nothing to add.
            if (!closing)
            {
                Notice.IsVisible = false;
                if (failure != null) ShowNotice(failure);
            }
            Address.Focus();
            if (inbox.Count > 0) Dispatcher.UIThread.Post(DrainInbox, DispatcherPriority.Background);
        }
    }

    private async Task<List<Download>?> ReviewAsync(Uri url, CancellationToken token)
    {
        if (url.Scheme == "http" && !await AllowHttp(url.Host)) return null;
        bool file = Links.LooksLikeFile(url);
        if (Links.LooksLikeMediaFile(url))
        {
            string? decision = await Ask("Choose how to save this link", Links.FileName(url),
                "Cancel", "Choose format", "Original file");
            if (decision is null or "Cancel") return null;
            file = decision == "Original file";
        }

        if (!file)
        {
            bool expand = false;
            if ((url.Host == "youtu.be" || url.Host == "youtube.com" || url.Host.EndsWith(".youtube.com"))
                && url.Query.Contains("list=") && (url.Query.Contains("v=") || url.Host == "youtu.be"))
            {
                var scope = await Ask("This video is in a playlist", "Which would you like to review?",
                    "Cancel", "Playlist", "Single video");
                if (scope is null or "Cancel") return null;
                expand = scope == "Playlist";
            }
            Probe? probe = null;
            try { probe = await media.InspectAsync(url, expand, token); }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                if (await Ask("Could not read media", error.Message, "Cancel", "Try direct file") != "Try direct file")
                    return null;
            }
            token.ThrowIfCancellationRequested();
            if (probe != null)
            {
                var jobs = await Modal(() => Prompts.Review(this, probe, session.Folder));
                if (probe.Playlist && jobs?.Any(j => j.Url.Scheme == "http") == true && !await AllowHttp("playlist entries"))
                    return null;
                return jobs;
            }
        }

        var info = await direct.PreviewAsync(url, token);
        token.ThrowIfCancellationRequested();
        var preview = new Probe(info.Name, [new(url, info.Name)], [new(Output.File)], false, false);
        return await Modal(() => Prompts.Review(this, preview, session.Folder, info));
    }

    private async Task<bool> AllowHttp(string host) =>
        await Ask("Unencrypted link", $"The connection to {host} uses HTTP. Others could see or change the download.",
            "Cancel", "Continue") == "Continue";

    // Every dialog goes through here so links from the browser wait instead of opening a second one.
    private async Task<T> Modal<T>(Func<Task<T>> show)
    {
        modals++;
        try { return await show(); }
        finally
        {
            modals--;
            if (inbox.Count > 0) Dispatcher.UIThread.Post(DrainInbox, DispatcherPriority.Background);
        }
    }

    private Task<string?> Ask(string title, string text, params string[] actions) =>
        Modal(() => Prompts.Ask(this, title, text, actions));

    private async void FolderClicked(object? sender, RoutedEventArgs e)
    {
        if (analysis != null) return;
        try
        {
            if (await Modal(() => Prompts.ChooseFolder(this)) is not string folder) return;
            session.Folder = folder;
            Refresh();
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    private void LimitChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Limit.SelectedItem is not int limit || session.Parallelism == limit) return;
        session.Parallelism = limit;
        queue.Pump();
    }

    private void PauseClicked(object? sender, RoutedEventArgs e) => queue.Stop(session.Jobs);
    private void ResumeClicked(object? sender, RoutedEventArgs e) => queue.Resume(session.Jobs.Where(j => j.IsPaused));
    private void ClearClicked(object? sender, RoutedEventArgs e)
    {
        bool focused = Clear.IsKeyboardFocusWithin;
        queue.Remove(session.Jobs.Where(j => j.State is TransferState.Complete or TransferState.Cancelled));
        // A disabled button cannot keep the focus; move it to the list instead of losing it.
        if (focused && !Clear.IsEnabled) FocusRow(0);
    }

    private async void CancelClicked(object? sender, RoutedEventArgs e)
    {
        if (analysis != null) return;
        // The safe choice is the default for Enter, so a stray key press keeps the downloads.
        if (await Modal(() => Prompts.Ask(this, "Cancel unfinished downloads?",
                "This removes their partial files. Completed files are kept.", 0, "Keep downloads", "Cancel all")) == "Cancel all")
            queue.Stop(session.Jobs, cancel: true);
    }

    private void JobAction(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Download job } || !job.CanAct) return;
        if (job.CanPause) queue.Stop([job]);
        else if (!job.IsComplete) queue.Resume([job]);
        else
        {
            try
            {
                if (!File.Exists(job.FilePath)) throw new FileNotFoundException("The file has moved or been removed.");
                var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                Process.Start(new ProcessStartInfo(explorer) { ArgumentList = { "/select,", job.FilePath } });
            }
            catch (Exception error) { ShowNotice(error.Message); }
        }
    }

    private void JobCancel(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Download job }) queue.Stop([job], cancel: true);
    }

    private void JobRemove(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Download job } button) return;
        bool focused = button.IsKeyboardFocusWithin;
        int index = rows.IndexOf(job);
        queue.Remove([job]);
        // The focused button disappears with its row; continue from the row that took its place.
        if (focused && !rows.Contains(job)) FocusRow(index);
    }

    private async void BrowserClicked(object? sender, RoutedEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || analysis != null) return;
        try
        {
            if (browser != null)
            {
                var action = await Ask("Browser extension",
                    "Keep Downbender open when sending links. To uninstall, remove Downbender Companion in your browser and disconnect it here.",
                    "Close", "Disconnect", "Show folder");
                if (action == "Disconnect")
                {
                    BrowserBridge.Register(false);
                    browser?.Cancel();
                }
                if (action != "Show folder") return;
            }
            else
            {
                if (await Ask("Connect Chrome and Edge?",
                    "This registers Downbender for your Windows account and opens its ChromeExtension folder. In your browser’s Extensions page, enable Developer mode, click Load unpacked and select that folder. Keep Downbender running to receive links.",
                    "Cancel", "Connect") != "Connect") return;
                BrowserBridge.Register(true);
                ListenForBrowser();
            }
            await ShowExtensionFolderAsync();
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // The installed app lives in %LOCALAPPDATA%, which Windows hides, so the browser's folder
    // picker may not show it. Its path goes to the clipboard to paste into the picker instead.
    private async Task ShowExtensionFolderAsync()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "ChromeExtension");
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(folder);
            ShowNotice("The ChromeExtension folder’s path is copied. If Load unpacked doesn’t show the folder, "
                + "paste the path into the Folder box and click Select Folder.");
        }
        catch (Exception) { ShowNotice("If Load unpacked doesn’t show the folder, copy its path from the address bar of the window that opened."); }
    }

    // A connection registered by another copy (an older folder or another extracted ZIP) moves to
    // this one. The pipe name does not depend on the copy, so links keep arriving either way.
    [SupportedOSPlatform("windows")]
    private void ConnectBrowserOnStart()
    {
        try
        {
            var registration = BrowserBridge.Registration();
            if (registration == BridgeRegistration.Off) return;
            ListenForBrowser();
            if (registration == BridgeRegistration.Current) return;
            string? previous = BrowserBridge.RegisteredPath();
            BrowserBridge.Register(true);
            if (previous == null || !File.Exists(previous))
                ShowNotice("Downbender moved, so the browser connection now uses this copy. If your browser reports an error for Downbender Companion, load it again from Browser extension → Show folder.");
        }
        catch (Exception error)
        {
            ShowNotice("Could not connect the browser extension to this copy of Downbender. Use Browser extension → Connect. " + error.Message);
        }
    }

    // Opening Downbender again (Start menu, desktop) asks this window to come forward instead of
    // starting a second copy; see App.Main.
    private async void ListenForShowRequests()
    {
        try
        {
            await RunningCopy.ListenAsync(() => Dispatcher.UIThread.Invoke(() => Frontmost.Raise(TopDialog(this), this)),
                showRequests.Token);
        }
        // A second launch then shows its "already open" message instead.
        catch (Exception) { }
    }

    private async void ListenForBrowser()
    {
        if (browser != null) return;
        using var source = browser = new();
        try
        {
            await BrowserBridge.ListenAsync(AcceptFromBrowser, source.Token,
                error => ShowNotice("The browser connection was interrupted and keeps retrying. " + error.Message));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) { ShowNotice(error.Message); }
        finally { if (browser == source) browser = null; }
    }

    // Runs on the UI thread for each link from the extension. The window comes to the front, and
    // the link is reviewed now or, while another review or dialog is open, right after it.
    internal BridgeAnswer AcceptFromBrowser(Uri url)
    {
        if (closing) return BridgeAnswer.Closing;
        if (!inbox.Contains(url))
        {
            if (inbox.Count >= InboxLimit) return BridgeAnswer.Busy;
            inbox.Add(url);
        }
        // With a dialog open, that dialog is what needs the user's attention.
        Frontmost.Raise(TopDialog(this), this);
        DrainInbox();
        return BridgeAnswer.Accepted;
    }

    private static Window TopDialog(Window window) =>
        window.OwnedWindows.LastOrDefault(w => w.IsVisible) is Window child ? TopDialog(child) : window;

    private void DrainInbox()
    {
        if (inbox.Count == 0 || closing || !session.Accepted || analysis != null || modals > 0 || OwnedWindows.Count > 0)
            return;
        var typed = (Address.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var links = inbox.Select(u => u.AbsoluteUri).Where(link => !typed.Contains(link)).ToList();
        inbox.Clear();
        if (links.Count == 0) return;
        if (typed.Length == 0)
        {
            Address.Text = string.Join(Environment.NewLine, links);
            RaiseDialogs = true;
            Submit();
            return;
        }
        // Never submit what the user is still typing; add the links below it instead.
        Address.Text = Address.Text!.TrimEnd() + Environment.NewLine + string.Join(Environment.NewLine, links);
        const string note = "Links from your browser were added to the box. Press Enter to review them.";
        ShowNotice(Notice.IsVisible && Message.Text is { Length: > 0 } shown ? shown + " " + note : note);
    }

    // ---- Updates: Downbender through Velopack, yt-dlp through EngineUpdater ---------------------

    private const string CheckApp = "Check for updates", UpdateEngine = "Update yt-dlp", RestartApp = "Restart to update";

    /// <summary>This build's version, for copies that Velopack did not install.</summary>
    internal static string AppVersion =>
        typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";

    internal static bool MissingTools(string tools) =>
        !File.Exists(MediaClient.BundledYtDlp(tools)) || !File.Exists(Path.Combine(tools, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"));

    internal void StartUpdateChecks()
    {
        // Downbender: once a day, after startup has settled. Velopack downloads in the background and
        // the update bar offers the restart; if nobody restarts, the update installs on exit.
        if (appUpdates is { IsInstalled: true } app)
            _ = Task.Run(() => app.RunAutomaticChecksAsync(TimeSpan.FromSeconds(30), updates.Token));
        // yt-dlp: once a day. Automatic failures stay quiet and are retried within the hour; the
        // version in use is always shown in Updates.
        if (engineUpdates is { } engine)
            _ = Task.Run(() => engine.RunAutomaticChecksAsync(token: updates.Token));
    }

    private void RefreshUpdates()
    {
        var app = appUpdates;
        bool downloading = app is { State: AppUpdater.Phase.Downloading };
        bool ready = app is { IsReadyToApply: true } && !downloading;
        UpdateBar.IsVisible = !closing && (downloading || ready && !updateLater);
        RestartButton.IsVisible = LaterButton.IsVisible = ready;
        if (downloading) UpdateText.Text = $"Downloading Downbender {app!.AvailableVersion}…  {app.Progress}%";
        else if (ready) UpdateText.Text = $"Downbender {app!.AvailableVersion} is ready  ·  It installs when you close the app";
    }

    // Two short lines: the dialog shows at most four.
    internal string DescribeUpdates()
    {
        string version = appUpdates?.CurrentVersion ?? AppVersion;
        string app = appUpdates switch
        {
            null or { IsInstalled: false } => $"Downbender {version}  ·  Updates need the installed app (Downbender-win-Setup.exe).",
            { State: AppUpdater.Phase.Downloading } u => $"Downbender {version}  ·  Downloading {u.AvailableVersion} ({u.Progress}%)…",
            { IsReadyToApply: true } u => $"Downbender {version}  ·  {u.AvailableVersion} is ready and installs when you close the app.",
            { State: AppUpdater.Phase.Checking } => $"Downbender {version}  ·  Checking for updates…",
            { State: AppUpdater.Phase.Failed } => $"Downbender {version}  ·  The last update check failed.",
            { State: AppUpdater.Phase.UpToDate } => $"Downbender {version} is up to date.",
            _ => $"Downbender {version}  ·  Checks for updates once a day."
        };
        string engine = engineUpdates is { } e
            ? $"yt-dlp {e.ActiveVersion ?? "(version not read yet)"}  ·  {(e.UsesUpdatedEngine ? "updated" : "bundled")}{Checked(e.LastChecked)}"
            : "yt-dlp  ·  bundled with Downbender";
        return app + "\n" + engine;
    }

    private static string Checked(DateTimeOffset? at)
    {
        if (at is not { } time) return "";
        var local = time.ToLocalTime();
        return local.Date == DateTime.Today
            ? "  ·  checked today at " + local.ToString("t", CultureInfo.CurrentCulture)
            : "  ·  checked " + local.ToString("d", CultureInfo.CurrentCulture);
    }

    private async void UpdatesClicked(object? sender, RoutedEventArgs e)
    {
        if (closing || analysis != null) return;
        try
        {
            var actions = new List<string> { "Close" };
            if (engineUpdates != null) actions.Add(UpdateEngine);
            if (appUpdates is { IsInstalled: true } app) actions.Add(app.IsReadyToApply ? RestartApp : CheckApp);
            string? choice = await Modal(() => Prompts.Ask(this, "Updates", DescribeUpdates(), actions.Count - 1, [.. actions]));
            switch (choice)
            {
                case UpdateEngine: await UpdateEngineAsync(); break;
                case CheckApp: await CheckAppAsync(); break;
                case RestartApp: await RestartAsync(); break;
            }
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    internal async Task UpdateEngineAsync()
    {
        if (engineUpdates is not { } engine || updatingEngine || closing) return;
        updatingEngine = true;
        ShowNotice("Checking for a newer yt-dlp…");
        var progress = new Progress<double?>(fraction =>
        {
            if (updatingEngine && !closing)
                ShowNotice(fraction is double value ? $"Downloading yt-dlp…  {(int)(value * 100)}%" : "Downloading yt-dlp…");
        });
        EngineUpdateResult result;
        // Off the UI thread: unpacking and verifying the new yt-dlp takes a moment.
        try { result = await Task.Run(() => engine.CheckAndUpdateAsync(manual: true, progress, updates.Token)); }
        catch (OperationCanceledException) { return; }
        finally { updatingEngine = false; }
        if (closing) return;
        ShowNotice(result.Status switch
        {
            EngineUpdateStatus.Updated => $"yt-dlp is now version {result.ActiveVersion ?? result.LatestVersion}. New downloads use it.",
            EngineUpdateStatus.UpToDate => $"yt-dlp {result.ActiveVersion} is the latest version.",
            _ => $"yt-dlp was not updated. {result.Error} " + (result.ActiveVersion is string current
                ? $"Downloads keep using version {current}." : "Downloads keep using the current version.")
        });
    }

    internal async Task CheckAppAsync()
    {
        if (appUpdates is not { IsInstalled: true } app || checkingApp || closing) return;
        const string busy = "Downbender is already checking for updates.";
        if (app.State is AppUpdater.Phase.Checking or AppUpdater.Phase.Downloading)
        {
            ShowNotice(busy);
            return;
        }
        checkingApp = true;
        const string checking = "Checking for Downbender updates…";
        ShowNotice(checking);
        bool ready;
        try { ready = await Task.Run(() => app.CheckAndDownloadAsync(updates.Token)); }
        catch (OperationCanceledException) { return; }
        finally { checkingApp = false; }
        if (closing) return;
        RefreshUpdates();
        if (ready)
        {
            // The update bar now offers the restart.
            if (Message.Text == checking) Notice.IsVisible = false;
            return;
        }
        ShowNotice(app.State switch
        {
            AppUpdater.Phase.Failed => "Couldn't check for Downbender updates. " + app.Error,
            AppUpdater.Phase.Checking or AppUpdater.Phase.Downloading => busy,
            _ => $"Downbender {app.CurrentVersion} is up to date."
        });
    }

    // Closes like the close button, so running downloads pause and the queue is saved, and the
    // update is applied once the window has closed (OnClosed).
    internal async Task RestartAsync()
    {
        if (closing || analysis != null || appUpdates is not { IsReadyToApply: true }) return;
        int running = session.Jobs.Count(j => j.IsActive || j.State == TransferState.Queued);
        if (running > 0)
        {
            string downloads = running == 1 ? "1 download" : $"{running} downloads";
            string restart = $"Restart (pauses {downloads})";
            // As in "Cancel all", Enter keeps things as they are.
            if (await Modal(() => Prompts.Ask(this, "Restart to finish updating?",
                    $"{downloads} {(running == 1 ? "is" : "are")} still in progress and will be paused before Downbender restarts. Resume them after the restart.",
                    0, "Not now", restart)) != restart)
                return;
        }
        if (closing) return;
        restarting = true;
        Close();
    }

    private async void RestartClicked(object? sender, RoutedEventArgs e)
    {
        try { await RestartAsync(); }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // Hides the bar for this session; the update still installs when the app closes.
    private void LaterClicked(object? sender, RoutedEventArgs e)
    {
        updateLater = true;
        RefreshUpdates();
        Address.Focus();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        updates.Cancel();
        showRequests.Cancel();
        // Velopack's updater waits for this process to exit and then swaps in the downloaded version:
        // silently on a normal exit, or with its progress window before starting Downbender again.
        // Not while Windows signs out, which could stop it halfway; the next exit applies it instead.
        if (appUpdates is not { IsReadyToApply: true } app || sessionEnding) return;
        if (restarting) app.ApplyAndRestart();
        else app.ApplyOnExit();
    }
}
