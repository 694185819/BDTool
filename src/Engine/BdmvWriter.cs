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

    /// <summary>MPLS 的 STN 表追加一条 PG 字幕，其余字节不动。</summary>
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
    public static string AppendPgToMpls(string srcPath, string dstPath, ushort pid, string lang, int piIndex = 0)
    {
        var b = File.ReadAllBytes(srcPath);
        if (b.Length < 40 || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是 MPLS 文件");

        int listPos = BE32(b, 8);
        int markPos = BE32(b, 12);
        int extPos = BE32(b, 16);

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

        // 只走 video / audio / PG 三段——它们都是定长头结构；
        // STN 头部 14 字节；记录从 stn+14 开始
        int p = stn + 16;
        int pgStart;

        void Walk(int count)
        {
            for (int i = 0; i < count; i++)
            {
                int elen = b[p];
                p += 1 + elen;
                int alen = b[p];
                p += 1 + alen;
            }
        }

        // 记录固定 16 字节：直接按数量计算，避免遍历解析偏差
        pgStart = stn + 16 + 16 * (numVideo + numAudio);
        p = pgStart + 16 * (numPg + numPip);

        int insertAt = numPg + numPip > 0 ? p : pgStart;
        Console.Error.WriteLine($"[STN] stn={stn} len={stnLen} v={numVideo} a={numAudio} pg={numPg} pip={numPip} pgStart={pgStart} insertAt={insertAt}");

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

        File.WriteAllBytes(dstPath, result);
        return $"MPLS: STN {stnLen}->{stnLen + 16}，PG {numPg}->{numPg + 1}，文件 {b.Length}->{result.Length}";
    }

    /// <summary>从 MPLS 的 STN 表删除指定 PID 的轨道。</summary>
    public static string RemoveFromMpls(string srcPath, string dstPath, HashSet<ushort> remove, int piIndex = 0)
    {
        var b = File.ReadAllBytes(srcPath);
        if (b.Length < 40 || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是 MPLS 文件");

        int listPos = BE32(b, 8);
        int markPos = BE32(b, 12);
        int extPos = BE32(b, 16);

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
        var spans = new List<(int Start, int End, int Group, ushort Pid)>();

        void Walk(int count, int group)
        {
            for (int i = 0; i < count; i++)
            {
                int s = p;
                ushort entryPid = (ushort)BE16(b, p + 2);
                int elen = b[p]; p += 1 + elen;
                int alen = b[p]; p += 1 + alen;

                if (group == 4)                        // 次音轨的额外引用表
                {
                    int n = b[p]; p += 2 + n;
                    if (n % 2 == 1) p += 1;
                }
                else if (group == 5)                   // 次视频有两张引用表
                {
                    for (int k = 0; k < 2; k++)
                    {
                        int n = b[p]; p += 2 + n;
                        if (n % 2 == 1) p += 1;
                    }
                }

                spans.Add((s, p, group, entryPid));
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

        var kept = new List<byte>();
        int removedBytes = 0, removedCount = 0;
        foreach (var sp in spans)
        {
            if (remove.Contains(sp.Pid))
            {
                removedBytes += sp.End - sp.Start;
                removedCount++;
                counts[sp.Group]--;
            }
            else
            {
                for (int i = sp.Start; i < sp.End; i++) kept.Add(b[i]);
            }
        }
        if (removedCount == 0) throw new InvalidDataException("没有匹配到要删除的轨道 PID");

        int newStnLen = 14 + kept.Count;

        // 新 PI：头 34 字节 + 新 STN + STN 之后的内容
        var pi = new List<byte>();
        for (int i = piStart; i < stn; i++) pi.Add(b[i]);
        pi.Add((byte)(newStnLen >> 8));
        pi.Add((byte)newStnLen);
        pi.Add(b[stn + 2]); pi.Add(b[stn + 3]);              // reserved
        for (int i = 0; i < 8; i++) pi.Add((byte)counts[i]);
        for (int i = stn + 12; i < stn + 16; i++) pi.Add(b[i]);   // 4 字节保留
        pi.AddRange(kept);
        for (int i = stnEnd; i < piEnd; i++) pi.Add(b[i]);

        int delta = -removedBytes;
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

        File.WriteAllBytes(dstPath, result);
        return $"MPLS 删除 {removedCount} 条，STN {stnLen}->{newStnLen}，文件 {b.Length}->{result.Length}";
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
        for (int i = 0; i < progAddr; i++) outBytes.Add(b[i]);
        outBytes.AddRange(progBytes);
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
        if (b.Length < 40 || Encoding.ASCII.GetString(b, 0, 4) != "MPLS")
            throw new InvalidDataException("不是 MPLS 文件");

        int listPos = BE32(b, 8);
        int markPos = BE32(b, 12);
        int extPos = BE32(b, 16);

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
        for (int i = 0; i < progAddr; i++) outBytes.Add(b[i]);
        outBytes.AddRange(progBytes);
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
        for (int i = 0; i < progAddr; i++) outBytes.Add(b[i]);
        outBytes.AddRange(progBytes);
        for (int i = cpiAddr; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 16, cpiAddr + entrySize);
        W32(result, 20, markAddr + entrySize);
        if (extAddr > 0) W32(result, 24, extAddr + entrySize);

        File.WriteAllBytes(dstPath, result);
        return $"CLPI: ProgramInfo {progLen}->{progLen + entrySize}，流 {numStreams}->{numStreams + 1}，文件 {b.Length}->{result.Length}";
    }
}
