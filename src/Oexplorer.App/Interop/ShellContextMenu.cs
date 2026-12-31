using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace Oexplorer.App.Interop;

/// <summary>
/// 진짜 Windows 파일 탐색기의 우클릭 셸 컨텍스트 메뉴(IContextMenu / IContextMenu2 / IContextMenu3).
/// 시스템에 설치된 모든 서드파티 셸 확장(7-Zip, 반디집, VS Code, Git, 연결 프로그램, 보내기, 속성 등)을
/// Windows 탐색기와 100% 동일하게 표시하고 실행합니다.
/// </summary>
public static class ShellContextMenu
{
    private const uint CMF_NORMAL = 0x00000000;
    private const uint CMF_EXPLORE = 0x00000004;
    private const uint CMF_CANRENAME = 0x00000010;
    private const uint CMF_EXTENDEDVERBS = 0x00000100;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint CMD_FIRST = 1;
    private const uint CMD_LAST = 29000;
    private const uint CMD_OEXP_PIN = 29501;
    private const uint CMD_OEXP_UNPIN = 29502;
    private const uint CMD_OEXP_NEWTAB = 29503;
    private const uint CMD_OEXP_RENAME = 29504;
    private const uint GCS_VERBA = 0x00000000;
    private const uint GCS_VERBW = 0x00000004;
    private const uint MF_BYPOSITION = 0x00000400;
    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const int SW_SHOWNORMAL = 1;

    private const int WM_INITMENUPOPUP = 0x0117;
    private const int WM_DRAWITEM = 0x002B;
    private const int WM_MEASUREITEM = 0x002C;
    private const int WM_MENUCHAR = 0x0120;

    private static readonly Guid IID_IShellFolder = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid IID_IContextMenu = new("000214e4-0000-0000-c000-000000000046");
    private static readonly Guid IID_IContextMenu2 = new("000214f4-0000-0000-c000-000000000046");
    private static readonly Guid IID_IContextMenu3 = new("bcfce0a0-ec17-11d0-8d10-00a0c90f2719");

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CMINVOKECOMMANDINFOEX
    {
        public int cbSize;
        public uint fMask;
        public IntPtr hwnd;
        public IntPtr lpVerb;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.LPStr)] public string? lpTitle;
        public IntPtr lpVerbW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParametersW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectoryW;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpTitleW;
        public POINT ptInvoke;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214E6-0000-0000-C000-000000000046")]
    private interface IShellFolder
    {
        void ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, out uint pchEaten, out IntPtr ppidl, ref uint pdwAttributes);
        void EnumObjects(IntPtr hwnd, uint grfFlags, out IntPtr ppenumIDList);
        void BindToObject(IntPtr pidl, IntPtr pbc, [In] ref Guid riid, out IntPtr ppv);
        void BindToStorage(IntPtr pidl, IntPtr pbc, [In] ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        void CreateViewObject(IntPtr hwndOwner, [In] ref Guid riid, out IntPtr ppv);
        void GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, [In] ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        void GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
        void SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214e4-0000-0000-c000-000000000046")]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uFlags, IntPtr pwReserved, IntPtr pszName, uint cchMax);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214f4-0000-0000-c000-000000000046")]
    private interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uFlags, IntPtr pwReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("bcfce0a0-ec17-11d0-8d10-00a0c90f2719")]
    private interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uFlags, IntPtr pwReserved, IntPtr pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName([MarshalAs(UnmanagedType.LPWStr)] string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, [In] ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool InsertMenu(IntPtr hMenu, uint uPosition, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    public sealed record ContextMenuHooks(
        Func<IReadOnlyList<string>, bool> IsAnyPinned,
        Action<IReadOnlyList<string>> OnPin,
        Action<IReadOnlyList<string>> OnUnpin,
        Action<string>? OnOpenInNewTab,
        Action<string>? OnRename = null,
        string? RenameMenuText = null
    );

    /// <summary>
    /// 선택한 하나 이상의 파일/폴더에 대해 진짜 Windows 탐색기 우클릭 셸 컨텍스트 메뉴를 띄웁니다.
    /// Oexplorer 빠른 액세스 고정/제거 항목 주입 + Windows 셸의 "즐겨찾기/빠른 액세스 고정" 명령 자동 동기화를 지원합니다.
    /// </summary>
    public static bool ShowForPaths(Window owner, IReadOnlyList<string> paths, bool shiftExtended = false, ContextMenuHooks? hooks = null)
    {
        if (paths.Count == 0) return false;

        var valid = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (valid.Count == 0) return false;

        // 같은 부모 디렉터리 기준으로 그룹화 (다중 선택 시 첫 항목과 같은 부모)
        string? firstParent = Path.GetDirectoryName(valid[0]);
        var sameParent = valid.Where(p => string.Equals(Path.GetDirectoryName(p), firstParent, StringComparison.OrdinalIgnoreCase)).ToList();
        if (sameParent.Count == 0) sameParent = [valid[0]];

        var fullPidls = new List<IntPtr>(sameParent.Count);
        var childPidls = new List<IntPtr>(sameParent.Count);
        IShellFolder? parentFolder = null;
        IntPtr cmPtr = IntPtr.Zero;
        IntPtr hMenu = IntPtr.Zero;
        HwndSource? hwndSource = null;
        HwndSourceHook? hook = null;

        try
        {
            var hwnd = new WindowInteropHelper(owner).Handle;
            if (hwnd == IntPtr.Zero) return false;

            // Win32 네이티브 셸 컨텍스트 메뉴가 현재 앱 테마(다크/라이트)로 정확히 렌더링되도록 보장
            ShellNative.ApplyAppDarkMode(App.IsDarkTheme);
            ShellNative.ApplyDarkModeToHwnd(hwnd, App.IsDarkTheme);

            Guid sfGuid = IID_IShellFolder;
            foreach (var p in sameParent)
            {
                if (SHParseDisplayName(p, IntPtr.Zero, out IntPtr pidl, 0, out _) != 0 || pidl == IntPtr.Zero)
                    continue;
                fullPidls.Add(pidl);
                if (SHBindToParent(pidl, ref sfGuid, out IntPtr folderPtr, out IntPtr childPidl) == 0 && folderPtr != IntPtr.Zero)
                {
                    if (parentFolder is null)
                        parentFolder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
                    Marshal.Release(folderPtr);
                    childPidls.Add(childPidl);
                }
            }

            if (parentFolder is null || childPidls.Count == 0)
                return false;

            Guid cmGuid = IID_IContextMenu;
            int hr = parentFolder.GetUIObjectOf(hwnd, (uint)childPidls.Count, childPidls.ToArray(), ref cmGuid, IntPtr.Zero, out cmPtr);
            if (hr != 0 || cmPtr == IntPtr.Zero)
                return false;

            var cm = (IContextMenu)Marshal.GetObjectForIUnknown(cmPtr);
            IContextMenu2? cm2 = null;
            IContextMenu3? cm3 = null;

            if (Marshal.QueryInterface(cmPtr, in IID_IContextMenu3, out IntPtr cm3Ptr) == 0 && cm3Ptr != IntPtr.Zero)
            {
                cm3 = (IContextMenu3)Marshal.GetObjectForIUnknown(cm3Ptr);
                Marshal.Release(cm3Ptr);
            }
            else if (Marshal.QueryInterface(cmPtr, in IID_IContextMenu2, out IntPtr cm2Ptr) == 0 && cm2Ptr != IntPtr.Zero)
            {
                cm2 = (IContextMenu2)Marshal.GetObjectForIUnknown(cm2Ptr);
                Marshal.Release(cm2Ptr);
            }

            hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero) return false;

            uint flags = CMF_NORMAL | CMF_EXPLORE
                | (sameParent.Count == 1 && hooks?.OnRename is not null ? CMF_CANRENAME : 0)
                | (shiftExtended ? CMF_EXTENDEDVERBS : 0);
            if (cm.QueryContextMenu(hMenu, 0, CMD_FIRST, CMD_LAST, flags) < 0)
                return false;

            // Oexplorer 전용 메뉴 항목 상단 주입 (이름 바꾸기 + 새 탭에서 열기 + 빠른 액세스 고정/제거)
            if (hooks is not null)
            {
                uint insertPos = 0;
                if (sameParent.Count == 1 && hooks.OnRename is not null)
                {
                    InsertMenu(hMenu, insertPos++, MF_BYPOSITION | MF_STRING, (UIntPtr)CMD_OEXP_RENAME,
                        string.IsNullOrWhiteSpace(hooks.RenameMenuText) ? "✏ 이름 바꾸기 (F2)" : hooks.RenameMenuText);
                }
                if (sameParent.Count == 1 && Directory.Exists(sameParent[0]) && hooks.OnOpenInNewTab is not null)
                {
                    InsertMenu(hMenu, insertPos++, MF_BYPOSITION | MF_STRING, (UIntPtr)CMD_OEXP_NEWTAB, "🗗 새 탭에서 열기 (Oexplorer)");
                }
                bool pinned = hooks.IsAnyPinned(sameParent);
                if (pinned)
                    InsertMenu(hMenu, insertPos++, MF_BYPOSITION | MF_STRING, (UIntPtr)CMD_OEXP_UNPIN, "☆ 빠른 액세스에서 제거 (Oexplorer)");
                else
                    InsertMenu(hMenu, insertPos++, MF_BYPOSITION | MF_STRING, (UIntPtr)CMD_OEXP_PIN, "⭐ 빠른 액세스에 고정 (Oexplorer)");

                InsertMenu(hMenu, insertPos, MF_BYPOSITION | MF_SEPARATOR, UIntPtr.Zero, null);
            }

            // 서브메뉴(보내기, 연결 프로그램, 7-Zip 등) 정상 렌더링을 위한 메시지 훅 등록
            hwndSource = HwndSource.FromHwnd(hwnd);
            if (hwndSource is not null && (cm3 is not null || cm2 is not null))
            {
                hook = (IntPtr _, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg is WM_INITMENUPOPUP or WM_DRAWITEM or WM_MEASUREITEM or WM_MENUCHAR)
                    {
                        if (cm3 is not null)
                        {
                            if (cm3.HandleMenuMsg2((uint)msg, wParam, lParam, out IntPtr res) == 0)
                            {
                                handled = msg == WM_MENUCHAR;
                                return res;
                            }
                        }
                        else if (cm2 is not null && msg != WM_MENUCHAR)
                        {
                            cm2.HandleMenuMsg((uint)msg, wParam, lParam);
                        }
                    }
                    return IntPtr.Zero;
                };
                hwndSource.AddHook(hook);
            }

            GetCursorPos(out POINT pt);
            uint selected = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, hwnd, IntPtr.Zero);
            if (selected == CMD_OEXP_RENAME)
            {
                hooks?.OnRename?.Invoke(sameParent[0]);
                return true;
            }
            if (selected == CMD_OEXP_PIN)
            {
                hooks?.OnPin(sameParent);
                return true;
            }
            if (selected == CMD_OEXP_UNPIN)
            {
                hooks?.OnUnpin(sameParent);
                return true;
            }
            if (selected == CMD_OEXP_NEWTAB)
            {
                hooks?.OnOpenInNewTab?.Invoke(sameParent[0]);
                return true;
            }
            if (selected >= CMD_FIRST && selected <= CMD_LAST)
            {
                // 사용자가 Windows 셸의 "이름 바꾸기" 또는 "빠른 액세스에 고정" 등을 선택했는지 verb 확인
                string verb = TryGetCommandVerb(cm, selected - CMD_FIRST);

                if (hooks?.OnRename is not null &&
                    sameParent.Count == 1 &&
                    verb.Equals("rename", StringComparison.OrdinalIgnoreCase))
                {
                    hooks.OnRename(sameParent[0]);
                    return true;
                }

                var invoke = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = 0x00004000, // CMIC_MASK_UNICODE
                    hwnd = hwnd,
                    lpVerb = (IntPtr)(selected - CMD_FIRST),
                    lpVerbW = (IntPtr)(selected - CMD_FIRST),
                    lpDirectory = firstParent,
                    lpDirectoryW = firstParent,
                    nShow = SW_SHOWNORMAL,
                    ptInvoke = pt
                };
                cm.InvokeCommand(ref invoke);

                if (hooks is not null && !string.IsNullOrEmpty(verb))
                {
                    if (verb.Contains("unpin", StringComparison.OrdinalIgnoreCase))
                        hooks.OnUnpin(sameParent);
                    else if (verb.Contains("pintohome", StringComparison.OrdinalIgnoreCase) ||
                             verb.Contains("favorite", StringComparison.OrdinalIgnoreCase) ||
                             verb.Contains("pin", StringComparison.OrdinalIgnoreCase))
                        hooks.OnPin(sameParent);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hwndSource is not null && hook is not null)
                hwndSource.RemoveHook(hook);
            if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
            if (cmPtr != IntPtr.Zero) Marshal.Release(cmPtr);
            if (parentFolder is not null) Marshal.ReleaseComObject(parentFolder);
            foreach (var p in fullPidls) CoTaskMemFree(p);
        }
    }

    private static string TryGetCommandVerb(IContextMenu cm, uint idOffset)
    {
        const int maxChars = 256;
        IntPtr buffer = Marshal.AllocCoTaskMem(maxChars * 2);
        try
        {
            if (cm.GetCommandString((UIntPtr)idOffset, GCS_VERBW, IntPtr.Zero, buffer, maxChars) == 0)
            {
                string? verbW = Marshal.PtrToStringUni(buffer);
                if (!string.IsNullOrWhiteSpace(verbW))
                    return verbW;
            }
            if (cm.GetCommandString((UIntPtr)idOffset, GCS_VERBA, IntPtr.Zero, buffer, maxChars) == 0)
            {
                string? verbA = Marshal.PtrToStringAnsi(buffer);
                if (!string.IsNullOrWhiteSpace(verbA))
                    return verbA;
            }
        }
        catch { }
        finally
        {
            Marshal.FreeCoTaskMem(buffer);
        }
        return string.Empty;
    }

    private static ref Guid UnsafeAsRef(in Guid g)
    {
        return ref System.Runtime.CompilerServices.Unsafe.AsRef(in g);
    }
}
