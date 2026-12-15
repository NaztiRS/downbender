using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Downbender.Core;

public enum EngineUpdateStatus { NotDue, UpToDate, Updated, Failed }

/// <summary>Outcome of one engine check. <paramref name="ActiveVersion"/> is what new yt-dlp processes run.</summary>
public sealed record EngineUpdateResult(
    EngineUpdateStatus Status, string? ActiveVersion, string? LatestVersion = null, string? Error = null);

/// <summary>A yt-dlp release file for Windows; archives are the directory build, otherwise a single exe.</summary>
public sealed record EngineAsset(string Name, bool IsArchive);

/// <summary>The latest stable yt-dlp release as GitHub describes it. Digests are lowercase SHA-256 or null.</summary>
public sealed record EngineRelease(string Tag, IReadOnlyDictionary<string, string?> Assets);

public sealed class EngineUpdateException(string message) : Exception(message);

/// <summary>
/// Keeps yt-dlp current on Windows, following the macOS UpdaterService: ask GitHub for the latest
/// stable tag, download that exact release's Windows build, verify it against the release's
/// SHA2-256SUMS, prove it runs by asking for its version, and only then switch to it.
///
/// Every version is unpacked into its own folder beside the others and the switch is a single
/// atomic replacement of state.json. yt-dlp processes that are already running keep their files;
/// only processes started afterwards use the update, so an update never disturbs active
/// downloads. A failed download, checksum, extraction or version probe leaves the previous engine
/// active, and the bundled engine remains the fallback whenever the updated one is missing,
/// unreadable or older than the bundled copy.
/// </summary>
public sealed class EngineUpdater
{
    /// <summary>The Windows build's program; <see cref="ExecutableFor"/> names each system's.</summary>
    public const string ExecutableName = "yt-dlp.exe";
    public const string ReleaseApi = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";
    public const string DownloadBase = "https://github.com/yt-dlp/yt-dlp/releases/download/";
    public const string ChecksumsName = "SHA2-256SUMS";
    /// <summary>The official nightly builds (macOS "latest fixes"): same assets and checksum file as stable.</summary>
    public const string NightlyReleaseApi = "https://api.github.com/repos/yt-dlp/yt-dlp-nightly-builds/releases/latest";
    public const string NightlyDownloadBase = "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases/download/";
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    private const long MaxDownloadBytes = 256L << 20, MaxExtractedBytes = 512L << 20, MaxTextBytes = 4L << 20;

    private static readonly Lazy<HttpClient> SharedClient = new(() => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Downbender", "engine");

    private readonly string statePath, versionsPath;
    private readonly HttpClient http;
    private readonly Func<string, CancellationToken, Task<string>> readVersion;
    private readonly TimeProvider clock;
    private readonly Architecture architecture;
    private readonly DesktopSystem platform;
    private readonly string executableName;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Lock sync = new();
    private EngineState state;
    private string? bundledStamp;

    /// <param name="bundledExecutable">The yt-dlp shipped with the app; always the final fallback.</param>
    /// <param name="root">Where updated engines live; defaults to %LOCALAPPDATA%\Downbender\engine.</param>
    /// <param name="http">Injected for tests; by default a shared client without a global timeout.</param>
    /// <param name="readVersion">Runs `yt-dlp --version`; injected for tests.</param>
    /// <param name="clock">Injected for tests to control the once-a-day schedule.</param>
    /// <param name="architecture">Which build to download; defaults to this process's architecture.</param>
    /// <param name="platform">Which system's build to download; Windows unless the app says otherwise.</param>
    public EngineUpdater(string bundledExecutable, string? root = null, HttpClient? http = null,
        Func<string, CancellationToken, Task<string>>? readVersion = null, TimeProvider? clock = null,
        Architecture? architecture = null, DesktopSystem platform = DesktopSystem.Windows)
    {
        BundledExecutable = Path.GetFullPath(bundledExecutable);
        Root = Path.GetFullPath(root ?? DefaultRoot);
        statePath = Path.Combine(Root, "state.json");
        versionsPath = Path.Combine(Root, "versions");
        this.http = http ?? SharedClient.Value;
        this.readVersion = readVersion ?? ((executable, token) => ReadVersionAsync(executable, VersionTimeout, token));
        this.clock = clock ?? TimeProvider.System;
        this.architecture = architecture ?? RuntimeInformation.ProcessArchitecture;
        this.platform = platform;
        executableName = ExecutableFor(platform);
        state = LoadState(statePath);
    }

    public string BundledExecutable { get; }
    public string Root { get; }

    /// <summary>The yt-dlp to start for each new process. Read it every time a process starts.</summary>
    public string ExecutablePath => Resolve().Path;

    /// <summary>Version of <see cref="ExecutablePath"/>; null until the bundled version has been read.</summary>
    public string? ActiveVersion => Resolve().Version;

    public bool UsesUpdatedEngine => Resolve().Updated;

    /// <summary>The installed nightly yt-dlp ("latest fixes"), or null when none is installed.</summary>
    public string? NightlyExecutablePath => ResolveNightly()?.Path;

    /// <summary>Version of the installed nightly, or null when none is installed.</summary>
    public string? NightlyVersion => ResolveNightly()?.Version;

    public bool NightlyInstalled => ResolveNightly() != null;

    /// <summary>True while <see cref="InstallNightlyAsync"/> runs.</summary>
    public bool InstallingNightly { get; private set; }

    /// <summary>
    /// The yt-dlp a channel starts: "nightly" is the installed nightly, falling back to
    /// <see cref="ExecutablePath"/> (stable: bundled or updated) when none is installed.
    /// </summary>
    public string ExecutablePathFor(string? channel) =>
        channel == "nightly" && NightlyExecutablePath is { } nightly ? nightly : ExecutablePath;

    /// <summary>Raised after the installed engines change (an update or a nightly install), on the worker thread.</summary>
    public event Action? Changed;

    /// <summary>When GitHub last answered a check (successful or "already current").</summary>
    public DateTimeOffset? LastChecked { get { lock (sync) return state.LastCheck; } }

    /// <summary>True when an automatic check may contact GitHub: once a day, and not within an hour of a failure.</summary>
    public bool IsAutomaticCheckDue()
    {
        var now = clock.GetUtcNow();
        lock (sync) return Due(state.LastCheck, CheckInterval, now) && Due(state.LastAttempt, RetryAfterFailure, now);
    }

    private static bool Due(DateTimeOffset? last, TimeSpan interval, DateTimeOffset now) =>
        last is not { } at || at > now || now - at >= interval;

    /// <summary>
    /// Checks GitHub and installs a newer yt-dlp when one exists. Automatic calls do nothing unless
    /// <see cref="IsAutomaticCheckDue"/>; manual calls always check. Calls are serialized, never
    /// throw for network or verification problems (they return <see cref="EngineUpdateStatus.Failed"/>),
    /// and only throw <see cref="OperationCanceledException"/> when <paramref name="token"/> is cancelled.
    /// Progress reports the download fraction, or null while the size is unknown.
    /// </summary>
    public async Task<EngineUpdateResult> CheckAndUpdateAsync(bool manual = false, IProgress<double?>? progress = null,
        CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        string? staging = null, target = null, latest = null;
        try
        {
            await RefreshBundledVersionAsync(token);
            if (!manual && !IsAutomaticCheckDue()) return new(EngineUpdateStatus.NotDue, ActiveVersion);

            var now = clock.GetUtcNow();
            Mutate(s => s.LastAttempt = now);
            var release = ParseRelease(await GetTextAsync(new Uri(ReleaseApi), api: true, token));
            latest = release.Tag;
            if (ActiveVersion is { } current && CompareVersions(latest, current) <= 0)
            {
                Mutate(s => s.LastCheck = now);
                return new(EngineUpdateStatus.UpToDate, current, latest);
            }

            (staging, target) = await InstallAsync(release, DownloadBase, latest, progress, token);
            string folder = Path.GetFileName(target);

            // The switch: one atomic state.json replacement. The engine it supersedes is kept as
            // Previous because downloads that are running right now may still be using it.
            Mutate(s => { s.Previous = s.Active; s.Active = new(folder, latest); s.LastCheck = now; });
            target = null;
            PruneLocked();
            Changed?.Invoke();
            return new(EngineUpdateStatus.Updated, ActiveVersion, latest);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            return new(EngineUpdateStatus.Failed, ActiveVersion, latest, Describe(error));
        }
        finally
        {
            if (target != null) TryDelete(target);
            if (staging != null) TryDelete(staging);
            gate.Release();
        }
    }


    /// <summary>
    /// Downloads, verifies and installs the latest official nightly yt-dlp (macOS "Try latest
    /// fixes" / "Update latest fixes"), with the same guarantees as stable updates: the release's
    /// SHA2-256SUMS and GitHub's digest must agree with the download, the new yt-dlp must report
    /// the release's version, and only then does one atomic state.json replacement point the
    /// nightly channel at it. The previous nightly is kept for downloads still running from it.
    /// Never throws for network or verification problems (Failed, with Error and the previous
    /// nightly kept); returns UpToDate when the installed nightly is already the latest.
    /// <see cref="EngineUpdateResult.ActiveVersion"/> is the nightly version in use afterwards.
    /// Nightly is only installed when asked: there are no automatic nightly checks, as on macOS.
    /// </summary>
    public async Task<EngineUpdateResult> InstallNightlyAsync(IProgress<double?>? progress = null, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        string? staging = null, target = null, latest = null;
        InstallingNightly = true;
        Changed?.Invoke();
        try
        {
            var release = ParseRelease(await GetTextAsync(new Uri(NightlyReleaseApi), api: true, token), allowPrerelease: true);
            latest = release.Tag;
            // Already the latest, but only if it still starts: a damaged nightly (part of _internal
            // quarantined by an antivirus, say) is downloaded and installed again.
            if (ResolveNightly() is { } installed && CompareVersions(latest, installed.Version) <= 0
                && await StartsAsync(installed.Path, installed.Version, token))
            {
                nightlyValidated = installed.Version;
                return new(EngineUpdateStatus.UpToDate, installed.Version, latest);
            }
            (staging, target) = await InstallAsync(release, NightlyDownloadBase, latest, progress, token, "nightly-");
            string folder = Path.GetFileName(target);
            Mutate(s => { s.NightlyPrevious = s.NightlyActive; s.NightlyActive = new(folder, latest); });
            target = null;
            nightlyValidated = latest;
            PruneLocked();
            return new(EngineUpdateStatus.Updated, latest, latest);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            return new(EngineUpdateStatus.Failed, NightlyVersion, latest, Describe(error));
        }
        finally
        {
            if (target != null) TryDelete(target);
            if (staging != null) TryDelete(staging);
            InstallingNightly = false;
            gate.Release();
            Changed?.Invoke();
        }
    }

    private string? nightlyValidated;

    /// <summary>
    /// Proves the installed nightly still starts by asking for its version, once per launch (as
    /// macOS validates a persisted nightly choice). Returns the version, or null when nightly is
    /// not installed or does not run — the caller then falls back to stable.
    /// </summary>
    public async Task<string?> ValidateNightlyAsync(CancellationToken token = default)
    {
        if (ResolveNightly() is not { } nightly) return null;
        if (nightlyValidated == nightly.Version) return nightly.Version;
        if (!await StartsAsync(nightly.Path, nightly.Version, token)) return null;
        nightlyValidated = nightly.Version;
        return nightly.Version;
    }

    // True when the yt-dlp at `path` runs and reports `version`.
    private async Task<bool> StartsAsync(string path, string version, CancellationToken token)
    {
        try { return CompareVersions((await readVersion(path, token)).Trim(), version) == 0; }
        catch (Exception) when (!token.IsCancellationRequested) { return false; }
    }

    /// <summary>Reads the version of the stable yt-dlp in use (bundled or updated) if it is not known yet.</summary>
    public async Task<string?> RefreshVersionsAsync(CancellationToken token = default)
    {
        if (ActiveVersion is { } known) return known;
        await gate.WaitAsync(token);
        try { await RefreshBundledVersionAsync(token); }
        finally { gate.Release(); }
        Changed?.Invoke();
        return ActiveVersion;
    }

    // Shared by stable updates and nightly installs: download this system's build of exactly this
    // release, verify it against the release's own checksum list (and GitHub's digest), unpack it
    // into a new folder beside the others and prove it runs. Returns the staging and version
    // folders; the caller deletes staging and either adopts or deletes the version folder.
    private async Task<(string Staging, string Target)> InstallAsync(EngineRelease release, string downloadBase, string latest,
        IProgress<double?>? progress, CancellationToken token, string prefix = "")
    {
        var asset = SelectAsset(release.Assets.Keys, architecture, platform)
            ?? throw new EngineUpdateException(Tr.T("yt-dlp {0} has no {1} build for {2}.", latest, platform, architecture));
        string sums = await GetTextAsync(AssetUrl(downloadBase, latest, ChecksumsName), api: false, token);
        string expected = ParseSha256Sums(sums, asset.Name)
            ?? throw new EngineUpdateException(Tr.T("The official checksum list doesn't contain {0}.", asset.Name));
        if (release.Assets[asset.Name] is { } digest && digest != expected)
            throw new EngineUpdateException(Tr.T("GitHub and the official checksum list disagree about the yt-dlp download."));

        Directory.CreateDirectory(Root);
        string staging = Path.Combine(Root, "staging-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(staging);
        string target = Path.Combine(versionsPath, $"{prefix}{latest}-{Guid.NewGuid().ToString("N")[..8]}");
        try
        {
            string download = Path.Combine(staging, asset.Name);
            if (await DownloadAsync(AssetUrl(downloadBase, latest, asset.Name), download, progress, token) != expected)
                throw new EngineUpdateException(Tr.T("The downloaded yt-dlp failed its integrity check."));

            // The new version is unpacked beside the active one; nothing points at it until it is proven.
            Unpack(download, asset, target, platform);
            string reported = await readVersion(Path.Combine(target, executableName), token);
            if (CompareVersions(reported, latest) != 0)
                throw new EngineUpdateException(Tr.T("The downloaded yt-dlp reported version {0} instead of {1}.", Clip(reported), latest));
            return (staging, target);
        }
        catch
        {
            TryDelete(target);
            TryDelete(staging);
            throw;
        }
    }

    /// <summary>
    /// Checks right away if due, then every hour while the app runs; each pass only reaches GitHub
    /// when <see cref="IsAutomaticCheckDue"/>. Ends quietly when <paramref name="token"/> is cancelled.
    /// </summary>
    public async Task RunAutomaticChecksAsync(Action<EngineUpdateResult>? onResult = null, CancellationToken token = default)
    {
        try
        {
            PruneUnusedVersions();
            while (true)
            {
                var result = await CheckAndUpdateAsync(manual: false, progress: null, token);
                if (result.Status != EngineUpdateStatus.NotDue) onResult?.Invoke(result);
                await Task.Delay(TimeSpan.FromHours(1), clock, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>
    /// Removes engine folders that nothing points to: superseded versions (except the one replaced
    /// last), interrupted installs and earlier failed deletions. Skips quietly while an update runs.
    /// </summary>
    public void PruneUnusedVersions()
    {
        if (!gate.Wait(0)) return;
        try { PruneLocked(); }
        finally { gate.Release(); }
    }

    private void PruneLocked()
    {
        HashSet<string> keep;
        lock (sync)
            keep = new[] { state.Active?.Folder, state.Previous?.Folder, state.NightlyActive?.Folder, state.NightlyPrevious?.Folder }
                .OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in Subdirectories(versionsPath, "*"))
            if (!keep.Contains(Path.GetFileName(directory))) TryDelete(directory);
        foreach (string directory in Subdirectories(Root, "staging-*")) TryDelete(directory);
        foreach (string directory in Subdirectories(Path.Combine(Root, "trash"), "*")) DeleteQuietly(directory);
    }

    private static string[] Subdirectories(string path, string pattern)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path, pattern) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // Windows refuses to rename a folder while a file inside it is open or running, so a successful
    // rename proves no yt-dlp process is using that version, and none can start from it afterwards.
    // A folder still in use is left for the next prune.
    private void TryDelete(string directory)
    {
        string trash = Path.Combine(Root, "trash", Guid.NewGuid().ToString("N"));
        try
        {
            if (!Directory.Exists(directory)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
            Directory.Move(directory, trash);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        DeleteQuietly(trash);
    }

    private static void DeleteQuietly(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private (string Path, string? Version, bool Updated) Resolve()
    {
        lock (sync)
        {
            string? bundledVersion = bundledStamp != null && state.BundledStamp == bundledStamp ? state.BundledVersion : null;
            if (state.Active is { } active && IsPlainName(active.Folder))
            {
                string executable = Path.Combine(versionsPath, active.Folder, executableName);
                // An app update may ship a newer yt-dlp than the last engine update: the newer one wins.
                if (File.Exists(executable) && (bundledVersion == null || CompareVersions(active.Version, bundledVersion) is null or >= 0))
                    return (executable, active.Version, true);
            }
            return (BundledExecutable, bundledVersion, false);
        }
    }

    private (string Path, string Version)? ResolveNightly()
    {
        lock (sync)
        {
            if (state.NightlyActive is not { } nightly || !IsPlainName(nightly.Folder) || ParseVersion(nightly.Version) == null)
                return null;
            string executable = Path.Combine(versionsPath, nightly.Folder, executableName);
            return File.Exists(executable) ? (executable, nightly.Version) : null;
        }
    }

    private static bool IsPlainName(string name) =>
        name.Length > 0 && name == Path.GetFileName(name) && name is not ("." or "..")
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    // Reads the bundled version once per bundled file: hashing tells a new app build apart without
    // starting yt-dlp on every launch. Best effort; an unknown bundled version just favours updates.
    private async Task RefreshBundledVersionAsync(CancellationToken token)
    {
        try
        {
            string? stamp;
            lock (sync) stamp = bundledStamp;
            if (stamp == null)
            {
                if (!File.Exists(BundledExecutable)) return;
                await using (var stream = new FileStream(BundledExecutable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true))
                    stamp = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
                lock (sync) bundledStamp = stamp;
            }
            lock (sync)
                if (state.BundledStamp == stamp && state.BundledVersion != null) return;
            string version = (await readVersion(BundledExecutable, token)).Trim();
            if (ParseVersion(version) != null) Mutate(s => { s.BundledStamp = stamp; s.BundledVersion = version; });
        }
        catch (Exception) when (!token.IsCancellationRequested) { }
    }

    private static Uri AssetUrl(string downloadBase, string tag, string name) =>
        new(downloadBase + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(name));

    private static HttpRequestMessage Request(Uri url, bool api)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        // GitHub rejects API requests without a User-Agent; keep it generic.
        request.Headers.UserAgent.ParseAdd("Downbender");
        if (api)
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }
        return request;
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.OK) return;
        throw new EngineUpdateException(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            ? Tr.T("GitHub is limiting requests from this network. Try again later.")
            : Tr.T("GitHub returned HTTP {0}.", (int)response.StatusCode));
    }

    private async Task<string> GetTextAsync(Uri url, bool api, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(RequestTimeout);
        using var request = Request(url, api);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        EnsureSuccess(response);
        if (response.Content.Headers.ContentLength > MaxTextBytes)
            throw new EngineUpdateException(Tr.T("GitHub sent an unexpectedly large response."));
        return await response.Content.ReadAsStringAsync(limit.Token);
    }

    /// <summary>Streams the file to disk while hashing it; returns its lowercase SHA-256.</summary>
    private async Task<string> DownloadAsync(Uri url, string path, IProgress<double?>? progress, CancellationToken token)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        stall.CancelAfter(RequestTimeout);
        using var request = Request(url, api: false);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        EnsureSuccess(response);
        long total = response.Content.Headers.ContentLength ?? -1;
        if (total > MaxDownloadBytes) throw new EngineUpdateException(Tr.T("The yt-dlp download is unexpectedly large."));

        await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        long received = 0;
        int lastPercent = -1;
        progress?.Report(total > 0 ? 0 : null);
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            int read = await source.ReadAsync(buffer, stall.Token);
            if (read == 0) break;
            received += read;
            if (received > MaxDownloadBytes) throw new EngineUpdateException(Tr.T("The yt-dlp download is unexpectedly large."));
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), stall.Token);
            if (total > 0 && (int)(received * 100 / total) is var percent && percent != lastPercent)
            {
                lastPercent = percent;
                progress?.Report(Math.Min(1, (double)received / total));
            }
        }
        await output.FlushAsync(stall.Token);
        if (total >= 0 && received != total)
            throw new EngineUpdateException(Tr.T("The yt-dlp download ended early."));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>The program of a system's yt-dlp build, as Downbender installs it.</summary>
    public static string ExecutableFor(DesktopSystem platform) => platform == DesktopSystem.Linux ? "yt-dlp" : ExecutableName;

    /// <summary>
    /// Puts the download in <paramref name="target"/> as <see cref="ExecutableFor"/>. yt-dlp_win.zip
    /// holds yt-dlp.exe; yt-dlp_linux.zip holds yt-dlp_linux (the archive's name), renamed yt-dlp.
    /// </summary>
    internal static void Unpack(string download, EngineAsset asset, string target, DesktopSystem platform)
    {
        string executable = Path.Combine(target, ExecutableFor(platform));
        Directory.CreateDirectory(target);
        if (!asset.IsArchive) File.Move(download, executable);
        else
        {
            using (var archive = ZipFile.OpenRead(download))
            {
                if (archive.Entries.Sum(e => e.Length) > MaxExtractedBytes)
                    throw new EngineUpdateException(Tr.T("The yt-dlp archive is unexpectedly large."));
                // Throws for any entry that would land outside the target folder.
                archive.ExtractToDirectory(target);
            }
            string inside = platform == DesktopSystem.Linux ? Path.Combine(target, Path.GetFileNameWithoutExtension(asset.Name)) : executable;
            if (!File.Exists(inside))
                throw new EngineUpdateException(Tr.T("The yt-dlp archive doesn't contain {0}.", Path.GetFileName(inside)));
            if (inside != executable) File.Move(inside, executable);
        }
        // Zip archives and downloads may come without the execute bit.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static string Describe(Exception error) => error switch
    {
        EngineUpdateException => error.Message,
        HttpRequestException => Tr.T("Couldn't reach GitHub to update yt-dlp. {0}", error.Message),
        OperationCanceledException or TimeoutException => Tr.T("GitHub or yt-dlp took too long to respond."),
        JsonException => Tr.T("GitHub sent an unreadable description of the yt-dlp release."),
        InvalidDataException => Tr.T("The yt-dlp archive is damaged. {0}", error.Message),
        IOException or UnauthorizedAccessException => Tr.T("Couldn't install the yt-dlp update. {0}", error.Message),
        _ => error.Message
    };

    private static string Clip(string text) => text.Length <= 40 ? text.Trim() : text[..40].Trim() + "…";

    // ---- Persistence -------------------------------------------------------------------------

    private void Mutate(Action<EngineState> change)
    {
        lock (sync)
        {
            var next = state.Clone();
            change(next);
            Directory.CreateDirectory(Root);
            string temporary = statePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, next, Json);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, statePath, overwrite: true);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            state = next;
        }
    }

    // A missing or damaged state file only means "use the bundled engine"; it never stops the app.
    private static EngineState LoadState(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<EngineState>(File.ReadAllText(path)) ?? new() : new(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new();
        }
    }

    internal sealed class EngineState
    {
        public InstalledEngine? Active { get; set; }
        public InstalledEngine? Previous { get; set; }
        public InstalledEngine? NightlyActive { get; set; }
        public InstalledEngine? NightlyPrevious { get; set; }
        public DateTimeOffset? LastCheck { get; set; }
        public DateTimeOffset? LastAttempt { get; set; }
        public string? BundledStamp { get; set; }
        public string? BundledVersion { get; set; }
        public EngineState Clone() => (EngineState)MemberwiseClone();
    }

    internal sealed record InstalledEngine(string Folder, string Version);

    // ---- Pure helpers (public for the test runner) ---------------------------------------------

    /// <summary>Finds a file's checksum in a coreutils-style list ("hash  name" or "hash *name").</summary>
    public static string? ParseSha256Sums(string contents, string file)
    {
        foreach (string raw in contents.Split('\n'))
        {
            string line = raw.Trim();
            int split = line.IndexOfAny([' ', '\t']);
            if (split != 64) continue;
            string checksum = line[..split], name = line[split..].Trim();
            if (name.StartsWith('*')) name = name[1..];
            if (name == file && checksum.All(char.IsAsciiHexDigit)) return checksum.ToLowerInvariant();
        }
        return null;
    }

    /// <summary>Parses yt-dlp's date versions: YYYY.MM.DD with an optional fourth part (hotfix or nightly time).</summary>
    public static long[]? ParseVersion(string? text)
    {
        string[]? parts = text?.Trim().Split('.');
        if (parts is not { Length: 3 or 4 }) return null;
        var numbers = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            if (parts[i].Length is 0 or > 9 || !parts[i].All(char.IsAsciiDigit)
                || !long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
                return null;
        return numbers;
    }

    /// <summary>Numeric comparison of two yt-dlp versions; null if either is not a yt-dlp version.</summary>
    public static int? CompareVersions(string? left, string? right)
    {
        if (ParseVersion(left) is not { } a || ParseVersion(right) is not { } b) return null;
        for (int i = 0; i < 4; i++)
        {
            long x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>
    /// Prefers the directory build (yt-dlp_win.zip): the single-file yt-dlp.exe unpacks about 31 MB
    /// into %TEMP%\_MEI* on every start and leaves it behind whenever the process is killed (pause,
    /// cancel, quit), and its fresh files are rescanned on every launch. The single file is only a
    /// fallback for a release that lacks the archive.
    /// </summary>
    public static EngineAsset? SelectAsset(IEnumerable<string> names, Architecture architecture) =>
        SelectAsset(names, architecture, DesktopSystem.Windows);

    public static EngineAsset? SelectAsset(IEnumerable<string> names, Architecture architecture, DesktopSystem platform)
    {
        (string Archive, string Single)? candidates = (platform, architecture) switch
        {
            (DesktopSystem.Windows, Architecture.X64) => ("yt-dlp_win.zip", "yt-dlp.exe"),
            (DesktopSystem.Windows, Architecture.Arm64) => ("yt-dlp_win_arm64.zip", "yt-dlp_arm64.exe"),
            (DesktopSystem.Windows, Architecture.X86) => ("yt-dlp_win_x86.zip", "yt-dlp_x86.exe"),
            (DesktopSystem.Linux, Architecture.X64) => ("yt-dlp_linux.zip", "yt-dlp_linux"),
            (DesktopSystem.Linux, Architecture.Arm64) => ("yt-dlp_linux_aarch64.zip", "yt-dlp_linux_aarch64"),
            _ => null
        };
        if (candidates is not var (archive, single)) return null;
        var available = names.ToHashSet(StringComparer.Ordinal);
        return available.Contains(archive) ? new(archive, true) : available.Contains(single) ? new(single, false) : null;
    }

    /// <summary>
    /// Reads the tag and asset names/digests from GitHub's releases/latest response. Prereleases are
    /// refused unless <paramref name="allowPrerelease"/> (the nightly repository); drafts always are.
    /// </summary>
    public static EngineRelease ParseRelease(string json, bool allowPrerelease = false)
    {
        using var document = JsonDocument.Parse(json);
        var release = document.RootElement;
        string tag = release.TryGetProperty("tag_name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()!.Trim() : "";
        if (ParseVersion(tag) == null)
            throw new EngineUpdateException(Tr.T("GitHub reported an unexpected yt-dlp version: {0}", Clip(tag)));
        if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True
            || !allowPrerelease && release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
            throw new EngineUpdateException(Tr.T("yt-dlp {0} is not a stable release.", tag));

        var assets = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (release.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var asset in list.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var file)
                    || file.ValueKind != JsonValueKind.String || file.GetString() is not { Length: > 0 } fileName)
                    continue;
                string? digest = asset.TryGetProperty("digest", out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { } text && text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    ? text[7..].ToLowerInvariant() : null;
                assets[fileName] = digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit) ? digest : null;
            }
        return new(tag, assets);
    }

    /// <summary>Runs `yt-dlp --ignore-config --version` and returns the first line it prints.</summary>
    public static async Task<string> ReadVersionAsync(string executable, TimeSpan timeout, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--ignore-config");
        start.ArgumentList.Add("--version");
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException(Tr.T("Could not start yt-dlp."));
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            using var reap = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(reap.Token); }
            catch (OperationCanceledException) { }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException(Tr.T("yt-dlp took too long to report its version."));
        }
        string stdout = await output, stderr = await errors;
        if (process.ExitCode != 0)
        {
            string message = stderr.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault() ?? Tr.T("yt-dlp exited with code {0}.", process.ExitCode);
            throw new IOException(message[..Math.Min(300, message.Length)]);
        }
        return stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
            ?? throw new InvalidDataException(Tr.T("yt-dlp did not report a version."));
    }
}
