using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 【V】MPLS 级无损裁切（<see cref="MplsTrim"/>）的合成数据自检：
/// 合成最小但结构合法的 MPLS（PlayItem / PlayListMark / SubPath / 扩展段）+ 最小 CLPI（EP_map），
/// 覆盖：单 PI 裁切与时长、入点吸附到前一个 IRAP（含吸附失败报错）、mark 删除与整体前移、
/// 肉酱盘跨 PI 裁切（含 PI 删除 / connection_condition 归一 / 扩展块保留）、越界报错、
/// 多角度拒绝、SubPath 原样保留与 sync_PlayItem_id 重编号、扩展块保护、0/0 裁切逐字节不变。
/// 全部为合成数据，不依赖真实盘，跑得快。
/// </summary>
public static partial class SelfTest
{
    /// <summary>合成 EP_map 的入口点间隔：46080 tick@90kHz = 512 ms（正好是 45kHz 的 23040 tick）。</summary>
    private const long SynthEpStep90k = 46080;

    private static void RunTrim(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【V】MPLS 级无损裁切（MplsTrim：只改 in/out 与 mark；入点吸附 EP_map IRAP；肉酱盘/多角度/SubPath/扩展块）");

        // ---------------------------------------------------------------- V1
        c.Item("V1 单 PI 裁切：in/out 按时间轴正确前移/后移，新时长正确，文件只少了被删 mark 的字节", () =>
        {
            var tc = RunSinglePiTrim(tempDir, "V1", startMs: 512, endMs: 512);
            var r = tc.Result;
            Must(r.OldPlayItemCount == 1 && r.NewPlayItemCount == 1, $"PI 数 1 → {r.NewPlayItemCount}");
            Must(r.HeadSnapped, "片头裁切应吸附到 EP_map（512ms 目标正好是入口点，吸附损失应为 0）");
            Must(r.SnapLoss45k == 0, $"吸附损失 {r.SnapLoss45k}，期望 0（目标正好落在入口点）");

            var pi = r.PlayItems[0];
            Must(pi.NewInTime == 23040, $"新 in_time={pi.NewInTime}，期望 23040（0 + 512ms×45）");
            Must(pi.NewOutTime == 426960, $"新 out_time={pi.NewOutTime}，期望 426960（450000 − 512ms×45）");
            Must(r.InShift45k == 23040, $"InShift45k={r.InShift45k}，期望 23040");
            Must(r.OutShift45k == 23040, $"OutShift45k={r.OutShift45k}，期望 23040");
            Must(r.NewDuration45k == 403920, $"新时长={r.NewDuration45k}，期望 403920（10s − 2×512ms）");

            // 回读：新 MPLS 的 PI in/out / 时间轴总长
            var back = MplsParser.Parse(tc.DstMpls);
            Must(back.PlayItems.Count == 1, $"重读 PI 数 {back.PlayItems.Count}");
            Must(back.PlayItems[0].InTime == 23040 && back.PlayItems[0].OutTime == 426960,
                 $"重读 in/out={back.PlayItems[0].InTime}/{back.PlayItems[0].OutTime}");
            var timeline = PlaylistTimeline.Build(tc.DstMpls);
            Must(timeline.TotalTicks == 403920 * 2,
                 $"重读时间轴总长 {timeline.TotalTicks}@90kHz，期望 {403920 * 2}");

            // 文件长度：原 6 条 mark → 3 条，只应少 3×14 字节；PlayItem 块长度不变
            Must(tc.SrcBytes.Length - tc.DstBytes.Length == 3 * PlaylistMarks.MarkBytes,
                 $"文件长度 {tc.SrcBytes.Length} → {tc.DstBytes.Length}，期望少 {3 * PlaylistMarks.MarkBytes} 字节（只少 3 条 mark）");
        });

        // ---------------------------------------------------------------- V2
        c.Item("V2 入点吸附：目标不在 IRAP 上 → 吸附到 EP_map 里前一个入口点，吸附点确实来自 EP_map", () =>
        {
            var tc = RunSinglePiTrim(tempDir, "V2", startMs: 700, endMs: 0);
            var r = tc.Result;
            var pi = r.PlayItems[0];
            // 目标 700ms = 31500 tick@45kHz → 63000 tick@90kHz；EP_map 入口点 0、46080、92160…
            // 前一个 = 46080 → 新 in_time = 23040；吸附损失 = 31500 − 23040 = 8460
            Must(r.HeadSnapped, "应发生入点吸附");
            Must(pi.NewInTime == 23040, $"新 in_time={pi.NewInTime}，期望吸附到 23040（90kHz 46080 / 2）");
            Must(r.SnapLoss45k == 8460, $"吸附损失={r.SnapLoss45k}，期望 8460 tick@45kHz（= 188 ms）");
            Must(r.NewFirstInTime90k == 46080, $"新首 PI in_time×2={r.NewFirstInTime90k}，期望 46080");
            Must(pi.NewOutTime == 450000, $"片尾未裁，out_time 应保持 450000，实际 {pi.NewOutTime}");

            // 用独立的 CLPI 读取路径（EpScan.ReadClpiPts）确认吸附点真的登记在 EP_map 里
            var epPts = EpScan.ReadClpiPts(tc.ClpiPath);
            Must(epPts.Contains(r.NewFirstInTime90k),
                 $"吸附点 {r.NewFirstInTime90k}@90kHz 不在 CLPI EP_map 里（共 {epPts.Count} 个入口点）");
        });

        c.Item("V2b 目标入点早于 EP_map 第一个入口点 → 报错并列出候选（绝不猜时间点）", () =>
        {
            var dir = NewTrimDir(tempDir, "V2b");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            // 入口点从 46080 起（0.512s），目标 100ms 之前没有任何可安全起播的位置
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(1, 8).Select(k => (Pts: k * SynthEpStep90k, Spn: (long)k)).ToList());
            var mpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(mpls, BuildSynthMpls(new[] { new SynthPiSpec { Clip = "00001", OutTime = 450000 } }, marks: null));
            var dst = Path.Combine(dir, "out.mpls");
            ExpectThrowContains("目标早于第一个 IRAP", () =>
                MplsTrim.Trim(mpls, dst, clpiDir, 100, 0, null), "EP_map");
            Must(!File.Exists(dst), "报错时不应产出输出文件");
        });

        // ---------------------------------------------------------------- V3
        c.Item("V3 mark：裁切区外的删除、保留区的整体前移 InShift，时间戳（clip 内 PTS）不变", () =>
        {
            var tc = RunSinglePiTrim(tempDir, "V3", startMs: 512, endMs: 512);
            var r = tc.Result;
            Must(r.MarksKept == 3, $"保留 mark {r.MarksKept}，期望 3");
            Must(r.MarksDropped == 3, $"删除 mark {r.MarksDropped}，期望 3（1 条在片头前 + 2 条在片尾后）");
            Must(r.MarksShifted == 3, $"位置前移 mark {r.MarksShifted}，期望 3（保留的全部前移 InShift）");

            foreach (var m in r.Marks)
            {
                if (m.Dropped)
                {
                    Must(m.Reason.Length > 0, "删除的 mark 应给出原因");
                    continue;
                }
                Must(m.OldPlaylistTicks != null && m.NewPlaylistTicks != null,
                     "保留的 mark 应能算出新旧播放列表时间");
                long oldT = m.OldPlaylistTicks!.Value;
                long newT = m.NewPlaylistTicks!.Value;
                Must(oldT - newT == r.InShift45k * 2,
                     $"mark 前移量 {oldT}-{newT}={oldT - newT} tick@90kHz，期望 InShift×2={r.InShift45k * 2}");
                Must(m.TimeTicks90k % 2 == 0, "mark 时间戳应为 45kHz 的整数倍（读入时 ×2）");
            }

            // 回读输出 mark：数量 / 时间戳（clip PTS，不该被改写）/ PI 引用
            var backSec = PlaylistMarks.ReadSection(tc.DstMpls);
            Must(backSec.Count == 3, $"重读 mark 数 {backSec.Count}，期望 3");
            var want = r.Marks.Where(x => !x.Dropped).Select(x => x.TimeTicks90k).OrderBy(x => x).ToList();
            var got = backSec.Marks.Select(x => x.TimeTicks).OrderBy(x => x).ToList();
            Must(want.SequenceEqual(got), $"重读 mark 时间戳 [{string.Join(",", got)}]，期望 [{string.Join(",", want)}]（clip PTS 不变）");
            Must(backSec.Marks.All(x => x.PlayItemId == 0), "单 PI 裁切后 mark 的 PlayItem 引用应仍为 0");

            // 用时间轴换算：新播放列表时间 = 0 / 512ms / 1488ms（90kHz：0 / 46080 / 133920）
            var timeline = PlaylistTimeline.Build(tc.DstMpls);
            var newTimes = backSec.Marks
                .Select(m => PlaylistMarks.ToPlaylistTicks(timeline, m.PlayItemId, m.TimeTicks))
                .OrderBy(x => x).ToList();
            var expect = new long?[] { 0, 46080, 133920 }.OrderBy(x => x).ToList();
            Must(newTimes.SequenceEqual(expect),
                 $"新播放列表时间 [{string.Join(",", newTimes)}]，期望 [{string.Join(",", expect)}]");
        });

        // ---------------------------------------------------------------- V4
        c.Item("V4 肉酱盘跨 PI 裁切：片头裁进第 2 个 PI / 片尾裁进第 3 个 PI，删 PI、PI 引用重编号、3.5 扩展块保留", () =>
        {
            var dir = NewTrimDir(tempDir, "V4");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            // 三个 10s 的 PI（各用不同 clip）；EP 入口点每 512ms 一个
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            WriteSyntheticClpi(Path.Combine(clpiDir, "00002.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: 1800000 + (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            WriteSyntheticClpi(Path.Combine(clpiDir, "00003.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());

            var pis = new[]
            {
                new SynthPiSpec { Clip = "00001", ConnectionCondition = 1, InTime = 0, OutTime = 450000 },
                new SynthPiSpec { Clip = "00002", ConnectionCondition = 5, InTime = 900000, OutTime = 1350000 },
                new SynthPiSpec { Clip = "00003", ConnectionCondition = 5, InTime = 0, OutTime = 450000 },
            };
            // 5 个章节点（播放列表 5s / 11s / 15s / 22s / 29s），换算成各自 clip 内的 45kHz PTS
            var marks = new (int Type, int Pi, long Ts45, ushort Pid, long Dur45)[]
            {
                (1, 0, 225000, PlaylistMarks.NoPid, 0),
                (1, 1, 945000, PlaylistMarks.NoPid, 0),
                (1, 1, 1125000, PlaylistMarks.NoPid, 0),
                (1, 2, 90000, PlaylistMarks.NoPid, 0),
                (1, 2, 405000, PlaylistMarks.NoPid, 0),
            };
            var ext = BuildSynthStaticMetadataExt();
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(pis, marks, subPathBytes: null, subPathCount: 0, extData: ext));
            var dstMpls = Path.Combine(dir, "out.mpls");

            var log = new List<string>();
            var r = MplsTrim.Trim(srcMpls, dstMpls, clpiDir, 12000, 3000, log.Add);

            Must(r.DroppedHeadPlayItems == 1, $"片头应裁掉 1 个 PI，实际 {r.DroppedHeadPlayItems}");
            Must(r.DroppedTailPlayItems == 0, $"片尾应裁掉 0 个 PI，实际 {r.DroppedTailPlayItems}");
            Must(r.NewPlayItemCount == 2, $"保留 PI 数 {r.NewPlayItemCount}，期望 2");
            Must(r.ConnectionNormalizedPlayItems == 1, "新首 PI 的 connection_condition 应由 5 归一为 1");
            Must(r.HeadSnapped, "片头裁进第 2 个 PI 应吸附 IRAP");

            var first = r.PlayItems.Single(x => x.OldIndex == 1);
            var last = r.PlayItems.Single(x => x.OldIndex == 2);
            Must(first.NewIndex == 0, $"原 PI#2 新序号 {first.NewIndex}，期望 0");
            Must(first.ConnectionCondition == 1, $"新首 PI connection_condition={first.ConnectionCondition}，期望 1");
            // 目标 in = 900000 + (12s−10s)×45 = 990000；EP_map 前一个入口点 = 1800000+3×46080=1938240，
            // 但 EP_map 的 PTS 按 512 tick 量化，写进 CLPI 再读回是 floor512 = 1937920 → /2 = 968960
            Must(first.NewInTime == 968960, $"新首 PI in_time={first.NewInTime}，期望 968960（EP 1937920/2，512 tick 量化）");
            Must(first.SnapLoss45k == 21040, $"吸附损失={first.SnapLoss45k}，期望 21040（含 EP_map 量化误差）");
            Must(first.NewOutTime == 1350000, $"新首 PI out_time={first.NewOutTime}，期望 1350000（该 PI 完整保留到原出点）");
            Must(last.NewIndex == 1, $"原 PI#3 新序号 {last.NewIndex}，期望 1");
            Must(last.NewInTime == 0 && last.NewOutTime == 315000,
                 $"末 PI in/out={last.NewInTime}/{last.NewOutTime}，期望 0/315000（片尾裁 3s）");
            Must(r.InShift45k == 450000 + 68960, $"InShift={r.InShift45k}，期望 518960（10s + 吸附后偏移 68960）");
            Must(r.NewDuration45k == 696040, $"新时长={r.NewDuration45k}，期望 696040");

            // marks：5 → 2（PI#1 与 22s 各一），PI 引用重编号，播放列表时间前移 InShift
            Must(r.MarksKept == 2, $"保留 mark {r.MarksKept}，期望 2");
            Must(r.MarksDropped == 3, $"删除 mark {r.MarksDropped}，期望 3（所在 PI 被裁 / 片头前 / 片尾后）");
            var keptC = r.Marks.Single(x => !x.Dropped && x.OldPlaylistTicks == 15 * 90000L);
            Must(keptC.NewPiIndex == 0, $"15s 章节点新 PI 引用 {keptC.NewPiIndex}，期望 0");
            Must(keptC.NewPlaylistTicks == (1125000 - 968960) * 2,
                 $"15s 章节点新播放列表时间 {keptC.NewPlaylistTicks}，期望 {(1125000 - 968960) * 2}");
            var keptD = r.Marks.Single(x => !x.Dropped && x.OldPlaylistTicks == 22 * 90000L);
            Must(keptD.NewPiIndex == 1, $"22s 章节点新 PI 引用 {keptD.NewPiIndex}，期望 1");
            Must(keptD.NewPlaylistTicks == (381040 + 90000) * 2,
                 $"22s 章节点新播放列表时间 {keptD.NewPlaylistTicks}，期望 {(381040 + 90000) * 2}");

            // 回读：2 个 PI、新首 PI conn=1、总长一致
            var back = MplsParser.Parse(dstMpls);
            Must(back.PlayItems.Count == 2, $"重读 PI 数 {back.PlayItems.Count}，期望 2");
            Must(back.PlayItems[0].ConnectionCondition == 1, $"重读新首 PI conn={back.PlayItems[0].ConnectionCondition}，期望 1");
            Must(back.PlayItems[0].Clip == "00002" && back.PlayItems[1].Clip == "00003",
                 $"重读 clip 顺序 {back.PlayItems[0].Clip}/{back.PlayItems[1].Clip}，期望 00002/00003");
            var timeline = PlaylistTimeline.Build(dstMpls);
            Must(timeline.TotalTicks == 696040 * 2, $"重读时间轴总长 {timeline.TotalTicks}，期望 {696040 * 2}");

            // 3.5（HDR 静态元数据）与 PI 序号无关 → 原样保留
            Must(r.ExtensionBlocks.Any(x => x.Contains("3.5")), "扩展块报告里应列出 3.5");
            var srcBytes = File.ReadAllBytes(srcMpls);
            var dstBytes = File.ReadAllBytes(dstMpls);
            int srcExt = BE32(srcBytes, 16);
            int dstExt = BE32(dstBytes, 16);
            Must(srcExt > 0 && dstExt > 0, $"扩展段地址 源 {srcExt} / 输出 {dstExt}");
            Must(BytesEqual(Slice(srcBytes, srcExt, srcBytes.Length), Slice(dstBytes, dstExt, dstBytes.Length)),
                 "扩展段字节被改动");

            // 文件长度：少 1 个 PI（57 字节）与 3 条 mark（42 字节）
            Must(srcBytes.Length - dstBytes.Length == 57 + 3 * PlaylistMarks.MarkBytes,
                 $"文件长度 {srcBytes.Length} → {dstBytes.Length}，期望少 {57 + 3 * PlaylistMarks.MarkBytes} 字节");
        });

        // ---------------------------------------------------------------- V5
        c.Item("V5 越界：片头/片尾裁切超过总长、或合计吃满总长 → 报错且不产出文件", () =>
        {
            var dir = NewTrimDir(tempDir, "V5");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(new[] { new SynthPiSpec { OutTime = 450000 } }, marks: null));
            var dst = Path.Combine(dir, "out.mpls");

            ExpectThrowContains("片头超过总长", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 600000, 0, null), "超过播放列表总长");
            Must(!File.Exists(dst), "报错时不应产出输出文件");
            ExpectThrowContains("片头+片尾吃满总长", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 9000, 2000, null), "没有剩余内容");
            ExpectThrowContains("片头恰好等于总长", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 10000, 0, null), "没有剩余内容");
            ExpectThrowContains("片尾超过总长", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 0, 600000, null), "超过播放列表总长");
            Must(!File.Exists(dst), "报错时不应产出输出文件（多次失败后仍无）");
        });

        // ---------------------------------------------------------------- V6
        c.Item("V6 多角度盘：is_multi_angle/angle_count>1 → 拒绝裁切", () =>
        {
            var dir = NewTrimDir(tempDir, "V6");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                new List<(long, long)> { (0, 0), (SynthEpStep90k, 1) });
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(new[]
            {
                new SynthPiSpec { OutTime = 450000, MultiAngle = true, AngleCount = 2 },
            }, marks: null));
            // 先确认合成素材确实被解析成多角度
            var pl = MplsParser.Parse(srcMpls);
            Must(pl.PlayItems.Count == 1 && pl.PlayItems[0].IsMultiAngle,
                 $"合成素材未被识别为多角度（MultiAngle={pl.PlayItems[0].MultiAngle}，AngleCount={pl.PlayItems[0].AngleCount}）");
            var dst = Path.Combine(dir, "out.mpls");
            ExpectThrowContains("多角度盘", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 1000, 0, null), "多角度");
            Must(!File.Exists(dst), "多角度拒绝时不应产出输出文件");
        });

        // ---------------------------------------------------------------- V7
        c.Item("V7 含 SubPath + 3.5 扩展块（3D/UHD 等价结构）：只裁 PI 内部 → SubPath / 扩展段字节完全不变", () =>
        {
            var dir = NewTrimDir(tempDir, "V7");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            var sub = BuildSynthSubPath(type: 3, clip: "00001", in45: 0, out45: 450000, syncPi: 0, syncPts45: 0);
            var ext = BuildSynthStaticMetadataExt();
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(
                new[] { new SynthPiSpec { OutTime = 450000 } }, marks: null, subPathBytes: sub, subPathCount: 1, extData: ext));
            var dst = Path.Combine(dir, "out.mpls");
            var r = MplsTrim.Trim(srcMpls, dst, clpiDir, 512, 512, null);

            Must(r.SubPathCount == 1, $"SubPath 数 {r.SubPathCount}，期望 1");
            Must(r.NewPlayItemCount == 1, $"PI 数 {r.NewPlayItemCount}");
            var srcBytes = File.ReadAllBytes(srcMpls);
            var dstBytes = File.ReadAllBytes(dst);
            var dstPl = MplsParser.Parse(dst);
            Must(dstPl.SubPathCount == 1, $"重读 SubPath 数 {dstPl.SubPathCount}");
            // SubPath 紧跟在最后一个 PI 之后（PI 数不变 → 相对位置不变）
            int srcPiEnd = MplsExtensionData.ParsePlayItems(srcBytes)[^1].End;
            int dstPiEnd = MplsExtensionData.ParsePlayItems(dstBytes)[^1].End;
            Must(BytesEqual(Slice(srcBytes, srcPiEnd, srcPiEnd + sub.Length),
                            Slice(dstBytes, dstPiEnd, dstPiEnd + sub.Length)),
                 "SubPath 字节被改动（只裁 PI 内部时不应改动 SubPath）");
            int srcExt = BE32(srcBytes, 16);
            int dstExt = BE32(dstBytes, 16);
            Must(srcExt > 0 && dstExt > 0, $"扩展段地址 源 {srcExt} / 输出 {dstExt}");
            Must(BytesEqual(Slice(srcBytes, srcExt, srcBytes.Length), Slice(dstBytes, dstExt, dstBytes.Length)),
                 "扩展段（3.5 HDR 静态元数据）字节被改动");
            Must(r.ExtensionBlocks.Any(x => x.Contains("3.5")), "报告应列出 3.5 扩展块");
        });

        // ---------------------------------------------------------------- V8
        c.Item("V8 肉酱盘 + SubPath：片头裁掉 PI#1 时 SubPath 的 sync_PlayItem_id 正确重编号", () =>
        {
            var dir = NewTrimDir(tempDir, "V8");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            WriteSyntheticClpi(Path.Combine(clpiDir, "00002.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            var sub = BuildSynthSubPath(type: 3, clip: "00002", in45: 0, out45: 450000, syncPi: 1, syncPts45: 0);
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(new[]
            {
                new SynthPiSpec { Clip = "00001", ConnectionCondition = 1, OutTime = 450000 },
                new SynthPiSpec { Clip = "00002", ConnectionCondition = 5, OutTime = 450000 },
            }, marks: null, subPathBytes: sub, subPathCount: 1));
            var dst = Path.Combine(dir, "out.mpls");
            var r = MplsTrim.Trim(srcMpls, dst, clpiDir, 12000, 0, null);

            Must(r.DroppedHeadPlayItems == 1, $"应裁掉 1 个片头 PI，实际 {r.DroppedHeadPlayItems}");
            Must(r.NewPlayItemCount == 1, $"保留 PI 数 {r.NewPlayItemCount}");
            var srcBytes = File.ReadAllBytes(srcMpls);
            var dstBytes = File.ReadAllBytes(dst);
            var dstPl = MplsParser.Parse(dst);
            Must(dstPl.SubPathCount == 1, $"重读 SubPath 数 {dstPl.SubPathCount}");

            // 重读 SubPath：sync_PlayItem_id 应为 0（原 1 − 裁掉 1 个 PI），其余字段不变
            var srcPiEnd = MplsExtensionData.ParsePlayItems(srcBytes)[^1].End;
            var dstPiEnd = MplsExtensionData.ParsePlayItems(dstBytes)[^1].End;
            int srcSync = BE16(srcBytes, srcPiEnd + 10 + 24);
            int dstSync = BE16(dstBytes, dstPiEnd + 10 + 24);
            Must(srcSync == 1, $"源 SubPath sync_PlayItem_id={srcSync}，期望 1（合成素材应同步第 2 个 PI）");
            Must(dstSync == 0, $"输出 SubPath sync_PlayItem_id={dstSync}，期望 0（重编号）");
            // 除这两个字节外 SubPath 区不变
            var srcSub = Slice(srcBytes, srcPiEnd, srcPiEnd + sub.Length);
            var dstSub = Slice(dstBytes, dstPiEnd, dstPiEnd + sub.Length);
            var expectSub = (byte[])srcSub.Clone();
            expectSub[10 + 24] = 0;
            expectSub[10 + 25] = 0;
            Must(BytesEqual(expectSub, dstSub), "SubPath 区除 sync_PlayItem_id 外被改动");
        });

        c.Item("V8b 肉酱盘 + SubPath：SubPlayItem 同步的 PI 被裁掉 → 拒绝（不猜语义）", () =>
        {
            var dir = NewTrimDir(tempDir, "V8b");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            WriteSyntheticClpi(Path.Combine(clpiDir, "00002.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            // SubPath 同步第 1 个 PI，而裁切会把它裁掉
            var sub = BuildSynthSubPath(type: 3, clip: "00002", in45: 0, out45: 450000, syncPi: 0, syncPts45: 0);
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(new[]
            {
                new SynthPiSpec { Clip = "00001", ConnectionCondition = 1, OutTime = 450000 },
                new SynthPiSpec { Clip = "00002", ConnectionCondition = 5, OutTime = 450000 },
            }, marks: null, subPathBytes: sub, subPathCount: 1));
            var dst = Path.Combine(dir, "out.mpls");
            ExpectThrowContains("SubPath 同步 PI 被裁掉", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 12000, 0, null), "SubPath");
            Must(!File.Exists(dst), "拒绝时不应产出输出文件");
        });

        // ---------------------------------------------------------------- V9
        c.Item("V9 肉酱盘 + 按 PlayItem 编号组织的扩展块（2.1 STN_table_SS）→ 拒绝裁掉整个 PI，只裁 PI 内部仍可用", () =>
        {
            var dir = NewTrimDir(tempDir, "V9");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            WriteSyntheticClpi(Path.Combine(clpiDir, "00002.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            var ext = new byte[] { 0, 0, 0, 8, 0, 0, 0, 0 };   // 2.1 块的数据体（测试只关心"存在且原样保留"）
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(new[]
            {
                new SynthPiSpec { Clip = "00001", ConnectionCondition = 1, OutTime = 450000 },
                new SynthPiSpec { Clip = "00002", ConnectionCondition = 5, OutTime = 450000 },
            }, marks: null, subPathBytes: null, subPathCount: 0, extData: ext, extId1: 2, extId2: 1));
            var dst = Path.Combine(dir, "out.mpls");
            ExpectThrowContains("2.1 扩展块 + 裁掉 PI", () => MplsTrim.Trim(srcMpls, dst, clpiDir, 12000, 0, null), "扩展数据块");
            Must(!File.Exists(dst), "拒绝时不应产出输出文件");

            // 同一素材只在第 1 个 PI 内部裁切（不删 PI）→ 允许，扩展段字节不变
            var r = MplsTrim.Trim(srcMpls, dst, clpiDir, 512, 0, null);
            Must(r.NewPlayItemCount == 2, $"只裁 PI 内部时 PI 数应保持 2，实际 {r.NewPlayItemCount}");
            var srcBytes = File.ReadAllBytes(srcMpls);
            var dstBytes = File.ReadAllBytes(dst);
            Must(BytesEqual(Slice(srcBytes, BE32(srcBytes, 16), srcBytes.Length),
                            Slice(dstBytes, BE32(dstBytes, 16), dstBytes.Length)), "扩展段字节被改动");
        });

        // ---------------------------------------------------------------- V10
        c.Item("V10 片头=片尾=0：输出与源逐字节相同（重建流程本身无损）", () =>
        {
            var dir = NewTrimDir(tempDir, "V10");
            var clpiDir = Path.Combine(dir, "CLIPINF");
            Directory.CreateDirectory(clpiDir);
            WriteSyntheticClpi(Path.Combine(clpiDir, "00001.clpi"),
                Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());
            var sub = BuildSynthSubPath(type: 3, clip: "00001", in45: 0, out45: 450000, syncPi: 0, syncPts45: 0);
            var ext = BuildSynthStaticMetadataExt();
            var marks = new (int Type, int Pi, long Ts45, ushort Pid, long Dur45)[]
            {
                (1, 0, 0, PlaylistMarks.NoPid, 0),
                (1, 0, 90000, PlaylistMarks.NoPid, 0),
                (0, 0, 180000, 0x1200, 1000),
            };
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(
                new[] { new SynthPiSpec { OutTime = 450000 } }, marks, subPathBytes: sub, subPathCount: 1, extData: ext));
            var dst = Path.Combine(dir, "out.mpls");
            var r = MplsTrim.Trim(srcMpls, dst, clpiDir, 0, 0, null);

            Must(r.NewDuration45k == r.OldDuration45k, $"0/0 裁切后时长变了（{r.OldDuration45k} → {r.NewDuration45k}）");
            Must(r.MarksKept == 3 && r.MarksDropped == 0, $"0/0 裁切后 mark 保留 {r.MarksKept} / 删除 {r.MarksDropped}");
            Must(r.InShift45k == 0 && r.OutShift45k == 0, $"0/0 裁切位移应为 0（{r.InShift45k}/{r.OutShift45k}）");
            var srcBytes = File.ReadAllBytes(srcMpls);
            var dstBytes = File.ReadAllBytes(dst);
            Must(srcBytes.Length == dstBytes.Length, $"0/0 裁切后文件长度 {srcBytes.Length} → {dstBytes.Length}");
            Must(BytesEqual(srcBytes, dstBytes), "0/0 裁切后输出与源不是逐字节相同");
        });
    }

    // ================================================================ 测试素材构造

    /// <summary>合成一个 PlayItem 的规格（最小合法结构）。</summary>
    private sealed class SynthPiSpec
    {
        public string Clip = "00001";
        public int ConnectionCondition = 1;
        public long InTime;          // 45kHz
        public long OutTime = 450000;
        public ushort Pid = SelfTest.VideoPid;
        public bool MultiAngle;
        public int AngleCount = 1;
    }

    /// <summary>
    /// 合成一份最小但结构合法的 MPLS：
    /// 头 40 + AppInfoPlayList（20）+ PlayList 段（PI + 可选 SubPath）+ 可选 PlayListMark 段 + 可选扩展段。
    /// </summary>
    private static byte[] BuildSynthMpls(IReadOnlyList<SynthPiSpec> pis,
                                         IReadOnlyList<(int Type, int Pi, long Ts45, ushort Pid, long Dur45)>? marks,
                                         byte[]? subPathBytes = null, int subPathCount = 0,
                                         byte[]? extData = null, int extId1 = 3, int extId2 = 5)
    {
        subPathBytes ??= Array.Empty<byte>();

        // ---- PlayList 段 ----
        var piBlocks = new List<byte[]>();
        foreach (var pi in pis) piBlocks.Add(BuildSynthPi(pi));
        int piTotal = piBlocks.Sum(b => b.Length);
        int listLen = 6 + piTotal + subPathBytes.Length;
        var list = new byte[4 + listLen];
        WriteBe32(list, 0, (uint)listLen);
        WriteBe16(list, 4, 0);                       // reserved
        WriteBe16(list, 6, pis.Count);               // number_of_PlayItems
        WriteBe16(list, 8, subPathCount);            // number_of_SubPaths
        int p = 10;
        foreach (var b in piBlocks) { Buffer.BlockCopy(b, 0, list, p, b.Length); p += b.Length; }
        Buffer.BlockCopy(subPathBytes, 0, list, p, subPathBytes.Length);

        // ---- PlayListMark 段 ----
        byte[]? markSec = null;
        if (marks != null)
        {
            int bodyLen = 2 + PlaylistMarks.MarkBytes * marks.Count;
            markSec = new byte[4 + bodyLen];
            WriteBe32(markSec, 0, (uint)bodyLen);
            WriteBe16(markSec, 4, marks.Count);
            int q = PlaylistMarks.SectionHeaderBytes;
            foreach (var m in marks)
            {
                markSec[q] = 0;
                markSec[q + 1] = (byte)m.Type;
                WriteBe16(markSec, q + 2, m.Pi);
                WriteBe32(markSec, q + 4, (uint)m.Ts45);
                WriteBe16(markSec, q + 8, m.Pid);
                WriteBe32(markSec, q + 10, (uint)m.Dur45);
                q += PlaylistMarks.MarkBytes;
            }
        }

        // ---- 扩展段（一个块） ----
        byte[]? extSec = null;
        if (extData != null)
        {
            int segLen = 12 + 12 + extData.Length;   // 头(12) + 块表(12) + 数据
            extSec = new byte[4 + segLen];
            WriteBe32(extSec, 0, (uint)segLen);
            WriteBe32(extSec, 4, 12 + 12);            // data_block_start_address
            extSec[8] = 0; extSec[9] = 0; extSec[10] = 0;
            extSec[11] = 1;                           // number_of_entries
            WriteBe16(extSec, 12, extId1);
            WriteBe16(extSec, 14, extId2);            // 扩展块 id1.id2
            WriteBe32(extSec, 16, (uint)(12 + 12));   // addr
            WriteBe32(extSec, 20, (uint)extData.Length);
            Buffer.BlockCopy(extData, 0, extSec, 24, extData.Length);
        }

        // ---- 总装 ----
        const int appInfoLen = 16;                    // length 字段值（不含自身 4 字节）
        int listPos = 40 + 4 + appInfoLen;   // MPLS 头 40 + AppInfo 20 = 60
        int markPos = markSec != null ? listPos + list.Length : 0;
        int extPos = extSec != null ? (markPos > 0 ? markPos + markSec!.Length : listPos + list.Length) : 0;
        int total = listPos + list.Length + (markSec?.Length ?? 0) + (extSec?.Length ?? 0);

        var file = new byte[total];
        file[0] = (byte)'M'; file[1] = (byte)'P'; file[2] = (byte)'L'; file[3] = (byte)'S';
        file[4] = (byte)'0'; file[5] = (byte)'3'; file[6] = (byte)'0'; file[7] = (byte)'0';
        WriteBe32(file, 8, (uint)listPos);
        WriteBe32(file, 12, (uint)markPos);
        WriteBe32(file, 16, (uint)extPos);
        // AppInfoPlayList：length=16，其余全 0（reserved/playback_type/playback_count/UO/random/still）
        WriteBe32(file, 40, appInfoLen);
        Buffer.BlockCopy(list, 0, file, listPos, list.Length);
        if (markSec != null) Buffer.BlockCopy(markSec, 0, file, markPos, markSec.Length);
        if (extSec != null) Buffer.BlockCopy(extSec, 0, file, extPos, extSec.Length);
        return file;
    }

    /// <summary>合成一个 PlayItem 块：length(2) + clip/codec/flags/in/out/UO/random/still [+ angle 块] + STN。</summary>
    private static byte[] BuildSynthPi(SynthPiSpec pi)
    {
        var stnRecords = new List<byte>
        {
            3,                                   // stream entry length
            1,                                   // stream_type = 1（PlayItem stream）
            (byte)(pi.Pid >> 8), (byte)pi.Pid,
            2,                                   // stream_attributes length
            0x1B,                                // H.264
            0x63,                                // video_format=6(1080p) + frame_rate=3(25fps)
        };
        int stnLen = 14 + stnRecords.Count;
        int angleBytes = pi.MultiAngle ? 2 + (Math.Max(1, pi.AngleCount) - 1) * 10 : 0;
        int piLen = 32 + angleBytes + 2 + stnLen;
        var block = new byte[2 + piLen];
        WriteBe16(block, 0, piLen);
        WriteAscii(block, 2, pi.Clip, 5);
        WriteAscii(block, 7, "M2TS", 4);
        block[11] = 0;                                                   // reserved
        block[12] = (byte)((pi.MultiAngle ? 0x10 : 0x00) | (pi.ConnectionCondition & 0x0F));
        block[13] = 0;                                                   // stc_id
        WriteBe32(block, 14, (uint)pi.InTime);
        WriteBe32(block, 18, (uint)pi.OutTime);
        block[30] = 0x80;                                                // random_access_flag=1
        block[31] = 0;                                                   // still_mode
        block[32] = 0; block[33] = 0;                                    // still_time
        int q = 34;
        if (pi.MultiAngle)
        {
            block[q++] = (byte)Math.Max(1, pi.AngleCount);
            block[q++] = 0;
            for (int a = 1; a < Math.Max(1, pi.AngleCount); a++)
            {
                WriteAscii(block, q, "00001", 5);
                WriteAscii(block, q + 5, "M2TS", 4);
                block[q + 9] = 0;
                q += 10;
            }
        }
        WriteBe16(block, q, stnLen);
        WriteBe16(block, q + 2, 0);               // reserved
        block[q + 4] = 1;                          // num_video
        for (int k = 5; k < 8; k++) block[q + 4 + k] = 0;
        for (int k = 0; k < 4; k++) block[q + 12 + k] = 0;   // reserved
        int r = q + 16;
        foreach (var b in stnRecords) block[r++] = b;
        return block;
    }

    /// <summary>合成一个 Base SubPath（type 3，1 个 SubPlayItem）。</summary>
    private static byte[] BuildSynthSubPath(int type, string clip, long in45, long out45, int syncPi, long syncPts45)
    {
        var item = new byte[30];
        WriteBe16(item, 0, 28);                             // SubPlayItem length
        WriteAscii(item, 2, clip, 5);
        WriteAscii(item, 7, "M2TS", 4);
        // 11..15：reserved27 + connection_condition4 + is_multi_clip1 + stc_id8 → 全 0（cc=0 也允许）
        WriteBe32(item, 16, (uint)in45);
        WriteBe32(item, 20, (uint)out45);
        WriteBe16(item, 24, syncPi);
        WriteBe32(item, 26, (uint)syncPts45);

        var body = new byte[6 + item.Length];
        body[0] = 0;                                        // reserved
        body[1] = (byte)type;                               // SubPath_type
        body[2] = 0; body[3] = 0;                           // reserved + is_repeat
        body[4] = 0;                                        // reserved
        body[5] = 1;                                        // number_of_SubPlayItems
        Buffer.BlockCopy(item, 0, body, 6, item.Length);

        var sec = new byte[4 + body.Length];
        WriteBe32(sec, 0, (uint)body.Length);
        Buffer.BlockCopy(body, 0, sec, 4, body.Length);
        return sec;
    }

    /// <summary>合成 3.5（HDR 静态元数据）扩展块的数据体：length=32、sm_count=1、1 条 28 字节条目。</summary>
    private static byte[] BuildSynthStaticMetadataExt()
    {
        var data = new byte[4 + 4 + 28];
        WriteBe32(data, 0, 32);      // length
        data[4] = 1;                 // number_of_ext_static_metadata
        // 5..7 reserved, 8..35 一条静态元数据（内容不重要，测试只关心原样保留）
        for (int i = 8; i < data.Length; i++) data[i] = (byte)(i * 7);
        return data;
    }

    private static string NewTrimDir(string tempDir, string tag)
    {
        var dir = Path.Combine(tempDir, "V_" + tag);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>一次单 PI 裁切测试的素材 / 结果。</summary>
    private sealed class TrimCase
    {
        public string SrcMpls = "";
        public string DstMpls = "";
        public string ClpiDir = "";
        public string ClpiPath = "";
        public TrimResult Result = null!;
        public byte[] SrcBytes = Array.Empty<byte>();
        public byte[] DstBytes = Array.Empty<byte>();
    }

    /// <summary>
    /// 建一套单 PI 裁切素材：PI 00001 in=0 / out=450000（10s），CLPI EP_map 入口点每 512ms 一个，
    /// 6 条 mark（0 / 512ms / 1024ms / 2s / 9.977s / 10s=出点），然后执行裁切并返回结果。
    /// </summary>
    private static TrimCase RunSinglePiTrim(string tempDir, string tag, long startMs, long endMs,
                                            IReadOnlyList<(int Type, int Pi, long Ts45, ushort Pid, long Dur45)>? marks = null)
    {
        var dir = NewTrimDir(tempDir, tag);
        var clpiDir = Path.Combine(dir, "CLIPINF");
        Directory.CreateDirectory(clpiDir);
        var clpiPath = Path.Combine(clpiDir, "00001.clpi");
        WriteSyntheticClpi(clpiPath,
            Enumerable.Range(0, 21).Select(k => (Pts: (long)k * SynthEpStep90k, Spn: (long)k)).ToList());

        marks ??= new (int, int, long, ushort, long)[]
        {
            (1, 0, 0, PlaylistMarks.NoPid, 0),
            (1, 0, 23040, PlaylistMarks.NoPid, 0),        // 512 ms
            (1, 0, 46080, PlaylistMarks.NoPid, 0),        // 1024 ms
            (1, 0, 90000, PlaylistMarks.NoPid, 0),        // 2 s
            (1, 0, 449000, PlaylistMarks.NoPid, 0),       // 9.977 s（片尾后）
            (1, 0, 450000, PlaylistMarks.NoPid, 0),       // 恰好是原出点（应删除）
        };
        var srcMpls = Path.Combine(dir, "00001.mpls");
        File.WriteAllBytes(srcMpls, BuildSynthMpls(new[] { new SynthPiSpec { Clip = "00001", OutTime = 450000 } }, marks));
        var dstMpls = Path.Combine(dir, "out.mpls");
        var res = MplsTrim.Trim(srcMpls, dstMpls, clpiDir, startMs, endMs, null);
        return new TrimCase
        {
            SrcMpls = srcMpls,
            DstMpls = dstMpls,
            ClpiDir = clpiDir,
            ClpiPath = clpiPath,
            Result = res,
            SrcBytes = File.ReadAllBytes(srcMpls),
            DstBytes = File.ReadAllBytes(dstMpls),
        };
    }

    // ================================================================ 通用小工具

    private static void WriteAscii(byte[] b, int o, string s, int n)
    {
        for (int i = 0; i < n; i++) b[o + i] = i < s.Length ? (byte)s[i] : (byte)0;
    }

    private static void WriteBe16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }

    /// <summary>断言某个操作必须抛异常，且消息里包含指定片段。</summary>
    private static void ExpectThrowContains(string what, Action action, string contains)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Must(ex.Message.Contains(contains, StringComparison.Ordinal),
                 $"{what}：异常消息里没有“{contains}”（实际：{Flatten(ex.Message)}）");
            return;
        }
        throw new CheckFailed($"{what}：没有报错（期望失败）");
    }
}
