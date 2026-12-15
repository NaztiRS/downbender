using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// The queue at a glance for the tray, as QueueActivitySummary on macOS. Percent is the average
/// progress of queued and running downloads; null without any, or while one has no known size.
/// </summary>
internal sealed record QueueSummary(int Running, int Queued, int Paused, int Completed, int Failed, int Cancelled, int? Percent)
{
    public int Active => Running + Queued;

    public static QueueSummary Of(IReadOnlyCollection<Download> jobs)
    {
        var active = jobs.Where(j => j.State is TransferState.Active or TransferState.Queued).ToList();
        int? percent = active.Count == 0 || active.Any(j => j.Indeterminate)
            ? null : (int)Math.Round(active.Average(j => Math.Clamp(j.Percent, 0, 100)));
        int Count(TransferState state) => jobs.Count(j => j.State == state);
        return new(Count(TransferState.Active), Count(TransferState.Queued), Count(TransferState.Paused),
            Count(TransferState.Complete), Count(TransferState.Failed), Count(TransferState.Cancelled), percent);
    }

    /// <summary>"2 downloading · 1 queued · 1 paused", "1 failed" or "Idle".</summary>
    public string Text
    {
        get
        {
            var parts = new List<string>();
            if (Running > 0) parts.Add(Tr.T("{0} downloading", Running));
            if (Queued > 0) parts.Add(Tr.T("{0} queued", Queued));
            if (Paused > 0) parts.Add(Tr.T("{0} paused", Paused));
            if (parts.Count == 0 && Failed > 0) parts.Add(Tr.T("{0} failed", Failed));
            return parts.Count == 0 ? Tr.T("Idle") : string.Join(" · ", parts);
        }
    }

    /// <summary>The tray tooltip: the macOS menu bar label's information, after the app's name.</summary>
    public string ToolTip
    {
        get
        {
            string text = Text == Tr.T("Idle") ? "Downbender" : "Downbender — " + Text + (Percent is int p ? $" · {p}%" : "");
            // Windows cuts notification-area tooltips at 127 characters.
            return text.Length <= 127 ? text : text[..126] + "…";
        }
    }

    /// <summary>The status line of one download in the tray, worded as the macOS menu bar.</summary>
    public static string Status(Download job) => job.State switch
    {
        TransferState.Queued => Tr.T("Queued"),
        TransferState.Active when job.Processing => Tr.T("Finalizing…"),
        TransferState.Active when job.Indeterminate => Tr.T("Downloading…"),
        TransferState.Active => Tr.T("{0}% downloaded", (int)Math.Round(job.Percent)),
        TransferState.Paused => Tr.T("Paused at {0}%", (int)Math.Round(job.Percent)),
        TransferState.Complete => Tr.T("Done"),
        TransferState.Failed => Tr.T("Failed"),
        _ => Tr.T("Cancelled")
    };
}

internal enum TrayState { Idle, Active, Finished, Failed }

internal enum TrayCommand { None, OpenApp, Downloads, PauseAll, ResumeAll, ClearFinished, Quit, Reveal, NoticeAction, DismissNotices, Restart }

/// <summary>One line of the tray menu; Children make a submenu.</summary>
internal sealed record TrayEntry(string Header, TrayCommand Command = TrayCommand.None, bool Enabled = true, Guid Job = default,
    IReadOnlyList<TrayEntry>? Children = null, bool Separator = false)
{
    public static TrayEntry Line { get; } = new("", Separator: true);

    public bool SameShape(TrayEntry other) =>
        Separator == other.Separator && (Children?.Count ?? -1) == (other.Children?.Count ?? -1)
        && (Children == null || Children.Zip(other.Children!).All(pair => pair.First.SameShape(pair.Second)));

    public bool SameContent(TrayEntry other) =>
        Header == other.Header && Command == other.Command && Enabled == other.Enabled && Job == other.Job
        && Separator == other.Separator && (Children?.Count ?? -1) == (other.Children?.Count ?? -1)
        && (Children == null || Children.Zip(other.Children!).All(pair => pair.First.SameContent(pair.Second)));
}

/// <summary>
/// The tray menu, laid out like the macOS menu bar panel: a summary header, the newest completion
/// notice, the downloads (finished ones offer "Show in folder"), then the app and batch actions.
/// </summary>
internal static class TrayMenu
{
    public const int MaximumItems = 10;
    private const int TitleLength = 48;

    /// <param name="updateReady">A downloaded update waits: offer "Restart to update", enabled when <paramref name="canRestart"/>.</param>
    public static List<TrayEntry> Build(IReadOnlyList<Download> jobs, CompletionNotice? notice, bool updateReady = false, bool canRestart = true)
    {
        var summary = QueueSummary.Of(jobs);
        var entries = new List<TrayEntry>
        {
            new("Downbender  ·  " + summary.Text + (summary.Percent is int p ? $"  ·  {p}%" : ""), Enabled: false)
        };
        if (notice != null)
            entries.Add(new($"{notice.Heading}: {Short(notice.Title)}", Children:
                [new(notice.ActionTitle, TrayCommand.NoticeAction), new(Tr.T("Dismiss"), TrayCommand.DismissNotices)]));
        entries.Add(TrayEntry.Line);
        if (jobs.Count == 0)
        {
            entries.Add(new(Tr.T("No downloads"), Enabled: false));
            entries.Add(new(Tr.T("Paste or drop a link in Downbender to begin."), Enabled: false));
        }
        foreach (var job in jobs.Take(MaximumItems))
        {
            string header = $"{Short(job.Title)}  —  {QueueSummary.Status(job)}";
            entries.Add(job.IsComplete
                ? new(header, Job: job.Id, Children: [new(Tr.T("Show in folder"), TrayCommand.Reveal, Job: job.Id)])
                : new(header, TrayCommand.OpenApp));
        }
        if (jobs.Count > MaximumItems) entries.Add(new(Tr.T("{0} more in Downbender…", jobs.Count - MaximumItems), TrayCommand.OpenApp));
        entries.Add(TrayEntry.Line);
        entries.Add(new(Tr.T("Open Downbender"), TrayCommand.OpenApp));
        entries.Add(new(Tr.T("Downloads"), TrayCommand.Downloads));
        // As on macOS: all three while something can still be stopped, else only the clean-up.
        bool clearable = jobs.Any(j => j.Settled && !j.Stopping);
        if (jobs.Any(j => j.CanCancel))
        {
            entries.Add(TrayEntry.Line);
            entries.Add(new(Tr.T("Pause all"), TrayCommand.PauseAll, jobs.Any(j => j.CanPause)));
            entries.Add(new(Tr.T("Resume all"), TrayCommand.ResumeAll, jobs.Any(j => j.IsPaused && !j.Stopping)));
            entries.Add(new(Tr.T("Clear finished"), TrayCommand.ClearFinished, clearable));
        }
        else if (clearable)
        {
            entries.Add(TrayEntry.Line);
            entries.Add(new(Tr.T("Clear finished"), TrayCommand.ClearFinished));
        }
        entries.Add(TrayEntry.Line);
        // Closing the window only hides it here, so the tray is where an update gets its restart.
        if (updateReady) entries.Add(new(Tr.T("Restart to update"), TrayCommand.Restart, canRestart));
        entries.Add(new(Tr.T("Quit"), TrayCommand.Quit));
        return entries;
    }

    public static TrayState State(QueueSummary summary, CompletionNotice? notice) =>
        summary.Active > 0 ? TrayState.Active
        : notice == null ? TrayState.Idle
        : notice.Success ? TrayState.Finished : TrayState.Failed;

    internal static string Short(string title)
    {
        title = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return title.Length <= TitleLength ? title : title[..(TitleLength - 1)].TrimEnd() + "…";
    }
}

/// <summary>
/// Downbender's icon in the notification area (the Windows counterpart of the macOS menu bar
/// item): a badge shows the state, the tooltip the summary, a click opens the window and the
/// menu holds the queue. Commands go to <see cref="Invoked"/>.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly TrayIcon icon;
    private readonly NativeMenu menu = new();
    private readonly Dictionary<NativeMenuItem, TrayEntry> items = [];
    private readonly Dictionary<TrayState, WindowIcon?> icons = [];
    private List<TrayEntry> entries = [];
    private TrayState? state;

    public TrayController(Application application, bool visible)
    {
        icon = new TrayIcon { Menu = menu, ToolTipText = "Downbender", IsVisible = visible }; // i18n: keep
        icon.Clicked += (_, _) => Invoked?.Invoke(new("", TrayCommand.OpenApp));
        TrayIcon.SetIcons(application, [icon]);
        SetState(TrayState.Idle);
    }

    public event Action<TrayEntry>? Invoked;

    public bool IsVisible
    {
        get => icon.IsVisible;
        set => icon.IsVisible = value;
    }

    public NativeMenu Menu => menu;
    public IReadOnlyList<TrayEntry> Entries => entries;
    public TrayState? State => state;
    public string? ToolTip => icon.ToolTipText;

    public void Update(IReadOnlyList<Download> jobs, CompletionNotice? notice, bool updateReady = false, bool canRestart = true)
    {
        var summary = QueueSummary.Of(jobs);
        if (icon.ToolTipText != summary.ToolTip) icon.ToolTipText = summary.ToolTip;
        SetState(TrayMenu.State(summary, notice));
        var next = TrayMenu.Build(jobs, notice, updateReady, canRestart);
        if (next.Count == entries.Count && next.Zip(entries).All(pair => pair.First.SameContent(pair.Second))) return;
        // Progress changes every few seconds; updating the items in place keeps an open menu open.
        if (next.Count == entries.Count && next.Zip(entries).All(pair => pair.First.SameShape(pair.Second)))
            Refill(menu, next);
        else
        {
            menu.Items.Clear();
            items.Clear();
            foreach (var entry in next) menu.Items.Add(Create(entry));
        }
        entries = next;
    }

    private NativeMenuItemBase Create(TrayEntry entry)
    {
        if (entry.Separator) return new NativeMenuItemSeparator();
        var item = new NativeMenuItem();
        Apply(item, entry);
        item.Click += (_, _) =>
        {
            if (items.TryGetValue(item, out var current) && current.Command != TrayCommand.None) Invoked?.Invoke(current);
        };
        if (entry.Children != null)
        {
            item.Menu = new NativeMenu();
            foreach (var child in entry.Children) item.Menu.Items.Add(Create(child));
        }
        return item;
    }

    private void Refill(NativeMenu target, IReadOnlyList<TrayEntry> next)
    {
        for (int i = 0; i < next.Count; i++)
        {
            if (target.Items[i] is not NativeMenuItem item) continue;
            Apply(item, next[i]);
            if (next[i].Children is { } children && item.Menu != null) Refill(item.Menu, children);
        }
    }

    private void Apply(NativeMenuItem item, TrayEntry entry)
    {
        items[item] = entry;
        // Menu headers treat "_" as an access key; titles keep theirs.
        string header = entry.Header.Replace("_", "__");
        if (item.Header != header) item.Header = header;
        if (item.IsEnabled != entry.Enabled) item.IsEnabled = entry.Enabled;
    }

    private void SetState(TrayState next)
    {
        if (state == next) return;
        state = next;
        if (!icons.TryGetValue(next, out var image)) icons[next] = image = TrayIcons.Create(next);
        if (image != null) icon.Icon = image;
    }

    public void Dispose()
    {
        icon.IsVisible = false;
        icon.Dispose();
    }
}

/// <summary>The tray images: Downbender's icon with a badge for the state (none when idle).</summary>
internal static class TrayIcons
{
    private const int Size = 64;

    public static WindowIcon? Create(TrayState state)
    {
        try
        {
            using var source = AssetLoader.Open(new Uri("avares://Downbender/App.ico"));
            if (state == TrayState.Idle) return new WindowIcon(source);
            using var picture = new Bitmap(source);
            var target = new RenderTargetBitmap(new PixelSize(Size, Size));
            using (var context = target.CreateDrawingContext())
            {
                context.DrawImage(picture, new Rect(0, 0, Size, Size));
                var color = state switch
                {
                    TrayState.Active => Color.Parse("#80DBF8"),
                    TrayState.Finished => Color.Parse("#77D897"),
                    _ => Color.Parse("#FF827C")
                };
                // Large enough to read at 16 px, outlined so it stays visible on light and dark taskbars.
                context.DrawEllipse(new SolidColorBrush(color), new Pen(new SolidColorBrush(Color.Parse("#0C0C0E")), 5),
                    new Point(Size - 17, Size - 17), 14, 14);
            }
            return new WindowIcon(target);
        }
        catch (Exception) { return null; }
    }
}
