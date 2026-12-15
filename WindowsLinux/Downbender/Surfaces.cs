using System.ComponentModel;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// What the tray and the clipboard offer need from the main window beyond
/// <see cref="MainWindow.AcceptLink"/>; MainWindow implements it.
/// </summary>
internal interface IQueueSurface
{
    /// <summary>Same as the window's "Pause all" button.</summary>
    void PauseAll();
    /// <summary>Same as the window's "Resume all" button.</summary>
    void ResumeAll();
    /// <summary>Same as the window's "Clear finished" button.</summary>
    void ClearFinished();
    /// <summary>True when no link is being checked or reviewed, no dialog is open and the window is not closing.</summary>
    bool CanOffer { get; }
    /// <summary>A dialog through the window's own Modal, so browser links wait for it.</summary>
    Task<string?> Ask(string title, string text, params string[] actions);
    /// <summary>A downloaded Downbender update waits for a restart.</summary>
    bool UpdateReady { get; }
    /// <summary>Same as "Restart" in the update bar: asks first while downloads run.</summary>
    Task RestartToUpdateAsync();
}

/// <summary>
/// Everything around the main window that macOS puts in the menu bar, the Dock and the app
/// delegate: the tray icon, completion notices (banner, sound, Windows notifications), the
/// clipboard offer, downbender:// links and closing to the tray. App creates one for the real
/// window with <c>system: true</c>; tests create it without touching Windows.
/// </summary>
internal sealed class Surfaces : IDisposable
{
    private const uint SystemCommand = 0x0112;
    private const int CloseCommand = 0xF060;

    private readonly MainWindow window;
    private readonly Session session;
    private readonly Preferences preferences;
    private readonly bool system;
    private readonly Func<bool> trayHost;
    private readonly ClipboardWatcher clipboard = new();
    private readonly DispatcherTimer timer;
    private CompletionBanner? banner;
    private DeepLink? pendingLink;
    private bool offering;
    private bool disposed;

    public Surfaces(MainWindow window, Session session, Preferences preferences, bool system, DeepLink? startupLink = null,
        INotificationSink? notifications = null, Func<bool>? trayHost = null)
    {
        // Windows always shows the notification area; GNOME shows a tray only with AppIndicator.
        this.trayHost = trayHost ?? (OperatingSystem.IsLinux() ? LinuxTray.HostAvailable : () => true);
        // Learned in the background, so the first close already knows whether there is a tray.
        if (system && OperatingSystem.IsLinux()) LinuxTray.Watch();
        this.window = window;
        this.session = session;
        this.preferences = preferences;
        this.system = system;
        pendingLink = startupLink;
        Notifier = new Notifier(preferences)
        {
            // macOS NSApp.isActive: Settings or a dialog in front counts as Downbender in front.
            IsActive = () => window.IsVisible && Focused(window),
            System = notifications ?? (!system ? null
                : OperatingSystem.IsWindows() ? WindowsToasts.Create()
                : OperatingSystem.IsLinux() ? FreedesktopNotifications.Create(link => Dispatcher.UIThread.Post(() => Handle(link)))
                : null),
            PlaySound = system ? Chimes.Play : _ => { },
            RequestAttention = () => Frontmost.RequestAttention(window),
            OpenApp = ShowWindow,
            Reveal = path => Run(() => FileShell.Reveal(path))
        };
        // The queue reports each finished run once, so every completion gives one banner and one
        // sound or notification; failed analyses and cancellations never notify, as on macOS.
        window.DownloadFinished += Notifier.DownloadFinished;
        Tray = new TrayController(Avalonia.Application.Current!, system && preferences.ShowTrayIcon);
        Tray.Invoked += entry => Execute(entry.Command, entry.Job);
        Notifier.Changed += Poll;
        preferences.PropertyChanged += PreferenceChanged;
        window.Activated += WindowActivated;
        window.Opened += WindowOpened;
        window.Closed += (_, _) => Dispose();
        if (window.IsVisible) WindowOpened(null, EventArgs.Empty);
        if (system && OperatingSystem.IsWindows()) HookClose();
        if (system && OperatingSystem.IsLinux()) window.CloseIntercept = e => UserClose(e.CloseReason, e.IsProgrammatic);
        if (system) RunningCopy.Received = link => Dispatcher.UIThread.Invoke(() => !disposed && Handle(link));
        Poll();
        // The tray follows progress; the queue is small, so a cheap comparison twice a second.
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => Poll());
        timer.Start();
    }

    public Notifier Notifier { get; }
    public TrayController Tray { get; }
    public CompletionBanner? Banner => banner;

    private IQueueSurface Queue => window;

    private static bool Focused(Window window) => window.IsActive || window.OwnedWindows.Any(Focused);

    private bool CanOffer => window.IsVisible && Queue.CanOffer;

    /// <summary>Brings the tray menu up to date with the queue (the timer does it twice a second).</summary>
    public void Poll()
    {
        if (!disposed) Tray.Update(session.Jobs, Notifier.Current, Queue.UpdateReady, Queue.CanOffer);
    }

    private void WindowOpened(object? sender, EventArgs e)
    {
        banner ??= CompletionBanner.Attach(window.Banners, window.QueueList, Notifier);
        banner.ReturnFocus = window.FocusLinkBox;
        if (pendingLink is { } link)
        {
            pendingLink = null;
            // After the window's own Opened work, which may still be showing the first-run terms.
            Dispatcher.UIThread.Post(() => Handle(link), DispatcherPriority.Background);
        }
    }

    /// <summary>Brings the window (or its open dialog) to the front, out of the tray if needed.</summary>
    public void ShowWindow()
    {
        if (!disposed) Frontmost.Raise(Frontmost.TopDialog(window), window);
    }

    /// <summary>Opens a downbender:// link: adds a link for review, shows a finished download or the window.</summary>
    public bool Handle(DeepLink link)
    {
        switch (link.Kind)
        {
            case DeepLinkKind.Add:
                var answer = window.AcceptLink(link.Url!, LinkSource.DeepLink);
                // Too many links waiting: the window still comes forward, and the new copy quits quietly.
                if (answer == BridgeAnswer.Busy) ShowWindow();
                return answer != BridgeAnswer.Closing;
            case DeepLinkKind.Reveal:
                Notifier.Forget(link.Job!.Value);
                if (session.Jobs.FirstOrDefault(j => j.Id == link.Job && j.IsComplete) is { FilePath: { } path } && File.Exists(path))
                {
                    Run(() => FileShell.Reveal(path));
                    return true;
                }
                ShowWindow();
                return true;
            default:
                ShowWindow();
                return true;
        }
    }

    public void Execute(TrayCommand command, Guid job)
    {
        switch (command)
        {
            case TrayCommand.OpenApp: ShowWindow(); break;
            case TrayCommand.Downloads: Run(() => FileShell.Open(session.Folder)); break;
            case TrayCommand.PauseAll: Queue.PauseAll(); break;
            case TrayCommand.ResumeAll: Queue.ResumeAll(); break;
            case TrayCommand.ClearFinished: Queue.ClearFinished(); break;
            case TrayCommand.Reveal: Reveal(job); break;
            case TrayCommand.NoticeAction:
                if (Notifier.Current is { } notice) Notifier.PerformPrimaryAction(notice);
                break;
            case TrayCommand.DismissNotices: Notifier.DismissAll(); break;
            case TrayCommand.Quit: Quit(); break;
            case TrayCommand.Restart: Restart(); break;
        }
        Poll();
    }

    private async void Restart()
    {
        try { await Queue.RestartToUpdateAsync(); }
        catch (Exception) { ShowWindow(); }
    }

    // As the macOS menu bar: the file if it is still there, otherwise the window says it is gone
    // and offers to remove it from the list.
    private void Reveal(Guid id)
    {
        if (session.Jobs.FirstOrDefault(j => j.Id == id) is not { } job) return;
        if (job.FilePath is { } path && File.Exists(path))
        {
            Run(() => FileShell.Reveal(path));
            return;
        }
        ShowWindow();
        if (CanOffer) window.Reveal(job);
    }

    // Closes like the window's close button, so downloads pause and the queue is saved. When the
    // window stays open to finish a conversion, it is shown, since it explains the wait.
    private void Quit()
    {
        bool closed = false;
        void Closed(object? sender, EventArgs e) => closed = true;
        window.Closed += Closed;
        window.Close();
        window.Closed -= Closed;
        if (!closed) ShowWindow();
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception) { ShowWindow(); }
    }

    private void PreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Preferences.ShowTrayIcon) || !system) return;
        Tray.IsVisible = preferences.ShowTrayIcon;
        // Without the icon, a window hidden in the tray could only come back by opening Downbender again.
        if (!preferences.ShowTrayIcon && !window.IsVisible) ShowWindow();
    }

    private async void WindowActivated(object? sender, EventArgs e)
    {
        try { await OfferClipboardAsync(); }
        catch (Exception) { }
    }

    /// <summary>
    /// When the window comes to the front with a new video link on the clipboard, offers it once, as
    /// the macOS clipboard prompt: "Video link detected" (or "File link detected") with Ignore and
    /// Download. Download reviews it like a link sent from the browser.
    /// </summary>
    internal async Task OfferClipboardAsync()
    {
        if (offering || disposed || !preferences.WatchClipboard || !CanOffer || window.Clipboard is not { } board) return;
        offering = true;
        try
        {
            if (clipboard.Check(await board.TryGetTextAsync()) is not { } url || !CanOffer) return;
            if (await Queue.Ask(ClipboardWatcher.Title(url), url.OriginalString, Tr.T("Ignore"), Tr.T("Download")) != Tr.T("Download")) return;
            // Once the prompt has finished closing: the window reviews links only without dialogs open.
            await Dispatcher.UIThread.InvokeAsync(() => window.AcceptLink(url, LinkSource.Clipboard), DispatcherPriority.Background);
        }
        finally { offering = false; }
    }

    // Closing to the tray. Only the user's close (the X, Alt+F4, the taskbar's "Close window")
    // arrives as SC_CLOSE, so Close() from code, signing out and shutting down still close and
    // save as before.
    [SupportedOSPlatform("windows")]
    private void HookClose() => Win32Properties.AddWndProcHookCallback(window, closeHook = CloseHook);

    private Win32Properties.CustomWndProcHookCallback? closeHook;

    private IntPtr CloseHook(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != SystemCommand || ((int)wParam.ToInt64() & 0xFFF0) != CloseCommand) return IntPtr.Zero;
        switch (OnClose(window, HidesOnClose))
        {
            case CloseAction.Hide:
                handled = true;
                Dispatcher.UIThread.Post(() => HideInTray(window));
                break;
            case CloseAction.ShowDialog:
                handled = true;
                Dispatcher.UIThread.Post(ShowWindow);
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>True when closing the window should hide it in the tray instead.</summary>
    internal bool HidesOnClose =>
        !disposed && preferences.CloseToTray && preferences.ShowTrayIcon && Tray.IsVisible && window.IsVisible && trayHost();

    /// <summary>
    /// Closing to the tray on Linux, asked by the window before it stops anything. Only the user's
    /// close (the title bar's X, Alt+F4) counts: a close from code or the session ending still quits.
    /// True when the close was taken (hidden, or the waiting dialog brought forward).
    /// </summary>
    internal bool UserClose(WindowCloseReason reason, bool programmatic)
    {
        if (programmatic || reason != WindowCloseReason.WindowClosing) return false;
        switch (OnClose(window, HidesOnClose))
        {
            case CloseAction.Hide:
                Dispatcher.UIThread.Post(() => HideInTray(window));
                return true;
            case CloseAction.ShowDialog:
                Dispatcher.UIThread.Post(ShowWindow);
                return true;
            default:
                return false;
        }
    }

    internal enum CloseAction { Close, Hide, ShowDialog }

    /// <summary>
    /// What the user's close does. Into the tray, Settings (which applies every change at once)
    /// closes with the window, so downloads keep going; a dialog waiting for an answer comes to the
    /// front instead, since hiding would leave it without its window. Without the tray it closes.
    /// </summary>
    internal static CloseAction OnClose(Window window, bool toTray)
    {
        if (!toTray) return CloseAction.Close;
        var top = Frontmost.TopDialog(window);
        return top == window || top is SettingsWindow ? CloseAction.Hide : CloseAction.ShowDialog;
    }

    internal static void HideInTray(Window window)
    {
        foreach (var settings in window.OwnedWindows.OfType<SettingsWindow>().ToList()) settings.Close();
        window.Hide();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        preferences.PropertyChanged -= PreferenceChanged;
        window.Activated -= WindowActivated;
        window.DownloadFinished -= Notifier.DownloadFinished;
        Notifier.Changed -= Poll;
        banner?.Detach();
        if (system && RunningCopy.Received != null) RunningCopy.Received = null;
        if (closeHook != null && OperatingSystem.IsWindows()) Win32Properties.RemoveWndProcHookCallback(window, closeHook);
        if (system && OperatingSystem.IsLinux()) window.CloseIntercept = null;
        Tray.Dispose();
    }
}
