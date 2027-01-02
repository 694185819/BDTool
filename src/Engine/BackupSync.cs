using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 构建后的盘内一致性收尾：
///   · 把被改写的 CLIPINF / PLAYLIST 文件同步到 BDMV\BACKUP（--check 的 BACKUP 项会逐字节比对）
///   · 把源盘根目录的 CERTIFICATE 一并带到成品目录（缺 CERTIFICATE 部分播放器/刻录工具判为不可识别）
/// 复制异常交由构建任务处理，避免将不完整的目录发布成成品。
/// </summary>
public static class BackupSync
{
    /// <summary>同步 CLIPINF\&lt;clip&gt;.clpi 与 PLAYLIST\&lt;mpls&gt; 到 BDMV\BACKUP。返回实际更新的文件数。</summary>
    public static int Sync(string outBdmv, IEnumerable<string> clips, IEnumerable<string> mplsNames,
                           Action<string>? log = null)
    {
        var n = 0;
        try
        {
            foreach (var clip in clips.Distinct(StringComparer.OrdinalIgnoreCase))
                n += CopyIfExists(outBdmv, "CLIPINF", clip + ".clpi", log);
            foreach (var m in mplsNames.Distinct(StringComparer.OrdinalIgnoreCase))
                n += CopyIfExists(outBdmv, "PLAYLIST", m, log);
        }
        catch (Exception ex)
        {
            log?.Invoke("[BACKUP] 同步失败：" + ex.Message);
            throw;
        }
        return n;
    }

    private static int CopyIfExists(string bdmv, string sub, string name, Action<string>? log)
    {
        var src = Path.Combine(bdmv, sub, name);
        var bak = Path.Combine(bdmv, "BACKUP", sub, name);
        if (!File.Exists(src) || !File.Exists(bak)) return 0;

        // 内容一致就不用动
        var a = new FileInfo(src).Length;
        var b = new FileInfo(bak).Length;
        if (a == b)
        {
            try
            {
                if (File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(bak))) return 0;
            }
            catch { /* 读失败就当不同，照常复制 */ }
        }

        File.Copy(src, bak, true);
        log?.Invoke($"[BACKUP] 已同步 {sub}\\{name}");
        return 1;
    }

    /// <summary>
    /// 把源盘根目录的 CERTIFICATE 复制到成品根目录（若成品已有则不动）。
    /// srcBdmv 指向 …\BDMV，其父目录下的 CERTIFICATE 即盘根证书目录。
    /// </summary>
    public static bool CopyCertificate(string srcBdmv, string outRoot, Action<string>? log = null)
    {
        try
        {
            var parent = Path.GetDirectoryName(srcBdmv.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(parent)) return false;
            var src = Path.Combine(parent, "CERTIFICATE");
            var dst = Path.Combine(outRoot, "CERTIFICATE");
            if (!Directory.Exists(src) || Directory.Exists(dst)) return false;

            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(src, f);
                var to = Path.Combine(dst, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to, true);
            }
            log?.Invoke("[CERTIFICATE] 已从源盘复制到成品目录");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke("[CERTIFICATE] 复制失败：" + ex.Message);
            throw;
        }
    }
}
