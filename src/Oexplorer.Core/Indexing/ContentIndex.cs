using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using Microsoft.Data.Sqlite;
using Oexplorer.Core.Models;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// SQLite FTS5(WAL 모드, BM25 랭킹) + 저우선순위 백그라운드 텍스트 추출 기반 초고속 본문 검색 엔진.
/// 일반 텍스트/코드 + Office OpenXML(.docx/.xlsx/.pptx) + 한글(.hwpx) 본문을 지원합니다.
/// </summary>
public sealed class ContentIndex : IDisposable
{
    private const int THREAD_MODE_BACKGROUND_BEGIN = 0x00010000;
    private const int THREAD_MODE_BACKGROUND_END = 0x00020000;
    private const long MaxFileBytes = 8 * 1024 * 1024; // 8MB 제한
    private const int MaxCharsPerFile = 40_000; // 80KB 미만으로 LOH(>85KB) 할당 회피

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    private static readonly HashSet<string> PlainTextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".csv", ".tsv", ".log", ".ini", ".cfg", ".conf",
        ".json", ".xml", ".yaml", ".yml", ".toml", ".html", ".htm", ".css", ".scss",
        ".cs", ".py", ".js", ".ts", ".jsx", ".tsx", ".java", ".c", ".cpp", ".h", ".hpp",
        ".rs", ".go", ".rb", ".php", ".sql", ".ps1", ".bat", ".cmd", ".sh", ".tex", ".rtf"
    };

    private static readonly HashSet<string> ZipDocExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".hwpx", ".odt"
    };

    private readonly string _dbPath;
    private readonly object _writeLock = new();
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly ConcurrentDictionary<string, byte> _queuedSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private Thread? _workerThread;
    private int _indexedFileCount;
    private bool _disposed;

    public int IndexedFileCount => Volatile.Read(ref _indexedFileCount);

    public ContentIndex(string dbPath)
    {
        _dbPath = dbPath;
        InitSchema();
        StartWorker();
    }

    public static bool IsSupportedExtension(string ext)
        => PlainTextExts.Contains(ext) || ZipDocExts.Contains(ext);

    private SqliteConnection OpenConnection()
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA cache_size=-4096; PRAGMA mmap_size=0; PRAGMA temp_store=MEMORY;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitSchema()
    {
        lock (_writeLock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS files (
                    id INTEGER PRIMARY KEY,
                    path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    mtime INTEGER NOT NULL,
                    size INTEGER NOT NULL
                );
                CREATE VIRTUAL TABLE IF NOT EXISTS fts USING fts5(
                    body,
                    content='',
                    contentless_delete=1,
                    tokenize='unicode61'
                );
                CREATE TABLE IF NOT EXISTS snippets (
                    file_id INTEGER PRIMARY KEY,
                    body TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();

            using var cntCmd = conn.CreateCommand();
            cntCmd.CommandText = "SELECT COUNT(*) FROM files;";
            _indexedFileCount = Convert.ToInt32(cntCmd.ExecuteScalar());
        }
    }

    public void EnqueueFile(string fullPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(fullPath)) return;
        var ext = Path.GetExtension(fullPath);
        if (!IsSupportedExtension(ext)) return;
        if (_queuedSet.TryAdd(fullPath, 0))
        {
            _queue.Enqueue(fullPath);
            _signal.Release();
        }
    }

    public void EnqueueRoots(IEnumerable<string> roots)
    {
        var rootList = roots.ToList();
        Task.Run(async () =>
        {
            // 초기 UI/탐색기 응답성을 최우선으로 보장하기 위해 8초 지연 후 증분 비교
            try { await Task.Delay(8000, _cts.Token); }
            catch (OperationCanceledException) { return; }

            // 기존 DB에 저장된 (path -> (mtime, size)) 스냅샷을 1회만 조회하여 변경 없는 파일은 큐잉 자체를 건너뜀
            var existing = new Dictionary<string, (long MTime, long Size)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                lock (_writeLock)
                {
                    using var conn = OpenConnection();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT path, mtime, size FROM files;";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        existing[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
                    }
                }
            }
            catch { }

            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Offline
            };

            foreach (var root in rootList)
            {
                if (_cts.IsCancellationRequested) break;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    var enumerable = new System.IO.Enumeration.FileSystemEnumerable<(string Path, long Size, long MTime)?>(
                        root,
                        (ref System.IO.Enumeration.FileSystemEntry entry) =>
                        {
                            if (entry.IsDirectory) return null;
                            var ext = Path.GetExtension(entry.FileName).ToString();
                            if (!IsSupportedExtension(ext)) return null;
                            long len = entry.Length;
                            if (len <= 0 || len > MaxFileBytes) return null;
                            return (entry.ToFullPath(), len, entry.LastWriteTimeUtc.Ticks);
                        },
                        opts);

                    foreach (var item in enumerable)
                    {
                        if (_cts.IsCancellationRequested) break;
                        if (item is null) continue;
                        var (file, len, mtime) = item.Value;
                        if (existing.TryGetValue(file, out var prev) && prev.MTime == mtime && prev.Size == len)
                            continue; // 변경 없음 -> 큐잉 생략
                        EnqueueFile(file);
                    }
                }
                catch { }
            }
            existing.Clear();
        });
    }

    public void RemovePath(string fullPath)
    {
        if (_disposed) return;
        Task.Run(() =>
        {
            lock (_writeLock)
            {
                try
                {
                    using var conn = OpenConnection();
                    using var tx = conn.BeginTransaction();
                    using var find = conn.CreateCommand();
                    find.Transaction = tx;
                    find.CommandText = "SELECT id FROM files WHERE path=$p;";
                    find.Parameters.AddWithValue("$p", fullPath);
                    var obj = find.ExecuteScalar();
                    if (obj is long fid)
                    {
                        using var delFts = conn.CreateCommand();
                        delFts.Transaction = tx;
                        delFts.CommandText = "DELETE FROM fts WHERE rowid=$id; DELETE FROM snippets WHERE file_id=$id; DELETE FROM files WHERE id=$id;";
                        delFts.Parameters.AddWithValue("$id", fid);
                        delFts.ExecuteNonQuery();
                        Interlocked.Decrement(ref _indexedFileCount);
                    }
                    tx.Commit();
                }
                catch { }
            }
        });
    }

    private void StartWorker()
    {
        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "Oexplorer.ContentIndexer",
            Priority = ThreadPriority.Lowest
        };
        _workerThread.Start();
    }

    private void WorkerLoop()
    {
        var hThread = GetCurrentThread();
        SetThreadPriority(hThread, THREAD_MODE_BACKGROUND_BEGIN);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    if (!_signal.Wait(15_000, _cts.Token))
                    {
                        // 15초 유휴 시 SQLite 커넥션 풀 캐시 메모리 환원
                        try { SqliteConnection.ClearAllPools(); } catch { }
                        continue;
                    }
                }
                catch (OperationCanceledException) { break; }

                if (!_queue.TryDequeue(out var path))
                    continue;

                _queuedSet.TryRemove(path, out _);
                IndexSingleFile(path);
            }
        }
        finally
        {
            SetThreadPriority(hThread, THREAD_MODE_BACKGROUND_END);
        }
    }

    private void IndexSingleFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var fi = new FileInfo(path);
            if (fi.Length <= 0 || fi.Length > MaxFileBytes) return;

            long mtime = fi.LastWriteTimeUtc.Ticks;
            long size = fi.Length;

            lock (_writeLock)
            {
                using var conn = OpenConnection();
                using var check = conn.CreateCommand();
                check.CommandText = "SELECT id, mtime, size FROM files WHERE path=$p;";
                check.Parameters.AddWithValue("$p", path);
                using var reader = check.ExecuteReader();
                if (reader.Read())
                {
                    if (reader.GetInt64(1) == mtime && reader.GetInt64(2) == size)
                        return; // 변경 없음
                }
            }

            string? text = ExtractText(path);
            if (string.IsNullOrWhiteSpace(text)) return;

            lock (_writeLock)
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                long existingId = -1;
                using (var find = conn.CreateCommand())
                {
                    find.Transaction = tx;
                    find.CommandText = "SELECT id FROM files WHERE path=$p;";
                    find.Parameters.AddWithValue("$p", path);
                    var obj = find.ExecuteScalar();
                    if (obj is long lid) existingId = lid;
                }

                if (existingId >= 0)
                {
                    using var del = conn.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM fts WHERE rowid=$id; DELETE FROM snippets WHERE file_id=$id; UPDATE files SET mtime=$m, size=$s WHERE id=$id;";
                    del.Parameters.AddWithValue("$id", existingId);
                    del.Parameters.AddWithValue("$m", mtime);
                    del.Parameters.AddWithValue("$s", size);
                    del.ExecuteNonQuery();
                }
                else
                {
                    using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT INTO files(path, mtime, size) VALUES($p, $m, $s) RETURNING id;";
                    ins.Parameters.AddWithValue("$p", path);
                    ins.Parameters.AddWithValue("$m", mtime);
                    ins.Parameters.AddWithValue("$s", size);
                    existingId = Convert.ToInt64(ins.ExecuteScalar());
                    Interlocked.Increment(ref _indexedFileCount);
                }

                using (var insFts = conn.CreateCommand())
                {
                    insFts.Transaction = tx;
                    insFts.CommandText = "INSERT INTO fts(rowid, body) VALUES($id, $b); INSERT INTO snippets(file_id, body) VALUES($id, $sn);";
                    insFts.Parameters.AddWithValue("$id", existingId);
                    insFts.Parameters.AddWithValue("$b", text);
                    insFts.Parameters.AddWithValue("$sn", text.Length > 4000 ? text[..4000] : text);
                    insFts.ExecuteNonQuery();
                }

                tx.Commit();
            }
        }
        catch { }
    }

    public SearchResultBatch SearchContent(string rawQuery, string? scopeDir = null, int maxResults = 500)
    {
        var sw = Stopwatch.StartNew();
        var results = new List<FileEntryRecord>();
        if (string.IsNullOrWhiteSpace(rawQuery))
            return new SearchResultBatch(results, 0, 0, true, rawQuery);

        // FTS5 안전 쿼리 포맷팅
        var tokens = rawQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ftsExpr = string.Join(" AND ", tokens.Select(t => "\"" + t.Replace("\"", "") + "\"*"));
        if (string.IsNullOrWhiteSpace(ftsExpr))
            return new SearchResultBatch(results, 0, 0, true, rawQuery);

        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT f.path, f.size, f.mtime, s.body, bm25(fts) AS rank
                FROM fts
                JOIN files f ON f.id = fts.rowid
                LEFT JOIN snippets s ON s.file_id = f.id
                WHERE fts MATCH $q
                ORDER BY rank
                LIMIT $lim;
                """;
            cmd.Parameters.AddWithValue("$q", ftsExpr);
            cmd.Parameters.AddWithValue("$lim", maxResults);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string path = reader.GetString(0);
                if (!string.IsNullOrEmpty(scopeDir) && !path.StartsWith(scopeDir, StringComparison.OrdinalIgnoreCase))
                    continue;

                long size = reader.GetInt64(1);
                long mtime = reader.GetInt64(2);
                string body = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                double rank = reader.IsDBNull(4) ? 0 : -reader.GetDouble(4);

                string snippet = BuildSnippet(body, tokens[0]);
                string name = Path.GetFileName(path);
                string dir = Path.GetDirectoryName(path) ?? string.Empty;
                string ext = Path.GetExtension(name);

                results.Add(new FileEntryRecord(
                    -1, name, path, dir, ext, false, size, mtime, false, snippet, rank
                ));
            }
        }
        catch { }

        sw.Stop();
        return new SearchResultBatch(results, results.Count, sw.Elapsed.TotalMilliseconds, true, rawQuery);
    }

    private static string BuildSnippet(string body, string keyword)
    {
        if (string.IsNullOrEmpty(body)) return string.Empty;
        int idx = body.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        int start = idx >= 0 ? Math.Max(0, idx - 50) : 0;
        int len = Math.Min(160, body.Length - start);
        var slice = body.Substring(start, len).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return (start > 0 ? "..." : "") + slice + (start + len < body.Length ? "..." : "");
    }

    public static string? ExtractText(string path)
    {
        var ext = Path.GetExtension(path);
        if (PlainTextExts.Contains(ext))
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buf = new char[Math.Min(MaxCharsPerFile, (int)Math.Min(fs.Length + 16, MaxCharsPerFile))];
            int read = sr.ReadBlock(buf, 0, buf.Length);
            return read > 0 ? new string(buf, 0, read) : null;
        }

        if (ZipDocExts.Contains(ext))
        {
            return ExtractZipXmlText(path);
        }

        return null;
    }

    private static string? ExtractZipXmlText(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var sb = new StringBuilder(4096);

            foreach (var entry in zip.Entries)
            {
                if (sb.Length >= MaxCharsPerFile) break;
                var n = entry.FullName.ToLowerInvariant();
                bool relevant =
                    n.EndsWith(".xml") &&
                    (n.StartsWith("word/document") ||
                     n.StartsWith("xl/sharedstrings") ||
                     n.StartsWith("ppt/slides/slide") ||
                     n.StartsWith("contents/section") ||
                     n == "content.xml");
                if (!relevant) continue;

                using var stream = entry.Open();
                using var xr = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, CheckCharacters = false });
                while (xr.Read() && sb.Length < MaxCharsPerFile)
                {
                    if (xr.NodeType == XmlNodeType.Text && !string.IsNullOrWhiteSpace(xr.Value))
                    {
                        sb.Append(xr.Value).Append(' ');
                    }
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _cts.Cancel();
        try { _signal.Release(); } catch { }
        _signal.Dispose();
        _cts.Dispose();
    }
}
