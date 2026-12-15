using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Downbender.Core;

/// <summary>The yt-dlp engine an attempt used: "stable" or "nightly", and its version when known.</summary>
public sealed record EngineInfo(string Channel, string? Version);

/// <summary>
/// A tool process (yt-dlp) that exited with an error. <see cref="Exception.Message"/> is the short
/// error shown in the row; <see cref="Output"/> keeps the whole error output for the diagnostics
/// report. TransferQueue stores both on the failed job.
/// </summary>
public sealed class ToolFailure(string message, int exitCode, string output) : IOException(message)
{
    public int ExitCode { get; } = exitCode;
    public string Output { get; } = output;
}

/// <summary>Short, readable failure text for a row (macOS QueueRow.compactError).</summary>
public static class Failure
{
    /// <summary>
    /// A friendly hint when the failure is a known one (ErrorHints), otherwise yt-dlp's definitive
    /// "ERROR:" line (it often prints walls of warnings first) without the prefix the row already shows.
    /// </summary>
    public static string Summary(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return Tr.T("Unknown error");
        if (ErrorHints.For(error) is { } hint) return hint.Detail;
        var lines = error.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string line = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
            ?? lines.FirstOrDefault() ?? error.Trim();
        if (line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) line = line[6..].TrimStart();
        return line.Length > 0 ? line : error.Trim();
    }

    /// <summary>
    /// macOS canRetryWithDiagnostics: a failed yt-dlp download whose error came from yt-dlp itself,
    /// not one Downbender made up, so detailed logging can show more.
    /// </summary>
    public static bool CanRetryWithDiagnostics(Download job)
    {
        if (!job.IsFailed || !job.IsMedia || job.NeedsAnalysis || job.Error is not { } error) return false;
        string lower = error.ToLowerInvariant();
        string[] synthesized = ["playlist is empty", "this looks like a web page", "no format selected"];
        return !synthesized.Any(lower.Contains);
    }

    /// <summary>
    /// The engine-recovery action of a failed yt-dlp job (macOS sparkles button): "Try latest fixes"
    /// after a stable attempt, "Retry with stable" after a nightly one, or null when switching
    /// engines would not help.
    /// </summary>
    public static ErrorHint? EngineRecovery(Download job)
    {
        if (!job.IsFailed || !job.IsMedia) return null;
        return ErrorHints.EngineRecovery(job.Error, job.Engine ?? Preferences.StableChannel);
    }
}

/// <summary>
/// The privacy-safe failure report of the macOS error sheet (FailureDiagnostics.report): what
/// failed, with which engine and output, and the error output, with links, local paths and
/// credentials removed. Nothing is sent anywhere; the user copies it.
/// </summary>
public static class DiagnosticReport
{
    /// <summary>Shown next to the report, in the language Downbender uses.</summary>
    public static string PrivacyNotice => Tr.T("Full URLs, local paths, and cookie details are removed. Nothing is sent automatically.");
    /// <summary>Most error output kept per attempt, as on macOS.</summary>
    public const int AttemptLimit = 12 * 1024;
    private const int ReportLimit = 48 * 1024;

    public static string Build(Download job, string appVersion, string? system = null)
    {
        string operation = job.NeedsAnalysis ? "Analysis" : job.Format.Kind == Output.File ? "Direct download" : "Media download";
        var lines = new List<string>
        {
            "Downbender diagnostics",
            $"App: {appVersion}",
            $"System: {system ?? SystemDescription}",
            $"Operation: {operation}",
            $"Host: {Host(job.Url)}"
        };
        if (job.Format.Kind == Output.File && !job.NeedsAnalysis) lines.Add("Engine: Native HTTP");
        else if (job.Engine is { } channel)
            lines.Add($"Engine: {ChannelName(channel)} · {job.EngineVersion ?? "version unknown"}");
        else lines.Add("Engine: yt-dlp · channel and version unknown");
        lines.Add("Output: " + (job.NeedsAnalysis ? "Output not selected"
            : job.Format.Kind == Output.File ? "Direct file"
            : $"{FormatLabels.Preference(job.Format)} · {FormatLabels.Container(job.Format)}"));
        if (job.Format.Kind == Output.Video && !job.NeedsAnalysis)
            lines.Add($"Subtitles: {(job.Format.Subtitles ? "included" : "not included")}");
        lines.Add("Attempts: 1");
        string error = job.Error ?? "No failure details are available.";
        lines.AddRange([
            "",
            "Attempt 1" + (job.Diagnose ? " · detailed logging" : ""),
            $"Exit code: {job.ExitCode?.ToString() ?? "unknown"}",
            "Summary: " + Bound(Sanitize(error), 2048),
            "Output:",
            Bound(Sanitize(job.Diagnostics ?? error), AttemptLimit)
        ]);
        return Bound(Sanitize(string.Join("\n", lines)), ReportLimit);
    }

    public static string ChannelName(string channel) => channel == Preferences.NightlyChannel ? "Nightly" : "Stable";

    public static string Host(Uri url)
    {
        string host = url.Host.ToLowerInvariant();
        if (host.Length == 0) return "unknown";
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    private static string SystemDescription =>
        $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()})";

    private const string SensitiveOptions =
        "cookies(?:-from-browser)?|username|password|video-password|proxy|client-certificate-key|netrc-location";
    private const string SensitiveKeys =
        "access[_-]?token|token|auth(?:orization)?|password|passwd|api[_-]?key|signature|sig|session(?:id)?|jwt|key|cookies?|set[_-]?cookie";

    // The macOS DiagnosticSanitizer rules, plus Windows paths: drive paths stop at characters
    // Windows forbids in names (':' '|' '?' '*'), so "C:\…\x.mp4: Permission denied" keeps its reason.
    // A quoted path runs to its own closing quote, so "C:\Users\Rey O'Brien\…" is removed whole;
    // each segment of a quoted Unix path excludes "/", so a missing closing quote can't make the
    // match backtrack exponentially.
    private static readonly (Regex Pattern, string Replacement)[] Rules =
    [
        (new(@"(?im)^\s*\[debug\]\s+Command-line config:.*$"), "[debug] Command-line config: <redacted>"),
        (new(@"(?im)^(\s*(?:\[[^\]\r\n]+\]\s*)?(?:Authorization|Proxy-Authorization|Cookie|Set-Cookie|X-Api-Key)\s*:)[^\S\r\n]*.*$"), "$1 <redacted>"),
        (new(@"(?im)([""']?(?:Authorization|Proxy-Authorization|Cookie|Set-Cookie|X-Api-Key)[""']?[^\S\r\n]*[:=][^\S\r\n]*).*$"), "$1<redacted>"),
        (new($@"(?i)(--(?:{SensitiveOptions})\s+)(?:""[^""]*""|'[^']*'|\S+)"), "$1<redacted>"),
        (new($@"(?i)(--(?:{SensitiveOptions})=)(?:""[^""]*""|'[^']*'|\S+)"), "$1<redacted>"),
        (new(@"(?i)([""'])file://(?:(?!\1)[^\r\n])+\1"), "<path>"),
        (new(@"(?i)\bfile://[^\r\n<>""']+"), "<path>"),
        (new(@"(?i)\b(?:https?|ftp)://[^\s<>""']+"), "<url>"),
        (new($@"(?i)([""']?(?:{SensitiveKeys})[""']?[^\S\r\n]*[:=][^\S\r\n]*)(?:""[^""]*""|'[^']*'|[^\s&,;]+)"), "$1<redacted>"),
        (new(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9._~+/:=-]+"), "$1 <redacted>"),
        (new(@"(?i)([""'])/(?:Users|home|private|tmp|var|Volumes|Applications|Library|opt|usr|etc|media|mnt|run|snap)(?:/(?:(?!\1)[^/\r\n])+)+/?\1"), "<path>"),
        (new(@"(?i)(?<![A-Za-z0-9])/(?:Users|home|private|tmp|var|Volumes|Applications|Library|opt|usr|etc|media|mnt|run|snap)(?:/[^\r\n<>""']+)+"), "<path>"),
        (new(@"(?i)([""'])~/(?:(?!\1)[^\r\n])+\1"), "<path>"),
        (new(@"(?i)(?<![A-Za-z0-9])~/[^\r\n<>""']+"), "<path>"),
        (new(@"(?i)([""'])(?:\\\\\?\\)?\b[A-Z]:[\\/](?:(?!\1)[^\r\n])+\1"), "<path>"),
        // Network shares, also as Python prints them in errors, with every backslash doubled.
        (new(@"([""'])(?:\\\\){1,2}[^\\\s<>""':|?*]+\\{1,2}(?:(?!\1)[^\r\n])+\1"), "<path>"),
        (new(@"(?i)(?:\\\\\?\\)?\b[A-Z]:[\\/][^\r\n<>""':|?*]+"), "<path>"),
        (new(@"(?<![A-Za-z0-9\\])(?:\\\\){1,2}[^\\\s<>""':|?*]+\\{1,2}[^\r\n<>""':|?*]+"), "<path>")
    ];

    public static string Sanitize(string text)
    {
        foreach (var (pattern, replacement) in Rules) text = pattern.Replace(text, replacement);
        return text;
    }

    /// <summary>
    /// Keeps at most <paramref name="maxBytes"/> UTF-8 bytes: the first third and the last two
    /// thirds of a longer text around a truncation marker, as on macOS (the end has the error).
    /// </summary>
    public static string Bound(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        const string marker = "\n[… output truncated …]\n";
        int markerBytes = Encoding.UTF8.GetByteCount(marker);
        if (maxBytes <= markerBytes) return Head(text, maxBytes);
        int available = maxBytes - markerBytes, head = available / 3;
        return Head(text, head) + marker + Tail(text, available - head);
    }

    private static string Head(string text, int maxBytes)
    {
        var result = new StringBuilder();
        int bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > maxBytes) break;
            result.Append(rune.ToString());
        }
        return result.ToString();
    }

    private static string Tail(string text, int maxBytes)
    {
        var runes = text.EnumerateRunes().ToList();
        int bytes = 0, start = runes.Count;
        while (start > 0 && bytes + runes[start - 1].Utf8SequenceLength <= maxBytes) bytes += runes[--start].Utf8SequenceLength;
        return string.Concat(runes.Skip(start).Select(r => r.ToString()));
    }
}
