using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 自检套件【O】组：CLPI 规范化重建（EP_map 的 I_end 分档 / EP_stream_type / 严格 PTS 匹配 /
/// SequenceInfo 同步 / 回读自检 / 3D 扩展段字节守恒）。
/// 独立成 partial 文件，避免与其它组的改动互相干扰。
/// </summary>
public static partial class SelfTest
{
    // ================================================================ O. CLPI 规范化重建

    private sealed class TestCpiStream
    {
        public ushort Pid;
        public byte Coding;                 // ProgramInfo 的 stream_coding_type
        public int EpStreamType;            // 原 CLPI 里写的 EP_stream_type（测试旧值保持/纠正）
        public readonly List<(long Pts, long Spn, int End, bool Angle)> Fines = new();
    }

    private static void RunClpiNorm(Checklist c, string tempDir, string? kiki, string? dragon)
    {
        c.Line("");
        c.Line("【O】CLPI 规范化重建（I_end 分档 / EP_stream_type / 严格 PTS 匹配 / SequenceInfo / 回读自检）");

        c.Item("O1 I_end_position_offset 阈值表逐档对齐 tsMuxer（非 4K 6 档 + 4K 6 档）", () =>
        {
            // 非 4K（tsMuxer tsPacket.cpp:946-957 / bdmvkit clip.py:19-21）
            (long Bytes, int Tier)[] non4k =
            {
                (0, 0), (1, 1), (131071, 1), (131072, 2), (262143, 2), (262144, 3),
                (393215, 3), (393216, 4), (589823, 4), (589824, 5), (917503, 5), (917504, 6),
                (1310719, 6), (1310720, 7), (2L * 1024 * 1024, 7),
            };
            foreach (var (bytes, tier) in non4k)
                Must(ClpiRebuild.EndPositionOffset(bytes, false) == tier,
                     $"非 4K：AU {bytes} 字节应为 {tier} 档，实际 {ClpiRebuild.EndPositionOffset(bytes, false)}");

            // 4K（tsMuxer tsPacket.cpp:929-942）：同样 2MB 的 AU 在 UHD 盘应落到第 3 档（不是 1 档）
            (long Bytes, int Tier)[] uhd =
            {
                (1, 1), (786431, 1), (786432, 2), (1572863, 2), (1572864, 3), (2359295, 3),
                (2359296, 4), (3145727, 4), (3145728, 5), (3932159, 5), (3932160, 6),
                (4718591, 6), (4718592, 7), (2L * 1024 * 1024, 3),
            };
            foreach (var (bytes, tier) in uhd)
                Must(ClpiRebuild.EndPositionOffset(bytes, true) == tier,
                     $"4K：AU {bytes} 字节应为 {tier} 档，实际 {ClpiRebuild.EndPositionOffset(bytes, true)}");

            Must(ClpiRebuild.EndPositionOffsetForPackets(683, false) == 2, "683 包 × 192 = 131136 字节应为 2 档");
            Must(ClpiRebuild.EndPositionOffsetForPackets(682, false) == 1, "682 包 × 192 = 130944 字节应为 1 档");
        });

        c.Item("O2 PTS 33 位拆分越界必须报错（不置 0）+ EP_stream_type 按流类型分类", () =>
        {
            Must(!ClpiRebuild.TrySplitPts(-1, out _, out _), "负 PTS 应判为越界");
            Must(!ClpiRebuild.TrySplitPts(1L << 33, out _, out _), "PTS = 2^33 应判为越界");
            Must(!ClpiRebuild.TrySplitPts(long.MaxValue, out _, out _), "PTS = long.MaxValue 应判为越界");
            foreach (long pts in new[] { 0L, 1048560L, 473067520L, (1L << 33) - 1 })
            {
                Must(ClpiRebuild.TrySplitPts(pts, out int coarse, out int fine), $"PTS={pts} 应可拆分");
                Must(coarse == (int)((pts >> 19) & 0x3FFF), $"PTS={pts} 的 coarse 应为 (PTS>>19)&0x3FFF，实际 {coarse}");
                Must(fine == (int)((pts >> 9) & 0x7FF), $"PTS={pts} 的 fine 应为 (PTS>>9)&0x7FF，实际 {fine}");
            }

            Must(ClpiFile.EpStreamTypeForCoding(0x1B) == 1, "H.264 应为 EP_stream_type=1");
            Must(ClpiFile.EpStreamTypeForCoding(0x24) == 1, "HEVC 应为 EP_stream_type=1");
            Must(ClpiFile.EpStreamTypeForCoding(0x20) == 1, "MVC 基础 CPI 应为 EP_stream_type=1");
            Must(ClpiFile.EpStreamTypeForCoding(0x81) == 3, "AC-3 主音频应为 EP_stream_type=3");
            Must(ClpiFile.EpStreamTypeForCoding(0x86) == 3, "DTS-HD MA 主音频应为 EP_stream_type=3");
            Must(ClpiFile.EpStreamTypeForCoding(0xA1) == 4, "E-AC-3 次音频应为 EP_stream_type=4");
            Must(ClpiFile.EpStreamTypeForCoding(0xA2) == 4, "DTS-HD 次音频应为 EP_stream_type=4");
            Must(ClpiFile.EpStreamTypeForCoding(0x90) == 0, "PGS 不属于 EP_map 的流类型（应回退）");
        });

        // 合成 5 个 H.264 AU：IDR、非 IDR I 帧、IDR、非 IDR P 帧、IDR（PTS 用 23.976fps 的 3754 步进）
        var pts = new long[5];
        for (int k = 0; k < 5; k++) pts[k] = 1048560 + k * 3754L;
        var packets = new List<(ushort, bool, byte[])>();
        for (int k = 0; k < 5; k++)
        {
            var vcl = k switch
            {
                1 or 3 => H264NonIdrI(),        // 非 IDR I 帧（slice_type=7）
                2 => H264NonIdr(),             // 非 IDR P 帧（不应成为入口点）
                _ => H264Idr(),
            };
            var es = Concat(H264Aud(), H264Sps(), vcl, Repeat(0xFF, 40));
            packets.Add((VideoPid, true, Concat(PesHeader(pts[k], es.Length), es)));
        }
        var m2ts = Path.Combine(tempDir, "O_ep.m2ts");
        File.WriteAllBytes(m2ts, BuildM2ts(packets));
        var scan = EpScan.ScanEx(m2ts, new[] { VideoPid });

        c.Item("O3 EpScan 把非 IDR I 帧也识别为入口点（零售盘实测需要），P 帧不算", () =>
        {
            var list = scan.Entries[VideoPid];
            var wantIdx = new[] { 0, 1, 3, 4 };      // IDR / 非 IDR I / 非 IDR I / IDR；k=2 的 P 帧不算
            Must(list.Count == wantIdx.Length,
                 $"应识别 {wantIdx.Length} 个入口点（IDR + 非 IDR I），实际 {list.Count}（P 帧不应登记）");
            for (int i = 0; i < list.Count; i++)
            {
                Must(list[i].Pts == pts[wantIdx[i]],
                     $"第 {i} 个入口点 PTS 应为 {pts[wantIdx[i]]}，实际 {list[i].Pts}");
                Must(list[i].Spn == wantIdx[i], $"第 {i} 个入口点 SPN 应为 {wantIdx[i]}，实际 {list[i].Spn}");
                Must(list[i].AuBytes == 192, $"第 {i} 个入口点 AU 字节数应为 192，实际 {list[i].AuBytes}");
            }
            Must(scan.Range.IsKnown && scan.Range.FirstPts == pts[0], "PTS 范围首值应等于首 AU 的 PTS");
            Must(scan.Range.Step == 3754, $"末帧步长应为 3754，实际 {scan.Range.Step}");
        });

        c.Item("O4 重建：EP_stream_type / 严格 PTS 匹配 / I_end 分档 / angle 保留 / SequenceInfo 同步 / 回读自检", () =>
        {
            var scanList = scan.Entries[VideoPid];
            var oldStream = new TestCpiStream { Pid = VideoPid, Coding = 0x1B, EpStreamType = 1 };
            for (int i = 0; i < scanList.Count; i++)
                oldStream.Fines.Add((Floor512(scanList[i].Pts), i + 7, 1, i == 1));   // 第 1 条故意带 angle 标记
            var oldClpi = Path.Combine(tempDir, "O_old.clpi");
            File.WriteAllBytes(oldClpi, BuildTestClpi(new[] { oldStream }, 6000000, 5,
                                                     new[] { (presentationStart: 524280u, presentationEnd: 236550695u) }));

            var newClpi = Path.Combine(tempDir, "O_new.clpi");
            var msg = ClpiRebuild.Rebuild(oldClpi, newClpi, scan, scan.TotalPackets);
            Must(msg.Contains("EP_stream_type 0x1011:1"), "消息应报告 EP_stream_type=1：" + msg);
            Must(msg.Contains("回读自检 ✓"), "应通过回读自检：" + msg);

            var m = ClpiFile.Parse(newClpi);
            Must(m.Cpi.Count == 1, $"应仍是 1 个 EP 流，实际 {m.Cpi.Count}");
            var st = m.Cpi[0];
            Must(st.EpStreamType == 1, $"EP_stream_type 应为 1，实际 {st.EpStreamType}");
            var fines = m.EnumerateFine(st);
            Must(fines.Count == scanList.Count, $"条目数应为 {scanList.Count}，实际 {fines.Count}");
            for (int i = 0; i < scanList.Count; i++)
            {
                var (p, spn, angle, endOffset) = fines[i];
                Must(p == Floor512(scanList[i].Pts), $"第 {i} 条 PTS 应为 {Floor512(scanList[i].Pts)}，实际 {p}");
                Must(spn == scanList[i].Spn, $"第 {i} 条 SPN 应为 {scanList[i].Spn}，实际 {spn}");
                int wantEnd = ClpiRebuild.EndPositionOffset(scanList[i].AuBytes, false);
                Must(endOffset == wantEnd, $"第 {i} 条 I_end_position_offset 应为 {wantEnd}，实际 {endOffset}");
                Must(angle == (i == 1), $"第 {i} 条 is_angle_change_point 应保留原值 {(i == 1)}，实际 {angle}");
            }
            // coarse 表：SPN 写整条（读取端再 &~0x1FFFF），PTS 的 bit19 在 coarse 的 bit0
            for (int g = 0; g < st.Coarse.Count; g++)
            {
                var coarse = st.Coarse[g];
                long firstPts = ((long)(coarse.Pts14 & 0x3FFE) << 19) + ((long)st.Fine[coarse.RefFineId].Pts11 << 9);
                Must(coarse.Pts14 == (int)((firstPts >> 19) & 0x3FFF),
                     $"第 {g} 组 coarse PTS 应为 (PTS>>19)&0x3FFF（含 bit19），实际 {coarse.Pts14}");
                Must(coarse.Spn == (uint)scanList[coarse.RefFineId].Spn,
                     $"第 {g} 组 coarse SPN 应为该组首条的整条 SPN {scanList[coarse.RefFineId].Spn}，实际 {coarse.Spn}");
            }
            // SequenceInfo / ClipInfo
            var stc = m.Sequences[0].Stcs[0];
            uint wantSeqStart = (uint)(scan.Range.FirstPts / 2);
            uint wantSeqEnd = (uint)((scan.Range.LastPts + scan.Range.Step) / 2);
            Must(stc.PresentationStart == wantSeqStart, $"presentation_start 应为 {wantSeqStart}，实际 {stc.PresentationStart}");
            Must(stc.PresentationEnd == wantSeqEnd, $"presentation_end 应为 {wantSeqEnd}，实际 {stc.PresentationEnd}");
            Must(m.RecordingRate == 6000000, $"TS_recording_rate 应保留 6000000，实际 {m.RecordingRate}");
            Must(m.SourcePackets == (uint)scan.TotalPackets, $"source_packets 应为 {scan.TotalPackets}，实际 {m.SourcePackets}");
            Must(m.ClipMarkLength == 14, $"ClipMark 应原样保留 14 字节，实际 {m.ClipMarkLength}");
        });

        c.Item("O4b CLPI 对齐填充：ProgramInfo 后带 00 填充（如 178 字节后 2 字节）时，追加流后 CPI 仍可解析", () =>
        {
            // 死亡诗社/移动的急救室 这类盘的 CLPI：ProgramInfo 长度不是 4 的倍数，后面补 2 字节 00 再放 CPI。
            // 旧实现把 ProgramInfo 与新流直接拼在 CPI 前，没有保留这 2 字节 → CPI 指针错位，
            // 重建时 ClpiFile.Parse 报「EP_map 头越界」。本测试锁住这个场景。
            var padStream = new TestCpiStream { Pid = VideoPid, Coding = 0x1B, EpStreamType = 1 };
            var padScan = scan.Entries[VideoPid];
            for (int i = 0; i < padScan.Count; i++)
                padStream.Fines.Add((Floor512(padScan[i].Pts), i + 7, 1, false));

            var baseClpi = Path.Combine(tempDir, "O4b_base.clpi");
            File.WriteAllBytes(baseClpi, BuildTestClpi(new[] { padStream }, 6000000, 5,
                                                       new[] { (presentationStart: 524280u, presentationEnd: 236550695u) }));

            static uint G32(byte[] a, int o) => (uint)((a[o] << 24) | (a[o + 1] << 16) | (a[o + 2] << 8) | a[o + 3]);
            static void P32(byte[] a, int o, uint v)
            {
                a[o] = (byte)(v >> 24); a[o + 1] = (byte)(v >> 16); a[o + 2] = (byte)(v >> 8); a[o + 3] = (byte)v;
            }

            var bb = File.ReadAllBytes(baseClpi);
            int progA = (int)G32(bb, 12), cpiA = (int)G32(bb, 16), markA = (int)G32(bb, 20), extA = (int)G32(bb, 24);
            int gapAt = progA + 4 + (int)G32(bb, progA);
            Must(gapAt == cpiA, "测试前提：BuildTestClpi 的 ProgramInfo 与 CPI 应首尾相接");

            // 在 ProgramInfo 与 CPI 之间插入 2 字节 00 填充，并把 CPI / ClipMark / Extension 地址 +2
            var padded = new byte[bb.Length + 2];
            Array.Copy(bb, 0, padded, 0, gapAt);
            Array.Copy(bb, gapAt, padded, gapAt + 2, bb.Length - gapAt);
            P32(padded, 16, (uint)(cpiA + 2));
            P32(padded, 20, (uint)(markA + 2));
            if (extA > 0) P32(padded, 24, (uint)(extA + 2));
            var paddedPath = Path.Combine(tempDir, "O4b_padded.clpi");
            File.WriteAllBytes(paddedPath, padded);
            Must(ClpiFile.Parse(paddedPath).Cpi.Count == 1, "带 2 字节填充的 CLPI 应可解析");

            // 追加一条音轨流（ProgramInfo +24 → 又会出现新的填充），之后必须仍能解析
            var outPath = Path.Combine(tempDir, "O4b_out.clpi");
            BdmvWriter.AppendAudioToClpi(paddedPath, outPath, 0x1103, "chi", 2, 48000, 0x81);
            var mo = ClpiFile.Parse(outPath);
            Must(mo.Programs.Count == 1 && mo.Programs[0].Streams.Count == 2,
                 $"追加后 ProgramInfo 应有 2 条流，实际 {mo.Programs[0].Streams.Count}");
            Must(mo.Cpi.Count == 1, $"追加后 CPI 应仍可解析出 1 条 EP 流，实际 {mo.Cpi.Count}");
            Must(mo.CpiAddress == cpiA + 2 + 24, $"CPI 地址应为 {cpiA + 2 + 24}，实际 {mo.CpiAddress}");
        });

        c.Item("O5 PTS 精确匹配失败必须报错（含 PID/PTS 上下文），不得就近取", () =>
        {
            var scanList = scan.Entries[VideoPid];
            var oldStream = new TestCpiStream { Pid = VideoPid, Coding = 0x1B, EpStreamType = 1 };
            oldStream.Fines.Add((Floor512(scanList[0].Pts), 0, 1, false));
            oldStream.Fines.Add((Floor512(scanList[2].Pts) + 512, 2, 1, false));   // 与扫描值差 1 个量化格
            var oldClpi = Path.Combine(tempDir, "O_miss.clpi");
            File.WriteAllBytes(oldClpi, BuildTestClpi(new[] { oldStream }, 0, 3, Array.Empty<(uint, uint)>()));
            var newClpi = Path.Combine(tempDir, "O_miss_new.clpi");
            bool thrown = false;
            try
            {
                ClpiRebuild.Rebuild(oldClpi, newClpi, scan, scan.TotalPackets);
            }
            catch (InvalidDataException ex)
            {
                thrown = true;
                Must(ex.Message.Contains("不就近取"), "异常消息应说明不就近取：" + ex.Message);
                Must(ex.Message.Contains("0x1011"), "异常消息应带 PID：" + ex.Message);
                Must(ex.Message.Contains("PTS="), "异常消息应带 PTS：" + ex.Message);
            }
            Must(thrown, "PTS 对不上时应抛 InvalidDataException，不能静默重建");
            Must(!File.Exists(newClpi), "失败时不应产出输出文件");
        });

        c.Item("O6 音频-only CLPI：EP_stream_type 取 3（主音频）/ 4（次音频），不写死 1", () =>
        {
            foreach (var (coding, want) in new[] { ((byte)0x81, 3), ((byte)0x86, 3), ((byte)0xA1, 4) })
            {
                var s = new TestCpiStream { Pid = 0x1100, Coding = coding, EpStreamType = 1 };  // 旧值故意写错
                for (int i = 0; i < 3; i++) s.Fines.Add((1048560 + i * 2000, i, 1, false));
                var oldClpi = Path.Combine(tempDir, $"O_audio_{coding:X2}.clpi");
                File.WriteAllBytes(oldClpi, BuildTestClpi(new[] { s }, 0, 3, Array.Empty<(uint, uint)>()));
                var manual = new Dictionary<ushort, List<EpScan.Entry>>
                {
                    [0x1100] = Enumerable.Range(0, 3).Select(i => new EpScan.Entry
                    {
                        Pts = 1048560 + i * 2000L,
                        Spn = i * 10L,
                        AuBytes = 2000,
                    }).ToList(),
                };
                var newClpi = Path.Combine(tempDir, $"O_audio_{coding:X2}_new.clpi");
                ClpiRebuild.Rebuild(oldClpi, newClpi, manual, 100);
                var m = ClpiFile.Parse(newClpi);
                Must(m.Cpi[0].EpStreamType == want,
                     $"coding 0x{coding:X2} 的 EP_stream_type 应为 {want}，实际 {m.Cpi[0].EpStreamType}");
            }
        });

        c.Item("O7 调用方没扫描的 PID：流块原样保留并明确报告，不静默错配", () =>
        {
            var scanList = scan.Entries[VideoPid];
            var main = new TestCpiStream { Pid = VideoPid, Coding = 0x1B, EpStreamType = 1 };
            for (int i = 0; i < scanList.Count; i++) main.Fines.Add((Floor512(scanList[i].Pts), i, 1, false));
            var second = new TestCpiStream { Pid = 0x1015, Coding = 0x1B, EpStreamType = 1 };
            for (int i = 0; i < 3; i++) second.Fines.Add((1048560 + i * 3000, 100 + i, 2, i == 0));
            var oldClpi = Path.Combine(tempDir, "O_two.clpi");
            var oldBytes = BuildTestClpi(new[] { main, second }, 0, 3, Array.Empty<(uint, uint)>());
            File.WriteAllBytes(oldClpi, oldBytes);

            var newClpi = Path.Combine(tempDir, "O_two_new.clpi");
            var msg = ClpiRebuild.Rebuild(oldClpi, newClpi, scan, scan.TotalPackets);
            Must(msg.Contains("原样保留"), "消息应说明有流块原样保留：" + msg);

            var before = ClpiFile.Parse(oldBytes);
            var after = ClpiFile.Parse(File.ReadAllBytes(newClpi));
            Must(after.Cpi.Count == 2, $"应仍有 2 个 EP 流，实际 {after.Cpi.Count}");
            Must(after.Cpi[1].EpStreamType == before.Cpi[1].EpStreamType, "未扫描流的 EP_stream_type 应原样保留");
            Must(after.Cpi[1].BlockLength == before.Cpi[1].BlockLength, "未扫描流的流块长度应不变");
            bool blockSame = File.ReadAllBytes(newClpi).AsSpan(after.Cpi[1].BlockStart, after.Cpi[1].BlockLength)
                .SequenceEqual(oldBytes.AsSpan(before.Cpi[1].BlockStart, before.Cpi[1].BlockLength));
            Must(blockSame, "未扫描流的流块字节应逐字节保留");
            Must(after.Cpi[0].FineCount == scanList.Count, "已扫描流的条目数应不变");
        });

        var realCases = new List<(string Path, bool WantUhd, string Name)>();
        if (dragon != null)
        {
            var p = Path.Combine(dragon, "CLIPINF", "00002.clpi");
            if (File.Exists(p)) realCases.Add((p, false, "龙之谷 00002"));
        }
        if (kiki != null)
        {
            var p = Path.Combine(kiki, "CLIPINF", "00001.clpi");
            if (File.Exists(p)) realCases.Add((p, true, "魔女宅急便 00001"));
        }
        if (realCases.Count == 0)
        {
            c.Skip("O8 真实盘 coarse 表回归", "找不到零售盘 CLPI 素材（I: 盘）");
        }
        else
        {
            c.Item("O8 真实盘回归：用 PTS/SPN 分档规则重算零售盘 coarse 表逐项一致，且 UHD 判定正确", () =>
            {
                foreach (var (path, wantUhd, name) in realCases)
                {
                    var m = ClpiFile.Parse(path);
                    Must(m.IsUhd == wantUhd, $"{name}：IsUhd 应为 {wantUhd}，实际 {m.IsUhd}");
                    foreach (var st in m.Cpi)
                    {
                        var fines = m.EnumerateFine(st);
                        Must(fines.Count == st.FineCount, $"{name}：coarse 覆盖的 fine 条目数应等于 {st.FineCount}");
                        var groups = new List<(int RefFine, int Pts14, uint Spn)>();
                        long lastCoarse = long.MinValue, lastBase = long.MinValue;
                        for (int i = 0; i < fines.Count; i++)
                        {
                            long p = fines[i].Pts;
                            long baseSpn = fines[i].Spn & ~0x1FFFFL;
                            if (groups.Count == 0 || (p >> 19) != lastCoarse || baseSpn != lastBase)
                            {
                                groups.Add((i, (int)((p >> 19) & 0x3FFF), (uint)fines[i].Spn));
                                lastCoarse = p >> 19;
                                lastBase = baseSpn;
                            }
                        }
                        Must(groups.Count == st.CoarseCount,
                             $"{name}：按 (PTS>>19, SPN&~0x1FFFF) 变化分组应得 {st.CoarseCount} 组，实际 {groups.Count}");
                        for (int g = 0; g < Math.Min(groups.Count, st.Coarse.Count); g++)
                        {
                            var want = groups[g];
                            var got = st.Coarse[g];
                            Must(got.RefFineId == want.RefFine,
                                 $"{name} 第 {g} 组 ref_to_EP_fine_id 应为 {want.RefFine}，实际 {got.RefFineId}");
                            Must(got.Pts14 == want.Pts14,
                                 $"{name} 第 {g} 组 PTS_EP_coarse 应为 {want.Pts14}，实际 {got.Pts14}");
                            Must(got.Spn == want.Spn,
                                 $"{name} 第 {g} 组 SPN_EP_coarse 应为整条 SPN {want.Spn}，实际 {got.Spn}");
                        }
                    }
                }
            });
        }

        var smallClpi = dragon != null ? Path.Combine(dragon, "CLIPINF", "00026.clpi") : null;
        var smallM2ts = dragon != null ? Path.Combine(dragon, "STREAM", "00026.m2ts") : null;
        if (smallClpi == null || !File.Exists(smallClpi) || smallM2ts == null || !File.Exists(smallM2ts))
        {
            // 龙之谷是 ISO 素材（未挂载时不可读）；退回本机可直接读的魔女宅急便小 clip
            smallClpi = kiki != null ? Path.Combine(kiki, "CLIPINF", "00004.clpi") : null;
            smallM2ts = kiki != null ? Path.Combine(kiki, "STREAM", "00004.m2ts") : null;
        }
        if (smallClpi == null || !File.Exists(smallClpi) || smallM2ts == null || !File.Exists(smallM2ts))
        {
            c.Skip("O9 真实盘小 clip 往返逐字节", "缺少 00026.clpi / 00026.m2ts（龙之谷）或 00004（魔女宅急便）素材");
        }
        else
        {
            c.Item("O9 真实盘小 clip 往返：重建后与原盘 CLPI 逐字节相同", () =>
            {
                var before = File.ReadAllBytes(smallClpi);
                var s = EpScan.ScanEx(smallM2ts, ClpiFile.VideoPids(before));
                var dst = Path.Combine(tempDir, "O_small.clpi");
                var msg = ClpiRebuild.Rebuild(smallClpi, dst, s, s.TotalPackets);
                Must(msg.Contains("回读自检 ✓"), "应通过回读自检：" + msg);
                var after = File.ReadAllBytes(dst);
                Must(after.Length == before.Length, $"重建后长度 {after.Length} 应等于原盘 {before.Length}");
                Must(after.AsSpan().SequenceEqual(before), "重建后的 CLPI 应与原盘逐字节相同");
            });
        }
    }

    // ================================================================ 合成 CLPI

    /// <summary>
    /// 生成一份含完整段表的 CLPI：ClipInfo（含 TS_recording_rate / source_packets）+
    /// SequenceInfo + ProgramInfo（逐流 coding type）+ CPI（可多流）+ ClipMark（14 字节 1 条）。
    /// 布局与零售盘一致（见 docs/deep-bluray-repos.md §11.1）。
    /// </summary>
    private static byte[] BuildTestClpi(IReadOnlyList<TestCpiStream> streams, uint recordingRate,
                                        uint sourcePackets, IReadOnlyList<(uint presentationStart, uint presentationEnd)> seq)
    {
        var bytes = new List<byte>();
        void A16(ushort v) { bytes.Add((byte)(v >> 8)); bytes.Add((byte)v); }
        void A32(uint v) { bytes.Add((byte)(v >> 24)); bytes.Add((byte)(v >> 16)); bytes.Add((byte)(v >> 8)); bytes.Add((byte)v); }
        void A8(byte v) => bytes.Add(v);

        for (int i = 0; i < ClpiFile.HeaderSize; i++) bytes.Add(0);
        // "HDMV" + version
        bytes[0] = (byte)'H'; bytes[1] = (byte)'D'; bytes[2] = (byte)'M'; bytes[3] = (byte)'V';
        bytes[4] = (byte)'0'; bytes[5] = (byte)'2'; bytes[6] = (byte)'0'; bytes[7] = (byte)'0';

        // ---- ClipInfo ----
        const int clipInfoLen = 48;
        int clipInfoAt = bytes.Count;
        A32(clipInfoLen);
        A16(0);
        A8(1);                          // clip_stream_type = 1（AV stream）
        A8(1);                          // application_type = 1
        A32(0);                         // reserved(31) + is_ATC_delta(1)
        A32(recordingRate);
        A32(sourcePackets);
        A16(30);                        // TS_type_info 长度
        A8(0x80);                       // validity flags
        bytes.AddRange("HDMV"u8.ToArray());
        for (int i = 0; i < 9 + 16; i++) A8(0);
        Must(bytes.Count - clipInfoAt == 4 + clipInfoLen, "测试用 ClipInfo 长度自洽");

        // ---- SequenceInfo ----
        int seqAt = bytes.Count;
        A32(20);                        // 内容长度：2 + (6 + 12×N)
        A8(0); A8(1);                   // reserved(8) + num_ATC = 1
        A32(0);                         // SPN_ATC_start
        A8((byte)seq.Count); A8(0);     // num_STC + reserved
        for (int i = 0; i < seq.Count; i++)
        {
            A16(0x1001);                // PCR_PID
            A32(0);                     // SPN_STC_start
            A32(seq[i].presentationStart);
            A32(seq[i].presentationEnd);
        }

        // ---- ProgramInfo ----
        int progAt = bytes.Count;
        A32(0);                         // 长度占位
        int progContentStart = bytes.Count;
        A8(0); A8(1);                   // reserved(8) + num_program_sequences = 1
        A32(0);                         // SPN_program_sequence_start
        A16(0x0100);                    // program_map_PID
        A8((byte)streams.Count); A8(0);
        foreach (var s in streams)
        {
            A16(s.Pid);
            A8(21);                     // stream_coding_info 长度 = 21（与零售盘一致 → 每项 24 字节）
            A8(s.Coding);
            A8(0x61); A8(0x30); A8(0); A8(0);
            for (int i = 0; i < 16; i++) A8(0);   // 属性其余 16 字节（24 字节定长项）
        }
        int progLen = bytes.Count - progContentStart;
        bytes[progAt] = (byte)(progLen >> 24); bytes[progAt + 1] = (byte)(progLen >> 16);
        bytes[progAt + 2] = (byte)(progLen >> 8); bytes[progAt + 3] = (byte)progLen;

        // ---- CPI ----
        int cpiAt = bytes.Count;
        A32(0);
        A8(0x00); A8(0x01);             // reserved(12) + CPI_type = 1
        A8(0x00); A8((byte)streams.Count);

        var blocks = new List<byte[]>();
        var coarseCounts = new List<int>();
        foreach (var s in streams)
        {
            var groups = new List<(int RefFine, int Pts14, uint Spn)>();
            long lastCoarse = long.MinValue, lastBase = long.MinValue;
            for (int i = 0; i < s.Fines.Count; i++)
            {
                long p = s.Fines[i].Pts;
                Must(ClpiRebuild.TrySplitPts(p, out int cp, out _), $"测试用 PTS {p} 应可拆分");
                long baseSpn = s.Fines[i].Spn & ~0x1FFFFL;
                if (groups.Count == 0 || (p >> 19) != lastCoarse || baseSpn != lastBase)
                {
                    groups.Add((i, cp, (uint)s.Fines[i].Spn));
                    lastCoarse = p >> 19;
                    lastBase = baseSpn;
                }
            }
            var w = new SelfTestBitWriter();
            w.Write(4 + groups.Count * 8, 32);
            foreach (var g in groups) { w.Write(g.RefFine, 18); w.Write(g.Pts14, 14); w.Write((int)g.Spn, 32); }
            for (int i = 0; i < s.Fines.Count; i++)
            {
                Must(ClpiRebuild.TrySplitPts(s.Fines[i].Pts, out _, out int fp), $"测试用 PTS {s.Fines[i].Pts} 应可拆分");
                long baseSpn = s.Fines[i].Spn & ~0x1FFFFL;
                w.Write(s.Fines[i].Angle ? 1 : 0, 1);
                w.Write(s.Fines[i].End, 3);
                w.Write(fp, 11);
                w.Write((int)(s.Fines[i].Spn - baseSpn), 17);
            }
            var block = w.ToArray();
            blocks.Add(block);
            coarseCounts.Add(groups.Count);
        }

        int rel = 2 + streams.Count * 12;
        for (int i = 0; i < streams.Count; i++)
        {
            var w = new SelfTestBitWriter();
            w.Write(streams[i].Pid, 16);
            w.Write(0, 10);
            w.Write(streams[i].EpStreamType, 4);
            w.Write(coarseCounts[i], 16);
            w.Write(streams[i].Fines.Count, 18);
            w.Write(rel, 32);
            bytes.AddRange(w.ToArray());
            rel += blocks[i].Length;
        }
        foreach (var b in blocks) bytes.AddRange(b);
        int cpiLen = bytes.Count - cpiAt - 4;
        bytes[cpiAt] = (byte)(cpiLen >> 24); bytes[cpiAt + 1] = (byte)(cpiLen >> 16);
        bytes[cpiAt + 2] = (byte)(cpiLen >> 8); bytes[cpiAt + 3] = (byte)cpiLen;

        // ---- ClipMark（1 条 14 字节 mark，用于验证地址平移后内容守恒）----
        int markAt = bytes.Count;
        A32(14); A16(1);
        A8(0); A8(1); A16(0); A32(90000); A16(0xFFFF); A32(0);

        // ---- 扩展段：长度 0（地址平移的最简形态）----
        int extAt = bytes.Count;
        A32(0);

        // 回填头部地址表
        void SetAddr(int headerOffset, int value)
        {
            bytes[headerOffset] = (byte)(value >> 24); bytes[headerOffset + 1] = (byte)(value >> 16);
            bytes[headerOffset + 2] = (byte)(value >> 8); bytes[headerOffset + 3] = (byte)value;
        }
        SetAddr(8, seqAt);
        SetAddr(12, progAt);
        SetAddr(16, cpiAt);
        SetAddr(20, markAt);
        SetAddr(24, extAt);
        return bytes.ToArray();
    }

    /// <summary>H.264 非 IDR I 帧：NAL type 1，slice_type=7（ue 编码后首字节 0xB0）。</summary>
    private static byte[] H264NonIdrI() => new byte[] { 0x00, 0x00, 0x01, 0x41, 0xB0, 0x00 };
}
