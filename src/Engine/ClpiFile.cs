using System.IO;

namespace BDTool.Engine;

/// <summary>
/// CLPI（Clip Information）的只读结构化解析：头地址表 / ClipInfo / SequenceInfo / ProgramInfo /
/// CPI（EP_map 的 coarse+fine）/ ClipMark / 扩展段。
///
/// 布局依据（三方一致，见 docs/deep-bluray-repos.md §11.1）：
///   libbluray 1.5.0 src/libbluray/bdnav/clpi_parse.c（_parse_ep_map_stream / _parse_sequence_info）
///   tsMuxer tsMuxer/tsPacket.cpp CLPIParser::parse/compose（ProgramInfo、ProgramInfo_SS）
///   bdmvkit bdmvkit/clip.py:ep_map()
///
/// 说明：
///   · 读取端重建 PTS 必须清掉 PTS_EP_coarse 的最低位（coarse &amp; ~1），因为该位与
///     PTS_EP_fine 的 bit10 是同一个 PTS bit19 的重复编码（libbluray clpi_lookup_spn:475-476）；
///   · SPN 用 (SPN_EP_coarse &amp; ~0x1FFFF) + SPN_EP_fine 重建。零售盘把**整条 SPN**写在
///     SPN_EP_coarse 里（实测两个盘 100% 的 coarse 项低 17 位非零），所以写回时不能预先掩码。
/// </summary>
public static class ClpiFile
{
    /// <summary>CLPI 头长度（"HDMV"+version(4)+5 个地址(4×5)+reserved(12)）。</summary>
    public const int HeaderSize = 40;

    /// <summary>ClipInfo 内 TS_recording_rate 的相对偏移（ClipInfo 起点 = 40）。</summary>
    private const int OffRecordingRate = 52;

    /// <summary>ClipInfo 内 number_of_source_packets 的相对偏移。</summary>
    private const int OffSourcePackets = 56;

    private static uint BE32(byte[] b, int o) =>
        ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];

    /// <summary>
    /// 从 CLPI 的 ProgramInfo 读 PMT PID（读不到返回 0，由调用方回退 0x0100）。
    /// 零售盘实测样本（43 张 + UHD DV）全部是 0x0100，但不做硬编码假设——
    /// 主注入链路统一从 CLPI 取，避免遇到 PMT PID 不同的盘时又退化成"PMT 不重写"。
    /// </summary>
    public static ushort ReadPmtPid(string clpiPath)
    {
        try
        {
            using var fs = new FileStream(clpiPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var head = new byte[HeaderSize];
            if (ReadFull(fs, head, head.Length) < head.Length) return 0;
            int progAddr = (head[12] << 24) | (head[13] << 16) | (head[14] << 8) | head[15];
            if (progAddr <= 0) return 0;
            fs.Seek(progAddr, SeekOrigin.Begin);
            var pi = new byte[14];
            if (ReadFull(fs, pi, pi.Length) < pi.Length) return 0;
            int pmt = (pi[10] << 8) | pi[11];
            return pmt > 0 ? (ushort)pmt : (ushort)0;
        }
        catch
        {
            return 0;
        }
    }

    private static int ReadFull(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static int Bits(byte[] b, long bitPos, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++)
        {
            long p = bitPos + i;
            v = (v << 1) | ((b[p >> 3] >> (7 - (int)(p & 7))) & 1);
        }
        return v;
    }

    // ---------------------------------------------------------------- 流类型分类

    /// <summary>视频流编码类型（tsMuxer isVideoStreamType：MPEG1/2/4、H.264、MVC、VC-1、HEVC、VVC）。</summary>
    public static bool IsVideoCoding(byte coding) => coding is 0x01 or 0x02 or 0x10 or 0x1B or 0x20 or 0x24 or 0x33 or 0xEA;

    /// <summary>音频流编码类型（tsMuxer isAudioStreamType；0xA1/0xA2 是 secondary audio）。</summary>
    public static bool IsAudioCoding(byte coding) =>
        coding is 0x80 or 0x81 or 0x82 or 0x83 or 0x84 or 0x85 or 0x86 or 0x87 or 0x88
               or 0x89 or 0x8A or 0xA1 or 0xA2 or 0xA3;

    /// <summary>secondary audio（EP_stream_type = 4）。</summary>
    public static bool IsSecondaryAudioCoding(byte coding) => coding is 0xA1 or 0xA2 or 0xA3;

    /// <summary>
    /// ProgramInfo 的 stream_coding_type → EP_map 的 EP_stream_type。
    /// 规则来自 tsMuxer tsPacket.cpp composeEP_map():810-844：有视频 → 1；只有音频 → 主音频 3 / 次音频 4。
    /// 返回 0 表示无法从该编码类型判断（交由调用方回退）。
    /// </summary>
    public static int EpStreamTypeForCoding(byte coding)
    {
        // MVC（0x20）在基础 CPI 里也记 1；其独立 EP_map 属于 3D 的 CPI_SS 扩展块（本轮不重建）。
        if (IsVideoCoding(coding)) return 1;
        if (IsSecondaryAudioCoding(coding)) return 4;
        if (IsAudioCoding(coding)) return 3;
        return 0;
    }

    // ---------------------------------------------------------------- 数据模型

    /// <summary>ProgramInfo 里的一条流（pid + stream_coding_type）。</summary>
    public sealed class ProgramStream
    {
        public ushort Pid;
        public byte Coding;
        public int CodingInfoLength;
        /// <summary>stream_coding_info 的编码类型字节在文件里的偏移（其后是属性字节）。</summary>
        public int CodingOffset;
    }

    /// <summary>ProgramInfo 的一个 program_sequence。</summary>
    public sealed class ProgramSequence
    {
        public uint SpnProgramSequenceStart;
        public ushort ProgramMapPid;
        public readonly List<ProgramStream> Streams = new();
    }

    /// <summary>SequenceInfo 里的一条 STC（presentation_start/end 为 45kHz 32 位）。</summary>
    public sealed class StcInfo
    {
        public ushort PcrPid;
        public uint SpnStcStart;
        public uint PresentationStart;
        public uint PresentationEnd;
        /// <summary>presentation_time 字段在文件里的字节偏移（presentation_start / presentation_end）。</summary>
        public int PresentationStartOffset;
        public int PresentationEndOffset;
    }

    /// <summary>SequenceInfo 里的一条 ATC。</summary>
    public sealed class AtcInfo
    {
        public uint SpnAtcStart;
        public readonly List<StcInfo> Stcs = new();
    }

    /// <summary>EP_map 的一条 coarse 项。</summary>
    public struct CoarseEntry
    {
        public int RefFineId;
        public int Pts14;
        public uint Spn;
    }

    /// <summary>EP_map 的一条 fine 项。</summary>
    public struct FineEntry
    {
        public bool IsAngleChangePoint;
        public int EndPositionOffset;
        public int Pts11;
        public int Spn17;
    }

    /// <summary>EP_map 里一个 stream_PID 的全部条目。</summary>
    public sealed class CpiStream
    {
        public ushort Pid;
        public int EpStreamType;
        public int CoarseCount;
        public int FineCount;
        public uint RelativeAddress;
        /// <summary>该流数据块在文件里的绝对起点（EP_map 起点 + RelativeAddress）。</summary>
        public int BlockStart;
        /// <summary>该流数据块的长度（到下一个流块或 EP_map 末尾）。</summary>
        public int BlockLength;
        /// <summary>coarse 表在文件里的绝对偏移。</summary>
        public int CoarseOffset;
        /// <summary>fine 表在文件里的绝对偏移。</summary>
        public int FineOffset;
        public readonly List<CoarseEntry> Coarse = new();
        public readonly List<FineEntry> Fine = new();
    }

    /// <summary>
    /// 扩展数据段（ExtensionData）里的一个块：data_ID + data_block_start_address + data_length。
    /// 地址与长度都相对扩展段起点（tsMuxer tsPacket.cpp parseExtensionData:1117-1157 / composeExtentInfo:1044-1115）。
    /// </summary>
    public sealed class ExtDataBlock
    {
        /// <summary>data_ID（0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS / 0x00020006 CPI_SS）。</summary>
        public uint Id;
        /// <summary>数据体在文件里的绝对起点（含块自身的 4 字节 length 字段）。</summary>
        public int Address;
        /// <summary>数据体长度（含自身的 4 字节 length 字段）。</summary>
        public int DataLength;
    }

    /// <summary>
    /// 0x00020004 Extent_Start_Point：SSIF 交织块在该<b>视图自身</b>流文件里的起始源包序号表。
    /// <para>
    /// 语义（tsMuxer composeExtentStartPoint:1025-1042 + 原盘实测）：SPN_extent_start[i] 是第 i 个 extent
    /// 的起始 SPN，单位 = 192 字节源包（<b>不是</b> 6144 字节单位），首项 0、严格递增；
    /// 条目数 = 该视图的交织块数；末项 = 本视图源包总数 − 最后一个 extent 的长度
    /// （tsMuxer 在换文件（最后一块）时不再 push 块长，所以表里不含末块的结束偏移）。
    /// 主视图 CLPI 与 dependent-view CLPI 各写自己视图的表（tsMuxer 对两者都调用 composeExtentInfo）。
    /// </para>
    /// </summary>
    public sealed class ExtentStartPointBlock
    {
        public int Offset;
        public int DataLength;
        public uint InnerLength;
        /// <summary>SPN_extent_start[]：本视图各 extent 的起始源包序号（0 基，首项应为 0）。</summary>
        public readonly List<uint> Spn = new();
    }

    /// <summary>0x00020005 ProgramInfo_SS：dependent view（MVC 依赖视图）的 ProgramInfo。</summary>
    public sealed class ProgramInfoSsBlock
    {
        public int Offset;
        public int DataLength;
        public uint InnerLength;
        public readonly List<ProgramSequence> Sequences = new();
    }

    /// <summary>
    /// 一段 CPI（EP_map）的解析结果：基础 CPI 与 0x00020006 CPI_SS 共用同一套结构
    /// （tsMuxer parseCPI:776-782 / composeCPI:786-804；CPI_SS 走自己的 length 字段）。
    /// </summary>
    public sealed class CpiSegment
    {
        /// <summary>CPI 段在文件里的绝对起点（其 length 字段所在处）。</summary>
        public int Address;
        /// <summary>CPI 段长度字段的值（不含 length 自身 4 字节）。</summary>
        public int Length;
        /// <summary>CPI_type：1 = EP_map。</summary>
        public int Type;
        /// <summary>CPI 段在文件里的结束（不含）偏移 = Address + 4 + Length。</summary>
        public int End;
        public readonly List<CpiStream> Streams = new();
    }

    /// <summary>解析后的 CLPI 模型。<see cref="Bytes"/> 是原始字节（不复制）。</summary>
    public sealed class Model
    {
        public byte[] Bytes = Array.Empty<byte>();
        public string Version = "";
        public int SequenceInfoAddress;
        public int ProgramInfoAddress;
        public int CpiAddress;
        public int ClipMarkAddress;
        public int ExtensionAddress;

        public int ClipInfoLength;
        public byte ClipStreamType;
        public byte ApplicationType;
        public uint RecordingRate;
        public uint SourcePackets;

        public readonly List<AtcInfo> Sequences = new();
        public readonly List<ProgramSequence> Programs = new();
        public readonly List<CpiStream> Cpi = new();

        public int CpiLength;
        public int CpiType;
        public int ClipMarkLength;

        // ---------------- 3D 扩展块（0x00020004/5/6） ----------------

        /// <summary>扩展段里的全部块（不认识的 data_ID 也记录，便于 dump/字节守恒）。</summary>
        public readonly List<ExtDataBlock> ExtensionBlocks = new();

        /// <summary>0x00020004 Extent_Start_Point（每个 CLPI 最多 1 个；3D 盘的 base / dependent CLPI 各有一份）。</summary>
        public ExtentStartPointBlock? ExtentStartPoint;

        /// <summary>0x00020005 ProgramInfo_SS（只有 dependent-view CLPI 才有）。</summary>
        public ProgramInfoSsBlock? ProgramInfoSs;

        /// <summary>0x00020006 CPI_SS（只有 dependent-view CLPI 才有；dependent view 的 EP_map 在这里）。</summary>
        public CpiSegment? CpiSs;

        /// <summary>extensionData 段总长度（length 字段值；0 表示没有扩展段）。</summary>
        public int ExtensionLength;

        /// <summary>扩展段的 data_block_start_address（相对扩展段起点，通常 = 头部大小）。</summary>
        public int ExtensionDataBlockStart;

        /// <summary>是否 dependent view（application_type = 8：Sub TS for a sub-path of MPEG-4 MVC Dependent view）。</summary>
        public bool IsDependentView => ApplicationType == 8;

        /// <summary>是否带 3D 扩展块（任一 0x00020004/5/6）。</summary>
        public bool Has3DExtension => ExtentStartPoint != null || ProgramInfoSs != null || CpiSs != null;

        /// <summary>按 data_ID 找扩展块（找不到返回 null）。</summary>
        public ExtDataBlock? FindExtension(uint id)
        {
            foreach (var e in ExtensionBlocks)
                if (e.Id == id) return e;
            return null;
        }

        /// <summary>UHD（盘结构 V3 / 4K）：CLPI 版本 0300 或视频 video_format ≥ 8（3840×2160 / 4096×2160）。</summary>
        public bool IsUhd { get; internal set; }

        /// <summary>ProgramInfo 里所有流的 pid → coding（同 pid 只留第一条）。</summary>
        public Dictionary<ushort, byte> CodingByPid()
        {
            var map = new Dictionary<ushort, byte>();
            foreach (var p in Programs)
                foreach (var s in p.Streams)
                    map.TryAdd(s.Pid, s.Coding);
            return map;
        }

        /// <summary>
        /// 视频 PID：优先取 ProgramInfo 里编码类型属于视频的流；ProgramInfo 缺失时退回 CPI 里
        /// EP_stream_type = 1 的流（兼容只有 EP_map 的最小 CLPI）。
        /// </summary>
        public ushort[] VideoPids()
        {
            var list = new List<ushort>();
            foreach (var p in Programs)
                foreach (var s in p.Streams)
                    if (IsVideoCoding(s.Coding) && !list.Contains(s.Pid))
                        list.Add(s.Pid);
            if (list.Count == 0)
                foreach (var c in Cpi)
                    if (c.EpStreamType == 1 && !list.Contains(c.Pid))
                        list.Add(c.Pid);
            return list.ToArray();
        }

        /// <summary>所有流 PID（ProgramInfo 优先，其次 CPI）。</summary>
        public ushort[] AllPids()
        {
            var list = new List<ushort>();
            foreach (var p in Programs)
                foreach (var s in p.Streams)
                    if (!list.Contains(s.Pid))
                        list.Add(s.Pid);
            foreach (var c in Cpi)
                if (!list.Contains(c.Pid))
                    list.Add(c.Pid);
            return list.ToArray();
        }

        /// <summary>把某个 CPI 流的 coarse+fine 还原成绝对 (PTS90, SPN)，按 fine 顺序。</summary>
        public List<(long Pts, long Spn, bool Angle, int EndOffset)> EnumerateFine(CpiStream s)
        {
            var result = new List<(long, long, bool, int)>(s.FineCount);
            for (int i = 0; i < s.Coarse.Count; i++)
            {
                var c = s.Coarse[i];
                int to = i + 1 < s.Coarse.Count ? s.Coarse[i + 1].RefFineId : s.FineCount;
                if (c.RefFineId < 0 || c.RefFineId >= s.FineCount) continue;
                if (to > s.FineCount) to = s.FineCount;
                long baseSpn = c.Spn & 0xFFFE0000u;
                for (int j = c.RefFineId; j < to; j++)
                {
                    var f = s.Fine[j];
                    long pts = ((long)(c.Pts14 & 0x3FFE) << 19) + ((long)f.Pts11 << 9);
                    long spn = baseSpn + (uint)f.Spn17;
                    result.Add((pts, spn, f.IsAngleChangePoint, f.EndPositionOffset));
                }
            }
            return result;
        }
    }

    // ---------------------------------------------------------------- 解析

    private static InvalidDataException Bad(string what, string where) =>
        new($"CLPI 结构非法：{what}（{where}）");

    /// <summary>解析 CLPI 字节。结构非法时抛 <see cref="InvalidDataException"/>（带字段上下文）。</summary>
    public static Model Parse(byte[] bytes)
    {
        if (bytes.Length < HeaderSize)
            throw new InvalidDataException($"CLPI 只有 {bytes.Length} 字节，不足 {HeaderSize} 字节头");
        if (bytes[0] != (byte)'H' || bytes[1] != (byte)'D' || bytes[2] != (byte)'M' || bytes[3] != (byte)'V')
            throw new InvalidDataException("不是 CLPI 文件（魔数不是 HDMV）");

        var m = new Model { Bytes = bytes, Version = System.Text.Encoding.ASCII.GetString(bytes, 4, 4) };
        m.SequenceInfoAddress = (int)BE32(bytes, 8);
        m.ProgramInfoAddress = (int)BE32(bytes, 12);
        m.CpiAddress = (int)BE32(bytes, 16);
        m.ClipMarkAddress = (int)BE32(bytes, 20);
        m.ExtensionAddress = (int)BE32(bytes, 24);

        ParseClipInfo(m);
        ParseSequenceInfo(m);
        ParseProgramInfo(m);
        ParseCpi(m);
        ParseExtensionData(m);

        if (m.ClipMarkAddress > 0 && m.ClipMarkAddress <= m.Bytes.Length - 4)
            m.ClipMarkLength = (int)BE32(m.Bytes, m.ClipMarkAddress);

        m.IsUhd = m.Version == "0300" || Has4KVideoFormat(m);
        return m;
    }

    /// <summary>按文件路径解析。</summary>
    public static Model Parse(string clpiPath) => Parse(File.ReadAllBytes(clpiPath));

    private static void ParseClipInfo(Model m)
    {
        var b = m.Bytes;
        if (b.Length < 40 + 20) throw Bad("文件短于 ClipInfo 头", $"len={b.Length}");
        m.ClipInfoLength = (int)BE32(b, 40);
        m.ClipStreamType = b[46];
        m.ApplicationType = b[47];
        if (b.Length < OffRecordingRate + 8)
            throw Bad("ClipInfo 被截断（TS_recording_rate / number_of_source_packets 越界）", $"len={b.Length}");
        m.RecordingRate = BE32(b, OffRecordingRate);
        m.SourcePackets = BE32(b, OffSourcePackets);
    }

    private static void ParseSequenceInfo(Model m)
    {
        var b = m.Bytes;
        int seq = m.SequenceInfoAddress;
        if (seq <= 0) return;                       // 合成/最小 CLPI 可以没有 SequenceInfo
        if (seq + 6 > b.Length) throw Bad("SequenceInfo 地址越界", $"addr={seq}, len={b.Length}");
        int len = (int)BE32(b, seq);
        if (seq + 4 + len > b.Length) throw Bad("SequenceInfo 长度字段越界", $"addr={seq}, len={len}");

        int numAtc = b[seq + 5];
        int p = seq + 6;
        for (int i = 0; i < numAtc; i++)
        {
            if (p + 6 > b.Length) throw Bad("SequenceInfo 的 ATC 项越界", $"atc={i}");
            var atc = new AtcInfo { SpnAtcStart = BE32(b, p) };
            int numStc = b[p + 4];
            int q = p + 6;
            for (int j = 0; j < numStc; j++)
            {
                if (q + 12 > b.Length) throw Bad("SequenceInfo 的 STC 项越界", $"atc={i}, stc={j}");
                atc.Stcs.Add(new StcInfo
                {
                    PcrPid = (ushort)BE16(b, q),
                    SpnStcStart = BE32(b, q + 2),
                    PresentationStart = BE32(b, q + 6),
                    PresentationEnd = BE32(b, q + 10),
                    PresentationStartOffset = q + 6,
                    PresentationEndOffset = q + 10,
                });
                q += 12;
            }
            m.Sequences.Add(atc);
            p = q;
        }
    }

    private static void ParseProgramInfo(Model m)
    {
        var b = m.Bytes;
        int prog = m.ProgramInfoAddress;
        if (prog <= 0) return;                      // 合成/最小 CLPI 可以没有 ProgramInfo
        ParseProgramInfoAt(b, prog, m.Programs, "ProgramInfo");
    }

    /// <summary>
    /// 解析任意位置的一段 ProgramInfo（基础 ProgramInfo 与 0x00020005 ProgramInfo_SS 共用；
    /// tsMuxer parseProgramInfo:601-624）。结构：length(32) reserved(8) num_seq(8)
    /// 每 seq：SPN_program_sequence_start(32) program_map_PID(16) num_streams(8) reserved(8)
    /// 每 stream：pid(16) stream_coding_info(length(8) + coding_type(8) + 属性...)。
    /// </summary>
    private static void ParseProgramInfoAt(byte[] b, int prog, List<ProgramSequence> target, string where)
    {
        if (prog + 6 > b.Length) throw Bad($"{where} 地址越界", $"addr={prog}, len={b.Length}");
        int len = (int)BE32(b, prog);
        if (prog + 4 + len > b.Length)
            throw Bad($"{where} 长度字段越界", $"addr={prog}, len={len}, file={b.Length}");
        int numSeq = b[prog + 5];
        int p = prog + 6;
        for (int i = 0; i < numSeq; i++)
        {
            if (p + 8 > b.Length) throw Bad($"{where} 的 program_sequence 越界", $"ps={i}");
            var ps = new ProgramSequence
            {
                SpnProgramSequenceStart = BE32(b, p),
                ProgramMapPid = (ushort)BE16(b, p + 4),
            };
            int numStreams = b[p + 6];
            int q = p + 8;
            for (int s = 0; s < numStreams; s++)
            {
                if (q + 4 > b.Length) throw Bad($"{where} 的流项越界", $"ps={i}, stream={s}");
                var st = new ProgramStream
                {
                    Pid = (ushort)BE16(b, q),
                    CodingInfoLength = b[q + 2],
                    Coding = b[q + 3],
                    CodingOffset = q + 3,
                };
                int next = q + 3 + st.CodingInfoLength;
                if (next > b.Length || next > prog + 4 + len)
                    throw Bad($"{where} 的 stream_coding_info 长度越界",
                        $"ps={i}, stream={s}, pid=0x{st.Pid:X4}");
                ps.Streams.Add(st);
                q = next;
            }
            target.Add(ps);
            p = q;
        }
    }

    private static void ParseCpi(Model m)
    {
        var b = m.Bytes;
        int cpi = m.CpiAddress;
        if (cpi <= 0) return;                       // depend-view CLPI（application_type=8）可以没有基础 CPI
        m.CpiLength = ParseCpiAt(b, cpi, m.Cpi, "CPI");
        m.CpiType = m.CpiLength == 0 ? 0 : Bits(b, (cpi + 4) * 8L + 12, 4);
    }

    /// <summary>
    /// 解析任意位置的一段 CPI（基础 CPI 与 0x00020006 CPI_SS 共用；tsMuxer parseCPI:776-782 /
    /// composeCPI:786-804）。返回 length 字段值；0 表示空 CPI（depend-view CLPI 的基础 CPI 就是这种）。
    /// </summary>
    private static int ParseCpiAt(byte[] b, int cpi, List<CpiStream> target, string where)
    {
        if (cpi + 8 > b.Length) throw Bad($"{where} 地址越界", $"addr={cpi}, len={b.Length}");
        int len = (int)BE32(b, cpi);
        if (len == 0) return 0;
        if (cpi + 4 + len > b.Length)
            throw Bad($"{where} 长度字段越界", $"addr={cpi}, len={len}, file={b.Length}");

        int cpiEnd = cpi + 4 + len;
        int epMapPos = cpi + 6;
        if (epMapPos + 2 > cpiEnd) throw Bad($"{where} 的 EP_map 头越界", $"cpi={cpi}");
        int numStream = b[cpi + 7];
        int entryPos = cpi + 8;
        if (entryPos + numStream * 12 > cpiEnd)
            throw Bad($"{where} 的 EP_map stream_PID 表越界", $"numStream={numStream}");

        for (int s = 0; s < numStream; s++)
        {
            long e = entryPos + s * 12L;
            var st = new CpiStream
            {
                Pid = (ushort)BE16(b, (int)e),
                EpStreamType = Bits(b, e * 8 + 26, 4),
                CoarseCount = Bits(b, e * 8 + 30, 16),
                FineCount = Bits(b, e * 8 + 46, 18),
                RelativeAddress = BE32(b, (int)e + 8),
            };
            st.BlockStart = epMapPos + (int)st.RelativeAddress;
            if (st.BlockStart + 4 > cpiEnd)
                throw Bad($"{where} 的 EP_map 流数据块地址越界",
                    $"pid=0x{st.Pid:X4}, block={st.BlockStart}, cpiEnd={cpiEnd}");

            int fineStartRel = (int)BE32(b, st.BlockStart);
            st.CoarseOffset = st.BlockStart + 4;
            st.FineOffset = st.BlockStart + fineStartRel;
            if (st.FineOffset < st.CoarseOffset || st.FineOffset + st.FineCount * 4L > cpiEnd)
                throw Bad($"{where} 的 EP_map fine 表地址越界",
                    $"pid=0x{st.Pid:X4}, fineStart={fineStartRel}, fine={st.FineCount}, cpiEnd={cpiEnd}");
            int coarseBytes = st.CoarseCount * 8;
            if (st.CoarseOffset + coarseBytes > st.FineOffset)
                throw Bad($"{where} 的 EP_map coarse 表长度超过 fine_start",
                    $"pid=0x{st.Pid:X4}, coarse={st.CoarseCount}, fineStart={fineStartRel}");

            for (int i = 0; i < st.CoarseCount; i++)
            {
                long cb = (st.CoarseOffset + i * 8) * 8L;
                st.Coarse.Add(new CoarseEntry
                {
                    RefFineId = Bits(b, cb, 18),
                    Pts14 = Bits(b, cb + 18, 14),
                    Spn = BE32(b, st.CoarseOffset + i * 8 + 4),
                });
            }
            for (int j = 0; j < st.FineCount; j++)
            {
                long fb = (st.FineOffset + j * 4) * 8L;
                st.Fine.Add(new FineEntry
                {
                    IsAngleChangePoint = Bits(b, fb, 1) != 0,
                    EndPositionOffset = Bits(b, fb + 1, 3),
                    Pts11 = Bits(b, fb + 4, 11),
                    Spn17 = Bits(b, fb + 15, 17),
                });
            }
            target.Add(st);
        }

        // 流数据块长度：到下一个流的块起点（或 EP_map 末尾）。最后一个流补到 cpiEnd。
        for (int s = 0; s < target.Count; s++)
        {
            int end = s + 1 < target.Count ? target[s + 1].BlockStart : cpiEnd;
            if (end < target[s].BlockStart) end = cpiEnd;
            target[s].BlockLength = end - target[s].BlockStart;
        }
        return len;
    }

    /// <summary>
    /// 解析扩展数据段（0x00020004/5/6；tsMuxer parseExtensionData:1117-1157）：
    /// length(32) data_block_start_address(32) reserved(24) number_of_extensions(8)，
    /// 然后每块 data_ID(32) data_block_start_address(32) data_length(32) —— 后两个地址都相对扩展段起点。
    /// </summary>
    private static void ParseExtensionData(Model m)
    {
        var b = m.Bytes;
        int ext = m.ExtensionAddress;
        if (ext <= 0) return;
        if (ext + 4 > b.Length) throw Bad("扩展段地址越界", $"addr={ext}, len={b.Length}");
        int len = (int)BE32(b, ext);
        m.ExtensionLength = len;
        if (len == 0) return;                       // 空扩展段（只有 4 字节 length 字段，合成/最小 CLPI 常见）
        if (ext + 4 + len > b.Length)
            throw Bad("扩展段长度字段越界", $"addr={ext}, len={len}, file={b.Length}");
        if (len < 8)
            throw Bad("扩展段长度不足以容纳头部", $"addr={ext}, len={len}");
        if (ext + 12 > b.Length || ext + 12 > ext + 4 + len)
            throw Bad("扩展段头部越界", $"addr={ext}, len={len}, file={b.Length}");

        m.ExtensionDataBlockStart = (int)BE32(b, ext + 4);
        int entries = b[ext + 11];
        int extEnd = ext + 4 + len;
        if (ext + 12 + entries * 12 > extEnd)
            throw Bad("扩展段的块表越界", $"addr={ext}, entries={entries}, end={extEnd}");

        for (int i = 0; i < entries; i++)
        {
            int q = ext + 12 + i * 12;
            var blk = new ExtDataBlock
            {
                Id = BE32(b, q),
                Address = ext + (int)BE32(b, q + 4),
                DataLength = (int)BE32(b, q + 8),
            };
            if (blk.Address < ext || blk.Address + blk.DataLength > extEnd || blk.DataLength < 4)
                throw Bad("扩展段块地址/长度越界",
                    $"id=0x{blk.Id:X8}, addr={blk.Address}, len={blk.DataLength}, extEnd={extEnd}");
            m.ExtensionBlocks.Add(blk);

            switch (blk.Id)
            {
                case 0x00020004:
                {
                    var es = new ExtentStartPointBlock
                    {
                        Offset = blk.Address,
                        DataLength = blk.DataLength,
                        InnerLength = BE32(b, blk.Address),
                    };
                    int num = BE16(b, blk.Address + 6);           // reserved(16) + number_of_extent_start_points(16)
                    if (blk.Address + 8 + num * 4 > blk.Address + blk.DataLength)
                        throw Bad("Extent_Start_Point 条目越界", $"num={num}, dataLen={blk.DataLength}");
                    for (int k = 0; k < num; k++) es.Spn.Add(BE32(b, blk.Address + 8 + k * 4));
                    m.ExtentStartPoint = es;                      // 同 ID 出现多次时取最后一个（正常只有 1 个）
                    break;
                }
                case 0x00020005:
                {
                    var ps = new ProgramInfoSsBlock
                    {
                        Offset = blk.Address,
                        DataLength = blk.DataLength,
                        InnerLength = BE32(b, blk.Address),
                    };
                    ParseProgramInfoAt(b, blk.Address, ps.Sequences, "ProgramInfo_SS");
                    m.ProgramInfoSs = ps;
                    break;
                }
                case 0x00020006:
                {
                    var seg = new CpiSegment { Address = blk.Address };
                    seg.Length = ParseCpiAt(b, blk.Address, seg.Streams, "CPI_SS");
                    seg.Type = seg.Length == 0 ? 0 : Bits(b, (blk.Address + 4) * 8L + 12, 4);
                    seg.End = blk.Address + 4 + seg.Length;
                    m.CpiSs = seg;
                    break;
                }
            }
        }
    }

    private static bool Has4KVideoFormat(Model m)
    {
        var b = m.Bytes;
        bool Is4KStream(ProgramStream s)
        {
            if (!IsVideoCoding(s.Coding)) return false;
            // StreamCodingInfo: coding_type(8) 之后是 video_format(4) + frame_rate_index(4)。
            int attr = s.CodingOffset + 1;
            if (attr >= b.Length || s.CodingInfoLength < 2) return false;
            int videoFormat = (b[attr] >> 4) & 0x0F;   // 8=3840×2160, 9=4096×2160
            return videoFormat is 8 or 9;
        }
        foreach (var p in m.Programs)
            foreach (var s in p.Streams)
                if (Is4KStream(s)) return true;
        // dependent-view CLPI 的基础 ProgramInfo 通常是空的（0 条流），4K 判定要看 ProgramInfo_SS。
        if (m.ProgramInfoSs != null)
            foreach (var p in m.ProgramInfoSs.Sequences)
                foreach (var s in p.Streams)
                    if (Is4KStream(s)) return true;
        return false;
    }

    /// <summary>只读便捷方法：返回某 CLPI 的视频 PID 列表（调用方给 EpScan 用）。</summary>
    public static ushort[] VideoPids(byte[] bytes) => Parse(bytes).VideoPids();

    /// <summary>只读便捷方法：按路径返回视频 PID 列表。</summary>
    public static ushort[] VideoPidsOf(string clpiPath) => Parse(clpiPath).VideoPids();
}
