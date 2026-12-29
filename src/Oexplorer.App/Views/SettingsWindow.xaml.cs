using System.IO;
using System.Windows;
using System.Windows.Controls;
using Oexplorer.App.Interop;
using Oexplorer.App.Services;
using Oexplorer.App.ViewModels;

namespace Oexplorer.App.Views;

public partial class SettingsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly List<CheckBox> _driveChecks = new();

    public bool NeedsRefresh { get; private set; }
    public bool NeedsRescan { get; private set; }

    public SettingsWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Loaded += (_, _) =>
        {
            ShellNative.ApplyDarkTitleBar(this, App.IsDarkTheme);
            LoadValues();
        };
    }

    private void LoadValues()
    {
        var s = _vm.Settings;
        ThemeCombo.SelectedIndex = s.Theme.Equals("Dark", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ShowHiddenCheck.IsChecked = s.ShowHiddenFiles;
        ShowExtCheck.IsChecked = s.ShowFileExtensions;
        GlobalSearchCheck.IsChecked = s.SearchGlobalByDefault;
        ExcludeSysCheck.IsChecked = s.ExcludeSystemFolders;
        ExcludeDevCheck.IsChecked = s.ExcludeDevFolders;
        ContentIndexCheck.IsChecked = s.ContentIndexEnabled;

        ContextMenuCheck.IsChecked = DefaultExplorerManager.IsContextMenuRegistered();
        DefaultHandlerCheck.IsChecked = DefaultExplorerManager.IsDefaultFolderHandler();

        _driveChecks.Clear();
        DrivesList.Items.Clear();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                var root = d.RootDirectory.FullName;
                var cb = new CheckBox
                {
                    Content = $"{(string.IsNullOrWhiteSpace(d.VolumeLabel) ? "로컬 디스크" : d.VolumeLabel)} ({root.TrimEnd('\\')})",
                    Tag = root,
                    IsChecked = s.IndexedRoots.Contains(root, StringComparer.OrdinalIgnoreCase),
                    Margin = new Thickness(0, 4, 16, 4),
                    Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush")
                };
                _driveChecks.Add(cb);
                DrivesList.Items.Add(cb);
            }
            catch { }
        }
    }

    private void RebuildIndex_Click(object sender, RoutedEventArgs e)
    {
        ApplyRootsAndFilters();
        _ = _vm.RescanIndexAsync(silentRebuild: false);
        RebuildStatus.Text = "백그라운드에서 전체 스캔을 시작했습니다.";
    }

    private void ApplyRootsAndFilters()
    {
        var s = _vm.Settings;
        s.IndexedRoots = _driveChecks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
        s.ExcludeSystemFolders = ExcludeSysCheck.IsChecked == true;
        s.ExcludeDevFolders = ExcludeDevCheck.IsChecked == true;
        s.ContentIndexEnabled = ContentIndexCheck.IsChecked == true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var s = _vm.Settings;
        string oldRoots = string.Join("|", s.IndexedRoots);
        bool oldExSys = s.ExcludeSystemFolders;
        bool oldExDev = s.ExcludeDevFolders;

        string newTheme = ThemeCombo.SelectedIndex == 1 ? "Dark" : "Light";
        if (s.Theme != newTheme)
        {
            s.Theme = newTheme;
            App.ApplyTheme(newTheme == "Dark");
        }

        if (s.ShowHiddenFiles != (ShowHiddenCheck.IsChecked == true) ||
            s.ShowFileExtensions != (ShowExtCheck.IsChecked == true))
        {
            NeedsRefresh = true;
        }

        s.ShowHiddenFiles = ShowHiddenCheck.IsChecked == true;
        s.ShowFileExtensions = ShowExtCheck.IsChecked == true;
        s.SearchGlobalByDefault = GlobalSearchCheck.IsChecked == true;

        ApplyRootsAndFilters();
        string newRoots = string.Join("|", s.IndexedRoots);
        if (!string.Equals(oldRoots, newRoots, StringComparison.OrdinalIgnoreCase) ||
            oldExSys != s.ExcludeSystemFolders ||
            oldExDev != s.ExcludeDevFolders)
        {
            NeedsRescan = true;
        }

        try
        {
            DefaultExplorerManager.SetContextMenuRegistered(ContextMenuCheck.IsChecked == true);
            DefaultExplorerManager.SetDefaultFolderHandler(DefaultHandlerCheck.IsChecked == true);
        }
        catch { }

        s.Save();
        DialogResult = true;
    }
}
