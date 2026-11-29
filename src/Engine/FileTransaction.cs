using System.IO;

namespace BDTool.Engine;

/// <summary>
/// 事务式文件输出：所有产物先写到同目录的临时名（<c>xxx.bdtmp</c>），全部步骤成功后再一次性改名落盘；
/// 任何一步失败则删除全部临时产物，并把已经被替换过的目标文件从备份恢复，
/// 使输出目录保持操作前的状态（不留下半成品，也不会破坏已存在的旧成品）。
/// <para>
/// 设计要点（对应兼容性缺陷 A3）：
///   · 临时文件与最终文件在同一目录/同一卷 → <see cref="File.Move(string,string,bool)"/> 是元数据改名，不复制大文件；
///   · 提交前先为“已存在的最终文件”建同目录备份，提交中途失败可完整回滚；
///   · <see cref="Dispose"/> 在未提交时自动回滚（防止异常路径漏调用）。
/// </para>
/// </summary>
public sealed class FileTransaction : IDisposable
{
    private sealed class Entry
    {
        public string Final = "";
        public string Temp = "";
        public string? Backup;
        public bool Existed;
        public bool Replaced;
    }

    private readonly List<Entry> _entries = new();
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    /// <summary>是否已成功提交。</summary>
    public bool Committed { get; private set; }

    /// <summary>是否已回滚（含提交失败后的自动回滚）。</summary>
    public bool RolledBack { get; private set; }

    /// <summary>本事务登记的全部最终路径（供报告/诊断）。</summary>
    public IReadOnlyList<string> Finals => _entries.Select(e => e.Final).ToList();

    /// <summary>已登记（已 stage）的产物数量。</summary>
    public int StagedCount => _entries.Count;

    /// <summary>
    /// 为最终路径分配同目录临时路径并登记；调用方把所有内容写进返回的临时路径。
    /// 提交前最终文件保持原样。
    /// </summary>
    public string Stage(string finalPath)
    {
        var full = Path.GetFullPath(finalPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = full + "." + _tag + ".bdtmp";
        TryDelete(tmp);
        _entries.Add(new Entry { Final = full, Temp = tmp, Existed = File.Exists(full) });
        return tmp;
    }

    /// <summary>登记一个已经由第三方接口写好的临时文件（与 <see cref="Stage"/> 等价，只是路径已定）。</summary>
    public void Register(string finalPath, string tempPath)
    {
        var full = Path.GetFullPath(finalPath);
        _entries.Add(new Entry
        {
            Final = full,
            Temp = Path.GetFullPath(tempPath),
            Existed = File.Exists(full),
        });
    }

    /// <summary>所有产物是否都已就位（提交前检查用）。</summary>
    public void EnsureStaged()
    {
        foreach (var e in _entries)
            if (!File.Exists(e.Temp))
                throw new IOException($"事务提交失败：临时产物缺失：{e.Temp}");
    }

    /// <summary>全部步骤成功：先备份旧成品，再逐个改名落盘；中途失败自动回滚并抛出。</summary>
    public void Commit()
    {
        if (Committed) return;
        EnsureStaged();
        try
        {
            foreach (var e in _entries.Where(x => x.Existed))
            {
                e.Backup = e.Final + "." + _tag + ".bdtmpbak";
                TryDelete(e.Backup);
                MakeWritable(e.Final);
                File.Move(e.Final, e.Backup, true);
            }
            foreach (var e in _entries)
            {
                MakeWritable(e.Temp);
                File.Move(e.Temp, e.Final, true);
                e.Replaced = true;
            }
            Committed = true;
        }
        catch
        {
            Rollback();
            throw;
        }

        foreach (var e in _entries)
        {
            if (e.Backup == null) continue;
            TryDelete(e.Backup);
            e.Backup = null;
        }
    }

    /// <summary>删除全部临时产物，并把已替换/已备份的最终文件恢复原样。可重复调用。</summary>
    public void Rollback()
    {
        if (RolledBack) return;
        RolledBack = true;
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            try
            {
                if (e.Replaced && File.Exists(e.Final)) File.Delete(e.Final);
            }
            catch { /* 回滚尽力而为，最后以报告说明为准 */ }
            try
            {
                if (File.Exists(e.Temp)) File.Delete(e.Temp);
            }
            catch { }
            try
            {
                if (e.Backup != null && File.Exists(e.Backup))
                {
                    MakeWritable(e.Backup);
                    File.Move(e.Backup, e.Final, true);
                    e.Backup = null;
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (!Committed) Rollback();
    }

    /// <summary>从只读挂载 / robocopy 复制来的文件可能带只读属性，改名/覆盖前先清掉。</summary>
    public static void MakeWritable(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* 权限异常交给后续写操作报错 */ }
    }

    public static void TryDelete(string? path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }
}
