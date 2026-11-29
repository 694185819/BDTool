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

    /// <summary>一次顺序扫描的统计结果：总包数、各 PID 包数、同步字节抽检。</summary>
    public sealed class PidScan
    {
        public long Packets;
        public readonly Dictionary<ushort, long> ByPid = new();
        public long SyncSampled;
        public long SyncBad;
        public long FirstBadPacket = -1;
    }

    /// <summary>
    /// 全量扫描 192 字节记录：统计各 PID 包数，并按 syncSampleEvery 抽检同步字节（记录第 5 字节 = TS 包头 0x47）。
    /// syncSampleEvery &lt;= 0 时不抽检。
    /// </summary>
    public static PidScan Scan(string m2tsPath, int syncSampleEvery = 0)
    {
        const int RecordsPerChunk = 32768;                 // 6 MiB / 次
        const int chunkBytes = RecordsPerChunk * PacketSize;
        var r = new PidScan();
        var buf = new byte[chunkBytes];
        long packetIndex = 0, nextSample = 0;

        using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                      1 << 20, FileOptions.SequentialScan);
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
            for (int i = 0; i < whole; i++)
            {
                int o = i * PacketSize;
                int pid = ((buf[o + 5] & 0x1F) << 8) | buf[o + 6];
                ref long c = ref CollectionsMarshal.GetValueRefOrAddDefault(r.ByPid, (ushort)pid, out _);
                c++;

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
            }
            r.Packets += whole;
            if (read < chunkBytes) break;
        }
        return r;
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
    {
        var fails = new List<string>();
        long outPackets = CountPackets(dstM2ts);
        long delta = outPackets - srcPackets;
        long expected = srcPackets - removedPackets + insertedPackets;

        if (outPackets == expected)
        {
            say($"[自检] 输出 {outPackets:N0} 包（源 {srcPackets:N0}，{Signed(delta)}）✓");
        }
        else
        {
            var d = $"输出包数 {outPackets:N0} ≠ 期望 {expected:N0}"
                    + $"（源 {srcPackets:N0}，插入 {insertedPackets:N0}，删除 {removedPackets:N0}，实际差 {Signed(delta)}）";
            say("⚠ 自检未通过：" + d);
            fails.Add(d);
        }

        // 输出一次全量扫描（含同步字节抽检），源一次全量扫描（统计原始 PID 包数）
        var outScan = Scan(dstM2ts, syncSampleEvery: 1000);
        var srcScan = Scan(srcM2ts);

        var newSet = new HashSet<ushort>(newPids);
        var removedSet = new HashSet<ushort>(removedPids);

        // 新加入的每个 PID 的实际包数；合计必须等于拼接器报告的插入包数（防静默丢包）
        long addedTotal = 0;
        foreach (var pid in newSet.OrderBy(x => x))
        {
            outScan.ByPid.TryGetValue(pid, out var oc);
            srcScan.ByPid.TryGetValue(pid, out var sc);
            long added = oc - sc;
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

        // 原有 PID 包数必须与源完全一致（逐个比对）
        var mismatches = new List<string>();
        var origPids = srcScan.ByPid.Keys
            .Where(p => !newSet.Contains(p) && !removedSet.Contains(p))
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
            var left = removedSet.Where(p => outScan.ByPid.ContainsKey(p)).OrderBy(p => p).ToList();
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
        return fails;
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
