namespace Downbender;

/// <summary>The per-user folders of the XDG Base Directory specification.</summary>
internal static class LinuxPaths
{
    /// <summary>$XDG_CONFIG_HOME, or ~/.config. Browsers keep their native messaging hosts here.</summary>
    public static string ConfigHome(Func<string, string?>? env = null) => Folder(env, "XDG_CONFIG_HOME", ".config");

    /// <summary>$XDG_DATA_HOME, or ~/.local/share. Desktop entries and icons go here.</summary>
    public static string DataHome(Func<string, string?>? env = null) => Folder(env, "XDG_DATA_HOME", Path.Combine(".local", "share"));

    // The specification ignores a relative value.
    private static string Folder(Func<string, string?>? env, string variable, string fallback)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (env(variable) is { Length: > 0 } value && Path.IsPathRooted(value)) return value;
        string home = env("HOME") is { Length: > 0 } set ? set : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, fallback);
    }
}
