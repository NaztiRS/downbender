namespace Downbender;

/// <summary>
/// Completion sounds from the freedesktop sound theme, played with the first player found:
/// PipeWire's, PulseAudio's, then libcanberra's. Without one, completions stay silent.
/// </summary>
internal static class LinuxSounds
{
    private const string Theme = "/usr/share/sounds/freedesktop/stereo/";

    public static void Play(bool success)
    {
        if (Command(success, File.Exists, LinuxDesktop.PathDirs()) is not { } command) return;
        try { LinuxDesktop.Start(command); }
        catch (Exception) { }
    }

    internal static string[]? Command(bool success, Func<string, bool> exists, IEnumerable<string> pathDirs)
    {
        string sound = Theme + (success ? "complete.oga" : "dialog-warning.oga");
        if (!exists(sound)) return null;
        string[] dirs = pathDirs.ToArray();
        foreach (string player in new[] { "pw-play", "paplay", "canberra-gtk-play" })
            if (dirs.Select(dir => Path.Combine(dir, player)).FirstOrDefault(exists) is { } program)
                return player == "canberra-gtk-play" ? [program, "-f", sound] : [program, sound];
        return null;
    }
}
