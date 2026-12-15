using Avalonia.Controls;
using Avalonia.Threading;
using Downbender;
using Downbender.Core;

// How the settings, queue and system pieces work together: one Preferences instance, each job's
// own name format, automatic updates, the chooser's sizes and languages, the tray's batch actions
// through the window, and the wording of links that wait in the box.
internal static partial class Tests
{
    private static async Task TestConnections()
    {
        try
        {
            TestJobNameFormat();
            TestProbeDetails();
            TestTrayThroughWindow();
            TestLinkSources();
            await TestDamagedSettingsNotice();
        }
        finally
        {
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    private static void TestJobNameFormat()
    {
        var preferences = new Preferences { NameTemplate = "%(title)s [%(id)s].%(ext)s", AutoUpdate = true };
        var app = new AppUpdater();
        var window = new MainWindow(new Session { Accepted = true, Folder = Root }, null, null, app, null, preferences);
        Check(app.AutoUpdate?.Invoke() == true && (preferences.AutoUpdate = false) == false && app.AutoUpdate() == false,
            "Automatic update checks follow the setting from the start, not only once Settings opened");
        var media = MediaOf(window);
        var own = RenderJob("Own format", TransferState.Queued, new(Output.Video, 720));
        own.NameTemplate = "%(uploader)s - %(title)s.%(ext)s";
        var legacy = RenderJob("Saved earlier", TransferState.Queued, new(Output.Video, 720));
        preferences.NameTemplate = "%(id)s.%(ext)s";
        string Template(Download job) => media.Arguments(job)[media.Arguments(job).IndexOf("-o") + 1];
        Check(Template(own).StartsWith("%(uploader)") && Template(own).Contains(" - %(title)") && Template(legacy).StartsWith("%(id)")
            && legacy.NameTemplate == "%(id)s.%(ext)s", "Keep each job's name format; an older job takes the current one once");
        preferences.NameTemplate = "%(title)s.%(ext)s";
        Check(Template(own).StartsWith("%(uploader)") && Template(legacy).StartsWith("%(id)"),
            "Changing the name format leaves queued and paused jobs alone");

        string path = Path.Combine(Root, "connect-queue.json");
        var session = new Session { Accepted = true, Folder = Root };
        var untitled = RenderJob("Untitled", TransferState.Paused, new(Output.Video, 720));
        untitled.NameTemplate = "%(id)s.%(ext)s";
        session.Jobs.AddRange([own, untitled]);
        session.Save(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"Title\":\"Untitled\"", "\"Title\":\"\""));
        var restored = Session.Load(path);
        Check(restored.Jobs[0].NameTemplate == own.NameTemplate && restored.Jobs[1] is { Title: "www.youtube.com", NameTemplate: "%(id)s.%(ext)s" },
            "Save each job's name format in the queue and restore it, also for an untitled entry");
        window.Close();
    }

    private static void TestProbeDetails()
    {
        var uri = Links.Parse("https://example.org/watch?v=one");
        const string json = """
            {"title":"Clip","duration":125.5,"subtitles":{"live_chat":[],"fr":[],"en":[],"de":[]},"formats":[
              {"format_id":"140","vcodec":"none","acodec":"mp4a.40.2","ext":"m4a","tbr":129,"filesize":2000000},
              {"format_id":"251","vcodec":"none","acodec":"opus","ext":"webm","tbr":140,"filesize":2100000},
              {"format_id":"137","height":1080,"vcodec":"avc1.640028","acodec":"none","ext":"mp4","tbr":4000,"filesize":60000000},
              {"format_id":"248","height":1080,"vcodec":"vp9","acodec":"none","ext":"webm","tbr":2600,"filesize":90000000},
              {"format_id":"22","height":720,"vcodec":"avc1.64001F","acodec":"mp4a.40.2","ext":"mp4","tbr":1500,"filesize_approx":30000000},
              {"format_id":"313","height":2160,"vcodec":"vp9","acodec":"none","ext":"webm","tbr":18000,"filesize":400000000},
              {"format_id":"401","height":1440,"vcodec":"av01","acodec":"none","ext":"mp4","tbr":9000}
            ]}
            """;
        var probe = Probe.Parse(uri, json);
        Check(probe.Subtitles && probe.SubtitleLanguages.SequenceEqual(["de", "en", "fr"]) && probe.Entries[0].Duration == 125.5,
            "Read the subtitle languages (without live chat) and the duration");
        Check(probe.ApproximateSize(new(Output.Video, 1080)) == 62_000_000 && probe.ApproximateSize(new(Output.Video, 720)) == 30_000_000
            && probe.ApproximateSize(new(Output.Video, 2160)) == 402_100_000 && probe.ApproximateSize(new(Output.Video, 1440)) == null
            && probe.ApproximateSize(new(Output.Video)) == 402_100_000 && probe.ApproximateSize(new(Output.MP3)) == null,
            "Estimate sizes as macOS: AVC1 with M4A up to 1080p, original codecs above, nothing when a size is missing");
        var flat = Probe.Parse(uri, """{"title":"List","entries":[{"url":"https://example.org/a","title":"A","duration":61},{"url":"https://example.org/b","title":"B"}]}""");
        Check(flat.Entries.Select(e => e.Duration).SequenceEqual([61.0, (double?)null]) && flat.SubtitleLanguages.Count == 0,
            "Keep each playlist entry's duration for the size estimate");
    }

    private static void TestTrayThroughWindow()
    {
        var session = new Session { Accepted = true, Folder = Root };
        var waiting = Stored("Waiting", TransferState.Queued);
        var done = Stored("Done", TransferState.Complete);
        var broken = Stored("Broken", TransferState.Failed);
        session.Jobs.AddRange([waiting, done, broken]);
        var window = Open(session);
        var preferences = new Preferences();
        var surfaces = new Surfaces(window, session, preferences, system: false);
        Check(surfaces.Tray.Entries.Any(e => e.Command == TrayCommand.PauseAll) && ((IQueueSurface)window).CanOffer,
            "Give the tray the window's batch actions");
        surfaces.Execute(TrayCommand.PauseAll, Guid.Empty);
        Check(waiting.IsPaused, "Pause all from the tray pauses the window's queue");
        surfaces.Execute(TrayCommand.ClearFinished, Guid.Empty);
        Check(session.Jobs.SequenceEqual([waiting]) && Control<ListBox>(window, "Rows").ItemCount == 1,
            "Clear finished from the tray removes finished and failed downloads");
        Click(Control<Button>(window, "CancelAll"));
        Dispatcher.UIThread.RunJobs();
        Check(!((IQueueSurface)window).CanOffer, "Offer nothing from the clipboard while a dialog is open");
        foreach (var dialog in window.OwnedWindows.ToList()) dialog.Close();
        Dispatcher.UIThread.RunJobs();
        surfaces.Dispose();
        Close(window);
    }

    private static void TestLinkSources()
    {
        var window = Open(new Session { Accepted = true, Folder = Root });
        var address = Control<TextBox>(window, "Address");
        address.Text = "https://example.org/typed";
        window.AcceptLink(new Uri("https://example.org/copied.mp4"), LinkSource.Clipboard);
        Dispatcher.UIThread.RunJobs();
        Check(NoticeText(window) == "New links were added to the box. Press Enter to review them."
            && address.Text!.EndsWith("https://example.org/copied.mp4"), "Word links from the clipboard neutrally, not as browser links");
        window.AcceptFromBrowser(new Uri("https://example.org/sent.mp4"));
        Dispatcher.UIThread.RunJobs();
        Check(NoticeText(window).EndsWith("Links from your browser were added to the box. Press Enter to review them."),
            "Keep the browser wording for links from the extension");
        address.Text = "";
        window.AcceptLink(new Uri("https://example.org/from-app.mp4"), LinkSource.DeepLink);
        Dispatcher.UIThread.RunJobs();
        Check(DialogTitle(window) == "Choose how to save this link" && window.RaiseDialogs,
            "Bring the review of a downbender:// link to the front, like a browser link");
        Close(window);
    }

    private static async Task TestDamagedSettingsNotice()
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "damaged-settings")).FullName, "settings.json");
        File.WriteAllText(path, "{ not json");
        var preferences = Preferences.Load(path);
        var window = new MainWindow(new Session { Accepted = true, Folder = Root }, null, preferences: preferences);
        Opened.Add(window);
        window.Show();
        await Settle();
        Check(NoticeText(window).StartsWith("The saved settings were damaged, so Downbender started with the default settings. A copy of the old settings is in ")
            && !preferences.WasDamaged && Preferences.Load(path) is { WasDamaged: false }, "Say once that damaged settings were reset, and replace the file");
        Close(window);
    }
}
