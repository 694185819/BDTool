using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// SSIF（3D 叠层）结构校验（P9.4）：
///   · base 路径（主视频 / 主音轨 / 字幕）的包序列必须与对应 m2ts 一致——逐包比较 188 字节 TS 包（去掉 4 字节 ATS）；
///   · 同一 PID 的 ATS 必须保留真实的到达间隔：base 路径的 ATS 间隔均值应是源流正常量级（几百~几万 tick），
///     若被改写成“相邻记录 +1”的伪递增序列（均值个位数、≤16 tick 占比接近 100%），说明 ATS 时间轴已被破坏；
///   · 交织节奏：base / dependent 逻辑块必须交替；块大小与本盘常见值对比，超出 tsMuxer 参考上限时单独提示。
/// 系统 PID（PAT/PMT/0x001F/0x1001/0x1FFF）在 3D 叠层里 base / dependent 各带一份，只比包数。
/// ATS 是否与 m2ts 逐包相同单独列出：零售盘常见做法是 SSIF 重新生成 ATS（单一时间轴），此时"与 m2ts 不同"本身不算错。
/// <para>
/// 传入 <c>originalSsifPath</c> 时额外比对 <b>dependent 视图</b>：分别从原 SSIF 与新 SSIF 里提取 dep 包序列
/// （按 PID 角色 + 视频切点定块，见 <see cref="SsifRebuilder"/>），要求块长序列与逐包（含 ATS）100% 一致。
/// 这是"重新交织"方案（--inject3d 的 3D 路径）最强的验收判据：base 视图只允许出现新增字幕包，dep 视图必须原样保留。
/// </para>
/// </summary>
public static class SsifCheck
{
    private const int RecordSize = 192;

    /// <summary>3D 交织的字节单位：6144 字节 = 32 条 192 字节记录。</summary>
    private const int InterleaveByteUnit = 6144;

    /// <summary>tsMuxer 源码里的两档交织块参考上限：MAIN = 6144×3168 字节（101,376 包）、SUB = 6144×1312 字节（41,984 包）。</summary>
    public const int MainInterleaveBlocksize = InterleaveByteUnit * 3168;
    public const int SubInterleaveBlocksize = InterleaveByteUnit * 1312;

    /// <summary>"ATS 间隔异常小"的判定阈值（tick）：正常视频/音频包间隔远大于此值。</summary>
    private const long TinyAtsDelta = 16;

    /// <summary>BDAV 系统 PID：3D 叠层里两路各有一份，不能按顺序与 base m2ts 硬对。</summary>
    private static readonly ushort[] SystemPids = { 0x0000, 0x001F, 0x0100, 0x1001, 0x1FFF };

    /// <summary>校验结论。</summary>
    public sealed class Result
    {
        public bool Ok;
        public string Report = "";
        public string Summary = "";
        public long SsifPackets, M2tsPackets;
        public int BaseBlockCount, DepBlockCount;
        public long BaseBlockMaxPackets, DepBlockMaxPackets;
        public long BaseVideoPackets;
        public bool AtsPlausible;

        /// <summary>base / dep 交织块是否严格交替。</summary>
        public bool AlternationOk;

        /// <summary>是否做了 dependent 视图比对（传了原 SSIF 才有）。</summary>
        public bool DepChecked;

        /// <summary>dependent 视图逐包（192 字节，含 ATS）是否一致。</summary>
        public bool DepSame;

        /// <summary>新 SSIF 的 dep 包数 / 原 SSIF 的 dep 包数。</summary>
        public long DepPackets, OrigDepPackets;

        /// <summary>dep 块长序列是否与原 SSIF 一致。</summary>
        public bool DepBlocksSame;
    }

    // ================= 公共入口 =================

    /// <summary>校验一个 SSIF 与它的 base m2ts。</summary>
    public static Result Run(string ssifPath, string baseM2tsPath,
                             ushort baseVideoPid = 0x1011, ushort depVideoPid = 0x1012,
                             string? originalSsifPath = null)
    {
        if (!File.Exists(ssifPath)) throw new FileNotFoundException("找不到 SSIF 文件", ssifPath);
        if (!File.Exists(baseM2tsPath)) throw new FileNotFoundException("找不到 base m2ts", baseM2tsPath);
        if (!string.IsNullOrWhiteSpace(originalSsifPath) && !File.Exists(originalSsifPath))
            throw new FileNotFoundException("找不到用于对比的原 SSIF", originalSsifPath);

        var r = new Result();
        var sb = new StringBuilder();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 两遍：SSIF 一遍（计数/指纹/ATS 间隔/交织块），m2ts 一遍（计数/指纹）；再对 base view 视频做一遍逐包对拍。
        var ssif = Scan(ssifPath, collectExtents: true, baseVideoPid, depVideoPid);
        var m2ts = Scan(baseM2tsPath, collectExtents: false, baseVideoPid, depVideoPid);
        var video = ComparePidSequence(ssifPath, baseM2tsPath, baseVideoPid);
        r.SsifPackets = ssif.Total;
        r.M2tsPackets = m2ts.Total;
        r.BaseVideoPackets = video.Matched;

        var basePids = m2ts.Pids.Keys.Where(p => !IsSystemPid((ushort)p) && p != depVideoPid).OrderBy(p => p).ToList();
        var onlySsif = ssif.Pids.Keys.Where(p => !m2ts.Pids.ContainsKey(p)).OrderBy(x => x).ToList();

        sb.AppendLine("== SSIF 结构校验 ==");
        sb.AppendLine($"SSIF      : {ssifPath}");
        sb.AppendLine($"base m2ts : {baseM2tsPath}");
        sb.AppendLine($"记录数    : SSIF {ssif.Total:N0} / m2ts {m2ts.Total:N0}"
                    + $"（差 {ssif.Total - m2ts.Total:+#,0;-#,0} 即 dependent view + 其系统包）");
        sb.AppendLine();

        // ---- 1. base 路径各 PID ----
        sb.AppendLine("### 1. base 路径包序列（与 base m2ts 对比）");
        sb.AppendLine();
        sb.AppendLine("判据：同一份 188 字节 TS 包序列必须逐包一致；ATS 间隔均值应是源流正常量级（被改写成 +1 伪递增即为异常）。");
        sb.AppendLine();
        sb.AppendLine("| PID | 类型 | SSIF 包数 | m2ts 包数 | 188 字节序列 | ATS 与 m2ts | ATS 间隔均值 | ≤16 tick 占比 |");
        sb.AppendLine("|---|---|---:|---:|---|---|---:|---:|");
        bool seqOk = true, atsBroken = false;
        foreach (var p in basePids)
        {
            long sc = ssif.Pids.TryGetValue(p, out var a) ? a : 0;
            long mc = m2ts.Pids[p];
            var sh = ssif.Hash[p];
            var mh = m2ts.Hash[p];
            bool payloadSame = sh.PayloadHash == mh.PayloadHash;
            bool atsSame = sh.AtsHash == mh.AtsHash;
            if (p == baseVideoPid) payloadSame = video.PayloadDiff == 0 && video.Matched == mc;
            if (!payloadSame) seqOk = false;
            ssif.DeltaCount.TryGetValue(p, out var dc);
            ssif.DeltaSum.TryGetValue(p, out var ds);
            ssif.TinyCount.TryGetValue(p, out var tiny);
            double mean = dc > 0 ? ds / (double)dc : 0;
            double tinyRatio = dc > 0 ? tiny / (double)dc : 0;
            bool plausible = mean > TinyAtsDelta * 2 && tinyRatio < 0.01;
            if (!plausible) atsBroken = true;
            sb.AppendLine($"| 0x{p:X4} | {KindOf((ushort)p)} | {sc:N0} | {mc:N0} | {(payloadSame ? "✓ 逐包一致" : "✗ 不一致")} | "
                        + $"{(atsSame ? "相同" : "不同")} | {(dc > 0 ? mean.ToString("F0") : "-")} | {(dc > 0 ? tinyRatio * 100 : 0):F2}% |");
        }
        sb.AppendLine();
        sb.AppendLine($"- base view 视频 0x{baseVideoPid:X4}：配对 {video.Matched:N0} 包，188 字节相同 {video.PayloadSame:N0} / 不同 {video.PayloadDiff:N0}，"
                    + $"ATS 与 m2ts 相同 {video.AtsSame:N0} / 不同 {video.AtsDiff:N0}");
        if (video.Sample.Count > 0) sb.AppendLine($"- 首个差异：{video.Sample[0]}");
        sb.AppendLine($"- 188 字节序列：{(seqOk ? "全部一致 ✓" : "存在差异 ✗")}；ATS 时间轴：{(atsBroken ? "✗ 被改写成伪递增（间隔异常）" : "✓ 保留真实间隔")}");
        if (onlySsif.Count > 0)
            sb.AppendLine($"- SSIF 独有的 PID（dependent 路径）：{string.Join("、", onlySsif.Select(p => $"0x{p:X4}"))}");
        r.AtsPlausible = !atsBroken;
        sb.AppendLine();

        // ---- 2. 系统 PID ----
        sb.AppendLine("### 2. 系统 PID 包数（base / dependent 各一份，只比包数）");
        sb.AppendLine();
        sb.AppendLine("| PID | SSIF | base m2ts | 差（dependent 份数） |");
        sb.AppendLine("|---|---:|---:|---:|");
        foreach (var pid in SystemPids)
        {
            long s = ssif.Pids.TryGetValue(pid, out var a) ? a : 0;
            long b = m2ts.Pids.TryGetValue(pid, out var c) ? c : 0;
            sb.AppendLine($"| 0x{pid:X4} | {s:N0} | {b:N0} | {s - b:+#,0;-#,0;0} |");
        }
        sb.AppendLine();

        // ---- 3. 交织节奏 ----
        r.BaseBlockCount = ssif.BaseSegs.Count;
        r.DepBlockCount = ssif.DepSegs.Count;
        r.BaseBlockMaxPackets = ssif.BaseSegs.Count > 0 ? ssif.BaseSegs.Max() : 0;
        r.DepBlockMaxPackets = ssif.DepSegs.Count > 0 ? ssif.DepSegs.Max() : 0;
        long mainLimitPkts = MainInterleaveBlocksize / RecordSize;
        long subLimitPkts = SubInterleaveBlocksize / RecordSize;

        sb.AppendLine("### 3. 交织节奏（base / dependent 逻辑块）");
        sb.AppendLine();
        sb.AppendLine("块边界取“视频 PID 切换点”：块 = 上一块最后一个视频包之后 ~ 本块最后一个视频包；块首系统包计入本块。");
        sb.AppendLine();
        sb.AppendLine($"- 逻辑块数：base {r.BaseBlockCount:N0} / dep {r.DepBlockCount:N0}");
        r.AlternationOk = ssif.AlternationOk;
        int baseOver = ssif.BaseSegs.Count(x => x > mainLimitPkts);
        int depOver = ssif.DepSegs.Count(x => x > subLimitPkts);
        AppendBlockStats(sb, "base 块", ssif.BaseSegs, mainLimitPkts, MainInterleaveBlocksize);
        AppendBlockStats(sb, "dep 块", ssif.DepSegs, subLimitPkts, SubInterleaveBlocksize);
        sb.AppendLine($"- 交替性：{(ssif.AlternationOk ? "✓ base / dep 交替出现" : "✗ 出现同类型块相邻（交织被打断）")}");
        sb.AppendLine($"- 参考上限（tsMuxer 常量）：base 多于 {baseOver:N0} 个块超出 {mainLimitPkts:N0} 包、dep 多于 {depOver:N0} 个块超出 {subLimitPkts:N0} 包"
                    + "（该盘原盘本身也可能略超，块大小只作参考，不单独判失败）");
        sb.AppendLine();

        // ---- 4. dependent 视图（传入原 SSIF 时才做） ----
        DepCompare? dep = null;
        if (!string.IsNullOrWhiteSpace(originalSsifPath))
        {
            sb.AppendLine("### 4. dependent 视图（与原 SSIF 逐包对比）");
            sb.AppendLine();
            sb.AppendLine($"原 SSIF   : {originalSsifPath}");
            sb.AppendLine($"新 SSIF   : {ssifPath}");
            sb.AppendLine();
            dep = CompareDependent(ssifPath, originalSsifPath!);
            r.DepChecked = dep.Checked;
            r.DepSame = dep.Same;
            r.DepBlocksSame = dep.BlocksSame;
            r.OrigDepPackets = dep.OrigPackets;
            r.DepPackets = dep.NewPackets;

            if (dep.Error != null)
            {
                sb.AppendLine($"- ⚠ dependent 比对失败：{dep.Error}");
                r.DepSame = false;
            }
            else
            {
                sb.AppendLine($"- dep 包数：原 {dep.OrigPackets:N0} / 新 {dep.NewPackets:N0}");
                sb.AppendLine($"- dep 块结构：{(dep.BlocksSame ? "✓ 块长序列与原盘一致" : "✗ 与原盘不一致")}"
                            + $"（原 {dep.OrigBlocks:N0} 块 / 新 {dep.NewBlocks:N0} 块）");
                if (dep.Same)
                    sb.AppendLine($"- dep 逐包（192 字节，含 ATS）：✓ 100% 一致  SHA256 `{dep.HashNew}`");
                else
                {
                    sb.AppendLine($"- dep 逐包（192 字节，含 ATS）：✗ 不一致"
                                + (dep.FirstDiff >= 0 ? $"，首个差异在 dep 第 {dep.FirstDiff / RecordSize:N0} 包（offset {dep.FirstDiff:N0}）" : ""));
                    sb.AppendLine($"  - 原 SHA256 `{dep.HashOrig}`");
                    sb.AppendLine($"  - 新 SHA256 `{dep.HashNew}`");
                }
            }
            sb.AppendLine();
        }

        // ---- 结论 ----
        bool videoOk = video.PayloadDiff == 0 && video.Matched > 0 && video.Matched == m2ts.Pids[baseVideoPid];
        r.Ok = seqOk && videoOk && r.AtsPlausible && ssif.AlternationOk && (!r.DepChecked || (r.DepSame && r.DepBlocksSame));
        sb.AppendLine("### 结论");
        sb.AppendLine();
        sb.AppendLine($"- base view 包序列：{(seqOk && videoOk ? "✓ 与 base m2ts 一致（188 字节逐包相同）" : "✗ 与 base m2ts 不一致（见上）")}");
        sb.AppendLine($"- ATS 时间轴：{(r.AtsPlausible ? "✓ 保留真实到达间隔" : "✗ 被改写成伪递增（base 路径 ATS 已失去意义）")}");
        sb.AppendLine($"- 交织结构：{(ssif.AlternationOk ? "✓ base / dep 交替正常" : "✗ 交织被打断")}");
        if (r.DepChecked)
            sb.AppendLine($"- dependent 视图：{(r.DepSame && r.DepBlocksSame ? "✓ 与原 SSIF 完全一致（块结构 + 逐包含 ATS）" : "✗ 与原 SSIF 不一致（见 §4）")}");
        sb.AppendLine(r.Ok
            ? "- 判定：SSIF 结构合法"
            : "- 判定：SSIF 结构存在问题（base 路径不一致，或 ATS 时间轴 / 交织结构 / dependent 视图被破坏）");
        sb.AppendLine($"- 耗时 {sw.Elapsed.TotalSeconds:F1}s");

        r.Report = sb.ToString();
        r.Summary = r.Ok ? "结构合法" : "结构有问题";
        return r;
    }

    // ================= dependent 视图比对 =================

    private sealed class DepCompare
    {
        public bool Checked;
        public bool Same;
        public bool BlocksSame;
        public long OrigPackets, NewPackets;
        public int OrigBlocks, NewBlocks;
        public long FirstDiff = -1;
        public string HashOrig = "", HashNew = "";
        public string? Error;
    }

    /// <summary>
    /// 从两个 SSIF 里分别提取 dependent 视图（192 字节记录，含 ATS）再逐包比对。
    /// 提取规则与 --inject3d 的重新交织共用 <see cref="SsifRebuilder.Analyze"/>，避免"自己比自己"。
    /// </summary>
    private static DepCompare CompareDependent(string ssifPath, string originalSsifPath)
    {
        var dc = new DepCompare { Checked = true };
        string dir = Path.Combine(Path.GetTempPath(), "bdtool_ssifdep_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            string origDep = Path.Combine(dir, "orig.dep");
            string newDep = Path.Combine(dir, "new.dep");
            var layOrig = SsifRebuilder.Analyze(originalSsifPath, origDep);
            var layNew = SsifRebuilder.Analyze(ssifPath, newDep);
            dc.OrigPackets = layOrig.DepPackets;
            dc.NewPackets = layNew.DepPackets;
            dc.OrigBlocks = layOrig.DepBlocks;
            dc.NewBlocks = layNew.DepBlocks;
            var origLens = layOrig.Blocks.Where(b => b.Dep).Select(b => b.Len).ToList();
            var newLens = layNew.Blocks.Where(b => b.Dep).Select(b => b.Len).ToList();
            dc.BlocksSame = origLens.SequenceEqual(newLens);
            (dc.Same, dc.HashOrig, dc.HashNew, dc.FirstDiff) = CompareFiles(origDep, newDep);
        }
        catch (Exception ex)
        {
            dc.Error = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        return dc;
    }

    /// <summary>逐字节比较两个文件（同时算 SHA256），返回是否相同、两侧哈希、首个差异偏移。</summary>
    public static (bool Same, string HashA, string HashB, long FirstDiff) CompareFiles(string a, string b)
    {
        const int Chunk = 1 << 20;
        using var fa = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, Chunk, FileOptions.SequentialScan);
        using var fb = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, Chunk, FileOptions.SequentialScan);
        using var shaA = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var shaB = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bufA = new byte[Chunk];
        var bufB = new byte[Chunk];
        long pos = 0, firstDiff = -1;
        while (true)
        {
            int ra = ReadFull(fa, bufA), rb = ReadFull(fb, bufB);
            if (ra == 0 && rb == 0) break;
            shaA.AppendData(bufA, 0, ra);
            shaB.AppendData(bufB, 0, rb);
            int common = Math.Min(ra, rb);
            for (int i = 0; i < common; i++)
                if (bufA[i] != bufB[i] && firstDiff < 0) { firstDiff = pos + i; }
            pos += common;
            if (ra != rb)
            {
                if (firstDiff < 0) firstDiff = pos;
                if (ra > rb) shaA.AppendData(bufA, common, ra - common);
                else shaB.AppendData(bufB, common, rb - common);
                while ((ra = ReadFull(fa, bufA)) > 0) shaA.AppendData(bufA, 0, ra);
                while ((rb = ReadFull(fb, bufB)) > 0) shaB.AppendData(bufB, 0, rb);
                break;
            }
        }
        string ha = Convert.ToHexString(shaA.GetHashAndReset());
        string hb = Convert.ToHexString(shaB.GetHashAndReset());
        bool same = new FileInfo(a).Length == new FileInfo(b).Length && ha == hb;
        return (same, ha, hb, firstDiff);
    }

    private static int ReadFull(FileStream fs, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = fs.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // ================= 内部实现 =================

    private readonly struct SequenceHash
    {
        public readonly ulong PayloadHash;
        public readonly ulong AtsHash;
        public SequenceHash(ulong payload, ulong ats) { PayloadHash = payload; AtsHash = ats; }
    }

    private sealed class ScanResult
    {
        public long Total;
        public readonly Dictionary<int, long> Pids = new();
        public readonly Dictionary<int, SequenceHash> Hash = new();
        public readonly Dictionary<int, long> DeltaCount = new();
        public readonly Dictionary<int, long> DeltaSum = new();
        public readonly Dictionary<int, long> TinyCount = new();
        public readonly List<long> BaseSegs = new();
        public readonly List<long> DepSegs = new();
        public bool AlternationOk = true;
    }

    /// <summary>单次顺序扫：按 PID 统计包数、负载 / ATS 序列指纹、ATS 间隔统计；可选交织块统计。</summary>
    private static ScanResult Scan(string path, bool collectExtents, ushort basePid, ushort depPid)
    {
        var res = new ScanResult();
        var payload = new Dictionary<int, ulong>();
        var ats = new Dictionary<int, ulong>();
        var lastAts = new Dictionary<int, long>();
        var seg = collectExtents ? new ExtentTracker(basePid, depPid) : null;

        using (var r = new RecReader(path))
        {
            while (r.Next(out var rec))
            {
                int pid = PidOf(rec);
                long a = AtsOf(rec);
                res.Pids[pid] = res.Pids.TryGetValue(pid, out var c) ? c + 1 : 1;

                ulong h = payload.TryGetValue(pid, out var hp) ? hp : FnvOffset;
                for (int i = 4; i < RecordSize; i++) { h ^= rec[i]; h *= FnvPrime; }
                payload[pid] = h;

                ulong ha = ats.TryGetValue(pid, out var hb) ? hb : FnvOffset;
                for (int i = 0; i < 4; i++) { ha ^= rec[i]; ha *= FnvPrime; }
                ats[pid] = ha;

                if (lastAts.TryGetValue(pid, out var prev))
                {
                    long d = (a - prev) & 0x3FFFFFFFL;    // 30 位 ATS 回绕
                    res.DeltaCount[pid] = res.DeltaCount.TryGetValue(pid, out var dc) ? dc + 1 : 1;
                    res.DeltaSum[pid] = res.DeltaSum.TryGetValue(pid, out var ds) ? ds + d : d;
                    if (d <= TinyAtsDelta) res.TinyCount[pid] = res.TinyCount.TryGetValue(pid, out var tc) ? tc + 1 : 1;
                }
                lastAts[pid] = a;

                seg?.Feed(pid);
            }
            res.Total = r.Total;
        }

        foreach (var kv in res.Pids) res.Hash[kv.Key] = new SequenceHash(payload[kv.Key], ats[kv.Key]);
        seg?.Finish();
        if (seg != null)
        {
            res.BaseSegs.AddRange(seg.BaseSegs);
            res.DepSegs.AddRange(seg.DepSegs);
            res.AlternationOk = seg.AlternationOk;
        }
        return res;
    }

    private sealed class VideoCompare
    {
        public long Matched, PayloadSame, PayloadDiff, AtsSame, AtsDiff;
        public readonly List<string> Sample = new();
    }

    /// <summary>按 PID 过滤后逐包比较两个文件（188 字节 + ATS）。</summary>
    private static VideoCompare ComparePidSequence(string aPath, string bPath, int pid)
    {
        var r = new VideoCompare();
        using var ar = new RecReader(aPath);
        using var br = new RecReader(bPath);
        ReadOnlySpan<byte> ra = default, rb = default;
        bool ga = true, gb = true;
        while (ga || gb)
        {
            ga = false;
            while (ar.Next(out ra)) if (PidOf(ra) == pid) { ga = true; break; }
            gb = false;
            while (br.Next(out rb)) if (PidOf(rb) == pid) { gb = true; break; }
            if (!ga || !gb) break;
            r.Matched++;
            if (ra[4..].SequenceEqual(rb[4..])) r.PayloadSame++;
            else
            {
                r.PayloadDiff++;
                if (r.Sample.Count < 5)
                {
                    int fd = -1;
                    for (int i = 4; i < RecordSize; i++) if (ra[i] != rb[i]) { fd = i; break; }
                    r.Sample.Add($"第 {r.Matched:N0} 个 0x{pid:X4} 包从记录内 offset={fd} 起不同");
                }
            }
            if (AtsOf(ra) == AtsOf(rb)) r.AtsSame++; else r.AtsDiff++;
        }
        return r;
    }

    private static string KindOf(ushort pid)
    {
        if (pid >= 0x1010 && pid <= 0x101F) return "视频";
        if (pid >= 0x1100 && pid <= 0x11FF) return "音频";
        if (pid >= 0x1200 && pid <= 0x121F) return "字幕后";
        return "其它";
    }

    private static bool IsSystemPid(ushort pid) => Array.IndexOf(SystemPids, pid) >= 0;

    private static void AppendBlockStats(StringBuilder sb, string name, List<long> sizes, long limitPkts, int limitBytes)
    {
        if (sizes.Count == 0) { sb.AppendLine($"- {name}：无"); return; }
        var sorted = sizes.OrderBy(x => x).ToList();
        long median = sorted[sorted.Count / 2];
        long maxBytes = sorted[^1] * RecordSize;
        sb.AppendLine($"- {name}：n={sizes.Count:N0} 包数 min={sorted[0]:N0} 中位={median:N0} max={sorted[^1]:N0}"
                    + $"（max = {maxBytes:N0} 字节 = {maxBytes / InterleaveByteUnit:N0} × 6144 字节；参考上限 {limitPkts:N0} 包 / {limitBytes:N0} 字节）");
        var top = sizes.GroupBy(x => x).OrderByDescending(g => g.Count()).Take(5).Select(g => $"{g.Key:N0}×{g.Count():N0}");
        sb.AppendLine($"  - 最常见块长：{string.Join(", ", top)}");
    }

    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    private static int PidOf(ReadOnlySpan<byte> rec) => ((rec[5] & 0x1F) << 8) | rec[6];

    private static long AtsOf(ReadOnlySpan<byte> rec)
        => ((long)(rec[0] & 0x3F) << 24) | ((long)rec[1] << 16) | ((long)rec[2] << 8) | rec[3];

    /// <summary>按“视频 PID 切换点”切交织块：块 = 上一块最后一个视频包之后 ~ 本块最后一个视频包。</summary>
    private sealed class ExtentTracker
    {
        private readonly ushort _basePid, _depPid;
        public readonly List<long> BaseSegs = new();
        public readonly List<long> DepSegs = new();
        public bool AlternationOk = true;

        private long _index;
        private long _blockStart;
        private int _lastVideo = -1;
        private long _lastVideoIndex = -1;
        private int _lastKind;

        public ExtentTracker(ushort basePid, ushort depPid) { _basePid = basePid; _depPid = depPid; }

        public void Feed(int pid)
        {
            bool video = pid == _basePid || pid == _depPid;
            if (video && _lastVideo >= 0 && pid != _lastVideo)
            {
                Close();
                _blockStart = _lastVideoIndex + 1;
            }
            if (video) { _lastVideo = pid; _lastVideoIndex = _index; }
            _index++;
        }

        private void Close()
        {
            if (_lastVideoIndex < _blockStart) return;
            long len = _lastVideoIndex + 1 - _blockStart;
            int kind = _lastVideo == _basePid ? 1 : _lastVideo == _depPid ? 2 : 0;
            if (kind == 1) BaseSegs.Add(len);
            else if (kind == 2) DepSegs.Add(len);
            else return;
            if (_lastKind == kind) AlternationOk = false;
            _lastKind = kind;
        }

        public void Finish()
        {
            if (_lastVideoIndex >= 0) Close();
        }
    }

    /// <summary>192 字节记录顺序读取器（大缓冲 + 顺序扫描）。</summary>
    private sealed class RecReader : IDisposable
    {
        private readonly FileStream _fs;
        private readonly byte[] _buf = new byte[RecordSize * 8192];
        private int _len, _pos;
        public long Total { get; private set; }

        public RecReader(string path)
            => _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);

        public bool Next(out ReadOnlySpan<byte> rec)
        {
            while (_pos + RecordSize > _len)
            {
                int rem = _len - _pos;
                if (rem > 0 && _pos > 0) Buffer.BlockCopy(_buf, _pos, _buf, 0, rem);
                _pos = 0;
                _len = rem;
                int r = _fs.Read(_buf, _len, _buf.Length - _len);
                if (r <= 0) { rec = default; return false; }
                _len += r;
                if (_len < RecordSize) { rec = default; return false; }
            }
            rec = new ReadOnlySpan<byte>(_buf, _pos, RecordSize);
            _pos += RecordSize;
            Total++;
            return true;
        }

        public void Dispose() => _fs.Dispose();
    }
}
