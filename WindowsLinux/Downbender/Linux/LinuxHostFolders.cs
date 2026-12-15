namespace Downbender;

/// <summary>
/// Native messaging registrations on Linux: each Chromium browser reads
/// &lt;config&gt;/&lt;browser folder&gt;/NativeMessagingHosts/com.naztirs.downbender.json, and only its own
/// folder. Downbender links that file to its one manifest, so a key's value is the link's target,
/// as on Windows a key's value is the manifest's path.
/// </summary>
internal sealed class LinuxHostFolders(string configHome) : IHostRegistry
{
    public string[] Keys(ExtensionBrowser browser) =>
        [Path.Combine(configHome, BrowserBridge.Info(browser).LinuxFolder, "NativeMessagingHosts", BrowserBridge.HostName + ".json")];

    public ExtensionBrowser[] Fallbacks(ExtensionBrowser browser) => [];

    /// <summary>The manifest the link points to; a regular file there (another program's) is its own path.</summary>
    public string? Get(string key)
    {
        var info = new FileInfo(key);
        if (info.LinkTarget is { } target) return Path.GetFullPath(target, Path.GetDirectoryName(key)!);
        return info.Exists ? key : null;
    }

    public void Set(string key, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);
        Delete(key);
        File.CreateSymbolicLink(key, value);
    }

    // File.Delete removes a link itself, never its target, and ignores a missing file.
    public void Delete(string key) => File.Delete(key);
}
