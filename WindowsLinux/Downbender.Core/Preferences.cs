using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Downbender.Core;

/// <summary>
/// The user's settings, saved beside the queue in %LOCALAPPDATA%\Downbender\settings.json.
/// Defaults mirror the macOS app (AppModel's UserDefaults). The download folder and the number of
/// simultaneous downloads stay in <see cref="Session"/> because the queue file already owns them.
///
/// Setters only change memory and raise <see cref="PropertyChanged"/>; call <see cref="Save"/>
/// afterwards. Use it from the UI thread.
/// </summary>
public sealed class Preferences : INotifyPropertyChanged
{
    // ---- Quality ids (persisted; identical to macOS DownloadFormat.id) -------------------------

    /// <summary>"Ask every time": the format chooser opens with no preference (macOS nil).</summary>
    public const string AskEveryTime = "ask";
    /// <summary>Highest resolution available ("Maximum available").</summary>
    public const string MaximumVideo = "vmax";

    /// <summary>
    /// The choices offered by Settings, in order: "ask", "vmax", "v2160", "v1440", "v1080", "v720",
    /// "v480", "v360", "mp3", "m4a", "opus". Any "v&lt;height&gt;" with a positive height is also
    /// accepted from the file, as on macOS.
    /// </summary>
    public static IReadOnlyList<string> QualityChoices { get; } =
        [AskEveryTime, MaximumVideo, "v2160", "v1440", "v1080", "v720", "v480", "v360", "mp3", "m4a", "opus"];

    public const string StableChannel = "stable";
    public const string NightlyChannel = "nightly";

    // ---- Defaults ------------------------------------------------------------------------------

    private string defaultQuality = AskEveryTime;
    private bool downloadImmediately;
    private string nameTemplate = NameTemplates.DefaultValue;
    private string? lastCustomNameTemplate;
    private string? cookiesBrowser;
    private string engineChannel = StableChannel;
    private string language = Tr.SystemCode;
    private bool autoUpdate;
    private bool notifications = true;
    private bool sounds = true;
    private bool watchClipboard = true;
    private bool showTrayIcon = true;
    private bool closeToTray = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Where <see cref="Save"/> writes; null for preferences that are never saved (tests).</summary>
    public string? Path { get; private set; }

    /// <summary>%LOCALAPPDATA%\Downbender\settings.json, the folder that holds queue.json.</summary>
    public static string DefaultPath { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Downbender", "settings.json");

    /// <summary>Set by <see cref="Load"/> when a damaged file was replaced by defaults: where its copy is, if any.</summary>
    public string? DamagedCopy { get; private set; }
    /// <summary>True when <see cref="Load"/> found a damaged file and fell back to defaults.</summary>
    public bool WasDamaged { get; private set; }
    /// <summary>
    /// Why <see cref="Load"/> could not read an existing file (locked, no permission), or null. The
    /// defaults are used for this session and <see cref="Save"/> leaves the file alone, so the
    /// saved settings come back at the next start instead of being overwritten.
    /// </summary>
    public string? ReadError { get; private set; }

    /// <summary>
    /// One of <see cref="QualityChoices"/>: "ask" (default, as on macOS), "vmax", "v&lt;height&gt;",
    /// "mp3", "m4a" or "opus". Unknown values become "ask".
    /// </summary>
    public string DefaultQuality
    {
        get => defaultQuality;
        set => Set(ref defaultQuality, IsQualityId(value) ? value : AskEveryTime);
    }

    /// <summary>
    /// One-click: a confirmed video skips the format chooser and uses <see cref="DefaultQuality"/>
    /// (see <see cref="ImmediateFormat"/>). Has no effect while DefaultQuality is "ask". Default off.
    /// </summary>
    public bool DownloadImmediately { get => downloadImmediately; set => Set(ref downloadImmediately, value); }

    /// <summary>
    /// The yt-dlp file name template, stored as the template itself like macOS
    /// (e.g. "%(title)s.%(ext)s"). Presets are recognised by exact match
    /// (<see cref="NameTemplates.PresetFor"/>). A preset id ("title", "channel-title", "date-title",
    /// "title-id") is accepted and stored as its template; an invalid value becomes the default.
    /// </summary>
    public string NameTemplate
    {
        get => nameTemplate;
        set
        {
            string next = NameTemplates.Normalize(value) ?? NameTemplates.DefaultValue;
            if (next == nameTemplate) return;
            RememberCustom(nameTemplate);
            Set(ref nameTemplate, next);
            RememberCustom(next);
        }
    }

    /// <summary>The last custom (non-preset) template used, offered again by the Custom… editor.</summary>
    public string? LastCustomNameTemplate
    {
        get => lastCustomNameTemplate;
        set => Set(ref lastCustomNameTemplate,
            NameTemplates.Normalize(value) is { } custom && NameTemplates.PresetFor(custom) == null ? custom : null);
    }

    /// <summary>
    /// The yt-dlp browser name for --cookies-from-browser ("firefox", "chrome", "edge", "brave",
    /// "chromium", "opera", "vivaldi"), or null for none (default). Unknown names become null.
    /// See <see cref="Cookies"/> for what works on Windows.
    /// </summary>
    public string? CookiesBrowser
    {
        get => cookiesBrowser;
        set => Set(ref cookiesBrowser, Cookies.Find(value)?.Id);
    }

    /// <summary>
    /// "system" (default: Spanish on a Spanish system, English otherwise), "en" or "es". Downbender
    /// uses it from its next start (Tr.Use).
    /// </summary>
    public string Language
    {
        get => language;
        set => Set(ref language, value is Tr.EnglishCode or Tr.SpanishCode ? value : Tr.SystemCode);
    }

    /// <summary>"stable" (default, the bundled engine) or "nightly" (latest fixes).</summary>
    public string EngineChannel
    {
        get => engineChannel;
        set => Set(ref engineChannel, value == NightlyChannel ? NightlyChannel : StableChannel);
    }

    /// <summary>"Automatically update Downbender". Default off, as on macOS.</summary>
    public bool AutoUpdate { get => autoUpdate; set => Set(ref autoUpdate, value); }
    /// <summary>System notifications when a download finishes or fails. Default on.</summary>
    public bool Notifications { get => notifications; set => Set(ref notifications, value); }
    /// <summary>Completion sounds. Default on.</summary>
    public bool Sounds { get => sounds; set => Set(ref sounds, value); }
    /// <summary>Offer a copied video link when the window is activated. Default on.</summary>
    public bool WatchClipboard { get => watchClipboard; set => Set(ref watchClipboard, value); }
    /// <summary>Notification-area icon with the queue (macOS menu bar extra). Default on.</summary>
    public bool ShowTrayIcon { get => showTrayIcon; set => Set(ref showTrayIcon, value); }
    /// <summary>Closing the window keeps Downbender running in the tray, as macOS keeps the app. Default on.</summary>
    public bool CloseToTray { get => closeToTray; set => Set(ref closeToTray, value); }

    /// <summary>True when the quality setting is a real preference (not "ask").</summary>
    public bool HasDefaultQuality => defaultQuality != AskEveryTime;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        if (name == nameof(DefaultQuality)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasDefaultQuality)));
    }

    private void RememberCustom(string template)
    {
        if (NameTemplates.Normalize(template) is { } custom && NameTemplates.PresetFor(custom) == null)
            LastCustomNameTemplate = custom;
    }

    // ---- Format resolution (pure; the queue uses these) -----------------------------------------

    public static bool IsQualityId(string? id) => ParseQuality(id) != null || id == AskEveryTime;

    /// <summary>
    /// The requested format for a quality id, as a ceiling: "vmax" is <c>Format(Video)</c>,
    /// "v1080" is <c>Format(Video, 1080)</c>, audio ids are their audio formats; "ask" or unknown is null.
    /// </summary>
    public static Format? ParseQuality(string? id) => id switch
    {
        MaximumVideo => new Format(Output.Video),
        "mp3" => new Format(Output.MP3),
        "m4a" => new Format(Output.M4A),
        "opus" => new Format(Output.Opus),
        ['v', .. var digits] when digits.Length is > 0 and <= 5 && digits.All(char.IsAsciiDigit)
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int height) && height > 0
            => new Format(Output.Video, height),
        _ => null
    };

    /// <summary>The id of a format (inverse of <see cref="ParseQuality"/>); direct files have none.</summary>
    public static string? QualityId(Format format) => format.Kind switch
    {
        Output.Video => format.Height is int h ? $"v{h}" : MaximumVideo,
        Output.MP3 => "mp3",
        Output.M4A => "m4a",
        Output.Opus => "opus",
        _ => null
    };

    /// <summary>Settings label: "Ask every time", "Maximum available", "Up to 2160p (4K)", "Extract MP3"…</summary>
    public static string QualityLabel(string id) => ParseQuality(id) switch
    {
        null => Tr.T("Ask every time"),
        { Kind: Output.Video, Height: null } => Tr.T("Maximum available"),
        { Kind: Output.Video, Height: int h } => Tr.T("Up to {0}", HeightLabel(h)),
        { Kind: Output.MP3 } => Tr.T("Extract MP3"),
        { Kind: Output.M4A } => Tr.T("Extract M4A"),
        { Kind: Output.Opus } => Tr.T("Extract Opus"),
        _ => Tr.T("Ask every time")
    };

    /// <summary>The caption under the quality picker, worded as on macOS.</summary>
    public static string QualityDetail(string id) => ParseQuality(id) switch
    {
        null => Tr.T("Choose a quality separately for each video."),
        { Kind: Output.Video, Height: null } =>
            Tr.T("Downloads the highest resolution available · MP4 through 1080p, MKV above · files can be much larger."),
        { Kind: Output.Video, Height: int h } =>
            Tr.T("Uses the closest available resolution at or below {0}p · MP4 through 1080p, MKV above.", h),
        { Kind: Output.MP3 } => Tr.T("Extracts audio as MP3 · works with nearly every player."),
        { Kind: Output.M4A } => Tr.T("Extracts audio as M4A · a good fit for most apps and devices."),
        { Kind: Output.Opus } => Tr.T("Extracts audio as Opus · efficient modern audio; some older apps may not support it."),
        _ => ""
    };

    private static string HeightLabel(int height) => height switch
    {
        2160 => "2160p (4K)",
        4320 => "4320p (8K)",
        _ => $"{height}p"
    };

    /// <summary>
    /// The listed format closest to <paramref name="preferred"/>, mirroring macOS
    /// ProbeResult.closestMatch and the download selector's height&lt;=H fallback: the exact
    /// height or the tallest below it, never above (null then, so the chooser opens). "Maximum"
    /// picks the tallest listed height. Without any video, video preferences fall back to MP3 (or
    /// the first audio format). Audio preferences match only when that audio format is offered.
    /// For a playlist the preference applies to each entry as a ceiling, so it is returned as is.
    /// </summary>
    public static Format? ClosestMatch(Probe probe, Format preferred)
    {
        var formats = probe.Formats;
        if (preferred.Kind is Output.MP3 or Output.M4A or Output.Opus)
            return formats.Any(f => f.Kind == preferred.Kind) ? new Format(preferred.Kind) : null;
        if (preferred.Kind != Output.Video) return null;
        if (probe.Playlist) return formats.Any(f => f.Kind == Output.Video) ? new Format(Output.Video, preferred.Height) : FallbackAudio(formats);
        var heights = formats.Where(f => f.Kind == Output.Video && f.Height != null).Select(f => f.Height!.Value).ToList();
        if (heights.Count == 0)
            return formats.Any(f => f.Kind == Output.Video) ? new Format(Output.Video) : FallbackAudio(formats);
        if (preferred.Height is not int ceiling) return new Format(Output.Video, heights.Max());
        var below = heights.Where(h => h <= ceiling).ToList();
        return below.Count > 0 ? new Format(Output.Video, below.Max()) : null;
    }

    private static Format? FallbackAudio(List<Format> formats) =>
        formats.Any(f => f.Kind == Output.MP3) ? new Format(Output.MP3)
        : formats.FirstOrDefault(f => f.Kind is Output.M4A or Output.Opus) is { } audio ? new Format(audio.Kind) : null;

    /// <summary>
    /// What the format chooser should preselect, as macOS FormatPanel: the closest match to
    /// <see cref="DefaultQuality"/>, otherwise the tallest video up to 1080p (MP4), otherwise the
    /// first video, otherwise the first format. Null only when the probe lists nothing.
    /// </summary>
    public Format? PreselectedFormat(Probe probe)
    {
        // Only a format the chooser lists can be preselected.
        if (ParseQuality(defaultQuality) is { } preferred && ClosestMatch(probe, preferred) is { } match
            && probe.Formats.Contains(match))
            return match;
        return probe.Formats.Where(f => f.Kind == Output.Video && f.Height is <= 1080).MaxBy(f => f.Height)
            ?? probe.Formats.FirstOrDefault(f => f.Kind == Output.Video)
            ?? probe.Formats.FirstOrDefault();
    }

    /// <summary>
    /// One-click download: the format to queue without showing the chooser, or null to show it.
    /// Non-null only when <see cref="DownloadImmediately"/> is on, <see cref="DefaultQuality"/> is
    /// not "ask", the probe is a single confirmed video (not a playlist, which keeps its panel as
    /// on macOS) and a format matches. Never call it for links that came through the "Try direct
    /// file"/generic path: macOS only skips the chooser for confirmed media.
    /// </summary>
    public Format? ImmediateFormat(Probe probe)
    {
        if (!downloadImmediately || probe.Playlist || ParseQuality(defaultQuality) is not { } preferred) return null;
        return ClosestMatch(probe, preferred);
    }

    // ---- Persistence ---------------------------------------------------------------------------

    /// <summary>
    /// Reads the settings. Never throws: a missing file gives the defaults; a damaged one gives the
    /// defaults too, keeps a copy of the damaged bytes (settings.corrupt-STAMP.json, see
    /// <see cref="DamagedCopy"/>), and is replaced at the next <see cref="Save"/>. A file that exists
    /// but can't be read gives the defaults with <see cref="ReadError"/> set. Single values of the
    /// wrong type or out of range fall back to their default and leave the rest intact.
    /// </summary>
    public static Preferences Load(string path)
    {
        var preferences = new Preferences { Path = path };
        byte[]? contents = null;
        // A short lock (an antivirus scan, a backup) usually passes within a moment.
        for (int attempt = 1; contents == null; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return preferences;
                contents = File.ReadAllBytes(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt == 3)
                {
                    preferences.ReadError = error.Message;
                    return preferences;
                }
                Thread.Sleep(100);
            }
        }
        try
        {
            ReadOnlyMemory<byte> json = contents;
            if (json.Span.StartsWith("﻿"u8)) json = json[3..];
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            preferences.Read(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            preferences = new Preferences { Path = path, WasDamaged = true, DamagedCopy = Files.PreserveDamaged(path, contents) };
        }
        return preferences;
    }

    private void Read(JsonElement root)
    {
        string? Text(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        bool Flag(string key, bool fallback) => root.TryGetProperty(key, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;

        if (Text(nameof(DefaultQuality)) is { } quality) DefaultQuality = quality;
        DownloadImmediately = Flag(nameof(DownloadImmediately), DownloadImmediately);
        // The remembered custom template first: setting NameTemplate may replace it.
        if (Text(nameof(LastCustomNameTemplate)) is { } custom) LastCustomNameTemplate = custom;
        if (Text(nameof(NameTemplate)) is { } template) nameTemplate = NameTemplates.Normalize(template) ?? NameTemplates.DefaultValue;
        CookiesBrowser = Text(nameof(CookiesBrowser));
        if (Text(nameof(EngineChannel)) is { } channel) EngineChannel = channel;
        if (Text(nameof(Language)) is { } chosen) Language = chosen;
        AutoUpdate = Flag(nameof(AutoUpdate), AutoUpdate);
        Notifications = Flag(nameof(Notifications), Notifications);
        Sounds = Flag(nameof(Sounds), Sounds);
        WatchClipboard = Flag(nameof(WatchClipboard), WatchClipboard);
        ShowTrayIcon = Flag(nameof(ShowTrayIcon), ShowTrayIcon);
        CloseToTray = Flag(nameof(CloseToTray), CloseToTray);
    }

    /// <summary>
    /// Writes the settings durably to <see cref="Path"/>; does nothing for unsaved preferences, or
    /// when <see cref="ReadError"/> says the file there was never read.
    /// </summary>
    public void Save()
    {
        if (Path is not { } path || ReadError != null) return;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        Files.WriteDurably(path, Serialize());
        WasDamaged = false;
    }

    /// <summary>Saves to <paramref name="path"/> and keeps saving there.</summary>
    public void Save(string path)
    {
        Path = path;
        ReadError = null;
        Save();
    }

    internal byte[] Serialize()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString(nameof(DefaultQuality), DefaultQuality);
            writer.WriteBoolean(nameof(DownloadImmediately), DownloadImmediately);
            writer.WriteString(nameof(NameTemplate), NameTemplate);
            if (LastCustomNameTemplate is { } custom) writer.WriteString(nameof(LastCustomNameTemplate), custom);
            if (CookiesBrowser is { } browser) writer.WriteString(nameof(CookiesBrowser), browser);
            else writer.WriteNull(nameof(CookiesBrowser));
            writer.WriteString(nameof(EngineChannel), EngineChannel);
            writer.WriteString(nameof(Language), Language);
            writer.WriteBoolean(nameof(AutoUpdate), AutoUpdate);
            writer.WriteBoolean(nameof(Notifications), Notifications);
            writer.WriteBoolean(nameof(Sounds), Sounds);
            writer.WriteBoolean(nameof(WatchClipboard), WatchClipboard);
            writer.WriteBoolean(nameof(ShowTrayIcon), ShowTrayIcon);
            writer.WriteBoolean(nameof(CloseToTray), CloseToTray);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }
}
