using System.Globalization;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>章节生成参数。</summary>
public sealed class ChapterOptions
{
    /// <summary>相邻章节最小间隔（秒）：比它更近的候选被合并/丢弃，默认 60 秒。</summary>
    public double MinGapSec = 60;

    /// <summary>首个章节相对播放列表开头的偏移（秒，默认 0 = 00:00:00）；大于 0 时更早的候选一律丢弃（跳过片头用）。</summary>
    public double FirstChapterOffsetSec = 0;

    /// <summary>吸附到 EP_map 入口点的最大距离（秒）：最近入口点超过该值就退而找前一个入口点。</summary>
    public double SnapMaxSec = 2.0;

    /// <summary>前一个入口点的兜底吸附上限（秒）：超过则不吸附（候选被丢弃，报告里列出）。</summary>
    public double SnapFallbackSec = 10.0;

    /// <summary>参数校验。</summary>
    public void Validate()
    {
        if (MinGapSec < 0 || double.IsNaN(MinGapSec) || double.IsInfinity(MinGapSec))
            throw new InvalidDataException($"最小章节间隔非法：{MinGapSec}");
        if (FirstChapterOffsetSec < 0 || double.IsNaN(FirstChapterOffsetSec) || double.IsInfinity(FirstChapterOffsetSec))
            throw new InvalidDataException($"首章偏移非法：{FirstChapterOffsetSec}");
        if (SnapMaxSec <= 0) throw new InvalidDataException($"吸附距离必须 > 0：{SnapMaxSec}");
        if (SnapFallbackSec < SnapMaxSec) throw new InvalidDataException($"兜底吸附距离 {SnapFallbackSec} 不能小于吸附距离 {SnapMaxSec}");
    }
}

/// <summary>生成结果里的一个章节（既有播放列表时间，也有写进 MPLS 的 clip 内 PTS）。</summary>
public sealed class ChapterEntry
{
    /// <summary>播放列表时间轴上的时间（90kHz）。无 mpls 上下文时以 clip 首个 EP_map 入口点为 0 点。</summary>
    public long PlaylistTicks { get; set; }

    /// <summary>写进 PlayListMark 的 mark_time_stamp（90kHz clip 内 PTS，已吸附到 EP_map 入口点）。</summary>
    public long ClipPts90k { get; set; }

    /// <summary>检测到的原始候选点（首章 = 锚点 <c>origin+偏移</c>），90kHz。</summary>
    public long CandidatePts90k { get; set; }

    /// <summary>吸附损失 = ClipPts90k − CandidatePts90k（正 = 吸附后变晚）。</summary>
    public long SnapLoss90k { get; set; }

    /// <summary>是否吸附到了 EP_map 入口点。</summary>
    public bool Snapped { get; set; }

    /// <summary>来源：first / black+silence / black / silence / scene。</summary>
    public string Source { get; set; } = "";

    /// <summary>候选置信度（首章 1.5）。</summary>
    public double Score { get; set; }

    /// <summary>是否是强制插入的首章。</summary>
    public bool IsFirst { get; set; }

    /// <summary>该章节所属 PlayItem 序号（无 mpls 上下文时为 0）。</summary>
    public int PlayItemId { get; set; }

    public long SnapLossMs => (long)Math.Round(SnapLoss90k / 90.0, MidpointRounding.AwayFromZero);
}

/// <summary>一次章节生成的完整计划（预览 / 作业文件 / 直接写回都基于它）。</summary>
public sealed class ChapterPlan
{
    public List<ChapterEntry> Entries { get; } = new();

    /// <summary>输入候选数。</summary>
    public int InputCandidates { get; set; }

    /// <summary>掉出 clip 窗口（或早于首章偏移）的候选。</summary>
    public List<SceneCandidate> OutsideWindow { get; } = new();

    /// <summary>找不到可吸附 EP_map 入口点而丢弃的候选。</summary>
    public List<SceneCandidate> NoEpPoint { get; } = new();

    /// <summary>因与前一章节间隔 &lt; MinGapSec 被合并掉的候选数。</summary>
    public int MergedByGap { get; set; }

    /// <summary>因吸附到同一入口点（或时间完全相同）被去重掉的候选数。</summary>
    public int MergedDuplicate { get; set; }

    /// <summary>用到的 CLPI 路径。</summary>
    public string ClpiPath { get; set; } = "";

    /// <summary>EP_map 入口点数量。</summary>
    public int EpEntries { get; set; }

    /// <summary>播放列表时间 0 对应的 clip PTS（90kHz）。</summary>
    public long ClipOriginPts90k { get; set; }

    /// <summary>clip 窗口起点 / 终点（90kHz，含）。</summary>
    public long ClipInPts90k { get; set; }
    public long ClipOutPts90k { get; set; } = long.MaxValue;

    /// <summary>该窗口在播放列表时间轴上的起点（90kHz）；单 m2ts 无 mpls 时为 0。</summary>
    public long PlaylistStartTicks { get; set; }

    /// <summary>是否拿到真实播放列表上下文（时间 = 播放列表时间轴，而不是"以首入口点为 0"）。</summary>
    public bool HasPlaylistContext { get; set; }

    /// <summary>播放列表文件（有上下文时）。</summary>
    public string MplsPath { get; set; } = "";

    /// <summary>被覆盖的 PlayItem 序号（有上下文时，可多个）。</summary>
    public List<int> CoveredPlayItems { get; } = new();

    /// <summary>单窗口生成时的 PlayItem 序号（无 mpls 上下文时为 0）。</summary>
    public int PlayItemId { get; set; }

    /// <summary>告警（未覆盖的 PI、首章吸附偏移较大等）。</summary>
    public List<string> Warnings { get; } = new();

    public int Count => Entries.Count;
}

/// <summary>作业文件里的一行 chapter mark（与 <c>--marks-set</c> 的 <c>type|playitem|time|pid|duration</c> 一致）。</summary>
public sealed class ChapterJobLine
{
    public int Type = 1;
    public int? PlayItemId;
    public long PlaylistTicks;
    public ushort EsPid = PlaylistMarks.NoPid;
    public long Duration;
    public string Raw = "";
}

/// <summary>
/// 章节生成：把 <see cref="SceneCandidate"/> 列表转成 PlayListMark：
/// 强制首章（默认 00:00:00）、吸附到 CLPI EP_map 入口点、按最小间隔合并、去重，
/// 并输出可用于报告的预览表与 <c>--marks-set</c> 兼容的作业文件。
/// <para>
/// 时间域：<see cref="ChapterEntry.ClipPts90k"/> 是写进 MPLS 的 clip 内 PTS（90kHz，与 EP_map 同域）；
/// <see cref="ChapterEntry.PlaylistTicks"/> 是播放列表时间轴时间（有 mpls 上下文时精确换算；
/// 只有 m2ts 时以 clip 首个 EP_map 入口点为 0 点）。
/// </para>
/// </summary>
public static class ChapterGenerator
{
    // ================================================================ 对外入口

    /// <summary>
    /// 把候选点转成 mark 列表（吸附到 EP_map 入口点、去重、保证最小间隔）。
    /// 返回的 mark 是 <b>clip 内 PTS</b> 域（PlayItemId=0），可直接给 <see cref="PlaylistMarks.Write"/>
    /// 用于单 PlayItem 播放列表；<paramref name="clpiDir"/> 可以是 CLIPINF 目录（里面只有一个 .clpi）
    /// 或直接的 .clpi 文件路径。
    /// </summary>
    public static List<Mark> Build(List<SceneCandidate> candidates, string clpiDir, double minGapSec, double firstChapterOffsetSec)
        => Build(candidates, clpiDir, new ChapterOptions { MinGapSec = minGapSec, FirstChapterOffsetSec = firstChapterOffsetSec }, null);

    /// <summary>同上（带参数对象与日志回调）。</summary>
    public static List<Mark> Build(List<SceneCandidate> candidates, string clpiDir, ChapterOptions opt, Action<string>? log)
    {
        var plan = Generate(candidates, clpiDir, opt, null, log);
        return plan.Entries.Select(e => new Mark
        {
            Type = 1,
            PlayItemId = e.PlayItemId,
            TimeTicks = e.ClipPts90k,
            EsPid = PlaylistMarks.NoPid,
            Duration = 0,
        }).ToList();
    }

    /// <summary>
    /// 只有 m2ts + CLPI 时的章节生成：播放列表时间以 clip 首个 EP_map 入口点为 0 点
    /// （正片单个 PlayItem 且 in_time 正好等于首个入口点时与真实播放列表时间一致）。
    /// </summary>
    public static ChapterPlan Generate(List<SceneCandidate> candidates, string clpiDir, ChapterOptions opt,
                                       string? clipName, Action<string>? log = null)
    {
        opt ??= new ChapterOptions();
        opt.Validate();

        var clpiPath = ResolveClpi(clpiDir, clipName);
        var eps = ReadEpMap(clpiPath);
        long origin = eps.Count > 0 ? eps[0] : 0;

        return GenerateInWindow(candidates, clpiPath, eps, opt, origin, 0, long.MaxValue,
                                playItemId: 0, playlistStartTicks: 0, forcedFirst: true, log);
    }

    /// <summary>
    /// 有 MPLS 上下文：只在引用了 <paramref name="clipName"/> 的 PlayItem 窗口内生成章节，
    /// 并把时间换算到真正的播放列表时间轴；首个 PI 从 0 开始时插入 00:00:00 首章。
    /// </summary>
    public static ChapterPlan GenerateForPlaylist(string mplsPath, string clipName, string clpiDir,
                                                  List<SceneCandidate> candidates, ChapterOptions opt,
                                                  Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(mplsPath) || !File.Exists(mplsPath))
            throw new InvalidDataException($"MPLS 不存在：{mplsPath}");
        opt ??= new ChapterOptions();
        opt.Validate();

        var pl = MplsParser.Parse(mplsPath);
        var timeline = PlaylistTimeline.Build(mplsPath);
        var clip = NormalizeClip(clipName);
        if (clip.Length == 0)
            throw new InvalidDataException("播放列表上下文需要 clip 名（由 m2ts 文件名推导，例如 00006.m2ts → 00006）");

        var covered = new List<TimelineSegment>();
        foreach (var seg in timeline.Segments)
            if (string.Equals(seg.Clip, clip, StringComparison.OrdinalIgnoreCase))
                covered.Add(seg);
        if (covered.Count == 0)
            throw new InvalidDataException(
                $"播放列表 {Path.GetFileName(mplsPath)} 里没有引用 clip {clip} 的 PlayItem"
                + $"（引用的 clip：{string.Join(", ", timeline.Segments.Select(s => s.Clip).Distinct())}）");
        if (pl.PlayItems.Any(x => x.IsMultiAngle))
            throw new InvalidDataException("该播放列表含多角度 PlayItem：时间轴与单角度实际播放不同，拒绝自动章节");

        var clpiPath = ResolveClpi(clpiDir, clip);
        var eps = ReadEpMap(clpiPath);

        var plan = new ChapterPlan
        {
            ClpiPath = clpiPath,
            EpEntries = eps.Count,
            HasPlaylistContext = true,
            MplsPath = mplsPath,
            InputCandidates = candidates?.Count ?? 0,
        };

        // 逐 PI 生成再合并：每个 PI 的 clip 内窗口独立吸附，播放列表时间 = PI 起点 + (clipPts − in_time)。
        var merged = new List<ChapterEntry>();
        foreach (var seg in covered)
        {
            var sub = GenerateInWindow(candidates, clpiPath, eps, opt,
                                       seg.ClipInTicks, seg.ClipInTicks, seg.ClipOutTicks,
                                       playItemId: seg.Index, playlistStartTicks: seg.StartTicks,
                                       forcedFirst: seg.StartTicks == 0, log);
            plan.CoveredPlayItems.Add(seg.Index);
            plan.MergedByGap += sub.MergedByGap;
            plan.MergedDuplicate += sub.MergedDuplicate;
            foreach (var e in sub.Entries) merged.Add(e);
        }

        // 多 PI 时同一候选会在多个窗口里被统计到，这里统一重算"窗口外"（按候选去重）
        if (candidates != null)
        {
            foreach (var c in candidates)
            {
                if (c == null) continue;
                bool inAny = covered.Any(seg => c.Pts90k >= seg.ClipInTicks && c.Pts90k <= seg.ClipOutTicks);
                if (!inAny) plan.OutsideWindow.Add(c);
            }
        }

        // 多 PI 时各窗口在播放列表时间轴上不重叠，只需按时间排序后做一次跨窗口去重
        merged.Sort((a, b) => a.PlaylistTicks.CompareTo(b.PlaylistTicks));
        var dedup = new List<ChapterEntry>();
        foreach (var e in merged)
        {
            if (dedup.Count > 0 && e.PlaylistTicks == dedup[^1].PlaylistTicks)
            {
                plan.MergedDuplicate++;
                continue;
            }
            dedup.Add(e);
        }
        plan.Entries.AddRange(dedup);

        if (covered.Count > 0)
        {
            plan.ClipOriginPts90k = covered[0].ClipInTicks;
            plan.ClipInPts90k = covered[0].ClipInTicks;
            plan.ClipOutPts90k = covered[^1].ClipOutTicks;
        }
        if (covered.Count < timeline.Segments.Count)
            plan.Warnings.Add(
                $"播放列表共有 {timeline.Segments.Count} 个 PlayItem，本次只覆盖引用 clip {clip} 的 {covered.Count} 个"
                + "（其余片段没有自动章节）");
        return plan;
    }

    /// <summary>单个窗口的生成核心（无 mpls 上下文时也走这里）。</summary>
    private static ChapterPlan GenerateInWindow(
        List<SceneCandidate>? candidates, string clpiPath, List<long> eps, ChapterOptions opt,
        long originPts90k, long clipInPts90k, long clipOutPts90k,
        int playItemId, long playlistStartTicks, bool forcedFirst, Action<string>? log)
    {
        var plan = new ChapterPlan
        {
            ClpiPath = clpiPath,
            EpEntries = eps.Count,
            ClipOriginPts90k = originPts90k,
            ClipInPts90k = clipInPts90k,
            ClipOutPts90k = clipOutPts90k,
            PlayItemId = playItemId,
            PlaylistStartTicks = playlistStartTicks,
            InputCandidates = candidates?.Count ?? 0,
        };

        long offsetTicks = SecToTicks(opt.FirstChapterOffsetSec);
        long firstClipPts = originPts90k + offsetTicks;

        // ---- 1. 过滤窗口 / 早于首章偏移的候选，并吸附到 EP_map ----
        var points = new List<(long PlaylistTicks, long ClipPts, SceneCandidate C, bool Snapped, long Loss)>();
        if (candidates != null)
        {
            foreach (var c in candidates)
            {
                if (c == null) continue;
                if (c.Pts90k < clipInPts90k || c.Pts90k > clipOutPts90k)
                {
                    plan.OutsideWindow.Add(c);
                    continue;
                }
                // 早于首章偏移的候选用播放列表时间判断（首章在 offset 处，之前的都不要）
                if (c.Pts90k - originPts90k < offsetTicks)
                {
                    plan.OutsideWindow.Add(c);
                    continue;
                }
                var snap = Snap(c.Pts90k, eps, opt);
                if (snap == null)
                {
                    plan.NoEpPoint.Add(c);
                    continue;
                }
                long snapped = snap.Value.Pts;
                if (snapped < clipInPts90k) snapped = clipInPts90k;      // 吸附到窗口之前：夹到入点（mark 不能早于 PI in_time）
                if (snapped > clipOutPts90k)                             // 吸附到出点之后：丢弃（最后一个入口点在窗口外）
                {
                    plan.NoEpPoint.Add(c);
                    continue;
                }
                long plTicks = playlistStartTicks + (snapped - originPts90k);
                // 吸附后仍落在首章之前（且 minGap=0 时会破坏"首章在 0"的不变式）→ 丢弃
                if (forcedFirst && plTicks < playlistStartTicks + offsetTicks)
                {
                    plan.MergedByGap++;
                    continue;
                }
                points.Add((plTicks, snapped, c, snap.Value.Snapped, snapped - c.Pts90k));
            }
        }

        // ---- 2. 强制首章 ----
        if (forcedFirst)
        {
            long anchor = firstClipPts;
            var snap = Snap(anchor, eps, opt);
            long firstPts = snap?.Pts ?? anchor;
            if (firstPts < clipInPts90k) firstPts = clipInPts90k;
            if (firstPts > clipOutPts90k) firstPts = Math.Min(clipOutPts90k, anchor);
            points.Add((playlistStartTicks + Math.Max(0, firstPts - originPts90k),
                        firstPts,
                        new SceneCandidate { Pts90k = anchor, Reason = "first", Score = 1.5 },
                        snap?.Snapped ?? false,
                        firstPts - anchor));
        }

        // ---- 3. 排序 + 最小间隔合并 + 去重 ----
        points.Sort((a, b) => a.PlaylistTicks != b.PlaylistTicks
            ? a.PlaylistTicks.CompareTo(b.PlaylistTicks)
            : b.C.Score.CompareTo(a.C.Score));

        long minGap = SecToTicks(opt.MinGapSec);
        var kept = new List<(long PlaylistTicks, long ClipPts, SceneCandidate C, bool Snapped, long Loss)>();

        foreach (var p in points)
        {
            if (kept.Count == 0)
            {
                kept.Add(p);
                continue;
            }
            var last = kept[^1];
            bool tooNear = p.PlaylistTicks - last.PlaylistTicks < minGap || p.ClipPts == last.ClipPts;
            if (!tooNear)
            {
                kept.Add(p);
                continue;
            }

            // 太近：同入口点 → 去重；否则按置信度择优（首章永远保留）
            if (p.ClipPts == last.ClipPts)
            {
                plan.MergedDuplicate++;
                if (p.C.Score > last.C.Score && !last.C.Reason.Equals("first", StringComparison.Ordinal))
                    kept[^1] = p;
                continue;
            }
            plan.MergedByGap++;
            if (last.C.Reason.Equals("first", StringComparison.Ordinal)) continue;
            if (p.C.Score > last.C.Score + 1e-9)
            {
                // 换掉上一章前确认不会和再上一章贴得太近
                if (kept.Count < 2 || p.PlaylistTicks - kept[^2].PlaylistTicks >= minGap)
                    kept[^1] = p;
            }
        }

        // ---- 4. 输出 ----
        foreach (var k in kept)
        {
            plan.Entries.Add(new ChapterEntry
            {
                PlaylistTicks = k.PlaylistTicks,
                ClipPts90k = k.ClipPts,
                CandidatePts90k = k.C.Pts90k,
                SnapLoss90k = k.Loss,
                Snapped = k.Snapped,
                Source = k.C.Reason,
                Score = k.C.Score,
                IsFirst = k.C.Reason.Equals("first", StringComparison.Ordinal),
                PlayItemId = playItemId,
            });
        }

        if (plan.Entries.Any(x => x.IsFirst) && plan.Entries.First(x => x.IsFirst).Snapped)
        {
            var f = plan.Entries.First(x => x.IsFirst);
            if (Math.Abs(f.SnapLoss90k) > 0)
                plan.Warnings.Add($"首章吸附损失 {f.SnapLossMs} ms（目标 {PlaylistMarks.FormatTime(offsetTicks)}）");
        }
        if (plan.Entries.Count == 0)
            plan.Warnings.Add("没有生成任何章节（首章也被过滤？请检查参数）");
        return plan;
    }

    // ================================================================ EP_map / 吸附

    /// <summary>
    /// 读 CLPI 视频 EP_map 的入口点 PTS（90kHz，升序去重）。
    /// 用 <see cref="ClpiFile"/> 解析（与 MplsTrim 同一路径、字段布局已对零售盘实测），
    /// 优先取主视频 PID 的入口点；没有 ProgramInfo 时退而取任意 EP_stream_type=1 的流。
    /// </summary>
    public static List<long> ReadEpMap(string clpiPath)
    {
        if (!File.Exists(clpiPath))
            throw new InvalidDataException($"CLPI 不存在：{clpiPath}");

        ClpiFile.Model model;
        try
        {
            model = ClpiFile.Parse(clpiPath);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"CLPI 解析失败（{Path.GetFileName(clpiPath)}）：{ex.Message}", ex);
        }
        if (model.Cpi.Count == 0)
            throw new InvalidDataException($"CLPI 没有 EP_map（{Path.GetFileName(clpiPath)}），无法吸附章节点");

        ClpiFile.CpiStream? stream = model.Cpi.FirstOrDefault(s => s.EpStreamType == 1 && s.Pid == 0x1011)
                                     ?? model.Cpi.FirstOrDefault(s => s.EpStreamType == 1)
                                     ?? model.Cpi.FirstOrDefault();
        if (stream == null || stream.FineCount == 0)
            throw new InvalidDataException($"CLPI 的 EP_map 没有可用入口点（{Path.GetFileName(clpiPath)}）");

        var list = new List<long>(stream.FineCount);
        foreach (var e in model.EnumerateFine(stream))
            if (e.Pts >= 0) list.Add(e.Pts);
        if (list.Count == 0)
            throw new InvalidDataException($"CLPI 的视频 EP_map 没有任何入口点（{Path.GetFileName(clpiPath)}）");

        list.Sort();
        var dedup = new List<long>(list.Count);
        foreach (var p in list)
            if (dedup.Count == 0 || dedup[^1] != p) dedup.Add(p);
        return dedup;
    }

    /// <summary>定位 CLPI：给目录时用 clip 名拼 X.clpi（目录里只有一个 .clpi 时可直接用）。</summary>
    public static string ResolveClpi(string clpiDirOrFile, string? clipName = null)
    {
        if (string.IsNullOrWhiteSpace(clpiDirOrFile))
            throw new InvalidDataException("CLPI 路径为空（需要 CLIPINF 目录或 .clpi 文件）");

        if (File.Exists(clpiDirOrFile))
        {
            if (!clpiDirOrFile.EndsWith(".clpi", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"CLPI 路径不是 .clpi 文件：{clpiDirOrFile}");
            return Path.GetFullPath(clpiDirOrFile);
        }
        if (!Directory.Exists(clpiDirOrFile))
            throw new InvalidDataException($"CLPI 目录不存在：{clpiDirOrFile}");

        var dir = clpiDirOrFile;
        var clip = NormalizeClip(clipName);
        if (clip.Length > 0)
        {
            var candidate = Path.Combine(dir, clip + ".clpi");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            throw new InvalidDataException($"CLPI 目录 {dir} 里找不到 {clip}.clpi");
        }

        var files = Directory.GetFiles(dir, "*.clpi", SearchOption.TopDirectoryOnly)
                             .OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (files.Count == 1) return Path.GetFullPath(files[0]);
        if (files.Count == 0) throw new InvalidDataException($"CLPI 目录 {dir} 里没有 .clpi 文件");
        throw new InvalidDataException(
            $"CLPI 目录 {dir} 里有 {files.Count} 个 .clpi，无法确定用哪个：请给 .clpi 文件路径或 m2ts 名（例如 00006）");
    }

    /// <summary>m2ts 文件名 / 路径 → 5 位 clip 名（去扩展名、大写无关）。</summary>
    public static string NormalizeClip(string? clipOrM2ts)
    {
        if (string.IsNullOrWhiteSpace(clipOrM2ts)) return "";
        var s = Path.GetFileName(clipOrM2ts.Trim());
        int dot = s.LastIndexOf('.');
        if (dot > 0) s = s[..dot];
        return s.Trim();
    }

    /// <summary>
    /// 吸附：优先"最近入口点"（等距取较早），最近点距离超过 <see cref="ChapterOptions.SnapMaxSec"/> 时
    /// 退而找前一个入口点（距离不超过 <see cref="ChapterOptions.SnapFallbackSec"/>）；都没有返回 null。
    /// </summary>
    public static (long Pts, bool Snapped)? Snap(long pts90k, IReadOnlyList<long> eps, ChapterOptions opt)
    {
        if (eps.Count == 0) return null;

        int lo = 0, hi = eps.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (eps[mid] <= pts90k) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        long prev = idx >= 0 ? eps[idx] : long.MinValue;
        long next = idx + 1 < eps.Count ? eps[idx + 1] : long.MinValue;

        long maxDist = SecToTicks(opt.SnapMaxSec);
        long fallback = SecToTicks(opt.SnapFallbackSec);

        long best;
        long bestDist;
        if (prev != long.MinValue && next != long.MinValue)
        {
            long dp = pts90k - prev;
            long dn = next - pts90k;
            if (dp <= dn) { best = prev; bestDist = dp; }
            else { best = next; bestDist = dn; }
        }
        else if (prev != long.MinValue) { best = prev; bestDist = pts90k - prev; }
        else { best = next; bestDist = next - pts90k; }

        if (bestDist <= maxDist) return (best, true);
        if (prev != long.MinValue && pts90k - prev <= fallback) return (prev, true);
        return null;
    }

    // ================================================================ 预览 / 作业文件

    /// <summary>
    /// 预览表（时间 / 来源 / 吸附损失）。<paramref name="absolutePlaylist"/> = true 时标注
    /// 时间为真实播放列表时间轴；false 时标注"以 clip 首入口点为 0"。
    /// </summary>
    public static string FormatPreview(ChapterPlan plan, bool absolutePlaylist)
    {
        var sb = new StringBuilder();
        sb.AppendLine(absolutePlaylist
            ? "== 预览：生成的章节（时间 = 播放列表时间轴；mark 时间是 clip 内 PTS，已吸附 EP_map） =="
            : "== 预览：生成的章节（时间以该 clip 首个 EP_map 入口点为 0；若播放列表从同一入口点开始即等于播放列表时间） ==");
        sb.AppendLine($"CLPI: {Path.GetFileName(plan.ClpiPath)}  EP_map 入口点 {plan.EpEntries} 个   "
                      + $"首章锚点 offset={PlaylistMarks.FormatTime(plan.Entries.FirstOrDefault(x => x.IsFirst)?.PlaylistTicks ?? 0)}");
        sb.AppendLine("  #   播放列表时间        clip PTS(90k)   来源             吸附损失");
        int i = 1;
        foreach (var e in plan.Entries)
        {
            string loss = e.Snapped
                ? (e.SnapLoss90k == 0 ? "0.0 ms（正好是入口点）" : $"{(e.SnapLoss90k > 0 ? "+" : "")}{e.SnapLossMs} ms")
                : "未吸附";
            sb.AppendLine($"  {i,3}  {PlaylistMarks.FormatTime(e.PlaylistTicks),-18}  {e.ClipPts90k,-14}  {e.Source,-16} {loss}");
            i++;
        }
        return sb.ToString();
    }

    /// <summary>把被丢弃的候选整理成报告段落（最多列 <paramref name="max"/> 条）。</summary>
    public static string FormatDropped(ChapterPlan plan, int max = 40)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"== 丢弃明细（候选 {plan.InputCandidates} 个 → 章节 {plan.Entries.Count} 个） ==");
        sb.AppendLine($"  窗口外 / 早于首章偏移：{plan.OutsideWindow.Count} 个；无 EP 入口点可吸附：{plan.NoEpPoint.Count} 个；"
                      + $"最小间隔合并：{plan.MergedByGap} 个；同一入口点去重：{plan.MergedDuplicate} 个");
        int shown = 0;
        foreach (var x in plan.OutsideWindow)
        {
            if (shown++ >= max) break;
            string why;
            if (x.Pts90k < plan.ClipInPts90k)
                why = $"早于 PI 入点（在播放列表起点/裁切点之前 {(plan.ClipInPts90k - x.Pts90k) / 90000.0:F1} s）";
            else if (x.Pts90k > plan.ClipOutPts90k)
                why = "晚于 PI 出点（片尾裁切之后）";
            else
                why = "早于首章偏移（--first-offset）";
            sb.AppendLine($"  - clip PTS {PlaylistMarks.FormatTime(x.Pts90k)}  {x.Reason}：{why}");
        }
        foreach (var x in plan.NoEpPoint)
        {
            if (shown++ >= max) break;
            sb.AppendLine($"  - clip PTS {PlaylistMarks.FormatTime(x.Pts90k)}  {x.Reason}：附近没有 EP_map 入口点（超出吸附范围）");
        }
        if (shown >= max) sb.AppendLine($"  …（其余省略，共 {plan.OutsideWindow.Count + plan.NoEpPoint.Count} 条）");
        return sb.ToString();
    }

    /// <summary>
    /// 写作业文件（与 <c>--marks-set</c> 兼容）：每行 <c>type|playitem|time|pid|duration</c>，
    /// <c>#</c> 开头为注释。时间一律是播放列表时间轴 90kHz ticks（无 mpls 上下文时以 clip 首入口点为 0）。
    /// </summary>
    /// <returns>写出的 mark 行数。</returns>
    public static int WriteJobFile(string path, ChapterPlan plan)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("作业文件路径为空");
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("# BDTool 自动章节作业文件（--autochapters 生成）");
        sb.AppendLine("# 格式与 --marks-set 兼容：type|playitem|time|pid|duration；time = 播放列表时间轴 90kHz ticks");
        sb.AppendLine($"# CLPI: {plan.ClpiPath}  EP_map 入口点 {plan.EpEntries} 个  候选 {plan.InputCandidates} 个 → 章节 {plan.Entries.Count} 个");
        if (!plan.HasPlaylistContext)
            sb.AppendLine("# 未提供 --mpls：时间以该 clip 首个 EP_map 入口点为 0 点；"
                          + "仅当播放列表的 in_time 正好等于该入口点（单 PI 正片常见）时可直接 --marks-set");
        else
            sb.AppendLine($"# 播放列表: {plan.MplsPath}  覆盖 PlayItem {string.Join("/", plan.CoveredPlayItems.Select(x => "#" + (x + 1)))}");

        foreach (var e in plan.Entries)
        {
            string pi = plan.HasPlaylistContext ? e.PlayItemId.ToString(CultureInfo.InvariantCulture) : "";
            sb.AppendLine($"1|{pi}|{e.PlaylistTicks}|{PlaylistMarks.NoPid:X4}|0"
                          + $"   # {PlaylistMarks.FormatTime(e.PlaylistTicks)}  {e.Source}"
                          + (e.Snapped ? $"  吸附损失 {e.SnapLossMs} ms" : "  未吸附"));
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return plan.Entries.Count;
    }

    /// <summary>读取作业文件（注释与空行跳过；<c>playitem</c> 留空时返回 null）。</summary>
    public static List<ChapterJobLine> ReadJobFile(string path)
    {
        if (!File.Exists(path))
            throw new InvalidDataException($"作业文件不存在：{path}");
        var result = new List<ChapterJobLine>();
        var lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            int hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            line = line.Trim();
            if (line.Length == 0) continue;

            var f = line.Split('|');
            if (f.Length < 3)
                throw new InvalidDataException($"作业文件第 {i + 1} 行字段不足（至少 type|playitem|time）：{lines[i]}");
            if (!int.TryParse(f[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int type) || (type != 0 && type != 1))
                throw new InvalidDataException($"作业文件第 {i + 1} 行 mark 类型非法：{lines[i]}");

            int? pi = null;
            var piText = f[1].Trim();
            if (piText.Length > 0)
            {
                if (!int.TryParse(piText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pv) || pv < 0)
                    throw new InvalidDataException($"作业文件第 {i + 1} 行 PlayItem 序号非法：{lines[i]}");
                pi = pv;
            }

            if (!PlaylistMarks.TryParseTime(f[2].Trim(), out long ticks))
                throw new InvalidDataException($"作业文件第 {i + 1} 行时间无法解析（HH:MM:SS.mmm 或 90kHz ticks）：{lines[i]}");

            ushort pid = PlaylistMarks.NoPid;
            var pidText = f.Length > 3 ? f[3].Trim() : "";
            if (pidText.Length > 0)
            {
                var hex = pidText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? pidText[2..] : pidText;
                if (!ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid))
                    throw new InvalidDataException($"作业文件第 {i + 1} 行 PID 非法：{lines[i]}");
                if (pid == 0) pid = PlaylistMarks.NoPid;
            }

            long duration = 0;
            var durText = f.Length > 4 ? f[4].Trim() : "";
            if (durText.Length > 0 && (!long.TryParse(durText, NumberStyles.Integer, CultureInfo.InvariantCulture, out duration) || duration < 0))
                throw new InvalidDataException($"作业文件第 {i + 1} 行 duration 非法：{lines[i]}");

            result.Add(new ChapterJobLine
            {
                Type = type,
                PlayItemId = pi,
                PlaylistTicks = ticks,
                EsPid = pid,
                Duration = duration,
                Raw = lines[i],
            });
        }
        return result;
    }

    /// <summary>统计候选点按 10 分钟分桶的分布（报告用；<paramref name="offsetTicks"/> 是显示用的时间原点）。</summary>
    public static List<(string Range, int Count)> Distribution(List<SceneCandidate> candidates, long bucketSec = 600,
                                                              long offsetTicks = 0)
    {
        var result = new List<(string, int)>();
        if (candidates == null || candidates.Count == 0) return result;
        long Rel(SceneCandidate c) => Math.Max(0, c.Pts90k - offsetTicks);
        long maxSec = candidates.Max(Rel) / PlaylistMarks.TicksPerSecond;
        long buckets = maxSec / bucketSec + 1;
        var counts = new int[buckets];
        foreach (var c in candidates)
        {
            long b = Rel(c) / PlaylistMarks.TicksPerSecond / bucketSec;
            if (b >= 0 && b < buckets) counts[b]++;
        }
        for (int i = 0; i < buckets; i++)
        {
            if (counts[i] == 0) continue;
            long from = i * bucketSec, to = Math.Min((i + 1) * bucketSec, maxSec + 1);
            string Fmt(long s) => bucketSec < 60
                ? $"{s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}"
                : $"{s / 3600:00}:{s / 60 % 60:00}";
            result.Add(($"{Fmt(from)}~{Fmt(to)}", counts[i]));
        }
        return result;
    }

    private static long SecToTicks(double sec)
        => (long)Math.Round(sec * PlaylistMarks.TicksPerSecond, MidpointRounding.AwayFromZero);
}
