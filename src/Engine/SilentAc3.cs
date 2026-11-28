using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 合成的静音 AC-3 帧统计（帧数 / 帧长 / 时长 / 声道 / 码率）。
/// </summary>
public sealed class SilentAc3Result
{
    /// <summary>生成的总帧数 = ceil(durationMs / 32)。</summary>
    public int Frames;

    /// <summary>每帧字节数（48 kHz：码率 kbps / 250 = kbps × 4 字节）。</summary>
    public int FrameBytes;

    /// <summary>实际时长（秒）= 帧数 × 1536 / 48000 = 帧数 × 0.032。</summary>
    public double DurationSeconds;

    /// <summary>声道数（1 / 2 / 6，含 LFE）。</summary>
    public int Channels;

    /// <summary>目标码率（kbps）。</summary>
    public int BitrateKbps;
}

/// <summary>
/// 免 ffmpeg 的静音 AC-3 合成（TrueHD 的兼容伴轨）。
///
/// 蓝光 TrueHD 轨的 AC-3 伴轨（同一 PID 的第二个子流）只是为了兼容老播放机，
/// 内容不需要与正片一致——直接重复一个合法的静音 AC-3 帧即可，比“解码 TrueHD 再编码”省掉
/// ffmpeg 进程、编码误差和画质损失。
///
/// 实现要点（依据 A/52 与 ffmpeg libavcodec/ac3enc.c，详见 docs/silent-ac3.md）：
///   · 同步字 0B 77 + crc1 + BSI（fscod=0 / frmsizecod / bsid=8 / acmod / lfeon / dialnorm=31）；
///   · 帧长 = 码率 / 250 千字节（48 kHz 一帧 1536 样本 = 32 ms，如 640 kbps → 2560 字节）；
///   · 音频块只写“块 0 必须存在”的最小边信息（耦合策略、衰落/SNR 参数、D65 指数），
///     指数全部拉到最安静的 24 级、不写任何尾数 → 解码输出 PCM 全零；
///   · CRC1 覆盖帧起始字节 2..5/8（含 crc1 字段本身、不含同步字），CRC2 覆盖最后 3/8（含 crc2 字段本身），
///     两者都按 CRC-16/ANSI（poly 0x8005、init 0、MSB-first）计算，使对应区间的余数为 0。
///     crc1 字段在它覆盖的数据之前，用有限域求逆（x^-n mod P）把“后验余数”反算到字段位置——与
///     ffmpeg ac3enc.c 的 crc_inv 做法一致；CRC2 在帧尾，直接按常规追加。
///   · 写盘后立刻用 <see cref="Ac3File.LoadStreaming"/> 回读，帧数 / 采样率 / 声道 / 码率 / 每帧字节必须与预期一致。
/// </summary>
public static class SilentAc3
{
    // ================================================================ A/52 常量

    /// <summary>AC-3 一帧的 PCM 样本数（48 kHz → 32 ms）。</summary>
    public const int SamplesPerFrame = 1536;

    /// <summary>48 kHz 下 AC-3 一帧的帧长（毫秒）。</summary>
    public const int FrameDurationMs = 32;

    /// <summary>AC-3 标准码流 ID（蓝光 AC-3 用 8；6 = 备用语法，不支持）。</summary>
    private const int BsidAc3 = 8;

    /// <summary>
    /// 48 kHz 帧长表（A/52 Table 5.18）：值 = 帧长（16 位字），下标 = frmsizecod。
    /// 帧字节数 = 表值 × 2；对应码率（kbps）= 表值 / 2（1536 样本 = 32 ms）。
    /// </summary>
    private static readonly int[] FrameWords48 =
    {
        64, 64, 80, 80, 96, 96, 112, 112, 128, 128, 160, 160, 192, 192, 224, 224,
        256, 256, 320, 320, 384, 384, 448, 448, 512, 512, 640, 640, 768, 768,
        896, 896, 1024, 1024, 1152, 1152, 1280, 1280,
    };

    /// <summary>合法码率表（kbps），与 <see cref="FrameWords48"/> 的偶数码一一对应。</summary>
    private static readonly int[] Bitrates48 =
    {
        32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448,
        512, 576, 640,
    };

    /// <summary>AC-3 CRC 多项式 x^16 + x^15 + x^2 + 1（含 x^16 项，17 位）。</summary>
    private const uint CrcPoly = 0x18005;

    /// <summary>CRC-16 生成多项式低 16 位（x^16 + x^15 + x^2 + 1 去掉最高位）。</summary>
    private const int CrcPoly16 = 0x8005;

    /// <summary>指数分组编码：3 个差分指数（各 0..4，实际增量 = 值 - 2）打包成 7 bit，code = a*25 + b*5 + c。</summary>
    private static int ExpAcc(int d0, int d1, int d2) => d0 * 25 + d1 * 5 + d2;

    /// <summary>三个差分指数均为 0（增量 +0，保持当前绝对指数）。</summary>
    private static readonly int ExpGroupHold = ExpAcc(2, 2, 2);

    /// <summary>+2 / +2 / +2（把绝对指数从 15 抬到 21）。</summary>
    private static readonly int ExpGroupUp222 = ExpAcc(4, 4, 4);

    /// <summary>+2 / +1 / 0（把绝对指数从 21 抬到 23 / 24 / 24）。</summary>
    private static readonly int ExpGroupUp210 = ExpAcc(4, 3, 2);

    /// <summary>块 0 起始绝对指数（4 bit 字段上限 15；再靠上面的两组长到 24 = 最安静）。</summary>
    private const int AbsExpStart = 15;

    /// <summary>满带宽的 bandwidth_code（end_freq = 60*3 + 73 = 253 个频点）。</summary>
    private const int BandwidthCodeMax = 60;

    /// <summary>块 0 必须携带的 bit allocation 参数（11 bit：slow_decay/fast_decay/slow_gain/db_per_bit/floor 各 0）。</summary>
    private const int BitAllocParamBits = 2 + 2 + 2 + 2 + 3;

    /// <summary>慢衰减等参数全 0 时写 11 bit，全部为 0（合法的 A/52 索引 0）。</summary>
    private const int BitAllocParamValue = 0;

    /// <summary>csnr 字段写 15（对应 csnr = (15 - 15) &lt;&lt; 4 = 0）。</summary>
    private const int CsrnCode = 15;

    /// <summary>dialnorm 写 31（-31 dB，最常见值）。</summary>
    private const int DialNorm = 31;

    // ================================================================ 入口

    /// <summary>
    /// 生成静音 AC-3 流文件。
    /// </summary>
    /// <param name="dstPath">输出 AC-3 裸流路径（已存在会被覆盖）</param>
    /// <param name="durationMs">目标时长（毫秒，&gt; 0）；帧数 = ceil(durationMs / 32)</param>
    /// <param name="bitrateKbps">目标码率（32..640 kbps，必须是 A/52 48 kHz 码率表里的值）</param>
    /// <param name="channels">声道数：1（acmod 1）/ 2（acmod 2）/ 6（acmod 7 + lfeon）</param>
    /// <returns>帧数 / 帧长 / 实际时长 / 声道 / 码率；生成后已用 <see cref="Ac3File"/> 回读自检</returns>
    /// <exception cref="InvalidDataException">参数非法，或帧太小装不下合法的静音帧，或回读自检不一致</exception>
    public static SilentAc3Result Create(string dstPath, long durationMs, int bitrateKbps, int channels)
    {
        if (string.IsNullOrWhiteSpace(dstPath))
            throw new InvalidDataException("输出路径为空");
        if (durationMs <= 0)
            throw new InvalidDataException($"时长 {durationMs} ms 非法（必须 > 0）");
        if (bitrateKbps < 32 || bitrateKbps > 640)
            throw new InvalidDataException($"码率 {bitrateKbps} kbps 超出 AC-3 规范范围（32 ~ 640 kbps）");

        int frmsizecod = Frmsizecod48(bitrateKbps);
        int frameBytes = FrameWords48[frmsizecod] * 2;

        int acmod = channels switch { 1 => 1, 2 => 2, 6 => 7, _ => -1 };
        if (acmod < 0 || channels == 0)
            throw new InvalidDataException($"声道数 {channels} 不支持（只能 1 / 2 / 6）");
        int lfeon = channels == 6 ? 1 : 0;
        int fbw = FbwChannels(acmod);          // 全带宽声道数（不含 LFE）

        int bandwidthCode = ChooseBandwidthCode(acmod, fbw, lfeon, frameBytes);
        if (bandwidthCode < 0)
            throw new InvalidDataException(
                $"帧太小：{channels} 声道 / {bitrateKbps} kbps 只有 {frameBytes} 字节/帧，"
                + $"装不下合法的 AC-3 静音帧（至少需要 {(MinWireBits(acmod, fbw, lfeon) + 7) / 8 + 2} 字节/帧，"
                + $"可换更高码率，如 640 kbps）");

        long frames = (durationMs + FrameDurationMs - 1) / FrameDurationMs;
        if (frames > int.MaxValue)
            throw new InvalidDataException($"时长 {durationMs} ms 过长（帧数超过 {int.MaxValue:N0}）");

        byte[] frame = BuildFrame(frameBytes, frmsizecod, acmod, lfeon, fbw, bandwidthCode);

        // ---- 写盘：同一帧重复（AC-3 是定长帧，按 32 ms 一帧拼接即成） ----
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(dstPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        catch (Exception ex)
        {
            throw new InvalidDataException("无法创建输出目录：" + ex.Message);
        }

        try
        {
            using (var fs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var outBuf = new BufferedStream(fs, 1 << 20))
            {
                for (long i = 0; i < frames; i++) outBuf.Write(frame, 0, frame.Length);
            }
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new IOException($"写 AC-3 文件失败：{ex.Message}", ex);
        }

        // ---- 回读自检：帧数 / 采样率 / 声道 / 码率 / 每帧字节必须与预期一致 ----
        try
        {
            var back = Ac3File.LoadStreaming(dstPath);
            if (back.Frames.Count != frames)
                throw new InvalidDataException($"回读帧数 {back.Frames.Count} ≠ 生成 {frames}");
            if (back.SampleRate != 48000)
                throw new InvalidDataException($"回读采样率 {back.SampleRate} ≠ 48000");
            if (back.Channels != channels)
                throw new InvalidDataException($"回读声道 {back.Channels} ≠ {channels}（acmod/lfeon 写错）");
            if (back.BitrateKbps != bitrateKbps)
                throw new InvalidDataException($"回读码率 {back.BitrateKbps} kbps ≠ {bitrateKbps}");
            long bad = back.Frames.Count(x => x.Size != frameBytes);
            if (bad > 0)
                throw new InvalidDataException($"{bad} 帧的帧长 ≠ {frameBytes} 字节");
            long expectBytes = frames * frameBytes;
            long actualBytes = new FileInfo(dstPath).Length;
            if (actualBytes != expectBytes)
                throw new InvalidDataException($"文件大小 {actualBytes:N0} ≠ {expectBytes:N0} 字节");
        }
        catch (Exception ex) when (ex is not InvalidDataException)
        {
            throw new InvalidDataException("回读自检失败：" + ex.Message);
        }

        return new SilentAc3Result
        {
            Frames = (int)frames,
            FrameBytes = frameBytes,
            DurationSeconds = frames * (double)SamplesPerFrame / 48000,
            Channels = channels,
            BitrateKbps = bitrateKbps,
        };
    }

    // ================================================================ 参数 / 帧结构

    /// <summary>码率 → frmsizecod（必须是 48 kHz 表里的精确值；用偶数码，与 ffmpeg 编码器一致）。</summary>
    /// <exception cref="InvalidDataException">码率不在 A/52 48 kHz 码率表里</exception>
    public static int Frmsizecod48(int bitrateKbps)
    {
        for (int i = 0; i < Bitrates48.Length; i++)
        {
            if (Bitrates48[i] == bitrateKbps) return i * 2;
        }
        throw new InvalidDataException(
            $"码率 {bitrateKbps} kbps 不是 AC-3 48 kHz 的合法码率（可选：{string.Join(" / ", Bitrates48)} kbps）");
    }

    /// <summary>acmod → 全带宽声道数（1/0=2（双单声道按 2）、1/0=1、2/0=2、3/0=3、2/1=3、3/1=4、2/2=4、3/2=5）。</summary>
    private static int FbwChannels(int acmod) => acmod switch
    {
        0 => 2, 1 => 1, 2 => 2, 3 => 3, 4 => 3, 5 => 4, 6 => 4, 7 => 5, _ => 2,
    };

    /// <summary>bandwidth_code → 块内指数分组数（A/52：end_freq = code*3 + 73，D15 每组 3 个指数）。</summary>
    private static int ExpGroups(int bandwidthCode) => (bandwidthCode * 3 + 73 + 3 - 4) / 3;

    /// <summary>
    /// 选 bandwidth_code：帧装得下就用满带宽 60，否则逐级降到 0。
    /// 静音帧对带宽没有要求（本来就没有内容），降带宽只是为了让最小合法帧塞进低码率帧长。
    /// 返回 -1 表示连 bandwidth_code=0 都装不下（帧太小）。
    /// </summary>
    private static int ChooseBandwidthCode(int acmod, int fbw, int lfeon, int frameBytes)
    {
        int availBits = (frameBytes - 2) * 8;      // 帧尾 2 字节留给 crc2
        for (int code = BandwidthCodeMax; code >= 0; code--)
        {
            if (WireBits(acmod, fbw, lfeon, code) <= availBits) return code;
        }
        return -1;
    }

    /// <summary>最小合法静音帧的比特数（bandwidth_code = 0，即下限）。</summary>
    private static int MinWireBits(int acmod, int fbw, int lfeon) => WireBits(acmod, fbw, lfeon, 0);

    /// <summary>
    /// 一帧实际写出的比特数（含 16 bit 同步字 + 16 bit crc1）：
    /// 帧头 + BSI + 6 个 audio block（块 0 带全新指数/参数，其余 5 块全部 reuse）。
    /// 用于选 bandwidth_code，并在构帧时断言不越过 crc2 位置。
    /// </summary>
    private static int WireBits(int acmod, int fbw, int lfeon, int bandwidthCode)
    {
        int channels = fbw + lfeon;
        int ngrps = ExpGroups(bandwidthCode);

        // BSI（不含同步字 / crc1 的 32 bit）
        int bsi = 2 + 6 + 5 + 3 + 3;                                  // fscod + frmsizecod + bsid + bsmod + acmod
        if ((acmod & 1) != 0 && acmod != 1) bsi += 2;                  // cmixlev
        if ((acmod & 4) != 0) bsi += 2;                               // surmixlev
        if (acmod == 2) bsi += 2;                                     // dsurmod
        bsi += 1;                                                     // lfeon
        bsi += 5;                                                     // dialnorm
        bsi += 1 + 1 + 1;                                             // compre / langcode / audprodie（全 0，无后续字段）
        bsi += 1 + 1;                                                 // copyrightb / origbs
        bsi += 1 + 1;                                                 // timecod1e / timecod2e（bsid=8 分支）
        bsi += 1;                                                     // addbsie

        // 块 0：全新指数 + 参数；块 1..5 全部 reuse
        int block0 = 32 /* 同步字 + crc1 */ + bsi;
        block0 += fbw;                                                // block switch flags
        block0 += fbw;                                                // dither flags（全 0）
        block0 += 1;                                                  // dynrnge
        block0 += 1;                                                  // cplstre = 1（块 0 必须有）
        block0 += 1;                                                  // cpl_in_use = 0
        if (acmod == 2) block0 += 1 + 4;                              // 立体声 rematrixing：策略 + 4 个 band flag
        block0 += 2 * fbw + lfeon;                                    // exponent strategy（全 D15）
        block0 += 6 * fbw;                                            // bandwidth_code
        block0 += fbw * (4 + 7 * ngrps + 2);                          // absexp + ngrps×7 bit + gainrng
        if (lfeon != 0) block0 += 4 + 7 * 2;                          // LFE：absexp + 2 组（num_exp_groups=2）
        block0 += 1 + BitAllocParamBits;                              // bit allocation info（块 0 必须有）
        block0 += 1 + 6 + channels * 7;                               // snr offsets（块 0 必须有）
        block0 += 1 + 1;                                              // dba syntax + skip

        int blockX = fbw + fbw + 1 + 1;                               // block switch + dither + dynrnge + cplstre
        if (acmod == 2) blockX += 1;                                  // rematrixing reuse
        blockX += 2 * fbw + lfeon;                                    // exponent strategy（reuse）
        blockX += 1 + 1;                                              // bit allocation / snr（reuse）
        blockX += 1 + 1;                                              // dba + skip

        return block0 + 5 * blockX;
    }

    /// <summary>
    /// 构造一帧静音 AC-3（含同步字、BSI、6 个 audio block、crc1 / crc2）。
    /// </summary>
    private static byte[] BuildFrame(int frameBytes, int frmsizecod, int acmod, int lfeon, int fbw, int bandwidthCode)
    {
        var frame = new byte[frameBytes];
        var bw = new BitWriter(frame);

        // ---- 帧头 + BSI（A/52 §5.4.1.2） ----
        bw.Write(16, 0x0B77);       // syncword
        bw.Write(16, 0);            // crc1 占位，最后回填
        bw.Write(2, 0);             // fscod = 0（48 kHz）
        bw.Write(6, frmsizecod);    // frmsizecod
        bw.Write(5, BsidAc3);       // bsid = 8（标准 AC-3）
        bw.Write(3, 0);             // bsmod = 0（主音频）
        bw.Write(3, acmod);
        if ((acmod & 1) != 0 && acmod != 1) bw.Write(2, 0);   // cmixlev
        if ((acmod & 4) != 0) bw.Write(2, 0);                // surmixlev
        if (acmod == 2) bw.Write(2, 0);                      // dsurmod
        bw.Write(1, lfeon);
        bw.Write(5, DialNorm);
        bw.Write(1, 0);             // compre = 0（不带压缩控制字）
        bw.Write(1, 0);             // langcode = 0
        bw.Write(1, 0);             // audprodie = 0
        bw.Write(1, 0);             // copyrightb = 0
        bw.Write(1, 1);             // origbs = 1（原始码流）
        bw.Write(1, 0);             // timecod1e = 0
        bw.Write(1, 0);             // timecod2e = 0
        bw.Write(1, 0);             // addbsie = 0

        // ---- 6 个 audio block ----
        int ngrps = ExpGroups(bandwidthCode);
        int channels = fbw + lfeon;
        for (int blk = 0; blk < 6; blk++)
        {
            // block switch flags（0 = 长块）
            for (int ch = 0; ch < fbw; ch++) bw.Write(1, 0);
            // dither flags（0 = 不用 A/52 抖动；抖动会在 bap=0 的频点生成噪声）
            for (int ch = 0; ch < fbw; ch++) bw.Write(1, 0);
            // 动态范围（acmod != 0 时 1 bit）
            bw.Write(1, 0);

            // 耦合策略：块 0 必须存在（cplstre=1），但不用耦合（cpl_in_use=0）
            if (blk == 0)
            {
                bw.Write(1, 1);
                bw.Write(1, 0);
            }
            else
            {
                bw.Write(1, 0);     // 沿用上一块 → 都不用耦合
            }

            // 立体声 rematrixing 策略（块 0 必须存在）
            if (acmod == 2)
            {
                if (blk == 0)
                {
                    bw.Write(1, 1);             // 新策略
                    for (int b = 0; b < 4; b++) bw.Write(1, 0);
                }
                else
                {
                    bw.Write(1, 0);             // reuse
                }
            }

            // 指数策略：块 0 用 D15（新指数），其余块 reuse（沿用块 0 的安静指数）
            if (blk == 0)
            {
                for (int ch = 0; ch < fbw; ch++) bw.Write(2, 1);   // D15
                if (lfeon != 0) bw.Write(1, 1);                    // LFE 只有 1 bit：D15
            }
            else
            {
                for (int ch = 0; ch < fbw; ch++) bw.Write(2, 0);   // EXP_REUSE
                if (lfeon != 0) bw.Write(1, 0);
            }

            if (blk == 0)
            {
                // 各全带宽声道的带宽码（指数更新时才带）
                for (int ch = 0; ch < fbw; ch++) bw.Write(6, bandwidthCode);

                // 指数：绝对指数 15 → 两组长到 24（最安静），其余组保持
                for (int ch = 0; ch < fbw; ch++)
                {
                    WriteExponents(bw, ngrps);
                    bw.Write(2, 0);                             // gainrng
                }
                if (lfeon != 0)
                {
                    bw.Write(4, AbsExpStart);                   // LFE absexp
                    bw.Write(7, ExpGroupUp222);                 // 15 → 17/19/21
                    bw.Write(7, ExpGroupUp210);                 // 21 → 23/24/24
                }

                // bit allocation info（块 0 必须存在）
                bw.Write(1, 1);
                bw.Write(2 + 2 + 2 + 2 + 3, BitAllocParamValue);
                // SNR offsets（块 0 必须存在）：csnr + 每个声道的 snr offset / fast gain
                bw.Write(1, 1);
                bw.Write(6, CsrnCode);
                for (int ch = 0; ch < channels; ch++)
                {
                    bw.Write(4, 0);                             // snr offset
                    bw.Write(3, 0);                             // fast gain
                }
            }
            else
            {
                bw.Write(1, 0);                                 // bit allocation info：reuse
                bw.Write(1, 0);                                 // snr offsets：reuse
            }

            bw.Write(1, 0);         // delta bit allocation：无
            bw.Write(1, 0);         // skip：无
        }

        // 剩余字节保持 0：尾数 / 辅助数据全 0（指数已是 24，任何残留噪声都低于 16 bit 的 1 LSB）
        if (bw.BitLength > (frameBytes - 2) * 8)
            throw new InvalidDataException($"内部错误：帧内容 {bw.BitLength} bit 超过帧容量 {(frameBytes - 2) * 8} bit");

        FillCrcs(frame, frameBytes);
        return frame;
    }

    /// <summary>写一个全带宽声道的指数：绝对指数 15 起，前两组长到 24，其余保持 24。</summary>
    private static void WriteExponents(BitWriter bw, int ngrps)
    {
        bw.Write(4, AbsExpStart);           // absexp（4 bit，0..15）
        bw.Write(7, ExpGroupUp222);         // +2/+2/+2 → 17 / 19 / 21
        bw.Write(7, ExpGroupUp210);         // +2/+1/+0 → 23 / 24 / 24
        for (int g = 2; g < ngrps; g++) bw.Write(7, ExpGroupHold);
    }

    /// <summary>
    /// 计算并回填 crc1 / crc2（A/52 §5.4.1.1、§7.10.1）：
    ///   · crc1 覆盖帧起始的 5/8（含 crc1 字段本身，不含 2 字节同步字），使该区间 CRC16 余数为 0；
    ///     因为字段在数据之前，用 x^(-(8·fs58-16)) mod P 把余数反算到字段位置（同 ffmpeg ac3enc.c 的 crc_inv）；
    ///   · crc2 覆盖最后 3/8（含 crc2 字段本身），字段在尾部，直接按常规把前 3/8 的余数写成大端即可。
    /// 写完后整体校验：CRC16(frame[2..frameBytes]) == 0。
    /// </summary>
    private static void FillCrcs(byte[] frame, int frameBytes)
    {
        int fs58 = ((frameBytes >> 2) + (frameBytes >> 4)) << 1;    // 5/8 帧长（字节）
        int crc1Raw = Crc16(frame, 4, fs58 - 4);                    // 同步字与 crc1 之外的 5/8 部分
        int crc1 = (int)MulPoly(PowPoly(CrcPoly >> 1, 8 * fs58 - 16), (uint)crc1Raw);
        frame[2] = (byte)(crc1 >> 8);
        frame[3] = (byte)crc1;

        int crc2 = Crc16(frame, fs58, frameBytes - 2 - fs58);
        frame[frameBytes - 2] = (byte)(crc2 >> 8);
        frame[frameBytes - 1] = (byte)crc2;

        if (Crc16(frame, 2, frameBytes - 2) != 0)
            throw new InvalidDataException("内部错误：AC-3 帧 CRC 自检失败（crc1/crc2 与多项式不匹配）");
    }

    // ================================================================ CRC-16（A/52 §7.10.1）

    /// <summary>
    /// CRC-16/ANSI：poly 0x8005、init 0、MSB-first、无最终异或（与 ffmpeg AV_CRC_16_ANSI 的规范值一致）。
    /// </summary>
    private static int Crc16(byte[] data, int offset, int count)
    {
        int crc = 0;
        for (int i = 0; i < count; i++)
        {
            crc ^= data[offset + i] << 8;
            for (int b = 0; b < 8; b++)
                crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ CrcPoly16) & 0xFFFF : (crc << 1) & 0xFFFF;
        }
        return crc;
    }

    /// <summary>GF(2)[x]/(x^16+x^15+x^2+1) 上的乘法（17 位多项式，0x18005）。</summary>
    private static uint MulPoly(uint a, uint b)
    {
        uint c = 0;
        while (a != 0)
        {
            if ((a & 1) != 0) c ^= b;
            a >>= 1;
            b <<= 1;
            if ((b & (1u << 16)) != 0) b ^= CrcPoly;
        }
        return c;
    }

    /// <summary>a^n（GF(2)[x]/(x^16+x^15+x^2+1) 快速幂）。</summary>
    private static uint PowPoly(uint a, int n)
    {
        uint r = 1;
        while (n > 0)
        {
            if ((n & 1) != 0) r = MulPoly(r, a);
            a = MulPoly(a, a);
            n >>= 1;
        }
        return r;
    }

    // ================================================================ 位写入器

    /// <summary>MSB-first 位写入器：直接写进零初始化的帧缓冲区（不覆盖未写到的 0 位）。</summary>
    private sealed class BitWriter
    {
        private readonly byte[] _buf;
        private int _bitPos;

        public BitWriter(byte[] buf) => _buf = buf;

        /// <summary>已写入的比特数。</summary>
        public int BitLength => _bitPos;

        /// <summary>写入 n bit（n ≤ 32），高位先写。</summary>
        public void Write(int bits, int value)
        {
            for (int i = bits - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0)
                    _buf[_bitPos >> 3] |= (byte)(0x80 >> (_bitPos & 7));
                _bitPos++;
            }
        }
    }

    // ================================================================ 文本辅助（报告用）

    /// <summary>时间文本（hh:mm:ss.mmm）。</summary>
    public static string Hms(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}";
    }
}
