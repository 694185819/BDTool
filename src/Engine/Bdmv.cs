using System.IO;

namespace BDTool.Engine;

public static class Bdmv
{
    /// <summary>在给定路径中定位 BDMV 目录（本身、下一级，或递归查找）。</summary>
    public static string? Resolve(string path)
    {
        if (!Directory.Exists(path)) return null;

        var trimmed = path.TrimEnd('\\', '/');
        if (string.Equals(Path.GetFileName(trimmed), "BDMV", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(Path.Combine(path, "PLAYLIST")))
            return path;

        var direct = Path.Combine(path, "BDMV");
        if (Directory.Exists(Path.Combine(direct, "PLAYLIST"))) return direct;

        try
        {
            foreach (var d in Directory.EnumerateDirectories(path, "BDMV", SearchOption.AllDirectories))
                if (Directory.Exists(Path.Combine(d, "PLAYLIST")))
                    return d;
        }
        catch
        {
            // 权限或路径异常时忽略，按未找到处理
        }

        return null;
    }
}
