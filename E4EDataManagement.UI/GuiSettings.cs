using System.Text.Json;

namespace E4EDataManagement.UI;

/// <summary>
/// GUI-only preferences (last-used push and duplicate destinations and staging source), stored as JSON next to
/// the shared CLI/GUI configuration.  A missing or unreadable file yields defaults.
/// </summary>
public sealed class GuiSettings
{
    public const string FileName = "gui_settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string PushPath { get; set; } = string.Empty;
    public string DuplicatePaths { get; set; } = string.Empty;

    /// <summary>Files copied at once per destination by push and duplicate; 0 = one per CPU core.</summary>
    public int CopyJobs { get; set; }

    /// <summary>Folder the staging pickers open in: where data was last staged from.</summary>
    public string StagingSourcePath { get; set; } = string.Empty;

    public static GuiSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<GuiSettings>(File.ReadAllText(path), JsonOptions)
                       ?? new GuiSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Fall back to defaults; preferences are a convenience, not state.
        }
        return new GuiSettings();
    }

    /// <summary>Writes the settings; returns false instead of throwing if the file can't be written.</summary>
    public bool TrySave(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
