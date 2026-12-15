namespace Downbender.Core;

/// <summary>How well yt-dlp can read a browser's cookies on Windows.</summary>
public enum CookieSupport
{
    /// <summary>Works, even while the browser is open (Firefox keeps a plain SQLite file).</summary>
    Works,
    /// <summary>Works only while the browser is closed: Chromium keeps its cookie file locked.</summary>
    CloseFirst,
    /// <summary>Often fails: recent versions use app-bound encryption, and the file is locked while open.</summary>
    Unreliable,
    /// <summary>Fails: app-bound encryption (Chrome 127+, July 2024) only lets Chrome itself decrypt.</summary>
    Blocked,
}

/// <param name="Id">The exact name yt-dlp expects after --cookies-from-browser.</param>
/// <param name="ProfileFolder">
/// Where yt-dlp looks for the profile on Windows, relative to %APPDATA% (Roaming) or %LOCALAPPDATA%.
/// </param>
public sealed record CookieBrowser(string Id, string Name, CookieSupport Support, bool Roaming, string ProfileFolder)
{
    /// <summary>The warning Settings shows under the picker for this browser, or null when it just works.</summary>
    public string? Warning => Support switch
    {
        CookieSupport.Blocked =>
            $"{Name} on Windows encrypts its cookies so that only {Name} can read them (app-bound encryption), so " +
            "this usually fails. Sign in with Firefox and choose it here instead.",
        CookieSupport.Unreliable =>
            $"Recent versions of {Name} on Windows encrypt their cookies so that only the browser can read them, so " +
            $"this may fail. Close {Name} completely before downloading; if it still fails, use Firefox.",
        CookieSupport.CloseFirst =>
            $"Close {Name} completely before downloading: Windows keeps its cookie file locked while it runs.",
        _ => null
    };

    /// <summary>The picker label, with a short note for browsers that need care.</summary>
    public string Label => Support switch
    {
        CookieSupport.Works => $"{Name} · recommended",
        CookieSupport.Blocked => $"{Name} · usually blocked on Windows",
        CookieSupport.Unreliable => $"{Name} · may not work on Windows",
        _ => $"{Name} · close it first"
    };
}

/// <summary>
/// Browser cookies for yt-dlp's --cookies-from-browser on Windows.
///
/// The Windows reality (checked against yt-dlp's cookies.py and issues #7271 and #10927, Dec 2026):
/// Firefox works, even while it is open. Every Chromium browser keeps its Cookies database locked
/// while running, so yt-dlp fails with "Could not copy Chrome cookie database" unless the browser
/// is closed. Since Chrome 127 (July 2024) Chrome also encrypts cookies with app-bound encryption
/// ("v20"), which only Chrome's own elevation service can decrypt; yt-dlp then fails with "Failed
/// to decrypt with DPAPI". Edge and Brave have followed in recent versions. Opera, Vivaldi and
/// plain Chromium builds still use DPAPI, so they work while closed.
/// </summary>
public static class Cookies
{
    /// <summary>Settings order: what works first. Safari is macOS-only and never offered.</summary>
    public static IReadOnlyList<CookieBrowser> All { get; } =
    [
        new("firefox", "Firefox", CookieSupport.Works, Roaming: true, @"Mozilla\Firefox\Profiles"),
        new("chrome", "Google Chrome", CookieSupport.Blocked, Roaming: false, @"Google\Chrome\User Data"),
        new("edge", "Microsoft Edge", CookieSupport.Unreliable, Roaming: false, @"Microsoft\Edge\User Data"),
        new("brave", "Brave", CookieSupport.Unreliable, Roaming: false, @"BraveSoftware\Brave-Browser\User Data"),
        new("opera", "Opera", CookieSupport.CloseFirst, Roaming: true, @"Opera Software\Opera Stable"),
        new("vivaldi", "Vivaldi", CookieSupport.CloseFirst, Roaming: false, @"Vivaldi\User Data"),
        new("chromium", "Chromium", CookieSupport.CloseFirst, Roaming: false, @"Chromium\User Data"),
    ];

    // Firefox from the Microsoft Store keeps its profiles inside its package (yt-dlp looks there too).
    private const string StoreFirefox = @"Packages\Mozilla.Firefox_n80bbvh6b1yt2\LocalCache\Roaming\Mozilla\Firefox\Profiles";

    /// <summary>The browser with this yt-dlp name (case-insensitive), or null.</summary>
    public static CookieBrowser? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(b => string.Equals(b.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The browsers whose profile folder exists, as macOS lists only installed browsers. A folder
    /// can be checked with <paramref name="exists"/> (tests); elsewhere than Windows every browser
    /// is listed, since the folders differ.
    /// </summary>
    public static IReadOnlyList<CookieBrowser> Installed(Func<string, bool>? exists = null)
    {
        if (exists == null && !OperatingSystem.IsWindows()) return All;
        exists ??= Directory.Exists;
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return All.Where(b => exists(Path.Combine(b.Roaming ? roaming : local, b.ProfileFolder))
                              || b.Id == "firefox" && exists(Path.Combine(local, StoreFirefox))).ToList();
    }

    /// <summary>yt-dlp arguments for the chosen browser; none when cookies are off or the name is unknown.</summary>
    public static string[] Arguments(string? browser) =>
        Find(browser) is { } known ? ["--cookies-from-browser", known.Id] : [];

    /// <summary>
    /// A hint for a failure to read browser cookies (see <see cref="ErrorHints.For"/>), or null when
    /// the error is not about cookies.
    /// </summary>
    public static ErrorHint? DescribeFailure(string errorText)
    {
        string lower = errorText.ToLowerInvariant();
        if (lower.Contains("could not copy chrome cookie database") || lower.Contains("issues/7271")
            || lower.Contains("cookie") && (lower.Contains("database is locked") || lower.Contains("permission denied")
                                            || lower.Contains("being used by another process")))
            return new("Close your browser first",
                "Windows keeps the browser's cookie file locked while the browser is open. Close it completely " +
                "(check the notification area too), then try again — or choose Firefox under “Browser cookies”.",
                "Retry", ErrorHints.Retry);
        if (lower.Contains("failed to decrypt with dpapi") || lower.Contains("issues/10927")
            || lower.Contains("cannot decrypt v10 cookies") || lower.Contains("cannot decrypt v11 cookies")
            || lower.Contains("cannot decrypt v20") || lower.Contains("app-bound") || lower.Contains("app bound"))
            return new("This browser's cookies can't be read",
                "Chrome, Edge and Brave on Windows encrypt their cookies so that only the browser itself can read them. " +
                "Sign in with Firefox, choose it under “Browser cookies”, then try again.",
                "Open Settings…", ErrorHints.OpenSettingsCookies);
        if (lower.Contains("could not find") && lower.Contains("cookies database")
            || lower.Contains("unsupported browser specified for cookies") || lower.Contains("could not find firefox profile"))
            return new("No cookies found for this browser",
                "yt-dlp couldn't find this browser's cookies. Open the browser once and sign in, or choose another " +
                "browser under “Browser cookies”.",
                "Open Settings…", ErrorHints.OpenSettingsCookies);
        return null;
    }
}
