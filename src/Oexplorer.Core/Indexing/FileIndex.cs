using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Oexplorer.Core.Models;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// 초고밀도 Struct-of-Arrays (SoA) + UTF-8 연속 바이트 풀 기반 인메모리 파일 인덱스.
/// - 파일명을 UTF-8 바이트 풀에 연속 저장(ASCII 비중 99% 환경에서 UTF-16 대비 메모리 50% 절감 + L2/L3 캐시 적중률 2배)
/// - 소문자 검색 버퍼(_lowerUtf8)는 검색 시 지연 생성 & 유휴 시 자동 해제 (평소 대기 메모리 0MB, 검색 시 AVX2 SIMD 1바이트 초고속 매칭)
/// - 초성 검색은 비-ASCII 플래그(FNonAscii)로 99% ASCII 노드를 O(1) 스킵하고 한글 노드만 stackalloc 즉석 매칭 (43MB _cho 버퍼 영구 제거)
/// - 크기/수정시각 4바이트 압축(uint + >4GB 오버플로 딕셔너리, Unix 초)으로 노드당 27바이트 달성
/// - v2 압축 바이너리 스냅샷 저장/복원 + v1 레거시 스냅샷 무중단 마이그레이션 지원
/// </summary>
public sealed class FileIndex : IDisposable
{
    public const byte FDir = 1;
    public const byte FDeleted = 2;
    public const byte FRoot = 4;
    public const byte FHidden = 8;
    public const byte FNonAscii = 16;

    private const uint MagicHeader = 0x4F455849; // "OEXI"
    private const int FormatVersionV1 = 1;
    private const int FormatVersionV2 = 2;
    private static readonly long UnixEpochTicks = DateTime.UnixEpoch.Ticks;

    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private readonly object _lowerGate = new();
    private readonly List<int> _roots = new();
    private Dictionary<int, long> _largeSizes = new();

    // Struct-of-Arrays (SoA) 초고밀도 노드 테이블 (노드당 27바이트)
    private int _count;
    private int _liveFiles;
    private int _liveDirs;
    private int _capacity;

    private int[] _nameOff;
    private ushort[] _nameLen;
    private int[] _parent;
    private int[] _firstChild;
    private int[] _nextSibling;
    private uint[] _size;
    private uint[] _mtimeSec;
    private byte[] _flags;

    // 연속 UTF-8 문자 풀 (캐시 지역성 극대화 + 메모리 50% 절감)
    private int _poolLen;
    private byte[] _origUtf8;
    private byte[]? _lowerUtf8;
    private long _lastSearchTick;

    public bool LoadedFromLegacyV1 { get; private set; }

    public FileIndex(int initialCapacity = 16384, int initialPoolBytes = 512 * 1024)
    {
        _capacity = Math.Max(1024, initialCapacity);
        _nameOff = new int[_capacity];
        _nameLen = new ushort[_capacity];
        _parent = new int[_capacity];
        _firstChild = new int[_capacity];
        _nextSibling = new int[_capacity];
        _size = new uint[_capacity];
        _mtimeSec = new uint[_capacity];
        _flags = new byte[_capacity];

        int poolCap = Math.Max(65536, initialPoolBytes);
        _origUtf8 = new byte[poolCap];
        _lowerUtf8 = null;
    }

    public int LiveFileCount { get { _lock.EnterReadLock(); try { return _liveFiles; } finally { _lock.ExitReadLock(); } } }
    public int LiveDirCount { get { _lock.EnterReadLock(); try { return _liveDirs; } finally { _lock.ExitReadLock(); } } }
    public int TotalLiveCount { get { _lock.EnterReadLock(); try { return _liveFiles + _liveDirs; } finally { _lock.ExitReadLock(); } } }
    public int NodeCount { get { _lock.EnterReadLock(); try { return _count; } finally { _lock.ExitReadLock(); } } }
    public int PoolByteLength { get { _lock.EnterReadLock(); try { return _poolLen; } finally { _lock.ExitReadLock(); } } }

    public long MemoryBytes
    {
        get
        {
            _lock.EnterReadLock();
            try
            {
                // 노드당: 4*int(16) + ushort(2) + 2*uint(8) + byte(1) = 27 bytes
                long nodes = (long)_capacity * (sizeof(int) * 4 + sizeof(ushort) + sizeof(uint) * 2 + sizeof(byte));
                var lower = Volatile.Read(ref _lowerUtf8);
                long pools = (long)_origUtf8.Length + (lower is not null ? lower.Length : 0L);
                long overflow = (long)_largeSizes.Count * 24;
                return nodes + pools + overflow;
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
            _largeSizes.Clear();
            _lowerUtf8 = null;
        }
        finally { _lock.ExitWriteLock(); }
    }

    /// <summary>
    /// 스캔 완료 후 과잉 예약된 배열 슬롯을 정리해 LOH 점유를 최소화합니다.
    /// </summary>
    public void TrimExcess()
    {
        _lock.EnterWriteLock();
        try
        {
            int targetCap = Math.Max(1024, _count + Math.Min(4096, _count / 50));
            if (_capacity > targetCap + 4096)
            {
                Array.Resize(ref _nameOff, targetCap);
                Array.Resize(ref _nameLen, targetCap);
                Array.Resize(ref _parent, targetCap);
                Array.Resize(ref _firstChild, targetCap);
                Array.Resize(ref _nextSibling, targetCap);
                Array.Resize(ref _size, targetCap);
                Array.Resize(ref _mtimeSec, targetCap);
                Array.Resize(ref _flags, targetCap);
                _capacity = targetCap;
            }

            int targetPool = Math.Max(65536, _poolLen + Math.Min(131072, _poolLen / 50));
            if (_origUtf8.Length > targetPool + 65536)
            {
                Array.Resize(ref _origUtf8, targetPool);
                if (_lowerUtf8 is not null)
                    Array.Resize(ref _lowerUtf8, targetPool);
            }
        }
        finally { _lock.ExitWriteLock(); }
    }

    /// <summary>
    /// 다른 FileIndex의 내부 배열 소유권을 O(1)로 이전받아 3중 메모리 복제 없이 라이브 교체합니다.
    /// </summary>
    public void AdoptFrom(FileIndex source)
    {
        if (ReferenceEquals(this, source)) return;

        _lock.EnterWriteLock();
        source._lock.EnterWriteLock();
        try
        {
            _count = source._count;
            _liveFiles = source._liveFiles;
            _liveDirs = source._liveDirs;
            _capacity = source._capacity;
            _poolLen = source._poolLen;

            _nameOff = source._nameOff;
            _nameLen = source._nameLen;
            _parent = source._parent;
            _firstChild = source._firstChild;
            _nextSibling = source._nextSibling;
            _size = source._size;
            _mtimeSec = source._mtimeSec;
            _flags = source._flags;
            _origUtf8 = source._origUtf8;
            _lowerUtf8 = null; // 지연 생성으로 즉시 메모리 회수

            _roots.Clear();
            _roots.AddRange(source._roots);
            _largeSizes = source._largeSizes;
            LoadedFromLegacyV1 = false;

            // source 참조 해제하여 즉시 GC 대상화
            source._count = 0;
            source._liveFiles = 0;
            source._liveDirs = 0;
            source._capacity = 0;
            source._poolLen = 0;
            source._nameOff = Array.Empty<int>();
            source._nameLen = Array.Empty<ushort>();
            source._parent = Array.Empty<int>();
            source._firstChild = Array.Empty<int>();
            source._nextSibling = Array.Empty<int>();
            source._size = Array.Empty<uint>();
            source._mtimeSec = Array.Empty<uint>();
            source._flags = Array.Empty<byte>();
            source._origUtf8 = Array.Empty<byte>();
            source._lowerUtf8 = null;
            source._roots.Clear();
            source._largeSizes = new Dictionary<int, long>();
        }
        finally
        {
            source._lock.ExitWriteLock();
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// 마지막 검색 후 일정 시간 유휴 상태이면 임시 소문자 검색 버퍼(_lowerUtf8)를 해제하여 RAM을 환원합니다.
    /// </summary>
    public bool ReleaseSearchBuffersIfIdle(TimeSpan idleThreshold)
    {
        if (Volatile.Read(ref _lowerUtf8) is null) return false;
        long last = Volatile.Read(ref _lastSearchTick);
        if (last > 0 && (Environment.TickCount64 - last) < (long)idleThreshold.TotalMilliseconds)
            return false;

        if (!_lock.TryEnterWriteLock(50)) return false;
        try
        {
            if (_lowerUtf8 is null) return false;
            last = Volatile.Read(ref _lastSearchTick);
            if (last > 0 && (Environment.TickCount64 - last) < (long)idleThreshold.TotalMilliseconds)
                return false;

            _lowerUtf8 = null;
            return true;
        }
        finally { _lock.ExitWriteLock(); }
    }

    private void EnsureNodeCapacity(int needed)
    {
        if (needed <= _capacity) return;
        // 1.25x 성장률로 대용량 LOH 과할당(2배 폭증) 차단
        int grown = _capacity < 65536 ? _capacity * 2 : _capacity + (_capacity >> 2);
        int newCap = Math.Max(needed, grown);
        Array.Resize(ref _nameOff, newCap);
        Array.Resize(ref _nameLen, newCap);
        Array.Resize(ref _parent, newCap);
        Array.Resize(ref _firstChild, newCap);
        Array.Resize(ref _nextSibling, newCap);
        Array.Resize(ref _size, newCap);
        Array.Resize(ref _mtimeSec, newCap);
        Array.Resize(ref _flags, newCap);
        _capacity = newCap;
    }

    private void EnsurePoolCapacity(int needed)
    {
        if (needed <= _origUtf8.Length) return;
        int cur = _origUtf8.Length;
        int grown = cur < (2 * 1024 * 1024) ? cur * 2 : cur + (cur >> 2);
        int newCap = Math.Max(needed, grown);
        Array.Resize(ref _origUtf8, newCap);
        if (_lowerUtf8 is not null)
            Array.Resize(ref _lowerUtf8, newCap);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint TicksToUnixSec(long ticks)
    {
        if (ticks <= UnixEpochTicks) return 0;
        long sec = (ticks - UnixEpochTicks) / TimeSpan.TicksPerSecond;
        return sec >= uint.MaxValue ? uint.MaxValue : (uint)sec;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long UnixSecToTicks(uint sec)
        => sec == 0 ? 0L : UnixEpochTicks + (long)sec * TimeSpan.TicksPerSecond;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long GetSizeCore(int id)
    {
        uint s = _size[id];
        return s == uint.MaxValue && _largeSizes.TryGetValue(id, out long big) ? big : s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetSizeCore(int id, long size, bool isNew)
    {
        if (size <= 0)
        {
            _size[id] = 0;
            if (!isNew && _largeSizes.Count > 0) _largeSizes.Remove(id);
        }
        else if (size >= uint.MaxValue)
        {
            _size[id] = uint.MaxValue;
            _largeSizes[id] = size;
        }
        else
        {
            _size[id] = (uint)size;
            if (!isNew && _largeSizes.Count > 0) _largeSizes.Remove(id);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FillLowerAsciiUtf8(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        for (int i = 0; i < src.Length; i++)
        {
            byte b = src[i];
            dst[i] = (uint)(b - (byte)'A') <= ('Z' - 'A') ? (byte)(b | 0x20) : b;
        }
    }

    private int WriteNameUtf8Core(ReadOnlySpan<char> name, out ushort byteLen, out bool hasNonAscii)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
        EnsurePoolCapacity(_poolLen + Math.Min(maxBytes, ushort.MaxValue));

        int off = _poolLen;
        int written;
        if (maxBytes <= _origUtf8.Length - off)
        {
            written = Encoding.UTF8.GetBytes(name, _origUtf8.AsSpan(off));
            if (written > ushort.MaxValue) written = ushort.MaxValue;
        }
        else
        {
            int actual = Math.Min(Encoding.UTF8.GetByteCount(name), ushort.MaxValue);
            EnsurePoolCapacity(_poolLen + actual);
            written = Encoding.UTF8.GetBytes(name, _origUtf8.AsSpan(off, actual));
        }

        _poolLen += written;
        byteLen = (ushort)written;

        bool nonAscii = false;
        var span = _origUtf8.AsSpan(off, written);
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] >= 0x80) { nonAscii = true; break; }
        }
        hasNonAscii = nonAscii;

        if (_lowerUtf8 is not null)
            FillLowerAsciiUtf8(span, _lowerUtf8.AsSpan(off, written));

        return off;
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
            int estBytes = 0;
            for (int i = 0; i < items.Count; i++)
                estBytes += items[i].Name.Length + 4;
            EnsurePoolCapacity(_poolLen + estBytes);

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                ids[i] = AddCore(parentId, it.Name.AsSpan(), it.IsDir, it.Size, it.MTimeTicks, it.IsHidden, isRoot: false);
            }
        }
        finally { _lock.ExitWriteLock(); }
        return ids;
    }

    /// <summary>
    /// 스캐너용 Zero-Allocation 배치 추가 (호출자의 List&lt;int&gt; 버퍼 재사용).
    /// </summary>
    public void AddBatchInto(int parentId, IReadOnlyList<BatchItem> items, List<int> outIds)
    {
        outIds.Clear();
        if (items.Count == 0) return;
        if (outIds.Capacity < items.Count) outIds.Capacity = items.Count;

        _lock.EnterWriteLock();
        try
        {
            EnsureNodeCapacity(_count + items.Count);
            int estBytes = 0;
            for (int i = 0; i < items.Count; i++)
                estBytes += items[i].Name.Length + 4;
            EnsurePoolCapacity(_poolLen + estBytes);

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                outIds.Add(AddCore(parentId, it.Name.AsSpan(), it.IsDir, it.Size, it.MTimeTicks, it.IsHidden, isRoot: false));
            }
        }
        finally { _lock.ExitWriteLock(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int AddCore(int parentId, ReadOnlySpan<char> name, bool isDir, long size, long mtimeTicks, bool isHidden, bool isRoot)
    {
        EnsureNodeCapacity(_count + 1);
        int off = WriteNameUtf8Core(name, out ushort byteLen, out bool hasNonAscii);

        int id = _count++;
        _nameOff[id] = off;
        _nameLen[id] = byteLen;
        _parent[id] = parentId;
        _firstChild[id] = -1;
        _nextSibling[id] = -1;
        SetSizeCore(id, isDir ? 0 : size, isNew: true);
        _mtimeSec[id] = TicksToUnixSec(mtimeTicks);

        byte fl = 0;
        if (isDir) fl |= FDir;
        if (isRoot) fl |= FRoot;
        if (isHidden) fl |= FHidden;
        if (hasNonAscii) fl |= FNonAscii;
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
    /// 검색 요청 시 최초 1회 지연 생성 (O(poolLen), ~5~8ms).
    /// </summary>
    private byte[] EnsureLowerBuffer()
    {
        var lower = Volatile.Read(ref _lowerUtf8);
        if (lower is not null && lower.Length >= _poolLen)
            return lower;

        lock (_lowerGate)
        {
            lower = _lowerUtf8;
            if (lower is not null && lower.Length >= _poolLen)
                return lower;

            var buf = new byte[_origUtf8.Length];
            FillLowerAsciiUtf8(_origUtf8.AsSpan(0, _poolLen), buf.AsSpan(0, _poolLen));
            Volatile.Write(ref _lowerUtf8, buf);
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
                SetSizeCore(existing, isDir ? 0 : size, isNew: false);
                _mtimeSec[existing] = TicksToUnixSec(mtimeTicks);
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

            int off = WriteNameUtf8Core(newName.AsSpan(), out ushort byteLen, out bool hasNonAscii);
            _nameOff[id] = off;
            _nameLen[id] = byteLen;
            if (hasNonAscii) _flags[id] |= FNonAscii;
            else _flags[id] &= unchecked((byte)~FNonAscii);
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

    private bool NameEqualsIgnoreCase(int id, ReadOnlySpan<char> name)
    {
        int byteLen = _nameLen[id];
        if ((_flags[id] & FNonAscii) == 0)
        {
            if (byteLen != name.Length) return false;
            var bytes = _origUtf8.AsSpan(_nameOff[id], byteLen);
            for (int i = 0; i < byteLen; i++)
            {
                char a = (char)bytes[i];
                char b = name[i];
                if (a == b) continue;
                if (HangulHelper.FastToLower(a) != HangulHelper.FastToLower(b))
                    return false;
            }
            return true;
        }

        Span<char> buf = byteLen <= 512 ? stackalloc char[byteLen] : new char[byteLen];
        int chars = Encoding.UTF8.GetChars(_origUtf8.AsSpan(_nameOff[id], byteLen), buf);
        return buf[..chars].Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private string GetNameCore(int id)
        => Encoding.UTF8.GetString(_origUtf8, _nameOff[id], _nameLen[id]);

    public string GetPath(int id)
    {
        _lock.EnterReadLock();
        try { return GetPathCore(id); }
        finally { _lock.ExitReadLock(); }
    }

    private string GetPathCore(int id)
    {
        Span<int> chain = stackalloc int[128];
        int depth = 0;
        int cur = id;
        while (cur >= 0 && depth < chain.Length)
        {
            chain[depth++] = cur;
            cur = _parent[cur];
        }

        int totalChars = 0;
        for (int i = depth - 1; i >= 0; i--)
        {
            int idx = chain[i];
            int bLen = _nameLen[idx];
            totalChars += (_flags[idx] & FNonAscii) == 0
                ? bLen
                : Encoding.UTF8.GetCharCount(_origUtf8.AsSpan(_nameOff[idx], bLen));
            if (i > 0 && bLen > 0 && _origUtf8[_nameOff[idx] + bLen - 1] != (byte)'\\')
                totalChars++;
        }

        return string.Create(totalChars, (this, id), static (dst, state) =>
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
                int off = self._nameOff[n];
                int bLen = self._nameLen[n];
                if ((self._flags[n] & FNonAscii) == 0)
                {
                    var src = self._origUtf8.AsSpan(off, bLen);
                    for (int k = 0; k < bLen; k++)
                        dst[pos++] = (char)src[k];
                }
                else
                {
                    pos += Encoding.UTF8.GetChars(self._origUtf8.AsSpan(off, bLen), dst[pos..]);
                }

                if (i > 0 && bLen > 0 && self._origUtf8[off + bLen - 1] != (byte)'\\')
                    dst[pos++] = '\\';
            }
        });
    }

    /// <summary>
    /// 초고속 인메모리 멀티코어(Parallel) + UTF-8 AVX2 SIMD ReadOnlySpan 검색.
    /// </summary>
    public SearchResultBatch Search(SearchQuery query, int maxResults = 5000, bool includeHidden = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        Volatile.Write(ref _lastSearchTick, Environment.TickCount64);

        _lock.EnterReadLock();
        try
        {
            int count = _count;
            if (count == 0 || query.IsEmpty)
            {
                return new SearchResultBatch(Array.Empty<FileEntryRecord>(), 0, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
            }

            byte[] lowerBuf = EnsureLowerBuffer();

            // 스코프 디렉터리가 지정되면 해당 서브트리 노드만 수집 (O(서브트리 크기))
            int[]? scopedIds = null;
            if (!string.IsNullOrEmpty(query.ScopeDir))
            {
                int scopeNode = FindPathCore(query.ScopeDir);
                if (scopeNode < 0)
                {
                    return new SearchResultBatch(Array.Empty<FileEntryRecord>(), 0, sw.Elapsed.TotalMilliseconds, false, query.RawQuery);
                }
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

            // 쿼리 토큰을 UTF-8 소문자 바이트 배열로 1회 사전 변환 (루프 내 Zero-Allocation)
            var terms = query.Terms;
            var termIsCho = query.TermIsCho;
            var termBytes = new byte[terms.Count][];
            for (int i = 0; i < terms.Count; i++)
                termBytes[i] = Encoding.UTF8.GetBytes(terms[i]);

            var excludeBytes = new byte[query.Excludes.Count][];
            for (int i = 0; i < query.Excludes.Count; i++)
                excludeBytes[i] = Encoding.UTF8.GetBytes(query.Excludes[i]);

            byte[][]? extBytes = null;
            if (query.Extensions.Count > 0)
            {
                extBytes = new byte[query.Extensions.Count][];
                int k = 0;
                foreach (var ex in query.Extensions)
                    extBytes[k++] = Encoding.UTF8.GetBytes(ex.ToLowerInvariant());
            }

            var pathTerms = query.PathTerms;
            bool filesOnly = query.FilesOnly;
            bool dirsOnly = query.DirsOnly;
            bool hasSize = query.MinSize.HasValue || query.MaxSize.HasValue;
            bool hasTime = query.MinTimeTicks.HasValue || query.MaxTimeTicks.HasValue;
            uint minSec = query.MinTimeTicks.HasValue ? TicksToUnixSec(query.MinTimeTicks.Value) : 0;
            uint maxSec = query.MaxTimeTicks.HasValue ? TicksToUnixSec(query.MaxTimeTicks.Value) : uint.MaxValue;

            var partials = new ConcurrentBag<List<(int Id, int Score)>>();
            int totalMatches = 0;

            if (totalCandidates < 8192)
            {
                var local = new List<(int Id, int Score)>(Math.Min(1024, maxResults));
                for (int i = 0; i < totalCandidates; i++)
                {
                    if ((i & 1023) == 0 && ct.IsCancellationRequested) break;
                    int id = scopedIds is not null ? scopedIds[i] : i;
                    int sc = MatchNodeCore(id, lowerBuf, terms, termBytes, termIsCho, excludeBytes, pathTerms, extBytes, filesOnly, dirsOnly, hasSize, hasTime, minSec, maxSec, query, includeHidden);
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
                            int sc = MatchNodeCore(id, lowerBuf, terms, termBytes, termIsCho, excludeBytes, pathTerms, extBytes, filesOnly, dirsOnly, hasSize, hasTime, minSec, maxSec, query, includeHidden);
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

            var merged = new List<(int Id, int Score)>(Math.Min(totalMatches, maxResults * 2));
            foreach (var list in partials)
                merged.AddRange(list);

            merged.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                return _mtimeSec[b.Id].CompareTo(_mtimeSec[a.Id]);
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
                    id, name, fullPath, dirPath, ext, isDir, GetSizeCore(id), UnixSecToTicks(_mtimeSec[id]), isHidden, null, merged[i].Score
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
        byte[] lowerBuf,
        List<string> terms,
        byte[][] termBytes,
        List<bool> termIsCho,
        byte[][] excludeBytes,
        List<string> pathTerms,
        byte[][]? extBytes,
        bool filesOnly,
        bool dirsOnly,
        bool hasSize,
        bool hasTime,
        uint minSec,
        uint maxSec,
        SearchQuery query,
        bool includeHidden)
    {
        byte fl = _flags[id];
        if ((fl & (FDeleted | FRoot)) != 0) return -1;
        if (!includeHidden && (fl & FHidden) != 0) return -1;

        bool isDir = (fl & FDir) != 0;
        if (filesOnly && isDir) return -1;
        if (dirsOnly && !isDir) return -1;
        if (hasSize && (isDir || !query.PassesSize(GetSizeCore(id)))) return -1;
        if (hasTime)
        {
            uint mt = _mtimeSec[id];
            if (mt < minSec || mt > maxSec) return -1;
        }

        int off = _nameOff[id];
        int len = _nameLen[id];
        ReadOnlySpan<byte> lowerName = lowerBuf.AsSpan(off, len);

        // 확장자 필터 (완전 Zero-Allocation 바이트 시퀀스 비교)
        if (extBytes is not null)
        {
            if (isDir) return -1;
            int dot = lowerName.LastIndexOf((byte)'.');
            if (dot < 0) return -1;
            var extSpan = lowerName[dot..];
            bool matchedExt = false;
            for (int i = 0; i < extBytes.Length; i++)
            {
                if (extSpan.SequenceEqual(extBytes[i])) { matchedExt = true; break; }
            }
            if (!matchedExt) return -1;
        }

        // 제외어 필터
        for (int i = 0; i < excludeBytes.Length; i++)
        {
            if (lowerName.IndexOf(excludeBytes[i]) >= 0)
                return -1;
        }

        // 키워드 매칭 + 점수 계산 (UTF-8 1바이트 SIMD + 비-ASCII 즉석 초성 매칭)
        int score = isDir ? 15 : 10;

        for (int i = 0; i < termBytes.Length; i++)
        {
            var tb = termBytes[i];
            int pos = lowerName.IndexOf(tb);
            if (pos < 0)
            {
                if (!termIsCho[i] || (fl & FNonAscii) == 0)
                    return -1;

                int choScore = MatchChosungCore(off, len, terms[i].AsSpan());
                if (choScore < 0) return -1;
                score += choScore;
                continue;
            }

            if (pos == 0)
            {
                score += (len == tb.Length) ? 100 : 50;
            }
            else if (lowerName[pos - 1] is (byte)' ' or (byte)'_' or (byte)'-' or (byte)'.' or (byte)'[' or (byte)'(')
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

    private int MatchChosungCore(int off, int byteLen, ReadOnlySpan<char> term)
    {
        Span<char> buf = byteLen <= 512 ? stackalloc char[byteLen] : new char[byteLen];
        int choLen = Encoding.UTF8.GetChars(_origUtf8.AsSpan(off, byteLen), buf);
        var slice = buf[..choLen];
        HangulHelper.FillChosung(slice, slice);

        int pos = slice.IndexOf(term, StringComparison.Ordinal);
        if (pos < 0) return -1;
        if (pos == 0) return choLen == term.Length ? 100 : 50;
        if (slice[pos - 1] is ' ' or '_' or '-' or '.' or '[' or '(') return 25;
        return 10;
    }

    /// <summary>
    /// v2 초고밀도 압축 바이너리 스냅샷 저장 (index.bin).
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
                bw.Write(FormatVersionV2);
                bw.Write(_count);
                bw.Write(_liveFiles);
                bw.Write(_liveDirs);
                bw.Write(_poolLen);

                bw.Write(_roots.Count);
                foreach (var r in _roots) bw.Write(r);

                bw.Write(_largeSizes.Count);
                foreach (var kv in _largeSizes)
                {
                    bw.Write(kv.Key);
                    bw.Write(kv.Value);
                }

                // 배열 일괄 직렬화 (MemoryMarshal.AsBytes로 Zero-Copy 고속 쓰기)
                bw.Write(MemoryMarshal.AsBytes(_nameOff.AsSpan(0, _count)));
                bw.Write(MemoryMarshal.AsBytes(_nameLen.AsSpan(0, _count)));
                bw.Write(MemoryMarshal.AsBytes(_parent.AsSpan(0, _count)));
                bw.Write(MemoryMarshal.AsBytes(_firstChild.AsSpan(0, _count)));
                bw.Write(MemoryMarshal.AsBytes(_nextSibling.AsSpan(0, _count)));
                bw.Write(MemoryMarshal.AsBytes(_size.AsSpan(0, _count)));
                bw.Write(MemoryMarshal.AsBytes(_mtimeSec.AsSpan(0, _count)));
                bw.Write(_flags, 0, _count);
                bw.Write(_origUtf8, 0, _poolLen);
            }
            File.Move(tmp, filePath, overwrite: true);
            LoadedFromLegacyV1 = false;
        }
        catch { }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>
    /// 압축 바이너리 스냅샷 로드 (v2 초고속 직렬 복원 + v1 레거시 자동 변환 로드).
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
            if (magic != MagicHeader) return false;

            if (ver == FormatVersionV2)
            {
                LoadedFromLegacyV1 = false;
                return LoadV2Core(br);
            }
            if (ver == FormatVersionV1)
            {
                bool ok = LoadV1AndMigrateCore(br);
                LoadedFromLegacyV1 = ok;
                return ok;
            }
            return false;
        }
        catch
        {
            ClearCoreUnlocked();
            return false;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void ClearCoreUnlocked()
    {
        _count = 0;
        _liveFiles = 0;
        _liveDirs = 0;
        _poolLen = 0;
        _roots.Clear();
        _largeSizes.Clear();
        _lowerUtf8 = null;
    }

    private bool LoadV2Core(BinaryReader br)
    {
        int count = br.ReadInt32();
        int liveFiles = br.ReadInt32();
        int liveDirs = br.ReadInt32();
        int poolLen = br.ReadInt32();
        if (count < 0 || poolLen < 0) return false;

        int rootCount = br.ReadInt32();
        var roots = new List<int>(rootCount);
        for (int i = 0; i < rootCount; i++) roots.Add(br.ReadInt32());

        int largeCount = br.ReadInt32();
        var largeSizes = new Dictionary<int, long>(largeCount);
        for (int i = 0; i < largeCount; i++)
        {
            int k = br.ReadInt32();
            long v = br.ReadInt64();
            largeSizes[k] = v;
        }

        int cap = Math.Max(1024, count);
        _capacity = cap;
        _count = count;
        _liveFiles = liveFiles;
        _liveDirs = liveDirs;
        _poolLen = poolLen;
        _roots.Clear();
        _roots.AddRange(roots);
        _largeSizes = largeSizes;

        _nameOff = new int[cap];
        _nameLen = new ushort[cap];
        _parent = new int[cap];
        _firstChild = new int[cap];
        _nextSibling = new int[cap];
        _size = new uint[cap];
        _mtimeSec = new uint[cap];
        _flags = new byte[cap];

        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_nameOff.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_nameLen.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_parent.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_firstChild.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_nextSibling.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_size.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(_mtimeSec.AsSpan(0, count)));
        ReadExactly(br.BaseStream, _flags.AsSpan(0, count));

        int poolCap = Math.Max(65536, poolLen);
        _origUtf8 = new byte[poolCap];
        _lowerUtf8 = null; // 지연 생성 (대기 RAM 22MB 절감)

        ReadExactly(br.BaseStream, _origUtf8.AsSpan(0, poolLen));
        return true;
    }

    private bool LoadV1AndMigrateCore(BinaryReader br)
    {
        int count = br.ReadInt32();
        int liveFiles = br.ReadInt32();
        int liveDirs = br.ReadInt32();
        int charPoolLen = br.ReadInt32();
        if (count < 0 || charPoolLen < 0) return false;

        int rootCount = br.ReadInt32();
        var roots = new List<int>(rootCount);
        for (int i = 0; i < rootCount; i++) roots.Add(br.ReadInt32());

        int cap = Math.Max(1024, count);
        var oldOff = new int[cap];
        var oldLen = new ushort[cap];
        var parent = new int[cap];
        var firstChild = new int[cap];
        var nextSibling = new int[cap];
        var size = new uint[cap];
        var mtimeSec = new uint[cap];
        var flags = new byte[cap];
        var largeSizes = new Dictionary<int, long>();

        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(oldOff.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(oldLen.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(parent.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(firstChild.AsSpan(0, count)));
        ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(nextSibling.AsSpan(0, count)));

        for (int i = 0; i < count; i++)
        {
            long s = br.ReadInt64();
            if (s >= uint.MaxValue) { size[i] = uint.MaxValue; largeSizes[i] = s; }
            else size[i] = s > 0 ? (uint)s : 0u;
        }
        for (int i = 0; i < count; i++)
            mtimeSec[i] = TicksToUnixSec(br.ReadInt64());

        ReadExactly(br.BaseStream, flags.AsSpan(0, count));

        // v1 UTF-16 풀을 임시 버퍼로 읽어 UTF-8 풀로 컴팩트 변환
        var oldOrig = ArrayPool<char>.Shared.Rent(Math.Max(1, charPoolLen));
        try
        {
            ReadExactly(br.BaseStream, MemoryMarshal.AsBytes(oldOrig.AsSpan(0, charPoolLen)));

            // UTF-8 예상 바이트 크기 계산 (보통 charPoolLen * 1.05 수준)
            int estBytes = Math.Max(65536, charPoolLen + (charPoolLen >> 3));
            var utf8Pool = new byte[estBytes];
            int writePos = 0;

            for (int i = 0; i < count; i++)
            {
                var chars = oldOrig.AsSpan(oldOff[i], oldLen[i]);
                int maxB = Encoding.UTF8.GetMaxByteCount(chars.Length);
                if (writePos + maxB > utf8Pool.Length)
                    Array.Resize(ref utf8Pool, Math.Max(writePos + maxB, utf8Pool.Length + (utf8Pool.Length >> 2)));

                int bLen = Encoding.UTF8.GetBytes(chars, utf8Pool.AsSpan(writePos));
                if (bLen > ushort.MaxValue) bLen = ushort.MaxValue;

                oldOff[i] = writePos;
                oldLen[i] = (ushort)bLen;

                bool nonAscii = false;
                for (int k = 0; k < bLen; k++)
                {
                    if (utf8Pool[writePos + k] >= 0x80) { nonAscii = true; break; }
                }
                if (nonAscii) flags[i] |= FNonAscii;

                writePos += bLen;
            }

            if (utf8Pool.Length > writePos + 65536)
                Array.Resize(ref utf8Pool, Math.Max(65536, writePos));

            _capacity = cap;
            _count = count;
            _liveFiles = liveFiles;
            _liveDirs = liveDirs;
            _poolLen = writePos;
            _roots.Clear();
            _roots.AddRange(roots);
            _largeSizes = largeSizes;
            _nameOff = oldOff;
            _nameLen = oldLen;
            _parent = parent;
            _firstChild = firstChild;
            _nextSibling = nextSibling;
            _size = size;
            _mtimeSec = mtimeSec;
            _flags = flags;
            _origUtf8 = utf8Pool;
            _lowerUtf8 = null;
            return true;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(oldOrig);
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
