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
using Downbender.Core;

namespace Downbender;

/// <summary>What the browser extension dialog does to Windows or Linux; tests use their own.</summary>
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
    /// <summary>
    /// Not set up, registered but waiting for the extension, or Connected, see
    /// <see cref="BrowserBridge.Status(ExtensionBrowser)"/>. A host that cannot hear the extension
    /// calls every registration connected.
    /// </summary>
    ExtensionStatus Status(ExtensionBrowser browser) =>
        IsConnected(browser) || ConnectedThrough(browser) != null ? ExtensionStatus.Connected : ExtensionStatus.NotSetUp;
    /// <summary>See <see cref="BrowserBridge.HeardUnidentified(ExtensionBrowser)"/>.</summary>
    DateTimeOffset? HeardUnidentified(ExtensionBrowser browser) => null;
    void Connect(ExtensionBrowser browser);
    void Disconnect(ExtensionBrowser browser);
    void OpenExtensionsPage(ExtensionBrowser browser);
    void ShowFolder();
    /// <summary>True when the only Chromium browser is a Snap, which cannot start Downbender (Linux).</summary>
    bool SnapOnly => false;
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
    public ExtensionStatus Status(ExtensionBrowser browser) => BrowserBridge.Status(browser);
    public DateTimeOffset? HeardUnidentified(ExtensionBrowser browser) => BrowserBridge.HeardUnidentified(browser);
    public void Connect(ExtensionBrowser browser) => BrowserBridge.Connect(browser);
    public void Disconnect(ExtensionBrowser browser) => BrowserBridge.Disconnect(browser);

    public void OpenExtensionsPage(ExtensionBrowser browser)
    {
        var info = BrowserBridge.Info(browser);
        string program = BrowserBridge.Locate(browser) ?? throw new FileNotFoundException(Tr.T("{0} is not installed.", info.Name));
        Process.Start(new ProcessStartInfo(program) { ArgumentList = { info.ExtensionsPage } })?.Dispose();
    }

    public void ShowFolder() => FileShell.Open(ExtensionFolder);
}

/// <summary>
/// "Browser extension", the counterpart of section 03 of the macOS settings: pick Google Chrome,
/// Brave, Microsoft Edge or Chromium, then Install extension (registers Downbender for that
/// browser, opens its extensions page and shows the folder to load unpacked) or Disconnect.
/// Each browser is "Not set up", "Registered — waiting for the extension" (with the steps to load
/// it) until Downbender Companion reaches Downbender from that browser, then "Connected".
/// While it checks it says "Checking extension"; a failure says "Extension unavailable" with
/// "Try again".
/// </summary>
internal sealed class BrowserExtensionDialog : Window
{
    private enum Phase { Checking, Unavailable, NoBrowsers, Ready }

    /// <summary>A registration of its own, the browser whose one it uses otherwise, and what the extension said.</summary>
    private sealed record BrowserState(bool Own, ExtensionBrowser? Through, ExtensionStatus Status, DateTimeOffset? Unidentified);

    // English, as the tests read them; shown through Tr.T, and es-desktop.json has their Spanish.
    public const string NotSetUpText = "Not set up";
    public const string WaitingText = "Registered — waiting for the extension";
    public const string ConnectedText = "Connected";
    public static string SnapText =>
        Tr.T("Chromium installed as a Snap can't talk to Downbender. Install Google Chrome, Brave, Microsoft Edge or Chromium from its own package to use the extension.");

    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#ABABB2"));
    private readonly IExtensionHost? host;
    private readonly bool linux;
    private readonly Action? startListening, stopListening;
    private readonly StackPanel status = new() { Spacing = 12 };
    // Browsers installed from this dialog, with the state the host reported right after: until that
    // changes the dialog keeps showing the steps, also with a host that calls any registration
    // connected. It also knows the folder's path was just copied.
    private readonly Dictionary<ExtensionBrowser, ExtensionStatus> installing = [];
    private readonly Dictionary<ExtensionBrowser, BrowserState> states = [];
    private readonly Button close = new() { Content = Tr.T("Close"), IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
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
    public static Task ShowAsync(Window owner, Action? startListening = null, Action? stopListening = null, IExtensionHost? host = null,
        bool? linux = null)
    {
        host ??= OperatingSystem.IsWindows() ? new WindowsExtensionHost()
            : OperatingSystem.IsLinux() ? new LinuxExtensionHost() : null;
        var dialog = new BrowserExtensionDialog(host, startListening, stopListening, linux ?? OperatingSystem.IsLinux());
        return dialog.ShowDialog(owner);
    }

    private BrowserExtensionDialog(IExtensionHost? host, Action? startListening, Action? stopListening, bool linux)
    {
        this.host = host;
        this.linux = linux;
        this.startListening = startListening;
        this.stopListening = stopListening;
        Title = "Downbender"; // i18n: keep
        CanResize = false;
        ShowInTaskbar = false;
        Width = 500;
        MaxHeight = 650;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(this, Tr.T("Browser extension"));
        close.Click += (_, _) => Close();
        var body = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 15,
            Children =
            {
                new TextBlock { Text = Tr.T("Browser extension"), FontSize = 21, FontWeight = FontWeight.SemiBold },
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = Tr.T("Downbender browser extension") },
                        Caption(Tr.T("Send videos from Google Chrome, Brave, Microsoft Edge, or Chromium"))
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
            Fail(Tr.T("The browser extension needs Windows."), () => CheckAsync(false));
            return;
        }
        if (!quiet)
        {
            phase = Phase.Checking;
            Render();
        }
        try
        {
            var (hasExtension, found, fresh) = await Task.Run(() =>
            {
                var list = host.Browsers().ToList();
                return (host.HasExtension, list, list.ToDictionary(b => b, Read));
            });
            if (!hasExtension)
            {
                Fail(Tr.T("Downbender's ChromeExtension folder is missing: {0}. Reinstall Downbender to restore it.", host.ExtensionFolder),
                    () => CheckAsync(false));
                return;
            }
            // Coming back with nothing changed keeps the dialog (and the keyboard focus) as it is.
            if (quiet && phase == Phase.Ready && hasExtension && found.SequenceEqual(browsers)
                && found.All(b => states.GetValueOrDefault(b) == fresh[b]))
                return;
            browsers = found;
            states.Clear();
            foreach (var (browser, state) in fresh) Keep(browser, state);
            // A registered browser first: the one the user most likely came to manage.
            if (selected is not { } current || !browsers.Contains(current))
                selected = browsers.Count == 0 ? null : browsers.FirstOrDefault(b => states[b].Own, browsers[0]);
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
            installing.Remove(browser);
            ReadConnections();
            installing[browser] = states.TryGetValue(browser, out var state) ? state.Status : ExtensionStatus.NotSetUp;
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
            if (!states.Values.Any(state => state.Own)) stopListening?.Invoke();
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
        foreach (var browser in browsers) Keep(browser, Read(browser));
    }

    private BrowserState Read(ExtensionBrowser browser) =>
        new(host!.IsConnected(browser), host.ConnectedThrough(browser), host.Status(browser), host.HeardUnidentified(browser));

    private void Keep(ExtensionBrowser browser, BrowserState state)
    {
        states[browser] = state;
        // News from the host (the extension spoke, or the registration went) ends the install steps.
        if (installing.TryGetValue(browser, out var after) && after != state.Status) installing.Remove(browser);
    }

    private ExtensionStatus Shown(ExtensionBrowser browser, BrowserState state) =>
        state.Status != ExtensionStatus.NotSetUp && installing.ContainsKey(browser) ? ExtensionStatus.Waiting : state.Status;

    private static TextBlock Heading(string text, string color) => new()
    {
        Text = text, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse(color))
    };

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
                        new TextBlock { Text = Tr.T("Checking extension"), VerticalAlignment = VerticalAlignment.Center },
                        new ProgressBar { IsIndeterminate = true, Width = 120, VerticalAlignment = VerticalAlignment.Center }
                    }
                });
                break;
            case Phase.Unavailable:
                status.Children.Add(new TextBlock
                {
                    Text = Tr.T("Extension unavailable"), FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#F7C568"))
                });
                status.Children.Add(new SelectableTextBlock { Text = error, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap });
                if (retry is { } again) status.Children.Add(ActionButton(Tr.T("Try again"), again, "primary"));
                break;
            case Phase.NoBrowsers:
                status.Children.Add(Caption(Tr.T("Install Google Chrome, Brave, Microsoft Edge, or Chromium first")));
                if (host?.SnapOnly == true) status.Children.Add(Paragraph(SnapText));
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
        AutomationProperties.SetName(picker, Tr.T("Browser"));
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0 || browsers[picker.SelectedIndex] == selected) return;
            selected = browsers[picker.SelectedIndex];
            Render();
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        row.Children.Add(new TextBlock { Text = Tr.T("Browser"), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(picker, 1);
        row.Children.Add(picker);
        status.Children.Add(row);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var state = states.GetValueOrDefault(browser) ?? new(false, null, ExtensionStatus.NotSetUp, null);
        var shown = Shown(browser, state);
        // Its own key is gone, but it still reads another browser's: say so instead of "not set up".
        string? shared = !state.Own && state.Through is { } via
            ? via == ExtensionBrowser.Chromium ? Tr.T("Brave and Chromium") : BrowserBridge.Info(via).Name
            : null;
        if (shown == ExtensionStatus.NotSetUp)
        {
            status.Children.Add(Heading(Tr.T(NotSetUpText), "#ABABB2"));
            status.Children.Add(Paragraph(Tr.T("Downbender registers itself for {0}, opens its extensions page and shows the ChromeExtension folder to load. Keep Downbender running to receive links.", info.Name)));
            buttons.Children.Add(ActionButton(Tr.T("Install extension"), () => InstallAsync(browser), "primary"));
        }
        else
        {
            if (shown == ExtensionStatus.Connected)
            {
                status.Children.Add(Heading(Tr.T(ConnectedText), "#77D897"));
                status.Children.Add(Paragraph(shared != null
                    ? Tr.T("{0} uses the connection of {1}, so Downbender Companion in {0} sends links to Downbender while it is open. Disconnecting {1} disconnects {0} too.", info.Name, shared)
                    : Tr.T("Downbender Companion in {0} sends links to Downbender while it is open. To uninstall, remove it in the browser and disconnect it here.", info.Name)));
            }
            else
            {
                // Registered, but Downbender Companion has not reached Downbender from this browser yet.
                status.Children.Add(Heading(Tr.T(WaitingText), "#F7C568"));
                if (shared != null)
                    status.Children.Add(Paragraph(Tr.T("{0} uses the connection of {1}. Disconnecting {1} disconnects {0} too.", info.Name, shared)));
                string copied = installing.ContainsKey(browser) ? Tr.T("Its path is copied") : Tr.T("Show folder copies its path");
                // Windows hides AppData; on Linux the folder is in ~/.local, which the folder picker hides.
                string paste = linux ? Tr.T("in the folder picker, press Ctrl+L and paste it.") : Tr.T("if the folder is hidden, paste it into the Folder box.");
                status.Children.Add(Paragraph(Tr.T("In {0}, turn on Developer mode, choose Load unpacked and select the ChromeExtension folder. {1}: {2}",
                    info.Name, copied, paste)));
                status.Children.Add(Caption(Tr.T("Already loaded? Click its reload button on the extensions page or restart {0}. This says Connected once Downbender Companion reaches Downbender.", info.Name)));
                if (state.Unidentified != null)
                    status.Children.Add(Caption(Tr.T("Downbender Companion did reach Downbender from a browser Downbender could not identify. If that was {0}, it already works.", info.Name)));
            }
            buttons.Children.Add(ActionButton(Tr.T("Show folder"), ShowFolderAsync));
            buttons.Children.Add(ActionButton(Tr.T("Open extensions page"), () => OpenPageAsync(browser)));
            if (state.Own) buttons.Children.Add(ActionButton(Tr.T("Disconnect"), () => DisconnectAsync(browser), "danger"));
        }
        status.Children.Add(buttons);
        if (!linux && browser is ExtensionBrowser.Brave or ExtensionBrowser.Chromium)
            status.Children.Add(Caption(Tr.T("Brave and Chromium share one connection on Windows.")));
    }
}
