using Downbender;

// Linux behaviour, tested through injected environment, paths and fakes so it runs on macOS too.
internal static partial class Tests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    private static async Task TestLinux()
    {
        TestLinuxPaths();
        TestLinuxFileManager();
        await Task.CompletedTask;
    }

    private static void TestLinuxFileManager()
    {
        Check(LinuxFileManager.FileUri("/home/a/My Videos/clip #1.mp4") == "file:///home/a/My%20Videos/clip%20%231.mp4",
            "Hand the file manager a file URI with every special character escaped");
        Check(LinuxFileManager.OpenCommand("/home/a/Downloads").SequenceEqual(["xdg-open", "/home/a/Downloads"]),
            "Open folders with the desktop's default file manager");
    }

    private static void TestLinuxPaths()
    {
        Check(Desktop.Launcher(Env(("APPIMAGE", "/home/a/Apps/Downbender-linux-x64.AppImage")), "/tmp/.mount_x/Downbender")
              == "/home/a/Apps/Downbender-linux-x64.AppImage", "Register the AppImage file, not its temporary mount");
        Check(Desktop.Launcher(Env(), "/opt/d/Downbender") == "/opt/d/Downbender", "Register the program itself outside an AppImage");
        Check(Desktop.Launcher(Env(("APPIMAGE", "")), "/opt/d/Downbender") == "/opt/d/Downbender", "Treat an empty APPIMAGE as unset");
        Check(LinuxPaths.ConfigHome(Env(("HOME", "/home/a"))) == "/home/a/.config", "Default the config folder to ~/.config");
        Check(LinuxPaths.ConfigHome(Env(("HOME", "/home/a"), ("XDG_CONFIG_HOME", "/x/cfg"))) == "/x/cfg",
            "Use XDG_CONFIG_HOME when it is set");
        Check(LinuxPaths.ConfigHome(Env(("HOME", "/home/a"), ("XDG_CONFIG_HOME", "cfg"))) == "/home/a/.config",
            "Ignore a relative XDG_CONFIG_HOME");
        Check(LinuxPaths.DataHome(Env(("HOME", "/home/a"))) == "/home/a/.local/share", "Default the data folder to ~/.local/share");
        Check(LinuxPaths.DataHome(Env(("HOME", "/home/a"), ("XDG_DATA_HOME", "/x/data"))) == "/x/data",
            "Use XDG_DATA_HOME when it is set");
    }
}
