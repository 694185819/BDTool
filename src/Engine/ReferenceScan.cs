using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>扫描 BDMV 的引用关系：clip ↔ 播放列表 ↔ 影片对象，用于安全删除前的依赖分析。</summary>
public static class ReferenceScan
{
    private static int BE16(byte[] b, int o) => (b[o] << 8) | b[o + 1];
    private static int BE32(byte[] b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    public sealed class Report
    {
        public Dictionary<string, List<string>> ClipToPlaylists { get; } = new();   // clip → mpls
        public Dictionary<string, int> PlaylistMovieRefs { get; } = new();          // mpls → 影片对象引用数
        public List<int> FirstPlaybackObjects { get; } = new();
        public List<int> TopMenuObjects { get; } = new();
        public List<string> Warnings { get; } = new();
        public int MovieObjectCount;
    }

    public static Report Scan(string bdmvDir)
    {
        var r = new Report();
        var playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
        var mplsFiles = Directory.Exists(playlistDir)
            ? Directory.GetFiles(playlistDir, "*.mpls").OrderBy(x => x).ToArray()
            : Array.Empty<string>();

        var playlistNames = new Dictionary<int, string>();
        foreach (var f in mplsFiles)
        {
            var name = Path.GetFileName(f);
            if (int.TryParse(Path.GetFileNameWithoutExtension(f), out var num)) playlistNames[num] = name;

            try
            {
                var pl = MplsParser.Parse(f);
                foreach (var pi in pl.PlayItems)
                {
                    if (!r.ClipToPlaylists.TryGetValue(pi.Clip, out var list))
                        r.ClipToPlaylists[pi.Clip] = list = new List<string>();
                    if (!list.Contains(name)) list.Add(name);
                }
                r.PlaylistMovieRefs[name] = 0;
            }
            catch (Exception ex)
            {
                r.Warnings.Add($"{name} 解析失败：{ex.Message}");
            }
        }

        // index.bdmv：FirstPlayback / TopMenu 指向的影片对象
        var indexPath = Path.Combine(bdmvDir, "index.bdmv");
        if (File.Exists(indexPath))
        {
            try
            {
                var b = File.ReadAllBytes(indexPath);
                if (b.Length > 44 && Encoding.ASCII.GetString(b, 0, 4) == "INDX")
                {
                    int p = 40;   // IndexesStartAddress 之后
                    r.FirstPlaybackObjects.Add(BE16(b, p + 2));
                    r.TopMenuObjects.Add(BE16(b, p + 4));
                }
            }
            catch (Exception ex) { r.Warnings.Add("index.bdmv 解析失败：" + ex.Message); }
        }

        // MovieObject.bdmv：命令里的 PlayPL 引用
        var mobjPath = Path.Combine(bdmvDir, "MovieObject.bdmv");
        if (File.Exists(mobjPath))
        {
            try
            {
                var b = File.ReadAllBytes(mobjPath);
                if (b.Length > 44 && Encoding.ASCII.GetString(b, 0, 4) == "MOBJ")
                {
                    int mobjStart = BE32(b, 40);
                    if (mobjStart > 0 && mobjStart + 2 <= b.Length)
                    {
                        int n = BE16(b, mobjStart);
                        r.MovieObjectCount = n;
                        int p = mobjStart + 2;
                        for (int i = 0; i < n && p + 5 <= b.Length; i++)
                        {
                            int nCmd = BE16(b, p + 3);
                            int q = p + 5;
                            for (int c = 0; c < nCmd && q + 12 <= b.Length; c++)
                            {
                                int opcode = b[q] >> 3;
                                // PlayPL 系列：0x11–0x14
                                if (opcode >= 0x11 && opcode <= 0x14)
                                {
                                    int plNum = BE16(b, q + 4);
                                    if (playlistNames.TryGetValue(plNum, out var pname))
                                        r.PlaylistMovieRefs[pname] = r.PlaylistMovieRefs.GetValueOrDefault(pname) + 1;
                                }
                                q += 12;
                            }
                            p = q;
                        }
                    }
                }
            }
            catch (Exception ex) { r.Warnings.Add("MovieObject.bdmv 解析失败：" + ex.Message); }
        }

        return r;
    }

    public static string Format(Report r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"影片对象 {r.MovieObjectCount} 个，FirstPlayback=MO#{string.Join(",", r.FirstPlaybackObjects)}，"
                    + $"TopMenu=MO#{string.Join(",", r.TopMenuObjects)}");
        sb.AppendLine();
        sb.AppendLine("播放列表 ← 影片对象引用");
        foreach (var kv in r.PlaylistMovieRefs.OrderBy(x => x.Key))
            sb.AppendLine($"  {kv.Key}  {(kv.Value > 0 ? $"被 {kv.Value} 处引用" : "未被任何影片对象引用")}");
        sb.AppendLine();
        sb.AppendLine("Clip ← 播放列表引用");
        foreach (var kv in r.ClipToPlaylists.OrderBy(x => x.Key))
            sb.AppendLine($"  {kv.Key}.m2ts  ←  {string.Join(", ", kv.Value)}");
        foreach (var w in r.Warnings) sb.AppendLine("⚠ " + w);
        return sb.ToString();
    }
}
