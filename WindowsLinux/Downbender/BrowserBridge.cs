using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Downbender.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Downbender;

// Answer byte sent from the open window to the short-lived native host. Older hosts only know
// that 1 means accepted, so new values must keep 1 for success.
public enum BridgeAnswer : byte { Busy = 0, Accepted = 1, Closing = 2 }

public enum BridgeRegistration { Off, Current, Moved }

public enum ExtensionBrowser { Chrome, Brave, Edge, Chromium }

/// <summary>
/// A Chromium browser that can run Downbender Companion. <see cref="Keys"/> are the folders under
/// HKCU\Software whose NativeMessagingHosts key the browser reads, the first being the one it
/// checks first; <see cref="Program"/> is its executable below Program Files or %LOCALAPPDATA%.
/// On Linux it reads <see cref="LinuxFolder"/> below ~/.config, and runs as one of
/// <see cref="LinuxCommands"/>.
/// </summary>
public sealed record ExtensionBrowserInfo(ExtensionBrowser Id, string Name, string ExtensionsPage, string[] Keys, string Program,
    string LinuxFolder, string[] LinuxCommands);

// Chrome, Brave, Edge and Chromium start a short-lived native host for each sendNativeMessage.
// Only the running desktop window may accept a URL, using the usual review flow.
public static class BrowserBridge
{
    public const string Origin = "chrome-extension://bfcndjoodnplbimoicmombomihhbjedm/";
    internal const string HostName = "com.naztirs.downbender";
    private const string Name = HostName;
    private static readonly string Manifest = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Downbender", Name + ".json");
    internal static readonly string PipeName = "Downbender-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Manifest)))[..16];

    /// <summary>
    /// In the order of the macOS picker. Where each browser looks on Windows (Chromium's
    /// launch_context_win.cc): Chrome reads Google\Chrome; Edge reads Microsoft\Edge, then
    /// Chromium's and Chrome's keys; Chromium-branded builds, Brave included, read Chromium, then
    /// Chrome's key. So Brave and Chromium share one registration. Brave's own folder is written
    /// too, in case a later Brave reads it.
    /// </summary>
    public static IReadOnlyList<ExtensionBrowserInfo> Supported { get; } =
    [
        new(ExtensionBrowser.Chrome, "Google Chrome", "chrome://extensions/", [@"Google\Chrome"], @"Google\Chrome\Application\chrome.exe",
            "google-chrome", ["google-chrome-stable", "google-chrome"]),
        new(ExtensionBrowser.Brave, "Brave", "brave://extensions/", ["Chromium", @"BraveSoftware\Brave-Browser"],
            @"BraveSoftware\Brave-Browser\Application\brave.exe", "BraveSoftware/Brave-Browser", ["brave-browser", "brave"]),
        new(ExtensionBrowser.Edge, "Microsoft Edge", "edge://extensions/", [@"Microsoft\Edge"], @"Microsoft\Edge\Application\msedge.exe",
            "microsoft-edge", ["microsoft-edge-stable", "microsoft-edge"]),
        new(ExtensionBrowser.Chromium, "Chromium", "chrome://extensions/", ["Chromium"], @"Chromium\Application\chrome.exe",
            "chromium", ["chromium", "chromium-browser"]),
    ];

    // The browsers an older Downbender connected together with one button.
    private static readonly ExtensionBrowser[] Legacy = [ExtensionBrowser.Chrome, ExtensionBrowser.Edge];

    public static ExtensionBrowserInfo Info(ExtensionBrowser browser) => Supported.First(b => b.Id == browser);

    internal static string Key(string folder) => $@"Software\{folder}\NativeMessagingHosts\{Name}";

    public static bool Enabled() => Registration() == BridgeRegistration.Current;

    // Moved means the helper was connected from another copy of Downbender, for example an
    // older folder or a different extracted ZIP. The pipe name only depends on the manifest
    // location, so the running copy can take over by registering itself again.
    public static BridgeRegistration Registration() => Registration(Manifest, Desktop.Launcher());

    internal static BridgeRegistration Registration(string manifest, string? executable)
    {
        if (!File.Exists(manifest)) return BridgeRegistration.Off;
        return RegisteredPath(manifest) is string path && executable != null
            && string.Equals(Path.GetFullPath(path), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)
            ? BridgeRegistration.Current : BridgeRegistration.Moved;
    }

    public static string? RegisteredPath() => RegisteredPath(Manifest);

    private static string? RegisteredPath(string manifest)
    {
        try
        {
            using var host = JsonDocument.Parse(File.ReadAllText(manifest));
            return host.RootElement.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                ? path.GetString() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>
    /// Enabling points the connection at this copy of Downbender. Browsers connected before keep
    /// their registration; when none is, Chrome and Edge are connected, as the window's own
    /// "Connect Chrome and Edge?" button promises. Disabling disconnects every browser.
    /// </summary>
    public static void Register(bool enable) => Register(enable, HostRegistry.Current(), Manifest, Desktop.Launcher());

    internal static void Register(bool enable, IHostRegistry registry, string manifest, string? executable)
    {
        if (!enable)
        {
            foreach (var browser in Supported) Disconnect(browser.Id, registry, manifest);
            return;
        }
        WriteManifest(manifest, executable);
        if (!Supported.Any(b => IsConnected(b.Id, registry, manifest)))
            foreach (var browser in Legacy) Connect(browser, registry, manifest, executable);
    }

    /// <summary>
    /// True when <paramref name="browser"/> finds Downbender's manifest under its own key. That is
    /// only the registration: whether the extension uses it is <see cref="Status(ExtensionBrowser)"/>.
    /// </summary>
    public static bool IsConnected(ExtensionBrowser browser) => IsConnected(browser, HostRegistry.Current(), Manifest);

    internal static bool IsConnected(ExtensionBrowser browser, IHostRegistry registry, string manifest) =>
        File.Exists(manifest) && string.Equals(registry.Get(registry.Keys(browser)[0]), manifest, StringComparison.OrdinalIgnoreCase);

    // Where each browser looks on Windows when its own key is missing, in order (see Supported).
    internal static ExtensionBrowser[] WindowsFallbacks(ExtensionBrowser browser) => browser switch
    {
        ExtensionBrowser.Edge => [ExtensionBrowser.Chromium, ExtensionBrowser.Chrome],
        ExtensionBrowser.Brave or ExtensionBrowser.Chromium => [ExtensionBrowser.Chrome],
        _ => []
    };

    /// <summary>
    /// The browser whose connection <paramref name="browser"/> uses because it has none of its own
    /// (Edge reaches Downbender through Chromium's or Chrome's key, Brave and Chromium through
    /// Chrome's), or null when it isn't connected that way.
    /// </summary>
    public static ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser) =>
        ConnectedThrough(browser, HostRegistry.Current(), Manifest);

    internal static ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser, IHostRegistry registry, string manifest)
    {
        // A key of its own, even one pointing elsewhere, is the only one the browser reads.
        if (!File.Exists(manifest) || registry.Get(registry.Keys(browser)[0]) != null) return null;
        foreach (var other in registry.Fallbacks(browser))
            if (registry.Get(registry.Keys(other)[0]) is string value)
                return string.Equals(value, manifest, StringComparison.OrdinalIgnoreCase) ? other : null;
        return null;
    }

    /// <summary>Registers this copy as the native host of <paramref name="browser"/>.</summary>
    public static void Connect(ExtensionBrowser browser) => Connect(browser, HostRegistry.Current(), Manifest, Desktop.Launcher());

    internal static void Connect(ExtensionBrowser browser, IHostRegistry registry, string manifest, string? executable)
    {
        var before = Supported.Select(b => b.Id).Where(b => !IsRegistered(b, registry, manifest)).ToList();
        WriteManifest(manifest, executable);
        foreach (string key in registry.Keys(browser)) registry.Set(key, manifest);
        // Browsers set up from scratch, the ones that now reach Downbender through these keys
        // included, wait for the extension again whatever an earlier setup heard. A browser that was
        // registered already (this copy connecting it again) keeps what it heard.
        var fresh = before.Where(b => IsRegistered(b, registry, manifest)).ToList();
        if (fresh.Count > 0) ExtensionSignals.Beside(manifest).SetUp(fresh, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Removes the keys of <paramref name="browser"/> that point at Downbender (Brave and Chromium
    /// share theirs). The manifest goes with the last connected browser.
    /// </summary>
    public static void Disconnect(ExtensionBrowser browser) => Disconnect(browser, HostRegistry.Current(), Manifest);

    internal static void Disconnect(ExtensionBrowser browser, IHostRegistry registry, string manifest)
    {
        foreach (string key in registry.Keys(browser))
            if (string.Equals(registry.Get(key), manifest, StringComparison.OrdinalIgnoreCase)) registry.Delete(key);
        bool left = Supported.Any(b => IsConnected(b.Id, registry, manifest));
        if (!left) File.Delete(manifest);
        // What the extension said in this browser, and in any other that no longer reaches
        // Downbender, is forgotten; all of it with the last registration. A note that survives
        // (a locked file) is harmless: setting a browser up again starts it over.
        var gone = Supported.Select(b => b.Id).Where(b => b == browser || !IsRegistered(b, registry, manifest))
            .Select(b => ExtensionSignals.KeyOf(b)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try { ExtensionSignals.Beside(manifest).Forget((key, _) => !left || gone.Contains(key)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Not set up when no registration reaches Downbender from <paramref name="browser"/>; Waiting
    /// when one does, its own or another browser's (see <see cref="ConnectedThrough(ExtensionBrowser)"/>),
    /// but Downbender Companion has not reached this copy from that browser since it was set up;
    /// Connected once it has (it says so on install, on every browser start and with each link).
    /// </summary>
    public static ExtensionStatus Status(ExtensionBrowser browser) => Status(browser, HostRegistry.Current(), Manifest);

    internal static ExtensionStatus Status(ExtensionBrowser browser, IHostRegistry registry, string manifest) =>
        !IsRegistered(browser, registry, manifest) ? ExtensionStatus.NotSetUp
        : Heard(ExtensionSignals.Beside(manifest).Get(browser), manifest) != null ? ExtensionStatus.Connected
        : ExtensionStatus.Waiting;

    /// <summary>
    /// When the extension last reached this copy from a browser Downbender could not identify, if
    /// that was after <paramref name="browser"/> was set up; null otherwise.
    /// </summary>
    public static DateTimeOffset? HeardUnidentified(ExtensionBrowser browser) => HeardUnidentified(browser, Manifest);

    internal static DateTimeOffset? HeardUnidentified(ExtensionBrowser browser, string manifest)
    {
        var all = ExtensionSignals.Beside(manifest).Read();
        if (Heard(all.GetValueOrDefault(ExtensionSignals.Unidentified), manifest) is not { } seen) return null;
        return all.GetValueOrDefault(ExtensionSignals.KeyOf(browser))?.SetUp is { } setUp && seen < setUp ? null : seen;
    }

    private static bool IsRegistered(ExtensionBrowser browser, IHostRegistry registry, string manifest) =>
        IsConnected(browser, registry, manifest) || ConnectedThrough(browser, registry, manifest) != null;

    // A note counts only when the program that took it is the one the browsers start now: after
    // this copy takes over another one's registration, the extension has to speak again.
    private static DateTimeOffset? Heard(ExtensionSighting? sighting, string manifest) =>
        sighting is { Seen: { } seen, Program: { } program } && RegisteredPath(manifest) is { } registered && SamePath(program, registered)
            ? seen : null;

    private static bool SamePath(string first, string second)
    {
        try { return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    internal static bool IsInside(string path, string folder)
    {
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// The folder an uninstall removes: Velopack's install folder (…\NaztiRS.Downbender, which holds
    /// Update.exe) for a program in its "current" folder, otherwise the program's own folder.
    /// </summary>
    internal static string InstallFolder(string programFolder, Func<string, bool> exists)
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder));
        return Path.GetFileName(folder).Equals("current", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(folder) is { } root && exists(Path.Combine(root, "Update.exe"))
            ? root : folder;
    }

    /// <summary>
    /// While the copy in <paramref name="folder"/> is uninstalled: the browser registration goes when
    /// it starts this copy, a program inside that folder or one that no longer exists (an older or
    /// deleted copy), and with it every note of the extension. A registration that starts another
    /// existing copy stays; only the notes taken by programs that are going are forgotten.
    /// </summary>
    public static void Uninstall(string folder) => Uninstall(folder, HostRegistry.Current(), Manifest, Desktop.Launcher(), File.Exists);

    /// <returns>True when the registration was removed.</returns>
    internal static bool Uninstall(string folder, IHostRegistry registry, string manifest, string? executable, Func<string, bool> exists)
    {
        bool Going(string? program) => program == null || !exists(program) || IsInside(program, folder)
            || (executable != null && SamePath(program, executable));
        // Without a manifest no copy uses the keys that still point at it.
        if (!File.Exists(manifest) || Going(RegisteredPath(manifest)))
        {
            Register(false, registry, manifest, executable);
            return true;
        }
        ExtensionSignals.Beside(manifest).Forget((_, sighting) => sighting.Program is { } program && Going(program));
        return false;
    }

    private static void WriteManifest(string manifest, string? executable)
    {
        if (executable == null) throw new InvalidOperationException(Tr.T("Downbender cannot find its own program file."));
        var json = JsonSerializer.Serialize(new
        {
            name = Name, description = "Send links to Downbender", type = "stdio",
            path = executable, allowed_origins = new[] { Origin }
        });
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        File.WriteAllText(manifest, json);
    }

    /// <summary>The browser's executable, if it is installed for this user or the machine.</summary>
    [SupportedOSPlatform("windows")]
    public static string? Locate(ExtensionBrowser browser)
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];
        return Locate(Info(browser), roots, File.Exists, RegisteredBrowsers());
    }

    /// <summary>
    /// Looks in the browser's standard install folders, then among the programs Windows lists as
    /// web browsers (<paramref name="registered"/>), matched by the end of their path.
    /// </summary>
    internal static string? Locate(ExtensionBrowserInfo browser, IEnumerable<string> roots, Func<string, bool> exists,
        IEnumerable<string> registered)
    {
        foreach (string root in roots.Where(r => r.Length > 0))
            if (Path.Combine(root, browser.Program) is var path && exists(path)) return path;
        string suffix = @"\" + browser.Program;
        return registered.FirstOrDefault(path => path.Replace('/', '\\').EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && exists(path));
    }

    /// <summary>
    /// The browser's program on Linux: the first of its commands found in <paramref name="pathDirs"/>
    /// (the PATH). Snap packages are passed over: their confinement keeps them from starting Downbender.
    /// </summary>
    internal static string? LocateLinux(ExtensionBrowserInfo browser, IEnumerable<string> pathDirs, Func<string, bool> exists)
    {
        foreach (string dir in pathDirs.Where(d => d.Length > 0 && !IsInside(d, "/snap")))
        foreach (string command in browser.LinuxCommands)
            if (Path.Combine(dir, command) is var path && exists(path) && !LeadsToSnap(path)) return path;
        return null;
    }

    /// <summary>
    /// True for a program that only starts a Snap: a link into /snap, or a short script naming it,
    /// like Ubuntu's chromium-browser package, which installs the Chromium Snap behind /usr/bin.
    /// </summary>
    internal static bool LeadsToSnap(string path)
    {
        try
        {
            var program = new FileInfo(path);
            if (program.LinkTarget != null && program.ResolveLinkTarget(returnFinalTarget: true) is { } target
                && IsInside(target.FullName, "/snap"))
                return true;
            if (program.Length is > 0 and < 64 * 1024)
            {
                string text = File.ReadAllText(path);
                return text.StartsWith("#!", StringComparison.Ordinal) && text.Contains("/snap/", StringComparison.Ordinal);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    // The executables of HKLM/HKCU\SOFTWARE\Clients\StartMenuInternet\*\shell\open\command.
    [SupportedOSPlatform("windows")]
    private static List<string> RegisteredBrowsers()
    {
        var paths = new List<string>();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (string list in new[] { @"SOFTWARE\Clients\StartMenuInternet", @"SOFTWARE\WOW6432Node\Clients\StartMenuInternet" })
        {
            try
            {
                using var clients = hive.OpenSubKey(list);
                foreach (string name in clients?.GetSubKeyNames() ?? [])
                {
                    using var command = clients!.OpenSubKey(name + @"\shell\open\command");
                    if (ProgramOf(command?.GetValue("") as string) is { } path) paths.Add(path);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return paths;
    }

    // "C:\…\chrome.exe" --flag  →  C:\…\chrome.exe
    internal static string? ProgramOf(string? command)
    {
        command = command?.Trim();
        if (string.IsNullOrEmpty(command)) return null;
        if (command[0] == '"') return command.IndexOf('"', 1) is int end and > 1 ? command[1..end] : null;
        int exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? command[..(exe + 4)] : null;
    }

    public static Task ListenAsync(Func<Uri, bool> accept, CancellationToken token) =>
        ListenAsync(url => accept(url) ? BridgeAnswer.Accepted : BridgeAnswer.Busy, token);

    // Serves one native host at a time until cancelled. A pipe instance can briefly outlive a
    // request while the host still holds its handle, so creating the next instance is retried
    // instead of ending the bridge. `trouble` reports a persistent failure once per outage;
    // `listening` runs each time a new instance waits for a host (tests wait for it).
    public static async Task ListenAsync(Func<Uri, BridgeAnswer> accept, CancellationToken token,
        Action<Exception>? trouble = null, string? pipeName = null, Action? listening = null)
    {
        int failures = 0;
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(pipeName ?? PipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (++failures == 8) trouble?.Invoke(e);
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, 100 << Math.Min(failures, 4))), token);
                continue;
            }
            using (pipe)
            {
                listening?.Invoke();
                try { await pipe.WaitForConnectionAsync(token); }
                catch (IOException e)
                {
                    if (++failures == 8) trouble?.Invoke(e);
                    await Task.Delay(TimeSpan.FromMilliseconds(250), token);
                    continue;
                }
                failures = 0;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var request = await ReadAsync(pipe, timeout.Token);
                    var answer = BridgeAnswer.Busy;
                    if (Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && Links.IsWeb(url))
                    {
                        try { answer = accept(url); }
                        catch (Exception) { answer = BridgeAnswer.Busy; }
                    }
                    await pipe.WriteAsync(new[] { (byte)answer }, timeout.Token);
                    // Let the client read the acknowledgement before Windows tears down the pipe.
                    await pipe.ReadExactlyAsync(new byte[1], timeout.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or InvalidDataException) { }
            }
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// The native host: answers one message from the extension. When a browser started this process,
    /// "extension-installed" and each valid link are also noted for that browser (see
    /// <see cref="Status(ExtensionBrowser)"/>).
    /// </summary>
    public static Task RunHostAsync(Stream input, Stream output, string? pipeName = null) =>
        RunHostAsync(input, output, pipeName, HostCallOf(Environment.GetCommandLineArgs()));

    /// <summary>
    /// What a host started by a browser notes: Chrome, Brave, Edge and Chromium start it with the
    /// extension's origin, then --parent-window, as its arguments. Null for any other process.
    /// </summary>
    internal static HostCall? HostCallOf(string[] arguments, Func<string, string?>? env = null) => arguments is [_, Origin, ..]
        ? new(() => OperatingSystem.IsWindows() ? BrowserCaller.Identify(arguments, new WindowsProcessLookup())
                : OperatingSystem.IsLinux() ? BrowserCaller.Identify(arguments, new LinuxProcessLookup()) : null,
            Desktop.Launcher(env), ExtensionSignals.Beside(Manifest))
        : null;

    internal static async Task RunHostAsync(Stream input, Stream output, string? pipeName, HostCall? call)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        object reply;
        var noted = Task.CompletedTask;
        try
        {
            var request = await ReadAsync(input, timeout.Token);
            if (request.Command == "extension-installed")
            {
                noted = Note(call);
                reply = new { ok = true };
            }
            else if (request.Command == "enqueue" && Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && Links.IsWeb(url))
            {
                // Also when the window is closed: the extension did reach this copy.
                noted = Note(call);
                using var pipe = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(1500, timeout.Token);
                // The browser started this helper, so it may pass its foreground right to the
                // window that is about to show the review. Must happen before the request is sent.
                if (OperatingSystem.IsWindows()) AllowServerToActivate(pipe.SafePipeHandle);
                await WriteAsync(pipe, request, timeout.Token);
                var answer = new byte[1];
                await pipe.ReadExactlyAsync(answer, timeout.Token);
                await pipe.WriteAsync(answer, timeout.Token);
                reply = Reply((BridgeAnswer)answer[0]);
            }
            else reply = new { ok = false, message = Tr.T("Invalid download link.") };
        }
        catch (Exception) { reply = new { ok = false, message = Tr.T("Open Downbender and try again.") }; }
        await WriteAsync(output, reply, CancellationToken.None);
        // The browser has its answer; give the note a moment to land before this process ends.
        try { await noted.WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (TimeoutException) { }
    }

    // Off the answer's path: finding the browser or a slow, locked file never delays the reply, and
    // a failure only loses the note. A browser it cannot tell is noted as unidentified.
    private static Task Note(HostCall? call) => call == null ? Task.CompletedTask : Task.Run(() =>
    {
        ExtensionBrowser? browser = null;
        try { browser = call.Browser(); }
        catch (Exception) { }
        try { call.Signals.Heard(browser, call.Program, DateTimeOffset.UtcNow); }
        catch (Exception) { }
    });

    // `confirmed: false` keeps older extensions from saying "Added"; `review: true` tells newer
    // ones that the link waits for the user's choice in the window. The macOS host sends
    // neither field, so the extension keeps its current behaviour there.
    internal static object Reply(BridgeAnswer answer) => answer switch
    {
        BridgeAnswer.Accepted => new { ok = true, confirmed = false, review = true },
        BridgeAnswer.Closing => new { ok = false, message = Tr.T("Downbender is closing. Open it again and retry.") },
        _ => new { ok = false, message = Tr.T("Downbender is busy. Review the links waiting there and try again.") }
    };

    [SupportedOSPlatform("windows")]
    private static void AllowServerToActivate(SafePipeHandle pipe)
    {
        try
        {
            if (GetNamedPipeServerProcessId(pipe, out uint process)) AllowSetForegroundWindow(process);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    private sealed record Request(string Command, string? Url);

    private static async Task<Request> ReadAsync(Stream input, CancellationToken token)
    {
        var header = new byte[4];
        await input.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > 1024 * 1024) throw new InvalidDataException();
        var payload = new byte[length];
        await input.ReadExactlyAsync(payload, token);
        return JsonSerializer.Deserialize<Request>(payload, JsonSerializerOptions.Web) ?? throw new JsonException();
    }

    private static async Task WriteAsync(Stream output, object value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await output.WriteAsync(header, token);
        await output.WriteAsync(payload, token);
        await output.FlushAsync(token);
    }
}

/// <summary>
/// Where browsers find Downbender's native host: on Windows the default values of registry keys
/// below HKCU (the defaults below), on Linux links in each browser's folder (LinuxHostFolders). Tests
/// use their own.
/// </summary>
internal interface IHostRegistry
{
    string? Get(string key);
    void Set(string key, string value);
    void Delete(string key);

    /// <summary>The keys a browser's registration is written to, the one it reads first leading.</summary>
    string[] Keys(ExtensionBrowser browser) => BrowserBridge.Info(browser).Keys.Select(BrowserBridge.Key).ToArray();

    /// <summary>The browsers whose registration this one reads when it has none of its own.</summary>
    ExtensionBrowser[] Fallbacks(ExtensionBrowser browser) => BrowserBridge.WindowsFallbacks(browser);
}

/// <summary>The registrations of the system Downbender runs on.</summary>
internal static class HostRegistry
{
    public static IHostRegistry Current()
    {
        if (OperatingSystem.IsWindows()) return new CurrentUserRegistry();
        if (OperatingSystem.IsLinux()) return new LinuxHostFolders(LinuxPaths.ConfigHome());
        throw new PlatformNotSupportedException("Browser registrations exist on Windows and Linux only.");
    }
}

[SupportedOSPlatform("windows")]
internal sealed class CurrentUserRegistry : IHostRegistry
{
    public string? Get(string key)
    {
        using var entry = Registry.CurrentUser.OpenSubKey(key);
        return entry?.GetValue("") as string;
    }

    public void Set(string key, string value)
    {
        using var entry = Registry.CurrentUser.CreateSubKey(key);
        entry.SetValue("", value);
    }

    public void Delete(string key) => Registry.CurrentUser.DeleteSubKey(key, throwOnMissingSubKey: false);
}
