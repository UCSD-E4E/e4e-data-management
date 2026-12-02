# E4E Data Management — Avalonia UI

A cross-platform desktop GUI for the E4E Data Management tool, built with [Avalonia](https://avaloniaui.net/) and the MVVM pattern. It calls into the same Rust core library as the CLI via a C FFI / P/Invoke bridge.

---

## Requirements

| Dependency | Version |
|------------|---------|
| [.NET SDK](https://dotnet.microsoft.com/download) | 10.0 |
| [Rust toolchain](https://rustup.rs/) | stable |

---

## Building

### Build and run

From the repository root, `dotnet run` automatically builds the Rust native library and copies it next to the output before launching:

```bash
dotnet run --project E4EDataManagement.UI
```

For a release build:

```bash
dotnet publish E4EDataManagement.UI -c Release -r linux-x64 --self-contained
```

The Rust library is built with `--no-default-features` so that PyO3 Python ABI symbols are not included. The produced shared library names are:

| Platform | File |
|----------|------|
| Linux | `lib_core.so` |
| macOS | `lib_core.dylib` |
| Windows | `_core.dll` |

### Building without Rust

Pass `SkipNativeRustBuild=true` to skip the `cargo build` step. Useful when only C# code has changed and a previously built native library is already in place:

```bash
dotnet build E4EDataManagement.UI -p:SkipNativeRustBuild=true
```

---

## Architecture

```
E4EDataManagement.UI/
├── Program.cs                       # Avalonia entry point
├── App.axaml / App.axaml.cs         # Application + FluentTheme
├── Converters.cs                    # AppConverters.BoolToFontWeight
├── GuiSettings.cs                   # gui_settings.json (destinations, staging folder, parallel copies)
├── PickerLocations.cs               # Start folder for file/folder pickers
├── ViewModels/
│   ├── ViewModelBase.cs             # ObservableObject base
│   ├── MainWindowViewModel.cs       # Dataset list, commands, execute methods
│   ├── DatasetViewModel.cs          # Per-dataset observable state
│   ├── MissionViewModel.cs          # Per-mission observable state
│   ├── CreateDatasetViewModel.cs    # Form state for New Dataset dialog
│   ├── CreateMissionViewModel.cs    # Form state for New Mission dialog
│   └── AddFilesViewModel.cs         # Form state for Stage Data dialog
└── Views/
    ├── MainWindow.axaml             # Main window layout
    ├── MainWindow.axaml.cs          # Code-behind; wires dialog buttons
    ├── CreateDatasetDialog.axaml    # New Dataset modal form
    ├── CreateDatasetDialog.axaml.cs
    ├── CreateMissionDialog.axaml    # New Mission modal form
    ├── CreateMissionDialog.axaml.cs
    ├── AddFilesDialog.axaml         # Stage Data modal form
    └── AddFilesDialog.axaml.cs

E4EDataManagement.Native/            # P/Invoke wrapper (referenced by UI)
├── NativeMethods.cs                 # DllImport declarations for e4e_* C API
├── DataManager.cs                   # IDisposable C# wrapper; E4EException
└── Models.cs                        # DatasetInfo / MissionInfo records
```

**Native bridge:** The Rust library exposes a C ABI (`src/ffi.rs`) that the `E4EDataManagement.Native` class library calls via `[DllImport("_core")]`. Complex return values are passed as heap-allocated JSON strings; callers free them with `e4e_string_free`. Errors are reported via `e4e_last_error()` (thread-local, no free required).

---

## Features

### Dataset list (left panel)
- All datasets tracked by the manager
- Bold name on the active dataset; blue dot (●) confirms it
- Green check (✓) on datasets that have been pushed
- **Double-click** a dataset, or select it and click **Set Active**, to make it the active dataset. As with `e4edm activate` without a mission, no mission is active afterwards

### Detail pane (right panel)
- Dataset name with **Active** / **Pushed** badges
- Currently active mission name
- Sortable, resizable `DataGrid` of missions showing: active marker (●), name, country, region, site, device, timestamp, staged file count, committed file count
- **Double-click** a mission, or select it and click **Set Active Mission**, to make it (and its dataset) active
- Validation output panel (appears after Validate is run)

### Toolbar actions

| Button | Enabled when | Action |
|--------|-------------|--------|
| **New Dataset** | No operation running | Opens a form to create a dataset (date, project, location, directory with folder picker); the new dataset becomes active and is selected |
| **New Mission** | A dataset is active, no operation running | Opens a form to create a mission (timestamp, device, country, region, site, name, notes). The timestamp defaults to local time with its UTC offset (`yyyy-MM-ddTHH:mm:sszzz`): the mission's `ED-NN` folder is its date as written minus the dataset date, so a UTC timestamp would put evening missions west of Greenwich on the next day |
| **Stage Data** | A mission is active, no operation running | Opens a dialog to pick files and/or folders (folders are added recursively and keep their own name) to stage into the active mission (with optional destination subfolder and readme flag) |
| **Commit** | A dataset is active, no operation running | Copies everything staged (every mission's files and a staged README) into the dataset, verifying each file's SHA-256, with a progress bar. Files whose copy fails stay staged, so clicking Commit again retries them |
| **Clear Staged** | The active mission has staged files, no operation running | Unstages everything staged in the active mission (`e4e_reset`, the CLI's `reset`). A staged README stays staged; no files are deleted |
| **Refresh** | Always | Reload the dataset list and status from disk |
| **Validate** | No operation running | Run SHA-256 validation on the active dataset; failures appear below the missions grid |
| **Prune** | No operation running | Remove datasets that have been pushed or are no longer on disk |
| **Push** | A destination is entered, the active dataset passed **Validate** with nothing changed since, no operation running | Final copy of the active dataset to `<destination>/<dataset name>` (e.g. the NAS). Requires a README and marks the dataset pushed. **…** picks the folder. Commit, Stage Data, Clear Staged, New Mission, New Dataset, a failed Validate or switching the active dataset lock Push again; the validated state is kept in memory only |
| **Duplicate** | At least one destination is entered, no operation running | Backup copy of the active dataset to `<destination>/<dataset name>` on every destination (separate several with `;`, e.g. `E:\; F:\`). Repeatable, verifies every file, skips files already copied, needs no README, and does not mark the dataset pushed. Refuses a destination that holds anything other than an earlier copy of this dataset. **…** adds folders |
| **Parallel copies** | No operation running | Files Push and Duplicate copy at once per destination (`e4e_set_copy_jobs`): 0 = one per CPU core, the default; 1 or 2 for hard drives, which slow down with many parallel writers |

While a push runs its destination is read-only, and while a duplicate runs its destinations are; the other stays editable.

### Push and Duplicate copies
- Each file is written to `<name>.e4edm_tmp`, hashed as it is written, **flushed to disk**, then renamed into place.
- The first failure stops every copy in progress within one 64 KiB chunk and removes their temp files; the status bar shows the error that caused it.
- **Cancel** (beside the progress bar; `e4e_cancel`) stops a push or duplicate the same way. Files already copied stay, so running it again resumes.
- The hash covers the bytes read from the dataset; the destination is not read back. Validate a copy before relying on it (`e4edm validate <destination>/<dataset>`).

### File pickers
- Every picker opens in a folder that exists, falling back to the home folder, so it never tries to reopen an unplugged drive or phone ("Location is not available").
- The Stage Data pickers open in the last **local** folder staged from. Temporary folders (`%TEMP%`, `INetCache`) are never remembered or opened.
- On Windows, a phone connected over USB (MTP) appears in **Add Files** but not **Add Folder** (the dialog only allows filesystem folders). Windows hands e4edm a temporary `INetCache` copy of each picked file, and staged files are copied only at commit, so commit soon after staging phone files.

GUI preferences are kept in `gui_settings.json` in the configuration directory: Push and Duplicate destinations, the last staging folder, and Parallel copies.

### Status bar
Displays the active dataset/mission name, progress messages, or error details from the last operation.

---

## Configuration

The UI reads and writes state from the same config directory as the CLI:

| Platform | Path |
|----------|------|
| Linux/macOS | `$XDG_CONFIG_HOME/E4EDataManagement/` (defaults to `~/.config/E4EDataManagement/`) |
| Windows | `%LOCALAPPDATA%\Engineers for Exploration\E4EDataManagement\` |

This means datasets initialized via `e4edm` on the command line are immediately visible in the UI, and vice versa.

---

## Development

Open the repository root in an IDE that supports both Rust and C# (VS Code with the C# Dev Kit and rust-analyzer extensions works well).

```bash
# Build Rust native library (no Python ABI)
cargo build --no-default-features

# Build + run the UI (Rust build is triggered automatically by MSBuild)
dotnet run --project E4EDataManagement.UI

# Run C# unit tests (skips Rust build)
dotnet test E4EDataManagement.Tests
```

To add new operations:

1. Add a `pub extern "C"` function to `src/ffi.rs`
2. Add the corresponding `[DllImport]` declaration to `E4EDataManagement.Native/NativeMethods.cs`
3. Expose it through `E4EDataManagement.Native/DataManager.cs`
4. Add an execute method to `MainWindowViewModel.cs`
5. Wire it to a button or dialog in a View / code-behind
