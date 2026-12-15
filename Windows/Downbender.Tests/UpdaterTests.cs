using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Downbender.Core;

internal static partial class Tests
{
    // Real asset names and checksums from yt-dlp 2026.12.12, so parsing and selection are tested
    // against the shape GitHub actually publishes.
    private const string UpdaterRealSums = """
        4ecf269cf8d492df9a1e5c8b52658a2b531bb18cb7739045229707fa3d8c76b6  yt-dlp.exe
        3d672ebda85418e572033f6239c9f93f1c93b0db4f85460a84e62333e3e2a229  yt-dlp_arm64.exe
        57fb976d662123be366065e364f0f4a8924007c2988c7b1ca3b309201333cc7a  yt-dlp_linux
        838224680e56894d2873fad6441c29a6f52641d96f7ecfd03dd3c799be53a9d7  yt-dlp_win.zip
        90c1380673d50cf1e5d864328e04036c2199d08ea4205a165ddb386fa9364e1f  yt-dlp_win_arm64.zip
        20159f662f2f3b7a3d5571df665a67bb3364aef3a356874d83cb218e93671c2d  yt-dlp_win_x86.zip
        297e4b4e86a1b7fe35c154b1391e99bca7e3025b7dd96afa9fca794389acc863  yt-dlp_x86.exe
        """;

    private static readonly string[] UpdaterRealAssets =
    [
        "SHA2-256SUMS", "SHA2-256SUMS.sig", "SHA2-512SUMS", "yt-dlp", "yt-dlp.exe", "yt-dlp.tar.gz",
        "yt-dlp_arm64.exe", "yt-dlp_linux", "yt-dlp_linux.zip", "yt-dlp_macos", "yt-dlp_macos.zip",
        "yt-dlp_win.zip", "yt-dlp_win_arm64.zip", "yt-dlp_win_x86.zip", "yt-dlp_x86.exe", "_update_spec"
    ];

    private static async Task TestUpdaters()
    {
        TestUpdaterParsing();
        await TestEngineInstall();
        await TestEngineFailures();
        await TestEngineFallbacks();
        await TestVersionProbe();
        await TestAppUpdater();
    }

    private static void TestUpdaterParsing()
    {
        Check(EngineUpdater.ParseSha256Sums(UpdaterRealSums, "yt-dlp_win.zip") == "838224680e56894d2873fad6441c29a6f52641d96f7ecfd03dd3c799be53a9d7"
            && EngineUpdater.ParseSha256Sums(UpdaterRealSums, "yt-dlp.exe") == "4ecf269cf8d492df9a1e5c8b52658a2b531bb18cb7739045229707fa3d8c76b6",
            "Find the exact file in the official SHA2-256SUMS");
        Check(EngineUpdater.ParseSha256Sums(UpdaterRealSums, "yt-dlp") == null && EngineUpdater.ParseSha256Sums(UpdaterRealSums, "yt-dlp_win") == null,
            "Never match a checksum by file-name prefix");
        string marked = new string('A', 64) + " *yt-dlp_win.zip\r\n" + new string('b', 63) + "  yt-dlp.exe\r\n";
        Check(EngineUpdater.ParseSha256Sums(marked, "yt-dlp_win.zip") == new string('a', 64)
            && EngineUpdater.ParseSha256Sums(marked, "yt-dlp.exe") == null,
            "Accept binary-mode markers and CRLF, reject malformed checksums");
        Check(EngineUpdater.ParseSha256Sums(new string('z', 64) + "  yt-dlp.exe", "yt-dlp.exe") == null,
            "Reject non-hex checksums");

        Check(EngineUpdater.CompareVersions("2026.12.13", "2026.12.12") > 0
            && EngineUpdater.CompareVersions("2027.01.05", "2026.12.31") > 0
            && EngineUpdater.CompareVersions("2026.9.1", "2026.10.01") < 0,
            "Compare yt-dlp date versions numerically");
        Check(EngineUpdater.CompareVersions("2026.12.12.1", "2026.12.12") > 0
            && EngineUpdater.CompareVersions("2026.12.12", "2026.12.12.0") == 0
            && EngineUpdater.CompareVersions(" 2026.12.12\r\n", "2026.12.12") == 0,
            "Order hotfix and nightly suffixes after the base date");
        Check(EngineUpdater.CompareVersions("v2026.12.12", "2026.12.12") == null
            && EngineUpdater.CompareVersions("2026.12", "2026.12.12") == null
            && EngineUpdater.CompareVersions("2026.12.12-dev", "2026.12.12") == null
            && EngineUpdater.CompareVersions("../../x", "2026.12.12") == null,
            "Refuse anything that is not a yt-dlp version");

        Check(EngineUpdater.SelectAsset(UpdaterRealAssets, Architecture.X64) == new EngineAsset("yt-dlp_win.zip", true)
            && EngineUpdater.SelectAsset(UpdaterRealAssets, Architecture.Arm64) == new EngineAsset("yt-dlp_win_arm64.zip", true)
            && EngineUpdater.SelectAsset(UpdaterRealAssets, Architecture.X86) == new EngineAsset("yt-dlp_win_x86.zip", true),
            "Prefer the directory build for each Windows architecture");
        Check(EngineUpdater.SelectAsset(["yt-dlp.exe", "SHA2-256SUMS"], Architecture.X64) == new EngineAsset("yt-dlp.exe", false)
            && EngineUpdater.SelectAsset(["yt-dlp_macos", "yt-dlp_linux"], Architecture.X64) == null
            && EngineUpdater.SelectAsset(UpdaterRealAssets, Architecture.S390x) == null,
            "Fall back to the single-file build and refuse foreign builds");

        var release = EngineUpdater.ParseRelease(UpdaterReleaseJson("2026.12.12", [("yt-dlp_win.zip", "sha256:" + new string('C', 64)), ("yt-dlp.exe", null)]));
        Check(release.Tag == "2026.12.12" && release.Assets["yt-dlp_win.zip"] == new string('c', 64)
            && release.Assets["yt-dlp.exe"] == null, "Read the tag, assets and digests from GitHub");
        bool Rejects(string json)
        {
            try { EngineUpdater.ParseRelease(json); return false; }
            catch (EngineUpdateException) { return true; }
        }
        Check(Rejects("""{"tag_name":"../../evil","assets":[]}""") && Rejects("""{"tag_name":"2026.12.12","prerelease":true}""")
            && Rejects("""{"assets":[]}"""), "Reject unsafe tags and prereleases");
    }

    private static async Task TestEngineInstall()
    {
        var feed = new EngineFeed();
        var clock = new UpdaterClock();
        string root = Path.Combine(Root, "engine-install");
        string bundled = UpdaterBundled(root, "2026.12.12");
        var updater = UpdaterEngine(bundled, root, feed, clock);
        Check(updater.ExecutablePath == bundled && !updater.UsesUpdatedEngine, "Use the bundled engine before any update");
        Check(updater.IsAutomaticCheckDue(), "Schedule the first automatic check right away");

        feed.Publish("2026.12.20", UpdaterEngineZip("2026.12.20"));
        var progress = new UpdaterProgress();
        var result = await updater.CheckAndUpdateAsync(manual: false, progress);
        string installed = updater.ExecutablePath;
        Check(result is { Status: EngineUpdateStatus.Updated, ActiveVersion: "2026.12.20", LatestVersion: "2026.12.20" }
            && updater.UsesUpdatedEngine && installed.StartsWith(Path.Combine(root, "versions") + Path.DirectorySeparatorChar)
            && Path.GetFileName(installed) == EngineUpdater.ExecutableName,
            "Install a verified newer engine and switch to it");
        Check(File.Exists(Path.Combine(Path.GetDirectoryName(installed)!, "_internal", "base_library.zip")),
            "Keep the directory build's _internal folder beside yt-dlp.exe");
        Check(progress.Values.Count > 0 && progress.Values[^1] == 1.0, "Report download progress up to 100%");
        Check(feed.Requests.Contains(EngineUpdater.ReleaseApi) && feed.Requests.Contains(EngineUpdater.DownloadBase + "2026.12.20/SHA2-256SUMS")
            && feed.Requests.Contains(EngineUpdater.DownloadBase + "2026.12.20/yt-dlp_win.zip")
            && feed.Agents.All(agent => agent == "Downbender") && feed.ApiAccept.Contains("application/vnd.github+json"),
            "Pin every download to the tag GitHub reported, with a generic User-Agent");
        string trash = Path.Combine(root, "trash");
        Check(!Directory.EnumerateDirectories(root, "staging-*").Any()
            && (!Directory.Exists(trash) || !Directory.EnumerateFileSystemEntries(trash).Any()),
            "Leave no download leftovers behind");

        var reopened = UpdaterEngine(bundled, root, feed, clock);
        Check(reopened.ExecutablePath == installed && reopened.ActiveVersion == "2026.12.20",
            "Remember the updated engine after a restart");

        feed.Requests.Clear();
        Check((await updater.CheckAndUpdateAsync()).Status == EngineUpdateStatus.NotDue && feed.Requests.Count == 0,
            "Check automatically at most once a day");
        clock.Now += TimeSpan.FromHours(25);
        result = await updater.CheckAndUpdateAsync();
        Check(result.Status == EngineUpdateStatus.UpToDate && feed.Requests.Count == 1,
            "Report up to date without downloading anything");
        feed.Requests.Clear();
        Check((await updater.CheckAndUpdateAsync(manual: true)).Status == EngineUpdateStatus.UpToDate && feed.Requests.Count == 1,
            "Let a manual check run at any time");

        feed.Publish("2026.12.21", UpdaterEngineZip("2026.12.21"));
        await updater.CheckAndUpdateAsync(manual: true);
        string second = updater.ExecutablePath;
        Check(File.Exists(installed) && updater.ActiveVersion == "2026.12.21",
            "Keep the replaced engine for downloads that are still running");
        feed.Publish("2026.12.22", UpdaterEngineZip("2026.12.22"));
        await updater.CheckAndUpdateAsync(manual: true);
        var folders = Directory.GetDirectories(Path.Combine(root, "versions"));
        Check(folders.Length == 2 && !File.Exists(installed) && File.Exists(second) && updater.ActiveVersion == "2026.12.22",
            "Prune engines older than the one just replaced");

        string stray = Path.Combine(root, "versions", "2026.01.01-deadbeef");
        Directory.CreateDirectory(stray);
        Directory.CreateDirectory(Path.Combine(root, "staging-0badf00d"));
        updater.PruneUnusedVersions();
        Check(!Directory.Exists(stray) && !Directory.Exists(Path.Combine(root, "staging-0badf00d"))
            && File.Exists(updater.ExecutablePath), "Clean up unreferenced and interrupted installs");

        // An app update can ship a newer yt-dlp than the last engine update: the newer one wins.
        string newerBundled = UpdaterBundled(Path.Combine(Root, "engine-newer-app"), "2027.01.10");
        var afterAppUpdate = UpdaterEngine(newerBundled, root, feed, clock);
        feed.Publish("2026.12.22", UpdaterEngineZip("2026.12.22"));
        result = await afterAppUpdate.CheckAndUpdateAsync(manual: true);
        Check(result is { Status: EngineUpdateStatus.UpToDate, ActiveVersion: "2027.01.10" }
            && afterAppUpdate.ExecutablePath == newerBundled, "Prefer a bundled engine newer than the updated one");
    }

    private static async Task TestEngineFailures()
    {
        var feed = new EngineFeed();
        var clock = new UpdaterClock();
        string root = Path.Combine(Root, "engine-failures");
        string bundled = UpdaterBundled(root, "2026.12.12");
        var updater = UpdaterEngine(bundled, root, feed, clock);
        feed.Publish("2026.12.20", UpdaterEngineZip("2026.12.20"));
        await updater.CheckAndUpdateAsync(manual: true);
        string good = updater.ExecutablePath;
        int VersionFolders() => Directory.GetDirectories(Path.Combine(root, "versions")).Length;
        int before = VersionFolders();

        async Task<EngineUpdateResult> Attempt(string description, Action publish, string expected)
        {
            publish();
            var result = await updater.CheckAndUpdateAsync(manual: true);
            Check(result.Status == EngineUpdateStatus.Failed && result.Error!.Contains(expected)
                && updater.ExecutablePath == good && updater.ActiveVersion == "2026.12.20" && VersionFolders() == before
                && !Directory.EnumerateDirectories(root, "staging-*").Any(), description);
            return result;
        }

        await Attempt("Reject a download that fails the SHA-256 check and keep the old engine",
            () => feed.Publish("2026.12.21", UpdaterEngineZip("2026.12.21"), sums: new string('0', 64)), "integrity check");
        await Attempt("Reject a release whose GitHub digest disagrees with SHA2-256SUMS",
            () => feed.Publish("2026.12.21", UpdaterEngineZip("2026.12.21"), digest: new string('1', 64)), "disagree");
        await Attempt("Roll back when the new engine reports the wrong version",
            () => feed.Publish("2026.12.21", UpdaterEngineZip("2020.01.01")), "reported version");
        await Attempt("Reject an archive without yt-dlp.exe",
            () => feed.Publish("2026.12.21", UpdaterZip(("_internal/base_library.zip", "x"))), "doesn't contain");
        string escaped = Path.Combine(root, "escaped.txt");
        await Attempt("Refuse archive entries that escape the engine folder",
            () => feed.Publish("2026.12.21", UpdaterZip(("yt-dlp.exe", "2026.12.21"), ("../../escaped.txt", "x"))), "Couldn't install");
        Check(!File.Exists(escaped) && !File.Exists(Path.Combine(root, "versions", "escaped.txt")), "Write nothing outside the engine folder");
        await Attempt("Reject a release that is missing its checksum",
            () => feed.Publish("2026.12.21", UpdaterEngineZip("2026.12.21"), sums: ""), "checksum list");
        await Attempt("Reject a release without a Windows build",
            () => feed.Publish("2026.12.21", null), "no Windows build");
        await Attempt("Report a truncated download",
            () => feed.Publish("2026.12.21", UpdaterEngineZip("2026.12.21"), truncate: true), "ended early");

        clock.Now += TimeSpan.FromHours(25);
        feed.Status = HttpStatusCode.Forbidden;
        var limited = await Attempt("Explain GitHub rate limits", () => { }, "limiting requests");
        feed.Status = HttpStatusCode.OK;
        Check(limited.LatestVersion == null && !updater.IsAutomaticCheckDue(), "Wait an hour before retrying after a failure");
        clock.Now += TimeSpan.FromMinutes(61);
        Check(updater.IsAutomaticCheckDue(), "Retry automatically after an hour");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool threw = false;
        try { await updater.CheckAndUpdateAsync(manual: true, token: cancelled.Token); }
        catch (OperationCanceledException) { threw = true; }
        Check(threw, "Surface cancellation instead of reporting a failure");
    }

    private static async Task TestEngineFallbacks()
    {
        var feed = new EngineFeed();
        var clock = new UpdaterClock();
        string root = Path.Combine(Root, "engine-fallbacks");
        string bundled = UpdaterBundled(root, "2026.12.12");
        var updater = UpdaterEngine(bundled, root, feed, clock);

        feed.Publish("2026.12.20", null, single: UpdaterEngineExe("2026.12.20"));
        var result = await updater.CheckAndUpdateAsync(manual: true);
        Check(result.Status == EngineUpdateStatus.Updated && File.ReadAllText(updater.ExecutablePath) == "2026.12.20",
            "Install the single-file build when a release has no archive");

        File.Delete(updater.ExecutablePath);
        Check(updater.ExecutablePath == bundled, "Fall back to the bundled engine if the update disappears");

        File.WriteAllText(Path.Combine(root, "state.json"), "{ not json");
        var damaged = UpdaterEngine(bundled, root, feed, clock);
        Check(damaged.ExecutablePath == bundled && damaged.IsAutomaticCheckDue(), "Start safely from a damaged engine state");
        damaged.PruneUnusedVersions();
        Check(!Directory.EnumerateDirectories(Path.Combine(root, "versions")).Any(), "Remove engines a damaged state no longer references");

        UpdaterBundled(Path.Combine(root, "..", "elsewhere-engine"), "2099.01.01");
        File.WriteAllText(Path.Combine(root, "state.json"),
            """{"Active":{"Folder":"../../elsewhere-engine/tools/yt-dlp","Version":"2099.01.01"}}""");
        Check(UpdaterEngine(bundled, root, feed, clock).ExecutablePath == bundled, "Ignore engine folders that point outside the engine root");

        feed.Publish("2026.12.20", UpdaterEngineZip("2026.12.20"));
        var unknownBundled = UpdaterEngine(Path.Combine(root, "missing", "yt-dlp.exe"), root, feed, clock);
        result = await unknownBundled.CheckAndUpdateAsync(manual: true);
        Check(result.Status == EngineUpdateStatus.Updated && unknownBundled.UsesUpdatedEngine,
            "Install an engine even when the bundled one is missing");
    }

    private static async Task TestVersionProbe()
    {
        string folder = Path.Combine(Root, "probe");
        Directory.CreateDirectory(folder);
        string Script(string name, string windows, string unix)
        {
            string path = Path.Combine(folder, name + (OperatingSystem.IsWindows() ? ".cmd" : ".sh"));
            File.WriteAllText(path, OperatingSystem.IsWindows() ? "@echo off\r\n" + windows + "\r\n" : "#!/bin/sh\n" + unix + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
        string ok = Script("ok", "echo 2026.12.12", "echo 2026.12.12");
        Check(await EngineUpdater.ReadVersionAsync(ok, TimeSpan.FromSeconds(20), CancellationToken.None) == "2026.12.12",
            "Read the version yt-dlp prints");
        string failing = Script("fail", "echo ERROR: broken engine 1>&2\r\nexit /b 3", "echo 'ERROR: broken engine' >&2\nexit 3");
        try
        {
            await EngineUpdater.ReadVersionAsync(failing, TimeSpan.FromSeconds(20), CancellationToken.None);
            Check(false, "Fail when yt-dlp exits with an error");
        }
        catch (IOException error) { Check(error.Message.Contains("broken engine"), "Fail with yt-dlp's own error message"); }
        string hanging = Script("hang", "ping -n 30 127.0.0.1 >nul", "sleep 30");
        var started = DateTime.UtcNow;
        try
        {
            await EngineUpdater.ReadVersionAsync(hanging, TimeSpan.FromMilliseconds(500), CancellationToken.None);
            Check(false, "Time out a yt-dlp that never answers");
        }
        catch (TimeoutException) { Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "Time out a yt-dlp that never answers"); }
    }

    private static async Task TestAppUpdater()
    {
        var updater = new Downbender.AppUpdater();
        Check(!updater.IsInstalled && updater.State == Downbender.AppUpdater.Phase.Unavailable && updater.CurrentVersion == null,
            "Treat a run outside a Velopack installation as not updatable");
        Check(!await updater.DownloadAvailableAsync() && updater.State == Downbender.AppUpdater.Phase.Unavailable && !updater.IsReadyToApply,
            "Skip app update checks outside a Velopack installation");
        updater.ApplyOnExit();
        updater.ApplyAndRestart();
        await updater.RunAutomaticChecksAsync(TimeSpan.Zero, new CancellationTokenSource(TimeSpan.FromSeconds(1)).Token);
        Check(true, "Never apply or restart outside a Velopack installation");
    }

    // ---- Fixtures ---------------------------------------------------------------------------

    private static EngineUpdater UpdaterEngine(string bundled, string root, EngineFeed feed, UpdaterClock clock) =>
        new(bundled, root, new HttpClient(feed), UpdaterFakeVersion, clock, Architecture.X64);

    // The fake yt-dlp.exe files contain their own version, so probing reads them instead of running them.
    private static Task<string> UpdaterFakeVersion(string executable, CancellationToken token) =>
        File.Exists(executable) ? Task.FromResult(File.ReadAllText(executable).Trim()) : throw new FileNotFoundException(executable);

    private static string UpdaterBundled(string root, string version)
    {
        string path = Path.Combine(root, "tools", "yt-dlp", EngineUpdater.ExecutableName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, version);
        return path;
    }

    private static byte[] UpdaterEngineExe(string version) => Encoding.UTF8.GetBytes(version);

    private static byte[] UpdaterEngineZip(string version) => UpdaterZip(("yt-dlp.exe", version), ("_internal/base_library.zip", "python"));

    private static byte[] UpdaterZip(params (string Name, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in entries)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        return buffer.ToArray();
    }

    private static string UpdaterReleaseJson(string tag, IEnumerable<(string Name, string? Digest)> assets) => JsonSerializer.Serialize(new
    {
        tag_name = tag, prerelease = false, draft = false,
        assets = assets.Select(a => new Dictionary<string, string?> { ["name"] = a.Name, ["digest"] = a.Digest })
    });

    private sealed class UpdaterClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class UpdaterProgress : IProgress<double?>
    {
        public List<double?> Values { get; } = [];
        public void Report(double? value) { lock (Values) Values.Add(value); }
    }

    /// <summary>Serves a fake yt-dlp release the way GitHub's API and download URLs do.</summary>
    private sealed class EngineFeed : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> files = [];
        private string release = "{}";
        private bool truncated;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<string> Requests { get; } = [];
        public List<string> Agents { get; } = [];
        public List<string> ApiAccept { get; } = [];

        public void Publish(string tag, byte[]? archive, byte[]? single = null, string? sums = null, string? digest = null, bool truncate = false)
        {
            files.Clear();
            truncated = truncate;
            var lines = new StringBuilder();
            var assets = new List<(string, string?)> { ("SHA2-256SUMS", null) };
            foreach (var (name, content) in new[] { ("yt-dlp_win.zip", archive), ("yt-dlp.exe", single) })
            {
                if (content == null) continue;
                string hash = Convert.ToHexStringLower(SHA256.HashData(content));
                files[$"{tag}/{name}"] = content;
                lines.Append($"{sums ?? hash}  {name}\n");
                // GitHub's own digest agrees with SHA2-256SUMS unless a test says otherwise.
                assets.Add((name, "sha256:" + (digest ?? sums ?? hash)));
            }
            files[$"{tag}/SHA2-256SUMS"] = Encoding.UTF8.GetBytes(sums == "" ? "" : lines.ToString());
            release = UpdaterReleaseJson(tag, assets);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            Agents.Add(request.Headers.UserAgent.ToString());
            if (url == EngineUpdater.ReleaseApi) ApiAccept.Add(request.Headers.Accept.ToString());
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            if (url == EngineUpdater.ReleaseApi)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release) });
            if (url.StartsWith(EngineUpdater.DownloadBase) && files.TryGetValue(url[EngineUpdater.DownloadBase.Length..], out var bytes))
            {
                var content = new ByteArrayContent(truncated && !url.EndsWith("SUMS") ? bytes[..(bytes.Length / 2)] : bytes);
                content.Headers.ContentLength = bytes.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
