namespace Downbender;

/// <summary>
/// Where Downbender integrates with the desktop: Windows and Linux. macOS runs this app only in
/// development and tests, where the integration stays off.
/// </summary>
internal static class Desktop
{
    public static bool Integrated => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// The program other apps should start: the AppImage file when running from one (its runtime
    /// sets APPIMAGE; the program itself sits in a mount that changes on every start), otherwise
    /// this process's executable.
    /// </summary>
    public static string? Launcher(Func<string, string?>? env = null, string? processPath = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        return env("APPIMAGE") is { Length: > 0 } appImage ? appImage : processPath ?? Environment.ProcessPath;
    }
}
