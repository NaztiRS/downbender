using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Downbender.Core;

/// <param name="Duration">Seconds, from a flat playlist entry; null when the site leaves it out.</param>
public record Entry(Uri Url, string Title, double? Duration = null);

public record Probe(string Title, List<Entry> Entries, List<Format> Formats, bool Subtitles, bool Playlist)
{
    /// <summary>Creator subtitle languages of a single video, sorted (macOS subtitleLanguages); empty for playlists.</summary>
    public IReadOnlyList<string> SubtitleLanguages { get; init; } = [];

    /// <summary>
    /// Approximate bytes per listed video height, for the download profile that height uses
    /// (macOS approxSizeBytes). Only heights whose streams all declare a size have one.
    /// </summary>
    public IReadOnlyDictionary<Format, long> Sizes { get; init; } = new Dictionary<Format, long>();

    /// <summary>
    /// The "~size" of a choice in the chooser, as macOS approxDownloadSize: a listed height's own
    /// estimate, or the height the download falls back to; Maximum only when it uses an MKV height
    /// above 1080p (the estimates up to 1080p describe the MP4 profile). Null for audio and unknowns.
    /// </summary>
    public long? ApproximateSize(Format format)
    {
        if (format.Kind != Output.Video) return null;
        var heights = Formats.Where(f => f.Kind == Output.Video && f.Height != null).Select(f => f.Height!.Value).ToList();
        int? height;
        if (format.Height is not int requested) height = heights.Count > 0 && heights.Max() > 1080 ? heights.Max() : null;
        else
        {
            var below = heights.Where(h => h <= requested).ToList();
            // A high ceiling keeps the MKV profile even when it falls back below 1440p.
            height = below.Count > 0 && (requested <= 1080 || below.Max() > 1080) ? below.Max() : null;
        }
        return height is int h && Sizes.TryGetValue(new Format(Output.Video, h), out long bytes) ? bytes : null;
    }

    public static Probe Parse(Uri uri, string json)
    {
        using var data = JsonDocument.Parse(json);
        var root = data.RootElement;
        static string? Field(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static double? Number(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) ? number : null;
        // Flat playlist entries can carry an empty title, which would make the saved job invalid.
        static string? Title(JsonElement element) => Field(element, "title") is { } title && !string.IsNullOrWhiteSpace(title)
            ? title : null;

        var title = Title(root) ?? uri.Host;
        var entries = new List<Entry>();
        var formats = new List<Format>();
        var languages = new List<string>();
        var sizes = new Dictionary<Format, long>();
        var playlist = root.TryGetProperty("entries", out var items) && items.ValueKind == JsonValueKind.Array;
        bool audio = true, video = true, subs = playlist;
        if (playlist)
        {
            foreach (var item in items.EnumerateArray())
            {
                var link = Field(item, "webpage_url") ?? Field(item, "url");
                if (link == null && Field(item, "ie_key") == "Youtube" && Field(item, "id") is string id)
                    link = "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(id);
                if (Uri.TryCreate(link, UriKind.Absolute, out var url) && Links.IsWeb(url))
                    entries.Add(new(url, Title(item) ?? url.Host, Number(item, "duration")));
            }
            if (entries.Count == 0) throw new InvalidDataException(Tr.T("No downloadable playlist entries found."));
            formats.AddRange(new[] { 2160, 1440, 1080, 720, 480, 360 }.Select(h => new Format(Output.Video, h)));
        }
        else
        {
            entries.Add(new(uri, title, Number(root, "duration")));
            if (root.TryGetProperty("formats", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                var heights = new HashSet<int>();
                audio = video = false;
                foreach (var stream in streams.EnumerateArray())
                {
                    if (Field(stream, "acodec") != "none") audio = true;
                    if (Field(stream, "vcodec") != "none") video = true;
                    if (Field(stream, "vcodec") != "none" && stream.TryGetProperty("height", out var value)
                        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int h) && h > 0)
                        heights.Add(h);
                }
                formats.AddRange(heights.OrderDescending().Select(h => new Format(Output.Video, h)));
                foreach (var (height, bytes) in StreamSizes.Estimate(streams, heights)) sizes[new Format(Output.Video, height)] = bytes;
            }
            // live_chat is a chat replay, not a subtitle; automatic captions are left out, as on macOS.
            if (root.TryGetProperty("subtitles", out var tracks) && tracks.ValueKind == JsonValueKind.Object)
                languages.AddRange(tracks.EnumerateObject().Select(track => track.Name).Where(name => name != "live_chat")
                    .Distinct().Order(StringComparer.Ordinal));
            subs = languages.Count > 0;
        }
        if (video) formats.Insert(0, new(Output.Video));
        if (audio) formats.AddRange([new(Output.MP3), new(Output.M4A), new(Output.Opus)]);
        if (formats.Count == 0) throw new InvalidDataException(Tr.T("No downloadable formats found."));
        return new(title, entries, formats, subs, playlist) { SubtitleLanguages = languages, Sizes = sizes };
    }
}

/// <summary>
/// Approximate download sizes per height from yt-dlp's format list, as macOS FormatParser: the
/// stream each download profile would pick (AVC1 or progressive MP4 with M4A audio up to 1080p,
/// original codecs with the best audio above), never an invented number when a size is missing.
/// </summary>
internal static class StreamSizes
{
    private sealed record Stream(int? Height, string? Video, string? Audio, string? Ext, double Bitrate, long? Bytes, bool Hls);

    public static Dictionary<int, long> Estimate(JsonElement streams, IEnumerable<int> heights)
    {
        var all = streams.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object).Select(Read).ToList();
        var audioOnly = all.Where(s => (s.Video ?? "none") == "none" && (s.Audio ?? "none") != "none").ToList();
        var bestAudio = Best(audioOnly);
        var bestM4a = Best(audioOnly.Where(s => s.Ext == "m4a"));
        var result = new Dictionary<int, long>();
        foreach (int height in heights)
        {
            var candidates = all.Where(s => s.Height == height && s.Video != "none").ToList();
            Stream? selected;
            Stream? audio;
            if (height <= 1080)
            {
                // The compatible selector prefers AVC1, then progressive MP4; a larger VP9 stream
                // must not skew the estimate of a row that promises MP4.
                selected = Best(candidates.Where(s => s.Video?.StartsWith("avc1", StringComparison.Ordinal) == true))
                    ?? Best(candidates.Where(s => s.Ext == "mp4" && s.Audio != "none")) ?? Best(candidates);
                audio = bestM4a;
            }
            else
            {
                selected = Best(candidates.Where(s => s.Audio == "none")) ?? Best(candidates.Where(s => s.Audio != "none"));
                audio = bestAudio;
            }
            if (selected?.Bytes is not long video) continue;
            // Anything but yt-dlp's explicit "none" may already carry its audio.
            if (selected.Audio != "none") result[height] = video;
            else if (audio?.Bytes is long sound) result[height] = video + sound;
        }
        return result;
    }

    private static Stream Read(JsonElement s)
    {
        string? Text(string key) => s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        long? Size(string key) => s.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            && v.TryGetDouble(out double d) && d > 0 && d < long.MaxValue ? (long)d : null;
        int? height = s.TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number && h.TryGetInt32(out int value) ? value : null;
        double bitrate = s.TryGetProperty("tbr", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out double rate) ? rate : 0;
        return new(height, Text("vcodec"), Text("acodec"), Text("ext"), bitrate, Size("filesize") ?? Size("filesize_approx"),
            Text("protocol")?.Contains("m3u8", StringComparison.Ordinal) == true);
    }

    // -S proto prefers direct streams over HLS; -S br breaks ties by the higher bitrate.
    private static Stream? Best(IEnumerable<Stream> candidates) =>
        candidates.Aggregate((Stream?)null, (best, next) =>
            best == null || (best.Hls != next.Hls ? best.Hls : next.Bitrate > best.Bitrate) ? next : best);
}

/// <summary>
/// What a finished download actually delivered (macOS deliveredNote), read from yt-dlp's own
/// description of the file it wrote. <see cref="Text"/> is the row's note, e.g. "1080p · MP4",
/// "Requested 1080p, got 720p · MP4" or "MP4 unavailable; saved as MKV · 1080p".
/// </summary>
public sealed record DeliveryNote(Format Requested, int? Height, int? Width, string Container, bool SavedAsMkv)
{
    /// <summary>The file differs from the request: a lower height, or MKV instead of MP4.</summary>
    public bool Mismatch => SavedAsMkv || Requested is { Kind: Output.Video, Height: int wanted } && Height is int got && got != wanted;

    /// <summary>The row's note; null for audio, whose container is the request itself (as on macOS).</summary>
    public string? Text
    {
        get
        {
            if (Requested.Kind != Output.Video) return null;
            string? quality = Height is int h ? $"{h}p" : null;
            if (SavedAsMkv) return Tr.T("MP4 unavailable; saved as MKV") + (quality != null ? " · " + quality : "");
            if (Requested.Height is int wanted && Height is int got && got != wanted)
                return Tr.T("Requested {0}p, got {1}p · {2}", wanted, got, Container);
            return quality != null ? $"{quality} · {Container}" : Container;
        }
    }

    /// <summary>
    /// Reads the "DBINFO|height|width|ext" line printed after the move; yt-dlp writes "NA" for
    /// unknown fields. Returns null when the line is not one of ours.
    /// </summary>
    public static DeliveryNote? Parse(Format requested, string line, bool savedAsMkv = false)
    {
        if (!line.StartsWith("DBINFO|", StringComparison.Ordinal) || line.Split('|') is not [_, var height, var width, var ext])
            return null;
        static int? Number(string text) =>
            int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0 ? value : null;
        string container = ext.Trim().ToLowerInvariant() switch
        {
            "opus" => "Opus",
            { Length: > 0 and <= 5 } known when known != "na" && known.All(char.IsAsciiLetterOrDigit) => known.ToUpperInvariant(),
            _ => requested.Kind == Output.Video ? (requested.Height is <= 1080 && !savedAsMkv ? "MP4" : "MKV") : requested.Kind.ToString()
        };
        return new(requested, Number(height), Number(width), container, savedAsMkv);
    }
}

/// <summary>
/// Runs yt-dlp for analysis and downloads, as macOS ProbeService/DownloadCoordinator do:
/// <list type="bullet">
/// <item>Analysis retries silently up to 3 times, 2 s apart, when the failure is transient
/// (HTTP 403, DNS, a dropped or timed-out connection, the 90-second limit).</item>
/// <item>A download retries up to 3 times, 3 s apart, on transient failures and stalls (no output
/// for 120 s); the last attempt asks YouTube for its TV client, which dodges persistent 403s. A
/// 1080p-or-lower MP4 request that the site cannot serve is retried once as MKV.</item>
/// <item>Each process uses the engine channel of the attempt (see <see cref="UseEngineNextAttempt"/>),
/// the browser cookies and the name format from <see cref="Preferences"/>.</item>
/// </list>
/// </summary>
public sealed class MediaClient
{
    public static readonly TimeSpan AnalysisTimeout = TimeSpan.FromSeconds(90);
    public const int AnalysisAttempts = 3, DownloadAttempts = 3;

    private static int tidied;
    private readonly string tools;
    private readonly Func<string>? executable;
    private readonly EngineUpdater? engine;
    private readonly Preferences? preferences;
    private readonly ConcurrentDictionary<Guid, string> nextEngine = new();
    private readonly ConcurrentDictionary<Guid, DeliveryNote> delivered = new();

    /// <param name="tools">Folder with the bundled yt-dlp, FFmpeg, FFprobe and Deno.</param>
    /// <param name="executable">
    /// Chooses the stable yt-dlp to start, read before every process (for example an updated
    /// engine); null uses the bundled one. Cookies, name format and nightly are not used.
    /// </param>
    public MediaClient(string tools, Func<string>? executable = null)
    {
        this.tools = tools;
        this.executable = executable;
    }

    /// <summary>
    /// The app's client: stable comes from <paramref name="engine"/> (bundled or updated), nightly
    /// from its installed nightly; the channel, browser cookies and name format are read from
    /// <paramref name="preferences"/> before every process, so a Settings change applies to the
    /// very next analysis or download. Either may be null.
    /// </summary>
    public MediaClient(string tools, EngineUpdater? engine, Preferences? preferences)
    {
        this.tools = tools;
        this.engine = engine;
        this.preferences = preferences;
        if (engine != null) executable = () => engine.ExecutablePath;
    }

    /// <summary>Pause between automatic attempts; shortened by tests.</summary>
    public TimeSpan AnalysisRetryDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan DownloadRetryDelay { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>A download with no yt-dlp output for this long is stopped and retried.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The name format of a job. By default the current <see cref="Preferences.NameTemplate"/>;
    /// set it to read a template captured when the job was queued (macOS keeps each item's own),
    /// so a Settings change never renames a paused download's partial files.
    /// </summary>
    public Func<Download, string?>? TemplateFor { get; set; }

    /// <summary>A delivery was read: raised on the worker thread before DownloadAsync returns.</summary>
    public event Action<Download, DeliveryNote>? Delivered;

    private static string Executable(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");
    private string Binary(string name) => Path.Combine(tools, Executable(name));

    /// <summary>
    /// The bundled yt-dlp. scripts/bundle-desktop.py unpacks yt-dlp's directory build straight into
    /// tools (tools\yt-dlp.exe beside tools\_internal), so the path is the same as the single-file
    /// build's and either works.
    /// </summary>
    public static string BundledYtDlp(string tools) => Path.Combine(tools, Executable("yt-dlp"));

    /// <summary>The stable yt-dlp new processes start.</summary>
    public string YtDlp => executable?.Invoke() ?? BundledYtDlp(tools);

    /// <summary>The channel new processes use unless an attempt asks for another: Preferences.EngineChannel or stable.</summary>
    public string SelectedChannel => preferences?.EngineChannel ?? Preferences.StableChannel;

    /// <summary>
    /// The executable and version for a channel. Nightly falls back to stable when it is not
    /// installed (or there is no EngineUpdater), and the returned channel says so.
    /// </summary>
    public EngineInfo Resolve(string? channel, out string path)
    {
        if (channel == Preferences.NightlyChannel && engine?.NightlyExecutablePath is { } nightly)
        {
            path = nightly;
            return new(Preferences.NightlyChannel, engine.NightlyVersion);
        }
        path = YtDlp;
        return new(Preferences.StableChannel, engine?.ActiveVersion);
    }

    /// <summary>
    /// Raised (on the worker thread) when the nightly yt-dlp no longer starts: the operation runs with
    /// stable instead, and the app should switch the saved choice back to stable, as macOS does.
    /// </summary>
    public event Action? NightlyFailed;

    // The engine for one operation. The nightly is proven to start once per launch (EngineUpdater
    // caches the answer), since a damaged one would fail every analysis and download.
    internal async Task<(EngineInfo Info, string Path)> ResolveAsync(string channel, CancellationToken token)
    {
        var info = Resolve(channel, out string path);
        if (info.Channel != Preferences.NightlyChannel || engine == null || await engine.ValidateNightlyAsync(token) != null)
            return (info, path);
        token.ThrowIfCancellationRequested();
        NightlyFailed?.Invoke();
        info = Resolve(Preferences.StableChannel, out path);
        return (info, path);
    }

    /// <summary>
    /// macOS item.nextEngineChannel: the job's next attempt (only that one) runs with
    /// <paramref name="channel"/> — "nightly" for "Try latest fixes" / "Retry failed · Nightly",
    /// "stable" for "Retry with stable" / "Retry failed · Stable". Call it, then retry the job.
    /// </summary>
    public void UseEngineNextAttempt(Download job, string channel) =>
        nextEngine[job.Id] = channel == Preferences.NightlyChannel ? Preferences.NightlyChannel : Preferences.StableChannel;

    /// <summary>What the job's last completed download delivered, or null.</summary>
    public DeliveryNote? DeliveryFor(Download job) => delivered.GetValueOrDefault(job.Id);

    private List<string> Common(bool expand, bool verbose = false)
    {
        var args = new List<string>
        {
            "--no-config", "--encoding", "utf-8", "--no-colors", "--socket-timeout", "30",
            "--js-runtimes", "deno:" + Binary("deno"), "--ffmpeg-location", tools,
            expand ? "--yes-playlist" : "--no-playlist"
        };
        if (verbose) args.Add("--verbose");
        args.AddRange(Cookies.Arguments(preferences?.CookiesBrowser));
        return args;
    }

    /// <summary>
    /// Reads a link's details with the selected engine (or <paramref name="channel"/>), retrying
    /// transient failures silently. Throws <see cref="ToolFailure"/> with yt-dlp's error output,
    /// or <see cref="TimeoutException"/> after the last 90-second attempt.
    /// </summary>
    public async Task<Probe> InspectAsync(Uri url, bool expand, CancellationToken token, string? channel = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return await InspectOnceAsync(url, expand, channel ?? SelectedChannel, token); }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < AnalysisAttempts && IsTransient(error))
            {
                await Task.Delay(AnalysisRetryDelay, token);
            }
        }
    }

    private async Task<Probe> InspectOnceAsync(Uri url, bool expand, string channel, CancellationToken token)
    {
        var (_, path) = await ResolveAsync(channel, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(AnalysisTimeout);
        string? result = null;
        try
        {
            await RunAsync(path, [.. Common(expand), "--flat-playlist", "-J", "--", url.AbsoluteUri],
                line => result = line, null, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(Tr.T("The site did not respond within 90 seconds."));
        }
        return Probe.Parse(url, result ?? throw new InvalidDataException(Tr.T("No media details received.")));
    }

    private static bool IsTransient(Exception error) => error switch
    {
        TimeoutException or StalledException => true,
        ToolFailure failure => ErrorHints.IsTransient(ErrorHints.Decisive(failure.Output) is { Length: > 0 } decisive ? decisive : failure.Message),
        _ => false
    };

    /// <summary>One attempt's variations (macOS useTVClient, useOriginalCodecMKV, detailed diagnostics).</summary>
    public sealed record Attempt(bool TvClient = false, bool SavedAsMkv = false, bool Verbose = false, string? Template = null);

    public List<string> Arguments(Download job, Attempt? attempt = null)
    {
        attempt ??= new();
        var args = Common(false, attempt.Verbose);
        args.AddRange([
            "--windows-filenames", "--no-simulate", "--playlist-items", "1", "--continue",
            // --print implies --quiet, which would send the post-processing lines to stderr.
            "--no-quiet", "--newline", "--progress", "--progress-delta", "0.25",
            "--progress-template", "download:DB|%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
            "--progress-template", "postprocess:DBPP|%(progress.postprocessor)s|%(progress.status)s",
            "--print", "after_move:DBPATH %(filepath)s",
            "--print", "after_move:DBINFO|%(height)s|%(width)s|%(ext)s",
            "--retries", "10", "--fragment-retries", "10",
            "-P", job.Staging, "-o", OutputTemplate(job, attempt.Template ?? TemplateOf(job)), "-S", "res,fps,proto,lang,br"
        ]);
        if (attempt.TvClient)
            // Last resort against a persistent 403: the TV client falls outside YouTube's PO-token enforcement.
            args.AddRange(["--extractor-args", "youtube:player_client=tv"]);

        if (job.Format.Kind == Output.Video)
        {
            if (job.Format.Height is int h)
            {
                bool mp4 = h <= 1080 && !attempt.SavedAsMkv;
                // The macOS profiles. MP4: AVC1 with M4A at or below the height, then a progressive
                // file; never VP9 or AV1 merged into MP4. Without such an offer yt-dlp says "requested
                // format is not available" and the MKV profile keeps the original codecs.
                var selector = mp4
                    ? $"bv*[height={h}][vcodec^=avc1]+ba[ext=m4a]/bv*[height<={h}][vcodec^=avc1]+ba[ext=m4a]/b[height<={h}][ext=mp4]/b[height<={h}]"
                    : $"bv[height={h}]+ba/b[height={h}]/bv[height<={h}]+ba/b[height<={h}]";
                args.AddRange(["-f", selector, "--merge-output-format", mp4 ? "mp4" : "mkv"]);
                if (!mp4) args.AddRange(["--remux-video", "mkv"]);
            }
            else args.AddRange(["-f", "bv*+ba/b", "--merge-output-format", "mkv", "--remux-video", "mkv"]);
            if (job.Format.Subtitles) args.AddRange(["--embed-subs", "--sub-langs", "all,-live_chat"]);
        }
        else
        {
            var (selector, format, quality) = job.Format.Kind switch
            {
                Output.MP3 => ("ba/b", "mp3", "0"),
                Output.M4A => ("ba[ext=m4a]/ba/b", "m4a", "192K"),
                Output.Opus => ("ba[acodec^=opus]/ba/b", "opus", "160K"),
                _ => throw new ArgumentException("Unknown audio format.")
            };
            args.AddRange(["-f", selector, "-x", "--audio-format", format, "--audio-quality", quality]);
        }
        args.AddRange(["--", job.Url.AbsoluteUri]);
        return args;
    }

    private string? TemplateOf(Download job) => TemplateFor?.Invoke(job) ?? preferences?.NameTemplate;

    // Python only uses long paths when Windows has LongPathsEnabled, so yt-dlp's longest working
    // name (staging\<name>.f399.mp4.part-Frag123.part, or longer format IDs) must fit MAX_PATH.
    // Names also stay within Files.SafeName's 160 characters so delivery never cuts them.
    private const int MaxPath = 259, Suffix = 48, Shortest = 16, Longest = 100, LongestName = 150;

    private static int NameBudget(Download job) => Math.Min(LongestName, MaxPath - Path.GetFullPath(job.Staging).Length - 1 - Suffix);

    /// <summary>The -o template for a job: the name format with every free-text field bounded for MAX_PATH.</summary>
    internal static string OutputTemplate(Download job, string? template) =>
        NameTemplates.Bounded(template, NameBudget(job), job.Title, Longest, Shortest);

    internal static int TitleLength(Download job)
    {
        int budget = MaxPath - Path.GetFullPath(job.Staging).Length - 1 - Suffix;
        if (budget < Shortest)
            throw new IOException(Tr.T("The download folder's path is too long. Choose a folder with a shorter path."));
        // yt-dlp counts characters, Windows counts UTF-16 units: emoji take two each.
        return NameTemplates.Fit(job.Title, budget, Longest);
    }

    // Outputs FFmpeg writes straight to their final name (audio conversion, MKV remux). Merges,
    // fixups and subtitle embedding go through a .temp file and cannot be left half written.
    internal static string[] ConvertedExtensions(Format format, bool savedAsMkv = false) => format.Kind switch
    {
        Output.MP3 => [".mp3"],
        Output.M4A => [".m4a"],
        Output.Opus => [".opus"],
        Output.Video when format.Height is null or > 1080 || savedAsMkv => [".mkv"],
        _ => []
    };

    private static readonly StringComparison NameComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // yt-dlp deletes a conversion's source only after FFmpeg succeeds, so while the source is still
    // beside it (same name, another extension) the output may be cut short.
    internal static bool HasSource(string output, IEnumerable<string> files)
    {
        string name = Path.GetFileName(output), stem = Path.GetFileNameWithoutExtension(output);
        return files.Any(file => !string.Equals(Path.GetFileName(file), name, NameComparison)
            && string.Equals(Path.GetFileNameWithoutExtension(file), stem, NameComparison)
            && !Path.GetExtension(file).Equals(".part", StringComparison.OrdinalIgnoreCase)
            && !Path.GetExtension(file).Equals(".ytdl", StringComparison.OrdinalIgnoreCase));
    }

    // A pause, crash or power cut during conversion leaves a truncated output that yt-dlp would
    // later report as "already downloaded" and never convert again. Deleting it makes the next run
    // convert again from the complete source.
    internal static int DiscardUnfinished(string staging, IReadOnlyCollection<string> extensions)
    {
        if (extensions.Count == 0 || !Directory.Exists(staging)) return 0;
        var files = Directory.GetFiles(staging);
        int removed = 0;
        foreach (var file in files)
        {
            if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) || !HasSource(file, files))
                continue;
            File.Delete(file);
            removed++;
        }
        return removed;
    }

    private static string Describe(string step) => step switch
    {
        "ExtractAudio" => Tr.T("Converting audio…"),
        "Merger" => Tr.T("Merging video and audio…"),
        "VideoRemuxer" => Tr.T("Remuxing to MKV…"),
        "EmbedSubtitle" => Tr.T("Embedding subtitles…"),
        "MoveFiles" => Tr.T("Finishing…"),
        _ => Tr.T("Processing…")
    };

    /// <summary>
    /// Downloads a job with automatic retries (see the class summary) and delivers the file.
    /// Records the attempt's engine on <see cref="Download.Engine"/>/<see cref="Download.EngineVersion"/>
    /// and what was delivered on <see cref="Download.DeliveredNote"/>/<see cref="Download.DeliveredMismatch"/>
    /// (also <see cref="DeliveryFor"/> and <see cref="Delivered"/>). <see cref="Download.Diagnose"/>
    /// adds yt-dlp's --verbose. A final failure is a <see cref="ToolFailure"/> with the whole error output.
    /// </summary>
    public async Task<string> DownloadAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
    {
        string channel = nextEngine.TryRemove(job.Id, out var requested) ? requested : SelectedChannel;
        var (info, path) = await ResolveAsync(channel, token);
        job.Engine = info.Channel;
        job.EngineVersion = info.Version;
        delivered.TryRemove(job.Id, out _);
        // The template is fixed for the whole job, so retries keep reusing the same partial files.
        string? template = TemplateOf(job);
        bool savedAsMkv = false;
        for (int attempt = 1; ; )
        {
            try
            {
                var options = new Attempt(TvClient: attempt == DownloadAttempts, SavedAsMkv: savedAsMkv, Verbose: job.Diagnose, Template: template);
                return await DownloadOnceAsync(job, path, options, progress, token);
            }
            catch (ToolFailure failure) when (!token.IsCancellationRequested && !savedAsMkv && job.Format is { Kind: Output.Video, Height: <= 1080 }
                                             && failure.Output.Contains("requested format is not available", StringComparison.OrdinalIgnoreCase))
            {
                // Some sites have no MP4-compatible offer at this height: keep the original codecs in MKV.
                savedAsMkv = true;
            }
            catch (Exception error) when (!token.IsCancellationRequested && attempt < DownloadAttempts && IsTransient(error))
            {
                attempt++;
                progress.Report(new(null, Tr.T("Retrying ({0} of {1})…", attempt, DownloadAttempts)));
                await Task.Delay(DownloadRetryDelay, token);
            }
        }
    }

    private async Task<string> DownloadOnceAsync(Download job, string executablePath, Attempt options,
        IProgress<TransferProgress> progress, CancellationToken token)
    {
        var converted = ConvertedExtensions(job.Format, options.SavedAsMkv);
        var arguments = Arguments(job, options);
        for (int run = 1; ; run++)
        {
            DiscardUnfinished(job.Staging, converted);
            var started = DateTime.UtcNow - TimeSpan.FromSeconds(2);
            string? path = null;
            DeliveryNote? note = null;
            bool processing = false;
            progress.Report(new(null, Tr.T("Starting yt-dlp…")));
            await RunAsync(executablePath, arguments, line =>
            {
                if (line.StartsWith("DBPATH ")) path = line[7..];
                else if (line.StartsWith("DBINFO|")) note = DeliveryNote.Parse(job.Format, line, options.SavedAsMkv) ?? note;
                else if (line.StartsWith("DBPP|") && line.Split('|') is [_, var step, var status])
                {
                    // From here on FFmpeg may be writing the final file: report it so pausing is disabled.
                    processing = true;
                    if (status == "started") progress.Report(new(null, Describe(step), Processing: true));
                }
                else if (!processing && line.StartsWith("DB|") && line.Split('|') is [_, var percent, var speed, var eta])
                {
                    if (double.TryParse(percent.Trim().TrimEnd('%'), CultureInfo.InvariantCulture, out double value))
                        progress.Report(value >= 100 ? new(null, Tr.T("Processing…")) :
                            new(value, $"{percent.Trim()}  ·  {speed.Trim()}  ·  {eta.Trim()}"));
                    else progress.Report(new(null, speed.Trim()));
                }
            }, () => !processing, token);
            token.ThrowIfCancellationRequested();
            if (path == null) throw new IOException(Tr.T("yt-dlp did not return an output file."));
            // Second line of defence: an output this run did not write, still beside its source, is a
            // leftover of an interrupted conversion that yt-dlp accepted. Convert it again once.
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) < started
                && HasSource(path, Directory.GetFiles(job.Staging)))
            {
                File.Delete(path);
                if (run == 1) continue;
                throw new IOException(Tr.T("The conversion did not finish. Retry to convert the file again."));
            }
            string target = Files.Deliver(job, path, Path.GetFileName(path));
            note ??= new DeliveryNote(job.Format, null, null, ContainerOf(target, job.Format), options.SavedAsMkv);
            delivered[job.Id] = note;
            job.DeliveredNote = note.Text;
            job.DeliveredMismatch = note.Mismatch;
            Delivered?.Invoke(job, note);
            return target;
        }
    }

    private static string ContainerOf(string file, Format format) =>
        DeliveryNote.Parse(format, $"DBINFO|NA|NA|{Path.GetExtension(file).TrimStart('.')}")!.Container;

    private sealed class StalledException() : IOException(Tr.T("The download stalled — no data arrived for a while."));

    private TimeSpan StallCheck => TimeSpan.FromMilliseconds(Math.Clamp(StallTimeout.TotalMilliseconds / 4, 50, 5000));

    // Lines kept from stderr for ToolFailure.Output; the end holds the error, so the oldest go first.
    private const int KeptErrorLines = 400;

    /// <param name="watchStall">
    /// While it returns true, a process that prints nothing for <see cref="StallTimeout"/> is
    /// stopped as stalled; null never watches (analysis has its own overall limit).
    /// </param>
    private async Task RunAsync(string executablePath, List<string> arguments, Action<string> onLine, Func<bool>? watchStall,
        CancellationToken token)
    {
        if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref tidied, 1) == 0)
            _ = Task.Run(Files.RemoveOrphanedExtractions, CancellationToken.None);
        var start = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException(Tr.T("Could not start yt-dlp."));
        void Stop()
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Already finished.
            catch (System.ComponentModel.Win32Exception)
            {
                // A child may have exited during enumeration of the process tree.
                try { process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        using var registration = token.Register(Stop);
        long lastOutput = Environment.TickCount64;
        bool stalled = false;
        using var watchdog = watchStall == null ? null : new Timer(_ =>
        {
            if (!watchStall() || Environment.TickCount64 - Interlocked.Read(ref lastOutput) < StallTimeout.TotalMilliseconds) return;
            stalled = true;
            Stop();
        }, null, StallCheck, StallCheck);
        var stderr = new Queue<string>();
        var errors = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None) is string line)
            {
                Interlocked.Exchange(ref lastOutput, Environment.TickCount64);
                lock (stderr)
                {
                    stderr.Enqueue(line);
                    if (stderr.Count > KeptErrorLines) stderr.Dequeue();
                }
            }
        }, CancellationToken.None);
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is string line)
        {
            Interlocked.Exchange(ref lastOutput, Environment.TickCount64);
            onLine(line);
        }
        await process.WaitForExitAsync(CancellationToken.None);
        await errors;
        token.ThrowIfCancellationRequested();
        if (stalled) throw new StalledException();
        if (process.ExitCode != 0)
        {
            string output;
            lock (stderr) output = string.Join("\n", stderr);
            var lines = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var message = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
                ?? lines.LastOrDefault() ?? Tr.T("yt-dlp exited with code {0}.", process.ExitCode);
            throw new ToolFailure(message[..Math.Min(500, message.Length)], process.ExitCode, output);
        }
    }
}
