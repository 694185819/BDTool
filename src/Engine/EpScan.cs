using System.IO;

namespace BDTool.Engine;

/// <summary>扫描 m2ts，找出视频轨的关键帧位置（PTS + 包序号）。</summary>
public static class EpScan
{
    public sealed class Entry
    {
        public long Pts;          // 90kHz
        public long Spn;          // 源包序号（0 基）
    }

    /// <summary>单个 AU 累积负载上限（64KB）。正常 AU 的 SPS/PPS/SEI 远小于此值，超限说明流异常。</summary>
    private const int MaxAuBytes = 64 * 1024;

    /// <summary>视频编码类型，按 PID 从 NAL 头判定一次后固定。</summary>
    private enum Codec { Unknown, Hevc, Avc }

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
    }

    /// <summary>HEVC 的随机接入点：16–21（BLA / IDR / CRA）。</summary>
    private static bool IsIrap(int type) => type >= 16 && type <= 21;

    public static List<Entry> Scan(string m2tsPath, ushort videoPid, CancellationToken token = default)
    {
        var result = new Dictionary<ushort, List<Entry>> { [videoPid] = new List<Entry>() };
        ScanCore(m2tsPath, new[] { videoPid }, result, token);
        return result[videoPid];
    }

    /// <summary>一次扫描多个 PID（主视频 + DV 增强层）。</summary>
    public static Dictionary<ushort, List<Entry>> ScanMulti(string m2tsPath, ushort[] pids, CancellationToken token = default)
    {
        var result = pids.ToDictionary(p => p, _ => new List<Entry>());
        ScanCore(m2tsPath, pids, result, token);
        return result;
    }

    /// <summary>Scan / ScanMulti 共用的扫描实现，保证两者判定逻辑完全一致。</summary>
    private static void ScanCore(string m2tsPath, ushort[] pids,
                                 Dictionary<ushort, List<Entry>> result, CancellationToken token)
    {
        var states = new AuScanner[pids.Length];
        for (int i = 0; i < states.Length; i++) states[i] = new AuScanner();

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
                    // 新的 AU 开始：结束上一个 AU，解析 PES 头里的 PTS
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
                        ScanAu(st, result[pids[k]]);
                    }
                    if (!st.Decided && st.Len >= MaxAuBytes) st.Open = false;   // 超限仍无 VCL：放弃该 AU
                }
            }
            idx++;
        }
    }

    /// <summary>在已累积的 AU 负载里找第一个 VCL NAL，并据此判定本 AU 是否关键帧。</summary>
    private static void ScanAu(AuScanner st, List<Entry> list)
    {
        int i = Math.Max(0, st.Scanned - 4);
        while (i + 4 < st.Len)              // 需要 3 字节起始码 + 2 字节 NAL 头
        {
            if (st.Buf[i] == 0 && st.Buf[i + 1] == 0 && st.Buf[i + 2] == 1)
            {
                int b0 = st.Buf[i + 3];
                int b1 = st.Buf[i + 4];
                if (!Classify(st, b0, b1, out bool isVcl, out bool isIdr))
                {
                    i += 3;                 // 编码还没判定出来：继续看下一个 NAL
                    continue;
                }
                if (isVcl)                  // 第一个 VCL NAL 决定 AU 类型
                {
                    if (isIdr && st.Pts >= 0 && (list.Count == 0 || list[^1].Pts != st.Pts))
                        list.Add(new Entry { Pts = st.Pts, Spn = st.Spn });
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
    /// HEVC：VCL 为 0–31，IRAP 为 16–21；H.264：VCL 为 1–5，IDR 为 5。
    /// </summary>
    private static bool Classify(AuScanner st, int b0, int b1, out bool isVcl, out bool isIdr)
    {
        isVcl = false;
        isIdr = false;
        if (st.Codec == Codec.Unknown)
        {
            st.Codec = DetectCodec(b0, b1);
            if (st.Codec == Codec.Unknown) return false;
        }

        if (st.Codec == Codec.Hevc)
        {
            int type = (b0 >> 1) & 0x3F;    // forbidden(1) + type(6) + layer_id(6) + tid(3)
            if (type > 31) return true;     // 32 VPS / 33 SPS / 34 PPS / 35 AUD / 39 SEI 等：非 VCL
            isVcl = true;
            isIdr = IsIrap(type);
            return true;
        }

        int h264 = b0 & 0x1F;               // forbidden(1) + nal_ref_idc(2) + type(5)
        if (h264 < 1 || h264 > 5) return true;   // 6 SEI / 7 SPS / 8 PPS / 9 AUD 等：非 VCL
        isVcl = true;
        isIdr = h264 == 5;                  // IDR
        return true;
    }

    /// <summary>从 AU 开头的 NAL 判定编码类型（BDAV 每个 AU 以 AUD 开头；也兼容 SPS/PPS 打头）。</summary>
    private static Codec DetectCodec(int b0, int b1)
    {
        if (b0 == 0x09) return Codec.Avc;                                // H.264 AUD
        if ((b0 & 0xFE) == 0x46 && (b1 & 0x07) != 0) return Codec.Hevc;  // HEVC AUD（nal type 35）
        if (b0 == 0x67 || b0 == 0x68) return Codec.Avc;                  // H.264 SPS / PPS
        if ((b0 == 0x40 || b0 == 0x42 || b0 == 0x44) && (b1 & 0x07) != 0)
            return Codec.Hevc;                                          // HEVC VPS / SPS / PPS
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
