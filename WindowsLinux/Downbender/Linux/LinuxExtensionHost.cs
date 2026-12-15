using System.Runtime.Versioning;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// The browser extension dialog on Linux: browsers found on the PATH, registrations in their
/// folders (LinuxHostFolders), and the extension copied where the browser can keep loading it.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxExtensionHost : IExtensionHost
{
    public static string BundledFolder => Path.Combine(AppContext.BaseDirectory, "ChromeExtension");
    public static string StableFolder => Path.Combine(RunningCopy.DataFolder, "ChromeExtension");

    // PublicationOnly: a failed copy (a full disk) is tried again when the dialog retries.
    private readonly Lazy<string> folder = new(() => ExtensionCopy.Ensure(BundledFolder, StableFolder),
        LazyThreadSafetyMode.PublicationOnly);

    public string ExtensionFolder => folder.Value;
    public bool HasExtension => File.Exists(Path.Combine(ExtensionFolder, "manifest.json"));

    public IReadOnlyList<ExtensionBrowser> Browsers() =>
        BrowserBridge.Supported.Where(b => Locate(b) != null || BrowserBridge.IsConnected(b.Id)).Select(b => b.Id).ToList();

    public bool SnapOnly => File.Exists("/snap/bin/chromium") && BrowserBridge.Supported.All(b => Locate(b) == null);

    public bool IsConnected(ExtensionBrowser browser) => BrowserBridge.IsConnected(browser);
    public ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser) => BrowserBridge.ConnectedThrough(browser);
    public ExtensionStatus Status(ExtensionBrowser browser) => BrowserBridge.Status(browser);
    public DateTimeOffset? HeardUnidentified(ExtensionBrowser browser) => BrowserBridge.HeardUnidentified(browser);
    public void Connect(ExtensionBrowser browser) => BrowserBridge.Connect(browser);
    public void Disconnect(ExtensionBrowser browser) => BrowserBridge.Disconnect(browser);

    public void OpenExtensionsPage(ExtensionBrowser browser)
    {
        var info = BrowserBridge.Info(browser);
        string program = Locate(info) ?? throw new FileNotFoundException(Tr.T("{0} is not installed.", info.Name));
        LinuxDesktop.Start([program, info.ExtensionsPage]);
    }

    public void ShowFolder() => FileShell.Open(ExtensionFolder);

    private static string? Locate(ExtensionBrowserInfo browser) => BrowserBridge.LocateLinux(browser, LinuxDesktop.PathDirs(), File.Exists);
}
