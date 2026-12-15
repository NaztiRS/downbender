using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

// Headless renders of the windows that changed with the macOS parity work: the empty queue, the
// queue with its rail, actions bar and filters, a narrow window with the compact bar, the update
// banners, completion banner and notice, Settings, the browser extension dialog, the format and
// playlist choosers and the error sheet. Given a preview path, the runner saves each beside it
// (preview-empty.png, preview-queue.png, preview-narrow.png…) so the layout can be looked at.
internal static partial class Tests
{
    private static async Task TestRenders(string? preview)
    {
        try
        {
            RenderEmpty(preview);
            await RenderQueue(preview);
            await RenderReady(preview);
            await RenderDialogs(preview);
        }
        finally
        {
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    private static void Snapshot(Window window, string? preview, string name, string description)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        // The first capture can return the frame from before the latest changes, and a window shown
        // a moment ago may not have a frame yet; the next render ticks give it one.
        window.CaptureRenderedFrame()?.Dispose();
        var frame = window.CaptureRenderedFrame();
        for (int i = 0; i < 5 && frame == null; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            frame = window.CaptureRenderedFrame();
        }
        using var rendered = frame;
        Check(frame is { PixelSize.Width: > 300, PixelSize.Height: > 100 }, description);
        if (string.IsNullOrEmpty(preview)) return;
        string folder = Path.GetDirectoryName(Path.GetFullPath(preview))!;
        Directory.CreateDirectory(folder);
        frame!.Save(Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(preview)}-{name}.png"));
    }

    private static Download RenderJob(string title, TransferState state, Format format, double? percent = null, string detail = "")
    {
        var job = new Download
        {
            Title = title, Folder = Root, Url = Links.Parse("https://www.youtube.com/watch?v=" + Uri.EscapeDataString(title[..4])),
            Format = format, State = state
        };
        job.Progress = new(percent, detail);
        return job;
    }

    // An installed copy whose daily check found 1.10.0 with automatic updates off.
    private static async Task<AppUpdater> FoundUpdate()
    {
        var app = InstalledApp("render-update", new AppFeed { Version = "1.10.0" });
        await app.CheckAsync(download: false);
        return app;
    }

    // macOS emptyState: no sidebar, the animated mark and QUEUE_EMPTY / Nothing here yet.
    private static void RenderEmpty(string? preview)
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        Check(Control<StackPanel>(window, "Empty").IsVisible && !Control<Grid>(window, "QueueArea").IsVisible
            && !Control<Border>(window, "Rail").IsEffectivelyVisible && Control<Panel>(window, "Mark").Classes.Contains("playing"),
            "An empty queue shows the animated mark without the sidebar");
        Snapshot(window, preview, "empty", "Render the empty queue");
        window.Hide();
        Dispatcher.UIThread.RunJobs();
        Check(!Control<Panel>(window, "Mark").Classes.Contains("playing"), "The mark stops moving while the window is hidden");
        Close(window);
    }

    private static async Task RenderQueue(string? preview)
    {
        var session = new Session { Accepted = true, Folder = Root };
        var done = RenderJob("Sourdough at home: the complete guide", TransferState.Complete, new(Output.Video, 1080));
        done.FilePath = Path.Combine(Root, "Sourdough at home.mp4");
        done.DeliveredNote = "1080p · MP4";
        var lower = RenderJob("Night drive through Tokyo (4K walking tour, no talking)", TransferState.Complete, new(Output.Video, 1080));
        lower.FilePath = Path.Combine(Root, "Night drive.mp4");
        lower.DeliveredNote = "Requested 1080p, got 720p · MP4";
        lower.DeliveredMismatch = true;
        var failed = RenderJob("Live set — Boiler Room", TransferState.Failed, new(Output.Video, 1080));
        failed.Error = "ERROR: [youtube] k3l9: Unable to extract uploader id; please report this issue on GitHub";
        failed.Engine = Preferences.StableChannel;
        var card = new Download
        {
            Url = Links.Parse("https://vimeo.com/123456"), Title = "https://vimeo.com/123456", Folder = Root, Format = new(Output.Video),
            State = TransferState.Failed, NeedsAnalysis = true, Error = "ERROR: [vimeo] 123456: Sign in to confirm you're not a bot"
        };
        session.Jobs.AddRange([
            RenderJob("Building a cabin in the woods — full timelapse", TransferState.Active, new(Output.Video, 1080), 62,
                "62%  ·  8.31 MiB/s  ·  00:41"),
            RenderJob("Podcast episode 212: on craft", TransferState.Queued, new(Output.MP3)),
            RenderJob("Lecture 4 — Linear algebra", TransferState.Paused, new(Output.Video, 720), 30),
            done, lower, failed, card
        ]);
        var app = await FoundUpdate();
        var preferences = new Preferences();
        var window = new MainWindow(session, null, null, app, null, preferences);
        Opened.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        // The queue as on macOS, without the found update: rail, actions bar, header and rows.
        Click(Control<Button>(window, "LaterButton"));
        Dispatcher.UIThread.RunJobs();
        var rows = Control<ListBox>(window, "Rows");
        Check(Control<Border>(window, "Rail").IsEffectivelyVisible && !Control<Border>(window, "CompactBar").IsVisible
            && Control<Border>(window, "ActionsBar").IsVisible && Control<StackPanel>(window, "BatchLine").IsVisible
            && Control<StackPanel>(window, "CleanupLine").IsVisible && Control<Button>(window, "RetryStable").IsVisible
            && Control<TextBlock>(window, "Total").Text == "07" && Control<TextBlock>(window, "TotalLabel").Text == "jobs total"
            && !Control<Border>(window, "UpdateBar").IsVisible, "Show the summary rail and both lines of queue actions");
        var active = session.Jobs[0];
        Check(active is { StateLabel: "ACTIVE", SourceLabel: "YOUTUBE.COM / MEDIA", Chip: "1080p", StatusLine: "62% · 8.31 MiB/s · 00:41" }
            && session.Jobs[2].StatusLine == "Paused · 30%" && done.StatusLine == "Done · 1080p · MP4"
            && failed is { StateLabel: "FAILED", SourceLabel: "YOUTUBE.COM / MEDIA / STABLE", ShowsBar: false }
            && card is { StateLabel: "ANALYSIS_ERROR", Chip: "" } && rows.ItemCount == 7,
            "Describe each row as macOS does: state, source, chip and status line");
        Snapshot(window, preview, "queue", "Render the queue with the rail, the actions bar and rows in every state");

        // Under 780 px the rail gives way to the compact summary bar.
        window.Width = 700;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Check(!Control<Border>(window, "Rail").IsVisible && Control<Border>(window, "CompactBar").IsVisible
            && Control<TextBlock>(window, "CompactTotal").Text == "QUEUE 07" && Control<TextBlock>(window, "FailedChipText").Text == "FAILED 02",
            "Replace the rail with the compact summary bar in a narrow window");
        Control<Avalonia.Controls.Primitives.ToggleButton>(window, "PausedChip").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(rows.ItemCount == 1 && Control<Avalonia.Controls.Primitives.ToggleButton>(window, "PausedFilter").IsChecked == true
            && Control<Button>(window, "ResetFiltersCompact").IsVisible, "The compact filters and the rail share one selection");
        Snapshot(window, preview, "narrow", "Render a narrow window with the compact summary bar and a filter on");
        Click(Control<Button>(window, "ResetFiltersCompact"));
        window.Width = 990;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Check(rows.ItemCount == 7 && Control<Border>(window, "Rail").IsVisible && !Control<Border>(window, "CompactBar").IsVisible,
            "Bring the rail back when the window is wide again");

        await window.CheckAppAsync();
        var surfaces = new Surfaces(window, session, preferences, system: false);
        window.OnFinished(done);
        window.ShowNotice("New links were added to the box. Press Enter to review them.");
        Dispatcher.UIThread.RunJobs();
        Check(app.State == AppUpdater.Phase.Available && Control<Border>(window, "UpdateBar").IsVisible
            && Control<TextBlock>(window, "UpdateText").Text == "Downbender v1.10.0 is available" && surfaces.Banner?.IsVisible == true,
            "Show the completion banner, the found update and a notice together");
        Snapshot(window, preview, "queue-update", "Render the queue with the found update, the completion banner and a notice");

        Control<Avalonia.Controls.Primitives.ToggleButton>(window, "CompleteFilter").IsChecked = true;
        Control<Avalonia.Controls.Primitives.ToggleButton>(window, "FailedFilter").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(Control<ListBox>(window, "Rows").ItemCount == 4 && Control<Button>(window, "ResetFilters").IsVisible,
            "Filter the rendered queue to complete and failed items");
        Snapshot(window, preview, "queue-filtered", "Render the queue filtered to complete and failed items");
        surfaces.Dispose();
        Close(window);
    }

    // A downloaded update waiting for the restart, over a short queue (the macOS "Downbender was updated" banner).
    private static async Task RenderReady(string? preview)
    {
        var app = InstalledApp("render-ready", new AppFeed { Version = "1.10.0" });
        await app.DownloadAvailableAsync();
        var session = new Session { Accepted = true, Folder = Root };
        var job = RenderJob("Demo Video", TransferState.Active, new(Output.Video, 1080), 72, "72%  ·  23.47MiB/s  ·  00:18");
        session.Jobs.Add(job);
        var window = new MainWindow(session, null, null, app, null, new Preferences());
        Opened.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Check(Control<TextBlock>(window, "UpdateText").Text == "Downbender was updated" && Control<Button>(window, "RestartButton").IsVisible
            && !Control<StackPanel>(window, "CleanupLine").IsVisible && Control<StackPanel>(window, "BatchLine").IsVisible,
            "Offer the restart under the URL bar, with only the batch line of queue actions");
        Snapshot(window, preview, "update-ready", "Render the restart banner under the URL bar");
        Close(window);
    }

    private static async Task RenderDialogs(string? preview)
    {
        var session = new Session { Accepted = true, Folder = Root };
        var window = Open(session);
        var preferences = new Preferences { DefaultQuality = "v1080", CookiesBrowser = "firefox" };

        var settings = new SettingsWindow(preferences, session, null, null);
        settings.Show(window);
        Dispatcher.UIThread.RunJobs();
        Snapshot(settings, preview, "settings", "Render Settings");
        settings.Close();
        Dispatcher.UIThread.RunJobs();

        // With a yt-dlp engine: "Update yt-dlp" (formerly the window's Updates button) and its outcome.
        string engineRoot = Path.Combine(Root, "render-engine");
        var engineFeed = new EngineFeed();
        var engine = UpdaterEngine(UpdaterBundled(engineRoot, "2026.12.12"), engineRoot, engineFeed,
            new UpdaterClock { Now = DateTimeOffset.UtcNow });
        engineFeed.Publish("2026.12.12", UpdaterEngineZip("2026.12.12"));
        settings = new SettingsWindow(preferences, session, engine, null);
        settings.Show(window);
        Dispatcher.UIThread.RunJobs();
        settings.Reveal(SettingsSection.Engine);
        Click(settings.FindControl<Button>("UpdateEngine")!);
        Check(await Until(() => settings.FindControl<TextBlock>("EngineUpdateNote")!.Text == "yt-dlp 2026.12.12 is the latest version.")
            && settings.FindControl<TextBlock>("EngineChecked")!.Text!.StartsWith("Checked for updates today at"),
            "Update yt-dlp from Settings when nothing handles it in a window");
        settings.Reveal(SettingsSection.Engine);
        Dispatcher.UIThread.RunJobs();
        Snapshot(settings, preview, "settings-engine", "Render Settings scrolled to the download engine");
        settings.Close();
        Dispatcher.UIThread.RunJobs();

        var host = new FakeExtensionHost { Installed = [ExtensionBrowser.Chrome, ExtensionBrowser.Brave, ExtensionBrowser.Edge] };
        host.On.Add(ExtensionBrowser.Brave);
        var shown = BrowserExtensionDialog.ShowAsync(window, null, null, host);
        Check(await Until(() => window.OwnedWindows.Count == 1 && Texts(window.OwnedWindows[0]).Contains("Connected")),
            "Open the browser extension dialog on the connected browser");
        var dialog = window.OwnedWindows[0];
        Snapshot(dialog, preview, "extension", "Render the browser extension dialog for a connected browser");
        dialog.GetVisualDescendants().OfType<ComboBox>().Single().SelectedIndex = 0;
        await Settle();
        Snapshot(dialog, preview, "extension-install", "Render the browser extension dialog for a browser to install");
        dialog.Close();
        await shown;

        var url = Links.Parse("https://www.youtube.com/watch?v=k3l9");
        var video = new Probe("Building a cabin in the woods — full timelapse", [new(url, "Building a cabin", 754)],
            [new(Output.Video), new(Output.Video, 2160), new(Output.Video, 1080), new(Output.Video, 720), new(Output.MP3), new(Output.M4A), new(Output.Opus)],
            true, false)
        {
            SubtitleLanguages = ["de", "en", "es", "fr", "it", "ja", "pt"],
            Sizes = new Dictionary<Format, long>
            {
                [new(Output.Video, 2160)] = 1_900_000_000, [new(Output.Video, 1080)] = 312_000_000, [new(Output.Video, 720)] = 121_000_000
            }
        };
        var review = Prompts.Review(window, video, Root, preferences: preferences);
        Dispatcher.UIThread.RunJobs();
        dialog = window.OwnedWindows.Single();
        var labels = dialog.GetVisualDescendants().OfType<ComboBox>().Single().Items.Select(i => i?.ToString()).ToList();
        Check(labels.Contains("1080p · MP4 · ~297.5 MiB") && labels.Contains("Maximum available · MKV · ~1.77 GiB")
            && Texts(dialog).Contains("de, en, es, fr, it, ja, …"), "Show approximate sizes and subtitle languages in the chooser");
        Snapshot(dialog, preview, "chooser", "Render the format chooser");
        dialog.Close();
        await review;

        var playlist = new Probe("Weekend workshop", Enumerable.Range(1, 6)
                .Select(i => new Entry(Links.Parse($"https://www.youtube.com/watch?v=p{i}"), $"Part {i}: joinery basics and tools", 600 + i * 95))
                .ToList(), [.. new[] { 2160, 1440, 1080, 720, 480, 360 }.Select(h => new Format(Output.Video, h)), new(Output.MP3)], true, true);
        review = Prompts.Review(window, playlist, Root, preferences: preferences);
        Dispatcher.UIThread.RunJobs();
        dialog = window.OwnedWindows.Single();
        Check(Texts(dialog).Any(t => t.StartsWith("MP4 output  ·  estimated total ~"))
            && Texts(dialog).Contains("11:35"), "Estimate the playlist's size from the entries' durations");
        Snapshot(dialog, preview, "playlist", "Render the playlist chooser");
        dialog.Close();
        await review;

        var job = RenderJob("Live set — Boiler Room", TransferState.Failed, new(Output.Video, 1080));
        job.Error = "ERROR: [youtube] k3l9: Sign in to confirm you're not a bot. Use --cookies-from-browser for the authentication.";
        job.Engine = Preferences.StableChannel;
        var sheet = Prompts.Diagnostics(window, "Download error", DiagnosticReport.Build(job, "1.9.1"), ErrorHints.For(job.Error),
            Failure.EngineRecovery(job), true);
        Dispatcher.UIThread.RunJobs();
        Snapshot(window.OwnedWindows.Single(), preview, "diagnostics", "Render the error diagnostics sheet");
        window.OwnedWindows.Single().Close();
        await sheet;
        Close(window);
    }
}
