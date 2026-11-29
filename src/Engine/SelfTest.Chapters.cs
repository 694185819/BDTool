using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 【W】章节自动生成（<see cref="SceneScan"/> / <see cref="ChapterGenerator"/>）的合成数据自检：
/// ffmpeg 黑场/静音/scene 输出解析与"黑场结束 + 紧随的静音结束"配对、最小间隔合并、
/// 吸附 EP_map 入口点与同一入口点去重、作业文件被 PlaylistMarks 读写闭环、首章 00:00:00 与偏移。
/// 全部为合成数据（不调用 ffmpeg、不依赖真实盘），秒级。
/// </summary>
public static partial class SelfTest
{
    private static void RunAutoChapters(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【W】章节自动生成（SceneScan 解析 + ChapterGenerator 吸附/去重/最小间隔 + 作业文件 + 首章偏移）");

        // ---------------------------------------------------------------- W1
        c.Item("W1 黑场/静音/scene 输出解析：合成 ffmpeg 文本 → 区间、配对、去重", () =>
        {
            // 两种 ffmpeg 空格风格（black_start:4199 与 black_start: 4199）都要能解析
            const string blackText =
                "# 合成 blackdetect 输出\n"
                + "[Parsed_blackdetect_0 @ 0x1] black_start:4199 black_end:4200.167833 black_duration:1.167833\n"
                + "[Parsed_blackdetect_0 @ 0x2] black_start: 4213.014 black_end: 4214.015 black_duration: 1.001\n"
                + "[Parsed_blackdetect_0 @ 0x3] black_start:4663.5 black_end:4668.5 black_duration:5\n";
            var black = SceneScan.ParseBlackDetect(blackText);
            Must(black.Count == 3, $"黑场区间解析 {black.Count} 段，期望 3");
            Must(Math.Abs(black[0].StartSec - 4199) < 1e-9 && Math.Abs(black[0].EndSec - 4200.167833) < 1e-6,
                 $"第 1 段黑场 {black[0]}，期望 4199~4200.167833");
            Must(Math.Abs(black[1].StartSec - 4213.014) < 1e-6 && Math.Abs(black[1].EndSec - 4214.015) < 1e-6,
                 $"带空格格式的第 2 段黑场 {black[1]}，期望 4213.014~4214.015（解析器要容忍冒号后的空格）");
            Must(Math.Abs(black[2].EndSec - 4668.5) < 1e-9, $"第 3 段黑场结束 {black[2].EndSec}，期望 4668.5");

            const string silenceText =
                "[Parsed_silencedetect_0 @ 0x4] silence_start: 4199\n"
                + "[Parsed_silencedetect_0 @ 0x4] silence_end: 4217.789125 | silence_duration: 18.789125\n"
                + "[Parsed_silencedetect_0 @ 0x5] silence_start: 4213.5\n"
                + "[Parsed_silencedetect_0 @ 0x5] silence_end: 4214.2 | silence_duration: 0.7\n";
            var silence = SceneScan.ParseSilenceDetect(silenceText);
            Must(silence.Count == 2, $"静音区间解析 {silence.Count} 段，期望 2");
            Must(Math.Abs(silence[0].StartSec - 4199) < 1e-9 && Math.Abs(silence[0].EndSec - 4217.789125) < 1e-6,
                 $"第 1 段静音 {silence[0]}，期望 4199~4217.789125");
            Must(Math.Abs(silence[1].EndSec - 4214.2) < 1e-6, $"第 2 段静音结束 {silence[1].EndSec}，期望 4214.2");

            const string sceneText =
                "frame:100   pts:189000000   pts_time:2100\n"
                + "lavfi.scene_score=0.850000\n"
                + "frame:200   pts:189900000   pts_time:2110\n"
                + "lavfi.scene_score=0.450000\n";
            var cuts = SceneScan.ParseSceneCuts(sceneText);
            Must(cuts.Count == 2, $"scene 分数解析 {cuts.Count} 个，期望 2");
            Must(Math.Abs(cuts[0].TimeSec - 2100) < 1e-9 && Math.Abs(cuts[0].Score - 0.85) < 1e-9,
                 $"第 1 个 scene 切点 ({cuts[0].TimeSec}, {cuts[0].Score})，期望 (2100, 0.85)");

            // 配对与去重：黑场 10~12 / 20~21；静音 10.5~12.2 / 20.2~21.1；scene 21.3；孤立静音 40~41
            var merged = SceneScan.MergeCandidates(
                new[] { new SceneInterval(10, 12), new SceneInterval(20, 21) },
                new[] { new SceneInterval(10.5, 12.2), new SceneInterval(20.2, 21.1), new SceneInterval(40, 41) },
                new[] { (21.3, 0.95), (30.0, 0.90) },
                new SceneScanOptions(),
                out int paired, out int mergedCount);

            Must(paired == 2, $"黑场+静音配对 {paired} 个，期望 2（10~12 / 20~21 各配一段静音）");
            Must(mergedCount == 1, $"去重合并 {mergedCount} 个，期望 1（scene 21.3 与配对点 21 只差 0.3s）");
            Must(merged.Count == 3, $"默认门槛下候选 {merged.Count} 个，期望 3（12 / 21 / 30；40~41 的 1 s 静音不够长）");
            Must(merged[0].Pts90k == 12 * 90000L && merged[0].Reason == "black+silence"
                 && Math.Abs(merged[0].Score - 1.0) < 1e-9,
                 $"第 1 个候选 {merged[0]}，期望 12s black+silence（切点取黑场结束=画面恢复处）");
            Must(merged[1].Pts90k == 21 * 90000L && merged[1].Reason == "black+silence",
                 $"第 2 个候选 {merged[1]}，期望 21s black+silence（scene 21.3 被它去重掉）");
            Must(merged[2].Pts90k == 30 * 90000L && merged[2].Reason == "scene", $"第 3 个候选 {merged[2]}，期望 30s scene");

            // 把门槛降到 1 s：孤立静音 40~41 也会成为候选（--silence-only-min 1）
            var mergedAll = SceneScan.MergeCandidates(
                new[] { new SceneInterval(10, 12), new SceneInterval(20, 21) },
                new[] { new SceneInterval(10.5, 12.2), new SceneInterval(20.2, 21.1), new SceneInterval(40, 41) },
                new[] { (21.3, 0.95), (30.0, 0.90) },
                new SceneScanOptions { SilenceOnlyMinDurationSec = 1.0 },
                out _, out _);
            Must(mergedAll.Count == 4, $"门槛 1 s 时候选 {mergedAll.Count} 个，期望 4");
            Must(mergedAll[^1].Pts90k == 41 * 90000L && mergedAll[^1].Reason == "silence",
                 $"最后 1 个候选 {mergedAll[^1]}，期望 41s silence");
        });

        // ---------------------------------------------------------------- W2
        c.Item("W2 候选合并：间隔小于 minGap 的合并，保留置信度高的（首章永远保留）", () =>
        {
            var dir = NewChapterDir(tempDir, "W2");
            var clpi = WriteChapterClpi(dir, "00001", 300);   // EP：0、46080、92160…（每 512 ms）
            var p102 = 200 * SynthEpStep90k;                  // 102.4 s（silence，低置信度）
            var p122 = 240 * SynthEpStep90k;                  // 122.88 s（black，高置信度）
            var p125 = 241 * SynthEpStep90k;                  // 125.184 s（scene，更低置信度）
            var cands = new List<SceneCandidate>
            {
                new() { Pts90k = p102, Reason = "silence", Score = 0.40 },
                new() { Pts90k = p122, Reason = "black", Score = 0.65 },
                new() { Pts90k = p125, Reason = "scene", Score = 0.50 },
            };

            var plan = ChapterGenerator.Generate(cands, clpi, new ChapterOptions { MinGapSec = 60 }, null);
            Must(plan.Entries.Count == 2, $"minGap=60 时章节 {plan.Entries.Count} 个，期望 2（首章 + 122.88s）");
            Must(plan.Entries[0].IsFirst && plan.Entries[0].PlaylistTicks == 0, "首章应在 0");
            Must(plan.Entries[1].PlaylistTicks == p122,
                 $"保留的章节时间 {plan.Entries[1].PlaylistTicks}，期望 {p122}（置信度 0.65 的 black 盖过 0.40 的 silence）");
            Must(plan.MergedByGap == 2, $"按最小间隔合并/丢弃 {plan.MergedByGap} 个，期望 2");
            Must(plan.Entries[1].PlaylistTicks - plan.Entries[0].PlaylistTicks >= 60 * 90000L,
                 "最终章节没有满足 60 s 最小间隔");

            // minGap=0：三个候选都在（只做同一入口点去重，不做间隔合并）
            var plan0 = ChapterGenerator.Generate(cands, clpi, new ChapterOptions { MinGapSec = 0 }, null);
            Must(plan0.Entries.Count == 4, $"minGap=0 时章节 {plan0.Entries.Count} 个，期望 4（首章 + 3 个候选）");
        });

        // ---------------------------------------------------------------- W3
        c.Item("W3 吸附与去重：吸附到最近 EP 入口点、同一入口点去重、无近点退而取前一个入口点", () =>
        {
            var dir = NewChapterDir(tempDir, "W3");
            var clpi = WriteChapterClpi(dir, "00001", 300);
            var ep100 = 100 * SynthEpStep90k;                  // 4,608,000 = 51.2 s
            var cands = new List<SceneCandidate>
            {
                new() { Pts90k = ep100 + 100, Reason = "black+silence", Score = 1.0 },
                new() { Pts90k = ep100 + 300, Reason = "silence", Score = 0.40 },
                new() { Pts90k = ep100 + 500, Reason = "scene", Score = 0.50 },
            };
            var plan = ChapterGenerator.Generate(cands, clpi, new ChapterOptions { MinGapSec = 0 }, null);
            Must(plan.Entries.Count == 2, $"同一入口点去重后章节 {plan.Entries.Count} 个，期望 2（首章 + 1）");
            Must(plan.MergedDuplicate == 2, $"同一入口点去重 {plan.MergedDuplicate} 个，期望 2");
            Must(plan.Entries[1].ClipPts90k == ep100, $"吸附后 clip PTS {plan.Entries[1].ClipPts90k}，期望 {ep100}");
            Must(plan.Entries[1].Snapped, "应标记为已吸附");
            Must(plan.Entries[1].SnapLoss90k == -100,
                 $"吸附损失 {plan.Entries[1].SnapLoss90k}，期望 -100（原候选 {ep100 + 100} 前移到入口点）");
            var eps = ChapterGenerator.ReadEpMap(clpi);
            Must(eps.Contains(plan.Entries[1].ClipPts90k), "吸附点不在 CLPI EP_map 里");
            Must(plan.Entries.All(e => e.ClipPts90k % 2 == 0), "mark 时间必须是 45kHz 的整数倍（90kHz 偶数）");

            // 入口点间隔 5.689 s（512000 tick）：候选在入口点后 2.5 s，最近点超过 2 s →
            // 退而取前一个入口点（距离 2.5 s ≤ 兜底 10 s）
            var clpi2 = WriteChapterClpi(dir, "00002", 4, startPts: 0, step: 512000);
            var far = 512000 + 225000;                          // 737,000（2.5 s 之后）
            var plan2 = ChapterGenerator.Generate(
                new List<SceneCandidate> { new() { Pts90k = far, Reason = "black", Score = 0.65 } },
                clpi2, new ChapterOptions { MinGapSec = 0, SnapMaxSec = 2, SnapFallbackSec = 10 }, null);
            Must(plan2.Entries.Count == 2, $"兜底吸附后章节 {plan2.Entries.Count} 个，期望 2");
            Must(plan2.Entries[1].ClipPts90k == 512000,
                 $"兜底吸附到 {plan2.Entries[1].ClipPts90k}，期望 512000（前一个入口点）");
            Must(plan2.Entries[1].SnapLoss90k == -225000, $"兜底吸附损失 {plan2.Entries[1].SnapLoss90k}，期望 -225000");

            // 最近点与前一个入口点都超过兜底范围 → 丢弃并记入 NoEpPoint（绝不猜时间）
            var clpi3 = WriteChapterClpi(dir, "00003", 2, startPts: 0, step: 4608000);   // 0 / 51.2 s
            var plan3 = ChapterGenerator.Generate(
                new List<SceneCandidate> { new() { Pts90k = 1000000, Reason = "scene", Score = 0.5 } },
                clpi3, new ChapterOptions { MinGapSec = 0, SnapMaxSec = 2, SnapFallbackSec = 10 }, null);
            Must(plan3.Entries.Count == 1, $"无法吸附的候选应被丢弃（章节 {plan3.Entries.Count} 个，期望只有首章）");
            Must(plan3.NoEpPoint.Count == 1, $"无 EP 入口点的候选 {plan3.NoEpPoint.Count} 个，期望 1");
        });

        // ---------------------------------------------------------------- W4
        c.Item("W4 作业文件 → PlaylistMarks：生成 / 回读 / 写入 MPLS / 再读回，时间轴逐条一致", () =>
        {
            var dir = NewChapterDir(tempDir, "W4");
            WriteChapterClpi(dir, "00001", 40);                 // EP 0~17.9 s
            var srcMpls = Path.Combine(dir, "00001.mpls");
            File.WriteAllBytes(srcMpls, BuildSynthMpls(
                new[] { new SynthPiSpec { Clip = "00001", OutTime = 450000 } }, marks: null));   // 10 s 单 PI

            var cands = new List<SceneCandidate>
            {
                new() { Pts90k = 180000, Reason = "black+silence", Score = 1.0 },    // 2 s
                new() { Pts90k = 360000, Reason = "black", Score = 0.65 },          // 4 s
            };
            var plan = ChapterGenerator.GenerateForPlaylist(
                srcMpls, "00001", dir, cands, new ChapterOptions { MinGapSec = 1 }, null);
            Must(plan.HasPlaylistContext, "应标记为有播放列表上下文");
            Must(plan.Entries.Count == 3, $"章节 {plan.Entries.Count} 个，期望 3（首章 + 2 s + 4 s）");
            Must(plan.Entries[0].PlaylistTicks == 0 && plan.Entries[0].IsFirst, "首章应在 00:00:00");

            var job = Path.Combine(dir, "chapters.txt");
            int written = ChapterGenerator.WriteJobFile(job, plan);
            Must(written == 3 && File.Exists(job), $"作业文件写出 {written} 条");

            // 作业文件必须能被“按 --marks-set 语义”解析：type / playitem / time 都在
            var lines = ChapterGenerator.ReadJobFile(job);
            Must(lines.Count == plan.Entries.Count, $"作业文件回读 {lines.Count} 行，期望 {plan.Entries.Count}");
            for (int i = 0; i < lines.Count; i++)
            {
                Must(lines[i].Type == 1, $"第 {i + 1} 行 type={lines[i].Type}，期望 1（章节点）");
                Must(lines[i].PlaylistTicks == plan.Entries[i].PlaylistTicks,
                     $"第 {i + 1} 行时间 {lines[i].PlaylistTicks}，期望 {plan.Entries[i].PlaylistTicks}");
                Must(lines[i].PlayItemId == 0, $"第 {i + 1} 行 PI={lines[i].PlayItemId}，期望 0");
            }

            // 用 PlaylistTimeline 换算成 (PI, PI 内时间)，再用 PlaylistMarks.Write 写入 → ReadSection 回读
            var timeline = PlaylistTimeline.Build(srcMpls);
            var marks = new List<Mark>();
            foreach (var line in lines)
            {
                var mapped = PlaylistMarks.FromPlaylistTicks(timeline, line.PlaylistTicks);
                Must(mapped != null, $"作业文件时间 {line.PlaylistTicks} 超出播放列表总长");
                var (pi, ts) = mapped.Value;
                marks.Add(new Mark { Type = line.Type, PlayItemId = pi, TimeTicks = ts, EsPid = line.EsPid, Duration = line.Duration });
            }

            var dstMpls = Path.Combine(dir, "out.mpls");
            var summary = PlaylistMarks.Write(srcMpls, dstMpls, marks, null);
            var back = PlaylistMarks.ReadSection(dstMpls);
            Must(back.Count == marks.Count, $"回读 mark {back.Count} 条，期望 {marks.Count}");
            Must(back.Marks.All(m => m.Type == 1), "回读的 mark 类型应全部为章节点（type=1）");
            Must(new FileInfo(dstMpls).Length - new FileInfo(srcMpls).Length == 6 + 14 * marks.Count,
                 $"文件长度应只增加 PlayListMark 段（{new FileInfo(srcMpls).Length} → {new FileInfo(dstMpls).Length}）");

            var timeline2 = PlaylistTimeline.Build(dstMpls);
            var backTimes = back.Marks
                .Select(m => PlaylistMarks.ToPlaylistTicks(timeline2, m.PlayItemId, m.TimeTicks))
                .OrderBy(x => x).ToList();
            var wantTimes = plan.Entries.Select(e => (long?)e.PlaylistTicks).OrderBy(x => x).ToList();
            Must(backTimes.SequenceEqual(wantTimes),
                 $"回读播放列表时间 [{string.Join(",", backTimes)}]，期望 [{string.Join(",", wantTimes)}]");
            _ = summary;
        });

        // ---------------------------------------------------------------- W5
        c.Item("W5 首章 00:00:00 与 --first-offset 偏移（吸附损失 / 早于偏移候选丢弃 / 不重复占同一入口点）", () =>
        {
            var dir = NewChapterDir(tempDir, "W5");
            var clpi = WriteChapterClpi(dir, "00001", 300);
            var ep4 = 4 * SynthEpStep90k;                       // 184,320 = 2.048 s
            var cands = new List<SceneCandidate>
            {
                new() { Pts90k = ep4, Reason = "black+silence", Score = 1.0 },
            };

            // 默认：首章在 00:00:00（clip 首个 EP 入口点 0）；minGap=0 → 首章 + 2.048 s 候选都在
            var p0 = ChapterGenerator.Build(cands, clpi, 0, 0);
            Must(p0.Count == 2, $"默认首章场景生成了 {p0.Count} 个 mark，期望 2（首章 + 2.048 s）");
            Must(p0[0].Type == 1 && p0[0].TimeTicks == 0, $"首章 mark {p0[0]}，期望 type=1 时间 0");
            Must(p0[0].PlayItemId == 0, $"首章 PlayItem={p0[0].PlayItemId}，期望 0");

            var plan0 = ChapterGenerator.Generate(cands, clpi, new ChapterOptions { MinGapSec = 0 }, null);
            Must(plan0.Entries[0].IsFirst && plan0.Entries[0].PlaylistTicks == 0
                 && plan0.Entries[0].ClipPts90k == 0 && plan0.Entries[0].SnapLoss90k == 0,
                 $"首章应为 00:00:00 且正好在入口点：{plan0.Entries[0].PlaylistTicks}/{plan0.Entries[0].ClipPts90k}");
            Must(plan0.Entries[0].PlaylistTicks < plan0.Entries[1].PlaylistTicks, "首章应是时间最早的一条");

            // 偏移 5 s：首章 450000 tick → 吸附到最近入口点 460800（损失 +10800）；
            // 早于首章的候选（2.048 s）被丢弃
            var p5 = ChapterGenerator.Generate(cands, clpi,
                new ChapterOptions { MinGapSec = 60, FirstChapterOffsetSec = 5 }, null);
            Must(p5.Entries.Count == 1 && p5.Entries[0].IsFirst, $"偏移 5 s 时章节 {p5.Entries.Count} 个，期望只有首章");
            Must(p5.Entries[0].PlaylistTicks == 460800,
                 $"偏移 5 s 首章时间 {p5.Entries[0].PlaylistTicks}，期望 460800（吸附到最近入口点）");
            Must(p5.Entries[0].SnapLoss90k == 10800, $"首章吸附损失 {p5.Entries[0].SnapLoss90k}，期望 10800");
            Must(p5.OutsideWindow.Count == 1, $"早于首章偏移的候选 {p5.OutsideWindow.Count} 个，期望 1");

            // 偏移正好落在入口点 2.048 s：首章与候选同点 → 去重，只留首章
            var p2 = ChapterGenerator.Generate(cands, clpi,
                new ChapterOptions { MinGapSec = 60, FirstChapterOffsetSec = 2.048 }, null);
            Must(p2.Entries.Count == 1, $"偏移与候选同点时章节 {p2.Entries.Count} 个，期望 1（首章）");
            Must(p2.Entries[0].PlaylistTicks == ep4 && p2.Entries[0].SnapLoss90k == 0,
                 $"偏移 2.048 s 首章 {p2.Entries[0].PlaylistTicks}（损失 {p2.Entries[0].SnapLoss90k}），期望 {ep4}/0");
            Must(p2.MergedDuplicate == 1, $"首章与同点候选去重 {p2.MergedDuplicate} 个，期望 1");

            // Build 的偏移参数同样生效（--marks-set 作业用）
            var m5 = ChapterGenerator.Build(cands, clpi, 60, 5);
            Must(m5.Count == 1 && m5[0].TimeTicks == 460800, $"Build 偏移 5 s：{m5.Count} 个 / {m5[0].TimeTicks}，期望 1 个 / 460800");
        });
    }

    // ================================================================ 测试素材

    private static string NewChapterDir(string tempDir, string tag)
    {
        var dir = Path.Combine(tempDir, "W_" + tag);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>写一个只含 EP_map 的最小 CLPI（入口点 = start + k×step，90kHz；step 需为 512 的整数倍）。</summary>
    private static string WriteChapterClpi(string dir, string clip, int count, long startPts = 0,
                                           long step = SynthEpStep90k)
    {
        var clpi = Path.Combine(dir, clip + ".clpi");
        WriteSyntheticClpi(clpi,
            Enumerable.Range(0, count).Select(k => (Pts: startPts + k * step, Spn: (long)k)).ToList());
        return clpi;
    }
}
