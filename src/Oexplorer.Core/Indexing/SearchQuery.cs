using System.Globalization;

namespace Oexplorer.Core.Indexing;

/// <summary>
/// TechnoteFastSearch 스타일 고급 검색 쿼리 파서.
/// 지원 문법:
///   - 공백 구분 다중 AND 키워드, "큰따옴표 구문"
///   - -제외어 (예: -temp -.tmp)
///   - ext:pdf;docx;xlsx (확장자 필터)
///   - size:>10mb, size:<500kb, size:>=1gb
///   - dm:today, dm:yesterday, dm:7d, dm:30d, dm:2026 (수정 날짜 필터)
///   - file: / dir: (파일만 / 폴더만)
///   - path:키워드 (전체 경로 매칭)
///   - 한글 초성 자동 감지 (예: ㅂㄱㅅ -> 보고서)
/// </summary>
public sealed class SearchQuery
{
    public List<string> Terms { get; } = new();
    public List<bool> TermIsCho { get; } = new();
    public List<string> Excludes { get; } = new();
    public List<string> PathTerms { get; } = new();
    public HashSet<string> Extensions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? ScopeDir { get; set; }
    public bool FilesOnly { get; set; }
    public bool DirsOnly { get; set; }
    public bool MatchCase { get; set; }
    public long? MinSize { get; set; }
    public long? MaxSize { get; set; }
    public long? MinTimeTicks { get; set; }
    public long? MaxTimeTicks { get; set; }
    public string RawQuery { get; private set; } = string.Empty;

    public bool IsEmpty =>
        Terms.Count == 0 &&
        Excludes.Count == 0 &&
        PathTerms.Count == 0 &&
        Extensions.Count == 0 &&
        !FilesOnly &&
        !DirsOnly &&
        MinSize is null &&
        MaxSize is null &&
        MinTimeTicks is null &&
        MaxTimeTicks is null;

    public bool HasAnyChosung => TermIsCho.Contains(true);

    public static SearchQuery Parse(string? raw, string? scopeDir = null)
    {
        var q = new SearchQuery
        {
            RawQuery = raw?.Trim() ?? string.Empty,
            ScopeDir = string.IsNullOrWhiteSpace(scopeDir) ? null : NormalizeScope(scopeDir)
        };

        if (string.IsNullOrWhiteSpace(raw))
            return q;

        foreach (var token in SplitTokens(raw))
        {
            if (string.IsNullOrWhiteSpace(token))
                continue;

            if (token.StartsWith('-') && token.Length > 1)
            {
                q.Excludes.Add(token[1..].ToLowerInvariant());
                continue;
            }

            if (TryParseFilter(q, token))
                continue;

            var lower = token.ToLowerInvariant();
            q.Terms.Add(lower);
            q.TermIsCho.Add(HangulHelper.HasChosungQuery(lower.AsSpan()));
        }

        return q;
    }

    private static string NormalizeScope(string dir)
    {
        var d = dir.Trim().Replace('/', '\\');
        if (d.Length > 3 && d.EndsWith('\\'))
            d = d.TrimEnd('\\');
        return d;
    }

    private static IEnumerable<string> SplitTokens(string raw)
    {
        var i = 0;
        var n = raw.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(raw[i])) i++;
            if (i >= n) break;

            if (raw[i] == '"')
            {
                i++;
                int start = i;
                while (i < n && raw[i] != '"') i++;
                yield return raw[start..i];
                if (i < n && raw[i] == '"') i++;
            }
            else
            {
                int start = i;
                while (i < n && !char.IsWhiteSpace(raw[i])) i++;
                yield return raw[start..i];
            }
        }
    }

    private static bool TryParseFilter(SearchQuery q, string token)
    {
        if (token.Equals("file:", StringComparison.OrdinalIgnoreCase) || token.Equals("is:file", StringComparison.OrdinalIgnoreCase))
        {
            q.FilesOnly = true;
            return true;
        }
        if (token.Equals("dir:", StringComparison.OrdinalIgnoreCase) || token.Equals("folder:", StringComparison.OrdinalIgnoreCase) || token.Equals("is:folder", StringComparison.OrdinalIgnoreCase))
        {
            q.DirsOnly = true;
            return true;
        }

        int colon = token.IndexOf(':');
        if (colon <= 0 || colon == token.Length - 1)
            return false;

        var key = token[..colon].ToLowerInvariant();
        var val = token[(colon + 1)..].Trim('"');
        if (string.IsNullOrEmpty(val))
            return false;

        switch (key)
        {
            case "ext":
            case "type":
                foreach (var part in val.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var ext = part.StartsWith('.') ? part.ToLowerInvariant() : "." + part.ToLowerInvariant();
                    q.Extensions.Add(ext);
                }
                return true;

            case "path":
            case "in":
                q.PathTerms.Add(val.ToLowerInvariant().Replace('/', '\\'));
                return true;

            case "size":
                return TryParseSizeFilter(q, val);

            case "dm":
            case "date":
            case "modified":
                return TryParseDateFilter(q, val);

            default:
                return false;
        }
    }

    private static bool TryParseSizeFilter(SearchQuery q, string val)
    {
        var s = val.Trim().ToLowerInvariant();
        bool gt = false, lt = false, ge = false, le = false;

        if (s.StartsWith(">=")) { ge = true; s = s[2..]; }
        else if (s.StartsWith("<=")) { le = true; s = s[2..]; }
        else if (s.StartsWith('>')) { gt = true; s = s[1..]; }
        else if (s.StartsWith('<')) { lt = true; s = s[1..]; }

        if (!TryParseBytes(s, out long bytes))
            return false;

        if (gt) q.MinSize = bytes + 1;
        else if (ge) q.MinSize = bytes;
        else if (lt) q.MaxSize = Math.Max(0, bytes - 1);
        else if (le) q.MaxSize = bytes;
        else
        {
            q.MinSize = bytes;
            q.MaxSize = bytes;
        }
        return true;
    }

    private static bool TryParseBytes(string s, out long bytes)
    {
        bytes = 0;
        s = s.Trim();
        long mul = 1;
        if (s.EndsWith("gb")) { mul = 1024L * 1024 * 1024; s = s[..^2]; }
        else if (s.EndsWith("mb")) { mul = 1024L * 1024; s = s[..^2]; }
        else if (s.EndsWith("kb")) { mul = 1024L; s = s[..^2]; }
        else if (s.EndsWith('g')) { mul = 1024L * 1024 * 1024; s = s[..^1]; }
        else if (s.EndsWith('m')) { mul = 1024L * 1024; s = s[..^1]; }
        else if (s.EndsWith('k')) { mul = 1024L; s = s[..^1]; }
        else if (s.EndsWith('b')) { s = s[..^1]; }

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) && num >= 0)
        {
            bytes = (long)(num * mul);
            return true;
        }
        return false;
    }

    private static bool TryParseDateFilter(SearchQuery q, string val)
    {
        var s = val.Trim().ToLowerInvariant();
        var nowLocal = DateTime.Now;
        var todayUtc = DateTime.Today.ToUniversalTime();

        if (s is "today" or "오늘")
        {
            q.MinTimeTicks = todayUtc.Ticks;
            return true;
        }
        if (s is "yesterday" or "어제")
        {
            q.MinTimeTicks = todayUtc.AddDays(-1).Ticks;
            q.MaxTimeTicks = todayUtc.Ticks;
            return true;
        }
        if (s.EndsWith('d') && int.TryParse(s[..^1], out int days) && days > 0)
        {
            q.MinTimeTicks = DateTime.UtcNow.AddDays(-days).Ticks;
            return true;
        }
        if (s.EndsWith('w') && int.TryParse(s[..^1], out int weeks) && weeks > 0)
        {
            q.MinTimeTicks = DateTime.UtcNow.AddDays(-weeks * 7).Ticks;
            return true;
        }
        if (s.Length == 4 && int.TryParse(s, out int year) && year is >= 1980 and <= 2100)
        {
            q.MinTimeTicks = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Local).ToUniversalTime().Ticks;
            q.MaxTimeTicks = new DateTime(year + 1, 1, 1, 0, 0, 0, DateTimeKind.Local).ToUniversalTime().Ticks;
            return true;
        }
        if (DateTime.TryParse(s, out var parsed))
        {
            q.MinTimeTicks = parsed.Date.ToUniversalTime().Ticks;
            q.MaxTimeTicks = parsed.Date.AddDays(1).ToUniversalTime().Ticks;
            return true;
        }
        _ = nowLocal;
        return false;
    }

    public bool PassesSize(long size)
    {
        if (MinSize.HasValue && size < MinSize.Value) return false;
        if (MaxSize.HasValue && size > MaxSize.Value) return false;
        return true;
    }

    public bool PassesTime(long mtimeTicks)
    {
        if (MinTimeTicks.HasValue && mtimeTicks < MinTimeTicks.Value) return false;
        if (MaxTimeTicks.HasValue && mtimeTicks > MaxTimeTicks.Value) return false;
        return true;
    }
}
