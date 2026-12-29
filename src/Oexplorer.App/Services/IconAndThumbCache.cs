using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using Oexplorer.App.Interop;

namespace Oexplorer.App.Services;

/// <summary>
/// UI 스레드 블로킹을 원천 차단하는 비동기 아이콘 & 고해상도 썸네일 캐시 서비스.
/// </summary>
public sealed class IconAndThumbCache
{
    private static readonly HashSet<string> UniqueIconExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".cur", ".ani", ".url", ".appref-ms"
    };

    private static readonly HashSet<string> ThumbnailExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".heic", ".svg",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".pdf", ".psd"
    };

    private readonly ConcurrentDictionary<string, (ImageSource? Icon, string TypeName)> _extCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImageSource?> _thumbCache = new(StringComparer.OrdinalIgnoreCase);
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

        // .exe / .lnk / .ico 등은 파일별 고유 아이콘 조회 (캐시)
        if (_extCache.TryGetValue("F:" + fullPath, out var cached))
            return cached;

        var fetched = ShellNative.GetShellIconAndType(fullPath, false, large: false, useAttributes: false);
        if (_extCache.Count < 4000)
            _extCache["F:" + fullPath] = fetched;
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

    public async Task<ImageSource?> GetThumbnailAsync(string fullPath, int sizePx, CancellationToken ct = default)
    {
        string key = $"{sizePx}:{fullPath}";
        if (_thumbCache.TryGetValue(key, out var existing))
            return existing;

        await _thumbGate.WaitAsync(ct);
        try
        {
            if (_thumbCache.TryGetValue(key, out existing))
                return existing;

            var bmp = await Task.Run(() => ShellNative.GetShellThumbnail(fullPath, sizePx), ct);
            if (_thumbCache.Count > 1500)
                _thumbCache.Clear();
            _thumbCache[key] = bmp;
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
