namespace Downbender.Core;

/// <summary>The wording of outputs in the choosers, as on macOS (DownloadFormat label/containerLabel).</summary>
public static class FormatLabels
{
    public static bool IsAudio(Format format) => format.Kind is Output.MP3 or Output.M4A or Output.Opus;

    /// <summary>"1080p", "2160p (4K)", "Maximum available", "Extract MP3"…</summary>
    public static string Label(Format format) => format.Kind switch
    {
        Output.Video => format.Height is int height ? Height(height) : Tr.T("Maximum available"),
        Output.MP3 => Tr.T("Extract MP3"),
        Output.M4A => Tr.T("Extract M4A"),
        Output.Opus => Tr.T("Extract Opus"),
        _ => Tr.T("Direct file")
    };

    public static string Height(int height) => height switch
    {
        2160 => "2160p (4K)",
        4320 => "4320p (8K)",
        _ => $"{height}p"
    };

    /// <summary>The container the download profile promises: MP4 up to 1080p, MKV above and for Maximum.</summary>
    public static string Container(Format format) => format.Kind switch
    {
        Output.Video => format.Height is <= 1080 ? "MP4" : "MKV",
        Output.MP3 => "MP3",
        Output.M4A => "M4A",
        Output.Opus => "Opus",
        _ => Tr.T("File")
    };

    /// <summary>A height used as a ceiling (playlists, preferences): "Up to 1080p".</summary>
    public static string Preference(Format format) =>
        format is { Kind: Output.Video, Height: not null } ? Tr.T("Up to {0}", Label(format)) : Label(format);

    /// <summary>A choice for one video: "1080p · MP4 · ~312.0 MiB", "Extract MP3".</summary>
    public static string Option(Format format, long? bytes = null)
    {
        var parts = IsAudio(format) ? new List<string> { Label(format) } : [Label(format), Container(format)];
        if (bytes is long size and > 0) parts.Add("~" + FileInfoPreview.Bytes(size));
        return string.Join(" · ", parts);
    }

    /// <summary>What a screen reader says for <see cref="Option"/>.</summary>
    public static string OptionName(Format format, long? bytes = null)
    {
        var parts = IsAudio(format) ? new List<string> { Tr.T("Extract audio as {0}", Container(format)) }
            : [Label(format), Tr.T("{0} output", Container(format))];
        if (bytes is long size and > 0) parts.Add(Tr.T("approximately {0}", FileInfoPreview.Bytes(size)));
        return string.Join(", ", parts);
    }

    /// <summary>A choice for every playlist entry: "Up to 1080p · MP4", "Extract MP3".</summary>
    public static string Choice(Format format) =>
        IsAudio(format) ? Preference(format) : $"{Preference(format)} · {Container(format)}";

    public static string ChoiceName(Format format) =>
        IsAudio(format) ? Tr.T("Extract audio as {0}", Container(format)) : Tr.T("{0}, {1} output", Preference(format), Container(format));

    /// <summary>The playlist chooser's line under the picker (macOS selectionDetail).</summary>
    public static string PlaylistDetail(Format format) => format switch
    {
        { Kind: Output.Video, Height: null } => Tr.T("Downloads the highest available resolution for each video."),
        { Kind: Output.Video, Height: int height } => Tr.T("Each video uses the closest available resolution at or below {0}p.", height),
        _ => Tr.T("Extracts the audio from every item as {0}.", Container(format))
    };
}

/// <summary>
/// The instant size estimate of the macOS playlist panel: the entries' total duration times a
/// typical rate for the chosen output. Entries without a duration count as an average one.
/// </summary>
public static class PlaylistEstimate
{
    /// <param name="selected">Durations in seconds of the selected entries (null when unknown).</param>
    /// <param name="all">Durations of every entry, used when no selected entry has one.</param>
    /// <returns>Bytes; 0 for an empty selection; null when no duration is known at all.</returns>
    public static long? TotalBytes(Format format, IReadOnlyList<double?> selected, IReadOnlyList<double?> all)
    {
        if (selected.Count == 0) return 0;
        double rate = NominalRate(format);
        var known = selected.Where(Usable).Select(d => d!.Value).ToList();
        if (known.Count == 0)
        {
            var playlist = all.Where(Usable).Select(d => d!.Value).ToList();
            return playlist.Count == 0 ? null : (long)(playlist.Average() * selected.Count * rate);
        }
        double sum = known.Sum();
        return (long)((sum + sum / known.Count * (selected.Count - known.Count)) * rate);
    }

    // Zero, negative and non-finite values are malformed metadata, not durations.
    private static bool Usable(double? seconds) => seconds is double value && double.IsFinite(value) && value > 0;

    /// <summary>Typical download rates in bytes per second, as on macOS.</summary>
    public static double NominalRate(Format format) => format switch
    {
        // A playlist may mix 1080p, 4K and 8K: a conservative 4K baseline.
        { Kind: Output.Video, Height: null } => 1_500_000,
        { Kind: Output.Video, Height: <= 399 } => 80_000,
        { Kind: Output.Video, Height: <= 599 } => 115_000,
        { Kind: Output.Video, Height: <= 799 } => 200_000,
        { Kind: Output.Video, Height: <= 1199 } => 350_000,
        { Kind: Output.Video, Height: <= 1599 } => 750_000,
        { Kind: Output.Video, Height: <= 2199 } => 1_500_000,
        { Kind: Output.Video } => 3_000_000,
        { Kind: Output.MP3 } => 30_000,
        { Kind: Output.M4A } => 24_000,
        { Kind: Output.Opus } => 20_000,
        _ => 0
    };
}
