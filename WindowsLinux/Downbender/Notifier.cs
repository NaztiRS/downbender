using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using Downbender.Core;

namespace Downbender;

internal sealed record CompletionNotice(Guid Id, Guid Job, string Title, bool Success, string? FilePath)
{
    public string Heading => Success ? Tr.T("Download complete") : Tr.T("Download failed");
    public string ActionTitle => FilePath == null ? Tr.T("Open Downbender") : Tr.T("Show in folder");
}

/// <summary>What a Windows notification says, and the downbender:// links its click and button open.</summary>
internal sealed record ToastContent(string Heading, string Body, DeepLink Launch, string ActionTitle, DeepLink Action, bool Silent = false);

/// <summary>Windows notifications (toasts). Show returns false when Windows will not show one.</summary>
internal interface INotificationSink
{
    bool Show(ToastContent content);
    void Clear();
}

/// <summary>
/// Completion feedback, as DownloadNotifier on macOS: every finished or failed download adds an
/// in-app notice (the banner and the tray show the newest, at most five are kept). With the
/// window in front it plays a sound; otherwise the taskbar button asks for attention and a
/// Windows notification is shown, or the sound when notifications are off or unavailable.
/// Completions that arrive close together share one notification. Pauses and cancellations
/// never notify. Use it from the UI thread.
/// </summary>
internal sealed class Notifier(Preferences preferences)
{
    public const int Limit = 5;
    public static readonly TimeSpan BatchDelay = TimeSpan.FromSeconds(1.5);

    private readonly List<CompletionNotice> notices = [];
    private readonly List<CompletionNotice> pending = [];
    private bool scheduled;

    public Preferences Preferences { get; } = preferences;
    /// <summary>True while Downbender's window has the focus.</summary>
    public Func<bool> IsActive { get; init; } = () => false;
    public Action<bool> PlaySound { get; init; } = Chimes.Play;
    public INotificationSink? System { get; init; }
    public Action? RequestAttention { get; init; }
    public Action? OpenApp { get; init; }
    public Action<string> Reveal { get; init; } = FileShell.Reveal;
    public Func<string, bool> FileExists { get; init; } = File.Exists;
    /// <summary>Runs an action once after a delay (the batched notification); a timer by default.</summary>
    public Action<TimeSpan, Action> Later { get; init; } = (delay, action) => DispatcherTimer.RunOnce(action, delay);

    public event Action? Changed;

    public IReadOnlyList<CompletionNotice> Notices => notices;
    public CompletionNotice? Current => notices.Count > 0 ? notices[0] : null;

    public void DownloadFinished(Download job)
    {
        if (job.State is not (TransferState.Complete or TransferState.Failed)) return;
        var notice = new CompletionNotice(Guid.NewGuid(), job.Id, job.Title, job.IsComplete, job.IsComplete ? job.FilePath : null);
        notices.Insert(0, notice);
        if (notices.Count > Limit) notices.RemoveRange(Limit, notices.Count - Limit);
        Changed?.Invoke();
        if (IsActive())
        {
            Sound(notice.Success);
            return;
        }
        RequestAttention?.Invoke();
        if (!Preferences.Notifications || System == null)
        {
            Sound(notice.Success);
            return;
        }
        pending.Add(notice);
        if (scheduled) return;
        scheduled = true;
        Later(BatchDelay, Flush);
    }

    // Shows the notification for the completions gathered since the first one.
    internal void Flush()
    {
        scheduled = false;
        // The user may have dismissed the banner meanwhile.
        var batch = notices.Where(pending.Contains).ToList();
        pending.Clear();
        if (batch.Count == 0 || System == null) return;
        bool shown;
        // Windows plays the notification's own sound, unless sounds are off.
        try { shown = System.Show(Compose(batch) with { Silent = !Preferences.Sounds }); }
        catch (Exception) { shown = false; }
        if (!shown) Sound(batch.All(n => n.Success));
    }

    private void Sound(bool success)
    {
        if (!Preferences.Sounds) return;
        try { PlaySound(success); }
        catch (Exception) { }
    }

    /// <summary>The banner's X: closes the whole stack, and Downbender's notifications in Windows.</summary>
    public void DismissAll()
    {
        notices.Clear();
        pending.Clear();
        try { System?.Clear(); }
        catch (Exception) { }
        Changed?.Invoke();
    }

    public void Dismiss(CompletionNotice notice)
    {
        if (notices.Remove(notice)) Changed?.Invoke();
    }

    /// <summary>Drops the notices of a job, after its notification was clicked.</summary>
    public void Forget(Guid job)
    {
        if (notices.RemoveAll(n => n.Job == job) > 0) Changed?.Invoke();
    }

    /// <summary>"Show in folder" when the file is still there, otherwise "Open Downbender".</summary>
    public void PerformPrimaryAction(CompletionNotice notice)
    {
        Dismiss(notice);
        if (notice.FilePath is { } path && FileExists(path)) Reveal(path);
        else OpenApp?.Invoke();
    }

    /// <summary>One notification for one or more completions, newest first.</summary>
    public static ToastContent Compose(IReadOnlyList<CompletionNotice> batch)
    {
        if (batch.Count == 1)
        {
            var notice = batch[0];
            var action = notice.FilePath != null ? DeepLink.Reveal(notice.Job) : DeepLink.ShowWindow;
            return new(notice.Heading, notice.Title, action, notice.ActionTitle, action);
        }
        int complete = batch.Count(n => n.Success), failed = batch.Count - complete;
        string heading = (complete, failed) switch
        {
            (_, 0) => Tr.T("{0} downloads complete", complete),
            (0, _) => Tr.T("{0} downloads failed", failed),
            _ => complete == 1 ? Tr.T("{0} download complete · {1} failed", complete, failed)
                : Tr.T("{0} downloads complete · {1} failed", complete, failed)
        };
        const int shown = 3;
        var lines = batch.Take(shown).Select(n => n.Success ? n.Title : Tr.T("{0} (failed)", n.Title)).ToList();
        if (batch.Count > shown) lines.Add(Tr.T("and {0} more", batch.Count - shown));
        return new(heading, string.Join("\n", lines), DeepLink.ShowWindow, Tr.T("Open Downbender"), DeepLink.ShowWindow);
    }
}

/// <summary>
/// Completion sounds from the Windows sound scheme, so they follow the user's choices and volume; on
/// Linux from the freedesktop sound theme.
/// </summary>
internal static class Chimes
{
    private const uint Async = 0x1, NoDefault = 0x2, Alias = 0x10000, SystemSound = 0x200000;

    public static void Play(bool success)
    {
        if (OperatingSystem.IsLinux()) LinuxSounds.Play(success);
        if (!OperatingSystem.IsWindows()) return;
        try { PlaySound(success ? "Notification.Default" : "SystemExclamation", IntPtr.Zero, Alias | Async | NoDefault | SystemSound); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
    private static extern bool PlaySound(string sound, IntPtr module, uint flags);
}

/// <summary>
/// Shows files and folders in the system's file manager: File Explorer on Windows, the desktop's
/// file manager on Linux. Elsewhere (development and tests) it throws instead of opening another
/// system's file manager; callers report the error.
/// </summary>
internal static class FileShell
{
    /// <summary>Opens the file's folder with the file selected.</summary>
    public static void Reveal(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            LinuxFileManager.Reveal(path);
            return;
        }
        RequireWindows();
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        Process.Start(new ProcessStartInfo(explorer) { ArgumentList = { "/select,", path } })?.Dispose();
    }

    public static void Open(string folder)
    {
        if (OperatingSystem.IsLinux())
        {
            LinuxFileManager.Open(folder);
            return;
        }
        RequireWindows();
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("File Explorer is only available on Windows.");
    }
}
