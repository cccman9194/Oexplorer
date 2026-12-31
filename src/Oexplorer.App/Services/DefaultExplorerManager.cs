using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Oexplorer.App.Services;

/// <summary>
/// 사용자 단위(HKCU)로 Windows 기본 파일 탐색기 통합(Directory, Drive, Win+E CLSID) 및
/// 폴더 우클릭 "Oexplorer로 열기" 등록/해제를 안전하게 관리합니다.
/// 관리자 권한이나 시스템 파일 변조 없이 언제든 원클릭으로 원복 가능합니다.
/// </summary>
public static class DefaultExplorerManager
{
    private const string DirShellKey = @"Software\Classes\Directory\shell\Oexplorer";
    private const string DirBgShellKey = @"Software\Classes\Directory\Background\shell\Oexplorer";
    private const string DriveShellKey = @"Software\Classes\Drive\shell\Oexplorer";

    private const string DirDefaultShellKey = @"Software\Classes\Directory\shell";
    private const string DirOpenKey = @"Software\Classes\Directory\shell\open";
    private const string DirOpenCmdKey = @"Software\Classes\Directory\shell\open\command";

    private const string DriveDefaultShellKey = @"Software\Classes\Drive\shell";
    private const string DriveOpenKey = @"Software\Classes\Drive\shell\open";
    private const string DriveOpenCmdKey = @"Software\Classes\Drive\shell\open\command";

    private const string WinEClsidKey = @"Software\Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}";
    private const string WinEOpenCmdKey = @"Software\Classes\CLSID\{52205fd8-5dfb-447d-801a-d0b52f2e83e1}\shell\opennewwindow\command";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    private static void NotifyShellAssocChanged()
    {
        try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); }
        catch { }
    }

    public static bool IsContextMenuRegistered()
    {
        using var k = Registry.CurrentUser.OpenSubKey(DirShellKey);
        return k is not null;
    }

    public static bool IsDefaultFolderHandler()
    {
        using var dirOpen = Registry.CurrentUser.OpenSubKey(DirOpenCmdKey);
        var cmd = dirOpen?.GetValue(null) as string;
        if (!string.IsNullOrEmpty(cmd) && cmd.Contains("Oexplorer", StringComparison.OrdinalIgnoreCase))
            return true;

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
            RegisterKey(DriveShellKey, "Oexplorer로 열기", $"\"{exe}\" %1", exe);
        }
        else
        {
            DeleteSubKeySafe(DirShellKey);
            DeleteSubKeySafe(DirBgShellKey);
            DeleteSubKeySafe(DriveShellKey);
        }
        NotifyShellAssocChanged();
    }

    public static void SetDefaultFolderHandler(bool enable)
    {
        string exe = Environment.ProcessPath ?? string.Empty;
        if (enable && !string.IsNullOrWhiteSpace(exe))
        {
            using (var dirShell = Registry.CurrentUser.CreateSubKey(DirDefaultShellKey))
                dirShell?.SetValue(null, "open");
            using (var dirCmd = Registry.CurrentUser.CreateSubKey(DirOpenCmdKey))
            {
                dirCmd?.SetValue(null, $"\"{exe}\" \"%1\"");
                dirCmd?.SetValue("DelegateExecute", string.Empty, RegistryValueKind.String);
            }

            using (var drvShell = Registry.CurrentUser.CreateSubKey(DriveDefaultShellKey))
                drvShell?.SetValue(null, "open");
            using (var drvCmd = Registry.CurrentUser.CreateSubKey(DriveOpenCmdKey))
            {
                drvCmd?.SetValue(null, $"\"{exe}\" %1");
                drvCmd?.SetValue("DelegateExecute", string.Empty, RegistryValueKind.String);
            }

            using var winECmd = Registry.CurrentUser.CreateSubKey(WinEOpenCmdKey);
            winECmd?.SetValue(null, $"\"{exe}\"");
            winECmd?.SetValue("DelegateExecute", string.Empty, RegistryValueKind.String);
        }
        else
        {
            try
            {
                using var dirShell = Registry.CurrentUser.OpenSubKey(DirDefaultShellKey, writable: true);
                dirShell?.DeleteValue(string.Empty, throwOnMissingValue: false);
            }
            catch { }

            try
            {
                using var drvShell = Registry.CurrentUser.OpenSubKey(DriveDefaultShellKey, writable: true);
                drvShell?.DeleteValue(string.Empty, throwOnMissingValue: false);
            }
            catch { }

            DeleteSubKeySafe(DirOpenKey);
            DeleteSubKeySafe(DriveOpenKey);
            DeleteSubKeySafe(WinEClsidKey);
        }
        NotifyShellAssocChanged();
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
