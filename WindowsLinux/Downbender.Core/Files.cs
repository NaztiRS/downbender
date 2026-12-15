using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Downbender.Core;

public static class Links
{
    public static bool IsWeb(Uri? url) =>
        url is { IsAbsoluteUri: true, Scheme: "http" or "https", Host.Length: > 0, UserInfo.Length: 0 }
        && url.OriginalString.Length <= 32768;

    public static Uri Parse(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && IsWeb(uri)
            ? uri : throw new ArgumentException(Tr.T("Paste an HTTP or HTTPS link without embedded credentials."));

    /// <summary>
    /// The web links in pasted or dropped text, in order and without repeats; other words are
    /// ignored (macOS URLBatch), so a copied sentence around a link still works.
    /// </summary>
    public static List<Uri> Extract(string? text)
    {
        var links = new List<Uri>();
        foreach (var word in (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = word.Trim('<', '>', '"', '\'', '(', ')', '[', ']', ',', ';');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var url) && IsWeb(url) && !links.Contains(url)) links.Add(url);
        }
        return links;
    }

    public static string FileName(Uri url) => Files.SafeName(Uri.UnescapeDataString(url.Segments.LastOrDefault() ?? ""));

    public static bool LooksLikeFile(Uri url) => Path.GetExtension(url.AbsolutePath).ToLowerInvariant() is
        ".zip" or ".pdf" or ".dmg" or ".pkg" or ".img" or ".iso" or ".gz" or ".tgz" or ".bz2" or ".xz" or ".7z" or ".rar"
        or ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".heic" or ".tiff" or ".bmp" or ".svg"
        or ".exe" or ".msi" or ".msix" or ".deb" or ".rpm" or ".apk" or ".app"
        or ".txt" or ".csv" or ".json" or ".xml" or ".epub" or ".mobi"
        or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx";

    public static bool LooksLikeMediaFile(Uri url) => Path.GetExtension(url.AbsolutePath).ToLowerInvariant() is
        ".mp4" or ".mkv" or ".webm" or ".mov" or ".m4v" or ".mp3" or ".m4a" or ".aac" or ".flac"
        or ".wav" or ".ogg" or ".opus" or ".avi" or ".wmv";
}

public static class Files
{
    public static string SafeName(string name)
    {
        // Apply the same Windows rules when running the tests on another OS.
        name = name.Trim('"').Replace('\\', '/').Split('/')[^1];
        // Format characters can disguise a name (U+202E reverses the extension), but the zero-width
        // joiner and non-joiner are part of Persian, Hindi and composed emoji, so those two stay.
        name = Regex.Replace(name, @"[<>:""/\\|?*\p{Cc}\p{Cf}-[‌‍]]", "_").Trim().TrimEnd(' ', '.');
        if (name.Length == 0) return "download";
        if (Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) name = "_" + name;
        if (name.Length > 160)
        {
            var ext = Path.GetExtension(name);
            if (ext.Length > 20) ext = "";
            int length = 160 - ext.Length;
            if (char.IsHighSurrogate(name[length - 1])) length--;
            name = name[..length].TrimEnd(' ', '.') + ext;
        }
        return name;
    }

    public static string Deliver(Download job, string source, string name)
    {
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)), Path.GetFullPath(job.Staging),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !File.Exists(source) || File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(Tr.T("The download did not produce an output file."));

        if (OperatingSystem.IsWindows()) MarkFromInternet(source);

        name = SafeName(name);
        for (int index = 0; ; index++)
        {
            string candidate = index == 0 ? name :
                $"{Path.GetFileNameWithoutExtension(name)} ({index}){Path.GetExtension(name)}";
            var target = Path.Combine(job.Folder, candidate);
            try
            {
                File.Move(source, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
        }
    }

    // The mark of the web is best effort, as in browsers: FAT and exFAT drives and many SMB shares
    // (Samba without streams_xattr behind a mapped drive letter) reject alternate data streams, and
    // the file must still be delivered there. Only call this on Windows, where ":" names a stream.
    internal static bool MarkFromInternet(string path)
    {
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    // Leaves either the previous or the new contents after a crash or power cut, never a truncated
    // or zero-filled file: the data reaches the disk before the rename that publishes it.
    public static void WriteDurably(string path, ReadOnlySpan<byte> contents)
    {
        string temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                   FileOptions.WriteThrough))
        {
            stream.Write(contents);
            stream.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
        {
            File.Move(temporary, path, overwrite: true);
            return;
        }
        const uint ReplaceExisting = 0x1, WriteThrough = 0x8;
        if (!MoveFileEx(temporary, path, ReplaceExisting | WriteThrough))
            throw new IOException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string replacement, uint flags);

    /// <summary>
    /// Keeps the bytes of a damaged queue.json or settings.json beside it as NAME.corrupt-STAMP.json
    /// before the next save replaces it. Returns the copy's path, or null when it could not be written.
    /// </summary>
    public static string? PreserveDamaged(string path, byte[] contents)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (int index = 0; index < 100; index++)
        {
            string copy = Path.Combine(folder,
                $"{Path.GetFileNameWithoutExtension(path)}.corrupt-{stamp}{(index == 0 ? "" : $"-{index}")}.json");
            try
            {
                using var stream = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
                return copy;
            }
            catch (IOException) when (File.Exists(copy)) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
        return null;
    }

    private const string TrashSuffix = ".downbender-removing";

    /// <summary>
    /// The single-file yt-dlp.exe (PyInstaller) unpacks about 31 MB into %TEMP%\_MEI… and removes it
    /// only when it exits by itself, so every pause, cancel or quit that kills it leaves one behind.
    /// Removes those folders on Windows; returns how many. Safe to call while downloads run.
    /// </summary>
    public static int RemoveOrphanedExtractions() =>
        OperatingSystem.IsWindows() ? RemoveOrphanedExtractions(Path.GetTempPath(), TimeSpan.FromHours(1)) : 0;

    // A folder qualifies only if it is yt-dlp's (yt_dlp_ejs beside PyInstaller's base_library.zip)
    // and is not brand new. Windows refuses to rename a folder while any process has a file in it
    // open, and a running yt-dlp keeps its DLLs loaded from there, so a successful rename proves the
    // folder is orphaned before anything inside it is deleted.
    internal static int RemoveOrphanedExtractions(string temp, TimeSpan minimumAge)
    {
        DirectoryInfo[] folders;
        try { folders = new DirectoryInfo(temp).GetDirectories("_MEI*"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
        int removed = 0;
        foreach (var folder in folders)
        {
            try
            {
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (folder.Name.EndsWith(TrashSuffix, StringComparison.Ordinal))
                {
                    Directory.Delete(folder.FullName, recursive: true); // Left by an interrupted removal.
                    continue;
                }
                if (!Regex.IsMatch(folder.Name, "^_MEI[0-9A-Fa-f]+$")
                    || DateTime.UtcNow - folder.LastWriteTimeUtc < minimumAge
                    || !Directory.Exists(Path.Combine(folder.FullName, "yt_dlp_ejs"))
                    || !File.Exists(Path.Combine(folder.FullName, "base_library.zip")))
                    continue;
                string trash = folder.FullName + TrashSuffix;
                Directory.Move(folder.FullName, trash);
                Directory.Delete(trash, recursive: true);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}

public sealed class TransferEngine(DirectClient direct, MediaClient media) : ITransfer
{
    public Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
        => Task.Run(async () =>
        {
            var directory = Directory.CreateDirectory(job.Staging);
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(Tr.T("The temporary directory cannot be a link."));
            string path = job.Format.Kind == Output.File
                ? await direct.DownloadAsync(job, progress, token)
                : await media.DownloadAsync(job, progress, token);
            Discard(job);
            return path;
        }, token);

    public void Discard(Download job)
    {
        try
        {
            if (Directory.Exists(job.Staging) && !File.GetAttributes(job.Staging).HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(job.Staging, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
