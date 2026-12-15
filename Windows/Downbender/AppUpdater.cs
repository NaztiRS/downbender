using Velopack;
using Velopack.Sources;

namespace Downbender;

/// <summary>
/// Downbender's own updates through Velopack and GitHub Releases. Velopack installs per user without
/// administrator rights, so a newer release can be downloaded in the background and swapped in when
/// the app restarts or exits.
///
/// Everything here is a no-op unless this copy was installed by Velopack (Setup.exe or Velopack's
/// Portable.zip): development runs, tests and the old hand-made ZIP never try to update themselves.
/// <see cref="Changed"/> is raised on whichever thread made the change; marshal to the UI thread.
///
/// As on macOS, "Automatically update Downbender" (<see cref="AutoUpdate"/>) decides what the daily
/// check does: when on, a newer release is downloaded right away and waits for a restart; when
/// off, the check only finds it (<see cref="Phase.Available"/>) and "Update now"
/// (<see cref="DownloadAvailableAsync"/>) downloads it.
/// </summary>
public sealed class AppUpdater
{
    public const string RepositoryUrl = "https://github.com/NaztiRS/downbender";
    public static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    /// <summary>
    /// Available: a newer release was found but not downloaded (automatic updates are off).
    /// </summary>
    public enum Phase { Unavailable, Idle, Checking, Downloading, UpToDate, ReadyToApply, Failed, Available }

    private readonly UpdateManager? manager;
    private readonly SemaphoreSlim gate = new(1, 1);
    private VelopackAsset? pending;
    private UpdateInfo? available;

    /// <summary>The version Velopack just installed when it restarted the app after an update.</summary>
    public static string? RestartedVersion { get; private set; }

    /// <summary>Velopack's OnRestarted hook (see App.Main).</summary>
    internal static void Restarted(SemanticVersion version) => RestartedVersion = version.ToString();

    public AppUpdater() : this(TryCreateManager()) { }

    internal AppUpdater(UpdateManager? manager)
    {
        try
        {
            if (manager is { IsInstalled: true })
            {
                this.manager = manager;
                pending = manager.UpdatePendingRestart;
            }
        }
        catch (Exception)
        {
            // A damaged installation layout must never stop the app; it just stops updating.
            this.manager = null;
            pending = null;
        }
        State = this.manager == null ? Phase.Unavailable : pending != null ? Phase.ReadyToApply : Phase.Idle;
        AvailableVersion = pending?.Version?.ToString();
    }

    private static UpdateManager? TryCreateManager()
    {
        try { return new UpdateManager(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false)); }
        catch (Exception) { return null; }
    }

    /// <summary>True only for a Velopack installation; every other member is inert otherwise.</summary>
    public bool IsInstalled => manager != null;
    public bool IsPortable => manager?.IsPortable == true;
    public string? CurrentVersion => manager?.CurrentVersion?.ToString();

    public Phase State { get; private set; }
    /// <summary>The newer version found, being downloaded or ready to apply (the latest of these).</summary>
    public string? AvailableVersion { get; private set; }
    /// <summary>
    /// The version downloaded and waiting to be installed, or null. It can be older than
    /// <see cref="AvailableVersion"/> when a later check found another release.
    /// </summary>
    public string? ReadyVersion => pending?.Version?.ToString();
    /// <summary>Download progress 0–100 while <see cref="State"/> is <see cref="Phase.Downloading"/>.</summary>
    public int Progress { get; private set; }
    public string? Error { get; private set; }
    public DateTimeOffset? LastChecked { get; private set; }
    /// <summary>True when an update has been downloaded and will be applied on restart or exit.</summary>
    public bool IsReadyToApply => pending != null;

    public event EventHandler? Changed;

    /// <summary>
    /// Whether automatic checks download what they find (Preferences.AutoUpdate). Read at every
    /// check. Null keeps the behaviour of builds before the setting: always download.
    /// </summary>
    public Func<bool>? AutoUpdate { get; set; }

    private bool Downloads => AutoUpdate?.Invoke() ?? true;

    /// <summary>
    /// macOS "Check for updates": checks GitHub Releases and downloads a newer release only when
    /// <paramref name="download"/> is true; otherwise a newer release leaves <see cref="State"/> at
    /// <see cref="Phase.Available"/> with <see cref="AvailableVersion"/>. Returns true when an update
    /// is ready to apply. Never throws for network or package errors; only for cancellation.
    /// </summary>
    public async Task<bool> CheckAsync(bool download, CancellationToken token = default)
    {
        if (manager == null) return false;
        if (!await gate.WaitAsync(0, token)) return pending != null;
        try
        {
            Error = null;
            Set(Phase.Checking);
            var update = await manager.CheckForUpdatesAsync();
            LastChecked = DateTimeOffset.UtcNow;
            token.ThrowIfCancellationRequested();
            if (update == null)
            {
                available = null;
                Set(pending != null ? Phase.ReadyToApply : Phase.UpToDate);
                return pending != null;
            }

            var target = update.TargetFullRelease;
            if (!download && (pending == null || target.Version > pending.Version))
            {
                available = update;
                AvailableVersion = target.Version.ToString();
                Set(Phase.Available);
                return pending != null;
            }
            if (pending == null || target.Version > pending.Version)
            {
                AvailableVersion = target.Version.ToString();
                Progress = 0;
                Set(Phase.Downloading);
                await manager.DownloadUpdatesAsync(update, percent =>
                {
                    Progress = Math.Clamp(percent, 0, 100);
                    Changed?.Invoke(this, EventArgs.Empty);
                }, token);
                pending = target;
                available = null;
            }
            Set(Phase.ReadyToApply);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Set(pending != null ? Phase.ReadyToApply : available != null ? Phase.Available : Phase.Idle);
            throw;
        }
        catch (Exception error)
        {
            Error = error.Message;
            Set(Phase.Failed);
            return pending != null;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// macOS "Update now": checks again and downloads the newer stable release (deltas when
    /// possible). Returns true when an update is ready to apply. Never throws for network or
    /// package errors (see <see cref="Error"/>); throws only when <paramref name="token"/> is cancelled.
    /// A call made while another check runs returns at once with the current readiness.
    /// </summary>
    public Task<bool> DownloadAvailableAsync(CancellationToken token = default) => CheckAsync(download: true, token);

    /// <summary>
    /// Checks once a day while the app runs, starting after <paramref name="initialDelay"/> so the
    /// first check doesn't compete with startup; downloads what it finds only while
    /// <see cref="AutoUpdate"/> allows it. Ends quietly when <paramref name="token"/> is cancelled.
    /// </summary>
    public async Task RunAutomaticChecksAsync(TimeSpan initialDelay, CancellationToken token = default)
    {
        if (manager == null) return;
        try
        {
            await Task.Delay(initialDelay, token);
            while (true)
            {
                await CheckAsync(Downloads, token);
                await Task.Delay(CheckInterval, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>
    /// Exits immediately, applies the downloaded update and starts Downbender again. Save the queue
    /// and stop transfers first. Does nothing when no update is ready.
    /// </summary>
    public void ApplyAndRestart()
    {
        if (manager == null || pending == null) return;
        // The window is already closed and the queue saved: if the updater cannot start, the app
        // simply exits, and the next launch offers the same update again.
        try { manager.ApplyUpdatesAndRestart(pending); }
        catch (Exception error) { Error = error.Message; }
    }

    /// <summary>
    /// Hands the downloaded update to Velopack's updater, which waits for this process to exit and
    /// then installs it silently without reopening the app. Call it as the very last step of a normal
    /// shutdown, after the queue is saved: the updater gives up if the process is still running 60
    /// seconds later, and the update is then offered again on the next launch.
    /// </summary>
    public void ApplyOnExit()
    {
        if (manager == null || pending == null) return;
        try { manager.WaitExitThenApplyUpdates(pending, silent: true, restart: false); }
        catch (Exception) { } // Never block shutdown; the next launch finds the update still pending.
    }

    private void Set(Phase phase)
    {
        State = phase;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
