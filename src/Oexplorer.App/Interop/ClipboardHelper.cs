using System.Collections.Specialized;
using System.IO;
using System.Windows;

namespace Oexplorer.App.Interop;

/// <summary>
/// Windows 파일 탐색기와 100% 상호 호환되는 CF_HDROP + Preferred DropEffect 클립보드 관리.
/// </summary>
public static class ClipboardHelper
{
    private const string DropEffectFormat = "Preferred DropEffect";

    public static void SetFiles(IReadOnlyList<string> paths, bool isCut)
    {
        if (paths.Count == 0) return;
        var sc = new StringCollection();
        foreach (var p in paths) sc.Add(p);

        var data = new DataObject();
        data.SetFileDropList(sc);
        var effectBytes = BitConverter.GetBytes(isCut ? (int)DragDropEffects.Move : (int)(DragDropEffects.Copy | DragDropEffects.Link));
        data.SetData(DropEffectFormat, new MemoryStream(effectBytes));
        Clipboard.SetDataObject(data, copy: true);
    }

    public static (List<string> Paths, bool IsCut) GetFiles()
    {
        var result = new List<string>();
        bool isCut = false;
        try
        {
            if (!Clipboard.ContainsFileDropList()) return (result, false);
            var list = Clipboard.GetFileDropList();
            foreach (string? p in list)
            {
                if (!string.IsNullOrWhiteSpace(p)) result.Add(p);
            }

            if (Clipboard.ContainsData(DropEffectFormat) && Clipboard.GetData(DropEffectFormat) is MemoryStream ms)
            {
                var bytes = ms.ToArray();
                if (bytes.Length >= 4)
                {
                    int effect = BitConverter.ToInt32(bytes, 0);
                    isCut = (effect & (int)DragDropEffects.Move) != 0 && (effect & (int)DragDropEffects.Copy) == 0;
                }
            }
        }
        catch { }
        return (result, isCut);
    }

    public static bool HasFiles()
    {
        try { return Clipboard.ContainsFileDropList(); }
        catch { return false; }
    }
}
