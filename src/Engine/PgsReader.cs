using System.IO;

namespace BDTool.Engine;

/// <summary>一个可直接封进 PES 的 PGS 段（type + size + data）。</summary>
public sealed class PgsSegment
{
    public long Pts { get; init; }
    public byte[] Bytes { get; init; } = Array.Empty<byte>();   // [type][size hi][size lo][data...]
}

/// <summary>把 .sup 拆成与 BD 原盘一致的粒度：一段一个 PES。</summary>
public static class PgsReader
{
    public static List<PgsSegment> ReadSegments(string supPath, long maxPts = long.MaxValue)
    {
        var b = File.ReadAllBytes(supPath);
        var list = new List<PgsSegment>();

        int p = 0;
        while (p + 13 <= b.Length)
        {
            if (b[p] != 0x50 || b[p + 1] != 0x47) break;

            long pts = ((long)b[p + 2] << 24) | ((long)b[p + 3] << 16) | ((long)b[p + 4] << 8) | b[p + 5];
            byte type = b[p + 10];
            int size = (b[p + 11] << 8) | b[p + 12];
            int data = p + 13;
            if (data + size > b.Length) break;

            var seg = new byte[3 + size];
            seg[0] = type;
            seg[1] = (byte)(size >> 8);
            seg[2] = (byte)(size & 0xFF);
            Array.Copy(b, data, seg, 3, size);

            if (pts <= maxPts) list.Add(new PgsSegment { Pts = pts, Bytes = seg });

            p = data + size;
        }

        return list;
    }
}
