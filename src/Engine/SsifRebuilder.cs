using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>SSIF 重新交织结果（供 --inject3d / --ssifrebuild 报告）。</summary>
public sealed class SsifBuildResult
{
    /// <summary>原 SSIF 记录数。</summary>
    public long SourcePackets;

    /// <summary>输出 SSIF 记录数（= base 视图包数 + dependent 视图包数）。</summary>
    public long Packets;

    /// <summary>输出里的 base 视图包数（= 新 base m2ts 的包数，逐包原样搬运，含 ATS）。</summary>
    public long BasePackets;

    /// <summary>输出里的 dependent 视图包数（= 原 SSIF 的 dep 包数，逐包原样搬运，含 ATS）。</summary>
    public long DepPackets;

    public int BaseBlocks;
    public int DepBlocks;

    /// <summary>输出 base / dep 块的最大包数（观察值，用于核对是否维持在 6144 字节单位节奏内）。</summary>
    public long BaseBlockMaxPackets;
    public long DepBlockMaxPackets;

    /// <summary>原盘 base / dep 块的最大包数（按原 SSIF 的块表）。</summary>
    public long OrigBaseBlockMaxPackets;
    public long OrigDepBlockMaxPackets;

    /// <summary>PID 角色判定依据（PMT 解析结果 / 兜底扫描结果）。</summary>
    public string Roles = "";

    /// <summary>不阻断流程的告警（结构调整、块长非 6144 倍数、dep 提取计数不符等）。</summary>
    public List<string> Warnings = new();

    /// <summary>
    /// 输出 SSIF 的实际交织块表（按文件顺序；Dep=true 为 dependent 视图块，Len=块内记录数）。
    /// 供 3D CLPI 的 Extent_Start_Point 换算（<see cref="Clpi3d.ExtentsFromBlocks"/>）使用。
    /// </summary>
    public List<(bool Dep, long Len)> Blocks = new();

    /// <summary>一句话摘要（写进报告）。</summary>
    public string Summary = "";
}

/// <summary>SSIF 交织结构：块表（按文件顺序的 base / dep 块及块内包数）+ 两视图包数。</summary>
public sealed class SsifLayout
{
    /// <summary>按文件顺序排列的交织块；Dep=true 表示 dependent 视图块，Len = 块内记录数。</summary>
    public List<(bool Dep, long Len)> Blocks = new();

    public long TotalPackets;
    public long BasePackets;
    public long DepPackets;

    /// <summary>Analyze 实际写出的 dep 包数（应等于 DepPackets）。</summary>
    public long DepExtracted;

    /// <summary>base / dep 块是否严格交替。</summary>
    public bool AlternationOk = true;

    /// <summary>长度不是 32 条记录（6144 字节）整数倍的块数。</summary>
    public int Mod32Violations;

    /// <summary>最后一个块之外，长度不是 32 条记录整数倍的块数。最后一个块天然可能不齐：
    /// 注入后 base m2ts 的包数不一定恰好是 32 的倍数，SSIF 末尾的最后一个 extent 可以是部分交织单位。</summary>
    public int Mod32ViolationsNonTail;

    /// <summary>PID 角色判定依据。</summary>
    public string Roles = "";

    public List<string> Warnings = new();

    public int BaseBlocks => Blocks.Count(b => !b.Dep);
    public int DepBlocks => Blocks.Count(b => b.Dep);

    public long BaseBlockMaxPackets => Blocks.Where(b => !b.Dep).Select(b => b.Len).DefaultIfEmpty(0).Max();
    public long DepBlockMaxPackets => Blocks.Where(b => b.Dep).Select(b => b.Len).DefaultIfEmpty(0).Max();
}

/// <summary>
/// SSIF（3D 叠层）重新交织：不用"在 SSIF 上原地插包"的方式注入，而是
/// <list type="number">
/// <item>2D 路径继续由 <see cref="M2tsSplicer"/> 往 base m2ts 注入（ATS 是单一连续时间轴，已有逻辑正确）；</item>
/// <item>从原 SSIF 里分离出 dependent 视图的包序列（PID 归类 + 视频切点定块边界，dep 包原样保留、含 ATS）；</item>
/// <item>按原 SSIF 的块结构（每块都是 6144 字节 = 32 条记录的整数倍）把"新 base 流"与"原 dep 流"重新装块：
///       base 包的 ATS 用新 m2ts 的、dep 包的 ATS 用原 SSIF 的，各自保留自己的时间轴，<b>不做任何 +1 钳位</b>。</item>
/// </list>
/// 这样 SSIF 的 base 视图与 m2ts 逐包（含 ATS）一致、dep 视图与原 SSIF 逐包一致，
/// 只有"包的排列顺序"可能因注入新增的字幕包而变化。
/// <para>
/// 关键实测（见 docs/ssif-validation.md）：零售 3D 盘的 SSIF 是"两路源流按 6144 字节为单位的块交替拼接"，
/// 每个块原样取自对应 m2ts 的一段连续记录；因此"按原块表重新装块"对未注入的原盘可以逐字节复现原 SSIF
/// （--selftest 的 SSIF 用例与 --ssifrebuild 回归都以此为准）。
/// </para>
/// </summary>
public static class SsifRebuilder
{
    /// <summary>SSIF / m2ts 记录长度：4 字节 ATS + 188 字节 TS。</summary>
    public const int RecordSize = 192;

    /// <summary>3D 交织单位：6144 字节 = 32 条 192 字节记录。</summary>
    public const int InterleaveUnit = 6144;

    /// <summary>每个交织单位包含的记录数。</summary>
    public const int RecordsPerUnit = InterleaveUnit / RecordSize;

    // ================= 公共入口 =================

    /// <summary>
    /// 分析一个 SSIF 的交织结构；<paramref name="depOutPath"/> 不为空时把 dependent 视图的包（192 字节/条，
    /// 含原 ATS）按文件顺序写到该文件。
    /// </summary>
    public static SsifLayout Analyze(string ssifPath, string? depOutPath, Action<string>? log = null)
    {
        if (!File.Exists(ssifPath)) throw new FileNotFoundException("找不到 SSIF 文件", ssifPath);
        long len = new FileInfo(ssifPath).Length;
        if (len % RecordSize != 0)
            throw new InvalidDataException($"SSIF 长度 {len:N0} 不是 {RecordSize} 的整数倍：{ssifPath}");

        var logSink = log ?? (_ => { });
        var roles = DetectRoles(ssifPath, null, logSink);
        var layout = AnalyzeCore(ssifPath, roles, depOutPath, logSink);
        layout.Roles = roles.Text;
        return layout;
    }

    /// <summary>
    /// 用"新的 base m2ts" + "原 SSIF 的 dependent 部分"重新交织生成 SSIF。
    /// </summary>
    /// <param name="newBaseM2ts">注入后的 base m2ts（2D 正片；其包序列与 ATS 原样进入新 SSIF 的 base 视图）</param>
    /// <param name="originalSsif">原始 SSIF（只读；dependent 视图与交织块结构都从它提取）</param>
    /// <param name="dstSsif">输出 SSIF（调用方应传入临时文件，写完再覆盖正式文件）</param>
    /// <param name="log">日志回调（可为 null）</param>
    public static SsifBuildResult Rebuild(string newBaseM2ts, string originalSsif, string dstSsif,
                                          Action<string>? log = null)
    {
        if (!File.Exists(newBaseM2ts)) throw new FileNotFoundException("找不到新的 base m2ts", newBaseM2ts);
        if (!File.Exists(originalSsif)) throw new FileNotFoundException("找不到原 SSIF", originalSsif);

        var logSink = log ?? (_ => { });
        var r = new SsifBuildResult { SourcePackets = new FileInfo(originalSsif).Length / RecordSize };
        long newBaseCount = new FileInfo(newBaseM2ts).Length / RecordSize;
        if (new FileInfo(newBaseM2ts).Length % RecordSize != 0)
            throw new InvalidDataException($"base m2ts 长度不是 {RecordSize} 的整数倍：{newBaseM2ts}");

        string depTmp = dstSsif + ".dep.tmp";
        try
        {
            // ---- 1. 分析原 SSIF：块表 + dep 视图提取 ----
            var roles = DetectRoles(originalSsif, newBaseM2ts, logSink);
            r.Roles = roles.Text;
            logSink($"[SSIF] PID 角色：{roles.Text}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var layout = AnalyzeCore(originalSsif, roles, depTmp, logSink);
            logSink($"[SSIF] 原盘结构：{layout.Blocks.Count:N0} 块（base {layout.BaseBlocks:N0} / dep {layout.DepBlocks:N0}），"
                    + $"base {layout.BasePackets:N0} 包 + dep {layout.DepPackets:N0} 包 = {layout.TotalPackets:N0} 包"
                    + $"（{sw.Elapsed.TotalSeconds:F1}s）");
            foreach (var w in layout.Warnings) r.Warnings.Add(w);
            if (layout.Blocks.Count == 0)
                throw new InvalidDataException("原 SSIF 里没有识别出交织块（不是 3D 叠层结构？）");
            if (layout.DepBlocks == 0 || layout.DepPackets == 0)
                throw new InvalidDataException("原 SSIF 里没有 dependent 视图的包（不是 3D 叠层结构？）");
            if (layout.DepExtracted != layout.DepPackets)
                throw new InvalidDataException($"dependent 视图提取不完整：{layout.DepExtracted:N0} / {layout.DepPackets:N0} 包");

            r.BaseBlocks = layout.BaseBlocks;
            r.DepBlocks = layout.DepBlocks;
            r.DepPackets = layout.DepPackets;
            r.BasePackets = newBaseCount;
            r.OrigBaseBlockMaxPackets = layout.BaseBlockMaxPackets;
            r.OrigDepBlockMaxPackets = layout.DepBlockMaxPackets;

            // ---- 2. 按原块表重新装块：base 用新 m2ts，dep 用原 dep 流 ----
            var targets = ComputeBaseTargets(layout, newBaseCount, r.Warnings);
            sw.Restart();
            WriteRebuilt(newBaseM2ts, depTmp, layout, targets, dstSsif, r);
            logSink($"[SSIF] 重新交织完成：{r.Packets:N0} 包 = base {r.BasePackets:N0} + dep {r.DepPackets:N0}，"
                    + $"块 base {r.BaseBlocks:N0} / dep {r.DepBlocks:N0}（{sw.Elapsed.TotalSeconds:F1}s）");

            // ---- 3. 输出侧自检：包数账目 + 块结构 ----
            // 输出的 base PMT 已包含新增字幕 PID，重新判定角色再分析（否则新增 PID 会被当成"视图无关"系统包）
            var outRoles = DetectRoles(dstSsif, newBaseM2ts, logSink);
            var outLayout = AnalyzeCore(dstSsif, outRoles, null, null);
            if (outLayout.TotalPackets != r.Packets)
                throw new InvalidDataException($"输出 SSIF 记录数 {outLayout.TotalPackets:N0} ≠ 期望 {r.Packets:N0}");
            if (!outLayout.AlternationOk)
                r.Warnings.Add("输出 SSIF 的 base / dep 块没有严格交替");
            if (outLayout.Mod32ViolationsNonTail > 0)
                r.Warnings.Add($"输出 SSIF 有 {outLayout.Mod32ViolationsNonTail} 个块不是 6144 字节的整数倍");
            if (outLayout.DepBlocks != layout.DepBlocks || outLayout.DepPackets != layout.DepPackets)
                r.Warnings.Add($"输出 dep 块结构与原盘不同：块 {outLayout.DepBlocks:N0} vs {layout.DepBlocks:N0}，"
                             + $"包 {outLayout.DepPackets:N0} vs {layout.DepPackets:N0}");
            r.BaseBlockMaxPackets = outLayout.BaseBlockMaxPackets;
            r.DepBlockMaxPackets = outLayout.DepBlockMaxPackets;
            r.Blocks = new List<(bool Dep, long Len)>(outLayout.Blocks);

            r.Summary = $"{r.Packets:N0} 包 = base {r.BasePackets:N0}（{r.BaseBlocks:N0} 块，块最大 {r.BaseBlockMaxPackets:N0} 包）"
                      + $" + dep {r.DepPackets:N0}（{r.DepBlocks:N0} 块，块最大 {r.DepBlockMaxPackets:N0} 包）";
            if (outLayout.Mod32Violations > 0 && outLayout.Mod32ViolationsNonTail == 0)
                r.Summary += $"；末块 {outLayout.Blocks[^1].Len % RecordsPerUnit} 条记录余量（新 base m2ts 包数非 32 倍数，尾部 extent 允许不齐）";
            return r;
        }
        catch
        {
            try { if (File.Exists(dstSsif)) File.Delete(dstSsif); } catch { }
            throw;
        }
        finally
        {
            try { if (File.Exists(depTmp)) File.Delete(depTmp); } catch { }
        }
    }

    // ================= PID 角色 =================

    /// <summary>PID 角色表：0 = 视图无关（系统包，按所在块归属），1 = base 视图，2 = dependent 视图。</summary>
    private sealed class Roles
    {
        public readonly byte[] Map = new byte[8192];    // PID 最大 0x1FFF，13 位
        public string Text = "";
    }

    /// <summary>
    /// 判定哪些 PID 属于 base / dependent 视图。首选"解析 SSIF 里的两种 PMT"：
    /// dependent 视图的 PMT 只有 1 条 stream_type=0x20（MVC dependent video）的流，
    /// base 视图的 PMT 是剩下的那个（含主视频 / 音轨 / 字幕）。
    /// 解析不到时退回"base m2ts 里出现过的 PID 属 base，只在 SSIF 里出现的视频 PID 属 dep"。
    /// </summary>
    private static Roles DetectRoles(string ssifPath, string? baseM2tsPath, Action<string> log)
    {
        var roles = new Roles();
        var variants = new List<(string Sig, int Count, byte[] Sec, int Pid)>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        // PMT/PAT 每 ~0.1s 重复一次，扫前 200 MB 足够覆盖两种 PMT（诊断信息也够用）
        using (var reader = new RecReader(ssifPath))
        {
            long scanned = 0;
            while (reader.Peek(out var rec) && scanned < 200L * 1024 * 1024)
            {
                if (TryReadPmt(rec, out var sec))
                {
                    string sig = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(sec));
                    int pid = PidOf(rec);
                    if (!seen.TryGetValue(sig, out int count))
                    {
                        seen[sig] = 0;
                        variants.Add((sig, 0, sec, pid));
                        count = 0;
                    }
                    seen[sig] = count + 1;
                    int idx = variants.FindIndex(v => v.Sig == sig);
                    var v = variants[idx];
                    variants[idx] = (sig, seen[sig], v.Sec, pid);
                }
                reader.Advance();
                scanned += RecordSize;
            }
        }

        // dependent PMT：只有 1 条 stream_type=0x20（MVC dependent video）的流。
        // 其余 PMT 都是 base 视图的（同一张盘可能因为分支/版本有不止一种 base PMT，取并集更稳）。
        var depPmts = new List<byte[]>();
        var basePmts = new List<byte[]>();
        foreach (var v in variants)
        {
            var streams = ParseStreamStreams(v.Sec);
            if (streams.Count == 1 && streams[0].Type == 0x20) depPmts.Add(v.Sec);
            else basePmts.Add(v.Sec);
        }

        var basePids = new HashSet<int>();
        var depPids = new HashSet<int>();
        string how;
        foreach (var sec in basePmts) foreach (var s in ParseStreamStreams(sec)) basePids.Add(s.Pid);
        foreach (var sec in depPmts) foreach (var s in ParseStreamStreams(sec)) depPids.Add(s.Pid);
        if (basePids.Count > 0 && depPids.Count > 0)
        {
            how = "PMT 解析";
        }
        else
        {
            // 兜底：base m2ts 里出现过的 PID 属 base；只在 SSIF 里出现的视频 PID 属 dep
            basePids.Clear();
            depPids.Clear();
            if (baseM2tsPath != null && File.Exists(baseM2tsPath))
                foreach (var p in ScanPids(baseM2tsPath, 200L * 1024 * 1024)) basePids.Add(p);
            foreach (var p in ScanPids(ssifPath, 200L * 1024 * 1024))
                if (!basePids.Contains(p) && p >= 0x1010 && p <= 0x101F && Array.IndexOf(SystemPids, p) < 0)
                    depPids.Add(p);
            how = "PID 扫描兜底";
            log($"[SSIF] ⚠ 未能解析出两种 PMT，按 {how} 判定 PID 角色");
        }
        if (basePids.Count == 0)
            throw new InvalidDataException("判定不出 base 视图的 PID（原 SSIF 可能不是 3D 叠层）");
        if (depPids.Count == 0)
            throw new InvalidDataException("判定不出 dependent 视图的 PID（原 SSIF 可能不是 3D 叠层）");

        foreach (var p in basePids) if (p >= 0 && p < roles.Map.Length) roles.Map[p] = 1;
        foreach (var p in depPids) if (p >= 0 && p < roles.Map.Length) roles.Map[p] = 2;
        foreach (var p in SystemPids) if (p < roles.Map.Length) roles.Map[p] = 0;
        // 两种 PMT 自己的 PID 也是"两路各一份"，按所在块归属
        foreach (var v in variants) if (v.Pid >= 0 && v.Pid < roles.Map.Length) roles.Map[v.Pid] = 0;
        // PCR PID 同样两路各一份（除非它本身是某一路的流 PID）
        foreach (var sec in basePmts.Concat(depPmts))
        {
            int pcr = ((sec[8] & 0x1F) << 8) | sec[9];
            if (pcr < roles.Map.Length && !basePids.Contains(pcr) && !depPids.Contains(pcr)) roles.Map[pcr] = 0;
        }

        roles.Text = $"{how}：base=[{string.Join(",", basePids.OrderBy(x => x).Select(x => $"0x{x:X4}"))}]"
                   + $" dep=[{string.Join(",", depPids.OrderBy(x => x).Select(x => $"0x{x:X4}"))}]";
        return roles;
    }

    /// <summary>视图无关的 BDAV 系统 PID：PAT / 0x001F / PMT / PCR / 空包（两路各带一份，按位置归属）。</summary>
    private static readonly ushort[] SystemPids = { 0x0000, 0x001F, 0x0100, 0x1001, 0x1FFF };

    private static HashSet<int> ScanPids(string path, long maxBytes)
    {
        var set = new HashSet<int>();
        using var reader = new RecReader(path);
        long scanned = 0;
        while (reader.Peek(out var rec) && scanned < maxBytes)
        {
            set.Add(PidOf(rec));
            reader.Advance();
            scanned += RecordSize;
        }
        return set;
    }

    /// <summary>读 PMT 段（table_id=0x02）：跳过 pointer_field；一包放不下时放弃（正常 PMT 一定放得下）。</summary>
    private static bool TryReadPmt(ReadOnlySpan<byte> rec, out byte[] section)
    {
        section = Array.Empty<byte>();
        if ((rec[5] & 0x40) == 0) return false;                       // payload_unit_start_indicator
        int payload = PayloadOffset(rec);
        if (payload < 0 || payload + 4 >= RecordSize) return false;
        int ptr = rec[payload];                                        // pointer_field
        int sec = payload + 1 + ptr;
        if (sec + 3 > RecordSize || rec[sec] != 0x02) return false;    // table_id = 0x02
        int secLen = ((rec[sec + 1] & 0x0F) << 8) | rec[sec + 2];
        if (sec + 3 + secLen > RecordSize) return false;
        section = rec.Slice(sec, 3 + secLen).ToArray();
        return true;
    }

    /// <summary>解析 PMT 的流表（stream_type + elementary_PID）。</summary>
    private static List<(byte Type, int Pid)> ParseStreamStreams(byte[] sec)
    {
        var list = new List<(byte, int)>();
        if (sec.Length < 16) return list;
        int programInfoLen = ((sec[10] & 0x0F) << 8) | sec[11];
        int p = 12 + programInfoLen;
        while (p + 5 <= sec.Length - 4)
        {
            byte type = sec[p];
            int pid = ((sec[p + 1] & 0x1F) << 8) | sec[p + 2];
            int esLen = ((sec[p + 3] & 0x0F) << 8) | sec[p + 4];
            list.Add((type, pid));
            p += 5 + esLen;
        }
        return list;
    }

    // ================= 分析（块表 + dep 提取） =================

    /// <summary>
    /// 顺序扫一遍 SSIF：按"视频/流 PID 切点"推出交织块边界（块起点必须是 32 条记录的整数倍），
    /// 同时把 dependent 视图的包按原顺序写到 <paramref name="depOutPath"/>。
    /// 系统 PID 的两份包（PAT/PMT/0x001F/0x1001/0x1FFF）出现时不立刻定界，先压进 pending，
    /// 等下一个"确定属于某视图"的包出现时再用 ATS 连续性+块对齐定界（实测原盘窗口通常为 0）。
    /// </summary>
    private static SsifLayout AnalyzeCore(string ssifPath, Roles roles, string? depOutPath, Action<string>? log)
    {
        var layout = new SsifLayout();
        using var reader = new RecReader(ssifPath);
        using var depWriter = depOutPath != null ? new RecWriter(depOutPath) : null;
        var pending = new List<(long Index, byte[] Rec)>();       // 视图未定的系统包（一般 0~2 个）
        int curSide = 0;                                           // 0 = 尚未确定，1 = base，2 = dep
        long curStart = 0;
        long lastDefIndex = -1;
        long lastDefAts = 0;
        long total = 0;
        long nextLog = 4L * 1024 * 1024 * 1024 / RecordSize;       // 每 4 GB 打一行进度

        while (reader.Peek(out var rec))
        {
            int pid = PidOf(rec);
            long ats = AtsOf(rec);
            int side = pid < roles.Map.Length ? roles.Map[pid] : 0;
            long index = reader.Index;

            if (side == 0)
            {
                pending.Add((index, rec.ToArray()));
            }
            else if (curSide == 0)
            {
                // 文件头部的系统包属于"第一个视图块"（块起点=0）
                curSide = side;
                curStart = 0;
                lastDefIndex = index;
                lastDefAts = ats;
                FlushPending(pending, curSide, depWriter, layout);
                WriteDep(rec, curSide, depWriter, layout);
            }
            else if (side == curSide)
            {
                lastDefIndex = index;
                lastDefAts = ats;
                FlushPending(pending, curSide, depWriter, layout);
                WriteDep(rec, curSide, depWriter, layout);
            }
            else
            {
                // 视图切换：块边界 = (lastDefIndex, index] 区间里唯一的 32 倍数
                long bound = ResolveBoundary(lastDefIndex, index, pending, lastDefAts, ats);
                layout.Blocks.Add((curSide == 2, bound - curStart));
                curStart = bound;
                curSide = side;
                lastDefIndex = index;
                lastDefAts = ats;
                int oldSide = curSide == 2 ? 1 : 2;
                foreach (var p in pending)
                {
                    int pSide = p.Index < bound ? oldSide : curSide;
                    if (pSide == 2 && depWriter != null) { depWriter.Write(p.Rec); layout.DepExtracted++; }
                }
                pending.Clear();
                WriteDep(rec, curSide, depWriter, layout);
            }

            total = index + 1;
            reader.Advance();
            if (log != null && total >= nextLog)
            {
                nextLog += 4L * 1024 * 1024 * 1024 / RecordSize;
                log($"[SSIF] 分析进度：{total:N0} 包 / {layout.Blocks.Count:N0} 块");
            }
        }

        if (curSide != 0)
        {
            FlushPending(pending, curSide, depWriter, layout);
            layout.Blocks.Add((curSide == 2, total - curStart));
        }
        layout.TotalPackets = total;

        // ---- 结构自检 ----
        long sum = 0;
        for (int i = 0; i < layout.Blocks.Count; i++)
        {
            var b = layout.Blocks[i];
            sum += b.Len;
            if (b.Len % RecordsPerUnit != 0)
            {
                layout.Mod32Violations++;
                if (i != layout.Blocks.Count - 1) layout.Mod32ViolationsNonTail++;
            }
            if (i > 0 && layout.Blocks[i - 1].Dep == b.Dep) layout.AlternationOk = false;
            if (b.Dep) layout.DepPackets += b.Len; else layout.BasePackets += b.Len;
        }
        if (sum != total) layout.Warnings.Add($"块长合计 {sum:N0} ≠ 记录总数 {total:N0}");
        if (layout.Mod32ViolationsNonTail > 0)
            layout.Warnings.Add($"{layout.Mod32ViolationsNonTail} 个块的长度不是 6144 字节（{RecordsPerUnit} 条记录）的整数倍");
        if (!layout.AlternationOk) layout.Warnings.Add("base / dep 块没有严格交替");
        if (depOutPath != null && layout.DepExtracted != layout.DepPackets)
            layout.Warnings.Add($"dep 提取 {layout.DepExtracted:N0} ≠ dep 块合计 {layout.DepPackets:N0}");
        return layout;
    }

    private static void FlushPending(List<(long Index, byte[] Rec)> pending, int side, RecWriter? depWriter, SsifLayout layout)
    {
        if (pending.Count == 0) return;
        if (side == 2 && depWriter != null)
            foreach (var p in pending) { depWriter.Write(p.Rec); layout.DepExtracted++; }
        pending.Clear();
    }

    private static void WriteDep(ReadOnlySpan<byte> rec, int side, RecWriter? depWriter, SsifLayout layout)
    {
        if (side == 2 && depWriter != null) { depWriter.Write(rec); layout.DepExtracted++; }
    }

    /// <summary>
    /// 定块边界：块起点必须是 32 条记录的整数倍（6144 字节）。候选区间 (lastDef, firstNew] 通常只有一个倍数；
    /// 出现多个（边界处夹着系统包）时按"同一视图内 ATS 必须单调递增且间隔合理"给候选打分，取最优。
    /// </summary>
    private static long ResolveBoundary(long lastDef, long firstNew, List<(long Index, byte[] Rec)> pending,
                                        long lastAts, long newAts)
    {
        long lo = lastDef + 1, hi = firstNew;
        long first = (lo + RecordsPerUnit - 1) / RecordsPerUnit * RecordsPerUnit;
        if (first > hi) return firstNew;                    // 没有对齐候选：保持现状并让结构自检报出来

        long best = first;
        int bestScore = int.MaxValue;
        for (long b = first; b <= hi; b += RecordsPerUnit)
        {
            int score = 0;
            long prev = lastAts;
            foreach (var p in pending)
            {
                if (p.Index >= b) break;
                long a = AtsOf(p.Rec);
                long d = (a - prev) & 0x3FFFFFFFL;
                if (d == 0 || d > 20_000_000) score++;
                prev = a;
            }
            prev = -1;
            foreach (var p in pending)
            {
                if (p.Index < b) continue;
                long a = AtsOf(p.Rec);
                if (prev >= 0)
                {
                    long d = (a - prev) & 0x3FFFFFFFL;
                    if (d == 0 || d > 20_000_000) score++;
                }
                prev = a;
            }
            if (prev >= 0)
            {
                long d = (newAts - prev) & 0x3FFFFFFFL;
                if (d == 0 || d > 20_000_000) score++;
            }
            if (score < bestScore) { bestScore = score; best = b; }
            if (score == 0) return b;
        }
        return best;
    }

    // ================= 重装块 =================

    /// <summary>
    /// 计算每个 base 块结束时的"新 base m2ts 累计包数"。原盘未注入时（包数相同）直接沿用原块表，
    /// 保证逐字节复现；注入后按包数比例缩放（新增字幕包均匀分布在整个时间轴上），
    /// 并圆整到 32 条记录，维持 6144 字节的块对齐。
    /// </summary>
    private static long[] ComputeBaseTargets(SsifLayout layout, long newBaseCount, List<string> warnings)
    {
        int n = layout.Blocks.Count;
        var targets = new long[n];
        long cum = 0;
        long origBase = layout.BasePackets;
        int lastBaseBlock = -1;
        bool sameSize = origBase == newBaseCount;
        for (int i = 0; i < n; i++)
        {
            var blk = layout.Blocks[i];
            if (blk.Dep) { targets[i] = -1; continue; }
            cum += blk.Len;
            // 未注入（包数相同）时直接沿用原块表 → 逐字节复现原 SSIF；
            // 注入后按包数比例缩放（新增包沿整个时间轴均匀分布），并圆整到 32 条记录维持 6144 字节块对齐。
            // 用整数运算避免 double 精度（cum × 新包数 可达 1e16 级）。
            targets[i] = sameSize
                ? cum
                : (cum * newBaseCount / origBase) / RecordsPerUnit * RecordsPerUnit;
            lastBaseBlock = i;
        }

        // 保证每个 base 块至少 1 个交织单位、累计包数严格递增且不超过新 m2ts 包数
        long prev = 0;
        foreach (int i in Enumerable.Range(0, n).Where(i => !layout.Blocks[i].Dep))
        {
            long t = targets[i];
            if (t < prev + RecordsPerUnit) t = prev + RecordsPerUnit;
            if (t > newBaseCount) t = newBaseCount;
            targets[i] = t;
            prev = t;
        }
        if (lastBaseBlock >= 0)
        {
            if (targets[lastBaseBlock] > newBaseCount)
                warnings.Add($"最后一个 base 块目标 {targets[lastBaseBlock]:N0} 超过新 m2ts 包数 {newBaseCount:N0}，已按包数收口");
            targets[lastBaseBlock] = newBaseCount;
        }
        else
        {
            throw new InvalidDataException("原 SSIF 里没有 base 块，无法重建");
        }
        return targets;
    }

    /// <summary>按块表把"新 base 流"和"原 dep 流"写成交织 SSIF。</summary>
    private static void WriteRebuilt(string newBaseM2ts, string depPath, SsifLayout layout, long[] targets,
                                     string dstSsif, SsifBuildResult r)
    {
        using var writer = new RecWriter(dstSsif);
        using var baseReader = new RecReader(newBaseM2ts);
        using var depReader = new RecReader(depPath);

        long prevBase = 0;
        for (int i = 0; i < layout.Blocks.Count; i++)
        {
            var blk = layout.Blocks[i];
            if (blk.Dep)
            {
                for (long k = 0; k < blk.Len; k++)
                {
                    if (!depReader.Peek(out var rec))
                        throw new InvalidDataException("dependent 临时文件提前结束（原 SSIF 分析不完整）");
                    writer.Write(rec);
                    depReader.Advance();
                }
            }
            else
            {
                long count = targets[i] - prevBase;
                if (count <= 0)
                {
                    r.Warnings.Add($"第 {i + 1} 个 base 块长度为 {count:N0}（新 m2ts 太短，块结构被压缩）");
                    prevBase = targets[i];
                    continue;
                }
                prevBase = targets[i];
                for (long k = 0; k < count; k++)
                {
                    if (!baseReader.Peek(out var rec))
                        throw new InvalidDataException("新 base m2ts 提前结束（包数少于块表要求）");
                    writer.Write(rec);
                    baseReader.Advance();
                }
            }
        }

        // 若 base 流还有剩余（只可能出现在块表被压缩的极端情况），追加到文件末尾并告警
        long extra = 0;
        while (baseReader.Peek(out var rec)) { writer.Write(rec); baseReader.Advance(); extra++; }
        if (extra > 0) r.Warnings.Add($"base m2ts 剩余 {extra:N0} 包追加在输出文件末尾");

        r.BasePackets = targets.Length > 0 ? prevBase + extra : extra;
        r.Packets = r.BasePackets + layout.DepPackets;
    }

    // ================= 记录级 IO =================

    private static int PidOf(ReadOnlySpan<byte> rec) => ((rec[5] & 0x1F) << 8) | rec[6];

    private static long AtsOf(ReadOnlySpan<byte> rec)
        => ((long)(rec[0] & 0x3F) << 24) | ((long)rec[1] << 16) | ((long)rec[2] << 8) | rec[3];

    /// <summary>TS 负载起点（rec 内偏移）；无负载返回 -1。rec[4]=0x47，rec[5..7]=TS b1..b3，rec[8]=b4。</summary>
    private static int PayloadOffset(ReadOnlySpan<byte> rec)
    {
        int afc = (rec[7] >> 4) & 3;
        if (afc == 0 || afc == 2) return -1;
        if (afc == 1) return 8;
        return 8 + 1 + rec[8];
    }

    /// <summary>192 字节记录顺序读取器（大缓冲，顺序扫描）。</summary>
    private sealed class RecReader : IDisposable
    {
        private readonly FileStream _fs;
        private readonly byte[] _buf = new byte[RecordSize * 32768];
        private int _len, _pos;

        public long Index { get; private set; }

        public RecReader(string path)
            => _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);

        public bool Peek(out ReadOnlySpan<byte> rec)
        {
            while (_pos + RecordSize > _len)
            {
                int rem = _len - _pos;
                if (rem > 0 && _pos > 0) Buffer.BlockCopy(_buf, _pos, _buf, 0, rem);
                _pos = 0;
                _len = rem;
                int read = _fs.Read(_buf, _len, _buf.Length - _len);
                if (read <= 0) { rec = default; return false; }
                _len += read;
                if (_len < RecordSize) { rec = default; return false; }
            }
            rec = new ReadOnlySpan<byte>(_buf, _pos, RecordSize);
            return true;
        }

        public void Advance() { _pos += RecordSize; Index++; }

        public void Dispose() => _fs.Dispose();
    }

    /// <summary>192 字节记录顺序写入器（大缓冲）。</summary>
    private sealed class RecWriter : IDisposable
    {
        private readonly FileStream _fs;
        private readonly byte[] _buf = new byte[RecordSize * 32768];
        private int _len;

        public RecWriter(string path)
            => _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan);

        public void Write(ReadOnlySpan<byte> rec)
        {
            if (_len + RecordSize > _buf.Length) Drain();
            rec.CopyTo(_buf.AsSpan(_len));
            _len += RecordSize;
        }

        private void Drain()
        {
            if (_len <= 0) return;
            _fs.Write(_buf, 0, _len);
            _len = 0;
        }

        public void Dispose() { Drain(); _fs.Dispose(); }
    }
}
