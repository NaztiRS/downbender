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
        Output.Video => Height is int h ? $"{h}p" : "Maximum",
        Output.File => "Direct file",
        _ => Kind.ToString()
    };
}

// Processing is set once FFmpeg post-processing (conversion, merge, remux) has started.
public record TransferProgress(double? Percent, string Detail, bool Processing = false);

public sealed class Download : INotifyPropertyChanged
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Uri Url { get; init; }
    public required string Title { get; init; }
    public required string Folder { get; init; }
    public required Format Format { get; init; }
    public TransferState State { get; set; }
    public string? FilePath { get; set; }
    public string? Error { get; set; }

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
    [JsonIgnore] public string ActionLabel => Stopping ? "Stopping…" : Processing ? "Finishing…" : State switch
    {
        TransferState.Complete => "Show file",
        TransferState.Paused => "Resume",
        TransferState.Cancelled or TransferState.Failed => "Retry",
        _ => "Pause"
    };
    [JsonIgnore] public double Percent => State == TransferState.Complete ? 100 : Progress.Percent ?? 0;
    [JsonIgnore] public bool Indeterminate => State == TransferState.Active && Progress.Percent == null;
    [JsonIgnore] public string Detail => State switch
    {
        TransferState.Failed => Error ?? "Download failed",
        TransferState.Complete => FilePath ?? "",
        TransferState.Active => Progress.Detail,
        _ => Url.Host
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
        QueueRecovery.Reset => "The saved queue was damaged, so Downbender started with an empty queue." + Kept,
        _ => Discarded switch
        {
            0 => "Part of the saved queue was damaged and has been reset.",
            1 => "One saved download was damaged and could not be restored.",
            _ => $"{Discarded} saved downloads were damaged and could not be restored."
        } + Kept
    };

    private string Kept => Copy != null ? $" A copy of the old queue is in {Copy}" : " A copy of the old queue could not be kept.";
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
        string? copy = Preserve(path, contents);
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
            State = job.State, FilePath = job.FilePath, Error = job.Error
        };
    }

    private static string? Preserve(string path, byte[] contents)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int index = 0; index < 100; index++)
        {
            string copy = Path.Combine(folder,
                $"{Path.GetFileNameWithoutExtension(path)}.corrupt-{stamp}{(index == 0 ? "" : $"-{index}")}.json");
            try
            {
                using var stream = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
                return copy;
            }
            catch (IOException) when (File.Exists(copy)) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
        return null;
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
            if (job.State != TransferState.Queued) continue;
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
                job.State = TransferState.Failed;
            }
            else if (job.State == TransferState.Active) job.State = TransferState.Paused;
        }
        finally
        {
            running.Remove(job.Id);
            source.Dispose();
            job.Stopping = false;
            if (job.State == TransferState.Cancelled) engine.Discard(job);
            job.Notify();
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

    public void Resume(IEnumerable<Download> jobs)
    {
        foreach (var job in jobs.Where(j => !j.Stopping && (j.Settled || j.State == TransferState.Paused)
                     && j.State != TransferState.Complete))
        {
            job.State = TransferState.Queued;
            job.Error = null;
            job.Progress = new(null, "");
            job.Notify();
        }
        Pump();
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
