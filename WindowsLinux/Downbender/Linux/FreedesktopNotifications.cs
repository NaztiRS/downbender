using Tmds.DBus.Protocol;

namespace Downbender;

/// <summary>
/// Desktop notifications on Linux through org.freedesktop.Notifications. Its click ("default") and
/// its button ("action") arrive as an ActionInvoked signal to this process, which follows the same
/// downbender:// links a Windows notification opens. One notification at a time, as on Windows:
/// each new one replaces the last.
/// </summary>
internal sealed class FreedesktopNotifications : INotificationSink
{
    private const string Service = "org.freedesktop.Notifications", ObjectPath = "/org/freedesktop/Notifications";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly Connection connection;
    private readonly Action<DeepLink> open;
    private readonly bool markup;
    private readonly object gate = new();
    private (uint Id, ToastContent Content)? current;

    private FreedesktopNotifications(Connection connection, Action<DeepLink> open, bool markup)
    {
        this.connection = connection;
        this.open = open;
        this.markup = markup;
    }

    /// <summary>Null when the desktop has no notification service; completions then play a sound.</summary>
    public static FreedesktopNotifications? Create(Action<DeepLink> open)
    {
        if (!LinuxDesktop.HasService(Service, Timeout, orActivatable: true)) return null;
        var notifications = new FreedesktopNotifications(Connection.Session, open, SupportsMarkup(Connection.Session));
        _ = notifications.ListenAsync();
        return notifications;
    }

    /// <summary>
    /// The body as the server reads it. Servers with "body-markup" (GNOME's among them) read a little
    /// HTML there, and the body holds download titles chosen by websites: escaped, they stay text.
    /// </summary>
    internal static string Body(ToastContent content, bool markup) =>
        markup ? content.Body.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;") : content.Body;

    // Unknown capabilities count as markup: escaped text shows a stray entity at worst, never a link.
    private static bool SupportsMarkup(Connection connection)
    {
        try
        {
            var call = Task.Run(() => connection.CallMethodAsync(GetCapabilities(connection),
                (message, _) => message.GetBodyReader().ReadArrayOfString(), null));
            return !call.Wait(Timeout) || call.Result.Contains("body-markup");
        }
        catch (Exception) { return true; }
    }

    private static MessageBuffer GetCapabilities(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ObjectPath, Service, "GetCapabilities", null, MessageFlags.None);
        return writer.CreateMessage();
    }

    internal static string[] Actions(ToastContent content) => ["default", "Open Downbender", "action", content.ActionTitle];

    internal static DeepLink? Target(ToastContent content, string key) => key switch
    {
        "default" => content.Launch,
        "action" => content.Action,
        _ => null
    };

    public bool Show(ToastContent content)
    {
        try
        {
            uint replaces;
            lock (gate) replaces = current?.Id ?? 0;
            // On the thread pool: the call is waited for on the UI thread, which it must never need.
            var call = Task.Run(() => connection.CallMethodAsync(Notify(content, replaces),
                (message, _) => message.GetBodyReader().ReadUInt32(), null));
            if (!call.Wait(Timeout)) return false;
            lock (gate) current = (call.Result, content);
            return true;
        }
        catch (Exception) { return false; }
    }

    public void Clear()
    {
        uint id;
        lock (gate)
        {
            if (current is not { } shown) return;
            id = shown.Id;
            current = null;
        }
        try { _ = connection.CallMethodAsync(CloseNotification(id)); }
        catch (Exception) { }
    }

    private async Task ListenAsync()
    {
        try
        {
            var rule = new MatchRule
            {
                Type = MessageType.Signal, Interface = Service, Member = "ActionInvoked", Path = ObjectPath
            };
            await connection.AddMatchAsync(rule, (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Id: reader.ReadUInt32(), Key: reader.ReadString());
                },
                (error, invoked, _, _) =>
                {
                    if (error != null) return;
                    DeepLink? link;
                    lock (gate) link = current is { } shown && shown.Id == invoked.Id ? Target(shown.Content, invoked.Key) : null;
                    if (link != null) open(link);
                }, ObserverFlags.None, null, null, emitOnCapturedContext: false);
        }
        catch (Exception) { }
    }

    private MessageBuffer Notify(ToastContent content, uint replaces)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ObjectPath, Service, "Notify", "susssasa{sv}i", MessageFlags.None);
        writer.WriteString("Downbender");
        writer.WriteUInt32(replaces);
        writer.WriteString(DesktopEntry.IconName);
        writer.WriteString(content.Heading);
        writer.WriteString(Body(content, markup));
        writer.WriteArray(Actions(content));
        // The desktop entry gives the notification Downbender's name and icon in GNOME's list.
        writer.WriteDictionary(new Dictionary<string, Variant> { ["desktop-entry"] = new("downbender") });
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    private MessageBuffer CloseNotification(uint id)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ObjectPath, Service, "CloseNotification", "u", MessageFlags.None);
        writer.WriteUInt32(id);
        return writer.CreateMessage();
    }
}
