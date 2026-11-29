using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>肉酱盘：把一条字幕时间轴按播放列表分段，拆成每个 clip 自己的 SUP。</summary>
public static class PlaylistInjection
{
    public sealed class ClipSlice
    {
        public string Clip = "";
        public string SupPath = "";
        public int SegmentCount;
        public long FirstPts, LastPts;
    }

    /// <summary>读 mpls + sup，按 clip 拆分并写出各自的 sup 文件（时间已换算为 clip 内绝对 PTS）。</summary>
    public static List<ClipSlice> SplitByClip(string mplsPath, string supPath, string outDir,
                                              Action<string>? log = null)
    {
        // 多角度守卫：后续按 clip 逐个注入，但 STN 是各角度共享的；多角度盘必须整体拒绝
        InjectGuard.CheckNoMultiAngle(mplsPath, s => log?.Invoke(s));

        var tl = PlaylistTimeline.Build(mplsPath);
        var segs = PgsReader.ReadSegments(supPath);
        Directory.CreateDirectory(outDir);

        var byClip = new Dictionary<string, List<(long pts, byte[] bytes)>>(StringComparer.OrdinalIgnoreCase);
        int outside = 0;
        foreach (var s in segs)
        {
            var m = tl.MapToClip(s.Pts);
            if (m == null) { outside++; continue; }
            if (!byClip.TryGetValue(m.Value.Clip, out var list))
                byClip[m.Value.Clip] = list = new List<(long, byte[])>();
            list.Add((m.Value.ClipTicks, s.Bytes));
        }

        var result = new List<ClipSlice>();
        foreach (var kv in byClip.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var list = kv.Value.OrderBy(x => x.pts).ToList();
            var path = Path.Combine(outDir, kv.Key + ".sup");
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                foreach (var (pts, bytes) in list)
                {
                    fs.Write("PG"u8);
                    WriteBE32(fs, (uint)pts);
                    WriteBE32(fs, (uint)pts);   // DTS 与 PTS 相同
                    fs.Write(bytes, 0, bytes.Length);
                }
            }
            result.Add(new ClipSlice
            {
                Clip = kv.Key,
                SupPath = path,
                SegmentCount = list.Count,
                FirstPts = list[0].pts,
                LastPts = list[^1].pts,
            });
            log?.Invoke($"{kv.Key}.sup  {list.Count} 段  {Ts(list[0].pts)} ~ {Ts(list[^1].pts)}");
        }

        if (outside > 0) log?.Invoke($"⚠ {outside} 段字幕落在时间轴之外，已忽略");
        log?.Invoke($"共 {result.Count} 个 clip，{segs.Count - outside} 段字幕");
        return result;
    }

    private static string Ts(long ticks) => TimeSpan.FromSeconds(ticks / 90000.0).ToString(@"hh\:mm\:ss");

    private static void WriteBE32(Stream s, uint v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    /// <summary>把拆分结果汇总成可读报告。</summary>
    public static string Describe(string mplsPath, List<ClipSlice> slices)
    {
        var tl = PlaylistTimeline.Build(mplsPath);
        var sb = new StringBuilder();
        sb.AppendLine($"播放列表 {Path.GetFileName(mplsPath)}：{tl.Segments.Count} 段，{slices.Count} 个 clip 需要注入");
        foreach (var s in slices)
            sb.AppendLine($"  {s.Clip}  {s.SegmentCount,5} 段  {Ts(s.FirstPts)} ~ {Ts(s.LastPts)}  → {Path.GetFileName(s.SupPath)}");
        return sb.ToString();
    }
}
