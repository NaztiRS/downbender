using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// The card shown after a download finishes, as CompletionBannerHost on macOS: "Download complete"
/// or "Download failed", the title, "Show in folder" (or "Open Downbender") and an X that dismisses
/// the whole stack. macOS floats it over the top of the window; here it floats at the bottom of the
/// queue, in a panel laid over the list (not an adorner, whose position tooltips and screen readers
/// would misplace), so it never covers the link box, and the list gets room to scroll its last row
/// clear of it.
/// </summary>
internal sealed class CompletionBanner : Border
{
    private readonly Notifier notifier;
    private readonly ListBox? list;
    private const double Room = 80;
    private readonly PathIcon symbol = new() { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock heading = new() { FontWeight = FontWeight.SemiBold, FontSize = 14 };
    private readonly TextBlock title = new()
    {
        FontSize = 12, Foreground = new SolidColorBrush(Color.Parse("#898989")), TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1
    };
    private readonly Button action = new() { Padding = new Thickness(12, 5), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button dismiss = new()
    {
        Width = 30, Height = 30, Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        VerticalAlignment = VerticalAlignment.Center,
        Content = new PathIcon { Width = 10, Height = 10, Data = Geometry.Parse("M 0 1.4 L 1.4 0 5 3.6 8.6 0 10 1.4 6.4 5 10 8.6 8.6 10 5 6.4 1.4 10 0 8.6 3.6 5 Z") }
    };

    private const string Check = "M 9 0 A 9 9 0 1 0 9 18 A 9 9 0 1 0 9 0 Z M 7.6 12.6 L 4 9 5.4 7.6 7.6 9.8 12.6 4.8 14 6.2 Z";
    private const string Warning = "M 9 0.5 L 18 17 L 0 17 Z M 8 6 L 8 11.5 L 10 11.5 L 10 6 Z M 8 13 L 8 15 L 10 15 L 10 13 Z";

    public CompletionBanner(Notifier notifier, ListBox? list = null)
    {
        this.notifier = notifier;
        this.list = list;
        Margin = new Thickness(12);
        MaxWidth = 560;
        MinWidth = 340;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        Padding = new Thickness(14, 10);
        CornerRadius = new CornerRadius(12);
        Background = new SolidColorBrush(Color.Parse("#171717"));
        BorderBrush = new SolidColorBrush(Color.Parse("#292929"));
        BorderThickness = new Thickness(1);
        BoxShadow = BoxShadows.Parse("0 5 12 0 #47000000");
        AutomationProperties.SetName(dismiss, Tr.T("Dismiss notification"));
        AutomationProperties.SetLiveSetting(heading, AutomationLiveSetting.Polite);
        ToolTip.SetTip(dismiss, Tr.T("Dismiss"));
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { heading, title } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10 };
        row.Children.Add(symbol);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        Grid.SetColumn(action, 2);
        row.Children.Add(action);
        Grid.SetColumn(dismiss, 3);
        row.Children.Add(dismiss);
        Child = row;
        action.Click += (_, _) =>
        {
            if (notifier.Current is { } notice) notifier.PerformPrimaryAction(notice);
        };
        dismiss.Click += (_, _) => notifier.DismissAll();
        notifier.Changed += Refresh;
        Refresh();
    }

    /// <summary>Shows the banner in <paramref name="host"/>, a panel over <paramref name="list"/>, the queue.</summary>
    public static CompletionBanner Attach(Panel host, ListBox list, Notifier notifier)
    {
        var banner = new CompletionBanner(notifier, list);
        host.Children.Add(banner);
        return banner;
    }

    /// <summary>Where the keyboard goes when the banner hides while it had the focus (the link box).</summary>
    public Action? ReturnFocus { get; set; }

    public void Detach() => notifier.Changed -= Refresh;

    private void Refresh()
    {
        if (notifier.Current is not { } notice)
        {
            // Dismissed from the keyboard: the focused button disappears with the banner.
            bool focused = IsKeyboardFocusWithin;
            IsVisible = false;
            if (list != null) list.Padding = new Thickness(0);
            if (focused) ReturnFocus?.Invoke();
            return;
        }
        heading.Text = notice.Heading;
        title.Text = notice.Title;
        ToolTip.SetTip(title, notice.Title);
        action.Content = notice.ActionTitle;
        symbol.Data = Geometry.Parse(notice.Success ? Check : Warning);
        symbol.Foreground = new SolidColorBrush(Color.Parse(notice.Success ? "#67D391" : "#F7A35C"));
        AutomationProperties.SetName(this, $"{notice.Heading}: {notice.Title}");
        IsVisible = true;
        if (list != null) list.Padding = new Thickness(0, 0, 0, Room);
    }
}
