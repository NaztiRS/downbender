using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Downbender.Core;

public record Entry(Uri Url, string Title);
public record Probe(string Title, List<Entry> Entries, List<Format> Formats, bool Subtitles, bool Playlist)
{
    public static Probe Parse(Uri uri, string json)
    {
        using var data = JsonDocument.Parse(json);
        var root = data.RootElement;
        static string? Field(JsonElement element, string key) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        // Flat playlist entries can carry an empty title, which would make the saved job invalid.
        static string? Title(JsonElement element) => Field(element, "title") is { } title && !string.IsNullOrWhiteSpace(title)
            ? title : null;

        var title = Title(root) ?? uri.Host;
        var entries = new List<Entry>();
        var formats = new List<Format>();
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
                    entries.Add(new(url, Title(item) ?? url.Host));
            }
            if (entries.Count == 0) throw new InvalidDataException("No downloadable playlist entries found.");
            formats.AddRange(new[] { 2160, 1440, 1080, 720, 480, 360 }.Select(h => new Format(Output.Video, h)));
        }
        else
        {
            entries.Add(new(uri, title));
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
            }
            subs = root.TryGetProperty("subtitles", out var tracks) && tracks.ValueKind == JsonValueKind.Object &&
                tracks.EnumerateObject().Any(track => track.Name != "live_chat");
        }
        if (video) formats.Insert(0, new(Output.Video));
        if (audio) formats.AddRange([new(Output.MP3), new(Output.M4A), new(Output.Opus)]);
        if (formats.Count == 0) throw new InvalidDataException("No downloadable formats found.");
        return new(title, entries, formats, subs, playlist);
    }
}

/// <param name="tools">Folder with the bundled yt-dlp, FFmpeg, FFprobe and Deno.</param>
/// <param name="executable">
/// Chooses the yt-dlp to start, read before every process (for example an updated engine);
/// null uses the bundled one.
/// </param>
public sealed class MediaClient(string tools, Func<string>? executable = null)
{
    private static int tidied;

    private static string Executable(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");
    private string Binary(string name) => Path.Combine(tools, Executable(name));

    /// <summary>
    /// The bundled yt-dlp. scripts/bundle-windows.py unpacks yt-dlp's directory build straight into
    /// tools (tools\yt-dlp.exe beside tools\_internal), so the path is the same as the single-file
    /// build's and either works.
    /// </summary>
    public static string BundledYtDlp(string tools) => Path.Combine(tools, Executable("yt-dlp"));

    public string YtDlp => executable?.Invoke() ?? BundledYtDlp(tools);

    private List<string> Common(bool expand) =>
    [
        "--no-config", "--encoding", "utf-8", "--no-colors", "--socket-timeout", "30",
        "--js-runtimes", "deno:" + Binary("deno"), "--ffmpeg-location", tools,
        expand ? "--yes-playlist" : "--no-playlist"
    ];

    public async Task<Probe> InspectAsync(Uri url, bool expand, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        string? result = null;
        try
        {
            await RunAsync([.. Common(expand), "--flat-playlist", "-J", "--", url.AbsoluteUri],
                line => result = line, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The site did not respond within 90 seconds.");
        }
        return Probe.Parse(url, result ?? throw new InvalidDataException("No media details received."));
    }

    public List<string> Arguments(Download job)
    {
        var args = Common(false);
        args.AddRange([
            "--windows-filenames", "--no-simulate", "--playlist-items", "1", "--continue",
            // --print implies --quiet, which would send the post-processing lines to stderr.
            "--no-quiet", "--newline", "--progress", "--progress-delta", "0.25",
            "--progress-template", "download:DB|%(progress._percent_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
            "--progress-template", "postprocess:DBPP|%(progress.postprocessor)s|%(progress.status)s",
            "--print", "after_move:DBPATH %(filepath)s", "--retries", "10", "--fragment-retries", "10",
            "-P", job.Staging, "-o", $"%(title).{TitleLength(job)}s.%(ext)s", "-S", "res,fps,proto,lang,br"
        ]);

        if (job.Format.Kind == Output.Video)
        {
            if (job.Format.Height is int h)
            {
                var selector = $"bv[height={h}]+ba/b[height={h}]/bv[height<={h}]+ba/b[height<={h}]";
                if (h <= 1080)
                    selector = $"bv*[height={h}][vcodec^=avc1]+ba[ext=m4a]/b[height={h}][ext=mp4]/" + selector;
                args.AddRange(["-f", selector, "--merge-output-format", h <= 1080 ? "mp4" : "mkv"]);
            }
            else args.AddRange(["-f", "bv*+ba/b", "--merge-output-format", "mkv"]);
            if (job.Format.Height is null or > 1080) args.AddRange(["--remux-video", "mkv"]);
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

    // Python only uses long paths when Windows has LongPathsEnabled, so yt-dlp's longest working
    // name (staging\<title>.f399.mp4.part-Frag123.part, or longer format IDs) must fit MAX_PATH.
    internal static int TitleLength(Download job)
    {
        const int MaxPath = 259, Suffix = 48, Shortest = 16, Longest = 100;
        int budget = MaxPath - Path.GetFullPath(job.Staging).Length - 1 - Suffix;
        if (budget < Shortest)
            throw new IOException("The download folder's path is too long. Choose a folder with a shorter path.");
        int limit = Math.Min(Longest, budget), units = 0, fitted = 0;
        // yt-dlp counts characters, Windows counts UTF-16 units: emoji take two each.
        foreach (var rune in job.Title.EnumerateRunes())
        {
            units += rune.Utf16SequenceLength;
            if (units > budget) return Math.Max(1, Math.Min(limit, fitted));
            fitted++;
        }
        return limit;
    }

    // Outputs FFmpeg writes straight to their final name (audio conversion, MKV remux). Merges,
    // fixups and subtitle embedding go through a .temp file and cannot be left half written.
    internal static string[] ConvertedExtensions(Format format) => format.Kind switch
    {
        Output.MP3 => [".mp3"],
        Output.M4A => [".m4a"],
        Output.Opus => [".opus"],
        Output.Video when format.Height is null or > 1080 => [".mkv"],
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
        "ExtractAudio" => "Converting audio…",
        "Merger" => "Merging video and audio…",
        "VideoRemuxer" => "Remuxing to MKV…",
        "EmbedSubtitle" => "Embedding subtitles…",
        "MoveFiles" => "Finishing…",
        _ => "Processing…"
    };

    public async Task<string> DownloadAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
    {
        var converted = ConvertedExtensions(job.Format);
        var arguments = Arguments(job);
        for (int run = 1; ; run++)
        {
            DiscardUnfinished(job.Staging, converted);
            var started = DateTime.UtcNow - TimeSpan.FromSeconds(2);
            string? path = null;
            bool processing = false;
            progress.Report(new(null, "Starting yt-dlp…"));
            await RunAsync(arguments, line =>
            {
                if (line.StartsWith("DBPATH ")) path = line[7..];
                else if (line.StartsWith("DBPP|") && line.Split('|') is [_, var step, var status])
                {
                    // From here on FFmpeg may be writing the final file: report it so pausing is disabled.
                    processing = true;
                    if (status == "started") progress.Report(new(null, Describe(step), Processing: true));
                }
                else if (!processing && line.StartsWith("DB|") && line.Split('|') is [_, var percent, var speed, var eta])
                {
                    if (double.TryParse(percent.Trim().TrimEnd('%'), CultureInfo.InvariantCulture, out double value))
                        progress.Report(value >= 100 ? new(null, "Processing…") :
                            new(value, $"{percent.Trim()}  ·  {speed.Trim()}  ·  {eta.Trim()}"));
                    else progress.Report(new(null, speed.Trim()));
                }
            }, token);
            token.ThrowIfCancellationRequested();
            if (path == null) throw new IOException("yt-dlp did not return an output file.");
            // Second line of defence: an output this run did not write, still beside its source, is a
            // leftover of an interrupted conversion that yt-dlp accepted. Convert it again once.
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) < started
                && HasSource(path, Directory.GetFiles(job.Staging)))
            {
                File.Delete(path);
                if (run == 1) continue;
                throw new IOException("The conversion did not finish. Retry to convert the file again.");
            }
            return Files.Deliver(job, path, Path.GetFileName(path));
        }
    }

    private async Task RunAsync(List<string> arguments, Action<string> onLine, CancellationToken token)
    {
        if (OperatingSystem.IsWindows() && Interlocked.Exchange(ref tidied, 1) == 0)
            _ = Task.Run(Files.RemoveOrphanedExtractions, CancellationToken.None);
        var start = new ProcessStartInfo(YtDlp)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start yt-dlp.");
        using var registration = token.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // Already finished.
            catch (System.ComponentModel.Win32Exception)
            {
                // A child may have exited during enumeration of the process tree.
                try { process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        });
        var errors = process.StandardError.ReadToEndAsync();
        while (await process.StandardOutput.ReadLineAsync() is string line) onLine(line);
        await process.WaitForExitAsync();
        string stderr = await errors;
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            var message = stderr.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault() ?? $"yt-dlp exited with code {process.ExitCode}.";
            throw new IOException(message[..Math.Min(500, message.Length)]);
        }
    }
}
