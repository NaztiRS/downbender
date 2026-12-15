using Tmds.DBus.Protocol;

namespace Downbender;

/// <summary>
/// Whether the desktop shows tray icons. Avalonia's tray icon is a StatusNotifierItem, which only
/// appears when a StatusNotifierWatcher runs: KDE, or GNOME with the AppIndicator extension (on by
/// default in Ubuntu, not in Fedora).
/// </summary>
internal static class LinuxTray
{
    public static bool HostAvailable()
    {
        try
        {
            var connection = Connection.Session;
            var call = connection.CallMethodAsync(NameHasOwner(connection, "org.kde.StatusNotifierWatcher"),
                (message, _) => message.GetBodyReader().ReadBool(), null);
            return call.Wait(TimeSpan.FromSeconds(1)) && call.Result;
        }
        catch (Exception) { return false; }
    }

    private static MessageBuffer NameHasOwner(Connection connection, string name)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s",
            MessageFlags.None);
        writer.WriteString(name);
        return writer.CreateMessage();
    }
}
