using System.Globalization;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>裁切结果里一个 PlayItem 的前后变化（供报告 / 自检使用）。</summary>
public sealed class TrimPiChange
{
    /// <summary>原播放列表里的 PI 序号（0 基）。</summary>
    public int OldIndex;

    /// <summary>新播放列表里的 PI 序号（0 基；-1 = 被整段裁掉）。</summary>
    public int NewIndex = -1;

    public string Clip = "";
    public int ConnectionCondition;

    /// <summary>原 in/out（45kHz）。</summary>
    public long OldInTime;
    public long OldOutTime;

    /// <summary>新 in/out（45kHz；被裁掉时等于原值）。</summary>
    public long NewInTime;
    public long NewOutTime;

    /// <summary>in/out 是否被改动（整段裁掉的 PI 也为 true）。</summary>
    public bool Changed;

    /// <summary>片头裁切是否吸附过 IRAP（只有新的首个 PI 可能为 true）。</summary>
    public bool Snapped;

    /// <summary>吸附损失（45kHz）：吸附后的新入点比目标入点早多少。</summary>
    public long SnapLoss45k;

    /// <summary>connection_condition 是否被归一到 1（原值 5/6 表示与已被裁掉的前一 PI 无缝连接）。</summary>
    public bool ConnectionNormalized;

    public long OldDuration45k => OldOutTime - OldInTime;
    public long NewDuration45k => NewOutTime - NewInTime;
}

/// <summary>裁切结果里一个 mark（章节 / 链接点）的变化。</summary>
public sealed class TrimMarkChange
{
    public int Type;
    public int OldPiIndex;
    public int NewPiIndex = -1;
    public long TimeTicks90k;
    public ushort EsPid;
    public long Duration90k;

    /// <summary>原播放列表时间（90kHz）。</summary>
    public long? OldPlaylistTicks;

    /// <summary>新播放列表时间（90kHz）；被删除时为 null。</summary>
    public long? NewPlaylistTicks;

    public bool Dropped;
    public string Reason = "";
}

/// <summary>MPLS 级无损裁切的结果。</summary>
public sealed class TrimResult
{
    /// <summary>新播放列表总时长（45kHz）。</summary>
    public long NewDuration45k;

    /// <summary>片头实际裁掉多少（45kHz）。入点吸附到更早的 IRAP 时会小于最初请求值。</summary>
    public long InShift45k;

    /// <summary>保留的 mark 数。</summary>
    public int MarksKept;

    /// <summary>删除的 mark 数。</summary>
    public int MarksDropped;

    /// <summary>时间位置前移的 mark 数（保留的 mark 在片头被裁掉时整体前移 InShift45k）。</summary>
    public int MarksShifted;

    /// <summary>非致命问题（吸附损失较大、章节点缺失等）。</summary>
    public List<string> Warnings = new();

    // ---------------- 报告 / 自检用的扩展信息 ----------------

    public string SourcePath = "";
    public string OutputPath = "";
    public long OldDuration45k;
    public long RequestedInShift45k;
    public long OutShift45k;
    public long RequestedOutShift45k;
    public int OldPlayItemCount;
    public int NewPlayItemCount;
    public int DroppedHeadPlayItems;
    public int DroppedTailPlayItems;
    public int ConnectionNormalizedPlayItems;
    public int SubPathCount;
    public bool HeadSnapped;
    public long SnapLoss45k;
    public long NewFirstInTime90k = -1;
    public long NewLastOutTime90k = -1;
    public long SourceFileBytes;
    public long OutputFileBytes;
    public string EpMapNote = "";
    public List<TrimPiChange> PlayItems = new();
    public List<TrimMarkChange> Marks = new();
    public List<string> ExtensionBlocks = new();
}

/// <summary>
/// MPLS 级无损裁切（去片头 / 片尾）：只改播放列表里 PlayItem 的 in_time / out_time 与
/// PlayListMark 的条目，不重编码、不动 CLPI / M2TS。
///
/// <para><b>为什么能无损</b>：HDMV 播放器按 PlayItem 的 in_time / out_time 决定从哪一帧起播、播到哪一帧；
/// 视频 / 音频 / 字幕（3D 盘还包括 SSIF 双路）在这一层一起被裁。码流文件、CLPI、EP_map 都不需要改动，
/// 菜单 / 多音轨 / 多字幕 / 3D 结构全部保留。</para>
///
/// <para><b>入点吸附</b>：in_time 必须落在播放器能安全起播的位置（EP_map 的入口点 = IRAP / I 帧），否则
/// 起播会花屏或卡顿。本实现把目标入点吸附到 EP_map 里 <b>不大于目标值的最近一个入口点</b>，换算成
/// MPLS 的 45kHz 单位写入（EP_map 的 PTS 是 90kHz 且按 512 tick 量化，除以 2 正好是 45kHz 的整数）。
/// 吸附点必须来自 EP_map，找不到就报错并列出候选，绝不猜一个时间点写进去。</para>
///
/// <para><b>多 PlayItem（肉酱盘）</b>：按播放列表时间轴换算，片头 / 片尾可以裁进第几个 PI 就裁进第几个；
/// 被完全裁掉的 PI 从 PlayList 段里删除，边界 PI 的 in/out 按时间轴换算改。裁切落在新的首个 PI 上时，
/// 若它的 connection_condition 是 5/6（与前一 PI 无缝连接）而前一 PI 已被裁掉，则归一到 1。</para>
///
/// <para><b>保护</b>：多角度盘直接拒绝（<see cref="InjectGuard.CheckNoMultiAngle"/>）。裁掉整个 PI 时，
/// 若播放列表还带 SubPath（3D / PiP / IG 子路径）或扩展数据块（3D 的 2.1/2.2、UHD 的 3.5 等）：
/// 基础 SubPath 的 sync_PlayItem_id 会重编号（引用了被裁掉的 PI 则拒绝）；扩展块只有 3.5
/// （HDR 静态元数据，与 PI 序号无关）时允许原样保留，其它扩展块一律拒绝 —— 宁可报错，也不产出
/// 起播会花屏或丢字幕的盘。片头/片尾只裁在同一个 PI 内部时，SubPath 与扩展段完全不动。</para>
/// </summary>
public static class MplsTrim
{
    /// <summary>MPLS 原生时间单位：45kHz（每秒 45000 tick）。</summary>
    public const long Ticks45kPerSecond = 45000;

    /// <summary>毫秒 → 45kHz tick。</summary>
    public const long Ticks45kPerMs = 45;

    /// <summary>EP_map 的 PTS 量化步长（90kHz tick）。</summary>
    public const int EpQuantizationTicks90k = 512;

    /// <summary>MPLS 固定头长度（"MPLS" + 版本 + 3 个段地址 + 20 字节保留）。</summary>
    private const int MplsHeaderBytes = 40;

    /// <summary>PlayList 段头：length(4) + reserved(2) + nPI(2) + nSubPath(2)。</summary>
    private const int ListHeadBytes = 10;

    /// <summary>PlayItem 块内 in_time 的偏移（块首 = 2 字节 length 字段）。</summary>
    private const int PiInOffset = 14;

    /// <summary>PlayItem 块内 out_time 的偏移。</summary>
    private const int PiOutOffset = 18;

    /// <summary>PlayItem 块内 flags 第 2 字节的偏移（低 4 位 = connection_condition）。</summary>
    private const int PiCcOffset = 12;

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static long U32(byte[] b, int o) => (long)(uint)BE32(b, o);
    private static string Asc(byte[] b, int o, int n) => Encoding.ASCII.GetString(b, o, n);

    private static void W16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
    private static void W32(byte[] b, int o, long v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    /// <summary>45kHz tick → HH:MM:SS.mmm（报告用）。</summary>
    public static string FormatTime(long ticks45k) => PlaylistMarks.FormatTime(ticks45k * 2);

    private static string Ms(long ticks45k) =>
        (ticks45k / (double)Ticks45kPerMs).ToString("F1", CultureInfo.InvariantCulture) + " ms";

    // ================================================================ 入口

    /// <summary>
    /// 把 <paramref name="srcMpls"/> 的片头裁掉 <paramref name="trimStartMs"/> 毫秒、片尾裁掉
    /// <paramref name="trimEndMs"/> 毫秒，写出新的 MPLS 到 <paramref name="dstMpls"/>（0 = 不裁）。
    /// <paramref name="clpiDir"/> 是 CLIPINF 目录，用其中 CLPI 的 EP_map 做入点吸附。
    /// 全程只读源文件；写完立即回读自检，自检不过不落成品（抛 <see cref="InvalidDataException"/>）。
    /// </summary>
    public static TrimResult Trim(string srcMpls, string dstMpls, string clpiDir,
                                  long trimStartMs, long trimEndMs, Action<string>? log)
    {
        var say = log ?? (_ => { });
        var res = new TrimResult { SourcePath = srcMpls, OutputPath = dstMpls };

        // ---- 0. 参数预检 ----
        if (string.IsNullOrWhiteSpace(srcMpls))
            throw new InvalidDataException("裁切失败：源 MPLS 路径为空");
        if (string.IsNullOrWhiteSpace(dstMpls))
            throw new InvalidDataException("裁切失败：输出 MPLS 路径为空");
        if (string.IsNullOrWhiteSpace(clpiDir))
            throw new InvalidDataException("裁切失败：CLPI 目录为空（入点吸附需要 CLPI 的 EP_map）");
        if (!File.Exists(srcMpls))
            throw new InvalidDataException($"裁切失败：源 MPLS 不存在（{srcMpls}）");
        if (!Directory.Exists(clpiDir))
            throw new InvalidDataException($"裁切失败：CLPI 目录不存在（{clpiDir}）");
        if (trimStartMs < 0)
            throw new InvalidDataException($"裁切失败：片头毫秒不能为负数（{trimStartMs}）");
        if (trimEndMs < 0)
            throw new InvalidDataException($"裁切失败：片尾毫秒不能为负数（{trimEndMs}）");
        var srcFull = Path.GetFullPath(srcMpls);
        var dstFull = Path.GetFullPath(dstMpls);
        if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("裁切失败：输出 MPLS 不能与源 MPLS 是同一个文件（源盘只读，请另存）");
        if (Directory.Exists(dstFull))
            throw new InvalidDataException($"裁切失败：输出路径是一个已存在的目录（{dstFull}）");

        // ---- 1. 解析 MPLS ----
        byte[] src = File.ReadAllBytes(srcMpls);
        res.SourceFileBytes = src.Length;
        if (src.Length < MplsHeaderBytes + ListHeadBytes || Asc(src, 0, 4) != "MPLS")
            throw new InvalidDataException("裁切失败：不是合法的 MPLS 文件（缺少 MPLS 标记或文件过短）");

        int listPos = BE32(src, 8);
        int markPos = BE32(src, 12);
        int extPos = BE32(src, 16);
        if (listPos <= 0 || listPos + ListHeadBytes > src.Length)
            throw new InvalidDataException($"裁切失败：PlayList 段偏移异常（{listPos}，文件 {src.Length} 字节）");
        int listLen = BE32(src, listPos);
        int listEnd = listPos + 4 + listLen;
        if (listLen < 6 || listEnd > src.Length)
            throw new InvalidDataException($"裁切失败：PlayList 段长度异常（length={listLen}，文件 {src.Length} 字节）");

        var pl = MplsParser.Parse(srcMpls);
        foreach (var w in pl.Warnings) say("⚠ 解析警告：" + w);
        if (pl.PlayItems.Count == 0)
            throw new InvalidDataException("裁切失败：播放列表里没有 PlayItem");

        List<MplsExtensionData.PiInfo> piInfos;
        try { piInfos = MplsExtensionData.ParsePlayItems(src); }
        catch (Exception ex)
        {
            throw new InvalidDataException($"裁切失败：PlayItem 结构解析失败（{ex.Message}）");
        }
        if (piInfos.Count != pl.PlayItems.Count)
            throw new InvalidDataException(
                $"裁切失败：两套解析器得到的 PlayItem 数不一致（{pl.PlayItems.Count} / {piInfos.Count}），拒绝写盘");
        foreach (var pi in piInfos)
            if (pi.StnLen == 0 || pi.StnEnd > pi.End)
                throw new InvalidDataException($"裁切失败：PI（clip {pi.Clip}）的 STN 结构非法，拒绝写盘");

        int oldPiEnd = piInfos[^1].End;
        if (oldPiEnd > listEnd)
            throw new InvalidDataException($"裁切失败：PlayItem 区越过 PlayList 段末尾（{oldPiEnd} > {listEnd}）");
        int oldSubPathBytes = listEnd - oldPiEnd;      // PlayList 段里 PI 之后的内容（SubPath / 保留字节）

        say($"源 MPLS：{Path.GetFileName(srcMpls)}  版本 {pl.Version}  文件 {src.Length:N0} 字节");
        say($"           PI {pl.PlayItems.Count} 个 / SubPath {pl.SubPathCount} 个 / "
            + $"PlayList 段 @{listPos}+4+{listLen} / mark 段 @{(markPos == 0 ? "无" : markPos.ToString())}"
            + $" / 扩展段 @{(extPos == 0 ? "无" : extPos.ToString())}");

        // ---- 2. 多角度盘拒绝 ----
        try { InjectGuard.CheckNoMultiAngle(srcMpls, s => say(s)); }
        catch (InjectGuard.GuardAbortException ex) { throw new InvalidDataException("裁切失败：" + ex.Message); }

        // ---- 3. 总长与裁切窗口 ----
        long total45 = 0;
        for (int i = 0; i < pl.PlayItems.Count; i++)
        {
            var p = pl.PlayItems[i];
            long dur = p.OutTime - p.InTime;
            if (dur <= 0)
                throw new InvalidDataException(
                    $"裁切失败：PI#{i + 1}（clip {p.Clip}）的 in/out 非法（in={p.InTime} out={p.OutTime}）");
            total45 += dur;
        }
        res.OldDuration45k = total45;
        res.OldPlayItemCount = pl.PlayItems.Count;

        long maxMs = total45 / Ticks45kPerMs;
        if (trimStartMs > maxMs + 1)
            throw new InvalidDataException(
                $"裁切失败：片头裁切 {trimStartMs} ms 超过播放列表总长 {FormatTime(total45)}");
        if (trimEndMs > maxMs + 1)
            throw new InvalidDataException(
                $"裁切失败：片尾裁切 {trimEndMs} ms 超过播放列表总长 {FormatTime(total45)}");

        long reqStart45 = trimStartMs * Ticks45kPerMs;
        long reqEnd45 = trimEndMs * Ticks45kPerMs;
        res.RequestedInShift45k = reqStart45;
        res.RequestedOutShift45k = reqEnd45;
        long newEnd45 = total45 - reqEnd45;             // 新播放列表结束点在旧时间轴上的位置（排他）
        if (newEnd45 <= reqStart45)
            throw new InvalidDataException(
                $"裁切失败：片头 {trimStartMs} ms + 片尾 {trimEndMs} ms 合计 {trimStartMs + trimEndMs} ms "
                + $"已达到/超过播放列表总长 {FormatTime(total45)}，没有剩余内容");

        say($"原始总长：{FormatTime(total45)}（{total45} ticks @45kHz）");
        say($"裁切请求：片头 {trimStartMs} ms（{reqStart45} ticks）/ 片尾 {trimEndMs} ms（{reqEnd45} ticks）"
            + $" → 目标保留 {FormatTime(reqStart45)} ~ {FormatTime(newEnd45)}");

        // ---- 4. 逐 PI 求保留区间 ----
        long cursor = 0;
        var allPlans = new List<TrimPiChange>(pl.PlayItems.Count);
        var kept = new List<TrimPiChange>();
        for (int i = 0; i < pl.PlayItems.Count; i++)
        {
            var p = pl.PlayItems[i];
            long piStart = cursor;
            long piEnd = cursor + (p.OutTime - p.InTime);
            cursor = piEnd;

            var plan = new TrimPiChange
            {
                OldIndex = i,
                Clip = p.Clip,
                ConnectionCondition = p.ConnectionCondition,
                OldInTime = p.InTime,
                OldOutTime = p.OutTime,
                NewInTime = p.InTime,
                NewOutTime = p.OutTime,
            };

            long oStart = Math.Max(piStart, reqStart45);
            long oEnd = Math.Min(piEnd, newEnd45);
            if (oEnd > oStart)
            {
                plan.NewInTime = p.InTime + (oStart - piStart);
                plan.NewOutTime = p.InTime + (oEnd - piStart);
                plan.Changed = plan.NewInTime != plan.OldInTime || plan.NewOutTime != plan.OldOutTime;
                plan.NewIndex = kept.Count;
                kept.Add(plan);
            }
            else
            {
                plan.Changed = true;   // 整段裁掉
            }
            allPlans.Add(plan);
        }
        if (kept.Count == 0)
            throw new InvalidDataException("裁切失败：裁切后没有剩下任何 PlayItem（内部错误）");

        int droppedHead = 0;
        while (droppedHead < allPlans.Count && allPlans[droppedHead].NewIndex < 0) droppedHead++;
        int droppedTail = 0;
        while (droppedTail < allPlans.Count && allPlans[allPlans.Count - 1 - droppedTail].NewIndex < 0) droppedTail++;
        res.DroppedHeadPlayItems = droppedHead;
        res.DroppedTailPlayItems = droppedTail;
        if (droppedHead > 0 || droppedTail > 0)
            say($"肉酱盘结构：PI {allPlans.Count} 个 → 保留 {kept.Count} 个"
                + $"（片头裁掉 {droppedHead} 个 / 片尾裁掉 {droppedTail} 个）");

        // ---- 5. 入点吸附到 EP_map 的 IRAP ----
        var first = kept[0];
        if (first.NewInTime > first.OldInTime)
        {
            long targetIn45 = first.NewInTime;
            long target90 = targetIn45 * 2;
            var ep = LoadEpMap(clpiDir, first.Clip, MainVideoPid(pl.PlayItems[first.OldIndex]), say);
            res.EpMapNote = $"EP_map：{Path.GetFileName(ep.ClpiPath)} 视频 PID 0x{ep.Pid:X4}，{ep.Entries.Count} 个入口点"
                          + $"（PTS 按 {EpQuantizationTicks90k} tick 量化 = {EpQuantizationTicks90k / 90.0:F2} ms）";
            say(res.EpMapNote);

            int idx = LargestAtOrBefore(ep.Entries, target90);
            if (idx < 0)
            {
                int show = Math.Min(8, ep.Entries.Count);
                var cands = new List<string>();
                for (int i = 0; i < show; i++)
                    cands.Add($"PTS={ep.Entries[i].Pts90}（45kHz={ep.Entries[i].Pts90 / 2}，"
                              + $"播放列表 {FormatTime(ep.Entries[i].Pts90 / 2 - first.OldInTime + PiStartOld(allPlans, first))}）");
                throw new InvalidDataException(
                    $"裁切失败：目标入点 45kHz={targetIn45}（90kHz={target90}，播放列表 {FormatTime(reqStart45)}）"
                    + "早于 EP_map 的第一个入口点，该位置附近没有可安全起播的 IRAP。"
                    + $"EP_map 候选：{string.Join("，", cands)}"
                    + (ep.Entries.Count > show ? $" …共 {ep.Entries.Count} 个" : "")
                    + "。请把片头裁切量改小/改大后重试");
            }

            long snapped90 = ep.Entries[idx].Pts90;
            long snapped45 = snapped90 / 2;
            long loss45 = targetIn45 - snapped45;
            first.NewInTime = snapped45;
            first.Snapped = true;
            first.SnapLoss45k = loss45;
            res.HeadSnapped = true;
            res.SnapLoss45k = loss45;
            if (first.NewOutTime <= first.NewInTime)
                throw new InvalidDataException(
                    $"裁切失败：入点吸附后该 PlayItem 剩余时长 {Ms(first.NewOutTime - first.NewInTime)} ≤ 0"
                    + $"（吸附损失 {Ms(loss45)}）；请加大片头裁切量，或让裁切跨过该 PI");

            long oldPiStart = PiStartOld(allPlans, first);
            say($"入点吸附：目标 in={targetIn45}（播放列表 {FormatTime(reqStart45)}）"
                + $" → EP_map 前一个入口点 PTS 90kHz={snapped90} / 45kHz={snapped45}"
                + $"（该入口点在播放列表 {FormatTime(oldPiStart + (snapped45 - first.OldInTime))}），"
                + $"吸附损失 {Ms(loss45)}");
            if (loss45 > 2 * Ticks45kPerSecond)
            {
                double avgGopMs = ep.Entries.Count > 1
                    ? (double)(ep.Entries[^1].Pts90 - ep.Entries[0].Pts90) / (ep.Entries.Count - 1) / 90.0
                    : 0;
                res.Warnings.Add(
                    $"入点吸附损失 {Ms(loss45)} 较大（目标位置附近没有更近的 IRAP，"
                    + $"该片段平均入口点间隔约 {avgGopMs:F0} ms），实际比请求多保留了这段内容");
            }
        }
        else
        {
            say(droppedHead == 0 && first.NewInTime == first.OldInTime
                ? "入点吸附：片头未裁切，in_time 保持原值 ✓"
                : $"入点吸附：片头正好裁到 PI 边界，新首 PI 沿用原 in_time {first.NewInTime}（45kHz）✓");
        }

        // 新首 PI 若原来是"与前一 PI 无缝连接"（cc=5/6），而前一 PI 已被裁掉 → 归一到 1
        if (droppedHead > 0 && first.ConnectionCondition != 1)
        {
            res.ConnectionNormalizedPlayItems++;
            res.Warnings.Add(
                $"新首 PI（原 PI#{first.OldIndex + 1}）的 connection_condition 由 {first.ConnectionCondition} 改为 1："
                + "它原本表示与前一 PI 无缝连接，而前一 PI 已被裁掉");
            say($"⚠ 新首 PI 的 connection_condition {first.ConnectionCondition} → 1（前一 PI 已被裁掉）");
            first.ConnectionCondition = 1;
            first.ConnectionNormalized = true;
        }

        // ---- 6. SubPath / 扩展块保护 ----
        var subPaths = ParseSubPaths(src, oldPiEnd, listEnd);
        var ext = SafeParseExt(src, extPos);
        res.SubPathCount = pl.SubPathCount;
        if (ext != null)
            foreach (var b in ext.Blocks)
                res.ExtensionBlocks.Add($"{b.IdText} {b.Name}（{b.Length} 字节）");
        if (extPos > 0 && ext == null)
            res.Warnings.Add("扩展段解析失败（仅结构校验，字节仍原样保留）");
        if (pl.SubPathCount > 0 && subPaths.Count != pl.SubPathCount)
            res.Warnings.Add($"SubPath 解析到 {subPaths.Count} 个，与声明的 {pl.SubPathCount} 个不一致（仅提示）");

        if (droppedHead + droppedTail > 0)
        {
            // 6.1 扩展块：只有与 PI 序号无关的 3.5（HDR 静态元数据）能原样保留
            if (extPos > 0 && ext == null)
                throw new InvalidDataException(
                    "裁切失败：该播放列表有扩展数据段但无法解析其结构，裁掉整个 PlayItem 时无法确认安全性。"
                    + "安全起见拒绝写盘：请改用不跨 PI 边界的裁切量");
            if (ext != null)
            {
                var bad = ext.Blocks.Where(b => (b.Id1 << 16 | b.Id2) != 0x00030005).ToList();
                if (bad.Count > 0)
                {
                    var names = string.Join("，", bad.Select(b => $"{b.IdText} {b.Name}"));
                    throw new InvalidDataException(
                        $"裁切失败：该播放列表含按 PlayItem 编号组织的扩展数据块（{names}），"
                        + "裁掉整个 PlayItem 会让这些表与基础 PlayItem 错位（3D/UHD 盘常见）。"
                        + "安全起见拒绝写盘：请改用不跨 PI 边界的裁切量（片头/片尾只裁进第一个/最后一个 PI 内部）");
                }
                say($"扩展段：{ext.Blocks.Count} 个块（3.5 HDR 静态元数据，与 PI 序号无关），裁掉 PI 后原样保留");
            }

            // 6.2 基础 SubPath：sync_PlayItem_id 需重编号，引用了被裁掉的 PI 则拒绝
            if (pl.SubPathCount > 0)
            {
                if (subPaths.Count == 0)
                    throw new InvalidDataException(
                        "裁切失败：该播放列表含 SubPath，但 SubPath 结构无法解析；裁掉整个 PlayItem 时无法确认"
                        + "sync_PlayItem_id 是否仍有效。安全起见拒绝写盘：请改用不跨 PI 边界的裁切量");
                int lastKeptOld = kept[^1].OldIndex;
                foreach (var sp in subPaths)
                    foreach (var item in sp.Items)
                        if (item.OldSyncId < droppedHead || item.OldSyncId > lastKeptOld)
                            throw new InvalidDataException(
                                $"裁切失败：SubPath type={sp.Type} 的 SubPlayItem（clip {item.Clip}）同步在第 "
                                + $"{item.OldSyncId + 1} 个 PlayItem，而该 PI 已被裁掉，无法保证 SubPath 语义。"
                                + "安全起见拒绝写盘：请改用不跨 PI 边界的裁切量");
                say($"SubPath：{subPaths.Count} 个（{subPaths.Sum(x => x.Items.Count)} 个 SubPlayItem），"
                    + "sync_PlayItem_id 将随 PI 序号重编号");
            }
        }

        // ---- 7. marks ----
        var srcMarks = PlaylistMarks.ReadSection(srcMpls);
        foreach (var w in srcMarks.Warnings) res.Warnings.Add("PlayListMark 段：" + w);
        var keptMarks = new List<Mark>();
        int markDropped = 0;
        foreach (var m in srcMarks.Marks)
        {
            var ch = new TrimMarkChange
            {
                Type = m.Type,
                OldPiIndex = m.PlayItemId,
                TimeTicks90k = m.TimeTicks,
                EsPid = m.EsPid,
                Duration90k = m.Duration,
            };
            res.Marks.Add(ch);

            if (m.PlayItemId < 0 || m.PlayItemId >= allPlans.Count)
            {
                ch.Dropped = true;
                ch.Reason = $"引用了不存在的 PlayItem#{m.PlayItemId + 1}";
                res.Warnings.Add($"mark（PI#{m.PlayItemId + 1}，90kHz ts={m.TimeTicks}）{ch.Reason}，已删除");
                markDropped++;
                continue;
            }

            var plan = allPlans[m.PlayItemId];
            // 播放列表时间统一用 90kHz（与 PlaylistMarks.FormatTime / PlaylistTimeline 一致）
            ch.OldPlaylistTicks = 2 * (PiStartOld(allPlans, plan) + (m.TimeTicks / 2 - plan.OldInTime));

            if (plan.NewIndex < 0)
            {
                ch.Dropped = true;
                ch.Reason = "所在 PlayItem 被整段裁掉";
                markDropped++;
                continue;
            }

            long ts45 = m.TimeTicks / 2;
            if (ts45 < plan.NewInTime)
            {
                ch.Dropped = true;
                ch.Reason = "在片头裁切区之前";
                markDropped++;
                continue;
            }
            if (ts45 >= plan.NewOutTime)
            {
                ch.Dropped = true;
                ch.Reason = "在片尾裁切区之后（含正好落在出点）";
                markDropped++;
                continue;
            }

            ch.NewPiIndex = plan.NewIndex;
            ch.NewPlaylistTicks = 2 * (PiStartNew(kept, plan.NewIndex) + (ts45 - plan.NewInTime));
            keptMarks.Add(new Mark
            {
                Type = m.Type,
                PlayItemId = plan.NewIndex,
                TimeTicks = m.TimeTicks,
                EsPid = m.EsPid,
                Duration = m.Duration,
            });
        }

        // ---- 8. 新时长 / 位移 ----
        long newDuration45 = kept.Sum(k => k.NewOutTime - k.NewInTime);
        long newStart45 = 0;
        for (int i = 0; i < first.OldIndex; i++) newStart45 += allPlans[i].OldDuration45k;
        newStart45 += first.NewInTime - first.OldInTime;

        res.NewDuration45k = newDuration45;
        res.InShift45k = newStart45;
        res.OutShift45k = reqEnd45;
        res.NewPlayItemCount = kept.Count;
        res.PlayItems = allPlans;
        res.NewFirstInTime90k = first.NewInTime * 2;
        res.NewLastOutTime90k = kept[^1].NewOutTime * 2;
        res.MarksKept = keptMarks.Count;
        res.MarksDropped = markDropped;
        res.MarksShifted = newStart45 != 0 ? keptMarks.Count : 0;

        var firstChapter = res.Marks.FirstOrDefault(c => !c.Dropped && c.Type == 1);
        if (firstChapter != null)
        {
            long at = firstChapter.NewPlaylistTicks ?? 0;
            if (at > 2 * 2 * Ticks45kPerSecond)
                res.Warnings.Add("裁切后第一个章节点在播放列表 " + PlaylistMarks.FormatTime(at)
                    + "（不在 00:00:00）；菜单若按 mark 序号跳章，序号已整体前移，建议用 --marks 复核");
        }
        else if (keptMarks.Count > 0)
        {
            res.Warnings.Add("裁切后没有章节点（原章节点全落在裁切区）");
        }

        // ---- 9. 写出 + 回读自检 ----
        var newList = BuildPlayListSection(src, listPos, oldPiEnd, piInfos, kept, subPaths, droppedHead);
        byte[] newMark = markPos == 0 && keptMarks.Count == 0
            ? Array.Empty<byte>()
            : BuildMarkSection(keptMarks);
        byte[] output = ComposeMpls(src, listPos, listEnd, markPos, extPos, newList, newMark,
                                    out int newMarkPos, out int newExtPos);

        string? dir = Path.GetDirectoryName(dstFull);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = dstFull + ".trimtmp";
        try
        {
            File.WriteAllBytes(tmp, output);
            Verify(src, tmp, res, allPlans, kept, keptMarks, subPaths, ext,
                   listPos, listEnd, oldPiEnd, markPos, extPos, newMarkPos, newExtPos, say);
            File.Move(tmp, dstFull, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不影响主异常 */ }
            throw;
        }

        res.OutputFileBytes = output.Length;
        say($"写出：{dstMpls}  文件 {src.Length:N0} → {output.Length:N0} 字节"
            + $"（{(output.Length >= src.Length ? "+" : "")}{output.Length - src.Length}）");
        say($"新总长：{FormatTime(newDuration45)}（{newDuration45} ticks @45kHz），"
            + $"片头实际裁掉 {Ms(newStart45)}，片尾裁掉 {Ms(reqEnd45)}");
        say($"marks：保留 {res.MarksKept} / 删除 {res.MarksDropped} / 位置前移 {res.MarksShifted}");
        return res;
    }

    // ================================================================ EP_map 吸附

    private sealed class EpMap
    {
        public string ClpiPath = "";
        public ushort Pid;
        public List<(long Pts90, long Spn)> Entries = new();
    }

    /// <summary>取 PI 的主视频 PID（找不到返回 0）。</summary>
    private static ushort MainVideoPid(PlayItem pi)
    {
        foreach (var s in pi.Streams)
            if (s.Kind == "主视频" && ClpiFile.IsVideoCoding(s.CodingType)) return s.Pid;
        foreach (var s in pi.Streams)
            if (ClpiFile.IsVideoCoding(s.CodingType)) return s.Pid;
        return 0;
    }

    /// <summary>读 CLPI 的视频 EP_map，按 PTS 升序返回入口点。</summary>
    private static EpMap LoadEpMap(string clpiDir, string clip, ushort wantPid, Action<string> say)
    {
        string path = Path.Combine(clpiDir, clip + ".clpi");
        if (!File.Exists(path))
        {
            string? hit = null;
            try
            {
                foreach (var f in Directory.GetFiles(clpiDir, "*.clpi"))
                    if (string.Equals(Path.GetFileNameWithoutExtension(f), clip, StringComparison.OrdinalIgnoreCase))
                    { hit = f; break; }
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"裁切失败：无法枚举 CLPI 目录（{clpiDir}）：{ex.Message}");
            }
            if (hit == null)
                throw new InvalidDataException(
                    $"裁切失败：在 {clpiDir} 里找不到 clip {clip} 对应的 CLPI。"
                    + "入点必须吸附到 EP_map 的入口点，没有 CLPI 就无法安全裁切");
            path = hit;
        }

        ClpiFile.Model model;
        try { model = ClpiFile.Parse(path); }
        catch (Exception ex)
        {
            throw new InvalidDataException($"裁切失败：CLPI 解析失败（{Path.GetFileName(path)}）：{ex.Message}");
        }
        if (model.Cpi.Count == 0)
            throw new InvalidDataException(
                $"裁切失败：CLPI 没有 EP_map（{Path.GetFileName(path)}），无法确认哪里能安全起播。"
                + "该盘的入口点信息不完整，建议先用 --epscan 检查");

        ClpiFile.CpiStream? stream = null;
        if (wantPid != 0)
            stream = model.Cpi.FirstOrDefault(s => s.EpStreamType == 1 && s.Pid == wantPid);
        stream ??= model.Cpi.FirstOrDefault(s => s.EpStreamType == 1);
        if (stream == null)
            throw new InvalidDataException(
                $"裁切失败：CLPI（{Path.GetFileName(path)}）的 EP_map 里没有视频入口点（EP_stream_type=1），无法吸附入点");

        var entries = new List<(long Pts, long Spn)>(stream.FineCount);
        foreach (var e in model.EnumerateFine(stream))
            if (e.Pts >= 0) entries.Add((e.Pts, e.Spn));
        if (entries.Count == 0)
            throw new InvalidDataException(
                $"裁切失败：CLPI（{Path.GetFileName(path)}）的视频 EP_map 没有任何入口点，无法吸附入点");

        var sorted = entries.OrderBy(x => x.Pts).ThenBy(x => x.Spn).ToList();
        var dedup = new List<(long Pts, long Spn)>(sorted.Count);
        foreach (var e in sorted)
            if (dedup.Count == 0 || dedup[^1].Pts != e.Pts) dedup.Add(e);
        return new EpMap { ClpiPath = path, Pid = stream.Pid, Entries = dedup };
    }

    /// <summary>PTS ≤ target 的最大条目下标；没有则 -1。</summary>
    private static int LargestAtOrBefore(List<(long Pts90, long Spn)> entries, long target90)
    {
        int lo = 0, hi = entries.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (entries[mid].Pts90 <= target90) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans;
    }

    // ================================================================ SubPath / 扩展段

    private sealed class SubPlayItemInfo
    {
        public int SyncIdOffset;          // sync_PlayItem_id 在文件里的绝对偏移
        public int OldSyncId;
        public long InTime45k;
        public long OutTime45k;
        public long SyncPts45k;
        public string Clip = "";
    }

    private sealed class SubPathInfo
    {
        public int Offset;
        public int Length;
        public int Type;
        public List<SubPlayItemInfo> Items = new();
    }

    /// <summary>
    /// 解析 PlayList 段里 PI 之后的 SubPath（按 libbluray mpls_parse.c 的 _parse_subpath /
    /// _parse_subplayitem 布局）。结构不合法时返回空表，由调用方按"无 SubPath 信息"保守处理。
    /// </summary>
    private static List<SubPathInfo> ParseSubPaths(byte[] b, int start, int end)
    {
        var list = new List<SubPathInfo>();
        int p = start;
        try
        {
            while (p + 10 <= end)
            {
                int len = BE32(b, p);
                int spEnd = p + 4 + len;
                if (len < 6 || spEnd > end) break;
                var sp = new SubPathInfo { Offset = p, Length = len, Type = b[p + 5] };
                int count = b[p + 9];
                int q = p + 10;
                for (int i = 0; i < count; i++)
                {
                    if (q + 30 > spEnd) throw new InvalidDataException("SubPlayItem 越界");
                    int spiLen = BE16(b, q);
                    // layout: length(2) clip(5) codec(4) flags(5) in(4) out(4) sync_id(2) sync_pts(4)
                    var item = new SubPlayItemInfo
                    {
                        SyncIdOffset = q + 24,
                        Clip = Asc(b, q + 2, 5),
                        InTime45k = U32(b, q + 16),
                        OutTime45k = U32(b, q + 20),
                        OldSyncId = BE16(b, q + 24),
                        SyncPts45k = U32(b, q + 26),
                    };
                    sp.Items.Add(item);
                    int next = q + 2 + spiLen;
                    if (next <= q) break;
                    q = next;
                }
                list.Add(sp);
                p = spEnd;
            }
        }
        catch
        {
            return new List<SubPathInfo>();
        }
        return list;
    }

    private static MplsExtensionData? SafeParseExt(byte[] src, int extPos)
    {
        if (extPos <= 0) return null;
        try { return MplsExtensionData.Parse(src); }
        catch { return null; }
    }

    // ================================================================ 重新组装

    /// <summary>
    /// 组装新的 PlayList 段：只保留 kept 里的 PI（边界 PI 原地改 in/out），
    /// PI 之后的 SubPath 字节原样保留；PI 序号整体前移时按 droppedHead 重编号 SubPlayItem 的 sync_PlayItem_id。
    /// </summary>
    private static byte[] BuildPlayListSection(byte[] src, int listPos, int oldPiEnd,
                                               List<MplsExtensionData.PiInfo> piInfos,
                                               List<TrimPiChange> kept,
                                               List<SubPathInfo> subPaths, int droppedHead)
    {
        int nSub = BE16(src, listPos + 8);
        int listEnd = listPos + 4 + BE32(src, listPos);
        int subLen = listEnd - oldPiEnd;

        var pis = new List<byte[]>(kept.Count);
        int total = 0;
        foreach (var k in kept)
        {
            var info = piInfos[k.OldIndex];
            var block = new byte[info.End - info.Start];
            Buffer.BlockCopy(src, info.Start, block, 0, block.Length);

            if (k.NewInTime < 0 || k.NewInTime > 0x3FFFFFFFL
                || k.NewOutTime < 0 || k.NewOutTime > 0x3FFFFFFFL || k.NewOutTime <= k.NewInTime)
                throw new InvalidDataException($"裁切失败：PI（clip {k.Clip}）新 in/out 非法（{k.NewInTime} / {k.NewOutTime}）");

            long reservedIn = U32(block, PiInOffset) & 0xC0000000L;      // 保留高 2 位原样保留
            long reservedOut = U32(block, PiOutOffset) & 0xC0000000L;
            W32(block, PiInOffset, reservedIn | (k.NewInTime & 0x3FFFFFFFL));
            W32(block, PiOutOffset, reservedOut | (k.NewOutTime & 0x3FFFFFFFL));

            if (k.ConnectionNormalized)
                block[PiCcOffset] = (byte)((block[PiCcOffset] & 0xF0) | 1);

            pis.Add(block);
            total += block.Length;
        }

        int newListLen = 6 + total + subLen;
        var section = new byte[4 + newListLen];
        W32(section, 0, newListLen);
        W16(section, 4, 0);                 // reserved
        W16(section, 6, kept.Count);
        W16(section, 8, nSub);
        int p = ListHeadBytes;
        foreach (var pi in pis) { Buffer.BlockCopy(pi, 0, section, p, pi.Length); p += pi.Length; }

        int newSubStart = p;
        Buffer.BlockCopy(src, oldPiEnd, section, p, subLen);

        if (droppedHead > 0)
        {
            foreach (var sp in subPaths)
            {
                foreach (var item in sp.Items)
                {
                    int off = newSubStart + (item.SyncIdOffset - oldPiEnd);
                    int newId = item.OldSyncId - droppedHead;
                    if (newId < 0 || newId >= kept.Count)
                        throw new InvalidDataException(
                            $"裁切失败：SubPath type={sp.Type} 的 SubPlayItem（clip {item.Clip}）重编号后 synced PI#{newId + 1} 越界");
                    W16(section, off, newId);
                }
            }
        }
        return section;
    }

    /// <summary>组装新的 PlayListMark 段（时间戳保持 clip 内 45kHz PTS 不变，PI 序号已重编号）。</summary>
    private static byte[] BuildMarkSection(List<Mark> marks)
    {
        var sorted = marks
            .Select(m => m.Clone())
            .OrderBy(m => m.PlayItemId).ThenBy(m => m.TimeTicks)
            .ToList();
        int bodyLen = 2 + PlaylistMarks.MarkBytes * sorted.Count;
        var sec = new byte[4 + bodyLen];
        W32(sec, 0, bodyLen);
        W16(sec, 4, sorted.Count);
        int p = PlaylistMarks.SectionHeaderBytes;
        foreach (var m in sorted)
        {
            sec[p] = 0;
            sec[p + 1] = (byte)m.Type;
            W16(sec, p + 2, m.PlayItemId);
            W32(sec, p + 4, m.TimeTicks / 2);          // 90kHz → 45kHz（读入时 ×2，一定是偶数）
            W16(sec, p + 8, m.EsPid);
            W32(sec, p + 10, m.Duration / 2);
            p += PlaylistMarks.MarkBytes;
        }
        return sec;
    }

    /// <summary>
    /// 按段地址把新 PlayList / 新 PlayListMark / 原扩展段拼成完整 MPLS：头部与 AppInfo 逐字节保留，
    /// 只改头部 3 个段地址；段与段之间的未知间隙也原样复制。
    /// </summary>
    private static byte[] ComposeMpls(byte[] src, int listPos, int listEnd, int markPos, int extPos,
                                      byte[] newList, byte[] newMark,
                                      out int outMarkPos, out int outExtPos)
    {
        int markLen = markPos > 0 ? BE32(src, markPos) : 0;
        int markEnd = markPos > 0 ? markPos + 4 + markLen : 0;
        int insertAt = extPos > 0 ? extPos : src.Length;

        var sections = new List<(int Start, int End, byte[]? Data, bool IsMark, bool IsExt)>
        {
            (listPos, listEnd, newList, false, false),
        };
        if (markPos > 0) sections.Add((markPos, markEnd, newMark, true, false));
        else if (newMark.Length > 0) sections.Add((insertAt, insertAt, newMark, true, false));
        if (extPos > 0) sections.Add((extPos, src.Length, null, false, true));   // 原样复制到文件尾
        sections = sections.OrderBy(s => s.Start).ToList();

        var ms = new MemoryStream(src.Length + newList.Length + newMark.Length + 64);
        int cursor = 0;
        outMarkPos = 0;
        outExtPos = 0;
        foreach (var s in sections)
        {
            if (s.Start < cursor)
                throw new InvalidDataException($"裁切失败：MPLS 段区间重叠/乱序（{s.Start} < {cursor}），结构异常");
            if (s.Start > cursor)
            {
                ms.Write(src, cursor, s.Start - cursor);
                cursor = s.Start;
            }
            if (s.IsMark) outMarkPos = (int)ms.Position;
            if (s.IsExt) outExtPos = (int)ms.Position;
            if (s.Data != null) ms.Write(s.Data, 0, s.Data.Length);
            else ms.Write(src, s.Start, s.End - s.Start);
            cursor = s.End;
        }
        if (cursor < src.Length) ms.Write(src, cursor, src.Length - cursor);

        var result = ms.ToArray();
        if (result.Length < MplsHeaderBytes)
            throw new InvalidDataException("裁切失败：重组后的 MPLS 过短（内部错误）");
        W32(result, 8, listPos);        // PlayList 段地址不变（头部与 AppInfo 长度不变）
        W32(result, 12, outMarkPos);    // PlayListMark 段地址（0 = 无）
        W32(result, 16, outExtPos);     // ExtensionData 段地址（0 = 无）
        return result;
    }

    // ================================================================ 回读自检

    private static void Verify(byte[] src, string dstPath, TrimResult res,
                               List<TrimPiChange> allPlans, List<TrimPiChange> kept,
                               List<Mark> keptMarks, List<SubPathInfo> subPaths,
                               MplsExtensionData? ext,
                               int listPos, int listEnd, int oldPiEnd,
                               int markPos, int extPos, int newMarkPos, int newExtPos,
                               Action<string> say)
    {
        byte[] dst = File.ReadAllBytes(dstPath);
        var fails = new List<string>();
        void F(string msg) { fails.Add(msg); say("✗ 自检：" + msg); }

        // ---- 1. 头部段地址 ----
        if (BE32(dst, 8) != listPos) F($"头部 PlayList 地址被改动（{listPos} → {BE32(dst, 8)}）");
        if (BE32(dst, 12) != newMarkPos) F($"头部 PlayListMark 地址 {BE32(dst, 12)} != 期望 {newMarkPos}");
        if (BE32(dst, 16) != newExtPos) F($"头部 ExtensionData 地址 {BE32(dst, 16)} != 期望 {newExtPos}");

        // ---- 2. 头部 / AppInfo：0..listPos 除 12..20 两个地址字段外逐字节相同 ----
        if (src.Length < listPos || dst.Length < listPos) F("文件长度不足以覆盖头部/AppInfo 区");
        else
            for (int i = 0; i < listPos; i++)
            {
                if (i >= 12 && i < 20) continue;
                if (src[i] != dst[i]) { F($"头部/AppInfo 第 {i} 字节被改动（0x{src[i]:X2} → 0x{dst[i]:X2}）"); break; }
            }

        // ---- 3. 重读 PlayItem：数量 / clip / in / out / connection ----
        Playlist back;
        try { back = MplsParser.Parse(dstPath); }
        catch (Exception ex)
        {
            F($"重读 MPLS 失败：{ex.Message}");
            throw new InvalidDataException("自检未通过（未落成品）：" + string.Join("；", fails));
        }
        if (back.PlayItems.Count != kept.Count)
            F($"重读 PI 数 {back.PlayItems.Count} != 期望 {kept.Count}");
        else
            for (int i = 0; i < kept.Count; i++)
            {
                var want = kept[i];
                var got = back.PlayItems[i];
                if (got.Clip != want.Clip) F($"PI#{i + 1} clip {got.Clip} != 期望 {want.Clip}");
                if (got.InTime != want.NewInTime) F($"PI#{i + 1} in_time {got.InTime} != 期望 {want.NewInTime}");
                if (got.OutTime != want.NewOutTime) F($"PI#{i + 1} out_time {got.OutTime} != 期望 {want.NewOutTime}");
                if (got.ConnectionCondition != want.ConnectionCondition)
                    F($"PI#{i + 1} connection_condition {got.ConnectionCondition} != 期望 {want.ConnectionCondition}");
            }
        try
        {
            var timeline = PlaylistTimeline.Build(dstPath);
            if (timeline.TotalTicks != res.NewDuration45k * 2)
                F($"时间轴总长 {timeline.TotalTicks}@90kHz != 期望 {res.NewDuration45k * 2}");
        }
        catch (Exception ex) { F($"重读后无法构建播放列表时间轴：{ex.Message}"); }

        // ---- 4. 重读 marks ----
        var backMarks = PlaylistMarks.ReadSection(dstPath);
        if (backMarks.Count != keptMarks.Count)
            F($"重读 mark 数 {backMarks.Count} != 期望 {keptMarks.Count}");
        else
        {
            var want = keptMarks.OrderBy(m => m.PlayItemId).ThenBy(m => m.TimeTicks).ToList();
            for (int i = 0; i < want.Count; i++)
            {
                var a = want[i];
                var b = backMarks.Marks[i];
                if (a.Type != b.Type || a.PlayItemId != b.PlayItemId || a.TimeTicks != b.TimeTicks
                    || a.EsPid != b.EsPid || a.Duration != b.Duration)
                    F($"第 {i + 1} 个 mark 重读不一致（写入 {a} / 重读 {b}）");
            }
        }
        if (markPos == 0 && backMarks.Offset != 0)
            F("源没有 PlayListMark 段，输出却新增了该段");

        // ---- 5. 扩展段字节不变（按内容比对，允许整体前移） ----
        if (extPos > 0)
        {
            int srcExtLen = src.Length - extPos;
            int dstExtLen = dst.Length - newExtPos;
            if (srcExtLen != dstExtLen) F($"扩展段长度 {srcExtLen} → {dstExtLen} 被改动");
            else
                for (int i = 0; i < srcExtLen; i++)
                    if (src[extPos + i] != dst[newExtPos + i])
                    { F($"扩展段第 {i} 字节被改动（0x{src[extPos + i]:X2} → 0x{dst[newExtPos + i]:X2}）"); break; }
        }
        else if (newExtPos != 0) F("源没有扩展段，输出却写了扩展段地址");

        // ---- 6. PI 区：未改动的字节必须一致；改动过的只允许 in/out（与 connection 归一）不同 ----
        List<MplsExtensionData.PiInfo> srcPis, dstPis;
        try
        {
            srcPis = MplsExtensionData.ParsePlayItems(src);
            dstPis = MplsExtensionData.ParsePlayItems(dst);
        }
        catch (Exception ex)
        {
            F($"独立解析器无法重读输出：{ex.Message}");
            srcPis = new(); dstPis = new();
        }
        if (dstPis.Count != kept.Count)
            F($"独立解析器重读 PI 数 {dstPis.Count} != 期望 {kept.Count}");
        else
        {
            for (int i = 0; i < kept.Count; i++)
            {
                var s = srcPis[kept[i].OldIndex];
                var d = dstPis[i];
                if (s.Len != d.Len) { F($"PI#{i + 1} 块长度 {s.Len} → {d.Len} 被改动"); continue; }
                int blockBytes = d.Len + 2;
                if (s.Start + blockBytes > src.Length || d.Start + blockBytes > dst.Length)
                { F($"PI#{i + 1} 块区间越界"); continue; }
                bool bad = false;
                for (int k = 0; k < blockBytes; k++)
                {
                    if (src[s.Start + k] == dst[d.Start + k]) continue;
                    bool allowed = (k >= PiInOffset && k < PiInOffset + 4)
                                   || (k >= PiOutOffset && k < PiOutOffset + 4)
                                   || (kept[i].ConnectionNormalized && k == PiCcOffset);
                    if (!allowed) { F($"PI#{i + 1}（clip {kept[i].Clip}）块内第 {k} 字节被改动（除 in/out 之外）"); bad = true; break; }
                }
                if (bad) break;
            }
            int expectPiBytes = 0;
            for (int i = 0; i < kept.Count; i++) expectPiBytes += dstPis[i].Len + 2;
            if (dstPis[^1].End - (listPos + ListHeadBytes) != expectPiBytes)
                F($"PI 区字节数 {dstPis[^1].End - (listPos + ListHeadBytes)} != 期望 {expectPiBytes}");
        }

        // ---- 7. SubPath / PI 之后的保留区：数量不变、字节原样（只允许 sync_PlayItem_id 重编号） ----
        int newListLen = BE32(dst, listPos);
        int newListEnd = listPos + 4 + newListLen;
        if (BE16(src, listPos + 8) != BE16(dst, listPos + 8))
            F($"SubPath 数 {BE16(src, listPos + 8)} → {BE16(dst, listPos + 8)} 被改动");
        int oldSubStart = oldPiEnd;
        int newSubStart = dstPis.Count > 0 ? dstPis[^1].End : listPos + ListHeadBytes;
        int subBytes = listEnd - oldPiEnd;
        int newSubBytes = newListEnd - newSubStart;
        if (subBytes != newSubBytes)
            F($"PI 之后的 SubPath/保留区字节数 {subBytes} → {newSubBytes} 被改动");
        else if (subBytes > 0)
        {
            var remapOffsets = new HashSet<int>();
            if (res.DroppedHeadPlayItems > 0)
                foreach (var sp in subPaths)
                    foreach (var item in sp.Items)
                    {
                        remapOffsets.Add(item.SyncIdOffset - oldPiEnd);
                        remapOffsets.Add(item.SyncIdOffset + 1 - oldPiEnd);
                    }
            for (int i = 0; i < subBytes; i++)
            {
                if (remapOffsets.Contains(i)) continue;
                if (src[oldSubStart + i] != dst[newSubStart + i])
                { F($"PI 之后的 SubPath 区第 {i} 字节被改动（0x{src[oldSubStart + i]:X2} → 0x{dst[newSubStart + i]:X2}）"); break; }
            }
        }

        // ---- 8. 吸附点：新 in_time×2 必须落在 EP_map 的 512 tick 量化格点上 ----
        if (res.HeadSnapped)
        {
            long in90 = res.NewFirstInTime90k;
            if (in90 < 0 || (in90 & (EpQuantizationTicks90k - 1)) != 0)
                F($"吸附后的 in_time×2 = {in90} 不是 EP_map 的 {EpQuantizationTicks90k} tick 量化值（吸附逻辑有误）");
        }

        if (fails.Count > 0)
            throw new InvalidDataException("自检未通过（未落成品）：" + string.Join("；", fails.Take(6))
                + (fails.Count > 6 ? $" …共 {fails.Count} 项" : ""));

        say("自检：头部/AppInfo 未变 ✓；PlayItem 数量与 in/out 重读一致 ✓；时间轴总长一致 ✓");
        say("自检：mark 段重读字段一致 ✓；扩展段字节未变 ✓；PI 区除 in/out 外字节未变 ✓；"
            + (subBytes > 0 ? "SubPath/保留区未变 ✓" : "无 SubPath/保留区 ✓"));
        if (res.HeadSnapped)
            say($"自检：入点 in_time×2 = {res.NewFirstInTime90k} 落在 EP_map 的 {EpQuantizationTicks90k} tick 量化格点上（来自入口点）✓");
    }

    // ================================================================ 时间轴小工具

    /// <summary>某 PI 在旧播放列表时间轴上的起点（45kHz）。</summary>
    private static long PiStartOld(List<TrimPiChange> all, TrimPiChange target)
    {
        long t = 0;
        foreach (var p in all)
        {
            if (ReferenceEquals(p, target)) return t;
            t += p.OldDuration45k;
        }
        return t;
    }

    /// <summary>某 PI 在新播放列表时间轴上的起点（45kHz）。</summary>
    private static long PiStartNew(List<TrimPiChange> kept, int newIndex)
    {
        long t = 0;
        for (int i = 0; i < newIndex && i < kept.Count; i++) t += kept[i].NewDuration45k;
        return t;
    }
}
