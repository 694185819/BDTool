using System.Globalization;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 用逐包扫描到的 IRAP 位置重建 CLPI 的 EP_map（CPI），并按规范同步 SequenceInfo。
///
/// 规范依据（docs/deep-bluray-repos.md §11）：
///   · I_end_position_offset：<b>7 档阈值表逐字照抄 tsMuxer</b>
///     tsMuxer/tsPacket.cpp composeEP_map_for_one_stream_PID（非 4K 分支 :944-960，4K 分支 :927-943）；
///     bdmvkit clip.py:19-21 的非 4K 阈值与 tsMuxer 完全一致。分档量 = AU 占用的源包跨度 × 192
///     （tsMuxer 的 m_frameLen = (tsPackets+1) * m_frameSize，见 tsMuxer.cpp:840）。
///   · PTS_EP_coarse = (PTS >> 19) &amp; 0x3FFF、PTS_EP_fine = (PTS >> 9) &amp; 0x7FF：
///     零售盘实测（两个盘 100% 的 coarse 项 bit0 与 fine 的 bit10 是同一个 PTS bit19 的重复编码，
///     读取端按 libbluray clpi_lookup_spn:475-476 的 (coarse &amp; ~1) &lt;&lt; 19 | fine &lt;&lt; 9 还原）。
///   · coarse 分界：PTS 的 bit32..19 变化 或 SPN 的 17 位对齐基址变化（tsMuxer buildCoarseInfo:876-900；
///     bdmvkit clip.py:18 的 key=(pts&gt;&gt;19, spn&amp;0xFFFE0000) 等价）。零售盘实测可 100% 复现。
///   · SPN_EP_coarse 写**整条 SPN**（不预先掩码）：零售盘实测 coarse 项低 17 位全部非零；
///     读取端本来就会 &amp; ~0x1FFFF，libbluray clpi_dump.c:285 与 tsMuxer 的写法一致。
///   · EP_stream_type：1=视频、3=主音频、4=次音频（tsMuxer composeEP_map:810-844）。
///   · is_angle_change_point：从原 CPI 按条目原样保留（tsMuxer 自己恒写 0，但保留原值对多角度盘更安全）。
///
/// 与旧实现的关键差别（每条都会明确报错，不再静默修复）：
///   · SPN 只用 PTS（按 512 tick 量化格）精确匹配，匹配失败抛 <see cref="InvalidDataException"/>；
///     不再用“条目数相同就按顺序对应”或“取最近 PTS”。
///   · PTS_EP_fine 越界 / PTS 超 33 位 / SPN 逆序 → 抛异常，不再把 fine 置 0。
///   · 重建完成后立刻回读自检（条目数 / SPN 单调 / PTS 512 tick 量化 / coarse 表 / SequenceInfo /
///     ClipMark / 扩展段字节守恒 / 只改了该改的字节），自检失败抛异常且不落盘。
/// </summary>
public static class ClpiRebuild
{
    // ================================================================ 规范常量

    /// <summary>
    /// I_end_position_offset 的非 4K 阈值（tsMuxer tsPacket.cpp:946-957；bdmvkit clip.py:19-21 相同）：
    /// AU 长度 &lt; 131072 → 1，&lt; 262144 → 2，&lt; 393216 → 3，&lt; 589824 → 4，&lt; 917504 → 5，
    /// &lt; 1310720 → 6，否则 7。
    /// </summary>
    public static readonly long[] NonUhdEndPositionLimits = { 131072, 262144, 393216, 589824, 917504, 1310720 };

    /// <summary>
    /// I_end_position_offset 的 4K（UHD）阈值（tsMuxer tsPacket.cpp:929-942）：
    /// &lt; 786432 → 1，&lt; 1572864 → 2，&lt; 2359296 → 3，&lt; 3145728 → 4，
    /// &lt; 3932160 → 5，&lt; 4718592 → 6，否则 7。
    /// </summary>
    public static readonly long[] UhdEndPositionLimits = { 786432, 1572864, 2359296, 3145728, 3932160, 4718592 };

    /// <summary>m2ts 源包长度（4 字节 ATS + 188 字节 TS）。</summary>
    private const int SourcePacketSize = 192;

    /// <summary>
    /// AU 长度（字节）→ I_end_position_offset（1..7）。&lt;= 0 表示长度未知，返回 0
    /// （对应 tsMuxer 的 m_frameLen &lt;= 0 分支不写分档的情形）。
    /// </summary>
    public static int EndPositionOffset(long auBytes, bool isUhd)
    {
        if (auBytes <= 0) return 0;
        var limits = isUhd ? UhdEndPositionLimits : NonUhdEndPositionLimits;
        for (int i = 0; i < limits.Length; i++)
            if (auBytes < limits[i]) return i + 1;
        return 7;
    }

    /// <summary>AU 的源包跨度（包数）→ I_end_position_offset。</summary>
    public static int EndPositionOffsetForPackets(long sourcePackets, bool isUhd) =>
        EndPositionOffset(sourcePackets * SourcePacketSize, isUhd);

    /// <summary>
    /// 把 90kHz PTS 拆成 EP_map 的 14 位 PTS_EP_coarse（PTS 的 bit32..19）与 11 位 PTS_EP_fine
    /// （PTS 的 bit19..9；最低 9 位被规范截断）。
    /// 越界（PTS 为负 / ≥ 2^33）返回 false —— 调用方必须报错，<b>不能把 fine 置 0</b>
    /// （置 0 会让读取端把 PTS 回退最多 5.8 秒）。
    /// </summary>
    public static bool TrySplitPts(long pts, out int coarsePts, out int finePts)
    {
        coarsePts = 0;
        finePts = 0;
        if (pts < 0 || pts >= (1L << 33)) return false;
        coarsePts = (int)((pts >> 19) & 0x3FFF);
        finePts = (int)((pts >> 9) & 0x7FF);
        return true;
    }

    // ================================================================ 位写入

    private sealed class BitWriter
    {
        private readonly List<byte> _buf = new();
        private int _bit;
        public int Length => _buf.Count;

        public void Write(int value, int n)
        {
            for (int i = n - 1; i >= 0; i--)
            {
                if (_bit % 8 == 0) _buf.Add(0);
                if (((value >> i) & 1) != 0) _buf[^1] |= (byte)(1 << (7 - _bit % 8));
                _bit++;
            }
        }

        public void Write(uint value, int n) => Write((int)value, n);

        public void Align()
        {
            while (_bit % 8 != 0) Write(0, 1);
        }

        public byte[] ToArray() => _buf.ToArray();
    }

    private static void W32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static string Sec(long pts90k) => (pts90k / 90000.0).ToString("0.000", CultureInfo.InvariantCulture) + "s";

    // ================================================================ 重建计划

    /// <summary>一条准备写出的 fine 项（同时是回读自检的期望值）。</summary>
    internal readonly record struct PlannedFine(long Pts, long Spn, long ScanPts, int EndOffset, bool Angle);

    /// <summary>一个 stream_PID 的重建计划。</summary>
    internal sealed class StreamPlan
    {
        public ushort Pid;
        public int EpStreamType;
        public bool Rebuilt;
        public byte[] Block = Array.Empty<byte>();
        public int CoarseCount;
        public readonly List<PlannedFine> Fines = new();
        /// <summary>I_end_position_offset 与原盘不同的条目数（说明差异，不视为错误）。</summary>
        public int EndOffsetChanged;
        /// <summary>原盘没有但扫描到的 IRAP 数（EP_map 是作者选择的入口点集合，属正常差异）。</summary>
        public int ScanExtra;
    }

    private sealed class Group
    {
        public int RefFine;
        public int Pts14;
        public uint Spn;
        public readonly List<(int Pts11, int Spn17, int End, bool Angle)> Fines = new();
    }

    // ================================================================ 入口

    /// <summary>用一次扫描结果重建 CLPI（推荐的调用方式）。</summary>
    public static string Rebuild(string clpiPath, string dstPath, EpScan.ClipScan scan, long newTotalPackets)
        => Rebuild(clpiPath, dstPath, scan.Entries, newTotalPackets, scan.Range);

    /// <summary>
    /// 重建 CLPI 的 EP_map。
    /// </summary>
    /// <param name="clpiPath">原 CLPI（只读）。</param>
    /// <param name="dstPath">输出 CLPI。</param>
    /// <param name="irap">PID → 该 PID 在 m2ts 里的入口点（PTS + SPN + AU 字节数）。缺少某个 PID 时该流块原样保留。</param>
    /// <param name="newTotalPackets">重建后 m2ts 的源包总数（写 number_of_source_packets）。</param>
    /// <param name="ptsRange">整段首/末 PTS + 帧步长；给出时同步 SequenceInfo 的 presentation_start/end_time。</param>
    /// <exception cref="InvalidDataException">结构非法 / PTS 无法精确匹配 / 字段越界 / 回读自检失败。</exception>
    public static string Rebuild(string clpiPath, string dstPath,
                                 IReadOnlyDictionary<ushort, List<EpScan.Entry>> irap,
                                 long newTotalPackets, EpScan.ClipPtsRange ptsRange = default)
    {
        if (newTotalPackets < 0 || newTotalPackets > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(newTotalPackets), newTotalPackets, "源包总数超出 32 位范围");

        string file = Path.GetFileName(clpiPath);
        var oldBytes = File.ReadAllBytes(clpiPath);
        var oldModel = ClpiFile.Parse(oldBytes);

        if (oldModel.CpiAddress <= 0 || oldModel.CpiLength <= 0)
            throw new InvalidDataException(
                $"CLPI 没有基础 CPI（EP_map）段，无法重建：{file}（application_type={oldModel.ApplicationType}"
                + (oldModel.ApplicationType == 8 ? "，depend-view 的 EP_map 在 3D 扩展块 CPI_SS 里，本轮不重建" : "")
                + "）");
        if (oldModel.CpiType != 1)
            throw new InvalidDataException($"CPI_type={oldModel.CpiType} 不是 EP_map（1），无法重建：{file}");
        int numStream = oldModel.Cpi.Count;
        if (numStream == 0)
            throw new InvalidDataException($"EP_map 的 number_of_stream_PID_entries=0，无法重建：{file}");

        var codingByPid = oldModel.CodingByPid();
        bool isUhd = oldModel.IsUhd;
        var plans = new List<StreamPlan>(numStream);
        int preserved = 0;

        foreach (var st in oldModel.Cpi)
        {
            var oldFines = oldModel.EnumerateFine(st);
            if (oldFines.Count != st.FineCount)
                throw new InvalidDataException(
                    $"原 CLPI 的 EP_map 结构不自洽：PID 0x{st.Pid:X4} 的 coarse 表覆盖 {oldFines.Count} 条，"
                    + $"但 number_of_EP_fine_entries={st.FineCount}（{file}）");

            List<EpScan.Entry>? scanList = null;
            if (irap != null && irap.TryGetValue(st.Pid, out var found) && found != null) scanList = found;
            if (scanList == null)
            {
                // 调用方没有扫描这个 PID：整块字节原样保留（只重算流块地址）。
                // 这不是“静默错配”——消息里会明确写“原样保留”，回读自检也会核对整块字节未变。
                var block = new byte[st.BlockLength];
                Buffer.BlockCopy(oldModel.Bytes, st.BlockStart, block, 0, block.Length);
                var keep = new StreamPlan
                {
                    Pid = st.Pid,
                    EpStreamType = st.EpStreamType,
                    Rebuilt = false,
                    Block = block,
                    CoarseCount = st.CoarseCount,
                };
                foreach (var f in oldFines) keep.Fines.Add(new PlannedFine(f.Pts, f.Spn, -1, f.EndOffset, f.Angle));
                plans.Add(keep);
                preserved++;
                continue;
            }

            int epType = ClpiFile.EpStreamTypeForCoding(codingByPid.GetValueOrDefault(st.Pid, (byte)0));
            if (epType == 0) epType = st.EpStreamType != 0 ? st.EpStreamType : 1;   // 无 ProgramInfo 时保留原值
            plans.Add(BuildStream(st, oldFines, scanList!, epType, isUhd, file));
        }

        // ---------------- 组装新 CPI ----------------
        var cpiBytes = SerializeCpi(plans).ToList();

        // ---------------- 拼装文件（平移 CPI 之后的段地址） ----------------
        int oldCpiLenField = oldModel.CpiLength;
        int delta = cpiBytes.Count - (oldCpiLenField + 4);
        int tailStart = oldModel.CpiAddress + 4 + oldCpiLenField;
        int tailLen = oldBytes.Length - tailStart;
        if (tailLen < 0) throw new InvalidDataException($"CLPI 文件被截断：CPI 之后还有 {tailLen} 字节（{file}）");

        var result = new byte[oldBytes.Length + delta];
        Buffer.BlockCopy(oldBytes, 0, result, 0, oldModel.CpiAddress);
        Buffer.BlockCopy(cpiBytes.ToArray(), 0, result, oldModel.CpiAddress, cpiBytes.Count);
        Buffer.BlockCopy(oldBytes, tailStart, result, tailStart + delta, tailLen);

        // CPI 之后的段地址整体平移；CPI 之前的地址只在真的位于 CPI 之后时才动（正常布局都不会）
        void FixAddress(int headerOffset, int address)
        {
            if (address > oldModel.CpiAddress) W32(result, headerOffset, (uint)(address + delta));
        }
        FixAddress(8, oldModel.SequenceInfoAddress);
        FixAddress(12, oldModel.ProgramInfoAddress);
        FixAddress(20, oldModel.ClipMarkAddress);
        FixAddress(24, oldModel.ExtensionAddress);

        W32(result, 56, (uint)newTotalPackets);             // number_of_source_packets

        // ---------------- SequenceInfo：presentation_start/end_time ----------------
        bool seqUpdated = false;
        uint seqStart45 = 0, seqEnd45 = 0;
        long expectStart90 = 0, expectEnd90 = 0;
        if (ptsRange.IsKnown)
        {
            long start45 = ptsRange.FirstPts / 2;
            long end45 = (ptsRange.LastPts + ptsRange.Step) / 2;
            if (start45 > uint.MaxValue || end45 > uint.MaxValue)
                throw new InvalidDataException(
                    $"Presentation time 超出 32 位 45kHz 范围：start={start45}, end={end45}（{file}）");
            var stcs = oldModel.Sequences.SelectMany(a => a.Stcs).ToList();
            if (stcs.Count > 0)
            {
                int shift = oldModel.SequenceInfoAddress > oldModel.CpiAddress ? delta : 0;
                W32(result, stcs[0].PresentationStartOffset + shift, (uint)start45);
                W32(result, stcs[^1].PresentationEndOffset + shift, (uint)end45);
                seqUpdated = true;
                seqStart45 = (uint)start45;
                seqEnd45 = (uint)end45;
                expectStart90 = ptsRange.FirstPts;
                expectEnd90 = ptsRange.LastPts + ptsRange.Step;
            }
        }

        // ---------------- 回读自检（失败抛异常，不落盘） ----------------
        VerifyRebuilt(result, oldModel, plans, newTotalPackets, delta, seqUpdated, seqStart45, seqEnd45,
                      expectStart90, expectEnd90, file);

        File.WriteAllBytes(dstPath, result);

        // ---------------- 消息 ----------------
        int fineTotal = plans.Sum(p => p.Fines.Count);
        int rebuilt = plans.Count(p => p.Rebuilt);
        int endChanged = plans.Sum(p => p.EndOffsetChanged);
        int scanExtra = plans.Sum(p => p.ScanExtra);
        var types = string.Join("/", plans.Select(p => $"0x{p.Pid:X4}:{p.EpStreamType}"));
        var tierHist = new SortedDictionary<int, int>();
        foreach (var p in plans)
            foreach (var f in p.Fines)
                if (f.EndOffset > 0) tierHist[f.EndOffset] = tierHist.GetValueOrDefault(f.EndOffset) + 1;

        var sb = new StringBuilder();
        sb.Append($"EP_map 重建：{numStream} 流（{rebuilt} 重建 / {preserved} 原样保留），条目 {fineTotal}");
        sb.Append($"（严格 PTS 匹配 {fineTotal} / 缺失 0）");
        sb.Append($"；EP_stream_type {types}");
        sb.Append($"；I_end 分档 {string.Join(",", tierHist.Select(kv => $"{kv.Key}:{kv.Value}"))}"
                  + (endChanged > 0 ? $"（与原盘不同 {endChanged} 条）" : "（与原盘一致）"));
        if (scanExtra > 0) sb.Append($"；扫描到但 EP_map 未登记 {scanExtra} 条");
        sb.Append(seqUpdated
            ? $"；SequenceInfo {seqStart45}~{seqEnd45}（45kHz）已更新"
            : "；SequenceInfo 未更新（无 PTS 范围）");
        sb.Append($";CLPI {oldBytes.Length}→{result.Length} 字节；回读自检 ✓");
        return sb.ToString();
    }

    // ================================================================ 单个流块重建

    /// <summary>
    /// 把一个或多个流块序列化成完整的 CPI 段（length + reserved/CPI_type + reserved/num_streams +
    /// 每流 12 字节表项 + 各流数据块）。基础 CPI 与 0x00020006 CPI_SS 结构完全相同，两者共用
    /// （tsMuxer composeCPI:786-804 对 isCPIExt 走同一套 composeEP_map）。
    /// </summary>
    internal static byte[] SerializeCpi(IReadOnlyList<StreamPlan> plans)
    {
        int headerLen = 8 + plans.Count * 12;               // length(4) + reserved/cpi_type(2) + reserved/num(2) + 每流 12
        int totalLen = headerLen + plans.Sum(p => p.Block.Length);
        var bytes = new byte[totalLen];
        int pos = 0;
        void W32(uint v)
        {
            bytes[pos++] = (byte)(v >> 24); bytes[pos++] = (byte)(v >> 16);
            bytes[pos++] = (byte)(v >> 8); bytes[pos++] = (byte)v;
        }

        W32((uint)(totalLen - 4));
        bytes[pos++] = 0x00;                               // reserved_for_word_align(12) + CPI_type=1（高 8 位）
        bytes[pos++] = 0x01;                               // CPI_type = 1（EP_map）
        bytes[pos++] = 0x00;                               // reserved_for_word_align(8) + number_of_stream_PID_entries（高 8 位）
        bytes[pos++] = (byte)plans.Count;                  // number_of_stream_PID_entries

        int offset = 2 + plans.Count * 12;                 // 相对 EP_map 起点（cpi + 6）
        foreach (var p in plans)
        {
            var w = new BitWriter();
            w.Write(p.Pid, 16);
            w.Write(0, 10);
            w.Write(p.EpStreamType, 4);
            w.Write(p.CoarseCount, 16);
            w.Write(p.Fines.Count, 18);
            w.Write(offset, 32);
            var entry = w.ToArray();
            Buffer.BlockCopy(entry, 0, bytes, pos, entry.Length);
            pos += entry.Length;
            offset += p.Block.Length;
        }
        foreach (var p in plans)
        {
            Buffer.BlockCopy(p.Block, 0, bytes, pos, p.Block.Length);
            pos += p.Block.Length;
        }
        return bytes;
    }

    internal static StreamPlan BuildStream(ClpiFile.CpiStream st,
                                          List<(long Pts, long Spn, bool Angle, int EndOffset)> old,
                                          IReadOnlyList<EpScan.Entry> scan,
                                          int epStreamType, bool isUhd, string file)
    {
        if (old.Count > 0x3FFFF)
            throw new InvalidDataException(
                $"EP_map 的 fine 条目 {old.Count} 条超出 18 位上限（PID 0x{st.Pid:X4}，{file}）");

        for (int i = 1; i < old.Count; i++)
            if (old[i].Pts <= old[i - 1].Pts)
                throw new InvalidDataException(
                    $"原 CLPI 的 EP_map PTS 不是严格递增（PID 0x{st.Pid:X4} 第 {i} 条 {old[i].Pts} <= 上一条 {old[i - 1].Pts}，"
                    + $"512 tick 量化下无法唯一定位），拒绝重建：{file}");

        // ---- 扫描结果按 PTS 的 512 tick 量化格建索引（精确匹配，不取最近） ----
        var byKey = new Dictionary<long, EpScan.Entry>(scan.Count);
        foreach (var e in scan)
        {
            if (e.Pts < 0 || e.Spn < 0)
                throw new InvalidDataException($"m2ts 扫描结果里有非法条目：PID 0x{st.Pid:X4} PTS={e.Pts} SPN={e.Spn}（{file}）");
            long key = e.Pts >> 9;
            if (!byKey.TryAdd(key, e))
                throw new InvalidDataException(
                    $"m2ts 扫描结果里 PID 0x{st.Pid:X4} 有两个入口点落在同一 512 tick 量化格（PTS {e.Pts} / {Sec(e.Pts)}），"
                    + $"EP_map 无法唯一对应：{file}");
        }

        var plan = new StreamPlan { Pid = st.Pid, EpStreamType = epStreamType, Rebuilt = true };
        var matched = new List<(long Pts, long Spn, long ScanPts, int End)>(old.Count);
        long prevSpn = -1;
        for (int i = 0; i < old.Count; i++)
        {
            var o = old[i];
            long key = o.Pts >> 9;
            if (!byKey.TryGetValue(key, out var ne))
            {
                var nearest = NearestByPts(scan, o.Pts);
                string ctx = nearest == null
                    ? "扫描结果为空"
                    : $"最近的扫描入口点 PTS={nearest.Pts}（{Sec(nearest.Pts)}s）SPN={nearest.Spn}，"
                      + $"相差 {(o.Pts - nearest.Pts) / 512.0:F1} 个 512 tick 量化格";
                throw new InvalidDataException(
                    $"EP_map 条目在 m2ts 里找不到精确对应的 IRAP（按规范报错，不就近取）：{file} / PID 0x{st.Pid:X4} "
                    + $"第 {i} 条 PTS={o.Pts}（{Sec(o.Pts)}s，512 tick key={key}），{ctx}");
            }
            if (ne.Spn <= prevSpn)
                throw new InvalidDataException(
                    $"按 PTS 精确匹配后 SPN 不是严格递增：{file} / PID 0x{st.Pid:X4} 第 {i} 条 SPN={ne.Spn} <= 上一条 {prevSpn}"
                    + $"（PTS={o.Pts}，{Sec(o.Pts)}s）——m2ts 与 CLPI 不是同一份，拒绝写出");
            prevSpn = ne.Spn;

            if (ne.AuBytes <= 0)
                throw new InvalidDataException(
                    $"扫描结果缺少 AU 长度（AuBytes=0），无法计算 I_end_position_offset：{file} / PID 0x{st.Pid:X4} "
                    + $"PTS={o.Pts}（{Sec(o.Pts)}s）SPN={ne.Spn}");

            int end = EndPositionOffset(ne.AuBytes, isUhd);
            matched.Add((o.Pts, ne.Spn, ne.Pts, end));
        }

        // 扫描到的入口点比 EP_map 多：正常（EP_map 只登记作者选择的入口点）
        plan.ScanExtra = scan.Count - old.Count;

        // ---- 分 coarse 组（阈值规则同 tsMuxer buildCoarseInfo / bdmvkit key） ----
        var groups = new List<Group>();
        long lastCoarsePts = long.MinValue;
        long lastSpnBase = long.MinValue;
        int fineIdx = 0;
        for (int i = 0; i < matched.Count; i++)
        {
            var m = matched[i];
            var o = old[i];
            if (!TrySplitPts(m.Pts, out int coarsePts, out int finePts))
                throw new InvalidDataException(
                    $"EP_map 的 PTS 越界（允许 0..2^33-1）：{file} / PID 0x{st.Pid:X4} 第 {i} 条 PTS={m.Pts}；"
                    + "拒绝把 PTS_EP_fine 静默置 0（会让读取端 PTS 回退最多 5.8 秒）");

            long spnBase = m.Spn & ~0x1FFFFL;
            long finePtsExpected = (m.Pts - ((long)(coarsePts & 0x3FFE) << 19)) >> 9;
            if (finePtsExpected != finePts)
                throw new InvalidDataException(
                    $"PTS_EP_fine 与 coarse 不自洽：{file} / PID 0x{st.Pid:X4} 第 {i} 条 PTS={m.Pts} "
                    + $"coarse={coarsePts} → 期望 fine={finePtsExpected}，实际 {finePts}（{Sec(m.Pts)}s）");

            long spnRel = m.Spn - spnBase;
            if (spnRel < 0 || spnRel > 0x1FFFF)
                throw new InvalidDataException(
                    $"SPN 超出 17 位对齐字段：PID 0x{st.Pid:X4} SPN={m.Spn} base={spnBase} rel={spnRel}（{file}）");
            if (m.Spn > uint.MaxValue)
                throw new InvalidDataException($"SPN={m.Spn} 超出 32 位字段（PID 0x{st.Pid:X4}，{file}）");

            if (groups.Count == 0 || (m.Pts >> 19) != lastCoarsePts || spnBase != lastSpnBase)
            {
                groups.Add(new Group { RefFine = fineIdx, Pts14 = coarsePts, Spn = (uint)m.Spn });
                lastCoarsePts = m.Pts >> 19;
                lastSpnBase = spnBase;
            }
            groups[^1].Fines.Add(((int)finePts, (int)spnRel, m.End, o.Angle));
            fineIdx++;
        }

        if (groups.Count > 0xFFFF)
            throw new InvalidDataException(
                $"EP_map 的 coarse 条目 {groups.Count} 条超出 16 位上限（PID 0x{st.Pid:X4}，{file}）");

        // ---- 序列化流块 ----
        var w = new BitWriter();
        w.Write(4 + groups.Count * 8, 32);                  // EP_fine_table_start_address
        foreach (var g in groups)
        {
            w.Write(g.RefFine, 18);
            w.Write(g.Pts14, 14);
            w.Write(g.Spn, 32);                             // 整条 SPN，不预先掩码（与零售盘一致）
        }
        foreach (var g in groups)
            foreach (var f in g.Fines)
            {
                w.Write(f.Angle ? 1 : 0, 1);                // is_angle_change_point（保留原值）
                w.Write(f.End, 3);                          // I_end_position_offset（按 AU 长度分档）
                w.Write(f.Pts11, 11);
                w.Write(f.Spn17, 17);
            }
        w.Align();

        // ---- 记录期望值（回读自检与消息统计用） ----
        plan.CoarseCount = groups.Count;
        for (int i = 0; i < matched.Count; i++)
        {
            var m = matched[i];
            var o = old[i];
            plan.Fines.Add(new PlannedFine(m.Pts, m.Spn, m.ScanPts, m.End, o.Angle));
            if (m.End != o.EndOffset) plan.EndOffsetChanged++;
        }
        plan.Block = w.ToArray();
        return plan;
    }

    private static EpScan.Entry? NearestByPts(IReadOnlyList<EpScan.Entry> scan, long pts)
    {
        EpScan.Entry? best = null;
        long bestDelta = long.MaxValue;
        for (int i = 0; i < scan.Count; i++)
        {
            long d = Math.Abs(scan[i].Pts - pts);
            if (d < bestDelta) { bestDelta = d; best = scan[i]; }
        }
        return best;
    }

    // ================================================================ 回读自检

    /// <summary>
    /// 重建结果回读自检：重新解析输出字节，逐项核对
    /// （条目数 / SPN 单调 / PTS 512 tick 量化窗口 / coarse 表 / EP_stream_type / I_end 分档 /
    ///   is_angle_change_point / SequenceInfo / number_of_source_packets / ClipMark 与扩展段字节守恒 /
    ///   只改动了该改的字节）。任何一项不满足都抛 <see cref="InvalidDataException"/>。
    /// </summary>
    private static void VerifyRebuilt(byte[] bytes, ClpiFile.Model oldModel, List<StreamPlan> plans,
                                      long newTotalPackets, int delta,
                                      bool seqUpdated, uint seqStart45, uint seqEnd45,
                                      long expectStart90, long expectEnd90, string file)
    {
        static InvalidDataException Fail(string what) => new($"CLPI 回读自检失败：{what}");

        ClpiFile.Model model;
        try { model = ClpiFile.Parse(bytes); }
        catch (Exception ex) { throw Fail($"重建后的字节无法重新解析（{file}）：{ex.Message}"); }

        if (model.Version != oldModel.Version) throw Fail($"版本被改动：{oldModel.Version}→{model.Version}（{file}）");
        if (model.CpiAddress != oldModel.CpiAddress) throw Fail($"CPI 地址被改动（{file}）");
        if (bytes.Length != oldModel.Bytes.Length + delta) throw Fail($"文件长度 {bytes.Length} != 原长+delta（{file}）");
        if (model.RecordingRate != oldModel.RecordingRate)
            throw Fail($"TS_recording_rate 被改动：{oldModel.RecordingRate}→{model.RecordingRate}（{file}）");
        if (model.SourcePackets != (uint)newTotalPackets)
            throw Fail($"number_of_source_packets={model.SourcePackets} != 期望 {newTotalPackets}（{file}）");
        if (model.ClipInfoLength != oldModel.ClipInfoLength)
            throw Fail($"ClipInfo 长度被改动（{file}）");
        if (model.Cpi.Count != plans.Count)
            throw Fail($"流数 {model.Cpi.Count} != {plans.Count}（{file}）");

        int cpiEnd = model.CpiAddress + 4 + model.CpiLength;
        if (cpiEnd > bytes.Length) throw Fail($"CPI 段越过文件末尾（{file}）");

        for (int s = 0; s < plans.Count; s++)
        {
            var plan = plans[s];
            var st = model.Cpi[s];
            string where = $"{file} / stream[{s}] pid=0x{plan.Pid:X4}";
            if (st.Pid != plan.Pid) throw Fail($"流 [{s}] 的 PID 变了：0x{st.Pid:X4}（{where}）");
            if (st.EpStreamType != plan.EpStreamType)
                throw Fail($"EP_stream_type={st.EpStreamType}，期望 {plan.EpStreamType}（{where}）");
            if (st.FineCount != plan.Fines.Count)
                throw Fail($"number_of_EP_fine_entries={st.FineCount}，期望 {plan.Fines.Count}（{where}）");
            if (st.CoarseCount != plan.CoarseCount)
                throw Fail($"number_of_EP_coarse_entries={st.CoarseCount}，期望 {plan.CoarseCount}（{where}）");
            if (st.FineOffset != st.BlockStart + 4 + st.CoarseCount * 8)
                throw Fail($"EP_fine_table_start_address 与 coarse 表长度不自洽（{where}）");
            if (st.BlockStart + st.BlockLength > cpiEnd)
                throw Fail($"流块越过 CPI 段末尾（{where}）");

            var got = model.EnumerateFine(st);
            if (got.Count != plan.Fines.Count)
                throw Fail($"回读出的 fine 条目 {got.Count} != {plan.Fines.Count}（{where}）");

            long prevSpn = -1, prevPts = -1;
            for (int i = 0; i < got.Count; i++)
            {
                var (pts, spn, angle, end) = got[i];
                var exp = plan.Fines[i];
                if (pts != exp.Pts)
                    throw Fail($"第 {i} 条 PTS={pts}，期望 {exp.Pts}（{where}）");
                if (spn != exp.Spn)
                    throw Fail($"第 {i} 条 SPN={spn}，期望 {exp.Spn}（{where}）");
                if (end != exp.EndOffset)
                    throw Fail($"第 {i} 条 I_end_position_offset={end}，期望 {exp.EndOffset}（{where}）");
                if (angle != exp.Angle)
                    throw Fail($"第 {i} 条 is_angle_change_point={angle}，期望 {exp.Angle}（{where}）");
                if (exp.ScanPts >= 0 && Math.Abs(exp.ScanPts - pts) >= 512)
                    throw Fail($"第 {i} 条 PTS 与扫描值差 {exp.ScanPts - pts} tick，超出 512 tick 量化窗口（{where}）");
                if (spn <= prevSpn)
                    throw Fail($"第 {i} 条 SPN={spn} 不严格递增（上一条 {prevSpn}）（{where}）");
                if (pts <= prevPts)
                    throw Fail($"第 {i} 条 PTS={pts} 不严格递增（上一条 {prevPts}）（{where}）");
                prevSpn = spn;
                prevPts = pts;
            }

            // coarse 表：ref_to_EP_fine_id 递增、coarse PTS = (PTS>>19)&0x3FFF、coarse SPN = 该组首条的整条 SPN
            for (int g = 0; g < st.Coarse.Count; g++)
            {
                var c = st.Coarse[g];
                int to = g + 1 < st.Coarse.Count ? st.Coarse[g + 1].RefFineId : st.FineCount;
                if (c.RefFineId < 0 || c.RefFineId >= st.FineCount || to <= c.RefFineId)
                    throw Fail($"第 {g} 组 coarse 的 ref_to_EP_fine_id={c.RefFineId} 非法（{where}）");
                long pts = ((long)(c.Pts14 & 0x3FFE) << 19) + ((long)st.Fine[c.RefFineId].Pts11 << 9);
                if (c.Pts14 != (int)((pts >> 19) & 0x3FFF))
                    throw Fail($"第 {g} 组 PTS_EP_coarse={c.Pts14} 与 (PTS>>19)&0x3FFF 不符（{where}）");
                if (c.Spn != (uint)plan.Fines[c.RefFineId].Spn)
                    throw Fail($"第 {g} 组 SPN_EP_coarse={c.Spn} 不是该组首条的整条 SPN "
                               + $"（期望 {plan.Fines[c.RefFineId].Spn}，读取端按 &~0x1FFFF 还原）（{where}）");
            }
        }

        // SequenceInfo
        if (seqUpdated)
        {
            var stcs = model.Sequences.SelectMany(a => a.Stcs).ToList();
            if (stcs.Count == 0) throw Fail($"扫描给了 PTS 范围，但回读时找不到 SequenceInfo（{file}）");
            if (stcs[0].PresentationStart != seqStart45)
                throw Fail($"presentation_start_time={stcs[0].PresentationStart} != {seqStart45}（{file}）");
            if (stcs[^1].PresentationEnd != seqEnd45)
                throw Fail($"presentation_end_time={stcs[^1].PresentationEnd} != {seqEnd45}（{file}）");
            if (Math.Abs((long)stcs[0].PresentationStart * 2 - expectStart90) > 2)
                throw Fail($"presentation_start_time 与首 PTS 不一致（{file}）");
            if (Math.Abs((long)stcs[^1].PresentationEnd * 2 - expectEnd90) > 2)
                throw Fail($"presentation_end_time 与末 PTS+帧步长不一致（{file}）");
        }
        else if (model.Sequences.Count > 0)
        {
            var stcs = model.Sequences.SelectMany(a => a.Stcs).ToList();
            var oldStcs = oldModel.Sequences.SelectMany(a => a.Stcs).ToList();
            for (int i = 0; i < Math.Min(stcs.Count, oldStcs.Count); i++)
                if (stcs[i].PresentationStart != oldStcs[i].PresentationStart
                    || stcs[i].PresentationEnd != oldStcs[i].PresentationEnd)
                    throw Fail($"未给 PTS 范围时应保留原 SequenceInfo，但 presentation time 被改动（{file}）");
        }

        // ClipMark / 扩展段：只平移地址，内容字节必须与原盘完全一致
        void CheckMovedBlock(string name, int oldAddr, int newAddr)
        {
            if (oldAddr <= 0) return;
            if (newAddr != oldAddr + delta)
                throw Fail($"{name} 地址 {newAddr} != 原地址+delta({oldAddr + delta})（{file}）");
            if (oldAddr + 4 > oldModel.Bytes.Length) return;    // 合成的“空块”可以正好落在文件末尾
            int len = (int)((uint)oldModel.Bytes[oldAddr] << 24 | (uint)oldModel.Bytes[oldAddr + 1] << 16
                            | (uint)oldModel.Bytes[oldAddr + 2] << 8 | oldModel.Bytes[oldAddr + 3]);
            int total = 4 + len;
            if (newAddr < 0 || newAddr + total > bytes.Length)
                throw Fail($"{name} 块越过文件末尾（{file}）");
            if (!bytes.AsSpan(newAddr, total).SequenceEqual(oldModel.Bytes.AsSpan(oldAddr, total)))
                throw Fail($"{name} 内容字节与源盘不一致（只应平移地址）（{file}）");
        }
        CheckMovedBlock("ClipMark", oldModel.ClipMarkAddress, model.ClipMarkAddress);
        CheckMovedBlock("扩展段", oldModel.ExtensionAddress, model.ExtensionAddress);

        // CPI 之前的段地址必须不变；CPI 之后的必须整体 +delta
        static int Shifted(bool afterCpi, int oldAddr, int delta) => oldAddr <= 0 ? 0 : (afterCpi ? oldAddr + delta : oldAddr);
        if (model.SequenceInfoAddress != Shifted(oldModel.SequenceInfoAddress > oldModel.CpiAddress, oldModel.SequenceInfoAddress, delta))
            throw Fail($"SequenceInfo 地址被意外改动（{file}）");
        if (model.ProgramInfoAddress != Shifted(oldModel.ProgramInfoAddress > oldModel.CpiAddress,
                                               oldModel.ProgramInfoAddress, delta))
            throw Fail($"ProgramInfo 地址被意外改动（{file}）");

        // 只改动了该改的字节：头部地址表（会被 delta 平移）+ SequenceInfo 的 presentation time 字段 +
        // number_of_source_packets 之外，头部/ClipInfo 必须与源盘逐字节一致
        int headerEnd = oldModel.CpiAddress;
        var allowed = new HashSet<int>();
        for (int i = 8; i < 28; i++) allowed.Add(i);            // seq/prog/cpi/mark/ext 地址表
        for (int i = 56; i < 60; i++) allowed.Add(i);           // number_of_source_packets
        if (seqUpdated)
        {
            var stcs = oldModel.Sequences.SelectMany(a => a.Stcs).ToList();
            if (stcs.Count > 0)
            {
                for (int i = 0; i < 4; i++)
                {
                    allowed.Add(stcs[0].PresentationStartOffset + i);
                    allowed.Add(stcs[^1].PresentationEndOffset + i);
                }
            }
        }
        for (int i = 0; i < headerEnd && i < oldModel.Bytes.Length; i++)
        {
            if (allowed.Contains(i)) continue;
            if (bytes[i] != oldModel.Bytes[i])
                throw Fail($"CLPI 头/ClipInfo 的字节 {i} 被意外改动（{file}）");
        }
    }
}
