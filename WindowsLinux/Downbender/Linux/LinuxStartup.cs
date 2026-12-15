namespace Downbender;

/// <summary>
/// What an AppImage cannot do by itself, done on every start: the app menu entry and downbender://
/// links (DesktopEntry), and the extension copy the browser loads (ExtensionCopy), which an update
/// must refresh even if nobody opens the Browser extension dialog.
/// </summary>
internal static class LinuxStartup
{
    public static void Integrate(string launcher, string dataHome, string configHome, Func<byte[]> icon, Action<string[]> run,
        string bundledExtension, string stableExtension)
    {
        try { DesktopEntry.Install(launcher, dataHome, configHome, icon, run); }
        catch (Exception) { }
        try { ExtensionCopy.Ensure(bundledExtension, stableExtension); }
        catch (Exception) { }
    }
}
