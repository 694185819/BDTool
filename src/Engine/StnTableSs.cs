using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>STN_table_SS 里一条 PG 字幕项（2 字节头 + 可选左右眼/对齐字幕流）。</summary>
public sealed class SsPgEntry
{
    public int Start;          // 相对 STN_table_SS 块数据的偏移
    public int Size;
    public int OffsetSequenceId;
    public bool DialogRegionOffsetValid;
    public bool IsSsPg;
    public bool IsTopAsPg;
    public bool IsBottomAsPg;
    public int LeftEyeOffset = -1, RightEyeOffset = -1;
    public int TopAsOffset = -1, BottomAsOffset = -1;
    public int SsOffsetSequenceId = -1;
}

/// <summary>STN_table_SS 里一条 IG 菜单项（3D 菜单左右眼）。</summary>
public sealed class SsIgEntry
{
    public int Start;
    public int Size;
    public int OffsetSequenceId = -1;   // fixed_offset 时不可读
    public bool FixedOffset;
    public int IgPlaneOffset;
    public bool IsSsIg;
    public int LeftEyeOffset = -1, RightEyeOffset = -1;
}

/// <summary>一个 PlayItem 对应的 STN_table_SS 表。</summary>
public sealed class SsPiTable
{
    public int Start;                 // 相对块数据的偏移
    public int Len;                   // 16 位 length 字段
    public int TotalSize;             // 2 + Len
    public int VideoStart, VideoEnd;
    public int PgArrayStart, PgArrayEnd;
    public List<SsPgEntry> Pg { get; } = new();
    public int IgArrayStart;
    public List<SsIgEntry> Ig { get; } = new();
    public int ContentEnd;            // IG 数组结束（尾部对齐之前）
    public int PadBytes;              // 尾部对齐字节（0/1/2）
    public bool FixedOffsetDuringPopup;
    public int End => Start + TotalSize;
}

/// <summary>
/// STN_table_SS（MPLS 扩展块 2.1）的解析/增量修改。
///
/// 布局依据（唯一公开的读取实现 LAV/libbluray _parse_stn_ss_extension，与零售盘逐字节核对）：
///   length(16) fixed_offset_during_PopUp_flag(1)+reserved(15)
///   number_of_primary_video_stream_entries × [stream_entry(8 位长度) + stream_attributes_ss(8 位长度) + reserved(10)+number_of_offset_sequences(6)]
///   number_of_PG_textST_stream_entries × [offset_id(8) + reserved(4)+dialog_region_offset_valid(1)+is_SS_PG(1)+is_top_AS(1)+is_bottom_AS(1)
///        + is_SS_PG: 左眼 stream_entry + 右眼 stream_entry + reserved(8)+SS_PG_offset_sequence_id(8)
///        + is_top_AS: stream_entry + reserved(8)+top_AS_PG_offset_sequence_id(8)
///        + is_bottom_AS: stream_entry + reserved(8)+bottom_AS_PG_offset_sequence_id(8)]
///   number_of_IG_stream_entries × [offset_id(8)（fixed 时跳过）+ IG_plane_offset(16) + reserved(7)+is_SS_IG(1)
///        + is_SS_IG: 左眼 stream_entry + 右眼 stream_entry + reserved(8)+offset_id(8)]
///   尾部按 32 位对齐补 0
/// 计数取自基础 STN（视频/PG/IG）；读取端用基础计数循环，所以基础计数改动时必须同步本表。
/// </summary>
public static class StnTableSs
{
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];

    /// <summary>解析单张 STN_table_SS 表；失败返回 false 并给出人类可读原因（用于拒绝写入）。</summary>
    public static bool TryParseTable(byte[] block, int pos, int[] baseCounts, out SsPiTable? table, out string? why)
    {
        table = null;
        why = null;
        if (baseCounts.Length < 4) { why = "基础 STN 计数不足"; return false; }
        if (pos < 0 || pos + 4 > block.Length) { why = "表头越界"; return false; }
        int len = BE16(block, pos);
        int total = 2 + len;
        int end = pos + total;
        if (len < 6 || end > block.Length)
        {
            why = $"表长非法（length={len}，块内偏移 {pos}，块长 {block.Length}）";
            return false;
        }
        var t = new SsPiTable { Start = pos, Len = len, TotalSize = total };
        t.FixedOffsetDuringPopup = (block[pos + 2] & 0x80) != 0;
        int p = pos + 4;

        int nVideo = baseCounts[0], nPg = baseCounts[2], nIg = baseCounts[3];
        if (nVideo < 0 || nPg < 0 || nIg < 0) { why = "基础 STN 计数为负"; return false; }
        if ((total & 1) != 0) { why = $"表长 {total} 不是 16 位对齐"; return false; }

        // 主视频（依赖视图 MVC）
        t.VideoStart = p;
        for (int i = 0; i < nVideo; i++)
        {
            if (!SkipStreamEntry(block, ref p, end, out why, $"主视频[{i}]")) { return false; }
            if (!SkipStreamEntry(block, ref p, end, out why, $"主视频[{i}] 属性")) { return false; }
            if (p + 2 > end) { why = $"主视频[{i}] 的 offset_sequences 越界"; return false; }
            p += 2;
        }
        t.VideoEnd = p;

        // PG 字幕
        t.PgArrayStart = p;
        for (int i = 0; i < nPg; i++)
        {
            int s = p;
            if (p + 2 > end) { why = $"PG[{i}] 表头越界"; return false; }
            var e = new SsPgEntry
            {
                Start = s,
                OffsetSequenceId = block[p],
                DialogRegionOffsetValid = (block[p + 1] & 0x08) != 0,
                IsSsPg = (block[p + 1] & 0x04) != 0,
                IsTopAsPg = (block[p + 1] & 0x02) != 0,
                IsBottomAsPg = (block[p + 1] & 0x01) != 0,
            };
            p += 2;
            if (e.IsSsPg)
            {
                e.LeftEyeOffset = p;
                if (!SkipStreamEntry(block, ref p, end, out why, $"PG[{i}] 左眼")) return false;
                e.RightEyeOffset = p;
                if (!SkipStreamEntry(block, ref p, end, out why, $"PG[{i}] 右眼")) return false;
                if (p + 2 > end) { why = $"PG[{i}] 的 SS_PG 偏移越界"; return false; }
                e.SsOffsetSequenceId = block[p + 1];
                p += 2;
            }
            if (e.IsTopAsPg)
            {
                e.TopAsOffset = p;
                if (!SkipStreamEntry(block, ref p, end, out why, $"PG[{i}] 上对齐字幕")) return false;
                if (p + 2 > end) { why = $"PG[{i}] 上对齐字幕偏移越界"; return false; }
                p += 2;
            }
            if (e.IsBottomAsPg)
            {
                e.BottomAsOffset = p;
                if (!SkipStreamEntry(block, ref p, end, out why, $"PG[{i}] 下对齐字幕")) return false;
                if (p + 2 > end) { why = $"PG[{i}] 下对齐字幕偏移越界"; return false; }
                p += 2;
            }
            e.Size = p - s;
            t.Pg.Add(e);
        }
        t.PgArrayEnd = p;

        // IG 菜单（3D 左/右眼）
        t.IgArrayStart = p;
        for (int i = 0; i < nIg; i++)
        {
            int s = p;
            if (p + 4 > end) { why = $"IG[{i}] 表头越界"; return false; }
            var e = new SsIgEntry { Start = s, FixedOffset = t.FixedOffsetDuringPopup };
            if (!t.FixedOffsetDuringPopup) e.OffsetSequenceId = block[p];
            p += 1;
            e.IgPlaneOffset = BE16(block, p);
            p += 2;
            e.IsSsIg = (block[p] & 0x01) != 0;
            p += 1;
            if (e.IsSsIg)
            {
                e.LeftEyeOffset = p;
                if (!SkipStreamEntry(block, ref p, end, out why, $"IG[{i}] 左眼")) return false;
                e.RightEyeOffset = p;
                if (!SkipStreamEntry(block, ref p, end, out why, $"IG[{i}] 右眼")) return false;
                if (p + 2 > end) { why = $"IG[{i}] 的 SS_IG 偏移越界"; return false; }
                p += 2;
            }
            e.Size = p - s;
            t.Ig.Add(e);
        }
        t.ContentEnd = p;

        int pad = end - p;
        if (pad < 0 || pad > 3)
        {
            why = $"IG 之后剩余 {pad} 字节（允许 0~3 字节 32 位对齐）";
            return false;
        }
        for (int i = 0; i < pad; i++)
        {
            if (block[p + i] != 0) { why = $"尾部对齐 {pad} 字节中有非 0 数据"; return false; }
        }
        t.PadBytes = pad;
        table = t;
        return true;
    }

    /// <summary>解析扩展块 2.1 里的全部表（每个 PlayItem 一张）；失败时 why 可直接展示给用户。</summary>
    public static bool TryParseBlock(byte[] block, IReadOnlyList<int[]> piCounts, out List<SsPiTable> tables, out string? why)
    {
        tables = new List<SsPiTable>();
        why = null;
        int pos = 0;
        for (int i = 0; i < piCounts.Count; i++)
        {
            if (!TryParseTable(block, pos, piCounts[i], out var t, out why))
            {
                why = $"PlayItem#{i}：" + why;
                tables.Clear();
                return false;
            }
            tables.Add(t!);
            pos = t!.End;
        }
        if (pos != block.Length)
        {
            why = $"按 {piCounts.Count} 个 PlayItem 解析后仍有 {block.Length - pos} 字节未解释";
            tables.Clear();
            return false;
        }
        return true;
    }

    /// <summary>
    /// 在 PG 数组末尾插入一条 PG 项并按 32 位对齐重算表长，返回新的 2.1 块（其余字节不变）。
    /// entry 通常为 2 字节普通 PG 项：offset_id(8, 0xFF=无 3D 偏移) + flags(8, 全 0)。
    /// </summary>
    public static byte[] AppendPgEntry(byte[] block, SsPiTable t, byte[] entry)
    {
        if (entry.Length is not (2 or 24 or 26))
            throw new InvalidDataException($"STN_table_SS PG 项长度 {entry.Length} 不是 2/24/26 字节");
        int contentLen = t.ContentEnd - t.Start;         // 含 2 字节 length
        int newContentLen = contentLen + entry.Length;
        int align = t.TotalSize % 4 == 0 ? 4 : 2;         // 保持原表的对齐档位
        int newTotal = (newContentLen + align - 1) / align * align;
        if (newTotal > 0xFFFF + 2)
            throw new InvalidDataException($"STN_table_SS 追加后表长 {newTotal} 超过 16 位 length 上限");
        int pad = newTotal - newContentLen;

        var tbl = new List<byte>(newTotal);
        for (int i = t.Start; i < t.PgArrayEnd; i++) tbl.Add(block[i]);   // length+flags+video+PG 数组
        tbl.AddRange(entry);
        for (int i = t.IgArrayStart; i < t.ContentEnd; i++) tbl.Add(block[i]); // IG 数组
        for (int i = 0; i < pad; i++) tbl.Add(0);
        int newLen = newTotal - 2;
        tbl[0] = (byte)(newLen >> 8);
        tbl[1] = (byte)newLen;

        var outBlock = new byte[block.Length - t.TotalSize + newTotal];
        Buffer.BlockCopy(block, 0, outBlock, 0, t.Start);
        Buffer.BlockCopy(tbl.ToArray(), 0, outBlock, t.Start, newTotal);
        Buffer.BlockCopy(block, t.End, outBlock, t.Start + newTotal, block.Length - t.End);
        return outBlock;
    }

    /// <summary>人类可读的单表摘要（--mplsx 用）。</summary>
    public static string Describe(byte[] block, SsPiTable t, int piIndex)
    {
        var vids = EnumerateVideo(block, t).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"      PlayItem#{piIndex}：表长 {t.Len}（共 {t.TotalSize} 字节）"
                    + (t.FixedOffsetDuringPopup ? "，fixed_offset_during_PopUp=1" : ""));
        sb.AppendLine($"        主视频项 {vids.Count}，PG 项 {t.Pg.Count}，IG 项 {t.Ig.Count}，尾部对齐 {t.PadBytes} 字节");

        foreach (var (i, type, pid, coding) in vids)
            sb.AppendLine($"        主视频[{i}]：stream_entry 类型 {type}，PID 0x{pid:X4}，coding 0x{coding:X2}，"
                        + "含 number_of_offset_sequences（2 字节）");
        for (int i = 0; i < t.Pg.Count; i++)
        {
            var e = t.Pg[i];
            sb.Append($"        PG[{i}]：offset_sequence_id=0x{e.OffsetSequenceId:X2}"
                    + $" is_SS_PG={(e.IsSsPg ? 1 : 0)} is_top_AS={(e.IsTopAsPg ? 1 : 0)} is_bottom_AS={(e.IsBottomAsPg ? 1 : 0)}"
                    + $" dialog_region={(e.DialogRegionOffsetValid ? 1 : 0)}");
            if (e.IsSsPg)
                sb.Append($" · 左右眼 PID 0x{StreamEntryPid(block, e.LeftEyeOffset):X4}/0x{StreamEntryPid(block, e.RightEyeOffset):X4}"
                        + $" · SS_offset_id=0x{e.SsOffsetSequenceId:X2}");
            sb.AppendLine();
        }
        for (int i = 0; i < t.Ig.Count; i++)
        {
            var e = t.Ig[i];
            sb.Append($"        IG[{i}]：" + (e.FixedOffset ? "offset_id=固定值(不读)" : $"offset_sequence_id=0x{e.OffsetSequenceId:X2}")
                    + $" IG_plane_offset={e.IgPlaneOffset} is_SS_IG={(e.IsSsIg ? 1 : 0)}");
            if (e.IsSsIg)
                sb.Append($" · 左右眼 PID 0x{StreamEntryPid(block, e.LeftEyeOffset):X4}/0x{StreamEntryPid(block, e.RightEyeOffset):X4}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static IEnumerable<(int Index, int Type, int Pid, int Coding)> EnumerateVideo(byte[] block, SsPiTable t)
    {
        int p = t.VideoStart;
        int i = 0;
        while (p < t.VideoEnd)
        {
            int s = p;
            int slen = block[p++];
            int type = block[p];
            int pid = type switch
            {
                1 => BE16(block, p + 1),
                2 => BE16(block, p + 3),
                3 or 4 => BE16(block, p + 2),
                _ => 0,
            };
            p = s + 1 + slen;
            int alen = block[p++];
            int coding = alen >= 1 ? block[p] : 0;
            p += alen + 2;
            yield return (i++, type, pid, coding);
        }
    }

    private static int StreamEntryPid(byte[] block, int offset)
    {
        if (offset < 0 || offset + 2 > block.Length) return 0;
        int len = block[offset];
        int p = offset + 1;
        if (len < 1 || p + len > block.Length) return 0;
        return block[p] switch
        {
            1 => p + 3 <= block.Length ? BE16(block, p + 1) : 0,
            2 => p + 5 <= block.Length ? BE16(block, p + 3) : 0,
            3 or 4 => p + 4 <= block.Length ? BE16(block, p + 2) : 0,
            _ => 0,
        };
    }

    /// <summary>跳过一条 stream_entry（8 位长度字节 + 正文）。</summary>
    private static bool SkipStreamEntry(byte[] b, ref int p, int end, out string? why, string what)
    {
        why = null;
        if (p + 1 > end) { why = $"{what} 的 stream_entry 越界"; return false; }
        int len = b[p];
        p += 1;
        if (p + len > end) { why = $"{what} 的 stream_entry 长度 {len} 越界"; return false; }
        p += len;
        return true;
    }
}
