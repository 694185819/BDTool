using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 【Y】盘体检（<see cref="DiscCheck"/>）的合成数据自检：
///   Y1 纯合成 BDMV（index / MovieObject / PLAYLIST / CLIPINF / STREAM / BACKUP / CERTIFICATE 齐备：
///      1 个 PI、STN 视频+音轨、含 PAT 式 PMT、EP_map 与 m2ts 逐条对齐、3 个升序章节）→ 11 项全 Ok、结论"可刻盘"；
///   Y2 缺文件（index.bdmv / m2ts）→ 文件完整性 + 结构一致性 Error、建议里给出"补全必需文件"；
///   Y3 STN 声明了 PMT 里没有的 PID（"注入没生效"）→ 结构一致性 Error + 建议"用 --apply2 重新注入"；
///   Y4 BACKUP 与主文件不一致 → Warning/Error（可检出）；
///   Y5 单项抛异常不影响其它项（注入故障到"章节"检查）。
/// 全部为合成数据（不读真实盘），秒级。
/// </summary>
public static partial class SelfTest
{
    /// <summary>Y 组使用的合成盘根目录名。</summary>
    private static void RunDiscCheck(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【Y】盘体检（DiscCheck：文件完整性 / 结构一致性 / EP_map / PMT / 3D / 扩展段 / 章节 / BACKUP / CERTIFICATE / 建议）");

        // ---------------------------------------------------------------- Y1
        c.Item("Y1 纯合成 BDMV（完好）→ 11 项全 Ok、结论可刻盘、无跳过", () =>
        {
            var root = Path.Combine(tempDir, "Y1");
            DiscBuildDisc(root);

            var r = DiscCheck.Run(root, new DiscCheckOptions());
            Must(r.Items.Count == 11, $"检查项 {r.Items.Count} 个，期望 11");
            Must(r.Errors == 0, $"有 {r.Errors} 项错误：" + DiscFailedText(r));
            Must(r.Warnings == 0, $"有 {r.Warnings} 项警告：" + DiscFailedText(r));
            Must(r.Skipped == 0, $"有 {r.Skipped} 项跳过（完好盘不应跳过）：" + DiscFailedText(r));
            Must(r.Oks == 11, $"通过 {r.Oks} 项，期望 11");
            Must(r.Verdict.Contains("可刻盘", StringComparison.Ordinal), $"总判定「{r.Verdict}」不是可刻盘");

            var text = DiscCheck.Format(r);
            Must(text.Contains("BDTool 盘体检", StringComparison.Ordinal), "报告缺少标题行");
            Must(text.Contains("结论：11 项检查，11 通过 / 0 警告 / 0 错误 / 0 跳过", StringComparison.Ordinal),
                 "报告结论行不对：" + DiscLineOf(text, "结论："));
            Must(text.Contains("可刻盘", StringComparison.Ordinal), "报告里没有「可刻盘」");

            // 关键检查项都得在
            foreach (var cat in new[] { "盘型", "文件完整性", "结构一致性", "EP_map", "PMT", "3D 交织", "扩展段", "章节", "BACKUP", "CERTIFICATE", "TrueHD" })
                Must(DiscItem(r, cat) != null, $"缺少检查项「{cat}」");

            var files = DiscItem(r, "文件完整性")!;
            Must(files.Summary.Contains("长度与 CLPI 声明全部一致", StringComparison.Ordinal),
                 $"文件完整性结论不对：{files.Summary}");
            var st = DiscItem(r, "结构一致性")!;
            Must(st.Summary.Contains("STN 的 2 条流全部在 PMT 中", StringComparison.Ordinal),
                 $"结构一致性结论不对：{st.Summary}");
            var ep = DiscItem(r, "EP_map")!;
            Must(ep.Summary.Contains("3 条", StringComparison.Ordinal), $"EP_map 结论不对：{ep.Summary}");
            var chap = DiscItem(r, "章节")!;
            Must(chap.Summary.Contains("3 个", StringComparison.Ordinal), $"章节结论不对：{chap.Summary}");
        });

        // ---------------------------------------------------------------- Y2
        c.Item("Y2 缺文件（index.bdmv + 主 clip）→ Error + 建议补全必需文件", () =>
        {
            var root = DiscBuildCopy(tempDir, "Y2");
            File.Delete(Path.Combine(root, "BDMV", "index.bdmv"));
            File.Delete(Path.Combine(root, "BDMV", "STREAM", "00001.m2ts"));

            var r = DiscCheck.Run(root, new DiscCheckOptions());
            Must(r.Errors > 0, "缺文件却没有报 Error");
            Must(!r.Verdict.Contains("可刻盘", StringComparison.Ordinal) || r.Verdict.Contains("不可刻盘", StringComparison.Ordinal),
                 "有错误时总判定仍是可刻盘");

            var files = DiscItem(r, "文件完整性")!;
            Must(files.Status == CheckStatus.Error, $"文件完整性状态 {files.Status}，期望 Error");
            Must(files.Summary.Contains("必需文件", StringComparison.Ordinal)
                 || files.Details.Any(d => d.Contains("index.bdmv", StringComparison.Ordinal)),
                 "文件完整性没有指出缺少 index.bdmv：" + files.Summary);

            var st = DiscItem(r, "结构一致性")!;
            Must(st.Status == CheckStatus.Error, $"结构一致性状态 {st.Status}，期望 Error（MPLS 引用的 clip 已删）");

            Must(r.Recommendations.Any(x => x.Contains("必需文件", StringComparison.Ordinal)
                                            || x.Contains("补齐", StringComparison.Ordinal)),
                 "建议里没有「补全必需文件/补齐 clip」：" + string.Join(" | ", r.Recommendations));
            Must(r.Recommendations.Any(x => x.Contains("不可刻盘", StringComparison.Ordinal)
                                            || x.Contains("先修复", StringComparison.Ordinal)),
                 "建议里没有「先修复再刻盘」：" + string.Join(" | ", r.Recommendations));
        });

        // ---------------------------------------------------------------- Y3
        c.Item("Y3 STN 声明了 PMT 里没有的 PID → 结构一致性 Error + 建议 --apply2 重新注入", () =>
        {
            var root = DiscBuildCopy(tempDir, "Y3");
            // 只改写 MPLS：STN 多一条 PG 字幕 0x1200，PMT 仍旧只有视频+音轨（= 注入只写了 STN 没写 PMT）
            File.WriteAllBytes(Path.Combine(root, "BDMV", "PLAYLIST", "00001.mpls"), DiscBuildMpls(0x1200));

            var r = DiscCheck.Run(root, new DiscCheckOptions());
            var st = DiscItem(r, "结构一致性")!;
            Must(st.Status == CheckStatus.Error, $"结构一致性状态 {st.Status}，期望 Error（STN 有 PMT 没有的 PID）");
            Must(st.Details.Any(d => d.Contains("0x1200", StringComparison.Ordinal)),
                 "结构一致性明细里没有指出 0x1200：" + string.Join(" | ", st.Details));
            Must(r.Recommendations.Any(x => x.Contains("--apply2", StringComparison.Ordinal)),
                 "建议里没有「用 --apply2 重新注入」：" + string.Join(" | ", r.Recommendations));

            var pmt = DiscItem(r, "PMT")!;
            Must(pmt.Status == CheckStatus.Warning, $"PMT 项状态 {pmt.Status}，期望 Warning（流集合与 STN 不一致）");
        });

        // ---------------------------------------------------------------- Y4
        c.Item("Y4 BACKUP 与主文件不一致 → 检出为 Warning/Error", () =>
        {
            var root = DiscBuildCopy(tempDir, "Y4");
            var bak = Path.Combine(root, "BDMV", "BACKUP", "index.bdmv");
            var bytes = File.ReadAllBytes(bak);
            File.WriteAllBytes(bak, Concat(bytes, new byte[] { 0x00, 0x00, 0x00 }));   // 长度也不同

            var r = DiscCheck.Run(root, new DiscCheckOptions());
            var b = DiscItem(r, "BACKUP")!;
            Must(b.Status is CheckStatus.Warning or CheckStatus.Error, $"BACKUP 项状态 {b.Status}，期望 Warning/Error");
            Must(b.Summary.Contains("不一致", StringComparison.Ordinal)
                 || b.Details.Any(d => d.Contains("不一致", StringComparison.Ordinal)),
                 "BACKUP 项没有指出不一致：" + b.Summary);
            Must(r.Recommendations.Any(x => x.Contains("BACKUP", StringComparison.Ordinal)),
                 "建议里没有 BACKUP 修复提示：" + string.Join(" | ", r.Recommendations));
            // 其它项不应因此变成错误
            Must(DiscItem(r, "文件完整性")!.Status == CheckStatus.Ok, "BACKUP 不一致不应影响文件完整性项的结论");
        });

        // ---------------------------------------------------------------- Y5
        c.Item("Y5 单项抛异常不影响其它项（注入故障到「章节」检查）", () =>
        {
            var root = DiscBuildCopy(tempDir, "Y5");
            var opt = new DiscCheckOptions
            {
                FaultInject = cat =>
                {
                    if (cat == "章节") throw new InvalidOperationException("自检注入的故障");
                },
            };
            var r = DiscCheck.Run(root, opt);

            var chap = DiscItem(r, "章节")!;
            Must(chap.Status == CheckStatus.Error, $"注入故障的章节项状态 {chap.Status}，期望 Error");
            Must(chap.Summary.Contains("检查异常", StringComparison.Ordinal),
                 $"章节项摘要没有记录异常：{chap.Summary}");
            Must(r.Items.Count == 11, $"异常项影响了检查项数量：{r.Items.Count} ≠ 11");
            Must(DiscItem(r, "文件完整性")!.Status == CheckStatus.Ok, "章节项异常影响了文件完整性项");
            Must(DiscItem(r, "结构一致性")!.Status == CheckStatus.Ok, "章节项异常影响了结构一致性项");
            Must(r.Errors == 1, $"错误数 {r.Errors}，期望 1（只有章节项）");
        });
    }

    // ================================================================ 合成 BDMV

    /// <summary>
    /// 合成一张"完好"的最小 BDMV：
    ///   index.bdmv / MovieObject.bdmv / PLAYLIST/00001.mpls（1 个 PI、STN 视频 0x1011 + 音轨 0x1100、3 个章节点）
    ///   CLIPINF/00001.clpi（EP_map 3 条，num_source_packets = 实际记录数）
    ///   STREAM/00001.m2ts（1 个 PMT + 3 个视频 AU + 1 个音频 PES）
    ///   BACKUP（主文件的逐字节副本）+ CERTIFICATE/BACKUP（占位）
    /// </summary>
    private static void DiscBuildDisc(string root)
    {
        var bdmv = Path.Combine(root, "BDMV");
        var playlistDir = Path.Combine(bdmv, "PLAYLIST");
        var clpiDir = Path.Combine(bdmv, "CLIPINF");
        var streamDir = Path.Combine(bdmv, "STREAM");
        var backupDir = Path.Combine(bdmv, "BACKUP");
        Directory.CreateDirectory(playlistDir);
        Directory.CreateDirectory(clpiDir);
        Directory.CreateDirectory(streamDir);
        Directory.CreateDirectory(Path.Combine(backupDir, "PLAYLIST"));
        Directory.CreateDirectory(Path.Combine(backupDir, "CLIPINF"));
        Directory.CreateDirectory(Path.Combine(root, "CERTIFICATE"));

        // ---- STREAM/00001.m2ts：PMT(0x0100) + 3 个视频 AU(0x1011) + 1 个音频 PES(0x1100)
        var pmtSection = DiscBuildPmt((ushort)0x1011, ((ushort)0x1011, (byte)0x1B), ((ushort)0x1100, (byte)0x86));
        var pmtPackets = PmtSection.Packetize(pmtSection, 0x0100, 0, out _);
        Must(pmtPackets.Count == 1, $"合成 PMT 应只占 1 个 TS 包，实际 {pmtPackets.Count}");

        var packets = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0100, true, pmtPackets[0][4..]),
        };
        var epEntries = new List<(long Pts, long Spn)>();
        foreach (var pts in new long[] { 204800, 409600, 614400 })
        {
            long spn = packets.Count;
            var es = Concat(H264Aud(), H264Sps(), H264Idr());
            packets.Add((VideoPid, true, Concat(PesHeader(pts, es.Length), es)));
            epEntries.Add((pts, spn));
        }
        packets.Add((0x1100, true, Concat(PesHeader(204800, 8), Repeat(0x00, 8))));
        var m2ts = BuildM2ts(packets);
        File.WriteAllBytes(Path.Combine(streamDir, "00001.m2ts"), m2ts);
        long totalPackets = m2ts.Length / RecordSize;

        // ---- CLIPINF/00001.clpi：EP_map + ProgramInfo 地址清零 + num_source_packets 改成实际记录数
        var clpiPath = Path.Combine(clpiDir, "00001.clpi");
        WriteSyntheticClpi(clpiPath, epEntries);
        var clpi = File.ReadAllBytes(clpiPath);
        WriteBe32(clpi, 12, 0);                       // ProgramInfo 地址清零（合成 CLPI 没有 ProgramInfo，PMT PID 回退 0x0100）
        WriteBe32(clpi, 56, (uint)totalPackets);      // num_source_packets = 实际记录数（文件完整性检查用）
        File.WriteAllBytes(clpiPath, clpi);

        // ---- PLAYERLIST/00001.mpls + index.bdmv / MovieObject.bdmv
        var mpls = DiscBuildMpls(null);
        var mplsPath = Path.Combine(playlistDir, "00001.mpls");
        File.WriteAllBytes(mplsPath, mpls);
        File.WriteAllBytes(Path.Combine(bdmv, "index.bdmv"), BuildIndexBdmv());
        File.WriteAllBytes(Path.Combine(bdmv, "MovieObject.bdmv"), BuildMovieObjectBdmv());

        // ---- BACKUP：主文件逐字节副本（index / MovieObject / PLAYLIST / CLIPINF）
        File.WriteAllBytes(Path.Combine(backupDir, "index.bdmv"), File.ReadAllBytes(Path.Combine(bdmv, "index.bdmv")));
        File.WriteAllBytes(Path.Combine(backupDir, "MovieObject.bdmv"), File.ReadAllBytes(Path.Combine(bdmv, "MovieObject.bdmv")));
        File.WriteAllBytes(Path.Combine(backupDir, "PLAYLIST", "00001.mpls"), mpls);
        File.WriteAllBytes(Path.Combine(backupDir, "CLIPINF", "00001.clpi"), clpi);

        // ---- CERTIFICATE/BACKUP 占位（--iso 封装时自动补建的同款结构）
        File.WriteAllBytes(Path.Combine(root, "CERTIFICATE", "BACKUP"), new byte[1]);
    }

    /// <summary>把 Y1 的合成盘复制一份（Y2..Y5 在副本上做破坏，互不影响）。</summary>
    private static string DiscBuildCopy(string tempDir, string name)
    {
        var src = Path.Combine(tempDir, "Y1");
        var dst = Path.Combine(tempDir, name);
        foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(src, dst, StringComparison.OrdinalIgnoreCase));
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(src, dst, StringComparison.OrdinalIgnoreCase), true);
        Directory.CreateDirectory(dst);
        return dst;
    }

    /// <summary>
    /// 合成 MPLS：1 个 PlayItem（clip 00001，in=0 / out=900000 @45kHz = 20 s），
    /// STN = 视频 0x1011 + 音轨 0x1100（<paramref name="extraStnPid"/> 非空时再声明一条 PMT 里没有的字幕流），
    /// PlayListMark = 3 个章节点（0 / 5 / 10 s）。
    /// </summary>
    private static byte[] DiscBuildMpls(ushort? extraStnPid)
    {
        var stnMs = new MemoryStream();
        stnMs.Write(BE16(0));                                        // STN length 占位
        stnMs.Write(new byte[2]);                                    // reserved
        stnMs.Write(new byte[] { 1, 1, (byte)(extraStnPid.HasValue ? 1 : 0), 0, 0, 0, 0, 0 });
        stnMs.Write(new byte[4]);                                    // reserved
        stnMs.Write(BuildEntry(0x1011, 0x1B, new byte[] { 0x61, 0, 0, 0 }));
        stnMs.Write(BuildEntry(0x1100, 0x86, new byte[] { 0x61, (byte)'e', (byte)'n', (byte)'g' }));
        if (extraStnPid.HasValue)
            stnMs.Write(BuildEntry(extraStnPid.Value, 0x90, new byte[] { (byte)'z', (byte)'h', (byte)'o', 0 }));
        var stn = stnMs.ToArray();
        W16(stn, 0, stn.Length - 2);

        var pi = new List<byte>();
        var piHead = new byte[34];
        Encoding.ASCII.GetBytes("00001").CopyTo(piHead, 2);
        Encoding.ASCII.GetBytes("M2TS").CopyTo(piHead, 7);
        W16(piHead, 11, 0x0001);                                     // multi_angle=0, connection_condition=1
        W32(piHead, 14, 0);                                          // in_time  @45kHz
        W32(piHead, 18, 900000);                                     // out_time @45kHz = 20 s
        pi.AddRange(piHead);
        pi.AddRange(stn);
        var piBytes = pi.ToArray();
        W16(piBytes, 0, piBytes.Length - 2);
        var piEnd = piBytes;                                         // PI 长度字段不含自身 2 字节

        var secBody = new List<byte>();
        secBody.AddRange(new byte[2]);                               // reserved
        secBody.AddRange(BE16(1));                                   // num_playitems
        secBody.AddRange(BE16(0));                                   // num_subpaths
        secBody.AddRange(piEnd);
        var playlist = new List<byte>();
        playlist.AddRange(BE32(secBody.Count));
        playlist.AddRange(secBody);

        // PlayListMark：3 个章节点 0 / 5 / 10 s（mark_time_stamp 原生 45kHz）
        var marks = new List<byte>();
        int markCount = 3;
        marks.AddRange(BE32(2 + 14 * markCount));
        marks.AddRange(BE16(markCount));
        foreach (var ts45 in new long[] { 0, 225000, 450000 })
        {
            marks.Add(0x00);                                         // reserved
            marks.Add(0x01);                                         // mark_type=1（章节点）
            marks.AddRange(BE16(0));                                 // ref_to_PlayItem_id
            marks.AddRange(BE32((int)ts45));                         // mark_time_stamp @45kHz
            marks.AddRange(BE16(0xFFFF));                            // entry_ES_PID（不指向具体流）
            marks.AddRange(BE32(0));                                 // duration
        }

        int listPos = 58;
        int markPos = listPos + playlist.Count;
        var file = new List<byte>();
        file.AddRange(MplsHeader(listPos, markPos, 0));
        file.AddRange(playlist);
        file.AddRange(marks);
        return file.ToArray();
    }

    /// <summary>合成 PMT section（含 CRC；程序号 1、PCR=pcrPid、ES_info 全 0）。</summary>
    private static byte[] DiscBuildPmt(ushort pcrPid, params (ushort Pid, byte Type)[] streams)
    {
        int esLen = streams.Length * 5;
        int secLen = 9 + esLen + 4;                                   // section_length 起：program_number..CRC
        var sec = new byte[3 + secLen];
        sec[0] = 0x02;                                                // table_id = PMT
        sec[1] = (byte)(0xB0 | ((secLen >> 8) & 0x0F));
        sec[2] = (byte)(secLen & 0xFF);
        sec[3] = 0x00; sec[4] = 0x01;                                 // program_number = 1
        sec[5] = 0xC1;                                                // version=0 / current_next=1
        sec[6] = 0x00; sec[7] = 0x00;                                 // section_number / last_section_number
        sec[8] = (byte)(0xE0 | ((pcrPid >> 8) & 0x1F));
        sec[9] = (byte)(pcrPid & 0xFF);
        sec[10] = 0xF0; sec[11] = 0x00;                               // program_info_length = 0
        int p = 12;
        foreach (var (pid, type) in streams)
        {
            sec[p] = type;
            sec[p + 1] = (byte)(0xE0 | ((pid >> 8) & 0x1F));
            sec[p + 2] = (byte)(pid & 0xFF);
            sec[p + 3] = 0xF0; sec[p + 4] = 0x00;                     // ES_info_length = 0
            p += 5;
        }
        var crc = PmtSection.Crc32Mpeg(sec.AsSpan(0, sec.Length - 4));
        sec[^4] = (byte)(crc >> 24); sec[^3] = (byte)(crc >> 16);
        sec[^2] = (byte)(crc >> 8); sec[^1] = (byte)crc;
        return sec;
    }

    // ---- 结果查询小工具

    private static CheckItem? DiscItem(DiscCheckResult r, string category) =>
        r.Items.FirstOrDefault(i => i.Category == category);

    private static string DiscFailedText(DiscCheckResult r) =>
        string.Join("；", r.Items.Where(i => i.Status is CheckStatus.Error or CheckStatus.Warning or CheckStatus.Skipped)
                                 .Select(i => $"{i.Category}={i.Status}（{i.Summary}）"));

    private static string DiscLineOf(string text, string prefix)
    {
        foreach (var line in text.Split('\n'))
            if (line.TrimStart().StartsWith(prefix, StringComparison.Ordinal)) return line.Trim();
        return "（未找到 " + prefix + " 行）";
    }
}
