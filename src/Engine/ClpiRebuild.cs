using System.IO;

namespace BDTool.Engine;

/// <summary>用扫描到的 IRAP 位置重建 CLPI 的 EP_map，彻底消除历史包号误差。</summary>
public static class ClpiRebuild
{
    private sealed class BitWriter
    {
        private readonly List<byte> _buf = new();
        private int _bit;
        public int Length => _buf.Count;

        public void Write(int value, int n)
        {
            for (int i = n - 1; i >= 0; i--)
            {
                if (_bit % 8 == 0) _buf.Add(0);
                if (((value >> i) & 1) != 0) _buf[^1] |= (byte)(1 << (7 - _bit % 8));
                _bit++;
            }
        }

        public void Align()
        {
            while (_bit % 8 != 0) Write(0, 1);
        }

        public byte[] ToArray() => _buf.ToArray();
    }

    private static uint BE32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static void W32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static int Bits(byte[] b, long bitPos, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++)
        {
            long p = bitPos + i;
            v = (v << 1) | ((b[p >> 3] >> (7 - (int)(p & 7))) & 1);
        }
        return v;
    }

    private sealed class Group
    {
        public int RefFine;
        public int CoarsePts;
        public uint Base;
        public readonly List<(int FinePts, int RelSpn)> Fines = new();
    }

    public static string Rebuild(string clpiPath, string dstPath,
                                 Dictionary<ushort, List<EpScan.Entry>> irap, long newTotalPackets)
    {
        var b = File.ReadAllBytes(clpiPath);
        int cpi = (int)BE32(b, 16);
        int markAddr = (int)BE32(b, 20);
        int extAddr = (int)BE32(b, 24);
        if (cpi <= 0) throw new InvalidDataException("CLPI 没有 CPI 段");

        int epMapPos = cpi + 6;
        int numStream = b[cpi + 7];
        int matched = 0, missing = 0;

        var blocks = new List<byte[]>();
        var entries = new List<(ushort Pid, int NumCoarse, int NumFine, uint Rel)>();
        int offset = 2 + numStream * 12;   // 相对 ep_map_pos（cpi+6）

        for (int s = 0; s < numStream; s++)
        {
            long e = cpi + 8 + s * 12L;
            ushort pid = (ushort)BE16(b, (int)e);
            int nCoarse = Bits(b, e * 8 + 30, 16);
            int nFine = Bits(b, e * 8 + 46, 18);
            uint rel = BE32(b, (int)e + 8);
            int sb = epMapPos + (int)rel;

            // 读旧 PTS 列表
            var pts = new List<long>();
            if (sb + 4 <= b.Length)
            {
                uint fineStart = BE32(b, sb);
                int cb = sb + 4;
                int fb = sb + (int)fineStart;
                if (fb + nFine * 4L <= b.Length)
                {
                    for (int i = 0; i < nCoarse; i++)
                    {
                        int from = Bits(b, (cb + i * 8) * 8L, 18);
                        int to = i + 1 < nCoarse ? Bits(b, (cb + (i + 1) * 8) * 8L, 18) : nFine;
                        if (from < 0 || from >= nFine) continue;
                        if (to > nFine) to = nFine;
                        int cp = Bits(b, (cb + i * 8) * 8L + 18, 14);
                        for (int j = from; j < to; j++)
                        {
                            int fp = Bits(b, (fb + j * 4) * 8L + 4, 11);
                            pts.Add(((long)(cp & 0x3FFE) << 19) + ((long)fp << 9));
                        }
                    }
                }
            }

            // 匹配新包号
            var groups = new List<Group>();
            irap.TryGetValue(pid, out var list);
            list ??= new List<EpScan.Entry>();

            var map = new Dictionary<long, long>();
            foreach (var it in list) map[it.Pts >> 9] = it.Spn;

            Group? cur = null;
            int fineIdx = 0;
            bool byIndex = list.Count == pts.Count;
            int seq = 0;
            foreach (var p in pts)
            {
                long key = p >> 9;
                long spn;
                if (byIndex)
                {
                    spn = list[seq++].Spn;
                    matched++;
                    goto HaveSpn;
                }
                if (!map.TryGetValue(key, out spn))
                {
                    long best = long.MaxValue; spn = 0;
                    foreach (var it in list)
                    {
                        long d = Math.Abs((it.Pts >> 9) - key);
                        if (d < best) { best = d; spn = it.Spn; }
                    }
                    missing++;
                }
                else matched++;
            HaveSpn:;

                int coarsePts = (int)(((p >> 20) << 1) & 0x3FFE);
                int finePts = (int)((p - ((long)coarsePts << 19)) >> 9);
                if (finePts < 0 || finePts > 0x7FF) finePts = 0;

                // 分组条件：SPN 相对 17 位 fine 字段溢出 → 换 group；
                // 另外 coarse 表里的 PTS 只有 14 位（bit32..20），一个 group 内 PTS 跨度必须 < 2^20 tick，
                // 否则 11 位 PTS_EP_fine 会回绕、重建出的 PTS 会被截断（低码率 / 长 GOP 素材会踩到）。
                if (cur == null || spn - cur.Base > 0x1FFFF
                    || p >= ((long)cur.CoarsePts << 19) + (1L << 20))
                {
                    cur = new Group
                    {
                        RefFine = fineIdx,
                        CoarsePts = coarsePts,
                        Base = (uint)(spn & ~0x1FFFFL),
                    };
                    groups.Add(cur);
                }
                cur.Fines.Add((finePts, (int)(spn - cur.Base)));
                fineIdx++;
            }

            var w = new BitWriter();
            w.Write(4 + groups.Count * 8, 32);                 // fine_start
            foreach (var g in groups)
            {
                w.Write(g.RefFine, 18);
                w.Write(g.CoarsePts, 14);
                w.Write((int)g.Base, 32);
            }
            foreach (var g in groups)
                foreach (var f in g.Fines)
                {
                    w.Write(0, 1);                             // is_angle_change
                    w.Write(1, 3);                             // i_end_position_offset
                    w.Write(f.FinePts, 11);
                    w.Write(f.RelSpn, 17);
                }
            w.Align();

            entries.Add((pid, groups.Count, fineIdx, (uint)offset));
            var blk = w.ToArray();
            blocks.Add(blk);
            offset += blk.Length;
        }

        // 组装新 CPI
        int headerLen = 8 + numStream * 12;
        int totalLen = headerLen + blocks.Sum(x => x.Length);
        var cpiBytes = new List<byte>(totalLen);
        void A32(uint v) { cpiBytes.Add((byte)(v >> 24)); cpiBytes.Add((byte)(v >> 16)); cpiBytes.Add((byte)(v >> 8)); cpiBytes.Add((byte)v); }
        A32((uint)(totalLen - 4));
        cpiBytes.Add(0x00); cpiBytes.Add(0x01);
        cpiBytes.Add(0x00); cpiBytes.Add((byte)numStream);

        foreach (var (pid, nc, nf, rel) in entries)
        {
            var w = new BitWriter();
            w.Write(pid, 16);
            w.Write(0, 10);
            w.Write(1, 4);
            w.Write(nc, 16);
            w.Write(nf, 18);
            w.Write((int)rel, 32);
            cpiBytes.AddRange(w.ToArray());
        }
        foreach (var blk in blocks) cpiBytes.AddRange(blk);

        int oldCpiLen = (int)BE32(b, cpi);
        int delta = cpiBytes.Count - (oldCpiLen + 4);

        var outBytes = new List<byte>(b.Length + delta);
        for (int i = 0; i < cpi; i++) outBytes.Add(b[i]);
        outBytes.AddRange(cpiBytes);
        for (int i = cpi + 4 + oldCpiLen; i < b.Length; i++) outBytes.Add(b[i]);

        var result = outBytes.ToArray();
        W32(result, 20, (uint)(markAddr + delta));
        if (extAddr > 0) W32(result, 24, (uint)(extAddr + delta));
        W32(result, 56, (uint)newTotalPackets);

        File.WriteAllBytes(dstPath, result);
        return $"EP_map 重建：{numStream} 个流，命中 {matched}/缺失 {missing}，CPI {oldCpiLen + 4}→{cpiBytes.Count} 字节";
    }
}
