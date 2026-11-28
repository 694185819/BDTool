using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// ffmpeg / ffprobe 的定位与调用（--mkac3 用）。
/// 项目此前没有 fexternal 编解码调用，所以这里自带一套：先看程序目录，再扫 PATH，
/// 最后兜底几个常见安装位置；命令行用 ArgumentList 传参，避免手写引号。
/// </summary>
public static class FfmpegTool
{
    /// <summary>一次前进程调用的结果（stdout / stderr 全量收下，报告里截取尾部即可）。</summary>
    public sealed class Result
    {
        public int ExitCode;
        public string StdOut = "";
        public string StdErr = "";
        public string ExePath = "";
        public List<string> Arguments = new();

        public string CommandLine => QuotePath(ExePath) + " " + string.Join(" ", Arguments.Select(Quote));
    }

    /// <summary>
    /// 定位可执行文件：程序目录 → PATH → 常见安装位置。
    /// 返回绝对路径；找不到返回 null。
    /// </summary>
    public static string? Find(string exeName)
    {
        var name = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeName : exeName + ".exe";
        var dirs = new List<string> { AppContext.BaseDirectory };
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        dirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        dirs.AddRange(new[]
        {
            @"C:\ffmpeg\bin",
            @"C:\Program Files\ffmpeg\bin",
            @"C:\BDTool\tools\ffmpeg\bin",
            @"C:\BDTool\ffmpeg\bin",
        });

        foreach (var dir in dirs)
        {
            try
            {
                var d = dir.Trim().Trim('"');
                if (d.Length == 0) continue;
                var candidate = Path.Combine(d, name);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch { /* 非法 PATH 项直接跳过 */ }
        }
        return null;
    }

    /// <summary>跑一个子进程，收下 stdout/stderr（不抛异常；启动失败才抛）。</summary>
    public static Result Run(string exePath, IEnumerable<string> args)
    {
        var argList = args.ToList();
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in argList) psi.ArgumentList.Add(a);
        psi.Environment["AV_LOG_FORCE_NOCOLOR"] = "1";   // 报告里不要 ANSI 颜色

        using var p = new Process { StartInfo = psi };
        try
        {
            p.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法启动 {exePath}：{ex.Message}", ex);
        }

        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return new Result
        {
            ExitCode = p.ExitCode,
            StdOut = stdout.GetAwaiter().GetResult(),
            StdErr = stderr.GetAwaiter().GetResult(),
            ExePath = exePath,
            Arguments = argList,
        };
    }

    /// <summary>按 shell 习惯加引号（仅用于报告展示与参数里含空格时）。</summary>
    public static string Quote(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (arg.All(c => !char.IsWhiteSpace(c) && c != '"')) return arg;
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }

    private static string QuotePath(string path)
        => path.Contains(' ') ? "\"" + path + "\"" : path;

    /// <summary>取 stderr 末尾若干行（ffmpeg 的报错摘要）。</summary>
    public static List<string> TailLines(string text, int maxLines)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
        if (lines.Count > maxLines) lines = lines.Skip(lines.Count - maxLines).ToList();
        return lines;
    }
}
