using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 自检套件【N】：结构修复的回归断言（合成数据，不依赖真实盘）——
///   · MPLS 扩展段 2.1（STN_table_SS）解析 / 追加字幕时同步 2.1 / 形态无法识别时拒绝
///   · 删主音轨时二级音频/视频引用重编号（含数组奇偶补齐）
///   · 3D 盘删字幕/视频/菜单会被拒绝（不允许静默写坏 STN_table_SS）
///   · index.bdmv / MovieObject.bdmv / BDJO 的正确偏移解析、GPR 数据流、BD-J 识别
///   · --mplsx 扩展段 dump 文本
/// </summary>
public static partial class SelfTest
{
    // ================================================================ N. 结构修复

    private static void RunStructure(Checklist c, string tempDir, string? kiki)
    {
        c.Line("");
        c.Line("【N】结构修复：MPLS 2.1 STN_table_SS 同步 / 二级引用重编号 / index·MovieObject·BDJO / --mplsx");

        byte[] ssMpls;
        try { ssMpls = BuildSsTestMpls(2, 2); }
        catch (Exception ex) { c.Item("N 合成 3D MPLS", () => throw ex); return; }

        c.Item("N1 扩展段解析：2.1 STN_table_SS（主视频 1 / PG 2 / IG 2）与 2.2 SubPath 块都能按布局读出", () =>
        {
            var ext = MplsExtensionData.Parse(ssMpls);
            Must(ext != null, "扩展段应为非空");
            Must(ext!.Blocks.Count == 2, $"扩展块数应为 2，实际 {ext.Blocks.Count}");
            var ss = ext.Find(2, 1);
            var sp = ext.Find(2, 2);
            Must(ss != null && sp != null, "应同时有 2.1 与 2.2 块");
            Must(ext.TryValidateContiguous(out var why), "扩展块数据区应为连续布局：" + why);
            var pis = MplsExtensionData.ParsePlayItems(ssMpls);
            Must(pis.Count == 1, $"PlayItem 数应为 1，实际 {pis.Count}");
            Must(StnTableSs.TryParseBlock(ext.BlockBytes(ssMpls, ss!), new[] { pis[0].Counts }, out var tables, out var parseWhy),
                 "STN_table_SS 解析失败：" + parseWhy);
            Must(tables.Count == 1, "应有 1 张 STN_table_SS 表");
            var t = tables[0];
            Must(t.Pg.Count == 2, $"STN_table_SS PG 项应为 2，实际 {t.Pg.Count}");
            Must(t.Ig.Count == 2, $"STN_table_SS IG 项应为 2，实际 {t.Ig.Count}");
            Must(t.FixedOffsetDuringPopup, "测试盘应带 fixed_offset_during_PopUp_flag=1");

            var dump = MplsExtDump.Run(WriteTemp(tempDir, "N1_ss.mpls", ssMpls));
            Must(dump.Contains("2.1 STN_table_SS"), "--mplsx 输出缺少 2.1 块说明");
            Must(dump.Contains("PG 项 2") && dump.Contains("IG 项 2"), "--mplsx 输出缺少 2.1 计数摘要");
            Must(dump.Contains("2.2 SubPath"), "--mplsx 输出缺少 2.2 块说明");
        });

        c.Item("N2 3D 追加字幕：基础 STN PG +1，同时 2.1 的 PG 数组 +1 条（0xFF 普通 PG），IG/2.2 原样保留", () =>
        {
            var src = WriteTemp(tempDir, "N2_in.mpls", ssMpls);
            var dst = Path.Combine(tempDir, "N2_out.mpls");
            var msg = BdmvWriter.AppendPgToMpls(src, dst, 0x12A2, "zho", 0);
            var outBytes = File.ReadAllBytes(dst);
            var extIn = MplsExtensionData.Parse(ssMpls)!;
            var extOut = MplsExtensionData.Parse(outBytes)!;
            int ssDelta = (int)extOut.Find(2, 1)!.Length - (int)extIn.Find(2, 1)!.Length;
            Must(ssDelta is 0 or 2 or 4, $"2.1 块增量应为 0/2/4 字节（32 位对齐），实际 {ssDelta}");
            Must(outBytes.Length == ssMpls.Length + 16 + ssDelta,
                 $"文件长度应为 {ssMpls.Length + 16 + ssDelta}，实际 {outBytes.Length}（{msg}）");

            var pis = MplsExtensionData.ParsePlayItems(outBytes);
            Must(pis[0].Counts[2] == 3, $"基础 PG 计数应为 3，实际 {pis[0].Counts[2]}");
            var ext2 = MplsExtensionData.Parse(outBytes)!;
            Must(StnTableSs.TryParseBlock(ext2.BlockBytes(outBytes, ext2.Find(2, 1)!), new[] { pis[0].Counts },
                                          out var tables, out var why), "写后 STN_table_SS 回读失败：" + why);
            Must(tables[0].Pg.Count == 3, $"STN_table_SS PG 项应为 3，实际 {tables[0].Pg.Count}");
            Must(tables[0].Pg[^1].OffsetSequenceId == 0xFF, "新 PG 项的 offset_sequence_id 应为 0xFF（不引用 3D 偏移序列）");
            Must(!tables[0].Pg[^1].IsSsPg && !tables[0].Pg[^1].IsTopAsPg && !tables[0].Pg[^1].IsBottomAsPg,
                 "新 PG 项应为普通 2D 字幕（SS/AS 标志全 0）");
            Must(tables[0].Ig.Count == 2, "2.1 的 IG 项数不应变化");
            var spIn = extIn.BlockBytes(ssMpls, extIn.Find(2, 2)!);
            var spOut = ext2.BlockBytes(outBytes, ext2.Find(2, 2)!);
            Must(spIn.AsSpan().SequenceEqual(spOut), "2.2 SubPath 扩展块被改动");

            var pl = MplsParser.Parse(dst);
            Must(pl.PlayItems[0].Streams.Any(s => s.Pid == 0x12A2 && s.CodingType == 0x90),
                 "MplsParser 回读不到新增字幕轨");
        });

        c.Item("N3 2.1 形态无法可靠识别 → 拒绝写入（报错含 STN_table_SS / --inject3d），不产出文件", () =>
        {
            var bad = (byte[])ssMpls.Clone();
            var ext = MplsExtensionData.Parse(bad)!;
            int pg0 = ext.Blocks[0].AbsOffset + 4 + 18;   // 2.1 块内第一条 PG 项
            bad[pg0 + 1] |= 0x06;                          // 同时置 is_SS_PG / is_top_AS → 已知布局对不上
            var src = WriteTemp(tempDir, "N3_bad.mpls", bad);
            var dst = Path.Combine(tempDir, "N3_out.mpls");
            bool threw = false;
            try { Quietly(() => BdmvWriter.AppendPgToMpls(src, dst, 0x12A2, "zho", 0)); }
            catch (InvalidDataException ex)
            {
                threw = true;
                Must(ex.Message.Contains("STN_table_SS") && ex.Message.Contains("不支持"),
                     "拒绝理由应明确提到 STN_table_SS / 不支持：" + ex.Message);
                Must(ex.Message.Contains("--inject3d"), "拒绝理由应给出 --inject3d 的替代路径：" + ex.Message);
            }
            Must(threw, "2.1 形态异常时 AppendPgToMpls 应拒绝，而不是静默写出");
            Must(!File.Exists(dst), "被拒绝时不应留下输出文件");
        });

        c.Item("N4 删主音轨：sa_primary_audio_ref 去掉被删索引并重编号（奇数引用补 0 对齐）", () =>
        {
            var src = WriteTemp(tempDir, "N4_refs.mpls", BuildSecondaryRefMpls());
            var dst = Path.Combine(tempDir, "N4_refs_rm.mpls");
            var msg = BdmvWriter.RemoveFromMpls(src, dst, new HashSet<ushort> { 0x1100 }, 0);
            var refs = ReadRefsForTest(File.ReadAllBytes(dst));
            Must(refs.Counts[1] == 1, $"主音轨计数应为 1，实际 {refs.Counts[1]}（{msg}）");
            Must(refs.Sa.Count == 2, "次音轨应有 2 条");
            Must(refs.Sa[0].Values.SequenceEqual(new byte[] { 0 }),
                 $"次音轨#0 的 primary_audio_ref 应为 [0]（原 [0,1] 去掉 0、1 重编号为 0），实际 [{string.Join(",", refs.Sa[0].Values)}]");
            Must(refs.Sa[1].Values.Count == 0, "次音轨#1 的 primary_audio_ref 应清空（原指向被删索引 0）");
            Must(refs.Sv.Count == 1 && refs.Sv[0].A0.SequenceEqual(new byte[] { 0, 1 }),
                 "次视频的 secondary_audio_ref [0,1] 不应被删主音轨影响");
        });

        c.Item("N5 删次音轨/次视频：sv_secondary_audio_ref 同步重编号，引用全部落在范围内", () =>
        {
            var src = WriteTemp(tempDir, "N5_refs.mpls", BuildSecondaryRefMpls());
            var dst1 = Path.Combine(tempDir, "N5_rm_sa.mpls");
            BdmvWriter.RemoveFromMpls(src, dst1, new HashSet<ushort> { 0x1200 }, 0);
            var r1 = ReadRefsForTest(File.ReadAllBytes(dst1));
            Must(r1.Counts[4] == 1, $"次音轨计数应为 1，实际 {r1.Counts[4]}");
            Must(r1.Sv[0].A0.SequenceEqual(new byte[] { 0 }),
                 $"次视频 secondary_audio_ref 原 [0,1] 删 0 后应为 [0]，实际 [{string.Join(",", r1.Sv[0].A0)}]");

            var dst2 = Path.Combine(tempDir, "N5_rm_sv.mpls");
            BdmvWriter.RemoveFromMpls(src, dst2, new HashSet<ushort> { 0x1300 }, 0);
            var r2 = ReadRefsForTest(File.ReadAllBytes(dst2));
            Must(r2.Counts[5] == 0, $"次视频计数应为 0，实际 {r2.Counts[5]}");
            Must(r2.Sa[0].Values.SequenceEqual(new byte[] { 0, 1 }), "删次视频不应影响次音轨的 primary_audio_ref");
        });

        c.Item("N6 3D 盘删字幕/视频/菜单：拒绝（STN_table_SS 计数会失配），仅允许删音轨", () =>
        {
            var src = WriteTemp(tempDir, "N6_ss.mpls", ssMpls);
            var dst = Path.Combine(tempDir, "N6_out.mpls");
            bool threw = false;
            try { Quietly(() => BdmvWriter.RemoveFromMpls(src, dst, new HashSet<ushort> { 0x1200 }, 0)); }
            catch (InvalidDataException ex)
            {
                threw = true;
                Must(ex.Message.Contains("STN_table_SS") && ex.Message.Contains("--inject3d"),
                     "拒绝理由应提到 STN_table_SS 与 --inject3d：" + ex.Message);
            }
            Must(threw, "3D 盘删字幕应被拒绝");
            Must(!File.Exists(dst), "被拒绝时不应留下输出文件");
        });

        c.Item("N7 index/MovieObject/BDJO：正确偏移、1=HDMV/2=BD-J、GPR 上的 PlayPL 可解析、BD-J 引用来自 BDJO", () =>
        {
            var bdmv = Path.Combine(tempDir, "N7_BDMV");
            Directory.CreateDirectory(Path.Combine(bdmv, "PLAYLIST"));
            Directory.CreateDirectory(Path.Combine(bdmv, "BDJO"));
            var simple = BuildSimpleMpls(1);
            File.WriteAllBytes(Path.Combine(bdmv, "PLAYLIST", "00001.mpls"), simple);
            File.WriteAllBytes(Path.Combine(bdmv, "PLAYLIST", "00002.mpls"), BuildSimpleMpls(2));
            File.WriteAllBytes(Path.Combine(bdmv, "index.bdmv"), BuildIndexBdmv());
            File.WriteAllBytes(Path.Combine(bdmv, "MovieObject.bdmv"), BuildMovieObjectBdmv());
            File.WriteAllBytes(Path.Combine(bdmv, "BDJO", "00001.bdjo"), BuildBdjo());

            var report = ReferenceScan.Scan(bdmv);
            Must(report.HasIndex && report.HasMovieObject, "index/MovieObject 应解析成功");
            Must(report.Index!.Titles.Count == 2, $"标题数应为 2，实际 {report.Index.Titles.Count}");
            Must(report.Index.FirstPlay.IsHdmv && report.Index.FirstPlay.IdRef == 0,
                 $"FirstPlayback 应为 HDMV 对象 #0，实际 {report.Index.FirstPlay.Describe()}");
            Must(report.Index.TopMenu.IsHdmv && report.Index.TopMenu.IdRef == 1,
                 $"TopMenu 应为 HDMV 对象 #1，实际 {report.Index.TopMenu.Describe()}");
            Must(report.Index.Titles[0].IsHdmv && report.Index.Titles[0].IdRef == 2,
                 "标题 1 应为 HDMV 对象 #2");
            Must(report.Index.Titles[1].IsBdj && report.Index.Titles[1].BdjName == "00001",
                 "标题 2 应为 BD-J 对象 name=00001");
            Must(report.IsBdjDisc, "有 BD-J 标题与 BDJO 文件，应识别为 BD-J 盘");
            Must(report.BdjoFileCount == 1, $"BDJO 文件数应为 1，实际 {report.BdjoFileCount}");

            Must(report.ObjectAnalysis.Count == 3, $"影片对象数应为 3，实际 {report.ObjectAnalysis.Count}");
            Must(report.ObjectAnalysis[0].Playlists.Any(x => x.Playlist == 1),
                 "对象 #0 的 PlayPL 目标在 GPR 0xFEB 上，应能静态解析出播放列表 1");
            Must(report.ObjectAnalysis[1].Playlists.Any(x => x.Playlist == 2), "对象 #1 应直接引用播放列表 2");
            Must(report.ObjectAnalysis[1].JumpTitles.Contains(2), "对象 #1 应记录 JumpTitle → 标题 2");
            Must(report.ObjectAnalysis[2].Playlists.Any(x => x.Playlist == 1), "对象 #2 应直接引用播放列表 1");

            var first = report.FirstPlay.Single();
            Must(first.Playlists.SequenceEqual(new[] { 1 }), $"FirstPlayback 播放列表应为 [1]，实际 [{string.Join(",", first.Playlists)}]");
            var title1 = report.Titles[0];
            Must(title1.Playlists.SequenceEqual(new[] { 1 }), $"标题 1 播放列表应为 [1]，实际 [{string.Join(",", title1.Playlists)}]");
            var title2 = report.Titles[1];
            Must(title2.Playlists.SequenceEqual(new[] { 1, 2 }),
                 $"标题 2（BD-J）播放列表应来自 BDJO（[1,2]），实际 [{string.Join(",", title2.Playlists)}]");
            Must(!report.Titles.Any(t => t.Label == "标题 1" && t.Obj.IdRef == 34),
                 "index 标题不应再被解析成 AppInfo 字段（旧版偏移错误会把 id_ref 读成 34/24673 之类）");

            var text = ReferenceScan.Format(report);
            Must(text.Contains("BD-J 盘"), "报告应明确写出 BD-J 盘类型");
            Must(text.Contains("accessible_playlists"), "报告应说明引用来自 BDJO 的 accessible_playlists");
            Must(text.Contains("00001.mpls"), "报告应列出播放列表名");
            Must(!text.Contains("不能被引用") , "报告不应给出自相矛盾的结论");
        });

        c.Item("N8 --mplsx：无扩展段的 MPLS 正常报告“无 ExtensionData”", () =>
        {
            var p = WriteTemp(tempDir, "N8_noext.mpls", BuildSimpleMpls(1));
            var txt = MplsExtDump.Run(p);
            Must(txt.Contains("无（该 MPLS 没有 ExtensionData"), "--mplsx 对无扩展段文件应明确说明");
            Must(txt.Contains("PlayItem 1 个"), "--mplsx 应列出 PlayItem");
        });

        c.Item("N9 真实盘回归：魔女宅急便 00001.mpls（UHD 3.5 扩展）追加字幕仍 +16 字节、3.5 块逐字节不变", () =>
        {
            if (kiki == null) { c.Skip("N9 真实盘回归（魔女宅急便 UHD 3.5 扩展）", "找不到魔女宅急便 BDMV 素材"); return; }
            var srcMpls = Path.Combine(kiki, "PLAYLIST", "00001.mpls");
            Must(File.Exists(srcMpls), "素材不存在：" + srcMpls);
            var copy = Path.Combine(tempDir, "N9_kiki.mpls");
            File.Copy(srcMpls, copy, true);
            var dst = Path.Combine(tempDir, "N9_kiki_pg.mpls");
            Quietly(() => BdmvWriter.AppendPgToMpls(copy, dst, 0x12A2, "zho", 0));
            var before = File.ReadAllBytes(copy);
            var after = File.ReadAllBytes(dst);
            Must(after.Length == before.Length + 16, $"文件长度应为 +16，实际 {before.Length}->{after.Length}");
            var extB = MplsExtensionData.Parse(before);
            var extA = MplsExtensionData.Parse(after);
            Must(extB != null && extA != null, "3.5 扩展段应保留");
            Must(extB!.Find(3, 5) != null, "原盘应含 3.5 静态元数据块");
            Must(extB.BlockBytes(before, extB.Find(3, 5)!).AsSpan()
                     .SequenceEqual(extA!.BlockBytes(after, extA.Find(3, 5)!)),
                 "3.5 HDR 静态元数据块被改动");
            var pl = MplsParser.Parse(dst);
            Must(pl.PlayItems[0].Streams.Any(s => s.Pid == 0x12A2), "回读不到新增字幕轨");

            // 引用报告：真实盘应给出正确的 FirstPlayback/TopMenu 影片对象号与播放列表引用
            var report = ReferenceScan.Scan(kiki);
            Must(report.Index != null, "index.bdmv 应解析成功");
            Must(report.Index!.FirstPlay.IsHdmv && report.Index.FirstPlay.IdRef == 0,
                 "魔女宅急便 FirstPlayback 应为 HDMV 对象 #0");
            Must(report.Index.TopMenu.IsHdmv && report.Index.TopMenu.IdRef == 1,
                 "魔女宅急便 TopMenu 应为 HDMV 对象 #1");
            Must(report.PlaylistRefs.ContainsKey(1) && report.PlaylistRefs[1].MovieObjectRefs > 0,
                 "00001.mpls 应被影片对象引用");
        });
    }

    // ================================================================ 合成 MPLS / index / MovieObject / BDJO

    private static string WriteTemp(string dir, string name, byte[] data)
    {
        var p = Path.Combine(dir, name);
        File.WriteAllBytes(p, data);
        return p;
    }

    private static void W16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
    private static void W32(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    private static byte[] BE16(int v) => new[] { (byte)(v >> 8), (byte)v };
    private static byte[] BE32(int v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    /// <summary>STN_table_SS（2.1）测试块：1 个 MVC 主视频 + numPg 条普通 PG + numIg 条 out-of-mux IG。</summary>
    private static byte[] BuildSsBlock(int numPg, int numIg)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[4]);                                       // length(2) + flags(2) 占位
        ms.Write(new byte[] { 0x09, 0x02, 0x00, 0x00, 0x10, 0x12, 0, 0, 0, 0 }); // MVC 依赖视图
        ms.Write(new byte[] { 0x05, 0x20, 0x61, 0, 0, 0 });          // 视频属性
        ms.Write(new byte[] { 0x00, 0x20 });                          // reserved(10)+offset_sequences(6)=32
        for (int i = 0; i < numPg; i++) ms.Write(new byte[] { 0x00, 0x00 });
        for (int i = 0; i < numIg; i++) ms.Write(new byte[] { 0x00, 0x07, 0x00, 0x00 });  // IG plane offset 1792
        while (ms.Length % 4 != 0) ms.WriteByte(0);
        var block = ms.ToArray();
        W16(block, 0, block.Length - 2);
        block[2] = 0x80;                                             // fixed_offset_during_PopUp_flag = 1
        return block;
    }

    /// <summary>2.2 SubPath entries extension 测试块（与零售 3D 盘同布局，引用 MVC 依赖 clip 00003）。</summary>
    private static byte[] BuildSubPathExtBlock() => new byte[]
    {
        0x00, 0x00, 0x00, 0x2C, 0x00, 0x01, 0x00, 0x00, 0x00, 0x24,
        0x00, 0x08, 0x00, 0x00, 0x00, 0x01, 0x00, 0x1C,
        (byte)'0', (byte)'0', (byte)'0', (byte)'0', (byte)'3',
        (byte)'M', (byte)'2', (byte)'T', (byte)'S',
        0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x07, 0xFF, 0xF8, 0x0E, 0x19, 0x7A, 0x27,
        0x00, 0x00, 0x00, 0x07, 0xFF, 0xF8, 0x00, 0x00,
    };

    private static byte[] BuildEntry(ushort pid, byte coding, byte[] attrTail)
    {
        var entry = new byte[12 + attrTail.Length];
        entry[0] = 0x09; entry[1] = 0x01;
        entry[2] = (byte)(pid >> 8); entry[3] = (byte)pid;
        entry[10] = (byte)(1 + attrTail.Length);   // stream_attributes length（含 coding）
        entry[11] = coding;
        Array.Copy(attrTail, 0, entry, 12, attrTail.Length);
        return entry;
    }

    private static byte[] MplsHeader(int listPos, int markPos, int extPos)
    {
        var h = new byte[listPos];
        Encoding.ASCII.GetBytes("MPLS").CopyTo(h, 0);
        Encoding.ASCII.GetBytes("0200").CopyTo(h, 4);
        W32(h, 8, listPos); W32(h, 12, markPos); W32(h, 16, extPos);
        return h;
    }

    /// <summary>合成 3D MPLS：基础 STN（1 视频 / 1 音轨 / numPg 字幕 / numIg 菜单）+ 扩展段 2.1 + 2.2。</summary>
    private static byte[] BuildSsTestMpls(int numPg, int numIg)
    {
        var stnMs = new MemoryStream();
        stnMs.Write(BE16(0));                                        // STN length 占位
        stnMs.Write(new byte[2]);                                     // reserved
        stnMs.Write(new byte[] { 1, 1, (byte)numPg, (byte)numIg, 0, 0, 0, 0 });
        stnMs.Write(new byte[4]);
        stnMs.Write(BuildEntry(0x1011, 0x1B, new byte[] { 0x61, 0, 0, 0 }));            // 视频
        stnMs.Write(BuildEntry(0x1100, 0x86, new byte[] { 0x61, (byte)'e', (byte)'n', (byte)'g' })); // 音轨
        for (int i = 0; i < numPg; i++)
            stnMs.Write(BuildEntry((ushort)(0x1200 + i), 0x90, new byte[] { (byte)'e', (byte)'n', (byte)'g', 0 }));
        for (int i = 0; i < numIg; i++)
            stnMs.Write(BuildEntry(0x1400, 0x91, new byte[] { (byte)'e', (byte)'n', (byte)'g', 0 }));
        var stn = stnMs.ToArray();
        W16(stn, 0, stn.Length - 2);

        var pi = new List<byte>();
        var piHead = new byte[34];
        Encoding.ASCII.GetBytes("00001").CopyTo(piHead, 2);
        Encoding.ASCII.GetBytes("M2TS").CopyTo(piHead, 7);
        W16(piHead, 11, 0x0001);            // multi_angle=0, connection_condition=1
        W32(piHead, 14, 0); W32(piHead, 18, 900000);
        pi.AddRange(piHead);
        pi.AddRange(stn);
        var piBytes = pi.ToArray();
        W16(piBytes, 0, piBytes.Length - 2);

        var secBody = new List<byte>();
        secBody.AddRange(new byte[2]);       // reserved
        secBody.AddRange(BE16(1));           // num_pi
        secBody.AddRange(BE16(0));           // num_sub（2.2 扩展块里的子路径不算在基础 SubPath 数里，测试盘简化为 0）
        secBody.AddRange(piBytes);
        var playlist = new List<byte>();
        playlist.AddRange(BE32(secBody.Count));
        playlist.AddRange(secBody);

        var ss = BuildSsBlock(numPg, numIg);
        var sp = BuildSubPathExtBlock();
        var ext = new List<byte>();
        ext.AddRange(BE32(12 + 24 + ss.Length + sp.Length));
        ext.AddRange(BE32(36));
        ext.AddRange(new byte[] { 0, 0, 0, 2 });
        ext.AddRange(BE16(2)); ext.AddRange(BE16(1)); ext.AddRange(BE32(36)); ext.AddRange(BE32(ss.Length));
        ext.AddRange(BE16(2)); ext.AddRange(BE16(2)); ext.AddRange(BE32(36 + ss.Length)); ext.AddRange(BE32(sp.Length));
        ext.AddRange(ss);
        ext.AddRange(sp);

        int listPos = 58;
        int markPos = listPos + playlist.Count;
        int extPos = markPos + 6;            // PlayListMark: length(4)=2 + num(2)=0
        var file = new List<byte>();
        file.AddRange(MplsHeader(listPos, markPos, extPos));
        file.AddRange(playlist);
        file.AddRange(BE32(2)); file.AddRange(BE16(0));
        var extBytes = ext.ToArray();
        W32(extBytes, 0, extBytes.Length - 4);   // extension length = 段总 - 4
        file.AddRange(extBytes);
        return file.ToArray();
    }

    /// <summary>合成基础 MPLS（无扩展段）：1 视频 + 1 音轨；播放列表号写入 2 字节？不需要，仅结构有效。</summary>
    private static byte[] BuildSimpleMpls(int pidSuffix)
    {
        var stnMs = new MemoryStream();
        stnMs.Write(BE16(0));
        stnMs.Write(new byte[2]);
        stnMs.Write(new byte[] { 1, 1, 0, 0, 0, 0, 0, 0 });
        stnMs.Write(new byte[4]);
        stnMs.Write(BuildEntry((ushort)(0x1011 + pidSuffix), 0x1B, new byte[] { 0x61, 0, 0, 0 }));
        stnMs.Write(BuildEntry(0x1100, 0x86, new byte[] { 0x61, (byte)'e', (byte)'n', (byte)'g' }));
        var stn = stnMs.ToArray();
        W16(stn, 0, stn.Length - 2);

        var pi = new List<byte>();
        var piHead = new byte[34];
        Encoding.ASCII.GetBytes("00001").CopyTo(piHead, 2);
        Encoding.ASCII.GetBytes("M2TS").CopyTo(piHead, 7);
        W16(piHead, 11, 0x0001);
        W32(piHead, 18, 900000);
        pi.AddRange(piHead); pi.AddRange(stn);
        var piBytes = pi.ToArray();
        W16(piBytes, 0, piBytes.Length - 2);

        var secBody = new List<byte>();
        secBody.AddRange(new byte[2]); secBody.AddRange(BE16(1)); secBody.AddRange(BE16(0));
        secBody.AddRange(piBytes);
        var playlist = new List<byte>(); playlist.AddRange(BE32(secBody.Count)); playlist.AddRange(secBody);

        int listPos = 58;
        int markPos = listPos + playlist.Count;
        var file = new List<byte>();
        file.AddRange(MplsHeader(listPos, markPos, 0));
        file.AddRange(playlist);
        file.AddRange(BE32(2)); file.AddRange(BE16(0));
        return file.ToArray();
    }

    /// <summary>
    /// 合成基础 MPLS，带二级音频/视频引用数组：
    ///   主视频 1 / 主音轨 2 / 次音轨 2（primary_audio_ref=[0,1] 与 [0]）/ 次视频 1（sec_audio_ref=[0,1]）。
    /// </summary>
    private static byte[] BuildSecondaryRefMpls()
    {
        static byte[] RefArray(params byte[] values)
        {
            var l = new List<byte> { (byte)values.Length, 0 };
            l.AddRange(values);
            if (values.Length % 2 == 1) l.Add(0);
            return l.ToArray();
        }

        var stnMs = new MemoryStream();
        stnMs.Write(BE16(0));
        stnMs.Write(new byte[2]);
        stnMs.Write(new byte[] { 1, 2, 0, 0, 2, 1, 0, 0 });
        stnMs.Write(new byte[4]);
        stnMs.Write(BuildEntry(0x1011, 0x1B, new byte[] { 0x61, 0, 0, 0 }));
        stnMs.Write(BuildEntry(0x1100, 0x81, new byte[] { 0x61, (byte)'e', (byte)'n', (byte)'g' }));
        stnMs.Write(BuildEntry(0x1101, 0x81, new byte[] { 0x61, (byte)'j', (byte)'p', (byte)'n' }));
        stnMs.Write(BuildEntry(0x1200, 0xA1, new byte[] { 0x61, (byte)'z', (byte)'h', (byte)'o' }));
        stnMs.Write(RefArray(0, 1));
        stnMs.Write(BuildEntry(0x1201, 0xA1, new byte[] { 0x61, (byte)'f', (byte)'r', (byte)'e' }));
        stnMs.Write(RefArray(0));
        stnMs.Write(BuildEntry(0x1300, 0x1B, new byte[] { 0x61, 0, 0, 0 }));
        stnMs.Write(RefArray(0, 1));          // sv_secondary_audio_ref
        stnMs.Write(RefArray());              // sv_pip_pg_ref
        var stn = stnMs.ToArray();
        W16(stn, 0, stn.Length - 2);

        var pi = new List<byte>();
        var piHead = new byte[34];
        Encoding.ASCII.GetBytes("00001").CopyTo(piHead, 2);
        Encoding.ASCII.GetBytes("M2TS").CopyTo(piHead, 7);
        W16(piHead, 11, 0x0001);
        W32(piHead, 18, 900000);
        pi.AddRange(piHead); pi.AddRange(stn);
        var piBytes = pi.ToArray();
        W16(piBytes, 0, piBytes.Length - 2);

        var secBody = new List<byte>();
        secBody.AddRange(new byte[2]); secBody.AddRange(BE16(1)); secBody.AddRange(BE16(0));
        secBody.AddRange(piBytes);
        var playlist = new List<byte>(); playlist.AddRange(BE32(secBody.Count)); playlist.AddRange(secBody);

        int listPos = 58;
        int markPos = listPos + playlist.Count;
        var file = new List<byte>();
        file.AddRange(MplsHeader(listPos, markPos, 0));
        file.AddRange(playlist);
        file.AddRange(BE32(2)); file.AddRange(BE16(0));
        return file.ToArray();
    }

    private sealed class RefReadResult
    {
        public int[] Counts = new int[8];
        public List<(int Count, List<byte> Values)> Sa = new();
        public List<(int Count, List<byte> A0, List<byte> A1)> Sv = new();
    }

    /// <summary>自检用的只读 STN 二级引用解析（同时断言所有引用都在范围内）。</summary>
    private static RefReadResult ReadRefsForTest(byte[] b)
    {
        var r = new RefReadResult();
        int listPos = RB32(b, 8);
        int p = listPos + 10;
        int piLen = RB16(b, p);
        int piEnd = p + 2 + piLen;
        int stn = p + 34;
        int stnLen = RB16(b, stn);
        int stnEnd = stn + 2 + stnLen;
        for (int i = 0; i < 8; i++) r.Counts[i] = b[stn + 4 + i];
        int q = stn + 16;

        (ushort Pid, int Coding) Stream()
        {
            int elen = b[q]; int type = b[q + 1];
            ushort pid = type switch
            {
                1 => (ushort)((b[q + 2] << 8) | b[q + 3]),
                2 => (ushort)((b[q + 4] << 8) | b[q + 5]),
                3 or 4 => (ushort)((b[q + 3] << 8) | b[q + 4]),
                _ => 0,
            };
            q += 1 + elen;
            int alen = b[q]; int coding = alen >= 1 ? b[q + 1] : 0;
            q += 1 + alen;
            return (pid, coding);
        }

        (int Count, List<byte> Values) Array()
        {
            int n = b[q]; q += 2;
            var v = new List<byte>();
            for (int i = 0; i < n; i++) v.Add(b[q + i]);
            q += n;
            if (n % 2 == 1) q++;
            return (n, v);
        }

        for (int i = 0; i < r.Counts[0]; i++) Stream();
        for (int i = 0; i < r.Counts[1]; i++) Stream();
        for (int i = 0; i < r.Counts[2] + r.Counts[6]; i++) Stream();
        for (int i = 0; i < r.Counts[3]; i++) Stream();
        for (int i = 0; i < r.Counts[4]; i++)
        {
            var (_, _) = Stream();
            var arr = Array();
            foreach (var v in arr.Values) Must(v < r.Counts[1], $"sa_primary_audio_ref {v} 超出主音轨数 {r.Counts[1]}");
            r.Sa.Add(arr);
        }
        for (int i = 0; i < r.Counts[5]; i++)
        {
            var (_, _) = Stream();
            var a0 = Array();
            var a1 = Array();
            foreach (var v in a0.Values) Must(v < r.Counts[4], $"sv_secondary_audio_ref {v} 超出次音轨数 {r.Counts[4]}");
            foreach (var v in a1.Values) Must(v < r.Counts[6], $"sv_pip_pg_ref {v} 超出 PiP 字幕数 {r.Counts[6]}");
            r.Sv.Add((a0.Count, a0.Values, a1.Values));
        }
        Must(q == stnEnd, $"自检解析 STN 到 {q}，声明终点 {stnEnd}");
        Must(piEnd == p + 2 + piLen, "PI 长度不一致");
        return r;
    }

    // ---- index.bdmv / MovieObject.bdmv / BDJO 合成 ----

    private static byte[] BuildIndexBdmv()
    {
        int indexStart = 78;
        var ms = new MemoryStream();
        var header = new byte[40];
        Encoding.ASCII.GetBytes("INDX").CopyTo(header, 0);
        Encoding.ASCII.GetBytes("0200").CopyTo(header, 4);
        W32(header, 8, indexStart);
        W32(header, 12, 0);
        ms.Write(header);
        ms.Write(BE32(34));                          // AppInfo length
        ms.Write(new byte[] { 0x00, 0x00 });         // flags(2)
        ms.Write(new byte[32]);                      // user_data
        Must(ms.Length == indexStart, "合成 index.bdmv 的 AppInfo 长度不对");

        var idx = new List<byte>();
        idx.AddRange(BE32(0));                       // index length 占位
        var fp = new byte[12]; fp[0] = 0x40;         // object_type=1(HDMV) → 0b01
        W16(fp, 6, 0);                               // id_ref=0
        idx.AddRange(fp);
        var tm = new byte[12]; tm[0] = 0x40; W16(tm, 4, 0x4000); W16(tm, 6, 1);   // playback_type=1, id_ref=1
        idx.AddRange(tm);
        idx.AddRange(BE16(2));                       // number_of_titles
        var t1 = new byte[12]; t1[0] = 0x40; W16(t1, 6, 2);          // HDMV id_ref=2
        idx.AddRange(t1);
        var t2 = new byte[12]; t2[0] = 0x80;         // object_type=2(BD-J) → 0b10
        Encoding.ASCII.GetBytes("00001").CopyTo(t2, 6);
        idx.AddRange(t2);
        var idxBytes = idx.ToArray();
        W32(idxBytes, 0, idxBytes.Length - 4);
        ms.Write(idxBytes);
        return ms.ToArray();
    }

    private static byte[] BuildMovieObjectBdmv()
    {
        static byte[] Obj(params byte[][] cmds)
        {
            var l = new List<byte>();
            l.AddRange(new byte[] { 0x00, 0x00, (byte)(cmds.Length >> 8), (byte)cmds.Length });
            foreach (var c in cmds) l.AddRange(c);
            return l.ToArray();
        }
        static byte[] Play(byte b0, byte b1, uint dst) =>
            new byte[] { b0, b1, 0x00, 0x00,
                         (byte)(dst >> 24), (byte)(dst >> 16), (byte)(dst >> 8), (byte)dst, 0, 0, 0, 0 };
        static byte[] MoveGpr(uint dst, uint src) =>
            new byte[] { 0x50, 0x40, 0x00, 0x01,                       // SET/MOVE，src 立即数
                         (byte)(dst >> 24), (byte)(dst >> 16), (byte)(dst >> 8), (byte)dst,
                         (byte)(src >> 24), (byte)(src >> 16), (byte)(src >> 8), (byte)src };

        var objects = new List<byte[]>
        {
            Obj(MoveGpr(0x0FEB, 1), Play(0x22, 0x00, 0x0FEB)),         // GPR 数据流 → 播放列表 1
            Obj(Play(0x22, 0x80, 2), Play(0x21, 0x81, 2)),             // 直接 PlayPL 2 + JumpTitle 2
            Obj(Play(0x22, 0x80, 1)),                                   // 直接 PlayPL 1
        };
        var body = new List<byte>();
        body.AddRange(BE16((ushort)objects.Count));
        foreach (var o in objects) body.AddRange(o);
        var file = new List<byte>();
        var header = new byte[40];
        Encoding.ASCII.GetBytes("MOBJ").CopyTo(header, 0);
        Encoding.ASCII.GetBytes("0200").CopyTo(header, 4);
        file.AddRange(header);
        file.AddRange(BE32(body.Count));      // @40 data_len = 文件长度 - 44
        file.AddRange(BE32(0));               // @44 reserved
        file.AddRange(body);
        return file.ToArray();
    }

    private static byte[] BuildBdjo()
    {
        var ms = new MemoryStream();
        var header = new byte[48];
        Encoding.ASCII.GetBytes("BDJO").CopyTo(header, 0);
        Encoding.ASCII.GetBytes("0200").CopyTo(header, 4);
        ms.Write(header);
        // TerminalInfo
        ms.Write(BE32(10));
        ms.Write(Encoding.ASCII.GetBytes("*****"));
        ms.Write(new byte[] { 0x1C, 0x04, 0x00, 0x00, 0x00 });
        // AppCacheInfo：length=14、1 项
        ms.Write(BE32(14));
        ms.Write(new byte[] { 0x01, 0x00 });
        ms.Write(new byte[] { 0x01 });
        ms.Write(Encoding.ASCII.GetBytes("00001"));
        ms.Write(Encoding.ASCII.GetBytes("*.*"));
        ms.Write(new byte[3]);
        // AccessiblePlaylists：length=16，num_pl=2、access_to_all=0、autostart=1
        ms.Write(BE32(16));
        ms.Write(new byte[] { 0x00, 0x48, 0x00, 0x00 });
        ms.Write(Encoding.ASCII.GetBytes("00001")); ms.WriteByte(0);
        ms.Write(Encoding.ASCII.GetBytes("00002")); ms.WriteByte(0);
        return ms.ToArray();
    }

    private static int RB16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int RB32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
}
