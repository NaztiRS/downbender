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
            Title = Tr.T("Choose a download folder"), AllowMultiple = false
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
            Title = "Downbender", CanResize = false, ShowInTaskbar = false, Width = 500, // i18n: keep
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

    private static TextBlock Caption(string value, IBrush? brush = null) => new()
    {
        Text = value, FontSize = 12, FontWeight = FontWeight.Bold, LetterSpacing = 1.2, Classes = { "caption" },
        Foreground = brush ?? Brushes.Gray, TextWrapping = TextWrapping.Wrap
    };

    private static TextBlock Note(string value = "") => new()
    {
        Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, Classes = { "caption" }
    };

    private static IBrush Accent => Application.Current?.TryGetResource("Cyan", null, out var brush) == true && brush is IBrush cyan
        ? cyan : Brushes.SkyBlue;

    /// <summary>One output in the chooser; the ComboBox shows <see cref="ToString"/>.</summary>
    private sealed record Choice(Format Format, string Label, string Name)
    {
        public override string ToString() => Label;
    }

    /// <summary>
    /// The macOS format panel (one video, "CHOOSE OUTPUT"), playlist panel ("DOWNLOAD PLAYLIST") or
    /// direct-file confirmation. <paramref name="preferences"/> preselects the default quality;
    /// <paramref name="current"/> preselects a download's present output ("Choose quality…").
    /// </summary>
    public static Task<List<Download>?> Review(Window owner, Probe probe, string folder, FileInfoPreview? file = null,
        Preferences? preferences = null, Format? current = null)
    {
        var dialog = Dialog(probe.Title, out var body);
        var title = body.Children[0];
        if (file == null)
            body.Children.Insert(0, Caption(probe.Playlist ? Tr.T("DOWNLOAD PLAYLIST") : Tr.T("CHOOSE OUTPUT"), Accent));
        var selected = new List<(Entry Entry, CheckBox Box)>();
        TextBlock? summary = null;
        if (probe.Playlist)
        {
            summary = Note();
            body.Children.Insert(body.Children.IndexOf(title) + 1, summary);
            var entries = new StackPanel();
            for (int i = 0; i < probe.Entries.Count; i++)
            {
                var entry = probe.Entries[i];
                var line = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10 };
                line.Children.Add(Label(entry.Title));
                if (Duration(entry.Duration) is string length)
                {
                    var time = Note(length);
                    Grid.SetColumn(time, 1);
                    line.Children.Add(time);
                }
                var box = new CheckBox { IsChecked = true, Content = line, MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(box, Tr.T("Video {0} of {1}, {2}", i + 1, probe.Entries.Count, entry.Title));
                selected.Add((entry, box));
                entries.Children.Add(box);
            }
            var select = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 8 };
            var videos = Caption(Tr.T("VIDEOS"));
            videos.VerticalAlignment = VerticalAlignment.Center;
            select.Children.Add(videos);
            var all = Button(Tr.T("Select all"), () => selected.ForEach(x => x.Box.IsChecked = true));
            var none = Button(Tr.T("Select none"), () => selected.ForEach(x => x.Box.IsChecked = false));
            Grid.SetColumn(all, 1);
            Grid.SetColumn(none, 2);
            select.Children.Add(all);
            select.Children.Add(none);
            body.Children.Add(select);
            // About five rows, so the whole panel fits the dialog's 650 px without scrolling the title away.
            body.Children.Add(new ScrollViewer { Content = entries, MaxHeight = 160 });
            void Selection()
            {
                int count = selected.Count(x => x.Box.IsChecked == true);
                all.IsEnabled = count < selected.Count;
                none.IsEnabled = count > 0;
            }
            foreach (var item in selected) item.Box.IsCheckedChanged += (_, _) => Selection();
            Selection();
        }
        else
        {
            string details = probe.Entries[0].Url.Host;
            if (file != null) details += "  ·  " + (file.Size is long size ? FileInfoPreview.Bytes(size) : Tr.T("Unknown size"));
            body.Children.Add(Label(details));
        }

        var choices = probe.Formats.Select(f => probe.Playlist
            ? new Choice(f, FormatLabels.Choice(f), FormatLabels.ChoiceName(f))
            : new Choice(f, FormatLabels.Option(f, probe.ApproximateSize(f)), FormatLabels.OptionName(f, probe.ApproximateSize(f)))).ToList();
        var format = new ComboBox { ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(format, probe.Playlist ? Tr.T("Output for all items") : Tr.T("Download output"));
        // macOS: the current output, else the default quality's closest match, else the best video up to 1080p (MP4).
        var preselect = current ?? (preferences ?? new Preferences()).PreselectedFormat(probe);
        format.SelectedItem = choices.FirstOrDefault(c => preselect != null && c.Format == preselect with { Subtitles = false })
            ?? choices.FirstOrDefault();
        var detail = Note();
        var output = Note();
        var subtitles = new CheckBox { Content = Tr.T("Add subtitles"), IsChecked = current?.Subtitles == true };
        var subtitleDetail = Note();
        subtitleDetail.Margin = new Thickness(28, -12, 0, 0);
        Format Selected() => ((Choice)format.SelectedItem!).Format;
        // The box can stay checked while audio is selected; downloading reads it only for video.
        bool SubtitlesAvailable() => !FormatLabels.IsAudio(Selected()) && (probe.Playlist || probe.Subtitles);
        void Describe()
        {
            var chosen = Selected();
            bool audio = FormatLabels.IsAudio(chosen);
            if (probe.Playlist)
            {
                detail.Text = FormatLabels.PlaylistDetail(chosen);
                var picked = selected.Where(x => x.Box.IsChecked == true).Select(x => x.Entry.Duration).ToList();
                long? bytes = PlaylistEstimate.TotalBytes(chosen, picked, probe.Entries.Select(e => e.Duration).ToList());
                output.Text = Tr.T("{0} output", FormatLabels.Container(chosen)) + "  ·  " + (picked.Count == 0 ? Tr.T("select at least one video")
                    : bytes is long total ? Tr.T("estimated total ~{0}", FileInfoPreview.Bytes(total)) : Tr.T("size estimate unavailable"));
                subtitleDetail.Text = audio ? Tr.T("Not available for audio-only downloads") : Tr.T("Embedded when a video has creator subtitles");
            }
            else
            {
                detail.Text = Tr.T("Up to 1080p is saved as MP4. Higher resolutions are saved as MKV.");
                detail.IsVisible = !audio;
                subtitleDetail.Text = !probe.Subtitles ? Tr.T("No subtitles available")
                    : audio ? Tr.T("Not available for audio-only downloads")
                    : probe.SubtitleLanguages is { Count: > 0 } languages
                        ? string.Join(", ", languages.Take(6)) + (languages.Count > 6 ? ", …" : "")
                        : Tr.T("Creator subtitles are available");
            }
            subtitles.IsEnabled = SubtitlesAvailable();
            AutomationProperties.SetHelpText(subtitles, subtitleDetail.Text);
        }
        format.SelectionChanged += (_, _) => Describe();
        if (file == null)
        {
            body.Children.Add(format);
            body.Children.Add(detail);
            if (probe.Playlist) body.Children.Add(output);
            body.Children.Add(subtitles);
            body.Children.Add(subtitleDetail);
        }
        var destination = Label(folder);
        AutomationProperties.SetName(destination, Tr.T("Save to {0}", folder));
        var choose = new Button { Content = Tr.T("Change folder…") };
        choose.Click += async (_, _) =>
        {
            try
            {
                if (await ChooseFolder(dialog) is string path)
                {
                    destination.Text = folder = path;
                    AutomationProperties.SetName(destination, Tr.T("Save to {0}", folder));
                }
            }
            catch (Exception error) { await Ask(dialog, Tr.T("Cannot select folder"), error.Message, Tr.T("Close")); }
        };
        body.Children.Add(destination);
        body.Children.Add(choose);

        var actions = Row();
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var cancel = Button(Tr.T("Cancel"), () => dialog.Close());
        actions.Children.Add(cancel);
        var download = Button(Tr.T("Download"), () =>
        {
            var output = Selected();
            if (output.Kind == Output.Video && subtitles.IsChecked == true && SubtitlesAvailable()) output = output with { Subtitles = true };
            var items = probe.Playlist ? selected.Where(x => x.Box.IsChecked == true).Select(x => x.Entry) : probe.Entries;
            dialog.Close(items.Select(x => new Download
            {
                Url = x.Url, Title = x.Title, Folder = folder, Format = output
            }).ToList());
        }, true);
        void CountSelected()
        {
            int count = selected.Count(x => x.Box.IsChecked == true), total = selected.Count;
            summary!.Text = count == total
                ? (total == 1 ? Tr.T("{0} video selected", total) : Tr.T("{0} videos selected", total))
                : (total == 1 ? Tr.T("{0} of {1} video selected", count, total) : Tr.T("{0} of {1} videos selected", count, total));
            download.Content = FormatLabels.IsAudio(Selected())
                ? (count == 1 ? Tr.T("Extract {0} audio file", count) : Tr.T("Extract {0} audio files", count))
                : (count == 1 ? Tr.T("Download {0} video", count) : Tr.T("Download {0} videos", count));
            download.IsEnabled = count > 0;
            Describe();
        }
        if (probe.Playlist)
        {
            foreach (var item in selected) item.Box.IsCheckedChanged += (_, _) => CountSelected();
            format.SelectionChanged += (_, _) => CountSelected();
            CountSelected();
        }
        else Describe();
        actions.Children.Add(download);
        body.Children.Add(actions);
        return Show<List<Download>?>(dialog, owner, download, cancel);
    }

    // "4:05" or "1:02:03"; null for a missing or malformed duration.
    private static string? Duration(double? seconds)
    {
        if (seconds is not double value || !double.IsFinite(value) || value <= 0) return null;
        var time = TimeSpan.FromSeconds(Math.Round(value));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes}:{time.Seconds:00}";
    }

    /// <summary>Returned by <see cref="Diagnostics"/> for "Retry with diagnostics".</summary>
    public const string RetryWithDiagnostics = "retry-with-diagnostics";

    /// <summary>
    /// The macOS error sheet: the hint for a known failure (lightbulb), the privacy notice, the
    /// selectable diagnostics report, "Copy diagnostics" (handled here), and the actions the caller
    /// performs. Returns <see cref="RetryWithDiagnostics"/>, the hint's or the recovery's ActionId
    /// (see ErrorHints), or null for Close.
    /// </summary>
    public static Task<string?> Diagnostics(Window owner, string title, string report, ErrorHint? hint, ErrorHint? recovery,
        bool canRetryWithDiagnostics)
    {
        var dialog = Dialog(title, out var body);
        dialog.Width = 540;
        if (hint != null)
        {
            var suggestion = Notice("M9 21H15V20H9ZM12 2A7 7 0 0 0 9 15.3V18H15V15.3A7 7 0 0 0 12 2Z", hint.Detail, Brushes.Gold);
            AutomationProperties.SetName(suggestion, Tr.T("Suggestion: {0}", hint.Detail));
            body.Children.Add(suggestion);
        }
        var privacy = Notice("M12 1L3 5V11C3 16.5 6.8 21.7 12 23C17.2 21.7 21 16.5 21 11V5Z", DiagnosticReport.PrivacyNotice, null);
        AutomationProperties.SetName(privacy, Tr.T("Privacy: {0}", DiagnosticReport.PrivacyNotice));
        body.Children.Add(privacy);
        // A read-only text box: selectable with the mouse and the keyboard, and read by screen readers.
        var text = new TextBox
        {
            Text = report, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, MaxHeight = 260,
            FontSize = 12, FontFamily = Application.Current?.TryGetResource("Mono", null, out var mono) == true && mono is FontFamily font
                ? font : FontFamily.Default
        };
        ScrollViewer.SetVerticalScrollBarVisibility(text, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        AutomationProperties.SetName(text, Tr.T("Diagnostics report"));
        body.Children.Add(text);

        var fixes = Row();
        // The hint's own action, unless it is the engine switch offered below anyway.
        if (hint is { ActionLabel: { } label, ActionId: { } id } && id != recovery?.ActionId)
        {
            var fix = Button(label, () => dialog.Close(id));
            if (id == ErrorHints.OpenSettingsCookies)
                AutomationProperties.SetHelpText(fix, Tr.T("Choose a browser under Browser cookies, then try the download again"));
            fixes.Children.Add(fix);
        }
        if (recovery is { ActionLabel: { } recoveryLabel, ActionId: { } recoveryId })
        {
            var engine = Button(recoveryLabel, () => dialog.Close(recoveryId));
            AutomationProperties.SetHelpText(engine, Tr.T("Retries this item with a different yt-dlp engine"));
            fixes.Children.Add(engine);
        }
        if (fixes.Children.Count > 0) body.Children.Add(fixes);

        var actions = new DockPanel();
        var close = Button(Tr.T("Close"), () => dialog.Close());
        DockPanel.SetDock(close, Dock.Right);
        actions.Children.Add(close);
        var left = Row();
        var copy = new Button { Content = Tr.T("Copy diagnostics") };
        AutomationProperties.SetName(copy, Tr.T("Copy diagnostics"));
        AutomationProperties.SetHelpText(copy, Tr.T("Copies a privacy-safe diagnostics report to the clipboard"));
        copy.Click += async (_, _) =>
        {
            try
            {
                if (dialog.Clipboard is { } clipboard) await clipboard.SetTextAsync(report);
                copy.Content = Tr.T("Diagnostics copied");
            }
            catch (Exception error) { copy.Content = Tr.T("Couldn't copy"); ToolTip.SetTip(copy, error.Message); }
        };
        left.Children.Add(copy);
        if (canRetryWithDiagnostics)
        {
            var retry = Button(Tr.T("Retry with diagnostics"), () => dialog.Close(RetryWithDiagnostics));
            AutomationProperties.SetHelpText(retry, Tr.T("Retries this item with detailed logging. Nothing is sent automatically."));
            left.Children.Add(retry);
        }
        actions.Children.Add(left);
        body.Children.Add(actions);
        // Enter and Esc both close, as the macOS sheet's Close is its only keyboard action.
        return Show<string?>(dialog, owner, close, close);
    }

    private static Control Notice(string icon, string text, IBrush? color)
    {
        var line = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
        line.Children.Add(new PathIcon
        {
            Data = Geometry.Parse(icon), Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0), Foreground = color ?? Brushes.Gray
        });
        var label = Label(text);
        label.MaxLines = 6;
        Grid.SetColumn(label, 1);
        line.Children.Add(label);
        return line;
    }
}
