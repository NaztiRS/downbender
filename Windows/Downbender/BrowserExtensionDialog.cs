using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.LogicalTree;
using Avalonia.Layout;
using Avalonia.Media;

namespace Downbender;

/// <summary>What the browser extension dialog does to Windows; tests use their own.</summary>
internal interface IExtensionHost
{
    /// <summary>Downbender's ChromeExtension folder, the one the browser loads unpacked.</summary>
    string ExtensionFolder { get; }
    bool HasExtension { get; }
    /// <summary>Installed or already connected browsers, in <see cref="BrowserBridge.Supported"/> order.</summary>
    IReadOnlyList<ExtensionBrowser> Browsers();
    bool IsConnected(ExtensionBrowser browser);
    /// <summary>The browser whose connection <paramref name="browser"/> falls back to, see <see cref="BrowserBridge.ConnectedThrough(ExtensionBrowser)"/>.</summary>
    ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser);
    void Connect(ExtensionBrowser browser);
    void Disconnect(ExtensionBrowser browser);
    void OpenExtensionsPage(ExtensionBrowser browser);
    void ShowFolder();
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsExtensionHost : IExtensionHost
{
    public string ExtensionFolder { get; } = Path.Combine(AppContext.BaseDirectory, "ChromeExtension");
    public bool HasExtension => File.Exists(Path.Combine(ExtensionFolder, "manifest.json"));

    public IReadOnlyList<ExtensionBrowser> Browsers() =>
        BrowserBridge.Supported.Where(b => BrowserBridge.Locate(b.Id) != null || BrowserBridge.IsConnected(b.Id)).Select(b => b.Id).ToList();

    public bool IsConnected(ExtensionBrowser browser) => BrowserBridge.IsConnected(browser);
    public ExtensionBrowser? ConnectedThrough(ExtensionBrowser browser) => BrowserBridge.ConnectedThrough(browser);
    public void Connect(ExtensionBrowser browser) => BrowserBridge.Connect(browser);
    public void Disconnect(ExtensionBrowser browser) => BrowserBridge.Disconnect(browser);

    public void OpenExtensionsPage(ExtensionBrowser browser)
    {
        var info = BrowserBridge.Info(browser);
        string program = BrowserBridge.Locate(browser) ?? throw new FileNotFoundException($"{info.Name} is not installed.");
        Process.Start(new ProcessStartInfo(program) { ArgumentList = { info.ExtensionsPage } })?.Dispose();
    }

    public void ShowFolder() => Explorer.Open(ExtensionFolder);
}

/// <summary>
/// "Browser extension", the counterpart of section 03 of the macOS settings: pick Google Chrome,
/// Brave, Microsoft Edge or Chromium, then Install extension (registers Downbender for that
/// browser, opens its extensions page and shows the folder to load unpacked) or Disconnect.
/// While it checks it says "Checking extension"; a failure says "Extension unavailable" with
/// "Try again".
/// </summary>
internal sealed class BrowserExtensionDialog : Window
{
    private enum Phase { Checking, Unavailable, NoBrowsers, Ready }

    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#ABABB2"));
    private readonly IExtensionHost? host;
    private readonly Action? startListening, stopListening;
    private readonly StackPanel status = new() { Spacing = 12 };
    private readonly HashSet<ExtensionBrowser> installing = [];
    private readonly Dictionary<ExtensionBrowser, bool> connected = [];
    private readonly Dictionary<ExtensionBrowser, ExtensionBrowser?> through = [];
    private readonly Button close = new() { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
    private List<ExtensionBrowser> browsers = [];
    private ExtensionBrowser? selected;
    private Phase phase = Phase.Checking;
    private string error = "";
    private Func<Task>? retry;
    private bool busy;

    /// <summary>
    /// Opens the dialog over <paramref name="owner"/>. <paramref name="startListening"/> runs after a
    /// browser is connected (the window starts receiving links) and <paramref name="stopListening"/>
    /// after the last one is disconnected.
    /// </summary>
    public static Task ShowAsync(Window owner, Action? startListening = null, Action? stopListening = null, IExtensionHost? host = null)
    {
        host ??= OperatingSystem.IsWindows() ? new WindowsExtensionHost() : null;
        var dialog = new BrowserExtensionDialog(host, startListening, stopListening);
        return dialog.ShowDialog(owner);
    }

    private BrowserExtensionDialog(IExtensionHost? host, Action? startListening, Action? stopListening)
    {
        this.host = host;
        this.startListening = startListening;
        this.stopListening = stopListening;
        Title = "Downbender";
        CanResize = false;
        ShowInTaskbar = false;
        Width = 500;
        MaxHeight = 650;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(this, "Browser extension");
        close.Click += (_, _) => Close();
        var body = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 15,
            Children =
            {
                new TextBlock { Text = "Browser extension", FontSize = 21, FontWeight = FontWeight.SemiBold },
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "Downbender browser extension" },
                        Caption("Send videos from Google Chrome, Brave, Microsoft Edge, or Chromium")
                    }
                },
                new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#303135")) },
                status,
                close
            }
        };
        Content = new ScrollViewer { Content = body };
        Opened += async (_, _) =>
        {
            await CheckAsync(quiet: false);
            // The keyboard and Narrator start on the browser picker (or what the dialog offers instead).
            if (FocusManager?.GetFocusedElement() is not Control focused || !this.IsLogicalAncestorOf(focused))
                (Focusables().FirstOrDefault() ?? close).Focus(NavigationMethod.Tab);
        };
        // As on macOS, coming back (say, from the browser) refreshes what is installed and connected.
        Activated += async (_, _) =>
        {
            if (phase == Phase.Ready && !busy) await CheckAsync(quiet: true);
        };
        Render();
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap
    };

    private static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static Button ActionButton(string text, Func<Task> action, string? style = null)
    {
        var button = new Button { Content = text };
        if (style != null) button.Classes.Add(style);
        button.Click += async (_, _) => await action();
        return button;
    }

    private async Task CheckAsync(bool quiet)
    {
        if (host == null)
        {
            Fail("The browser extension needs Windows.", () => CheckAsync(false));
            return;
        }
        if (!quiet)
        {
            phase = Phase.Checking;
            Render();
        }
        try
        {
            var (hasExtension, found, states, shared) = await Task.Run(() =>
            {
                var list = host.Browsers().ToList();
                return (host.HasExtension, list, list.ToDictionary(b => b, host.IsConnected), list.ToDictionary(b => b, host.ConnectedThrough));
            });
            if (!hasExtension)
            {
                Fail($"Downbender's ChromeExtension folder is missing: {host.ExtensionFolder}. Reinstall Downbender to restore it.",
                    () => CheckAsync(false));
                return;
            }
            // Coming back with nothing changed keeps the dialog (and the keyboard focus) as it is.
            if (quiet && phase == Phase.Ready && hasExtension && found.SequenceEqual(browsers)
                && found.All(b => connected.GetValueOrDefault(b) == states[b] && through.GetValueOrDefault(b) == shared[b]))
                return;
            browsers = found;
            connected.Clear();
            foreach (var (browser, on) in states) connected[browser] = on;
            through.Clear();
            foreach (var (browser, via) in shared) through[browser] = via;
            // A connected browser first: the one the user most likely came to manage.
            if (selected is not { } current || !browsers.Contains(current))
                selected = browsers.Count == 0 ? null : browsers.FirstOrDefault(b => connected[b], browsers[0]);
            phase = browsers.Count == 0 ? Phase.NoBrowsers : Phase.Ready;
        }
        catch (Exception failure)
        {
            Fail(failure.Message, () => CheckAsync(false));
            return;
        }
        Render();
    }

    private void Fail(string message, Func<Task> again)
    {
        phase = Phase.Unavailable;
        error = message;
        retry = again;
        Render();
    }

    private async Task InstallAsync(ExtensionBrowser browser)
    {
        if (host == null || busy) return;
        busy = true;
        try
        {
            host.Connect(browser);
            installing.Add(browser);
            ReadConnections();
            startListening?.Invoke();
            await CopyFolderPathAsync();
            host.ShowFolder();
            host.OpenExtensionsPage(browser);
        }
        catch (Exception failure)
        {
            Fail(failure.Message, () => InstallAsync(browser));
            return;
        }
        finally { busy = false; }
        // Also after "Try again", which retries from the error.
        phase = Phase.Ready;
        Render();
    }

    private Task DisconnectAsync(ExtensionBrowser browser)
    {
        if (host == null) return Task.CompletedTask;
        try
        {
            host.Disconnect(browser);
            installing.Remove(browser);
            ReadConnections();
            if (!connected.Values.Any(on => on)) stopListening?.Invoke();
        }
        catch (Exception failure)
        {
            Fail(failure.Message, () => DisconnectAsync(browser));
            return Task.CompletedTask;
        }
        phase = Phase.Ready;
        Render();
        return Task.CompletedTask;
    }

    // Connecting or disconnecting one browser can change what the others reach through it.
    private void ReadConnections()
    {
        if (host == null) return;
        foreach (var browser in browsers)
        {
            connected[browser] = host.IsConnected(browser);
            through[browser] = host.ConnectedThrough(browser);
        }
    }

    private async Task ShowFolderAsync()
    {
        if (host == null) return;
        await CopyFolderPathAsync();
        try { host.ShowFolder(); }
        catch (Exception failure) { Fail(failure.Message, () => CheckAsync(false)); }
    }

    private Task OpenPageAsync(ExtensionBrowser browser)
    {
        try { host?.OpenExtensionsPage(browser); }
        catch (Exception failure) { Fail(failure.Message, () => CheckAsync(false)); }
        return Task.CompletedTask;
    }

    // The installed app lives in %LOCALAPPDATA%, which Windows hides, so the browser's folder
    // picker may not show it; the path is ready to paste into the picker instead.
    private async Task CopyFolderPathAsync()
    {
        try
        {
            if (host != null && Clipboard is { } clipboard) await clipboard.SetTextAsync(host.ExtensionFolder);
        }
        catch (Exception) { }
    }

    private const string PickerKey = "\u0001picker";

    // The browser picker and the action buttons, in order.
    private IEnumerable<Control> Focusables() => status.GetLogicalDescendants().OfType<Control>()
        .Where(c => c is ComboBox or Button && c.IsEnabled);

    private void Render()
    {
        // Every control is rebuilt: the keyboard stays on the counterpart of the one it was on.
        string? focus = FocusManager?.GetFocusedElement() is Control focused && status.IsLogicalAncestorOf(focused)
            ? focused is ComboBox ? PickerKey : (focused as Button)?.Content as string
            : null;
        Build();
        if (focus == null) return;
        var controls = Focusables().ToList();
        var target = controls.FirstOrDefault(c => focus == PickerKey ? c is ComboBox : c is Button { Content: string text } && text == focus)
            ?? controls.OfType<Button>().FirstOrDefault() ?? controls.FirstOrDefault() ?? close;
        target.Focus(NavigationMethod.Tab);
    }

    private void Build()
    {
        status.Children.Clear();
        switch (phase)
        {
            case Phase.Checking:
                status.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "Checking extension", VerticalAlignment = VerticalAlignment.Center },
                        new ProgressBar { IsIndeterminate = true, Width = 120, VerticalAlignment = VerticalAlignment.Center }
                    }
                });
                break;
            case Phase.Unavailable:
                status.Children.Add(new TextBlock
                {
                    Text = "Extension unavailable", FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#F7C568"))
                });
                status.Children.Add(new SelectableTextBlock { Text = error, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap });
                if (retry is { } again) status.Children.Add(ActionButton("Try again", again, "primary"));
                break;
            case Phase.NoBrowsers:
                status.Children.Add(Caption("Install Google Chrome, Brave, Microsoft Edge, or Chromium first"));
                break;
            case Phase.Ready when selected is { } browser:
                RenderBrowser(browser);
                break;
        }
    }

    private void RenderBrowser(ExtensionBrowser browser)
    {
        var info = BrowserBridge.Info(browser);
        var picker = new ComboBox
        {
            ItemsSource = browsers.Select(b => BrowserBridge.Info(b).Name).ToList(),
            SelectedIndex = browsers.IndexOf(browser), HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = !busy
        };
        AutomationProperties.SetName(picker, "Browser");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || browsers[picker.SelectedIndex] == selected) return;
            selected = browsers[picker.SelectedIndex];
            Render();
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        row.Children.Add(new TextBlock { Text = "Browser", VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(picker, 1);
        row.Children.Add(picker);
        status.Children.Add(row);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (!connected.GetValueOrDefault(browser) && through.GetValueOrDefault(browser) is { } via)
        {
            // Its own key is gone, but it still reads another browser's: say so instead of "not connected".
            string shared = via == ExtensionBrowser.Chromium ? "Brave and Chromium" : BrowserBridge.Info(via).Name;
            status.Children.Add(new TextBlock
            {
                Text = "Connected", FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#77D897"))
            });
            status.Children.Add(Paragraph($"{info.Name} uses the connection of {shared}, so Downbender Companion in {info.Name} "
                + $"sends links to Downbender while it is open. Disconnecting {shared} disconnects {info.Name} too."));
            buttons.Children.Add(ActionButton("Show folder", ShowFolderAsync));
            buttons.Children.Add(ActionButton("Open extensions page", () => OpenPageAsync(browser)));
        }
        else if (connected.GetValueOrDefault(browser))
        {
            if (installing.Contains(browser))
                status.Children.Add(Paragraph($"In {info.Name}, turn on Developer mode, choose Load unpacked and select the "
                    + "ChromeExtension folder. Its path is copied: if the folder is hidden, paste it into the Folder box."));
            else
            {
                status.Children.Add(new TextBlock
                {
                    Text = "Connected", FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#77D897"))
                });
                status.Children.Add(Paragraph($"Downbender Companion in {info.Name} sends links to Downbender while it is open. "
                    + "To uninstall, remove it in the browser and disconnect it here."));
            }
            buttons.Children.Add(ActionButton("Show folder", ShowFolderAsync));
            buttons.Children.Add(ActionButton("Open extensions page", () => OpenPageAsync(browser)));
            buttons.Children.Add(ActionButton("Disconnect", () => DisconnectAsync(browser), "danger"));
        }
        else
        {
            status.Children.Add(Paragraph($"Downbender registers itself for {info.Name}, opens its extensions page and shows the "
                + "ChromeExtension folder to load. Keep Downbender running to receive links."));
            buttons.Children.Add(ActionButton("Install extension", () => InstallAsync(browser), "primary"));
        }
        status.Children.Add(buttons);
        if (browser is ExtensionBrowser.Brave or ExtensionBrowser.Chromium)
            status.Children.Add(Caption("Brave and Chromium share one connection on Windows."));
    }
}
