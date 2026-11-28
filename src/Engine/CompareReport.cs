using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>成品对比报告：对比原盘 BDMV 与打包后的 BDMV，列出文件清单和播放列表的差异。</summary>
/// <remarks>
/// 全程只读，不修改任何文件；内部异常一律捕获并写进报告，不向调用方抛出。
/// 对比前会先把传入路径解析成 BDMV 本体（允许直接传盘根目录）。
/// 典型用法：var text = CompareReport.Run(srcBdmv, dstBdmv, s => Log(s));
/// </remarks>
public static class CompareReport
{
    /// <summary>每类差异最多列出的条数，其余只给数量。</summary>
    private const int MaxListPerKind = 40;

    /// <summary>对比两个 BDMV 目录，返回人类可读的差异报告文本。</summary>
    public static string Run(string srcBdmv, string dstBdmv, Action<string>? log = null)
    {
        var sb = new StringBuilder();

        // 日志回调是调用方代码，即使它抛异常也不能影响对比本身
        void L(string s)
        {
            try { log?.Invoke(s); } catch { }
        }

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var srcInput = srcBdmv ?? "";
            var dstInput = dstBdmv ?? "";

            // 传入的可能是盘根目录（BDMV 在下一级），统一解析到 BDMV 本体后再对比
            var srcRoot = NormalizeBdmv(srcInput);
            var dstRoot = NormalizeBdmv(dstInput);

            sb.AppendLine("===== 成品对比报告 =====");
            sb.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            AppendRootLine(sb, "原盘 BDMV", srcInput, srcRoot);
            AppendRootLine(sb, "打包 BDMV", dstInput, dstRoot);

            bool srcOk = Directory.Exists(srcRoot);
            bool dstOk = Directory.Exists(dstRoot);
            if (!srcOk) sb.AppendLine($"⚠ 原盘 BDMV 不存在或无法访问：{srcRoot}");
            if (!dstOk) sb.AppendLine($"⚠ 打包 BDMV 不存在或无法访问：{dstRoot}");

            var errors = new List<string>();
            var parseWarns = new List<string>();

            L("开始枚举 BDMV 文件…");
            var srcFiles = srcOk
                ? ListFiles(srcRoot, errors)
                : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var dstFiles = dstOk
                ? ListFiles(dstRoot, errors)
                : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            L($"文件枚举完成：原盘 {srcFiles.Count} 个，打包 {dstFiles.Count} 个");

            // ---------- 一、文件清单差异 ----------
            sb.AppendLine();
            sb.AppendLine("一、文件清单差异");
            sb.AppendLine($"原盘文件 {srcFiles.Count} 个（合计 {SizeText(SumSizes(srcFiles))}），"
                        + $"打包文件 {dstFiles.Count} 个（合计 {SizeText(SumSizes(dstFiles))}）");

            var onlySrc = SortedKeys(srcFiles.Keys.Where(k => !dstFiles.ContainsKey(k)));
            var onlyDst = SortedKeys(dstFiles.Keys.Where(k => !srcFiles.ContainsKey(k)));
            var sizeDiffs = SortedKeys(srcFiles.Keys.Where(k =>
                dstFiles.TryGetValue(k, out var dstSize) && dstSize != srcFiles[k]));

            AppendFileGroup(sb, "仅原盘有", onlySrc, p => SizeText(srcFiles[p]));
            AppendFileGroup(sb, "仅打包有", onlyDst, p => SizeText(dstFiles[p]));
            AppendFileGroup(sb, "大小不同", sizeDiffs,
                p => $"原 {SizeText(srcFiles[p])} → 打包 {SizeText(dstFiles[p])}"
                   + $"（差 {SignedBytes(dstFiles[p] - srcFiles[p])} 字节）");
            int fileDiffCount = onlySrc.Count + onlyDst.Count + sizeDiffs.Count;

            // ---------- 二、播放列表差异 ----------
            sb.AppendLine();
            sb.AppendLine("二、播放列表差异");

            L("对比播放列表…");
            var srcMpls = srcFiles.Keys.Where(IsMpls).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var dstMpls = dstFiles.Keys.Where(IsMpls).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var mplsOnlySrc = srcMpls.Where(p => !dstFiles.ContainsKey(p)).ToList();
            var mplsOnlyDst = dstMpls.Where(p => !srcFiles.ContainsKey(p)).ToList();
            var commonMpls = srcMpls.Where(p => dstFiles.ContainsKey(p)).ToList();

            sb.AppendLine($"播放列表：原盘 {srcMpls.Count} 个，打包 {dstMpls.Count} 个，共同 {commonMpls.Count} 个");
            AppendNameGroup(sb, "仅原盘有的播放列表", Names(mplsOnlySrc));
            AppendNameGroup(sb, "仅打包有的播放列表", Names(mplsOnlyDst));

            int added = 0, removed = 0, changed = 0, piChanged = 0;
            int compared = 0;
            var unchanged = new List<string>();

            foreach (var rel in commonMpls)
            {
                var srcPl = TryParsePlaylist(Path.Combine(srcRoot, rel), errors);
                var dstPl = TryParsePlaylist(Path.Combine(dstRoot, rel), errors);
                if (srcPl == null || dstPl == null) continue;
                compared++;

                var name = Path.GetFileName(rel);
                foreach (var w in srcPl.Warnings) parseWarns.Add($"{name}（原盘）：{w}");
                foreach (var w in dstPl.Warnings) parseWarns.Add($"{name}（打包）：{w}");

                var detail = new StringBuilder();
                int commonPi = Math.Min(srcPl.PlayItems.Count, dstPl.PlayItems.Count);
                if (srcPl.PlayItems.Count != dstPl.PlayItems.Count)
                    detail.AppendLine($"  播放项数量：原 {srcPl.PlayItems.Count} 个 → 打包 {dstPl.PlayItems.Count} 个");

                for (int pi = 0; pi < commonPi; pi++)
                {
                    var aPi = srcPl.PlayItems[pi];
                    var bPi = dstPl.PlayItems[pi];

                    var fields = new List<string>();
                    if (aPi.Clip != bPi.Clip) fields.Add($"片段 {aPi.Clip} → {bPi.Clip}");
                    if (aPi.Codec != bPi.Codec) fields.Add($"编码 {aPi.Codec} → {bPi.Codec}");
                    if (fields.Count > 0)
                    {
                        piChanged++;
                        detail.AppendLine($"  播放项变化：PI#{pi + 1} {string.Join("；", fields)}");
                    }

                    DiffPlayItem(pi + 1, aPi, bPi, detail, ref added, ref removed, ref changed);
                }

                // 多出来的播放项整体算删除 / 新增，流数一并计入汇总
                for (int pi = commonPi; pi < srcPl.PlayItems.Count; pi++)
                {
                    var p = srcPl.PlayItems[pi];
                    removed += p.Streams.Count;
                    detail.AppendLine($"  删除播放项：PI#{pi + 1} 片段 {p.Clip}（{p.Streams.Count} 条流）");
                    foreach (var s in p.Streams)
                        detail.AppendLine($"    删除流：PI#{pi + 1} {DescribeStream(s)}");
                }
                for (int pi = commonPi; pi < dstPl.PlayItems.Count; pi++)
                {
                    var p = dstPl.PlayItems[pi];
                    added += p.Streams.Count;
                    detail.AppendLine($"  新增播放项：PI#{pi + 1} 片段 {p.Clip}（{p.Streams.Count} 条流）");
                    foreach (var s in p.Streams)
                        detail.AppendLine($"    新增流：PI#{pi + 1} {DescribeStream(s)}");
                }

                if (detail.Length == 0)
                {
                    unchanged.Add(name);
                    continue;
                }

                sb.AppendLine($"{name}（播放项 {srcPl.PlayItems.Count} → {dstPl.PlayItems.Count}，"
                            + $"流 {CountStreams(srcPl)} → {CountStreams(dstPl)}）");
                sb.Append(detail);
            }

            if (commonMpls.Count == 0)
                sb.AppendLine("两边没有共同的播放列表，未做流对比。");
            else if (compared == 0)
                sb.AppendLine("共同播放列表都无法解析，未做流对比（见文末异常）。");
            else
            {
                if (unchanged.Count > 0)
                    sb.AppendLine($"流列表一致 {unchanged.Count} 个：{JoinNames(unchanged)}");
                if (compared < commonMpls.Count)
                    sb.AppendLine($"另有 {commonMpls.Count - compared} 个共同播放列表无法解析，未纳入流对比（见文末异常）。");
            }

            // ---------- 三、汇总 ----------
            sb.AppendLine();
            sb.AppendLine("三、汇总");
            sb.AppendLine($"文件差异：{fileDiffCount} 处"
                        + $"（仅原盘有 {onlySrc.Count}，仅打包有 {onlyDst.Count}，大小不同 {sizeDiffs.Count}）");
            sb.AppendLine($"播放列表：原盘 {srcMpls.Count} 个 / 打包 {dstMpls.Count} 个"
                        + $"（仅原盘有 {mplsOnlySrc.Count}，仅打包有 {mplsOnlyDst.Count}）");
            sb.AppendLine($"新增流：{added} 条；删除流：{removed} 条；属性变化：{changed} 条"
                        + (piChanged > 0 ? $"；播放项变化：{piChanged} 处" : ""));

            bool hasDiff = fileDiffCount > 0 || added > 0 || removed > 0 || changed > 0 || piChanged > 0;
            bool complete = srcOk && dstOk && errors.Count == 0 && compared == commonMpls.Count;
            string conclusion =
                hasDiff ? "存在差异"
                : !complete ? "存在差异（对比不完整，见文末异常）"
                : "结构一致";
            sb.AppendLine($"结论：{conclusion}");

            if (errors.Count > 0) AppendList(sb, "附：对比异常", errors);
            if (parseWarns.Count > 0) AppendList(sb, "附：播放列表解析提示", parseWarns);

            sb.AppendLine();
            sb.AppendLine($"用时 {sw.Elapsed.TotalSeconds:F1} 秒");
            L($"对比完成：文件差异 {fileDiffCount} 处，新增流 {added} 条，删除流 {removed} 条，"
            + $"属性变化 {changed} 条，结论：{conclusion}");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            // 兜底：任何未预料的异常都写进报告，绝不抛给调用方
            sb.AppendLine();
            sb.AppendLine("对比过程发生未预期异常：" + ex.Message);
            sb.AppendLine($"结论：存在差异（对比失败：{ex.GetType().Name}）");
            L("对比失败：" + ex.Message);
            return sb.ToString();
        }
    }

    // ---------- 路径与枚举 ----------

    /// <summary>把可能传入的盘根目录（BDMV 在下一级）解析成 BDMV 本体；解析不到就按原样对比。</summary>
    private static string NormalizeBdmv(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = Path.TrimEndingDirectorySeparator(path.Trim());
        try
        {
            if (Directory.Exists(trimmed) && Bdmv.Resolve(trimmed) is { } resolved)
                return resolved;
        }
        catch
        {
            // 解析失败就按原样对比，由报告体现路径问题
        }
        return trimmed;
    }

    /// <summary>报告头里的路径行；解析结果与给定路径不同时附上给定值。</summary>
    private static void AppendRootLine(StringBuilder sb, string label, string given, string resolved)
    {
        var input = Path.TrimEndingDirectorySeparator((given ?? "").Trim());
        sb.AppendLine(string.Equals(input, resolved, StringComparison.OrdinalIgnoreCase)
            ? $"{label}：{resolved}"
            : $"{label}：{resolved}（给定：{input}）");
    }

    /// <summary>递归枚举目录下所有文件（相对路径 → 字节数），单个目录出错时跳过并记录。</summary>
    private static Dictionary<string, long> ListFiles(string root, List<string> errors)
    {
        var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            string[] entries;
            try { entries = Directory.GetFiles(dir); }
            catch (Exception ex)
            {
                errors.Add($"无法枚举目录 {dir}：{ex.Message}");
                entries = Array.Empty<string>();
            }
            foreach (var f in entries)
            {
                try
                {
                    var rel = Path.GetRelativePath(root, f);
                    files[rel] = new FileInfo(f).Length;   // 用 long，m2ts 可能 80GB+
                }
                catch (Exception ex)
                {
                    errors.Add($"读取文件大小失败 {f}：{ex.Message}");
                }
            }

            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch (Exception ex)
            {
                errors.Add($"无法枚举子目录 {dir}：{ex.Message}");
                subs = Array.Empty<string>();
            }
            foreach (var d in subs)
            {
                try
                {
                    // 跳过联接点/符号链接，避免目录循环
                    if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                stack.Push(d);
            }
        }

        return files;
    }

    /// <summary>是否为播放列表文件（按扩展名过滤，不拼通配符，路径含方括号等字符也不受影响）。</summary>
    private static bool IsMpls(string rel) => rel.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase);

    private static List<string> SortedKeys(IEnumerable<string> keys)
        => keys.OrderBy(k => k, StringComparer.Ordinal).ToList();

    private static List<string> Names(IEnumerable<string> paths)
        => paths.Select(p => Path.GetFileName(p)).ToList();

    /// <summary>累加文件大小；项目盘子可能很大，全程 long。</summary>
    private static long SumSizes(Dictionary<string, long> files)
    {
        long total = 0;
        foreach (var size in files.Values) total += size;
        return total;
    }

    // ---------- 播放列表与流对比 ----------

    private static Playlist? TryParsePlaylist(string path, List<string> errors)
    {
        try { return MplsParser.Parse(path); }
        catch (Exception ex)
        {
            errors.Add($"{Path.GetFileName(path)} 解析失败：{ex.Message}");
            return null;
        }
    }

    private static int CountStreams(Playlist pl) => pl.PlayItems.Sum(p => p.Streams.Count);

    /// <summary>对比同一个播放项里的流：按 PID 分组，组内按出现顺序逐一配对。</summary>
    private static void DiffPlayItem(int piNo, PlayItem src, PlayItem dst, StringBuilder sb,
                                     ref int added, ref int removed, ref int changed)
    {
        var srcMap = GroupByPid(src.Streams);
        var dstMap = GroupByPid(dst.Streams);

        foreach (var pid in srcMap.Keys.Union(dstMap.Keys).OrderBy(p => p))
        {
            if (!srcMap.TryGetValue(pid, out var srcList)) srcList = new List<StreamEntry>();
            if (!dstMap.TryGetValue(pid, out var dstList)) dstList = new List<StreamEntry>();

            int common = Math.Min(srcList.Count, dstList.Count);

            // 配对上的按“属性变化”输出，多出来的分别是删除 / 新增
            for (int i = 0; i < common; i++)
            {
                var change = DescribeChanges(srcList[i], dstList[i]);
                if (change == null) continue;
                changed++;
                sb.AppendLine($"  属性变化：PI#{piNo} PID {dstList[i].PidText}：{change}");
            }
            for (int i = common; i < srcList.Count; i++)
            {
                removed++;
                sb.AppendLine($"  删除流：PI#{piNo} {DescribeStream(srcList[i])}");
            }
            for (int i = common; i < dstList.Count; i++)
            {
                added++;
                sb.AppendLine($"  新增流：PI#{piNo} {DescribeStream(dstList[i])}");
            }
        }
    }

    private static Dictionary<ushort, List<StreamEntry>> GroupByPid(IEnumerable<StreamEntry> streams)
    {
        var map = new Dictionary<ushort, List<StreamEntry>>();
        foreach (var s in streams)
        {
            if (!map.TryGetValue(s.Pid, out var list)) map[s.Pid] = list = new List<StreamEntry>();
            list.Add(s);
        }
        return map;
    }

    /// <summary>返回变化的字段描述（归属/编码/语言/规格）；完全一致返回 null。</summary>
    private static string? DescribeChanges(StreamEntry a, StreamEntry b)
    {
        var parts = new List<string>();
        if (a.Kind != b.Kind) parts.Add($"归属 {a.Kind} → {b.Kind}");
        if (a.Codec != b.Codec) parts.Add($"编码 {a.Codec} → {b.Codec}");
        if (LangCode(a.Language) != LangCode(b.Language))
            parts.Add($"语言 {LanguageText(a.Language)} → {LanguageText(b.Language)}");
        if (a.Attributes != b.Attributes)
            parts.Add($"规格 {Blank(a.Attributes)} → {Blank(b.Attributes)}");
        return parts.Count == 0 ? null : string.Join("；", parts);
    }

    private static string DescribeStream(StreamEntry s)
    {
        var text = $"PID {s.PidText}  归属 {s.Kind}  编码 {s.Codec}  语言 {LanguageText(s.Language)}";
        if (!string.IsNullOrWhiteSpace(s.Attributes)) text += $"  规格 {s.Attributes}";
        return text;
    }

    private static string LangCode(string code) => (code ?? "").Trim();

    private static string LanguageText(string code)
    {
        var trimmed = LangCode(code);
        if (trimmed.Length == 0) return "无";
        var name = StreamEntry.LanguageName(trimmed);
        return name.Length > 0 ? $"{trimmed}（{name}）" : trimmed;
    }

    private static string Blank(string text) => string.IsNullOrWhiteSpace(text) ? "无" : text;

    // ---------- 文本格式化 ----------

    /// <summary>字节数转可读文本（80GB+ 也按 GB 显示）。</summary>
    private static string SizeText(long bytes)
    {
        if (bytes < 0) return $"{bytes} 字节";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F2} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F2} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }

    /// <summary>带符号的字节差值，便于一眼看出是变大还是变小。</summary>
    private static string SignedBytes(long bytes) => bytes.ToString("+#,0;-#,0;0");

    /// <summary>输出一类文件差异；超过 MaxListPerKind 条时只列前若干条并给出剩余数量。</summary>
    private static void AppendFileGroup(StringBuilder sb, string title, IReadOnlyList<string> paths,
                                        Func<string, string> detail)
    {
        if (paths.Count == 0)
        {
            sb.AppendLine($"{title}：无");
            return;
        }

        sb.AppendLine($"{title} {paths.Count} 个：");
        int shown = Math.Min(paths.Count, MaxListPerKind);
        for (int i = 0; i < shown; i++)
            sb.AppendLine($"  {paths[i]}   {detail(paths[i])}");
        if (paths.Count > shown)
            sb.AppendLine($"  …… 其余 {paths.Count - shown} 条未列出");
    }

    /// <summary>输出一组名字（播放列表文件名），单行最多 MaxListPerKind 个。</summary>
    private static void AppendNameGroup(StringBuilder sb, string title, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
        {
            sb.AppendLine($"{title}：无");
            return;
        }
        sb.AppendLine($"{title} {names.Count} 个：{JoinNames(names)}");
    }

    private static string JoinNames(IReadOnlyList<string> names)
    {
        int shown = Math.Min(names.Count, MaxListPerKind);
        var text = string.Join("、", names.Take(shown));
        if (names.Count > shown) text += $"……（共 {names.Count} 个）";
        return text;
    }

    /// <summary>输出异常 / 提示列表，最多 MaxListPerKind 条。</summary>
    private static void AppendList(StringBuilder sb, string title, List<string> items)
    {
        sb.AppendLine();
        sb.AppendLine($"{title} {items.Count} 条：");
        int shown = Math.Min(items.Count, MaxListPerKind);
        for (int i = 0; i < shown; i++) sb.AppendLine("  ⚠ " + items[i]);
        if (items.Count > shown) sb.AppendLine($"  …… 其余 {items.Count - shown} 条未列出");
    }
}
