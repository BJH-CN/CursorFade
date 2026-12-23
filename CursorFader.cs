namespace CursorFade;

internal static class CursorFader
{
    private static readonly List<(uint Id, string OriginalPath)> Applied = new();

    /// <summary>系统光标槽位与注册表值名的对应关系（用于兜底整体重载）。</summary>
    private static readonly (uint Id, string RegName)[] SchemeSlots =
    {
        (Native.OCR_NORMAL, "Arrow"),
        (Native.OCR_IBEAM, "IBeam"),
        (Native.OCR_HAND, "Hand"),
        (Native.OCR_NO, "No"),
        (32514, "Wait"),
        (32515, "Crosshair"),
        (32516, "UpArrow"),
        (32642, "SizeNWSE"),
        (32643, "SizeNESW"),
        (32644, "SizeWE"),
        (32645, "SizeNS"),
        (32646, "SizeAll"),
        (32650, "AppStarting"),
        (32651, "Help"),
        (32631, "NWPen"),
        (32671, "Pin"),
        (32672, "Person"),
    };

    public static bool IsApplied => Applied.Count > 0;

    /// <summary>
    /// 按用户在系统中设置的光标尺寸（CursorBaseSize）加载光标文件。
    /// 不用 LoadCursorFromFile：它按 DPI 选档位，会把 80px 光标缩成 48px 档。
    /// </summary>
    public static IntPtr LoadSized(string path, int? sizeOverride = null)
    {
        int size = sizeOverride ?? CursorMetrics.DesiredSize;
        return Native.LoadImage(IntPtr.Zero, path, Native.IMAGE_CURSOR, size, size, Native.LR_LOADFROMFILE);
    }

    /// <summary>批量替换目标光标为淡化版；任一成功即视为开启。同 id 重复替换时以新记录为准。</summary>
    public static bool Apply(IReadOnlyList<(uint Id, string FadedPath, string OriginalPath)> items)
    {
        bool any = false;
        foreach (var (id, fadedPath, originalPath) in items)
        {
            try
            {
                var handle = LoadSized(fadedPath);
                if (handle == IntPtr.Zero) continue;
                if (Native.SetSystemCursor(handle, id))
                {
                    Applied.RemoveAll(a => a.Id == id);
                    Applied.Add((id, originalPath));
                    any = true;
                }
                else
                {
                    Native.DestroyCursor(handle);
                }
            }
            catch
            {
                // 单个光标失败不阻断其余
            }
        }
        return any;
    }

    /// <summary>按记录恢复所有已替换的光标；个别失败时整体重载光标方案兜底。</summary>
    public static void Restore()
    {
        if (Applied.Count == 0) return;
        bool fallback = false;
        foreach (var (id, originalPath) in Applied)
        {
            try
            {
                if (File.Exists(originalPath))
                {
                    var handle = LoadSized(originalPath);
                    if (handle != IntPtr.Zero && Native.SetSystemCursor(handle, id)) continue;
                    if (handle != IntPtr.Zero) Native.DestroyCursor(handle);
                }
                fallback = true;
            }
            catch
            {
                fallback = true;
            }
        }
        Applied.Clear();
        if (fallback) RestoreAllFromScheme();
    }

    /// <summary>
    /// 启动自愈：按注册表原图与用户配置的光标尺寸刷新全部方案槽位，
    /// 既消除上次异常退出的淡化残留，也避免系统按 DPI 把大号光标缩成小档。
    /// </summary>
    public static void Heal()
    {
        RestoreAllFromScheme();
    }

    /// <summary>
    /// 按注册表中的完整方案逐个槽位重载（使用指定/系统配置的光标尺寸）。
    /// 替代 SystemParametersInfo(SPI_SETCURSORS)——后者按调用进程 DPI 选档，
    /// 会把用户设置的大号光标缩回小档。
    /// </summary>
    public static void RestoreAllFromScheme(int? sizeOverride = null)
    {
        foreach (var (id, regName) in SchemeSlots)
        {
            var path = CursorMetrics.GetCursorPath(regName);
            if (path == null) continue;
            try
            {
                var handle = LoadSized(path, sizeOverride);
                if (handle == IntPtr.Zero) continue;
                if (!Native.SetSystemCursor(handle, id)) Native.DestroyCursor(handle);
            }
            catch
            {
                // 尽力而为
            }
        }
    }
}
