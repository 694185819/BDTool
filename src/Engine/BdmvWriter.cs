using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>改写 MPLS / CLPI，把新增的 PG 字幕轨登记进盘结构。</summary>
public static class BdmvWriter
{
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static void W16(byte[] b, int o, int v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
    private static void W32(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    /// <summary>按序号定位第 piIndex 个 PlayItem 的起始偏移（列表段起点之后）。</summary>
    private static int FindPi(byte[] b, int listPos, int piIndex)
    {
        int nPi = BE16(b, listPos + 6);
        if (piIndex < 0 || piIndex >= nPi)
            throw new InvalidDataException($"PlayItem 序号 {piIndex} 超出范围（共 {nPi} 个）");
        int p = listPos + 10;
        for (int i = 0; i < piIndex; i++)
        {
            int len = BE16(b, p);
            p += 2 + len;
        }
        return p;
    }

    /// <summary>
    /// MPLS 的 STN 表追加一条 PG 字幕，其余字节不动。
    /// 若该播放列表带 3D 扩展块 2.1（STN_table_SS），则同步在 2.1 的 PG 数组末尾插入一条
    /// 2 字节普通 PG 项（offset_id=0xFF、is_SS_PG/is_top_AS/is_bottom_AS 全 0），并修正
    /// 表长 / 扩展块长度 / 块地址 / ext_pos；无法可靠解析 2.1 时直接拒绝，绝不静默写出可能损坏的盘。
    /// </summary>
    public static string AppendPgToMpls(string srcPath, string dstPath, ushort pid, string lang, int piIndex = 0)
    {
        var b = File.ReadAllBytes(srcPath);
        var (listPos, markPos, extPos) = MplsExtensionData.ReadSegmentAddrs(b);

        int secLen = BE32(b, listPos);
        int nPi = BE16(b, listPos + 6);
        int nSub = BE16(b, listPos + 8);
        if (nPi < 1) throw new InvalidDataException("没有 PlayItem");

        int piStart = FindPi(b, listPos, piIndex);
        int piLen = BE16(b, piStart);
        int piEnd = piStart + 2 + piLen;

        int stn = piStart + 34;
        int stnLen = BE16(b, stn);
        int stnEnd = stn + 2 + stnLen;

        int numVideo = b[stn + 4], numAudio = b[stn + 5], numPg = b[stn + 6];
        int numPip = b[stn + 10];
        if (numPip > 0)
            throw new InvalidDataException(
                "该 STN 含 PiP 字幕流（number_of_PiP_PG_textST_stream_entries_plus > 0），当前版本不支持安全追加字幕");

        // 扩展段：存在 2.1（STN_table_SS）时必须同步，否则拒绝
        MplsExtensionData? ext;
        try { ext = MplsExtensionData.Parse(b); }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("MPLS 扩展数据段结构非法，无法判断是否含 STN_table_SS；为安全起见拒绝修改：" + ex.Message);
        }
        var ssBlock = ext?.Find(2, 1);
        byte[]? newSegment = null;
        int ssDelta = 0;
        if (ssBlock != null)
        {
            var pis = MplsExtensionData.ParsePlayItems(b);
            if (pis.Count != nPi)
                throw new InvalidDataException($"扩展块 2.1 需要 {nPi} 个 PlayItem 的基础计数，但解析到 {pis.Count} 个");
            var blockData = ext!.BlockBytes(b, ssBlock);
            var piCounts = pis.Select(p => p.Counts).ToArray();
            if (!StnTableSs.TryParseBlock(blockData, piCounts, out var tables, out var why))
                throw new InvalidDataException(
                    "该播放列表含 STN_table_SS，当前版本不支持安全修改 3D 字幕流"
                    + $"（{why}），请用 --inject3d 的重新交织路径");
            var ssTable = tables[piIndex];
            if (ssTable.Pg.Count != numPg)
                throw new InvalidDataException(
                    $"STN_table_SS 的 PG 项数 {ssTable.Pg.Count} 与基础 STN 的 PG 计数 {numPg} 不一致，"
                    + "当前版本不支持安全修改 3D 字幕流，请用 --inject3d 的重新交织路径");
            // 新字幕是普通 2D 字幕：2 字节 PG 项，offset_sequence_id=0xFF（不引用 3D 偏移序列），标志位全 0
            var ssEntry = new byte[] { 0xFF, 0x00 };
            var newBlockData = StnTableSs.AppendPgEntry(blockData, ssTable, ssEntry);
            ssDelta = newBlockData.Length - blockData.Length;
            try { newSegment = ext.RebuildWithBlock(b, ssBlock, newBlockData); }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException(
                    "该播放列表含 STN_table_SS，当前版本不支持安全修改 3D 字幕流"
                    + $"（{ex.Message}），请用 --inject3d 的重新交织路径");
            }
        }

        // 新条目：stream_entry(1+9) + attributes(1+5) = 16 字节
        var entry = new byte[16];
        entry[0] = 0x09;
        entry[1] = 0x01;
        entry[2] = (byte)(pid >> 8);
        entry[3] = (byte)pid;
        entry[10] = 0x05;
        entry[11] = 0x90;
        var lc = Encoding.ASCII.GetBytes(lang.PadRight(3).Substring(0, 3));
        entry[12] = lc[0]; entry[13] = lc[1]; entry[14] = lc[2];

        // PG 组起点（跟随视频/音轨之后）。numPip==0 已保证，插入点 = PG 组末尾
        int pgStart = stn + 16 + 16 * (numVideo + numAudio);
        int insertAt = pgStart + 16 * numPg;

        // 组装新 PI
        var pi = new List<byte>();
        for (int i = piStart; i < insertAt; i++) pi.Add(b[i]);
        pi.AddRange(entry);
        for (int i = insertAt; i < piEnd; i++) pi.Add(b[i]);

        var piBytes = pi.ToArray();
        W16(piBytes, 0, piLen + 16);
        W16(piBytes, stn - piStart, stnLen + 16);
        piBytes[stn - piStart + 6] = (byte)(numPg + 1);

        // 组装新 playlist 段：保留 PI 之后的 subpath 等全部内容
        int secBodyStart = listPos + 4;
        int secBodyEnd = listPos + 4 + secLen;
        var section = new List<byte>();
        var head = new byte[4];
        W32(head, 0, secLen + 16);
        section.AddRange(head);
        for (int i = secBodyStart; i < piStart; i++) section.Add(b[i]);   // reserved + 计数
        section.AddRange(piBytes);
        for (int i = piEnd; i < secBodyEnd; i++) section.Add(b[i]);       // subpath 等

        // 输出
        var outBytes = new List<byte>(b.Length + 16);
        for (int i = 0; i < listPos; i++) outBytes.Add(b[i]);
        outBytes.AddRange(section);
        for (int i = secBodyEnd; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 12, markPos + 16);
        if (extPos > 0) W32(result, 16, extPos + 16);

        // 同步后的扩展段整体替换（段内地址已重算；扩展段本身随基础插入后移 16 字节）
        if (newSegment != null)
        {
            int segStart = extPos + 16;
            int oldSegTotal = 4 + (int)ext!.SegLen;
            if (segStart < 0 || segStart + oldSegTotal > result.Length)
                throw new InvalidDataException("扩展段位置异常，无法安全写入 STN_table_SS 同步结果");
            var combined = new byte[result.Length - oldSegTotal + newSegment.Length];
            Buffer.BlockCopy(result, 0, combined, 0, segStart);
            Buffer.BlockCopy(newSegment, 0, combined, segStart, newSegment.Length);
            Buffer.BlockCopy(result, segStart + oldSegTotal, combined,
                             segStart + newSegment.Length, result.Length - segStart - oldSegTotal);
            result = combined;
        }

        // 写前自检：基础计数 + 所有扩展块都可解析、2.1 的 PG 项数已 +1
        ValidateAppended(b, result, piIndex, pid);
        File.WriteAllBytes(dstPath, result);
        // 写后回读再自检，失败就删掉输出，绝不留下可疑文件
        try { ValidateAppended(b, File.ReadAllBytes(dstPath), piIndex, pid); }
        catch
        {
            try { File.Delete(dstPath); } catch { /* 删除失败也保留原始异常 */ }
            throw;
        }

        string ssInfo = newSegment != null
            ? $"，STN_table_SS PG {numPg}->{numPg + 1}（2.1 块 +{ssDelta} 字节）"
            : "";
        return $"MPLS: STN {stnLen}->{stnLen + 16}，PG {numPg}->{numPg + 1}{ssInfo}，文件 {b.Length}->{result.Length}";
    }

    /// <summary>AppendPgToMpls 的结构自检：计数、扩展块完整性、2.1 可回读。</summary>
    private static void ValidateAppended(byte[] before, byte[] after, int piIndex, ushort pid)
    {
        var piBefore = MplsExtensionData.ParsePlayItems(before);
        var piAfter = MplsExtensionData.ParsePlayItems(after);
        if (piBefore.Count != piAfter.Count)
            throw new InvalidDataException($"自检失败：PlayItem 数 {piBefore.Count}->{piAfter.Count}");
        for (int i = 0; i < piBefore.Count; i++)
        {
            for (int k = 0; k < 8; k++)
            {
                int expect = piBefore[i].Counts[k] + (i == piIndex && k == 2 ? 1 : 0);
                if (piAfter[i].Counts[k] != expect)
                    throw new InvalidDataException($"自检失败：PI#{i} 计数 #{k} 期望 {expect}，实际 {piAfter[i].Counts[k]}");
            }
        }
        if (piAfter[piIndex].StnLen != piBefore[piIndex].StnLen + 16)
            throw new InvalidDataException("自检失败：目标 PI 的 STN 长度不是 +16");
        if (!piAfter[piIndex].Clip.Equals(piBefore[piIndex].Clip, StringComparison.Ordinal))
            throw new InvalidDataException("自检失败：目标 PI 的 clip 名被改动");

        MplsExtensionData? extBefore, extAfter;
        try { extBefore = MplsExtensionData.Parse(before); extAfter = MplsExtensionData.Parse(after); }
        catch (InvalidDataException ex) { throw new InvalidDataException("自检失败：扩展段回读异常（" + ex.Message + "）"); }
        if ((extBefore == null) != (extAfter == null))
            throw new InvalidDataException("自检失败：扩展段存在性发生变化");
        if (extBefore == null) return;
        if (extBefore.Blocks.Count != extAfter!.Blocks.Count)
            throw new InvalidDataException("自检失败：扩展块数量变化");
        for (int i = 0; i < extBefore.Blocks.Count; i++)
        {
            var eb = extBefore.Blocks[i];
            var ea = extAfter.Blocks[i];
            if (eb.Id != ea.Id)
                throw new InvalidDataException($"自检失败：扩展块 #{i} id {eb.IdText}->{ea.IdText}");
            if (eb.Id == 0x00020001) continue;   // 2.1 允许变化，下面单独校验
            if (!extBefore.BlockBytes(before, eb).AsSpan().SequenceEqual(extAfter.BlockBytes(after, ea)))
                throw new InvalidDataException($"自检失败：扩展块 {eb.IdText} 内容被改动");
        }
        var ss = extAfter.Find(2, 1);
        if (ss != null)
        {
            var piCounts = piAfter.Select(p => p.Counts).ToArray();
            if (!StnTableSs.TryParseBlock(extAfter.BlockBytes(after, ss), piCounts, out var tables, out var why))
                throw new InvalidDataException("自检失败：STN_table_SS 回读失败（" + why + "）");
            if (tables[piIndex].Pg.Count != piBefore[piIndex].Counts[2] + 1)
                throw new InvalidDataException("自检失败：STN_table_SS 的 PG 项数没有 +1");
        }
    }

    /// <summary>删除后的 STN 结构自检：所有二级引用都必须落在对应数组的计数范围内。</summary>
    private static void ValidateStnRefs(byte[] mpls, int expectedPiIndex, int[] expectedCounts)
    {
        var pis = MplsExtensionData.ParsePlayItems(mpls);
        if (expectedPiIndex < 0 || expectedPiIndex >= pis.Count)
            throw new InvalidDataException("自检失败：目标 PlayItem 不存在");
        var pi = pis[expectedPiIndex];
        for (int k = 0; k < 8; k++)
        {
            if (pi.Counts[k] != expectedCounts[k])
                throw new InvalidDataException($"自检失败：STN 计数 #{k} 期望 {expectedCounts[k]}，实际 {pi.Counts[k]}");
        }
        int numAudio = pi.Counts[1], numSecAudio = pi.Counts[4], numPipPg = pi.Counts[6];
        int p = pi.StnStart + 16;   // len(2)+reserved(2)+counts(8)+reserved(4)
        int Cnt(int group) => pi.Counts[group];

        void Walk(int count, int group)
        {
            for (int i = 0; i < count; i++)
            {
                if (p + 2 > mpls.Length) throw new InvalidDataException("自检失败：STN 条目越界");
                int elen = mpls[p]; p += 1 + elen;
                int alen = mpls[p]; p += 1 + alen;
                if (group == 4)
                {
                    int n = mpls[p]; p += 2;
                    for (int j = 0; j < n; j++)
                        if (mpls[p + j] >= numAudio)
                            throw new InvalidDataException($"自检失败：次音轨[{i}] 的 sa_primary_audio_ref 指向 {mpls[p + j]}（主音轨只有 {numAudio} 条）");
                    p += n + (n % 2);
                }
                else if (group == 5)
                {
                    int n1 = mpls[p]; p += 2;
                    for (int j = 0; j < n1; j++)
                        if (mpls[p + j] >= numSecAudio)
                            throw new InvalidDataException($"自检失败：次视频[{i}] 的 sv_secondary_audio_ref 指向 {mpls[p + j]}（次音轨只有 {numSecAudio} 条）");
                    p += n1 + (n1 % 2);
                    int n2 = mpls[p]; p += 2;
                    for (int j = 0; j < n2; j++)
                        if (mpls[p + j] >= numPipPg)
                            throw new InvalidDataException($"自检失败：次视频[{i}] 的 sv_pip_pg_ref 指向 {mpls[p + j]}（PiP 字幕只有 {numPipPg} 条）");
                    p += n2 + (n2 % 2);
                }
            }
        }
        Walk(Cnt(0), 0);
        Walk(Cnt(1), 1);
        Walk(Cnt(2), 2);
        Walk(Cnt(3), 3);
        Walk(Cnt(4), 4);
        Walk(Cnt(5), 5);
        Walk(Cnt(7), 6);
        if (p != pi.StnEnd)
            throw new InvalidDataException($"自检失败：STN 解析到 {p}，声明终点 {pi.StnEnd}");
    }

    /// <summary>STN 里一段二级引用数组（count(8) + reserved(8) + refs + 奇偶补齐）。</summary>
    private sealed class RefArray
    {
        public int Count;
        public List<byte> Values = new();
    }

    private sealed class StnEntry
    {
        public int Start;
        public int PrefixEnd;          // stream_entry + attributes 结束（引用数组之前）
        public int End;                // 整个条目（含引用数组）结束
        public int Group;
        public ushort Pid;
        public List<RefArray> Arrays = new();
        public bool Removed;
    }

    /// <summary>从 MPLS 的 STN 表删除指定 PID 的轨道；删除主/次音轨时按 libbluray 的数组规则重映射二级引用。</summary>
    public static string RemoveFromMpls(string srcPath, string dstPath, HashSet<ushort> remove, int piIndex = 0)
    {
        var b = File.ReadAllBytes(srcPath);
        var (listPos, markPos, extPos) = MplsExtensionData.ReadSegmentAddrs(b);

        int secLen = BE32(b, listPos);
        int nPi = BE16(b, listPos + 6);
        int nSub = BE16(b, listPos + 8);

        int piStart = FindPi(b, listPos, piIndex);
        int piLen = BE16(b, piStart);
        int piEnd = piStart + 2 + piLen;
        int secBodyEnd = listPos + 4 + secLen;

        int stn = piStart + 34;
        int stnLen = BE16(b, stn);
        int stnEnd = stn + 2 + stnLen;

        int[] counts = new int[8];
        for (int i = 0; i < 8; i++) counts[i] = b[stn + 4 + i];
        if (counts[6] > 0) throw new InvalidDataException("含 PIP 字幕的 STN 暂不支持删除");

        int p = stn + 16;
        var entries = new List<StnEntry>();

        void Walk(int count, int group)
        {
            for (int i = 0; i < count; i++)
            {
                var e = new StnEntry { Start = p, Group = group };
                int elen = b[p];
                int type = p + 1 < b.Length ? b[p + 1] : 0;
                e.Pid = type switch
                {
                    1 => (ushort)BE16(b, p + 2),
                    2 => (ushort)BE16(b, p + 4),
                    3 or 4 => (ushort)BE16(b, p + 3),
                    _ => (ushort)BE16(b, p + 2),
                };
                p += 1 + elen;
                int alen = b[p]; p += 1 + alen;
                e.PrefixEnd = p;
                if (group == 4) ReadRefArray(b, ref p, e);
                else if (group == 5) { ReadRefArray(b, ref p, e); ReadRefArray(b, ref p, e); }
                e.End = p;
                entries.Add(e);
            }
        }

        Walk(counts[0], 0);          // video
        Walk(counts[1], 1);          // audio
        Walk(counts[2], 2);          // pg
        Walk(counts[3], 3);          // ig
        Walk(counts[4], 4);          // secondary audio
        Walk(counts[5], 5);          // secondary video
        Walk(counts[7], 6);          // dv

        if (p != stnEnd) throw new InvalidDataException($"STN 结构不一致：{p} != {stnEnd}");

        // 3D 扩展段：删视频/PG/IG/DV 会改变 2.1 的数组计数 → 拒绝（只允许删音轨类，不动 2.1 的计数）
        MplsExtensionData? ext;
        try { ext = MplsExtensionData.Parse(b); }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("MPLS 扩展数据段结构非法，无法判断是否含 STN_table_SS；为安全起见拒绝修改：" + ex.Message);
        }
        if (ext?.Find(2, 1) != null)
        {
            // 先确认 2.1 能按已知布局完整解析：已知布局里没有二级音频/视频引用段，
            // 因此删音轨类不会影响 2.1；解析不了就无法排除 2.1 内含随基础计数变化的数组 → 拒绝。
            if (!StnTableSs.TryParseBlock(ext.BlockBytes(b, ext.Find(2, 1)!),
                    MplsExtensionData.ParsePlayItems(b).Select(x => x.Counts).ToArray(), out _, out var ssWhy))
                throw new InvalidDataException(
                    "该播放列表含 STN_table_SS，当前版本无法安全判断其形态（" + ssWhy + "）；"
                    + "为安全起见拒绝修改，请用 --inject3d 的重新交织路径");

            var groupOfPid = new Dictionary<ushort, int>();
            foreach (var e in entries)
                if (!groupOfPid.ContainsKey(e.Pid)) groupOfPid[e.Pid] = e.Group;
            var touchedGroups = remove.Where(groupOfPid.ContainsKey).Select(x => groupOfPid[x]).ToHashSet();
            if (touchedGroups.Any(g => g is 0 or 2 or 3 or 6))
                throw new InvalidDataException(
                    "该播放列表含 STN_table_SS（3D），删除主视频/字幕/菜单/DV 流会改变 STN_table_SS 的数组计数；"
                    + "当前版本不支持安全修改 3D 字幕流，请用 --inject3d 的重新交织路径");
        }

        // 标记要删的条目
        int removedBytes = 0, removedCount = 0;
        foreach (var e in entries)
        {
            if (!remove.Contains(e.Pid)) continue;
            e.Removed = true;
            removedBytes += e.End - e.Start;
            removedCount++;
            counts[e.Group]--;
        }
        if (removedCount == 0) throw new InvalidDataException("没有匹配到要删除的轨道 PID");

        // 每组旧索引 → 新索引（-1 = 已删除）
        var maps = new int[7][];
        for (int g = 0; g < 7; g++)
        {
            var list = new List<int>();
            int next = 0;
            foreach (var e in entries.Where(x => x.Group == g))
                list.Add(e.Removed ? -1 : next++);
            maps[g] = list.ToArray();
        }

        int Remap(RefArray arr, int oldCount, int[] map, string what, int entryIndex)
        {
            var outVals = new List<byte>(arr.Values.Count);
            foreach (var v in arr.Values)
            {
                int idx = v;
                if (idx >= oldCount)
                    throw new InvalidDataException($"{what}[{entryIndex}] 原有引用 {idx} 超出数组长度 {oldCount}，拒绝修改");
                int mapped = map[idx];
                if (mapped < 0) continue;              // 指向被删条目 → 丢弃（等价于置无效）
                outVals.Add((byte)mapped);
            }
            arr.Values = outVals;
            arr.Count = outVals.Count;
            return outVals.Count;
        }

        // 重映射二级引用（只在被保留的条目上做）
        int refDelta = 0;
        foreach (var e in entries)
        {
            if (e.Removed || e.Arrays.Count == 0) continue;
            if (e.Group == 4 && e.Arrays.Count >= 1)
            {
                var before = 2 + e.Arrays[0].Count + (e.Arrays[0].Count % 2);
                Remap(e.Arrays[0], maps[1].Length, maps[1], "sa_primary_audio_ref", e.Start);
                refDelta += (2 + e.Arrays[0].Count + (e.Arrays[0].Count % 2)) - before;
            }
            else if (e.Group == 5 && e.Arrays.Count >= 2)
            {
                var b0 = 2 + e.Arrays[0].Count + (e.Arrays[0].Count % 2)
                       + 2 + e.Arrays[1].Count + (e.Arrays[1].Count % 2);
                Remap(e.Arrays[0], maps[4].Length, maps[4], "sv_secondary_audio_ref", e.Start);
                Remap(e.Arrays[1], maps[6].Length, maps[6], "sv_pip_pg_ref", e.Start);
                refDelta += (2 + e.Arrays[0].Count + (e.Arrays[0].Count % 2)
                           + 2 + e.Arrays[1].Count + (e.Arrays[1].Count % 2)) - b0;
            }
        }

        // 重组 STN：14 字节固定头 + 保留条目（二级引用按重映射后的数组重写）
        var stnBody = new List<byte>();
        stnBody.Add(b[stn + 2]);
        stnBody.Add(b[stn + 3]);
        for (int i = 0; i < 8; i++) stnBody.Add((byte)counts[i]);
        for (int i = stn + 12; i < stn + 16; i++) stnBody.Add(b[i]);
        foreach (var e in entries)
        {
            if (e.Removed) continue;
            for (int i = e.Start; i < e.PrefixEnd; i++) stnBody.Add(b[i]);
            foreach (var arr in e.Arrays)
            {
                stnBody.Add((byte)arr.Count);
                stnBody.Add(0);                       // reserved / word align
                stnBody.AddRange(arr.Values);
                if (arr.Count % 2 == 1) stnBody.Add(0);
            }
        }
        int newStnLen = stnBody.Count;   // stnBody 已含 14 字节固定头（2 保留 + 8 计数 + 4 保留）
        int delta = -removedBytes + refDelta;

        // 新 PI：头 34 字节 + 新 STN + STN 之后的内容
        var pi = new List<byte>();
        for (int i = piStart; i < stn; i++) pi.Add(b[i]);
        pi.Add((byte)(newStnLen >> 8));
        pi.Add((byte)newStnLen);
        pi.AddRange(stnBody);
        for (int i = stnEnd; i < piEnd; i++) pi.Add(b[i]);

        var piBytes = pi.ToArray();
        W16(piBytes, 0, piLen + delta);

        var section = new List<byte>();
        var head = new byte[4];
        W32(head, 0, secLen + delta);
        section.AddRange(head);
        for (int i = listPos + 4; i < piStart; i++) section.Add(b[i]);
        section.AddRange(piBytes);
        for (int i = piEnd; i < secBodyEnd; i++) section.Add(b[i]);

        var outBytes = new List<byte>(b.Length + delta);
        for (int i = 0; i < listPos; i++) outBytes.Add(b[i]);
        outBytes.AddRange(section);
        for (int i = secBodyEnd; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 12, markPos + delta);
        if (extPos > 0) W32(result, 16, extPos + delta);

        // 写前 / 写后自检：计数与所有二级引用必须在范围内
        ValidateStnRefs(result, piIndex, counts);
        File.WriteAllBytes(dstPath, result);
        try { ValidateStnRefs(File.ReadAllBytes(dstPath), piIndex, counts); }
        catch
        {
            try { File.Delete(dstPath); } catch { }
            throw;
        }
        return $"MPLS 删除 {removedCount} 条，STN {stnLen}->{newStnLen}，文件 {b.Length}->{result.Length}";
    }

    private static void ReadRefArray(byte[] b, ref int p, StnEntry e)
    {
        int n = b[p];
        var arr = new RefArray { Count = n };
        p += 2;                                   // count + reserved(word align)
        for (int i = 0; i < n; i++) arr.Values.Add(b[p + i]);
        p += n;
        if ((n & 1) != 0) p++;
        e.Arrays.Add(arr);
    }

    /// <summary>从 CLPI 的 ProgramInfo 删除指定 PID 的流。</summary>
    public static string RemoveFromClpi(string srcPath, string dstPath, HashSet<ushort> remove)
    {
        var b = File.ReadAllBytes(srcPath);
        if (b.Length < 40 || Encoding.ASCII.GetString(b, 0, 4) != "HDMV")
            throw new InvalidDataException("不是 CLPI 文件");

        int progAddr = BE32(b, 12);
        int cpiAddr = BE32(b, 16);
        int markAddr = BE32(b, 20);
        int extAddr = BE32(b, 24);

        int progLen = BE32(b, progAddr);
        int numProg = b[progAddr + 5];
        if (numProg != 1) throw new InvalidDataException($"暂只支持单 program（当前 {numProg}）");

        int spnStart = BE32(b, progAddr + 6);
        ushort pmtPid = (ushort)BE16(b, progAddr + 10);
        int numStreams = b[progAddr + 12];
        int numGroups = b[progAddr + 13];

        var kept = new List<byte[]>();
        int removed = 0;
        int q = progAddr + 14;
        for (int i = 0; i < numStreams; i++)
        {
            var buf = new byte[24];
            Array.Copy(b, q, buf, 0, 24);
            ushort pid = (ushort)BE16(b, q);
            if (remove.Contains(pid)) removed++;
            else kept.Add(buf);
            q += 24;
        }
        if (removed == 0) throw new InvalidDataException("没有匹配到要删除的流 PID");

        int newLen = progLen - removed * 24;

        var prog = new List<byte>();
        prog.AddRange(new byte[4]);
        prog.Add(0);
        prog.Add((byte)numProg);
        var rec = new byte[8];
        W32(rec, 0, spnStart);
        W16(rec, 4, pmtPid);
        rec[6] = (byte)(numStreams - removed);
        rec[7] = (byte)numGroups;
        prog.AddRange(rec);
        foreach (var e in kept) prog.AddRange(e);

        var progBytes = prog.ToArray();
        W32(progBytes, 0, newLen);

        int delta = -removed * 24;
        var outBytes = new List<byte>(b.Length + delta);
        // ProgramInfo 结尾到 CPI 之间可能有对齐填充（如 178 字节的 ProgramInfo 后有 2 字节 00）。
        // 必须原样保留：否则内容整体前移、而地址按 +24/-24 算 → CPI 指针错位（解析报 EP_map 头越界）。
        int gapStart = progAddr + 4 + progLen;
        int gapLen = Math.Max(0, cpiAddr - gapStart);
        for (int i = 0; i < progAddr; i++) outBytes.Add(b[i]);
        outBytes.AddRange(progBytes);
        for (int i = gapStart; i < gapStart + gapLen; i++) outBytes.Add(b[i]);
        for (int i = cpiAddr; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 16, cpiAddr + delta);
        W32(result, 20, markAddr + delta);
        if (extAddr > 0) W32(result, 24, extAddr + delta);

        File.WriteAllBytes(dstPath, result);
        return $"CLPI 删除 {removed} 条，ProgramInfo {progLen}->{newLen}，流 {numStreams}->{numStreams - removed}";
    }

    private static byte FmtRateByte(int channels, int sampleRate)
    {
        int fmt = channels <= 1 ? 1 : channels == 2 ? 3 : 6;
        int rate = sampleRate switch { 48000 => 1, 96000 => 2, 192000 => 3, 44100 => 1, _ => 1 };
        return (byte)((fmt << 4) | rate);
    }

    /// <summary>MPLS 的 STN 表追加一条音轨（AC-3 / DTS）。</summary>
    public static string AppendAudioToMpls(string srcPath, string dstPath, ushort pid, string lang, int channels, int sampleRate, byte coding = 0x81, int piIndex = 0)
    {
        var b = File.ReadAllBytes(srcPath);
        var (listPos, markPos, extPos) = MplsExtensionData.ReadSegmentAddrs(b);

        int secLen = BE32(b, listPos);
        int nPi = BE16(b, listPos + 6);
        int nSub = BE16(b, listPos + 8);

        int piStart = FindPi(b, listPos, piIndex);
        int piLen = BE16(b, piStart);
        int piEnd = piStart + 2 + piLen;

        int stn = piStart + 34;
        int stnLen = BE16(b, stn);
        int stnEnd = stn + 2 + stnLen;

        int numVideo = b[stn + 4], numAudio = b[stn + 5], numPg = b[stn + 6];
        int numPip = b[stn + 10];

        int p = stn + 16;

        void Walk(int count)
        {
            for (int i = 0; i < count; i++)
            {
                int elen = b[p]; p += 1 + elen;
                int alen = b[p]; p += 1 + alen;
            }
        }

        Walk(numVideo);
        Walk(numAudio);
        int audioEnd = p;              // 音频组末尾：新轨追加在这里，原有音频序号不变

        var entry = new byte[16];
        entry[0] = 0x09; entry[1] = 0x01;
        entry[2] = (byte)(pid >> 8); entry[3] = (byte)pid;
        entry[10] = 0x05;
        entry[11] = coding;                        // AC-3 = 0x81, DTS = 0x82
        entry[12] = FmtRateByte(channels, sampleRate);
        var lc = Encoding.ASCII.GetBytes(lang.PadRight(3).Substring(0, 3));
        entry[13] = lc[0]; entry[14] = lc[1]; entry[15] = lc[2];

        int insertAt = audioEnd;

        var pi = new List<byte>();
        for (int i = piStart; i < insertAt; i++) pi.Add(b[i]);
        pi.AddRange(entry);
        for (int i = insertAt; i < piEnd; i++) pi.Add(b[i]);

        var piBytes = pi.ToArray();
        W16(piBytes, 0, piLen + 16);
        W16(piBytes, stn - piStart, stnLen + 16);
        piBytes[stn - piStart + 5] = (byte)(numAudio + 1);

        var section = new List<byte>();
        var head = new byte[4];
        W32(head, 0, secLen + 16);
        section.AddRange(head);
        for (int i = listPos + 4; i < piStart; i++) section.Add(b[i]);
        section.AddRange(piBytes);
        for (int i = piEnd; i < listPos + 4 + secLen; i++) section.Add(b[i]);

        var outBytes = new List<byte>(b.Length + 16);
        for (int i = 0; i < listPos; i++) outBytes.Add(b[i]);
        outBytes.AddRange(section);
        for (int i = listPos + 4 + secLen; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 12, markPos + 16);
        if (extPos > 0) W32(result, 16, extPos + 16);

        File.WriteAllBytes(dstPath, result);
        return $"MPLS: 音轨 {numAudio}->{numAudio + 1}，STN {stnLen}->{stnLen + 16}，文件 {b.Length}->{result.Length}";
    }

    /// <summary>CLPI 的 ProgramInfo 追加一条音轨（AC-3 / DTS）。</summary>
    public static string AppendAudioToClpi(string srcPath, string dstPath, ushort pid, string lang, int channels, int sampleRate, byte coding = 0x81)
    {
        var b = File.ReadAllBytes(srcPath);
        if (b.Length < 40 || Encoding.ASCII.GetString(b, 0, 4) != "HDMV")
            throw new InvalidDataException("不是 CLPI 文件");

        int progAddr = BE32(b, 12);
        int cpiAddr = BE32(b, 16);
        int markAddr = BE32(b, 20);
        int extAddr = BE32(b, 24);

        int progLen = BE32(b, progAddr);
        int numProg = b[progAddr + 5];
        if (numProg != 1) throw new InvalidDataException($"暂只支持单 program（当前 {numProg}）");

        int spnStart = BE32(b, progAddr + 6);
        ushort pmtPid = (ushort)BE16(b, progAddr + 10);
        int numStreams = b[progAddr + 12];
        int numGroups = b[progAddr + 13];
        int streamsEnd = progAddr + 14 + numStreams * 24;

        var stream = new byte[24];
        W16(stream, 0, pid);
        stream[2] = 21;
        stream[3] = coding;
        stream[4] = FmtRateByte(channels, sampleRate);
        var lc = Encoding.ASCII.GetBytes(lang.PadRight(3).Substring(0, 3));
        stream[5] = lc[0]; stream[6] = lc[1]; stream[7] = lc[2];

        var prog = new List<byte>();
        prog.AddRange(new byte[4]);
        prog.Add(0);
        prog.Add((byte)numProg);
        var rec = new byte[8];
        W32(rec, 0, spnStart);
        W16(rec, 4, pmtPid);
        rec[6] = (byte)(numStreams + 1);
        rec[7] = (byte)numGroups;
        prog.AddRange(rec);
        for (int i = progAddr + 14; i < streamsEnd; i++) prog.Add(b[i]);
        prog.AddRange(stream);

        var progBytes = prog.ToArray();
        W32(progBytes, 0, progLen + 24);

        var outBytes = new List<byte>(b.Length + 24);
        // ProgramInfo 结尾到 CPI 之间可能有对齐填充（如 178 字节的 ProgramInfo 后有 2 字节 00）。
        // 必须原样保留：否则内容整体前移、而地址按 +24/-24 算 → CPI 指针错位（解析报 EP_map 头越界）。
        int gapStart = progAddr + 4 + progLen;
        int gapLen = Math.Max(0, cpiAddr - gapStart);
        for (int i = 0; i < progAddr; i++) outBytes.Add(b[i]);
        outBytes.AddRange(progBytes);
        for (int i = gapStart; i < gapStart + gapLen; i++) outBytes.Add(b[i]);
        for (int i = cpiAddr; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 16, cpiAddr + 24);
        W32(result, 20, markAddr + 24);
        if (extAddr > 0) W32(result, 24, extAddr + 24);

        File.WriteAllBytes(dstPath, result);
        return $"CLPI: 流 {numStreams}->{numStreams + 1}，ProgramInfo {progLen}->{progLen + 24}";
    }

    /// <summary>CLPI 的 ProgramInfo 追加一条 PG 流。</summary>
    public static string AppendPgToClpi(string srcPath, string dstPath, ushort pid, string lang)
    {
        var b = File.ReadAllBytes(srcPath);
        if (b.Length < 40 || Encoding.ASCII.GetString(b, 0, 4) != "HDMV")
            throw new InvalidDataException("不是 CLPI 文件");

        int progAddr = BE32(b, 12);
        int cpiAddr = BE32(b, 16);
        int markAddr = BE32(b, 20);
        int extAddr = BE32(b, 24);

        int progLen = BE32(b, progAddr);
        int numProg = b[progAddr + 5];
        if (numProg != 1) throw new InvalidDataException($"暂只支持单 program（当前 {numProg}）");

        int spnStart = BE32(b, progAddr + 6);
        ushort pmtPid = (ushort)BE16(b, progAddr + 10);
        int numStreams = b[progAddr + 12];
        int numGroups = b[progAddr + 13];

        int streamsEnd = progAddr + 14 + numStreams * 24;
        const int entrySize = 24;
        const byte attrLen = 21;

        // 新 PG 流条目：pid(2) + len(1)=21 + coding(1)=0x90 + lang(3) + 17 字节零
        var stream = new byte[entrySize];
        W16(stream, 0, pid);
        stream[2] = attrLen;
        stream[3] = 0x90;
        var lc = Encoding.ASCII.GetBytes(lang.PadRight(3).Substring(0, 3));
        stream[4] = lc[0]; stream[5] = lc[1]; stream[6] = lc[2];

        var prog = new List<byte>();
        prog.AddRange(new byte[4]);          // 长度占位
        prog.Add(0);                          // reserved
        prog.Add((byte)numProg);
        var rec = new byte[8];
        W32(rec, 0, spnStart);
        W16(rec, 4, pmtPid);
        rec[6] = (byte)(numStreams + 1);
        rec[7] = (byte)numGroups;
        prog.AddRange(rec);

        for (int i = progAddr + 14; i < streamsEnd; i++) prog.Add(b[i]);
        prog.AddRange(stream);

        var progBytes = prog.ToArray();
        W32(progBytes, 0, progLen + entrySize);

        var outBytes = new List<byte>(b.Length + entrySize);
        // ProgramInfo 结尾到 CPI 之间可能有对齐填充（如 178 字节的 ProgramInfo 后有 2 字节 00）。
        // 必须原样保留：否则内容整体前移、而地址按 +24/-24 算 → CPI 指针错位（解析报 EP_map 头越界）。
        int gapStart = progAddr + 4 + progLen;
        int gapLen = Math.Max(0, cpiAddr - gapStart);
        for (int i = 0; i < progAddr; i++) outBytes.Add(b[i]);
        outBytes.AddRange(progBytes);
        for (int i = gapStart; i < gapStart + gapLen; i++) outBytes.Add(b[i]);
        for (int i = cpiAddr; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 16, cpiAddr + entrySize);
        W32(result, 20, markAddr + entrySize);
        if (extAddr > 0) W32(result, 24, extAddr + entrySize);

        File.WriteAllBytes(dstPath, result);
        return $"CLPI: ProgramInfo {progLen}->{progLen + entrySize}，流 {numStreams}->{numStreams + 1}，文件 {b.Length}->{result.Length}";
    }
}
