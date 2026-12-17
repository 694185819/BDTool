using System.Diagnostics;
using System.IO;
using System.Text;
using BDTool.Engine;
using L = BDTool.Localization.Strings;

namespace BDTool;

/// <summary>
/// 界面新增功能实际执行的引擎调用（只调用 Engine 层已有能力，不改引擎行为）。
/// 集中到这个小类的原因：GUI 按钮与自动化验证跑的是同一份代码，参数映射一目了然——
///   · 生成 AC-3 伴轨  = --mkac3 &lt;THD&gt; &lt;同目录同名.ac3&gt; 640 &lt;报告&gt;
///   · 章节保存        = --marks-set &lt;mpls&gt; &lt;作业&gt; &lt;临时mpls&gt; &lt;报告&gt;（再把临时文件换回源 mpls）
///   · 字幕整体偏移    = --sup-shift &lt;输入SUP&gt; &lt;输出SUP&gt; &lt;毫秒&gt; &lt;报告&gt;
///   · 肉酱盘一键注入  = 复制盘结构 + --split + --injectclips + --finish
/// </summary>
public static class GuiTasks
{
    /// <summary>界面上「生成 AC-3 伴轨」的默认码率（kbps）。</summary>
    public const int DefaultAc3Kbps = 640;

    // ================================================================ 1. TrueHD + AC-3 伴轨

    /// <summary>伴轨输出路径：THD 同目录 &lt;name&gt;.ac3（与命令行 --mkac3 的约定一致）。</summary>
    public static string CompanionAc3Path(string thdPath)
    {
        var full = Path.GetFullPath(thdPath);
        var dir = Path.GetDirectoryName(full) ?? "";
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + ".ac3");
    }

    public sealed class Ac3Result
    {
        public string OutputPath = "";
        public string Report = "";
    }

    /// <summary>调 Ac3Creator 生成 TrueHD 的 AC-3 伴轨（等价于 --mkac3 640）。</summary>
    public static Ac3Result CreateAc3Companion(string thdPath, int bitrateKbps, Action<string>? log = null)
    {
        var outPath = CompanionAc3Path(thdPath);
        var report = Ac3Creator.Run(thdPath, outPath, bitrateKbps, log);   // 失败抛 Ac3Creator.CreateException
        return new Ac3Result { OutputPath = outPath, Report = report };
    }

    // ================================================================ 2. 章节保存

    public sealed class ChapterSaveResult
    {
        public bool Ok;
        public string Summary = "";
        public string BackupPath = "";
    }

    /// <summary>
    /// 把编辑后的 mark 列表写回源播放列表：先备份 &lt;mpls&gt;.bak，再用 PlaylistMarks.Write 写到临时文件，
    /// 最后把临时文件换回源文件（Write 内部已做“重读一致 + 段外逐字节不变”自检）。
    /// </summary>
    public static ChapterSaveResult SaveChapters(string mplsPath, List<Mark> marks, Action<string>? log = null)
    {
        var src = Path.GetFullPath(mplsPath);
        if (!File.Exists(src)) throw new InvalidDataException("MPLS 不存在：" + src);
        var bak = src + ".bak";
        var tmp = src + ".marks-new";
        try
        {
            File.Copy(src, bak, true);
            log?.Invoke($"已备份：{Path.GetFileName(bak)}");
            var summary = PlaylistMarks.Write(src, tmp, marks, log);   // 失败抛异常，源文件不会被改
            long srcLen = new FileInfo(src).Length;
            File.Copy(tmp, src, true);
            var back = PlaylistMarks.Read(src);
            if (back.Count != marks.Count)
                throw new InvalidDataException($"保存后重读 mark 数 {back.Count} != 写入 {marks.Count}");
            log?.Invoke(summary);
            return new ChapterSaveResult { Ok = true, Summary = summary, BackupPath = bak };
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // ================================================================ 3. 字幕整体偏移

    /// <summary>把 SUP 的整体时间轴平移 shiftMs 毫秒（等价于 --sup-shift）。</summary>
    public static SupShiftResult ShiftSubtitle(string srcSup, string dstSup, long shiftMs) =>
        SupShift.Shift(srcSup, dstSup, shiftMs);

    // ================================================================ 4. 肉酱盘一键注入

    public sealed class BranchJob
    {
        /// <summary>源 BDMV 根目录（含 STREAM / PLAYLIST / CLIPINF）。</summary>
        public string SourceBdmv = "";

        /// <summary>成品根目录（其下创建 BDMV）。</summary>
        public string OutputRoot = "";

        /// <summary>要注入的播放列表 mpls 完整路径。</summary>
        public string MplsPath = "";

        /// <summary>字幕 SUP 完整路径。</summary>
        public string SupPath = "";

        /// <summary>新字幕 PID（十进制；界面上按十六进制输入）。</summary>
        public ushort Pid = 0x12A0;

        /// <summary>字幕语言码（3 位，如 zho / jpn）。</summary>
        public string Language = "zho";
    }

    public sealed class BranchResult
    {
        public bool Ok;
        public string OutputBdmv = "";
        public string ReportPath = "";
        public string Summary = "";
        public int ClipCount;
    }

    /// <summary>
    /// 肉酱盘一键注入：复制盘结构 → 按 clip 拆字幕 → 逐 clip 注入 → 重建各 clip 的 CLPI 并给每个 PI 追加流。
    /// 与命令行等价：--split / --injectclips / --finish（PID、语言、字幕路径原样传递）。
    /// </summary>
    public static BranchResult RunBranchInjection(BranchJob job, Action<string>? log,
                                                  Action<int, string>? progress, CancellationToken token)
    {
        var r = new BranchResult();
        void Say(string s) => log?.Invoke(s);
        void Prog(int pct, string msg) => progress?.Invoke(Math.Clamp(pct, 0, 100), msg);

        var srcBdmv = Path.GetFullPath(job.SourceBdmv);
        var mplsPath = Path.GetFullPath(job.MplsPath);
        var supPath = Path.GetFullPath(job.SupPath);
        var lang = (job.Language ?? "").Trim().ToLowerInvariant();
        if (lang.Length != 3) lang = "zho";

        try
        {
            if (!Directory.Exists(srcBdmv)) throw new InvalidDataException("源 BDMV 不存在：" + srcBdmv);
            if (!File.Exists(mplsPath)) throw new InvalidDataException("播放列表不存在：" + mplsPath);
            if (!File.Exists(supPath)) throw new InvalidDataException("字幕 SUP 不存在：" + supPath);

            var root = string.IsNullOrWhiteSpace(job.OutputRoot)
                ? Path.Combine(Path.GetDirectoryName(srcBdmv) ?? ".", "肉酱盘成品_" + DateTime.Now.ToString("yyyyMMdd_HHmm"))
                : Path.GetFullPath(job.OutputRoot);
            Directory.CreateDirectory(root);
            var outBdmv = Path.Combine(root, "BDMV");
            r.OutputBdmv = outBdmv;

            // 输出目录不能就是源盘（会边读边写同一批文件）
            if (string.Equals(outBdmv.TrimEnd('\\', '/'), srcBdmv.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("输出目录与源 BDMV 相同，请换一个成品目录");
            if (srcBdmv.StartsWith(outBdmv.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("源 BDMV 位于输出目录内部，请换一个成品目录");

            // 0. 复制盘结构（保留上一版为 BDMV.old，失败可回滚）
            var backup = outBdmv + ".old";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(outBdmv))
            {
                try { Directory.Move(outBdmv, backup); Say("已把上一版改名到 BDMV.old"); }
                catch (Exception ex) { Say("备份旧版失败：" + ex.Message); }
            }
            Directory.CreateDirectory(outBdmv);

            try
            {
                long srcTotal = 0;
                foreach (var f in Directory.GetFiles(srcBdmv, "*", SearchOption.AllDirectories))
                    srcTotal += new FileInfo(f).Length;
                Say(L.T("log.branchCopy", srcTotal / 1024.0 / 1024 / 1024));
                Prog(0, "复制盘结构");

                var rc = RunProcess("robocopy",
                    $"\"{srcBdmv}\" \"{outBdmv}\" /E /NFL /NDL /NJH /NJS /NP",
                    log, token,
                    () => srcTotal <= 0 ? 100 : (int)Math.Min(100, DirSize(outBdmv) * 100 / srcTotal),
                    (p, _) => Prog(p * 25 / 100, $"复制盘结构 {p}%"));
                if (token.IsCancellationRequested) { r.Summary = "已取消"; CleanupFailed(outBdmv, backup); return r; }
                if (rc > 7) throw new IOException($"robocopy 复制盘结构失败，退出码 {rc}");
                Say(L.T("log.branchCopyDone", rc));
                Prog(25, "复制盘结构 100%");

                // 1. 拆分字幕（--split 等价）：每个 clip 一个 SUP，时间换算成 clip 内绝对 PTS
                var supDir = Path.Combine(root, "_sup");
                Say(L.T("log.branchSplit", Path.GetFileName(mplsPath), Path.GetFileName(supPath)));
                Prog(28, "拆分字幕");
                var slices = PlaylistInjection.SplitByClip(mplsPath, supPath, supDir, s => Say("  " + s));
                if (slices.Count == 0) throw new InvalidDataException("字幕没有落在任何 clip 内，未执行注入");
                r.ClipCount = slices.Count;

                // 2. 逐 clip 注入（--injectclips 等价）：基准 PTS 传 0（split 已写入 clip 内绝对 PTS）；
                //    排期位移按 clip 实测 ATS/PTS 对齐（部分盘 PTS×300 与源 ATS 差整数个 ATS 回绕周期）
                var injected = new List<string>();
                for (int i = 0; i < slices.Count; i++)
                {
                    if (token.IsCancellationRequested) { r.Summary = "已取消"; CleanupFailed(outBdmv, backup); return r; }
                    var sl = slices[i];
                    var srcClip = Path.Combine(srcBdmv, "STREAM", sl.Clip + ".m2ts");
                    if (!File.Exists(srcClip)) { Say($"✗ {sl.Clip}.m2ts 不存在，跳过"); continue; }
                    var dstClip = Path.Combine(outBdmv, "STREAM", sl.Clip + ".m2ts");
                    var align = ClipPtAlignment.Compute(srcClip);
                    // PMT PID 从源 CLPI 的 ProgramInfo 读（读不到回退 0x0100），不再硬编码
                    ushort pmtPidGui = ClpiFile.ReadPmtPid(Path.Combine(srcBdmv, "CLIPINF", sl.Clip + ".clpi"));
                    if (pmtPidGui == 0) pmtPidGui = 0x0100;
                    var spec = new TrackSpec
                    {
                        Kind = TrackKind.Subtitle,
                        Pid = job.Pid,
                        Language = lang,
                        DelayMs = 0,
                        Path = sl.SupPath,
                    };
                    var sr = M2tsSplicer.Splice(srcClip, dstClip, pmtPidGui, new HashSet<ushort>(),
                        new List<TrackSpec> { spec }, 0, align.DueShiftPts);
                    injected.Add(sl.Clip);
                    Say($"  {sl.Clip}: {sl.SegmentCount} 段字幕  {align.Text}  {sr.Message}");
                    Prog(30 + (int)(50.0 * (i + 1) / slices.Count), "注入 clip");
                }
                if (injected.Count == 0) throw new InvalidDataException("没有任何 clip 注入成功（STREAM 里可能缺对应文件）");

                // 3. 收尾（--finish 等价）：重建每个注入 clip 的 CLPI，再给播放列表每个 PI 追加流
                var mplsName = Path.GetFileName(mplsPath);
                var outMpls = Path.Combine(outBdmv, "PLAYLIST", mplsName);
                for (int i = 0; i < injected.Count; i++)
                {
                    if (token.IsCancellationRequested) { r.Summary = "已取消"; CleanupFailed(outBdmv, backup); return r; }
                    var clip = injected[i];
                    var m2ts = Path.Combine(outBdmv, "STREAM", clip + ".m2ts");
                    var clpi = Path.Combine(outBdmv, "CLIPINF", clip + ".clpi");
                    if (!File.Exists(m2ts) || !File.Exists(clpi)) { Say($"✗ {clip} 缺 m2ts / clpi，跳过收尾"); continue; }
                    var tmp = clpi + ".pg";
                    BdmvWriter.AppendPgToClpi(clpi, tmp, job.Pid, lang);
                    var vids = ClpiFile.VideoPidsOf(clpi);        // 从 ProgramInfo 取全部视频 PID（多视频流盘也能覆盖）
                    var scanEx = EpScan.ScanEx(m2ts, vids.Length > 0 ? vids : new[] { (ushort)0x1011 });
                    long pk = new FileInfo(m2ts).Length / 192;
                    ClpiRebuild.Rebuild(tmp, clpi, scanEx, pk);
                    File.Delete(tmp);
                    Say($"  {clip}: CLPI 已重建（{pk:N0} 包）");
                    Prog(80 + (int)(12.0 * (i + 1) / injected.Count), "重建 CLPI");
                }

                if (File.Exists(outMpls))
                {
                    var cur = outMpls;
                    var tmpM = outMpls + ".t";
                    int pis = MplsParser.Parse(outMpls).PlayItems.Count;
                    for (int i = 0; i < pis; i++)
                    {
                        if (token.IsCancellationRequested) { r.Summary = "已取消"; CleanupFailed(outBdmv, backup); return r; }
                        BdmvWriter.AppendPgToMpls(cur, tmpM, job.Pid, lang, i);
                        File.Copy(tmpM, cur, true);
                    }
                    if (File.Exists(tmpM)) File.Delete(tmpM);
                    Say($"  {mplsName}: {pis} 个 PI 已追加 0x{job.Pid:X4}（{lang}）");
                    Prog(95, "重建 MPLS");
                }
                else
                {
                    Say($"⚠ 成品里缺少 PLAYLIST/{mplsName}，只注入 clip，未改播放列表");
                }

                // 盘内一致性：改过的 CLIPINF/PLAYLIST 同步到 BDMV\BACKUP；源盘 CERTIFICATE 带到成品根目录
                try
                {
                    BackupSync.Sync(outBdmv, injected, new[] { Path.GetFileName(mplsPath) }, Say);
                    BackupSync.CopyCertificate(srcBdmv, root, Say);
                }
                catch (Exception ex) { Say("BACKUP/CERTIFICATE 同步失败：" + ex.Message); }

                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                Prog(100, "完成");
                r.Ok = true;
                r.Summary = L.T("log.branchDone", injected.Count, job.Pid, lang);
                WriteBranchReport(root, job, injected, slices.Count, r.Summary);
                return r;
            }
            catch
            {
                CleanupFailed(outBdmv, backup);
                throw;
            }
        }
        catch (Exception ex)
        {
            Say(L.T("log.branchFail", ex.Message));
            r.Ok = false;
            r.Summary = ex.Message;
            return r;
        }
    }

    private static void CleanupFailed(string outBdmv, string backup)
    {
        try
        {
            if (Directory.Exists(outBdmv)) Directory.Delete(outBdmv, true);
            if (Directory.Exists(backup)) Directory.Move(backup, outBdmv);
        }
        catch { /* 回滚失败不掩盖原始异常 */ }
    }

    private static void WriteBranchReport(string root, BranchJob job, List<string> clips, int totalSlices, string summary)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("== 肉酱盘一键注入报告 ==");
            sb.AppendLine($"源盘      : {job.SourceBdmv}");
            sb.AppendLine($"播放列表  : {job.MplsPath}");
            sb.AppendLine($"字幕 SUP  : {job.SupPath}");
            sb.AppendLine($"新 PID    : 0x{job.Pid:X4}  语言 {job.Language}");
            sb.AppendLine($"拆分段数  : {totalSlices} 个 clip 有字幕，注入 {clips.Count} 个 clip");
            foreach (var c in clips) sb.AppendLine("  已注入 " + c);
            sb.AppendLine("结果      : " + summary);
            sb.AppendLine($"成品 BDMV : {Path.Combine(root, "BDMV")}");
            sb.AppendLine("等价命令  : --split / --injectclips / --finish（PID / 语言 / SUP 与界面一致）");
            var report = Path.Combine(root, "branch_injection_report.txt");
            File.WriteAllText(report, sb.ToString(), new UTF8Encoding(false));
        }
        catch { /* 报告写失败不影响成品 */ }
    }

    private static long DirSize(string dir)
    {
        try { return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); }
        catch { return 0; }
    }

    /// <summary>跑子进程（robocopy），支持取消与进度轮询。</summary>
    private static int RunProcess(string file, string args, Action<string>? log, CancellationToken token,
                                  Func<int>? poll, Action<int, string>? report)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi) ?? throw new IOException("无法启动 " + file);
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        while (!p.WaitForExit(500))
        {
            if (token.IsCancellationRequested)
            {
                try { p.Kill(true); } catch { }
                break;
            }
            if (poll != null && report != null) report(poll(), "");
        }
        return p.HasExited ? p.ExitCode : -1;
    }
}
