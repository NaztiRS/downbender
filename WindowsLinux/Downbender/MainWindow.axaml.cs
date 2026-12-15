using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender.Core;

namespace Downbender;

public partial class MainWindow : Window, IQueueSurface
{
    private const int InboxLimit = 20;
    private readonly Session session;
    private readonly string? sessionPath;
    private readonly string? startupNotice;
    private readonly DirectClient direct = new();
    private readonly MediaClient media;
    private readonly TransferQueue queue;
    private readonly Preferences preferences;
    // Null in the designer, the startup check and tests that do not exercise updates.
    private readonly AppUpdater? appUpdates;
    private readonly EngineUpdater? engineUpdates;
    // Ends the update checks when the window closes.
    private readonly CancellationTokenSource updates = new();
    // Ends the listener that brings this window forward when Downbender is opened again.
    private readonly CancellationTokenSource showRequests = new();
    // Bound once so row containers, and the keyboard focus inside them, survive queue changes.
    private readonly ObservableCollection<Download> rows = [];
    // Links that arrived while the window was busy with a review or a dialog, and where they came from.
    private readonly List<Uri> inbox = [];
    private readonly Dictionary<Uri, LinkSource> sources = [];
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
    // The version whose "is available" bar was dismissed (macOS dismissedAppUpdateVersion).
    private string? dismissedUpdate;
    private bool checkingApp;
    private bool updatingEngine;

    // Accessible names of a row's buttons, which name their download ("Remove: title"), in the language in use.
    public static readonly IValueConverter CancelName = new FuncValueConverter<string?, string>(title => Tr.T("Cancel: {0}", title));
    public static readonly IValueConverter DiagnosticsName =
        new FuncValueConverter<string?, string>(title => Tr.T("Show error diagnostics: {0}", title));
    public static readonly IValueConverter RemoveName = new FuncValueConverter<string?, string>(title => Tr.T("Remove: {0}", title));

    /// <summary>Folder of the bundled yt-dlp, FFmpeg, FFprobe and Deno (see scripts/bundle-desktop.py).</summary>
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

    /// <param name="preferences">
    /// The app's settings (Preferences.Load); null uses unsaved defaults, as in tests. Settings,
    /// the tray and notifications share this instance through <see cref="Preferences"/>.
    /// </param>
    public MainWindow(Session session, string? sessionPath, string? notice = null,
        AppUpdater? appUpdates = null, EngineUpdater? engineUpdates = null, Preferences? preferences = null)
    {
        this.session = session;
        this.sessionPath = sessionPath;
        startupNotice = notice;
        this.appUpdates = appUpdates;
        this.engineUpdates = engineUpdates;
        this.preferences = preferences ?? new Preferences();
        // An updated yt-dlp is picked up by the next process; running downloads keep theirs. The
        // engine channel and cookies are read from the preferences for every process; the name
        // format is the one each job was queued with (see Enqueue), and a job saved by an older
        // version keeps the current one from its first start on.
        var prefs = this.preferences;
        media = new(Tools, engineUpdates, prefs) { TemplateFor = job => job.NameTemplate ??= prefs.NameTemplate };
        media.NightlyFailed += () => Dispatcher.UIThread.Post(NightlyFailed);
        // As on macOS, "Automatically update Downbender" decides whether a found update downloads.
        if (appUpdates != null) appUpdates.AutoUpdate = () => prefs.AutoUpdate;
        queue = new(session, new TransferEngine(direct, media));
        InitializeComponent();
        // Set here: an apostrophe can't go in {l:Tr '…'}.
        UpdateDetail.Text = Tr.T("Restart when you're ready.");
        // The TextBox inserts a new line for Enter before bubbling handlers run, so listen while tunnelling.
        Address.AddHandler(KeyDownEvent, AddressKeyDown, RoutingStrategies.Tunnel);
        // Window shortcuts (Ctrl+, and Ctrl+Shift+V) run before the focused control sees the keys.
        AddHandler(KeyDownEvent, WindowKeyDown, RoutingStrategies.Tunnel);
        Rows.AddHandler(KeyDownEvent, RowsKeyDown, RoutingStrategies.Tunnel);
        // Seen before a row's controls handle them: a click on a finished row shows its file, and
        // dragging a row hands its file to another app or changes its turn in the queue.
        Rows.AddHandler(PointerPressedEvent, RowPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Rows.AddHandler(PointerMovedEvent, RowMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        Rows.AddHandler(PointerReleasedEvent, RowReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        Rows.AddHandler(DragDrop.DragOverEvent, RowsDragOver);
        Rows.AddHandler(DragDrop.DragLeaveEvent, RowsDragLeave);
        Rows.AddHandler(DragDrop.DropEvent, RowsDrop);
        Rows.ItemsSource = rows;
        // As on macOS, the summary rail needs 780 px; a narrower window shows the compact bar instead.
        Body.SizeChanged += (_, _) => ApplyWidth();
        // The empty queue's mark only moves while it can be seen, not while the window waits in the tray.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) RefreshMark();
        };
        queue.Changed += Refresh;
        queue.Finished += OnFinished;
        Refresh();
        if (Screens.Primary is { } screen) FitTo(screen.WorkingArea, screen.Scaling, place: false);
        if (appUpdates != null) appUpdates.Changed += (_, _) => Dispatcher.UIThread.Post(RefreshUpdates);
        this.preferences.PropertyChanged += PreferenceChanged;
        RefreshUpdates();
        Opened += OnOpened;
        Closing += OnClosing;
        Closed += OnClosed;
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (analysis == null && dragging == null && e.DataTransfer.TryGetText() is string text)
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
        if (Live && Desktop.Integrated) ListenForShowRequests();
        if (!session.Accepted)
        {
            string understand = Tr.T("I understand");
            var answer = await Ask(Tr.T("Before you start"),
                Tr.T("Only download content you have the right to save. You are responsible for what you download and how you use it. Files may be harmful. Downbender is provided as-is, without warranty."),
                Tr.T("Quit"), understand);
            if (answer != understand) { Close(); return; }
            session.Accepted = true;
            try
            {
                using var downloads = await StorageProvider.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
                if (downloads?.TryGetLocalPath() is string folder) session.Folder = folder;
            }
            catch (Exception error) { ShowNotice(Tr.T("Could not locate Downloads.") + " " + error.Message); }
            Refresh();
        }
        var notices = new List<string>();
        // Opening Downbender.exe from inside the ZIP in Explorer extracts that file alone.
        if (OperatingSystem.IsWindows() && Live && MissingTools(Tools))
            notices.Add(Tr.T("Downbender's tools are missing, so media downloads won't work. If you opened it from the ZIP, right-click the ZIP, choose Extract All, and open Downbender.exe from the extracted folder."));
        if (startupNotice != null) notices.Add(startupNotice);
        else if (AppUpdater.RestartedVersion is string version) notices.Add(Tr.T("Downbender was updated to {0}.", version));
        if (preferences.WasDamaged)
        {
            notices.Add(preferences.DamagedCopy is { } copy
                ? Tr.T("The saved settings were damaged, so Downbender started with the default settings. A copy of the old settings is in {0}", copy)
                : Tr.T("The saved settings were damaged, so Downbender started with the default settings. A copy of the old settings could not be kept."));
            // Saving the defaults replaces the damaged file, so this is said once.
            try { preferences.Save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (preferences.ReadError is { } unreadable)
            notices.Add(Tr.T("Downbender couldn't read its saved settings ({0}), so it started with the default settings. Changes made now are not saved, and the saved settings are used again at the next start.",
                unreadable.TrimEnd('.')));
        if (notices.Count > 0) ShowNotice(string.Join(" ", notices));
        if (Live)
        {
            if (Desktop.Integrated) ConnectBrowserOnStart();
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

    /// <summary>
    /// Asked first when the window is closing, before anything stops: true when it took the close
    /// instead (hid the window in the tray on Linux). Windows intercepts the user's close earlier.
    /// </summary>
    internal Func<WindowClosingEventArgs, bool>? CloseIntercept { get; set; }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (CloseIntercept?.Invoke(e) == true)
        {
            e.Cancel = true;
            return;
        }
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
                ? Tr.T("Finishing a conversion before closing. Quit now to redo it next time.")
                : Tr.T("Finishing {0} conversions before closing. Quit now to redo them next time.", finishing));
            Dismiss.Content = Tr.T("Quit now");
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
        catch (Exception error) { ShowNotice(Tr.T("Cannot save the queue.") + " " + error.Message); }
    }

    private void Refresh()
    {
        SyncRows();
        int count = session.Jobs.Count;
        Total.Text = count.ToString("00");
        TotalLabel.Text = count == 1 ? Tr.T("job total") : Tr.T("jobs total");
        CompactTotal.Text = Tr.T("QUEUE {0}", count.ToString("00"));
        RefreshFilters();
        int pausable = session.Jobs.Count(j => j.CanPause), resumable = session.Jobs.Count(j => j.IsPaused);
        PauseAll.IsEnabled = pausable > 0;
        ResumeAll.IsEnabled = resumable > 0;
        DescribeBatch(PauseAll, pausable, Tr.T("No downloads to pause"), Tr.T("Pause 1 download"), Tr.T("Pause {0} downloads", pausable));
        DescribeBatch(ResumeAll, resumable, Tr.T("No downloads to resume"), Tr.T("Resume 1 download"), Tr.T("Resume {0} downloads", resumable));
        RefreshDialogButtons();
        // macOS: an empty queue shows the mark alone, without the sidebar; filters that match
        // nothing say so in place of the list.
        Empty.IsVisible = count == 0;
        QueueArea.IsVisible = count > 0;
        FilteredEmpty.IsVisible = count > 0 && rows.Count == 0;
        FolderName.Text = FolderLabel(session.Folder);
        ToolTip.SetTip(FolderButton, session.Folder + "\n" + Tr.T("Choose a download folder"));
        AutomationProperties.SetName(FolderButton, Tr.T("Output folder: {0}", session.Folder));
        AutomationProperties.SetHelpText(FolderButton, Tr.T("Choose a download folder"));
        ApplyWidth();
        RefreshMark();
        Save();
    }

    // macOS help of the batch buttons: "Pause 2 downloads", or "No downloads to pause".
    private static void DescribeBatch(Button button, int count, string none, string one, string many)
    {
        string help = count switch
        {
            0 => none,
            1 => one,
            _ => many
        };
        ToolTip.SetTip(button, help);
        AutomationProperties.SetHelpText(button, help);
    }

    // "~\Downloads" for a folder in the user's profile, as macOS shows "~/Downloads"; any other folder in full.
    internal static string FolderLabel(string folder)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar);
        if (home.Length == 0 || !folder.StartsWith(home, StringComparison.OrdinalIgnoreCase)) return folder;
        string rest = folder[home.Length..];
        return rest.Length == 0 ? "~" : rest[0] == Path.DirectorySeparatorChar ? "~" + rest : folder;
    }

    // The summary rail from 780 px, as on macOS; below that the compact bar takes its place.
    private void ApplyWidth()
    {
        double width = Body.Bounds.Width > 0 ? Body.Bounds.Width : Width;
        bool wide = width >= 780;
        Rail.IsVisible = RailLine.IsVisible = wide;
        CompactBar.IsVisible = !wide;
        // The completion banner centres over the queue, clear of the rail.
        BannerHost.Margin = new Thickness(wide && QueueArea.IsVisible ? Rail.Width + 1 : 0, 0, 0, 0);
    }

    private void RefreshMark() => Mark.Classes.Set("playing", IsVisible && Empty.IsVisible);

    // While a link is checked or reviewed, the buttons that open other dialogs wait. A dialog
    // opened during the check would end up under the review, and the review would keep the
    // folder it started with; the review has its own "Change folder…".
    private void RefreshDialogButtons()
    {
        bool idle = analysis == null;
        FolderButton.IsEnabled = RestartButton.IsEnabled = SettingsButton.IsEnabled = idle;
        if (settings != null && settings.Reviewing == idle) settings.Reviewing = !idle;
        int cancellable = session.Jobs.Count(j => j.CanCancel);
        CancelAll.IsEnabled = idle && cancellable > 0;
        DescribeBatch(CancelAll, cancellable, Tr.T("No downloads to cancel"), Tr.T("Cancel 1 download"), Tr.T("Cancel {0} downloads", cancellable));
        // Retrying failed links analyses them again, so it waits for the current review too.
        int retryable = session.Jobs.Count(IsRetryableFailure);
        RetryStable.IsVisible = RetryNightly.IsVisible = retryable > 0;
        RetryStable.IsEnabled = RetryNightly.IsEnabled = idle && !switchingEngine;
        string operations = retryable == 1 ? Tr.T("1 failed yt-dlp operation") : Tr.T("{0} failed yt-dlp operations", retryable);
        ToolTip.SetTip(RetryStable, Tr.T("Retry {0} with Stable", operations));
        ToolTip.SetTip(RetryNightly, Tr.T("Retry {0} with Nightly", operations));
        bool settled = session.Jobs.Any(j => j.Settled);
        Clear.IsVisible = settled;
        Clear.IsEnabled = !switchingEngine && session.Jobs.Any(j => j.Settled && !j.Stopping);
        // macOS queueActionsBar: the batch line while something can be cancelled, the clean-up line
        // while something failed or finished, and no bar at all when neither applies.
        BatchLine.IsVisible = cancellable > 0;
        CleanupLine.IsVisible = retryable > 0 || settled;
        ActionsBar.IsVisible = BatchLine.IsVisible || CleanupLine.IsVisible;
    }

    // Applies insertions, removals and moves instead of replacing the list, which would recreate
    // every row and drop the keyboard focus. Only the jobs the queue filters let through are shown.
    private void SyncRows()
    {
        var visible = QueueFilters.Apply(session.Jobs, filters).ToList();
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!visible.Contains(rows[i])) rows.RemoveAt(i);
        for (int i = 0; i < visible.Count; i++)
        {
            var job = visible[i];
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

    private Action? noticeAction;

    /// <summary>
    /// Shows a message in the bar at the bottom of the window (screen readers announce it), with an
    /// optional button such as "Show in folder". It replaces the previous message; Dismiss hides it.
    /// While a link is being checked the dismiss button reads "Stop" and stops that check.
    /// </summary>
    internal void ShowNotice(string text, string? actionLabel = null, Action? action = null)
    {
        Message.Text = text;
        Notice.IsVisible = true;
        Dismiss.Content = analysis == null ? Tr.T("Dismiss") : Tr.T("Stop");
        noticeAction = actionLabel != null ? action : null;
        NoticeAction.IsVisible = noticeAction != null;
        NoticeAction.Content = actionLabel;
        AutomationProperties.SetName(NoticeAction, actionLabel ?? "");
    }

    private void NoticeActionClicked(object? sender, RoutedEventArgs e)
    {
        var action = noticeAction;
        noticeAction = null;
        Notice.IsVisible = false;
        action?.Invoke();
    }

    private void DismissClicked(object? sender, RoutedEventArgs e)
    {
        if (closing) QuitNow();
        analysis?.Cancel();
        Notice.IsVisible = false;
        noticeAction = null;
    }

    private void AddressChanged(object? sender, TextChangedEventArgs e) =>
        Execute.IsEnabled = analysis == null && !string.IsNullOrWhiteSpace(Address.Text);

    private void ClearLinkClicked(object? sender, RoutedEventArgs e)
    {
        Address.Text = "";
        Address.Focus();
    }

    // Enter sends the links; Shift+Enter keeps the TextBox behaviour and starts a new line.
    private void AddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        Submit();
    }

    private void ExecuteClicked(object? sender, RoutedEventArgs e) => Submit();

    // A review can start: nothing is being checked, no dialog is open and the terms are accepted.
    private bool CanReview => !closing && session.Accepted && analysis == null && modals == 0;

    private void Submit()
    {
        if (!CanReview || string.IsNullOrWhiteSpace(Address.Text)) return;
        intake = SubmitAsync(Address.Text, fromBox: true);
    }

    // Reviews the links one at a time. Links from the box that were not reviewed (after an error or
    // Stop) stay in it; links pasted with Paste and Download leave what the user typed alone.
    private Task SubmitAsync(string input, bool fromBox)
    {
        string typed = Address.Text ?? "";
        var pending = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        return ReviewingAsync(async token =>
        {
            var urls = pending.Select(Links.Parse).ToList();
            foreach (var url in urls)
            {
                token.ThrowIfCancellationRequested();
                ShowNotice(Tr.T("Checking {0}…", url.Host));
                var jobs = await ReviewAsync(url, token);
                token.ThrowIfCancellationRequested();
                if (jobs is { Count: > 0 })
                {
                    session.Folder = jobs[0].Folder;
                    queue.Add(Stamp(jobs));
                }
                pending.RemoveAt(0);
            }
        }, () =>
        {
            string left = string.Join(Environment.NewLine, pending);
            Address.Text = fromBox ? left : string.Join(Environment.NewLine, new[] { typed.TrimEnd(), left }.Where(t => t.Length > 0));
            Address.Focus();
        });
    }

    // Runs a review: the link box and the buttons that open dialogs wait, and Stop in the notice
    // cancels it. An error ends the review with its message in the notice.
    private async Task ReviewingAsync(Func<CancellationToken, Task> review, Action finish)
    {
        using var source = analysis = new();
        Execute.IsEnabled = Address.IsEnabled = false;
        RefreshDialogButtons();
        string? failure = null;
        try { await review(source.Token); }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) { failure = error.Message; }
        finally
        {
            analysis = null;
            RaiseDialogs = false;
            RefreshDialogButtons();
            Address.IsEnabled = true;
            finish();
            Execute.IsEnabled = !string.IsNullOrWhiteSpace(Address.Text);
            // While closing, the notice explains the wait; the stopped analysis has nothing to add.
            if (!closing)
            {
                Notice.IsVisible = false;
                if (failure != null) ShowNotice(failure);
            }
            if (inbox.Count > 0) Dispatcher.UIThread.Post(DrainInbox, DispatcherPriority.Background);
        }
    }

    /// <param name="card">A link whose analysis failed earlier: its card is updated on a new failure.</param>
    /// <param name="channel">The engine for this analysis ("Try latest fixes"); null uses the selected one.</param>
    /// <param name="asFile">"Try direct file": skip the analysis and download the link as it is.</param>
    private async Task<List<Download>?> ReviewAsync(Uri url, CancellationToken token, Download? card = null,
        string? channel = null, bool asFile = false)
    {
        if (url.Scheme == "http" && card == null && !await AllowHttp(url.Host)) return null;
        bool file = asFile || Links.LooksLikeFile(url);
        if (!asFile && Links.LooksLikeMediaFile(url))
        {
            string original = Tr.T("Original file");
            string? decision = await Ask(Tr.T("Choose how to save this link"), Links.FileName(url),
                Tr.T("Cancel"), Tr.T("Choose format"), original);
            if (decision == null || decision == Tr.T("Cancel")) return null;
            file = decision == original;
        }

        if (!file)
        {
            bool expand = false;
            if ((url.Host == "youtu.be" || url.Host == "youtube.com" || url.Host.EndsWith(".youtube.com"))
                && url.Query.Contains("list=") && (url.Query.Contains("v=") || url.Host == "youtu.be"))
            {
                string playlist = Tr.T("Playlist");
                var scope = await Ask(Tr.T("This video is in a playlist"), Tr.T("Which would you like to review?"),
                    Tr.T("Cancel"), playlist, Tr.T("Single video"));
                if (scope == null || scope == Tr.T("Cancel")) return null;
                expand = scope == playlist;
            }
            Probe probe;
            try { probe = await media.InspectAsync(url, expand, token, channel); }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                // As on macOS, a failed analysis leaves a card to retry, diagnose or remove later
                // instead of stopping the other links.
                RecordAnalysisFailure(url, error, card, channel);
                return null;
            }
            token.ThrowIfCancellationRequested();
            // One-click: a confirmed single video with a default quality skips the chooser.
            if (preferences.ImmediateFormat(probe) is { } format)
                return [new Download { Url = probe.Entries[0].Url, Title = probe.Title, Folder = session.Folder, Format = format }];
            var jobs = await Modal(() => Prompts.Review(this, probe, session.Folder, preferences: preferences));
            if (probe.Playlist && jobs?.Any(j => j.Url.Scheme == "http") == true && !await AllowHttp(Tr.T("playlist entries")))
                return null;
            return jobs;
        }

        var info = await direct.PreviewAsync(url, token);
        token.ThrowIfCancellationRequested();
        var preview = new Probe(info.Name, [new(url, info.Name)], [new(Output.File)], false, false);
        return await Modal(() => Prompts.Review(this, preview, session.Folder, info));
    }

    // New downloads keep the name format of the moment they were queued, as on macOS, so a later
    // change in Settings applies to new downloads only.
    private List<Download> Stamp(List<Download> jobs)
    {
        foreach (var job in jobs.Where(j => j.IsMedia)) job.NameTemplate ??= preferences.NameTemplate;
        return jobs;
    }

    private async Task<bool> AllowHttp(string host) =>
        await Ask(Tr.T("Unencrypted link"), Tr.T("The connection to {0} uses HTTP. Others could see or change the download.", host),
            Tr.T("Cancel"), Tr.T("Continue")) == Tr.T("Continue");

    // Every dialog goes through here so links from the browser wait instead of opening a second one.
    private async Task<T> Modal<T>(Func<Task<T>> show)
    {
        // Hidden in the tray (closed while a link was checked, say): the dialog needs the user, and
        // a window can't show a dialog while it is hidden.
        if (!IsVisible) Frontmost.Raise(this, this);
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

    private void PauseClicked(object? sender, RoutedEventArgs e) => queue.Stop(session.Jobs);
    private void ResumeClicked(object? sender, RoutedEventArgs e) => queue.Resume(session.Jobs.Where(j => j.IsPaused));
    private void ClearClicked(object? sender, RoutedEventArgs e)
    {
        bool focused = Clear.IsKeyboardFocusWithin;
        queue.ClearFinished();
        // A hidden or disabled button cannot keep the focus; move it to the list instead of losing it.
        if (focused && !(Clear.IsEffectivelyVisible && Clear.IsEnabled)) FocusRow(0);
    }

    private async void CancelClicked(object? sender, RoutedEventArgs e)
    {
        if (analysis != null) return;
        // The safe choice is the default for Enter, so a stray key press keeps the downloads.
        if (await Modal(() => Prompts.Ask(this, Tr.T("Cancel unfinished downloads?"),
                Tr.T("This removes their partial files. Completed files are kept."), 0, Tr.T("Keep downloads"), Tr.T("Cancel all"))) == Tr.T("Cancel all"))
            queue.Stop(session.Jobs, cancel: true);
    }

    private void JobAction(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Download job } || !job.CanAct) return;
        if (job.CanPause) queue.Stop([job]);
        else if (job.NeedsAnalysis) RetryAnalysis([job]);
        else if (job.IsComplete) Reveal(job);
        else if (job.IsPaused) queue.Resume([job]);
        else queue.Retry([job]);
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

    // Settings' "Browser extension…" (sender is the Settings window, which then owns the dialog):
    // connect or disconnect each browser.
    private async void BrowserClicked(object? sender, RoutedEventArgs e)
    {
        if (!Desktop.Integrated || analysis != null) return;
        try
        {
            var owner = sender as Window ?? this;
            await Modal(async () =>
            {
                await BrowserExtensionDialog.ShowAsync(owner, ListenForBrowser, () => browser?.Cancel());
                return true;
            });
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // A connection registered by another copy (an older folder or another extracted ZIP) moves to
    // this one. The pipe name does not depend on the copy, so links keep arriving either way.
    // On Linux the extension folder stays where it was (ExtensionCopy), so the browser needs nothing.
    internal static string MovedNotice(bool linux) => linux
        ? Tr.T("Downbender moved, so the browser connection now uses this copy.")
        : Tr.T("Downbender moved, so the browser connection now uses this copy. If your browser reports an error for Downbender Companion, load it again from Browser extension → Show folder.");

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
                ShowNotice(MovedNotice(OperatingSystem.IsLinux()));
        }
        catch (Exception error)
        {
            ShowNotice(Tr.T("Could not connect the browser extension to this copy of Downbender. Use Browser extension → Install extension.") + " " + error.Message);
        }
    }

    // Opening Downbender again (Start menu, desktop) asks this window to come forward instead of
    // starting a second copy; see App.Main.
    private async void ListenForShowRequests()
    {
        try
        {
            await RunningCopy.ListenAsync(() => Dispatcher.UIThread.Invoke(() => Frontmost.Raise(Frontmost.TopDialog(this), this)),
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
                error => ShowNotice(Tr.T("The browser connection was interrupted and keeps retrying.") + " " + error.Message));
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception error) { ShowNotice(error.Message); }
        finally { if (browser == source) browser = null; }
    }

    // Runs on the UI thread for each link from the extension.
    internal BridgeAnswer AcceptFromBrowser(Uri url) => AcceptLink(url, LinkSource.Browser);

    /// <summary>
    /// Takes a link from outside the link box: the browser extension, the clipboard offer or a
    /// downbender:// link. The window comes to the front, and the link is reviewed now or, while
    /// another review or dialog is open, right after it.
    /// </summary>
    internal BridgeAnswer AcceptLink(Uri url, LinkSource source)
    {
        if (closing) return BridgeAnswer.Closing;
        if (!inbox.Contains(url))
        {
            if (inbox.Count >= InboxLimit) return BridgeAnswer.Busy;
            inbox.Add(url);
            sources[url] = source;
        }
        // With a dialog open, that dialog is what needs the user's attention.
        Frontmost.Raise(Frontmost.TopDialog(this), this);
        DrainInbox();
        return BridgeAnswer.Accepted;
    }

    private void DrainInbox()
    {
        // Settings is not a dialog: links keep arriving while it is open.
        if (inbox.Count == 0 || closing || !session.Accepted || analysis != null || modals > 0
            || OwnedWindows.Any(w => w is not SettingsWindow)) return;
        var typed = (Address.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var from = inbox.Select(u => sources.GetValueOrDefault(u)).Distinct().ToList();
        var links = inbox.Select(u => u.AbsoluteUri).Where(link => !typed.Contains(link)).ToList();
        inbox.Clear();
        sources.Clear();
        if (links.Count == 0) return;
        if (typed.Length == 0)
        {
            Address.Text = string.Join(Environment.NewLine, links);
            // Sent from another app, so Downbender may not be in front: bring its dialogs forward.
            RaiseDialogs = from.Any(source => source is LinkSource.Browser or LinkSource.DeepLink);
            Submit();
            return;
        }
        // Never submit what the user is still typing; add the links below it instead.
        Address.Text = Address.Text!.TrimEnd() + Environment.NewLine + string.Join(Environment.NewLine, links);
        string note = from switch
        {
            [LinkSource.Browser] => Tr.T("Links from your browser were added to the box. Press Enter to review them."),
            [LinkSource.Pasted] => Tr.T("The pasted links were added to the box. Press Enter to review them."),
            _ => Tr.T("New links were added to the box. Press Enter to review them.")
        };
        ShowNotice(Notice.IsVisible && Message.Text is { Length: > 0 } shown ? shown + " " + note : note);
    }

    // ---- Updates: Downbender through Velopack, yt-dlp through EngineUpdater ---------------------

    /// <summary>This build's version, for copies that Velopack did not install.</summary>
    internal static string AppVersion =>
        typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";

    internal static bool MissingTools(string tools) =>
        !File.Exists(MediaClient.BundledYtDlp(tools)) || !File.Exists(Path.Combine(tools, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"));

    internal void StartUpdateChecks()
    {
        // Downbender: once a day, after startup has settled. With automatic updates on, Velopack
        // downloads in the background and the update bar offers the restart (if nobody restarts, the
        // update installs on exit); with them off, the bar offers the version found.
        if (appUpdates is { IsInstalled: true } app)
            _ = Task.Run(() => app.RunAutomaticChecksAsync(TimeSpan.FromSeconds(30), updates.Token));
        // yt-dlp: once a day. Automatic failures stay quiet and are retried within the hour; the
        // version in use is always shown in Settings → Download engine.
        if (engineUpdates is { } engine)
            _ = Task.Run(() => engine.RunAutomaticChecksAsync(token: updates.Token));
    }

    // macOS fallBackToStable: the operation already ran with stable; the saved choice follows.
    private void NightlyFailed()
    {
        if (closing || preferences.EngineChannel != Preferences.NightlyChannel) return;
        preferences.EngineChannel = Preferences.StableChannel;
        try { preferences.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        ShowNotice(Tr.T("Nightly couldn't launch or report its version. Stable is active."));
    }

    // The macOS banners under the URL bar: "Updating Downbender" with its progress, "Downbender was
    // updated" with RESTART, or "Downbender vX is available" with UPDATE and ×.
    private void RefreshUpdates()
    {
        var app = appUpdates;
        bool downloading = app is { State: AppUpdater.Phase.Downloading };
        // macOS: a version found while automatic updates are off waits here until updated or dismissed,
        // also when an older one is already downloaded (Available means newer than that one).
        bool available = !downloading && !preferences.AutoUpdate
            && app is { State: AppUpdater.Phase.Available, AvailableVersion: { } found } && found != dismissedUpdate;
        bool ready = app is { IsReadyToApply: true } && !downloading && !available;
        UpdateBar.IsVisible = !closing && (downloading || ready && !updateLater || available);
        UpdateProgressPanel.IsVisible = downloading;
        UpdateDetail.IsVisible = RestartButton.IsVisible = ready;
        UpdateNowButton.IsVisible = available;
        LaterButton.IsVisible = ready || available;
        UpdateIcon.Data = ready ? Glyphs.CheckCircle : available ? Glyphs.DownSquare : Glyphs.DownCircle;
        UpdateIcon.Foreground = (ready ? this.FindResource("Success") : this.FindResource("Cyan")) as Avalonia.Media.IBrush;
        string? help = null;
        if (downloading)
        {
            UpdateText.Text = Tr.T("Updating Downbender");
            int percent = Math.Clamp(app!.Progress, 0, 100);
            UpdateProgress.Value = percent;
            UpdatePercent.Text = $"{percent}%"; // i18n: keep (a number)
            help = Tr.T("Downloading Downbender {0}", app.AvailableVersion);
        }
        else if (ready)
        {
            UpdateText.Text = Tr.T("Downbender was updated");
            // Closing the window may only hide it in the tray: the update installs when Downbender quits.
            help = Tr.T("Downbender {0} installs when you restart, or when you quit Downbender.", app!.ReadyVersion);
        }
        else if (available) UpdateText.Text = Tr.T("Downbender v{0} is available", app!.AvailableVersion);
        ToolTip.SetTip(RestartButton, help);
        AutomationProperties.SetHelpText(UpdateBar, help);
        AutomationProperties.SetHelpText(RestartButton, help);
    }

    private void PreferenceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Preferences.AutoUpdate)) RefreshUpdates();
    }

    /// <summary>
    /// What a check for a newer yt-dlp found, for the notice and Settings ("Update yt-dlp").
    /// </summary>
    internal static string EngineUpdateMessage(EngineUpdateResult result) => result.Status switch
    {
        EngineUpdateStatus.Updated => Tr.T("yt-dlp is now version {0}. New downloads use it.", result.ActiveVersion ?? result.LatestVersion),
        EngineUpdateStatus.UpToDate => Tr.T("yt-dlp {0} is the latest version.", result.ActiveVersion),
        _ => Tr.T("yt-dlp was not updated. {0} {1}", result.Error, result.ActiveVersion is string current
            ? Tr.T("Downloads keep using version {0}.", current) : Tr.T("Downloads keep using the current version."))
    };

    // Shown in the notice and, while it is open, in Settings beside "Update yt-dlp".
    private void ReportEngine(string text, bool busy)
    {
        if (text.Length > 0) ShowNotice(text);
        settings?.ShowEngineUpdate(text, busy);
    }

    internal async Task UpdateEngineAsync()
    {
        if (engineUpdates is not { } engine || updatingEngine || closing) return;
        updatingEngine = true;
        ReportEngine(Tr.T("Checking for a newer yt-dlp…"), busy: true);
        var progress = new Progress<double?>(fraction =>
        {
            if (updatingEngine && !closing)
                ReportEngine(fraction is double value ? Tr.T("Downloading yt-dlp…  {0}%", (int)(value * 100)) : Tr.T("Downloading yt-dlp…"), busy: true);
        });
        EngineUpdateResult result;
        // Off the UI thread: unpacking and verifying the new yt-dlp takes a moment.
        try { result = await Task.Run(() => engine.CheckAndUpdateAsync(manual: true, progress, updates.Token)); }
        catch (OperationCanceledException)
        {
            settings?.ShowEngineUpdate("", busy: false);
            return;
        }
        finally { updatingEngine = false; }
        if (closing) return;
        ReportEngine(EngineUpdateMessage(result), busy: false);
    }

    internal async Task CheckAppAsync()
    {
        if (appUpdates is not { IsInstalled: true } app || checkingApp || closing) return;
        string busy = Tr.T("Downbender is already checking for updates.");
        if (app.State is AppUpdater.Phase.Checking or AppUpdater.Phase.Downloading)
        {
            ShowNotice(busy);
            return;
        }
        checkingApp = true;
        string checking = Tr.T("Checking for Downbender updates…");
        ShowNotice(checking);
        // As macOS "Check for updates": the found version downloads only with automatic updates on.
        bool download = preferences.AutoUpdate, ready;
        try { ready = await Task.Run(() => app.CheckAsync(download, updates.Token)); }
        catch (OperationCanceledException) { return; }
        finally { checkingApp = false; }
        if (closing) return;
        // A version dismissed earlier is offered again when asked for.
        dismissedUpdate = null;
        RefreshUpdates();
        if (ready || app.State == AppUpdater.Phase.Available)
        {
            // The update bar now offers the restart or the new version.
            if (Message.Text == checking) Notice.IsVisible = false;
            return;
        }
        ShowNotice(app.State switch
        {
            AppUpdater.Phase.Failed => Tr.T("Couldn't check for Downbender updates.") + " " + app.Error,
            AppUpdater.Phase.Checking or AppUpdater.Phase.Downloading => busy,
            _ => Tr.T("Downbender {0} is up to date.", app.CurrentVersion)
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
            string downloads = running == 1 ? Tr.T("1 download") : Tr.T("{0} downloads", running);
            string restart = Tr.T("Restart (pauses {0})", downloads);
            // As in "Cancel all", Enter keeps things as they are.
            if (await Modal(() => Prompts.Ask(this, Tr.T("Restart to finish updating?"),
                    running == 1
                        ? Tr.T("1 download is still in progress and will be paused before Downbender restarts. Resume them after the restart.")
                        : Tr.T("{0} downloads are still in progress and will be paused before Downbender restarts. Resume them after the restart.", running),
                    0, Tr.T("Not now"), restart)) != restart)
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

    /// <summary>
    /// UPDATE in the banner and "Update now" in Settings (macOS "Update now"): downloads the version a
    /// check found; the banner then shows the download and offers the restart.
    /// </summary>
    internal async Task DownloadUpdateAsync()
    {
        if (appUpdates is not { IsInstalled: true } app || checkingApp || closing) return;
        checkingApp = true;
        bool ready;
        try { ready = await Task.Run(() => app.DownloadAvailableAsync(updates.Token)); }
        catch (OperationCanceledException) { return; }
        finally { checkingApp = false; }
        if (closing) return;
        RefreshUpdates();
        if (!ready && app.State == AppUpdater.Phase.Failed) ShowNotice(Tr.T("Couldn't download the Downbender update.") + " " + app.Error);
    }

    private async void UpdateNowClicked(object? sender, RoutedEventArgs e)
    {
        try { await DownloadUpdateAsync(); }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // A found version: hides it until a newer one or a manual check. A downloaded update: hides the
    // bar for this session; the update still installs when Downbender quits.
    private void LaterClicked(object? sender, RoutedEventArgs e)
    {
        if (UpdateNowButton.IsVisible) dismissedUpdate = appUpdates?.AvailableVersion;
        else updateLater = true;
        RefreshUpdates();
        Address.Focus();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        updates.Cancel();
        showRequests.Cancel();
        preferences.PropertyChanged -= PreferenceChanged;
        // Velopack's updater waits for this process to exit and then swaps in the downloaded version:
        // silently on a normal exit, or with its progress window before starting Downbender again.
        // Not while Windows signs out, which could stop it halfway; the next exit applies it instead.
        if (appUpdates is not { IsReadyToApply: true } app || sessionEnding) return;
        if (restarting) app.ApplyAndRestart();
        else app.ApplyOnExit();
    }
}

/// <summary>Where a link handed to the window came from; it decides how a waiting link is described.</summary>
internal enum LinkSource { Browser, Pasted, Clipboard, DeepLink }
