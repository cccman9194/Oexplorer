using System.IO;

namespace Oexplorer.Core.Settings;

public static class AppPaths
{
    public static string DataDir
    {
        get
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = AppContext.BaseDirectory;
            var dir = Path.Combine(baseDir, "Oexplorer");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string IndexFile => Path.Combine(DataDir, "index.bin");
    public static string ContentDb => Path.Combine(DataDir, "content.db");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile => Path.Combine(DataDir, "oexplorer.log");
}
