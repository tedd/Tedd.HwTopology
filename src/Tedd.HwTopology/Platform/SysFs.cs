namespace Tedd.HwTopology.Platform;

/// <summary>
/// Read access to the Linux sysfs tree. The abstraction lets tests supply a recorded tree from a different machine.
/// </summary>
internal abstract class SysFs
{
    /// <summary>The sysfs of this machine.</summary>
    internal static readonly SysFs Real = new RealSysFs();

    /// <summary>Returns the trimmed text of a file, or null when the file is missing or not readable.</summary>
    internal abstract string? ReadText(string path);

    /// <summary>Returns the names (not the full paths) of the directories in a directory. Empty when the directory is missing.</summary>
    internal abstract IEnumerable<string> ListDirectories(string path);

    internal int? ReadInt(string path) =>
        int.TryParse(ReadText(path), System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out int value) ? value : null;

    private sealed class RealSysFs : SysFs
    {
        internal override string? ReadText(string path)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        internal override IEnumerable<string> ListDirectories(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return [];
                return Directory.GetDirectories(path).Select(static d => Path.GetFileName(d)!).ToArray();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return [];
            }
        }
    }
}

/// <summary>A sysfs tree held in memory. Keys are absolute file paths.</summary>
internal sealed class InMemorySysFs : SysFs
{
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    internal InMemorySysFs Add(string path, string content)
    {
        _files[path] = content;
        return this;
    }

    internal override string? ReadText(string path) => _files.TryGetValue(path, out string? text) ? text.Trim() : null;

    internal override IEnumerable<string> ListDirectories(string path)
    {
        string prefix = path.TrimEnd('/') + "/";
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in _files.Keys)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int slash = file.IndexOf('/', prefix.Length);
            if (slash > 0) names.Add(file[prefix.Length..slash]);
        }
        return names;
    }
}
