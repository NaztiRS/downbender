using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Downbender.Core;

public enum TransferState { Queued, Active, Paused, Complete, Failed, Cancelled }
public enum Output { File, Video, MP3, M4A, Opus }
public record Format(Output Kind, int? Height = null, bool Subtitles = false)
{
    public override string ToString() => Kind switch
    {
        Output.Video => Height is int h ? $"{h}p" : Tr.T("Maximum"),
        Output.File => Tr.T("Direct file"),
        _ => Kind.ToString()
    };
}

// Processing is set once FFmpeg post-processing (conversion, merge, remux) has started.
public record TransferProgress(double? Percent, string Detail, bool Processing = false);

/// <summary>The queue filters of the macOS sidebar (ACTIVE / PAUSED / COMPLETE / FAILED).</summary>
public enum QueueFilter { Active, Paused, Complete, Failed }

public static class QueueFilters
{
    /// <summary>
    /// As on macOS: Active counts running and waiting downloads, Failed includes links whose analysis
    /// failed, and cancelled downloads match no filter.
    /// </summary>
    public static bool Matches(this QueueFilter filter, Download job) => filter switch
    {
        QueueFilter.Active => job.State is TransferState.Queued or TransferState.Active,
        QueueFilter.Paused => job.State == TransferState.Paused,
        QueueFilter.Complete => job.State == TransferState.Complete,
        QueueFilter.Failed => job.State == TransferState.Failed,
        _ => false
    };

    /// <summary>The jobs matching any of the filters; every job when none is selected.</summary>
    public static IEnumerable<Download> Apply(IEnumerable<Download> jobs, IReadOnlyCollection<QueueFilter> filters) =>
        filters.Count == 0 ? jobs : jobs.Where(job => filters.Any(filter => filter.Matches(job)));
}

public sealed class Download : INotifyPropertyChanged
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Uri Url { get; init; }
    public required string Title { get; init; }
    // Settable so a download that is not running can move to another folder ("Choose folder…").
    public required string Folder
    {
        get => folder;
        set
        {
            folder = value;
            staging = null;
        }
    }
    private string folder = "";
    // Settable so "Choose quality…" can change the output of a download that is not running.
    public required Format Format { get; set; }
    public TransferState State { get; set; }
    public string? FilePath { get; set; }
    public string? Error { get; set; }
    /// <summary>
    /// A link whose analysis failed (macOS "Analysis error" card). It stays Failed with the error,
    /// keeps the link so the analysis can be retried, and never starts a download: its Format is a
    /// placeholder until the user chooses one.
    /// </summary>
    public bool NeedsAnalysis { get; init; }
    /// <summary>Engine channel ("stable" or "nightly") of the last yt-dlp attempt; null for direct files.</summary>
    public string? Engine { get; set; }
    /// <summary>yt-dlp version of the last attempt, when known.</summary>
    public string? EngineVersion { get; set; }
    /// <summary>What was actually delivered, e.g. "1080p · MP4" (macOS deliveredNote); null when unknown.</summary>
    public string? DeliveredNote { get; set; }
    /// <summary>The delivered file differs from the request (lower height, other container).</summary>
    public bool DeliveredMismatch { get; set; }
    /// <summary>The next (or last) attempt runs yt-dlp with detailed logging for the diagnostics report.</summary>
    public bool Diagnose { get; set; }
    /// <summary>Sanitized, bounded output of the last failed attempt; null when only Error is known.</summary>
    public string? Diagnostics { get; set; }
    /// <summary>Exit code of the last failed tool process, when known.</summary>
    public int? ExitCode { get; set; }
    /// <summary>
    /// The name format captured when the job was queued (macOS keeps each item's own), so changing
    /// it in Settings never renames a paused download's partial files; null uses the current one.
    /// </summary>
    public string? NameTemplate { get; set; }

    private string? staging;

    [JsonIgnore] public TransferProgress Progress { get; set; } = new(null, "");
    [JsonIgnore] public bool Stopping { get; set; }
    [JsonIgnore] public bool IsActive => State == TransferState.Active;
    [JsonIgnore] public bool IsPaused => State == TransferState.Paused;
    [JsonIgnore] public bool IsComplete => State == TransferState.Complete;
    [JsonIgnore] public bool IsFailed => State == TransferState.Failed;
    // Short, so yt-dlp's working names stay within MAX_PATH; a folder left by an earlier build is reused.
    [JsonIgnore] public string Staging => staging ??=
        Path.Combine(Folder, $".downbender-{Id:N}") is var legacy && Directory.Exists(legacy)
            ? legacy : Path.Combine(Folder, $".db-{Id:N}"[..16]);
    // FFmpeg writes converted and remuxed files straight to their final name, so interrupting it
    // would leave a truncated file. Such a job cannot be paused; cancelling discards everything.
    [JsonIgnore] public bool Processing => State == TransferState.Active && Progress.Processing;
    [JsonIgnore] public bool CanPause => !Stopping && (State == TransferState.Queued
                                                       || State == TransferState.Active && !Progress.Processing);
    [JsonIgnore] public bool CanCancel => !Stopping && State is TransferState.Queued or TransferState.Active or TransferState.Paused;
    // Whether the row's main button (ActionLabel) does anything right now.
    [JsonIgnore] public bool CanAct => !Stopping && !Processing;
    [JsonIgnore] public bool Settled => State is TransferState.Cancelled or TransferState.Complete or TransferState.Failed;
    // Only waiting work can change its turn: queued, or paused (its position decides when it resumes).
    [JsonIgnore] public bool CanReorder => !Stopping && State is TransferState.Queued or TransferState.Paused;
    // yt-dlp work, as opposed to a direct file: engines, diagnostics and "Choose quality…" apply to it.
    [JsonIgnore] public bool IsMedia => NeedsAnalysis || Format.Kind != Output.File;
    [JsonIgnore] public bool IsMismatch => State == TransferState.Complete && DeliveredMismatch;
    [JsonIgnore] public bool IsCancelled => State == TransferState.Cancelled;
    // The macOS quality chip ("1080p", "MP3"); direct files and analysis cards have none.
    [JsonIgnore] public string Chip => NeedsAnalysis || Format.Kind == Output.File ? "" : Format.ToString();
    /// <summary>The macOS row's state, beside its coloured dot: ACTIVE, PAUSED, DONE, ANALYSIS_ERROR…</summary>
    [JsonIgnore] public string StateLabel => State switch
    {
        TransferState.Queued => Tr.T("QUEUED"),
        TransferState.Active when Progress.Processing => Tr.T("FINALIZING"),
        TransferState.Active => Tr.T("ACTIVE"),
        TransferState.Paused => Tr.T("PAUSED"),
        TransferState.Complete => Tr.T("DONE"),
        TransferState.Failed when NeedsAnalysis => Tr.T("ANALYSIS_ERROR"),
        TransferState.Failed => Tr.T("FAILED"),
        _ => Tr.T("CANCELLED")
    };
    /// <summary>"YOUTUBE.COM / MEDIA / STABLE": the site, yt-dlp or a direct file, and the engine of the last attempt.</summary>
    [JsonIgnore] public string SourceLabel
    {
        get
        {
            string host = Url.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? Url.Host[4..] : Url.Host;
            var parts = new List<string> { host.ToUpperInvariant(), IsMedia ? Tr.T("MEDIA") : Tr.T("DIRECT") };
            if (IsMedia && Engine is { Length: > 0 } engine)
                parts.Add(engine == Preferences.StableChannel ? Tr.T("STABLE") : engine.ToUpperInvariant());
            return string.Join(" / ", parts);
        }
    }
    // As on macOS, failed and cancelled rows drop the progress bar; a finished one shows it full.
    [JsonIgnore] public bool ShowsBar => State is TransferState.Queued or TransferState.Active or TransferState.Paused or TransferState.Complete;
    /// <summary>The macOS row's caption: "72% · 23.47MiB/s · 00:18", "Paused · 30%", "Done · 1080p · MP4"…</summary>
    [JsonIgnore] public string StatusLine => State switch
    {
        TransferState.Queued => Tr.T("Queued"),
        TransferState.Active when Progress.Detail.Length == 0 => Progress.Processing ? Tr.T("Finalizing…") : Tr.T("Downloading…"),
        TransferState.Active => Progress.Detail.Replace("  ·  ", " · "),
        TransferState.Paused => Tr.T("Paused · {0}%", (int)Percent),
        TransferState.Complete => DeliveredNote is { Length: > 0 } note ? DeliveredMismatch ? note : Tr.T("Done · {0}", note) : Tr.T("Done"),
        TransferState.Failed => Detail,
        _ => Tr.T("Cancelled")
    };
    /// <summary>"Try latest fixes" or "Retry with stable" when switching engines may fix this failure.</summary>
    [JsonIgnore] public string? RecoveryLabel => Failure.EngineRecovery(this)?.ActionLabel;
    [JsonIgnore] public string ActionLabel => Stopping ? Tr.T("Stopping…") : Processing ? Tr.T("Finishing…") : State switch
    {
        TransferState.Complete => Tr.T("Show file"),
        TransferState.Paused => Tr.T("Resume"),
        TransferState.Failed when NeedsAnalysis => Tr.T("Retry analysis"),
        TransferState.Cancelled or TransferState.Failed => Tr.T("Retry"),
        _ => Tr.T("Pause")
    };
    [JsonIgnore] public double Percent => State == TransferState.Complete ? 100 : Progress.Percent ?? 0;
    [JsonIgnore] public bool Indeterminate => State == TransferState.Active && Progress.Percent == null;
    // The macOS status line: a short error (a friendly hint when one is known), or "Done" with
    // what was delivered; the full error and the file's path are in DetailTip.
    [JsonIgnore] public string Detail => State switch
    {
        TransferState.Failed => NeedsAnalysis ? Tr.T("Analysis error: {0}", Failure.Summary(Error)) : Tr.T("Error: {0}", Failure.Summary(Error)),
        TransferState.Complete when DeliveredNote is { Length: > 0 } note => DeliveredMismatch ? note : Tr.T("Done  ·  {0}", note),
        TransferState.Complete => Tr.T("Done"),
        TransferState.Active => Progress.Detail,
        _ => Url.Host
    };
    [JsonIgnore] public string DetailTip => State switch
    {
        TransferState.Failed => Error ?? Tr.T("Download failed"),
        TransferState.Complete => FilePath ?? Detail,
        _ => Detail
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    public void Notify() => PropertyChanged?.Invoke(this, new(null));
}

public enum QueueRecovery { None, Repaired, Reset }

/// <summary>
/// The outcome of opening the saved queue. A damaged file never stops the app: unreadable jobs are
/// left out (Repaired) or the queue starts empty (Reset), and the original bytes are kept in Copy.
/// </summary>
public sealed record SessionLoad(Session Session, QueueRecovery Recovery, int Discarded, string? Copy)
{
    /// <summary>A message to show once, or null when the queue loaded intact.</summary>
    public string? Notice => Recovery switch
    {
        QueueRecovery.None => null,
        QueueRecovery.Reset => Tr.T("The saved queue was damaged, so Downbender started with an empty queue.") + " " + Kept,
        _ => Discarded switch
        {
            0 => Tr.T("Part of the saved queue was damaged and has been reset."),
            1 => Tr.T("One saved download was damaged and could not be restored."),
            _ => Tr.T("{0} saved downloads were damaged and could not be restored.", Discarded)
        } + " " + Kept
    };

    private string Kept => Copy != null ? Tr.T("A copy of the old queue is in {0}", Copy) : Tr.T("A copy of the old queue could not be kept.");
}

public sealed class Session
{
    public bool Accepted { get; set; }
    public int Parallelism { get; set; } = 2;
    public string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public List<Download> Jobs { get; init; } = [];

    public static Session Load(string path) => Open(path).Session;

    /// <summary>
    /// Reads the saved queue. Throws only when the file exists but cannot be read (for example while
    /// another process holds it); damaged contents are recovered as described by the result.
    /// </summary>
    public static SessionLoad Open(string path)
    {
        if (!File.Exists(path)) return new(new(), QueueRecovery.None, 0, null);
        byte[] contents = File.ReadAllBytes(path);
        Session? session;
        int discarded = 0;
        bool damaged = false;
        try { session = Parse(contents, out discarded, out damaged); }
        catch (Exception error) when (error is JsonException or InvalidDataException) { session = null; }
        if (session != null && discarded == 0 && !damaged) return new(session, QueueRecovery.None, 0, null);
        // The next save replaces the file, so keep the original before anything else happens.
        string? copy = Files.PreserveDamaged(path, contents);
        return session == null
            ? new(new(), QueueRecovery.Reset, 0, copy)
            : new(session, QueueRecovery.Repaired, discarded, copy);
    }

    private static Session Parse(byte[] contents, out int discarded, out bool damaged)
    {
        // Notepad before Windows 10 1903 and PowerShell 5.1's "-Encoding UTF8" save a byte order
        // mark, which JsonDocument rejects. A queue edited by hand must not be thrown away for it.
        ReadOnlyMemory<byte> json = contents;
        if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid saved queue.");
        var session = new Session();
        discarded = 0;
        damaged = false;
        if (root.TryGetProperty(nameof(Accepted), out var accepted) && accepted.ValueKind is JsonValueKind.True or JsonValueKind.False)
            session.Accepted = accepted.GetBoolean();
        if (root.TryGetProperty(nameof(Parallelism), out var parallelism) && parallelism.ValueKind == JsonValueKind.Number
            && parallelism.TryGetInt32(out int limit))
            session.Parallelism = Math.Clamp(limit, 1, 4);
        if (root.TryGetProperty(nameof(Folder), out var folder) && folder.ValueKind == JsonValueKind.String
            && folder.GetString() is { } location && Path.IsPathFullyQualified(location))
            session.Folder = location;
        else damaged = true;
        if (!root.TryGetProperty(nameof(Jobs), out var jobs) || jobs.ValueKind != JsonValueKind.Array)
        {
            damaged = true;
            return session;
        }
        var seen = new HashSet<Guid>();
        foreach (var element in jobs.EnumerateArray())
        {
            if (Restore(element) is { } job && seen.Add(job.Id)) session.Jobs.Add(job);
            else discarded++;
        }
        return session;
    }

    private static Download? Restore(JsonElement element)
    {
        Download? job;
        try { job = element.Deserialize<Download>(); }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException
                                          or FormatException or ArgumentException) { return null; }
        if (job is null || !Links.IsWeb(job.Url) || job.Folder is null || !Path.IsPathFullyQualified(job.Folder)
            || job.Format is null || !Enum.IsDefined(job.State) || !Enum.IsDefined(job.Format.Kind) || job.Format.Height <= 0)
            return null;
        if (job.State is TransferState.Active or TransferState.Queued) job.State = TransferState.Paused;
        // A flat playlist entry can arrive without a title; name it after the site rather than drop it.
        if (!string.IsNullOrWhiteSpace(job.Title)) return job;
        return new Download
        {
            Id = job.Id, Url = job.Url, Title = job.Url.Host, Folder = job.Folder, Format = job.Format,
            State = job.State, FilePath = job.FilePath, Error = job.Error, NeedsAnalysis = job.NeedsAnalysis,
            Engine = job.Engine, EngineVersion = job.EngineVersion, DeliveredNote = job.DeliveredNote,
            DeliveredMismatch = job.DeliveredMismatch, Diagnose = job.Diagnose, Diagnostics = job.Diagnostics,
            ExitCode = job.ExitCode, NameTemplate = job.NameTemplate
        };
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        Files.WriteDurably(path, JsonSerializer.SerializeToUtf8Bytes(this));
    }
}

public interface ITransfer
{
    Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token);
    void Discard(Download job);
}

// All state changes run on the caller's UI context. A slot stays occupied until
// the worker has exited, including while stopping a child process on pause.
public sealed class TransferQueue(Session session, ITransfer engine)
{
    private readonly Dictionary<Guid, CancellationTokenSource> running = [];
    private bool closing;
    public event Action? Changed;
    /// <summary>
    /// A download completed or failed (not paused or cancelled). Raised on the UI context after the
    /// job's state changed, for completion notices.
    /// </summary>
    public event Action<Download>? Finished;
    public Task Idle => Task.WhenAll(tasks.ToArray());
    private readonly HashSet<Task> tasks = [];

    /// <summary>Running jobs in FFmpeg post-processing; pausing skips them and shutdown waits for them.</summary>
    public IReadOnlyList<Download> Finishing =>
        session.Jobs.Where(j => j.Processing && !j.Stopping && running.ContainsKey(j.Id)).ToList();

    public void Add(IEnumerable<Download> jobs)
    {
        session.Jobs.AddRange(jobs);
        Pump();
    }

    public void Pump()
    {
        foreach (var job in session.Jobs)
        {
            if (closing || running.Count >= session.Parallelism) break;
            if (job.State != TransferState.Queued || job.NeedsAnalysis) continue;
            var source = new CancellationTokenSource();
            running.Add(job.Id, source);
            job.State = TransferState.Active;
            job.Notify();
            var task = RunAsync(job, source);
            tasks.Add(task);
            _ = ForgetAsync(task);
        }
        Changed?.Invoke();
    }

    private async Task ForgetAsync(Task task)
    {
        await task;
        tasks.Remove(task);
    }

    private async Task RunAsync(Download job, CancellationTokenSource source)
    {
        await Task.Yield();
        var progress = new Progress<TransferProgress>(p =>
        {
            if (running.GetValueOrDefault(job.Id) != source || source.IsCancellationRequested) return;
            bool processing = job.Processing;
            job.Progress = p;
            job.Notify();
            if (job.Processing != processing) Changed?.Invoke(); // Pausing is no longer possible.
        });
        try
        {
            source.Token.ThrowIfCancellationRequested();
            job.FilePath = await engine.StartAsync(job, progress, source.Token);
            job.State = TransferState.Complete;
        }
        catch (Exception error)
        {
            if (!source.IsCancellationRequested)
            {
                job.Error = error.Message;
                if (error is ToolFailure failure)
                {
                    job.ExitCode = failure.ExitCode;
                    job.Diagnostics = DiagnosticReport.Bound(DiagnosticReport.Sanitize(failure.Output), DiagnosticReport.AttemptLimit);
                }
                job.State = TransferState.Failed;
            }
            else if (job.State == TransferState.Active) job.State = TransferState.Paused;
        }
        finally
        {
            running.Remove(job.Id);
            bool finished = !source.IsCancellationRequested && job.State is TransferState.Complete or TransferState.Failed;
            source.Dispose();
            job.Stopping = false;
            if (job.State == TransferState.Cancelled) engine.Discard(job);
            job.Notify();
            // A failing notice (banner, sound, notification) must not stop the next download from starting.
            try { if (finished) Finished?.Invoke(job); }
            catch (Exception) { }
            Pump();
        }
    }

    public void Stop(IEnumerable<Download> jobs, bool cancel = false)
    {
        foreach (var job in jobs.Where(j => cancel ? j.CanCancel : j.CanPause).ToList())
        {
            if (cancel) job.State = TransferState.Cancelled;
            if (running.TryGetValue(job.Id, out var source))
            {
                job.Stopping = true;
                source.Cancel();
            }
            else if (cancel) engine.Discard(job);
            else job.State = TransferState.Paused;
            job.Notify();
        }
        Changed?.Invoke();
    }

    // Links waiting for a new analysis are never started here: MainWindow analyses them again.
    public void Resume(IEnumerable<Download> jobs)
    {
        foreach (var job in jobs.Where(j => !j.Stopping && !j.NeedsAnalysis && (j.Settled || j.State == TransferState.Paused)
                     && j.State != TransferState.Complete))
        {
            if (job.Settled) Reset(job);
            job.State = TransferState.Queued;
            job.Error = null;
            job.Progress = new(null, "");
            job.Notify();
        }
        Pump();
    }

    /// <summary>
    /// Retries failed or cancelled downloads. With <paramref name="diagnose"/> the attempt runs with
    /// detailed logging (macOS "Retry with diagnostics"); otherwise any earlier request is dropped.
    /// </summary>
    public void Retry(IEnumerable<Download> jobs, bool diagnose = false)
    {
        var settled = jobs.Where(j => j.State is TransferState.Failed or TransferState.Cancelled && !j.NeedsAnalysis).ToList();
        foreach (var job in settled) job.Diagnose = diagnose && job.IsMedia;
        Resume(settled);
    }

    private static void Reset(Download job)
    {
        job.DeliveredNote = null;
        job.DeliveredMismatch = false;
        job.Diagnostics = null;
        job.ExitCode = null;
    }

    public void Remove(IEnumerable<Download> jobs)
    {
        foreach (var job in jobs.Where(j => j.Settled && !j.Stopping).ToList())
        {
            session.Jobs.Remove(job);
            engine.Discard(job);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// macOS "Clear finished": removes completed, failed and cancelled downloads from the list.
    /// Downloaded files are kept; running, waiting and paused work is untouched.
    /// </summary>
    public void ClearFinished() => Remove(session.Jobs.Where(j => j.Settled));

    /// <summary>Whether a job can change its turn now (see <see cref="Move"/>).</summary>
    public bool CanReorder(Download job) => job.CanReorder && session.Jobs.Contains(job);

    /// <summary>
    /// Changes which waiting download starts next, with the macOS (SwiftUI onMove) meaning of
    /// <paramref name="destination"/>: the position before which the job is inserted, counted in
    /// the list before the move (0 to Count). Only queued or paused jobs move; the order is saved
    /// with the queue. Returns false when nothing changed.
    /// </summary>
    public bool Move(Download job, int destination)
    {
        int from = session.Jobs.IndexOf(job);
        if (from < 0 || !job.CanReorder || destination < 0 || destination > session.Jobs.Count) return false;
        int index = destination > from ? destination - 1 : destination;
        if (index == from) return false;
        session.Jobs.RemoveAt(from);
        session.Jobs.Insert(index, job);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Moves a waiting job one place up (-1) or down (+1), the keyboard alternative to dragging.</summary>
    public bool Step(Download job, int direction)
    {
        int from = session.Jobs.IndexOf(job);
        return from >= 0 && direction != 0 && Move(job, direction < 0 ? from - 1 : from + 2);
    }

    /// <summary>
    /// "Choose quality…" and "Choose folder…": gives a download that is not running another output
    /// or folder and queues it. Partial files of the previous attempt are discarded first, since
    /// they cannot be continued. Returns false for running, finished or analysis-only jobs.
    /// </summary>
    public bool Reconfigure(Download job, Format? format = null, string? folder = null)
    {
        if (job.Stopping || job.NeedsAnalysis || running.ContainsKey(job.Id) || !session.Jobs.Contains(job)
            || job.State is TransferState.Active or TransferState.Complete
            || format is { Kind: Output.File } && job.Format.Kind != Output.File) return false;
        engine.Discard(job);
        if (format != null) job.Format = format;
        if (folder != null) job.Folder = folder;
        job.Diagnose = false;
        Reset(job);
        if (job.State == TransferState.Queued) job.Notify();
        Resume([job]);
        return true;
    }

    /// <summary>
    /// Puts <paramref name="replacements"/> where <paramref name="job"/> was, for a link analysed
    /// again (its card becomes the chosen downloads). The replaced job must not be running.
    /// </summary>
    public bool Replace(Download job, IReadOnlyCollection<Download> replacements)
    {
        int index = session.Jobs.IndexOf(job);
        if (index < 0 || job.Stopping || running.ContainsKey(job.Id)) return false;
        session.Jobs.RemoveAt(index);
        engine.Discard(job);
        session.Jobs.InsertRange(index, replacements);
        Pump();
        return true;
    }

    /// <summary>
    /// Pauses everything and completes when every worker has exited. Post-processing is allowed to
    /// finish unless <paramref name="interrupt"/> is set; an interrupted job resumes paused and
    /// redoes its conversion. Calling again with interrupt stops conversions that are still running.
    /// </summary>
    public Task ShutdownAsync(bool interrupt = false)
    {
        closing = true;
        Stop(session.Jobs);
        if (interrupt)
        {
            foreach (var job in Finishing)
            {
                job.Stopping = true;
                running[job.Id].Cancel();
                job.Notify();
            }
            Changed?.Invoke();
        }
        return Idle;
    }
}
