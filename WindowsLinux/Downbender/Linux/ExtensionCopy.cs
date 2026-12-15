using System.Security.Cryptography;
using System.Text;

namespace Downbender;

/// <summary>
/// The browser loads the extension unpacked from a folder it remembers. Inside an AppImage the
/// app's own folder is a mount that changes on every start, so Downbender keeps a copy in its data
/// folder and refreshes it in place, at the same path, when an update brings a different extension.
/// </summary>
internal static class ExtensionCopy
{
    private const string Stamp = ".downbender-source";

    public static string Ensure(string bundled, string target)
    {
        string fresh = target + ".new";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, recursive: true);
        if (!File.Exists(Path.Combine(bundled, "manifest.json"))) return target;
        string fingerprint = Fingerprint(bundled);
        string stamp = Path.Combine(target, Stamp);
        if (File.Exists(stamp) && File.ReadAllText(stamp) == fingerprint) return target;

        Copy(bundled, fresh);
        File.WriteAllText(Path.Combine(fresh, Stamp), fingerprint);
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        Directory.Move(fresh, target);
        return target;
    }

    // Every file's relative path and contents, in a stable order.
    private static string Fingerprint(string folder)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                     .Select(f => Path.GetRelativePath(folder, f)).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(file.Replace('\\', '/') + "\0"));
            hash.AppendData(File.ReadAllBytes(Path.Combine(folder, file)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string folder in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, folder)));
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }
}
