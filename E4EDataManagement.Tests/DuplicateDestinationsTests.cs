using E4EDataManagement.UI;
using E4EDataManagement.UI.ViewModels;
using Xunit;

namespace E4EDataManagement.Tests;

public class DuplicateDestinationsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ;  ; ")]
    public void ParseDestinations_Blank_IsEmpty(string? text)
    {
        Assert.Empty(MainWindowViewModel.ParseDestinations(text));
    }

    [Fact]
    public void ParseDestinations_SplitsOnSemicolonsAndNewlines_TrimsAndUnquotes()
    {
        var result = MainWindowViewModel.ParseDestinations(" E:\\ ;\"F:\\Backups\"\r\n/mnt/ssd ");
        Assert.Equal(new[] { "E:\\", "F:\\Backups", "/mnt/ssd" }, result);
    }

    [Fact]
    public void ParseDestinations_DropsRepeats_CaseInsensitively_KeepingFirst()
    {
        var result = MainWindowViewModel.ParseDestinations("E:\\; e:\\; F:\\");
        Assert.Equal(new[] { "E:\\", "F:\\" }, result);
    }

    [Fact]
    public void ParseDestinations_KeepsNonAsciiPaths()
    {
        var result = MainWindowViewModel.ParseDestinations("D:\\Caño Amarillo");
        Assert.Equal(new[] { "D:\\Caño Amarillo" }, result);
    }

    [Fact]
    public void MergeDestinations_AppendsNewAndSkipsExisting()
    {
        var merged = MainWindowViewModel.MergeDestinations("E:\\", new[] { "F:\\", "E:\\" });
        Assert.Equal("E:\\; F:\\", merged);
    }

    [Fact]
    public void MergeDestinations_IntoEmpty()
    {
        Assert.Equal("G:\\", MainWindowViewModel.MergeDestinations("", new[] { "G:\\" }));
    }
}

public class GuiSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "e4edm-gui-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        var s = GuiSettings.Load(Path.Combine(_dir, GuiSettings.FileName));
        Assert.Equal(string.Empty, s.PushPath);
        Assert.Equal(string.Empty, s.DuplicatePaths);
    }

    [Fact]
    public void SaveThenLoad_RoundTrips_AndCreatesDirectory()
    {
        var path = Path.Combine(_dir, "nested", GuiSettings.FileName);
        var s = new GuiSettings
        {
            PushPath = "\\\\nas\\deployments", DuplicatePaths = "E:\\; F:\\", StagingSourcePath = "D:\\DCIM"
        };
        Assert.True(s.TrySave(path));

        var loaded = GuiSettings.Load(path);
        Assert.Equal("\\\\nas\\deployments", loaded.PushPath);
        Assert.Equal("E:\\; F:\\", loaded.DuplicatePaths);
        Assert.Equal("D:\\DCIM", loaded.StagingSourcePath);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Load_CorruptFile_ReturnsDefaults()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, GuiSettings.FileName);
        File.WriteAllText(path, "{ not json");
        var s = GuiSettings.Load(path);
        Assert.Equal(string.Empty, s.DuplicatePaths);
    }
}
