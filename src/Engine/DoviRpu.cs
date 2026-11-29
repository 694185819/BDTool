using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 一条 Dolby Vision RPU（HEVC NAL type 62 / UNSPEC62）解析结果。
/// <para>
/// 字段顺序与解析方式完全照 <c>quietvoid/dovi_tool</c>（MIT）的
/// <c>dolby_vision/src/rpu/rpu_data_header.rs</c> + <c>rpu_data_mapping.rs</c> + <c>rpu_data_nlq.rs</c>
/// 实现（见 <see cref="DoviRpuParser"/> 注释里的逐字段出处），并用 FFmpeg
/// <c>libavcodec/dovi_rpudec.c</c> 的实测字段交叉核对。
/// </para>
/// </summary>
public sealed class DoviRpu
{
    // ---------------- rpu_data_header（dovi_rpu/src/rpu/rpu_data_header.rs::RpuDataHeader::parse） ----------------

    /// <summary>RPU 前缀字节，固定 25（0x19）。doVi 规范里的 rpu_nal_prefix。</summary>
    public int RpuNalPrefix { get; set; }

    /// <summary>rpu_type，固定 2（双层 / 单层 DV 都是 2）。</summary>
    public int RpuType { get; set; }

    /// <summary>rpu_format，零售盘实测 18（0x12）。bit8-10 为 0 表示带 profile 7 的 EL 字段。</summary>
    public int RpuFormat { get; set; }

    /// <summary>vdr_rpu_profile：0 = profile 5 系；1 = profile 7/8 系。</summary>
    public int VdrRpuProfile { get; set; }

    public int VdrRpuLevel { get; set; }
    public bool VdrSeqInfoPresentFlag { get; set; }
    public bool ChromaResamplingExplicitFilterFlag { get; set; }
    public int CoefficientDataType { get; set; }              // 0 或 1
    public int CoefficientLog2Denom { get; set; }             // cdt=0 时的 ue 值（零售盘 23）
    public int CoefficientLog2DenomLength { get; set; }       // cdt=0 → denom；cdt=1 → 32
    public int VdrRpuNormalizedIdc { get; set; }
    public bool BlVideoFullRangeFlag { get; set; }
    public int BlBitDepthMinus8 { get; set; }
    public int ElBitDepthMinus8 { get; set; }
    /// <summary>el_bit_depth 那个 ue 的高 8 位：bit0-4 = ext_mapping_idc_0_4，bit5-7 = ext_mapping_idc_5_7。</summary>
    public int ExtMappingIdc05 { get; set; }
    public int ExtMappingIdc57 { get; set; }
    public int VdrBitDepthMinus8 { get; set; }
    public bool SpatialResamplingFilterFlag { get; set; }
    public int ReservedZero3Bits { get; set; }
    public bool ElSpatialResamplingFilterFlag { get; set; }
    public bool DisableResidualFlag { get; set; }
    public bool VdrDmMetadataPresentFlag { get; set; }
    public bool UsePrevVdrRpuFlag { get; set; }
    public int PrevVdrRpuId { get; set; }

    // ---------------- rpu_data_mapping（dovi_rpu/src/rpu/rpu_data_mapping.rs::RpuDataMapping::parse） ----------------

    public int VdrRpuId { get; set; }
    public int MappingColorSpace { get; set; }
    public int MappingChromaFormatIdc { get; set; }

    /// <summary>三个分量各自的 num_pivots（= num_pivots_minus_2 + 2，2..9）。</summary>
    public int[] NumPivots { get; } = new int[3];

    /// <summary>
    /// 三个分量的 pivot 绝对位置（0..1023）。线上是“增量编码”：
    /// FFmpeg dovi_rpudec.c:557-563（<c>pivot += get_bits(gb, hdr->bl_bit_depth)</c>）
    /// 与 dovi_rpuenc.c:843-846（<c>put_bits(..., curve->pivots[i] - prev)</c>）互相印证；
    /// dovi_tool 侧按原值存取（不解释），本实现按解码器口径还原成绝对位置。
    /// </summary>
    public int[][] Pivots { get; } = { new int[0], new int[0], new int[0] };

    public int NumXPartitionsMinus1 { get; set; }
    public int NumYPartitionsMinus1 { get; set; }

    /// <summary>profile 7 的 NLQ 方法（0 = linear deadzone），无 NLQ 时为 -1。</summary>
    public int NlqMethodIdc { get; set; } = -1;

    /// <summary>NLQ 预测 pivot（按解码器口径累加成绝对值）。</summary>
    public int[] NlqPredPivotValue { get; } = new int[2];

    // ---------------- 结论字段 ----------------

    /// <summary>由 vdr_rpu_profile + 保留位推导的 DoVi profile（5 / 7 / 8 / 4，0 = 未知）。</summary>
    public int Profile { get; set; }

    /// <summary>profile 7 的增强层类型：MEL / FEL（判据同 dovi_tool RpuDataNlq::is_mel）；其他 profile 为空。</summary>
    public string ElType { get; set; } = "";

    /// <summary>映射参数是否完整解析（头字段解析成功后，映射/系数解析失败也不影响头字段使用）。</summary>
    public bool MappingOk { get; set; }

    /// <summary>CRC32（MPEG-2）校验是否通过。</summary>
    public bool CrcOk { get; set; }

    /// <summary>去掉防竞争字节后的 RPU 数据长度（不含尾部 0）。</summary>
    public int DataLength { get; set; }

    public int TrailingZeroes { get; set; }

    /// <summary>解析失败原因（null = 成功）。</summary>
    public string? Error { get; set; }

    /// <summary>能解析但不合规范的提示（例如 bl_bit_depth≠10；不影响“有 RPU”的判断）。</summary>
    public List<string> Warnings { get; } = new();

    public int BlBitDepth => BlBitDepthMinus8 + 8;
    public int ElBitDepth => ElBitDepthMinus8 + 8;
    public int VdrBitDepth => VdrBitDepthMinus8 + 8;

    public bool HasElFields => (RpuFormat & 0x700) == 0;

    /// <summary>用于判断“所有 RPU 形态一致”的签名（头 + 映射几何 + MEL/FEL）。</summary>
    public string Signature()
    {
        var piv = string.Join("/", Pivots.Select(p => string.Join(".", p)));
        return $"type={RpuType} fmt={RpuFormat} vp={VdrRpuProfile} vl={VdrRpuLevel} "
             + $"bl={BlBitDepth} el={ElBitDepth} vdr={VdrBitDepth} "
             + $"sp={BoolText(SpatialResamplingFilterFlag)} esp={BoolText(ElSpatialResamplingFilterFlag)} "
             + $"dis={BoolText(DisableResidualFlag)} np={string.Join("+", NumPivots)} piv={piv} "
             + $"nlq={(NlqMethodIdc < 0 ? "无" : NlqMethodIdc.ToString())} {ElType}";
    }

    /// <summary>头 + 映射关键参数的简写（报告用）。</summary>
    public string InfoText =>
        $"rpu_type={RpuType}, rpu_format={RpuFormat}, vdr_rpu_profile={VdrRpuProfile}, bl_bit_depth={BlBitDepth}, "
        + $"el_bit_depth={ElBitDepth}, vdr_bit_depth={VdrBitDepth}, num_pivots={string.Join("/", NumPivots)}, "
        + $"mapping_color_space={MappingColorSpace}, mapping_chroma_format_idc={MappingChromaFormatIdc}"
        + (NlqMethodIdc >= 0 ? $", nlq_method_idc={NlqMethodIdc}" : "");

    internal static string BoolText(bool v) => v ? "1" : "0";
}

/// <summary>
/// RPU（HEVC NAL 62）解析器。字段顺序来源（逐段对照）：
/// <list type="number">
/// <item>NAL 载荷先做 0x000003 防竞争字节清除（dovi_rpu/src/rpu/dovi_rpu.rs::parse_unspec62_nalu →
///   utils.rs::clear_start_code_emulation_prevention_3_byte）。</item>
/// <item>去掉尾部 0 字节，末字节必须是 0x80；末尾 4 字节是 CRC32（MPEG-2 多项式，范围 = 前缀字节之后的
///   全部数据）。来源：dovi_rpu.rs::parse（FINAL_BYTE / CRC32_TERMINATOR_BITS=40 / compute_crc32）。</item>
/// <item>前缀 0x19（25）→ 头：rpu_type(6) / rpu_format(11) / vdr_rpu_profile(4) / vdr_rpu_level(4) /
///   vdr_seq_info_present_flag(1) → [chroma_resampling_explicit_filter_flag(1) /
///   coefficient_data_type(2) / [coefficient_log2_denom ue] / vdr_rpu_normalized_idc(2) /
///   bl_video_full_range_flag(1) → 若 rpu_format&amp;0x700==0：bl_bit_depth_minus8 ue /
///   el_bit_depth_minus8 ue（高 8 位是 ext_mapping_idc）/ vdr_bit_depth_minus8 ue /
///   spatial_resampling_filter_flag(1) / reserved_zero_3bits(3) /
///   el_spatial_resampling_filter_flag(1) / disable_residual_flag(1)] /
///   vdr_dm_metadata_present_flag(1) / use_prev_vdr_rpu_flag(1) / [prev_vdr_rpu_id ue]。
///   来源：rpu_data_header.rs::RpuDataHeader::parse。</item>
/// <item>映射：vdr_rpu_id ue / mapping_color_space ue / mapping_chroma_format_idc ue；
///   每分量 num_pivots_minus_2 ue + pivots（bl_bit_depth 位定宽、增量累加）；
///   profile 7 追加 nlq_method_idc(3) + nlq_pred_pivot_value ×2（bl_bit_depth 位、累加）；
///   num_x_partitions_minus1 ue / num_y_partitions_minus1 ue；随后每分量每片的
///   mapping_idc ue（0=多项式：poly_order_minus1 ue + [顺序为 0 时 linear_interp_flag(1)] +
///   (order+2) 组 [coefficient_data_type==0 时 se 整数部分] + coefficient_log2_denom_length 位小数部分；
///   1=MMR：mmr_order_minus1(2) + 常数 + order+1 × 7 系数，同样的整数/小数组合）。
///   来源：rpu_data_mapping.rs::RpuDataMapping::parse / DoviPolynomialCurve::parse / DoviMMRCurve::parse。</item>
/// <item>NLQ（仅 profile 7 且 disable_residual=0）：每分量 nlq_offset（el_bit_depth 位）+
///   [cdt==0 时 vdr_in_max_int ue] + vdr_in_max（denom 位）+ linear deadzone 的
///   slope_int/slope/threshold_int/threshold。来源：rpu_data_nlq.rs::RpuDataNlq::parse；
///   MEL/FEL 判据见 RpuDataNlq::is_mel。</item>
/// </list>
/// 位读取语义：read_ue/read_se 是指数哥伦布；dovi_tool 里所有 <c>read_var(n)</c> 来自
/// bitstream-io 4.x 的 <c>BitRead::read_var(bits)</c> = 定宽 n 位读取（不等于“变长编码”）。
/// </summary>
public static class DoviRpuParser
{
    /// <summary>允许的最大 RPU 数据长度（防坏数据引发超大分配）。</summary>
    private const int MaxPayload = 1 << 20;

    /// <summary>
    /// 解析一个 HEVC NAL type 62 的载荷（<paramref name="nalPayload"/> = 2 字节 NAL 头之后的字节，
    /// 含 0x19 前缀与防竞争字节）。失败时返回的 <see cref="DoviRpu.Error"/> 非 null。
    /// </summary>
    public static DoviRpu Parse(byte[] nalPayload)
    {
        var rpu = new DoviRpu();
        if (nalPayload == null || nalPayload.Length < 3)
        {
            rpu.Error = $"RPU NAL 载荷过短（{(nalPayload?.Length ?? 0)} 字节）";
            return rpu;
        }
        if (nalPayload.Length > MaxPayload)
        {
            rpu.Error = $"RPU NAL 载荷异常大（{nalPayload.Length} 字节 > {MaxPayload}）";
            return rpu;
        }

        byte[] data = Unescape(nalPayload);
        rpu.DataLength = data.Length;

        int end = data.Length;
        while (end > 0 && data[end - 1] == 0) end--;
        rpu.TrailingZeroes = data.Length - end;
        if (end < 7)
        {
            rpu.Error = $"RPU 数据过短（{end} 字节，至少 7）";
            return rpu;
        }
        if (data[end - 1] != 0x80)
        {
            rpu.Error = $"RPU 末字节不是 0x80（0x{data[end - 1]:X2}）";
            return rpu;
        }

        int crcStart = end - 5;
        uint received = BE32(data, crcStart);
        uint computed = PmtSection.Crc32Mpeg(data.AsSpan(1, crcStart - 1));
        if (received != computed)
        {
            rpu.Error = $"RPU CRC32 不匹配（收到 0x{received:X8}，计算 0x{computed:X8}）";
            return rpu;
        }
        rpu.CrcOk = true;

        var br = new DvBitReader(data, 0, end);
        try
        {
            rpu.RpuNalPrefix = (int)br.Bits(8);
            if (rpu.RpuNalPrefix != 25)
            {
                rpu.Error = $"RPU 前缀字节不是 25/0x19（0x{rpu.RpuNalPrefix:X2}）";
                return rpu;
            }
            if (!ParseHeader(rpu, br))
                return rpu;      // Error 已设置
            rpu.Profile = ComputeProfile(rpu);
            if (rpu.UsePrevVdrRpuFlag)
            {
                rpu.MappingOk = true;
                return rpu;
            }
            ParseMapping(rpu, br);
            return rpu;
        }
        catch (InvalidDataException ex)
        {
            rpu.Error = "RPU 位数越界：" + ex.Message;
            if (rpu.Profile == 0) rpu.Profile = ComputeProfile(rpu);
            return rpu;
        }
    }

    /// <summary>便捷：解析成功（头 + CRC）返回 true；映射解析失败不算整体失败（头字段仍可用）。</summary>
    public static bool TryParse(byte[] nalPayload, out DoviRpu rpu, out string error)
    {
        rpu = Parse(nalPayload);
        error = rpu.Error ?? "";
        return rpu.Error == null;
    }

    /// <summary>与 dovi_tool RpuDataHeader::get_dovi_profile 一致。</summary>
    public static int ComputeProfile(DoviRpu h)
    {
        if (h.VdrRpuProfile == 0)
            return h.BlVideoFullRangeFlag ? 5 : 0;
        if (h.VdrRpuProfile == 1)
        {
            if (h.ElSpatialResamplingFilterFlag && !h.DisableResidualFlag)
                return h.VdrBitDepthMinus8 == 4 ? 7 : 4;
            return 8;
        }
        return 0;
    }

    private static bool ParseHeader(DoviRpu rpu, DvBitReader br)
    {
        rpu.RpuType = (int)br.Bits(6);
        if (rpu.RpuType != 2)
        {
            rpu.Error = $"rpu_type={rpu.RpuType}，DV RPU 应为 2";
            return false;
        }
        rpu.RpuFormat = (int)br.Bits(11);
        rpu.VdrRpuProfile = (int)br.Bits(4);
        rpu.VdrRpuLevel = (int)br.Bits(4);
        rpu.VdrSeqInfoPresentFlag = br.Bit() != 0;

        if (rpu.VdrSeqInfoPresentFlag)
        {
            rpu.ChromaResamplingExplicitFilterFlag = br.Bit() != 0;
            rpu.CoefficientDataType = (int)br.Bits(2);
            if (rpu.CoefficientDataType == 0)
            {
                rpu.CoefficientLog2Denom = (int)CheckedUe(br, 0, 64, "coefficient_log2_denom");
                rpu.CoefficientLog2DenomLength = rpu.CoefficientLog2Denom;
            }
            else if (rpu.CoefficientDataType == 1)
            {
                rpu.CoefficientLog2DenomLength = 32;
            }
            else
            {
                rpu.Error = $"coefficient_data_type={rpu.CoefficientDataType} 非法（只能是 0/1）";
                return false;
            }

            rpu.VdrRpuNormalizedIdc = (int)br.Bits(2);
            rpu.BlVideoFullRangeFlag = br.Bit() != 0;

            if (rpu.HasElFields)
            {
                rpu.BlBitDepthMinus8 = (int)CheckedUe(br, 0, 16, "bl_bit_depth_minus8");
                int elRaw = (int)CheckedUe(br, 0, 0xFFFF, "el_bit_depth_minus8");
                rpu.ElBitDepthMinus8 = elRaw & 0xFF;
                int ext = elRaw >> 8;
                rpu.ExtMappingIdc05 = ext & 0x1F;
                rpu.ExtMappingIdc57 = ext >> 5;
                rpu.VdrBitDepthMinus8 = (int)CheckedUe(br, 0, 16, "vdr_bit_depth_minus8");
                rpu.SpatialResamplingFilterFlag = br.Bit() != 0;
                rpu.ReservedZero3Bits = (int)br.Bits(3);
                rpu.ElSpatialResamplingFilterFlag = br.Bit() != 0;
                rpu.DisableResidualFlag = br.Bit() != 0;
            }
        }

        rpu.VdrDmMetadataPresentFlag = br.Bit() != 0;
        rpu.UsePrevVdrRpuFlag = br.Bit() != 0;
        if (rpu.UsePrevVdrRpuFlag)
            rpu.PrevVdrRpuId = (int)CheckedUe(br, 0, 15, "prev_vdr_rpu_id");

        Validate(rpu);
        return true;
    }

    private static void ParseMapping(DoviRpu rpu, DvBitReader br)
    {
        try
        {
            int blBits = Math.Clamp(rpu.BlBitDepth, 8, 32);
            int denomBits = Math.Clamp(rpu.CoefficientLog2DenomLength, 0, 32);
            int elBits = Math.Clamp(rpu.ElBitDepth, 8, 32);

            rpu.VdrRpuId = (int)CheckedUe(br, 0, 15, "vdr_rpu_id");
            rpu.MappingColorSpace = (int)CheckedUe(br, 0, 8, "mapping_color_space");
            rpu.MappingChromaFormatIdc = (int)CheckedUe(br, 0, 8, "mapping_chroma_format_idc");

            for (int cmp = 0; cmp < 3; cmp++)
            {
                int numPivotsMinus2 = (int)CheckedUe(br, 0, 7, "num_pivots_minus_2");
                int count = numPivotsMinus2 + 2;
                rpu.NumPivots[cmp] = count;
                var pivots = new int[count];
                long acc = 0;
                for (int i = 0; i < count; i++)
                {
                    acc += br.Bits(blBits);
                    pivots[i] = (int)Math.Min(acc, 65535);
                }
                rpu.Pivots[cmp] = pivots;
            }

            if (rpu.HasElFields && !rpu.DisableResidualFlag)
            {
                rpu.NlqMethodIdc = (int)br.Bits(3);
                if (rpu.NlqMethodIdc != 0)
                    throw new InvalidDataException(
                        $"nlq_method_idc={rpu.NlqMethodIdc} 非 0（规范只定义 0 = linear deadzone）");
                long acc = 0;
                int[] nlq = new int[2];
                for (int i = 0; i < 2; i++)
                {
                    acc += br.Bits(blBits);
                    nlq[i] = (int)Math.Min(acc, 65535);
                }
                Array.Copy(nlq, rpu.NlqPredPivotValue, 2);
            }

            rpu.NumXPartitionsMinus1 = (int)CheckedUe(br, 0, 4095, "num_x_partitions_minus1");
            rpu.NumYPartitionsMinus1 = (int)CheckedUe(br, 0, 4095, "num_y_partitions_minus1");

            for (int cmp = 0; cmp < 3; cmp++)
            {
                int pieces = rpu.NumPivots[cmp] - 1;
                for (int piece = 0; piece < pieces; piece++)
                {
                    uint mappingIdc = br.Ue();
                    if (mappingIdc == 0)          // MAPPING_POLYNOMIAL
                    {
                        int order = (int)CheckedUe(br, 0, 1, "poly_order_minus1");
                        if (order == 0)
                        {
                            bool linear = br.Bit() != 0;
                            if (linear)
                                throw new InvalidDataException(
                                    "polynomial linear_interp_flag=1（dovi_tool 对该形态同样拒绝解析）");
                        }
                        int coefCount = order + 2;
                        for (int j = 0; j < coefCount; j++)
                        {
                            if (rpu.CoefficientDataType == 0) br.Se();
                            br.Skip(denomBits);
                        }
                    }
                    else if (mappingIdc == 1)     // MAPPING_MMR
                    {
                        int order = (int)br.Bits(2);
                        if (order > 2)
                            throw new InvalidDataException($"mmr_order_minus1={order} 越界（应 ≤ 2）");
                        if (rpu.CoefficientDataType == 0) br.Se();
                        br.Skip(denomBits);
                        for (int j = 0; j <= order; j++)
                            for (int k = 0; k < 7; k++)
                            {
                                if (rpu.CoefficientDataType == 0) br.Se();
                                br.Skip(denomBits);
                            }
                    }
                    else
                    {
                        throw new InvalidDataException($"mapping_idc={mappingIdc} 非法（只能是 0/1）");
                    }
                }
            }

            if (rpu.NlqMethodIdc >= 0)
                ParseNlq(rpu, br, elBits, denomBits);

            rpu.MappingOk = true;
        }
        catch (Exception ex) when (ex is InvalidDataException || ex is ArgumentOutOfRangeException)
        {
            rpu.MappingOk = false;
            rpu.Warnings.Add("映射/NLQ 参数解析失败：" + ex.Message);
        }
    }

    /// <summary>rpu_data_nlq.rs::RpuDataNlq::parse；MEL 判据见 is_mel（三通道全为默认零值）。</summary>
    private static void ParseNlq(DoviRpu rpu, DvBitReader br, int elBits, int denomBits)
    {
        bool mel = true;
        for (int cmp = 0; cmp < 3; cmp++)
        {
            long offset = br.Bits(elBits);                                  // nlq_offset
            long vdrInMaxInt = 0;
            if (rpu.CoefficientDataType == 0) vdrInMaxInt = br.Ue();        // vdr_in_max 整数部分（se 前身是 ue）
            long vdrInMax = br.Skip(denomBits);                             // vdr_in_max 小数部分
            long slopeInt = 0, thresholdInt = 0;
            if (rpu.NlqMethodIdc == 0)
            {
                if (rpu.CoefficientDataType == 0) slopeInt = br.Ue();
                long slope = br.Skip(denomBits);
                if (rpu.CoefficientDataType == 0) thresholdInt = br.Ue();
                long threshold = br.Skip(denomBits);
                if (offset != 0 || vdrInMaxInt != 1 || vdrInMax != 0
                    || slopeInt != 0 || slope != 0 || thresholdInt != 0 || threshold != 0)
                    mel = false;
            }
            else if (offset != 0 || vdrInMaxInt != 1 || vdrInMax != 0)
            {
                mel = false;
            }
        }
        rpu.ElType = mel ? "MEL" : "FEL";
    }

    private static uint CheckedUe(DvBitReader br, uint min, uint max, string name)
    {
        uint v = br.Ue();
        if (v < min || v > max)
            throw new InvalidDataException($"{name}={v} 越界（允许 {min}..{max}）");
        return v;
    }

    /// <summary>与 dovi_tool RpuDataHeader::validate 同口径的“规范值”提示（不当作解析失败）。</summary>
    private static void Validate(DoviRpu rpu)
    {
        if (rpu.HasElFields)
        {
            if (rpu.BlBitDepthMinus8 != 2)
                rpu.Warnings.Add($"bl_bit_depth={rpu.BlBitDepth}（规范值 10）");
            if (rpu.ElBitDepthMinus8 != 2)
                rpu.Warnings.Add($"el_bit_depth={rpu.ElBitDepth}（规范值 10）");
            if (rpu.VdrBitDepthMinus8 > 6)
                rpu.Warnings.Add($"vdr_bit_depth={rpu.VdrBitDepth} 偏大（≤14）");
        }
        if (rpu.VdrRpuLevel != 0)
            rpu.Warnings.Add($"vdr_rpu_level={rpu.VdrRpuLevel}（规范值 0）");
    }

    /// <summary>清 0x000003 防竞争字节（dovi_tool utils::clear_start_code_emulation_prevention_3_byte）。</summary>
    public static byte[] Unescape(byte[] data)
    {
        if (data.Length <= 2) return data;
        var outBuf = new byte[data.Length];
        int n = 0;
        outBuf[n++] = data[0];
        outBuf[n++] = data[1];
        for (int i = 2; i < data.Length; i++)
        {
            if (data[i - 2] == 0 && data[i - 1] == 0 && data[i] == 3) continue;
            outBuf[n++] = data[i];
        }
        if (n != data.Length) Array.Resize(ref outBuf, n);
        return outBuf;
    }

    private static uint BE32(byte[] b, int o) =>
        ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
}

/// <summary>RPU 用的按位读取器：指数哥伦布 ue/se + 定宽读取（越界抛 InvalidDataException）。</summary>
internal sealed class DvBitReader
{
    private readonly byte[] _d;
    private readonly int _endBit;
    private int _pos;

    public DvBitReader(byte[] data, int startBit, int endBit)
    {
        _d = data;
        _pos = startBit;
        _endBit = Math.Min(endBit * 8, data.Length * 8);
    }

    public int Bit()
    {
        if (_pos >= _endBit) throw new InvalidDataException($"已到 RPU 末尾（位 {_pos}/{_endBit}）");
        int v = (_d[_pos >> 3] >> (7 - (_pos & 7))) & 1;
        _pos++;
        return v;
    }

    public uint Bits(int n)
    {
        if (n < 0) throw new InvalidDataException("位宽为负");
        if (n == 0) return 0;
        if (_pos + n > _endBit) throw new InvalidDataException($"读取 {n} 位越界（位 {_pos}，末尾 {_endBit}）");
        uint v = 0;
        for (int i = 0; i < n; i++)
        {
            v = (v << 1) | (uint)((_d[_pos >> 3] >> (7 - (_pos & 7))) & 1);
            _pos++;
        }
        return v;
    }

    /// <summary>读 n 位并丢弃（用于只跳过不解释的字段，返回原值）。</summary>
    public long Skip(int n) => Bits(n);

    /// <summary>exp-Golomb ue(v)。</summary>
    public uint Ue()
    {
        int zeros = 0;
        while (Bit() == 0)
        {
            zeros++;
            if (zeros > 31) throw new InvalidDataException("ue(v) 前导零过多");
        }
        if (zeros == 0) return 0;
        return (uint)((1L << zeros) - 1 + Bits(zeros));
    }

    /// <summary>exp-Golomb se(v)。</summary>
    public long Se()
    {
        uint code = Ue();
        long m = (code + 1L) / 2;
        return (code & 1) != 0 ? m : -m;
    }
}
