using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Downbender.Core;

namespace Downbender;

/// <summary>Parts of Settings that <see cref="SettingsWindow.Reveal"/> can scroll to.</summary>
public enum SettingsSection { General, NameFormat, Cookies, Extension, Engine, Updates }

/// <summary>
/// Downbender's Settings, laid out like the macOS Settings window: 01 General (simultaneous
/// downloads, folder, default quality, download immediately, name format, notifications, sounds,
/// clipboard, notification area), 02 Privacy (browser cookies), 03 Browser extension, 04 Download
/// engine (stable / nightly yt-dlp, Update yt-dlp) and 05 Downbender updates. Every change is saved at once:
/// <see cref="Preferences"/> to settings.json, and the folder and simultaneous downloads to the
/// <see cref="Session"/> (raising <see cref="SessionChanged"/> so the owner saves the queue and
/// starts waiting downloads). Esc closes the window.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly Preferences preferences;
    private readonly Session session;
    private readonly EngineUpdater? engine;
    private readonly AppUpdater? app;
    private readonly List<string?> cookieChoices = [];
    private bool loading;
    private bool customStyle;
    private string customDraft = NameTemplates.DefaultValue;
    private double? engineFraction;
    private string? engineFailure;
    private bool updatingApp;
    private bool reviewing;
    private bool updatingEngine;

    /// <summary>"Browser extension…" was clicked: the owner shows the extension dialog.</summary>
    public event Action? BrowserExtensionRequested;

    /// <summary>
    /// True while the main window checks or reviews a link: "Browser extension…" and "Restart
    /// Downbender" wait for it, as the window's own buttons do, and say why.
    /// </summary>
    public bool Reviewing
    {
        get => reviewing;
        set
        {
            reviewing = value;
            BrowserExtension.IsEnabled = !value;
            ToolTip.SetTip(BrowserExtension, value ? WaitForReview : null);
            RefreshApp();
        }
    }

    private static string WaitForReview => Tr.T("Available once the link in Downbender has been reviewed");

    /// <summary>
    /// "Restart Downbender" was clicked: the owner confirms if downloads are running, then closes
    /// and applies the downloaded update (MainWindow.RestartAsync).
    /// </summary>
    public event Action? RestartRequested;

    /// <summary>
    /// "Check for updates", "Check again" or "Retry" was clicked: the owner checks (MainWindow.CheckAppAsync),
    /// so its update banner and notices follow. Without a handler the check runs here.
    /// </summary>
    public event Action? AppCheckRequested;

    /// <summary>
    /// "Update now" was clicked for a version a check found: the owner downloads it
    /// (MainWindow.DownloadUpdateAsync). Without a handler the download runs here.
    /// </summary>
    public event Action? AppDownloadRequested;

    /// <summary>
    /// "Update yt-dlp" was clicked: the owner checks for a newer stable yt-dlp (MainWindow.UpdateEngineAsync)
    /// and reports through <see cref="ShowEngineUpdate"/>. Without a handler the update runs here.
    /// </summary>
    public event Action? EngineUpdateRequested;

    /// <summary>
    /// <see cref="Session.Parallelism"/> or <see cref="Session.Folder"/> changed: the owner saves the
    /// queue, refreshes its own display and pumps the queue so a higher limit starts downloads.
    /// </summary>
    public event Action? SessionChanged;

    /// <summary>For the designer and the XAML loader only.</summary>
    public SettingsWindow() : this(new Preferences(), new Session(), null, null) { }

    internal static string TrayNoteFor(DesktopSystem system) => system == DesktopSystem.Linux
        ? Tr.T("Closing the window keeps downloads going from the tray icon, when the desktop shows one.")
        : Tr.T("Closing the window keeps downloads going from the notification area.");

    internal static string CookiesNoteFor(DesktopSystem system) => system == DesktopSystem.Linux
        ? Tr.T("Downbender lets yt-dlp read cookies from the selected browser. Firefox works best.")
        : Tr.T("Downbender lets yt-dlp read cookies from the selected browser. Firefox works best on Windows.");

    /// <param name="preferences">Saved after every change (Preferences.Save).</param>
    /// <param name="session">The queue's session: its Parallelism and Folder are edited here.</param>
    /// <param name="engine">The yt-dlp engines; null outside Windows, where only the bundled engine exists.</param>
    /// <param name="app">Downbender's own updates; null or not installed hides the update actions.</param>
    public SettingsWindow(Preferences preferences, Session session, EngineUpdater? engine, AppUpdater? app)
    {
        this.preferences = preferences;
        this.session = session;
        this.engine = engine;
        this.app = app;
        InitializeComponent();
        TrayNote.Text = TrayNoteFor(DesktopSystems.Current);
        CookiesNote.Text = CookiesNoteFor(DesktopSystems.Current);

        VersionText.Text = "V" + (app?.CurrentVersion ?? MainWindow.AppVersion); // i18n: keep
        Quality.ItemsSource = Preferences.QualityChoices.Select(Preferences.QualityLabel).ToList();
        // Each language in its own name, so it can be found whatever the language shown.
        Language.ItemsSource = new[] { Tr.T("System"), "English", "Español" };
        NameStyle.ItemsSource = NameTemplates.Presets.Select(p => p.Title).Append(Tr.T("Custom…")).ToList();

        Parallelism.ValueChanged += (_, _) => Changed(() =>
        {
            if (Parallelism.Value is not decimal value) return;
            session.Parallelism = Math.Clamp((int)value, 1, 4);
            SessionChanged?.Invoke();
        });
        ChangeFolder.Click += async (_, _) => await ChooseFolderAsync();
        Quality.SelectionChanged += (_, _) => Changed(() =>
        {
            if (Quality.SelectedIndex >= 0) preferences.DefaultQuality = Preferences.QualityChoices[Quality.SelectedIndex];
        });
        Language.SelectionChanged += (_, _) =>
        {
            Changed(() =>
            {
                if (Language.SelectedIndex >= 0) preferences.Language = LanguageCodes[Language.SelectedIndex];
            });
            ShowLanguageNote();
        };
        BindToggle(Immediately, v => preferences.DownloadImmediately = v);
        BindToggle(Notifications, v => preferences.Notifications = v);
        BindToggle(Sounds, v => preferences.Sounds = v);
        BindToggle(WatchClipboard, v => preferences.WatchClipboard = v);
        BindToggle(ShowTray, v => preferences.ShowTrayIcon = v);
        BindToggle(CloseToTray, v => preferences.CloseToTray = v);
        BindToggle(AutoUpdate, v =>
        {
            preferences.AutoUpdate = v;
            // As on macOS, turning it on installs an update that was already found.
            if (v && app is { State: AppUpdater.Phase.Available }) _ = RunAppUpdateAsync(download: true);
        });

        NameStyle.SelectionChanged += (_, _) => Changed(() => SelectStyle(NameStyle.SelectedIndex));
        // The property itself, not TextChanged, so the preview follows every edit at once.
        CustomTemplate.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            customDraft = CustomTemplate.Text ?? "";
            if (!loading) RefreshName();
        };
        // Enter saves, as on macOS; handled before the TextBox so it never reaches the window.
        CustomTemplate.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SaveCustomFormat();
        }, RoutingStrategies.Tunnel);
        UseTitlePreset.Click += (_, _) => { NameStyle.SelectedIndex = 0; };
        SaveCustom.Click += (_, _) => SaveCustomFormat();

        CookiesBrowser.SelectionChanged += (_, _) => Changed(() =>
        {
            if (CookiesBrowser.SelectedIndex >= 0) preferences.CookiesBrowser = cookieChoices[CookiesBrowser.SelectedIndex];
            RefreshCookies();
        });

        BrowserExtension.Click += (_, _) => BrowserExtensionRequested?.Invoke();

        StableEngine.IsCheckedChanged += (_, _) => Changed(() => { if (StableEngine.IsChecked == true) UseStableEngine(); });
        NightlyEngine.IsCheckedChanged += async (_, _) =>
        {
            if (loading || NightlyEngine.IsChecked != true) return;
            await SelectNightlyAsync();
        };
        LatestFixes.Click += async (_, _) => await InstallLatestFixesAsync();
        UpdateEngine.Click += async (_, _) => await UpdateEngineAsync();
        EngineRetry.Click += async (_, _) => await InstallLatestFixesAsync();
        UseStable.Click += (_, _) => UseStableEngine();

        UpdateAction.Click += async (_, _) => await UpdateActionAsync();

        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            Close();
        };

        preferences.PropertyChanged += PreferenceChanged;
        if (engine != null) engine.Changed += EngineChanged;
        if (app != null) app.Changed += AppChanged;
        Closed += (_, _) =>
        {
            preferences.PropertyChanged -= PreferenceChanged;
            if (engine != null) engine.Changed -= EngineChanged;
            if (app != null) app.Changed -= AppChanged;
        };
        Opened += async (_, _) => await RefreshEngineVersionsAsync();

        LoadValues();
    }

    /// <summary>Scrolls to a section, e.g. Cookies for the "Open Settings…" button of an error hint.</summary>
    public void Reveal(SettingsSection section)
    {
        Control target = section switch
        {
            SettingsSection.NameFormat => NameSection,
            SettingsSection.Cookies => PrivacyPanel,
            SettingsSection.Extension => BrowserExtension,
            // The panels, not their buttons, which are hidden in some states.
            SettingsSection.Engine => EnginePanel,
            SettingsSection.Updates => UpdatesPanel,
            _ => GeneralHeader
        };
        Dispatcher.UIThread.Post(() =>
        {
            target.BringIntoView();
            if (section == SettingsSection.Cookies) CookiesBrowser.Focus();
        }, DispatcherPriority.Loaded);
    }

    // ---- Values ------------------------------------------------------------------------------

    private void LoadValues()
    {
        loading = true;
        try
        {
            Parallelism.Value = Math.Clamp(session.Parallelism, 1, 4);
            Language.SelectedIndex = Math.Max(0, Array.IndexOf(LanguageCodes, preferences.Language));
            ShowLanguageNote();
            FolderName.Text = FolderLabel(session.Folder);
            ToolTip.SetTip(FolderName, session.Folder);
            int quality = Preferences.QualityChoices.ToList().IndexOf(preferences.DefaultQuality);
            if (quality < 0)
            {
                // A height the menu does not list (from an older or hand-edited file) stays selectable.
                Quality.ItemsSource = Preferences.QualityChoices.Select(Preferences.QualityLabel)
                    .Append(Preferences.QualityLabel(preferences.DefaultQuality)).ToList();
                quality = Preferences.QualityChoices.Count;
            }
            Quality.SelectedIndex = quality;
            Immediately.IsChecked = preferences.DownloadImmediately;
            Notifications.IsChecked = preferences.Notifications;
            Sounds.IsChecked = preferences.Sounds;
            WatchClipboard.IsChecked = preferences.WatchClipboard;
            ShowTray.IsChecked = preferences.ShowTrayIcon;
            CloseToTray.IsChecked = preferences.CloseToTray;
            AutoUpdate.IsChecked = preferences.AutoUpdate;

            if (NameTemplates.PresetFor(preferences.NameTemplate) is { } preset)
            {
                customStyle = false;
                NameStyle.SelectedIndex = IndexOf(preset);
                customDraft = preferences.LastCustomNameTemplate ?? preferences.NameTemplate;
            }
            else
            {
                customStyle = true;
                NameStyle.SelectedIndex = NameTemplates.Presets.Count;
                customDraft = preferences.NameTemplate;
            }
            CustomTemplate.Text = customDraft;

            FillCookieChoices();
        }
        finally { loading = false; }
        RefreshGeneral();
        RefreshName();
        RefreshCookies();
        RefreshEngine();
        RefreshApp();
    }

    private static int IndexOf(NamePreset preset) => NameTemplates.Presets.ToList().IndexOf(preset);

    private static string FolderLabel(string folder)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return name.Length > 0 ? name : folder;
    }

    private static readonly string[] LanguageCodes = [Tr.SystemCode, Tr.EnglishCode, Tr.SpanishCode];

    // The language in use was chosen at start; another choice applies from the next start.
    private void ShowLanguageNote() =>
        LanguageNote.IsVisible = (Tr.Resolve(preferences.Language, Tr.Culture) == Tr.SpanishCode) != Tr.Spanish;

    private void Changed(Action change)
    {
        if (loading) return;
        change();
    }

    private void BindToggle(ToggleSwitch toggle, Action<bool> set) =>
        toggle.IsCheckedChanged += (_, _) => Changed(() => set(toggle.IsChecked == true));

    private void PreferenceChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Saved here so every change, from this window or elsewhere, reaches settings.json.
        try { preferences.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowSaveError(error.Message);
        }
        if (loading) return;
        SyncToggles();
        RefreshGeneral();
        if (e.PropertyName is nameof(Preferences.NameTemplate) or nameof(Preferences.LastCustomNameTemplate)) RefreshName();
        if (e.PropertyName == nameof(Preferences.EngineChannel)) RefreshEngine();
        if (e.PropertyName == nameof(Preferences.CookiesBrowser)) RefreshCookies();
    }

    // A change made elsewhere (the tray menu, an error hint) shows here too.
    private void SyncToggles()
    {
        loading = true;
        try
        {
            Immediately.IsChecked = preferences.DownloadImmediately;
            Notifications.IsChecked = preferences.Notifications;
            Sounds.IsChecked = preferences.Sounds;
            WatchClipboard.IsChecked = preferences.WatchClipboard;
            ShowTray.IsChecked = preferences.ShowTrayIcon;
            CloseToTray.IsChecked = preferences.CloseToTray;
            AutoUpdate.IsChecked = preferences.AutoUpdate;
            int quality = Preferences.QualityChoices.ToList().IndexOf(preferences.DefaultQuality);
            if (quality >= 0) Quality.SelectedIndex = quality;
            Language.SelectedIndex = Math.Max(0, Array.IndexOf(LanguageCodes, preferences.Language));
            ShowLanguageNote();
            int cookies = cookieChoices.IndexOf(preferences.CookiesBrowser);
            if (cookies >= 0) CookiesBrowser.SelectedIndex = cookies;
            // Chosen elsewhere (the tray) for a browser the list leaves out: list it, as on opening.
            else if (Cookies.Find(preferences.CookiesBrowser) != null) FillCookieChoices();
        }
        finally { loading = false; }
    }

    // The browsers with a profile folder, and the saved choice even if its folder is not found.
    private void FillCookieChoices()
    {
        cookieChoices.Clear();
        cookieChoices.Add(null);
        var labels = new List<string> { Tr.T("None") };
        var browsers = Cookies.Installed().ToList();
        if (Cookies.Find(preferences.CookiesBrowser) is { } saved && !browsers.Contains(saved)) browsers.Add(saved);
        foreach (var browser in browsers)
        {
            cookieChoices.Add(browser.Id);
            labels.Add(browser.Label);
        }
        CookiesBrowser.ItemsSource = labels;
        CookiesBrowser.SelectedIndex = Math.Max(0, cookieChoices.IndexOf(preferences.CookiesBrowser));
    }

    private void ShowSaveError(string message)
    {
        QualityDetail.Text = Tr.T("Settings could not be saved: {0}", message);
        QualityDetail.Classes.Set("error", true);
    }

    private void RefreshGeneral()
    {
        QualityDetail.Classes.Set("error", false);
        QualityDetail.Text = Preferences.QualityDetail(preferences.DefaultQuality);
        Immediately.IsEnabled = preferences.HasDefaultQuality;
        CloseToTray.IsEnabled = preferences.ShowTrayIcon;
    }

    private async Task ChooseFolderAsync()
    {
        try
        {
            if (await Prompts.ChooseFolder(this) is not { } path) return;
            session.Folder = path;
            FolderName.Text = FolderLabel(path);
            ToolTip.SetTip(FolderName, path);
            SessionChanged?.Invoke();
        }
        catch (Exception error)
        {
            FolderName.Text = Tr.T("Cannot select folder: {0}", error.Message);
        }
    }

    // ---- Name format (macOS FileNameSettings) ------------------------------------------------

    private string SelectedTemplate => customStyle
        ? customDraft
        : NameTemplates.Presets[Math.Clamp(NameStyle.SelectedIndex, 0, NameTemplates.Presets.Count - 1)].Template;

    private bool IsSaved => NameTemplates.Normalize(SelectedTemplate) is { } normalized && normalized == preferences.NameTemplate;

    private void SelectStyle(int index)
    {
        if (index < 0) return;
        if (index >= NameTemplates.Presets.Count)
        {
            customStyle = true;
            loading = true;
            CustomTemplate.Text = customDraft = preferences.LastCustomNameTemplate ?? preferences.NameTemplate;
            loading = false;
        }
        else
        {
            customStyle = false;
            preferences.NameTemplate = NameTemplates.Presets[index].Template;
        }
        RefreshName();
    }

    private bool CanSaveCustomFormat =>
        NameTemplates.Normalize(customDraft) is { } normalized && normalized != preferences.NameTemplate;

    private void SaveCustomFormat()
    {
        if (!CanSaveCustomFormat) return;
        preferences.NameTemplate = customDraft;
        loading = true;
        try
        {
            if (NameTemplates.PresetFor(preferences.NameTemplate) is { } preset)
            {
                // A custom text that equals a preset is that preset, as on macOS.
                customStyle = false;
                NameStyle.SelectedIndex = IndexOf(preset);
                customDraft = preferences.LastCustomNameTemplate ?? preferences.NameTemplate;
            }
            else customDraft = preferences.NameTemplate;
            CustomTemplate.Text = customDraft;
        }
        finally { loading = false; }
        RefreshName();
    }

    private void RefreshName()
    {
        CustomEditor.IsVisible = customStyle;
        NamePreview.Text = NameTemplates.PreviewText(SelectedTemplate);
        bool saved = IsSaved;
        string status;
        if (customStyle && NameTemplates.PresetFor(SelectedTemplate) is { } preset)
            status = saved ? Tr.T("Using {0}", preset.Title) : Tr.T("{0} preset", preset.Title);
        else status = saved ? Tr.T("Saved") : Tr.T("Not saved");
        NameStatus.Text = (saved ? "✓ " : "○ ") + status.ToUpperInvariant();
        NameStatus.Classes.Set("saved", saved);
        if (NameTemplates.ValidationMessage(customDraft) is { } message)
        {
            CustomMessage.Text = "⚠ " + message;
            CustomMessage.Classes.Set("error", true);
            CustomMessage.Classes.Set("note", false);
        }
        else
        {
            CustomMessage.Text = Tr.T("Advanced: fields such as %(title)s and %(channel)s are replaced when the file is named.");
            CustomMessage.Classes.Set("error", false);
            CustomMessage.Classes.Set("note", true);
        }
        SaveCustom.IsEnabled = CanSaveCustomFormat;
    }

    // ---- Browser cookies --------------------------------------------------------------------

    private void RefreshCookies()
    {
        string? warning = Cookies.Find(preferences.CookiesBrowser)?.Warning;
        CookiesWarning.Text = warning != null ? "⚠ " + warning : "";
        CookiesWarning.IsVisible = warning != null;
    }

    // ---- Download engine (macOS DownloadEngineSection) ---------------------------------------

    private bool InstallingNightly => engineFraction != null || engine?.InstallingNightly == true;

    private void EngineChanged() => Dispatcher.UIThread.Post(RefreshEngine);

    private async Task RefreshEngineVersionsAsync()
    {
        if (engine == null) return;
        try
        {
            await Task.Run(() => engine.RefreshVersionsAsync());
            // A persisted nightly choice is proven before it is shown as active (macOS refreshVersions).
            if (preferences.EngineChannel == Preferences.NightlyChannel && !InstallingNightly)
            {
                if (!engine.NightlyInstalled)
                    FallBackToStable(Tr.T("The installed nightly engine is missing or isn't executable. Stable is active."));
                else if (await Task.Run(() => engine.ValidateNightlyAsync()) == null)
                    FallBackToStable(Tr.T("Nightly couldn't launch or report its version. Stable is active."));
            }
        }
        catch (Exception) { } // Versions are informative only.
        RefreshEngine();
    }

    private void FallBackToStable(string message)
    {
        preferences.EngineChannel = Preferences.StableChannel;
        engineFailure = message;
        RefreshEngine();
    }

    private void UseStableEngine()
    {
        preferences.EngineChannel = Preferences.StableChannel;
        if (!InstallingNightly) engineFailure = null;
        RefreshEngine();
    }

    private async Task SelectNightlyAsync()
    {
        if (engine == null || InstallingNightly) return;
        string? version = await Task.Run(() => engine.ValidateNightlyAsync());
        if (version == null)
        {
            FallBackToStable(Tr.T("Nightly couldn't launch or report its version. Stable is active."));
            return;
        }
        preferences.EngineChannel = Preferences.NightlyChannel;
        engineFailure = null;
        RefreshEngine();
    }

    /// <summary>
    /// "Try latest fixes" / "Update latest fixes": downloads, verifies and selects the latest
    /// nightly. A failure keeps the previous channel and shows "Try again" / "Use stable".
    /// </summary>
    internal async Task InstallLatestFixesAsync()
    {
        if (engine == null || InstallingNightly) return;
        engineFraction = 0;
        engineFailure = null;
        RefreshEngine();
        var progress = new Progress<double?>(fraction =>
        {
            if (engineFraction == null) return;
            engineFraction = fraction is double value ? Math.Max(engineFraction ?? 0, value) : engineFraction;
            RefreshEngine();
        });
        EngineUpdateResult result;
        try { result = await Task.Run(() => engine.InstallNightlyAsync(progress)); }
        catch (Exception error) { result = new(EngineUpdateStatus.Failed, engine.NightlyVersion, null, error.Message); }
        engineFraction = null;
        if (result.Status is EngineUpdateStatus.Updated or EngineUpdateStatus.UpToDate)
            preferences.EngineChannel = Preferences.NightlyChannel;
        else
            engineFailure = (preferences.EngineChannel == Preferences.NightlyChannel
                ? Tr.T("Couldn't install the latest fixes. Nightly remains active. {0}", result.Error)
                : Tr.T("Couldn't install the latest fixes. Stable remains active. {0}", result.Error)).Trim();
        RefreshEngine();
    }

    /// <summary>The progress or the outcome of "Update yt-dlp"; an empty text hides it.</summary>
    public void ShowEngineUpdate(string text, bool busy)
    {
        updatingEngine = busy;
        EngineUpdateNote.Text = text;
        EngineUpdateNote.IsVisible = text.Length > 0;
        RefreshEngine();
    }

    private async Task UpdateEngineAsync()
    {
        if (engine == null || updatingEngine) return;
        if (EngineUpdateRequested != null)
        {
            EngineUpdateRequested();
            return;
        }
        ShowEngineUpdate(Tr.T("Checking for a newer yt-dlp…"), busy: true);
        EngineUpdateResult result;
        try { result = await Task.Run(() => engine.CheckAndUpdateAsync(manual: true)); }
        catch (Exception error) { result = new(EngineUpdateStatus.Failed, engine.ActiveVersion, null, error.Message); }
        ShowEngineUpdate(MainWindow.EngineUpdateMessage(result), busy: false);
    }

    // "Checked for updates today at 10:42", as the Updates dialog said; nothing before the first check.
    private static string? CheckedText(DateTimeOffset? at)
    {
        if (at is not { } time) return null;
        var local = time.ToLocalTime();
        return local.Date == DateTime.Today
            ? Tr.T("Checked for updates today at {0}", local.ToString("t", CultureInfo.CurrentCulture))
            : Tr.T("Checked for updates on {0}", local.ToString("d", CultureInfo.CurrentCulture));
    }

    private void RefreshEngine()
    {
        bool nightlyInstalled = engine?.NightlyInstalled == true;
        bool nightly = preferences.EngineChannel == Preferences.NightlyChannel && nightlyInstalled;
        loading = true;
        try
        {
            StableEngine.IsChecked = !nightly;
            NightlyEngine.IsChecked = nightly;
        }
        finally { loading = false; }
        NightlyEngine.IsVisible = nightlyInstalled;
        EngineChoice.IsEnabled = !InstallingNightly && engine != null;
        EngineUsing.Text = Tr.T("Using {0}", nightly ? "Nightly" : Tr.T("Stable"));
        string stable = engine?.ActiveVersion is { } version
            ? (engine.UsesUpdatedEngine ? Tr.T("{0} (updated)", version) : version)
            : Tr.T("bundled version");
        EngineVersions.Text = !nightlyInstalled
            ? Tr.T("Stable {0} · Nightly not installed", stable)
            : Tr.T("Stable {0} · Nightly {1}", stable, engine!.NightlyVersion ?? Tr.T("installed"));

        bool installing = InstallingNightly;
        EngineProgressPanel.IsVisible = installing;
        EngineProgress.IsIndeterminate = installing && engineFraction is null or 0;
        EngineProgress.Value = engineFraction ?? 0;
        EnginePercent.Text = engineFraction is double f and > 0 ? $"{(int)(Math.Clamp(f, 0, 1) * 100)}%" : Tr.T("Downloading…");
        EngineFailure.IsVisible = !installing && engineFailure != null;
        EngineError.Text = engineFailure ?? "";
        UseStable.IsVisible = preferences.EngineChannel != Preferences.StableChannel;
        LatestFixes.IsVisible = !installing && engineFailure == null && engine != null;
        LatestFixes.Content = nightlyInstalled ? Tr.T("Update latest fixes") : Tr.T("Try latest fixes");
        UpdateEngine.IsVisible = engine != null;
        UpdateEngine.IsEnabled = !updatingEngine;
        string? checkedText = CheckedText(engine?.LastChecked);
        EngineChecked.Text = checkedText ?? "";
        EngineChecked.IsVisible = checkedText != null;
    }

    // ---- Downbender updates (macOS UpdatesSection) ------------------------------------------

    private void AppChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(RefreshApp);

    private async Task UpdateActionAsync()
    {
        if (app == null) return;
        // What RefreshApp shows: a found version first, even with an older one downloaded.
        if (app.State == AppUpdater.Phase.Available)
        {
            if (AppDownloadRequested != null) AppDownloadRequested();
            else await RunAppUpdateAsync(download: true);
        }
        else if (app.IsReadyToApply) RestartRequested?.Invoke();
        else if (AppCheckRequested != null) AppCheckRequested();
        else await RunAppUpdateAsync(download: preferences.AutoUpdate);
    }

    private async Task RunAppUpdateAsync(bool download)
    {
        if (app is not { IsInstalled: true } || updatingApp) return;
        updatingApp = true;
        try { await Task.Run(() => app.CheckAsync(download)); }
        catch (OperationCanceledException) { }
        finally { updatingApp = false; }
        RefreshApp();
    }

    private void RefreshApp()
    {
        string current = app?.CurrentVersion ?? MainWindow.AppVersion;
        UpdateProgressPanel.IsVisible = false;
        UpdateAction.IsVisible = true;
        UpdateAction.IsEnabled = true;
        ToolTip.SetTip(UpdateAction, null);
        UpdateAction.Classes.Set("primary", false);
        UpdateTitle.Classes.Set("success", false);
        AutoUpdate.IsEnabled = app is { IsInstalled: true };
        switch (app)
        {
            case null or { IsInstalled: false }:
                UpdateTitle.Text = Tr.T("Downbender application");
                UpdateDetail.Text = Tr.T("Updates need the installed app (Downbender-win-Setup.exe).");
                UpdateAction.IsVisible = false;
                break;
            case { State: AppUpdater.Phase.Checking }:
                UpdateTitle.Text = Tr.T("Checking…");
                UpdateDetail.Text = "";
                UpdateProgressPanel.IsVisible = true;
                UpdateProgressTitle.Text = Tr.T("Checking for updates");
                UpdatePercent.Text = "";
                UpdateProgress.IsIndeterminate = true;
                UpdateAction.IsVisible = false;
                break;
            case { State: AppUpdater.Phase.Downloading } downloading:
                UpdateTitle.Text = Tr.T("Updating Downbender");
                UpdateDetail.Text = $"Downbender v{current} → v{downloading.AvailableVersion}"; // i18n: keep
                UpdateProgressPanel.IsVisible = true;
                UpdateProgressTitle.Text = Tr.T("Updating Downbender");
                UpdatePercent.Text = $"{downloading.Progress}%"; // i18n: keep
                UpdateProgress.IsIndeterminate = false;
                UpdateProgress.Value = downloading.Progress;
                UpdateAction.IsVisible = false;
                break;
            case { State: AppUpdater.Phase.Available } available:
                UpdateTitle.Text = Tr.T("Update available");
                UpdateDetail.Text = $"Downbender v{current} → v{available.AvailableVersion}"; // i18n: keep
                UpdateAction.Content = Tr.T("Update now");
                UpdateAction.Classes.Set("primary", true);
                break;
            case { IsReadyToApply: true } ready:
                UpdateTitle.Text = Tr.T("Downbender was updated");
                UpdateTitle.Classes.Set("success", true);
                UpdateDetail.Text = Tr.T("Version {0} installs when you restart. Restart whenever you're ready.", ready.ReadyVersion);
                UpdateAction.Content = Tr.T("Restart Downbender");
                UpdateAction.Classes.Set("primary", true);
                // The restart closes the window, which waits while a link is being checked.
                UpdateAction.IsEnabled = !reviewing;
                ToolTip.SetTip(UpdateAction, reviewing ? WaitForReview : null);
                break;
            case { State: AppUpdater.Phase.UpToDate }:
                UpdateTitle.Text = Tr.T("Downbender v{0} is up to date", current);
                UpdateTitle.Classes.Set("success", true);
                UpdateDetail.Text = "";
                UpdateAction.Content = Tr.T("Check again");
                break;
            case { State: AppUpdater.Phase.Failed } failed:
                UpdateTitle.Text = Tr.T("Update failed");
                UpdateDetail.Text = failed.Error ?? "";
                UpdateAction.Content = Tr.T("Retry");
                break;
            default:
                UpdateTitle.Text = Tr.T("Downbender application");
                UpdateDetail.Text = Tr.T("Checks for a newer Downbender release.");
                UpdateAction.Content = Tr.T("Check for updates");
                break;
        }
    }
}
