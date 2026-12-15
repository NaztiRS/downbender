using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Downbender;

// Brings a window forward after the user sent a link from the browser. Windows only lets the
// foreground process, or a process it allowed, activate a window. The native host passes the
// browser's right on with AllowSetForegroundWindow. If Windows still refuses, the window is
// lifted above other normal windows without taking the keyboard, and the taskbar button flashes.
internal static class Frontmost
{
    private const uint NoSize = 0x0001, NoMove = 0x0002, NoActivate = 0x0010;
    private const uint FlashAll = 0x3;
    private static readonly IntPtr Topmost = new(-1), NotTopmost = new(-2);

    // `window` is the window to show, possibly a dialog; `main` owns the taskbar button.
    public static void Raise(Window window, Window main)
    {
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        window.Activate();
        if (!OperatingSystem.IsWindows() || Handle(window) is not IntPtr hwnd) return;
        try
        {
            if (GetForegroundWindow() == hwnd) return;
            SetWindowPos(hwnd, Topmost, 0, 0, 0, 0, NoMove | NoSize | NoActivate);
            SetWindowPos(hwnd, NotTopmost, 0, 0, 0, 0, NoMove | NoSize | NoActivate);
            // A few flashes; Windows then keeps the button highlighted until the user switches.
            var flash = new FlashInfo
            {
                Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = Handle(main) ?? hwnd, Flags = FlashAll, Count = 5
            };
            FlashWindowEx(ref flash);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    private static IntPtr? Handle(Window window) =>
        window.TryGetPlatformHandle()?.Handle is IntPtr handle && handle != IntPtr.Zero ? handle : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
