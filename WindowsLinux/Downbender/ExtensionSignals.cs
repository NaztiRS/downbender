using System.Text.Json;

namespace Downbender;

/// <summary>
/// What the browser extension dialog says about one browser: nothing registered for it, registered
/// but Downbender Companion has not reached Downbender from it since it was set up, or Connected.
/// </summary>
public enum ExtensionStatus { NotSetUp, Waiting, Connected }

/// <summary>
/// One browser's entry in extension-seen.json: when Downbender Companion last reached the native
/// host from that browser and which program (copy of Downbender) the browser had started, and when
/// the browser was last set up from scratch.
/// </summary>
internal sealed record ExtensionSighting(DateTimeOffset? Seen, string? Program, DateTimeOffset? SetUp);

/// <summary>
/// extension-seen.json, next to the native host's manifest. The short-lived host notes each
/// "extension-installed" and each link it receives, per browser, so the dialog can tell a
/// registration the extension uses from one it never reached. Hosts of several browsers can start
/// together, so every change is made under a lock file and written atomically; an unreadable file
/// or entry counts as nothing heard.
/// </summary>
internal sealed class ExtensionSignals(string location)
{
    public const string FileName = "extension-seen.json";

    /// <summary>The key of a browser Downbender could not identify.</summary>
    public const string Unidentified = "Unknown";

    public string Location { get; } = location;

    public static ExtensionSignals Beside(string manifest) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(manifest))!, FileName));

    public static string KeyOf(ExtensionBrowser? browser) => browser?.ToString() ?? Unidentified;

    public IReadOnlyDictionary<string, ExtensionSighting> Read() => Load();

    public ExtensionSighting? Get(ExtensionBrowser? browser) => Load().GetValueOrDefault(KeyOf(browser));

    /// <summary>Notes that the extension in <paramref name="browser"/> (null: unidentified) reached <paramref name="program"/>.</summary>
    public void Heard(ExtensionBrowser? browser, string? program, DateTimeOffset when) => Update(all =>
    {
        string key = KeyOf(browser);
        all[key] = (all.GetValueOrDefault(key) ?? new(null, null, null)) with { Seen = when, Program = program };
        return true;
    }, create: true);

    /// <summary>The browsers start over: nothing heard from them counts any more.</summary>
    public void SetUp(IReadOnlyCollection<ExtensionBrowser> browsers, DateTimeOffset when) => Update(all =>
    {
        foreach (var browser in browsers) all[KeyOf(browser)] = new(null, null, when);
        return browsers.Count > 0;
    }, create: true);

    /// <summary>Removes the matching entries; the file goes with the last one.</summary>
    public void Forget(Func<string, ExtensionSighting, bool> match) => Update(all =>
    {
        var gone = all.Where(entry => match(entry.Key, entry.Value)).Select(entry => entry.Key).ToList();
        foreach (string key in gone) all.Remove(key);
        return gone.Count > 0;
    }, create: false);

    private void Update(Func<Dictionary<string, ExtensionSighting>, bool> change, bool create)
    {
        if (create) Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
        else if (!File.Exists(Location)) return;
        using var guard = Lock();
        var all = Load();
        if (!change(all)) return;
        if (all.Count == 0) File.Delete(Location);
        else Save(all);
    }

    // Another host or the window may be changing the file. After a second the change is written
    // anyway: losing it would be worse than the small chance of overwriting another one.
    private FileStream? Lock()
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                return new FileStream(Location + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.DeleteOnClose);
            }
            // UnauthorizedAccessException: Windows is still deleting the previous holder's lock file.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(25); }
        }
        return null;
    }

    private Dictionary<string, ExtensionSighting> Load()
    {
        var all = new Dictionary<string, ExtensionSighting>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Sharing delete lets a writer replace the file while it is being read.
            using var stream = new FileStream(Location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return all;
            foreach (var entry in json.RootElement.EnumerateObject())
                if (Parse(entry.Value) is { } sighting) all[entry.Name] = sighting;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return all;
    }

    private static ExtensionSighting? Parse(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object) return null;
        DateTimeOffset? Time(string name) =>
            entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time)
                ? time : null;
        string? program = entry.TryGetProperty("program", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        var (seen, setUp) = (Time("seen"), Time("setUp"));
        return seen == null && setUp == null ? null : new(seen, program, setUp);
    }

    private void Save(Dictionary<string, ExtensionSighting> all)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var (key, sighting) in all.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(key);
                if (sighting.Seen is { } seen) writer.WriteString("seen", seen);
                if (sighting.Program != null) writer.WriteString("program", sighting.Program);
                if (sighting.SetUp is { } setUp) writer.WriteString("setUp", setUp);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        // Written beside the file and moved over it, so a reader never sees half of it.
        string temporary = $"{Location}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, buffer.ToArray());
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, Location, overwrite: true);
                    return;
                }
                // Something without delete sharing (an antivirus scan) has the file open for a moment.
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 5) { Thread.Sleep(30); }
            }
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
