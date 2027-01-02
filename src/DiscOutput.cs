using System.IO;

namespace BDTool;

/// <summary>普通构建与多段向导共用。只清理本次私有工作区，不接管旧成品。</summary>
internal sealed class DiscOutput : IDisposable
{
    public string Root { get; }
    public string Work { get; }
    public string Bdmv => Path.Combine(Work, "BDMV");
    public string FinalBdmv => Path.Combine(Root, "BDMV");
    public string Report { get; }
    private readonly Action<string> _log;

    // 逐层解析已有父目录的联接/符号链接，包含末端尚未创建的输出目录。
    internal static string Physical(string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetPathRoot(full)!;
        foreach (var name in full[dir.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            dir = Path.Combine(dir, name);
            var info = new DirectoryInfo(dir);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                dir = info.ResolveLinkTarget(true)?.FullName
                    ?? throw new IOException("无法确认目录联接指向：" + dir);
        }
        return Path.TrimEndingDirectorySeparator(dir);
    }

    internal static bool Contains(string parent, string path)
    {
        var rel = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar);
    }

    public DiscOutput(string sourceBdmv, string chosen, Action<string> log)
    {
        _log = log;
        if (string.IsNullOrWhiteSpace(chosen)) throw new IOException("请选择输出目录");
        var src = Physical(sourceBdmv);
        var root = Physical(chosen);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException("源 BDMV 不存在：" + src);
        var cert = Path.Combine(Path.GetDirectoryName(src) ?? src, "CERTIFICATE");
        if (Contains(src, root) || Contains(cert, root) || Contains(Path.Combine(root, "BDMV"), src))
            throw new IOException("源盘与输出目录重叠，请另选独立的输出目录");
        // 不把已有成品当作工作区，也不在旧成品里嵌套另一张盘。
        if (Path.Exists(Path.Combine(root, "BDMV")) || Path.Exists(Path.Combine(root, "CERTIFICATE")))
            throw new IOException("该目录已有 BDMV 或 CERTIFICATE，已保留原文件。请选择新目录");
        if (Path.GetDirectoryName(root) == null ||
            (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()))
            root = Path.Combine(root, $"成品_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}");

        Root = root;
        Work = Path.Combine(root, ".bdtool-" + Guid.NewGuid().ToString("N"));
        Report = root + ".report.txt";
        if (Path.Exists(Report)) Report = root + "." + Guid.NewGuid().ToString("N") + ".report.txt";
        Directory.CreateDirectory(Work);
    }

    public void Publish(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(Bdmv)) throw new IOException("未生成 BDMV");
        if (Directory.EnumerateFileSystemEntries(Root).Any(p => !p.Equals(Work, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("输出目录在构建期间发生变化，未覆盖已有文件");
        var cert = Path.Combine(Work, "CERTIFICATE");
        var finalCert = Path.Combine(Root, "CERTIFICATE");
        bool withCert = Directory.Exists(cert);
        if (withCert) Directory.Move(cert, finalCert);
        try { Directory.Move(Bdmv, FinalBdmv); }
        catch
        {
            if (withCert) Directory.Move(finalCert, cert);
            throw;
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(Work, recursive: true); }
        catch (Exception ex) { _log($"未能清理本次临时目录 {Work}：{ex.Message}"); }
    }
}
