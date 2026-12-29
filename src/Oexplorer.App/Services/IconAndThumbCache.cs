using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using Oexplorer.App.Interop;

namespace Oexplorer.App.Services;

/// <summary>
/// UI 스레드 블로킹과 메모리 누수를 동시에 차단하는 Bounded LRU + WeakReference 2차 캐시 서비스.
/// - 확장자 공용 아이콘(수십 개, ~100KB)은 영구 캐싱하여 탐색 속도 극대화
/// - 파일별 고유 아이콘(.exe/.lnk/.ico)은 최대 256개 LRU 제한
/// - 고해상도 썸네일은 최대 160개 강한 참조 LRU(~15MB 상한) + WeakReference 2차 캐시로
///   폴더 이동 시 메모리 폭증을 막으면서 최근 폴더 재방문 속도를 100% 유지
/// </summary>
public sealed class IconAndThumbCache
{
    private const int MaxUniqueFileIcons = 256;
    private const int MaxStrongThumbnails = 160;

    private static readonly HashSet<string> UniqueIconExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".cur", ".ani", ".url", ".appref-ms"
    };

    private static readonly HashSet<string> ThumbnailExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic", ".svg",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".pdf", ".psd"
    };

    // 확장자 공용 아이콘 (항목 수가 적어 영구 유지해도 수백 KB 미만)
    private readonly ConcurrentDictionary<string, (ImageSource? Icon, string TypeName)> _extCache = new(StringComparer.OrdinalIgnoreCase);

    // 파일별 고유 아이콘 Bounded LRU
    private readonly object _fileIconLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, (ImageSource? Icon, string TypeName) Value)>> _fileIconMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, (ImageSource? Icon, string TypeName) Value)> _fileIconLru = new();

    // 썸네일 Bounded LRU (강한 참조) + WeakReference 2차 캐시 (메모리 여유 시 재활용, GC 시 자동 회수)
    private readonly object _thumbLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, ImageSource? Value)>> _thumbLruMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, ImageSource? Value)> _thumbLru = new();
    private readonly ConcurrentDictionary<string, WeakReference<ImageSource>> _thumbWeakCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _thumbGate = new(Math.Max(2, Environment.ProcessorCount / 2));

    public (ImageSource? Icon, string TypeName) GetSmallIconFast(string fullPath, bool isDir)
    {
        if (isDir)
        {
            return _extCache.GetOrAdd("::DIR_SMALL", _ => ShellNative.GetShellIconAndType("folder", true, large: false, useAttributes: true));
        }

        var ext = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(ext)) ext = ".__noext";

        if (!UniqueIconExts.Contains(ext))
        {
            return _extCache.GetOrAdd("S:" + ext, _ => ShellNative.GetShellIconAndType(ext, false, large: false, useAttributes: true));
        }

        lock (_fileIconLock)
        {
            if (_fileIconMap.TryGetValue(fullPath, out var node))
            {
                _fileIconLru.Remove(node);
                _fileIconLru.AddFirst(node);
                return node.Value.Value;
            }
        }

        var fetched = ShellNative.GetShellIconAndType(fullPath, false, large: false, useAttributes: false);

        lock (_fileIconLock)
        {
            if (!_fileIconMap.ContainsKey(fullPath))
            {
                var node = new LinkedListNode<(string, (ImageSource?, string))>((fullPath, fetched));
                _fileIconLru.AddFirst(node);
                _fileIconMap[fullPath] = node;
                while (_fileIconLru.Count > MaxUniqueFileIcons && _fileIconLru.Last is not null)
                {
                    var last = _fileIconLru.Last;
                    _fileIconLru.RemoveLast();
                    _fileIconMap.Remove(last.Value.Key);
                }
            }
        }

        return fetched;
    }

    public ImageSource? GetLargeIconFast(string fullPath, bool isDir)
    {
        if (isDir)
        {
            return _extCache.GetOrAdd("::DIR_LARGE", _ => ShellNative.GetShellIconAndType("folder", true, large: true, useAttributes: true)).Icon;
        }
        var ext = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(ext)) ext = ".__noext";
        return _extCache.GetOrAdd("L:" + ext, _ => ShellNative.GetShellIconAndType(ext, false, large: true, useAttributes: true)).Icon;
    }

    public bool SupportsThumbnail(string fullPath, bool isDir)
    {
        if (isDir) return false;
        var ext = Path.GetExtension(fullPath);
        return ThumbnailExts.Contains(ext) || UniqueIconExts.Contains(ext);
    }

    private bool TryGetThumbnailCached(string key, out ImageSource? image)
    {
        lock (_thumbLock)
        {
            if (_thumbLruMap.TryGetValue(key, out var node))
            {
                _thumbLru.Remove(node);
                _thumbLru.AddFirst(node);
                image = node.Value.Value;
                return true;
            }
        }

        if (_thumbWeakCache.TryGetValue(key, out var weak) && weak.TryGetTarget(out var resurrected))
        {
            PutThumbnailCached(key, resurrected);
            image = resurrected;
            return true;
        }

        image = null;
        return false;
    }

    private void PutThumbnailCached(string key, ImageSource? bmp)
    {
        lock (_thumbLock)
        {
            if (_thumbLruMap.TryGetValue(key, out var existing))
            {
                _thumbLru.Remove(existing);
                existing.Value = (key, bmp);
                _thumbLru.AddFirst(existing);
            }
            else
            {
                var node = new LinkedListNode<(string, ImageSource?)>((key, bmp));
                _thumbLru.AddFirst(node);
                _thumbLruMap[key] = node;

                while (_thumbLru.Count > MaxStrongThumbnails && _thumbLru.Last is not null)
                {
                    var evicted = _thumbLru.Last;
                    _thumbLru.RemoveLast();
                    _thumbLruMap.Remove(evicted.Value.Key);
                    if (evicted.Value.Value is not null)
                        _thumbWeakCache[evicted.Value.Key] = new WeakReference<ImageSource>(evicted.Value.Value);
                }
            }
        }

        // 죽은 약참조 엔트리 주기적 정리
        if (_thumbWeakCache.Count > 1000)
        {
            foreach (var kv in _thumbWeakCache)
            {
                if (!kv.Value.TryGetTarget(out _))
                    _thumbWeakCache.TryRemove(kv.Key, out _);
            }
        }
    }

    public async Task<ImageSource?> GetThumbnailAsync(string fullPath, int sizePx, CancellationToken ct = default)
    {
        string key = $"{sizePx}:{fullPath}";
        if (TryGetThumbnailCached(key, out var existing))
            return existing;

        await _thumbGate.WaitAsync(ct);
        try
        {
            if (ct.IsCancellationRequested) return null;
            if (TryGetThumbnailCached(key, out existing))
                return existing;

            var bmp = await Task.Run(() => ShellNative.GetShellThumbnail(fullPath, sizePx), ct);
            if (!ct.IsCancellationRequested)
                PutThumbnailCached(key, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _thumbGate.Release();
        }
    }
}
