namespace Downbender;

/// <summary>
/// Whether the desktop shows tray icons. Avalonia's tray icon is a StatusNotifierItem, which only
/// appears when a StatusNotifierWatcher runs: KDE, or GNOME with the AppIndicator extension (on by
/// default in Ubuntu, not in Fedora).
/// </summary>
internal static class LinuxTray
{
    public static bool HostAvailable() => LinuxDesktop.HasService("org.kde.StatusNotifierWatcher", TimeSpan.FromSeconds(1));
}
