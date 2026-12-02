using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace E4EDataManagement.UI.ViewModels;

public partial class AddFilesViewModel : ViewModelBase
{
    public ObservableCollection<string> Files { get; } = new();

    [ObservableProperty]
    private bool _isReadme = false;

    [ObservableProperty]
    private string _destination = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemove))]
    private string? _selectedFile;

    public bool CanConfirm => Files.Count > 0;

    public bool CanRemove => SelectedFile != null;

    [RelayCommand]
    private void RemoveSelected()
    {
        if (SelectedFile is not null)
        {
            Files.Remove(SelectedFile);
            OnPropertyChanged(nameof(CanConfirm));
        }
    }

    public void AddFile(string path) => AddEntry(path);

    /// <summary>
    /// Add a folder.  The core stages every file under it recursively, keeping the
    /// subfolder layout relative to the folder (the folder's own name is not kept;
    /// use <see cref="Destination"/> to place the contents in a subfolder).
    /// The entry is shown with a trailing separator so it reads as a folder.
    /// </summary>
    public void AddFolder(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        // A drive or filesystem root ("/", "C:\") cannot be trimmed further.
        if (trimmed.Length == 0)
            trimmed = path;
        AddEntry(trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar)
            ? trimmed
            : trimmed + Path.DirectorySeparatorChar);
    }

    private void AddEntry(string path)
    {
        if (!Files.Contains(path))
        {
            Files.Add(path);
            OnPropertyChanged(nameof(CanConfirm));
        }
    }
}
