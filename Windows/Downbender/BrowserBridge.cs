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

// Chrome and Edge start a short-lived native host for each sendNativeMessage.
// Only the running desktop window may accept a URL, using the usual review flow.
public static class BrowserBridge
{
    public const string Origin = "chrome-extension://bfcndjoodnplbimoicmombomihhbjedm/";
    private const string Name = "com.naztirs.downbender";
    private static readonly string[] Browsers = [@"Google\Chrome", @"Microsoft\Edge"];
    private static readonly string Manifest = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Downbender", Name + ".json");
    internal static readonly string PipeName = "Downbender-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Manifest)))[..16];

    private static string Key(string browser) => $@"Software\{browser}\NativeMessagingHosts\{Name}";

    [SupportedOSPlatform("windows")]
    public static bool Enabled() => Registration() == BridgeRegistration.Current;

    // Moved means the helper was connected from another copy of Downbender, for example an
    // older folder or a different extracted ZIP. The pipe name only depends on the manifest
    // location, so the running copy can take over by registering itself again.
    [SupportedOSPlatform("windows")]
    public static BridgeRegistration Registration() => Registration(Manifest, Environment.ProcessPath);

    internal static BridgeRegistration Registration(string manifest, string? executable)
    {
        if (!File.Exists(manifest)) return BridgeRegistration.Off;
        return RegisteredPath(manifest) is string path && executable != null
            && string.Equals(Path.GetFullPath(path), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase)
            ? BridgeRegistration.Current : BridgeRegistration.Moved;
    }

    [SupportedOSPlatform("windows")]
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

    [SupportedOSPlatform("windows")]
    public static void Register(bool enable)
    {
        if (enable)
        {
            var json = JsonSerializer.Serialize(new
            {
                name = Name, description = "Send links to Downbender", type = "stdio",
                path = Environment.ProcessPath, allowed_origins = new[] { Origin }
            });
            Directory.CreateDirectory(Path.GetDirectoryName(Manifest)!);
            File.WriteAllText(Manifest, json);
        }
        foreach (var browser in Browsers)
        {
            string key = Key(browser);
            if (enable)
            {
                using var entry = Registry.CurrentUser.CreateSubKey(key);
                entry.SetValue("", Manifest);
            }
            else
            {
                using var entry = Registry.CurrentUser.OpenSubKey(key);
                if (entry?.GetValue("") as string == Manifest) Registry.CurrentUser.DeleteSubKey(key, false);
            }
        }
        if (!enable) File.Delete(Manifest);
    }

    public static Task ListenAsync(Func<Uri, bool> accept, CancellationToken token) =>
        ListenAsync(url => accept(url) ? BridgeAnswer.Accepted : BridgeAnswer.Busy, token);

    // Serves one native host at a time until cancelled. A pipe instance can briefly outlive a
    // request while the host still holds its handle, so creating the next instance is retried
    // instead of ending the bridge. `trouble` reports a persistent failure once per outage.
    public static async Task ListenAsync(Func<Uri, BridgeAnswer> accept, CancellationToken token,
        Action<Exception>? trouble = null, string? pipeName = null)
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

    public static async Task RunHostAsync(Stream input, Stream output, string? pipeName = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        object reply;
        try
        {
            var request = await ReadAsync(input, timeout.Token);
            if (request.Command == "extension-installed") reply = new { ok = true };
            else if (request.Command == "enqueue" && Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && Links.IsWeb(url))
            {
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
            else reply = new { ok = false, message = "Invalid download link." };
        }
        catch (Exception) { reply = new { ok = false, message = "Open Downbender and try again." }; }
        await WriteAsync(output, reply, CancellationToken.None);
    }

    // `confirmed: false` keeps older extensions from saying "Added"; `review: true` tells newer
    // ones that the link waits for the user's choice in the window. The macOS host sends
    // neither field, so the extension keeps its current behaviour there.
    internal static object Reply(BridgeAnswer answer) => answer switch
    {
        BridgeAnswer.Accepted => new { ok = true, confirmed = false, review = true },
        BridgeAnswer.Closing => new { ok = false, message = "Downbender is closing. Open it again and retry." },
        _ => new { ok = false, message = "Downbender is busy. Review the links waiting there and try again." }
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
