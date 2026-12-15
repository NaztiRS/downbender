using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender.Core;

namespace Downbender;

// The queue as on macOS: filters, reordering, dragging files out, the per-row context menu, error
// diagnostics, engine recovery and batch retries, plus Settings and Paste and Download.
public partial class MainWindow
{
    private static readonly DataFormat<string> ReorderFormat = DataFormat.CreateStringApplicationFormat("downbender-queue-item");
    private readonly HashSet<QueueFilter> filters = [];
    // The download being dragged out of its row (a file or a new place in the queue), if any.
    private Download? dragging;
    private Download? pressed;
    private Point pressedAt;
    private bool pressedOnButton;
    private Task<IStorageFile?>? pressedFile;
    private Border? dropMarker;
    // Installing the latest nightly or changing the engine for a retry.
    private bool switchingEngine;
    private bool menuHadFocus;
    private SettingsWindow? settings;

    // ---- For the tray, notifications and other windows ------------------------------------------

    /// <summary>The settings this window and its downloads use (Settings, tray and notifications share them).</summary>
    internal Preferences Preferences => preferences;

    /// <summary>The queue, in order; read it on the UI thread.</summary>
    internal IReadOnlyList<Download> Downloads => session.Jobs;

    /// <summary>
    /// A download run completed or failed (not paused or cancelled, and not a failed analysis), on
    /// the UI thread: the one source of completion notices (Surfaces' Notifier), as macOS AppModel.
    /// </summary>
    internal event Action<Download>? DownloadFinished;

    // Raised by the queue when a run ends; tests raise it directly.
    internal void OnFinished(Download job) => DownloadFinished?.Invoke(job);

    // The tray's batch actions and the clipboard offer (Surfaces) act through the window.
    void IQueueSurface.PauseAll() => queue.Stop(session.Jobs);
    void IQueueSurface.ResumeAll() => queue.Resume(session.Jobs.Where(j => j.IsPaused));
    void IQueueSurface.ClearFinished() => queue.ClearFinished();
    bool IQueueSurface.CanOffer => CanReview && OwnedWindows.Count == 0;
    Task<string?> IQueueSurface.Ask(string title, string text, params string[] actions) => Ask(title, text, actions);
    /// <summary>The queue list, where the completion banner floats.</summary>
    internal Panel Banners => BannerHost;
    internal ListBox QueueList => Rows;

    internal void FocusLinkBox() => Address.Focus(NavigationMethod.Tab);

    bool IQueueSurface.UpdateReady => appUpdates is { IsReadyToApply: true } && !closing;
    Task IQueueSurface.RestartToUpdateAsync() => RestartAsync();

    // ---- Filters ----------------------------------------------------------------------------------

    // The same four filters live in the summary rail and in the compact bar of narrow windows;
    // both show the counts and the selection of the one filter set.
    private void RefreshFilters()
    {
        foreach (var (toggle, count, chip, chipText, name, shortName) in new[]
                 {
                     (ActiveFilter, ActiveCount, ActiveChip, ActiveChipText, Tr.T("Active"), Tr.T("ACTIVE")),
                     (PausedFilter, PausedCount, PausedChip, PausedChipText, Tr.T("Paused"), Tr.T("PAUSED")),
                     (CompleteFilter, CompleteCount, CompleteChip, CompleteChipText, Tr.T("Complete"), Tr.T("DONE")),
                     (FailedFilter, FailedCount, FailedChip, FailedChipText, Tr.T("Failed"), Tr.T("FAILED"))
                 })
        {
            var filter = (QueueFilter)toggle.Tag!;
            int value = session.Jobs.Count(job => filter.Matches(job));
            count.Text = value.ToString("00");
            chipText.Text = shortName + " " + value.ToString("00");
            AutomationProperties.SetName(toggle, $"{name}: {value}");
            AutomationProperties.SetName(chip, $"{name}: {value}");
            bool on = filters.Contains(filter);
            if (toggle.IsChecked != on) toggle.IsChecked = on;
            if (chip.IsChecked != on) chip.IsChecked = on;
        }
        ResetFilters.IsVisible = ResetFiltersCompact.IsVisible = filters.Count > 0;
    }

    private void FilterChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: QueueFilter filter } toggle) return;
        if (toggle.IsChecked == true ? !filters.Add(filter) : !filters.Remove(filter)) return;
        Refresh();
    }

    private void ResetFiltersClicked(object? sender, RoutedEventArgs e)
    {
        bool focused = ResetFilters.IsKeyboardFocusWithin || ResetFiltersCompact.IsKeyboardFocusWithin
            || ResetFiltersEmpty.IsKeyboardFocusWithin;
        filters.Clear();
        Refresh();
        // The reset buttons disappear; keep the keyboard in the list.
        if (focused) FocusRow(0);
    }

    // ---- Keyboard ---------------------------------------------------------------------------------

    private void WindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.OemComma)
        {
            e.Handled = true;
            OpenSettings();
        }
        else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.V)
        {
            e.Handled = true;
            _ = PasteAndDownloadAsync();
        }
    }

    // Alt+Up / Alt+Down move a waiting download, the keyboard alternative to dragging its row.
    private void RowsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)
            || (e.Source as StyledElement)?.DataContext is not Download job) return;
        e.Handled = true;
        if (filters.Count > 0)
        {
            ShowNotice(Tr.T("Reset the filters to change the order of the queue."));
            return;
        }
        if (queue.Step(job, e.Key == Key.Up ? -1 : 1)) FocusJob(job);
    }

    // Rows that move are recreated; give the focus back to the moved row once it is laid out.
    private void FocusJob(Download job) =>
        Dispatcher.UIThread.Post(() => { if (rows.Contains(job)) FocusRow(rows.IndexOf(job)); }, DispatcherPriority.Background);

    // ---- Paste and Download, Settings -------------------------------------------------------------

    /// <summary>
    /// macOS Edit → Paste and Download (Ctrl+Shift+V): reviews the links on the clipboard right away,
    /// or after the review in progress, without touching what is typed in the link box. A video
    /// starts at once with the default quality when "Download immediately" is on.
    /// </summary>
    internal async Task PasteAndDownloadAsync()
    {
        if (closing || !session.Accepted) return;
        string? text = null;
        try { if (Clipboard is { } clipboard) text = await clipboard.TryGetTextAsync(); }
        catch (Exception) { } // Another app may hold the clipboard; treat it as empty.
        var links = Links.Extract(text);
        if (links.Count == 0)
        {
            ShowNotice(Tr.T("The clipboard doesn't contain a link."));
            return;
        }
        if (CanReview && OwnedWindows.All(w => w is SettingsWindow))
        {
            string joined = string.Join(Environment.NewLine, links.Select(l => l.AbsoluteUri));
            if (string.IsNullOrWhiteSpace(Address.Text))
            {
                Address.Text = joined;
                Submit();
            }
            else intake = SubmitAsync(joined, fromBox: false);
            return;
        }
        foreach (var link in links.Where(l => !inbox.Contains(l)).Take(Math.Max(0, InboxLimit - inbox.Count)))
        {
            inbox.Add(link);
            sources[link] = LinkSource.Pasted;
        }
    }

    private void SettingsClicked(object? sender, RoutedEventArgs e) => OpenSettings();

    /// <summary>Opens Settings (the gear button, Ctrl+,), or brings it forward, at <paramref name="section"/>.</summary>
    internal void OpenSettings(SettingsSection section = SettingsSection.General)
    {
        if (closing) return;
        if (settings is { IsVisible: true } open)
        {
            open.Activate();
            open.Reveal(section);
            return;
        }
        // Like the other dialogs, Settings waits while a link is checked (it could change the folder).
        if (analysis != null) return;
        var window = settings = new SettingsWindow(preferences, session, engineUpdates, appUpdates);
        // Simultaneous downloads and the folder are edited only here, as in macOS Settings → General.
        window.SessionChanged += () =>
        {
            queue.Pump();
            Refresh();
        };
        window.BrowserExtensionRequested += () => BrowserClicked(window, new RoutedEventArgs());
        window.RestartRequested += () => RestartClicked(window, new RoutedEventArgs());
        // The update actions run here, so the banner, the notices and a dismissed version follow them.
        window.AppCheckRequested += () => _ = RunAsync(CheckAppAsync);
        window.AppDownloadRequested += () => _ = RunAsync(DownloadUpdateAsync);
        window.EngineUpdateRequested += () => _ = RunAsync(UpdateEngineAsync);
        window.Closed += (_, _) =>
        {
            if (settings == window) settings = null;
            if (inbox.Count > 0) Dispatcher.UIThread.Post(DrainInbox, DispatcherPriority.Background);
        };
        window.Show(this);
        if (section != SettingsSection.General) window.Reveal(section);
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // ---- Rows: click, drag a file out, drag to reorder ---------------------------------------------

    private void RowPressed(object? sender, PointerPressedEventArgs e)
    {
        pressed = null;
        if ((e.Source as StyledElement)?.DataContext is not Download job || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        pressed = job;
        pressedAt = e.GetPosition(this);
        pressedOnButton = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) != null;
        // Ready before the pointer moves far enough to start dragging the file.
        pressedFile = job.IsComplete && job.FilePath is { } path && File.Exists(path)
            ? StorageProvider.TryGetFileFromPathAsync(path) : null;
    }

    private async void RowMoved(object? sender, PointerEventArgs e)
    {
        if (pressed is not { } job || pressedOnButton || dragging != null) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            pressed = null;
            return;
        }
        var delta = e.GetPosition(this) - pressedAt;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
        pressed = null;
        var data = new DataTransfer();
        DragDropEffects effects;
        // A finished file goes to Explorer or another app as a copy; it stays in the download folder.
        if (pressedFile is { IsCompletedSuccessfully: true, Result: { } file })
        {
            data.Add(DataTransferItem.CreateFile(file));
            effects = DragDropEffects.Copy;
        }
        else if (filters.Count == 0 && queue.CanReorder(job))
        {
            data.Add(DataTransferItem.Create(ReorderFormat, job.Id.ToString()));
            effects = DragDropEffects.Move;
        }
        else return;
        dragging = job;
        try { await DragDrop.DoDragDropAsync(e, data, effects); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or COMException) { }
        finally
        {
            dragging = null;
            MarkDrop(null);
        }
    }

    private void RowReleased(object? sender, PointerReleasedEventArgs e)
    {
        var job = pressed;
        pressed = null;
        if (job == null || pressedOnButton || e.InitialPressMouseButton != MouseButton.Left
            || (e.Source as StyledElement)?.DataContext != job) return;
        // macOS: clicking a finished row shows its file.
        if (job.IsComplete) Reveal(job);
    }

    private void RowsDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(ReorderFormat)) return;
        e.Handled = true;
        if (dragging is not { } job || filters.Count > 0 || !queue.CanReorder(job))
        {
            e.DragEffects = DragDropEffects.None;
            MarkDrop(null);
            return;
        }
        e.DragEffects = DragDropEffects.Move;
        MarkDrop(DropSlot(e.GetPosition(Rows)));
    }

    private void RowsDragLeave(object? sender, DragEventArgs e) => MarkDrop(null);

    private void RowsDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(ReorderFormat)) return;
        e.Handled = true;
        MarkDrop(null);
        if (dragging is { } job && filters.Count == 0) queue.Move(job, DropSlot(e.GetPosition(Rows)));
    }

    /// <summary>
    /// Where a row dropped at <paramref name="point"/> (relative to the list) goes: before the first
    /// row whose middle is below the point, or at the end. Rows are only reordered unfiltered, so
    /// the slot is also the position in the queue (TransferQueue.Move).
    /// </summary>
    internal int DropSlot(Point point)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            if (Rows.ContainerFromIndex(i) is not Control container || container.TranslatePoint(new Point(0, 0), Rows) is not { } top)
                continue;
            if (point.Y < top.Y + container.Bounds.Height / 2) return i;
        }
        return rows.Count;
    }

    private void MarkDrop(int? slot)
    {
        if (dropMarker != null)
        {
            dropMarker.Classes.Remove("dropabove");
            dropMarker.Classes.Remove("dropbelow");
            dropMarker = null;
        }
        if (slot is not int index || rows.Count == 0) return;
        bool below = index >= rows.Count;
        var container = Rows.ContainerFromIndex(below ? rows.Count - 1 : index);
        dropMarker = container?.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row"));
        dropMarker?.Classes.Add(below ? "dropbelow" : "dropabove");
    }

    // ---- Row actions --------------------------------------------------------------------------------

    private void RowMenuOpening(object? sender, CancelEventArgs e)
    {
        if (sender is not ContextMenu menu || (menu.DataContext ?? menu.PlacementTarget?.DataContext) is not Download job)
        {
            e.Cancel = true;
            return;
        }
        menuHadFocus = Rows.IsKeyboardFocusWithin;
        menu.Items.Clear();
        foreach (var item in RowMenu(job)) menu.Items.Add(item);
        if (menu.Items.Count == 0) e.Cancel = true;
    }

    /// <summary>The row's context menu for its current state, as on macOS.</summary>
    internal List<Control> RowMenu(Download job)
    {
        var items = new List<Control>();
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled && !job.Stopping };
            item.Click += (_, _) => action();
            items.Add(item);
        }
        void Separator()
        {
            if (items.Count > 0 && items[^1] is not Avalonia.Controls.Separator) items.Add(new Separator());
        }
        bool chooseQuality = job.IsMedia && !job.NeedsAnalysis;
        switch (job.State)
        {
            case TransferState.Queued or TransferState.Active:
                if (job.CanPause) Add(Tr.T("Pause"), () => queue.Stop([job]));
                Add(Tr.T("Cancel"), () => queue.Stop([job], cancel: true), job.CanCancel);
                if (job.State == TransferState.Queued && chooseQuality) Add(Tr.T("Choose quality…"), () => ChooseQuality(job));
                break;
            case TransferState.Paused:
                Add(Tr.T("Resume"), () => queue.Resume([job]));
                Add(Tr.T("Cancel"), () => queue.Stop([job], cancel: true));
                if (chooseQuality) Add(Tr.T("Choose quality…"), () => ChooseQuality(job));
                break;
            case TransferState.Complete:
                Add(Tr.T("Show in folder"), () => Reveal(job));
                Add(Tr.T("Remove from list"), () => RemoveFromMenu(job));
                Add(Tr.T("Delete file…"), () => _ = DeleteFileAsync(job));
                break;
            case TransferState.Failed:
                Add(job.NeedsAnalysis ? Tr.T("Retry analysis") : Tr.T("Retry"), () => RetryJob(job));
                if (!switchingEngine && Failure.EngineRecovery(job) is { ActionLabel: { } recovery, ActionId: { } id })
                    Add(recovery, () => _ = PerformAsync(job, id));
                Separator();
                Add(Tr.T("Copy diagnostics"), () => _ = CopyDiagnosticsAsync(job));
                if (Failure.CanRetryWithDiagnostics(job)) Add(Tr.T("Retry with diagnostics"), () => queue.Retry([job], diagnose: true));
                Separator();
                if (job.NeedsAnalysis) Add(Tr.T("Try direct file"), () => RetryAnalysis([job], asFile: true));
                else if (chooseQuality) Add(Tr.T("Choose quality…"), () => ChooseQuality(job));
                Add(Tr.T("Remove from list"), () => RemoveFromMenu(job));
                break;
            case TransferState.Cancelled:
                Add(Tr.T("Retry"), () => queue.Retry([job]));
                if (chooseQuality) Add(Tr.T("Choose quality…"), () => ChooseQuality(job));
                Add(Tr.T("Remove from list"), () => RemoveFromMenu(job));
                break;
        }
        return items;
    }

    private void RemoveFromMenu(Download job)
    {
        int index = rows.IndexOf(job);
        queue.Remove([job]);
        if (menuHadFocus && !rows.Contains(job)) FocusRow(index);
    }

    private void RetryJob(Download job)
    {
        if (job.NeedsAnalysis) RetryAnalysis([job]);
        else queue.Retry([job]);
    }

    private async void JobDiagnostics(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Download job }) await ShowDiagnosticsAsync(job);
    }

    private async void JobRecovery(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Download job } && Failure.EngineRecovery(job) is { ActionId: { } id })
            await PerformAsync(job, id);
    }

    /// <summary>The (i) sheet of a failed row: hint, privacy notice, selectable report and its actions.</summary>
    internal async Task ShowDiagnosticsAsync(Download job)
    {
        if (!job.IsFailed || closing) return;
        try
        {
            var hint = ErrorHints.For(job.Error) ?? ErrorHints.For(job.Diagnostics);
            var recovery = switchingEngine ? null : Failure.EngineRecovery(job);
            string report = DiagnosticReport.Build(job, AppVersion);
            string? action = await Modal(() => Prompts.Diagnostics(this, job.NeedsAnalysis ? Tr.T("Analysis error") : Tr.T("Download error"),
                report, hint, recovery, Failure.CanRetryWithDiagnostics(job)));
            if (session.Jobs.Contains(job)) await PerformAsync(job, action);
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // Carries out an action of the error sheet, the context menu or the row's recovery button.
    private async Task PerformAsync(Download job, string? action)
    {
        switch (action)
        {
            case Prompts.RetryWithDiagnostics: queue.Retry([job], diagnose: true); break;
            case ErrorHints.TryLatestFixes: await RecoverAsync(job, Preferences.NightlyChannel); break;
            case ErrorHints.RetryStable: await RecoverAsync(job, Preferences.StableChannel); break;
            case ErrorHints.OpenSettingsCookies: OpenSettings(SettingsSection.Cookies); break;
            case ErrorHints.ChooseFolder: await ChooseFolderAndRetryAsync(job); break;
            case ErrorHints.Retry: RetryJob(job); break;
        }
    }

    private async Task CopyDiagnosticsAsync(Download job)
    {
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(DiagnosticReport.Build(job, AppVersion));
            ShowNotice(Tr.T("Diagnostics copied to the clipboard. Full URLs, local paths, and cookie details are removed."));
        }
        catch (Exception error) { ShowNotice(Tr.T("Couldn't copy the diagnostics.") + " " + error.Message); }
    }

    /// <summary>
    /// Shows a finished file in Explorer (macOS "Show in Finder"); its folder when the file's path was
    /// never known, and a "File not found" choice when it is gone.
    /// </summary>
    internal void Reveal(Download job)
    {
        try
        {
            if (job.FilePath is not { } path) FileShell.Open(job.Folder);
            else if (!File.Exists(path)) _ = FileMissingAsync(job);
            else FileShell.Reveal(path);
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    private async Task FileMissingAsync(Download job)
    {
        string remove = Tr.T("Remove from list");
        if (await Modal(() => Prompts.Ask(this, Tr.T("File not found"),
                Tr.T("“{0}” is no longer on disk. It may have been moved or deleted.", job.Title), 0, Tr.T("OK"), remove))
            == remove)
            RemoveFromMenu(job);
    }

    private async Task DeleteFileAsync(Download job)
    {
        // As in "Cancel all", Enter keeps the file.
        string delete = Tr.T("Delete file");
        if (await Modal(() => Prompts.Ask(this, Tr.T("Delete “{0}” permanently?", job.Title),
                Tr.T("The file will be removed from disk, bypassing the Recycle Bin."), 0, Tr.T("Cancel"), delete)) != delete)
            return;
        try
        {
            if (job.FilePath is { } path && File.Exists(path)) File.Delete(path);
            RemoveFromMenu(job);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await Modal(() => Prompts.Ask(this, Tr.T("Couldn't delete"), error.Message, Tr.T("Close")));
        }
    }

    // ---- Analysis cards, Choose quality, Choose folder ----------------------------------------------

    // A failed analysis becomes (or updates) a card the user can retry, diagnose or remove.
    private void RecordAnalysisFailure(Uri url, Exception error, Download? card, string? channel)
    {
        var used = media.Resolve(channel ?? media.SelectedChannel, out _);
        bool update = card != null && session.Jobs.Contains(card);
        var job = update ? card! : new Download
        {
            Url = url, Title = url.AbsoluteUri, Folder = session.Folder, Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true
        };
        job.Error = error.Message;
        job.Engine = used.Channel;
        job.EngineVersion = used.Version;
        job.Diagnose = false;
        job.ExitCode = (error as ToolFailure)?.ExitCode;
        job.Diagnostics = error is ToolFailure failure
            ? DiagnosticReport.Bound(DiagnosticReport.Sanitize(failure.Output), DiagnosticReport.AttemptLimit) : null;
        if (update)
        {
            job.Notify();
            Refresh();
        }
        else queue.Add([job]);
    }

    /// <summary>
    /// Analyses failed links again (macOS "Retry analysis"); each card becomes the downloads chosen
    /// for it. <paramref name="asFile"/> skips the analysis and downloads the link as it is.
    /// </summary>
    private void RetryAnalysis(IReadOnlyList<Download> cards, string? channel = null, bool asFile = false)
    {
        if (!CanReview)
        {
            ShowNotice(Tr.T("Downbender is reviewing another link. Try again when it finishes."));
            return;
        }
        Download? first = null;
        intake = ReviewingAsync(async token =>
        {
            foreach (var card in cards)
            {
                token.ThrowIfCancellationRequested();
                if (!card.NeedsAnalysis || !session.Jobs.Contains(card)) continue;
                ShowNotice(Tr.T("Checking {0}…", card.Url.Host));
                var jobs = await ReviewAsync(card.Url, token, card, channel, asFile);
                token.ThrowIfCancellationRequested();
                if (jobs is not { Count: > 0 } || !session.Jobs.Contains(card)) continue;
                session.Folder = jobs[0].Folder;
                queue.Replace(card, Stamp(jobs));
                first ??= jobs[0];
            }
        }, () => { if (first != null) FocusJob(first); });
    }

    /// <summary>
    /// "Choose quality…": reads the link's formats again and gives the download the output chosen
    /// in the format sheet (preselected with its current one), then queues it.
    /// </summary>
    private void ChooseQuality(Download job)
    {
        if (!CanReview)
        {
            ShowNotice(Tr.T("Downbender is reviewing another link. Try again when it finishes."));
            return;
        }
        intake = ReviewingAsync(async token =>
        {
            ShowNotice(Tr.T("Checking {0}…", job.Url.Host));
            var probe = await media.InspectAsync(job.Url, false, token);
            token.ThrowIfCancellationRequested();
            var chosen = await Modal(() => Prompts.Review(this, probe, job.Folder, preferences: preferences, current: job.Format));
            if (chosen is [var pick, ..] && session.Jobs.Contains(job)
                && !queue.Reconfigure(job, pick.Format, pick.Folder != job.Folder ? pick.Folder : null))
                ShowNotice(Tr.T("The download changed while you were choosing. Try again once it is paused or finished."));
        }, () => FocusJob(job));
    }

    // The "Choose folder…" action of a disk or permission hint: a new folder, then the same download.
    private async Task ChooseFolderAndRetryAsync(Download job)
    {
        try
        {
            if (await Modal(() => Prompts.ChooseFolder(this)) is not string folder) return;
            session.Folder = folder;
            if (job.NeedsAnalysis) RetryAnalysis([job]);
            else queue.Reconfigure(job, folder: folder);
            Refresh();
        }
        catch (Exception error) { ShowNotice(error.Message); }
    }

    // ---- Engines: Try latest fixes, Retry with stable, Retry failed · Stable / Nightly ---------------

    // macOS retryableFailedItems: failed yt-dlp work (downloads and analyses), never direct files.
    private static bool IsRetryableFailure(Download job) => job.IsFailed && job.IsMedia && !job.Stopping;

    /// <summary>
    /// Selects <paramref name="channel"/> for new work, as macOS does when an engine is chosen for a
    /// retry, installing (or updating) the latest nightly first. Returns an error message, or null.
    /// </summary>
    private async Task<string?> SelectEngineAsync(string channel)
    {
        if (channel == Preferences.NightlyChannel)
        {
            if (engineUpdates is not { } engine) return Tr.T("Latest fixes need the yt-dlp updater, which this copy of Downbender doesn't have.");
            string installing = Tr.T("Installing latest fixes…");
            var progress = new Progress<double?>(fraction =>
            {
                if (switchingEngine && !closing)
                    ShowNotice(fraction is double value ? Tr.T("Installing latest fixes…  {0}%", (int)(value * 100)) : installing);
            });
            ShowNotice(installing);
            EngineUpdateResult result;
            try { result = await Task.Run(() => engine.InstallNightlyAsync(progress, updates.Token)); }
            catch (OperationCanceledException) { return Tr.T("Downbender is closing."); }
            // The plain notice or one with its progress ("Installing latest fixes…  40%").
            if (Message.Text?.StartsWith(installing, StringComparison.Ordinal) == true) Notice.IsVisible = false;
            // Offline with a nightly already installed: retry with that one.
            if (result.Status == EngineUpdateStatus.Failed && !engine.NightlyInstalled)
                return result.Error ?? Tr.T("The latest fixes could not be installed.");
        }
        if (preferences.EngineChannel != channel)
        {
            preferences.EngineChannel = channel;
            try { preferences.Save(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ShowNotice(Tr.T("Couldn't save the engine choice.") + " " + error.Message);
            }
        }
        return null;
    }

    // Retries one failed item with the other engine (row sparkles button, menu, error sheet).
    private async Task RecoverAsync(Download job, string channel)
    {
        if (switchingEngine || closing) return;
        switchingEngine = true;
        Refresh();
        string? error;
        try { error = await SelectEngineAsync(channel); }
        finally
        {
            switchingEngine = false;
            Refresh();
        }
        if (error != null)
        {
            await Modal(() => Prompts.Ask(this, Tr.T("Couldn't change download engine"), error, Tr.T("OK")));
            return;
        }
        if (!session.Jobs.Contains(job) || !job.IsFailed) return;
        if (job.NeedsAnalysis) RetryAnalysis([job], channel);
        else
        {
            media.UseEngineNextAttempt(job, channel);
            queue.Retry([job]);
        }
    }

    private async void RetryStableClicked(object? sender, RoutedEventArgs e) => await RetryFailedAsync(Preferences.StableChannel);
    private async void RetryNightlyClicked(object? sender, RoutedEventArgs e) => await RetryFailedAsync(Preferences.NightlyChannel);

    /// <summary>
    /// macOS "Retry failed · Stable / Nightly": selects (or installs) the engine first, then retries
    /// every failed yt-dlp download with it and analyses every failed link again.
    /// </summary>
    internal async Task RetryFailedAsync(string channel)
    {
        if (switchingEngine || !CanReview) return;
        var targets = session.Jobs.Where(IsRetryableFailure).ToList();
        if (targets.Count == 0) return;
        bool focused = RetryStable.IsKeyboardFocusWithin || RetryNightly.IsKeyboardFocusWithin;
        switchingEngine = true;
        Refresh();
        string? error;
        try { error = await SelectEngineAsync(channel); }
        finally
        {
            switchingEngine = false;
            Refresh();
        }
        if (error != null)
        {
            await Modal(() => Prompts.Ask(this, Tr.T("Couldn’t retry failed downloads"), error, Tr.T("OK")));
            return;
        }
        var downloads = targets.Where(j => !j.NeedsAnalysis && j.IsFailed && session.Jobs.Contains(j)).ToList();
        foreach (var job in downloads) media.UseEngineNextAttempt(job, channel);
        queue.Retry(downloads);
        var cards = targets.Where(j => j.NeedsAnalysis && session.Jobs.Contains(j)).ToList();
        if (cards.Count > 0) RetryAnalysis(cards, channel);
        // The batch buttons disappear with the failures; keep the keyboard in the list.
        if (focused && !RetryStable.IsEffectivelyVisible) FocusRow(0);
    }
}
