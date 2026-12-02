using Avalonia.Platform.Storage;

namespace E4EDataManagement.UI;

/// <summary>
/// Chooses where file and folder pickers open.
/// <para>
/// Every picker is given a start folder that exists.  Without one, Windows reopens the last
/// folder the app used, which may be a phone or a drive that has since been unplugged; the
/// dialog then shows "Location is not available" (behind an empty picker) instead of opening.
/// </para>
/// </summary>
public static class PickerLocations
{
    /// <summary>
    /// The first candidate that is an existing, fully qualified local directory outside the
    /// temporary folders (see <see cref="TransientRoots"/>); otherwise the user's home folder.
    /// Temporary folders are skipped here too, not only when remembering, so a cache folder
    /// saved by an older build is not reopened.
    /// </summary>
    public static string ResolveStartDirectory(params string?[] candidates) =>
        ResolveStartDirectoryExcluding(TransientRoots(), candidates);

    /// <summary><see cref="ResolveStartDirectory(string?[])"/> with the temporary roots given.</summary>
    public static string ResolveStartDirectoryExcluding(IEnumerable<string> transientRoots, params string?[] candidates)
    {
        var roots = transientRoots.ToList();
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            var path = candidate.Trim().Trim('"').Trim();
            if (path.Length > 0 && Path.IsPathFullyQualified(path) && Directory.Exists(path)
                && !roots.Any(root => IsUnder(path, root)))
                return path;
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// The folder to remember after the user picks <paramref name="localPath"/>: the folder a file
    /// is in, or a folder's parent, so the picker reopens beside what was picked.  Null when there
    /// is no local path, or the path is a temporary copy: Windows hands over a file picked on a
    /// phone (MTP) as a copy under INetCache, which must not become the place pickers open.
    /// </summary>
    public static string? FolderToRemember(string? localPath, bool isFolder) =>
        FolderToRemember(localPath, isFolder, TransientRoots());

    /// <summary><see cref="FolderToRemember(string?, bool)"/> with the temporary roots given.</summary>
    public static string? FolderToRemember(string? localPath, bool isFolder, IEnumerable<string> transientRoots)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !Path.IsPathFullyQualified(localPath)
            || transientRoots.Any(root => IsUnder(localPath, root)))
            return null;
        var path = isFolder ? Path.TrimEndingDirectorySeparator(localPath) : localPath;
        var parent = Path.GetDirectoryName(path);
        // A picked drive or filesystem root has no parent: remember the root itself.
        var folder = string.IsNullOrEmpty(parent) ? (isFolder ? localPath : null) : parent;
        return string.IsNullOrEmpty(folder) ? null : folder;
    }

    /// <summary>Folders that only ever hold temporary copies: the temp folder and the Internet cache.</summary>
    public static IReadOnlyList<string> TransientRoots() =>
        new[]
        {
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.InternetCache),
        }.Where(p => !string.IsNullOrEmpty(p)).ToList();

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or inside it.</summary>
    public static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(root))
            return false;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return p.Equals(r, comparison)
               || p.StartsWith(r + Path.DirectorySeparatorChar, comparison)
               || p.StartsWith(r + Path.AltDirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// Resolves <paramref name="candidates"/> (see <see cref="ResolveStartDirectory"/>) to a
    /// folder for <c>SuggestedStartLocation</c>; null if the platform can't open it.
    /// </summary>
    public static async Task<IStorageFolder?> StartFolderAsync(
        IStorageProvider storageProvider, params string?[] candidates)
    {
        try
        {
            return await storageProvider.TryGetFolderFromPathAsync(ResolveStartDirectory(candidates));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            return null;
        }
    }
}
