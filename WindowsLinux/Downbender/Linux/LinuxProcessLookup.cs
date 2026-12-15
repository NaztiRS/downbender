using System.Globalization;

namespace Downbender;

/// <summary>The real processes on Linux, read from /proc. Browsers pass no window handle there.</summary>
internal sealed class LinuxProcessLookup(string proc = "/proc") : IProcessLookup
{
    public int Current => Environment.ProcessId;

    public int? OwnerOf(long window) => null;

    /// <summary>The 4th field of /proc/&lt;pid&gt;/stat. The 2nd is the name in parentheses, which may hold any character.</summary>
    public int? ParentOf(int process)
    {
        try
        {
            string stat = File.ReadAllText(Path.Combine(proc, process.ToString(CultureInfo.InvariantCulture), "stat"));
            string[] fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parent) ? parent : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public ProcessImage? Image(int process)
    {
        try
        {
            string? target = new FileInfo(Path.Combine(proc, process.ToString(CultureInfo.InvariantCulture), "exe")).LinkTarget;
            // A program replaced on disk while it runs (a browser updated by apt) reads "<path> (deleted)".
            const string Deleted = " (deleted)";
            if (target?.EndsWith(Deleted, StringComparison.Ordinal) == true) target = target[..^Deleted.Length];
            return target == null ? null : new ProcessImage(Path.GetFileName(target), target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
