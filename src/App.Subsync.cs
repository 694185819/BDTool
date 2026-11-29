using System.Globalization;
using System.IO;
using System.Text;
using BDTool.Engine;

namespace BDTool;

/// <summary>
/// `--subsync`（字幕自动对齐）的 CLI 实现：调用 <see cref="SubtitleAligner"/> 算偏移/帧率比/置信度，
/// 只写报告；带 --apply 时再用 <see cref="SupShift"/> 整体平移落盘并回读自检。
/// </summary>
public partial class App
{
    /// <summary>
    /// `--subsync &lt;m2ts&gt; &lt;输入SUP&gt; &lt;报告&gt; [--apply &lt;输出SUP&gt;] [--max-offset 120] [--min-confidence 0.3] [--no-framerate] [--ignore-framerate]`
    /// 退出码：0 = 结果可靠（若 --apply 则已落盘并回读通过）；2 = 计算失败 / 置信度不足 / 拒绝落盘。
    /// </summary>
    private void RunSubSync(string[] args)
    {
        var sb = new StringBuilder();
        var reportPath = args[3];
        int exit = 0;
        try
        {
            var m2ts = args[1];
            var supPath = args[2];
            var opt = new AlignOptions();
            string? applyPath = null;
            bool ignoreFrameRate = false;

            for (int i = 4; i < args.Length; i++)
            {
                var original = args[i];
                var a = original;
                string? val = null;
                int eq = a.IndexOf('=');
                if (eq > 0)
                {
                    val = a[(eq + 1)..];
                    a = a[..eq];
                }

                string TakeValue(string name)
                {
                    if (val != null) return val;
                    if (i + 1 >= args.Length) throw new InvalidDataException($"{name} 缺少取值");
                    return args[++i];
                }

                switch (a.ToLowerInvariant())
                {
                    case "--apply":
                        if (applyPath != null) throw new InvalidDataException("--apply 只能给一次");
                        if (val == null) applyPath = TakeValue(a);
                        else applyPath = val;
                        break;
                    case "--max-offset":
                    {
                        var argText = TakeValue(a);
                        if (!double.TryParse(argText, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxOffset)
                            || maxOffset <= 0 || maxOffset > 3600)
                            throw new InvalidDataException($"--max-offset 的值 \"{argText}\" 必须是 0~3600 之间的秒数");
                        opt.MaxOffsetSec = maxOffset;
                        break;
                    }
                    case "--min-confidence":
                    {
                        var argText = TakeValue(a);
                        if (!double.TryParse(argText, NumberStyles.Float, CultureInfo.InvariantCulture, out double minConf)
                            || minConf < 0 || minConf > 1)
                            throw new InvalidDataException($"--min-confidence 的值 \"{argText}\" 必须是 0~1 之间的数");
                        opt.MinConfidence = minConf;
                        break;
                    }
                    case "--no-framerate":
                        if (val != null) throw new InvalidDataException("--no-framerate 是开关，不接受取值");
                        opt.TryFrameRates = false;
                        break;
                    case "--ignore-framerate":
                        if (val != null) throw new InvalidDataException("--ignore-framerate 是开关，不接受取值");
                        ignoreFrameRate = true;
                        break;
                    default:
                        throw new InvalidDataException(
                            $"无法识别的参数：{original}（可用：--apply / --max-offset / --min-confidence / --no-framerate / --ignore-framerate）");
                }
            }

            sb.AppendLine("== 字幕自动对齐（外挂 SUP ↔ m2ts 音轨） ==");
            sb.AppendLine($"视频：{m2ts}");
            sb.AppendLine($"字幕：{supPath}");
            sb.AppendLine($"参数：搜索窗 ±{opt.MaxOffsetSec:0.###} s；置信度阈值 {opt.MinConfidence:0.###}；"
                          + $"帧率候选 {(opt.TryFrameRates ? "7 组（1.0 / 24:23.976 / 25:23.976 / 25:24 及反向）" : "关闭")}"
                          + (applyPath != null ? $"；落盘 {applyPath}" : "；只算不写"));
            sb.AppendLine();

            var supInfo = SupFile.Load(supPath);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var processLog = new List<string>();
            var r = SubtitleAligner.Align(m2ts, supPath, opt, line =>
            {
                processLog.Add(line);
                Console.WriteLine(line);
            });
            sw.Stop();

            // ---- 结论 ----
            sb.AppendLine("== 结论 ==");
            sb.AppendLine($"建议偏移：{SubtitleAligner.FormatSignedMs(r.OffsetMs)} ms"
                          + $"（{(r.OffsetMs == 0 ? "无需平移" : r.OffsetMs > 0 ? "字幕整体延后" : "字幕整体提前")}；"
                          + $"等价 {r.OffsetMs * 90L:+#;-#;0} ticks @90kHz）");
            sb.AppendLine($"帧率比：{r.FrameRateRatio:0.000000}"
                          + (r.FrameRateRatio == 1.0 ? "（不需要改帧率）" : "（把字幕时间轴乘该倍率后再平移）"));
            sb.AppendLine($"置信度：{r.Confidence:0.000}（阈值 {opt.MinConfidence:0.000}）→ "
                          + (r.Reliable ? "可靠 ✓" : "不可靠 ⚠ 不要直接采用这个偏移"));
            sb.AppendLine($"方法：{r.Method}（100 Hz 栅格；互相关 = 音轨语音活动 ⊗ 字幕显示活动）");
            sb.AppendLine();

            // ---- 证据 ----
            sb.AppendLine("== 实测证据 ==");
            sb.AppendLine($"字幕：{supInfo.SegmentCount:N0} 段 / 显示事件 {r.SubtitleEvents:N0} 个；"
                          + $"时间 {PlaylistMarks.FormatTime(supInfo.FirstPts)} ~ {PlaylistMarks.FormatTime(supInfo.LastPts)}"
                          + $"（{(supInfo.FirstPts < 0 ? "?" : "")}{supInfo.FrameRateText} fps；"
                          + $"SupFile {(supInfo.Valid ? "VALID" : "INVALID")}，{supInfo.ResolutionText}）");
            sb.AppendLine($"字幕显示活动占比：{r.SubtitleCoverage:0.0%}（100 Hz 栅格上字幕事件覆盖的帧占比）");
            sb.AppendLine($"音轨：{r.AudioSeconds:0.0} s；语音活动占比 {r.AudioCoverage:0.0%}"
                          + $"（10 ms 帧 RMS：噪声底 {r.VadFloorDb:0.0} dBFS / 阈值 {r.VadThresholdDb:0.0} dBFS / 响度 {r.VadLoudDb:0.0} dBFS）");
            sb.AppendLine($"互相关：搜索候选偏移 {r.SearchSamples:N0} 个（10 ms 栅格）；"
                          + $"峰值/平均 = {r.ScoreRatio:0.00}（峰值 {r.PeakScore:0.00}，平均 |值| {r.MeanAbsScore:0.00}），峰值显著性 z = {r.ZScore:0.0}σ");
            double matchedPct = r.SubtitleEvents > 0 ? 100.0 * r.MatchedEvents / r.SubtitleEvents : 0;
            sb.AppendLine($"匹配事件：{r.MatchedEvents:N0} / {r.SubtitleEvents:N0}（{matchedPct:0.0}%）"
                          + " —— 按建议偏移平移后，与语音活动重叠 ≥50% 的字幕事件数");
            if (supInfo.Valid && supInfo.FirstPts >= 0)
            {
                sb.AppendLine($"应用后字幕时间：{PlaylistMarks.FormatTime(supInfo.FirstPts + r.OffsetMs * 90L)} ~ "
                              + $"{PlaylistMarks.FormatTime(supInfo.LastPts + r.OffsetMs * 90L)}");
            }
            sb.AppendLine($"偏移搜索边界：{(r.PeakAtSearchBoundary ? $"是（±{opt.MaxOffsetSec:0.#} s，真实偏移可能更大）" : "否")}");
            sb.AppendLine();

            // ---- 候选 ----
            sb.AppendLine("== 候选（供选择） ==");
            if (r.Alternatives.Count == 0)
            {
                sb.AppendLine("（无其它候选）");
            }
            else
            {
                foreach (var alt in r.Alternatives) sb.AppendLine("  · " + alt);
                sb.AppendLine("  提示：主峰与次峰置信度接近时优先采用偏移为 0/较小的那个；帧率比 ≠ 1 时先用 --apply 验证再决定。");
            }
            sb.AppendLine();

            // ---- 处理过程 ----
            sb.AppendLine("== 处理过程 ==");
            foreach (var line in processLog) sb.AppendLine("  " + line);
            sb.AppendLine($"总用时 {sw.Elapsed.TotalSeconds:0.0} s");
            sb.AppendLine();

            // ---- 落盘 ----
            bool applied = false;
            if (applyPath != null)
            {
                sb.AppendLine("== 应用（SupShift 整体平移） ==");
                if (!r.Reliable)
                {
                    sb.AppendLine($"⚠ 置信度 {r.Confidence:0.000} 低于阈值 {opt.MinConfidence:0.000}：结果不可靠，拒绝 --apply 落盘（报告仅供参考）");
                    exit = 2;
                }
                else if (r.FrameRateRatio != 1.0 && !ignoreFrameRate)
                {
                    sb.AppendLine($"⚠ 检测到帧率比 {r.FrameRateRatio:0.000000} ≠ 1：SupShift 只能整体平移，拒绝落盘。");
                    sb.AppendLine("  如需只应用偏移，可加 --ignore-framerate；如需改帧率，请先按该倍率重排字幕时间轴再平移。");
                    exit = 2;
                }
                else
                {
                    var shift = SupShift.Shift(supPath, applyPath, r.OffsetMs);   // 内含回读自检，失败不留半成品
                    var backSets = PgsReader.ReadDisplaySets(applyPath, out var backWarnings);
                    var backInfo = SupFile.Load(applyPath);
                    sb.AppendLine($"输出：{applyPath}");
                    sb.AppendLine($"段数：写出 {shift.WrittenSegments:N0} / 源 {shift.TotalSegments:N0}；"
                                  + $"显示集：写出 {shift.TotalDisplaySets - shift.DroppedDisplaySets:N0} / 源 {shift.TotalDisplaySets:N0}"
                                  + (shift.DroppedDisplaySets > 0 ? $"（整组丢弃 {shift.DroppedDisplaySets:N0} 个）" : ""));
                    sb.AppendLine($"时间轴：{PlaylistMarks.FormatTime(shift.OriginalFirstPts)} ~ {PlaylistMarks.FormatTime(shift.OriginalLastPts)}"
                                  + $" → {PlaylistMarks.FormatTime(shift.FirstPts)} ~ {PlaylistMarks.FormatTime(shift.LastPts)}");
                    sb.AppendLine($"回读：PgsReader 显示集 {backSets.Count:N0}（警告 {backWarnings.Count}）；"
                                  + $"SupFile {(backInfo.Valid ? "VALID" : "INVALID")}，{backInfo.ResolutionText}，"
                                  + $"{backInfo.SegmentCount:N0} 段，时长 {backInfo.DurationSeconds:F2} s");
                    if (!backInfo.Valid)
                    {
                        sb.AppendLine("⚠ 回读 SupFile 判为无效：落盘结果不可用");
                        exit = 2;
                    }
                    else if (shift.DroppedDisplaySets == 0 && supInfo.FirstPts >= 0 && r.OffsetMs != 0)
                    {
                        long expected = supInfo.FirstPts + r.OffsetMs * 90L;
                        bool ok = backInfo.FirstPts == expected;
                        sb.AppendLine($"自检：首段 PTS {backInfo.FirstPts} {(ok ? "==" : "≠")} 原 {supInfo.FirstPts} + 偏移 {r.OffsetMs * 90L} = {expected}"
                                      + (ok ? " ✓" : " ✗"));
                        if (!ok) exit = 2;
                    }
                    if (shift.DroppedDisplaySets > 0)
                        sb.AppendLine("⚠ 负偏移把时间 0 之前的最早显示集整组丢弃（PCS 与同组 WDS/PDS/ODS 一起丢，不会残留半组）");
                    if (r.FrameRateRatio != 1.0 && ignoreFrameRate)
                        sb.AppendLine($"⚠ 帧率比 {r.FrameRateRatio:0.000000} 未应用：按 --ignore-framerate 只做了整体平移");
                    applied = exit == 0;
                }
                sb.AppendLine();
            }

            // ---- 警告 ----
            if (r.Warnings.Count > 0)
            {
                sb.AppendLine("== 警告 ==");
                foreach (var w in r.Warnings) sb.AppendLine("  ⚠ " + w);
                sb.AppendLine();
            }

            if (!r.Reliable)
            {
                sb.AppendLine("结论：置信度不足，本次结果不可靠。建议换更长的片子/含对话的音轨，或先手动粗调后再试。");
                exit = 2;
            }
            else
            {
                sb.AppendLine("结论：结果可靠" + (applyPath != null
                    ? (applied ? "，已按建议偏移落盘并通过回读自检。" : "；但落盘被拒绝（原因见上）。")
                    : "；加 --apply <输出SUP> 可直接落盘。"));
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        var text = sb.ToString();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text);
        Shutdown(exit);
    }
}
