using System.Globalization;
using System.Text;

namespace Downbender.Core;

/// <summary>A name format offered by Settings; <paramref name="Template"/> is the persisted contract.</summary>
public sealed record NamePreset(string Id, string Title, string Template);

/// <summary>
/// A deliberately small, filename-only subset of yt-dlp's output-template language, ported from
/// macOS FileNameTemplate. Downbender owns the destination folder, so a template cannot introduce
/// a directory, and it must end in exactly one ".%(ext)s" so the extension stays stable across
/// download, merge, retry and resume. Windows also forbids &lt; &gt; " | ? * in names.
/// </summary>
public static class NameTemplates
{
    public const string DefaultValue = "%(title)s.%(ext)s";
    public const int MaximumLength = 200;

    public static IReadOnlyList<string> SupportedFields { get; } =
    [
        "title", "id", "uploader", "uploader_id", "channel", "channel_id",
        "upload_date", "release_date", "duration_string", "resolution",
        "height", "width", "format_id", "extractor", "extractor_key",
    ];

    /// <summary>
    /// The macOS presets, same templates and titles, in the same order. Built on each read, so the
    /// titles are in the language Downbender uses (settings are read before it is chosen).
    /// </summary>
    public static IReadOnlyList<NamePreset> Presets =>
    [
        new("title", Tr.T("Title"), DefaultValue),
        new("channel-title", Tr.T("Channel — Title"), "%(channel)s — %(title)s.%(ext)s"),
        new("date-title", Tr.T("Date — Title"), "%(upload_date)s — %(title)s.%(ext)s"),
        new("title-id", Tr.T("Title [Identifier]"), "%(title)s [%(id)s].%(ext)s"),
    ];

    /// <summary>The sample values used by <see cref="Example"/> (identical to macOS), in the language Downbender uses.</summary>
    public static IReadOnlyDictionary<string, string> Samples => new Dictionary<string, string>
    {
        ["title"] = Tr.T("My video"), ["id"] = "a1b2c3", ["uploader"] = Tr.T("Example Creator"), ["uploader_id"] = "creator123",
        ["channel"] = Tr.T("Example Channel"), ["channel_id"] = "UC123", ["upload_date"] = "20260725",
        ["release_date"] = "20260725", ["duration_string"] = "12m34s", ["resolution"] = "1920x1080",
        ["height"] = "1080", ["width"] = "1920", ["format_id"] = "137+140", ["extractor"] = "youtube",
        ["extractor_key"] = "Youtube", ["ext"] = "mp4",
    };

    private static readonly HashSet<string> FieldSet = [.. SupportedFields, "ext"];
    private const string Conversions = "diouxXeEfFgGcrsBjhlqDSU";
    private const string FormatFlags = "#0- +";
    private const string LengthModifiers = "hlL";
    private const string WindowsReserved = "<>\"|?*";

    /// <summary>A placeholder found in a template: its field, the full source text and its format suffix.</summary>
    internal sealed record Placeholder(string Field, string Source, int Start, string Format)
    {
        public bool IsSimpleString => Source == $"%({Field})s";
        public char Conversion => Format[^1];
        /// <summary>The explicit precision (".50" in "%(title).50s"), or null.</summary>
        public int? Precision
        {
            get
            {
                int dot = Format.IndexOf('.');
                if (dot < 0) return null;
                int end = dot + 1;
                while (end < Format.Length && char.IsAsciiDigit(Format[end])) end++;
                return int.Parse(Format.AsSpan(dot + 1, end - dot - 1), NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }
        public int? Width
        {
            get
            {
                int index = 0;
                while (index < Format.Length && FormatFlags.Contains(Format[index])) index++;
                int start = index;
                while (index < Format.Length && char.IsAsciiDigit(Format[index])) index++;
                return index > start ? int.Parse(Format.AsSpan(start, index - start), NumberStyles.None, CultureInfo.InvariantCulture) : null;
            }
        }
    }

    /// <summary>The preset whose template is exactly <paramref name="template"/> (after trimming), or null for custom.</summary>
    public static NamePreset? PresetFor(string? template) =>
        Normalize(template) is { } normalized ? Presets.FirstOrDefault(p => p.Template == normalized) : null;

    /// <summary>
    /// The trimmed template when valid, otherwise null. A preset id ("title", "channel-title",
    /// "date-title", "title-id") is accepted and returns that preset's template.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (value is null) return null;
        string trimmed = value.Trim();
        if (Presets.FirstOrDefault(p => p.Id == trimmed) is { } preset) return preset.Template;
        return ValidationMessage(trimmed) == null ? trimmed : null;
    }

    /// <summary>Why a template is not accepted (worded as on macOS), or null when it is valid.</summary>
    public static string? ValidationMessage(string? value)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0) return Tr.T("Enter a file name template.");
        if (trimmed.EnumerateRunes().Count() > MaximumLength) return Tr.T("Keep the template under {0} characters.", MaximumLength);
        if (trimmed[0] == '-') return Tr.T("The file name cannot begin with “-”.");
        if (trimmed[0] == '~' || trimmed.Contains('$'))
            return Tr.T("Home and environment-variable expansion are not allowed.");
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':'))
            return Tr.T("Use a file name only; folders and “:” are not allowed.");
        if (trimmed.Any(char.IsControl) || trimmed.Any(c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format
                                                           && c is not ('‌' or '‍')))
            return Tr.T("Control characters are not allowed.");
        if (Parse(trimmed) is not { } placeholders)
            return Tr.T("Use supported fields such as %(title)s, and write a literal % as %%.");
        if (ExpandsVariable(trimmed)) return Tr.T("Home and environment-variable expansion are not allowed.");
        if (Literals(trimmed).IndexOfAny(WindowsReserved.ToCharArray()) >= 0)
            return Tr.T("Windows file names can't contain < > \" | ? or *.");
        var extensions = placeholders.Where(p => p.Field == "ext").ToList();
        if (extensions.Count != 1 || extensions[0].Source != "%(ext)s" || !trimmed.EndsWith(".%(ext)s", StringComparison.Ordinal))
            return Tr.T("End the template with exactly one .%(ext)s.");
        if (!placeholders.Any(p => p.Field != "ext")) return Tr.T("Include a naming field such as %(title)s or %(id)s.");
        return null;
    }

    /// <summary>The template to give yt-dlp: invalid values (a damaged settings file) never reach it.</summary>
    public static string OutputTemplate(string? value) => Normalize(value) ?? DefaultValue;

    /// <summary>
    /// A representative file name for Settings ("Example Channel — My video.mp4") without running
    /// yt-dlp. Advanced formatting (anything but plain %(field)s) returns null rather than an
    /// inaccurate preview.
    /// </summary>
    public static string? Example(string? value)
    {
        if (Normalize(value) is not { } normalized || Parse(normalized) is not { } placeholders
            || !placeholders.All(p => p.IsSimpleString))
            return null;
        var rendered = new StringBuilder();
        var samples = Samples;
        int index = 0;
        foreach (var placeholder in placeholders)
        {
            rendered.Append(Unescape(normalized[index..placeholder.Start]));
            rendered.Append(samples.GetValueOrDefault(placeholder.Field, placeholder.Source));
            index = placeholder.Start + placeholder.Source.Length;
        }
        rendered.Append(Unescape(normalized[index..]));
        return rendered.ToString();
    }

    /// <summary>The preview text Settings shows under OUTPUT / EXAMPLE (worded as on macOS).</summary>
    public static string PreviewText(string? value) =>
        Example(value) ?? (Normalize(value) != null
            ? Tr.T("Preview unavailable for this advanced format.")
            : Tr.T("Fix the custom format to see an example."));

    private static string Unescape(string literal) => literal.Replace("%%", "%");

    /// <summary>
    /// yt-dlp expands environment variables in the template before filling it in (os.path.expandvars;
    /// on Windows, %NAME%), keeping each literal "%%" as "%&lt;marker&gt;%". With a placeholder before
    /// it, the second half of a "%%" can open a variable: "%(title)s %%TEMP%%.%(ext)s" would put the
    /// TEMP folder's path in the name. True when a template would do that.
    /// </summary>
    internal static bool ExpandsVariable(string template)
    {
        const string marker = "\u0001";
        string text = template.Replace("%%", "%" + marker + "%");
        // ntpath.expandvars: text in single quotes is kept, "%%" is a "%", "%name%" a variable.
        int index = 0;
        while (index < text.Length)
        {
            char c = text[index];
            if (c == '\'')
            {
                int quote = text.IndexOf('\'', index + 1);
                if (quote < 0) return false;
                index = quote + 1;
            }
            else if (c != '%') index++;
            else if (index + 1 < text.Length && text[index + 1] == '%') index += 2;
            else
            {
                int close = text.IndexOf('%', index + 1);
                if (close < 0) return false;
                // Placeholders read as "(title)s …" and the marker as itself; anything else is a name.
                string name = text[(index + 1)..close];
                if (name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_')
                    && name.All(n => char.IsAsciiLetterOrDigit(n) || n is '_' or '(' or ')'))
                    return true;
                index = close + 1;
            }
        }
        return false;
    }

    // The template's literal text, with placeholders removed and %% read as %.
    private static string Literals(string value)
    {
        if (Parse(value) is not { } placeholders) return value;
        var literal = new StringBuilder();
        int index = 0;
        foreach (var placeholder in placeholders)
        {
            literal.Append(value[index..placeholder.Start]);
            index = placeholder.Start + placeholder.Source.Length;
        }
        literal.Append(value[index..]);
        return Unescape(literal.ToString());
    }

    internal static List<Placeholder>? Parse(string value)
    {
        var placeholders = new List<Placeholder>();
        int index = 0;
        while (index < value.Length)
        {
            if (value[index] != '%')
            {
                index++;
                continue;
            }
            if (index + 1 >= value.Length) return null;
            if (value[index + 1] == '%')
            {
                index += 2;
                continue;
            }
            if (value[index + 1] != '(') return null;
            int start = index, cursor = index + 2, fieldStart = cursor;
            while (cursor < value.Length && value[cursor] != ')') cursor++;
            if (cursor >= value.Length || cursor == fieldStart) return null;
            string field = value[fieldStart..cursor];
            if (!FieldSet.Contains(field)) return null;
            cursor++;
            int formatStart = cursor;
            while (cursor < value.Length && !Conversions.Contains(value[cursor])) cursor++;
            if (cursor >= value.Length) return null;
            string format = value[formatStart..(cursor + 1)];
            if (!IsValidFormat(format)) return null;
            placeholders.Add(new(field, value[start..(cursor + 1)], start, format));
            index = cursor + 1;
        }
        return placeholders;
    }

    // The printf-shaped suffix with any explicit width or precision bounded. "*" is refused: it
    // asks for an argument yt-dlp does not have and would turn a typo into a failed download.
    private static bool IsValidFormat(string format)
    {
        if (format.Length == 0 || !Conversions.Contains(format[^1])) return false;
        int end = format.Length - 1, index = 0;
        var seen = new HashSet<char>();
        while (index < end && FormatFlags.Contains(format[index]))
        {
            // After one zero flag, another zero starts the width (e.g. %(height)003d).
            if (format[index] == '0' && seen.Contains('0')) break;
            if (!seen.Add(format[index])) return false;
            index++;
        }
        int widthStart = index;
        while (index < end && char.IsAsciiDigit(format[index])) index++;
        if (index > widthStart && (index - widthStart > 4
                || int.Parse(format.AsSpan(widthStart, index - widthStart), CultureInfo.InvariantCulture) > MaximumLength))
            return false;
        if (index < end && format[index] == '.')
        {
            index++;
            int precisionStart = index;
            while (index < end && char.IsAsciiDigit(format[index])) index++;
            if (index == precisionStart || index - precisionStart > 4
                || int.Parse(format.AsSpan(precisionStart, index - precisionStart), CultureInfo.InvariantCulture) > MaximumLength)
                return false;
        }
        if (index < end && LengthModifiers.Contains(format[index])) index++;
        return index == end;
    }

    // ---- Windows path budget ---------------------------------------------------------------------

    // Free-text fields whose values are unknown until yt-dlp runs (title is known from the probe).
    private static readonly HashSet<string> LongFields = ["uploader", "channel", "extractor", "extractor_key"];
    // Identifiers: short on the big sites, but nothing keeps another site's from being long.
    private static readonly HashSet<string> IdFields = ["id", "uploader_id", "channel_id"];
    private const int OtherFieldLength = 40, IdFieldLength = 32, ShortFieldUnits = 24;

    /// <summary>
    /// The template given to yt-dlp for a job, bounded so the whole name fits Windows' MAX_PATH:
    /// every text placeholder of the title, other free-text fields and identifiers gets a precision
    /// (an explicit one is kept as the most it may use). The title gets what the folder, literals and
    /// the other fields leave (counted in UTF-16 units, using the job's real title); other free-text
    /// fields get at most 40 characters and identifiers 32. Widths never pad past the precision.
    /// Throws <see cref="IOException"/> when the folder leaves no room for a usable name.
    /// </summary>
    /// <param name="budget">UTF-16 units available for the name without its extension.</param>
    /// <param name="title">The job's title, to count emoji and other two-unit characters exactly.</param>
    public static string Bounded(string? template, int budget, string title, int longestTitle = 100, int shortestTitle = 16)
    {
        string source = OutputTemplate(template);
        var placeholders = Parse(source)!;
        // Everything but the final ".%(ext)s", which the caller's suffix allowance already covers.
        var body = placeholders.Where(p => p.Field != "ext").ToList();
        string stem = source[..^".%(ext)s".Length];
        int literalUnits = Unescape(RemovePlaceholders(stem, body)).Length;

        int fixedUnits = 0, titles = 0, titleCap = longestTitle;
        var others = new List<int>();
        foreach (var p in body)
        {
            bool text = p.Conversion is 's' or 'r' or 'a' or 'S' or 'U' or 'B' or 'q' or 'j' or 'l' or 'h' or 'D';
            if (Boundable(p))
            {
                if (p.Field == "title")
                {
                    titles++;
                    titleCap = Math.Min(titleCap, p.Precision ?? int.MaxValue);
                }
                // Identifiers are plain ASCII in practice: one unit a character.
                else if (IdFields.Contains(p.Field)) fixedUnits += IdLength(p);
                else others.Add(Math.Min(p.Precision ?? OtherFieldLength, OtherFieldLength));
            }
            else if (p.Field == "title" && p.Precision is int keep) fixedUnits += Units(title, keep) + (p.Width ?? 0);
            else if (p.Field == "title") fixedUnits += Units(title, int.MaxValue) + 8;
            else if (text && p.Precision is int precision) fixedUnits += 2 * Math.Max(precision, p.Width ?? 0);
            else fixedUnits += Math.Max(LongFields.Contains(p.Field) ? 2 * OtherFieldLength : ShortFieldUnits, p.Width ?? 0);
        }
        int remaining = budget - literalUnits - fixedUnits;
        // Other free-text fields share the room fairly with the title (which counts double).
        int share = others.Count == 0 ? 0 : Math.Max(1, remaining / (2 * (others.Count + 2 * titles)));
        var otherLengths = others.Select(cap => Math.Min(cap, share)).ToList();
        remaining -= 2 * otherLengths.Sum();
        int titleLength = 0;
        if (titles > 0)
        {
            int perTitle = remaining / titles;
            if (perTitle < Math.Min(shortestTitle, titleCap))
                throw new IOException(Tr.T("The download folder's path is too long. Choose a folder with a shorter path."));
            titleLength = Fit(title, perTitle, titleCap);
        }
        else if (remaining < 0)
            throw new IOException(Tr.T("The download folder's path is too long. Choose a folder with a shorter path."));

        var output = new StringBuilder();
        int index = 0, other = 0;
        foreach (var p in placeholders)
        {
            output.Append(source[index..p.Start]);
            // "%(title)s" becomes "%(title).80s"; a width stays within it ("%(channel)-20s" → "%(channel)-20.40s").
            output.Append(!Boundable(p) ? p.Source
                : WithPrecision(p, p.Field == "title" ? titleLength : IdFields.Contains(p.Field) ? IdLength(p) : otherLengths[other++]));
            index = p.Start + p.Source.Length;
        }
        output.Append(source[index..]);
        return output.ToString();
    }

    // Text placeholders (plain, sanitized or normalized) of the fields that can be long.
    private static bool Boundable(Placeholder p) =>
        p.Conversion is 's' or 'S' or 'U' && (p.Field == "title" || LongFields.Contains(p.Field) || IdFields.Contains(p.Field));

    private static int IdLength(Placeholder p) => Math.Min(p.Precision ?? IdFieldLength, IdFieldLength);

    // The placeholder with `precision`, its flags and length modifier kept and its width at most the precision.
    private static string WithPrecision(Placeholder p, int precision)
    {
        string format = p.Format;
        int end = format.Length - 1, index = 0;
        while (index < end && FormatFlags.Contains(format[index]) && !(format[index] == '0' && format[..index].Contains('0'))) index++;
        string flags = format[..index];
        int widthStart = index;
        while (index < end && char.IsAsciiDigit(format[index])) index++;
        string width = index > widthStart
            ? Math.Min(int.Parse(format.AsSpan(widthStart, index - widthStart), CultureInfo.InvariantCulture), precision).ToString(CultureInfo.InvariantCulture)
            : "";
        if (index < end && format[index] == '.')
            for (index++; index < end && char.IsAsciiDigit(format[index]); index++) { }
        string modifier = format[index..end];
        return $"%({p.Field}){flags}{width}.{precision}{modifier}{format[end]}";
    }

    private static string RemovePlaceholders(string value, List<Placeholder> placeholders)
    {
        var literal = new StringBuilder();
        int index = 0;
        foreach (var p in placeholders.Where(p => p.Start < value.Length))
        {
            literal.Append(value[index..p.Start]);
            index = p.Start + p.Source.Length;
        }
        literal.Append(value[Math.Min(index, value.Length)..]);
        return literal.ToString();
    }

    // UTF-16 units of the first `characters` code points of text (yt-dlp counts code points).
    private static int Units(string text, int characters)
    {
        int units = 0, count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (count++ == characters) break;
            units += rune.Utf16SequenceLength;
        }
        return units;
    }

    // How many characters of the title fit in `budget` UTF-16 units, at most `longest`.
    internal static int Fit(string title, int budget, int longest)
    {
        int limit = Math.Min(longest, budget), units = 0, fitted = 0;
        foreach (var rune in title.EnumerateRunes())
        {
            units += rune.Utf16SequenceLength;
            if (units > budget) return Math.Max(1, Math.Min(limit, fitted));
            fitted++;
        }
        return limit;
    }
}
