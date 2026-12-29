using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Oexplorer.App.Interop;

/// <summary>
/// Windows Vista/10/11 공식 COM IFileOperation 래퍼.
/// Windows 탐색기와 100% 동일한 네이티브 파일 진행 대화상자, 충돌 해결(덮어쓰기/건너뛰기/이름 유지),
/// 휴지통 이동, 그리고 실행 취소(Undo) 기록을 제공합니다.
/// </summary>
public static class ShellFileOps
{
    private static readonly Guid CLSID_FileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOCONFIRMMKDIR = 0x0200;
    private const uint FOFX_ADDUNDORECORD = 0x20000000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOF_WANTNUKEWARNING = 0x4000;

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise(IntPtr pfops);
        void Unadvise(uint dwCookie);
        void SetOperationFlags(uint dwOperationFlags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        void SetProgressDialog(IntPtr popd);
        void SetProperties(IntPtr pproparray);
        void SetOwnerWindow(IntPtr hwndOwner);
        void ApplyPropertiesToItem(IShellItem psiItem);
        void ApplyPropertiesToItems(IntPtr punkItems);
        void RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        void RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        void MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        void CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IntPtr pfopsItem);
        void CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        void DeleteItem(IShellItem psiItem, IntPtr pfopsItem);
        void DeleteItems(IntPtr punkItems);
        void NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IntPtr pfopsItem);
        void PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)]
        bool GetAnyOperationsAborted();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

    private static IFileOperation CreateFileOp(IntPtr ownerHwnd, uint flags)
    {
        var type = Type.GetTypeFromCLSID(CLSID_FileOperation)!;
        var op = (IFileOperation)Activator.CreateInstance(type)!;
        if (ownerHwnd != IntPtr.Zero) op.SetOwnerWindow(ownerHwnd);
        op.SetOperationFlags(flags);
        return op;
    }

    public static bool CopyItems(IReadOnlyList<string> sourcePaths, string destFolder, IntPtr ownerHwnd)
    {
        if (sourcePaths.Count == 0 || !Directory.Exists(destFolder)) return false;
        IFileOperation? op = null;
        IShellItem? destItem = null;
        var srcItems = new List<IShellItem>();
        try
        {
            op = CreateFileOp(ownerHwnd, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | FOFX_ADDUNDORECORD);
            if (SHCreateItemFromParsingName(destFolder, IntPtr.Zero, IID_IShellItem, out destItem) != 0)
                return false;

            foreach (var p in sourcePaths)
            {
                if (SHCreateItemFromParsingName(p, IntPtr.Zero, IID_IShellItem, out var src) == 0 && src is not null)
                {
                    srcItems.Add(src);
                    // 같은 폴더에 복사 시 Windows 탐색기처럼 "이름 - 복사본" 자동 생성
                    string? newName = null;
                    if (string.Equals(Path.GetDirectoryName(p), destFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        newName = MakeUniqueCopyName(destFolder, Path.GetFileName(p), Directory.Exists(p));
                    }
                    op.CopyItem(src, destItem, newName, IntPtr.Zero);
                }
            }
            if (srcItems.Count == 0) return false;
            op.PerformOperations();
            return !op.GetAnyOperationsAborted();
        }
        catch { return false; }
        finally
        {
            foreach (var s in srcItems) Marshal.ReleaseComObject(s);
            if (destItem is not null) Marshal.ReleaseComObject(destItem);
            if (op is not null) Marshal.ReleaseComObject(op);
        }
    }

    public static bool MoveItems(IReadOnlyList<string> sourcePaths, string destFolder, IntPtr ownerHwnd)
    {
        if (sourcePaths.Count == 0 || !Directory.Exists(destFolder)) return false;
        IFileOperation? op = null;
        IShellItem? destItem = null;
        var srcItems = new List<IShellItem>();
        try
        {
            op = CreateFileOp(ownerHwnd, FOF_ALLOWUNDO | FOF_NOCONFIRMMKDIR | FOFX_ADDUNDORECORD);
            if (SHCreateItemFromParsingName(destFolder, IntPtr.Zero, IID_IShellItem, out destItem) != 0)
                return false;

            foreach (var p in sourcePaths)
            {
                if (string.Equals(Path.GetDirectoryName(p), destFolder, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (SHCreateItemFromParsingName(p, IntPtr.Zero, IID_IShellItem, out var src) == 0 && src is not null)
                {
                    srcItems.Add(src);
                    op.MoveItem(src, destItem, null, IntPtr.Zero);
                }
            }
            if (srcItems.Count == 0) return false;
            op.PerformOperations();
            return !op.GetAnyOperationsAborted();
        }
        catch { return false; }
        finally
        {
            foreach (var s in srcItems) Marshal.ReleaseComObject(s);
            if (destItem is not null) Marshal.ReleaseComObject(destItem);
            if (op is not null) Marshal.ReleaseComObject(op);
        }
    }

    public static bool DeleteItems(IReadOnlyList<string> paths, bool permanent, IntPtr ownerHwnd)
    {
        if (paths.Count == 0) return false;
        IFileOperation? op = null;
        var items = new List<IShellItem>();
        try
        {
            uint flags = permanent
                ? FOF_WANTNUKEWARNING
                : (FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD);

            op = CreateFileOp(ownerHwnd, flags);
            foreach (var p in paths)
            {
                if (SHCreateItemFromParsingName(p, IntPtr.Zero, IID_IShellItem, out var it) == 0 && it is not null)
                {
                    items.Add(it);
                    op.DeleteItem(it, IntPtr.Zero);
                }
            }
            if (items.Count == 0) return false;
            op.PerformOperations();
            return !op.GetAnyOperationsAborted();
        }
        catch { return false; }
        finally
        {
            foreach (var it in items) Marshal.ReleaseComObject(it);
            if (op is not null) Marshal.ReleaseComObject(op);
        }
    }

    public static bool RenameItem(string fullPath, string newName, IntPtr ownerHwnd)
    {
        if (string.IsNullOrWhiteSpace(newName)) return false;
        IFileOperation? op = null;
        IShellItem? item = null;
        try
        {
            op = CreateFileOp(ownerHwnd, FOF_ALLOWUNDO | FOFX_ADDUNDORECORD);
            if (SHCreateItemFromParsingName(fullPath, IntPtr.Zero, IID_IShellItem, out item) != 0 || item is null)
                return false;
            op.RenameItem(item, newName, IntPtr.Zero);
            op.PerformOperations();
            return !op.GetAnyOperationsAborted();
        }
        catch { return false; }
        finally
        {
            if (item is not null) Marshal.ReleaseComObject(item);
            if (op is not null) Marshal.ReleaseComObject(op);
        }
    }

    public static string? CreateNewFolder(string parentDir, string baseName = "새 폴더")
    {
        if (!Directory.Exists(parentDir)) return null;
        string name = baseName;
        int n = 2;
        while (Directory.Exists(Path.Combine(parentDir, name)) || File.Exists(Path.Combine(parentDir, name)))
        {
            name = $"{baseName} ({n++})";
        }
        var target = Path.Combine(parentDir, name);
        Directory.CreateDirectory(target);
        return target;
    }

    public static string? CreateNewTextFile(string parentDir, string baseName = "새 텍스트 문서", string ext = ".txt")
    {
        if (!Directory.Exists(parentDir)) return null;
        string name = baseName + ext;
        int n = 2;
        while (File.Exists(Path.Combine(parentDir, name)) || Directory.Exists(Path.Combine(parentDir, name)))
        {
            name = $"{baseName} ({n++}){ext}";
        }
        var target = Path.Combine(parentDir, name);
        File.WriteAllText(target, string.Empty);
        return target;
    }

    public static string? CompressToZip(IReadOnlyList<string> paths, string destDir)
    {
        if (paths.Count == 0 || !Directory.Exists(destDir)) return null;
        string baseStem = paths.Count == 1
            ? Path.GetFileNameWithoutExtension(paths[0])
            : Path.GetFileName(destDir.TrimEnd('\\'));
        if (string.IsNullOrWhiteSpace(baseStem)) baseStem = "Archive";

        string zipPath = Path.Combine(destDir, baseStem + ".zip");
        int n = 2;
        while (File.Exists(zipPath)) zipPath = Path.Combine(destDir, $"{baseStem} ({n++}).zip");

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var p in paths)
        {
            if (File.Exists(p))
            {
                archive.CreateEntryFromFile(p, Path.GetFileName(p), CompressionLevel.Optimal);
            }
            else if (Directory.Exists(p))
            {
                var rootName = Path.GetFileName(p.TrimEnd('\\'));
                foreach (var file in Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(p, file);
                    archive.CreateEntryFromFile(file, Path.Combine(rootName, rel), CompressionLevel.Optimal);
                }
            }
        }
        return zipPath;
    }

    public static string? ExtractZip(string zipPath)
    {
        if (!File.Exists(zipPath)) return null;
        var parent = Path.GetDirectoryName(zipPath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(zipPath);
        var outDir = Path.Combine(parent, stem);
        int n = 2;
        while (Directory.Exists(outDir)) outDir = Path.Combine(parent, $"{stem} ({n++})");
        Directory.CreateDirectory(outDir);
        ZipFile.ExtractToDirectory(zipPath, outDir, overwriteFiles: true);
        return outDir;
    }

    public static void OpenTerminalHere(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            // Windows Terminal 우선, 없으면 PowerShell
            Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{directory}\"") { UseShellExecute = true });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("powershell.exe", $"-NoExit -Command \"Set-Location -LiteralPath '{directory.Replace("'", "''")}'\"")
                {
                    UseShellExecute = true,
                    WorkingDirectory = directory
                });
            }
            catch { }
        }
    }

    private static string MakeUniqueCopyName(string dir, string name, bool isDir)
    {
        string stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        string ext = isDir ? string.Empty : Path.GetExtension(name);
        string cand = $"{stem} - 복사본{ext}";
        int n = 2;
        while (File.Exists(Path.Combine(dir, cand)) || Directory.Exists(Path.Combine(dir, cand)))
        {
            cand = $"{stem} - 복사본 ({n++}){ext}";
        }
        return cand;
    }
}
