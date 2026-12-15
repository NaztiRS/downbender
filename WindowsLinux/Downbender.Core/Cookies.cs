namespace Downbender.Core;

/// <summary>The system whose browsers are listed: Windows, or Linux.</summary>
public enum CookiePlatform
{
    Windows,
    Linux
}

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
/// <param name="LinuxFolders">Where yt-dlp looks for the profile on Linux, relative to the home folder.</param>
public sealed record CookieBrowser(string Id, string Name, CookieSupport Support, bool Roaming, string ProfileFolder, string[] LinuxFolders)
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
        CookieSupport.Works when Id == "firefox" => $"{Name} · recommended",
        CookieSupport.Works => Name,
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
    private static readonly CookieBrowser[] Windows =
    [
        new("firefox", "Firefox", CookieSupport.Works, Roaming: true, @"Mozilla\Firefox\Profiles",
            [".mozilla/firefox", "snap/firefox/common/.mozilla/firefox", ".var/app/org.mozilla.firefox/.mozilla/firefox"]),
        new("chrome", "Google Chrome", CookieSupport.Blocked, Roaming: false, @"Google\Chrome\User Data", [".config/google-chrome"]),
        new("edge", "Microsoft Edge", CookieSupport.Unreliable, Roaming: false, @"Microsoft\Edge\User Data", [".config/microsoft-edge"]),
        new("brave", "Brave", CookieSupport.Unreliable, Roaming: false, @"BraveSoftware\Brave-Browser\User Data",
            [".config/BraveSoftware/Brave-Browser"]),
        new("opera", "Opera", CookieSupport.CloseFirst, Roaming: true, @"Opera Software\Opera Stable", [".config/opera"]),
        new("vivaldi", "Vivaldi", CookieSupport.CloseFirst, Roaming: false, @"Vivaldi\User Data", [".config/vivaldi"]),
        new("chromium", "Chromium", CookieSupport.CloseFirst, Roaming: false, @"Chromium\User Data",
            [".config/chromium", "snap/chromium/common/chromium"]),
    ];

    // On Linux no browser keeps its cookie file locked or encrypts it for itself alone: yt-dlp reads
    // Chromium's through the desktop's keyring.
    private static readonly CookieBrowser[] Linux = Windows.Select(b => b with { Support = CookieSupport.Works }).ToArray();

    /// <summary>The system Downbender runs on; macOS (development and tests) lists Windows' browsers.</summary>
    public static CookiePlatform Current => OperatingSystem.IsLinux() ? CookiePlatform.Linux : CookiePlatform.Windows;

    /// <summary>The browsers of the system Downbender runs on.</summary>
    public static IReadOnlyList<CookieBrowser> All => For(Current);

    public static IReadOnlyList<CookieBrowser> For(CookiePlatform platform) => platform == CookiePlatform.Linux ? Linux : Windows;

    // Firefox from the Microsoft Store keeps its profiles inside its package (yt-dlp looks there too).
    private const string StoreFirefox = @"Packages\Mozilla.Firefox_n80bbvh6b1yt2\LocalCache\Roaming\Mozilla\Firefox\Profiles";

    /// <summary>The browser with this yt-dlp name (case-insensitive), or null.</summary>
    public static CookieBrowser? Find(string? id, CookiePlatform? platform = null) =>
        id is null ? null : For(platform ?? Current).FirstOrDefault(b => string.Equals(b.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The browsers whose profile folder exists, as macOS lists only installed browsers. A folder
    /// can be checked with <paramref name="exists"/> (tests); on macOS (development) every browser
    /// is listed, since the folders differ. Linux folders are below <paramref name="home"/>.
    /// </summary>
    public static IReadOnlyList<CookieBrowser> Installed(Func<string, bool>? exists = null, CookiePlatform? platform = null,
        string? home = null)
    {
        var system = platform ?? Current;
        if (exists == null && !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return For(system);
        exists ??= Directory.Exists;
        if (system == CookiePlatform.Linux)
        {
            home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Linux.Where(b => b.LinuxFolders.Any(folder => exists(Path.Combine(home, folder)))).ToList();
        }
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Windows.Where(b => exists(Path.Combine(b.Roaming ? roaming : local, b.ProfileFolder))
                                  || b.Id == "firefox" && exists(Path.Combine(local, StoreFirefox))).ToList();
    }

    /// <summary>yt-dlp arguments for the chosen browser; none when cookies are off or the name is unknown.</summary>
    public static string[] Arguments(string? browser) =>
        Find(browser) is { } known ? ["--cookies-from-browser", known.Id] : [];

    /// <summary>
    /// A hint for a failure to read browser cookies (see <see cref="ErrorHints.For"/>), or null when
    /// the error is not about cookies.
    /// </summary>
    public static ErrorHint? DescribeFailure(string errorText, CookiePlatform? platform = null)
    {
        bool linux = (platform ?? Current) == CookiePlatform.Linux;
        string lower = errorText.ToLowerInvariant();
        if (lower.Contains("could not copy chrome cookie database") || lower.Contains("issues/7271")
            || lower.Contains("cookie") && (lower.Contains("database is locked") || lower.Contains("permission denied")
                                            || lower.Contains("being used by another process")))
            return new("Close your browser first",
                linux
                    ? "The browser was using its cookie file. Close it completely, then try again — or choose Firefox " +
                      "under “Browser cookies”."
                    : "Windows keeps the browser's cookie file locked while the browser is open. Close it completely " +
                      "(check the notification area too), then try again — or choose Firefox under “Browser cookies”.",
                "Retry", ErrorHints.Retry);
        if (lower.Contains("failed to decrypt with dpapi") || lower.Contains("issues/10927")
            || lower.Contains("cannot decrypt v10 cookies") || lower.Contains("cannot decrypt v11 cookies")
            || lower.Contains("cannot decrypt v20") || lower.Contains("app-bound") || lower.Contains("app bound")
            || linux && (lower.Contains("keyring") || lower.Contains("secretstorage") || lower.Contains("failed to decrypt")))
            return new("This browser's cookies can't be read",
                linux
                    ? "Downbender couldn't unlock this browser's cookies. Sign in to your desktop normally so the login " +
                      "keyring is unlocked, or choose Firefox under “Browser cookies”, then try again."
                    : "Chrome, Edge and Brave on Windows encrypt their cookies so that only the browser itself can read them. " +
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
