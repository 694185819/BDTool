using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 只读 UDF 遍历器：对比不同写入器产出的镜像结构。
/// AVDP → VDS → PD/LVD → FSD → 根 ICB → FID 链 → FE/EFE
/// </summary>
public static class UdfWalk
{
    private const int BS = 2048;

    private static ushort U16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
    private static uint U32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
    private static ulong U64(byte[] b, int o) => U32(b, o) | ((ulong)U32(b, o + 4) << 32);

    private static string TagName(int t) => t switch
    {
        261 => "FE", 266 => "EFE", 256 => "FSD", 262 => "FID", 265 => "TE", _ => "t" + t
    };

    public static string Walk(string isoPath, int maxDepth = 6, int maxNodes = 600)
    {
        var sb = new StringBuilder();
        using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[BS];

        byte[] Sec(long s)
        {
            fs.Seek(s * BS, SeekOrigin.Begin);
            int n = 0;
            while (n < BS) { int r = fs.Read(buf, n, BS - n); if (r <= 0) break; n += r; }
            return buf;
        }

        var avdp = Sec(256);
        long vds = U32(avdp, 20);
        if (vds == 0) return "不是 UDF（AVDP 缺失）\n";

        long partStart = 0;
        long fsdBlock = -1;
        for (int i = 0; i < 10; i++)
        {
            var d = Sec(vds + i);
            int t = U16(d, 0);
            if (t == 0) break;
            if (t == 5) partStart = U32(d, 188);
            if (t == 6) fsdBlock = U32(d, 252);      // logicalVolumeContentsUse.logBlock
        }
        if (partStart == 0) return "找不到分区描述符\n";

        // FSD：优先用 LVD 指的位置，找不到就在分区前 32 块里扫 tag=256
        sb.AppendLine($"[定位] 分区起点={partStart}  LVD 指示 FSD 块={fsdBlock}");
        long fsdSec = -1;
        var fsd = Sec(0);
        var candidates = new List<long>();
        if (fsdBlock >= 0) candidates.Add(partStart + fsdBlock);
        for (int i = 0; i < 32; i++) candidates.Add(partStart + i);
        foreach (var s in candidates)
        {
            var d = Sec(s);
            if (U16(d, 0) == 256) { fsdSec = s; fsd = d; break; }
        }
        if (fsdSec < 0)
        {
            sb.AppendLine("[定位] 分区前 32 块的 tag：");
            for (int i = 0; i < 8; i++)
            {
                var d = Sec(partStart + i);
                sb.AppendLine($"  +{i}: tag={U16(d, 0)}");
            }
            return sb.AppendLine("找不到文件集描述符").ToString();
        }
        long rootBlock = U32(fsd, 404);
        sb.AppendLine($"分区起点 {partStart}  FSD@{fsdSec}  根ICB 逻辑块 {rootBlock}");

        var nodes = new List<string>();
        var queue = new Queue<(long block, string path, int depth)>();
        var seen = new HashSet<long>();
        queue.Enqueue((rootBlock, "/", 0));

        while (queue.Count > 0 && nodes.Count < maxNodes)
        {
            var (block, path, depth) = queue.Dequeue();
            if (!seen.Add(block)) continue;

            var icbSec = partStart + block;
            var d = Sec(icbSec);
            int tag = U16(d, 0);
            if (tag != 261 && tag != 266)
            {
                nodes.Add($"{path,-44} ✗ ICB tag={tag}");
                continue;
            }

            int flags = U16(d, 34);
            int fileType = d[27];
            ulong infoLen = U64(d, 56);
            int adType = flags & 0x07;

            int adOff = tag == 261 ? 180 + (int)U32(d, 172) : 224 + (int)U32(d, 216);
            int adLen = tag == 261 ? (int)U32(d, 176) : (int)U32(d, 220);
            if (adOff + adLen > BS) adLen = BS - adOff;

            var kinds = new List<string>();
            var dirPairs = new List<(long block, string name)>();

            if (adType == 3)   // AD 内嵌在 ICB 中
            {
                int p = adOff;
                int end = adOff + adLen;
                while (p + 8 <= end)
                {
                    int len = (int)U32(d, p);
                    if (len == 0) break;
                    kinds.Add($"emb{len}");
                    if (fileType == 4) ParseDir(d, p + 8, len, dirPairs);
                    p += 8 + len;
                }
            }
            else if (adType == 0 || adType == 1)
            {
                int unit = adType == 0 ? 8 : 16;
                for (int p = adOff; p + unit <= adOff + adLen; p += unit)
                {
                    int len = (int)U32(d, p);
                    long lb = U32(d, p + 4);
                    if (len == 0) break;
                    kinds.Add(adType == 0 ? $"short{len}" : $"long{len}");
                    if (fileType == 4)
                    {
                        var db = Sec(partStart + lb);
                        ParseDir(db, 0, len, dirPairs);
                    }
                }
            }

            nodes.Add($"{path,-44} {TagName(tag),-3} icbFlags=0x{flags:X4} adType={adType} type={fileType} infoLen={infoLen,9} ad=[{string.Join(",", kinds)}]");

            if (fileType == 4 && depth < maxDepth)
                foreach (var (cb, name) in dirPairs)
                    queue.Enqueue((cb, path.TrimEnd('/') + "/" + name, depth + 1));
        }

        foreach (var l in nodes) sb.AppendLine(l);
        sb.AppendLine($"共 {nodes.Count} 个节点");
        return sb.ToString();
    }

    /// <summary>解析目录数据里的 FID 链，产出 (ICB 逻辑块, 名称)。</summary>
    private static void ParseDir(byte[] b, int start, int len, List<(long, string)> outp)
    {
        int p = start;
        int end = Math.Min(b.Length, start + len);
        while (p + 40 <= end)
        {
            int tag = (b[p] | (b[p + 1] << 8));
            if (tag != 262) break;
            int nameLen = b[p + 19];
            long icbBlock = U32(b, p + 24);
            int implLen = (b[p + 36] | (b[p + 37] << 8));
            int nameStart = p + 40 + implLen;
            string name = "";
            if (nameLen > 0 && nameStart + nameLen <= end)
            {
                int comp = b[nameStart];
                if (comp == 8)
                    for (int k = 1; k < nameLen; k++) name += (char)b[nameStart + k];
                else if (comp == 16)
                    for (int k = 1; k + 1 < nameLen; k += 2) name += (char)((b[nameStart + k] << 8) | b[nameStart + k + 1]);
                else
                    name = $"<cs{comp}>";
            }
            else
            {
                // 父目录 FID（名称为空）
            }

            int total = 40 + implLen + nameLen;
            total = (total + 3) & ~3;
            if (name.Length > 0) outp.Add((icbBlock, name));
            p += total;
        }
    }
}
