using System.Text.Json;
using System.Text.Json.Serialization;
using AgentMonitor.Core.Diagnostics;

namespace AgentMonitor.Tray;

/// <summary>
/// Small bag of user-tweakable settings persisted as JSON under
/// <c>%AppData%\AgentMonitor\settings.json</c>. Deliberately best-effort: a missing
/// or corrupt file loads defaults, and a failed save just means a toggle won't stick.
/// </summary>
internal sealed class AppSettings
{
    private static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AgentMonitor", "settings.json");

    /// <summary>Ask GitHub once a day whether there's a newer release.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Flash a circle on the active monitor when a session becomes ready.</summary>
    public bool FlashOnReady { get; set; } = true;

    /// <summary>Show a notification when a session becomes ready.</summary>
    public bool NotifyOnReady { get; set; } = true;

    /// <summary>
    /// Tell sessions that are blocked partway through a turn apart from finished ones. When
    /// it's off, blocked sessions show as finished.
    /// </summary>
    public bool ShowBlocked { get; set; } = true;

    /// <summary>The newest version you've been notified about, so each one is only announced once.</summary>
    public string? AnnouncedVersion { get; set; }

    /// <summary>Where this instance loads from and saves to. Not itself persisted.</summary>
    [JsonIgnore]
    public string FilePath { get; set; } = DefaultPath;

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions);
                if (loaded is not null)
                {
                    loaded.FilePath = path;
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            // Unreadable or malformed settings fall back to defaults.
            Problems.Report("settings/load", $"Couldn't read {path}, so using the default settings", ex);
        }

        return new AppSettings { FilePath = path };
    }

    public void Save()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            // Best-effort; persistence is a convenience, not a requirement.
            Problems.Report("settings/save", $"Couldn't save settings to {FilePath}", ex);
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
}
