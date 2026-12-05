using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 自检套件【AC】组：轨道提取保存（<see cref="TrackExtractor"/>）。
///   AC1 PGS：合成 3 个显示集（PCS/WDS/PDS/ODS/END，各段独立 PES）→ 提取 SUP →
///       PgsReader 回读显示集/段数一致、每段字节与源 PES 载荷逐字节相同、PTS/DTS 不变；
///   AC2 AC-3：合成静音 AC-3 → 提取裸流 → Ac3File 帧数一致、整文件逐字节相同；
///   AC3 DTS-HD：合成 DTS 核心帧 + EXSS 扩展帧（每 AU 两个 PES）→ 提取 .dtshd →
///       DtsFile 识别 DTSHDHDR 容器、AU / 核心 / 扩展帧数一致、STRMDATA 声明长度 == 裸流字节；
///   AC4 TrueHD：合成 TrueHD AU（首帧带零售盘 major sync）+ 同一 PID 的 AC-3 伴轨（0F 81 76）→
///       提取 .thd → TrueHdFile 解析帧数 / major sync CRC 全过 / 参数一致，且伴轨字节被剔除；
///   AC5 LPCM：合成 6ch/24bit WAV → 按 LpcmFile.ReadFrame 的 Blu-ray 口径封 PES → 提取 WAV →
///       头字段正确、帧数/样本数一致、字节序与声道顺序还原后与源 WAV 逐字节相同；
///   AC6 时间范围：只取中间 3 帧 → 帧数恰为 3、首末 PTS 正确、EndPts 不含；
///   AC7 DetectKind：PMT 识别 + 无 PMT 时按流头嗅探（PGS/AC-3/DTS-HD/TrueHD/LPCM/AVC/HEVC）；
///   AC8 命令行接线：--extract-pid 子进程跑合成 m2ts → 退出码 0、报告含类型与结论。
/// 全部为合成数据（不依赖真实盘、不调用 ffmpeg）；临时文件在 %TEMP%\bdtool_selftest 下。
/// </summary>
public static partial class SelfTest
{
    private static void RunTrackExtract(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【AC】轨道提取保存（TrackExtractor：PGS/AC-3/DTS-HD/TrueHD/LPCM/视频 + 时间剪辑 + 类型识别）");
        var work = Path.Combine(tempDir, "AC_extract");
        try
        {
            Directory.CreateDirectory(work);
        }
        catch (Exception ex)
        {
            c.Skip("AC1-AC8 轨道提取", "无法写临时目录：" + ex.Message);
            return;
        }

        RunExtractPgs(c, work);
        RunExtractAc3(c, work);
        RunExtractDtsHd(c, work);
        RunExtractTrueHd(c, work);
        RunExtractLpcm(c, work);
        RunExtractRange(c, work);
        RunExtractDetectKind(c, work);
        RunExtractCli(c, work);
    }

    // ================================================================ AC1 PGS

    private static void RunExtractPgs(Checklist c, string work)
    {
        const ushort pid = 0x1200;
        var m2ts = Path.Combine(work, "AC_pgs.m2ts");
        var sup = Path.Combine(work, "AC_pgs.sup");
        var expected = new List<(byte Type, long Pts, long Dts, byte[] Seg)>();

        try
        {
            var packets = new List<(ushort, bool, byte[])>();
            void AddSet(long pts, params (byte Type, byte[] Data)[] segs)
            {
                foreach (var (type, data) in segs)
                {
                    var seg = new byte[3 + data.Length];
                    seg[0] = type;
                    seg[1] = (byte)(data.Length >> 8);
                    seg[2] = (byte)data.Length;
                    Buffer.BlockCopy(data, 0, seg, 3, data.Length);
                    // 零售 PGS 的 PES 时间戳：PCS/WDS/ODS 带 PTS+DTS（DTS = PTS-5832），PDS/END 只带 PTS
                    bool withDts = type is PgsReader.TypePcs or PgsReader.TypeWds or PgsReader.TypeOds;
                    long dts = withDts ? pts - 5832 : -1;
                    AcAddPes(packets, pid, AcPes(0xBD, pts, dts, seg));
                    expected.Add((type, pts, withDts ? dts : 0, seg));
                }
            }

            var pcs = AcPgsPcs(objectId: 1, PgsCompositionState.EpochStart, paletteUpdate: false, paletteId: 0);
            var pds = AcPgsPds(paletteId: 0, version: 1);
            var ods = AcPgsOds(objectId: 1, payloadSize: 16);
            var wds = AcPgsWds();
            AddSet(900000, (PgsReader.TypePcs, pcs), (PgsReader.TypePds, pds), (PgsReader.TypeOds, ods), (PgsReader.TypeEnd, Array.Empty<byte>()));
            AddSet(990000, (PgsReader.TypePcs, AcPgsPcs(1, PgsCompositionState.Normal, paletteUpdate: true, paletteId: 0)),
                   (PgsReader.TypePds, AcPgsPds(0, 2)), (PgsReader.TypeEnd, Array.Empty<byte>()));
            AddSet(1080000, (PgsReader.TypePcs, AcPgsPcs(1, PgsCompositionState.Normal, paletteUpdate: false, paletteId: 0)),
                   (PgsReader.TypeWds, wds), (PgsReader.TypeOds, ods), (PgsReader.TypeEnd, Array.Empty<byte>()));

            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC1 PGS 提取", "无法写合成素材：" + ex.Message);
            return;
        }

        c.Item("AC1 PGS 提取：3 个显示集（含 WDS/PDS/ODS）→ SUP 段数/字节/PTS/DTS 与盘上 PES 完全一致", () =>
        {
            var r = TrackExtractor.Extract(m2ts, 0x1200, ExtractKind.Subtitle, sup);
            Must(File.Exists(sup), "没有生成 SUP 输出文件");
            Must(r.PesCount == expected.Count, $"处理 PES 数 {r.PesCount} ≠ 期望 {expected.Count}");
            Must(r.Units == 3, $"显示集数 {r.Units} ≠ 3");

            var recs = ReadSupRecords(File.ReadAllBytes(sup));
            Must(recs.Count == expected.Count, $"SUP 段数 {recs.Count} ≠ 期望 {expected.Count}");
            for (int i = 0; i < recs.Count; i++)
            {
                var (pts, dts, type, seg) = recs[i];
                var e = expected[i];
                Must(type == e.Type, $"段#{i + 1} 类型 0x{type:X2} ≠ 期望 0x{e.Type:X2}");
                Must(pts == e.Pts, $"段#{i + 1} PTS {pts} ≠ 期望 {e.Pts}");
                Must(dts == e.Dts, $"段#{i + 1} DTS {dts} ≠ 期望 {e.Dts}");
                Must(seg.AsSpan().SequenceEqual(e.Seg), $"段#{i + 1} 段字节与源 PES 载荷不一致");
            }

            var doc = PgsReader.ReadDisplaySets(sup, out var warnings);
            Must(doc.Count == 3, $"PGS 回读显示集 {doc.Count} ≠ 3");
            Must(warnings.Count == 0, "PGS 回读有警告：" + Flatten(string.Join("；", warnings.Take(4))));
            var supInfo = SupFile.Load(sup);
            Must(supInfo.Valid, "SupFile 回读判为无效：" + Flatten(string.Join("；", supInfo.Warnings)));
            Must(supInfo.Width == 1920 && supInfo.Height == 1080, $"回读分辨率 {supInfo.ResolutionText} ≠ 1920×1080");
            Must(supInfo.SegmentCount == expected.Count, $"SupFile 段数 {supInfo.SegmentCount} ≠ {expected.Count}");
        });
    }

    /// <summary>PCS 载荷（19 字节：1920×1080 / 23.976 / 1 个 composition object）。</summary>
    private static byte[] AcPgsPcs(int objectId, PgsCompositionState state, bool paletteUpdate, int paletteId)
    {
        var d = new byte[19];
        d[0] = 0x07; d[1] = 0x80;             // video_width  = 1920
        d[2] = 0x04; d[3] = 0x38;             // video_height = 1080
        d[4] = 0x10;                          // frame_rate   = 1 → 23.976
        d[5] = 0x00; d[6] = 0x01;             // composition_number
        d[7] = (byte)state;
        d[8] = (byte)(paletteUpdate ? 0x80 : 0x00);
        d[9] = (byte)paletteId;
        d[10] = 0x01;                         // 1 个 composition_object
        d[11] = 0x00; d[12] = (byte)objectId; // object_id
        return d;
    }

    /// <summary>PDS 载荷（palette_id + version + 3 项 5 字节调色板）。</summary>
    private static byte[] AcPgsPds(int paletteId, int version)
    {
        var d = new byte[2 + 3 * 5];
        d[0] = (byte)paletteId;
        d[1] = (byte)version;
        for (int i = 0; i < 3; i++)
        {
            d[2 + i * 5] = (byte)i;           // index
            d[3 + i * 5] = (byte)(16 + i * 32);
            d[4 + i * 5] = 128;
            d[5 + i * 5] = 128;
            d[6 + i * 5] = (byte)(255 - i * 60);
        }
        return d;
    }

    /// <summary>ODS 载荷（单分片 first+last，1920×1080 对象，数据为可识别的填充字节）。</summary>
    private static byte[] AcPgsOds(int objectId, int payloadSize)
    {
        var d = new byte[4 + 3 + 2 + 2 + payloadSize];
        d[0] = 0x00; d[1] = (byte)objectId;
        d[2] = 0x00;                          // object_version
        d[3] = 0xC0;                          // first_in_seq + last_in_seq
        int dataLen = payloadSize;
        d[4] = (byte)(dataLen >> 16); d[5] = (byte)(dataLen >> 8); d[6] = (byte)dataLen;
        d[7] = 0x07; d[8] = 0x80;             // object_width  = 1920
        d[9] = 0x04; d[10] = 0x38;            // object_height = 1080
        for (int i = 0; i < payloadSize; i++) d[11 + i] = (byte)(0xA0 + i);
        return d;
    }

    /// <summary>WDS 载荷（1 个窗口：0,0 / 1920×1080）。</summary>
    private static byte[] AcPgsWds()
    {
        var d = new byte[1 + 9];
        d[0] = 0x01;                          // num_windows
        d[1] = 0x00;                          // window_id
        d[2] = 0x00; d[3] = 0x00;             // x
        d[4] = 0x00; d[5] = 0x00;             // y
        d[6] = 0x07; d[7] = 0x80;             // width  = 1920
        d[8] = 0x04; d[9] = 0x38;             // height = 1080
        return d;
    }

    // ================================================================ AC2 AC-3

    private static void RunExtractAc3(Checklist c, string work)
    {
        const ushort pid = 0x1100;
        var ac3Path = Path.Combine(work, "AC_ac3_src.ac3");
        var m2ts = Path.Combine(work, "AC_ac3.m2ts");
        var outAc3 = Path.Combine(work, "AC_ac3_out.ac3");
        SilentAc3Result? src = null;
        try
        {
            src = SilentAc3.Create(ac3Path, 200, 640, 6);     // 7 帧 × 32ms
            var raw = File.ReadAllBytes(ac3Path);
            var frames = Ac3File.LoadStreaming(ac3Path).Frames;
            Must(frames.Count == src.Frames, $"合成 AC-3 帧数 {frames.Count} ≠ {src.Frames}");
            var packets = new List<(ushort, bool, byte[])>();
            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                var payload = new byte[f.Size];
                Buffer.BlockCopy(raw, (int)f.Offset, payload, 0, f.Size);
                // 零售 AC-3 封装：PES 0xBD + PTS（步进 1536 样本 = 2880 tick）
                AcAddPes(packets, pid, AcPes(0xBD, i * 2880, -1, payload));
            }
            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC2 AC-3 提取", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC2 AC-3 提取：7 帧静音 AC-3 → 裸流能被 Ac3File 解析、帧数与字节完全一致", () =>
        {
            var r = TrackExtractor.Extract(m2ts, pid, ExtractKind.Ac3, outAc3);
            Must(r.PesCount == src!.Frames, $"处理 PES 数 {r.PesCount} ≠ {src.Frames}");
            var back = Ac3File.LoadStreaming(outAc3);
            Must(back.Frames.Count == src.Frames, $"回读帧数 {back.Frames.Count} ≠ {src.Frames}");
            Must(back.SampleRate == 48000 && back.Channels == 6, $"回读参数 {back.SampleRate}Hz/{back.Channels}ch ≠ 48000Hz/6ch");
            var a = File.ReadAllBytes(ac3Path);
            var b = File.ReadAllBytes(outAc3);
            Must(a.AsSpan().SequenceEqual(b), $"输出 {b.Length} 字节与源 AC-3 {a.Length} 字节不一致");
            Must(Math.Abs(r.DurationSeconds - src.DurationSeconds) < 1e-6,
                 $"时长 {r.DurationSeconds} ≠ {src.DurationSeconds}");
        });
    }

    // ================================================================ AC3 DTS-HD

    private static void RunExtractDtsHd(Checklist c, string work)
    {
        const ushort pid = 0x1101;
        const int coreSize = 1024;
        const int exssSize = 64;
        var m2ts = Path.Combine(work, "AC_dts.m2ts");
        var dtshd = Path.Combine(work, "AC_dts.dtshd");
        byte[] coreEs = Array.Empty<byte>();
        byte[] exssFrame = Array.Empty<byte>();
        var expectedStream = new List<byte>();

        try
        {
            coreEs = BuildDtsCoreEs(1, coreSize);
            exssFrame = AcBuildExssFrame(exssSize);
            var packets = new List<(ushort, bool, byte[])>();
            for (int i = 0; i < 3; i++)
            {
                // 零售 DTS-HD：一个 AU = 核心帧 PES（01 81 71）+ 扩展帧 PES（01 81 72），PTS 相同、步进 960
                AcAddPes(packets, pid, AcPes(0xFD, i * 960, -1, coreEs, 0x84, 0x01, 0x71));
                AcAddPes(packets, pid, AcPes(0xFD, i * 960, -1, exssFrame, 0x84, 0x01, 0x72));
                expectedStream.AddRange(coreEs);
                expectedStream.AddRange(exssFrame);
            }
            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC3 DTS-HD 提取", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC3 DTS-HD 提取：核心帧 + EXSS 扩展帧 → .dtshd 能被 DtsFile 解析（DTSHDHDR / AU 数 / STRMDATA 长度）", () =>
        {
            var r = TrackExtractor.Extract(m2ts, pid, ExtractKind.DtsHd, dtshd);
            var d = DtsFile.Load(dtshd);
            Must(d.Container == "DTSHDHDR", $"容器识别为 \"{d.Container}\"，期望 DTSHDHDR");
            Must(d.DataStart == 156, $"裸流起点 {d.DataStart} ≠ 156（DTSHDHDR 应占 140 字节 + STRMDATA 头 16 字节）");
            Must(d.AuCount == 3, $"AU 数 {d.AuCount} ≠ 3");
            Must(d.CoreFrames == 3, $"核心帧 {d.CoreFrames} ≠ 3");
            Must(d.ExtensionFrames == 3, $"扩展帧 {d.ExtensionFrames} ≠ 3");
            Must(d.IsDtsHd, "应识别为 DTS-HD");
            int expectLen = 3 * (coreSize + exssSize);
            Must(d.DeclaredStreamLength == expectLen, $"STRMDATA 声明 {d.DeclaredStreamLength} ≠ {expectLen}");
            Must(d.StreamBytes == expectLen, $"解析裸流 {d.StreamBytes} ≠ {expectLen}");
            Must(d.TailBytes == 20, $"尾部 NAVI-TBL 字节 {d.TailBytes} ≠ 20");
            var bytes = File.ReadAllBytes(dtshd);
            var stream = bytes.AsSpan(156, expectLen).ToArray();
            Must(stream.AsSpan().SequenceEqual(expectedStream.ToArray()),
                 "STRMDATA 与源 PES 载荷（核心+扩展）不一致");
            Must(r.Units == 3, $"结果里的 AU 数 {r.Units} ≠ 3");
        });
    }

    /// <summary>
    /// 合成一个最小但结构合法的 DTS-HD EXSS 扩展帧（64 字节）：
    /// 同步字 64582025 + 帧头（static_fields=0，无静态字段）——DtsFile.TryParseExss 能解析出帧长。
    /// </summary>
    private static byte[] AcBuildExssFrame(int frameSize)
    {
        var w = new AcMsbWriter(frameSize);
        w.Put(0x64582025, 32);      // sync word
        w.Put(0x00, 8);             // user defined bits
        w.Put(0x00, 2);             // exss index
        w.Put(0x00, 1);             // wide（0 → 16 位尺寸字段）
        w.Put(0x0F, 8);             // header size - 1 = 15
        w.Put(frameSize - 1, 16);   // exss frame size - 1
        w.Put(0x00, 1);             // static fields = 0（后续不再有静态字段）
        w.Put(0x00, 16);            // asset coded length（1 个资产）
        w.Put(0x00, 9);             // 首个资产描述符大小 - 1
        w.Put(0x00, 3);             // audio asset identifier
        w.Put(0x00, 1);             // DRC present = 0
        w.Put(0x00, 1);             // dialog normalization present = 0
        w.Put(0x00, 2);             // coding mode = 0
        w.Put(0x00, 12);            // extension mask（无扩展组件）
        return w.ToArray();
    }

    /// <summary>MSB-first 位写入器（EXSS 头按位封装用）。</summary>
    private sealed class AcMsbWriter
    {
        private readonly byte[] _buf;
        private int _bit;

        public AcMsbWriter(int bytes) => _buf = new byte[bytes];

        public void Put(int value, int n)
        {
            for (int i = n - 1; i >= 0; i--)
            {
                if (((value >> i) & 1) != 0) _buf[_bit >> 3] |= (byte)(1 << (7 - (_bit & 7)));
                _bit++;
            }
        }

        public byte[] ToArray() => _buf;
    }

    // ================================================================ AC4 TrueHD

    private static void RunExtractTrueHd(Checklist c, string work)
    {
        const ushort pid = 0x1102;
        const int frameSize = 64;
        var m2ts = Path.Combine(work, "AC_thd.m2ts");
        var thd = Path.Combine(work, "AC_thd.thd");
        var es = Array.Empty<byte>();
        try
        {
            es = BuildTrueHdEs(3, frameSize);
            var frames = ReadTrueHdFrameBytes(es, 3, frameSize);
            var packets = new List<(ushort, bool, byte[])>();
            for (int i = 0; i < frames.Count; i++)
            {
                // 零售 TrueHD：PES 0xFD、flags1=0x80、扩展 0F 81 72、每 PES 一个 AU、PTS 步进 75
                AcAddPes(packets, pid, AcPes(0xFD, i * 75, -1, frames[i], 0x80, 0x0F, 0x72));
                // 同一 PID 的 AC-3 兼容伴轨（0F 81 76）：提取 .thd 时必须剔除
                var companion = new byte[32];
                companion[0] = 0x0B; companion[1] = 0x77;
                for (int k = 2; k < companion.Length; k++) companion[k] = (byte)(0x40 + k);
                AcAddPes(packets, pid, AcPes(0xFD, i * 75, -1, companion, 0x80, 0x0F, 0x76));
            }
            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC4 TrueHD 提取", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC4 TrueHD 提取：AU 串接成 .thd，TrueHdFile 帧数/CRC/参数全过，AC-3 伴轨（0F 81 76）已剔除", () =>
        {
            var r = TrackExtractor.Extract(m2ts, pid, ExtractKind.TrueHd, thd);
            var h = TrueHdFile.Load(thd);
            Must(h.Frames.Count == 3, $"回读帧数 {h.Frames.Count} ≠ 3");
            Must(h.MajorSyncFrames == 1, $"major sync 帧数 {h.MajorSyncFrames} ≠ 1");
            Must(h.MajorSyncChecksumFailed == 0, $"major sync CRC 失败 {h.MajorSyncChecksumFailed} 个（应全过）");
            Must(h.ParametersConsistent, "TrueHD 参数不一致");
            Must(h.SampleRate == 48000 && h.Channels == 6, $"回读参数 {h.SampleRate}Hz/{h.Channels}ch ≠ 48000Hz/6ch");
            Must(h.Step90k == 75, $"PTS 步进 {h.Step90k} ≠ 75");
            var back = File.ReadAllBytes(thd);
            Must(back.AsSpan().SequenceEqual(es), $"输出 {back.Length} 字节 ≠ 源 TrueHD {es.Length} 字节（伴轨未被剔除？）");
            Must(r.PesCount == 6, $"处理 PES 数 {r.PesCount} ≠ 6（3 TrueHD + 3 伴轨）");
            Must(r.Units == 3, $"结果帧数 {r.Units} ≠ 3");
        });
    }

    // ================================================================ AC5 LPCM

    private static void RunExtractLpcm(Checklist c, string work)
    {
        const ushort pid = 0x1103;
        const int channels = 6;
        const int rate = 48000;
        const int bits = 24;
        const int frames = 10;                 // 10 × 5ms = 50ms
        const int samplesPerFrame = rate / 200;
        var wav = Path.Combine(work, "AC_lpcm_src.wav");
        var m2ts = Path.Combine(work, "AC_lpcm.m2ts");
        var outWav = Path.Combine(work, "AC_lpcm_out.wav");
        try
        {
            AcBuildTestWav(wav, channels, rate, bits, frames, samplesPerFrame);
            var lp = LpcmFile.Load(wav);
            using var fs = new FileStream(wav, FileMode.Open, FileAccess.Read, FileShare.Read);
            var packets = new List<(ushort, bool, byte[])>();
            for (int i = 0; i < frames; i++)
            {
                // LpcmFile.ReadFrame 就是注入侧的 WAV→Blu-ray 封装（5ms 帧 + 大端 + BD 声道顺序）
                AcAddPes(packets, pid, AcPes(0xBD, i * LpcmFile.Step90k, -1, lp.ReadFrame(fs, i)));
            }
            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC5 LPCM 提取", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC5 LPCM 提取：6ch/24bit WAV 往返（WAV 头正确、样本数一致、大端→小端与声道顺序还原）", () =>
        {
            var r = TrackExtractor.Extract(m2ts, pid, ExtractKind.Lpcm, outWav);
            var srcLp = LpcmFile.Load(wav);
            var outLp = LpcmFile.Load(outWav);
            Must(outLp.Channels == channels, $"WAV 声道 {outLp.Channels} ≠ {channels}");
            Must(outLp.SampleRate == rate, $"WAV 采样率 {outLp.SampleRate} ≠ {rate}");
            Must(outLp.BitDepth == bits, $"WAV 位深 {outLp.BitDepth} ≠ {bits}");
            Must(outLp.FrameCount == frames, $"WAV 5ms 帧数 {outLp.FrameCount} ≠ {frames}");
            long expectBytes = (long)frames * samplesPerFrame * channels * 3;
            Must(outLp.DataBytes == expectBytes, $"WAV data {outLp.DataBytes} ≠ {expectBytes}");
            var srcData = AcReadRange(wav, srcLp.DataOffset, srcLp.DataBytes);
            var outData = AcReadRange(outWav, outLp.DataOffset, outLp.DataBytes);
            Must(srcData.AsSpan().SequenceEqual(outData),
                 "WAV 样本与源不一致（字节序或 Blu-ray 声道顺序没有正确还原）");
            Must(r.Units == frames, $"结果帧数 {r.Units} ≠ {frames}");
        });
    }

    /// <summary>合成测试 WAV（PCM 16/20/24bit，可多声道）：每声道样本值不同，便于检测声道顺序错误。</summary>
    private static void AcBuildTestWav(string path, int channels, int rate, int bits, int frames, int samplesPerFrame)
    {
        int bps = bits == 16 ? 2 : 3;
        long dataBytes = (long)frames * samplesPerFrame * channels * bps;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: true);
        int blockAlign = channels * bps;
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write((uint)(36 + dataBytes));
        w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt "));
        w.Write(16u);
        w.Write((ushort)1);
        w.Write((ushort)channels);
        w.Write(rate);
        w.Write(rate * blockAlign);
        w.Write((ushort)blockAlign);
        w.Write((ushort)bits);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write((uint)dataBytes);
        for (int f = 0; f < frames; f++)
        {
            for (int s = 0; s < samplesPerFrame; s++)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    int v = (f * 7919 + s * 131 + ch * 4099 + 0x123456) & 0xFFFFFF;
                    w.Write((byte)v);
                    w.Write((byte)(v >> 8));
                    w.Write((byte)(v >> 16));
                }
            }
        }
    }

    private static byte[] AcReadRange(string path, long offset, long count)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        fs.Position = offset;
        var buf = new byte[count];
        int got = 0;
        while (got < buf.Length)
        {
            int n = fs.Read(buf, got, buf.Length - got);
            if (n <= 0) break;
            got += n;
        }
        return got == buf.Length ? buf : buf.AsSpan(0, got).ToArray();
    }

    // ================================================================ AC6 时间范围裁剪

    private static void RunExtractRange(Checklist c, string work)
    {
        const ushort pid = 0x1104;
        var ac3Path = Path.Combine(work, "AC_range_src.ac3");
        var m2ts = Path.Combine(work, "AC_range.m2ts");
        var outAc3 = Path.Combine(work, "AC_range_out.ac3");
        const int frameCount = 10;
        const long step = 2880;                // 1536 样本 @48kHz
        int frameBytes = 0;
        try
        {
            var src = SilentAc3.Create(ac3Path, frameCount * 32L, 640, 2);
            frameBytes = src.FrameBytes;
            var raw = File.ReadAllBytes(ac3Path);
            var packets = new List<(ushort, bool, byte[])>();
            for (int i = 0; i < frameCount; i++)
            {
                var payload = new byte[frameBytes];
                Buffer.BlockCopy(raw, i * frameBytes, payload, 0, frameBytes);
                AcAddPes(packets, pid, AcPes(0xBD, i * step, -1, payload));
            }
            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC6 时间范围裁剪", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC6 时间范围裁剪：只取中间 3 帧（StartPts 含 / EndPts 不含，PES 边界对齐）", () =>
        {
            long start = 3 * step;
            long end = 6 * step;
            var r = TrackExtractor.Extract(m2ts, pid, ExtractKind.Ac3, outAc3, start, end);
            Must(r.PesCount == 3, $"处理 PES 数 {r.PesCount} ≠ 3（[StartPts, EndPts) 应正好 3 帧）");
            Must(r.FirstPts == start, $"首个 PTS {r.FirstPts} ≠ {start}");
            Must(r.LastPts == 5 * step, $"末个 PTS {r.LastPts} ≠ {5 * step}");
            long expectBytes = 3L * frameBytes;
            Must(new FileInfo(outAc3).Length == expectBytes, $"输出 {new FileInfo(outAc3).Length} 字节 ≠ {expectBytes}");
            var back = Ac3File.LoadStreaming(outAc3);
            Must(back.Frames.Count == 3, $"回读帧数 {back.Frames.Count} ≠ 3");
            // 再验一次整条（不限范围）= 10 帧，证明裁剪不是把源读坏了
            var full = TrackExtractor.Extract(m2ts, pid, ExtractKind.Ac3, outAc3 + ".full", -1, -1);
            Must(full.PesCount == frameCount, $"不限范围时 PES 数 {full.PesCount} ≠ {frameCount}");
            try { File.Delete(outAc3 + ".full"); } catch { }
        });
    }

    // ================================================================ AC7 类型识别

    private static void RunExtractDetectKind(Checklist c, string work)
    {
        const ushort pid = 0x1105;
        const ushort pmtPid = 0x0100;
        var pmtM2ts = Path.Combine(work, "AC_kind_pmt.m2ts");
        var sniffDts = Path.Combine(work, "AC_kind_dts.m2ts");
        var sniffPgs = Path.Combine(work, "AC_kind_pgs.m2ts");
        var sniffThd = Path.Combine(work, "AC_kind_thd.m2ts");
        var sniffLpcm = Path.Combine(work, "AC_kind_lpcm.m2ts");
        var sniffAvc = Path.Combine(work, "AC_kind_avc.m2ts");
        var sniffHevc = Path.Combine(work, "AC_kind_hevc.m2ts");
        try
        {
            // 带 PAT + PMT（stream_type 0x81 = AC-3）：DetectKind 应走 PMT 分支
            var pmtPackets = new List<(ushort, bool, byte[])>
            {
                (0x0000, true, BuildSyntheticPat(pmtPid)),
                (pmtPid, true, SynthPmtSection(pid, new[] { (pid, (byte)0x81) })),
            };
            AcAddPes(pmtPackets, pid, AcPes(0xBD, 0, -1, new byte[32]));
            File.WriteAllBytes(pmtM2ts, BuildM2ts(pmtPackets));

            // 无 PMT：按首个 PES 载荷嗅探
            var dtsPackets = new List<(ushort, bool, byte[])>();
            AcAddPes(dtsPackets, pid, AcPes(0xFD, 0, -1, BuildDtsCoreEs(1, 1024), 0x84, 0x01, 0x71));
            File.WriteAllBytes(sniffDts, BuildM2ts(dtsPackets));

            var pgsPackets = new List<(ushort, bool, byte[])>();
            var seg = new byte[3 + 19];
            seg[0] = PgsReader.TypePcs; seg[2] = 19;
            AcAddPes(pgsPackets, pid, AcPes(0xBD, 0, 0, seg));
            File.WriteAllBytes(sniffPgs, BuildM2ts(pgsPackets));

            var thdPackets = new List<(ushort, bool, byte[])>();
            AcAddPes(thdPackets, pid, AcPes(0xFD, 0, -1, BuildTrueHdEs(1, 64), 0x80, 0x0F, 0x72));
            File.WriteAllBytes(sniffThd, BuildM2ts(thdPackets));

            var lpcmVal = 240 * 6 * 3;
            var hdr = new byte[4] { (byte)(lpcmVal >> 8), (byte)lpcmVal, 0x91, 0xC0 };
            var lpcmPayload = new byte[4 + lpcmVal];
            Buffer.BlockCopy(hdr, 0, lpcmPayload, 0, 4);
            var lpcmPackets = new List<(ushort, bool, byte[])>();
            AcAddPes(lpcmPackets, pid, AcPes(0xBD, 0, -1, lpcmPayload));
            File.WriteAllBytes(sniffLpcm, BuildM2ts(lpcmPackets));

            var avcPackets = new List<(ushort, bool, byte[])>();
            AcAddPes(avcPackets, pid, AcPes(0xE0, 900000, -1, Concat(H264Aud(), H264Sps(), H264Idr())));
            File.WriteAllBytes(sniffAvc, BuildM2ts(avcPackets));

            var hevcPackets = new List<(ushort, bool, byte[])>();
            AcAddPes(hevcPackets, pid, AcPes(0xE0, 900000, -1, Concat(HevcAud(), HevcIdr())));
            File.WriteAllBytes(sniffHevc, BuildM2ts(hevcPackets));
        }
        catch (Exception ex)
        {
            c.Skip("AC7 DetectKind", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC7 DetectKind：PMT（stream_type）识别 + 无 PMT 时按流头嗅探 PGS/AC-3/DTS-HD/TrueHD/LPCM/AVC/HEVC", () =>
        {
            Must(TrackExtractor.DetectKind(pmtM2ts, pid) == ExtractKind.Ac3,
                 "PMT stream_type=0x81 应识别为 AC-3，实际 " + TrackExtractor.DetectKind(pmtM2ts, pid));
            Must(TrackExtractor.DetectKind(sniffDts, pid) == ExtractKind.DtsHd,
                 "DTS 同步字应嗅探为 DTS-HD，实际 " + TrackExtractor.DetectKind(sniffDts, pid));
            Must(TrackExtractor.DetectKind(sniffPgs, pid) == ExtractKind.Subtitle,
                 "PGS 段头应嗅探为字幕，实际 " + TrackExtractor.DetectKind(sniffPgs, pid));
            Must(TrackExtractor.DetectKind(sniffThd, pid) == ExtractKind.TrueHd,
                 "TrueHD major sync 应嗅探为 TrueHD，实际 " + TrackExtractor.DetectKind(sniffThd, pid));
            Must(TrackExtractor.DetectKind(sniffLpcm, pid) == ExtractKind.Lpcm,
                 "LPCM 帧头应嗅探为 LPCM，实际 " + TrackExtractor.DetectKind(sniffLpcm, pid));
            Must(TrackExtractor.DetectKind(sniffAvc, pid) == ExtractKind.VideoAvc,
                 "H.264 AUD 应嗅探为 AVC，实际 " + TrackExtractor.DetectKind(sniffAvc, pid));
            Must(TrackExtractor.DetectKind(sniffHevc, pid) == ExtractKind.VideoHevc,
                 "HEVC AUD 应嗅探为 HEVC，实际 " + TrackExtractor.DetectKind(sniffHevc, pid));
            Must(TrackExtractor.DetectKind(sniffLpcm, (ushort)0x1F00) == null, "不存在的 PID 应返回 null");
            // 扩展名 / 类型名映射
            Must(TrackExtractor.Extension(ExtractKind.DtsHd) == ".dtshd", "DTS-HD 扩展名应为 .dtshd");
            Must(TrackExtractor.Extension(ExtractKind.TrueHd) == ".thd", "TrueHD 扩展名应为 .thd");
            Must(TrackExtractor.KindFromCodingType(0x86) == ExtractKind.DtsHd, "STN 0x86 应映射为 DTS-HD");
            Must(TrackExtractor.KindFromCodingType(0x24) == ExtractKind.VideoHevc, "STN 0x24 应映射为 HEVC");
            Must(TrackExtractor.KindFromCodingType(0x91) == null, "IG 菜单（0x91）不应被当成可提取类型");
        });
    }

    // ================================================================ AC8 命令行接线

    private static void RunExtractCli(Checklist c, string work)
    {
        const ushort pid = 0x1106;
        var m2ts = Path.Combine(work, "AC_cli.m2ts");
        var outAc3 = Path.Combine(work, "AC_cli.ac3");
        var report = Path.Combine(work, "AC_cli.txt");
        try
        {
            var ac3Path = Path.Combine(work, "AC_cli_src.ac3");
            var src = SilentAc3.Create(ac3Path, 200, 448, 2);
            var raw = File.ReadAllBytes(ac3Path);
            var packets = new List<(ushort, bool, byte[])>
            {
                (0x0000, true, BuildSyntheticPat(0x0100)),
                (0x0100, true, SynthPmtSection(pid, new[] { (pid, (byte)0x81) })),
            };
            for (int i = 0; i < src.Frames; i++)
            {
                var payload = new byte[src.FrameBytes];
                Buffer.BlockCopy(raw, i * src.FrameBytes, payload, 0, src.FrameBytes);
                AcAddPes(packets, pid, AcPes(0xBD, i * 2880, -1, payload));
            }
            File.WriteAllBytes(m2ts, BuildM2ts(packets));
        }
        catch (Exception ex)
        {
            c.Skip("AC8 CLI --extract-pid", "无法准备合成素材：" + ex.Message);
            return;
        }

        c.Item("AC8 CLI 接线：--extract-pid 自动识别类型并抽整条（退出码 0、报告含类型/回读自检/成功）", () =>
        {
            var (exit, stdout) = RunBDToolCli("--extract-pid", m2ts, "1106", outAc3, report);
            var text = File.Exists(report) ? File.ReadAllText(report) : stdout;
            Must(exit == 0, $"--extract-pid 退出码 {exit} ≠ 0：" + Flatten(text));
            Must(File.Exists(outAc3), "没有生成输出文件");
            Must(text.Contains("AC-3"), "报告应写明类型 AC-3：" + Flatten(text));
            Must(text.Contains("成功"), "报告应给出成功结论：" + Flatten(text));
            Must(text.Contains("AC-3 回读"), "报告应含 Ac3File 回读自检：" + Flatten(text));
            var back = Ac3File.LoadStreaming(outAc3);
            Must(back.Frames.Count > 0, "抽出的 AC-3 回读 0 帧");
        });
    }

    // ================================================================ 合成 PES 小工具

    /// <summary>
    /// 合成一个 PES：stream_id + PTS（可选 DTS）+ 可选 3 字节 PES 扩展（0F/01 81 xx）+ 载荷。
    /// 与零售蓝光的封装口径一致（flags1=0x84 data_alignment_indicator）。
    /// </summary>
    private static byte[] AcPes(byte streamId, long pts, long dts, byte[] payload,
                                byte flags1 = 0x84, byte extPrefix = 0x00, byte extId = 0x00)
    {
        bool hasDts = dts >= 0;
        bool hasExt = extId != 0;
        int hdrLen = 5 + (hasDts ? 5 : 0) + (hasExt ? 3 : 0);
        int pesLen = 3 + hdrLen + payload.Length;
        if (pesLen > 0xFFFE) pesLen = 0;
        var pes = new byte[6 + 3 + hdrLen + payload.Length];
        pes[0] = 0; pes[1] = 0; pes[2] = 0x01;
        pes[3] = streamId;
        pes[4] = (byte)(pesLen >> 8);
        pes[5] = (byte)(pesLen & 0xFF);
        pes[6] = flags1;
        pes[7] = (byte)((hasDts ? 0xC0 : 0x80) | (hasExt ? 0x01 : 0x00));
        pes[8] = (byte)hdrLen;
        int o = 9;
        AcWritePts(pes, o, pts, hasDts ? 0x03 : 0x02);
        o += 5;
        if (hasDts)
        {
            AcWritePts(pes, o, dts, 0x01);
            o += 5;
        }
        if (hasExt)
        {
            pes[o++] = extPrefix == 0 ? (byte)0x0F : extPrefix;
            pes[o++] = 0x81;
            pes[o++] = extId;
        }
        Buffer.BlockCopy(payload, 0, pes, o, payload.Length);
        return pes;
    }

    /// <summary>写 5 字节 33 位 PTS/DTS；marker：0x2=PTS only / 0x3=PTS（有 DTS 时）/ 0x1=DTS。</summary>
    private static void AcWritePts(byte[] b, int o, long v, int marker)
    {
        int hi = (marker << 4) | ((((int)(v >> 30)) & 0x07) << 1) | 0x01;
        b[o] = (byte)hi;
        b[o + 1] = (byte)((v >> 22) & 0xFF);
        b[o + 2] = (byte)(((((int)(v >> 15)) & 0x7F) << 1) | 0x01);
        b[o + 3] = (byte)((v >> 7) & 0xFF);
        b[o + 4] = (byte)((((int)v & 0x7F) << 1) | 0x01);
    }

    /// <summary>把一个完整 PES 按 184 字节/TS 包切成合成 m2ts 记录（首包 PUSI，后续续包）。</summary>
    private static void AcAddPes(List<(ushort Pid, bool Pusi, byte[] Payload)> packets, ushort pid, byte[] pes)
    {
        int pos = 0;
        bool first = true;
        while (pos < pes.Length)
        {
            int take = Math.Min(TsPayloadMax, pes.Length - pos);
            var payload = new byte[take];
            Buffer.BlockCopy(pes, pos, payload, 0, take);
            packets.Add((pid, first, payload));
            pos += take;
            first = false;
        }
    }
}
