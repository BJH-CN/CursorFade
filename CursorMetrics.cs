using Microsoft.Win32;

namespace CursorFade;

/// <summary>当前生效的光标路径信息。</summary>
internal static class CursorMetrics
{
    /// <summary>
    /// 需要随输入状态淡出的光标类型：
    /// 输入时指针可能在文本光标(IBeam)、普通箭头(候选窗盖住指针时)、手型(链接)、
    /// 禁止点击(No)间切换，全部覆盖。启动自愈也会把这些槽位统一回载为皮肤原图。
    /// </summary>
    public static readonly (uint Id, string RegName)[] Targets =
    {
        (Native.OCR_NORMAL, "Arrow"),
        (Native.OCR_IBEAM, "IBeam"),
        (Native.OCR_HAND, "Hand"),
        (Native.OCR_NO, "No"),
    };

    /// <summary>
    /// 用户在系统中配置的光标像素尺寸（注册表 CursorBaseSize，如 80）：
    /// 与"设置 → 辅助功能 → 鼠标指针和触控 → 大小"同步。读取失败时退回系统 DPI 默认尺寸。
    /// </summary>
    public static int DesiredSize
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
                var raw = key?.GetValue("CursorBaseSize");
                if (raw is int v && v >= 16 && v <= 512) return v;
                if (raw != null && int.TryParse(raw.ToString(), out int p) && p >= 16 && p <= 512) return p;
            }
            catch
            {
                // 读取失败走兜底
            }
            int sys = Native.GetSystemMetrics(13);
            return sys >= 16 && sys <= 512 ? sys : 32;
        }
    }

    /// <summary>
    /// 修改系统级光标大小：同步写入 CursorBaseSize（像素）与辅助功能 CursorSize（档位 1-15）。
    /// 仅写注册表不会立即生效，调用方需按新尺寸重载各光标槽位。
    /// </summary>
    public static bool SetDesiredSize(int size)
    {
        if (size < 16 || size > 512) return false;
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Cursors"))
            {
                key?.SetValue("CursorBaseSize", size, RegistryValueKind.DWord);
            }
            // 32..256、步进 16 对应档位 1..15（1=32、2=48、3=64、4=80…）
            if (size >= 32 && size <= 256 && (size - 32) % 16 == 0)
            {
                using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Accessibility"))
                {
                    key?.SetValue("CursorSize", 1 + (size - 32) / 16, RegistryValueKind.DWord);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string? GetCursorPath(string regName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
            var raw = key?.GetValue(regName) as string;
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            return File.Exists(expanded) ? expanded : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? IBeamPath() => GetCursorPath("IBeam");
}
