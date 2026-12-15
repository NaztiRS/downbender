using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Downbender;

/// <summary>
/// What the native host notes when the extension reaches it: the browser that started it (null
/// when it cannot tell), the program that browser started, and where the note goes.
/// </summary>
internal sealed record HostCall(Func<ExtensionBrowser?> Browser, string? Program, ExtensionSignals Signals);

/// <summary>A process as the native host sees it: its executable's name and, when readable, its full path and product name.</summary>
internal sealed record ProcessImage(string Name, string? Path = null, string? Product = null);

/// <summary>The process facts that tell which browser started the native host; tests use their own.</summary>
internal interface IProcessLookup
{
    int Current { get; }
    /// <summary>The process that owns a window, for Chrome's --parent-window handle.</summary>
    int? OwnerOf(long window);
    int? ParentOf(int process);
    ProcessImage? Image(int process);
}

/// <summary>
/// Which browser started this native host. On Windows, Chromium browsers pass
/// --parent-window=&lt;HWND&gt; (0 when the request comes from the extension's service worker, which
/// has no window) and start the host directly or, depending on version and policy, through
/// cmd.exe. So the window's owner is asked first, then the parent process, past cmd.exe. On Linux
/// there is no window handle: the parent process is asked, past the AppImage's launchers. Null
/// when it cannot tell, for example for a Chromium browser Downbender does not offer (Vivaldi,
/// Opera) reading Chrome's registration.
/// </summary>
internal static class BrowserCaller
{
    public static ExtensionBrowser? Identify(IReadOnlyList<string> arguments, IProcessLookup processes)
    {
        // Telling the browser apart is a nicety: nothing here may keep the host from answering.
        try
        {
            if (ParentWindow(arguments) is { } window && processes.OwnerOf(window) is { } owner
                && Classify(processes.Image(owner)) is { } browser)
                return browser;
            int? process = processes.ParentOf(processes.Current);
            for (int hop = 0; hop < 4 && process is { } id; hop++)
            {
                if (processes.Image(id) is not { } image) return null;
                if (!IsLauncher(FileName(image.Name))) return Classify(image);
                process = processes.ParentOf(id);
            }
        }
        catch (Exception) { }
        return null;
    }

    /// <summary>
    /// What may stand between the browser and Downbender: cmd.exe on Windows; on Linux a shell, the
    /// AppImage's runtime (the .AppImage file itself) and its AppRun.
    /// </summary>
    private static bool IsLauncher(string name) =>
        name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
        || name is "sh" or "bash" or "dash" or "AppRun" || name.EndsWith(".AppImage", StringComparison.Ordinal);

    /// <summary>The non-zero window handle of --parent-window=&lt;decimal&gt;, if any.</summary>
    internal static long? ParentWindow(IReadOnlyList<string> arguments)
    {
        const string Flag = "--parent-window=";
        foreach (string argument in arguments)
            if (argument.StartsWith(Flag, StringComparison.Ordinal)
                && long.TryParse(argument.AsSpan(Flag.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long handle) && handle != 0)
                return handle;
        return null;
    }

    /// <summary>
    /// msedge.exe is Edge and brave.exe Brave. Google Chrome and Chromium both run chrome.exe: the
    /// product name in its version resource tells them apart (ungoogled and portable Chromium
    /// builds included), the install folder when that is unreadable.
    /// </summary>
    internal static ExtensionBrowser? Classify(ProcessImage? image)
    {
        if (image == null) return null;
        string name = FileName(image.Name);
        if (name.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase)) return ExtensionBrowser.Edge;
        if (name.Equals("brave.exe", StringComparison.OrdinalIgnoreCase)) return ExtensionBrowser.Brave;
        // Linux: /opt/microsoft/msedge/msedge, /opt/brave.com/brave/brave, /opt/google/chrome/chrome and
        // Chromium's /usr/lib/chromium/chromium (or chrome, in some distributions).
        if (name is "msedge") return ExtensionBrowser.Edge;
        if (name is "brave") return ExtensionBrowser.Brave;
        if (name is "chrome" or "chromium")
        {
            string where = image.Path ?? "";
            if (where.Contains("/chromium", StringComparison.Ordinal)) return ExtensionBrowser.Chromium;
            return name == "chrome" && where.Contains("/google/chrome", StringComparison.Ordinal) ? ExtensionBrowser.Chrome : null;
        }
        if (!name.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)) return null;
        string product = image.Product ?? "";
        if (product.Contains("Chromium", StringComparison.OrdinalIgnoreCase)) return ExtensionBrowser.Chromium;
        if (product.StartsWith("Google Chrome", StringComparison.OrdinalIgnoreCase)) return ExtensionBrowser.Chrome;
        if (product.Length > 0) return null;
        string path = (image.Path ?? "").Replace('/', '\\');
        if (path.Contains(@"\Google\Chrome", StringComparison.OrdinalIgnoreCase)) return ExtensionBrowser.Chrome;
        if (path.Contains(@"\Chromium\", StringComparison.OrdinalIgnoreCase)) return ExtensionBrowser.Chromium;
        return null;
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
}

/// <summary>The real processes: one Toolhelp snapshot for parents and names, then each process's own image.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsProcessLookup : IProcessLookup
{
    private Dictionary<int, (int Parent, string Name)>? processes;

    public int Current => Environment.ProcessId;

    public int? OwnerOf(long window) => GetWindowThreadProcessId((nint)window, out uint process) != 0 && process != 0 ? (int)process : null;

    public int? ParentOf(int process)
    {
        if (!Snapshot().TryGetValue(process, out var entry) || entry.Parent == 0) return null;
        // A parent that ended may have handed its number to a newer process, which can't be the parent.
        return Started(entry.Parent) is { } parent && Started(process) is { } child && parent > child ? null : entry.Parent;
    }

    public ProcessImage? Image(int process)
    {
        string? path = ImagePath(process);
        string? name = path != null ? Path.GetFileName(path) : Snapshot().TryGetValue(process, out var entry) ? entry.Name : null;
        if (string.IsNullOrEmpty(name)) return null;
        string? product = null;
        try { if (path != null) product = FileVersionInfo.GetVersionInfo(path).ProductName; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new(name, path, product);
    }

    private Dictionary<int, (int Parent, string Name)> Snapshot()
    {
        if (processes != null) return processes;
        processes = [];
        nint snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot is 0 or -1) return processes;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                processes[(int)entry.ProcessId] = ((int)entry.ParentProcessId, entry.ExeFile ?? "");
        }
        finally { CloseHandle(snapshot); }
        return processes;
    }

    private static long? Started(int process)
    {
        nint handle = OpenProcess(QueryLimitedInformation, false, (uint)process);
        if (handle == 0) return null;
        try { return GetProcessTimes(handle, out long created, out _, out _, out _) ? created : null; }
        finally { CloseHandle(handle); }
    }

    private static string? ImagePath(int process)
    {
        nint handle = OpenProcess(QueryLimitedInformation, false, (uint)process);
        if (handle == 0) return null;
        try
        {
            var buffer = new char[32768];
            uint size = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0 ? new string(buffer, 0, (int)size) : null;
        }
        finally { CloseHandle(handle); }
    }

    private const uint SnapProcess = 0x2, QueryLimitedInformation = 0x1000;

    // PROCESSENTRY32W.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, uint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(nint process, uint flags, [Out] char[] name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);
}
