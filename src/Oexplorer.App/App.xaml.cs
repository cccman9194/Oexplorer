using System.IO;
using System.Windows;
using Oexplorer.App.Interop;
using Oexplorer.App.Views;
using Oexplorer.Core.Settings;

namespace Oexplorer.App;

public partial class App : Application
{
    public static bool IsDarkTheme { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogException(args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogException(ex);
        };

        var settings = AppSettings.Load();
        ApplyTheme(settings.Theme.Equals("Dark", StringComparison.OrdinalIgnoreCase));

        string? startupPath = e.Args.Length > 0 ? e.Args[0] : null;
        var win = new MainWindow(startupPath);
        MainWindow = win;
        win.Show();
    }

    public static void ApplyTheme(bool dark)
    {
        IsDarkTheme = dark;
        ShellNative.ApplyAppDarkMode(dark);
        var dicts = Current.Resources.MergedDictionaries;
        if (dicts.Count > 0)
        {
            var themeUri = new Uri(dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);
            dicts[0] = new ResourceDictionary { Source = themeUri };
        }
        foreach (Window w in Current.Windows)
        {
            ShellNative.ApplyDarkTitleBar(w, dark);
        }
    }

    private static void LogException(Exception ex)
    {
        try
        {
            File.AppendAllText(AppPaths.LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }
}
