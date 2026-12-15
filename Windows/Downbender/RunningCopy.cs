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
// right to it, asks it to come forward and exits.
internal static class RunningCopy
{
    private const byte Show = 1;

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
    public static bool ShowRunning()
    {
        try
        {
            using (File.Open(LockPath, FileMode.Open, FileAccess.Write, FileShare.None)) return false;
        }
        catch (IOException error) when (IsLocked(error) && error is not FileNotFoundException and not DirectoryNotFoundException) { }
        catch (Exception) { return false; }
        // Off the caller's thread: nothing here may wait for a UI thread.
        return Task.Run(() => TryShowAsync()).GetAwaiter().GetResult();
    }

    /// <summary>Asks the window listening on the pipe to come forward. False if none answers in time.</summary>
    public static async Task<bool> TryShowAsync(string? pipeName = null, int milliseconds = 2000)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName ?? PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(milliseconds, timeout.Token).ConfigureAwait(false);
            // Windows lets only the foreground process activate a window. This process was just
            // opened by the user, so it may pass that right on before asking.
            if (OperatingSystem.IsWindows()) AllowServerToActivate(pipe.SafePipeHandle);
            await pipe.WriteAsync(new[] { Show }, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            var answer = new byte[1];
            await pipe.ReadExactlyAsync(answer, timeout.Token).ConfigureAwait(false);
            return answer[0] == Show;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException
                                          or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Serves show requests until cancelled, calling <paramref name="show"/> for each. If the pipe
    /// name is taken (another copy, such as a portable one, is open too) it keeps trying quietly.
    /// </summary>
    public static async Task ListenAsync(Action show, CancellationToken token, string? pipeName = null)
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
                    if (request[0] != Show) continue;
                    // Without an answer the new process shows its "already open" message.
                    try { show(); }
                    catch (Exception) { continue; }
                    await pipe.WriteAsync(new[] { Show }, timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
        }
        token.ThrowIfCancellationRequested();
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
