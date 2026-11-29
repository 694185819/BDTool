using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace BDTool.Engine;

/// <summary>
/// 字幕自动对齐结果（对齐到 m2ts 的音轨）。
/// </summary>
public sealed class AlignResult
{
    /// <summary>建议偏移（毫秒；正 = 字幕整体延后，负 = 提前）。是“应该叠加到字幕时间轴上的平移量”。</summary>
    public long OffsetMs;

    /// <summary>建议帧率比（乘到字幕时间轴上的倍率；1.0 = 不需要改帧率）。</summary>
    public double FrameRateRatio = 1.0;

    /// <summary>置信度 0..1（由互相关“峰值 / 平均值”比归一化，并用 σ 显著性兜底）。</summary>
    public double Confidence;

    /// <summary>其它候选（其它帧率比 / 同帧率次峰）的偏移与置信度，供用户挑选。</summary>
    public List<string> Alternatives = new();

    /// <summary>算法标识："fft"（100 Hz 栅格 + FFT 互相关）。</summary>
    public string Method = "";

    // ================================================================ 以下为报告用的实测证据（不参与对齐判定）

    /// <summary>归一化后互相关的峰值。</summary>
    public double PeakScore;

    /// <summary>搜索窗口内 |互相关 - 均值| 的平均值（置信度分母；已去掉长片密度漂移带来的直流分量）。</summary>
    public double MeanAbsScore;

    /// <summary>峰值 / 平均值之比：((峰值 - 均值) / 平均绝对偏差)，越大越可信。</summary>
    public double ScoreRatio;

    /// <summary>峰值的 σ 显著性（(峰值 - 均值) / 标准差）。</summary>
    public double ZScore;

    /// <summary>从 SUP 提取的字幕显示事件数。</summary>
    public int SubtitleEvents;

    /// <summary>按建议偏移平移后，与语音活动重叠 ≥ 50% 的字幕事件数（“匹配了多少个字幕事件”）。</summary>
    public int MatchedEvents;

    /// <summary>字幕显示活动占比（0..1）。</summary>
    public double SubtitleCoverage;

    /// <summary>音轨语音活动占比（0..1）。</summary>
    public double AudioCoverage;

    /// <summary>参与计算的音轨时长（秒）。</summary>
    public double AudioSeconds;

    /// <summary>字幕时间轴最后一个事件结束时间（秒，90kHz 换算）。</summary>
    public double SubtitleEndSeconds;

    /// <summary>音轨噪声底（dBFS，10 ms 帧 RMS 的 20 分位）。</summary>
    public double VadFloorDb;

    /// <summary>语音活动检测阈值（dBFS）。</summary>
    public double VadThresholdDb;

    /// <summary>响度参考（dBFS，10 ms 帧 RMS 的 95 分位）。</summary>
    public double VadLoudDb;

    /// <summary>偏移搜索的样本数（== 2 × max-offset × 100 + 1）。</summary>
    public int SearchSamples;

    /// <summary>最佳偏移是否落在 ±max-offset 搜索边界上（真偏移可能更大）。</summary>
    public bool PeakAtSearchBoundary;

    /// <summary>警告（解析 / VAD / 置信度 / 边界等）。</summary>
    public List<string> Warnings = new();

    /// <summary>置信度是否达到 AlignOptions.MinConfidence（低置信度 = 结果不可靠）。</summary>
    public bool Reliable;
}

/// <summary>字幕自动对齐的可调参数。</summary>
public sealed class AlignOptions
{
    /// <summary>低于该置信度视为“不可靠”，CLI 会明确提示并拒绝 --apply 落盘。</summary>
    public double MinConfidence = 0.3;

    /// <summary>是否尝试常见的帧率比（25/23.976、25/24 等）。关掉可省一半时间。</summary>
    public bool TryFrameRates = true;

    /// <summary>偏移搜索上限（秒）；互相关只在 ±该值范围内找峰。</summary>
    public double MaxOffsetSec = 120;
}

/// <summary>
/// 字幕自动对齐（外挂 SUP 与 m2ts 音轨）：移植 ffsubsync（MIT）的 FFTAligner 思路 ——
///
///   1. 音轨 → 单声道 16 kHz PCM → 10 ms 帧 RMS → 自适应阈值 + 迟滞 → 0/1 语音活动序列（100 Hz）；
///   2. SUP → 显示集（PCS…END）→ 字幕显示区间（画 ODS 开始、0 对象 PCS 清屏结束）→ 同样映射到 100 Hz 0/1 序列；
///   3. 两条序列去直流后做 FFT 互相关（ref ⊗ reversed(sub)），按重叠长度归一化，在 ±max-offset 内找峰；
///   4. 帧率候选：把字幕时间轴分别乘 1.0 / 24/23.976 / 25/23.976 / 25/24（及其倒数）再各跑一次，取置信度最高者；
///   5. 置信度 = 归一化互相关的“峰值 / 平均值”之比（峰值相对搜索窗平均波动的倍数；先减均值，
///      避免长片字幕/语音密度缓慢漂移带来的直流分量污染），线性映射到 0..1，另用峰值 σ 显著性兜底
///      （峰值不到 3σ 的一律判低置信度）。
///
/// 音频固定取 m2ts 的第一条音轨（ffmpeg -map 0:a:0）；多音轨素材如果第一条不是想对的那条，
/// 请先把目标音轨单独解出来（例如 a.m2ts 只留目标音轨）再对齐。
///
/// 约定：OffsetMs 是“要叠加到字幕上的平移量”（正 = 字幕延后），与 SupShift.Shift 的语义一致；
/// FrameRateRatio 是“要乘到字幕时间轴上的倍率”（先把时间轴拉伸/压缩，再平移），1.0 = 不改帧率。
///
/// 低置信度时 <see cref="AlignResult.Reliable"/> = false 且 Warnings 里写明“不可靠”，绝不静默给出错误偏移。
/// </summary>
public static class SubtitleAligner
{
    /// <summary>对齐栅格采样率：100 Hz（10 ms 一帧，与 ffsubsync 的 SAMPLE_RATE 一致）。</summary>
    public const int SampleRate = 100;

    /// <summary>ffmpeg 解码音轨的目标采样率（16 kHz 单声道，再按 10 ms 帧算 RMS）。</summary>
    internal const int DecodeSampleRate = 16000;

    /// <summary>每 10 ms 帧的采样点数（16000 / 100）。</summary>
    internal const int DecodeFrameSamples = DecodeSampleRate / SampleRate;

    /// <summary>90kHz 时间戳里 1 个 10 ms 帧的 tick 数。</summary>
    private const long TicksPerSample = 90000 / SampleRate;

    /// <summary>方法标识。</summary>
    private const string MethodFft = "fft";

    /// <summary>
    /// 帧率候选（与 ffsubsync constants.py 的 FRAMERATE_RATIOS 一致，另补 1.0 与反方向）。
    /// 24/23.976 与 25/23.976 这类比值表示“字幕时间轴要乘的倍率”，前三个为 >1，后三个为反方向。
    /// </summary>
    internal static readonly double[] FrameRateRatios =
    {
        1.0,
        24.0 / 23.976,
        25.0 / 23.976,
        25.0 / 24.0,
        23.976 / 24.0,
        23.976 / 25.0,
        24.0 / 25.0,
    };

    // 置信度归一化：完全无关的数据在 ±120 s 搜索窗内实测“峰值/均值”约 3~4.5（±120 s 内两
    // 条平滑 0/1 序列的互相关本身有约 2~4 倍噪声底，不是白噪声的 0.8），真实匹配通常 > 10；
    // 把 4.5 → 0、12 → 1 线性映射，并用 σ 显著性（3σ → 0，9σ → 1）兜底，取较小者。
    private const double RatioZero = 4.5;
    private const double RatioFull = 12.0;
    private const double ZZero = 3.0;
    private const double ZFull = 9.0;

    /// <summary>同一帧率下，次峰至少偏离主峰这么多帧（2 s）才视为独立候选。</summary>
    private const int SecondPeakGuardSamples = 2 * SampleRate;

    // ================================================================ 公共入口

    /// <summary>
    /// 对齐 <paramref name="supPath"/> 到 <paramref name="m2tsPath"/> 的音轨：
    /// 解出音轨语音活动 + 字幕显示活动，FFT 互相关找最佳偏移与帧率比；只计算，不写文件。
    /// 素材/ffmpeg/解析问题抛 <see cref="InvalidDataException"/> / <see cref="InvalidOperationException"/>。
    /// </summary>
    public static AlignResult Align(string m2tsPath, string supPath, AlignOptions opt, Action<string>? log)
    {
        opt ??= new AlignOptions();
        if (string.IsNullOrWhiteSpace(m2tsPath)) throw new InvalidDataException("m2ts 路径为空");
        if (string.IsNullOrWhiteSpace(supPath)) throw new InvalidDataException("SUP 路径为空");

        var m2ts = Path.GetFullPath(m2tsPath);
        var sup = Path.GetFullPath(supPath);
        if (!File.Exists(m2ts)) throw new InvalidDataException($"m2ts 不存在：{m2ts}");
        if (!File.Exists(sup)) throw new InvalidDataException($"SUP 不存在：{sup}");
        var m2tsBytes = new FileInfo(m2ts).Length;
        if (m2tsBytes <= 0) throw new InvalidDataException($"m2ts 是空文件：{m2ts}");

        var warnings = new List<string>();
        log?.Invoke("== 字幕自动对齐（音轨语音活动 FFT 互相关）==");
        log?.Invoke($"视频：{m2ts}（{m2tsBytes / (1024.0 * 1024 * 1024):0.##} GB）");
        log?.Invoke($"字幕：{sup}（{new FileInfo(sup).Length / 1024.0:0.#} KB）");

        var events = ReadSupEvents(sup, out var supWarnings);
        warnings.AddRange(supWarnings.Take(20));
        long lastEventEnd = events.Max(e => e.End90k);
        log?.Invoke($"字幕：显示事件 {events.Count:N0} 个，时间 {FormatTicks(events[0].Start90k)} ~ "
                    + $"{FormatTicks(lastEventEnd)}"
                    + (supWarnings.Count > 0 ? $"（解析警告 {supWarnings.Count} 条）" : ""));

        string? pcm = null;
        try
        {
            log?.Invoke($"音轨：ffmpeg 解码为 {DecodeSampleRate} Hz 单声道 PCM（整片；可能需数分钟）…");
            var sw = Stopwatch.StartNew();
            pcm = DecodeAudioPcm(m2ts);
            log?.Invoke($"  解码完成：{new FileInfo(pcm).Length / (1024.0 * 1024):0.#} MB，用时 {sw.Elapsed.TotalSeconds:0.0} s");

            sw.Restart();
            var vad = BuildSpeechVadFromPcm(pcm, out var stats, warnings);
            log?.Invoke($"  语音活动：{stats.FramesSpeech:N0} / {stats.Frames:N0} 帧"
                        + $"（{stats.Density:0.0%}）；噪声底 {stats.NoiseFloorDb:0.0} dB / 阈值 {stats.ThresholdDb:0.0} dB"
                        + $" / 响度 {stats.LoudDb:0.0} dB；用时 {sw.Elapsed.TotalSeconds:0.0} s");

            sw.Restart();
            var result = AlignCore(vad, events, opt, log);
            result.AudioSeconds = stats.Frames / (double)SampleRate;
            result.AudioCoverage = stats.Density;
            result.VadFloorDb = stats.NoiseFloorDb;
            result.VadThresholdDb = stats.ThresholdDb;
            result.VadLoudDb = stats.LoudDb;
            result.Warnings.InsertRange(0, warnings);

            log?.Invoke($"  互相关：±{opt.MaxOffsetSec:0.#} s 搜索窗，{result.SearchSamples:N0} 个候选偏移，"
                        + $"峰值/均值 {result.ScoreRatio:0.0}（z={result.ZScore:0.0}σ），用时 {sw.Elapsed.TotalSeconds:0.0} s");
            log?.Invoke($"== 结论：偏移 {FormatSignedMs(result.OffsetMs)} / 帧率比 {result.FrameRateRatio:0.000000}"
                        + $" / 置信度 {result.Confidence:0.000}（{(result.Reliable ? "可靠" : "不可靠")}） ==");
            return result;
        }
        finally
        {
            if (pcm != null)
            {
                try { File.Delete(pcm); } catch { /* 清理失败不影响结果 */ }
            }
        }
    }

    /// <summary>格式化为带符号毫秒（报告用）。</summary>
    public static string FormatSignedMs(long ms) => ms > 0 ? "+" + ms.ToString("N0", CultureInfo.InvariantCulture)
        : ms.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>90kHz tick 格式化为 HH:MM:SS.mmm。</summary>
    private static string FormatTicks(long ticks)
    {
        if (ticks < 0) return "--:--:--.---";
        long ms = (ticks + 45) / 90;
        long totalSeconds = ms / 1000;
        return $"{totalSeconds / 3600:00}:{totalSeconds / 60 % 60:00}:{totalSeconds % 60:00}.{ms % 1000:000}";
    }

    // ================================================================ 核心：VAD 序列 + 字幕事件 → FFT 互相关

    /// <summary>
    /// 对齐核心（不接触文件/ffmpeg，便于自检用合成数据调用）：
    /// <paramref name="audioVad"/> 为 100 Hz 的 0/1 语音活动序列，<paramref name="events"/> 为字幕显示区间（90kHz）。
    /// </summary>
    internal static AlignResult AlignCore(byte[] audioVad, IReadOnlyList<SupEvent> events,
        AlignOptions opt, Action<string>? log)
    {
        opt ??= new AlignOptions();
        if (audioVad == null || audioVad.Length < 2 * SampleRate)
            throw new InvalidDataException($"语音活动序列太短（{audioVad?.Length ?? 0} 帧，至少要 {2 * SampleRate} 帧）");
        if (events == null || events.Count == 0) throw new InvalidDataException("字幕里没有可用的显示事件");

        int refLen = audioVad.Length;
        var intervals = new List<(double Start, double End)>(events.Count);
        foreach (var e in events)
        {
            if (e.End90k <= e.Start90k) continue;
            // 区间统一用 100 Hz 样本数表示（1 样本 = 900 ticks = 10 ms）。
            intervals.Add((e.Start90k / (double)TicksPerSample, e.End90k / (double)TicksPerSample));
        }
        if (intervals.Count == 0) throw new InvalidDataException("字幕显示事件时长为 0（SUP 结构异常）");

        double maxEndSample = 0;
        foreach (var iv in intervals)
        {
            if (iv.End > maxEndSample) maxEndSample = iv.End;
        }
        double maxRatio = 1.0;
        foreach (double r in opt.TryFrameRates ? FrameRateRatios : new[] { 1.0 })
            if (r > maxRatio) maxRatio = r;

        int maxSubLen = (int)Math.Ceiling(maxEndSample * maxRatio) + 2;
        int n = 1;
        while (n < refLen + maxSubLen) n <<= 1;
        if (n > (1 << 24))
            throw new InvalidDataException(
                $"字幕时间轴太长（{maxEndSample / SampleRate:0} s）或音轨太长（{refLen / (double)SampleRate:0} s），"
                + "FFT 长度超出支持范围；请确认 SUP 与 m2ts 是同一部影片");

        int requestedMax = (int)Math.Round(Math.Max(1.0, opt.MaxOffsetSec) * SampleRate);
        int maxOffsetSamples = Math.Max(1, requestedMax);

        // 参考序列（语音活动）只做一次 FFT：去直流后 0/1 → 以均值中心。
        double refMean = Mean(audioVad);
        var refWork = new Complex[n];
        for (int i = 0; i < refLen; i++) refWork[i] = new Complex(audioVad[i] - refMean, 0.0);
        Fft(refWork, inverse: false);
        var refFft = refWork;               // 复用同一个数组保存参考频谱
        var scratch = new Complex[n];       // 每个帧率候选复用，避免反复分配大数组

        var candidates = new List<Candidate>();
        var ratios = opt.TryFrameRates ? FrameRateRatios : new[] { 1.0 };
        foreach (double ratio in ratios)
        {
            var subVad = Rasterize(intervals, ratio, out double subCoverage);
            var c = Evaluate(refFft, refLen, subVad, n, maxOffsetSamples, scratch, ratio, subCoverage);
            candidates.Add(c);
            log?.Invoke($"  候选 帧率比 {ratio:0.000000}：偏移 {FormatSignedMs(c.OffsetSamples * 1000L / SampleRate)}，"
                        + $"置信度 {c.Confidence:0.000}（峰值/均值 {c.ScoreRatio:0.0}，z={c.ZScore:0.0}σ；"
                        + $"peak={c.Peak:0.00} mean={c.Mean:0.00} std={c.Std:0.00} meanAbs={c.MeanAbs:0.00}）");
        }

        // 取置信度最高者；若帧率比与 1.0 只差一点点（< 0.01），优先 1.0，避免把噪声当帧率差异。
        var best = candidates[0];
        foreach (var c in candidates)
            if (c.Confidence > best.Confidence
                || (Math.Abs(c.Confidence - best.Confidence) < 1e-9 && c.ScoreRatio > best.ScoreRatio))
                best = c;

        bool marginalFrameRate = false;
        if (Math.Abs(best.Ratio - 1.0) > 1e-9)
        {
            var identity = candidates.FirstOrDefault(c => Math.Abs(c.Ratio - 1.0) < 1e-9);
            if (identity != null && best.Confidence - identity.Confidence < 0.01)
            {
                marginalFrameRate = true;
                best = identity;
            }
        }

        long offsetMs = best.OffsetSamples * 1000L / SampleRate;   // 100 Hz 栅格 ⇒ 精度 10 ms
        double frameRateRatio = Math.Abs(best.Ratio - 1.0) <= 0.0005 ? 1.0 : Math.Round(best.Ratio, 6);

        var result = new AlignResult
        {
            OffsetMs = offsetMs,
            FrameRateRatio = frameRateRatio,
            Confidence = best.Confidence,
            Method = MethodFft,
            PeakScore = best.Peak,
            MeanAbsScore = best.MeanAbs,
            ScoreRatio = best.ScoreRatio,
            ZScore = best.ZScore,
            SubtitleEvents = intervals.Count,
            SubtitleCoverage = best.SubCoverage,
            SubtitleEndSeconds = maxEndSample / SampleRate,
            SearchSamples = best.SearchCount,
            PeakAtSearchBoundary = best.PeakAtBoundary,
        };

        result.MatchedEvents = CountMatchedEvents(refLen, audioVad, intervals, best.Ratio, best.OffsetSamples);

        result.Reliable = result.Confidence >= opt.MinConfidence;
        if (!result.Reliable)
            result.Warnings.Add($"置信度 {result.Confidence:0.000} 低于阈值 {opt.MinConfidence:0.000}：结果不可靠，不要直接采用该偏移");

        if (best.PeakAtBoundary)
            result.Warnings.Add($"最佳偏移落在 ±{opt.MaxOffsetSec:0.#} s 搜索窗边界：真实偏移可能更大，可用 --max-offset 扩大后重跑");
        if (marginalFrameRate)
            result.Warnings.Add("帧率比候选与 1.0 的置信度非常接近，按“不改帧率”处理（帧率判定不可靠）");
        if (refLen < 30 * SampleRate)
            result.Warnings.Add($"音轨只有 {refLen / (double)SampleRate:0.#} s，偏移估计稳定性较差");
        if (result.SubtitleCoverage < 0.05 || result.SubtitleCoverage > 0.95)
            result.Warnings.Add($"字幕显示活动占比 {result.SubtitleCoverage:0.0%} 异常（有效字幕太少或几乎没有空隙）");
        if (intervals.Count < 5)
            result.Warnings.Add($"字幕事件只有 {intervals.Count} 个，统计样本太少");

        // 候选列表（除采用者外，按置信度从高到低），另附同帧率次峰。
        foreach (var c in candidates.Where(c => !ReferenceEquals(c, best))
                                   .OrderByDescending(c => c.Confidence).ThenByDescending(c => c.ScoreRatio))
        {
            result.Alternatives.Add($"帧率比 {c.Ratio:0.000000} → 偏移 {FormatSignedMs(c.OffsetSamples * 1000L / SampleRate)}，"
                                    + $"置信度 {c.Confidence:0.000}（峰值/均值 {c.ScoreRatio:0.0}）");
        }
        if (best.SecondScoreRatio >= RatioZero * 2)
        {
            result.Alternatives.Add($"同帧率次峰 → 偏移 {FormatSignedMs(best.SecondPeakOffset * 1000L / SampleRate)}，"
                                    + $"置信度 {best.SecondConfidence:0.000}（峰值/均值 {best.SecondScoreRatio:0.0}，仅当主峰存疑时参考）");
        }

        return result;
    }

    /// <summary>一个帧率候选的互相关结果。</summary>
    private sealed class Candidate
    {
        public double Ratio;
        public int OffsetSamples;
        public int SearchCount;
        public double Peak;
        public double Mean;
        public double Std;
        public double MeanAbs;
        public double ScoreRatio;
        public double ZScore;
        public double Confidence;
        public bool PeakAtBoundary;
        public double SubCoverage;
        public int SecondPeakOffset;
        public double SecondScoreRatio;
        public double SecondConfidence;
    }

    /// <summary>把字幕显示区间按帧率比缩放后栅格化成 100 Hz 的 0/1 序列（长度取最后一个事件的缩放后结束帧）。</summary>
    private static byte[] Rasterize(List<(double Start, double End)> intervals, double ratio, out double coverage)
    {
        int last = 1;
        foreach (var iv in intervals)
        {
            int e = (int)Math.Round(iv.End * ratio);
            if (e > last) last = e;
        }
        int length = last + 1;
        var seq = new byte[length];
        long ones = 0;
        foreach (var iv in intervals)
        {
            int s = Math.Max(0, (int)Math.Round(iv.Start * ratio));
            int e = Math.Min(length, (int)Math.Round(iv.End * ratio));
            if (e <= s) continue;
            for (int i = s; i < e; i++) seq[i] = 1;
            ones += e - s;
        }
        coverage = (double)ones / length;
        return seq;
    }

    /// <summary>
    /// 对一个帧率候选做 FFT 互相关：corr(o) = Σ_t ref[t]·sub[t-o]，o &gt; 0 表示字幕要延后。
    /// 用“重叠长度”归一化，避免长偏移因重叠少而系统性偏低；统计峰、均值、σ 并算置信度。
    /// </summary>
    private static Candidate Evaluate(Complex[] refFft, int refLen, byte[] subVad, int n, int maxOffsetSamples,
        Complex[] scratch, double ratio, double subCoverage)
    {
        int subLen = subVad.Length;
        double subMean = Mean(subVad);
        Array.Clear(scratch, 0, n);
        for (int i = 0; i < subLen; i++) scratch[subLen - 1 - i] = new Complex(subVad[i] - subMean, 0.0);
        Fft(scratch, inverse: false);
        for (int i = 0; i < n; i++) scratch[i] *= refFft[i];
        Fft(scratch, inverse: true);

        int minO = Math.Max(-maxOffsetSamples, -(subLen - 1));
        int maxO = Math.Min(maxOffsetSamples, refLen - 1);
        if (minO > maxO) throw new InvalidDataException($"字幕时间轴太短（{subLen} 帧），无法在 ±{maxOffsetSamples / SampleRate} s 内搜索偏移");

        int count = maxO - minO + 1;
        var scores = new double[count];
        double sum = 0, sumSq = 0, peak = double.NegativeInfinity;
        int peakIndex = 0, valid = 0;
        for (int o = minO; o <= maxO; o++)
        {
            int overlap = Math.Min(refLen, subLen + o) - Math.Max(0, o);
            double v;
            if (overlap <= 0)
            {
                v = double.NaN;
            }
            else
            {
                v = scratch[o + subLen - 1].Real / Math.Sqrt(overlap);
                valid++;
                sum += v;
                sumSq += v * v;
                if (v > peak) { peak = v; peakIndex = o - minO; }
            }
            scores[o - minO] = v;
        }
        if (valid == 0) throw new InvalidDataException("互相关没有有效的重叠区间");

        double mean = sum / valid;
        // 均值绝对偏差：字幕/语音密度在长片上会缓慢漂移，整段互相关因此带一个很大的直流分量；
        // 先减掉均值再取平均绝对偏差，得到的才是“峰值相对噪声波动”的倍数（不会被慢漂移污染）。
        double sumAbsDev = 0;
        for (int i = 0; i < count; i++)
        {
            if (double.IsNaN(scores[i])) continue;
            sumAbsDev += Math.Abs(scores[i] - mean);
        }
        double meanAbs = sumAbsDev / valid;
        double variance = Math.Max(0, sumSq / valid - mean * mean);
        double std = Math.Sqrt(variance);
        double scoreRatio = (peak - mean) / Math.Max(meanAbs, 1e-12);
        double z = (peak - mean) / Math.Max(std, 1e-12);
        double confidence = NormalizeConfidence(scoreRatio, z);

        int offsetSamples = minO + peakIndex;
        bool peakAtBoundary = Math.Abs(offsetSamples) >= maxOffsetSamples - 1;

        // 同帧率次峰：排除主峰附近 ±2 s，找剩余最大值。
        double secondPeak = double.NegativeInfinity;
        int secondOffset = 0;
        for (int i = 0; i < count; i++)
        {
            int o = minO + i;
            if (Math.Abs(o - offsetSamples) <= SecondPeakGuardSamples) continue;
            if (double.IsNaN(scores[i])) continue;
            if (scores[i] > secondPeak) { secondPeak = scores[i]; secondOffset = o; }
        }
        double secondRatio = double.IsNegativeInfinity(secondPeak) ? 0 : (secondPeak - mean) / Math.Max(meanAbs, 1e-12);
        double secondZ = double.IsNegativeInfinity(secondPeak) ? 0 : (secondPeak - mean) / Math.Max(std, 1e-12);

        return new Candidate
        {
            Ratio = ratio,
            OffsetSamples = offsetSamples,
            SearchCount = count,
            Peak = peak,
            Mean = mean,
            Std = std,
            MeanAbs = meanAbs,
            ScoreRatio = scoreRatio,
            ZScore = z,
            Confidence = confidence,
            PeakAtBoundary = peakAtBoundary,
            SubCoverage = subCoverage,
            SecondPeakOffset = secondOffset,
            SecondScoreRatio = secondRatio,
            SecondConfidence = NormalizeConfidence(secondRatio, secondZ),
        };
    }

    /// <summary>
    /// 置信度归一化：峰值/均值比线性映射（4.5 → 0，12 → 1），并用 σ 显著性兜底（3σ → 0，9σ → 1），取较小者。
    /// 两条曲线都远离时置信度一定低，避免“结构相似但不相关”的数据被误判为高置信。
    /// </summary>
    private static double NormalizeConfidence(double ratio, double z)
    {
        double byRatio = (ratio - RatioZero) / (RatioFull - RatioZero);
        double byZ = (z - ZZero) / (ZFull - ZZero);
        double c = Math.Min(byRatio, byZ);
        if (double.IsNaN(c)) return 0;
        return Math.Clamp(c, 0.0, 1.0);
    }

    /// <summary>按建议偏移/帧率比统计“与语音活动重叠 ≥ 50%”的字幕事件数。</summary>
    private static int CountMatchedEvents(int audioLen, byte[] audioVad,
        List<(double Start, double End)> intervals, double ratio, int offsetSamples)
    {
        int matched = 0;
        foreach (var iv in intervals)
        {
            double a = iv.Start * ratio + offsetSamples;
            double b = iv.End * ratio + offsetSamples;
            long from = Math.Max(0, (long)Math.Floor(a));
            long to = Math.Min(audioLen, (long)Math.Ceiling(b));
            if (to <= from) continue;
            long ones = 0;
            for (long i = from; i < to; i++) ones += audioVad[i];
            if (ones / (double)(to - from) >= 0.5) matched++;
        }
        return matched;
    }

    // ================================================================ 音轨 → 0/1 语音活动（100 Hz）

    /// <summary>
    /// ffmpeg 把 m2ts 音轨解码成 16 kHz 单声道 s16le PCM 临时文件（返回路径，调用方负责删除）。
    /// 整片解码是 I/O 大头（2 小时影片约 200 MB PCM）。
    /// </summary>
    private static string DecodeAudioPcm(string m2tsPath)
    {
        var ffmpeg = FfmpegTool.Find("ffmpeg")
                     ?? throw new InvalidOperationException("找不到 ffmpeg.exe（请放到 PATH、程序目录或 C:\\ffmpeg\\bin）");
        var tmp = Path.Combine(Path.GetTempPath(), $"bdtool_subsync_{Guid.NewGuid():N}.pcm");
        var args = new List<string>
        {
            "-v", "error", "-nostdin", "-y",
            "-i", m2tsPath,
            "-map", "0:a:0", "-vn", "-ac", "1",
            "-ar", DecodeSampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "s16le", tmp,
        };
        var r = FfmpegTool.Run(ffmpeg, args);
        if (r.ExitCode != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length < DecodeFrameSamples * 2L * 2)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            var tail = string.Join(" | ", FfmpegTool.TailLines(r.StdErr, 3));
            throw new InvalidDataException($"ffmpeg 解码音轨失败（退出码 {r.ExitCode}）"
                                           + (tail.Length > 0 ? $"：{tail}" : "")
                                           + "；请确认该 m2ts 里有可解码的音轨");
        }
        return tmp;
    }

    /// <summary>VAD 统计（报告用）。</summary>
    internal sealed class VadStats
    {
        public int Frames;
        public int FramesSpeech;
        public double Density => Frames > 0 ? (double)FramesSpeech / Frames : 0;
        public double NoiseFloorDb;
        public double LoudDb;
        public double ThresholdDb;
    }

    /// <summary>
    /// 16 kHz 单声道 s16le PCM → 100 Hz 的 0/1 语音活动序列：
    /// 每 10 ms 算 RMS → dBFS → 用噪声底 + 8 dB（并保证最多约 60% 活动占比）定阈值 →
    /// 迟滞二值化 → 去孤立短脉冲 / 填短空隙。整段流式读取，不把 200 MB PCM 读进内存。
    /// </summary>
    internal static byte[] BuildSpeechVadFromPcm(string pcmPath, out VadStats stats, List<string> warnings,
        double? forcedThresholdDb = null)
    {
        warnings ??= new List<string>();
        var fi = new FileInfo(pcmPath);
        long frames = fi.Length / (DecodeFrameSamples * 2L);
        if (frames < 2 * SampleRate)
            throw new InvalidDataException($"音轨太短（{frames} 帧 / {frames / (double)SampleRate:0.#} s），无法做语音活动检测");
        if (frames > int.MaxValue) throw new InvalidDataException($"音轨太长（{frames} 帧），超出支持范围");

        var db = new float[frames];
        var buf = new byte[DecodeFrameSamples * 2];
        using (var fs = new FileStream(pcmPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
        using (var br = new BufferedStream(fs, 1 << 16))
        {
            for (int f = 0; f < db.Length; f++)
            {
                int read = 0;
                while (read < buf.Length)
                {
                    int got = br.Read(buf, read, buf.Length - read);
                    if (got <= 0) break;
                    read += got;
                }
                if (read < buf.Length) throw new InvalidDataException($"PCM 在帧 {f} 处提前结束（文件被截断？）");

                double sumSq = 0;
                for (int i = 0; i < DecodeFrameSamples; i++)
                {
                    double v = (short)(buf[i * 2] | (buf[i * 2 + 1] << 8)) / 32768.0;
                    sumSq += v * v;
                }
                double rms = Math.Sqrt(sumSq / DecodeFrameSamples);
                db[f] = (float)(20.0 * Math.Log10(rms + 1e-7));   // -140 dB 以下按 -140 处理
            }
        }

        var sorted = (float[])db.Clone();
        Array.Sort(sorted);
        double p20 = Percentile(sorted, 0.20);
        double p50 = Percentile(sorted, 0.50);
        double p95 = Percentile(sorted, 0.95);

        double floor = p20;
        double loud = p95;
        double range = loud - floor;
        double thr;
        if (range < 6.0)
        {
            // 动态范围太小（几乎恒定电平）：退化为中位数 + 2 dB，并明确告警。
            thr = p50 + 2.0;
            warnings.Add($"音轨动态范围只有 {range:0.0} dB（噪声底 {floor:0.0} dB / 响度 {loud:0.0} dB）："
                         + "语音活动检测可能不可靠，置信度请以最终结果为准");
        }
        else
        {
            // 噪声底 + 8 dB（动态范围小时按 35% 折中）：长片实测比“活动占比上限”更稳，
            // 字幕覆盖率高时保留更多弱对白反而提升互相关峰值的显著性。
            thr = floor + Math.Min(8.0, range * 0.35);
            if (thr > p95) thr = floor + 0.5 * range;
        }
        if (forcedThresholdDb is double forced) thr = forced;

        var vad = new byte[frames];
        bool on = false;
        for (int i = 0; i < db.Length; i++)
        {
            if (!on && db[i] >= thr) on = true;
            else if (on && db[i] <= thr - 3.0) on = false;   // 3 dB 迟滞，避免门限抖动
            vad[i] = on ? (byte)1 : (byte)0;
        }

        RemoveShortRuns(vad, minRun: 3);    // < 30 ms 的孤立脉冲丢掉
        FillShortGaps(vad, maxGap: 5);      // < 50 ms 的空隙补上

        int speech = 0;
        foreach (byte v in vad) speech += v;
        stats = new VadStats
        {
            Frames = (int)frames,
            FramesSpeech = speech,
            NoiseFloorDb = floor,
            LoudDb = loud,
            ThresholdDb = thr,
        };

        if (stats.Density < 0.02)
            warnings.Add($"语音活动只占 {stats.Density:0.0%}：音轨可能几乎无声，对齐不可靠");
        else if (stats.Density > 0.95)
            warnings.Add($"语音活动占 {stats.Density:0.0%}：几乎没有静音段，对齐不可靠");

        return vad;
    }

    /// <summary>按分位点取阈值（0..1）。</summary>
    private static double Percentile(float[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        if (p <= 0) return sorted[0];
        if (p >= 1) return sorted[^1];
        double idx = (sorted.Length - 1) * p;
        int lo = (int)Math.Floor(idx);
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double w = idx - lo;
        return sorted[lo] * (1 - w) + sorted[hi] * w;
    }

    /// <summary>去掉长度 &lt; minRun 的 1 段（孤立脉冲）。</summary>
    private static void RemoveShortRuns(byte[] seq, int minRun)
    {
        int i = 0;
        while (i < seq.Length)
        {
            if (seq[i] == 0) { i++; continue; }
            int j = i;
            while (j < seq.Length && seq[j] == 1) j++;
            if (j - i < minRun)
                for (int k = i; k < j; k++) seq[k] = 0;
            i = j;
        }
    }

    /// <summary>补长度 &lt; maxGap 的 0 段（两侧都是 1 时）。</summary>
    private static void FillShortGaps(byte[] seq, int maxGap)
    {
        int i = 0;
        while (i < seq.Length)
        {
            if (seq[i] == 1) { i++; continue; }
            int j = i;
            while (j < seq.Length && seq[j] == 0) j++;
            bool left = i > 0;
            bool right = j < seq.Length;
            if (left && right && j - i < maxGap)
                for (int k = i; k < j; k++) seq[k] = 1;
            i = j;
        }
    }

    // ================================================================ SUP → 字幕显示事件（90kHz）

    /// <summary>一个字幕显示事件（PCS 画上 ODS 开始 … 0 对象 PCS 清屏结束），90kHz。</summary>
    internal readonly struct SupEvent
    {
        public readonly long Start90k;
        public readonly long End90k;

        public SupEvent(long start90k, long end90k)
        {
            Start90k = start90k;
            End90k = end90k;
        }
    }

    /// <summary>
    /// 从 SUP（PGS）提取字幕显示事件：
    ///   · 有 ODS 的显示集 = 开始/刷新显示（连续刷新视为同一事件，不切断）；
    ///   · PCS 组合对象数为 0 且不是纯调色板更新 = 清屏，结束当前事件；
    ///   · 纯调色板更新（淡入淡出）不影响显示状态。
    /// 若整条 SUP 几乎没有清屏段（非标准工具产出），退化为“每个画 ODS 的显示集 = 一个事件”。
    /// </summary>
    internal static List<SupEvent> ReadSupEvents(string supPath, out List<string> warnings)
    {
        var doc = PgsReader.Read(supPath);
        warnings = new List<string>(doc.Warnings);
        if (doc.DisplaySets.Count == 0)
            throw new InvalidDataException(
                $"SUP 里解析不出任何显示集：{supPath}"
                + (warnings.Count > 0 ? $"（{string.Join("；", warnings.Take(3))}）" : ""));

        var sets = doc.DisplaySets.OrderBy(s => s.Pts).ToList();
        long lastPts = sets[^1].Pts;
        int drawCount = sets.Count(s => s.HasOds);
        if (drawCount == 0)
            throw new InvalidDataException($"SUP 里没有任何画字（ODS）显示集：{supPath}");

        var events = new List<SupEvent>();
        long? activeStart = null;
        foreach (var set in sets)
        {
            bool draw = set.HasOds;
            bool clear = set.ObjectIds.Count == 0 && !set.IsPaletteUpdate;
            if (draw)
            {
                if (activeStart == null) activeStart = set.Pts;
            }
            else if (clear && activeStart is long start)
            {
                if (set.Pts > start) events.Add(new SupEvent(start, set.Pts));
                activeStart = null;
            }
        }
        if (activeStart is long open)
        {
            long end = Math.Max(lastPts, open + TicksPerSample);
            events.Add(new SupEvent(open, end));
            warnings.Add("最后一个显示集没有清屏（缺 0 对象 PCS）：末尾事件按时间轴末端收尾");
        }

        // 退化路径：清屏段缺失导致事件被并成极少数几个大段时，按“每个画字显示集 = 一个事件”重新切。
        if (events.Count <= 2 && drawCount > 10)
        {
            warnings.Add($"清屏显示集过少（{events.Count} 个显示事件 / {drawCount} 个画字显示集）：按逐显示集切分");
            events.Clear();
            var drawSets = sets.Where(s => s.HasOds).ToList();
            for (int i = 0; i < drawSets.Count; i++)
            {
                long start = drawSets[i].Pts;
                long end = i + 1 < drawSets.Count ? drawSets[i + 1].Pts : Math.Max(lastPts, start + TicksPerSample);
                if (end > start) events.Add(new SupEvent(start, end));
            }
        }

        // 合并重叠/首尾相接的事件（正常路径已合并，这里只兜底多对象/重复时间戳）。
        var merged = new List<SupEvent>(events.Count);
        foreach (var e in events.OrderBy(e => e.Start90k))
        {
            if (merged.Count == 0)
            {
                merged.Add(e);
                continue;
            }
            var prev = merged[^1];
            if (e.Start90k <= prev.End90k)
                merged[^1] = new SupEvent(prev.Start90k, Math.Max(prev.End90k, e.End90k));
            else
                merged.Add(e);
        }

        if (merged.Count == 0) throw new InvalidDataException($"SUP 里没有有效的字幕显示区间：{supPath}");
        return merged;
    }

    // ================================================================ FFT（迭代 radix-2 Cooley-Tukey）

    /// <summary>原地 radix-2 复数 FFT；<paramref name="inverse"/> = true 时做 IFFT 并按 n 归一化。</summary>
    internal static void Fft(Complex[] a, bool inverse)
    {
        int n = a.Length;
        if (n <= 1) return;
        if ((n & (n - 1)) != 0) throw new ArgumentException($"FFT 长度必须是 2 的幂（当前 {n}）", nameof(a));

        // 位反转置换
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (a[i], a[j]) = (a[j], a[i]);
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = 2.0 * Math.PI / len * (inverse ? 1.0 : -1.0);
            var wlen = new Complex(Math.Cos(ang), Math.Sin(ang));
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                for (int j = 0; j < half; j++)
                {
                    var u = a[i + j];
                    var v = a[i + j + half] * w;
                    a[i + j] = u + v;
                    a[i + j + half] = u - v;
                    w *= wlen;
                }
            }
        }

        if (inverse)
        {
            double inv = 1.0 / n;
            for (int i = 0; i < n; i++) a[i] = new Complex(a[i].Real * inv, a[i].Imaginary * inv);
        }
    }

    /// <summary>0/1 序列的平均值。</summary>
    private static double Mean(byte[] seq)
    {
        if (seq.Length == 0) return 0;
        long sum = 0;
        foreach (byte v in seq) sum += v;
        return (double)sum / seq.Length;
    }
}
