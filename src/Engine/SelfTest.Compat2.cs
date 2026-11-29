using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 【U】第三轮兼容性修复回归组（对应 docs/compat-survey.md 的 §1.1 VC-1 与 §A5 音频封装）：
///   U1  VC-1 Advanced Profile 合成流（SEQHDR + ENTRYPOINT + I 帧 / P 帧）→ 只登记 I 帧入口点，PTS+SPN 正确
///   U2  VC-1 interlace 序列头的“编码场（fcm=2）”I 帧 → 走 3 bit 画面类型分支，仍判为 I
///   U3  VC-1 Simple Profile（非 Advanced）→ 明确抛“VC-1 入口点扫描未支持”，不返回空列表
///   U4  VC-1 没有序列头直接给帧头 → 明确抛错（无法判定 fcm 编码，不猜）
///   U5  VC-1 有序列头但全是 P 帧（无 I）→ 明确抛错（不返回空列表让 CLPI 重建报误导性错误）
///   U6  真实 VC-1 零售盘 clip（I:\...\穿越时空的思念.../00002）：扫描得到全部 13 条 EP_map 的 SPN，
///       CLPI 重建严格匹配 13/13、重建后的 EP_map 条目与原盘逐条相同
///   U7  普通 DTS 注入：每 PES 一帧、stream_id 0xFD、flags 84/81、扩展 01 81 71、PES 长度 1035、
///       PTS 步进 960、PMT stream_type 0x82（对齐零售盘 H: 00037.mpls → clip 00024 实测）
///   U8  TrueHD PMT ES_info：默认 11 字节（既有行为不变）、THD_ATMOS=1 强制 12 字节、
///       THD_ATMOS=auto 按 major sync 的 substream 数判定（substreams=4 → 12 字节）
/// </summary>
public static partial class SelfTest
{
    /// <summary>真实 VC-1 零售盘（意大利版《穿越时空的思念+镜中的梦幻城》）：00002.m2ts 是 VC-1 1080p23.976 + AC-3。</summary>
    private const string Vc1DiscBdmvExact =
        @"I:\实验\[穿越时空的思念+镜中的梦幻城][意大利版 DIY 简繁字幕][DTS-HDMA 5.1]\BDMV";

    private static void RunCompat2(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【U】第三轮兼容性修复回归（VC-1 入口点扫描 / 普通 DTS 封装 / TrueHD ES_info 形态）");

        RunCompat2Vc1(c, tempDir);
        RunCompat2Dts(c, tempDir);
        RunCompat2TrueHdEsInfo(c, tempDir);
        RunCompat2Lpcm(c, tempDir);
    }

    // ================================================================ U1~U6：VC-1 入口点扫描

    private static void RunCompat2Vc1(Checklist c, string tempDir)
    {
        const long pts0 = 1_000_000;

        c.Item("U1 VC-1 Advanced Profile 合成流：I 帧登记入口点、P 帧不登记（PTS/SPN 取 PES）", () =>
        {
            var seq = Vc1SeqHeader(interlace: false);
            var au0 = Concat(Vc1Start(0x0F), seq, Vc1Start(0x0E), new byte[] { 0x40, 0x00 },
                             Vc1Start(0x0D), new byte[] { 0xC0, 0x11, 0x22, 0x33 });   // 帧头 11 → I
            var au1 = Concat(Vc1Start(0x0D), new byte[] { 0x40, 0x11, 0x22, 0x33 });     // 帧头 0 → P
            var au2 = Concat(Vc1Start(0x0D), new byte[] { 0xC0, 0x44, 0x55, 0x66 });     // I
            var path = Path.Combine(tempDir, "U_vc1_prog.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[]
            {
                (VideoPid, true, Concat(PesHeader(pts0, au0.Length), au0)),
                (VideoPid, true, Concat(PesHeader(pts0 + 3754, au1.Length), au1)),
                (VideoPid, true, Concat(PesHeader(pts0 + 7508, au2.Length), au2)),
            }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 2, $"应扫出 2 个 I 帧入口点，实际 {entries.Count}");
            Must(entries[0].Pts == pts0, $"第 0 条 PTS={entries[0].Pts}，期望 {pts0}");
            Must(entries[0].Spn == 0, $"第 0 条 SPN={entries[0].Spn}，期望 0（PES 头所在包）");
            Must(entries[1].Pts == pts0 + 7508, $"第 1 条 PTS={entries[1].Pts}，期望 {pts0 + 7508}");
            Must(entries[1].Spn == 2, $"第 1 条 SPN={entries[1].Spn}，期望 2");
        });

        c.Item("U2 VC-1 interlace 序列头的编码场（fcm=2）I 帧：3 bit 画面类型分支仍判为 I", () =>
        {
            var seq = Vc1SeqHeader(interlace: true);
            // fcm：decode012 读 1,1 → fcm=2；随后 3 bit = 000 → I_TYPE
            var au = Concat(Vc1Start(0x0F), seq, Vc1Start(0x0D), new byte[] { 0xC0, 0x11, 0x22, 0x33 });
            var path = Path.Combine(tempDir, "U_vc1_ilace.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[]
            {
                (VideoPid, true, Concat(PesHeader(pts0, au.Length), au)),
            }));

            var entries = EpScan.Scan(path, VideoPid);
            Must(entries.Count == 1, $"编码场 I 帧应产生 1 个入口点，实际 {entries.Count}");
            Must(entries[0].Pts == pts0, $"PTS={entries[0].Pts}，期望 {pts0}");
            Must(entries[0].Spn == 0, $"SPN={entries[0].Spn}，期望 0");
        });

        c.Item("U3 VC-1 非 Advanced Profile（Simple）→ 明确抛“VC-1 入口点扫描未支持”，不返回空列表", () =>
        {
            // 序列头前 2 bit = 00 → Profile::SIMPLE（0x3F = 0011 1111：高 2 位 00）
            var seq = new byte[] { 0x3F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
            var au = Concat(Vc1Start(0x0F), seq, Vc1Start(0x0D), new byte[] { 0x80, 0x00 });
            var path = Path.Combine(tempDir, "U_vc1_simple.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[]
            {
                (VideoPid, true, Concat(PesHeader(pts0, au.Length), au)),
            }));
            ExpectVc1Unsupported(path, "非 Advanced Profile");
        });

        c.Item("U4 VC-1 缺序列头直接给帧头 → 明确抛错（无法判定 fcm，不猜 I/P）", () =>
        {
            var au = Concat(Vc1Start(0x0D), new byte[] { 0xC0, 0x11, 0x22 });
            var path = Path.Combine(tempDir, "U_vc1_noseq.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[]
            {
                (VideoPid, true, Concat(PesHeader(pts0, au.Length), au)),
            }));
            ExpectVc1Unsupported(path, "序列头");
        });

        c.Item("U5 VC-1 有序列头但没有 I 帧 → 明确抛错（不返回空入口点列表）", () =>
        {
            var seq = Vc1SeqHeader(interlace: false);
            var au0 = Concat(Vc1Start(0x0F), seq, Vc1Start(0x0D), new byte[] { 0x40, 0x11 });
            var au1 = Concat(Vc1Start(0x0D), new byte[] { 0x40, 0x22 });
            var path = Path.Combine(tempDir, "U_vc1_noifr.m2ts");
            File.WriteAllBytes(path, BuildM2ts(new[]
            {
                (VideoPid, true, Concat(PesHeader(pts0, au0.Length), au0)),
                (VideoPid, true, Concat(PesHeader(pts0 + 3754, au1.Length), au1)),
            }));
            ExpectVc1Unsupported(path, "I 帧");
        });

        // ---- U6：真实 VC-1 零售盘（材料缺失时跳过） ----
        var bdmv = ResolveVc1Bdmv();
        if (bdmv == null)
        {
            c.Skip("U6 真实 VC-1 零售盘 EP_map 重建", "找不到 VC-1 素材盘（I:\\实验\\...穿越时空的思念...\\BDMV）");
            return;
        }
        var m2tsSrc = Path.Combine(bdmv, "STREAM", "00002.m2ts");
        var clpiSrc = Path.Combine(bdmv, "CLIPINF", "00002.clpi");
        if (!File.Exists(m2tsSrc) || !File.Exists(clpiSrc))
        {
            c.Skip("U6 真实 VC-1 零售盘 EP_map 重建", $"素材缺 m2ts / clpi：{m2tsSrc}");
            return;
        }

        c.Item("U6 真实 VC-1 盘：扫描覆盖全部 13 条 EP_map SPN，CLPI 重建严格匹配 13/13 且条目与原盘逐条相同", () =>
        {
            var clpiOld = File.ReadAllBytes(clpiSrc);
            var vpids = ClpiFile.VideoPids(clpiOld);
            Must(vpids.Length >= 1, "CLPI 里没有视频 PID");
            var scan = EpScan.ScanEx(m2tsSrc, vpids);
            var videoPid = vpids[0];
            var entries = scan.Entries[videoPid];
            Must(entries.Count >= 13, $"VC-1 扫描入口点 {entries.Count} 条，应至少 13 条（零售 EP_map 13 条）");

            var oldEp = EpScan.ReadClpiEntries(clpiSrc);
            Must(oldEp.Count == 13, $"零售 CLPI EP_map 细条目 {oldEp.Count} 条，期望 13");
            var scanSpns = new HashSet<long>(entries.Select(x => x.Spn));
            var missing = oldEp.Where(x => !scanSpns.Contains(x.Spn)).ToList();
            Must(missing.Count == 0,
                 $"EP_map 里有 {missing.Count} 条的 SPN 不在扫描结果中：" +
                 string.Join("；", missing.Take(3).Select(x => $"PTS={x.Pts} SPN={x.Spn}")));

            var clpiNew = Path.Combine(tempDir, "U_vc1_new.clpi");
            var msg = ClpiRebuild.Rebuild(clpiSrc, clpiNew, scan, scan.TotalPackets);
            Must(msg.Contains("缺失 0"), "EP_map 重建应严格 PTS 匹配 13/13：" + Flatten(msg));
            Must(msg.Contains("回读自检 ✓"), "CLPI 回读自检应通过：" + Flatten(msg));
            Must(msg.Contains("条目 13"), "重建条目数应为 13：" + Flatten(msg));

            var newEp = EpScan.ReadClpiEntries(clpiNew);
            Must(newEp.Count == oldEp.Count, $"重建后条目数 {newEp.Count} ≠ 原盘 {oldEp.Count}");
            for (int i = 0; i < oldEp.Count; i++)
            {
                Must(newEp[i].Pts == oldEp[i].Pts,
                     $"第 {i} 条 PTS={newEp[i].Pts} ≠ 原盘 {oldEp[i].Pts}");
                Must(newEp[i].Spn == oldEp[i].Spn,
                     $"第 {i} 条 SPN={newEp[i].Spn} ≠ 原盘 {oldEp[i].Spn}（VC-1 逐包扫描应与零售 SPN 一致）");
            }
        });
    }

    private static void ExpectVc1Unsupported(string path, string hint)
    {
        bool threw = false;
        try
        {
            EpScan.Scan(path, VideoPid);
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("VC-1 入口点扫描未支持"))
        {
            threw = true;
            Must(ex.Message.Contains(hint) || hint.Length == 0,
                 $"异常消息应包含“{hint}”：{Flatten(ex.Message)}");
        }
        Must(threw, $"应抛 InvalidDataException（含“VC-1 入口点扫描未支持”，提示 {hint}），不能返回空列表");
    }

    /// <summary>找 VC-1 素材盘：先看固定路径，再在 I:\实验 下按名字兜底。</summary>
    private static string? ResolveVc1Bdmv()
    {
        if (Directory.Exists(Vc1DiscBdmvExact)) return Vc1DiscBdmvExact;
        try
        {
            foreach (var root in new[] { @"I:\实验", @"I:\" })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var name = Path.GetFileName(dir);
                    if (!name.Contains("穿越时空", StringComparison.OrdinalIgnoreCase)
                        && !name.Contains("镜中的梦幻城", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var cand = Path.Combine(dir, "BDMV");
                    if (Directory.Exists(cand)) return cand;
                }
            }
        }
        catch { /* 盘不可读：按素材缺失处理 */ }
        return null;
    }

    /// <summary>VC-1 起始码（00 00 01 + 码后缀）。</summary>
    private static byte[] Vc1Start(byte code) => new byte[] { 0x00, 0x00, 0x01, code };

    /// <summary>
    /// 合成 VC-1 Advanced Profile 序列头（去掉起始码后的 ES 负载，6 字节）：
    /// profile(2)=3 + level(3) + 保留(11) + coded_width(12) + coded_height(12) +
    /// pulldown(1) + interlace(1) + tfcntrflag(1) + finterpflag(1) + reserved(1) + psf(1)。
    /// 与 tsMuxer vc1Parser.cpp decode_sequence_header_adv 的读取顺序一致。
    /// </summary>
    private static byte[] Vc1SeqHeader(bool interlace)
    {
        var w = new MsbWriter();
        w.Put(3, 2);                       // profile = ADVANCED
        w.Put(1, 3);                       // level
        w.Put(0, 11);                      // chromaformat / quant / postproc
        w.Put(1920 / 2 - 1, 12);           // coded_width  = 1920
        w.Put(1080 / 2 - 1, 12);           // coded_height = 1080
        w.Put(0, 1);                       // pulldown
        w.Put(interlace ? 1 : 0, 1);       // interlace
        w.Put(0, 1);                       // tfcntrflag
        w.Put(0, 1);                       // finterpflag
        w.Put(0, 1);                       // reserved
        w.Put(0, 1);                       // psf
        return w.ToArray();
    }

    /// <summary>MSB-first 位写入器（VC-1 的位流顺序）。</summary>
    private sealed class MsbWriter
    {
        private readonly List<byte> _buf = new();
        private int _bit;

        public void Put(int value, int n)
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

    // ================================================================ U7：普通 DTS 封装

    private static void RunCompat2Dts(Checklist c, string tempDir)
    {
        const ushort pmtPid = 0x0100;
        const ushort newPid = 0x1103;
        const int frameSize = 1024;
        const int frameCount = 5;

        var dtsPath = Path.Combine(tempDir, "U_dts.dts");
        var src = Path.Combine(tempDir, "U_dts_src.m2ts");
        var dst = Path.Combine(tempDir, "U_dts_dst.m2ts");
        try
        {
            File.WriteAllBytes(dtsPath, BuildDtsCoreEs(frameCount, frameSize));
            File.WriteAllBytes(src, BuildTrueHdSourceClip(pmtPid, VideoPid, 12));
        }
        catch (Exception ex)
        {
            c.Skip("U7 普通 DTS 封装", "无法写临时文件：" + ex.Message);
            return;
        }

        c.Item("U7 普通 DTS 注入：1 帧/PES、0xFD + 01 81 71、PES 长度 1035、PTS 步进 960、PMT 0x82", () =>
        {
            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Audio, Pid = newPid, Language = "eng", DelayMs = 0, Path = dtsPath },
            };
            var res = M2tsSplicer.Splice(src, dst, pmtPid, new HashSet<ushort>(), specs, 0);
            Must(res.InsertedAudioFrames == frameCount,
                 $"注入帧数 {res.InsertedAudioFrames} ≠ {frameCount}（{Flatten(res.Message)}）");

            var bytes = File.ReadAllBytes(dst);
            var pesList = CollectPes(bytes, newPid);
            Must(pesList.Count == frameCount, $"PES 数 {pesList.Count} ≠ {frameCount}（每 PES 必须正好一帧）");
            for (int i = 0; i < pesList.Count; i++)
            {
                var pes = pesList[i];
                int wantLen = 3 + 8 + frameSize;
                Must(pes.Length == 9 + 8 + frameSize, $"PES#{i} 总长 {pes.Length} ≠ {9 + 8 + frameSize}");
                Must(pes[0] == 0 && pes[1] == 0 && pes[2] == 1, $"PES#{i} 缺起始码");
                Must(pes[3] == 0xFD, $"PES#{i} stream_id=0x{pes[3]:X2}，零售普通 DTS 是 0xFD（旧实现是 0xBD）");
                int plen = (pes[4] << 8) | pes[5];
                Must(plen == wantLen, $"PES#{i} PES_packet_length={plen}，应为 {wantLen}（3 + 8 + 1024）");
                Must(pes[6] == 0x84, $"PES#{i} flags1=0x{pes[6]:X2}，零售盘是 0x84");
                Must(pes[7] == 0x81, $"PES#{i} flags2=0x{pes[7]:X2}，零售盘是 0x81（仅 PTS + PES 扩展）");
                Must(pes[8] == 0x08, $"PES#{i} header_data_length={pes[8]}，零售盘是 8");
                Must(pes[14] == 0x01 && pes[15] == 0x81 && pes[16] == 0x71,
                     $"PES#{i} 扩展={pes[14]:X2} {pes[15]:X2} {pes[16]:X2}，零售盘是 01 81 71");
                long pts = ((long)((pes[9] >> 1) & 0x07) << 30)
                           | ((long)pes[10] << 22)
                           | ((long)((pes[11] >> 1) & 0x7F) << 15)
                           | ((long)pes[12] << 7)
                           | ((long)(pes[13] >> 1) & 0x7F);
                Must(pts == i * 960, $"PES#{i} PTS={pts}，应为 {i * 960}（512 样本 = 960 tick）");
                Must(pes.Length - 17 == frameSize, $"PES#{i} 载荷 {pes.Length - 17} ≠ 一帧 {frameSize}");
            }

            var pmt = FindPmtSection(bytes, pmtPid);
            Must(pmt != null, "输出 m2ts 里找不到 PMT");
            int progInfoLen = ((pmt![10] & 0x0F) << 8) | pmt[11];
            int esStart = 12 + progInfoLen;
            int bodyEnd = 3 + (((pmt[1] & 0x0F) << 8) | pmt[2]) - 4;
            bool found = false;
            for (int p = esStart; p + 5 <= bodyEnd;)
            {
                int pid = ((pmt[p + 1] & 0x1F) << 8) | pmt[p + 2];
                int infoLen = ((pmt[p + 3] & 0x0F) << 8) | pmt[p + 4];
                if (pid == newPid)
                {
                    found = true;
                    Must(pmt[p] == 0x82,
                         $"PMT 里 0x{newPid:X4} 的 stream_type=0x{pmt[p]:X2}，普通 DTS 零售盘是 0x82");
                    Must(infoLen == 0, $"普通 DTS 的 ES_info_length={infoLen}，零售盘是 0（无 ES_info）");
                    break;
                }
                p += 5 + infoLen;
            }
            Must(found, $"PMT 里没有新增的 PID 0x{newPid:X4}");
        });
    }

    /// <summary>
    /// 合成普通 DTS 核心流：每帧 16-bit 大端同步字 7F FE 80 01 + 帧头位域。
    /// 帧头字段（DtsFile.TryParseCore / tsMuxer dtsStreamReader.cpp syncInfo16be）：
    /// Normal(1)=1、Deficit(5)=31、Crc(1)、Nblks(7)（512 样本 → 15）、FrameSize-1(14)、
    /// Amode(6)、SrCode(4)（13 = 48 kHz）、BrCode(5)。
    /// </summary>
    private static byte[] BuildDtsCoreEs(int count, int frameSize)
    {
        var es = new byte[count * frameSize];
        for (int i = 0; i < count; i++)
        {
            int o = i * frameSize;
            es[o] = 0x7F; es[o + 1] = 0xFE; es[o + 2] = 0x80; es[o + 3] = 0x01;
            ulong v = 0;
            v |= 1UL << 63;                          // Normal
            v |= 31UL << 58;                         // Deficit
            v |= 0UL << 57;                          // Crc
            v |= 15UL << 50;                         // Nblks = 15 → 512 样本
            v |= (ulong)(frameSize - 1) << 36;       // FrameSize
            v |= 9UL << 30;                          // Amode = 9（3F2R，5ch）
            v |= 13UL << 26;                         // SrCode = 13 → 48000 Hz
            v |= 15UL << 21;                         // BrCode = 15 → 768 kbps（1024 B / 512 样本 @48k 自洽）
            for (int k = 0; k < 8; k++) es[o + 4 + k] = (byte)(v >> (8 * (7 - k)));
            for (int k = 12; k < frameSize; k++) es[o + k] = (byte)(0x11 + ((o + k) & 0x3F));
        }
        return es;
    }

    // ================================================================ U8：TrueHD PMT ES_info

    private static void RunCompat2TrueHdEsInfo(Checklist c, string tempDir)
    {
        const ushort pmtPid = 0x0100;
        const ushort newPid = 0x1105;
        const int frameSize = 64;

        c.Item("U8 TrueHD ES_info 形态：默认 11 字节不变、THD_ATMOS=1 写 12 字节、auto 按 substreams 判定", () =>
        {
            var src = Path.Combine(tempDir, "U_thd_src.m2ts");
            File.WriteAllBytes(src, BuildTrueHdSourceClip(pmtPid, VideoPid, 12));

            byte[] MakeEs(int substreams)
            {
                var es = BuildTrueHdEs(3, frameSize);
                PatchTrueHdSubstreams(es, frameSize, substreams);
                return es;
            }

            byte[] SpliceWith(int substreams, int mode, string tag)
            {
                var thd = Path.Combine(tempDir, $"U_thd_{tag}.thd");
                File.WriteAllBytes(thd, MakeEs(substreams));
                var parsed = TrueHdFile.Load(thd);
                Must(parsed.Substreams == substreams,
                     $"{tag}: 合成流 substreams={parsed.Substreams}，期望 {substreams}");
                var dst = Path.Combine(tempDir, $"U_thd_{tag}.m2ts");
                var specs = new List<TrackSpec>
                {
                    new() { Kind = TrackKind.Audio, Pid = newPid, Language = "jpn", DelayMs = 0, Path = thd,
                            ThdAtmosMode = mode },
                };
                M2tsSplicer.Splice(src, dst, pmtPid, new HashSet<ushort>(), specs, 0);
                var pmt = FindPmtSection(File.ReadAllBytes(dst), pmtPid);
                Must(pmt != null, $"{tag}: 输出 m2ts 里找不到 PMT");
                int progInfoLen = ((pmt![10] & 0x0F) << 8) | pmt[11];
                int esStart = 12 + progInfoLen;
                int bodyEnd = 3 + (((pmt[1] & 0x0F) << 8) | pmt[2]) - 4;
                for (int p = esStart; p + 5 <= bodyEnd;)
                {
                    int pid = ((pmt[p + 1] & 0x1F) << 8) | pmt[p + 2];
                    int infoLen = ((pmt[p + 3] & 0x0F) << 8) | pmt[p + 4];
                    if (pid == newPid)
                    {
                        Must(pmt[p] == 0x83, $"{tag}: stream_type=0x{pmt[p]:X2}，TrueHD 应为 0x83");
                        var info = new byte[infoLen];
                        Buffer.BlockCopy(pmt, p + 5, info, 0, infoLen);
                        return info;
                    }
                    p += 5 + infoLen;
                }
                throw new CheckFailed($"{tag}: PMT 里没有新增的 PID 0x{newPid:X4}");
            }

            var want11 = new byte[] { 0x05, 0x04, 0x41, 0x43, 0x2D, 0x33, 0x81, 0x03, 0x06, 0x48, 0x0F };
            var want12 = new byte[] { 0x05, 0x04, 0x41, 0x43, 0x2D, 0x33, 0x81, 0x04, 0x08, 0x48, 0x0E, 0x00 };

            // 默认（mode 0）：即使 substreams=4 也保持 11 字节 —— 不改变已验证盘的产物
            var infoDefaultAtmos = SpliceWith(4, 0, "default_atmos");
            Must(infoDefaultAtmos.SequenceEqual(want11),
                 "默认形态应保持 11 字节（既有行为）：" + Hex(infoDefaultAtmos));

            // 强制 12 字节（Atmos 盘实测形态）
            var infoForced = SpliceWith(2, 1, "forced");
            Must(infoForced.SequenceEqual(want12), "THD_ATMOS=1 应写 12 字节：" + Hex(infoForced));

            // auto：substreams=4 → 12 字节；substreams=2 → 11 字节
            var infoAutoAtmos = SpliceWith(4, 2, "auto_atmos");
            Must(infoAutoAtmos.SequenceEqual(want12), "THD_ATMOS=auto + substreams=4 应写 12 字节：" + Hex(infoAutoAtmos));
            var infoAutoNormal = SpliceWith(2, 2, "auto_normal");
            Must(infoAutoNormal.SequenceEqual(want11), "THD_ATMOS=auto + substreams=2 应保持 11 字节：" + Hex(infoAutoNormal));
        });
    }

    // ================================================================ U9：LPCM 注入

    private static void RunCompat2Lpcm(Checklist c, string tempDir)
    {
        const ushort pmtPid = 0x0100;
        const ushort newPid = 0x1106;
        const int frames = 20;
        const int sampleRate = 48000;
        const int channels = 2;
        const int bits = 24;
        int samplesPerFrame = sampleRate / 200;                    // 5 ms = 240 样本
        int bytesPerSample = 3;
        int frameDataBytes = 24 * sampleRate * channels / 8 / 200; // 1440
        int srcFrameBytes = samplesPerFrame * channels * bytesPerSample;

        c.Item("U9 LPCM 注入：5ms 一帧/PES、0xBD + 4 字节帧头、PES 长度 1452、PTS 步进 450、PMT 0x80 + 10 字节 ES_info", () =>
        {
            var wav = Path.Combine(tempDir, "U_lpcm.wav");
            var src = Path.Combine(tempDir, "U_lpcm_src.m2ts");
            var dst = Path.Combine(tempDir, "U_lpcm_dst.m2ts");
            var pcm = BuildLpcmPcm(frames, samplesPerFrame, channels, bytesPerSample);
            File.WriteAllBytes(wav, BuildWav(pcm, channels, sampleRate, bits));
            File.WriteAllBytes(src, BuildTrueHdSourceClip(pmtPid, VideoPid, 12));

            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Audio, Pid = newPid, Language = "jpn", DelayMs = 0, Path = wav },
            };
            var res = M2tsSplicer.Splice(src, dst, pmtPid, new HashSet<ushort>(), specs, 0);
            Must(res.InsertedAudioFrames == frames,
                 $"注入帧数 {res.InsertedAudioFrames} ≠ {frames}（{Flatten(res.Message)}）");

            var bytes = File.ReadAllBytes(dst);
            var pesList = CollectPes(bytes, newPid);
            Must(pesList.Count == frames, $"PES 数 {pesList.Count} ≠ {frames}（一个 PES 必须正好一个 5ms 帧）");
            for (int i = 0; i < pesList.Count; i++)
            {
                var pes = pesList[i];
                int wantLen = 3 + 5 + 4 + frameDataBytes;              // 1452
                Must(pes.Length == 9 + 5 + 4 + frameDataBytes, $"PES#{i} 总长 {pes.Length}");
                Must(pes[0] == 0 && pes[1] == 0 && pes[2] == 1, $"PES#{i} 缺起始码");
                Must(pes[3] == 0xBD, $"PES#{i} stream_id=0x{pes[3]:X2}，零售 LPCM 是 0xBD");
                int plen = (pes[4] << 8) | pes[5];
                Must(plen == wantLen, $"PES#{i} PES_packet_length={plen}，应为 {wantLen}");
                Must(pes[6] == 0x84, $"PES#{i} flags1=0x{pes[6]:X2}，零售盘 LPCM 是 0x84（data_alignment_indicator）");
                Must(pes[7] == 0x80, $"PES#{i} flags2=0x{pes[7]:X2}，零售盘是 0x80（仅 PTS）");
                Must(pes[8] == 0x05, $"PES#{i} header_data_length={pes[8]}，零售盘是 5");
                long pts = ((long)((pes[9] >> 1) & 0x07) << 30)
                           | ((long)pes[10] << 22)
                           | ((long)((pes[11] >> 1) & 0x7F) << 15)
                           | ((long)pes[12] << 7)
                           | ((long)(pes[13] >> 1) & 0x7F);
                Must(pts == i * 450, $"PES#{i} PTS={pts}，应为 {i * 450}（5ms = 450 tick）");
                var lp = pes.AsSpan(14, 4 + frameDataBytes);
                Must(lp[0] == 0x05 && lp[1] == 0xA0,
                     $"PES#{i} LPCM 帧头 payload_size={lp[0]:X2} {lp[1]:X2}，零售 24bit/48k/2ch 是 05 A0");
                Must(lp[2] == 0x31, $"PES#{i} LPCM 帧头 ch/sr 字节=0x{lp[2]:X2}，零售是 0x31（2ch/48k）");
                Must(lp[3] == 0xC0, $"PES#{i} LPCM 帧头 bits 字节=0x{lp[3]:X2}，零售 24bit 是 0xC0");
                // 载荷小端→大端转换：第 i 帧第 0 个样本 = 源 PCM 的 (i*240*2*3) 起的 3 字节
                int off = i * srcFrameBytes;
                bool samePcm = true;
                for (int k = 0; k < Math.Min(frameDataBytes, 96); k += 3)
                {
                    var s = pcm.AsSpan(off + k, 3);
                    if (lp[4 + k] != s[2] || lp[4 + k + 1] != s[1] || lp[4 + k + 2] != s[0]) { samePcm = false; break; }
                }
                Must(samePcm, $"PES#{i} 音频载荷不是 WAV 小端→大端转换的结果");
            }

            var pmt = FindPmtSection(bytes, pmtPid);
            Must(pmt != null, "输出 m2ts 里找不到 PMT");
            int progInfoLen = ((pmt![10] & 0x0F) << 8) | pmt[11];
            int esStart = 12 + progInfoLen;
            int bodyEnd = 3 + (((pmt[1] & 0x0F) << 8) | pmt[2]) - 4;
            var wantEs = new byte[] { 0x05, 0x08, 0x48, 0x44, 0x4D, 0x56, 0xFF, 0x80, 0x31, 0xFF };
            bool found = false;
            for (int p = esStart; p + 5 <= bodyEnd;)
            {
                int pid = ((pmt[p + 1] & 0x1F) << 8) | pmt[p + 2];
                int infoLen = ((pmt[p + 3] & 0x0F) << 8) | pmt[p + 4];
                if (pid == newPid)
                {
                    found = true;
                    Must(pmt[p] == 0x80, $"PMT 里 0x{newPid:X4} 的 stream_type=0x{pmt[p]:X2}，LPCM 应为 0x80");
                    Must(infoLen == wantEs.Length, $"LPCM ES_info_length={infoLen} ≠ {wantEs.Length}");
                    for (int k = 0; k < wantEs.Length; k++)
                        Must(pmt[p + 5 + k] == wantEs[k],
                             $"LPCM ES_info 第 {k} 字节 = 0x{pmt[p + 5 + k]:X2} ≠ 0x{wantEs[k]:X2}");
                    break;
                }
                p += 5 + infoLen;
            }
            Must(found, $"PMT 里没有新增的 PID 0x{newPid:X4}");

            // 16bit 的 bits 字节不同（零售实测 03 C0 31 40 / ES_info ...31 7F）
            var es16 = LpcmFile.BuildEsInfo(2, 48000, 16);
            Must(es16[9] == 0x7F, $"16bit 的 LPCM ES_info 末字节 = 0x{es16[9]:X2}，零售实测 0x7F");
        });

        c.Item("U9b 裸 PCM（.pcm/.raw）→ 明确报“LPCM 注入未支持”并说明需要什么", () =>
        {
            var p = Path.Combine(tempDir, "U_raw.pcm");
            File.WriteAllBytes(p, new byte[4800]);
            bool threw = false;
            try { LpcmFile.Load(p); }
            catch (InvalidDataException ex) when (ex.Message.Contains("LPCM 注入未支持"))
            {
                threw = true;
                Must(ex.Message.Contains("RIFF/WAVE") || ex.Message.Contains("裸 PCM"),
                     "报错应说明只接受 RIFF/WAVE：" + Flatten(ex.Message));
            }
            Must(threw, "裸 PCM 应明确抛“LPCM 注入未支持”，不能落到 AC-3 解析器报神秘错误");
        });
    }

    /// <summary>合成 LPCM PCM 数据（小端，确定性图案，便于验证大端转换）。</summary>
    private static byte[] BuildLpcmPcm(int frames, int samplesPerFrame, int channels, int bytesPerSample)
    {
        var pcm = new byte[frames * samplesPerFrame * channels * bytesPerSample];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (byte)((i * 7 + 3) & 0xFF);
        return pcm;
    }

    /// <summary>合成标准 RIFF/WAVE（PCM）文件内容。</summary>
    private static byte[] BuildWav(byte[] pcm, int channels, int sampleRate, int bits)
    {
        int blockAlign = channels * ((bits + 4) >> 3);
        var h = new List<byte>();
        void A32(uint v) { h.Add((byte)v); h.Add((byte)(v >> 8)); h.Add((byte)(v >> 16)); h.Add((byte)(v >> 24)); }
        void A16(ushort v) { h.Add((byte)v); h.Add((byte)(v >> 8)); }
        h.AddRange("RIFF"u8.ToArray());
        A32((uint)(36 + pcm.Length));
        h.AddRange("WAVE"u8.ToArray());
        h.AddRange("fmt "u8.ToArray());
        A32(16);
        A16(1);                          // PCM
        A16((ushort)channels);
        A32((uint)sampleRate);
        A32((uint)(sampleRate * blockAlign));
        A16((ushort)blockAlign);
        A16((ushort)bits);
        h.AddRange("data"u8.ToArray());
        A32((uint)pcm.Length);
        h.AddRange(pcm);
        return h.ToArray();
    }

    private static string Hex(byte[] b) => string.Join(" ", b.Select(x => x.ToString("X2")));    /// <summary>
    /// 把合成 TrueHD 首帧 major sync 的 substreams 字段（sync 起第 16 字节高 4 位）改成指定值，
    /// 并按 ffmpeg/TrueHdFile 同一算法重算 16-bit checksum（否则参数一致性检查会报失败）。
    /// </summary>
    private static void PatchTrueHdSubstreams(byte[] es, int frameSize, int substreams)
    {
        Must(es.Length >= frameSize, "合成 TrueHD 流太短");
        int sync = 4;                                    // 帧头 4 字节之后是 major sync
        Must(es[sync] == 0xF8 && es[sync + 1] == 0x72 && es[sync + 2] == 0x6F,
             "合成 TrueHD 首帧不是 major sync");
        es[sync + 16] = (byte)((es[sync + 16] & 0x0F) | ((substreams & 0x0F) << 4));
        TrueHdFile.WriteMajorSyncChecksum(es.AsSpan(sync, 28), 28);
    }
}
