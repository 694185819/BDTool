using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 自检套件【R】组：CLPI 的 3D 扩展块（0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS /
/// 0x00020006 CPI_SS）—— 字段级解析、Extent 换算与校验、MVC dependent 流 EP 扫描、
/// CPI_SS 重建（复用 ClpiRebuild 的 EP_map 规则）、扩展段重序列化往返逐字节、--clpi3d dump/校验
/// 的通过与失败判据，以及注入后 base Extent_Start_Point 的原地更新。
///
/// 正规性说明：合成 CLPI 由本文件里的独立写入端（<see cref="BuildSyntheticClpi3D"/>）按
/// tsMuxer tsPacket.cpp 的字段顺序生成，生产端 <see cref="Clpi3d"/> 只读它 ——
/// 因此“重建 → 与原字节逐字节相同”是解析 + 序列化互逆的独立证据，不是自己和自己比。
/// </summary>
public static partial class SelfTest
{
    // ================================================================ R. 3D CLPI 扩展块

    /// <summary>合成 CPI_SS 用的一个 stream：PID / EP_stream_type / fine 条目（PTS、SPN、I_end 分档、angle）。</summary>
    private sealed class TestSsCpi
    {
        public ushort Pid;
        public int EpStreamType = 1;
        public readonly List<(long Pts, long Spn, int End, bool Angle)> Fines = new();
    }

    private static void RunClpi3d(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【R】CLPI 3D 扩展块（Extent_Start_Point / ProgramInfo_SS / CPI_SS）解析 / 重建 / 校验");

        // ---- 合成 MVC dependent 流（3 个 anchor + 2 个非 anchor AU）----
        var auPts = new long[] { 1048576, 1138688, 1228800, 1318912, 1409024 };
        var auAnchor = new[] { true, false, true, false, true };
        var auSpans = new[] { 1, 2, 1, 1, 3 };          // AU 占用的 0x1012 包数（含 PES 首包）
        var depPkts = new List<(ushort Pid, bool Pusi, byte[] Payload)>();
        for (int i = 0; i < auPts.Length; i++) depPkts.Add((0x1012, true, MvcPes(auPts[i], auAnchor[i])));
        // 再把每个 AU 的后续 TS 包补上（同 PID、非 PUSI，让 AU 跨度 = auSpans[i] 个包）
        var filled = new List<(ushort Pid, bool Pusi, byte[] Payload)>();
        int at = 0;
        for (int i = 0; i < auPts.Length; i++)
        {
            filled.Add(depPkts[i]);
            at++;
            for (int k = 1; k < auSpans[i]; k++, at++)
                filled.Add((0x1012, false, Repeat(0xAA, TsPayloadMax)));
        }
        // 尾部再补几个系统包（不属于视频 PID，不影响 AU 跨度）
        filled.Add(((ushort)0x0100, true, Repeat(0x55, TsPayloadMax)));
        filled.Add(((ushort)0x1FFF, false, Repeat(0xFF, TsPayloadMax)));
        string depM2ts = Path.Combine(tempDir, "R_dep.m2ts");
        File.WriteAllBytes(depM2ts, BuildM2ts(filled));
        var scan = EpScan.ScanEx(depM2ts, new[] { (ushort)0x1012 });

        c.Item("R1 MVC dependent 流 EP 扫描：按 anchor_pic_flag 识别入口点（非 anchor 不算）", () =>
        {
            var list = scan.Entries[0x1012];
            var expectIdx = new[] { 0, 2, 4 };
            Must(list.Count == expectIdx.Length,
                $"应识别 {expectIdx.Length} 个 anchor 入口点，实际 {list.Count}（非 anchor 不应登记）");
            for (int i = 0; i < list.Count; i++)
            {
                int k = expectIdx[i];
                Must(list[i].Pts == auPts[k], $"第 {i} 个入口点 PTS 应为 {auPts[k]}，实际 {list[i].Pts}");
                // 首包序号：前 3 个 AU 之前还有 0 个系统包 → 就是各 AU 的首包
                long wantSpn = 0;
                for (int j = 0; j < k; j++) wantSpn += auSpans[j];
                Must(list[i].Spn == wantSpn, $"第 {i} 个入口点 SPN 应为 {wantSpn}，实际 {list[i].Spn}");
                Must(list[i].AuBytes == auSpans[k] * RecordSize,
                    $"第 {i} 个入口点 AU 字节数应为 {auSpans[k] * RecordSize}，实际 {list[i].AuBytes}");
            }
            Must(scan.Range.IsKnown && scan.Range.FirstPts == auPts[0], "PTS 范围首值应等于首个 PES 的 PTS");
            Must(scan.Range.LastPts == auPts[^1], $"PTS 范围末值应为 {auPts[^1]}，实际 {scan.Range.LastPts}");
        });

        // ---- 合成 3D CLPI 素材：Extent 用 SSIF 的 dep 块表换算，CPI_SS 用上面的扫描结果 ----
        var ssifSamples = BuildSsifSamples();
        long depSourcePackets = ssifSamples.DepPackets;
        var depExtents = Clpi3d.ExtentsFromBlocks(ssifSamples.Blocks, true, depSourcePackets, "R_synth.ssif");
        var cpiSs = new TestSsCpi { Pid = 0x1012, EpStreamType = 1 };
        foreach (var e in scan.Entries[0x1012])
        {
            Must(ClpiRebuild.TrySplitPts(e.Pts, out _, out _), $"合成 PTS {e.Pts} 应可拆分");
            cpiSs.Fines.Add((Floor512(e.Pts), e.Spn, ClpiRebuild.EndPositionOffset(e.AuBytes, false), false));
        }
        cpiSs.Fines[1] = (cpiSs.Fines[1].Pts, cpiSs.Fines[1].Spn, cpiSs.Fines[1].End, true);   // 故意带 angle 标记
        var ssStreams = new List<(ushort Pid, byte Coding, byte[] CodingInfo)>
        {
            (0x1012, 0x20, MvcCodingInfo()),
        };
        var seqPresentation = ((uint)(scan.Range.FirstPts / 2), (uint)((scan.Range.LastPts + scan.Range.Step) / 2));
        var depClpiBytes = BuildSyntheticClpi3D(dependent: true, (uint)depSourcePackets, 4_000_000,
                                                depExtents, ssStreams, new[] { cpiSs }, seqPresentation);
        string depClpi = Path.Combine(tempDir, "R_dep.clpi");
        File.WriteAllBytes(depClpi, depClpiBytes);

        c.Item("R2 ClpiFile 解析三个扩展块（字段级：Extent / ProgramInfo_SS / CPI_SS）", () =>
        {
            var m = ClpiFile.Parse(depClpiBytes);
            Must(m.IsDependentView, $"application_type 应为 8，实际 {m.ApplicationType}");
            Must(m.CpiAddress > 0 && m.CpiLength == 0, "dependent-view CLPI 的基础 CPI 长度应为 0");
            Must(m.ExtensionBlocks.Count == 3, $"扩展块应为 3 个，实际 {m.ExtensionBlocks.Count}");
            Must(m.FindExtension(Clpi3d.ExtentStartPointId) != null, "缺 0x00020004");
            Must(m.FindExtension(Clpi3d.ProgramInfoSsId) != null, "缺 0x00020005");
            Must(m.FindExtension(Clpi3d.CpiSsId) != null, "缺 0x00020006");

            Must(m.ExtentStartPoint != null && m.ExtentStartPoint.Spn.SequenceEqual(depExtents),
                "Extent_Start_Point 的值与合成时不一致");
            Must(m.ExtentStartPoint!.Spn.Count == ssifSamples.Blocks.Count(b => b.Dep),
                $"Extent_Start_Point 条目数 {m.ExtentStartPoint.Spn.Count} ≠ SSIF dep 块数 {ssifSamples.Blocks.Count(b => b.Dep)}");

            Must(m.ProgramInfoSs != null, "缺 ProgramInfo_SS 解析结果");
            Must(m.ProgramInfoSs!.Sequences.Count == 1, $"ProgramInfo_SS 应有 1 个 program_sequence，实际 {m.ProgramInfoSs.Sequences.Count}");
            var ps = m.ProgramInfoSs.Sequences[0];
            Must(ps.Streams.Count == 1, $"ProgramInfo_SS 应有 1 条流，实际 {ps.Streams.Count}");
            Must(ps.Streams[0].Pid == 0x1012 && ps.Streams[0].Coding == 0x20,
                $"ProgramInfo_SS 流应为 0x1012/0x20，实际 0x{ps.Streams[0].Pid:X4}/0x{ps.Streams[0].Coding:X2}");
            Must(ps.Streams[0].CodingInfoLength == MvcCodingInfo().Length,
                $"coding_info 长度应为 {MvcCodingInfo().Length}，实际 {ps.Streams[0].CodingInfoLength}");
            Must(!m.IsUhd, "1080p 合成素材不应判成 UHD");

            Must(m.CpiSs != null, "缺 CPI_SS 解析结果");
            Must(m.CpiSs!.Type == 1 && m.CpiSs.Length > 0, $"CPI_SS 应为 EP_map（1）且长度>0，实际 type={m.CpiSs.Type} len={m.CpiSs.Length}");
            Must(m.CpiSs.Streams.Count == 1, $"CPI_SS 应有 1 条流，实际 {m.CpiSs.Streams.Count}");
            var st = m.CpiSs.Streams[0];
            Must(st.Pid == 0x1012 && st.EpStreamType == 1, $"CPI_SS 流应为 0x1012/type1，实际 0x{st.Pid:X4}/{st.EpStreamType}");
            Must(st.FineCount == cpiSs.Fines.Count, $"CPI_SS fine 条目数应为 {cpiSs.Fines.Count}，实际 {st.FineCount}");
            var got = m.EnumerateFine(st);
            Must(got.Count == cpiSs.Fines.Count, $"读出条目数应为 {cpiSs.Fines.Count}，实际 {got.Count}");
            for (int i = 0; i < got.Count; i++)
            {
                var want = cpiSs.Fines[i];
                Must(got[i].Pts == want.Pts, $"第 {i} 条 PTS 应为 {want.Pts}，实际 {got[i].Pts}");
                Must(got[i].Spn == want.Spn, $"第 {i} 条 SPN 应为 {want.Spn}，实际 {got[i].Spn}");
                Must(got[i].EndOffset == want.End, $"第 {i} 条 I_end 应为 {want.End}，实际 {got[i].EndOffset}");
                Must(got[i].Angle == want.Angle, $"第 {i} 条 angle 应为 {want.Angle}，实际 {got[i].Angle}");
            }
            for (int g = 0; g < st.Coarse.Count; g++)
            {
                var cs = st.Coarse[g];
                Must(cs.Spn == (uint)cpiSs.Fines[cs.RefFineId].Spn,
                    $"第 {g} 组 coarse SPN 应为该组首条的整条 SPN {cpiSs.Fines[cs.RefFineId].Spn}，实际 {cs.Spn}");
            }
        });

        c.Item("R3 Extent 换算与校验：块表→起始 SPN、首项 0 / 单调 / 6144 字节对齐、坏数据必须报错", () =>
        {
            var baseExtents = Clpi3d.ExtentsFromBlocks(ssifSamples.Blocks, false, ssifSamples.BaseM2ts.Length / RecordSize, "R_synth.ssif");
            Must(baseExtents.Count == ssifSamples.Blocks.Count(b => !b.Dep), "base extent 条目数应等于 base 块数");
            long cum = 0;
            int bi = 0;
            foreach (var b in ssifSamples.Blocks)
            {
                if (b.Dep) continue;
                Must(baseExtents[bi] == (uint)cum, $"base extent[{bi}] 应为 {cum}，实际 {baseExtents[bi]}");
                cum += b.Len;
                bi++;
            }
            Must(Clpi3d.ValidateExtentStartPoints(baseExtents, ssifSamples.BaseM2ts.Length / RecordSize).Count == 0,
                "合法 base extent 列表不应报问题");
            Must(Clpi3d.ValidateExtentStartPoints(depExtents, depSourcePackets).Count == 0, "合法 dep extent 列表不应报问题");

            Must(Clpi3d.ValidateExtentStartPoints(new uint[] { 1, 33 }, 100).Count > 0, "首项不是 0 应报问题");
            Must(Clpi3d.ValidateExtentStartPoints(new uint[] { 0, 64, 64 }, 100).Count > 0, "不严格递增应报问题");
            Must(Clpi3d.ValidateExtentStartPoints(new uint[] { 0, 33 }, 100).Count > 0,
                "间隔不是 32 条记录整数倍应报问题");
            Must(Clpi3d.ValidateExtentStartPoints(new uint[] { 0, 128 }, 128).Count > 0, "起点 ≥ 源包总数应报问题");

            bool threw = false;
            try { Clpi3d.ExtentsFromBlocks(ssifSamples.Blocks, true, depSourcePackets + 1, "R_synth.ssif"); }
            catch (InvalidDataException) { threw = true; }
            Must(threw, "块表合计与源包总数不一致时应抛 InvalidDataException");
        });

        c.Item("R4 CPI_SS 重建（扫描 dependent 流 → EP_map）：与原合成 CLPI 逐字节相同", () =>
        {
            string dst = Path.Combine(tempDir, "R_rebuilt.clpi");
            var r = Clpi3d.Rebuild(depClpi, dst, new Clpi3d.RebuildInput { SsScan = scan.Entries });
            Must(r.ByteIdentical, "重建结果与合成 CLPI 不是逐字节相同（解析/序列化不是互逆）");
            Must(BytesEqual(File.ReadAllBytes(dst), depClpiBytes), "落盘文件与合成 CLPI 不是逐字节相同");
            Must(r.ExtentCount == depExtents.Count, $"重建报告的 Extent 条目数 {r.ExtentCount} ≠ {depExtents.Count}");
            Must(r.CpiSsFineCount == cpiSs.Fines.Count, $"重建报告的 CPI_SS 条目数 {r.CpiSsFineCount} ≠ {cpiSs.Fines.Count}");

            // 严格模式：同样输入必须通过
            string dst2 = Path.Combine(tempDir, "R_rebuilt2.clpi");
            var r2 = Clpi3d.Rebuild(depClpi, dst2, new Clpi3d.RebuildInput
            {
                SsScan = scan.Entries,
                RequireByteIdentical = true,
            });
            Must(r2.ByteIdentical, "RequireByteIdentical 模式下应通过");
        });

        c.Item("R5 换一份 dependent 流（模拟 remux）：CPI_SS 的 SPN 按新流重写，PTS 集合保持原登记", () =>
        {
            // 新流：PTS 不变、但每帧包数变化（首包序号整体后移）→ CPI_SS 的 SPN 必须跟着变
            var shifted = new List<(ushort Pid, bool Pusi, byte[] Payload)>();
            for (int i = 0; i < auPts.Length; i++)
            {
                shifted.Add((0x1012, true, MvcPes(auPts[i], auAnchor[i])));
                shifted.Add((0x1012, false, Repeat(0xBB, TsPayloadMax)));       // 每 AU 多 1 包
            }
            string shiftedM2ts = Path.Combine(tempDir, "R_shifted.m2ts");
            File.WriteAllBytes(shiftedM2ts, BuildM2ts(shifted));
            var scan2 = EpScan.ScanEx(shiftedM2ts, new[] { (ushort)0x1012 });
            string dst = Path.Combine(tempDir, "R_shifted.clpi");
            Clpi3d.Rebuild(depClpi, dst, new Clpi3d.RebuildInput { SsScan = scan2.Entries });
            var m = ClpiFile.Parse(File.ReadAllBytes(dst));
            Must(m.CpiSs != null, "重建后应仍有 CPI_SS");
            var st = m.CpiSs!.Streams[0];
            var got = m.EnumerateFine(st);
            Must(got.Count == cpiSs.Fines.Count, $"条目数应保持 {cpiSs.Fines.Count}，实际 {got.Count}");
            var want = scan2.Entries[0x1012];
            for (int i = 0; i < got.Count; i++)
            {
                Must(got[i].Pts == cpiSs.Fines[i].Pts, $"第 {i} 条 PTS 应保持 {cpiSs.Fines[i].Pts}，实际 {got[i].Pts}");
                Must(got[i].Spn == want[i].Spn, $"第 {i} 条 SPN 应按新流写 {want[i].Spn}，实际 {got[i].Spn}");
            }
        });

        c.Item("R6 --clpi3d 报告：三个扩展块 dump 分段 + 与 SSIF 块表交叉校验 + 结论通过", () =>
        {
            var r = Clpi3d.Dump(depClpi, Path.Combine(tempDir, "R_ssif_dummy.ssif"));
            // 传一个不存在的 ssif：应只提示跳过，不报失败
            Must(r.Problems == 0, "SSIF 不存在时不应判失败，实际 " + r.Problems + " 处问题");
            var full = Clpi3d.Dump(depClpi, Path.Combine(tempDir, "R_fake.ssif"));
            Must(full.Text.Contains("-- 0x00020004 Extent_Start_Point --"), "报告缺少 0x00020004 段落");
            Must(full.Text.Contains("-- 0x00020005 ProgramInfo_SS --"), "报告缺少 0x00020005 段落");
            Must(full.Text.Contains("-- 0x00020006 CPI_SS --"), "报告缺少 0x00020006 段落");
            Must(full.Text.Contains("3D 扩展块结构校验通过"), "报告结论应为通过：" + Flatten(full.Text));
            Must(full.Problems == 0, "无 SSIF / 无 dependent m2ts 时内部一致性应全部通过");
        });

        // ---- 完整 --clpi3d 路径：假 BDMV（CLIPINF + STREAM + STREAM/SSIF）----
        string fakeBdmv = Path.Combine(tempDir, "R_BDMV");
        Directory.CreateDirectory(Path.Combine(fakeBdmv, "CLIPINF"));
        Directory.CreateDirectory(Path.Combine(fakeBdmv, "STREAM", "SSIF"));
        string fakeClpi = Path.Combine(fakeBdmv, "CLIPINF", "00003.clpi");
        File.WriteAllBytes(fakeClpi, depClpiBytes);
        File.WriteAllBytes(Path.Combine(fakeBdmv, "STREAM", "00003.m2ts"), File.ReadAllBytes(depM2ts));
        File.WriteAllBytes(Path.Combine(fakeBdmv, "STREAM", "SSIF", "00002.ssif"), ssifSamples.Ssif);

        c.Item("R7 --clpi3d 全路径：自动发现 SSIF 交叉校验（extent 数/逐项一致）+ dependent m2ts 重建往返", () =>
        {
            var r = Clpi3d.Dump(fakeClpi, null);
            Must(r.Text.Contains("与 SSIF 实际交织块表交叉校验"), "报告缺少 SSIF 交叉校验段落");
            Must(r.Text.Contains("条目数与逐项起点都和 SSIF"), "SSIF 块表交叉校验未通过：" + Flatten(r.Text));
            Must(r.RoundTripAttempted, "应自动对 dependent m2ts 做重建往返");
            Must(r.RoundTripByteIdentical, "重建往返应与原 CLPI 逐字节相同");
            Must(r.Problems == 0, "全路径应全部通过，实际 " + r.Problems + " 处问题");
        });

        c.Item("R8 --clpi3d 负向：Extent 表被写坏（非单调）必须报错，不能判通过", () =>
        {
            var bad = (byte[])depClpiBytes.Clone();
            var m = ClpiFile.Parse(bad);
            int body = m.ExtentStartPoint!.Offset + 8;
            bad[body + 4] = 0; bad[body + 5] = 0; bad[body + 6] = 0; bad[body + 7] = 0;   // 第 2 项改成 0
            string badPath = Path.Combine(tempDir, "R_bad.clpi");
            File.WriteAllBytes(badPath, bad);
            var r = Clpi3d.Dump(badPath, null);
            Must(r.Problems > 0, "Extent 非单调时应报问题");
            Must(r.Text.Contains("✗"), "报告应出现 ✗ 标记");

            bool threw = false;
            try { Clpi3d.Rebuild(badPath, Path.Combine(tempDir, "R_bad_rt.clpi"), new Clpi3d.RebuildInput { SsScan = scan.Entries }); }
            catch (InvalidDataException) { threw = true; }
            Must(threw, "保留坏 Extent 表重建时应抛 InvalidDataException（回读自检）");
        });

        c.Item("R9 非 dependent view（application_type=1）：只有 Extent_Start_Point，ProgramInfo_SS / CPI_SS 明确报“无”", () =>
        {
            var baseExtents = Clpi3d.ExtentsFromBlocks(ssifSamples.Blocks, false,
                                                       ssifSamples.BaseM2ts.Length / RecordSize, "R_synth.ssif");
            var baseClpiBytes = BuildSyntheticClpi3D(dependent: false, (uint)(ssifSamples.BaseM2ts.Length / RecordSize),
                                                     6_000_000, baseExtents,
                                                     Array.Empty<(ushort, byte, byte[])>(), Array.Empty<TestSsCpi>(), null);
            string p = Path.Combine(tempDir, "R_base.clpi");
            File.WriteAllBytes(p, baseClpiBytes);
            var m = ClpiFile.Parse(baseClpiBytes);
            Must(!m.IsDependentView, "application_type 应为 1");
            Must(m.ExtensionBlocks.Count == 1 && m.FindExtension(Clpi3d.ExtentStartPointId) != null,
                "主视图 CLPI 的扩展段应只有 0x00020004");
            Must(m.ProgramInfoSs == null && m.CpiSs == null, "主视图 CLPI 不应有 ProgramInfo_SS / CPI_SS");
            var r = Clpi3d.Dump(p, null);
            Must(r.Problems == 0, "主视图 CLPI 的 dump 应通过，实际 " + r.Problems + " 处问题");
            Must(r.Text.Contains("无此块"), "报告应明确说明没有 ProgramInfo_SS / CPI_SS");
            Must(r.Text.Contains("0x00020004 Extent_Start_Point"), "报告应 dump 0x00020004");
        });

        c.Item("R10 注入后 base Extent_Start_Point 原地更新：只改 0x00020004，其余字节守恒", () =>
        {
            var baseExtents = Clpi3d.ExtentsFromBlocks(ssifSamples.Blocks, false,
                                                       ssifSamples.BaseM2ts.Length / RecordSize, "R_synth.ssif");
            var clpiBytes = BuildSyntheticClpi3D(dependent: false, (uint)(ssifSamples.BaseM2ts.Length / RecordSize),
                                                 6_000_000, baseExtents,
                                                 Array.Empty<(ushort, byte, byte[])>(), Array.Empty<TestSsCpi>(), null);
            string src = Path.Combine(tempDir, "R_base_ext.clpi");
            File.WriteAllBytes(src, clpiBytes);
            // 模拟注入后块边界缩放：每个 base extent 起点 +128 包（32 条记录对齐；最后一项仍 < 源包总数）
            var injected = baseExtents.Select((v, i) => i == 0 ? 0u : (uint)(v + 128)).ToList();
            string dst = Path.Combine(tempDir, "R_base_ext_new.clpi");
            var r = Clpi3d.UpdateExtentStartPoint(src, dst, injected);
            Must(!r.ByteIdentical, "extent 变了，重建结果不应与原文件逐字节相同");
            Must(r.NewLength == r.OldLength, $"只改 extent 值时文件长度不应变化（{r.OldLength}→{r.NewLength}）");
            var before = File.ReadAllBytes(src);
            var after = File.ReadAllBytes(dst);
            var m = ClpiFile.Parse(after);
            Must(m.ExtentStartPoint!.Spn.SequenceEqual(injected), "更新后的 Extent_Start_Point 值不正确");
            // 除 0x00020004 数据体之外逐字节相同
            int dataStart = m.ExtentStartPoint.Offset;
            int dataEnd = dataStart + m.ExtentStartPoint.DataLength;
            for (int i = 0; i < before.Length; i++)
            {
                if (i >= dataStart && i < dataEnd) continue;
                Must(after[i] == before[i], $"Extent_Start_Point 之外的字节 {i} 被意外改动");
            }
        });

        // ---- 真实盘回归（只读解析，素材存在时）----
        // 注意：K:/H: 挂载的可能是别的盘（例如 MGVC 盘的 00003.clpi 也存在）；
        // 必须确认 application_type=8（dependent view）才算找到可用素材，否则跳过。
        string? realDep = null;
        var rejectLog = new List<string>();
        foreach (var bdmv in new[] { @"K:\BDMV", @"H:\BDMV", @"L:\BDMV", @"I:\BDTest\_clpi3d_tmp\iso\BDMV" })
        {
            var cand = Path.Combine(bdmv, "CLIPINF", "00003.clpi");
            if (!File.Exists(cand)) continue;
            try
            {
                var m = ClpiFile.Parse(cand);
                if (!m.IsDependentView)
                {
                    rejectLog.Add($"{cand}: application_type 不是 8");
                    continue;
                }
                realDep = cand;
                break;
            }
            catch (Exception ex)
            {
                rejectLog.Add($"{cand}: {Flatten(ex.Message)}");
            }
        }
        if (realDep == null)
        {
            c.Skip("R11 真实盘 3D dependent CLPI 只读回归",
                   "没有可用的 dependent-view 00003.clpi"
                   + (rejectLog.Count > 0 ? "（" + string.Join("；", rejectLog.Take(3)) + "）" : "（K:/H:/L: 未挂载）"));
        }
        else
        {
            c.Item("R11 真实盘 3D dependent CLPI 只读回归：三块字段与 SSIF 块表换算一致", () =>
            {
                var m = ClpiFile.Parse(realDep);
                Must(m.IsDependentView, "真实盘 00003.clpi 的 application_type 应为 8");
                Must(m.ExtensionBlocks.Count == 3, $"真实盘应有 3 个扩展块，实际 {m.ExtensionBlocks.Count}");
                Must(m.ExtentStartPoint != null && m.ExtentStartPoint.Spn.Count > 1000,
                    $"真实盘 Extent_Start_Point 条目数应 >1000，实际 {m.ExtentStartPoint?.Spn.Count}");
                Must(m.ExtentStartPoint!.Spn[0] == 0, "真实盘 Extent 首项应为 0");
                Must(Clpi3d.ValidateExtentStartPoints(m.ExtentStartPoint.Spn, m.SourcePackets).Count == 0,
                    "真实盘 Extent_Start_Point 内部一致性校验应通过");
                Must(m.CpiSs != null && m.ProgramInfoSs != null, "真实盘应解析出 CPI_SS / ProgramInfo_SS");
                Must(m.CpiSs!.Streams.Count == 1 && m.CpiSs.Streams[0].EpStreamType == 1,
                    "真实盘 CPI_SS 应有 1 条 video 流");
                Must(m.EnumerateFine(m.CpiSs.Streams[0]).Count == m.CpiSs.Streams[0].FineCount,
                    "真实盘 CPI_SS 的 coarse 表应覆盖全部 fine 条目");
            });
        }
    }

    // ================================================================ 合成 3D CLPI（独立写入端）

    /// <summary>
    /// 按 tsMuxer tsPacket.cpp 的字段顺序合成一份 CLPI：ClipInfo + SequenceInfo + ProgramInfo（0 条流）+
    /// 基础 CPI（长度 0，dependent view 的正常形态）+ ClipMark（长度 0）+ 扩展段
    /// （dependent view 写 0x00020004/5/6，主视图只写 0x00020004）。
    /// </summary>
    private static byte[] BuildSyntheticClpi3D(
        bool dependent, uint sourcePackets, uint recordingRate, IReadOnlyList<uint> extents,
        IReadOnlyList<(ushort Pid, byte Coding, byte[] CodingInfo)> ssStreams,
        IReadOnlyList<TestSsCpi> ssCpi,
        (uint Start, uint End)? presentation)
    {
        var b = new List<byte>();
        void A8(byte v) => b.Add(v);
        void A16(ushort v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        void A32(uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        void SetAddr(int headerOffset, int value)
        {
            b[headerOffset] = (byte)(value >> 24); b[headerOffset + 1] = (byte)(value >> 16);
            b[headerOffset + 2] = (byte)(value >> 8); b[headerOffset + 3] = (byte)value;
        }

        for (int i = 0; i < ClpiFile.HeaderSize; i++) A8(0);
        b[0] = (byte)'H'; b[1] = (byte)'D'; b[2] = (byte)'M'; b[3] = (byte)'V';
        b[4] = (byte)'0'; b[5] = (byte)'2'; b[6] = (byte)'0'; b[7] = (byte)'0';

        // ---- ClipInfo（内容 48 字节：reserved16 + type + app_type + reserved31/is_ATC_delta + rate + packets + TS_type_info）----
        A32(48);
        A16(0);
        A8(1);                                   // clip_stream_type = AV
        A8((byte)(dependent ? 8 : 1));            // application_type
        A32(0);                                   // reserved(31) + is_ATC_delta(0)
        A32(recordingRate);
        A32(sourcePackets);
        A16(30);                                  // TS_type_info 长度
        A8(0x80);                                 // validity flags
        b.AddRange("HDMV"u8.ToArray());
        for (int i = 0; i < 9 + 16; i++) A8(0);
        Must(b.Count == ClpiFile.HeaderSize + 4 + 48, "合成 ClipInfo 长度不对");

        // ---- SequenceInfo（1 ATC / 1 STC）----
        int seqAt = b.Count;
        A32(22);                                  // 内容长度 = 2 + (4 + 2 + 12)
        A8(0); A8(1);                             // reserved + num_ATC
        A32(0);                                   // SPN_ATC_start
        A8(1); A8(0);                             // num_STC + offset_STC_id
        A16(0x1001);                              // PCR_PID
        A32(0);                                   // SPN_STC_start
        A32(presentation?.Start ?? 0);
        A32(presentation?.End ?? 0);

        // ---- ProgramInfo（主视图 ProgramInfo；dependent view 里它是 0 条流的空表，符合 tsMuxer 写法）----
        int progAt = b.Count;
        A32(10);
        A8(0); A8(1);                             // reserved + num_program_sequences
        A32(0);                                   // SPN_program_sequence_start
        A16(0x0100);                              // program_map_PID
        A8(0); A8(0);                             // 0 条流 + reserved

        // ---- 基础 CPI（长度 0）----
        int cpiAt = b.Count;
        A32(0);
        // ---- ClipMark（长度 0）----
        int markAt = b.Count;
        A32(0);
        // ---- 扩展段 ----
        int extAt = b.Count;
        int nBlocks = dependent ? 3 : 1;
        int headerLen = 12 + nBlocks * 12;
        var bodies = new List<byte[]>();
        var ids = new List<uint> { Clpi3d.ExtentStartPointId };
        bodies.Add(BuildExtentBlockForTest(extents));
        int addr = headerLen + bodies[0].Length;
        if (dependent)
        {
            ids.Add(Clpi3d.ProgramInfoSsId);
            bodies.Add(BuildProgramInfoSsForTest(ssStreams, extAt + addr));
            addr += bodies[^1].Length;
            ids.Add(Clpi3d.CpiSsId);
            bodies.Add(BuildCpiSsForTest(ssCpi, extAt + addr));
            addr += bodies[^1].Length;
        }
        // 组装扩展段：length + data_block_start_address + reserved24 + number_of_extensions + 块表 + 数据体
        // addr 此时 = headerLen + 各数据体长度之和 = 扩展段总字节数；length 字段值 = 总长 − 4
        var extBody = new List<byte>(addr);
        void E32(uint v) { extBody.Add((byte)(v >> 24)); extBody.Add((byte)(v >> 16)); extBody.Add((byte)(v >> 8)); extBody.Add((byte)v); }
        E32((uint)(addr - 4));                     // length（不含自身 4 字节）
        E32((uint)headerLen);                      // data_block_start_address
        extBody.Add(0); extBody.Add(0); extBody.Add(0);   // reserved_for_word_align(24)
        extBody.Add((byte)nBlocks);                // number_of_extensions
        int a = headerLen;
        for (int i = 0; i < nBlocks; i++)
        {
            E32(ids[i]);
            E32((uint)a);
            E32((uint)bodies[i].Length);
            a += bodies[i].Length;
        }
        foreach (var body in bodies) extBody.AddRange(body);
        Must(extBody.Count == addr, $"合成扩展段长度 {extBody.Count} ≠ 预期 {addr}");
        b.AddRange(extBody);

        SetAddr(8, seqAt);
        SetAddr(12, progAt);
        SetAddr(16, cpiAt);
        SetAddr(20, markAt);
        SetAddr(24, extAt);
        return b.ToArray();
    }

    /// <summary>0x00020004 数据体（含自身 length）：length + reserved16 + count16 + SPN_extent_start[32×N]。</summary>
    private static byte[] BuildExtentBlockForTest(IReadOnlyList<uint> extents)
    {
        var b = new List<byte>();
        void A16(ushort v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        void A32(uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        A32((uint)(4 + extents.Count * 4));
        A16(0);
        A16((ushort)extents.Count);
        foreach (var v in extents) A32(v);
        return b.ToArray();
    }

    /// <summary>0x00020005 数据体（含自身 length）：与基础 ProgramInfo 同结构，末尾补 16 bit 对齐 32 位。</summary>
    private static byte[] BuildProgramInfoSsForTest(IReadOnlyList<(ushort Pid, byte Coding, byte[] CodingInfo)> streams,
                                                    int absStart)
    {
        var content = new List<byte>();
        void A8(byte v) => content.Add(v);
        void A16(ushort v) { content.Add((byte)(v >> 8)); content.Add((byte)v); }
        void A32(uint v) { content.Add((byte)(v >> 24)); content.Add((byte)(v >> 16)); content.Add((byte)(v >> 8)); content.Add((byte)v); }
        A8(0); A8(1);                              // reserved + num_program_sequences
        A32(0); A16(0x0100); A8((byte)streams.Count); A8(0);
        foreach (var (pid, _, codingInfo) in streams)
        {
            A16(pid);
            A8((byte)codingInfo.Length);
            content.AddRange(codingInfo);
        }
        while ((absStart + 4 + content.Count) % 4 != 0) A8(0);
        var b = new List<byte>(4 + content.Count);
        b.Add((byte)(content.Count >> 24)); b.Add((byte)(content.Count >> 16));
        b.Add((byte)(content.Count >> 8)); b.Add((byte)content.Count);
        b.AddRange(content);
        return b.ToArray();
    }

    /// <summary>0x00020006 数据体（含自身 length）：CPI 头 + EP_map（多流），coarse 分组规则同 tsMuxer buildCoarseInfo。</summary>
    private static byte[] BuildCpiSsForTest(IReadOnlyList<TestSsCpi> streams, int absStart)
    {
        var blocks = new List<byte[]>();
        var coarseCounts = new List<int>();
        foreach (var s in streams)
        {
            var groups = new List<(int RefFine, int Pts14, uint Spn)>();
            long lastCoarse = long.MinValue, lastBase = long.MinValue;
            for (int i = 0; i < s.Fines.Count; i++)
            {
                long p = s.Fines[i].Pts;
                Must(ClpiRebuild.TrySplitPts(p, out int cp, out _), $"合成 PTS {p} 应可拆分");
                long baseSpn = s.Fines[i].Spn & ~0x1FFFFL;
                if (groups.Count == 0 || (p >> 19) != lastCoarse || baseSpn != lastBase)
                {
                    groups.Add((i, cp, (uint)s.Fines[i].Spn));
                    lastCoarse = p >> 19;
                    lastBase = baseSpn;
                }
            }
            var w = new SelfTestBitWriter();
            w.Write(4 + groups.Count * 8, 32);
            foreach (var g in groups) { w.Write(g.RefFine, 18); w.Write(g.Pts14, 14); w.Write((int)g.Spn, 32); }
            foreach (var f in s.Fines)
            {
                Must(ClpiRebuild.TrySplitPts(f.Pts, out _, out int fp), $"合成 PTS {f.Pts} 应可拆分");
                long baseSpn = f.Spn & ~0x1FFFFL;
                w.Write(f.Angle ? 1 : 0, 1);
                w.Write(f.End, 3);
                w.Write(fp, 11);
                w.Write((int)(f.Spn - baseSpn), 17);
            }
            blocks.Add(w.ToArray());
            coarseCounts.Add(groups.Count);
        }

        int total = 8 + streams.Count * 12 + blocks.Sum(x => x.Length);
        var b = new List<byte>();
        void A32(uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        A32((uint)(total - 4));
        b.Add(0x00); b.Add(0x01);                  // reserved12 + CPI_type=1
        b.Add(0x00); b.Add((byte)streams.Count);   // reserved8 + number_of_stream_PID_entries
        int rel = 2 + streams.Count * 12;
        for (int i = 0; i < streams.Count; i++)
        {
            var w = new SelfTestBitWriter();
            w.Write(streams[i].Pid, 16);
            w.Write(0, 10);
            w.Write(streams[i].EpStreamType, 4);
            w.Write(coarseCounts[i], 16);
            w.Write(streams[i].Fines.Count, 18);
            w.Write(rel, 32);
            b.AddRange(w.ToArray());
            rel += blocks[i].Length;
        }
        foreach (var blk in blocks) b.AddRange(blk);
        Must(b.Count == total, "合成 CPI_SS 长度不对");
        while ((absStart + b.Count) % 4 != 0) b.Add(0);     // 16 bit padding（和 tsMuxer composeCPI isCPIExt 一致）
        return b.ToArray();
    }

    // ---- MVC dependent view 的最短合法 NAL 序列 ----

    /// <summary>MVC 切片 NAL（nal_unit_type=20）+ 3 字节 MVC 头扩展；anchor_pic_flag 放第 3 字节 bit2。</summary>
    private static byte[] MvcSlice(bool anchor) => new byte[]
    {
        0x00, 0x00, 0x01, 0x74,                    // start code + nal header（type 20）
        0x40, 0x00, (byte)(0x02 | (anchor ? 0x04 : 0x00)),   // non_idr=1 / svc_flag=0 / anchor / inter_view=1
        0x88, 0x00,                                 // slice 数据（不解析，只为非空）
    };

    /// <summary>一个 MVC AU 的 PES：PES 头 + nuDRD(24) 分隔符 + subset SPS(15) + 切片扩展 NAL。</summary>
    private static byte[] MvcPes(long pts, bool anchor)
    {
        var es = Concat(
            new byte[] { 0x00, 0x00, 0x01, 0x18, 0x30 },                 // nuDRD = 24（BD 里 MVC 部分的分隔符）
            new byte[] { 0x00, 0x00, 0x01, 0x6F, 0x80, 0x00, 0x29 },     // subset SPS（nal type 15）
            MvcSlice(anchor));
        return Concat(PesHeader(pts, es.Length), es);
    }

    /// <summary>21 字节 MVC StreamCodingInfo（coding_type 之后 20 字节属性；与零售盘 ProgramInfo_SS 同布局）。</summary>
    private static byte[] MvcCodingInfo()
    {
        var a = new byte[21];
        a[0] = 0x20;                                 // stream_coding_type = MVC
        a[1] = 0x61;                                 // video_format=6 / frame_rate_index=1
        a[2] = 0x30;                                 // aspect_ratio_index=3 + reserved/cc/reserved
        return a;                                    // 其余：HDR 2 字节 + ISRC 12 字节 + reserved 4 字节 = 0
    }
}
