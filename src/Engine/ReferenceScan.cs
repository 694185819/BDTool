using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 扫描 BDMV 的引用关系：index.bdmv 标题 → 影片对象/BDJO → 播放列表，以及 clip ↔ 播放列表。
///
/// 结构依据 libbluray index_parse.c / mobj_parse.c / bdjo_parse.c + hdmv_vm.c：
///   · index.bdmv：index_start + 4 = FirstPlayback、+16 = TopMenu、+28 = number_of_titles、
///     +30 = 标题数组（每项 12 字节）；object_type 2 位：**1 = HDMV，2 = BD-J**（不是 0/1）。
///   · MovieObject.bdmv：@40 data_len、@48 num_objects、对象从 @50 开始；
///     每个对象 4 字节头（3 位标志 + 13 位 padding + 16 位命令数），命令 12 字节。
///   · PlayPL：命令首字节 op_cnt(3)/grp(2)/sub_grp(3)，第 2 字节 imm_op1/imm_op2/branch_opt(4)；
///     playlist 号在 dst（字节 4..7，32 位），仅当 imm_op1=1 时是立即数，否则来自 GPR。
///   · BD-J 的播放列表引用不在 MovieObject，而在 BDJO 的 AccessiblePlaylists（及 JAR 内 Java 应用）。
/// </summary>
public static class ReferenceScan
{
    public sealed class PlaylistRefInfo
    {
        public int MovieObjectRefs;      // MovieObject 命令里的直接 PlayPL/LinkPI 引用数
        public int TitleReachRefs;       // 从标题/FirstPlay/TopMenu 可达的引用数
        public bool BdjoAccessible;      // BDJO 的 AccessiblePlaylists 明确列出
        public bool BdjoAccessToAll;     // BDJO 声明 access_to_all（可访问全部播放列表）
    }

    public sealed class TitleRow
    {
        public string Label = "";
        public NavObject Obj = new();
        public int AccessType;
        public List<int> Playlists = new();
        public bool ViaJump;
        public string Note = "";
        public int? BdjoPlaylistCount;
        public bool? BdjoAccessToAll;
        public bool ViaBdjo;
    }

    public sealed class BdjoInfo
    {
        public string Name = "";
        public string Path = "";
        public BdjoAccessiblePlaylists? Access;
        public string? Error;
    }

    public sealed class Report
    {
        public string BdmvDir = "";
        public bool HasIndex;
        public bool HasMovieObject;
        public IndexBdmv? Index;
        public MovieObjects? MovieObjects;
        public List<MobjAnalyzer.ObjectAnalysis> ObjectAnalysis { get; } = new();
        public List<TitleRow> FirstPlay { get; } = new();
        public List<TitleRow> TopMenu { get; } = new();
        public List<TitleRow> Titles { get; } = new();
        public List<BdjoInfo> Bdjos { get; } = new();
        public List<string> PlaylistNames { get; } = new();
        public SortedDictionary<int, PlaylistRefInfo> PlaylistRefs { get; } = new();
        public Dictionary<string, List<string>> ClipToPlaylists { get; } = new();
        public bool IsBdjDisc;
        public bool AnyBdjObject;
        public int BdjoFileCount, JarFileCount;
        public List<string> Warnings { get; } = new();
    }

    public static Report Scan(string bdmvDir)
    {
        var r = new Report { BdmvDir = Path.GetFullPath(bdmvDir) };
        var playlistDir = Path.Combine(bdmvDir, "PLAYLIST");
        var mplsFiles = Directory.Exists(playlistDir)
            ? Directory.GetFiles(playlistDir, "*.mpls").OrderBy(x => x, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

        var playlistNumbers = new SortedDictionary<int, string>();
        foreach (var f in mplsFiles)
        {
            var name = Path.GetFileName(f);
            r.PlaylistNames.Add(name);
            if (int.TryParse(Path.GetFileNameWithoutExtension(f), out var num))
                playlistNumbers[num] = name;
            try
            {
                var pl = MplsParser.Parse(f);
                foreach (var pi in pl.PlayItems)
                {
                    if (!r.ClipToPlaylists.TryGetValue(pi.Clip, out var list))
                        r.ClipToPlaylists[pi.Clip] = list = new List<string>();
                    if (!list.Contains(name)) list.Add(name);
                }
            }
            catch (Exception ex)
            {
                r.Warnings.Add($"{name} 解析失败：{ex.Message}");
            }
        }
        foreach (var kv in playlistNumbers)
            r.PlaylistRefs[kv.Key] = new PlaylistRefInfo();

        // index.bdmv
        var indexPath = Path.Combine(bdmvDir, "index.bdmv");
        if (File.Exists(indexPath))
        {
            try
            {
                r.Index = IndexBdmv.Parse(File.ReadAllBytes(indexPath));
                r.HasIndex = true;
            }
            catch (Exception ex) { r.Warnings.Add("index.bdmv 解析失败：" + ex.Message); }
        }
        else r.Warnings.Add("缺少 index.bdmv");

        // MovieObject.bdmv
        var mobjPath = Path.Combine(bdmvDir, "MovieObject.bdmv");
        if (File.Exists(mobjPath))
        {
            try
            {
                r.MovieObjects = MovieObjects.Parse(File.ReadAllBytes(mobjPath));
                r.HasMovieObject = true;
                r.ObjectAnalysis.AddRange(MobjAnalyzer.Analyze(r.MovieObjects));
                foreach (var a in r.ObjectAnalysis)
                    foreach (var (_, pl, _) in a.Playlists)
                        if (r.PlaylistRefs.TryGetValue(pl, out var info))
                            info.MovieObjectRefs++;
            }
            catch (Exception ex) { r.Warnings.Add("MovieObject.bdmv 解析失败：" + ex.Message); }
        }
        else r.Warnings.Add("缺少 MovieObject.bdmv");

        // BD-J 识别：BDMV/JAR、BDMV/BDJO 是否有文件；index 是否有 BD-J 对象
        var bdjoDir = Path.Combine(bdmvDir, "BDJO");
        var jarDir = Path.Combine(bdmvDir, "JAR");
        var bdjoFiles = Directory.Exists(bdjoDir)
            ? Directory.GetFiles(bdjoDir).OrderBy(x => x, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        var jarFiles = Directory.Exists(jarDir)
            ? Directory.GetFiles(jarDir, "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
        r.BdjoFileCount = bdjoFiles.Length;
        r.JarFileCount = jarFiles.Count(x => x.EndsWith(".jar", StringComparison.OrdinalIgnoreCase));
        r.AnyBdjObject = r.Index != null &&
                         (r.Index.FirstPlay.IsBdj || r.Index.TopMenu.IsBdj || r.Index.Titles.Any(t => t.IsBdj));

        // BDJO 解析（每个文件一次）
        foreach (var f in bdjoFiles)
        {
            var info = new BdjoInfo { Name = Path.GetFileNameWithoutExtension(f), Path = f };
            try { info.Access = BdjoParser.Parse(File.ReadAllBytes(f)); }
            catch (Exception ex) { info.Error = ex.Message; }
            r.Bdjos.Add(info);
            if (info.Error != null) r.Warnings.Add($"BDJO {info.Name} 解析失败：{info.Error}");
        }
        foreach (var b in r.Bdjos.Where(b => b.Access != null))
        {
            if (b.Access!.AccessToAll)
                foreach (var pr in r.PlaylistRefs.Values) pr.BdjoAccessToAll = true;
            foreach (var nm in b.Access.Playlists)
            {
                if (int.TryParse(nm, out var num) && r.PlaylistRefs.TryGetValue(num, out var pr))
                    pr.BdjoAccessible = true;
            }
        }
        r.IsBdjDisc = r.AnyBdjObject || r.Bdjos.Any(b => b.Access != null) || r.JarFileCount > 0;

        if (r.Index == null) return r;

        // 标题 → 对象 → 播放列表
        r.FirstPlay.AddRange(DescribeTitle("FirstPlayback", r.Index.FirstPlay, 0, r));
        r.TopMenu.AddRange(DescribeTitle("TopMenu", r.Index.TopMenu, 0, r));
        for (int i = 0; i < r.Index.Titles.Count; i++)
            r.Titles.AddRange(DescribeTitle($"标题 {i + 1}", r.Index.Titles[i], r.Index.Titles[i].AccessType, r, i + 1));

        foreach (var row in r.FirstPlay.Concat(r.TopMenu).Concat(r.Titles))
            foreach (var pl in row.Playlists)
                if (r.PlaylistRefs.TryGetValue(pl, out var info))
                    info.TitleReachRefs++;

        return r;
    }

    private static IEnumerable<TitleRow> DescribeTitle(string label, NavObject obj, int accessType, Report r, int titleNumber = 0)
    {
        var row = new TitleRow { Label = label, Obj = obj, AccessType = accessType };
        if (obj.IsHdmv)
        {
            row.Note = obj.IdRef == 0xFFFF ? "影片对象号 0xFFFF（未使用）" : "";
            if (obj.IdRef != 0xFFFF && obj.IdRef >= 0 && obj.IdRef < r.ObjectAnalysis.Count)
            {
                var (playlists, viaJump) = ReachPlaylists(obj.IdRef, r);
                row.Playlists = playlists;
                row.ViaJump = viaJump;
            }
            else if (obj.IdRef != 0xFFFF)
            {
                row.Note = $"影片对象 #{obj.IdRef} 不存在（共 {r.ObjectAnalysis.Count} 个）";
                r.Warnings.Add($"{label} 引用的影片对象 #{obj.IdRef} 不存在");
            }
        }
        else if (obj.IsBdj)
        {
            row.ViaBdjo = true;
            var name = obj.BdjName.TrimEnd('\0', ' ');
            var info = r.Bdjos.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (info == null)
            {
                row.Note = $"BDJO '{name}.bdjo' 不存在（BD-J 引用无法枚举）";
                r.Warnings.Add($"{label} 的 BDJO '{name}.bdjo' 不存在");
            }
            else if (info.Error != null)
            {
                row.Note = $"BDJO '{name}.bdjo' 解析失败：{info.Error}";
            }
            else
            {
                row.BdjoAccessToAll = info.Access!.AccessToAll;
                row.BdjoPlaylistCount = info.Access.Playlists.Count;
                foreach (var nm in info.Access.Playlists)
                    if (int.TryParse(nm, out var num)) row.Playlists.Add(num);
                row.Note = info.Access.AccessToAll
                    ? "BDJO 声明 accessible_playlists access_to_all_flag=1（Java 应用可访问全部播放列表，具体引用在 JAR 内）"
                    : $"BDJO accessible_playlists 列出 {info.Access.Playlists.Count} 个播放列表";
            }
        }
        else
        {
            row.Note = $"未知对象类型 {obj.ObjectType}";
        }
        yield return row;
    }

    /// <summary>
    /// 从影片对象出发求可达播放列表：跟随 JumpObject/CallObject（对象间）与 JumpTitle/CallTitle（标题间，
    /// 再落到该标题的影片对象）。直达的标 viaJump=false，只有跳转后才到的标 viaJump=true。
    /// </summary>
    private static (List<int> Playlists, bool ViaJump) ReachPlaylists(int objectIndex, Report r)
    {
        var direct = new HashSet<int>();
        var jumped = new HashSet<int>();
        if (objectIndex < 0 || objectIndex >= r.ObjectAnalysis.Count) return (new List<int>(), false);

        var seenObjects = new HashSet<int>();
        var seenTitles = new HashSet<int>();
        var queue = new Queue<(int Obj, bool Jumped)>();
        queue.Enqueue((objectIndex, false));
        while (queue.Count > 0)
        {
            var (cur, isJumped) = queue.Dequeue();
            if (!seenObjects.Add(cur)) continue;
            var a = r.ObjectAnalysis[cur];
            foreach (var (_, pl, _) in a.Playlists)
                (isJumped ? jumped : direct).Add(pl);
            foreach (var next in a.JumpObjects)
                if (next >= 0 && next < r.ObjectAnalysis.Count) queue.Enqueue((next, true));
            foreach (var t in a.JumpTitles)
            {
                if (r.Index == null || t < 1 || t > r.Index.Titles.Count) continue;
                if (!seenTitles.Add(t)) continue;
                var obj = r.Index.Titles[t - 1];
                if (obj.IsHdmv && obj.IdRef != 0xFFFF && obj.IdRef < r.ObjectAnalysis.Count)
                    queue.Enqueue((obj.IdRef, true));
            }
        }
        jumped.ExceptWith(direct);
        var list = direct.Concat(jumped).ToList();
        list.Sort();
        return (list, jumped.Count > 0);
    }

    public static string Format(Report r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"BDMV：{r.BdmvDir}");
        sb.AppendLine();

        // 盘类型
        var kind = r.IsBdjDisc ? "BD-J 盘" : "HDMV 盘";
        sb.AppendLine($"盘类型：{kind}"
                    + $"（index 中 BD-J 标题 {(r.AnyBdjObject ? "有" : "无")}；BDMV/BDJO {r.BdjoFileCount} 个文件，BDMV/JAR {r.JarFileCount} 个 .jar）");

        if (r.Index != null)
        {
            int bdjTitles = r.Index.Titles.Count(t => t.IsBdj);
            int hdmvTitles = r.Index.Titles.Count(t => t.IsHdmv);
            sb.AppendLine($"index.bdmv：版本 {r.Index.Version}，标题 {r.Index.Titles.Count} 个（HDMV {hdmvTitles} / BD-J {bdjTitles}）");
            sb.AppendLine("  FirstPlayback：" + r.Index.FirstPlay.Describe());
            sb.AppendLine("  TopMenu      ：" + r.Index.TopMenu.Describe());
        }
        if (r.MovieObjects != null)
            sb.AppendLine($"MovieObject.bdmv：版本 {r.MovieObjects.Version}，影片对象 {r.MovieObjects.Objects.Count} 个");
        if (r.IsBdjDisc)
        {
            sb.AppendLine();
            sb.AppendLine("⚠ 这是 BD-J 盘：播放列表引用关系来自 BDJO 的 accessible_playlists（以及 JAR 内 Java 应用），"
                        + "不在 MovieObject；下面 MovieObject 的引用数不代表 BD-J 菜单实际引用了哪些播放列表，"
                        + "不能据此判断某个播放列表“未被引用”。");
            foreach (var b in r.Bdjos)
            {
                if (b.Error != null)
                    sb.AppendLine($"  BDJO {b.Name}：解析失败 — {b.Error}");
                else if (b.Access!.AccessToAll)
                    sb.AppendLine($"  BDJO {b.Name}：accessible_playlists access_to_all_flag=1（Java 应用可访问全部播放列表），"
                                + $"autostart_first_playlist_flag={b.Access.Autostart}");
                else
                    sb.AppendLine($"  BDJO {b.Name}：accessible_playlists = [{string.Join(", ", b.Access.Playlists)}]，"
                                + $"access_to_all_flag=0，autostart_first_playlist_flag={b.Access.Autostart}");
            }
        }
        sb.AppendLine();

        // 标题表
        sb.AppendLine("标题 → 影片对象 → 播放列表");
        foreach (var row in r.FirstPlay.Concat(r.TopMenu).Concat(r.Titles))
        {
            string plText;
            if (row.Obj.IsBdj)
            {
                if (row.BdjoAccessToAll == true)
                    plText = "BDJO 声明 access_to_all_flag=1（Java 应用可访问全部播放列表；具体引用在 JAR 内，静态不可枚举）";
                else if (row.Playlists.Count > 0)
                    plText = string.Join(", ", row.Playlists.Select(PlName)) + "（BDJO accessible_playlists 列出）";
                else
                    plText = row.Note.Length > 0 ? row.Note : "BDJO 未列出可访问播放列表";
            }
            else if (row.Playlists.Count > 0)
                plText = string.Join(", ", row.Playlists.Select(PlName)) + (row.ViaJump ? "（经 Jump 可达）" : "");
            else if (row.Note.Length > 0)
                plText = "—（" + row.Note + "）";
            else
                plText = "—（影片对象里没有可静态解析的 PlayPL，可能是运行期动态菜单逻辑）";
            sb.AppendLine($"  {row.Label}：{row.Obj.Describe()}  →  {plText}");
            if (row.Note.Length > 0 && !row.Obj.IsBdj && row.Playlists.Count > 0)
                sb.AppendLine($"      · {row.Note}");
        }
        if (r.Index == null) sb.AppendLine("  （index.bdmv 缺失或无法解析）");
        sb.AppendLine();

        // MovieObject 命令引用
        sb.AppendLine("MovieObject 命令里的播放列表引用（PlayPL / PlayPL_PI / PlayPL_PM / LinkPI）");
        bool anyCmd = false;
        foreach (var a in r.ObjectAnalysis)
        {
            if (a.Playlists.Count == 0 && a.DynamicPlays.Count == 0) continue;
            anyCmd = true;
            sb.AppendLine($"  影片对象 #{a.ObjectIndex}：");
            foreach (var (cmd, pl, op) in a.Playlists)
                sb.AppendLine($"    cmd {cmd,5}  {op,-9} → {PlName(pl)}");
            foreach (var (cmd, op, reg) in a.DynamicPlays)
            {
                string regText = (reg & 0x80000000) != 0 ? $"PSR 0x{reg & 0x7F:X2}" : $"GPR 0x{reg & 0xFFF:X3}";
                sb.AppendLine($"    cmd {cmd,5}  {op,-9} → 播放列表号在 {regText}（动态，无法静态确定）");
            }
            if (a.HasDynamicControlFlow)
                sb.AppendLine("    （存在运行期才确定目标的跳转）");
        }
        if (!anyCmd) sb.AppendLine("  （没有可静态解析的 PlayPL 引用）");
        sb.AppendLine();

        // 播放列表汇总
        sb.AppendLine("播放列表引用汇总");
        foreach (var kv in r.PlaylistRefs)
        {
            var info = kv.Value;
            var parts = new List<string> { $"MovieObject 直接引用 {info.MovieObjectRefs} 处", $"标题可达 {info.TitleReachRefs} 处" };
            if (info.BdjoAccessible) parts.Add("BDJO 明确列出");
            if (info.BdjoAccessToAll) parts.Add("BDJO access_to_all（Java 可访问全部）");
            string verdict;
            if (r.IsBdjDisc)
                verdict = info.MovieObjectRefs > 0 || info.TitleReachRefs > 0 ? "" : "（BD-J 盘：不能据此判定未被引用）";
            else
                verdict = info.MovieObjectRefs == 0 && info.TitleReachRefs == 0 ? "⚠ 未被任何影片对象/标题引用" : "";
            sb.AppendLine($"  {PlName(kv.Key)}  {string.Join("，", parts)}{(verdict.Length > 0 ? "  " + verdict : "")}");
        }
        if (r.PlaylistRefs.Count == 0) sb.AppendLine("  （没有播放列表）");
        sb.AppendLine();

        // clip 引用（保持旧报告的这一段）
        sb.AppendLine("Clip ← 播放列表引用");
        if (r.ClipToPlaylists.Count == 0) sb.AppendLine("  （无）");
        foreach (var kv in r.ClipToPlaylists.OrderBy(x => x.Key, StringComparer.Ordinal))
            sb.AppendLine($"  {kv.Key}.m2ts  ←  {string.Join(", ", kv.Value)}");

        foreach (var w in r.Warnings) sb.AppendLine("⚠ " + w);
        return sb.ToString();
    }

    private static string PlName(int num) => $"{num:D5}.mpls";
}
