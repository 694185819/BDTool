using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// --mkac3：TrueHD（或任意 ffmpeg 能解码的音轨）→ AC-3。
/// 一条 ffmpeg 命令完成“解码 + 编码”（不落中间 WAV），结束后用 ffprobe + 本地 AC-3 解析器
/// 核对输出时长 / 帧数 / 声道 / 码率 / 文件大小；失败时把 ffmpeg stderr 摘要写进报告。
/// </summary>
public static class Ac3Creator
{
    /// <summary>AC-3 单帧 1536 样本。</summary>
    private const int SamplesPerFrame = 1536;

    /// <summary>转换失败（报告里已经写好完整过程与错误摘要，调用方直接落报告即可）。</summary>
    public sealed class CreateException : Exception
    {
        public string Report { get; }

        public CreateException(string message, string report) : base(message) => Report = report;
    }

    /// <summary>
    /// 执行转换并返回报告文本。
    /// </summary>
    /// <param name="inputPath">输入 TrueHD / MLP（或其它 ffmpeg 可解码的音频）文件</param>
    /// <param name="outputPath">输出 AC-3 裸流</param>
    /// <param name="bitrateKbps">目标码率（kbps，AC-3 规范上限 640）</param>
    /// <param name="log">进度回调（可为 null）</param>
    public static string Run(string inputPath, string outputPath, int bitrateKbps, Action<string>? log = null)
    {
        var sb = new StringBuilder();
        var sw = Stopwatch.StartNew();
        void Say(string s)
        {
            sb.AppendLine(s);
            try { log?.Invoke(s); } catch { /* 日志回调异常不影响转换 */ }
        }

        CreateException Fail(string message, List<string>? detail = null)
        {
            Say("== 失败 ==");
            Say(message);
            if (detail is { Count: > 0 })
            {
                Say("ffmpeg stderr 摘要（末 " + detail.Count + " 行）：");
                foreach (var line in detail) Say("  " + line);
            }
            return new CreateException(message, sb.ToString());
        }

        Say("== TrueHD → AC-3 ==");
        Say($"输入    : {inputPath}");
        Say($"输出    : {outputPath}");
        Say($"目标码率: {bitrateKbps} kbps（AC-3 CBR），48000 Hz");

        if (bitrateKbps < 32 || bitrateKbps > 640)
            throw Fail($"码率 {bitrateKbps} kbps 超出 AC-3 规范范围（32 ~ 640 kbps）");
        if (!File.Exists(inputPath))
            throw Fail($"输入文件不存在：{inputPath}");

        string inFull, outFull;
        try
        {
            inFull = Path.GetFullPath(inputPath);
            outFull = Path.GetFullPath(outputPath);
        }
        catch (Exception ex)
        {
            throw Fail("路径非法：" + ex.Message);
        }
        if (string.Equals(inFull, outFull, StringComparison.OrdinalIgnoreCase))
            throw Fail("输出路径与输入相同——不能覆盖源素材");

        // ---- 源参数：优先用本地 TrueHD 解析器（1~2 秒，能给出精确帧数/时长） ----
        double srcDuration = -1;
        int srcChannels = 0, srcSampleRate = 0;
        try
        {
            if (TrueHdFile.LooksLikeTrueHd(inFull))
            {
                var h = TrueHdFile.Load(inFull);
                srcDuration = h.DurationSeconds;
                srcChannels = h.Channels;
                srcSampleRate = h.SampleRate;
                Say($"源信息  : {h.FormatText} {h.Frames.Count:N0} 帧 / {h.SampleRate} Hz / {h.Channels} ch / {h.BitDepth} bit"
                    + $" / 时长 {Hms(h.DurationSeconds)} / {Mb(new FileInfo(inFull).Length)}"
                    + (h.Resyncs > 0 ? $"（重新对齐 {h.Resyncs} 次）" : ""));
            }
        }
        catch (Exception ex)
        {
            Say($"源信息  : 本地 TrueHD 解析失败（{ex.Message}），改用 ffmpeg 探测");
        }

        // ---- ffmpeg ----
        var ffmpeg = FfmpegTool.Find("ffmpeg");
        if (ffmpeg == null)
            throw Fail("找不到 ffmpeg：请把它放到 PATH（如 C:\\ffmpeg\\bin）或程序目录后重试");
        var ffprobe = FfmpegTool.Find("ffprobe");
        Say($"ffmpeg  : {ffmpeg}");
        try
        {
            var v = FfmpegTool.Run(ffmpeg, new[] { "-version" });
            var first = v.StdOut.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first)) Say($"版本    : {first.Trim()}");
        }
        catch { /* 版本信息不影响转换 */ }

        if (!File.Exists(outFull))
        {
            try
            {
                var dir = Path.GetDirectoryName(outFull);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                throw Fail("无法创建输出目录：" + ex.Message);
            }
        }

        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y",
            "-i", inFull,
            "-map", "0:a:0",
            "-c:a", "ac3",
            "-b:a", $"{bitrateKbps}k",
            "-ar", "48000",
            "-f", "ac3",
            outFull,
        };
        Say($"命令    : {ffmpeg} {string.Join(" ", args.Select(FfmpegTool.Quote))}");
        Say("开始编码…");

        FfmpegTool.Result run;
        try
        {
            run = FfmpegTool.Run(ffmpeg, args);
        }
        catch (Exception ex)
        {
            throw Fail("ffmpeg 启动失败：" + ex.Message);
        }

        sw.Stop();
        Say($"ffmpeg 退出码 {run.ExitCode}，耗时 {sw.Elapsed.TotalSeconds:F1}s");

        if (run.ExitCode != 0 || !File.Exists(outFull) || new FileInfo(outFull).Length == 0)
        {
            var tail = FfmpegTool.TailLines(run.StdErr, 30);
            throw Fail($"ffmpeg 编码失败（退出码 {run.ExitCode}），未生成有效输出文件", tail);
        }

        // ---- 输出参数：ffprobe 为主，本地 AC-3 解析器兜底 / 交叉验证 ----
        long outBytes = new FileInfo(outFull).Length;
        double outDuration = -1;
        int outChannels = 0, outSampleRate = 0;
        double outBitrate = 0;
        string outLayout = "";
        string probeNote = "";
        if (ffprobe != null)
        {
            var meta = ProbeAudio(ffprobe, outFull, out var probeError);
            if (meta.Count > 0)
            {
                outChannels = MetaInt(meta, "channels");
                outSampleRate = MetaInt(meta, "sample_rate");
                outDuration = MetaDouble(meta, "duration");
                var br = MetaDouble(meta, "bit_rate");
                if (br > 0) outBitrate = br / 1000.0;
                if (meta.TryGetValue("channel_layout", out var lay)) outLayout = lay ?? "";
            }
            else if (probeError.Length > 0)
            {
                probeNote = "（ffprobe 探测失败：" + probeError + "）";
            }
        }
        else
        {
            probeNote = "（未找到 ffprobe，输出参数用本地解析器核对）";
        }

        Ac3File? ac3 = null;
        string ac3Note = "";
        try
        {
            ac3 = Ac3File.LoadStreaming(outFull);
        }
        catch (Exception ex)
        {
            ac3Note = "（本地 AC-3 解析失败：" + ex.Message + "）";
        }

        if (outDuration <= 0 && ac3 != null)
            outDuration = ac3.Frames.Count * (double)SamplesPerFrame / Math.Max(1, ac3.SampleRate);
        if (outChannels <= 0 && ac3 != null) outChannels = ac3.Channels;
        if (outSampleRate <= 0 && ac3 != null) outSampleRate = ac3.SampleRate;
        if (outDuration > 0)
        {
            double br = outBytes * 8.0 / outDuration / 1000.0;
            if (outBitrate <= 0) outBitrate = br;
        }

        if (outDuration <= 0)
        {
            var tail = FfmpegTool.TailLines(run.StdErr, 20);
            throw Fail("ffmpeg 已退出但输出文件读不出有效 AC-3 数据" + (ac3Note.Length > 0 ? ac3Note : ""), tail);
        }

        var lines = new List<string>
        {
            $"输出信息: AC-3 {ac3?.Frames.Count.ToString("N0") ?? "?"} 帧 / {outSampleRate} Hz / {outChannels} ch"
            + (outLayout.Length > 0 ? $"（{outLayout}）" : "")
            + $" / {outBitrate:F0} kbps / 时长 {Hms(outDuration)} / {Mb(outBytes)}（{outBytes:N0} 字节）",
        };

        // ---- 校验 ----
        var checks = new List<string>();
        if (srcDuration > 0)
        {
            double diff = outDuration - srcDuration;
            double oneFrame = 1536.0 / 48000;
            bool ok = Math.Abs(diff) <= oneFrame * 1.5;
            checks.Add($"时长：源 {Hms(srcDuration)} → 输出 {Hms(outDuration)}（差 {diff:+0.000;-0.000;0.000}s，1 帧 = 32 ms）{(ok ? " ✓" : " ⚠")}");
        }
        if (srcChannels > 0)
        {
            bool ok = outChannels == srcChannels;
            checks.Add($"声道：源 {srcChannels} ch → 输出 {outChannels} ch{(ok ? " ✓" : " ⚠（与源不一致）")}");
        }
        else
        {
            checks.Add($"声道：输出 {outChannels} ch");
        }
        if (outSampleRate > 0)
        {
            var srcPart = srcSampleRate > 0 ? $"（源 {srcSampleRate} Hz）" : "";
            checks.Add($"采样率：{outSampleRate} Hz{(outSampleRate == 48000 ? " ✓" : " ⚠（期望 48000）")}{srcPart}");
        }
        if (outBitrate > 0)
        {
            double rel = Math.Abs(outBitrate - bitrateKbps) / Math.Max(1, bitrateKbps);
            checks.Add($"码率：{outBitrate:F0} kbps（目标 {bitrateKbps} kbps）{(rel <= 0.05 ? " ✓" : " ⚠")}");
        }
        checks.Add($"文件大小：{Mb(outBytes)}（{outBytes:N0} 字节）");
        if (probeNote.Length > 0) checks.Add(probeNote);
        if (ac3Note.Length > 0) checks.Add(ac3Note);

        foreach (var line in lines) Say(line);
        Say("== 校验 ==");
        foreach (var line in checks) Say("  " + line);

        bool hardOk = outDuration > 0 && outChannels >= 1 && outBitrate > 0;
        if (!hardOk)
            throw Fail("输出 AC-3 参数不完整（时长 / 声道 / 码率有空项）", FfmpegTool.TailLines(run.StdErr, 20));

        Say($"== 成功：{Hms(srcDuration > 0 ? srcDuration : outDuration)} → {Hms(outDuration)}，"
            + $"{outChannels} ch / {outBitrate:F0} kbps / {Mb(outBytes)}，耗时 {sw.Elapsed.TotalSeconds:F1}s ==");
        return sb.ToString();
    }

    // ---------------- ffprobe 输出解析 ----------------

    private static Dictionary<string, string> ProbeAudio(string ffprobe, string path, out string error)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = "";
        var r = FfmpegTool.Run(ffprobe, new[]
        {
            "-v", "error", "-select_streams", "a:0",
            "-show_entries", "stream=codec_name,channels,channel_layout,sample_rate,bit_rate",
            "-show_entries", "format=duration,size,bit_rate",
            "-of", "default=noprint_wrappers=1",
            path,
        });
        if (r.ExitCode != 0)
        {
            error = string.Join(" | ", FfmpegTool.TailLines(r.StdErr, 3));
            return dict;
        }
        foreach (var raw in r.StdOut.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int i = raw.IndexOf('=');
            if (i <= 0) continue;
            var key = raw[..i].Trim();
            var val = raw[(i + 1)..].Trim();
            if (val.Length == 0 || val.Equals("N/A", StringComparison.OrdinalIgnoreCase)) continue;
            dict[key] = val;
        }
        return dict;
    }

    private static int MetaInt(Dictionary<string, string> d, string key)
        => d.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : 0;

    private static double MetaDouble(Dictionary<string, string> d, string key)
        => d.TryGetValue(key, out var v) && double.TryParse(v, System.Globalization.NumberStyles.Float,
                                                          System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static string Hms(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }

    private static string Mb(long bytes) => $"{bytes / 1024.0 / 1024.0:F1} MB";
}
