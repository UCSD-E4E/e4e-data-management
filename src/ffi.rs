// ffi.rs – C ABI layer for E4E Data Management
//
// All exported symbols are `#[no_mangle] pub extern "C"`.
// Callers must free any `*mut c_char` returned via an `out` pointer by calling
// `e4e_string_free`.  The pointer returned by `e4e_last_error` is owned by
// thread-local storage and must NOT be freed.
//
// Return value convention: 0 = success, -1 = error (see e4e_last_error).

use std::cell::RefCell;
use std::ffi::{CStr, CString};
use std::os::raw::c_char;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};

use serde::Serialize;

use crate::dataset::{self, DatasetState};
use crate::db::{DatasetDb, DatasetInfo, DatasetMeta};
use crate::errors::E4EError;
use crate::manager::{self, DataManagerState};
use crate::metadata::MetadataRecord;
use crate::manifest;

// ─────────────────────────────────────────────────────────────────────────────
// Thread-local last-error storage
// ─────────────────────────────────────────────────────────────────────────────

thread_local! {
    static LAST_ERROR: RefCell<CString> = RefCell::new(CString::new("").unwrap());
}

fn set_last_error(msg: &str) {
    let cs = CString::new(msg).unwrap_or_else(|_| CString::new("(non-UTF-8 error)").unwrap());
    LAST_ERROR.with(|cell| *cell.borrow_mut() = cs);
}

// ─────────────────────────────────────────────────────────────────────────────
// JSON DTO types
// ─────────────────────────────────────────────────────────────────────────────

#[derive(Serialize)]
struct MissionInfoJson {
    name: String,
    path: String,
    country: String,
    region: String,
    site: String,
    device: String,
    timestamp: String,
    staged_files: usize,
    committed_files: usize,
}

#[derive(Serialize)]
struct DatasetInfoJson {
    name: String,
    root: String,
    pushed: bool,
    last_country: Option<String>,
    last_region: Option<String>,
    last_site: Option<String>,
    missions: Vec<MissionInfoJson>,
    active_mission: Option<String>,
}

// ─────────────────────────────────────────────────────────────────────────────
// Copy control (process-wide: the GUI runs one copy at a time)
// ─────────────────────────────────────────────────────────────────────────────

/// Set by [`e4e_cancel`]; cleared when a push or duplicate starts.
static COPY_CANCEL: AtomicBool = AtomicBool::new(false);
/// Files copied at once per destination by push and duplicate; 0 = one per CPU core.
static COPY_JOBS: AtomicUsize = AtomicUsize::new(0);

/// Starts a push or duplicate: clears any earlier cancel and returns its copy settings.
fn begin_copy() -> dataset::CopyControl<'static> {
    COPY_CANCEL.store(false, Ordering::Relaxed);
    dataset::CopyControl {
        jobs: COPY_JOBS.load(Ordering::Relaxed),
        cancel: Some(&COPY_CANCEL),
    }
}

/// Cancel the push or duplicate in progress (callable from any thread while it runs).
/// Copies in progress stop within one 64 KiB chunk and their temp files are removed; files
/// already copied stay, so a re-run resumes.  The operation then fails with
/// "Operation cancelled".
#[no_mangle]
pub extern "C" fn e4e_cancel() {
    COPY_CANCEL.store(true, Ordering::Relaxed);
}

/// Set how many files push and duplicate copy at once per destination; 0 = one per CPU
/// core (the default).  Hard drives do best with 1 or 2.
#[no_mangle]
pub extern "C" fn e4e_set_copy_jobs(jobs: u32) {
    COPY_JOBS.store(jobs as usize, Ordering::Relaxed);
}

// ─────────────────────────────────────────────────────────────────────────────
// Opaque handle
// ─────────────────────────────────────────────────────────────────────────────

pub struct FfiDataManager {
    inner: DataManagerState,
    active_dataset: Option<DatasetState>,
    active_mission_name: Option<String>,
}

impl FfiDataManager {
    /// Load or refresh the active dataset state from disk.
    fn ensure_active_dataset(&mut self) -> crate::errors::Result<&mut DatasetState> {
        if self.active_dataset.is_none() {
            if let Some(name) = &self.inner.active_dataset_name.clone() {
                if !name.is_empty() {
                    if let Some(info) = self.inner.find_dataset(name).cloned() {
                        let state =
                            dataset::load_dataset_state(&PathBuf::from(&info.root_path))?;
                        self.active_dataset = Some(state);
                    }
                }
            }
        }
        self.active_dataset
            .as_mut()
            .ok_or_else(|| E4EError::Runtime("Dataset not active".to_string()))
    }

    /// Sync the active dataset's metadata back into the manager's dataset_infos.
    fn sync_active_dataset_info(&mut self) {
        if let (Some(ds), Some(name)) =
            (&self.active_dataset, &self.inner.active_dataset_name.clone())
        {
            if name.is_empty() {
                return;
            }
            let info = DatasetInfo {
                name: name.clone(),
                root_path: ds.root.to_string_lossy().into_owned(),
                pushed: ds.pushed,
                last_country: ds.last_country.clone(),
                last_region: ds.last_region.clone(),
                last_site: ds.last_site.clone(),
                day_0: Some(ds.day_0.clone()),
            };
            if let Some(existing) = self
                .inner
                .dataset_infos
                .iter_mut()
                .find(|d| d.name == *name)
            {
                *existing = info;
            }
        }
    }

    /// Build a DatasetInfoJson for a given dataset info + loaded state (optional).
    fn dataset_info_to_json(&self, info: &DatasetInfo, active_mission: Option<&str>) -> DatasetInfoJson {
        // Try to load fresh state; fall back to info fields if unavailable.
        let state_result = dataset::load_dataset_state(&PathBuf::from(&info.root_path));
        let missions = match &state_result {
            Ok(state) => state
                .missions
                .iter()
                .map(|m| MissionInfoJson {
                    name: m.record.name.clone(),
                    path: m.record.path.clone(),
                    country: m.record.metadata.country.clone(),
                    region: m.record.metadata.region.clone(),
                    site: m.record.metadata.site.clone(),
                    device: m.record.metadata.device.clone(),
                    timestamp: m.record.metadata.timestamp.clone(),
                    staged_files: m.staged_files.len(),
                    committed_files: m.committed_files.len(),
                })
                .collect(),
            Err(_) => Vec::new(),
        };

        DatasetInfoJson {
            name: info.name.clone(),
            root: info.root_path.clone(),
            pushed: info.pushed,
            last_country: info.last_country.clone(),
            last_region: info.last_region.clone(),
            last_site: info.last_site.clone(),
            missions,
            active_mission: active_mission.map(String::from),
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Helper: write an owned String into a caller-supplied `*mut *mut c_char`
// ─────────────────────────────────────────────────────────────────────────────

/// Allocates a CString, writes its raw pointer to `*out`, and returns 0.
/// On CString allocation failure, sets last error and returns -1.
///
/// # Safety
/// `out` must be a valid, non-null pointer to a `*mut c_char`.
unsafe fn write_string_out(s: String, out: *mut *mut c_char) -> i32 {
    match CString::new(s) {
        Ok(cs) => {
            *out = cs.into_raw();
            0
        }
        Err(_) => {
            set_last_error("Failed to allocate CString for output");
            -1
        }
    }
}

/// Helper to safely read a `*const c_char` into a `&str`, setting last error on failure.
unsafe fn cstr_to_str<'a>(ptr: *const c_char, name: &str) -> Result<&'a str, ()> {
    if ptr.is_null() {
        set_last_error(&format!("Null pointer for argument '{}'", name));
        return Err(());
    }
    CStr::from_ptr(ptr).to_str().map_err(|_| {
        set_last_error(&format!("Invalid UTF-8 in argument '{}'", name));
    })
}

/// Helper to read an optional (nullable) `*const c_char`.
unsafe fn cstr_to_opt_str<'a>(ptr: *const c_char) -> Option<&'a str> {
    if ptr.is_null() {
        return None;
    }
    CStr::from_ptr(ptr).to_str().ok()
}

// ─────────────────────────────────────────────────────────────────────────────
// Exported C functions
// ─────────────────────────────────────────────────────────────────────────────

/// Returns a pointer to the last error string stored in thread-local storage.
/// The returned pointer is valid until the next FFI call on this thread.
/// The caller must NOT free this pointer.
#[no_mangle]
pub extern "C" fn e4e_last_error() -> *const c_char {
    LAST_ERROR.with(|cell| cell.borrow().as_ptr())
}

/// Frees a `*mut c_char` that was allocated by an FFI function via an `out` pointer.
///
/// # Safety
/// `s` must have been returned by an `e4e_*` function via an out-pointer, or must be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_string_free(s: *mut c_char) {
    if !s.is_null() {
        drop(CString::from_raw(s));
    }
}

/// Returns the default configuration directory as a heap-allocated string.
/// The caller must free the string with `e4e_string_free`.
/// Returns 0 on success, -1 if the platform provides no suitable directory.
///
/// # Safety
/// `out` must be a valid non-null pointer to a `*mut c_char`.
#[no_mangle]
pub unsafe extern "C" fn e4e_default_config_dir(out: *mut *mut c_char) -> i32 {
    match manager::default_config_dir() {
        Some(path) => write_string_out(path.to_string_lossy().into_owned(), out),
        None => {
            set_last_error("Could not determine default config directory for this platform");
            -1
        }
    }
}

/// Load (or create) the data manager from `config_dir`.
/// Returns a heap-allocated `FfiDataManager` handle, or NULL on error.
/// The caller is responsible for eventually calling `e4e_dm_free`.
///
/// # Safety
/// `config_dir` must be a valid, non-null, null-terminated UTF-8 C string.
#[no_mangle]
pub unsafe extern "C" fn e4e_dm_load(config_dir: *const c_char) -> *mut FfiDataManager {
    let dir = match cstr_to_str(config_dir, "config_dir") {
        Ok(s) => s,
        Err(_) => return std::ptr::null_mut(),
    };

    match DataManagerState::load(&PathBuf::from(dir)) {
        Ok(state) => {
            let active_mission_name = state.active_mission_name.clone().filter(|s| !s.is_empty());
            let dm = Box::new(FfiDataManager {
                inner: state,
                active_dataset: None,
                active_mission_name,
            });
            Box::into_raw(dm)
        }
        Err(e) => {
            set_last_error(&e.to_string());
            std::ptr::null_mut()
        }
    }
}

/// Free a `FfiDataManager` handle previously returned by `e4e_dm_load`.
///
/// # Safety
/// `dm` must have been returned by `e4e_dm_load` and not yet freed.
#[no_mangle]
pub unsafe extern "C" fn e4e_dm_free(dm: *mut FfiDataManager) {
    if !dm.is_null() {
        drop(Box::from_raw(dm));
    }
}

/// Get a human-readable status string.
/// On success, writes a heap-allocated string to `*out` (free with `e4e_string_free`) and returns 0.
/// On error, returns -1 and sets last error.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.
#[no_mangle]
pub unsafe extern "C" fn e4e_status(dm: *mut FfiDataManager, out: *mut *mut c_char) -> i32 {
    let dm = &mut *dm;

    let active_ds_name = dm.inner.active_dataset_name.clone().unwrap_or_default();
    if active_ds_name.is_empty() {
        return write_string_out("No dataset active".to_string(), out);
    }

    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds.clone(),
        Err(_) => return write_string_out("No dataset active".to_string(), out),
    };

    let ds_path = ds.root.to_string_lossy().into_owned();
    let mut output = format!("Dataset {} at {} activated", active_ds_name, ds_path);

    let active_mission_name = dm.active_mission_name.clone().unwrap_or_default();
    if active_mission_name.is_empty() {
        output.push_str("\nNo mission active");
        return write_string_out(output, out);
    }

    let mission_opt = ds
        .missions
        .iter()
        .find(|m| m.record.name == active_mission_name)
        .cloned();

    match mission_opt {
        None => {
            output.push_str("\nNo mission active");
        }
        Some(mission) => {
            output.push_str(&format!(
                "\nMission {} at {} activated",
                active_mission_name, mission.record.path
            ));
            if !mission.staged_files.is_empty() {
                output.push_str(&format!("\n{} staged files", mission.staged_files.len()));
            }
            if !ds.staged_files.is_empty() {
                output.push_str(&format!("\n{} staged dataset files", ds.staged_files.len()));
            }
        }
    }

    write_string_out(output, out)
}

/// List all known datasets as a JSON array of DatasetInfoJson objects.
/// On success, writes a heap-allocated JSON string to `*out` and returns 0.
/// On error, returns -1.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.
#[no_mangle]
pub unsafe extern "C" fn e4e_list_datasets(dm: *mut FfiDataManager, out: *mut *mut c_char) -> i32 {
    let dm = &mut *dm;

    let active_name = dm.inner.active_dataset_name.clone().unwrap_or_default();
    let active_mission = dm.active_mission_name.clone();

    let json_list: Vec<DatasetInfoJson> = dm
        .inner
        .dataset_infos
        .iter()
        .map(|info| {
            let am = if info.name == active_name {
                active_mission.as_deref()
            } else {
                None
            };
            dm.dataset_info_to_json(info, am)
        })
        .collect();

    match serde_json::to_string(&json_list) {
        Ok(s) => write_string_out(s, out),
        Err(e) => {
            set_last_error(&e.to_string());
            -1
        }
    }
}

/// Get the currently active dataset as a JSON DatasetInfoJson, or the string "null" if none.
/// On success, writes a heap-allocated JSON string to `*out` and returns 0.
/// On error, returns -1.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.
#[no_mangle]
pub unsafe extern "C" fn e4e_active_dataset(dm: *mut FfiDataManager, out: *mut *mut c_char) -> i32 {
    let dm = &mut *dm;

    let active_name = match dm.inner.active_dataset_name.clone().filter(|s| !s.is_empty()) {
        Some(n) => n,
        None => return write_string_out("null".to_string(), out),
    };

    let info = match dm.inner.find_dataset(&active_name).cloned() {
        Some(i) => i,
        None => return write_string_out("null".to_string(), out),
    };

    let active_mission = dm.active_mission_name.clone();
    let json_obj = dm.dataset_info_to_json(&info, active_mission.as_deref());

    match serde_json::to_string(&json_obj) {
        Ok(s) => write_string_out(s, out),
        Err(e) => {
            set_last_error(&e.to_string());
            -1
        }
    }
}

/// Initialize (create) a new dataset.
///
/// # Safety
/// All pointer parameters must be valid non-null null-terminated UTF-8 C strings.
#[no_mangle]
pub unsafe extern "C" fn e4e_initialize_dataset(
    dm: *mut FfiDataManager,
    date: *const c_char,
    project: *const c_char,
    location: *const c_char,
    directory: *const c_char,
) -> i32 {
    let dm = &mut *dm;

    let date_str = match cstr_to_str(date, "date") { Ok(s) => s, Err(_) => return -1 };
    let project_str = match cstr_to_str(project, "project") { Ok(s) => s, Err(_) => return -1 };
    let location_str = match cstr_to_str(location, "location") { Ok(s) => s, Err(_) => return -1 };
    let directory_str = match cstr_to_str(directory, "directory") { Ok(s) => s, Err(_) => return -1 };

    let date_parts: Vec<&str> = date_str.split('-').collect();
    if date_parts.len() < 3 {
        set_last_error("Invalid date string: expected YYYY-MM-DD");
        return -1;
    }
    let y: u32 = date_parts[0].parse().unwrap_or(0);
    let m: u32 = date_parts[1].parse().unwrap_or(0);
    let d: u32 = date_parts[2].parse().unwrap_or(0);
    let dataset_name = format!("{:04}.{:02}.{:02}.{}.{}", y, m, d, project_str, location_str);

    if dm.inner.find_dataset(&dataset_name).is_some() {
        set_last_error("Dataset with that name already exists");
        return -1;
    }

    let dataset_path = PathBuf::from(directory_str).join(&dataset_name);
    let day_0 = date_str.to_string();

    let state = match dataset::create_dataset(&dataset_path, &day_0) {
        Ok(s) => s,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    if let Err(e) = dataset::save_dataset_state(&state) {
        set_last_error(&e.to_string());
        return -1;
    }

    let info = DatasetInfo {
        name: dataset_name.clone(),
        root_path: dataset_path.to_string_lossy().into_owned(),
        pushed: false,
        last_country: None,
        last_region: None,
        last_site: None,
        day_0: Some(day_0),
    };

    if let Err(e) = dm.inner.upsert_dataset_info(info) {
        set_last_error(&e.to_string());
        return -1;
    }

    dm.inner.active_dataset_name = Some(dataset_name);
    dm.inner.active_mission_name = None;
    dm.active_mission_name = None;
    dm.active_dataset = Some(state);

    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Initialize (create) a new mission inside the currently active dataset.
///
/// # Safety
/// All pointer parameters must be valid non-null null-terminated UTF-8 C strings.
#[no_mangle]
pub unsafe extern "C" fn e4e_initialize_mission(
    dm: *mut FfiDataManager,
    timestamp: *const c_char,
    device: *const c_char,
    country: *const c_char,
    region: *const c_char,
    site: *const c_char,
    mission_name: *const c_char,
    notes: *const c_char,
) -> i32 {
    let dm = &mut *dm;

    let timestamp_str = match cstr_to_str(timestamp, "timestamp") { Ok(s) => s, Err(_) => return -1 };
    let device_str = match cstr_to_str(device, "device") { Ok(s) => s, Err(_) => return -1 };
    let country_str = match cstr_to_str(country, "country") { Ok(s) => s, Err(_) => return -1 };
    let region_str = match cstr_to_str(region, "region") { Ok(s) => s, Err(_) => return -1 };
    let site_str = match cstr_to_str(site, "site") { Ok(s) => s, Err(_) => return -1 };
    let mission_name_str = match cstr_to_str(mission_name, "mission_name") { Ok(s) => s, Err(_) => return -1 };
    let notes_str = match cstr_to_str(notes, "notes") { Ok(s) => s, Err(_) => return -1 };

    let meta = MetadataRecord {
        timestamp: timestamp_str.to_string(),
        device: device_str.to_string(),
        country: country_str.to_string(),
        region: region_str.to_string(),
        site: site_str.to_string(),
        mission_name: mission_name_str.to_string(),
        // Must be a JSON object: metadata.json stores it parsed.
        properties: "{}".to_string(),
        notes: notes_str.to_string(),
    };

    let active_name = dm.inner.active_dataset_name.clone().unwrap_or_default();

    let (new_mission_name, updated_info) = {
        let ds = match dm.ensure_active_dataset() {
            Ok(ds) => ds,
            Err(e) => { set_last_error(&e.to_string()); return -1; }
        };
        let record = match dataset::add_mission(ds, &meta) {
            Ok(r) => r,
            Err(e) => { set_last_error(&e.to_string()); return -1; }
        };
        let name = record.name.clone();
        let info = DatasetInfo {
            name: active_name,
            root_path: ds.root.to_string_lossy().into_owned(),
            pushed: ds.pushed,
            last_country: ds.last_country.clone(),
            last_region: ds.last_region.clone(),
            last_site: ds.last_site.clone(),
            day_0: Some(ds.day_0.clone()),
        };
        (name, info)
    };

    if let Err(e) = dm.inner.upsert_dataset_info(updated_info) {
        set_last_error(&e.to_string());
        return -1;
    }

    dm.active_mission_name = Some(new_mission_name.clone());
    dm.inner.active_mission_name = Some(new_mission_name);

    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Activate a dataset (and optionally a mission within it).
/// Pass NULL for `mission` to activate only the dataset.
///
/// # Safety
/// `dm` and `dataset` must be valid non-null pointers. `mission` may be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_activate(
    dm: *mut FfiDataManager,
    dataset: *const c_char,
    mission: *const c_char,
) -> i32 {
    let dm = &mut *dm;

    let dataset_str = match cstr_to_str(dataset, "dataset") { Ok(s) => s, Err(_) => return -1 };
    let mission_opt = cstr_to_opt_str(mission);

    let info = match dm.inner.find_dataset(dataset_str).cloned() {
        Some(i) => i,
        None => {
            set_last_error(&format!("Dataset not found: {}", dataset_str));
            return -1;
        }
    };

    let ds_state = match dataset::load_dataset_state(&PathBuf::from(&info.root_path)) {
        Ok(s) => s,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    dm.active_dataset = Some(ds_state.clone());
    dm.inner.active_dataset_name = Some(dataset_str.to_string());

    if let Some(mission_name) = mission_opt.filter(|s| !s.is_empty()) {
        // Verify the mission exists
        if !ds_state.missions.iter().any(|m| m.record.name == mission_name) {
            set_last_error(&format!("Mission not found: {}", mission_name));
            return -1;
        }
        dm.active_mission_name = Some(mission_name.to_string());
        dm.inner.active_mission_name = Some(mission_name.to_string());
    } else {
        dm.active_mission_name = None;
        dm.inner.active_mission_name = None;
    }

    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Stage files into the active dataset or mission.
/// `paths_json` is a JSON array of path strings.
/// `readme` non-zero means stage at dataset level (README).
/// `destination` may be NULL (no sub-directory).
///
/// # Safety
/// `dm` and `paths_json` must be valid non-null pointers. `destination` may be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_add_files(
    dm: *mut FfiDataManager,
    paths_json: *const c_char,
    readme: i32,
    destination: *const c_char,
) -> i32 {
    let dm = &mut *dm;

    let paths_str = match cstr_to_str(paths_json, "paths_json") { Ok(s) => s, Err(_) => return -1 };
    let paths: Vec<String> = match serde_json::from_str(paths_str) {
        Ok(v) => v,
        Err(e) => { set_last_error(&format!("Invalid paths JSON: {}", e)); return -1; }
    };
    let path_bufs: Vec<PathBuf> = paths.iter().map(PathBuf::from).collect();
    let dest_opt = cstr_to_opt_str(destination).map(PathBuf::from);

    if readme != 0 {
        let ds = match dm.ensure_active_dataset() {
            Ok(ds) => ds,
            Err(e) => { set_last_error(&e.to_string()); return -1; }
        };
        if let Err(e) = dataset::stage_dataset_files(ds, &path_bufs) {
            set_last_error(&e.to_string());
            return -1;
        }
        dm.sync_active_dataset_info();
        if let Err(e) = dm.inner.save() {
            set_last_error(&e.to_string());
            return -1;
        }
        return 0;
    }

    let mission_name = match dm.active_mission_name.clone().filter(|s| !s.is_empty()) {
        Some(n) => n,
        None => {
            set_last_error("No active mission");
            return -1;
        }
    };

    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    if let Err(e) = dataset::stage_mission_files(ds, &mission_name, &path_bufs, dest_opt.as_deref()) {
        set_last_error(&e.to_string());
        return -1;
    }

    dm.sync_active_dataset_info();
    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Commit staged files in the active mission (or dataset when `readme` is non-zero).
///
/// # Safety
/// `dm` must be a valid non-null pointer.
#[no_mangle]
pub unsafe extern "C" fn e4e_commit(dm: *mut FfiDataManager, readme: i32) -> i32 {
    let dm = &mut *dm;

    if readme != 0 {
        let ds = match dm.ensure_active_dataset() {
            Ok(ds) => ds,
            Err(e) => { set_last_error(&e.to_string()); return -1; }
        };
        if let Err(e) = dataset::commit_dataset_files(ds) {
            set_last_error(&e.to_string());
            return -1;
        }
        dm.sync_active_dataset_info();
        if let Err(e) = dm.inner.save() {
            set_last_error(&e.to_string());
            return -1;
        }
        return 0;
    }

    let mission_name = match dm.active_mission_name.clone().filter(|s| !s.is_empty()) {
        Some(n) => n,
        None => {
            set_last_error("No active mission");
            return -1;
        }
    };

    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    if let Err(e) = dataset::commit_mission_files(ds, &mission_name) {
        set_last_error(&e.to_string());
        return -1;
    }

    dm.sync_active_dataset_info();
    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Commit everything staged in the active dataset (every mission's staged files, then
/// dataset-level files such as the README), with a progress callback `cb(current, total)`
/// over staged entries.  Pass NULL for no progress.  On success writes
/// `{"mission_files": n, "dataset_files": m}` to `*out` and returns 0.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.  `cb` may be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_commit_all_with_progress(
    dm: *mut FfiDataManager,
    out: *mut *mut c_char,
    cb: Option<ProgressFn>,
) -> i32 {
    let dm = &mut *dm;
    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    let result = dataset::commit_all_staged_with_progress(ds, move |current, total| {
        if let Some(f) = cb {
            f(current, total);
        }
    });

    // Save whatever was committed, even if a later mission failed.
    dm.sync_active_dataset_info();
    let saved = dm.inner.save();

    let summary = match result {
        Ok(s) => s,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };
    if let Err(e) = saved {
        set_last_error(&e.to_string());
        return -1;
    }
    let json = serde_json::json!({
        "mission_files": summary.mission_files,
        "dataset_files": summary.dataset_files,
    });
    write_string_out(json.to_string(), out)
}

// ─────────────────────────────────────────────────────────────────────────────
// Progress callback type
// ─────────────────────────────────────────────────────────────────────────────

/// Optional C progress callback: called with `(current, total)` files processed.
pub type ProgressFn = unsafe extern "C" fn(current: u64, total: u64);

// ─────────────────────────────────────────────────────────────────────────────
// Shared push / validate implementation
// ─────────────────────────────────────────────────────────────────────────────

unsafe fn push_impl<F: Fn(u64, u64) + Send + Sync>(
    dm: &mut FfiDataManager,
    dest_str: &str,
    progress: F,
) -> i32 {
    let dest_root = PathBuf::from(dest_str);
    let control = begin_copy();

    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    if let Err(e) = dataset::check_complete(ds) {
        set_last_error(&e.to_string());
        return -1;
    }

    let ds_root = ds.root.clone();
    let ds_name = ds_root
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .unwrap_or_default();
    let destination = dest_root.join(&ds_name);

    if destination.exists() {
        let manifest_path = ds_root.join("manifest.json");
        match manifest::read_manifest(&manifest_path) {
            Ok(src_manifest) => {
                if let Err(e) = dataset::check_destination_is_subset(&src_manifest, &destination) {
                    set_last_error(&e.to_string());
                    return -1;
                }
            }
            Err(e) => { set_last_error(&e.to_string()); return -1; }
        }
    }

    if let Err(e) = std::fs::create_dir_all(&destination) {
        set_last_error(&e.to_string());
        return -1;
    }

    if let Err(e) = dataset::duplicate_dataset_with_control(ds, &[destination], control, progress) {
        set_last_error(&e.to_string());
        return -1;
    }

    // Mark pushed
    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    ds.pushed = true;
    let db_result = DatasetDb::open(&ds.root.clone());
    match db_result {
        Ok(db) => {
            let meta = DatasetMeta {
                day_0: ds.day_0.clone(),
                pushed: true,
                version: ds.version,
                last_country: ds.last_country.clone(),
                last_region: ds.last_region.clone(),
                last_site: ds.last_site.clone(),
            };
            if let Err(e) = db.update_dataset_meta(&meta) {
                set_last_error(&e.to_string());
                return -1;
            }
        }
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    }

    dm.sync_active_dataset_info();
    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

unsafe fn validate_impl<F: Fn(u64, u64) + Send + Sync>(
    dm: &mut FfiDataManager,
    out: *mut *mut c_char,
    progress: F,
) -> i32 {
    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };
    let root = ds.root.clone();

    let failures = match dataset::validate_dataset_failures_with_progress(&root, progress) {
        Ok(f) => f,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    match serde_json::to_string(&failures) {
        Ok(s) => write_string_out(s, out),
        Err(e) => { set_last_error(&e.to_string()); -1 }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Push / validate exported functions
// ─────────────────────────────────────────────────────────────────────────────

/// Push (duplicate) the active dataset to the given path.
///
/// # Safety
/// `dm` and `path` must be valid non-null pointers to null-terminated UTF-8 C strings.
#[no_mangle]
pub unsafe extern "C" fn e4e_push(dm: *mut FfiDataManager, path: *const c_char) -> i32 {
    let dm = &mut *dm;
    let dest_str = match cstr_to_str(path, "path") { Ok(s) => s, Err(_) => return -1 };
    push_impl(dm, dest_str, |_, _| {})
}

/// Push with a progress callback `cb(current, total)`.  Pass NULL for no progress reporting.
///
/// # Safety
/// `dm` and `path` must be valid non-null pointers.  `cb` may be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_push_with_progress(
    dm: *mut FfiDataManager,
    path: *const c_char,
    cb: Option<ProgressFn>,
) -> i32 {
    let dm = &mut *dm;
    let dest_str = match cstr_to_str(path, "path") { Ok(s) => s, Err(_) => return -1 };
    push_impl(dm, dest_str, move |current, total| {
        if let Some(f) = cb {
            f(current, total);
        }
    })
}

/// Duplicate the active dataset into `<root>/<dataset name>` under each root in
/// `roots_json` (a JSON array of path strings), with a progress callback
/// `cb(current, total)` spanning all destinations.  Pass NULL for no progress.
///
/// Unlike push, this does not require the dataset to be complete and does not mark
/// it pushed, so it can be repeated (e.g. daily backups to field drives).
///
/// # Safety
/// `dm` and `roots_json` must be valid non-null pointers.  `cb` may be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_duplicate_with_progress(
    dm: *mut FfiDataManager,
    roots_json: *const c_char,
    cb: Option<ProgressFn>,
) -> i32 {
    let dm = &mut *dm;
    let roots_str = match cstr_to_str(roots_json, "roots_json") { Ok(s) => s, Err(_) => return -1 };
    let roots: Vec<String> = match serde_json::from_str(roots_str) {
        Ok(v) => v,
        Err(e) => { set_last_error(&format!("Invalid destinations JSON: {}", e)); return -1; }
    };
    let roots: Vec<PathBuf> = roots.iter().map(PathBuf::from).collect();
    let control = begin_copy();

    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    match dataset::duplicate_dataset_into_roots_with_control(ds, &roots, control, move |current, total| {
        if let Some(f) = cb {
            f(current, total);
        }
    }) {
        Ok(_) => 0,
        Err(e) => { set_last_error(&e.to_string()); -1 }
    }
}

/// Validate the active dataset and return a JSON array of failure strings.
/// On success, writes a heap-allocated JSON string to `*out` and returns 0.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.
#[no_mangle]
pub unsafe extern "C" fn e4e_validate(dm: *mut FfiDataManager, out: *mut *mut c_char) -> i32 {
    let dm = &mut *dm;
    validate_impl(dm, out, |_, _| {})
}

/// Validate with a progress callback `cb(current, total)`.  Pass NULL for no progress reporting.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.  `cb` may be null.
#[no_mangle]
pub unsafe extern "C" fn e4e_validate_with_progress(
    dm: *mut FfiDataManager,
    out: *mut *mut c_char,
    cb: Option<ProgressFn>,
) -> i32 {
    let dm = &mut *dm;
    validate_impl(dm, out, move |current, total| {
        if let Some(f) = cb {
            f(current, total);
        }
    })
}

/// Remove a mission from a named dataset.
///
/// # Safety
/// `dm`, `dataset`, and `mission` must be valid non-null pointers.
#[no_mangle]
pub unsafe extern "C" fn e4e_remove_mission(
    dm: *mut FfiDataManager,
    dataset: *const c_char,
    mission: *const c_char,
) -> i32 {
    let dm = &mut *dm;

    let dataset_str = match cstr_to_str(dataset, "dataset") { Ok(s) => s, Err(_) => return -1 };
    let mission_str = match cstr_to_str(mission, "mission") { Ok(s) => s, Err(_) => return -1 };

    let info = match dm.inner.find_dataset(dataset_str).cloned() {
        Some(i) => i,
        None => {
            set_last_error(&format!("Dataset not found: {}", dataset_str));
            return -1;
        }
    };

    let mut ds_state = match dataset::load_dataset_state(&PathBuf::from(&info.root_path)) {
        Ok(s) => s,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };

    if let Err(e) = dataset::remove_mission(&mut ds_state, mission_str) {
        set_last_error(&e.to_string());
        return -1;
    }

    if dm.inner.active_dataset_name.as_deref() == Some(dataset_str) {
        if dm.active_mission_name.as_deref() == Some(mission_str) {
            dm.active_mission_name = None;
            dm.inner.active_mission_name = None;
        }
        dm.active_dataset = Some(ds_state);
    }

    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Unstage every staged file of the active mission (the CLI's `reset`).  Staged dataset-level
/// files such as the README stay staged, and nothing is deleted from disk.  Does nothing when
/// no mission is active.
///
/// # Safety
/// `dm` must be a valid non-null pointer.
#[no_mangle]
pub unsafe extern "C" fn e4e_reset(dm: *mut FfiDataManager) -> i32 {
    let dm = &mut *dm;

    let mission_name = match dm.active_mission_name.clone().filter(|s| !s.is_empty()) {
        Some(n) => n,
        None => return 0,
    };

    let ds = match dm.ensure_active_dataset() {
        Ok(ds) => ds,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };
    if let Some(mission) = ds.missions.iter_mut().find(|m| m.record.name == mission_name) {
        mission.staged_files.clear();
    }
    let root = ds.root.clone();

    let db = match DatasetDb::open(&root) {
        Ok(db) => db,
        Err(e) => { set_last_error(&e.to_string()); return -1; }
    };
    if let Err(e) = db.clear_mission_staged_files(&mission_name) {
        set_last_error(&e.to_string());
        return -1;
    }

    dm.sync_active_dataset_info();
    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    0
}

/// Prune pushed or missing datasets. Returns a JSON array of removed dataset names.
/// On success, writes to `*out` and returns 0.
///
/// # Safety
/// `dm` and `out` must be valid non-null pointers.
#[no_mangle]
pub unsafe extern "C" fn e4e_prune(dm: *mut FfiDataManager, out: *mut *mut c_char) -> i32 {
    let dm = &mut *dm;

    let mut to_remove: Vec<String> = Vec::new();

    for info in &dm.inner.dataset_infos {
        let root = PathBuf::from(&info.root_path);
        if !root.exists() || info.pushed {
            to_remove.push(info.name.clone());
        }
    }

    if let Some(ref active_name) = dm.inner.active_dataset_name.clone() {
        if to_remove.contains(active_name) {
            dm.inner.active_dataset_name = None;
            dm.active_dataset = None;
            dm.active_mission_name = None;
            dm.inner.active_mission_name = None;
        }
    }

    for name in &to_remove {
        if let Some(info) = dm.inner.find_dataset(name).cloned() {
            let root = PathBuf::from(&info.root_path);
            if root.exists() {
                if let Err(e) = std::fs::remove_dir_all(&root) {
                    set_last_error(&e.to_string());
                    return -1;
                }
            }
        }
        if let Err(e) = dm.inner.remove_dataset_info(name) {
            set_last_error(&e.to_string());
            return -1;
        }
    }

    if let Err(e) = dm.inner.save() {
        set_last_error(&e.to_string());
        return -1;
    }

    match serde_json::to_string(&to_remove) {
        Ok(s) => write_string_out(s, out),
        Err(e) => { set_last_error(&e.to_string()); -1 }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Tests (exercise the C ABI the desktop GUI uses)
// ─────────────────────────────────────────────────────────────────────────────

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;
    use tempfile::tempdir;

    fn c(s: &str) -> CString {
        CString::new(s).unwrap()
    }

    fn last_error() -> String {
        unsafe { CStr::from_ptr(e4e_last_error()).to_string_lossy().into_owned() }
    }

    /// Creates a dataset with one mission and one committed file through the C ABI.
    unsafe fn setup(tmp: &tempfile::TempDir) -> *mut FfiDataManager {
        let cfg = c(tmp.path().join("cfg").to_str().unwrap());
        let data_dir = tmp.path().join("data");
        std::fs::create_dir_all(&data_dir).unwrap();
        let dm = e4e_dm_load(cfg.as_ptr());
        assert!(!dm.is_null(), "{}", last_error());

        assert_eq!(
            e4e_initialize_dataset(
                dm,
                c("2026-12-04").as_ptr(),
                c("VZ").as_ptr(),
                c("Caracas").as_ptr(),
                c(data_dir.to_str().unwrap()).as_ptr(),
            ),
            0,
            "{}",
            last_error()
        );
        assert_eq!(
            e4e_initialize_mission(
                dm,
                c("2026-12-04T09:00:00-04:00").as_ptr(),
                c("lidar-01").as_ptr(),
                c("VE").as_ptr(),
                c("Distrito Capital").as_ptr(),
                c("Caño Amarillo").as_ptr(),
                c("Pass 1").as_ptr(),
                c("").as_ptr(),
            ),
            0,
            "{}",
            last_error()
        );

        let src = tmp.path().join("scan.bin");
        std::fs::write(&src, b"scan").unwrap();
        let paths = c(&serde_json::to_string(&[src.to_str().unwrap()]).unwrap());
        assert_eq!(e4e_add_files(dm, paths.as_ptr(), 0, std::ptr::null()), 0, "{}", last_error());
        assert_eq!(e4e_commit(dm, 0), 0, "{}", last_error());
        dm
    }

    #[test]
    fn initialize_mission_via_ffi_succeeds() {
        let tmp = tempdir().unwrap();
        unsafe {
            let dm = setup(&tmp);
            e4e_dm_free(dm);
        }
    }

    #[test]
    fn duplicate_via_ffi_copies_into_named_folder_on_each_root() {
        let tmp = tempdir().unwrap();
        unsafe {
            let dm = setup(&tmp);
            let roots = [tmp.path().join("ssd_a"), tmp.path().join("ssd_ñ")];
            let roots_json = c(&serde_json::to_string(
                &roots.iter().map(|r| r.to_str().unwrap()).collect::<Vec<_>>(),
            )
            .unwrap());

            assert_eq!(
                e4e_duplicate_with_progress(dm, roots_json.as_ptr(), None),
                0,
                "{}",
                last_error()
            );
            // Repeatable.
            assert_eq!(
                e4e_duplicate_with_progress(dm, roots_json.as_ptr(), None),
                0,
                "{}",
                last_error()
            );
            for root in &roots {
                let ds = root.join("2026.12.04.VZ.Caracas");
                assert!(ds.join("manifest.json").exists());
                assert!(ds.join("ED-00").join("Pass 1").join("scan.bin").exists());
            }
            // Not marked pushed.
            assert!(!dm.as_mut().unwrap().ensure_active_dataset().unwrap().pushed);
            e4e_dm_free(dm);
        }
    }

    #[test]
    fn commit_all_via_ffi_commits_staged_mission_and_readme() {
        let tmp = tempdir().unwrap();
        unsafe {
            let dm = setup(&tmp);
            let more = tmp.path().join("más.bin");
            let readme = tmp.path().join("README.md");
            std::fs::write(&more, b"more").unwrap();
            std::fs::write(&readme, b"# VZ").unwrap();
            let p = c(&serde_json::to_string(&[more.to_str().unwrap()]).unwrap());
            assert_eq!(e4e_add_files(dm, p.as_ptr(), 0, std::ptr::null()), 0, "{}", last_error());
            let r = c(&serde_json::to_string(&[readme.to_str().unwrap()]).unwrap());
            assert_eq!(e4e_add_files(dm, r.as_ptr(), 1, std::ptr::null()), 0, "{}", last_error());

            let mut out: *mut c_char = std::ptr::null_mut();
            assert_eq!(e4e_commit_all_with_progress(dm, &mut out, None), 0, "{}", last_error());
            let json: serde_json::Value =
                serde_json::from_str(CStr::from_ptr(out).to_str().unwrap()).unwrap();
            e4e_string_free(out);
            assert_eq!(json["mission_files"], 1);
            assert_eq!(json["dataset_files"], 1);

            let ds = dm.as_mut().unwrap().ensure_active_dataset().unwrap();
            assert!(ds.root.join("ED-00").join("Pass 1").join("más.bin").exists());
            dataset::check_complete(ds).unwrap();
            e4e_dm_free(dm);
        }
    }

    #[test]
    fn add_directory_via_ffi_stages_every_file_recursively() {
        let tmp = tempdir().unwrap();
        unsafe {
            let dm = setup(&tmp);
            let card = tmp.path().join("card");
            std::fs::create_dir_all(card.join("DCIM").join("100GOPRO")).unwrap();
            std::fs::write(card.join("top.txt"), b"top").unwrap();
            std::fs::write(card.join("DCIM").join("100GOPRO").join("GX01.MP4"), b"video").unwrap();
            // Trailing separator, as the GUI's folder entries carry.
            let dir = format!("{}{}", card.to_str().unwrap(), std::path::MAIN_SEPARATOR);
            let p = c(&serde_json::to_string(&[dir]).unwrap());
            assert_eq!(e4e_add_files(dm, p.as_ptr(), 0, c("raw").as_ptr()), 0, "{}", last_error());
            assert_eq!(e4e_commit(dm, 0), 0, "{}", last_error());

            let ds = dm.as_mut().unwrap().ensure_active_dataset().unwrap();
            let raw = ds.root.join("ED-00").join("Pass 1").join("raw");
            assert!(raw.join("card").join("top.txt").exists());
            assert!(raw.join("card").join("DCIM").join("100GOPRO").join("GX01.MP4").exists());
            assert!(!raw.join("top.txt").exists(), "folder name itself is kept");
            e4e_dm_free(dm);
        }
    }

    #[test]
    fn reset_via_ffi_unstages_active_mission_and_keeps_readme() {
        let tmp = tempdir().unwrap();
        unsafe {
            let dm = setup(&tmp);
            let extra = tmp.path().join("wrong.bin");
            let readme = tmp.path().join("README.md");
            std::fs::write(&extra, b"wrong").unwrap();
            std::fs::write(&readme, b"# VZ").unwrap();
            let p = c(&serde_json::to_string(&[extra.to_str().unwrap()]).unwrap());
            assert_eq!(e4e_add_files(dm, p.as_ptr(), 0, std::ptr::null()), 0, "{}", last_error());
            let r = c(&serde_json::to_string(&[readme.to_str().unwrap()]).unwrap());
            assert_eq!(e4e_add_files(dm, r.as_ptr(), 1, std::ptr::null()), 0, "{}", last_error());

            assert_eq!(e4e_reset(dm), 0, "{}", last_error());

            // Unstaged on disk too: a fresh load sees nothing staged in the mission.
            let root = dm.as_mut().unwrap().ensure_active_dataset().unwrap().root.clone();
            let state = dataset::load_dataset_state(&root).unwrap();
            assert!(state.missions.iter().all(|m| m.staged_files.is_empty()));
            assert!(extra.exists(), "source files are left alone");

            let mut out: *mut c_char = std::ptr::null_mut();
            assert_eq!(e4e_commit_all_with_progress(dm, &mut out, None), 0, "{}", last_error());
            let json: serde_json::Value =
                serde_json::from_str(CStr::from_ptr(out).to_str().unwrap()).unwrap();
            e4e_string_free(out);
            assert_eq!(json["mission_files"], 0);
            assert_eq!(json["dataset_files"], 1, "README stays staged");
            e4e_dm_free(dm);
        }
    }

    #[test]
    fn duplicate_via_ffi_reports_bad_json() {
        let tmp = tempdir().unwrap();
        unsafe {
            let dm = setup(&tmp);
            assert_eq!(e4e_duplicate_with_progress(dm, c("not json").as_ptr(), None), -1);
            assert!(last_error().contains("Invalid destinations JSON"));
            e4e_dm_free(dm);
        }
    }
}
