using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 字幕自动对齐（SubtitleAligner）的自检组 X：合成数据，不调用 ffmpeg。
///   X1 已知偏移（字幕比语音提前 1234 ms）→ 互相关应算出 ≈ +1234 ms，且高置信度；
///   X2 25/23.976 帧率合成数据 → 应识别出帧率比并近似 0 偏移；
///   X3 完全无关的两套数据 → 置信度必须低、结果标记不可靠；
///   X4 用 SupShift 落盘 + 回读：每段 PTS 精确平移、SupFile/PgsReader 可读，重新对齐回到 ≈ 0。
/// </summary>
public static partial class SelfTest
{
    private static void RunSubtitleAlign(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【X】字幕自动对齐 —— 语音活动 VAD / FFT 互相关 / 帧率候选 / 置信度 / SupShift 落盘（合成数据，不调用 ffmpeg）");

        // ---------------- X1/X4 共用的合成素材：16 kHz PCM（方波语音段 + 低噪底）+ 提前 1234 ms 的 SUP
        const int totalSeconds = 240;
        const int rate = 16000;
        const long expectedShiftMs = 1234;
        var pattern = BuildSyntheticSpeechPattern(totalSeconds, seed: 7);
        var shiftedEvents = pattern
            .Select(p => new SubtitleAligner.SupEvent((p.Start - 123) * 900L, (p.End - 123) * 900L))
            .Where(e => e.End90k > e.Start90k && e.Start90k > 0)
            .ToList();
        var pcmPath = Path.Combine(tempDir, "X_speech16k.pcm");
        var supPath = Path.Combine(tempDir, "X_shift_m1234.sup");
        try
        {
            WriteSyntheticSpeechPcm(pcmPath, pattern, totalSeconds, rate);
            File.WriteAllBytes(supPath, BuildSubtitleSup(shiftedEvents));
        }
        catch (Exception ex)
        {
            c.Skip("X 字幕自动对齐", "无法写合成素材：" + ex.Message);
            return;
        }

        byte[]? vad = null;
        AlignResult? first = null;

        c.Item("X1 已知偏移 +1234ms：PCM→VAD→字幕事件→FFT 互相关应算出 ≈ +1234ms 且高置信度", () =>
        {
            var warnings = new List<string>();
            vad = SubtitleAligner.BuildSpeechVadFromPcm(pcmPath, out var stats, warnings);
            Must(vad.Length == totalSeconds * SubtitleAligner.SampleRate,
                 $"VAD 长度 {vad.Length} ≠ {totalSeconds * SubtitleAligner.SampleRate} 帧");
            Must(stats.FramesSpeech > 0, "VAD 没有检出任何语音活动");

            var events = SubtitleAligner.ReadSupEvents(supPath, out var supWarnings);
            Must(supWarnings.Count == 0, $"合成 SUP 解析出现警告：{string.Join("；", supWarnings)}");
            Must(events.Count == shiftedEvents.Count,
                 $"显示事件 {events.Count} ≠ 合成 {shiftedEvents.Count}");
            for (int i = 0; i < events.Count; i++)
            {
                Must(events[i].Start90k == shiftedEvents[i].Start90k && events[i].End90k == shiftedEvents[i].End90k,
                     $"第 {i + 1} 个显示事件时间 {events[i].Start90k}~{events[i].End90k} ≠ 合成 {shiftedEvents[i].Start90k}~{shiftedEvents[i].End90k}");
            }

            first = SubtitleAligner.AlignCore(vad, events, new AlignOptions(), null);
            Must(Math.Abs(first.OffsetMs - expectedShiftMs) <= 20,
                 $"偏移 {first.OffsetMs} ms，期望 {expectedShiftMs}±20 ms");
            Must(first.FrameRateRatio == 1.0, $"帧率比 {first.FrameRateRatio:0.000000}，期望 1.0");
            Must(first.Confidence >= 0.5, $"置信度 {first.Confidence:0.000}，期望 ≥ 0.5（真实匹配）");
            Must(first.Reliable, "X1 的高置信度结果应标记为可靠");
            Must(first.MatchedEvents >= shiftedEvents.Count * 9 / 10,
                 $"匹配事件 {first.MatchedEvents}/{first.SubtitleEvents}，期望 ≥ 90%");
            Must(first.Warnings.Count == 0, $"高置信度结果不应有警告：{string.Join("；", first.Warnings)}");
        });

        c.Item("X2 帧率检测：25/23.976 合成数据 → 帧率比 ≈ 1.042709 且偏移 ≈ 0", () =>
        {
            const int longSeconds = 900;
            double ratio = 25.0 / 23.976;
            var speech = BuildSyntheticSpeechPattern(longSeconds, seed: 11);
            var vadLong = BuildVadFromPattern(speech, longSeconds);
            // 字幕时间轴 = 语音时间轴 / ratio（模拟“为 25fps 版本制作、用在 23.976 视频上”的字幕）
            var subs = speech
                .Select(p => new SubtitleAligner.SupEvent(
                    (long)Math.Round(p.Start / ratio) * 900L,
                    (long)Math.Round(p.End / ratio) * 900L))
                .Where(e => e.End90k > e.Start90k)
                .ToList();

            var detected = SubtitleAligner.AlignCore(vadLong, subs, new AlignOptions(), null);
            Must(Math.Abs(detected.FrameRateRatio - ratio) <= 0.0015,
                 $"帧率比 {detected.FrameRateRatio:0.000000}，期望 {ratio:0.000000}±0.0015");
            Must(Math.Abs(detected.OffsetMs) <= 60, $"偏移 {detected.OffsetMs} ms，期望 0±60 ms");
            Must(detected.Confidence >= 0.5, $"置信度 {detected.Confidence:0.000}，期望 ≥ 0.5");

            // 关闭帧率候选时同数据应明显更差（证明帧率比不是碰巧选中的）
            var without = SubtitleAligner.AlignCore(vadLong, subs, new AlignOptions { TryFrameRates = false }, null);
            Must(without.FrameRateRatio == 1.0, $"关闭帧率候选后帧率比 {without.FrameRateRatio} ≠ 1.0");
            Must(detected.Confidence > without.Confidence + 0.1,
                 $"开帧率候选置信度 {detected.Confidence:0.000} 未明显优于关闭时 {without.Confidence:0.000}");
        });

        c.Item("X3 置信度阈值：完全不相关的数据 → 置信度低、明确标记不可靠", () =>
        {
            const int seconds = 300;
            var speechA = BuildSyntheticSpeechPattern(seconds, seed: 21);
            var speechB = BuildSyntheticSpeechPattern(seconds, seed: 22);
            var vadA = BuildVadFromPattern(speechA, seconds);
            var subsB = speechB.Select(p => new SubtitleAligner.SupEvent(p.Start * 900L, p.End * 900L)).ToList();
            var opt = new AlignOptions();
            var r = SubtitleAligner.AlignCore(vadA, subsB, opt, null);
            Must(r.Confidence < opt.MinConfidence,
                 $"无关数据置信度 {r.Confidence:0.000} 不应达到阈值 {opt.MinConfidence:0.000}");
            Must(!r.Reliable, "无关数据不应标记为可靠");
            Must(r.Warnings.Any(w => w.Contains("不可靠")), "低置信度结果必须在 Warnings 里明确写“不可靠”");
        });

        c.Item("X4 --apply 落盘：SupShift 平移后 PTS 精确 +偏移、回读可解析，重新对齐回到 ≈ 0", () =>
        {
            Must(vad != null && first != null, "X1 未产出对齐结果，无法测试落盘");
            var outPath = Path.Combine(tempDir, "X_applied.sup");
            var shift = SupShift.Shift(supPath, outPath, first.OffsetMs);
            Must(shift.DroppedDisplaySets == 0 && shift.DroppedSegments == 0,
                 $"正偏移不应丢弃显示集 / 段（丢弃 {shift.DroppedDisplaySets} 组 / {shift.DroppedSegments} 段）");

            var srcRecs = ReadSupRecords(File.ReadAllBytes(supPath));
            var outRecs = ReadSupRecords(File.ReadAllBytes(outPath));
            Must(outRecs.Count == srcRecs.Count, $"回读段数 {outRecs.Count} ≠ 源 {srcRecs.Count}");
            long delta = first.OffsetMs * 90;
            for (int i = 0; i < srcRecs.Count; i++)
            {
                Must(outRecs[i].Pts == srcRecs[i].Pts + delta,
                     $"第 {i + 1} 段 PTS {outRecs[i].Pts} ≠ 源 {srcRecs[i].Pts} + {delta}");
                Must(outRecs[i].Type == srcRecs[i].Type, $"第 {i + 1} 段类型变了");
                Must(BytesEqual(outRecs[i].Segment, srcRecs[i].Segment), $"第 {i + 1} 段字节被改动");
            }

            var sup = SupFile.Load(outPath);
            Must(sup.Valid, "SupFile 回读判为无效：" + string.Join("；", sup.Warnings));
            Must(sup.SegmentCount == srcRecs.Count, $"SupFile 段数 {sup.SegmentCount} ≠ {srcRecs.Count}");
            Must(sup.FirstPts == srcRecs[0].Pts + delta, $"SupFile 首段 PTS {sup.FirstPts} ≠ 期望 {srcRecs[0].Pts + delta}");
            var pgs = PgsReader.Read(outPath);
            Must(pgs.DisplaySets.Count > 0 && pgs.Warnings.Count == 0,
                 $"PgsReader 回读 {pgs.DisplaySets.Count} 个显示集 / {pgs.Warnings.Count} 条警告");

            var appliedEvents = SubtitleAligner.ReadSupEvents(outPath, out var warnings2);
            Must(warnings2.Count == 0, "落盘后 SUP 解析出现警告：" + string.Join("；", warnings2));
            Must(appliedEvents.Count == shiftedEvents.Count,
                 $"落盘后显示事件 {appliedEvents.Count} ≠ {shiftedEvents.Count}");
            var again = SubtitleAligner.AlignCore(vad!, appliedEvents, new AlignOptions(), null);
            Must(Math.Abs(again.OffsetMs) <= 20,
                 $"落盘 +{first.OffsetMs} ms 后重新对齐偏移 {again.OffsetMs} ms，期望 0±20 ms");
            Must(again.Confidence >= 0.5, $"落盘后重新对齐置信度 {again.Confidence:0.000}，期望 ≥ 0.5");
        });
    }

    /// <summary>合成“语音段”模式（100 Hz 采样格）：1.0~3.0 s 语音 + 0.8~3.5 s 间隔，确定性伪随机。</summary>
    private static List<(int Start, int End)> BuildSyntheticSpeechPattern(int totalSeconds, int seed)
    {
        var rnd = new Random(seed);
        int totalFrames = totalSeconds * 100;
        var list = new List<(int Start, int End)>();
        int t = 300;   // 3 s 处开始
        while (t < totalFrames - 250)
        {
            int end = Math.Min(totalFrames - 1, t + rnd.Next(100, 301));
            if (end - t >= 50) list.Add((t, end));
            t = end + rnd.Next(80, 351);
        }
        return list;
    }

    /// <summary>按语音段模式生成 100 Hz 的 0/1 VAD 序列（X2/X3 直接喂 AlignCore，避免 PCM 合成开销）。</summary>
    private static byte[] BuildVadFromPattern(IReadOnlyList<(int Start, int End)> pattern, int totalSeconds)
    {
        var vad = new byte[totalSeconds * 100];
        foreach (var p in pattern)
        {
            int end = Math.Min(vad.Length, p.End);
            for (int i = Math.Max(0, p.Start); i < end; i++) vad[i] = 1;
        }
        return vad;
    }

    /// <summary>
    /// 合成 16 kHz 单声道 s16le PCM：语音段用方波（RMS≈0.3），非语音段用确定性低噪（RMS≈0.001）。
    /// 只用能量 VAD 就能稳定分出语音/非语音，不依赖 ffmpeg。
    /// </summary>
    private static void WriteSyntheticSpeechPcm(string path, IReadOnlyList<(int Start, int End)> pattern,
        int totalSeconds, int sampleRate)
    {
        int frames = totalSeconds * 100;
        int samplesPerFrame = sampleRate / 100;
        var mask = BuildVadFromPattern(pattern, totalSeconds);
        var bytes = new byte[(long)frames * samplesPerFrame * 2];
        uint lcg = 2463534242u;
        double NextNoise()
        {
            lcg = lcg * 1664525u + 1013904223u;
            return (lcg >> 8) / 16777216.0 * 2.0 - 1.0;
        }

        for (int f = 0; f < frames; f++)
        {
            bool speech = mask[f] != 0;
            int baseIndex = f * samplesPerFrame;
            for (int j = 0; j < samplesPerFrame; j++)
            {
                double v = speech
                    ? (((baseIndex + j) & 1) == 0 ? 0.30 : -0.30)
                    : NextNoise() * 0.0018;
                short s = (short)Math.Clamp(v * 32767.0, -32768, 32767);
                int o = (baseIndex + j) * 2;
                bytes[o] = (byte)(s & 0xFF);
                bytes[o + 1] = (byte)((s >> 8) & 0xFF);
            }
        }
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>
    /// 合成一个结构完整的 SUP：每个显示事件 = 画字显示集（PCS 1 个对象 + WDS + PDS + ODS + END）
    /// + 清屏显示集（PCS 0 个对象 + END），PTS 按事件时间，DTS 留 0。
    /// </summary>
    private static byte[] BuildSubtitleSup(IReadOnlyList<SubtitleAligner.SupEvent> events)
    {
        var all = new List<byte>(events.Count * 200);
        var pcsDraw = new byte[19];
        pcsDraw[0] = 0x07; pcsDraw[1] = 0x80;   // 1920
        pcsDraw[2] = 0x04; pcsDraw[3] = 0x38;   // 1080
        pcsDraw[4] = 0x10;                      // 23.976
        pcsDraw[7] = 0x80;                      // composition_state = EpochStart
        pcsDraw[9] = 0x00;                      // palette_id
        pcsDraw[10] = 0x01;                     // 1 个 composition object
        // object_id = 0，window_id = 0，其余标志/位置为 0
        var wds = new byte[10];                 // 1 个 window
        var pds = new byte[12];                 // palette 0 + 2 项
        pds[2] = 0x00; pds[3] = 16; pds[4] = 128; pds[5] = 128; pds[6] = 255;   // 索引 0 白
        pds[7] = 0xFF; pds[8] = 16; pds[9] = 128; pds[10] = 128; pds[11] = 0;   // 索引 0xFF 透明
        var ods = new byte[15];
        ods[0] = 0x00; ods[1] = 0x00;           // object_id = 0
        ods[2] = 0x00;                          // version
        ods[3] = 0xC0;                          // first + last
        ods[4] = 0x00; ods[5] = 0x00; ods[6] = 0x04;   // 4 字节 RLE 数据
        ods[7] = 0x00; ods[8] = 0x02;           // width  = 2
        ods[9] = 0x00; ods[10] = 0x02;          // height = 2
        ods[11] = 0x40; ods[12] = 0x00; ods[13] = 0x40; ods[14] = 0x00;

        var pcsClear = new byte[11];
        pcsClear[0] = 0x07; pcsClear[1] = 0x80;
        pcsClear[2] = 0x04; pcsClear[3] = 0x38;
        pcsClear[4] = 0x10;
        // composition_state = 0（Normal）、palette_update = 0、palette_id = 0、0 个对象

        foreach (var e in events)
        {
            AppendSupRec(all, e.Start90k, 0x16, pcsDraw);
            AppendSupRec(all, e.Start90k, 0x17, wds);
            AppendSupRec(all, e.Start90k, 0x14, pds);
            AppendSupRec(all, e.Start90k, 0x15, ods);
            AppendSupRec(all, e.Start90k, 0x80, Array.Empty<byte>());
            AppendSupRec(all, e.End90k, 0x16, pcsClear);
            AppendSupRec(all, e.End90k, 0x80, Array.Empty<byte>());
        }
        return all.ToArray();
    }

    /// <summary>追加一条 SUP 记录：PG + PTS(4) + DTS(4) + type + size(2) + data。</summary>
    private static void AppendSupRec(List<byte> output, long pts, byte type, byte[] data)
    {
        output.Add(0x50);
        output.Add(0x47);
        for (int shift = 24; shift >= 0; shift -= 8) output.Add((byte)((pts >> shift) & 0xFF));
        for (int shift = 24; shift >= 0; shift -= 8) output.Add(0x00);   // DTS 0 = 未设置
        output.Add(type);
        output.Add((byte)(data.Length >> 8));
        output.Add((byte)(data.Length & 0xFF));
        output.AddRange(data);
    }
}
