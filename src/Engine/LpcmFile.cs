using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// Blu-ray LPCM（stream_type 0x80）音轨的 WAV → M2TS 封装。
///
/// 规范依据（零售盘实测 + tsMuxeR lpcmStreamReader.cpp）：
///   · 一帧 = 5 ms 音频 + 4 字节帧头（<c>tests/…</c> 实测 K: 00007.m2ts PID 0x1100，24bit/48kHz/2ch）：
///       byte0..1 = audio_data_payload_size（大端，只算音频字节，不含 4 字节帧头）
///       byte2    = channel_assignment(4bit) &lt;&lt; 4 | sampling_frequency(4bit)
///                  （channel_assignment：1=2ch 里的 0/1？实测 2ch = 3；6ch = 9 等，见 <see cref="ChannelsIndex"/>）
///       byte3    = bits_per_sample_code(2bit) &lt;&lt; 6 | first_frame(1bit) &lt;&lt; 5 | stuffing(5bit)
///                  （bits_per_sample_code = (bits-12)/4；零售盘 first_frame 恒 0）
///     实测：24bit/48k/2ch → 帧头 <c>05 A0 31 C0</c>（payload 1440）、16bit → <c>03 C0 31 40</c>（payload 960）。
///   · PES：stream_id 0xBD、flags1 0x84（data_alignment_indicator=1；11 个零售 LPCM 样本里 9 个为 0x84）、flags2 0x80（仅 PTS）、header_data_length 5、无 PES 扩展;
///     一个 PES 正好一帧（PES_packet_length = 3 + 5 + 4 + payload），PTS 步进 450 tick（5 ms@90kHz）。
///   · 采样顺序：多声道按 Blu-ray 顺序重排（tsMuxeR convertWavToPCM 的 channel remap），
///     奇数声道补一个全零声道凑成偶数；样本由 WAV 的小端转成大端。
///   · PMT ES_info 10 字节（tsMuxeR getTSDescriptor，Blu-ray Table 9-11）：
///       05 08 'HDMV' FF | 80 | audio_presentation_type&lt;&lt;4|sampling_frequency | (bits-12)&lt;&lt;4|0x3F
///     实测：2ch/48k/24bit → <c>05 08 48 44 4D 56 FF 80 31 FF</c>。
/// </summary>
public sealed class LpcmFile
{
    /// <summary>m2ts LPCM 的采样率索引（tsMuxeR m2tsFreqs）。</summary>
    private static readonly int[] M2tsFreqs = { 0, 48000, 0, 0, 96000, 192000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    public string Container = "WAV";
    public int SampleRate { get; private set; } = 48000;
    /// <summary>源 WAV 的声道数（1..8）。</summary>
    public int Channels { get; private set; } = 2;
    /// <summary>位深（16 / 20 / 24）。20 bit 在容器里按 3 字节存（同 tsMuxeR）。</summary>
    public int BitDepth { get; private set; } = 16;
    /// <summary>WAV 是否声明了 LFE（WAVE_FORMAT_EXTENSIBLE 的 channel mask）。只用于描述，不改变布局。</summary>
    public bool LfeExists { get; private set; }
    /// <summary>WAV data 块起点（文件偏移）。</summary>
    public long DataOffset { get; private set; }
    /// <summary>WAV data 块字节数。</summary>
    public long DataBytes { get; private set; }
    /// <summary>5 ms 一帧的音频数据字节数（含奇数声道补零；不含 4 字节帧头）。</summary>
    public int FrameDataBytes { get; private set; }
    /// <summary>5 ms 帧数（末尾不足一帧的补零）。</summary>
    public long FrameCount { get; private set; }
    /// <summary>补齐到偶数后的声道数（1→2、3→4、5→6、7→8）。</summary>
    public int PaddedChannels { get; private set; }
    /// <summary>每样本字节数（16→2；20/24→3）。</summary>
    public int BytesPerSample { get; private set; }

    /// <summary>5 ms 对应的 90 kHz PTS 步进。</summary>
    public const long Step90k = 450;

    public double DurationSeconds => FrameCount * 5.0 / 1000.0;
    public string DurationText => TimeSpan.FromSeconds(DurationSeconds).ToString(@"hh\:mm\:ss\.fff");
    public string FormatText => $"{SampleRate}Hz / {Channels}ch / {BitDepth}bit" + (LfeExists ? " / LFE" : "");

    /// <summary>20bit 与 7/8 声道没有零售真盘样本（只有 2ch/6ch 的 16/24bit 实测过）。</summary>
    public bool IsUnverifiedSpec => BitDepth == 20 || Channels >= 7;

    /// <summary>
    /// 写进报告的“未验证规格”提示（20bit / ≥7 声道；两种都命中时返回两条，顺序固定）。
    /// 这些规格没有零售真盘样本，因此即使做过自造样本 + 独立解码器核对，也仍提示试听关键段落。
    /// 验证方法与结果见 docs/lpcm-verification.md。
    /// </summary>
    public string[] UnverifiedWarnings
    {
        get
        {
            if (!IsUnverifiedSpec) return Array.Empty<string>();
            var list = new List<string>(2);
            if (BitDepth == 20)
                list.Add("⚠ 20bit LPCM：该规格未在零售真盘上验证过，建议注入后在播放器上试听关键段落"
                         + "（提示级，不阻断注入；已用 tsMuxeR 2.7.0 独立解码核对，见 docs/lpcm-verification.md）");
            if (Channels >= 7)
                list.Add($"⚠ {Channels} 声道 LPCM：该规格未在零售真盘上验证过，建议注入后在播放器上试听关键段落"
                         + "（提示级，不阻断注入；已用 ffmpeg pcm_bluray + tsMuxeR 独立解码核对，"
                         + "见 docs/lpcm-verification.md）");
            return list.ToArray();
        }
    }

    /// <summary>一行式短提示（拼进注入消息，让 --apply2 之外的调用路径也能看到；无未验证规格时为 null）。</summary>
    public string? UnverifiedShortWarning
    {
        get
        {
            if (!IsUnverifiedSpec) return null;
            if (BitDepth == 20 && Channels >= 7) return $"20bit + {Channels} 声道 LPCM 未在零售真盘验证";
            if (BitDepth == 20) return "20bit LPCM 未在零售真盘验证";
            return $"{Channels} 声道 LPCM 未在零售真盘验证";
        }
    }


    private int SamplesPerFrame => SampleRate / 200;          // 5 ms
    private int SrcFrameBytes => SamplesPerFrame * Channels * BytesPerSample;

    /// <summary>
    /// 看起来像 LPCM 输入：RIFF/WAVE 头，或 .wav / .pcm / .raw 扩展名（后两者必在 <see cref="Load"/> 里明确报错）。
    /// 只会命中 WAV/裸 PCM 扩展名，不会误判 .ac3 / .dts / .thd / .sup。
    /// </summary>
    public static bool LooksLikeLpcm(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try
        {
            Span<byte> head = stackalloc byte[12];
            int got = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
                while (got < head.Length)
                {
                    int n = fs.Read(head[got..]);
                    if (n <= 0) break;
                    got += n;
                }
            if (got >= 12)
            {
                var h = head[..got];
                if ((h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F'
                     || h[0] == 'r' && h[1] == 'i' && h[2] == 'f' && h[3] == 'f')
                    && h[8] == 'W' && h[9] == 'A' && h[10] == 'V' && h[11] == 'E')
                    return true;
            }
        }
        catch { }
        var ext = Path.GetExtension(path);
        // 只把 .wav/.pcm 当“疑似 LPCM”（.raw 不认：合法 AC-3/TrueHD 裸流也常叫 .raw，不能抢占内容判定）
        return ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".pcm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析 WAV（RIFF/WAVE，PCM 或 WAVE_FORMAT_EXTENSIBLE + PCM 子格式）。失败抛明确异常。</summary>
    public static LpcmFile Load(string path)
    {
        var f = new LpcmFile();
        var info = new FileInfo(path);
        if (info.Length < 44) throw new InvalidDataException($"LPCM 注入未支持：文件太小（{info.Length} 字节），不是合法 WAV");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        Span<byte> h12 = stackalloc byte[12];
        ReadExact(fs, h12, 0, h12.Length);
        bool riff = (h12[0] == 'R' && h12[1] == 'I' && h12[2] == 'F' && h12[3] == 'F')
                    || (h12[0] == 'r' && h12[1] == 'i' && h12[2] == 'f' && h12[3] == 'f');
        if (!riff || h12[8] != 'W' || h12[9] != 'A' || h12[10] != 'V' || h12[11] != 'E')
            throw new InvalidDataException(
                $"LPCM 注入未支持：只接受 RIFF/WAVE 容器（.wav）。裸 PCM（.pcm/.raw）需要先提供声道数/采样率/位深，"
                + $"且 5 ms 帧边界需要与零售盘对拍；当前文件：{Path.GetFileName(path)}");

        // 遍历 chunk 找 fmt / data
        long pos = 12;
        int formatTag = 0, channels = 0, sampleRate = 0, bits = 0, validBits = 0;
        long channelMask = 0;
        bool haveFmt = false;
        long dataOffset = -1, dataBytes = 0;
        var fcc = new byte[4];
        var szbuf = new byte[4];
        while (pos + 8 <= info.Length)
        {
            fs.Seek(pos, SeekOrigin.Begin);
            ReadExact(fs, fcc, 0, 4);
            ReadExact(fs, szbuf, 0, 4);
            long size = BitConverter.ToUInt32(szbuf, 0);
            long body = pos + 8;
            string id = Encoding.ASCII.GetString(fcc);
            if (id == "fmt ")
            {
                if (size < 16) throw new InvalidDataException("LPCM 注入未支持：WAV 的 fmt 块长度不足");
                var fb = new byte[Math.Min(size, 40)];
                fs.Seek(body, SeekOrigin.Begin);
                ReadExact(fs, fb, 0, fb.Length);
                formatTag = BitConverter.ToUInt16(fb, 0);
                channels = BitConverter.ToUInt16(fb, 2);
                sampleRate = (int)BitConverter.ToUInt32(fb, 4);
                bits = BitConverter.ToUInt16(fb, 14);
                if (formatTag == 0xFFFE)
                {
                    if (fb.Length < 40) throw new InvalidDataException("LPCM 注入未支持：WAVE_FORMAT_EXTENSIBLE 的 fmt 块不足 40 字节");
                    validBits = BitConverter.ToUInt16(fb, 18);
                    channelMask = BitConverter.ToUInt32(fb, 20);
                    ushort subFormatTag = BitConverter.ToUInt16(fb, 24);
                    if (subFormatTag != 0x0001)
                        throw new InvalidDataException("LPCM 注入未支持：WAVE_FORMAT_EXTENSIBLE 的子格式不是 PCM");
                }
                else if (formatTag != 0x0001)
                {
                    throw new InvalidDataException($"LPCM 注入未支持：WAV 的 formatTag=0x{formatTag:X4}（只支持 PCM）");
                }
                haveFmt = true;
            }
            else if (id == "data")
            {
                dataOffset = body;
                dataBytes = size;
            }
            if (haveFmt && dataOffset >= 0) break;
            if (size < 0) break;
            pos = body + size + (size & 1);
        }
        if (!haveFmt) throw new InvalidDataException("LPCM 注入未支持：WAV 里找不到 fmt 块");
        if (dataOffset < 0) throw new InvalidDataException("LPCM 注入未支持：WAV 里找不到 data 块");
        if (dataOffset + dataBytes > info.Length) dataBytes = info.Length - dataOffset;
        if (dataBytes <= 0) throw new InvalidDataException("LPCM 注入未支持：WAV 的 data 块为空");

        if (validBits > 0 && validBits <= bits) bits = validBits;
        if (channels < 1 || channels > 8)
            throw new InvalidDataException($"LPCM 注入未支持：声道数 {channels}（Blu-ray LPCM 只允许 1..8）");
        if (sampleRate != 48000 && sampleRate != 96000 && sampleRate != 192000)
            throw new InvalidDataException(
                $"LPCM 注入未支持：采样率 {sampleRate}（Blu-ray LPCM 只允许 48000 / 96000 / 192000）");
        if (bits != 16 && bits != 20 && bits != 24)
            throw new InvalidDataException($"LPCM 注入未支持：位深 {bits}（只允许 16 / 20 / 24）");

        f.Channels = channels;
        f.SampleRate = sampleRate;
        f.BitDepth = bits;
        f.LfeExists = (channelMask & 0x8) != 0;
        f.DataOffset = dataOffset;
        f.DataBytes = dataBytes;
        f.BytesPerSample = bits == 16 ? 2 : 3;
        f.PaddedChannels = channels + (channels & 1);
        int padded = (bits == 20 ? 24 : bits) * sampleRate * f.PaddedChannels / 8 / 200;
        if (padded <= 0) throw new InvalidDataException("LPCM 注入未支持：5 ms 帧长算出 0");
        f.FrameDataBytes = padded;
        long srcFrame = (long)f.SamplesPerFrame * channels * f.BytesPerSample;
        f.FrameCount = (dataBytes + srcFrame - 1) / srcFrame;
        if (f.FrameCount > int.MaxValue)
            throw new InvalidDataException($"LPCM 注入未支持：帧数 {f.FrameCount:N0} 超出内部上限");
        if (f.BytesPerSample * (bits == 20 ? 3 : f.BytesPerSample) != 0) { /* 保持可读性，无实际作用 */ }
        return f;
    }

    /// <summary>Blu-ray LPCM 帧头的 channel_assignment 索引（tsMuxeR convertWavToPCM）。</summary>
    private static int ChannelsIndex(int channels, bool lfe) => channels switch
    {
        1 => 1,
        2 => 3,
        3 => 4 + (lfe ? 1 : 0),
        4 => 6 + (lfe ? 0 : 1),
        5 => 8,
        6 => 9,
        7 => 10,
        8 => 11,
        _ => 3,
    };

    /// <summary>Blu-ray LPCM 帧头的 sampling_frequency 索引。</summary>
    private static int SamplingIndex(int sampleRate) => sampleRate switch
    {
        96000 => 4,
        192000 => 5,
        _ => 1,
    };

    /// <summary>
    /// 按 Blu-ray 顺序重排声道（tsMuxeR convertWavToPCM）：返回 BD 通道位置 → 源 WAV 通道下标。
    /// 6ch：L R C Ls Rs LFE；7ch：L R C Ls Cs Rs LFE(? 按 tsMuxeR 的搬运顺序)；
    /// 8ch：L R C Ls Cs Rs LFE 的 7.1 顺序。奇数声道在最后补全零声道。
    /// </summary>
    private static int[] ChannelOrder(int channels) => channels switch
    {
        6 => new[] { 0, 1, 2, 4, 5, 3 },       // FL FR FC BL BR LFE
        7 => new[] { 0, 1, 2, 5, 3, 4, 6 },    // FL FR FC BL F? BR LFE → 按 tsMuxeR 的搬运结果
        8 => new[] { 0, 1, 2, 6, 4, 5, 7, 3 }, // FL FR FC BL SL SR LFE? → 按 tsMuxeR 的搬运结果
        _ => Enumerable.Range(0, channels).ToArray(),
    };

    /// <summary>读第 <paramref name="frameIndex"/> 个 5 ms 帧，返回完整 PES 载荷（4 字节帧头 + 音频数据）。</summary>
    public byte[] ReadFrame(FileStream fs, long frameIndex)
    {
        if (frameIndex < 0 || frameIndex >= FrameCount)
            throw new ArgumentOutOfRangeException(nameof(frameIndex));
        int samples = SamplesPerFrame;
        var payload = new byte[4 + FrameDataBytes];
        int psize = FrameDataBytes;
        payload[0] = (byte)(psize >> 8);
        payload[1] = (byte)(psize & 0xFF);
        payload[2] = (byte)((ChannelsIndex(Channels, LfeExists) << 4) | SamplingIndex(SampleRate));
        // first_frame 位零售盘实测恒 0；stuffing 0
        payload[3] = (byte)(((BitDepth - 12) / 4) << 6);

        long frameOff = DataOffset + frameIndex * (long)SrcFrameBytes;
        long remain = DataBytes - frameIndex * (long)SrcFrameBytes;
        int srcBytes = (int)Math.Max(0, Math.Min(SrcFrameBytes, remain));
        var src = new byte[srcBytes];
        if (srcBytes > 0)
        {
            fs.Seek(frameOff, SeekOrigin.Begin);
            int got = 0;
            while (got < srcBytes)
            {
                int n = fs.Read(src, got, srcBytes - got);
                if (n <= 0) break;
                got += n;
            }
            srcBytes = got;
        }

        var order = ChannelOrder(Channels);
        int bps = BytesPerSample;
        int w = 4;
        for (int s = 0; s < samples; s++)
        {
            for (int ch = 0; ch < PaddedChannels; ch++)
            {
                int srcCh = ch < order.Length ? order[ch] : -1;
                int off = (s * Channels + srcCh) * bps;
                if (srcCh >= 0 && off + bps <= srcBytes)
                {
                    // WAV 小端 → Blu-ray 大端；20 bit 按 3 字节容器整段翻转（同 tsMuxeR）
                    payload[w + 0] = src[off + bps - 1];
                    if (bps == 3) payload[w + 1] = src[off + 1];
                    else payload[w + 1] = src[off + 0];
                    if (bps == 3) payload[w + 2] = src[off + 0];
                }
                w += bps;
            }
        }
        return payload;
    }

    private static void ReadExact(Stream s, Span<byte> buf, int offset, int count)
    {
        int got = 0;
        while (got < count)
        {
            int n = s.Read(buf[(offset + got)..(offset + count)]);
            if (n <= 0) throw new InvalidDataException("LPCM 注入未支持：WAV 文件被截断");
            got += n;
        }
    }

    /// <summary>PMT 的 LPCM ES_info（10 字节，Blu-ray Table 9-11 / tsMuxeR getTSDescriptor）。</summary>
    public static byte[] BuildEsInfo(int channels, int sampleRate, int bitDepth)
    {
        int presentationType = channels > 2 ? 6 : channels == 2 ? 3 : 1;
        int samplingFrequency = sampleRate == 192000 ? 5 : sampleRate == 96000 ? 4 : 1;
        // 注意：tsMuxer 写的是 (bits_per_sample - 12) << 4，不是再除 4。
        // 零售实测：24bit → 0xC0|0x3F = 0xFF；16bit → 0x40|0x3F = 0x7F。
        int bitsCode = bitDepth - 12;
        return new byte[]
        {
            0x05, 0x08, 0x48, 0x44, 0x4D, 0x56, 0xFF,       // registration_descriptor "HDMV" + stuffing
            0x80,                                           // LPCM 描述符
            (byte)((presentationType << 4) | samplingFrequency),
            (byte)((bitsCode << 4) | 0x3F),
        };
    }
}
