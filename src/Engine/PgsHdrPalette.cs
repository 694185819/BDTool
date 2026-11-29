using System.IO;

namespace BDTool.Engine;

/// <summary>
/// UHD（HDR10）盘 PGS 字幕调色板转换参数：把 SDR（BT.709/601）的 YCbCr 调色板
/// 转成 BT.2020 + PQ（SMPTE ST 2084）编码的 YCbCr，参考白默认 203 nits。
/// </summary>
public sealed class HdrPaletteOptions
{
    /// <summary>参考白：SDR 白（100%）映射到的绝对亮度，nits。UHD 蓝光常用 203（BT.2408）。</summary>
    public double ReferenceWhiteNits { get; init; } = 203;

    /// <summary>容器峰值：单通道线性光限幅上限，nits（超出计“限幅”）。</summary>
    public double PeakNits { get; init; } = 1000;

    /// <summary>true = BT.709 原色 → BT.2020 原色 + PQ；false = 保持 BT.709 矩阵，只做 PQ。</summary>
    public bool UseBt2020 { get; init; } = true;

    /// <summary>SDR 反 gamma（BT.1886 近似；SubtitleEdit 用 2.4）。</summary>
    public double Gamma { get; init; } = 2.4;

    /// <summary>参数自检：超出 PQ/有限范围的值直接报错，避免静默产出坏调色板。</summary>
    internal void Validate()
    {
        if (!(ReferenceWhiteNits > 0) || ReferenceWhiteNits > 10000)
            throw new ArgumentOutOfRangeException(nameof(ReferenceWhiteNits),
                $"参考白 {ReferenceWhiteNits} 非法：必须在 (0, 10000] nits 内");
        if (!(PeakNits > 0) || PeakNits > 10000)
            throw new ArgumentOutOfRangeException(nameof(PeakNits),
                $"容器峰值 {PeakNits} 非法：必须在 (0, 10000] nits 内");
        if (!(Gamma >= 1.0) || Gamma > 4.0)
            throw new ArgumentOutOfRangeException(nameof(Gamma),
                $"SDR 反 gamma {Gamma} 非法：必须在 [1.0, 4.0] 内（BT.1886 取 2.4）");
    }
}

/// <summary>一次调色板转换的统计（供命令行报告与自检使用）。</summary>
public sealed class HdrPaletteResult
{
    /// <summary>调色板项数（所有 PDS 里的条目累计，同一索引在不同 PDS 各算一次）。</summary>
    public int Entries;

    /// <summary>实际转换的项数（不含透明项：索引 0xFF 或 T &lt; 14）。</summary>
    public int Converted;

    /// <summary>被容器峰值限幅的项数（任一分量超出 PeakNits）。</summary>
    public int Clamped;

    public List<string> Warnings = new();
}

/// <summary>PDS 段结构对比结果：证明“只改调色板 Y/Cr/Cb，其余字节原样”。</summary>
internal sealed class PgsHdrStructDiff
{
    /// <summary>输入 / 输出文件长度相同。</summary>
    public bool SameLength;

    public int SourceSegments;
    public int OutputSegments;

    /// <summary>PDS 段数。</summary>
    public int PdsSegments;

    /// <summary>所有 PDS 里的调色板条目累计。</summary>
    public int PaletteEntries;

    /// <summary>至少一个颜色分量（Y/Cr/Cb）发生变化的条目数。</summary>
    public int ChangedEntries;

    /// <summary>发生变化的颜色字节数（Y/Cr/Cb 各算 1 字节）。</summary>
    public int ChangedColorBytes;

    /// <summary>调色板颜色字节以外的变化字节数（段头 / PTS / DTS / ODS / PDS 索引 / T / 结构等）。</summary>
    public int ChangedOtherBytes;

    /// <summary>ODS 载荷总字节数（用于报告“ODS 逐字节未变”）。</summary>
    public long OdsPayloadBytes;

    /// <summary>结构自检结论：长度、段数、调色板以外字节全部一致。</summary>
    public bool Ok => SameLength && SourceSegments == OutputSegments && ChangedOtherBytes == 0;

    public string Detail =>
        $"长度 {(SameLength ? "相同" : "不同")}；段数 {SourceSegments} → {OutputSegments}；"
        + $"PDS {PdsSegments} 个 / 条目 {PaletteEntries}；变化条目 {ChangedEntries}（颜色字节 {ChangedColorBytes}）；"
        + $"调色板以外变化 {ChangedOtherBytes} 字节；ODS 载荷 {OdsPayloadBytes:N0} 字节"
        + (Note.Length > 0 ? "；" + Note : "");

    /// <summary>对比过程中的附加说明（如尾部/记录头不一致）。</summary>
    public string Note { get; set; } = "";
}

/// <summary>
/// 把 SDR（BT.709/601）PGS 字幕调色板转成 UHD/HDR 用的 BT.2020 + PQ 调色板。
///
/// 数学链（与 SubtitleEdit 的 <c>BluRaySupPalette.Rgb2YCbCrHdr / PqEncode</c> 一致，
/// 上游 Apache-2.0，Copyright 2009 Volker Oth / Nikse.dk@gmail.com）：
///   1. 受限范围 YCbCr（BT.601 或 BT.709）→ R'G'B'（SDR，0..1；SE 的 <c>YCbCr2Rgb</c> 归一化版）；
///   2. R'^(gamma) 线性化（BT.1886 近似，默认 2.4）；
///   3. BT.709 原色 → BT.2020 原色（SE 矩阵 0.6274/0.3293/0.0433 …），再乘参考白 nits；
///   4. 每分量做 ST 2084 逆 EOTF（PQ），再按 BT.2020 NCL 矩阵到 YCbCr（0.2627/0.6780/0.0593，
///      Cb/1.8814、Cr/1.4746）；<see cref="HdrPaletteOptions.UseBt2020"/> = false 时保持 BT.709 矩阵
///      （0.2126/0.7152/0.0722，Cb/1.8556、Cr/1.5748），只换成 PQ；
///   5. 8-bit 受限范围量化：Y = 16 + y*219、Cb/Cr = 128 + c*224；超出位置按 0..255 截断并计数。
///
/// 只改 PDS 段里的 Y/Cr/Cb 三个字节：T（alpha）、索引、palette_id/version、段结构、PTS/DTS、
/// ODS/WDS/PCS 全部原样保留，因此同一份位图可同时用于 SDR / HDR 两条流。
/// 透明项（索引 0xFF 或 T &lt; 14）保持原字节不动（与 <see cref="PgsReader"/> 的透明 / 黑化规则一致）。
///
/// 源矩阵判定沿用 SubtitleEdit：PCS 高度 &lt; 720 → BT.601，否则 BT.709（<c>UsesBt601</c>）。
/// </summary>
public static class PgsHdrPalette
{
    // ---- 源 SDR 反矩阵：SubtitleEdit YCbCr2Rgb（BT.709/601）的系数，按 224/255 归一化到 0..1 色差 ----
    // 上游：r = (y-16)*1.164383562 + 1.792741071*cr 等（色差以 0..255 码值计）。
    private const double K601CrToR = 1.596026317 * 224.0 / 255.0;
    private const double K601CrToG = 0.8129674985 * 224.0 / 255.0;
    private const double K601CbToG = 0.3917615979 * 224.0 / 255.0;
    private const double K601CbToB = 2.017232218 * 224.0 / 255.0;

    private const double K709CrToR = 1.792741071 * 224.0 / 255.0;
    private const double K709CrToG = 0.5329093286 * 224.0 / 255.0;
    private const double K709CbToG = 0.2132486143 * 224.0 / 255.0;
    private const double K709CbToB = 2.112401786 * 224.0 / 255.0;

    // ---- BT.709 → BT.2020 原色矩阵（SE BluRaySupPalette.Rgb2YCbCrHdr 的常数，逐行和为 1） ----
    private const double T709To2020R0 = 0.6274, T709To2020R1 = 0.3293, T709To2020R2 = 0.0433;
    private const double T709To2020G0 = 0.0691, T709To2020G1 = 0.9195, T709To2020G2 = 0.0114;
    private const double T709To2020B0 = 0.0164, T709To2020B1 = 0.0880, T709To2020B2 = 0.8956;

    // ---- NCL 矩阵（非线性 PQ 域） ----
    private const double Y2020R = 0.2627, Y2020G = 0.6780, Y2020B = 0.0593;
    private const double Y2020CbDiv = 1.8814, Y2020CrDiv = 1.4746;
    private const double Y709R = 0.2126, Y709G = 0.7152, Y709B = 0.0722;
    private const double Y709CbDiv = 1.8556, Y709CrDiv = 1.5748;

    // ---- ST 2084（PQ）常数：m1=2610/16384, m2=2523/32, c1=3424/4096, c2=2413/128, c3=2392/128 ----
    private const double PqM1 = 2610.0 / 16384.0;
    private const double PqM2 = 2523.0 / 32.0;
    private const double PqC1 = 3424.0 / 4096.0;
    private const double PqC2 = 2413.0 / 128.0;
    private const double PqC3 = 2392.0 / 128.0;

    /// <summary>BT.2020 → BT.709 原色矩阵（回读 / 自检用，BT.709→BT.2020 的数值逆）。</summary>
    private static readonly double[] Bt2020ToBt709 = Invert3x3(new[]
    {
        T709To2020R0, T709To2020R1, T709To2020R2,
        T709To2020G0, T709To2020G1, T709To2020G2,
        T709To2020B0, T709To2020B1, T709To2020B2,
    });

    /// <summary>SUP 记录头长度：PG(2) + PTS(4) + DTS(4) + type(1) + size(2)。</summary>
    private const int HeaderSize = 13;

    // ================================================================ 公共入口

    /// <summary>
    /// 读取 SUP → 转换每个 PDS 段里的调色板 Y/Cr/Cb → 写新 SUP（其余字节原样）。
    /// 同一显示集 / epoch 内允许多个 PDS，逐个转换；同一索引在不同 PDS 里各自转换。
    /// </summary>
    /// <param name="srcSup">输入 SUP。</param>
    /// <param name="dstSup">输出 SUP（先写内存并做结构自检，通过后才落盘；失败不留输出）。</param>
    /// <param name="opt">转换参数。</param>
    /// <param name="log">可选的逐行日志回调（命令行报告用）。</param>
    /// <exception cref="InvalidDataException">SUP 结构损坏 / 输入为空 / 输出路径与输入相同。</exception>
    public static HdrPaletteResult Convert(string srcSup, string dstSup, HdrPaletteOptions opt, Action<string>? log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(srcSup);
        ArgumentException.ThrowIfNullOrWhiteSpace(dstSup);
        ArgumentNullException.ThrowIfNull(opt);
        opt.Validate();

        if (!File.Exists(srcSup))
            throw new FileNotFoundException($"输入 SUP 不存在：{srcSup}", srcSup);
        if (string.Equals(Path.GetFullPath(srcSup), Path.GetFullPath(dstSup), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("输出路径与输入相同（会覆盖源文件），已拒绝");

        var src = File.ReadAllBytes(srcSup);
        var result = new HdrPaletteResult();
        if (src.Length == 0) throw new InvalidDataException("输入 SUP 是空文件");

        log?.Invoke($"输入：{Path.GetFileName(srcSup)}（{src.Length:N0} 字节）");

        int firstHeight = FindFirstVideoHeight(src);      // 0 = 没有可解析的 PCS
        bool useBt601 = UsesBt601(firstHeight);
        bool warnedNoPcs = false, warnedBt601 = false;

        var dst = (byte[])src.Clone();
        int segmentCount = 0, pdsCount = 0;
        int currentHeight = firstHeight;
        var samples = new List<string>();

        int p = 0;
        while (p < src.Length)
        {
            if (p + HeaderSize > src.Length)
                throw new InvalidDataException(
                    $"偏移 {p} 处剩余 {src.Length - p} 字节，不足一个 SUP 记录头（{HeaderSize} 字节）");
            if (src[p] != 0x50 || src[p + 1] != 0x47)
                throw new InvalidDataException(
                    $"偏移 {p} 处不是 PG 标记（0x{src[p]:X2} 0x{src[p + 1]:X2}），不是有效的 PGS 字幕");

            long pts = ((long)src[p + 2] << 24) | ((long)src[p + 3] << 16) | ((long)src[p + 4] << 8) | src[p + 5];
            long dts = ((long)src[p + 6] << 24) | ((long)src[p + 7] << 16) | ((long)src[p + 8] << 8) | src[p + 9];
            byte type = src[p + 10];
            int size = (src[p + 11] << 8) | src[p + 12];
            int data = p + HeaderSize;
            if (data + size > src.Length)
                throw new InvalidDataException(
                    $"偏移 {p} 处段长度 {size} 越界（文件剩余 {src.Length - data} 字节）");

            segmentCount++;

            if (type == PgsReader.TypePcs && size >= 4)
            {
                int h = (src[data + 2] << 8) | src[data + 3];
                if (h > 0) currentHeight = h;
            }
            else if (type == PgsReader.TypePds)
            {
                pdsCount++;
                var stats = ConvertPds(dst, data, size, UsesBt601(currentHeight > 0 ? currentHeight : firstHeight),
                    opt, result);
                result.Entries += stats.Entries;
                result.Converted += stats.Converted;
                result.Clamped += stats.Clamped;

                if (!warnedNoPcs && firstHeight == 0)
                {
                    warnedNoPcs = true;
                    result.Warnings.Add("没有找到 PCS 分辨率，源矩阵按 BT.709 处理（如实际是 SD/BT.601，请先确认字幕分辨率）");
                }
                if (!warnedBt601 && UsesBt601(currentHeight > 0 ? currentHeight : firstHeight))
                {
                    warnedBt601 = true;
                    result.Warnings.Add(
                        $"源 SUP 高度 {currentHeight} < 720，按 SubtitleEdit 规则用 BT.601 反矩阵（SD 源）；UHD 盘字幕通常应为 ≥720p/BT.709");
                }

                if (pdsCount <= 10 || pdsCount % 200 == 0)
                {
                    log?.Invoke($"  PDS#{pdsCount} PTS={pts} palette={dst[data]} v{dst[data + 1]}："
                                + $"条目 {stats.Entries} / 转换 {stats.Converted} / 透明 {stats.Transparent} / 限幅 {stats.Clamped}");
                    if (samples.Count < 6) log?.Invoke("    " + string.Join("；", stats.SampleLines));
                }
                if (samples.Count < 6) samples.AddRange(stats.SampleLines);
            }

            p = data + size;
        }

        if (pdsCount == 0)
            result.Warnings.Add("SUP 里没有 PDS 调色板段，未做任何转换（输出为输入的原样副本）");
        if (result.Converted == 0 && pdsCount > 0)
            result.Warnings.Add("所有调色板项都是透明项（索引 0xFF 或 T<14），没有可转换的颜色");
        if (opt.ReferenceWhiteNits > opt.PeakNits)
            result.Warnings.Add(
                $"参考白 {opt.ReferenceWhiteNits:0.##} nits 高于容器峰值 {opt.PeakNits:0.##} nits，超出部分会被限幅");

        // 结构不变性自检：只允许 PDS 里的 Y/Cr/Cb 字节变化，否则拒绝写出。
        var diff = CompareStructure(src, dst);
        if (!diff.Ok)
            throw new InvalidOperationException("调色板转换破坏了 SUP 结构（已拒绝写出）：" + diff.Detail);

        try
        {
            File.WriteAllBytes(dstSup, dst);
        }
        catch
        {
            try { File.Delete(dstSup); } catch { /* 清理失败不影响异常上抛 */ }
            throw;
        }

        log?.Invoke($"输出：{Path.GetFileName(dstSup)}（{dst.Length:N0} 字节，与输入长度相同）");
        log?.Invoke($"源：{(useBt601 ? "BT.601" : "BT.709")}（PCS 高度 {(firstHeight > 0 ? firstHeight.ToString() : "未知")}）"
                    + $" → 输出：{(opt.UseBt2020 ? "BT.2020 + PQ" : "BT.709 + PQ")}"
                    + $"，参考白 {opt.ReferenceWhiteNits:0.##} nits / 峰值 {opt.PeakNits:0.##} nits / gamma {opt.Gamma:0.##}");
        log?.Invoke($"统计：段 {segmentCount:N0} / PDS {pdsCount:N0} / 调色板项 {result.Entries} / 转换 {result.Converted} / 限幅 {result.Clamped}");
        log?.Invoke(diff.Detail);
        return result;
    }

    // ================================================================ PDS 转换

    private struct PdsStats
    {
        public int Entries;
        public int Converted;
        public int Transparent;
        public int Clamped;
        public List<string> SampleLines;
    }

    /// <summary>把一段 PDS 载荷里的所有非透明项就地转换（只写 Y/Cr/Cb 三个字节）。</summary>
    private static PdsStats ConvertPds(byte[] dst, int data, int size, bool useBt601,
        HdrPaletteOptions opt, HdrPaletteResult result)
    {
        var stats = new PdsStats
        {
            SampleLines = new List<string>(),
        };

        if (size < 2)
        {
            result.Warnings.Add($"PDS 载荷只有 {size} 字节（不足 palette_id + version），已跳过");
            return stats;
        }

        int payload = size - 2;
        int entryCount = payload / 5;
        if (payload % 5 != 0)
            result.Warnings.Add($"PDS 载荷 {payload} 字节不是 2+5N，按 {entryCount} 项转换，尾部 {payload % 5} 字节保持原样");

        for (int i = 0; i < entryCount; i++)
        {
            int o = data + 2 + i * 5;
            byte index = dst[o];
            byte y = dst[o + 1];
            byte cr = dst[o + 2];
            byte cb = dst[o + 3];
            byte t = dst[o + 4];
            stats.Entries++;

            // 透明项：索引 0xFF 恒透明；T < 14 与 PgsReader 的黑化阈值一致 → 原样保留。
            if (index == 0xFF || t < PgsReaderAlphaCrop)
            {
                stats.Transparent++;
                continue;
            }

            var (ny, ncr, ncb) = ConvertYcbcr(y, cr, cb, useBt601, opt, out bool clamped);
            if (ny == y && ncr == cr && ncb == cb)
            {
                stats.Converted++;      // 颜色恰好没变（例如黑）也算已转换
                if (clamped) stats.Clamped++;
                continue;
            }

            dst[o + 1] = ny;
            dst[o + 2] = ncr;
            dst[o + 3] = ncb;
            stats.Converted++;
            if (clamped) stats.Clamped++;
            if (stats.SampleLines.Count < 4)
                stats.SampleLines.Add($"索引 {index}: Y {y}→{ny}  Cr {cr}→{ncr}  Cb {cb}→{ncb}  T {t}");
        }

        return stats;
    }

    /// <summary>与 PgsReader 的 AlphaCrop 一致：T 小于该值时颜色按全黑处理，HDR 路径原样保留。</summary>
    private const int PgsReaderAlphaCrop = 14;

    // ================================================================ 转换数学

    /// <summary>
    /// 单个 SDR 调色板项 → HDR 调色板项（受限范围 YCbCr）。返回 (Y, Cr, Cb)。
    /// 与 SubtitleEdit <c>Rgb2YCbCrHdr</c> 的差异仅在于输入是 SUP 调色板的 SDR YCbCr（经 SE 反矩阵/反 gamma 还原为线性光），
    /// 输出顺序按 PGS PDS 的 (Y, Cr, Cb)。
    /// </summary>
    internal static (byte Y, byte Cr, byte Cb) ConvertYcbcr(int y, int cr, int cb, bool useBt601,
        HdrPaletteOptions opt, out bool clamped)
    {
        // 1) SDR 受限范围 YCbCr → R'G'B'（0..1）
        double yf = (y - 16) / 219.0;
        double cbf = (cb - 128) / 224.0;
        double crf = (cr - 128) / 224.0;
        double r, g, b;
        if (useBt601)
        {
            r = yf + K601CrToR * crf;
            g = yf - K601CrToG * crf - K601CbToG * cbf;
            b = yf + K601CbToB * cbf;
        }
        else
        {
            r = yf + K709CrToR * crf;
            g = yf - K709CrToG * crf - K709CbToG * cbf;
            b = yf + K709CbToB * cbf;
        }

        // 2) 反 gamma（BT.1886 近似）→ 线性光
        double linearR = Math.Pow(Math.Clamp(r, 0.0, 1.0), opt.Gamma);
        double linearG = Math.Pow(Math.Clamp(g, 0.0, 1.0), opt.Gamma);
        double linearB = Math.Pow(Math.Clamp(b, 0.0, 1.0), opt.Gamma);

        // 3) BT.709 → BT.2020 原色（UseBt2020=false 时保持 BT.709），再乘参考白得到绝对亮度 nits
        double lin2020R, lin2020G, lin2020B;
        if (opt.UseBt2020)
        {
            lin2020R = T709To2020R0 * linearR + T709To2020R1 * linearG + T709To2020R2 * linearB;
            lin2020G = T709To2020G0 * linearR + T709To2020G1 * linearG + T709To2020G2 * linearB;
            lin2020B = T709To2020B0 * linearR + T709To2020B1 * linearG + T709To2020B2 * linearB;
        }
        else
        {
            lin2020R = linearR;
            lin2020G = linearG;
            lin2020B = linearB;
        }

        double nitsR = lin2020R * opt.ReferenceWhiteNits;
        double nitsG = lin2020G * opt.ReferenceWhiteNits;
        double nitsB = lin2020B * opt.ReferenceWhiteNits;

        // 4) 容器峰值限幅（只统计超出上限的项；负值不存在，防御性归 0）
        clamped = false;
        clamped |= ClampNits(ref nitsR, opt.PeakNits);
        clamped |= ClampNits(ref nitsG, opt.PeakNits);
        clamped |= ClampNits(ref nitsB, opt.PeakNits);

        // 5) PQ 逆 EOTF（每分量）→ NCL 矩阵 → 受限范围 8-bit
        double pqR = PqEncode(nitsR);
        double pqG = PqEncode(nitsG);
        double pqB = PqEncode(nitsB);

        double yn, cbn, crn;
        if (opt.UseBt2020)
        {
            yn = Y2020R * pqR + Y2020G * pqG + Y2020B * pqB;
            cbn = (pqB - yn) / Y2020CbDiv;
            crn = (pqR - yn) / Y2020CrDiv;
        }
        else
        {
            yn = Y709R * pqR + Y709G * pqG + Y709B * pqB;
            cbn = (pqB - yn) / Y709CbDiv;
            crn = (pqR - yn) / Y709CrDiv;
        }

        return (QuantizeY(yn), QuantizeC(crn), QuantizeC(cbn));
    }

    /// <summary>把 PQ 信号（0..1）量化到 8-bit 受限范围 Y（16..235 正常区，超出按 0..255 截断）。</summary>
    private static byte QuantizeY(double y) => ClipByte(16.0 + y * 219.0);

    /// <summary>把 PQ 色差量化到 8-bit 受限范围 Cb/Cr（128 ± 112 正常区）。</summary>
    private static byte QuantizeC(double c) => ClipByte(128.0 + c * 224.0);

    private static byte ClipByte(double v)
    {
        int i = (int)Math.Round(v, MidpointRounding.AwayFromZero);
        return (byte)(i < 0 ? 0 : i > 255 ? 255 : i);
    }

    private static bool ClampNits(ref double nits, double peak)
    {
        if (nits > peak)
        {
            nits = peak;
            return true;
        }
        if (nits < 0) nits = 0;
        return false;
    }

    /// <summary>ST 2084 逆 EOTF：绝对亮度（nits）→ PQ 信号 0..1（SubtitleEdit <c>PqEncode</c>）。</summary>
    internal static double PqEncode(double nits)
    {
        double n = Math.Clamp(nits, 0.0, 10000.0) / 10000.0;
        double yPowM1 = Math.Pow(n, PqM1);
        return Math.Pow((PqC1 + PqC2 * yPowM1) / (1.0 + PqC3 * yPowM1), PqM2);
    }

    /// <summary>ST 2084 EOTF：PQ 信号 0..1 → 绝对亮度（nits）。自检往返用。</summary>
    internal static double PqDecode(double signal)
    {
        double e = Math.Clamp(signal, 0.0, 1.0);
        double p = Math.Pow(e, 1.0 / PqM2);
        double num = Math.Max(p - PqC1, 0.0);
        double den = PqC2 - PqC3 * p;
        if (den <= 0) return 10000.0;
        return 10000.0 * Math.Pow(num / den, 1.0 / PqM1);
    }

    /// <summary>
    /// 反变换（自检 / 诊断用）：HDR 调色板项 → 反 PQ → 反原色矩阵 → 反 gamma → SDR 8-bit RGB。
    /// 与 <see cref="ConvertYcbcr"/> 严格互逆（在 8-bit 量化误差内）。
    /// </summary>
    internal static (int R, int G, int B) DecodeToSdr(int y, int cr, int cb, bool useBt601, HdrPaletteOptions opt)
    {
        double yn = (y - 16) / 219.0;
        double cbn = (cb - 128) / 224.0;
        double crn = (cr - 128) / 224.0;

        double pqR, pqG, pqB;
        if (opt.UseBt2020)
        {
            pqR = yn + Y2020CrDiv * crn;
            pqB = yn + Y2020CbDiv * cbn;
            pqG = (yn - Y2020R * pqR - Y2020B * pqB) / Y2020G;
        }
        else
        {
            pqR = yn + Y709CrDiv * crn;
            pqB = yn + Y709CbDiv * cbn;
            pqG = (yn - Y709R * pqR - Y709B * pqB) / Y709G;
        }

        double linR = PqDecode(pqR) / opt.ReferenceWhiteNits;
        double linG = PqDecode(pqG) / opt.ReferenceWhiteNits;
        double linB = PqDecode(pqB) / opt.ReferenceWhiteNits;

        // 反原色矩阵必须在**线性光**域做（正变换也是在线性光域做），之后再反 gamma。
        // 顺序搞反会把跨通道混合当成编码值混合，彩色项会出现 ~10% 的色差（白点不受影响，容易漏检）。
        if (opt.UseBt2020)
        {
            double rLin = Bt2020ToBt709[0] * linR + Bt2020ToBt709[1] * linG + Bt2020ToBt709[2] * linB;
            double gLin = Bt2020ToBt709[3] * linR + Bt2020ToBt709[4] * linG + Bt2020ToBt709[5] * linB;
            double bLin = Bt2020ToBt709[6] * linR + Bt2020ToBt709[7] * linG + Bt2020ToBt709[8] * linB;
            linR = rLin;
            linG = gLin;
            linB = bLin;
        }

        double srgbR = Math.Pow(Math.Clamp(linR, 0.0, 1.0), 1.0 / opt.Gamma);
        double srgbG = Math.Pow(Math.Clamp(linG, 0.0, 1.0), 1.0 / opt.Gamma);
        double srgbB = Math.Pow(Math.Clamp(linB, 0.0, 1.0), 1.0 / opt.Gamma);

        return (ClipByte(srgbR * 255.0), ClipByte(srgbG * 255.0), ClipByte(srgbB * 255.0));
    }

    // ================================================================ 结构分析 / 自检

    /// <summary>跳过记录头解析：返回 false 表示结构无法继续（供容错工具使用）。</summary>
    private static bool TryReadRecord(byte[] buf, int p, out byte type, out int size, out int data)
    {
        type = 0;
        size = 0;
        data = 0;
        if (p + HeaderSize > buf.Length) return false;
        if (buf[p] != 0x50 || buf[p + 1] != 0x47) return false;
        type = buf[p + 10];
        size = (buf[p + 11] << 8) | buf[p + 12];
        data = p + HeaderSize;
        return data + size <= buf.Length;
    }

    /// <summary>找第一个 PCS 的 video_height（SubtitleEdit <c>UsesBt601</c> 的输入）；0 = 没有可用 PCS。</summary>
    internal static int FindFirstVideoHeight(byte[] sup)
    {
        int p = 0;
        while (TryReadRecord(sup, p, out byte type, out int size, out int data))
        {
            if (type == PgsReader.TypePcs && size >= 4)
            {
                int h = (sup[data + 2] << 8) | sup[data + 3];
                if (h > 0) return h;
            }
            p = data + size;
        }
        return 0;
    }

    /// <summary>SubtitleEdit 的源矩阵规则：字幕高度 &lt; 720 → BT.601，否则 BT.709。</summary>
    internal static bool UsesBt601(int videoHeight) => videoHeight > 0 && videoHeight < 720;

    /// <summary>
    /// 逐记录对比输入 / 输出：段头（PTS/DTS/type/size）必须一致；PDS 只允许索引之外三个颜色字节变化，
    /// 索引与 T 也必须一致；非 PDS 段逐字节一致。用于命令行“结构不变性”报告与自检。
    /// </summary>
    internal static PgsHdrStructDiff CompareStructure(byte[] src, byte[] dst)
    {
        var diff = new PgsHdrStructDiff { SameLength = src.Length == dst.Length };
        int p = 0, q = 0;

        while (p < src.Length || q < dst.Length)
        {
            if (p >= src.Length || q >= dst.Length
                || p + HeaderSize > src.Length || q + HeaderSize > dst.Length
                || src[p] != 0x50 || src[p + 1] != 0x47
                || dst[q] != 0x50 || dst[q + 1] != 0x47)
            {
                diff.ChangedOtherBytes += src.Length - p + dst.Length - q;
                diff.Note += "（尾部/记录头不一致）";
                break;
            }

            // 记录头 13 字节：PG 标记 + PTS + DTS + type + size 必须完全一致
            bool headerSame = true;
            for (int k = 0; k < HeaderSize; k++)
            {
                if (src[p + k] != dst[q + k]) { headerSame = false; break; }
            }
            byte type = src[p + 10];
            int size = (src[p + 11] << 8) | src[p + 12];
            int data = p + HeaderSize;
            if (!headerSame)
            {
                diff.ChangedOtherBytes++;
                break;   // 头都变了就无法可靠继续对比
            }
            if (q + HeaderSize + size > dst.Length)
            {
                diff.ChangedOtherBytes++;
                break;
            }

            diff.SourceSegments++;
            diff.OutputSegments++;

            if (type == PgsReader.TypeOds)
                diff.OdsPayloadBytes += size;

            if (type != PgsReader.TypePds)
            {
                for (int k = 0; k < size; k++)
                    if (src[data + k] != dst[q + HeaderSize + k]) diff.ChangedOtherBytes++;
            }
            else
            {
                diff.PdsSegments++;
                if (size < 2)
                {
                    for (int k = 0; k < size; k++)
                        if (src[data + k] != dst[q + HeaderSize + k]) diff.ChangedOtherBytes++;
                }
                else
                {
                    int payload = size - 2;
                    int entryCount = payload / 5;
                    for (int k = 0; k < 2; k++)           // palette_id / version
                        if (src[data + k] != dst[q + HeaderSize + k]) diff.ChangedOtherBytes++;

                    for (int i = 0; i < entryCount; i++)
                    {
                        int so = data + 2 + i * 5;
                        int dofs = q + HeaderSize + 2 + i * 5;
                        diff.PaletteEntries++;
                        if (src[so] != dst[dofs]) diff.ChangedOtherBytes++;          // 索引
                        int changed = 0;
                        for (int c = 1; c <= 3; c++)                                  // Y / Cr / Cb
                        {
                            if (src[so + c] != dst[dofs + c])
                            {
                                changed++;
                                diff.ChangedColorBytes++;
                            }
                        }
                        if (changed > 0) diff.ChangedEntries++;
                        if (src[so + 4] != dst[dofs + 4]) diff.ChangedOtherBytes++;   // T（alpha）
                    }

                    int used = 2 + entryCount * 5;
                    for (int k = used; k < size; k++)                                 // 尾部非整项字节
                        if (src[data + k] != dst[q + HeaderSize + k]) diff.ChangedOtherBytes++;
                }
            }

            p = data + size;
            q += HeaderSize + size;
        }

        return diff;
    }

    /// <summary>
    /// 命令行报告用的调色板颜色快照：转换后的 Y 分布 + 白点（源 Y≥230、Cb/Cr≈128、T≥14）的落点。
    /// 只读分析，不参与转换本身。
    /// </summary>
    internal static List<string> DescribePaletteChange(byte[] src, byte[] dst)
    {
        var lines = new List<string>();
        if (src.Length == 0 || src.Length != dst.Length) return lines;

        var yValues = new List<int>();
        var histogram = new SortedDictionary<int, int>();
        var whiteAfter = new List<int>();
        int converted = 0;

        int p = 0;
        while (p + HeaderSize <= src.Length)
        {
            if (src[p] != 0x50 || src[p + 1] != 0x47) break;
            byte type = src[p + 10];
            int size = (src[p + 11] << 8) | src[p + 12];
            int data = p + HeaderSize;
            if (data + size > src.Length) break;

            if (type == PgsReader.TypePds && size >= 2)
            {
                int entryCount = (size - 2) / 5;
                for (int i = 0; i < entryCount; i++)
                {
                    int o = data + 2 + i * 5;
                    byte index = src[o];
                    byte sy = src[o + 1];
                    byte scr = src[o + 2];
                    byte scb = src[o + 3];
                    byte t = src[o + 4];
                    if (index == 0xFF || t < PgsReaderAlphaCrop) continue;   // 透明项不参与统计

                    int ny = dst[o + 1];
                    converted++;
                    yValues.Add(ny);
                    histogram[ny] = histogram.TryGetValue(ny, out int n) ? n + 1 : 1;
                    if (sy >= 230 && Math.Abs(scr - 128) <= 2 && Math.Abs(scb - 128) <= 2)
                        whiteAfter.Add(ny);
                }
            }

            p = data + size;
        }

        if (converted == 0) return lines;
        yValues.Sort();
        int median = yValues[yValues.Count / 2];
        lines.Add($"颜色快照：转换项 {converted:N0}；转换后 Y 最小 {yValues[0]} / 中位 {median} / 最大 {yValues[^1]}"
                  + (yValues[0] >= 16 && yValues[^1] <= 235 ? "（全部落在 16..235 受限范围）" : "（⚠ 有超出 16..235 受限范围）"));

        if (whiteAfter.Count > 0)
        {
            whiteAfter.Sort();
            int wmin = whiteAfter[0], wmax = whiteAfter[^1];
            var common = whiteAfter.GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(4)
                .Select(g => $"Y {g.Key}×{g.Count():N0}");
            lines.Add($"白点：源白色项（Y≥230、Cb/Cr≈128、T≥14）{whiteAfter.Count:N0} 个 → 转换后 Y {wmin}~{wmax}"
                      + $"（0x{wmin:X2}~0x{wmax:X2}）；最常见 {string.Join("、", common)}；"
                      + "203 nits 参考白的理论值 = 143（0x8F）");
        }
        else
        {
            lines.Add("白点：没有找到源白色项（Y≥230、Cb/Cr≈128、T≥14）");
        }

        var top = histogram.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(10)
            .Select(kv => $"{kv.Key}(0x{kv.Key:X2})×{kv.Value:N0}");
        lines.Add($"转换后 Y 分布（前 10）：{string.Join("、", top)}");
        return lines;
    }

    /// <summary>3×3 矩阵求逆（行优先 9 元素），失败时回退单位阵（常数矩阵不会失败）。</summary>
    private static double[] Invert3x3(double[] m)
    {
        double det = m[0] * (m[4] * m[8] - m[5] * m[7])
                   - m[1] * (m[3] * m[8] - m[5] * m[6])
                   + m[2] * (m[3] * m[7] - m[4] * m[6]);
        if (Math.Abs(det) < 1e-12) return new[] { 1.0, 0, 0, 0, 1.0, 0, 0, 0, 1.0 };
        double inv = 1.0 / det;
        return new[]
        {
            (m[4] * m[8] - m[5] * m[7]) * inv,
            (m[2] * m[7] - m[1] * m[8]) * inv,
            (m[1] * m[5] - m[2] * m[4]) * inv,
            (m[5] * m[6] - m[3] * m[8]) * inv,
            (m[0] * m[8] - m[2] * m[6]) * inv,
            (m[2] * m[3] - m[0] * m[5]) * inv,
            (m[3] * m[7] - m[4] * m[6]) * inv,
            (m[1] * m[6] - m[0] * m[7]) * inv,
            (m[0] * m[4] - m[1] * m[3]) * inv,
        };
    }
}
