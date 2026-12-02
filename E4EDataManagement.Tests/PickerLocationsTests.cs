using E4EDataManagement.UI;
using Xunit;

namespace E4EDataManagement.Tests;

public class PickerLocationsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "e4edm-picker-" + Guid.NewGuid().ToString("N"));

    public PickerLocationsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    // The fixtures live under the temp folder, which is itself a transient root.
    private static readonly string[] NoTransient = Array.Empty<string>();

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [Fact]
    public void ResolveStartDirectory_NoCandidates_IsHome()
    {
        Assert.Equal(Home, PickerLocations.ResolveStartDirectory());
        Assert.Equal(Home, PickerLocations.ResolveStartDirectory(null, "", "  "));
    }

    [Fact]
    public void ResolveStartDirectory_SkipsMissingAndRelative_TakesFirstExisting()
    {
        var missing = Path.Combine(_dir, "unplugged-phone");
        var result = PickerLocations.ResolveStartDirectoryExcluding(NoTransient, missing, "relative/dir", $"\"{_dir}\"");
        Assert.Equal(_dir, result);
    }

    [Fact]
    public void ResolveStartDirectory_SkipsSavedCacheFolder()
    {
        // An older build saved Windows' INetCache copy folder as the staging folder.
        var cache = Path.Combine(_dir, "INetCache");
        var saved = Path.Combine(cache, "IE", "Q1L5GS9R");
        var local = Path.Combine(_dir, "RTC360");
        Directory.CreateDirectory(saved);
        Directory.CreateDirectory(local);
        Assert.Equal(local, PickerLocations.ResolveStartDirectoryExcluding(new[] { cache }, saved, local));
        Assert.Equal(Home, PickerLocations.ResolveStartDirectoryExcluding(new[] { cache }, saved));
    }

    [Fact]
    public void ResolveStartDirectory_OnlyMissing_IsHome()
    {
        Assert.Equal(Home, PickerLocations.ResolveStartDirectory(Path.Combine(_dir, "gone")));
    }

    [Fact]
    public void FolderToRemember_File_IsItsFolder()
    {
        var file = Path.Combine(_dir, "job.fafx");
        Assert.Equal(_dir, PickerLocations.FolderToRemember(file, isFolder: false, NoTransient));
    }

    [Fact]
    public void FolderToRemember_Folder_IsItsParent_EvenWithTrailingSeparator()
    {
        var folder = Path.Combine(_dir, "RTC360Job") + Path.DirectorySeparatorChar;
        Assert.Equal(_dir, PickerLocations.FolderToRemember(folder, isFolder: true, NoTransient));
    }

    [Fact]
    public void FolderToRemember_RootFolder_IsTheRoot()
    {
        var root = Path.GetPathRoot(_dir)!;
        Assert.Equal(root, PickerLocations.FolderToRemember(root, isFolder: true, NoTransient));
    }

    [Fact]
    public void FolderToRemember_TemporaryCopy_IsNull()
    {
        // Windows hands over a file picked on a phone as a copy in INetCache.
        var cache = Path.Combine(_dir, "INetCache");
        var copy = Path.Combine(cache, "IE", "Q1L5GS9R", "job.fafx");
        Assert.Null(PickerLocations.FolderToRemember(copy, isFolder: false, new[] { cache }));
    }

    [Fact]
    public void FolderToRemember_SiblingOfTransientRoot_IsRemembered()
    {
        var cache = Path.Combine(_dir, "INetCache");
        var file = Path.Combine(_dir, "INetCacheNot", "job.fafx");
        Assert.Equal(Path.Combine(_dir, "INetCacheNot"),
            PickerLocations.FolderToRemember(file, isFolder: false, new[] { cache }));
    }

    [Fact]
    public void FolderToRemember_UnderSystemTemp_IsNull()
    {
        var file = Path.Combine(Path.GetTempPath(), "e4edm-copy", "job.csv");
        Assert.Null(PickerLocations.FolderToRemember(file, isFolder: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/file.csv")]
    public void FolderToRemember_NoLocalPath_IsNull(string? path)
    {
        Assert.Null(PickerLocations.FolderToRemember(path, isFolder: false));
    }
}
