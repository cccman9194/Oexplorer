using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Windows;
using Oexplorer.App.Interop;
using Oexplorer.App.Services;
using Oexplorer.Core.Indexing;
using Oexplorer.Core.Models;
using Oexplorer.Core.Settings;

namespace Oexplorer.App.ViewModels;

public sealed record BreadcrumbSegment(string Name, string FullPath);

public sealed class TabViewModel : INotifyPropertyChanged, IDisposable
{
    public const string ThisPcPath = "::THISPC";
    public const string RecycleBinPath = "::RECYCLE";

    private readonly FileIndex _index;
    private readonly ContentIndex? _contentIndex;
    private readonly IconAndThumbCache _iconCache;
    private readonly AppSettings _settings;

    private readonly Stack<string> _backStack = new();
    private readonly Stack<string> _forwardStack = new();

    private FileSystemWatcher? _dirWatcher;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _viewThumbCts;

    private string _currentPath = ThisPcPath;
    private string _title = "내 PC";
    private bool _isActive;
    private string _searchText = string.Empty;
    private bool _searchGlobal;
    private bool _searchContent;
    private bool _isSearchMode;
    private bool _isLoading;
    private SortColumn _sortColumn = SortColumn.Name;
    private bool _sortDescending;
    private ViewModeKind _viewMode = ViewModeKind.Details;
    private double _lastSearchMs;
    private int _totalMatches;
    private string _searchBadgeText = string.Empty;
    private string? _pendingSelectPath;
    private bool _deferredRefresh;

    public ObservableCollection<FileItemViewModel> Items { get; } = new();
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs { get; } = new();
    public ObservableCollection<DriveSummary> ThisPcDrives { get; } = new();

    public event Action? StateChanged;
    public event Action<string?>? DirectoryLoaded;

    public string? PendingSelectPath
    {
        get => _pendingSelectPath;
        set => _pendingSelectPath = value;
    }

    public bool HasActiveInlineRename => Items.Any(i => i.IsRenaming);

    public void FlushDeferredRefresh()
    {
        if (!_deferredRefresh) return;
        _deferredRefresh = false;
        if (!IsSearchMode) _ = LoadDirectoryAsync();
    }

    public TabViewModel(FileIndex index, ContentIndex? contentIndex, IconAndThumbCache iconCache, AppSettings settings, string initialPath)
    {
        _index = index;
        _contentIndex = contentIndex;
        _iconCache = iconCache;
        _settings = settings;
        _searchGlobal = settings.SearchGlobalByDefault;
        if (Enum.TryParse<ViewModeKind>(settings.DefaultViewMode, out var vm))
            _viewMode = vm;

        Navigate(initialPath, recordHistory: false);
    }

    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            _currentPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AddressDisplay));
            OnPropertyChanged(nameof(IsThisPc));
            OnPropertyChanged(nameof(IsNormalDirectory));
        }
    }

    public string AddressDisplay => CurrentPath switch
    {
        ThisPcPath => "내 PC",
        RecycleBinPath => "휴지통",
        _ => CurrentPath
    };

    public bool IsThisPc => CurrentPath == ThisPcPath && !IsSearchMode;
    public bool IsNormalDirectory => !IsThisPc && CurrentPath != RecycleBinPath && Directory.Exists(CurrentPath);

    public string Title
    {
        get => _title;
        private set { _title = value; OnPropertyChanged(); }
    }

    public bool IsActive
    {
        get => _isActive;
        set { if (_isActive != value) { _isActive = value; OnPropertyChanged(); } }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText != value)
            {
                _searchText = value;
                OnPropertyChanged();
                TriggerSearchDebounced();
            }
        }
    }

    public bool SearchGlobal
    {
        get => _searchGlobal;
        set
        {
            if (_searchGlobal != value)
            {
                _searchGlobal = value;
                OnPropertyChanged();
                if (!string.IsNullOrWhiteSpace(SearchText)) TriggerSearchDebounced(immediate: true);
            }
        }
    }

    public bool SearchContent
    {
        get => _searchContent;
        set
        {
            if (_searchContent != value)
            {
                _searchContent = value;
                OnPropertyChanged();
                if (!string.IsNullOrWhiteSpace(SearchText)) TriggerSearchDebounced(immediate: true);
            }
        }
    }

    public bool IsSearchMode
    {
        get => _isSearchMode;
        private set { _isSearchMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsThisPc)); }
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set { _isLoading = value; OnPropertyChanged(); }
    }

    public SortColumn SortColumn
    {
        get => _sortColumn;
        set { _sortColumn = value; OnPropertyChanged(); }
    }

    public bool SortDescending
    {
        get => _sortDescending;
        set { _sortDescending = value; OnPropertyChanged(); }
    }

    public ViewModeKind ViewMode
    {
        get => _viewMode;
        set { _viewMode = value; OnPropertyChanged(); }
    }

    public double LastSearchMs
    {
        get => _lastSearchMs;
        private set { _lastSearchMs = value; OnPropertyChanged(); }
    }

    public int TotalMatches
    {
        get => _totalMatches;
        private set { _totalMatches = value; OnPropertyChanged(); }
    }

    public string SearchBadgeText
    {
        get => _searchBadgeText;
        private set { _searchBadgeText = value; OnPropertyChanged(); }
    }

    public bool CanGoBack => _backStack.Count > 0;
    public bool CanGoForward => _forwardStack.Count > 0;
    public bool CanGoUp => IsSearchMode || (CurrentPath != ThisPcPath && CurrentPath != RecycleBinPath);

    public void Navigate(string targetPath, bool recordHistory = true)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            targetPath = ThisPcPath;

        targetPath = ExpandSpecialInput(targetPath);

        if (targetPath != ThisPcPath && targetPath != RecycleBinPath)
        {
            if (File.Exists(targetPath))
            {
                ShellNative.OpenFile(targetPath);
                return;
            }
            if (!Directory.Exists(targetPath))
            {
                return;
            }
            targetPath = FileIndex.NormalizeDir(targetPath);
        }

        if (recordHistory && !string.Equals(_currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            _backStack.Push(_currentPath);
            _forwardStack.Clear();
        }

        // 검색 종료
        _searchCts?.Cancel();
        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        IsSearchMode = false;
        SearchBadgeText = string.Empty;

        CurrentPath = targetPath;
        UpdateTitleAndBreadcrumbs();
        SetupDirectoryWatcher();
        NotifyNavFlags();
        _ = LoadDirectoryAsync();
    }

    private static string ExpandSpecialInput(string input)
    {
        var s = Environment.ExpandEnvironmentVariables(input.Trim());
        if (s.Equals("내 PC", StringComparison.OrdinalIgnoreCase) || s.Equals("This PC", StringComparison.OrdinalIgnoreCase))
            return ThisPcPath;
        if (s.Equals("휴지통", StringComparison.OrdinalIgnoreCase) || s.Equals("Recycle Bin", StringComparison.OrdinalIgnoreCase))
            return RecycleBinPath;
        if (s.Equals("shell:Downloads", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (s.Equals("shell:Desktop", StringComparison.OrdinalIgnoreCase))
            return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (s.Equals("shell:Documents", StringComparison.OrdinalIgnoreCase))
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return s;
    }

    public void GoBack()
    {
        if (_backStack.Count == 0) return;
        _forwardStack.Push(_currentPath);
        var prev = _backStack.Pop();
        Navigate(prev, recordHistory: false);
    }

    public void GoForward()
    {
        if (_forwardStack.Count == 0) return;
        _backStack.Push(_currentPath);
        var next = _forwardStack.Pop();
        Navigate(next, recordHistory: false);
    }

    public void GoUp()
    {
        if (IsSearchMode)
        {
            ClearSearch();
            return;
        }
        if (CurrentPath == ThisPcPath) return;
        if (CurrentPath == RecycleBinPath) { Navigate(ThisPcPath); return; }

        var parent = Directory.GetParent(CurrentPath.TrimEnd('\\'));
        if (parent is null)
            Navigate(ThisPcPath);
        else
            Navigate(parent.FullName);
    }

    public void Refresh()
    {
        if (IsSearchMode && !string.IsNullOrWhiteSpace(SearchText))
            TriggerSearchDebounced(immediate: true);
        else
            _ = LoadDirectoryAsync();
    }

    public void ClearSearch()
    {
        _searchCts?.Cancel();
        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        IsSearchMode = false;
        SearchBadgeText = string.Empty;
        UpdateTitleAndBreadcrumbs();
        NotifyNavFlags();
        _ = LoadDirectoryAsync();
    }

    public void ApplySort(SortColumn col)
    {
        if (SortColumn == col) SortDescending = !SortDescending;
        else { SortColumn = col; SortDescending = false; }

        var current = Items.ToList();
        SortItemsInPlace(current);
        Items.Clear();
        foreach (var it in current) Items.Add(it);
    }

    private void SortItemsInPlace(List<FileItemViewModel> list)
    {
        list.Sort((a, b) =>
        {
            // 폴더 우선 (검색 관련도 정렬 제외)
            if (SortColumn != SortColumn.Relevance && a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;

            int cmp = SortColumn switch
            {
                SortColumn.Name => ShellNative.StrCmpLogicalW(a.Name, b.Name),
                SortColumn.DateModified => a.MTimeTicks.CompareTo(b.MTimeTicks),
                SortColumn.Type => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase),
                SortColumn.Size => a.Size.CompareTo(b.Size),
                SortColumn.Path => ShellNative.StrCmpLogicalW(a.DirectoryPath, b.DirectoryPath),
                SortColumn.Relevance => b.Score.CompareTo(a.Score),
                _ => ShellNative.StrCmpLogicalW(a.Name, b.Name)
            };

            if (cmp == 0) cmp = ShellNative.StrCmpLogicalW(a.Name, b.Name);
            return SortDescending ? -cmp : cmp;
        });
    }

    private void UpdateTitleAndBreadcrumbs()
    {
        Breadcrumbs.Clear();
        if (IsSearchMode)
        {
            Title = $"검색: {SearchText}";
        }
        else if (CurrentPath == ThisPcPath)
        {
            Title = "내 PC";
            Breadcrumbs.Add(new BreadcrumbSegment("내 PC", ThisPcPath));
            return;
        }
        else if (CurrentPath == RecycleBinPath)
        {
            Title = "휴지통";
            Breadcrumbs.Add(new BreadcrumbSegment("내 PC", ThisPcPath));
            Breadcrumbs.Add(new BreadcrumbSegment("휴지통", RecycleBinPath));
            return;
        }
        else
        {
            var trimmed = CurrentPath.TrimEnd('\\');
            var name = Path.GetFileName(trimmed);
            Title = string.IsNullOrEmpty(name) ? CurrentPath : name;
        }

        Breadcrumbs.Add(new BreadcrumbSegment("내 PC", ThisPcPath));
        if (CurrentPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            Breadcrumbs.Add(new BreadcrumbSegment(CurrentPath, CurrentPath));
            return;
        }

        var parts = CurrentPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string acc = string.Empty;
        for (int i = 0; i < parts.Length; i++)
        {
            acc = i == 0 ? parts[0] + "\\" : Path.Combine(acc, parts[i]);
            Breadcrumbs.Add(new BreadcrumbSegment(parts[i], acc));
        }
    }

    private void NotifyNavFlags()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
        StateChanged?.Invoke();
    }

    private void SetupDirectoryWatcher()
    {
        if (_dirWatcher is not null)
        {
            try { _dirWatcher.EnableRaisingEvents = false; _dirWatcher.Dispose(); } catch { }
            _dirWatcher = null;
        }

        if (!IsNormalDirectory) return;
        try
        {
            var w = new FileSystemWatcher(CurrentPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            DateTime lastRefresh = DateTime.MinValue;
            void ScheduleRefresh()
            {
                var now = DateTime.UtcNow;
                if ((now - lastRefresh).TotalMilliseconds < 300) return;
                lastRefresh = now;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (HasActiveInlineRename)
                    {
                        _deferredRefresh = true;
                        return;
                    }
                    if (!IsSearchMode) _ = LoadDirectoryAsync();
                });
            }
            w.Created += (_, _) => ScheduleRefresh();
            w.Deleted += (_, _) => ScheduleRefresh();
            w.Renamed += (_, _) => ScheduleRefresh();
            w.EnableRaisingEvents = true;
            _dirWatcher = w;
        }
        catch { }
    }

    private CancellationToken ResetViewThumbToken()
    {
        var old = _viewThumbCts;
        var next = new CancellationTokenSource();
        _viewThumbCts = next;
        try { old?.Cancel(); old?.Dispose(); } catch { }
        return next.Token;
    }

    public async Task LoadDirectoryAsync()
    {
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        IsLoading = true;
        try
        {
            if (CurrentPath == ThisPcPath)
            {
                var drives = await Task.Run(CollectDrives, ct);
                if (ct.IsCancellationRequested) return;
                ResetViewThumbToken();
                ThisPcDrives.Clear();
                foreach (var d in drives) ThisPcDrives.Add(d);
                Items.Clear();
                TotalMatches = drives.Count;
                StateChanged?.Invoke();
                return;
            }

            if (CurrentPath == RecycleBinPath)
            {
                var viewCt = ResetViewThumbToken();
                var items = await Task.Run(() => EnumerateRecycleBinItems(ct, viewCt), ct);
                if (ct.IsCancellationRequested) return;
                PopulateItems(items);
                return;
            }

            string dir = CurrentPath;
            bool showHidden = _settings.ShowHiddenFiles;
            bool showExts = _settings.ShowFileExtensions;

            var records = await Task.Run(() =>
            {
                var list = new List<FileEntryRecord>(256);
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = FileAttributes.None
                };
                try
                {
                    var enumerable = new FileSystemEnumerable<FileEntryRecord>(
                        dir,
                        (ref FileSystemEntry e) =>
                        {
                            bool isDir = e.IsDirectory;
                            bool hidden = (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                            string name = e.FileName.ToString();
                            string full = dir.EndsWith('\\') ? dir + name : dir + "\\" + name;
                            string ext = isDir ? string.Empty : Path.GetExtension(name);
                            return new FileEntryRecord(-1, name, full, dir, ext, isDir, isDir ? 0 : e.Length, e.LastWriteTimeUtc.Ticks, hidden);
                        },
                        opts);

                    foreach (var rec in enumerable)
                    {
                        if (ct.IsCancellationRequested) break;
                        if (!showHidden && rec.IsHidden) continue;
                        list.Add(rec);
                    }
                }
                catch { }
                return list;
            }, ct);

            if (ct.IsCancellationRequested) return;
            var dirThumbCt = ResetViewThumbToken();
            var vms = records.Select(r => new FileItemViewModel(r, _iconCache, showExts, dirThumbCt)).ToList();
            PopulateItems(vms);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_loadCts == cts) IsLoading = false;
        }
    }

    private List<FileItemViewModel> EnumerateRecycleBinItems(CancellationToken ct, CancellationToken viewCt)
    {
        var result = new List<FileItemViewModel>();
        try
        {
            var (count, size) = ShellNative.QueryRecycleBin();
            // Shell COM으로 휴지통 항목 조회 시도
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is not null)
            {
                dynamic? shell = Activator.CreateInstance(shellType);
                if (shell is not null)
                {
                    dynamic? bin = shell.NameSpace(10); // ssfBITBUCKET = 10
                    if (bin is not null)
                    {
                        foreach (dynamic item in bin.Items())
                        {
                            if (ct.IsCancellationRequested) break;
                            string name = (string)item.Name;
                            string path = (string)item.Path;
                            bool isDir = (bool)item.IsFolder;
                            long sz = 0;
                            try { sz = (long)item.Size; } catch { }
                            long mt = 0;
                            try { mt = ((DateTime)item.ModifyDate).ToUniversalTime().Ticks; } catch { }
                            var rec = new FileEntryRecord(-1, name, path, "휴지통", isDir ? "" : Path.GetExtension(name), isDir, sz, mt, false);
                            result.Add(new FileItemViewModel(rec, _iconCache, true, viewCt));
                        }
                    }
                }
            }
            _ = (count, size);
        }
        catch { }
        return result;
    }

    private void PopulateItems(List<FileItemViewModel> vms)
    {
        SortItemsInPlace(vms);
        Items.Clear();
        foreach (var vm in vms) Items.Add(vm);
        TotalMatches = vms.Count;
        StateChanged?.Invoke();
        string? pending = _pendingSelectPath;
        _pendingSelectPath = null;
        DirectoryLoaded?.Invoke(pending);
    }

    private void TriggerSearchDebounced(bool immediate = false)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var ct = cts.Token;

        string raw = _searchText;
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (IsSearchMode) ClearSearch();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                    await Task.Delay(40, ct); // 40ms 초저지연 디바운스

                string? scope = (_searchGlobal || CurrentPath == ThisPcPath || CurrentPath == RecycleBinPath)
                    ? null
                    : CurrentPath;

                SearchResultBatch batch;
                if (_searchContent && _contentIndex is not null)
                {
                    batch = _contentIndex.SearchContent(raw, scope, maxResults: 500);
                }
                else
                {
                    var parsed = SearchQuery.Parse(raw, scope);
                    batch = _index.Search(parsed, maxResults: 3000, includeHidden: _settings.ShowHiddenFiles, ct: ct);

                    // 인덱스에 아직 스캔되지 않은 로컬 폴더라면 즉시 폴백 스캔
                    if (batch.TotalMatches == 0 && scope is not null && Directory.Exists(scope) && _index.TotalLiveCount == 0)
                    {
                        batch = FallbackLocalSearch(parsed, scope, ct);
                    }
                }

                if (ct.IsCancellationRequested) return;

                bool showExts = _settings.ShowFileExtensions;

                await Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    var searchThumbCt = ResetViewThumbToken();
                    var vms = batch.Items.Select(r => new FileItemViewModel(r, _iconCache, showExts, searchThumbCt)).ToList();
                    IsSearchMode = true;
                    LastSearchMs = batch.ElapsedMs;
                    TotalMatches = batch.TotalMatches;
                    string modeLabel = batch.IsContentSearch ? "본문 FTS5" : (scope is null ? "전체 PC" : "현재 폴더");
                    SearchBadgeText = $"⚡ {batch.ElapsedMs:0.0} ms · {batch.TotalMatches:N0}개 ({modeLabel})";
                    Title = $"검색: {raw}";
                    Items.Clear();
                    foreach (var vm in vms) Items.Add(vm);
                    NotifyNavFlags();
                });
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private static SearchResultBatch FallbackLocalSearch(SearchQuery q, string dir, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var list = new List<FileEntryRecord>();
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var p in Directory.EnumerateFileSystemEntries(dir, "*", opts))
            {
                if (ct.IsCancellationRequested || list.Count >= 1000) break;
                var name = Path.GetFileName(p);
                var lower = name.ToLowerInvariant();
                bool ok = true;
                foreach (var t in q.Terms)
                {
                    if (!lower.Contains(t, StringComparison.Ordinal)) { ok = false; break; }
                }
                if (!ok) continue;
                bool isDir = Directory.Exists(p);
                long sz = isDir ? 0 : new FileInfo(p).Length;
                long mt = File.GetLastWriteTimeUtc(p).Ticks;
                list.Add(new FileEntryRecord(-1, name, p, Path.GetDirectoryName(p) ?? dir, isDir ? "" : Path.GetExtension(name), isDir, sz, mt, false));
            }
        }
        catch { }
        sw.Stop();
        return new SearchResultBatch(list, list.Count, sw.Elapsed.TotalMilliseconds, false, q.RawQuery);
    }

    public static List<DriveSummary> CollectDrives()
    {
        var list = new List<DriveSummary>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady)
                {
                    list.Add(new DriveSummary(d.Name, string.Empty, $"드라이브 ({d.Name.TrimEnd('\\')})", string.Empty, 0, 0, false));
                    continue;
                }
                string label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "로컬 디스크" : d.VolumeLabel;
                list.Add(new DriveSummary(
                    d.RootDirectory.FullName,
                    label,
                    $"{label} ({d.Name.TrimEnd('\\')})",
                    d.DriveFormat,
                    d.TotalSize,
                    d.AvailableFreeSpace,
                    true));
            }
            catch { }
        }
        return list;
    }

    public void MarkCutPaths(HashSet<string> cutPaths)
    {
        foreach (var it in Items)
            it.IsCut = cutPaths.Contains(it.FullPath);
    }

    public void Dispose()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _viewThumbCts?.Cancel();
        _viewThumbCts?.Dispose();
        _dirWatcher?.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
