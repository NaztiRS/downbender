using System.Runtime.Versioning;
using Downbender.Core;
using Microsoft.Win32;

namespace Downbender;

public enum DeepLinkKind { Add, Show, Reveal }

/// <summary>
/// A validated downbender:// link. Only <c>add</c> is public, as on macOS
/// (<c>downbender://add?url=…</c>, with an optional <c>ack</c> UUID that Windows ignores). The
/// Windows notifications use <c>show</c> and <c>reveal?id=…</c> to bring the window forward or show
/// a finished download; <c>reveal</c> only names a job of the queue, never a path.
/// </summary>
public sealed record DeepLink(DeepLinkKind Kind, Uri? Url = null, Guid? Job = null)
{
    public const string Scheme = "downbender";
    private const int MaximumLength = 40 * 1024;

    public static DeepLink ShowWindow { get; } = new(DeepLinkKind.Show);

    public override string ToString() => Kind switch
    {
        DeepLinkKind.Add => $"{Scheme}://add?url={Uri.EscapeDataString(Url!.AbsoluteUri)}",
        DeepLinkKind.Reveal => $"{Scheme}://reveal?id={Job:D}",
        _ => $"{Scheme}://show"
    };

    public static DeepLink Add(Uri url) =>
        Links.IsWeb(url) ? new(DeepLinkKind.Add, url) : throw new ArgumentException("Only web links can be added.", nameof(url));

    public static DeepLink Reveal(Guid job) => new(DeepLinkKind.Reveal, Job: job);

    /// <summary>
    /// The link Windows passes on the command line when it opens downbender://: exactly one
    /// argument. Anything else (a quote in the link splits it into more arguments) is refused.
    /// </summary>
    public static DeepLink? FromArguments(IReadOnlyList<string> args) =>
        args.Count == 1 && args[0].StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase) ? Parse(args[0]) : null;

    /// <summary>Parses and validates a downbender:// link; null for anything unexpected.</summary>
    public static DeepLink? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaximumLength || text.Any(c => c <= ' ' || c == '\x7F')) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var link)
            || !string.Equals(link.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            || link.UserInfo.Length > 0 || !link.IsDefaultPort || link.Fragment.Length > 0
            || link.AbsolutePath is not ("" or "/"))
            return null;
        if (Query(link.Query) is not { } query) return null;
        string? Single(string name) => query.Count(p => p.Key == name) == 1 ? query.First(p => p.Key == name).Value : null;
        switch (link.Host.ToLowerInvariant())
        {
            case "add":
            {
                if (Single("url") is not { } value) return null;
                // The ack id is how the macOS native host learns that the app took the link.
                if (query.Any(p => p.Key == "ack") && !Guid.TryParse(Single("ack"), out _)) return null;
                value = value.Trim();
                if (value.Length == 0 || value.Any(c => c <= ' ' || c == '\x7F')
                    || !Uri.TryCreate(value, UriKind.Absolute, out var url) || !Links.IsWeb(url))
                    return null;
                return new(DeepLinkKind.Add, url);
            }
            case "show":
                return query.Count == 0 ? ShowWindow : null;
            case "reveal":
                return query.Count == 1 && Guid.TryParseExact(Single("id"), "D", out var job) ? Reveal(job) : null;
            default:
                return null;
        }
    }

    // Splits "?a=1&b=2" into decoded pairs; null when a parameter is malformed.
    private static List<KeyValuePair<string, string>>? Query(string query)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        if (query.Length <= 1) return pairs;
        foreach (string part in query[1..].Split('&'))
        {
            if (part.Length == 0) continue;
            int equals = part.IndexOf('=');
            if (equals <= 0) return null;
            try { pairs.Add(new(Uri.UnescapeDataString(part[..equals]), Uri.UnescapeDataString(part[(equals + 1)..]))); }
            catch (UriFormatException) { return null; }
        }
        return pairs;
    }
}

/// <summary>
/// Registers downbender:// for the current user (HKCU\Software\Classes), so other apps and the
/// Windows notifications can open Downbender and hand it links, even while it is closed. The
/// copy that starts last owns the scheme, like the browser connection.
/// </summary>
public static class UrlScheme
{
    private const string Root = @"Software\Classes\" + DeepLink.Scheme;

    /// <summary>The command Windows runs; the link is always the single, quoted argument.</summary>
    internal static string Command(string executable) => $"\"{executable}\" \"%1\"";

    [SupportedOSPlatform("windows")]
    public static string? RegisteredCommand()
    {
        using var command = Registry.CurrentUser.OpenSubKey(Root + @"\shell\open\command");
        return command?.GetValue("") as string;
    }

    /// <summary>Points downbender:// at this executable, rewriting only what changed.</summary>
    [SupportedOSPlatform("windows")]
    public static void Register()
    {
        if (Environment.ProcessPath is not { } executable) return;
        string command = Command(executable);
        if (RegisteredCommand() == command) return;
        using (var scheme = Registry.CurrentUser.CreateSubKey(Root))
        {
            scheme.SetValue("", "URL:Downbender");
            scheme.SetValue("URL Protocol", "");
        }
        using (var icon = Registry.CurrentUser.CreateSubKey(Root + @"\DefaultIcon")) icon.SetValue("", $"\"{executable}\",0");
        using (var open = Registry.CurrentUser.CreateSubKey(Root + @"\shell\open\command")) open.SetValue("", command);
    }

    /// <summary>Removes the scheme if it still points at this executable (uninstall).</summary>
    [SupportedOSPlatform("windows")]
    public static void Unregister()
    {
        if (Environment.ProcessPath is not { } executable || RegisteredCommand() != Command(executable)) return;
        Registry.CurrentUser.DeleteSubKeyTree(Root, throwOnMissingSubKey: false);
    }
}
