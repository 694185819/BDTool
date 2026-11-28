using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 一个 DTS-HD 访问单元（AU）：1 个核心帧 + 0..n 个扩展子流帧；纯扩展流时只有扩展帧。
/// 蓝光里一个 AU 就是一路音频的 PES 数据单元，PTS 按 AU 的样本数推进。
/// </summary>
public sealed class DtsAu
{
    /// <summary>AU 在裸流中的起始偏移（有核心帧时 = 核心帧起点）。</summary>
    public long Offset { get; init; }
    /// <summary>AU 总字节数 = 核心帧 + 全部扩展帧。</summary>
    public int Size { get; init; }
    /// <summary>核心帧字节数（纯扩展流为 0）。</summary>
    public int CoreSize { get; init; }
    /// <summary>扩展子流字节数。</summary>
    public int ExtSize => Size - CoreSize;
    public bool HasCore => CoreSize > 0;
    /// <summary>本 AU 携带的 PCM 样本数（核心帧 npcmblocks*32，通常 512）。</summary>
    public int Samples { get; init; }
}

/// <summary>
/// DTS / DTS-HD 裸流解析（流式，绝不整文件读入）：
///   * 核心帧同步字 0x7FFE8001；扩展子流帧同步字 0x64582025（DTS-HD EXSS，内含 XLL/XBR/... 组件）；
///   * 一个 AU = 1 个核心帧 + 紧随其后的若干扩展帧（蓝光 DTS-HD 的常规组织方式）；
///   * .dtshd 文件开头的 DTSHDHDR 块链会自动跳过（取 STRMDATA 的起点与长度）；
///   * 普通 DTS 核心流每个 AU 只有一个核心帧，对外行为与旧实现保持一致。
/// </summary>
public sealed class DtsFile
{
    // ---- 蓝光 / DTS 规范常量 ----
    private const uint CoreSyncWord = 0x7FFE8001;
    private const uint ExssSyncWord = 0x64582025;
    private const int ExssMaskCore = 0x010;
    private const int ExssMaskXbr = 0x020;
    private const int ExssMaskXxch = 0x040;
    private const int ExssMaskX96 = 0x080;
    private const int ExssMaskLbr = 0x100;
    private const int ExssMaskXll = 0x200;
    private const int ExssMaskRsv1 = 0x400;
    private const int ExssMaskRsv2 = 0x800;

    /// <summary>DTS 核心帧头里的传输码率表（旧实现用它反推采样率，保持一致）。</summary>
    private static readonly int[] RateTable =
    {
        32, 56, 64, 96, 112, 128, 192, 224, 256, 320, 384, 448, 512, 576, 640, 768,
        960, 1024, 1152, 1280, 1344, 1408, 1411, 1472, 1536, 0, 0, 0, 0, 0, 0, 0
    };

    private static readonly int[] ModeChannels =
    {
        1, 2, 2, 2, 2, 3, 3, 4, 4, 5, 6, 6, 6, 7, 8, 8
    };

    private static readonly int[] CandidateRates =
    {
        8000, 16000, 32000, 11025, 22050, 44100, 48000, 96000, 88200, 176400, 192000
    };

    /// <summary>核心帧头的 Core Audio Sample Rate 码表（0 表示保留值）。</summary>
    private static readonly int[] CoreSampleRates =
    {
        8000, 16000, 32000, 11025, 22050, 44100, 48000, 96000, 88200, 176400, 192000, 352800, 384000, 0, 0, 0
    };

    /// <summary>扩展子流（EXSS）描述符里的最大采样率码表。</summary>
    private static readonly int[] ExssSampleRates =
    {
        8000, 16000, 32000, 64000, 128000, 22050, 44100, 88200,
        176400, 352800, 12000, 24000, 48000, 96000, 192000, 384000
    };

    private const int WindowSize = 4 << 20;

    // ---- 解析结果 ----

    /// <summary>AU 列表（顺序即播放顺序）。</summary>
    public List<DtsAu> Aus { get; } = new();

    /// <summary>兼容旧接口：每项 = 一个 AU 的 (起始偏移, 总字节数)。普通 DTS 核心流时即核心帧。</summary>
    public List<(long Offset, int Size)> Frames { get; } = new();

    /// <summary>容器头类型（.dtshd 为 "DTSHDHDR"；裸流为空）。</summary>
    public string Container { get; private set; } = "";
    /// <summary>裸流起点（容器头之后）。</summary>
    public long DataStart { get; private set; }
    /// <summary>实际解析进 AU 的裸流字节数。</summary>
    public long StreamBytes { get; private set; }
    /// <summary>容器头里 STRMDATA 声明的长度（裸流为 0）。</summary>
    public long DeclaredStreamLength { get; private set; }
    /// <summary>文件末尾不属于裸流的字节数（如 .dtshd 的 NAVI-TBL 元数据块）。</summary>
    public long TailBytes { get; private set; }

    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;
    public int BitrateKbps { get; private set; }
    /// <summary>每个 AU 的样本数（核心帧 npcmblocks*32）。</summary>
    public int SamplesPerFrame { get; private set; } = 512;
    /// <summary>位深（DTS-HD 取扩展描述符；普通 DTS 核心未知，报 16）。</summary>
    public int BitDepth { get; private set; } = 16;

    /// <summary>存在扩展子流帧（即 DTS-HD）。</summary>
    public bool IsDtsHd { get; private set; }
    /// <summary>扩展组件含 XLL（DTS-HD MA）。</summary>
    public bool HasXll { get; private set; }
    /// <summary>扩展组件含 XBR/XXCH/X96（DTS-HD HRA）。</summary>
    public bool HasHra { get; private set; }

    public int CoreFrames { get; private set; }
    public int ExtensionFrames { get; private set; }
    public int AuCount => Aus.Count;

    /// <summary>一个 AU 在 90kHz 时间轴上的步进（PTS 增量）。</summary>
    public long Step90k { get; private set; } = 960;
    /// <summary>按 AU 样本数与有效采样率算出的总时长（秒）。</summary>
    public double DurationSeconds { get; private set; }

    public string ProfileText => !IsDtsHd ? "DTS" : HasXll ? "DTS-HD MA" : "DTS-HD HRA";
    public string DurationText => TimeSpan.FromSeconds(DurationSeconds).ToString(@"hh\:mm\:ss\.fff");

    /// <summary>快速嗅探：核心同步字 / 扩展同步字 / .dtshd 容器头。</summary>
    public static bool LooksLikeDts(string path)
    {
        Span<byte> head = stackalloc byte[8];
        int got = 0;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
            while (got < head.Length)
            {
                int n = fs.Read(head[got..]);
                if (n <= 0) break;
                got += n;
            }
        return LooksLikeDtsHead(head[..got]);
    }

    public static bool LooksLikeDtsHead(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 4)
        {
            if (head[0] == 0x7F && head[1] == 0xFE && head[2] == 0x80 && head[3] == 0x01) return true;
            if (head[0] == 0x64 && head[1] == 0x58 && head[2] == 0x20 && head[3] == 0x25) return true;
        }
        return head.Length >= 8
               && head[0] == (byte)'D' && head[1] == (byte)'T' && head[2] == (byte)'S' && head[3] == (byte)'H'
               && head[4] == (byte)'D' && head[5] == (byte)'H' && head[6] == (byte)'D' && head[7] == (byte)'R';
    }

    public static DtsFile Load(string path)
    {
        var f = new DtsFile();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long fileLen = fs.Length;
        var w = new Window(fs);

        // ---- 1) 容器头：.dtshd = DTSHDHDR 块链，取 STRMDATA 的起点/长度 ----
        long dataStart = 0;
        long declared = 0;
        if (w.Ensure(0, 8) && w.Ascii(0, 8) == "DTSHDHDR")
        {
            f.Container = "DTSHDHDR";
            // 块链：8 字节 ID + 8 字节大端长度 + 负载；首个块就是 DTSHDHDR 自己
            long q = 0;
            while (q + 16 <= fileLen && w.Ensure(q, 16))
            {
                string id = w.Ascii(q, 8);
                ulong rawLen = w.U64(q + 8);
                long len = rawLen > (ulong)long.MaxValue ? -1 : (long)rawLen;
                if (id == "STRMDATA")
                {
                    dataStart = q + 16;
                    declared = len;
                    break;
                }
                if (len < 0 || len > fileLen) break;
                q = q + 16 + len;
            }
            if (dataStart <= 0 || dataStart >= fileLen)
                throw new InvalidDataException("DTS-HD 容器头里找不到 STRMDATA 数据块");
        }
        f.DataStart = dataStart;
        f.DeclaredStreamLength = declared;
        long dataEnd = declared > 0 && dataStart + declared <= fileLen ? dataStart + declared : fileLen;
        if (dataEnd <= dataStart) throw new InvalidDataException("DTS 流长度为 0");

        // ---- 2) 判定裸流类型：核心帧开头还是扩展帧开头 ----
        long p = dataStart;
        bool extOnly;
        var head = w.Get(dataStart, 12);
        if (IsCore(head)) extOnly = false;
        else if (IsExss(head)) extOnly = true;
        else
        {
            long coreAt = FindMarker(w, dataStart, dataEnd, wantCore: true, out bool gotCore);
            if (gotCore && coreAt >= 0) { p = coreAt; extOnly = false; }
            else
            {
                long exssAt = FindMarker(w, dataStart, dataEnd, wantCore: false, out bool gotExss);
                if (!gotExss || exssAt < 0) throw new InvalidDataException("没有解析到 DTS 帧");
                p = exssAt;
                extOnly = true;
            }
        }

        // ---- 3) 顺序切 AU ----
        CoreHeader firstCore = default;
        ExssInfo firstExss = default;
        bool haveCore = false, haveExss = false;
        long totalAuBytes = 0;

        if (!extOnly)
        {
            while (p + 12 <= dataEnd)
            {
                var hb = w.Get(p, 12);
                if (!TryParseCore(hb, out var ch) || p + ch.FrameSize > dataEnd)
                {
                    long nxt = FindMarker(w, p + 1, dataEnd, wantCore: true, out bool got);
                    if (nxt < 0 || !got) break;
                    p = nxt;
                    continue;
                }

                int coreSize = ch.FrameSize;
                long q = p + coreSize;
                int extSize = 0, extCount = 0;
                ExssInfo ex = default;
                bool gotEx = false;

                // 核心帧之后可能跟若干扩展子流帧（蓝光常规是 1 个）
                while (q + 8 <= dataEnd && w.Ensure(q, 4) && IsExss(w.Get(q, 4)))
                {
                    if (!TryParseExss(w, q, dataEnd, out var ei) || ei.FrameSize <= 0 || q + ei.FrameSize > dataEnd)
                        break;
                    if (!gotEx) { ex = ei; gotEx = true; }
                    extSize += ei.FrameSize;
                    extCount++;
                    q += ei.FrameSize;
                    if (extCount > 8) break;
                }

                // 普通 DTS 核心流沿用旧判别：下一处不是核心同步字就不要这一帧（防止音频数据里的假同步字）
                if (extCount == 0 && q + 4 <= dataEnd && !IsCore(w.Get(q, 4)))
                {
                    long nxt = FindMarker(w, p + 1, dataEnd, wantCore: true, out bool got);
                    if (nxt < 0 || !got) break;
                    p = nxt;
                    continue;
                }

                if (!haveCore)
                {
                    firstCore = ch;
                    haveCore = true;
                    f.SamplesPerFrame = ch.Samples;
                }
                if (gotEx && !haveExss)
                {
                    firstExss = ex;
                    haveExss = true;
                    f.IsDtsHd = true;
                    f.HasXll = (ex.ExtMask & ExssMaskXll) != 0;
                    f.HasHra = (ex.ExtMask & (ExssMaskXbr | ExssMaskXxch | ExssMaskX96)) != 0;
                }
                if (gotEx) f.IsDtsHd = true;

                int auSize = coreSize + extSize;
                f.Aus.Add(new DtsAu
                {
                    Offset = p,
                    Size = auSize,
                    CoreSize = coreSize,
                    Samples = ch.Samples,
                });
                f.Frames.Add((p, auSize));
                f.CoreFrames++;
                f.ExtensionFrames += extCount;
                totalAuBytes += auSize;
                p = q;
            }
        }
        else
        {
            // 纯扩展流：每个扩展子流帧单独成 AU（带宽上看不到核心帧）
            while (p + 8 <= dataEnd)
            {
                if (!IsExss(w.Get(p, 4)) || !TryParseExss(w, p, dataEnd, out var ei) || ei.FrameSize <= 0 || p + ei.FrameSize > dataEnd)
                {
                    long nxt = FindMarker(w, p + 1, dataEnd, wantCore: false, out bool got);
                    if (nxt < 0 || !got) break;
                    p = nxt;
                    continue;
                }
                if (!haveExss)
                {
                    firstExss = ei;
                    haveExss = true;
                    f.IsDtsHd = true;
                    f.HasXll = (ei.ExtMask & ExssMaskXll) != 0;
                    f.HasHra = (ei.ExtMask & (ExssMaskXbr | ExssMaskXxch | ExssMaskX96)) != 0;
                }
                f.Aus.Add(new DtsAu
                {
                    Offset = p,
                    Size = ei.FrameSize,
                    CoreSize = 0,
                    Samples = f.SamplesPerFrame,
                });
                f.Frames.Add((p, ei.FrameSize));
                f.ExtensionFrames++;
                totalAuBytes += ei.FrameSize;
                p += ei.FrameSize;
            }
        }

        if (f.Aus.Count == 0) throw new InvalidDataException("没有解析到 DTS 帧");

        // ---- 4) 参数汇总 ----
        f.StreamBytes = totalAuBytes;
        f.TailBytes = Math.Max(0, fileLen - dataStart - totalAuBytes);
        f.ApplyFormat(haveCore, firstCore, haveExss, firstExss);
        return f;
    }

    private void ApplyFormat(bool hasCore, CoreHeader core, bool hasExss, ExssInfo exss)
    {
        if (!IsDtsHd)
        {
            // 普通 DTS 核心流：保持旧实现的采样率反推逻辑，输出与历史一致
            int spf = core.Samples;
            int targetKbps = core.BrCode >= 0 && core.BrCode < RateTable.Length ? RateTable[core.BrCode] : 0;
            int bestRate = 48000;
            double bestErr = double.MaxValue;
            foreach (var sr in CandidateRates)
            {
                double dur = spf / (double)sr;
                double implied = core.FrameSize * 8.0 / dur / 1000.0;
                double err = Math.Abs(implied - targetKbps);
                if (err < bestErr) { bestErr = err; bestRate = sr; }
            }
            SampleRate = bestRate;
            SamplesPerFrame = spf;
            Channels = ModeChannels[core.Amode & 0x0F];
            BitDepth = 16;
            BitrateKbps = targetKbps > 0
                ? targetKbps
                : (int)Math.Round(core.FrameSize * 8.0 / (spf / (double)bestRate) / 1000.0);
            Step90k = (long)spf * 90000 / SampleRate;
            DurationSeconds = Aus.Count * (double)spf / SampleRate;

            if (Step90k <= 0) Step90k = 960;
            if (BitrateKbps <= 0 && DurationSeconds > 0)
                BitrateKbps = (int)Math.Round(StreamBytes * 8.0 / DurationSeconds / 1000.0);
            return;
        }

        // DTS-HD：采样率/声道/位深以扩展子流描述符为准（核心帧头的速率码在 DTS-HD 里可能不可信）
        int coreRate = hasCore && core.SrCode >= 0 && core.SrCode < CoreSampleRates.Length
            ? CoreSampleRates[core.SrCode] : 0;
        int outRate = hasExss && exss.MaxSampleRate > 0 ? exss.MaxSampleRate
                    : coreRate > 0 ? coreRate : 48000;
        int stepRate = coreRate > 0 ? coreRate : outRate;   // AU 时长由核心帧决定，核心速率不可信时按输出速率算

        SampleRate = outRate;
        Channels = hasExss && exss.Channels > 0 ? exss.Channels
                 : hasCore ? ModeChannels[core.Amode & 0x0F] : 2;
        BitDepth = hasExss && exss.BitDepth > 0 ? exss.BitDepth : 16;
        int spf2 = hasCore ? core.Samples : SamplesPerFrame;
        SamplesPerFrame = spf2;
        Step90k = (long)spf2 * 90000 / stepRate;
        if (Step90k <= 0) Step90k = 960;
        DurationSeconds = Aus.Count * (double)spf2 / stepRate;
        if (DurationSeconds > 0)
            BitrateKbps = (int)Math.Round(StreamBytes * 8.0 / DurationSeconds / 1000.0);
    }

    // ------------------------------------------------------------------
    //  帧头解析
    // ------------------------------------------------------------------

    private struct CoreHeader
    {
        public int Normal;       // Frame Type（1 = 普通帧）
        public int Deficit;      // Deficit Sample Count 原始值（正常为 31 → 32 个样本）
        public int Crc;          // CRC Present
        public int NblksRaw;     // Number of PCM Sample Blocks 原始值（+1 为块数）
        public int FrameSize;    // Primary Frame Byte Size（字节数）
        public int Amode;        // Audio Channel Arrangement
        public int SrCode;       // Core Audio Sample Rate
        public int BrCode;       // Transmission Bit Rate
        public int Samples => (NblksRaw + 1) * 32;
    }

    private static bool TryParseCore(ReadOnlySpan<byte> b, out CoreHeader h)
    {
        h = default;
        if (b.Length < 12 || !IsCore(b)) return false;
        ulong v = 0;
        for (int i = 4; i < 12; i++) v = (v << 8) | b[i];
        h.Normal = (int)((v >> 63) & 1);
        h.Deficit = (int)((v >> 58) & 0x1F);
        h.Crc = (int)((v >> 57) & 1);
        h.NblksRaw = (int)((v >> 50) & 0x7F);
        h.FrameSize = (int)((v >> 36) & 0x3FFF) + 1;
        h.Amode = (int)((v >> 30) & 0x3F);
        h.SrCode = (int)((v >> 26) & 0xF);
        h.BrCode = (int)((v >> 21) & 0x1F);
        if (h.Normal != 1 || h.Deficit != 31) return false;      // 普通帧且 deficit=32（FFmpeg 同样校验）
        if (((h.NblksRaw + 1) & 7) != 0) return false;           // PCM 块数必须是 8 的倍数
        if (h.FrameSize < 96) return false;
        if (h.Amode > 15) return false;
        return true;
    }

    private struct ExssInfo
    {
        public int FrameSize;      // 扩展子流帧总字节数
        public int ExtMask;        // 扩展组件掩码（XLL=0x200, XBR=0x020, XXCH=0x040, X96=0x080, ...）
        public int MaxSampleRate;  // 描述符声明的最大采样率
        public int Channels;       // 描述符声明的总声道数
        public int BitDepth;       // 描述符声明的 PCM 位深
        public int HdStreamId;     // DTS-HD stream id
    }

    /// <summary>解析一个扩展子流帧（0x64582025）的帧头与首个音频资产描述符。</summary>
    private static bool TryParseExss(Window w, long pos, long end, out ExssInfo info)
    {
        int avail = (int)Math.Min(4096, end - pos);
        return TryParseExssSpan(w.Get(pos, avail), out info);
    }

    private static bool TryParseExssSpan(ReadOnlySpan<byte> b, out ExssInfo info)
    {
        info = default;
        if (!IsExss(b)) return false;

        var br = new Bits(b);
        br.Skip(32);                                   // sync word
        br.Skip(8);                                    // User Defined Bits
        int exssIndex = (int)br.Take(2);
        int wide = (int)br.Take(1);
        int headerSize = (int)br.Take(8 + 4 * wide) + 1;
        int sizeNbits = 16 + 4 * wide;
        int exssSize = (int)br.Take(sizeNbits) + 1;
        if (br.Bad) return false;
        if (exssSize < headerSize || exssSize > 1 << 20) return false;
        info.FrameSize = exssSize;

        int staticFields = (int)br.Take(1);
        int nassets = 1;
        int nmixoutconfigs = 0;
        int[]? nmixoutchs = null;
        bool mixEnabled = false;
        if (staticFields != 0)
        {
            br.Skip(2);                                // Reference Clock Code
            br.Skip(3);                                // Extension Substream Frame Duration
            if (br.Take(1) != 0) br.Skip(36);          // Timecode
            int npresents = (int)br.Take(3) + 1;
            nassets = (int)br.Take(3) + 1;
            if (nassets < 1 || nassets > 8 || npresents < 1) return true;
            var act = new int[npresents];
            for (int i = 0; i < npresents; i++) act[i] = (int)br.Take(exssIndex + 1);
            for (int i = 0; i < npresents; i++) br.Skip(PopCount(act[i]) * 8);
            mixEnabled = br.Take(1) != 0;
            if (mixEnabled)
            {
                br.Skip(2);                            // Mixing Metadata Adjustment Level
                int mixSpkrMaskNbits = ((int)br.Take(2) + 1) << 2;
                nmixoutconfigs = (int)br.Take(2) + 1;
                nmixoutchs = new int[nmixoutconfigs];
                for (int i = 0; i < nmixoutconfigs; i++) nmixoutchs[i] = PopCount((int)br.Take(mixSpkrMaskNbits));
            }
        }

        // 各音频资产编码长度
        for (int i = 0; i < nassets; i++) br.Take(sizeNbits);

        // 首个资产描述符（足够取出速率/声道/位深/扩展组件）
        int descrStart = br.Pos;
        int descrSize = (int)br.Take(9) + 1;
        br.Skip(3);                                    // Audio Asset Identifier
        if (descrSize <= 0) return true;
        int pcmBitRes = 0, maxSr = 0, nch = 0;
        bool embeddedStereo = false, embedded6ch = false;
        int spkrMaskNbits = 0;

        if (staticFields != 0)
        {
            if (br.Take(1) != 0) br.Skip(4);           // Asset Type Descriptor
            if (br.Take(1) != 0) br.Skip(24);          // Language Descriptor
            if (br.Take(1) != 0)                       // Additional Text Information
            {
                int textSize = (int)br.Take(10) + 1;
                br.Skip(textSize * 8);
            }
            pcmBitRes = (int)br.Take(5) + 1;
            int srCode = (int)br.Take(4);
            maxSr = ExssSampleRates[srCode];
            nch = (int)br.Take(8) + 1;
            if (br.Take(1) != 0)                       // One To One Map Channel To Speakers
            {
                if (nch > 2) embeddedStereo = br.Take(1) != 0;
                if (nch > 6) embedded6ch = br.Take(1) != 0;
                if (br.Take(1) != 0)                   // Speaker Mask Enabled
                {
                    spkrMaskNbits = ((int)br.Take(2) + 1) << 2;
                    br.Skip(spkrMaskNbits);            // Loudspeaker Activity Mask
                }
                int nsets = (int)br.Take(3);
                if (nsets < 0 || nsets > 7) return true;
                var nspk = new int[nsets];
                for (int i = 0; i < nsets; i++) nspk[i] = PopCount((int)br.Take(spkrMaskNbits));
                for (int i = 0; i < nsets; i++)
                {
                    int nchForRemaps = (int)br.Take(5) + 1;
                    for (int j = 0; j < nspk[i]; j++)
                    {
                        int mask = (int)br.Take(nchForRemaps);
                        br.Skip(PopCount(mask) * 5);
                    }
                }
            }
            else br.Skip(3);                           // Representation Type
        }

        int drcPresent = br.Take(1) != 0 ? 1 : 0;
        if (drcPresent != 0) br.Skip(8);
        if (br.Take(1) != 0) br.Skip(5);               // Dialog Normalization
        if (drcPresent != 0 && embeddedStereo) br.Skip(8);
        if (mixEnabled && br.Take(1) != 0)
        {
            br.Skip(1);                                // External Mixing Flag
            br.Skip(6);                                // Post Mixing Gain
            int code = (int)br.Take(2);
            if (code == 3) br.Skip(8); else br.Skip(3);
            if (br.Take(1) != 0)
            {
                for (int i = 0; i < nmixoutconfigs; i++) br.Skip(6 * nmixoutchs![i]);
            }
            else br.Skip(6 * nmixoutconfigs);
            int nchDmix = nch + (embedded6ch ? 6 : 0) + (embeddedStereo ? 2 : 0);
            for (int i = 0; i < nmixoutconfigs; i++)
            {
                for (int j = 0; j < nchDmix; j++)
                {
                    int mask = (int)br.Take(nmixoutchs![i]);
                    br.Skip(PopCount(mask) * 6);
                }
            }
        }

        int codingMode = (int)br.Take(2);
        int extMask = 0;
        if (codingMode == 0)
        {
            extMask = (int)br.Take(12);
            if ((extMask & ExssMaskCore) != 0)
            {
                br.Take(14);                           // Core Component Size
                if (br.Take(1) != 0) br.Skip(2);
            }
            if ((extMask & ExssMaskXbr) != 0) br.Take(14);
            if ((extMask & ExssMaskXxch) != 0) br.Take(14);
            if ((extMask & ExssMaskX96) != 0) br.Take(12);
            if ((extMask & ExssMaskLbr) != 0)
            {
                br.Take(14);
                if (br.Take(1) != 0) br.Skip(2);
            }
            if ((extMask & ExssMaskXll) != 0)
            {
                br.Take(sizeNbits);                    // XLL Size
                if (br.Take(1) != 0)                   // XLL Sync Word Present
                {
                    br.Skip(4);
                    int delayNbits = (int)br.Take(5) + 1;
                    br.Skip(delayNbits);
                    br.Take(sizeNbits);                // XLL Sync Offset
                }
            }
            if ((extMask & ExssMaskRsv1) != 0) br.Skip(16);
            if ((extMask & ExssMaskRsv2) != 0) br.Skip(16);
        }
        else if (codingMode == 1) extMask = ExssMaskXll;
        else if (codingMode == 2) extMask = ExssMaskLbr;
        else
        {
            br.Take(14);
            br.Skip(8);
            if (br.Take(1) != 0) br.Skip(3);
        }
        int hdStreamId = 0;
        if ((extMask & ExssMaskXll) != 0) hdStreamId = (int)br.Take(3);

        br.Pos = descrStart + descrSize * 8;           // 对齐到描述符末尾

        if (br.Bad) return info.FrameSize > 0;         // 尺寸已拿到就够切帧了

        info.ExtMask = extMask;
        info.MaxSampleRate = maxSr;
        info.Channels = nch;
        info.BitDepth = pcmBitRes;
        info.HdStreamId = hdStreamId;
        return true;
    }

    // ------------------------------------------------------------------
    //  底层工具
    // ------------------------------------------------------------------

    private static bool IsCore(ReadOnlySpan<byte> b) =>
        b.Length >= 4 && b[0] == 0x7F && b[1] == 0xFE && b[2] == 0x80 && b[3] == 0x01;

    private static bool IsExss(ReadOnlySpan<byte> b) =>
        b.Length >= 4 && b[0] == 0x64 && b[1] == 0x58 && b[2] == 0x20 && b[3] == 0x25;

    private static int PopCount(int v)
    {
        int n = 0;
        while (v != 0) { n += v & 1; v >>= 1; }
        return n;
    }

    /// <summary>顺序向后找下一个合法帧起点（核心帧要求帧头通过校验）。</summary>
    private static long FindMarker(Window w, long from, long end, bool wantCore, out bool found)
    {
        found = false;
        const int chunk = 1 << 20;
        long p = from;
        while (p + 4 <= end)
        {
            int want = (int)Math.Min(chunk + 16, end - p);
            var sp = w.Get(p, want);
            if (sp.Length < 4) return -1;
            int scan = sp.Length - 3;
            for (int i = 0; i < scan; i++)
            {
                byte b0 = sp[i];
                var at = sp[i..];
                if (wantCore)
                {
                    if (b0 != 0x7F || !IsCore(at)) continue;
                    if (TryParseCore(at, out _)) { found = true; return p + i; }
                }
                else
                {
                    if (b0 != 0x64 || !IsExss(at)) continue;
                    if (TryParseExssSpan(at, out _)) { found = true; return p + i; }
                }
            }
            p += Math.Max(1, scan);
        }
        return -1;
    }

    /// <summary>固定 4MB 的窗口读缓存：顺序解析时每 4MB 只读一次，绝不整文件读入。</summary>
    private sealed class Window
    {
        private readonly FileStream _fs;
        private readonly byte[] _buf = new byte[WindowSize];
        private long _start;
        private int _len;

        public Window(FileStream fs) => _fs = fs;

        public bool Ensure(long off, int n)
        {
            if (n <= 0) return true;
            if (off >= _start && off + n <= _start + _len) return true;
            if (off < 0 || off >= _fs.Length) return false;
            _fs.Position = off;
            int total = 0;
            while (total < _buf.Length)
            {
                int r = _fs.Read(_buf, total, _buf.Length - total);
                if (r <= 0) break;
                total += r;
            }
            _start = off;
            _len = total;
            return total > 0 && off + n <= _start + _len;
        }

        public ReadOnlySpan<byte> Get(long off, int n)
        {
            if (n <= 0) return default;
            if (!Ensure(off, n)) n = (int)Math.Min(n, _start + _len - off);
            if (n <= 0 || off < _start) return default;
            return new ReadOnlySpan<byte>(_buf, (int)(off - _start), n);
        }

        public string Ascii(long off, int n)
        {
            var sp = Get(off, n);
            if (sp.Length < n) return "";
            Span<char> c = stackalloc char[n];
            for (int i = 0; i < n; i++) c[i] = (char)sp[i];
            return new string(c);
        }

        public ulong U64(long off)
        {
            var sp = Get(off, 8);
            if (sp.Length < 8) return 0;
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | sp[i];
            return v;
        }
    }

    /// <summary>MSB 优先的位读取器（越界时置 Bad，不抛异常）。</summary>
    private ref struct Bits
    {
        private readonly ReadOnlySpan<byte> _d;
        public int Pos;
        public bool Bad;

        public Bits(ReadOnlySpan<byte> d) { _d = d; Pos = 0; Bad = false; }

        public int Take(int n)
        {
            if (n <= 0) return 0;
            if (Pos + n > _d.Length * 8) { Bad = true; Pos = _d.Length * 8; return 0; }
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                v = (v << 1) | ((_d[Pos >> 3] >> (7 - (Pos & 7))) & 1);
                Pos++;
            }
            return v;
        }

        public void Skip(int n)
        {
            if (n <= 0) return;
            if (Pos + n > _d.Length * 8) { Bad = true; Pos = _d.Length * 8; return; }
            Pos += n;
        }
    }
}
