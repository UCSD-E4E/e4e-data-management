using Avalonia.Controls;
using Avalonia.Platform.Storage;
using E4EDataManagement.UI.ViewModels;

namespace E4EDataManagement.UI.Views;

public partial class AddFilesDialog : Window
{
    /// <summary>Folder the pickers open in (falls back to the home folder if it is gone).</summary>
    public string? StartFolder { get; set; }

    /// <summary>Folder to open in next time, set after a local pick; null if nothing local was picked.</summary>
    public string? LastFolder { get; private set; }

    public AddFilesDialog()
    {
        InitializeComponent();
        DataContext = new AddFilesViewModel();

        this.FindControl<Button>("CancelButton")!.Click += (_, _) => Close(null);
        this.FindControl<Button>("OkButton")!.Click += (_, _) => Close((AddFilesViewModel)DataContext!);
        this.FindControl<Button>("AddFilesButton")!.Click += AddFilesButton_Click;
        this.FindControl<Button>("AddFolderButton")!.Click += AddFolderButton_Click;
    }

    private async void AddFilesButton_Click(object? sender, System.EventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select files to add",
            AllowMultiple = true,
            SuggestedStartLocation = await PickerLocations.StartFolderAsync(StorageProvider, LastFolder, StartFolder)
        });

        if (DataContext is AddFilesViewModel vm)
        {
            foreach (var file in files)
            {
                var local = file.TryGetLocalPath();
                vm.AddFile(local ?? file.Path.LocalPath);
                LastFolder = PickerLocations.FolderToRemember(local, isFolder: false) ?? LastFolder;
            }
        }
    }

    private async void AddFolderButton_Click(object? sender, System.EventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select folders to add",
            AllowMultiple = true,
            SuggestedStartLocation = await PickerLocations.StartFolderAsync(StorageProvider, LastFolder, StartFolder)
        });

        if (DataContext is AddFilesViewModel vm)
        {
            foreach (var folder in folders)
            {
                var local = folder.TryGetLocalPath();
                var path = local ?? folder.Path.LocalPath;
                if (!string.IsNullOrEmpty(path))
                    vm.AddFolder(path);
                LastFolder = PickerLocations.FolderToRemember(local, isFolder: true) ?? LastFolder;
            }
        }
    }
}
