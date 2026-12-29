using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using Oexplorer.App.Interop;
using Oexplorer.App.Services;
using Oexplorer.Core.Indexing;
using Oexplorer.Core.Models;
using Oexplorer.Core.Settings;

namespace Oexplorer.App.ViewModels;

public sealed record SidebarLocation(string IconGlyph, string Name, string Path, bool IsFile = false);

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AppSettings _settings;
    private readonly FileIndex _fileIndex;
    private readonly IndexWatcher _watcher;
    private readonly ContentIndex _contentIndex;
    private readonly IconAndThumbCache _iconCache;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _previewCts;

    private TabViewModel? _activeTab;
    private TabViewModel? _secondaryTab;
    private bool _isDualPane;
    private bool _isPreviewVisible;
    private bool _isScanning;
    private string _indexStatusText = "인덱스 준비 중...";
    private string _selectionStatusText = string.Empty;
    private PreviewResult? _currentPreview;
    private string _recycleBinSubtitle = "비어 있음";
    private bool _restoringSession;
    private bool _isSecondaryFocused;

    public ObservableCollection<TabViewModel> Tabs { get; } = new();
    public ObservableCollection<SidebarLocation> QuickAccessItems { get; } = new();
    public ObservableCollection<DriveSummary> Drives { get; } = new();

    public AppSettings Settings => _settings;
    public FileIndex FileIndex => _fileIndex;
    public ContentIndex ContentIndex => _contentIndex;
    public IconAndThumbCache IconCache => _iconCache;

    public MainViewModel(string? startupPath = null)
    {
        _settings = AppSettings.Load();
        _fileIndex = new FileIndex();
        _watcher = new IndexWatcher(_fileIndex, _settings);
        _contentIndex = new ContentIndex(AppPaths.ContentDb);
        _iconCache = new IconAndThumbCache();

        _isPreviewVisible = _settings.ShowPreviewPane;
        _isDualPane = _settings.DualPaneEnabled;

        _watcher.FileChanged += p =>
        {
            if (_settings.ContentIndexEnabled)
                _contentIndex.EnqueueFile(p);
        };
        _watcher.PathRemoved += p => _contentIndex.RemovePath(p);
        _watcher.Overflowed += root => { _ = RescanIndexAsync(); };

        LoadSidebarData();

        // 이전 세션(열린 탭들 + 활성 탭 + 오른쪽 듀얼패널 경로) 복원
        _restoringSession = true;
        try
        {
            if (_settings.SavedTabs.Count > 0)
            {
                foreach (var savedPath in _settings.SavedTabs)
                {
                    if (IsValidSessionPath(savedPath))
                        CreateTab(savedPath, addToTabList: true);
                }
            }

            if (Tabs.Count == 0)
            {
                CreateTab(TabViewModel.ThisPcPath, addToTabList: true);
            }

            int activeIdx = Math.Clamp(_settings.ActiveTabIndex, 0, Tabs.Count - 1);
            ActiveTab = Tabs[activeIdx];

            // 명령줄 인자(예: 폴더 우클릭 "Oexplorer로 열기")가 있으면 해당 폴더 탭 활성화/추가
            if (!string.IsNullOrWhiteSpace(startupPath) && Directory.Exists(startupPath))
            {
                string normStart = FileIndex.NormalizeDir(startupPath);
                var existing = Tabs.FirstOrDefault(t => string.Equals(t.CurrentPath, normStart, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                    ActiveTab = existing;
                else
                    ActiveTab = CreateTab(normStart, addToTabList: true);
            }

            if (_isDualPane)
            {
                string secPath = IsValidSessionPath(_settings.SecondaryPanePath)
                    ? _settings.SecondaryPanePath!
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                SecondaryTab = CreateTab(secPath, addToTabList: false);
            }
        }
        finally
        {
            _restoringSession = false;
        }

        _ = InitializeEngineAsync();
    }

    private static bool IsValidSessionPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path == TabViewModel.ThisPcPath || path == TabViewModel.RecycleBinPath) return true;
        return Directory.Exists(path);
    }

    public TabViewModel? ActiveTab
    {
        get => _activeTab;
        set
        {
            if (_activeTab != value)
            {
                if (_activeTab is not null) _activeTab.IsActive = false;
                _activeTab = value;
                if (_activeTab is not null) _activeTab.IsActive = true;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FocusedTab));
                OnPropertyChanged(nameof(SearchPlaceholder));
                SaveSession();
            }
        }
    }

    public TabViewModel? SecondaryTab
    {
        get => _secondaryTab;
        set
        {
            if (_secondaryTab != value)
            {
                _secondaryTab = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FocusedTab));
                OnPropertyChanged(nameof(SearchPlaceholder));
            }
        }
    }

    public bool IsSecondaryFocused
    {
        get => _isSecondaryFocused && _isDualPane;
        set
        {
            bool next = value && _isDualPane;
            if (_isSecondaryFocused != next)
            {
                _isSecondaryFocused = next;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FocusedTab));
                OnPropertyChanged(nameof(SearchPlaceholder));
            }
        }
    }

    public TabViewModel? FocusedTab
        => (_isDualPane && _isSecondaryFocused && _secondaryTab is not null)
            ? _secondaryTab
            : _activeTab;

    public string SearchPlaceholder
        => _isDualPane
            ? (_isSecondaryFocused ? "초고속 검색 [오른쪽 패널] (초성·ext:·size:·dm:)" : "초고속 검색 [왼쪽 패널] (초성·ext:·size:·dm:)")
            : "초고속 검색 (초성·ext:·size:·dm:)";

    public bool IsDualPane
    {
        get => _isDualPane;
        set
        {
            if (_isDualPane != value)
            {
                _isDualPane = value;
                if (!value) _isSecondaryFocused = false;
                _settings.DualPaneEnabled = value;
                _settings.Save();
                if (value && SecondaryTab is null)
                {
                    var startPath = IsValidSessionPath(_settings.SecondaryPanePath)
                        ? _settings.SecondaryPanePath!
                        : (ActiveTab?.IsNormalDirectory == true
                            ? ActiveTab.CurrentPath
                            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                    SecondaryTab = CreateTab(startPath, addToTabList: false);
                }
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSecondaryFocused));
                OnPropertyChanged(nameof(FocusedTab));
                OnPropertyChanged(nameof(SearchPlaceholder));
                SaveSession();
            }
        }
    }

    public bool IsPreviewVisible
    {
        get => _isPreviewVisible;
        set
        {
            if (_isPreviewVisible != value)
            {
                _isPreviewVisible = value;
                _settings.ShowPreviewPane = value;
                _settings.Save();
                OnPropertyChanged();
            }
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set { _isScanning = value; OnPropertyChanged(); }
    }

    public string IndexStatusText
    {
        get => _indexStatusText;
        private set { _indexStatusText = value; OnPropertyChanged(); }
    }

    public string SelectionStatusText
    {
        get => _selectionStatusText;
        set { _selectionStatusText = value; OnPropertyChanged(); }
    }

    public PreviewResult? CurrentPreview
    {
        get => _currentPreview;
        private set { _currentPreview = value; OnPropertyChanged(); }
    }

    public string RecycleBinSubtitle
    {
        get => _recycleBinSubtitle;
        private set { _recycleBinSubtitle = value; OnPropertyChanged(); }
    }

    public TabViewModel CreateTab(string path, bool addToTabList = true)
    {
        var tab = new TabViewModel(_fileIndex, _contentIndex, _iconCache, _settings, path);
        tab.StateChanged += () => SaveSession();
        if (addToTabList)
        {
            Tabs.Add(tab);
            ActiveTab = tab;
        }
        SaveSession();
        return tab;
    }

    public void CloseTab(TabViewModel tab)
    {
        if (Tabs.Count <= 1) return;
        int idx = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        tab.Dispose();
        if (ActiveTab == tab)
        {
            ActiveTab = Tabs[Math.Clamp(idx - 1, 0, Tabs.Count - 1)];
        }
        SaveSession();
    }

    public void SaveSession()
    {
        if (_restoringSession) return;
        _settings.SavedTabs = Tabs.Select(t => t.CurrentPath).ToList();
        _settings.ActiveTabIndex = ActiveTab is not null ? Math.Max(0, Tabs.IndexOf(ActiveTab)) : 0;
        if (SecondaryTab is not null)
            _settings.SecondaryPanePath = SecondaryTab.CurrentPath;
        _settings.DualPaneEnabled = _isDualPane;
        _settings.ShowPreviewPane = _isPreviewVisible;
        _settings.Save();
    }

    public void LoadSidebarData()
    {
        QuickAccessItems.Clear();
        QuickAccessItems.Add(new SidebarLocation("💻", "내 PC", TabViewModel.ThisPcPath, IsFile: false));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in _settings.PinnedFolders)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p = raw.Trim();
            bool isDir = Directory.Exists(p);
            bool isFile = !isDir && File.Exists(p);
            if (!isDir && !isFile) continue;
            if (!seen.Add(p)) continue;

            string trimmed = p.Length > 3 ? p.TrimEnd('\\') : p;
            string name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(name)) name = p;

            string glyph;
            if (isDir)
            {
                glyph = name.ToLowerInvariant() switch
                {
                    "desktop" or "바탕 화면" => "🖥",
                    "downloads" or "다운로드" => "⬇",
                    "documents" or "문서" => "📄",
                    "pictures" or "사진" => "🖼",
                    "videos" or "동영상" => "🎬",
                    "music" or "음악" => "🎵",
                    _ => "📁"
                };
            }
            else
            {
                string ext = Path.GetExtension(name).ToLowerInvariant();
                glyph = ext switch
                {
                    ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".ico" => "🖼",
                    ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".webm" => "🎬",
                    ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" => "🎵",
                    ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".egg" => "🗜",
                    ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" => "⚙",
                    ".pdf" or ".hwp" or ".hwpx" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" => "📑",
                    ".cs" or ".py" or ".js" or ".ts" or ".json" or ".xml" or ".html" or ".css" or ".cpp" or ".rs" => "💻",
                    _ => "📄"
                };
            }

            QuickAccessItems.Add(new SidebarLocation(glyph, name, p, IsFile: isFile));
        }

        RefreshDrivesAndRecycle();
    }

    public void RefreshDrivesAndRecycle()
    {
        var drives = TabViewModel.CollectDrives();
        Drives.Clear();
        foreach (var d in drives) Drives.Add(d);

        var (cnt, sz) = ShellNative.QueryRecycleBin();
        RecycleBinSubtitle = cnt > 0 ? $"{cnt:N0}개 ({PreviewService.FormatSize(sz)})" : "비어 있음";
    }

    public bool IsPinned(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string norm = NormalizePinPath(path);
        return _settings.PinnedFolders.Any(p => NormalizePinPath(p).Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsAnyPinned(IReadOnlyList<string> paths)
        => paths.Any(IsPinned);

    public void PinItem(string path) => PinItems([path]);

    public void PinItems(IEnumerable<string> paths)
    {
        bool changed = false;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p = NormalizePinPath(raw);
            if (!Directory.Exists(p) && !File.Exists(p)) continue;
            if (!_settings.PinnedFolders.Any(x => NormalizePinPath(x).Equals(p, StringComparison.OrdinalIgnoreCase)))
            {
                _settings.PinnedFolders.Add(p);
                changed = true;
            }
        }
        if (changed)
        {
            _settings.Save();
            SetOnUi(LoadSidebarData);
        }
    }

    public void PinFolder(string path) => PinItem(path);

    public void UnpinItems(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(paths.Select(NormalizePinPath), StringComparer.OrdinalIgnoreCase);
        if (_settings.PinnedFolders.RemoveAll(p => set.Contains(NormalizePinPath(p))) > 0)
        {
            _settings.Save();
            SetOnUi(LoadSidebarData);
        }
    }

    public void UnpinFolder(string path) => UnpinItems([path]);

    private static string NormalizePinPath(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        if (p.Length > 3 && p.EndsWith('\\')) p = p.TrimEnd('\\');
        return p;
    }

    /// <summary>
    /// Windows 탐색기의 빠른 액세스(System.Home.IsPinned=true)에서 새로 고정된 항목을 자동 동기화합니다.
    /// </summary>
    public void SyncWindowsQuickAccess(IReadOnlyList<string>? recentlyActedPaths = null)
    {
        Task.Run(() =>
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType is null) return;
                dynamic? shell = Activator.CreateInstance(shellType);
                dynamic? ns = shell?.NameSpace("shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}");
                if (ns is null) return;

                var winPinned = new List<string>();
                foreach (dynamic item in ns.Items())
                {
                    try
                    {
                        object? pinnedObj = item.ExtendedProperty("System.Home.IsPinned");
                        if (pinnedObj is bool b && b)
                        {
                            string p = (string)item.Path;
                            if (!string.IsNullOrWhiteSpace(p) && (Directory.Exists(p) || File.Exists(p)))
                                winPinned.Add(NormalizePinPath(p));
                        }
                    }
                    catch { }
                }

                if (recentlyActedPaths is not null && recentlyActedPaths.Count > 0)
                {
                    var winSet = new HashSet<string>(winPinned, StringComparer.OrdinalIgnoreCase);
                    var toPin = recentlyActedPaths.Where(p => winSet.Contains(NormalizePinPath(p))).ToList();
                    if (toPin.Count > 0) PinItems(toPin);
                }
            }
            catch { }
        });
    }

    private async Task InitializeEngineAsync()
    {
        bool loaded = await Task.Run(() => _fileIndex.Load(AppPaths.IndexFile));
        if (loaded && _fileIndex.TotalLiveCount > 0)
        {
            UpdateIndexStatus("⚡ 캐시 복원 완료");
            _watcher.Start(_settings.IndexedRoots);
            // 백그라운드에서 최신화 스캔 수행
            _ = Task.Delay(2500).ContinueWith(_ => _ = RescanIndexAsync(silentRebuild: true));
        }
        else
        {
            await RescanIndexAsync(silentRebuild: false);
        }

        if (_settings.ContentIndexEnabled)
        {
            _contentIndex.EnqueueRoots(_settings.ContentIndexRoots);
        }
    }

    public async Task RescanIndexAsync(bool silentRebuild = false)
    {
        _scanCts?.Cancel();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        var ct = cts.Token;

        SetOnUi(() => IsScanning = true);
        if (!silentRebuild)
            SetOnUi(() => IndexStatusText = "⚡ 초고속 인덱싱 스캔 중...");

        try
        {
            bool directLive = _fileIndex.TotalLiveCount == 0;
            var target = directLive ? _fileIndex : new FileIndex();
            _watcher.Start(_settings.IndexedRoots);
            _watcher.BeginJournal();

            await Task.Run(() =>
            {
                DiskScanner.ScanRoots(
                    target,
                    _settings.IndexedRoots,
                    _settings,
                    onProgress: (cnt, cur) =>
                    {
                        if (!silentRebuild)
                            SetOnUi(() => IndexStatusText = $"⚡ 인덱싱 중: {cnt:N0}개 스캔 ({Path.GetPathRoot(cur)})");
                    },
                    ct: ct);
            }, ct);

            if (ct.IsCancellationRequested)
            {
                if (!directLive) target.Dispose();
                return;
            }

            // 스캔 완료 후 압축 스냅샷 저장 및 라이브 반영
            await Task.Run(() =>
            {
                if (target.TotalLiveCount > 0)
                    target.Save(AppPaths.IndexFile);
                if (!directLive)
                {
                    if (target.TotalLiveCount > 0)
                        _fileIndex.Load(AppPaths.IndexFile);
                    target.Dispose();
                }
            }, ct);

            _watcher.EndJournalAndReplay();
            UpdateIndexStatus("⚡ 실시간 감시 중");
        }
        catch (OperationCanceledException) { }
        catch
        {
            SetOnUi(() => IndexStatusText = "인덱스 스캔 오류");
        }
        finally
        {
            SetOnUi(() => IsScanning = false);
        }
    }

    public void UpdateIndexStatus(string prefix)
    {
        int files = _fileIndex.LiveFileCount;
        int dirs = _fileIndex.LiveDirCount;
        string mem = PreviewService.FormatSize(_fileIndex.MemoryBytes);
        int contentCnt = _contentIndex.IndexedFileCount;
        string contentPart = _settings.ContentIndexEnabled ? $" · 본문 {contentCnt:N0}개" : "";
        SetOnUi(() => IndexStatusText = $"{prefix} · 파일 {files:N0} / 폴더 {dirs:N0} (RAM {mem}{contentPart})");
    }

    public void UpdatePreviewFor(FileItemViewModel? item)
    {
        _previewCts?.Cancel();
        if (!IsPreviewVisible || item is null)
        {
            CurrentPreview = null;
            return;
        }

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _ = Task.Run(async () =>
        {
            var res = await PreviewService.LoadAsync(item.FullPath, item.IsDirectory, cts.Token);
            if (!cts.IsCancellationRequested)
                SetOnUi(() => CurrentPreview = res);
        }, cts.Token);
    }

    private static void SetOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null) return;
        if (disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }

    public void Dispose()
    {
        SaveSession();
        _scanCts?.Cancel();
        _previewCts?.Cancel();
        foreach (var t in Tabs) t.Dispose();
        SecondaryTab?.Dispose();
        _watcher.Dispose();
        _contentIndex.Dispose();
        try
        {
            if (_fileIndex.TotalLiveCount > 0)
                _fileIndex.Save(AppPaths.IndexFile);
        }
        catch { }
        _fileIndex.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
