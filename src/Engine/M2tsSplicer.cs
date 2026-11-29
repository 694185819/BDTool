using System.IO;

namespace BDTool.Engine;

public enum TrackKind { Subtitle, Audio, AudioPairThdAc3 }

public sealed class TrackSpec
{
    public TrackKind Kind;
    public string Path = "";
    /// <summary>
    /// 仅 <see cref="TrackKind.AudioPairThdAc3"/> 使用：AC-3 伴轨路径。
    /// 此时 Path = TrueHD 路径，两条流交织进同一个 PID（子流 0x72 = TrueHD，0x76 = AC-3）。
    /// </summary>
    public string Path2 = "";
    public ushort Pid;
    public string Language = "und";
    public int DelayMs;
    /// <summary>
    /// TrueHD 轨在 PMT 里的 ES_info 形态（只影响 TrueHD / TrueHD+AC-3 双子流）：
    /// 0 = 保持 11 字节（默认，与既有行为逐字节一致）；1 = 强制 12 字节（Atmos 盘实测形态）；
    /// 2 = 按 major sync 的 substream 数自动判定（tsMuxer mlpStreamReader.h: substreams==4 → Atmos）。
    /// </summary>
    public int ThdAtmosMode;
}

/// <summary>
/// 在 TS 包层面编辑 m2ts：可同时插入多条 PGS 字幕与多条音轨、删除任意流。
/// 视频与既有音频的字节完全不动；PMT 同步改写；时间轴不做整体偏移。
/// <para>
/// <c>dueShiftPts</c>（可选，默认 0）：只平移“插入排期”（Due，源 ATS 时间轴），
/// 不改变写进 PES 头的 PTS/DTS。用于 clip 内 PTS 与源 ATS 跨越了整数个 30 位 ATS
/// 回绕周期的盘（见 <see cref="ClipPtAlignment"/>）；默认 0 时与历史行为逐字节一致。
/// </para>
/// </summary>
public sealed class M2tsSplicer
{
    private const int Pkt = 192;
    private const long WrapTick = 1L << 30;
    private const long PtcToAts = 300;
    private const long LeadTicks = 27_000_000L;

    public sealed class Result
    {
        public int InsertedSets;
        public int InsertedAudioFrames;
        public int InsertedPackets;
        /// <summary>PMT 实际发生条目增删的次数（跨包 PMT 也计入）。</summary>
        public int PmtRewrites;
        /// <summary>解析到的 PMT section 出现次数（每个出现含 1..N 个 TS 包）。</summary>
        public int PmtSectionsParsed;
        /// <summary>输出 PMT 记录数 − 源 PMT 记录数（重新切包导致包数变化时非 0）。</summary>
        public long PmtPacketDelta;
        /// <summary>源文件里 PMT 占用的 192 字节记录总数。</summary>
        public long SourcePmtRecords;
        /// <summary>输出文件里 PMT 占用的 192 字节记录总数。</summary>
        public long OutPmtRecords;
        /// <summary>输出 PMT 声明的 ES PID（排好序；供调用方自检与 STN 对比）。</summary>
        public List<ushort> PmtDeclaredPids = new();
        public long SourcePackets;
        public long RemovedPackets;
        public long Clamped;
        /// <summary>EOF 时补写进文件尾部的待插入包数（修复前这些包会被直接丢弃）。</summary>
        public long FlushedAtEnd;
        /// <summary>EOF 时因 PES PTS 超出剪辑出点（最后视频 PES 的 PTS + 一帧时长）而丢弃的包数。</summary>
        public long DroppedAtEnd;
        /// <summary>推导出的剪辑出点 PTS（90kHz）；0 = 源里取不到可信视频 PTS，不做截断。</summary>
        public long TimelineEndPts;
        /// <summary>排空后的残余待插入包数（正常应恒为 0）。</summary>
        public long PendingAtEnd;
        public string Message = "";
    }

    private sealed class TrackState
    {
        public TrackSpec Spec = new();
        public byte Cc;
        public bool IsSub;

        // 字幕
        /// <summary>每段：插入排期（Due，含 dueShiftPts，只用于和源 ATS 比较）、写出的 PES PTS（PTS 域，不含位移）、包。</summary>
        public List<(long Due, long Pts, List<byte[]> Packets)> Bursts = new();
        public int BurstIdx;

        // 音轨
        public List<(long Offset, int Size)> Frames = new();
        public int FrameIdx;
        public long Step;
        public long BasePts;
        public long AudioDelayTicks;
        public int SamplesPerPes = 1;
        public byte ExtByte = 0x71;
        /// <summary>PES 扩展前 3 字节的首字节：AC-3/TrueHD/DTS-HD 用 0x0F，普通 DTS 零售盘实测用 0x01。</summary>
        public byte ExtPrefix = 0x0F;
        public byte CodingType = 0x81;
        public byte StreamId = 0xFD;
        /// <summary>PES 头的 flags1（'10' + 加密/优先级/对齐等标志）。AC-3/TrueHD 0x80，普通 DTS 与 LPCM 零售盘 0x84（data_alignment_indicator=1）。</summary>
        public byte Flags1 = 0x80;
        public FileStream? Fs;
        /// <summary>DTS-HD 轨：按 AU 封装（核心 0x71 / 扩展 0x72 两个 PES）。</summary>
        public DtsFile? Dts;
        /// <summary>TrueHD/MLP 轨：每帧一个 PES（零售蓝光实测封装）。</summary>
        public TrueHdFile? Thd;
        /// <summary>LPCM 轨（WAV → 5 ms 帧 + 4 字节帧头，stream_type 0x80 / PES 0xBD）。</summary>
        public LpcmFile? Lpcm;
        /// <summary>TrueHD + AC-3 伴轨（同一 PID 双子流）：AC-3 那条流的帧表。</summary>
        public Ac3File? PairAc3;
        public int PairFrameIdx;
        /// <summary>AC-3 伴轨每个 PES 的 90 kHz PTS 步进（1536 样本 = 2880 tick @48 kHz）。</summary>
        public long PairStep;
        /// <summary>AC-3 伴轨的文件句柄（与 TrueHD 主轨分开读）。</summary>
        public FileStream? Fs2;
        /// <summary>写进 PMT 的 ES_info 字节（null/空 = ES_info_length 0，与旧行为一致）。</summary>
        public byte[]? PmtEsInfo;
    }

    /// <summary>
    /// pending 队列里的一段连续包（一个 PES，或一个字幕段的全部包）。
    /// 记录 PTS 与原始包数，EOF 排空时据此判断是否已超出剪辑出点、以及是否为“半条 PES”（不能截断）。
    /// </summary>
    private sealed class PendingGroup
    {
        public long Pts;            // 本组包的 PES PTS（90kHz）；字幕段 = 显示集 PTS
        public int Left;            // 尚未写出的包数
        public int Total;           // 原始包数
        public int AudioFrames;     // 本组代表的音轨帧数（字幕组 = 0）
        public int SubSegments;     // 本组代表的字幕段数（音轨组 = 0）
    }

    public static Result Splice(string srcPath, string dstPath, ushort pmtPid,
                                HashSet<ushort> remove, List<TrackSpec> tracks, long audioBasePts,
                                long dueShiftPts = 0, bool? thdAtmos = null)
    {
        remove ??= new HashSet<ushort>();
        var result = new Result();
        var states = new List<TrackState>();

        // 只用于“何时插入”的排期位移（27MHz ATS 域）；不进入 PES 头。
        long dueShiftAts = dueShiftPts * PtcToAts;

        // ---- 准备各轨 ----
        foreach (var t in tracks)
        {
            var st = new TrackState { Spec = t };
            if (t.Kind == TrackKind.Subtitle)
            {
                st.IsSub = true;
                var segs = PgsReader.ReadSegments(t.Path);
                long delay = (long)t.DelayMs * 90;
                foreach (var s in segs)
                {
                    long pts = s.Pts + delay + audioBasePts;
                    var pkts = new List<byte[]>();
                    foreach (var pes in BuildPgsPes(s, delay + audioBasePts))
                        pkts.AddRange(Packetize(pes, t.Pid, ref st.Cc));
                    // Due = 写出的 PES PTS×300 + 排期位移（位移只影响插入时机，不进 PES 头）
                    st.Bursts.Add((pts * PtcToAts + dueShiftAts, pts, pkts));
                }
                // 保持源文件原始段序：同一显示集内 PCS/WDS/PDS/ODS/END 的顺序不能动
            }
            else
            {
                if (t.Kind == TrackKind.AudioPairThdAc3)
                {
                    // TrueHD + AC-3 伴轨：两条流交织进同一个 PID（复刻零售蓝光 TrueHD 轨）：
                    //   * PMT：一条 stream_type 0x83 + 11 字节 ES_info（05 04 "AC-3" + Dolby 私有描述符）；
                    //   * PES：stream_id 0xFD、flags 0x80/0x81、header_len 8、仅 PTS；
                    //          TrueHD 子流标记 0F 81 72（每帧一个 PES、PTS 步进 75 tick@48 kHz）；
                    //          AC-3  子流标记 0F 81 76（每帧一个 PES、PTS 步进 2880 tick@48 kHz）；
                    //   * 两条流的 PES 按 PTS 顺序交错写入同一个 PID。
                    if (string.IsNullOrWhiteSpace(t.Path2))
                        throw new InvalidDataException($"AUDPAIR：PID 0x{t.Pid:X4} 缺少 AC-3 伴轨路径");
                    if (!File.Exists(t.Path))
                        throw new FileNotFoundException($"AUDPAIR：TrueHD 文件不存在：{t.Path}");
                    if (!File.Exists(t.Path2))
                        throw new FileNotFoundException($"AUDPAIR：AC-3 文件不存在：{t.Path2}");

                    var h = TrueHdFile.Load(t.Path);
                    var a = Ac3File.LoadStreaming(t.Path2);
                    if (a.SampleRate <= 0) throw new InvalidDataException("AUDPAIR：AC-3 伴轨采样率非法");
                    st.Thd = h;
                    st.PairAc3 = a;
                    st.Step = h.Step90k;
                    st.PairStep = (long)1536 * 90000 / a.SampleRate;
                    st.StreamId = 0xFD;
                    st.CodingType = 0x83;
                    st.PmtEsInfo = BuildTrueHdEsInfo(h.Channels, ResolveThdAtmos(st.Spec.ThdAtmosMode, h.Substreams));
                    result.Message += $"TrueHD+AC-3 双子流 {t.Pid:X4}: "
                                    + $"TrueHD {h.Frames.Count:N0} 帧（{h.SampleRate}Hz / {h.Channels}ch / {h.BitDepth}bit，"
                                    + $"PTS 步进 {h.Step90k}，{h.DurationText}）"
                                    + $" + AC-3 {a.Frames.Count:N0} 帧（{a.SampleRate}Hz / {a.Channels}ch，"
                                    + $"PTS 步进 {st.PairStep}，{TimeSpan.FromSeconds(a.Frames.Count * 1536.0 / a.SampleRate):hh\\:mm\\:ss\\.fff}）; ";
                    if (h.SampleRate != a.SampleRate)
                        result.Message += $"（⚠ 两条流采样率不一致：{h.SampleRate} / {a.SampleRate}）; ";
                    if (h.Channels != a.Channels)
                        result.Message += $"（⚠ 两条流声道数不一致：{h.Channels} / {a.Channels}，PMT 按 TrueHD 写）; ";
                    if (h.Resyncs > 0)
                        result.Message += $"（TrueHD 帧链重新对齐 {h.Resyncs} 次）; ";
                }
                else if (TrueHdFile.LooksLikeTrueHd(t.Path))
                {
                    // 零售蓝光 TrueHD（实测：参考盘 PID 0x1100/0x1101，stream_type 0x83）：
                    //   * 一个 PES 恰好承载一个访问单元（帧），帧头 4 字节 + 可选 major sync；
                    //   * PES：stream_id 0xFD、flags 0x80/0x81、header_len 8、PTS 后跟 0F 81 72；
                    //   * PTS 步进 = 每帧样本数（48 kHz 时 40 样本 = 75 tick@90kHz）；
                    //   * PMT 的 0x83 条目带 11 字节 ES_info：05 04 "AC-3" + 81 03 06 48 0x0X。
                    var h = TrueHdFile.Load(t.Path);
                    st.Thd = h;
                    st.Frames = h.Frames.Select(x => (x.Offset, x.Size)).ToList();
                    st.Step = h.Step90k;
                    st.SamplesPerPes = 1;
                    st.StreamId = 0xFD;
                    st.ExtByte = 0x72;
                    st.CodingType = 0x83;
                    st.PmtEsInfo = BuildTrueHdEsInfo(h.Channels, ResolveThdAtmos(st.Spec.ThdAtmosMode, h.Substreams));
                    result.Message += $"{h.FormatText} {t.Pid:X4}: {h.Frames.Count} 帧（major sync {h.MajorSyncFrames}；"
                                    + $"{h.SampleRate}Hz / {h.Channels}ch / {h.BitDepth}bit，"
                                    + $"PTS 步进 {h.Step90k} tick，{h.DurationText}）; ";
                    if (!h.HaveParameters)
                        result.Message += "（未取到 major sync 参数，按 48000/2ch/24bit 兜底）; ";
                    if (h.Resyncs > 0)
                        result.Message += $"（帧链重新对齐 {h.Resyncs} 次）; ";
                }
                else if (DtsFile.LooksLikeDts(t.Path))
                {
                    var d = DtsFile.Load(t.Path);
                    st.Frames = d.Frames;
                    st.Step = d.Step90k;
                    st.ExtByte = 0x72;
                    if (d.IsDtsHd)
                    {
                        // 蓝光 DTS-HD：一个 AU = 核心帧 + 扩展帧，分别封成 0x71 / 0x72 两个 PES，
                        // PTS 按 AU 的样本数推进（与零售蓝光 DTS-HD MA 轨的封装一致）。
                        st.Dts = d;
                        st.StreamId = 0xFD;
                        st.SamplesPerPes = 1;
                        st.CodingType = d.HasXll ? (byte)0x86 : (byte)0x85;
                        result.Message += $"{d.ProfileText} {t.Pid:X4}: {d.Frames.Count} AU（核心 {d.CoreFrames} + 扩展 {d.ExtensionFrames}；"
                                        + $"{d.SampleRate}Hz / {d.Channels}ch / {d.BitDepth}bit，{d.DurationText}）; ";
                    }
                    else
                    {
                        // 普通 DTS 核心流：按零售盘实测封装（H: 00037.mpls → clip 00024，STN coding 0x82，
                        // PID 0x1100 全部 1191 个 PES 都是这个形状）：
                        //   stream_id 0xFD、flags1 0x84、flags2 0x81、PES 头长度 8、扩展 01 81 71、
                        //   每 PES 恰好一帧（1024 字节）、PTS 按 512 样本（960 tick@48kHz）步进。
                        // tsMuxer dtsStreamReader.cpp writePESExtension() 同样写 0x01 0x81 0x71
                        // （注释 "0f 81 71 - from blu ray DTS-HD"，0x0F 与 0x01 只是同一保留字节的两种写法）。
                        st.SamplesPerPes = 1;
                        st.StreamId = 0xFD;
                        st.ExtByte = 0x71;
                        st.ExtPrefix = 0x01;
                        st.Flags1 = 0x84;
                        st.CodingType = 0x82;          // 零售 PMT 的普通 DTS stream_type（旧实现写成 0x81 = AC-3）
                        result.Message += $"DTS {t.Pid:X4}: {d.Frames.Count} 帧（每 PES 1 帧，0xFD + 01 81 71，"
                                        + $"{d.SampleRate}Hz / {d.Channels}ch，PTS 步进 {d.Step90k}）; ";
                    }
                }
                else if (LpcmFile.LooksLikeLpcm(t.Path))
                {
                    // 零售蓝光 LPCM（stream_type 0x80；实测 24bit/48k/2ch、6ch 的 16/24bit 零售盘）：
                    //   · 一个 PES 正好一个 5 ms 帧：4 字节 LPCM 帧头 + 音频数据；
                    //   · PES：stream_id 0xBD、flags1 0x84（data_alignment_indicator=1，11 个零售样本里 9 个是
                    //     0x84，只有 K: 00007 与 UHD 魔女宅急便 00005 是 0x80）、flags2 0x80、header_len 5
                    //     （仅 PTS）、无 PES 扩展、PTS 步进 450；
                    //   · PMT：stream_type 0x80 + 10 字节 ES_info（05 08 'HDMV' FF 80 xx yy）。
                    var lp = LpcmFile.Load(t.Path);
                    st.Lpcm = lp;
                    st.SamplesPerPes = 1;
                    st.Step = LpcmFile.Step90k;
                    st.StreamId = 0xBD;
                    st.Flags1 = 0x84;
                    st.CodingType = 0x80;
                    st.PmtEsInfo = LpcmFile.BuildEsInfo(lp.Channels, lp.SampleRate, lp.BitDepth);
                    result.Message += $"LPCM {t.Pid:X4}: {lp.FrameCount:N0} 个 5ms 帧（{lp.FormatText}，"
                                    + $"PES 0xBD，PTS 步进 {LpcmFile.Step90k}，{lp.DurationText}）; ";
                    // 20bit / 7-8 声道没有零售真盘样本：消息里带一句短提示（--apply2 报告另有完整提示行）
                    if (lp.UnverifiedShortWarning is { } unverified)
                        result.Message += $"（⚠ {unverified}，建议注入后试听关键段落）; ";
                }
                else if (Eac3File.LooksLikeEac3(t.Path))
                {
                    var e = Eac3File.Load(t.Path);
                    st.Frames = e.Frames.Select(x => (x.Offset, x.Size)).ToList();
                    st.Step = (long)e.SamplesPerFrame * 90000 / e.SampleRate;
                    st.SamplesPerPes = 1;
                    st.StreamId = 0xBD;
                    st.ExtByte = 0x72;
                    st.CodingType = 0x84;
                    result.Message += $"E-AC-3 {t.Pid:X4}: {e.Frames.Count} 帧; ";
                }
                else
                {
                    var a = Ac3File.Load(t.Path);
                    st.Frames = a.Frames.Select(x => (x.Offset, x.Size)).ToList();
                    st.Step = (long)1536 * 90000 / a.SampleRate;
                    st.SamplesPerPes = 1;
                    st.StreamId = 0xFD;
                    st.ExtByte = 0x71;
                    st.CodingType = 0x81;
                    result.Message += $"AC-3 {t.Pid:X4}: {a.Frames.Count} 帧; ";
                }
                st.BasePts = audioBasePts;
                st.AudioDelayTicks = (long)t.DelayMs * 90;
                st.Fs = new FileStream(t.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                if (t.Kind == TrackKind.AudioPairThdAc3)
                    st.Fs2 = new FileStream(t.Path2, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            }
            states.Add(st);
        }

        var adds = new List<(ushort Pid, byte Type, byte[]? EsInfo)>();
        foreach (var st in states)
        {
            byte type = st.IsSub ? (byte)0x90 : st.CodingType;
            adds.Add((st.Spec.Pid, type, st.PmtEsInfo));
        }

        var pending = new Queue<byte[]>();
        var pendingGroups = new Queue<PendingGroup>();
        long srcLen = new FileInfo(srcPath).Length;

        // ---- PMT 改写前提 ----
        // 新增/删除流必须同步改写 PMT；跨包 PMT（零售 UHD 盘 426 字节 = 3 个 TS 包，且续包可能与其他流
        // 交织）统一走“预扫出完整 section → 重建 → 按源 PMT 包的位置逐包替换/重切”的路径。
        // 无法安全处理时一律抛异常中止，绝不静默输出“TS 里加了流、PMT 里却没有”的坏盘。
        bool pmtMustChange = adds.Count > 0 || remove.Count > 0;
        if (pmtMustChange && pmtPid == 0)
            throw new InvalidDataException("要新增/删除流时必须指定 PMT PID（传 0 无法同步改写 PMT，拒绝输出坏盘）");
        if (pmtMustChange && remove.Contains(pmtPid))
            throw new InvalidDataException($"拒绝删除 PMT PID 0x{pmtPid:X4}");

        // ---- 剪辑出点推算（只读，不改变任何输出字节）----
        // PMT 里的视频 PID，以及各视频 PID 的 PES PTS 统计；EOF 排空时用它判断“时间轴结束时间”。
        var videoPids = new HashSet<ushort>();
        var videoPts = new Dictionary<ushort, (long Count, long Min, long Max)>();

        // 预扫 PMT：拿到完整 section（跨包/交织都支持）并一次性算出改写后的新 section。
        // 这样主循环遇到每个 PMT 出现时只需按“源 PMT 包的位置”逐包替换，不必依赖续包相邻。
        PmtPlan? pmtPlan = null;
        if (pmtPid != 0)
        {
            pmtPlan = PreScanPmt(srcPath, pmtPid, adds, remove);
            foreach (var e in pmtPlan.Source.Entries)
            {
                if (PmtSection.IsVideoStreamType(e.StreamType)) videoPids.Add(e.Pid);
            }
        }
        var pmtDeclared = pmtPlan != null ? new HashSet<ushort>(pmtPlan.Source.Pids) : new HashSet<ushort>();
        int pmtSectionsParsed = 0, pmtSectionsChanged = 0;
        long pmtSrcRecords = 0, pmtOutRecords = 0;
        long pmtPacketDelta = 0;
        byte pmtSrcCcNext = 0;
        bool pmtSrcCcValid = false;
        byte pmtOutCcNext = 0;
        bool pmtOutCcValid = false;
        int pmtContLeft = 0;         // 当前 PMT 出现还差几个续包
        int pmtWritten = 0;          // 当前 PMT 出现已写出几个包
        int pmtSrcN = 0;             // 当前 PMT 出现的源 TS 包数
        byte[] pmtCollect = Array.Empty<byte>();
        int pmtCollectHave = 0, pmtCollectTotal = 0;

        using (var fi = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        using (var fo = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            var rec = new byte[Pkt];
            var outRec = new byte[Pkt];
            long ext = -1, interval = 385, outCursor = -1, count = 0;

            // 读入一条 192 字节记录并推进 ATS 时序（首条建基准，后续按 30 位回绕展开）
            void AdvanceAts(byte[] r)
            {
                long raw = ((long)(r[0] & 0x3F) << 24) | ((long)r[1] << 16) | ((long)r[2] << 8) | r[3];
                if (ext < 0)
                {
                    if (Environment.GetEnvironmentVariable("BDTOOL_DEBUG") == "1")
                    {
                        Console.Error.WriteLine($"[DBG {Path.GetFileName(dstPath)}] 首包ATS={raw} basePts={audioBasePts}");
                        foreach (var stz in states)
                            if (stz.IsSub && stz.Bursts.Count > 0)
                                Console.Error.WriteLine($"[DBG {Path.GetFileName(dstPath)}] 字幕 {stz.Bursts.Count} 段 Due 首={stz.Bursts[0].Due} 末={stz.Bursts[^1].Due} Lead={LeadTicks}");
                    }
                    // 基准 = 首条记录 ATS。outCursor 取 raw-1：首条记录写出的 ATS 才等于源值。
                    // （旧写法 outCursor = raw 会让首条记录的 outAts <= outCursor 命中下面的
                    // “强制偏移"，把第 1 条记录的 ATS +1 tick —— 实测 27MHz 下 37ns，不影响播放，
                    // 但破坏了"除插入包外逐字节不变"的承诺，也和我们自己的逐字节校验口径不一致。）
                    ext = raw; outCursor = raw - 1;
                    return;
                }
                long diff = raw - (ext & (WrapTick - 1));
                if (diff < -(WrapTick / 2)) diff += WrapTick;
                else if (diff > WrapTick / 2) diff -= WrapTick;
                ext += diff;
                if (diff > 50 && diff < 20000) interval = (interval * 15 + diff) / 16;
            }

            // 一次 PMT 出现的最后一个包已写出：校验收集到的 section 与模板一致，必要时补写多出的新包
            void FinishPmtOccurrence()
            {
                var plan = pmtPlan!;
                if (pmtCollectHave < pmtCollectTotal)
                    throw new InvalidDataException($"PMT section 不完整：只收集到 {pmtCollectHave}/{pmtCollectTotal} 字节");
                if (!pmtCollect.AsSpan(0, pmtCollectTotal).SequenceEqual(plan.Source.Bytes))
                    throw new InvalidDataException(
                        $"PMT 内容在 clip 中途变化（源记录 {count} 收集到的 section 与预扫模板不一致）——"
                        + "暂不支持，拒绝静默输出坏盘");
                while (pmtWritten < plan.NewPackets)
                {
                    outCursor++;
                    WriteRecord(fo, outRec, outCursor, plan.Packet(pmtWritten, pmtOutCcNext));
                    pmtOutCcNext = (byte)((pmtOutCcNext + 1) & 0x0F);
                    pmtWritten++;
                    pmtOutRecords++;
                }
                pmtPacketDelta += plan.NewPackets - pmtSrcN;
            }

            while (true)
            {
                if (ReadFull(fi, rec, Pkt) < Pkt) break;
                count++;
                AdvanceAts(rec);

                if (remove.Count > 0 && remove.Contains((ushort)TsPid(rec)))
                {
                    result.RemovedPackets++;
                    continue;
                }

                // 记录源视频 PES 的 PTS 范围（只读；用于 EOF 时推算剪辑出点，不影响正常路径输出）
                if (videoPids.Count > 0 && (rec[5] & 0x40) != 0)
                {
                    ushort vpid = (ushort)TsPid(rec);
                    if (videoPids.Contains(vpid) && TryReadPesPts(rec, out long vpts))
                    {
                        if (videoPts.TryGetValue(vpid, out var vc))
                            videoPts[vpid] = (vc.Count + 1, Math.Min(vc.Min, vpts), Math.Max(vc.Max, vpts));
                        else
                            videoPts[vpid] = (1, vpts, vpts);
                    }
                }

                // 各轨到期数据入队
                foreach (var st in states)
                {
                    if (st.IsSub)
                    {
                        while (st.BurstIdx < st.Bursts.Count && st.Bursts[st.BurstIdx].Due - LeadTicks <= ext)
                        {
                            var burst = st.Bursts[st.BurstIdx];
                            EnqueueGroup(pending, pendingGroups, burst.Pts, burst.Packets, 0, 1);
                            st.BurstIdx++;
                            result.InsertedSets++;
                        }
                    }
                    else if (st.Dts != null && st.Fs != null)
                    {                        // DTS-HD：一个 AU 拆成“核心 0x71 + 扩展 0x72”两个 PES，共用同一 PTS
                        var d = st.Dts;
                        while (st.FrameIdx < st.Frames.Count)
                        {
                            long pts = st.BasePts + st.AudioDelayTicks + st.FrameIdx * st.Step;
                            if (pts * PtcToAts + dueShiftAts - LeadTicks > ext) break;

                            var au = d.Aus[st.FrameIdx];
                            var auBuf = new byte[au.Size];
                            st.Fs.Seek(au.Offset, SeekOrigin.Begin);
                            if (ReadFull(st.Fs, auBuf, au.Size) < au.Size) break;

                            if (au.CoreSize > 0)
                                EnqueueAudioPes(pending, pendingGroups, auBuf, 0, au.CoreSize, pts, 0x71, 0x84,
                                                st.Spec.Pid, ref st.Cc, 1);
                            if (au.Size > au.CoreSize)
                                EnqueueAudioPes(pending, pendingGroups, auBuf, au.CoreSize, au.Size - au.CoreSize,
                                                pts, 0x72, 0x84, st.Spec.Pid, ref st.Cc, au.CoreSize > 0 ? 0 : 1);

                            st.FrameIdx++;
                            result.InsertedAudioFrames++;
                        }
                    }
                    else if (st.Thd != null && st.PairAc3 != null && st.Fs != null && st.Fs2 != null)
                    {
                        // TrueHD + AC-3 伴轨：两条子流按 PTS 顺序交错写入同一个 PID。
                        //   TrueHD PES：0F 81 72，PTS 步进 75 tick（40 样本/帧，1200 帧/秒）；
                        //   AC-3   PES：0F 81 76，PTS 步进 2880 tick（1536 样本/帧 = 32 ms）。
                        // PTS 相同时先写 TrueHD（主子流 0x72），再写 AC-3 伴轨（0x76）。
                        var thd = st.Thd;
                        var ac3 = st.PairAc3;
                        while (true)
                        {
                            bool thdLeft = st.FrameIdx < thd.Frames.Count;
                            bool ac3Left = st.PairFrameIdx < ac3.Frames.Count;
                            if (!thdLeft && !ac3Left) break;

                            long thdPts = st.BasePts + st.AudioDelayTicks + (long)st.FrameIdx * st.Step;
                            long ac3Pts = st.BasePts + st.AudioDelayTicks + (long)st.PairFrameIdx * st.PairStep;
                            bool thdDue = thdLeft && thdPts * PtcToAts + dueShiftAts - LeadTicks <= ext;
                            bool ac3Due = ac3Left && ac3Pts * PtcToAts + dueShiftAts - LeadTicks <= ext;
                            if (!thdDue && !ac3Due) break;

                            if (thdDue && (!ac3Due || thdPts <= ac3Pts))
                            {
                                var fr = thd.Frames[st.FrameIdx];
                                if (fr.Size <= 0 || fr.Size > 65524) break;   // PES_packet_length 只有 16 位
                                var buf = new byte[fr.Size];
                                st.Fs.Seek(fr.Offset, SeekOrigin.Begin);
                                if (ReadFull(st.Fs, buf, fr.Size) < fr.Size) break;

                                var pes = BuildAudioPes(buf, thdPts, 0x72, 0xFD);
                                EnqueueGroup(pending, pendingGroups, thdPts,
                                             Packetize(pes, st.Spec.Pid, ref st.Cc), 1, 0);
                                st.FrameIdx++;
                            }
                            else
                            {
                                var fr = ac3.Frames[st.PairFrameIdx];
                                if (fr.Size <= 0 || fr.Size > 65524) break;
                                var buf = new byte[fr.Size];
                                st.Fs2.Seek(fr.Offset, SeekOrigin.Begin);
                                if (ReadFull(st.Fs2, buf, fr.Size) < fr.Size) break;

                                var pes = BuildAudioPes(buf, ac3Pts, 0x76, 0xFD);
                                EnqueueGroup(pending, pendingGroups, ac3Pts,
                                             Packetize(pes, st.Spec.Pid, ref st.Cc), 1, 0);
                                st.PairFrameIdx++;
                            }
                            result.InsertedAudioFrames++;
                        }
                    }
                    else if (st.Thd != null && st.Fs != null)
                    {
                        // TrueHD：一帧一个 PES（零售盘实测；不合并、不拆分）。
                        // PES 头 = 00 00 01 FD | PES_packet_length | 80 | 81 | 08 | PTS(5) | 0F 81 72，
                        // 载荷 = 完整一帧（含 4 字节帧头，major sync 帧含 28 字节 major sync）。
                        var thd = st.Thd;
                        while (st.FrameIdx < thd.Frames.Count)
                        {
                            long pts = st.BasePts + st.AudioDelayTicks + st.FrameIdx * st.Step;
                            if (pts * PtcToAts + dueShiftAts - LeadTicks > ext) break;

                            var fr = thd.Frames[st.FrameIdx];
                            if (fr.Size <= 0 || fr.Size > 65524) break;   // PES_packet_length 只有 16 位
                            var buf = new byte[fr.Size];
                            st.Fs.Seek(fr.Offset, SeekOrigin.Begin);
                            if (ReadFull(st.Fs, buf, fr.Size) < fr.Size) break;

                            var pes = BuildAudioPes(buf, pts, st.ExtByte, st.StreamId);
                            EnqueueGroup(pending, pendingGroups, pts,
                                         Packetize(pes, st.Spec.Pid, ref st.Cc), 1, 0);
                            st.FrameIdx++;
                            result.InsertedAudioFrames++;
                        }
                    }
                    else if (st.Lpcm != null && st.Fs != null)
                    {
                        // LPCM：一个 5 ms 帧一个 PES（PES 0xBD + 4 字节 LPCM 帧头，PTS 步进 450）。
                        var lp = st.Lpcm;
                        while (st.FrameIdx < lp.FrameCount)
                        {
                            long pts = st.BasePts + st.AudioDelayTicks + st.FrameIdx * LpcmFile.Step90k;
                            if (pts * PtcToAts + dueShiftAts - LeadTicks > ext) break;

                            var payload = lp.ReadFrame(st.Fs, st.FrameIdx);
                            var pes = BuildAudioPes(payload, pts, 0x71, st.StreamId, st.Flags1);
                            EnqueueGroup(pending, pendingGroups, pts,
                                         Packetize(pes, st.Spec.Pid, ref st.Cc), 1, 0);
                            st.FrameIdx++;
                            result.InsertedAudioFrames++;
                        }
                    }
                    else if (st.Fs != null)
                    {
                        while (st.FrameIdx < st.Frames.Count)
                        {
                            long pts = st.BasePts + st.AudioDelayTicks + st.FrameIdx * st.Step;
                            if (pts * PtcToAts + dueShiftAts - LeadTicks > ext) break;

                            int take = Math.Min(st.SamplesPerPes, st.Frames.Count - st.FrameIdx);
                            int total = 0;
                            for (int k = 0; k < take; k++) total += st.Frames[st.FrameIdx + k].Size;

                            var buf = new byte[total];
                            var tmp = new byte[total];
                            int w = 0;
                            bool ok = true;
                            for (int k = 0; k < take; k++)
                            {
                                var (off, size) = st.Frames[st.FrameIdx + k];
                                st.Fs.Seek(off, SeekOrigin.Begin);
                                if (ReadFull(st.Fs, tmp, size) < size) { ok = false; break; }
                                Array.Copy(tmp, 0, buf, w, size);
                                w += size;
                            }
                            if (!ok) break;

                            var pes = BuildAudioPes(buf, pts, st.ExtByte, st.StreamId, st.Flags1, st.ExtPrefix);
                            EnqueueGroup(pending, pendingGroups, pts,
                                         Packetize(pes, st.Spec.Pid, ref st.Cc), take, 0);
                            st.FrameIdx += take;
                            result.InsertedAudioFrames += take;
                        }
                    }
                }

                // 均匀铺进间隙
                if (pending.Count > 0)
                {
                    long avail = ext - outCursor;
                    int k = Math.Max(1, pending.Count / 1500);
                    if (k > 1) k = Math.Min(k, (int)Math.Max(1, avail / 8));
                    if (k > pending.Count) k = pending.Count;
                    long step = avail / (k + 1);
                    if (step < 1) step = 1;
                    for (int i = 0; i < k; i++)
                    {
                        outCursor += step;
                        WriteRecord(fo, outRec, outCursor, pending.Dequeue());
                        result.InsertedPackets++;
                        if (pendingGroups.Count > 0)
                        {
                            var g = pendingGroups.Peek();
                            if (--g.Left <= 0) pendingGroups.Dequeue();
                        }
                    }
                }

                long outAts = ext;
                if (outAts <= outCursor) { outAts = outCursor + 1; result.Clamped++; }
                outCursor = outAts;
                long low = outAts & (WrapTick - 1);

                if (pmtPid != 0 && TsPid(rec) == pmtPid)
                {
                    // ================= PMT（可跨包、续包可与其他流交织） =================
                    // 改写后的 PMT 按“源 PMT 包的位置”逐包替换：首包位置写新包 #0、每个续包位置写新包 #1..#，
                    // 新包数多于源包数时多出的包紧跟最后一个源续包写出（TS 允许 PMT 与其他流交织）；
                    // 新包数少于源包数时多出的源续包不写。任何结构异常一律中止，绝不静默写坏。
                    var plan = pmtPlan!;
                    bool isPusi = (rec[5] & 0x40) != 0;
                    int afc = (rec[7] >> 4) & 0x03;
                    int payload = afc == 0x03 ? 9 + rec[8] : afc == 0x01 ? 8 : -1;
                    if (payload < 0 || payload >= Pkt)
                        throw new InvalidDataException($"PMT 包（源记录 {count}）没有有效负载，无法安全改写 PMT");
                    byte srcCc = (byte)(rec[7] & 0x0F);
                    if (pmtSrcCcValid && srcCc != pmtSrcCcNext)
                        throw new InvalidDataException(
                            $"PMT PID 0x{pmtPid:X4} 连续性计数器不连续：源记录 {count} CC={srcCc}（期望 {pmtSrcCcNext}），无法安全改写 PMT");
                    pmtSrcCcNext = (byte)((srcCc + 1) & 0x0F);
                    pmtSrcCcValid = true;
                    pmtSrcRecords++;

                    if (isPusi)
                    {
                        // ---- 新的一次 PMT 出现：校验首包与预扫模板一致，开始收集完整 section ----
                        if (pmtContLeft > 0)
                            throw new InvalidDataException(
                                $"PMT section 在源记录 {count} 处重新开始，但上一次 section 还差 {pmtContLeft} 个续包——无法安全改写 PMT");
                        int ptr = rec[payload];
                        int secStart = payload + 1 + ptr;
                        if (secStart + 3 > Pkt)
                            throw new InvalidDataException($"PMT 首包（源记录 {count}）pointer_field={ptr} 越过记录末尾，无法安全改写 PMT");
                        if (rec[secStart] != 0x02)
                            throw new InvalidDataException(
                                $"PMT 首包（源记录 {count}）的 section 起点 table_id=0x{rec[secStart]:X2}（期望 0x02），无法安全改写 PMT");
                        int secLen = ((rec[secStart + 1] & 0x0F) << 8) | rec[secStart + 2];
                        int total = 3 + secLen;
                        if (total < 12)
                            throw new InvalidDataException($"PMT section_length={secLen} 非法（源记录 {count}），无法安全改写 PMT");
                        if (total != plan.Source.Length)
                            throw new InvalidDataException(
                                $"PMT section 在 clip 中途变化：section_length={secLen}（预扫模板 {plan.Source.Length - 3}）——"
                                + "暂不支持，拒绝静默输出坏盘");
                        int firstAvail = Pkt - secStart;
                        int prefixLen = Math.Min(total, firstAvail);
                        int cmpLen = Math.Min(prefixLen, plan.FirstPrefix.Length);
                        if (!plan.FirstPrefix.AsSpan(0, cmpLen).SequenceEqual(rec.AsSpan(secStart, cmpLen)))
                            throw new InvalidDataException(
                                $"PMT 内容在 clip 中途变化（源记录 {count} 的首包与预扫模板不一致）——暂不支持，拒绝静默输出坏盘");
                        pmtSrcN = total <= firstAvail ? 1 : 1 + (total - firstAvail + 183) / 184;
                        pmtContLeft = pmtSrcN - 1;
                        pmtCollect = new byte[total];
                        pmtCollectTotal = total;
                        pmtCollectHave = prefixLen;
                        Array.Copy(rec, secStart, pmtCollect, 0, prefixLen);
                        pmtSectionsParsed++;
                        if (plan.Changed) pmtSectionsChanged++;

                        byte ccOut = pmtOutCcValid ? pmtOutCcNext : srcCc;
                        WriteRecord(fo, outRec, outAts, plan.Packet(0, ccOut));
                        pmtOutCcNext = (byte)((ccOut + 1) & 0x0F);
                        pmtOutCcValid = true;
                        pmtWritten = 1;
                        pmtOutRecords++;
                        if (pmtSrcN == 1) FinishPmtOccurrence();
                        continue;
                    }

                    // ---- 续包：按源位置写下一个改写后的包；多余源续包丢弃 ----
                    if (pmtContLeft <= 0)
                        throw new InvalidDataException(
                            $"源记录 {count} 出现孤立的 PMT 续包（不跟随在 PMT 首包之后），无法安全改写 PMT");
                    int nBytes = Math.Min(pmtCollectTotal - pmtCollectHave, Pkt - payload);
                    Array.Copy(rec, payload, pmtCollect, pmtCollectHave, nBytes);
                    pmtCollectHave += nBytes;
                    pmtContLeft--;
                    if (pmtWritten < plan.NewPackets)
                    {
                        WriteRecord(fo, outRec, outAts, plan.Packet(pmtWritten, pmtOutCcNext));
                        pmtOutCcNext = (byte)((pmtOutCcNext + 1) & 0x0F);
                        pmtWritten++;
                        pmtOutRecords++;
                    }
                    if (pmtContLeft == 0) FinishPmtOccurrence();
                    continue;
                }

                outRec[0] = (byte)((low >> 24) & 0x3F);
                outRec[1] = (byte)((low >> 16) & 0xFF);
                outRec[2] = (byte)((low >> 8) & 0xFF);
                outRec[3] = (byte)(low & 0xFF);
                Array.Copy(rec, 4, outRec, 4, 188);
                fo.Write(outRec, 0, Pkt);
            }

            // 新增/删除流却一次 PMT 都没解析到：绝不能当成成功（源里的 PMT PID 可能不是调用方传的那个）
            if (pmtMustChange && pmtSectionsParsed == 0)
                throw new InvalidDataException(
                    $"源 clip 里没有找到 PMT PID 0x{pmtPid:X4}（已扫描 {count:N0} 条记录）："
                    + "无法同步修改 PMT，拒绝静默输出坏盘（请从 CLPI 的 ProgramInfo 读取正确的 PMT PID）");

            result.PmtSectionsParsed = pmtSectionsParsed;
            result.PmtRewrites = pmtSectionsChanged;
            result.SourcePmtRecords = pmtSrcRecords;
            result.OutPmtRecords = pmtOutRecords;
            result.PmtPacketDelta = pmtPacketDelta;
            result.PmtDeclaredPids = pmtDeclared.OrderBy(x => x).ToList();

            // ---- 收尾：排空 pending 队列 ----
            // 缺陷：源数据读完后主循环直接退出，队列里最后一段（本盘实测 2,220 包 / 约 0.6 s 音轨）
            // 从未写出就关闭文件，导致每条新音轨尾部缺一截。这里按入队顺序补写到文件尾：
            //   * ATS 从 outCursor 继续按现有包间隔估计 interval 单调递增（不回退）；
            //   * CC 在 Packetize 入队时已分配，补写只搬包、不改包内容；
            //   * PES PTS 超出剪辑出点（源视频最后 PES PTS + 一帧时长）的尾部数据按“不超出 clip 结束时间”
            //     截断并计数；已经写出半条的 PES 必须补完，避免末尾留下半条 PES。
            long timelineEndPts = 0;
            foreach (var v in videoPts.Values)
            {
                if (v.Count < 3) continue;
                long span = v.Max - v.Min;
                long frameDur = (span + (v.Count - 1) / 2) / (v.Count - 1);   // 四舍五入到最近 tick
                if (frameDur < 750 || frameDur > 12000) continue;   // 90kHz tick：约 7.5～120 fps，超出视为不可信
                long end = v.Max + frameDur;
                if (end > timelineEndPts) timelineEndPts = end;
            }
            result.TimelineEndPts = timelineEndPts;

            long flushStep = interval > 0 ? interval : 385;
            long flushed = 0, dropped = 0, droppedFrames = 0, droppedSets = 0;
            long droppedFirstPts = -1, droppedLastPts = -1;
            bool truncate = false;
            long tailGroupPts = -1;   // 已写出半条、必须补完的 PES 的 PTS（同 AU 的核心/扩展 PES、同显示集的字幕段 PTS 相同）
            while (pending.Count > 0 && pendingGroups.Count > 0)
            {
                var g = pendingGroups.Dequeue();
                // 只有“整条 PES 都在出点之外”才允许截断；已写出半条的组（及与其同 PTS 的兄弟组）必须补完。
                if (!truncate && timelineEndPts > 0 && g.Pts > timelineEndPts && g.Left == g.Total
                    && g.Pts != tailGroupPts)
                    truncate = true;
                else if (!truncate && g.Left < g.Total)
                    tailGroupPts = g.Pts;
                for (int i = 0; i < g.Left; i++)
                {
                    var pkt = pending.Dequeue();
                    if (truncate)
                    {
                        dropped++;
                        continue;
                    }
                    outCursor += flushStep;
                    WriteRecord(fo, outRec, outCursor, pkt);
                    result.InsertedPackets++;
                    flushed++;
                }
                if (truncate)
                {
                    if (droppedFirstPts < 0 || g.Pts < droppedFirstPts) droppedFirstPts = g.Pts;
                    if (g.Pts > droppedLastPts) droppedLastPts = g.Pts;
                    droppedFrames += g.AudioFrames;
                    droppedSets += g.SubSegments;
                }
            }
            if (pending.Count > 0)   // 兜底：分组计数若异常，也绝不再丢队列里的包
            {
                while (pending.Count > 0)
                {
                    outCursor += flushStep;
                    WriteRecord(fo, outRec, outCursor, pending.Dequeue());
                    result.InsertedPackets++;
                    flushed++;
                }
            }
            result.FlushedAtEnd = flushed;
            result.DroppedAtEnd = dropped;
            result.InsertedAudioFrames -= (int)droppedFrames;
            result.InsertedSets -= (int)droppedSets;
            result.PendingAtEnd = pending.Count;

            // 其它“按时间触发”的缓冲（音轨帧 / 字幕 burst）在 EOF 后若还有时间轴内数据没入队，
            // 说明 LeadTicks 前瞻窗口不够——这里只报告（正常情况下应为 0：出点前 1 s 的数据早已入队）。
            long lateFrames = 0, lateBursts = 0;
            if (timelineEndPts > 0)
            {
                foreach (var stx in states)
                {
                    if (stx.IsSub)
                    {
                        for (int bi = stx.BurstIdx; bi < stx.Bursts.Count; bi++)
                            if (stx.Bursts[bi].Pts <= timelineEndPts) lateBursts++;
                        continue;
                    }
                    long nextPts;
                    bool hasNext;
                    if (stx.Thd != null && stx.PairAc3 != null)
                    {
                        bool tLeft = stx.FrameIdx < stx.Thd.Frames.Count;
                        bool aLeft = stx.PairFrameIdx < stx.PairAc3.Frames.Count;
                        long tPts = stx.BasePts + stx.AudioDelayTicks + (long)stx.FrameIdx * stx.Step;
                        long aPts = stx.BasePts + stx.AudioDelayTicks + (long)stx.PairFrameIdx * stx.PairStep;
                        nextPts = tLeft && aLeft ? Math.Min(tPts, aPts) : aLeft ? aPts : tPts;
                        hasNext = tLeft || aLeft;
                    }
                    else
                    {
                        nextPts = stx.BasePts + stx.AudioDelayTicks + (long)stx.FrameIdx * stx.Step;
                        hasNext = stx.FrameIdx < stx.Frames.Count;
                    }
                    if (hasNext && nextPts <= timelineEndPts) lateFrames++;
                }
            }

            foreach (var st in states) { st.Fs?.Dispose(); st.Fs2?.Dispose(); }
            result.SourcePackets = count;
            result.Message += $"源 {count} 包，字幕 {result.InsertedSets} 段，音轨 {result.InsertedAudioFrames} 帧，"
                            + $"插入 {result.InsertedPackets} 包，删除 {result.RemovedPackets} 包，"
                            + $"PMT 改写 {pmtSectionsChanged}/{pmtSectionsParsed} 段"
                            + $"（记录 {pmtSrcRecords:N0}→{pmtOutRecords:N0}，Δ{result.PmtPacketDelta:+#;-#;0}），"
                            + $"强制偏移 {result.Clamped} 次"
                            + (flushed > 0 ? $"，末尾补写 {flushed} 包" : "")
                            + (dropped > 0
                                ? $"，出点 PTS {timelineEndPts} 以外丢弃 {dropped} 包"
                                  + $"（音轨 {droppedFrames} 帧 / 字幕 {droppedSets} 段，PTS {droppedFirstPts}～{droppedLastPts}）"
                                : "")
                            + (result.PendingAtEnd > 0 ? $"，末尾未及写入 {result.PendingAtEnd} 包（异常）" : "")
                            + (lateFrames > 0 || lateBursts > 0
                                ? $"；⚠ 末尾仍有时间轴内未入队数据：音轨 {lateFrames} 帧 / 字幕 {lateBursts} 段"
                                : "");
        }
                if (Environment.GetEnvironmentVariable("BDTOOL_DEBUG") == "1")
                {
                    Console.Error.WriteLine($"[DBG {Path.GetFileName(dstPath)}] 结束：未插入 {string.Join(",", states.Where(x => x.IsSub).Select(x => x.Bursts.Count - x.BurstIdx))}$");
                    foreach (var stz in states) if (stz.IsSub)
                        for (int bi = stz.BurstIdx; bi < stz.Bursts.Count && bi < stz.BurstIdx + 5; bi++)
                            Console.Error.WriteLine($"[DBG] 未插入 Due={stz.Bursts[bi].Due}$");
                }
                long droppedBursts = 0;
                foreach (var stx in states) if (stx.IsSub) droppedBursts += stx.Bursts.Count - stx.BurstIdx;
                if (droppedBursts > 0) result.Message += $"；未插入字幕段 {droppedBursts}";
                return result;
    }

    /// <summary>预扫出来的 PMT 改写计划（源 section / 新 section / 重新切好的包）。</summary>
    private sealed class PmtPlan
    {
        public PmtSection Source = new();
        /// <summary>源 PMT 首包里可见的 section 前缀（每次出现时用于快速校验内容未变）。</summary>
        public byte[] FirstPrefix = Array.Empty<byte>();
        public byte[] NewSection = Array.Empty<byte>();
        /// <summary>重新切好的 188 字节 TS 包（CC 占位 0，写时按实际 CC 重写）。</summary>
        public List<byte[]> Packets = new();
        public int SourcePackets;
        public int NewPackets;
        public bool Changed;
        public int RemovedEntries, AddedEntries;

        /// <summary>取第 index 个包并按 cc 写入连续性计数器。</summary>
        public byte[] Packet(int index, byte cc)
        {
            var pkt = (byte[])Packets[index].Clone();
            pkt[3] = (byte)(0x10 | (cc & 0x0F));
            return pkt;
        }
    }

    /// <summary>预扫上限：PMT 正常在文件开头 1 秒内出现；超过 384MB 还没找齐就按“PMT 不可用”中止。</summary>
    private const long PmtPreScanRecordLimit = 2_000_000;

    /// <summary>
    /// 预扫源文件，收集**第一个完整的 PMT section**（跨包 / 续包与其他流交织都支持），
    /// 并一次性算出改写后的 section 与重新切包结果。
    /// 找不到 / 结构非法 / section 残缺时抛 <see cref="InvalidDataException"/>（调用方据此中止，不产出坏盘）。
    /// </summary>
    private static PmtPlan PreScanPmt(string srcPath, ushort pmtPid,
                                      List<(ushort Pid, byte Type, byte[]? EsInfo)> adds,
                                      HashSet<ushort> remove)
    {
        var plan = new PmtPlan();
        byte[] section = Array.Empty<byte>();
        int total = -1, have = 0, firstAvail = 0;
        bool collecting = false;
        byte expectCc = 0;
        bool ccValid = false;
        long scanned = 0;

        using var fs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var rec = new byte[Pkt];
        while (true)
        {
            if (ReadFull(fs, rec, Pkt) < Pkt) break;
            scanned++;
            int pid = TsPid(rec);
            if (pid != pmtPid)
            {
                if (scanned > PmtPreScanRecordLimit) break;
                continue;
            }
            int afc = (rec[7] >> 4) & 0x03;
            int payload = afc == 0x03 ? 9 + rec[8] : afc == 0x01 ? 8 : -1;
            byte cc = (byte)(rec[7] & 0x0F);
            bool pusi = (rec[5] & 0x40) != 0;

            if (pusi)
            {
                if (payload < 0 || payload + 1 >= Pkt)
                    throw new InvalidDataException($"源 PMT 首包（记录 {scanned}）没有有效负载，无法解析 PMT");
                if (ccValid && cc != expectCc)
                    throw new InvalidDataException(
                        $"PMT PID 0x{pmtPid:X4} 连续性计数器不连续：记录 {scanned} CC={cc}（期望 {expectCc}），源结构异常");
                int ptr = rec[payload];
                int secStart = payload + 1 + ptr;
                if (secStart + 3 > Pkt || rec[secStart] != 0x02)
                    throw new InvalidDataException($"源记录 {scanned} 的 PMT 首包里找不到 table_id=0x02 的 section 起点");
                int secLen = ((rec[secStart + 1] & 0x0F) << 8) | rec[secStart + 2];
                total = 3 + secLen;
                if (total < 12)
                    throw new InvalidDataException($"源 PMT section_length={secLen} 非法（记录 {scanned}）");
                section = new byte[total];
                firstAvail = Pkt - secStart;
                have = Math.Min(total, firstAvail);
                Array.Copy(rec, secStart, section, 0, have);
                plan.FirstPrefix = section.AsSpan(0, have).ToArray();
                collecting = true;
                expectCc = (byte)((cc + 1) & 0x0F);
                ccValid = true;
            }
            else
            {
                if (!collecting)
                {
                    // 出现在第一个完整 section 之前的孤立续包：只校验 CC，继续找首包
                    if (ccValid && cc != expectCc)
                        throw new InvalidDataException(
                            $"PMT PID 0x{pmtPid:X4} 连续性计数器不连续：记录 {scanned} CC={cc}（期望 {expectCc}），源结构异常");
                    expectCc = (byte)((cc + 1) & 0x0F);
                    ccValid = true;
                    if (scanned > PmtPreScanRecordLimit) break;
                    continue;
                }
                if (payload < 0)
                    throw new InvalidDataException($"源记录 {scanned} 的 PMT 续包没有负载");
                if (cc != expectCc)
                    throw new InvalidDataException(
                        $"PMT 续包连续性计数器不连续：源记录 {scanned} CC={cc}（期望 {expectCc}），源结构异常");
                expectCc = (byte)((cc + 1) & 0x0F);
                int n = Math.Min(total - have, Pkt - payload);
                Array.Copy(rec, payload, section, have, n);
                have += n;
            }

            if (scanned > PmtPreScanRecordLimit) break;
            if (collecting && have >= total)
            {
                if (!PmtSection.TryParse(section, out var parsed, out var err))
                    throw new InvalidDataException($"源 PMT 解析失败（记录 {scanned}）：{err}；无法安全改写 PMT");
                plan.Source = parsed!;
                plan.SourcePackets = total <= firstAvail ? 1 : 1 + (total - firstAvail + 183) / 184;
                plan.NewSection = parsed!.Build(adds, remove, out plan.RemovedEntries, out plan.AddedEntries);
                plan.Changed = plan.RemovedEntries > 0 || plan.AddedEntries > 0;
                plan.Packets = PmtSection.Packetize(plan.NewSection, pmtPid, 0, out _);
                plan.NewPackets = plan.Packets.Count;
                return plan;
            }
        }

        long limitBytes = Math.Min(scanned, PmtPreScanRecordLimit) * Pkt;
        throw new InvalidDataException(
            $"在前 {limitBytes / 1024 / 1024} MB（{Math.Min(scanned, PmtPreScanRecordLimit):N0} 条记录）里"
            + $"没有找到完整的 PMT（PID 0x{pmtPid:X4}）：无法同步修改 PMT，拒绝静默输出坏盘"
            + "（请从 CLPI 的 ProgramInfo 读取正确的 PMT PID）");
    }

    private static int ReadFull(Stream s, byte[] buf, int size)
    {
        int total = 0;
        while (total < size)
        {
            int n = s.Read(buf, total, size - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static void WriteRecord(Stream fo, byte[] buf, long ats, byte[] ts)
    {
        long low = ats & (WrapTick - 1);
        buf[0] = (byte)((low >> 24) & 0x3F);
        buf[1] = (byte)((low >> 16) & 0xFF);
        buf[2] = (byte)((low >> 8) & 0xFF);
        buf[3] = (byte)(low & 0xFF);
        Array.Copy(ts, 0, buf, 4, 188);
        fo.Write(buf, 0, Pkt);
    }

    private static int TsPid(byte[] rec) => ((rec[5] & 0x1F) << 8) | rec[6];

    /// <summary>
    /// PGS 段的 DTS 提前量（90 kHz）：<b>5832</b> tick = 0.0648 s。
    /// <para>
    /// 这是零售盘 PGS PES 头的实测值，也是 tsMuxeR 的常量：
    /// <c>pgsStreamReader.cpp renderTextShow()</c> 的注释 “pts=x, dts = x-0.0648 (I get constant value
    /// from real PGS track as example)”，代码里 PRESENTATION_DTS_DELTA = 平面初始化时间 + 窗口传输时间。
    /// 实测（6 张零售盘/6 个不同来源的 PGS 流，见 docs/compat-survey.md / docs/pgs-rules.md）：
    ///   · PCS/WDS/ODS 三个“显示/解码段”写 PTS+DTS，DTS 比 PTS 早一个解码提前量（典型 5832；对象很小时
    ///     可小到几百 tick，这是按对象像素数算出的窗口传输时间，与本常量同源）；
    ///   · PDS（调色板）与 END 只写 PTS（零售盘 PES flags2=0x80、header_data_length=5，没有 DTS 字段）。
    /// 我们的输入是 SUP（SubtitleEdit 写 DTS=0、sub2sup 写 DTS=PTS、tsMuxeR 抽取的零售 SUP 写真实解码时间），
    /// 所以：SUP 自带真实 DTS（0 &lt; Dts &lt; Pts）时原样保留；否则 PCS/WDS/ODS 用 PTS-5832；PDS/END 不写 DTS。
    /// </para>
    /// </summary>
    private const long PgsDecodeLead = 5832;

    /// <summary>一个 PGS 段必须完整装进一个 PES，绝不拆分。</summary>
    private static IEnumerable<byte[]> BuildPgsPes(PgsSegment seg, long delay)
    {
        var payload = seg.Bytes;
        long pts = seg.Pts + delay;
        // 零售盘语义：DTS 是“解码时间”，只在 PCS(0x16)/WDS(0x17)/ODS(0x15) 上出现；
        // PDS(0x14)/END(0x80) 的 PES 头只有 PTS（flags2=0x80、header_data_length=5）。
        long dts = ResolvePgsDts(seg, delay, pts);
        bool withDts = dts >= 0;
        int hdr = withDts ? 10 : 5;
        var pes = new byte[9 + hdr + payload.Length];
        int pesLen = 3 + hdr + payload.Length;
        if (pesLen > 0xFFFF) pesLen = 0;      // 超过 65535 用无界长度

        pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = 0xBD;
        pes[4] = (byte)(pesLen >> 8);
        pes[5] = (byte)(pesLen & 0xFF);
        pes[6] = 0x84;
        pes[7] = (byte)(withDts ? 0xC0 : 0x80);
        pes[8] = (byte)hdr;
        int b = 9;
        // PTS 标记：有 DTS 时用 '0011'（0x31），只有 PTS 时用 '0010'（0x21）——与零售盘 PES 头一致。
        int ptsMarker = withDts ? 0x31 : 0x21;
        int ptsBits = ptsMarker | (int)(((pts >> 30) & 0x07) << 1) | 0x01;
        pes[b++] = (byte)ptsBits;
        pes[b++] = (byte)((pts >> 22) & 0xFF);
        pes[b++] = (byte)((((pts >> 15) & 0x7F) << 1) | 0x01);
        pes[b++] = (byte)((pts >> 7) & 0xFF);
        pes[b++] = (byte)(((pts & 0x7F) << 1) | 0x01);
        if (withDts)
        {
            pes[b++] = (byte)(0x11 | (((dts >> 30) & 0x07) << 1) | 0x01);
            pes[b++] = (byte)((dts >> 22) & 0xFF);
            pes[b++] = (byte)((((dts >> 15) & 0x7F) << 1) | 0x01);
            pes[b++] = (byte)((dts >> 7) & 0xFF);
            pes[b] = (byte)(((dts & 0x7F) << 1) | 0x01);
        }
        Array.Copy(payload, 0, pes, 9 + hdr, payload.Length);
        return new[] { pes };
    }

    /// <summary>
    /// 计算 PGS 段写进 PES 头的 DTS；返回 -1 表示该段不写 DTS（零售盘 PDS/END 的做法）。
    /// <para>
    /// 输入 SUP 的三种来源（见 <see cref="PgsSegment.Dts"/>）：
    ///   · SubtitleEdit：DTS=0（该段没有单独 DTS）；
    ///   · sub2sup：DTS=PTS（= 显示时间，不是真正的解码提前量）；
    ///   · tsMuxeR 从零售 m2ts 抽出：DTS = 原盘解码时间（真实提前量）。
    /// 只有第三种（0 &lt; Dts &lt; Pts）原样保留（随 delay 一起平移）；其余按零售规则合成。
    /// </para>
    /// </summary>
    private static long ResolvePgsDts(PgsSegment seg, long delay, long pts)
    {
        if (seg.Dts > 0 && seg.Dts < seg.Pts)
        {
            long src = seg.Dts + delay;
            if (src < pts) return src;
        }
        if (seg.Type is 0x14 or 0x80) return -1;          // PDS / END：零售盘只写 PTS
        return pts > PgsDecodeLead ? pts - PgsDecodeLead : 0;
    }

    /// <summary>
    /// 把一段音频数据封成 PES 并入队。蓝光 PES_packet_length 只有 16 位，单 PES 载荷上限 65524 字节，
    /// 超过时拆成多个 PES（同一 PTS，播放器按帧内数据自然拼接）。
    /// </summary>
    private static void EnqueueAudioPes(Queue<byte[]> pending, Queue<PendingGroup> groups, byte[] data, int offset, int count,
                                        long pts, byte extByte, byte flags1, ushort pid, ref byte cc, int audioFrames = 0)
    {
        const int MaxPayload = 65524;
        int pos = offset;
        bool first = true;
        while (count > 0)
        {
            int n = Math.Min(count, MaxPayload);
            var chunk = new byte[n];
            Array.Copy(data, pos, chunk, 0, n);
            var pes = BuildAudioPes(chunk, pts, extByte, 0xFD, flags1);
            EnqueueGroup(pending, groups, pts, Packetize(pes, pid, ref cc), first ? audioFrames : 0, 0);
            first = false;
            pos += n;
            count -= n;
        }
    }

    /// <summary>把一组包（一个 PES / 一个字幕段）整体入队，并登记分组元数据供 EOF 排空时截断/计数。</summary>
    private static void EnqueueGroup(Queue<byte[]> pending, Queue<PendingGroup> groups, long pts,
                                     List<byte[]> packets, int audioFrames, int subSegments)
    {
        if (packets.Count == 0) return;
        foreach (var p in packets) pending.Enqueue(p);
        groups.Enqueue(new PendingGroup
        {
            Pts = pts, Left = packets.Count, Total = packets.Count,
            AudioFrames = audioFrames, SubSegments = subSegments,
        });
    }

    /// <summary>从一条 192 字节 m2ts 记录里读 PES 的 PTS（90kHz）；非 PES 起始包或无 PTS 返回 false。</summary>
    private static bool TryReadPesPts(byte[] rec, out long pts)
    {
        pts = 0;
        int afc = (rec[7] >> 4) & 0x03;
        int start = afc == 0x03 ? 9 + rec[8] : afc == 0x01 ? 8 : -1;
        if (start < 0 || start + 14 > Pkt) return false;
        if (rec[start] != 0 || rec[start + 1] != 0 || rec[start + 2] != 1) return false;
        if ((rec[start + 7] & 0x80) == 0) return false;   // 无 PTS
        pts = ((long)(rec[start + 9] & 0x0E) << 29)
            | ((long)rec[start + 10] << 22)
            | ((long)(rec[start + 11] & 0xFE) << 14)
            | ((long)rec[start + 12] << 7)
            | ((long)(rec[start + 13] & 0xFE) >> 1);
        return true;
    }

    /// <summary>
    /// TrueHD 轨在 PMT 里的 ES_info：
    ///   · 11 字节（默认，既有行为，逐字节保持）：
    ///       05 04 "AC-3"       —— registration_descriptor，Dolby 音频注册标识
    ///       81 03 06 48 0x0X   —— Dolby 私有描述符，末字节按实测：声道数 ≤ 2 用 05、否则用 0F
    ///   · 12 字节（Atmos；任务书给的另一张 UHD 零售盘实测形态）：
    ///       05 04 "AC-3" 81 04 08 48 0E 00
    /// 实测补充（本机素材，docs/compat-survey.md §A5）：
    ///   · UHD《魔女宅急便》两条 TrueHD（2ch / 5ch，无 Atmos 扩展）都是 11 字节，末字节 05 / 0F → 与我们的默认写法一致；
    ///   · 2D《名侦探柯南》5.1 TrueHD 是 12 字节 `05 04 "AC-3" 81 04 06 48 0E 00`（第 3 个数据字节 06，
    ///     不是任务书 Atmos 样本里的 08）——说明 12 字节形态并非 Atmos 独有、且中间字节的语义尚未完全破译，
    ///     所以默认保持 11 字节，只有显式 THD_ATMOS=1/auto 时才写 12 字节（见 TrackSpec.ThdAtmosMode）。
    /// </summary>
    private static byte[] BuildTrueHdEsInfo(int channels, bool atmos)
    {
        if (atmos)
        {
            return new byte[]
            {
                0x05, 0x04, 0x41, 0x43, 0x2D, 0x33,   // registration_descriptor "AC-3"
                0x81, 0x04, 0x08, 0x48, 0x0E, 0x00,   // Atmos 盘实测形态
            };
        }
        return new byte[]
        {
            0x05, 0x04, 0x41, 0x43, 0x2D, 0x33,   // registration_descriptor "AC-3"
            0x81, 0x03, 0x06, 0x48,               // Dolby 私有描述符（tag 0x81，长度 3）
            channels <= 2 ? (byte)0x05 : (byte)0x0F,
        };
    }

    /// <summary>
    /// TrueHD 的 ES_info 形态：0 = 默认 11 字节；1 = 强制 12 字节；2 = 自动（substream 数 4 → Atmos）。
    /// tsMuxer mlpStreamReader.cpp getStreamInfo(): <c>if (m_substreams == 4) str &lt;&lt; " + ATMOS"</c>，
    /// m_substreams 就是 TrueHD major sync 里的 4 bit 字段（mlpCodec.cpp decodeFrame）。
    /// </summary>
    private static bool ResolveThdAtmos(int mode, int substreams) => mode switch
    {
        1 => true,
        2 => substreams == 4,
        _ => false,
    };

    private static byte[] BuildAudioPes(byte[] frame, long pts, byte extByte, byte streamId, byte flags1 = 0x80,
                                        byte extPrefix = 0x0F)
    {
        bool withExt = streamId == 0xFD;
        int hdrBytes = withExt ? 8 : 5;
        var pes = new byte[9 + hdrBytes + frame.Length];
        int pesLen = 3 + hdrBytes + frame.Length;

        pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = streamId;
        pes[4] = (byte)(pesLen >> 8); pes[5] = (byte)(pesLen & 0xFF);
        pes[6] = flags1;
        pes[7] = withExt ? (byte)0x81 : (byte)0x80;
        pes[8] = (byte)hdrBytes;

        int b = 9;
        pes[b++] = (byte)(0x20 | (((pts >> 30) & 0x07) << 1) | 0x01);
        pes[b++] = (byte)((pts >> 22) & 0xFF);
        pes[b++] = (byte)((((pts >> 15) & 0x7F) << 1) | 0x01);
        pes[b++] = (byte)((pts >> 7) & 0xFF);
        pes[b++] = (byte)(((pts & 0x7F) << 1) | 0x01);

        if (withExt)
        {
            pes[b++] = extPrefix;
            pes[b++] = 0x81;
            pes[b++] = extByte;
        }
        Array.Copy(frame, 0, pes, 9 + hdrBytes, frame.Length);
        return pes;
    }

    private static void WritePts(BinaryWriter w, long pts, int marker)
    {
        w.Write((byte)((marker << 4) | (((pts >> 30) & 0x07) << 1) | 0x01));
        w.Write((byte)((pts >> 22) & 0xFF));
        w.Write((byte)((((pts >> 15) & 0x7F) << 1) | 0x01));
        w.Write((byte)((pts >> 7) & 0xFF));
        w.Write((byte)(((pts & 0x7F) << 1) | 0x01));
    }

    private static List<byte[]> Packetize(byte[] pes, ushort pid, ref byte cc)
    {
        var list = new List<byte[]>();
        int pos = 0;
        bool first = true;
        while (pos < pes.Length)
        {
            var pkt = new byte[188];
            pkt[0] = 0x47;
            pkt[1] = (byte)((first ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            pkt[2] = (byte)(pid & 0xFF);

            int remain = pes.Length - pos;
            if (remain >= 184)
            {
                pkt[3] = (byte)(0x10 | (cc & 0x0F));
                Array.Copy(pes, pos, pkt, 4, 184);
                pos += 184;
            }
            else
            {
                pkt[3] = (byte)(0x30 | (cc & 0x0F));
                int afLen = 183 - remain;
                pkt[4] = (byte)afLen;
                for (int i = 1; i <= afLen; i++) pkt[4 + i] = (byte)(i == 1 ? 0x00 : 0xFF);
                Array.Copy(pes, pos, pkt, 5 + afLen, remain);
                pos += remain;
            }
            cc = (byte)((cc + 1) & 0x0F);
            list.Add(pkt);
            first = false;
        }
        return list;
    }

}
