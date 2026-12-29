namespace Oexplorer.Core.Models;

public enum SortColumn
{
    Name,
    DateModified,
    Type,
    Size,
    Path,
    Relevance
}

public enum ViewModeKind
{
    Details,
    LargeIcons,
    MediumIcons,
    List
}

public readonly record struct FileEntryRecord(
    int IndexId,
    string Name,
    string FullPath,
    string DirectoryPath,
    string Extension,
    bool IsDirectory,
    long Size,
    long MTimeTicks,
    bool IsHidden,
    string? ContentSnippet = null,
    double Score = 0.0
);

public sealed record SearchResultBatch(
    IReadOnlyList<FileEntryRecord> Items,
    int TotalMatches,
    double ElapsedMs,
    bool IsContentSearch,
    string QueryText
);

public sealed record ContentHit(
    string Path,
    string Snippet,
    double Score
);

public sealed record DriveSummary(
    string RootPath,
    string Label,
    string DisplayName,
    string DriveFormat,
    long TotalBytes,
    long FreeBytes,
    bool IsReady
)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedFraction => TotalBytes > 0 ? (double)UsedBytes / TotalBytes : 0.0;
    public string CapacityText => IsReady
        ? $"{FormatGb(FreeBytes)} 사용 가능 / 총 {FormatGb(TotalBytes)}"
        : "준비되지 않음";

    private static string FormatGb(long bytes)
    {
        double gb = bytes / (1024.0 * 1024 * 1024);
        return gb >= 1024 ? $"{gb / 1024.0:0.##} TB" : $"{gb:0.#} GB";
    }
}

public sealed record IndexStats(
    int LiveFileCount,
    int LiveDirCount,
    long IndexMemoryBytes,
    int ContentIndexedFiles,
    bool IsScanning,
    string StatusText
);
