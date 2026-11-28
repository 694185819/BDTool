using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using L = BDTool.Localization.Strings;

namespace BDTool.Engine;

/// <summary>
/// 自更新替换器（两种入口）：
///
/// 1) <see cref="Launch"/>：主程序调用。把“正在运行的 BDTool.exe”连同运行所需文件复制到
///    %TEMP%\BDTool_update\updater_&lt;pid&gt;_&lt;时间&gt;\，再从那里启动
///    `BDTool.exe --apply-update &lt;zip&gt; &lt;目标目录&gt; --wait-pid &lt;主进程 pid&gt;`。
///    这样更新器进程**不在目标目录里**，目标目录的旧 BDTool.exe / BDTool.dll 才能被替换。
///
/// 2) <see cref="Apply"/>：`--apply-update` 的实现（内部命令）。职责：
///    等主进程退出（最多 60 秒，超时直接中止、不动任何文件）→ 校验 zip →
///    目标目录可写 / 空间检查 → 解压到 &lt;target&gt;\.update_tmp →
///    把目标目录里的旧版**文件**移到 &lt;target&gt;\.update_backup（settings.txt / *.log 等用户数据保留；
///    子目录保留不碰，避免误删安装目录里用户自己放的工具）→ 新文件移入 → 校验 BDTool.exe →
///    启动新版本 → 删除备份与临时目录。任何一步失败：新文件撤掉、旧文件从备份原样搬回（回滚），
///    并把全过程写进 &lt;target&gt;\update.log。
///
/// 退出码：0 成功；2 参数错误；3 zip 无效 / 损坏 / 缺 BDTool.exe；4 目标目录不存在 / 不可写 /
/// 空间不足 / 解压失败；5 等待进程超时或替换失败（已回滚）。
/// </summary>
public static class SelfUpdater
{
    /// <summary>更新日志文件名（写在目标目录；与 *.log 用户数据一样不会被更新删掉）。</summary>
    public const string LogFileName = "update.log";

    /// <summary>解压临时子目录名（在目标目录内，保证与目标同一卷、移动是改名而不是复制）。</summary>
    public const string StageDirName = ".update_tmp";

    /// <summary>旧文件备份子目录名（成功删除 / 失败回滚；--selftest 也会检查保留规则）。</summary>
    public const string BackupDirName = ".update_backup";

    /// <summary>%TEMP% 下的更新根目录。</summary>
    public static string TempRoot => Path.Combine(Path.GetTempPath(), "BDTool_update");

    /// <summary>等待主进程退出的上限（毫秒）。</summary>
    public const int WaitProcessTimeoutMs = 60_000;

    private const int ExitOk = 0;
    private const int ExitArgs = 2;
    private const int ExitZip = 3;
    private const int ExitTarget = 4;
    private const int ExitReplace = 5;

    // ================================================================ 主程序侧：自举启动更新器

    /// <summary>
    /// 把当前进程（BDTool.exe + 运行所需文件）复制到 %TEMP% 下再启动更新器，避免更新器自身占着目标目录。
    /// 成功返回 true，message 给出更新器路径 / pid 或失败原因。
    /// </summary>
    public static bool Launch(string zipPath, string targetDir, out string message)
    {
        try
        {
            var zip = Path.GetFullPath(zipPath);
            var target = Path.GetFullPath(targetDir);
            if (!File.Exists(zip)) { message = L.T("update.launchNoZip", zip); return false; }
            if (!Directory.Exists(target)) { message = L.T("update.launchNoTarget", target); return false; }

            var me = Environment.ProcessPath;
            if (string.IsNullOrEmpty(me) || !File.Exists(me))
            {
                message = L.T("update.launchNoSelf");
                return false;
            }

            var baseDir = AppContext.BaseDirectory;
            var root = TempRoot;
            Directory.CreateDirectory(root);
            CleanupStaleUpdaters(root);

            var dir = Path.Combine(root,
                $"updater_{Environment.ProcessId}_{DateTime.Now:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(dir);

            var updaterExe = Path.Combine(dir, Path.GetFileName(me));
            File.Copy(me, updaterExe, overwrite: true);
            CopyRuntimeSidecars(baseDir, dir);

            var psi = new ProcessStartInfo(updaterExe)
            {
                WorkingDirectory = target,
                UseShellExecute = false,
                CreateNoWindow = false, // WinExe：不会新开控制台；命令行调用时能 AttachConsole 到旧控制台
            };
            psi.ArgumentList.Add("--apply-update");
            psi.ArgumentList.Add(zip);
            psi.ArgumentList.Add(target);
            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

            var p = Process.Start(psi);
            if (p == null) { message = L.T("update.launchStartFailed", updaterExe); return false; }

            message = L.T("update.launchStarted", updaterExe, p.Id);
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 把更新器运行所需的同目录文件复制到 %TEMP%：
    ///   · 单文件发布（目录里没有 BDTool.dll）→ 只复制 exe；
    ///   · 框架依赖（有 BDTool.dll + deps/runtimeconfig）→ 复制 4 个文件，运行时用机器上的共享 .NET；
    ///   · 自包含未打包（有 coreclr.dll）→ 整目录复制（保留子目录，跳过日志 / pdb）。
    /// </summary>
    private static void CopyRuntimeSidecars(string baseDir, string destDir)
    {
        var names = new[] { "BDTool.dll", "BDTool.deps.json", "BDTool.runtimeconfig.json" };
        bool selfContained = File.Exists(Path.Combine(baseDir, "coreclr.dll"));
        if (selfContained)
        {
            foreach (var file in Directory.EnumerateFiles(baseDir))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(destDir, name), overwrite: true);
            }
            foreach (var sub in Directory.EnumerateDirectories(baseDir))
                CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
            return;
        }

        if (!File.Exists(Path.Combine(baseDir, "BDTool.dll"))) return; // 单文件发布

        foreach (var name in names)
        {
            var src = Path.Combine(baseDir, name);
            if (File.Exists(src)) File.Copy(src, Path.Combine(destDir, name), overwrite: true);
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        foreach (var sub in Directory.EnumerateDirectories(src))
            CopyDirectory(sub, Path.Combine(dst, Path.GetFileName(sub)));
    }

    /// <summary>清理 %TEMP%\BDTool_update 下超过 1 小时的旧更新器目录（失败的更新可能留下副本）。</summary>
    private static void CleanupStaleUpdaters(string root)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "updater_*"))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddHours(-1))
                        DeleteDirectory(dir);
                }
                catch { }
            }
        }
        catch { }
    }

    // ================================================================ 更新器侧：--apply-update

    /// <summary>`--apply-update` 入口（阻塞，返回退出码）。所有步骤写 update.log 并镜像到控制台。</summary>
    public static int Apply(string zipPath, string targetDir, int? waitPid)
    {
        try
        {
            return new Session(zipPath, targetDir).Run(waitPid);
        }
        catch (Exception ex)
        {
            // 兜底：参数非法（如空路径）或更新器自身异常也不能让进程带着未定义退出码崩掉。
            try
            {
                var dir = TempRoot;
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, LogFileName),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] 失败：更新器异常：{ex}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch { }
            try { Console.WriteLine("更新器异常：" + ex.Message); } catch { }
            return ExitReplace;
        }
    }

    /// <summary>目标目录里哪些文件算“用户数据”要保留：settings.txt、任意 *.log（含 run_*.log）。</summary>
    public static bool IsPreservedUserFile(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(name)) return false;
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(name, "settings.txt", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>更新器内部文件 / 目录名（.update_tmp、.update_backup 等），替换时既不备份也不删除。</summary>
    public static bool IsInternalName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(name)) return false;
        return name.Equals(StageDirName, StringComparison.OrdinalIgnoreCase)
               || name.Equals(BackupDirName, StringComparison.OrdinalIgnoreCase)
               || name.StartsWith(".update_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>校验更新包（复用 <see cref="UpdateChecker.ValidateZip"/>；--selftest 也会调用）。</summary>
    public static ZipPayloadInfo ValidatePayload(string zipPath) => UpdateChecker.ValidateZip(zipPath);

    /// <summary>设置文件里的 UpdatePreserve 键：分号/逗号分隔的额外要保留的文件名。</summary>
    private static string[] LoadExtraPreserve()
    {
        try
        {
            var raw = L.ReadSetting("UpdatePreserve");
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            return raw.Split(new[] { ';', ',', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    // ================================================================ 会话实现

    private sealed class Session
    {
        private readonly string _zip;
        private readonly string _target;
        private readonly string[] _extraPreserve;
        private readonly object _logGate = new();
        private readonly UTF8Encoding _utf8 = new(false);
        private string _logPath;

        public Session(string zipPath, string targetDir)
        {
            _zip = Path.GetFullPath(zipPath);
            _target = Path.GetFullPath(targetDir);
            _extraPreserve = LoadExtraPreserve();
            var dir = Directory.Exists(_target) ? _target : TempRoot;
            try { Directory.CreateDirectory(dir); } catch { }
            _logPath = Path.Combine(dir, LogFileName);
        }

        /// <summary>日志：一行时间戳 + 内容；写 update.log（目标目录不可写时退到 %TEMP%），并镜像到控制台。</summary>
        private void Log(string line)
        {
            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}";
            lock (_logGate)
            {
                if (!TryAppend(_logPath, text))
                {
                    var fallback = Path.Combine(TempRoot, LogFileName);
                    if (!_logPath.Equals(fallback, StringComparison.OrdinalIgnoreCase) && TryAppend(fallback, text))
                        _logPath = fallback;
                }
            }
            try { Console.WriteLine(line); } catch { }
        }

        private bool TryAppend(string path, string text)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(path, text + Environment.NewLine, _utf8);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public int Run(int? waitPid)
        {
            Log("===== BDTool 更新器 =====");
            Log($"更新器  : {Environment.ProcessPath}");
            Log($"命令行  : {Environment.CommandLine}");
            Log($"压缩包  : {_zip}");
            Log($"目标目录: {_target}");
            Log($"等待进程: {(waitPid is int w ? w.ToString(CultureInfo.InvariantCulture) : "无")}");
            Log($"日志    : {_logPath}");

            // 0) 更新器自己必须在目标目录之外，否则正在运行的 exe 无法被替换。
            var self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self) && IsUnder(self, _target))
            {
                Log("失败：更新器正在目标目录内运行，无法替换自身。请由主程序启动更新（会自动复制到 %TEMP%）。");
                return ExitTarget;
            }

            // 1) 等主进程退出（超时 / 无法等待都直接中止，保证不替换正在使用的文件）。
            if (waitPid is int pid && pid > 0)
            {
                Log($"等待主进程 pid={pid} 退出（最多 {WaitProcessTimeoutMs / 1000} 秒）…");
                var (ok, why) = WaitForProcessExit(pid);
                if (!ok)
                {
                    Log("失败：" + why + "；未修改任何文件");
                    return ExitReplace;
                }
                Log(why.Length > 0 ? why : "主进程已退出");
                Thread.Sleep(400); // 给系统一点时间释放 exe/dll 的文件句柄
            }

            // 2) 目标目录必须存在。
            if (!Directory.Exists(_target))
            {
                Log($"失败：目标目录不存在：{_target}；未修改任何文件");
                return ExitTarget;
            }

            // 3) zip 必须能打开，且里面有 BDTool.exe。
            ZipPayloadInfo payload;
            try
            {
                payload = ValidatePayload(_zip);
                Log($"压缩包校验通过：{payload.EntryCount} 个条目，解压后 {UpdateChecker.FormatBytes(payload.TotalBytes)}，"
                    + $"主程序条目 {payload.BDToolEntry}");
            }
            catch (Exception ex)
            {
                Log($"失败：更新包无效或已损坏：{ex.Message}；未修改任何文件");
                return ExitZip;
            }

            // 4) 目标目录可写？（先探测，避免移动到一半才发现）
            try
            {
                ProbeWritable(_target);
            }
            catch (Exception ex)
            {
                Log($"失败：目标目录不可写（{ex.Message}）；旧版本未改动");
                return ExitTarget;
            }

            // 5) 目标盘剩余空间要放得下解压后的新文件。
            try
            {
                EnsureFreeSpace(_target, payload.TotalBytes);
            }
            catch (Exception ex)
            {
                Log($"失败：{ex.Message}；旧版本未改动");
                return ExitTarget;
            }

            // 6) 解压到目标目录内的临时子目录（同一卷，之后移入是改名，既快又不容易失败）。
            var stage = Path.Combine(_target, StageDirName);
            try
            {
                if (Directory.Exists(stage)) { Log("清理上次残留的临时目录…"); DeleteDirectory(stage); }
                Directory.CreateDirectory(stage);
                ZipFile.ExtractToDirectory(_zip, stage, overwriteFiles: true);
            }
            catch (Exception ex)
            {
                Log($"失败：解压更新包失败：{ex.Message}；旧版本未改动");
                TryDeleteDirectory(stage);
                return IsDiskFull(ex) ? ExitTarget : ExitZip;
            }

            string contentRoot;
            try
            {
                contentRoot = LocatePayloadRoot(stage);
                var exe = new FileInfo(Path.Combine(contentRoot, "BDTool.exe"));
                if (!exe.Exists) throw new InvalidDataException(L.T("update.errZipNoExe"));
                if (exe.Length <= 0) throw new InvalidDataException("解压得到的 BDTool.exe 是空文件");
                Log($"解压完成：新文件在 {contentRoot}");
            }
            catch (Exception ex)
            {
                Log($"失败：{ex.Message}；旧版本未改动");
                TryDeleteDirectory(stage);
                return ExitZip;
            }

            // 7) 旧文件 → 备份；新文件 → 目标目录。
            var backup = Path.Combine(_target, BackupDirName);
            var movedOld = new List<(string Original, string Backup)>();
            var movedNew = new List<string>();
            try
            {
                PrepareBackup(backup);

                int preserved = 0;
                int keptDirs = 0;
                foreach (var entry in Directory.EnumerateFileSystemEntries(_target)
                             .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(entry);
                    if (IsInternalName(name)) continue;
                    if (Directory.Exists(entry))
                    {
                        // 只替换 Release 发布的“顶层文件”。安装目录里用户自己放的子目录（工具 / 素材等）一律不碰，
                        // 避免把不相关数据当旧版本删掉；单文件 Release 的旧版本本来也只有顶层文件。
                        keptDirs++;
                        continue;
                    }
                    if (IsPreserved(name))
                    {
                        preserved++;
                        continue;
                    }
                    var to = Path.Combine(backup, name);
                    File.Move(entry, to);
                    movedOld.Add((entry, to));
                }
                Log($"旧版文件已备份：{movedOld.Count} 个 → {BackupDirName}；"
                    + $"保留用户文件 {preserved} 个、目录 {keptDirs} 个不动");

                foreach (var entry in Directory.EnumerateFileSystemEntries(contentRoot)
                             .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(entry);
                    if (IsInternalName(name)) continue;
                    var dest = Path.Combine(_target, name);
                    if (Directory.Exists(entry))
                    {
                        if (Directory.Exists(dest))
                            throw new IOException($"新版本目录与目标已有目录同名，为避免误删用户数据拒绝合并：{name}");
                        if (File.Exists(dest))
                            throw new IOException($"新版本目录与目标已有文件同名：{name}");
                        Directory.Move(entry, dest);
                    }
                    else
                    {
                        if (File.Exists(dest))
                        {
                            if (IsPreserved(name)) { Log($"目标已有用户文件，跳过同名新文件：{name}"); continue; }
                            throw new IOException($"目标已有同名文件，拒绝覆盖：{name}");
                        }
                        if (Directory.Exists(dest))
                            throw new IOException($"目标已有同名目录，拒绝用文件覆盖：{name}");
                        File.Move(entry, dest);
                    }
                    movedNew.Add(dest);
                }

                if (movedNew.Count == 0)
                    throw new IOException("更新包里没有可安装的新文件");

                var newExe = Path.Combine(_target, "BDTool.exe");
                if (!File.Exists(newExe) || new FileInfo(newExe).Length == 0)
                    throw new InvalidDataException("替换后目标目录里缺少 BDTool.exe");
                Log($"新文件已就位：{movedNew.Count} 个");

                // 8) 启动新版本；启动失败按“替换失败”回滚，保证不会留下一个打不开的安装。
                //    用 UseShellExecute=true（和资源管理器双击一致）：新 GUI 不会继承更新器/命令行重定向的
                //    标准输出句柄，脚本里 `BDTool.exe --update | ...` 不会因为新 GUI 占着管道而挂住。
                Log("启动新版本 BDTool.exe…");
                Process? started;
                try
                {
                    started = Process.Start(new ProcessStartInfo
                    {
                        FileName = newExe,
                        WorkingDirectory = _target,
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    throw new IOException("启动新版本失败：" + ex.Message, ex);
                }
                if (started == null) throw new IOException("启动新版本失败：Process.Start 返回 null");
                Log($"新版本已启动（pid={started.Id}）");
            }
            catch (Exception ex)
            {
                Log("失败：" + ex.Message);
                Rollback(backup, movedOld, movedNew);
                TryDeleteDirectory(stage);
                return ExitReplace;
            }

            // 9) 成功：清理临时目录 / 备份 / 下载的临时 zip（仅 %TEMP% 下的），安排自清理。
            Log("清理临时目录与备份…");
            if (!TryDeleteDirectory(stage))
                Log($"⚠ 临时目录未能完全删除，可手动清理：{stage}");
            if (!TryDeleteDirectory(backup))
            {
                Log($"⚠ 旧版本备份未能完全删除，可手动清理：{backup}");
            }
            CleanupStaleBackups();
            CleanupDownloadedZip();
            Log($"更新完成：新版本已就位并启动（目标 {_target}）");
            ScheduleSelfCleanup();
            return ExitOk;
        }

        // ------------------------------------------------------------ 各步骤

        private (bool Ok, string Why) WaitForProcessExit(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) return (true, "");
                if (!p.WaitForExit(WaitProcessTimeoutMs))
                    return (false, $"等待主进程 pid={pid} 退出超时（{WaitProcessTimeoutMs / 1000} 秒）");
                try { p.WaitForExit(2000); } catch { }
                return (true, "");
            }
            catch (ArgumentException)
            {
                return (true, "进程已不存在");
            }
            catch (Exception ex)
            {
                return (false, $"无法等待主进程 pid={pid} 退出：{ex.Message}");
            }
        }

        private void ProbeWritable(string dir)
        {
            var probe = Path.Combine(dir, ".update_write_test");
            using var fs = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            fs.WriteByte(0x42);
            fs.Flush();
        }

        private void EnsureFreeSpace(string dir, long extractedBytes)
        {
            var root = Path.GetPathRoot(dir);
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            long need = extractedBytes + (32L * 1024 * 1024);
            if (drive.AvailableFreeSpace < need)
                throw new IOException(L.T("update.errDiskSpace",
                    UpdateChecker.FormatBytes(drive.AvailableFreeSpace), UpdateChecker.FormatBytes(need)));
        }

        /// <summary>
        /// 解压根目录：Release 包是扁平的（BDTool.exe 在根）；若包内多套了一层目录，找唯一的 BDTool.exe 所在目录。
        /// </summary>
        private static string LocatePayloadRoot(string stage)
        {
            if (File.Exists(Path.Combine(stage, "BDTool.exe"))) return stage;
            var hits = Directory.EnumerateFiles(stage, "BDTool.exe", SearchOption.AllDirectories).ToList();
            if (hits.Count == 0) throw new InvalidDataException(L.T("update.errZipNoExe"));
            if (hits.Count > 1) throw new InvalidDataException("更新包里有多个 BDTool.exe，无法确定安装根目录");
            return Path.GetDirectoryName(hits[0])!;
        }

        private bool IsPreserved(string fileName)
        {
            if (IsPreservedUserFile(fileName)) return true;
            var name = Path.GetFileName(fileName);
            foreach (var extra in _extraPreserve)
                if (string.Equals(extra, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private void PrepareBackup(string backup)
        {
            if (Directory.Exists(backup))
            {
                // 上次更新失败且回滚未完全成功时，备份里可能是唯一一份旧文件：不删，改名留档。
                var stale = backup + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                Log($"发现上次残留的备份，保留为 {Path.GetFileName(stale)}");
                Directory.Move(backup, stale);
            }
            Directory.CreateDirectory(backup);
        }

        /// <summary>回滚：删掉已移入的新文件，把备份里的旧文件原样搬回；备份不完整时保留目录并提示手动恢复。</summary>
        private void Rollback(string backup, List<(string Original, string Backup)> movedOld, List<string> movedNew)
        {
            Log("开始回滚…");
            bool clean = true;
            foreach (var path in movedNew)
            {
                try
                {
                    if (Directory.Exists(path)) DeleteDirectory(path);
                    else if (File.Exists(path)) { ClearReadOnly(path); File.Delete(path); }
                }
                catch (Exception ex)
                {
                    clean = false;
                    Log($"回滚：删除新文件失败 {path}：{ex.Message}");
                }
            }

            int restored = 0;
            foreach (var (original, saved) in movedOld)
            {
                try
                {
                    if (File.Exists(original) || Directory.Exists(original)) continue;
                    if (Directory.Exists(saved)) Directory.Move(saved, original);
                    else if (File.Exists(saved)) File.Move(saved, original);
                    restored++;
                }
                catch (Exception ex)
                {
                    clean = false;
                    Log($"回滚：恢复旧文件失败 {original}：{ex.Message}");
                }
            }

            bool complete = clean && restored == movedOld.Count;
            if (complete)
            {
                TryDeleteDirectory(backup);
                Log($"回滚完成：旧版本已恢复（{restored} 个文件）");
            }
            else
            {
                var backupStillExists = Directory.Exists(backup);
                Log("⚠ 回滚未完全成功！"
                    + (backupStillExists
                        ? $"旧文件备份保留在：{backup}，请手动把其中内容复制回 {_target}"
                        : $"已恢复 {restored}/{movedOld.Count} 个文件，请检查安装目录"));
            }
        }

        /// <summary>更新成功后，顺手清掉之前失败留下的 .update_backup_* 备份（当前版本已确认可用）。</summary>
        private void CleanupStaleBackups()
        {
            try
            {
                foreach (var stale in Directory.EnumerateDirectories(_target, BackupDirName + "_*"))
                {
                    if (TryDeleteDirectory(stale)) Log($"已清理旧备份残留：{Path.GetFileName(stale)}");
                    else Log($"⚠ 旧备份残留未能删除，可手动清理：{stale}");
                }
            }
            catch (Exception ex)
            {
                Log($"⚠ 清理旧备份残留失败（可忽略）：{ex.Message}");
            }
        }

        /// <summary>成功安装后删掉 %TEMP%\BDTool_update 下本次下载的 zip（用户给的其它路径不动）。</summary>
        private void CleanupDownloadedZip()
        {
            try
            {
                var temp = Path.GetFullPath(Path.GetTempPath());
                var full = Path.GetFullPath(_zip);
                if (full.StartsWith(temp, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(full);
                    Log($"已删除临时更新包：{full}");
                }
            }
            catch (Exception ex)
            {
                Log($"⚠ 临时更新包未能删除（可手动清理）：{ex.Message}");
            }
        }

        /// <summary>
        /// 更新器副本在 %TEMP% 时，安排一个延迟删除：写一个 cleanup .bat（在 %TEMP%\BDTool_update 下），
        /// 由 cmd 在 2 秒后删除整个 updater_* 目录再删掉自己（正在运行的 exe 不能自己删自己）。
        /// 直接用 cmd /c "ping ... &amp; rmdir ..." 会踩 cmd 的引号解析，所以用独立 bat 文件。
        /// </summary>
        private static void ScheduleSelfCleanup()
        {
            try
            {
                var self = Environment.ProcessPath;
                if (string.IsNullOrEmpty(self)) return;
                var dir = Path.GetDirectoryName(self);
                if (string.IsNullOrEmpty(dir)) return;
                var temp = Path.GetFullPath(Path.GetTempPath());
                if (!Path.GetFullPath(dir).StartsWith(temp, StringComparison.OrdinalIgnoreCase)) return;

                var bat = Path.Combine(TempRoot, $"_cleanup_{Environment.ProcessId}_{DateTime.Now:HHmmss}.bat");
                Directory.CreateDirectory(TempRoot);
                var content = "@echo off" + Environment.NewLine
                              + "ping -n 3 127.0.0.1 >nul" + Environment.NewLine
                              + $"rmdir /s /q \"{dir}\"" + Environment.NewLine
                              + "del \"%~f0\" >nul 2>nul" + Environment.NewLine;
                File.WriteAllText(bat, content, new UTF8Encoding(false));

                var psi = new ProcessStartInfo("cmd.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(bat);
                Process.Start(psi);
            }
            catch { /* 清理失败不影响更新结果 */ }
        }
    }

    // ================================================================ 文件 / 路径小工具

    private static bool IsUnder(string path, string dir)
    {
        try
        {
            var p = Path.GetFullPath(path);
            var d = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return p.Equals(d, StringComparison.OrdinalIgnoreCase)
                   || p.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDiskFull(Exception ex) =>
        ex.HResult == unchecked((int)0x80070070) // ERROR_HANDLE_DISK_FULL / ERROR_DISK_FULL
        || ex.Message.Contains("disk full", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("空间不足", StringComparison.Ordinal);

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void DeleteDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        // 可能有只读文件（zip 解压出来的通常不是，但用户目录里可能有）：逐项清只读再删。
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            ClearReadOnly(file);
        Directory.Delete(dir, recursive: true);
    }

    private static bool TryDeleteDirectory(string dir)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                DeleteDirectory(dir);
                return !Directory.Exists(dir);
            }
            catch
            {
                Thread.Sleep(200);
            }
        }
        return !Directory.Exists(dir);
    }

    /// <summary>参数解析：`--apply-update &lt;zip&gt; &lt;target&gt; [--wait-pid N]`，返回 null 表示参数不合法。</summary>
    public static (string Zip, string Target, int? WaitPid)? ParseApplyArgs(string[] args)
    {
        if (args.Length < 3 || !args[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase)) return null;
        var zip = args[1];
        var target = args[2];
        int? waitPid = null;
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i].Equals("--wait-pid", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length
                    || !int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                    || pid <= 0)
                    return null;
                waitPid = pid;
                i++;
            }
            else
            {
                return null; // 未知参数直接判错，避免拼错后“静默忽略”
            }
        }
        return (zip, target, waitPid);
    }
}
