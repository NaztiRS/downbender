namespace Downbender.Core;

/// <summary>The desktop systems Downbender's Avalonia app runs on.</summary>
public enum DesktopSystem
{
    Windows,
    Linux
}

public static class DesktopSystems
{
    /// <summary>The system Downbender runs on. macOS (development and tests) behaves as Windows.</summary>
    public static DesktopSystem Current => OperatingSystem.IsLinux() ? DesktopSystem.Linux : DesktopSystem.Windows;
}
