using System.Collections.Specialized;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Oexplorer.App.Interop;
using Oexplorer.App.Services;
using Oexplorer.App.ViewModels;
using Oexplorer.Core.Models;

namespace Oexplorer.App.Views;

public partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly MainViewModel _vm;
    private readonly ViewBase _detailsView;
    private readonly DispatcherTimer _slowRenameTimer = new();
    private Point _dragStartPoint;
    private bool _isDragging;
    private bool _canStartItemDrag;
    private ListView? _dragStartListView;
    private bool _isSecondaryFocused;
    private double _leftEdgeDragStartX;
    private double _leftEdgeDragStartPrimaryWidth;
    private double _leftEdgeDragTotalWidth;
    private ScrollViewer? _primaryListScrollViewer;
    private ScrollBar? _primaryVScrollBar;
    private ScrollBar? _primaryHScrollBar;
    private TabViewModel? _hookedPrimaryTab;
    private TabViewModel? _hookedSecondaryTab;

    // 느린 좌클릭 2번(Slow Double-Click) & 인라인 이름 바꾸기 상태
    private ListView? _slowRenameListView;
    private FileItemViewModel? _slowRenameCandidate;
    private bool _slowRenameArmedOnMouseDown;
    private Point _slowRenameMouseDownPos;
    private FileItemViewModel? _activeRenameItem;
    private ListView? _activeRenameListView;
    private bool _isCommittingRename;

    public MainWindow(string? startupPath = null)
    {
        InitializeComponent();
        _vm = new MainViewModel(startupPath);
        DataContext = _vm;
        _detailsView = PrimaryListView.View;
        _slowRenameTimer.Tick += SlowRenameTimer_Tick;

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
            HookPrimaryTabSelection(_vm.ActiveTab);
            HookSecondaryTabSelection(_vm.SecondaryTab);
            PrimaryListView.LayoutUpdated += (_, _) => UpdatePrimaryLeftEdgeSplitterPosition();
            UpdatePrimaryLeftEdgeSplitterPosition();
        };
    }

    private void HookPrimaryTabSelection(TabViewModel? tab)
    {
        if (_hookedPrimaryTab == tab) return;
        if (_hookedPrimaryTab is not null)
            _hookedPrimaryTab.DirectoryLoaded -= OnPrimaryDirectoryLoaded;
        _hookedPrimaryTab = tab;
        if (_hookedPrimaryTab is not null)
            _hookedPrimaryTab.DirectoryLoaded += OnPrimaryDirectoryLoaded;
    }

    private void HookSecondaryTabSelection(TabViewModel? tab)
    {
        if (_hookedSecondaryTab == tab) return;
        if (_hookedSecondaryTab is not null)
            _hookedSecondaryTab.DirectoryLoaded -= OnSecondaryDirectoryLoaded;
        _hookedSecondaryTab = tab;
        if (_hookedSecondaryTab is not null)
            _hookedSecondaryTab.DirectoryLoaded += OnSecondaryDirectoryLoaded;
    }

    private void OnPrimaryDirectoryLoaded(string? pendingSelectPath)
    {
        UpdateSelectionStatus();
        if (!string.IsNullOrWhiteSpace(pendingSelectPath))
            TrySelectPathInListView(PrimaryListView, _vm.ActiveTab, pendingSelectPath);
    }

    private void OnSecondaryDirectoryLoaded(string? pendingSelectPath)
    {
        if (_isSecondaryFocused) UpdateSelectionStatus();
        if (!string.IsNullOrWhiteSpace(pendingSelectPath))
            TrySelectPathInListView(SecondaryListView, _vm.SecondaryTab, pendingSelectPath);
    }

    private void TrySelectPathInListView(ListView lv, TabViewModel? tab, string fullPath)
    {
        if (tab is null) return;
        var match = tab.Items.FirstOrDefault(i => string.Equals(i.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            lv.SelectedItems.Clear();
            lv.SelectedItem = match;
            lv.ScrollIntoView(match);
            if (lv.ItemContainerGenerator.ContainerFromItem(match) is ListViewItem lvi)
                lvi.Focus();
            else
                lv.Focus();
            UpdateSelectionStatus();
        }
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
        if (_vm.Settings.SidebarWidth >= 140 && _vm.Settings.SidebarWidth <= 460)
            SidebarCol.Width = new GridLength(_vm.Settings.SidebarWidth);

        if (_vm.IsDualPane)
        {
            double pRatio = _vm.Settings.DualPanePrimaryRatio > 0.05 ? _vm.Settings.DualPanePrimaryRatio : 1.0;
            double sRatio = _vm.Settings.DualPaneSecondaryRatio > 0.05 ? _vm.Settings.DualPaneSecondaryRatio : 1.0;
            PrimaryPaneCol.MinWidth = 150;
            PrimaryPaneCol.Width = new GridLength(pRatio, GridUnitType.Star);
            DualSplitterCol.Width = new GridLength(8);
            SecondaryPaneCol.MinWidth = 150;
            SecondaryPaneCol.Width = new GridLength(sRatio, GridUnitType.Star);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, EnsureDualPaneNameColumnsVisible);
        }
        else
        {
            _isSecondaryFocused = false;
            PrimaryPaneCol.MinWidth = 150;
            PrimaryPaneCol.Width = new GridLength(1, GridUnitType.Star);
            DualSplitterCol.Width = new GridLength(0);
            SecondaryPaneCol.MinWidth = 0;
            SecondaryPaneCol.Width = new GridLength(0);
        }

        if (_vm.IsPreviewVisible)
        {
            PreviewSplitterCol.Width = new GridLength(6);
            PreviewPaneCol.MinWidth = 180;
            double pw = _vm.Settings.PreviewWidth >= 180 && _vm.Settings.PreviewWidth <= 540 ? _vm.Settings.PreviewWidth : 280;
            PreviewPaneCol.Width = new GridLength(pw);
        }
        else
        {
            PreviewSplitterCol.Width = new GridLength(0);
            PreviewPaneCol.MinWidth = 0;
            PreviewPaneCol.Width = new GridLength(0);
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdatePrimaryLeftEdgeSplitterPosition);
    }

    private void UpdatePrimaryLeftEdgeSplitterPosition()
    {
        if (!_vm.IsDualPane || _vm.ActiveTab?.IsThisPc == true)
        {
            if (PrimaryLeftEdgeSplitterThumb.Visibility != Visibility.Collapsed)
                PrimaryLeftEdgeSplitterThumb.Visibility = Visibility.Collapsed;
            return;
        }

        if (_primaryListScrollViewer is null || !PrimaryListView.IsAncestorOf(_primaryListScrollViewer))
        {
            _primaryListScrollViewer = FindVisualDescendant<ScrollViewer>(PrimaryListView);
            _primaryVScrollBar = _primaryListScrollViewer?.Template?.FindName("PART_VerticalScrollBar", _primaryListScrollViewer) as ScrollBar;
            _primaryHScrollBar = _primaryListScrollViewer?.Template?.FindName("PART_HorizontalScrollBar", _primaryListScrollViewer) as ScrollBar;
        }

        bool hasVBar = _primaryVScrollBar is { Visibility: Visibility.Visible, ActualWidth: > 0 }
            && _primaryListScrollViewer is { ComputedVerticalScrollBarVisibility: Visibility.Visible };
        if (!hasVBar)
        {
            if (PrimaryLeftEdgeSplitterThumb.Visibility != Visibility.Collapsed)
                PrimaryLeftEdgeSplitterThumb.Visibility = Visibility.Collapsed;
            return;
        }

        double rightOffset = Math.Max(0, _primaryVScrollBar!.ActualWidth - 2);
        double bottomOffset = _primaryHScrollBar is { Visibility: Visibility.Visible, ActualHeight: > 0 }
            ? _primaryHScrollBar.ActualHeight
            : 0;
        var targetMargin = new Thickness(0, 0, rightOffset, bottomOffset);

        if (PrimaryLeftEdgeSplitterThumb.Margin != targetMargin)
            PrimaryLeftEdgeSplitterThumb.Margin = targetMargin;
        if (PrimaryLeftEdgeSplitterThumb.Visibility != Visibility.Visible)
            PrimaryLeftEdgeSplitterThumb.Visibility = Visibility.Visible;
    }

    private void PrimaryLeftEdgeSplitter_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (!_vm.IsDualPane) return;
        _leftEdgeDragStartX = Mouse.GetPosition(DualPaneHostGrid).X;
        _leftEdgeDragStartPrimaryWidth = PrimaryPaneCol.ActualWidth;
        _leftEdgeDragTotalWidth = PrimaryPaneCol.ActualWidth + SecondaryPaneCol.ActualWidth;
    }

    private void PrimaryLeftEdgeSplitter_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!_vm.IsDualPane || _leftEdgeDragTotalWidth <= 0) return;

        double currentX = Mouse.GetPosition(DualPaneHostGrid).X;
        double delta = currentX - _leftEdgeDragStartX;
        double minPrimary = Math.Max(150, PrimaryPaneCol.MinWidth);
        double minSecondary = Math.Max(150, SecondaryPaneCol.MinWidth);
        double maxPrimary = Math.Max(minPrimary, _leftEdgeDragTotalWidth - minSecondary);
        double newPrimary = Math.Clamp(_leftEdgeDragStartPrimaryWidth + delta, minPrimary, maxPrimary);

        double pRatio = newPrimary / _leftEdgeDragTotalWidth;
        PrimaryPaneCol.Width = new GridLength(pRatio, GridUnitType.Star);
        SecondaryPaneCol.Width = new GridLength(1.0 - pRatio, GridUnitType.Star);
    }

    private void PrimaryLeftEdgeSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        DualPaneSplitter_DragCompleted(sender, e);
    }

    private void EnsureDualPaneNameColumnsVisible()
    {
        if (!_vm.IsDualPane) return;

        double primaryAvail = PrimaryPaneCol.ActualWidth;
        if (primaryAvail > 160 && PrimaryNameColumn.ActualWidth > primaryAvail - 85)
        {
            PrimaryNameColumn.Width = Math.Max(140, Math.Min(240, primaryAvail - 110));
        }

        double secondaryAvail = SecondaryPaneCol.ActualWidth;
        if (secondaryAvail > 160 && SecondaryNameColumn.ActualWidth > secondaryAvail - 85)
        {
            SecondaryNameColumn.Width = Math.Max(140, Math.Min(240, secondaryAvail - 110));
        }
    }

    private void SidebarSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (SidebarCol.ActualWidth >= 140)
        {
            _vm.Settings.SidebarWidth = SidebarCol.ActualWidth;
            _vm.Settings.Save();
        }
    }

    private void DualPaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!_vm.IsDualPane) return;
        double pWidth = PrimaryPaneCol.ActualWidth;
        double sWidth = SecondaryPaneCol.ActualWidth;
        double total = pWidth + sWidth;
        if (total <= 0) return;

        double pRatio = Math.Clamp(pWidth / total, 0.1, 0.9);
        double sRatio = 1.0 - pRatio;
        _vm.Settings.DualPanePrimaryRatio = pRatio;
        _vm.Settings.DualPaneSecondaryRatio = sRatio;
        PrimaryPaneCol.Width = new GridLength(pRatio, GridUnitType.Star);
        SecondaryPaneCol.Width = new GridLength(sRatio, GridUnitType.Star);
        _vm.Settings.Save();
    }

    private void DualPaneSplitter_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.IsDualPane) return;
        _vm.Settings.DualPanePrimaryRatio = 0.5;
        _vm.Settings.DualPaneSecondaryRatio = 0.5;
        PrimaryPaneCol.Width = new GridLength(0.5, GridUnitType.Star);
        SecondaryPaneCol.Width = new GridLength(0.5, GridUnitType.Star);
        _vm.Settings.Save();
        e.Handled = true;
    }

    private void PreviewSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_vm.IsPreviewVisible && PreviewPaneCol.ActualWidth >= 180)
        {
            _vm.Settings.PreviewWidth = PreviewPaneCol.ActualWidth;
            _vm.Settings.Save();
        }
    }

    private void AttachTabHooks()
    {
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ActiveTab))
            {
                CancelPendingSlowRename();
                CancelInlineRename(restoreFocus: false);
                SetActivePane(false);
                HookPrimaryTabSelection(_vm.ActiveTab);
                ApplyViewMode(_vm.ActiveTab?.ViewMode ?? ViewModeKind.Details);
            }
            else if (e.PropertyName == nameof(MainViewModel.IsDualPane) || e.PropertyName == nameof(MainViewModel.IsPreviewVisible))
            {
                HookSecondaryTabSelection(_vm.SecondaryTab);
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
            string? created = ShellFileOps.CreateNewFolder(tab.CurrentPath, dlg.Value.Trim());
            if (!string.IsNullOrWhiteSpace(created)) tab.PendingSelectPath = created;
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
            string? created = ShellFileOps.CreateNewTextFile(tab.CurrentPath, dlg.Value.Trim());
            if (!string.IsNullOrWhiteSpace(created)) tab.PendingSelectPath = created;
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
        CancelPendingSlowRename();
        var lv = GetFocusedListView();
        var sel = lv.SelectedItems.OfType<FileItemViewModel>().ToList();
        if (sel.Count != 1) return;
        BeginInlineRename(lv, sel[0]);
    }

    // ==================== 인라인 이름 바꾸기 (우클릭 · 느린 좌클릭 2번 · F2) ====================
    private TabViewModel? GetTabForListView(ListView lv)
        => ReferenceEquals(lv, SecondaryListView) ? _vm.SecondaryTab : _vm.ActiveTab;

    private static bool CanRenameItem(TabViewModel? tab, FileItemViewModel item)
    {
        if (tab is null) return false;
        if (tab.CurrentPath == TabViewModel.ThisPcPath || tab.CurrentPath == TabViewModel.RecycleBinPath)
            return false;
        return !string.IsNullOrWhiteSpace(item.FullPath) && (File.Exists(item.FullPath) || Directory.Exists(item.FullPath));
    }

    private void CancelPendingSlowRename()
    {
        _slowRenameTimer.Stop();
        _slowRenameArmedOnMouseDown = false;
        _slowRenameCandidate = null;
        _slowRenameListView = null;
    }

    private void SlowRenameTimer_Tick(object? sender, EventArgs e)
    {
        _slowRenameTimer.Stop();
        var lv = _slowRenameListView;
        var item = _slowRenameCandidate;
        _slowRenameListView = null;
        _slowRenameCandidate = null;

        if (lv is null || item is null || !IsActive) return;
        if (lv.SelectedItems.Count == 1 && ReferenceEquals(lv.SelectedItem, item))
        {
            BeginInlineRename(lv, item);
        }
    }

    private void BeginInlineRenameByPath(ListView lv, string fullPath)
    {
        var tab = GetTabForListView(lv);
        if (tab is null) return;
        var item = tab.Items.FirstOrDefault(i => string.Equals(i.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            BeginInlineRename(lv, item);
    }

    private void BeginInlineRename(ListView lv, FileItemViewModel item)
    {
        CancelPendingSlowRename();
        var tab = GetTabForListView(lv);
        if (!CanRenameItem(tab, item)) return;

        if (_activeRenameItem is not null && !ReferenceEquals(_activeRenameItem, item))
            CommitInlineRename();

        if (ReferenceEquals(lv, SecondaryListView)) SetActivePane(true);
        else SetActivePane(false);

        if (lv.SelectedItems.Count != 1 || !ReferenceEquals(lv.SelectedItem, item))
        {
            lv.SelectedItems.Clear();
            lv.SelectedItem = item;
        }

        lv.ScrollIntoView(item);
        lv.UpdateLayout();

        _activeRenameItem = item;
        _activeRenameListView = lv;
        item.BeginRename(_vm.Settings.ShowFileExtensions);

        // 가상화/템플릿 로드 직후 TextBox 포커스를 확실히 보장
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ReferenceEquals(_activeRenameItem, item) || !item.IsRenaming) return;
            var tb = FindRenameTextBox(lv, item);
            if (tb is not null)
            {
                FocusAndSelectRenameTextBox(tb, item, selectStemOnly: !item.IsDirectory && _vm.Settings.ShowFileExtensions);
            }
            else
            {
                // 템플릿을 찾을 수 없는 예외 상황에만 다이얼로그 폴백
                item.CancelRename();
                _activeRenameItem = null;
                _activeRenameListView = null;
                RenameWithDialogFallback(lv, item);
            }
        });
    }

    private void RenameWithDialogFallback(ListView lv, FileItemViewModel item)
    {
        var dlg = new InputDialog("이름 바꾸기", "새 이름을 입력하세요:", item.Name, selectFileNameOnly: !item.IsDirectory) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Value) && dlg.Value.Trim() != item.Name)
        {
            ExecuteRenameOnDisk(lv, item, dlg.Value.Trim());
        }
    }

    private void InlineRenameTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox tb && tb.IsVisible && tb.DataContext is FileItemViewModel item && item.IsRenaming)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (item.IsRenaming && tb.IsVisible)
                {
                    FocusAndSelectRenameTextBox(tb, item, selectStemOnly: !item.IsDirectory && _vm.Settings.ShowFileExtensions);
                }
            });
        }
    }

    private static void FocusAndSelectRenameTextBox(TextBox tb, FileItemViewModel item, bool selectStemOnly)
    {
        tb.Focus();
        Keyboard.Focus(tb);
        if (selectStemOnly && !item.IsDirectory)
        {
            int dotIdx = tb.Text.LastIndexOf('.');
            if (dotIdx > 0)
            {
                tb.Select(0, dotIdx);
                return;
            }
        }
        tb.SelectAll();
    }

    private void InlineRenameTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb || tb.DataContext is not FileItemViewModel item) return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitInlineRename();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelInlineRename(restoreFocus: true);
        }
        else if (e.Key == Key.F2 && !item.IsDirectory)
        {
            // Windows 탐색기 표준: 편집 중 F2를 다시 누르면 [확장자 제외 선택] ↔ [전체 선택] 토글
            e.Handled = true;
            int dotIdx = tb.Text.LastIndexOf('.');
            if (dotIdx > 0)
            {
                if (tb.SelectionStart == 0 && tb.SelectionLength == dotIdx)
                    tb.SelectAll();
                else
                    tb.Select(0, dotIdx);
            }
            else
            {
                tb.SelectAll();
            }
        }
    }

    private void InlineRenameTextBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isCommittingRename) return;
        if (sender is TextBox tb && tb.DataContext is FileItemViewModel item && ReferenceEquals(item, _activeRenameItem) && item.IsRenaming)
        {
            CommitInlineRename();
        }
    }

    private void CommitInlineRename()
    {
        if (_isCommittingRename) return;
        var item = _activeRenameItem;
        var lv = _activeRenameListView;
        if (item is null || lv is null) return;

        _isCommittingRename = true;
        try
        {
            string raw = (item.EditName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(raw))
            {
                FinishRenameState(lv, item, restoreFocus: true);
                return;
            }

            string targetName = raw;
            if (!item.IsDirectory && !_vm.Settings.ShowFileExtensions && !string.IsNullOrEmpty(item.Extension))
            {
                if (!targetName.EndsWith(item.Extension, StringComparison.OrdinalIgnoreCase))
                    targetName += item.Extension;
            }

            if (string.Equals(targetName, item.Name, StringComparison.Ordinal))
            {
                FinishRenameState(lv, item, restoreFocus: true);
                return;
            }

            if (!IsValidWindowsFileName(targetName, out string reason))
            {
                MessageBox.Show(this, reason, "이름 바꾸기", MessageBoxButton.OK, MessageBoxImage.Warning);
                // 편집 상태 유지 및 재포커스
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    var tb = FindRenameTextBox(lv, item);
                    if (tb is not null) FocusAndSelectRenameTextBox(tb, item, selectStemOnly: false);
                });
                return;
            }

            ExecuteRenameOnDisk(lv, item, targetName);
        }
        finally
        {
            _isCommittingRename = false;
        }
    }

    private void ExecuteRenameOnDisk(ListView lv, FileItemViewModel item, string targetName)
    {
        string oldPath = item.FullPath;
        string? parentDir = Path.GetDirectoryName(oldPath);
        string newPath = string.IsNullOrEmpty(parentDir) ? targetName : Path.Combine(parentDir, targetName);

        bool ok = ShellFileOps.RenameItem(oldPath, targetName, Hwnd);
        if (ok)
        {
            item.ApplyRenamed(targetName, newPath, _vm.Settings.ShowFileExtensions);
            _activeRenameItem = null;
            _activeRenameListView = null;

            var activeTab = _vm.ActiveTab;
            var secTab = _vm.SecondaryTab;
            var ownerTab = GetTabForListView(lv);

            if (ownerTab is not null && !ownerTab.IsSearchMode)
            {
                ownerTab.PendingSelectPath = newPath;
                ownerTab.Refresh();
            }
            else
            {
                ownerTab?.FlushDeferredRefresh();
                RestoreFocusToListViewItem(lv, item);
            }

            var otherTab = ReferenceEquals(ownerTab, activeTab) ? secTab : activeTab;
            if (otherTab is not null && !otherTab.IsSearchMode &&
                string.Equals(otherTab.CurrentPath, parentDir, StringComparison.OrdinalIgnoreCase))
            {
                otherTab.Refresh();
            }
        }
        else
        {
            FinishRenameState(lv, item, restoreFocus: true);
        }
    }

    private void CancelInlineRename(bool restoreFocus)
    {
        var item = _activeRenameItem;
        var lv = _activeRenameListView;
        if (item is null) return;
        FinishRenameState(lv, item, restoreFocus);
    }

    private void FinishRenameState(ListView? lv, FileItemViewModel item, bool restoreFocus)
    {
        item.CancelRename();
        _activeRenameItem = null;
        _activeRenameListView = null;
        if (lv is not null)
        {
            GetTabForListView(lv)?.FlushDeferredRefresh();
            if (restoreFocus) RestoreFocusToListViewItem(lv, item);
        }
    }

    private static void RestoreFocusToListViewItem(ListView lv, FileItemViewModel item)
    {
        if (lv.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem lvi)
            lvi.Focus();
        else
            lv.Focus();
    }

    private static bool IsValidWindowsFileName(string name, out string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            errorMessage = "파일 또는 폴더 이름을 입력해야 합니다.";
            return false;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errorMessage = "파일 이름에는 다음 문자를 사용할 수 없습니다:\n\\ / : * ? \" < > |";
            return false;
        }
        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            errorMessage = "파일 또는 폴더 이름은 마침표(.)나 공백으로 끝날 수 없습니다.";
            return false;
        }
        string stem = Path.GetFileNameWithoutExtension(name);
        if (ReservedDeviceNames.Contains(stem))
        {
            errorMessage = $"'{name}'은(는) Windows 예약 장치 이름이므로 사용할 수 없습니다.";
            return false;
        }
        errorMessage = string.Empty;
        return true;
    }

    private static bool IsInsideRenameTextBox(DependencyObject? source)
    {
        var tb = FindAncestor<TextBox>(source);
        return tb is not null && tb.DataContext is FileItemViewModel;
    }

    private static TextBox? FindRenameTextBox(ListView lv, FileItemViewModel item)
    {
        if (lv.ItemContainerGenerator.ContainerFromItem(item) is not DependencyObject container)
            return null;
        return FindVisualDescendant<TextBox>(container, tb => tb.DataContext is FileItemViewModel);
    }

    private static T? FindVisualDescendant<T>(DependencyObject root, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (predicate is null || predicate(match)))
                return match;
            var found = FindVisualDescendant(child, predicate);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        CancelPendingSlowRename();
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

    // ==================== 리스트 상호작용 (선택, 더블클릭, 느린 2번 클릭, 진짜 Windows 셸 우클릭 메뉴) ====================
    private void PrimaryListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CancelPendingSlowRename();
        UpdateSelectionStatus();
        var item = PrimaryListView.SelectedItem as FileItemViewModel;
        _vm.UpdatePreviewFor(item);
    }

    private static bool IsNonItemInteractionElement(DependencyObject? source)
    {
        return FindAncestor<Thumb>(source) is not null
            || FindAncestor<GridViewColumnHeader>(source) is not null
            || FindAncestor<ScrollBar>(source) is not null;
    }

    private void PrimaryListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (_activeRenameItem is not null || IsInsideRenameTextBox(source))
            return;
        if (IsNonItemInteractionElement(source) || FindAncestor<ListViewItem>(source) is null)
            return;
        CancelPendingSlowRename();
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
        if (IsInsideRenameTextBox(e.OriginalSource as DependencyObject))
            return;
        CancelPendingSlowRename();
        if (_activeRenameItem is not null) CommitInlineRename();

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
            bool canRename = paths.Count == 1 && CanRenameItem(_vm.ActiveTab, clickedItem);
            var hooks = new ShellContextMenu.ContextMenuHooks(
                IsAnyPinned: ps => _vm.IsAnyPinned(ps),
                OnPin: ps => _vm.PinItems(ps),
                OnUnpin: ps => _vm.UnpinItems(ps),
                OnOpenInNewTab: dir => _vm.CreateTab(dir),
                OnRename: canRename
                    ? targetPath => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => BeginInlineRenameByPath(PrimaryListView, targetPath))
                    : null,
                RenameMenuText: "✏ 이름 바꾸기 (F2)"
            );
            // 진짜 Windows 셸 컨텍스트 메뉴 표시 + 이름 바꾸기/빠른 액세스 고정 상단 주입 + Windows 셸 즐겨찾기 고정 자동 동기화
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

    // ==================== 양방향 드래그 앤 드롭 & 느린 2번 클릭 감지 ====================
    private void HandleListViewPreviewMouseLeftButtonDown(ListView lv, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (IsInsideRenameTextBox(source))
        {
            _isDragging = false;
            _canStartItemDrag = false;
            _dragStartListView = null;
            return;
        }

        // 컬럼 헤더·리사이즈 그립(Thumb)·스크롤바 드래그 시 파일 DragDrop이 가로채지 않도록 즉시 제외
        if (IsNonItemInteractionElement(source))
        {
            CancelPendingSlowRename();
            _isDragging = false;
            _canStartItemDrag = false;
            _dragStartListView = null;
            return;
        }

        var lvi = FindAncestor<ListViewItem>(source);
        var clickedItem = lvi?.DataContext as FileItemViewModel;

        if (_activeRenameItem is not null && !ReferenceEquals(_activeRenameItem, clickedItem))
        {
            CommitInlineRename();
        }

        _dragStartPoint = e.GetPosition(null);
        _isDragging = false;
        _canStartItemDrag = lvi is not null && clickedItem is not null;
        _dragStartListView = _canStartItemDrag ? lv : null;

        if (e.ClickCount >= 2)
        {
            CancelPendingSlowRename();
            return;
        }

        var tab = GetTabForListView(lv);
        if (IsActive &&
            lv.IsKeyboardFocusWithin &&
            Keyboard.Modifiers == ModifierKeys.None &&
            lvi is not null &&
            clickedItem is not null &&
            lvi.IsSelected &&
            lv.SelectedItems.Count == 1 &&
            CanRenameItem(tab, clickedItem))
        {
            _slowRenameTimer.Stop();
            _slowRenameArmedOnMouseDown = true;
            _slowRenameCandidate = clickedItem;
            _slowRenameListView = lv;
            _slowRenameMouseDownPos = e.GetPosition(lv);
        }
        else
        {
            CancelPendingSlowRename();
        }
    }

    private void HandleListViewPreviewMouseLeftButtonUp(ListView lv, MouseButtonEventArgs e)
    {
        _canStartItemDrag = false;
        _dragStartListView = null;

        if (IsInsideRenameTextBox(e.OriginalSource as DependencyObject))
            return;

        if (!_slowRenameArmedOnMouseDown) return;
        _slowRenameArmedOnMouseDown = false;

        var candidate = _slowRenameCandidate;
        var targetLv = _slowRenameListView;
        if (_isDragging || candidate is null || !ReferenceEquals(targetLv, lv))
        {
            CancelPendingSlowRename();
            return;
        }

        var upPos = e.GetPosition(lv);
        if (Math.Abs(upPos.X - _slowRenameMouseDownPos.X) >= SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(upPos.Y - _slowRenameMouseDownPos.Y) >= SystemParameters.MinimumVerticalDragDistance)
        {
            CancelPendingSlowRename();
            return;
        }

        if (lv.SelectedItems.Count == 1 && ReferenceEquals(lv.SelectedItem, candidate) && CanRenameItem(GetTabForListView(lv), candidate))
        {
            int delayMs = Math.Clamp((int)GetDoubleClickTime(), 280, 500);
            _slowRenameTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            _slowRenameTimer.Start();
        }
        else
        {
            CancelPendingSlowRename();
        }
    }

    private void HandleListViewPreviewMouseMove(ListView lv, MouseEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (_activeRenameItem is not null || IsInsideRenameTextBox(source)) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _canStartItemDrag = false;
            _dragStartListView = null;
            return;
        }
        if (!_canStartItemDrag || !ReferenceEquals(_dragStartListView, lv) || _isDragging) return;
        if (IsNonItemInteractionElement(source))
        {
            _canStartItemDrag = false;
            _dragStartListView = null;
            return;
        }

        var pos = e.GetPosition(null);
        if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        CancelPendingSlowRename();
        var paths = lv.SelectedItems.OfType<FileItemViewModel>().Select(i => i.FullPath).ToList();
        if (paths.Count == 0) return;

        _canStartItemDrag = false;
        _dragStartListView = null;
        _isDragging = true;
        try
        {
            var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
            DragDrop.DoDragDrop(lv, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        finally
        {
            _isDragging = false;
        }
    }

    private void PrimaryListView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        HandleListViewPreviewMouseLeftButtonDown(PrimaryListView, e);
    }

    private void PrimaryListView_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        HandleListViewPreviewMouseLeftButtonUp(PrimaryListView, e);
    }

    private void PrimaryListView_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        HandleListViewPreviewMouseMove(PrimaryListView, e);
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
        CancelPendingSlowRename();
        if (_isSecondaryFocused)
        {
            UpdateSelectionStatus();
            _vm.UpdatePreviewFor(SecondaryListView.SelectedItem as FileItemViewModel);
        }
    }

    private void SecondaryListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (_activeRenameItem is not null || IsInsideRenameTextBox(source))
            return;
        if (IsNonItemInteractionElement(source) || FindAncestor<ListViewItem>(source) is null)
            return;
        CancelPendingSlowRename();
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
        HandleListViewPreviewMouseLeftButtonDown(SecondaryListView, e);
    }

    private void SecondaryListView_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        HandleListViewPreviewMouseLeftButtonUp(SecondaryListView, e);
    }

    private void SecondaryListView_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        HandleListViewPreviewMouseMove(SecondaryListView, e);
    }

    private void SecondaryListView_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideRenameTextBox(e.OriginalSource as DependencyObject))
            return;
        CancelPendingSlowRename();
        if (_activeRenameItem is not null) CommitInlineRename();

        SetActivePane(true);
        var lvi = FindAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (lvi is not null && lvi.DataContext is FileItemViewModel clickedItem)
        {
            if (!lvi.IsSelected)
            {
                SecondaryListView.SelectedItems.Clear();
                lvi.IsSelected = true;
            }
            var paths = SecondaryListView.SelectedItems.OfType<FileItemViewModel>().Select(i => i.FullPath).ToList();
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            bool canRename = paths.Count == 1 && CanRenameItem(_vm.SecondaryTab, clickedItem);
            var hooks = new ShellContextMenu.ContextMenuHooks(
                IsAnyPinned: ps => _vm.IsAnyPinned(ps),
                OnPin: ps => _vm.PinItems(ps),
                OnUnpin: ps => _vm.UnpinItems(ps),
                OnOpenInNewTab: dir => _vm.CreateTab(dir),
                OnRename: canRename
                    ? targetPath => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => BeginInlineRenameByPath(SecondaryListView, targetPath))
                    : null,
                RenameMenuText: "✏ 이름 바꾸기 (F2)"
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
        if (_activeRenameItem is not null) return;
        CancelPendingSlowRename();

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
        _slowRenameTimer.Stop();
        _vm.Settings.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            _vm.Settings.WindowWidth = Width;
            _vm.Settings.WindowHeight = Height;
        }
        if (SidebarCol.ActualWidth >= 140)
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
