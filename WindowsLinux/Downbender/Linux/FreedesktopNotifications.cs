using Tmds.DBus.Protocol;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// Desktop notifications on Linux through org.freedesktop.Notifications. Its click ("default") and
/// its button ("action") arrive as an ActionInvoked signal to this process, which follows the same
/// downbender:// links a Windows notification opens. One notification at a time, as on Windows:
/// each new one replaces the last. Nothing here waits for the desktop: the queue's UI thread asks,
/// and the bus answers when it answers.
/// </summary>
internal sealed class FreedesktopNotifications : INotificationSink
{
    private const string Service = "org.freedesktop.Notifications", ObjectPath = "/org/freedesktop/Notifications";

    private readonly Func<ToastContent, uint, Task<uint>> notify;
    private readonly Action<uint> close;
    private readonly Action<DeepLink> open;
    private readonly object gate = new();
    private (uint Id, ToastContent Content)? current;
    private uint last;
    private volatile bool markup;
    private volatile bool available = true;

    /// <param name="notify">Sends a notification, replacing the given id (0: none); answers its id.</param>
    internal FreedesktopNotifications(Func<ToastContent, uint, Task<uint>> notify, Action<uint> close, Action<DeepLink> open, bool markup)
    {
        this.notify = notify;
        this.close = close;
        this.open = open;
        this.markup = markup;
    }

    /// <summary>False once the desktop turned out to have no notification service: completions then play a sound.</summary>
    internal bool Available
    {
        get => available;
        set => available = value;
    }

    /// <summary>Null without a session bus. Whether the service exists is learned in the background.</summary>
    public static FreedesktopNotifications? Create(Action<DeepLink> open)
    {
        if (Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS") is not { Length: > 0 }) return null;
        Connection connection;
        try { connection = Connection.Session; }
        catch (Exception) { return null; }
        FreedesktopNotifications? sink = null;
        sink = new FreedesktopNotifications(
            (content, replaces) => Task.Run(() => connection.CallMethodAsync(Notify(connection, content, replaces, sink!.markup),
                (message, _) => message.GetBodyReader().ReadUInt32(), null)),
            id => _ = Task.Run(() => connection.CallMethodAsync(CloseNotification(connection, id))),
            open, markup: true);
        _ = Task.Run(() => sink.ProbeAsync(connection));
        return sink;
    }

    /// <summary>
    /// The body as the server reads it. Servers with "body-markup" (GNOME's among them) read a little
    /// HTML there, and the body holds download titles chosen by websites: escaped, they stay text.
    /// </summary>
    internal static string Body(ToastContent content, bool markup) =>
        markup ? content.Body.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;") : content.Body;

    internal static string[] Actions(ToastContent content) => ["default", Tr.T("Open Downbender"), "action", content.ActionTitle];

    internal static DeepLink? Target(ToastContent content, string key) => key switch
    {
        "default" => content.Launch,
        "action" => content.Action,
        _ => null
    };

    public bool Show(ToastContent content)
    {
        if (!available) return false;
        uint replaces;
        lock (gate) replaces = last;
        Task<uint> sent;
        try { sent = notify(content, replaces); }
        catch (Exception) { return false; }
        sent.ContinueWith(answer =>
        {
            if (!answer.IsCompletedSuccessfully) return;
            lock (gate)
            {
                last = answer.Result;
                current = (answer.Result, content);
            }
        }, TaskContinuationOptions.ExecuteSynchronously);
        return true;
    }

    public void Clear()
    {
        uint id;
        lock (gate)
        {
            if (current is not { } shown) return;
            id = shown.Id;
            current = null;
            last = 0;
        }
        try { close(id); }
        catch (Exception) { }
    }

    /// <summary>The desktop's ActionInvoked signal: follows the click or the button of the current notification.</summary>
    internal void OnAction(uint id, string key)
    {
        DeepLink? link;
        lock (gate) link = current is { } shown && shown.Id == id ? Target(shown.Content, key) : null;
        if (link != null) open(link);
    }

    // Whether the service exists (running, or started on demand), whether it reads markup, and its
    // ActionInvoked signal. Unknown capabilities count as markup: escaped text shows a stray entity
    // at worst, never a link.
    private async Task ProbeAsync(Connection connection)
    {
        try
        {
            bool running = await connection.CallMethodAsync(LinuxDesktop.NameHasOwner(connection, Service),
                (message, _) => message.GetBodyReader().ReadBool(), null);
            if (!running && !(await connection.ListActivatableServicesAsync()).Contains(Service))
            {
                available = false;
                return;
            }
            var capabilities = await connection.CallMethodAsync(GetCapabilities(connection),
                (message, _) => message.GetBodyReader().ReadArrayOfString(), null);
            markup = capabilities.Contains("body-markup");
            var rule = new MatchRule { Type = MessageType.Signal, Interface = Service, Member = "ActionInvoked", Path = ObjectPath };
            await connection.AddMatchAsync(rule, (message, _) =>
                {
                    var reader = message.GetBodyReader();
                    return (Id: reader.ReadUInt32(), Key: reader.ReadString());
                },
                (error, invoked, _, _) =>
                {
                    if (error == null) OnAction(invoked.Id, invoked.Key);
                }, ObserverFlags.None, null, null, emitOnCapturedContext: false);
        }
        catch (Exception) { available = false; }
    }

    private static MessageBuffer Notify(Connection connection, ToastContent content, uint replaces, bool markup)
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
        writer.WriteDictionary(new Dictionary<string, VariantValue> { ["desktop-entry"] = VariantValue.String("downbender") });
        writer.WriteInt32(-1);
        return writer.CreateMessage();
    }

    private static MessageBuffer GetCapabilities(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ObjectPath, Service, "GetCapabilities", null, MessageFlags.None);
        return writer.CreateMessage();
    }

    private static MessageBuffer CloseNotification(Connection connection, uint id)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Service, ObjectPath, Service, "CloseNotification", "u", MessageFlags.None);
        writer.WriteUInt32(id);
        return writer.CreateMessage();
    }
}
