using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 按拼接时的包位映射修正 CLPI：EP_map 的 SPN、SequenceInfo 的起始包号、总包数。
/// 只改包号，不改 PTS，所以文件长度不变。
/// </summary>
public static class ClpiAdjust
{
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static uint BE32U(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
    private static void W32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static int ReadBits(byte[] b, long bitPos, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++)
        {
            long p = bitPos + i;
            int bit = (b[p >> 3] >> (7 - (int)(p & 7))) & 1;
            v = (v << 1) | bit;
        }
        return v;
    }

    private static void WriteBits(byte[] b, long bitPos, int n, int value)
    {
        for (int i = 0; i < n; i++)
        {
            long p = bitPos + i;
            int bit = (value >> (n - 1 - i)) & 1;
            int idx = (int)(p >> 3);
            int mask = 1 << (7 - (int)(p & 7));
            if (bit != 0) b[idx] |= (byte)mask;
            else b[idx] &= (byte)~mask;
        }
    }

    private static long DeltaAt(List<(long Src, long Delta)> events, long spn)
    {
        if (events.Count == 0) return 0;
        int lo = 0, hi = events.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (events[mid].Src <= spn) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans < 0 ? 0 : events[ans].Delta;
    }

    public static string Adjust(string srcPath, string dstPath, List<(long Src, long Delta)> events, long newTotalPackets)
    {
        var b = File.ReadAllBytes(srcPath);
        if (b.Length < 64 || System.Text.Encoding.ASCII.GetString(b, 0, 4) != "HDMV")
            throw new InvalidDataException("不是 CLPI 文件");

        uint oldTotal = BE32U(b, 56);
        W32(b, 56, (uint)newTotalPackets);

        int seq = (int)BE32U(b, 8);
        int prog = (int)BE32U(b, 12);
        int cpi = (int)BE32U(b, 16);

        // ---- SequenceInfo ----
        int atcFixed = 0, stcFixed = 0;
        int numAtc = b[seq + 5];
        int p = seq + 6;
        for (int i = 0; i < numAtc; i++)
        {
            uint spnAtc = BE32U(b, p);
            W32(b, p, (uint)(spnAtc + DeltaAt(events, spnAtc)));
            atcFixed++;

            int numStc = b[p + 4];
            int q = p + 6;
            for (int j = 0; j < numStc; j++)
            {
                uint spnStc = BE32U(b, q + 2);
                W32(b, q + 2, (uint)(spnStc + DeltaAt(events, spnStc)));
                stcFixed++;
                q += 12;
            }
            p = q;
        }

        // ---- CPI / EP_map ----
        int fineFixed = 0, coarseFixed = 0, clamped = 0;
        long minOld = long.MaxValue, maxOld = -1, minNew = long.MaxValue, maxNew = -1;
        uint cpiLen = BE32U(b, cpi);
        if (cpiLen > 0)
        {
            int epMapPos = cpi + 6;
            int numStream = b[cpi + 7];
            int entryStart = cpi + 8;

            for (int s = 0; s < numStream; s++)
            {
                long e = entryStart + s * 12L;
                int pid = BE16(b, (int)e);
                int numCoarse = ReadBits(b, e * 8 + 30, 16);
                int numFine = ReadBits(b, e * 8 + 46, 18);
                uint relAddr = BE32U(b, (int)e + 8);

                int streamBase = epMapPos + (int)relAddr;
                if (streamBase + 4 > b.Length || numFine < 0 || numCoarse < 0) continue;

                uint fineStart = BE32U(b, streamBase);
                int coarseBase = streamBase + 4;
                int fineBase = streamBase + (int)fineStart;
                if (fineBase + numFine * 4L > b.Length) continue;

                var coarseSpn = new uint[numCoarse];
                var coarseRef = new int[numCoarse];
                for (int i = 0; i < numCoarse; i++)
                {
                    long cb = (coarseBase + i * 8) * 8L;
                    coarseRef[i] = ReadBits(b, cb, 18);
                    coarseSpn[i] = BE32U(b, coarseBase + i * 8 + 4);
                }

                var fineSpn = new int[numFine];
                for (int j = 0; j < numFine; j++)
                    fineSpn[j] = (int)(ReadBits(b, (fineBase + j * 4) * 8L + 15, 17));

                // 旧包号 → 新包号
                var oldSpn = new long[numFine];
                var newSpn = new long[numFine];
                for (int i = 0; i < numCoarse; i++)
                {
                    int from = coarseRef[i];
                    int to = i + 1 < numCoarse ? coarseRef[i + 1] : numFine;
                    if (from < 0 || from >= numFine) continue;
                    if (to > numFine) to = numFine;
                    uint baseSpn = coarseSpn[i] & 0xFFFE0000u;
                    for (int j = from; j < to; j++)
                    {
                        oldSpn[j] = baseSpn + (uint)fineSpn[j];
                        newSpn[j] = oldSpn[j] + DeltaAt(events, oldSpn[j]);
                        if (oldSpn[j] < minOld) minOld = oldSpn[j];
                        if (oldSpn[j] > maxOld) maxOld = oldSpn[j];
                        if (newSpn[j] < minNew) minNew = newSpn[j];
                        if (newSpn[j] > maxNew) maxNew = newSpn[j];
                    }
                }

                // 写回
                for (int i = 0; i < numCoarse; i++)
                {
                    int from = coarseRef[i];
                    if (from < 0 || from >= numFine) continue;

                    int to = i + 1 < numCoarse ? coarseRef[i + 1] : numFine;
                    if (to > numFine) to = numFine;
                    if (to <= from) continue;

                    long groupMin = long.MaxValue;
                    for (int j = from; j < to; j++)
                        if (newSpn[j] < groupMin) groupMin = newSpn[j];

                    uint newBase = (uint)groupMin & 0xFFFE0000u;
                    W32(b, coarseBase + i * 8 + 4, newBase);
                    coarseFixed++;

                    for (int j = from; j < to; j++)
                    {
                        long rel = newSpn[j] - newBase;
                        if (rel < 0) rel = 0;
                        if (rel > 0x1FFFF)
                        {
                            // 超出 17 位字段范围时就近钳制（误差 < 1 秒）
                            rel = 0x1FFFF;
                            clamped++;
                        }
                        WriteBits(b, (fineBase + j * 4) * 8L + 15, 17, (int)rel);
                        fineFixed++;
                    }
                }
            }
        }

        File.WriteAllBytes(dstPath, b);
        return $"CLPI 包号修正：总包 {oldTotal}→{newTotalPackets}，SequenceInfo {atcFixed}+{stcFixed} 处，"
             + $"EP_map 粗 {coarseFixed} / 细 {fineFixed} 条，"
             + $"包号范围 {minOld}~{maxOld} → {minNew}~{maxNew}"
             + (clamped > 0 ? $"，钳制 {clamped} 条" : "");
    }
}
