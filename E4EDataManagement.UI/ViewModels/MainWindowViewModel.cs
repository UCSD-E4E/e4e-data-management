using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using E4EDataManagement.Native;

namespace E4EDataManagement.UI.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly DataManager _dm;
    private readonly string _settingsPath;
    private readonly GuiSettings _settings;

    [ObservableProperty] private ObservableCollection<DatasetViewModel> _datasets = new();
    [ObservableProperty] private DatasetViewModel? _selectedDataset;

    /// <summary>The mission selected in the missions table of <see cref="SelectedDataset"/>.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ActivateMissionCommand))]
    private MissionViewModel? _selectedMission;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private string _validationOutput = string.Empty;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PushCommand))]
    private string _pushPath = string.Empty;

    /// <summary>Duplicate destination roots (drives or folders), separated by ';'.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DuplicateCommand))]
    private string _duplicatePaths = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PushCommand))]
    [NotifyCanExecuteChangedFor(nameof(DuplicateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ValidateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    [NotifyCanExecuteChangedFor(nameof(PruneCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearStagedCommand))]
    [NotifyCanExecuteChangedFor(nameof(ActivateDatasetCommand))]
    [NotifyCanExecuteChangedFor(nameof(ActivateMissionCommand))]
    [NotifyPropertyChangedFor(nameof(CanCreateDataset))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(CanCreateMission))]
    [NotifyPropertyChangedFor(nameof(CanStageData))]
    private bool _isOperationRunning;
    /// <summary>A push is running: its destination is locked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditPushPath))]
    private bool _isPushing;

    /// <summary>A duplicate is running: its destinations are locked.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditDuplicatePaths))]
    private bool _isDuplicating;

    /// <summary>A push or duplicate is running, so Cancel applies.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isCancellable;

    /// <summary>Cancel was clicked for the running push or duplicate.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _cancelRequested;

    /// <summary>
    /// Files push and duplicate copy at once per destination (0 = one per CPU core).  Decimal
    /// for the NumericUpDown; stored as an int.
    /// </summary>
    [ObservableProperty] private decimal? _copyJobs;

    [ObservableProperty] private double _operationProgress;
    [ObservableProperty] private string _progressText = string.Empty;

    public MainWindowViewModel()
    {
        var configDir = DataManager.DefaultConfigDir();
        Directory.CreateDirectory(configDir);

        try
        {
            _dm = new DataManager(configDir);
        }
        catch (E4EException ex)
        {
            // Surface the error in the status bar; _dm will remain uninitialized.
            // We throw here so the app can report the problem at startup.
            throw new InvalidOperationException($"Failed to initialize DataManager: {ex.Message}", ex);
        }

        _settingsPath = Path.Combine(configDir, GuiSettings.FileName);
        _settings = GuiSettings.Load(_settingsPath);
        _pushPath = _settings.PushPath;
        _duplicatePaths = _settings.DuplicatePaths;
        _copyJobs = Math.Max(0, _settings.CopyJobs);
        DataManager.SetCopyJobs(_settings.CopyJobs);

        RefreshCommand.Execute(null);
    }

    // ── Destination helpers ──────────────────────────────────────────────────

    /// <summary>
    /// Splits a destination list ("E:\; F:\", one per line, or a mix) into trimmed, unquoted,
    /// de-duplicated entries, keeping their order.
    /// </summary>
    public static IReadOnlyList<string> ParseDestinations(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var part in text.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = part.Trim().Trim('"').Trim();
            if (entry.Length > 0 && seen.Add(entry))
                result.Add(entry);
        }
        return result;
    }

    /// <summary>Appends <paramref name="added"/> to an existing destination list, skipping repeats.</summary>
    public static string MergeDestinations(string? existing, IEnumerable<string> added) =>
        string.Join("; ", ParseDestinations(string.Join(";", ParseDestinations(existing).Concat(added))));

    /// <summary>Adds folders (e.g. from a folder picker) to <see cref="DuplicatePaths"/>.</summary>
    public void AddDuplicateDestinations(IEnumerable<string> folders) =>
        DuplicatePaths = MergeDestinations(DuplicatePaths, folders);

    /// <summary>No operation is running.</summary>
    public bool IsIdle => !IsOperationRunning;

    partial void OnCopyJobsChanged(decimal? value)
    {
        var jobs = (int)Math.Clamp(value ?? 0, 0, 64);
        DataManager.SetCopyJobs(jobs);
        if (_settings.CopyJobs == jobs)
            return;
        // Saved on its own: SaveSettings would also store an unconfirmed edit of PushPath.
        _settings.CopyJobs = jobs;
        _settings.TrySave(_settingsPath);
    }

    private bool CanCancel() => IsCancellable && !CancelRequested;

    /// <summary>Cancel the running push or duplicate.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        CancelRequested = true;
        ProgressText = "Cancelling… (copies in progress stop at their next chunk)";
        DataManager.CancelCopy();
    }

    /// <summary>Where the staging pickers open: the folder data was last staged from.</summary>
    public string StagingSourcePath => _settings.StagingSourcePath;

    /// <summary>Remembers <paramref name="folder"/> as the staging pickers' start folder.</summary>
    public void RememberStagingSource(string folder)
    {
        if (_settings.StagingSourcePath == folder)
            return;
        // Saved on its own: SaveSettings would also store an unconfirmed edit of PushPath.
        _settings.StagingSourcePath = folder;
        _settings.TrySave(_settingsPath);
    }

    private void SaveSettings()
    {
        _settings.PushPath = PushPath.Trim();
        _settings.DuplicatePaths = string.Join("; ", ParseDestinations(DuplicatePaths));
        _settings.TrySave(_settingsPath);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a background thread while driving the progress bar.
    /// <paramref name="work"/> receives a <c>(current, total)</c> progress callback.
    /// </summary>
    private async Task<T> RunWithProgressAsync<T>(string verb, Func<Action<ulong, ulong>, T> work)
    {
        IsOperationRunning = true;
        OperationProgress = 0;
        ProgressText = $"{verb}…";
        var sw = Stopwatch.StartNew();
        try
        {
            return await Task.Run(() => work((current, total) =>
            {
                var elapsed = sw.Elapsed.TotalSeconds;
                var eta = total > 0 && current > 0
                    ? TimeSpan.FromSeconds(elapsed / current * (total - current))
                    : (TimeSpan?)null;
                var etaStr = eta.HasValue ? $"  ETA {eta.Value:hh\\:mm\\:ss}" : string.Empty;
                Dispatcher.UIThread.Post(() =>
                {
                    OperationProgress = total > 0 ? (double)current / total * 100 : 0;
                    ProgressText = $"{verb}… {current}/{total}{etaStr}";
                });
            }));
        }
        finally
        {
            IsOperationRunning = false;
            OperationProgress = 0;
            ProgressText = string.Empty;
        }
    }

    // ── Derived state ────────────────────────────────────────────────────────

    /// <summary>True when there is a dataset currently marked active by the data manager.</summary>
    public bool HasActiveDataset => Datasets.Any(d => d.IsActive);

    /// <summary>True when the active dataset has an active mission.</summary>
    public bool HasActiveMission => Datasets.FirstOrDefault(d => d.IsActive)?.ActiveMission != null;

    // A commit, push, duplicate or validate reads the dataset in the background; creating a
    // dataset or mission, staging or pruning meanwhile would change it underneath that copy.

    /// <summary>The push destination can be changed: no push is running.</summary>
    public bool CanEditPushPath => !IsPushing;

    /// <summary>The duplicate destinations can be changed: no duplicate is running.</summary>
    public bool CanEditDuplicatePaths => !IsDuplicating;

    /// <summary>New Dataset is allowed: no operation is running.</summary>
    public bool CanCreateDataset => !IsOperationRunning;

    /// <summary>New Mission is allowed: a dataset is active and no operation is running.</summary>
    public bool CanCreateMission => HasActiveDataset && !IsOperationRunning;

    /// <summary>Stage Data is allowed: a mission is active and no operation is running.</summary>
    public bool CanStageData => HasActiveMission && !IsOperationRunning;

    // ── Commands ─────────────────────────────────────────────────────────────

    /// <summary>Reload the dataset list and status from the native layer.</summary>
    [RelayCommand]
    private void Refresh()
    {
        try
        {
            var infos = _dm.ListDatasets();
            var activeName = _dm.ActiveDataset()?.Name;

            // Update or add dataset view-models
            foreach (var info in infos)
            {
                var isActive = info.Name == activeName;
                var existing = Datasets.FirstOrDefault(d => d.Name == info.Name);
                if (existing != null)
                {
                    existing.Update(info, isActive);
                }
                else
                {
                    Datasets.Add(new DatasetViewModel(info, isActive));
                }
            }

            // Remove datasets that no longer exist
            var toRemove = Datasets
                .Where(d => !infos.Any(i => i.Name == d.Name))
                .ToList();
            foreach (var d in toRemove)
                Datasets.Remove(d);

            // Keep SelectedDataset pointing at the active dataset by default
            if (SelectedDataset == null || !Datasets.Contains(SelectedDataset))
                SelectedDataset = Datasets.FirstOrDefault(d => d.IsActive) ?? Datasets.FirstOrDefault();

            StatusText = _dm.Status();

            OnPropertyChanged(nameof(HasActiveDataset));
            OnPropertyChanged(nameof(HasActiveMission));
            // The active dataset may have changed: Push follows IsActiveDatasetValidated.
            OnPropertyChanged(nameof(IsActiveDatasetValidated));
            PushCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanCreateMission));
            OnPropertyChanged(nameof(CanStageData));
            CommitCommand.NotifyCanExecuteChanged();
            ClearStagedCommand.NotifyCanExecuteChanged();
            // Which dataset and mission are active may have changed (New Dataset, New Mission,
            // the CLI): Set Active depends on that, not only on the selection.
            ActivateDatasetCommand.NotifyCanExecuteChanged();
            ActivateMissionCommand.NotifyCanExecuteChanged();
        }
        catch (E4EException ex)
        {
            StatusText = $"Error refreshing: {ex.Message}";
        }
    }

    private bool CanCommitAsync() => HasActiveDataset && !IsOperationRunning;

    /// <summary>
    /// Commit everything staged in the active dataset (mission files and README): copy into
    /// the dataset and verify each file's hash.  Failed files stay staged for a retry.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCommitAsync))]
    private async Task CommitAsync()
    {
        StatusText = "Committing staged files…";
        InvalidateValidation();
        try
        {
            var summary = await RunWithProgressAsync("Committing", progress => _dm.CommitAll(progress));
            StatusText = summary.MissionFiles + summary.DatasetFiles == 0
                ? "Nothing staged to commit."
                : $"Committed {summary.MissionFiles} mission file(s) and {summary.DatasetFiles} dataset file(s).";
        }
        catch (E4EException ex)
        {
            StatusText = $"Commit failed (files not committed are still staged; fix the problem and commit again): {ex.Message}";
        }
        Refresh();
    }

    /// <summary>
    /// The dataset that last passed Validate with nothing changed since; null if none.  Push needs
    /// it to be the active dataset.  Held in memory only, so a restarted app validates again.
    /// </summary>
    private string? _validatedDataset;

    private string? ActiveDatasetName => Datasets.FirstOrDefault(d => d.IsActive)?.Name;

    /// <summary>True when the active dataset passed Validate and has not changed since.</summary>
    public bool IsActiveDatasetValidated =>
        _validatedDataset is not null && _validatedDataset == ActiveDatasetName;

    private void SetValidatedDataset(string? name)
    {
        _validatedDataset = name;
        OnPropertyChanged(nameof(IsActiveDatasetValidated));
        PushCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Something may have changed the dataset: Push needs a new Validate.</summary>
    private void InvalidateValidation() => SetValidatedDataset(null);

    private bool CanPushAsync() =>
        !string.IsNullOrWhiteSpace(PushPath) && !IsOperationRunning && IsActiveDatasetValidated;

    /// <summary>Push the active dataset to <see cref="PushPath"/>.</summary>
    [RelayCommand(CanExecute = nameof(CanPushAsync))]
    private async Task PushAsync()
    {
        var path = PushPath.Trim();
        if (string.IsNullOrEmpty(path))
        {
            StatusText = "Push path must not be empty.";
            return;
        }

        StatusText = $"Pushing to {path}…";
        IsPushing = true;
        IsCancellable = true;
        try
        {
            await RunWithProgressAsync("Pushing", progress =>
            {
                _dm.Push(path, progress);
                return true;
            });
            StatusText = $"Push complete to {path}.";
            SaveSettings();
            Refresh();
        }
        catch (E4EException ex)
        {
            StatusText = CancelRequested
                ? "Push cancelled. Files already copied are kept; push again to resume."
                : $"Push failed: {ex.Message}";
        }
        finally
        {
            IsPushing = false;
            IsCancellable = false;
            CancelRequested = false;
        }
    }

    private bool CanDuplicateAsync() =>
        ParseDestinations(DuplicatePaths).Count > 0 && !IsOperationRunning;

    /// <summary>
    /// Copy the active dataset into <c>&lt;dest&gt;/&lt;dataset name&gt;</c> on every destination
    /// in <see cref="DuplicatePaths"/>.  Repeatable; does not mark the dataset pushed.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDuplicateAsync))]
    private async Task DuplicateAsync()
    {
        var roots = ParseDestinations(DuplicatePaths);
        if (roots.Count == 0)
        {
            StatusText = "Enter at least one duplicate destination.";
            return;
        }

        var list = string.Join(", ", roots);
        StatusText = $"Duplicating to {list}…";
        var sw = Stopwatch.StartNew();
        IsDuplicating = true;
        IsCancellable = true;
        try
        {
            await RunWithProgressAsync("Duplicating", progress =>
            {
                _dm.Duplicate(roots, progress);
                return true;
            });
            StatusText = $"Duplicate complete to {list} ({sw.Elapsed:hh\\:mm\\:ss}) at {DateTime.Now:yyyy-MM-dd HH:mm}.";
            SaveSettings();
        }
        catch (E4EException ex)
        {
            StatusText = CancelRequested
                ? "Duplicate cancelled. Files already copied are kept; duplicate again to resume."
                : $"Duplicate failed: {ex.Message}";
        }
        finally
        {
            IsDuplicating = false;
            IsCancellable = false;
            CancelRequested = false;
        }
    }

    private bool CanValidateAsync() => !IsOperationRunning;

    /// <summary>Validate the active (or selected) dataset and show failures.</summary>
    [RelayCommand(CanExecute = nameof(CanValidateAsync))]
    private async Task ValidateAsync()
    {
        ValidationOutput = string.Empty;
        InvalidateValidation();
        var validating = ActiveDatasetName;
        try
        {
            var failures = await RunWithProgressAsync("Validating", progress =>
                _dm.ValidateFailures(progress));
            if (failures.Count == 0)
                SetValidatedDataset(validating);
            ValidationOutput = failures.Count == 0
                ? "Validation passed — no failures found."
                : string.Join(Environment.NewLine, failures);
        }
        catch (E4EException ex)
        {
            ValidationOutput = $"Validation error: {ex.Message}";
            StatusText = $"Validation error: {ex.Message}";
        }
    }

    // Switching the active dataset or mission is blocked while an operation runs: commit, push,
    // duplicate and validate all work on the active dataset.

    private bool CanActivateDataset(DatasetViewModel? dataset) =>
        dataset is not null && !dataset.IsActive && !IsOperationRunning;

    /// <summary>
    /// Make <paramref name="dataset"/> the active dataset.  As in the CLI, no mission is active
    /// afterwards: choose one with <see cref="ActivateMissionCommand"/>.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanActivateDataset))]
    private void ActivateDataset(DatasetViewModel? dataset)
    {
        if (dataset is null || !CanActivateDataset(dataset))
            return;
        try
        {
            _dm.Activate(dataset.Name);
            Refresh();
            StatusText = $"Dataset {dataset.Name} is active. Choose its active mission before staging.";
        }
        catch (E4EException ex)
        {
            StatusText = $"Activate dataset failed: {ex.Message}";
        }
        ActivateDatasetCommand.NotifyCanExecuteChanged();
    }

    private bool CanActivateMission(MissionViewModel? mission) =>
        mission is not null && !mission.IsActive && SelectedDataset is not null && !IsOperationRunning;

    /// <summary>
    /// Make <paramref name="mission"/> of <see cref="SelectedDataset"/> the active mission; its
    /// dataset becomes the active dataset too.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanActivateMission))]
    private void ActivateMission(MissionViewModel? mission)
    {
        var dataset = SelectedDataset;
        if (mission is null || dataset is null || !CanActivateMission(mission))
            return;
        try
        {
            _dm.Activate(dataset.Name, mission.Name);
            Refresh();
            StatusText = $"Mission {mission.Name} in {dataset.Name} is active.";
        }
        catch (E4EException ex)
        {
            StatusText = $"Activate mission failed: {ex.Message}";
        }
        ActivateDatasetCommand.NotifyCanExecuteChanged();
        ActivateMissionCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedDatasetChanged(DatasetViewModel? value)
    {
        SelectedMission = null;
        ActivateDatasetCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The active mission of the active dataset, if any.</summary>
    private MissionViewModel? ActiveMissionViewModel =>
        Datasets.FirstOrDefault(d => d.IsActive)?.Missions.FirstOrDefault(m => m.IsActive);

    private bool CanClearStaged() =>
        !IsOperationRunning && ActiveMissionViewModel is { StagedFiles: > 0 };

    /// <summary>
    /// Unstage everything staged in the active mission.  A staged README stays staged; no file
    /// is deleted.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanClearStaged))]
    private void ClearStaged()
    {
        var mission = ActiveMissionViewModel;
        if (mission is null)
            return;
        var count = mission.StagedFiles;
        var name = mission.Name;
        try
        {
            _dm.ClearStaged();
            Refresh();
            StatusText = $"Unstaged {count} file(s) from mission {name}.";
        }
        catch (E4EException ex)
        {
            StatusText = $"Clear staged failed: {ex.Message}";
        }
    }

    private bool CanPrune() => !IsOperationRunning;

    /// <summary>Prune pushed and missing datasets, then refresh.</summary>
    [RelayCommand(CanExecute = nameof(CanPrune))]
    private void Prune()
    {
        try
        {
            var removed = _dm.Prune();
            StatusText = removed.Count == 0
                ? "Prune complete — nothing to remove."
                : $"Pruned {removed.Count} dataset(s): {string.Join(", ", removed)}.";
            Refresh();
        }
        catch (E4EException ex)
        {
            StatusText = $"Prune failed: {ex.Message}";
        }
    }

    // ── Dialog execute methods (called from MainWindow code-behind) ───────────

    /// <summary>Create a new dataset and set it as active.</summary>
    public async Task ExecuteCreateDatasetAsync(
        string date, string project, string location, string directory)
    {
        StatusText = "Creating dataset…";
        InvalidateValidation();
        try
        {
            await Task.Run(() => _dm.InitializeDataset(date, project, location, directory));
            Refresh();
            // Show the new dataset: it is now the active one.
            SelectedDataset = Datasets.FirstOrDefault(d => d.IsActive) ?? SelectedDataset;
            StatusText = $"Dataset {date}.{project}.{location} created.";
        }
        catch (E4EException ex)
        {
            StatusText = $"Create dataset failed: {ex.Message}";
        }
    }

    /// <summary>Create a new mission inside the active dataset.</summary>
    public async Task ExecuteCreateMissionAsync(
        string timestamp, string device, string country, string region,
        string site, string missionName, string notes)
    {
        StatusText = "Creating mission…";
        InvalidateValidation();
        try
        {
            await Task.Run(() =>
                _dm.InitializeMission(timestamp, device, country, region, site, missionName, notes));
            StatusText = "Mission created.";
            Refresh();
        }
        catch (E4EException ex)
        {
            StatusText = $"Create mission failed: {ex.Message}";
        }
    }

    /// <summary>Stage files into the active mission (or dataset level when readme is true).</summary>
    public async Task ExecuteAddFilesAsync(
        IEnumerable<string> paths, bool readme, string? destination)
    {
        StatusText = "Staging…";
        InvalidateValidation();
        try
        {
            await Task.Run(() => _dm.AddFiles(paths, readme, destination));
            Refresh();
            StatusText = "Files staged. Click Commit to copy them into the dataset.";
        }
        catch (E4EException ex)
        {
            StatusText = $"Staging failed: {ex.Message}";
        }
    }
}
