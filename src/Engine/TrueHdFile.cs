using System.Buffers.Binary;
using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 一个 TrueHD / MLP 访问单元（access unit，即蓝光里一个 PES 承载的一帧音频）。
/// 帧起始处 4 字节是帧头：前 2 字节（大端）低 12 位 = 帧字节数 / 2；
/// major sync 帧在帧头之后紧跟同步字（TrueHD 0xF8726FBA / MLP 0xF8726FBB —— 与 ffmpeg mlp_parse 的流类型分支、以及零售盘实测一致）。
/// </summary>
public sealed class TrueHdFrame
{
    /// <summary>帧在裸流中的起始偏移（帧头起点）。</summary>
    public long Offset;

    /// <summary>帧总字节数（含 4 字节帧头）。</summary>
    public int Size;

    /// <summary>帧头之后紧跟 major sync（带采样率/声道等全局参数）。</summary>
    public bool IsMajorSync;
}

/// <summary>
/// 一个 major sync 头解析出来的参数（ffmpeg mlp_read_major_sync / truehdd sync.rs 的字段级重写）。
/// --thdinfo / --thdverify / 注入后校验共用。
/// </summary>
public sealed class TrueHdMajorSyncInfo
{
    /// <summary>major sync 头长度（字节）：基础 28；TrueHD 带扩展头时 28 + 2 + extensions*2（ffmpeg mlp_get_major_sync_size）。</summary>
    public int HeaderSize = 28;

    /// <summary>16-bit major sync checksum 是否通过（ffmpeg ff_mlp_read_major_sync 的算法）。</summary>
    public bool ChecksumOk;

    /// <summary>true = TrueHD（0xF8726FBA），false = MLP（0xF8726FBB）。</summary>
    public bool IsTrueHd = true;

    /// <summary>采样率（Hz）；rate code 非法时为 0。</summary>
    public int SampleRate;

    /// <summary>每个访问单元的 PCM 样本数（= 40 &lt;&lt; (ratebits &amp; 7)，即 ffmpeg 的 access_unit_size）。</summary>
    public int SamplesPerAu;

    /// <summary>声道数（TrueHD 取两组 5/13 位声道映射里较大的那个，与旧实现一致）。</summary>
    public int Channels;

    /// <summary>TrueHD 的 stream1 / stream2 声道映射各自解出的声道数（诊断用）。</summary>
    public int Channels1;
    public int Channels2;

    /// <summary>位深（TrueHD 固定 24；MLP 取 group1 量化码）。</summary>
    public int BitDepth;

    /// <summary>major sync 里的 substream 个数（TrueHD 5.1 一般 2，Atmos 4）。</summary>
    public int Substreams;

    /// <summary>采样率代码（ratebits）原始值。</summary>
    public int RateBits;

    /// <summary>是否变码率、峰值码率（ffmpeg peak_bitrate = (raw*rate+8)&gt;&gt;4）。</summary>
    public bool IsVbr;
    public int PeakBitrate;

    /// <summary>TrueHD 三个 channel modifier 与两组声道映射原始值（诊断用）。</summary>
    public int ChannelMod0, ChannelMod1, ChannelMod2, ChanMap1, ChanMap2;

    /// <summary>MLP 的 channel_arrangement 原始值（-1 = 非 MLP）。</summary>
    public int MlpChannelArrangement = -1;

    /// <summary>MLP 两组采样率代码不同（ffmpeg 会拒绝；这里只标记，供警告用）。</summary>
    public bool Group2RateDiffers;

    public string FormatText => IsTrueHd ? "TrueHD" : "MLP";

    /// <summary>一行参数摘要（报告 / 校验用）。</summary>
    public string ParamText => $"{SampleRate}Hz / {Channels}ch / {BitDepth}bit / 每 AU {SamplesPerAu} 样本";

    /// <summary>参数签名：全片所有 major sync 的这张签名必须一致。</summary>
    public string Signature => $"{FormatText}/{SampleRate}/{Channels}/{BitDepth}/{SamplesPerAu}/{Substreams}";
}

/// <summary>
/// Dolby TrueHD / MLP 裸流解析（流式，绝不整文件读入）：
///   * 帧长来自帧头 12 位长度字段（*2 = 字节数），不靠猜同步字间距；
///   * **每个** major sync 都解析并校验（FFmpeg ff_mlp_read_major_sync 的 16-bit checksum），
///     参数（采样率 / 声道 / 位深 / 每 AU 样本数）全片不一致时给出警告并列出分歧点；
///   * major sync 头支持 TrueHD 扩展头（28 + 2 + extensions*2 字节，见 ffmpeg mlp_get_major_sync_size）；
///   * 帧链断掉（损坏/拼接错误）时向前扫描重新对齐，仿照 DtsFile 的容错做法；
///   * 兼容以同步字直接开头的剥离版裸流（每帧一个 major sync）。
///
/// 蓝光零售盘实测（《魔女宅急便》UHD，PID 0x1100，见报告）：
///   一个 PES 恰好承载一帧，PES 头 0F 81 72 尾部字节，PTS 步进 = 40 样本 = 75 tick@90kHz。
/// </summary>
public sealed class TrueHdFile
{
    /// <summary>读取窗口大小。</summary>
    private const int WindowSize = 4 << 20;

    /// <summary>帧头 12 位长度字段能表达到的最大帧字节数。</summary>
    private const int MaxFrameBytes = 0x0FFF * 2;

    /// <summary>帧头 + 两个 substream 头的最小合理帧长。</summary>
    private const int MinFrameBytes = 10;

    /// <summary>major sync 基础头长度（TrueHD 固定 28 字节；带扩展头时变长，见 <see cref="MajorSyncSize"/>）。</summary>
    private const int MajorSyncBytes = 28;

    /// <summary>major sync 头最大长度：28 + 2 + 15*2（扩展个数 4 位）。</summary>
    private const int MaxMajorSyncBytes = 28 + 2 + 15 * 2;

    /// <summary>帧链断开后，最多向前扫描多少字节找下一个可解析帧头。</summary>
    private const int MaxResyncScan = 1 << 20;

    /// <summary>警告条数上限（全片异常很多时只列前若干条，其余汇总计数）。</summary>
    private const int MaxWarnings = 16;

    private static readonly byte[] SyncMlp = { 0xF8, 0x72, 0x6F, 0xBA };
    private static readonly byte[] SyncTrueHd = { 0xF8, 0x72, 0x6F, 0xBB };

    /// <summary>MLP 量化位数码表（ffmpeg mlp_quants）。</summary>
    private static readonly int[] MlpQuants = { 16, 20, 24, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>MLP 声道数码表（ffmpeg mlp_channels）。</summary>
    private static readonly int[] MlpChannels = { 1, 2, 3, 4, 3, 4, 5, 3, 4, 5, 4, 5, 6, 4, 5, 4, 5, 6, 5, 5, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>TrueHD 13 位声道映射表里每一位代表的声道数（ffmpeg thd_chancount）。</summary>
    private static readonly int[] ThdChanCount = { 2, 1, 1, 2, 2, 2, 2, 1, 1, 2, 2, 1, 1 };

    /// <summary>CRC-16 多项式 0x2D 的查表（FFmpeg av_crc_init(crc_2D, 0, 16, 0x002D) 的非反射等价形式）。</summary>
    private static readonly ushort[] Crc2DTable = BuildCrc2DTable();

    // ---- 简报要求的公开字段 ----

    /// <summary>全部帧（顺序即播放顺序）。</summary>
    public List<TrueHdFrame> Frames = new();

    /// <summary>采样率（Hz）。</summary>
    public int SampleRate = 48000;

    /// <summary>声道数。</summary>
    public int Channels = 2;

    /// <summary>位深。</summary>
    public int BitDepth = 24;

    /// <summary>true = TrueHD（同步字 0xF8726FBA），false = MLP（同步字 0xF8726FBB）。</summary>
    public bool IsTrueHd = true;

    /// <summary>按“样本数 / 采样率”算出的总时长（秒）。</summary>
    public double DurationSeconds;

    // ---- 附加信息 ----

    /// <summary>每个访问单元的 PCM 样本数（48 kHz 时 = 40）。</summary>
    public int SamplesPerFrame { get; private set; } = 40;

    /// <summary>一个访问单元的 90 kHz PTS 步进（48 kHz / 40 样本 = 75）。</summary>
    public long Step90k { get; private set; } = 75;

    /// <summary>带 major sync 的帧数。</summary>
    public int MajorSyncFrames { get; private set; }

    /// <summary>major sync 里的 substream 个数（TrueHD 5.1 一般 2）。</summary>
    public int Substreams { get; private set; }

    /// <summary>解析进帧的字节数。</summary>
    public long StreamBytes { get; private set; }

    /// <summary>文件开头不属于任何帧的字节数。</summary>
    public long SkippedBytes { get; private set; }

    /// <summary>文件末尾不属于任何帧的字节数。</summary>
    public long TailBytes { get; private set; }

    /// <summary>帧链断开后重新对齐的次数。</summary>
    public int Resyncs { get; private set; }

    /// <summary>是否从 major sync 里取到了参数（false = 用兜底 48000/2ch/24bit）。</summary>
    public bool HaveParameters { get; private set; }

    /// <summary>裸流是否以同步字直接开头（无 4 字节帧头的剥离版）。</summary>
    public bool SyncWordStream { get; private set; }

    // ---- 每个 major sync 的解析 / 校验结果（--thdinfo、注入后校验用） ----

    /// <summary>已解析并校验过的 major sync 个数（数据不足的 major sync 不计入）。</summary>
    public int MajorSyncChecked { get; private set; }

    /// <summary>major sync 16-bit checksum 失败个数。</summary>
    public int MajorSyncChecksumFailed { get; private set; }

    /// <summary>带扩展头的 major sync 个数（TrueHD 28+n 字节头）。</summary>
    public int MajorSyncExtended { get; private set; }

    /// <summary>全片 major sync 参数是否一致（采样率 / 声道 / 位深 / 每 AU 样本数）。</summary>
    public bool ParametersConsistent { get; private set; } = true;

    /// <summary>首次出现参数分歧的 major sync 在裸流里的偏移（-1 = 无分歧）。</summary>
    public long FirstDivergenceOffset { get; private set; } = -1;

    /// <summary>参数分歧点个数（每个 major sync 记 1 次）。</summary>
    public int Divergences { get; private set; }

    /// <summary>校验/一致性警告（条数上限 <see cref="MaxWarnings"/>，其余在最后一条汇总）。</summary>
    public List<string> Warnings { get; } = new();

    /// <summary>按每 AU 声明的样本数累加的总样本数（采样率变化时仍按各段分别计时）。</summary>
    public long TotalSamples { get; private set; }

    /// <summary>第一个 major sync 的参数摘要（无 major sync 时为 null）。</summary>
    public string? FirstMajorSyncText { get; private set; }

    /// <summary>全片出现过的不同参数签名个数（1 = 一致）。</summary>
    public int ParamSignatureCount { get; private set; }

    // ---- 内部状态 ----

    /// <summary>参考参数（取第一个解析成功的 major sync；公开字段与 PTS 步进都以它为准，保持历史行为）。</summary>
    private TrueHdMajorSyncInfo? _refInfo;

    /// <summary>当前段的采样率 / 每 AU 样本数（用于按段累计时长；ordinary 情况下等于参考参数）。</summary>
    private int _segRate = 48000;
    private int _segSamplesPerAu = 40;
    private long _framesAdded;
    private long _segStartFrame;
    private double _closedDuration;
    private int _rateChanges;
    private readonly HashSet<string> _signatures = new(StringComparer.Ordinal);
    private readonly List<string> _checksumFailures = new();
    private int _warnDropped;

    public string FormatText => IsTrueHd ? "TrueHD" : "MLP";

    public string DurationText => TimeSpan.FromSeconds(DurationSeconds).ToString(@"hh\:mm\:ss\.fff");

    /// <summary>快速嗅探：开头若干 KB 里出现 TrueHD / MLP major sync 即认为是 TrueHD 裸流。</summary>
    public static bool LooksLikeTrueHd(string path)
    {
        const int probe = 256 << 10;
        var buf = new byte[probe];
        int got = 0;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096))
        {
            while (got < buf.Length)
            {
                int n = fs.Read(buf, got, buf.Length - got);
                if (n <= 0) break;
                got += n;
            }
        }
        for (int i = 0; i + 4 <= got; i++)
        {
            if (buf[i] != 0xF8 || buf[i + 1] != 0x72 || buf[i + 2] != 0x6F) continue;
            if (buf[i + 3] == 0xBA || buf[i + 3] == 0xBB) return true;
        }
        return false;
    }

    public static TrueHdFile Load(string path)
    {
        var f = new TrueHdFile();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long fileLen = fs.Length;
        if (fileLen < 4) throw new InvalidDataException("TrueHD 文件太短");

        var w = new Window(fs, fileLen);
        long p = 0;

        // ---- 0) 同步字直开的剥离版裸流：每帧一个 major sync，长度靠“下一个同步字 - 当前” ----
        if (IsSyncAt(w, 0))
        {
            f.SyncWordStream = true;
            while (p + 4 <= fileLen && IsSyncAt(w, p))
            {
                long next = FindSync(w, p + 4, fileLen);
                int size = next < 0 ? (int)(fileLen - p) : (int)(next - p);
                if (size < 4) break;
                f.Frames.Add(new TrueHdFrame { Offset = p, Size = size, IsMajorSync = true });
                f.MajorSyncFrames++;
                f.NoteMajorSync(w, p, f.Frames.Count - 1);   // 同步字直开：p 就是 major sync 起点
                f.TickFrame();
                p += size;
            }
            f.Finish(fileLen);
            if (f.Frames.Count == 0) throw new InvalidDataException("没有解析到 TrueHD/MLP 帧");
            return f;
        }

        // ---- 1) 标准 TrueHD / MLP ES：4 字节帧头 + 可选 major sync ----
        // 注意：合法裸流不一定以 major sync 帧开头（零售盘 0x1100 轨就是从普通帧开始），
        // 所以只要 0 处帧头成立就直接用，只有开头是杂字节时才向前找。
        if (!TryFrame(w, 0, fileLen, out _, out _))
        {
            long first = FindFirstFrame(w, 0, fileLen);
            if (first < 0) throw new InvalidDataException("没有解析到 TrueHD/MLP 帧");
            f.SkippedBytes = first;
            p = first;
        }

        while (p + 4 <= fileLen)
        {
            if (!TryFrame(w, p, fileLen, out int size, out bool major, requireNext: true))
            {
                long next = Resync(w, p + 1, fileLen);
                if (next < 0) break;                 // 后面已经没有可解析帧，剩下的算尾部
                f.Resyncs++;
                f.SkippedBytes += next - p;
                p = next;
                continue;
            }

            f.Frames.Add(new TrueHdFrame { Offset = p, Size = size, IsMajorSync = major });
            if (major)
            {
                f.MajorSyncFrames++;
                if (size >= 4 + MajorSyncBytes) f.NoteMajorSync(w, p + 4, f.Frames.Count - 1);
                else f.Warn($"major sync 帧（偏移 {p}）只有 {size} 字节，装不下 28 字节 major sync 头");
            }
            f.TickFrame();
            p += size;
        }

        f.Finish(fileLen);
        if (f.Frames.Count == 0) throw new InvalidDataException("没有解析到 TrueHD/MLP 帧");
        return f;
    }

    // ================================================================ major sync：逐头解析 + 16-bit checksum

    /// <summary>
    /// major sync 头长度：基础 28 字节；TrueHD 且扩展头存在（buf[25]&amp;1）时
    /// 28 + 2 + (buf[26]&gt;&gt;4)*2（ffmpeg libavcodec/mlp_parse.c::mlp_get_major_sync_size）。
    /// 数据不足 28 字节返回 -1。
    /// </summary>
    public static int MajorSyncSize(ReadOnlySpan<byte> h)
    {
        if (h.Length < MajorSyncBytes) return -1;
        if (!IsSync(h[0], h[1], h[2], h[3])) return -1;
        int size = MajorSyncBytes;
        if (h[3] == 0xBA && (h[25] & 1) != 0)
            size += 2 + (h[26] >> 4) * 2;
        return size;
    }

    /// <summary>
    /// 解析 major sync 头（<paramref name="sync"/> 从同步字 0xF8726FBA/BB 开始）。
    /// 字段顺序与 ffmpeg mlp_parse.c::ff_mlp_read_major_sync 一致；checksum 用同一算法，
    /// 失败只置 <see cref="TrueHdMajorSyncInfo.ChecksumOk"/> = false，不抛异常。
    /// </summary>
    public static bool TryParseMajorSyncHeader(ReadOnlySpan<byte> sync, out TrueHdMajorSyncInfo info)
    {
        info = new TrueHdMajorSyncInfo();
        int headerSize = MajorSyncSize(sync);
        if (headerSize < 0 || sync.Length < headerSize) return false;

        info.HeaderSize = headerSize;
        info.ChecksumOk = MajorSyncChecksumOk(sync, headerSize);
        info.IsTrueHd = sync[3] == 0xBA;

        var bits = new MsbBits(sync);
        bits.Skip(32);                                  // 24 位同步字 + 8 位流类型

        int rateBits;
        if (info.IsTrueHd)
        {
            // TrueHD：ratebits(4) + 4 位保留 + chan_mod0(2) chan_mod1(2) chanmap1(5) chan_mod2(2) chanmap2(13)
            rateBits = bits.Read(4);
            bits.Skip(4);                               // sixch/eightch 多声道类型 + 2 位保留
            info.ChannelMod0 = bits.Read(2);
            info.ChannelMod1 = bits.Read(2);
            info.ChanMap1 = bits.Read(5);
            info.ChannelMod2 = bits.Read(2);
            info.ChanMap2 = bits.Read(13);
            info.BitDepth = 24;                         // TrueHD 位深固定 24（ffmpeg 同样硬编码）
            info.Channels1 = ChannelsOf(info.ChanMap1);
            info.Channels2 = ChannelsOf(info.ChanMap2);
            info.Channels = Math.Max(info.Channels1, info.Channels2);
        }
        else
        {
            // MLP：group1_quant(4) group2_quant(4) ratebits1(4) ratebits2(4) + 11 位保留 + channel_arrangement(5)
            int q1 = bits.Read(4);
            int q2 = bits.Read(4);
            rateBits = bits.Read(4);
            int rateBits2 = bits.Read(4);
            bits.Skip(11);
            int ca = bits.Read(5);
            info.MlpChannelArrangement = ca;
            info.BitDepth = q1 < MlpQuants.Length ? MlpQuants[q1] : 24;
            info.Channels = ca < MlpChannels.Length ? MlpChannels[ca] : 2;
            if (rateBits2 != rateBits && rateBits2 != 0xF)
                info.Group2RateDiffers = true;
            _ = q2;
        }

        info.RateBits = rateBits;
        info.SampleRate = 0xF == rateBits ? 0 : ((rateBits & 8) != 0 ? 44100 : 48000) << (rateBits & 7);
        info.SamplesPerAu = 40 << (rateBits & 7);

        // 公共字段：signature(16) flags(16) reserved(16) = 48 位
        bits.Skip(48);
        info.IsVbr = bits.Read(1) != 0;
        int peakRaw = bits.Read(15);
        info.Substreams = bits.Read(4);
        bits.Skip(2);                                   // reserved
        bits.Skip(2);                                   // extended_substream_info
        bits.Skip(8);                                   // substream_info
        info.PeakBitrate = info.SampleRate > 0 ? (peakRaw * info.SampleRate + 8) >> 4 : peakRaw;
        return true;
    }

    /// <summary>
    /// 从一个完整 AU 里解析 major sync（自动兼容“帧头 + major sync”与“同步字直开”两种形态）。
    /// </summary>
    public static bool TryParseMajorSync(ReadOnlySpan<byte> au, out TrueHdMajorSyncInfo info, out int syncOffset)
    {
        info = new TrueHdMajorSyncInfo();
        syncOffset = 0;
        if (au.Length >= 4 && IsSync(au[0], au[1], au[2], au[3])) syncOffset = 0;
        else if (au.Length >= 8 && IsSync(au[4], au[5], au[6], au[7])) syncOffset = 4;
        else return false;
        return TryParseMajorSyncHeader(au[syncOffset..], out info);
    }

    /// <summary>
    /// major sync 16-bit checksum 校验，等价于 FFmpeg libavcodec/mlp_parse.c：
    /// <code>
    ///   checksum = ff_mlp_checksum16(gb->buffer, header_size - 2);
    ///   if (checksum != AV_RL16(gb->buffer + header_size - 2)) 失败
    /// </code>
    /// 其中 ff_mlp_checksum16(buf, n) = av_crc(crc_2D, 0, buf, n - 2) ^ AV_RL16(buf + n - 2)。
    /// </summary>
    public static bool MajorSyncChecksumOk(ReadOnlySpan<byte> h, int headerSize)
    {
        if (headerSize < MajorSyncBytes || h.Length < headerSize) return false;
        return ComputeMajorSyncChecksum(h, headerSize) == StoredMajorSyncChecksum(h, headerSize);
    }

    /// <summary>按 ffmpeg 算法算出 major sync 头末尾应写入的 16-bit checksum 值。</summary>
    public static ushort ComputeMajorSyncChecksum(ReadOnlySpan<byte> h, int headerSize)
    {
        int n = headerSize - 2;                          // ff_mlp_checksum16 的 buf_size 参数
        ushort crc = AvCrc16(h[..(n - 2)]);
        ushort tail = ReadLe16(h, n - 2);
        return (ushort)(crc ^ tail);
    }

    /// <summary>major sync 头末尾实际存放的 16-bit checksum（小端，AV_RL16）。</summary>
    public static ushort StoredMajorSyncChecksum(ReadOnlySpan<byte> h, int headerSize)
        => ReadLe16(h, headerSize - 2);

    /// <summary>按 ffmpeg 同一算法重写 major sync 头末尾的 16-bit checksum（自检/造测试样本用）。</summary>
    public static void WriteMajorSyncChecksum(Span<byte> h, int headerSize)
    {
        if (headerSize < MajorSyncBytes || h.Length < headerSize)
            throw new ArgumentException("major sync 头长度不足");
        ushort v = ComputeMajorSyncChecksum(h, headerSize);
        h[headerSize - 2] = (byte)v;
        h[headerSize - 1] = (byte)(v >> 8);
    }

    /// <summary>FFmpeg av_crc(crc_2D, 0, data) 的等价实现（16 位、非反射、poly 0x002D、init 0）。</summary>
    private static ushort AvCrc16(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (byte b in data)
            crc = Crc2DTable[(byte)(crc ^ b)] ^ (crc >> 8);
        return (ushort)crc;
    }

    private static ushort[] BuildCrc2DTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            uint c = (uint)i << 24;
            for (int j = 0; j < 8; j++)
                c = (c & 0x80000000u) != 0 ? (c << 1) ^ 0x002D0000u : c << 1;
            table[i] = (ushort)BinaryPrimitives.ReverseEndianness(c);
        }
        return table;
    }

    private static ushort ReadLe16(ReadOnlySpan<byte> b, int o) => (ushort)(b[o] | (b[o + 1] << 8));

    /// <summary>解析一个 major sync：校验 checksum、统计参数一致性、更新当前段时长参数。</summary>
    private void NoteMajorSync(Window w, long syncAt, int frameIndex)
    {
        var head = w.Get(syncAt, MaxMajorSyncBytes);
        int size = MajorSyncSize(head);
        if (size < 0)
        {
            Warn($"偏移 {syncAt} 的 major sync 头不足 {MajorSyncBytes} 字节，无法解析/校验");
            return;
        }
        if (head.Length < size)
        {
            Warn($"偏移 {syncAt} 的 major sync 头声明 {size} 字节，实际只有 {head.Length} 字节，无法校验");
            return;
        }

        var hdr = head[..size];
        if (!TryParseMajorSyncHeader(hdr, out var info))
        {
            Warn($"偏移 {syncAt} 的 major sync 解析失败");
            return;
        }

        MajorSyncChecked++;
        if (info.HeaderSize > MajorSyncBytes) MajorSyncExtended++;

        if (!info.ChecksumOk)
        {
            MajorSyncChecksumFailed++;
            if (_checksumFailures.Count < MaxWarnings)
                _checksumFailures.Add($"major sync checksum 校验失败：帧 #{frameIndex}，偏移 {syncAt}（第 {MajorSyncChecked} 个 major sync）");
        }

        if (info.SampleRate <= 0)
            Warn($"major sync（帧 #{frameIndex}，偏移 {syncAt}）采样率代码非法：ratebits=0x{info.RateBits:X}");

        _signatures.Add(info.Signature);
        ParamSignatureCount = _signatures.Count;

        if (_refInfo == null)
        {
            _refInfo = info;
            FirstMajorSyncText = info.ParamText;
            ApplyParameters(info);
            _segRate = info.SampleRate > 0 ? info.SampleRate : 48000;
            _segSamplesPerAu = info.SamplesPerAu > 0 ? info.SamplesPerAu : 40;
            _segStartFrame = _framesAdded;
        }
        else
        {
            CompareMajorSync(info, frameIndex, syncAt);
            // 采样率变化：按段结束前一段，重新开始计时（不改公开字段，保持注入口径 = 首个 major sync）
            int rate = info.SampleRate > 0 ? info.SampleRate : _segRate;
            int spf = info.SamplesPerAu > 0 ? info.SamplesPerAu : _segSamplesPerAu;
            if (rate != _segRate)
            {
                _closedDuration += (_framesAdded - _segStartFrame) * (double)_segSamplesPerAu / _segRate;
                _segStartFrame = _framesAdded;
                _rateChanges++;
            }
            _segRate = rate;
            _segSamplesPerAu = spf;
        }
    }

    /// <summary>把一个 major sync 的参数与参考参数逐项比对，不一致记警告并列出分歧点。</summary>
    private void CompareMajorSync(TrueHdMajorSyncInfo info, int frameIndex, long syncAt)
    {
        var refi = _refInfo!;
        var diffs = new List<string>(5);
        if (info.IsTrueHd != refi.IsTrueHd) diffs.Add($"流类型 {info.FormatText} ≠ {refi.FormatText}");
        if (info.SampleRate != refi.SampleRate) diffs.Add($"采样率 {info.SampleRate}Hz ≠ {refi.SampleRate}Hz");
        if (info.Channels != refi.Channels) diffs.Add($"声道 {info.Channels} ≠ {refi.Channels}");
        if (info.BitDepth != refi.BitDepth) diffs.Add($"位深 {info.BitDepth}bit ≠ {refi.BitDepth}bit");
        if (info.SamplesPerAu != refi.SamplesPerAu) diffs.Add($"每 AU 样本 {info.SamplesPerAu} ≠ {refi.SamplesPerAu}（AU 时长不一致）");
        if (info.Substreams != refi.Substreams) diffs.Add($"substream 数 {info.Substreams} ≠ {refi.Substreams}");
        if (diffs.Count == 0) return;

        ParametersConsistent = false;
        Divergences++;
        if (FirstDivergenceOffset < 0) FirstDivergenceOffset = syncAt;
        Warn($"major sync 参数不一致（帧 #{frameIndex}，偏移 {syncAt}，第 {MajorSyncChecked} 个 major sync）："
             + string.Join("；", diffs));
    }

    /// <summary>公开字段只认第一个 major sync（与历史行为一致；中途变化只进 Warnings）。</summary>
    private void ApplyParameters(TrueHdMajorSyncInfo info)
    {
        SampleRate = info.SampleRate > 0 ? info.SampleRate : 48000;
        Channels = info.Channels > 0 ? info.Channels : 2;
        BitDepth = info.BitDepth > 0 ? info.BitDepth : 24;
        SamplesPerFrame = info.SamplesPerAu > 0 ? info.SamplesPerAu : 40;
        Substreams = info.Substreams;
        IsTrueHd = info.IsTrueHd;
        HaveParameters = true;
        Step90k = Math.Max(1, (long)Math.Round(SamplesPerFrame * 90000.0 / SampleRate));
    }

    /// <summary>一帧入账：累计样本数。</summary>
    private void TickFrame()
    {
        _framesAdded++;
        TotalSamples += _segSamplesPerAu > 0 ? _segSamplesPerAu : 40;
    }

    private void Warn(string message)
    {
        if (Warnings.Count < MaxWarnings) Warnings.Add(message);
        else _warnDropped++;
    }

    private static int ChannelsOf(int chanMap)
    {
        int n = 0;
        for (int i = 0; i < ThdChanCount.Length; i++)
            if (((chanMap >> i) & 1) != 0) n += ThdChanCount[i];
        return n;
    }

    /// <summary>汇总字节数、时长；参数缺失时兜底并明确置 HaveParameters=false。</summary>
    private void Finish(long fileLen)
    {
        long sum = 0;
        foreach (var fr in Frames) sum += fr.Size;
        StreamBytes = sum;
        TailBytes = Math.Max(0, fileLen - SkippedBytes - sum);
        if (SampleRate <= 0) SampleRate = 48000;
        if (Channels <= 0) Channels = 2;
        if (BitDepth <= 0) BitDepth = 24;
        if (SamplesPerFrame <= 0) SamplesPerFrame = 40;
        Step90k = Math.Max(1, (long)Math.Round(SamplesPerFrame * 90000.0 / SampleRate));

        // 无采样率变化 → 与历史公式逐位相同（Frames.Count * SamplesPerFrame / SampleRate）；
        // 中途变过采样率时才按段累加（各段样本数/采样率不同，不能用单一分母）。
        if (_rateChanges == 0)
        {
            DurationSeconds = Frames.Count * (double)SamplesPerFrame / SampleRate;
        }
        else
        {
            _closedDuration += (_framesAdded - _segStartFrame) * (double)_segSamplesPerAu / Math.Max(1, _segRate);
            DurationSeconds = _closedDuration;
        }

        if (MajorSyncChecked == 0 && Frames.Count > 0)
            Warn("全片没有解析到 major sync：参数按 48000/2ch/24bit 兜底，无法校验采样率/声道/checksum");
        if (_checksumFailures.Count > 0)
        {
            int room = MaxWarnings - Warnings.Count;
            int take = Math.Max(0, Math.Min(room, _checksumFailures.Count));
            for (int i = 0; i < take; i++) Warnings.Add(_checksumFailures[i]);
            _warnDropped += _checksumFailures.Count - take;
        }
        if (_warnDropped > 0)
            Warnings.Add($"另有 {_warnDropped} 条 major sync 警告（参数不一致 / checksum 失败等）未逐条列出");
    }

    // ================================================================ 帧链扫描

    /// <summary>
    /// 判断 p 处是不是一个可解析帧：帧头长度字段合法、帧尾不越界；
    /// requireNext=true 时还要求下一帧帧头也合法（用于抗数据里的假帧头）。
    /// </summary>
    private static bool TryFrame(Window w, long p, long limit, out int size, out bool major, bool requireNext = false)
    {
        size = 0;
        major = false;
        if (p + 4 > limit) return false;
        var head = w.Get(p, 8);
        if (head.Length < 2) return false;
        size = (((head[0] << 8) | head[1]) & 0x0FFF) * 2;
        if (size < MinFrameBytes || size > MaxFrameBytes || p + size > limit) return false;
        if (head.Length >= 8) major = IsSyncSpan(head[4..8]);
        if (!requireNext) return true;
        if (major) return true;                     // major sync 帧自带强锚点，无需看下一帧
        if (p + size == limit) return true;         // 最后一帧
        var nx = w.Get(p + size, 2);
        if (nx.Length < 2) return true;
        int nsz = (((nx[0] << 8) | nx[1]) & 0x0FFF) * 2;
        return nsz >= MinFrameBytes && p + size + nsz <= limit;
    }

    /// <summary>帧链断开后向前扫描：优先真同步字，否则要求连续两帧都合法。</summary>
    private static long Resync(Window w, long from, long limit)
    {
        long end = Math.Min(limit - 4, from + MaxResyncScan);
        for (long c = from; c <= end; c++)
        {
            if (TryFrame(w, c, limit, out int sz, out bool major))
            {
                if (major) return c;
                if (c + sz >= limit) return c;
                if (TryFrame(w, c + sz, limit, out _, out _)) return c;
            }
        }
        return -1;
    }

    /// <summary>文件开头可能有杂字节（例如被拼接进别的数据）：找第一个 major sync 帧。</summary>
    private static long FindFirstFrame(Window w, long from, long limit)
    {
        for (long c = from; c + 4 <= Math.Min(limit, from + MaxResyncScan); c++)
            if (IsSyncAt(w, c + 4) && TryFrame(w, c, limit, out _, out _)) return c;
        // 没有 major sync 就退而求其次：连续两帧合法即可
        for (long c = from; c + 4 <= Math.Min(limit, from + MaxResyncScan); c++)
            if (TryFrame(w, c, limit, out int sz, out _, requireNext: false) && c + sz < limit
                && TryFrame(w, c + sz, limit, out _, out _))
                return c;
        return -1;
    }

    private static long FindSync(Window w, long from, long limit)
    {
        for (long c = from; c + 4 <= limit; c++)
            if (IsSyncAt(w, c)) return c;
        return -1;
    }

    private static bool IsSyncAt(Window w, long off)
    {
        var sp = w.Get(off, 4);
        return sp.Length >= 4 && IsSyncSpan(sp);
    }

    private static bool IsSyncSpan(ReadOnlySpan<byte> sp)
        => sp.Length >= 4 && IsSync(sp[0], sp[1], sp[2], sp[3]);

    private static bool IsSync(byte a, byte b, byte c, byte d)
        => a == 0xF8 && b == 0x72 && c == 0x6F && (d == 0xBA || d == 0xBB);

    /// <summary>MSB 优先的位读取器（越界返回 0，不抛异常）。</summary>
    private ref struct MsbBits
    {
        private readonly ReadOnlySpan<byte> _d;
        private int _pos;

        public MsbBits(ReadOnlySpan<byte> d) { _d = d; _pos = 0; }

        public int Read(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                int bit = 0;
                int idx = _pos >> 3;
                if (idx < _d.Length) bit = (_d[idx] >> (7 - (_pos & 7))) & 1;
                v = (v << 1) | bit;
                _pos++;
            }
            return v;
        }

        public void Skip(int n) => _pos += n;
    }

    /// <summary>滑动读取窗口（与 DtsFile 相同的做法：一次读一块，避免逐字节 IO）。</summary>
    private sealed class Window
    {
        private readonly FileStream _fs;
        private readonly long _fileLen;
        private readonly byte[] _buf = new byte[WindowSize];
        private long _start;
        private int _len;

        public Window(FileStream fs, long fileLen) { _fs = fs; _fileLen = fileLen; }

        public bool Ensure(long off, int n)
        {
            if (n <= 0) return true;
            if (off >= _start && off + n <= _start + _len) return true;
            if (off < 0 || off >= _fileLen) return false;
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
    }
}
