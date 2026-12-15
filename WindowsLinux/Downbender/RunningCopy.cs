using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Downbender;

// Opening Downbender again from the Start menu or the desktop while it runs brings the open
// window forward instead of a second window that only says Downbender is already open. The
// open window listens on a pipe for the current user; the new process passes its foreground
// right to it, asks it to come forward and exits. A downbender:// link opened while Downbender
// runs (another app, a notification) travels the same way: [2][length][UTF-8 link].
internal static class RunningCopy
{
    private const byte Show = 1, Open = 2, Refused = 0;
    private const int LinkLimit = 64 * 1024;

    /// <summary>
    /// Handles a downbender:// link forwarded by a new process, on the listener's thread; true when
    /// it was taken. Set once by App. Without it a forwarded link only brings the window forward.
    /// </summary>
    public static Func<DeepLink, bool>? Received { get; set; }

    /// <summary>Where the app keeps its queue, its lock and the yt-dlp updates.</summary>
    public static string DataFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Downbender");

    public static string LockPath => Path.Combine(DataFolder, "queue.lock");

    // Pipe names are shared by every user of the machine, so the name depends on this user's
    // data folder, like the lock it stands for.
    internal static readonly string PipeName =
        "Downbender-show-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(LockPath)))[..16];

    // Another running copy holds the lock. Windows reports a sharing or lock violation; other
    // systems report a failed advisory lock as a plain IOException.
    public static bool IsLocked(IOException error) =>
        !OperatingSystem.IsWindows() || (error.HResult & 0xFFFF) is 32 or 33;

    /// <summary>
    /// True when another Downbender holds the queue and came to the front when asked. Without a
    /// running copy this returns at once: only a held lock is worth waiting for an answer.
    /// </summary>
    public static bool ShowRunning(DeepLink? link = null)
    {
        try
        {
            using (File.Open(LockPath, FileMode.Open, FileAccess.Write, FileShare.None)) return false;
        }
        catch (IOException error) when (IsLocked(error) && error is not FileNotFoundException and not DirectoryNotFoundException) { }
        catch (Exception) { return false; }
        // Off the caller's thread: nothing here may wait for a UI thread.
        return Task.Run(() => link is { Kind: not DeepLinkKind.Show } ? TryOpenAsync(link) : TryShowAsync()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Hands a downbender:// link to the window listening on the pipe. A copy from before links
    /// were forwarded hangs up on the request; it is then only asked to come forward.
    /// </summary>
    public static async Task<bool> TryOpenAsync(DeepLink link, string? pipeName = null, int milliseconds = 2000)
    {
        byte[] text = Encoding.UTF8.GetBytes(link.ToString());
        if (text.Length > LinkLimit) return false;
        var request = new byte[5 + text.Length];
        request[0] = Open;
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(1), text.Length);
        text.CopyTo(request, 5);
        return await SendAsync(request, pipeName, milliseconds).ConfigureAwait(false) switch
        {
            Show => true,
            HungUp => await TryShowAsync(pipeName, milliseconds).ConfigureAwait(false),
            _ => false
        };
    }

    /// <summary>Asks the window listening on the pipe to come forward. False if none answers in time.</summary>
    public static async Task<bool> TryShowAsync(string? pipeName = null, int milliseconds = 2000) =>
        await SendAsync([Show], pipeName, milliseconds).ConfigureAwait(false) == Show;

    private const int NoAnswer = -2, HungUp = -1;

    // The answer byte; NoAnswer when no window answered in time, HungUp when one hung up without answering.
    private static async Task<int> SendAsync(byte[] request, string? pipeName, int milliseconds)
    {
        bool connected = false;
        using var timeout = new CancellationTokenSource(milliseconds);
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(milliseconds, timeout.Token).ConfigureAwait(false);
            connected = true;
            // Windows lets only the foreground process activate a window. This process was just
            // opened by the user, so it may pass that right on before asking.
            if (OperatingSystem.IsWindows()) AllowServerToActivate(pipe.SafePipeHandle);
            await pipe.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            var answer = new byte[1];
            await pipe.ReadExactlyAsync(answer, timeout.Token).ConfigureAwait(false);
            return answer[0];
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException
                                          or UnauthorizedAccessException)
        {
            return connected && error is IOException ? HungUp : NoAnswer;
        }
    }

    /// <summary>
    /// Serves show requests until cancelled, calling <paramref name="show"/> for each, and hands
    /// forwarded links to <paramref name="open"/> (by default <see cref="Received"/>). If the pipe
    /// name is taken (another copy, such as a portable one, is open too) it keeps trying quietly.
    /// </summary>
    public static async Task ListenAsync(Action show, CancellationToken token, string? pipeName = null,
        Func<DeepLink, bool>? open = null)
    {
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
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                continue;
            }
            using (pipe)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    var request = new byte[1];
                    await pipe.ReadExactlyAsync(request, timeout.Token);
                    byte answer;
                    if (request[0] == Open)
                    {
                        // Validated again here: any process of this user can write to the pipe.
                        var link = DeepLink.Parse(await ReadLinkAsync(pipe, timeout.Token));
                        answer = link != null && Handle(link, show, open ?? Received) ? Show : Refused;
                    }
                    else if (request[0] == Show)
                    {
                        // Without an answer the new process shows its "already open" message.
                        try { show(); }
                        catch (Exception) { continue; }
                        answer = Show;
                    }
                    else continue;
                    await pipe.WriteAsync(new[] { answer }, timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException or DecoderFallbackException) { }
            }
        }
        token.ThrowIfCancellationRequested();
    }

    private static bool Handle(DeepLink link, Action show, Func<DeepLink, bool>? open)
    {
        try
        {
            if (link.Kind == DeepLinkKind.Show || open == null)
            {
                show();
                return true;
            }
            return open(link);
        }
        catch (Exception) { return false; }
    }

    private static async Task<string> ReadLinkAsync(Stream pipe, CancellationToken token)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > LinkLimit) throw new InvalidDataException();
        var text = new byte[length];
        await pipe.ReadExactlyAsync(text, token);
        return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(text);
    }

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
}
