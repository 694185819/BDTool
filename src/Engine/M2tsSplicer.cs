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
}

/// <summary>
/// 在 TS 包层面编辑 m2ts：可同时插入多条 PGS 字幕与多条音轨、删除任意流。
/// 视频与既有音频的字节完全不动；PMT 同步改写；时间轴不做整体偏移。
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
        public int PmtRewrites;
        public long SourcePackets;
        public long RemovedPackets;
        public long Clamped;
        /// <summary>时间轴结束时还没写出去的待插入包数（多发生在尾部，属于预期丢弃）。</summary>
        public long PendingAtEnd;
        public string Message = "";
    }

    private sealed class TrackState
    {
        public TrackSpec Spec = new();
        public byte Cc;
        public bool IsSub;

        // 字幕
        public List<(long Due, List<byte[]> Packets)> Bursts = new();
        public int BurstIdx;

        // 音轨
        public List<(long Offset, int Size)> Frames = new();
        public int FrameIdx;
        public long Step;
        public long BasePts;
        public long AudioDelayTicks;
        public int SamplesPerPes = 1;
        public byte ExtByte = 0x71;
        public byte CodingType = 0x81;
        public byte StreamId = 0xFD;
        public FileStream? Fs;
        /// <summary>DTS-HD 轨：按 AU 封装（核心 0x71 / 扩展 0x72 两个 PES）。</summary>
        public DtsFile? Dts;
        /// <summary>TrueHD/MLP 轨：每帧一个 PES（零售蓝光实测封装）。</summary>
        public TrueHdFile? Thd;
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

    public static Result Splice(string srcPath, string dstPath, ushort pmtPid,
                                HashSet<ushort> remove, List<TrackSpec> tracks, long audioBasePts)
    {
        remove ??= new HashSet<ushort>();
        var result = new Result();
        var states = new List<TrackState>();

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
                    var pkts = new List<byte[]>();
                    foreach (var pes in BuildPgsPes(s, delay + audioBasePts))
                        pkts.AddRange(Packetize(pes, t.Pid, ref st.Cc));
                    st.Bursts.Add(((s.Pts + delay + audioBasePts) * PtcToAts, pkts));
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
                    st.PmtEsInfo = BuildTrueHdEsInfo(h.Channels);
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
                    st.PmtEsInfo = BuildTrueHdEsInfo(h.Channels);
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
                        // 普通 DTS 核心流：封装方式保持原样（每 PES 2 帧，stream_id 0xBD）
                        st.SamplesPerPes = 2;
                        st.StreamId = 0xBD;
                        result.Message += $"DTS {t.Pid:X4}: {d.Frames.Count} 帧; ";
                    }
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
        long srcLen = new FileInfo(srcPath).Length;

        using (var fi = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        using (var fo = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            var rec = new byte[Pkt];
            var outRec = new byte[Pkt];
            long ext = -1, interval = 385, outCursor = -1, count = 0;

            while (true)
            {
                if (ReadFull(fi, rec, Pkt) < Pkt) break;
                count++;


                long raw = ((long)(rec[0] & 0x3F) << 24) | ((long)rec[1] << 16) | ((long)rec[2] << 8) | rec[3];
                if (ext < 0)
                {
                    if (Environment.GetEnvironmentVariable("BDTOOL_DEBUG") == "1")
                    {
                        Console.Error.WriteLine($"[DBG {Path.GetFileName(dstPath)}] 首包ATS={raw} basePts={audioBasePts}");
                        foreach (var stz in states)
                            if (stz.IsSub && stz.Bursts.Count > 0)
                                Console.Error.WriteLine($"[DBG {Path.GetFileName(dstPath)}] 字幕 {stz.Bursts.Count} 段 Due 首={stz.Bursts[0].Due} 末={stz.Bursts[^1].Due} Lead={LeadTicks}");
                    }
                    ext = raw; outCursor = raw;

                }
                else
                {
                    long diff = raw - (ext & (WrapTick - 1));
                    if (diff < -(WrapTick / 2)) diff += WrapTick;
                    else if (diff > WrapTick / 2) diff -= WrapTick;
                    ext += diff;
                    if (diff > 50 && diff < 20000) interval = (interval * 15 + diff) / 16;
                }

                if (remove.Count > 0 && remove.Contains((ushort)TsPid(rec)))
                {
                    result.RemovedPackets++;
                    continue;
                }

                // 各轨到期数据入队
                foreach (var st in states)
                {
                    if (st.IsSub)
                    {
                        while (st.BurstIdx < st.Bursts.Count && st.Bursts[st.BurstIdx].Due - LeadTicks <= ext)
                        {
                            foreach (var q in st.Bursts[st.BurstIdx].Packets) pending.Enqueue(q);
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
                            if (pts * PtcToAts - LeadTicks > ext) break;

                            var au = d.Aus[st.FrameIdx];
                            var auBuf = new byte[au.Size];
                            st.Fs.Seek(au.Offset, SeekOrigin.Begin);
                            if (ReadFull(st.Fs, auBuf, au.Size) < au.Size) break;

                            if (au.CoreSize > 0)
                                EnqueueAudioPes(pending, auBuf, 0, au.CoreSize, pts, 0x71, 0x84, st.Spec.Pid, ref st.Cc);
                            if (au.Size > au.CoreSize)
                                EnqueueAudioPes(pending, auBuf, au.CoreSize, au.Size - au.CoreSize, pts, 0x72, 0x84, st.Spec.Pid, ref st.Cc);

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
                            bool thdDue = thdLeft && thdPts * PtcToAts - LeadTicks <= ext;
                            bool ac3Due = ac3Left && ac3Pts * PtcToAts - LeadTicks <= ext;
                            if (!thdDue && !ac3Due) break;

                            if (thdDue && (!ac3Due || thdPts <= ac3Pts))
                            {
                                var fr = thd.Frames[st.FrameIdx];
                                if (fr.Size <= 0 || fr.Size > 65524) break;   // PES_packet_length 只有 16 位
                                var buf = new byte[fr.Size];
                                st.Fs.Seek(fr.Offset, SeekOrigin.Begin);
                                if (ReadFull(st.Fs, buf, fr.Size) < fr.Size) break;

                                var pes = BuildAudioPes(buf, thdPts, 0x72, 0xFD);
                                foreach (var q in Packetize(pes, st.Spec.Pid, ref st.Cc)) pending.Enqueue(q);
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
                                foreach (var q in Packetize(pes, st.Spec.Pid, ref st.Cc)) pending.Enqueue(q);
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
                            if (pts * PtcToAts - LeadTicks > ext) break;

                            var fr = thd.Frames[st.FrameIdx];
                            if (fr.Size <= 0 || fr.Size > 65524) break;   // PES_packet_length 只有 16 位
                            var buf = new byte[fr.Size];
                            st.Fs.Seek(fr.Offset, SeekOrigin.Begin);
                            if (ReadFull(st.Fs, buf, fr.Size) < fr.Size) break;

                            var pes = BuildAudioPes(buf, pts, st.ExtByte, st.StreamId);
                            foreach (var q in Packetize(pes, st.Spec.Pid, ref st.Cc)) pending.Enqueue(q);
                            st.FrameIdx++;
                            result.InsertedAudioFrames++;
                        }
                    }
                    else if (st.Fs != null)
                    {
                        while (st.FrameIdx < st.Frames.Count)
                        {
                            long pts = st.BasePts + st.AudioDelayTicks + st.FrameIdx * st.Step;
                            if (pts * PtcToAts - LeadTicks > ext) break;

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

                            var pes = BuildAudioPes(buf, pts, st.ExtByte, st.StreamId);
                            foreach (var q in Packetize(pes, st.Spec.Pid, ref st.Cc)) pending.Enqueue(q);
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
                    }
                }

                long outAts = ext;
                if (outAts <= outCursor) { outAts = outCursor + 1; result.Clamped++; }
                outCursor = outAts;
                long low = outAts & (WrapTick - 1);

                if (pmtPid != 0 && (rec[5] & 0x40) != 0 && TsPid(rec) == pmtPid)
                {
                    if (RewritePmt(rec, outRec, low, adds, pmtPid, remove))
                    {
                        result.PmtRewrites++;
                        fo.Write(outRec, 0, Pkt);
                        continue;
                    }
                }

                outRec[0] = (byte)((low >> 24) & 0x3F);
                outRec[1] = (byte)((low >> 16) & 0xFF);
                outRec[2] = (byte)((low >> 8) & 0xFF);
                outRec[3] = (byte)(low & 0xFF);
                Array.Copy(rec, 4, outRec, 4, 188);
                fo.Write(outRec, 0, Pkt);
            }

            foreach (var st in states) { st.Fs?.Dispose(); st.Fs2?.Dispose(); }
            result.SourcePackets = count;
            result.PendingAtEnd = pending.Count;
            result.Message += $"源 {count} 包，字幕 {result.InsertedSets} 段，音轨 {result.InsertedAudioFrames} 帧，"
                            + $"插入 {result.InsertedPackets} 包，删除 {result.RemovedPackets} 包，"
                            + $"PMT {result.PmtRewrites} 次，强制偏移 {result.Clamped} 次"
                            + (result.PendingAtEnd > 0 ? $"，末尾未及写入 {result.PendingAtEnd} 包（时间轴结束，预期丢弃）" : "");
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
                if (droppedBursts > 0) result.Message += $"；未插入字幕段 {droppedBursts}$";
                return result;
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

    /// <summary>一个 PGS 段必须完整装进一个 PES，绝不拆分。</summary>
    private static IEnumerable<byte[]> BuildPgsPes(PgsSegment seg, long delay)
    {
        var payload = seg.Bytes;
        var pes = new byte[19 + payload.Length];
        int pesLen = 3 + 10 + payload.Length;
        if (pesLen > 0xFFFF) pesLen = 0;      // 超过 65535 用无界长度

        pes[0] = 0x00; pes[1] = 0x00; pes[2] = 0x01; pes[3] = 0xBD;
        pes[4] = (byte)(pesLen >> 8);
        pes[5] = (byte)(pesLen & 0xFF);
        pes[6] = 0x84;
        pes[7] = 0xC0;
        pes[8] = 0x0A;
        long pts = seg.Pts + delay;
        int b = 9;
        pes[b++] = (byte)(0x31 | (((pts >> 30) & 0x07) << 1) | 0x01);
        pes[b++] = (byte)((pts >> 22) & 0xFF);
        pes[b++] = (byte)((((pts >> 15) & 0x7F) << 1) | 0x01);
        pes[b++] = (byte)((pts >> 7) & 0xFF);
        pes[b++] = (byte)(((pts & 0x7F) << 1) | 0x01);
        long dts = pts > 7508 ? pts - 7508 : 0;   // DTS 比 PTS 早 2 帧（播放器按 DTS 排解码队列）
        pes[b++] = (byte)(0x11 | (((dts >> 30) & 0x07) << 1) | 0x01);
        pes[b++] = (byte)((dts >> 22) & 0xFF);
        pes[b++] = (byte)((((dts >> 15) & 0x7F) << 1) | 0x01);
        pes[b++] = (byte)((dts >> 7) & 0xFF);
        pes[b] = (byte)(((dts & 0x7F) << 1) | 0x01);
        Array.Copy(payload, 0, pes, 19, payload.Length);
        return new[] { pes };
    }
    /// <summary>
    /// 把一段音频数据封成 PES 并入队。蓝光 PES_packet_length 只有 16 位，单 PES 载荷上限 65524 字节，
    /// 超过时拆成多个 PES（同一 PTS，播放器按帧内数据自然拼接）。
    /// </summary>
    private static void EnqueueAudioPes(Queue<byte[]> pending, byte[] data, int offset, int count,
                                        long pts, byte extByte, byte flags1, ushort pid, ref byte cc)
    {
        const int MaxPayload = 65524;
        int pos = offset;
        while (count > 0)
        {
            int n = Math.Min(count, MaxPayload);
            var chunk = new byte[n];
            Array.Copy(data, pos, chunk, 0, n);
            var pes = BuildAudioPes(chunk, pts, extByte, 0xFD, flags1);
            foreach (var q in Packetize(pes, pid, ref cc)) pending.Enqueue(q);
            pos += n;
            count -= n;
        }
    }

    /// <summary>
    /// TrueHD 轨在 PMT 里的 ES_info（零售盘实测 11 字节）：
    ///   05 04 "AC-3"       —— registration_descriptor，Dolby 音频注册标识
    ///   81 03 06 48 0x0X   —— Dolby 私有描述符，末字节实测两例：立体声 0x1100 = 05，5.0 的 0x1101 = 0F
    /// 该私有描述符的语义没有公开文档，这里按“声道数 ≤ 2 用 05、否则用 0F”复刻实测样本。
    /// </summary>
    private static byte[] BuildTrueHdEsInfo(int channels)
    {
        return new byte[]
        {
            0x05, 0x04, 0x41, 0x43, 0x2D, 0x33,   // registration_descriptor "AC-3"
            0x81, 0x03, 0x06, 0x48,               // Dolby 私有描述符（tag 0x81，长度 3）
            channels <= 2 ? (byte)0x05 : (byte)0x0F,
        };
    }

    private static byte[] BuildAudioPes(byte[] frame, long pts, byte extByte, byte streamId, byte flags1 = 0x80)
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
            pes[b++] = 0x0F;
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

    private static bool RewritePmt(byte[] rec, byte[] outRec, long ats, List<(ushort Pid, byte Type, byte[]? EsInfo)> adds,
                                   ushort pmtPid, HashSet<ushort> remove)
    {
        if ((rec[5] & 0x40) == 0) return false;

        int afc = (rec[7] >> 4) & 0x03;
        int payload = afc == 0x03 ? 9 + rec[8] : afc == 0x01 ? 8 : -1;
        if (payload < 0 || payload + 4 > 192 || payload >= 192) return false;

        int ptr = rec[payload];
        int secStart = payload + 1 + ptr;
        if (secStart + 12 > 192 || rec[secStart] != 0x02) return false;

        int secLen = ((rec[secStart + 1] & 0x0F) << 8) | rec[secStart + 2];
        int secEnd = secStart + 3 + secLen;
        if (secEnd > 192) return false;

        int bodyStart = secStart + 3;
        int bodyEnd = secEnd - 4;

        int progInfoLen = ((rec[secStart + 10] & 0x0F) << 8) | rec[secStart + 11];
        int esStart = secStart + 12 + progInfoLen;

        int pcrPid = ((rec[secStart + 8] & 0x1F) << 8) | rec[secStart + 9];
        if (remove.Contains((ushort)pcrPid))
            throw new InvalidDataException($"拒绝删除 PCR PID 0x{pcrPid:X4}");

        var kept = new List<byte[]>();
        var keptPids = new HashSet<ushort>();
        int anyRemoved = 0;
        int p = esStart;
        while (p + 5 <= bodyEnd)
        {
            int esPid = ((rec[p + 1] & 0x1F) << 8) | rec[p + 2];
            int esInfo = ((rec[p + 3] & 0x0F) << 8) | rec[p + 4];
            int total = 5 + esInfo;
            if (p + total > bodyEnd) break;
            if (remove.Contains((ushort)esPid)) anyRemoved++;
            else
            {
                var buf = new byte[total];
                Array.Copy(rec, p, buf, 0, total);
                kept.Add(buf);
                keptPids.Add((ushort)esPid);
            }
            p += total;
        }

        bool anyAdded = false;
        foreach (var add in adds)
        {
            if (add.Pid == 0 || keptPids.Contains(add.Pid)) continue;
            var info = add.EsInfo;
            if (info is { Length: > 0 })
            {
                // TrueHD 的 0x83 条目按零售盘同样带 ES_info（旧分支保持 ES_info_length=0 不变）
                var entry = new byte[5 + info.Length];
                entry[0] = add.Type;
                entry[1] = (byte)(0xE0 | ((add.Pid >> 8) & 0x1F));
                entry[2] = (byte)(add.Pid & 0xFF);
                entry[3] = (byte)(0xF0 | ((info.Length >> 8) & 0x0F));
                entry[4] = (byte)(info.Length & 0xFF);
                Array.Copy(info, 0, entry, 5, info.Length);
                kept.Add(entry);
            }
            else
            {
                kept.Add(new byte[]
                {
                    add.Type,
                    (byte)(0xE0 | ((add.Pid >> 8) & 0x1F)),
                    (byte)(add.Pid & 0xFF),
                    0xF0, 0x00,
                });
            }
            anyAdded = true;
        }

        if (anyRemoved == 0 && !anyAdded) return false;

        var body = new List<byte>();
        for (int i = bodyStart; i < esStart; i++) body.Add(rec[i]);
        foreach (var e in kept) body.AddRange(e);

        int newSecLen = body.Count + 4;
        var section = new List<byte>(newSecLen + 3)
        {
            0x02,
            (byte)(0xB0 | ((newSecLen >> 8) & 0x0F)),
            (byte)(newSecLen & 0xFF),
        };
        section.AddRange(body);

        uint crc = Crc32Mpeg(section.ToArray());
        section.Add((byte)(crc >> 24));
        section.Add((byte)(crc >> 16));
        section.Add((byte)(crc >> 8));
        section.Add((byte)crc);

        if (1 + section.Count > 184) return false;

        long low = ats & (WrapTick - 1);
        outRec[0] = (byte)((low >> 24) & 0x3F);
        outRec[1] = (byte)((low >> 16) & 0xFF);
        outRec[2] = (byte)((low >> 8) & 0xFF);
        outRec[3] = (byte)(low & 0xFF);

        for (int i = 4; i < 192; i++) outRec[i] = 0xFF;
        outRec[4] = 0x47;
        outRec[5] = (byte)(0x40 | ((pmtPid >> 8) & 0x1F));
        outRec[6] = (byte)(pmtPid & 0xFF);
        outRec[7] = (byte)(0x10 | (rec[7] & 0x0F));
        outRec[8] = 0x00;
        for (int i = 0; i < section.Count; i++) outRec[9 + i] = section[i];
        return true;
    }

    private static uint Crc32Mpeg(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }
}
