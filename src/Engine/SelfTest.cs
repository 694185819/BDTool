using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 核心算法自检套件（命令行 --selftest）：用合成数据 + 真实盘只读副本，秒级回归
/// 最容易悄悄坏掉的算法，不依赖外部素材、不启动 GUI、不修改源盘文件。
///
/// 覆盖：
///   A. EpScan —— H.264 / HEVC 的 NAL 类型判定、跨包 AU 状态机
///   B. MPLS STN 追加（AppendPgToMpls / AppendAudioToMpls）+ PlayListMark 章节标记读写（PlaylistMarks）
///   C. CLPI ProgramInfo 追加（AppendPgToClpi / AppendAudioToClpi）
///   D. InjectGuard —— 源 clip 包数 / 输出目标预检
///   E. PlaylistTimeline —— 播放列表时间轴映射
///   F. 192 字节记录的同步字节
///   G. TrueHD —— 裸流解析（帧长/major sync 参数）与注入后的 PES 头（对齐零售盘实测字节）
///   H. TrueHD + AC-3 伴轨（AUDPAIR）—— 同一 PID 两条子流（0x72 / 0x76）按 PTS 交错、
///      PES 头 / PTS 步进（75 / 2880）与 PMT 单条 0x83 + 11 字节 ES_info
///   I. SupShift —— SUP 时间轴整体偏移：显示集切组（PCS…END）、整组丢弃、段字节守恒、0 偏移逐字节一致
///   K. PGS 边界规则 —— 调色板 0xFF 透明 / T<14 黑化、ODS 分片拼接、纯调色板更新、淡入淡出合并、len 自检
///   J. 在线更新 —— 版本号解析/比较、GitHub releases/latest JSON 与资产选择、releases.atom 解析与
///      资产名推导、失败分类（限流 / 网络不可达 / 不存在）、结果缓存有效期与正文编码、
///      sha256 digest、更新 zip 载荷校验、旧文件保留规则 / --apply-update 参数解析（纯逻辑，不联网）
///   L. 静音 AC-3 合成（SilentAc3）—— 帧数 / 帧长按码率、CRC1/CRC2 按 A/52 多项式自洽、
///      时长向上取整（纯合成数据，不依赖 ffmpeg）
///   M. SSIF 重新交织（SsifRebuilder）—— 两路独立 ATS + 6144 字节块交替的结构分析、dep 视图提取、
///      原盘回归逐字节复现、注入后 base 视图 = 新 m2ts / dep 视图 = 原 SSIF / 块结构保持、--ssifcheck 的 dep 比对
///   R. CLPI 3D 扩展块（0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS / 0x00020006 CPI_SS）——
///      dependent-view CLPI 的三块字段级解析、Extent 块表换算与一致性校验、MVC dependent 流的 anchor EP 扫描、
///      CPI_SS 重建（复用 ClpiRebuild 的 EP_map 规则）、扩展段重序列化往返逐字节、
///      --clpi3d 的通过与负向判据、注入后 base Extent_Start_Point 的原地更新
///   N. 结构修复 —— MPLS 扩展段 2.1（STN_table_SS）解析与追加同步/拒绝、删轨时二级引用重编号、
///      3D 盘删流保护、index.bdmv / MovieObject.bdmv / BDJO 正确偏移与 BD-J 识别、--mplsx 文本
///   Q. UHD 字幕 HDR 调色板（PgsHdrPalette）—— PQ 编码（ST 2084）白点、往返色差、透明项保留、
///      灰阶单调、容器峰值限幅与结构不变性（只改 PDS 的 Y/Cr/Cb）
///   S. UDF 2.50 自写 ISO（UdfWriter / UdfReader）—— VRS/AVDP/VDS/LVID/Metadata Partition/FSD/FID 结构、
///      回读文件名/大小/内容 SHA-256、可复现（两次逐字节相同 + 固定时间戳）、多 extent、卷标、
///      IsoRunner 接线与 ImgBurn 回退
///   P. TrueHD 注入后校验闭环 —— major sync 16-bit checksum 算法、每个 major sync 都解析/校验、
///      参数不一致（采样率 / AU 时长）警告、注入后 TrueHdVerify（PES 结构 / CRC / 源 AU 逐字节 /
///      PTS 步进 / ffprobe JSON 解析），以及“篡改 CRC 字节必报失败”的负向用例
///   V. MPLS 级无损裁切（MplsTrim）—— 合成 MPLS（PlayItem / PlayListMark / SubPath / 扩展段）+
///      合成 CLPI（EP_map）：单 PI 裁切与时长、入点吸附到前一个 IRAP（含无入口点报错）、mark 删除
///      与整体前移、肉酱盘跨 PI 裁切（PI 删除 / connection_condition 归一 / 3.5 扩展块保留）、
///      越界报错、多角度拒绝、SubPath sync_PlayItem_id 重编号 / 引用已删 PI 时拒绝、
///      按 PI 编号组织的扩展块（2.1）保护、0/0 裁切逐字节不变
///   W. 章节自动生成 —— ffmpeg blackdetect / silencedetect / scene 输出解析与"黑场结束 + 静音结束"配对、
///      最小间隔合并、吸附 CLPI EP_map 入口点与同一入口点去重、作业文件经 PlaylistMarks 写入/回读闭环、
///      首章 00:00:00 与偏移（全部合成数据，不调用 ffmpeg）
///   X. 收尾兼容性回归（第四次摸排最后三项）—— --epscan 视频 PID 从 CLPI ProgramInfo/CPI 自动识别
///      （合成盘故意用 0x1100；命令行第 5 参数覆盖；取不到时明确报错；真实盘 K: 回归）、
///      PGS PES 的 DTS 语义（PCS/WDS/ODS 写 DTS=PTS−5832、PDS/END 只写 PTS、保留零售 SUP 自带 DTS、
///      PTS<5832 夹 0、真实零售盘 PES 头实测规则）、LPCM 20bit 位打包 + 6/7/8 声道重排 +
///      ffmpeg pcm_bluray 解码回环（找不到 ffmpeg 时跳过）
///   字幕自动对齐（SubtitleAligner，自检项 X1–X4）—— 合成 16 kHz PCM → 语音活动 VAD、SUP 显示事件、
///      已知 +1234 ms 偏移的互相关恢复、25/23.976 帧率比识别、无关数据低置信度拒判、
///      SupShift 落盘后 PTS 精确平移与回读、重新对齐回到 ≈0（合成数据，不调用 ffmpeg）
///   Y. 盘体检（DiscCheck）—— 合成 BDMV 全 Ok / 缺文件 Error / STN 声明 PMT 没有的 PID（注入没生效）Error /
///      BACKUP 不一致可检出 / 单项异常不影响其它项；报告格式与"可刻盘"判定（纯合成数据，秒级）
///   AA. 杜比视界体检（DvCheck）—— 合成 RPU（HEVC NAL 62，按 dovi_tool 的 RPU 头/映射/NLQ 结构构造并算
///      CRC32）→ 识别 profile 7 / MEL；RPU 头/映射字段与 pivot、CRC 失败必报；合成 DV 盘（STN 的 DV 流条目 +
///      3.5 静态元数据 + EL 流内 RPU）→ --dvcheck 报 profile 7 与 100% RPU 覆盖；无 RPU 的 HDR10 盘 → "无 DV"；
///      标记 el_present=1 但盘上没有 EL → 报不一致；3.5 块 / DOVI descriptor 字段级解析；--dvcheck CLI 集成
///      （纯合成数据，不读真实盘）
///
/// 输出约定：每项一行 "✓ 名称" 或 "✗ 名称 — 原因"；素材缺失的检查记 "⚠ 跳过 名称 — 原因"；
/// 末尾汇总 "通过 X / 失败 Y"。临时文件全部放在 %TEMP%\bdtool_selftest\ 下，结束时删除。
/// </summary>
public static partial class SelfTest
{
    /// <summary>m2ts 记录长度：4 字节 ATS + 188 字节 TS 包。</summary>
    private const int RecordSize = 192;

    /// <summary>188 字节 TS 包去掉 4 字节包头后的负载容量。</summary>
    private const int TsPayloadMax = 184;

    /// <summary>合成流里统一使用的视频 PID（与零售蓝光主视频一致）。</summary>
    private const ushort VideoPid = 0x1011;

    /// <summary>素材根目录（任务给定；路径变化时按目录名在 I:\ 下兜底查找）。</summary>
    private const string KikiBdmvExact =
        @"I:\[魔女宅急便][Kiki's Delivery Service Majo no Takkyuubin][魔女の宅急便][BDMV+BDISO][2160p 1080p][MOVIE][UHDx1+FHD MGVCx1][JP]\UHDBDROM\BDMV";

    private const string DragonNestBdmvExact =
        @"I:\BDTest\[龙之谷：破晓奇兵 Dragon Nest - Warriors' Dawn 2014][3D+2D][DIY简繁双语][MT][32.69GB]\BDMV";

    /// <summary>上一次 Run 的失败项数（供命令入口决定退出码；0 = 全部通过）。</summary>
    public static int LastFailed { get; private set; }

    // ================================================================ 入口

    /// <summary>
    /// 跑全部自检，返回人类可读的检查清单；log 不为空时每完成一项就实时回调一行。
    /// 无论检查成败都不抛异常（框架自身故障也折算成一项失败），临时文件在返回前删除。
    /// </summary>
    public static string Run(Action<string> log)
    {
        var c = new Checklist(log);
        var sw = Stopwatch.StartNew();
        var tempRoot = Path.Combine(Path.GetTempPath(), "bdtool_selftest");
        var tempDir = Path.Combine(tempRoot, $"run_{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}");

        try
        {
            Directory.CreateDirectory(tempDir);
            c.Line("BDTool 核心算法自检套件（合成数据 + 真实盘只读副本）");
            c.Line($"临时目录：{tempDir}");

            var kiki = ResolveBdmv(KikiBdmvExact, "魔女宅急便", "Kiki");
            var dragon = ResolveBdmv(DragonNestBdmvExact, "龙之谷", "Dragon Nest");

            RunEpScan(c, tempDir);
            RunEpMapRebuild(c, tempDir);
            RunClpiNorm(c, tempDir, kiki, dragon);
            RunMpls(c, tempDir, kiki);
            RunClpi(c, tempDir, kiki);
            RunGuard(c, tempDir);
            RunTimeline(c, dragon, kiki);
            RunSyncBytes(c, kiki ?? dragon);
            RunTrueHd(c, tempDir);
            RunTrueHdVerify(c, tempDir);
            RunAudioPair(c, tempDir);
            RunSupShift(c, tempDir);
            RunPgsRules(c, tempDir);
            RunPgsHdr(c, tempDir);
            RunUpdate(c, tempDir);
            RunSilentAc3(c, tempDir);
            RunSsifRebuild(c, tempDir);
            RunClpi3d(c, tempDir);
            RunStructure(c, tempDir, kiki);
            RunUdf(c, tempDir);
            RunOutputSafety(c, tempDir);
            RunCompat(c, tempDir, kiki);
            RunCompat2(c, tempDir);
            RunTrim(c, tempDir);
            RunAutoChapters(c, tempDir);
            RunCompat3(c, tempDir);
            RunDiscCheck(c, tempDir);
            RunDolbyVision(c, tempDir);
            RunSubtitleAlign(c, tempDir);
            RunTrackExtract(c, tempDir);
        }
        catch (Exception ex)
        {
            c.Fatal(ex);
        }
        finally
        {
            Cleanup(tempDir, tempRoot);
        }

        c.Line("");
        if (c.Skipped > 0) c.Line($"跳过 {c.Skipped} 项（素材缺失或无法解析，不影响其它检查）");
        c.Line($"耗时 {sw.Elapsed.TotalSeconds:F2}s");
        c.Line($"通过 {c.Passed} / 失败 {c.Failed}");
        LastFailed = c.Failed;
        return c.Text();
    }

    // ================================================================ 检查清单

    private sealed class Checklist
    {
        private readonly List<string> _lines = new();
        private readonly Action<string>? _log;

        public Checklist(Action<string>? log) => _log = log;

        public int Passed { get; private set; }
        public int Failed { get; private set; }
        public int Skipped { get; private set; }

        public void Line(string line = "")
        {
            _lines.Add(line);
            try { _log?.Invoke(line); } catch { /* 回调异常不影响自检本身 */ }
        }

        /// <summary>跑一项检查：通过记 ✓，异常记 ✗（原因取异常消息）。</summary>
        public void Item(string name, Action body)
        {
            try
            {
                body();
                Passed++;
                Line("✓ " + name);
            }
            catch (CheckFailed ex)
            {
                Failed++;
                Line($"✗ {name} — {Flatten(ex.Message)}");
            }
            catch (Exception ex)
            {
                Failed++;
                Line($"✗ {name} — {ex.GetType().Name}: {Flatten(ex.Message)}");
            }
        }

        /// <summary>素材缺失 / 无法解析：整组跳过，不算失败。</summary>
        public void Skip(string name, string reason)
        {
            Skipped++;
            Line($"⚠ 跳过 {name} — {Flatten(reason)}");
        }

        /// <summary>自检框架自身故障：折算成一项失败，保证命令仍然给出结论。</summary>
        public void Fatal(Exception ex)
        {
            Failed++;
            Line("✗ 自检框架 — " + Flatten(ex.ToString()));
        }

        public string Text() => string.Join(Environment.NewLine, _lines);
    }

    /// <summary>单项检查失败（区别于框架异常，消息即给人看的原因）。</summary>
    private sealed class CheckFailed : Exception
    {
        public CheckFailed(string message) : base(message) { }
    }

    // ================================================================ A. EpScan

    private static void RunEpScan(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【A】EpScan 合成 TS 流（192 字节记录 = 4 字节 ATS + 188 字节 TS）");

        const long ptsH264 = 900000;   // 10 s @ 90kHz
        const long ptsHevc = 180000;   //  2 s @ 90kHz

        c.Item("A1 H.264 合成 AU（AUD + SPS + IDR）→ 1 个 IDR Entry", () =>
        {
            var es = Concat(H264Aud(), H264Sps(), H264Idr());
            var payload = Concat(PesHeader(ptsH264, es.Length), es);
            var path = Path.Combine(tempDir, "A_h264.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[] { (VideoPid, true, payload) }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 1, $"期望 1 个 Entry，实际 {entries.Count}");
            Must(entries[0].Pts == ptsH264, $"IDR PTS 期望 {ptsH264}，实际 {entries[0].Pts}");
            Must(entries[0].Spn == 0, $"IDR SPN 期望 0（PES 头所在包），实际 {entries[0].Spn}");
        });

        c.Item("A2 HEVC 合成 AU（AUD + IDR_W_RADL）→ 1 个 IRAP Entry", () =>
        {
            var es = Concat(HevcAud(), HevcIdr());
            var payload = Concat(PesHeader(ptsHevc, es.Length), es);
            var path = Path.Combine(tempDir, "A_hevc.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[] { (VideoPid, true, payload) }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 1, $"期望 1 个 Entry，实际 {entries.Count}");
            Must(entries[0].Pts == ptsHevc, $"IDR PTS 期望 {ptsHevc}，实际 {entries[0].Pts}");
            Must(entries[0].Spn == 0, $"IDR SPN 期望 0（PES 头所在包），实际 {entries[0].Spn}");
        });

        c.Item("A3 H.264 IDR 起始码跨 TS 包边界 → 仍识别为 1 个 Entry", () =>
        {
            // 第 1 包 ES 负载正好 170 字节（14 字节 PES 头 + 170 = 184），
            // 末尾两字节是 IDR 起始码的前半段 00 00；第 2 包以 01 65 88 84 开头。
            var head = Concat(H264Aud(), H264Sps());                  // 12 字节
            var filler = Repeat(0xFF, TsPayloadMax - 14 - head.Length - 2);   // 156 字节
            var p1 = Concat(PesHeader(ptsH264, 16), head, filler, new byte[] { 0x00, 0x00 });
            var p2 = Concat(new byte[] { 0x01, 0x65, 0x88, 0x84 }, Repeat(0xFF, TsPayloadMax - 4));

            var path = Path.Combine(tempDir, "A_h264_cross.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[] { (VideoPid, true, p1), (VideoPid, false, p2) }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 1, $"起始码跨包后应仍识别出 1 个 Entry，实际 {entries.Count}");
            Must(entries[0].Pts == ptsH264, $"PTS 期望 {ptsH264}，实际 {entries[0].Pts}");
            Must(entries[0].Spn == 0, $"SPN 期望 0（PES 头所在包），实际 {entries[0].Spn}");
        });

        c.Item("A4 非 IDR 切片（H.264 0x41）→ 0 个 Entry", () =>
        {
            var es = Concat(H264Aud(), H264Sps(), H264NonIdr());
            var payload = Concat(PesHeader(ptsH264, es.Length), es);
            var path = Path.Combine(tempDir, "A_h264_nonidr.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[] { (VideoPid, true, payload) }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 0,
                 $"非 IDR 切片不应产生 Entry，实际 {entries.Count} 个（首个 PTS={entries.FirstOrDefault()?.Pts}）");
        });

        c.Item("A5 HEVC IDR 起始码跨 TS 包边界 → 仍识别为 1 个 Entry", () =>
        {
            var head = HevcAud();                                      // 5 字节
            var filler = Repeat(0xFF, TsPayloadMax - 14 - head.Length - 2);   // 163 字节
            var p1 = Concat(PesHeader(ptsHevc, 10), head, filler, new byte[] { 0x00, 0x00 });
            var p2 = Concat(new byte[] { 0x01, 0x26, 0x01 }, Repeat(0xFF, TsPayloadMax - 3));

            var path = Path.Combine(tempDir, "A_hevc_cross.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[] { (VideoPid, true, p1), (VideoPid, false, p2) }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 1, $"起始码跨包后应仍识别出 1 个 Entry，实际 {entries.Count}");
            Must(entries[0].Pts == ptsHevc, $"PTS 期望 {ptsHevc}，实际 {entries[0].Pts}");
            Must(entries[0].Spn == 0, $"SPN 期望 0（PES 头所在包），实际 {entries[0].Spn}");
        });
    }

    // ================================================================ M. EP_map 重建精度

    /// <summary>
    /// 用合成 CLPI + 合成 m2ts 回归 EP_map 重建的三条硬结论（P9.3 精度复检）：
    ///   · 条目数必须与 CLPI 一致——EP_map 是作者选择的入口点集合，不是 IDR 全集；
    ///   · 重建后的 SPN 必须等于逐包扫描的 SPN——原盘 EP_map 的包号偏差会被纠正，插入/删除包后自动跟随；
    ///   · PTS 必须是 floor(原 PTS / 512) × 512——EP_map 规范只有 512 tick（5.69ms）精度，
    ///     "精确 PTS 命中率"天然很低，不是缺陷。
    /// </summary>
    private static void RunEpMapRebuild(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【M】EP_map 重建精度（条目集合取原盘 / SPN 取逐包扫描 / PTS 按 512 tick 量化）");

        // 合成 5 个 IDR：每个 AU 一个 TS 包 → 扫描 SPN 恰好是 0..4；PTS 用 23.976fps 的 3754 步进（不是 512 的倍数）
        var pts = new long[5];
        for (int k = 0; k < 5; k++) pts[k] = 1048560 + k * 3754L;
        var packets = new List<(ushort, bool, byte[])>();
        for (int k = 0; k < 5; k++)
        {
            var es = Concat(H264Aud(), H264Sps(), H264Idr());
            packets.Add((VideoPid, true, Concat(PesHeader(pts[k], es.Length), es)));
        }
        var m2ts = Path.Combine(tempDir, "M_ep.m2ts");
        File.WriteAllBytes(m2ts, BuildM2ts(packets));
        var scan = EpScan.Scan(m2ts, VideoPid);
        Must(scan.Count == 5, $"合成流应扫出 5 个 IDR，实际 {scan.Count}");

        c.Item("M1 EP_map 条目数小于 IDR 数：重建条目数与原 CLPI 一致（不按 IDR 全集扩表），SPN 按 PTS 对齐扫描值", () =>
        {
            var clpiOld = Path.Combine(tempDir, "M_old4.clpi");
            WriteSyntheticClpi(clpiOld, Enumerable.Range(0, 4)
                .Select(k => (Pts: Floor512(pts[k]), Spn: (long)(k + 7)))   // 原盘条目的包号故意偏 +7
                .ToList());
            var clpiNew = Path.Combine(tempDir, "M_new4.clpi");
            var msg = ClpiRebuild.Rebuild(clpiOld, clpiNew, new Dictionary<ushort, List<EpScan.Entry>> { [VideoPid] = scan }, 5);

            var re = EpScan.ReadClpiEntries(clpiNew);
            Must(re.Count == 4, $"重建后条目数 {re.Count}，期望 4（= 原 CLPI 条目数，而不是 IDR 数 5）");
            for (int i = 0; i < 4; i++)
            {
                Must(re[i].Pts == Floor512(pts[i]),
                     $"条目 {i} PTS={re[i].Pts}，期望 {Floor512(pts[i])}（floor 到 512 tick）");
                Must(re[i].Spn == i,
                     $"条目 {i} SPN={re[i].Spn}，期望 {i}（按 PTS 匹配扫描值，原 CLPI 的 +7 偏差应被纠正）");
            }
            Must(msg.Contains("缺失 0"), $"重建消息异常：{msg}");
            AssertRebuiltClpiLayout(clpiNew, expectedFine: 4, expectedPackets: 5);
        });

        c.Item("M2 条目数相同但 SPN 全部偏 +7：重建后 SPN 全部等于扫描值，PTS 仍为 512 tick 量化", () =>
        {
            var clpiOld = Path.Combine(tempDir, "M_old5.clpi");
            WriteSyntheticClpi(clpiOld, Enumerable.Range(0, 5)
                .Select(k => (Pts: Floor512(pts[k]), Spn: (long)(k + 7)))
                .ToList());
            var clpiNew = Path.Combine(tempDir, "M_new5.clpi");
            ClpiRebuild.Rebuild(clpiOld, clpiNew, new Dictionary<ushort, List<EpScan.Entry>> { [VideoPid] = scan }, 5);

            var re = EpScan.ReadClpiEntries(clpiNew);
            Must(re.Count == 5, $"重建后条目数 {re.Count}，期望 5");
            for (int i = 0; i < 5; i++)
            {
                Must(re[i].Spn == i, $"条目 {i} SPN={re[i].Spn}，期望 {i}（扫描值）");
                Must(re[i].Pts == Floor512(pts[i]), $"条目 {i} PTS={re[i].Pts}，期望 {Floor512(pts[i])}");
            }
            AssertRebuiltClpiLayout(clpiNew, expectedFine: 5, expectedPackets: 5);
        });
    }

    /// <summary>floor 到 EP_map 的 512 tick 量化步长。</summary>
    private static long Floor512(long pts) => pts & ~511L;

    private static uint Be32At(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

    private static int BitsAt(byte[] b, long bitPos, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++)
        {
            long p = bitPos + i;
            v = (v << 1) | ((b[p >> 3] >> (7 - (int)(p & 7))) & 1);
        }
        return v;
    }

    /// <summary>校验重建后的 CLPI 结构自洽：魔数、CPI 长度、条目数、fine_start == 4+8*numCoarse、num_source_packets。</summary>
    private static void AssertRebuiltClpiLayout(string clpiPath, int expectedFine, long expectedPackets)
    {
        var b = File.ReadAllBytes(clpiPath);
        Must(b.Length >= 60, $"重建 CLPI 只有 {b.Length} 字节");
        Must(b.AsSpan(0, 8).SequenceEqual("HDMV0200"u8), "重建后 CLPI 魔数被破坏");
        int cpi = (int)Be32At(b, 16);
        Must(cpi > 0 && cpi + 8 <= b.Length, $"重建后 CPI 地址非法：{cpi}");
        int cpiLen = (int)Be32At(b, cpi);
        Must(cpi + 4 + cpiLen == b.Length, $"CPI 长度字段 {cpiLen} 与文件长度 {b.Length} 不自洽");
        Must(b[cpi + 7] == 1, $"number_of_stream_PID_entries={b[cpi + 7]}，期望 1");
        long entry = (cpi + 8) * 8L;
        int numCoarse = BitsAt(b, entry + 30, 16);
        int numFine = BitsAt(b, entry + 46, 18);
        Must(numFine == expectedFine, $"number_of_fine_entries={numFine}，期望 {expectedFine}");
        uint rel = Be32At(b, cpi + 8 + 8);
        int streamBase = cpi + 6 + (int)rel;
        uint fineStart = Be32At(b, streamBase);
        Must(fineStart == 4 + 8 * numCoarse,
             $"fine_start={fineStart} ≠ 4 + 8×numCoarse({numCoarse}) = {4 + 8 * numCoarse}");
        Must(Be32At(b, 56) == (uint)expectedPackets,
             $"num_source_packets={Be32At(b, 56)}，期望 {expectedPackets}");
    }

    /// <summary>合成一份只含 EP_map 的最小 CLPI（给 ClpiRebuild 当输入用；字段布局与零售盘实测一致）。</summary>
    private static void WriteSyntheticClpi(string path, IReadOnlyList<(long Pts, long Spn)> entries)
    {
        int n = entries.Count;
        var stream = new SelfTestBitWriter();
        stream.Write(4 + 8 * n, 32);                       // fine_start_address：4 + 8×numCoarse
        for (int i = 0; i < n; i++)                        // coarse 表：一条 fine 一条 coarse（ref 递增）
        {
            stream.Write(i, 18);                           // ref_to_EP_fine_id
            stream.Write(CoarsePts(entries[i].Pts), 14);   // PTS_EP_coarse
            stream.Write(0, 32);                           // SPN_EP_coarse
        }
        for (int i = 0; i < n; i++)                        // fine 表
        {
            stream.Write(0, 1);                            // is_angle_change_point
            stream.Write(1, 3);                            // I_end_position_offset
            stream.Write(FinePts(entries[i].Pts), 11);     // PTS_EP_fine
            stream.Write((int)(entries[i].Spn & 0x1FFFF), 17);   // SPN_EP_fine
        }
        var streamBlock = stream.ToArray();

        var cpi = new List<byte>();
        cpi.AddRange(new byte[4]);                         // length 占位
        cpi.Add(0x00); cpi.Add(0x01);                      // EP_map 的 reserved_for_word_align（零售盘实测 0x0001）
        cpi.Add(0x00);                                     // CPI_type
        cpi.Add(0x01);                                     // number_of_stream_PID_entries = 1
        var entryWriter = new SelfTestBitWriter();
        entryWriter.Write(VideoPid, 16);
        entryWriter.Write(0, 10);
        entryWriter.Write(1, 4);                           // EP_stream_type = 1
        entryWriter.Write(n, 16);                          // number_of_coarse_entries
        entryWriter.Write(n, 18);                          // number_of_fine_entries
        entryWriter.Write(14, 32);                         // EP_map_for_one_stream_PID_start_address
        cpi.AddRange(entryWriter.ToArray());
        cpi.AddRange(streamBlock);
        int cpiLen = cpi.Count - 4;
        cpi[0] = (byte)(cpiLen >> 24); cpi[1] = (byte)(cpiLen >> 16); cpi[2] = (byte)(cpiLen >> 8); cpi[3] = (byte)cpiLen;

        const int cpiPos = 64;
        var b = new byte[cpiPos + cpi.Count];
        b[0] = (byte)'H'; b[1] = (byte)'D'; b[2] = (byte)'M'; b[3] = (byte)'V';
        b[4] = (byte)'0'; b[5] = (byte)'2'; b[6] = (byte)'0'; b[7] = (byte)'0';
        WriteBe32(b, 12, 60);                              // ProgramInfo 地址（本测试不解析，给个合法偏移）
        WriteBe32(b, 16, (uint)cpiPos);                    // CPI 地址
        WriteBe32(b, 20, (uint)(cpiPos + cpi.Count));      // PlayListMark 地址
        WriteBe32(b, 24, 0);                               // Extension 地址
        WriteBe32(b, 56, (uint)n);                         // num_source_packets 占位
        cpi.CopyTo(b, cpiPos);
        File.WriteAllBytes(path, b);
    }

    private static void WriteBe32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    /// <summary>PTS_EP_coarse：PTS 的 bit32..20（规范里其最低位（PTS bit19）由 fine 补齐，因此写 0）。</summary>
    private static int CoarsePts(long pts) => (int)((pts >> 19) & 0x3FFE);

    /// <summary>PTS_EP_fine：PTS 的 bit19..9（11 位），重建时 ×512。</summary>
    private static int FinePts(long pts) => (int)((pts >> 9) & 0x7FF);

    private sealed class SelfTestBitWriter
    {
        private readonly List<byte> _buf = new();
        private int _bit;

        public void Write(int value, int n)
        {
            for (int i = n - 1; i >= 0; i--)
            {
                if (_bit % 8 == 0) _buf.Add(0);
                if (((value >> i) & 1) != 0) _buf[^1] |= (byte)(1 << (7 - _bit % 8));
                _bit++;
            }
        }

        public byte[] ToArray() => _buf.ToArray();
    }

    // ================================================================ B. MPLS STN

    private static void RunMpls(Checklist c, string tempDir, string? bdmv)
    {
        c.Line("");
        c.Line("【B】MPLS STN 追加（AppendPgToMpls / AppendAudioToMpls）");

        if (bdmv == null)
        {
            c.Skip("B MPLS STN 追加测试", "找不到魔女宅急便 BDMV 素材（I: 盘或路径变化）");
            return;
        }
        var srcMpls = Path.Combine(bdmv, "PLAYLIST", "00001.mpls");
        if (!File.Exists(srcMpls))
        {
            c.Skip("B MPLS STN 追加测试", $"素材不存在：{srcMpls}");
            return;
        }

        byte[] srcBytes;
        MplsLayout src;
        try
        {
            srcBytes = File.ReadAllBytes(srcMpls);
            src = ParseMplsLayout(srcBytes);
        }
        catch (Exception ex)
        {
            c.Skip("B MPLS STN 追加测试", $"素材结构无法解析（{Path.GetFileName(srcMpls)}）：{ex.Message}");
            return;
        }

        c.Item("B1 MPLS 追加 PG：长度 +16、原有记录逐字节不变、新记录在 PG 组末尾、PG 计数 +1", () =>
        {
            var copy = Path.Combine(tempDir, "B_00001.mpls");
            File.Copy(srcMpls, copy, true);            // 只读复制到 %TEMP%，源盘不动
            var dstPath = Path.Combine(tempDir, "B_00001_pg.mpls");
            Quietly(() => BdmvWriter.AppendPgToMpls(copy, dstPath, 0x12A2, "zho", 0));

            var dstBytes = File.ReadAllBytes(dstPath);
            var dst = ParseMplsLayout(dstBytes);

            Must(dstBytes.Length == srcBytes.Length + 16,
                 $"文件长度 {srcBytes.Length} → {dstBytes.Length}，期望 +16");
            Must(dst.StnLen == src.StnLen + 16, $"STN 长度 {src.StnLen} → {dst.StnLen}，期望 +16");
            Must(dst.ListPos == src.ListPos, $"PlayList 偏移 {src.ListPos} → {dst.ListPos}，不应变化");
            Must(dst.MarkPos == src.MarkPos + 16, $"PlayListMark 偏移 {src.MarkPos} → {dst.MarkPos}，期望 +16");
            if (src.ExtPos > 0)
                Must(dst.ExtPos == src.ExtPos + 16, $"Extension 偏移 {src.ExtPos} → {dst.ExtPos}，期望 +16");
            Must(dst.SecBodyEnd == src.SecBodyEnd + 16,
                 $"PlayList 段长 {src.SecLen} → {dst.SecLen}，期望 +16");

            var expectCounts = (int[])src.Counts.Clone();
            expectCounts[2]++;
            for (int i = 0; i < 8; i++)
                Must(dst.Counts[i] == expectCounts[i],
                     $"STN 计数 #{i}（v/a/pg/ig/sa/sv/pip/dv）{src.Counts[i]} → {dst.Counts[i]}，期望 {expectCounts[i]}");

            Must(BytesEqual(src.Video, dst.Video), "原有视频记录被改动");
            Must(BytesEqual(src.Audio, dst.Audio), "原有音轨记录被改动");
            Must(BytesEqual(src.Tail, dst.Tail), "PG 组之后的菜单/次音轨/次视频/DV 记录被改动");
            Must(dst.Pg.Length == src.Pg.Length + 16,
                 $"PG 组字节 {src.Pg.Length} → {dst.Pg.Length}，期望 +16");
            Must(dst.Pg.AsSpan(0, src.Pg.Length).SequenceEqual(src.Pg), "原有字幕记录被改动");

            var expect = new byte[]
            {
                0x09, 0x01, 0x12, 0xA2, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x05, 0x90, (byte)'z', (byte)'h', (byte)'o', 0x00,
            };
            var got = dst.Pg.AsSpan(src.Pg.Length, 16).ToArray();
            Must(got.AsSpan().SequenceEqual(expect),
                 $"新 PG 记录期望 {Hex(expect)}，实际 {Hex(got)}");

            Must(dstBytes.AsSpan(src.PiEnd + 16, src.SecBodyEnd - src.PiEnd)
                         .SequenceEqual(srcBytes.AsSpan(src.PiEnd, src.SecBodyEnd - src.PiEnd)),
                 "PlayItem 之后的 SubPath 区被改动");
            Must(dstBytes.AsSpan(dst.SecBodyEnd).SequenceEqual(srcBytes.AsSpan(src.SecBodyEnd)),
                 "PlayListMark / Extension 区被改动");

            var pl = MplsParser.Parse(dstPath);
            Must(pl.PlayItems.Count > 0, "回读 MPLS 没有 PlayItem");
            var pgs = pl.PlayItems[0].Streams.Where(s => s.Kind.StartsWith("字幕")).ToList();
            Must(pgs.Count == src.Counts[2] + src.Counts[6] + 1,
                 $"回读字幕轨 {pgs.Count} 条，期望 {src.Counts[2] + src.Counts[6] + 1}");
            var added = pgs[^1];
            Must(added.Pid == 0x12A2, $"回读新字幕轨 PID 0x{added.Pid:X4}，期望 0x12A2");
            Must(added.CodingType == 0x90, $"回读新字幕轨 coding 0x{added.CodingType:X2}，期望 0x90");
            Must(added.Language == "zho", $"回读新字幕轨 lang \"{added.Language}\"，期望 zho");
        });

        c.Item("B2 MPLS 追加音轨：长度 +16、原有记录逐字节不变、新记录在音轨组末尾、音轨计数 +1", () =>
        {
            var copy = Path.Combine(tempDir, "B_00001b.mpls");
            File.Copy(srcMpls, copy, true);
            var dstPath = Path.Combine(tempDir, "B_00001_audio.mpls");
            BdmvWriter.AppendAudioToMpls(copy, dstPath, 0x1103, "zho", 6, 48000, 0x86, 0);

            var dstBytes = File.ReadAllBytes(dstPath);
            var dst = ParseMplsLayout(dstBytes);

            Must(dstBytes.Length == srcBytes.Length + 16,
                 $"文件长度 {srcBytes.Length} → {dstBytes.Length}，期望 +16");
            Must(dst.StnLen == src.StnLen + 16, $"STN 长度 {src.StnLen} → {dst.StnLen}，期望 +16");
            Must(dst.MarkPos == src.MarkPos + 16, $"PlayListMark 偏移 {src.MarkPos} → {dst.MarkPos}，期望 +16");
            if (src.ExtPos > 0)
                Must(dst.ExtPos == src.ExtPos + 16, $"Extension 偏移 {src.ExtPos} → {dst.ExtPos}，期望 +16");

            var expectCounts = (int[])src.Counts.Clone();
            expectCounts[1]++;
            for (int i = 0; i < 8; i++)
                Must(dst.Counts[i] == expectCounts[i],
                     $"STN 计数 #{i}（v/a/pg/ig/sa/sv/pip/dv）{src.Counts[i]} → {dst.Counts[i]}，期望 {expectCounts[i]}");

            Must(BytesEqual(src.Video, dst.Video), "原有视频记录被改动");
            Must(BytesEqual(src.Pg, dst.Pg), "原有字幕记录被改动");
            Must(BytesEqual(src.Tail, dst.Tail), "音轨组之后的菜单/次音轨/次视频/DV 记录被改动");
            Must(dst.Audio.Length == src.Audio.Length + 16,
                 $"音轨组字节 {src.Audio.Length} → {dst.Audio.Length}，期望 +16");
            // 原有音轨记录必须整体前移不变 → 新记录只能追加在音轨组末尾，而不是插到第一条之后
            Must(dst.Audio.AsSpan(0, src.Audio.Length).SequenceEqual(src.Audio), "原有音轨记录被改动");

            var expect = new byte[]
            {
                0x09, 0x01, 0x11, 0x03, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x05, 0x86, 0x61, (byte)'z', (byte)'h', (byte)'o',
            };
            var got = dst.Audio.AsSpan(src.Audio.Length, 16).ToArray();
            Must(got.AsSpan().SequenceEqual(expect),
                 $"新音轨记录期望 {Hex(expect)}，实际 {Hex(got)}");

            Must(dstBytes.AsSpan(src.PiEnd + 16, src.SecBodyEnd - src.PiEnd)
                         .SequenceEqual(srcBytes.AsSpan(src.PiEnd, src.SecBodyEnd - src.PiEnd)),
                 "PlayItem 之后的 SubPath 区被改动");
            Must(dstBytes.AsSpan(dst.SecBodyEnd).SequenceEqual(srcBytes.AsSpan(src.SecBodyEnd)),
                 "PlayListMark / Extension 区被改动");

            var pl = MplsParser.Parse(dstPath);
            Must(pl.PlayItems.Count > 0, "回读 MPLS 没有 PlayItem");
            var auds = pl.PlayItems[0].Streams.Where(s => s.Kind == "主音轨").ToList();
            Must(auds.Count == src.Counts[1] + 1, $"回读音轨 {auds.Count} 条，期望 {src.Counts[1] + 1}");
            var srcAudioPids = RecordPids(src.Audio);
            for (int i = 0; i < srcAudioPids.Count; i++)
                Must(i < auds.Count && auds[i].Pid == srcAudioPids[i],
                     $"原有音轨 #{i + 1} PID 变成 0x{(i < auds.Count ? auds[i].Pid : 0):X4}，期望 0x{srcAudioPids[i]:X4}");
            var added = auds[^1];
            Must(added.Pid == 0x1103, $"回读新音轨 PID 0x{added.Pid:X4}，期望 0x1103（应在音轨组末尾）");
            Must(added.CodingType == 0x86, $"回读新音轨 coding 0x{added.CodingType:X2}，期望 0x86");
            Must(added.Language == "zho", $"回读新音轨 lang \"{added.Language}\"，期望 zho");
        });

        c.Item("B3 PlayListMark 往返：原 mark 全保留 + 新增 2 条字段一致、段外字节不变、清空后仍可解析", () =>
        {
            var copy = Path.Combine(tempDir, "B_marks_src.mpls");
            File.Copy(srcMpls, copy, true);            // 只读复制到 %TEMP%，源盘不动
            var srcSec = PlaylistMarks.ReadSection(copy);
            Must(srcSec.Offset > 0, $"素材 {Path.GetFileName(srcMpls)} 没有 PlayListMark 段，无法做往返自检");
            Must(srcSec.Marks.Count > 0, "素材的 PlayListMark 段没有条目，无法做往返自检");
            var timeline = PlaylistTimeline.Build(copy);
            var playlist = MplsParser.Parse(copy);

            // 原 mark 原样保留，再按“播放列表时间轴 10:00 / 20:00”自动推算 PI 与 PI 内时间，各加一个章节点
            var marks = srcSec.Marks.Select(m => m.Clone()).ToList();
            var addedSeconds = new[] { 600L, 1200L };
            foreach (var seconds in addedSeconds)
            {
                var pos = PlaylistMarks.FromPlaylistTicks(timeline, seconds * PlaylistMarks.TicksPerSecond);
                Must(pos != null,
                     $"播放列表时间 {PlaylistMarks.FormatTime(seconds * PlaylistMarks.TicksPerSecond)} 超出总长 "
                     + $"{PlaylistMarks.FormatTime(timeline.TotalTicks)}，该素材不适合本项检查");
                var (piIndex, ts) = pos!.Value;
                marks.Add(new Mark
                {
                    Type = 1,
                    PlayItemId = piIndex,
                    TimeTicks = ts,
                    EsPid = PlaylistMarks.NoPid,
                    Duration = 1000,       // 90kHz：约 11ms，验证 duration 也往返一致
                });
            }

            var dst = Path.Combine(tempDir, "B_marks_add.mpls");
            PlaylistMarks.Write(copy, dst, marks, _ => { });     // Write 内部已自检，失败会抛异常

            var dstSec = PlaylistMarks.ReadSection(dst);
            Must(dstSec.Offset == srcSec.Offset,
                 $"PlayListMark 段偏移 {srcSec.Offset} → {dstSec.Offset}，期望不变");
            Must(dstSec.Count == marks.Count, $"重读 mark 数 {dstSec.Count}，期望 {marks.Count}");
            Must(dstSec.Length == 2 + PlaylistMarks.MarkBytes * marks.Count,
                 $"段 length={dstSec.Length} 与条目数 {dstSec.Count} 不符");

            // 段内条目：按 Write 的排序规则（PI, 时间；稳定）逐条比对全部字段
            var expect = marks
                .Select(m => (m.Type, m.PlayItemId, m.TimeTicks, m.EsPid, m.Duration))
                .OrderBy(x => x.PlayItemId).ThenBy(x => x.TimeTicks).ToList();
            var got = dstSec.Marks
                .Select(m => (m.Type, m.PlayItemId, m.TimeTicks, m.EsPid, m.Duration)).ToList();
            Must(expect.SequenceEqual(got), "重读的 mark 列表与写入内容（按 PI / 时间排序）不一致");
            for (int k = 0; k < addedSeconds.Length; k++)
            {
                long want = addedSeconds[k] * PlaylistMarks.TicksPerSecond;
                bool hit = dstSec.Marks.Any(m =>
                    PlaylistMarks.ToPlaylistTicks(timeline, m.PlayItemId, m.TimeTicks) == want);
                Must(hit, $"新增 mark（播放列表 {PlaylistMarks.FormatTime(want)}）重读后找不到对应时间");
            }

            // 段外字节：除头部 12/16 两个地址字段外必须与源文件逐字节相同
            var srcBytes = File.ReadAllBytes(copy);
            var dstBytes = File.ReadAllBytes(dst);
            Must(dstBytes.Length == srcBytes.Length + 2 * PlaylistMarks.MarkBytes,
                 $"文件长度 {srcBytes.Length} → {dstBytes.Length}，期望 +{2 * PlaylistMarks.MarkBytes}");
            Must(BE32(dstBytes, 12) == srcSec.Offset, "头部 PlayListMark 地址被改动");
            Must(BE32(dstBytes, 16) == BE32(srcBytes, 16) + 2 * PlaylistMarks.MarkBytes,
                 $"头部 ExtensionData 地址 {BE32(srcBytes, 16)} → {BE32(dstBytes, 16)}，期望 +{2 * PlaylistMarks.MarkBytes}");
            Must(BytesEqual(Slice(srcBytes, 0, 12), Slice(dstBytes, 0, 12)), "MPLS 头 0..12 被改动");
            Must(BytesEqual(Slice(srcBytes, 20, srcSec.Offset), Slice(dstBytes, 20, dstSec.Offset)),
                 "PlayListMark 段之前的字节被改动");
            int srcTail = srcSec.Offset + 4 + srcSec.Length;
            int dstTail = dstSec.Offset + 4 + dstSec.Length;
            Must(BytesEqual(Slice(srcBytes, srcTail, srcBytes.Length), Slice(dstBytes, dstTail, dstBytes.Length)),
                 "PlayListMark 段之后的字节被改动");

            // 清空全部 mark：写出空段（length=2、count=0）后仍能解析，且段外字节不变
            var empty = Path.Combine(tempDir, "B_marks_empty.mpls");
            PlaylistMarks.Write(dst, empty, new List<Mark>(), _ => { });
            var emptySec = PlaylistMarks.ReadSection(empty);
            Must(emptySec.Offset == dstSec.Offset && emptySec.Count == 0 && emptySec.Length == 2,
                 $"清空后段信息异常（offset={emptySec.Offset}, count={emptySec.Count}, length={emptySec.Length}）");
            var emptyBytes = File.ReadAllBytes(empty);
            Must(emptyBytes.Length == dstBytes.Length - PlaylistMarks.MarkBytes * marks.Count,
                 $"清空后文件长度 {emptyBytes.Length}，期望 {dstBytes.Length - PlaylistMarks.MarkBytes * marks.Count}");
            Must(BE32(emptyBytes, 16) == emptySec.Offset + 4 + emptySec.Length,
                 $"清空后 ExtensionData 地址 {BE32(emptyBytes, 16)} 应等于空 mark 段结束 {emptySec.Offset + 4 + emptySec.Length}");
            int emptyTail = emptySec.Offset + 4 + emptySec.Length;
            Must(BytesEqual(Slice(dstBytes, 0, 12), Slice(emptyBytes, 0, 12)), "清空后 MPLS 头 0..12 被改动");
            Must(BytesEqual(Slice(dstBytes, 20, dstSec.Offset), Slice(emptyBytes, 20, emptySec.Offset)),
                 "清空后 PlayListMark 段之前的字节被改动");
            Must(BytesEqual(Slice(dstBytes, dstTail, dstBytes.Length), Slice(emptyBytes, emptyTail, emptyBytes.Length)),
                 "清空后 PlayListMark 段之后的字节被改动");
            Must(MplsParser.Parse(empty).PlayItems.Count == playlist.PlayItems.Count,
                 "清空 mark 后重读的 PlayItem 数量变了");
        });
    }

    // ================================================================ C. CLPI

    private static void RunClpi(Checklist c, string tempDir, string? bdmv)
    {
        c.Line("");
        c.Line("【C】CLPI ProgramInfo 追加（AppendPgToClpi / AppendAudioToClpi）");

        if (bdmv == null)
        {
            c.Skip("C CLPI ProgramInfo 追加测试", "找不到魔女宅急便 BDMV 素材（I: 盘或路径变化）");
            return;
        }
        var srcClpi = Path.Combine(bdmv, "CLIPINF", "00001.clpi");
        if (!File.Exists(srcClpi))
        {
            c.Skip("C CLPI ProgramInfo 追加测试", $"素材不存在：{srcClpi}");
            return;
        }

        byte[] srcBytes;
        ClpiLayout src;
        try
        {
            srcBytes = File.ReadAllBytes(srcClpi);
            src = ParseClpiLayout(srcBytes);
        }
        catch (Exception ex)
        {
            c.Skip("C CLPI ProgramInfo 追加测试", $"素材结构无法解析（{Path.GetFileName(srcClpi)}）：{ex.Message}");
            return;
        }

        c.Item("C1 CLPI 追加 PG：长度 +24、流数 +1、原流记录逐字节不变、新记录 12 A2 15 90 7A 68 6F", () =>
        {
            var copy = Path.Combine(tempDir, "C_00001.clpi");
            File.Copy(srcClpi, copy, true);             // 只读复制到 %TEMP%，源盘不动
            var dstPath = Path.Combine(tempDir, "C_00001_pg.clpi");
            BdmvWriter.AppendPgToClpi(copy, dstPath, 0x12A2, "zho");

            var dst = ParseClpiLayout(File.ReadAllBytes(dstPath));

            Must(dst.Bytes.Length == srcBytes.Length + 24,
                 $"文件长度 {srcBytes.Length} → {dst.Bytes.Length}，期望 +24");
            Must(dst.ProgLen == src.ProgLen + 24, $"ProgramInfo 长度 {src.ProgLen} → {dst.ProgLen}，期望 +24");
            Must(dst.NumStreams == src.NumStreams + 1, $"流数 {src.NumStreams} → {dst.NumStreams}，期望 +1");
            Must(dst.NumGroups == src.NumGroups, $"流组数 {src.NumGroups} → {dst.NumGroups}，不应变化");
            Must(dst.ProgAddr == src.ProgAddr, $"ProgramInfo 偏移 {src.ProgAddr} → {dst.ProgAddr}，不应变化");

            Must(BE32(dst.Bytes, 16) == src.CpiAddr + 24,
                 $"CPI 偏移 {src.CpiAddr} → {BE32(dst.Bytes, 16)}，期望 +24");
            Must(BE32(dst.Bytes, 20) == src.MarkAddr + 24,
                 $"ClipMark 偏移 {src.MarkAddr} → {BE32(dst.Bytes, 20)}，期望 +24");
            if (src.ExtAddr > 0)
                Must(BE32(dst.Bytes, 24) == src.ExtAddr + 24,
                     $"Extension 偏移 {src.ExtAddr} → {BE32(dst.Bytes, 24)}，期望 +24");

            Must(dst.Bytes.AsSpan(0, 16).SequenceEqual(srcBytes.AsSpan(0, 16)),
                 "CLPI 固定头（0..16）被改动");
            Must(dst.Bytes.AsSpan(src.ProgAddr + 4, 8).SequenceEqual(srcBytes.AsSpan(src.ProgAddr + 4, 8)),
                 "ProgramInfo 头（spn_start / PMT PID）被改动");

            for (int i = 0; i < src.NumStreams; i++)
                Must(dst.Streams[i].AsSpan().SequenceEqual(src.Streams[i]),
                     $"原有流记录 #{i + 1}（PID 0x{BE16(src.Streams[i], 0):X4}）被改动");

            var expect7 = new byte[] { 0x12, 0xA2, 0x15, 0x90, (byte)'z', (byte)'h', (byte)'o' };
            var added = dst.Streams[^1];
            Must(added.AsSpan(0, 7).SequenceEqual(expect7),
                 $"新流记录前 7 字节期望 {Hex(expect7)}，实际 {Hex(added.AsSpan(0, 7))}");
            for (int i = 7; i < added.Length; i++)
                Must(added[i] == 0, $"新流记录第 {i + 1} 字节应为 0，实际 0x{added[i]:X2}");

            Must(dst.Bytes.AsSpan(src.CpiAddr + 24).SequenceEqual(srcBytes.AsSpan(src.CpiAddr)),
                 "ProgramInfo 之后的 CPI / ClipMark / Extension 区被改动");
        });

        c.Item("C2 CLPI 追加音轨：长度 +24、流数 +1、原流记录逐字节不变、新记录 coding 0x86", () =>
        {
            var copy = Path.Combine(tempDir, "C_00001b.clpi");
            File.Copy(srcClpi, copy, true);
            var dstPath = Path.Combine(tempDir, "C_00001_audio.clpi");
            BdmvWriter.AppendAudioToClpi(copy, dstPath, 0x1103, "zho", 6, 48000, 0x86);

            var dst = ParseClpiLayout(File.ReadAllBytes(dstPath));

            Must(dst.Bytes.Length == srcBytes.Length + 24,
                 $"文件长度 {srcBytes.Length} → {dst.Bytes.Length}，期望 +24");
            Must(dst.ProgLen == src.ProgLen + 24, $"ProgramInfo 长度 {src.ProgLen} → {dst.ProgLen}，期望 +24");
            Must(dst.NumStreams == src.NumStreams + 1, $"流数 {src.NumStreams} → {dst.NumStreams}，期望 +1");
            Must(dst.NumGroups == src.NumGroups, $"流组数 {src.NumGroups} → {dst.NumGroups}，不应变化");

            Must(BE32(dst.Bytes, 16) == src.CpiAddr + 24,
                 $"CPI 偏移 {src.CpiAddr} → {BE32(dst.Bytes, 16)}，期望 +24");
            Must(BE32(dst.Bytes, 20) == src.MarkAddr + 24,
                 $"ClipMark 偏移 {src.MarkAddr} → {BE32(dst.Bytes, 20)}，期望 +24");
            if (src.ExtAddr > 0)
                Must(BE32(dst.Bytes, 24) == src.ExtAddr + 24,
                     $"Extension 偏移 {src.ExtAddr} → {BE32(dst.Bytes, 24)}，期望 +24");

            for (int i = 0; i < src.NumStreams; i++)
                Must(dst.Streams[i].AsSpan().SequenceEqual(src.Streams[i]),
                     $"原有流记录 #{i + 1}（PID 0x{BE16(src.Streams[i], 0):X4}）被改动");

            // 音轨条目：pid(2) + 属性长度 21 + coding 0x86 + 格式/采样率 0x61（6ch / 48kHz）+ lang zho
            var expect8 = new byte[] { 0x11, 0x03, 0x15, 0x86, 0x61, (byte)'z', (byte)'h', (byte)'o' };
            var added = dst.Streams[^1];
            Must(added.AsSpan(0, 8).SequenceEqual(expect8),
                 $"新流记录前 8 字节期望 {Hex(expect8)}，实际 {Hex(added.AsSpan(0, 8))}");
            for (int i = 8; i < added.Length; i++)
                Must(added[i] == 0, $"新流记录第 {i + 1} 字节应为 0，实际 0x{added[i]:X2}");

            Must(dst.Bytes.AsSpan(src.CpiAddr + 24).SequenceEqual(srcBytes.AsSpan(src.CpiAddr)),
                 "ProgramInfo 之后的 CPI / ClipMark / Extension 区被改动");
        });
    }

    // ================================================================ D. InjectGuard

    private static void RunGuard(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【D】InjectGuard 预检护栏");

        var srcM2ts = Path.Combine(tempDir, "D_clip.m2ts");
        var okClpi = Path.Combine(tempDir, "D_ok.clpi");
        var badClpi = Path.Combine(tempDir, "D_bad.clpi");
        var dstDir = Path.Combine(tempDir, "D_dst");
        var dstM2ts = Path.Combine(dstDir, "D_clip.m2ts");
        try
        {
            Directory.CreateDirectory(dstDir);
            WriteFakeClip(srcM2ts, 1000);
            WriteFakeClpi(okClpi, 1000);
            WriteFakeClpi(badClpi, 2000);
            WriteFakeClip(dstM2ts, 1);              // 已存在的目标文件
        }
        catch (Exception ex)
        {
            c.Skip("D InjectGuard 预检", "无法准备临时文件：" + ex.Message);
            return;
        }

        c.Item("D1 源 clip 包数 1000 ≠ CLPI 声明 2000 → 中止（GuardAbortException）", () =>
            ExpectAbort(() => InjectGuard.CheckSourceClip(srcM2ts, badClpi, _ => { }), "CheckSourceClip"));

        c.Item("D2 源 clip 包数 1000 == CLPI 声明 1000 → 不中止", () =>
        {
            var log = new List<string>();
            try { InjectGuard.CheckSourceClip(srcM2ts, okClpi, log.Add); }
            catch (Exception ex)
            {
                throw new CheckFailed($"不应中止，却抛出 {ex.GetType().Name}：{Flatten(ex.Message)}");
            }
            Must(log.Count > 0, "预检没有输出任何日志");
        });

        c.Item("D3 输出目标与源是同一个文件 → 中止", () =>
            ExpectAbort(() => InjectGuard.CheckOutputTarget(srcM2ts, srcM2ts, true, _ => { }), "CheckOutputTarget"));

        c.Item("D4 输出目标已存在且未给 OVERWRITE → 中止", () =>
            ExpectAbort(() => InjectGuard.CheckOutputTarget(srcM2ts, dstM2ts, false, _ => { }), "CheckOutputTarget"));

        c.Item("D5 输出目标已存在且给了 OVERWRITE → 不中止", () =>
        {
            var log = new List<string>();
            try { InjectGuard.CheckOutputTarget(srcM2ts, dstM2ts, true, log.Add); }
            catch (Exception ex)
            {
                throw new CheckFailed($"OVERWRITE=1 时不应中止，却抛出 {ex.GetType().Name}：{Flatten(ex.Message)}");
            }
            Must(log.Count > 0, "预检没有输出任何日志");
        });
    }

    // ================================================================ E. PlaylistTimeline

    private static void RunTimeline(Checklist c, string? dragonBdmv, string? kikiBdmv)
    {
        c.Line("");
        c.Line("【E】PlaylistTimeline 时间轴映射");

        // 优先多段播放列表（能真正测分段映射）；00003 是任务点名的“501 段循环列表”，
        // 现盘上若不存在就依次退到多段的其他列表，最后才是单片盘 1 段的 00001。
        var candidates = new List<string>();
        void AddCandidates(string? bdmv, params string[] names)
        {
            if (bdmv == null) return;
            foreach (var n in names) candidates.Add(Path.Combine(bdmv, "PLAYLIST", n));
        }
        AddCandidates(dragonBdmv, "00003.mpls", "00040.mpls", "00025.mpls", "00002.mpls", "00001.mpls");
        AddCandidates(kikiBdmv, "00001.mpls");

        PlaylistTimeline? tl = null;
        string? usedPath = null;
        var errors = new List<string>();
        foreach (var p in candidates)
        {
            if (!File.Exists(p)) continue;
            try
            {
                var built = PlaylistTimeline.Build(p);
                if (built.Segments.Count == 0) { errors.Add($"{Path.GetFileName(p)}：没有有效段"); continue; }
                tl = built;
                usedPath = p;
                break;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(p)}：{Flatten(ex.Message)}");
            }
        }

        if (tl == null || usedPath == null)
        {
            c.Skip("E 时间轴映射测试",
                   errors.Count == 0
                       ? "没有可用的真实 mpls 素材（I: 盘或路径变化）"
                       : "素材不可用：" + string.Join("；", errors.Take(4)));
            return;
        }

        var tag = $"{Path.GetFileName(usedPath)}，{tl.Segments.Count} 段";

        c.Item($"E1 时间轴总长（{tag}）：TotalTicks 与 MPLS 时长相差 < 1 秒", () =>
        {
            var pl = MplsParser.Parse(usedPath);
            double expect = pl.DurationSeconds * 90000.0;
            double diff = Math.Abs(tl.TotalTicks - expect);
            Must(tl.TotalTicks > 0, "TotalTicks 为 0");
            Must(diff < 90000.0,
                 $"TotalTicks {tl.TotalTicks:N0} 与 MPLS 总时长 {expect:N0} tick 相差 {diff:N0} tick（≥ 1 秒）");
        });

        c.Item($"E2 SliceRange(0, TotalTicks) 片段时长合计 == TotalTicks（{tag}）", () =>
        {
            var slices = tl.SliceRange(0, tl.TotalTicks);
            long sum = slices.Sum(x => x.ClipEnd - x.ClipStart);
            Must(slices.Count == tl.Segments.Count,
                 $"片段数 {slices.Count} ≠ 段数 {tl.Segments.Count}（整段时间轴应逐段切出）");
            Must(sum == tl.TotalTicks, $"片段时长合计 {sum:N0} ≠ TotalTicks {tl.TotalTicks:N0}");
            Must(slices.All(x => x.ClipEnd > x.ClipStart), "存在空片段（ClipEnd ≤ ClipStart）");
            Must(slices.All(x => !string.IsNullOrEmpty(x.Clip)), "存在没有 clip 名的片段");
        });

        c.Item($"E3 Locate(0) 返回第一段，段区间首尾相接（{tag}）", () =>
        {
            if (tl.Locate(0) is not { } first)
                throw new CheckFailed("Locate(0) 返回 null");
            Must(first.Index == tl.Segments[0].Index && first.StartTicks == 0,
                 $"Locate(0) 返回 PI#{first.Index + 1}（起点 {first.StartTicks}），期望第一段 PI#{tl.Segments[0].Index + 1}（起点 0）");
            Must(tl.Locate(tl.TotalTicks) == null, "Locate(TotalTicks) 应返回 null（时间轴尾部之外）");
            if (tl.Locate(tl.TotalTicks - 1) is not { } last || last.Index != tl.Segments[^1].Index)
                throw new CheckFailed("Locate(TotalTicks - 1) 应落在最后一段");
            for (int i = 1; i < tl.Segments.Count; i++)
                Must(tl.Segments[i].StartTicks == tl.Segments[i - 1].EndTicks,
                     $"第 {i + 1} 段起点 {tl.Segments[i].StartTicks} ≠ 上一段终点 {tl.Segments[i - 1].EndTicks}");
            var map = tl.MapToClip(0);
            Must(map != null && map.Value.Clip == tl.Segments[0].Clip,
                 $"MapToClip(0) 未映射到第一段 clip（{tl.Segments[0].Clip}）");
        });
    }

    // ================================================================ F. 同步字节

    private static void RunSyncBytes(Checklist c, string? bdmv)
    {
        c.Line("");
        c.Line("【F】192 字节记录的同步字节");

        if (bdmv == null)
        {
            c.Skip("F 记录同步字节", "找不到 BDMV 素材（I: 盘或路径变化）");
            return;
        }
        var streamDir = Path.Combine(bdmv, "STREAM");
        if (!Directory.Exists(streamDir))
        {
            c.Skip("F 记录同步字节", $"STREAM 目录不存在：{streamDir}");
            return;
        }

        List<FileInfo> files;
        long records = 0, bad = 0;
        string firstBad = "";
        try
        {
            files = new DirectoryInfo(streamDir).GetFiles("*.m2ts")
                                               .OrderBy(f => f.Length)
                                               .Take(3)
                                               .ToList();
            if (files.Count == 0)
            {
                c.Skip("F 记录同步字节", $"{streamDir} 下没有 .m2ts 文件");
                return;
            }
            foreach (var f in files)
            {
                using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                var buf = new byte[RecordSize * 1000];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = fs.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                int whole = read / RecordSize;
                for (int i = 0; i < whole; i++)
                {
                    records++;
                    byte sync = buf[i * RecordSize + 4];      // 记录第 5 字节 = 188 字节 TS 包的 0x47
                    if (sync == 0x47) continue;
                    bad++;
                    if (firstBad.Length == 0)
                        firstBad = $"{f.Name} 第 {i + 1} 条（0x{sync:X2}）";
                }
            }
        }
        catch (Exception ex)
        {
            c.Skip("F 记录同步字节", "读取 m2ts 失败：" + ex.Message);
            return;
        }

        var tag = $"3 个小 m2ts / {records:N0} 条记录";
        c.Item($"F 记录同步字节：{tag}第 5 字节均为 0x47", () =>
        {
            Must(records > 0, "没有读到任何完整记录");
            Must(bad == 0, $"{records:N0} 条记录中有 {bad:N0} 条第 5 字节不是 0x47（首个：{firstBad}）");
        });
    }

    // ================================================================ G. TrueHD

    /// <summary>
    /// TrueHD 合成用例（不依赖大素材）：
    ///   G1 解析：合成 3 帧裸流 → 3 帧、参数正确（48 kHz / 6ch / 24bit / 40 样本 / 75 tick）
    ///   G2 兼容：同步字直开的剥离版裸流（每帧都是 major sync）
    ///   G3 容错：中间插一段垃圾字节 → 重新对齐后仍解析出全部帧
    ///   G4 注入：合成 m2ts 里注入 → PES 头字节与零售盘实测规范逐字节一致
    ///   G5 注入：PMT 里新 PID 的条目 = stream_type 0x83 + 11 字节 ES_info（零售盘实测）
    ///   G6 注入：PTS 按帧步进（75 tick），载荷可被解析器原样读回
    /// 零售盘实测样本（《魔女宅急便》UHD PID 0x1100，2ch）：
    ///   PES 头 00 00 01 FD | len | 80 81 08 | PTS(5) | 0F 81 72
    /// </summary>
    private static void RunTrueHd(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【G】TrueHD 裸流解析与注入封装（合成数据，对照零售盘实测字节）");

        // 合成 3 帧：第 1 帧带 major sync（28 字节头直接取零售盘 5.1 轨的头，字段真实）
        const int frameSize = 64;                 // 帧字节数（含 4 字节帧头）
        var es = BuildTrueHdEs(3, frameSize);
        var thdPath = Path.Combine(tempDir, "G_synth.thd");
        try
        {
            File.WriteAllBytes(thdPath, es);
        }
        catch (Exception ex)
        {
            c.Skip("G TrueHD", "无法写临时文件：" + ex.Message);
            return;
        }

        TrueHdFile? h = null;
        c.Item("G1 解析合成 TrueHD：3 帧、参数 48000/6ch/24bit、IsTrueHd", () =>
        {
            h = TrueHdFile.Load(thdPath);
            Must(h.Frames.Count == 3, $"帧数 {h.Frames.Count} ≠ 3");
            Must(h.SampleRate == 48000, $"采样率 {h.SampleRate} ≠ 48000");
            Must(h.Channels == 6, $"声道 {h.Channels} ≠ 6");
            Must(h.BitDepth == 24, $"位深 {h.BitDepth} ≠ 24");
            Must(h.IsTrueHd, "IsTrueHd 应为 true（major sync 是 0xF8726FBA）");
            Must(h.SamplesPerFrame == 40, $"每帧样本 {h.SamplesPerFrame} ≠ 40");
            Must(h.Step90k == 75, $"PTS 步进 {h.Step90k} ≠ 75");
            Must(h.MajorSyncFrames == 1, $"major sync 帧数 {h.MajorSyncFrames} ≠ 1");
            Must(h.Frames[0].IsMajorSync && !h.Frames[1].IsMajorSync, "major sync 标记落错帧");
            Must(h.Frames[0].Size == frameSize && h.Frames[1].Offset == frameSize, "帧偏移/长度不对");
            Must(Math.Abs(h.DurationSeconds - 3 * 40.0 / 48000) < 1e-9,
                 $"时长 {h.DurationSeconds} 应 = 3*40/48000");
        });

        c.Item("G2 兼容同步字直开的剥离版裸流：3 帧全为 major sync、参数正确", () =>
        {
            var p = Path.Combine(tempDir, "G_syncword.thd");
            File.WriteAllBytes(p, BuildTrueHdSyncWordStream(3));
            var hs = TrueHdFile.Load(p);
            Must(hs.SyncWordStream, "应识别为同步字直开的裸流");
            Must(hs.Frames.Count == 3, $"帧数 {hs.Frames.Count} ≠ 3");
            Must(hs.Frames.All(x => x.IsMajorSync), "同步字直开时每帧都应标记为 major sync");
            Must(hs.SampleRate == 48000 && hs.Channels == 6 && hs.BitDepth == 24,
                 $"参数 {hs.SampleRate}/{hs.Channels}ch/{hs.BitDepth}bit 不对");
            Must(hs.Step90k == 75, $"PTS 步进 {hs.Step90k} ≠ 75");
        });
        c.Item("G3 帧链容错：中间插 7 字节垃圾后重新对齐，仍解析出全部 3 帧", () =>
        {
            var broken = new byte[es.Length + 7];
            Buffer.BlockCopy(es, 0, broken, 0, frameSize);
            for (int i = 0; i < 7; i++) broken[frameSize + i] = 0x00;   // 垃圾（帧头 0000 → 长度 0，非法）
            Buffer.BlockCopy(es, frameSize, broken, frameSize + 7, es.Length - frameSize);
            var p = Path.Combine(tempDir, "G_synth_broken.thd");
            File.WriteAllBytes(p, broken);
            var hb = TrueHdFile.Load(p);
            Must(hb.Frames.Count == 3, $"重新对齐后帧数 {hb.Frames.Count} ≠ 3");
            Must(hb.Resyncs >= 1, "应记录到至少一次重新对齐");
            Must(hb.SkippedBytes >= 7, $"跳过字节 {hb.SkippedBytes} 应 ≥ 7");
        });

        // ---- 注入：合成 m2ts（PAT + PMT + 若干视频包） ----
        ushort pmtPid = 0x0100;
        ushort videoPid = 0x1011;
        ushort newPid = 0x1102;
        var srcM2ts = Path.Combine(tempDir, "G_src.m2ts");
        var dstM2ts = Path.Combine(tempDir, "G_dst.m2ts");
        try
        {
            File.WriteAllBytes(srcM2ts, BuildTrueHdSourceClip(pmtPid, videoPid, 24));
        }
        catch (Exception ex)
        {
            c.Skip("G4~G6 TrueHD 注入", "无法写临时 m2ts：" + ex.Message);
            return;
        }

        M2tsSplicer.Result? res = null;
        c.Item("G4 注入合成单轨 TrueHD → 3 帧全部写入、PES 头与零售规范一致", () =>
        {
            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Audio, Pid = newPid, Language = "jpn", DelayMs = 0, Path = thdPath },
            };
            res = M2tsSplicer.Splice(srcM2ts, dstM2ts, pmtPid, new HashSet<ushort>(), specs, 0);
            Must(res.InsertedAudioFrames == 3, $"注入帧数 {res.InsertedAudioFrames} ≠ 3（{Flatten(res.Message)}）");
            Must(res.InsertedPackets == 3, $"插入包数 {res.InsertedPackets} ≠ 3");
            Must(res.PmtRewrites >= 1, "PMT 没有被改写");

            var dst = File.ReadAllBytes(dstM2ts);
            var pesList = CollectPes(dst, newPid);
            Must(pesList.Count == 3, $"输出里新 PID 的 PES 数 {pesList.Count} ≠ 3");

            var frames = ReadTrueHdFrameBytes(es, 3, frameSize);
            for (int i = 0; i < pesList.Count && i < 3; i++)
            {
                var pes = pesList[i];
                var expectLen = 3 + 8 + frames[i].Length;
                Must(pes.Length >= 17, $"PES#{i} 只有 {pes.Length} 字节");
                Must(pes[0] == 0x00 && pes[1] == 0x00 && pes[2] == 0x01, $"PES#{i} 缺起始码 00 00 01");
                Must(pes[3] == 0xFD, $"PES#{i} stream_id = 0x{pes[3]:X2}，零售盘是 0xFD");
                int plen = (pes[4] << 8) | pes[5];
                Must(plen == expectLen, $"PES#{i} PES_packet_length = {plen}，应为 {expectLen}");
                Must(pes[6] == 0x80, $"PES#{i} flags1 = 0x{pes[6]:X2}，零售盘是 0x80");
                Must(pes[7] == 0x81, $"PES#{i} flags2 = 0x{pes[7]:X2}，零售盘是 0x81（仅 PTS + PES 扩展）");
                Must(pes[8] == 0x08, $"PES#{i} header_data_length = {pes[8]}，零售盘是 8");
                // 零售盘尾部三字节：0F 81 72（TrueHD substream id；AC-3 伴轨才是 0F 81 76）
                Must(pes[14] == 0x0F && pes[15] == 0x81 && pes[16] == 0x72,
                     $"PES#{i} 尾部字节 = {pes[14]:X2} {pes[15]:X2} {pes[16]:X2}，零售盘是 0F 81 72");
                // PTS：0 / 75 / 150
                long pts = ((long)((pes[9] >> 1) & 0x07) << 30)
                           | ((long)pes[10] << 22)
                           | ((long)((pes[11] >> 1) & 0x7F) << 15)
                           | ((long)pes[12] << 7)
                           | ((long)(pes[13] >> 1) & 0x7F);
                Must(pts == i * 75, $"PES#{i} PTS = {pts}，应为 {i * 75}（75 tick/帧）");
                // 载荷逐字节等于源帧
                Must(pes.Length == 17 + frames[i].Length, $"PES#{i} 载荷长度 {pes.Length - 17} ≠ 帧长 {frames[i].Length}");
                for (int k = 0; k < frames[i].Length; k++)
                    Must(pes[17 + k] == frames[i][k], $"PES#{i} 载荷第 {k} 字节 = {pes[17 + k]:X2} ≠ 源帧 {frames[i][k]:X2}");
            }
        });

        c.Item("G5 PMT：新 PID 条目 = stream_type 0x83 + 零售盘 11 字节 ES_info", () =>
        {
            var dst = File.ReadAllBytes(dstM2ts);
            var pmt = FindPmtSection(dst, pmtPid);
            Must(pmt != null, "输出 m2ts 里找不到 PMT");
            var b = pmt!;
            int progInfoLen = ((b[10] & 0x0F) << 8) | b[11];
            int esStart = 12 + progInfoLen;
            int secLen = ((b[1] & 0x0F) << 8) | b[2];
            int bodyEnd = 3 + secLen - 4;
            bool found = false;
            for (int p = esStart; p + 5 <= bodyEnd;)
            {
                int pid = ((b[p + 1] & 0x1F) << 8) | b[p + 2];
                int infoLen = ((b[p + 3] & 0x0F) << 8) | b[p + 4];
                if (pid == newPid)
                {
                    found = true;
                    Must(b[p] == 0x83, $"PMT 里 0x{newPid:X4} 的 stream_type = 0x{b[p]:X2}，零售盘 TrueHD 是 0x83");
                    var want = new byte[] { 0x05, 0x04, 0x41, 0x43, 0x2D, 0x33, 0x81, 0x03, 0x06, 0x48, 0x0F };
                    Must(infoLen == want.Length, $"ES_info_length = {infoLen} ≠ {want.Length}");
                    for (int k = 0; k < want.Length; k++)
                        Must(b[p + 5 + k] == want[k], $"ES_info 第 {k} 字节 = 0x{b[p + 5 + k]:X2} ≠ 0x{want[k]:X2}");
                    break;
                }
                p += 5 + infoLen;
            }
            Must(found, $"PMT 里没有新增的 PID 0x{newPid:X4}");
        });

        c.Item("G6 注入载荷可原样解析回 TrueHD 帧（帧数/参数/字节不变）", () =>
        {
            var dst = File.ReadAllBytes(dstM2ts);
            var pesList = CollectPes(dst, newPid);
            Must(pesList.Count == 3, $"PES 数 {pesList.Count} ≠ 3");
            var round = new byte[pesList.Sum(x => x.Length - 17)];
            int o = 0;
            foreach (var pes in pesList)
            {
                Buffer.BlockCopy(pes, 17, round, o, pes.Length - 17);
                o += pes.Length - 17;
            }
            var p = Path.Combine(tempDir, "G_roundtrip.thd");
            File.WriteAllBytes(p, round);
            var hr = TrueHdFile.Load(p);
            Must(hr.Frames.Count == 3, $"回读帧数 {hr.Frames.Count} ≠ 3");
            Must(hr.SampleRate == 48000 && hr.Channels == 6 && hr.BitDepth == 24, "回读参数不一致");
            Must(hr.Step90k == 75, $"回读 PTS 步进 {hr.Step90k} ≠ 75");
            Must(round.AsSpan().SequenceEqual(es), "回读字节与源裸流不一致");
        });
    }

    // ================================================================ P. TrueHD 注入后校验闭环

    /// <summary>
    /// TrueHD 注入后校验闭环（合成数据，不依赖大素材）：
    ///   P1 major sync 16-bit checksum 算法：零售盘 28 字节头通过；改 1 字节失败；按同一算法重写后往返
    ///   P2 每个 major sync 都解析：8 帧里 4 个 major sync、CRC 全通过、参数一致
    ///   P3 参数不一致：第 2 个 major sync 的采样率改成 96 kHz（重算 CRC）→ 解析警告并列出分歧点
    ///   P4 注入后 TrueHdVerify → PASS：PES/AU/major sync 数、PTS 步进 75、源 AU 逐字节一致
    ///   P5 篡改产物里某个 major sync 的 CRC 字节 → Verify 报 CRC 失败 + 源不一致 → FAIL
    ///   P6 目标 PID 不存在 → FAIL（不崩溃）
    ///   P7 ffprobe JSON 解析（sample_rate 字符串 / 数字两种形态）与报告文本字段/结论行
    /// </summary>
    private static void RunTrueHdVerify(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【P】TrueHD 注入后校验闭环（major sync checksum / 参数一致性 / AU 逐字节 / ffprobe，合成数据）");

        const int frameSize = 64;
        const int frameCount = 8;
        const int msEvery = 2;                       // 每 2 帧一个 major sync → 共 4 个
        var es = BuildTrueHdEsMulti(frameCount, frameSize, msEvery);
        var thdPath = Path.Combine(tempDir, "P_synth.thd");
        var fakePath = Path.Combine(tempDir, "P_fake.thd");
        try
        {
            File.WriteAllBytes(thdPath, es);
        }
        catch (Exception ex)
        {
            c.Skip("P TrueHD 注入后校验", "无法写临时文件：" + ex.Message);
            return;
        }

        c.Item("P1 major sync 16-bit checksum：零售盘头通过、改 1 字节失败、重写后校验往返", () =>
        {
            var hdr = (byte[])TrueHdMajorSync51.Clone();
            Must(TrueHdFile.MajorSyncChecksumOk(hdr, 28), "零售盘 28 字节 major sync 头应通过 checksum");
            Must(TrueHdFile.ComputeMajorSyncChecksum(hdr, 28) == TrueHdFile.StoredMajorSyncChecksum(hdr, 28),
                 "算出的 checksum 应等于头里存的值（小端）");
            var bad = (byte[])hdr.Clone();
            bad[9] ^= 0x01;                          // 改 signature 字节
            Must(!TrueHdFile.MajorSyncChecksumOk(bad, 28), "改 1 字节后 checksum 应失败");
            var rewrite = (byte[])bad.Clone();
            TrueHdFile.WriteMajorSyncChecksum(rewrite, 28);
            Must(TrueHdFile.MajorSyncChecksumOk(rewrite, 28), "按同一算法重写 checksum 后应重新通过");
        });

        c.Item("P2 每个 major sync 都解析：4 个 major sync、CRC 全通过、参数一致", () =>
        {
            var h = TrueHdFile.Load(thdPath);
            Must(h.Frames.Count == frameCount, $"帧数 {h.Frames.Count} ≠ {frameCount}");
            Must(h.MajorSyncFrames == 4, $"major sync 帧数 {h.MajorSyncFrames} ≠ 4");
            Must(h.MajorSyncChecked == 4, $"已解析/校验的 major sync {h.MajorSyncChecked} ≠ 4（只解析首个是旧行为）");
            Must(h.MajorSyncChecksumFailed == 0, $"checksum 失败 {h.MajorSyncChecksumFailed} ≠ 0");
            Must(h.ParametersConsistent, "参数应一致");
            Must(h.Warnings.Count == 0, "不应有警告：" + string.Join(" | ", h.Warnings));
            Must(h.SampleRate == 48000 && h.Channels == 6 && h.BitDepth == 24 && h.SamplesPerFrame == 40,
                 $"参数 {h.SampleRate}/{h.Channels}ch/{h.BitDepth}bit/{h.SamplesPerFrame} 不对");
            Must(h.DurationSeconds > 0, "时长应大于 0");
        });

        c.Item("P3 参数不一致（第 2 个 major sync 改 96 kHz，重算 CRC）→ 警告并列出分歧点", () =>
        {
            File.WriteAllBytes(fakePath, BuildParameterChangedTrueHd(es, frameSize, msEvery, 0x10));
            var h = TrueHdFile.Load(fakePath);
            Must(h.MajorSyncChecked == 4, $"已解析 major sync {h.MajorSyncChecked} ≠ 4");
            Must(h.MajorSyncChecksumFailed == 0, $"重算 CRC 后不应有 checksum 失败：{h.MajorSyncChecksumFailed}");
            Must(!h.ParametersConsistent, "采样率变化应判定参数不一致");
            Must(h.ParamSignatureCount >= 2, $"参数签名数 {h.ParamSignatureCount} 应 ≥ 2");
            Must(h.Divergences >= 1, "应记录至少 1 处分歧");
            Must(h.FirstDivergenceOffset >= 0, "应记录首个分歧偏移");
            Must(h.Warnings.Any(w => w.Contains("采样率") && w.Contains("96000")), "警告应列出采样率分歧");
            Must(h.Warnings.Any(w => w.Contains("每 AU 样本")), "警告应列出 AU 时长（每 AU 样本）分歧");
            Must(h.SampleRate == 48000, $"公开参数仍应取首个 major sync：{h.SampleRate} ≠ 48000");
        });

        // ---- 注入：合成 m2ts（PAT + PMT + null 包，不掺假视频流，保证 ffprobe 能正常解析 TS） ----
        ushort pmtPid = 0x0100;
        ushort newPid = 0x1105;
        var srcM2ts = Path.Combine(tempDir, "P_src.m2ts");
        var dstM2ts = Path.Combine(tempDir, "P_dst.m2ts");
        var corruptM2ts = Path.Combine(tempDir, "P_dst_corrupt.m2ts");
        try
        {
            File.WriteAllBytes(srcM2ts, BuildTrueHdOnlySourceClip(pmtPid, 40));
        }
        catch (Exception ex)
        {
            c.Skip("P4~P6 TrueHD 注入后校验", "无法写临时 m2ts：" + ex.Message);
            return;
        }

        TrueHdVerifyResult? normal = null;
        c.Item("P4 注入后 TrueHdVerify：PES/AU/major sync 数、CRC、PTS 步进、源 AU 逐字节 → PASS", () =>
        {
            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Audio, Pid = newPid, Language = "jpn", DelayMs = 0, Path = thdPath },
            };
            var res = M2tsSplicer.Splice(srcM2ts, dstM2ts, pmtPid, new HashSet<ushort>(), specs, 0);
            Must(res.InsertedAudioFrames == frameCount, $"注入帧数 {res.InsertedAudioFrames} ≠ {frameCount}（{Flatten(res.Message)}）");

            normal = TrueHdVerify.VerifyFromM2ts(dstM2ts, newPid, thdPath);
            Must(normal.PesCount == frameCount, $"PES 数 {normal.PesCount} ≠ {frameCount}");
            Must(normal.AuCount == frameCount, $"AU 数 {normal.AuCount} ≠ {frameCount}");
            Must(normal.MajorSyncCount == 4, $"major sync 数 {normal.MajorSyncCount} ≠ 4");
            Must(normal.MajorSyncChecked == 4, $"已校验 major sync {normal.MajorSyncChecked} ≠ 4");
            Must(normal.MajorSyncCrcFailed == 0, $"CRC 失败 {normal.MajorSyncCrcFailed} ≠ 0");
            Must(normal.SampleRate == 48000 && normal.Channels == 6 && normal.BitDepth == 24,
                 $"参数 {normal.SampleRate}/{normal.Channels}ch/{normal.BitDepth}bit 不对");
            Must(normal.PtsStepBad == 0 && normal.PtsStepMin == 75 && normal.PtsStepMax == 75,
                 $"PTS 步进 {normal.PtsStepMin}～{normal.PtsStepMax}，异常 {normal.PtsStepBad} 条，应恒为 75");
            Must(normal.PtsMax - normal.PtsMin == (frameCount - 1) * 75L,
                 $"PTS 范围 {normal.PtsMin}～{normal.PtsMax} 与 {frameCount} 帧×75 不符");
            Must(normal.SourceCompared == frameCount && normal.SourceMismatches == 0,
                 $"源 AU 比对 {normal.SourceCompared} 帧 / 不一致 {normal.SourceMismatches}");
            Must(normal.Failures.Count == 0, "不应有失败项：" + string.Join(" | ", normal.Failures));
            Must(normal.Pass, "应判定 PASS");
        });

        c.Item("P5 篡改产物里某个 major sync 的 CRC 字节 → Verify 报 CRC 失败 + 源不一致 → FAIL", () =>
        {
            Must(File.Exists(dstM2ts), "P4 没有产出注入结果");
            File.Copy(dstM2ts, corruptM2ts, true);
            Must(PatchTrueHdMajorSyncByte(corruptM2ts, newPid, pesIndex: 2, byteOffsetInAu: 4 + 27),
                 "找不到可篡改的 major sync 载荷（PES/记录布局变了？）");
            var bad = TrueHdVerify.VerifyFromM2ts(corruptM2ts, newPid, thdPath);
            Must(bad.MajorSyncCrcFailed >= 1, $"CRC 失败数 {bad.MajorSyncCrcFailed} 应 ≥ 1");
            Must(bad.FirstBadCrcPes >= 0, "应记录首个 CRC 失败 PES");
            Must(bad.SourceMismatches >= 1, $"与源 AU 不一致 {bad.SourceMismatches} 应 ≥ 1");
            Must(!bad.Pass, "篡改 CRC 后应判定 FAIL");
            var report = TrueHdVerify.FormatReport(bad, corruptM2ts, newPid, thdPath);
            Must(report.Contains("结论：FAIL"), "报告应给出 FAIL 结论");
            Must(report.Contains("major sync CRC"), "报告应含 major sync CRC 段");
        });

        c.Item("P6 目标 PID 不存在 → FAIL 且不崩溃", () =>
        {
            var r = TrueHdVerify.VerifyFromM2ts(dstM2ts, 0x1200);
            Must(!r.Pass, "不存在的 PID 不应判定 PASS");
            Must(!r.StructureOk, "不存在的 PID 应标记为结构错误");
            Must(r.PesCount == 0, $"PES 数 {r.PesCount} ≠ 0");
            Must(r.Failures.Count > 0, "应给出失败原因");
        });

        c.Item("P7 ffprobe JSON 解析（字符串/数字参数）+ 报告字段与结论行", () =>
        {
            const string json = "{\"streams\":[{\"index\":0,\"codec_name\":\"hevc\"},"
                                + "{\"index\":1,\"codec_name\":\"truehd\",\"sample_rate\":\"48000\",\"channels\":6,"
                                + "\"channel_layout\":\"5.1(side)\"}]}";
            var streams = TrueHdVerify.ParseFfprobeStreams(json);
            Must(streams.Count == 2, $"流数 {streams.Count} ≠ 2");
            Must(streams[1].Codec == "truehd" && streams[1].SampleRate == 48000 && streams[1].Channels == 6,
                 $"truehd 流字段解析不对：{streams[1].Text}");
            Must(streams[1].Layout == "5.1(side)", $"channel_layout = {streams[1].Layout}");
            var streams2 = TrueHdVerify.ParseFfprobeStreams(
                "{\"streams\":[{\"index\":0,\"codec_name\":\"truehd\",\"sample_rate\":96000,\"channels\":8}]}");
            Must(streams2.Count == 1 && streams2[0].SampleRate == 96000 && streams2[0].Channels == 8,
                 "数字形态 sample_rate / channels 解析不对");

            Must(normal != null, "P4 没有产出正常校验结果");
            var report = TrueHdVerify.FormatReport(normal!, dstM2ts, newPid, thdPath);
            Must(report.Contains("结论：PASS"), "正常报告应含 PASS 结论");
            foreach (var key in new[] { "PES 数", "AU 数", "major sync 数", "major sync CRC", "PTS", "ffprobe", "参数" })
                Must(report.Contains(key), $"报告缺少字段：{key}");
        });
    }

    /// <summary>合成 count 帧 TrueHD 裸流：每 majorSyncEvery 帧带一个 28 字节 major sync 头（其余为普通帧）。</summary>
    private static byte[] BuildTrueHdEsMulti(int count, int frameSize, int majorSyncEvery)
    {
        var es = new byte[count * frameSize];
        for (int i = 0; i < count; i++)
        {
            int o = i * frameSize;
            int half = frameSize / 2;
            es[o] = (byte)(half >> 8);
            es[o + 1] = (byte)half;
            es[o + 2] = (byte)(0xA0 + i);
            es[o + 3] = 0xD8;
            int body = o + 4;
            if (majorSyncEvery > 0 && i % majorSyncEvery == 0)
            {
                Buffer.BlockCopy(TrueHdMajorSync51, 0, es, body, TrueHdMajorSync51.Length);
                body += TrueHdMajorSync51.Length;
            }
            for (int k = body; k < o + frameSize; k++)
                es[k] = (byte)(0x40 + ((k - body) & 0x3F));   // 帧数据（任意，但避免出现同步字）
        }
        return es;
    }

    /// <summary>
    /// 把第 frameIndex 帧 major sync 的 ratebits 改成 rateByte 的高 4 位（例如 0x10 = 96 kHz / 80 样本每 AU），
    /// 再按 FFmpeg 同一算法重算 16-bit checksum —— 造“参数不一致但 checksum 合法”的样本。
    /// </summary>
    private static byte[] BuildParameterChangedTrueHd(byte[] es, int frameSize, int frameIndex, byte rateByte)
    {
        var copy = (byte[])es.Clone();
        int sync = frameIndex * frameSize + 4;
        Must(sync + 28 <= copy.Length, "帧索引超出合成流范围");
        Must(copy[sync] == 0xF8 && copy[sync + 1] == 0x72 && copy[sync + 2] == 0x6F, "该帧不是 major sync 帧");
        copy[sync + 4] = (byte)((copy[sync + 4] & 0x0F) | (rateByte & 0xF0));
        TrueHdFile.WriteMajorSyncChecksum(copy.AsSpan(sync, 28), 28);
        return copy;
    }

    /// <summary>篡改指定 PES 里 AU 的某个字节（只适用于该 PES 的第一个 TS 包，合成样本足够小）。</summary>
    private static bool PatchTrueHdMajorSyncByte(string m2tsPath, ushort pid, int pesIndex, int byteOffsetInAu)
    {
        var data = File.ReadAllBytes(m2tsPath);
        int seen = -1;
        for (int o = 0; o + RecordSize <= data.Length; o += RecordSize)
        {
            if (data[o + 4] != 0x47) continue;
            int p = ((data[o + 5] & 0x1F) << 8) | data[o + 6];
            if (p != pid || (data[o + 5] & 0x40) == 0) continue;
            seen++;
            if (seen != pesIndex) continue;
            int afc = (data[o + 7] >> 4) & 3;
            if ((afc & 1) == 0) return false;
            int start = o + 4 + (afc == 3 ? 5 + data[o + 8] : 4);
            int pos = start + 17 + byteOffsetInAu;      // PES 头 17 字节之后是 AU
            if (pos >= data.Length) return false;
            data[pos] ^= 0xFF;
            File.WriteAllBytes(m2tsPath, data);
            return true;
        }
        return false;
    }

    // ================================================================ H. TrueHD + AC-3 伴轨（AUDPAIR）

    /// <summary>
    /// TrueHD + AC-3 伴轨合成用例（不依赖大素材）：零售蓝光 TrueHD 轨的封装规范是
    /// “同一个 PID 上两条子流交织”——TrueHD 子流标记 0F 81 72、PTS 步进 75 tick，
    /// AC-3 伴轨子流标记 0F 81 76、PTS 步进 2880 tick，PMT 只有一条 stream_type 0x83 + 11 字节 ES_info。
    /// 这里用 3 个 TrueHD 帧 + 3 个 AC-3 帧验证：交错顺序按 PTS、PES 头标记正确、PMT 恰好一条 0x83 条目。
    /// </summary>
    private static void RunAudioPair(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【H】TrueHD + AC-3 伴轨（AUDPAIR）：同一 PID 交织 0x72 / 0x76 子流（合成数据）");

        const int thdFrameSize = 64;      // TrueHD 帧（含 4 字节帧头）
        const int ac3FrameSize = 128;     // AC-3 帧（48 kHz / 32 kbps 档的合法帧长）
        var thdEs = BuildTrueHdEs(3, thdFrameSize);
        var ac3Es = BuildAc3Es(3, ac3FrameSize);
        var thdPath = Path.Combine(tempDir, "H_pair.thd");
        var ac3Path = Path.Combine(tempDir, "H_pair.ac3");
        try
        {
            File.WriteAllBytes(thdPath, thdEs);
            File.WriteAllBytes(ac3Path, ac3Es);
        }
        catch (Exception ex)
        {
            c.Skip("H TrueHD + AC-3 伴轨", "无法写临时文件：" + ex.Message);
            return;
        }

        c.Item("H1 解析合成 AC-3：3 帧、48000 Hz、PTS 步进 2880（整读与流式解析一致）", () =>
        {
            var a = Ac3File.Load(ac3Path);
            Must(a.Frames.Count == 3, $"帧数 {a.Frames.Count} ≠ 3");
            Must(a.SampleRate == 48000, $"采样率 {a.SampleRate} ≠ 48000");
            Must(a.Channels == 6, $"声道 {a.Channels} ≠ 6（acmod=7 + lfeon=1 = 5.1）");
            Must(a.Frames.All(x => x.Size == ac3FrameSize), "帧长与合成时不符");
            var step = (long)1536 * 90000 / a.SampleRate;
            Must(step == 2880, $"AC-3 PTS 步进 {step} ≠ 2880（1536 样本 = 32 ms）");
            var s = Ac3File.LoadStreaming(ac3Path);
            Must(s.Frames.Count == 3, $"流式解析帧数 {s.Frames.Count} ≠ 3");
            Must(s.SampleRate == 48000, $"流式解析采样率 {s.SampleRate} ≠ 48000");
            Must(s.Frames.Select(x => (x.Offset, x.Size)).SequenceEqual(a.Frames.Select(x => (x.Offset, x.Size))),
                 "流式解析与整读的帧偏移/长度不一致");
        });

        // ---- 注入：合成 m2ts（PAT + PMT + 若干视频包） ----
        ushort pmtPid = 0x0100;
        ushort videoPid = 0x1011;
        ushort newPid = 0x1103;
        var srcM2ts = Path.Combine(tempDir, "H_src.m2ts");
        var dstM2ts = Path.Combine(tempDir, "H_dst.m2ts");
        try
        {
            File.WriteAllBytes(srcM2ts, BuildTrueHdSourceClip(pmtPid, videoPid, 24));
        }
        catch (Exception ex)
        {
            c.Skip("H2~H5 AUDPAIR 注入", "无法写临时 m2ts：" + ex.Message);
            return;
        }

        M2tsSplicer.Result? res = null;
        c.Item("H2 AUDPAIR 注入：6 帧（3 TrueHD + 3 AC-3）全部写入、PMT 已改写", () =>
        {
            var specs = new List<TrackSpec>
            {
                new()
                {
                    Kind = TrackKind.AudioPairThdAc3, Pid = newPid, Language = "jpn", DelayMs = 0,
                    Path = thdPath, Path2 = ac3Path,
                },
            };
            res = M2tsSplicer.Splice(srcM2ts, dstM2ts, pmtPid, new HashSet<ushort>(), specs, 0);
            Must(res.InsertedAudioFrames == 6, $"注入帧数 {res.InsertedAudioFrames} ≠ 6（{Flatten(res.Message)}）");
            Must(res.InsertedPackets == 6, $"插入包数 {res.InsertedPackets} ≠ 6");
            Must(res.PmtRewrites >= 1, "PMT 没有被改写");
        });

        // 期望的交错顺序（PTS 相同时 TrueHD 在前）：0x72@0、0x76@0、0x72@75、0x72@150、0x76@2880、0x76@5760
        var expectMarker = new byte[] { 0x72, 0x76, 0x72, 0x72, 0x76, 0x76 };
        var expectPts = new long[] { 0, 0, 75, 150, 2880, 5760 };
        // 每个 PES 的期望载荷（源裸流切片）：0x72 依次取 TrueHD 第 0/1/2 帧，0x76 依次取 AC-3 第 0/1/2 帧
        var thdPayloads = ReadTrueHdFrameBytes(thdEs, 3, thdFrameSize);
        var ac3Payloads = new List<byte[]>();
        for (int i = 0; i < 3; i++) ac3Payloads.Add(ac3Es.AsSpan(i * ac3FrameSize, ac3FrameSize).ToArray());
        var expectPayload = new[]
        {
            thdPayloads[0], ac3Payloads[0], thdPayloads[1], thdPayloads[2], ac3Payloads[1], ac3Payloads[2],
        };

        c.Item("H3 交错顺序按 PTS（THD@0 / AC3@0 / THD@75 / THD@150 / AC3@2880 / AC3@5760）", () =>
        {
            var dst = File.ReadAllBytes(dstM2ts);
            var pesList = CollectPes(dst, newPid);
            Must(pesList.Count == 6, $"输出里新 PID 的 PES 数 {pesList.Count} ≠ 6");
            for (int i = 0; i < 6; i++) MustPesShape(pesList[i], expectMarker[i], expectPts[i], expectPayload[i], i);
        });

        c.Item("H4 PTS 步进：TrueHD 75 tick / AC-3 2880 tick", () =>
        {
            var dst = File.ReadAllBytes(dstM2ts);
            var pesList = CollectPes(dst, newPid);
            var thdPts = new List<long>();
            var ac3Pts = new List<long>();
            foreach (var pes in pesList)
            {
                Must(pes[14] == 0x0F && pes[15] == 0x81, "PES 扩展字节不是 0F 81");
                if (pes[16] == 0x72) thdPts.Add(ReadPesPts(pes));
                else if (pes[16] == 0x76) ac3Pts.Add(ReadPesPts(pes));
                else throw new CheckFailed($"未知子流标记 0x{pes[16]:X2}");
            }
            Must(thdPts.Count == 3, $"TrueHD PES 数 {thdPts.Count} ≠ 3");
            Must(ac3Pts.Count == 3, $"AC-3 PES 数 {ac3Pts.Count} ≠ 3");
            for (int i = 1; i < thdPts.Count; i++)
                Must(thdPts[i] - thdPts[i - 1] == 75, $"TrueHD PTS 步进 {thdPts[i] - thdPts[i - 1]} ≠ 75");
            for (int i = 1; i < ac3Pts.Count; i++)
                Must(ac3Pts[i] - ac3Pts[i - 1] == 2880, $"AC-3 PTS 步进 {ac3Pts[i] - ac3Pts[i - 1]} ≠ 2880");
            // 全序列 PTS 单调不减（两条流按 PTS 合并）
            long prev = long.MinValue;
            foreach (var pes in pesList)
            {
                long pts = ReadPesPts(pes);
                Must(pts >= prev, $"PES 序列 PTS {pts} 小于前一条 {prev}（没有按 PTS 交错）");
                prev = pts;
            }
        });

        c.Item("H5 PMT：恰好一条 stream_type 0x83 条目 + 11 字节 ES_info（多声道 0x0F）", () =>
        {
            var dst = File.ReadAllBytes(dstM2ts);
            var pmt = FindPmtSection(dst, pmtPid);
            Must(pmt != null, "输出 m2ts 里找不到 PMT");
            var b = pmt!;
            int progInfoLen = ((b[10] & 0x0F) << 8) | b[11];
            int esStart = 12 + progInfoLen;
            int secLen = ((b[1] & 0x0F) << 8) | b[2];
            int bodyEnd = 3 + secLen - 4;

            int count83 = 0;
            bool found = false;
            var want = new byte[] { 0x05, 0x04, 0x41, 0x43, 0x2D, 0x33, 0x81, 0x03, 0x06, 0x48, 0x0F };
            for (int p = esStart; p + 5 <= bodyEnd;)
            {
                int pid = ((b[p + 1] & 0x1F) << 8) | b[p + 2];
                int infoLen = ((b[p + 3] & 0x0F) << 8) | b[p + 4];
                if (b[p] == 0x83) count83++;
                if (pid == newPid)
                {
                    found = true;
                    Must(b[p] == 0x83, $"PMT 里 0x{newPid:X4} 的 stream_type = 0x{b[p]:X2}，应为 0x83");
                    Must(infoLen == want.Length, $"ES_info_length = {infoLen} ≠ {want.Length}");
                    for (int k = 0; k < want.Length; k++)
                        Must(b[p + 5 + k] == want[k], $"ES_info 第 {k} 字节 = 0x{b[p + 5 + k]:X2} ≠ 0x{want[k]:X2}");
                }
                p += 5 + infoLen;
            }
            Must(found, $"PMT 里没有新增的 PID 0x{newPid:X4}");
            Must(count83 == 1, $"PMT 里 stream_type 0x83 的条目有 {count83} 条，应恰好 1 条");
        });
    }

    // ================================================================ I. SUP 时间轴整体偏移（SupShift）

    /// <summary>
    /// 合成 SUP（3 个显示集，各 PCS + ODS + END）验证时间轴整体偏移：
    /// I1 正偏移：全部 PTS/DTS 精确 +N tick，段字节不变、显示集结构完整；
    /// I2 负偏移：首组整组越过 0 → 整组丢弃（3 段 1 组），其后两组保留且段字节不变、输出仍从 PCS 开始；
    /// I3 零偏移：输出与输入逐字节相同（MD5 也相同），现有 SupFile / PgsReader 仍能解析。
    /// </summary>
    private static void RunSupShift(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【I】SUP（PGS）字幕时间轴整体偏移：按显示集整组平移 / 整组丢弃（合成数据）");

        // 3 个显示集：1s / 2s / 3s（90kHz），每组 PCS(0x16) + ODS(0x15) + END(0x80)，共 9 段。
        var srcPath = Path.Combine(tempDir, "I_shift_src.sup");
        var srcBytes = BuildSyntheticSup(new long[] { 90000, 180000, 270000 }, out var srcSegs);
        try
        {
            File.WriteAllBytes(srcPath, srcBytes);
        }
        catch (Exception ex)
        {
            c.Skip("I SUP 时间轴偏移", "无法写临时 SUP：" + ex.Message);
            return;
        }

        c.Item("I1 正偏移 +1500ms：全部 PTS/DTS +135000 tick、段字节不变、显示集结构完整", () =>
        {
            var dst = Path.Combine(tempDir, "I_shift_p1500.sup");
            var r = SupShift.Shift(srcPath, dst, 1500);
            Must(r.TotalSegments == 9, $"源段数 {r.TotalSegments} ≠ 9");
            Must(r.TotalDisplaySets == 3, $"源显示集数 {r.TotalDisplaySets} ≠ 3");
            Must(r.WrittenSegments == 9, $"写出段数 {r.WrittenSegments} ≠ 9");
            Must(r.DroppedSegments == 0 && r.DroppedDisplaySets == 0, "正偏移不应丢弃任何段 / 显示集");
            Must(r.FirstPts == 90000 + 135000, $"首段 PTS {r.FirstPts} ≠ {90000 + 135000}");
            Must(r.LastPts == 270000 + 135000, $"末段 PTS {r.LastPts} ≠ {270000 + 135000}");
            Must(r.OriginalFirstPts == 90000 && r.OriginalLastPts == 270000,
                 $"源首末 PTS 记录不对（{r.OriginalFirstPts} ~ {r.OriginalLastPts}）");

            var outRaw = ReadSupRecords(File.ReadAllBytes(dst));
            Must(outRaw.Count == 9, $"回读段数 {outRaw.Count} ≠ 9");
            for (int i = 0; i < srcSegs.Count; i++)
            {
                Must(outRaw[i].Pts == srcSegs[i].Pts + 135000,
                     $"第 {i + 1} 段 PTS {outRaw[i].Pts} ≠ 源 {srcSegs[i].Pts} + 135000");
                Must(outRaw[i].Dts == srcSegs[i].Pts + 135000,
                     $"第 {i + 1} 段 DTS {outRaw[i].Dts} 未随 PTS 同步平移（合成源 DTS=PTS={srcSegs[i].Pts}）");
                Must(BytesEqual(outRaw[i].Segment, srcSegs[i].Bytes), $"第 {i + 1} 段字节与源不一致");
            }
            // 显示集结构：每 3 段 = PCS + ODS + END
            for (int s = 0; s < 3; s++)
            {
                Must(outRaw[s * 3].Type == 0x16, $"显示集 #{s + 1} 首段不是 PCS（0x{outRaw[s * 3].Type:X2}）");
                Must(outRaw[s * 3 + 2].Type == 0x80, $"显示集 #{s + 1} 末段不是 END（0x{outRaw[s * 3 + 2].Type:X2}）");
            }
            // 现有读取器 PgsReader 也能正常拆段
            var outSegs = PgsReader.ReadSegments(dst);
            Must(outSegs.Count == 9, $"PgsReader 回读段数 {outSegs.Count} ≠ 9");
            for (int i = 0; i < 9; i++)
                Must(outSegs[i].Pts == outRaw[i].Pts && BytesEqual(outSegs[i].Bytes, outRaw[i].Segment),
                     $"PgsReader 与自检解析的第 {i + 1} 段不一致");
        });

        c.Item("I2 负偏移 -1500ms：首组（1s）整组丢弃、其后两组保留且段字节不变、输出仍从 PCS 开始", () =>
        {
            var dst = Path.Combine(tempDir, "I_shift_m1500.sup");
            var r = SupShift.Shift(srcPath, dst, -1500);
            Must(r.TotalSegments == 9, $"源段数 {r.TotalSegments} ≠ 9");
            Must(r.WrittenSegments == 6, $"写出段数 {r.WrittenSegments} ≠ 6（应为 3 组减 1 组）");
            Must(r.DroppedSegments == 3, $"丢弃段数 {r.DroppedSegments} ≠ 3（应为整组 3 段）");
            Must(r.DroppedDisplaySets == 1, $"丢弃显示集数 {r.DroppedDisplaySets} ≠ 1");
            Must(r.FirstDroppedOriginalPts == 90000, $"被丢显示集原首段 PTS {r.FirstDroppedOriginalPts} ≠ 90000");
            Must(r.FirstPts == 180000 - 135000, $"写出首段 PTS {r.FirstPts} ≠ {180000 - 135000}");
            Must(r.LastPts == 270000 - 135000, $"写出末段 PTS {r.LastPts} ≠ {270000 - 135000}");

            var outRaw = ReadSupRecords(File.ReadAllBytes(dst));
            Must(outRaw.Count == 6, $"回读段数 {outRaw.Count} ≠ 6");
            Must(outRaw[0].Type == 0x16,
                 $"输出首段不是 PCS（0x{outRaw[0].Type:X2}）：整组丢弃后必须从 PCS 开始，不能残留 ODS");
            Must(outRaw[^1].Type == 0x80, $"输出末段不是 END（0x{outRaw[^1].Type:X2}）");
            for (int i = 0; i < 6; i++)
            {
                // 输出第 i 段 = 源第 i+4 段（跳过被整组丢弃的第 1 组 3 段）
                Must(outRaw[i].Pts == srcSegs[i + 3].Pts - 135000,
                     $"第 {i + 1} 段 PTS {outRaw[i].Pts} ≠ 源 {srcSegs[i + 3].Pts} - 135000");
                Must(outRaw[i].Dts == srcSegs[i + 3].Pts - 135000, $"第 {i + 1} 段 DTS 未同步平移");
                Must(BytesEqual(outRaw[i].Segment, srcSegs[i + 3].Bytes),
                     $"第 {i + 1} 段字节与源不一致（整组丢弃不应改动剩余段）");
                Must(outRaw[i].Type == srcSegs[i + 3].Bytes[0], $"第 {i + 1} 段类型与源不一致");
            }
        });

        c.Item("I3 偏移 0ms：输出与输入逐字节相同（内容与 MD5 一致），现有解析器仍可读", () =>
        {
            var dst = Path.Combine(tempDir, "I_shift_0.sup");
            var r = SupShift.Shift(srcPath, dst, 0);
            Must(r.WrittenSegments == 9 && r.DroppedSegments == 0, "0 偏移不应丢弃任何段");
            var outBytes = File.ReadAllBytes(dst);
            Must(outBytes.Length == srcBytes.Length,
                 $"0 偏移输出 {outBytes.Length} 字节 ≠ 输入 {srcBytes.Length} 字节");
            Must(BytesEqual(outBytes, srcBytes), "0 偏移输出与输入不是逐字节相同");
            string md5Src = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(srcBytes));
            string md5Dst = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(outBytes));
            Must(md5Src == md5Dst, $"MD5 不一致：源 {md5Src} / 输出 {md5Dst}");

            var sup = SupFile.Load(dst);
            Must(sup.Valid, "现有 SupFile 解析器把输出判为无效：" + string.Join("；", sup.Warnings));
            Must(sup.SegmentCount == 9, $"SupFile 解析段数 {sup.SegmentCount} ≠ 9");
            Must(sup.Width == 1920 && sup.Height == 1080, $"SupFile 解析分辨率 {sup.ResolutionText} ≠ 1920×1080");
            var outSegs = PgsReader.ReadSegments(dst);
            Must(outSegs.Count == 9, $"PgsReader 回读段数 {outSegs.Count} ≠ 9");
        });
    }

    /// <summary>合成一个最小但结构完整的 SUP：每个显示集 = PCS + ODS + END（DTS 与 PTS 相同）。</summary>
    private static byte[] BuildSyntheticSup(long[] displaySetPts, out List<PgsSegment> segments)
    {
        // PCS 载荷 19 字节：1920×1080、帧率索引 1（23.976）——与零售 PCS 头部同构，SupFile 可解析。
        var pcsData = new byte[19];
        pcsData[0] = 0x07; pcsData[1] = 0x80;   // video_width  = 1920
        pcsData[2] = 0x04; pcsData[3] = 0x38;   // video_height = 1080
        pcsData[4] = 0x10;                      // frame_rate  = 1 → 23.976
        var odsData = new byte[24];
        for (int k = 0; k < odsData.Length; k++) odsData[k] = (byte)(0xA0 + k);

        var all = new List<byte>();
        segments = new List<PgsSegment>();
        foreach (long pts in displaySetPts)
        {
            AppendSupRecord(all, segments, pts, dts: pts, type: 0x16, data: pcsData);
            AppendSupRecord(all, segments, pts, dts: pts, type: 0x15, data: odsData);
            AppendSupRecord(all, segments, pts, dts: pts, type: 0x80, data: Array.Empty<byte>());
        }
        return all.ToArray();
    }

    /// <summary>追加一条 SUP 记录（PG + PTS + DTS + type + size + data），并登记对应的 PgsSegment。</summary>
    private static void AppendSupRecord(List<byte> output, List<PgsSegment> segments, long pts, long dts, byte type, byte[] data)
    {
        int size = data.Length;
        void Be32(long v)
        {
            output.Add((byte)(v >> 24));
            output.Add((byte)(v >> 16));
            output.Add((byte)(v >> 8));
            output.Add((byte)v);
        }

        output.Add(0x50);
        output.Add(0x47);
        Be32(pts);
        Be32(dts);
        output.Add(type);
        output.Add((byte)(size >> 8));
        output.Add((byte)size);
        output.AddRange(data);

        var seg = new byte[3 + size];
        seg[0] = type;
        seg[1] = (byte)(size >> 8);
        seg[2] = (byte)size;
        Buffer.BlockCopy(data, 0, seg, 3, size);
        segments.Add(new PgsSegment { Pts = pts, Bytes = seg });
    }

    /// <summary>只读解析 SUP 记录（PTS / DTS / 类型 / 段字节），供偏移自检核对时间戳。</summary>
    private static List<(long Pts, long Dts, byte Type, byte[] Segment)> ReadSupRecords(byte[] b)
    {
        var list = new List<(long Pts, long Dts, byte Type, byte[] Segment)>();
        int p = 0;
        while (p + 13 <= b.Length)
        {
            Must(b[p] == 0x50 && b[p + 1] == 0x47, $"偏移 {p} 处不是 PG 标记");
            long pts = ((long)b[p + 2] << 24) | ((long)b[p + 3] << 16) | ((long)b[p + 4] << 8) | b[p + 5];
            long dts = ((long)b[p + 6] << 24) | ((long)b[p + 7] << 16) | ((long)b[p + 8] << 8) | b[p + 9];
            byte type = b[p + 10];
            int size = (b[p + 11] << 8) | b[p + 12];
            Must(p + 13 + size <= b.Length, $"偏移 {p} 处段长度 {size} 越界");
            var seg = new byte[3 + size];
            seg[0] = type;
            seg[1] = (byte)(size >> 8);
            seg[2] = (byte)size;
            Array.Copy(b, p + 13, seg, 3, size);
            list.Add((pts, dts, type, seg));
            p += 13 + size;
        }
        Must(p == b.Length, $"记录解析后剩余 {b.Length - p} 字节（不是完整的 SUP 记录序列）");
        return list;
    }

    // ================================================================ K. PGS 边界规则（调色板 / ODS 分片 / 淡入淡出 / len 自检）

    /// <summary>
    /// 合成 SUP 验证 PGS 边界规则（移植自 SubtitleEdit libse/BluRaySup 的成熟规则）：
    /// K1 0xFF 恒透明；K2 T&lt;14 黑化；K3 两个 ODS 分片按 seq 拼成一个对象；
    /// K4 只有 PCS+PDS 的调色板更新组不报错且标记 PaletteUpdateOnly；
    /// K5 同 object 连续 3 个纯调色板 PCS 合并后剩 1 个（保留最后一帧）；
    /// K6 len 字段越界时截断解析并记 warning（不抛异常）；
    /// K7 EpochStart 清空调色板（不继承上一个 epoch 的残留）；
    /// K8 缺 last_in_seq 的 ODS 对象被丢弃且不崩溃。
    /// </summary>
    private static void RunPgsRules(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【K】PGS 边界规则：调色板 0xFF 透明 / T<14 黑化、ODS 分片拼接、纯调色板更新、淡入淡出合并、len 自检（合成数据）");

        // 共用的最小显示集构件：PCS(11B 头，可带 1 个 object) / PDS / ODS
        static byte[] Pcs(int paletteId, bool paletteUpdate, int objectId = -1,
            PgsCompositionState state = PgsCompositionState.Normal)
        {
            var d = new byte[11 + (objectId >= 0 ? 8 : 0)];
            d[0] = 0x07; d[1] = 0x80;   // video_width  = 1920
            d[2] = 0x04; d[3] = 0x38;   // video_height = 1080
            d[4] = 0x10;                // frame_rate  = 23.976
            d[5] = 0x00; d[6] = 0x01;   // composition_number
            d[7] = (byte)state;
            d[8] = (byte)(paletteUpdate ? 0x80 : 0x00);
            d[9] = (byte)paletteId;
            d[10] = (byte)(objectId >= 0 ? 1 : 0);
            if (objectId >= 0)
            {
                d[11] = (byte)(objectId >> 8);
                d[12] = (byte)objectId;
            }
            return d;
        }

        static byte[] Pds(int paletteId, int version, params (byte Index, byte Y, byte Cr, byte Cb, byte T)[] entries)
        {
            var d = new byte[2 + entries.Length * 5];
            d[0] = (byte)paletteId;
            d[1] = (byte)version;
            for (int i = 0; i < entries.Length; i++)
            {
                int o = 2 + i * 5;
                d[o] = entries[i].Index;
                d[o + 1] = entries[i].Y;
                d[o + 2] = entries[i].Cr;
                d[o + 3] = entries[i].Cb;
                d[o + 4] = entries[i].T;
            }
            return d;
        }

        static byte[] OdsFirst(int objectId, int version, int width, int height, byte[] data, bool last = false)
        {
            var d = new byte[11 + data.Length];
            d[0] = (byte)(objectId >> 8); d[1] = (byte)objectId;
            d[2] = (byte)version;
            d[3] = (byte)(0x80 | (last ? 0x40 : 0x00));
            int declared = data.Length;          // 只记录；合成用例不依赖该字段判定完整性
            d[4] = (byte)(declared >> 16); d[5] = (byte)(declared >> 8); d[6] = (byte)declared;
            d[7] = (byte)(width >> 8); d[8] = (byte)width;
            d[9] = (byte)(height >> 8); d[10] = (byte)height;
            Buffer.BlockCopy(data, 0, d, 11, data.Length);
            return d;
        }

        static byte[] OdsCont(int objectId, int version, int seq, byte[] data, bool last)
        {
            var d = new byte[4 + data.Length];
            d[0] = (byte)(objectId >> 8); d[1] = (byte)objectId;
            d[2] = (byte)version;
            d[3] = (byte)((last ? 0x40 : 0x00) | (seq & 0x3F));
            Buffer.BlockCopy(data, 0, d, 4, data.Length);
            return d;
        }

        static byte[] Sup(params (long Pts, byte Type, byte[] Data)[] records)
        {
            var all = new List<byte>();
            foreach (var (pts, type, data) in records)
            {
                int size = data.Length;
                void Be32(long v)
                {
                    all.Add((byte)(v >> 24)); all.Add((byte)(v >> 16));
                    all.Add((byte)(v >> 8)); all.Add((byte)v);
                }
                all.Add(0x50); all.Add(0x47);
                Be32(pts); Be32(pts); all.Add(type);
                all.Add((byte)(size >> 8)); all.Add((byte)size);
                all.AddRange(data);
            }
            return all.ToArray();
        }

        var noData = Array.Empty<byte>();
        // 调色板：0xFF 项文件里 T=255（按规则必须仍透明）；索引 1 的 T=10（黑化）；索引 2 正常色。
        var palettePcs = Pcs(0, paletteUpdate: false);
        var palettePds = Pds(0, 0,
            (0xFF, 250, 128, 128, 255),
            (1, 250, 40, 40, 10),
            (2, 100, 200, 50, 200));
        var paletteSup = Sup((90000, 0x16, palettePcs), (90000, 0x14, palettePds), (90000, 0x80, noData));

        c.Item("K1 调色板索引 0xFF 恒为全透明（文件里 T=255 也一样）", () =>
        {
            var sets = PgsReader.ReadDisplaySets(paletteSup, out var warns);
            Must(sets.Count == 1, $"显示集数 {sets.Count} ≠ 1");
            var palette = sets[0].Palette;
            Must(palette != null, "显示集没有解析出调色板");
            var e = palette!.GetEntry(0xFF);
            Must(e.IsTransparent, "0xFF 项没有判为透明");
            Must(e.T == 0, $"0xFF 项有效 alpha = {e.T}，应为 0");
            Must(e.Rgb == 0x000000, $"0xFF 项 RGB = 0x{e.Rgb:X6}，应为 0x000000");
            Must(warns.Count == 0, "纯调色板显示集不应产生警告：" + string.Join("；", warns));

            // 文件路径入口（ReadDisplaySets(string, out)）与内存入口一致
            var path = Path.Combine(tempDir, "K_palette.sup");
            File.WriteAllBytes(path, paletteSup);
            var sets2 = PgsReader.ReadDisplaySets(path, out var warns2);
            Must(sets2.Count == 1, $"文件入口显示集数 {sets2.Count} ≠ 1");
            Must(sets2[0].Palette!.GetEntry(0xFF).IsTransparent, "文件入口的 0xFF 项没有判为透明");
            Must(warns2.Count == 0, "文件入口不应产生警告：" + string.Join("；", warns2));
        });

        c.Item("K2 调色板 T<14 的索引按全黑处理（T=10 → RGB 0x000000）", () =>
        {
            var sets = PgsReader.ReadDisplaySets(paletteSup, out _);
            var palette = sets[0].Palette;
            Must(palette != null, "显示集没有解析出调色板");
            var black = palette!.GetEntry(1);
            Must(black.IsBlack, "T=10 项没有判为黑化");
            Must(!black.IsTransparent, "T=10 项不应判为全透明");
            Must(black.T == 10, $"T=10 项有效 alpha = {black.T}，应为 10");
            Must(black.Rgb == 0x000000, $"T=10 项 RGB = 0x{black.Rgb:X6}，应为 0x000000");
            var normal = palette.GetEntry(2);
            Must(!normal.IsBlack && !normal.IsTransparent, "T=200 的正常色被误判为黑化/透明");
            Must(normal.Rgb != 0, "T=200 的正常色 RGB 不应为 0");
        });

        c.Item("K3 两个 ODS 分片（seq 0/1）按 object_id+seq 拼成一个对象", () =>
        {
            var sup = Sup(
                (90000, 0x16, Pcs(0, paletteUpdate: false, objectId: 0)),
                (90000, 0x15, OdsFirst(0, 0, 4, 2, new byte[] { 1, 2, 3, 4, 5 })),
                (90000, 0x15, OdsCont(0, 0, 1, new byte[] { 6, 7 }, last: true)),
                (90000, 0x80, noData));
            var sets = PgsReader.ReadDisplaySets(sup, out var warns);
            Must(sets.Count == 1, $"显示集数 {sets.Count} ≠ 1");
            var set = sets[0];
            Must(set.PcsSegmentIndex == 0, $"PcsSegmentIndex = {set.PcsSegmentIndex}，应为 0");
            Must(set.HasOds, "显示集没有标记 HasOds");
            Must(!set.IsPaletteUpdateOnly, "带 ODS 的显示集不应标记为纯调色板更新");
            Must(set.Objects.Count == 1, $"拼接出的对象数 {set.Objects.Count} ≠ 1");
            var obj = set.Objects[0];
            Must(obj.ObjectId == 0, $"对象 id {obj.ObjectId} ≠ 0");
            Must(obj.FragmentCount == 2, $"对象分片数 {obj.FragmentCount} ≠ 2");
            Must(obj.IsComplete, "对象未标记为完整");
            Must(obj.ImageData.Length == 7, $"对象数据长度 {obj.ImageData.Length} ≠ 7（5+2）");
            Must(BytesEqual(obj.ImageData, new byte[] { 1, 2, 3, 4, 5, 6, 7 }), "对象数据不是两片按 seq 顺序拼接");
            Must(warns.Count == 0, "完整分片对象不应产生警告：" + string.Join("；", warns));
        });

        c.Item("K4 只有 PCS+PDS（无 ODS）的调色板更新组：不报错并标记 PaletteUpdateOnly", () =>
        {
            var sup = Sup(
                (90000, 0x16, Pcs(0, paletteUpdate: true, objectId: 0)),
                (90000, 0x14, Pds(0, 1, (1, 100, 200, 50, 128))),
                (90000, 0x80, noData));
            var sets = PgsReader.ReadDisplaySets(sup, out var warns);
            Must(sets.Count == 1, $"显示集数 {sets.Count} ≠ 1");
            var set = sets[0];
            Must(set.IsPaletteUpdate, "PCS 的 palette_update_flag 没有解析出来");
            Must(set.IsPaletteUpdateOnly, "纯调色板更新组没有标记 PaletteUpdateOnly");
            Must(!set.HasOds, "该组不应有 ODS");
            Must(set.HasPaletteData, "该组应标记有 PDS");
            Must(warns.Count == 0, "纯调色板更新组不应因缺 ODS 报错：" + string.Join("；", warns));
        });

        c.Item("K5 淡入淡出：同 object 连续 3 个纯调色板 PCS 合并后只剩 1 个（保留最后一帧）", () =>
        {
            var sup = Sup(
                (1000, 0x16, Pcs(0, paletteUpdate: true, objectId: 0)),
                (1000, 0x14, Pds(0, 1, (1, 100, 200, 50, 40))),
                (1000, 0x80, noData),
                (2000, 0x16, Pcs(0, paletteUpdate: true, objectId: 0)),
                (2000, 0x14, Pds(0, 2, (1, 100, 200, 50, 120))),
                (2000, 0x80, noData),
                (3000, 0x16, Pcs(0, paletteUpdate: true, objectId: 0)),
                (3000, 0x14, Pds(0, 3, (1, 100, 200, 50, 220))),
                (3000, 0x80, noData));
            var sets = PgsReader.ReadDisplaySets(sup, out var warns);
            Must(sets.Count == 3, $"合并前显示集数 {sets.Count} ≠ 3");
            Must(warns.Count == 0, "淡入淡出显示集不应产生警告：" + string.Join("；", warns));

            var merged = PgsReader.MergeFadeDisplaySets(sets, out int removed);
            Must(removed == 2, $"合并移除数 {removed} ≠ 2");
            Must(merged.Count == 1, $"合并后显示集数 {merged.Count} ≠ 1");
            Must(merged[0].Pts == 3000, $"保留的显示集 PTS {merged[0].Pts} ≠ 3000（应保留最后一帧）");
            Must(merged[0].Palette!.Version == 3, $"保留的调色板版本 {merged[0].Palette!.Version} ≠ 3（应保留最后一帧调色板）");

            var mergedByReader = PgsReader.ReadDisplaySets(sup, out var warns2, mergeFadeDisplaySets: true);
            Must(mergedByReader.Count == 1, $"ReadDisplaySets(mergeFadeDisplaySets:true) 显示集数 {mergedByReader.Count} ≠ 1");
            Must(warns2.Any(w => w.Contains("已合并淡入淡出显示集")), "开启合并后应记录一条合并 warning");
        });

        c.Item("K6 len 字段越界：按实际可读字节截断并记 warning，不抛异常", () =>
        {
            var head = Sup(
                (90000, 0x16, Pcs(0, paletteUpdate: false)),
                (90000, 0x14, Pds(0, 0, (1, 100, 200, 50, 200))));
            var corrupt = new List<byte>(head);
            // 伪造最后一条 END 记录：声明 200 字节，但文件在此结束
            corrupt.AddRange(new byte[] { 0x50, 0x47, 0x00, 0x01, 0x5F, 0x90, 0x00, 0x01, 0x5F, 0x90, 0x80, 0x00, 0xC8 });

            var sets = PgsReader.ReadDisplaySets(corrupt.ToArray(), out var warns);
            Must(sets.Count == 1, $"显示集数 {sets.Count} ≠ 1");
            Must(warns.Any(w => w.Contains("按实际可读")), "缺少“按实际可读字节截断处理”的 warning：" + string.Join("；", warns));
            Must(warns.Any(w => w.Contains("缺少 END")), "截断后应记录“缺少 END”的 warning：" + string.Join("；", warns));
        });

        c.Item("K7 EpochStart 清空调色板：不继承上一个 epoch 的残留", () =>
        {
            var sup = Sup(
                (1000, 0x16, Pcs(0, paletteUpdate: false, state: PgsCompositionState.EpochStart)),
                (1000, 0x14, Pds(0, 0, (1, 100, 200, 50, 200))),
                (1000, 0x80, noData),
                (2000, 0x16, Pcs(0, paletteUpdate: false)),
                (2000, 0x80, noData),
                (3000, 0x16, Pcs(0, paletteUpdate: false, state: PgsCompositionState.EpochStart)),
                (3000, 0x80, noData));
            var sets = PgsReader.ReadDisplaySets(sup, out var warns);
            Must(sets.Count == 3, $"显示集数 {sets.Count} ≠ 3");
            Must(sets[0].IsEpochStart, "第一组没有识别为 EpochStart");
            Must(sets[0].Palette != null, "EpochStart 组自身的 PDS 没有解析出调色板");
            Must(sets[1].Palette != null, "同一 epoch 内后续显示集应继承调色板");
            Must(sets[2].Palette == null, "新 EpochStart 没有清空上一个 epoch 的调色板");
            Must(warns.Count == 0, "EpochStart 清空不应产生警告：" + string.Join("；", warns));
        });

        c.Item("K8 缺 last_in_seq 的 ODS 对象：丢弃并记 warning，不崩溃", () =>
        {
            var sup = Sup(
                (90000, 0x16, Pcs(0, paletteUpdate: false, objectId: 0)),
                (90000, 0x15, OdsFirst(0, 0, 4, 2, new byte[] { 1, 2, 3 }, last: false)),
                (90000, 0x80, noData));
            var sets = PgsReader.ReadDisplaySets(sup, out var warns);
            Must(sets.Count == 1, $"显示集数 {sets.Count} ≠ 1");
            Must(sets[0].Objects.Count == 0, $"不完整对象不应进入结果（实际 {sets[0].Objects.Count} 个）");
            Must(warns.Any(w => w.Contains("不完整")), "缺少对象不完整的 warning：" + string.Join("；", warns));
        });
    }

    // ================================================================ Q. UHD 字幕 HDR 调色板（SDR → BT.2020 + PQ）

    /// <summary>
    /// Q 组：SDR 调色板 → UHD（BT.2020 + PQ）调色板的数学与结构回归。
    /// 参考：SubtitleEdit BluRaySupPalette.cs 的 Rgb2YCbCrHdr / PqEncode（Apache-2.0）。
    /// </summary>
    private static void RunPgsHdr(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【Q】UHD 字幕 HDR 调色板：SDR(BT.709/601) YCbCr → BT.2020 + PQ（ST 2084），参考白 203 nits");

        // 与 RunPgsRules 相同的最小显示集构件（Q 组自包含，避免改动既有 K 组）
        static byte[] Pcs(int width, int height, int paletteId, bool paletteUpdate, int objectId = -1,
            PgsCompositionState state = PgsCompositionState.Normal)
        {
            var d = new byte[11 + (objectId >= 0 ? 8 : 0)];
            d[0] = (byte)(width >> 8); d[1] = (byte)width;
            d[2] = (byte)(height >> 8); d[3] = (byte)height;
            d[4] = 0x10;
            d[5] = 0x00; d[6] = 0x01;
            d[7] = (byte)state;
            d[8] = (byte)(paletteUpdate ? 0x80 : 0x00);
            d[9] = (byte)paletteId;
            d[10] = (byte)(objectId >= 0 ? 1 : 0);
            if (objectId >= 0) { d[11] = (byte)(objectId >> 8); d[12] = (byte)objectId; }
            return d;
        }

        static byte[] Pds(int paletteId, int version, params (byte Index, byte Y, byte Cr, byte Cb, byte T)[] entries)
        {
            var d = new byte[2 + entries.Length * 5];
            d[0] = (byte)paletteId;
            d[1] = (byte)version;
            for (int i = 0; i < entries.Length; i++)
            {
                int o = 2 + i * 5;
                d[o] = entries[i].Index;
                d[o + 1] = entries[i].Y;
                d[o + 2] = entries[i].Cr;
                d[o + 3] = entries[i].Cb;
                d[o + 4] = entries[i].T;
            }
            return d;
        }

        static byte[] Ods(int objectId, byte[] data)
        {
            var d = new byte[11 + data.Length];
            d[0] = (byte)(objectId >> 8); d[1] = (byte)objectId;
            d[2] = 0x00;
            d[3] = 0xC0;                              // first_in_seq + last_in_seq
            d[4] = (byte)(data.Length >> 16); d[5] = (byte)(data.Length >> 8); d[6] = (byte)data.Length;
            d[7] = 0x00; d[8] = 0x04;                 // 4×2
            d[9] = 0x00; d[10] = 0x02;
            Buffer.BlockCopy(data, 0, d, 11, data.Length);
            return d;
        }

        static byte[] Sup(params (long Pts, byte Type, byte[] Data)[] records)
        {
            var all = new List<byte>();
            foreach (var (pts, type, data) in records)
            {
                void Be32(long v)
                {
                    all.Add((byte)(v >> 24)); all.Add((byte)(v >> 16));
                    all.Add((byte)(v >> 8)); all.Add((byte)v);
                }
                all.Add(0x50); all.Add(0x47);
                Be32(pts); Be32(pts); all.Add(type);
                all.Add((byte)(data.Length >> 8)); all.Add((byte)data.Length);
                all.AddRange(data);
            }
            return all.ToArray();
        }

        // 取第 ordinal 个 PDS 的条目（Q3 直接核对透明项字节）
        static List<(byte Index, byte Y, byte Cr, byte Cb, byte T)> PdsEntries(byte[] sup, int ordinal)
        {
            var list = new List<(byte, byte, byte, byte, byte)>();
            int p = 0, seen = 0;
            while (p + 13 <= sup.Length)
            {
                byte type = sup[p + 10];
                int size = (sup[p + 11] << 8) | sup[p + 12];
                int data = p + 13;
                if (data + size > sup.Length) break;
                if (type == 0x14)
                {
                    if (seen++ != ordinal) { p = data + size; continue; }
                    int n = Math.Max(0, (size - 2) / 5);
                    for (int i = 0; i < n; i++)
                    {
                        int o = data + 2 + i * 5;
                        list.Add((sup[o], sup[o + 1], sup[o + 2], sup[o + 3], sup[o + 4]));
                    }
                    return list;
                }
                p = data + size;
            }
            return list;
        }

        // SE BluRaySupPalette.Rgb2YCbCr（BT.709）→ 给 Q2 造“原始 SDR 颜色”
        static (int Y, int Cb, int Cr) Rgb2Sdr(int r, int g, int b)
        {
            static int Rnd(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
            double y = 16 + (0.2126 * r + 0.7152 * g + 0.0722 * b) * 219.0 / 255.0;
            double cb = 128 + (-0.1146 * r - 0.3854 * g + 0.5000 * b) * 224.0 / 255.0;
            double cr = 128 + (0.5000 * r - 0.4542 * g - 0.0458 * b) * 224.0 / 255.0;
            return (Rnd(y), Rnd(cb), Rnd(cr));
        }

        var defaultOpt = new HdrPaletteOptions();

        c.Item("Q1 PQ 编码：白色（Y=235, CbCr=128）→ 203 nits 参考白，Y 应为 143（±1）", () =>
        {
            var (y, cr, cb) = PgsHdrPalette.ConvertYcbcr(235, 128, 128, useBt601: false, defaultOpt, out bool clamped);
            Must(!clamped, "默认参数下白色不应被限幅");
            Must(y == 143, $"白色（203 nits）转换后 Y={y}，应为 143（PQ(203 nits)=0.5807 → 16+0.5807×219=143.2）");

            int expected = (int)Math.Round(16 + PgsHdrPalette.PqEncode(203.0) * 219.0, MidpointRounding.AwayFromZero);
            Must(Math.Abs(y - expected) <= 1, $"输出 Y={y} 与公式预期 {expected} 相差超过 1");
            Must(cr == 128 && cb == 128, $"白色 Cb/Cr 应保持 128，实际 Cr={cr} Cb={cb}");

            // PQ 编码本身（ST 2084 逆 EOTF）：203 nits → 0.5807
            double pq = PgsHdrPalette.PqEncode(203.0);
            Must(Math.Abs(pq - 0.580689) < 0.001, $"PQ(203 nits)={pq:F6}，应约 0.580689");
            Must(PgsHdrPalette.PqEncode(10000.0) > 0.999 && PgsHdrPalette.PqEncode(0.0) < 0.001,
                "PQ 端点（0 / 10000 nits）不在 0..1 内");

            // BT.709 输出矩阵（--bt709）只换矩阵，不改变白点
            var bt709 = new HdrPaletteOptions { UseBt2020 = false };
            var (y2, _, _) = PgsHdrPalette.ConvertYcbcr(235, 128, 128, useBt601: false, bt709, out _);
            Must(Math.Abs(y2 - 143) <= 1, $"--bt709 模式白色 Y={y2}，应仍为 143±1");
        });

        c.Item("Q2 往返一致性：转换后反 PQ + 反矩阵 + 反 gamma 解回 SDR，与原始色差 < 5%", () =>
        {
            var colors = new (int R, int G, int B)[]
            {
                (255, 255, 255), (0, 0, 0), (128, 128, 128), (200, 40, 30), (30, 180, 60),
                (40, 70, 200), (180, 160, 60), (64, 128, 192), (220, 180, 150), (96, 32, 16),
            };

            double worst = 0;
            string worstText = "";
            foreach (var (r, g, b) in colors)
            {
                var (sy, scb, scr) = Rgb2Sdr(r, g, b);
                var (hy, hcr, hcb) = PgsHdrPalette.ConvertYcbcr(sy, scr, scb, useBt601: false, defaultOpt, out _);
                var (rr, gg, bb) = PgsHdrPalette.DecodeToSdr(hy, hcr, hcb, useBt601: false, defaultOpt);

                // ΔE 简化版：R'G'B'（0..1）三通道均方根差
                double dr = (rr - r) / 255.0, dg = (gg - g) / 255.0, db = (bb - b) / 255.0;
                double delta = Math.Sqrt((dr * dr + dg * dg + db * db) / 3.0);
                if (delta > worst) { worst = delta; worstText = $"({r},{g},{b}) → ({rr},{gg},{bb})，色差 {delta:P1}"; }
                Must(delta < 0.05,
                    $"颜色 ({r},{g},{b}) 往返后 ({rr},{gg},{bb})，ΔE={delta:P1} ≥ 5%（SDR YCbCr {sy},{scb},{scr} → HDR {hy},{hcr},{hcb}）");
            }
            c.Line($"   往返最差：{worstText}（阈值 5%）");

            // 纯黑必须回到 0（PQ 零点无漂移）
            var (by, bcr, bcb) = PgsHdrPalette.ConvertYcbcr(16, 128, 128, useBt601: false, defaultOpt, out _);
            var (br, bg, bb2) = PgsHdrPalette.DecodeToSdr(by, bcr, bcb, useBt601: false, defaultOpt);
            Must(by == 16 && br == 0 && bg == 0 && bb2 == 0,
                $"纯黑往返异常：HDR Y={by}，解回 RGB=({br},{bg},{bb2})");
        });

        c.Item("Q3 透明项不变：索引 0xFF / T<14 原样保留，只改非透明项的 Y/Cr/Cb", () =>
        {
            var eps = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var src = Sup(
                (90000, 0x16, Pcs(1920, 1080, 0, paletteUpdate: false, objectId: 0, state: PgsCompositionState.EpochStart)),
                (90000, 0x14, Pds(0, 0,
                    (0xFF, 250, 90, 60, 255),          // 必须恒透明，原样
                    (1, 235, 128, 128, 255),           // 正常白 → 转换
                    (2, 30, 200, 100, 13),             // T<14 → 原样
                    (3, 30, 200, 100, 0),              // T=0 → 原样
                    (4, 128, 128, 128, 14))),          // T=14 正常灰 → 转换
                (90000, 0x15, Ods(0, eps)),
                (90000, 0x80, Array.Empty<byte>()),
                (180000, 0x16, Pcs(1920, 1080, 0, paletteUpdate: true, objectId: 0)),
                (180000, 0x14, Pds(0, 1, (1, 180, 100, 50, 255))),   // 同一索引、不同颜色 → 各自转换
                (180000, 0x80, Array.Empty<byte>()));

            var srcPath = Path.Combine(tempDir, "Q_transparent_src.sup");
            var dstPath = Path.Combine(tempDir, "Q_transparent_dst.sup");
            File.WriteAllBytes(srcPath, src);
            var result = PgsHdrPalette.Convert(srcPath, dstPath, defaultOpt, null);
            var dst = File.ReadAllBytes(dstPath);

            Must(result.Entries == 6, $"调色板条目累计 {result.Entries} ≠ 6（PDS1 5 项 + PDS2 1 项）");
            Must(result.Converted == 3, $"转换项数 {result.Converted} ≠ 3（白 / T=14 灰 / PDS2 索引 1）");
            Must(result.Clamped == 0, $"默认参数不应限幅，实际 {result.Clamped} 项");

            var before0 = PdsEntries(src, 0);
            var after0 = PdsEntries(dst, 0);
            Must(before0.Count == 5 && after0.Count == 5, "PDS1 条目数被改动");
            Must(after0[0] == before0[0], $"索引 0xFF 透明项被改动：{before0[0]} → {after0[0]}");
            Must(after0[2] == before0[2], $"T=13 项被改动：{before0[2]} → {after0[2]}");
            Must(after0[3] == before0[3], $"T=0 项被改动：{before0[3]} → {after0[3]}");
            Must(after0[1].Y != before0[1].Y, "索引 1（白）没有转换（Y 未变化）");
            Must(after0[1].T == before0[1].T, "转换项的 T（alpha）被改动");
            Must(after0[4].Y != before0[4].Y, "T=14 项没有转换（Y 未变化）");

            var before1 = PdsEntries(src, 1);
            var after1 = PdsEntries(dst, 1);
            Must(after1.Count == 1 && after1[0].Y != before1[0].Y,
                "同一调色板索引在第二个 PDS 里的颜色没有各自转换");

            var diff = PgsHdrPalette.CompareStructure(src, dst);
            Must(diff.Ok, "结构被破坏：" + diff.Detail);
            Must(diff.PdsSegments == 2, $"PDS 段数 {diff.PdsSegments} ≠ 2");
            Must(diff.PaletteEntries == 6, $"结构对比条目数 {diff.PaletteEntries} ≠ 6");
            Must(diff.ChangedOtherBytes == 0, $"调色板颜色以外的字节变化了 {diff.ChangedOtherBytes} 个");
            Must(diff.ChangedEntries == 3, $"颜色变化条目 {diff.ChangedEntries} ≠ 3");
            Must(diff.SourceSegments == 7 && diff.OutputSegments == 7,
                $"段数 {diff.SourceSegments} → {diff.OutputSegments}，应保持不变（PCS/PDS/ODS/END + PCS/PDS/END = 7）");
        });

        c.Item("Q4 灰阶单调：输入 Y 递增 → 输出 Y 仍严格递增（暗部无反转/平台）", () =>
        {
            int prev = int.MinValue;
            var outs = new List<int>();
            for (int y = 16; y < 235; y += 11)
            {
                var (ny, ncr, ncb) = PgsHdrPalette.ConvertYcbcr(y, 128, 128, useBt601: false, defaultOpt, out _);
                Must(ncr == 128 && ncb == 128, $"灰阶 Y={y} 的 Cb/Cr 应保持 128，实际 Cr={ncr} Cb={ncb}");
                if (prev != int.MinValue)
                    Must(ny > prev, $"灰阶不单调：输入 Y={y} 输出 {ny} ≤ 前一项 {prev}");
                prev = ny;
                outs.Add(ny);
            }

            // 白点端点单独补上（235 不在 16+11k 序列里）
            var (wy, _, _) = PgsHdrPalette.ConvertYcbcr(235, 128, 128, useBt601: false, defaultOpt, out _);
            Must(wy > prev, $"灰阶端点不单调：Y=235 输出 {wy} ≤ 前一项 {prev}");
            outs.Add(wy);

            Must(outs.Count >= 20, $"灰阶采样数 {outs.Count} 过少");
            Must(outs[0] == 16, $"SDR 黑（Y=16）转换后应仍为 16，实际 {outs[0]}");
            Must(outs[^1] == 143, $"SDR 白（Y=235）转换后应为 143，实际 {outs[^1]}");
            c.Line($"   灰阶输出 Y：{string.Join(" ", outs)}");
        });

        c.Item("Q5 限幅：参考白 1200 / 峰值 1000 时，超出峰值的项被限幅并计数", () =>
        {
            var opt = new HdrPaletteOptions { ReferenceWhiteNits = 1200, PeakNits = 1000 };

            var (y, cr, cb) = PgsHdrPalette.ConvertYcbcr(235, 128, 128, useBt601: false, opt, out bool clamped);
            Must(clamped, "参考白 1200 nits > 峰值 1000 nits 时白色应被限幅");
            int expected = (int)Math.Round(16 + PgsHdrPalette.PqEncode(1000.0) * 219.0, MidpointRounding.AwayFromZero);
            Must(y == expected, $"限幅后白色 Y={y}，应为 PQ(1000 nits) 的 {expected}");
            Must(cr == 128 && cb == 128, "限幅不应改变中性色的 Cb/Cr");

            var src = Sup(
                (90000, 0x16, Pcs(1920, 1080, 0, paletteUpdate: false, state: PgsCompositionState.EpochStart)),
                (90000, 0x14, Pds(0, 0, (1, 235, 128, 128, 255), (2, 128, 128, 128, 255))),
                (90000, 0x80, Array.Empty<byte>()),
                (180000, 0x16, Pcs(1920, 1080, 0, paletteUpdate: false)),
                (180000, 0x14, Pds(0, 1, (1, 235, 128, 128, 255))),
                (180000, 0x80, Array.Empty<byte>()));
            var srcPath = Path.Combine(tempDir, "Q_clamp_src.sup");
            var dstPath = Path.Combine(tempDir, "Q_clamp_dst.sup");
            File.WriteAllBytes(srcPath, src);

            var r = PgsHdrPalette.Convert(srcPath, dstPath, opt, null);
            Must(r.Entries == 3 && r.Converted == 3, $"条目/转换数 {r.Entries}/{r.Converted} ≠ 3/3");
            Must(r.Clamped == 2, $"限幅项数 {r.Clamped} ≠ 2（两个 PDS 各一个白项）");
            Must(r.Warnings.Any(w => w.Contains("高于容器峰值")), "缺少“参考白高于峰值”的警告");

            // 同一份输入用默认参数：不应限幅
            var r2 = PgsHdrPalette.Convert(srcPath, Path.Combine(tempDir, "Q_clamp_dst2.sup"), defaultOpt, null);
            Must(r2.Clamped == 0, $"默认参数不应限幅，实际 {r2.Clamped} 项");
        });
    }

    /// <summary>逐字段核对一个双子流 PES：头 / 子流标记 / PTS / 载荷。</summary>
    private static void MustPesShape(byte[] pes, byte marker, long pts, byte[] payload, int index)
    {
        Must(pes.Length >= 17, $"PES#{index} 只有 {pes.Length} 字节");
        Must(pes[0] == 0x00 && pes[1] == 0x00 && pes[2] == 0x01, $"PES#{index} 缺起始码 00 00 01");
        Must(pes[3] == 0xFD, $"PES#{index} stream_id = 0x{pes[3]:X2}，零售盘真高清轨是 0xFD");
        int plen = (pes[4] << 8) | pes[5];
        int wantLen = 3 + 8 + payload.Length;
        Must(plen == wantLen, $"PES#{index} PES_packet_length = {plen}，应为 {wantLen}");
        Must(pes[6] == 0x80, $"PES#{index} flags1 = 0x{pes[6]:X2}，零售盘是 0x80");
        Must(pes[7] == 0x81, $"PES#{index} flags2 = 0x{pes[7]:X2}，零售盘是 0x81（仅 PTS + PES 扩展）");
        Must(pes[8] == 0x08, $"PES#{index} header_data_length = {pes[8]}，零售盘是 8");
        Must(pes[14] == 0x0F && pes[15] == 0x81 && pes[16] == marker,
             $"PES#{index} 子流标记 = {pes[14]:X2} {pes[15]:X2} {pes[16]:X2}，应为 0F 81 {marker:X2}");
        long got = ReadPesPts(pes);
        Must(got == pts, $"PES#{index} PTS = {got}，应为 {pts}");
        Must(pes.Length == 17 + payload.Length, $"PES#{index} 载荷长度 {pes.Length - 17} ≠ 帧长 {payload.Length}");
        for (int k = 0; k < payload.Length; k++)
            Must(pes[17 + k] == payload[k], $"PES#{index} 载荷第 {k} 字节 = {pes[17 + k]:X2} ≠ 源帧 {payload[k]:X2}");
    }

    /// <summary>合成 count 个 AC-3 帧（48 kHz / frmsizecod 0 = 128 字节；acmod 7 = 5.1）。</summary>
    private static byte[] BuildAc3Es(int count, int frameSize)
    {
        var es = new byte[count * frameSize];
        for (int i = 0; i < count; i++)
        {
            int o = i * frameSize;
            es[o] = 0x0B;
            es[o + 1] = 0x77;
            es[o + 4] = 0x00;            // fscod = 0（48 kHz）+ frmsizecod = 0（64 words = 128 字节）
            es[o + 5] = 0x40;            // bsid = 8（蓝光 AC-3）
            es[o + 6] = 0xE1;            // acmod = 7（3/2）+ lfeon = 1 → 6 声道（5.1）
            for (int k = 7; k < frameSize; k++) es[o + k] = (byte)(0x20 + ((k + i * 7) & 0x3F));
        }
        return es;
    }

    /// <summary>从 PES 头的前 5 字节 PTS 解出 90 kHz PTS（与 M2tsSplicer 的写入口径一致）。</summary>
    private static long ReadPesPts(byte[] pes)
        => ((long)((pes[9] >> 1) & 0x07) << 30)
         | ((long)pes[10] << 22)
         | ((long)((pes[11] >> 1) & 0x7F) << 15)
         | ((long)pes[12] << 7)
         | ((long)(pes[13] >> 1) & 0x7F);

    /// <summary>零售盘 5.1 TrueHD major sync 头（28 字节，取自参考盘 PID 0x1101 实测样本）。</summary>
    private static readonly byte[] TrueHdMajorSync51 =
    {
        0xF8, 0x72, 0x6F, 0xBA, 0x00, 0x17, 0xA0, 0x0F, 0xB7, 0x52, 0x00, 0x00, 0x00, 0x00,
        0x86, 0xBD, 0x20, 0x3C, 0x00, 0x20, 0x4A, 0xEF, 0xE3, 0x07, 0xE3, 0x00, 0x46, 0x97,
    };

    /// <summary>合成 count 帧 TrueHD 裸流：帧头 4 字节（12 位长度*2）+ 首帧 major sync + 填充。</summary>
    private static byte[] BuildTrueHdEs(int count, int frameSize)
    {
        var es = new byte[count * frameSize];
        for (int i = 0; i < count; i++)
        {
            int o = i * frameSize;
            int half = frameSize / 2;
            es[o] = (byte)(half >> 8);
            es[o + 1] = (byte)half;
            es[o + 2] = (byte)(0xA0 + i);            // 帧头第 3/4 字节：零售盘是递增计数器，这里只求结构合法
            es[o + 3] = 0xD8;
            int body = o + 4;
            if (i == 0)
            {
                Buffer.BlockCopy(TrueHdMajorSync51, 0, es, body, TrueHdMajorSync51.Length);
                body += TrueHdMajorSync51.Length;
            }
            for (int k = body; k < o + frameSize; k++)
                es[k] = (byte)(0x40 + ((k - body) & 0x3F));   // 帧数据（任意，但避免出现同步字）
        }
        return es;
    }

    /// <summary>合成“同步字直开”的剥离版裸流：每帧 = 28 字节 major sync + 帧数据，帧之间靠下一个同步字分隔。</summary>
    private static byte[] BuildTrueHdSyncWordStream(int count)
    {
        const int payload = 20;
        var es = new byte[count * (TrueHdMajorSync51.Length + payload)];
        for (int i = 0; i < count; i++)
        {
            int o = i * (TrueHdMajorSync51.Length + payload);
            Buffer.BlockCopy(TrueHdMajorSync51, 0, es, o, TrueHdMajorSync51.Length);
            for (int k = 0; k < payload; k++)
                es[o + TrueHdMajorSync51.Length + k] = (byte)(0x30 + k);   // 帧数据（不含同步字）
        }
        return es;
    }
    /// <summary>从合成裸流里按帧头长度切出每帧（供 PES 载荷逐字节比对）。</summary>
    private static List<byte[]> ReadTrueHdFrameBytes(byte[] es, int count, int frameSize)
    {
        var list = new List<byte[]>();
        int p = 0;
        for (int i = 0; i < count && p + 4 <= es.Length; i++)
        {
            int size = (((es[p] << 8) | es[p + 1]) & 0x0FFF) * 2;
            if (size <= 0 || p + size > es.Length) break;
            var f = new byte[size];
            Buffer.BlockCopy(es, p, f, 0, size);
            list.Add(f);
            p += size;
        }
        return list;
    }

    /// <summary>合成源 m2ts：PAT + PMT（PCR=videPid）+ 若干视频包，供注入测试用。</summary>
    private static byte[] BuildTrueHdSourceClip(ushort pmtPid, ushort videoPid, int videoPackets)
    {
        var packets = new List<(ushort Pid, bool Pusi, byte[] Payload)>();
        packets.Add((0x0000, true, BuildSyntheticPat(pmtPid)));
        packets.Add((pmtPid, true, SynthPmtSection(videoPid, new[] { (videoPid, (byte)0x24) })));

        // 视频包（合成 AU：AUD + 一小段任意数据，M2tsSplicer 只做搬运）
        for (int i = 0; i < videoPackets; i++)
        {
            var payload = new byte[TsPayloadMax];
            int p = 0;
            foreach (var part in new[] { HevcAud(), HevcIdr(), Repeat((byte)(0x11 + i), 40) })
            {
                if (p + part.Length > payload.Length) break;
                Buffer.BlockCopy(part, 0, payload, p, part.Length);
                p += part.Length;
            }
            packets.Add((videoPid, true, payload));
        }
        return BuildM2ts(packets);
    }

    /// <summary>
    /// P 组专用合成源：只有 PAT + PMT（无视频流——合成假 HEVC 会让 ffprobe 直接报错退出）+ 若干 null 包，
    /// 用来让 TrueHdVerify 里的 ffprobe 识别逻辑也能在纯合成数据上跑到。
    /// </summary>
    private static byte[] BuildTrueHdOnlySourceClip(ushort pmtPid, int nullPackets)
    {
        var packets = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0000, true, BuildSyntheticPat(pmtPid)),
            (pmtPid, true, SynthPmtSection(pmtPid, Array.Empty<(ushort Pid, byte Type)>())),
        };
        for (int i = 0; i < nullPackets; i++)
            packets.Add((0x1FFF, false, new byte[TsPayloadMax]));
        return BuildM2ts(packets);
    }

    /// <summary>合成 PAT（pointer_field + table + 一条 program → pmtPid），CRC 按 MPEG-2 多项式算对。</summary>
    private static byte[] BuildSyntheticPat(ushort pmtPid)
    {
        var pat = new List<byte> { 0x00 };
        pat.AddRange(new byte[] { 0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01 });
        pat.AddRange(new byte[] { (byte)(0xE0 | ((pmtPid >> 8) & 0x1F)), (byte)(pmtPid & 0xFF) });
        var patCrc = MpegCrc32(pat.GetRange(1, pat.Count - 1).ToArray());
        pat.Add((byte)(patCrc >> 24));
        pat.Add((byte)(patCrc >> 16));
        pat.Add((byte)(patCrc >> 8));
        pat.Add((byte)patCrc);
        return pat.ToArray();
    }

    /// <summary>合成 PMT 段（含 pointer_field 前缀），CRC 占 0（RewritePmt 会重算）。</summary>
    private static byte[] SynthPmtSection(ushort pcrPid, (ushort Pid, byte Type)[] streams)
    {
        // program_info：registration_descriptor "HDMV"（零售蓝光必备；ffmpeg 靠它把 stream_type 0x83 映射成 truehd）
        var progInfo = new byte[] { 0x05, 0x04, 0x48, 0x44, 0x4D, 0x56 };
        var body = new List<byte>
        {
            0x00, 0x01,                   // program_number
            0xC1, 0x00, 0x00,             // version / section_number / last_section_number
            (byte)(0xE0 | ((pcrPid >> 8) & 0x1F)), (byte)(pcrPid & 0xFF),
            (byte)(0xF0 | ((progInfo.Length >> 8) & 0x0F)), (byte)(progInfo.Length & 0xFF),
        };
        body.AddRange(progInfo);
        foreach (var (pid, type) in streams)
        {
            body.Add(type);
            body.Add((byte)(0xE0 | ((pid >> 8) & 0x1F)));
            body.Add((byte)(pid & 0xFF));
            body.Add(0xF0); body.Add(0x00);
        }
        int secLen = body.Count + 4;
        var sec = new List<byte> { 0x00, 0x02, (byte)(0xB0 | ((secLen >> 8) & 0x0F)), (byte)(secLen & 0xFF) };
        sec.AddRange(body);
        var secCrc = MpegCrc32(sec.GetRange(1, sec.Count - 1).ToArray());   // 从 table_id 起算（不含 pointer_field）
        sec.Add((byte)(secCrc >> 24));
        sec.Add((byte)(secCrc >> 16));
        sec.Add((byte)(secCrc >> 8));
        sec.Add((byte)secCrc);
        return sec.ToArray();
    }

    /// <summary>MPEG-2 PSI CRC32（poly 0x04C11DB7，初值 0xFFFFFFFF，MSB 优先，无最终异或）。</summary>
    private static uint MpegCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    /// <summary>从 m2ts 里按 PID 重建 PES（按 PUSI 分段，跳过 adaptation field）。</summary>
    private static List<byte[]> CollectPes(byte[] m2ts, ushort pid)
    {
        var list = new List<byte[]>();
        byte[]? cur = null;
        for (int o = 0; o + RecordSize <= m2ts.Length; o += RecordSize)
        {
            if (m2ts[o + 4] != 0x47) continue;
            int p = ((m2ts[o + 5] & 0x1F) << 8) | m2ts[o + 6];
            if (p != pid) continue;
            bool pusi = (m2ts[o + 5] & 0x40) != 0;
            int afc = (m2ts[o + 7] >> 4) & 0x03;
            int start;
            if (afc == 3) start = o + 9 + m2ts[o + 8];
            else if (afc == 1) start = o + 8;
            else continue;
            int n = o + RecordSize - start;
            if (n <= 0) continue;
            if (pusi)
            {
                if (cur != null) list.Add(cur);
                cur = new byte[n];
                Buffer.BlockCopy(m2ts, start, cur, 0, n);
            }
            else if (cur != null)
            {
                var bigger = new byte[cur.Length + n];
                Buffer.BlockCopy(cur, 0, bigger, 0, cur.Length);
                Buffer.BlockCopy(m2ts, start, bigger, cur.Length, n);
                cur = bigger;
            }
        }
        if (cur != null) list.Add(cur);
        return list;
    }

    /// <summary>取出 m2ts 里 PMT（table_id 0x02）的段字节（不含 pointer_field）。</summary>
    private static byte[]? FindPmtSection(byte[] m2ts, ushort pmtPid)
    {
        for (int o = 0; o + RecordSize <= m2ts.Length; o += RecordSize)
        {
            if (m2ts[o + 4] != 0x47) continue;
            int p = ((m2ts[o + 5] & 0x1F) << 8) | m2ts[o + 6];
            if (p != pmtPid || (m2ts[o + 5] & 0x40) == 0) continue;
            int afc = (m2ts[o + 7] >> 4) & 0x03;
            int start;
            if (afc == 3) start = o + 9 + m2ts[o + 8];
            else if (afc == 1) start = o + 8;
            else continue;
            int ptr = m2ts[start];
            int sec = start + 1 + ptr;
            if (sec + 3 > o + RecordSize || m2ts[sec] != 0x02) continue;
            int secLen = ((m2ts[sec + 1] & 0x0F) << 8) | m2ts[sec + 2];
            var buf = new byte[3 + secLen];
            Buffer.BlockCopy(m2ts, sec, buf, 0, Math.Min(buf.Length, o + RecordSize - sec));
            return buf;
        }
        return null;
    }

    // ================================================================ 素材定位

    /// <summary>精确路径不存在时，在 I:\ 与 I:\BDTest 下按目录名关键字兜底查找 BDMV 目录。</summary>
    private static string? ResolveBdmv(string exact, params string[] nameKeys)
    {
        if (Directory.Exists(exact)) return exact;
        foreach (var root in new[] { @"I:\", @"I:\BDTest" })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (!nameKeys.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;
                    foreach (var rel in new[] { "BDMV", @"UHDBDROM\BDMV" })
                    {
                        var cand = Path.Combine(dir, rel);
                        if (Directory.Exists(cand)) return cand;
                    }
                }
            }
            catch { /* 盘不可读：按素材缺失处理 */ }
        }
        return null;
    }

    // ================================================================ 合成 TS 流

    /// <summary>把若干 (PID, PUSI, 负载≤184 字节) 记录成 192 字节 m2ts 文件内容（布局与 M2tsSplicer 一致）。</summary>
    private static byte[] BuildM2ts(IEnumerable<(ushort Pid, bool Pusi, byte[] Payload)> packets)
    {
        var list = packets.ToList();
        var bytes = new byte[list.Count * RecordSize];
        uint ats = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var (pid, pusi, payload) = list[i];
            if (payload.Length > TsPayloadMax)
                throw new InvalidDataException($"合成 TS 负载 {payload.Length} 字节，超过 184");

            int o = i * RecordSize;
            ats += 300;                                   // 4 字节 ATS：与真实 m2ts 一样递增（EpScan 不解析）
            bytes[o] = (byte)(ats >> 24);
            bytes[o + 1] = (byte)(ats >> 16);
            bytes[o + 2] = (byte)(ats >> 8);
            bytes[o + 3] = (byte)ats;
            bytes[o + 4] = 0x47;                          // 同步字节
            bytes[o + 5] = (byte)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            bytes[o + 6] = (byte)(pid & 0xFF);
            bytes[o + 7] = (byte)(0x10 | (i & 0x0F));     // afc=1（仅负载），CC 递增
            for (int k = 0; k < TsPayloadMax; k++)
                bytes[o + 8 + k] = k < payload.Length ? payload[k] : (byte)0xFF;   // 0xFF 填充不会被误判成起始码
        }
        return bytes;
    }

    /// <summary>14 字节 PES 头（含 PTS）：start code + stream_id + 长度 + PTS 标志 + 5 字节 PTS。</summary>
    private static byte[] PesHeader(long pts, int esLength)
    {
        var h = new byte[14];
        h[0] = 0x00; h[1] = 0x00; h[2] = 0x01; h[3] = 0xE0;
        int len = esLength + 8;
        if (len > 0xFFFF) len = 0;
        h[4] = (byte)(len >> 8);
        h[5] = (byte)len;
        h[6] = 0x80;      // marker '10'
        h[7] = 0x80;      // PTS only
        h[8] = 0x05;      // PES_header_data_length
        WritePts(h, 9, pts);
        return h;
    }

    /// <summary>按 33 位 PTS 编码写入 5 字节（与 M2tsSplicer 的 WritePts 一致）。</summary>
    private static void WritePts(byte[] b, int o, long pts)
    {
        b[o] = (byte)((0x02 << 4) | (((pts >> 30) & 0x07) << 1) | 0x01);
        b[o + 1] = (byte)((pts >> 22) & 0xFF);
        b[o + 2] = (byte)((((pts >> 15) & 0x7F) << 1) | 0x01);
        b[o + 3] = (byte)((pts >> 7) & 0xFF);
        b[o + 4] = (byte)(((pts & 0x7F) << 1) | 0x01);
    }

    // H.264：AUD / SPS / IDR / 非 IDR 切片（最短合法 NAL 头序列）
    private static byte[] H264Aud() => new byte[] { 0x00, 0x00, 0x01, 0x09, 0xF0 };
    private static byte[] H264Sps() => new byte[] { 0x00, 0x00, 0x01, 0x67, 0x64, 0x00, 0x1F };
    private static byte[] H264Idr() => new byte[] { 0x00, 0x00, 0x01, 0x65, 0x88, 0x84 };
    private static byte[] H264NonIdr() => new byte[] { 0x00, 0x00, 0x01, 0x41, 0x9A, 0x02 };

    // HEVC：AUD（nal type 35）/ IDR_W_RADL（nal type 19 = IRAP）
    private static byte[] HevcAud() => new byte[] { 0x00, 0x00, 0x01, 0x46, 0x01 };
    private static byte[] HevcIdr() => new byte[] { 0x00, 0x00, 0x01, 0x26, 0x01 };

    private static byte[] Concat(params byte[][] parts)
    {
        int total = parts.Sum(p => p.Length);
        var result = new byte[total];
        int o = 0;
        foreach (var p in parts)
        {
            Buffer.BlockCopy(p, 0, result, o, p.Length);
            o += p.Length;
        }
        return result;
    }

    private static byte[] Repeat(byte value, int count)
    {
        if (count < 0) count = 0;
        var a = new byte[count];
        Array.Fill(a, value);
        return a;
    }

    // ================================================================ MPLS / CLPI 只读解析

    private sealed class MplsLayout
    {
        public byte[] Bytes = Array.Empty<byte>();
        public int ListPos, MarkPos, ExtPos, SecLen, SecBodyEnd;
        public int PiStart, PiLen, PiEnd;
        public int Stn, StnLen, StnEnd;
        public int PgStart, PgEnd;
        public int[] Counts = new int[8];
        public byte[] Video = Array.Empty<byte>();
        public byte[] Audio = Array.Empty<byte>();
        public byte[] Pg = Array.Empty<byte>();
        public byte[] Tail = Array.Empty<byte>();   // PG 组末尾 → STN 末尾（菜单/次音轨/次视频/DV）
    }

    /// <summary>只读解析第一个 PlayItem 的 STN 布局，供追加前后的逐字节对比。</summary>
    private static MplsLayout ParseMplsLayout(byte[] b)
    {
        if (b.Length < 60 || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是 MPLS 文件（缺少 MPLS 标记）");

        var L = new MplsLayout
        {
            Bytes = b,
            ListPos = BE32(b, 8),
            MarkPos = BE32(b, 12),
            ExtPos = BE32(b, 16),
        };
        if (L.ListPos <= 0 || L.ListPos + 10 > b.Length)
            throw new InvalidDataException($"PlayList 偏移异常（{L.ListPos}）");
        L.SecLen = BE32(b, L.ListPos);
        L.SecBodyEnd = L.ListPos + 4 + L.SecLen;
        int nPi = BE16(b, L.ListPos + 6);
        if (nPi < 1) throw new InvalidDataException("MPLS 没有 PlayItem");

        L.PiStart = L.ListPos + 10;
        L.PiLen = BE16(b, L.PiStart);
        L.PiEnd = L.PiStart + 2 + L.PiLen;
        L.Stn = L.PiStart + 34;
        L.StnLen = BE16(b, L.Stn);
        L.StnEnd = L.Stn + 2 + L.StnLen;
        if (L.PiEnd > b.Length || L.StnEnd > L.PiEnd || L.Stn + 16 > b.Length)
            throw new InvalidDataException($"STN 结构越界（piEnd={L.PiEnd}, stnEnd={L.StnEnd}, len={b.Length}）");

        for (int i = 0; i < 8; i++) L.Counts[i] = b[L.Stn + 4 + i];

        int records = L.Stn + 16;
        int videoEnd = records + 16 * L.Counts[0];
        int audioEnd = videoEnd + 16 * L.Counts[1];
        L.PgStart = audioEnd;
        L.PgEnd = audioEnd + 16 * (L.Counts[2] + L.Counts[6]);   // PG 组（含 PIP 字幕）
        if (videoEnd > L.StnEnd || audioEnd > L.StnEnd || L.PgEnd > L.StnEnd)
            throw new InvalidDataException($"STN 记录区越界（v/a/pg={videoEnd}/{audioEnd}/{L.PgEnd}, stnEnd={L.StnEnd}）");

        L.Video = Slice(b, records, videoEnd);
        L.Audio = Slice(b, videoEnd, audioEnd);
        L.Pg = Slice(b, L.PgStart, L.PgEnd);
        L.Tail = Slice(b, L.PgEnd, L.StnEnd);
        return L;
    }

    private sealed class ClpiLayout
    {
        public byte[] Bytes = Array.Empty<byte>();
        public int ProgAddr, CpiAddr, MarkAddr, ExtAddr;
        public int ProgLen, NumProg, NumStreams, NumGroups, ProgEnd;
        public List<byte[]> Streams = new();
    }

    /// <summary>只读解析 CLPI 的 ProgramInfo（单 program，流记录每条 24 字节）。</summary>
    private static ClpiLayout ParseClpiLayout(byte[] b)
    {
        if (b.Length < 60 || Encoding.ASCII.GetString(b, 0, 4) != "HDMV")
            throw new InvalidDataException("不是 CLPI 文件（缺少 HDMV 标记）");

        var L = new ClpiLayout
        {
            Bytes = b,
            ProgAddr = BE32(b, 12),
            CpiAddr = BE32(b, 16),
            MarkAddr = BE32(b, 20),
            ExtAddr = BE32(b, 24),
        };
        if (L.ProgAddr <= 0 || L.ProgAddr + 14 > b.Length)
            throw new InvalidDataException($"ProgramInfo 偏移异常（{L.ProgAddr}）");

        L.ProgLen = BE32(b, L.ProgAddr);
        L.NumProg = b[L.ProgAddr + 5];
        L.NumStreams = b[L.ProgAddr + 12];
        L.NumGroups = b[L.ProgAddr + 13];
        L.ProgEnd = L.ProgAddr + 4 + L.ProgLen;

        int p = L.ProgAddr + 14;
        for (int i = 0; i < L.NumStreams; i++)
        {
            if (p + 24 > b.Length)
                throw new InvalidDataException($"ProgramInfo 流记录越界（#{i + 1}，偏移 {p}）");
            L.Streams.Add(Slice(b, p, p + 24));
            p += 24;
        }
        return L;
    }

    private static List<ushort> RecordPids(byte[] records16)
    {
        var pids = new List<ushort>();
        for (int o = 0; o + 16 <= records16.Length; o += 16)
            pids.Add((ushort)BE16(records16, o + 2));
        return pids;
    }

    // ================================================================ 假素材

    /// <summary>1000 × 192 字节的假 m2ts（只关心包数，内容只需同步字节对）。</summary>
    private static void WriteFakeClip(string path, int packets)
    {
        var bytes = new byte[packets * RecordSize];
        for (int i = 0; i < packets; i++) bytes[i * RecordSize + 4] = 0x47;
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>假 CLPI：只把偏移 56 的 32 位大端 num_source_packets 写成 declared。</summary>
    private static void WriteFakeClpi(string path, uint declared)
    {
        var b = new byte[64];
        b[56] = (byte)(declared >> 24);
        b[57] = (byte)(declared >> 16);
        b[58] = (byte)(declared >> 8);
        b[59] = (byte)declared;
        File.WriteAllBytes(path, b);
    }

    // ================================================================ J. 在线更新（不联网）

    /// <summary>
    /// 在线更新的纯逻辑回归：版本号解析 / 比较、GitHub releases/latest JSON 解析与资产选择、
    /// releases.atom 解析与资产名推导、失败分类、结果缓存（有效期 / 正文编码 / 年龄文本）、
    /// sha256 digest 校验、更新 zip 载荷校验、旧文件保留规则与参数解析。全程不联网、不碰安装目录。
    /// </summary>
    private static void RunUpdate(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【J】在线更新：版本比较 / API+Atom 解析 / 失败分类 / 缓存 / zip+sha256 校验（合成数据，不联网）");

        c.Item("J1 版本号解析与比较（v 前缀 / 预发布后缀 / 多段 / 非法输入）", () =>
        {
            Must(UpdateChecker.TryNormalizeVersion("v0.4.2") == "0.4.2", "v0.4.2 应规范为 0.4.2");
            Must(UpdateChecker.TryNormalizeVersion("V0.4.10") == "0.4.10", "V0.4.10 应规范为 0.4.10");
            Must(UpdateChecker.TryNormalizeVersion("v0.5.0-beta.2") == "0.5.0", "预发布后缀应忽略");
            Must(UpdateChecker.TryNormalizeVersion("0.5") == "0.5.0", "两段版本应补 0");
            Must(UpdateChecker.TryNormalizeVersion("0.5.0.7") == "0.5.0", "第四段 revision 应忽略");
            Must(UpdateChecker.TryNormalizeVersion("v1") == "1.0.0", "单段版本应补 0");
            Must(UpdateChecker.TryNormalizeVersion("abc") == null, "非法版本应返回 null");
            Must(UpdateChecker.TryNormalizeVersion("v0.4.x") == null, "非数字段应返回 null");
            Must(UpdateChecker.TryNormalizeVersion("") == null, "空串应返回 null");

            Must(UpdateChecker.CompareVersions("0.4.2", "v0.4.10") < 0, "0.4.2 应小于 0.4.10（按数值而非字符串）");
            Must(UpdateChecker.CompareVersions("0.4.2", "0.4.2") == 0, "同版本应相等");
            Must(UpdateChecker.CompareVersions("v0.5.0", "0.4.99") > 0, "0.5.0 应大于 0.4.99");
            Must(UpdateChecker.CompareVersions("x", "0.4.2") == null, "非法版本比较应返回 null");
            Must(UpdateChecker.IsNewer("0.4.2", "v0.4.3"), "0.4.2 → v0.4.3 应判定为有更新");
            Must(!UpdateChecker.IsNewer("0.4.2", "v0.4.2"), "同版本不应判定为有更新");
            Must(!UpdateChecker.IsNewer("0.4.2", "v0.4.1"), "旧版本不应判定为有更新");
            Must(!UpdateChecker.IsNewer("0.4.2", null), "拿不到最新版本时不应误报有更新");
            Must(UpdateChecker.TryNormalizeVersion(UpdateChecker.CurrentVersion) != null,
                "程序集版本应能解析：" + UpdateChecker.CurrentVersion);
        });

        c.Item("J2 GitHub releases/latest JSON 解析 + 选 win-x64 zip 资产", () =>
        {
            var digest = "sha256:" + new string('a', 64);
            var json = """
            {
              "tag_name": "v0.4.3",
              "name": "v0.4.3",
              "body": "## v0.4.3\n\n- 自动更新\n- 其它修复",
              "published_at": "2026-11-28T12:00:00Z",
              "assets": [
                { "name": "BDTool-v0.4.3-sha256.txt", "browser_download_url": "https://example.invalid/checksum.txt", "size": 64, "digest": null },
                { "name": "BDTool-v0.4.3-win-x64.zip", "browser_download_url": "https://example.invalid/BDTool-v0.4.3-win-x64.zip", "size": 123456789, "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }
              ]
            }
            """;
            var rel = UpdateChecker.ParseLatestJson(json);
            Must(rel != null, "合法 JSON 应解析成功");
            Must(rel!.TagName == "v0.4.3", "tag_name 应解析为 v0.4.3");
            Must(rel.Body.Contains("自动更新"), "body 应保留发布说明");
            Must(rel.Assets.Count == 2, $"应解析出 2 个资产，实际 {rel.Assets.Count}");
            var asset = UpdateChecker.PickAsset(rel.Assets);
            Must(asset != null, "应选中 win-x64 zip 资产");
            Must(asset!.Name == "BDTool-v0.4.3-win-x64.zip", $"选中的资产名不对：{asset.Name}");
            Must(asset.Size == 123456789, $"资产大小不对：{asset.Size}");
            Must(asset.Digest == digest, "资产 digest 应原样保留");
            Must(UpdateChecker.IsNewer("0.4.2", rel.TagName), "0.4.2 → v0.4.3 应判定为有更新");
            Must(UpdateChecker.FirstLines(rel.Body, 20).Split('\n').Length <= 20, "FirstLines 最多 20 行");

            // 只有 arm64 / 只有校验文件的 Release：没有可安装资产
            var arm = UpdateChecker.ParseLatestJson(
                """{"tag_name":"v0.5.0","assets":[{"name":"BDTool-v0.5.0-win-arm64.zip","browser_download_url":"https://example.invalid/a.zip","size":1}]}""");
            Must(arm != null && UpdateChecker.PickAsset(arm!.Assets) == null, "只有 arm64 资产时应返回 null");
            var broken = UpdateChecker.ParseLatestJson("{not json");
            Must(broken == null, "非法 JSON 应返回 null");
            Must(UpdateChecker.PickAsset(Array.Empty<UpdateAsset>()) == null, "空资产列表应返回 null");
            var oneZip = UpdateChecker.ParseLatestJson(
                """{"tag_name":"v0.5.0","assets":[{"name":"BDTool-v0.5.0.zip","browser_download_url":"https://example.invalid/a.zip"}]}""");
            Must(oneZip != null && UpdateChecker.PickAsset(oneZip!.Assets) == null,
                "只有不带 win-x64 的 zip 时应返回 null（不装错架构）");
        });

        c.Item("J3 sha256 digest 校验（sha256:hex；篡改 / 非 sha256 / 无 digest）", () =>
        {
            var path = Path.Combine(tempDir, "J3_digest.txt");
            // "abc" 的 SHA-256 是固定已知值，避免“自己算自己”的假测试
            File.WriteAllText(path, "abc", new UTF8Encoding(false));
            const string abcHash = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
            Must(UpdateChecker.VerifyDigest(path, abcHash), "正确 sha256 应校验通过");
            Must(UpdateChecker.VerifyDigest(path, abcHash["sha256:".Length..]), "裸 hex 也应接受");
            Must(!UpdateChecker.VerifyDigest(path, "sha256:" + new string('0', 64)), "错误 sha256 应校验失败");
            Must(!UpdateChecker.VerifyDigest(path, "md5:ba7816bf8f01cfea414140de5dae2223"), "非 sha256 算法应返回 false");
            Must(!UpdateChecker.VerifyDigest(path, "sha256:xyz"), "长度非法的 digest 应返回 false");
            Must(!UpdateChecker.VerifyDigest(Path.Combine(tempDir, "J3_missing.txt"), abcHash), "文件不存在应返回 false");
            Must(UpdateChecker.VerifyDigest(path, null), "没有 digest（null）时应跳过校验返回 true");
            File.AppendAllText(path, "tampered");
            Must(!UpdateChecker.VerifyDigest(path, abcHash), "文件被篡改后应校验失败");
        });

        c.Item("J4 更新 zip 载荷校验（合格 / 非 zip / 缺 BDTool.exe）", () =>
        {
            var good = Path.Combine(tempDir, "J4_good.zip");
            MakeZip(good,
                ("BDTool.exe", new byte[] { 0x4D, 0x5A, 0x00, 0x00 }),
                ("README.md", Encoding.UTF8.GetBytes("# BDTool new")));
            var info = SelfUpdater.ValidatePayload(good);
            Must(info.EntryCount == 2, $"条目数应为 2，实际 {info.EntryCount}");
            Must(info.TotalBytes == 4 + Encoding.UTF8.GetByteCount("# BDTool new"),
                $"解压后字节数不对：{info.TotalBytes}");
            Must(info.BDToolEntry.EndsWith("BDTool.exe", StringComparison.OrdinalIgnoreCase),
                $"BDTool.exe 条目路径不对：{info.BDToolEntry}");

            var notZip = Path.Combine(tempDir, "J4_notzip.zip");
            File.WriteAllText(notZip, "this is not a zip file");
            bool corruptRejected = false;
            try { SelfUpdater.ValidatePayload(notZip); }
            catch (InvalidDataException) { corruptRejected = true; }
            Must(corruptRejected, "损坏的 zip 应在解压前被拒绝");

            var noExe = Path.Combine(tempDir, "J4_noexe.zip");
            MakeZip(noExe, ("README.md", Encoding.UTF8.GetBytes("only readme")));
            bool noExeRejected = false;
            try { SelfUpdater.ValidatePayload(noExe); }
            catch (InvalidDataException ex) { noExeRejected = ex.Message.Contains("BDTool.exe", StringComparison.OrdinalIgnoreCase); }
            Must(noExeRejected, "缺少 BDTool.exe 的 zip 应被拒绝并给出原因");

            bool missingRejected = false;
            try { SelfUpdater.ValidatePayload(Path.Combine(tempDir, "J4_missing.zip")); }
            catch (FileNotFoundException) { missingRejected = true; }
            Must(missingRejected, "不存在的 zip 应报 FileNotFoundException");
        });

        c.Item("J5 旧文件保留规则 + --apply-update 参数解析", () =>
        {
            Must(SelfUpdater.IsPreservedUserFile("settings.txt"), "settings.txt 是用户数据");
            Must(SelfUpdater.IsPreservedUserFile("run_20261128_120000.log"), "run_*.log 是用户数据");
            Must(SelfUpdater.IsPreservedUserFile("update.log"), "update.log 自身要被保留（追加日志）");
            Must(SelfUpdater.IsPreservedUserFile("BDTool.log"), "BDTool.log 是用户数据");
            Must(!SelfUpdater.IsPreservedUserFile("BDTool.exe"), "BDTool.exe 不是用户数据");
            Must(!SelfUpdater.IsPreservedUserFile("README.md"), "README.md 不是用户数据");
            Must(SelfUpdater.IsInternalName(".update_tmp"), ".update_tmp 是更新器内部目录");
            Must(SelfUpdater.IsInternalName(".update_backup"), ".update_backup 是更新器内部目录");
            Must(!SelfUpdater.IsInternalName("BDTool.exe"), "BDTool.exe 不是内部文件");

            var p1 = SelfUpdater.ParseApplyArgs(new[] { "--apply-update", "a.zip", @"C:\t", "--wait-pid", "123" });
            Must(p1 != null && p1.Value.Zip == "a.zip" && p1.Value.Target == @"C:\t" && p1.Value.WaitPid == 123,
                "--apply-update 完整参数应解析成功");
            var p2 = SelfUpdater.ParseApplyArgs(new[] { "--apply-update", "a.zip", @"C:\t" });
            Must(p2 != null && p2.Value.WaitPid == null, "省略 --wait-pid 应解析成功");
            Must(SelfUpdater.ParseApplyArgs(new[] { "--apply-update", "a.zip" }) == null, "缺少目标目录应判参数错误");
            Must(SelfUpdater.ParseApplyArgs(new[] { "--apply-update", "a.zip", @"C:\t", "--wait-pid", "x" }) == null,
                "非法 --wait-pid 应判参数错误");
            Must(SelfUpdater.ParseApplyArgs(new[] { "--apply-update", "a.zip", @"C:\t", "--other", "1" }) == null,
                "未知参数应判参数错误");
        });

        c.Item("J6 releases.atom 解析 + 资产名推导（Atom 免限流兜底）", () =>
        {
            var xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom" xml:lang="en-US">
              <title>Release notes from BDTool</title>
              <entry>
                <id>tag:github.com,2008:Repository/1475365563/v0.5.0</id>
                <updated>2026-11-28T14:41:22Z</updated>
                <link rel="alternate" type="text/html" href="https://github.com/694185819/BDTool/releases/tag/v0.5.0"/>
                <title>v0.5.0</title>
                <content type="html">&lt;h2&gt;v0.5.0&lt;/h2&gt;&lt;p&gt;新增&lt;strong&gt;在线更新&lt;/strong&gt;&lt;/p&gt;&lt;ul&gt;&lt;li&gt;Atom 兜底&lt;/li&gt;&lt;/ul&gt;</content>
              </entry>
              <entry>
                <id>tag:github.com,2008:Repository/1475365563/v0.4.3</id>
                <updated>2026-11-20T10:00:00Z</updated>
                <link rel="alternate" type="text/html" href="https://github.com/694185819/BDTool/releases/tag/v0.4.3"/>
                <title>v0.4.3</title>
                <content type="html">old</content>
              </entry>
            </feed>
            """;
            var rel = UpdateChecker.ParseAtom(xml);
            Must(rel != null, "合法 releases.atom 应解析成功");
            Must(rel!.TagName == "v0.5.0", $"应取最新 entry 的 tag（v0.5.0），实际 {rel.TagName}");
            Must(rel.Body.Contains("在线更新"), $"HTML 说明应转成纯文本，实际：{rel.Body}");
            Must(!rel.Body.Contains("<h2>", StringComparison.Ordinal), "正文不应残留 HTML 标签");
            Must(!rel.Body.Contains("&lt;", StringComparison.Ordinal), "正文不应残留 XML 实体");
            Must(rel.PublishedAt == "2026-11-28T14:41:22Z", $"updated 时间不对：{rel.PublishedAt}");

            var asset = UpdateChecker.DeriveAsset(rel.TagName);
            Must(asset.Name == "BDTool-v0.5.0-win-x64.zip", $"资产名推导不对：{asset.Name}");
            Must(asset.DownloadUrl == "https://github.com/694185819/BDTool/releases/download/v0.5.0/BDTool-v0.5.0-win-x64.zip",
                $"资产下载地址推导不对：{asset.DownloadUrl}");
            Must(asset.Digest == null && asset.Size == 0, "Atom 推导的资产应没有 digest / size（跳过 sha256，但校验长度与 zip 结构）");
            Must(UpdateChecker.IsNewer("0.4.2", rel.TagName), "0.4.2 → Atom v0.5.0 应判定为有更新");

            // tag 以 <link rel="alternate"> 的 /releases/tag/<tag> 为准（title 不规范也能纠正）
            var linkOnly = UpdateChecker.ParseAtom(
                """<feed xmlns="http://www.w3.org/2005/Atom"><entry><title>Release 0.6</title><link rel="alternate" href="https://github.com/694185819/BDTool/releases/tag/v0.6.0"/></entry></feed>""");
            Must(linkOnly != null && linkOnly!.TagName == "v0.6.0", $"应从 link href 取 tag，实际 {linkOnly?.TagName}");
            Must(UpdateChecker.TryGetTagFromReleaseUrl("https://github.com/x/y/releases/tag/v1.2.3?foo=1") == "v1.2.3",
                "release URL 带查询串也应取出 tag");
            Must(UpdateChecker.TryGetTagFromReleaseUrl("https://github.com/x/y/releases") == null,
                "不是 release 页面的 URL 应返回 null");
            Must(UpdateChecker.ParseAtom("<html><body>404</body></html>") == null, "非 Atom XML 应返回 null");
            Must(UpdateChecker.ParseAtom("""<feed xmlns="http://www.w3.org/2005/Atom"></feed>""") == null,
                "没有 entry 的 feed 应返回 null");
            Must(UpdateChecker.ParseAtom("") == null, "空串应返回 null");
            Must(UpdateChecker.ParseAtom("{not xml") == null, "坏 XML 应返回 null");
        });

        c.Item("J7 失败分类 / 缓存有效期 + 正文编码（纯逻辑，不联网）", () =>
        {
            // 三类失败必须能区分（GUI / 命令行据此给不同提示）
            Must(UpdateChecker.ClassifyHttpFailure(403, "API rate limit exceeded") == UpdateErrorKind.RateLimited,
                "403 应判为限流");
            Must(UpdateChecker.ClassifyHttpFailure(429, "") == UpdateErrorKind.RateLimited, "429 应判为限流");
            Must(UpdateChecker.ClassifyHttpFailure(404, "Not Found") == UpdateErrorKind.NotFound,
                "404 应判为仓库/资产不存在");
            Must(UpdateChecker.ClassifyHttpFailure(410, "") == UpdateErrorKind.NotFound, "410 应判为仓库/资产不存在");
            Must(UpdateChecker.ClassifyHttpFailure(502, "") == UpdateErrorKind.Unreachable, "5xx 应判为网络不可达");
            Must(UpdateChecker.ClassifyFailure(null, "The operation has timed out") == UpdateErrorKind.Unreachable,
                "超时应判为网络不可达");
            Must(UpdateChecker.ClassifyFailure(null, "No such host is known") == UpdateErrorKind.Unreachable,
                "DNS 失败应判为网络不可达");
            Must(UpdateChecker.ClassifyFailure(null, "API rate limit exceeded for 1.2.3.4") == UpdateErrorKind.RateLimited,
                "异常消息里的 rate limit 也应判为限流");
            Must(UpdateChecker.ClassifyFailure(404, "Not Found") == UpdateErrorKind.NotFound,
                "带状态码 404 应判为不存在");
            Must(UpdateChecker.DescribeErrorKind(UpdateErrorKind.RateLimited).Length > 0, "失败分类应有显示文本");
            Must(UpdateChecker.ErrorHint(UpdateErrorKind.RateLimited).Length > 0, "限流应给出下一步提示");

            // 缓存正文要能写进按行读的 settings.txt（换行 / 反斜杠往返一致）
            const string body = "第一行\n第二行 C:\\path\\tool\r\n第三行";
            var escaped = UpdateChecker.EscapeCacheText(body);
            Must(!escaped.Contains('\n') && !escaped.Contains('\r'), "编码后不应含真实换行（否则 settings.txt 会被截断）");
            Must(UpdateChecker.UnescapeCacheText(escaped) == body, "缓存正文编码应可逆");
            Must(UpdateChecker.EscapeCacheText(null) == "" && UpdateChecker.UnescapeCacheText(null) == "",
                "空正文应安全处理");

            // 6 小时缓存有效期 / 用当前版本重算“是否有更新” / 资产还原
            var now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
            var entry = new UpdateCacheEntry(
                now.AddMinutes(-5), "v0.5.0", "0.5.0", UpdateSource.AtomFallback,
                "BDTool-v0.5.0-win-x64.zip", "https://example.invalid/a.zip", 0, null, body);
            var fresh = UpdateChecker.BuildResultFromCache(entry, "0.4.2", now);
            Must(fresh != null, "5 分钟前的缓存应命中");
            Must(fresh!.FromCache && fresh.Source == UpdateSource.Cache, "缓存结果的应用来源应为 Cache");
            Must(fresh.CacheOrigin == UpdateSource.AtomFallback, "缓存应记住上次真实来源（atom）");
            Must(fresh.HasUpdate && fresh.LatestVersion == "0.5.0", "缓存应给出最新版本并判定有更新");
            Must(fresh.Asset != null && fresh.Asset!.Name == "BDTool-v0.5.0-win-x64.zip", "缓存应还原资产");
            Must(fresh.Body == body, "缓存应还原 Release 说明");
            Must(UpdateChecker.BuildResultFromCache(entry with { CheckedAt = now.AddMinutes(-300) }, "0.4.2", now) != null,
                "5 小时前的缓存仍有效");
            Must(UpdateChecker.BuildResultFromCache(entry with { CheckedAt = now.AddHours(-6) }, "0.4.2", now) == null,
                "正好 6 小时应失效（不足 6 小时才用缓存）");
            Must(UpdateChecker.BuildResultFromCache(entry with { CheckedAt = now.AddHours(2) }, "0.4.2", now) != null,
                "时钟回拨（缓存时间在未来）应按刚检查处理，而不是永久失效");
            Must(UpdateChecker.BuildResultFromCache(entry with { Version = "abc", Tag = "abc" }, "0.4.2", now) == null,
                "版本非法的缓存应忽略并改走网络");
            var alreadyLatest = UpdateChecker.BuildResultFromCache(entry, "0.6.0", now);
            Must(alreadyLatest != null && !alreadyLatest!.HasUpdate,
                "程序已更新到 0.6.0 时，缓存里的 v0.5.0 不应再提示有更新");

            // 缓存年龄文本：报告里显示“来源：缓存（12s 前）”
            Must(UpdateChecker.FormatAge(TimeSpan.FromSeconds(12)) == "12s", "年龄 <60 秒应显示 12s");
            Must(UpdateChecker.FormatAge(TimeSpan.FromSeconds(125)) == "2m 5s", "年龄分钟格式应为 2m 5s");
            Must(UpdateChecker.FormatAge(TimeSpan.FromHours(5.5)) == "5h 30m", "年龄小时格式应为 5h 30m");
        });
    }

    /// <summary>在内存里造一个 zip（只有测试用，不依赖外部素材）。</summary>
    private static void MakeZip(string path, params (string Name, byte[] Data)[] entries)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var es = entry.Open();
            es.Write(data);
        }
    }

    // ================================================================ L. 静音 AC-3 合成（SilentAc3）

    /// <summary>
    /// L1 生成 10 秒 640 kbps 5.1 → 313 帧 × 2560 字节、Ac3File 回读一致；
    /// L2 按 AC-3 CRC-16 多项式（0x8005）重算 CRC1/CRC2：CRC1 覆盖区余数为 0、CRC2 字段等于尾段余数、
    ///    整帧（去同步字）余数为 0，改动 1 个数据字节必然失配（证明 CRC 真正覆盖音频数据）；
    /// L3 不同码率（192 / 448 / 640）× 声道（1 / 2 / 6）的帧长 = 码率 / 250 千字节（48 kHz 即 kbps × 4 字节）；
    /// L4 时长向上取整：10 秒理论 312.5 帧 → 313 帧，实际时长误差 &lt; 1 帧（32 ms）；1/32/33 ms 边界。
    /// 全部为纯合成数据，不依赖 ffmpeg / 外部素材。
    /// </summary>
    private static void RunSilentAc3(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【L】静音 AC-3 合成（不依赖 ffmpeg）：帧长 / CRC / 时长精度（纯合成数据）");

        c.Item("L1 生成 10 秒 640 kbps 6ch：313 帧 × 2560 字节、Ac3File 回读一致", () =>
        {
            var path = Path.Combine(tempDir, "L_silent_640_6ch.ac3");
            var r = SilentAc3.Create(path, 10000, 640, 6);
            Must(r.Frames == 313, $"帧数 {r.Frames} ≠ 313（ceil(10000/32)）");
            Must(r.FrameBytes == 2560, $"帧长 {r.FrameBytes} ≠ 2560（640 kbps / 250 = 2.56 KB）");
            Must(r.Channels == 6, $"返回声道 {r.Channels} ≠ 6");
            Must(r.BitrateKbps == 640, $"返回码率 {r.BitrateKbps} ≠ 640");
            Must(Math.Abs(r.DurationSeconds - 313 * 0.032) < 1e-9,
                $"返回时长 {r.DurationSeconds:F4}s ≠ 313×32ms = 10.016s");
            long fileBytes = new FileInfo(path).Length;
            Must(fileBytes == 313L * 2560, $"文件 {fileBytes:N0} 字节 ≠ 313×2560 = {313L * 2560:N0}");

            var a = Ac3File.LoadStreaming(path);
            Must(a.Frames.Count == 313, $"Ac3File 回读帧数 {a.Frames.Count} ≠ 313");
            Must(a.SampleRate == 48000, $"回读采样率 {a.SampleRate} ≠ 48000");
            Must(a.Channels == 6, $"回读声道 {a.Channels} ≠ 6（acmod=7 + lfeon=1）");
            Must(a.BitrateKbps == 640, $"回读码率 {a.BitrateKbps} ≠ 640");
            Must(a.Frames.All(f => f.Size == 2560), "有帧的帧长 ≠ 2560 字节");
        });

        c.Item("L2 CRC：按 poly 0x8005 重算 CRC1/CRC2 与帧内一致，改 1 个数据字节必失配", () =>
        {
            var path = Path.Combine(tempDir, "L_silent_crc.ac3");
            SilentAc3.Create(path, 96, 640, 6);                 // 3 帧，取第一帧做 CRC 验算
            var frame = new byte[2560];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                fs.ReadExactly(frame, 0, frame.Length);

            int fs58 = ((frame.Length >> 2) + (frame.Length >> 4)) << 1;   // 5/8 帧长 = 1600
            Must(fs58 == 1600, $"5/8 帧长 {fs58} ≠ 1600");

            // CRC1 的定义：覆盖帧起始 2..5/8（含 crc1 字段本身、不含同步字）→ 余数必须为 0
            Must(Ac3Crc16(frame, 2, fs58 - 2) == 0,
                $"CRC1 覆盖区余数 = 0x{Ac3Crc16(frame, 2, fs58 - 2):X4} ≠ 0");

            // 独立重算 CRC1：crc1 在它覆盖数据之前，用 x^(-(8·fs58-16)) mod P 把余数反算到字段位置
            int crc1Field = (frame[2] << 8) | frame[3];
            int crc1Raw = Ac3Crc16(frame, 4, fs58 - 4);
            int crc1Want = (int)Ac3MulPoly(Ac3PowPoly(0x18005 >> 1, 8 * fs58 - 16), (uint)crc1Raw);
            Must(crc1Field == crc1Want, $"CRC1 字段 0x{crc1Field:X4} ≠ 重算 0x{crc1Want:X4}");

            // CRC2：帧尾字段 = 最后 3/8（不含 crc2 字段本身）的 CRC-16
            int crc2Field = (frame[^2] << 8) | frame[^1];
            int crc2Want = Ac3Crc16(frame, fs58, frame.Length - 2 - fs58);
            Must(crc2Field == crc2Want, $"CRC2 字段 0x{crc2Field:X4} ≠ 重算 0x{crc2Want:X4}");

            // 两段 CRC 都正确时，整帧（去同步字）的 CRC-16 余数必为 0（严格的解复用器就是这么查的）
            Must(Ac3Crc16(frame, 2, frame.Length - 2) == 0,
                $"整帧余数 = 0x{Ac3Crc16(frame, 2, frame.Length - 2):X4} ≠ 0");

            // 敏感性：改 1 个数据字节（帧尾 3/8 的零填充区）后整帧余数必须非 0
            var bad = (byte[])frame.Clone();
            bad[fs58 + 64] ^= 0x01;
            Must(Ac3Crc16(bad, 2, bad.Length - 2) != 0, "改动数据字节后 CRC 仍为 0（CRC 未覆盖数据）");
        });

        c.Item("L3 帧长 = 码率/250 千字节：192/448/640 kbps × 1/2/6 ch 组合", () =>
        {
            var cases = new (int Kbps, int Ch)[] { (192, 1), (192, 2), (192, 6), (448, 2), (448, 6), (640, 1), (640, 2), (640, 6) };
            foreach (var (kbps, ch) in cases)
            {
                var path = Path.Combine(tempDir, $"L_silent_{kbps}_{ch}ch.ac3");
                var r = SilentAc3.Create(path, 96, kbps, ch);            // 3 帧
                int expectBytes = kbps * 4;                              // kbps/250 KB = kbps×4 字节
                Must(r.FrameBytes == expectBytes, $"{kbps}k/{ch}ch 帧长 {r.FrameBytes} ≠ {expectBytes}（码率/250）");
                Must(r.Frames == 3, $"{kbps}k/{ch}ch 帧数 {r.Frames} ≠ 3（96 ms / 32 ms）");

                var a = Ac3File.LoadStreaming(path);
                Must(a.Frames.Count == 3, $"{kbps}k/{ch}ch 回读帧数 {a.Frames.Count} ≠ 3");
                Must(a.Frames.All(f => f.Size == expectBytes), $"{kbps}k/{ch}ch 回读有帧帧长 ≠ {expectBytes}");
                Must(a.SampleRate == 48000, $"{kbps}k/{ch}ch 回读采样率 {a.SampleRate} ≠ 48000");
                Must(a.Channels == ch, $"{kbps}k/{ch}ch 回读声道 {a.Channels} ≠ {ch}");
                Must(a.BitrateKbps == kbps, $"{kbps}k/{ch}ch 回读码率 {a.BitrateKbps} ≠ {kbps}");
            }
        });

        c.Item("L4 时长向上取整：10 秒 → 313 帧（10.016s，误差 16ms < 32ms）；1/32/33 ms 边界", () =>
        {
            var path = Path.Combine(tempDir, "L_silent_dur.ac3");
            var r = SilentAc3.Create(path, 10000, 192, 2);
            Must(r.Frames == 313, $"10 秒帧数 {r.Frames} ≠ 313（312.5 帧向上取整）");
            Must(Math.Abs(r.DurationSeconds - 10.016) < 1e-9, $"实际时长 {r.DurationSeconds:F4}s ≠ 10.016s");
            double errMs = r.Frames * 32.0 - 10000;                      // 16 ms
            Must(errMs > 0 && errMs < 32, $"时长误差 {errMs} ms 不在 (0, 32) ms");

            var (ms, frames) = (1L, 1);
            var r1 = SilentAc3.Create(Path.Combine(tempDir, "L_silent_1ms.ac3"), ms, 192, 1);
            Must(r1.Frames == frames, $"{ms} ms → {r1.Frames} 帧 ≠ {frames}");
            var r32 = SilentAc3.Create(Path.Combine(tempDir, "L_silent_32ms.ac3"), 32, 192, 1);
            Must(r32.Frames == 1, $"32 ms → {r32.Frames} 帧 ≠ 1");
            var r33 = SilentAc3.Create(Path.Combine(tempDir, "L_silent_33ms.ac3"), 33, 192, 1);
            Must(r33.Frames == 2, $"33 ms → {r33.Frames} 帧 ≠ 2");
            Must(Math.Abs(r33.DurationSeconds - 0.064) < 1e-9, $"33 ms 实际时长 {r33.DurationSeconds:F3}s ≠ 0.064s");
        });
    }

    // ================================================================ M. SSIF 重新交织

    /// <summary>合成 SSIF 素材：base m2ts（PAT/PMT + 视频/音频/字幕/系统包）、dependent 流、交织后的 SSIF、注入后的新 base m2ts。</summary>
    private sealed class SsifSamples
    {
        public byte[] BaseM2ts = Array.Empty<byte>();
        public byte[] Dep = Array.Empty<byte>();
        public byte[] Ssif = Array.Empty<byte>();
        public byte[] NewBaseM2ts = Array.Empty<byte>();
        public List<(bool Dep, long Len)> Blocks = new();
        public long NewBasePackets;
        public long DepPackets;
    }

    /// <summary>
    /// M. SSIF 重新交织（--inject3d 的 3D 路径 / --ssifrebuild）：
    /// 合成一份"两路独立 ATS + 6144 字节块交替"的 SSIF（base 视图 = 2D m2ts，dependent 视图 = 0x1012 流），验证
    ///   M1 结构分析：块表（base/dep 块数、块长都是 32 条记录整数倍）、两视图包数、dep 提取逐字节 = 原 dependent 流；
    ///   M2 原盘回归：用同一个 base m2ts 重新交织 → 输出与原 SSIF <b>逐字节相同</b>（这是提取 / 装块逻辑正确的最强证明）；
    ///   M3 注入后：base 视图逐字节 = 注入后的新 m2ts（ATS 原样、不被 +1 钳位）、dep 视图逐字节 = 原 SSIF、
    ///      块结构 / 6144 字节对齐 / 块上限保持，新增字幕包只进 base 块；
    ///   M4 --ssifcheck 的 dependent 比对：新 SSIF 与原 SSIF 逐包（含 ATS）一致、base 视图与 m2ts 一致 → 结论合法；
    ///   M5 非 3D 文件（把 m2ts 当 SSIF）必须报错，不能静默产出。
    /// 全部为纯合成数据（约 2,700 条记录），不依赖真实盘 / 不落大文件。
    /// </summary>
    private static void RunSsifRebuild(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【M】SSIF 重新交织（两路独立 ATS + 6144 字节块交替；注入字幕只进 base 块）");

        var samples = BuildSsifSamples();
        string basePath = Path.Combine(tempDir, "M_base.m2ts");
        string depPath = Path.Combine(tempDir, "M_dep.bin");
        string ssifPath = Path.Combine(tempDir, "M_orig.ssif");
        string newBasePath = Path.Combine(tempDir, "M_newbase.m2ts");
        File.WriteAllBytes(basePath, samples.BaseM2ts);
        File.WriteAllBytes(depPath, samples.Dep);
        File.WriteAllBytes(ssifPath, samples.Ssif);
        File.WriteAllBytes(newBasePath, samples.NewBaseM2ts);

        c.Item("M1 SSIF 结构分析：块表 / 两视图包数 / dep 提取逐字节", () =>
        {
            string outDep = Path.Combine(tempDir, "M_dep_analyzed.bin");
            var layout = SsifRebuilder.Analyze(ssifPath, outDep);
            Must(layout.BaseBlocks == 4 && layout.DepBlocks == 4,
                $"块数 base {layout.BaseBlocks} / dep {layout.DepBlocks} ≠ 4 / 4");
            Must(layout.AlternationOk, "base / dep 块没有严格交替");
            Must(layout.Mod32Violations == 0, $"{layout.Mod32Violations} 个块长度不是 6144 字节（32 条记录）的整数倍");
            Must(layout.BasePackets == samples.BaseM2ts.Length / RecordSize,
                $"base 视图包数 {layout.BasePackets} ≠ m2ts 包数 {samples.BaseM2ts.Length / RecordSize}");
            Must(layout.DepPackets == samples.DepPackets, $"dep 视图包数 {layout.DepPackets} ≠ 原 dependent 流 {samples.DepPackets}");
            Must(layout.TotalPackets == samples.Ssif.Length / RecordSize,
                $"总包数 {layout.TotalPackets} ≠ SSIF 记录数 {samples.Ssif.Length / RecordSize}");
            Must(BytesEqual(File.ReadAllBytes(outDep), samples.Dep),
                "提取出的 dependent 视图与原 dependent 流不是逐字节相同");
            Must(layout.Warnings.Count == 0, "结构分析出现告警：" + string.Join("；", layout.Warnings));
        });

        c.Item("M2 原盘回归：原 base m2ts + 原 SSIF 重新交织 → 与原 SSIF 逐字节相同", () =>
        {
            string outSsif = Path.Combine(tempDir, "M_rebuilt.ssif");
            var res = SsifRebuilder.Rebuild(basePath, ssifPath, outSsif);
            Must(res.Packets == samples.Ssif.Length / RecordSize,
                $"输出包数 {res.Packets} ≠ 原 SSIF {samples.Ssif.Length / RecordSize}");
            Must(res.BaseBlocks == 4 && res.DepBlocks == 4, $"块数 base {res.BaseBlocks} / dep {res.DepBlocks} ≠ 4 / 4");
            Must(res.Warnings.Count == 0, "重新交织出现告警：" + string.Join("；", res.Warnings));
            Must(BytesEqual(File.ReadAllBytes(outSsif), samples.Ssif),
                "重新交织结果与原 SSIF 不是逐字节相同（提取 / 装块逻辑有问题）");
        });

        c.Item("M3 注入后重新交织：base 视图 = 新 m2ts、dep 视图 = 原 SSIF、块结构保持", () =>
        {
            string outSsif = Path.Combine(tempDir, "M_injected.ssif");
            var res = SsifRebuilder.Rebuild(newBasePath, ssifPath, outSsif);
            long newBaseCount = samples.NewBaseM2ts.Length / RecordSize;
            Must(res.BasePackets == newBaseCount, $"base 视图 {res.BasePackets:N0} ≠ 新 m2ts 包数 {newBaseCount:N0}");
            Must(res.DepPackets == samples.DepPackets, $"dep 视图 {res.DepPackets:N0} ≠ 原 dep {samples.DepPackets:N0}");
            Must(res.Packets == newBaseCount + samples.DepPackets, $"总包数 {res.Packets:N0} ≠ base+dep {newBaseCount + samples.DepPackets:N0}");
            Must(res.BaseBlocks == 4 && res.DepBlocks == 4, $"块数 base {res.BaseBlocks} / dep {res.DepBlocks} ≠ 4 / 4");
            Must(res.DepBlockMaxPackets == res.OrigDepBlockMaxPackets,
                $"dep 块最大 {res.DepBlockMaxPackets} ≠ 原盘 {res.OrigDepBlockMaxPackets}（dep 块结构被改动）");
            Must(res.BaseBlockMaxPackets <= res.OrigBaseBlockMaxPackets + 64,
                $"base 块最大 {res.BaseBlockMaxPackets} 比原盘 {res.OrigBaseBlockMaxPackets} 增长过多");
            Must(res.Warnings.Count == 0, "注入后重新交织出现告警：" + string.Join("；", res.Warnings));

            // 逐块核对：base 块 = 新 m2ts 的连续切片（含 ATS），dep 块 = 原 SSIF 的 dep 包原样
            var layout = SsifRebuilder.Analyze(outSsif, null);
            Must(layout.Blocks.Count == samples.Blocks.Count, $"输出块数 {layout.Blocks.Count} ≠ {samples.Blocks.Count}");
            var outBytes = File.ReadAllBytes(outSsif);
            var newBaseBytes = samples.NewBaseM2ts;
            long so = 0, bo = 0, depPos = 0;
            var origDep = samples.Dep;
            for (int i = 0; i < layout.Blocks.Count; i++)
            {
                var blk = layout.Blocks[i];
                long bytes = blk.Len * RecordSize;
                if (blk.Dep)
                {
                    Must(so + bytes <= outBytes.Length, $"第 {i + 1} 块越界");
                    Must(BytesEqual(Slice(outBytes, (int)so, (int)(so + bytes)), Slice(origDep, (int)depPos, (int)(depPos + bytes))),
                        $"第 {i + 1} 个 dep 块与原 dependent 流不一致");
                    depPos += bytes;
                }
                else
                {
                    Must(bo + bytes <= newBaseBytes.Length, $"第 {i + 1} 个 base 块超出新 m2ts 长度");
                    Must(BytesEqual(Slice(outBytes, (int)so, (int)(so + bytes)), Slice(newBaseBytes, (int)bo, (int)(bo + bytes))),
                        $"第 {i + 1} 个 base 块与新 m2ts 不一致（base 视图被改写）");
                    bo += bytes;
                }
                so += bytes;
            }
            Must(bo == newBaseBytes.Length, $"base 视图只覆盖了新 m2ts 的 {bo} / {newBaseBytes.Length} 字节");
            Must(depPos == origDep.Length, $"dep 视图只覆盖了原 dep 的 {depPos} / {origDep.Length} 字节");

            // ATS 不被 +1 钳位：base 视图每条记录的 ATS 与新 m2ts 完全相同（上面的字节比对已覆盖），再独立断言
            // "没有间隔 = 1 tick 的伪递增"：0x1011 的 ATS 间隔必须保持源流的 300 tick 量级。
            long prevAts = -1;
            int tiny = 0, sampled = 0;
            for (int o = 0; o + RecordSize <= outBytes.Length; o += RecordSize)
            {
                int pid = ((outBytes[o + 5] & 0x1F) << 8) | outBytes[o + 6];
                if (pid != VideoPid) continue;
                long ats = ((long)(outBytes[o] & 0x3F) << 24) | ((long)outBytes[o + 1] << 16) | ((long)outBytes[o + 2] << 8) | outBytes[o + 3];
                if (prevAts >= 0)
                {
                    long d = (ats - prevAts) & 0x3FFFFFFFL;
                    sampled++;
                    if (d <= 16) tiny++;
                }
                prevAts = ats;
            }
            Must(sampled > 0, "输出里没有 base 视频包");
            Must(tiny == 0, $"{tiny}/{sampled} 个 base 视频包的 ATS 间隔 ≤ 16 tick（出现伪递增）");
        });

        c.Item("M4 --ssifcheck（带原 SSIF）：base 视图一致 + dependent 视图逐包一致 → 合法", () =>
        {
            string outSsif = Path.Combine(tempDir, "M_injected.ssif");
            var r = SsifCheck.Run(outSsif, newBasePath, VideoPid, 0x1012, ssifPath);
            Must(r.Ok, "ssifcheck 判定不合法：" + Flatten(r.Report.Split('\n').LastOrDefault(l => l.Contains("判定")) ?? ""));
            Must(r.DepChecked && r.DepSame, "dependent 视图与原 SSIF 不一致");
            Must(r.DepBlocksSame, "dependent 块结构与原 SSIF 不一致");
            Must(r.BaseVideoPackets == CountPid(samples.NewBaseM2ts, VideoPid),
                $"base 视频包对拍数 {r.BaseVideoPackets} ≠ 新 m2ts 的 0x{VideoPid:X4} 包数 {CountPid(samples.NewBaseM2ts, VideoPid)}");
        });

        c.Item("M5 非 3D 文件（把 m2ts 当 SSIF）必须报错，不能静默产出", () =>
        {
            string outSsif = Path.Combine(tempDir, "M_bad.ssif");
            bool threw = false;
            try { SsifRebuilder.Rebuild(newBasePath, basePath, outSsif); }
            catch (InvalidDataException) { threw = true; }
            Must(threw, "把 2D m2ts 当 SSIF 传入时没有报 InvalidDataException");
            Must(!File.Exists(outSsif), "失败后仍留下了输出文件");
        });
    }

    /// <summary>合成本次 SSIF 用例的全部素材（base m2ts / dependent 流 / 交织 SSIF / 注入后的新 base m2ts）。</summary>
    private static SsifSamples BuildSsifSamples()
    {
        const int BaseTotal = 2176;      // 4 个 base 块 640+576+512+448
        const int DepTotal = 480;        // 4 个 dep 块 128+96+160+96
        var samples = new SsifSamples
        {
            Blocks = new List<(bool, long)>
            {
                (true, 128), (false, 640), (true, 96), (false, 576),
                (true, 160), (false, 512), (true, 96), (false, 448),
            },
            DepPackets = DepTotal,
        };

        // base 视图：PAT + PMT（视频 0x1011 / 音频 0x1100 / 字幕后 0x1200）+ 周期性的 PCR / 音频 / 字幕包
        var basePkts = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0000, true, SynthPat(0x0100)),
            (0x0100, true, SynthPmtSection(0x1001, new[]
            {
                (VideoPid, (byte)0x1B), ((ushort)0x1100, (byte)0x86), ((ushort)0x1200, (byte)0x90),
            })),
        };
        for (int i = 0; basePkts.Count < BaseTotal; i++)
        {
            if (i % 120 == 0) basePkts.Add((0x1001, false, Repeat(0x55, 176)));       // PCR 包（视图无关）
            else if (i % 25 == 0) basePkts.Add((0x1100, true, Repeat(0xAA, TsPayloadMax)));
            else if (i % 60 == 0) basePkts.Add((0x1200, true, Repeat(0xBB, TsPayloadMax)));
            else basePkts.Add((VideoPid, true, Repeat((byte)(i & 0x7F), TsPayloadMax)));
        }

        // dependent 视图：PAT + dependent PMT（只有 1 条 stream_type=0x20 的 0x1012）+ 视频 / PCR / 空包
        var depPkts = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0000, true, SynthPat(0x0100)),
            (0x0100, true, SynthPmtSection(0x1001, new[] { ((ushort)0x1012, (byte)0x20) })),
        };
        for (int i = 0; depPkts.Count < DepTotal; i++)
        {
            if (i % 40 == 0) depPkts.Add((0x1001, false, Repeat(0x66, 176)));
            else if (i % 97 == 0) depPkts.Add((0x1FFF, false, Repeat(0xFF, TsPayloadMax)));
            else depPkts.Add((0x1012, true, Repeat((byte)(0x80 | (i & 0x3F)), TsPayloadMax)));
        }
        Must(basePkts.Count == BaseTotal && depPkts.Count == DepTotal, "合成素材包数不对");

        // 两路各自独立 ATS 时间轴（步长不同、起点不同），最后交织成 SSIF
        var baseRecs = EncodeRecords(basePkts, 289_141_800, 300);
        var depRecs = EncodeRecords(depPkts, 289_141_800, 450);
        samples.BaseM2ts = baseRecs;
        samples.Dep = depRecs;
        var ssif = new byte[(BaseTotal + DepTotal) * RecordSize];
        long so = 0, bo = 0, dp = 0;
        foreach (var (isDep, len) in samples.Blocks)
        {
            var src = isDep ? depRecs : baseRecs;
            long offset = isDep ? dp : bo;
            Buffer.BlockCopy(src, (int)offset, ssif, (int)so, (int)(len * RecordSize));
            so += len * RecordSize;
            if (isDep) dp += len * RecordSize; else bo += len * RecordSize;
        }
        Must(so == ssif.Length, "交织长度不对");
        samples.Ssif = ssif;

        // 注入后的新 base m2ts：PMT 增加新字幕 PID 0x1206（模拟 M2tsSplicer 改写 PMT），
        // 并在 3 个位置插入 0x1206 包（模拟字幕注入）；ATS 重新按 base 时间轴编码。
        var newPmt = SynthPmtSection(0x1001, new[]
        {
            (VideoPid, (byte)0x1B), ((ushort)0x1100, (byte)0x86), ((ushort)0x1200, (byte)0x90), ((ushort)0x1206, (byte)0x90),
        });
        var newBasePkts = new List<(ushort Pid, bool Pusi, byte[] Payload)>();
        var injectAt = new HashSet<int> { 200, 900, 1600 };
        for (int i = 0; i < basePkts.Count; i++)
        {
            var p = basePkts[i];
            newBasePkts.Add(p.Pid == 0x0100 ? (p.Pid, p.Pusi, newPmt) : p);
            if (injectAt.Contains(i))
                for (int k = 0; k < 8; k++)
                    newBasePkts.Add((0x1206, true, Repeat((byte)(0x30 + k), TsPayloadMax)));
        }
        samples.NewBasePackets = newBasePkts.Count;
        samples.NewBaseM2ts = EncodeRecords(newBasePkts, 289_141_800, 300);
        return samples;
    }

    /// <summary>合成 PAT 段（pointer_field 0x00 + program 1 → PMT PID；CRC 占 0，解析不校验）。</summary>
    private static byte[] SynthPat(ushort pmtPid)
    {
        var pat = new List<byte>
        {
            0x00, 0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01,
            (byte)(0xE0 | ((pmtPid >> 8) & 0x1F)), (byte)(pmtPid & 0xFF),
        };
        pat.AddRange(new byte[4]);                     // CRC 占位
        return pat.ToArray();
    }

    /// <summary>把 (PID, PUSI, 负载) 序列编码成 192 字节记录：ATS 从 startAts 起每条记录 + step（模拟一条独立 ATS 时间轴）。</summary>
    private static byte[] EncodeRecords(IReadOnlyList<(ushort Pid, bool Pusi, byte[] Payload)> packets,
                                        long startAts, long step)
    {
        var bytes = new byte[packets.Count * RecordSize];
        long ats = startAts & 0x3FFFFFFFL;
        for (int i = 0; i < packets.Count; i++)
        {
            var (pid, pusi, payload) = packets[i];
            if (payload.Length > TsPayloadMax)
                throw new InvalidDataException($"合成 TS 负载 {payload.Length} 字节，超过 184");
            int o = i * RecordSize;
            ats = (ats + step) & 0x3FFFFFFFL;
            bytes[o] = (byte)(ats >> 24);
            bytes[o + 1] = (byte)(ats >> 16);
            bytes[o + 2] = (byte)(ats >> 8);
            bytes[o + 3] = (byte)ats;
            bytes[o + 4] = 0x47;
            bytes[o + 5] = (byte)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            bytes[o + 6] = (byte)(pid & 0xFF);
            bytes[o + 7] = (byte)(0x10 | (i & 0x0F));   // afc=1（仅负载），CC 递增
            for (int k = 0; k < TsPayloadMax; k++)
                bytes[o + 8 + k] = k < payload.Length ? payload[k] : (byte)0xFF;
        }
        return bytes;
    }

    /// <summary>统计 192 字节记录流里某个 PID 的包数（自检断言用）。</summary>
    private static long CountPid(byte[] records, ushort pid)
    {
        long n = 0;
        for (int o = 0; o + RecordSize <= records.Length; o += RecordSize)
            if ((((records[o + 5] & 0x1F) << 8) | records[o + 6]) == pid) n++;
        return n;
    }

    // ---- AC-3 CRC 验算小工具（自检里独立实现一份，不复用 SilentAc3 的私有实现） ----

    /// <summary>AC-3 CRC-16/ANSI：poly 0x8005、init 0、MSB-first、无最终异或（A/52 §7.10.1）。</summary>
    private static int Ac3Crc16(byte[] data, int offset, int count)
    {
        int crc = 0;
        for (int i = 0; i < count; i++)
        {
            crc ^= data[offset + i] << 8;
            for (int b = 0; b < 8; b++)
                crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x8005) & 0xFFFF : (crc << 1) & 0xFFFF;
        }
        return crc;
    }

    /// <summary>GF(2)[x]/(x^16+x^15+x^2+1) 乘法（17 位多项式 0x18005），用于把 CRC 反算到字段位置。</summary>
    private static uint Ac3MulPoly(uint a, uint b)
    {
        uint c = 0;
        while (a != 0)
        {
            if ((a & 1) != 0) c ^= b;
            a >>= 1;
            b <<= 1;
            if ((b & (1u << 16)) != 0) b ^= 0x18005;
        }
        return c;
    }

    /// <summary>a^n（GF(2)[x]/(x^16+x^15+x^2+1)）。</summary>
    private static uint Ac3PowPoly(uint a, int n)
    {
        uint r = 1;
        while (n > 0)
        {
            if ((n & 1) != 0) r = Ac3MulPoly(r, a);
            a = Ac3MulPoly(a, a);
            n >>= 1;
        }
        return r;
    }

    // ================================================================ 断言 / 小工具


    private static void Must(bool condition, string reason)
    {
        if (!condition) throw new CheckFailed(reason);
    }

    private static void ExpectAbort(Action action, string what)
    {
        try
        {
            action();
        }
        catch (InjectGuard.GuardAbortException)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new CheckFailed($"{what} 抛出 {ex.GetType().Name}（{Flatten(ex.Message)}），期望 GuardAbortException");
        }
        throw new CheckFailed($"{what} 没有中止，期望抛 GuardAbortException");
    }

    /// <summary>屏蔽指定代码段的 stderr（BdmvWriter.AppendPgToMpls 有一条 [STN] 调试输出，避免污染清单）。</summary>
    private static void Quietly(Action action)
    {
        var old = Console.Error;
        try
        {
            Console.SetError(TextWriter.Null);
            action();
        }
        finally
        {
            try { Console.SetError(old); } catch { }
        }
    }

    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];

    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    private static byte[] Slice(byte[] b, int start, int end)
    {
        if (start < 0 || end < start || end > b.Length)
            throw new InvalidDataException($"切片越界 [{start}, {end}) / 长度 {b.Length}");
        return b.AsSpan(start, end - start).ToArray();
    }

    private static bool BytesEqual(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);

    private static string Hex(ReadOnlySpan<byte> bytes)
        => string.Join(" ", bytes.ToArray().Select(x => x.ToString("X2")));

    private static string Flatten(string text)
        => text.Replace("\r", " ").Replace("\n", " ").Trim();

    /// <summary>删除本次运行的临时目录；父目录空了也顺手删掉（跑完不留垃圾）。</summary>
    private static void Cleanup(string tempDir, string tempRoot)
    {
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        try
        {
            if (Directory.Exists(tempRoot) && !Directory.EnumerateFileSystemEntries(tempRoot).Any())
                Directory.Delete(tempRoot);
        }
        catch { }
    }
}
