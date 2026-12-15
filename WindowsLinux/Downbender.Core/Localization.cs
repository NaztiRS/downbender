using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Downbender.Core;

/// <summary>
/// English and Spanish. Every text shown to the user goes through <see cref="T(string)"/> with its
/// English wording as the key; the Spanish wording comes from Localization/es-*.json at the
/// repository root (shared with the macOS app), embedded in this assembly. A text without a
/// translation shows in English. Placeholders are {0}, {1}…, as in string.Format.
/// </summary>
public static class Tr
{
    public const string SystemCode = "system", EnglishCode = "en", SpanishCode = "es";

    private static IReadOnlyDictionary<string, string> table = new Dictionary<string, string>();

    /// <summary>True while texts show in Spanish.</summary>
    public static bool Spanish { get; private set; }

    /// <summary>The system language the choice was made with (Settings compares a new choice with it).</summary>
    public static CultureInfo Culture { get; private set; } = CultureInfo.CurrentUICulture;

    /// <summary>
    /// "en" or "es" for a language preference ("system", "en", "es"): "system", missing or unknown
    /// follows <paramref name="ui"/>, Spanish for any Spanish variant and English otherwise.
    /// </summary>
    public static string Resolve(string? preference, CultureInfo ui) =>
        preference is EnglishCode or SpanishCode ? preference
        : string.Equals(ui.TwoLetterISOLanguageName, SpanishCode, StringComparison.OrdinalIgnoreCase) ? SpanishCode : EnglishCode;

    /// <summary>Chooses the language for this run; once, at startup, before any window opens.</summary>
    public static void Use(string? preference, CultureInfo? ui = null, IReadOnlyDictionary<string, string>? translations = null)
    {
        Culture = ui ?? CultureInfo.CurrentUICulture;
        Spanish = Resolve(preference, Culture) == SpanishCode;
        table = Spanish ? translations ?? Translations() : new Dictionary<string, string>();
    }

    public static string T(string english) => Spanish && table.TryGetValue(english, out var spanish) ? spanish : english;

    public static string T(string english, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(english), args);

    /// <summary>The embedded Spanish translations (es-desktop.json, then es-macos.json for what it lacks).</summary>
    public static IReadOnlyDictionary<string, string> Translations()
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        var assembly = typeof(Tr).Assembly;
        foreach (string name in new[] { "Downbender.Core.es-desktop.json", "Downbender.Core.es-macos.json" })
        {
            using var stream = assembly.GetManifestResourceStream(name);
            if (stream == null) continue;
            foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [])
                all.TryAdd(key, value);
        }
        return all;
    }
}
