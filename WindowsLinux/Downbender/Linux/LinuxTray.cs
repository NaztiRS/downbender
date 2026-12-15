using Tmds.DBus.Protocol;

namespace Downbender;

/// <summary>
/// Whether the desktop shows tray icons. Avalonia's tray icon is a StatusNotifierItem, which only
/// appears when a StatusNotifierWatcher runs: KDE, or GNOME with the AppIndicator extension (on by
/// default in Ubuntu, not in Fedora). Followed in the background from the start, so closing the
/// window never waits for the bus.
/// </summary>
internal static class LinuxTray
{
    private const string Watcher = "org.kde.StatusNotifierWatcher";
    private static volatile bool shown;
    private static int watching;

    /// <summary>As last heard from the bus; false until then and without a session bus.</summary>
    public static bool HostAvailable()
    {
        Watch();
        return shown;
    }

    /// <summary>Starts following the watcher once; Surfaces calls it when the window opens.</summary>
    public static void Watch()
    {
        if (Interlocked.Exchange(ref watching, 1) == 0) _ = Task.Run(WatchAsync);
    }

    /// <summary>The watcher's owner on the bus changed; empty when it went away.</summary>
    internal static void Seen(string? owner) => shown = !string.IsNullOrEmpty(owner);

    private static async Task WatchAsync()
    {
        try
        {
            var connection = Connection.Session;
            var rule = new MatchRule
            {
                Type = MessageType.Signal, Sender = "org.freedesktop.DBus", Interface = "org.freedesktop.DBus",
                Member = "NameOwnerChanged", Arg0 = Watcher
            };
            await connection.AddMatchAsync(rule, (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    reader.ReadString();
                    reader.ReadString();
                    return reader.ReadString();
                },
                (error, owner, _, _) =>
                {
                    if (error == null) Seen(owner);
                }, ObserverFlags.None, null, null, emitOnCapturedContext: false);
            if (await connection.CallMethodAsync(LinuxDesktop.NameHasOwner(connection, Watcher),
                    (message, _) => message.GetBodyReader().ReadBool(), null))
                shown = true;
        }
        catch (Exception) { }
    }
}
