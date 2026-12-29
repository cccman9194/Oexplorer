using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Oexplorer.App.Interop;
using Oexplorer.App.Services;
using Oexplorer.App.ViewModels;
using Oexplorer.Core.Models;

namespace Oexplorer.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ViewBase _detailsView;
    private Point _dragStartPoint;
    private bool _isDragging;
    private bool _isSecondaryFocused;

    public MainWindow(string? startupPath = null)
    {
        InitializeComponent();
        _vm = new MainViewModel(startupPath);
        DataContext = _vm;
        _detailsView = PrimaryListView.View;

        Width = Math.Max(920, _vm.Settings.WindowWidth);
        Height = Math.Max(580, _vm.Settings.WindowHeight);
        if (_vm.Settings.WindowMaximized)
            WindowState = WindowState.Maximized;

        HiddenMenuItem.IsChecked = _vm.Settings.ShowHiddenFiles;

        SourceInitialized += (_, _) =>
        {
            ShellNative.ApplyDarkTitleBar(this, App.IsDarkTheme);
        };

        Loaded += (_, _) =>
        {
            ShellNative.ApplyDarkTitleBar(this, App.IsDarkTheme);
            UpdatePaneLayout();
            SetActivePane(false);
            UpdateSelectionStatus();
            AttachTabHooks();
        };
    }

    private IntPtr Hwnd => new WindowInteropHelper(this).Handle;

    private TabViewModel? GetFocusedTab()
        => (_vm.IsDualPane && _isSecondaryFocused && _vm.SecondaryTab is not null)
            ? _vm.SecondaryTab
            : _vm.ActiveTab;

    private ListView GetFocusedListView()
        => (_vm.IsDualPane && _isSecondaryFocused) ? SecondaryListView : PrimaryListView;

    private void SetActivePane(bool secondary)
    {
        _isSecondaryFocused = secondary && _vm.IsDualPane;
        _vm.IsSecondaryFocused = _isSecondaryFocused;
        var accent = (Brush)FindResource("AccentBrush");
        PrimaryActiveBar.Background = _isSecondaryFocused ? Brushes.Transparent : accent;
        SecondaryActiveBar.Background = _isSecondaryFocused ? accent : Brushes.Transparent;
        UpdateSelectionStatus();
    }

    private void UpdatePaneLayout()
    {
        if (_vm.Settings.SidebarWidth >= 150 && _vm.Settings.SidebarWidth <= 420)
            SidebarCol.Width = new GridLength(_vm.Settings.SidebarWidth);

        if (_vm.IsDualPane)
        {
            double pRatio = _vm.Settings.DualPanePrimaryRatio > 0.05 ? _vm.Settings.DualPanePrimaryRatio : 1.0;
            double sRatio = _vm.Settings.DualPaneSecondaryRatio > 0.05 ? _vm.Settings.DualPaneSecondaryRatio : 1.0;
            PrimaryPaneCol.MinWidth = 180;
            PrimaryPaneCol.Width = new GridLength(pRatio, GridUnitType.Star);
            DualSplitterCol.Width = new GridLength(6);
            SecondaryPaneCol.MinWidth = 180;
            SecondaryPaneCol.Width = new GridLength(sRatio, GridUnitType.Star);
        }
        else
        {
            _isSecondaryFocused = false;
            PrimaryPaneCol.MinWidth = 180;
            PrimaryPaneCol.Width = new GridLength(1, GridUnitType.Star);
            DualSplitterCol.Width = new GridLength(0);
            SecondaryPaneCol.MinWidth = 0;
            SecondaryPaneCol.Width = new GridLength(0);
        }

        if (_vm.IsPreviewVisible)
        {
            PreviewSplitterCol.Width = new GridLength(5);
            PreviewPaneCol.MinWidth = 180;
            double pw = _vm.Settings.PreviewWidth >= 180 && _vm.Settings.PreviewWidth <= 520 ? _vm.Settings.PreviewWidth : 280;
            PreviewPaneCol.Width = new GridLength(pw);
        }
        else
        {
            PreviewSplitterCol.Width = new GridLength(0);
            PreviewPaneCol.MinWidth = 0;
            PreviewPaneCol.Width = new GridLength(0);
        }
    }

    private void AttachTabHooks()
    {
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ActiveTab))
            {
                SetActivePane(false);
                ApplyViewMode(_vm.ActiveTab?.ViewMode ?? ViewModeKind.Details);
            }
            else if (e.PropertyName == nameof(MainViewModel.IsDualPane) || e.PropertyName == nameof(MainViewModel.IsPreviewVisible))
            {
                UpdatePaneLayout();
                SetActivePane(_isSecondaryFocused);
            }
        };
    }

    private List<FileItemViewModel> GetSelectedItems()
        => GetFocusedListView().SelectedItems.OfType<FileItemViewModel>().ToList();

    private List<string> GetSelectedPaths()
        => GetSelectedItems().Select(i => i.FullPath).ToList();

    private void UpdateSelectionStatus()
    {
        var tab = GetFocusedTab();
        if (tab is null) return;

        var sel = GetSelectedItems();
        int total = tab.Items.Count;
        string panePrefix = _vm.IsDualPane ? (_isSecondaryFocused ? "[오른쪽 패널] " : "[왼쪽 패널] ") : string.Empty;
        if (tab.IsThisPc)
        {
            _vm.SelectionStatusText = $"{panePrefix}드라이브 {tab.ThisPcDrives.Count}개";
            return;
        }

        if (sel.Count == 0)
        {
            _vm.SelectionStatusText = $"{panePrefix}{total:N0}개 항목";
        }
        else
        {
            long sumBytes = sel.Where(s => !s.IsDirectory).Sum(s => s.Size);
            string sizeStr = sumBytes > 0 ? $" ({PreviewService.FormatSize(sumBytes)})" : string.Empty;
            _vm.SelectionStatusText = $"{panePrefix}{total:N0}개 항목  |  {sel.Count:N0}개 선택됨{sizeStr}";
        }
    }

    // ==================== 탭 관리 ====================
    private void NewTab_Click(object sender, RoutedEventArgs e)
    {
        string path = _vm.ActiveTab?.IsNormalDirectory == true
            ? _vm.ActiveTab.CurrentPath
            : TabViewModel.ThisPcPath;
        _vm.CreateTab(path);
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is TabViewModel tab)
        {
            _vm.CloseTab(tab);
            e.Handled = true;
        }
    }

    private void Tab_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TabViewModel tab)
        {
            _vm.ActiveTab = tab;
        }
    }

    private void Tab_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && sender is FrameworkElement fe && fe.DataContext is TabViewModel tab)
        {
            _vm.CloseTab(tab);
        }
    }

    // ==================== 네비게이션 & 주소창 (포커스 패널 자동 연동) ====================
    private void Back_Click(object sender, RoutedEventArgs e) => GetFocusedTab()?.GoBack();
    private void Forward_Click(object sender, RoutedEventArgs e) => GetFocusedTab()?.GoForward();
    private void Up_Click(object sender, RoutedEventArgs e) => GetFocusedTab()?.GoUp();
    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        GetFocusedTab()?.Refresh();
        _vm.RefreshDrivesAndRecycle();
    }

    private void Breadcrumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
        {
            GetFocusedTab()?.Navigate(path);
            e.Handled = true;
        }
    }

    private void BreadcrumbBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Border || e.OriginalSource is ScrollViewer)
        {
            EnterAddressEditMode();
        }
    }

    private void EnterAddressEditMode()
    {
        var tab = GetFocusedTab();
        if (tab is null) return;
        AddressTextBox.Text = tab.CurrentPath == TabViewModel.ThisPcPath ? "내 PC" : tab.CurrentPath;
        BreadcrumbBar.Visibility = Visibility.Collapsed;
        AddressTextBox.Visibility = Visibility.Visible;
        AddressTextBox.Focus();
        AddressTextBox.SelectAll();
    }

    private void ExitAddressEditMode()
    {
        AddressTextBox.Visibility = Visibility.Collapsed;
        BreadcrumbBar.Visibility = Visibility.Visible;
    }

    private void AddressTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var target = AddressTextBox.Text.Trim();
            ExitAddressEditMode();
            GetFocusedTab()?.Navigate(target);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ExitAddressEditMode();
            e.Handled = true;
        }
    }

    private void AddressTextBox_LostFocus(object sender, RoutedEventArgs e) => ExitAddressEditMode();

    // ==================== 검색 (좌/우 포커스 패널 자동 연동) ====================
    private void ClearSearch_Click(object sender, RoutedEventArgs e)
        => GetFocusedTab()?.ClearSearch();

    private void PrimaryClearSearch_Click(object sender, RoutedEventArgs e)
        => _vm.ActiveTab?.ClearSearch();

    private void SecondaryClearSearch_Click(object sender, RoutedEventArgs e)
        => _vm.SecondaryTab?.ClearSearch();

    private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            GetFocusedTab()?.ClearSearch();
            GetFocusedListView().Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Down)
        {
            var lv = GetFocusedListView();
            if (lv.Items.Count > 0)
            {
                lv.SelectedIndex = 0;
                lv.Focus();
                e.Handled = true;
            }
        }
    }

    // ==================== 펼침 메뉴 & 빠른 액세스 고정 ====================
    private void OpenDropDownMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is ContextMenu cm)
        {
            cm.PlacementTarget = btn;
            cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            cm.IsOpen = true;
        }
    }

    private void PinSelected_Click(object sender, RoutedEventArgs e)
    {
        var paths = GetSelectedPaths();
        if (paths.Count > 0)
        {
            _vm.PinItems(paths);
        }
        else if (_vm.ActiveTab?.IsNormalDirectory == true)
        {
            _vm.PinItem(_vm.ActiveTab.CurrentPath);
        }
    }

    private void PinSelected_MouseUp(object sender, MouseButtonEventArgs e) => PinSelected_Click(sender, e);

    private void PinCurrentFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveTab?.IsNormalDirectory == true)
            _vm.PinItem(_vm.ActiveTab.CurrentPath);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        var paths = GetSelectedPaths();
        if (paths.Count > 0)
            Clipboard.SetText(string.Join(Environment.NewLine, paths));
        else if (_vm.ActiveTab?.IsNormalDirectory == true)
            Clipboard.SetText(_vm.ActiveTab.CurrentPath);
    }

    // ==================== 사이드바 ====================
    private void SidebarNavigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
        {
            if (File.Exists(path))
                ShellNative.OpenFile(path);
            else
                GetFocusedTab()?.Navigate(path);
        }
    }

    private void SidebarOpenInSecondary_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
        {
            if (File.Exists(path))
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir)) path = dir;
            }
            if (!_vm.IsDualPane) _vm.IsDualPane = true;
            _vm.SecondaryTab?.Navigate(path);
            SetActivePane(true);
        }
    }

    private void SidebarOpenNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
        {
            if (File.Exists(path))
                ShellNative.OpenFile(path);
            else
                _vm.CreateTab(path);
        }
    }

    private void SidebarOpenParent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
        {
            string? dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                _vm.ActiveTab?.Navigate(dir);
        }
    }

    private void SidebarUnpin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
            _vm.UnpinFolder(path);
    }

    private void QuickAccessHeader_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        e.Handled = true;
    }

    private void QuickAccessHeader_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            _vm.PinItems(files);
            e.Handled = true;
        }
    }

    private void EmptyRecycleBin_Click(object sender, RoutedEventArgs e)
    {
        ShellNative.EmptyRecycleBin(Hwnd);
        _vm.RefreshDrivesAndRecycle();
        if (_vm.ActiveTab?.CurrentPath == TabViewModel.RecycleBinPath)
            _vm.ActiveTab.Refresh();
    }

    private void OpenSystemRecycle_Click(object sender, RoutedEventArgs e)
        => ShellNative.OpenSpecialShellFolder("shell:RecycleBinFolder");

    private void OpenNetwork_Click(object sender, RoutedEventArgs e)
        => ShellNative.OpenSpecialShellFolder("shell:NetworkPlacesFolder");

    private void DriveCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount >= 2 && sender is FrameworkElement fe && fe.Tag is string root)
            _vm.ActiveTab?.Navigate(root);
    }

    // ==================== 파일 작업 (IFileOperation + CF_HDROP) ====================
    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var tab = GetFocusedTab();
        if (tab is null || !tab.IsNormalDirectory) return;
        var dlg = new InputDialog("새 폴더 만들기", "새 폴더 이름을 입력하세요:", "새 폴더") { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value))
        {
            ShellFileOps.CreateNewFolder(tab.CurrentPath, dlg.Value.Trim());
            tab.Refresh();
        }
    }

    private void NewTextFile_Click(object sender, RoutedEventArgs e)
    {
        var tab = GetFocusedTab();
        if (tab is null || !tab.IsNormalDirectory) return;
        var dlg = new InputDialog("새 텍스트 문서", "파일 이름을 입력하세요 (확장자 제외):", "새 텍스트 문서") { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value))
        {
            ShellFileOps.CreateNewTextFile(tab.CurrentPath, dlg.Value.Trim());
            tab.Refresh();
        }
    }

    private void Cut_Click(object sender, RoutedEventArgs e)
    {
        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;
        ClipboardHelper.SetFiles(paths, isCut: true);
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        _vm.ActiveTab?.MarkCutPaths(set);
        _vm.SecondaryTab?.MarkCutPaths(set);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;
        ClipboardHelper.SetFiles(paths, isCut: false);
        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _vm.ActiveTab?.MarkCutPaths(empty);
        _vm.SecondaryTab?.MarkCutPaths(empty);
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        var tab = GetFocusedTab();
        if (tab is null || !tab.IsNormalDirectory) return;
        var (paths, isCut) = ClipboardHelper.GetFiles();
        if (paths.Count == 0) return;

        bool ok = isCut
            ? ShellFileOps.MoveItems(paths, tab.CurrentPath, Hwnd)
            : ShellFileOps.CopyItems(paths, tab.CurrentPath, Hwnd);

        if (ok)
        {
            _vm.ActiveTab?.Refresh();
            _vm.SecondaryTab?.Refresh();
        }
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedItems();
        if (sel.Count != 1) return;
        var item = sel[0];
        var dlg = new InputDialog("이름 바꾸기", "새 이름을 입력하세요:", item.Name, selectFileNameOnly: !item.IsDirectory) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value) && dlg.Value != item.Name)
        {
            if (ShellFileOps.RenameItem(item.FullPath, dlg.Value.Trim(), Hwnd))
            {
                _vm.ActiveTab?.Refresh();
                _vm.SecondaryTab?.Refresh();
            }
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
        => DeleteSelected(permanent: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));

    private void DeleteSelected(bool permanent)
    {
        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;
        if (ShellFileOps.DeleteItems(paths, permanent, Hwnd))
        {
            _vm.ActiveTab?.Refresh();
            _vm.SecondaryTab?.Refresh();
            _vm.RefreshDrivesAndRecycle();
        }
    }

    private void Properties_Click(object sender, RoutedEventArgs e)
    {
        var paths = GetSelectedPaths();
        if (paths.Count > 0)
        {
            ShellNative.ShowFileProperties(paths[0], Hwnd);
        }
        else if (_vm.ActiveTab?.IsNormalDirectory == true)
        {
            ShellNative.ShowFileProperties(_vm.ActiveTab.CurrentPath, Hwnd);
        }
    }

    private void Zip_Click(object sender, RoutedEventArgs e)
    {
        var tab = _vm.ActiveTab;
        var paths = GetSelectedPaths();
        if (tab is null || !tab.IsNormalDirectory || paths.Count == 0) return;
        _ = Task.Run(() =>
        {
            ShellFileOps.CompressToZip(paths, tab.CurrentPath);
            Dispatcher.BeginInvoke(() => tab.Refresh());
        });
    }

    private void Unzip_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedItems().FirstOrDefault(i => !i.IsDirectory && i.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase));
        if (sel is null) return;
        _ = Task.Run(() =>
        {
            ShellFileOps.ExtractZip(sel.FullPath);
            Dispatcher.BeginInvoke(() => _vm.ActiveTab?.Refresh());
        });
    }

    private void OpenTerminal_Click(object sender, RoutedEventArgs e)
    {
        string dir = _vm.ActiveTab?.IsNormalDirectory == true
            ? _vm.ActiveTab.CurrentPath
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ShellFileOps.OpenTerminalHere(dir);
    }

    // ==================== 보기 모드 / 정렬 / 테마 / 설정 ====================
    private void ViewDetails_Click(object sender, RoutedEventArgs e) => ApplyViewMode(ViewModeKind.Details);
    private void ViewLarge_Click(object sender, RoutedEventArgs e) => ApplyViewMode(ViewModeKind.LargeIcons);
    private void ViewList_Click(object sender, RoutedEventArgs e) => ApplyViewMode(ViewModeKind.List);

    private void ApplyViewMode(ViewModeKind mode)
    {
        if (_vm.ActiveTab is not null) _vm.ActiveTab.ViewMode = mode;
        _vm.Settings.DefaultViewMode = mode.ToString();

        if (mode == ViewModeKind.Details)
        {
            PrimaryListView.View = _detailsView;
            PrimaryListView.ItemTemplate = null;
            PrimaryListView.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
            PrimaryListView.ItemContainerStyle = (Style)FindResource("FileListViewItemStyle");
        }
        else if (mode == ViewModeKind.LargeIcons)
        {
            PrimaryListView.View = null;
            PrimaryListView.ItemTemplate = (DataTemplate)FindResource("LargeIconItemTemplate");
            var wrap = new FrameworkElementFactory(typeof(WrapPanel));
            wrap.SetValue(WrapPanel.OrientationProperty, Orientation.Horizontal);
            PrimaryListView.ItemsPanel = new ItemsPanelTemplate(wrap);
            PrimaryListView.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            PrimaryListView.ItemContainerStyle = null;
        }
        else
        {
            PrimaryListView.View = null;
            PrimaryListView.ItemTemplate = (DataTemplate)FindResource("CompactListItemTemplate");
            var wrap = new FrameworkElementFactory(typeof(WrapPanel));
            wrap.SetValue(WrapPanel.OrientationProperty, Orientation.Horizontal);
            PrimaryListView.ItemsPanel = new ItemsPanelTemplate(wrap);
            PrimaryListView.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            PrimaryListView.ItemContainerStyle = null;
        }
    }

    private static SortColumn? ParseSortColumnFromHeader(object? headerContent)
    {
        return (headerContent as string) switch
        {
            "이름" => SortColumn.Name,
            "수정한 날짜" => SortColumn.DateModified,
            "유형" => SortColumn.Type,
            "크기" => SortColumn.Size,
            "위치" => SortColumn.Path,
            _ => null
        };
    }

    private void ColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader hdr && hdr.Role != GridViewColumnHeaderRole.Padding)
        {
            var col = ParseSortColumnFromHeader(hdr.Content);
            if (col.HasValue) _vm.ActiveTab?.ApplySort(col.Value);
        }
    }

    private void ToggleHidden_Click(object sender, RoutedEventArgs e)
    {
        _vm.Settings.ShowHiddenFiles = HiddenMenuItem.IsChecked;
        _vm.Settings.Save();
        _vm.ActiveTab?.Refresh();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        bool nextDark = !App.IsDarkTheme;
        _vm.Settings.Theme = nextDark ? "Dark" : "Light";
        _vm.Settings.Save();
        App.ApplyTheme(nextDark);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_vm) { Owner = this };
        if (win.ShowDialog() == true)
        {
            HiddenMenuItem.IsChecked = _vm.Settings.ShowHiddenFiles;
            if (win.NeedsRefresh) _vm.ActiveTab?.Refresh();
            if (win.NeedsRescan) _ = _vm.RescanIndexAsync(silentRebuild: false);
        }
    }

    // ==================== 리스트 상호작용 (선택, 더블클릭, 진짜 Windows 셸 우클릭 메뉴) ====================
    private void PrimaryListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionStatus();
        var item = PrimaryListView.SelectedItem as FileItemViewModel;
        _vm.UpdatePreviewFor(item);
    }

    private void PrimaryListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        OpenSelectedItem(openContainingFolder: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    private void OpenSelectedItem(bool openContainingFolder = false)
    {
        var item = PrimaryListView.SelectedItem as FileItemViewModel;
        if (item is null) return;

        if (openContainingFolder && !string.IsNullOrEmpty(item.DirectoryPath) && Directory.Exists(item.DirectoryPath))
        {
            _vm.ActiveTab?.Navigate(item.DirectoryPath);
            return;
        }

        if (item.IsDirectory)
        {
            _vm.ActiveTab?.Navigate(item.FullPath);
        }
        else
        {
            ShellNative.OpenFile(item.FullPath);
        }
    }

    private void PrimaryListView_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        var lvi = FindAncestor<ListViewItem>(dep);

        if (lvi is not null && lvi.DataContext is FileItemViewModel clickedItem)
        {
            if (!lvi.IsSelected)
            {
                PrimaryListView.SelectedItems.Clear();
                lvi.IsSelected = true;
            }
            var paths = GetSelectedPaths();
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            var hooks = new ShellContextMenu.ContextMenuHooks(
                IsAnyPinned: ps => _vm.IsAnyPinned(ps),
                OnPin: ps => _vm.PinItems(ps),
                OnUnpin: ps => _vm.UnpinItems(ps),
                OnOpenInNewTab: dir => _vm.CreateTab(dir)
            );
            // 진짜 Windows 셸 컨텍스트 메뉴 표시 + 빠른 액세스 고정/제거 상단 주입 + Windows 셸 즐겨찾기 고정 자동 동기화
            if (ShellContextMenu.ShowForPaths(this, paths, shift, hooks))
            {
                _vm.SyncWindowsQuickAccess(paths);
                e.Handled = true;
                return;
            }
        }

        // 빈 공간 우클릭 -> Windows 탐색기 스타일 배경 컨텍스트 메뉴
        ShowBackgroundContextMenuFor(_vm.ActiveTab);
        e.Handled = true;
    }

    private void ShowBackgroundContextMenuFor(TabViewModel? tab)
    {
        if (tab is null) return;
        var cm = new ContextMenu
        {
            PlacementTarget = GetFocusedListView()
        };

        if (tab.IsNormalDirectory)
        {
            var miNewFolder = new MenuItem { Header = "📁 새 폴더 만들기" };
            miNewFolder.Click += NewFolder_Click;
            cm.Items.Add(miNewFolder);

            var miNewTxt = new MenuItem { Header = "📄 새 텍스트 문서" };
            miNewTxt.Click += NewTextFile_Click;
            cm.Items.Add(miNewTxt);

            cm.Items.Add(new Separator());

            var miPaste = new MenuItem { Header = "📌 붙여넣기", IsEnabled = ClipboardHelper.HasFiles() };
            miPaste.Click += Paste_Click;
            cm.Items.Add(miPaste);

            var miPin = new MenuItem { Header = "⭐ 현재 폴더 빠른 액세스에 고정" };
            miPin.Click += (_, _) => _vm.PinFolder(tab.CurrentPath);
            cm.Items.Add(miPin);

            var miTerm = new MenuItem { Header = "⌨ 여기서 터미널 열기" };
            miTerm.Click += OpenTerminal_Click;
            cm.Items.Add(miTerm);

            var miWinExp = new MenuItem { Header = "🪟 기존 Windows 탐색기에서 열기" };
            miWinExp.Click += (_, _) => ShellNative.OpenSpecialShellFolder(tab.CurrentPath);
            cm.Items.Add(miWinExp);

            cm.Items.Add(new Separator());

            var miProps = new MenuItem { Header = "ℹ 폴더 속성" };
            miProps.Click += (_, _) => ShellNative.ShowFileProperties(tab.CurrentPath, Hwnd);
            cm.Items.Add(miProps);
        }

        var miRefresh = new MenuItem { Header = "↻ 새로고침" };
        miRefresh.Click += Refresh_Click;
        cm.Items.Add(miRefresh);

        cm.IsOpen = true;
    }

    // ==================== 양방향 드래그 앤 드롭 (외부 탐색기 ↔ Oexplorer) ====================
    private void PrimaryListView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _isDragging = false;
    }

    private void PrimaryListView_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isDragging) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var paths = GetSelectedPaths();
        if (paths.Count == 0) return;

        _isDragging = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            DragDrop.DoDragDrop(PrimaryListView, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        finally
        {
            _isDragging = false;
        }
    }

    private void FileList_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = e.KeyStates.HasFlag(DragDropKeyStates.ControlKey) ? DragDropEffects.Copy : DragDropEffects.Move;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void PrimaryListView_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files is null || files.Length == 0) return;

        string? destDir = _vm.ActiveTab?.IsNormalDirectory == true ? _vm.ActiveTab.CurrentPath : null;
        // 특정 폴더 아이템 위에 드롭했는지 확인
        var lvi = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (lvi?.DataContext is FileItemViewModel targetItem && targetItem.IsDirectory)
            destDir = targetItem.FullPath;

        if (string.IsNullOrEmpty(destDir) || !Directory.Exists(destDir)) return;
        ExecuteDrop(files, destDir, e.KeyStates);
    }

    private void SecondaryListView_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files is null || files.Length == 0) return;

        string? destDir = _vm.SecondaryTab?.IsNormalDirectory == true ? _vm.SecondaryTab.CurrentPath : null;
        var lvi = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (lvi?.DataContext is FileItemViewModel targetItem && targetItem.IsDirectory)
            destDir = targetItem.FullPath;

        if (string.IsNullOrEmpty(destDir) || !Directory.Exists(destDir)) return;
        ExecuteDrop(files, destDir, e.KeyStates);
    }

    private void SidebarItem_DragOver(object sender, DragEventArgs e) => FileList_DragOver(sender, e);

    private void SidebarItem_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (sender is Button btn && btn.Tag is string destDir && Directory.Exists(destDir))
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files is not null && files.Length > 0)
                ExecuteDrop(files, destDir, e.KeyStates);
        }
    }

    private void ExecuteDrop(string[] files, string destDir, DragDropKeyStates keys)
    {
        // 같은 볼륨은 기본 이동, 다른 볼륨은 기본 복사 (Ctrl=복사, Shift=이동 강제)
        bool sameVol = string.Equals(Path.GetPathRoot(files[0]), Path.GetPathRoot(destDir), StringComparison.OrdinalIgnoreCase);
        bool copy = keys.HasFlag(DragDropKeyStates.ControlKey) || (!keys.HasFlag(DragDropKeyStates.ShiftKey) && !sameVol);

        bool ok = copy
            ? ShellFileOps.CopyItems(files, destDir, Hwnd)
            : ShellFileOps.MoveItems(files, destDir, Hwnd);

        if (ok)
        {
            _vm.ActiveTab?.Refresh();
            _vm.SecondaryTab?.Refresh();
        }
    }

    // ==================== 듀얼 패널 좌측/우측 전용 네비게이션 ====================
    private void PrimaryPane_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        => SetActivePane(false);

    private void SecondaryPane_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        => SetActivePane(true);

    private void PrimaryBack_Click(object sender, RoutedEventArgs e) { SetActivePane(false); _vm.ActiveTab?.GoBack(); }
    private void PrimaryForward_Click(object sender, RoutedEventArgs e) { SetActivePane(false); _vm.ActiveTab?.GoForward(); }
    private void PrimaryUp_Click(object sender, RoutedEventArgs e) { SetActivePane(false); _vm.ActiveTab?.GoUp(); }
    private void PrimaryThisPc_Click(object sender, RoutedEventArgs e) { SetActivePane(false); _vm.ActiveTab?.Navigate(TabViewModel.ThisPcPath); }
    private void PrimaryRefresh_Click(object sender, RoutedEventArgs e) { SetActivePane(false); _vm.ActiveTab?.Refresh(); }

    private void PrimarySyncFromSecondary_Click(object sender, RoutedEventArgs e)
    {
        SetActivePane(false);
        if (_vm.SecondaryTab is not null)
            _vm.ActiveTab?.Navigate(_vm.SecondaryTab.CurrentPath);
    }

    private void PrimaryMiniAddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SetActivePane(false);
            _vm.ActiveTab?.Navigate(PrimaryMiniAddressBox.Text.Trim());
            e.Handled = true;
        }
    }

    private void SecondaryBack_Click(object sender, RoutedEventArgs e) { SetActivePane(true); _vm.SecondaryTab?.GoBack(); }
    private void SecondaryForward_Click(object sender, RoutedEventArgs e) { SetActivePane(true); _vm.SecondaryTab?.GoForward(); }
    private void SecondaryUp_Click(object sender, RoutedEventArgs e) { SetActivePane(true); _vm.SecondaryTab?.GoUp(); }
    private void SecondaryThisPc_Click(object sender, RoutedEventArgs e) { SetActivePane(true); _vm.SecondaryTab?.Navigate(TabViewModel.ThisPcPath); }
    private void SecondaryRefresh_Click(object sender, RoutedEventArgs e) { SetActivePane(true); _vm.SecondaryTab?.Refresh(); }

    private void SecondarySyncFromPrimary_Click(object sender, RoutedEventArgs e)
    {
        SetActivePane(true);
        if (_vm.ActiveTab is not null)
            _vm.SecondaryTab?.Navigate(_vm.ActiveTab.CurrentPath);
    }

    private void SecondaryDriveCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetActivePane(true);
        if (e.ClickCount >= 2 && sender is FrameworkElement fe && fe.Tag is string root)
            _vm.SecondaryTab?.Navigate(root);
    }

    private void SecondaryColumnHeader_Click(object sender, RoutedEventArgs e)
    {
        SetActivePane(true);
        if (e.OriginalSource is GridViewColumnHeader hdr && hdr.Role != GridViewColumnHeaderRole.Padding)
        {
            var col = ParseSortColumnFromHeader(hdr.Content);
            if (col.HasValue) _vm.SecondaryTab?.ApplySort(col.Value);
        }
    }

    private void SecondaryAddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SetActivePane(true);
            _vm.SecondaryTab?.Navigate(SecondaryAddressBox.Text.Trim());
            e.Handled = true;
        }
    }

    private void SecondaryListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSecondaryFocused)
        {
            UpdateSelectionStatus();
            _vm.UpdatePreviewFor(SecondaryListView.SelectedItem as FileItemViewModel);
        }
    }

    private void SecondaryListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        SetActivePane(true);
        if (SecondaryListView.SelectedItem is FileItemViewModel item)
        {
            if (item.IsDirectory) _vm.SecondaryTab?.Navigate(item.FullPath);
            else ShellNative.OpenFile(item.FullPath);
        }
    }

    private void SecondaryListView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        SetActivePane(true);
        _dragStartPoint = e.GetPosition(null);
        _isDragging = false;
    }

    private void SecondaryListView_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isDragging) return;
        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var paths = SecondaryListView.SelectedItems.OfType<FileItemViewModel>().Select(i => i.FullPath).ToList();
        if (paths.Count == 0) return;

        _isDragging = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            DragDrop.DoDragDrop(SecondaryListView, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        finally
        {
            _isDragging = false;
        }
    }

    private void SecondaryListView_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        SetActivePane(true);
        var lvi = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (lvi is not null && lvi.DataContext is FileItemViewModel)
        {
            if (!lvi.IsSelected)
            {
                SecondaryListView.SelectedItems.Clear();
                lvi.IsSelected = true;
            }
            var paths = SecondaryListView.SelectedItems.OfType<FileItemViewModel>().Select(i => i.FullPath).ToList();
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            var hooks = new ShellContextMenu.ContextMenuHooks(
                IsAnyPinned: ps => _vm.IsAnyPinned(ps),
                OnPin: ps => _vm.PinItems(ps),
                OnUnpin: ps => _vm.UnpinItems(ps),
                OnOpenInNewTab: dir => _vm.CreateTab(dir)
            );
            if (ShellContextMenu.ShowForPaths(this, paths, shift, hooks))
            {
                _vm.SyncWindowsQuickAccess(paths);
                e.Handled = true;
                return;
            }
        }
        ShowBackgroundContextMenuFor(_vm.SecondaryTab);
        e.Handled = true;
    }

    // ==================== 단축키 (Windows 11 탐색기 100% 호환) ====================
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool typingInBox = Keyboard.FocusedElement is TextBox;
        var mod = Keyboard.Modifiers;

        // 전역 단축키 (입력창에 있어도 작동)
        if (mod == ModifierKeys.Control && e.Key == Key.T) { NewTab_Click(this, e); e.Handled = true; return; }
        if (mod == ModifierKeys.Control && e.Key == Key.W) { if (_vm.ActiveTab is not null) _vm.CloseTab(_vm.ActiveTab); e.Handled = true; return; }
        if ((mod == ModifierKeys.Control && (e.Key == Key.F || e.Key == Key.K)) || e.Key == Key.F3 && mod == ModifierKeys.Control)
        {
            SearchTextBox.Focus();
            SearchTextBox.SelectAll();
            e.Handled = true;
            return;
        }
        if ((mod == ModifierKeys.Control && e.Key == Key.L) || (mod == ModifierKeys.Alt && e.Key == Key.D))
        {
            EnterAddressEditMode();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F3 && mod == ModifierKeys.None) { _vm.IsDualPane = !_vm.IsDualPane; e.Handled = true; return; }
        if (mod == ModifierKeys.Alt && e.Key == Key.P) { _vm.IsPreviewVisible = !_vm.IsPreviewVisible; e.Handled = true; return; }
        if (e.Key == Key.F5) { Refresh_Click(this, e); e.Handled = true; return; }
        if (mod == ModifierKeys.Alt && e.SystemKey == Key.Left) { Back_Click(this, e); e.Handled = true; return; }
        if (mod == ModifierKeys.Alt && e.SystemKey == Key.Right) { Forward_Click(this, e); e.Handled = true; return; }
        if (mod == ModifierKeys.Alt && e.SystemKey == Key.Up) { Up_Click(this, e); e.Handled = true; return; }

        if (typingInBox) return;

        // 파일 리스트 단축키
        if (e.Key == Key.Enter)
        {
            if (mod == ModifierKeys.Alt) { Properties_Click(this, e); }
            else { OpenSelectedItem(openContainingFolder: mod == ModifierKeys.Control); }
            e.Handled = true;
        }
        else if (e.Key == Key.Back) { Up_Click(this, e); e.Handled = true; }
        else if (e.Key == Key.F2) { Rename_Click(this, e); e.Handled = true; }
        else if (e.Key == Key.Delete) { DeleteSelected(permanent: mod.HasFlag(ModifierKeys.Shift)); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.C) { Copy_Click(this, e); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.X) { Cut_Click(this, e); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.V) { Paste_Click(this, e); e.Handled = true; }
        else if (mod == ModifierKeys.Control && e.Key == Key.D) { PinSelected_Click(this, e); e.Handled = true; }
        else if (mod == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.N) { NewFolder_Click(this, e); e.Handled = true; }
        else if (mod == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
        {
            var paths = GetSelectedPaths();
            if (paths.Count > 0) Clipboard.SetText(string.Join(Environment.NewLine, paths));
            e.Handled = true;
        }
        else if (mod == ModifierKeys.Alt && e.SystemKey == Key.Enter)
        {
            Properties_Click(this, e);
            e.Handled = true;
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _vm.Settings.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _vm.Settings.WindowWidth = Width;
            _vm.Settings.WindowHeight = Height;
        }
        if (SidebarCol.ActualWidth >= 150)
            _vm.Settings.SidebarWidth = SidebarCol.ActualWidth;
        if (_vm.IsPreviewVisible && PreviewPaneCol.ActualWidth >= 180)
            _vm.Settings.PreviewWidth = PreviewPaneCol.ActualWidth;
        if (_vm.IsDualPane && PrimaryPaneCol.ActualWidth > 0 && SecondaryPaneCol.ActualWidth > 0)
        {
            double total = PrimaryPaneCol.ActualWidth + SecondaryPaneCol.ActualWidth;
            _vm.Settings.DualPanePrimaryRatio = PrimaryPaneCol.ActualWidth / total;
            _vm.Settings.DualPaneSecondaryRatio = SecondaryPaneCol.ActualWidth / total;
        }
        _vm.SaveSession();
        _vm.Dispose();
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T t) return t;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }
}
