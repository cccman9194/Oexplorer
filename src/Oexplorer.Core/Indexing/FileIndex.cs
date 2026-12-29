using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Oexplorer.Core.Models;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// TechnoteFastSearch의 핵심 강점을 계승한 Struct-of-Arrays (SoA) 초고밀도 인메모리 파일 인덱스.
/// - 모든 파일 메타데이터를 연속 원시 배열에 저장해 객체 오버헤드·GC 압력·캐시 미스를 최소화
/// - 사전 소문자화(_lower) 및 지연 생성 한글 초성(_cho) 연속 버퍼 유지
/// - Parallel 멀티코어 + ReadOnlySpan 기반 Zero-Allocation 고속 검색
/// - GZip 압축 바이너리 스냅샷(index.bin) 저장/복원
/// </summary>
public sealed class FileIndex : IDisposable
{
    public const byte FDir = 1;
    public const byte FDeleted = 2;
    public const byte FRoot = 4;
    public const byte FHidden = 8;

    private const uint MagicHeader = 0x4F455849; // "OEXI"
    private const int FormatVersion = 1;

    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private readonly object _choGate = new();
    private readonly List<int> _roots = new();

    // Struct-of-Arrays (SoA) 노드 테이블
    private int _count;
    private int _liveFiles;
    private int _liveDirs;
    private int _capacity;

    private int[] _nameOff;
    private ushort[] _nameLen;
    private int[] _parent;
    private int[] _firstChild;
    private int[] _nextSibling;
    private long[] _size;
    private long[] _mtime;
    private byte[] _flags;

    // 연속 문자 풀 (GC 힙 단편화 방지 & L1/L2/L3 캐시 지역성 극대화)
    private int _poolLen;
    private char[] _orig;
    private char[] _lower;
    private char[]? _cho;

    public FileIndex(int initialCapacity = 65536, int initialPoolChars = 2 * 1024 * 1024)
    {
        _capacity = Math.Max(1024, initialCapacity);
        _nameOff = new int[_capacity];
        _nameLen = new ushort[_capacity];
        _parent = new int[_capacity];
        _firstChild = new int[_capacity];
        _nextSibling = new int[_capacity];
        _size = new long[_capacity];
        _mtime = new long[_capacity];
        _flags = new byte[_capacity];

        int poolCap = Math.Max(65536, initialPoolChars);
        _orig = new char[poolCap];
        _lower = new char[poolCap];
    }

    public int LiveFileCount { get { _lock.EnterReadLock(); try { return _liveFiles; } finally { _lock.ExitReadLock(); } } }
    public int LiveDirCount { get { _lock.EnterReadLock(); try { return _liveDirs; } finally { _lock.ExitReadLock(); } } }
    public int TotalLiveCount { get { _lock.EnterReadLock(); try { return _liveFiles + _liveDirs; } finally { _lock.ExitReadLock(); } } }

    public long MemoryBytes
    {
        get
        {
            _lock.EnterReadLock();
            try
            {
                long nodes = (long)_capacity * (sizeof(int) * 4 + sizeof(ushort) + sizeof(long) * 2 + sizeof(byte));
                long pools = (long)_orig.Length * sizeof(char) * 2 + (_cho is not null ? (long)_cho.Length * sizeof(char) : 0);
                return nodes + pools;
            }
            finally { _lock.ExitReadLock(); }
        }
    }

    public IReadOnlyList<string> GetRootPaths()
    {
        _lock.EnterReadLock();
        try
        {
            var list = new List<string>(_roots.Count);
            foreach (var r in _roots)
            {
                if ((_flags[r] & FDeleted) == 0)
                    list.Add(GetNameCore(r));
            }
            return list;
        }
        finally { _lock.ExitReadLock(); }
    }

    public void Clear()
    {
        _lock.EnterWriteLock();
        try
        {
            _count = 0;
            _liveFiles = 0;
            _liveDirs = 0;
            _poolLen = 0;
            _roots.Clear();
            _cho = null;
        }
        finally { _lock.ExitWriteLock(); }
    }

    private void EnsureNodeCapacity(int needed)
    {
        if (needed <= _capacity) return;
        int newCap = Math.Max(needed, _capacity * 2);
        Array.Resize(ref _nameOff, newCap);
        Array.Resize(ref _nameLen, newCap);
        Array.Resize(ref _parent, newCap);
        Array.Resize(ref _firstChild, newCap);
        Array.Resize(ref _nextSibling, newCap);
        Array.Resize(ref _size, newCap);
        Array.Resize(ref _mtime, newCap);
        Array.Resize(ref _flags, newCap);
        _capacity = newCap;
    }

    private void EnsurePoolCapacity(int needed)
    {
        if (needed <= _orig.Length) return;
        int newCap = Math.Max(needed, _orig.Length * 2);
        Array.Resize(ref _orig, newCap);
        Array.Resize(ref _lower, newCap);
        if (_cho is not null)
            Array.Resize(ref _cho, newCap);
    }

    public int AddRoot(string rootPath)
    {
        var norm = NormalizeDir(rootPath);
        _lock.EnterWriteLock();
        try
        {
            foreach (var r in _roots)
            {
                if ((_flags[r] & FDeleted) == 0 && NameEqualsIgnoreCase(r, norm.AsSpan()))
                    return r;
            }
            int id = AddCore(-1, norm.AsSpan(), isDir: true, size: 0, mtimeTicks: 0, isHidden: false, isRoot: true);
            _roots.Add(id);
            return id;
        }
        finally { _lock.ExitWriteLock(); }
    }

    public readonly record struct BatchItem(string Name, bool IsDir, long Size, long MTimeTicks, bool IsHidden);

    public int[] AddBatch(int parentId, IReadOnlyList<BatchItem> items)
    {
        var ids = new int[items.Count];
        if (items.Count == 0) return ids;

        _lock.EnterWriteLock();
        try
        {
            EnsureNodeCapacity(_count + items.Count);
            int extraChars = 0;
            for (int i = 0; i < items.Count; i++)
                extraChars += items[i].Name.Length;
            EnsurePoolCapacity(_poolLen + extraChars);

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                ids[i] = AddCore(parentId, it.Name.AsSpan(), it.IsDir, it.Size, it.MTimeTicks, it.IsHidden, isRoot: false);
            }
        }
        finally { _lock.ExitWriteLock(); }
        return ids;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int AddCore(int parentId, ReadOnlySpan<char> name, bool isDir, long size, long mtimeTicks, bool isHidden, bool isRoot)
    {
        EnsureNodeCapacity(_count + 1);
        int len = Math.Min(name.Length, ushort.MaxValue);
        EnsurePoolCapacity(_poolLen + len);

        int id = _count++;
        int off = _poolLen;
        _poolLen += len;

        name[..len].CopyTo(_orig.AsSpan(off, len));
        HangulHelper.FillLower(name[..len], _lower.AsSpan(off, len));
        if (_cho is not null)
            HangulHelper.FillChosung(name[..len], _cho.AsSpan(off, len));

        _nameOff[id] = off;
        _nameLen[id] = (ushort)len;
        _parent[id] = parentId;
        _firstChild[id] = -1;
        _nextSibling[id] = -1;
        _size[id] = isDir ? 0 : size;
        _mtime[id] = mtimeTicks;

        byte fl = 0;
        if (isDir) fl |= FDir;
        if (isRoot) fl |= FRoot;
        if (isHidden) fl |= FHidden;
        _flags[id] = fl;

        if (parentId >= 0)
        {
            _nextSibling[id] = _firstChild[parentId];
            _firstChild[parentId] = id;
        }

        if (isDir) _liveDirs++;
        else _liveFiles++;

        return id;
    }

    /// <summary>
    /// 초성 검색 요청 시 최초 1회 지연 생성 (O(poolLen)).
    /// </summary>
    private char[] EnsureChoBuffer()
    {
        var cho = Volatile.Read(ref _cho);
        if (cho is not null && cho.Length >= _poolLen)
            return cho;

        lock (_choGate)
        {
            cho = _cho;
            if (cho is not null && cho.Length >= _poolLen)
                return cho;

            var buf = new char[_orig.Length];
            HangulHelper.FillChosung(_orig.AsSpan(0, _poolLen), buf.AsSpan(0, _poolLen));
            Volatile.Write(ref _cho, buf);
            return buf;
        }
    }

    public int UpsertPath(string fullPath, bool isDir, long size, long mtimeTicks, bool isHidden)
    {
        var norm = NormalizePath(fullPath);
        _lock.EnterWriteLock();
        try
        {
            int existing = FindPathCore(norm);
            if (existing >= 0)
            {
                _size[existing] = isDir ? 0 : size;
                _mtime[existing] = mtimeTicks;
                if (isHidden) _flags[existing] |= FHidden;
                else _flags[existing] &= unchecked((byte)~FHidden);
                return existing;
            }

            var parentPath = Path.GetDirectoryName(norm);
            var name = Path.GetFileName(norm);
            if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(name))
                return -1;

            int parentId = EnsureDirectoryChainCore(parentPath);
            if (parentId < 0) return -1;

            return AddCore(parentId, name.AsSpan(), isDir, size, mtimeTicks, isHidden, isRoot: false);
        }
        finally { _lock.ExitWriteLock(); }
    }

    public void RemovePath(string fullPath)
    {
        var norm = NormalizePath(fullPath);
        _lock.EnterWriteLock();
        try
        {
            int id = FindPathCore(norm);
            if (id >= 0)
                MarkDeletedRecursiveCore(id);
        }
        finally { _lock.ExitWriteLock(); }
    }

    public void RenamePath(string oldPath, string newPath)
    {
        var oldNorm = NormalizePath(oldPath);
        var newNorm = NormalizePath(newPath);
        _lock.EnterWriteLock();
        try
        {
            int id = FindPathCore(oldNorm);
            if (id < 0) return;

            var oldParent = Path.GetDirectoryName(oldNorm);
            var newParent = Path.GetDirectoryName(newNorm);
            var newName = Path.GetFileName(newNorm);
            if (string.IsNullOrEmpty(newName)) return;

            if (!string.Equals(oldParent, newParent, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(newParent))
            {
                int newParentId = EnsureDirectoryChainCore(newParent);
                if (newParentId >= 0)
                {
                    UnlinkFromParentCore(id);
                    _parent[id] = newParentId;
                    _nextSibling[id] = _firstChild[newParentId];
                    _firstChild[newParentId] = id;
                }
            }

            int len = Math.Min(newName.Length, ushort.MaxValue);
            EnsurePoolCapacity(_poolLen + len);
            int off = _poolLen;
            _poolLen += len;

            newName.AsSpan(0, len).CopyTo(_orig.AsSpan(off, len));
            HangulHelper.FillLower(newName.AsSpan(0, len), _lower.AsSpan(off, len));
            if (_cho is not null)
                HangulHelper.FillChosung(newName.AsSpan(0, len), _cho.AsSpan(off, len));

            _nameOff[id] = off;
            _nameLen[id] = (ushort)len;
        }
        finally { _lock.ExitWriteLock(); }
    }

    private void UnlinkFromParentCore(int id)
    {
        int p = _parent[id];
        if (p < 0) return;
        int cur = _firstChild[p];
        if (cur == id)
        {
            _firstChild[p] = _nextSibling[id];
            _nextSibling[id] = -1;
            return;
        }
        while (cur >= 0)
        {
            int nxt = _nextSibling[cur];
            if (nxt == id)
            {
                _nextSibling[cur] = _nextSibling[id];
                _nextSibling[id] = -1;
                return;
            }
            cur = nxt;
        }
    }

    private void MarkDeletedRecursiveCore(int rootId)
    {
        UnlinkFromParentCore(rootId);
        var stack = new Stack<int>();
        stack.Push(rootId);
        while (stack.Count > 0)
        {
            int id = stack.Pop();
            if ((_flags[id] & FDeleted) != 0) continue;
            _flags[id] |= FDeleted;
            if ((_flags[id] & FDir) != 0) _liveDirs = Math.Max(0, _liveDirs - 1);
            else _liveFiles = Math.Max(0, _liveFiles - 1);

            int c = _firstChild[id];
            while (c >= 0)
            {
                stack.Push(c);
                c = _nextSibling[c];
            }
            _firstChild[id] = -1;
        }
    }

    private int EnsureDirectoryChainCore(string dirPath)
    {
        var norm = NormalizeDir(dirPath);
        int found = FindPathCore(norm);
        if (found >= 0) return found;

        // Find matching root
        int bestRoot = -1;
        string bestRootStr = string.Empty;
        foreach (var r in _roots)
        {
            if ((_flags[r] & FDeleted) != 0) continue;
            var rStr = GetNameCore(r);
            if (norm.StartsWith(rStr, StringComparison.OrdinalIgnoreCase) && rStr.Length > bestRootStr.Length)
            {
                bestRoot = r;
                bestRootStr = rStr;
            }
        }
        if (bestRoot < 0) return -1;

        var rel = norm[bestRootStr.Length..].TrimStart('\\');
        if (string.IsNullOrEmpty(rel)) return bestRoot;

        int cur = bestRoot;
        foreach (var seg in rel.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            int child = FindChildCore(cur, seg.AsSpan());
            if (child < 0)
            {
                long mt = 0;
                try { mt = Directory.GetLastWriteTimeUtc(norm).Ticks; } catch { }
                child = AddCore(cur, seg.AsSpan(), isDir: true, size: 0, mtimeTicks: mt, isHidden: false, isRoot: false);
            }
            cur = child;
        }
        return cur;
    }

    private int FindPathCore(string normPath)
    {
        foreach (var r in _roots)
        {
            if ((_flags[r] & FDeleted) != 0) continue;
            var rootName = GetNameCore(r);
            if (normPath.Equals(rootName, StringComparison.OrdinalIgnoreCase))
                return r;

            bool matchPrefix;
            int offset;
            if (rootName.EndsWith('\\'))
            {
                matchPrefix = normPath.StartsWith(rootName, StringComparison.OrdinalIgnoreCase);
                offset = rootName.Length;
            }
            else
            {
                matchPrefix = normPath.Length > rootName.Length &&
                              normPath.StartsWith(rootName, StringComparison.OrdinalIgnoreCase) &&
                              normPath[rootName.Length] == '\\';
                offset = rootName.Length + 1;
            }

            if (!matchPrefix) continue;

            int cur = r;
            var span = normPath.AsSpan(offset);
            while (!span.IsEmpty)
            {
                int slash = span.IndexOf('\\');
                ReadOnlySpan<char> seg;
                if (slash < 0)
                {
                    seg = span;
                    span = ReadOnlySpan<char>.Empty;
                }
                else
                {
                    seg = span[..slash];
                    span = span[(slash + 1)..];
                }
                if (seg.IsEmpty) continue;
                cur = FindChildCore(cur, seg);
                if (cur < 0) return -1;
            }
            return cur;
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindChildCore(int parentId, ReadOnlySpan<char> name)
    {
        int c = _firstChild[parentId];
        while (c >= 0)
        {
            if ((_flags[c] & FDeleted) == 0 && NameEqualsIgnoreCase(c, name))
                return c;
            c = _nextSibling[c];
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool NameEqualsIgnoreCase(int id, ReadOnlySpan<char> name)
    {
        int len = _nameLen[id];
        if (len != name.Length) return false;
        var origSpan = _orig.AsSpan(_nameOff[id], len);
        return origSpan.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string GetNameCore(int id) => new(_orig, _nameOff[id], _nameLen[id]);

    public string GetPath(int id)
    {
        _lock.EnterReadLock();
        try { return GetPathCore(id); }
        finally { _lock.ExitReadLock(); }
    }

    private string GetPathCore(int id)
    {
        // 스택에 체인 수집 (최대 깊이 일반 64)
        Span<int> chain = stackalloc int[128];
        int depth = 0;
        int cur = id;
        while (cur >= 0 && depth < chain.Length)
        {
            chain[depth++] = cur;
            cur = _parent[cur];
        }

        int totalLen = 0;
        for (int i = depth - 1; i >= 0; i--)
        {
            totalLen += _nameLen[chain[i]];
            if (i > 0)
            {
                int idx = chain[i];
                if (_nameLen[idx] > 0 && _orig[_nameOff[idx] + _nameLen[idx] - 1] != '\\')
                    totalLen++;
            }
        }

        return string.Create(totalLen, (this, id), static (dst, state) =>
        {
            var self = state.Item1;
            Span<int> c = stackalloc int[128];
            int d = 0;
            int node = state.id;
            while (node >= 0 && d < c.Length)
            {
                c[d++] = node;
                node = self._parent[node];
            }
            int pos = 0;
            for (int i = d - 1; i >= 0; i--)
            {
                int n = c[i];
                int len = self._nameLen[n];
                self._orig.AsSpan(self._nameOff[n], len).CopyTo(dst[pos..]);
                pos += len;
                if (i > 0 && len > 0 && self._orig[self._nameOff[n] + len - 1] != '\\')
                    dst[pos++] = '\\';
            }
        });
    }

    /// <summary>
    /// 초고속 인메모리 멀티코어(Parallel) + ReadOnlySpan 검색.
    /// </summary>
    public SearchResultBatch Search(SearchQuery query, int maxResults = 5000, bool includeHidden = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        _lock.EnterReadLock();
        try
        {
            int count = _count;
            if (count == 0 || query.IsEmpty)
            {
                return new SearchResultBatch(Array.Empty<FileEntryRecord>(), 0, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
            }

            char[]? choBuf = query.HasAnyChosung ? EnsureChoBuffer() : null;

            // 스코프 디렉터리가 지정되면 해당 서브트리 노드만 수집 (O(서브트리 크기))
            int[]? scopedIds = null;
            if (!string.IsNullOrEmpty(query.ScopeDir))
            {
                int scopeNode = FindPathCore(query.ScopeDir);
                if (scopeNode < 0)
                {
                    // 인덱스에 아직 없는 경로
                    return new SearchResultBatch(Array.Empty<FileEntryRecord>(), 0, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
                }
                // 루트가 아닌 일반 폴더면 서브트리만 순회
                if ((_flags[scopeNode] & FRoot) == 0 || _roots.Count > 1)
                {
                    scopedIds = CollectSubtreeIdsCore(scopeNode, ct);
                }
            }

            int totalCandidates = scopedIds?.Length ?? count;
            if (totalCandidates == 0)
            {
                return new SearchResultBatch(Array.Empty<FileEntryRecord>(), 0, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
            }

            // 스레드 로컬 버퍼로 Lock Contention 제로화
            var partials = new ConcurrentBag<List<(int Id, int Score)>>();
            int totalMatches = 0;

            var terms = query.Terms;
            var termIsCho = query.TermIsCho;
            var excludes = query.Excludes;
            var pathTerms = query.PathTerms;
            var exts = query.Extensions;
            bool filesOnly = query.FilesOnly;
            bool dirsOnly = query.DirsOnly;
            bool hasSize = query.MinSize.HasValue || query.MaxSize.HasValue;
            bool hasTime = query.MinTimeTicks.HasValue || query.MaxTimeTicks.HasValue;

            if (totalCandidates < 8192)
            {
                // 소규모는 단일 스레드가 스레드 스케줄링 오버헤드 없이 더 빠름
                var local = new List<(int Id, int Score)>(Math.Min(1024, maxResults));
                for (int i = 0; i < totalCandidates; i++)
                {
                    if ((i & 1023) == 0 && ct.IsCancellationRequested) break;
                    int id = scopedIds is not null ? scopedIds[i] : i;
                    int sc = MatchNodeCore(id, choBuf, terms, termIsCho, excludes, pathTerms, exts, filesOnly, dirsOnly, hasSize, hasTime, query, includeHidden);
                    if (sc >= 0)
                    {
                        totalMatches++;
                        if (local.Count < maxResults * 2)
                            local.Add((id, sc));
                    }
                }
                partials.Add(local);
            }
            else
            {
                int chunkSize = Math.Max(4096, totalCandidates / (Environment.ProcessorCount * 2));
                var rangePartitioner = Partitioner.Create(0, totalCandidates, chunkSize);
                Parallel.ForEach(
                    rangePartitioner,
                    new ParallelOptions { CancellationToken = ct },
                    () => new List<(int Id, int Score)>(256),
                    (range, state, local) =>
                    {
                        int localMatchCount = 0;
                        int start = range.Item1;
                        int end = range.Item2;
                        for (int i = start; i < end; i++)
                        {
                            if ((i & 2047) == 0 && ct.IsCancellationRequested)
                            {
                                state.Stop();
                                break;
                            }
                            int id = scopedIds is not null ? scopedIds[i] : i;
                            int sc = MatchNodeCore(id, choBuf, terms, termIsCho, excludes, pathTerms, exts, filesOnly, dirsOnly, hasSize, hasTime, query, includeHidden);
                            if (sc >= 0)
                            {
                                localMatchCount++;
                                if (local.Count < maxResults)
                                    local.Add((id, sc));
                            }
                        }
                        if (localMatchCount > 0)
                            Interlocked.Add(ref totalMatches, localMatchCount);
                        return local;
                    },
                    local =>
                    {
                        if (local.Count > 0)
                            partials.Add(local);
                    });
            }

            // 결과 병합 및 관련도 정렬
            var merged = new List<(int Id, int Score)>(Math.Min(totalMatches, maxResults * 2));
            foreach (var list in partials)
                merged.AddRange(list);

            merged.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                return _mtime[b.Id].CompareTo(_mtime[a.Id]);
            });

            int take = Math.Min(merged.Count, maxResults);
            var results = new List<FileEntryRecord>(take);
            for (int i = 0; i < take; i++)
            {
                int id = merged[i].Id;
                string fullPath = GetPathCore(id);
                string name = GetNameCore(id);
                bool isDir = (_flags[id] & FDir) != 0;
                bool isHidden = (_flags[id] & FHidden) != 0;
                string dirPath = _parent[id] >= 0 ? GetPathCore(_parent[id]) : string.Empty;
                string ext = isDir ? string.Empty : Path.GetExtension(name);
                results.Add(new FileEntryRecord(
                    id, name, fullPath, dirPath, ext, isDir, _size[id], _mtime[id], isHidden, null, merged[i].Score
                ));
            }

            sw.Stop();
            return new SearchResultBatch(results, totalMatches, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
        }
        catch (OperationCanceledException)
        {
            return new SearchResultBatch(Array.Empty<FileEntryRecord>(), 0, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    private int[] CollectSubtreeIdsCore(int rootNode, CancellationToken ct)
    {
        var list = new List<int>(4096);
        var stack = new Stack<int>(256);
        int c = _firstChild[rootNode];
        while (c >= 0)
        {
            stack.Push(c);
            c = _nextSibling[c];
        }

        while (stack.Count > 0)
        {
            if ((list.Count & 4095) == 0 && ct.IsCancellationRequested) break;
            int id = stack.Pop();
            if ((_flags[id] & FDeleted) != 0) continue;
            list.Add(id);
            if ((_flags[id] & FDir) != 0)
            {
                int child = _firstChild[id];
                while (child >= 0)
                {
                    stack.Push(child);
                    child = _nextSibling[child];
                }
            }
        }
        return list.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MatchNodeCore(
        int id,
        char[]? choBuf,
        List<string> terms,
        List<bool> termIsCho,
        List<string> excludes,
        List<string> pathTerms,
        HashSet<string> exts,
        bool filesOnly,
        bool dirsOnly,
        bool hasSize,
        bool hasTime,
        SearchQuery query,
        bool includeHidden)
    {
        byte fl = _flags[id];
        if ((fl & (FDeleted | FRoot)) != 0) return -1;
        if (!includeHidden && (fl & FHidden) != 0) return -1;

        bool isDir = (fl & FDir) != 0;
        if (filesOnly && isDir) return -1;
        if (dirsOnly && !isDir) return -1;
        if (hasSize && (isDir || !query.PassesSize(_size[id]))) return -1;
        if (hasTime && !query.PassesTime(_mtime[id])) return -1;

        int off = _nameOff[id];
        int len = _nameLen[id];
        ReadOnlySpan<char> lowerName = _lower.AsSpan(off, len);

        // 확장자 필터 (Allocation Zero)
        if (exts.Count > 0)
        {
            if (isDir) return -1;
            int dot = lowerName.LastIndexOf('.');
            if (dot < 0) return -1;
            if (!exts.Contains(lowerName[dot..].ToString())) return -1;
        }

        // 제외어 필터
        for (int i = 0; i < excludes.Count; i++)
        {
            if (lowerName.IndexOf(excludes[i].AsSpan(), StringComparison.Ordinal) >= 0)
                return -1;
        }

        // 키워드 매칭 + 점수 계산
        int score = isDir ? 15 : 10;
        for (int i = 0; i < terms.Count; i++)
        {
            var termSpan = terms[i].AsSpan();
            int pos = lowerName.IndexOf(termSpan, StringComparison.Ordinal);
            if (pos < 0 && termIsCho[i] && choBuf is not null)
            {
                pos = choBuf.AsSpan(off, len).IndexOf(termSpan, StringComparison.Ordinal);
            }
            if (pos < 0) return -1;

            if (pos == 0)
            {
                score += (len == termSpan.Length) ? 100 : 50;
            }
            else if (lowerName[pos - 1] is ' ' or '_' or '-' or '.' or '[' or '(')
            {
                score += 25;
            }
            else
            {
                score += 10;
            }
        }

        // 경로 키워드 필터 (필요할 때만 경로 조합)
        if (pathTerms.Count > 0)
        {
            string fullLower = GetPathCore(id).ToLowerInvariant();
            for (int i = 0; i < pathTerms.Count; i++)
            {
                if (!fullLower.Contains(pathTerms[i], StringComparison.Ordinal))
                    return -1;
            }
        }

        return score;
    }

    /// <summary>
    /// 압축 바이너리 스냅샷 저장 (index.bin).
    /// </summary>
    public void Save(string filePath)
    {
        _lock.EnterReadLock();
        try
        {
            var tmp = filePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            using (var bw = new BinaryWriter(gz, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(MagicHeader);
                bw.Write(FormatVersion);
                bw.Write(_count);
                bw.Write(_liveFiles);
                bw.Write(_liveDirs);
                bw.Write(_poolLen);

                bw.Write(_roots.Count);
                foreach (var r in _roots) bw.Write(r);

                for (int i = 0; i < _count; i++) bw.Write(_nameOff[i]);
                for (int i = 0; i < _count; i++) bw.Write(_nameLen[i]);
                for (int i = 0; i < _count; i++) bw.Write(_parent[i]);
                for (int i = 0; i < _count; i++) bw.Write(_firstChild[i]);
                for (int i = 0; i < _count; i++) bw.Write(_nextSibling[i]);
                for (int i = 0; i < _count; i++) bw.Write(_size[i]);
                for (int i = 0; i < _count; i++) bw.Write(_mtime[i]);
                bw.Write(_flags, 0, _count);

                // 원본 문자 풀을 UTF-8 대신 UTF-16LE 청크로 바로 직렬화 (초고속 복원)
                var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_orig.AsSpan(0, _poolLen));
                bw.Write(bytes);
            }
            File.Move(tmp, filePath, overwrite: true);
        }
        catch { }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>
    /// 압축 바이너리 스냅샷 로드 (재실행 시 1초 이내 RAM 복원).
    /// </summary>
    public bool Load(string filePath)
    {
        if (!File.Exists(filePath)) return false;

        _lock.EnterWriteLock();
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var br = new BinaryReader(gz, Encoding.UTF8, leaveOpen: false);

            uint magic = br.ReadUInt32();
            int ver = br.ReadInt32();
            if (magic != MagicHeader || ver != FormatVersion)
                return false;

            int count = br.ReadInt32();
            int liveFiles = br.ReadInt32();
            int liveDirs = br.ReadInt32();
            int poolLen = br.ReadInt32();
            if (count < 0 || poolLen < 0) return false;

            int rootCount = br.ReadInt32();
            var roots = new List<int>(rootCount);
            for (int i = 0; i < rootCount; i++) roots.Add(br.ReadInt32());

            int cap = Math.Max(1024, count);
            _capacity = cap;
            _count = count;
            _liveFiles = liveFiles;
            _liveDirs = liveDirs;
            _poolLen = poolLen;
            _roots.Clear();
            _roots.AddRange(roots);

            _nameOff = new int[cap];
            _nameLen = new ushort[cap];
            _parent = new int[cap];
            _firstChild = new int[cap];
            _nextSibling = new int[cap];
            _size = new long[cap];
            _mtime = new long[cap];
            _flags = new byte[cap];

            for (int i = 0; i < count; i++) _nameOff[i] = br.ReadInt32();
            for (int i = 0; i < count; i++) _nameLen[i] = br.ReadUInt16();
            for (int i = 0; i < count; i++) _parent[i] = br.ReadInt32();
            for (int i = 0; i < count; i++) _firstChild[i] = br.ReadInt32();
            for (int i = 0; i < count; i++) _nextSibling[i] = br.ReadInt32();
            for (int i = 0; i < count; i++) _size[i] = br.ReadInt64();
            for (int i = 0; i < count; i++) _mtime[i] = br.ReadInt64();
            ReadExactly(br.BaseStream, _flags.AsSpan(0, count));

            int poolCap = Math.Max(65536, poolLen);
            _orig = new char[poolCap];
            _lower = new char[poolCap];
            _cho = null;

            var destBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_orig.AsSpan(0, poolLen));
            ReadExactly(br.BaseStream, destBytes);

            HangulHelper.FillLower(_orig.AsSpan(0, poolLen), _lower.AsSpan(0, poolLen));
            return true;
        }
        catch
        {
            Clear();
            return false;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = stream.Read(buffer[offset..]);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    public static string NormalizeDir(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        if (p.Length == 2 && p[1] == ':') return p + "\\";
        if (p.Length > 3 && p.EndsWith('\\')) return p.TrimEnd('\\');
        return p;
    }

    public static string NormalizePath(string path)
    {
        var p = path.Trim().Replace('/', '\\');
        if (p.Length > 3 && p.EndsWith('\\')) return p.TrimEnd('\\');
        return p;
    }

    public void Dispose()
    {
        _lock.Dispose();
    }
}
