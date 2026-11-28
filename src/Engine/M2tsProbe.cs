using System.IO;

namespace BDTool.Engine;

public static class M2tsProbe
{
    /// <summary>读取某个 PID 第一个 PES 的 PTS（90kHz）。找不到返回 -1。</summary>
    public static long FirstPesPts(string path, ushort pid, int maxPackets = 400000)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var rec = new byte[192];
        for (int i = 0; i < maxPackets; i++)
        {
            if (fs.Read(rec, 0, 192) != 192) break;
            if ((rec[5] & 0x1F) != (pid >> 8) || rec[6] != (pid & 0xFF)) continue;
            if ((rec[5] & 0x40) == 0) continue;

            int afc = (rec[7] >> 4) & 0x03;
            int start = 8 + (afc == 3 ? 1 + rec[8] : 0);
            if (start + 14 > 192) continue;
            if (rec[start] != 0 || rec[start + 1] != 0 || rec[start + 2] != 1) continue;

            int h = start + 9;
            long pts = ((long)(rec[h] & 0x0E) << 29)
                     | ((long)rec[h + 1] << 22)
                     | ((long)(rec[h + 2] & 0xFE) << 14)
                     | ((long)rec[h + 3] << 7)
                     | ((long)(rec[h + 4] & 0xFE) >> 1);
            return pts;
        }
        return -1;
    }
}
