using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// 命令行运行日志：每次带参数运行在 exe 同目录写一份 run_yyyyMMdd_HHmmss.log，
/// 记录启动时间、完整命令行、各模式报告内容、结束时间和退出码。
/// 单次运行上限 4 MB；日志目录不可写时静默忽略，绝不影响主流程。
/// </summary>
public static class RunLog
{
    /// <summary>单次运行日志上限。</summary>
    private const long MaxBytes = 4L * 1024 * 1024;

    /// <summary>给“日志超限”那行提示预留的空间，保证文件不超过上限。</summary>
    private const long ReserveBytes = 256;

    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static StreamWriter? _writer;
    private static long _bytes;
    private static bool _overflowed;
    private static bool _finished;

    /// <summary>本次运行的日志文件路径；未启用或目录不可写时为 null。</summary>
    public static string? LogPath { get; private set; }

    /// <summary>带参数运行时调用：创建 run_&lt;yyyyMMdd_HHmmss&gt;.log 并写入文件头。重复调用无效果。</summary>
    public static void Start(string[] args)
    {
        if (args.Length == 0) return; // 无参数 = GUI 模式，不写运行日志
        lock (Gate)
        {
            if (_writer != null || _finished) return;
            try
            {
                var dir = AppContext.BaseDirectory;
                var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                var path = Path.Combine(dir, $"run_{stamp}.log");
                // 同一秒内并发/连续启动时避免撞名，退化为 run_..._1.log
                for (int n = 1; File.Exists(path) && n < 100; n++)
                    path = Path.Combine(dir, $"run_{stamp}_{n}.log");

                var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
                LogPath = path;
                _writer = new StreamWriter(fs, Utf8NoBom) { AutoFlush = true };

                WriteRaw("===== BDTool 运行日志 =====");
                WriteRaw("启动时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                WriteRaw("命令行  : " + Environment.CommandLine);
                WriteRaw("程序    : " + (Environment.ProcessPath ?? ""));
                WriteRaw("工作目录: " + Environment.CurrentDirectory);
                WriteRaw("");
            }
            catch
            {
                // 目录不可写 / 文件被占用等：静默放弃日志，主流程照常
                try { _writer?.Dispose(); } catch { }
                _writer = null;
                LogPath = null;
            }
        }
    }

    /// <summary>追加一行日志（可含换行）。日志未启用、已结束或已超限时静默忽略。</summary>
    public static void Append(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (Gate) WriteRaw(line);
    }

    /// <summary>
    /// 写报告文件，并把报告内容同时留一份到运行日志。
    /// 写文件的行为与原来直接调用 File.WriteAllText(path, text, Encoding.UTF8) 完全一致（失败照常抛出）。
    /// </summary>
    public static void WriteReport(string path, string text)
    {
        File.WriteAllText(path, text, Encoding.UTF8);
        lock (Gate)
        {
            WriteRaw("");
            WriteRaw($"----- 报告内容: {path} -----");
            WriteRaw(text.TrimEnd('\r', '\n'));
            WriteRaw("----- 报告结束 -----");
        }
    }

    /// <summary>运行结束：写入结束时间与退出码并关闭日志文件。未启用日志时无效果。</summary>
    public static void Finish(int exitCode)
    {
        lock (Gate)
        {
            if (_writer == null || _finished) return;
            _finished = true;
            WriteRaw("");
            WriteRaw("结束时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            WriteRaw("退出码  : " + exitCode);
            WriteRaw("===== BDTool 运行结束 =====");
            try { _writer.Dispose(); } catch { }
            _writer = null;
        }
    }

    /// <summary>底层写入：超过 4 MB 时停止追加并写一行提示；任何 IO 异常都不外抛。</summary>
    private static void WriteRaw(string line)
    {
        if (_writer == null || _overflowed) return;
        try
        {
            long need = Utf8NoBom.GetByteCount(line) + 2; // 换行按 \r\n 计
            if (_bytes + need > MaxBytes - ReserveBytes)
            {
                _overflowed = true;
                _writer.WriteLine("（日志超限，后续省略）");
                _writer.Flush();
                return;
            }
            _writer.WriteLine(line);
            _bytes += need;
        }
        catch
        {
            // 写盘失败：放弃后续日志，不影响主流程
            _overflowed = true;
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }
}
