using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Downbender;

/// <summary>What the Linux pieces share: the session bus, starting programs and the PATH.</summary>
internal static class LinuxDesktop
{
    // Set by the AppImage runtime and Velopack's AppRun for Downbender alone.
    private static readonly string[] AppImageVariables = ["APPIMAGE", "APPDIR", "OWD", "ARGV0"];

    /// <summary>org.freedesktop.DBus.NameHasOwner(name): whether a service runs on the bus.</summary>
    internal static MessageBuffer NameHasOwner(Connection connection, string name)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s",
            MessageFlags.None);
        writer.WriteString(name);
        return writer.CreateMessage();
    }

    /// <summary>Starts a program without waiting for it; .NET reaps it when it exits.</summary>
    public static void Start(string[] command) => Process.Start(StartInfo(command))?.Dispose();

    /// <summary>
    /// A program to start from Downbender, outside the AppImage: in the home folder rather than the
    /// mount's, without the AppImage's variables or its folders on the PATH (AppRun puts
    /// $APPDIR/usr/bin first). A browser started this way outlives Downbender and its mount.
    /// </summary>
    internal static ProcessStartInfo StartInfo(string[] command, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false };
        foreach (string argument in command[1..]) start.ArgumentList.Add(argument);
        if (env("HOME") is { Length: > 0 } home) start.WorkingDirectory = home;
        foreach (string name in AppImageVariables) start.Environment.Remove(name);
        if (env("APPDIR") is { Length: > 0 } appDir)
        {
            string mount = Path.TrimEndingDirectorySeparator(appDir) + "/";
            start.Environment["PATH"] = string.Join(':', (env("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
                .Where(dir => !(dir + "/").StartsWith(mount, StringComparison.Ordinal)));
        }
        return start;
    }

    /// <summary>The folders of the PATH.</summary>
    public static string[] PathDirs() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
}
