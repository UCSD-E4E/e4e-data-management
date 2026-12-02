using Avalonia.Controls;
using Avalonia.Platform.Storage;
using E4EDataManagement.UI.ViewModels;

namespace E4EDataManagement.UI.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel Vm => (MainWindowViewModel)DataContext!;

    public MainWindow()
    {
        InitializeComponent();

        // Double-click a dataset or mission to make it active.
        this.FindControl<ListBox>("DatasetList")!.DoubleTapped += (_, _) =>
        {
            if (Vm.ActivateDatasetCommand.CanExecute(Vm.SelectedDataset))
                Vm.ActivateDatasetCommand.Execute(Vm.SelectedDataset);
        };
        this.FindControl<DataGrid>("MissionGrid")!.DoubleTapped += (_, _) =>
        {
            if (Vm.ActivateMissionCommand.CanExecute(Vm.SelectedMission))
                Vm.ActivateMissionCommand.Execute(Vm.SelectedMission);
        };

        this.FindControl<Button>("NewDatasetButton")!.Click += async (_, _) =>
        {
            var dialog = new CreateDatasetDialog();
            var result = await dialog.ShowDialog<CreateDatasetViewModel?>(this);
            if (result is not null)
                await Vm.ExecuteCreateDatasetAsync(
                    result.Date, result.Project, result.Location, result.Directory);
        };

        this.FindControl<Button>("NewMissionButton")!.Click += async (_, _) =>
        {
            var dialog = new CreateMissionDialog();
            var result = await dialog.ShowDialog<CreateMissionViewModel?>(this);
            if (result is not null)
                await Vm.ExecuteCreateMissionAsync(
                    result.Timestamp, result.Device, result.Country, result.Region,
                    result.Site, result.MissionName, result.Notes);
        };

        this.FindControl<Button>("AddFilesButton")!.Click += async (_, _) =>
        {
            var dialog = new AddFilesDialog { StartFolder = Vm.StagingSourcePath };
            var result = await dialog.ShowDialog<AddFilesViewModel?>(this);
            if (dialog.LastFolder is not null)
                Vm.RememberStagingSource(dialog.LastFolder);
            if (result is not null)
                await Vm.ExecuteAddFilesAsync(
                    result.Files,
                    result.IsReadme,
                    string.IsNullOrWhiteSpace(result.Destination) ? null : result.Destination);
        };

        this.FindControl<Button>("BrowsePushButton")!.Click += async (_, _) =>
        {
            var folders = await PickFoldersAsync(
                "Select push destination folder", allowMultiple: false, Vm.PushPath);
            if (folders.Count > 0)
                Vm.PushPath = folders[0];
        };

        this.FindControl<Button>("BrowseDuplicateButton")!.Click += async (_, _) =>
        {
            var folders = await PickFoldersAsync(
                "Add duplicate destination folder(s)", allowMultiple: true,
                MainWindowViewModel.ParseDestinations(Vm.DuplicatePaths).LastOrDefault());
            if (folders.Count > 0)
                Vm.AddDuplicateDestinations(folders);
        };
    }

    private async Task<List<string>> PickFoldersAsync(string title, bool allowMultiple, string? startFolder)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            SuggestedStartLocation = await PickerLocations.StartFolderAsync(StorageProvider, startFolder)
        });
        return folders
            .Select(f => f.TryGetLocalPath() ?? f.Path.LocalPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();
    }
}
