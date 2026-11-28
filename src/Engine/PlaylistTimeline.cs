using System.IO;

namespace BDTool.Engine;

/// <summary>一个 PI 在播放列表时间轴上的位置。</summary>
public sealed class TimelineSegment
{
    public int Index { get; set; }            // PI 序号（0 基）
    public string Clip { get; set; } = "";    // clip 名，如 "00511"
    public long StartTicks { get; set; }      // 在播放列表时间轴上的起点（90kHz）
    public long DurationTicks { get; set; }   // 该段时长（90kHz）
    public long ClipInTicks { get; set; }     // 该段在 clip 内的起始 PTS（90kHz）
    public long ClipOutTicks { get; set; }    // 该段在 clip 内的结束 PTS（90kHz）

    /// <summary>段尾（不含）：落在该 tick 上的播放列表时间属于下一段。</summary>
    public long EndTicks => StartTicks + DurationTicks;
}

/// <summary>
/// 播放列表时间轴 ⇄ clip 内时间的双向映射，用于肉酱盘（seamless branching）：
/// 一条播放列表由多个 PlayItem 顺序拼接，每个 PI 引用不同 clip，
/// 同一 clip 可能被多次引用、用不同的 in/out 点。
/// </summary>
/// <remarks>
/// 时间单位统一为 90kHz ticks（1 tick = 1/90000 秒），与 PTS 一致。
/// MplsParser 给出的 InTime/OutTime 是 MPLS 原生单位 45kHz
/// （见 PlayItem.DurationSeconds 的 /45000.0），所以 Build 里统一乘 2 换算到 90kHz。
/// 播放列表时间轴按 PI 顺序首尾相接，不考虑 connection_condition 之外的间隙。
/// </remarks>
public sealed class PlaylistTimeline
{
    /// <summary>MPLS 时间戳 45kHz → 90kHz 的换算系数（45kHz 的 1 tick 正好是 90kHz 的 2 tick）。</summary>
    private const long MplsToTickScale = 2;

    public List<TimelineSegment> Segments { get; } = new();

    public long TotalTicks { get; private set; }

    /// <summary>从 mpls 构建时间轴。</summary>
    public static PlaylistTimeline Build(string mplsPath)
    {
        if (string.IsNullOrWhiteSpace(mplsPath))
            throw new InvalidDataException("构建播放列表时间轴失败：MPLS 路径为空");
        if (!File.Exists(mplsPath))
            throw new InvalidDataException($"构建播放列表时间轴失败：MPLS 文件不存在（{mplsPath}）");

        try
        {
            var playlist = MplsParser.Parse(mplsPath);
            if (playlist.PlayItems.Count == 0)
                throw new InvalidDataException("mpls 中没有任何 PlayItem");

            var timeline = new PlaylistTimeline();
            long cursor = 0;   // 播放列表时间轴游标（90kHz）

            for (int i = 0; i < playlist.PlayItems.Count; i++)
            {
                var pi = playlist.PlayItems[i];

                // MPLS 的 in_time / out_time 单位是 45kHz；本类统一 90kHz，乘 2。
                long clipIn = pi.InTime * MplsToTickScale;
                long clipOut = pi.OutTime * MplsToTickScale;
                long duration = clipOut - clipIn;

                // 非法 PI（无 clip 名或 out <= in）不占用时间轴，跳过；
                // 但 Index 保留原始 PI 下标，方便回查 mpls 里是第几项。
                if (string.IsNullOrEmpty(pi.Clip) || duration <= 0)
                    continue;

                timeline.Segments.Add(new TimelineSegment
                {
                    Index = i,
                    Clip = pi.Clip,
                    StartTicks = cursor,
                    DurationTicks = duration,
                    ClipInTicks = clipIn,
                    ClipOutTicks = clipOut,
                });

                cursor += duration;
            }

            if (timeline.Segments.Count == 0)
                throw new InvalidDataException("没有有效时长的 PlayItem");

            timeline.TotalTicks = cursor;
            return timeline;
        }
        catch (InvalidDataException ex)
        {
            // 解析器/校验抛出的已是清晰中文说明，补上来源文件后继续向上抛
            throw new InvalidDataException($"解析播放列表 {Path.GetFileName(mplsPath)} 失败：{ex.Message}", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"构建播放列表时间轴失败（{mplsPath}）：{ex.Message}", ex);
        }
    }

    /// <summary>播放列表时间 → 该时刻落在哪个段；不在任何段内返回 null。</summary>
    public TimelineSegment? Locate(long playlistTicks)
    {
        // 段数一般 < 100，直接线性扫描；段按播放顺序首尾相接，可提前退出。
        foreach (var seg in Segments)
        {
            if (playlistTicks < seg.StartTicks)
                return null;   // 落在第一段之前的空档

            // 半开区间 [StartTicks, EndTicks)：正好等于段末尾的 tick 归下一段
            if (playlistTicks < seg.EndTicks)
                return seg;
        }

        return null;           // >= TotalTicks（尾部）同样视为不在任何段内
    }

    /// <summary>播放列表时间 → (clip 名, clip 内 PTS)。</summary>
    public (string Clip, long ClipTicks)? MapToClip(long playlistTicks)
    {
        var seg = Locate(playlistTicks);
        if (seg is null)
            return null;

        long clipTicks = seg.ClipInTicks + (playlistTicks - seg.StartTicks);
        return (seg.Clip, clipTicks);
    }

    /// <summary>某 clip 被哪些段引用（可能多段，区间可能重叠）。</summary>
    public List<TimelineSegment> SegmentsOf(string clip)
    {
        var result = new List<TimelineSegment>();
        if (string.IsNullOrEmpty(clip))
            return result;

        foreach (var seg in Segments)
        {
            if (string.Equals(seg.Clip, clip, StringComparison.OrdinalIgnoreCase))
                result.Add(seg);
        }

        return result;
    }

    /// <summary>
    /// 把一段时间区间 [startTicks, endTicks) 切成按 clip 分组的片段，
    /// 每段的 ClipTicks 已经是 clip 内绝对时间。用于把一条字幕时间轴分配到各 clip。
    /// 同一 clip 出现多次时分别输出（区间可能重叠，合并由调用方决定）。
    /// </summary>
    public List<(string Clip, long ClipStart, long ClipEnd, long SourceStart)> SliceRange(long startTicks, long endTicks)
    {
        var result = new List<(string Clip, long ClipStart, long ClipEnd, long SourceStart)>();

        // 越界区间先夹到 [0, TotalTicks)；空区间直接返回
        long from = Math.Max(0, startTicks);
        long to = Math.Min(TotalTicks, endTicks);
        if (from >= to)
            return result;

        foreach (var seg in Segments)
        {
            // 求区间与段的重叠部分
            long overlapStart = Math.Max(from, seg.StartTicks);
            long overlapEnd = Math.Min(to, seg.EndTicks);
            if (overlapStart >= overlapEnd)
                continue;

            // 播放列表时间 → clip 内绝对 PTS
            long clipStart = seg.ClipInTicks + (overlapStart - seg.StartTicks);
            long clipEnd = seg.ClipInTicks + (overlapEnd - seg.StartTicks);

            result.Add((seg.Clip, clipStart, clipEnd, overlapStart));
        }

        return result;
    }
}
