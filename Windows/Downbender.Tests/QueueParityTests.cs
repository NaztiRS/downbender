using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

// macOS parity of the queue: filters, reordering, analysis cards, diagnostics, the context menu,
// the chooser's preselection and wording, Paste and Download, Settings and the notice bar.
internal static partial class Tests
{
    private static async Task TestQueueParity()
    {
        try
        {
            TestParityFilters();
            await TestParityOrdering();
            await TestParityQueueActions();
            TestParityJobText();
            TestParityDiagnostics();
            TestParityLabels();
            TestParityWindowFilters();
            TestParityRowMenu();
            await TestParityDeleteFile();
            await TestParityErrorSheet();
            await TestParityKeyboardOrder();
            await TestParityAnalysisCard();
            await TestParityChooser();
            await TestParityPasteAndSettings();
            TestParityNotices();
        }
        finally
        {
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    private static Download ParityJob(string title, TransferState state, Format? format = null) => new()
    {
        Title = title, Folder = Root, Url = Links.Parse("https://www.example.org/watch?v=" + Uri.EscapeDataString(title)),
        Format = format ?? new(Output.Video, 1080), State = state
    };

    /// <summary>Waits forever per job until cancelled, or fails with the job's queued error.</summary>
    private sealed class ParityTransfer : ITransfer
    {
        public Dictionary<Guid, Exception> Failures { get; } = [];
        public List<Guid> Started { get; } = [];
        public async Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
        {
            Started.Add(job.Id);
            if (Failures.Remove(job.Id, out var failure)) throw failure;
            if (job.Title.StartsWith("done", StringComparison.Ordinal)) return Path.Combine(Root, job.Title + ".mp4");
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
        public void Discard(Download job) { }
    }

    private static void TestParityFilters()
    {
        var jobs = new[]
        {
            ParityJob("a", TransferState.Active), ParityJob("q", TransferState.Queued), ParityJob("p", TransferState.Paused),
            ParityJob("c", TransferState.Complete), ParityJob("f", TransferState.Failed), ParityJob("x", TransferState.Cancelled),
            new Download { Title = "card", Folder = Root, Url = Links.Parse("https://example.org/card"), Format = new(Output.Video),
                State = TransferState.Failed, NeedsAnalysis = true }
        };
        Check(jobs.Count(j => QueueFilter.Active.Matches(j)) == 2 && jobs.Count(j => QueueFilter.Paused.Matches(j)) == 1
            && jobs.Count(j => QueueFilter.Complete.Matches(j)) == 1 && jobs.Count(j => QueueFilter.Failed.Matches(j)) == 2,
            "Count running and waiting work as Active and failed links as Failed, as on macOS");
        Check(!Enum.GetValues<QueueFilter>().Any(f => f.Matches(jobs[5])), "A cancelled download matches no filter");
        Check(QueueFilters.Apply(jobs, []).Count() == jobs.Length
            && QueueFilters.Apply(jobs, [QueueFilter.Paused, QueueFilter.Complete]).Select(j => j.Title).SequenceEqual(["p", "c"]),
            "Show everything without filters and the union of the selected filters in queue order");
    }

    private static async Task TestParityOrdering()
    {
        var session = new Session { Folder = Root, Parallelism = 1 };
        var transfer = new ParityTransfer();
        var queue = new TransferQueue(session, transfer);
        var running = ParityJob("running", TransferState.Queued);
        var first = ParityJob("first", TransferState.Queued);
        var second = ParityJob("second", TransferState.Queued);
        queue.Add([running, first, second]);
        Check(running.IsActive && !queue.CanReorder(running) && queue.CanReorder(second), "Only waiting downloads can be reordered");
        Check(!queue.Move(running, 3) && session.Jobs[0] == running, "Refuse to move a running download");
        Check(queue.Move(second, 1) && session.Jobs.Select(j => j.Title).SequenceEqual(["running", "second", "first"]),
            "Move a waiting download with the macOS insertion-slot meaning");
        Check(!queue.Move(second, 1) && !queue.Move(second, 2), "Report a move that changes nothing");
        string path = Path.Combine(Root, "parity-order.json");
        session.Save(path);
        Check(Session.Load(path).Jobs.Select(j => j.Id).SequenceEqual(session.Jobs.Select(j => j.Id)), "Save the new order in queue.json");
        queue.Stop([running]);
        Check(await Until(() => second.IsActive) && first.State == TransferState.Queued,
            "The moved download is the next one to start");
        Check(queue.Step(first, -1) && session.Jobs.IndexOf(first) == 1 && queue.Step(first, 1) && session.Jobs[^1] == first,
            "Step a waiting download up and down from the keyboard");
        var paused = ParityJob("paused", TransferState.Paused);
        session.Jobs.Add(paused);
        Check(queue.Step(paused, -1) && session.Jobs.IndexOf(paused) == session.Jobs.Count - 2,
            "A paused download can change its turn too");
        await queue.ShutdownAsync();
    }

    private static async Task TestParityQueueActions()
    {
        var session = new Session { Folder = Root, Parallelism = 2 };
        var transfer = new ParityTransfer();
        var queue = new TransferQueue(session, transfer);
        var finished = new List<Download>();
        queue.Finished += finished.Add;
        var done = ParityJob("done-1", TransferState.Queued);
        var broken = ParityJob("broken", TransferState.Queued);
        transfer.Failures[broken.Id] = new ToolFailure("ERROR: [youtube] broken: Unsupported URL", 1,
            "WARNING: noise\nERROR: [youtube] broken: Unsupported URL https://www.youtube.com/watch?v=secret");
        queue.Add([done, broken]);
        Check(await Until(() => done.IsComplete && broken.IsFailed), "Run a download that completes and one that fails");
        Check(finished.Count == 2 && finished.Contains(done) && finished.Contains(broken), "Report finished and failed downloads");
        Check(broken.ExitCode == 1 && broken.Diagnostics?.Contains("WARNING: noise") == true
            && broken.Diagnostics.Contains("<url>") && !broken.Diagnostics.Contains("secret"),
            "Keep yt-dlp's whole error output, sanitized, for the diagnostics report");

        queue.Retry([broken], diagnose: true);
        Check(broken.Diagnose && broken.Diagnostics == null && broken.ExitCode == null, "Retry with diagnostics asks for detailed logging");
        Check(await Until(() => broken.IsActive), "The diagnostics retry starts");
        queue.Stop([broken], cancel: true);
        Check(await Until(() => broken.State == TransferState.Cancelled && !broken.Stopping), "Cancel the retry");
        Check(finished.Count == 2, "A cancelled download is not reported as finished");
        queue.Retry([broken]);
        Check(!broken.Diagnose, "A normal retry drops the request for detailed logging");
        queue.Stop([broken], cancel: true);
        await Until(() => !broken.Stopping);

        var card = new Download
        {
            Title = "https://example.org/card", Folder = Root, Url = Links.Parse("https://example.org/card"), Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true, Error = "ERROR: Unsupported URL"
        };
        queue.Add([card]);
        queue.Resume([card]);
        queue.Retry([card]);
        Check(card.IsFailed && !transfer.Started.Contains(card.Id), "Never start a download for a link whose analysis failed");

        var paused = ParityJob("paused", TransferState.Paused);
        session.Jobs.Add(paused);
        string other = Directory.CreateDirectory(Path.Combine(Root, "parity-other")).FullName;
        Check(queue.Reconfigure(paused, new(Output.Video, 720), other) && paused.Format.Height == 720 && paused.Folder == other
            && paused.Staging.StartsWith(other) && paused.State is TransferState.Queued or TransferState.Active,
            "Choose quality gives a paused download a new output and folder and queues it");
        Check(!queue.Reconfigure(done, new(Output.Video, 720)) && !queue.Reconfigure(card, new(Output.Video, 720)),
            "Never reconfigure a finished download or an analysis card");

        var replacements = new[] { ParityJob("entry-1", TransferState.Paused), ParityJob("entry-2", TransferState.Paused) };
        int index = session.Jobs.IndexOf(card);
        Check(queue.Replace(card, replacements) && !session.Jobs.Contains(card) && session.Jobs[index] == replacements[0]
            && session.Jobs[index + 1] == replacements[1], "A link analysed again becomes its downloads, in its place");

        queue.Stop(session.Jobs);
        await queue.Idle.WaitAsync(TimeSpan.FromSeconds(5));
        var cancelled = ParityJob("cancelled", TransferState.Cancelled);
        session.Jobs.Add(cancelled);
        queue.ClearFinished();
        Check(!session.Jobs.Contains(done) && !session.Jobs.Contains(broken) && !session.Jobs.Contains(cancelled)
            && session.Jobs.Contains(paused), "Clear finished removes completed, failed and cancelled downloads, as on macOS");
        await queue.ShutdownAsync();

        string path = Path.Combine(Root, "parity-fields.json");
        var saved = new Session { Accepted = true, Folder = Root };
        saved.Jobs.Add(new Download
        {
            Title = "kept", Folder = Root, Url = Links.Parse("https://example.org/kept"), Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true, Engine = "nightly", EngineVersion = "2026.12.13",
            DeliveredNote = "720p · MP4", DeliveredMismatch = true, Diagnose = true, Diagnostics = "log", ExitCode = 2
        });
        saved.Save(path);
        var restored = Session.Load(path).Jobs.Single();
        Check(restored is { NeedsAnalysis: true, Engine: "nightly", EngineVersion: "2026.12.13", DeliveredNote: "720p · MP4",
            DeliveredMismatch: true, Diagnose: true, Diagnostics: "log", ExitCode: 2 }, "Save analysis cards, engines and delivery notes");
    }

    private static void TestParityJobText()
    {
        var bot = ParityJob("bot", TransferState.Failed);
        bot.Error = "ERROR: [youtube] abc: Sign in to confirm you’re not a bot. Use --cookies-from-browser";
        Check(bot.Detail.StartsWith("Error: YouTube wants you to sign in") && bot.DetailTip == bot.Error,
            "Summarize a known failure with its hint and keep the full error in the tooltip");
        var raw = ParityJob("raw", TransferState.Failed);
        raw.Error = "WARNING: [youtube] slow\nERROR: [youtube] raw: Video unavailable";
        Check(raw.Detail == "Error: [youtube] raw: Video unavailable", "Show yt-dlp's ERROR line without repeating the prefix");
        var card = new Download
        {
            Title = "card", Folder = Root, Url = Links.Parse("https://example.org/card"), Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true, Error = "ERROR: Unsupported URL: https://example.org/card"
        };
        Check(card.Detail.StartsWith("Analysis error: ") && card.ActionLabel == "Retry analysis" && card.Chip == "",
            "An analysis card says so and offers Retry analysis");
        var done = ParityJob("done", TransferState.Complete);
        done.FilePath = Path.Combine(Root, "done.mp4");
        Check(done.Detail == "Done" && done.DetailTip == done.FilePath, "A finished row says Done and shows its path in the tooltip");
        done.DeliveredNote = "1080p · MP4";
        Check(done.Detail == "Done  ·  1080p · MP4" && !done.IsMismatch, "Show what was delivered");
        done.DeliveredNote = "Requested 1080p, got 720p · MP4";
        done.DeliveredMismatch = true;
        Check(done.Detail == "Requested 1080p, got 720p · MP4" && done.IsMismatch, "Flag a delivery that differs from the request");

        var extractor = ParityJob("extractor", TransferState.Failed);
        extractor.Error = "ERROR: [youtube] x: Unable to extract initial player response";
        extractor.Engine = Preferences.StableChannel;
        Check(extractor.RecoveryLabel == "Try latest fixes" && Failure.CanRetryWithDiagnostics(extractor),
            "Offer the latest fixes and a diagnostics retry for an extractor failure");
        extractor.Engine = Preferences.NightlyChannel;
        Check(extractor.RecoveryLabel == "Retry with stable", "Offer stable again after a nightly attempt");
        Check(bot.RecoveryLabel == null, "Point a sign-in failure at cookies instead of another engine");
        var file = ParityJob("file", TransferState.Failed, new(Output.File));
        file.Error = "example.org answered HTTP 500.";
        Check(file.RecoveryLabel == null && !Failure.CanRetryWithDiagnostics(file) && !Failure.CanRetryWithDiagnostics(card),
            "Engines and detailed logging do not apply to direct files or analysis cards");
        var synthesized = ParityJob("synth", TransferState.Failed);
        synthesized.Error = "No format selected";
        Check(!Failure.CanRetryWithDiagnostics(synthesized), "No diagnostics retry for failures Downbender made up");
    }

    private static void TestParityDiagnostics()
    {
        var job = ParityJob("Clip", TransferState.Failed, new(Output.Video, 2160, Subtitles: true));
        job.Engine = "nightly";
        job.EngineVersion = "2026.12.13";
        job.ExitCode = 1;
        job.Diagnose = true;
        job.Error = @"ERROR: unable to open for writing: C:\Users\Rey\Videos\Clip.mp4: Permission denied";
        job.Diagnostics = "[debug] Command-line config: ['--cookies-from-browser', 'chrome', 'https://www.example.org/watch?v=Clip']\n"
            + "Cookie: SID=abc123\nfetching https://www.example.org/watch?v=Clip&token=xyz\n"
            + @"[download] Destination: \\nas\share\Rey\Clip.mp4" + "\nauthorization: Bearer sk-secret\n" + job.Error;
        string report = DiagnosticReport.Build(job, "1.9.1", "Windows 11");
        Check(report.StartsWith("Downbender diagnostics\nApp: 1.9.1\nSystem: Windows 11\nOperation: Media download\nHost: example.org\n")
            && report.Contains("Engine: Nightly · 2026.12.13") && report.Contains("Output: Up to 2160p (4K) · MKV")
            && report.Contains("Subtitles: included") && report.Contains("Attempt 1 · detailed logging") && report.Contains("Exit code: 1"),
            "Describe the failed attempt like the macOS report");
        Check(!report.Contains("abc123") && !report.Contains("xyz") && !report.Contains("sk-secret") && !report.Contains("Rey")
            && !report.Contains("chrome'") && !report.Contains("https://") && report.Contains("<path>: Permission denied"),
            "Remove links, cookies, tokens and Windows paths but keep the reason after a path");
        var direct = ParityJob("file", TransferState.Failed, new(Output.File));
        direct.Error = "example.org answered HTTP 500.";
        string directReport = DiagnosticReport.Build(direct, "1.9.1", "Windows 11");
        Check(directReport.Contains("Operation: Direct download") && directReport.Contains("Engine: Native HTTP")
            && directReport.Contains("Output: Direct file") && !directReport.Contains("Subtitles:"), "Describe a direct download");
        var card = new Download
        {
            Title = "card", Folder = Root, Url = Links.Parse("https://example.org/card"), Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true, Error = "boom"
        };
        Check(DiagnosticReport.Build(card, "1", "w").Contains("Operation: Analysis\nHost: example.org\nEngine: yt-dlp · channel and version unknown\nOutput: Output not selected"),
            "Describe a failed analysis");
        string huge = string.Concat(Enumerable.Repeat("é line of output\n", 5000)) + "THE END";
        string bounded = DiagnosticReport.Bound(huge, 4096);
        Check(Encoding.UTF8.GetByteCount(bounded) <= 4096 && bounded.Contains("[… output truncated …]") && bounded.EndsWith("THE END"),
            "Bound long output and keep its end, where the error is");
        Check(Links.Extract("see <https://a.example/x>, then https://a.example/x and (http://b.example/y) or ftp://c file:///d")
            .Select(u => u.AbsoluteUri).SequenceEqual(["https://a.example/x", "http://b.example/y"]),
            "Find the web links in pasted text, once each, ignoring other words");
    }

    private static void TestParityLabels()
    {
        Check(FormatLabels.Option(new(Output.Video, 1080)) == "1080p · MP4" && FormatLabels.Option(new(Output.Video, 2160)) == "2160p (4K) · MKV"
            && FormatLabels.Option(new(Output.Video)) == "Maximum available · MKV" && FormatLabels.Option(new(Output.MP3)) == "Extract MP3"
            && FormatLabels.Option(new(Output.Video, 720), 3L << 20) == "720p · MP4 · ~3.0 MiB",
            "Word single-video outputs like the macOS format panel");
        Check(FormatLabels.Choice(new(Output.Video, 1080)) == "Up to 1080p · MP4" && FormatLabels.Choice(new(Output.Opus)) == "Extract Opus"
            && FormatLabels.ChoiceName(new(Output.M4A)) == "Extract audio as M4A", "Word playlist outputs as ceilings");
        Check(PlaylistEstimate.TotalBytes(new(Output.Video, 720), [60, null, 120], [60, null, 120]) == (long)(270 * 200_000.0)
            && PlaylistEstimate.TotalBytes(new(Output.MP3), [], [60]) == 0
            && PlaylistEstimate.TotalBytes(new(Output.Video, 1080), [null, null], [100, 300]) == (long)(200 * 2 * 350_000.0)
            && PlaylistEstimate.TotalBytes(new(Output.Video), [null], [null, double.NaN, -4]) == null,
            "Estimate a playlist from its durations, counting unknown ones as average, as on macOS");
    }

    private static Session ParitySession(params Download[] jobs)
    {
        var session = new Session { Accepted = true, Folder = Root };
        session.Jobs.AddRange(jobs);
        return session;
    }

    private static void TestParityWindowFilters()
    {
        var session = ParitySession(ParityJob("paused", TransferState.Paused), ParityJob("failed", TransferState.Failed, new(Output.File)),
            ParityJob("complete", TransferState.Complete), ParityJob("cancelled", TransferState.Cancelled, new(Output.File)));
        session.Jobs[1].Error = "example.org answered HTTP 500.";
        var window = Open(session);
        var list = Control<ListBox>(window, "Rows");
        var failed = Control<ToggleButton>(window, "FailedFilter");
        Check(Control<TextBlock>(window, "PausedCount").Text == "01" && Control<TextBlock>(window, "ActiveCount").Text == "00"
            && AutomationProperties.GetName(failed) == "Failed: 1", "Name each filter with its count");
        Check(!Control<Button>(window, "RetryStable").IsVisible, "Hide Retry failed when no yt-dlp work failed");
        failed.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(list.ItemCount == 1 && Control<Button>(window, "ResetFilters").IsVisible, "Filter the list and offer RESET");
        Control<ToggleButton>(window, "CompleteFilter").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(list.ItemCount == 2, "Show the union of two filters");
        Click(Control<Button>(window, "ResetFilters"));
        Dispatcher.UIThread.RunJobs();
        Check(list.ItemCount == 4 && failed.IsChecked == false && !Control<Button>(window, "ResetFilters").IsVisible,
            "RESET shows every download again");
        Control<ToggleButton>(window, "ActiveFilter").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(list.ItemCount == 0 && Control<StackPanel>(window, "FilteredEmpty").IsVisible && !Control<StackPanel>(window, "Empty").IsVisible,
            "Say when no download matches the filters");
        Click(Control<Button>(window, "ResetFiltersEmpty"));
        Dispatcher.UIThread.RunJobs();
        Check(list.ItemCount == 4 && !Control<StackPanel>(window, "FilteredEmpty").IsVisible, "Reset filters from the empty list");

        Check(Control<Button>(window, "Clear").IsEnabled, "Clear finished is available with only failed, cancelled and completed rows");
        Click(Control<Button>(window, "Clear"));
        Dispatcher.UIThread.RunJobs();
        Check(session.Jobs.Count == 1 && session.Jobs[0].IsPaused, "Clear finished removes failed downloads too");

        var address = Control<TextBox>(window, "Address");
        address.Text = "https://example.org/typed";
        Dispatcher.UIThread.RunJobs();
        var clear = Control<Button>(window, "ClearLink");
        Check(clear.IsEffectivelyVisible && AutomationProperties.GetName(clear) == "Clear link", "Offer Clear link while the box has text");
        Click(clear);
        Dispatcher.UIThread.RunJobs();
        Check(string.IsNullOrEmpty(address.Text) && !clear.IsEffectivelyVisible && address.IsFocused, "Clear link empties the box and keeps typing there");
        Close(window);
    }

    private static List<string> ParityMenu(MainWindow window, Download job) =>
        window.RowMenu(job).Select(c => c is MenuItem item ? (string)item.Header! : "-").ToList();

    private static void TestParityRowMenu()
    {
        var failed = ParityJob("failed", TransferState.Failed);
        failed.Error = "ERROR: [youtube] x: Unable to extract initial player response";
        failed.Engine = "stable";
        var card = new Download
        {
            Title = "card", Folder = Root, Url = Links.Parse("https://example.org/card"), Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true, Error = "ERROR: Unsupported URL", Engine = "stable"
        };
        var file = ParityJob("file", TransferState.Cancelled, new(Output.File));
        var paused = ParityJob("paused", TransferState.Paused);
        var complete = ParityJob("complete", TransferState.Complete);
        var window = Open(ParitySession(failed, card, file, paused, complete));
        Check(ParityMenu(window, complete).SequenceEqual(["Show in folder", "Remove from list", "Delete file…"]), "Menu of a finished download");
        Check(ParityMenu(window, failed).SequenceEqual(["Retry", "Try latest fixes", "-", "Copy diagnostics", "Retry with diagnostics", "-",
            "Choose quality…", "Remove from list"]), "Menu of a failed download");
        Check(ParityMenu(window, card).SequenceEqual(["Retry analysis", "Try latest fixes", "-", "Copy diagnostics", "-", "Try direct file",
            "Remove from list"]), "Menu of a failed analysis");
        Check(ParityMenu(window, file).SequenceEqual(["Retry", "Remove from list"]), "Menu of a cancelled direct file");
        Check(ParityMenu(window, paused).SequenceEqual(["Resume", "Cancel", "Choose quality…"]), "Menu of a paused video");
        var info = window.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b) == "Show error diagnostics: failed");
        var recovery = window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Try latest fixes: failed");
        Check(info.IsEffectivelyVisible && recovery.IsEffectivelyVisible, "Failed rows offer diagnostics and the latest fixes");
        var remove = (MenuItem)window.RowMenu(file).Last();
        remove.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Check(!window.Downloads.Contains(file), "Remove from list works from the menu");
        Close(window);
    }

    private static async Task TestParityDeleteFile()
    {
        string path = Path.Combine(Root, "parity-delete.mp4");
        File.WriteAllText(path, "video");
        var complete = ParityJob("Delete me", TransferState.Complete);
        complete.FilePath = path;
        var window = Open(ParitySession(complete));
        void Delete() => ((MenuItem)window.RowMenu(complete).Last()).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Delete();
        Dispatcher.UIThread.RunJobs();
        Check(DialogTitle(window) == "Delete “Delete me” permanently?", "Ask before deleting a downloaded file");
        window.OwnedWindows.Single().KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await Settle();
        Check(File.Exists(path) && window.Downloads.Contains(complete), "Enter keeps the file");
        Delete();
        Dispatcher.UIThread.RunJobs();
        Click(ButtonIn(window.OwnedWindows.Single(), "Delete file"));
        await Settle();
        Check(!File.Exists(path) && !window.Downloads.Contains(complete), "Delete the file and its row");
        Close(window);
    }

    private static async Task TestParityErrorSheet()
    {
        var job = ParityJob("Blocked", TransferState.Failed);
        job.Error = "ERROR: [youtube] abc: Sign in to confirm you’re not a bot. Use --cookies-from-browser";
        job.Engine = "stable";
        var window = Open(ParitySession(job));
        var detail = window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("detail"));
        Check(detail.Text!.StartsWith("Error: YouTube wants you to sign in"), "The row shows the short, friendly error");
        Click(window.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == "Show error diagnostics: Blocked"));
        await Settle();
        var sheet = window.OwnedWindows.Single();
        var texts = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        var report = sheet.GetVisualDescendants().OfType<TextBox>().Single();
        Check(AutomationProperties.GetName(sheet) == "Download error" && report.IsReadOnly && report.Text!.StartsWith("Downbender diagnostics")
            && texts.Any(t => t?.StartsWith("YouTube wants you to sign in") == true) && texts.Contains(DiagnosticReport.PrivacyNotice),
            "The sheet shows the hint, the privacy notice and the selectable report");
        var buttons = DialogButtons(window);
        Check(buttons.SequenceEqual(["Open Settings…", "Close", "Copy diagnostics", "Retry with diagnostics"]),
            "Offer Open Settings…, Copy diagnostics, Retry with diagnostics and Close");
        if (sheet.Clipboard is { } clipboard)
        {
            Click(ButtonIn(sheet, "Copy diagnostics"));
            await Settle();
            Check(await clipboard.TryGetTextAsync() is string copied && copied.StartsWith("Downbender diagnostics")
                && ButtonIn(sheet, "Diagnostics copied") != null, "Copy diagnostics puts the report on the clipboard");
        }
        Click(ButtonIn(sheet, "Retry with diagnostics"));
        await Settle();
        Check(window.OwnedWindows.Count == 0 && job.Diagnose, "Retry with diagnostics closes the sheet and asks for detailed logging");
        Close(window);
    }

    private static async Task TestParityKeyboardOrder()
    {
        var first = ParityJob("first", TransferState.Paused);
        var second = ParityJob("second", TransferState.Paused);
        var session = ParitySession(first, second);
        var window = Open(session);
        var resume = window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Resume" && b.DataContext == second);
        resume.Focus(NavigationMethod.Tab);
        window.KeyPress(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
        await Settle();
        var focused = window.FocusManager?.GetFocusedElement() as Control;
        Check(session.Jobs[0] == second && focused?.DataContext == second, "Alt+Up moves the focused download up and keeps it focused");
        var list = Control<ListBox>(window, "Rows");
        var top = list.ContainerFromIndex(0)!;
        Check(window.DropSlot(new Point(10, top.Bounds.Height / 4)) == 0 && window.DropSlot(new Point(10, 10_000)) == 2,
            "Find where a dragged row lands");
        Control<ToggleButton>(window, "PausedFilter").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<Button>().First(b => b.Content as string == "Resume" && b.DataContext == second)
            .Focus(NavigationMethod.Tab);
        window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
        await Settle();
        Check(session.Jobs[0] == second && NoticeText(window).Contains("Reset the filters"), "Explain that a filtered list keeps its order");
        Close(window);
    }

    private static async Task TestParityAnalysisCard()
    {
        // No yt-dlp in the test folder: the analysis fails at once, without the network.
        var session = ParitySession();
        var window = Open(session);
        var address = Control<TextBox>(window, "Address");
        address.Text = "https://example.org/watch?v=nothing";
        Click(Control<Button>(window, "Execute"));
        Check(await Until(() => session.Jobs.Count == 1), "A failed analysis leaves a card instead of a dialog");
        await Settle();
        var card = session.Jobs[0];
        Check(card is { NeedsAnalysis: true, IsFailed: true } && window.OwnedWindows.Count == 0 && string.IsNullOrEmpty(address.Text)
            && card.Engine == Preferences.StableChannel && Control<Button>(window, "RetryStable").IsVisible,
            "The card keeps the link, the engine used, and enables Retry failed");
        Check(ButtonIn(window, "Retry analysis") != null && DiagnosticReport.Build(card, "1").Contains("Operation: Analysis"),
            "The card offers Retry analysis and diagnostics");
        Click(ButtonIn(window, "Retry analysis"));
        Check(await Until(() => Control<Button>(window, "Execute").IsEnabled || address.IsEnabled), "Retry the analysis");
        await Until(() => !Control<Border>(window, "Notice").IsVisible || NoticeText(window).Length == 0, 3000);
        Check(session.Jobs.Count == 1 && session.Jobs[0] == card && card.IsFailed, "A retry that fails again updates the same card");
        Close(window);
    }

    private static async Task TestParityChooser()
    {
        var window = Open(ParitySession());
        var uri = Links.Parse("https://example.org/watch?v=one");
        var probe = new Probe("One video", [new(uri, "One video")],
            [new(Output.Video), new(Output.Video, 2160), new(Output.Video, 1080), new(Output.Video, 720), new(Output.MP3)], false, false);
        ComboBox Picker() => window.OwnedWindows.Single().GetVisualDescendants().OfType<ComboBox>().Single();
        Format Picked() => (Format)Picker().SelectedItem!.GetType().GetProperty("Format")!.GetValue(Picker().SelectedItem)!;
        List<string?> Texts() => window.OwnedWindows.Single().GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible)
            .Select(t => t.Text).ToList();

        var review = Prompts.Review(window, probe, Root);
        Dispatcher.UIThread.RunJobs();
        Check(Picked() == new Format(Output.Video, 1080) && Texts().Contains("CHOOSE OUTPUT")
            && Texts().Contains("Up to 1080p is saved as MP4. Higher resolutions are saved as MKV."),
            "Preselect the best video up to 1080p and explain MP4 and MKV");
        Check(Picker().SelectedItem!.ToString() == "1080p · MP4" && AutomationProperties.GetName(Picker()) == "Download output",
            "Label outputs with their container");
        var subtitles = window.OwnedWindows.Single().GetVisualDescendants().OfType<CheckBox>().Single();
        Check(subtitles.Content as string == "Add subtitles" && !subtitles.IsEnabled && Texts().Contains("No subtitles available"),
            "Show Add subtitles, unavailable without creator subtitles");
        Picker().SelectedIndex = 4;
        Dispatcher.UIThread.RunJobs();
        Check(!Texts().Contains("Up to 1080p is saved as MP4. Higher resolutions are saved as MKV."), "Audio has no MP4/MKV note");
        window.OwnedWindows.Single().Close();
        await review;

        var prefs = new Preferences { DefaultQuality = "v720" };
        review = Prompts.Review(window, probe with { Subtitles = true }, Root, preferences: prefs);
        Dispatcher.UIThread.RunJobs();
        subtitles = window.OwnedWindows.Single().GetVisualDescendants().OfType<CheckBox>().Single();
        Check(Picked() == new Format(Output.Video, 720) && subtitles.IsEnabled, "Preselect the default quality");
        subtitles.IsChecked = true;
        Click(ButtonIn(window.OwnedWindows.Single(), "Download"));
        var chosen = await review;
        Check(chosen is [{ Format: { Kind: Output.Video, Height: 720, Subtitles: true } }], "Download the chosen output with subtitles");

        review = Prompts.Review(window, probe, Root, preferences: prefs, current: new Format(Output.Video, 2160));
        Dispatcher.UIThread.RunJobs();
        Check(Picked() == new Format(Output.Video, 2160), "Choose quality preselects the download's current output");
        window.OwnedWindows.Single().Close();
        await review;

        var playlist = new Probe("Mix", [new(uri, "One"), new(Links.Parse("https://example.org/2"), "Two"), new(Links.Parse("https://example.org/3"), "Three")],
            [new(Output.Video), new(Output.Video, 2160), new(Output.Video, 1080), new(Output.Video, 720), new(Output.MP3)], true, true);
        review = Prompts.Review(window, playlist, Root);
        Dispatcher.UIThread.RunJobs();
        var dialog = window.OwnedWindows.Single();
        Check(Texts().Contains("DOWNLOAD PLAYLIST") && Texts().Contains("3 videos selected") && ButtonIn(dialog, "Download 3 videos") != null
            && Picker().SelectedItem!.ToString() == "Up to 1080p · MP4", "Introduce the playlist and default to up to 1080p");
        Check(Texts().Contains("Each video uses the closest available resolution at or below 1080p.")
            && Texts().Any(t => t?.StartsWith("MP4 output  ·  ") == true) && Texts().Contains("Embedded when a video has creator subtitles"),
            "Explain the playlist output, its size and its subtitles");
        var boxes = dialog.GetVisualDescendants().OfType<CheckBox>().Where(b => AutomationProperties.GetName(b)?.StartsWith("Video ") == true).ToList();
        Check(AutomationProperties.GetName(boxes[1]) == "Video 2 of 3, Two", "Name each playlist video with its position");
        boxes[1].IsChecked = false;
        Picker().SelectedIndex = 4;
        Dispatcher.UIThread.RunJobs();
        Check(Texts().Contains("2 of 3 videos selected") && ButtonIn(dialog, "Extract 2 audio files") != null
            && Texts().Contains("Not available for audio-only downloads"), "Count the selection and word audio extraction");
        Click(ButtonIn(dialog, "Extract 2 audio files"));
        chosen = await review;
        Check(chosen is { Count: 2 } && chosen.All(j => j.Format.Kind == Output.MP3), "Download the selected playlist videos");
        Close(window);
    }

    private static async Task TestParityPasteAndSettings()
    {
        var window = Open(ParitySession());
        Click(Control<Button>(window, "SettingsButton"));
        Dispatcher.UIThread.RunJobs();
        Check(window.OwnedWindows.OfType<SettingsWindow>().Count() == 1, "The gear opens Settings");
        window.KeyPress(Key.OemComma, RawInputModifiers.Control, PhysicalKey.Comma, ",");
        Dispatcher.UIThread.RunJobs();
        Check(window.OwnedWindows.OfType<SettingsWindow>().Count() == 1, "Ctrl+, brings Settings forward instead of opening another");
        foreach (var open in window.OwnedWindows.ToList()) open.Close();
        Dispatcher.UIThread.RunJobs();

        if (window.Clipboard is not { } clipboard)
        {
            Close(window);
            return;
        }
        var address = Control<TextBox>(window, "Address");
        await clipboard.SetTextAsync("not a link");
        window.KeyPress(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.V, "V");
        await Settle();
        Check(NoticeText(window) == "The clipboard doesn't contain a link." && window.OwnedWindows.Count == 0,
            "Paste and Download explains an empty clipboard");
        address.Text = "still typing";
        await clipboard.SetTextAsync("Look: https://example.org/clip.mp4 !");
        window.KeyPress(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.V, "V");
        await Settle();
        Check(DialogTitle(window) == "Choose how to save this link", "Ctrl+Shift+V reviews the copied link");
        window.OwnedWindows.Single().KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        await Settle();
        Check(address.Text == "still typing" && window.OwnedWindows.Count == 0, "Paste and Download leaves the typed text alone");
        Close(window);
    }

    private static void TestParityNotices()
    {
        var done = ParityJob("Finished clip", TransferState.Complete);
        var window = Open(ParitySession(done));
        bool acted = false;
        window.ShowNotice("Something happened", "Act", () => acted = true);
        var action = Control<Button>(window, "NoticeAction");
        Check(action.IsVisible && action.Content as string == "Act" && AutomationProperties.GetName(action) == "Act",
            "A notice can offer an action");
        Click(action);
        Check(acted && !Control<Border>(window, "Notice").IsVisible, "The action runs and hides the notice");
        window.ShowNotice("Plain");
        Check(!action.IsVisible, "A plain notice has no action button");
        Close(window);
    }
}
