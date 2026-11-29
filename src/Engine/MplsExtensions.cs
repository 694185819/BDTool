using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>MPLS 扩展数据段里的一个块（id1.id2 + 相对段首的地址/长度）。</summary>
public sealed class MplsExtBlock
{
    public int Id1 { get; init; }
    public int Id2 { get; init; }
    public uint Addr { get; init; }          // 相对扩展段段首（length 字段）的块数据偏移
    public uint Length { get; init; }
    public int AbsOffset { get; init; }      // 块数据在本文件中的绝对偏移（解析时填）
    public int Id => (Id1 << 16) | Id2;
    public string IdText => $"{Id1}.{Id2}";
    public string Name => Id switch
    {
        0x00010001 => "PiP metadata（画中画元数据）",
        0x00020001 => "STN_table_SS（3D 二级音视频表）",
        0x00020002 => "SubPath entries extension（3D 子路径扩展）",
        0x00030001 => "active_video_window（对齐字幕窗口）",
        0x00030005 => "Static metadata（UHD/HDR 静态元数据）",
        _ => "未知扩展块",
    };
}

/// <summary>
/// MPLS 的扩展数据段（ExtensionData）：libbluray extdata_parse.c / tsMuxer composeExtensionData 的布局。
/// <code>
/// length(32) data_block_start_address(32) reserved(24) number_of_entries(8)
/// 每项 12 字节: id1(16) id2(16) ext_data_start_address(32) ext_data_length(32)
/// 各块数据（ext_data_start_address 相对段首 = length 字段起点）
/// </code>
/// </summary>
public sealed class MplsExtensionData
{
    public int SegStart { get; init; }
    public uint SegLen { get; init; }
    public uint DataBlockStart { get; init; }
    public List<MplsExtBlock> Blocks { get; } = new();

    public int SegTotal => 4 + (int)SegLen;
    public int SegEnd => SegStart + SegTotal;
    public MplsExtBlock? Find(int id1, int id2) => Blocks.FirstOrDefault(x => x.Id1 == id1 && x.Id2 == id2);

    /// <summary>解析扩展段；没有扩展段（ext_pos==0）时返回 null，结构非法时抛 InvalidDataException。</summary>
    public static MplsExtensionData? Parse(byte[] b)
    {
        if (b.Length < 20 || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是 MPLS 文件");
        int extPos = BE32(b, 16);
        if (extPos == 0) return null;
        if (extPos < 0 || extPos + 12 > b.Length)
            throw new InvalidDataException($"扩展段偏移越界（{extPos}，文件 {b.Length} 字节）");

        uint segLen = (uint)BE32(b, extPos);
        uint dbsa = (uint)BE32(b, extPos + 4);
        int n = b[extPos + 11];
        var r = new MplsExtensionData { SegStart = extPos, SegLen = segLen, DataBlockStart = dbsa };
        if (segLen < 8 || extPos + 4 + (long)segLen > b.Length)
            throw new InvalidDataException($"扩展段长度非法（{segLen}，偏移 {extPos}）");
        int tableEnd = extPos + 12 + 12 * n;
        if (tableEnd > r.SegEnd)
            throw new InvalidDataException($"扩展段条目表越界（{n} 项）");
        for (int i = 0; i < n; i++)
        {
            int o = extPos + 12 + 12 * i;
            int id1 = BE16(b, o), id2 = BE16(b, o + 2);
            uint addr = (uint)BE32(b, o + 4), len = (uint)BE32(b, o + 8);
            long absAddr = (long)extPos + addr;
            if (addr < 4 || absAddr + len > (long)extPos + 4 + segLen)
                throw new InvalidDataException($"扩展块 {id1}.{id2} 地址/长度越界（addr={addr} len={len}，段长 {segLen}）");
            r.Blocks.Add(new MplsExtBlock { Id1 = id1, Id2 = id2, Addr = addr, Length = len, AbsOffset = (int)absAddr });
        }
        return r;
    }

    public byte[] BlockBytes(byte[] mpls, MplsExtBlock blk)
        => mpls.AsSpan(blk.AbsOffset, (int)blk.Length).ToArray();

    /// <summary>块数据区是否严格连续（addr[0]==data_block_start，块首尾相接，末块止于段尾）。</summary>
    public bool TryValidateContiguous(out string? why)
    {
        why = null;
        int n = Blocks.Count;
        if (n == 0) { why = "扩展段没有块"; return false; }
        long expect = DataBlockStart;
        foreach (var blk in Blocks)
        {
            if (blk.Addr != expect)
            {
                why = $"块 {blk.IdText} 的地址 {blk.Addr} 与连续布局期望 {expect} 不一致";
                return false;
            }
            expect += blk.Length;
        }
        if (expect != 4 + SegLen)
        {
            why = $"块数据总长 {expect} 与段长 {4 + SegLen} 不一致";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 把 target 块替换成 newBlock（长度可变化），重算段长/各块地址。
    /// 要求原扩展段是严格连续布局（tsMuxer / 常见零售盘），否则抛 InvalidDataException（宁可不写）。
    /// </summary>
    public byte[] RebuildWithBlock(byte[] mpls, MplsExtBlock target, byte[] newBlock)
    {
        if (!TryValidateContiguous(out var why))
            throw new InvalidDataException("扩展段不是连续布局，无法安全重写：" + why);

        var lengths = Blocks.Select(x => x == target ? newBlock.Length : (int)x.Length).ToArray();
        int headerLen = 12 + 12 * Blocks.Count;
        int dataLen = lengths.Sum();
        long newSegLen = headerLen - 4 + dataLen;   // 段长字段不含自身 4 字节
        if (newSegLen > uint.MaxValue) throw new InvalidDataException("扩展段过大");
        if (dataLen + headerLen > 0xFFFF + 4 && false) { /* 段长 32 位，无 16 位上限 */ }

        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(BE(4, (int)newSegLen));
        w.Write(BE(4, (int)DataBlockStart));
        w.Write(mpls.AsSpan(SegStart + 8, 3).ToArray());   // reserved 3 字节原样
        w.Write((byte)Blocks.Count);
        uint addr = DataBlockStart;
        for (int i = 0; i < Blocks.Count; i++)
        {
            var blk = Blocks[i];
            w.Write(BE(2, blk.Id1));
            w.Write(BE(2, blk.Id2));
            w.Write(BE(4, (int)addr));
            w.Write(BE(4, lengths[i]));
            addr += (uint)lengths[i];
        }
        for (int i = 0; i < Blocks.Count; i++)
            w.Write(i == Blocks.IndexOf(target) ? newBlock : BlockBytes(mpls, Blocks[i]));
        w.Flush();
        return ms.ToArray();
    }

    internal static byte[] BE(int n, int v) => n switch
    {
        2 => new[] { (byte)(v >> 8), (byte)v },
        4 => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v },
        _ => throw new ArgumentOutOfRangeException(nameof(n)),
    };

    // ---- 基础 MPLS 布局（和 MplsParser.Parse 独立，只取写/校验需要的字段） ----

    public sealed class PiInfo
    {
        public int Start, Len, End;
        public string Clip = "", Codec = "";
        public int[] Counts = new int[8];
        public int StnStart, StnLen, StnEnd;
    }

    /// <summary>解析 MPLS 头部三个段地址（PlayList / PlayListMark / Extension）。</summary>
    public static (int ListPos, int MarkPos, int ExtPos) ReadSegmentAddrs(byte[] b)
    {
        if (b.Length < 20 || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是合法的 MPLS 文件（缺少 MPLS 标记）");
        return (BE32(b, 8), BE32(b, 12), BE32(b, 16));
    }

    /// <summary>按 libbluray mpls_parse.c 的布局取每个 PlayItem 的 STN 8 个计数（只读校验用）。</summary>
    public static List<PiInfo> ParsePlayItems(byte[] b)
    {
        var (listPos, _, _) = ReadSegmentAddrs(b);
        if (listPos <= 0 || listPos + 10 > b.Length)
            throw new InvalidDataException("MPLS 播放列表段偏移异常");
        int nPi = BE16(b, listPos + 6);
        var result = new List<PiInfo>();
        int p = listPos + 10;
        for (int i = 0; i < nPi; i++)
        {
            if (p + 34 > b.Length) throw new InvalidDataException($"PI#{i + 1} 越界");
            int len = BE16(b, p);
            int end = p + 2 + len;
            if (len < 18 || end > b.Length) throw new InvalidDataException($"PI#{i + 1} 长度非法（{len}）");
            var pi = new PiInfo { Start = p, Len = len, End = end, Clip = Asc(b, p + 2, 5), Codec = Asc(b, p + 7, 4) };
            bool multi = (BE16(b, p + 11) & 0x10) != 0;
            int q = p + 34;
            if (multi)
            {
                if (q + 1 > end) throw new InvalidDataException($"PI#{i + 1} 多角度信息越界");
                int angles = Math.Max(1, (int)b[q]);
                q += 2 + (angles - 1) * 10;
            }
            if (q + 16 > end) throw new InvalidDataException($"PI#{i + 1} STN 越界");
            int stnLen = BE16(b, q);
            int stnEnd = q + 2 + stnLen;
            if (stnLen < 14 || stnEnd > end) throw new InvalidDataException($"PI#{i + 1} STN 长度非法（{stnLen}）");
            for (int k = 0; k < 8; k++) pi.Counts[k] = b[q + 4 + k];
            pi.StnStart = q; pi.StnLen = stnLen; pi.StnEnd = stnEnd;
            result.Add(pi);
            p = end;
        }
        return result;
    }

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static string Asc(byte[] b, int o, int n) => Encoding.ASCII.GetString(b, o, n);
}
