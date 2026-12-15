using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Downbender;
using Downbender.Core;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;

// Settings, preferences, name formats, cookies, error hints, engine channels, automatic retries
// and delivery notes (macOS parity). Registered from Program.Main with a single line.
internal static partial class Tests
{
    private static async Task TestSettings()
    {
        TestPreferencesFile();
        TestQualityResolution();
        TestNameTemplates();
        TestCookiesAndHints();
        TestMediaArguments();
        await TestNightlyEngine();
        await TestMediaRetries();
        await TestSettingsWindow();
        await TestAppUpdatePreference();
    }

    private static void TestPreferencesFile()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Root, "preferences")).FullName;
        string path = Path.Combine(folder, "settings.json");
        var defaults = Preferences.Load(path);
        Check(defaults is
            {
                DefaultQuality: Preferences.AskEveryTime, DownloadImmediately: false, NameTemplate: "%(title)s.%(ext)s",
                CookiesBrowser: null, EngineChannel: "stable", AutoUpdate: false, Notifications: true, Sounds: true,
                WatchClipboard: true, ShowTrayIcon: true, CloseToTray: true, WasDamaged: false
            } && !File.Exists(path), "Start from the macOS defaults without a settings file");
        Check(Preferences.DefaultPath.EndsWith(Path.Combine("Downbender", "settings.json")), "Keep settings beside the queue");

        var changed = new List<string?>();
        defaults.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        defaults.DefaultQuality = "v1080";
        defaults.DownloadImmediately = true;
        defaults.NameTemplate = "channel-title";
        defaults.CookiesBrowser = "FireFox";
        defaults.EngineChannel = "nightly";
        defaults.AutoUpdate = true;
        defaults.Sounds = false;
        defaults.CloseToTray = false;
        defaults.Save();
        Check(changed.Contains(nameof(Preferences.DefaultQuality)) && changed.Contains(nameof(Preferences.HasDefaultQuality))
            && changed.Contains(nameof(Preferences.CookiesBrowser)), "Raise PropertyChanged for every setting");
        var restored = Preferences.Load(path);
        Check(restored is
            {
                DefaultQuality: "v1080", DownloadImmediately: true, NameTemplate: "%(channel)s — %(title)s.%(ext)s",
                CookiesBrowser: "firefox", EngineChannel: "nightly", AutoUpdate: true, Sounds: false, CloseToTray: false,
                Notifications: true
            }, "Save and restore every setting");

        restored.DefaultQuality = "v99999999";
        restored.CookiesBrowser = "safari";
        restored.EngineChannel = "beta";
        restored.NameTemplate = "../%(title)s.%(ext)s";
        Check(restored is { DefaultQuality: "ask", CookiesBrowser: null, EngineChannel: "stable", NameTemplate: "%(title)s.%(ext)s" },
            "Refuse unknown qualities, browsers (Safari is macOS-only), channels and invalid templates");

        restored.NameTemplate = "%(title)s [%(uploader)s].%(ext)s";
        restored.NameTemplate = "%(title)s.%(ext)s";
        Check(restored.LastCustomNameTemplate == "%(title)s [%(uploader)s].%(ext)s",
            "Remember the last custom name format when switching to a preset");

        File.WriteAllText(path, "\uFEFF{\"DefaultQuality\":42,\"Sounds\":\"yes\",\"Notifications\":false,\"NameTemplate\":\"%(id)s.%(ext)s\"}");
        var partial = Preferences.Load(path);
        Check(partial is { DefaultQuality: "ask", Sounds: true, Notifications: false, NameTemplate: "%(id)s.%(ext)s", WasDamaged: false },
            "Keep valid values and default the wrong ones, even with a byte order mark");

        File.WriteAllText(path, "{ not json");
        var damaged = Preferences.Load(path);
        Check(damaged is { WasDamaged: true, Sounds: true } && damaged.DamagedCopy is { } copy && File.ReadAllText(copy) == "{ not json"
            && Path.GetFileName(copy).StartsWith("settings.corrupt-"), "Start from defaults after a damaged file and keep a copy");
        damaged.Save();
        Check(Preferences.Load(path) is { WasDamaged: false } && JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("EngineChannel").GetString() == "stable",
            "Replace a damaged file at the next save");
    }

    private static void TestQualityResolution()
    {
        Check(Preferences.QualityChoices.SequenceEqual(["ask", "vmax", "v2160", "v1440", "v1080", "v720", "v480", "v360", "mp3", "m4a", "opus"])
            && Preferences.QualityChoices.Select(Preferences.QualityLabel).SequenceEqual([
                "Ask every time", "Maximum available", "Up to 2160p (4K)", "Up to 1440p", "Up to 1080p", "Up to 720p",
                "Up to 480p", "Up to 360p", "Extract MP3", "Extract M4A", "Extract Opus"]),
            "Offer the macOS default-quality choices with their labels");
        Check(Preferences.ParseQuality("vmax") == new Format(Output.Video) && Preferences.ParseQuality("v720") == new Format(Output.Video, 720)
            && Preferences.ParseQuality("m4a") == new Format(Output.M4A) && Preferences.ParseQuality("ask") == null
            && Preferences.ParseQuality("v-1") == null && Preferences.QualityId(new Format(Output.Video, 1440)) == "v1440"
            && Preferences.QualityId(new Format(Output.File)) == null, "Map quality ids to formats and back");

        var uri = Links.Parse("https://example.org/watch?v=x");
        Probe Video(params int[] heights) => new("Clip", [new(uri, "Clip")],
            [new(Output.Video), .. heights.Select(h => new Format(Output.Video, h)), new(Output.MP3), new(Output.M4A), new(Output.Opus)], false, false);
        var probe = Video(2160, 1080, 720, 360);
        Check(Preferences.ClosestMatch(probe, new(Output.Video, 1080)) == new Format(Output.Video, 1080)
            && Preferences.ClosestMatch(probe, new(Output.Video, 1440)) == new Format(Output.Video, 1080)
            && Preferences.ClosestMatch(probe, new(Output.Video)) == new Format(Output.Video, 2160)
            && Preferences.ClosestMatch(Video(720), new(Output.Video, 480)) == null,
            "Pick the exact or tallest lower height, never above the ceiling");
        var audioOnly = new Probe("Song", [new(uri, "Song")], [new(Output.MP3), new(Output.M4A), new(Output.Opus)], false, false);
        Check(Preferences.ClosestMatch(audioOnly, new(Output.Video, 1080)) == new Format(Output.MP3)
            && Preferences.ClosestMatch(audioOnly, new(Output.Opus)) == new Format(Output.Opus)
            && Preferences.ClosestMatch(Video(), new(Output.Video, 720)) == new Format(Output.Video),
            "Fall back to MP3 without video and to Maximum without known heights");

        var preferences = new Preferences();
        Check(preferences.PreselectedFormat(probe) == new Format(Output.Video, 1080) && preferences.ImmediateFormat(probe) == null,
            "Preselect the best MP4 quality up to 1080p when asking every time");
        preferences.DefaultQuality = "v720";
        Check(preferences.PreselectedFormat(probe) == new Format(Output.Video, 720) && preferences.ImmediateFormat(probe) == null,
            "Preselect the default quality without skipping the chooser");
        preferences.DownloadImmediately = true;
        var playlist = probe with { Playlist = true };
        Check(preferences.ImmediateFormat(probe) == new Format(Output.Video, 720) && preferences.ImmediateFormat(playlist) == null
            && preferences.ImmediateFormat(Video(1080)) == null, "Download immediately only for a confirmed video with a match");
        preferences.DefaultQuality = "ask";
        Check(preferences.ImmediateFormat(probe) == null && !preferences.HasDefaultQuality, "Never skip the chooser while asking every time");
    }

    private static void TestNameTemplates()
    {
        Check(NameTemplates.Presets.Select(p => (p.Title, p.Template)).SequenceEqual([
                ("Title", "%(title)s.%(ext)s"), ("Channel — Title", "%(channel)s — %(title)s.%(ext)s"),
                ("Date — Title", "%(upload_date)s — %(title)s.%(ext)s"), ("Title [Identifier]", "%(title)s [%(id)s].%(ext)s")]),
            "Offer the macOS name formats");
        Check(NameTemplates.Presets.Select(p => NameTemplates.Example(p.Template)).SequenceEqual([
                "My video.mp4", "Example Channel — My video.mp4", "20260725 — My video.mp4", "My video [a1b2c3].mp4"]),
            "Preview each preset with the macOS sample");
        Check(NameTemplates.Example("100%% %(title)s.%(ext)s") == "100% My video.mp4"
            && NameTemplates.Example("%(title).20s.%(ext)s") == null
            && NameTemplates.PreviewText("%(title).20s.%(ext)s") == "Preview unavailable for this advanced format."
            && NameTemplates.PreviewText("nope") == "Fix the custom format to see an example.",
            "Preview escapes and refuse to guess advanced formatting");
        (string Template, string Message)[] invalid =
        [
            ("", "Enter a file name template."),
            ("-%(title)s.%(ext)s", "The file name cannot begin with “-”."),
            ("$HOME %(title)s.%(ext)s", "Home and environment-variable expansion are not allowed."),
            ("a/%(title)s.%(ext)s", "Use a file name only; folders and “:” are not allowed."),
            ("C:%(title)s.%(ext)s", "Use a file name only; folders and “:” are not allowed."),
            ("%(title)s?.%(ext)s", "Windows file names can't contain < > \" | ? or *."),
            ("%(title)s", "End the template with exactly one .%(ext)s."),
            ("%(title)s.%(ext)s.%(ext)s", "End the template with exactly one .%(ext)s."),
            ("video.%(ext)s", "Include a naming field such as %(title)s or %(id)s."),
            ("%(description)s.%(ext)s", "Use supported fields such as %(title)s, and write a literal % as %%."),
            ("%(title)*s.%(ext)s", "Use supported fields such as %(title)s, and write a literal % as %%."),
            ("100% %(title)s.%(ext)s", "Use supported fields such as %(title)s, and write a literal % as %%."),
            (new string('a', 200) + "%(title)s.%(ext)s", "Keep the template under 200 characters."),
        ];
        Check(invalid.All(x => NameTemplates.ValidationMessage(x.Template) == x.Message && NameTemplates.Normalize(x.Template) == null),
            "Explain invalid name formats with the macOS messages");
        Check(NameTemplates.ValidationMessage("  %(height)03d %(title).50s.%(ext)s ") == null
            && NameTemplates.Normalize(" %(id)s.%(ext)s ") == "%(id)s.%(ext)s" && NameTemplates.OutputTemplate("bad") == "%(title)s.%(ext)s",
            "Accept printf formatting, trim, and never pass an invalid template to yt-dlp");

        Check(NameTemplates.Bounded(null, 150, new string('a', 300)) == "%(title).100s.%(ext)s"
            && NameTemplates.Bounded("%(title)s [%(id)s].%(ext)s", 150, "Short") == "%(title).100s [%(id).32s].%(ext)s",
            "Keep the usual 100-character title limit");
        string bounded = NameTemplates.Bounded("%(channel)s — %(title)s.%(ext)s", 60, new string('t', 300));
        Check(bounded.StartsWith("%(channel).") && bounded.Contains("%(title).") && !bounded.Contains("%(title)s"),
            "Bound every free-text field when the folder leaves little room");
        bool tooDeep;
        try { NameTemplates.Bounded("%(channel)s — %(title)s.%(ext)s", 20, "x"); tooDeep = false; }
        catch (IOException error) { tooDeep = error.Message.Contains("shorter path"); }
        Check(tooDeep, "Explain a folder too deep for the name format");
        Check(NameTemplates.Bounded(null, 40, string.Concat(Enumerable.Repeat("😀", 50))) == "%(title).20s.%(ext)s",
            "Count emoji as two path characters");

        var job = new Download { Title = new string('x', 300), Folder = Root, Url = Links.Parse("https://example.org/v"), Format = new(Output.MP3) };
        var media = new MediaClient(Root, null, new Preferences { NameTemplate = "%(uploader)s - %(title)s.%(ext)s" });
        var args = media.Arguments(job);
        string output = args[args.IndexOf("-o") + 1];
        Check(output.StartsWith("%(uploader).") && output.EndsWith(".%(ext)s") && args.Contains("--windows-filenames"),
            "Name downloads with the chosen format, bounded and Windows-safe");
        media.TemplateFor = _ => "%(id)s.%(ext)s";
        args = media.Arguments(job);
        Check(args[args.IndexOf("-o") + 1] == "%(id).32s.%(ext)s", "Use a job's own captured name format when given");
    }

    private static void TestCookiesAndHints()
    {
        Check(Cookies.For(DesktopSystem.Windows).Select(b => b.Id).SequenceEqual(["firefox", "chrome", "edge", "brave", "opera", "vivaldi", "chromium"])
            && Cookies.For(DesktopSystem.Windows)[0].Support == CookieSupport.Works && Cookies.Find("CHROME", DesktopSystem.Windows)!.Support == CookieSupport.Blocked
            && Cookies.Find("safari", DesktopSystem.Windows) == null, "List the Windows cookie browsers, Firefox first and no Safari");
        Check(Cookies.Find("firefox", DesktopSystem.Windows)!.Warning == null && Cookies.Find("chrome", DesktopSystem.Windows)!.Warning!.Contains("app-bound encryption")
            && Cookies.Find("edge", DesktopSystem.Windows)!.Warning!.Contains("Close Microsoft Edge completely")
            && Cookies.Find("vivaldi", DesktopSystem.Windows)!.Warning!.StartsWith("Close Vivaldi completely"), "Warn about each browser that needs care");
        Check(Cookies.Arguments("firefox").SequenceEqual(["--cookies-from-browser", "firefox"]) && Cookies.Arguments(null).Length == 0
            && Cookies.Arguments("netscape").Length == 0, "Pass only known browsers to yt-dlp");
        var installed = Cookies.Installed(path => path.Contains("Mozilla") || path.Contains(@"Microsoft\Edge"), DesktopSystem.Windows);
        Check(installed.Select(b => b.Id).SequenceEqual(["firefox", "edge"]), "Offer only browsers with a profile folder");

        Check(ErrorHints.For("ERROR: [youtube] abc: Sign in to confirm you’re not a bot. Use --cookies-from-browser") is
            { ActionId: ErrorHints.OpenSettingsCookies, ActionLabel: "Open Settings…" } hint
            && hint.Detail == "YouTube wants you to sign in. Pick your browser under “Browser cookies”, then try again.",
            "Suggest browser cookies for YouTube's sign-in gate");
        Check(ErrorHints.For("ERROR: Could not copy Chrome cookie database. See  https://github.com/yt-dlp/yt-dlp/issues/7271  for more info")
                is { Title: "Close your browser first", ActionId: ErrorHints.Retry }
            && ErrorHints.For("ERROR: Failed to decrypt with DPAPI. See  https://github.com/yt-dlp/yt-dlp/issues/10927  for more info")
                is { ActionId: ErrorHints.OpenSettingsCookies } dpapi && dpapi.Detail.Contains("Firefox")
            && ErrorHints.For("ERROR: could not find firefox cookies database in \"C:\\x\"") is { ActionId: ErrorHints.OpenSettingsCookies },
            "Explain locked, encrypted and missing browser cookies");
        Check(ErrorHints.For("ERROR: Unable to download webpage: <urlopen error [Errno 11001] getaddrinfo failed>") is { Title: "Network problem" }
            && ErrorHints.For("[Errno 28] No space left on device") is { ActionId: ErrorHints.ChooseFolder }
            && ErrorHints.For("The download folder's path is too long. Choose a folder with a shorter path.") is { ActionId: ErrorHints.ChooseFolder }
            && ErrorHints.For("ERROR: Unsupported URL: https://example.org") == null,
            "Recognise network and folder problems, and leave unknown errors alone");
        const string extractor = "ERROR: [youtube] abc: Unable to extract initial player response";
        Check(ErrorHints.EngineRecovery(extractor, "stable") is { ActionId: ErrorHints.TryLatestFixes, ActionLabel: "Try latest fixes" }
            && ErrorHints.EngineRecovery(extractor, "nightly") is { ActionId: ErrorHints.RetryStable, ActionLabel: "Retry with stable" }
            && ErrorHints.EngineRecovery("ERROR: unable to download video data: HTTP Error 403: Forbidden", "stable") == null
            && ErrorHints.EngineRecovery("Sign in to confirm you're not a bot", "stable") == null
            && ErrorHints.EngineRecovery("No space left on device", "stable") == null,
            "Offer latest fixes only for site breakage, and stable after a nightly failure");
        Check(ErrorHints.IsTransient("HTTP Error 403: Forbidden") && ErrorHints.IsTransient("[WinError 10054] An existing connection was forcibly closed")
            && ErrorHints.IsTransient("Read timed out.") && !ErrorHints.IsTransient("Unsupported URL"), "Classify transient failures as macOS does");
    }

    private static void TestMediaArguments()
    {
        var job = new Download { Title = "Clip", Folder = Root, Url = Links.Parse("https://example.org/watch"), Format = new(Output.Video, 1080) };
        var preferences = new Preferences { CookiesBrowser = "firefox" };
        var media = new MediaClient(Root, null, preferences);
        var args = media.Arguments(job);
        Check(args[args.IndexOf("--cookies-from-browser") + 1] == "firefox" && args.Contains("after_move:DBINFO|%(height)s|%(width)s|%(ext)s")
            && args[args.IndexOf("--merge-output-format") + 1] == "mp4" && !args.Contains("--verbose") && !args.Contains("youtube:player_client=tv"),
            "Pass the browser cookies and ask yt-dlp what it delivered");
        args = media.Arguments(job, new MediaClient.Attempt(TvClient: true, SavedAsMkv: true, Verbose: true));
        Check(args.Contains("youtube:player_client=tv") && args[args.IndexOf("--merge-output-format") + 1] == "mkv"
            && args.Contains("--remux-video") && args.Contains("--verbose") && !args.Any(a => a.Contains("avc1")),
            "Escalate to the TV client, keep original codecs in MKV and log in detail when asked");
        preferences.CookiesBrowser = null;
        Check(!media.Arguments(job).Contains("--cookies-from-browser"), "Apply a cookies change to the very next process");
        Check(MediaClient.ConvertedExtensions(new(Output.Video, 720), savedAsMkv: true).SequenceEqual([".mkv"]),
            "Protect an MKV fallback remux like any other conversion");

        Check(DeliveryNote.Parse(new(Output.Video, 1080), "DBINFO|1080|1920|mp4") is { Text: "1080p · MP4", Mismatch: false }
            && DeliveryNote.Parse(new(Output.Video, 1080), "DBINFO|720|1280|mp4") is { Text: "Requested 1080p, got 720p · MP4", Mismatch: true }
            && DeliveryNote.Parse(new(Output.Video), "DBINFO|2160|3840|mkv") is { Text: "2160p · MKV", Mismatch: false }
            && DeliveryNote.Parse(new(Output.Video, 720), "DBINFO|720|1280|mkv", savedAsMkv: true) is { Text: "MP4 unavailable; saved as MKV · 720p", Mismatch: true }
            && DeliveryNote.Parse(new(Output.Video, 480), "DBINFO|NA|NA|NA") is { Text: "MP4", Height: null }
            && DeliveryNote.Parse(new(Output.MP3), "DBINFO|NA|NA|mp3") is { Text: null, Container: "MP3" }
            && DeliveryNote.Parse(new(Output.MP3), "DBPATH x") == null,
            "Describe the delivered quality as macOS does");
    }

    // ---- Nightly engine ----------------------------------------------------------------------

    /// <summary>Serves releases of both yt-dlp repositories the way GitHub does.</summary>
    private sealed class ChannelFeed : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = [];
        public string StableRelease = "{}", NightlyRelease = "{}";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public List<string> Requests { get; } = [];

        public void Publish(bool nightly, string tag, byte[] archive, bool prerelease = false, bool badChecksum = false)
        {
            string base_ = nightly ? EngineUpdater.NightlyDownloadBase : EngineUpdater.DownloadBase;
            string hash = Convert.ToHexStringLower(SHA256.HashData(archive));
            Files[base_ + tag + "/yt-dlp_win.zip"] = archive;
            Files[base_ + tag + "/SHA2-256SUMS"] = Encoding.UTF8.GetBytes($"{(badChecksum ? new string('0', 64) : hash)}  yt-dlp_win.zip\n");
            string release = JsonSerializer.Serialize(new
            {
                tag_name = tag, prerelease, draft = false,
                assets = new[] { new { name = "SHA2-256SUMS" }, new { name = "yt-dlp_win.zip" } }
            });
            if (nightly) NightlyRelease = release;
            else StableRelease = release;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            if (url == EngineUpdater.ReleaseApi || url == EngineUpdater.NightlyReleaseApi)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(url == EngineUpdater.ReleaseApi ? StableRelease : NightlyRelease)
                });
            return Task.FromResult(Files.TryGetValue(url, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static async Task TestNightlyEngine()
    {
        var feed = new ChannelFeed();
        string root = Path.Combine(Root, "engine-nightly");
        string bundled = UpdaterBundled(root, "2026.12.12");
        var engine = new EngineUpdater(bundled, root, new HttpClient(feed), UpdaterFakeVersion, new UpdaterClock(), Architecture.X64);
        Check(!engine.NightlyInstalled && engine.NightlyExecutablePath == null && engine.ExecutablePathFor("nightly") == bundled
            && await engine.ValidateNightlyAsync() == null, "Fall back to stable while no nightly is installed");

        feed.Publish(nightly: true, "2026.12.14.235905", UpdaterEngineZip("2026.12.14.235905"), prerelease: true);
        var progress = new UpdaterProgress();
        var result = await engine.InstallNightlyAsync(progress);
        string? nightly = engine.NightlyExecutablePath;
        Check(result is { Status: EngineUpdateStatus.Updated, ActiveVersion: "2026.12.14.235905" } && nightly != null
            && engine.ExecutablePathFor("nightly") == nightly && engine.ExecutablePath == bundled && !engine.UsesUpdatedEngine
            && engine.NightlyVersion == "2026.12.14.235905" && progress.Values.Count > 0,
            "Install the latest nightly beside the stable engine without replacing it");
        Check(feed.Requests.Contains(EngineUpdater.NightlyReleaseApi)
            && feed.Requests.Contains(EngineUpdater.NightlyDownloadBase + "2026.12.14.235905/SHA2-256SUMS")
            && !feed.Requests.Contains(EngineUpdater.ReleaseApi), "Download nightly from the official nightly builds with its checksums");
        Check(await engine.ValidateNightlyAsync() == "2026.12.14.235905", "Prove the installed nightly runs");
        Check((await engine.InstallNightlyAsync()).Status == EngineUpdateStatus.UpToDate, "Report a nightly that is already the latest");

        feed.Publish(nightly: true, "2026.12.15.010101", UpdaterEngineZip("2026.12.15.010101"), badChecksum: true);
        result = await engine.InstallNightlyAsync();
        Check(result is { Status: EngineUpdateStatus.Failed, ActiveVersion: "2026.12.14.235905" } && result.Error!.Contains("integrity")
            && engine.NightlyExecutablePath == nightly, "Keep the previous nightly when a download fails verification");

        feed.Publish(nightly: false, "2026.12.20", UpdaterEngineZip("2026.12.20"));
        Check((await engine.CheckAndUpdateAsync(manual: true)).Status == EngineUpdateStatus.Updated
            && engine.UsesUpdatedEngine && engine.NightlyExecutablePath == nightly && File.Exists(nightly),
            "Update stable without removing the installed nightly");
        var reopened = new EngineUpdater(bundled, root, new HttpClient(feed), UpdaterFakeVersion, new UpdaterClock(), Architecture.X64);
        Check(reopened.NightlyExecutablePath == nightly && reopened.NightlyVersion == "2026.12.14.235905", "Remember the nightly after a restart");

        var media = new MediaClient(Root, engine, new Preferences { EngineChannel = "nightly" });
        Check(media.Resolve(media.SelectedChannel, out string path) == new EngineInfo("nightly", "2026.12.14.235905") && path == nightly
            && media.Resolve("stable", out string stable) == new EngineInfo("stable", "2026.12.20") && stable == engine.ExecutablePath,
            "Start each process from the selected channel's engine");
    }

    // ---- Automatic retries with a scripted yt-dlp ----------------------------------------------

    private static async Task TestMediaRetries()
    {
        // The fake yt-dlp is a shell script, so this runs where scripts are executable.
        if (OperatingSystem.IsWindows()) return;
        string tools = Directory.CreateDirectory(Path.Combine(Root, "retry-tools")).FullName;
        string script = Path.Combine(tools, "yt-dlp"), log = Path.Combine(tools, "calls.log"), plan = Path.Combine(tools, "plan");
        // Each line of the plan is one invocation: "fail <message>", "warnfail <message>" (after a
        // 403 warning), "stall", "probe" or "ok".
        File.WriteAllText(script, """
            #!/bin/sh
            dir=$(dirname "$0")
            echo "$*" >> "$dir/calls.log"
            n=$(wc -l < "$dir/calls.log" | tr -d ' ')
            step=$(sed -n "${n}p" "$dir/plan")
            case "$step" in
              fail*) echo "WARNING: something first" >&2; echo "ERROR: ${step#fail }" >&2; exit 1;;
              warnfail*) echo "WARNING: [youtube] abc: Unable to download format 18: HTTP Error 403: Forbidden" >&2
                echo "ERROR: ${step#warnfail }" >&2; exit 1;;
              stall) sleep 5; exit 0;;
              probe) echo '{"title":"Clip","formats":[{"height":720,"vcodec":"avc1","acodec":"none"}]}'; exit 0;;
              ok)
                staging=""; prev=""
                for a in "$@"; do if [ "$prev" = "-P" ]; then staging="$a"; fi; prev="$a"; done
                echo data > "$staging/Clip.mp4"
                echo "DBPATH $staging/Clip.mp4"
                echo "DBINFO|720|1280|mp4"
                exit 0;;
            esac
            exit 3
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var media = new MediaClient(tools, null, new Preferences())
        {
            AnalysisRetryDelay = TimeSpan.Zero, DownloadRetryDelay = TimeSpan.Zero, StallTimeout = TimeSpan.FromMilliseconds(600)
        };
        var uri = Links.Parse("https://www.youtube.com/watch?v=abc");
        void Plan(params string[] steps)
        {
            File.WriteAllText(plan, string.Join("\n", steps) + "\n");
            File.Delete(log);
        }
        string[] Calls() => File.ReadAllLines(log);
        Download NewJob()
        {
            var job = new Download
            {
                Title = "Clip", Folder = Directory.CreateDirectory(Path.Combine(Root, "retry-out")).FullName, Url = uri,
                Format = new(Output.Video, 1080)
            };
            Directory.CreateDirectory(job.Staging);
            return job;
        }
        var quiet = new Progress<TransferProgress>(_ => { });

        Plan("fail Unable to download webpage: HTTP Error 403: Forbidden", "probe");
        var probe = await media.InspectAsync(uri, false, default);
        Check(probe.Title == "Clip" && Calls().Length == 2, "Retry a transient analysis failure silently");

        Plan("fail Unsupported URL: https://example.org", "probe");
        try
        {
            await media.InspectAsync(uri, false, default);
            throw new Exception("Retried a permanent analysis failure.");
        }
        catch (ToolFailure failure)
        {
            Check(Calls().Length == 1 && failure.Message == "ERROR: Unsupported URL: https://example.org"
                && failure.Output.Contains("WARNING: something first") && failure.ExitCode == 1,
                "Report a permanent analysis failure at once with yt-dlp's whole output");
        }

        Plan("fail unable to download video data: HTTP Error 403: Forbidden", "fail [Errno 11001] getaddrinfo failed", "ok");
        var job = NewJob();
        string delivered = await media.DownloadAsync(job, quiet, default);
        var calls = Calls();
        Check(File.Exists(delivered) && calls.Length == 3 && !calls[0].Contains("player_client=tv") && !calls[1].Contains("player_client=tv")
            && calls[2].Contains("youtube:player_client=tv"), "Retry 403s and DNS failures, escalating to the TV client last");
        Check(job is { Engine: "stable", DeliveredNote: "Requested 1080p, got 720p · MP4", DeliveredMismatch: true }
            && media.DeliveryFor(job) is { Height: 720 }, "Record the engine and what was really delivered");

        Plan("fail Requested format is not available. Use --list-formats", "ok");
        job = NewJob();
        await media.DownloadAsync(job, quiet, default);
        calls = Calls();
        Check(calls.Length == 2 && calls[0].Contains("--merge-output-format mp4") && calls[1].Contains("--merge-output-format mkv")
            && job.DeliveredNote == "MP4 unavailable; saved as MKV · 720p", "Fall back to MKV when the site has no MP4 at that height");

        Plan("stall", "ok");
        job = NewJob();
        await media.DownloadAsync(job, quiet, default);
        Check(Calls().Length == 2, "Restart a download that stalls");

        Plan("fail Unable to extract initial player response", "fail never");
        job = NewJob();
        try
        {
            await media.DownloadAsync(job, quiet, default);
            throw new Exception("Retried a permanent download failure.");
        }
        catch (ToolFailure failure)
        {
            Check(Calls().Length == 1 && failure.Message.Contains("initial player response") && job.Engine == "stable",
                "Stop at once on a failure a new attempt cannot fix");
        }

        const string privateVideo = "warnfail [youtube] abc: Private video. Sign in if you've been granted access to this video";
        Plan(privateVideo, "probe");
        try
        {
            await media.InspectAsync(uri, false, default);
            throw new Exception("Retried a private video.");
        }
        catch (ToolFailure) { Check(Calls().Length == 1, "Report a private video at once, even after a 403 warning"); }
        Plan(privateVideo, "ok");
        job = NewJob();
        try
        {
            await media.DownloadAsync(job, quiet, default);
            throw new Exception("Retried a private video.");
        }
        catch (ToolFailure failure)
        {
            Check(Calls().Length == 1 && failure.Message.Contains("Private video"), "Stop a private video's download at once, even after a 403 warning");
        }

        Plan("ok");
        job = NewJob();
        job.Diagnose = true;
        media.UseEngineNextAttempt(job, "nightly");
        await media.DownloadAsync(job, quiet, default);
        Check(Calls()[0].Contains("--verbose") && job.Engine == "stable",
            "Log in detail when diagnosing, and fall back to stable without an installed nightly");
    }

    // ---- Settings window -------------------------------------------------------------------------

    private static async Task TestSettingsWindow()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Root, "settings-window")).FullName;
        var preferences = Preferences.Load(Path.Combine(folder, "settings.json"));
        var session = new Session { Folder = Root, Parallelism = 2 };
        var feed = new ChannelFeed();
        string engineRoot = Path.Combine(folder, "engine");
        var engine = new EngineUpdater(UpdaterBundled(engineRoot, "2026.12.12"), engineRoot, new HttpClient(feed),
            UpdaterFakeVersion, new UpdaterClock(), Architecture.X64);
        var app = new AppUpdater();
        var window = new SettingsWindow(preferences, session, engine, app);
        int sessionChanges = 0, extension = 0;
        window.SessionChanged += () => sessionChanges++;
        window.BrowserExtensionRequested += () => extension++;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;

        Check(Find<TextBlock>("VersionText").Text!.StartsWith('V'), "Show the app version in the header");
        Check(Find<TextBlock>("UpdateDetail").Text == "Updates need the installed app (Downbender-win-Setup.exe)."
            && !Find<Button>("UpdateAction").IsVisible && !Find<ToggleSwitch>("AutoUpdate").IsEnabled,
            "Explain that updates need the installed app");

        Find<NumericUpDown>("Parallelism").Value = 4;
        Check(session.Parallelism == 4 && sessionChanges == 1, "Change simultaneous downloads in the session");

        var quality = Find<ComboBox>("Quality");
        Check(quality.SelectedIndex == 0 && !Find<ToggleSwitch>("Immediately").IsEnabled
            && Find<TextBlock>("QualityDetail").Text == "Choose a quality separately for each video.",
            "Ask every time by default, with download immediately unavailable");
        quality.SelectedIndex = Preferences.QualityChoices.ToList().IndexOf("v1080");
        Find<ToggleSwitch>("Immediately").IsChecked = true;
        Check(preferences is { DefaultQuality: "v1080", DownloadImmediately: true } && Find<ToggleSwitch>("Immediately").IsEnabled
            && Preferences.Load(preferences.Path!).DefaultQuality == "v1080", "Save the default quality and one-click download at once");

        var style = Find<ComboBox>("NameStyle");
        style.SelectedIndex = 1;
        Check(preferences.NameTemplate == "%(channel)s — %(title)s.%(ext)s" && Find<SelectableTextBlock>("NamePreview").Text == "Example Channel — My video.mp4"
            && Find<TextBlock>("NameStatus").Text == "✓ SAVED" && !Find<StackPanel>("CustomEditor").IsVisible,
            "Choose a name preset and preview it");
        style.SelectedIndex = NameTemplates.Presets.Count;
        var editor = Find<TextBox>("CustomTemplate");
        Check(Find<StackPanel>("CustomEditor").IsVisible, "Open the custom name editor");
        editor.Text = "%(title)s/%(id)s.%(ext)s";
        Check(Find<TextBlock>("CustomMessage").Text!.Contains("folders") && !Find<Button>("SaveCustom").IsEnabled
            && Find<SelectableTextBlock>("NamePreview").Text == "Fix the custom format to see an example.", "Refuse an invalid custom format");
        editor.Text = "%(title)s (%(id)s).%(ext)s";
        editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        Check(preferences.NameTemplate == "%(title)s (%(id)s).%(ext)s" && Find<TextBlock>("NameStatus").Text == "✓ SAVED"
            && Find<SelectableTextBlock>("NamePreview").Text == "My video (a1b2c3).mp4", "Save a custom format with Enter");
        Find<Button>("UseTitlePreset").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(preferences.NameTemplate == "%(title)s.%(ext)s" && preferences.LastCustomNameTemplate == "%(title)s (%(id)s).%(ext)s",
            "Go back to the title preset and remember the custom format");

        var cookies = Find<ComboBox>("CookiesBrowser");
        var labels = (List<string>)cookies.ItemsSource!;
        // Settings lists only browsers with a profile folder: on a machine that never ran Chrome (the
        // Linux CI runner) the saved choice drives the warning instead, as for Firefox below.
        int chrome = labels.FindIndex(l => l.StartsWith("Google Chrome"));
        if (chrome >= 0) cookies.SelectedIndex = chrome;
        else preferences.CookiesBrowser = "chrome";
        // Chrome's cookies need a warning on Windows only (app-bound encryption).
        Check(preferences.CookiesBrowser == "chrome" && Find<TextBlock>("CookiesWarning").IsVisible == (Cookies.Find("chrome")!.Warning != null),
            "Warn when choosing Chrome's cookies");
        // Settings lists only browsers with a profile folder: a machine that never ran Firefox (the CI
        // runner) has no Firefox entry, so the saved choice drives the warning there instead.
        int firefox = labels.FindIndex(l => l.StartsWith("Firefox"));
        if (firefox >= 0) cookies.SelectedIndex = firefox;
        else preferences.CookiesBrowser = "firefox";
        Check(preferences.CookiesBrowser == "firefox" && !Find<TextBlock>("CookiesWarning").IsVisible, "Choose Firefox's cookies without a warning");

        Find<Button>("BrowserExtension").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(extension == 1, "Ask the owner for the browser extension dialog");

        preferences.Sounds = false;
        preferences.CookiesBrowser = "edge";
        Check(Find<ToggleSwitch>("Sounds").IsChecked == false && Find<TextBlock>("CookiesWarning").IsVisible == (Cookies.Find("edge")!.Warning != null)
            && cookies.SelectedItem as string == Cookies.Find("edge")!.Label && Preferences.Load(preferences.Path!).Sounds == false,
            "Show and save changes made outside Settings, such as from the tray");
        preferences.Sounds = true;

        Check(!Find<RadioButton>("NightlyEngine").IsVisible && Find<Button>("LatestFixes").Content as string == "Try latest fixes"
            && Find<TextBlock>("EngineVersions").Text!.EndsWith("Nightly not installed"), "Offer latest fixes while only stable exists");
        feed.Status = HttpStatusCode.Forbidden;
        await window.InstallLatestFixesAsync();
        Check(Find<StackPanel>("EngineFailure").IsVisible && Find<SelectableTextBlock>("EngineError").Text!.StartsWith("Couldn't install the latest fixes. Stable remains active.")
            && preferences.EngineChannel == "stable" && !Find<Button>("UseStable").IsVisible, "Explain a failed nightly install and keep stable");
        feed.Status = HttpStatusCode.OK;
        feed.Publish(nightly: true, "2026.12.14.235905", UpdaterEngineZip("2026.12.14.235905"));
        await window.InstallLatestFixesAsync();
        Dispatcher.UIThread.RunJobs();
        Check(preferences.EngineChannel == "nightly" && Find<RadioButton>("NightlyEngine") is { IsVisible: true, IsChecked: true }
            && Find<TextBlock>("EngineUsing").Text == "Using Nightly" && Find<Button>("LatestFixes").Content as string == "Update latest fixes"
            && Find<TextBlock>("EngineVersions").Text!.Contains("Nightly 2026.12.14.235905"), "Install and select the latest fixes");
        Find<RadioButton>("StableEngine").IsChecked = true;
        Check(preferences.EngineChannel == "stable" && Find<TextBlock>("EngineUsing").Text == "Using Stable", "Switch back to stable");

        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
        Dispatcher.UIThread.RunJobs();
        Check(closed && Preferences.Load(preferences.Path!) is { CookiesBrowser: "edge", EngineChannel: "stable", NameTemplate: "%(title)s.%(ext)s" },
            "Close with Esc with every change already saved");
    }

    // ---- App updates follow "Automatically update Downbender" -----------------------------------

    private static async Task TestAppUpdatePreference()
    {
        // As in TestAppUpdateWiring: Update.exe is a shell script, so this runs where scripts are executable.
        if (OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Root, "velopack-preference"), current = Path.Combine(root, "current"), packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(packages);
        string updater = Path.Combine(root, "Update.exe");
        File.WriteAllText(updater, "#!/bin/sh\necho \"$@\" >> \"$0.args\"\n");
        File.SetUnixFileMode(updater, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var feed = new AppFeed { Version = "1.10.0" };
        var locator = new TestVelopackLocator("NaztiRS.Downbender", "1.9.1", packages, current, root, updater, "win",
            NullVelopackLogger.Instance, null!, Path.Combine(current, "Downbender.exe"));
        var app = new AppUpdater(new UpdateManager(feed, null, locator));
        var preferences = new Preferences();
        app.AutoUpdate = () => preferences.AutoUpdate;

        using (var stop = new CancellationTokenSource())
        {
            var checks = app.RunAutomaticChecksAsync(TimeSpan.Zero, stop.Token);
            bool found = await Until(() => app.State == AppUpdater.Phase.Available);
            stop.Cancel();
            await checks;
            Check(found && app.AvailableVersion == "1.10.0" && !app.IsReadyToApply,
                "Only find a new version while automatic updates are off, as on macOS");
        }

        var window = new SettingsWindow(preferences, new Session { Folder = Root }, null, app);
        int restarts = 0;
        window.RestartRequested += () => restarts++;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        T Find<T>(string name) where T : Control => window.FindControl<T>(name)!;
        var action = Find<Button>("UpdateAction");
        Check(Find<TextBlock>("UpdateTitle").Text == "Update available" && Find<SelectableTextBlock>("UpdateDetail").Text == "Downbender v1.9.1 → v1.10.0"
            && action.Content as string == "Update now" && Find<ToggleSwitch>("AutoUpdate").IsEnabled, "Offer the found version with Update now");
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(await Until(() => app.IsReadyToApply && action.Content as string == "Restart Downbender")
            && Find<TextBlock>("UpdateTitle").Text == "Downbender was updated", "Download it with Update now and offer the restart");
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(restarts == 1, "Leave the restart to the main window");
        window.Close();

        // Turning the setting on installs what the daily check finds.
        var automatic = new AppUpdater(new UpdateManager(feed, null, new TestVelopackLocator("NaztiRS.Downbender", "1.9.1",
            Path.Combine(root, "packages-auto"), current, root, updater, "win", NullVelopackLogger.Instance, null!,
            Path.Combine(current, "Downbender.exe")))) { AutoUpdate = () => true };
        Directory.CreateDirectory(Path.Combine(root, "packages-auto"));
        Check(await automatic.CheckAsync(download: automatic.AutoUpdate!()) && automatic.State == AppUpdater.Phase.ReadyToApply,
            "Download a new version right away while automatic updates are on");
    }
}
