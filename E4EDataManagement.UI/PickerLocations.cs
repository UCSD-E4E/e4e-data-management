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
    /// The first candidate that is an existing, fully qualified local directory; otherwise the
    /// user's home folder.
    /// </summary>
    public static string ResolveStartDirectory(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            var path = candidate.Trim().Trim('"').Trim();
            if (path.Length > 0 && Path.IsPathFullyQualified(path) && Directory.Exists(path))
                return path;
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// The folder to remember after the user picks <paramref name="localPath"/>: the folder a file
    /// is in, or a folder's parent, so the picker reopens beside what was picked.  Null when there
    /// is no local path (e.g. a phone reached over MTP), so such picks are never remembered.
    /// </summary>
    public static string? FolderToRemember(string? localPath, bool isFolder)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !Path.IsPathFullyQualified(localPath))
            return null;
        var path = isFolder ? Path.TrimEndingDirectorySeparator(localPath) : localPath;
        var parent = Path.GetDirectoryName(path);
        // A picked drive or filesystem root has no parent: remember the root itself.
        var folder = string.IsNullOrEmpty(parent) ? (isFolder ? localPath : null) : parent;
        return string.IsNullOrEmpty(folder) ? null : folder;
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
