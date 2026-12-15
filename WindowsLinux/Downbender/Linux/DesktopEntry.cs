using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// Downbender's entry in the Linux app menu, which also makes it the handler of downbender://
/// links. An AppImage integrates with nothing by itself, so Downbender writes the entry on every
/// start and rewrites it when the AppImage moved, as Windows re-registers the copy that runs.
/// </summary>
internal static class DesktopEntry
{
    public const string FileName = "downbender.desktop";
    public const string IconName = "downbender";
    private const string MimeType = "x-scheme-handler/" + DeepLink.Scheme;

    /// <summary>
    /// The launcher as one quoted Exec argument. The quoting rule escapes ", `, $ and \ with a
    /// backslash; the string escape applied to every value then doubles each backslash; a literal %
    /// is written %% so it is not read as a field code.
    /// </summary>
    internal static string Quote(string path)
    {
        var quoted = new StringBuilder("\"");
        foreach (char c in path)
            quoted.Append(c switch
            {
                '\\' => @"\\\\",
                '"' or '`' or '$' => @"\\" + c,
                '%' => "%%",
                _ => c.ToString()
            });
        return quoted.Append('"').ToString();
    }

    internal static string Content(string launcher) =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        "Name=Downbender\n" +
        "Comment=Download manager for video, audio and files\n" +
        $"Exec={Quote(launcher)} %u\n" +
        $"Icon={IconName}\n" +
        "Terminal=false\n" +
        "Categories=Network;FileTransfer;\n" +
        $"MimeType={MimeType};\n" +
        "StartupWMClass=Downbender\n";

    /// <summary>
    /// Writes the entry and its 256 px icon under <paramref name="dataHome"/> when they changed, then
    /// registers the link handler, also again when the desktop has not recorded it (an earlier
    /// xdg-mime failed) in <paramref name="configHome"/>/mimeapps.list. True when it did anything.
    /// A launcher path with a line break or another control character, which the desktop file
    /// format cannot hold, is left alone.
    /// </summary>
    internal static bool Install(string launcher, string dataHome, string configHome, Func<byte[]> icon, Action<string[]> run)
    {
        if (launcher.Any(char.IsControl)) return false;
        string applications = Path.Combine(dataHome, "applications");
        bool changed = Write(Path.Combine(applications, FileName), Encoding.UTF8.GetBytes(Content(launcher)));
        changed |= Write(Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", IconName + ".png"), icon());
        if (!changed && HandlesLinks(Path.Combine(configHome, "mimeapps.list"))) return false;
        foreach (string[] command in new[] { ["xdg-mime", "default", FileName, MimeType], new[] { "update-desktop-database", applications } })
        {
            // Without these tools the entry still shows in the menu; links may need a new session.
            try { run(command); }
            catch (Exception) { }
        }
        return true;
    }

    // xdg-mime default writes "x-scheme-handler/downbender=downbender.desktop" there.
    private static bool HandlesLinks(string mimeApps)
    {
        try
        {
            return File.Exists(mimeApps) && Regex.IsMatch(File.ReadAllText(mimeApps),
                $@"(?m)^{Regex.Escape(MimeType)}={Regex.Escape(FileName)};?\s*$");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The app icon (Assets/AppIcon.png, 440 px) as the 256 px PNG the hicolor theme expects.</summary>
    internal static byte[] MenuIcon()
    {
        using var source = AssetLoader.Open(new Uri("avares://Downbender/Assets/AppIcon.png"));
        using var bitmap = new Bitmap(source);
        using var scaled = bitmap.CreateScaledBitmap(new PixelSize(256, 256));
        using var png = new MemoryStream();
        scaled.Save(png);
        return png.ToArray();
    }

    private static bool Write(string path, byte[] contents)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(contents)) return false;
        }
        catch (IOException) { }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Files.WriteDurably(path, contents);
        return true;
    }
}
