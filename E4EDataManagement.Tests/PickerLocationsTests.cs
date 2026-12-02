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
        var result = PickerLocations.ResolveStartDirectory(missing, "relative/dir", $"\"{_dir}\"");
        Assert.Equal(_dir, result);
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
        Assert.Equal(_dir, PickerLocations.FolderToRemember(file, isFolder: false));
    }

    [Fact]
    public void FolderToRemember_Folder_IsItsParent_EvenWithTrailingSeparator()
    {
        var folder = Path.Combine(_dir, "RTC360Job") + Path.DirectorySeparatorChar;
        Assert.Equal(_dir, PickerLocations.FolderToRemember(folder, isFolder: true));
    }

    [Fact]
    public void FolderToRemember_RootFolder_IsTheRoot()
    {
        var root = Path.GetPathRoot(_dir)!;
        Assert.Equal(root, PickerLocations.FolderToRemember(root, isFolder: true));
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
