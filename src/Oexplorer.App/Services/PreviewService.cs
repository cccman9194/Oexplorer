using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Oexplorer.App.Interop;
using Oexplorer.Core.Indexing;

namespace Oexplorer.App.Services;

public sealed record PreviewResult(
    string Title,
    string Subtitle,
    string MetadataText,
    ImageSource? Image,
    string? TextBody
);

/// <summary>
/// 비동기 고속 파일 미리보기 서비스 (이미지, 텍스트/소스코드, DOCX/XLSX/PPTX/HWPX 문서 텍스트, 폴더 요약).
/// </summary>
public static class PreviewService
{
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".webp"
    };

    public static Task<PreviewResult?> LoadAsync(string fullPath, bool isDir, CancellationToken ct)
    {
        return Task.Run(() => LoadCore(fullPath, isDir, ct), ct);
    }

    private static PreviewResult? LoadCore(string fullPath, bool isDir, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(fullPath)) return null;

        try
        {
            if (isDir)
            {
                if (!Directory.Exists(fullPath)) return null;
                var di = new DirectoryInfo(fullPath);
                int files = 0, dirs = 0;
                long totalSize = 0;
                try
                {
                    foreach (var f in di.EnumerateFiles()) { files++; totalSize += f.Length; if (files > 2000) break; }
                    foreach (var _ in di.EnumerateDirectories()) { dirs++; if (dirs > 2000) break; }
                }
                catch { }

                var meta = $"종류: 파일 폴더\n위치: {di.Parent?.FullName ?? di.FullName}\n수정일: {di.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n직계 항목: 폴더 {dirs:N0}개, 파일 {files:N0}개 ({FormatSize(totalSize)})";
                var icon = ShellNative.GetShellIconAndType(fullPath, true, true, false).Icon;
                return new PreviewResult(di.Name, "파일 폴더", meta, icon, null);
            }

            if (!File.Exists(fullPath)) return null;
            var fi = new FileInfo(fullPath);
            var ext = fi.Extension.ToLowerInvariant();
            var typeName = ShellNative.GetShellIconAndType(fullPath, false, false, false).TypeName;
            var metaText = $"종류: {(string.IsNullOrEmpty(typeName) ? ext : typeName)}\n크기: {FormatSize(fi.Length)} ({fi.Length:N0} 바이트)\n수정일: {fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n경로: {fi.DirectoryName}";

            if (ImageExts.Contains(ext))
            {
                ImageSource? img = LoadImageFast(fullPath);
                if (img is null) img = ShellNative.GetShellThumbnail(fullPath, 384);
                return new PreviewResult(fi.Name, typeName, metaText, img, null);
            }

            if (ContentIndex.IsSupportedExtension(ext))
            {
                var extracted = ContentIndex.ExtractText(fullPath);
                if (extracted is not null && extracted.Length > 12000)
                    extracted = extracted[..12000] + "\n\n... (미리보기 생략)";
                return new PreviewResult(fi.Name, typeName, metaText, null, extracted ?? "(내용 없음)");
            }

            // 기타 파일 (PDF, 동영상, 실행파일 등): Windows Shell 고해상도 썸네일 시도
            var thumb = ShellNative.GetShellThumbnail(fullPath, 320);
            return new PreviewResult(fi.Name, typeName, metaText, thumb, null);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage? LoadImageFast(string fullPath)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 512;
            bi.StreamSource = fs;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch
        {
            return null;
        }
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{bytes:N0} B" : $"{val:0.##} {units[idx]}";
    }
}
