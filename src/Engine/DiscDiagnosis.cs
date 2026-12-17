using System.IO;

namespace BDTool.Engine;

/// <summary>盘结构诊断结果。</summary>
public sealed class DiscDiagnosisResult
{
    public string Kind { get; set; } = "";          // "单片盘" / "肉酱盘" / "3D 盘"
    public string Summary { get; set; } = "";       // 一句话结论
    public List<string> Details { get; } = new();   // 逐行明细
}

/// <summary>盘结构诊断：识别单片盘 / 肉酱盘 / 3D 盘，为 MPLS 多段模式提供依据。</summary>
public static class DiscDiagnosis
{
    /// <summary>clip 复用统计只列出被引用最多的前 N 个。</summary>
    private const int TopClipCount = 10;

    /// <summary>扫描一张盘的 BDMV 目录，判断类型并给出明细。</summary>
    public static DiscDiagnosisResult Run(string bdmvPath, Action<string>? log = null)
    {
        var result = new DiscDiagnosisResult();
        try
        {
            SafeLog(log, $"开始诊断：{bdmvPath}");

            if (string.IsNullOrWhiteSpace(bdmvPath))
            {
                result.Kind = "未知";
                result.Summary = "诊断失败：未指定 BDMV 目录";
                result.Details.Add(result.Summary);
                return result;
            }

            // 允许传入盘根目录或 BDMV 目录，统一定位到含 PLAYLIST 的 BDMV
            var bdmvDir = Bdmv.Resolve(bdmvPath);
            if (bdmvDir == null)
            {
                result.Kind = "未知";
                result.Summary = "未找到 BDMV 目录（缺少 PLAYLIST 子目录）";
                result.Details.Add(result.Summary);
                SafeLog(log, result.Summary);
                return result;
            }
            SafeLog(log, $"BDMV 目录：{bdmvDir}");

            // ---- 1. 递归收集并解析播放列表 ----
            // 注意：路径可能含方括号，目录和通配符分开传给 Directory API，不拼成一个模式串
            var playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
            var mplsFiles = Array.Empty<string>();
            if (Directory.Exists(playlistDir))
            {
                try
                {
                    mplsFiles = Directory.GetFiles(playlistDir, "*.mpls", SearchOption.AllDirectories)
                        .Where(f => string.Equals(Path.GetExtension(f), ".mpls", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                catch (Exception ex)
                {
                    result.Details.Add($"枚举播放列表失败：{ex.Message}");
                    SafeLog(log, $"枚举播放列表失败：{ex.Message}");
                }
            }
            SafeLog(log, $"发现 {mplsFiles.Length} 个播放列表文件");

            var playlists = new List<Playlist>();
            var parseErrors = new List<string>();
            var clipRefCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // clip → 被 PlayItem 引用次数
            var allClips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);            // 全盘去重后的 clip

            int index = 0;
            foreach (var file in mplsFiles)
            {
                index++;
                var name = Path.GetFileName(file);
                try
                {
                    var pl = MplsParser.Parse(file);
                    playlists.Add(pl);

                    foreach (var pi in pl.PlayItems)
                    {
                        if (string.IsNullOrEmpty(pi.Clip)) continue;
                        var clip = pi.Clip.Trim();
                        if (clip.Length == 0) continue;

                        clipRefCount[clip] = clipRefCount.GetValueOrDefault(clip) + 1;
                        allClips.Add(clip);
                    }
                }
                catch (Exception ex)
                {
                    parseErrors.Add($"{name} 解析失败：{ex.Message}");
                    SafeLog(log, $"{name} 解析失败：{ex.Message}");
                }

                if (index % 50 == 0) SafeLog(log, $"已解析 {index}/{mplsFiles.Length}");
            }

            // ---- 2. 3D 检测：STREAM/SSIF 下存在 .ssif 叠层 ----
            var ssifCount = 0;
            var ssifDir = Path.Combine(bdmvDir, "STREAM", "SSIF");
            if (Directory.Exists(ssifDir))
            {
                try
                {
                    ssifCount = Directory.GetFiles(ssifDir, "*.ssif", SearchOption.AllDirectories)
                        .Count(f => string.Equals(Path.GetExtension(f), ".ssif", StringComparison.OrdinalIgnoreCase));
                }
                catch (Exception ex)
                {
                    result.Details.Add($"枚举 SSIF 失败：{ex.Message}");
                    SafeLog(log, $"枚举 SSIF 失败：{ex.Message}");
                }
            }
            var is3D = ssifCount > 0;

            // ---- 3. 主播放列表：含视频流且时长最长 ----
            var main = FindMainPlaylist(playlists, bdmvDir);
            var mainClips = main == null ? new List<string>() : DistinctClips(main);

            // ---- 4. 明细 ----
            result.Details.Add($"扫到播放列表 {mplsFiles.Length} 个，成功解析 {playlists.Count} 个");
            result.Details.Add(is3D ? $"检测到 SSIF 3D 叠层文件 {ssifCount} 个" : "未检测到 SSIF 3D 叠层文件");

            if (main != null)
            {
                result.Details.Add($"主播放列表：{main.Name}  时长 {BriefDuration(main.DurationSeconds)}  "
                                 + $"PlayItem {main.PlayItems.Count} 段  涉及 clip {mainClips.Count} 个");
            }
            else
            {
                result.Details.Add("主播放列表：未找到（没有任何播放列表包含视频流）");
            }

            result.Details.Add("播放列表明细（按文件名排序）：");
            foreach (var pl in playlists)
                result.Details.Add($"{pl.Name}  {BriefDuration(pl.DurationSeconds)}  {pl.PlayItems.Count} 段  {DistinctClips(pl).Count} 个 clip");

            result.Details.Add($"Clip 复用统计（被引用次数最多的前 {TopClipCount} 个）：");
            if (clipRefCount.Count == 0)
            {
                result.Details.Add("无可用 clip 引用信息");
            }
            else
            {
                foreach (var kv in clipRefCount
                             .OrderByDescending(x => x.Value)
                             .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                             .Take(TopClipCount))
                    result.Details.Add($"{kv.Key}.m2ts  被 {kv.Value} 个 PlayItem 引用");
            }

            // ---- 5. 判定 ----
            var mainPiCount = main?.PlayItems.Count ?? 0;
            var distinctAll = allClips.Count;

            if (is3D)
            {
                result.Kind = "3D 盘";
                result.Summary = main != null
                    ? $"3D 盘：存在 SSIF 3D 叠层；主播放列表 {main.Name} 共 {mainPiCount} 段、涉及 {mainClips.Count} 个 clip"
                    : "3D 盘：存在 SSIF 3D 叠层，但未找到含视频流的播放列表";
            }
            else if (playlists.Count == 0)
            {
                result.Kind = "未知";
                result.Summary = mplsFiles.Length == 0
                    ? "无法诊断：PLAYLIST 目录下没有 .mpls 文件"
                    : "无法诊断：所有播放列表均解析失败";
            }
            else if (main == null)
            {
                result.Kind = "未知";
                result.Summary = "无法诊断：没有播放列表包含视频流，无法确定主播放列表";
            }
            else if (mainPiCount == 1 && distinctAll == 1)
            {
                result.Kind = "单片盘";
                result.Summary = $"单片盘：主播放列表 {main.Name} 只有 1 段，全盘去重后仅引用 1 个 clip";
            }
            else
            {
                if (mainPiCount > 1)
                {
                    result.Kind = "肉酱盘";
                    result.Summary = $"肉酱盘：主播放列表 {main.Name} 拆成 {mainPiCount} 段、涉及 {mainClips.Count} 个 clip";
                    result.Details.Add("需要 MPLS 多段模式（当前单段模式只能逐段处理）");
                }
                else
                {
                    // 主播放列表只有 1 段 → 正片本身是单 clip，属单片盘；
                    // 全盘另有其它 clip（花絮/预告/菜单）不代表正片是肉酱结构。
                    result.Kind = "单片盘";
                    result.Summary = distinctAll > 1
                        ? $"单片盘：主播放列表 {main.Name} 只有 1 段、引用 1 个 clip（全盘另有 {distinctAll - 1} 个 clip 用于花絮/菜单等）"
                        : $"单片盘：主播放列表 {main.Name} 只有 1 段、全盘仅引用 1 个 clip";
                }
            }

            foreach (var err in parseErrors) result.Details.Add($"⚠ {err}");

            SafeLog(log, $"诊断结果：{result.Kind} —— {result.Summary}");
        }
        catch (Exception ex)
        {
            // 诊断是辅助功能，任何异常都只记录，不抛给调用方
            if (result.Kind.Length == 0) result.Kind = "未知";
            result.Details.Add($"诊断异常：{ex.Message}");
            if (result.Summary.Length == 0) result.Summary = "诊断异常，未能完成判定";
            SafeLog(log, $"诊断异常：{ex}");
        }

        return result;
    }

    /// <summary>在已解析的播放列表中挑选主播放列表：含视频流且总时长最长。</summary>
    private static Playlist? FindMainPlaylist(List<Playlist> playlists, string bdmvDir)
    {
        Playlist? main = null;
        double bestWeight = -1;
        var streamDir = Path.Combine(bdmvDir, "STREAM");
        foreach (var pl in playlists)
        {
            var hasVideo = pl.PlayItems.Any(pi =>
                pi.Streams.Any(s => s.Kind.Contains("视频", StringComparison.Ordinal)));
            if (!hasVideo) continue;

            // 权重 = 播放列表引用到的不同 clip 的文件大小合计。
            // 有些盘带「把两个短片循环拼成长时长」的播放列表（例如 251 个 PlayItem、只用两个 45 秒 clip），
            // 只看时长会把它误当主片；按实际 clip 大小选才能真正选到正片所在的播放列表。
            double weight = 0;
            foreach (var c in DistinctClips(pl))
            {
                try
                {
                    var f = new FileInfo(Path.Combine(streamDir, c + ".m2ts"));
                    if (f.Exists) weight += f.Length;
                }
                catch { }
            }
            if (main == null || weight > bestWeight
                || (Math.Abs(weight - bestWeight) < 1 && pl.DurationSeconds > main.DurationSeconds))
            {
                main = pl;
                bestWeight = weight;
            }
        }
        return main;
    }

    /// <summary>取一个播放列表内去重后的 clip 名（如 00002）。</summary>
    private static List<string> DistinctClips(Playlist pl)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pi in pl.PlayItems)
        {
            if (string.IsNullOrEmpty(pi.Clip)) continue;
            var clip = pi.Clip.Trim();
            if (clip.Length > 0) set.Add(clip);
        }
        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>简短的时长文本，如 1:46:59。</summary>
    private static string BriefDuration(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>日志回调异常不影响诊断过程。</summary>
    private static void SafeLog(Action<string>? log, string message)
    {
        try { log?.Invoke(message); }
        catch { /* 忽略日志回调自身的异常 */ }
    }
}
