using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 【T】兼容性修复回归组（对应 docs/compat-survey.md 的 A1/A2 跨包 PMT、A3 事务输出、4.1 多角度守卫）：
///   T1  跨 3 个 TS 包、续包与其他流交织的 PMT：删 3 条音轨 + 加 1 条字幕 → PMT 条目/包数/CRC/视频 PID 全部正确
///   T2  PMT 在 clip 中途变化 → 中止（不静默按首个模板改写）
///   T3  PMT PID 不存在 → 中止，且不产出任何输出文件
///   T4  PMT 改写后超过 PSI 段上限 → 中止，且不产出任何输出文件
///   T5  事务式输出（FileTransaction）：回滚后输出目录与操作前完全一致（文件列表/大小/时间戳）
///   T6  合成多角度 MPLS：MplsParser 解析出 angle_count，注入/删流前被拒绝
///   T7  真实盘素材上的 --apply2 第三步失败 → 整体回滚，输出目录与操作前一致（目录快照对比）
/// </summary>
public static partial class SelfTest
{
    private sealed class PmtOccurrenceProbe
    {
        public byte[] Section = Array.Empty<byte>();
        public int RecordCount;
    }

    // ================================================================ 入口

    private static void RunCompat(Checklist c, string tempDir, string? kikiBdmv)
    {
        c.Line("");
        c.Line("【T】兼容性修复回归（跨包 PMT / 事务回滚 / 多角度守卫）");
        RunCompatPmt(c, tempDir);
        RunCompatTransaction(c, tempDir);
        RunCompatMultiAngle(c, tempDir);
        RunCompatApply2Rollback(c, tempDir, kikiBdmv);
    }

    // ================================================================ T1~T4：跨包 PMT

    private static void RunCompatPmt(Checklist c, string tempDir)
    {
        const ushort pmtPid = 0x0100;
        const ushort videoPid = 0x1011;

        // 70 条流 → PMT section = 22 + 5×70 = 372 字节（> 2×184，必须跨 3 个 TS 包）
        var streams = new List<(ushort Pid, byte Type)> { (videoPid, (byte)0x24) };
        for (int i = 0; i < 12; i++) streams.Add(((ushort)(0x1100 + i), (byte)0x81));
        for (int i = 0; i < 34; i++) streams.Add(((ushort)(0x12A0 + i), (byte)0x90));
        for (int i = 0; i < 23; i++) streams.Add(((ushort)(0x1300 + i), (byte)0x90));
        Must(streams.Count == 70, "合成 PMT 流数应为 70");

        var pmtPayload = SynthPmtSection(videoPid, streams.ToArray());   // 含 pointer_field
        var pmtSectionLen = pmtPayload.Length - 1;
        Must(pmtSectionLen == 372, $"合成 PMT section 应为 372 字节，实际 {pmtSectionLen}");
        Must(SplitPayload(pmtPayload).Count == 3, "372 字节的 PMT 应占用 3 个 TS 包");

        var supPath = Path.Combine(tempDir, "T_sub.sup");
        BuildSyntheticSup(supPath, new[]
        {
            (Pts: 1000L, Payload: new byte[] { 0x10, 0x00, 0x00, 0x00 }),
            (Pts: 2000L, Payload: new byte[] { 0x10, 0x00, 0x00, 0x01 }),
            (Pts: 3000L, Payload: new byte[] { 0x10, 0x00, 0x00, 0x02 }),
        });

        var src = Path.Combine(tempDir, "T_pmt_src.m2ts");
        var dst = Path.Combine(tempDir, "T_pmt_dst.m2ts");
        try
        {
            File.WriteAllBytes(src, BuildInterleavedPmtClip(pmtPayload, videoPid, repeats: 3));
        }
        catch (Exception ex)
        {
            c.Skip("T1~T3 跨包 PMT", "无法写临时文件：" + ex.Message);
            return;
        }

        c.Item("T1 跨 3 包（续包与其他流交织）PMT：删 3 条音轨 + 加 1 条字幕 → PMT/包数/CRC/视频 PID 全部正确", () =>
        {
            var remove = new HashSet<ushort> { 0x1101, 0x1102, 0x1103 };
            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Subtitle, Pid = 0x12C2, Language = "zho", DelayMs = 0, Path = supPath },
            };
            var res = M2tsSplicer.Splice(src, dst, pmtPid, remove, specs, 0);

            Must(res.PmtSectionsParsed == 3, $"应解析到 3 次 PMT 出现，实际 {res.PmtSectionsParsed}");
            Must(res.PmtRewrites == 3, $"3 次 PMT 都应被改写，实际 {res.PmtRewrites}");
            Must(res.PmtPacketDelta == -3,
                 $"每次 3 包 → 2 包，总 Δ 应为 -3，实际 {res.PmtPacketDelta}（源记录 {res.SourcePmtRecords}/输出 {res.OutPmtRecords}）");
            Must(res.SourcePmtRecords == 9 && res.OutPmtRecords == 6,
                 $"PMT 记录数应为 9→6，实际 {res.SourcePmtRecords}→{res.OutPmtRecords}");
            Must(res.RemovedPackets == 15, $"应删除 15 个包（3 PID × 5），实际 {res.RemovedPackets}");
            Must(res.InsertedSets == 3, $"应插入 3 段字幕，实际 {res.InsertedSets}");
            Must(res.InsertedPackets == 3, $"应插入 3 个字幕包，实际 {res.InsertedPackets}");

            long srcPkts = new FileInfo(src).Length / RecordSize;
            long outPkts = new FileInfo(dst).Length / RecordSize;
            long expect = srcPkts - res.RemovedPackets + res.InsertedPackets + res.PmtPacketDelta;
            Must(outPkts == expect, $"输出包数 {outPkts:N0} ≠ 期望 {expect:N0}");

            // TryReadVideoPids 等价验证：视频 PID 从 3 包 PMT 里解析出来，EOF 出点推算才能对
            Must(res.TimelineEndPts == 945048,
                 $"从跨包 PMT 解析出的视频 PID 应推出出点 PTS 945048，实际 {res.TimelineEndPts}");

            var occ = ReadPmtOccurrences(dst, pmtPid);
            Must(occ.Count == 3, $"输出应含 3 次 PMT 出现，实际 {occ.Count}");
            Must(occ.All(o => o.RecordCount == 2), "输出每次 PMT 都应占 2 个 TS 包");
            Must(occ.All(o => o.Section.Length == 362), $"输出 PMT section 应为 362 字节，实际 {string.Join("/", occ.Select(o => o.Section.Length))}");
            var outPids = ParsePmtPidList(occ[0].Section);
            var expectPids = streams.Select(s => s.Pid).Where(p => !remove.Contains(p)).Append((ushort)0x12C2)
                                    .OrderBy(x => x).ToList();
            Must(outPids.SequenceEqual(expectPids),
                 $"输出 PMT 声明 PID 数 {outPids.Count}，期望 {expectPids.Count}（缺 {HexList(expectPids.Except(outPids))}，"
                 + $"多 {HexList(outPids.Except(expectPids))}）");
            Must(!outPids.Contains(0x1101) && !outPids.Contains(0x1102) && !outPids.Contains(0x1103),
                 "已删除的 3 条音轨仍被 PMT 声明");
            Must(outPids.Contains(0x12C2), "新增字幕 PID 没有写进 PMT");

            var scan = InjectGuard.Scan(dst, 0, pmtPid);
            Must(scan.PmtErrors.Count == 0, "输出 PMT 解析错误：" + string.Join("；", scan.PmtErrors.Take(2)));
            Must(!scan.ByPid.ContainsKey(0x1101) && !scan.ByPid.ContainsKey(0x1102) && !scan.ByPid.ContainsKey(0x1103),
                 "输出里仍有已删除音轨的包");
            Must(scan.ByPid.TryGetValue(0x12C2, out var subPkts) && subPkts == 3,
                 $"输出新字幕 PID 应为 3 包，实际 {(scan.ByPid.TryGetValue(0x12C2, out var sp) ? sp : 0)}");
            Must(scan.ByPid.TryGetValue(pmtPid, out var pmtPkts) && pmtPkts == 6,
                 $"输出 PMT PID 应为 6 包，实际 {(scan.ByPid.TryGetValue(pmtPid, out var pp) ? pp : 0)}");
        });

        c.Item("T2 PMT 在 clip 中途变化 → 中止（不按首个 section 模板静默改写）", () =>
        {
            var badSrc = Path.Combine(tempDir, "T_pmt_change_src.m2ts");
            var badDst = Path.Combine(tempDir, "T_pmt_change_dst.m2ts");
            var streams2 = new List<(ushort Pid, byte Type)>(streams) { ((ushort)0x1317, (byte)0x90) };
            File.WriteAllBytes(badSrc, BuildInterleavedPmtClip(pmtPayload, videoPid, repeats: 2,
                secondPmtPayload: SynthPmtSection(videoPid, streams2.ToArray())));
            try
            {
                var specs = new List<TrackSpec>
                {
                    new() { Kind = TrackKind.Subtitle, Pid = 0x12C2, Language = "zho", DelayMs = 0, Path = supPath },
                };
                var threw = false;
                try { M2tsSplicer.Splice(badSrc, badDst, pmtPid, new HashSet<ushort>(), specs, 0); }
                catch (InvalidDataException ex) when (ex.Message.Contains("中途变化"))
                {
                    threw = true;
                }
                Must(threw, "PMT 中途变化时应抛 InvalidDataException（含“中途变化”）");
            }
            finally { if (File.Exists(badDst)) File.Delete(badDst); }
        });

        c.Item("T3 传入的 PMT PID 在源里不存在 → 中止，且不产出输出文件", () =>
        {
            var missingDst = Path.Combine(tempDir, "T_pmt_missing_dst.m2ts");
            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Subtitle, Pid = 0x12C2, Language = "zho", DelayMs = 0, Path = supPath },
            };
            var threw = false;
            try { M2tsSplicer.Splice(src, missingDst, 0x0101, new HashSet<ushort>(), specs, 0); }
            catch (InvalidDataException ex) when (ex.Message.Contains("没有找到完整的 PMT"))
            {
                threw = true;
            }
            Must(threw, "PMT PID 不存在时应抛 InvalidDataException（含“没有找到完整的 PMT”）");
            Must(!File.Exists(missingDst), "PMT 预扫失败时不应创建输出文件");
        });

        c.Item("T4 PMT 改写后超过 PSI 段上限（>4093 字节）→ 中止，且不产出输出文件", () =>
        {
            var bigStreams = new List<(ushort Pid, byte Type)> { (videoPid, (byte)0x24) };
            for (int i = 0; i < 807; i++) bigStreams.Add(((ushort)(0x200 + i), (byte)0x90));
            Must(bigStreams.Count == 808, "上限测试流数应为 808");
            var bigPayload = SynthPmtSection(videoPid, bigStreams.ToArray());
            Must(bigPayload.Length - 1 == 4062, $"808 条流的 PMT 应为 4062 字节，实际 {bigPayload.Length - 1}");
            Must(SplitPayload(bigPayload).Count == 23, "4062 字节的 PMT 应占用 23 个 TS 包");

            var bigSrc = Path.Combine(tempDir, "T_pmt_big_src.m2ts");
            var bigDst = Path.Combine(tempDir, "T_pmt_big_dst.m2ts");
            File.WriteAllBytes(bigSrc, BuildInterleavedPmtClip(bigPayload, videoPid, repeats: 1));
            var specs = new List<TrackSpec>();
            for (int i = 0; i < 10; i++)
                specs.Add(new TrackSpec
                {
                    Kind = TrackKind.Subtitle, Pid = (ushort)(0x12C2 + i), Language = "zho", DelayMs = 0, Path = supPath,
                });
            var threw = false;
            try { M2tsSplicer.Splice(bigSrc, bigDst, pmtPid, new HashSet<ushort>(), specs, 0); }
            catch (InvalidDataException ex) when (ex.Message.Contains("超过 PSI 长段上限"))
            {
                threw = true;
            }
            Must(threw, "PMT 超过 PSI 上限时应抛 InvalidDataException（含“超过 PSI 长段上限”）");
            Must(!File.Exists(bigDst), "PMT 超限中止时不应创建输出文件");
        });

        // T8：零售 DV 盘实测——clip 的切点正好落在一条 PMT section 中间（最后一条 PMT 只写了
        // 367/429 字节）。PSI 是周期重复的，播放器会丢弃这个不完整 section、沿用之前的完整 PMT，
        // 属正常截断。旧实现把它记成"源 PMT 解析错误"→ --apply2 在 PMT 自检处误中止并回滚，
        // 导致整张 DV 盘无法注入。这里锁定"只提示、不判失败"，同时保留真正的结构损坏判定。
        c.Item("T8 clip 末尾 PMT section 被边界截断（零售 DV 盘实测）→ 只提示、不判失败；注入后自检不误中止", () =>
        {
            var srcT8 = Path.Combine(tempDir, "T_pmt_tail_src.m2ts");
            var dstT8 = Path.Combine(tempDir, "T_pmt_tail_dst.m2ts");
            File.WriteAllBytes(srcT8,
                AppendPartialPmtTail(BuildInterleavedPmtClip(pmtPayload, videoPid, repeats: 1), pmtPayload, pmtPid));

            var scan = InjectGuard.Scan(srcT8, 0, pmtPid);
            Must(scan.PmtSections.Count > 0, "截断之前应已有完整 PMT 被解析");
            Must(scan.PmtErrors.Count == 0,
                 "末尾 PMT section 被 clip 边界截断不应算错误：" + string.Join("；", scan.PmtErrors.Take(2)));
            Must(scan.PmtTrailingPartial != null, "应把末尾截断记录为提示项（PmtTrailingPartial）");
            Must(scan.PmtTrailingPartial!.Contains("文件尾部 PMT section 不完整"),
                 "提示文案应说明末尾 PMT section 不完整：" + scan.PmtTrailingPartial);

            // 整条流里连一个完整 PMT 都没有（真正的结构损坏/截断）：仍必须报错，不能被这次放宽掩盖
            var onlyPartial = Path.Combine(tempDir, "T_pmt_only_partial.m2ts");
            File.WriteAllBytes(onlyPartial, BuildM2tsPerPidCc(new List<(ushort Pid, bool Pusi, byte[] Payload)>
            {
                (0x0000, true, BuildSyntheticPat(pmtPid)),
                (pmtPid, true, SplitPayload(pmtPayload)[0]),
            }));
            var badScan = InjectGuard.Scan(onlyPartial, 0, pmtPid);
            Must(badScan.PmtErrors.Count > 0, "一个完整 PMT 都没有时仍必须报错（不能放过结构损坏）");

            // 端到端：注入 + 注入后自检 + PMT 自检都不能因末尾截断中止；输出同样应识别为“提示”
            var specs = new List<TrackSpec>
            {
                new() { Kind = TrackKind.Subtitle, Pid = 0x12C2, Language = "zho", DelayMs = 0, Path = supPath },
            };
            var res = M2tsSplicer.Splice(srcT8, dstT8, pmtPid, new HashSet<ushort>(), specs, 0);
            long srcPkts = InjectGuard.CountPackets(srcT8);
            var self = InjectGuard.SelfCheckEx(srcT8, dstT8, srcPkts, res.InsertedPackets, 0,
                new ushort[] { 0x12C2 }, Array.Empty<ushort>(), _ => { }, pmtPid, res.PmtPacketDelta);
            Must(self.Fails.Count == 0, "末尾截断不应让注入后自检失败：" + string.Join("；", self.Fails.Take(2)));
            var pmtFails = InjectGuard.VerifyPmt(self.SrcScan, self.DstScan, pmtPid,
                new ushort[] { 0x12C2 }, Array.Empty<ushort>(), res.PmtPacketDelta, _ => { });
            Must(pmtFails.Count == 0, "VerifyPmt 不应因末尾截断判失败：" + string.Join("；", pmtFails.Take(2)));
            Must(self.DstScan.PmtTrailingPartial != null, "输出也应识别末尾截断（提示项）");
            Must(self.DstScan.PmtErrors.Count == 0, "输出 PMT 不应有解析错误");

            // 首条记录的 ATS 必须保持源值：注入后的输出里"未被改动的记录"逐字节不变
            var a = File.ReadAllBytes(srcT8);
            var b = File.ReadAllBytes(dstT8);
            Must(a[0] == b[0] && a[1] == b[1] && a[2] == b[2] && a[3] == b[3],
                 $"首条记录 ATS 应保持源值（源 {a[0]:X2}{a[1]:X2}{a[2]:X2}{a[3]:X2} / "
                 + $"输出 {b[0]:X2}{b[1]:X2}{b[2]:X2}{b[3]:X2}）");
        });
    }

    /// <summary>
    /// 合成"PMT 跨 3 个 TS 包 + 续包与其他流交织"的 m2ts：
    /// PAT；PMT 首包/续包之间插视频与音轨包；视频 12 个 PES（PTS 900000 + i×3754）；
    /// 音轨 0x1100..0x110B 各若干包（0x1101~0x1103 各 5 包用于删除测试）。
    /// </summary>
    private static byte[] BuildInterleavedPmtClip(byte[] pmtPayload, ushort videoPid, int repeats,
                                                  byte[]? secondPmtPayload = null)
    {
        var packets = new List<(ushort Pid, bool Pusi, byte[] Payload)>
        {
            (0x0000, true, BuildSyntheticPat(0x0100)),
        };
        var chunks = SplitPayload(pmtPayload);
        var video = new List<byte[]>();
        for (int i = 0; i < 12; i++)
        {
            var es = Concat(HevcAud(), HevcIdr(), Repeat((byte)(0x30 + i), 60));
            video.Add(Concat(PesHeader(900000 + i * 3754L, es.Length), es));
        }
        var audio = new List<(ushort Pid, byte[] Payload)>();
        for (int i = 0; i < 12; i++)
        {
            ushort pid = (ushort)(0x1100 + i);
            int count = i is 1 or 2 or 3 ? 5 : 2;
            for (int k = 0; k < count; k++)
            {
                var es = Repeat((byte)(0x40 + k), 40);
                audio.Add((pid, Concat(PesHeader(100000 + k * 2880L, es.Length), es)));
            }
        }

        int vi = 0, ai = 0;
        for (int r = 0; r < repeats; r++)
        {
            var payload = (secondPmtPayload != null && r == repeats - 1) ? secondPmtPayload : pmtPayload;
            var ch = SplitPayload(payload);
            packets.Add((0x0100, true, ch[0]));
            if (vi < video.Count) packets.Add((videoPid, true, video[vi++]));
            if (ch.Count > 1) packets.Add((0x0100, false, ch[1]));
            if (ai < audio.Count) packets.Add((audio[ai].Pid, true, audio[ai++].Payload));
            for (int k = 2; k < ch.Count; k++) packets.Add((0x0100, false, ch[k]));
            if (vi < video.Count) packets.Add((videoPid, true, video[vi++]));
            if (ai < audio.Count) packets.Add((audio[ai].Pid, true, audio[ai++].Payload));
        }
        while (vi < video.Count) packets.Add((videoPid, true, video[vi++]));
        while (ai < audio.Count) packets.Add((audio[ai].Pid, true, audio[ai++].Payload));
        return BuildM2tsPerPidCc(packets);
    }

    /// <summary>
    /// 在 clip 末尾追加"只有 PMT 首包、缺少续包"的一条 PMT section——复刻零售盘的 clip 切点正好
    /// 落在 PMT section 中间（实测 DV 主片最后一条 PMT 只写了 367/429 字节）。ATS 与连续性计数器
    /// 都接在源 clip 之后，拼接器可正常处理。
    /// </summary>
    private static byte[] AppendPartialPmtTail(byte[] clip, byte[] pmtPayload, ushort pmtPid)
    {
        int records = clip.Length / RecordSize;
        byte lastCc = 0;
        for (int i = records - 1; i >= 0; i--)
        {
            int o = i * RecordSize;
            if ((((clip[o + 5] & 0x1F) << 8) | clip[o + 6]) == pmtPid) { lastCc = (byte)(clip[o + 7] & 0x0F); break; }
        }
        int last = (records - 1) * RecordSize;
        long lastAts = ((long)(clip[last] & 0x3F) << 24) | ((long)clip[last + 1] << 16)
                     | ((long)clip[last + 2] << 8) | clip[last + 3];
        long ats = lastAts + 3000;
        var rec = new byte[RecordSize];
        rec[0] = (byte)((ats >> 24) & 0x3F);
        rec[1] = (byte)((ats >> 16) & 0xFF);
        rec[2] = (byte)((ats >> 8) & 0xFF);
        rec[3] = (byte)ats;
        rec[4] = 0x47;
        rec[5] = (byte)(0x40 | ((pmtPid >> 8) & 0x1F));
        rec[6] = (byte)(pmtPid & 0xFF);
        rec[7] = (byte)(0x10 | ((lastCc + 1) & 0x0F));
        var chunk = SplitPayload(pmtPayload)[0];
        Array.Copy(chunk, 0, rec, 8, chunk.Length);
        return Concat(clip, rec);
    }

    /// <summary>把一段 TS 负载（含 pointer_field）按 184 字节切包，不足补 0xFF。</summary>
    private static List<byte[]> SplitPayload(byte[] payload)
    {
        var list = new List<byte[]>();
        int off = 0;
        while (off < payload.Length)
        {
            var chunk = Repeat(0xFF, TsPayloadMax);
            int n = Math.Min(TsPayloadMax, payload.Length - off);
            Buffer.BlockCopy(payload, off, chunk, 0, n);
            list.Add(chunk);
            off += n;
        }
        return list;
    }

    /// <summary>合成 m2ts：与 <see cref="BuildM2ts"/> 相同布局，但连续性计数器按 PID 递增（更接近真实 TS）。</summary>
    private static byte[] BuildM2tsPerPidCc(IEnumerable<(ushort Pid, bool Pusi, byte[] Payload)> packets)
    {
        var list = packets.ToList();
        var bytes = new byte[list.Count * RecordSize];
        var cc = new Dictionary<ushort, byte>();
        long ats = 0;
        for (int i = 0; i < list.Count; i++)
        {
            var (pid, pusi, payload) = list[i];
            if (payload.Length > TsPayloadMax)
                throw new InvalidDataException($"合成 TS 负载 {payload.Length} 字节，超过 184");
            ats += 3000;
            int o = i * RecordSize;
            bytes[o] = (byte)((ats >> 24) & 0x3F);
            bytes[o + 1] = (byte)((ats >> 16) & 0xFF);
            bytes[o + 2] = (byte)((ats >> 8) & 0xFF);
            bytes[o + 3] = (byte)ats;
            bytes[o + 4] = 0x47;
            bytes[o + 5] = (byte)((pusi ? 0x40 : 0x00) | ((pid >> 8) & 0x1F));
            bytes[o + 6] = (byte)(pid & 0xFF);
            cc.TryGetValue(pid, out var c);
            bytes[o + 7] = (byte)(0x10 | (c & 0x0F));
            cc[pid] = (byte)((c + 1) & 0x0F);
            for (int k = 0; k < TsPayloadMax; k++)
                bytes[o + 8 + k] = k < payload.Length ? payload[k] : (byte)0xFF;
        }
        return bytes;
    }

    /// <summary>合成 .sup（每段 PG 头 + 一个 PCS 段；PgsReader.ReadSegments 只按头解析）。</summary>
    private static void BuildSyntheticSup(string path, IEnumerable<(long Pts, byte[] Payload)> segments)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        foreach (var (pts, payload) in segments)
        {
            fs.Write("PG"u8);
            WriteBe32(fs, (uint)pts);
            WriteBe32(fs, (uint)pts);
            fs.WriteByte(0x16);
            fs.WriteByte((byte)(payload.Length >> 8));
            fs.WriteByte((byte)(payload.Length & 0xFF));
            fs.Write(payload, 0, payload.Length);
        }
    }

    private static void WriteBe32(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    /// <summary>独立解析 m2ts 里所有完整 PMT section（支持跨包/交织）；每项含 section 与占用记录数。</summary>
    private static List<PmtOccurrenceProbe> ReadPmtOccurrences(string path, ushort pmtPid)
    {
        var list = new List<PmtOccurrenceProbe>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var rec = new byte[RecordSize];
        byte[]? sec = null;
        int total = 0, have = 0, firstAvail = 0;
        while (ReadFullCompat(fs, rec, RecordSize) == RecordSize)
        {
            int pid = ((rec[5] & 0x1F) << 8) | rec[6];
            if (pid != pmtPid) continue;
            int afc = (rec[7] >> 4) & 3;
            int payload = afc == 3 ? 9 + rec[8] : afc == 1 ? 8 : -1;
            if (payload < 0) throw new InvalidDataException("PMT 包没有负载");
            bool pusi = (rec[5] & 0x40) != 0;
            if (pusi)
            {
                int ptr = rec[payload];
                int s = payload + 1 + ptr;
                if (s + 3 > RecordSize || rec[s] != 0x02) throw new InvalidDataException("PMT 首包缺少 table_id 0x02");
                int secLen = ((rec[s + 1] & 0x0F) << 8) | rec[s + 2];
                total = 3 + secLen;
                sec = new byte[total];
                firstAvail = RecordSize - s;
                have = Math.Min(total, firstAvail);
                Buffer.BlockCopy(rec, s, sec, 0, have);
            }
            else
            {
                if (sec == null) throw new InvalidDataException("孤立 PMT 续包");
                int n = Math.Min(total - have, RecordSize - payload);
                Buffer.BlockCopy(rec, payload, sec, have, n);
                have += n;
            }
            if (have >= total && sec != null)
            {
                list.Add(new PmtOccurrenceProbe
                {
                    Section = sec,
                    RecordCount = total <= firstAvail ? 1 : 1 + (total - firstAvail + 183) / 184,
                });
                sec = null;
                have = 0;
            }
        }
        return list;
    }

    private static List<ushort> ParsePmtPidList(byte[] section)
    {
        Must(PmtSection.TryParse(section, out var pmt, out var err), $"PMT 解析失败：{err}");
        Must(pmt!.CrcOk, "PMT CRC 校验失败");
        return pmt.Pids.OrderBy(x => x).ToList();
    }

    private static int ReadFullCompat(Stream s, byte[] buf, int size)
    {
        int total = 0;
        while (total < size)
        {
            int n = s.Read(buf, total, size - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static string HexList(IEnumerable<ushort> pids)
        => string.Join(",", pids.Select(p => $"0x{p:X4}"));

    // ================================================================ T5：事务回滚

    private sealed class DirSnapshot
    {
        public readonly List<(string Rel, long Len, DateTime MTime)> Files = new();
        public override string ToString() => string.Join("; ", Files.Select(f => $"{f.Rel}|{f.Len}|{f.MTime.Ticks}"));
    }

    private static DirSnapshot SnapshotDir(string root)
    {
        var snap = new DirSnapshot();
        if (!Directory.Exists(root)) return snap;
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                                   .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            snap.Files.Add((Path.GetRelativePath(root, f), fi.Length, fi.LastWriteTimeUtc));
        }
        return snap;
    }

    private static void RunCompatTransaction(Checklist c, string tempDir)
    {
        c.Item("T5 事务式输出：回滚后输出目录与操作前完全一致（文件列表 + 大小 + 时间戳），不残留 .bdtmp", () =>
        {
            var root = Path.Combine(tempDir, "T_tx");
            Directory.CreateDirectory(root);
            var a = Path.Combine(root, "a.bin");
            var b = Path.Combine(root, "b.bin");
            File.WriteAllBytes(a, new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(b, new byte[] { 5, 6, 7 });
            var before = SnapshotDir(root);

            var tx = new FileTransaction();
            var stagedA = tx.Stage(a);
            File.WriteAllBytes(stagedA, Encoding.ASCII.GetBytes("REPLACED-A-CONTENT"));
            var stagedSub = tx.Stage(Path.Combine(root, "sub", "c.bin"));
            File.WriteAllBytes(stagedSub, new byte[] { 9, 9, 9 });
            Must(tx.StagedCount == 2, $"事务应登记 2 个产物，实际 {tx.StagedCount}");
            tx.Rollback();

            var after = SnapshotDir(root);
            Must(after.ToString() == before.ToString(),
                 $"回滚后目录与操作前不一致：\n前 [{before}]\n后 [{after}]");
            Must(!File.Exists(stagedA) && !File.Exists(stagedSub), "回滚后仍有临时产物");
            Must(!Directory.GetFiles(root, "*.bdtmp", SearchOption.AllDirectories).Any()
                 && !Directory.GetFiles(root, "*.bdtmpbak", SearchOption.AllDirectories).Any(),
                 "回滚后残留 .bdtmp / .bdtmpbak");
            Must(File.ReadAllBytes(a).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "回滚后 a.bin 内容被改动");
            Must(!File.Exists(Path.Combine(root, "sub", "c.bin")), "回滚后新产物 c.bin 仍然存在");

            // 成功路径：提交后旧文件被替换、备份清理干净
            var tx2 = new FileTransaction();
            var st2 = tx2.Stage(b);
            File.WriteAllBytes(st2, new byte[] { 8, 8 });
            tx2.Commit();
            Must(tx2.Committed, "提交后 Committed 应为 true");
            Must(File.ReadAllBytes(b).SequenceEqual(new byte[] { 8, 8 }), "提交后 b.bin 内容应为新内容");
            Must(!Directory.GetFiles(root, "*.bdtmp", SearchOption.AllDirectories).Any()
                 && !Directory.GetFiles(root, "*.bdtmpbak", SearchOption.AllDirectories).Any(),
                 "提交后残留 .bdtmp / .bdtmpbak");
            Must(File.ReadAllBytes(a).SequenceEqual(new byte[] { 1, 2, 3, 4 }), "提交只应影响登记的产物");
        });
    }

    // ================================================================ T6：多角度守卫

    private static void RunCompatMultiAngle(Checklist c, string tempDir)
    {
        var mplsPath = Path.Combine(tempDir, "T_multiangle.mpls");
        byte[] mplsBytes;
        try { mplsBytes = BuildSyntheticMultiAngleMpls(); }
        catch (Exception ex)
        {
            c.Skip("T6 多角度守卫", "无法构造合成 MPLS：" + ex.Message);
            return;
        }
        File.WriteAllBytes(mplsPath, mplsBytes);

        c.Item("T6 合成 2 角度 MPLS：MplsParser 解析出 angle_count=2，注入/删流被拒绝（GuardAbortException）", () =>
        {
            var pl = MplsParser.Parse(mplsPath);
            Must(pl.PlayItems.Count == 1, $"合成 MPLS 应有 1 个 PI，实际 {pl.PlayItems.Count}");
            Must(pl.PlayItems[0].MultiAngle, "合成 MPLS 的 PI 应标记为多角度");
            Must(pl.PlayItems[0].AngleCount == 2, $"合成 MPLS 的 angle_count 应为 2，实际 {pl.PlayItems[0].AngleCount}");
            Must(pl.Warnings.Any(w => w.Contains("角度")), "解析后应有“多角度”警告：" + string.Join("；", pl.Warnings));
            ExpectAbort(() => InjectGuard.CheckNoMultiAngle(mplsPath, _ => { }), "CheckNoMultiAngle");
        });

        // 集成：--apply2 必须在读取码流前就拒绝，且不产出任何文件
        c.Item("T6b --apply2 遇到多角度 MPLS → 退出码 2、报告含“多角度”、输出目录为空", () =>
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith("BDTool.exe", StringComparison.OrdinalIgnoreCase))
            {
                c.Skip("T6b --apply2 多角度拒绝", "当前进程不是 BDTool.exe，无法做子进程集成测试");
                return;
            }
            var work = Path.Combine(tempDir, "T_ma_apply");
            var dstDir = Path.Combine(work, "dst");
            Directory.CreateDirectory(dstDir);
            var before = SnapshotDir(dstDir);
            var sup = Path.Combine(tempDir, "T_sub.sup");
            if (!File.Exists(sup)) BuildSyntheticSup(sup, new[] { (Pts: 1000L, Payload: new byte[] { 0x10 }) });
            var job = Path.Combine(work, "job.txt");
            var report = Path.Combine(work, "report.txt");
            File.WriteAllLines(job, new[]
            {
                "SRC_M2TS=" + Path.Combine(work, "missing_src.m2ts"),
                "DST_M2TS=" + Path.Combine(dstDir, "00001.m2ts"),
                "SRC_MPLS=" + mplsPath,
                "DST_MPLS=" + Path.Combine(dstDir, "PLAYLIST", "00001.mpls"),
                "SRC_CLPI=" + Path.Combine(work, "missing_src.clpi"),
                "DST_CLPI=" + Path.Combine(dstDir, "CLIPINF", "00001.clpi"),
                "SUB=12C2|zho|0|" + sup,
                "REPORT=" + report,
            }, new UTF8Encoding(false));

            var psi = new ProcessStartInfo(exe, $"--apply2 \"{job}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi) ?? throw new CheckFailed("无法启动 --apply2 子进程");
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(120000);
            Must(p.HasExited, "--apply2 多角度拒绝测试超时");
            Must(p.ExitCode == 2, $"--apply2 应返回退出码 2，实际 {p.ExitCode}");
            var text = File.Exists(report) ? File.ReadAllText(report) : stdout;
            Must(text.Contains("多角度"), "报告应说明“多角度”拒绝原因：" + Flatten(text));
            var after = SnapshotDir(dstDir);
            Must(after.ToString() == before.ToString(), $"多角度被拒后输出目录不应有任何变化：{after}");
        });
    }

    /// <summary>
    /// 合成最小 MPLS（0200，1 个 PI、2 个角度、空 STN）：
    /// 按 libbluray mpls_parse.c 的 _parse_playitem 布局（is_multi_angle = flags bit 0x10，然后 angle_count 等）。
    /// </summary>
    private static byte[] BuildSyntheticMultiAngleMpls()
    {
        var body = new List<byte>();
        void A16(ushort v) { body.Add((byte)(v >> 8)); body.Add((byte)v); }
        void A32(uint v) { body.Add((byte)(v >> 24)); body.Add((byte)(v >> 16)); body.Add((byte)(v >> 8)); body.Add((byte)v); }
        void Asc(string s) => body.AddRange(Encoding.ASCII.GetBytes(s));
        static void Put16(List<byte> t, ushort v) { t.Add((byte)(v >> 8)); t.Add((byte)v); }
        static void Put32(List<byte> t, uint v)
        {
            t.Add((byte)(v >> 24)); t.Add((byte)(v >> 16)); t.Add((byte)(v >> 8)); t.Add((byte)v);
        }

        // PlayItem 体：clip(5)+codec(4)+flags(2)=0x0011（多角度 + connection=1）+stc_id(1)+
        //              in/out(8)+UO(8)+random(1)+still_mode(1)+still_time(2)
        Asc("00001");
        Asc("M2TS");
        A16(0x0011);
        body.Add(0x00);                       // stc_id
        A32(0); A32(5400000);                 // in / out（0.1s/120s，任意合法值）
        body.AddRange(new byte[8]);           // UO_mask_table
        body.Add(0x00);                       // random_access_flag + reserved
        body.Add(0x00);                       // still_mode
        A16(0);                               // still_time
        Must(body.Count == 32, $"合成 PI 头部应为 32 字节，实际 {body.Count}");

        body.Add(0x02);                       // angle_count = 2
        body.Add(0x00);                       // 6 reserved + is_different_audio + is_seamless_angle
        Asc("00002"); Asc("M2TS"); body.Add(0x00);   // 角度 2：clip + codec + stc_id

        // STN：length(2)=14 + reserved(2) + 8 个计数 + reserved(4)
        A16(14);
        body.AddRange(new byte[2]);
        body.AddRange(new byte[8]);
        body.AddRange(new byte[4]);
        Must(body.Count == 32 + 2 + 10 + 16, "合成 PI 体长度异常");

        var pi = new List<byte>();
        pi.Add((byte)(body.Count >> 8));
        pi.Add((byte)body.Count);
        pi.AddRange(body);

        var file = new List<byte>();
        file.AddRange("MPLS"u8);
        file.AddRange("0200"u8);
        Put32(file, 40);                      // PlayList 段偏移
        Put32(file, 0);                       // PlayListMark 偏移
        Put32(file, 0);                       // Extension 偏移
        file.AddRange(new byte[20]);          // reserved → 头部共 40 字节
        Must(file.Count == 40, $"合成 MPLS 头部应为 40 字节，实际 {file.Count}");

        // PlayList 段：length(4) = reserved(2) + nPi(2) + nSub(2) + PI 字节数
        Put32(file, (uint)(2 + 2 + 2 + pi.Count));
        file.AddRange(new byte[2]);
        Put16(file, 1);                       // number_of_PlayItems
        Put16(file, 0);                       // number_of_SubPaths
        file.AddRange(pi);
        return file.ToArray();
    }

    // ================================================================ T7：真实盘 --apply2 第三步失败 → 回滚

    private static void RunCompatApply2Rollback(Checklist c, string tempDir, string? kikiBdmv)
    {
        if (kikiBdmv == null || !Directory.Exists(kikiBdmv))
        {
            c.Skip("T7 --apply2 第三步失败回滚（真实盘素材）", "找不到魔女宅急便 UHD BDMV 素材");
            return;
        }
        var mplsSrc = Path.Combine(kikiBdmv, "PLAYLIST", "00001.mpls");
        if (!File.Exists(mplsSrc))
        {
            c.Skip("T7 --apply2 第三步失败回滚（真实盘素材）", $"素材不存在：{mplsSrc}");
            return;
        }
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !exe.EndsWith("BDTool.exe", StringComparison.OrdinalIgnoreCase))
        {
            c.Skip("T7 --apply2 第三步失败回滚", "当前进程不是 BDTool.exe，无法做子进程集成测试");
            return;
        }

        Playlist pl;
        try { pl = MplsParser.Parse(mplsSrc); }
        catch (Exception ex)
        {
            c.Skip("T7 --apply2 第三步失败回滚", "素材 MPLS 无法解析：" + ex.Message);
            return;
        }
        if (pl.PlayItems.Count == 0)
        {
            c.Skip("T7 --apply2 第三步失败回滚", "素材 MPLS 没有 PlayItem");
            return;
        }
        var clip = pl.PlayItems[0].Clip.Trim();
        var m2tsSrc = Path.Combine(kikiBdmv, "STREAM", clip + ".m2ts");
        var clpiSrc = Path.Combine(kikiBdmv, "CLIPINF", clip + ".clpi");
        if (!File.Exists(m2tsSrc) || !File.Exists(clpiSrc))
        {
            c.Skip("T7 --apply2 第三步失败回滚", $"素材 clip {clip} 缺 m2ts 或 clpi");
            return;
        }

        c.Item("T7 真实盘素材 --apply2 第三步（EP_map 重建）失败 → 退出码 2、报告写“已回滚”、输出目录与操作前完全一致", () =>
        {
            var work = Path.Combine(tempDir, "T_apply_rollback");
            var srcDir = Path.Combine(work, "src");
            var dstDir = Path.Combine(work, "dst");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(dstDir);

            // 120MB 以内的 clip 片段（够扫出 IRAP，又不拖慢自检）
            const int fragPackets = 60000;
            var fragPath = Path.Combine(srcDir, clip + ".m2ts");
            using (var fi = new FileStream(m2tsSrc, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var fo = new FileStream(fragPath, FileMode.Create, FileAccess.Write))
            {
                var buf = new byte[192 * 1024];
                long remain = (long)fragPackets * RecordSize;
                while (remain > 0)
                {
                    int n = fi.Read(buf, 0, (int)Math.Min(buf.Length, remain));
                    if (n <= 0) break;
                    fo.Write(buf, 0, n);
                    remain -= n;
                }
            }
            long actualFragPackets = new FileInfo(fragPath).Length / RecordSize;
            Must(actualFragPackets > 1000, $"素材片段只有 {actualFragPackets} 包，无法测试");

            var mplsCopy = Path.Combine(srcDir, "00001.mpls");
            File.Copy(mplsSrc, mplsCopy, true);

            // 坏 CLPI：包数改成片段包数（过源盘预检），再把 CPI_type 改成 2（EP_map 重建必失败）
            var clpiCopy = Path.Combine(srcDir, clip + ".clpi");
            var clpiBytes = File.ReadAllBytes(clpiSrc);
            clpiBytes[56] = (byte)(actualFragPackets >> 24);
            clpiBytes[57] = (byte)(actualFragPackets >> 16);
            clpiBytes[58] = (byte)(actualFragPackets >> 8);
            clpiBytes[59] = (byte)actualFragPackets;
            int cpiAddr = (clpiBytes[16] << 24) | (clpiBytes[17] << 16) | (clpiBytes[18] << 8) | clpiBytes[19];
            Must(cpiAddr > 0 && cpiAddr + 8 < clpiBytes.Length, $"素材 CLPI 的 CPI 地址异常：{cpiAddr}");
            // CPI_type 是 CPI 段内 bit 偏移 (cpi+4)*8+12 的 4 位 → 字节 cpi+5 的低 4 位；
            // 改成 2（合法值 1 = EP_map）→ 第 3 步 EP_map 重建必然抛异常，前两步产物必须整体回滚。
            clpiBytes[cpiAddr + 5] = (byte)((clpiBytes[cpiAddr + 5] & 0xF0) | 0x02);
            File.WriteAllBytes(clpiCopy, clpiBytes);

            var sup = Path.Combine(srcDir, "sub.sup");
            BuildSyntheticSup(sup, new[]
            {
                (Pts: 180000L, Payload: new byte[] { 0x10, 0x00, 0x00, 0x00 }),
                (Pts: 900000L, Payload: new byte[] { 0x10, 0x00, 0x00, 0x01 }),
            });

            var srcSnapshot = SnapshotDir(srcDir);
            var dstBefore = SnapshotDir(dstDir);

            var job = Path.Combine(work, "job.txt");
            var report = Path.Combine(work, "report.txt");
            var dstM2ts = Path.Combine(dstDir, "STREAM", clip + ".m2ts");
            File.WriteAllLines(job, new[]
            {
                "SRC_M2TS=" + fragPath,
                "DST_M2TS=" + dstM2ts,
                "SRC_MPLS=" + mplsCopy,
                "DST_MPLS=" + Path.Combine(dstDir, "PLAYLIST", "00001.mpls"),
                "SRC_CLPI=" + clpiCopy,
                "DST_CLPI=" + Path.Combine(dstDir, "CLIPINF", clip + ".clpi"),
                "SUB=12C2|zho|0|" + sup,
                "REPORT=" + report,
            }, new UTF8Encoding(false));

            var psi = new ProcessStartInfo(exe, $"--apply2 \"{job}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi) ?? throw new CheckFailed("无法启动 --apply2 子进程");
            var stdout = p.StandardOutput.ReadToEnd();
            p.WaitForExit(600000);
            Must(p.HasExited, "--apply2 回滚测试超时");
            Must(p.ExitCode != 0, $"--apply2 第三步失败时应返回非 0 退出码，实际 {p.ExitCode}");
            var text = File.Exists(report) ? File.ReadAllText(report) : stdout;
            Must(text.Contains("已回滚") || text.Contains("未留下半成品"),
                 "报告应明确写出“已回滚 / 未留下半成品”：\n" + Flatten(text));
            Must(!File.Exists(dstM2ts) && !Directory.GetFiles(dstDir, "*.bdtmp", SearchOption.AllDirectories).Any(),
                 "回滚后不应留下 m2ts 或 .bdtmp 半成品");

            var dstAfter = SnapshotDir(dstDir);
            Must(dstAfter.ToString() == dstBefore.ToString(),
                 $"回滚后输出目录与操作前不一致：\n前 [{dstBefore}]\n后 [{dstAfter}]");
            var srcAfter = SnapshotDir(srcDir);
            Must(srcAfter.ToString() == srcSnapshot.ToString(), $"源目录被改动：\n前 [{srcSnapshot}]\n后 [{srcAfter}]");
        });
    }
}
