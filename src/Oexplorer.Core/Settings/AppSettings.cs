using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Oexplorer.Core.Settings;

public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly object SaveLock = new();

    public string Theme { get; set; } = "Light"; // "Light" or "Dark"
    public bool ShowHiddenFiles { get; set; } = false;
    public bool ShowFileExtensions { get; set; } = true;
    public bool ShowPreviewPane { get; set; } = true;
    public bool DualPaneEnabled { get; set; } = false;
    public bool ContentIndexEnabled { get; set; } = true;
    public bool ExcludeSystemFolders { get; set; } = true;
    public bool ExcludeDevFolders { get; set; } = true;
    public bool SearchGlobalByDefault { get; set; } = false;
    public string DefaultViewMode { get; set; } = "Details";
    public List<string> IndexedRoots { get; set; } = new();
    public List<string> ContentIndexRoots { get; set; } = new();
    public List<string> PinnedFolders { get; set; } = new();
    public List<string> CustomExcludes { get; set; } = new();
    public double WindowWidth { get; set; } = 1380;
    public double WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; } = false;
    public double SidebarWidth { get; set; } = 220;
    public double PreviewWidth { get; set; } = 280;
    public double DualPanePrimaryRatio { get; set; } = 1.0;
    public double DualPaneSecondaryRatio { get; set; } = 1.0;
    public List<string> SavedTabs { get; set; } = new();
    public int ActiveTabIndex { get; set; } = 0;
    public string? SecondaryPanePath { get; set; }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var json = File.ReadAllText(AppPaths.SettingsFile);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    loaded.EnsureDefaults();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall through to defaults
        }

        var defaults = new AppSettings();
        defaults.EnsureDefaults();
        return defaults;
    }

    public void EnsureDefaults()
    {
        if (IndexedRoots.Count == 0)
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
                    {
                        IndexedRoots.Add(d.RootDirectory.FullName);
                    }
                }
                catch { }
            }
        }

        if (ContentIndexRoots.Count == 0)
        {
            string[] candidates =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            ];
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c) && !ContentIndexRoots.Contains(c, StringComparer.OrdinalIgnoreCase))
                    ContentIndexRoots.Add(c);
            }
        }

        if (PinnedFolders.Count == 0)
        {
            string[] pins =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
            ];
            foreach (var p in pins)
            {
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) && !PinnedFolders.Contains(p, StringComparer.OrdinalIgnoreCase))
                    PinnedFolders.Add(p);
            }
        }
    }

    public void Save()
    {
        lock (SaveLock)
        {
            try
            {
                var json = JsonSerializer.Serialize(this, JsonOptions);
                var tmp = AppPaths.SettingsFile + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, AppPaths.SettingsFile, overwrite: true);
            }
            catch { }
        }
    }
}
