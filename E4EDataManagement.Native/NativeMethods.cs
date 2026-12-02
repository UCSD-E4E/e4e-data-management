using System.Runtime.InteropServices;

namespace E4EDataManagement.Native;

/// <summary>
/// Delegate matching the C signature: <c>void (*)(uint64_t current, uint64_t total)</c>.
/// Must be kept alive (via <see cref="GCHandle"/>) for the duration of the native call.
/// </summary>
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void ProgressCallback(ulong current, ulong total);

/// <summary>
/// P/Invoke declarations for the e4e_* C ABI exported from the Rust _core cdylib.
/// </summary>
/// <remarks>
/// The Rust side reads and writes UTF-8.  Every string parameter must be marshalled as
/// <see cref="UnmanagedType.LPUTF8Str"/> and every returned string read with
/// <see cref="Marshal.PtrToStringUTF8(IntPtr)"/>: the default ANSI marshalling uses the Windows
/// code page, which breaks any non-ASCII text (accented site names, paths, notes).
/// </remarks>
internal static class NativeMethods
{
    private const string LibName = "_core";

    // ── Error handling ──────────────────────────────────────────────────────

    /// <summary>
    /// Returns a pointer to the last error string in thread-local storage.
    /// The pointer is valid until the next FFI call on this thread.
    /// Do NOT free this pointer.
    /// </summary>
    [DllImport(LibName, EntryPoint = "e4e_last_error")]
    internal static extern IntPtr e4e_last_error();

    /// <summary>Helper to read the last error as a managed string.</summary>
    internal static string LastError =>
        Marshal.PtrToStringUTF8(e4e_last_error()) ?? "(unknown error)";

    /// <summary>
    /// Frees a string previously returned via an out-pointer from an e4e_* function.
    /// </summary>
    [DllImport(LibName, EntryPoint = "e4e_string_free")]
    internal static extern void e4e_string_free(IntPtr s);

    // ── Data manager lifecycle ──────────────────────────────────────────────

    /// <summary>
    /// Returns the platform-appropriate default configuration directory as a
    /// heap-allocated string.  The caller must free it with <see cref="e4e_string_free"/>.
    /// Returns 0 on success, -1 on error.
    /// </summary>
    [DllImport(LibName, EntryPoint = "e4e_default_config_dir")]
    internal static extern int e4e_default_config_dir(out IntPtr @out);

    /// <summary>
    /// Loads or creates the data manager state from the given config directory.
    /// Returns a non-null opaque handle on success, IntPtr.Zero on error.
    /// </summary>
    [DllImport(LibName, EntryPoint = "e4e_dm_load")]
    internal static extern IntPtr e4e_dm_load(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string configDir);

    /// <summary>
    /// Frees the data manager handle.
    /// </summary>
    [DllImport(LibName, EntryPoint = "e4e_dm_free")]
    internal static extern void e4e_dm_free(IntPtr dm);

    // ── Queries ─────────────────────────────────────────────────────────────

    /// <summary>Returns 0 on success, writing the status string to *out.</summary>
    [DllImport(LibName, EntryPoint = "e4e_status")]
    internal static extern int e4e_status(IntPtr dm, out IntPtr @out);

    /// <summary>Returns 0 on success, writing a JSON array of DatasetInfoJson to *out.</summary>
    [DllImport(LibName, EntryPoint = "e4e_list_datasets")]
    internal static extern int e4e_list_datasets(IntPtr dm, out IntPtr @out);

    /// <summary>Returns 0 on success, writing a JSON DatasetInfoJson (or "null") to *out.</summary>
    [DllImport(LibName, EntryPoint = "e4e_active_dataset")]
    internal static extern int e4e_active_dataset(IntPtr dm, out IntPtr @out);

    // ── Mutations ───────────────────────────────────────────────────────────

    [DllImport(LibName, EntryPoint = "e4e_initialize_dataset")]
    internal static extern int e4e_initialize_dataset(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string date,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string project,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string location,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string directory);

    [DllImport(LibName, EntryPoint = "e4e_initialize_mission")]
    internal static extern int e4e_initialize_mission(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string timestamp,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string device,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string country,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string region,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string site,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string missionName,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string notes);

    /// <summary>
    /// Activate a dataset and optionally a mission (pass IntPtr.Zero for mission to skip).
    /// </summary>
    [DllImport(LibName, EntryPoint = "e4e_activate")]
    internal static extern int e4e_activate(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dataset,
        IntPtr mission);  // nullable *const c_char

    [DllImport(LibName, EntryPoint = "e4e_add_files")]
    internal static extern int e4e_add_files(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathsJson,
        int readme,
        IntPtr destination);  // nullable *const c_char

    [DllImport(LibName, EntryPoint = "e4e_commit")]
    internal static extern int e4e_commit(IntPtr dm, int readme);

    [DllImport(LibName, EntryPoint = "e4e_commit_all_with_progress")]
    internal static extern int e4e_commit_all_with_progress(
        IntPtr dm,
        out IntPtr @out,
        ProgressCallback? callback);

    [DllImport(LibName, EntryPoint = "e4e_push")]
    internal static extern int e4e_push(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(LibName, EntryPoint = "e4e_push_with_progress")]
    internal static extern int e4e_push_with_progress(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ProgressCallback? callback);

    [DllImport(LibName, EntryPoint = "e4e_duplicate_with_progress")]
    internal static extern int e4e_duplicate_with_progress(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string rootsJson,
        ProgressCallback? callback);

    [DllImport(LibName, EntryPoint = "e4e_cancel")]
    internal static extern void e4e_cancel();

    [DllImport(LibName, EntryPoint = "e4e_set_copy_jobs")]
    internal static extern void e4e_set_copy_jobs(uint jobs);

    [DllImport(LibName, EntryPoint = "e4e_validate")]
    internal static extern int e4e_validate(IntPtr dm, out IntPtr @out);

    [DllImport(LibName, EntryPoint = "e4e_validate_with_progress")]
    internal static extern int e4e_validate_with_progress(
        IntPtr dm,
        out IntPtr @out,
        ProgressCallback? callback);

    [DllImport(LibName, EntryPoint = "e4e_remove_mission")]
    internal static extern int e4e_remove_mission(
        IntPtr dm,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string dataset,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mission);

    [DllImport(LibName, EntryPoint = "e4e_reset")]
    internal static extern int e4e_reset(IntPtr dm);

    [DllImport(LibName, EntryPoint = "e4e_prune")]
    internal static extern int e4e_prune(IntPtr dm, out IntPtr @out);
}
