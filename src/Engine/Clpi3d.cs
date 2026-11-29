using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 3D 盘 CLPI 扩展块（0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS / 0x00020006 CPI_SS）
/// 的解析、重建与一致性校验。
///
/// <para>规范来源（tsMuxer master，字段级核实）：</para>
/// <list type="bullet">
/// <item>扩展段外层：<c>CLPIParser::composeExtentInfo</c> tsPacket.cpp:1044-1115（写端）与
///   <c>CLPIParser::parseExtensionData</c> :1117-1157（读端）：
///   length(32) + data_block_start_address(32) + reserved(24) + number_of_extensions(8)，
///   然后每块 data_ID(32) + data_block_start_address(32) + data_length(32)（后两者相对扩展段起点）；
///   entries = isDependStream ? 3 : 1 —— 只有 dependent view 才写 ProgramInfo_SS / CPI_SS。</item>
/// <item>0x00020004 Extent_Start_Point：<c>CLPIParser::composeExtentStartPoint</c> :1025-1042 /
///   <c>Extent_Start_Point</c> :1003-1016：length(32) + reserved(16) + number_of_extent_start_points(16)
///   + SPN_extent_start[](32)。写入的是该视图各交织块在<b>本视图流文件</b>里的起始源包序号
///   （tsMuxer 的 interleaveInfo 元素 = 块内记录数，逐项累加；单位 = 192 字节源包，见
///   <c>TSMuxer::finishFileBlock</c> :889-903 的 <c>m_processedBlockSize / 192</c>）。
///   原盘实测（龙之谷 00002/00003.clpi）：条目数 = 该视图 SSIF 交织块数，首项 0，末项 =
///   源包总数 − 末块长度；diff 全部是 32 条记录（6144 字节）的整数倍。</item>
/// <item>0x00020005 ProgramInfo_SS：<c>CLPIParser::composeProgramInfo(writer, isSsExt=true)</c> :626-667 /
///   <c>ProgramInfo_SS</c> :1018-1021：与基础 ProgramInfo 同结构，只包含 stream_coding_type = 0x20（MVC）的流；
///   isSsExt 时补 16 bit padding 对齐 32 位。</item>
/// <item>0x00020006 CPI_SS：<c>CLPIParser::composeCPI(writer, isCPIExt=true)</c> :786-804 ——
///   与基础 CPI 完全同结构（length + reserved/CPI_type + EP_map），只是承载 dependent view 的 EP_map。</item>
/// </list>
///
/// <para>为什么 dependent view 需要单独一套：dependent-view clip 的基础 CPI 长度通常为 0
/// （application_type = 8，MVC dependent view 的 EP_map 在 CPI_SS 里），所以旧的
/// <see cref="ClpiRebuild"/>（只重建基础 CPI）会直接报“没有基础 CPI”。</para>
/// </summary>
public static class Clpi3d
{
    /// <summary>0x00020004 Extent_Start_Point（SSIF 交织块起点表）。</summary>
    public const uint ExtentStartPointId = 0x00020004;

    /// <summary>0x00020005 ProgramInfo_SS（dependent view 的 ProgramInfo）。</summary>
    public const uint ProgramInfoSsId = 0x00020005;

    /// <summary>0x00020006 CPI_SS（dependent view 的 EP_map）。</summary>
    public const uint CpiSsId = 0x00020006;

    /// <summary>m2ts / SSIF 记录长度：4 字节 ATS + 188 字节 TS。</summary>
    private const int RecordSize = 192;

    /// <summary>3D 交织单位：6144 字节 = 32 条 192 字节记录（Extent_Start_Point 的 diff 必须是它的整数倍）。</summary>
    private const int RecordsPerInterleaveUnit = 32;

    // ================================================================ 结果 / 输入

    /// <summary>3D 扩展块重建结果。</summary>
    public sealed class RebuildResult
    {
        public string Summary = "";
        /// <summary>重建输出与源 CLPI 是否逐字节相同。</summary>
        public bool ByteIdentical;
        /// <summary>重建输出的 Extent_Start_Point 条目数 / 值。</summary>
        public int ExtentCount;
        public List<uint> ExtentStartPoints = new();
        /// <summary>重建后 CPI_SS 的条目数（按流汇总）。</summary>
        public int CpiSsFineCount;
        public long OldLength;
        public long NewLength;
        public string OldSha256 = "";
        public string NewSha256 = "";
        public List<string> Warnings = new();
    }

    /// <summary>3D 扩展块重建输入（各项为 null 时保留源 CLPI 里的原字节）。</summary>
    public sealed class RebuildInput
    {
        /// <summary>新的 Extent_Start_Point（该视图各 extent 起始源包序号）。</summary>
        public IReadOnlyList<uint>? ExtentStartPoints;

        /// <summary>dependent view 的 EP 扫描结果（PID → 入口点）；给定时用 <see cref="ClpiRebuild"/> 重建 CPI_SS。</summary>
        public IReadOnlyDictionary<ushort, List<EpScan.Entry>>? SsScan;

        /// <summary>是否重新序列化 ProgramInfo_SS（默认 true；解析 → 再序列化应与原字节完全一致）。</summary>
        public bool RebuildProgramInfoSs = true;

        /// <summary>重建结果必须与源 CLPI 逐字节相同（否则抛异常；用于原盘往返验收）。</summary>
        public bool RequireByteIdentical;
    }

    // ================================================================ Extent_Start_Point 换算

    /// <summary>
    /// 把 SSIF 的交织块表换算成某个视图的 Extent_Start_Point（该视图流文件里的起始源包序号）：
    /// 按文件顺序累加该视图各块的长度（记录数），第 i 个 extent 的起点 = 前 i 个块长度之和。
    /// 条目数 = 该视图块数；末项 = 该视图源包总数 − 末块长度（与零售盘实测一致）。
    /// </summary>
    /// <param name="blocks">按文件顺序的块表（Dep=true 为 dependent 视图块，Len=块内记录数）。</param>
    /// <param name="depView">true 取 dependent 视图的块，false 取 base 视图的块。</param>
    /// <param name="sourcePackets">该视图流文件的总记录数（用于校验末项/越界）。</param>
    /// <param name="fileForError">错误消息里的文件名。</param>
    public static List<uint> ExtentsFromBlocks(IReadOnlyList<(bool Dep, long Len)> blocks, bool depView,
                                               long sourcePackets, string fileForError)
    {
        if (blocks == null || blocks.Count == 0)
            throw new InvalidDataException($"SSIF 块表为空，无法换算 Extent_Start_Point：{fileForError}");
        var starts = new List<uint>();
        long cum = 0;
        long viewPackets = 0;
        foreach (var b in blocks)
        {
            if (b.Dep != depView) continue;
            if (b.Len <= 0)
                throw new InvalidDataException($"SSIF 块表里有长度 {b.Len} 的块，无法换算 Extent_Start_Point：{fileForError}");
            if (cum > uint.MaxValue)
                throw new InvalidDataException(
                    $"Extent_Start_Point 的起始 SPN {cum:N0} 超出 32 位字段：{fileForError}");
            starts.Add((uint)cum);
            cum += b.Len;
            viewPackets += b.Len;
        }
        if (starts.Count == 0)
            throw new InvalidDataException($"SSIF 块表里没有{(depView ? " dependent " : " base ")}视图块：{fileForError}");
        if (sourcePackets > 0 && viewPackets != sourcePackets)
            throw new InvalidDataException(
                $"SSIF 的{(depView ? " dependent " : " base ")}视图块合计 {viewPackets:N0} 包 ≠ 该视图源包总数 {sourcePackets:N0}：{fileForError}");
        return starts;
    }

    /// <summary>
    /// 校验 Extent_Start_Point 的内部一致性（首项 0 / 严格递增 / diff 为 32 条记录整数倍 /
    /// 起点不越过源包总数）。返回空列表表示通过，否则返回问题描述。
    /// </summary>
    public static List<string> ValidateExtentStartPoints(IReadOnlyList<uint> starts, long sourcePackets)
    {
        var problems = new List<string>();
        if (starts.Count == 0)
        {
            problems.Add("Extent_Start_Point 条目数为 0");
            return problems;
        }
        if (starts[0] != 0) problems.Add($"首项 SPN 应为 0，实际 {starts[0]}");
        long prev = -1;
        for (int i = 0; i < starts.Count; i++)
        {
            long s = starts[i];
            if (s <= prev)
            {
                problems.Add($"第 {i} 项 SPN={s:N0} 不是严格递增（上一项 {prev:N0}）");
                break;
            }
            if (i > 0 && (s - prev) % RecordsPerInterleaveUnit != 0)
                problems.Add($"第 {i} 项与上一项的间隔 {s - prev:N0} 包不是 6144 字节（{RecordsPerInterleaveUnit} 条记录）的整数倍");
            prev = s;
        }
        if (sourcePackets > 0 && starts[^1] >= sourcePackets)
            problems.Add($"末项 SPN={starts[^1]:N0} 不应 ≥ 源包总数 {sourcePackets:N0}");
        return problems;
    }

    // ================================================================ 序列化（0x00020004 / 0x00020005 / 0x00020006）

    /// <summary>
    /// 序列化 0x00020004 Extent_Start_Point 的块数据（含自身 4 字节 length 字段）：
    /// length(32) + reserved(16) + number_of_extent_start_points(16) + SPN_extent_start[](32)。
    /// </summary>
    public static byte[] BuildExtentStartPoint(IReadOnlyList<uint> starts)
    {
        if (starts.Count > 0xFFFF)
            throw new InvalidDataException($"Extent_Start_Point 条目数 {starts.Count} 超出 16 位上限");
        var bytes = new byte[8 + starts.Count * 4];
        void W32(int at, uint v)
        {
            bytes[at] = (byte)(v >> 24); bytes[at + 1] = (byte)(v >> 16);
            bytes[at + 2] = (byte)(v >> 8); bytes[at + 3] = (byte)v;
        }
        W32(0, (uint)(bytes.Length - 4));                    // length（不含自身）
        bytes[4] = 0; bytes[5] = 0;                          // reserved_for_future_use(16)
        bytes[6] = (byte)(starts.Count >> 8); bytes[7] = (byte)starts.Count;
        for (int i = 0; i < starts.Count; i++) W32(8 + i * 4, starts[i]);
        return bytes;
    }

    /// <summary>
    /// 重新序列化 0x00020005 ProgramInfo_SS（含自身 4 字节 length 字段）：
    /// length(32) + reserved(8) + number_of_program_sequences(8) + 每个 sequence
    /// （SPN_program_sequence_start(32) + program_map_PID(16) + number_of_streams(8) + reserved(8)
    ///   + 每流 pid(16) + stream_coding_info(原样字节)）+ 16 bit padding 对齐 32 位。
    /// 流属性字节从源 CLPI 原样搬运（dependent view 只有 MVC 流，属性由盘上 Authoring 决定）。
    /// </summary>
    private static byte[] BuildProgramInfoSs(byte[] src, ClpiFile.ProgramInfoSsBlock model, int absStart, string file)
    {
        var body = new List<byte>(64);
        void A8(byte v) => body.Add(v);
        void A16(ushort v) { body.Add((byte)(v >> 8)); body.Add((byte)v); }
        void A32(uint v) { body.Add((byte)(v >> 24)); body.Add((byte)(v >> 16)); body.Add((byte)(v >> 8)); body.Add((byte)v); }

        A32(0);                                              // length 占位
        A8(0);                                               // reserved_for_word_align
        if (model.Sequences.Count > 0xFF)
            throw new InvalidDataException($"ProgramInfo_SS 的 program_sequence 数 {model.Sequences.Count} 超出 8 位上限：{file}");
        A8((byte)model.Sequences.Count);
        foreach (var ps in model.Sequences)
        {
            A32(ps.SpnProgramSequenceStart);
            A16(ps.ProgramMapPid);
            if (ps.Streams.Count > 0xFF)
                throw new InvalidDataException($"ProgramInfo_SS 的流数 {ps.Streams.Count} 超出 8 位上限：{file}");
            A8((byte)ps.Streams.Count);
            A8(0);                                           // reserved_for_future_use
            foreach (var st in ps.Streams)
            {
                if (st.CodingInfoLength <= 0 || st.CodingOffset < 0 || st.CodingOffset + st.CodingInfoLength > src.Length)
                    throw new InvalidDataException(
                        $"ProgramInfo_SS 的 stream_coding_info 越界（PID 0x{st.Pid:X4}）：{file}");
                A16(st.Pid);
                A8((byte)st.CodingInfoLength);
                for (int i = 0; i < st.CodingInfoLength; i++) A8(src[st.CodingOffset + i]);
            }
        }
        // tsMuxer composeProgramInfo(isSsExt=true) :663-664：位流未对齐 32 位时补 16 bit。
        while ((absStart + body.Count) % 4 != 0) A8(0);

        int len = body.Count - 4;
        body[0] = (byte)(len >> 24); body[1] = (byte)(len >> 16);
        body[2] = (byte)(len >> 8); body[3] = (byte)len;
        return body.ToArray();
    }

    /// <summary>
    /// 重建 0x00020006 CPI_SS：EP_map 结构/规则与基础 CPI 相同（coarse 分组、PTS/SPN 位域、
    /// I_end_position_offset 分档全部复用 <see cref="ClpiRebuild"/>），只是入口点来自 dependent 流扫描。
    /// </summary>
    private static byte[] BuildCpiSs(byte[] src, ClpiFile.Model model, ClpiFile.CpiSegment ss,
                                     IReadOnlyDictionary<ushort, List<EpScan.Entry>> scan, int absStart, string file)
    {
        if (ss.Length == 0)
            throw new InvalidDataException($"CPI_SS 长度为 0，没有可重建的 EP_map：{file}");
        var codingByPid = new Dictionary<ushort, byte>();
        if (model.ProgramInfoSs != null)
            foreach (var ps in model.ProgramInfoSs.Sequences)
                foreach (var st in ps.Streams)
                    codingByPid.TryAdd(st.Pid, st.Coding);

        var plans = new List<ClpiRebuild.StreamPlan>();
        foreach (var st in ss.Streams)
        {
            var oldFines = model.EnumerateFine(st);
            if (oldFines.Count != st.FineCount)
                throw new InvalidDataException(
                    $"CPI_SS 结构不自洽：PID 0x{st.Pid:X4} 的 coarse 表覆盖 {oldFines.Count} 条，"
                    + $"但 number_of_EP_fine_entries={st.FineCount}：{file}");
            if (scan == null || !scan.TryGetValue(st.Pid, out var list) || list == null)
                throw new InvalidDataException(
                    $"CPI_SS 的 PID 0x{st.Pid:X4} 没有 dependent 流扫描结果，无法重建 EP_map：{file}");
            int epType = ClpiFile.EpStreamTypeForCoding(codingByPid.GetValueOrDefault(st.Pid, (byte)0));
            if (epType == 0) epType = st.EpStreamType != 0 ? st.EpStreamType : 1;
            plans.Add(ClpiRebuild.BuildStream(st, oldFines, list, epType, model.IsUhd, file));
        }
        var cpi = ClpiRebuild.SerializeCpi(plans);
        // tsMuxer composeCPI(isCPIExt=true) :800-801：位流未对齐 32 位时补 16 bit。
        if ((absStart + cpi.Length) % 4 != 0)
        {
            var padded = new byte[cpi.Length + 2];
            Buffer.BlockCopy(cpi, 0, padded, 0, cpi.Length);
            cpi = padded;
        }
        return cpi;
    }

    // ================================================================ 扩展段组装

    /// <summary>组装整个扩展数据段（length + data_block_start_address + 块表 + 各块数据体）。</summary>
    private static byte[] BuildExtension(byte[] src, ClpiFile.Model model, int absStart,
                                         RebuildInput input, string file, out List<uint> extentStarts)
    {
        var blocks = model.ExtensionBlocks;
        if (blocks.Count == 0)
            throw new InvalidDataException($"CLPI 没有扩展段块，无法重建 3D 扩展块：{file}");
        if (blocks.Count > 0xFF)
            throw new InvalidDataException($"扩展段的块数 {blocks.Count} 超出 8 位上限：{file}");

        int headerLen = 12 + blocks.Count * 12;
        var bodies = new byte[blocks.Count][];
        var ids = new uint[blocks.Count];
        extentStarts = new List<uint>();
        int addr = headerLen;
        for (int i = 0; i < blocks.Count; i++)
        {
            var blk = blocks[i];
            ids[i] = blk.Id;
            int blockAbs = absStart + addr;
            byte[] body;
            if (blk.Id == ExtentStartPointId && input.ExtentStartPoints != null)
            {
                extentStarts = new List<uint>(input.ExtentStartPoints);
                body = BuildExtentStartPoint(extentStarts);
            }
            else if (blk.Id == ProgramInfoSsId && input.RebuildProgramInfoSs && model.ProgramInfoSs != null)
            {
                body = BuildProgramInfoSs(src, model.ProgramInfoSs, blockAbs, file);
            }
            else if (blk.Id == CpiSsId && input.SsScan != null && model.CpiSs != null)
            {
                body = BuildCpiSs(src, model, model.CpiSs, input.SsScan, blockAbs, file);
            }
            else
            {
                // 原样保留（不认识的 data_ID / 调用方没要求重建的块）
                body = new byte[blk.DataLength];
                Buffer.BlockCopy(src, blk.Address, body, 0, blk.DataLength);
            }
            bodies[i] = body;
            addr += body.Length;
        }
        if (model.ExtentStartPoint != null && input.ExtentStartPoints == null)
            extentStarts = new List<uint>(model.ExtentStartPoint.Spn);

        int totalLen = addr;
        var ext = new byte[totalLen];
        void W32(int at, uint v)
        {
            ext[at] = (byte)(v >> 24); ext[at + 1] = (byte)(v >> 16);
            ext[at + 2] = (byte)(v >> 8); ext[at + 3] = (byte)v;
        }
        W32(0, (uint)(totalLen - 4));                        // length（不含自身）
        W32(4, (uint)headerLen);                             // data_block_start_address
        ext[8] = 0; ext[9] = 0; ext[10] = 0;                 // reserved_for_word_align(24)
        ext[11] = (byte)blocks.Count;                        // number_of_extensions
        int a = headerLen;
        for (int i = 0; i < blocks.Count; i++)
        {
            W32(12 + i * 12, ids[i]);
            W32(12 + i * 12 + 4, (uint)a);
            W32(12 + i * 12 + 8, (uint)bodies[i].Length);
            Buffer.BlockCopy(bodies[i], 0, ext, a, bodies[i].Length);
            a += bodies[i].Length;
        }
        return ext;
    }

    // ================================================================ 重建入口

    /// <summary>
    /// 重建 CLPI 的 3D 扩展块（0x00020004/5/6）并落盘。
    /// <para>
    /// 只改扩展段本身；ClipInfo / SequenceInfo / ProgramInfo（基础）/ 基础 CPI / ClipMark 原样保留，
    /// 因此对“dependent 流与 SSIF 块表都没变”的场景（--inject3d 重建 SSIF 后 dependent 视图不变）
    /// 重建结果应与源 CLPI <b>逐字节相同</b> —— 这也是本实现的回归判据。
    /// </para>
    /// </summary>
    /// <exception cref="InvalidDataException">结构非法 / 扫描对不上 / RequireByteIdentical 但字节不同。</exception>
    public static RebuildResult Rebuild(string srcClpi, string dstClpi, RebuildInput? input = null)
    {
        input ??= new RebuildInput();
        string file = Path.GetFileName(srcClpi);
        var src = File.ReadAllBytes(srcClpi);
        var model = ClpiFile.Parse(src);
        if (model.ExtensionAddress <= 0)
            throw new InvalidDataException($"CLPI 没有扩展段（0x00020004/5/6 都不存在）：{file}");
        int extStart = model.ExtensionAddress;
        long oldExtEnd = extStart + 4L + model.ExtensionLength;
        if (oldExtEnd != src.Length)
            throw new InvalidDataException(
                $"扩展段不是文件的最后一段（扩展段结束 {oldExtEnd:N0} ≠ 文件长度 {src.Length:N0}），暂不支持重建：{file}");

        // 前置校验：调用方给了什么，就必须真的存在对应的块
        if (input.SsScan != null && (model.CpiSs == null || model.ProgramInfoSs == null))
            throw new InvalidDataException(
                $"CLPI 没有 CPI_SS / ProgramInfo_SS（application_type={model.ApplicationType}，不是 dependent-view CLPI），"
                + $"无法用 dependent 流扫描重建：{file}");
        if (input.ExtentStartPoints != null && model.ExtentStartPoint == null)
            throw new InvalidDataException($"CLPI 没有 0x00020004 Extent_Start_Point：{file}");

        var ext = BuildExtension(src, model, extStart, input, file, out var extentStarts);
        int newLen = checked((int)(extStart + (long)ext.Length));
        var result = new byte[newLen];
        Buffer.BlockCopy(src, 0, result, 0, extStart);       // 扩展段之前原样保留
        Buffer.BlockCopy(ext, 0, result, extStart, ext.Length);
        // 扩展段地址没变（保持原布局）；若源头部没有地址则回填（本实现只在扩展段存在时走到这里）
        if (model.ExtensionAddress != extStart)
            ClpiRebuildW32(result, 24, (uint)extStart);

        // ---------------- 回读自检 ----------------
        ClpiFile.Model back;
        try { back = ClpiFile.Parse(result); }
        catch (Exception ex)
        {
            throw new InvalidDataException($"重建后的 CLPI 无法重新解析（{file}）：{ex.Message}");
        }
        var rr = new RebuildResult
        {
            ExtentCount = extentStarts.Count,
            ExtentStartPoints = extentStarts,
            OldLength = src.Length,
            NewLength = result.Length,
            OldSha256 = Convert.ToHexString(SHA256.HashData(src)),
            NewSha256 = Convert.ToHexString(SHA256.HashData(result)),
        };

        foreach (var p in ValidateExtentStartPoints(extentStarts, model.SourcePackets))
            throw new InvalidDataException($"Extent_Start_Point 自检失败：{p}（{file}）");

        // 扩展块：逐项核对回读结果与输入
        if (back.ExtentStartPoint != null && !back.ExtentStartPoint.Spn.SequenceEqual(extentStarts))
            throw new InvalidDataException($"回读的 Extent_Start_Point 与期望不一致：{file}");
        if (input.RebuildProgramInfoSs && model.ProgramInfoSs != null && input.SsScan != null)
        {
            if (back.ProgramInfoSs == null || back.ProgramInfoSs.Sequences.Count != model.ProgramInfoSs.Sequences.Count)
                throw new InvalidDataException($"回读的 ProgramInfo_SS 与源不一致：{file}");
        }
        if (input.SsScan != null && model.CpiSs != null)
        {
            if (back.CpiSs == null || back.CpiSs.Streams.Count != model.CpiSs.Streams.Count)
                throw new InvalidDataException($"回读的 CPI_SS 流数不正确：{file}");
            int fine = 0;
            for (int s = 0; s < back.CpiSs.Streams.Count; s++)
            {
                var stb = back.CpiSs.Streams[s];
                var sto = model.CpiSs.Streams[s];
                if (stb.Pid != sto.Pid)
                    throw new InvalidDataException($"回读的 CPI_SS 第 {s} 流 PID 变了：{file}");
                var got = back.EnumerateFine(stb);
                if (got.Count != stb.FineCount)
                    throw new InvalidDataException($"回读的 CPI_SS 第 {s} 流条目数不自洽：{file}");
                long prevSpn = -1, prevPts = -1;
                for (int i = 0; i < got.Count; i++)
                {
                    if (got[i].Spn <= prevSpn)
                        throw new InvalidDataException($"回读的 CPI_SS 第 {s} 流第 {i} 条 SPN 不是严格递增：{file}");
                    if (got[i].Pts <= prevPts)
                        throw new InvalidDataException($"回读的 CPI_SS 第 {s} 流第 {i} 条 PTS 不是严格递增：{file}");
                    if (got[i].Spn >= model.SourcePackets)
                        throw new InvalidDataException($"回读的 CPI_SS 第 {s} 流第 {i} 条 SPN={got[i].Spn} 越过源包总数：{file}");
                    prevSpn = got[i].Spn;
                    prevPts = got[i].Pts;
                }
                fine += got.Count;
            }
            rr.CpiSsFineCount = fine;
        }

        // 扩展段之前必须逐字节保留
        for (int i = 0; i < extStart; i++)
            if (result[i] != src[i])
                throw new InvalidDataException($"扩展段之前的字节 {i} 被意外改动（{file}）");

        rr.ByteIdentical = result.Length == src.Length && result.AsSpan().SequenceEqual(src);
        if (input.RequireByteIdentical && !rr.ByteIdentical)
        {
            int first = 0;
            while (first < Math.Min(result.Length, src.Length) && result[first] == src[first]) first++;
            throw new InvalidDataException(
                $"重建结果与原 CLPI 不是逐字节相同（首个差异 offset {first:N0}，长度 {src.Length:N0} → {result.Length:N0}）：{file}");
        }

        File.WriteAllBytes(dstClpi, result);

        var sb = new StringBuilder();
        sb.Append($"3D 扩展块重建：{model.ExtensionBlocks.Count} 块");
        sb.Append($"（Extent_Start_Point {extentStarts.Count} 条");
        if (rr.CpiSsFineCount > 0) sb.Append($" / CPI_SS {rr.CpiSsFineCount} 条");
        sb.Append($"），{src.Length:N0}→{result.Length:N0} 字节");
        sb.Append(rr.ByteIdentical ? "；与原 CLPI 逐字节相同 ✓" : "；与原 CLPI 有差异");
        rr.Summary = sb.ToString();
        return rr;
    }

    private static void ClpiRebuildW32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    /// <summary>
    /// 只更新 Extent_Start_Point（注入后 SSIF 块边界变化时用于 base clip 的 CLPI）。
    /// 其它扩展块原样保留；条目数变化时扩展段长度按需伸缩。
    /// </summary>
    public static RebuildResult UpdateExtentStartPoint(string clpiPath, string dstPath, IReadOnlyList<uint> starts)
        => Rebuild(clpiPath, dstPath, new RebuildInput { ExtentStartPoints = starts });

    // ================================================================ dump / 校验

    /// <summary>dump / 校验结果：报告文本 + 发现的问题数（0 = 通过）。</summary>
    public sealed class DumpResult
    {
        public string Text = "";
        public int Problems;
        /// <summary>这次 dump 是否做了 dependent 流重建往返，以及是否逐字节相同。</summary>
        public bool RoundTripAttempted;
        public bool RoundTripByteIdentical;
    }

    private static string Hex(uint v) => $"0x{v:X8}";

    /// <summary>
    /// dump 三个扩展块并做内部一致性校验；<paramref name="ssifPath"/> 给定时额外与 SSIF 实际块表交叉校验；
    /// dependent-view CLPI 且能找到同名 dependent m2ts 时，还会做一次“扫描 + 重建 + 逐字节对拍”。
    /// </summary>
    public static DumpResult Dump(string clpiPath, string? ssifPath)
    {
        var result = new DumpResult();
        var model = ClpiFile.Parse(clpiPath);
        var sb = new StringBuilder();
        sb.AppendLine("== CLPI 3D 扩展块 dump / 校验 ==");
        sb.AppendLine($"CLPI        : {clpiPath}（{model.Bytes.Length:N0} 字节）");
        sb.AppendLine($"版本/类型   : {model.Version}  clip_stream_type={model.ClipStreamType}  "
                      + $"application_type={model.ApplicationType}"
                      + (model.IsDependentView ? "（MVC dependent view）" : "（主视图 / 非 dependent view）"));
        sb.AppendLine($"ClipInfo    : TS_recording_rate={model.RecordingRate:N0}  "
                      + $"number_of_source_packets={model.SourcePackets:N0}");
        sb.AppendLine($"段地址      : SequenceInfo={model.SequenceInfoAddress}  ProgramInfo={model.ProgramInfoAddress}  "
                      + $"CPI={model.CpiAddress}  ClipMark={model.ClipMarkAddress}  Extension={model.ExtensionAddress}");
        sb.AppendLine($"基础 CPI    : 长度 {model.CpiLength:N0}"
                      + (model.CpiAddress <= 0 ? "（无 CPI 段地址）"
                         : model.CpiLength == 0 ? "（depend-view CLPI 允许为 0，EP_map 在 CPI_SS 里）" : $"（{model.Cpi.Count} 流）"));
        sb.AppendLine();

        if (model.ExtensionAddress <= 0 || model.ExtensionBlocks.Count == 0)
        {
            sb.AppendLine("扩展段      : 无（0x00020004/5/6 都不存在）");
            sb.AppendLine();
            sb.AppendLine("== 结论：该 CLPI 没有 3D 扩展块（普通 2D clip 或非 3D 结构） ==");
            result.Text = sb.ToString();
            return result;
        }

        sb.AppendLine($"扩展段      : 长度 {model.ExtensionLength:N0}  data_block_start_address={model.ExtensionDataBlockStart}  "
                      + $"number_of_extensions={model.ExtensionBlocks.Count}");
        foreach (var b in model.ExtensionBlocks)
            sb.AppendLine($"  ID={Hex(b.Id)}  addr={b.Address:N0}  len={b.DataLength:N0}"
                          + (b.Id == ExtentStartPointId ? "  Extent_Start_Point"
                             : b.Id == ProgramInfoSsId ? "  ProgramInfo_SS"
                             : b.Id == CpiSsId ? "  CPI_SS" : "  （未知块，原样保留）"));
        sb.AppendLine();

        int problems = 0;
        void Check(string what, List<string> errs)
        {
            if (errs.Count == 0)
            {
                sb.AppendLine($"  校验      : ✓ {what}");
                return;
            }
            problems += errs.Count;
            sb.AppendLine($"  校验      : ✗ {what}（{errs.Count} 处）");
            foreach (var e in errs) sb.AppendLine("    - " + e);
        }

        // ---------------- 0x00020004 ----------------
        sb.AppendLine("-- 0x00020004 Extent_Start_Point --");
        if (model.ExtentStartPoint == null)
        {
            sb.AppendLine("  无此块");
        }
        else
        {
            var es = model.ExtentStartPoint;
            var spn = es.Spn;
            sb.AppendLine($"  数据体      : offset={es.Offset:N0}  len={es.DataLength:N0}  length字段={es.InnerLength:N0}");
            sb.AppendLine($"  条目数      : {spn.Count:N0}（SPN_extent_start，单位 = 192 字节源包；"
                          + "该视图各 extent 在其自身流文件里的起始 SPN）");
            if (spn.Count > 0)
            {
                long minGap = long.MaxValue, maxGap = 0;
                for (int i = 1; i < spn.Count; i++)
                {
                    long d = (long)spn[i] - spn[i - 1];
                    if (d < minGap) minGap = d;
                    if (d > maxGap) maxGap = d;
                }
                long lastLen = model.SourcePackets - spn[^1];
                sb.AppendLine($"  首/末项     : {spn[0]:N0} / {spn[^1]:N0}"
                              + (model.SourcePackets > 0
                                  ? $"（末项 + 末 extent {lastLen:N0} = 源包总数 {model.SourcePackets:N0}）"
                                  : ""));
                if (spn.Count > 1)
                    sb.AppendLine($"  相邻间隔    : min {minGap:N0} / max {maxGap:N0} 包"
                                  + $"（≈ {minGap / (double)RecordsPerInterleaveUnit:N1}~{maxGap / (double)RecordsPerInterleaveUnit:N1} 个 6144 字节单位）");
            }
            Check("0x00020004：首项为 0 / 严格递增 / 间隔为 6144 字节整数倍 / 起点不越过源包总数",
                ValidateExtentStartPoints(spn, model.SourcePackets));
        }
        sb.AppendLine();

        // ---------------- 0x00020005 ----------------
        sb.AppendLine("-- 0x00020005 ProgramInfo_SS --");
        if (model.ProgramInfoSs == null)
        {
            sb.AppendLine("  无此块"
                          + (model.IsDependentView ? "（⚠ dependent-view CLPI 缺 ProgramInfo_SS）"
                             : "（application_type≠8 的主视图 CLPI 只写 Extent_Start_Point，tsMuxer composeExtentInfo:1057）"));
        }
        else
        {
            var ps = model.ProgramInfoSs;
            sb.AppendLine($"  数据体      : offset={ps.Offset:N0}  len={ps.DataLength:N0}  length字段={ps.InnerLength:N0}");
            var ssProblems = new List<string>();
            if (ps.Sequences.Count != 1) ssProblems.Add($"program_sequence 数应为 1，实际 {ps.Sequences.Count}");
            foreach (var seq in ps.Sequences)
                foreach (var st in seq.Streams)
                    if (st.Coding != 0x20)
                        ssProblems.Add($"PID 0x{st.Pid:X4} 的 coding=0x{st.Coding:X2} 不是 MVC（0x20）——ProgramInfo_SS 只应含 MVC 流");
            foreach (var seq in ps.Sequences)
            {
                sb.AppendLine($"  sequence    : SPN={seq.SpnProgramSequenceStart:N0}  program_map_PID=0x{seq.ProgramMapPid:X4}  "
                              + $"流 {seq.Streams.Count} 条");
                foreach (var st in seq.Streams)
                {
                    sb.AppendLine($"    stream    : PID=0x{st.Pid:X4}  coding=0x{st.Coding:X2}"
                                  + (st.Coding == 0x20 ? "（MVC dependent video）" : "")
                                  + $"  coding_info={st.CodingInfoLength:N0} 字节");
                    int attr = st.CodingOffset + 1;
                    if (st.CodingInfoLength >= 2 && attr + 1 < model.Bytes.Length)
                        sb.AppendLine($"                 video_format={(model.Bytes[attr] >> 4) & 0x0F}  "
                                      + $"frame_rate_index={model.Bytes[attr] & 0x0F}  aspect={model.Bytes[attr + 1] >> 4}");
                }
            }
            Check("0x00020005：1 个 program_sequence、只含 MVC（0x20）流", ssProblems);
        }
        sb.AppendLine();

        // ---------------- 0x00020006 ----------------
        sb.AppendLine("-- 0x00020006 CPI_SS --");
        if (model.CpiSs == null)
        {
            sb.AppendLine("  无此块"
                          + (model.IsDependentView ? "（⚠ dependent-view CLPI 缺 CPI_SS）"
                             : "（application_type≠8 的主视图 CLPI 不写 CPI_SS）"));
        }
        else
        {
            var ss = model.CpiSs;
            sb.AppendLine($"  数据体      : offset={ss.Address:N0}  len={ss.Length:N0}（含 4 字节 length）  CPI_type={ss.Type}");
            var cpiProblems = new List<string>();
            if (ss.Type != 1) cpiProblems.Add($"CPI_type={ss.Type} 不是 EP_map（1）");
            if (ss.Length == 0) cpiProblems.Add("CPI_SS 长度为 0");
            sb.AppendLine($"  stream 数   : {ss.Streams.Count}");
            foreach (var st in ss.Streams)
            {
                sb.AppendLine($"    stream    : PID=0x{st.Pid:X4}  EP_stream_type={st.EpStreamType}  "
                              + $"coarse={st.CoarseCount:N0}  fine={st.FineCount:N0}  block_start={st.BlockStart:N0}");
                var got = model.EnumerateFine(st);
                if (got.Count != st.FineCount)
                    cpiProblems.Add($"PID 0x{st.Pid:X4}：coarse 表覆盖 {got.Count} 条 ≠ number_of_EP_fine_entries={st.FineCount}");
                long prevSpn = -1, prevPts = -1;
                for (int i = 0; i < got.Count; i++)
                {
                    if (got[i].Spn <= prevSpn)
                    {
                        cpiProblems.Add($"PID 0x{st.Pid:X4} 第 {i} 条 SPN={got[i].Spn} 不是严格递增（上一条 {prevSpn}）");
                        break;
                    }
                    if (got[i].Pts <= prevPts)
                    {
                        cpiProblems.Add($"PID 0x{st.Pid:X4} 第 {i} 条 PTS={got[i].Pts} 不是严格递增（上一条 {prevPts}）");
                        break;
                    }
                    if (model.SourcePackets > 0 && got[i].Spn >= model.SourcePackets)
                    {
                        cpiProblems.Add($"PID 0x{st.Pid:X4} 第 {i} 条 SPN={got[i].Spn} ≥ 源包总数 {model.SourcePackets}");
                        break;
                    }
                    prevSpn = got[i].Spn;
                    prevPts = got[i].Pts;
                }
                if (got.Count > 0)
                    sb.AppendLine($"    条目      : PTS {got[0].Pts:N0}…{got[^1].Pts:N0}（90kHz，"
                                  + $"{got[0].Pts / 90000.0:F3}s…{got[^1].Pts / 90000.0:F3}s）  "
                                  + $"SPN {got[0].Spn:N0}…{got[^1].Spn:N0}");
                var tierHist = new SortedDictionary<int, int>();
                foreach (var f in got)
                    if (f.EndOffset > 0) tierHist[f.EndOffset] = tierHist.GetValueOrDefault(f.EndOffset) + 1;
                if (tierHist.Count > 0)
                    sb.AppendLine($"    I_end 分档: {string.Join(", ", tierHist.Select(kv => $"{kv.Key}:{kv.Value}"))}");
                // coarse 表自洽：ref_to_EP_fine_id 递增、PTS_EP_coarse 与首个 fine 的 PTS 一致
                for (int g = 0; g < st.Coarse.Count; g++)
                {
                    var c = st.Coarse[g];
                    int to = g + 1 < st.Coarse.Count ? st.Coarse[g + 1].RefFineId : st.FineCount;
                    if (c.RefFineId < 0 || c.RefFineId >= st.FineCount || to <= c.RefFineId)
                    {
                        cpiProblems.Add($"第 {g} 组 coarse 的 ref_to_EP_fine_id={c.RefFineId} 非法");
                        break;
                    }
                    long pts = ((long)(c.Pts14 & 0x3FFE) << 19) + ((long)st.Fine[c.RefFineId].Pts11 << 9);
                    if (c.Pts14 != (int)((pts >> 19) & 0x3FFF))
                    {
                        cpiProblems.Add($"第 {g} 组 PTS_EP_coarse={c.Pts14} 与首个 fine 条目的 PTS 不符");
                        break;
                    }
                }
            }
            Check("0x00020006：CPI_type=1 / 条目 SPN、PTS 严格递增 / coarse 表自洽 / 不越过源包总数", cpiProblems);
        }
        sb.AppendLine();

        // ---------------- SSIF 交叉校验 ----------------
        string? ssif = ssifPath;
        if (ssif == null)
        {
            // 自动发现：同名 SSIF（base clip）或 STREAM/SSIF 下唯一的 SSIF（dependent clip 一般只有一个 3D 正片）
            try
            {
                var bdmv = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(clpiPath)));
                var ssifDir = bdmv == null ? null : Path.Combine(bdmv, "STREAM", "SSIF");
                if (ssifDir != null && Directory.Exists(ssifDir))
                {
                    var same = Path.Combine(ssifDir, Path.GetFileNameWithoutExtension(clpiPath) + ".ssif");
                    if (File.Exists(same)) ssif = same;
                    else
                    {
                        var all = Directory.GetFiles(ssifDir, "*.ssif");
                        if (all.Length == 1) ssif = all[0];
                    }
                }
            }
            catch { /* 找不到就不做交叉校验 */ }
        }

        if (ssif != null && File.Exists(ssif) && model.ExtentStartPoint != null)
        {
            sb.AppendLine($"-- 与 SSIF 实际交织块表交叉校验：{ssif} --");
            try
            {
                var layout = SsifRebuilder.Analyze(ssif, null);
                int nBase = layout.BaseBlocks, nDep = layout.DepBlocks;
                int nExpect = model.IsDependentView ? nDep : nBase;
                sb.AppendLine($"  SSIF        : {layout.TotalPackets:N0} 包 = base {layout.BasePackets:N0}（{nBase:N0} 块）"
                              + $" + dep {layout.DepPackets:N0}（{nDep:N0} 块），严格交替={layout.AlternationOk}");
                var expected = ExtentsFromBlocks(layout.Blocks, model.IsDependentView, 0, ssif);
                var errs = new List<string>();
                if (model.ExtentStartPoint.Spn.Count != nExpect)
                    errs.Add($"Extent_Start_Point 条目数 {model.ExtentStartPoint.Spn.Count:N0} ≠ SSIF "
                             + $"{(model.IsDependentView ? "dep" : "base")} 块数 {nExpect:N0}");
                else
                {
                    int bad = 0;
                    int firstBad = -1;
                    for (int i = 0; i < expected.Count; i++)
                        if (expected[i] != model.ExtentStartPoint.Spn[i])
                        {
                            bad++;
                            if (firstBad < 0) firstBad = i;
                        }
                    if (bad > 0)
                        errs.Add($"{bad:N0} 个 extent 起点与 SSIF 块表不符（首个在第 {firstBad} 项："
                                 + $"CLPI={model.ExtentStartPoint.Spn[firstBad]:N0}，SSIF={expected[firstBad]:N0}）");
                }
                if (errs.Count == 0)
                    sb.AppendLine($"  校验        : ✓ 条目数与逐项起点都和 SSIF 的{(model.IsDependentView ? " dep" : " base")}块一致");
                foreach (var e in errs)
                {
                    problems++;
                    sb.AppendLine("  校验        : ✗ " + e);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  校验        : ⚠ SSIF 分析失败，跳过交叉校验（{ex.Message}）");
            }
            sb.AppendLine();
        }
        else if (model.ExtentStartPoint != null)
        {
            sb.AppendLine("-- 与 SSIF 实际块表交叉校验 --");
            sb.AppendLine("  跳过        : 未提供 SSIF，且没有自动发现（可用 --clpi3d <clpi> <报告> <ssif> 指定）");
            sb.AppendLine();
        }

        // ---------------- dependent view 往返（扫描 + 重建 + 逐字节） ----------------
        if (model.IsDependentView && model.CpiSs != null && model.ProgramInfoSs != null)
        {
            sb.AppendLine("-- dependent view 原盘往返（扫描 dependent 流 → 重建三个扩展块 → 逐字节对拍） --");
            string? m2ts = null;
            try
            {
                var bdmv = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(clpiPath)));
                if (bdmv != null)
                {
                    var cand = Path.Combine(bdmv, "STREAM", Path.GetFileNameWithoutExtension(clpiPath) + ".m2ts");
                    if (File.Exists(cand)) m2ts = cand;
                }
            }
            catch { /* 忽略 */ }
            if (m2ts == null)
            {
                sb.AppendLine("  跳过        : 找不到同名 dependent m2ts（只做 dump / 内部一致性校验）");
            }
            else
            {
                var pids = model.CpiSs.Streams.Select(s => s.Pid).Distinct().ToArray();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var scan = EpScan.ScanEx(m2ts, pids);
                sb.AppendLine($"  dependent流 : {m2ts}（{scan.TotalPackets:N0} 包）");
                int matchedTotal = 0, registeredTotal = 0;
                foreach (var pid in pids)
                {
                    var list = scan.Entries.GetValueOrDefault(pid) ?? new List<EpScan.Entry>();
                    var st = model.CpiSs.Streams.First(s => s.Pid == pid);
                    var keys = new HashSet<long>();
                    foreach (var e in list) keys.Add(e.Pts >> 9);
                    int matched = 0;
                    foreach (var f in model.EnumerateFine(st))
                        if (keys.Contains(f.Pts >> 9)) matched++;
                    matchedTotal += matched;
                    registeredTotal += st.FineCount;
                    if (matched != st.FineCount) problems++;
                    sb.AppendLine($"  EP 扫描     : PID 0x{pid:X4} 扫描到 {list.Count:N0} 个 anchor 入口点；"
                                  + $"CPI_SS 登记的 {st.FineCount:N0} 条按 PTS 精确匹配 {matched:N0}/{st.FineCount:N0}"
                                  + (matched == st.FineCount ? "  ✓" : "  ✗ 有登记条目在扫描结果里找不到"));
                    if (matched == st.FineCount && list.Count > st.FineCount)
                        sb.AppendLine($"                扫描多出的 {list.Count - st.FineCount:N0} 条是 EP_map 未登记的 anchor 帧"
                                      + "（EP_map 是作者选择的入口点集合，属正常；重建按原登记集合写回）");
                }
                if (scan.Range.IsKnown && registeredTotal > 0)
                {
                    var stcs = model.Sequences.SelectMany(a => a.Stcs).ToList();
                    if (stcs.Count > 0)
                    {
                        long wantStart = scan.Range.FirstPts / 2;                       // tsMuxer blurayHelper.cpp:470
                        long wantEnd = (scan.Range.LastPts + scan.Range.Step) / 2;      // 末帧结束 = 末 PTS + 帧步长
                        bool okStart = Math.Abs((long)stcs[0].PresentationStart - wantStart) <= 1;
                        bool okEnd = Math.Abs((long)stcs[^1].PresentationEnd - wantEnd) <= 1;
                        if (!okStart || !okEnd) problems++;
                        sb.AppendLine($"  PTS 范围    : 扫描 {scan.Range.FirstPts:N0}…{scan.Range.LastPts:N0}"
                                      + $"+步长 {scan.Range.Step:N0}（90kHz） → 期望 presentation "
                                      + $"{wantStart:N0}…{wantEnd:N0}，CLPI 实际 {stcs[0].PresentationStart:N0}…"
                                      + $"{stcs[^1].PresentationEnd:N0}"
                                      + (okStart && okEnd ? "  ✓" : "  ✗"));
                    }
                }
                var temp = Path.Combine(Path.GetTempPath(), "bdtool_clpi3d",
                                        Path.GetFileNameWithoutExtension(clpiPath) + "_rt.clpi");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                    var rt = Rebuild(clpiPath, temp, new RebuildInput { SsScan = scan.Entries });
                    result.RoundTripAttempted = true;
                    result.RoundTripByteIdentical = rt.ByteIdentical;
                    sb.AppendLine($"  重算        : {rt.Summary}");
                    sb.AppendLine($"  结果        : {(rt.ByteIdentical
                        ? $"✓ 逐字节相同（SHA256 {rt.OldSha256}，解析/重建闭环成立）"
                        : $"✗ 不同（原 {rt.OldLength:N0} / 新 {rt.NewLength:N0} 字节，SHA256 {rt.OldSha256[..16]}… → {rt.NewSha256[..16]}…）")}");
                    if (!rt.ByteIdentical) problems++;
                }
                catch (Exception ex)
                {
                    problems++;
                    sb.AppendLine($"  重算        : ✗ {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                }
                sw.Stop();
                sb.AppendLine($"  耗时        : {sw.Elapsed.TotalSeconds:F1}s");
            }
            sb.AppendLine();
        }
        else if (model.IsDependentView)
        {
            sb.AppendLine("-- dependent view 原盘往返 --");
            sb.AppendLine("  跳过        : dependent-view CLPI 缺 CPI_SS 或 ProgramInfo_SS");
            sb.AppendLine();
        }

        sb.AppendLine(problems == 0
            ? (model.Has3DExtension
                ? "== 结论：3D 扩展块结构校验通过 =="
                : "== 结论：无 3D 扩展块 ==")
            : $"== 结论：发现 {problems} 处问题 ==");
        result.Text = sb.ToString();
        result.Problems = problems;
        return result;
    }
}
