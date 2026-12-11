using System.IO;
using System.Runtime.InteropServices;

namespace BDTool.Engine;

/// <summary>
/// --apply2 注入流程的"正确性护栏"：
///   1) 源盘预检   —— CLPI 声明包数必须与实际包数完全相等（防源被截断）
///   2) 空间预检   —— 目标盘可用空间必须够（防写到一半磁盘满）
///   3) 输出防呆   —— 绝不覆盖源文件、不同目录、已存在要显式 OVERWRITE=1
///   4) 注入后自检 —— 输出包数 / 新 PID 实际包数 / 原有 PID 逐条比对 / 同步字节抽检
///   5) TrueHD 专项 —— 注入后的 TrueHD 轨再跑一次 TrueHdVerify（PES 结构 / major sync CRC /
///      参数一致性 / 与源 .thd 的 AU 逐字节比对 / ffprobe），只警告不中止
/// 预检失败抛 <see cref="GuardAbortException"/> 中止（不产出输出文件）；
/// 自检只报告、不中止（成品保留供分析）。
/// </summary>
public static class InjectGuard
{
    public const int PacketSize = 192;

    /// <summary>输出体积估算倍数：源大小 × 1.15 + 新轨道文件总大小。</summary>
    private const double OutputFactor = 1.15;

    /// <summary>预检发现致命问题：中止整个注入，不产出任何输出文件。</summary>
    public sealed class GuardAbortException : Exception
    {
        public GuardAbortException(string message) : base(message) { }
    }

    // ---------------- 公共小工具 ----------------

    public static long ReadDeclaredPackets(string clpiPath) => DeclaredPacketsFrom(File.ReadAllBytes(clpiPath));

    /// <summary>CLPI 偏移 56 的 32 位大端 num_source_packets。</summary>
    public static long DeclaredPacketsFrom(byte[] clpi)
    {
        if (clpi.Length < 60) throw new GuardAbortException($"CLPI 只有 {clpi.Length} 字节，读不到包数声明");
        return ((long)clpi[56] << 24) | ((long)clpi[57] << 16) | ((long)clpi[58] << 8) | clpi[59];
    }

    public static long CountPackets(string m2tsPath) => new FileInfo(m2tsPath).Length / PacketSize;

    public static string SizeText(long bytes) => $"{bytes / 1024.0 / 1024 / 1024:F1} GB";

    private static string Signed(long v) => v >= 0 ? "+" + v.ToString("N0") : v.ToString("N0");

    // ---------------- 1. 源盘预检 ----------------

    /// <summary>源 clip 实际包数必须与 CLPI 声明完全相等（蓝光 clip 是精确对应，容差 0）。</summary>
    public static void CheckSourceClip(string srcM2ts, string srcClpi, Action<string> say)
    {
        if (!File.Exists(srcM2ts))
            throw new GuardAbortException($"源 clip 不存在：{srcM2ts}");
        if (!File.Exists(srcClpi))
            throw new GuardAbortException($"源 CLPI 不存在：{srcClpi}");

        long declared = ReadDeclaredPackets(srcClpi);
        long actual = CountPackets(srcM2ts);
        if (declared <= 0)
            throw new GuardAbortException($"源 CLPI 声明包数为 {declared}，文件异常：{srcClpi}");
        if (actual == declared)
        {
            say($"[预检] 源 clip {actual:N0} 包 ✓");
            return;
        }

        double pct = actual * 100.0 / declared;
        say($"✗ [预检] 源 clip 包数与 CLPI 不一致：实际 {actual:N0} 包 / 声明 {declared:N0} 包（{pct:F1}%）"
            + "——源文件可能被截断");
        throw new GuardAbortException($"源 clip 实际 {actual} 包 / 声明 {declared} 包");
    }

    // ---------------- 2. 空间预检 ----------------

    /// <summary>估算输出 = 源大小 × 1.15 + 新轨道文件大小总和，检查 DST 所在盘可用空间。</summary>
    public static void CheckOutputSpace(string srcM2ts, string dstM2ts, long addedBytes, Action<string> say)
    {
        long srcBytes = new FileInfo(srcM2ts).Length;
        long need = (long)(srcBytes * OutputFactor) + addedBytes;
        long avail;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dstM2ts));
            if (string.IsNullOrEmpty(root)) throw new IOException("无法确定目标盘符");
            avail = new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex)
        {
            say($"⚠ [预检] 无法读取目标盘可用空间，跳过空间检查（{ex.Message}）");
            return;
        }

        if (avail >= need)
        {
            say($"[预检] 预计输出 {SizeText(need)} / 可用 {SizeText(avail)} ✓");
            return;
        }
        say($"✗ [预检] 目标盘空间不足：需要 {SizeText(need)} / 可用 {SizeText(avail)}");
        throw new GuardAbortException($"目标盘空间不足：需要 {need} 字节 / 可用 {avail} 字节");
    }

    // ---------------- 3. 输出防呆 ----------------

    /// <summary>输出不能等于源、不能与源同目录；已存在必须显式 OVERWRITE=1。</summary>
    public static void CheckOutputTarget(string srcM2ts, string dstM2ts, bool overwrite, Action<string> say)
    {
        var srcFull = Path.GetFullPath(srcM2ts);
        var dstFull = Path.GetFullPath(dstM2ts);

        if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
        {
            say("✗ [预检] DST_M2TS 与 SRC_M2TS 是同一个文件——绝不能覆盖源文件");
            throw new GuardAbortException("输出路径等于源路径");
        }

        static string? Dir(string p) => Path.GetDirectoryName(p)?
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(Dir(srcFull), Dir(dstFull), StringComparison.OrdinalIgnoreCase))
        {
            say($"✗ [预检] DST_M2TS 与 SRC_M2TS 在同一目录（{Dir(dstFull)}）——输出必须换一个目录");
            throw new GuardAbortException("输出与源同目录");
        }
        say("[预检] 输出路径与源不同目录 ✓");

        if (Directory.Exists(dstFull))
        {
            say($"✗ [预检] DST_M2TS 是一个已存在的目录：{dstFull}");
            throw new GuardAbortException("输出路径是目录");
        }
        if (!File.Exists(dstFull))
        {
            say("[预检] 输出文件不存在 ✓");
            return;
        }
        if (!overwrite)
        {
            say($"✗ [预检] 输出文件已存在：{dstFull}（如确需覆盖，请在作业文件里加 OVERWRITE=1）");
            throw new GuardAbortException("输出文件已存在");
        }
        say("[预检] 输出文件已存在，OVERWRITE=1 允许覆盖 ✓");
    }

    // ---------------- 4. 注入后自检 ----------------

    /// <summary>一次顺序扫描的统计结果：总包数、各 PID 包数、同步字节抽检、PMT section。</summary>
    public sealed class PidScan
    {
        public long Packets;
        public readonly Dictionary<ushort, long> ByPid = new();
        public long SyncSampled;
        public long SyncBad;
        public long FirstBadPacket = -1;
        public ushort PmtPid;
        /// <summary>完整解析到的 PMT section 出现（支持跨包/续包与其他流交织）。</summary>
        public readonly List<PmtOccurrence> PmtSections = new();
        /// <summary>PMT 结构错误（跨包不完整 / 解析失败等），自检里作为失败项。</summary>
        public readonly List<string> PmtErrors = new();
        /// <summary>
        /// 文件尾部的 PMT section 被 clip 边界截断（缺少末尾续包）：不是错误项，只作提示。
        /// 零售盘实测（DV 盘主片 278,218,688 包，最后一条 PMT 只写到 367/429 字节）：clip 的切点在
        /// 帧边界上，PMT 只是周期重复的 PSI，播放器会丢弃这个不完整 section、沿用前一个完整 PMT。
        /// 只有整条流里连一个完整 PMT 都没有时（真正的结构损坏/严重截断）才记入 <see cref="PmtErrors"/>。
        /// </summary>
        public string? PmtTrailingPartial;
    }

    /// <summary>
    /// 全量扫描 192 字节记录：统计各 PID 包数，并按 syncSampleEvery 抽检同步字节（记录第 5 字节 = TS 包头 0x47）。
    /// syncSampleEvery &lt;= 0 时不抽检。pmtPid &gt; 0 时同时按 section_length 收集完整 PMT section
    /// （零售 UHD 盘的 PMT 会跨 3 个 TS 包，且续包可能与其他流交织）。
    /// <para>
    /// <paramref name="maxRecords"/> 只扫描前 N 条记录后返回（默认 long.MaxValue = 全量）：
    /// 盘体检（<see cref="DiscCheck"/>）的快速模式只用它取文件开头的 PMT，避免为一次体检读完整张盘。
    /// 截断时 <see cref="PidScan.Packets"/> / <see cref="PidScan.ByPid"/> 只统计已扫描部分。
    /// </para>
    /// </summary>
    public static PidScan Scan(string m2tsPath, int syncSampleEvery = 0, ushort pmtPid = 0,
                               long maxRecords = long.MaxValue)
    {
        const int RecordsPerChunk = 32768;                 // 6 MiB / 次
        const int chunkBytes = RecordsPerChunk * PacketSize;
        var r = new PidScan { PmtPid = pmtPid };
        var buf = new byte[chunkBytes];
        long packetIndex = 0, nextSample = 0;
        if (maxRecords < 1) maxRecords = 1;

        // PMT section 收集状态（跨 chunk 保留）
        byte[]? pmtSec = null;
        int pmtTotal = 0, pmtHave = 0, pmtFirstAvail = 0;
        long pmtFirstRecord = -1;

        void FinishPmt()
        {
            if (pmtSec == null) return;
            if (PmtSection.TryParse(pmtSec, out var parsed, out var err))
            {
                r.PmtSections.Add(new PmtOccurrence
                {
                    Section = parsed!,
                    FirstRecord = pmtFirstRecord,
                    RecordCount = pmtTotal <= pmtFirstAvail
                        ? 1
                        : 1 + (pmtTotal - pmtFirstAvail + 183) / 184,
                });
            }
            else r.PmtErrors.Add($"PMT（记录 {pmtFirstRecord}）：{err}");
            pmtSec = null;
            pmtTotal = 0;
            pmtHave = 0;
        }

        using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                      1 << 20, FileOptions.SequentialScan);
        bool truncated = false;
        while (true)
        {
            int read = 0;
            while (read < chunkBytes)
            {
                int n = fs.Read(buf, read, chunkBytes - read);
                if (n <= 0) break;
                read += n;
            }
            int whole = read / PacketSize;
            int processed = 0;
            for (int i = 0; i < whole; i++)
            {
                if (packetIndex >= maxRecords) break;
                int o = i * PacketSize;
                int pid = ((buf[o + 5] & 0x1F) << 8) | buf[o + 6];
                ref long c = ref CollectionsMarshal.GetValueRefOrAddDefault(r.ByPid, (ushort)pid, out _);
                c++;

                if (pmtPid > 0)
                {
                    if (pmtSec == null)
                    {
                        if (pid == pmtPid && (buf[o + 5] & 0x40) != 0)
                        {
                            int afc0 = (buf[o + 7] >> 4) & 0x03;
                            int payload0 = afc0 == 0x03 ? 9 + buf[o + 8] : afc0 == 0x01 ? 8 : -1;
                            if (payload0 >= 0 && payload0 + 1 < PacketSize)
                            {
                                int ptr = buf[o + payload0];
                                int s = payload0 + 1 + ptr;
                                if (s + 3 <= PacketSize && buf[o + s] == 0x02)
                                {
                                    int secLen = ((buf[o + s + 1] & 0x0F) << 8) | buf[o + s + 2];
                                    int total = 3 + secLen;
                                    if (total < 12 || total > 4096)
                                    {
                                        r.PmtErrors.Add($"记录 {packetIndex}: PMT section_length={secLen} 非法");
                                    }
                                    else
                                    {
                                        pmtSec = new byte[total];
                                        pmtTotal = total;
                                        pmtFirstAvail = PacketSize - s;
                                        pmtFirstRecord = packetIndex;
                                        pmtHave = Math.Min(total, pmtFirstAvail);
                                        Buffer.BlockCopy(buf, o + s, pmtSec, 0, pmtHave);
                                        if (pmtHave >= pmtTotal) FinishPmt();
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        if (pid != pmtPid)
                        {
                            // 续包与其他流交织：忽略非 PMT 包，继续等续包
                        }
                        else if ((buf[o + 5] & 0x40) != 0)
                        {
                            r.PmtErrors.Add($"记录 {packetIndex}: PMT section 未收齐就出现新的首包");
                            pmtSec = null;
                            pmtTotal = 0;
                            pmtHave = 0;
                        }
                        else
                        {
                            int afc = (buf[o + 7] >> 4) & 0x03;
                            int payload = afc == 0x03 ? 9 + buf[o + 8] : afc == 0x01 ? 8 : -1;
                            if (payload < 0)
                            {
                                r.PmtErrors.Add($"记录 {packetIndex}: PMT 续包没有有效负载");
                                pmtSec = null;
                            }
                            else
                            {
                                int n = Math.Min(pmtTotal - pmtHave, PacketSize - payload);
                                Buffer.BlockCopy(buf, o + payload, pmtSec, pmtHave, n);
                                pmtHave += n;
                                if (pmtHave >= pmtTotal) FinishPmt();
                            }
                        }
                    }
                }

                if (syncSampleEvery > 0 && packetIndex == nextSample)
                {
                    r.SyncSampled++;
                    if (buf[o + 4] != 0x47)
                    {
                        r.SyncBad++;
                        if (r.FirstBadPacket < 0) r.FirstBadPacket = packetIndex;
                    }
                    nextSample += syncSampleEvery;
                }
                packetIndex++;
                processed++;
            }
            r.Packets += processed;
            if (processed < whole) { truncated = true; break; }   // maxRecords 截断（快速盘体检的 PMT 预扫描）
            if (read < chunkBytes) break;
        }
        if (!truncated && pmtSec != null && pmtHave < pmtTotal)
        {
            // clip 边界可能正好切在一条 PMT section 中间（缺末尾续包）。PSI 是周期重复的，
            // 播放器丢弃这个不完整 section、沿用之前已收到的完整 PMT → 属正常截断，不是坏盘。
            // 零售盘实测：本 DV 盘 49.75 GB 主片的最后一条 PMT 只写了 367/429 字节。
            // 仅当整条流里连一个完整 PMT 都没解析到（真正的结构损坏）时才作为错误上报。
            string tail = $"文件尾部 PMT section 不完整（{pmtHave}/{pmtTotal}，记录 {pmtFirstRecord}）";
            if (r.PmtSections.Count > 0) r.PmtTrailingPartial = tail;
            else r.PmtErrors.Add(tail);
        }
        return r;
    }

    /// <summary>注入后自检结果：失败项 + 两次全量扫描（供 PMT/STN 复核复用，避免重复扫盘）。</summary>
    public sealed class SelfCheckResult
    {
        public readonly List<string> Fails = new();
        public PidScan SrcScan = new();
        public PidScan DstScan = new();
    }

    /// <summary>
    /// 注入后自检：输出包数、新增 PID 实际包数、原有 PID 逐个比对、同步字节抽检。
    /// 返回未通过项（空 = 全部通过）。只报告，不抛异常、不删成品。
    /// </summary>
    public static List<string> SelfCheck(string srcM2ts, string dstM2ts, long srcPackets,
                                         long insertedPackets, long removedPackets,
                                         IReadOnlyCollection<ushort> newPids,
                                         IReadOnlyCollection<ushort> removedPids,
                                         Action<string> say)
        => SelfCheckEx(srcM2ts, dstM2ts, srcPackets, insertedPackets, removedPackets,
                       newPids, removedPids, say).Fails;

    /// <summary>
    /// <see cref="SelfCheck"/> 的完整版本：额外接受 PMT PID 与 PMT 包数增量
    /// （跨包 PMT 重新切包会增减 TS 包数），并保留两次扫描结果供 <see cref="VerifyPmt"/> 复用。
    /// </summary>
    public static SelfCheckResult SelfCheckEx(string srcM2ts, string dstM2ts, long srcPackets,
                                         long insertedPackets, long removedPackets,
                                         IReadOnlyCollection<ushort> newPids,
                                         IReadOnlyCollection<ushort> removedPids,
                                         Action<string> say,
                                         ushort pmtPid = 0, long pmtPacketDelta = 0)
    {
        var res = new SelfCheckResult();
        var fails = res.Fails;
        long outPackets = CountPackets(dstM2ts);
        long delta = outPackets - srcPackets;
        long expected = srcPackets - removedPackets + insertedPackets + pmtPacketDelta;

        if (outPackets == expected)
        {
            say($"[自检] 输出 {outPackets:N0} 包（源 {srcPackets:N0}，{Signed(delta)}"
                + (pmtPacketDelta != 0 ? $"，含 PMT 重切包 {Signed(pmtPacketDelta)}" : "") + "）✓");
        }
        else
        {
            var d = $"输出包数 {outPackets:N0} ≠ 期望 {expected:N0}"
                    + $"（源 {srcPackets:N0}，插入 {insertedPackets:N0}，删除 {removedPackets:N0}"
                    + (pmtPacketDelta != 0 ? $"，PMT 重切 {Signed(pmtPacketDelta)}" : "")
                    + $"，实际差 {Signed(delta)}）";
            say("⚠ 自检未通过：" + d);
            fails.Add(d);
        }

        // 输出一次全量扫描（含同步字节抽检 + PMT section），源一次全量扫描（统计原始 PID 包数 + PMT）
        var outScan = Scan(dstM2ts, syncSampleEvery: 1000, pmtPid);
        var srcScan = Scan(srcM2ts, pmtPid: pmtPid);
        res.SrcScan = srcScan;
        res.DstScan = outScan;

        var newSet = new HashSet<ushort>(newPids);
        var removedSet = new HashSet<ushort>(removedPids);
        // 同 PID 替换（删旧轨 + 加新轨用同一 PID）：基线应为 0，且不应要求该 PID 消失
        var replacedSet = new HashSet<ushort>(newSet.Where(removedSet.Contains));

        // 新加入的每个 PID 的实际包数；合计必须等于拼接器报告的插入包数（防静默丢包）
        long addedTotal = 0;
        foreach (var pid in newSet.OrderBy(x => x))
        {
            outScan.ByPid.TryGetValue(pid, out var oc);
            srcScan.ByPid.TryGetValue(pid, out var sc);
            long baseline = replacedSet.Contains(pid) ? 0 : sc;
            long added = oc - baseline;
            addedTotal += added;
            if (oc <= 0 || added <= 0)
            {
                var d = $"新增 PID 0x{pid:X4} 未写入任何包（源 {sc:N0} / 输出 {oc:N0}）";
                say("⚠ 自检未通过：" + d);
                fails.Add(d);
            }
            else
            {
                var note = sc > 0 ? $"（源已有 {sc:N0}）" : "";
                say($"[自检] 新增 PID 0x{pid:X4}: {oc:N0} 包{note} ✓");
            }
        }
        if (newSet.Count > 0 && addedTotal != insertedPackets)
        {
            var d = $"新增 PID 包数合计 {addedTotal:N0} ≠ 插入计数 {insertedPackets:N0}（可能有丢包）";
            say("⚠ 自检未通过：" + d);
            fails.Add(d);
        }

        // 原有 PID 包数必须与源完全一致（逐个比对；PMT PID 因跨包重切可能改变包数，单独在 VerifyPmt 里核对）
        var mismatches = new List<string>();
        var origPids = srcScan.ByPid.Keys
            .Where(p => p != pmtPid && !newSet.Contains(p) && !removedSet.Contains(p))
            .OrderBy(p => p).ToList();
        foreach (var pid in origPids)
        {
            long sc = srcScan.ByPid[pid];
            long oc = outScan.ByPid.TryGetValue(pid, out var v) ? v : 0;
            if (oc == sc) continue;
            mismatches.Add($"PID 0x{pid:X4} 源 {sc:N0} / 输出 {oc:N0}" + (oc == 0 ? "（整条流丢失）" : ""));
        }
        foreach (var pid in outScan.ByPid.Keys
                     .Where(p => !srcScan.ByPid.ContainsKey(p) && !newSet.Contains(p))
                     .OrderBy(p => p))
            mismatches.Add($"输出多出 PID 0x{pid:X4}（{outScan.ByPid[pid]:N0} 包）");

        if (mismatches.Count == 0)
        {
            say($"[自检] 原有 {origPids.Count} 个 PID 包数一致 ✓");
        }
        else
        {
            foreach (var m in mismatches.Take(20))
            {
                say("⚠ 自检未通过：" + m);
                fails.Add(m);
            }
            if (mismatches.Count > 20)
            {
                var d = $"另有 {mismatches.Count - 20} 个 PID 不一致（省略）";
                say("⚠ 自检未通过：" + d);
                fails.Add(d);
            }
        }

        // 删除的 PID 必须从输出里彻底消失
        if (removedSet.Count > 0)
        {
            var left = removedSet.Where(p => !replacedSet.Contains(p) && outScan.ByPid.ContainsKey(p)).OrderBy(p => p).ToList();
            if (left.Count == 0)
            {
                say($"[自检] 已删除 {removedSet.Count} 个 PID 确认清零 ✓");
            }
            else
            {
                foreach (var pid in left)
                {
                    var d = $"已删除 PID 0x{pid:X4} 仍残留 {outScan.ByPid[pid]:N0} 包";
                    say("⚠ 自检未通过：" + d);
                    fails.Add(d);
                }
            }
        }

        // 同步字节抽检（每 1000 条约 1 条）：192 字节记录里第 5 字节必须是 0x47
        if (outScan.SyncSampled == 0)
        {
            var d = "同步字节抽检没有样本";
            say("⚠ 自检未通过：" + d);
            fails.Add(d);
        }
        else if (outScan.SyncBad == 0)
        {
            say($"[自检] 同步字节抽检 {outScan.SyncSampled:N0} 条全部正确 ✓");
        }
        else
        {
            var d = $"同步字节抽检 {outScan.SyncSampled:N0} 条中有 {outScan.SyncBad:N0} 条错误"
                    + $"（首个在包 {outScan.FirstBadPacket:N0}）";
            say("⚠ 自检未通过：" + d);
            fails.Add(d);
        }

        if (fails.Count == 0) say("[自检] 全部通过");
        else say($"[自检] ⚠ 自检未通过：{fails.Count} 项（成品保留供分析，未中止）");
        return res;
    }

    // ---------------- 4b. PMT / STN 一致性复核（失败即中止） ----------------

    private static string PidSetText(IEnumerable<ushort> pids)
        => pids.Any() ? string.Join(",", pids.OrderBy(x => x).Select(p => $"0x{p:X4}")) : "(无)";

    /// <summary>
    /// PMT 改写后的硬性复核（失败项由调用方中止并回滚）：
    /// <list type="number">
    /// <item>输出 PMT 可完整解析（跨包/交织）、CRC 正确、各次出现内容一致；</item>
    /// <item>声明 PID 集合 == 源声明 − 删除 + 新增；</item>
    /// <item>实际 PID 集合 == 源实际 − 删除 + 新增（防止“TS 里有流、PMT 里没有”或反向）；</item>
    /// <item>删除的 PID 不再出现在 PMT；新增的 PID 必须出现在 PMT；</item>
    /// <item>PMT PID 包数变化 == 拼接器报告的 PmtPacketDelta。</item>
    /// </list>
    /// 只读使用 <see cref="SelfCheckEx"/> 已经做过的两次扫描，不额外扫盘。
    /// </summary>
    public static List<string> VerifyPmt(PidScan srcScan, PidScan dstScan, ushort pmtPid,
                                         IReadOnlyCollection<ushort> addedPids,
                                         IReadOnlyCollection<ushort> removedPids,
                                         long pmtPacketDelta, Action<string> say)
    {
        var fails = new List<string>();
        void F(string m) { say("✗ [PMT 自检] " + m); fails.Add(m); }
        if (pmtPid == 0) { say("[PMT 自检] 未指定 PMT PID，跳过（调用方应显式传入）"); return fails; }

        foreach (var e in srcScan.PmtErrors.Take(5)) F("源 PMT 解析错误：" + e);
        foreach (var e in dstScan.PmtErrors.Take(5)) F("输出 PMT 解析错误：" + e);
        // 尾部被 clip 边界截断的 PMT section 只提示：之前已有完整 PMT，播放器会沿用（零售盘实测常见）
        if (srcScan.PmtTrailingPartial != null)
            say("[PMT 自检] ⚠ 源 clip 末尾 PMT section 被 clip 边界截断：" + srcScan.PmtTrailingPartial
                + $"；之前已有 {srcScan.PmtSections.Count:N0} 个完整 PMT —— 正常截断，不视为失败");
        if (dstScan.PmtTrailingPartial != null)
            say("[PMT 自检] ⚠ 输出 clip 末尾 PMT section 被 clip 边界截断：" + dstScan.PmtTrailingPartial
                + $"；之前已有 {dstScan.PmtSections.Count:N0} 个完整 PMT —— 正常截断，不视为失败");
        if (srcScan.PmtSections.Count == 0) F($"源里没有解析到 PMT（PID 0x{pmtPid:X4}）");
        if (dstScan.PmtSections.Count == 0) F($"输出里没有解析到 PMT（PID 0x{pmtPid:X4}）");
        if (fails.Count > 0) return fails;

        var srcPmt = srcScan.PmtSections[0].Section;
        var dstPmt = dstScan.PmtSections[0].Section;
        if (!srcPmt.CrcOk)
            say("[PMT 自检] ⚠ 源 PMT 的 CRC 校验失败（源盘本身问题；输出已按改写后内容重算 CRC）");

        // 输出 PMT 的每次出现：CRC 正确 + 声明集合一致
        foreach (var occ in dstScan.PmtSections)
        {
            if (!occ.Section.CrcOk) { F($"输出 PMT（记录 {occ.FirstRecord}）CRC 校验失败"); break; }
            if (!occ.Section.Pids.OrderBy(x => x).SequenceEqual(dstPmt.Pids.OrderBy(x => x)))
            {
                F($"输出 PMT 内容在 clip 中途变化（记录 {occ.FirstRecord} 的 PID 集合与首个 section 不同）");
                break;
            }
        }

        var added = addedPids.Where(p => p != 0).Distinct().ToHashSet();
        var removed = removedPids.ToHashSet();
        var srcDeclared = srcPmt.Pids.ToHashSet();
        var expectedDeclared = new HashSet<ushort>(srcDeclared.Where(p => !removed.Contains(p)));
        foreach (var p in added) expectedDeclared.Add(p);
        var dstDeclared = dstPmt.Pids.ToHashSet();

        var missingDeclared = expectedDeclared.Except(dstDeclared).ToList();
        var extraDeclared = dstDeclared.Except(expectedDeclared).ToList();
        if (missingDeclared.Count == 0 && extraDeclared.Count == 0)
        {
            say($"[PMT 自检] 输出 PMT 声明集合 == 源 {srcDeclared.Count} 条 − 删除 {removed.Count} + 新增 {added.Count}"
                + $" → {dstDeclared.Count} 条 ✓（section {dstPmt.Length} 字节 / {dstPmt.TsPacketCount} 个 TS 包，"
                + $"出现 {dstScan.PmtSections.Count:N0} 次，CRC 全部通过）");
        }
        else
        {
            F($"输出 PMT 声明集合与期望不一致：缺少 [{PidSetText(missingDeclared)}]，多出 [{PidSetText(extraDeclared)}]");
        }

        // 实际 PID 集合（含 PAT / PCR / 系统 PID）：源实际 − 删除 + 新增
        var srcActual = srcScan.ByPid.Keys.ToHashSet();
        var dstActual = dstScan.ByPid.Keys.ToHashSet();
        var expectedActual = new HashSet<ushort>(srcActual.Where(p => !removed.Contains(p)));
        foreach (var p in added) expectedActual.Add(p);
        var missingActual = expectedActual.Except(dstActual).ToList();
        var extraActual = dstActual.Except(expectedActual).ToList();
        if (missingActual.Count == 0 && extraActual.Count == 0)
        {
            say($"[PMT 自检] 输出实际 PID 集合 == 源 {srcActual.Count} 个 − 删除 + 新增 → {dstActual.Count} 个 ✓");
        }
        else
        {
            F($"输出实际 PID 集合与期望不一致：缺少 [{PidSetText(missingActual)}]，多出 [{PidSetText(extraActual)}]");
        }

        // 同 PID 替换：新轨本就应该继续被 PMT 声明，不算"残留"
        var replacedInPmt = added.Intersect(removed).ToHashSet();
        var stillDeclared = removed.Where(p => !replacedInPmt.Contains(p) && dstDeclared.Contains(p)).ToList();
        if (stillDeclared.Count > 0) F($"已删除的 PID 仍被 PMT 声明：{PidSetText(stillDeclared)}");
        var notDeclaredAdded = added.Where(p => !dstDeclared.Contains(p)).ToList();
        if (notDeclaredAdded.Count > 0) F($"新增的 PID 没有写进 PMT：{PidSetText(notDeclaredAdded)}");

        // PMT PID 的记录数变化必须与拼接器回报一致（跨包重切会改变包数）
        long srcPmtRecords = srcScan.ByPid.TryGetValue(pmtPid, out var sp) ? sp : 0;
        long dstPmtRecords = dstScan.ByPid.TryGetValue(pmtPid, out var dp) ? dp : 0;
        long recordDelta = dstPmtRecords - srcPmtRecords;
        if (recordDelta == pmtPacketDelta)
        {
            say($"[PMT 自检] PMT 包数 {srcPmtRecords:N0} → {dstPmtRecords:N0}（Δ{recordDelta:+#;-#;0}，与拼接器一致）✓");
        }
        else
        {
            F($"PMT 包数变化 {recordDelta:+#;-#;0} ≠ 拼接器报告 Δ{pmtPacketDelta:+#;-#;0}");
        }

        // 声明了但输出里没有包的 PID：按“源盘同样关系”核对（PCR/系统 PID 属正常差异，只提示）
        var srcDeclaredNoPacket = srcDeclared.Except(srcActual).OrderBy(x => x).ToList();
        var dstDeclaredNoPacket = dstDeclared.Except(dstActual).OrderBy(x => x).ToList();
        if (!srcDeclaredNoPacket.SequenceEqual(dstDeclaredNoPacket))
            say($"[PMT 自检] ⚠ 声明但无包的 PID 关系与源盘不同：源 [{PidSetText(srcDeclaredNoPacket)}] / "
                + $"输出 [{PidSetText(dstDeclaredNoPacket)}]（通常为 PCR/系统 PID，仅提示）");
        return fails;
    }

    /// <summary>
    /// PMT 与 MPLS STN 的一致性复核：新增/删除的流必须同时体现在两边（不一致即中止）；
    /// 全集差异只报告（零售盘实测：IG 等流只登记在 STN、不写 PMT，属正常结构）。
    /// </summary>
    public static List<string> VerifyPmtVsStn(PidScan dstScan, string dstMpls, int piIndex,
                                              IReadOnlyCollection<ushort> addedPids,
                                              IReadOnlyCollection<ushort> removedPids,
                                              Action<string> say)
    {
        var fails = new List<string>();
        void F(string m) { say("✗ [STN 自检] " + m); fails.Add(m); }
        if (dstScan.PmtSections.Count == 0 || string.IsNullOrWhiteSpace(dstMpls) || !File.Exists(dstMpls))
        {
            say("[STN 自检] 缺少 PMT 或输出 MPLS，跳过 STN 复核");
            return fails;
        }

        Playlist pl;
        try { pl = MplsParser.Parse(dstMpls); }
        catch (Exception ex) { F($"读回输出 MPLS 失败：{ex.Message}"); return fails; }
        if (piIndex < 0 || piIndex >= pl.PlayItems.Count)
        {
            F($"PI 序号 {piIndex + 1} 超出范围（输出播放列表共 {pl.PlayItems.Count} 段）");
            return fails;
        }
        var pi = pl.PlayItems[piIndex];
        var stn = pi.Streams.Select(s => s.Pid).ToHashSet();
        var pmt = dstScan.PmtSections[0].Section.Pids.ToHashSet();
        var added = addedPids.Where(p => p != 0).Distinct().ToList();
        var removed = removedPids.ToList();

        var badAdded = added.Where(p => !stn.Contains(p) || !pmt.Contains(p)).ToList();
        if (badAdded.Count > 0) F($"新增 PID 未同时出现在 STN 与 PMT：{PidSetText(badAdded)}");
        // 同 PID 替换的流本来就该继续出现在 STN/PMT 里（那是新轨），不算残留
        var replacedPids = added.Intersect(removed).ToHashSet();
        var badRemoved = removed.Where(p => !replacedPids.Contains(p) && (stn.Contains(p) || pmt.Contains(p))).ToList();
        if (badRemoved.Count > 0) F($"已删除 PID 仍出现在 STN 或 PMT：{PidSetText(badRemoved)}");
        if (badAdded.Count == 0 && badRemoved.Count == 0)
            say($"[STN 自检] 新增 {added.Count} / 删除 {removed.Count} 条流在 STN（PI#{piIndex + 1}，{stn.Count} 条）与 PMT（{pmt.Count} 条）中一致 ✓");

        var pmtOnly = pmt.Except(stn).ToList();
        var stnOnly = stn.Except(pmt).ToList();
        if (pmtOnly.Count == 0 && stnOnly.Count == 0)
            say($"[STN 自检] PMT 与 STN 全部 {pmt.Count} 条流 PID 完全一致 ✓");
        else
            say($"[STN 自检] ⚠ 全集差异（非失败）：仅 PMT [{PidSetText(pmtOnly)}] / 仅 STN [{PidSetText(stnOnly)}]"
                + "（零售盘实测 IG/系统流可只登记在 STN，属正常结构）");
        return fails;
    }

    // ---------------- 4c. 多角度盘守卫 ----------------

    /// <summary>
    /// 多角度盘守卫：<c>is_multi_angle=1 / angle_count&gt;1</c> 的播放列表拒绝注入/删流。
    /// 原因：STN 是所有角度共享的，而角度 2..N 的 clip 与角度 0 不同；只改角度 0 会让切角度后
    /// 字幕/音轨消失或播放器报错（静默坏盘）。<paramref name="piIndex"/> 为 null 时检查整条播放列表。
    /// </summary>
    /// <exception cref="GuardAbortException">检测到多角度 PI 时抛出（调用方据此中止，不产出任何文件）。</exception>
    public static void CheckNoMultiAngle(string mplsPath, Action<string> say, int? piIndex = null)
    {
        if (string.IsNullOrWhiteSpace(mplsPath)) return;
        Playlist pl;
        try { pl = MplsParser.Parse(mplsPath); }
        catch (Exception ex)
        {
            throw new GuardAbortException($"播放列表无法解析，无法确认是否多角度：{Path.GetFileName(mplsPath)}：{ex.Message}");
        }

        var multi = MplsParser.MultiAnglePlayItems(pl);
        if (multi.Count == 0)
        {
            say($"[预检] 播放列表 {Path.GetFileName(mplsPath)} 无多角度 PI ✓");
            return;
        }

        var hits = piIndex.HasValue ? multi.Where(m => m.Index == piIndex.Value).ToList() : multi;
        if (hits.Count == 0)
        {
            say($"[预检] 目标 PI#{piIndex!.Value + 1} 为单角度（播放列表其它 PI 含多角度，本次不改动它们）✓");
            return;
        }

        var desc = string.Join("，", hits.Select(m => $"PI#{m.Index + 1} 含 {m.AngleCount} 个角度"));
        say($"✗ [预检] 多角度盘暂不支持注入/删流：{Path.GetFileName(mplsPath)} {desc}");
        say("    原因：STN_table 由所有角度共享，而各角度的 clip 不同；只改角度 0 的 clip/CLPI 会让"
            + "切换到其它角度后字幕/音轨消失或播放器报错。");
        throw new GuardAbortException(
            $"多角度盘暂不支持（{Path.GetFileName(mplsPath)} {desc}）：请先用其他工具把盘单角度化/remux 后再注入");
    }

    // ---------------- 5. 注入后 TrueHD 专项校验 ----------------

    /// <summary>
    /// 注入后 TrueHD 校验闭环：对每条新注入的 TrueHD PID 跑一次 <see cref="TrueHdVerify"/>，
    /// 覆盖 PES 结构（0xFD / 0F 81 72 / PTS 步进）、每个 major sync 的 16-bit checksum、
    /// 全片参数一致性、与源 .thd 的 AU 逐字节比对、ffprobe 第三方识别。
    /// 只报告、不抛异常、不删成品；失败项返回给调用方汇总（调用方仍只警告不中止）。
    /// </summary>
    public static List<string> VerifyTrueHd(string dstM2ts,
                                            IEnumerable<(ushort Pid, string SourcePath)> tracks,
                                            Action<string> say)
    {
        var fails = new List<string>();
        foreach (var (pid, sourcePath) in tracks)
        {
            if (pid == 0) continue;
            try
            {
                var v = TrueHdVerify.VerifyFromM2ts(dstM2ts, pid, File.Exists(sourcePath) ? sourcePath : null);
                var compact = TrueHdVerify.CompactText(v);
                if (v.Pass)
                {
                    say($"[自检] TrueHD 0x{pid:X4} 注入后校验：{compact} ✓");
                    continue;
                }

                say($"[自检] ⚠ TrueHD 0x{pid:X4} 注入后校验：{compact}");
                var details = v.Failures.Take(10).ToList();
                foreach (var d in details) say("        · " + d);
                var s = $"TrueHD 0x{pid:X4} 注入后校验未通过：{(details.Count > 0 ? details[0] : compact)}";
                say("⚠ 自检未通过：" + s);
                fails.Add(s);
            }
            catch (Exception ex)
            {
                var s = $"TrueHD 0x{pid:X4} 注入后校验异常：{ex.Message}";
                say("⚠ 自检未通过：" + s);
                fails.Add(s);
            }
        }
        return fails;
    }
}
