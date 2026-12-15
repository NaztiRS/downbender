using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Downbender;

/// <summary>What the Linux pieces share: the session bus, starting programs and the PATH.</summary>
internal static class LinuxDesktop
{
    /// <summary>
    /// Whether a service runs on the session bus, or the bus can start it, within
    /// <paramref name="timeout"/>; false when there is no session bus.
    /// </summary>
    public static bool HasService(string name, TimeSpan timeout, bool orActivatable = false)
    {
        try
        {
            // On the thread pool: callers wait on the UI thread, which the bus must never need.
            var connection = Connection.Session;
            var owned = Task.Run(() => connection.CallMethodAsync(NameHasOwner(connection, name),
                (message, _) => message.GetBodyReader().ReadBool(), null));
            if (owned.Wait(timeout) && owned.Result) return true;
            if (!orActivatable) return false;
            var activatable = Task.Run(connection.ListActivatableServicesAsync);
            return activatable.Wait(timeout) && activatable.Result.Contains(name);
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

    /// <summary>Starts a program without waiting for it; .NET reaps it when it exits.</summary>
    public static void Start(string[] command)
    {
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false };
        foreach (string argument in command[1..]) start.ArgumentList.Add(argument);
        Process.Start(start)?.Dispose();
    }

    /// <summary>The folders of the PATH.</summary>
    public static string[] PathDirs() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
}
