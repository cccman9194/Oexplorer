using System.IO;
using System.IO.Enumeration;
using Oexplorer.Core.Settings;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// .NET 저수준 FileSystemEnumerable 기반 고속 디스크 스캐너.
/// FindFirstFileExW 직접 매핑을 활용해 FileInfo 객체 할당 없이 빠르게 파일 트리를 수집합니다.
/// </summary>
public static class DiskScanner
{
    private static readonly HashSet<string> SystemFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin",
        "$SysReset",
        "$WinREAgent",
        "System Volume Information",
        "Recovery",
        "Config.Msi",
        "MSOCache",
        "PerfLogs",
        "WinSxS",
        "SoftwareDistribution",
        "Assembly",
        "Installer",
        "Package Cache",
        "GPUCache",
        "Code Cache",
        "D3DSCache",
        "ShaderCache",
        "CrashDumps"
    };

    private static readonly HashSet<string> DevFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules",
        ".git",
        ".hg",
        ".svn",
        "__pycache__",
        ".pytest_cache",
        ".mypy_cache",
        ".next",
        ".nuxt",
        ".parcel-cache",
        ".venv",
        "venv",
        "target",
        ".gradle",
        ".idea",
        ".vs",
        "obj"
    };

    public static bool ShouldSkipDirectory(string dirName, AppSettings settings)
    {
        if (settings.ExcludeSystemFolders && SystemFolderNames.Contains(dirName))
            return true;
        if (settings.ExcludeDevFolders && DevFolderNames.Contains(dirName))
            return true;
        foreach (var ex in settings.CustomExcludes)
        {
            if (!string.IsNullOrWhiteSpace(ex) && dirName.Equals(ex.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static void ScanRoots(
        FileIndex targetIndex,
        IEnumerable<string> roots,
        AppSettings settings,
        Action<int, string>? onProgress = null,
        CancellationToken ct = default)
    {
        var validRoots = roots
            .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Select(FileIndex.NormalizeDir)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        int scannedTotal = 0;

        // 드라이브별 병렬 스캔 (I/O 병렬화, 메모리/CPU 스파이크 제어)
        Parallel.ForEach(
            validRoots,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(2, Math.Max(1, validRoots.Count)), CancellationToken = ct },
            root =>
            {
                int rootId = targetIndex.AddRoot(root);
                ScanDirectoryBfs(targetIndex, rootId, root, settings, ref scannedTotal, onProgress, ct);
            });
    }

    private static void ScanDirectoryBfs(
        FileIndex index,
        int rootId,
        string rootPath,
        AppSettings settings,
        ref int scannedTotal,
        Action<int, string>? onProgress,
        CancellationToken ct)
    {
        var queue = new Queue<(int DirId, string FullPath)>(4096);
        queue.Enqueue((rootId, rootPath));

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline
        };

        var batch = new List<FileIndex.BatchItem>(256);
        var childDirPaths = new List<(int BatchIdx, string Path)>(64);

        while (queue.Count > 0)
        {
            if (ct.IsCancellationRequested) break;

            var (dirId, dirPath) = queue.Dequeue();
            batch.Clear();
            childDirPaths.Clear();

            try
            {
                var enumerable = new FileSystemEnumerable<(string Name, bool IsDir, long Size, long MTimeTicks, bool IsHidden)>(
                    dirPath,
                    static (ref FileSystemEntry entry) =>
                    {
                        bool isDir = entry.IsDirectory;
                        bool isHidden = (entry.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                        return (
                            entry.FileName.ToString(),
                            isDir,
                            isDir ? 0L : entry.Length,
                            entry.LastWriteTimeUtc.Ticks,
                            isHidden
                        );
                    },
                    enumOpts)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                    {
                        // 리파스 포인트(심볼릭 링크/정션) 무한 루프 차단
                        return (entry.Attributes & FileAttributes.ReparsePoint) == 0;
                    }
                };

                foreach (var entry in enumerable)
                {
                    if (entry.IsDir && ShouldSkipDirectory(entry.Name, settings))
                        continue;

                    int idx = batch.Count;
                    batch.Add(new FileIndex.BatchItem(entry.Name, entry.IsDir, entry.Size, entry.MTimeTicks, entry.IsHidden));
                    if (entry.IsDir)
                    {
                        string nextPath = dirPath.EndsWith('\\') ? dirPath + entry.Name : dirPath + "\\" + entry.Name;
                        childDirPaths.Add((idx, nextPath));
                    }
                }
            }
            catch
            {
                continue;
            }

            if (batch.Count == 0) continue;

            var ids = index.AddBatch(dirId, batch);
            for (int i = 0; i < childDirPaths.Count; i++)
            {
                var (bIdx, subPath) = childDirPaths[i];
                queue.Enqueue((ids[bIdx], subPath));
            }

            int total = Interlocked.Add(ref scannedTotal, batch.Count);
            if ((total & 4095) < batch.Count)
            {
                onProgress?.Invoke(total, dirPath);
            }
        }
    }
}
