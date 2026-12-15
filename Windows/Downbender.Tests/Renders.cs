using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

// Headless renders of the windows that changed with the macOS parity work: the queue with its
// filters, completion banner, update bar and notice, Settings, the browser extension dialog, the
// format and playlist choosers and the error sheet. Given a preview path, the runner saves each
// beside it (preview-queue.png, preview-settings.png…) so the layout can be looked at.
internal static partial class Tests
{
    private static async Task TestRenders(string? preview)
    {
        try
        {
            await RenderQueue(preview);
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
        var surfaces = new Surfaces(window, session, preferences, system: false);
        window.OnFinished(done);
        window.ShowNotice("New links were added to the box. Press Enter to review them.");
        Dispatcher.UIThread.RunJobs();
        Check(app.State == AppUpdater.Phase.Available && Control<Border>(window, "UpdateBar").IsVisible
            && Control<TextBlock>(window, "UpdateText").Text == "Downbender v1.10.0 is available" && surfaces.Banner?.IsVisible == true,
            "Show the completion banner, the found update and a notice together");
        Snapshot(window, preview, "queue", "Render the queue with the banner, the update bar and a notice");

        Control<Avalonia.Controls.Primitives.ToggleButton>(window, "CompleteFilter").IsChecked = true;
        Control<Avalonia.Controls.Primitives.ToggleButton>(window, "FailedFilter").IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Check(Control<ListBox>(window, "Rows").ItemCount == 4 && Control<Button>(window, "ResetFilters").IsVisible,
            "Filter the rendered queue to complete and failed items");
        Snapshot(window, preview, "queue-filtered", "Render the queue filtered to complete and failed items");
        surfaces.Dispose();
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
