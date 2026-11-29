using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 【AA】杜比视界体检（<see cref="DvCheck"/> / <see cref="DoviRpuParser"/>）自检：
///   AA1 合成 RPU（HEVC NAL type 62）——按 dovi_tool 的 rpu_data_header / rpu_data_mapping / rpu_data_nlq
///       结构逐位构造并算 CRC32，解析出 rpu_type=2 / profile 7 / bl_bit_depth=10 / num_pivots=2 /
///       pivot 0..1023 / MEL 与 FEL 判据；
///   AA2 篡改 RPU 一个数据字节 → CRC32 必失败（报 "CRC32 不匹配"）；
///   AA3 合成 DV 盘（STN 主视频 drt=1 + DV 增强层条目 drt=2 + 3.5 静态元数据；m2ts 里 BL 3 帧 + EL 3 帧
///       每帧带 RPU）→ DvCheck 报 profile 7（双层 BL+MEL）、RPU 覆盖 3/3 帧、EL 与 el_present 一致、0 错误；
///   AA4 普通 HDR10 盘（无 DV 标记、无 RPU）→ DvCheck 报 "未检测到 Dolby Vision"，LooksLikeDv=false；
///   AA5 盘级标记 el_present_flag=1（PMT 的 DOVI descriptor）但盘上没有 EL → 报一致性错误；
///   AA6 3.5 静态元数据块字段级解析（drt / maxCLL / maxFALL / mastering primaries）；
///   AA7 DOVI 配置记录（PMT descriptor 0xB0）字段级解析（dv_version / dv_profile / dv_level / flags / 兼容标记）；
///   AA8 --dvcheck 命令行集成（子进程）：退出码 0、报告含 "Dolby Vision 体检" 与 profile 7；--help 含 --dvcheck。
/// 全部为合成数据（不读真实盘、不依赖 ffmpeg），秒级。
/// </summary>
public static partial class SelfTest
{
    private static void RunDolbyVision(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【AA】杜比视界体检（DvCheck / DoviRpuParser：盘级标记 + 流内 RPU + 增强层一致性）");

        // ---------------------------------------------------------------- AA1
        c.Item("AA1 合成 RPU（NAL 62）：CRC 通过、profile 7、pivot/NLQ 字段正确（MEL / FEL 判据）", () =>
        {
            var mel = DvBuildRpuPayload(mel: true);
            var rpu = DoviRpuParser.Parse(mel);
            Must(rpu.Error == null, "合成 RPU 解析失败：" + rpu.Error);
            Must(rpu.CrcOk, "合成 RPU 的 CRC32 未通过");
            Must(rpu.RpuNalPrefix == 25, $"rpu_nal_prefix={rpu.RpuNalPrefix}，期望 25");
            Must(rpu.RpuType == 2, $"rpu_type={rpu.RpuType}，期望 2");
            Must(rpu.RpuFormat == 18, $"rpu_format={rpu.RpuFormat}，期望 18");
            Must(rpu.Profile == 7, $"推导 profile={rpu.Profile}，期望 7");
            Must(rpu.BlBitDepth == 10 && rpu.ElBitDepth == 10 && rpu.VdrBitDepth == 12,
                 $"位深 bl/el/vdr = {rpu.BlBitDepth}/{rpu.ElBitDepth}/{rpu.VdrBitDepth}，期望 10/10/12");
            Must(rpu.NumPivots.SequenceEqual(new[] { 2, 2, 2 }),
                 "num_pivots=" + string.Join("/", rpu.NumPivots) + "，期望 2/2/2");
            Must(rpu.Pivots[0].Length == 2 && rpu.Pivots[0][0] == 0 && rpu.Pivots[0][1] == 1023,
                 "亮度 pivot=" + string.Join(",", rpu.Pivots[0]) + "，期望 0,1023（增量累加）");
            Must(rpu.NlqMethodIdc == 0, $"nlq_method_idc={rpu.NlqMethodIdc}，期望 0");
            Must(rpu.ElType == "MEL", $"MEL 判据：{rpu.ElType}，期望 MEL");

            var fel = DoviRpuParser.Parse(DvBuildRpuPayload(mel: false, nlqOffset: 512));
            Must(fel.Error == null, "FEL 变体解析失败：" + fel.Error);
            Must(fel.ElType == "FEL", $"FEL 判据：{fel.ElType}，期望 FEL（NLQ offset=512）");
        });

        // ---------------------------------------------------------------- AA2
        c.Item("AA2 篡改 RPU 一个数据字节 → CRC32 必失败（不静默接受坏 RPU）", () =>
        {
            var payload = DvBuildRpuPayload(mel: true);   // 已含 CRC 与防竞争字节
            Must(payload.Length > 32, $"合成 RPU 载荷只有 {payload.Length} 字节，样本太短");
            payload[30] ^= 0x5A;                          // 改数据但不重算 CRC
            var broken = DoviRpuParser.Parse(payload);
            Must(broken.Error != null, "坏 RPU 却解析成功（没有做 CRC 校验）");
            Must(broken.Error!.Contains("CRC32", StringComparison.Ordinal),
                 "坏 RPU 的错误信息应指出 CRC32：" + broken.Error);
        });

        // ---------------------------------------------------------------- AA3
        c.Item("AA3 合成 DV 盘（BL 3 帧 + EL 3 帧各带 RPU）→ profile 7、RPU 覆盖 3/3、EL 一致、0 错误", () =>
        {
            var root = Path.Combine(tempDir, "AA3");
            DvBuildDisc(root, DvDiscKind.DolbyVisionProfile7);

            var report = DvCheck.Run(root, new DvCheckOptions { SampleBytes = 0 });   // 合成盘很小：整段全量
            Must(report.IsDolbyVision, "合成 DV 盘却没检测到 Dolby Vision");
            Must(report.Errors == 0, $"出现 {report.Errors} 处错误：" + DvFailedText(report));
            Must(report.Warnings == 0, $"出现 {report.Warnings} 处提示：" + DvFailedText(report));

            var text = DvCheck.Format(report);
            Must(text.Contains("Dolby Vision 体检", StringComparison.Ordinal), "报告缺少标题");
            Must(text.Contains("profile 7", StringComparison.Ordinal), "报告没有 profile 7：" + DvLineOf(text, "盘级标记"));
            Must(text.Contains("3 帧中 3 帧带 RPU", StringComparison.Ordinal), "RPU 覆盖率不对：" + DvLineOf(text, "RPU 覆盖"));
            Must(text.Contains("检测到 EL 流（PID 0x1015", StringComparison.Ordinal), "增强层结论不对：" + DvLineOf(text, "增强层"));
            Must(text.Contains("rpu_type=2", StringComparison.Ordinal), "RPU 参数结论不对：" + DvLineOf(text, "RPU 参数"));
            Must(text.Contains("结论：DV profile 7", StringComparison.Ordinal), "总结论不对：" + DvLineOf(text, "结论："));
        });

        // ---------------------------------------------------------------- AA4
        c.Item("AA4 普通 HDR10 盘（无 DV 标记、无 RPU）→ 正确报「未检测到 Dolby Vision」", () =>
        {
            var root = Path.Combine(tempDir, "AA4");
            DvBuildDisc(root, DvDiscKind.Hdr10);

            var pl = MplsParser.Parse(Path.Combine(root, "BDMV", "PLAYLIST", "00001.mpls"));
            Must(!DvCheck.LooksLikeDv(new[] { pl }, out _), "HDR10 盘被误判为有 DV 迹象");

            var report = DvCheck.Run(root, new DvCheckOptions { SampleBytes = 0 });
            Must(!report.IsDolbyVision, "普通 HDR10 盘被误判为 Dolby Vision");
            Must(report.Errors == 0, "无 DV 盘不应报错误：" + DvFailedText(report));
            var text = DvCheck.Format(report);
            Must(text.Contains("未检测到 Dolby Vision", StringComparison.Ordinal), "报告没有「无 DV」结论：" + text);
            Must(text.Contains("[—] 盘级标记", StringComparison.Ordinal), "盘级标记项应为 —（未检测到）：" + DvLineOf(text, "["));
        });

        // ---------------------------------------------------------------- AA5
        c.Item("AA5 标记 el_present_flag=1 但盘上没有 EL 流 → 报一致性错误（不能判为完整）", () =>
        {
            var root = Path.Combine(tempDir, "AA5");
            DvBuildDisc(root, DvDiscKind.MarkerOnlyConfigNoEl);

            var report = DvCheck.Run(root, new DvCheckOptions { SampleBytes = 0 });
            Must(report.Errors > 0, "标记与流内不一致却没报错误");
            var text = DvCheck.Format(report);
            Must(text.Contains("el_present_flag", StringComparison.Ordinal),
                 "错误明细没有指出 el_present_flag 不一致：" + text);
            var consistency = report.Item("一致性");
            Must(consistency != null && consistency.Status == DvStatus.Error,
                 "「一致性」项状态应为 Error：" + (consistency?.Status.ToString() ?? "缺失"));
        });

        // ---------------------------------------------------------------- AA6
        c.Item("AA6 MPLS 3.5 静态元数据块：drt / maxCLL / maxFALL / mastering 字段级解析正确", () =>
        {
            var block = DvStaticMetaBlock(drt: 1, maxCll: 9978, maxFall: 533);
            Must(DvStaticMetadataParser.TryParse(block, out var entries, out var err),
                 "3.5 块解析失败：" + err);
            Must(entries.Count == 1, $"条目数 {entries.Count}，期望 1");
            var e0 = entries[0];
            Must(e0.DynamicRangeType == 1, $"dynamic_range_type={e0.DynamicRangeType}，期望 1（HDR10）");
            Must(e0.MaxCll == 9978, $"maxCLL={e0.MaxCll}，期望 9978");
            Must(e0.MaxFall == 533, $"maxFALL={e0.MaxFall}，期望 533");
            Must(e0.PrimaryX[0] == 13250 && e0.PrimaryY[0] == 34500,
                 $"红色主基色=({e0.PrimaryX[0]},{e0.PrimaryY[0]})，期望 (13250,34500)");
            Must(e0.MaxDisplayMasteringLuminance == 4000 && e0.MinDisplayMasteringLuminance == 50,
                 $"mastering={e0.MaxDisplayMasteringLuminance}/{e0.MinDisplayMasteringLuminance}，期望 4000/50");

            // 长度字段不足时必须拒绝，而不是读到越界
            var bad = (byte[])block.Clone();
            WriteBe32(bad, 0, 12);
            Must(!DvStaticMetadataParser.TryParse(bad, out _, out var badErr), "非法 length 却解析成功");
            Must(badErr.Length > 0, "非法 length 没有给出原因");
        });

        // ---------------------------------------------------------------- AA7
        c.Item("AA7 PMT 的 DOVI 配置记录（descriptor 0xB0）：dv_version / profile / level / flags 字段级解析", () =>
        {
            var payload = DvBuildDoviDescriptorPayload(profile: 7, level: 6,
                rpu: true, el: true, bl: true, compat: 1);
            Must(payload.Length == 5, $"descriptor 载荷 {payload.Length} 字节，期望 5");
            Must(DoviConfigRecord.TryParsePayload(payload, "test", out var rec, out var err),
                 "DOVI descriptor 解析失败：" + err);
            Must(rec!.DvVersionMajor == 1 && rec.DvVersionMinor == 0,
                 $"dv_version={rec.DvVersionMajor}.{rec.DvVersionMinor}，期望 1.0");
            Must(rec.DvProfile == 7, $"dv_profile={rec.DvProfile}，期望 7");
            Must(rec.DvLevel == 6, $"dv_level={rec.DvLevel}，期望 6");
            Must(rec.RpuPresentFlag && rec.ElPresentFlag && rec.BlPresentFlag,
                 "rpu/el/bl present 三个标志解析错误");
            Must(rec.DvBlSignalCompatibilityId == 1,
                 $"dv_bl_signal_compatibility_id={rec.DvBlSignalCompatibilityId}，期望 1（HDR10）");

            // 单层形态（bl_present=0）长度 7 字节，带 dependency_pid
            var single = DvBuildDoviDescriptorPayload(profile: 8, level: 0, rpu: true, el: false, bl: false, compat: 0, depPid: 0x1011);
            Must(single.Length == 7, $"单层 descriptor 载荷 {single.Length} 字节，期望 7");
            Must(DoviConfigRecord.TryParsePayload(single, "test", out var rec2, out var err2),
                 "单层 DOVI descriptor 解析失败：" + err2);
            Must(rec2!.DependencyPid == 0x1011, $"dependency_pid=0x{rec2.DependencyPid:X4}，期望 0x1011");
            Must(!rec2.BlPresentFlag, "bl_present_flag 应为 0");
        });

        // ---------------------------------------------------------------- AA8
        c.Item("AA8 --dvcheck 命令行集成：合成 DV 盘退出码 0、报告含 profile 7；--help 列出 --dvcheck", () =>
        {
            var root = Path.Combine(tempDir, "AA8");
            DvBuildDisc(root, DvDiscKind.DolbyVisionProfile7);
            var reportPath = Path.Combine(tempDir, "AA8_dvcheck.txt");
            var (exit, stdout) = RunBDToolCli("--dvcheck", root, reportPath, "--mpls", "00001.mpls");
            var text = File.Exists(reportPath) ? File.ReadAllText(reportPath) : stdout;
            Must(exit == 0, $"--dvcheck 退出码 {exit} ≠ 0：" + Flatten(text));
            Must(text.Contains("Dolby Vision 体检", StringComparison.Ordinal), "报告缺少标题：" + Flatten(text));
            Must(text.Contains("profile 7", StringComparison.Ordinal), "报告没有 profile 7：" + Flatten(text));

            var (helpExit, helpOut) = RunBDToolCli("--help");
            Must(helpExit == 0, $"--help 退出码 {helpExit} ≠ 0");
            Must(helpOut.Contains("--dvcheck", StringComparison.Ordinal), "--help 里没有列出 --dvcheck");
        });
    }

    // ================================================================ 合成 RPU

    /// <summary>
    /// 按 dovi_tool 的 RPU 结构逐位构造一条 RPU 的 RBSP（含 0x19 前缀、不含 CRC 与 0x80 结尾）。
    /// 结构：rpu_data_header（rpu_type/rpu_format/vdr_rpu_profile/level/seq_info/EL 字段/depth）→
    /// rpu_data_mapping（每分量 2 个 pivot：0 与 1023，增量编码；profile 7 的 NLQ 预测 pivot + 多项式系数）→
    /// rpu_data_nlq（NLQ offset / vdr_in_max / linear deadzone）。
    /// </summary>
    private static byte[] DvBuildRpuRbsp(bool mel, int nlqOffset = 0)
    {
        var w = new DvTestBits();
        w.Put(8, 0x19);              // rpu_nal_prefix
        w.Put(6, 2);                 // rpu_type
        w.Put(11, 18);               // rpu_format
        w.Put(4, 1);                 // vdr_rpu_profile = 1（profile 7/8 系）
        w.Put(4, 0);                 // vdr_rpu_level
        w.Put(1, 1);                 // vdr_seq_info_present_flag
        w.Put(1, 0);                 // chroma_resampling_explicit_filter_flag
        w.Put(2, 0);                 // coefficient_data_type = 0
        w.PutUe(23);                 // coefficient_log2_denom
        w.Put(2, 1);                 // vdr_rpu_normalized_idc
        w.Put(1, 0);                 // bl_video_full_range_flag
        w.PutUe(2);                  // bl_bit_depth_minus8 = 2（10bit）
        w.PutUe(2);                  // el_bit_depth_minus8 = 2（高位 ext_mapping_idc = 0）
        w.PutUe(4);                  // vdr_bit_depth_minus8 = 4（12bit）
        w.Put(1, 0);                 // spatial_resampling_filter_flag
        w.Put(3, 0);                 // reserved_zero_3bits
        w.Put(1, 1);                 // el_spatial_resampling_filter_flag
        w.Put(1, 0);                 // disable_residual_flag = 0（profile 7 带残差）
        w.Put(1, 1);                 // vdr_dm_metadata_present_flag
        w.Put(1, 0);                 // use_prev_vdr_rpu_flag
        w.PutUe(0);                  // vdr_rpu_id
        w.PutUe(0);                  // mapping_color_space
        w.PutUe(0);                  // mapping_chroma_format_idc
        for (int cmp = 0; cmp < 3; cmp++)
        {
            w.PutUe(0);              // num_pivots_minus_2 = 0 → 2 个 pivot
            w.Put(10, 0);            // 增量 pivot[0] = 0
            w.Put(10, 1023);         // 增量 pivot[1] = 1023（累加后 0,1023）
        }
        w.Put(3, 0);                 // nlq_method_idc = 0（linear deadzone）
        w.Put(10, 0);                // nlq_pred_pivot_value[0]（增量）
        w.Put(10, 1023);             // nlq_pred_pivot_value[1]（增量）
        w.PutUe(0);                  // num_x_partitions_minus1
        w.PutUe(0);                  // num_y_partitions_minus1
        for (int cmp = 0; cmp < 3; cmp++)
        {
            w.PutUe(0);              // mapping_idc = 0（polynomial）
            w.PutUe(0);              // poly_order_minus1 = 0
            w.Put(1, 0);             // linear_interp_flag = 0
            for (int j = 0; j < 2; j++)
            {
                w.PutSe(0);          // 整数部分 se(v)
                w.Put(23, 0);        // 小数部分（coefficient_log2_denom_length = 23 位定宽）
            }
        }
        for (int cmp = 0; cmp < 3; cmp++)
        {
            w.Put(10, mel ? 0 : nlqOffset);   // nlq_offset
            w.PutUe(1);                       // vdr_in_max 整数部分 = 1（MEL 默认）
            w.Put(23, 0);                     // vdr_in_max 小数部分
            w.PutUe(0); w.Put(23, 0);         // linear_deadzone_slope
            w.PutUe(0); w.Put(23, 0);         // linear_deadzone_threshold
        }
        return w.Finish();                    // 自动按 0 对齐到字节边界（rpu_alignment_zero_bit）
    }

    /// <summary>RBSP → 追加 CRC32（MPEG-2，范围 = 前缀字节之后到 CRC 之前）+ 0x80。</summary>
    private static byte[] DvWithCrc(byte[] rbsp)
    {
        uint crc = MpegCrc32(rbsp.AsSpan(1));
        var withCrc = new List<byte>(rbsp) { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc, 0x80 };
        return withCrc.ToArray();
    }

    /// <summary>构造完整的 NAL 62 载荷（含 NAL 头之后的防竞争字节；可直接喂 DoviRpuParser.Parse）。</summary>
    private static byte[] DvBuildRpuPayload(bool mel, int nlqOffset = 0)
        => DvEmulate(DvWithCrc(DvBuildRpuRbsp(mel, nlqOffset)));

    /// <summary>
    /// 按 dovi_tool add_start_code_emulation_prevention_3_byte 的规则插入 0x03
    /// （判断窗口取“已输出的字节”，与 dovi_tool 的原地插入语义一致）。
    /// </summary>
    private static byte[] DvEmulate(byte[] data)
    {
        var outList = new List<byte>(data.Length + 8);
        foreach (byte b in data)
        {
            if (outList.Count >= 2 && outList[^2] == 0 && outList[^1] == 0 && b <= 3) outList.Add(0x03);
            outList.Add(b);
        }
        return outList.ToArray();
    }

    private sealed class DvTestBits
    {
        private readonly List<byte> _bytes = new();
        private int _acc, _n;

        public void Put(int bits, long value)
        {
            for (int i = bits - 1; i >= 0; i--) PutBit((int)((value >> i) & 1));
        }

        public void PutBit(int b)
        {
            _acc = (_acc << 1) | (b & 1);
            if (++_n == 8) { _bytes.Add((byte)_acc); _acc = 0; _n = 0; }
        }

        public void PutUe(int v)
        {
            int code = v + 1;
            int len = 0;
            for (int t = code; t > 0; t >>= 1) len++;
            for (int i = 1; i < len; i++) PutBit(0);
            Put(len, code);
        }

        public void PutSe(int v) => PutUe(v <= 0 ? -2 * v : 2 * v - 1);

        public byte[] Finish()
        {
            if (_n > 0) { _acc <<= 8 - _n; _bytes.Add((byte)_acc); _acc = 0; _n = 0; }
            return _bytes.ToArray();
        }
    }

    // ================================================================ 合成 DV 盘

    private enum DvDiscKind
    {
        /// <summary>DV profile 7：STN 有 DV 增强层条目，BL/EL 每帧带 RPU。</summary>
        DolbyVisionProfile7,
        /// <summary>普通 HDR10：只有主视频（drt=1），没有 RPU。</summary>
        Hdr10,
        /// <summary>只在 PMT 的 DOVI 描述符里标 DV（el_present=1），但盘上没有 EL/RPU。</summary>
        MarkerOnlyConfigNoEl,
    }

    private static void DvBuildDisc(string root, DvDiscKind kind)
    {
        var bdmv = Path.Combine(root, "BDMV");
        var playlistDir = Path.Combine(bdmv, "PLAYLIST");
        var streamDir = Path.Combine(bdmv, "STREAM");
        Directory.CreateDirectory(playlistDir);
        Directory.CreateDirectory(streamDir);

        byte[] rpuNal = Concat(new byte[] { 0x00, 0x00, 0x01, 0x7C, 0x01 }, DvBuildRpuPayload(mel: true));
        var packets = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0000, true, BuildSyntheticPat(0x0100)),
        };
        byte[]? pmt;
        if (kind == DvDiscKind.DolbyVisionProfile7)
        {
            pmt = DvPointer(DvBuildPmt(0x1011,
                (0x1011, 0x24, Array.Empty<byte>()),
                (0x1015, 0x24, Array.Empty<byte>())));
        }
        else if (kind == DvDiscKind.MarkerOnlyConfigNoEl)
        {
            var dovi = Concat(new byte[] { 0xB0, 0x05 },
                DvBuildDoviDescriptorPayload(profile: 7, level: 6, rpu: true, el: true, bl: true, compat: 1));
            pmt = DvPointer(DvBuildPmt(0x1011, (0x1011, 0x24, dovi)));
        }
        else
        {
            pmt = DvPointer(DvBuildPmt(0x1011, (0x1011, 0x24, Array.Empty<byte>())));
        }
        packets.Add((0x0100, true, pmt));

        for (int i = 0; i < 3; i++)
        {
            long pts = 900000 + i * 3754L;               // 23.976fps 的 90kHz 步进
            var blEs = Concat(HevcAud(), DvHevcFrame());
            DvAddPes(packets, 0x1011, pts, blEs);
            if (kind == DvDiscKind.DolbyVisionProfile7)
            {
                var elEs = Concat(HevcAud(), rpuNal, DvHevcFrame());
                DvAddPes(packets, 0x1015, pts, elEs);
            }
        }

        File.WriteAllBytes(Path.Combine(streamDir, "00001.m2ts"), BuildM2ts(packets));

        byte[]? staticBlock = kind == DvDiscKind.DolbyVisionProfile7
            ? DvStaticMetaBlock(drt: 1, maxCll: 9978, maxFall: 533)
            : DvStaticMetaBlock(drt: 1, maxCll: 1000, maxFall: 400);
        var mpls = DvBuildMpls(
            primaryDrt: 1,
            dvPid: kind == DvDiscKind.DolbyVisionProfile7 ? (ushort)0x1015 : null,
            dvDrt: 2,
            staticBlock: staticBlock);
        File.WriteAllBytes(Path.Combine(playlistDir, "00001.mpls"), mpls);
    }

    /// <summary>HEVC 4K 合成帧：IRAP（nal type 19，NAL 头 26 01）+ first_slice_segment_in_pic_flag=1（首片 RBSP 0x80）。</summary>
    private static byte[] DvHevcFrame() => new byte[] { 0x00, 0x00, 0x01, 0x26, 0x01, 0x80 };

    private static void DvAddPes(List<(ushort Pid, bool Pusi, byte[] Payload)> packets,
                                 ushort pid, long pts, byte[] es)
    {
        var pes = Concat(PesHeader(pts, es.Length), es);
        int off = 0;
        bool first = true;
        while (off < pes.Length)
        {
            int n = Math.Min(TsPayloadMax, pes.Length - off);
            var payload = new byte[n];
            Buffer.BlockCopy(pes, off, payload, 0, n);
            packets.Add((pid, first, payload));
            first = false;
            off += n;
        }
    }

    /// <summary>合成 PMT section（含 CRC；ES_info 可带 DOVI descriptor），前面加 pointer_field。</summary>
    private static byte[] DvBuildPmt(ushort pcrPid, params (ushort Pid, byte Type, byte[] EsInfo)[] streams)
    {
        int esLen = 0;
        foreach (var s in streams) esLen += 5 + s.EsInfo.Length;
        int secLen = 9 + esLen + 4;
        var sec = new byte[3 + secLen];
        sec[0] = 0x02;
        sec[1] = (byte)(0xB0 | ((secLen >> 8) & 0x0F));
        sec[2] = (byte)secLen;
        sec[3] = 0x00; sec[4] = 0x01;                    // program_number = 1
        sec[5] = 0xC1;                                   // version / current_next
        sec[6] = 0x00; sec[7] = 0x00;
        sec[8] = (byte)(0xE0 | ((pcrPid >> 8) & 0x1F));
        sec[9] = (byte)pcrPid;
        sec[10] = 0xF0; sec[11] = 0x00;                  // program_info_length = 0
        int p = 12;
        foreach (var (pid, type, esInfo) in streams)
        {
            sec[p] = type;
            sec[p + 1] = (byte)(0xE0 | ((pid >> 8) & 0x1F));
            sec[p + 2] = (byte)pid;
            sec[p + 3] = (byte)(0xF0 | ((esInfo.Length >> 8) & 0x0F));
            sec[p + 4] = (byte)esInfo.Length;
            Buffer.BlockCopy(esInfo, 0, sec, p + 5, esInfo.Length);
            p += 5 + esInfo.Length;
        }
        var crc = MpegCrc32(sec.AsSpan(0, sec.Length - 4));
        sec[^4] = (byte)(crc >> 24); sec[^3] = (byte)(crc >> 16);
        sec[^2] = (byte)(crc >> 8); sec[^1] = (byte)crc;
        return sec;
    }

    private static byte[] DvPointer(byte[] section) => Concat(new byte[] { 0x00 }, section);

    /// <summary>
    /// 合成 MPLS：1 个 PlayItem（clip 00001，in=0 / out=900000 @45kHz = 20 s），
    /// STN = 主视频 0x1011（drt 由参数给出）+ 可选 DV 增强层条目（type=4，drt=2），
    /// 可选扩展段 3.5 静态元数据块；没有章节点。
    /// </summary>
    private static byte[] DvBuildMpls(int primaryDrt, ushort? dvPid, int dvDrt, byte[]? staticBlock)
    {
        var stnMs = new MemoryStream();
        stnMs.Write(BE16(0));                                     // STN length 占位
        stnMs.Write(new byte[2]);                                 // reserved
        stnMs.Write(new byte[]
        {
            1, 0, 0, 0, 0, 0, 0, (byte)(dvPid.HasValue ? 1 : 0),  // 8 个计数（主视频 1 / DV 0或1）
        });
        stnMs.Write(new byte[4]);                                 // reserved
        stnMs.Write(BuildEntry(0x1011, 0x24,
            new byte[] { 0x81, (byte)((primaryDrt << 4) | 0x2), 0x00 }));   // 2160p/23.976，drt/color_space
        if (dvPid.HasValue)
            stnMs.Write(DvBuildType4Entry(dvPid.Value, 0x24,
                new byte[] { 0x61, (byte)((dvDrt << 4) | 0x2), 0x00 }));    // 1080p/23.976，drt=2
        var stn = stnMs.ToArray();
        W16(stn, 0, stn.Length - 2);

        var piHead = new byte[34];
        Encoding.ASCII.GetBytes("00001").CopyTo(piHead, 2);
        Encoding.ASCII.GetBytes("M2TS").CopyTo(piHead, 7);
        W16(piHead, 11, 0x0001);                                 // multi_angle=0, connection_condition=1
        W32(piHead, 14, 0);                                      // in_time  @45kHz
        W32(piHead, 18, 900000);                                 // out_time @45kHz = 20 s
        var piBytes = Concat(piHead, stn);
        W16(piBytes, 0, piBytes.Length - 2);

        var secBody = new List<byte>();
        secBody.AddRange(new byte[2]);                           // reserved
        secBody.AddRange(BE16(1));                               // num_playitems
        secBody.AddRange(BE16(0));                               // num_subpaths
        secBody.AddRange(piBytes);
        var playlist = new List<byte>();
        playlist.AddRange(BE32(secBody.Count));
        playlist.AddRange(secBody);

        var marks = new List<byte>();
        marks.AddRange(BE32(2));
        marks.AddRange(BE16(0));

        int listPos = 58;
        int markPos = listPos + playlist.Count;
        int extPos = staticBlock != null ? markPos + marks.Count : 0;
        var file = new List<byte>();
        file.AddRange(MplsHeader(listPos, markPos, extPos));
        file.AddRange(playlist);
        file.AddRange(marks);
        if (staticBlock != null) file.AddRange(DvBuildExtStaticMetadata(staticBlock));
        return file.ToArray();
    }

    /// <summary>DV 增强层流条目：stream entry type=4（ref_to_SubPath_id + PID）。</summary>
    private static byte[] DvBuildType4Entry(ushort pid, byte coding, byte[] attrTail)
    {
        var entry = new byte[12 + attrTail.Length];
        entry[0] = 0x09;                                          // stream entry length
        entry[1] = 0x04;                                          // type = 4（DV 增强层）
        entry[2] = 0x00;                                          // ref_to_SubPath_id
        entry[3] = (byte)(pid >> 8); entry[4] = (byte)pid;
        entry[10] = (byte)(1 + attrTail.Length);                  // stream attributes length（含 coding）
        entry[11] = coding;
        Array.Copy(attrTail, 0, entry, 12, attrTail.Length);
        return entry;
    }

    /// <summary>MPLS 扩展段 3.5（id1=3 / id2=5）静态元数据块。</summary>
    private static byte[] DvBuildExtStaticMetadata(byte[] block)
    {
        var ext = new List<byte>();
        int segLen = 12 + 12 + block.Length - 4;                  // 段长字段不含自身 4 字节
        ext.AddRange(BE32(segLen));
        ext.AddRange(BE32(24));                                   // data_block_start
        ext.AddRange(new byte[3]);                                // reserved
        ext.Add((byte)1);                                         // number_of_entries
        ext.AddRange(BE16(3)); ext.AddRange(BE16(5));             // id1.id2 = 3.5
        ext.AddRange(BE32(24));                                   // 块相对地址
        ext.AddRange(BE32(block.Length));                         // 块长度
        ext.AddRange(block);
        return ext.ToArray();
    }

    /// <summary>合成 3.5 静态元数据块（count=1，28 字节记录；值取自真实 UHD 盘常见 BT.2020 主基色）。</summary>
    private static byte[] DvStaticMetaBlock(int drt, int maxCll, int maxFall)
    {
        var block = new byte[8 + DvStaticMetadataParser.EntryBytes];
        WriteBe32(block, 0, 32);                                  // length = 4 + 4 + 28 - 4
        block[4] = 1;                                             // count = 1
        int p = 8;
        block[p] = (byte)(drt << 4);                              // dynamic_range_type
        W16(block, p + 4, 13250); W16(block, p + 6, 34500);       // R
        W16(block, p + 8, 7500); W16(block, p + 10, 3000);        // G
        W16(block, p + 12, 34000); W16(block, p + 14, 16000);     // B
        W16(block, p + 16, 15635); W16(block, p + 18, 16450);     // white point
        W16(block, p + 20, 4000); W16(block, p + 22, 50);         // mastering max/min
        W16(block, p + 24, maxCll); W16(block, p + 26, maxFall);  // maxCLL / maxFALL
        return block;
    }

    /// <summary>构造 DOVI descriptor 载荷（不含 tag / length）：dv_version / profile / level / flags / 兼容标记。</summary>
    private static byte[] DvBuildDoviDescriptorPayload(int profile, int level, bool rpu, bool el, bool bl,
                                                       int compat, int depPid = 0x1011)
    {
        var w = new DvTestBits();
        w.Put(8, 1);                 // dv_version_major
        w.Put(8, 0);                 // dv_version_minor
        w.Put(7, profile);
        w.Put(6, level);
        w.Put(1, rpu ? 1 : 0);
        w.Put(1, el ? 1 : 0);
        w.Put(1, bl ? 1 : 0);
        if (!bl)
        {
            w.Put(13, depPid);
            w.Put(3, 7);             // reserved
        }
        w.Put(4, compat);
        w.Put(4, 15);                // reserved
        return w.Finish();
    }

    // ================================================================ 小工具

    private static string DvFailedText(DvCheckReport r) =>
        string.Join("；", r.Items.Where(i => i.Status != DvStatus.Ok && i.Status != DvStatus.Na)
                                 .Select(i => $"{i.Category}={i.Status}（{i.Summary}）"));

    private static string DvLineOf(string text, string prefix)
    {
        foreach (var line in text.Split('\n'))
            if (line.TrimStart().StartsWith(prefix, StringComparison.Ordinal)) return line.Trim();
        return "（未找到 " + prefix + " 行）";
    }
}
