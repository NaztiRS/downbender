namespace Downbender.Core;

/// <summary>
/// A friendly explanation of a known yt-dlp or download failure (the lightbulb hint in the macOS
/// error sheet). <paramref name="ActionId"/> names the button to offer, if any:
/// <list type="bullet">
/// <item>"open-settings-cookies": open Settings at Privacy → Browser cookies ("Open Settings…").</item>
/// <item>"try-latest-fixes": retry the item with the nightly engine (EngineUpdater.InstallNightlyAsync
/// first if it is not installed) — "Try latest fixes".</item>
/// <item>"retry-stable": retry the item with the stable engine — "Retry with stable".</item>
/// <item>"choose-folder": let the user pick another download folder, then retry ("Choose folder…").</item>
/// <item>"retry": simply retry the item ("Retry").</item>
/// </list>
/// </summary>
public sealed record ErrorHint(string Title, string Detail, string? ActionLabel, string? ActionId);

/// <summary>
/// Turns well-known failures into an actionable explanation, following macOS YtdlpErrorHint and
/// adding the Windows cases (locked or app-bound-encrypted browser cookies, folder problems).
/// Returns null for anything unrecognised, so callers show yt-dlp's own text.
/// </summary>
public static class ErrorHints
{
    public const string OpenSettingsCookies = "open-settings-cookies";
    public const string TryLatestFixes = "try-latest-fixes";
    public const string RetryStable = "retry-stable";
    public const string ChooseFolder = "choose-folder";
    public const string Retry = "retry";

    public static ErrorHint? For(string? errorText, DesktopSystem? system = null)
    {
        if (string.IsNullOrWhiteSpace(errorText)) return null;
        bool linux = (system ?? DesktopSystems.Current) == DesktopSystem.Linux;
        string lower = errorText.ToLowerInvariant();

        // Reading cookies failed: these must come before the sign-in check, because yt-dlp's
        // messages about cookies also mention --cookies-from-browser.
        if (Cookies.DescribeFailure(errorText, system) is { } cookies) return cookies;

        // YouTube's anti-bot gate and other sign-in walls: the fix is a browser's cookies.
        if (lower.Contains("not a bot") || lower.Contains("sign in to confirm") || lower.Contains("cookies-from-browser")
            || lower.Contains("--cookies") || lower.Contains("use --cookies") || lower.Contains("login required")
            || lower.Contains("this video is private") || lower.Contains("age-restricted") || lower.Contains("confirm your age"))
            return new(Tr.T("Sign-in required"),
                Tr.T("YouTube wants you to sign in. Pick your browser under “Browser cookies”, then try again."),
                Tr.T("Open Settings…"), OpenSettingsCookies);

        // A DNS/name-resolution failure: a network or VPN hiccup, not the video itself. Downloads
        // retry this silently; the message only surfaces when every retry still failed.
        if (IsNameResolution(lower))
            return new(Tr.T("Network problem"),
                Tr.T("Couldn't reach the server — a network or DNS hiccup. Check your connection (and VPN, if any), then try again."),
                Tr.T("Retry"), Retry);

        if (lower.Contains("no space left") || lower.Contains("disk full") || lower.Contains("not enough space")
            || lower.Contains("there is not enough space on the disk") || lower.Contains("errno 28"))
            return new(Tr.T("The disk is full"),
                Tr.T("There isn't enough free space in the download folder. Free some space or choose another folder, then try again."),
                Tr.T("Choose folder…"), ChooseFolder);

        // Downbender's own messages are matched in the language they were shown in too (Tr.T).
        if (lower.Contains("path is too long") || lower.Contains("file name too long") || lower.Contains("filename too long")
            || lower.Contains("winerror 206")
            || lower.Contains(Tr.T("The download folder's path is too long. Choose a folder with a shorter path.").ToLowerInvariant()))
            return new(Tr.T("The folder's path is too long"),
                linux
                    ? Tr.T("The file's name or folder path is too long for this drive. Choose a folder with a shorter path, or a shorter name format in Settings.")
                    : Tr.T("Windows can't create a file this deep. Choose a folder with a shorter path, or a shorter name format in Settings."),
                Tr.T("Choose folder…"), ChooseFolder);

        if (lower.Contains("permission denied") || lower.Contains("access is denied") || lower.Contains("winerror 5]")
            || lower.Contains("unauthorizedaccess") || lower.Contains("read-only file system"))
            return new(Tr.T("Downbender can't write to this folder"),
                linux
                    ? Tr.T("The system refused access to the download folder (the folder's permissions or a read-only drive can do this). Choose another folder, then try again.")
                    : Tr.T("Windows refused access to the download folder (Controlled folder access or the folder's permissions can do this). Choose another folder, then try again."),
                Tr.T("Choose folder…"), ChooseFolder);

        if (lower.Contains("http error 429") || lower.Contains("too many requests"))
            return new(Tr.T("The site is limiting downloads"),
                Tr.T("The site is receiving too many requests from this network. Wait a few minutes, then try again."),
                Tr.T("Retry"), Retry);

        return null;
    }

    /// <summary>
    /// The engine-recovery button of the macOS error sheet: on stable, "Try latest fixes" for
    /// failures that look like site or extractor breakage; on nightly, "Retry with stable".
    /// Null when switching engines would not help.
    /// </summary>
    public static ErrorHint? EngineRecovery(string? errorText, string engineChannel)
    {
        if (string.IsNullOrWhiteSpace(errorText)) return null;
        if (engineChannel == Preferences.NightlyChannel)
            return new(Tr.T("Retry with stable"), Tr.T("Retries this item with the bundled stable yt-dlp."), Tr.T("Retry with stable"), RetryStable);
        return ShouldOfferLatestFixes(errorText)
            ? new(Tr.T("Try latest fixes"), Tr.T("Retries this item with the latest official yt-dlp nightly, which may fix recent site changes."),
                Tr.T("Try latest fixes"), TryLatestFixes)
            : null;
    }

    /// <summary>
    /// Nightly helps with extractor/site breakage, not with failures that already have a more
    /// specific remedy or come from outside yt-dlp's extractors (mirrors macOS).
    /// </summary>
    public static bool ShouldOfferLatestFixes(string errorText)
    {
        if (For(errorText) is { ActionId: OpenSettingsCookies or ChooseFolder }) return false;
        if (IsTransient(errorText)) return false;
        string lower = errorText.ToLowerInvariant();
        string[] unrelated =
        [
            "this looks like a web page", "no space left", "disk full", "permission denied", "access is denied",
            "operation not permitted", "file name too long", "path is too long", "ffmpeg not found",
            "ffprobe not found", "no format selected", "could not start yt-dlp", "cancel",
            Tr.T("Could not start yt-dlp.").ToLowerInvariant()
        ];
        return !unrelated.Any(lower.Contains);
    }

    /// <summary>
    /// Failures a fresh attempt can plausibly clear (macOS TransientFailure): YouTube's
    /// intermittent HTTP 403 (a new run renegotiates signed URLs), DNS blips, and dropped or
    /// timed-out connections.
    /// </summary>
    public static bool IsTransient(string? message)
    {
        if (string.IsNullOrEmpty(message)) return false;
        string lower = message.ToLowerInvariant();
        if (IsPermanent(lower)) return false;
        if (lower.Contains("403") || lower.Contains("forbidden")) return true;
        return IsNameResolution(lower) || IsConnectionDrop(lower);
    }

    // Failures another attempt cannot change, even next to a 403 or a timeout.
    private static bool IsPermanent(string lower) =>
        lower.Contains("private video") || lower.Contains("video is private") || lower.Contains("video unavailable")
        || lower.Contains("unsupported url") || lower.Contains("sign in to confirm") || lower.Contains("login required")
        || lower.Contains("members-only") || lower.Contains("has been removed");

    /// <summary>
    /// The part of yt-dlp's error output that decides what failed: its ERROR lines, or else the last
    /// line that is neither a WARNING nor [debug] output. Warnings and debug lines often mention
    /// 403s, timeouts or build numbers that say nothing about the failure itself.
    /// </summary>
    public static string Decisive(string? output)
    {
        var lines = (output ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var errors = lines.Where(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)).ToList();
        if (errors.Count > 0) return string.Join("\n", errors);
        return lines.LastOrDefault(l => !l.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase)
            && !l.StartsWith("[debug]", StringComparison.OrdinalIgnoreCase)) ?? "";
    }

    internal static bool IsNameResolution(string lower) =>
        lower.Contains("failed to resolve") || lower.Contains("nodename nor servname")
        || lower.Contains("temporary failure in name resolution") || lower.Contains("name or service not known")
        || lower.Contains("getaddrinfo") || lower.Contains("no such host is known") || lower.Contains("winerror 11001")
        || lower.Contains("winerror 11002");

    internal static bool IsConnectionDrop(string lower) =>
        lower.Contains("connection reset") || lower.Contains("connection aborted") || lower.Contains("connection refused")
        || lower.Contains("remote end closed connection") || lower.Contains("connectionreseterror")
        || lower.Contains("incompleteread") || lower.Contains("timed out") || lower.Contains("read timed out")
        || lower.Contains("winerror 10054") || lower.Contains("winerror 10053") || lower.Contains("winerror 10060")
        || lower.Contains("an existing connection was forcibly closed") || lower.Contains("network is unreachable")
        || lower.Contains("did not respond within")
        || lower.Contains(Tr.T("The site did not respond within 90 seconds.").ToLowerInvariant());
}
