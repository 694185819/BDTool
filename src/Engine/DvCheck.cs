using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

// ============================================================ 盘级 DV 元数据

/// <summary>MPLS 扩展块 3.5（UHD 静态元数据）里的一条 28 字节记录。</summary>
public sealed class DvStaticMetadataEntry
{
    /// <summary>dynamic_range_type：0=SDR，1=HDR10，2=Dolby Vision（libbluray mpls_data.h）。</summary>
    public int DynamicRangeType { get; set; }

    public int[] PrimaryX { get; } = new int[3];
    public int[] PrimaryY { get; } = new int[3];
    public int WhitePointX { get; set; }
    public int WhitePointY { get; set; }
    public int MaxDisplayMasteringLuminance { get; set; }
    public int MinDisplayMasteringLuminance { get; set; }
    public int MaxCll { get; set; }
    public int MaxFall { get; set; }

    public string Text =>
        $"dynamic_range_type={DynamicRangeType}（{DvText.DynamicRangeText(DynamicRangeType)}），"
        + $"maxCLL={MaxCll} nits，maxFALL={MaxFall} nits，"
        + $"mastering {MaxDisplayMasteringLuminance}/{MinDisplayMasteringLuminance}（x10000 nits）";
}

/// <summary>
/// MPLS 扩展块 3.5 解析。布局照 libbluray <c>src/libbluray/bdnav/mpls_parse.c</c> 的
/// <c>_parse_static_metadata_extension()</c> / <c>_parse_static_metadata()</c>：
/// length(32) count(8) reserved(24) + count × 28 字节记录
/// （dynamic_range_type(4) reserved(4) reserved(24) + 3×(display_primaries_x(16)/y(16)) +
/// white_point_x/y(16) + max/min_display_mastering_luminance(16) + max_CLL(16) + max_FALL(16)）。
/// <para>
/// 注意：3.5 里只有 HDR 静态元数据，<b>没有</b> dv_version_major / dv_profile / dv_level /
/// rpu_present_flag 等 DV 配置字段（libbluray 与 tsMuxer 的实现都没有这一层）；MPLS 上表达 DV 的是
/// STN 的 DV 流条目（number_of_DolbyVision_video_stream_entries）与视频属性的 dynamic_range_type。
/// DV 配置记录（DOVI descriptor 0xB0）在 MPEG-TS 里是 PMT 的 ES descriptor（见
/// <see cref="DoviConfigRecord"/>），UHD BD 零售盘通常不写。
/// </para>
/// </summary>
public static class DvStaticMetadataParser
{
    public const int EntryBytes = 28;

    public static bool TryParse(byte[] block, out List<DvStaticMetadataEntry> entries, out string error)
    {
        entries = new List<DvStaticMetadataEntry>();
        error = "";
        if (block.Length < 8)
        {
            error = $"3.5 块只有 {block.Length} 字节（至少 8）";
            return false;
        }
        int len = (int)BE32(block, 0);
        int count = block[4];
        if (count == 0)
        {
            // 空静态元数据块（部分盘的片头/菜单播放列表会写 3.5 但 0 条记录）：合法，返回空列表
            return true;
        }
        // 3.5 块的 length 字段 = 其后的字节数（count(1)+reserved(3) + count×28），不含 length 自身 4 字节。
        // 实测零售盘：块总长 36、length=32（1 条记录）。
        if (len < 4 + count * EntryBytes)
        {
            error = $"3.5 块 length={len} 不足以容纳 {count} 条 {EntryBytes} 字节记录";
            return false;
        }
        if (4 + len > block.Length)
        {
            error = $"3.5 块声明 {len} 字节（加上 length 字段共 {4 + len}），实际只有 {block.Length} 字节";
            return false;
        }
        int p = 8;
        for (int i = 0; i < count; i++)
        {
            var e = new DvStaticMetadataEntry { DynamicRangeType = block[p] >> 4 };
            int q = p + 4;
            for (int k = 0; k < 3; k++)
            {
                e.PrimaryX[k] = BE16(block, q);
                e.PrimaryY[k] = BE16(block, q + 2);
                q += 4;
            }
            e.WhitePointX = BE16(block, q);
            e.WhitePointY = BE16(block, q + 2);
            e.MaxDisplayMasteringLuminance = BE16(block, q + 4);
            e.MinDisplayMasteringLuminance = BE16(block, q + 6);
            e.MaxCll = BE16(block, q + 8);
            e.MaxFall = BE16(block, q + 10);
            entries.Add(e);
            p += EntryBytes;
        }
        return true;
    }

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static uint BE32(byte[] b, int o) =>
        ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
}

/// <summary>
/// Dolby Vision 配置记录（DOVI descriptor，tag 0xB0）——按 Dolby "Dolby Vision Bitstreams in
/// MPEG-2 Transport Stream" 与 tsMuxer <c>hevcStreamReader.cpp::setDoViDescriptor()</c> 的写法：
/// dv_version_major(8) / dv_version_minor(8) / dv_profile(7) / dv_level(6) /
/// rpu_present_flag(1) / el_present_flag(1) / bl_present_flag(1) /
/// [!bl_present 时 dependency_pid(13) + reserved(3)] / dv_bl_signal_compatibility_id(4) + reserved(4)。
/// </summary>
public sealed class DoviConfigRecord
{
    public int DvVersionMajor { get; set; }
    public int DvVersionMinor { get; set; }
    public int DvProfile { get; set; }
    public int DvLevel { get; set; }
    public bool RpuPresentFlag { get; set; }
    public bool ElPresentFlag { get; set; }
    public bool BlPresentFlag { get; set; }
    public int DependencyPid { get; set; }
    public int DvBlSignalCompatibilityId { get; set; }
    public string Source { get; set; } = "";

    public bool SameAs(DoviConfigRecord o) =>
        DvVersionMajor == o.DvVersionMajor && DvVersionMinor == o.DvVersionMinor
        && DvProfile == o.DvProfile && DvLevel == o.DvLevel
        && RpuPresentFlag == o.RpuPresentFlag && ElPresentFlag == o.ElPresentFlag
        && BlPresentFlag == o.BlPresentFlag && DvBlSignalCompatibilityId == o.DvBlSignalCompatibilityId;

    public string Text =>
        $"dv_version={DvVersionMajor}.{DvVersionMinor}，dv_profile={DvProfile}，dv_level={DvLevel}，"
        + $"RPU={(RpuPresentFlag ? 1 : 0)} EL={(ElPresentFlag ? 1 : 0)} BL={(BlPresentFlag ? 1 : 0)}"
        + (BlPresentFlag ? "" : $"，dependency_pid=0x{DependencyPid:X4}")
        + $"，dv_bl_signal_compatibility_id={DvBlSignalCompatibilityId}"
        + $"（{DvText.CompatibilityText(DvBlSignalCompatibilityId)}）";

    /// <summary>解析 descriptor 载荷（不含 tag / length 两个字节）。</summary>
    public static bool TryParsePayload(byte[] payload, string source, out DoviConfigRecord? rec, out string error)
    {
        rec = null;
        error = "";
        if (payload.Length < 5)
        {
            error = $"DOVI descriptor 载荷 {payload.Length} 字节（至少 5）";
            return false;
        }
        var r = new DoviConfigRecord { Source = source };
        var br = new DescBitReader(payload);
        r.DvVersionMajor = br.Bits(8);
        r.DvVersionMinor = br.Bits(8);
        r.DvProfile = br.Bits(7);
        r.DvLevel = br.Bits(6);
        r.RpuPresentFlag = br.Bit() != 0;
        r.ElPresentFlag = br.Bit() != 0;
        r.BlPresentFlag = br.Bit() != 0;
        if (!r.BlPresentFlag)
        {
            if (payload.Length < 7)
            {
                error = "DOVI descriptor 声明 bl_present_flag=0 但载荷不足 7 字节";
                return false;
            }
            r.DependencyPid = br.Bits(13);
            br.Bits(3);
        }
        r.DvBlSignalCompatibilityId = br.Bits(4);
        br.Bits(4);
        rec = r;
        return true;
    }

    private sealed class DescBitReader
    {
        private readonly byte[] _d;
        private int _pos;
        public DescBitReader(byte[] d) => _d = d;

        public int Bit() => Bits(1);

        public int Bits(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++)
            {
                if ((_pos >> 3) >= _d.Length) return v;
                v = (v << 1) | ((_d[_pos >> 3] >> (7 - (_pos & 7))) & 1);
                _pos++;
            }
            return v;
        }
    }
}

/// <summary>DV 相关文本/换算工具。</summary>
public static class DvText
{
    public static string DynamicRangeText(int drt) => drt switch
    {
        0 => "SDR",
        1 => "HDR10",
        2 => "Dolby Vision",
        4 => "HLG",
        _ => $"未定义({drt})",
    };

    /// <summary>dynamic_range_type → dv_bl_signal_compatibility_id（1=HDR10，2=SDR，4=HLG）。</summary>
    public static int CompatibilityIdFromDrt(int drt) => drt switch
    {
        1 => 1,
        0 => 2,
        4 => 4,
        _ => 0,
    };

    public static string CompatibilityText(int id) => id switch
    {
        0 => "无（仅 DV）",
        1 => "HDR10",
        2 => "SDR",
        4 => "HLG",
        _ => $"compat{id}",
    };

    /// <summary>Blu-ray video_format → 分辨率（libbluray / tsMuxer M2TSStreamInfo::blurayStreamParams）。</summary>
    public static (int Width, int Height) VideoSize(int format) => format switch
    {
        1 => (720, 480),
        2 => (720, 576),
        3 => (720, 480),
        4 => (1920, 1080),
        5 => (1280, 720),
        6 => (1920, 1080),
        7 => (720, 576),
        8 => (3840, 2160),
        9 => (4096, 2160),
        _ => (0, 0),
    };

    /// <summary>Blu-ray frame_rate_index → fps（1=23.976，2=24，3=25，4=29.97，6=50，7=59.94）。</summary>
    public static double FrameRate(int rate) => rate switch
    {
        1 => 24000.0 / 1001.0,
        2 => 24.0,
        3 => 25.0,
        4 => 30000.0 / 1001.0,
        5 => 30.0,
        6 => 50.0,
        7 => 60000.0 / 1001.0,
        _ => 0,
    };

    public static string VideoSizeText(int format, int rate)
    {
        var (w, h) = VideoSize(format);
        var fps = FrameRate(rate);
        string size = w > 0 ? $"{w}×{h}" : $"fmt{format}";
        return size + (fps > 0 ? $"/{fps:0.###}fps" : "");
    }

    /// <summary>
    /// 由 BL 分辨率/帧率推算 DV level（Dolby "Dolby Vision Profiles and Levels" 的像素率分档，
    /// 与 tsMuxer hevcStreamReader.cpp::setDoViDescriptor 的 level 判定表一致）。
    /// </summary>
    public static int EstimateLevel(int width, int height, double fps)
    {
        if (width <= 0 || height <= 0 || fps <= 0) return -1;
        double pixelRate = width * (double)height * fps;
        if (width <= 1280 && pixelRate <= 22118400) return 1;
        if (width <= 1280 && pixelRate <= 27648000) return 2;
        if (width <= 1920 && pixelRate <= 49766400) return 3;
        if (width <= 2560 && pixelRate <= 62208000) return 4;
        if (width <= 3840 && pixelRate <= 124416000) return 5;
        if (width <= 3840 && pixelRate <= 199065600) return 6;
        if (width <= 3840 && pixelRate <= 248832000) return 7;
        if (width <= 3840 && pixelRate <= 398131200) return 8;
        if (width <= 3840 && pixelRate <= 497664000) return 9;
        if (width <= 3840 && pixelRate <= 995328000) return 10;
        if (width <= 7680 && pixelRate <= 995328000) return 11;
        if (width <= 7680 && pixelRate <= 1990656000) return 12;
        if (width <= 7680 && pixelRate <= 3981312000) return 13;
        return 13;
    }
}

// ============================================================ m2ts 扫描

/// <summary>一个被观察的视频 PID 的抽样统计。</summary>
public sealed class DvPidStats
{
    public ushort Pid { get; init; }
    public string Role { get; set; } = "";               // 主视频 / DV 增强层 / 次视频 / 其他视频
    public int StnDynamicRangeType { get; set; } = -1;   // STN/CLPI 标记的 drt（-1 = 未标记）
    public int StnVideoFormat { get; set; } = -1;
    public int StnFrameRate { get; set; } = -1;
    /// <summary>STN 里的 stream_coding_type（0x24=HEVC；其它编码的 VCL/首片标志统计不适用）。</summary>
    public byte StnCodingType { get; set; }
    /// <summary>不是 HEVC（0=未知按 HEVC 处理）：NAL 类型/首片标志/IRAP 统计对该流无意义。</summary>
    public bool NonHevc => StnCodingType != 0 && StnCodingType != 0x24;

    public long Records;
    public long PesCount;
    public long JunkPes;
    public long Pictures;
    public long IrapCount;
    public long VclCount;
    public long NalCount;
    public long EsBytes;
    public long SeiCount;

    public long RpuNalCount;
    public long RpuParsedOk;
    public long RpuParsedFail;
    public long RpuPesCount;
    public long RpuPtsCount;
    public long RpuFirstPts = -1;
    public long RpuLastPts = -1;

    public long PtsMin = -1;
    public long PtsMax = -1;
    public long PtsNonMonotonic;

    public DoviRpu? SampleRpu;
    public readonly List<string> RpuWarnings = new();
    public readonly List<string> Signatures = new();
    public string? FirstRpuError;

    public bool HasRpu => RpuNalCount > 0;

    public double DurationSeconds =>
        PtsMin >= 0 && PtsMax > PtsMin ? (PtsMax - PtsMin) / 90000.0 : 0;

    public void NoteRpu(DoviRpu rpu)
    {
        if (rpu.Error != null)
        {
            RpuParsedFail++;
            FirstRpuError ??= rpu.Error;
            return;
        }
        RpuParsedOk++;
        SampleRpu ??= rpu;
        var sig = rpu.Signature();
        if (Signatures.Count < 64 && !Signatures.Contains(sig)) Signatures.Add(sig);
        foreach (var w in rpu.Warnings)
            if (RpuWarnings.Count < 8 && !RpuWarnings.Contains(w)) RpuWarnings.Add(w);
    }
}

/// <summary>一次 m2ts 抽样扫描的结果。</summary>
public sealed class DvScanResult
{
    public string M2ts = "";
    public long TotalBytes;
    public long StartBytes;
    public long ScannedBytes;
    public long Records;
    public long SyncBad;
    public bool ReachedEof;
    public long ElapsedMilliseconds;
    public PmtSection? Pmt;
    public readonly List<string> PmtErrors = new();
    public readonly List<DoviConfigRecord> ConfigRecords = new();
    public readonly List<ushort> VideoPidsInPmt = new();
    public readonly Dictionary<ushort, DvPidStats> Pids = new();

    public DvPidStats? Primary => Pids.Values.FirstOrDefault(p => p.Role == "主视频");
    public DvPidStats? El => Pids.Values.FirstOrDefault(p => p.Role == "DV 增强层");
    public IEnumerable<DvPidStats> RpuCarriers => Pids.Values.Where(p => p.HasRpu);
    public long TotalRpus => Pids.Values.Sum(p => p.RpuNalCount);
    public long TotalRpuParsedOk => Pids.Values.Sum(p => p.RpuParsedOk);
    public long TotalRpuParsedFail => Pids.Values.Sum(p => p.RpuParsedFail);
    public long TotalPictures => Pids.Values.Sum(p => p.Pictures);
    public double ScanSeconds => ElapsedMilliseconds / 1000.0;
    public bool Sampled => ScannedBytes < TotalBytes;
}

/// <summary>
/// 直接扫 m2ts 抽样的 DV 扫描器：一次顺序读，按 PID 重组 PES（跳过 TS/自适应字段，支持 PES 头跨包），
/// 在每个 PES 的 ES 里找 NAL（起始码 0x000001），统计 VCL 首片（= 显示帧）、IRAP、NAL 62（RPU）
/// 并调用 <see cref="DoviRpuParser"/> 解析；同时收集第一个完整 PMT（含 ES_info 里的 DOVI descriptor）。
/// <para>只读、不落盘；<paramref name="maxBytes"/>&lt;=0 = 读到文件尾。</para>
/// </summary>
public static class M2tsDvScanner
{
    private const int RecordSize = 192;
    private const int RecordsPerChunk = 32768;                  // 6 MiB / 次
    private const int MaxPesBytes = 8 * 1024 * 1024;            // 单个 PES 上限（4K 一个 AU 通常 < 2 MB）

    public static DvScanResult Scan(string m2tsPath, ushort pmtPid, IEnumerable<ushort> watchPids,
                                    long startBytes, long maxBytes, CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        var res = new DvScanResult { M2ts = m2tsPath };
        var states = new Dictionary<ushort, PidState>();
        foreach (var pid in watchPids)
        {
            if (pid == 0 || states.ContainsKey(pid)) continue;
            var st = new PidState(pid);
            states[pid] = st;
            res.Pids[pid] = st.Stats;
        }
        var pmtAsm = new PmtAssembler(pmtPid, res);

        long total;
        try { total = new FileInfo(m2tsPath).Length; }
        catch { total = 0; }
        res.TotalBytes = total;
        if (total <= 0) throw new InvalidDataException($"读不到 m2ts 文件：{m2tsPath}");

        startBytes = Math.Clamp(startBytes, 0, Math.Max(0, total - 1));
        startBytes -= startBytes % RecordSize;        // 抽样起点必须对齐到 192 字节记录，否则整段错位
        res.StartBytes = startBytes;
        long limit = maxBytes <= 0 ? total : Math.Min(total, startBytes + maxBytes);

        var buffer = new byte[RecordsPerChunk * RecordSize];
        using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                      1 << 20, FileOptions.SequentialScan);
        fs.Seek(startBytes, SeekOrigin.Begin);
        long pos = startBytes;

        while (pos < limit && !token.IsCancellationRequested)
        {
            int want = (int)Math.Min(buffer.Length, limit - pos);
            int read = 0;
            while (read < want)
            {
                int n = fs.Read(buffer, read, want - read);
                if (n <= 0) break;
                read += n;
            }
            int whole = read / RecordSize;
            if (whole == 0) break;
            for (int i = 0; i < whole; i++)
            {
                int o = i * RecordSize;
                res.Records++;
                if (buffer[o + 4] != 0x47) { res.SyncBad++; continue; }
                int pid = ((buffer[o + 5] & 0x1F) << 8) | buffer[o + 6];
                int afc = (buffer[o + 7] >> 4) & 0x03;
                if (afc == 0 || afc == 2) continue;
                int start = 8;
                if (afc == 3) start += 1 + buffer[o + 8];
                if (start >= RecordSize) continue;
                bool pusi = (buffer[o + 5] & 0x40) != 0;
                int payLen = RecordSize - start;

                pmtAsm.Feed(pid, buffer, o + start, payLen, pusi, states);

                if (!states.TryGetValue((ushort)pid, out var st)) continue;
                st.Stats.Records++;
                if (pusi)
                {
                    st.FinishPes();
                    st.BeginPes();
                }
                else if (!st.HasPesStart)
                {
                    continue;                       // 还没见到 PES 起点：等到下一个 PUSI 再算
                }
                st.Append(buffer, o + start, payLen);
            }
            pos += (long)whole * RecordSize;
            if (read < whole * RecordSize) break;
        }

        res.ReachedEof = pos >= total;
        if (res.ReachedEof)
        {
            // 只有读到文件尾才收尾最后一个 PES：抽样截断时丢弃半个 PES（避免半条 RPU/半帧把覆盖率算成缺口）
            foreach (var st in states.Values) st.FinishPes();
        }
        res.ScannedBytes = Math.Min(pos, limit) - startBytes;
        res.ElapsedMilliseconds = sw.ElapsedMilliseconds;
        return res;
    }

    /// <summary>一个观察 PID 的 PES 重组与统计状态机（PES 头跨包也支持：先整段攒完再解析）。</summary>
    private sealed class PidState
    {
        private byte[] _buf = new byte[256 * 1024];
        private int _len;
        private long _lastPts = -1;
        private bool _pesHasRpu;

        public ushort Pid { get; }
        public DvPidStats Stats { get; }
        /// <summary>是否已经见到过 PES 起点（PUSI）——没见到之前的续包不进入缓冲。</summary>
        public bool HasPesStart { get; private set; }

        public PidState(ushort pid)
        {
            Pid = pid;
            Stats = new DvPidStats { Pid = pid };
        }

        public void BeginPes() => HasPesStart = true;

        public void Append(byte[] src, int off, int count)
        {
            if (count <= 0) return;
            if (_len + count > MaxPesBytes)
            {
                _len = 0;                     // 异常大 PES：丢弃，避免无限增长
                HasPesStart = false;
                return;
            }
            if (_len + count > _buf.Length)
            {
                int cap = _buf.Length;
                while (cap < _len + count) cap = Math.Min(MaxPesBytes, cap * 2);
                Array.Resize(ref _buf, cap);
            }
            Buffer.BlockCopy(src, off, _buf, _len, count);
            _len += count;
        }

        /// <summary>
        /// 结束当前 PES 并统计。抽样边界截断的半个 PES 不调用（半条 RPU/半帧会把覆盖率误算成缺口）。
        /// </summary>
        public void FinishPes()
        {
            int len = _len;
            _len = 0;
            if (!HasPesStart) return;
            HasPesStart = false;
            if (len < 9) return;
            var b = _buf;

            int sc = FindStartCode(b, 0, len);
            if (sc < 0 || sc + 9 > len) { Stats.JunkPes++; return; }

            bool ptsPresent = (b[sc + 7] & 0x80) != 0;
            int hdrLen = b[sc + 8];
            int esStart = sc + 9 + hdrLen;
            int pesLen = (b[sc + 4] << 8) | b[sc + 5];
            int esEnd = pesLen > 0 ? Math.Min(len, sc + 6 + pesLen) : len;
            if (esStart >= esEnd) { Stats.JunkPes++; return; }

            long pts = -1;
            if (ptsPresent && sc + 14 <= len)
            {
                int h = sc + 9;
                pts = ((long)(b[h] & 0x0E) << 29)
                    | ((long)b[h + 1] << 22)
                    | ((long)(b[h + 2] & 0xFE) << 14)
                    | ((long)b[h + 3] << 7)
                    | ((long)(b[h + 4] & 0xFE) >> 1);
            }

            Stats.PesCount++;
            Stats.EsBytes += esEnd - esStart;
            if (pts >= 0)
            {
                if (Stats.PtsMin < 0 || pts < Stats.PtsMin) Stats.PtsMin = pts;
                if (pts > Stats.PtsMax) Stats.PtsMax = pts;
                if (_lastPts >= 0 && pts < _lastPts) Stats.PtsNonMonotonic++;
                _lastPts = pts;
            }

            _pesHasRpu = false;
            ScanEs(b, esStart, esEnd);
            if (_pesHasRpu)
            {
                Stats.RpuPesCount++;
                if (pts >= 0)
                {
                    Stats.RpuPtsCount++;
                    if (Stats.RpuFirstPts < 0) Stats.RpuFirstPts = pts;
                    Stats.RpuLastPts = pts;
                }
            }
        }

        private void ScanEs(byte[] b, int esStart, int esEnd)
        {
            int i = esStart;
            while (i + 3 < esEnd)
            {
                int sc = FindStartCode(b, i, esEnd);
                if (sc < 0) break;
                int nal = sc + 3;
                int next = FindStartCode(b, nal, esEnd);
                int end = next < 0 ? esEnd : next;
                if (nal + 1 >= end) { i = end; continue; }

                Stats.NalCount++;
                int type = (b[nal] >> 1) & 0x3F;
                if (type <= 31)
                {
                    Stats.VclCount++;
                    if (type is >= 16 and <= 21) Stats.IrapCount++;
                    if (nal + 2 < end && (b[nal + 2] & 0x80) != 0) Stats.Pictures++;
                }
                else if (type == 62)
                {
                    Stats.RpuNalCount++;
                    _pesHasRpu = true;              // 坏 RPU 也算“该帧带了 RPU NAL”，供一致性统计
                    var payload = new byte[end - (nal + 2)];
                    Buffer.BlockCopy(b, nal + 2, payload, 0, payload.Length);
                    Stats.NoteRpu(DoviRpuParser.Parse(payload));
                }
                else if (type == 39)
                {
                    Stats.SeiCount++;
                }
                i = end;
            }
        }
    }

    /// <summary>收集第一个完整 PMT（支持跨包），并解析 ES_info 里的 DOVI descriptor（tag 0xB0）。</summary>
    private sealed class PmtAssembler
    {
        private readonly ushort _pid;
        private readonly DvScanResult _res;
        private byte[]? _sec;
        private int _total;
        private int _have;

        public PmtAssembler(ushort pid, DvScanResult res)
        {
            _pid = pid;
            _res = res;
        }

        public void Feed(int pid, byte[] buf, int off, int count, bool pusi,
                         Dictionary<ushort, PidState> states)
        {
            if (pid != _pid || _res.Pmt != null || count <= 0) return;
            if (pusi)
            {
                int p = off;
                int ptr = buf[p];
                p += 1 + ptr;
                if (p + 3 > off + count) return;
                if (buf[p] != 0x02) return;
                int secLen = ((buf[p + 1] & 0x0F) << 8) | buf[p + 2];
                int total = 3 + secLen;
                if (total < 12 || total > 4096)
                {
                    _res.PmtErrors.Add($"PMT section_length={secLen} 非法");
                    return;
                }
                _sec = new byte[total];
                _total = total;
                int avail = off + count - p;
                _have = Math.Min(total, avail);
                Buffer.BlockCopy(buf, p, _sec, 0, _have);
                if (_have >= _total) Complete(states);
            }
            else if (_sec != null)
            {
                int n = Math.Min(_total - _have, count);
                Buffer.BlockCopy(buf, off, _sec, _have, n);
                _have += n;
                if (_have >= _total) Complete(states);
            }
        }

        private void Complete(Dictionary<ushort, PidState> states)
        {
            var sec = _sec;
            _sec = null;
            _have = 0;
            if (sec == null) return;
            if (!PmtSection.TryParse(sec, out var pmt, out var err) || pmt == null)
            {
                _res.PmtErrors.Add("PMT 解析失败：" + err);
                return;
            }
            _res.Pmt = pmt;
            foreach (var e in pmt.Entries)
            {
                if (PmtSection.IsVideoStreamType(e.StreamType))
                {
                    if (!_res.VideoPidsInPmt.Contains(e.Pid)) _res.VideoPidsInPmt.Add(e.Pid);
                    if (!states.ContainsKey(e.Pid))
                    {
                        // PMT 后来才发现的新视频 PID：从现在起继续扫描（统计从发现点开始）
                        var st = new PidState(e.Pid);
                        states[e.Pid] = st;
                        _res.Pids[e.Pid] = st.Stats;
                    }
                }
                CollectDoviDescriptors(e);
            }
        }

        private void CollectDoviDescriptors(PmtEntry e)
        {
            var info = e.EsInfo;
            int p = 0;
            while (p + 2 <= info.Length)
            {
                byte tag = info[p];
                int len = info[p + 1];
                if (p + 2 + len > info.Length) break;
                if (tag == 0xB0 && len >= 5)
                {
                    var payload = new byte[len];
                    Buffer.BlockCopy(info, p + 2, payload, 0, len);
                    if (DoviConfigRecord.TryParsePayload(payload,
                            $"PMT ES_info / PID 0x{e.Pid:X4}", out var rec, out _) && rec != null)
                    {
                        if (!_res.ConfigRecords.Any(x => x.SameAs(rec))) _res.ConfigRecords.Add(rec);
                    }
                }
                p += 2 + len;
            }
        }
    }

    /// <summary>在 [start,end) 里找 0x00 0x00 0x01 的位置（找不到返回 -1）。</summary>
    public static int FindStartCode(byte[] b, int start, int end)
    {
        if (end > b.Length) end = b.Length;
        int i = Math.Max(0, start);
        int stop = end - 3;
        for (; i <= stop; i++)
            if (b[i] == 0 && b[i + 1] == 0 && b[i + 2] == 1) return i;
        return -1;
    }
}

// ============================================================ 体检

public enum DvStatus { Ok, Warning, Error, Na }

/// <summary>DV 体检的一项结论。</summary>
public sealed class DvCheckItem
{
    public string Category = "";
    public DvStatus Status = DvStatus.Na;
    public string Summary = "";
    public readonly List<string> Details = new();

    public string Symbol => Status switch
    {
        DvStatus.Ok => "✓",
        DvStatus.Warning => "⚠",
        DvStatus.Error => "✗",
        _ => "—",
    };
}

/// <summary>DV 体检选项。</summary>
public sealed class DvCheckOptions
{
    /// <summary>指定播放列表（绝对路径）；为空时用 <see cref="PlaylistName"/> 或自动挑主播放列表。</summary>
    public string? PlaylistPath;
    /// <summary>指定播放列表名（如 00001.mpls，相对 BDMV\PLAYLIST）。</summary>
    public string? PlaylistName;
    /// <summary>抽样字节数（默认 32 MB）；&lt;=0 或 <see cref="Deep"/> = true 时整片全量扫描。</summary>
    public long SampleBytes = 32L << 20;
    /// <summary>抽样起点（字节，默认 0）。</summary>
    public long StartBytes;
    public bool Deep;
    public int MaxDetailLines = 40;
}

/// <summary>DV 体检结果（可渲染成人类可读报告）。</summary>
public sealed class DvCheckReport
{
    public string Title = "";
    public string BdmvPath = "";
    public string MplsName = "";
    public string ClipName = "";
    public bool IsDolbyVision;
    public readonly List<DvCheckItem> Items = new();
    public int Errors, Warnings;
    public string Verdict = "";
    public string? FatalError;
    public bool Sampled;
    public long ScannedBytes, TotalBytes;
    public double VideoSeconds;
    public double ElapsedSeconds;
    public DvScanResult? Scan;
    public DoviConfigRecord? ConfigRecord;

    public void Recount()
    {
        Errors = Items.Count(i => i.Status == DvStatus.Error);
        Warnings = Items.Count(i => i.Status == DvStatus.Warning);
    }

    public DvCheckItem? Item(string category) => Items.FirstOrDefault(i => i.Category == category);
}

/// <summary>
/// Dolby Vision 体检（<c>--dvcheck</c>）：盘级标记（MPLS STN 的 DV 流条目 / 视频 dynamic_range_type /
/// 3.5 静态元数据 / PMT 的 DOVI descriptor）+ 流内 RPU（HEVC NAL 62）扫描 + 增强层（EL）一致性校验。
/// 全部只读；默认只抽主播放列表对应 clip 的开头一段（网盘/大盘友好），--deep 才整片全量。
/// </summary>
public static class DvCheck
{
    private const int NoMarkerSampleBytes = 8 << 20;

    /// <summary>便宜地判断一张盘是否有 DV 迹象（不读 m2ts）：STN 有 DV 流条目或任一视频流 drt=2。</summary>
    public static bool LooksLikeDv(IEnumerable<Playlist> playlists, out string reason)
    {
        reason = "";
        foreach (var pl in playlists)
            foreach (var pi in pl.PlayItems)
                foreach (var s in pi.Streams)
                {
                    if (s.Kind == "DV 增强层")
                    {
                        reason = $"{pl.Name}：STN 声明 DV 增强层流（PID 0x{s.Pid:X4}）";
                        return true;
                    }
                    if (s.DynamicRangeType == 2)
                    {
                        reason = $"{pl.Name}：STN 视频流 dynamic_range_type=2（Dolby Vision）";
                        return true;
                    }
                }
        return false;
    }

    /// <summary>`--dvcheck` 入口：<paramref name="path"/> 可以是盘根 / BDMV / ISO 挂载目录。</summary>
    public static DvCheckReport Run(string path, DvCheckOptions? opt = null, Action<string>? log = null)
    {
        opt ??= new DvCheckOptions();
        var sw = Stopwatch.StartNew();
        var report = new DvCheckReport { BdmvPath = path, Title = "[" + SafeName(path) + "]" };
        string? bdmv;
        try { bdmv = Bdmv.Resolve(path); }
        catch { bdmv = null; }
        if (bdmv == null)
        {
            report.FatalError = $"找不到 BDMV 目录（缺少 PLAYLIST 子目录）：{path}";
            report.Verdict = "不可检查：没有 BDMV 结构";
            report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return report;
        }
        report.BdmvPath = bdmv;

        Playlist? playlist;
        string mplsPath;
        try
        {
            (playlist, mplsPath) = ResolvePlaylist(bdmv, opt, log);
        }
        catch (Exception ex)
        {
            report.FatalError = "选择播放列表失败：" + ex.Message;
            report.Verdict = "不可检查：播放列表无法解析";
            report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return report;
        }
        if (playlist == null)
        {
            report.FatalError = "PLAYLIST 里没有可用的播放列表";
            report.Verdict = "不可检查：没有播放列表";
            report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return report;
        }
        var r = RunPrepared(bdmv, playlist, mplsPath, opt, log);
        r.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        return r;
    }

    /// <summary>
    /// 已解析好播放列表时的入口（<c>--check</c> 复用 <see cref="DiscCheck"/> 的上下文，避免重复枚举）。
    /// </summary>
    public static DvCheckReport RunPrepared(string bdmvDir, Playlist playlist, string mplsPath,
                                            DvCheckOptions opt, Action<string>? log = null)
    {
        var report = new DvCheckReport
        {
            BdmvPath = bdmvDir,
            MplsName = Path.GetFileName(mplsPath),
            Title = "[" + SafeName(bdmvDir) + "]",
        };
        var sw = Stopwatch.StartNew();
        try
        {
            Analyze(report, bdmvDir, playlist, mplsPath, opt, log);
        }
        catch (Exception ex)
        {
            report.FatalError = ex.Message;
            report.Items.Add(new DvCheckItem
            {
                Category = "体检",
                Status = DvStatus.Error,
                Summary = "检查异常：" + ex.Message,
            });
            log?.Invoke("[DV 体检] 异常：" + ex.Message);
        }
        report.Recount();
        if (report.Verdict.Length == 0) report.Verdict = MakeVerdict(report);
        report.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        return report;
    }

    // ---------------------------------------------------------------- 主流程

    private static void Analyze(DvCheckReport report, string bdmvDir, Playlist pl, string mplsPath,
                                DvCheckOptions opt, Action<string>? log)
    {
        report.MplsName = Path.GetFileName(mplsPath);
        var pi = pl.PlayItems.FirstOrDefault(p => p.Streams.Any(s => s.Kind == "主视频"))
                 ?? pl.PlayItems.FirstOrDefault();
        if (pi == null)
        {
            report.Items.Add(new DvCheckItem
            {
                Category = "盘级标记",
                Status = DvStatus.Error,
                Summary = $"{report.MplsName} 没有 PlayItem",
            });
            report.Verdict = "不可检查：播放列表没有 PlayItem";
            return;
        }
        report.ClipName = pi.Clip;

        var primary = pi.Streams.Where(s => s.Kind == "主视频").ToList();
        var dvStreams = pi.Streams.Where(s => s.Kind == "DV 增强层").ToList();
        var secondary = pi.Streams.Where(s => s.Kind == "次视频").ToList();

        // ---- 3.5 扩展块（HDR 静态元数据；不含 DV 配置字段，见 DvStaticMetadataParser 注释）
        List<DvStaticMetadataEntry>? staticEntries = null;
        string? staticError = null;
        try
        {
            var mplsBytes = File.ReadAllBytes(mplsPath);
            var ext = MplsExtensionData.Parse(mplsBytes);
            var blk = ext?.Find(3, 5);
            if (blk != null)
            {
                if (!DvStaticMetadataParser.TryParse(ext!.BlockBytes(mplsBytes, blk), out var entries, out staticError))
                    staticEntries = null;
                else staticEntries = entries;
            }
        }
        catch (Exception ex)
        {
            staticError = ex.Message;
        }

        // ---- CLPI ProgramInfo 里的视频流属性（drt 交叉校验）
        var clpiDrt = new Dictionary<ushort, (int Drt, int Format, int Rate)>();
        string? clpiDrtError = null;
        var clpiPath = Path.Combine(bdmvDir, "CLIPINF", pi.Clip + ".clpi");
        ushort pmtPid = 0x0100;
        try
        {
            if (File.Exists(clpiPath))
            {
                var clpi = ClpiFile.Parse(clpiPath);
                pmtPid = ClpiFile.ReadPmtPid(clpiPath);
                if (pmtPid == 0) pmtPid = 0x0100;
                foreach (var seq in clpi.Programs)
                    foreach (var s in seq.Streams)
                    {
                        if (!ClpiFile.IsVideoCoding(s.Coding)) continue;
                        var attr = ClpiVideoAttributes(clpi.Bytes, s);
                        if (attr.HasValue) clpiDrt.TryAdd(s.Pid, attr.Value);
                    }
            }
            else clpiDrtError = "CLPI 不存在";
        }
        catch (Exception ex)
        {
            clpiDrtError = "CLPI 解析失败：" + ex.Message;
        }

        // ---- m2ts 扫描
        var m2tsPath = Path.Combine(bdmvDir, "STREAM", pi.Clip + ".m2ts");
        if (!File.Exists(m2tsPath))
        {
            report.Items.Add(new DvCheckItem
            {
                Category = "盘级标记",
                Status = DvStatus.Error,
                Summary = $"STREAM 里找不到 {pi.Clip}.m2ts",
            });
            report.Verdict = "不可检查：主 clip 不存在";
            return;
        }

        var watchPids = primary.Concat(dvStreams).Concat(secondary).Select(s => s.Pid)
                               .Where(p => p > 0).Distinct().ToArray();
        bool markerDv = dvStreams.Count > 0
                        || primary.Any(s => s.DynamicRangeType == 2)
                        || staticEntries?.Any(e => e.DynamicRangeType == 2) == true;

        long sampleBytes;
        if (opt.Deep || opt.SampleBytes <= 0) sampleBytes = 0;
        else sampleBytes = markerDv ? opt.SampleBytes : Math.Min(opt.SampleBytes, NoMarkerSampleBytes);

        log?.Invoke($"[DV 体检] {report.MplsName} → {pi.Clip}.m2ts（{(sampleBytes <= 0 ? "整片全量" : $"抽样 {sampleBytes / 1024.0 / 1024.0:F0} MB")}）");
        var scan = M2tsDvScanner.Scan(m2tsPath, pmtPid, watchPids, opt.StartBytes, sampleBytes);
        report.Scan = scan;
        report.Sampled = scan.Sampled;
        report.ScannedBytes = scan.ScannedBytes;
        report.TotalBytes = scan.TotalBytes;
        report.ConfigRecord = scan.ConfigRecords.FirstOrDefault();

        // 角色 + STN/CLPI 属性
        foreach (var s in primary) if (scan.Pids.TryGetValue(s.Pid, out var st)) ApplyStn(st, s, clpiDrt);
        foreach (var s in dvStreams) if (scan.Pids.TryGetValue(s.Pid, out var st)) ApplyStn(st, s, clpiDrt);
        foreach (var s in secondary) if (scan.Pids.TryGetValue(s.Pid, out var st)) ApplyStn(st, s, clpiDrt);
        foreach (var st in scan.Pids.Values)
            if (st.Role.Length == 0) st.Role = "其他视频";

        var rpuCarriers = scan.RpuCarriers.ToList();
        var rpuSample = rpuCarriers.Select(p => p.SampleRpu).FirstOrDefault(x => x != null);
        bool streamDv = rpuCarriers.Count > 0;
        bool markerDv2 = markerDv || scan.ConfigRecords.Count > 0;

        report.IsDolbyVision = markerDv2 || streamDv;
        report.VideoSeconds = (scan.Primary ?? scan.Pids.Values.FirstOrDefault(p => p.Pictures > 0))?.DurationSeconds ?? 0;

        BuildMarkerItem(report, pl, pi, primary, dvStreams, staticEntries, staticError,
                        clpiDrt, clpiDrtError, scan, rpuSample, streamDv);
        BuildCoverageItem(report, scan, markerDv2);
        BuildRpuParamItem(report, scan);
        BuildElItem(report, scan, dvStreams, rpuSample, markerDv2);
        BuildConsistencyItem(report, scan, markerDv2, dvStreams, primary, clpiDrt, staticEntries, rpuSample);

        report.Recount();
        report.Verdict = MakeVerdict(report);
    }

    private static void ApplyStn(DvPidStats st, StreamEntry s,
                                 Dictionary<ushort, (int Drt, int Format, int Rate)> clpiDrt)
    {
        st.Role = s.Kind;
        st.StnDynamicRangeType = s.DynamicRangeType;
        st.StnVideoFormat = s.RawFormat;
        st.StnFrameRate = s.RawRate;
        st.StnCodingType = s.CodingType;
        if (st.StnDynamicRangeType < 0 && clpiDrt.TryGetValue(s.Pid, out var c))
        {
            st.StnDynamicRangeType = c.Drt;
            if (st.StnVideoFormat < 0) st.StnVideoFormat = c.Format;
            if (st.StnFrameRate < 0) st.StnFrameRate = c.Rate;
        }
    }

    private static (int Drt, int Format, int Rate)? ClpiVideoAttributes(byte[] b, ClpiFile.ProgramStream s)
    {
        // CLPI StreamCodingInfo（libbluray clpi_parse.c::_parse_stream_attr）：
        // coding_type(8) → format(4)/rate(4) → aspect(4)/reserved(2)/oc(1)/cr(1) →
        // drt(4)/color_space(4) → hdr_plus(1)/reserved(7)
        if (s.Coding != 0x24 && s.Coding != 0x1B && s.Coding != 0x02 && s.Coding != 0x01
            && s.Coding != 0xEA && s.Coding != 0x20) return null;
        int attr = s.CodingOffset + 1;
        if (attr + 3 > b.Length) return null;
        int fmt = b[attr] >> 4;
        int rate = b[attr] & 0x0F;
        int drt = s.Coding == 0x24 ? b[attr + 2] >> 4 : -1;
        return (drt, fmt, rate);
    }

    // ---------------------------------------------------------------- 各项

    private static void BuildMarkerItem(DvCheckReport report, Playlist pl, PlayItem pi,
                                        List<StreamEntry> primary, List<StreamEntry> dvStreams,
                                        List<DvStaticMetadataEntry>? staticEntries, string? staticError,
                                        Dictionary<ushort, (int Drt, int Format, int Rate)> clpiDrt,
                                        string? clpiDrtError, DvScanResult scan, DoviRpu? rpu, bool streamDv)
    {
        var item = new DvCheckItem { Category = "盘级标记" };
        item.Details.Add($"播放列表：{report.MplsName}，{pl.PlayItems.Count} 个 PlayItem，主 clip {pi.Clip}");
        item.Details.Add($"主 clip：{scan.Pmt?.Entries.Count ?? 0} 条 PMT 流，"
                         + $"{DvCheck.HumanBytes(scan.TotalBytes)}（{scan.TotalBytes / 192:N0} 条 192 字节记录）");

        foreach (var s in primary)
            item.Details.Add($"STN 主视频 PID 0x{s.Pid:X4}：{DvText.VideoSizeText(s.RawFormat, s.RawRate)}，"
                             + $"dynamic_range_type={DrtText(s.DynamicRangeType, s.CodingType)}");
        if (primary.Count == 0) item.Details.Add("⚠ STN 里没有主视频流");
        foreach (var s in dvStreams)
            item.Details.Add($"STN DV 增强层 PID 0x{s.Pid:X4}：{DvText.VideoSizeText(s.RawFormat, s.RawRate)}，"
                             + $"dynamic_range_type={DrtText(s.DynamicRangeType, s.CodingType)}");
        if (dvStreams.Count == 0)
            item.Details.Add("STN 没有 DV 增强层流条目（number_of_DolbyVision_video_stream_entries=0）");

        // 3.5 静态元数据
        if (staticEntries is { Count: > 0 })
        {
            for (int i = 0; i < staticEntries.Count && i < 3; i++)
                item.Details.Add($"3.5 静态元数据[{i}]（HDR）：{staticEntries[i].Text}");
        }
        else if (staticEntries != null)
        {
            item.Details.Add("3.5 静态元数据块存在，但条目数为 0（空块）");
        }
        else if (staticError != null)
        {
            item.Details.Add("⚠ 3.5 静态元数据块解析失败：" + staticError);
        }
        else
        {
            item.Details.Add("MPLS 没有 3.5 静态元数据扩展块");
        }
        item.Details.Add("说明：MPLS 3.5 只有 HDR 静态元数据（libbluray _parse_static_metadata，28 字节/条），"
                         + "不含 dv_profile/dv_level/rpu_present_flag；盘级 DV 由 STN 的 DV 流条目 + 视频属性 drt=2 表达，"
                         + "DV 配置记录（DOVI descriptor 0xB0）是 PMT 的 ES descriptor（UHD BD 通常不写）。");

        // CLPI 交叉
        if (clpiDrt.Count > 0)
        {
            var parts = clpiDrt.Select(kv => $"0x{kv.Key:X4} drt={(kv.Value.Drt >= 0 ? kv.Value.Drt.ToString() : "未标注")}"
                                             + $"（{(kv.Value.Drt >= 0 ? DvText.DynamicRangeText(kv.Value.Drt) : "—")}，"
                                             + $"{DvText.VideoSizeText(kv.Value.Format, kv.Value.Rate)}）");
            item.Details.Add("CLPI ProgramInfo：" + string.Join("、", parts));
        }
        else
        {
            item.Details.Add("CLPI ProgramInfo 无视频流属性" + (clpiDrtError != null ? $"（{clpiDrtError}）" : "") + "，跳过 drt 交叉校验");
        }

        // PMT DOVI 配置记录
        if (scan.ConfigRecords.Count > 0)
        {
            foreach (var rec in scan.ConfigRecords.Take(4))
                item.Details.Add($"DOVI 配置记录（{rec.Source}）：{rec.Text}");
        }
        else
        {
            item.Details.Add("PMT ES_info 里没有 DOVI 配置记录（descriptor tag 0xB0）——UHD BD 零售盘常见形态");
        }

        bool markerDv = dvStreams.Count > 0
                        || primary.Any(s => s.DynamicRangeType == 2)
                        || staticEntries?.Any(e => e.DynamicRangeType == 2) == true
                        || scan.ConfigRecords.Count > 0;
        if (!markerDv && !streamDv)
        {
            item.Status = DvStatus.Na;
            item.Summary = "未检测到 DV 盘级标记（STN/3.5/PMT 均无）";
            report.Items.Add(item);
            return;
        }

        int primaryDrt = primary.Select(s => s.DynamicRangeType).FirstOrDefault(d => d >= 0);
        if (primaryDrt < 0 && clpiDrt.Count > 0) primaryDrt = clpiDrt.Values.First().Drt;

        var cfg = scan.ConfigRecords.FirstOrDefault();
        int profile = cfg?.DvProfile ?? rpu?.Profile ?? 0;
        int level = cfg?.DvLevel ?? -1;
        if (level < 0)
        {
            var fmt = primary.FirstOrDefault()?.RawFormat ?? 0;
            int rate = primary.FirstOrDefault()?.RawRate ?? 0;
            var (w, h) = DvText.VideoSize(fmt);
            level = DvText.EstimateLevel(w, h, DvText.FrameRate(rate));
        }
        bool blPresent = primary.Count > 0 || (cfg?.BlPresentFlag ?? false);
        bool elPresent = dvStreams.Count > 0 || (cfg?.ElPresentFlag ?? false);
        bool rpuPresent = streamDv || (cfg?.RpuPresentFlag ?? false);
        int compat = cfg?.DvBlSignalCompatibilityId
                     ?? (primaryDrt >= 0 ? DvText.CompatibilityIdFromDrt(primaryDrt) : -1);
        string layerText = profile switch
        {
            7 => "双层 BL+EL",
            8 => "单层 BL+RPU",
            5 => "单层 BL+RPU（IPTPQc2）",
            4 => "双层 BL+EL（12bit）",
            _ => rpu == null ? "（profile 未知，盘级未标注）" : $"profile {profile}",
        };
        string elType = rpu?.ElType is { Length: > 0 } t ? $"，{t}" : "";
        string levelText = cfg != null ? $"level {level}" : $"level {level}（按 BL 分辨率/帧率推算）";
        string compatText = compat switch
        {
            -1 => "未标注",
            0 => "无（仅 DV）",
            1 => "HDR10",
            2 => "SDR",
            4 => "HLG",
            _ => $"compat{compat}",
        };

        int warn = 0;
        if (dvStreams.Count > 1)
        {
            warn++;
            item.Details.Add($"⚠ STN 声明了 {dvStreams.Count} 条 DV 增强层流（通常只有 1 条）");
        }
        foreach (var s in dvStreams)
            if (s.DynamicRangeType >= 0 && s.DynamicRangeType != 2)
            {
                warn++;
                item.Details.Add($"⚠ DV 增强层 PID 0x{s.Pid:X4} 的 dynamic_range_type={s.DynamicRangeType}（Dolby Vision 应为 2）");
            }
        foreach (var s in primary.Concat(dvStreams))
        {
            if (s.DynamicRangeType < 0 || !clpiDrt.TryGetValue(s.Pid, out var c) || c.Drt < 0) continue;
            if (c.Drt != s.DynamicRangeType)
            {
                warn++;
                item.Details.Add($"⚠ PID 0x{s.Pid:X4} 的 drt：STN={s.DynamicRangeType} / CLPI={c.Drt} 不一致");
            }
        }
        if (staticEntries is { Count: > 0 } && primaryDrt >= 0
            && staticEntries[0].DynamicRangeType != primaryDrt)
        {
            warn++;
            item.Details.Add($"⚠ 3.5 静态元数据 drt={staticEntries[0].DynamicRangeType} 与 STN 主视频 drt={primaryDrt} 不一致");
        }

        item.Status = warn > 0 ? DvStatus.Warning : DvStatus.Ok;
        item.Summary = $"profile {profile}（{layerText}{elType}），{levelText}，"
                       + $"RPU={(rpuPresent ? 1 : 0)} EL={(elPresent ? 1 : 0)} BL={(blPresent ? 1 : 0)}，兼容标记 {compatText}";
        report.Items.Add(item);
    }

    private static void BuildCoverageItem(DvCheckReport report, DvScanResult scan, bool markerDv)
    {
        var item = new DvCheckItem { Category = "RPU 覆盖" };
        int rpus = (int)scan.TotalRpus;
        foreach (var st in scan.Pids.Values.OrderBy(p => p.Role == "主视频" ? 0 : p.Role == "DV 增强层" ? 1 : 2))
        {
            if (st.Records == 0) continue;
            if (st.NonHevc)
            {
                item.Details.Add($"{st.Role} 0x{st.Pid:X4}：抽样 {st.PesCount:N0} 个 PES"
                                 + $"（0x{st.StnCodingType:X2} 非 HEVC，NAL 类型/帧计数不适用）");
                continue;
            }
            string rpuText = st.RpuNalCount == 0
                ? "未发现 RPU（NAL 62）"
                : $"RPU {st.RpuNalCount:N0} 个（解析成功 {st.RpuParsedOk:N0}，CRC 通过 {st.RpuParsedOk:N0}/{st.RpuParsedOk + st.RpuParsedFail:N0}）";
            item.Details.Add($"{st.Role} 0x{st.Pid:X4}：抽样 {st.PesCount:N0} 个 PES / {st.Pictures:N0} 帧"
                             + $"（IRAP {st.IrapCount:N0} 个），{rpuText}");
        }
        if (scan.Pmt != null)
            item.Details.Add($"PMT：{scan.Pmt.Entries.Count} 条流，视频 PID "
                             + string.Join("、", scan.VideoPidsInPmt.Select(p => $"0x{p:X4}")));
        else if (scan.PmtErrors.Count > 0)
            item.Details.Add("⚠ PMT：" + scan.PmtErrors[0]);
        if (scan.Sampled)
            item.Details.Add("说明：抽样末尾被截断的半个 PES 不计入（避免半条 RPU/半帧影响覆盖率）");

        var primary = scan.Primary ?? scan.Pids.Values.FirstOrDefault(p => p.Pictures > 0 && !p.NonHevc);
        var carrier = scan.RpuCarriers.FirstOrDefault();
        // 覆盖率的分母取「RPU 所在 PID 的显示帧数」（RPU 与视频帧同 PID 时最准确，例如 profile 7 的 RPU 在 EL 流）；
        // 该 PID 数不到帧时才退回主视频帧数。非 HEVC 流的首片标志不可解析，跳过。
        long frames = carrier != null && !carrier.NonHevc && carrier.Pictures > 0
            ? carrier.Pictures
            : primary != null && !primary.NonHevc ? primary.Pictures : 0;
        if (carrier != null && primary != null && !carrier.NonHevc && carrier.Pictures > 0)
            item.Details.Add($"帧计数基准：RPU 所在 PID 0x{carrier.Pid:X4}（{carrier.Role}）首片标志 {carrier.Pictures:N0} 帧"
                             + (carrier.DurationSeconds > 0 ? $"（{carrier.DurationSeconds:F2} s）" : "")
                             + $"；主视频 0x{primary.Pid:X4} {(primary.NonHevc ? "非 HEVC" : primary.Pictures.ToString("N0") + " 帧")}");
        else if (primary != null && !primary.NonHevc && primary.Pictures > 0)
            item.Details.Add($"帧计数基准：主视频 0x{primary.Pid:X4}，首片标志 {primary.Pictures:N0} 帧"
                             + (primary.DurationSeconds > 0 ? $"（{primary.DurationSeconds:F2} s）" : ""));
        else if (primary != null)
            item.Details.Add("帧计数：主视频 0" + (primary.NonHevc
                ? $"x{primary.Pid:X4} 不是 HEVC（0x{primary.StnCodingType:X2}），首片标志无法解析，跳过帧统计"
                : $"x{primary.Pid:X4} 抽样内没有可识别的帧"));

        if (rpus == 0)
        {
            if (markerDv)
            {
                item.Status = DvStatus.Error;
                item.Summary = "盘级标记了 DV，但抽样范围内没有 RPU（NAL type 62）";
                item.Details.Add("✗ 可能原因：RPU 在未抽样的区段 / 被剥掉 / 实为 HDR10 兼容层重封装");
            }
            else
            {
                item.Status = DvStatus.Na;
                item.Summary = "无 RPU（该盘不是 Dolby Vision）";
            }
            report.Items.Add(item);
            return;
        }

        double pct = frames > 0 ? rpus * 100.0 / frames : 0;
        string pctText = frames > 0 ? $"{pct:F1}%" : "未知";
        if (carrier != null) item.Details.Add($"RPU 所在 PID：0x{carrier.Pid:X4}（{carrier.Role}）");
        if (frames > 0 && rpus >= frames)
        {
            item.Status = DvStatus.Ok;
            item.Summary = $"{frames:N0} 帧中 {rpus:N0} 帧带 RPU（{pctText}）";
        }
        else if (frames > 0)
        {
            item.Status = pct >= 90 ? DvStatus.Warning : DvStatus.Error;
            item.Summary = $"{frames:N0} 帧中 {rpus:N0} 帧带 RPU（{pctText}，缺 {frames - rpus:N0} 帧）";
            item.Details.Add($"⚠ RPU 数量少于帧数：缺 {frames - rpus:N0} 帧（DV 盘应每帧一条 RPU）");
        }
        else
        {
            item.Status = DvStatus.Warning;
            item.Summary = $"RPU {rpus:N0} 个（抽样内没数到显示帧，无法算覆盖率）";
        }
        if (primary != null && carrier != null && primary.PtsMin >= 0 && carrier.RpuPtsCount > 0)
            item.Details.Add($"RPU PES PTS {carrier.RpuFirstPts:N0}..{carrier.RpuLastPts:N0}（90kHz）；"
                             + $"主视频 PES PTS {primary.PtsMin:N0}..{primary.PtsMax:N0}");
        report.Items.Add(item);
    }

    private static void BuildRpuParamItem(DvCheckReport report, DvScanResult scan)
    {
        var item = new DvCheckItem { Category = "RPU 参数" };
        var rpu = scan.Pids.Values.Select(p => p.SampleRpu).FirstOrDefault(x => x != null);
        if (rpu == null)
        {
            item.Status = DvStatus.Na;
            item.Summary = "没有可解析的 RPU";
            report.Items.Add(item);
            return;
        }
        item.Details.Add("首个 RPU：" + rpu.InfoText);
        item.Details.Add($"亮度 pivot：{string.Join(",", rpu.Pivots[0])}；"
                         + $"色度 pivot：{string.Join(",", rpu.Pivots[1])} / {string.Join(",", rpu.Pivots[2])}");
        item.Details.Add($"空间/残差标志：spatial_resampling={(rpu.SpatialResamplingFilterFlag ? 1 : 0)}，"
                         + $"el_spatial_resampling={(rpu.ElSpatialResamplingFilterFlag ? 1 : 0)}，"
                         + $"disable_residual={(rpu.DisableResidualFlag ? 1 : 0)}"
                         + (rpu.NlqMethodIdc >= 0 ? $"，nlq_pred_pivot={string.Join("/", rpu.NlqPredPivotValue)}" : ""));
        if (rpu.ElType.Length > 0)
            item.Details.Add($"增强层类型：{rpu.ElType}（按 dovi_tool RpuDataNlq::is_mel 判据，来自 RPU 的 NLQ 参数）");

        var sigs = scan.Pids.Values.SelectMany(p => p.Signatures).Distinct().ToList();
        int ok = 0, fail = 0;
        foreach (var st in scan.Pids.Values) { ok += (int)st.RpuParsedOk; fail += (int)st.RpuParsedFail; }
        item.Details.Add($"RPU 形态：抽样解析 {ok + fail:N0} 条，成功 {ok:N0}"
                         + (fail > 0 ? $"，失败 {fail:N0}" : "")
                         + $"；不同形态 {sigs.Count} 种" + (sigs.Count > 1 ? "（⚠ RPU 参数在抽样内发生变化）" : ""));
        if (ok > 0) item.Details.Add($"CRC32（MPEG-2，dovi_tool 同口径）：通过 {ok:N0}/{ok:N0}");

        foreach (var w in scan.Pids.Values.SelectMany(p => p.RpuWarnings).Distinct().Take(6))
            item.Details.Add("⚠ " + w);

        if (fail > 0)
        {
            item.Status = DvStatus.Error;
            var firstErr = scan.Pids.Values.Select(p => p.FirstRpuError).FirstOrDefault(x => x != null);
            item.Summary = $"RPU 参数解析 {fail:N0} 条失败" + (firstErr != null ? $"（首条：{firstErr}）" : "");
        }
        else if (sigs.Count > 1)
        {
            item.Status = DvStatus.Warning;
            item.Summary = $"rpu_type={rpu.RpuType}, num_pivots={string.Join("/", rpu.NumPivots)}"
                           + $"（抽样内出现 {sigs.Count} 种 RPU 形态）";
        }
        else
        {
            item.Status = DvStatus.Ok;
            item.Summary = $"rpu_type={rpu.RpuType}, bl_bit_depth={rpu.BlBitDepth}, "
                           + $"el_bit_depth={rpu.ElBitDepth}, num_pivots={rpu.NumPivots[0]}"
                           + (rpu.ElType.Length > 0 ? $"（{rpu.ElType}）" : "");
        }
        report.Items.Add(item);
    }

    private static void BuildElItem(DvCheckReport report, DvScanResult scan, List<StreamEntry> dvStreams,
                                    DoviRpu? rpu, bool markerDv)
    {
        var item = new DvCheckItem { Category = "增强层" };
        var el = scan.El;
        bool declared = dvStreams.Count > 0;
        bool inPmt = el != null && scan.VideoPidsInPmt.Contains(el.Pid);
        if (el == null && declared)
        {
            var pid = dvStreams[0].Pid;
            item.Status = DvStatus.Error;
            item.Summary = $"STN 声明 DV 增强层 0x{pid:X4}，但扫描里没有该 PID";
            item.Details.Add($"PMT 视频 PID：{string.Join("、", scan.VideoPidsInPmt.Select(p => $"0x{p:X4}"))}");
            report.Items.Add(item);
            return;
        }
        if (el != null)
        {
            bool pmtKnown = scan.Pmt != null;
            string frameText = el.NonHevc
                ? $"{el.PesCount:N0} 个 PES（非 HEVC，帧计数不适用）"
                : $"{el.PesCount:N0} 个 PES / {el.Pictures:N0} 帧（IRAP {el.IrapCount:N0} 个，VCL {el.VclCount:N0}）";
            item.Details.Add($"EL 流 PID 0x{el.Pid:X4}：{(pmtKnown ? (inPmt ? "PMT 里存在" : "⚠ PMT 里没有该 PID") : "抽样内没找到 PMT（无法核对）")}；"
                             + $"抽样 {frameText}");
            if (el.DurationSeconds > 0)
            {
                double mbps = el.EsBytes * 8.0 / el.DurationSeconds / 1e6;
                item.Details.Add($"EL 流抽样码率 ≈ {mbps:F2} Mbps（{el.EsBytes:N0} 字节 / {el.DurationSeconds:F2} s）");
            }
            var carrier = scan.RpuCarriers.FirstOrDefault();
            if (carrier != null)
            {
                item.Details.Add(carrier.Pid == el.Pid
                    ? $"RPU 位于 EL 流（0x{el.Pid:X4}）——UHD BD profile 7 双层布局的常见形态"
                    : $"RPU 位于 0x{carrier.Pid:X4}（{(carrier.Role.Length > 0 ? carrier.Role : "视频流")}），EL 流里没有 RPU");
            }
            item.Details.Add("EL 视频结构可解析（VCL/IRAP 正常）→ EpScan 的 base+EL 双 PID 扫描可用（见自检 R/Z4b 组）");

            int warn = 0;
            if (pmtKnown && !inPmt) { warn++; item.Details.Add("⚠ PMT 没有声明 EL PID（播放器可能看不到增强层）"); }
            if (!pmtKnown) item.Details.Add("抽样起点不在文件开头时可能读不到 PMT；用 --at 0 复核 PMT 声明");
            if (el.Pictures == 0) { warn++; item.Details.Add("⚠ EL 流抽样内没有可识别的帧（VCL 首片标志全为 0）"); }
            if (el.PtsNonMonotonic > 0)
                item.Details.Add($"EL 流 PES PTS 非单调 {el.PtsNonMonotonic} 次（B 帧重排序，正常）");
            if (rpu?.ElType == "FEL" && el.DurationSeconds > 0
                && el.EsBytes * 8.0 / el.DurationSeconds / 1e6 < 1.0)
            {
                warn++;
                item.Details.Add("⚠ RPU 标注 FEL，但 EL 抽样码率 < 1 Mbps（FEL 常见 1~10 Mbps）："
                                 + "可能是 MEL/元数据型增强层或 DIY 拼盘，建议用 dovi_tool 复核");
            }
            item.Status = warn > 0 ? DvStatus.Warning : DvStatus.Ok;
            item.Summary = !pmtKnown
                ? $"检测到 EL 流（PID 0x{el.Pid:X4}，{el.Pictures:N0} 帧）；抽样内没找到 PMT"
                : !inPmt
                    ? $"STN 声明 EL 流 0x{el.Pid:X4}，但 PMT 里没有该 PID"
                    : $"检测到 EL 流（PID 0x{el.Pid:X4}，{el.Pictures:N0} 帧），与 el_present_flag 一致";
            report.Items.Add(item);
            return;
        }

        if (rpu?.Profile == 7 || (markerDv && rpu == null))
        {
            item.Status = DvStatus.Warning;
            item.Summary = "RPU 为 profile 7（双层）但 STN/PMT 没有 EL 流";
            item.Details.Add("profile 7 需要独立的增强层流（UHD BD 常见 1080p EL，PID 0x1015 之类）");
        }
        else
        {
            item.Status = rpu == null ? DvStatus.Na : DvStatus.Ok;
            item.Summary = rpu == null ? "没有增强层（未检测到 DV）" : $"没有 EL 流（单层 profile {rpu.Profile}，正常）";
        }
        report.Items.Add(item);
    }

    private static void BuildConsistencyItem(DvCheckReport report, DvScanResult scan, bool markerDv,
                                             List<StreamEntry> dvStreams, List<StreamEntry> primary,
                                             Dictionary<ushort, (int Drt, int Format, int Rate)> clpiDrt,
                                             List<DvStaticMetadataEntry>? staticEntries, DoviRpu? rpu)
    {
        var item = new DvCheckItem { Category = "一致性" };
        var issues = new List<string>();
        int errors = 0;

        void Warn(string text) => issues.Add("⚠ " + text);
        void Err(string text) { issues.Add("✗ " + text); errors++; }

        bool streamDv = scan.RpuCarriers.Any();
        var el = scan.El;

        if (dvStreams.Count > 0)
        {
            foreach (var s in dvStreams)
            {
                if (scan.Pmt == null)
                {
                    Warn($"抽样内没找到 PMT，无法核对 DV 增强层 0x{s.Pid:X4} 的 PMT 声明");
                    continue;
                }
                if (!scan.VideoPidsInPmt.Contains(s.Pid))
                    Err($"STN 声明 DV 增强层 0x{s.Pid:X4}，PMT 里没有该视频流");
                else if (!scan.Pids.TryGetValue(s.Pid, out var st) || st.Records == 0)
                    Err($"STN 声明 DV 增强层 0x{s.Pid:X4}，m2ts 抽样里没有该 PID 的数据");
            }
        }
        if (markerDv && !streamDv)
            Err("盘级标记了 DV（STN/3.5/PMT），但抽样范围内没有 RPU");
        if (!markerDv && streamDv)
            Warn("流内有 RPU，但盘级（STN/3.5/PMT）没有 DV 标记（HDR10 盘手工注入 RPU？）");

        var cfg = scan.ConfigRecords.FirstOrDefault();
        if (cfg != null)
        {
            if (cfg.RpuPresentFlag != streamDv)
                Err($"DOVI 记录 rpu_present_flag={(cfg.RpuPresentFlag ? 1 : 0)}，实际抽样"
                    + (streamDv ? "有" : "没有") + " RPU");
            if (cfg.ElPresentFlag != (el != null))
                Err($"DOVI 记录 el_present_flag={(cfg.ElPresentFlag ? 1 : 0)}，实际"
                    + (el != null ? "检测到" : "没有") + " EL 流");
            if (rpu != null && cfg.DvProfile != rpu.Profile)
                Err($"DOVI 记录 dv_profile={cfg.DvProfile} 与 RPU 推导 profile={rpu.Profile} 不一致");
        }

        foreach (var s in primary.Concat(dvStreams))
        {
            if (s.DynamicRangeType < 0 || !clpiDrt.TryGetValue(s.Pid, out var c) || c.Drt < 0) continue;
            if (c.Drt != s.DynamicRangeType)
                Warn($"PID 0x{s.Pid:X4} 的 drt：STN={s.DynamicRangeType}（{DvText.DynamicRangeText(s.DynamicRangeType)}）/"
                     + $"CLPI={c.Drt}（{DvText.DynamicRangeText(c.Drt)}）不一致");
        }
        int primaryDrt = primary.Select(s => s.DynamicRangeType).FirstOrDefault(d => d >= 0);
        if (staticEntries is { Count: > 0 } && primaryDrt >= 0
            && staticEntries[0].DynamicRangeType != primaryDrt)
            Warn($"3.5 静态元数据 drt={staticEntries[0].DynamicRangeType} 与 STN 主视频 drt={primaryDrt} 不一致");

        var carrier = scan.RpuCarriers.FirstOrDefault();
        var bl = scan.Primary;
        if (carrier != null)
        {
            if (carrier.RpuParsedFail > 0)
                Err($"RPU 解析失败 {carrier.RpuParsedFail} 条（首条：{carrier.FirstRpuError}）");
            if (bl != null && !bl.NonHevc && bl.Pictures > 0 && carrier.RpuNalCount != bl.Pictures)
            {
                long d = Math.Abs(carrier.RpuNalCount - bl.Pictures);
                if (d > 1) Warn($"RPU 数量 {carrier.RpuNalCount} 与主视频帧数 {bl.Pictures} 相差 {d} 帧");
            }
            if (bl != null && carrier.RpuPtsCount > 0 && bl.PtsMin >= 0)
            {
                long step = bl.PesCount > 1 && bl.PtsMax > bl.PtsMin ? (bl.PtsMax - bl.PtsMin) / (bl.PesCount - 1) : 0;
                long tol = Math.Max(1, step);
                if (carrier.RpuFirstPts < bl.PtsMin - tol || carrier.RpuLastPts > bl.PtsMax + tol)
                    Warn($"RPU PTS 范围 {carrier.RpuFirstPts}..{carrier.RpuLastPts} 超出主视频 "
                         + $"{bl.PtsMin}..{bl.PtsMax}（容忍 1 帧 {tol} tick）");
            }
            // 注：PES 的 PTS 在含 B 帧的流里本来就不单调（解码顺序 ≠ 显示顺序），不作为异常。
            if (el != null && bl != null && !bl.NonHevc && !el.NonHevc
                && bl.Pictures > 0 && el.Pictures > 0
                && Math.Abs(el.Pictures - bl.Pictures) > 2)
                Warn($"EL 帧数 {el.Pictures} 与 BL 帧数 {bl.Pictures} 相差 {Math.Abs(el.Pictures - bl.Pictures)} 帧（可播，建议复核）");
        }
        if (scan.SyncBad > 0) Warn($"m2ts 同步字节异常 {scan.SyncBad} 处");
        if (scan.PmtErrors.Count > 0) Warn("PMT：" + scan.PmtErrors[0]);

        if (issues.Count == 0)
        {
            item.Status = report.IsDolbyVision ? DvStatus.Ok : DvStatus.Na;
            item.Summary = report.IsDolbyVision
                ? "标记、流内 RPU、增强层与时间戳交叉校验一致"
                : "没有 DV 标记，也没有 RPU —— HDR10/SDR 盘，无需交叉校验";
        }
        else
        {
            item.Status = errors > 0 ? DvStatus.Error : DvStatus.Warning;
            item.Summary = errors > 0
                ? $"{errors} 处不一致（{issues[0].TrimStart('✗', ' ')}）"
                : $"{issues.Count} 处提示（{issues[0].TrimStart('⚠', ' ')}）";
            foreach (var s in issues.Take(12)) item.Details.Add(s);
        }
        report.Items.Add(item);
    }

    // ---------------------------------------------------------------- 渲染

    private static string MakeVerdict(DvCheckReport r)
    {
        if (r.FatalError != null) return r.FatalError;
        if (!r.IsDolbyVision) return "未检测到 Dolby Vision（盘级标记与流内 RPU 均无）";
        int profile = r.Scan?.Pids.Values.Select(p => p.SampleRpu).FirstOrDefault(x => x != null)?.Profile
                      ?? r.ConfigRecord?.DvProfile ?? 0;
        string elType = r.Scan?.Pids.Values.Select(p => p.SampleRpu?.ElType).FirstOrDefault(x => !string.IsNullOrEmpty(x)) ?? "";
        string head = profile switch
        {
            7 => $"DV profile 7（双层{(elType.Length > 0 ? " BL+" + elType : "")}）",
            8 => "DV profile 8（单层 BL+RPU）",
            5 => "DV profile 5（单层 BL+RPU）",
            4 => "DV profile 4（双层 12bit）",
            _ => "Dolby Vision",
        };
        if (r.Errors > 0) return $"{head}，发现 {r.Errors} 处错误需复核";
        if (r.Warnings > 0) return $"{head}，{r.Warnings} 处提示（可播，建议复核）";
        return $"{head}，元数据完整";
    }

    /// <summary>把结果渲染成 `--dvcheck` 报告文本（格式同任务书示例）。</summary>
    public static string Format(DvCheckReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Dolby Vision 体检 — " + (r.Title.Length > 0 ? r.Title : r.BdmvPath));
        sb.AppendLine(new string('═', 40));
        if (r.Items.Count == 0)
        {
            sb.AppendLine("（没有检查项）");
        }
        else
        {
            int width = r.Items.Max(i => DisplayWidth(i.Category));
            foreach (var it in r.Items)
            {
                sb.Append('[').Append(it.Symbol).Append("] ");
                sb.Append(it.Category);
                sb.Append(new string(' ', Math.Max(2, width - DisplayWidth(it.Category) + 2)));
                sb.AppendLine(it.Summary);
                foreach (var d in it.Details.Take(40))
                    sb.AppendLine("      " + d);
            }
        }
        sb.AppendLine(new string('─', 40));
        sb.AppendLine("结论：" + (r.Verdict.Length > 0 ? r.Verdict : "—"));
        if (r.Scan != null)
        {
            var s = r.Scan;
            string range = s.Sampled
                ? (s.StartBytes > 0 ? $"从 {HumanBytes(s.StartBytes)} 起抽样 " : "抽样前 ")
                  + $"{HumanBytes(s.ScannedBytes)}（占 {HumanBytes(s.TotalBytes)} 的 "
                  + $"{s.ScannedBytes * 100.0 / Math.Max(1, s.TotalBytes):F1}%"
                  + (r.VideoSeconds > 0 ? $"，视频约 {r.VideoSeconds:F1} s" : "") + "）"
                : (s.StartBytes > 0 ? $"从 {HumanBytes(s.StartBytes)} 起读到文件尾（共 {HumanBytes(s.ScannedBytes)}）"
                                    : $"整片全量扫描（{HumanBytes(s.TotalBytes)}）");
            sb.AppendLine($"扫描范围：{range}；用时 {s.ScanSeconds:F1}s"
                          + (s.Sampled ? "；加 --deep 做整片全量" : ""));
        }
        sb.AppendLine($"播放列表：{r.MplsName}"
                      + (r.ClipName.Length > 0 ? $"（clip {r.ClipName}）" : "")
                      + (r.ConfigRecord != null ? "；PMT 有 DOVI 配置记录" : "；PMT 无 DOVI 配置记录（UHD BD 常见）"));
        if (r.FatalError != null) sb.AppendLine("错误：" + r.FatalError);
        sb.AppendLine($"用时 {r.ElapsedSeconds:F1}s");
        return sb.ToString();
    }

    internal static string HumanBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB",
        >= 1L << 20 => $"{bytes / 1024.0 / 1024.0:F1} MB",
        >= 1L << 10 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B",
    };

    /// <summary>dynamic_range_type 文本（-1 = 该编码不标，或 STN 未给）。</summary>
    private static string DrtText(int drt, byte codingType = 0) =>
        drt >= 0 ? $"{drt}（{DvText.DynamicRangeText(drt)}）"
                 : codingType != 0 && codingType != 0x24 ? "未标注（非 HEVC 编码）" : "未标注";

    // ---------------------------------------------------------------- 工具

    private static (Playlist?, string) ResolvePlaylist(string bdmvDir, DvCheckOptions opt, Action<string>? log)
    {
        var playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
        if (!string.IsNullOrWhiteSpace(opt.PlaylistPath))
        {
            var p = Path.IsPathRooted(opt.PlaylistPath!) ? opt.PlaylistPath! : Path.Combine(playlistDir, opt.PlaylistPath!);
            if (!File.Exists(p)) throw new FileNotFoundException($"指定的播放列表不存在：{p}");
            return (MplsParser.Parse(p), p);
        }
        if (!string.IsNullOrWhiteSpace(opt.PlaylistName))
        {
            var p = Path.Combine(playlistDir, opt.PlaylistName!);
            if (!File.Exists(p)) throw new FileNotFoundException($"指定的播放列表不存在：{p}");
            return (MplsParser.Parse(p), p);
        }
        if (!Directory.Exists(playlistDir)) throw new DirectoryNotFoundException("缺少 PLAYLIST 目录");
        var files = Directory.GetFiles(playlistDir, "*.mpls", SearchOption.TopDirectoryOnly);
        if (files.Length == 0) throw new InvalidDataException("PLAYLIST 目录里没有 .mpls");

        // 没有指定时自动挑主播放列表。网盘目录里可能有几百个 mpls，用并行读取把网络延迟叠起来。
        // 挑选规则（避免误选“播放全部”合集）：
        //   1) 只看时长 >= 全长 50% 的候选（排除预告/花絮）；
        //   2) 有 DV 标记的优先（DV 主片，而非同盘 HDR10 花絮）；
        //   3) 再优先 PlayItem 少的（主片通常 1 段；“播放全部”合集动辄几十上百段）；
        //   4) 最后取时长最长。
        var parsed = new Playlist?[files.Length];
        Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            try { parsed[i] = MplsParser.Parse(files[i]); } catch { parsed[i] = null; }
        });
        var candidates = new List<(Playlist Pl, string Path)>();
        for (int i = 0; i < files.Length; i++)
        {
            var p = parsed[i];
            if (p == null || p.PlayItems.Count == 0 || p.DurationSeconds <= 0) continue;
            if (!p.PlayItems.Any(pi => pi.Streams.Any(s => s.Kind == "主视频"))) continue;
            candidates.Add((p, files[i]));
        }
        if (candidates.Count == 0)
        {
            for (int i = 0; i < files.Length; i++)
                if (parsed[i] is { PlayItems.Count: > 0 } p) candidates.Add((p, files[i]));
        }
        if (candidates.Count == 0) throw new InvalidDataException("没有可解析的播放列表");

        double maxDuration = candidates.Max(c => c.Pl.DurationSeconds);
        var filtered = candidates.Where(c => c.Pl.DurationSeconds >= maxDuration * 0.5).ToList();
        if (filtered.Count == 0) filtered = candidates;
        var chosen = filtered
            .OrderBy(c => LooksLikeDv(new[] { c.Pl }, out _) ? 0 : 1)
            .ThenBy(c => c.Pl.PlayItems.Count <= 8 ? 0 : 1)
            .ThenByDescending(c => c.Pl.DurationSeconds)
            .First();
        bool chosenDv = LooksLikeDv(new[] { chosen.Pl }, out _);
        log?.Invoke($"[DV 体检] 自动选择主播放列表：{Path.GetFileName(chosen.Path)}"
                    + $"（{chosen.Pl.DurationText}，{chosen.Pl.PlayItems.Count} 个 PlayItem"
                    + (chosenDv ? "，有 DV 标记" : "") + "）");
        return (chosen.Pl, chosen.Path);
    }

    /// <summary>盘名（BDMV 的父目录名；UHDBDROM/BDROM 再上一级；盘根用卷标）。</summary>
    private static string SafeName(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            var root = Path.GetPathRoot(full)?.TrimEnd('\\', '/') ?? "";
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent)
                || string.Equals(parent.TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var label = new DriveInfo(Path.GetPathRoot(full) ?? full).VolumeLabel;
                    if (!string.IsNullOrWhiteSpace(label)) return label;
                }
                catch { /* 非固定盘 */ }
                return root.Length > 0 ? root : full;
            }
            var parentName = Path.GetFileName(parent);
            if (string.Equals(parentName, "UHDBDROM", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parentName, "BDROM", StringComparison.OrdinalIgnoreCase))
            {
                var grand = Path.GetDirectoryName(parent);
                if (!string.IsNullOrEmpty(grand))
                {
                    var grandName = Path.GetFileName(grand);
                    if (!string.IsNullOrWhiteSpace(grandName)
                        && !string.Equals(grandName, root, StringComparison.OrdinalIgnoreCase))
                        return grandName;
                }
            }
            return string.IsNullOrWhiteSpace(parentName) ? Path.GetFileName(full) : parentName;
        }
        catch
        {
            return path;
        }
    }

    private static int DisplayWidth(string s)
    {
        int w = 0;
        foreach (var ch in s) w += IsWide(ch) ? 2 : 1;
        return w;
    }

    private static bool IsWide(char c) =>
        (c >= 0x1100 && c <= 0x115F)
        || (c >= 0x2E80 && c <= 0xA4CF)
        || (c >= 0xAC00 && c <= 0xD7A3)
        || (c >= 0xF900 && c <= 0xFAFF)
        || (c >= 0xFE30 && c <= 0xFE4F)
        || (c >= 0xFF00 && c <= 0xFF60)
        || (c >= 0xFFE0 && c <= 0xFFE6);
}
