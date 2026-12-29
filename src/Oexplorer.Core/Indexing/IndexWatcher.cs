using System.Collections.Concurrent;
using System.IO;
using Oexplorer.Core.Settings;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// FileSystemWatcher 기반 실시간 증분 인덱스 감시기.
/// 외부 탐색기나 다른 앱에서 파일이 생성/수정/삭제/이름변경 되어도 FileIndex를 즉각 갱신합니다.
/// </summary>
public sealed class IndexWatcher : IDisposable
{
    private readonly FileIndex _index;
    private readonly AppSettings _settings;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentQueue<Action> _journal = new();
    private volatile bool _journaling;
    private bool _disposed;

    public event Action<string>? FileChanged;
    public event Action<string>? PathRemoved;
    public event Action<string>? Overflowed;

    public IndexWatcher(FileIndex index, AppSettings settings)
    {
        _index = index;
        _settings = settings;
    }

    public void Start(IEnumerable<string> roots)
    {
        Stop();
        foreach (var raw in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(raw) || !Directory.Exists(raw))
                continue;

            try
            {
                var w = new FileSystemWatcher(raw)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536, // 64KB 버퍼로 오버플로우 최소화
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                };

                w.Created += (_, e) => EnqueueOrApply(() => HandleUpsert(e.FullPath));
                w.Changed += (_, e) => EnqueueOrApply(() => HandleUpsert(e.FullPath));
                w.Deleted += (_, e) => EnqueueOrApply(() => HandleDelete(e.FullPath));
                w.Renamed += (_, e) => EnqueueOrApply(() => HandleRename(e.OldFullPath, e.FullPath));
                w.Error += (_, _) => Overflowed?.Invoke(raw);

                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch
            {
                // 권한 부족 드라이브 무시
            }
        }
    }

    public void BeginJournal()
    {
        _journaling = true;
    }

    public void EndJournalAndReplay()
    {
        _journaling = false;
        while (_journal.TryDequeue(out var act))
        {
            try { act(); } catch { }
        }
    }

    private void EnqueueOrApply(Action action)
    {
        if (_disposed) return;
        if (_journaling)
        {
            _journal.Enqueue(action);
            return;
        }
        try { action(); } catch { }
    }

    private bool IsExcludedPath(string fullPath)
    {
        var parts = fullPath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < parts.Length - 1; i++)
        {
            if (DiskScanner.ShouldSkipDirectory(parts[i], _settings))
                return true;
        }
        return false;
    }

    private void HandleUpsert(string fullPath)
    {
        if (IsExcludedPath(fullPath)) return;

        if (Directory.Exists(fullPath))
        {
            var di = new DirectoryInfo(fullPath);
            bool hidden = (di.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
            _index.UpsertPath(fullPath, isDir: true, 0, di.LastWriteTimeUtc.Ticks, hidden);
        }
        else if (File.Exists(fullPath))
        {
            var fi = new FileInfo(fullPath);
            bool hidden = (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;
            _index.UpsertPath(fullPath, isDir: false, fi.Length, fi.LastWriteTimeUtc.Ticks, hidden);
            FileChanged?.Invoke(fullPath);
        }
    }

    private void HandleDelete(string fullPath)
    {
        _index.RemovePath(fullPath);
        PathRemoved?.Invoke(fullPath);
    }

    private void HandleRename(string oldPath, string newPath)
    {
        if (IsExcludedPath(newPath))
        {
            _index.RemovePath(oldPath);
            PathRemoved?.Invoke(oldPath);
            return;
        }
        _index.RenamePath(oldPath, newPath);
        FileChanged?.Invoke(newPath);
    }

    public void Stop()
    {
        foreach (var w in _watchers)
        {
            try
            {
                w.EnableRaisingEvents = false;
                w.Dispose();
            }
            catch { }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
