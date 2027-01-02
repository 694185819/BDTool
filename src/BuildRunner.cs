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
        var r = new Result();
        void L(string s) => o.Log?.Invoke(s);
        void P(int pct, string msg) => o.Progress?.Invoke(Math.Clamp(pct, 0, 100), msg);

        try
        {
            o.Token.ThrowIfCancellationRequested();
            var srcBdmv = Path.GetFullPath(o.SourceBdmv);
            if (o.PlaylistFile != Path.GetFileName(o.PlaylistFile))
                return Fail(r, "播放列表文件名无效");
            var pl = MplsParser.Parse(Path.Combine(srcBdmv, "PLAYLIST", o.PlaylistFile));
            if (pl.PlayItems.Count > 1)
                return Fail(r, $"播放列表 {o.PlaylistFile} 有 {pl.PlayItems.Count} 个 PlayItem，请用「肉酱盘一键注入…」向导");
            if (pl.PlayItems.Count != 1 || o.PiIndex != 0 ||
                !string.Equals(pl.PlayItems[0].Clip, o.Clip, StringComparison.OrdinalIgnoreCase) ||
                o.Clip.Length != 5 || !o.Clip.All(char.IsAsciiDigit))
                return Fail(r, "播放列表与所选片段不一致，请重新选择");
            if (o.Dual3D) DualPathBuilder.CheckReplacement(o.Tracks, o.Remove);

            using var output = new DiscOutput(srcBdmv, o.OutputRoot, L);
            r.OutputRoot = output.Root;
            r.OutputBdmv = output.FinalBdmv;
            var outBdmv = output.Bdmv;
            Directory.CreateDirectory(outBdmv);
            L($"成品目录：{output.Root}");
            // 1. 复制结构（排除要被重封装的那个 clip）
            long srcTotal = 0;
            foreach (var f in Directory.GetFiles(srcBdmv, "*", SearchOption.AllDirectories))
                if (!f.EndsWith(o.Clip + ".m2ts", StringComparison.OrdinalIgnoreCase))
                    srcTotal += new FileInfo(f).Length;
            L($"复制盘结构（{srcTotal / 1024.0 / 1024 / 1024:F2} GB）…");
            P(0, "复制盘结构");

            var rc = RunProcess("robocopy",
                $"\"{srcBdmv}\" \"{outBdmv}\" /E /R:2 /W:1 /XF {o.Clip}.m2ts /NFL /NDL /NJH /NJS /NP",
                s => L(s), o.Token,
                () => (int)(DirSize(outBdmv) * 100 / Math.Max(1, srcTotal)),
                (p, _) => P(p * 30 / 100, $"复制盘结构 {p}%"));

            if (o.Token.IsCancellationRequested) return Fail(r, "已取消");
            if (rc < 0 || rc >= 8) return Fail(r, $"复制盘结构失败，robocopy 退出码 {rc}");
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
                var dualReport = output.Report;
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
                BackupSync.Sync(outBdmv, new[] { o.Clip },
                    Directory.EnumerateFiles(Path.Combine(outBdmv, "PLAYLIST"), "*.mpls")
                        .Select(path => Path.GetFileName(path)), L);
                BackupSync.CopyCertificate(srcBdmv, output.Work, L);
                output.Publish(o.Token);
                r.Ok = true;
                r.Summary = dr.Is3D ? "3D 双路注入完成" : "单路注入完成";
                P(100, "完成");
                return r;
            }

            // 2. 写任务文件
            var jobPath = Path.Combine(output.Work, "job.txt");
            var reportPath = output.Report;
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

            BackupSync.Sync(outBdmv, new[] { o.Clip }, new[] { o.PlaylistFile }, L);
            BackupSync.CopyCertificate(srcBdmv, output.Work, L);
            output.Publish(o.Token);
            r.Ok = true;
            r.Summary = "构建完成";
            P(100, "完成");
            return r;
        }
        catch (OperationCanceledException) { return Fail(r, "已取消"); }
        catch (Exception ex)
        {
            return Fail(r, ex.Message);
        }
    }

    private static Result Fail(Result r, string msg)
    {
        r.Ok = false;
        r.Summary = msg;
        // 预检阶段没有本次产物。进入构建后仅由 DiscOutput 清理私有目录。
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
                try { p.Kill(true); p.WaitForExit(); } catch { }
                break;
            }
            if (poll != null && report != null) report(poll(), "");
        }
        return p.HasExited ? p.ExitCode : -1;
    }
}
