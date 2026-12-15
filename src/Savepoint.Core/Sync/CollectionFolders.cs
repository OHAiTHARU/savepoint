namespace Savepoint.Core.Sync;

/// <summary>Finding the game folders inside a collection's root.</summary>
public static class CollectionFolders
{
    /// <summary>Immediate subfolders of <paramref name="root"/> that can be games: not hidden,
    /// system or dot-folders, not symlinks/junctions, and with names the server accepts.</summary>
    public static IReadOnlyList<string> List(string root)
    {
        if (!Directory.Exists(root)) return Array.Empty<string>();
        var names = new List<string>();
        IEnumerable<DirectoryInfo> dirs;
        try
        {
            dirs = new DirectoryInfo(root).EnumerateDirectories("*", new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
        foreach (var d in dirs)
        {
            // Dot-folders (.git, Syncthing's .stfolder, …) are never games, hidden or not.
            if (IsUsableName(d.Name) && !d.Name.StartsWith('.')) names.Add(d.Name);
        }
        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    /// <summary>Folder names the server accepts (no path separators or reserved characters,
    /// no leading/trailing spaces, no trailing dot, not "." or "..").</summary>
    public static bool IsUsableName(string name) =>
        name.Length is > 0 and <= 255
        && name == name.Trim()
        && !name.EndsWith('.')
        && name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0
        && !name.Any(char.IsControl);

    /// <summary>Local folders with no game yet. Case-insensitive, like Windows.</summary>
    public static IReadOnlyList<string> FindNew(IEnumerable<string> localFolders, IEnumerable<string> knownFolders)
    {
        var known = new HashSet<string>(knownFolders, StringComparer.OrdinalIgnoreCase);
        return localFolders.Where(f => !known.Contains(f)).ToList();
    }
}
