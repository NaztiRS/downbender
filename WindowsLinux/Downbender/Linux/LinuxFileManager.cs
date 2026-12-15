using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace Downbender;

/// <summary>
/// Shows files and folders in the desktop's file manager: Files (Nautilus) on Ubuntu selects the
/// file through org.freedesktop.FileManager1; without that service, its folder opens with xdg-open.
/// </summary>
internal static class LinuxFileManager
{
    public static void Reveal(string path) => _ = RevealAsync(path);

    public static void Open(string folder) => Start(OpenCommand(folder));

    internal static string FileUri(string path) =>
        "file://" + string.Join("/", Path.GetFullPath(path).Split('/').Select(Uri.EscapeDataString));

    internal static string[] OpenCommand(string folder) => ["xdg-open", folder];

    private static async Task RevealAsync(string path)
    {
        try
        {
            var connection = Connection.Session;
            await connection.CallMethodAsync(ShowItems(connection, path));
        }
        catch (Exception)
        {
            try { Open(Path.GetDirectoryName(path) ?? path); }
            catch (Exception) { }
        }
    }

    private static MessageBuffer ShowItems(Connection connection, string path)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.FileManager1", "/org/freedesktop/FileManager1",
            "org.freedesktop.FileManager1", "ShowItems", "ass", MessageFlags.None);
        writer.WriteArray(new[] { FileUri(path) });
        writer.WriteString("");
        return writer.CreateMessage();
    }

    internal static void Start(string[] command)
    {
        var start = new ProcessStartInfo(command[0]) { UseShellExecute = false };
        foreach (string argument in command[1..]) start.ArgumentList.Add(argument);
        Process.Start(start)?.Dispose();
    }
}
