using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace BDTool.Engine;

/// <summary>
/// 一个场景切点候选（章节候选点）。时间与 <see cref="Mark.TimeTicks"/> 同域：
/// 90kHz ticks，且是 <b>clip 内原始 PTS</b>（ffmpeg 用 <c>-copyts</c> 报告的 PTS，不扣 start_time）。
/// </summary>
public sealed class SceneCandidate
{
    /// <summary>候选切点，90kHz PTS（与 CLPI EP_map / PlaylistMark 的 PTS 同域）。</summary>
    public long Pts90k { get; set; }

    /// <summary>来源：<c>black+silence</c>（黑场结束 + 紧随的静音结束）/ <c>black</c> / <c>silence</c> / <c>scene</c>。</summary>
    public string Reason { get; set; } = "";

    /// <summary>置信度 0~1：黑场+静音 1.0；黑场 0.65；镜头切换 0.5；只有静音 0.4。用于同一位置的去重与最小间隔合并时择优。</summary>
    public double Score { get; set; }

    public SceneCandidate Clone() => new() { Pts90k = Pts90k, Reason = Reason, Score = Score };

    public override string ToString() =>
        $"{Pts90k}@90kHz {Reason} score={Score.ToString("0.00", CultureInfo.InvariantCulture)}";
}

/// <summary>
/// 场景扫描参数（黑场 / 静音 / 可选镜头切换）。默认值对应"常见真人电影"：
/// 黑场 ≥ 0.5s、亮度 &lt; 10%、黑像素 ≥ 98%；静音 ≥ 0.5s、低于 -50dB。
/// </summary>
public sealed class SceneScanOptions
{
    /// <summary>黑场最短持续时间（秒）。ffmpeg blackdetect 的 <c>d</c>。</summary>
    public double BlackMinDurationSec = 0.5;

    /// <summary>黑场像素亮度阈值（0~1，ffmpeg blackdetect 的 <c>pix_th</c>）。</summary>
    public double BlackPixelThreshold = 0.10;

    /// <summary>判定为黑场所需的黑像素占比（0~1，ffmpeg blackdetect 的 <c>pic_th</c>）。</summary>
    public double BlackPictureRatio = 0.98;

    /// <summary>静音最短持续时间（秒）。ffmpeg silencedetect 的 <c>d</c>。</summary>
    public double SilenceMinDurationSec = 0.5;

    /// <summary>静音噪声门限（dB，ffmpeg silencedetect 的 <c>n</c>；必须 &lt;= 0）。</summary>
    public double SilenceNoiseDb = -50;

    /// <summary>
    /// 单独作为章节候选的最短静音时长（秒，默认 2 s）：静音段本身已由 <see cref="SilenceMinDurationSec"/>
    /// 过滤，但"只有静音、附近没有黑场"时，短的对话间隙/呼吸停顿并不是场景边界，默认要求 ≥2 s 才单独成候选
    /// （与黑场配对的静音不受此限制）。设 0 表示所有检测到的静音结束都作为候选（对话密集的片子会明显变多）。
    /// </summary>
    public double SilenceOnlyMinDurationSec = 2.0;

    /// <summary>是否额外扫描镜头切换（ffmpeg 的 scene 分数；默认关闭）。</summary>
    public bool UseSceneCut = false;

    /// <summary>镜头切换阈值（0~1，越大越少）。</summary>
    public double SceneCutThreshold = 0.4;

    /// <summary>黑场结束与静音结束配对的最大间隔（秒）：<= 该值才算"黑场结束 + 紧随其后的静音结束"。</summary>
    public double PairWindowSec = 2.0;

    /// <summary>合并/去重窗口（秒）：两个候选点相差小于该值时只保留置信度高的一个。</summary>
    public double MergeWindowSec = 0.75;

    /// <summary>参数校验；非法值抛 <see cref="InvalidDataException"/>。</summary>
    public void Validate()
    {
        if (BlackMinDurationSec < 0 || double.IsNaN(BlackMinDurationSec) || double.IsInfinity(BlackMinDurationSec))
            throw new InvalidDataException($"黑场最短时长非法：{BlackMinDurationSec}");
        if (BlackPixelThreshold <= 0 || BlackPixelThreshold >= 1)
            throw new InvalidDataException($"黑场像素阈值必须在 (0,1) 内：{BlackPixelThreshold}");
        if (BlackPictureRatio <= 0 || BlackPictureRatio > 1)
            throw new InvalidDataException($"黑场画面占比必须在 (0,1] 内：{BlackPictureRatio}");
        if (SilenceMinDurationSec < 0 || double.IsNaN(SilenceMinDurationSec) || double.IsInfinity(SilenceMinDurationSec))
            throw new InvalidDataException($"静音最短时长非法：{SilenceMinDurationSec}");
        if (SilenceNoiseDb > 0 || double.IsNaN(SilenceNoiseDb) || double.IsInfinity(SilenceNoiseDb))
            throw new InvalidDataException($"静音噪声门限必须 <= 0 dB：{SilenceNoiseDb}");
        if (SilenceOnlyMinDurationSec < 0 || double.IsNaN(SilenceOnlyMinDurationSec) || double.IsInfinity(SilenceOnlyMinDurationSec))
            throw new InvalidDataException($"单独成候选的静音时长不能为负：{SilenceOnlyMinDurationSec}");
        if (SceneCutThreshold <= 0 || SceneCutThreshold >= 1)
            throw new InvalidDataException($"镜头切换阈值必须在 (0,1) 内：{SceneCutThreshold}");
        if (PairWindowSec <= 0) throw new InvalidDataException($"黑场/静音配对窗口必须 > 0：{PairWindowSec}");
        if (MergeWindowSec < 0) throw new InvalidDataException($"去重窗口不能为负：{MergeWindowSec}");
    }
}

/// <summary>ffmpeg 检测出的一个时间区间（秒，clip 原始 PTS 域）。</summary>
public readonly record struct SceneInterval(double StartSec, double EndSec)
{
    public double DurationSec => EndSec - StartSec;

    public override string ToString() =>
        $"{StartSec.ToString("0.###", CultureInfo.InvariantCulture)}~{EndSec.ToString("0.###", CultureInfo.InvariantCulture)}";
}

/// <summary>一次场景扫描的完整结果（候选点 + 中间区间 + 统计，供报告使用）。</summary>
public sealed class SceneScanResult
{
    /// <summary>最终候选点（按时间升序、已去重）。</summary>
    public List<SceneCandidate> Candidates { get; } = new();

    /// <summary>黑场区间（升序）。</summary>
    public List<SceneInterval> BlackIntervals { get; } = new();

    /// <summary>静音区间（升序）。</summary>
    public List<SceneInterval> SilenceIntervals { get; } = new();

    /// <summary>镜头切换点（秒 + scene 分数）。</summary>
    public List<(double TimeSec, double Score)> SceneCuts { get; } = new();

    /// <summary>视频黑场扫描是否成功执行。</summary>
    public bool VideoScanned { get; set; }

    /// <summary>音轨静音扫描是否成功执行（无音轨时为 false）。</summary>
    public bool AudioScanned { get; set; }

    /// <summary>镜头切换扫描是否成功执行。</summary>
    public bool SceneScanned { get; set; }

    /// <summary>黑场+静音配对的候选数量。</summary>
    public int PairedCount { get; set; }

    /// <summary>去重（时间过近）合并掉的候选数量。</summary>
    public int MergedCount { get; set; }

    /// <summary>视频扫描用时（秒）。</summary>
    public double VideoSeconds { get; set; }

    /// <summary>音频扫描用时（秒）。</summary>
    public double AudioSeconds { get; set; }

    /// <summary>镜头切换扫描用时（秒）。</summary>
    public double SceneSeconds { get; set; }

    /// <summary>实际执行的视频检测命令行（报告用）。</summary>
    public string VideoCommand { get; set; } = "";

    /// <summary>实际执行的音频检测命令行（报告用）。</summary>
    public string AudioCommand { get; set; } = "";

    /// <summary>本次扫描使用的"静音单独成候选"最短时长（秒）。</summary>
    public double SilenceOnlyMinDurationSec { get; set; } = 2.0;

    /// <summary>非致命告警（ffmpeg 退出码非 0 但已解析出数据、无音轨等）。</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>按来源统计候选数（Reason → 个数）。</summary>
    public Dictionary<string, int> CountByReason()
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in Candidates)
            d[c.Reason] = d.TryGetValue(c.Reason, out int n) ? n + 1 : 1;
        return d;
    }
}

/// <summary>
/// 场景边界检测：调用 ffmpeg 的 <c>blackdetect</c> / <c>silencedetect</c>（可选 <c>scene</c> 分数）
/// 扫描 m2ts，解析 stderr 里的 <c>black_start/black_end</c>、<c>silence_start/silence_end</c>、<c>lavfi.scene_score</c>，
/// 生成章节候选点。
/// <para>
/// 切点语义是"内容恢复的位置"：黑场取 <c>black_end</c>、静音取 <c>silence_end</c>。
/// 「黑场结束 + 紧随其后的静音结束」配对时取两者中较晚的那个（画面和声音都恢复），置信度最高（1.0）。
/// </para>
/// <para>
/// 时间域：ffmpeg 一律加 <c>-copyts</c>，因此报告的是 clip 的原始 PTS（不扣 start_time），
/// 可直接与 CLPI EP_map / MPLS mark 的 90kHz PTS 比较。若不加 <c>-copyts</c>，ffmpeg 会把时间平移到 0，
/// 与 EP_map 差一个 start_time（正片常见 1.4s~4200s 不等），无法直接吸附。
/// </para>
/// </summary>
public static class SceneScan
{
    private static readonly Regex BlackRx = new(
        @"black_start:\s*(?<s>[0-9]+(?:\.[0-9]+)?)\s+black_end:\s*(?<e>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BlackDurationRx = new(
        @"black_duration:\s*(?<d>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SilenceStartRx = new(
        @"silence_start:\s*(?<s>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SilenceEndRx = new(
        @"silence_end:\s*(?<e>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SceneScoreRx = new(
        @"lavfi\.scene_score=\s*(?<v>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PtsTimeRx = new(
        @"pts_time:(?<t>-?[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>ffmpeg 是否可用（章节检测依赖它）。</summary>
    public static bool IsAvailable => FfmpegTool.Find("ffmpeg") != null;

    /// <summary>
    /// 扫描 <paramref name="m2tsPath"/> 并返回章节候选点（按时间升序、已去重）。
    /// 视频黑场扫描失败（找不到 ffmpeg / 解不出视频流）时抛 <see cref="InvalidDataException"/>；
    /// 无音轨时静音扫描自动跳过，只告警不失败。
    /// </summary>
    public static List<SceneCandidate> Detect(string m2tsPath, SceneScanOptions opt, Action<string>? log)
        => Scan(m2tsPath, opt, log).Candidates;

    /// <summary>完整扫描（带中间区间与统计，供命令行报告）。</summary>
    public static SceneScanResult Scan(string m2tsPath, SceneScanOptions opt, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(m2tsPath))
            throw new InvalidDataException("场景检测失败：m2ts 路径为空");
        if (!File.Exists(m2tsPath))
            throw new InvalidDataException($"场景检测失败：m2ts 不存在（{m2tsPath}）");
        opt ??= new SceneScanOptions();
        opt.Validate();

        var ffmpeg = FfmpegTool.Find("ffmpeg")
            ?? throw new InvalidOperationException(
                "场景检测失败：找不到 ffmpeg.exe（已尝试程序目录、PATH、C:\\ffmpeg\\bin、C:\\Program Files\\ffmpeg\\bin）");

        var r = new SceneScanResult { SilenceOnlyMinDurationSec = opt.SilenceOnlyMinDurationSec };
        log?.Invoke($"ffmpeg: {ffmpeg}");

        // ---- 1. 黑场 ----
        var vf = $"blackdetect=d={Num(opt.BlackMinDurationSec)}"
               + $":pix_th={Num(opt.BlackPixelThreshold)}"
               + $":pic_th={Num(opt.BlackPictureRatio)}";
        var vArgs = BuildArgs(ffmpeg, m2tsPath, "0:v:0", vf, null);
        r.VideoCommand = CommandText(vArgs);
        log?.Invoke("[1/3] 黑场检测（blackdetect）：" + r.VideoCommand);
        var sw = Stopwatch.StartNew();
        var vRun = FfmpegTool.Run(ffmpeg, vArgs);
        sw.Stop();
        r.VideoSeconds = sw.Elapsed.TotalSeconds;
        r.BlackIntervals.AddRange(ParseBlackDetect(vRun.StdErr));
        if (vRun.ExitCode != 0 && r.BlackIntervals.Count == 0)
            throw new InvalidDataException(
                $"黑场检测失败：ffmpeg 退出码 {vRun.ExitCode}，未解析到任何 black_start/black_end。"
                + $"stderr 末尾：{Tail(vRun.StdErr)}");
        r.VideoScanned = true;
        if (vRun.ExitCode != 0)
            r.Warnings.Add($"ffmpeg 黑场检测退出码 {vRun.ExitCode}，已解析到 {r.BlackIntervals.Count} 段黑场，继续");
        log?.Invoke($"      黑场 {r.BlackIntervals.Count} 段，累计 "
                    + $"{r.BlackIntervals.Sum(x => x.DurationSec).ToString("0.0", CultureInfo.InvariantCulture)} s，"
                    + $"用时 {r.VideoSeconds:0.0} s");

        // ---- 2. 静音 ----
        var af = $"silencedetect=n={Num(opt.SilenceNoiseDb)}dB:d={Num(opt.SilenceMinDurationSec)}";
        var aArgs = BuildArgs(ffmpeg, m2tsPath, "0:a:0", null, af);
        r.AudioCommand = CommandText(aArgs);
        log?.Invoke("[2/3] 静音检测（silencedetect）：" + r.AudioCommand);
        sw.Restart();
        var aRun = FfmpegTool.Run(ffmpeg, aArgs);
        sw.Stop();
        r.AudioSeconds = sw.Elapsed.TotalSeconds;
        bool noAudio = aRun.ExitCode != 0
                       && (aRun.StdErr.Contains("matches no streams", StringComparison.OrdinalIgnoreCase)
                           || aRun.StdErr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase)
                           || aRun.StdErr.Contains("Stream map '0:a:0'", StringComparison.OrdinalIgnoreCase));
        if (noAudio)
        {
            r.Warnings.Add("m2ts 里没有可解码的第一条音轨（0:a:0），已跳过静音检测；仅用黑场/镜头切换生成候选");
            log?.Invoke("      无音轨：跳过静音检测");
        }
        else
        {
            r.SilenceIntervals.AddRange(ParseSilenceDetect(aRun.StdErr));
            r.AudioScanned = true;
            if (aRun.ExitCode != 0 && r.SilenceIntervals.Count == 0)
                r.Warnings.Add($"ffmpeg 静音检测退出码 {aRun.ExitCode}，未解析到静音区间（继续用黑场检测结果）：{Tail(aRun.StdErr)}");
            else if (aRun.ExitCode != 0)
                r.Warnings.Add($"ffmpeg 静音检测退出码 {aRun.ExitCode}，已解析到 {r.SilenceIntervals.Count} 段静音，继续");
            log?.Invoke($"      静音 {r.SilenceIntervals.Count} 段，累计 "
                        + $"{r.SilenceIntervals.Sum(x => x.DurationSec).ToString("0.0", CultureInfo.InvariantCulture)} s，"
                        + $"用时 {r.AudioSeconds:0.0} s");
        }

        // ---- 3. 镜头切换（可选） ----
        if (opt.UseSceneCut)
        {
            var scVf = $"select='gt(scene,{Num(opt.SceneCutThreshold)})',metadata=print:file=-";
            var sArgs = BuildArgs(ffmpeg, m2tsPath, "0:v:0", scVf, null);
            log?.Invoke("[3/3] 镜头切换（scene 分数）：" + CommandText(sArgs));
            sw.Restart();
            var sRun = FfmpegTool.Run(ffmpeg, sArgs);
            sw.Stop();
            r.SceneSeconds = sw.Elapsed.TotalSeconds;
            r.SceneCuts.AddRange(ParseSceneCuts(sRun.StdOut + "\n" + sRun.StdErr));
            r.SceneScanned = true;
            if (sRun.ExitCode != 0 && r.SceneCuts.Count == 0)
                r.Warnings.Add($"ffmpeg 镜头切换检测退出码 {sRun.ExitCode}，未解析到 scene 分数（继续）：{Tail(sRun.StdErr)}");
            log?.Invoke($"      镜头切换 {r.SceneCuts.Count} 个，用时 {r.SceneSeconds:0.0} s");
        }
        else
        {
            log?.Invoke("[3/3] 镜头切换检测：未启用（--scene 可开启）");
        }

        // ---- 4. 合并成候选点 ----
        var merged = MergeCandidates(r.BlackIntervals, r.SilenceIntervals, r.SceneCuts, opt, out int paired, out int mergedCount);
        r.PairedCount = paired;
        r.MergedCount = mergedCount;
        r.Candidates.AddRange(merged);

        var byReason = r.CountByReason();
        log?.Invoke($"候选点 {r.Candidates.Count} 个"
                    + (byReason.Count == 0 ? "" : "（" + string.Join(" / ", byReason.OrderByDescending(k => k.Value)
                        .Select(k => $"{k.Key} {k.Value}")) + "）")
                    + (mergedCount > 0 ? $"，去重合并 {mergedCount} 个" : ""));
        return r;
    }

    // ================================================================ ffmpeg 输出解析（自检直接调用）

    /// <summary>
    /// 解析 ffmpeg blackdetect 的 stderr 文本，返回黑场区间（秒，原始 PTS 域）。
    /// 兼容 <c>black_start:1</c> / <c>black_start: 1</c>（不同 ffmpeg 版本的空格差异）。
    /// </summary>
    public static List<SceneInterval> ParseBlackDetect(string? text)
    {
        var list = new List<SceneInterval>();
        if (string.IsNullOrEmpty(text)) return list;
        foreach (var line in SplitLines(text))
        {
            var m = BlackRx.Match(line);
            if (!m.Success) continue;
            double start = NumOf(m, "s");
            double end = NumOf(m, "e");
            if (end < start) continue;
            // 有的版本把 black_duration 单独打出（数值应与 end-start 一致；不一致也以 start/end 为准）
            if (end > start) list.Add(new SceneInterval(start, end));
        }
        list.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return list;
    }

    /// <summary>
    /// 解析 ffmpeg silencedetect 的 stderr 文本，返回静音区间（秒，原始 PTS 域）。
    /// 末尾未闭合的 <c>silence_start</c>（没有 silence_end）按 <paramref name="fallbackEndSec"/> 闭合；
    /// 不给 fallback 时忽略该段（避免猜片尾时长）。
    /// </summary>
    public static List<SceneInterval> ParseSilenceDetect(string? text, double? fallbackEndSec = null)
    {
        var list = new List<SceneInterval>();
        if (string.IsNullOrEmpty(text)) return list;

        double? openStart = null;
        foreach (var line in SplitLines(text))
        {
            var ms = SilenceStartRx.Match(line);
            if (ms.Success)
            {
                double start = NumOf(ms, "s");
                if (openStart is double prev && start >= prev && fallbackEndSec is double fb && fb > prev)
                    list.Add(new SceneInterval(prev, Math.Min(fb, start)));   // 上一段没有 end：用下一段 start 闭合
                openStart = start;
                continue;
            }
            var me = SilenceEndRx.Match(line);
            if (me.Success && openStart is double s0)
            {
                double end = NumOf(me, "e");
                if (end >= s0) list.Add(new SceneInterval(s0, end));
                openStart = null;
            }
        }
        if (openStart is double tail && fallbackEndSec is double tailEnd && tailEnd > tail)
            list.Add(new SceneInterval(tail, tailEnd));

        list.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return list;
    }

    /// <summary>
    /// 解析 <c>metadata=print</c> 的 <c>lavfi.scene_score</c> 输出（与前一行的 <c>pts_time</c> 配对）。
    /// 返回 (秒, 分数) 列表，按时间升序。
    /// </summary>
    public static List<(double TimeSec, double Score)> ParseSceneCuts(string? text)
    {
        var list = new List<(double, double)>();
        if (string.IsNullOrEmpty(text)) return list;

        double? lastPts = null;
        foreach (var line in SplitLines(text))
        {
            var mp = PtsTimeRx.Match(line);
            if (mp.Success && double.TryParse(mp.Groups["t"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double t))
            {
                lastPts = t;
                continue;
            }
            var ms = SceneScoreRx.Match(line);
            if (ms.Success && lastPts is double pts
                && double.TryParse(ms.Groups["v"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double score))
            {
                list.Add((Math.Max(0, pts), score));
                lastPts = null;
            }
        }
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    /// <summary>
    /// 把黑场 / 静音 / 镜头切换的原始区间合并成候选切点：
    /// <list type="bullet">
    /// <item>黑场结束与静音结束相差 ≤ <see cref="SceneScanOptions.PairWindowSec"/> → 配对，取较晚者，来源 <c>black+silence</c>、置信度 1.0；</item>
    /// <item>未配对的黑场结束 → 来源 <c>black</c>、0.65；</item>
    /// <item>未配对的静音结束 → 来源 <c>silence</c>、0.40，且静音时长需 ≥ <see cref="SceneScanOptions.SilenceOnlyMinDurationSec"/>
    ///       （默认 2 s：短对话间隙不是场景边界）；</item>
    /// <item>镜头切换 → 来源 <c>scene</c>、0.50；</item>
    /// <item>任意两候选相距 &lt; <see cref="SceneScanOptions.MergeWindowSec"/> → 只留置信度高的（同分留较早）。</item>
    /// </list>
    /// </summary>
    public static List<SceneCandidate> MergeCandidates(
        IReadOnlyList<SceneInterval> black,
        IReadOnlyList<SceneInterval> silence,
        IReadOnlyList<(double TimeSec, double Score)> sceneCuts,
        SceneScanOptions opt,
        out int pairedCount,
        out int mergedCount)
    {
        var raw = new List<SceneCandidate>();
        pairedCount = 0;
        mergedCount = 0;

        var usedSilence = new bool[silence.Count];

        foreach (var b in black.OrderBy(x => x.EndSec))
        {
            // 找结束点最接近 black_end、且落在配对窗口内的静音
            int best = -1;
            double bestDelta = double.MaxValue;
            for (int i = 0; i < silence.Count; i++)
            {
                if (usedSilence[i]) continue;
                double d = Math.Abs(silence[i].EndSec - b.EndSec);
                if (d <= opt.PairWindowSec && d < bestDelta)
                {
                    bestDelta = d;
                    best = i;
                }
            }
            if (best >= 0)
            {
                usedSilence[best] = true;
                pairedCount++;
                // 切点取黑场结束（画面恢复处）；静音结束只作为"声音也恢复"的佐证提高置信度
                raw.Add(new SceneCandidate { Pts90k = SecToTicks(b.EndSec), Reason = "black+silence", Score = 1.0 });
            }
            else
            {
                raw.Add(new SceneCandidate { Pts90k = SecToTicks(b.EndSec), Reason = "black", Score = 0.65 });
            }
        }

        for (int i = 0; i < silence.Count; i++)
        {
            if (usedSilence[i]) continue;
            // 只有静音、没有黑场配对时，默认只收"足够长的静音"（短对话间隙不是场景边界）
            if (silence[i].DurationSec < opt.SilenceOnlyMinDurationSec) continue;
            raw.Add(new SceneCandidate { Pts90k = SecToTicks(silence[i].EndSec), Reason = "silence", Score = 0.40 });
        }

        foreach (var (t, s) in sceneCuts)
            raw.Add(new SceneCandidate { Pts90k = SecToTicks(t), Reason = "scene", Score = 0.50 });

        // 去掉时间非正的候选（0 = 文件开头；章节首点由生成器单独放，不靠检测）
        raw.RemoveAll(x => x.Pts90k <= 0);

        // 时间升序；同一时刻（或 MergeWindow 内）去重：置信度高者优先，同分留较早
        raw.Sort((a, b) => a.Pts90k.CompareTo(b.Pts90k));
        var result = new List<SceneCandidate>(raw.Count);
        foreach (var c in raw)
        {
            if (result.Count == 0)
            {
                result.Add(c);
                continue;
            }
            var last = result[^1];
            long window = (long)Math.Round(opt.MergeWindowSec * PlaylistMarks.TicksPerSecond);
            if (c.Pts90k - last.Pts90k <= window)
            {
                mergedCount++;
                if (c.Score > last.Score + 1e-9)
                    result[^1] = c;      // 换成置信度更高的；同分保留较早（更接近黑场结束）
            }
            else
            {
                result.Add(c);
            }
        }
        return result;
    }

    // ================================================================ 内部小工具

    private static List<string> BuildArgs(string ffmpeg, string input, string map, string? vf, string? af)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-nostats",
            "-copyts",                        // 保留原始 PTS：检测时间与 EP_map / mark 同域
            "-i", input,
            "-map", map,
        };
        if (vf != null) { args.Add("-vf"); args.Add(vf); }
        if (af != null) { args.Add("-af"); args.Add(af); }
        args.Add(vf != null ? "-an" : "-vn");
        args.AddRange(new[] { "-f", "null", "-" });
        return args;
    }

    private static string CommandText(List<string> args)
        => "ffmpeg " + string.Join(" ", args.Select(FfmpegTool.Quote));

    private static double NumOf(Match m, string group)
        => double.TryParse(m.Groups[group].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.NaN;

    private static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static long SecToTicks(double sec)
        => (long)Math.Round(sec * PlaylistMarks.TicksPerSecond, MidpointRounding.AwayFromZero);

    private static IEnumerable<string> SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string Tail(string text)
    {
        var lines = FfmpegTool.TailLines(text, 4);
        return string.Join(" | ", lines);
    }
}
