using System.Diagnostics;
using System.IO;
using System.Text;
using BDTool.Engine;

namespace BDTool;

/// <summary>界面构建管线的执行器：复制结构 → 重封装 → 补表，带进度与取消。</summary>
public static class BuildRunner
{
    public sealed class Options
    {
        public string SourceBdmv = "";
        public string OutputRoot = "";
        public string PlaylistFile = "";
        public string Clip = "";
        public HashSet<ushort> Remove = new();

        public List<BDTool.Engine.TrackSpec> Tracks = new();
        public int PiIndex;

        /// <summary>3D 双路注入：2D 路径注入 m2ts，3D 路径用"新 m2ts + 原 dependent 视图"重新交织 SSIF（仅 3D 盘可用）。</summary>
        public bool Dual3D;

        public Action<string>? Log;
        public Action<int, string>? Progress;
        public CancellationToken Token;
    }

    public sealed class Result
    {
        public bool Ok;
        public string OutputBdmv = "";
        public string OutputRoot = "";
        public string ReportPath = "";
        public string Summary = "";
    }

    public static Result Run(Options o)
    {
        // BDFix 式策略：成品必须落在独立目录里；用户选的目录只当"容器"
        var chosen = o.OutputRoot;
        string root = chosen;
        bool dirty = Directory.Exists(chosen) && Directory.EnumerateFileSystemEntries(chosen)
            .Any(p => !Path.GetFileName(p).Equals("BDMV", StringComparison.OrdinalIgnoreCase)
                   && !Path.GetFileName(p).Equals("CERTIFICATE", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(chosen) || dirty)
        {
            root = Path.Combine(string.IsNullOrWhiteSpace(chosen) ? "." : chosen,
                                "成品_" + DateTime.Now.ToString("yyyyMMdd_HHmm"));
            Directory.CreateDirectory(root);
        }
        var r = new Result { OutputBdmv = Path.Combine(root, "BDMV"), OutputRoot = root };
        o.Log?.Invoke($"成品目录：{root}");
        void L(string s) => o.Log?.Invoke(s);
        void P(int pct, string msg) => o.Progress?.Invoke(Math.Clamp(pct, 0, 100), msg);

        var srcBdmv = o.SourceBdmv;
        var outBdmv = r.OutputBdmv;

        // 多 PlayItem 播放列表（肉酱盘 / 循环式播放列表）：「开始构建」只改所选 PlayItem 的
        // STN 与它引用到的 clip，会留下其余 PI 仍指向旧流的不一致 → 直接拒绝，
        // 让用户改走「肉酱盘一键注入…」向导（或对单个 clip 用 --apply2）。
        try
        {
            var plPre = MplsParser.Parse(Path.Combine(srcBdmv, "PLAYLIST", o.PlaylistFile));
            if (plPre.PlayItems.Count > 1)
                return Fail(r, $"播放列表 {o.PlaylistFile} 有 {plPre.PlayItems.Count} 个 PlayItem（多段/肉酱盘），"
                             + "「开始构建」只按单段处理会留下不一致；请用「肉酱盘一键注入…」向导");
        }
        catch (Exception ex) { L("播放列表预检读取失败（继续）：" + ex.Message); }

        // 0. 上一次的产物改名备份，失败可回滚
        var backup = outBdmv + ".old";
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        if (Directory.Exists(outBdmv))
        {
            try { Directory.Move(outBdmv, backup); L("已把上一版改名到 BDMV.old"); }
            catch (Exception ex) { L("备份旧版失败：" + ex.Message); }
        }
        Directory.CreateDirectory(outBdmv);

        try
        {
            // 1. 复制结构（排除要被重封装的那个 clip）
            long srcTotal = 0;
            foreach (var f in Directory.GetFiles(srcBdmv, "*", SearchOption.AllDirectories))
                if (!f.EndsWith(o.Clip + ".m2ts", StringComparison.OrdinalIgnoreCase))
                    srcTotal += new FileInfo(f).Length;
            L($"复制盘结构（{srcTotal / 1024.0 / 1024 / 1024:F2} GB）…");
            P(0, "复制盘结构");

            var rc = RunProcess("robocopy",
                $"\"{srcBdmv}\" \"{outBdmv}\" /E /XF {o.Clip}.m2ts /NFL /NDL /NJH /NJS /NP",
                s => L(s), o.Token,
                () => (int)(DirSize(outBdmv) * 100 / Math.Max(1, srcTotal)),
                (p, _) => P(p * 30 / 100, $"复制盘结构 {p}%"));

            if (o.Token.IsCancellationRequested) return Fail(r, "已取消");
            L($"复制完成（robocopy {rc}）");
            try
            {
                foreach (var f in Directory.GetFiles(outBdmv, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
            }
            catch { }

            // 1.5 3D 双路注入：2D 注入 m2ts、3D 重新交织 SSIF（跳过 --apply2 的单路管线）
            if (o.Dual3D)
            {
                L("== 3D 双路注入模式 ==");
                P(35, "3D 双路注入中");
                var dualReport = o.OutputRoot.TrimEnd('\\', '/') + ".report.txt";
                r.ReportPath = dualReport;
                var dualLog = new StringBuilder();
                var dr = DualPathBuilder.Build(srcBdmv, outBdmv, o.PlaylistFile, o.Tracks, 0x1200, o.Remove,
                    s => { dualLog.AppendLine(s); L(s); });
                dualLog.AppendLine();
                dualLog.AppendLine("== 结果汇总 ==");
                dualLog.AppendLine("盘类型  : " + (dr.Is3D ? "3D 盘（检测到 SSIF，双路注入）" : "无 SSIF（只注入 m2ts 单路）"));
                dualLog.AppendLine("成功路径: " + dr.Ok);
                foreach (var d in dr.Details) dualLog.AppendLine("  " + d);
                if (dr.Warnings.Count > 0)
                {
                    dualLog.AppendLine("警告：");
                    foreach (var w in dr.Warnings) dualLog.AppendLine("  ⚠ " + w);
                }
                try { RunLog.WriteReport(dualReport, dualLog.ToString()); }
                catch (Exception ex) { L("3D 双路报告写入失败：" + ex.Message); }

                if (dr.Ok == 0) return Fail(r, "3D 双路注入失败");
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                r.Ok = true;
                r.Summary = dr.Is3D ? "3D 双路注入完成" : "单路注入完成";
                P(100, "完成");
                return r;
            }

            // 2. 写任务文件
            var jobPath = Path.Combine(Path.GetTempPath(), "bdtool_job.txt");
            var reportPath = o.OutputRoot.TrimEnd('\\', '/') + ".report.txt";   // 放在成品目录之外
            r.ReportPath = reportPath;
            var lines = new List<string>
            {
                "SRC_M2TS=" + Path.Combine(srcBdmv, "STREAM", o.Clip + ".m2ts"),
                "DST_M2TS=" + Path.Combine(outBdmv, "STREAM", o.Clip + ".m2ts"),
                "SRC_MPLS=" + Path.Combine(srcBdmv, "PLAYLIST", o.PlaylistFile),
                "DST_MPLS=" + Path.Combine(outBdmv, "PLAYLIST", o.PlaylistFile),
                "SRC_CLPI=" + Path.Combine(srcBdmv, "CLIPINF", o.Clip + ".clpi"),
                "DST_CLPI=" + Path.Combine(outBdmv, "CLIPINF", o.Clip + ".clpi"),
                "PI=" + o.PiIndex,
                "REMOVE=" + string.Join(",", o.Remove.Select(x => x.ToString("X"))),
            };
            foreach (var t in o.Tracks)
            {
                var field = t.Kind == BDTool.Engine.TrackKind.Subtitle ? "SUB"
                          : t.Kind == BDTool.Engine.TrackKind.AudioPairThdAc3 ? "AUDPAIR"
                          : "AUD";
                var value = $"{t.Pid:X}|{t.Language}|{t.DelayMs}|{t.Path}";
                if (t.Kind == BDTool.Engine.TrackKind.AudioPairThdAc3) value += "|" + t.Path2;
                lines.Add(field + "=" + value);
            }
            lines.Add("REPORT=" + reportPath);
            File.WriteAllLines(jobPath, lines, Encoding.UTF8);

            // 3. 重封装
            long srcClip = new FileInfo(Path.Combine(srcBdmv, "STREAM", o.Clip + ".m2ts")).Length;
            string clipOut = Path.Combine(outBdmv, "STREAM", o.Clip + ".m2ts");
            L("开始重封装…（视频与既有音轨原样拷贝）");
            P(30, "重封装中");

            var exe = Environment.ProcessPath ?? "BDTool.exe";
            var exit = RunProcess(exe, $"--apply2 \"{jobPath}\"",
                s => L(s), o.Token,
                () =>
                {
                    // 事务式输出：成品在提交前叫 <clip>.m2ts.<tag>.bdtmp，进度按它估算
                    var dir = Path.GetDirectoryName(clipOut);
                    var probe = File.Exists(clipOut)
                        ? clipOut
                        : (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)
                            ? null
                            : Directory.GetFiles(dir, Path.GetFileName(clipOut) + ".*.bdtmp").FirstOrDefault());
                    if (probe == null || !File.Exists(probe)) return 30;
                    long written = new FileInfo(probe).Length;
                    return 30 + (int)Math.Min(65, written * 65 / Math.Max(1, srcClip));
                },
                (p, _) => P(p, "重封装中"));

            if (o.Token.IsCancellationRequested) return Fail(r, "已取消");
            L($"重封装退出码 {exit}");
            // 失败时也把报告打出来 —— 否则用户只看得到「退出码 2」，看不到真正原因（如 CLPI 结构非法）。
            if (File.Exists(reportPath))
            {
                L("===== 构建报告 =====");
                foreach (var line in File.ReadAllLines(reportPath)) L(line);
            }
            if (exit != 0) return Fail(r, "重封装失败，退出码 " + exit);

            P(96, "校验");

            // 盘内一致性收尾：改过的 CLIPINF/PLAYLIST 同步到 BDMV\BACKUP；源盘 CERTIFICATE 带到成品根目录
            try
            {
                var synced = BackupSync.Sync(outBdmv, new[] { o.Clip }, new[] { o.PlaylistFile }, L);
                var cert = BackupSync.CopyCertificate(srcBdmv, r.OutputRoot, L);
                if (synced > 0 || cert) L("盘内一致性：BACKUP / CERTIFICATE 已同步");
            }
            catch (Exception ex) { L("BACKUP/CERTIFICATE 同步失败：" + ex.Message); }

            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            r.Ok = true;
            r.Summary = "构建完成";
            P(100, "完成");
            return r;
        }
        catch (Exception ex)
        {
            return Fail(r, ex.Message);
        }
    }

    private static Result Fail(Result r, string msg)
    {
        r.Ok = false;
        r.Summary = msg;
        // 回滚：删掉半成品，恢复上一版
        try
        {
            if (Directory.Exists(r.OutputBdmv)) Directory.Delete(r.OutputBdmv, true);
            var backup = r.OutputBdmv + ".old";
            if (Directory.Exists(backup)) Directory.Move(backup, r.OutputBdmv);
        }
        catch { }
        return r;
    }

    private static long DirSize(string dir)
    {
        try { return Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length); }
        catch { return 0; }
    }

    private static int RunProcess(string file, string args, Action<string> log, CancellationToken token,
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
        p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log(e.Data); };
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
