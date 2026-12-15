using Avalonia.Data.Converters;
using Avalonia.Media;
using Downbender.Core;

namespace Downbender;

/// <summary>
/// The SF Symbols the macOS main window uses, drawn as 24×24 paths: filled circles with the glyph
/// cut out (pause.circle.fill, xmark.circle.fill…), plus the toolbar gear, the link in the URL bar,
/// sparkles and the trash can. Even-odd filling makes the inner shapes holes.
/// </summary>
internal static class Glyphs
{
    private const string Circle = "M2,12 A10,10 0 1,1 22,12 A10,10 0 1,1 2,12 Z ";

    public static readonly Geometry PauseCircle = Geometry.Parse(Circle + "M8.7,7.6 H11 V16.4 H8.7 Z M13,7.6 H15.3 V16.4 H13 Z");
    public static readonly Geometry PlayCircle = Geometry.Parse(Circle + "M9.6,7.4 L16.6,12 L9.6,16.6 Z");
    public static readonly Geometry XmarkCircle = Geometry.Parse(Circle
        + "M8.1,9.5 L9.5,8.1 L12,10.6 L14.5,8.1 L15.9,9.5 L13.4,12 L15.9,14.5 L14.5,15.9 L12,13.4 L9.5,15.9 L8.1,14.5 L10.6,12 Z");
    // arrow.clockwise.circle.fill: an open ring from the top round to two o'clock, arrowhead at the top.
    public static readonly Geometry RetryCircle = Geometry.Parse(Circle
        + "M12,6.6 A5.4,5.4 0 1,0 16.677,9.3 L15.118,10.2 A3.6,3.6 0 1,1 12,8.4 Z M12,4.6 L12,10.4 L15.3,7.5 Z");
    public static readonly Geometry UturnCircle = Geometry.Parse(Circle
        + "M10.2,9.1 H13.4 A3.9,3.9 0 0,1 13.4,16.9 H9.4 V15.1 H13.4 A2.1,2.1 0 0,0 13.4,10.9 H10.2 Z M10.2,6.9 L10.2,13.1 L6.6,10 Z");
    // Show file: a folder cut out of the circle.
    public static readonly Geometry FolderCircle = Geometry.Parse(Circle + "M6.8,8.2 H10.4 L11.7,9.5 H17.2 V15.8 H6.8 Z");
    public static readonly Geometry InfoCircle = Geometry.Parse(
        "M2,12 A10,10 0 1,1 22,12 A10,10 0 1,1 2,12 Z M3.7,12 A8.3,8.3 0 1,0 20.3,12 A8.3,8.3 0 1,0 3.7,12 Z "
        + "M11.05,10.4 H12.95 V17 H11.05 Z M10.75,7.9 A1.25,1.25 0 1,1 13.25,7.9 A1.25,1.25 0 1,1 10.75,7.9 Z");
    public static readonly Geometry CheckCircle = Geometry.Parse(Circle + "M10.5,15.9 L6.6,12 L8,10.6 L10.5,13.1 L16,7.6 L17.4,9 Z");
    public static readonly Geometry DownCircle = Geometry.Parse(Circle + "M11,6.4 H13 V13.1 L15.7,10.4 L17.1,11.8 L12,16.9 L6.9,11.8 L8.3,10.4 L11,13.1 Z");
    public static readonly Geometry DownSquare = Geometry.Parse(
        "M5.5,2 H18.5 A3.5,3.5 0 0,1 22,5.5 V18.5 A3.5,3.5 0 0,1 18.5,22 H5.5 A3.5,3.5 0 0,1 2,18.5 V5.5 A3.5,3.5 0 0,1 5.5,2 Z "
        + "M11,6.4 H13 V13.1 L15.7,10.4 L17.1,11.8 L12,16.9 L6.9,11.8 L8.3,10.4 L11,13.1 Z");
    // line.3.horizontal.decrease.circle: an outlined circle with three shrinking bars.
    public static readonly Geometry FilterCircle = Geometry.Parse(
        "M2,12 A10,10 0 1,1 22,12 A10,10 0 1,1 2,12 Z M3.4,12 A8.6,8.6 0 1,0 20.6,12 A8.6,8.6 0 1,0 3.4,12 Z "
        + "M6.8,8.1 H17.2 V9.3 H6.8 Z M8.6,11.4 H15.4 V12.6 H8.6 Z M10.4,14.7 H13.6 V15.9 H10.4 Z");
    // arrow.clockwise without the circle, for "Retry failed · Stable".
    public static readonly Geometry Retry = Geometry.Parse(
        "M12,3.4 A8.6,8.6 0 1,0 19.448,7.7 L17.716,8.7 A6.6,6.6 0 1,1 12,5.4 Z M12,0.8 L12,8 L16.6,4.4 Z");
    public static readonly Geometry Sparkles = Geometry.Parse(
        "M9,1 L10.6,6.4 16,8 10.6,9.6 9,15 7.4,9.6 2,8 7.4,6.4 Z M18,12 L18.9,14.6 21.5,15.5 18.9,16.4 18,19 17.1,16.4 14.5,15.5 17.1,14.6 Z "
        + "M18,1 L18.6,2.9 20.5,3.5 18.6,4.1 18,6 17.4,4.1 15.5,3.5 17.4,2.9 Z");
    public static readonly Geometry Trash = Geometry.Parse(
        "M9,2.5 H15 V4 H20 V6 H18.6 V19 A2.5,2.5 0 0,1 16.1,21.5 H7.9 A2.5,2.5 0 0,1 5.4,19 V6 H4 V4 H9 Z "
        + "M7.4,6 V19 A0.5,0.5 0 0,0 7.9,19.5 H16.1 A0.5,0.5 0 0,0 16.6,19 V6 Z M9.4,8.5 H11 V17 H9.4 Z M13,8.5 H14.6 V17 H13 Z");
    public static readonly Geometry ArrowDown = Geometry.Parse("M11,3 H13 V16.2 L18.1,11.1 L19.5,12.5 L12,20 L4.5,12.5 L5.9,11.1 L11,16.2 Z");
    public static readonly Geometry Close = Geometry.Parse(
        "M5.6,4.2 L12,10.6 L18.4,4.2 L19.8,5.6 L13.4,12 L19.8,18.4 L18.4,19.8 L12,13.4 L5.6,19.8 L4.2,18.4 L10.6,12 L4.2,5.6 Z");
    // SF "link": two rounded links of a chain, at 45 degrees.
    public static readonly Geometry Link = Geometry.Parse(
        "M10.59,13.41C11,13.8 11,14.44 10.59,14.83C10.2,15.22 9.56,15.22 9.17,14.83C7.22,12.88 7.22,9.71 9.17,7.76L12.71,4.22"
        + "C14.66,2.27 17.83,2.27 19.78,4.22C21.73,6.17 21.73,9.34 19.78,11.29L18.29,12.78C18.3,11.96 18.17,11.14 17.89,10.36"
        + "L18.36,9.88C19.54,8.71 19.54,6.81 18.36,5.64C17.19,4.46 15.29,4.46 14.12,5.64L10.59,9.17C9.41,10.34 9.41,12.24 10.59,13.41Z"
        + "M13.41,9.17C13.8,8.78 14.44,8.78 14.83,9.17C16.78,11.12 16.78,14.29 14.83,16.24L11.29,19.78C9.34,21.73 6.17,21.73 4.22,19.78"
        + "C2.27,17.83 2.27,14.66 4.22,12.71L5.71,11.22C5.7,12.04 5.83,12.86 6.11,13.65L5.64,14.12C4.46,15.29 4.46,17.19 5.64,18.36"
        + "C6.81,19.54 8.71,19.54 9.88,18.36L13.41,14.83C14.59,13.66 14.59,11.76 13.41,10.59C13,10.2 13,9.56 13.41,9.17Z");
    // SF "gearshape": an outlined gear with an outlined hub.
    public static readonly Geometry Gear = Geometry.Parse(
        "M12,8A4,4 0 0,1 16,12A4,4 0 0,1 12,16A4,4 0 0,1 8,12A4,4 0 0,1 12,8M12,10A2,2 0 0,0 10,12A2,2 0 0,0 12,14A2,2 0 0,0 14,12"
        + "A2,2 0 0,0 12,10M10,22C9.75,22 9.54,21.82 9.5,21.58L9.13,18.93C8.5,18.68 7.96,18.34 7.44,17.94L4.95,18.95"
        + "C4.73,19.03 4.46,18.95 4.34,18.73L2.34,15.27C2.21,15.05 2.27,14.78 2.46,14.63L4.57,12.97L4.5,12L4.57,11L2.46,9.37"
        + "C2.27,9.22 2.21,8.95 2.34,8.73L4.34,5.27C4.46,5.05 4.73,4.96 4.95,5.05L7.44,6.05C7.96,5.66 8.5,5.32 9.13,5.07L9.5,2.42"
        + "C9.54,2.18 9.75,2 10,2H14C14.25,2 14.46,2.18 14.5,2.42L14.87,5.07C15.5,5.32 16.04,5.66 16.56,6.05L19.05,5.05"
        + "C19.27,4.96 19.54,5.05 19.66,5.27L21.66,8.73C21.79,8.95 21.73,9.22 21.54,9.37L19.43,11L19.5,12L19.43,13L21.54,14.63"
        + "C21.73,14.78 21.79,15.05 21.66,15.27L19.66,18.73C19.54,18.95 19.27,19.04 19.05,18.95L16.56,17.95C16.04,18.34 15.5,18.68 14.87,18.93"
        + "L14.5,21.58C14.46,21.82 14.25,22 14,22H10M11.25,4L10.88,6.61C9.68,6.86 8.62,7.5 7.85,8.39L5.44,7.35L4.69,8.65L6.8,10.2"
        + "C6.4,11.37 6.4,12.64 6.8,13.8L4.68,15.36L5.43,16.66L7.86,15.62C8.63,16.5 9.68,17.14 10.87,17.38L11.24,20H12.76L13.13,17.39"
        + "C14.32,17.14 15.37,16.5 16.14,15.62L18.57,16.66L19.32,15.36L17.2,13.81C17.6,12.64 17.6,11.37 17.2,10.2L19.31,8.65L18.56,7.35"
        + "L16.15,8.39C15.38,7.5 14.32,6.86 13.12,6.62L12.75,4H11.25Z");

    // The thumbnail fallback (QueueRow fallbackIcon): film for video, a note for audio, a page for files.
    public static readonly Geometry Film = Geometry.Parse(
        "M18,9H16V7H18M18,13H16V11H18M18,17H16V15H18M8,9H6V7H8M8,13H6V11H8M8,17H6V15H8M18,3V5H16V3H8V5H6V3H4V21H6V19H8V21H16V19H18V21H20V3H18Z");
    public static readonly Geometry MusicNote = Geometry.Parse(
        "M12,3V13.55C11.41,13.21 10.73,13 10,13C7.79,13 6,14.79 6,17C6,19.21 7.79,21 10,21C12.21,21 14,19.21 14,17V7H18V3H12Z");
    public static readonly Geometry Document = Geometry.Parse(
        "M6,2A2,2 0 0,0 4,4V20A2,2 0 0,0 6,22H18A2,2 0 0,0 20,20V8L14,2H6M6,4H13V9H18V20H6V4M8,12V14H16V12H8M8,16V18H13V16H8Z");

    /// <summary>The symbol in a row's thumbnail box: macOS shows the same while it has no thumbnail.</summary>
    public static readonly IValueConverter ForItem = new FuncValueConverter<Core.Download?, Geometry>(job =>
        job == null || job.IsMedia && !Core.FormatLabels.IsAudio(job.Format) ? Film : job.IsMedia ? MusicNote : Document);

    /// <summary>
    /// The row's main button (Download.ActionLabel): pause, resume, retry or show the file. The label
    /// is in the language Downbender shows, so it is compared with the translated texts.
    /// </summary>
    public static readonly IValueConverter ForAction = new FuncValueConverter<string?, Geometry>(label =>
        label == Tr.T("Resume") ? PlayCircle
        : label == Tr.T("Retry") || label == Tr.T("Retry analysis") ? RetryCircle
        : label == Tr.T("Show file") ? FolderCircle
        : PauseCircle);

    /// <summary>The engine recovery button (Download.RecoveryLabel): sparkles for the latest fixes, a U-turn back to stable.</summary>
    public static readonly IValueConverter ForRecovery = new FuncValueConverter<string?, Geometry>(label =>
        label == Tr.T("Retry with stable") ? UturnCircle : Sparkles);
}
