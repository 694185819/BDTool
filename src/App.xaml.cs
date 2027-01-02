using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using BDTool.Engine;
using L = BDTool.Localization.Strings;

namespace BDTool;

public partial class App : Application
{
    /// <summary>已实现的命令名（用于区分“未知命令”和“参数不足”，与 --help 列表一致）。</summary>
    private static readonly HashSet<string> KnownCommands = new(StringComparer.Ordinal)
    {
        "--dump", "--diag", "--verify", "--ssifcheck", "--ssifrebuild", "--clpi3d", "--compare", "--epscan", "--dtsinfo", "--thdinfo", "--thdverify", "--mkac3", "--mkac3silent", "--sup", "--sup-shift", "--sup-hdr", "--pidscan", "--refs", "--mplsx", "--dvcheck",
        "--apply2", "--iso", "--guibuild", "--plan", "--split", "--injectclips", "--finish", "--mplsall",
        "--inject3d", "--selftest", "--marks", "--marks-set",
        "--autochapters", "--autochapters-apply",
        "--trim",
        "--subsync",
        "--extract", "--extract-pid", "--extract-all",
        "--check",
        "--check-update", "--update", "--apply-update",
    };

    /// <summary>写报告文件，并把报告内容一并留一份到当前运行日志。</summary>
    private static void WriteReport(string path, string text) => RunLog.WriteReport(path, text);

    /// <summary>--thdinfo / --dtsinfo 的 TrueHD 报告文本。</summary>
    private static string DescribeTrueHd(TrueHdFile h)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"流类型 {h.FormatText}（{(h.IsTrueHd ? "0xF8726FBA" : "0xF8726FBB")}）  帧数 {h.Frames.Count:N0}  "
                      + $"采样率 {h.SampleRate}  声道 {h.Channels}  位深 {h.BitDepth}  每帧样本 {h.SamplesPerFrame}");
        sb.AppendLine($"重新对齐 {h.Resyncs} 次  PTS 步进 {h.Step90k} tick@90kHz（{h.SamplesPerFrame * 90000.0 / h.SampleRate:F1}）"
                      + $"  每帧时长 {h.SamplesPerFrame * 1000.0 / h.SampleRate:F4} ms"
                      + $"{(h.HaveParameters ? "" : "  ⚠ 未取到 major sync 参数（按 48000/2ch/24bit 兜底）")}");
        sb.AppendLine($"major sync 帧 {h.MajorSyncFrames:N0}（{100.0 * h.MajorSyncFrames / Math.Max(1, h.Frames.Count):F2}%）  "
                      + $"substream 数 {h.Substreams}"
                      + $"{(h.SyncWordStream ? "  裸流形态：同步字直开（无 4 字节帧头）" : "")}");
        sb.AppendLine($"帧字节 {h.StreamBytes:N0}  文件 {h.StreamBytes + h.SkippedBytes + h.TailBytes:N0}"
                      + (h.SkippedBytes > 0 ? $"  跳过(杂字节/重对齐) {h.SkippedBytes:N0}" : "")
                      + (h.TailBytes > 0 ? $"  尾部非帧数据 {h.TailBytes:N0}" : ""));
        sb.AppendLine($"首帧 {h.Frames[0].Offset}/{h.Frames[0].Size}  末帧 {h.Frames[^1].Offset}/{h.Frames[^1].Size}");
        sb.AppendLine($"时长 {h.DurationSeconds:N2}s（{h.DurationText}）");
        sb.AppendLine($"major sync 校验：已解析 {h.MajorSyncChecked:N0} 个"
                      + (h.MajorSyncExtended > 0 ? $"（含扩展头 {h.MajorSyncExtended}）" : "")
                      + "，16-bit checksum "
                      + (h.MajorSyncChecksumFailed == 0
                            ? $"全部通过 ✓"
                            : $"失败 {h.MajorSyncChecksumFailed:N0} 个 ✗")
                      + "；参数一致性 "
                      + (h.ParametersConsistent
                            ? $"一致 ✓（{h.FirstMajorSyncText ?? "—"}）"
                            : $"✗ 不一致（{h.ParamSignatureCount} 组，{h.Divergences} 处，首个在偏移 {h.FirstDivergenceOffset:N0}）"));
        if (h.Warnings.Count > 0)
        {
            sb.AppendLine("警告：");
            foreach (var w in h.Warnings) sb.AppendLine("  ⚠ " + w);
        }
        return sb.ToString();
    }

    private static string? FindImgBurn()
    {
        var cands = new[]
        {
            @"C:\BDTool\ImgBurn\ImgBurn.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ImgBurn", "ImgBurn.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ImgBurn", "ImgBurn.exe"),
        };
        return cands.FirstOrDefault(File.Exists);
    }

    // ---- WinExe 的控制台输出 ----
    // BDTool 是 WinExe（无控制台），从命令行直接运行时 --help / 报告文本会写进空设备。
    // 带参数运行时尽量挂到父进程控制台（已有管道/文件重定向时沿用原句柄），让命令行输出可见。
    private const int StdOutputHandle = -11;
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private static bool _consoleReady;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    private static void EnsureConsole()
    {
        if (_consoleReady) return;
        _consoleReady = true;
        try
        {
            bool hasHandle = GetStdHandle(StdOutputHandle) != IntPtr.Zero;
            if (!hasHandle)
            {
                if (!AttachConsole(AttachParentProcess)) return; // 没有父控制台（如资源管理器启动）：放弃
                try { Console.OutputEncoding = new UTF8Encoding(false); } catch { } // 附到控制台后按 UTF-8 解码
            }
            var enc = new UTF8Encoding(false);
            var stdout = Console.OpenStandardOutput();
            if (stdout != Stream.Null) Console.SetOut(new StreamWriter(stdout, enc) { AutoFlush = true });
            var stderr = Console.OpenStandardError();
            if (stderr != Stream.Null) Console.SetError(new StreamWriter(stderr, enc) { AutoFlush = true });
        }
        catch { /* 控制台不可用不影响主流程 */ }
    }

    /// <summary>`--help`：按“通用 / 肉酱盘专用”分组打印命令速查（语言由 --lang / BDTOOL_LANG 决定）。</summary>
    private static void PrintHelp()
    {
        var lines = new[]
        {
            L.T("help.title"),
            "",
            L.T("help.usage"),
            "",
            L.T("help.groupCommon"),
            L.T("help.cmdHelp"),
            L.T("help.cmdVersion"),
            L.T("help.cmdSelfTest"),
            L.T("help.cmdDump"),
            L.T("help.cmdDiag"),
            L.T("help.cmdVerify"),
            L.T("help.cmdCheck"),
            L.T("help.cmdCompare"),
            L.T("help.cmdEpScan"),
            L.T("help.cmdSsifCheck"),
            L.T("help.cmdSsifRebuild"),
            L.T("help.cmdClpi3d"),
            L.T("help.cmdDtsInfo"),
            L.T("help.cmdThdInfo"),
            L.T("help.cmdThdVerify"),
            L.T("help.cmdMkAc3"),
            L.T("help.cmdMkAc3Silent"),
            L.T("help.cmdSup"),
            L.T("help.cmdSupShift"),
            L.T("help.cmdSubSync"),
            L.T("help.cmdSupHdr"),
            L.T("help.cmdExtract"),
            L.T("help.cmdExtractPid"),
            L.T("help.cmdExtractAll"),
            L.T("help.cmdPidScan"),
            L.T("help.cmdRefs"),
            L.T("help.cmdMplsX"),
            L.T("help.cmdDvCheck"),
            L.T("help.cmdApply2"),
            L.T("help.cmdInject3d"),
            L.T("help.cmdIso"),
            L.T("help.cmdGuiBuild"),
            "",
            L.T("help.groupUpdate"),
            L.T("help.cmdCheckUpdate"),
            L.T("help.cmdUpdate"),
            L.T("help.cmdApplyUpdate"),
            L.T("help.token"),
            "",
            L.T("help.groupMarks"),
            L.T("help.cmdMarks"),
            L.T("help.cmdMarksSet"),
            L.T("help.cmdAutoChapters"),
            L.T("help.cmdAutoChaptersApply"),
            "",
            L.T("help.groupTrim"),
            L.T("help.cmdTrim"),
            "",
            L.T("help.groupBranching"),
            L.T("help.cmdPlan"),
            L.T("help.cmdSplit"),
            L.T("help.cmdInjectClips"),
            L.T("help.cmdFinish"),
            L.T("help.cmdMplsAll"),
            "",
            L.T("help.langLine"),
            L.T("help.hint"),
            L.T("help.exitCodes"),
            L.T("help.readme"),
        };
        Console.WriteLine(string.Join(Environment.NewLine, lines));
    }

    /// <summary>
    /// 命令行文本语言：--lang zh|en（也接受 --lang=en）或环境变量 BDTOOL_LANG。
    /// 返回 null 表示未指定（默认中文）；--lang 只影响本次进程，不写设置文件。
    /// </summary>
    private static string? ParseCliLanguage(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.Equals("--lang", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && L.Normalize(args[i + 1]) is { } lang) return lang;
            }
            else if (a.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                if (L.Normalize(a["--lang=".Length..]) is { } lang2) return lang2;
            }
        }
        return L.Normalize(Environment.GetEnvironmentVariable("BDTOOL_LANG"));
    }

    /// <summary>`--version`：打印程序名、版本、编译时间、运行时版本（跟随 --lang / BDTOOL_LANG）。</summary>
    private static void PrintVersion()
    {
        var asm = typeof(App).Assembly;
        var v = asm.GetName().Version;
        var version = v == null ? "0.2" : $"{v.Major}.{v.Minor}.{v.Build}";
        var exe = Environment.ProcessPath ?? asm.Location;
        string built = L.T("version.unknownTime");
        try { built = File.GetLastWriteTime(exe).ToString("yyyy-MM-dd HH:mm:ss"); } catch { }

        var lines = new[]
        {
            L.T("version.title"),
            L.T("version.program"),
            L.T("version.version", version),
            L.T("version.built", built),
            L.T("version.runtime", RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture),
            L.T("version.path", exe),
            L.T("version.logDir", AppContext.BaseDirectory),
        };
        Console.WriteLine(string.Join(Environment.NewLine, lines));
    }

    /// <summary>进程退出时补上日志的结束时间和退出码（GUI 模式未启用日志，自动忽略）。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        RunLog.Finish(e.ApplicationExitCode);
        base.OnExit(e);
    }

    // ================================================================ 在线更新（版本检测 / 下载 / 更新器）

    /// <summary>
    /// `--check-update [--force]`：打印当前版本 / 数据来源 / 最新版本 / 是否有更新。
    /// 默认复用 6 小时内的本地缓存（不发网络请求）；--force 强制刷新。
    /// 退出码：0 无更新，1 有更新（可下载），3 检查失败（已分类：限流 / 网络不可达 / 仓库或资产不存在）。
    /// </summary>
    private void RunCheckUpdate(string[] args)
    {
        bool force = args.Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));
        var r = UpdateChecker.CheckAsync(force).GetAwaiter().GetResult();
        var sb = new StringBuilder();
        sb.AppendLine(L.T("update.cliTitle"));
        sb.AppendLine(L.T("update.cliRepo", UpdateChecker.RepositoryUrl));
        sb.AppendLine(L.T("update.cliCurrent", r.CurrentVersion));
        int exit;
        if (r.Status != UpdateCheckStatus.Ok)
        {
            sb.AppendLine(L.T("update.cliLatestUnknown"));
            sb.AppendLine(L.T("update.cliCheckFailed", r.ErrorMessage ?? ""));
            exit = 3;
        }
        else
        {
            sb.AppendLine(L.T("update.cliSource", UpdateChecker.DescribeSource(r)));
            if (r.Source == UpdateSource.AtomFallback && !string.IsNullOrWhiteSpace(r.ApiErrorMessage))
                sb.AppendLine(L.T("update.cliApiFailed", UpdateChecker.DescribeFailure(r.ApiErrorKind, r.ApiErrorMessage)));
            sb.AppendLine(L.T("update.cliLatest", r.LatestTag ?? "?", r.LatestVersion ?? "?"));
            if (r.Asset != null)
                sb.AppendLine(L.T("update.cliAsset", r.Asset.Name, DescribeAssetSize(r.Asset),
                    r.Asset.Digest ?? L.T("update.cliNoDigest")));
            sb.AppendLine(r.HasUpdate
                ? L.T("update.cliAvailable", r.CurrentVersion, r.LatestVersion ?? "?")
                : L.T("update.cliUpToDate", r.CurrentVersion));
            if (r.HasUpdate && r.Asset == null)
            {
                sb.AppendLine(L.T("update.cliAssetMissing"));
                exit = 3;
            }
            else
            {
                exit = r.HasUpdate ? 1 : 0;
            }
        }
        var text = sb.ToString();
        Console.Write(text);
        RunLog.Append(text.TrimEnd());
        Shutdown(exit);
    }

    /// <summary>资产大小显示：API 有 size；Atom 兜底 / 缓存里某些条目没有，改为“以下载响应为准”。</summary>
    private static string DescribeAssetSize(UpdateAsset asset) =>
        asset.Size > 0 ? UpdateChecker.FormatBytes(asset.Size) : L.T("update.cliSizeUnknown");

    /// <summary>
    /// `--update [--yes]`：检查 → 下载（前台进度）→ 启动 %TEMP% 里的更新器 → 本进程退出（更新器等本进程退出后替换文件）。
    /// 安装目录 = 本程序所在目录；下载包放 %TEMP%\BDTool_update\。
    /// </summary>
    private void RunUpdate(string[] args)
    {
        bool yes = args.Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase)
                                 || a.Equals("-y", StringComparison.OrdinalIgnoreCase));
        var sb = new StringBuilder();
        void Out(string line) { Console.WriteLine(line); sb.AppendLine(line); }

        Out(L.T("update.cliTitle"));
        Out(L.T("update.cliRepo", UpdateChecker.RepositoryUrl));
        Out(L.T("update.cliCurrent", UpdateChecker.CurrentVersion));
        Out(L.T("update.cliChecking"));

        var r = UpdateChecker.CheckAsync().GetAwaiter().GetResult();
        if (r.Status != UpdateCheckStatus.Ok)
        {
            Out(L.T("update.cliCheckFailed", r.ErrorMessage ?? ""));
            RunLog.Append(sb.ToString().TrimEnd());
            Shutdown(3);
            return;
        }
        Out(L.T("update.cliSource", UpdateChecker.DescribeSource(r)));
        if (r.Source == UpdateSource.AtomFallback && !string.IsNullOrWhiteSpace(r.ApiErrorMessage))
            Out(L.T("update.cliApiFailed", UpdateChecker.DescribeFailure(r.ApiErrorKind, r.ApiErrorMessage)));
        Out(L.T("update.cliLatest", r.LatestTag ?? "?", r.LatestVersion ?? "?"));
        if (!r.HasUpdate)
        {
            Out(L.T("update.cliUpToDate", r.CurrentVersion));
            RunLog.Append(sb.ToString().TrimEnd());
            Shutdown(0);
            return;
        }
        if (r.Asset == null)
        {
            Out(L.T("update.cliAssetMissing"));
            RunLog.Append(sb.ToString().TrimEnd());
            Shutdown(3);
            return;
        }

        Out(L.T("update.cliAvailable", r.CurrentVersion, r.LatestVersion ?? "?"));
        Out(L.T("update.cliAsset", r.Asset.Name, DescribeAssetSize(r.Asset),
            r.Asset.Digest ?? L.T("update.cliNoDigest")));
        var notes = UpdateChecker.FirstLines(r.Body, 20);
        if (notes.Length > 0)
        {
            Out("");
            Out(L.T("update.cliNotes"));
            Out(notes);
            Out("");
        }

        if (!yes)
        {
            Out(L.T("update.cliConfirm"));
            var answer = Console.ReadLine();
            if (answer == null
                || !(answer.Trim().Length == 0
                     || answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase)
                     || answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase)))
            {
                Out(L.T("update.cliCancelled"));
                RunLog.Append(sb.ToString().TrimEnd());
                Shutdown(0);
                return;
            }
        }

        string zip;
        try
        {
            var dir = UpdateChecker.CreateDownloadDirectory();
            var dest = Path.Combine(dir, Path.GetFileName(r.Asset.Name));
            Out(L.T("update.cliDownloading", dest));
            int lastBucket = -1;
            var progress = new ActionProgress<DownloadProgress>(p =>
            {
                int bucket = p.Percent < 0 ? -1 : p.Percent / 5;
                if (bucket == lastBucket) return;
                lastBucket = bucket;
                Console.WriteLine(L.T("update.cliProgress",
                    p.Percent < 0 ? "?" : p.Percent.ToString(CultureInfo.InvariantCulture),
                    UpdateChecker.FormatBytes(p.Received),
                    p.Total > 0 ? UpdateChecker.FormatBytes(p.Total) : "?"));
            });
            zip = UpdateChecker.DownloadAsync(r.Asset, dest, progress).GetAwaiter().GetResult();
            Out(L.T("update.cliDownloaded", zip, UpdateChecker.FormatBytes(new FileInfo(zip).Length)));
        }
        catch (Exception ex)
        {
            Out(L.T("update.cliDownloadFailed", ex.Message));
            RunLog.Append(sb.ToString().TrimEnd());
            Shutdown(3);
            return;
        }

        if (!SelfUpdater.Launch(zip, AppContext.BaseDirectory, out var launchMessage))
        {
            Out(L.T("update.cliLaunchFailed", launchMessage));
            RunLog.Append(sb.ToString().TrimEnd());
            Shutdown(5);
            return;
        }
        Out(launchMessage);
        Out(L.T("update.cliExitForUpdate"));
        RunLog.Append(sb.ToString().TrimEnd());
        Shutdown(0);
    }

    /// <summary>`--apply-update &lt;zip&gt; &lt;目标目录&gt; [--wait-pid N]`：更新器模式（内部命令，见 SelfUpdater）。</summary>
    private void RunApplyUpdate(string[] args)
    {
        var parsed = SelfUpdater.ParseApplyArgs(args);
        if (parsed == null)
        {
            Console.WriteLine(L.T("update.errApplyArgs"));
            RunLog.Append(L.T("update.errApplyArgs"));
            Shutdown(2);
            return;
        }
        var (zip, target, waitPid) = parsed.Value;
        var exit = SelfUpdater.Apply(zip, target, waitPid);
        Shutdown(exit);
    }

    /// <summary>同步的进度回调（命令行下载进度按 5% 打一行，避免刷屏）。</summary>
    private sealed class ActionProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;
        public ActionProgress(Action<T> report) => _report = report;
        public void Report(T value) => _report(value);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // 命令行文本语言：--lang zh|en 或环境变量 BDTOOL_LANG（默认中文；只影响本次进程，不写设置）
        if (ParseCliLanguage(e.Args) is { } cliLanguage) L.SetLanguage(cliLanguage, persist: false);

        // 带参数运行：挂接控制台输出 + 在 exe 同目录开启运行日志 run_<yyyyMMdd_HHmmss>.log
        if (e.Args.Length > 0)
        {
            EnsureConsole();
            RunLog.Start(e.Args);
        }

        // 帮助：分类命令速查
        if (e.Args.Length > 0 && e.Args[0] == "--help")
        {
            PrintHelp();
            Shutdown(0);
            return;
        }

        // 版本：程序 / 版本 / 编译时间 / 运行时
        if (e.Args.Length > 0 && e.Args[0] == "--version")
        {
            PrintVersion();
            Shutdown(0);
            return;
        }

        // 更新检查：只读网络（默认 6 小时内复用缓存，--force 强制刷新），不下载、不碰安装目录
        // （有更新退出码 1，无更新 0，失败 3；失败已分类：限流 / 网络不可达 / 仓库或资产不存在）
        if (e.Args.Length > 0 && e.Args[0] == "--check-update")
        {
            RunCheckUpdate(e.Args);
            return;
        }

        // 检查并下载安装（前台显示进度；被更新的进程退出后由 %TEMP% 里的更新器替换文件并启动新版本）
        if (e.Args.Length > 0 && e.Args[0] == "--update")
        {
            RunUpdate(e.Args);
            return;
        }

        // 内部命令：更新器模式（由 --update / GUI 自动以 %TEMP%\BDTool_update\updater_* 副本启动）
        if (e.Args.Length > 0 && e.Args[0] == "--apply-update")
        {
            RunApplyUpdate(e.Args);
            return;
        }

        // 核心算法自检： BDTool.exe --selftest <报告>
        // 合成流 + 真实盘只读副本，秒级回归 EpScan / MPLS STN / CLPI ProgramInfo / InjectGuard / 时间轴 / 同步字节。
        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            int exit = 0;
            string text;
            try
            {
                text = SelfTest.Run(s => Console.WriteLine(s));
                if (SelfTest.LastFailed > 0) exit = 2;
            }
            catch (Exception ex)
            {
                text = "ERROR: " + ex;
                exit = 2;
                Console.WriteLine(text);
            }
            WriteReport(e.Args[1], text.EndsWith('\n') ? text : text + Environment.NewLine);
            Shutdown(exit);
            return;
        }

        // 启动图形界面并自动打开指定 BDMV（自动化验证 / 省一次选择目录；不带路径时等同无参数启动）
        // UDF 结构遍历（只读，对比写入器差异）： BDTool.exe --udfwalk <iso> <报告>
        if (e.Args.Length >= 3 && e.Args[0] == "--udfwalk")
        {
            var sb = new StringBuilder();
            try { sb.Append(UdfWalk.Walk(e.Args[1])); }
            catch (Exception ex) { sb.AppendLine("ERROR: " + ex); }
            File.WriteAllText(e.Args[2], sb.ToString(), Encoding.UTF8);
            Shutdown(0);
            return;
        }
        if (e.Args.Length > 0 && e.Args[0] == "--gui")
        {
            base.OnStartup(e);
            new MainWindow(e.Args.Length >= 2 ? e.Args[1] : null).Show();
            return;
        }

        // 无界面自检模式： BDTool.exe --dump <任务文件>
        // 任务文件第一行=原盘路径，第二行=输出 txt
        if (e.Args.Length >= 2 && e.Args[0] == "--dump")
        {
            var lines = File.ReadAllLines(e.Args[1]);
            var src = lines.Length > 0 ? lines[0] : "";
            var dst = lines.Length > 1 ? lines[1] : "dump.txt";
            Dump(src, dst);
            Shutdown(0);
            return;
        }

        // 字幕自检模式： BDTool.exe --sup <任务文件>（第一行=sup 路径，第二行=输出 txt）
        if (e.Args.Length >= 2 && e.Args[0] == "--sup")
        {
            var lines = File.ReadAllLines(e.Args[1]);
            var supPath = lines.Length > 0 ? lines[0] : "";
            var dst = lines.Length > 1 ? lines[1] : "sup.txt";
            var sup = SupFile.Load(supPath);
            // 结构化 PGS 统计（容错解析：调色板 / ODS 分片 / 显示集）；只读，不改变 --sup 原有字段。
            var pgs = PgsReader.Read(supPath);
            int pgsOdsSets = pgs.DisplaySets.Count(s => s.HasOds);
            int pgsPaletteOnly = pgs.DisplaySets.Count(s => s.IsPaletteUpdateOnly);
            int pgsEpoch = pgs.DisplaySets.Count(s => s.IsEpochStart);
            int pgsOdsFragments = pgs.DisplaySets.Sum(s => s.Segments.Count(x => x.Type == PgsReader.TypeOds));
            int pgsMultiFragmentObjects = pgs.DisplaySets.Sum(s => s.Objects.Count(o => o.FragmentCount > 1));
            int pgsLowAlphaEntries = pgs.DisplaySets
                .Where(s => s.Palette != null)
                .SelectMany(s => s.Palette!.Entries)
                .Count(e => e.IsBlack && !e.IsTransparent);
            var pgsWarnings = new StringBuilder();
            foreach (var w in pgs.Warnings.Take(20)) pgsWarnings.Append($"PGSWARN: {w}\r\n");
            if (pgs.Warnings.Count > 20) pgsWarnings.Append($"PGSWARN: …其余 {pgs.Warnings.Count - 20} 条警告未列出\r\n");

            var text =
                $"FILE   : {sup.Path}\r\n" +
                $"VALID  : {sup.Valid}\r\n" +
                $"SIZE   : {sup.ResolutionText}\r\n" +
                $"FPS    : {sup.FrameRateText}\r\n" +
                $"DUR    : {sup.DurationSeconds:F3} s\r\n" +
                $"SEGS   : {sup.SegmentCount}\r\n" +
                $"PGS    : 显示集 {pgs.DisplaySets.Count:N0} / 有 ODS {pgsOdsSets:N0} / 纯调色板更新 {pgsPaletteOnly:N0} / 警告 {pgs.Warnings.Count:N0}\r\n" +
                $"PGS+   : EpochStart {pgsEpoch:N0} / ODS 分片 {pgsOdsFragments:N0} / 多片对象 {pgsMultiFragmentObjects:N0} / 低alpha黑化项 {pgsLowAlphaEntries:N0}\r\n" +
                $"LANG   : {LanguageDetect.Detect(supPath)}\r\n" +
                pgsWarnings +
                string.Join("", sup.Warnings.Select(w => $"WARN   : {w}\r\n"));
            WriteReport(dst, text);
            Shutdown(0);
            return;
        }

        // SUP（PGS）字幕时间轴整体偏移： BDTool.exe --sup-shift <输入SUP> <输出SUP> <偏移毫秒> <报告>
        // 正数整体延后、负数提前；必须按“显示集”整组处理（PCS 0x16 … END 0x80，中间 WDS/PDS/ODS），
        // 平移后整组时间戳 <= 0 的显示集整组丢弃（只丢 PCS 留 ODS 会造成解码器状态错乱）。
        if (e.Args.Length >= 5 && e.Args[0] == "--sup-shift")
        {
            var sb = new StringBuilder();
            int exit = 0;
            try
            {
                var src = e.Args[1];
                var dst = e.Args[2];
                var shiftText = e.Args[3].Trim();
                if (!long.TryParse(shiftText, NumberStyles.Integer, CultureInfo.InvariantCulture, out long shiftMs))
                    throw new InvalidDataException(
                        $"偏移量 \"{shiftText}\" 不是整数毫秒（可带正负号，例如 +1500 / -1500）");

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var r = SupShift.Shift(src, dst, shiftMs);   // 内含回读自检；失败抛异常且不留输出文件
                sw.Stop();

                long shiftTicks = shiftMs * 90;
                int writtenSets = r.TotalDisplaySets - r.DroppedDisplaySets;
                string Signed(long v) => v > 0 ? "+" + v.ToString("N0") : v.ToString("N0");
                string Time(long ticks) => PlaylistMarks.FormatTime(ticks);
                string Seconds(long ticks) => (ticks / 90000.0).ToString("0.000", CultureInfo.InvariantCulture);

                sb.AppendLine("SUP（PGS）字幕时间轴整体偏移（按显示集整组处理：PCS + WDS/PDS/ODS + END）");
                sb.AppendLine($"输入：{Path.GetFileName(src)}  {r.TotalSegments:N0} 段 / {r.TotalDisplaySets:N0} 个显示集  "
                              + $"原时间 {Time(r.OriginalFirstPts)} ~ {Time(r.OriginalLastPts)}");
                sb.AppendLine($"偏移：{Signed(shiftMs)} ms（{Signed(shiftTicks)} ticks @90kHz）");
                sb.AppendLine($"输出：{Path.GetFileName(dst)}  {r.WrittenSegments:N0} 段 / {writtenSets:N0} 个显示集  "
                              + $"新时间 {Time(r.FirstPts)} ~ {Time(r.LastPts)}");
                if (r.DroppedDisplaySets == 0)
                {
                    sb.AppendLine(shiftMs < 0
                        ? $"丢弃：0 段 / 0 个显示集（负偏移未触到时间 0：最早显示集原首段 PTS {Time(r.OriginalFirstPts)}"
                          + $" → {Seconds(r.OriginalFirstPts + shiftTicks)} s，仍 > 0）"
                        : "丢弃：0 段 / 0 个显示集");
                }
                else
                {
                    sb.AppendLine($"丢弃：{r.DroppedSegments:N0} 段 / {r.DroppedDisplaySets:N0} 个显示集"
                                  + $"（平移后整组时间戳 <= 0，整组丢弃：最早一组原首段 PTS {Time(r.FirstDroppedOriginalPts)}"
                                  + $" → {Seconds(r.FirstDroppedOriginalPts + shiftTicks)} s，PCS 与同组 WDS/PDS/ODS 一起丢，不残留半组）");
                }
                if (r.WrittenSegments == 0) sb.AppendLine("⚠ 所有显示集都在时间 0 之前，输出为空文件");
                sb.AppendLine("自检：段数守恒 ✓；每段字节与源逐字节相同 ✓；PTS 单调 ✓");
                if (shiftMs == 0)
                {
                    string md5 = Convert.ToHexString(
                        System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(dst)));
                    sb.AppendLine($"零偏移：输出与输入逐字节相同（MD5 {md5}）");
                }
                sb.AppendLine($"用时 {sw.Elapsed.TotalSeconds:F2}s");
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR: " + ex.Message);
                exit = 2;
            }

            var text = sb.ToString();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(text);
            WriteReport(e.Args[4], text);
            Shutdown(exit);
            return;
        }

        // SDR → UHD(HDR) 字幕调色板： BDTool.exe --sup-hdr <输入SUP> <输出SUP> <报告> [--ref-white 203] [--peak 1000] [--bt709]
        // 只改 PDS 段里的 Y/Cr/Cb（BT.2020 + PQ，参考白默认 203 nits）；T / 索引 / 段结构 / PTS / ODS 一律原样。
        // 数学与 SubtitleEdit 的 BluRaySupPalette.Rgb2YCbCrHdr / PqEncode 一致（Apache-2.0，见 Engine/PgsHdrPalette.cs）。
        if (e.Args.Length >= 4 && e.Args[0] == "--sup-hdr")
        {
            var sb = new StringBuilder();
            int exit = 0;
            try
            {
                var src = e.Args[1];
                var dst = e.Args[2];
                var reportPath = e.Args[3];

                static double ParseNum(string name, string text)
                {
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                        throw new InvalidDataException($"{name} 的值 \"{text}\" 不是数字");
                    return v;
                }

                double refWhite = 203, peak = 1000;
                bool bt709 = false;
                for (int i = 4; i < e.Args.Length; i++)
                {
                    var a = e.Args[i];
                    string? val = null;
                    int eq = a.IndexOf('=');
                    if (eq > 0)
                    {
                        val = a[(eq + 1)..];
                        a = a[..eq];
                    }

                    switch (a.ToLowerInvariant())
                    {
                        case "--bt709":
                            if (val != null) throw new InvalidDataException("--bt709 是开关，不接受取值");
                            bt709 = true;
                            break;
                        case "--ref-white":
                        case "--peak":
                        {
                            if (val == null)
                            {
                                if (i + 1 >= e.Args.Length)
                                    throw new InvalidDataException($"{a} 缺少取值（nits）");
                                val = e.Args[++i];
                            }
                            if (a.Equals("--ref-white", StringComparison.OrdinalIgnoreCase)) refWhite = ParseNum("--ref-white", val);
                            else peak = ParseNum("--peak", val);
                            break;
                        }
                        default:
                            throw new InvalidDataException(
                                $"无法识别的参数：{e.Args[i]}（可用：--ref-white N / --peak N / --bt709）");
                    }
                }

                var opt = new HdrPaletteOptions { ReferenceWhiteNits = refWhite, PeakNits = peak, UseBt2020 = !bt709 };
                opt.Validate();

                // 输入结构统计（只读；与转换结果报告对照）
                var doc = PgsReader.Read(src);
                int pdsSegments = doc.Segments.Count(s => s.Type == PgsReader.TypePds);
                int epochs = doc.DisplaySets.Count(s => s.IsEpochStart);
                int paletteOnly = doc.DisplaySets.Count(s => s.IsPaletteUpdateOnly);

                var logLines = new List<string>();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var r = PgsHdrPalette.Convert(src, dst, opt, line => logLines.Add(line));
                sw.Stop();

                long srcLen = new FileInfo(src).Length;
                long dstLen = new FileInfo(dst).Length;
                var srcBytes = File.ReadAllBytes(src);
                var dstBytes = File.ReadAllBytes(dst);
                var diff = PgsHdrPalette.CompareStructure(srcBytes, dstBytes);
                int height = PgsHdrPalette.FindFirstVideoHeight(srcBytes);
                bool use601 = PgsHdrPalette.UsesBt601(height);

                sb.AppendLine("SUP（PGS）字幕调色板转换：SDR（BT.709/601）→ UHD/HDR（BT.2020 + PQ）");
                sb.AppendLine($"输入：{Path.GetFileName(src)}  {srcLen:N0} 字节 / {doc.Segments.Count:N0} 段 / "
                              + $"{doc.DisplaySets.Count:N0} 显示集 / EpochStart {epochs:N0} / PDS {pdsSegments:N0}"
                              + (paletteOnly > 0 ? $" / 纯调色板更新 {paletteOnly:N0}" : ""));
                sb.AppendLine($"输出：{Path.GetFileName(dst)}  {dstLen:N0} 字节"
                              + (srcLen == dstLen ? "（与输入长度相同）" : "  ⚠ 长度不同"));
                sb.AppendLine($"参数：参考白 {opt.ReferenceWhiteNits:0.##} nits / 容器峰值 {opt.PeakNits:0.##} nits / "
                              + $"输出矩阵 {(opt.UseBt2020 ? "BT.2020" : "BT.709")} + PQ / SDR 反 gamma {opt.Gamma:0.##}");
                sb.AppendLine($"源矩阵：{(use601 ? "BT.601" : "BT.709")}"
                              + $"（{(height > 0 ? $"PCS 高度 {height}" : "未找到 PCS，按 BT.709 兜底")}；"
                              + "SubtitleEdit 规则：高度 < 720 → BT.601）");
                sb.AppendLine($"统计：调色板项 {r.Entries:N0} / 转换 {r.Converted:N0} / 透明保留 {r.Entries - r.Converted:N0}"
                              + $" / 限幅 {r.Clamped:N0}");
                foreach (var line in PgsHdrPalette.DescribePaletteChange(srcBytes, dstBytes)) sb.AppendLine(line);

                sb.AppendLine("结构不变性（字节级对比）：");
                sb.AppendLine($"  长度：{srcLen:N0} → {dstLen:N0}  {(diff.SameLength ? "✓" : "✗")}");
                sb.AppendLine($"  段数：{diff.SourceSegments:N0} → {diff.OutputSegments:N0}"
                              + $"  {(diff.SourceSegments == diff.OutputSegments ? "✓" : "✗")}"
                              + "（段头 PTS/DTS/type/len 逐字节一致）");
                sb.AppendLine($"  PDS：{diff.PdsSegments:N0} 个 / 条目 {diff.PaletteEntries:N0}  "
                              + $"调色板以外变化 {diff.ChangedOtherBytes:N0} 字节 {(diff.ChangedOtherBytes == 0 ? "✓" : "✗")}");
                sb.AppendLine($"  ODS 载荷：{diff.OdsPayloadBytes:N0} 字节逐字节相同 ✓");
                sb.AppendLine($"  变化：{diff.ChangedEntries:N0} 个条目 / {diff.ChangedColorBytes:N0} 个颜色字节（仅 Y/Cr/Cb）");
                sb.AppendLine($"  结论：{(diff.Ok ? "只改调色板颜色字节，结构 / PTS / ODS / alpha 全部未变 ✓" : "✗ 结构被破坏")}");

                if (doc.Warnings.Count > 0)
                {
                    sb.AppendLine($"输入解析警告（{doc.Warnings.Count:N0}）：");
                    foreach (var w in doc.Warnings.Take(10)) sb.AppendLine("  ⚠ " + w);
                }
                if (r.Warnings.Count > 0)
                {
                    sb.AppendLine("转换警告：");
                    foreach (var w in r.Warnings) sb.AppendLine("  ⚠ " + w);
                }

                if (logLines.Count > 0)
                {
                    sb.AppendLine("过程：");
                    foreach (var line in logLines) sb.AppendLine("  " + line);
                }
                sb.AppendLine($"用时 {sw.Elapsed.TotalSeconds:F2}s");
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR: " + ex.Message);
                exit = 2;
            }

            var text = sb.ToString();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(text);
            WriteReport(e.Args[3], text);
            Shutdown(exit);
            return;
        }

        // 界面构建流程的等价入口（用于自动化测试）
        // 1=源BDMV 2=输出根 3=playlist 4=clip 5=删除PID(逗号)
        // 6=sup 7=supPid 8=supLang 9=supDelay 10=audio 11=audioPid 12=audioLang 13=audioDelay
        if (e.Args.Length >= 2 && e.Args[0] == "--guibuild")
        {
            var L = File.ReadAllLines(e.Args[1]);
            var o = new BuildRunner.Options
            {
                SourceBdmv = L[0],
                OutputRoot = L[1],
                PlaylistFile = L[2],
                Clip = L[3],
                Remove = new HashSet<ushort>(L[4].Split(',', StringSplitOptions.RemoveEmptyEntries)
                                              .Select(x => Convert.ToUInt16(x.Trim(), 16))),
                Tracks = new List<TrackSpec>(),
                Log = s => { Console.Error.WriteLine(s); RunLog.Append(s); },
            };
            if (L.Length > 5 && !string.IsNullOrWhiteSpace(L[5]))
                o.Tracks.Add(new TrackSpec
                {
                    Kind = TrackKind.Subtitle,
                    Path = L[5],
                    Pid = Convert.ToUInt16(L[6], 16),
                    Language = L[7],
                    DelayMs = int.Parse(L[8]),
                });
            if (L.Length > 9 && !string.IsNullOrWhiteSpace(L[9]))
                o.Tracks.Add(new TrackSpec
                {
                    Kind = TrackKind.Audio,
                    Path = L[9],
                    Pid = Convert.ToUInt16(L[10], 16),
                    Language = L[11],
                    DelayMs = int.Parse(L[12]),
                });
            // 第 14 行 = 1 时走 3D 双路注入（界面勾选「3D 双路注入」的等价入口）
            if (L.Length > 13 && L[13].Trim() == "1") o.Dual3D = true;
            var gr = BuildRunner.Run(o);
            Console.Error.WriteLine(gr.Ok ? "== guibuild 完成 : " + gr.Summary + " =="
                                          : "== guibuild 失败 : " + gr.Summary + " ==");
            Shutdown(gr.Ok ? 0 : 2);
            return;
        }

        // EP_map 扫描对拍： BDTool.exe --epscan <m2ts> <clpi> <报告> [视频PID]
        // 对拍口径（P9.3 精度复检）：
        //   · 包号（SPN）：逐条按 SPN 配对，统计完全一致的条数——这是"重建 EP_map 是否精确"的硬判据；
        //   · PTS：EP_map 的 PTS 按规范只有 512 tick 精度（coarse 14 位 + fine 11 位，低 9 位被截断），
        //     所以"精确相等"本来就只有少数条目，正确判据是差值落在 [0,511] tick；
        //   · 条目数：EP_map 只登记作者选择的入口点，不保证覆盖全部 IDR，条目数差异单独报告。
        // 视频 PID：不再硬编码 0x1011。优先级 = 命令行第 5 个参数（十六进制，可选覆盖）＞
        //   CLPI 的 ProgramInfo（视频编码流）/ CPI（EP_stream_type=1）；两处都找不到时明确报错（退出码 2），
        //   绝不回退 0x1011 去扫一条可能不存在的流。
        if (e.Args.Length >= 4 && e.Args[0] == "--epscan")
        {
            var sb = new StringBuilder();
            int exit = 0;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var m2tsPath = e.Args[1];
                var clpiPath = e.Args[2];

                // ---- 解析 CLPI（ProgramInfo 里的视频流 + EP_map 流 PID）
                ClpiFile.Model? clpiModel = null;
                string? clpiError = null;
                try { clpiModel = ClpiFile.Parse(clpiPath); }
                catch (Exception ex) { clpiError = ex.Message; }
                var clpiVideoPids = clpiModel?.VideoPids() ?? Array.Empty<ushort>();
                ushort epMapPid = 0;
                int epMapStreamIndex = 0;
                if (clpiModel != null)
                {
                    for (int i = 0; i < clpiModel.Cpi.Count; i++)
                    {
                        if (clpiModel.Cpi[i].EpStreamType != 1) continue;
                        epMapPid = clpiModel.Cpi[i].Pid;
                        epMapStreamIndex = i;
                        break;
                    }
                }

                // ---- 确定扫描用的视频 PID
                ushort videoPid;
                string pidSource;
                if (e.Args.Length >= 5 && !string.IsNullOrWhiteSpace(e.Args[4]))
                {
                    var text = e.Args[4].Trim();
                    if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
                    if (!ushort.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out videoPid)
                        || videoPid == 0 || videoPid > 0x1FFF)
                        throw new InvalidDataException(
                            $"--epscan 的第 5 个参数“{e.Args[4]}”不是合法的 TS PID（十六进制 1..1FFF，例如 1011 / 1100）");
                    pidSource = "命令行参数";
                    if (epMapPid != 0 && epMapPid != videoPid)
                        sb.AppendLine($"警告 : 命令行视频 PID 0x{videoPid:X4} ≠ CLPI EP_map 首条流的 PID 0x{epMapPid:X4}，对拍的是两条不同的流");
                }
                else if (clpiError != null)
                {
                    throw new InvalidDataException(
                        $"无法从 CLPI 自动识别视频 PID：CLPI 解析失败（{clpiError}）。"
                        + "可在命令行第 5 个参数显式指定视频 PID（十六进制）。");
                }
                else if (clpiVideoPids.Length == 0)
                {
                    throw new InvalidDataException(
                        $"无法从 CLPI 自动识别视频 PID：ProgramInfo 里没有视频编码流，CPI 里也没有 EP_stream_type=1 的流（{clpiPath}）。"
                        + "可在命令行第 5 个参数显式指定视频 PID（十六进制）。");
                }
                else
                {
                    videoPid = epMapPid != 0 && clpiVideoPids.Contains(epMapPid) ? epMapPid : clpiVideoPids[0];
                    pidSource = "CLPI ProgramInfo" + (videoPid == epMapPid ? "（EP_map 首条流）" : "");
                }

                var idrs = EpScan.Scan(m2tsPath, videoPid);
                double scanSec = sw.Elapsed.TotalSeconds;
                var clpi = EpScan.ReadClpiEntries(clpiPath, epMapStreamIndex);

                sb.AppendLine("== EP_map 扫描对拍 ==");
                sb.AppendLine($"m2ts : {m2tsPath}");
                sb.AppendLine($"clpi : {clpiPath}");
                sb.AppendLine($"视频 PID: 0x{videoPid:X4}（来源：{pidSource}）"
                              + (clpiVideoPids.Length > 1
                                  ? $"；CLPI 里共 {clpiVideoPids.Length} 条视频 PID：{string.Join("、", clpiVideoPids.Select(x => $"0x{x:X4}"))}"
                                  : ""));
                sb.AppendLine($"EP_map : 流 #{epMapStreamIndex}"
                              + (epMapPid != 0 ? $"（PID 0x{epMapPid:X4}）" : "（CLPI 里没找到视频 EP_map 流）"));
                sb.AppendLine($"扫描 : 入口点 {idrs.Count:N0} 条（H.264：IDR + 非 IDR I 帧；HEVC：IRAP；MPEG-2：I 帧；VC-1：I 帧），耗时 {scanSec:F1}s");
                if (idrs.Count == 0)
                    sb.AppendLine($"警告 : PID 0x{videoPid:X4} 里没有扫到入口点——请确认该 PID 是视频流（可用 --pidscan 看实际 PID）");
                if (idrs.Count > 0)
                {
                    sb.AppendLine($"首条 : PTS={idrs[0].Pts}（{idrs[0].Pts / 90000.0:F3}s）SPN={idrs[0].Spn}");
                    sb.AppendLine($"末条 : PTS={idrs[^1].Pts}（{idrs[^1].Pts / 90000.0:F3}s）SPN={idrs[^1].Spn}");
                }
                sb.AppendLine($"CLPI : EP_map 细条目 {clpi.Count:N0} 条");

                // ---- 按 SPN 配对 ----
                var bySpn = new Dictionary<long, long>(idrs.Count);
                foreach (var x in idrs) bySpn[x.Spn] = x.Pts;
                var epSpnSet = new HashSet<long>(clpi.Count);
                foreach (var (_, sp) in clpi) epSpnSet.Add(sp);

                int spnSame = 0, spnLost = 0;
                var deltaList = new List<long>(clpi.Count);
                int exactPts = 0, inWindow = 0, belowZero = 0;
                var lostSample = new List<string>();
                foreach (var (p, sp) in clpi)
                {
                    if (!bySpn.TryGetValue(sp, out var ourPts)) { spnLost++; if (lostSample.Count < 5) lostSample.Add($"PTS={p} SPN={sp}"); continue; }
                    spnSame++;
                    long d = ourPts - p;
                    deltaList.Add(d);
                    if (d == 0) exactPts++;
                    if (d < 0) belowZero++;
                    if (d >= 0 && d <= 511) inWindow++;
                }
                var extras = idrs.Where(x => !epSpnSet.Contains(x.Spn)).ToList();

                sb.AppendLine($"包号 : 一致 {spnSame:N0} / {clpi.Count:N0}" + (spnSame == clpi.Count ? " ✓（逐包扫描与 EP_map 的 SPN 完全一致）" : $"（不一致 {spnLost:N0} 条）"));
                if (lostSample.Count > 0) sb.AppendLine("       找不到同 SPN 的条目：" + string.Join("；", lostSample));
                if (deltaList.Count > 0)
                {
                    sb.AppendLine($"PTS  : 差值 [0,511] tick 的 {inWindow:N0} / {deltaList.Count:N0}"
                                + (inWindow == deltaList.Count ? " ✓（EP_map 固有 512 tick 截断，不是偏差）" : "（有超出量化窗口的条目，需检查）"));
                    sb.AppendLine($"       精确相等 {exactPts:N0} 条；差<0 的 {belowZero:N0} 条；差值 min={deltaList.Min()} max={deltaList.Max()}");
                }
                sb.AppendLine($"条目 : 扫描 {idrs.Count:N0} 条 vs EP_map {clpi.Count:N0} 条（差 {idrs.Count - clpi.Count:+#,0;-#,0;0}）"
                            + (extras.Count > 0 ? $"——扫描到但 EP_map 未登记的入口点 {extras.Count:N0} 条" : ""));
                if (extras.Count > 0)
                {
                    sb.AppendLine("       说明：EP_map 是作者选择的入口点集合，允许少于 IDR 总数；重建时按原 EP_map 的条目集合重算 SPN。");
                    sb.AppendLine("       未登记入口点前 10 条：" + string.Join("、", extras.Take(10).Select(x => $"{x.Pts}({x.Pts / 90000.0:F3}s)/SPN={x.Spn}")));
                }

                // ---- 抽样 10 条：(我们的 PTS, SPN) vs (CLPI 的 PTS, SPN) ----
                if (clpi.Count > 0)
                {
                    sb.AppendLine("");
                    sb.AppendLine("抽样对照（按 EP_map 条目抽样；同 SPN 的扫描条目作为对照）：");
                    sb.AppendLine("  #    我们的 PTS      我们的 SPN      CLPI PTS        CLPI SPN   PTS 差");
                    var picked = new List<int>();
                    foreach (var idx in new[] { 0, 1, 2, clpi.Count / 8, clpi.Count / 4, 3 * clpi.Count / 8,
                                                clpi.Count / 2, 5 * clpi.Count / 8, 3 * clpi.Count / 4, clpi.Count - 1 })
                        if (idx >= 0 && idx < clpi.Count && !picked.Contains(idx)) picked.Add(idx);
                    foreach (var idx in picked)
                    {
                        var (p, sp) = clpi[idx];
                        string ourPts = bySpn.TryGetValue(sp, out var v) ? v.ToString() : "（缺）";
                        string d = bySpn.TryGetValue(sp, out var v2) ? (v2 - p).ToString() : "-";
                        sb.AppendLine($"  {idx,-5} {ourPts,-16} {sp,-15} {p,-15} {sp,-9} {d}");
                    }
                }

                // ---- 结论 ----
                sb.AppendLine("");
                bool spnAll = spnSame == clpi.Count && clpi.Count > 0;
                bool ptsQuant = deltaList.Count > 0 && inWindow == deltaList.Count;
                sb.AppendLine(spnAll && ptsQuant
                    ? "结论：EP_map 可精确重建（SPN 全部一致；PTS 差异仅为规范规定的 512 tick 量化精度）。"
                    : "结论：存在需要检查的条目（见上），若为重建后的 CLPI，请确认对拍的是同一份 m2ts。");

                try
                {
                    File.WriteAllLines(e.Args[3] + ".idr.txt", idrs.Select(x => x.Pts.ToString()));
                    File.WriteAllLines(e.Args[3] + ".clpi.txt", clpi.Select(x => x.Pts.ToString()));
                }
                catch { }
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR: " + ex);
                exit = 2;
            }
            WriteReport(e.Args[3], sb.ToString());
            Shutdown(exit);
            return;
        }

        // 多轨应用： BDTool.exe --apply2 <任务文件>
        // KEY=value：SRC_M2TS DST_M2TS SRC_MPLS DST_MPLS SRC_CLPI DST_CLPI
        //           REMOVE=12A1,12A2   SUB=pid|lang|delay|path   AUD=pid|lang|delay|path   REPORT=path
        //           OVERWRITE=1（允许覆盖已存在的 DST，默认禁止）
        // 默认开启正确性护栏：源盘/空间/输出预检（不过则中止，退出码 2）+ 注入后自检（只报告）
        if (e.Args.Length >= 2 && e.Args[0] == "--apply2")
        {
            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var subs = new List<string>();
            var auds = new List<string>();
            var audPairs = new List<string>();
            foreach (var line in File.ReadAllLines(e.Args[1]))
            {
                int i = line.IndexOf('=');
                if (i <= 0) continue;
                var key = line[..i].Trim();
                var val = line[(i + 1)..];
                if (key.Equals("SUB", StringComparison.OrdinalIgnoreCase)) subs.Add(val);
                else if (key.Equals("AUD", StringComparison.OrdinalIgnoreCase)) auds.Add(val);
                else if (key.Equals("AUDPAIR", StringComparison.OrdinalIgnoreCase)) audPairs.Add(val);
                else kv[key] = val;
            }

            var sb = new StringBuilder();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var selfCheckFails = new List<string>();
            bool selfChecked = false;
            bool rolledBack = false;
            var tx = new FileTransaction();
            InjectGuard.SelfCheckResult? selfCheckRes = null;
            var newPids = new List<ushort>();
            ushort pmtPid = 0x0100;
            long pmtPacketDelta = 0;
            int coreCheckFailCount = 0;
            int exitCode = 0;
            try
            {
                void Say(string s) => sb.AppendLine(s);
                void Abort(string s) { Say("✗ " + s); throw new InjectGuard.GuardAbortException(s); }
                string Signed(long v) => v >= 0 ? "+" + v.ToString("N0") : v.ToString("N0");

                // TrueHD 的 PMT ES_info 形态：THD_ATMOS=1 强制 12 字节（Atmos 盘实测形态）、=auto 按 major sync
                // 的 substream 数自动判定（tsMuxer：substreams==4 → Atmos）、缺省/0 保持 11 字节（既有行为）。
                // 只对 TrueHD / TrueHD+AC-3 轨生效。
                int thdAtmosMode = 0;
                if (kv.TryGetValue("THD_ATMOS", out var thdAtmosVal))
                {
                    var tv = thdAtmosVal.Trim();
                    if (tv == "1" || tv.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || tv.Equals("atmos", StringComparison.OrdinalIgnoreCase))
                        thdAtmosMode = 1;
                    else if (tv.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        thdAtmosMode = 2;
                    else if (tv == "0" || tv.Equals("false", StringComparison.OrdinalIgnoreCase))
                        thdAtmosMode = 0;
                    else
                        Abort($"[预检] THD_ATMOS 的值 \"{thdAtmosVal}\" 非法（只能是 1 / 0 / auto）");
                }
                if (thdAtmosMode != 0)
                    Say($"[预检] TrueHD PMT ES_info：{(thdAtmosMode == 1 ? "强制 12 字节（Atmos）" : "按 substream 数自动判定（auto）")}");

                // 必需字段 + OVERWRITE（缺字段不再落到 KeyNotFoundException，直接给明确中止原因）
                foreach (var key in new[] { "SRC_M2TS", "DST_M2TS", "SRC_MPLS", "DST_MPLS", "SRC_CLPI", "DST_CLPI" })
                    if (!kv.TryGetValue(key, out var kvv) || string.IsNullOrWhiteSpace(kvv))
                        Abort($"[预检] 作业文件缺少 {key}");
                var overwrite = kv.TryGetValue("OVERWRITE", out var ow)
                                && (ow.Trim() == "1" || ow.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));

                var remove = new HashSet<ushort>();
                if (kv.TryGetValue("REMOVE", out var rmv) && !string.IsNullOrWhiteSpace(rmv))
                    foreach (var s in rmv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        remove.Add(Convert.ToUInt16(s, 16));

                int piIndex = kv.TryGetValue("PI", out var pv) && int.TryParse(pv, out var pn) ? pn : 0;
                {
                    var chk = MplsParser.Parse(kv["SRC_MPLS"]);
                    if (piIndex < 0 || piIndex >= chk.PlayItems.Count)
                        throw new InvalidDataException(
                            $"PlayItem 序号 {piIndex + 1} 超出范围（该播放列表共 {chk.PlayItems.Count} 段）");
                }

                // ==== 多角度守卫（放在读取任何码流之前）：STN 由所有角度共享、各角度 clip 不同 → 直接拒绝 ====
                InjectGuard.CheckNoMultiAngle(kv["SRC_MPLS"], Say, piIndex);
                var specs = new List<TrackSpec>();
                foreach (var s in subs)
                {
                    var f = s.Split('|');
                    specs.Add(new TrackSpec
                    {
                        Kind = TrackKind.Subtitle,
                        Pid = Convert.ToUInt16(f[0], 16),
                        Language = f.Length > 1 ? f[1] : "zho",
                        DelayMs = f.Length > 2 && int.TryParse(f[2], out var d) ? d : 0,
                        Path = f.Length > 3 ? f[3] : "",
                    });
                }
                foreach (var s in auds)
                {
                    var f = s.Split('|');
                    specs.Add(new TrackSpec
                    {
                        Kind = TrackKind.Audio,
                        Pid = Convert.ToUInt16(f[0], 16),
                        Language = f.Length > 1 ? f[1] : "zho",
                        DelayMs = f.Length > 2 && int.TryParse(f[2], out var d) ? d : 0,
                        Path = f.Length > 3 ? f[3] : "",
                        ThdAtmosMode = thdAtmosMode,
                    });
                }
                foreach (var s in audPairs)
                {
                    // AUDPAIR=<PID>|<语言>|<延迟ms>|<TrueHD路径>|<AC3路径>
                    var f = s.Split('|', 5);
                    if (f.Length < 5)
                        throw new InvalidDataException($"AUDPAIR 字段不足 5 段（PID|语言|延迟ms|TrueHD路径|AC3路径）：{s}");
                    specs.Add(new TrackSpec
                    {
                        Kind = TrackKind.AudioPairThdAc3,
                        Pid = Convert.ToUInt16(f[0].Trim(), 16),
                        Language = f[1].Trim().Length > 0 ? f[1].Trim() : "zho",
                        DelayMs = int.TryParse(f[2].Trim(), out var pd) ? pd : 0,
                        Path = f[3].Trim(),
                        Path2 = f[4].Trim(),
                    });
                }

                // 基准 PTS：主视频第一个 PES（取作业文件指定的那个 PlayItem，与 SRC_M2TS 对应）
                var srcMpls = kv["SRC_MPLS"];
                var pl0 = MplsParser.Parse(srcMpls);
                var pi0 = piIndex < pl0.PlayItems.Count ? pl0.PlayItems[piIndex] : pl0.PlayItems[0];
                var vp = pi0.Streams.FirstOrDefault(x => x.Kind == "主视频");
                long basePts = vp != null ? M2tsProbe.FirstPesPts(kv["SRC_M2TS"], vp.Pid) : -1;
                if (basePts < 0) basePts = 180000;

                // 排期位移：部分盘 clip 内 PTS 基准很大（实测本盘首视频 PES PTS = 377,910,000），
                // PES 的 PTS×300 与源首包 ATS 之间会差整数个 30 位 ATS 回绕周期（2^30 tick ≈ 39.8 s）。
                // 不校正时新字幕/音轨的插入排期（Due）全部落在源 ATS 之后：时间轴内前半段的内容
                // 被推进片尾、后半段永远不入队（播放器里字幕轨存在但不出字）。这里实测
                // 「首视频 PES 的 (ATS, PTS)」锚点算出位移；同一回绕周期时位移为 0，输出逐字节不变。
                var align = ClipPtAlignment.Compute(kv["SRC_M2TS"], vp?.Pid ?? 0);

                // ==== 正确性护栏 1-3：预检（任何一项不过直接中止，不产出任何输出文件） ====
                var srcM2ts = kv["SRC_M2TS"];
                var dstM2ts = kv["DST_M2TS"];
                long addedBytes = 0;
                foreach (var t in specs)
                {
                    if (!string.IsNullOrEmpty(t.Path) && File.Exists(t.Path))
                        addedBytes += new FileInfo(t.Path).Length;
                    if (!string.IsNullOrEmpty(t.Path2) && File.Exists(t.Path2))
                        addedBytes += new FileInfo(t.Path2).Length;
                }
                InjectGuard.CheckSourceClip(srcM2ts, kv["SRC_CLPI"], Say);
                InjectGuard.CheckOutputSpace(srcM2ts, dstM2ts, addedBytes, Say);
                InjectGuard.CheckOutputTarget(srcM2ts, dstM2ts, overwrite, Say);

                sb.AppendLine($"轨道 {specs.Count} 条（字幕 {subs.Count} / 音轨 {auds.Count} / 双子流 {audPairs.Count}），"
                              + $"删除 {remove.Count} 条，PI#{piIndex + 1}，基准 PTS {basePts}");
                sb.AppendLine($"排期对齐：{align.Text}");
                foreach (var t in specs)
                    sb.AppendLine($"  0x{t.Pid:X4} {t.Kind} {Path.GetFileName(t.Path)}"
                                  + (t.Kind == TrackKind.AudioPairThdAc3 ? $" + {Path.GetFileName(t.Path2)}" : "")
                                  + $" lang={t.Language} delay={t.DelayMs}");

                // ==== 多角度守卫：已在读取码流之前于上方完成（直接拒绝多角度盘） ====

                // PMT PID：从源 CLPI 的 ProgramInfo 读（读不到回退 0x0100），不再硬编码
                pmtPid = ClpiFile.ReadPmtPid(kv["SRC_CLPI"]);
                sb.AppendLine($"[预检] PMT PID = 0x{pmtPid:X4}（来自源 CLPI 的 ProgramInfo）");

                // 输出路径防呆：DST 的 m2ts / MPLS / CLPI 都不能指向源文件
                foreach (var pair in new[] { ("SRC_M2TS", "DST_M2TS"), ("SRC_MPLS", "DST_MPLS"), ("SRC_CLPI", "DST_CLPI") })
                {
                    if (string.Equals(Path.GetFullPath(kv[pair.Item1]), Path.GetFullPath(kv[pair.Item2]),
                                      StringComparison.OrdinalIgnoreCase))
                        Abort($"[预检] {pair.Item2} 与 {pair.Item1} 是同一个文件——绝不能覆盖源文件");
                }

                newPids = specs.Select(x => x.Pid).Distinct().ToList();
                string? dstM2tsStage = null;
                string? dstMplsStage = null;
                string? dstClpiStage = null;

                if (specs.Count == 0 && remove.Count == 0)
                    Abort("[预检] 没有指定任何要新增/删除的流——无事可做");

                if (specs.Count > 0 || remove.Count > 0)
                {
                    dstM2tsStage = tx.Stage(dstM2ts);
                    var r = M2tsSplicer.Splice(srcM2ts, dstM2tsStage, pmtPid, remove, specs, basePts, align.DueShiftPts);
                    sb.AppendLine(r.Message);
                    if (r.PmtSectionsParsed == 0)
                        Abort("[注入] 源里没有解析到 PMT，PMT 未同步——拒绝输出坏盘");

                    // ==== 正确性护栏 4：注入后自检（写 MPLS/CLPI 之前；只报告，不中止） ====
                    selfChecked = true;
                    long srcPkts = InjectGuard.CountPackets(srcM2ts);
                    long outPkts = InjectGuard.CountPackets(dstM2tsStage!);
                    Say($"[注入] 完成 {outPkts:N0} 包（{Signed(outPkts - srcPkts)}）");
                    selfCheckRes = InjectGuard.SelfCheckEx(srcM2ts, dstM2tsStage!, srcPkts,
                        r.InsertedPackets, r.RemovedPackets, newPids, remove, Say,
                        pmtPid, r.PmtPacketDelta);
                    selfCheckFails = selfCheckRes.Fails;
                    coreCheckFailCount = selfCheckRes.Fails.Count;
                    pmtPacketDelta = r.PmtPacketDelta;

                    // ==== 正确性护栏 4b：TrueHD 专项校验闭环（PES 结构 / major sync CRC / 源 AU 逐字节 / ffprobe）====
                    // 只报告、不中止：结构错误也只是让自检未通过（成品保留供分析）。
                    var thdTracks = specs
                        .Where(t => !string.IsNullOrEmpty(t.Path) && File.Exists(t.Path)
                                    && (t.Kind == TrackKind.AudioPairThdAc3
                                        || (t.Kind == TrackKind.Audio && TrueHdFile.LooksLikeTrueHd(t.Path))))
                        .Select(t => (t.Pid, t.Path))
                        .ToList();
                    if (thdTracks.Count > 0)
                        selfCheckFails.AddRange(InjectGuard.VerifyTrueHd(dstM2tsStage!, thdTracks, Say));
                }
                sb.AppendLine($"重封装耗时 {sw.Elapsed.TotalSeconds:F1}s");

                // MPLS / CLPI 链式补丁（全部先写临时名；EP 重建 + PMT/STN 复核通过后才统一提交）
                dstMplsStage = tx.Stage(kv["DST_MPLS"]);
                dstClpiStage = tx.Stage(kv["DST_CLPI"]);
                var temps = new List<string>();
                string mplsCur = kv["SRC_MPLS"];
                string clpiCur = kv["SRC_CLPI"];
                if (remove.Count > 0)
                {
                    var t = kv["DST_MPLS"] + ".r";
                    temps.Add(t);
                    sb.AppendLine(BdmvWriter.RemoveFromMpls(mplsCur, t, remove, piIndex));
                    mplsCur = t;
                    var c = kv["DST_CLPI"] + ".r";
                    temps.Add(c);
                    sb.AppendLine(BdmvWriter.RemoveFromClpi(clpiCur, c, remove));
                    clpiCur = c;
                }
                int idx = 0;
                foreach (var t in specs)
                {
                    idx++;
                    if (t.Kind == TrackKind.Subtitle)
                    {
                        var m = kv["DST_MPLS"] + $".s{idx}";
                        temps.Add(m);
                        sb.AppendLine(BdmvWriter.AppendPgToMpls(mplsCur, m, t.Pid, t.Language, piIndex));
                        mplsCur = m;
                        var c = kv["DST_CLPI"] + $".s{idx}";
                        temps.Add(c);
                        sb.AppendLine(BdmvWriter.AppendPgToClpi(clpiCur, c, t.Pid, t.Language));
                        clpiCur = c;
                    }
                    else
                    {
                        int ch = 2, sr = 48000;
                        byte coding;
                        if (t.Kind == TrackKind.AudioPairThdAc3)
                        {
                            // TrueHD + AC-3 伴轨：盘结构里仍是一条 0x83 音轨（fmt 0x31 立体声 / 0x61 多声道）
                            var h = TrueHdFile.Load(t.Path);
                            var a = Ac3File.LoadStreaming(t.Path2);
                            ch = h.Channels;
                            sr = h.SampleRate;
                            coding = 0x83;
                            sb.AppendLine($"  TrueHD+AC-3 双子流: THD {h.Frames.Count:N0} 帧（{h.SampleRate}Hz / {h.Channels}ch / {h.BitDepth}bit，"
                                          + $"{h.DurationText}，PTS 步进 {h.Step90k}）+ AC-3 {a.Frames.Count:N0} 帧"
                                          + $"（{a.SampleRate}Hz / {a.Channels}ch / {a.BitrateKbps} kbps）");
                        }
                        else if (TrueHdFile.LooksLikeTrueHd(t.Path))
                        {
                            // TrueHD / MLP：STN 与 ProgramInfo 都用 coding 0x83（零售盘实测）
                            var h = TrueHdFile.Load(t.Path);
                            ch = h.Channels;
                            sr = h.SampleRate;
                            coding = 0x83;
                            sb.AppendLine($"  TrueHD: {h.Frames.Count:N0} 帧，{h.SampleRate}Hz / {h.Channels}ch / {h.BitDepth}bit，"
                                          + $"{h.DurationText}，major sync {h.MajorSyncFrames:N0}，PTS 步进 {h.Step90k} tick");
                        }
                        else if (DtsFile.LooksLikeDts(t.Path))
                        {
                            var d = DtsFile.Load(t.Path);
                            ch = d.Channels;
                            sr = d.SampleRate;
                            // DTS-HD MA / HRA 在 STN、ProgramInfo 里都用独立 coding type（0x86 / 0x85）
                            coding = d.IsDtsHd ? (d.HasXll ? (byte)0x86 : (byte)0x85) : (byte)0x82;
                        }
                        else if (LpcmFile.LooksLikeLpcm(t.Path))
                        {
                            // LPCM（stream_type 0x80）：WAV → 5ms 帧 + 4 字节帧头，PES 0xBD
                            var lp = LpcmFile.Load(t.Path);
                            ch = lp.Channels;
                            sr = lp.SampleRate;
                            coding = 0x80;
                            sb.AppendLine($"  LPCM: {lp.FrameCount:N0} 个 5ms 帧（{lp.FormatText}，{lp.DurationText}）");
                            // 20bit / 7-8 声道没有零售真盘样本：报告里明确提示试听关键段落（提示级，不阻断）
                            foreach (var w in lp.UnverifiedWarnings)
                                sb.AppendLine("  " + w);
                        }
                        else if (Eac3File.LooksLikeEac3(t.Path)) { var ea = Eac3File.Load(t.Path); ch = ea.Channels; sr = ea.SampleRate; coding = 0x84; }
                        else { var a = Ac3File.Load(t.Path); ch = a.Channels; sr = a.SampleRate; coding = 0x81; }

                        var m = kv["DST_MPLS"] + $".a{idx}";
                        temps.Add(m);
                        sb.AppendLine(BdmvWriter.AppendAudioToMpls(mplsCur, m, t.Pid, t.Language, ch, sr, coding, piIndex));
                        mplsCur = m;
                        var c = kv["DST_CLPI"] + $".a{idx}";
                        temps.Add(c);
                        sb.AppendLine(BdmvWriter.AppendAudioToClpi(clpiCur, c, t.Pid, t.Language, ch, sr, coding));
                        clpiCur = c;
                    }
                }
                File.Copy(mplsCur, dstMplsStage, true);
                File.Copy(clpiCur, dstClpiStage, true);
                foreach (var t in temps) if (File.Exists(t)) File.Delete(t);

                // EP_map 重建（先写临时文件，重建自检通过后才覆盖 stage 里的 CLPI）
                sb.AppendLine("== EP_map 重建 ==");
                {
                    var t = dstClpiStage + ".e";
                    var plv = MplsParser.Parse(dstMplsStage);
                    var vids = plv.PlayItems[0].Streams
                        .Where(x => x.Kind == "主视频" || x.Kind == "DV 增强层")
                        .Select(x => x.Pid).Distinct().ToArray();
                    var swScan = System.Diagnostics.Stopwatch.StartNew();
                    var scanEx = EpScan.ScanEx(dstM2tsStage!, vids.Length > 0 ? vids : new ushort[] { 0x1011 });
                    sb.AppendLine($"扫描 {string.Join(",", vids.Select(x => $"0x{x:X4}"))}，耗时 {swScan.Elapsed.TotalSeconds:F1}s");
                    foreach (var x in scanEx.Entries) sb.AppendLine($"  PID 0x{x.Key:X4}: {x.Value.Count} 个 IRAP");
                    long newTotal = InjectGuard.CountPackets(dstM2tsStage!);
                    sb.AppendLine(ClpiRebuild.Rebuild(dstClpiStage, t, scanEx, newTotal));
                    File.Copy(t, dstClpiStage, true);
                    File.Delete(t);
                }

                // ==== 硬复核：核心自检 + PMT 声明/实际 PID + PMT vs STN（任一失败 → 回滚，不落盘）====
                if (selfCheckRes == null)
                    Abort("[复核] 缺少注入后的扫描结果，无法完成 PMT 自检");
                if (coreCheckFailCount > 0)
                    Abort($"注入后核心自检未通过 {coreCheckFailCount} 项（{selfCheckRes!.Fails[0]}）——已回滚，未留下半成品");
                var pmtFails = InjectGuard.VerifyPmt(selfCheckRes!.SrcScan, selfCheckRes.DstScan, pmtPid,
                                                     newPids, remove, pmtPacketDelta, Say);
                if (pmtFails.Count > 0)
                    Abort($"PMT 自检未通过（{pmtFails[0]}）——已回滚，未留下半成品");
                var stnFails = InjectGuard.VerifyPmtVsStn(selfCheckRes.DstScan, dstMplsStage, piIndex,
                                                          newPids, remove, Say);
                if (stnFails.Count > 0)
                    Abort($"STN 自检未通过（{stnFails[0]}）——已回滚，未留下半成品");

                // ==== 事务提交：m2ts / MPLS / CLPI 一次性改名落盘 ====
                tx.Commit();
                sb.AppendLine("== 提交：m2ts / MPLS / CLPI 全部产物已一次性改名落盘 ==");

                var pl = MplsParser.Parse(kv["DST_MPLS"]);
                sb.AppendLine($"回读：{pl.PlayItems[0].Streams.Count} 轨");
                foreach (var s in pl.PlayItems[0].Streams)
                    sb.AppendLine($"  #{s.Index} 0x{s.Pid:X4} {s.Kind,-6} {s.Codec,-12} {s.Language,-4} {s.Attributes}");
            }
            catch (InjectGuard.GuardAbortException ex)
            {
                // 预检 / 硬复核中止：✗ 行已写入报告；finally 里统一回滚临时产物
                if (!string.IsNullOrWhiteSpace(ex.Message)) sb.AppendLine("== 中止原因：" + ex.Message + " ==");
                exitCode = 2;
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR: " + ex);
                exitCode = 2;
            }
            finally
            {
                // 未提交的事务一律回滚：删除全部临时产物，输出目录保持操作前状态
                if (!tx.Committed)
                {
                    tx.Rollback();
                    rolledBack = tx.StagedCount > 0 && tx.RolledBack;
                }
            }

            // 报告末尾总结行
            if (rolledBack && exitCode != 0)
            {
                sb.AppendLine("== 总结：失败，已回滚 —— 已删除全部临时产物，未留下半成品，输出目录保持操作前状态 ==");
            }
            else if (selfChecked)
            {
                sb.AppendLine(selfCheckFails.Count == 0
                    ? "== 总结：预检、注入、自检全部通过 =="
                    : $"== 总结：⚠ 自检有 {selfCheckFails.Count} 项非致命警告（TrueHD 专项校验；结构类失败已中止回滚）："
                      + string.Join("；", selfCheckFails.Take(8))
                      + (selfCheckFails.Count > 8 ? " …" : "") + " ==");
            }
            else if (exitCode != 0)
            {
                sb.AppendLine("== 总结：预检中止，未产出任何输出文件 ==");
            }

            var reportText = sb.ToString();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(reportText);
            WriteReport(kv.TryGetValue("REPORT", out var rp) ? rp : "apply2.txt", reportText);
            Shutdown(exitCode);
            return;
        }

        // 3D 双路注入： BDTool.exe --inject3d <作业文件> <报告>
        // 作业文件 KEY=value：
        //   SRC_BDMV=源BDMV   DST_BDMV=工作BDMV   MPLS=00001.mpls   PID=1206（十六进制，未写 PID 的轨道用它）
        //   SUB=pid|lang|delay|path        （可多行；pid 省略或写 0 表示用 PID= 的值）
        //   AUD=pid|lang|delay|path
        //   REMOVE=1201,1202               （可选：要删除的既有轨道 PID）
        if (e.Args.Length >= 3 && e.Args[0] == "--inject3d")
        {
            var sbJ = new StringBuilder();
            int exit = 0;
            try
            {
                var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var subLines = new List<string>();
                var audLines = new List<string>();
                var audPairLines = new List<string>();
                foreach (var line in File.ReadAllLines(e.Args[1]))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    var key = line[..i].Trim();
                    var val = line[(i + 1)..].Trim();
                    if (key.Equals("SUB", StringComparison.OrdinalIgnoreCase)) subLines.Add(val);
                    else if (key.Equals("AUD", StringComparison.OrdinalIgnoreCase)) audLines.Add(val);
                    else if (key.Equals("AUDPAIR", StringComparison.OrdinalIgnoreCase)) audPairLines.Add(val);
                    else kv[key] = val;
                }

                foreach (var key in new[] { "SRC_BDMV", "DST_BDMV", "MPLS" })
                    if (!kv.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v))
                        throw new InvalidDataException($"作业文件缺少 {key}");

                // TrueHD PMT ES_info 形态（与 --apply2 的 THD_ATMOS 同义）：1 = 12 字节（Atmos），auto = 按
                // major sync 的 substream 数判定，缺省 / 0 = 11 字节（既有行为）。
                int thdAtmosMode = 0;
                if (kv.TryGetValue("THD_ATMOS", out var thdAtmosVal))
                {
                    var tv = thdAtmosVal.Trim();
                    if (tv == "1" || tv.Equals("true", StringComparison.OrdinalIgnoreCase)
                        || tv.Equals("atmos", StringComparison.OrdinalIgnoreCase))
                        thdAtmosMode = 1;
                    else if (tv.Equals("auto", StringComparison.OrdinalIgnoreCase))
                        thdAtmosMode = 2;
                    else if (tv == "0" || tv.Equals("false", StringComparison.OrdinalIgnoreCase))
                        thdAtmosMode = 0;
                    else
                        throw new InvalidDataException($"THD_ATMOS 的值 \"{thdAtmosVal}\" 非法（只能是 1 / 0 / auto）");
                }

                ushort defaultPid = 0;
                if (kv.TryGetValue("PID", out var pidText) && !string.IsNullOrWhiteSpace(pidText))
                    defaultPid = Convert.ToUInt16(pidText.Trim(), 16);

                var remove = new HashSet<ushort>();
                if (kv.TryGetValue("REMOVE", out var rmv) && !string.IsNullOrWhiteSpace(rmv))
                    foreach (var s in rmv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        remove.Add(Convert.ToUInt16(s, 16));

                var specs = new List<TrackSpec>();
                void AddTracks(List<string> src, TrackKind kind)
                {
                    foreach (var s in src)
                    {
                        var f = s.Split(new[] { '|' }, 4);
                        var pidField = f.Length > 0 ? f[0].Trim() : "";
                        ushort pid = (pidField.Length > 0 && pidField != "0")
                            ? Convert.ToUInt16(pidField, 16)
                            : defaultPid;
                        specs.Add(new TrackSpec
                        {
                            Kind = kind,
                            Pid = pid,
                            Language = f.Length > 1 && f[1].Trim().Length > 0 ? f[1].Trim() : "zho",
                            DelayMs = f.Length > 2 && int.TryParse(f[2].Trim(), out var d) ? d : 0,
                            Path = f.Length > 3 ? f[3].Trim() : "",
                            ThdAtmosMode = thdAtmosMode,
                        });
                    }
                }
                AddTracks(subLines, TrackKind.Subtitle);
                AddTracks(audLines, TrackKind.Audio);

                // AUDPAIR=<PID>|<语言>|<延迟ms>|<TrueHD路径>|<AC3路径>（PID 省略 / 0 时用默认 PID）
                foreach (var s in audPairLines)
                {
                    var f = s.Split(new[] { '|' }, 5);
                    if (f.Length < 5)
                        throw new InvalidDataException($"AUDPAIR 字段不足 5 段（PID|语言|延迟ms|TrueHD路径|AC3路径）：{s}");
                    var pidField = f[0].Trim();
                    ushort pid = pidField.Length > 0 && pidField != "0"
                        ? Convert.ToUInt16(pidField, 16)
                        : defaultPid;
                    specs.Add(new TrackSpec
                    {
                        Kind = TrackKind.AudioPairThdAc3,
                        Pid = pid,
                        Language = f[1].Trim().Length > 0 ? f[1].Trim() : "zho",
                        DelayMs = int.TryParse(f[2].Trim(), out var pd) ? pd : 0,
                        Path = f[3].Trim(),
                        Path2 = f[4].Trim(),
                        ThdAtmosMode = thdAtmosMode,
                    });
                }

                sbJ.AppendLine("== 3D 双路注入 ==");
                sbJ.AppendLine($"源盘 BDMV : {kv["SRC_BDMV"]}");
                sbJ.AppendLine($"工作 BDMV : {kv["DST_BDMV"]}");
                sbJ.AppendLine($"播放列表  : {kv["MPLS"]}");
                sbJ.AppendLine($"默认 PID  : {(defaultPid == 0 ? "(未指定)" : $"0x{defaultPid:X4}")}");
                sbJ.AppendLine($"新增轨道  : {specs.Count} 条（字幕 {subLines.Count} / 音轨 {audLines.Count} / 双子流 {audPairLines.Count}），删除 {remove.Count} 条");
                sbJ.AppendLine();

                var result = DualPathBuilder.Build(kv["SRC_BDMV"], kv["DST_BDMV"], kv["MPLS"],
                    specs, defaultPid, remove, s => { sbJ.AppendLine(s); RunLog.Append(s); });

                sbJ.AppendLine();
                sbJ.AppendLine("== 结果汇总 ==");
                sbJ.AppendLine($"盘类型  : {(result.Is3D ? "3D 盘（检测到 SSIF，双路注入）" : "无 SSIF（只注入 m2ts 单路）")}");
                sbJ.AppendLine($"成功路径: {result.Ok} 条");
                if (result.Details.Count > 0)
                {
                    sbJ.AppendLine("明细：");
                    foreach (var d in result.Details) sbJ.AppendLine("  " + d);
                }
                if (result.Warnings.Count > 0)
                {
                    sbJ.AppendLine("警告：");
                    foreach (var w in result.Warnings) sbJ.AppendLine("  ⚠ " + w);
                }
                sbJ.AppendLine(result.Ok > 0
                    ? (result.Warnings.Count == 0
                        ? "== 总结：双路注入完成，自检全部通过 =="
                        : $"== 总结：双路注入完成，{result.Warnings.Count} 条警告（见上）==")
                    : "== 总结：没有成功注入任何路径 ==");
                exit = result.Ok > 0 ? 0 : 2;
            }
            catch (Exception ex)
            {
                sbJ.AppendLine("ERROR: " + ex);
                exit = 2;
            }

            var text = sbJ.ToString();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(text);
            WriteReport(e.Args[2], text);
            Shutdown(exit);
            return;
        }

        // 改字并回写 clip： BDTool.exe --igbuild <源clip> <对象ID> <新文字> <目标clip> <报告>
        if (e.Args.Length >= 3 && e.Args[0] == "--pidscan")
        {
            var sb = new StringBuilder();
            try
            {
                using var fs = new FileStream(e.Args[1], FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                var rec = new byte[192];
                var cnt = new Dictionary<int, long>();
                long total = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    int read = 0;
                    while (read < 192)
                    {
                        int n = fs.Read(rec, read, 192 - read);
                        if (n <= 0) { read = -1; break; }
                        read += n;
                    }
                    if (read < 192) break;
                    total++;
                    int pid = ((rec[5] & 0x1F) << 8) | rec[6];
                    cnt[pid] = cnt.TryGetValue(pid, out var v) ? v + 1 : 1;
                }
                sb.AppendLine($"总包 {total}，扫描 {sw.Elapsed.TotalSeconds:F1}s");
                foreach (var kv in cnt.OrderByDescending(k => k.Value))
                    sb.AppendLine($"  PID 0x{kv.Key:X4}: {kv.Value}");
            }
            catch (Exception ex) { sb.AppendLine("ERROR: " + ex); }
            WriteReport(e.Args[2], sb.ToString());
            Shutdown(0);
            return;
        }
        // 引用检查： BDTool.exe --refs <BDMV> <报告>
        // index.bdmv 标题 → 影片对象 / BDJO → 播放列表；自动识别 BD-J 盘（引用在 BDJO/JAR，不在 MovieObject）。
        if (e.Args.Length >= 3 && e.Args[0] == "--refs")
        {
            var sb = new StringBuilder();
            try
            {
                var r = ReferenceScan.Scan(e.Args[1]);
                sb.Append(ReferenceScan.Format(r));
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR: " + ex);
            }
            WriteReport(e.Args[2], sb.ToString());
            Shutdown(0);
            return;
        }

        // MPLS 扩展段结构 dump： BDTool.exe --mplsx <mpls> <报告>
        // 2.1 STN_table_SS（3D 二级音视频表）/ 2.2 SubPath / 3.5 HDR 静态元数据；只读诊断。
        if (e.Args.Length >= 3 && e.Args[0] == "--mplsx")
        {
            string text;
            try { text = MplsExtDump.Run(e.Args[1]); }
            catch (Exception ex) { text = "ERROR: " + ex; }
            WriteReport(e.Args[2], text.EndsWith('\n') ? text : text + Environment.NewLine);
            Shutdown(0);
            return;
        }

        // Dolby Vision 体检： BDTool.exe --dvcheck <BDMV目录> <报告> [--mpls 00001.mpls] [--deep] [--sample MB] [--at MB]
        // 盘级标记（MPLS STN 的 DV 流条目 / 视频属性 dynamic_range_type / 3.5 静态元数据 / PMT 的 DOVI descriptor）
        // + 流内 RPU（HEVC NAL 62）扫描 + 增强层（EL）一致性校验。只读；默认只抽主播放列表对应 clip 的开头
        // 32 MB（网盘/大盘友好），--deep 才整片全量。退出码：0 = 没有问题（含“无 DV”），2 = 发现错误。
        if (e.Args.Length >= 3 && e.Args[0] == "--dvcheck")
        {
            var dvOpt = new DvCheckOptions
            {
                Deep = e.Args.Skip(3).Any(a => a.Equals("--deep", StringComparison.OrdinalIgnoreCase)),
            };
            for (int i = 3; i < e.Args.Length; i++)
            {
                var a = e.Args[i];
                if (a.Equals("--mpls", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                    dvOpt.PlaylistPath = e.Args[++i];
                else if (a.StartsWith("--mpls=", StringComparison.OrdinalIgnoreCase))
                    dvOpt.PlaylistPath = a["--mpls=".Length..];
                else if (a.Equals("--sample", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length
                         && long.TryParse(e.Args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb))
                    dvOpt.SampleBytes = Math.Max(1, mb) << 20;
                else if (a.Equals("--at", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length
                         && long.TryParse(e.Args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var atMb))
                    dvOpt.StartBytes = Math.Max(0, atMb) << 20;
            }
            string textDv;
            int exitDv = 0;
            try
            {
                var dvr = DvCheck.Run(e.Args[1], dvOpt, s => Console.WriteLine(s));
                textDv = DvCheck.Format(dvr);
                if (dvr.Errors > 0 || dvr.FatalError != null) exitDv = 2;
            }
            catch (Exception ex)
            {
                textDv = "ERROR: " + ex;
                exitDv = 2;
            }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(textDv);
            WriteReport(e.Args[2], textDv.EndsWith('\n') ? textDv : textDv + Environment.NewLine);
            Shutdown(exitDv);
            return;
        }

        // 章节标记列举： BDTool.exe --marks <mpls> <报告>
        if (e.Args.Length >= 3 && e.Args[0] == "--marks")
        {
            RunMarks(e.Args[1], e.Args[2]);
            return;
        }

        // 章节标记写入： BDTool.exe --marks-set <mpls> <作业文件> <输出mpls> <报告>
        if (e.Args.Length >= 5 && e.Args[0] == "--marks-set")
        {
            RunMarksSet(e.Args[1], e.Args[2], e.Args[3], e.Args[4]);
            return;
        }

        // 章节自动生成： BDTool.exe --autochapters <m2ts> <clpi目录> <输出作业文件> <报告> [选项]
        // 黑场/静音/镜头切换 → 候选章节点 → 吸附 CLPI EP_map → 与 --marks-set 兼容的作业文件（不改盘）。
        if (e.Args.Length >= 5 && e.Args[0] == "--autochapters")
        {
            RunAutoChapters(e.Args);
            return;
        }

        // 章节自动生成并直接写回： BDTool.exe --autochapters-apply <mpls> <m2ts> <clpi目录> <报告> [选项]
        // 与 --autochapters 同一套检测/吸附算法，先把原 MPLS 备份成 .bak 再只改 PlayListMark 段，写完 --marks 回读。
        if (e.Args.Length >= 5 && e.Args[0] == "--autochapters-apply")
        {
            RunAutoChaptersApply(e.Args);
            return;
        }

        // MPLS 级无损裁切： BDTool.exe --trim <mpls> <clpi目录> <输出mpls> <片头毫秒> <片尾毫秒> <报告>
        // 只改 PlayItem 的 in_time/out_time 与 PlayListMark（不重编码、不动 CLPI/M2TS）；
        // 入点吸附到 CLPI EP_map 的 IRAP，多角度盘拒绝，写完回读自检，自检不过不落成品。
        if (e.Args.Length >= 7 && e.Args[0] == "--trim")
        {
            RunTrim(e.Args[1], e.Args[2], e.Args[3], e.Args[4], e.Args[5], e.Args[6]);
            return;
        }

        // 封装 ISO： BDTool.exe --iso <任务文件>   1=源目录 2=ISO 路径 3=卷标 4=报告
        // 成品对比： BDTool.exe --compare <原盘BDMV> <打包BDMV> <报告>
        if (e.Args.Length >= 4 && e.Args[0] == "--compare")
        {
            string text;
            try { text = CompareReport.Run(e.Args[1], e.Args[2]); }
            catch (Exception ex) { text = "ERROR: " + ex; }
            WriteReport(e.Args[3], text);
            Shutdown(0);
            return;
        }
        // SSIF 3D 叠层结构校验： BDTool.exe --ssifcheck <ssif> <同名 base m2ts> <报告> [原SSIF]
        // base 路径（主视频 / 主音轨 / 字幕）逐包对拍 188 字节 TS 包与 ATS；再检查 base/dependent 交织块交替与上限。
        // 可选第 4 个参数：给原盘 SSIF，则额外把 dependent 视图逐包（含 ATS）对拍一遍（验收重新交织的关键判据）。
        if (e.Args.Length >= 4 && e.Args[0] == "--ssifcheck")
        {
            int exit = 0;
            string text;
            try
            {
                var r = SsifCheck.Run(e.Args[1], e.Args[2], 0x1011, 0x1012,
                                      e.Args.Length >= 5 ? e.Args[4] : null);
                text = r.Report;
                if (!r.Ok) exit = 2;
            }
            catch (Exception ex)
            {
                text = "ERROR: " + ex;
                exit = 2;
            }
            WriteReport(e.Args[3], text.EndsWith('\n') ? text : text + Environment.NewLine);
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(text);
            Shutdown(exit);
            return;
        }

        // CLPI 3D 扩展块 dump / 校验： BDTool.exe --clpi3d <clpi> <报告> [ssif]
        // 解析 0x00020004 Extent_Start_Point / 0x00020005 ProgramInfo_SS / 0x00020006 CPI_SS 并做内部一致性校验；
        // 给 ssif 时与 SSIF 实际交织块表交叉校验；dependent-view CLPI 还会扫描 dependent m2ts 做重建往返对拍。
        if (e.Args.Length >= 3 && e.Args[0] == "--clpi3d")
        {
            int exit = 0;
            string text;
            try
            {
                var r = Clpi3d.Dump(e.Args[1], e.Args.Length >= 4 ? e.Args[3] : null);
                text = r.Text;
                if (r.Problems > 0) exit = 2;
            }
            catch (Exception ex)
            {
                text = "ERROR: " + ex;
                exit = 2;
            }
            WriteReport(e.Args[2], text.EndsWith('\n') ? text : text + Environment.NewLine);
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(text);
            Shutdown(exit);
            return;
        }

        // SSIF 重新交织： BDTool.exe --ssifrebuild <新base m2ts> <原SSIF> <输出SSIF> <报告> [参考SSIF]
        // 用"新 base m2ts + 原 SSIF 的 dependent 视图"按原块结构重新生成 SSIF（--inject3d 的 3D 路径就是它）。
        // 第 5 个参数给参考 SSIF 时额外做逐字节比对（未注入的原盘重新交织应与原 SSIF 完全相同，用于回归验收）。
        if (e.Args.Length >= 5 && e.Args[0] == "--ssifrebuild")
        {
            var sbS = new StringBuilder();
            int exit = 0;
            try
            {
                sbS.AppendLine("== SSIF 重新交织 ==");
                sbS.AppendLine($"新 base m2ts : {e.Args[1]}");
                sbS.AppendLine($"原 SSIF      : {e.Args[2]}");
                sbS.AppendLine($"输出 SSIF    : {e.Args[3]}");
                sbS.AppendLine();
                var swR = System.Diagnostics.Stopwatch.StartNew();
                var res = SsifRebuilder.Rebuild(e.Args[1], e.Args[2], e.Args[3],
                                                s => { sbS.AppendLine(s); RunLog.Append(s); });
                swR.Stop();
                sbS.AppendLine();
                sbS.AppendLine($"- 原 SSIF 记录数：{res.SourcePackets:N0}");
                sbS.AppendLine($"- 输出记录数    ：{res.Packets:N0} = base {res.BasePackets:N0} + dep {res.DepPackets:N0}");
                sbS.AppendLine($"- 交织块        ：base {res.BaseBlocks:N0} / dep {res.DepBlocks:N0}");
                sbS.AppendLine($"- 块最大包数    ：base {res.BaseBlockMaxPackets:N0}（原盘 {res.OrigBaseBlockMaxPackets:N0}）"
                              + $" / dep {res.DepBlockMaxPackets:N0}（原盘 {res.OrigDepBlockMaxPackets:N0}）");
                if (res.Warnings.Count > 0)
                {
                    sbS.AppendLine("- 告警：");
                    foreach (var w in res.Warnings) sbS.AppendLine("  ⚠ " + w);
                }

                // 可选：与参考 SSIF 逐字节比对（原盘回归：必须完全相同）
                if (e.Args.Length >= 6)
                {
                    sbS.AppendLine();
                    sbS.AppendLine("== 与参考 SSIF 逐字节比对 ==");
                    var (same, hashA, hashB, firstDiff) = SsifCheck.CompareFiles(e.Args[3], e.Args[5]);
                    sbS.AppendLine($"输出 SHA256 : {hashA}");
                    sbS.AppendLine($"参考 SHA256 : {hashB}");
                    sbS.AppendLine(same
                        ? "- 比对结果   ：✓ 逐字节相同（重新交织可完整复现原 SSIF）"
                        : $"- 比对结果   ：✗ 不同（首个差异 offset {firstDiff:N0}）");
                    if (!same) exit = 3;
                }
                sbS.AppendLine();
                sbS.AppendLine(exit == 0 ? "== 总结：重新交织完成 ==" : "== 总结：重新交织完成，但与参考 SSIF 不一致 ==");
            }
            catch (Exception ex)
            {
                sbS.AppendLine("ERROR: " + ex);
                exit = 2;
            }
            var textS = sbS.ToString();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(textS);
            WriteReport(e.Args[4], textS);
            Shutdown(exit);
            return;
        }

        // 盘完整性检查： BDTool.exe --verify <BDMV> <报告>
        if (e.Args.Length >= 3 && e.Args[0] == "--verify")
        {
            var sbV = new StringBuilder();
            try
            {
                var root = e.Args[1];
                var streamDir = Path.Combine(root, "STREAM");
                var clpiDir = Path.Combine(root, "CLIPINF");
                if (!Directory.Exists(streamDir)) throw new InvalidDataException("找不到 STREAM 目录");
                int ok = 0, bad = 0;
                sbV.AppendLine("检查 clip 文件长度与 CLPI 声明是否一致：");
                foreach (var clpi in Directory.GetFiles(clpiDir, "*.clpi"))
                {
                    var b = File.ReadAllBytes(clpi);
                    if (b.Length < 60) continue;
                    long declared = InjectGuard.DeclaredPacketsFrom(b);
                    var clip = Path.GetFileNameWithoutExtension(clpi);
                    var m2ts = Path.Combine(streamDir, clip + ".m2ts");
                    if (!File.Exists(m2ts)) continue;
                    long actual = InjectGuard.CountPackets(m2ts);
                    if (actual == declared) { ok++; continue; }
                    bad++;
                    double pct = declared > 0 ? (actual * 100.0 / declared) : 0;
                    sbV.AppendLine($"  ⚠ {clip}.m2ts  实际 {actual:N0} 包 / CLPI 声明 {declared:N0} 包（{pct:F1}%）");
                }
                var ssifDir = Path.Combine(streamDir, "SSIF");
                if (Directory.Exists(ssifDir))
                {
                    sbV.AppendLine("");
                    sbV.AppendLine("SSIF 3D 层：");
                    foreach (var s in Directory.GetFiles(ssifDir, "*.ssif"))
                        sbV.AppendLine($"  {Path.GetFileName(s)}  {new FileInfo(s).Length / 192:N0} 记录");
                }
                sbV.AppendLine("");
                sbV.AppendLine(bad == 0 ? $"结论：全部一致（{ok} 个 clip）" : $"结论：{bad} 个 clip 与 CLPI 不一致，{ok} 个正常 —— 文件可能被截断或替换过");
            }
            catch (Exception ex) { sbV.AppendLine("ERROR: " + ex.Message); }
            WriteReport(e.Args[2], sbV.ToString());
            Shutdown(0);
            return;
        }
        // 盘体检： BDTool.exe --check <BDMV目录> <报告> [--deep]
        // 一次汇总文件完整性 / 结构一致性 / EP_map / PMT / 3D 交织 / 扩展段 / 章节 / BACKUP / CERTIFICATE /
        // TrueHD / 盘型检查，输出人类可读的结构化结论与可执行建议；--deep = EP_map 全扫 + SSIF 逐包 + TrueHD 逐帧。
        // 退出码：0 = 没有错误（可刻盘，警告不影响播放），2 = 发现错误。
        if (e.Args.Length >= 3 && e.Args[0] == "--check")
        {
            var sbC = new StringBuilder();
            int exitC = 0;
            try
            {
                var checkOpt = new DiscCheckOptions
                {
                    Deep = e.Args.Skip(3).Any(a => a.Equals("--deep", StringComparison.OrdinalIgnoreCase)),
                };
                var checkResult = DiscCheck.Run(e.Args[1], checkOpt, s => Console.WriteLine(s));
                sbC.Append(DiscCheck.Format(checkResult));
                if (checkResult.Errors > 0) exitC = 2;
            }
            catch (Exception ex)
            {
                sbC.AppendLine("ERROR: " + ex);
                exitC = 2;
            }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(sbC.ToString());
            WriteReport(e.Args[2], sbC.ToString());
            Shutdown(exitC);
            return;
        }
        // TrueHD → AC-3 伴轨： BDTool.exe --mkac3 <输入THD> <输出AC3> <码率kbps> <报告>
        // 内部调 ffmpeg 一条命令完成“解码 TrueHD + 编码 AC-3”（不落中间 WAV）；
        // 报告给出源/输出时长、帧数、声道、采样率、码率、文件大小；失败时附 ffmpeg stderr 摘要。
        if (e.Args.Length >= 5 && e.Args[0] == "--mkac3")
        {
            int exit = 0;
            string text;
            try
            {
                if (!int.TryParse(e.Args[3], out var kbps))
                    throw new InvalidDataException($"码率参数不是整数：{e.Args[3]}");
                text = Ac3Creator.Run(e.Args[1], e.Args[2], kbps, s => Console.WriteLine(s));
            }
            catch (Ac3Creator.CreateException ex)
            {
                text = ex.Report;      // 过程与 ffmpeg stderr 摘要已写进报告（并已实时打印）
                exit = 2;
            }
            catch (Exception ex)
            {
                text = "ERROR: " + ex;
                Console.WriteLine(text);
                exit = 2;
            }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            WriteReport(e.Args[4], text.EndsWith('\n') ? text : text + Environment.NewLine);
            Shutdown(exit);
            return;
        }

        // 静音 AC-3 伴轨（不依赖 ffmpeg）： BDTool.exe --mkac3silent <输出AC3> <时长毫秒> <码率kbps> <声道数> <报告>
        // 直接合成“合法的静音 AC-3 帧”并按 32 ms/帧重复：给 TrueHD 轨做兼容占位（AUDPAIR 的 Path2），
        // 不需要解码 / 编码，因此不依赖 ffmpeg。报告给出帧数、帧长、时长、CRC 自检与 Ac3File 回读结果。
        if (e.Args.Length >= 6 && e.Args[0] == "--mkac3silent")
        {
            int exit = 0;
            string text;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (!long.TryParse(e.Args[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var durationMs))
                    throw new InvalidDataException($"时长参数不是整数毫秒：{e.Args[2]}");
                if (!int.TryParse(e.Args[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var kbps))
                    throw new InvalidDataException($"码率参数不是整数 kbps：{e.Args[3]}");
                if (!int.TryParse(e.Args[4].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chn))
                    throw new InvalidDataException($"声道数参数不是整数：{e.Args[4]}");

                var r = SilentAc3.Create(e.Args[1], durationMs, kbps, chn);
                sw.Stop();
                long bytes = new FileInfo(e.Args[1]).Length;
                int frmsizecod = SilentAc3.Frmsizecod48(kbps);
                double durationErrorMs = r.Frames * (double)SilentAc3.FrameDurationMs - durationMs;
                var sbS = new StringBuilder();
                sbS.AppendLine("== 静音 AC-3 伴轨（不依赖 ffmpeg）==");
                sbS.AppendLine($"输出    : {e.Args[1]}");
                sbS.AppendLine($"目标    : {durationMs} ms / {kbps} kbps / {chn} ch / 48000 Hz");
                sbS.AppendLine($"帧结构  : {r.FrameBytes} 字节/帧（frmsizecod={frmsizecod}，A/52 Table 5.18），1536 样本 = 32 ms");
                sbS.AppendLine($"帧数    : {r.Frames:N0}（ceil({durationMs} / 32)；理论 {durationMs / 32.0:F3} 帧）");
                sbS.AppendLine($"时长    : {SilentAc3.Hms(r.DurationSeconds)}（{r.Frames:N0} × 32 ms = {r.DurationSeconds:F3}s，"
                               + $"误差 {durationErrorMs:F0} ms < 1 帧 32 ms）");
                sbS.AppendLine($"文件    : {bytes / 1024.0 / 1024.0:F2} MB（{bytes:N0} 字节）");
                sbS.AppendLine("CRC     : CRC1 / CRC2 已按 poly 0x8005（x^16+x^15+x^2+1）逐帧复算，帧整体余数 = 0 ✓");
                sbS.AppendLine($"自检    : Ac3File 回读 {r.Frames:N0} 帧 / 48000 Hz / {r.Channels} ch / {r.BitrateKbps} kbps ✓");
                sbS.AppendLine("用途    : 仅供兼容占位的静音伴轨（PCM 全零，不是从 TrueHD 转码的内容）");
                sbS.AppendLine($"耗时    : {sw.Elapsed.TotalSeconds:F2}s");
                sbS.AppendLine("== 成功 ==");
                text = sbS.ToString();
            }
            catch (Exception ex)
            {
                sw.Stop();
                text = "ERROR: " + ex.Message;
                Console.WriteLine(text);
                exit = 2;
            }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            if (exit == 0) Console.Write(text);
            WriteReport(e.Args[5], text.EndsWith('\n') ? text : text + Environment.NewLine);
            Shutdown(exit);
            return;
        }

        // TrueHD 注入后校验： BDTool.exe --thdverify <m2ts> <PID十六进制> <报告> [源THD]
        //   PES 数 / AU 数 / major sync 数 / CRC 失败数 / 参数 / PTS 范围与步进 / ffprobe 识别 / 结论（PASS/FAIL）
        //   给源 THD 时额外把注入载荷与源 AU 逐字节比对（数量 + 内容）。
        //   退出码：0 = PASS，1 = FAIL，2 = 参数/运行错误。
        if (e.Args.Length >= 4 && e.Args[0] == "--thdverify")
        {
            var sbT = new StringBuilder();
            int exitT = 0;
            try
            {
                ushort thdPid;
                var pidText = e.Args[2].Trim();
                if (pidText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) pidText = pidText[2..];
                if (!ushort.TryParse(pidText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out thdPid))
                    throw new InvalidDataException($"PID 参数不是十六进制数：{e.Args[2]}");
                string? thdSrc = e.Args.Length >= 5 ? e.Args[4] : null;
                var vr = TrueHdVerify.VerifyFromM2ts(e.Args[1], thdPid, thdSrc);
                sbT.Append(TrueHdVerify.FormatReport(vr, e.Args[1], thdPid, thdSrc));
                exitT = vr.Pass ? 0 : 1;
            }
            catch (Exception ex)
            {
                sbT.AppendLine("ERROR: " + ex.GetType().Name + ": " + ex.Message);
                exitT = 2;
            }
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            Console.Write(sbT.ToString());
            WriteReport(e.Args[3], sbT.ToString());
            Shutdown(exitT);
            return;
        }

        // DTS 解析自检： BDTool.exe --dtsinfo <文件> <报告>
        // TrueHD 也走这里：检出 TrueHD/MLP 裸流时自动改打印 TrueHD 信息（另有 --thdinfo 别名）。
        if (e.Args.Length >= 3 && (e.Args[0] == "--dtsinfo" || e.Args[0] == "--thdinfo"))
        {
            var sbD = new StringBuilder();
            try
            {
                var swD = System.Diagnostics.Stopwatch.StartNew();
                if (TrueHdFile.LooksLikeTrueHd(e.Args[1]))
                {
                    var h = TrueHdFile.Load(e.Args[1]);
                    sbD.Append(DescribeTrueHd(h));
                    sbD.AppendLine($"解析耗时 {swD.Elapsed.TotalSeconds:N1}s");
                }
                else
                {
                    var d = DtsFile.Load(e.Args[1]);
                    sbD.AppendLine($"流类型 {d.ProfileText}  帧数 {d.Frames.Count:N0}  采样率 {d.SampleRate}  声道 {d.Channels}  位深 {d.BitDepth}  每帧样本 {d.SamplesPerFrame}  码率 {d.BitrateKbps} kbps");
                    sbD.AppendLine($"AU {d.AuCount:N0}（核心帧 {d.CoreFrames:N0} / 扩展帧 {d.ExtensionFrames:N0}）  PTS 步长 {d.Step90k} tick@90kHz"
                                   + (d.IsDtsHd ? $"  扩展组件 {(d.HasXll ? "XLL(MA)" : d.HasHra ? "XBR/XXCH/X96(HRA)" : "未知")}" : ""));
                    sbD.AppendLine($"容器 {(d.Container.Length > 0 ? d.Container : "裸流")}  裸流起点 {d.DataStart:N0}  流字节 {d.StreamBytes:N0}"
                                   + (d.DeclaredStreamLength > 0 ? $"（声明 {d.DeclaredStreamLength:N0}）" : "")
                                   + (d.TailBytes > 0 ? $"  尾部非音频数据 {d.TailBytes:N0}" : ""));
                    sbD.AppendLine($"首帧 {d.Frames[0].Offset}/{d.Frames[0].Size}  末帧 {d.Frames[^1].Offset}/{d.Frames[^1].Size}");
                    sbD.AppendLine($"时长 {d.DurationSeconds:N1}s（{d.DurationText}）  解析耗时 {swD.Elapsed.TotalSeconds:N1}s");
                }
            }
            catch (Exception ex) { sbD.AppendLine("ERROR: " + ex.GetType().Name + ": " + ex.Message); }
            WriteReport(e.Args[2], sbD.ToString());
            Shutdown(0);
            return;
        }
        // 盘结构诊断： BDTool.exe --diag <BDMV> <报告>
        if (e.Args.Length >= 3 && e.Args[0] == "--diag")
        {
            string text;
            try
            {
                var r = DiscDiagnosis.Run(e.Args[1]);
                var sb0 = new StringBuilder();
                sb0.AppendLine("类型：" + r.Kind);
                sb0.AppendLine("结论：" + r.Summary);
                foreach (var d in r.Details) sb0.AppendLine("  " + d);
                text = sb0.ToString();
            }
            catch (Exception ex) { text = "ERROR: " + ex.Message; }
            WriteReport(e.Args[2], text);
            Shutdown(0);
            return;
        }

        // 全盘一致性：给所有"只引用这批 clip"的播放列表追加流。 BDTool.exe --mplsall <BDMV> <clipsCsv> <PID> <报告>
        if (e.Args.Length >= 5 && e.Args[0] == "--mplsall")
        {
            var sb6 = new StringBuilder();
            int exit6 = 0;
            try
            {
                var bdmv6 = e.Args[1];
                var set = e.Args[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                     .ToHashSet(StringComparer.OrdinalIgnoreCase);
                ushort np6 = Convert.ToUInt16(e.Args[3], 16);
                int ok = 0, skip = 0;
                foreach (var mf in Directory.GetFiles(Path.Combine(bdmv6, "PLAYLIST"), "*.mpls"))
                {
                    var pl = MplsParser.Parse(mf);
                    var clipsOf = pl.PlayItems.Select(p => p.Clip).Where(x => !string.IsNullOrEmpty(x)).ToList();
                    if (clipsOf.Count == 0 || !clipsOf.All(set.Contains)) { skip++; continue; }
                    if (clipsOf.Select(x => x.ToUpperInvariant()).Distinct().Count() == 1 && clipsOf.Count > 50)
                    { skip++; sb6.AppendLine($"跳过循环列表 {Path.GetFileName(mf)}（{clipsOf.Count} 段同一 clip）"); continue; }
                    // 多角度守卫：该播放列表的所有 PI 都要追加 STN 记录，多角度盘必须拒绝
                    InjectGuard.CheckNoMultiAngle(mf, s => sb6.AppendLine(s));
                    var cur = mf; var tmp = mf + ".t";
                    for (int i = 0; i < pl.PlayItems.Count; i++)
                    {
                        BdmvWriter.AppendPgToMpls(cur, tmp, np6, "zho", i);
                        File.Copy(tmp, cur, true);
                    }
                    if (File.Exists(tmp)) File.Delete(tmp);
                    ok++;
                    sb6.AppendLine($"✓ {Path.GetFileName(mf)}  {pl.PlayItems.Count} 段");
                }
                sb6.AppendLine($"处理 {ok} 个，跳过 {skip} 个");
            }
            catch (Exception ex) { sb6.AppendLine("ERROR: " + ex); exit6 = 2; }
            WriteReport(e.Args[4], sb6.ToString());
            Shutdown(exit6);
            return;
        }
        // 肉酱盘收尾：重建 CLPI + 每个 PI 追加流。 BDTool.exe --finish <BDMV> <mpls名> <clips逗号列表> <PID十六进制> <报告>
        if (e.Args.Length >= 6 && e.Args[0] == "--finish")
        {
            var sb5 = new StringBuilder();
            int exit5 = 0;
            try
            {
                var bdmv5 = e.Args[1];
                var mplsName = e.Args[2];
                var clips = e.Args[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                ushort np5 = Convert.ToUInt16(e.Args[4], 16);
                // 多角度守卫：--finish 会给每个 PI 追加 STN 记录，多角度盘必须整体拒绝
                InjectGuard.CheckNoMultiAngle(Path.Combine(bdmv5, "PLAYLIST", mplsName), s => sb5.AppendLine(s));
                foreach (var clip in clips)
                {
                    var m2ts = Path.Combine(bdmv5, "STREAM", clip + ".m2ts");
                    var clpi = Path.Combine(bdmv5, "CLIPINF", clip + ".clpi");
                    if (!File.Exists(m2ts) || !File.Exists(clpi)) { sb5.AppendLine($"✗ {clip} 缺文件"); continue; }
                    var tmp = clpi + ".pg";
                    BdmvWriter.AppendPgToClpi(clpi, tmp, np5, "zho");
                    var vids5 = ClpiFile.VideoPidsOf(tmp);
                    var scanEx = EpScan.ScanEx(m2ts, vids5.Length > 0 ? vids5 : new ushort[] { 0x1011 });
                    long pk = new FileInfo(m2ts).Length / 192;
                    ClpiRebuild.Rebuild(tmp, clpi, scanEx, pk);
                    File.Delete(tmp);
                    sb5.AppendLine($"{clip}: CLPI 已重建（{pk:N0} 包）");
                }
                var mplsPath = Path.Combine(bdmv5, "PLAYLIST", mplsName);
                var cur = mplsPath; var tmpM = mplsPath + ".t";
                int pis = MplsParser.Parse(mplsPath).PlayItems.Count;
                for (int i = 0; i < pis; i++)
                {
                    BdmvWriter.AppendPgToMpls(cur, tmpM, np5, "zho", i);
                    File.Copy(tmpM, cur, true);
                }
                if (File.Exists(tmpM)) File.Delete(tmpM);
                sb5.AppendLine($"{mplsName}: {pis} 个 PI 已追加 0x{np5:X4}");
            }
            catch (Exception ex) { sb5.AppendLine("ERROR: " + ex); exit5 = 2; }
            WriteReport(e.Args[5], sb5.ToString());
            Shutdown(exit5);
            return;
        }
        // 肉酱盘逐 clip 注入： BDTool.exe --injectclips <BDMV> <mpls> <sup> <输出目录> <PID十六进制> <报告> [最多处理数]
        if (e.Args.Length >= 7 && e.Args[0] == "--injectclips")
        {
            var sb4 = new StringBuilder();
            int exit4 = 0;
            try
            {
                var bdmv = e.Args[1];
                var mpls = e.Args[2];
                var sup = e.Args[3];
                var outRoot = e.Args[4];
                ushort newPid = Convert.ToUInt16(e.Args[5], 16);
                int limit = e.Args.Length >= 8 && int.TryParse(e.Args[7], out var lim) ? lim : int.MaxValue;
                string? moreFilter = e.Args.Length >= 9 ? e.Args[8] : null;

                var slices = PlaylistInjection.SplitByClip(mpls, sup, Path.Combine(outRoot, "_sup"), s => sb4.AppendLine(s));
                Directory.CreateDirectory(Path.Combine(outRoot, "STREAM"));
                var sw4 = System.Diagnostics.Stopwatch.StartNew();
                int done = 0;
                foreach (var sl in slices)
                {
                    if (moreFilter != null && !sl.Clip.Equals(moreFilter, StringComparison.OrdinalIgnoreCase)) continue;
                    if (done >= limit) break;
                    var srcClip = Path.Combine(bdmv, "STREAM", sl.Clip + ".m2ts");
                    if (!File.Exists(srcClip)) { sb4.AppendLine($"✗ {sl.Clip}.m2ts 不存在"); continue; }
                    var dstClip = Path.Combine(outRoot, "STREAM", sl.Clip + ".m2ts");
                    // 切分时已写入 clip 内绝对 PTS（含基准），此处不能再叠加基准；
                    // 但部分盘 clip 内 PTS 基准很大，PTS×300 与源 ATS 差了整数个 ATS 回绕周期，
                    // 需要实测 (首视频 PES ATS, PTS) 算出排期位移，否则字幕段全部落在 clip 之后被丢弃。
                    var align = ClipPtAlignment.Compute(srcClip);
                    // PMT PID 从源 CLPI 的 ProgramInfo 读（读不到回退 0x0100），不再硬编码
                    ushort pmtPid4 = ClpiFile.ReadPmtPid(Path.Combine(bdmv, "CLIPINF", sl.Clip + ".clpi"));
                    if (pmtPid4 == 0) pmtPid4 = 0x0100;
                    long basePts = 0;
                    var spec = new TrackSpec
                    {
                        Kind = TrackKind.Subtitle, Pid = newPid, Language = "zho",
                        DelayMs = 0, Path = sl.SupPath,
                    };
                    var r4 = M2tsSplicer.Splice(srcClip, dstClip, pmtPid4, new HashSet<ushort>(),
                        new List<TrackSpec> { spec }, basePts, align.DueShiftPts);
                    done++;
                    sb4.AppendLine($"{sl.Clip}: {sl.SegmentCount} 段  基准 {basePts}  {align.Text}  {r4.Message}  ({sw4.Elapsed.TotalSeconds:F0}s)");
                }
                sb4.AppendLine($"完成 {done}/{slices.Count} 个 clip，总耗时 {sw4.Elapsed.TotalSeconds:F0}s");
            }
            catch (Exception ex) { sb4.AppendLine("ERROR: " + ex); exit4 = 2; }
            WriteReport(e.Args[6], sb4.ToString());
            Shutdown(exit4);
            return;
        }
        // 肉酱盘字幕拆分： BDTool.exe --split <mpls> <sup> <输出目录> <报告>
        if (e.Args.Length >= 5 && e.Args[0] == "--split")
        {
            var sb3 = new StringBuilder();
            try
            {
                var slices = PlaylistInjection.SplitByClip(e.Args[1], e.Args[2], e.Args[3], s => sb3.AppendLine(s));
                sb3.AppendLine();
                sb3.Append(PlaylistInjection.Describe(e.Args[1], slices));
            }
            catch (Exception ex) { sb3.AppendLine("ERROR: " + ex.Message); }
            WriteReport(e.Args[4], sb3.ToString());
            Shutdown(0);
            return;
        }
        // 肉酱盘分段计划： BDTool.exe --plan <mpls> <sup> <报告>
        if (e.Args.Length >= 4 && e.Args[0] == "--plan")
        {
            var sb2 = new StringBuilder();
            try
            {
                var tl = PlaylistTimeline.Build(e.Args[1]);
                var supSegs = PgsReader.ReadSegments(e.Args[2]);
                sb2.AppendLine($"播放列表 {Path.GetFileName(e.Args[1])}：{tl.Segments.Count} 段，总时长 {TimeSpan.FromSeconds(tl.TotalTicks / 90000.0):hh\\:mm\\:ss}");
                sb2.AppendLine($"字幕 {Path.GetFileName(e.Args[2])}：{supSegs.Count} 个段");
                var groups = new Dictionary<string, (int count, long min, long max)>();
                foreach (var s in supSegs)
                {
                    var m = tl.MapToClip(s.Pts);
                    if (m == null) continue;
                    var key = m.Value.Clip;
                    if (!groups.TryGetValue(key, out var g)) g = (0, long.MaxValue, 0);
                    groups[key] = (g.count + 1, Math.Min(g.min, m.Value.ClipTicks), Math.Max(g.max, m.Value.ClipTicks));
                }
                sb2.AppendLine("");
                sb2.AppendLine("按 clip 分组：");
                foreach (var kv in groups.OrderBy(k => k.Key))
                    sb2.AppendLine($"  clip {kv.Key}：{kv.Value.count} 段字幕，clip 内时间 {TimeSpan.FromSeconds(kv.Value.min / 90000.0):hh\\:mm\\:ss} ~ {TimeSpan.FromSeconds(kv.Value.max / 90000.0):hh\\:mm\\:ss}");
                sb2.AppendLine("");
                sb2.AppendLine("逐段明细：");
                foreach (var seg in tl.Segments)
                {
                    var hit = groups.TryGetValue(seg.Clip, out var g2) ? $"{g2.count} 段字幕" : "无字幕";
                    sb2.AppendLine($"  PI#{seg.Index + 1}  {seg.Clip}  播放列表 {TimeSpan.FromSeconds(seg.StartTicks / 90000.0):hh\\:mm\\:ss} ~ {TimeSpan.FromSeconds(seg.EndTicks / 90000.0):hh\\:mm\\:ss}  → {hit}");
                }
                var outside = supSegs.Count - groups.Values.Sum(g3 => g3.count);
                if (outside > 0) sb2.AppendLine($"\n⚠ 有 {outside} 段字幕落在播放列表时间轴之外（已忽略）");
            }
            catch (Exception ex) { sb2.AppendLine("ERROR: " + ex.Message); }
            WriteReport(e.Args[3], sb2.ToString());
            Shutdown(0);
            return;
        }
        if (e.Args.Length >= 2 && e.Args[0] == "--iso")
        {
            string[] L;
            string rep;
            try
            {
                L = File.ReadAllLines(e.Args[1]);
                if (L.Length < 2) throw new InvalidDataException("ISO 作业缺少源目录或目标文件");
                rep = L.Length > 3 ? L[3] : "iso_report.txt";
                IsoRunner.ValidateJobPaths(L[0], L[1], rep, e.Args[1]);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(2);
                return;
            }
            var sb = new StringBuilder();
            bool ok = false;
            try
            {
                // 作业文件第 5 行起可选 KEY=VALUE（如 BACKEND=udf|imgburn），旧作业文件（只有 4 行）不受影响
                var backend = "auto";
                for (var i = 4; i < L.Length; i++)
                {
                    var line = L[i].Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (line[..eq].Trim().Equals("BACKEND", StringComparison.OrdinalIgnoreCase))
                        backend = line[(eq + 1)..].Trim();
                }
                if (backend.Length > 0 && backend is not ("auto" or "udf" or "imgburn" or "imapi2" or "bdmv2iso"))
                    sb.AppendLine($"⚠ 无法识别的 BACKEND={backend}，按 auto（优先 ImgBurn，否则 IMAPI2）处理");
                var r = IsoRunner.Run(new IsoRunner.Options
                {
                    RootFolder = L[0],
                    IsoPath = L[1],
                    Label = L.Length > 2 ? L[2] : "BDAREA",
                    Backend = backend,
                    Log = s => sb.AppendLine(s),
                });
                ok = r.Ok;
                sb.AppendLine(r.Ok ? $"完成：{r.Summary}" : $"失败：{r.Summary}");
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR: " + ex);
            }
            try { WriteReport(rep, sb.ToString()); }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ISO 报告写入失败：" + ex.Message);
                ok = false;
            }
            Shutdown(ok ? 0 : 2);
            return;
        }

        // 字幕自动对齐（音轨语音活动 FFT 互相关）： BDTool.exe --subsync <m2ts> <输入SUP> <报告> [--apply <输出SUP>] [--max-offset 120]
        // 只算偏移/帧率比/置信度并写报告；--apply 时用 SupShift 整体平移落盘（含回读自检），低置信度拒绝落盘。
        if (e.Args.Length >= 4 && e.Args[0] == "--subsync")
        {
            RunSubSync(e.Args);
            return;
        }

        // 轨道提取保存（把蓝光盘里的轨道抽成标准文件）：
        //   --extract     <BDMV> <mpls> <PIDhex> <输出文件> <报告>   按播放列表抽，自动按 PI 的 in/out 裁剪
        //   --extract-pid <m2ts> <PIDhex> <输出文件> <报告>          直接从 m2ts 抽整条（类型自动识别）
        //   --extract-all <BDMV> <mpls> <输出目录> <报告>            把该播放列表的全部轨道都抽出来
        if (e.Args.Length >= 6 && e.Args[0] == "--extract")
        {
            RunExtract(e.Args);
            return;
        }
        if (e.Args.Length >= 5 && e.Args[0] == "--extract-pid")
        {
            RunExtractPid(e.Args);
            return;
        }
        if (e.Args.Length >= 5 && e.Args[0] == "--extract-all")
        {
            RunExtractAll(e.Args);
            return;
        }

        // 带参数但第一个参数不匹配任何已实现的命令：给一行提示后用退出码 2 结束，绝不打开 GUI
        if (e.Args.Length > 0)
        {
            var cmd = e.Args[0];
            if (KnownCommands.Contains(cmd))
                Console.WriteLine(L.T("cli.badArgs", cmd));
            else
                Console.WriteLine(L.T("cli.unknownCommand", cmd));
            RunLog.Append(L.T("cli.notExecuted", string.Join(" ", e.Args)));
            Shutdown(2);
            return;
        }

        base.OnStartup(e);

        // 只有完全不带参数时才启动图形界面（带参数误启动会挂住窗口，脚本里很危险）
        new MainWindow().Show();
    }

    /// <summary>
    /// `--marks &lt;mpls&gt; &lt;报告&gt;`：列出 PlayListMark（章节 / 链接标记）。
    /// 时间显示为播放列表时间轴 HH:MM:SS.mmm（90kHz）；末尾附可直接给 --marks-set 的作业格式（时间用 ticks 保精度）。
    /// </summary>
    private void RunMarks(string mplsPath, string reportPath)
    {
        var sb = new StringBuilder();
        int exit = 0;
        try
        {
            if (!File.Exists(mplsPath))
                throw new InvalidDataException($"MPLS 文件不存在：{mplsPath}");

            var pl = MplsParser.Parse(mplsPath);
            var timeline = PlaylistTimeline.Build(mplsPath);
            var sec = PlaylistMarks.ReadSection(mplsPath);
            int chapters = sec.Marks.Count(m => m.Type == 1);
            int links = sec.Marks.Count - chapters;

            sb.AppendLine($"MPLS: {Path.GetFileName(mplsPath)}   PI={pl.PlayItems.Count}  现有 mark {sec.Marks.Count} 个（章节点 {chapters} / 链接点 {links}）");
            sb.AppendLine($"播放列表总长 {PlaylistMarks.FormatTime(timeline.TotalTicks)}   "
                          + $"mark 段{(sec.Offset == 0 ? "（无，头偏移 12=0）" : $" @{sec.Offset}（length={sec.Length}，{sec.Count} 项 × {PlaylistMarks.MarkBytes} 字节）")}   "
                          + $"文件 {new FileInfo(mplsPath).Length} 字节");
            sb.AppendLine("时间：播放列表时间轴 HH:MM:SS.mmm（90kHz）；MPLS 原生 mark_time_stamp 为 45kHz，读取时已 ×2 换算");
            if (pl.PlayItems.Any(x => x.MultiAngle))
                sb.AppendLine("⚠ 该播放列表含多角度 PlayItem：时间轴按 PI 顺序累加所有角度，与单角度实际播放时长不同");
            foreach (var w in sec.Warnings) sb.AppendLine("⚠ " + w);

            if (sec.Marks.Count == 0)
            {
                sb.AppendLine();
                sb.AppendLine("（没有 mark）");
            }
            else
            {
                sb.AppendLine();
                for (int i = 0; i < sec.Marks.Count; i++)
                {
                    var m = sec.Marks[i];
                    var mapped = PlaylistMarks.ToPlaylistTicks(timeline, m.PlayItemId, m.TimeTicks);
                    string time = mapped is long t0 ? PlaylistMarks.FormatTime(t0) : "--:--:--.---";
                    string note = "";
                    if (m.PlayItemId < 0 || m.PlayItemId >= pl.PlayItems.Count)
                    {
                        note = $"  ⚠ PlayItem 序号 {m.PlayItemId} 超出范围（该播放列表共 {pl.PlayItems.Count} 段）";
                    }
                    else if (mapped == null)
                    {
                        var pi = pl.PlayItems[m.PlayItemId];
                        long in90 = pi.InTime * 2;
                        note = $"  ⚠ 时间戳不在 PI#{(m.PlayItemId + 1)} 的 in/out 范围内"
                               + $"（PI 内 {PlaylistMarks.FormatTime(m.TimeTicks - in90)}，"
                               + $"PI 范围 {PlaylistMarks.FormatTime(in90)} ~ {PlaylistMarks.FormatTime(pi.OutTime * 2)}）";
                    }
                    sb.AppendLine($"  #{i + 1}  PI#{m.PlayItemId + 1}  {time}  时长 {m.Duration}{note}");
                }

                // 直接可复用的作业文件（time 用 90kHz ticks，避免毫秒取整丢精度）
                int skipped = 0;
                var job = new StringBuilder();
                job.AppendLine("# 作业文件（type|playitem|time|pid|duration；time = 播放列表 90kHz ticks，保留原始精度）");
                job.AppendLine("# 可直接复制后用于 --marks-set <mpls> <此文件> <输出mpls> <报告>；时间也可手改成 HH:MM:SS.mmm");
                for (int i = 0; i < sec.Marks.Count; i++)
                {
                    var m = sec.Marks[i];
                    var mapped = PlaylistMarks.ToPlaylistTicks(timeline, m.PlayItemId, m.TimeTicks);
                    if (mapped is not long ticks) { skipped++; continue; }
                    job.AppendLine($"{m.Type}|{m.PlayItemId}|{ticks}|{m.EsPid:X4}|{m.Duration}");
                }
                sb.AppendLine();
                sb.Append(job);
                if (skipped > 0) sb.AppendLine($"# ⚠ 另有 {skipped} 条 mark 无法映射到播放列表时间轴，未列入本作业文件");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        var text = sb.ToString();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text);
        Shutdown(exit);
    }

    /// <summary>
    /// `--marks-set &lt;mpls&gt; &lt;作业文件&gt; &lt;输出mpls&gt; &lt;报告&gt;`：按作业文件重写 PlayListMark 段。
    /// 作业文件每行：type|playitem|time|pid|duration（# 开头为注释；pid/duration 可空）。
    /// time 是播放列表时间轴时间（HH:MM:SS.mmm 或 90kHz ticks），这里用 PlaylistTimeline 换算成 (PI, PI 内时间)。
    /// 用户给的 playitem 只作校验：与推算结果不一致直接报错（退出码 2）。
    /// </summary>
    private void RunMarksSet(string mplsPath, string jobPath, string outPath, string reportPath)
    {
        var sb = new StringBuilder();
        int exit = 0;
        try
        {
            if (!File.Exists(mplsPath))
                throw new InvalidDataException($"MPLS 文件不存在：{mplsPath}");
            if (!File.Exists(jobPath))
                throw new InvalidDataException($"作业文件不存在：{jobPath}");

            var pl = MplsParser.Parse(mplsPath);
            var timeline = PlaylistTimeline.Build(mplsPath);
            var oldSec = PlaylistMarks.ReadSection(mplsPath);
            int oldChapters = oldSec.Marks.Count(m => m.Type == 1);

            sb.AppendLine($"源 MPLS: {Path.GetFileName(mplsPath)}   PI={pl.PlayItems.Count}  原 mark {oldSec.Count} 个（章节点 {oldChapters} / 链接点 {oldSec.Count - oldChapters}）");
            sb.AppendLine($"播放列表总长 {PlaylistMarks.FormatTime(timeline.TotalTicks)}   文件 {new FileInfo(mplsPath).Length} 字节");
            sb.AppendLine("时间：作业文件给播放列表时间轴时间（HH:MM:SS.mmm 或 90kHz ticks）；写入时自动换算成 (PlayItem, PI 内时间) → mark_time_stamp(45kHz)");
            if (pl.PlayItems.Any(x => x.MultiAngle))
                sb.AppendLine("⚠ 该播放列表含多角度 PlayItem：时间轴按 PI 顺序累加所有角度，与单角度实际播放时长不同");

            var marks = new List<Mark>();
            var details = new List<string>();
            int commentLines = 0;
            var lines = File.ReadAllLines(jobPath);
            for (int li = 0; li < lines.Length; li++)
            {
                var raw = lines[li];
                var line = raw;
                int hash = line.IndexOf('#');
                if (hash >= 0) line = line[..hash];
                bool comment = line.Trim().Length == 0;
                line = line.Trim();
                if (line.Length == 0) { if (comment) commentLines++; continue; }

                var f = line.Split('|');
                if (f.Length < 3)
                    throw new InvalidDataException($"作业文件第 {li + 1} 行字段不足（至少 type|playitem|time）：{raw}");

                // type：1=章节点，0=链接点
                var typeText = f[0].Trim();
                if (!int.TryParse(typeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int type)
                    || (type != 0 && type != 1))
                    throw new InvalidDataException($"作业文件第 {li + 1} 行 mark 类型 \"{typeText}\" 非法（只允许 0=链接点 / 1=章节点）：{raw}");

                // playitem：可空（空=完全自动推算）；非空则只用于校验
                int? wantPi = null;
                var piText = f[1].Trim();
                if (piText.Length > 0)
                {
                    if (!int.TryParse(piText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pv) || pv < 0)
                        throw new InvalidDataException($"作业文件第 {li + 1} 行 PlayItem 序号 \"{piText}\" 非法：{raw}");
                    wantPi = pv;
                }

                // time：播放列表时间（HH:MM:SS.mmm 或 90kHz ticks）
                var timeText = f[2].Trim();
                if (!PlaylistMarks.TryParseTime(timeText, out long playlistTicks))
                    throw new InvalidDataException($"作业文件第 {li + 1} 行时间 \"{timeText}\" 无法解析（HH:MM:SS.mmm 或 90kHz ticks）：{raw}");

                // pid：十六进制，可空；0 与空都按“不指向具体基本流”的 0xFFFF 写入（零售盘通例）
                ushort esPid = PlaylistMarks.NoPid;
                var pidText = f.Length > 3 ? f[3].Trim() : "";
                if (pidText.Length > 0)
                {
                    var hex = pidText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? pidText[2..] : pidText;
                    if (!ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out esPid))
                        throw new InvalidDataException($"作业文件第 {li + 1} 行 PID \"{pidText}\" 不是合法十六进制：{raw}");
                    if (esPid == 0) esPid = PlaylistMarks.NoPid;
                }

                // duration：可空，90kHz ticks
                long duration = 0;
                var durText = f.Length > 4 ? f[4].Trim() : "";
                if (durText.Length > 0
                    && (!long.TryParse(durText, NumberStyles.Integer, CultureInfo.InvariantCulture, out duration) || duration < 0))
                    throw new InvalidDataException($"作业文件第 {li + 1} 行 duration \"{durText}\" 非法（90kHz ticks，非负整数）：{raw}");

                // 播放列表时间 → (PI 序号, PI 内 mark_time_stamp)
                var mapped = PlaylistMarks.FromPlaylistTicks(timeline, playlistTicks);
                if (mapped == null)
                    throw new InvalidDataException(
                        $"作业文件第 {li + 1} 行时间 {PlaylistMarks.FormatTime(playlistTicks)}（{playlistTicks} ticks）"
                        + $"超出播放列表总长 {PlaylistMarks.FormatTime(timeline.TotalTicks)}（{timeline.TotalTicks} ticks）");
                var (piIndex, ts90) = mapped.Value;
                if (wantPi is int want && want != piIndex)
                    throw new InvalidDataException(
                        $"作业文件第 {li + 1} 行指定的 PlayItem #{want + 1} 与时间推算的 PI#{piIndex + 1} 不一致"
                        + $"（{PlaylistMarks.FormatTime(playlistTicks)} 落在 PI#{piIndex + 1} 内；playitem 只用于校验，可留空自动推算）");

                long piIn90 = pl.PlayItems[piIndex].InTime * 2;
                marks.Add(new Mark
                {
                    Type = type,
                    PlayItemId = piIndex,
                    TimeTicks = ts90,
                    EsPid = esPid,
                    Duration = duration,
                });
                details.Add(
                    $"  #{marks.Count}  type={type}  PI#{piIndex + 1}  播放列表 {PlaylistMarks.FormatTime(playlistTicks)}"
                    + $" → PI 内 {PlaylistMarks.FormatTime(ts90 - piIn90)}  (mark_time_stamp 45kHz={ts90 / 2})"
                    + $"  pid=0x{esPid:X4}  时长 {duration}");
            }

            sb.AppendLine($"作业文件: {Path.GetFileName(jobPath)}  有效 mark {marks.Count} 条（注释 {commentLines} 行）");
            foreach (var d in details) sb.AppendLine(d);
            if (marks.Count == 0)
                sb.AppendLine("⚠ 作业文件没有 mark：将清空 PlayListMark 段（保留空段）");
            sb.AppendLine();

            var log = new List<string>();
            var summary = PlaylistMarks.Write(mplsPath, outPath, marks, log.Add);
            long srcLen = new FileInfo(mplsPath).Length;
            long dstLen = new FileInfo(outPath).Length;
            sb.AppendLine($"写入结果：{oldSec.Count} → {marks.Count} 个，文件 {srcLen} → {dstLen} 字节"
                          + (dstLen == srcLen ? "" : $"（{(dstLen > srcLen ? "+" : "")}{dstLen - srcLen}）"));
            sb.AppendLine("  " + summary);
            foreach (var l in log) sb.AppendLine(l);
            sb.AppendLine("自检：重读一致 ✓；除 PlayListMark 段外字节未变 ✓");
        }
        catch (Exception ex)
        {
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        var text = sb.ToString();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text);
        Shutdown(exit);
    }

    /// <summary>
    /// `--trim &lt;mpls&gt; &lt;clpi目录&gt; &lt;输出mpls&gt; &lt;片头毫秒&gt; &lt;片尾毫秒&gt; &lt;报告&gt;`：
    /// MPLS 级无损裁切（去片头 / 片尾）。只改 PlayItem 的 in_time / out_time 与 PlayListMark，
    /// 入点吸附到 CLPI EP_map 的 IRAP；多角度盘拒绝；写完回读自检，自检不过不落成品。
    /// 退出码：0 = 成功；2 = 参数 / 结构错误（不产出输出文件）。
    /// </summary>
    private void RunTrim(string mplsPath, string clpiDir, string outPath,
                         string startText, string endText, string reportPath)
    {
        var sb = new StringBuilder();
        int exit = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!long.TryParse(startText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var startMs))
                throw new InvalidDataException($"片头毫秒参数不是整数：{startText}");
            if (!long.TryParse(endText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var endMs))
                throw new InvalidDataException($"片尾毫秒参数不是整数：{endText}");

            sb.AppendLine("== MPLS 级无损裁切（只改播放列表 in/out 与 mark；不重编码、不动 CLPI / M2TS）==");
            sb.AppendLine($"源 MPLS  : {mplsPath}");
            sb.AppendLine($"CLPI 目录: {clpiDir}");
            sb.AppendLine($"输出 MPLS: {outPath}");
            sb.AppendLine($"裁切     : 片头 {startMs} ms / 片尾 {endMs} ms（0 = 不裁）");
            sb.AppendLine();
            var r = MplsTrim.Trim(mplsPath, outPath, clpiDir, startMs, endMs,
                                  s => { sb.AppendLine(s); RunLog.Append(s); });
            sw.Stop();

            // ---- 裁切前后对照（关键验收数据） ----
            sb.AppendLine();
            sb.AppendLine("== 对照：PlayItem 裁切前后（45kHz；括号内为播放列表时间轴） ==");
            foreach (var pi in r.PlayItems)
            {
                bool dropped = pi.NewIndex < 0;
                sb.AppendLine($"  PI#{pi.OldIndex + 1} → {(dropped ? "（裁掉）" : "PI#" + (pi.NewIndex + 1))}"
                              + $"  clip {pi.Clip}  conn={pi.ConnectionCondition}"
                              + (pi.Snapped ? $"  吸附损失 {pi.SnapLoss45k / 45.0:F1} ms" : "")
                              + (pi.ConnectionNormalized ? "  connection→1" : ""));
                sb.AppendLine($"      in : {pi.OldInTime,12} → {(dropped ? "—" : pi.NewInTime.ToString()),12}"
                              + $"  （{MplsTrim.FormatTime(pi.OldInTime)} → {(dropped ? "—" : MplsTrim.FormatTime(pi.NewInTime))}）");
                sb.AppendLine($"      out: {pi.OldOutTime,12} → {(dropped ? "—" : pi.NewOutTime.ToString()),12}"
                              + $"  （{MplsTrim.FormatTime(pi.OldOutTime)} → {(dropped ? "—" : MplsTrim.FormatTime(pi.NewOutTime))}）");
            }
            sb.AppendLine();
            sb.AppendLine("  口径：MPLS 的 in_time / out_time 是 45kHz；EP_map / PTS 是 90kHz（×2 对应）。"
                          + "裁掉片头后新 in_time*2 必定落在 EP_map 的入口点上。");
            if (r.HeadSnapped)
                sb.AppendLine($"  入点吸附：新首 PI in_time = {r.NewFirstInTime90k / 2}（45kHz），in_time*2 = {r.NewFirstInTime90k}（90kHz，EP_map 入口点）");
            if (r.EpMapNote.Length > 0) sb.AppendLine("  " + r.EpMapNote);

            // ---- marks ----
            sb.AppendLine();
            sb.AppendLine($"== PlayListMark（mark 时间戳是 clip 内 PTS，不随裁切改写；播放列表时间整体前移 InShift） ==");
            sb.AppendLine($"  保留 {r.MarksKept} / 删除 {r.MarksDropped} / 位置前移 {r.MarksShifted}（InShift={r.InShift45k} ticks@45kHz）");
            foreach (var m in r.Marks)
            {
                string oldT = m.OldPlaylistTicks is long o ? PlaylistMarks.FormatTime(o) : "—";
                if (m.Dropped)
                {
                    sb.AppendLine($"  - PI#{m.OldPiIndex + 1} {oldT}  type={m.Type} 删除：{m.Reason}");
                }
                else
                {
                    string newT = m.NewPlaylistTicks is long n ? PlaylistMarks.FormatTime(n) : "—";
                    sb.AppendLine($"  ✓ PI#{m.OldPiIndex + 1}→#{m.NewPiIndex + 1}  {oldT} → {newT}  type={m.Type}"
                                  + (m.Duration90k != 0 ? $"  dur={m.Duration90k}@90kHz" : ""));
                }
            }

            // ---- 结构保护信息 ----
            sb.AppendLine();
            sb.AppendLine("== 结构保护 ==");
            sb.AppendLine($"  PlayItem: {r.OldPlayItemCount} → {r.NewPlayItemCount}"
                          + $"（片头裁掉 {r.DroppedHeadPlayItems} / 片尾裁掉 {r.DroppedTailPlayItems}）");
            sb.AppendLine($"  SubPath : {r.SubPathCount} 个（"
                          + (r.DroppedHeadPlayItems + r.DroppedTailPlayItems > 0
                                ? "sync_PlayItem_id 已随 PI 序号重编号"
                                : "未改，字节原样保留")
                          + "）");
            if (r.ExtensionBlocks.Count > 0)
                sb.AppendLine("  扩展块  : " + string.Join("；", r.ExtensionBlocks) + "（原样保留）");

            // ---- 结论 ----
            sb.AppendLine();
            sb.AppendLine("== 结论 ==");
            sb.AppendLine($"  旧总长 {MplsTrim.FormatTime(r.OldDuration45k)} → 新总长 {MplsTrim.FormatTime(r.NewDuration45k)}"
                          + $"（{r.OldDuration45k} → {r.NewDuration45k} ticks@45kHz）");
            sb.AppendLine($"  片头实际裁掉 {r.InShift45k / 45.0:F1} ms（请求 {startMs} ms）"
                          + $" / 片尾裁掉 {r.OutShift45k / 45.0:F1} ms（请求 {endMs} ms）");
            sb.AppendLine($"  文件 {r.SourceFileBytes:N0} → {r.OutputFileBytes:N0} 字节");
            sb.AppendLine($"  耗时 {sw.Elapsed.TotalSeconds:F2}s");
            if (r.Warnings.Count > 0)
            {
                sb.AppendLine("  警告：");
                foreach (var w in r.Warnings) sb.AppendLine("    ⚠ " + w);
            }
            sb.AppendLine("  自检：重读 PlayItem in/out、mark 字段、时间轴总长、扩展段/SubPath 字节一致（任一项不过不会落成品）");
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        var text = sb.ToString();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text);
        Shutdown(exit);
    }

    /// <summary>自动章节的选项解析结果。</summary>
    private sealed class AutoChapterOptions
    {
        public SceneScanOptions Scan = new();
        public ChapterOptions Gen = new();
        public string? Mpls;   // --mpls：只有 --autochapters 可用（作业文件时间换算到真实播放列表时间轴）
    }

    /// <summary>
    /// 解析 --autochapters / --autochapters-apply 尾部的选项（支持 <c>--x 值</c> 与 <c>--x=值</c>）。
    /// </summary>
    private static AutoChapterOptions ParseAutoChapterOptions(string[] args, int start, bool allowMpls)
    {
        static double Num(string name, string text)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                throw new InvalidDataException($"{name} 的值 \"{text}\" 不是数字");
            return v;
        }

        var o = new AutoChapterOptions();
        for (int i = start; i < args.Length; i++)
        {
            var original = args[i];
            var a = original;
            string? val = null;
            int eq = a.IndexOf('=');
            if (eq > 0)
            {
                val = a[(eq + 1)..];
                a = a[..eq];
            }

            string TakeValue(string name)
            {
                if (val != null) return val;
                if (i + 1 >= args.Length) throw new InvalidDataException($"{name} 缺少取值");
                return args[++i];
            }

            switch (a.ToLowerInvariant())
            {
                case "--min-gap":
                    o.Gen.MinGapSec = Num(a, TakeValue(a));
                    break;
                case "--first-offset":
                    o.Gen.FirstChapterOffsetSec = Num(a, TakeValue(a));
                    break;
                case "--black-d":
                    o.Scan.BlackMinDurationSec = Num(a, TakeValue(a));
                    break;
                case "--black-pix":
                    o.Scan.BlackPixelThreshold = Num(a, TakeValue(a));
                    break;
                case "--black-ratio":
                    o.Scan.BlackPictureRatio = Num(a, TakeValue(a));
                    break;
                case "--silence-d":
                    o.Scan.SilenceMinDurationSec = Num(a, TakeValue(a));
                    break;
                case "--silence-n":
                    o.Scan.SilenceNoiseDb = Num(a, TakeValue(a));
                    break;
                case "--silence-only-min":
                    o.Scan.SilenceOnlyMinDurationSec = Num(a, TakeValue(a));
                    break;
                case "--scene":
                    if (val != null) throw new InvalidDataException("--scene 是开关，不接受取值");
                    o.Scan.UseSceneCut = true;
                    break;
                case "--scene-th":
                    o.Scan.SceneCutThreshold = Num(a, TakeValue(a));
                    break;
                case "--pair-window":
                    o.Scan.PairWindowSec = Num(a, TakeValue(a));
                    break;
                case "--merge-window":
                    o.Scan.MergeWindowSec = Num(a, TakeValue(a));
                    break;
                case "--snap-max":
                    o.Gen.SnapMaxSec = Num(a, TakeValue(a));
                    break;
                case "--snap-fallback":
                    o.Gen.SnapFallbackSec = Num(a, TakeValue(a));
                    break;
                case "--mpls":
                    if (!allowMpls)
                        throw new InvalidDataException("--autochapters-apply 的 mpls 是位置参数，不接受 --mpls");
                    o.Mpls = TakeValue(a);
                    break;
                default:
                    throw new InvalidDataException(
                        $"无法识别的参数：{original}（可用：--min-gap / --first-offset / --black-d / --black-pix / --black-ratio / "
                        + "--silence-d / --silence-n / --silence-only-min / --scene / --scene-th / --pair-window / --merge-window / --snap-max / --snap-fallback"
                        + (allowMpls ? " / --mpls" : "") + "）");
            }
        }
        o.Scan.Validate();
        o.Gen.Validate();
        return o;
    }

    /// <summary>报告里的检测统计（候选数量 / 来源 / 10 分钟分布 / 告警；分布时间以 <paramref name="originTicks"/> 为 0 点）。</summary>
    private static void AppendScanStats(StringBuilder sb, SceneScanResult scan, long originTicks)
    {
        sb.AppendLine("== 检测统计 ==");
        sb.AppendLine($"  黑场：{scan.BlackIntervals.Count} 段，累计 "
                      + $"{scan.BlackIntervals.Sum(x => x.DurationSec):F1} s（用时 {scan.VideoSeconds:F1} s）");
        sb.AppendLine(scan.AudioScanned
            ? $"  静音：{scan.SilenceIntervals.Count} 段，累计 {scan.SilenceIntervals.Sum(x => x.DurationSec):F1} s（用时 {scan.AudioSeconds:F1} s）"
            : $"  静音：未扫描（用时 {scan.AudioSeconds:F1} s）");
        sb.AppendLine(scan.SceneScanned
            ? $"  镜头切换：{scan.SceneCuts.Count} 个（用时 {scan.SceneSeconds:F1} s）"
            : "  镜头切换：未启用（--scene 开启）");
        var by = scan.CountByReason();
        sb.AppendLine($"  候选点：{scan.Candidates.Count} 个"
                      + (by.Count == 0 ? "" : "（" + string.Join(" / ", by.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value}")) + "）")
                      + $"；黑场+静音配对 {scan.PairedCount} 个，去重合并 {scan.MergedCount} 个");
        sb.AppendLine($"  静音单独成候选门槛：≥ {scan.SilenceOnlyMinDurationSec:0.###} s（黑场配对不受此限）");
        var dist = ChapterGenerator.Distribution(scan.Candidates, offsetTicks: originTicks);
        if (dist.Count > 0)
        {
            sb.AppendLine("  分布（按 10 分钟分桶，时间从 clip 首个 EP 入口点起算）：");
            foreach (var (range, count) in dist)
                sb.AppendLine($"    {range}  {count} 个");
        }
        foreach (var w in scan.Warnings) sb.AppendLine("  ⚠ " + w);
    }

    /// <summary>报告里的参数摘要（复现命令用）。</summary>
    private static string DescribeAutoChapterOptions(AutoChapterOptions o)
        => $"黑场 d={o.Scan.BlackMinDurationSec:0.###}s / pix_th={o.Scan.BlackPixelThreshold:0.###} / pic_th={o.Scan.BlackPictureRatio:0.###}；"
           + $"静音 n={o.Scan.SilenceNoiseDb:0.###}dB / d={o.Scan.SilenceMinDurationSec:0.###}s"
           + $"（单独成候选 ≥{o.Scan.SilenceOnlyMinDurationSec:0.###}s）；"
           + $"镜头切换 {(o.Scan.UseSceneCut ? $"开（阈值 {o.Scan.SceneCutThreshold:0.###}）" : "关")}；"
           + $"最小间隔 {o.Gen.MinGapSec:0.###}s；首章偏移 {o.Gen.FirstChapterOffsetSec:0.###}s；"
           + $"吸附 ≤{o.Gen.SnapMaxSec:0.###}s（前一个入口点兜底 {o.Gen.SnapFallbackSec:0.###}s）";

    /// <summary>候选点 → Mark 列表（type=1，时间 = clip 内 PTS 90kHz，PID = 不指向基本流）。</summary>
    private static List<Mark> PlanToMarks(ChapterPlan plan)
        => plan.Entries.Select(e => new Mark
        {
            Type = 1,
            PlayItemId = e.PlayItemId,
            TimeTicks = e.ClipPts90k,
            EsPid = PlaylistMarks.NoPid,
            Duration = 0,
        }).ToList();

    /// <summary>
    /// `--autochapters &lt;m2ts&gt; &lt;clpi目录&gt; &lt;输出作业文件&gt; &lt;报告&gt; [选项]`：
    /// 检测场景边界 → 吸附 EP_map → 生成与 --marks-set 兼容的作业文件（只写作业文件，不碰盘）。
    /// 退出码：0 成功；2 参数 / 检测 / 生成错误。
    /// </summary>
    private void RunAutoChapters(string[] argv)
    {
        var sb = new StringBuilder();
        int exit = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var m2tsPath = argv[1];
        var clpiDir = argv[2];
        var jobPath = argv[3];
        var reportPath = argv[4];

        try
        {
            if (!File.Exists(m2tsPath))
                throw new InvalidDataException($"m2ts 不存在：{m2tsPath}");
            if (!Directory.Exists(clpiDir) && !File.Exists(clpiDir))
                throw new InvalidDataException($"CLPI 目录不存在：{clpiDir}");
            var o = ParseAutoChapterOptions(argv, 5, allowMpls: true);

            var clip = ChapterGenerator.NormalizeClip(m2tsPath);
            sb.AppendLine("== 自动章节：场景检测 → 候选点 → 吸附 EP_map → 作业文件（不改盘） ==");
            sb.AppendLine($"m2ts       : {m2tsPath}（clip {clip}）");
            sb.AppendLine($"CLPI       : {clpiDir}");
            sb.AppendLine($"作业文件   : {jobPath}");
            sb.AppendLine($"播放列表   : {(o.Mpls == null ? "（未给 --mpls：作业时间以 clip 首个 EP_map 入口点为 0 点）" : o.Mpls)}");
            sb.AppendLine($"参数       : {DescribeAutoChapterOptions(o)}");
            sb.AppendLine();

            var scan = SceneScan.Scan(m2tsPath, o.Scan, line => { sb.AppendLine(line); RunLog.Append(line); });
            sb.AppendLine();
            // 分布图以 clip 首个 EP 入口点为 0 点（与候选的 clip PTS 口径一致）
            var clpiForOrigin = ChapterGenerator.ResolveClpi(clpiDir, clip);
            long originTicks = ChapterGenerator.ReadEpMap(clpiForOrigin)[0];
            AppendScanStats(sb, scan, originTicks);
            sb.AppendLine();

            ChapterPlan plan = o.Mpls != null
                ? ChapterGenerator.GenerateForPlaylist(o.Mpls, clip, clpiDir, scan.Candidates, o.Gen,
                                                       line => { sb.AppendLine(line); RunLog.Append(line); })
                : ChapterGenerator.Generate(scan.Candidates, clpiDir, o.Gen, clip,
                                            line => { sb.AppendLine(line); RunLog.Append(line); });
            sb.AppendLine($"CLPI       : {plan.ClpiPath}（EP_map 入口点 {plan.EpEntries} 个）");
            if (plan.HasPlaylistContext)
                sb.AppendLine($"覆盖 PI    : {string.Join("/", plan.CoveredPlayItems.Select(x => "#" + (x + 1)))}"
                              + $"（共 {MplsParser.Parse(o.Mpls!).PlayItems.Count} 个）");
            sb.AppendLine();
            sb.Append(ChapterGenerator.FormatPreview(plan, plan.HasPlaylistContext));
            sb.AppendLine();
            sb.Append(ChapterGenerator.FormatDropped(plan));
            foreach (var w in plan.Warnings) sb.AppendLine("⚠ " + w);

            int written = ChapterGenerator.WriteJobFile(jobPath, plan);
            sb.AppendLine();
            sb.AppendLine($"== 作业文件 ==  {jobPath}  共 {written} 条章节点（type=1）");
            if (!plan.HasPlaylistContext)
                sb.AppendLine("  说明：未给 --mpls 时 time 是从该 clip 首个 EP_map 入口点起算的时间；"
                              + "只有播放列表 in_time 正好等于该入口点（单 PI 正片常见）才能直接 --marks-set。"
                              + "更稳的做法：加 --mpls <mpls> 重新生成，时间会换算成真实播放列表时间轴并带上 PI 序号。");

            // 自检：作业文件回读（条数 / 类型 / 时间），确认 --marks-set 能按同样语义解析
            var back = ChapterGenerator.ReadJobFile(jobPath);
            if (back.Count != plan.Entries.Count)
                throw new InvalidDataException($"自检失败：作业文件回读 {back.Count} 行，期望 {plan.Entries.Count} 行");
            for (int i = 0; i < back.Count; i++)
            {
                if (back[i].Type != 1)
                    throw new InvalidDataException($"自检失败：作业文件第 {i + 1} 行 type={back[i].Type}，期望 1");
                if (back[i].PlaylistTicks != plan.Entries[i].PlaylistTicks)
                    throw new InvalidDataException(
                        $"自检失败：作业文件第 {i + 1} 行时间 {back[i].PlaylistTicks}，期望 {plan.Entries[i].PlaylistTicks}");
            }
            sb.AppendLine($"自检：作业文件回读一致 ✓（{back.Count} 条，类型 / 时间均一致）");

            sb.AppendLine();
            sb.AppendLine("下一步（写回副本，不动源盘）：");
            var mplsForExample = o.Mpls ?? @"<播放列表.mpls>";
            sb.AppendLine($"  BDTool.exe --marks-set \"{mplsForExample}\" \"{jobPath}\" \"<输出.mpls>\" \"<报告>\"");
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        sw.Stop();
        sb.AppendLine();
        sb.AppendLine($"耗时 {sw.Elapsed.TotalSeconds:F1} s");
        var text = sb.ToString();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text);
        Shutdown(exit);
    }

    /// <summary>
    /// `--autochapters-apply &lt;mpls&gt; &lt;m2ts&gt; &lt;clpi目录&gt; &lt;报告&gt; [选项]`：
    /// 现场检测并直接把章节写回该 MPLS（先备份 &lt;mpls&gt;.bak），只改 PlayListMark 段；写完 --marks 回读校验。
    /// 退出码：0 成功；2 参数 / 检测 / 写回错误（失败不留半成品、不删备份）。
    /// </summary>
    private void RunAutoChaptersApply(string[] argv)
    {
        var sb = new StringBuilder();
        int exit = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var mplsPath = argv[1];
        var m2tsPath = argv[2];
        var clpiDir = argv[3];
        var reportPath = argv[4];

        try
        {
            if (!File.Exists(mplsPath))
                throw new InvalidDataException($"MPLS 不存在：{mplsPath}");
            if (!File.Exists(m2tsPath))
                throw new InvalidDataException($"m2ts 不存在：{m2tsPath}");
            if (!Directory.Exists(clpiDir) && !File.Exists(clpiDir))
                throw new InvalidDataException($"CLPI 目录不存在：{clpiDir}");
            var o = ParseAutoChapterOptions(argv, 5, allowMpls: false);

            var clip = ChapterGenerator.NormalizeClip(m2tsPath);
            var oldSec = PlaylistMarks.ReadSection(mplsPath);
            int oldChapters = oldSec.Marks.Count(m => m.Type == 1);

            sb.AppendLine("== 自动章节：检测 → 生成 → 写回 MPLS（先备份 .bak，只改 PlayListMark 段） ==");
            sb.AppendLine($"MPLS       : {mplsPath}");
            sb.AppendLine($"m2ts       : {m2tsPath}（clip {clip}）");
            sb.AppendLine($"CLPI       : {clpiDir}");
            sb.AppendLine($"参数       : {DescribeAutoChapterOptions(o)}");
            sb.AppendLine($"原章节     : {oldChapters} 个（MPLS 原有 mark {oldSec.Count} 个）");
            sb.AppendLine();

            var scan = SceneScan.Scan(m2tsPath, o.Scan, line => { sb.AppendLine(line); RunLog.Append(line); });
            sb.AppendLine();
            var clpiForOrigin = ChapterGenerator.ResolveClpi(clpiDir, clip);
            long originTicks = ChapterGenerator.ReadEpMap(clpiForOrigin)[0];
            AppendScanStats(sb, scan, originTicks);
            sb.AppendLine();

            var plan = ChapterGenerator.GenerateForPlaylist(mplsPath, clip, clpiDir, scan.Candidates, o.Gen,
                                                            line => { sb.AppendLine(line); RunLog.Append(line); });
            sb.AppendLine($"CLPI       : {plan.ClpiPath}（EP_map 入口点 {plan.EpEntries} 个）");
            sb.AppendLine($"覆盖 PI    : {string.Join("/", plan.CoveredPlayItems.Select(x => "#" + (x + 1)))}");
            sb.AppendLine();
            sb.Append(ChapterGenerator.FormatPreview(plan, absolutePlaylist: true));
            sb.AppendLine();
            sb.Append(ChapterGenerator.FormatDropped(plan));
            foreach (var w in plan.Warnings) sb.AppendLine("⚠ " + w);

            if (plan.Entries.Count == 0)
                throw new InvalidDataException("没有生成任何章节：拒绝写回（避免把原章节清空）");
            var marks = PlanToMarks(plan);

            // ---- 1. 备份 ----
            var backup = NextAutoChapterBackupPath(mplsPath);
            File.Copy(mplsPath, backup, overwrite: false);
            string srcHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(mplsPath)));
            string bakHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(backup)));
            if (!srcHash.Equals(bakHash, StringComparison.Ordinal))
                throw new InvalidDataException($"备份校验失败：{backup} 与原 MPLS SHA-256 不一致");

            // ---- 2. 写临时文件 → 原子替换（PlaylistMarks.Write 内含段外字节逐字节自检）----
            var temp = mplsPath + ".autochapters.tmp";
            var log = new List<string>();
            string summary;
            try
            {
                summary = PlaylistMarks.Write(mplsPath, temp, marks, log.Add);
                FileTransaction.MakeWritable(mplsPath);
                File.Move(temp, mplsPath, overwrite: true);
            }
            catch
            {
                FileTransaction.TryDelete(temp);
                throw;
            }

            // ---- 3. 回读（--marks 同路径）----
            var backSec = PlaylistMarks.ReadSection(mplsPath);
            var timeline = PlaylistTimeline.Build(mplsPath);
            int newChapters = backSec.Marks.Count(m => m.Type == 1);
            sb.AppendLine();
            sb.AppendLine("== 写回结果 ==");
            sb.AppendLine($"  备份：{backup}（SHA-256 已核对）");
            sb.AppendLine($"  {summary}");
            long srcLen = new FileInfo(backup).Length;
            long dstLen = new FileInfo(mplsPath).Length;
            sb.AppendLine($"  文件：{srcLen} → {dstLen} 字节（{(dstLen >= srcLen ? "+" : "")}{dstLen - srcLen}；"
                          + $"原 mark {oldSec.Count} → {backSec.Count} 个）");
            foreach (var l in log) sb.AppendLine("  " + l);
            if (newChapters != marks.Count)
                throw new InvalidDataException($"回读失败：{newChapters} 个章节点，期望 {marks.Count}");
            sb.AppendLine($"  回读：{newChapters} 个章节点 ✓");
            sb.AppendLine();
            sb.AppendLine("== --marks 回读（播放列表时间轴） ==");
            bool timeOk = backSec.Marks.Count == plan.Entries.Count;
            for (int i = 0; i < backSec.Marks.Count; i++)
            {
                var m = backSec.Marks[i];
                var mapped = PlaylistMarks.ToPlaylistTicks(timeline, m.PlayItemId, m.TimeTicks);
                string t = mapped is long tt ? PlaylistMarks.FormatTime(tt) : "--:--:--.---";
                string note = "";
                if (i < plan.Entries.Count)
                {
                    if (mapped is long tt2 && tt2 != plan.Entries[i].PlaylistTicks)
                    {
                        timeOk = false;
                        note = $"  ⚠ 与生成计划 {PlaylistMarks.FormatTime(plan.Entries[i].PlaylistTicks)} 不一致";
                    }
                }
                sb.AppendLine($"  #{i + 1}  PI#{m.PlayItemId + 1}  {t}  type={m.Type}  mark_time_stamp(45kHz)={m.TimeTicks / 2}{note}");
            }
            if (!timeOk)
                throw new InvalidDataException("回读时间与生成计划不一致（写回结果不可信，请用备份还原）");
            sb.AppendLine("  自检：--marks 回读时间与生成计划逐条一致 ✓");
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        sw.Stop();
        sb.AppendLine();
        sb.AppendLine($"耗时 {sw.Elapsed.TotalSeconds:F1} s");
        var text = sb.ToString();
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text);
        Shutdown(exit);
    }

    /// <summary>给 &lt;mpls&gt;.bak 找第一个不存在的备份名（.bak / .bak2 / …），不覆盖已有备份。</summary>
    private static string NextAutoChapterBackupPath(string mplsPath)
    {
        var candidate = mplsPath + ".bak";
        for (int i = 2; File.Exists(candidate) && i <= 99; i++)
            candidate = mplsPath + $".bak{i}";
        return candidate;
    }

    // ================================================================ 轨道提取保存（--extract / --extract-pid / --extract-all）

    /// <summary>解析命令行 PID 参数（十六进制，可带 0x）。</summary>
    private static ushort ParsePidArgument(string text)
    {
        if (!TrackExtractor.TryParsePid(text, out var pid))
            throw new InvalidDataException($"PID 参数不是合法的十六进制数（例：1100 / 0x1100）：{text}");
        return pid;
    }

    /// <summary>写报告 + 同时输出到控制台（UTF-8）。</summary>
    private static void WriteExtractReport(string reportPath, string text)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Console.Write(text);
        WriteReport(reportPath, text.EndsWith('\n') ? text : text + Environment.NewLine);
    }

    /// <summary>把提取警告追加到报告。</summary>
    private static void AppendExtractWarnings(StringBuilder sb, ExtractResult? r)
    {
        if (r == null || r.Warnings.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine($"警告（{r.Warnings.Count} 条）：");
        foreach (var w in r.Warnings.Take(40)) sb.AppendLine("  ⚠ " + w);
        if (r.Warnings.Count > 40) sb.AppendLine($"  …其余 {r.Warnings.Count - 40} 条未列出");
    }

    /// <summary>
    /// `--extract &lt;BDMV&gt; &lt;mpls&gt; &lt;PIDhex&gt; &lt;输出文件&gt; &lt;报告&gt;`：
    /// 按播放列表把一条轨道抽成标准文件；各 PI 按其 in/out 裁剪，PTS 映射到播放列表时间轴。
    /// 类型优先取 STN 的 coding_type，取不到时用 PMT/流头识别。
    /// </summary>
    private void RunExtract(string[] args)
    {
        string outPath = args[4];
        var sb = new StringBuilder();
        var logLines = new List<string>();
        ExtractResult? result = null;
        int exit = 0;
        try
        {
            var bdmvArg = args[1];
            var mplsArg = args[2];
            var pid = ParsePidArgument(args[3]);
            var report = args[5];

            var bdmv = Bdmv.Resolve(bdmvArg) ?? throw new InvalidDataException($"找不到 BDMV 目录：{bdmvArg}");
            var mpls = TrackExtractor.PlaylistPath(bdmv, mplsArg);
            var pl = MplsParser.Parse(mpls);
            var track = TrackExtractor.ListPlaylistTracks(bdmv, mpls).FirstOrDefault(t => t.Pid == pid);
            if (track is { Kind: null })
                throw new InvalidDataException($"PID 0x{pid:X4} 的编码不受支持（coding_type=0x{track.CodingType:X2} / {track.Codec}）");

            ExtractKind kind;
            string kindSource;
            if (track?.Kind is { } k)
            {
                kind = k;
                kindSource = "播放列表 STN";
            }
            else
            {
                var pi = pl.PlayItems.FirstOrDefault(p => p.Streams.Any(s => s.Pid == pid)) ?? pl.PlayItems.FirstOrDefault()
                         ?? throw new InvalidDataException("播放列表里没有 PlayItem");
                var clip = Path.Combine(bdmv, "STREAM", pi.Clip + ".m2ts");
                kind = TrackExtractor.DetectKind(clip, pid)
                       ?? throw new InvalidDataException(
                           $"无法识别 PID 0x{pid:X4} 的格式（播放列表 STN 与 PMT 里都没有，或编码不受支持）");
                kindSource = "PMT / 流头识别";
            }

            sb.AppendLine("== 轨道提取报告 ==");
            sb.AppendLine("命令      : --extract（按播放列表，自动按 PI 的 in/out 裁剪）");
            sb.AppendLine($"源盘      : {bdmv}");
            sb.AppendLine($"播放列表  : {Path.GetFileName(mpls)}（{pl.PlayItems.Count} PI / {pl.DurationText}）");
            sb.AppendLine($"PID       : 0x{pid:X4}" + (track != null ? $"（{track.Codec}，语言 {track.Language}）" : ""));
            sb.AppendLine($"类型      : {TrackExtractor.KindName(kind)}（{kindSource}）→ {TrackExtractor.Extension(kind)}");
            sb.AppendLine($"输出      : {Path.GetFullPath(outPath)}");
            sb.AppendLine();

            result = TrackExtractor.ExtractFromPlaylist(bdmv, mpls, pid, kind, outPath,
                log: s => { logLines.Add(s); Console.WriteLine("  " + s); });
            sb.Append(result.Summary);
            if (result.PayloadBytes <= 0)
                throw new InvalidDataException("提取结果为空（没有写到任何载荷），请确认 PID 是否正确");
            sb.AppendLine($"文件大小  : {new FileInfo(outPath).Length:N0} 字节");
            sb.AppendLine("结果      : 成功 ✓");
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            sb.AppendLine("结果      : 失败 ✗");
            exit = 2;
        }

        AppendExtractWarnings(sb, result);
        if (logLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("== 过程 ==");
            foreach (var line in logLines.Take(300)) sb.AppendLine("  " + line);
            if (logLines.Count > 300) sb.AppendLine($"  …另有 {logLines.Count - 300} 行未列出");
        }
        sb.AppendLine();
        sb.AppendLine(exit == 0 ? $"结论：轨道已保存（{Path.GetFullPath(outPath)}）" : "结论：提取失败，未产出可用文件");
        WriteExtractReport(args[5], sb.ToString());
        Shutdown(exit);
    }

    /// <summary>
    /// `--extract-pid &lt;m2ts&gt; &lt;PIDhex&gt; &lt;输出文件&gt; &lt;报告&gt;`：
    /// 直接从一条 m2ts 抽整条轨道（类型自动识别：先 PMT，再按首个 PES 载荷嗅探）。
    /// </summary>
    private void RunExtractPid(string[] args)
    {
        string m2ts = args[1];
        string outPath = args[3];
        var sb = new StringBuilder();
        ExtractResult? result = null;
        int exit = 0;
        try
        {
            var pid = ParsePidArgument(args[2]);
            if (!File.Exists(m2ts)) throw new InvalidDataException($"m2ts 不存在：{m2ts}");
            var kind = TrackExtractor.DetectKind(m2ts, pid)
                       ?? throw new InvalidDataException(
                           $"无法识别 PID 0x{pid:X4} 的格式：PMT 里没有该流，流头也不是 PGS/AC-3/E-AC-3/DTS/TrueHD/LPCM/AVC/HEVC"
                           + "（IG 菜单、文字字幕、MPEG-2 / VC-1 视频暂不支持）");

            sb.AppendLine("== 轨道提取报告 ==");
            sb.AppendLine("命令      : --extract-pid（直接从 m2ts 抽整条）");
            sb.AppendLine($"源文件    : {Path.GetFullPath(m2ts)}");
            sb.AppendLine($"PID       : 0x{pid:X4}");
            sb.AppendLine($"类型      : {TrackExtractor.KindName(kind)}（PMT / 流头识别）→ {TrackExtractor.Extension(kind)}");
            sb.AppendLine($"输出      : {Path.GetFullPath(outPath)}");
            sb.AppendLine();

            result = TrackExtractor.Extract(m2ts, pid, kind, outPath, log: s => Console.WriteLine("  " + s));
            sb.Append(result.Summary);
            if (result.PayloadBytes <= 0)
                throw new InvalidDataException("提取结果为空（没有写到任何载荷），请确认 PID 是否正确");
            sb.AppendLine($"文件大小  : {new FileInfo(outPath).Length:N0} 字节");
            sb.AppendLine("结果      : 成功 ✓");
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            sb.AppendLine("结果      : 失败 ✗");
            exit = 2;
        }

        AppendExtractWarnings(sb, result);
        sb.AppendLine();
        sb.AppendLine(exit == 0 ? $"结论：轨道已保存（{Path.GetFullPath(outPath)}）" : "结论：提取失败，未产出可用文件");
        WriteExtractReport(args[4], sb.ToString());
        Shutdown(exit);
    }

    /// <summary>
    /// `--extract-all &lt;BDMV&gt; &lt;mpls&gt; &lt;输出目录&gt; &lt;报告&gt;`：
    /// 把一个播放列表里所有可提取的轨道抽到输出目录，命名 &lt;mpls&gt;_&lt;pid&gt;_&lt;语言&gt;.&lt;扩展名&gt;。
    /// 只扫每个 clip 一遍（多轨同时分流）。不支持的流（IG 菜单 / 文字字幕 / MPEG-2 / VC-1）列出后跳过。
    /// </summary>
    private void RunExtractAll(string[] args)
    {
        var sb = new StringBuilder();
        var logLines = new List<string>();
        List<ExtractAllItem>? items = null;
        int exit = 0;
        try
        {
            var bdmvArg = args[1];
            var mplsArg = args[2];
            var outDir = args[3];
            var bdmv = Bdmv.Resolve(bdmvArg) ?? throw new InvalidDataException($"找不到 BDMV 目录：{bdmvArg}");
            var mpls = TrackExtractor.PlaylistPath(bdmv, mplsArg);
            var pl = MplsParser.Parse(mpls);

            sb.AppendLine("== 轨道批量提取报告 ==");
            sb.AppendLine("命令      : --extract-all（播放列表全部轨道）");
            sb.AppendLine($"源盘      : {bdmv}");
            sb.AppendLine($"播放列表  : {Path.GetFileName(mpls)}（{pl.PlayItems.Count} PI / {pl.DurationText}）");
            sb.AppendLine($"输出目录  : {Path.GetFullPath(outDir)}");
            sb.AppendLine();

            items = TrackExtractor.ExtractAllFromPlaylist(bdmv, mpls, outDir,
                log: s => { logLines.Add(s); Console.WriteLine("  " + s); });

            sb.AppendLine("PID     类型             语言  文件                                        字节        时长        结果");
            sb.AppendLine(new string('-', 120));
            foreach (var it in items)
            {
                var file = it.OutputPath.Length > 0 ? Path.GetFileName(it.OutputPath) : "-";
                var bytes = it.Result != null ? it.Result.PayloadBytes.ToString("N0") : "-";
                var dur = it.Result != null
                    ? TimeSpan.FromSeconds(Math.Max(0, it.Result.DurationSeconds)).ToString(@"hh\:mm\:ss\.fff")
                    : "-";
                var status = it.Error != null ? "✗ " + it.Error : "✓";
                sb.AppendLine($"{("0x" + it.Pid.ToString("X4")),-8} {it.KindText,-16} {it.Language,-5} {file,-44} {bytes,11} {dur,11}  {status}");
            }
            var failed = items.Count(i => i.Error != null);
            var ok = items.Count(i => i.Result != null);
            sb.AppendLine();
            sb.AppendLine($"汇总：成功 {ok} / 失败 {failed} / 共 {items.Count} 条（不支持的编码也计入失败并列出原因）");
            exit = failed > 0 ? 2 : 0;
        }
        catch (Exception ex)
        {
            sb.AppendLine();
            sb.AppendLine("ERROR: " + ex.Message);
            exit = 2;
        }

        if (items != null)
        {
            var bad = items.Where(i => i.Result?.Warnings.Count > 0).ToList();
            if (bad.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("== 警告 ==");
                foreach (var it in bad.Take(12))
                {
                    sb.AppendLine($"[0x{it.Pid:X4} {it.KindText}]");
                    foreach (var w in it.Result!.Warnings.Take(8)) sb.AppendLine("  ⚠ " + w);
                }
                if (bad.Count > 12) sb.AppendLine($"…另有 {bad.Count - 12} 条轨道有警告未列出");
            }
        }
        if (logLines.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("== 过程 ==");
            foreach (var line in logLines.Take(400)) sb.AppendLine("  " + line);
            if (logLines.Count > 400) sb.AppendLine($"  …另有 {logLines.Count - 400} 行未列出");
        }
        sb.AppendLine();
        sb.AppendLine(exit == 0 ? "结论：全部轨道已保存" : "结论：部分轨道未能提取（见上表）");
        WriteExtractReport(args[4], sb.ToString());
        Shutdown(exit);
    }

    private static void Dump(string path, string outFile)
    {
        var sb = new StringBuilder();

        var bdmv = Bdmv.Resolve(path);
        if (bdmv == null) { sb.AppendLine("BDMV NOT FOUND: " + path); WriteReport(outFile, sb.ToString()); return; }

        sb.AppendLine("BDMV: " + bdmv);

        var plDir = Path.Combine(bdmv, "PLAYLIST");
        if (!Directory.Exists(plDir)) { sb.AppendLine("NO PLAYLIST"); WriteReport(outFile, sb.ToString()); return; }

        foreach (var f in Directory.GetFiles(plDir, "*.mpls").OrderBy(x => x, StringComparer.Ordinal))
        {
            try
            {
                var pl = MplsParser.Parse(f);
                sb.AppendLine($"{pl.Name}  ver=0x{pl.Version:X8}  {pl.DurationText}  PI={pl.PlayItems.Count}  SubPath={pl.SubPathCount}");
                foreach (var w in pl.Warnings) sb.AppendLine("  WARN: " + w);
                foreach (var pi in pl.PlayItems)
                {
                    sb.AppendLine($"  PI {pi.Clip} {pi.Codec} conn={pi.ConnectionCondition} in={pi.InTime} out={pi.OutTime} {pi.DurationText}");
                    foreach (var s in pi.Streams)
                        sb.AppendLine($"     #{s.Index} PID=0x{s.Pid:X4} type=0x{s.StreamType:X2} {s.Kind,-6} {s.Codec,-14} lang={s.Language,-4} {s.Attributes}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine(Path.GetFileName(f) + "  ERROR: " + ex.Message);
            }
        }

        WriteReport(outFile, sb.ToString());
    }
}
