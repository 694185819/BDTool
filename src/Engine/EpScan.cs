using System.IO;

namespace BDTool.Engine;

/// <summary>扫描 m2ts，找出视频轨的关键帧位置（PTS + 包序号），并顺带采集 CLPI 需要的 AU 跨度与 PTS 范围。</summary>
public static class EpScan
{
    public sealed class Entry
    {
        public long Pts;          // 90kHz
        public long Spn;          // 源包序号（0 基）
        /// <summary>
        /// 该访问单元在 m2ts 里占用的源包跨度 × 192 字节（首包 → 本 PID 的最后一个包，含交织在中间的
        /// 其它流/空包）。CLPI 的 I_end_position_offset 按这个字节数分档（tsMuxer
        /// composeEP_map_for_one_stream_PID:918-960 的 m_frameLen；bdmvkit clip.py:19-21 用
        /// (下一入口点 SPN - 本入口点 SPN) × 192 同义）。0 表示未知。
        /// </summary>
        public long AuBytes;
    }

    /// <summary>一次扫描得到的 PTS 范围（90kHz）：首 PTS / 末 PTS / 末帧步长（末帧结束 = LastPts + Step）。</summary>
    public readonly record struct ClipPtsRange(long FirstPts, long LastPts, long Step)
    {
        /// <summary>未知范围（例如手工构造的 Entry 列表）：SequenceInfo 不更新。</summary>
        public static ClipPtsRange Unknown => new(-1, -1, 0);

        /// <summary>是否足以更新 SequenceInfo 的 presentation_start_time / presentation_end_time。</summary>
        public bool IsKnown => FirstPts >= 0 && LastPts > FirstPts && Step > 0;
    }

    /// <summary>一次扫描的完整结果：逐 PID 的入口点 + 整段 PTS 范围 + 总包数。</summary>
    public sealed class ClipScan
    {
        public Dictionary<ushort, List<Entry>> Entries { get; init; } = new();
        public ClipPtsRange Range { get; init; } = ClipPtsRange.Unknown;
        /// <summary>扫描到的源包总数（= 文件长度 / 192）。</summary>
        public long TotalPackets { get; init; }
    }

    /// <summary>单个 AU 累积负载上限（64KB）。正常 AU 的 SPS/PPS/SEI 远小于此值，超限说明流异常。</summary>
    private const int MaxAuBytes = 64 * 1024;

    /// <summary>视频编码类型，按 NAL/起始码判定一次后固定。</summary>
    private enum Codec { Unknown, Hevc, Avc, Mpeg2, Mvc, Vc1 }

    /// <summary>一个视频 PID 的跨包状态机：从 PES 头开始累积整个 AU 的 ES 负载，边累积边找第一个 VCL NAL。</summary>
    private sealed class AuScanner
    {
        public readonly byte[] Buf = new byte[MaxAuBytes];
        public int Len;           // 已累积字节数
        public int Scanned;       // 已扫描到的 Buf 位置（重复扫描最后 4 字节，防止起始码跨包）
        public int Skip;          // PES 头跨包时，后续包开头要跳过的字节数
        public long Pts = -1;     // 本 AU 的 PTS（90kHz）
        public long Spn = -1;     // 本 AU 首个包（PES 头所在包）的包序号
        public bool Open;         // 正在累积本 AU
        public bool Decided;      // 本 AU 已判定出第一个 VCL NAL
        public Codec Codec;
        public long LastPkt = -1; // 本 AU 目前见到的最后一个包序号（用于算 AU 跨度）
        public Entry? Entry;      // 本 AU 若被判为入口点，指向已登记的那条 Entry
        /// <summary>
        /// VC-1 序列头状态：-1 = 尚未解析到 SEQHDR（无法判定 interlace，遇到帧头时明确报错）；1 = 已知。
        /// VC-1 Advanced Profile 的帧头只有 fcm 字段依赖序列头的 interlace 标志（tsMuxer
        /// vc1Parser.cpp VC1Frame::vc1_parse_frame_header_adv 首行）。
        /// </summary>
        public int Vc1SeqState = -1;
        /// <summary>VC-1 序列头的 interlace（0 = progressive，1 = interlaced）。</summary>
        public bool Vc1Interlace;
        public long MinPts = long.MaxValue;   // 本 PID 见过的最小 PTS
        public long MaxPts = long.MinValue;   // 本 PID 见过的最大 PTS
        public long SecondMaxPts = long.MinValue; // 本 PID 第二大的 PTS（末帧时长 = MaxPts - SecondMaxPts）
        public long MinStep = long.MaxValue;  // 本 PID 的最小正 PTS 差（兜底）
        private readonly long[] _ring = new long[PtsRing];
        private int _ringPos, _ringCount;

        private const int PtsRing = 8;

        /// <summary>记录一个 PES PTS：更新首/末/PTS 与前二的 PTS；再维护最小正差值作兜底。</summary>
        public void NotePts(long pts)
        {
            if (pts < 0) return;
            if (pts < MinPts) MinPts = pts;
            if (pts > MaxPts)
            {
                // 末帧的“结束时刻”= 最大 PTS + 末帧时长，而末帧时长 = 最大 PTS - 第二大的 PTS
                // （23.976fps 的步长在 3753/3754 之间交替，用最小步长会偶尔差 1 tick，零售盘按前二者算）
                if (MaxPts > SecondMaxPts) SecondMaxPts = MaxPts;
                MaxPts = pts;
            }
            else if (pts > SecondMaxPts && pts < MaxPts)
            {
                SecondMaxPts = pts;
            }
            _ring[_ringPos] = pts;
            _ringPos = (_ringPos + 1) % PtsRing;
            if (_ringCount < PtsRing) _ringCount++;
            if (_ringCount < 3) return;

            Span<long> tmp = stackalloc long[PtsRing];
            for (int i = 0; i < _ringCount; i++) tmp[i] = _ring[i];
            for (int i = 1; i < _ringCount; i++)          // 8 个元素的插入排序（不依赖 LINQ/Array.Sort）
            {
                long v = tmp[i];
                int j = i - 1;
                while (j >= 0 && tmp[j] > v) { tmp[j + 1] = tmp[j]; j--; }
                tmp[j + 1] = v;
            }
            for (int i = 1; i < _ringCount; i++)
            {
                long d = tmp[i] - tmp[i - 1];
                if (d > 0 && d < MinStep) MinStep = d;
            }
        }
    }

    /// <summary>HEVC 的随机接入点：16–21（BLA / IDR / CRA）。</summary>
    private static bool IsIrap(int type) => type >= 16 && type <= 21;

    /// <summary>扫描单个视频 PID，返回入口点（PTS + 包序号 + AU 跨度）。</summary>
    public static List<Entry> Scan(string m2tsPath, ushort videoPid, CancellationToken token = default)
        => ScanEx(m2tsPath, new[] { videoPid }, token).Entries[videoPid];

    /// <summary>一次扫描多个 PID（主视频 + DV 增强层）。</summary>
    public static Dictionary<ushort, List<Entry>> ScanMulti(string m2tsPath, ushort[] pids, CancellationToken token = default)
        => ScanEx(m2tsPath, pids, token).Entries;

    /// <summary>扫描多个 PID，同时返回整段 PTS 范围（重建 SequenceInfo 用）与总包数。</summary>
    public static ClipScan ScanEx(string m2tsPath, ushort[] pids, CancellationToken token = default)
    {
        if (pids.Length == 0) throw new ArgumentException("至少要给一个 PID", nameof(pids));

        var lists = new Dictionary<ushort, List<Entry>>(pids.Length);
        var flat = new List<Entry>?[pids.Length];
        var states = new AuScanner[pids.Length];
        for (int i = 0; i < pids.Length; i++)
        {
            flat[i] = new List<Entry>();
            lists[pids[i]] = flat[i]!;
            states[i] = new AuScanner();
        }

        long totalPackets = ScanCore(m2tsPath, pids, states, flat, token);

        // 关闭最后一批 AU（AU 跨度用文件末尾补齐）
        for (int i = 0; i < states.Length; i++)
            CloseAu(states[i], totalPackets);

        // VC-1：起始码认出来了、却一个入口点都没解析出来 → 必须明确报错。
        // 不能返回空列表：ClpiRebuild 只会给出“EP_map 条目在 m2ts 里找不到精确对应的 IRAP（扫描结果为空）”，
        // 用户看不出根因是“VC-1 入口点扫描未支持”。
        for (int i = 0; i < states.Length; i++)
        {
            if (states[i].Codec == Codec.Vc1 && flat[i]!.Count == 0)
                throw new InvalidDataException(
                    $"VC-1 入口点扫描未支持：PID 0x{pids[i]:X4} 已识别为 VC-1（起始码 0x0A..0x0F/0x1B..0x1F），"
                    + "但没有解析出任何 I 帧入口点，拒绝返回空列表让后续 CLPI 重建报出误导性错误"
                    + $"（素材：{m2tsPath}）。可能原因：帧头不属于 Advanced Profile / 序列头与帧头不匹配");
        }

        // 汇总 PTS 范围（多 PID 取并集；末帧步长取全局最大 PTS 与全局第二大 PTS 之差）
        long firstPts = long.MaxValue, lastPts = long.MinValue, fallbackStep = long.MaxValue;
        foreach (var st in states)
        {
            if (st.MaxPts < st.MinPts) continue;      // 该 PID 没有 PTS
            if (st.MinPts < firstPts) firstPts = st.MinPts;
            if (st.MaxPts > lastPts) lastPts = st.MaxPts;
            if (st.MinStep < fallbackStep) fallbackStep = st.MinStep;
        }
        long secondPts = long.MinValue;
        if (lastPts > long.MinValue)
        {
            foreach (var st in states)
            {
                if (st.MaxPts < st.MinPts) continue;
                long candidate = st.MaxPts < lastPts ? st.MaxPts : st.SecondMaxPts;
                if (candidate > secondPts) secondPts = candidate;
            }
        }
        long step = lastPts > secondPts ? lastPts - secondPts : 0;
        if (step <= 0) step = fallbackStep == long.MaxValue ? 0 : fallbackStep;   // 只有 1 帧的 clip 用兜底

        var range = firstPts == long.MaxValue || lastPts <= firstPts
            ? ClipPtsRange.Unknown
            : new ClipPtsRange(firstPts, lastPts, step);
        return new ClipScan { Entries = lists, Range = range, TotalPackets = totalPackets };
    }

    /// <summary>一个 AU 结束（遇到下一个 PUSI 或文件末尾）时落定它的源包跨度。</summary>
    private static void CloseAu(AuScanner st, long totalPackets)
    {
        var entry = st.Entry;
        if (entry == null) return;
        long lastPkt = st.LastPkt >= entry.Spn ? st.LastPkt : Math.Max(entry.Spn, totalPackets - 1);
        long span = lastPkt - entry.Spn + 1;
        entry.AuBytes = span > 0 ? span * 192 : 0;
        st.Entry = null;
    }

    /// <summary>Scan / ScanMulti / ScanEx 共用的扫描实现，保证判定逻辑完全一致。返回源包总数。</summary>
    private static long ScanCore(string m2tsPath, ushort[] pids, AuScanner[] states,
                                 List<Entry>?[] lists, CancellationToken token)
    {
        var indexOfPid = new Dictionary<int, int>(pids.Length);
        for (int i = 0; i < pids.Length; i++) indexOfPid.TryAdd(pids[i], i);

        using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var rec = new byte[192];
        long idx = 0;

        while (true)
        {
            if (token.IsCancellationRequested) break;
            int read = 0;
            while (read < 192)
            {
                int n = fs.Read(rec, read, 192 - read);
                if (n <= 0) { read = -1; break; }
                read += n;
            }
            if (read < 192) break;

            int pid = ((rec[5] & 0x1F) << 8) | rec[6];
            if (indexOfPid.TryGetValue(pid, out int k))
            {
                var st = states[k];
                int afc = (rec[7] >> 4) & 0x03;
                bool hasPayload = afc == 1 || afc == 3;          // afc = 2 只有自适应字段，没有负载
                int start = 8;
                if (afc == 3) start += 1 + rec[8];               // TS 头(4) + 自适应字段
                bool pusi = (rec[5] & 0x40) != 0;

                if (pusi)
                {
                    // 新的 AU 开始：先结掉上一个 AU（落定上一 AU 的源包跨度），再解析 PES 头里的 PTS
                    CloseAu(st, idx);
                    st.Open = false;
                    st.Decided = false;
                    st.Len = 0;
                    st.Scanned = 0;
                    st.Skip = 0;
                    st.Pts = -1;
                    st.Spn = idx;

                    int esStart = -1;
                    if (hasPayload && start + 9 <= 192 &&
                        rec[start] == 0 && rec[start + 1] == 0 && rec[start + 2] == 1)
                    {
                        if ((rec[start + 7] & 0x80) != 0 && rec[start + 8] >= 5 && start + 14 <= 192)
                        {
                            int h = start + 9;
                            st.Pts = ((long)(rec[h] & 0x0E) << 29)
                                   | ((long)rec[h + 1] << 22)
                                   | ((long)(rec[h + 2] & 0xFE) << 14)
                                   | ((long)rec[h + 3] << 7)
                                   | ((long)(rec[h + 4] & 0xFE) >> 1);
                        }
                        esStart = start + 9 + rec[start + 8];    // 跳过 PES 头
                    }

                    if (esStart >= 0)
                    {
                        st.Open = true;
                        if (esStart <= 192) start = esStart;
                        else st.Skip = esStart - 192;            // PES 头跨包（极少见）：后续包继续跳过
                    }
                    if (st.Pts >= 0) st.NotePts(st.Pts);
                }
                else if (st.Skip > 0 && hasPayload && start < 192)
                {
                    int skip = Math.Min(st.Skip, 192 - start);
                    start += skip;
                    st.Skip -= skip;
                }

                if (st.Open && !st.Decided && hasPayload && st.Skip == 0 && start < 192)
                {
                    int n = Math.Min(192 - start, MaxAuBytes - st.Len);
                    if (n > 0)
                    {
                        Buffer.BlockCopy(rec, start, st.Buf, st.Len, n);
                        st.Len += n;
                        ScanAu(st, lists[k]!);
                    }
                    if (!st.Decided && st.Len >= MaxAuBytes) st.Open = false;   // 超限仍无 VCL：放弃该 AU
                }

                st.LastPkt = idx;       // 本 AU 目前见到的最后一个包（含自适应字段流等所有同 PID 包）
            }
            idx++;
        }
        return idx;
    }

    /// <summary>
    /// 在已累积的 AU 负载里找第一个 VCL NAL，并据此判定本 AU 是否 I 帧（入口点）。
    /// 注意：零售盘的 EP_map 入口点<b>不一定是 IDR</b>（实测《龙之谷》的 00030/00034 两个
    /// clip 的 EP 条目就落在 H.264 的非 IDR I 帧上，slice_type=7），所以 H.264 要解析
    /// slice_type 才能与 EP_map 的 PTS 精确对上；只认 IDR 会把这些盘的条目判成“找不到”。
    /// </summary>
    private static void ScanAu(AuScanner st, List<Entry> list)
    {
        int i = Math.Max(0, st.Scanned - 4);
        while (i + 4 < st.Len)              // 需要 3 字节起始码 + 2 字节 NAL 头
        {
            if (st.Buf[i] == 0 && st.Buf[i + 1] == 0 && st.Buf[i + 2] == 1)
            {
                if (!Classify(st, st.Buf, i, out bool isVcl, out bool isI, out bool needMore))
                {
                    i += 3;                 // 编码还没判定出来：继续看下一个 NAL
                    continue;
                }
                if (needMore)               // slice 头还没攒够：保留扫描位置，等下一个包
                {
                    st.Scanned = i;
                    return;
                }
                if (isVcl)                  // 第一个 VCL NAL 决定 AU 类型
                {
                    if (isI && st.Pts >= 0 && (list.Count == 0 || list[^1].Pts != st.Pts))
                    {
                        var entry = new Entry { Pts = st.Pts, Spn = st.Spn };
                        list.Add(entry);
                        st.Entry = entry;   // AU 结束时由 CloseAu 回填 AuBytes
                    }
                    st.Decided = true;
                    st.Open = false;
                    return;
                }
                i += 3;                     // 非 VCL（AUD/SPS/PPS/SEI 等）：跳过，继续找切片
            }
            else i++;
        }
        st.Scanned = st.Len;
    }

    /// <summary>
    /// 判定 NAL 类型。返回 false 表示尚未确定编码类型（等待更多 NAL 头）。
    /// HEVC：VCL 为 0–31，IRAP 为 16–21（非 IRAP 的 I 帧需要 PPS 才能定位 slice_type，不猜）；
    /// H.264：VCL 为 1–5，IDR=5，其余解析 slice_type 判 I（slice_type % 5 == 2）。
    /// <paramref name="needMore"/> = 数据还不够解析（调用方要保留位置等下一包）。
    /// </summary>
    private static bool Classify(AuScanner st, byte[] buf, int i, out bool isVcl, out bool isI, out bool needMore)
    {
        isVcl = false;
        isI = false;
        needMore = false;
        int b0 = buf[i + 3];
        int b1 = buf[i + 4];

        if (st.Codec == Codec.Unknown)
        {
            st.Codec = DetectCodec(b0, b1);
            if (st.Codec == Codec.Unknown) return false;
        }

        if (st.Codec == Codec.Vc1)
            return ClassifyVc1(st, buf, i, out isVcl, out isI, out needMore);

        if (st.Codec == Codec.Hevc)
        {
            int type = (b0 >> 1) & 0x3F;    // forbidden(1) + type(6) + layer_id(6) + tid(3)
            if (type > 31) return true;     // 32 VPS / 33 SPS / 34 PPS / 35 AUD / 39 SEI 等：非 VCL
            isVcl = true;
            isI = IsIrap(type);
            return true;
        }

        if (st.Codec == Codec.Mpeg2)
        {
            // MPEG-2：0xB3 序列头 / 0xB8 GOP / 0xB2 user data / 0xB5 扩展 / 0xB7 序列结束 → 非 VCL；
            // 0x00 图像头（picture_start_code）→ VCL；其后 2 字节是
            // temporal_reference(10) + picture_coding_type(3) + vbv_delay(16)，
            // 所以 picture_coding_type = (第 2 个字节 >> 3) & 7（1=I, 2=P, 3=B）。
            if (b0 == 0x00)
            {
                if (i + 6 > st.Len) { needMore = true; return true; }
                isVcl = true;
                isI = ((buf[i + 5] >> 3) & 0x07) == 1;
                return true;
            }
            if (b0 is >= 0x01 and <= 0xAF)      // 切片（正常情况下图像头先出现）
            {
                isVcl = true;
                isI = false;
                return true;
            }
            return true;                        // 其余起始码（序列头/GOP/扩展等）：非 VCL
        }

        if (st.Codec == Codec.Mvc)
        {
            // MVC dependent view（BD 里 stream_coding_type = 0x20）：
            //   · AU 分隔符用 nuDRD = 24（tsMuxer nalUnits.h:51 "blu-ray delimiter for MVC part"）；
            //   · 切片是 nal_unit_type 20/21（coded slice extension）；
            //   · 是否 I（anchor picture）由 MVC NAL 头扩展里的 anchor_pic_flag 决定 ——
            //     tsMuxer nalUnits.cpp:1180-1183 `isIFrame() = nuSliceExt ? anchor_pic_flag : ...`。
            // MVC 头扩展（NAL 头之后 3 字节）：svc_extension_flag(1) non_idr_flag(1) priority_id(6)
            //   view_id(10) temporal_id(3) anchor_pic_flag(1) inter_view_flag(1) reserved_one_bit(1)
            //   → anchor_pic_flag 落在第 3 字节的 bit2（0x04）。
            int type = b0 & 0x1F;
            if (type is 20 or 21)
            {
                isVcl = true;
                if (i + 7 > st.Len) { needMore = true; return true; }
                int e1 = buf[i + 4], e2 = buf[i + 5], e3 = buf[i + 6];
                if (e1 == 0 && e2 == 0 && e3 == 0x03)      // 防竞争字节 00 00 03：真实第 3 字节顺延 1
                {
                    if (i + 8 > st.Len) { needMore = true; return true; }
                    e3 = buf[i + 7];
                }
                isI = (e3 & 0x04) != 0;
                return true;
            }
            return true;                        // DRD(24) / subset SPS(15) / PPS / SEI / prefix(14) 等：非 VCL
        }

        int h264 = b0 & 0x1F;               // forbidden(1) + nal_ref_idc(2) + type(5)
        if (h264 < 1 || h264 > 5) return true;   // 6 SEI / 7 SPS / 8 PPS / 9 AUD 等：非 VCL
        isVcl = true;
        if (h264 == 5)                      // IDR
        {
            isI = true;
            return true;
        }
        if (i + 12 > st.Len)                // slice 头（first_mb_in_slice + slice_type）需要再多几个字节
        {
            needMore = true;
            return true;
        }
        isI = TryH264SliceIsI(buf, i + 4, out bool parsed);
        if (!parsed) needMore = true;       // 起始码在 buf 太靠后时不该发生；保险起见再看一个包
        return true;
    }

    /// <summary>解析 H.264 slice 头的 slice_type（ue），判断是否为 I 片（2 或 7）。</summary>
    private static bool TryH264SliceIsI(byte[] buf, int start, out bool parsed)
    {
        parsed = false;
        int bitPos = 0;

        bool ReadUe(out int value)
        {
            value = 0;
            int zeros = 0;
            while (true)
            {
                int p = start + (bitPos >> 3);
                if (p >= buf.Length) return false;
                int bit = (buf[p] >> (7 - (bitPos & 7))) & 1;
                bitPos++;
                if (bit == 1) break;
                if (++zeros > 31) return false;
            }
            int suffix = 0;
            for (int k = 0; k < zeros; k++)
            {
                int p = start + (bitPos >> 3);
                if (p >= buf.Length) return false;
                suffix = (suffix << 1) | ((buf[p] >> (7 - (bitPos & 7))) & 1);
                bitPos++;
            }
            value = ((1 << zeros) - 1) + suffix;
            return true;
        }

        if (!ReadUe(out _)) return false;          // first_mb_in_slice
        if (!ReadUe(out int sliceType)) return false;
        parsed = true;
        return sliceType % 5 == 2;                 // 2 = I, 7 = I（其余 4/9 = SI）
    }

    /// <summary>
    /// VC-1（stream_coding_type 0xEA）的入口点判定。参考 tsMuxer：
    ///   · <c>tsMuxer/vc1Parser.h</c> VC1Code：0x0A ENDOFSEQ / 0x0B SLICE / 0x0C FIELD / 0x0D FRAME /
    ///     0x0E ENTRYPOINT / 0x0F SEQHDR，以及 0x1B..0x1F 的 user-defined 同名起始码；
    ///   · <c>tsMuxer/vc1Parser.cpp</c> VC1SequenceHeader::decode_sequence_header_adv（profile=3、
    ///     尺寸之后是 pulldown/interlace/tfcntrflag/finterpflag/psf）；
    ///     VC1Frame::vc1_parse_frame_header_adv（interlace 时先 decode012 得 fcm，fcm==2 是
    ///     编码场 → 3 bit 画面类型；否则读一元码：0=P、1=B、2=I、3=BI、4=跳过的 P）。
    /// VC-1 没有 NAL/AUD：每个 AU 的第一帧就是入口点判定的对象，PES PTS 即该帧 PTS。
    /// </summary>
    private static bool ClassifyVc1(AuScanner st, byte[] buf, int i, out bool isVcl, out bool isI, out bool needMore)
    {
        isVcl = false;
        isI = false;
        needMore = false;
        int code = buf[i + 3];

        if (code is 0x0F or 0x1F)                    // SEQHDR / USER_SEQHDR：只是元数据，非 VCL
        {
            // Advanced Profile 头部到 interlace 为止最多 42 bit（含 profile/level/尺寸）→ 6 字节足够；
            // 取 32 字节原始数据并去掉 VC-1 的防竞争字节（00 00 03 → 00 00）再按位解析。
            if (!TryVc1Unescape(buf, i + 4, Math.Min(st.Len, i + 4 + 32), 8, out var tmp, out int tmpLen))
            {
                needMore = true;
                return true;
            }
            var br = new Vc1BitReader(tmp, tmpLen);
            if (!br.TryRead(2, out int profile))
            {
                needMore = true;
                return true;
            }
            if (profile != 3)
                throw new InvalidDataException(
                    $"VC-1 入口点扫描未支持：序列头 profile={profile}（非 Advanced Profile）。"
                    + "Blu-ray 的 VC-1 只使用 Advanced Profile，Simple/Main/Complex 需要额外素材才能验证，"
                    + "这里明确报错而不是返回空入口点列表");
            // level(3) + chromaformat/quant(11) + coded_width(12) + coded_height(12) + pulldown(1)
            if (!br.TrySkip(3 + 11 + 12 + 12) || !br.TryRead(1, out _))
            {
                needMore = true;
                return true;
            }
            if (!br.TryRead(1, out int interlace))
            {
                needMore = true;
                return true;
            }
            st.Vc1SeqState = 1;
            st.Vc1Interlace = interlace != 0;
            return true;                              // 序列头不是 VCL
        }

        if (code is 0x0D or 0x1D)                     // FRAME / USER_FRAME：VC-1 的“访问单元”
        {
            if (st.Vc1SeqState < 0)
                throw new InvalidDataException(
                    "VC-1 入口点扫描未支持：在序列头（SEQHDR 0x0F）之前遇到帧头（0x0D），"
                    + "无法判定 interlace / fcm 编码方式，拒绝按猜测定 I 帧");
            if (!TryVc1Unescape(buf, i + 4, Math.Min(st.Len, i + 4 + 16), 6, out var tmp, out int tmpLen))
            {
                needMore = true;
                return true;
            }
            var br = new Vc1BitReader(tmp, tmpLen);
            int pict;
            if (st.Vc1Interlace)
            {
                // decode012：首 bit=0 → fcm=0；否则再读 1 bit，fcm = bit + 1（1=帧间行，2=编码场）
                if (!br.TryRead(1, out int b0))
                {
                    needMore = true;
                    return true;
                }
                int fcm = 0;
                if (b0 != 0)
                {
                    if (!br.TryRead(1, out int b1)) { needMore = true; return true; }
                    fcm = b1 + 1;
                }
                if (fcm == 2)
                {
                    if (!br.TryRead(3, out int v)) { needMore = true; return true; }
                    pict = v <= 1 ? 0 : v <= 3 ? 1 : v <= 5 ? 2 : 3;
                }
                else if (!TryVc1ProgressivePictType(br, out pict))
                {
                    needMore = true;
                    return true;
                }
            }
            else if (!TryVc1ProgressivePictType(br, out pict))
            {
                needMore = true;
                return true;
            }
            isVcl = true;
            isI = pict == 0;                          // 0 = I_TYPE（见 VC1PictType 枚举）
            return true;
        }

        return true;                                  // 其余起始码（entry point / slice / end of seq）：非 VCL
    }

    /// <summary>帧头里 fcm != 2 时的画面类型：一元码 0=P、1=B、2=I、3=BI、4=跳过的 P。</summary>
    private static bool TryVc1ProgressivePictType(Vc1BitReader br, out int pict)
    {
        pict = 1;
        if (!br.TryUnary(4, out int u)) return false;
        pict = u switch { 0 => 1, 1 => 2, 2 => 0, 3 => 3, _ => 1 };   // P / B / I / BI / skipped-P
        return true;
    }

    /// <summary>VC-1 的防竞争字节：00 00 03 xx（xx &lt; 4）还原为 00 00 xx。解码后的长度不足 <paramref name="need"/> 返回 false。</summary>
    private static bool TryVc1Unescape(byte[] src, int start, int end, int need, out byte[] dst, out int len)
    {
        var tmp = new byte[Math.Max(need, end - start)];
        len = 0;
        for (int i = start; i < end; i++)
        {
            if (i + 3 < end && src[i] == 0 && src[i + 1] == 0 && src[i + 2] == 3 && src[i + 3] < 4)
            {
                tmp[len++] = 0;
                tmp[len++] = 0;
                i += 2;                                    // 跳过 03，下一轮再取 xx
                continue;
            }
            tmp[len++] = src[i];
        }
        dst = tmp;
        return len >= need;
    }

    /// <summary>VC-1 位读取器（带越界检测；数据不够时调用方要保留扫描位置等下一个包）。</summary>
    private sealed class Vc1BitReader
    {
        private readonly byte[] _b;
        private readonly int _bits;
        private int _pos;

        public Vc1BitReader(byte[] b, int len)
        {
            _b = b;
            _bits = len * 8;
        }

        public bool TryRead(int n, out int value)
        {
            value = 0;
            if (_pos + n > _bits) return false;
            for (int i = 0; i < n; i++)
            {
                value = (value << 1) | ((_b[_pos >> 3] >> (7 - (_pos & 7))) & 1);
                _pos++;
            }
            return true;
        }

        public bool TrySkip(int n)
        {
            if (_pos + n > _bits) return false;
            _pos += n;
            return true;
        }

        /// <summary>读一元码（数连续 1 直到遇到 0，最多 <paramref name="max"/> 个；到 max 后不再消费）。</summary>
        public bool TryUnary(int max, out int count)
        {
            count = 0;
            while (count < max)
            {
                if (!TryRead(1, out int bit)) return false;
                if (bit == 0) return true;
                count++;
            }
            return true;
        }
    }

    /// <summary>从 AU 开头的 NAL 判定编码类型（BDAV 每个 AU 以 AUD 开头；也兼容 SPS/PPS 打头）。</summary>
    private static Codec DetectCodec(int b0, int b1)
    {
        if (b0 == 0x09) return Codec.Avc;                                // H.264 AUD
        if ((b0 & 0xFE) == 0x46 && (b1 & 0x07) != 0) return Codec.Hevc;  // HEVC AUD（nal type 35）
        if (b0 == 0x67 || b0 == 0x68) return Codec.Avc;                  // H.264 SPS / PPS
        if ((b0 == 0x40 || b0 == 0x42 || b0 == 0x44) && (b1 & 0x07) != 0)
            return Codec.Hevc;                                          // HEVC VPS / SPS / PPS
        // VC-1（stream_coding_type = 0xEA）：起始码后缀 0x0A..0x0F / 0x1B..0x1F（tsMuxer vc1Parser.h VC1Code）。
        // 零售 VC-1 clip 的首个 AU 以 SEQHDR(0x0F) 打头、后续 AU 直接以 FRAME(0x0D) 打头。
        // 必须放在 MVC 判定之前：0x0F 也落在 MVC 的 subset SPS 取值上，但 MVC 流的 AU 以 nuDRD(0x18) 打头，
        // 而 AVC 的 0x0D/0x0E/0x0F（NAL type 13/14/15）不会成为 BDAV 的 AU 首 NAL（AUD 0x09 在前），所以不冲突。
        if ((b0 >= 0x0A && b0 <= 0x0F) || (b0 >= 0x1B && b0 <= 0x1F)) return Codec.Vc1;
        // MVC dependent view（stream_coding_type = 0x20）：AU 以 nuDRD=24 分隔符打头，或先见 subset SPS(15)/
        // coded slice extension(20/21)。这些都只出现在 MVC 依赖视图流里，不会与 AVC/HEVC/MPEG-2 混淆。
        int mvcType = b0 & 0x1F;
        if (mvcType is 24 or 15 or 20 or 21) return Codec.Mvc;
        if (b0 == 0xB3 || b0 == 0xB8) return Codec.Mpeg2;               // MPEG-2 序列头 / GOP 头
        if (b0 == 0x00) return Codec.Mpeg2;                             // MPEG-2 图像头（picture_start_code）
        return Codec.Unknown;
    }

    /// <summary>读取 CLPI 里现有的 EP_map 细条目 PTS 序列，用于对拍。</summary>
    public static List<long> ReadClpiPts(string clpiPath, int streamIndex = 0)
    {
        var b = File.ReadAllBytes(clpiPath);
        var result = new List<long>();

        uint BE32(int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        int cpi = (int)BE32(16);
        if (cpi <= 0 || cpi + 8 > b.Length) return result;
        uint cpiLen = BE32(cpi);
        if (cpiLen == 0) return result;

        int epMapPos = cpi + 6;
        int numStream = b[cpi + 7];
        if (streamIndex >= numStream) return result;

        long e = cpi + 8 + streamIndex * 12L;
        int numCoarse = ReadBits(b, e * 8 + 30, 16);
        int numFine = ReadBits(b, e * 8 + 46, 18);
        uint rel = BE32((int)e + 8);
        int streamBase = epMapPos + (int)rel;
        if (streamBase + 4 > b.Length) return result;

        uint fineStart = BE32(streamBase);
        int coarseBase = streamBase + 4;
        int fineBase = streamBase + (int)fineStart;

        var coarsePts = new uint[numCoarse];
        var coarseRef = new int[numCoarse];
        for (int i = 0; i < numCoarse; i++)
        {
            coarseRef[i] = ReadBits(b, (coarseBase + i * 8) * 8L, 18);
            coarsePts[i] = (uint)ReadBits(b, (coarseBase + i * 8) * 8L + 18, 14);
        }

        for (int i = 0; i < numCoarse; i++)
        {
            int from = coarseRef[i];
            int to = i + 1 < numCoarse ? coarseRef[i + 1] : numFine;
            if (from < 0 || from >= numFine) continue;
            if (to > numFine) to = numFine;
            for (int j = from; j < to; j++)
            {
                int finePts = ReadBits(b, (fineBase + j * 4) * 8L + 4, 11);
                long pts = ((long)(coarsePts[i] & ~1u) << 18) + ((long)finePts << 8);
                result.Add(pts);
            }
        }
        return result;
    }

    /// <summary>读取 CLPI 里现有的 EP_map 细条目（PTS + 包号）。</summary>
    public static List<(long Pts, long Spn)> ReadClpiEntries(string clpiPath, int streamIndex = 0)
    {
        var b = File.ReadAllBytes(clpiPath);
        var result = new List<(long, long)>();
        uint BE32(int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        int cpi = (int)BE32(16);
        if (cpi <= 0 || cpi + 8 > b.Length) return result;
        if (BE32(cpi) == 0) return result;

        int epMapPos = cpi + 6;
        int numStream = b[cpi + 7];
        if (streamIndex >= numStream) return result;

        long e = cpi + 8 + streamIndex * 12L;
        int numCoarse = ReadBits(b, e * 8 + 30, 16);
        int numFine = ReadBits(b, e * 8 + 46, 18);
        uint rel = BE32((int)e + 8);
        int streamBase = epMapPos + (int)rel;
        if (streamBase + 4 > b.Length) return result;

        uint fineStart = BE32(streamBase);
        int coarseBase = streamBase + 4;
        int fineBase = streamBase + (int)fineStart;

        for (int i = 0; i < numCoarse; i++)
        {
            int from = ReadBits(b, (coarseBase + i * 8) * 8L, 18);
            int to = i + 1 < numCoarse ? ReadBits(b, (coarseBase + (i + 1) * 8) * 8L, 18) : numFine;
            if (from < 0 || from >= numFine) continue;
            if (to > numFine) to = numFine;
            int cp = ReadBits(b, (coarseBase + i * 8) * 8L + 18, 14);
            uint cspn = BE32(coarseBase + i * 8 + 4);
            for (int j = from; j < to; j++)
            {
                int fp = ReadBits(b, (fineBase + j * 4) * 8L + 4, 11);
                int sp = ReadBits(b, (fineBase + j * 4) * 8L + 15, 17);
                long pts = ((long)(cp & 0x3FFE) << 19) + ((long)fp << 9);
                long spn = (cspn & 0xFFFE0000u) + (uint)sp;
                result.Add((pts, spn));
            }
        }
        return result;
    }

    private static int ReadBits(byte[] b, long bitPos, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++)
        {
            long p = bitPos + i;
            int bit = (b[p >> 3] >> (7 - (int)(p & 7))) & 1;
            v = (v << 1) | bit;
        }
        return v;
    }
}
