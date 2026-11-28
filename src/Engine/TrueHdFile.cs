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
/// Dolby TrueHD / MLP 裸流解析（流式，绝不整文件读入）：
///   * 帧长来自帧头 12 位长度字段（*2 = 字节数），不靠猜同步字间距；
///   * major sync 帧的 28 字节头里取采样率、声道数、位深（MLP 头另有扩展，按需跳过）；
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

    /// <summary>major sync 头长度（TrueHD 固定 28 字节；MLP 另有扩展，见 mlp_get_major_sync_size）。</summary>
    private const int MajorSyncBytes = 28;

    /// <summary>帧链断开后，最多向前扫描多少字节找下一个可解析帧头。</summary>
    private const int MaxResyncScan = 1 << 20;

    private static readonly byte[] SyncMlp = { 0xF8, 0x72, 0x6F, 0xBA };
    private static readonly byte[] SyncTrueHd = { 0xF8, 0x72, 0x6F, 0xBB };

    /// <summary>MLP 量化位数码表（ffmpeg mlp_quants）。</summary>
    private static readonly int[] MlpQuants = { 16, 20, 24, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>MLP 声道数码表（ffmpeg mlp_channels）。</summary>
    private static readonly int[] MlpChannels = { 1, 2, 3, 4, 3, 4, 5, 3, 4, 5, 4, 5, 6, 4, 5, 4, 5, 6, 5, 5, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>TrueHD 13 位声道映射表里每一位代表的声道数（ffmpeg thd_chancount）。</summary>
    private static readonly int[] ThdChanCount = { 2, 1, 1, 2, 2, 2, 2, 1, 1, 2, 2, 1, 1 };

    // ---- 简报要求的公开字段 ----

    /// <summary>全部帧（顺序即播放顺序）。</summary>
    public List<TrueHdFrame> Frames = new();

    /// <summary>采样率（Hz）。</summary>
    public int SampleRate = 48000;

    /// <summary>声道数。</summary>
    public int Channels = 2;

    /// <summary>位深。</summary>
    public int BitDepth = 24;

    /// <summary>true = TrueHD（同步字 0xF8726FBA），false = MLP（0xF8726FBB）。</summary>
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
                if (!f.HaveParameters) f.ApplyMajorSync(w, p);   // 同步字直开：p 就是 major sync 起点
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
                if (!f.HaveParameters && size >= 4 + MajorSyncBytes) f.ApplyMajorSync(w, p + 4);
            }
            p += size;
        }

        f.Finish(fileLen);
        if (f.Frames.Count == 0) throw new InvalidDataException("没有解析到 TrueHD/MLP 帧");
        return f;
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
        DurationSeconds = Frames.Count * (double)SamplesPerFrame / SampleRate;
    }

    /// <summary>从 major sync（同步字起点）取采样率 / 声道 / 位深。</summary>
    private void ApplyMajorSync(Window w, long majorSyncAt)
    {
        var head = w.Get(majorSyncAt, 4 + MajorSyncBytes);
        if (head.Length < 4 + MajorSyncBytes) return;

        int streamType = head[3];
        var bits = new MsbBits(head);
        bits.Skip(32);                              // 24 位同步字 + 8 位流类型已确认

        int rateBits;
        if (streamType == 0xBA)
        {
            // TrueHD：ratebits(4) + 4 位保留 + chan_mod0(2) chan_mod1(2) chanmap1(5) chan_mod2(2) chanmap2(13)
            rateBits = bits.Read(4);
            bits.Skip(4);
            bits.Read(2);                           // channel_modifier_thd_stream0
            bits.Read(2);                           // channel_modifier_thd_stream1
            int map1 = bits.Read(5);
            bits.Read(2);                           // channel_modifier_thd_stream2
            int map2 = bits.Read(13);
            BitDepth = 24;                          // TrueHD 位深固定 24（ffmpeg 同样硬编码）
            int ch1 = ChannelsOf(map1);
            int ch2 = ChannelsOf(map2);
            Channels = Math.Max(ch1, ch2);
            IsTrueHd = true;
        }
        else if (streamType == 0xBB)
        {
            // MLP：group1_quant(4) group2_quant(4) ratebits1(4) ratebits2(4) + 11 位保留 + channel_arrangement(5)
            int q1 = bits.Read(4);
            bits.Read(4);
            rateBits = bits.Read(4);
            bits.Read(4);
            bits.Skip(11);
            int ca = bits.Read(5);
            BitDepth = q1 < MlpQuants.Length ? MlpQuants[q1] : 24;
            Channels = ca < MlpChannels.Length ? MlpChannels[ca] : 2;
            IsTrueHd = false;
        }
        else
        {
            return;
        }

        SampleRate = 0xF == rateBits ? 0 : ((rateBits & 8) != 0 ? 44100 : 48000) << (rateBits & 7);
        SamplesPerFrame = 40 << (rateBits & 7);
        if (SampleRate <= 0) SampleRate = 48000;
        HaveParameters = true;

        // 后面的公共字段：is_vbr / peak_bitrate / num_substreams（报告里用）
        bits.Skip(48);
        bits.Read(1);                               // is_vbr
        bits.Read(15);                              // peak_bitrate
        Substreams = bits.Read(4);
    }

    private static int ChannelsOf(int chanMap)
    {
        int n = 0;
        for (int i = 0; i < ThdChanCount.Length; i++)
            if (((chanMap >> i) & 1) != 0) n += ThdChanCount[i];
        return n;
    }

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
