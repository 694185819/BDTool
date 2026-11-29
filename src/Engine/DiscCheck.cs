using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>单项检查的结论级别。</summary>
public enum CheckStatus
{
    Ok,
    Warning,
    Error,
    Skipped,
}

/// <summary>盘体检中的一项检查。</summary>
public sealed class CheckItem
{
    /// <summary>检查项名字（文件完整性 / EP_map / PMT / STN / 3D 交织 / BACKUP / ISO / 章节 …）。</summary>
    public string Category = "";

    public CheckStatus Status = CheckStatus.Ok;

    /// <summary>一行结论。</summary>
    public string Summary = "";

    /// <summary>明细（最多 <see cref="DiscCheckResult.MaxDetailLines"/> 行，超出截断并注明总数）。</summary>
    public List<string> Details = new();

    /// <summary>状态符号：✓ / ⚠ / ✗ / —。</summary>
    public string StatusText => Status switch
    {
        CheckStatus.Ok => "✓",
        CheckStatus.Warning => "⚠",
        CheckStatus.Error => "✗",
        _ => "—",
    };
}

/// <summary>盘体检结果：逐项结论 + 计数 + 可执行建议 + 一句话总判定。</summary>
public sealed class DiscCheckResult
{
    public List<CheckItem> Items = new();

    public int Errors, Warnings, Oks, Skipped;

    /// <summary>「建议先修 X 再刻盘」这类可执行建议（按出错类型生成、已去重）。</summary>
    public List<string> Recommendations = new();

    /// <summary>报告标题（盘名 + 盘型）。</summary>
    public string DiscTitle = "";

    public string BdmvPath = "";

    /// <summary>本次是否深度检查（--deep）。</summary>
    public bool Deep;

    /// <summary>总耗时（秒）。</summary>
    public double ElapsedSeconds;

    /// <summary>明细行上限（超出截断并注明总数）。</summary>
    public int MaxDetailLines = 20;

    /// <summary>一句话结论：有错误 → 不可刻盘；只有警告/全通过 → 可刻盘。</summary>
    public string Verdict => Errors > 0
        ? $"不可刻盘：{Errors} 项错误需先修复"
        : Warnings > 0
            ? $"可刻盘（{Warnings} 项警告，不影响播放）"
            : Skipped > 0
                ? $"可刻盘（{Oks} 项通过 / {Skipped} 项跳过）"
                : $"可刻盘（全部 {Oks} 项检查通过）";

    /// <summary>计数汇总行。</summary>
    public string CountLine =>
        $"结论：{Items.Count} 项检查，{Oks} 通过 / {Warnings} 警告 / {Errors} 错误 / {Skipped} 跳过";

    /// <summary>重新统计各状态项数（每次增删 Items 后调用）。</summary>
    internal void Recount()
    {
        Oks = Warnings = Errors = Skipped = 0;
        foreach (var it in Items)
        {
            switch (it.Status)
            {
                case CheckStatus.Ok: Oks++; break;
                case CheckStatus.Warning: Warnings++; break;
                case CheckStatus.Error: Errors++; break;
                default: Skipped++; break;
            }
        }
    }
}

/// <summary>盘体检选项。</summary>
public sealed class DiscCheckOptions
{
    /// <summary>深度检查（EP_map 全扫、SSIF 逐包交织校验）vs 快速（MLPS/CLPI 结构 + EP 抽样 + 文件长度）。</summary>
    public bool Deep = false;

    public bool IncludeEpMap = true;

    public bool IncludeSsif = true;

    public bool IncludeThd = true;

    /// <summary>每项明细最多保留多少行（超出截断并注明总数）。</summary>
    public int MaxDetailLines = 20;

    /// <summary>自检专用：在某一类检查执行前注入异常（验证单项失败不影响其它项）。</summary>
    internal Action<string>? FaultInject;
}

/// <summary>
/// 盘体检（<c>--check</c>）：一次运行汇总现有的各项检查，输出人类可读的结构化结论与可执行建议。
///
/// 复用既有引擎（不重写算法）：
///   · 文件完整性 / clip 长度 vs CLPI 声明 —— <see cref="InjectGuard.DeclaredPacketsFrom"/> / <see cref="InjectGuard.CountPackets"/>
///   · 盘型 —— <see cref="DiscDiagnosis"/>
///   · MPLS / CLPI 结构 —— <see cref="MplsParser"/> / <see cref="ClpiFile"/>
///   · STN vs PMT —— MPLS STN + <see cref="InjectGuard.Scan"/> 收集的 <see cref="PmtSection"/>（支持跨包）
///   · EP_map —— <see cref="EpScan.ReadClpiEntries"/> / <see cref="EpScan.Scan"/>（快速模式做随机抽样对拍）
///   · 3D 交织 —— <see cref="SsifCheck"/>（--deep 逐包；快速只做配对/记录数合理性）
///   · 扩展段（2.1 STN_table_SS / 2.2 SubPath / 3.5 静态元数据）—— <see cref="MplsExtensionData"/> / <see cref="StnTableSs"/>
///   · 章节 —— <see cref="PlaylistMarks"/> / <see cref="PlaylistTimeline"/>
///   · BACKUP 逐字节 —— <see cref="SsifCheck.CompareFiles"/>
///   · TrueHD —— <see cref="TrueHdVerify"/>（--deep）
///
/// 每个检查项独立 try/catch：单项失败记 Error，不影响其它项。
/// </summary>
public static class DiscCheck
{
    private const int PacketSize = 192;

    /// <summary>快速模式 PMT 预扫描的记录数上限（约 12.6 MB；PMT 一般出现在文件开头几百条记录内）。</summary>
    private const int FastPmtScanRecords = 65536;

    /// <summary>快速模式每个 clip 的 EP_map 抽样条数。</summary>
    private const int EpSampleCount = 16;

    /// <summary>EP_map PTS 量化窗口容差（规范 512 tick；留一点余量避免边界误报）。</summary>
    private const long PtsWindowTolerance = 1023;

    /// <summary>--deep 时 TrueHD 专项校验最多覆盖的轨数（每轨要读一遍整段 clip）。</summary>
    private const int ThdDeepMaxTracks = 4;

    // ================================================================ 入口

    /// <summary>
    /// 对一张盘跑体检。<paramref name="bdmvPath"/> 可以是盘根、BDMV 目录或 ISO 挂载目录；
    /// 内部用 <see cref="Bdmv.Resolve"/> 定位 BDMV。<paramref name="log"/> 可空（进度回调，异常不影响检查）。
    /// </summary>
    public static DiscCheckResult Run(string bdmvPath, DiscCheckOptions opt, Action<string>? log = null)
    {
        var sw = Stopwatch.StartNew();
        opt ??= new DiscCheckOptions();
        var result = new DiscCheckResult { MaxDetailLines = Math.Max(1, opt.MaxDetailLines), Deep = opt.Deep };

        var bdmvDir = SafeResolveBdmv(bdmvPath);
        if (bdmvDir == null)
        {
            var b0 = new Builder(result, "文件完整性");
            b0.Item.Status = CheckStatus.Error;
            b0.Item.Summary = "未找到 BDMV 目录（缺少 PLAYLIST 子目录）";
            b0.Add($"给定路径：{bdmvPath}");
            b0.Add("期望结构：<盘根>\\BDMV\\PLAYLIST 或直接给 BDMV 目录（ISO 请先挂载为盘符）");
            b0.Rec("先确认传入的是蓝光目录（含 BDMV\\PLAYLIST）；ISO 文件请先挂载后重试");
            b0.Complete();
            result.BdmvPath = bdmvPath;
            result.DiscTitle = "[" + SafeName(bdmvPath) + " 未知]";
            AddRecommendation(result, "不可刻盘：没有可检查的 BDMV 结构");
            result.Recount();
            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return result;
        }

        var ctx = new Ctx
        {
            Bdmv = bdmvDir,
            Root = Path.GetDirectoryName(bdmvDir.TrimEnd('\\', '/')) ?? bdmvDir,
            Opt = opt,
            Log = log,
        };
        try { BuildContext(ctx); }
        catch (Exception ex) { SafeLog(log, "[盘体检] 扫描目录/解析播放列表失败：" + ex.Message); }

        SafeLog(log, $"[盘体检] BDMV：{ctx.Bdmv}（{(opt.Deep ? "深度" : "快速")}模式）");

        RunItem(result, opt, log, "盘型", b => CheckDiscType(ctx, b));
        RunItem(result, opt, log, "文件完整性", b => CheckFiles(ctx, b));
        RunItem(result, opt, log, "结构一致性", b => CheckStructure(ctx, b));
        RunItem(result, opt, log, "EP_map", b => CheckEpMap(ctx, b));
        RunItem(result, opt, log, "PMT", b => CheckPmt(ctx, b));
        RunItem(result, opt, log, "3D 交织", b => Check3D(ctx, b));
        RunItem(result, opt, log, "扩展段", b => CheckExtensions(ctx, b));
        RunItem(result, opt, log, "章节", b => CheckChapters(ctx, b));
        RunItem(result, opt, log, "BACKUP", b => CheckBackup(ctx, b));
        RunItem(result, opt, log, "CERTIFICATE", b => CheckCertificate(ctx, b));
        RunItem(result, opt, log, "TrueHD", b => CheckTrueHd(ctx, b));
        // 12. 杜比视界：只有盘级/流内检测到 DV 迹象时才跑（HDR10/SDR 盘不新增空项，保持逐项清单稳定）；
        //     快速模式只读 3.5 标记 + 抽样 RPU，--deep 才整段全量扫描。
        if (DvCheck.LooksLikeDv(ctx.Playlists, out var dvWhy))
        {
            SafeLog(log, "[盘体检] 检测到 Dolby Vision 迹象：" + dvWhy);
            RunItem(result, opt, log, "杜比视界", b => CheckDolbyVision(ctx, b));
        }

        result.BdmvPath = ctx.Bdmv;
        result.DiscTitle = MakeTitle(ctx);
        result.Recount();

        // 最后一条建议：刻盘结论（和前面的"先修 X"并列，放在末尾最醒目）
        if (result.Errors > 0)
            AddRecommendation(result, $"先修复上面 {result.Errors} 项错误再刻盘；{result.Warnings} 项警告可在刻盘后处理");
        else if (result.Warnings > 0)
            AddRecommendation(result, $"可刻盘：{result.Warnings} 项警告不影响播放（修正后更标准）");
        else if (result.Skipped > 0)
            AddRecommendation(result, $"可刻盘：{result.Oks} 项通过、{result.Skipped} 项跳过（跳过项需 --deep 或对应开关）");
        else
            AddRecommendation(result, "可刻盘：全部检查通过");

        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        SafeLog(log, $"[盘体检] 完成：{result.CountLine}（用时 {result.ElapsedSeconds:F1}s）");
        return result;
    }

    /// <summary>把体检结果渲染成给人看的报告文本。</summary>
    public static string Format(DiscCheckResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("BDTool 盘体检 — " + (r.DiscTitle.Length > 0 ? r.DiscTitle : r.BdmvPath));
        sb.AppendLine(new string('═', 60));
        if (r.Items.Count == 0)
        {
            sb.AppendLine("（没有检查项）");
        }
        else
        {
            int catWidth = r.Items.Max(i => DisplayWidth(i.Category));
            foreach (var it in r.Items)
            {
                sb.Append('[').Append(it.StatusText).Append("] ");
                sb.Append(it.Category);
                sb.Append(new string(' ', Math.Max(2, catWidth - DisplayWidth(it.Category) + 2)));
                sb.AppendLine(it.Summary);
                foreach (var d in it.Details) sb.AppendLine("      " + d);
            }
        }
        sb.AppendLine(new string('─', 60));
        sb.AppendLine(r.CountLine);
        sb.AppendLine("判定：" + r.Verdict);
        sb.AppendLine("建议：");
        if (r.Recommendations.Count == 0) sb.AppendLine("  · （无）");
        foreach (var rec in r.Recommendations) sb.AppendLine("  · " + rec);
        sb.AppendLine($"模式：{(r.Deep ? "深度（--deep：EP_map 全扫 / SSIF 逐包 / TrueHD 逐帧）" : "快速（EP_map 抽样 / SSIF 配对+记录数；加 --deep 做全量）")}"
                      + $"    用时 {r.ElapsedSeconds:F1}s");
        sb.AppendLine("BDMV：" + r.BdmvPath);
        return sb.ToString();
    }

    // ================================================================ 检查项

    /// <summary>1. 盘型：<see cref="DiscDiagnosis"/> 判单片 / 肉酱 / 3D 盘。</summary>
    private static void CheckDiscType(Ctx c, Builder b)
    {
        var d = DiscDiagnosis.Run(c.Bdmv, c.Log);
        foreach (var line in d.Details) b.Add(line);

        if (d.Kind.Contains("3D", StringComparison.Ordinal))
        {
            int paired = CountPairedSsif(c);
            b.Set(CheckStatus.Ok,
                $"{d.Kind}（SSIF {c.SsifFiles.Count} 个，" +
                (paired == c.SsifFiles.Count ? "依赖视图已配对" : $"未配对 {c.SsifFiles.Count - paired} 个") + "）");
        }
        else if (d.Kind == "未知" || d.Kind.Length == 0)
        {
            b.Set(CheckStatus.Warning, d.Summary.Length > 0 ? d.Summary : "无法判定盘型");
            b.Rec("无法判定盘型：先检查 PLAYLIST 是否为空/损坏（--diag、--refs 查看明细）");
        }
        else
        {
            var main = c.MainPlaylist;
            b.Set(CheckStatus.Ok, main != null
                ? $"{d.Kind}（主播放列表 {main.Name}，{main.PlayItems.Count} 段）"
                : d.Kind);
        }
    }

    /// <summary>
    /// 2. 文件完整性：必需文件/目录、clip 数、每个 clip 实际包数 vs CLPI 声明（截断/替换检测）。
    /// </summary>
    private static void CheckFiles(Ctx c, Builder b)
    {
        int hardMissing = 0, softMissing = 0;
        void Need(string rel, bool dir, bool hard)
        {
            var p = Path.Combine(c.Bdmv, rel);
            bool ok = dir ? Directory.Exists(p) : File.Exists(p);
            if (ok) return;
            b.Add($"✗ 缺少 {(dir ? "目录" : "文件")} {rel}");
            if (hard) hardMissing++; else softMissing++;
        }

        Need("index.bdmv", false, true);
        Need("MovieObject.bdmv", false, true);
        Need("PLAYLIST", true, true);
        Need("CLIPINF", true, true);
        Need("STREAM", true, true);
        // BACKUP 缺失不影响播放（只失去损坏恢复），单独按警告处理（BACKUP 项会说明）
        Need("BACKUP", true, false);

        foreach (var name in new[] { "index.bdmv", "MovieObject.bdmv" })
        {
            var p = Path.Combine(c.Bdmv, name);
            if (!File.Exists(p)) continue;
            var len = new FileInfo(p).Length;
            if (len < 8) b.Add($"✗ {name} 只有 {len} 字节（内容不完整）");
        }
        if (Directory.Exists(Path.Combine(c.Bdmv, "PLAYLIST")) && c.PlaylistFiles.Count == 0)
        {
            b.Add("✗ PLAYLIST 目录下没有 .mpls 文件");
            hardMissing++;
        }
        if (Directory.Exists(Path.Combine(c.Bdmv, "STREAM")) && c.M2tsFiles.Count == 0)
        {
            b.Add("✗ STREAM 目录下没有 .m2ts 文件");
            hardMissing++;
        }

        // clip 实际包数 vs CLPI 声明（与 --verify 同一判据，容差 0）
        int checkedClips = 0, mismatched = 0;
        foreach (var kv in c.M2tsByClip.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!c.ClpiByClip.TryGetValue(kv.Key, out var clpi)) continue;   // 缺 CLPI 属配对问题（结构一致性项报）
            long declared;
            try { declared = InjectGuard.DeclaredPacketsFrom(File.ReadAllBytes(clpi)); }
            catch (Exception ex)
            {
                b.Add($"⚠ {kv.Key}.clpi 读不到声明包数：{ex.Message}");
                continue;
            }
            long actual = InjectGuard.CountPackets(kv.Value);
            checkedClips++;
            if (actual == declared) continue;
            mismatched++;
            double pct = declared > 0 ? actual * 100.0 / declared : 0;
            b.Add($"✗ {kv.Key}.m2ts 实际 {actual:N0} 包 / CLPI 声明 {declared:N0} 包（{pct:F1}%）");
        }

        long totalBytes = c.M2tsTotalBytes;
        b.Add($"{c.M2tsFiles.Count} 个 m2ts（{InjectGuard.SizeText(totalBytes)}）/ {c.ClpiFiles.Count} 个 clpi / {c.PlaylistFiles.Count} 个 mpls");
        if (c.SsifFiles.Count > 0) b.Add($"3D 叠层 SSIF {c.SsifFiles.Count} 个");

        if (hardMissing > 0)
        {
            b.Set(CheckStatus.Error, $"缺少 {hardMissing} 个必需文件/目录");
            b.Rec("补全 BDMV 必需文件/目录（index.bdmv、MovieObject.bdmv、PLAYLIST、CLIPINF、STREAM）后重新体检");
        }
        else if (mismatched > 0)
        {
            b.Set(CheckStatus.Error, $"{mismatched}/{checkedClips} 个 clip 长度与 CLPI 声明不一致（可能被截断或替换）");
            b.Rec("clip 长度与 CLPI 声明不一致：从源盘重新复制该 clip；若是注入/裁切后的成品，请用 --finish 重建 CLPI 后复查");
        }
        else if (softMissing > 0)
        {
            b.Set(CheckStatus.Warning, $"{checkedClips} 个 clip 长度全部一致；缺少 {softMissing} 个可选项（BACKUP）");
            b.Rec("缺少 BDMV\\BACKUP：播放不受影响，但失去主文件损坏后的恢复能力");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"{checkedClips} 个 clip，长度与 CLPI 声明全部一致");
        }
    }

    /// <summary>
    /// 3. 结构一致性：MPLS→clip→CLPI→m2ts 三方配对；STN 的 PID 是否都能在 PMT 里找到
    /// （这条能抓到"注入没生效"：STN 加了流但 PMT 没写，播放器看不到该轨）。
    /// </summary>
    private static void CheckStructure(Ctx c, Builder b)
    {
        int problems = 0, warnings = 0;

        foreach (var (file, err) in c.PlaylistErrors)
        {
            problems++;
            b.Add($"✗ {file} 解析失败：{err}");
        }

        // MPLS → clip（STREAM / CLIPINF）是否存在
        int piTotal = 0, missM2ts = 0, missClpi = 0;
        foreach (var pl in c.Playlists)
        {
            foreach (var pi in pl.PlayItems)
            {
                if (string.IsNullOrWhiteSpace(pi.Clip)) { warnings++; b.Add($"⚠ {pl.Name}：有 PlayItem 的 clip 名为空"); continue; }
                piTotal++;
                if (!c.M2tsByClip.ContainsKey(pi.Clip))
                {
                    missM2ts++;
                    if (missM2ts <= 6) b.Add($"✗ {pl.Name} 的 PI 引用 {pi.Clip}.m2ts，但 STREAM 里不存在");
                }
                if (!c.ClpiByClip.ContainsKey(pi.Clip))
                {
                    missClpi++;
                    if (missClpi <= 6) b.Add($"✗ {pl.Name} 的 PI 引用 {pi.Clip}.clpi，但 CLIPINF 里不存在");
                }
            }
        }
        if (missM2ts > 0 || missClpi > 0) problems += missM2ts + missClpi;

        // CLPI ↔ m2ts 配对
        var clpiOnly = c.ClpiByClip.Keys.Where(k => !c.M2tsByClip.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var m2tsOnly = c.M2tsByClip.Keys.Where(k => !c.ClpiByClip.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        if (clpiOnly.Count > 0)
        {
            warnings++;
            b.Add($"⚠ 有 CLPI 没有对应 m2ts：{string.Join("、", clpiOnly.Take(6).Select(x => x + ".clpi"))}{(clpiOnly.Count > 6 ? " …" : "")}");
        }
        if (m2tsOnly.Count > 0)
        {
            warnings++;
            b.Add($"⚠ 有 m2ts 没有对应 CLPI：{string.Join("、", m2tsOnly.Take(6).Select(x => x + ".m2ts"))}{(m2tsOnly.Count > 6 ? " …" : "")}");
        }

        // STN 声明的 PID 是否都能在 PMT 里找到（非菜单流缺失 = 真错误；IG 菜单只登记在 STN 是零售盘常见结构）
        int stnClips = 0, stnPids = 0, badStn = 0, menuStnOnlyClips = 0, pmtExtra = 0;
        foreach (var kv in c.StnByClip.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var clip = kv.Key;
            var streams = kv.Value;
            if (streams.Count == 0) continue;
            if (!c.M2tsByClip.ContainsKey(clip)) continue;         // 缺文件已在上面报过
            var pr = ScanPmt(c, clip);
            if (pr.Scan == null)
            {
                b.Add($"⚠ {clip}：读不到 PMT（{pr.Error}），跳过 STN 对照");
                continue;
            }
            if (pr.Scan.PmtSections.Count == 0)
            {
                b.Add($"⚠ {clip}：{(c.Opt.Deep ? "整片" : "前 12.6 MB")}未找到 PMT（PID 0x{pr.Pid:X4}），跳过 STN 对照");
                continue;
            }
            var pmtSection = pr.Scan.PmtSections[0].Section;
            var pmtPids = pmtSection.Pids.ToHashSet();
            // IG 菜单（PMT stream_type 0x91）在零售盘上有的写 PMT、有的只写 STN，STN→PMT 检查时跳过
            var pmtNonMenu = pmtSection.Entries.Where(e => e.StreamType != 0x91).Select(e => e.Pid).ToHashSet();
            stnClips++;
            stnPids += streams.Count;
            bool menuHere = false;
            foreach (var s in streams)
            {
                if (pmtPids.Contains(s.Pid)) continue;
                bool menu = s.Kind.Contains("菜单", StringComparison.Ordinal);
                if (menu) menuHere = true; else badStn++;
                b.Add($"{(menu ? "·" : "✗")} {clip}：STN 声明 {s.Kind} 0x{s.Pid:X4}（{s.Codec}），PMT 里没有"
                      + (menu ? "（IG 菜单只登记在 STN 是零售盘常见结构，仅提示）" : ""));
            }
            if (menuHere) menuStnOnlyClips++;
            foreach (var pid in pmtNonMenu.Where(p => streams.All(s => s.Pid != p)).OrderBy(p => p).Take(4))
            {
                pmtExtra++;
                b.Add($"⚠ {clip}：PMT 声明 0x{pid:X4}，STN 未登记");
            }
        }
        if (badStn > 0) problems += badStn;
        if (pmtExtra > 0) warnings++;
        if (badStn > 0)
            b.Rec("PMT 与 STN 不一致 → 用 --apply2 对受影响 clip 重新注入（PMT/STN 会同步重写）；只改了 MPLS 时请用 --finish 同步");
        else if (pmtExtra > 0)
            b.Rec("PMT 声明了 STN 未登记的流 → 用 --apply2 重新注入以同步 PMT / STN");

        b.Add($"配对：{c.Playlists.Count} 个 MPLS / {piTotal} 个 PlayItem；STN 覆盖 {stnClips} 个 clip（{stnPids} 条流）");

        if (problems > 0)
        {
            b.Set(CheckStatus.Error, $"{problems} 处引用/配对/STN-PMT 不一致");
            if (missM2ts + missClpi > 0)
                b.Rec("MPLS 引用的 clip 缺失：补齐 STREAM/CLIPINF 下的文件，或重做肉酱盘切分（--plan / --split / --injectclips）");
        }
        else if (warnings > 0)
        {
            var parts = new List<string>();
            if (clpiOnly.Count > 0) parts.Add($"{clpiOnly.Count} 个 CLPI 没有 m2ts");
            if (m2tsOnly.Count > 0) parts.Add($"{m2tsOnly.Count} 个 m2ts 没有 CLPI");
            if (pmtExtra > 0) parts.Add($"{pmtExtra} 条流只在 PMT 声明");
            b.Set(CheckStatus.Warning, $"三方配对完整；{string.Join("；", parts)}（见明细）");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"MPLS/CLPI/m2ts 三方配对完整；STN 的 {stnPids} 条流全部在 PMT 中"
                + (menuStnOnlyClips > 0 ? $"（{menuStnOnlyClips} 个 clip 的 IG 菜单流只登记在 STN，属正常结构）" : ""));
        }
    }

    /// <summary>
    /// 4. EP_map：快速模式对 CLPI 入口点做结构校验 + 随机抽样对拍（SPN 记录是否是视频包、PTS 是否落在
    /// 512 tick 量化窗口）；--deep 逐包扫描 m2ts 全量对拍。
    /// </summary>
    private static void CheckEpMap(Ctx c, Builder b)
    {
        if (!c.Opt.IncludeEpMap)
        {
            b.Set(CheckStatus.Skipped, "已关闭（IncludeEpMap=false）");
            return;
        }
        var clips = VideoClips(c);
        if (clips.Count == 0)
        {
            b.Set(CheckStatus.Skipped, "没有含视频流的 clip（无需检查 EP_map）");
            return;
        }
        if (c.Opt.Deep) CheckEpMapDeep(c, b, clips);
        else CheckEpMapFast(c, b, clips);
    }

    private static void CheckEpMapFast(Ctx c, Builder b, List<VideoClip> clips)
    {
        int totalEntries = 0, samples = 0, bad = 0, noEntries = 0;
        var sw = Stopwatch.StartNew();
        SafeLog(c.Log, $"[盘体检] EP_map 抽样校验：{clips.Count} 个 clip");

        foreach (var vc in clips)
        {
            List<(long Pts, long Spn)> entries;
            try { entries = EpScan.ReadClpiEntries(vc.Clpi); }
            catch (Exception ex)
            {
                bad++;
                b.Add($"✗ {vc.Clip}.clpi 的 EP_map 读取失败：{ex.Message}");
                continue;
            }
            totalEntries += entries.Count;
            if (entries.Count == 0)
            {
                noEntries++;
                b.Add($"⚠ {vc.Clip}.clpi 没有 EP_map 入口点（无法精确跳转/章节定位）");
                continue;
            }

            long packets = InjectGuard.CountPackets(vc.M2ts);
            for (int i = 0; i < entries.Count; i++)
            {
                var (pts, spn) = entries[i];
                if (spn < 0 || spn >= packets)
                {
                    bad++;
                    b.Add($"✗ {vc.Clip}：EP_map #{i} 的 SPN={spn:N0} 超出文件包数 {packets:N0}");
                    break;
                }
                if (i > 0 && (pts <= entries[i - 1].Pts || spn <= entries[i - 1].Spn))
                {
                    bad++;
                    b.Add($"✗ {vc.Clip}：EP_map 未按 PTS/SPN 升序（#{i}: PTS={pts} SPN={spn}）");
                    break;
                }
            }

            int n = Math.Min(EpSampleCount, entries.Count);
            for (int k = 0; k < n; k++)
            {
                int idx = n <= 1 ? 0 : (int)((long)k * (entries.Count - 1) / (n - 1));
                var (pts, spn) = entries[idx];
                samples++;
                var probe = ProbeRecord(vc.M2ts, spn, vc.Pid);
                if (!probe.Ok)
                {
                    bad++;
                    if (bad <= 8) b.Add($"✗ {vc.Clip}：EP_map #{idx} SPN={spn:N0} 处不是 0x{vc.Pid:X4} 视频包（{probe.Why}）");
                    continue;
                }
                if (probe.Pts < 0) continue;            // 该包没有 PES 头，本条不可判定
                long delta = probe.Pts - pts;
                if (delta < 0 || delta > PtsWindowTolerance)
                {
                    bad++;
                    if (bad <= 8) b.Add($"✗ {vc.Clip}：EP_map #{idx} PTS={pts:N0}，m2ts 实际 PES PTS={probe.Pts:N0}（差 {delta:+#,0;-#,0}）");
                }
            }
        }
        sw.Stop();

        if (bad > 0)
        {
            b.Set(CheckStatus.Error, $"{bad} 处 EP_map 与 m2ts 对不上");
            b.Rec("EP_map 与 m2ts 入口点不一致：用 --finish 重建该 clip 的 CLPI（EP_map 按 SPN 重算）后再刻盘");
        }
        else if (noEntries > 0)
        {
            b.Set(CheckStatus.Warning, $"{noEntries} 个 clip 没有 EP_map");
        }
        else
        {
            b.Set(CheckStatus.Ok,
                $"抽样 {samples:N0} 条 / 共 {totalEntries:N0} 条：全部落在 m2ts 的 512 tick 量化窗口内（{clips.Count} 个 clip）");
        }
        b.Add($"快速模式每个 clip 最多 {EpSampleCount} 条等距抽样；--deep 做逐包全量对拍");
        b.Add($"用时 {sw.Elapsed.TotalSeconds:F1}s");
    }

    private static void CheckEpMapDeep(Ctx c, Builder b, List<VideoClip> clips)
    {
        long totalEntries = 0, matched = 0, lost = 0, inWindow = 0, outWindow = 0, belowZero = 0;
        int badClips = 0, extras = 0, emptyClips = 0;
        var sw = Stopwatch.StartNew();
        SafeLog(c.Log, $"[盘体检] EP_map 全量对拍：{clips.Count} 个 clip（逐包扫描，可能较慢）");

        foreach (var vc in clips)
        {
            List<(long Pts, long Spn)> ep;
            try { ep = EpScan.ReadClpiEntries(vc.Clpi); }
            catch (Exception ex)
            {
                badClips++;
                b.Add($"✗ {vc.Clip}.clpi 的 EP_map 读取失败：{ex.Message}");
                continue;
            }
            List<EpScan.Entry> scan;
            try
            {
                SafeLog(c.Log, $"[盘体检] EP_map 扫描 {vc.Clip}.m2ts（{InjectGuard.SizeText(new FileInfo(vc.M2ts).Length)}）…");
                scan = EpScan.Scan(vc.M2ts, vc.Pid);
            }
            catch (Exception ex)
            {
                badClips++;
                b.Add($"✗ {vc.Clip}.m2ts 逐包扫描失败：{ex.Message}");
                continue;
            }

            totalEntries += ep.Count;
            var bySpn = new Dictionary<long, long>(scan.Count);
            foreach (var e in scan) bySpn[e.Spn] = e.Pts;
            var epSpns = new HashSet<long>();
            int clipMatched = 0, clipIn = 0, clipLost = 0;
            foreach (var (pts, spn) in ep)
            {
                epSpns.Add(spn);
                if (!bySpn.TryGetValue(spn, out var ourPts))
                {
                    lost++;
                    clipLost++;
                    continue;
                }
                matched++;
                clipMatched++;
                long d = ourPts - pts;
                if (d < 0) belowZero++;
                if (d >= 0 && d <= 511) { inWindow++; clipIn++; } else outWindow++;
            }
            int clipExtras = scan.Count(x => !epSpns.Contains(x.Spn));
            extras += clipExtras;
            if (ep.Count == 0) emptyClips++;
            b.Add($"{vc.Clip}：EP_map {ep.Count:N0} 条 / 扫描入口点 {scan.Count:N0} 条；SPN 一致 {clipMatched:N0}"
                  + $"、PTS 窗口 {clipIn:N0}、未登记入口点 {clipExtras:N0}"
                  + (clipLost > 0 ? $"、✗ 找不到 {clipLost:N0} 条" : ""));
        }
        sw.Stop();

        bool bad = badClips > 0 || lost > 0;
        if (bad)
        {
            b.Set(CheckStatus.Error, $"EP_map 与 m2ts 入口点不一致：{lost:N0} 条 EP_map 条目在逐包扫描里找不到");
            b.Rec("EP_map 与 m2ts 入口点不一致：用 --finish 重建该 clip 的 CLPI（EP_map 按 SPN 重算）后再刻盘");
        }
        else if (outWindow > 0 || belowZero > 0)
        {
            b.Set(CheckStatus.Warning, $"{outWindow + belowZero:N0} 条 EP_map 的 PTS 超出 512 tick 量化窗口");
        }
        else if (emptyClips > 0)
        {
            b.Set(CheckStatus.Warning, $"{emptyClips} 个 clip 没有 EP_map");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"{totalEntries:N0} 条全部落在 512 tick 量化窗口内（SPN 逐条一致）");
        }
        b.Add($"逐包扫描 {clips.Count} 个 clip：入口点合计 {totalEntries + extras:N0} 条"
              + (extras > 0 ? $"（其中 {extras:N0} 条 EP_map 未登记，属正常：EP_map 是作者选择的入口点集合）" : ""));
        b.Add($"用时 {sw.Elapsed.TotalSeconds:F1}s");
    }

    /// <summary>5. PMT：解析是否成功（跨包）、CRC、--deep 时整片一致性、PMT 流数 vs STN 流数。</summary>
    private static void CheckPmt(Ctx c, Builder b)
    {
        var clips = c.StnByClip.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        if (clips.Count == 0) clips = c.M2tsByClip.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        if (clips.Count == 0)
        {
            b.Set(CheckStatus.Skipped, "没有 clip（无需检查 PMT）");
            return;
        }

        int parsed = 0, crossPacket = 0, noPmt = 0, fastMiss = 0, crcBad = 0, midChange = 0, stnMismatch = 0, errors = 0;
        int maxStreams = 0;
        string maxStreamsClip = "";
        var sw = Stopwatch.StartNew();
        foreach (var clip in clips)
        {
            if (!c.M2tsByClip.TryGetValue(clip, out var m2tsPath)) continue;
            var pr = ScanPmt(c, clip);
            if (pr.Scan == null)
            {
                errors++;
                b.Add($"✗ {clip}：PMT 扫描失败（{pr.Error}）");
                continue;
            }
            foreach (var e in pr.Scan.PmtErrors.Take(3))
            {
                errors++;
                b.Add($"✗ {clip}：{e}");
            }
            // 末尾 PMT section 被 clip 边界截断：正常结构（播放器沿用之前的完整 PMT），只提示不判错
            if (pr.Scan.PmtTrailingPartial != null)
                b.Add($"· {clip}：{pr.Scan.PmtTrailingPartial} —— 正常 clip 截断，沿用之前的完整 PMT");
            var secs = pr.Scan.PmtSections;
            if (secs.Count == 0)
            {
                if (c.Opt.Deep)
                {
                    noPmt++;
                    b.Add($"✗ {clip}：整片未找到 PMT（PID 0x{pr.Pid:X4}，{InjectGuard.SizeText(new FileInfo(m2tsPath).Length)}）");
                }
                else
                {
                    fastMiss++;
                    b.Add($"⚠ {clip}：前 {FastPmtScanRecords:N0} 条记录未找到 PMT（--deep 全量复查）");
                }
                continue;
            }
            parsed++;
            var first = secs[0].Section;
            if (!first.CrcOk) { crcBad++; b.Add($"⚠ {clip}：PMT CRC 校验失败"); }
            if (first.TsPacketCount > 1) crossPacket++;
            if (first.Entries.Count > maxStreams) { maxStreams = first.Entries.Count; maxStreamsClip = clip; }
            if (c.Opt.Deep)
            {
                var pidSet = first.Pids.OrderBy(x => x).ToArray();
                foreach (var occ in secs)
                {
                    if (occ.Section.Pids.OrderBy(x => x).SequenceEqual(pidSet)) continue;
                    midChange++;
                    b.Add($"✗ {clip}：PMT 内容在记录 {occ.FirstRecord:N0} 处变化（PID 集合与首个 section 不同）");
                    break;
                }
            }
            if (c.StnByClip.TryGetValue(clip, out var stn) && stn.Count > 0)
            {
                // IG 菜单流的登记方式在零售盘上不统一（有的只写 STN、有的只写 PMT），比较时两边都排除：
                // PMT 侧按 stream_type 0x91（HDMV IG）剔除，STN 侧按“菜单”类别剔除。
                var pmtPids = first.Entries.Where(e => e.StreamType != 0x91).Select(e => e.Pid).ToHashSet();
                var stnPids = stn.Where(s => !s.Kind.Contains("菜单", StringComparison.Ordinal))
                                 .Select(s => s.Pid).ToHashSet();
                if (!pmtPids.SetEquals(stnPids))
                {
                    stnMismatch++;
                    if (stnMismatch <= 4)
                    {
                        var pmtOnly = pmtPids.Except(stnPids).OrderBy(p => p).Select(p => $"0x{p:X4}").ToList();
                        var stnOnly = stnPids.Except(pmtPids).OrderBy(p => p).Select(p => $"0x{p:X4}").ToList();
                        b.Add($"⚠ {clip}：PMT 独有 [{string.Join(",", pmtOnly)}] / STN 独有 [{string.Join(",", stnOnly)}]");
                    }
                }
            }
        }
        sw.Stop();

        b.Add($"共扫描 {clips.Count} 个 clip 的 PMT（{(c.Opt.Deep ? "整片全量" : $"每个 clip 前 {FastPmtScanRecords:N0} 条记录")}），"
              + $"解析成功 {parsed} 个、跨包 {crossPacket} 个");
        if (maxStreamsClip.Length > 0) b.Add($"声明流数最多：{maxStreams} 条（{maxStreamsClip}）");
        b.Add($"用时 {sw.Elapsed.TotalSeconds:F1}s");

        if (parsed == 0 && errors == 0 && noPmt == 0 && fastMiss == 0)
        {
            b.Set(CheckStatus.Skipped, "没有可检查 PMT 的 clip（缺 m2ts 或 STN）");
            return;
        }

        bool hard = errors > 0 || noPmt > 0 || midChange > 0;
        if (hard)
        {
            b.Set(CheckStatus.Error, $"{errors + noPmt + midChange} 个 clip 的 PMT 有问题");
            b.Rec("PMT 解析失败/内容中途变化：该 clip 可能被截断或 PMT 被破坏，请重新注入或从源盘重取");
        }
        else if (crcBad > 0 || fastMiss > 0 || stnMismatch > 0)
        {
            var parts = new List<string>();
            if (crcBad > 0) parts.Add($"CRC 失败 {crcBad} 个");
            if (fastMiss > 0) parts.Add($"快速模式未找到 {fastMiss} 个");
            if (stnMismatch > 0) parts.Add($"与 STN 流集合不一致 {stnMismatch} 个");
            b.Set(CheckStatus.Warning, $"解析成功 {parsed} 个；{string.Join("；", parts)}");
        }
        else
        {
            b.Set(CheckStatus.Ok,
                $"解析成功（{parsed} 个 clip{(crossPacket > 0 ? $"，跨包 {crossPacket} 个" : "")}），声明流数与 STN 一致");
        }
    }

    /// <summary>6. 3D 交织：有 SSIF 时校验（--deep 用 <see cref="SsifCheck"/> 逐包；快速只做配对/记录数合理性）。</summary>
    private static void Check3D(Ctx c, Builder b)
    {
        if (!c.Opt.IncludeSsif)
        {
            b.Set(CheckStatus.Skipped, "已关闭（IncludeSsif=false）");
            return;
        }
        if (c.SsifFiles.Count == 0)
        {
            b.Set(CheckStatus.Ok, "未检测到 SSIF（2D 盘，无需检查）");
            return;
        }

        int paired = 0, unpaired = 0, truncated = 0, oddRatio = 0;
        foreach (var ssif in c.SsifFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(ssif);
            var baseM2ts = Path.Combine(c.Bdmv, "STREAM", name + ".m2ts");
            if (!File.Exists(baseM2ts))
            {
                unpaired++;
                b.Add($"✗ {name}.ssif 没有对应的 base m2ts");
                continue;
            }
            paired++;
            long ssifRecords = new FileInfo(ssif).Length / PacketSize;
            long baseRecords = new FileInfo(baseM2ts).Length / PacketSize;
            if (ssifRecords < baseRecords)
            {
                truncated++;
                b.Add($"✗ {name}.ssif 记录 {ssifRecords:N0} 少于 base m2ts {baseRecords:N0}（SSIF 至少包含 base 视图）");
            }
            else if (baseRecords > 0 && ssifRecords > baseRecords * 3)
            {
                oddRatio++;
                b.Add($"⚠ {name}.ssif 记录 {ssifRecords:N0} 是 base m2ts {baseRecords:N0} 的 {ssifRecords / (double)baseRecords:F1} 倍（异常偏多）");
            }
            else
            {
                b.Add($"{name}.ssif：{ssifRecords:N0} 记录 / base m2ts {baseRecords:N0} 记录（约 {ssifRecords / (double)Math.Max(1, baseRecords):F2} 倍）");
            }
        }

        if (!c.Opt.Deep)
        {
            bool hard = unpaired > 0 || truncated > 0;
            b.Set(hard ? CheckStatus.Error : CheckStatus.Ok,
                $"{c.SsifFiles.Count} 个 SSIF：{(hard ? $"配对/长度异常（未配对 {unpaired}、截断 {truncated}）" : "配对完整、记录数结构合理")}"
                + "（逐包交织校验需 --deep）");
            if (hard) b.Rec("SSIF 不完整：用 --ssifrebuild（或 --inject3d）以原 dependent 视图重新交织后再刻盘");
            return;
        }

        int okSsif = 0, badSsif = 0, overLimit = 0;
        long mainLimit = SsifCheck.MainInterleaveBlocksize / PacketSize;
        long subLimit = SsifCheck.SubInterleaveBlocksize / PacketSize;
        var sw = Stopwatch.StartNew();
        SafeLog(c.Log, $"[盘体检] SSIF 逐包校验：{c.SsifFiles.Count} 个（全量，可能较慢）");
        foreach (var ssif in c.SsifFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(ssif);
            var baseM2ts = Path.Combine(c.Bdmv, "STREAM", name + ".m2ts");
            if (!File.Exists(baseM2ts)) continue;
            SsifCheck.Result r;
            try
            {
                SafeLog(c.Log, $"[盘体检] SSIF 校验 {Path.GetFileName(ssif)}…");
                r = SsifCheck.Run(ssif, baseM2ts);
            }
            catch (Exception ex)
            {
                badSsif++;
                b.Add($"✗ {name}.ssif 校验异常：{ex.Message}");
                continue;
            }
            if (r.Ok) okSsif++; else { badSsif++; b.Add($"✗ {name}.ssif 结构校验未通过（明细见 --ssifcheck）"); }
            bool baseOver = r.BaseBlockMaxPackets > mainLimit;
            bool depOver = r.DepBlockMaxPackets > subLimit;
            if (baseOver || depOver) overLimit++;
            b.Add($"{name}.ssif：base {r.BaseBlockCount:N0} / dep {r.DepBlockCount:N0} 块，交替 {(r.AlternationOk ? "正常" : "异常")}，"
                  + $"ATS {(r.AtsPlausible ? "正常" : "异常")}，块上限 base {r.BaseBlockMaxPackets:N0}/{mainLimit:N0}、dep {r.DepBlockMaxPackets:N0}/{subLimit:N0}"
                  + (baseOver || depOver ? "（超出 tsMuxer 参考值，可播但非标准）" : ""));
        }
        sw.Stop();
        b.Add($"用时 {sw.Elapsed.TotalSeconds:F1}s");

        if (badSsif > 0 || truncated > 0 || unpaired > 0)
        {
            b.Set(CheckStatus.Error, $"{badSsif + truncated + unpaired} 个 SSIF 结构异常");
            b.Rec("SSIF 3D 交织异常：用 --ssifrebuild（或 --inject3d）以原 dependent 视图重新交织后再刻盘");
        }
        else if (overLimit > 0)
        {
            b.Set(CheckStatus.Warning, $"{overLimit} 个 SSIF 有 dependent/base 块超过参考长度上限（可播，非标准）");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"{okSsif} 个 SSIF：base/dependent 交织合法、ATS 正常、块大小在参考上限内");
        }
    }

    /// <summary>7. 扩展段：MPLS 有 2.1 / 2.2 / 3.5 时列出并校验。</summary>
    private static void CheckExtensions(Ctx c, Builder b)
    {
        int withExt = 0, blocks = 0, nonContiguous = 0, stnSsBad = 0, subPathBad = 0, parseFail = 0;
        int hasStnSs = 0, hasSubPath = 0, hasStatic = 0, hasPip = 0;
        foreach (var mpls in c.PlaylistFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(mpls);
            try
            {
                var bytes = File.ReadAllBytes(mpls);
                var ext = MplsExtensionData.Parse(bytes);       // null = 没有扩展段
                if (ext == null) continue;
                withExt++;
                blocks += ext.Blocks.Count;
                bool contiguous = ext.TryValidateContiguous(out var why);
                if (!contiguous) nonContiguous++;
                foreach (var blk in ext.Blocks)
                {
                    switch (blk.Id)
                    {
                        case 0x00020001: hasStnSs++; break;
                        case 0x00020002: hasSubPath++; break;
                        case 0x00030005: hasStatic++; break;
                        case 0x00010001: hasPip++; break;
                    }
                }
                b.Add($"{name}：扩展段 {ext.Blocks.Count} 块（{string.Join(" + ", ext.Blocks.Select(x => x.IdText))}），"
                      + (contiguous ? "连续布局" : "非连续布局 — " + why));

                // 2.1 STN_table_SS
                var ss = ext.Find(2, 1);
                if (ss != null)
                {
                    var data = ext.BlockBytes(bytes, ss);
                    int[][]? piCounts = null;
                    try { piCounts = MplsExtensionData.ParsePlayItems(bytes).Select(p => p.Counts).ToArray(); }
                    catch { /* 基础 PlayItem 解析失败时按不可解析处理 */ }
                    if (piCounts == null)
                    {
                        stnSsBad++;
                        b.Add("  ⚠ 2.1 STN_table_SS 结构无法解析：基础 PlayItem 解析失败");
                    }
                    else if (StnTableSs.TryParseBlock(data, piCounts, out var tables, out var why2))
                    {
                        b.Add($"  2.1 STN_table_SS：按 {tables.Count} 个 PlayItem 解析成功");
                    }
                    else
                    {
                        stnSsBad++;
                        b.Add($"  ⚠ 2.1 STN_table_SS 结构无法解析：{why2 ?? "未知原因"}");
                    }
                }
                // 2.2 SubPath entries extension
                var sp = ext.Find(2, 2);
                if (sp != null)
                {
                    if (ValidateSubPathBlock(ext.BlockBytes(bytes, sp), out var why3))
                        b.Add("  2.2 SubPath 结构正常");
                    else
                    {
                        subPathBad++;
                        b.Add($"  ⚠ 2.2 SubPath 结构异常：{why3}");
                    }
                }
                // 3.5 UHD 静态元数据
                var sm = ext.Find(3, 5);
                if (sm != null)
                {
                    var data = ext.BlockBytes(bytes, sm);
                    if (data.Length >= 8)
                        b.Add($"  3.5 静态元数据（HDR）：length={BE32(data, 0)}，条目 {data[4]} 个");
                    else
                        b.Add($"  ⚠ 3.5 静态元数据块只有 {data.Length} 字节");
                }
            }
            catch (Exception ex)
            {
                parseFail++;
                b.Add($"✗ {name} 扩展段解析失败：{ex.Message}");
            }
        }

        if (parseFail > 0)
        {
            b.Set(CheckStatus.Error, $"{parseFail} 个 MPLS 的扩展段结构非法");
            b.Rec("MPLS 扩展段结构非法：用 --mplsx 查看明细；3D 盘确认扩展段未被破坏（必要时从源盘重取 MPLS）");
        }
        else if (withExt == 0)
        {
            b.Set(CheckStatus.Ok, $"{c.PlaylistFiles.Count} 个 MPLS 均无扩展段（2D 基础结构）");
        }
        else if (nonContiguous > 0 || stnSsBad > 0 || subPathBad > 0)
        {
            b.Set(CheckStatus.Warning,
                $"{withExt} 个扩展播放列表；非连续布局 {nonContiguous} 个、2.1 解析失败 {stnSsBad} 个、2.2 异常 {subPathBad} 个");
        }
        else
        {
            var kinds = new List<string>();
            if (hasStnSs > 0) kinds.Add($"2.1 STN_table_SS ×{hasStnSs}");
            if (hasSubPath > 0) kinds.Add($"2.2 SubPath ×{hasSubPath}");
            if (hasStatic > 0) kinds.Add($"3.5 HDR 静态元数据 ×{hasStatic}");
            if (hasPip > 0) kinds.Add($"1.1 PiP 元数据 ×{hasPip}");
            b.Set(CheckStatus.Ok,
                $"扩展段结构正常（{withExt} 个扩展播放列表：{string.Join(" / ", kinds)}）");
        }
    }

    /// <summary>8. 章节：mark 数量、是否升序、是否落在播放列表时长内。</summary>
    private static void CheckChapters(Ctx c, Builder b)
    {
        if (c.MainPlaylist == null)
        {
            b.Set(CheckStatus.Skipped, "没有含视频流的播放列表（无法检查章节）");
            return;
        }
        var targets = new List<Playlist> { c.MainPlaylist };
        if (c.Opt.Deep)
            foreach (var pl in c.Playlists)
                if (!ReferenceEquals(pl, c.MainPlaylist)) targets.Add(pl);

        int totalChapters = 0, orderBad = 0, rangeBad = 0, mainBad = 0, parseFail = 0, noChapterMain = 0, warnings = 0;
        foreach (var pl in targets)
        {
            bool isMain = ReferenceEquals(pl, c.MainPlaylist);
            MarkSection sec;
            PlaylistTimeline timeline;
            try { sec = PlaylistMarks.ReadSection(pl.FullPath); }
            catch (Exception ex)
            {
                // PlaylistMarks 只支持 mark_type 0/1；零售盘存在 mark_type=2 的探测播放列表（K: 实测 00002/00003），
                // 不能按"盘坏"处理——记警告，明确说明无法校验的原因。
                parseFail++;
                b.Add($"⚠ {pl.Name} 章节段无法按现有解析器解析：{ex.Message}");
                continue;
            }
            try { timeline = PlaylistTimeline.Build(pl.FullPath); }
            catch (Exception ex)
            {
                parseFail++;
                b.Add($"⚠ {pl.Name} 播放列表时间轴构建失败：{ex.Message}");
                continue;
            }

            foreach (var w in sec.Warnings)
            {
                warnings++;
                b.Add($"⚠ {pl.Name}：{w}");
            }
            var chapters = sec.Marks.Where(m => m.Type == 1).ToList();
            totalChapters += chapters.Count;
            if (chapters.Count == 0)
            {
                if (isMain)
                {
                    noChapterMain++;
                    b.Add($"⚠ {pl.Name}：没有章节点（mark 段 {sec.Count} 项）");
                }
                continue;
            }

            long last = -1;
            int badHere = 0, outHere = 0;
            foreach (var m in chapters)
            {
                var pt = PlaylistMarks.ToPlaylistTicks(timeline, m.PlayItemId, m.TimeTicks);
                if (pt == null)
                {
                    outHere++;
                    if (outHere <= 3)
                        b.Add($"{(isMain ? "✗" : "⚠")} {pl.Name}：章节点 PI#{m.PlayItemId + 1} 时间 {PlaylistMarks.FormatTime(m.TimeTicks)} 不在该 PI 的 [in,out] 内");
                    continue;
                }
                long t = pt.Value;
                if (t >= timeline.TotalTicks)
                {
                    outHere++;
                    if (outHere <= 3)
                        b.Add($"{(isMain ? "✗" : "⚠")} {pl.Name}：章节点 {PlaylistMarks.FormatTime(t)} 超出播放列表总长 {PlaylistMarks.FormatTime(timeline.TotalTicks)}");
                }
                if (last >= 0 && t <= last)
                {
                    badHere++;
                    if (badHere <= 3)
                        b.Add($"{(isMain ? "✗" : "⚠")} {pl.Name}：章节点未升序（{PlaylistMarks.FormatTime(last)} → {PlaylistMarks.FormatTime(t)}）");
                }
                last = t;
            }
            orderBad += badHere;
            rangeBad += outHere;
            if (isMain) mainBad += badHere + outHere;
            b.Add($"{pl.Name}：{chapters.Count} 章（共 {sec.Count} 个 mark），总长 {PlaylistMarks.FormatTime(timeline.TotalTicks)}"
                  + (badHere + outHere > 0 ? $"；异常 {badHere + outHere} 处" : ""));
        }

        if (mainBad > 0)
        {
            b.Set(CheckStatus.Error, $"主播放列表章节标记异常：未升序/越界 {mainBad} 处");
            b.Rec("章节标记异常：用 --marks 查看，用 --marks-set / --autochapters-apply 重写 PlayListMark 后再刻盘");
        }
        else if (noChapterMain > 0 || warnings > 0 || parseFail > 0 || orderBad + rangeBad > 0)
        {
            var parts = new List<string>();
            if (noChapterMain > 0) parts.Add("主播放列表没有章节标记");
            if (parseFail > 0) parts.Add($"{parseFail} 个播放列表的 mark 段超出解析器支持范围（mark_type≠0/1）");
            if (orderBad + rangeBad > 0) parts.Add($"非主播放列表有 {orderBad + rangeBad} 处标记异常");
            if (warnings > 0) parts.Add($"{warnings} 条保留字段提示");
            b.Set(CheckStatus.Warning, $"{totalChapters} 个章节点（主播放列表正常）；{string.Join("；", parts)}");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"{totalChapters} 个，升序，均落在时长内"
                + (c.Opt.Deep ? $"（{targets.Count} 个播放列表）" : ""));
        }
    }

    /// <summary>9. BACKUP：BDMV/BACKUP 与主文件逐字节比较。</summary>
    private static void CheckBackup(Ctx c, Builder b)
    {
        var backup = Path.Combine(c.Bdmv, "BACKUP");
        if (!Directory.Exists(backup))
        {
            b.Set(CheckStatus.Skipped, "没有 BACKUP 目录（主文件仍在，播放不受影响）");
            b.Rec("缺少 BACKUP：建议从主文件复制一份到 BDMV\\BACKUP（主文件损坏时可恢复）");
            return;
        }

        var bakFiles = SafeGetFiles(backup, "*", SearchOption.AllDirectories, c.Log);
        int compared = 0, mismatch = 0, onlyBackup = 0;
        foreach (var f in bakFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(backup, f);
            var main = Path.Combine(c.Bdmv, rel);
            if (!File.Exists(main))
            {
                onlyBackup++;
                if (onlyBackup <= 6) b.Add($"⚠ BACKUP 有主目录没有的文件：{rel}");
                continue;
            }
            compared++;
            bool same;
            string hashA, hashB;
            long firstDiff;
            try { (same, hashA, hashB, firstDiff) = SsifCheck.CompareFiles(main, f); }
            catch (Exception ex)
            {
                mismatch++;
                if (mismatch <= 8) b.Add($"✗ {rel} 比对失败：{ex.Message}");
                continue;
            }
            if (same) continue;
            mismatch++;
            if (mismatch <= 8)
                b.Add($"✗ {rel} 与主文件不一致（{new FileInfo(main).Length:N0} / {new FileInfo(f).Length:N0} 字节，"
                      + $"首个差异 offset {firstDiff:N0}，SHA256 {hashA[..8]}… / {hashB[..8]}…）");
        }

        // 主文件在 BACKUP 里是否也有副本（index/MovieObject/MPLS/CLPI/BDJO）
        int missingInBackup = 0;
        var expect = new List<string> { "index.bdmv", "MovieObject.bdmv" };
        expect.AddRange(c.PlaylistFiles.Select(f => Path.Combine("PLAYLIST", Path.GetFileName(f))));
        expect.AddRange(c.ClpiFiles.Select(f => Path.Combine("CLIPINF", Path.GetFileName(f))));
        foreach (var bdjo in SafeGetFiles(Path.Combine(c.Bdmv, "BDJO"), "*.bdjo", SearchOption.TopDirectoryOnly, c.Log))
            expect.Add(Path.Combine("BDJO", Path.GetFileName(bdjo)));
        foreach (var rel in expect)
        {
            if (!File.Exists(Path.Combine(c.Bdmv, rel))) continue;
            if (File.Exists(Path.Combine(backup, rel))) continue;
            missingInBackup++;
            if (missingInBackup <= 6) b.Add($"⚠ 主文件 {rel} 在 BACKUP 里没有副本");
        }

        b.Add($"比对 {compared} 个文件（逐字节 + SHA256）");
        if (mismatch > 0)
        {
            b.Set(CheckStatus.Warning, $"{mismatch} 个文件与主文件不一致（不影响播放，但失去损坏恢复能力）");
            b.Rec("BACKUP 与主文件不一致 → 重新把主文件复制到 BDMV\\BACKUP（否则主文件损坏时无法恢复）");
        }
        else if (onlyBackup > 0 || missingInBackup > 0)
        {
            b.Set(CheckStatus.Warning, $"内容一致；{onlyBackup} 个多余文件、{missingInBackup} 个主文件缺副本");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"与主文件逐字节一致（{compared} 个文件）");
        }
    }

    /// <summary>10. CERTIFICATE：盘根证书目录是否存在 / 内容形态。</summary>
    private static void CheckCertificate(Ctx c, Builder b)
    {
        var cert = Path.Combine(c.Root, "CERTIFICATE");
        var bdmvCert = Path.Combine(c.Bdmv, "CERTIFICATE");
        string path = Directory.Exists(cert) ? cert : Directory.Exists(bdmvCert) ? bdmvCert : "";
        if (path.Length == 0)
        {
            b.Set(CheckStatus.Warning, "盘根缺少 CERTIFICATE（部分播放器/刻录工具会拒绝识别）");
            b.Add("--iso 封装时会自动补建 CERTIFICATE\\BACKUP");
            b.Rec("盘根缺少 CERTIFICATE → 新建 CERTIFICATE\\BACKUP 占位（--iso 封装会自动补建），否则部分播放器可能拒绝识别");
            return;
        }

        var files = SafeGetFiles(path, "*", SearchOption.AllDirectories, c.Log);
        bool hasId = File.Exists(Path.Combine(path, "id.bdmv"));
        bool hasCrt = File.Exists(Path.Combine(path, "app.discroot.crt"));
        bool hasBackup = Directory.Exists(Path.Combine(path, "BACKUP")) || File.Exists(Path.Combine(path, "BACKUP"));
        b.Add($"路径：{path}（{files.Count} 个文件）");
        if (hasId || hasCrt)
        {
            b.Set(CheckStatus.Ok, "存在 AACS 证书（id.bdmv / app.discroot.crt）");
        }
        else if (hasBackup)
        {
            b.Set(CheckStatus.Ok, "存在（仅占位 BACKUP，解密/DIY 盘常见）");
        }
        else if (files.Count == 0)
        {
            b.Set(CheckStatus.Warning, "CERTIFICATE 目录为空");
            b.Rec("CERTIFICATE 目录为空 → 补一个 CERTIFICATE\\BACKUP 占位（--iso 会自动补建）");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"存在（{files.Count} 个文件）");
        }
    }

    /// <summary>11. TrueHD：有 TrueHD 轨时用 <see cref="TrueHdVerify"/> 做注入后闭环校验（--deep）。</summary>
    private static void CheckTrueHd(Ctx c, Builder b)
    {
        if (!c.Opt.IncludeThd)
        {
            b.Set(CheckStatus.Skipped, "已关闭（IncludeThd=false）");
            return;
        }
        var tracks = new List<(string Clip, ushort Pid)>();
        foreach (var kv in c.StnByClip.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            foreach (var s in kv.Value)
                if (s.CodingType == 0x83 && !tracks.Any(t => t.Clip == kv.Key && t.Pid == s.Pid))
                    tracks.Add((kv.Key, s.Pid));

        if (tracks.Count == 0)
        {
            b.Set(CheckStatus.Ok, "未使用 TrueHD 轨（无需专项校验）");
            return;
        }
        foreach (var (clip, pid) in tracks)
            b.Add($"TrueHD 轨：{clip}.m2ts 0x{pid:X4}");

        if (!c.Opt.Deep)
        {
            b.Set(CheckStatus.Skipped, $"存在 {tracks.Count} 条 TrueHD 轨；快速模式不逐帧校验（--deep 全量，或 --thdverify 单轨）");
            b.Rec("需要对 TrueHD 轨做注入后闭环校验时加 --deep（或对单条轨用 --thdverify）");
            return;
        }

        int pass = 0, fail = 0, done = 0, retailVariant = 0;
        foreach (var (clip, pid) in tracks)
        {
            if (done >= ThdDeepMaxTracks) { b.Add($"（其余 {tracks.Count - done} 条 TrueHD 轨未校验，单次 --deep 最多 {ThdDeepMaxTracks} 条）"); break; }
            if (!c.M2tsByClip.TryGetValue(clip, out var m2ts)) continue;
            done++;
            try
            {
                SafeLog(c.Log, $"[盘体检] TrueHD 校验 {clip}.m2ts 0x{pid:X4}…");
                var vr = TrueHdVerify.VerifyFromM2ts(m2ts, pid);
                if (vr.Pass)
                {
                    pass++;
                    b.Add($"✓ {clip}.m2ts 0x{pid:X4}：{TrueHdVerify.CompactText(vr)}");
                }
                else if (IsRetailTrueHdVariant(vr))
                {
                    // 零售盘 TrueHD 的 PES 扩展首字节有 01/0F 两种写法（Kiki UHD 实测 0F、Conan BD 实测 01），
                    // --thdverify 的严格判据只覆盖 BDTool 注入产物（固定 0F 81 72），这里降级为警告、不算坏盘。
                    retailVariant++;
                    b.Add($"⚠ {clip}.m2ts 0x{pid:X4}：零售盘 PES 扩展形态（01 81 72），--thdverify 严格判据不适用；"
                          + $"ffprobe 识别 {(vr.FfprobeOk ? "✓" : "✗")}，PES {vr.PesCount:N0} 条");
                }
                else
                {
                    fail++;
                    b.Add($"✗ {clip}.m2ts 0x{pid:X4}：{TrueHdVerify.CompactText(vr)}");
                    foreach (var f in vr.Failures.Take(3)) b.Add("    · " + f);
                }
            }
            catch (Exception ex)
            {
                fail++;
                b.Add($"✗ {clip}.m2ts 0x{pid:X4} 校验异常：{ex.Message}");
            }
        }

        if (fail > 0)
        {
            b.Set(CheckStatus.Error, $"{fail}/{done} 条 TrueHD 轨未通过注入后校验");
            b.Rec("TrueHD 校验未通过 → 参考 --thdverify 报告重新注入该音轨");
        }
        else if (retailVariant > 0)
        {
            b.Set(CheckStatus.Warning, $"{retailVariant} 条 TrueHD 轨为零售盘 PES 扩展形态，未做逐帧校验（不判为坏盘）");
            b.Rec("零售盘 TrueHD 的 PES 扩展首字节（01 81 72）与 BDTool 注入产物（0F 81 72）不同：需要逐帧校验时请对注入后的成品跑 --thdverify");
        }
        else
        {
            b.Set(CheckStatus.Ok, $"{pass} 条 TrueHD 轨：PES 结构 / major sync CRC / 参数校验全部通过");
        }
    }

    /// <summary>
    /// 零售盘 TrueHD 的 PES 扩展形态：所有 PES 的字节 [14..16] 是 <c>01 81 72/76</c>（而不是 BDTool 注入的
    /// <c>0F 81 72/76</c>），于是 TrueHdVerify 的结构判据全部命不中、AU/major sync 数都是 0。
    /// 这种盘本身可正常播放（ffprobe 能识别），不能据此判"盘坏"。
    /// </summary>
    private static bool IsRetailTrueHdVariant(TrueHdVerifyResult vr)
    {
        if (vr.PesCount == 0 || vr.AuCount > 0 || vr.MajorSyncCount > 0) return false;
        if (vr.ExtensionErrors == 0) return false;
        static bool Known(string f) =>
            f.Contains("子流标记", StringComparison.Ordinal)
            || f.Contains("没有 TrueHD 子流", StringComparison.Ordinal)
            || f.Contains("未逐条列出", StringComparison.Ordinal);
        return vr.Failures.Count > 0 && vr.Failures.All(Known);
    }

    // ================================================================ 12. 杜比视界

    /// <summary>
    /// 杜比视界（Dolby Vision）：直接复用 <see cref="DvCheck"/>，把「盘级标记 / RPU 覆盖 / RPU 参数 /
    /// 增强层 / 一致性」逐项折算成一行结论。只在 <see cref="DvCheck.LooksLikeDv"/> 为真时才会被调用；
    /// 快速模式只读 3.5 标记 + 抽样 RPU（16 MB），--deep 才整段全量扫描。
    /// </summary>
    private static void CheckDolbyVision(Ctx c, Builder b)
    {
        var main = c.MainPlaylist;
        if (main == null || main.FullPath.Length == 0)
        {
            b.Set(CheckStatus.Skipped, "没有含视频流的主播放列表");
            return;
        }
        var dvOpt = new DvCheckOptions
        {
            Deep = c.Opt.Deep,
            SampleBytes = c.Opt.Deep ? 0 : 16L << 20,
        };
        var dv = DvCheck.RunPrepared(c.Bdmv, main, main.FullPath, dvOpt, c.Log);
        foreach (var it in dv.Items)
            b.Add($"[{it.Symbol}] {it.Category}：{it.Summary}");
        if (!dv.IsDolbyVision)
        {
            b.Set(CheckStatus.Skipped, $"主播放列表 {dv.MplsName} 未检测到 DV（其他播放列表有 DV 标记）");
            return;
        }
        b.Set(dv.Errors > 0 ? CheckStatus.Error : dv.Warnings > 0 ? CheckStatus.Warning : CheckStatus.Ok,
              dv.Verdict);
        if (dv.Errors > 0)
            b.Rec($"杜比视界有 {dv.Errors} 处错误：用 --dvcheck {dv.MplsName} 看逐项明细（RPU/EL 缺失或标记不一致）");
        else if (dv.Warnings > 0)
            b.Rec($"杜比视界有 {dv.Warnings} 处提示：用 --dvcheck 复核（可播，不影响刻盘）");
    }

    // ================================================================ 上下文

    private sealed class Ctx
    {
        public string Bdmv = "";
        public string Root = "";
        public DiscCheckOptions Opt = new();
        public Action<string>? Log;

        public List<string> PlaylistFiles = new();
        public List<string> M2tsFiles = new();
        public List<string> ClpiFiles = new();
        public List<string> SsifFiles = new();

        public List<Playlist> Playlists = new();
        public readonly List<(string File, string Error)> PlaylistErrors = new();

        public readonly Dictionary<string, string> M2tsByClip = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> ClpiByClip = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>每个 clip 的 STN 流（来自所有播放列表的 PI，按 PID 去重）。</summary>
        public readonly Dictionary<string, List<StreamEntry>> StnByClip = new(StringComparer.OrdinalIgnoreCase);

        public Playlist? MainPlaylist;

        public long M2tsTotalBytes;

        public readonly Dictionary<string, ClpiFile.Model?> ClpiModels = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, PmtRead> PmtCache = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class PmtRead
    {
        public ushort Pid;
        public InjectGuard.PidScan? Scan;
        public string? Error;
    }

    private sealed class VideoClip
    {
        public string Clip = "";
        public ushort Pid;
        public string M2ts = "";
        public string Clpi = "";
    }

    private static void BuildContext(Ctx c)
    {
        c.PlaylistFiles = SafeGetFiles(Path.Combine(c.Bdmv, "PLAYLIST"), "*.mpls", SearchOption.AllDirectories, c.Log)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        c.M2tsFiles = SafeGetFiles(Path.Combine(c.Bdmv, "STREAM"), "*.m2ts", SearchOption.TopDirectoryOnly, c.Log)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        c.ClpiFiles = SafeGetFiles(Path.Combine(c.Bdmv, "CLIPINF"), "*.clpi", SearchOption.TopDirectoryOnly, c.Log)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        c.SsifFiles = SafeGetFiles(Path.Combine(c.Bdmv, "STREAM", "SSIF"), "*.ssif", SearchOption.AllDirectories, c.Log)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var f in c.M2tsFiles) c.M2tsByClip[Path.GetFileNameWithoutExtension(f)] = f;
        foreach (var f in c.ClpiFiles) c.ClpiByClip[Path.GetFileNameWithoutExtension(f)] = f;
        c.M2tsTotalBytes = c.M2tsFiles.Sum(f => new FileInfo(f).Length);

        foreach (var f in c.PlaylistFiles)
        {
            try
            {
                var pl = MplsParser.Parse(f);
                c.Playlists.Add(pl);
                foreach (var pi in pl.PlayItems)
                {
                    if (string.IsNullOrWhiteSpace(pi.Clip)) continue;
                    if (!c.StnByClip.TryGetValue(pi.Clip, out var list))
                        c.StnByClip[pi.Clip] = list = new List<StreamEntry>();
                    foreach (var s in pi.Streams)
                        if (list.All(x => x.Pid != s.Pid)) list.Add(s);
                }
            }
            catch (Exception ex)
            {
                c.PlaylistErrors.Add((Path.GetFileName(f), ex.Message));
            }
        }

        // 主播放列表：含视频流且时长最长（与 DiscDiagnosis 同口径）
        c.MainPlaylist = c.Playlists
            .Where(pl => pl.PlayItems.Any(pi => pi.Streams.Any(s => s.Kind.Contains("视频", StringComparison.Ordinal))))
            .OrderByDescending(pl => pl.DurationSeconds)
            .FirstOrDefault();
    }

    /// <summary>按 PMT PID（CLPI ProgramInfo，读不到回退 0x0100）扫描 PMT；快速模式只扫文件开头。</summary>
    private static PmtRead ScanPmt(Ctx c, string clip)
    {
        if (c.PmtCache.TryGetValue(clip, out var cached)) return cached;
        var res = new PmtRead();
        try
        {
            if (!c.M2tsByClip.TryGetValue(clip, out var m2ts))
            {
                res.Error = "clip 不存在";
            }
            else
            {
                ushort pid = 0;
                if (c.ClpiByClip.TryGetValue(clip, out var clpi))
                {
                    try { pid = ClpiFile.ReadPmtPid(clpi); } catch { /* 读不到按默认 PID */ }
                }
                if (pid == 0) pid = 0x0100;
                res.Pid = pid;
                long max = c.Opt.Deep ? long.MaxValue : FastPmtScanRecords;
                res.Scan = InjectGuard.Scan(m2ts, 0, pid, max);
            }
        }
        catch (Exception ex)
        {
            res.Error = ex.Message;
        }
        c.PmtCache[clip] = res;
        return res;
    }

    /// <summary>候选视频 clip（主播放列表优先），按 STN / CLPI 判定视频 PID；跳过 dependent-view clip。</summary>
    private static List<VideoClip> VideoClips(Ctx c)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<VideoClip>();
        var ordered = new List<string>();
        if (c.MainPlaylist != null)
            foreach (var pi in c.MainPlaylist.PlayItems)
                if (!string.IsNullOrWhiteSpace(pi.Clip) && seen.Add(pi.Clip)) ordered.Add(pi.Clip);
        foreach (var kv in c.StnByClip.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            if (seen.Add(kv.Key)) ordered.Add(kv.Key);

        foreach (var clip in ordered)
        {
            if (!c.M2tsByClip.TryGetValue(clip, out var m2ts)) continue;
            if (!c.ClpiByClip.TryGetValue(clip, out var clpi)) continue;
            var model = ClpiModel(c, clip);
            if (model is { IsDependentView: true }) continue;      // 3D 依赖视图没有基础 EP_map

            ushort pid = 0;
            if (c.StnByClip.TryGetValue(clip, out var streams))
            {
                var v = streams.FirstOrDefault(s => s.Kind.Contains("主视频", StringComparison.Ordinal))
                        ?? streams.FirstOrDefault(s => s.Kind.Contains("视频", StringComparison.Ordinal));
                if (v != null) pid = v.Pid;
            }
            if (pid == 0 && model != null)
            {
                var vids = model.VideoPids();
                if (vids.Length > 0) pid = vids[0];
            }
            if (pid == 0) continue;
            list.Add(new VideoClip { Clip = clip, Pid = pid, M2ts = m2ts, Clpi = clpi });
        }
        return list;
    }

    private static ClpiFile.Model? ClpiModel(Ctx c, string clip)
    {
        if (c.ClpiModels.TryGetValue(clip, out var cached)) return cached;
        ClpiFile.Model? model = null;
        try
        {
            if (c.ClpiByClip.TryGetValue(clip, out var path)) model = ClpiFile.Parse(path);
        }
        catch (Exception ex)
        {
            SafeLog(c.Log, $"[盘体检] {clip}.clpi 解析失败：{ex.Message}");
        }
        c.ClpiModels[clip] = model;
        return model;
    }

    private static int CountPairedSsif(Ctx c)
    {
        int n = 0;
        foreach (var ssif in c.SsifFiles)
        {
            var name = Path.GetFileNameWithoutExtension(ssif);
            if (File.Exists(Path.Combine(c.Bdmv, "STREAM", name + ".m2ts"))) n++;
        }
        return n;
    }

    // ================================================================ 抽样用的小工具

    private readonly struct RecordProbe
    {
        public readonly bool Ok;
        public readonly long Pts;
        public readonly string Why;

        public RecordProbe(bool ok, long pts, string why)
        {
            Ok = ok;
            Pts = pts;
            Why = why;
        }
    }

    /// <summary>
    /// 读第 spn 条 192 字节记录，确认它是 <paramref name="pid"/> 的 TS 包；若该包带 PES 头则返回 PES PTS。
    /// 快速模式抽样对拍用（--deep 走 <see cref="EpScan.Scan"/> 全量，不用这里）。
    /// </summary>
    private static RecordProbe ProbeRecord(string m2tsPath, long spn, ushort pid)
    {
        try
        {
            using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            long off = spn * PacketSize;
            if (off < 0 || off + PacketSize > fs.Length)
                return new RecordProbe(false, -1, $"偏移 {off:N0} 超出文件长度");
            fs.Seek(off, SeekOrigin.Begin);
            var rec = new byte[PacketSize];
            int read = 0;
            while (read < rec.Length)
            {
                int n = fs.Read(rec, read, rec.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < rec.Length) return new RecordProbe(false, -1, "记录读取不完整");
            if (rec[4] != 0x47) return new RecordProbe(false, -1, $"同步字节 0x{rec[4]:X2} ≠ 0x47（记录未对齐）");
            int recPid = ((rec[5] & 0x1F) << 8) | rec[6];
            if (recPid != pid) return new RecordProbe(false, -1, $"该记录 PID=0x{recPid:X4}");
            bool pusi = (rec[5] & 0x40) != 0;
            if (!pusi) return new RecordProbe(true, -1, "（非 PES 起始包）");

            int afc = (rec[7] >> 4) & 0x03;
            int payload = afc == 0x03 ? 9 + rec[8] : afc == 0x01 ? 8 : -1;
            if (payload < 0 || payload + 14 > rec.Length)
                return new RecordProbe(true, -1, "（无有效负载）");
            if (rec[payload] != 0x00 || rec[payload + 1] != 0x00 || rec[payload + 2] != 0x01)
                return new RecordProbe(true, -1, "（负载不是 PES 起始码）");
            int flags = rec[payload + 7];
            if ((flags & 0x80) == 0) return new RecordProbe(true, -1, "（PES 头无 PTS）");
            int ptsOff = payload + 9;
            long pts = ((long)(rec[ptsOff] & 0x0E) << 29)
                     | ((long)(rec[ptsOff + 1] & 0xFF) << 22)
                     | ((long)(rec[ptsOff + 2] & 0xFE) << 14)
                     | ((long)(rec[ptsOff + 3] & 0xFF) << 7)
                     | ((long)(rec[ptsOff + 4] & 0xFE) >> 1);
            return new RecordProbe(true, pts, "");
        }
        catch (Exception ex)
        {
            return new RecordProbe(false, -1, ex.Message);
        }
    }

    /// <summary>2.2 SubPath entries extension 的最小结构校验（块级：length / 子路径条数与边界）。</summary>
    private static bool ValidateSubPathBlock(byte[] d, out string why)
    {
        why = "";
        if (d.Length < 6) { why = $"块只有 {d.Length} 字节"; return false; }
        int len = BE32(d, 0);
        int count = (d[4] << 8) | d[5];
        if (len + 4L > d.Length) { why = $"length={len} 超出块长 {d.Length}"; return false; }
        int p = 6;
        for (int i = 0; i < count; i++)
        {
            if (p + 4 > d.Length) { why = $"第 {i + 1} 个子路径越界"; return false; }
            int subLen = BE32(d, p);
            int subEnd = p + 4 + subLen;
            if (subLen < 6) { why = $"第 {i + 1} 个子路径 length={subLen} 过小"; return false; }
            if (subEnd > d.Length) { why = $"第 {i + 1} 个子路径越界（{subEnd} > 块长 {d.Length}）"; return false; }
            p = subEnd;
        }
        if (p != d.Length)
        {
            int rest = d.Length - p;
            bool padOnly = rest is > 0 and <= 3 && d.AsSpan(p).ToArray().All(x => x == 0);
            if (!padOnly) { why = $"解析到 {p} / 块长 {d.Length}（剩余 {rest} 字节非对齐填充）"; return false; }
        }
        return true;
    }

    private static int BE32(byte[] b, int o) =>
        (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];

    // ================================================================ 框架

    /// <summary>一项检查的构建器：收集明细（按上限截断）、状态、汇总与建议。</summary>
    private sealed class Builder
    {
        public readonly CheckItem Item = new();
        private readonly DiscCheckResult _result;
        private readonly int _max;
        private int _total;
        private readonly List<string> _recs = new();

        public Builder(DiscCheckResult result, string category)
        {
            _result = result;
            _max = result.MaxDetailLines;
            Item.Category = category;
        }

        public void Add(string line)
        {
            _total++;
            if (Item.Details.Count < _max) Item.Details.Add(line);
        }

        public void Set(CheckStatus status, string summary)
        {
            Item.Status = status;
            Item.Summary = summary;
        }

        public void Rec(string text)
        {
            if (!string.IsNullOrWhiteSpace(text)) _recs.Add(text);
        }

        public void Complete()
        {
            if (_total > Item.Details.Count)
                Item.Details.Add($"…（其余 {_total - Item.Details.Count} 行未列出，共 {_total} 行）");
            if (Item.Summary.Length == 0)
            {
                Item.Status = CheckStatus.Skipped;
                Item.Summary = "未执行";
            }
            foreach (var r in _recs) AddRecommendation(_result, r);
            _result.Items.Add(Item);
        }
    }

    private static void RunItem(DiscCheckResult result, DiscCheckOptions opt, Action<string>? log,
                                string category, Action<Builder> body)
    {
        var b = new Builder(result, category);
        try
        {
            opt.FaultInject?.Invoke(category);
            body(b);
        }
        catch (Exception ex)
        {
            b.Item.Status = CheckStatus.Error;
            b.Item.Summary = "检查异常：" + ex.Message;
            b.Add("异常类型：" + ex.GetType().Name);
            b.Add(ex.Message);
            SafeLog(log, $"[盘体检] {category} 检查异常：{ex.Message}");
        }
        b.Complete();
    }

    private static void AddRecommendation(DiscCheckResult result, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (result.Recommendations.Contains(text)) return;
        result.Recommendations.Add(text);
    }

    private static string? SafeResolveBdmv(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Bdmv.Resolve(path); }
        catch { return null; }
    }

    private static List<string> SafeGetFiles(string dir, string pattern, SearchOption option, Action<string>? log)
    {
        try
        {
            if (!Directory.Exists(dir)) return new List<string>();
            // 路径可能含方括号：目录与通配符分开传给 Directory API，不拼成一个模式串
            return Directory.GetFiles(dir, pattern, option).ToList();
        }
        catch (Exception ex)
        {
            SafeLog(log, $"[盘体检] 枚举 {dir} 失败：{ex.Message}");
            return new List<string>();
        }
    }

    private static void SafeLog(Action<string>? log, string message)
    {
        try { log?.Invoke(message); }
        catch { /* 日志回调异常不影响体检 */ }
    }

    /// <summary>报告标题：盘名（BDMV 的父目录名；盘根时用卷标/盘符）+ 盘型。</summary>
    private static string MakeTitle(Ctx c)
    {
        var name = SafeName(c.Bdmv);
        var kind = "未知";
        try
        {
            var d = DiscDiagnosis.Run(c.Bdmv);
            if (d.Kind.Length > 0) kind = d.Kind;
        }
        catch { /* 盘型取不到就标未知 */ }
        return $"[{name} {kind}]";
    }

    private static string SafeName(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            var root = Path.GetPathRoot(full)?.TrimEnd('\\', '/') ?? "";
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent.TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase))
            {
                // 盘根（如 K:\BDMV）：用卷标，取不到就用盘符
                try
                {
                    var label = new DriveInfo(Path.GetPathRoot(full) ?? full).VolumeLabel;
                    if (!string.IsNullOrWhiteSpace(label)) return label;
                }
                catch { /* 非固定盘 / 无卷标 */ }
                return root.Length > 0 ? root : full;
            }

            // UHD 盘常见 <电影名>\UHDBDROM\BDMV：往上再取一级，报告标题才是片名
            var parentName = Path.GetFileName(parent);
            if (string.Equals(parentName, "UHDBDROM", StringComparison.OrdinalIgnoreCase)
                || string.Equals(parentName, "BDROM", StringComparison.OrdinalIgnoreCase))
            {
                var grand = Path.GetDirectoryName(parent);
                if (!string.IsNullOrEmpty(grand))
                {
                    var grandName = Path.GetFileName(grand);
                    if (!string.IsNullOrWhiteSpace(grandName)
                        && !string.Equals(grandName.TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase))
                        return grandName;
                }
            }
            if (!string.IsNullOrWhiteSpace(parentName)) return parentName;
            return Path.GetFileName(full);
        }
        catch
        {
            return path;
        }
    }

    /// <summary>显示宽度：CJK / 全角字符按 2 列计（等宽字体下对齐 [✓] 前缀）。</summary>
    private static int DisplayWidth(string s)
    {
        int w = 0;
        foreach (var ch in s) w += IsWide(ch) ? 2 : 1;
        return w;
    }

    private static bool IsWide(char c) =>
        (c >= 0x1100 && c <= 0x115F)
        || (c >= 0x2E80 && c <= 0xA4CF)
        || (c >= 0xAC00 && c <= 0xD7A3)
        || (c >= 0xF900 && c <= 0xFAFF)
        || (c >= 0xFE30 && c <= 0xFE4F)
        || (c >= 0xFF00 && c <= 0xFF60)
        || (c >= 0xFFE0 && c <= 0xFFE6);
}
