using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// `--mplsx`：把 MPLS 的扩展数据段（ExtensionData）结构 dump 出来，便于诊断 3D / UHD 盘。
/// 只读，不修改任何文件。
/// </summary>
public static class MplsExtDump
{
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    public static string Run(string path)
    {
        var b = File.ReadAllBytes(path);
        var (listPos, markPos, extPos) = MplsExtensionData.ReadSegmentAddrs(b);
        var sb = new StringBuilder();
        sb.AppendLine($"MPLS：{path}");
        sb.AppendLine($"  文件 {b.Length} 字节，版本 {Encoding.ASCII.GetString(b, 4, 4)}");
        sb.AppendLine($"  PlayList 段 @{listPos}，PlayListMark 段 @{markPos}，扩展段 @{(extPos == 0 ? "无（extension_data_start_address = 0）" : extPos.ToString())}");

        List<MplsExtensionData.PiInfo>? pis = null;
        string? piError = null;
        try { pis = MplsExtensionData.ParsePlayItems(b); }
        catch (Exception ex) { piError = ex.Message; }

        if (pis != null)
        {
            sb.AppendLine($"  PlayItem {pis.Count} 个：");
            for (int i = 0; i < pis.Count; i++)
            {
                var pi = pis[i];
                sb.AppendLine($"    PI#{i}：clip {pi.Clip}.m2ts {pi.Codec}，STN @{pi.StnStart} 长度 {pi.StnLen}，"
                            + $"计数 [主视频 {pi.Counts[0]}, 主音轨 {pi.Counts[1]}, PG 字幕 {pi.Counts[2]}, IG 菜单 {pi.Counts[3]}, "
                            + $"次音轨 {pi.Counts[4]}, 次视频 {pi.Counts[5]}, PiP 字幕 {pi.Counts[6]}, DV {pi.Counts[7]}]");
            }
        }
        else
        {
            sb.AppendLine("  ⚠ PlayItem 解析失败：" + piError);
        }

        if (extPos == 0)
        {
            sb.AppendLine();
            sb.AppendLine("扩展数据段：无（该 MPLS 没有 ExtensionData；不是 3D/UHD 扩展播放列表）");
            return sb.ToString();
        }

        MplsExtensionData ext;
        try { ext = MplsExtensionData.Parse(b)!; }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("扩展数据段：结构非法 — " + ex.Message);
            return sb.ToString();
        }

        sb.AppendLine();
        sb.AppendLine($"扩展数据段：@{ext.SegStart}（0x{ext.SegStart:X}），length={ext.SegLen}（段总 {ext.SegTotal} 字节），"
                    + $"data_block_start={ext.DataBlockStart}，块数 {ext.Blocks.Count}");
        bool contiguous = ext.TryValidateContiguous(out var why);
        sb.AppendLine("  块数据布局：" + (contiguous ? "连续（tsMuxer/零售盘常见布局）" : "非连续 — " + why));

        int[][]? piCountsForSs = pis?.Select(p => p.Counts).ToArray();

        for (int i = 0; i < ext.Blocks.Count; i++)
        {
            var blk = ext.Blocks[i];
            var data = ext.BlockBytes(b, blk);
            sb.AppendLine();
            sb.AppendLine($"  [{i}] id={blk.IdText} {blk.Name}");
            sb.AppendLine($"      相对地址 {blk.Addr}（文件偏移 0x{blk.AbsOffset:X}），长度 {blk.Length}");

            switch (blk.Id)
            {
                case 0x00020001:
                    sb.Append(DescribeStnSs(data, piCountsForSs));
                    break;
                case 0x00020002:
                    sb.Append(DescribeSubPathExt(data));
                    break;
                case 0x00030005:
                    sb.Append(DescribeStaticMetadata(data));
                    break;
                case 0x00010001:
                    sb.Append(DescribePipMetadata(data));
                    break;
                default:
                    sb.AppendLine("      内容摘要：" + HexSummary(data, 64));
                    break;
            }
        }
        return sb.ToString();
    }

    private static string DescribeStnSs(byte[] data, int[][]? piCounts)
    {
        var sb = new StringBuilder();
        if (piCounts == null)
        {
            sb.AppendLine("      ⚠ 基础 PlayItem 无法解析，跳过 STN_table_SS 结构解析；原始字节：" + HexSummary(data, 96));
            return sb.ToString();
        }
        if (StnTableSs.TryParseBlock(data, piCounts, out var tables, out var why))
        {
            sb.AppendLine($"      STN_table_SS：按 {tables.Count} 个 PlayItem 解析成功");
            for (int i = 0; i < tables.Count; i++) sb.Append(StnTableSs.Describe(data, tables[i], i));
        }
        else
        {
            sb.AppendLine("      ⚠ STN_table_SS 结构无法按已知布局完整解析：" + why);
            sb.AppendLine("      原始字节：" + HexSummary(data, 128));
        }
        return sb.ToString();
    }

    private static string DescribeSubPathExt(byte[] d)
    {
        var sb = new StringBuilder();
        if (d.Length < 6)
        {
            sb.AppendLine("      块过短：" + HexSummary(d, d.Length));
            return sb.ToString();
        }
        int len = BE32(d, 0);
        int count = BE16(d, 4);
        sb.AppendLine($"      SubPath 扩展：length={len}，子路径数 {count}");
        if (len + 4 > d.Length)
            sb.AppendLine($"      ⚠ length 超出块长（块 {d.Length} 字节）");
        int p = 6;
        for (int i = 0; i < count && p + 4 <= d.Length; i++)
        {
            int subLen = BE32(d, p);
            int subEnd = p + 4 + subLen;
            sb.Append($"        子路径[{i}]：length={subLen}");
            if (subEnd > d.Length)
            {
                sb.AppendLine(" ⚠ 越界");
                break;
            }
            int q = p + 4;
            if (q + 6 <= subEnd)
            {
                q++;                       // reserved
                int type = d[q++];
                q += 2;                    // reserved(15)+is_repeat(1)
                q++;                       // reserved
                int nSub = d[q++];
                sb.Append($"，type={type}，SubPlayItem {nSub} 个");
                if (type is 8 or 9 or 10)
                {
                    for (int j = 0; j < nSub && q + 2 <= subEnd; j++)
                    {
                        int spiLen = BE16(d, q);
                        int spiEnd = q + 2 + spiLen;
                        if (spiEnd > subEnd) break;
                        string clip = q + 7 <= d.Length ? Encoding.ASCII.GetString(d, q + 2, 5) : "?????";
                        string codec = q + 11 <= d.Length ? Encoding.ASCII.GetString(d, q + 7, 4) : "????";
                        sb.Append($" · SubPlayItem#{j} clip={clip}.{codec}");
                        q = spiEnd;
                    }
                }
            }
            sb.AppendLine();
            p = subEnd;
        }
        if (p != d.Length)
        {
            int rest = d.Length - p;
            bool padOnly = rest is > 0 and <= 3 && d.AsSpan(p).ToArray().All(x => x == 0);
            if (padOnly)
                sb.AppendLine($"      尾部对齐 {rest} 字节（0）");
            else
                sb.AppendLine($"      （解析到 {p} / 块长 {d.Length}，剩余字节：" + HexSummary(d.AsSpan(p).ToArray(), 32) + "）");
        }
        return sb.ToString();
    }

    private static string DescribeStaticMetadata(byte[] d)
    {
        var sb = new StringBuilder();
        if (d.Length < 8)
        {
            sb.AppendLine("      块过短：" + HexSummary(d, d.Length));
            return sb.ToString();
        }
        int len = BE32(d, 0);
        int count = d[4];
        sb.AppendLine($"      UHD 静态元数据：length={len}，条目数 {count}");
        int p = 8;
        for (int i = 0; i < count && p + 28 <= d.Length; i++)
        {
            int drt = d[p] >> 4;
            int maxCll = BE16(d, p + 24);
            int maxFall = BE16(d, p + 26);
            sb.AppendLine($"        条目[{i}]：dynamic_range_type={drt}（{(drt switch { 0 => "SDR", 1 => "HDR10", 2 => "Dolby Vision", _ => "未定义" })}），"
                        + $"maxCLL={maxCll} nits，maxFALL={maxFall} nits");
            p += 28;
        }
        if (p != d.Length)
            sb.AppendLine($"      （解析到 {p} / 块长 {d.Length}，剩余：" + HexSummary(d.AsSpan(p).ToArray(), 32) + "）");
        return sb.ToString();
    }

    private static string DescribePipMetadata(byte[] d)
    {
        var sb = new StringBuilder();
        if (d.Length < 6)
        {
            sb.AppendLine("      块过短：" + HexSummary(d, d.Length));
            return sb.ToString();
        }
        int len = BE32(d, 0);
        int entries = BE16(d, 4);
        sb.AppendLine($"      PiP 元数据：length={len}，条目数 {entries}");
        sb.AppendLine("      原始字节：" + HexSummary(d, Math.Min(d.Length, 128)));
        return sb.ToString();
    }

    private static string HexSummary(byte[] d, int n)
    {
        int take = Math.Min(d.Length, Math.Max(0, n));
        var sb = new StringBuilder(take * 3);
        for (int i = 0; i < take; i++) sb.Append(d[i].ToString("X2")).Append(i + 1 == take ? "" : " ");
        if (take < d.Length) sb.Append(" …");
        return sb.ToString();
    }
}
