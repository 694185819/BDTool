using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 自检套件【Z】组：收尾兼容性修复回归（第四次摸排的最后三项）。
///   Z1  --epscan 视频 PID 从 CLPI 的 ProgramInfo/CPI 自动识别（不再写死 0x1011）：
///        合成 CLPI 故意用 0x1100 当视频 PID，合成 m2ts 也只有 0x1100 → 自动识别 + 对拍 2/2 一致；
///   Z2  命令行第 5 个参数覆盖（十六进制，可带 0x）：覆盖正确 PID 对拍一致、覆盖不存在的 PID 给出警告、
///        非法 PID 参数明确报错（退出码 2）；
///   Z3  取不到视频 PID 时明确报错（只剩音频流的 CLPI → 退出码 2 + 报告说明可显式指定）；
///   Z4  真实盘回归：K: 魔女宅急便 00007.m2ts + 00007.clpi 自动识别 0x1011、逐条扫描与 EP_map 一致
///        （挂载盘不存在时跳过，不算失败）；
///   Z5  PGS PES 的 DTS 语义（合成 SUP，SubtitleEdit 式 DTS=0）：PCS/WDS/ODS 写 PTS+DTS 且
///        DTS = PTS − 5832（零售盘/tsMuxeR 的 0.0648 s 解码提前量）；PDS/END 只写 PTS（flags2=0x80，
///        header_data_length=5），PTS 标记 0x21；PTS 太小时 DTS 夹到 0；
///   Z6  保留 SUP 自带零售解码时间（tsMuxeR 抽出的零售 SUP：0 &lt; DTS &lt; PTS）与 sub2sup 式 DTS=PTS
///        的回退合成；
///   Z7  真实零售盘 PGS PES 实测规则（K: 盘存在时）：PDS/END 无 DTS；PCS/WDS/ODS 有 DTS 且 < PTS；
///   Z8  LPCM 20bit 位打包：WAV(20 valid bits in 24-bit 容器) → BD 帧头 bits_code=2 / payload=24bit 口径，
///        样本 3 字节小端 → 大端；16/24bit 的位深代码回归；
///   Z9  LPCM 6/7/8 声道重排表与奇数声道补零（对齐 tsMuxeR convertWavToPCM / FFmpeg pcm_bluray 的
///        Blu-ray 声道顺序）；
///   Z10 ffmpeg 解码回环（找不到 ffmpeg 时跳过）：注入 LPCM 后用 ffmpeg 的 pcm_bluray 解码，
///        解出的采样与源 WAV 逐样本相同（2ch 24bit / 6ch 24bit；20bit 由 Z8 按 tsMuxeR 规则逐字节验证，
///        ffmpeg 的 pcm_bluray 本身不认 20bit——见 libavcodec/pcm-bluray.c 的 bits_per_samples 表）；
///        2026-11-29 起扩到 7/8 声道（BD 顺序 ↔ WAV 顺序的真正往返验证），并补 Z11/Z12：
///   Z11 LPCM 20bit 全链路：注入 20bit WAV 后，用**独立于 LpcmFile.ReadFrame 的**最小 m2ts 重组器
///        （192 字节记录→TS→PES）逐帧解析，按 BD 规范（5ms/帧、4 字节帧头、24bit 容器装左对齐 20bit）
///        与源 WAV 逐样本比对，另独立校验 PMT（0x80 + 10 字节 ES_info 0xBF）与 CRC32；
///   Z12 LPCM 未验证规格提示：20bit / ≥7 声道必须给出含“零售真盘/试听关键段落”的 ⚠ 提示，
///        已验证的 16/24bit 2/6 声道不得误报（验证方法与结果见 docs/lpcm-verification.md）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>零售盘 PGS PES 的解码提前量（90 kHz）= 0.0648 s（tsMuxeR pgsStreamReader.cpp 注释与 6 张盘实测）。</summary>
    private const long PgsRetailLead = 5832;

    /// <summary>零售盘挂载点（K: 魔女宅急便 MGVC ISO；未挂载时 Z4/Z7 跳过）。</summary>
    private const string KikiIsoBdmv = @"K:\BDMV";

    private static void RunCompat3(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【Z】收尾兼容性回归（--epscan 视频 PID 自动识别 / PGS PES 的 DTS 语义 / LPCM 20bit+多声道）");
        RunCompat3EpScan(c, tempDir);
        RunCompat3PgsDts(c, tempDir);
        RunCompat3Lpcm(c, tempDir);
    }

    // ================================================================ Z1-Z4：--epscan 的视频 PID

    private static void RunCompat3EpScan(Checklist c, string tempDir)
    {
        const ushort videoPid = 0x1100;       // 故意不是 0x1011
        var work = Path.Combine(tempDir, "X_epscan");
        Directory.CreateDirectory(work);
        var m2ts = Path.Combine(work, "X_video.m2ts");
        var clpi = Path.Combine(work, "X_video.clpi");
        var audioOnlyClpi = Path.Combine(work, "X_audio_only.clpi");

        try
        {
            // 合成视频 m2ts：两条 H.264 AU（PES 头 + AUD/SPS/IDR），包序号 0 / 2
            var es1 = Concat(H264Aud(), H264Sps(), H264Idr());
            var es2 = Concat(H264Aud(), H264Sps(), H264Idr());
            File.WriteAllBytes(m2ts, BuildM2ts(new[]
            {
                (videoPid, true, Concat(PesHeader(900000, es1.Length), es1)),
                ((ushort)0x1FFF, false, new byte[TsPayloadMax]),
                (videoPid, true, Concat(PesHeader(990000, es2.Length), es2)),
            }));

            // 合成 CLPI：ProgramInfo 的视频 PID = 0x1100，CPI 两条 fine 条目（SPN 0 / 2）
            var stream = new TestCpiStream { Pid = videoPid, Coding = 0x1B, EpStreamType = 1 };
            stream.Fines.Add((900000, 0, 1, false));
            stream.Fines.Add((990000, 2, 1, false));
            File.WriteAllBytes(clpi, BuildTestClpi(new[] { stream }, 0, 3, Array.Empty<(uint, uint)>()));

            // 只剩音频流的 CLPI（0x81 AC-3）：ProgramInfo / CPI 都没有视频流 → 必须明确报错
            var audioOnly = new TestCpiStream { Pid = 0x1100, Coding = 0x81, EpStreamType = 3 };
            File.WriteAllBytes(audioOnlyClpi, BuildTestClpi(new[] { audioOnly }, 0, 3, Array.Empty<(uint, uint)>()));
        }
        catch (Exception ex)
        {
            c.Skip("Z1-X3 --epscan 视频 PID", "无法写合成素材：" + ex.Message);
            return;
        }

        c.Item("Z1 --epscan 从 CLPI ProgramInfo 自动识别视频 PID（合成盘故意用 0x1100，不再写死 0x1011）", () =>
        {
            var report = Path.Combine(work, "X1.txt");
            var (exit, stdout) = RunBDToolCli("--epscan", m2ts, clpi, report);
            var text = File.Exists(report) ? File.ReadAllText(report) : stdout;
            Must(exit == 0, $"--epscan 退出码 {exit} ≠ 0：{Flatten(text)}");
            Must(text.Contains("视频 PID: 0x1100"), "报告应写出自动识别到的 0x1100：" + Flatten(text));
            Must(text.Contains("来源：CLPI ProgramInfo"), "报告应说明 PID 来源是 CLPI ProgramInfo：" + Flatten(text));
            Must(text.Contains("包号 : 一致 2 / 2"), "自动识别 0x1100 后应扫到并匹配 2/2 条 EP_map：" + Flatten(text));
            Must(text.Contains("结论：EP_map 可精确重建"), "结论应为可精确重建：" + Flatten(text));
        });

        c.Item("Z2 --epscan 第 5 个参数覆盖 PID（0x 前缀/正确/不存在/非法）", () =>
        {
            // 显式覆盖成同一个 0x1100（带 0x 前缀）→ 与自动识别结果一致
            var repOk = Path.Combine(work, "X2_ok.txt");
            var (exit, stdout) = RunBDToolCli("--epscan", m2ts, clpi, repOk, "0x1100");
            var text = File.Exists(repOk) ? File.ReadAllText(repOk) : stdout;
            Must(exit == 0, $"覆盖 0x1100 的 --epscan 退出码 {exit} ≠ 0：{Flatten(text)}");
            Must(text.Contains("来源：命令行参数"), "报告应说明 PID 来源是命令行参数：" + Flatten(text));
            Must(text.Contains("包号 : 一致 2 / 2"), "覆盖 0x1100 后应对拍 2/2：" + Flatten(text));

            // 覆盖成盘上没有的 0x1011 → 警告 + 0/2，而不是静默给结论
            var repBad = Path.Combine(work, "X2_bad.txt");
            (exit, stdout) = RunBDToolCli("--epscan", m2ts, clpi, repBad, "1011");
            text = File.Exists(repBad) ? File.ReadAllText(repBad) : stdout;
            Must(exit == 0, $"覆盖不存在的 PID 时 --epscan 仍应正常结束（报告里警告）：{Flatten(text)}");
            Must(text.Contains("警告 : 命令行视频 PID 0x1011"), "覆盖不存在的 PID 应给出警告：" + Flatten(text));
            Must(text.Contains("包号 : 一致 0 / 2"), "扫描不存在的 PID 应为 0/2：" + Flatten(text));

            // 非法参数 → 明确报错（退出码 2）
            var repInvalid = Path.Combine(work, "X2_invalid.txt");
            (exit, stdout) = RunBDToolCli("--epscan", m2ts, clpi, repInvalid, "zzz");
            text = File.Exists(repInvalid) ? File.ReadAllText(repInvalid) : stdout;
            Must(exit == 2, $"非法 PID 参数应返回退出码 2，实际 {exit}：{Flatten(text)}");
            Must(text.Contains("不是合法的 TS PID"), "报告应说明参数不是合法 TS PID：" + Flatten(text));
        });

        c.Item("Z3 CLPI 里找不到视频 PID → 明确报错（退出码 2，提示可显式指定）", () =>
        {
            var report = Path.Combine(work, "X3.txt");
            var (exit, stdout) = RunBDToolCli("--epscan", m2ts, audioOnlyClpi, report);
            var text = File.Exists(report) ? File.ReadAllText(report) : stdout;
            Must(exit == 2, $"取不到视频 PID 时应返回退出码 2，实际 {exit}：{Flatten(text)}");
            Must(text.Contains("无法从 CLPI 自动识别视频 PID"), "报告应明确写出无法自动识别视频 PID：" + Flatten(text));
            Must(text.Contains("第 5 个参数"), "报告应提示可用第 5 个参数显式指定：" + Flatten(text));
        });

        c.Item("Z4 真实盘回归：K: 00007 自动识别 0x1011，逐包扫描与 CLPI EP_map 一致", () =>
        {
            var clip = Path.Combine(KikiIsoBdmv, "STREAM", "00007.m2ts");
            var clpiReal = Path.Combine(KikiIsoBdmv, "CLIPINF", "00007.clpi");
            if (!File.Exists(clip) || !File.Exists(clpiReal))
            {
                c.Skip("Z4 真实盘 PGS/PID 回归", "未挂载 K: 零售盘（" + KikiIsoBdmv + "）");
                return;
            }
            var vids = ClpiFile.Parse(clpiReal).VideoPids();
            Must(vids.Length == 1 && vids[0] == 0x1011,
                 $"K: 00007.clpi 的 ProgramInfo 视频 PID 应为 [0x1011]，实际 [{string.Join(",", vids.Select(v => $"0x{v:X4}"))}]");
            var auto = EpScan.Scan(clip, vids[0]);
            Must(auto.Count > 100, $"真实盘 00007.m2ts 应扫到 >100 个入口点，实际 {auto.Count}");
            var explicit0x1011 = EpScan.Scan(clip, 0x1011);
            Must(auto.Count == explicit0x1011.Count
                 && auto.Zip(explicit0x1011).All(p => p.First.Pts == p.Second.Pts && p.First.Spn == p.Second.Spn),
                 "自动识别 PID 与显式 0x1011 的扫描结果应逐条相同");
            var ep = EpScan.ReadClpiEntries(clpiReal);
            Must(ep.Count == auto.Count, $"CLPI EP_map 条目 {ep.Count} ≠ 扫描入口点 {auto.Count}");
        });

        c.Item("Z4b 多个视频 PID（UHD base + DV EL）：自动识别取 EP_map 首条流并列出全部视频 PID", () =>
        {
            const ushort basePid = 0x1011, dvPid = 0x1015;
            var m2ts2 = Path.Combine(work, "X_video_multi.m2ts");
            var clpi2 = Path.Combine(work, "X_video_multi.clpi");
            var es = Concat(H264Aud(), H264Sps(), H264Idr());
            File.WriteAllBytes(m2ts2, BuildM2ts(new[]
            {
                (basePid, true, Concat(PesHeader(900000, es.Length), es)),
                ((ushort)0x1FFF, false, new byte[TsPayloadMax]),
            }));
            var main = new TestCpiStream { Pid = basePid, Coding = 0x24, EpStreamType = 1 };
            main.Fines.Add((900000, 0, 1, false));
            var dv = new TestCpiStream { Pid = dvPid, Coding = 0x24, EpStreamType = 1 };   // dependent view 的 CPI 流
            File.WriteAllBytes(clpi2, BuildTestClpi(new[] { main, dv }, 0, 2, Array.Empty<(uint, uint)>()));
            var report = Path.Combine(work, "X4b.txt");
            var (exit, stdout) = RunBDToolCli("--epscan", m2ts2, clpi2, report);
            var text = File.Exists(report) ? File.ReadAllText(report) : stdout;
            Must(exit == 0, $"--epscan 退出码 {exit} ≠ 0：{Flatten(text)}");
            Must(text.Contains("视频 PID: 0x1011"), "多视频 PID 时应取 EP_map 首条流 0x1011：" + Flatten(text));
            Must(text.Contains("CLPI 里共 2 条视频 PID：0x1011、0x1015"),
                 "报告应列出全部视频 PID（0x1011、0x1015）：" + Flatten(text));
            Must(text.Contains("EP_map : 流 #0（PID 0x1011）"), "EP_map 应取流 #0（0x1011）：" + Flatten(text));
            Must(text.Contains("包号 : 一致 1 / 1"), "应扫到并匹配 1/1 条 EP_map：" + Flatten(text));
        });
    }

    /// <summary>启动子进程跑 BDTool CLI（与 --apply2 集成测试同一套路），返回退出码与 stdout。</summary>
    private static (int ExitCode, string Stdout) RunBDToolCli(params string[] args)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !exe.EndsWith("BDTool.exe", StringComparison.OrdinalIgnoreCase))
            throw new CheckFailed("当前进程不是 BDTool.exe，无法做子进程集成测试");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new CheckFailed("无法启动 BDTool 子进程");
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(180000);
        if (!p.HasExited) throw new CheckFailed("BDTool 子进程超时");
        return (p.ExitCode, stdout);
    }

    // ================================================================ Z5-Z7：PGS PES 的 DTS

    private static void RunCompat3PgsDts(Checklist c, string tempDir)
    {
        const ushort pmtPid = 0x0100;
        const ushort subPid = 0x12C0;
        var work = Path.Combine(tempDir, "X_pgs");
        Directory.CreateDirectory(work);

        var src = Path.Combine(work, "X_src.m2ts");
        var dst = Path.Combine(work, "X_dst.m2ts");
        try
        {
            // 源 clip：PAT + PMT（video 一轨）。首包 ATS 特意放到 540,000,000（= 1800000×300），
            // 让三组显示集（PTS 3000 / 900000 / 1800000）都落在插入排期窗口内——
            // 真实盘注入时这个值来自源 clip 的首视频 PES PTS，这里用合成 clip 模拟。
            File.WriteAllBytes(src, BuildAtsSourceClip(pmtPid, VideoPid, 540_000_000, 12));
        }
        catch (Exception ex)
        {
            c.Skip("Z5-X6 PGS DTS 语义", "无法写合成素材：" + ex.Message);
            return;
        }

        byte[] Sup(params (long Pts, long Dts, byte Type, int Len)[] recs) => BuildSegmentedSup(recs);

        c.Item("Z5 PGS PES 的 DTS 语义（DTS=0 的 SUP）：PCS/WDS/ODS 写 DTS=PTS−5832，PDS/END 只写 PTS，PTS<5832 夹到 0", () =>
        {
            // 三组显示集：过早（PTS=3000，测夹 0）、正常（PTS=900000）、隐藏集（PTS=1800000，无 ODS）
            var sup = Path.Combine(work, "X5.sup");
            File.WriteAllBytes(sup, Concat(
                Sup((900000, 0, PgsReader.TypePcs, 11), (900000, 0, PgsReader.TypeWds, 9),
                    (900000, 0, PgsReader.TypePds, 4), (900000, 0, PgsReader.TypeOds, 5),
                    (900000, 0, PgsReader.TypeEnd, 0)),
                Sup((1800000, 0, PgsReader.TypePcs, 11), (1800000, 0, PgsReader.TypeWds, 9),
                    (1800000, 0, PgsReader.TypePds, 4), (1800000, 0, PgsReader.TypeEnd, 0)),
                Sup((3000, 0, PgsReader.TypePcs, 11), (3000, 0, PgsReader.TypeWds, 9),
                    (3000, 0, PgsReader.TypePds, 4), (3000, 0, PgsReader.TypeOds, 5),
                    (3000, 0, PgsReader.TypeEnd, 0))));

            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Subtitle, Pid = subPid, Language = "zho", Path = sup },
            };
            M2tsSplicer.Splice(src, dst, pmtPid, new HashSet<ushort>(), specs, 0);
            var pes = CollectPes(File.ReadAllBytes(dst), subPid);
            Must(pes.Count == 14, $"插入的 PGS PES 数 {pes.Count} ≠ 14（5 + 4 + 5 段）");
            var byPts = pes.Select(ParsePesHeader).OrderBy(x => x.Pts).ToList();

            void CheckSet(long basePts)
            {
                foreach (var p in byPts.Where(x => x.Pts == basePts))
                {
                    Must(p.StreamId == 0xBD, $"PES stream_id=0x{p.StreamId:X2}，PGS 应为 0xBD");
                    Must(p.Flags1 == 0x84, $"PES flags1=0x{p.Flags1:X2}，零售 PGS 是 0x84");
                    if (p.SegType is PgsReader.TypePds or PgsReader.TypeEnd)
                    {
                        Must(p.Flags2 == 0x80, $"段 0x{p.SegType:X2}（PDS/END）flags2=0x{p.Flags2:X2}，零售盘只写 PTS（0x80）");
                        Must(p.HdrLen == 5, $"段 0x{p.SegType:X2} header_data_length={p.HdrLen}，只写 PTS 时应为 5");
                        Must(p.Dts is null, $"段 0x{p.SegType:X2} 不应有 DTS");
                        Must(p.PesLength == 3 + 5 + p.PayloadLength,
                             $"段 0x{p.SegType:X2} PES_packet_length={p.PesLength} ≠ 3+5+{p.PayloadLength}");
                        Must(p.PtsMarker == 0x21, $"只有 PTS 时 PTS 标记应为 0x21，实际 0x{p.PtsMarker:X2}");
                    }
                    else
                    {
                        Must(p.Flags2 == 0xC0, $"段 0x{p.SegType:X2} flags2=0x{p.Flags2:X2}，零售盘写 PTS+DTS（0xC0）");
                        Must(p.HdrLen == 10, $"段 0x{p.SegType:X2} header_data_length={p.HdrLen}，写 PTS+DTS 时应为 10");
                        Must(p.Dts is not null, $"段 0x{p.SegType:X2} 应有 DTS");
                        long want = Math.Max(0, basePts - PgsRetailLead);
                        Must(p.Dts == want, $"段 0x{p.SegType:X2} DTS={p.Dts}，应为 PTS−5832={want}");
                        Must(p.PtsMarker == 0x31, $"PTS+DTS 的 PTS 标记应为 0x31，实际 0x{p.PtsMarker:X2}");
                        Must(p.PesLength == 3 + 10 + p.PayloadLength,
                             $"段 0x{p.SegType:X2} PES_packet_length={p.PesLength} ≠ 3+10+{p.PayloadLength}");
                    }
                }
            }
            CheckSet(900000);
            CheckSet(1800000);
            CheckSet(3000);
            var early = byPts.Where(x => x.Pts == 3000 && x.SegType == PgsReader.TypePcs).Single();
            Must(early.Dts == 0, $"PTS=3000 的 PCS DTS 应夹到 0，实际 {early.Dts}");
            Must(byPts.Where(x => x.SegType != PgsReader.TypePds && x.SegType != PgsReader.TypeEnd)
                       .All(x => x.Dts is not null && x.Dts >= 0 && x.Dts < x.Pts),
                 "所有 PCS/WDS/ODS 应满足 0 ≤ DTS < PTS");
            Must(byPts.Where(x => x.SegType is PgsReader.TypePcs or PgsReader.TypeWds or PgsReader.TypeOds)
                       .All(x => x.Pts - x.Dts != 7508),
                 "不应再写旧的 PTS−7508 提前量");
        });

        c.Item("Z6 源 SUP 自带零售 DTS（0<DTS<PTS）原样保留；DTS=PTS（sub2sup 式）回退到 5832 规则", () =>
        {
            var supRetail = Path.Combine(work, "X6_retail.sup");
            File.WriteAllBytes(supRetail, Sup(
                (900000, 890000, PgsReader.TypePcs, 11), (900000, 890000, PgsReader.TypeWds, 9),
                (900000, 890000, PgsReader.TypeOds, 5), (900000, 0, PgsReader.TypePds, 4),
                (900000, 0, PgsReader.TypeEnd, 0)));
            var dstRetail = Path.Combine(work, "X6_retail.m2ts");
            M2tsSplicer.Splice(src, dstRetail, pmtPid, new HashSet<ushort>(),
                new List<TrackSpec> { new() { Kind = TrackKind.Subtitle, Pid = subPid, Path = supRetail } }, 0);
            var pesRetail = CollectPes(File.ReadAllBytes(dstRetail), subPid).Select(ParsePesHeader).ToList();
            foreach (var p in pesRetail.Where(x => x.SegType is PgsReader.TypePcs or PgsReader.TypeWds or PgsReader.TypeOds))
            {
                Must(p.Dts is not null, $"段 0x{p.SegType:X2} 应有 DTS");
                Must(p.Dts == 890000, $"零售 SUP 的 DTS=890000 应原样保留，实际 {p.Dts}");
            }
            foreach (var p in pesRetail.Where(x => x.SegType is PgsReader.TypePds or PgsReader.TypeEnd))
                Must(p.Dts is null, $"段 0x{p.SegType:X2}（PDS/END）不应写 DTS（零售盘不写）");

            var supSub2sup = Path.Combine(work, "X6_sub2sup.sup");
            File.WriteAllBytes(supSub2sup, Sup(
                (900000, 900000, PgsReader.TypePcs, 11), (900000, 900000, PgsReader.TypeWds, 9),
                (900000, 900000, PgsReader.TypeOds, 5), (900000, 900000, PgsReader.TypePds, 4),
                (900000, 900000, PgsReader.TypeEnd, 0)));
            var dstSub2sup = Path.Combine(work, "X6_sub2sup.m2ts");
            M2tsSplicer.Splice(src, dstSub2sup, pmtPid, new HashSet<ushort>(),
                new List<TrackSpec> { new() { Kind = TrackKind.Subtitle, Pid = subPid, Path = supSub2sup } }, 0);
            var pesSub = CollectPes(File.ReadAllBytes(dstSub2sup), subPid).Select(ParsePesHeader).ToList();
            foreach (var p in pesSub.Where(x => x.SegType is PgsReader.TypePcs or PgsReader.TypeWds or PgsReader.TypeOds))
            {
                Must(p.Dts is not null, $"sub2sup 式 SUP 的段 0x{p.SegType:X2} 应有合成 DTS");
                Must(p.Dts == 900000 - PgsRetailLead,
                     $"sub2sup 式（DTS=PTS）应回退到 PTS−5832={900000 - PgsRetailLead}，实际 {p.Dts}");
            }
        });

        c.Item("Z7 真实零售盘 PGS PES 实测规则：PDS/END 无 DTS，PCS/WDS/ODS 有 DTS 且早于 PTS", () =>
        {
            var clip = Path.Combine(KikiIsoBdmv, "STREAM", "00007.m2ts");
            if (!File.Exists(clip))
            {
                c.Skip("Z7 零售盘 PGS PES 实测", "未挂载 K: 零售盘（" + KikiIsoBdmv + "）");
                return;
            }
            var stats = ScanRealPgsPes(clip, new ushort[] { 0x1200, 0x1201, 0x1202 }, 80L * 1024 * 1024);
            Must(stats.Total >= 10, $"只读到 {stats.Total} 个 PGS PES，样本不足");
            Must(stats.ByType.ContainsKey(PgsReader.TypePcs) && stats.ByType[PgsReader.TypePcs].NoDts == 0,
                 "零售盘 PCS 必须都带 DTS");
            Must(stats.ByType.ContainsKey(PgsReader.TypeWds) && stats.ByType[PgsReader.TypeWds].NoDts == 0,
                 "零售盘 WDS 必须都带 DTS");
            Must(stats.ByType.TryGetValue(PgsReader.TypePds, out var pds) && pds.WithDts == 0,
                 "零售盘 PDS 必须只写 PTS（没有 DTS）");
            Must(stats.ByType.TryGetValue(PgsReader.TypeEnd, out var end) && end.WithDts == 0,
                 "零售盘 END 必须只写 PTS（没有 DTS）");
            foreach (var (type, s) in stats.ByType.Where(kv => kv.Key is PgsReader.TypePcs or PgsReader.TypeWds or PgsReader.TypeOds))
            {
                Must(s.MinLead is not null && s.MinLead >= 0, $"段 0x{type:X2} 的 DTS 应早于 PTS");
                Must(s.MaxLead is not null && s.MaxLead <= 20000,
                     $"段 0x{type:X2} 的 DTS 提前量最大 {s.MaxLead}，超出合理范围（≤20000）");
            }
        });
    }

    private sealed class PesProbe
    {
        public byte StreamId;
        public byte Flags1;
        public byte Flags2;
        public int HdrLen;
        public int PesLength;
        public int PayloadLength;
        public byte PtsMarker;
        public long Pts;
        public long? Dts;
        public byte SegType;
    }

    private static PesProbe ParsePesHeader(byte[] pes)
    {
        var p = new PesProbe
        {
            StreamId = pes[3],
            PesLength = (pes[4] << 8) | pes[5],
            Flags1 = pes[6],
            Flags2 = pes[7],
            HdrLen = pes[8],
            PtsMarker = pes[9],
        };
        bool hasPts = (p.Flags2 & 0x80) != 0;
        bool hasDts = (p.Flags2 & 0x40) != 0;
        if (hasPts) p.Pts = ReadTs33(pes, 9);
        if (hasDts) p.Dts = ReadTs33(pes, 14);
        int payload = pes.Length - 9 - p.HdrLen;
        p.PayloadLength = Math.Max(0, payload);
        p.SegType = payload > 0 ? pes[9 + p.HdrLen] : (byte)0;
        return p;
    }

    private static long ReadTs33(byte[] b, int o) =>
        ((long)((b[o] >> 1) & 0x07) << 30)
        | ((long)b[o + 1] << 22)
        | ((long)((b[o + 2] >> 1) & 0x7F) << 15)
        | ((long)b[o + 3] << 7)
        | ((long)(b[o + 4] >> 1) & 0x7F);

    /// <summary>按 SUP 记录格式（PG + PTS + DTS + type + size + payload）拼出多段 .sup。</summary>
    private static byte[] BuildSegmentedSup(params (long Pts, long Dts, byte Type, int Len)[] records)
    {
        using var ms = new MemoryStream();
        foreach (var (pts, dts, type, len) in records)
        {
            ms.Write("PG"u8);
            WriteBe32(ms, (uint)pts);
            WriteBe32(ms, (uint)dts);
            ms.WriteByte(type);
            ms.WriteByte((byte)(len >> 8));
            ms.WriteByte((byte)(len & 0xFF));
            for (int i = 0; i < len; i++) ms.WriteByte((byte)(0x40 + ((type + i) & 0x3F)));
        }
        return ms.ToArray();
    }

    private sealed class PgsTypeStat
    {
        public int WithDts;
        public int NoDts;
        public long? MinLead;
        public long? MaxLead;
    }

    private sealed class PgsRetailStats
    {
        public int Total;
        public Dictionary<byte, PgsTypeStat> ByType = new();
    }

    /// <summary>读真实 m2ts 的前 maxBytes 字节，统计 PGS PES 的 DTS 情况（只读）。</summary>
    private static PgsRetailStats ScanRealPgsPes(string m2tsPath, ushort[] pids, long maxBytes)
    {
        var stats = new PgsRetailStats();
        var want = new HashSet<ushort>(pids);
        using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var rec = new byte[RecordSize];
        var cur = new Dictionary<ushort, MemoryStream>();
        long read = 0;
        while (read < maxBytes && ReadFullCompat(fs, rec, RecordSize) == RecordSize)
        {
            read += RecordSize;
            if (rec[4] != 0x47) continue;
            ushort pid = (ushort)(((rec[5] & 0x1F) << 8) | rec[6]);
            if (!want.Contains(pid)) continue;
            bool pusi = (rec[5] & 0x40) != 0;
            int afc = (rec[7] >> 4) & 0x03;
            if (afc is 0 or 2) continue;
            int start = afc == 3 ? 9 + rec[8] : 8;
            if (start >= RecordSize) continue;
            if (pusi)
            {
                if (cur.TryGetValue(pid, out var prev) && prev.Length > 0)
                    FeedPgsPes(prev.ToArray(), stats);
                var ms = new MemoryStream(2048);
                ms.Write(rec, start, RecordSize - start);
                cur[pid] = ms;
            }
            else if (cur.TryGetValue(pid, out var ms))
            {
                ms.Write(rec, start, RecordSize - start);
            }
        }
        foreach (var (_, ms) in cur)
            if (ms.Length > 0) FeedPgsPes(ms.ToArray(), stats);
        return stats;
    }

    /// <summary>解析一个完整 PGS PES（从 00 00 01 BD 起）并累计 DTS 统计。</summary>
    private static void FeedPgsPes(byte[] pes, PgsRetailStats stats)
    {
        if (pes.Length < 14 || pes[0] != 0 || pes[1] != 0 || pes[2] != 1) return;
        if (pes[3] != 0xBD) return;
        int lenField = (pes[4] << 8) | pes[5];
        int total = lenField == 0 ? pes.Length : Math.Min(pes.Length, 6 + lenField);
        int flags2 = pes[7];
        int hdr = pes[8];
        int payloadOff = 9 + hdr;
        if (payloadOff + 3 > total) return;
        byte seg = pes[payloadOff];
        if (seg is not (PgsReader.TypePds or PgsReader.TypeOds or PgsReader.TypePcs or PgsReader.TypeWds or PgsReader.TypeEnd))
            return;
        int declared = (pes[payloadOff + 1] << 8) | pes[payloadOff + 2];
        int pesPayload = total - payloadOff;
        if (3 + declared != pesPayload) return;   // 只统计“一段一个 PES”的形态（零售 PG 的写法）

        long? dts = null;
        long pts = 0;
        bool hasPts = (flags2 & 0x80) != 0;
        bool hasDts = (flags2 & 0x40) != 0;
        if (hasPts) pts = ReadTs33(pes, 9);
        if (hasDts) dts = ReadTs33(pes, 14);

        if (!stats.ByType.TryGetValue(seg, out var s)) stats.ByType[seg] = s = new PgsTypeStat();
        stats.Total++;
        if (dts is null || !hasPts)
        {
            s.NoDts++;
        }
        else
        {
            s.WithDts++;
            long lead = pts - dts.Value;
            s.MinLead = s.MinLead is null ? lead : Math.Min(s.MinLead.Value, lead);
            s.MaxLead = s.MaxLead is null ? lead : Math.Max(s.MaxLead.Value, lead);
        }
    }

    /// <summary>按给定的起始 ATS 拼 192 字节记录（与 BuildM2ts 相同布局，但 ATS 从 startAts 起每包 +300）。</summary>
    private static byte[] BuildAtsSourceClip(ushort pmtPid, ushort videoPid, long startAts, int videoPackets)
    {
        var packets = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0000, true, BuildSyntheticPat(pmtPid)),
            (pmtPid, true, SynthPmtSection(videoPid, new[] { (videoPid, (byte)0x24) })),
        };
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
        var bytes = new byte[packets.Count * RecordSize];
        long ats = startAts;
        for (int i = 0; i < packets.Count; i++)
        {
            var (pid, pusi, payload) = packets[i];
            ats += 300;
            int o = i * RecordSize;
            bytes[o] = (byte)((ats >> 24) & 0x3F);
            bytes[o + 1] = (byte)(ats >> 16);
            bytes[o + 2] = (byte)(ats >> 8);
            bytes[o + 3] = (byte)ats;
            bytes[o + 4] = 0x47;
            bytes[o + 5] = (byte)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            bytes[o + 6] = (byte)(pid & 0xFF);
            bytes[o + 7] = (byte)(0x10 | (i & 0x0F));
            for (int k = 0; k < TsPayloadMax; k++)
                bytes[o + 8 + k] = k < payload.Length ? payload[k] : (byte)0xFF;
        }
        return bytes;
    }

    // ================================================================ Z8-Z10：LPCM 20bit / 多声道

    private static void RunCompat3Lpcm(Checklist c, string tempDir)
    {
        var work = Path.Combine(tempDir, "X_lpcm");
        Directory.CreateDirectory(work);

        c.Item("Z8 LPCM 20bit：WAV(20 valid bits) → 5ms 帧头 bits_code=2 / payload 按 24bit 口径 / 样本 3 字节小端→大端", () =>
        {
            const int channels = 2, bits = 20;
            int srcFrameBytes = 240 * channels * 3;          // 5 ms：240 样本 × 2ch × 3 字节容器
            const int frames = 5;
            var pcm = new byte[srcFrameBytes * frames];
            // 20-bit 有效位在 24-bit 容器的高 20 位（WAVE_FORMAT_EXTENSIBLE 约定），小端存放
            for (int s = 0; s < 240 * frames; s++)
                for (int ch = 0; ch < channels; ch++)
                {
                    int v20 = (s * 131 + ch * 50021) & 0xFFFFF;
                    int v24 = v20 << 4;
                    int off = (s * channels + ch) * 3;
                    pcm[off] = (byte)v24;
                    pcm[off + 1] = (byte)(v24 >> 8);
                    pcm[off + 2] = (byte)(v24 >> 16);
                }
            var wav = Path.Combine(work, "X8_20bit.wav");
            WriteTestWav(wav, channels, 48000, 24, validBits: bits, pcm, extensible: true);

            var lp = LpcmFile.Load(wav);
            Must(lp.BitDepth == 20, $"BitDepth={lp.BitDepth}，应为 20（按 WAVE_FORMAT_EXTENSIBLE 的 valid_bits）");
            Must(lp.BytesPerSample == 3, $"BytesPerSample={lp.BytesPerSample}，20bit 在容器里按 3 字节");
            Must(lp.FrameDataBytes == 1440, $"FrameDataBytes={lp.FrameDataBytes}，20bit 按 24bit 口径应为 1440");
            Must(lp.FrameCount == frames, $"FrameCount={lp.FrameCount}，应为 {frames}");

            using var fs = File.OpenRead(wav);
            var payload = lp.ReadFrame(fs, 0);
            Must(payload.Length == 4 + 1440, $"帧载荷 {payload.Length} ≠ 4+1440");
            Must(payload[0] == 0x05 && payload[1] == 0xA0, $"帧头 payload_size={(payload[0] << 8) | payload[1]:X}，应为 05A0（24bit 口径）");
            Must(payload[2] == 0x31, $"帧头 ch/sr=0x{payload[2]:X2}，2ch/48k 应为 0x31");
            Must((payload[3] >> 6) == 2, $"帧头 bits_code={payload[3] >> 6}，20bit 应为 2（(20−12)/4）");

            // 逐样本：BD 是 3 字节大端（与 tsMuxeR convertWavToPCM 一样只做 3 字节翻转）
            for (int k = 0; k < 6; k++)
            {
                int s = k == 5 ? 239 : k;                     // 首帧内取几个样本（含最后一个）
                for (int ch = 0; ch < channels; ch++)
                {
                    int srcOff = (s * channels + ch) * 3;
                    int dstOff = 4 + (s * channels + ch) * 3;
                    Must(payload[dstOff] == pcm[srcOff + 2]
                         && payload[dstOff + 1] == pcm[srcOff + 1]
                         && payload[dstOff + 2] == pcm[srcOff],
                         $"20bit 样本 s={s} ch={ch} 未按 3 字节翻转（大端）");
                }
            }
            // 位深代码回归：16bit=1、24bit=3
            var wav16 = Path.Combine(work, "X8_16bit.wav");
            WriteTestWav(wav16, 2, 48000, 16, 0, new byte[240 * 2 * 2], extensible: false);
            using var fs16 = File.OpenRead(wav16);
            var lp16 = LpcmFile.Load(wav16);
            var p16 = lp16.ReadFrame(fs16, 0);
            Must((p16[3] >> 6) == 1, $"16bit 的 bits_code 应为 1，实际 {p16[3] >> 6}");
            var wav24 = Path.Combine(work, "X8_24bit.wav");
            WriteTestWav(wav24, 2, 48000, 24, 0, new byte[240 * 2 * 3], extensible: false);
            using var fs24 = File.OpenRead(wav24);
            var lp24 = LpcmFile.Load(wav24);
            var p24 = lp24.ReadFrame(fs24, 0);
            Must((p24[3] >> 6) == 3, $"24bit 的 bits_code 应为 3，实际 {p24[3] >> 6}");
        });

        c.Item("Z9 LPCM 6/7/8 声道重排：BD 顺序 = tsMuxeR/FFmpeg 的 pcm_bluray 映射，奇数声道末尾补零", () =>
        {
            // 源 WAV 通道顺序（Blu-ray/tsMuxeR 默认）：6ch = FL FR FC LFE BL BR；
            // 7ch = FL FR FC BL BR SL SR；8ch = FL FR FC LFE BL BR SL SR（同 tsMuxeR decodeWaveHeader 的默认值）
            (int Ch, int[] BdOrder, int ChIndex, int Padded)[] cases =
            {
                (6, new[] { 0, 1, 2, 4, 5, 3 }, 9, 6),
                (7, new[] { 0, 1, 2, 5, 3, 4, 6 }, 10, 8),
                (8, new[] { 0, 1, 2, 6, 4, 5, 7, 3 }, 11, 8),
            };
            foreach (var (ch, bdOrder, chIndex, padded) in cases)
            {
                int srcFrameBytes = 240 * ch * 3;
                var pcm = new byte[srcFrameBytes];
                for (int s = 0; s < 240; s++)
                    for (int c = 0; c < ch; c++)
                    {
                        int v = ((c + 1) << 16) | ((s * 7 + c) & 0xFFFF);   // 每个声道可区分
                        int off = (s * ch + c) * 3;
                        pcm[off] = (byte)v;
                        pcm[off + 1] = (byte)(v >> 8);
                        pcm[off + 2] = (byte)(v >> 16);
                    }
                var wav = Path.Combine(work, $"X9_{ch}ch.wav");
                WriteTestWav(wav, ch, 48000, 24, 0, pcm, extensible: true, channelMask: ch == 8 ? 0x63F : ch == 6 ? 0x3F : 0);
                var lp = LpcmFile.Load(wav);
                Must(lp.PaddedChannels == padded, $"{ch}ch 补零后应为 {padded} 声道，实际 {lp.PaddedChannels}");
                Must(lp.FrameDataBytes == 240 * padded * 3, $"{ch}ch 的 FrameDataBytes={lp.FrameDataBytes} ≠ {240 * padded * 3}");
                using var fs = File.OpenRead(wav);
                var payload = lp.ReadFrame(fs, 0);
                Must(payload[2] >> 4 == chIndex, $"{ch}ch 的 channel_assignment={payload[2] >> 4}，应为 {chIndex}");
                for (int c = 0; c < padded; c++)
                {
                    int dstOff = 4 + c * 3;
                    if (c < bdOrder.Length)
                    {
                        int srcCh = bdOrder[c];
                        int srcOff = srcCh * 3;
                        Must(payload[dstOff] == pcm[srcOff + 2] && payload[dstOff + 1] == pcm[srcOff + 1]
                             && payload[dstOff + 2] == pcm[srcOff],
                             $"{ch}ch 的 BD 声道 {c} 应来自源声道 {srcCh}（重排表不符）");
                    }
                    else
                    {
                        Must(payload[dstOff] == 0 && payload[dstOff + 1] == 0 && payload[dstOff + 2] == 0,
                             $"{ch}ch 的第 {c} 个补零声道不是全零");
                    }
                }
            }
        });

        c.Item("Z10 ffmpeg 回环（找不到 ffmpeg 时跳过）：注入 LPCM 后 pcm_bluray 解码 = 源 WAV（2/6/7/8 声道 24bit）", () =>
        {
            var ffmpeg = FfmpegTool.Find("ffmpeg");
            if (ffmpeg == null)
            {
                c.Skip("Z10 LPCM ffmpeg 解码回环", "找不到 ffmpeg");
                return;
            }
            foreach (var ch in new[] { 2, 6, 7, 8 })
            {
                var tag = $"X10_{ch}ch";
                int srcFrameBytes = 240 * ch * 3;
                var pcm = new byte[srcFrameBytes * 20];      // 100 ms
                for (int s = 0; s < 240 * 20; s++)
                    for (int c = 0; c < ch; c++)
                    {
                        int v = ((c + 1) << 16) | ((s * 13 + c) & 0xFFFF);
                        int off = (s * ch + c) * 3;
                        pcm[off] = (byte)v;
                        pcm[off + 1] = (byte)(v >> 8);
                        pcm[off + 2] = (byte)(v >> 16);
                    }
                var wav = Path.Combine(work, tag + ".wav");
                WriteTestWav(wav, ch, 48000, 24, 0, pcm, extensible: true,
                             channelMask: ch == 8 ? 0x63F : ch == 7 ? 0x637 : ch == 6 ? 0x3F : 0x3);
                var src = Path.Combine(work, tag + "_src.m2ts");
                var dst = Path.Combine(work, tag + "_dst.m2ts");
                File.WriteAllBytes(src, BuildTrueHdOnlySourceClip(0x0100, 40));
                M2tsSplicer.Splice(src, dst, 0x0100, new HashSet<ushort>(),
                    new List<TrackSpec> { new() { Kind = TrackKind.Audio, Pid = 0x1100, Path = wav } }, 0);
                var raw = Path.Combine(work, tag + ".raw");
                if (File.Exists(raw)) File.Delete(raw);
                var r = FfmpegTool.Run(ffmpeg, new[]
                {
                    "-v", "error", "-i", dst, "-map", "0:a:0", "-f", "s32le", "-c:a", "pcm_s32le", "-y", raw,
                });
                Must(r.ExitCode == 0 && File.Exists(raw),
                     $"{ch}ch：ffmpeg 解码失败（exit={r.ExitCode}）：{Flatten(r.StdErr)}");
                var decoded = File.ReadAllBytes(raw);
                int wantBytes = 240 * 20 * ch * 4;
                Must(decoded.Length >= wantBytes,
                     $"{ch}ch：ffmpeg 解出 {decoded.Length} 字节，至少应有 {wantBytes}");
                // ffmpeg 的 pcm_bluray 会把 BD 顺序映射回 WAV 标准顺序；与源 WAV 逐样本比（s32 = s24<<8）
                int mismatches = 0;
                string firstDiff = "";
                for (int s = 0; s < 240 * 20 && mismatches < 5; s++)
                    for (int c = 0; c < ch; c++)
                    {
                        int soff = (s * ch + c) * 3;
                        int srcVal = pcm[soff] | (pcm[soff + 1] << 8) | (pcm[soff + 2] << 16);
                        // WAV 通道 c 在解码输出的位置：ffmpeg 解码后仍是 WAV 标准顺序（声道数与源相同）
                        int doff = (s * ch + c) * 4;
                        int dec = BitConverter.ToInt32(decoded, doff) >> 8;
                        if (dec != srcVal)
                        {
                            if (mismatches == 0)
                                firstDiff = $"s={s} ch={c} 源={srcVal:X6} 解码={dec:X6}";
                            mismatches++;
                        }
                    }
                Must(mismatches == 0, $"{ch}ch：ffmpeg 解码样本与源 WAV 不一致：{firstDiff}");
            }
        });

        c.Item("Z11 LPCM 20bit 全链路：注入后独立重组 PES 逐样本比对（不复用 LpcmFile.ReadFrame）+ PMT ES_info/CRC", () =>
        {
            const ushort pmtPid = 0x0100, newPid = 0x1107;
            const int channels = 2, frames = 20, samplesPerFrame = 240, container = 3;
            const int frameDataBytes = samplesPerFrame * channels * container;   // 1440（20bit 按 24bit 容器）
            const int srcFrameBytes = frameDataBytes;
            var pcm = new byte[srcFrameBytes * frames];
            for (int s = 0; s < samplesPerFrame * frames; s++)
                for (int ch = 0; ch < channels; ch++)
                {
                    int v20 = (s * 131 + ch * 50021) & 0xFFFFF;          // 20bit 有效值
                    int v24 = v20 << 4;                                  // 左对齐进 24bit 容器（低 4 位为 0）
                    int off = (s * channels + ch) * 3;
                    pcm[off] = (byte)v24;
                    pcm[off + 1] = (byte)(v24 >> 8);
                    pcm[off + 2] = (byte)(v24 >> 16);
                }
            var wav = Path.Combine(work, "X11_20bit.wav");
            WriteTestWav(wav, channels, 48000, 24, validBits: 20, pcm, extensible: true, channelMask: 0x3);
            var lp = LpcmFile.Load(wav);
            Must(lp.BitDepth == 20 && lp.BytesPerSample == 3 && lp.FrameCount == frames,
                 $"20bit WAV 解析：bits={lp.BitDepth} bytes={lp.BytesPerSample} frames={lp.FrameCount}");

            var src = Path.Combine(work, "X11_src.m2ts");
            var dst = Path.Combine(work, "X11_dst.m2ts");
            File.WriteAllBytes(src, BuildTrueHdOnlySourceClip(pmtPid, 40));
            var res = M2tsSplicer.Splice(src, dst, pmtPid, new HashSet<ushort>(),
                new List<TrackSpec> { new() { Kind = TrackKind.Audio, Pid = newPid, Path = wav } }, 0);
            Must(res.InsertedAudioFrames == frames,
                 $"20bit 注入帧数 {res.InsertedAudioFrames} ≠ {frames}（{Flatten(res.Message)}）");
            Must(res.Message.Contains("未在零售真盘验证", StringComparison.Ordinal),
                 "20bit 的注入消息里缺“未在零售真盘验证”提示：" + Flatten(res.Message));

            // ---- 独立重组：192 字节记录 → TS → PES（不经 LpcmFile.ReadFrame，也不经 M2tsSplicer 的内部类） ----
            var pesList = CollectPesRaw(dst, newPid);
            Must(pesList.Count == frames, $"独立重组的 PES 数 {pesList.Count} ≠ {frames}");
            for (int i = 0; i < pesList.Count; i++)
            {
                var pes = pesList[i];
                int wantPesLen = 3 + 5 + 4 + frameDataBytes;                 // PES_packet_length = 1452
                Must(pes.Length == 6 + wantPesLen, $"PES#{i} 总长 {pes.Length} ≠ {6 + wantPesLen}");
                Must(pes[0] == 0 && pes[1] == 0 && pes[2] == 1 && pes[3] == 0xBD,
                     $"PES#{i} 起始码/stream_id 不对：{pes[0]:X2} {pes[1]:X2} {pes[2]:X2} {pes[3]:X2}");
                int plen = (pes[4] << 8) | pes[5];
                Must(plen == wantPesLen, $"PES#{i} PES_packet_length={plen} ≠ {wantPesLen}");
                Must(pes[6] == 0x84 && pes[7] == 0x80 && pes[8] == 5,
                     $"PES#{i} flags1/2/header_len = {pes[6]:X2}/{pes[7]:X2}/{pes[8]}，应为 84/80/5");
                long pts = ((long)((pes[9] >> 1) & 0x07) << 30)
                           | ((long)pes[10] << 22)
                           | ((long)((pes[11] >> 1) & 0x7F) << 15)
                           | ((long)pes[12] << 7)
                           | ((long)(pes[13] >> 1) & 0x7F);
                Must(pts == i * 450L, $"PES#{i} PTS={pts} ≠ {i * 450}（5ms = 450 tick）");

                int h = 14;
                Must(pes[h] == 0x05 && pes[h + 1] == 0xA0,
                     $"PES#{i} LPCM 帧头 payload_size={pes[h]:X2}{pes[h + 1]:X2}，20bit 应为 05 A0（24bit 容器口径）");
                Must(pes[h + 2] == 0x31, $"PES#{i} LPCM 帧头 ch/sr=0x{pes[h + 2]:X2}，2ch/48k 应为 0x31");
                Must(pes[h + 3] == 0x80,
                     $"PES#{i} LPCM 帧头 bits 字节=0x{pes[h + 3]:X2}，20bit（code=2）应为 0x80");

                // 逐样本：BD 大端 3 字节容器 = WAV 小端 3 字节容器翻转（20bit 左对齐在 24bit 容器里，原样搬运）
                bool same = true;
                string diff = "";
                for (int s = 0; s < samplesPerFrame && same; s++)
                    for (int ch = 0; ch < channels && same; ch++)
                    {
                        int so = i * srcFrameBytes + (s * channels + ch) * 3;
                        int po = h + 4 + (s * channels + ch) * 3;
                        if (pes[po] != pcm[so + 2] || pes[po + 1] != pcm[so + 1] || pes[po + 2] != pcm[so])
                        {
                            same = false;
                            diff = $"帧{i} 样本{s} ch{ch}：BD={pes[po]:X2}{pes[po + 1]:X2}{pes[po + 2]:X2} "
                                 + $"WAV={pcm[so + 2]:X2}{pcm[so + 1]:X2}{pcm[so]:X2}";
                        }
                    }
                Must(same, $"20bit 逐样本比对失败：{diff}");
            }

            // ---- 独立 PMT 校验：stream_type 0x80 + 10 字节 HDMV LPCM ES_info（20bit → 末字节 0xBF）+ CRC ----
            var pmt = FindPmtRaw(File.ReadAllBytes(dst), pmtPid);
            Must(pmt != null, "独立解析：输出 m2ts 里找不到 PMT");
            var pmtSec = pmt!;
            uint wantCrc = MpegCrc32(pmtSec.AsSpan(0, pmtSec.Length - 4));
            uint gotCrc = ((uint)pmtSec[^4] << 24) | ((uint)pmtSec[^3] << 16) | ((uint)pmtSec[^2] << 8) | pmtSec[^1];
            Must(wantCrc == gotCrc, $"PMT CRC32 不符：算得 {wantCrc:X8}，文件里 {gotCrc:X8}");
            int progInfoLen = ((pmtSec[10] & 0x0F) << 8) | pmtSec[11];
            int esStart = 12 + progInfoLen;
            int bodyEnd = 3 + (((pmtSec[1] & 0x0F) << 8) | pmtSec[2]) - 4;
            bool foundPid = false;
            for (int p = esStart; p + 5 <= bodyEnd;)
            {
                int pid = ((pmtSec[p + 1] & 0x1F) << 8) | pmtSec[p + 2];
                int infoLen = ((pmtSec[p + 3] & 0x0F) << 8) | pmtSec[p + 4];
                if (pid == newPid)
                {
                    foundPid = true;
                    Must(pmtSec[p] == 0x80, $"PMT 里 0x{newPid:X4} 的 stream_type=0x{pmtSec[p]:X2}，LPCM 应为 0x80");
                    var want = new byte[] { 0x05, 0x08, 0x48, 0x44, 0x4D, 0x56, 0xFF, 0x80, 0x31, 0xBF };
                    Must(infoLen == want.Length, $"20bit LPCM ES_info_length={infoLen} ≠ {want.Length}");
                    for (int k = 0; k < want.Length; k++)
                        Must(pmtSec[p + 5 + k] == want[k],
                             $"20bit LPCM ES_info 第 {k} 字节=0x{pmtSec[p + 5 + k]:X2} ≠ 0x{want[k]:X2}");
                    break;
                }
                p += 5 + infoLen;
            }
            Must(foundPid, $"PMT 里没有新增的 PID 0x{newPid:X4}");
        });

        c.Item("Z12 LPCM 未验证规格提示：20bit / ≥7 声道给 ⚠ 提示，已验证的 16/24bit 2/6 声道不误报", () =>
        {
            var p16 = Path.Combine(work, "X12_16b2ch.wav");
            WriteTestWav(p16, 2, 48000, 16, 0, new byte[240 * 2 * 2], extensible: false);
            var lp16 = LpcmFile.Load(p16);
            Must(!lp16.IsUnverifiedSpec && lp16.UnverifiedWarnings.Length == 0 && lp16.UnverifiedShortWarning == null,
                 "16bit/2ch 是零售实测规格，不应误报未验证提示");

            var p24 = Path.Combine(work, "X12_24b6ch.wav");
            WriteTestWav(p24, 6, 48000, 24, 0, new byte[240 * 6 * 3], extensible: true, channelMask: 0x3F);
            var lp24 = LpcmFile.Load(p24);
            Must(!lp24.IsUnverifiedSpec && lp24.UnverifiedWarnings.Length == 0,
                 "24bit/6ch 是零售实测规格，不应误报未验证提示");

            var p20 = Path.Combine(work, "X12_20b2ch.wav");
            WriteTestWav(p20, 2, 48000, 24, validBits: 20, new byte[240 * 2 * 3], extensible: true, channelMask: 0x3);
            var lp20 = LpcmFile.Load(p20);
            Must(lp20.IsUnverifiedSpec && lp20.UnverifiedWarnings.Length == 1,
                 $"20bit/2ch 应给 1 条提示，实际 {lp20.UnverifiedWarnings.Length}");
            string w20 = lp20.UnverifiedWarnings[0];
            Must(w20.StartsWith("⚠ ", StringComparison.Ordinal), "20bit 提示应以 ⚠ 开头：" + w20);
            Must(w20.Contains("20bit") && w20.Contains("零售真盘") && w20.Contains("试听关键段落"),
                 "20bit 提示缺关键措辞（20bit / 零售真盘 / 试听关键段落）：" + w20);
            Must(lp20.UnverifiedShortWarning?.Contains("20bit") == true, "20bit 短提示缺失");

            var p8 = Path.Combine(work, "X12_24b8ch.wav");
            WriteTestWav(p8, 8, 48000, 24, 0, new byte[240 * 8 * 3], extensible: true, channelMask: 0x63F);
            var lp8 = LpcmFile.Load(p8);
            Must(lp8.UnverifiedWarnings.Length == 1 && lp8.UnverifiedWarnings[0].Contains("8 声道"),
                 "8 声道应给 1 条含“8 声道”的提示");
            Must(lp8.UnverifiedWarnings[0].Contains("零售真盘") && lp8.UnverifiedWarnings[0].Contains("试听关键段落"),
                 "8 声道提示缺关键措辞：" + lp8.UnverifiedWarnings[0]);

            var p20s = Path.Combine(work, "X12_20b8ch.wav");
            WriteTestWav(p20s, 8, 48000, 24, validBits: 20, new byte[240 * 8 * 3], extensible: true, channelMask: 0x63F);
            var lp20s = LpcmFile.Load(p20s);
            Must(lp20s.UnverifiedWarnings.Length == 2,
                 $"20bit + 8 声道应给 2 条提示，实际 {lp20s.UnverifiedWarnings.Length}");
            Must(lp20s.UnverifiedShortWarning?.Contains("20bit") == true
                 && lp20s.UnverifiedShortWarning!.Contains("8 声道"),
                 "20bit + 8 声道的短提示应同时包含两者：" + lp20s.UnverifiedShortWarning);
        });
    }

    // ================================================================ Z11 用的独立解析（不复用 LpcmFile / M2tsSplicer 的代码）

    /// <summary>
    /// 独立重组的 PES 列表：192 字节记录 = 4 字节 ATS + 188 字节 TS。
    /// PES 的 PUSI 载荷直接以 PES 起始码开始（pointer_field 只用于 PSI；零售 m2ts / ffmpeg / tsMuxeR 一致）。
    /// </summary>
    private static List<byte[]> CollectPesRaw(string path, ushort pid)
    {
        var bytes = File.ReadAllBytes(path);
        var list = new List<byte[]>();
        List<byte>? cur = null;
        for (int off = 0; off + 192 <= bytes.Length; off += 192)
        {
            if (bytes[off + 4] != 0x47) throw new CheckFailed($"m2ts 记录 {off / 192} 的同步字节=0x{bytes[off + 4]:X2}");
            var p = bytes.AsSpan(off + 4, 188);
            if ((((p[1] & 0x1F) << 8) | p[2]) != pid) continue;
            bool pusi = (p[1] & 0x40) != 0;
            int afc = (p[3] >> 4) & 3;
            int po = 4;
            if ((afc & 2) != 0) po += 1 + p[4];
            if ((afc & 1) == 0) continue;
            if (pusi)
            {
                if (cur != null) list.Add(cur.ToArray());
                cur = new List<byte>();
            }
            if (cur == null) throw new CheckFailed("PES 续包出现在起始包之前");
            for (int k = po; k < 188; k++) cur.Add(p[k]);
        }
        if (cur != null) list.Add(cur.ToArray());
        return list;
    }

    /// <summary>独立解析 PMT section（PID 的 PUSI 包 → pointer_field → 跨包拼接；返回含 CRC 的完整 section）。</summary>
    private static byte[]? FindPmtRaw(byte[] bytes, ushort pmtPid)
    {
        for (int off = 0; off + 192 <= bytes.Length; off += 192)
        {
            if (bytes[off + 4] != 0x47) continue;
            var p = bytes.AsSpan(off + 4, 188);
            if ((((p[1] & 0x1F) << 8) | p[2]) != pmtPid || (p[1] & 0x40) == 0) continue;
            int afc = (p[3] >> 4) & 3;
            int po = 4;
            if ((afc & 2) != 0) po += 1 + p[4];
            if ((afc & 1) == 0) continue;
            int start = po + 1 + p[po];              // PSI 才有 pointer_field
            var sec = new List<byte>();
            for (int k = start; k < 188; k++) sec.Add(p[k]);
            if (sec.Count < 3) continue;
            int need = 3 + (((sec[1] & 0x0F) << 8) | sec[2]);
            for (int off2 = off + 192; sec.Count < need && off2 + 192 <= bytes.Length; off2 += 192)
            {
                if (bytes[off2 + 4] != 0x47) continue;
                var q = bytes.AsSpan(off2 + 4, 188);
                if ((((q[1] & 0x1F) << 8) | q[2]) != pmtPid || (q[1] & 0x40) != 0) continue;
                int afc2 = (q[3] >> 4) & 3;
                int po2 = 4;
                if ((afc2 & 2) != 0) po2 += 1 + q[4];
                if ((afc2 & 1) == 0) continue;
                for (int k = po2; k < 188 && sec.Count < need; k++) sec.Add(q[k]);
            }
            if (sec.Count < need) return null;
            return sec.GetRange(0, need).ToArray();
        }
        return null;
    }

    // ================================================================ LPCM 测试用 WAV

    /// <summary>
    /// 写测试用 WAV：extensible=true 时写 WAVE_FORMAT_EXTENSIBLE（cbSize=22 + valid_bits + channelMask），
    /// 否则写普通 PCM（formatTag=1）。数据按原样写入（小端 3 字节容器）。
    /// </summary>
    private static void WriteTestWav(string path, int channels, int sampleRate, int containerBits, int validBits,
                                     byte[] pcm, bool extensible, long channelMask = 0)
    {
        int blockAlign = channels * containerBits / 8;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        void U16(int v) { fs.WriteByte((byte)v); fs.WriteByte((byte)(v >> 8)); }
        void U32(uint v) { fs.WriteByte((byte)v); fs.WriteByte((byte)(v >> 8)); fs.WriteByte((byte)(v >> 16)); fs.WriteByte((byte)(v >> 24)); }
        fs.Write("RIFF"u8);
        U32((uint)(36 + (extensible ? 24 : 0) + pcm.Length));
        fs.Write("WAVE"u8);
        fs.Write("fmt "u8);
        U32((uint)(extensible ? 40 : 16));
        U16(extensible ? 0xFFFE : 1);
        U16(channels);
        U32((uint)sampleRate);
        U32((uint)(sampleRate * blockAlign));
        U16(blockAlign);
        U16(containerBits);
        if (extensible)
        {
            U16(22);
            U16(validBits == 0 ? containerBits : validBits);
            U32((uint)channelMask);
            fs.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
        }
        fs.Write("data"u8);
        U32((uint)pcm.Length);
        fs.Write(pcm, 0, pcm.Length);
    }
}
