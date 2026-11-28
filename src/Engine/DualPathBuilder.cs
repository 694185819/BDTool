using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>3D 双路注入结果。</summary>
public sealed class DualPathResult
{
    /// <summary>是否检测到 SSIF（true 走双路，false 只注入 m2ts）。</summary>
    public bool Is3D;

    /// <summary>逐步明细：成功路径、包数增量、MPLS / CLPI 更新等。</summary>
    public List<string> Details = new();

    /// <summary>成功处理的路径数（单路 1 / 双路 2）。</summary>
    public int Ok;

    /// <summary>警告与跳过原因（不抛出）。</summary>
    public List<string> Warnings = new();
}

/// <summary>
/// 3D 盘同一 clip 的 m2ts（2D 路径）与 SSIF（3D 路径）一键双路注入：
///   · 两条路径使用同一组新 PID、同一基准 PTS，字幕 / 音轨时间轴完全一致；
///   · 有 SSIF 时 m2ts 与 ssif 各注入一份（覆盖 workBdmv 里的同名文件），没有时只处理 m2ts；
///   · 注入后按原流程更新 CLPI（ProgramInfo 追加流 + EP_map 全表重建）与所有只引用该 clip 的 MPLS；
///   · 任何异常 / 跳过原因记入 Warnings，不向调用方抛出（参数非法除外）。
/// </summary>
public static class DualPathBuilder
{
    private const int RecordSize = 192;   // m2ts / ssif 都是 192 字节记录

    // ================= 公共入口 =================

    /// <summary>对给定 BDMV 的播放列表执行单路或双路注入。</summary>
    /// <param name="sourceBdmv">源盘 BDMV 目录（只读，读原始 m2ts / ssif / mpls / clpi）</param>
    /// <param name="workBdmv">输出 BDMV 目录（调用方已复制好整棵树；同名文件被覆盖）</param>
    /// <param name="playlistName">播放列表文件名，如 "00001.mpls"（2D）/ "00002.mpls"（3D，带 SubPath）</param>
    /// <param name="tracks">要注入的轨道（复用 TrackSpec；Pid 为 0 时从 newPidBase 起分配）</param>
    /// <param name="newPidBase">未指定 PID 的轨道从此值起分配（同时作为候选起始 PID）</param>
    /// <param name="log">日志回调（可为 null）</param>
    public static DualPathResult Build(string sourceBdmv, string workBdmv, string playlistName,
                                       List<TrackSpec> tracks, ushort newPidBase,
                                       Action<string> log)
        => Build(sourceBdmv, workBdmv, playlistName, tracks, newPidBase, null, log);

    /// <summary>带“删轨”支持的重载（GUI 的“删”勾选在 3D 双路模式下也生效）。</summary>
    public static DualPathResult Build(string sourceBdmv, string workBdmv, string playlistName,
                                       List<TrackSpec> tracks, ushort newPidBase,
                                       HashSet<ushort>? remove, Action<string> log)
    {
        // ---- 参数非法是唯一会抛异常的路径 ----
        if (string.IsNullOrWhiteSpace(sourceBdmv))
            throw new ArgumentException("源 BDMV 目录不能为空", nameof(sourceBdmv));
        if (string.IsNullOrWhiteSpace(workBdmv))
            throw new ArgumentException("工作 BDMV 目录不能为空", nameof(workBdmv));
        if (string.IsNullOrWhiteSpace(playlistName))
            throw new ArgumentException("播放列表名不能为空", nameof(playlistName));
        if (tracks == null)
            throw new ArgumentNullException(nameof(tracks));

        var r = new DualPathResult();
        var logSink = log ?? (_ => { });
        try
        {
            BuildCore(sourceBdmv, workBdmv, playlistName, tracks, newPidBase, remove, r, logSink);
        }
        catch (Exception ex)
        {
            Warn(r, logSink, $"双路注入异常中止：{ex.GetType().Name}: {ex.Message}");
            SafeLog(logSink, ex.ToString());
        }
        return r;
    }

    // ================= 主流程 =================

    private static void BuildCore(string sourceBdmv, string workBdmv, string playlistName,
                                  List<TrackSpec> tracks, ushort newPidBase,
                                  HashSet<ushort>? remove, DualPathResult r, Action<string> log)
    {
        var srcRoot = ResolveBdmvDir(sourceBdmv)
            ?? throw new DirectoryNotFoundException($"源 BDMV 目录无效（未找到含 PLAYLIST 的 BDMV）：{sourceBdmv}");
        var dstRoot = ResolveBdmvDir(workBdmv)
            ?? throw new DirectoryNotFoundException($"工作 BDMV 目录无效（需已复制好含 PLAYLIST 的 BDMV）：{workBdmv}");
        if (string.Equals(Path.GetFullPath(srcRoot), Path.GetFullPath(dstRoot), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("源 BDMV 与工作 BDMV 是同一个目录：必须另建输出目录后再注入", nameof(workBdmv));

        // ---- 播放列表 ----
        var mplsWork = Path.Combine(dstRoot, "PLAYLIST", playlistName);
        var mplsSrc = Path.Combine(srcRoot, "PLAYLIST", playlistName);
        var mplsForParse = File.Exists(mplsWork) ? mplsWork : mplsSrc;
        if (!File.Exists(mplsForParse))
            throw new FileNotFoundException($"找不到播放列表 {playlistName}（PLAYLIST 目录下）");
        var playlist = MplsParser.Parse(mplsForParse);
        if (playlist.PlayItems.Count == 0)
            throw new InvalidDataException($"播放列表 {playlistName} 不含 PlayItem，无法注入");

        // ---- 轨道归一化：补 PID、查重、查与既有流编号冲突 ----
        var existingPids = new HashSet<ushort>();
        foreach (var pi in playlist.PlayItems)
            foreach (var s in pi.Streams) existingPids.Add(s.Pid);

        var specs = NormalizeTracks(tracks, newPidBase, existingPids, r, log);

        var removeSet = remove == null ? new HashSet<ushort>() : new HashSet<ushort>(remove);
        foreach (var pid in removeSet.Where(p => !existingPids.Contains(p)).ToList())
        {
            removeSet.Remove(pid);
            Warn(r, log, $"要删除的 PID 0x{pid:X4} 不在播放列表 {playlistName} 的流表里，已忽略");
        }
        foreach (var pid in removeSet.Where(p => specs.Any(s => s.Pid == p)).ToList())
        {
            removeSet.Remove(pid);
            Warn(r, log, $"PID 0x{pid:X4} 同时出现在“新增”和“删除”里，已按新增处理");
        }

        if (specs.Count == 0 && removeSet.Count == 0)
        {
            Warn(r, log, "没有可注入或删除的轨道，未做任何改动");
            return;
        }

        SafeLog(log, $"[双路] 播放列表 {playlistName}：{playlist.PlayItems.Count} 段，新增轨道 {specs.Count} 条，删除 {removeSet.Count} 条");
        if (specs.Count > 0)
            SafeLog(log, "[双路] 新轨道：" + string.Join("，", specs.Select(s =>
            {
                var kind = s.Kind == TrackKind.Subtitle ? "字幕"
                         : s.Kind == TrackKind.AudioPairThdAc3 ? "TrueHD+AC-3 双子流"
                         : "音轨";
                var files = s.Kind == TrackKind.AudioPairThdAc3
                    ? Path.GetFileName(s.Path) + " + " + Path.GetFileName(s.Path2)
                    : Path.GetFileName(s.Path);
                return $"{kind} 0x{s.Pid:X4} {files}";
            })));

        // ---- 目标 clip（保持播放列表内顺序去重） ----
        var clipList = new List<string>();
        foreach (var pi in playlist.PlayItems)
        {
            var clip = pi.Clip?.Trim() ?? "";
            if (clip.Length == 0) continue;
            if (!clipList.Any(c => string.Equals(c, clip, StringComparison.OrdinalIgnoreCase)))
                clipList.Add(clip);
        }
        if (clipList.Count == 0)
        {
            Warn(r, log, "播放列表没有任何 clip 引用，无法注入");
            return;
        }

        var injected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // 已成功注入 m2ts 的 clip
        var audioMeta = new Dictionary<string, AudioMeta>(StringComparer.OrdinalIgnoreCase);
        int okPaths = 0;

        foreach (var clip in clipList)
        {
            var piStreams = playlist.PlayItems
                .Where(p => string.Equals(p.Clip, clip, StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.Streams).ToList();
            var videoPids = piStreams
                .Where(s => s.Kind == "主视频" || s.Kind == "DV 增强层")
                .Select(s => s.Pid).Distinct().ToArray();
            if (videoPids.Length == 0) videoPids = new[] { (ushort)0x1011 };

            var srcM2ts = Path.Combine(srcRoot, "STREAM", clip + ".m2ts");
            var workM2ts = Path.Combine(dstRoot, "STREAM", clip + ".m2ts");
            var inputM2ts = File.Exists(srcM2ts) ? srcM2ts : (File.Exists(workM2ts) ? workM2ts : null);
            if (inputM2ts == null)
            {
                Warn(r, log, $"clip {clip} 缺少 m2ts（源与工作目录都没有），已跳过");
                continue;
            }

            var srcSsif = Path.Combine(srcRoot, "STREAM", "SSIF", clip + ".ssif");
            var workSsif = Path.Combine(dstRoot, "STREAM", "SSIF", clip + ".ssif");
            var inputSsif = File.Exists(srcSsif) ? srcSsif : (File.Exists(workSsif) ? workSsif : null);
            bool hasSsif = inputSsif != null;
            if (hasSsif) r.Is3D = true;

            var srcClpi = Path.Combine(srcRoot, "CLIPINF", clip + ".clpi");
            var workClpi = Path.Combine(dstRoot, "CLIPINF", clip + ".clpi");
            var inputClpi = File.Exists(srcClpi) ? srcClpi : (File.Exists(workClpi) ? workClpi : null);
            var dstClpi = workClpi;

            ushort pmtPid = inputClpi != null ? ReadPmtPid(inputClpi) : (ushort)0x0100;
            long basePts = -1;
            try { basePts = M2tsProbe.FirstPesPts(inputM2ts, videoPids[0]); } catch { /* 探测失败走默认基准 */ }
            if (basePts < 0) basePts = 180000;

            // 排期位移：clip 内 PTS×300 与源 ATS 跨了整数个 30 位 ATS 回绕周期时，
            // 插入排期要平移对齐（写出的 PES PTS 不受影响）。每条路径各测各的 ATS 时间轴。
            var align2d = ClipPtAlignment.Compute(inputM2ts, videoPids);
            var align3d = hasSsif ? ClipPtAlignment.Compute(inputSsif!) : null;

            SafeLog(log, $"[双路] clip {clip}：{(hasSsif ? "检测到 SSIF（2D + 3D 双路）" : "无 SSIF（仅 2D 单路）")}"
                         + $"  PMT=0x{pmtPid:X4}  基准 PTS={basePts}  排期位移={align2d.DueShiftPts}");
            r.Details.Add($"clip {clip}：{(hasSsif ? "双路（m2ts + ssif）" : "单路（m2ts）")}，PMT=0x{pmtPid:X4}，基准 PTS={basePts}，"
                        + $"排期位移={align2d.DueShiftPts}（{align2d.Text}）");

            // ---- 2D 路径：m2ts ----
            var m2Stat = SplicePath("2D 路径", inputM2ts, workM2ts, pmtPid, removeSet, specs, basePts,
                                    align2d.DueShiftPts, r, log);
            if (m2Stat == null)
            {
                Warn(r, log, $"clip {clip} 的 m2ts 注入失败，跳过它的 CLPI / MPLS 更新");
                continue;
            }
            okPaths++;

            // ---- 3D 路径：ssif（与 2D 用同一组 PID / 同一基准 PTS / 各自的排期位移） ----
            if (hasSsif)
            {
                var s3Stat = SplicePath("3D 路径", inputSsif!, workSsif, pmtPid, removeSet, specs, basePts,
                                        align3d?.DueShiftPts ?? 0, r, log);
                if (s3Stat != null) okPaths++;
                else Warn(r, log, $"clip {clip} 的 SSIF 注入失败：3D 播放路径未更新（2D 路径已完成）");
            }

            // ---- CLPI：ProgramInfo 追加流 + EP_map 全表重建（按新 m2ts 的包号） ----
            UpdateClpi(clip, inputClpi, dstClpi, removeSet, specs, workM2ts, videoPids, r, log, audioMeta);

            injected.Add(clip);
        }

        // ---- MPLS：更新所有“只引用已注入 clip”的播放列表（2D 与 3D 各一份） ----
        if (injected.Count > 0)
            UpdatePlaylists(dstRoot, injected, specs, removeSet, r, log, audioMeta);

        r.Ok = okPaths;
        var summary = $"[双路] 完成：成功路径 {r.Ok} 条（{(r.Is3D ? "2D + 3D 双路" : "仅 2D 单路")}），"
                    + $"已注入 clip {injected.Count} 个，警告 {r.Warnings.Count} 条";
        SafeLog(log, summary);
        r.Details.Add(summary);
        if (r.Warnings.Count > 0)
        {
            SafeLog(log, "[双路] 警告：");
            foreach (var w in r.Warnings) SafeLog(log, "  ⚠ " + w);
        }
    }

    // ================= 轨道处理 =================

    private sealed class AudioMeta
    {
        public int Channels = 2;
        public int SampleRate = 48000;
        public byte Coding = 0x81;
    }

    /// <summary>补 PID、去重、过滤不存在的文件、检查与既有流编号冲突。</summary>
    private static List<TrackSpec> NormalizeTracks(List<TrackSpec> input, ushort newPidBase,
                                                   HashSet<ushort> existingPids,
                                                   DualPathResult r, Action<string> log)
    {
        var list = new List<TrackSpec>();
        ushort next = newPidBase == 0 ? (ushort)0x1200 : newPidBase;
        foreach (var t in input)
        {
            if (t == null) continue;
            if (string.IsNullOrWhiteSpace(t.Path) || !File.Exists(t.Path))
            {
                Warn(r, log, $"轨道文件不存在，已跳过：{(string.IsNullOrWhiteSpace(t.Path) ? "(空路径)" : t.Path)}");
                continue;
            }
            if (t.Kind == TrackKind.AudioPairThdAc3
                && (string.IsNullOrWhiteSpace(t.Path2) || !File.Exists(t.Path2)))
            {
                Warn(r, log, $"AUDPAIR 轨道缺少 AC-3 伴轨文件，已跳过：{(string.IsNullOrWhiteSpace(t.Path2) ? "(空路径)" : t.Path2)}");
                continue;
            }
            var pid = t.Pid;
            if (pid == 0)
            {
                for (int i = 0; i < 64 && (next == 0 || existingPids.Contains(next) || list.Any(x => x.Pid == next)); i++)
                    next = (ushort)(next + 1);
                pid = next;
                if (pid == 0) { Warn(r, log, "无法分配新 PID，已跳过一条轨道"); continue; }
            }
            if (existingPids.Contains(pid))
            {
                Warn(r, log, $"PID 0x{pid:X4} 已被该播放列表的既有流占用，已跳过轨道 {Path.GetFileName(t.Path)}");
                continue;
            }
            if (list.Any(x => x.Pid == pid))
            {
                Warn(r, log, $"PID 0x{pid:X4} 在新增轨道里重复，已跳过轨道 {Path.GetFileName(t.Path)}");
                continue;
            }
            list.Add(new TrackSpec
            {
                Kind = t.Kind,
                Path = t.Path,
                Path2 = t.Path2,
                Pid = pid,
                Language = NormalizeLanguage(t.Language),
                DelayMs = t.DelayMs,
            });
        }
        return list;
    }

    private static string NormalizeLanguage(string? lang)
    {
        var s = (lang ?? "").Trim().ToLowerInvariant();
        return s.Length == 3 ? s : "und";
    }

    private static AudioMeta GetAudioMeta(string path, Dictionary<string, AudioMeta> cache)
    {
        if (cache.TryGetValue(path, out var meta)) return meta;
        meta = new AudioMeta();
        try
        {
            if (DtsFile.LooksLikeDts(path))
            {
                var d = DtsFile.Load(path);
                meta.Channels = d.Channels;
                meta.SampleRate = d.SampleRate;
                meta.Coding = d.IsDtsHd ? (d.HasXll ? (byte)0x86 : (byte)0x85) : (byte)0x82;
            }
            else if (Eac3File.LooksLikeEac3(path))
            {
                var e = Eac3File.Load(path);
                meta.Channels = e.Channels;
                meta.SampleRate = e.SampleRate;
                meta.Coding = 0x84;
            }
            else
            {
                var a = Ac3File.Load(path);
                meta.Channels = a.Channels;
                meta.SampleRate = a.SampleRate;
                meta.Coding = 0x81;
            }
        }
        catch
        {
            // 参数探测失败时按 AC-3 5.1 写表（与 apply2 的兜底保持一致）
        }
        cache[path] = meta;
        return meta;
    }

    /// <summary>
    /// 按轨道类型取 MPLS/CLPI 需要的属性：AUDPAIR 用 TrueHD 主轨的参数、coding 0x83（盘结构里仍是一条 TrueHD 音轨）。
    /// </summary>
    private static AudioMeta GetAudioMeta(TrackSpec spec, Dictionary<string, AudioMeta> cache)
    {
        if (spec.Kind != TrackKind.AudioPairThdAc3) return GetAudioMeta(spec.Path, cache);

        var key = spec.Path + "|AUDPAIR|" + spec.Path2;
        if (cache.TryGetValue(key, out var meta)) return meta;
        meta = new AudioMeta();
        try
        {
            var h = TrueHdFile.Load(spec.Path);
            meta.Channels = h.Channels;
            meta.SampleRate = h.SampleRate;
            meta.Coding = 0x83;
        }
        catch
        {
            // 探测失败时按 TrueHD 多声道兜底（与 apply2 的兜底保持一致）
            meta.Channels = 6;
            meta.SampleRate = 48000;
            meta.Coding = 0x83;
        }
        cache[key] = meta;
        return meta;
    }

    // ================= 单条路径的注入 =================

    private sealed class PathStat
    {
        public string Label = "";
        public string SrcPath = "";
        public string DstPath = "";
        public long SrcPackets;
        public long OutPackets;
        public long Inserted;
        public long Removed;
        public long PmtRewrites;
        public readonly List<string> Problems = new();
    }

    /// <summary>把一组轨道注入一条路径（m2ts 或 ssif）：写临时文件 → 自检 → 覆盖目标。</summary>
    private static PathStat? SplicePath(string label, string srcPath, string dstPath, ushort pmtPid,
                                        HashSet<ushort> remove, List<TrackSpec> specs, long basePts,
                                        long dueShiftPts, DualPathResult r, Action<string> log)
    {
        var stat = new PathStat { Label = label, SrcPath = srcPath, DstPath = dstPath };
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dstPath))!);
            long srcLen = new FileInfo(srcPath).Length;
            stat.SrcPackets = srcLen / RecordSize;

            long addedBytes = 0;
            foreach (var t in specs)
            {
                try { addedBytes += new FileInfo(t.Path).Length; } catch { }
                if (!string.IsNullOrWhiteSpace(t.Path2))
                    try { addedBytes += new FileInfo(t.Path2).Length; } catch { }
            }
            long need = srcLen + addedBytes + (64L << 20);
            if (SameRoot(srcPath, dstPath)) need += srcLen;   // 源与目标同盘：临时文件与源同时存在
            if (!HasFreeSpace(dstPath, need, out var avail))
            {
                Warn(r, log, $"✗ {label}跳过：目标盘空间不足（预计需要 {Gb(need)}，可用 {Gb(avail)}）");
                return null;
            }

            SafeLog(log, $"[双路] {label}开始：{Path.GetFileName(srcPath)}  {stat.SrcPackets:N0} 包 / {Gb(srcLen)}"
                         + $"（可用 {Gb(avail)}）");
            var sw = Stopwatch.StartNew();

            tmp = dstPath + ".injecting";
            TryDelete(tmp);
            M2tsSplicer.Result res;
            try
            {
                res = M2tsSplicer.Splice(srcPath, tmp, pmtPid, remove, specs, basePts, dueShiftPts);
            }
            catch (Exception ex)
            {
                TryDelete(tmp);
                Warn(r, log, $"✗ {label}失败：{ex.Message}");
                return null;
            }

            stat.Inserted = res.InsertedPackets;
            stat.Removed = res.RemovedPackets;
            stat.PmtRewrites = res.PmtRewrites;
            stat.OutPackets = new FileInfo(tmp).Length / RecordSize;
            long newLen = new FileInfo(tmp).Length;

            long expected = stat.SrcPackets - stat.Removed + stat.Inserted;
            if (stat.OutPackets != expected)
                stat.Problems.Add($"输出包数 {stat.OutPackets:N0} ≠ 期望 {expected:N0}（源 {stat.SrcPackets:N0}，插入 {stat.Inserted:N0}，删除 {stat.Removed:N0}）");
            if (stat.PmtRewrites == 0)
                stat.Problems.Add("PMT 未被改写（新轨道可能不会被播放器识别）");

            // ---- 自检：全量扫描输出，确认新 PID 有包、同步字节正常 ----
            var scan = InjectGuard.Scan(tmp, syncSampleEvery: 1000);
            long newPidPackets = 0;
            foreach (var pid in specs.Select(x => x.Pid).Distinct().OrderBy(x => x))
            {
                scan.ByPid.TryGetValue(pid, out var c);
                newPidPackets += c;
                if (c <= 0) stat.Problems.Add($"新增 PID 0x{pid:X4} 未写入任何包");
            }
            if (newPidPackets != stat.Inserted)
                stat.Problems.Add($"新增 PID 合计 {newPidPackets:N0} 包 ≠ 插入计数 {stat.Inserted:N0}（源里可能已有同号 PID）");
            if (scan.SyncSampled == 0)
                stat.Problems.Add("同步字节抽检没有样本");
            else if (scan.SyncBad > 0)
                stat.Problems.Add($"同步字节抽检 {scan.SyncSampled:N0} 条中有 {scan.SyncBad:N0} 条错误");

            // ---- 覆盖同名文件 ----
            MakeWritable(dstPath);
            File.Move(tmp, dstPath, true);
            tmp = null;
            sw.Stop();

            long delta = stat.OutPackets - stat.SrcPackets;
            var line = $"[双路] {label}完成：{Path.GetFileName(dstPath)}  {stat.SrcPackets:N0} 包 → {stat.OutPackets:N0} 包"
                     + $"（{Signed(delta)}，插入 {stat.Inserted:N0} 包 / 删除 {stat.Removed:N0} 包），"
                     + $"{Gb(srcLen)} → {Gb(newLen)}，PMT 改写 {stat.PmtRewrites:N0} 次，耗时 {sw.Elapsed.TotalSeconds:F0}s";
            SafeLog(log, line);
            r.Details.Add(line);

            if (stat.Problems.Count == 0)
            {
                var okLine = $"[双路] {label}自检：包数 / 新 PID / 同步字节 全部一致 ✓";
                SafeLog(log, okLine);
                r.Details.Add(okLine);
            }
            else
            {
                foreach (var p in stat.Problems)
                    Warn(r, log, $"{label}自检未通过：{p}");
            }
            return stat;
        }
        catch (Exception ex)
        {
            if (tmp != null) TryDelete(tmp);
            Warn(r, log, $"✗ {label}异常：{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // ================= CLPI / MPLS 更新 =================

    private static void UpdateClpi(string clip, string? inputClpi, string dstClpi,
                                   HashSet<ushort> remove, List<TrackSpec> specs,
                                   string newM2ts, ushort[] videoPids,
                                   DualPathResult r, Action<string> log,
                                   Dictionary<string, AudioMeta> audioMeta)
    {
        if (inputClpi == null)
        {
            Warn(r, log, $"clip {clip} 缺少 CLPI，已跳过 CLPI 更新（播放器可能不识别新轨道）");
            return;
        }
        var temps = new List<string>();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dstClpi))!);
            var tag = Guid.NewGuid().ToString("N")[..8];
            string Tmp(string kind) { var p = dstClpi + "." + kind + tag + ".t"; temps.Add(p); return p; }

            string cur = inputClpi;
            if (remove.Count > 0)
            {
                var t = Tmp("r");
                BdmvWriter.RemoveFromClpi(cur, t, remove);
                cur = t;
            }
            foreach (var spec in specs)
            {
                var t = Tmp("s" + spec.Pid.ToString("X4"));
                if (spec.Kind == TrackKind.Subtitle)
                {
                    BdmvWriter.AppendPgToClpi(cur, t, spec.Pid, spec.Language);
                }
                else
                {
                    var meta = GetAudioMeta(spec, audioMeta);
                    BdmvWriter.AppendAudioToClpi(cur, t, spec.Pid, spec.Language, meta.Channels, meta.SampleRate, meta.Coding);
                }
                cur = t;
            }

            var sw = Stopwatch.StartNew();
            var irap = EpScan.ScanMulti(newM2ts, videoPids);
            long total = new FileInfo(newM2ts).Length / RecordSize;
            var final = Tmp("e");
            var msg = ClpiRebuild.Rebuild(cur, final, irap, total);
            foreach (var f in temps.Where(f => !string.Equals(f, final, StringComparison.OrdinalIgnoreCase)))
                TryDelete(f);
            MakeWritable(dstClpi);
            File.Move(final, dstClpi, true);
            temps.Clear();

            var line = $"[双路] CLPI 已更新：{clip}.clpi  新增 {specs.Count} 条流"
                     + (remove.Count > 0 ? $" / 删除 {remove.Count} 条" : "")
                     + $"，{msg}，扫描 {sw.Elapsed.TotalSeconds:F0}s";
            SafeLog(log, line);
            r.Details.Add(line);
        }
        catch (Exception ex)
        {
            Warn(r, log, $"clip {clip} 的 CLPI 更新失败：{ex.Message}");
        }
        finally
        {
            foreach (var f in temps) TryDelete(f);
        }
    }

    /// <summary>给所有“只引用已注入 clip”的播放列表追加（或删除）轨道；2D / 3D 播放列表各更新一份。</summary>
    private static void UpdatePlaylists(string dstRoot, HashSet<string> injected,
                                        List<TrackSpec> specs, HashSet<ushort> remove,
                                        DualPathResult r, Action<string> log,
                                        Dictionary<string, AudioMeta> audioMeta)
    {
        var dir = Path.Combine(dstRoot, "PLAYLIST");
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.GetFiles(dir, "*.mpls").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            Playlist pl;
            try { pl = MplsParser.Parse(file); }
            catch (Exception ex) { Warn(r, log, $"播放列表 {Path.GetFileName(file)} 解析失败，已跳过：{ex.Message}"); continue; }

            var clips = pl.PlayItems.Select(p => p.Clip?.Trim() ?? "")
                                    .Where(c => c.Length > 0)
                                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (clips.Count == 0) continue;
            if (!clips.Any(c => injected.Contains(c))) continue;
            if (!clips.All(c => injected.Contains(c)))
            {
                Warn(r, log, $"播放列表 {Path.GetFileName(file)} 同时引用了未注入的 clip，已跳过（避免轨道表不一致）");
                continue;
            }

            var temps = new List<string>();
            try
            {
                var tag = Guid.NewGuid().ToString("N")[..8];
                string Tmp(string kind) { var p = Path.Combine(dir, "." + Path.GetFileName(file) + "." + kind + tag + ".t"); temps.Add(p); return p; }

                // 先链式改到临时文件，全部成功后再覆盖工作目录里的播放列表
                string cur = file;
                if (remove.Count > 0)
                {
                    for (int i = 0; i < pl.PlayItems.Count; i++)
                    {
                        var t = Tmp("r" + i);
                        BdmvWriter.RemoveFromMpls(cur, t, remove, i);
                        cur = t;
                    }
                }
                foreach (var spec in specs)
                {
                    for (int i = 0; i < pl.PlayItems.Count; i++)
                    {
                        var t = Tmp("s" + spec.Pid.ToString("X4") + "_" + i);
                        if (spec.Kind == TrackKind.Subtitle)
                        {
                            BdmvWriter.AppendPgToMpls(cur, t, spec.Pid, spec.Language, i);
                        }
                        else
                        {
                            var meta = GetAudioMeta(spec, audioMeta);
                            BdmvWriter.AppendAudioToMpls(cur, t, spec.Pid, spec.Language, meta.Channels, meta.SampleRate, meta.Coding, i);
                        }
                        cur = t;
                    }
                }
                MakeWritable(file);
                File.Copy(cur, file, true);

                var line = $"[双路] 播放列表已更新：{Path.GetFileName(file)}  {pl.PlayItems.Count} 段"
                         + $"（{(pl.SubPathCount > 0 ? $"3D SubPath={pl.SubPathCount}" : "2D")}，"
                         + $"新增 {specs.Count} 条{(remove.Count > 0 ? $" / 删除 {remove.Count} 条" : "")}）";
                SafeLog(log, line);
                r.Details.Add(line);
            }
            catch (Exception ex)
            {
                Warn(r, log, $"播放列表 {Path.GetFileName(file)} 更新失败：{ex.Message}");
            }
            finally
            {
                foreach (var f in temps) TryDelete(f);
            }
        }
    }

    // ================= 小工具 =================

    /// <summary>
    /// 定位 BDMV 目录：允许直接传 BDMV 本身（不限目录名，只要含 PLAYLIST），
    /// 也允许传上一级目录（其下或深层有 BDMV）。
    /// </summary>
    private static string? ResolveBdmvDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (Directory.Exists(path) && Directory.Exists(Path.Combine(path, "PLAYLIST")))
                return Path.GetFullPath(path);
            var sub = Path.Combine(path, "BDMV");
            if (Directory.Exists(Path.Combine(sub, "PLAYLIST")))
                return Path.GetFullPath(sub);
        }
        catch { /* 路径非法时回退到 Bdmv.Resolve */ }
        return Bdmv.Resolve(path);
    }

    /// <summary>从 CLPI 的 ProgramInfo 读 PMT PID（读不到就按 0x0100）。</summary>
    private static ushort ReadPmtPid(string clpiPath)
    {
        try
        {
            var b = File.ReadAllBytes(clpiPath);
            if (b.Length < 60) return 0x0100;
            int progAddr = (b[12] << 24) | (b[13] << 16) | (b[14] << 8) | b[15];
            if (progAddr <= 0 || progAddr + 12 > b.Length) return 0x0100;
            int pmt = (b[progAddr + 10] << 8) | b[progAddr + 11];
            return pmt > 0 ? (ushort)pmt : (ushort)0x0100;
        }
        catch
        {
            return 0x0100;
        }
    }

    private static bool SameRoot(string a, string b)
    {
        try
        {
            var ra = Path.GetPathRoot(Path.GetFullPath(a));
            var rb = Path.GetPathRoot(Path.GetFullPath(b));
            return !string.IsNullOrEmpty(ra) && string.Equals(ra, rb, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool HasFreeSpace(string dstPath, long need, out long available)
    {
        available = 0;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dstPath));
            if (string.IsNullOrEmpty(root)) return true;
            available = new DriveInfo(root).AvailableFreeSpace;
            return available >= need;
        }
        catch
        {
            return true;   // 读不到空间就交给 IO 自己报错
        }
    }

    private static string Gb(long bytes) => $"{bytes / 1024.0 / 1024 / 1024:F1} GB";

    private static string Signed(long v) => v >= 0 ? "+" + v.ToString("N0") : v.ToString("N0");

    private static void TryDelete(string path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>从只读挂载 / robocopy 复制来的文件可能带只读属性，覆盖前先清掉。</summary>
    private static void MakeWritable(string path)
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

    private static void SafeLog(Action<string> log, string message)
    {
        try { log(message); }
        catch { /* 日志回调异常不影响注入 */ }
    }

    private static void Warn(DualPathResult r, Action<string> log, string message)
    {
        r.Warnings.Add(message);
        SafeLog(log, "⚠ " + message);
    }
}
