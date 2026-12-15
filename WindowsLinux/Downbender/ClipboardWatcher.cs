using Downbender.Core;

namespace Downbender;

/// <summary>
/// Spots a video link on a known site in copied text. It only decides whether to offer the
/// clipboard prompt; yt-dlp's check is the real judge, and links pasted by hand are never filtered.
/// A port of MediaURL.detect from the macOS app, with the same hosts.
/// </summary>
internal static class MediaLinks
{
    private static readonly HashSet<string> YouTubeHosts =
        ["youtu.be", "youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com"];

    private static readonly HashSet<string> VideoHosts =
    [
        "vimeo.com", "www.vimeo.com", "player.vimeo.com",
        "x.com", "www.x.com", "twitter.com", "www.twitter.com", "mobile.twitter.com",
        "tiktok.com", "www.tiktok.com", "vm.tiktok.com",
        "twitch.tv", "www.twitch.tv", "clips.twitch.tv",
        "instagram.com", "www.instagram.com",
        "dailymotion.com", "www.dailymotion.com", "dai.ly",
        "reddit.com", "www.reddit.com", "old.reddit.com",
        "streamable.com", "www.streamable.com",
    ];

    /// <summary>The trimmed link when <paramref name="text"/> is a single video link Downbender knows; otherwise null.</summary>
    public static Uri? Detect(string? text)
    {
        string trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var url) || !Links.IsWeb(url))
            return null;
        string host = url.Host.ToLowerInvariant(), path = url.AbsolutePath;
        if (YouTubeHosts.Contains(host))
        {
            if (host == "youtu.be") return path.Length > 1 ? url : null;
            if (path == "/watch") return HasValue(url, "v") ? url : null;
            return path.StartsWith("/shorts/", StringComparison.Ordinal) && path.Length > "/shorts/".Length ? url : null;
        }
        return VideoHosts.Contains(host) && path.Length > 1 ? url : null;
    }

    private static bool HasValue(Uri url, string name) =>
        url.Query.TrimStart('?').Split('&').Any(part => part.StartsWith(name + "=", StringComparison.Ordinal) && part.Length > name.Length + 1);
}

/// <summary>
/// Remembers the last link offered from the clipboard, so returning to Downbender with the same
/// text on the clipboard never asks twice, as on macOS.
/// </summary>
internal sealed class ClipboardWatcher
{
    private string? lastSeen;

    /// <summary>The link to offer for this clipboard text, or null.</summary>
    public Uri? Check(string? text)
    {
        if (MediaLinks.Detect(text) is not { } url || url.OriginalString == lastSeen) return null;
        lastSeen = url.OriginalString;
        return url;
    }

    /// <summary>"File link detected" for links that look like a file, as macOS ConfirmPrompt.</summary>
    public static string Title(Uri url) => Links.LooksLikeFile(url) ? Tr.T("File link detected") : Tr.T("Video link detected");
}
