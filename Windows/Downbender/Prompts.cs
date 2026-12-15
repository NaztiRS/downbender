using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Downbender.Core;

namespace Downbender;

internal static class Prompts
{
    public static async Task<string?> ChooseFolder(Window owner)
    {
        var result = await owner.StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = "Choose a download folder", AllowMultiple = false
        });
        return result.FirstOrDefault()?.TryGetLocalPath();
    }

    private static TextBlock Label(string value) => new()
    {
        Text = value, TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static StackPanel Row() => new() { Orientation = Orientation.Horizontal, Spacing = 8 };

    private static Window Dialog(string title, out StackPanel body)
    {
        body = new StackPanel { Margin = new Thickness(24), Spacing = 15 };
        body.Children.Add(new TextBlock
        {
            Text = title, FontSize = 21, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2, TextWrapping = TextWrapping.Wrap
        });
        var dialog = new Window
        {
            Title = "Downbender", CanResize = false, ShowInTaskbar = false, Width = 500,
            MaxHeight = 650, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = body }
        };
        AutomationProperties.SetName(dialog, title);
        return dialog;
    }

    private static Button Button(string text, Action action, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary) button.Classes.Add("primary");
        button.Click += (_, _) => action();
        return button;
    }

    // Enter presses the default button and Esc the cancel button, as in standard Windows dialogs.
    private static Task<T> Show<T>(Window dialog, Window owner, Button primary, Button cancel)
    {
        primary.IsDefault = true;
        cancel.IsCancel = true;
        if (owner.Screens.ScreenFromWindow(owner) is { } screen)
        {
            // Leave room for the title bar so the buttons stay on short or scaled screens.
            double height = screen.WorkingArea.Height / screen.Scaling - 48;
            dialog.MaxHeight = Math.Max(200, Math.Min(dialog.MaxHeight, height));
        }
        dialog.Opened += (_, _) =>
        {
            primary.Focus();
            if (FromBrowser(owner)) Frontmost.Raise(dialog, Root(owner));
        };
        return dialog.ShowDialog<T>(owner);
    }

    private static Window Root(Window window) => window.Owner is Window parent ? Root(parent) : window;

    private static bool FromBrowser(Window owner) => Root(owner) is MainWindow { RaiseDialogs: true };

    // The last action is the default; the first one cancels.
    public static Task<string?> Ask(Window owner, string title, string text, params string[] actions) =>
        Ask(owner, title, text, actions.Length - 1, actions);

    public static Task<string?> Ask(Window owner, string title, string text, int primary, params string[] actions)
    {
        var dialog = Dialog(title, out var body);
        body.Children.Add(Label(text));
        var buttons = Row();
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        for (int i = 0; i < actions.Length; i++)
        {
            string action = actions[i];
            buttons.Children.Add(Button(action, () => dialog.Close(action), i == primary));
        }
        body.Children.Add(buttons);
        return Show<string?>(dialog, owner, (Button)buttons.Children[primary], (Button)buttons.Children[0]);
    }

    public static Task<List<Download>?> Review(Window owner, Probe probe, string folder, FileInfoPreview? file = null)
    {
        var dialog = Dialog(probe.Title, out var body);
        var selected = new List<(Entry Entry, CheckBox Box)>();
        if (probe.Playlist)
        {
            var entries = new StackPanel();
            foreach (var entry in probe.Entries)
            {
                var box = new CheckBox { IsChecked = true, Content = Label(entry.Title), MaxWidth = 420 };
                AutomationProperties.SetName(box, entry.Title);
                selected.Add((entry, box));
                entries.Children.Add(box);
            }
            var select = Row();
            select.Children.Add(Button("Select all", () => selected.ForEach(x => x.Box.IsChecked = true)));
            select.Children.Add(Button("Select none", () => selected.ForEach(x => x.Box.IsChecked = false)));
            body.Children.Add(select);
            body.Children.Add(new ScrollViewer { Content = entries, MaxHeight = 210 });
        }
        else
        {
            string details = probe.Entries[0].Url.Host;
            if (file != null) details += file.Size is long size ? $"  ·  {FileInfoPreview.Bytes(size)}" : "  ·  Unknown size";
            body.Children.Add(Label(details));
        }

        var format = new ComboBox { ItemsSource = probe.Formats, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(format, "Format");
        var subtitles = new CheckBox { Content = "Embed creator subtitles", IsVisible = probe.Subtitles };
        format.SelectionChanged += (_, _) => subtitles.IsEnabled = format.SelectedItem is Format { Kind: Output.Video };
        if (file == null)
        {
            body.Children.Add(format);
            body.Children.Add(subtitles);
        }
        var destination = Label(folder);
        AutomationProperties.SetName(destination, "Save to " + folder);
        var choose = new Button { Content = "Change folder…" };
        choose.Click += async (_, _) =>
        {
            try
            {
                if (await ChooseFolder(dialog) is string path)
                {
                    destination.Text = folder = path;
                    AutomationProperties.SetName(destination, "Save to " + folder);
                }
            }
            catch (Exception error) { await Ask(dialog, "Cannot select folder", error.Message, "Close"); }
        };
        body.Children.Add(destination);
        body.Children.Add(choose);

        var actions = Row();
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var cancel = Button("Cancel", () => dialog.Close());
        actions.Children.Add(cancel);
        var download = Button("Download", () =>
        {
            var output = (Format)format.SelectedItem!;
            if (output.Kind == Output.Video && subtitles.IsChecked == true) output = output with { Subtitles = true };
            var items = probe.Playlist ? selected.Where(x => x.Box.IsChecked == true).Select(x => x.Entry) : probe.Entries;
            dialog.Close(items.Select(x => new Download
            {
                Url = x.Url, Title = x.Title, Folder = folder, Format = output
            }).ToList());
        }, true);
        void CountSelected()
        {
            int count = selected.Count(x => x.Box.IsChecked == true);
            download.Content = $"Download {count} of {selected.Count}";
            download.IsEnabled = count > 0;
        }
        if (probe.Playlist)
        {
            foreach (var item in selected) item.Box.IsCheckedChanged += (_, _) => CountSelected();
            CountSelected();
        }
        actions.Children.Add(download);
        body.Children.Add(actions);
        return Show<List<Download>?>(dialog, owner, download, cancel);
    }
}
