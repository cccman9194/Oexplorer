using Microsoft.Win32;

namespace Oexplorer.App.Services;

/// <summary>
/// 사용자 단위(HKCU)로 Windows 폴더 우클릭 "Oexplorer로 열기" 및 기본 폴더 핸들러 등록/해제를 안전하게 관리합니다.
/// 관리자 권한이나 시스템 파일 변조 없이 언제든 원클릭으로 원복 가능합니다.
/// </summary>
public static class DefaultExplorerManager
{
    private const string DirShellKey = @"Software\Classes\Directory\shell\Oexplorer";
    private const string DirBgShellKey = @"Software\Classes\Directory\Background\shell\Oexplorer";
    private const string DriveShellKey = @"Software\Classes\Drive\shell\Oexplorer";
    private const string DirDefaultShellKey = @"Software\Classes\Directory\shell";

    public static bool IsContextMenuRegistered()
    {
        using var k = Registry.CurrentUser.OpenSubKey(DirShellKey);
        return k is not null;
    }

    public static bool IsDefaultFolderHandler()
    {
        using var k = Registry.CurrentUser.OpenSubKey(DirDefaultShellKey);
        var val = k?.GetValue(null) as string;
        return string.Equals(val, "Oexplorer", StringComparison.OrdinalIgnoreCase);
    }

    public static void SetContextMenuRegistered(bool enable)
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        if (enable && !string.IsNullOrWhiteSpace(exe))
        {
            RegisterKey(DirShellKey, "Oexplorer로 열기", $"\"{exe}\" \"%1\"", exe);
            RegisterKey(DirBgShellKey, "여기서 Oexplorer 열기", $"\"{exe}\" \"%V\"", exe);
            RegisterKey(DriveShellKey, "Oexplorer로 열기", $"\"{exe}\" \"%1\"", exe);
        }
        else
        {
            SetDefaultFolderHandler(false);
            DeleteSubKeySafe(DirShellKey);
            DeleteSubKeySafe(DirBgShellKey);
            DeleteSubKeySafe(DriveShellKey);
        }
    }

    public static void SetDefaultFolderHandler(bool enable)
    {
        if (enable)
        {
            if (!IsContextMenuRegistered()) SetContextMenuRegistered(true);
            using var k = Registry.CurrentUser.CreateSubKey(DirDefaultShellKey);
            k?.SetValue(null, "Oexplorer");
        }
        else
        {
            using var k = Registry.CurrentUser.OpenSubKey(DirDefaultShellKey, writable: true);
            if (k is not null && string.Equals(k.GetValue(null) as string, "Oexplorer", StringComparison.OrdinalIgnoreCase))
            {
                k.DeleteValue(string.Empty, throwOnMissingValue: false);
            }
        }
    }

    private static void RegisterKey(string keyPath, string label, string command, string iconPath)
    {
        using var k = Registry.CurrentUser.CreateSubKey(keyPath);
        if (k is null) return;
        k.SetValue(null, label);
        k.SetValue("Icon", iconPath);
        using var cmd = k.CreateSubKey("command");
        cmd?.SetValue(null, command);
    }

    private static void DeleteSubKeySafe(string keyPath)
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false); }
        catch { }
    }
}
