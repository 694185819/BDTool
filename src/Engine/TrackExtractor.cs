using System.Globalization;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>可提取的轨道类型：字幕 / 各音频编码 / 主视频。</summary>
public enum ExtractKind
{
    /// <summary>PGS 字幕 → .sup（PG 记录序列）。</summary>
    Subtitle,

    /// <summary>AC-3 → .ac3（裸 ES）。</summary>
    Ac3,

    /// <summary>E-AC-3 → .eac3（裸 ES）。</summary>
    Eac3,

    /// <summary>DTS / DTS-HD（HRA / MA）→ .dtshd（DTSHDHDR + STRMDATA + NAVI-TBL）。</summary>
    DtsHd,

    /// <summary>TrueHD / MLP → .thd（裸 AU 流）。</summary>
    TrueHd,

    /// <summary>LPCM → .wav（标准 WAV 头，样本大端转小端）。</summary>
    Lpcm,

    /// <summary>H.264 / AVC 主视频 → .h264（Annex-B 裸 ES）。</summary>
    VideoAvc,

    /// <summary>HEVC / H.265 主视频 → .hevc（Annex-B 裸 ES）。</summary>
    VideoHevc,
}

/// <summary>一条轨道提取请求（命令行 / GUI / 自检共用）。</summary>
public sealed class ExtractRequest
{
    /// <summary>m2ts 路径（用 BDMV + 播放列表时可为空，改用 <see cref="BdmvPath"/> + <see cref="MplsName"/>）。</summary>
    public string M2tsPath = "";

    /// <summary>BDMV 路径（ExtractFromPlaylist 用）。</summary>
    public string BdmvPath = "";

    /// <summary>播放列表名（如 00001.mpls；ExtractFromPlaylist 用）。</summary>
    public string MplsName = "";

    public ushort Pid;

    public ExtractKind Kind;

    public string OutputPath = "";

    /// <summary>可选：只取某个时间范围（90kHz，含）。-1 = 不限。</summary>
    public long StartPts = -1;

    /// <summary>可选：结束时间（90kHz，不含）。-1 = 不限。</summary>
    public long EndPts = -1;
}

/// <summary>
/// 一条轨道的提取结果。Packets / PesCount / PayloadBytes / DurationSeconds 是简报要求的四个字段，
/// 其余为报告与 GUI 展示用的附加信息。
/// </summary>
public sealed class ExtractResult
{
    /// <summary>扫描过的 192 字节记录数。</summary>
    public long Packets;

    /// <summary>目标 PID 实际处理的 PES 数（区间外的 PES 不计）。</summary>
    public long PesCount;

    /// <summary>写进输出文件的载荷字节数。</summary>
    public long PayloadBytes;

    /// <summary>轨道时长（秒；音轨由回读解析器给出，视频/字幕按 PTS 跨度估算）。</summary>
    public double DurationSeconds;

    /// <summary>警告（不中断提取；命令行报告与 GUI 日志会列出）。</summary>
    public List<string> Warnings = new();

    // ---- 附加信息（报告 / GUI 用） ----

    /// <summary>输出文件路径。</summary>
    public string OutputPath = "";

    /// <summary>轨道类型文字（如 "AC-3"、"DTS-HD MA"）。</summary>
    public string KindText = "";

    /// <summary>回读得到的单位数（音频帧 / AU / 显示集）。</summary>
    public long Units;

    /// <summary>回读自检摘要（一行）。</summary>
    public string VerifyText = "";

    /// <summary>首个 / 末个时间戳（90kHz，-1 = 无）。</summary>
    public long FirstPts = -1;
    public long LastPts = -1;

    /// <summary>给命令行报告用的多行描述。</summary>
    public string Summary
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine($"类型      : {KindText}");
            sb.AppendLine($"输出      : {OutputPath}");
            sb.AppendLine($"扫描记录  : {Packets:N0} 条（192 字节/条）");
            sb.AppendLine($"PES 数    : {PesCount:N0}");
            sb.AppendLine($"载荷字节  : {PayloadBytes:N0}");
            sb.AppendLine($"时长      : {TimeSpan.FromSeconds(Math.Max(0, DurationSeconds)):hh\\:mm\\:ss\\.fff}");
            if (Units > 0) sb.AppendLine($"单位数    : {Units:N0}");
            if (VerifyText.Length > 0) sb.AppendLine($"回读自检  : {VerifyText}");
            if (FirstPts >= 0) sb.AppendLine($"PTS 范围  : {FirstPts} ~ {LastPts}（90kHz）");
            return sb.ToString();
        }
    }
}

/// <summary>--extract-all 里的一条轨道（清单 + 结果 / 错误）。</summary>
public sealed class ExtractAllItem
{
    public ushort Pid;
    public ExtractKind? Kind;
    public int CodingType;
    public string Language = "";
    public string Codec = "";
    public string OutputPath = "";
    public ExtractResult? Result;
    public string? Error;

    public string KindText => Kind is { } k ? TrackExtractor.KindName(k) : "不支持";
}

/// <summary>播放列表里的一条轨道（--extract / --extract-all / GUI 默认命名用）。</summary>
public sealed class PlaylistTrackInfo
{
    public ushort Pid;
    public int CodingType;
    public string Language = "";
    public string Codec = "";
    public ExtractKind? Kind;

    public string KindText => Kind is { } k ? TrackExtractor.KindName(k) : "不支持";
}

/// <summary>
/// 轨道提取保存（--extract / --extract-pid / --extract-all、GUI「提取选中轨道」、自检 AC 组）。
///
/// 核心流程：
///   1. 逐条读 192 字节 m2ts 记录（4 字节 ATS + 188 字节 TS），按 PID 过滤；
///   2. 按 PUSI 重组 PES（PES 头可能跨 TS 包），解析 PTS/DTS 与 3 字节 PES 扩展；
///   3. 按格式把载荷写成标准文件：
///        · 字幕：PES 载荷是 PGS 段（PCS/WDS/PDS/ODS/END 各占一个 PES），按显示集整组写成
///          SUP 记录（PG + PTS + DTS + 段字节），PTS/DTS 取 PES 的 90kHz 值；
///        · AC-3 / E-AC-3 / 视频：去掉 PES 头后的裸载荷直接串接；
///        · DTS-HD：PES 载荷（核心帧 / 扩展帧）串接成 STRMDATA，外面补 DTSHDHDR（140 字节）+
///          NAVI-TBL 容器（与 DtsFile 的解析口径反向对齐）；
///        · TrueHD：PES 载荷（一个 AU）串接成裸流；同一 PID 的 AC-3 伴轨子流（0F 81 76）自动剔除；
///        · LPCM：解析 5ms 帧的 4 字节头，样本大端→小端、BD 声道顺序→WAV 顺序，写 WAV 头。
///   4. 按 PES PTS 做时间范围裁剪（StartPts 含 / EndPts 不含，PES 边界对齐）；
///      从播放列表提取时按 PI 的 in/out 裁剪，并把 PTS 映射到播放列表时间轴（首 PI 起点 = 0）；
///   5. 写完用项目里已有的解析器回读自检（PGS / AC-3 / E-AC-3 / DTS-HD / TrueHD / LPCM），
///      结果写进 <see cref="ExtractResult"/>，不通过只记警告、不删成品。
///
/// 流式处理：绝不做 File.ReadAllBytes；每 6 MiB 记录读一次盘，PES 缓冲按需增长（上限 32 MiB）。
/// </summary>
public static class TrackExtractor
{
    private const int RecordSize = 192;

    /// <summary>每次读盘的记录数（32768 × 192 = 6 MiB）。</summary>
    private const int ChunkRecords = 32768;

    /// <summary>单个 PES 的缓冲上限（4K 高码率一帧也远小于此；超过视为损坏）。</summary>
    private const int MaxPesBytes = 32 << 20;

    /// <summary>PES 扩展里 AC-3 伴轨的子流号（TrueHD 轨同一 PID 的 0F 81 76）。</summary>
    private const byte TrueHdAc3Companion = 0x76;

    /// <summary>DTS-HD 扩展子流的子流号（0F/01 81 72）。</summary>
    private const byte DtsHdExtension = 0x72;

    // ================================================================ 公共小工具

    /// <summary>格式对应的输出扩展名（含点）。</summary>
    public static string Extension(ExtractKind kind) => kind switch
    {
        ExtractKind.Subtitle => ".sup",
        ExtractKind.Ac3 => ".ac3",
        ExtractKind.Eac3 => ".eac3",
        ExtractKind.DtsHd => ".dtshd",
        ExtractKind.TrueHd => ".thd",
        ExtractKind.Lpcm => ".wav",
        ExtractKind.VideoAvc => ".h264",
        ExtractKind.VideoHevc => ".hevc",
        _ => ".bin",
    };

    /// <summary>轨道类型的显示名（与解析器 / ffprobe 的叫法一致）。</summary>
    public static string KindName(ExtractKind kind) => kind switch
    {
        ExtractKind.Subtitle => "PGS 字幕",
        ExtractKind.Ac3 => "AC-3",
        ExtractKind.Eac3 => "E-AC-3",
        ExtractKind.DtsHd => "DTS / DTS-HD",
        ExtractKind.TrueHd => "TrueHD / MLP",
        ExtractKind.Lpcm => "LPCM",
        ExtractKind.VideoAvc => "H.264 / AVC",
        ExtractKind.VideoHevc => "HEVC / H.265",
        _ => "未知",
    };

    /// <summary>是否音轨（决定回读校验 / 时长口径）。</summary>
    public static bool IsAudio(ExtractKind kind) => kind is
        ExtractKind.Ac3 or ExtractKind.Eac3 or ExtractKind.DtsHd or ExtractKind.TrueHd or ExtractKind.Lpcm;

    /// <summary>
    /// MPLS STN / PMT 的 coding_type（stream_type）→ 提取类型。不支持的编码返回 null
    /// （MPEG-2 / VC-1 视频、IG 菜单、文字字幕等）。
    /// </summary>
    public static ExtractKind? KindFromCodingType(int codingType) => codingType switch
    {
        0x90 => ExtractKind.Subtitle,          // PGS
        0x81 => ExtractKind.Ac3,
        0x84 or 0xA1 => ExtractKind.Eac3,      // 主 / 次 E-AC-3
        0x82 or 0x85 or 0x86 or 0xA2 => ExtractKind.DtsHd,   // DTS / DTS-HD HRA / MA
        0x83 => ExtractKind.TrueHd,
        0x80 => ExtractKind.Lpcm,
        0x1B or 0x20 => ExtractKind.VideoAvc,  // H.264 / MVC（3D 依赖视点也是 AVC 裸流）
        0x24 => ExtractKind.VideoHevc,
        _ => null,
    };

    /// <summary>PID 的十六进制显示（0x1100）。</summary>
    public static string PidText(ushort pid) => $"0x{pid:X4}";

    /// <summary>把 BDMV 路径 + 播放列表名（可带 / 不带 .mpls，也可以直接给 mpls 完整路径）解析成 mpls 完整路径。</summary>
    public static string PlaylistPath(string bdmvPath, string mplsNameOrPath)
    {
        var bdmv = Bdmv.Resolve(bdmvPath) ?? throw new InvalidDataException($"找不到 BDMV 目录：{bdmvPath}");
        return ResolveMpls(bdmv, mplsNameOrPath);
    }

    // ================================================================ 公开入口

    /// <summary>从单条 m2ts 抽一条轨道（StartPts / EndPts 为 90kHz，含 / 不含，-1 = 不限）。</summary>
    public static ExtractResult Extract(string m2tsPath, ushort pid, ExtractKind kind, string outPath,
                                        long startPts = -1, long endPts = -1,
                                        Action<string>? log = null, Action<int, string>? progress = null,
                                        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(m2tsPath)) throw new InvalidDataException("提取失败：m2ts 路径为空");
        if (!File.Exists(m2tsPath)) throw new InvalidDataException($"提取失败：m2ts 不存在：{m2tsPath}");
        if (string.IsNullOrWhiteSpace(outPath)) throw new InvalidDataException("提取失败：输出路径为空");

        EnsureNotSourceFile(outPath, m2tsPath);
        PrepareOutput(outPath);
        var job = NewJob(pid, kind, outPath);
        job.Sink.SetRange(startPts, endPts);
        job.ClipIn = startPts;
        job.ClipOut = endPts;

        log?.Invoke($"开始提取 {KindName(kind)}：{Path.GetFileName(m2tsPath)} PID {PidText(pid)} → {outPath}");
        long len = new FileInfo(m2tsPath).Length;
        if (len % RecordSize != 0)
            job.Result.Warnings.Add($"m2ts 长度 {len:N0} 不是 {RecordSize} 的整数倍（可能被截断，末尾剩余 {len % RecordSize} 字节）");

        var stats = new PesScanStats();
        var jobs = new List<Job> { job };
        ScanClip(m2tsPath, new HashSet<ushort> { pid }, jobs, useTimeline: false,
                 baseProgress: 0, progressSpan: 100, log, progress, token, stats);

        FinishJob(job, token);
        MergeStats(stats, job.Result);
        if (progress != null) progress(100, "完成");
        log?.Invoke($"提取完成：{Path.GetFileName(outPath)}（{job.Result.PayloadBytes:N0} 字节，{job.Result.PesCount:N0} 个 PES）");
        return job.Result;
    }

    /// <summary>
    /// 从 BDMV + 播放列表抽一条轨道：按各 PI 的 in/out 裁剪，并把 PTS 映射到播放列表时间轴
    /// （整条播放列表从 0 开始，跨 PI 连续）。播放列表里没有该 PID 时退化为“对每个 PI 的 clip 都扫该 PID”。
    /// </summary>
    public static ExtractResult ExtractFromPlaylist(string bdmvPath, string mplsName, ushort pid, ExtractKind kind,
                                                    string outPath, Action<string>? log = null,
                                                    Action<int, string>? progress = null,
                                                    CancellationToken token = default)
    {
        var bdmv = Bdmv.Resolve(bdmvPath) ?? throw new InvalidDataException($"提取失败：找不到 BDMV 目录：{bdmvPath}");
        var mpls = ResolveMpls(bdmv, mplsName);
        EnsureNotInsideBdmv(outPath, bdmv);
        PrepareOutput(outPath);
        var job = NewJob(pid, kind, outPath);

        log?.Invoke($"开始提取 {KindName(kind)}：{Path.GetFileName(mpls)} PID {PidText(pid)} → {outPath}");
        var ranges = BuildPiRanges(mpls, log);
        var jobs = new List<Job> { job };
        RunPlaylist(bdmv, mpls, ranges, jobs, log, progress, token);
        FinishJob(job, token);

        if (progress != null) progress(100, "完成");
        log?.Invoke($"提取完成：{Path.GetFileName(outPath)}（{job.Result.PayloadBytes:N0} 字节，{job.Result.PesCount:N0} 个 PES）");
        return job.Result;
    }

    /// <summary>
    /// 把一个播放列表里所有可提取的轨道抽到输出目录（命名 &lt;mpls&gt;_&lt;pid&gt;_&lt;语言&gt;.&lt;扩展名&gt;）。
    /// 只扫每个 clip 一遍（单次读盘把多条轨同时分流），不支持的流（IG 菜单 / 文字字幕 / MPEG-2 / VC-1）记一条提示后跳过。
    /// </summary>
    public static List<ExtractAllItem> ExtractAllFromPlaylist(string bdmvPath, string mplsName, string outputDir,
                                                              Action<string>? log = null,
                                                              Action<int, string>? progress = null,
                                                              CancellationToken token = default)
    {
        var bdmv = Bdmv.Resolve(bdmvPath) ?? throw new InvalidDataException($"提取失败：找不到 BDMV 目录：{bdmvPath}");
        var mpls = ResolveMpls(bdmv, mplsName);
        EnsureNotInsideBdmv(outputDir, bdmv);
        Directory.CreateDirectory(outputDir);

        var tracks = ListPlaylistTracks(bdmv, mpls);
        if (tracks.Count == 0) throw new InvalidDataException($"提取失败：播放列表里没有任何轨道：{Path.GetFileName(mpls)}");

        var baseName = Path.GetFileNameWithoutExtension(mpls);
        var items = new List<ExtractAllItem>();
        var jobs = new List<Job>();
        var itemOfJob = new Dictionary<Job, ExtractAllItem>();
        foreach (var t in tracks)
        {
            var item = new ExtractAllItem
            {
                Pid = t.Pid,
                Kind = t.Kind,
                CodingType = t.CodingType,
                Language = t.Language,
                Codec = t.Codec,
                OutputPath = "",
            };
            items.Add(item);
            if (t.Kind is not { } kind)
            {
                item.Error = $"不支持的编码（coding_type=0x{t.CodingType:X2} / {t.Codec}）";
                log?.Invoke($"跳过 PID {PidText(t.Pid)}：{item.Error}");
                continue;
            }
            var lang = string.IsNullOrWhiteSpace(t.Language) ? "und" : t.Language.Trim().ToLowerInvariant();
            // 外语种 / 异常语言码做一次文件名清洗（只保留字母数字下划线）
            var safeLang = new string(lang.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_').ToArray());
            if (safeLang.Length == 0) safeLang = "und";
            var file = Path.Combine(outputDir, $"{baseName}_{t.Pid:x4}_{safeLang}{Extension(kind)}");
            PrepareOutput(file);
            item.OutputPath = file;
            var job = NewJob(t.Pid, kind, file);
            jobs.Add(job);
            itemOfJob[job] = item;
            log?.Invoke($"准备提取 PID {PidText(t.Pid)} {KindName(kind)}（{t.Language}）→ {Path.GetFileName(file)}");
        }

        if (jobs.Count == 0)
        {
            foreach (var it in items) it.Error ??= "没有可提取的轨道";
            return items;
        }

        var ranges = BuildPiRanges(mpls, log);
        RunPlaylist(bdmv, mpls, ranges, jobs, log, progress, token);

        foreach (var job in jobs)
        {
            var item = itemOfJob[job];
            try
            {
                FinishJob(job, token);
                item.Result = job.Result;
            }
            catch (Exception ex)
            {
                item.Error = ex.Message;
            }
        }

        if (progress != null) progress(100, "完成");
        foreach (var it in items.Where(i => i.Kind != null))
            log?.Invoke(it.Result != null
                ? $"✔ PID {PidText(it.Pid)} {it.KindText} → {Path.GetFileName(it.OutputPath)}（{it.Result.PayloadBytes:N0} 字节）"
                : $"✗ PID {PidText(it.Pid)} {it.KindText}：{it.Error}");
        return items;
    }

    // ================================================================ 轨道清单 / 类型识别

    /// <summary>列出播放列表里出现过的全部轨道（同一 PID 在多个 PI 里出现只列一次）。</summary>
    public static List<PlaylistTrackInfo> ListPlaylistTracks(string bdmvPath, string mplsNameOrPath)
    {
        var bdmv = Bdmv.Resolve(bdmvPath) ?? throw new InvalidDataException($"找不到 BDMV 目录：{bdmvPath}");
        var mpls = ResolveMpls(bdmv, mplsNameOrPath);
        var pl = MplsParser.Parse(mpls);
        var list = new List<PlaylistTrackInfo>();
        var seen = new HashSet<ushort>();
        foreach (var pi in pl.PlayItems)
        {
            foreach (var s in pi.Streams)
            {
                if (s.Pid == 0 || !seen.Add(s.Pid)) continue;
                list.Add(new PlaylistTrackInfo
                {
                    Pid = s.Pid,
                    CodingType = s.CodingType,
                    Language = s.Language,
                    Codec = s.Codec,
                    Kind = KindFromCodingType(s.CodingType),
                });
            }
        }
        return list;
    }

    /// <summary>
    /// 按 m2ts 自动判断 PID 的轨道格式：先找 PMT（stream_type），找不到时退回按首个 PES 载荷的特征嗅探。
    /// 不支持的编码返回 null。
    /// </summary>
    public static ExtractKind? DetectKind(string m2tsPath, ushort pid)
    {
        if (string.IsNullOrWhiteSpace(m2tsPath) || !File.Exists(m2tsPath)) return null;

        // 1) PMT：PMT 通常在前几十 KB 内周期出现；跨包 section 也支持。最多解析到 96 MB 找第一个 PMT。
        var pmt = FindFirstPmt(m2tsPath, maxRecords: 500_000);
        if (pmt != null)
        {
            var entry = pmt.Entries.FirstOrDefault(e => e.Pid == pid);
            if (entry != null)
            {
                var kind = KindFromCodingType(entry.StreamType);
                if (kind != null) return kind;
                // PMT 有声明但编码不支持（如 IG 菜单 / 文字字幕）：不再猜，直接返回 null
                return null;
            }
        }

        // 2) 流头嗅探（合成盘 / 缺 PMT 的残缺流）
        return SniffKind(m2tsPath, pid);
    }

    /// <summary>按首个 PES 载荷的特征识别格式（PMT 找不到时的兜底）。</summary>
    public static ExtractKind? SniffKind(string m2tsPath, ushort pid)
    {
        byte[]? payload = null;
        var stats = new PesScanStats();
        try
        {
            var sniff = new SniffState
            {
                Pid = pid,
                OnPayload = p =>
                {
                    if (payload == null) payload = p.ToArray();
                    return false;      // 拿到第一个 PES 就停止扫描
                },
            };
            ScanClip(m2tsPath, new HashSet<ushort> { pid }, new List<Job>(), useTimeline: false,
                     baseProgress: 0, progressSpan: 0, log: null, progress: null, token: default,
                     stats: stats, sniff: sniff);
        }
        catch
        {
            return null;
        }
        if (payload == null || payload.Length < 4) return null;
        return SniffPayload(payload);
    }

    /// <summary>按一段 PES 载荷开头的特征识别格式（TrueHD/DTS/LPCM 等无 PMT 时用）。</summary>
    internal static ExtractKind? SniffPayload(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4) return null;

        // PGS：载荷第一个字节是段类型（PCS 0x16 最常见）
        if (b[0] is PgsReader.TypePcs or PgsReader.TypePds or PgsReader.TypeOds
                   or PgsReader.TypeWds or PgsReader.TypeEnd)
        {
            int size = (b[1] << 8) | b[2];
            if (b.Length >= 3 && size >= 0 && size <= b.Length - 3 + 4096) return ExtractKind.Subtitle;
        }

        // AC-3 / E-AC-3：0B 77 同步字
        if (b[0] == 0x0B && b[1] == 0x77)
        {
            if (b.Length >= 6)
            {
                int bsid = (b[5] >> 3) & 0x1F;
                return bsid > 10 ? ExtractKind.Eac3 : ExtractKind.Ac3;
            }
            return ExtractKind.Ac3;
        }

        // DTS 核心 / DTS-HD 扩展子流同步字
        if (b.Length >= 4 && ((b[0] == 0x7F && b[1] == 0xFE && b[2] == 0x80 && b[3] == 0x01)
                              || (b[0] == 0x64 && b[1] == 0x58 && b[2] == 0x20 && b[3] == 0x25)))
            return ExtractKind.DtsHd;

        // TrueHD / MLP：major sync 可能在 4 字节 AU 头之后（零售盘第一个 AU 不一定带 major sync）
        int search = Math.Min(b.Length - 4, 64);
        for (int i = 0; i <= search; i++)
        {
            if (b[i] != 0xF8 || b[i + 1] != 0x72 || b[i + 2] != 0x6F) continue;
            if (b[i + 3] is 0xBA or 0xBB) return ExtractKind.TrueHd;
        }

        // 视频：Annex-B 起始码 + NAL 头
        var video = SniffVideo(b);
        if (video != null) return video;

        // LPCM：4 字节帧头自洽性校验（payload_size 与 5ms 帧长、声道数、位深吻合）
        if (LooksLikeLpcmHeader(b)) return ExtractKind.Lpcm;

        return null;
    }

    private static ExtractKind? SniffVideo(ReadOnlySpan<byte> b)
    {
        // 找第一个 00 00 01 起始码（允许 4 字节起始码前面的 0）
        int p = -1;
        for (int i = 0; i + 3 < b.Length; i++)
        {
            if (b[i] == 0x00 && b[i + 1] == 0x00 && b[i + 2] == 0x01)
            {
                p = i;
                break;
            }
        }
        if (p < 0) return null;
        int nalStart = p + 3;
        if (nalStart >= b.Length) return null;
        int first = b[nalStart];
        // H.264：forbidden_zero_bit=0，nal_unit_type 1..23；常见 AUD(9)/SPS(7)/IDR(5)/非IDR(1)
        if ((first & 0x80) == 0)
        {
            int h264Type = first & 0x1F;
            int hevcType = (first >> 1) & 0x3F;
            if (h264Type is 9 or 7 or 8 or 5 or 1) return ExtractKind.VideoAvc;
            if (hevcType is 35 or 32 or 33 or 34 or 19 or 20 or 39 or 40 or 2) return ExtractKind.VideoHevc;
            if (hevcType is > 31 and < 64) return ExtractKind.VideoHevc;
            if (h264Type is >= 1 and <= 23) return ExtractKind.VideoAvc;
        }
        return null;
    }

    /// <summary>LPCM 帧头自洽性：payload_size == (rate/200) × paddedChannels × bytesPerSample。</summary>
    private static bool LooksLikeLpcmHeader(ReadOnlySpan<byte> b)
    {
        if (b.Length < 4) return false;
        int declared = (b[0] << 8) | b[1];
        int chCode = b[2] >> 4;
        int srCode = b[2] & 0x0F;
        int bitsCode = b[3] >> 6;
        if (declared <= 0) return false;
        var (channels, lfe) = LpcmChannels(chCode);
        if (channels <= 0) return false;
        int rate = srCode switch { 1 => 48000, 4 => 96000, 5 => 192000, _ => 0 };
        if (rate == 0) return false;
        int bits = bitsCode * 4 + 12;
        if (bits is not (16 or 20 or 24)) return false;
        int bps = bits == 16 ? 2 : 3;
        int padded = channels + (channels & 1);
        int expect = rate / 200 * padded * bps;
        return declared == expect || declared == expect + 1;   // +1 兼容个别 stuffing 写法
    }

    // ================================================================ 播放列表 → PI 区间

    /// <summary>一个 PlayItem 在播放列表时间轴上的位置 + clip 内 PTS 区间（90kHz）。</summary>
    private sealed class PiRange
    {
        public int Index;
        public string Clip = "";
        public long ClipIn;      // clip 内起始 PTS（90kHz）
        public long ClipOut;     // clip 内结束 PTS（90kHz，不含）
        public long TimelineStart;   // 播放列表时间轴起点（90kHz，首 PI = 0）
        public long Duration => ClipOut - ClipIn;
        public HashSet<ushort> Pids = new();
    }

    private static List<PiRange> BuildPiRanges(string mpls, Action<string>? log)
    {
        var pl = MplsParser.Parse(mpls);
        if (pl.PlayItems.Count == 0) throw new InvalidDataException($"播放列表里没有 PlayItem：{Path.GetFileName(mpls)}");
        var list = new List<PiRange>();
        long cursor = 0;
        for (int i = 0; i < pl.PlayItems.Count; i++)
        {
            var pi = pl.PlayItems[i];
            // MPLS 的 in/out 是 45kHz，统一乘 2 到 90kHz（与 PlaylistTimeline 口径一致）
            long inTicks = pi.InTime * 2;
            long outTicks = pi.OutTime * 2;
            if (string.IsNullOrEmpty(pi.Clip) || outTicks <= inTicks)
            {
                log?.Invoke($"⚠ PI#{i + 1} 没有有效时长（clip={pi.Clip}），已跳过");
                continue;
            }
            var r = new PiRange
            {
                Index = i,
                Clip = pi.Clip,
                ClipIn = inTicks,
                ClipOut = outTicks,
                TimelineStart = cursor,
            };
            foreach (var s in pi.Streams) if (s.Pid != 0) r.Pids.Add(s.Pid);
            list.Add(r);
            cursor += r.Duration;
        }
        if (list.Count == 0) throw new InvalidDataException($"播放列表没有任何有效 PlayItem：{Path.GetFileName(mpls)}");
        return list;
    }

    // ================================================================ 播放列表驱动

    private static void RunPlaylist(string bdmv, string mpls, List<PiRange> ranges, List<Job> jobs,
                                    Action<string>? log, Action<int, string>? progress, CancellationToken token)
    {
        var byPid = jobs.Where(j => j.Pid != 0).GroupBy(j => j.Pid).ToDictionary(g => g.Key, g => g.First());
        var stats = new PesScanStats();
        bool warnedNoStn = false;

        for (int i = 0; i < ranges.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var r = ranges[i];
            var active = jobs.Where(j => r.Pids.Contains(j.Pid)).ToList();
            if (active.Count == 0 && !warnedNoStn && jobs.Any(j => !ranges.Any(x => x.Pids.Contains(j.Pid))))
            {
                warnedNoStn = true;
                log?.Invoke("⚠ 播放列表 STN 里没有要提取的 PID，退化为对每个 PI 的 clip 都扫描该 PID");
            }
            if (active.Count == 0) active = jobs.ToList();   // STN 查不到时退化（如只登记在 PMT 的流）

            var m2ts = Path.Combine(bdmv, "STREAM", r.Clip + ".m2ts");
            if (!File.Exists(m2ts))
            {
                foreach (var j in active)
                    j.Result.Warnings.Add($"clip 不存在，已跳过：{m2ts}");
                log?.Invoke($"⚠ PI#{r.Index + 1} 的 clip {r.Clip}.m2ts 不存在，已跳过");
                continue;
            }

            foreach (var j in active)
            {
                j.PiDone = false;
                j.ClipIn = r.ClipIn;
                j.ClipOut = r.ClipOut;
                j.MapOffset = r.TimelineStart - r.ClipIn;
                j.Sink.SetRange(r.TimelineStart, r.TimelineStart + r.Duration);
            }

            log?.Invoke($"PI#{r.Index + 1}  clip {r.Clip}  {TimeSpan.FromSeconds(r.Duration / 90000.0):hh\\:mm\\:ss\\.fff}  "
                        + $"[{string.Join(",", active.Select(j => PidText(j.Pid)))}]");
            int basePct = ranges.Count == 0 ? 0 : (int)(100.0 * i / ranges.Count);
            int span = ranges.Count == 0 ? 100 : (int)Math.Ceiling(100.0 / ranges.Count);
            ScanClip(m2ts, active.Select(j => j.Pid).ToHashSet(), active, useTimeline: true,
                     basePct, span, log, progress, token, stats);
        }

        foreach (var j in jobs) j.Result.Packets = stats.Records;
        foreach (var j in jobs) MergeWarnings(stats, j.Result);
    }

    // ================================================================ PES 扫描

    /// <summary>一次扫描要处理的一条轨道的状态。</summary>
    private sealed class Job
    {
        public ushort Pid;
        public ExtractKind Kind;
        public string OutPath = "";
        public Sink Sink = null!;
        public ExtractResult Result = new();
        public long ClipIn = -1;      // 当前 PI 的 clip 内起始 PTS（90kHz）
        public long ClipOut = -1;
        public long MapOffset;        // 映射到播放列表时间轴的偏移：mapped = raw + MapOffset
        public bool PiDone;
    }

    private static Job NewJob(ushort pid, ExtractKind kind, string outPath)
    {
        var job = new Job { Pid = pid, Kind = kind, OutPath = outPath, Result = new ExtractResult { OutputPath = outPath, KindText = KindName(kind) } };
        job.Sink = CreateSink(kind, outPath, job.Result);
        return job;
    }

    private static Sink CreateSink(ExtractKind kind, string outPath, ExtractResult result) => kind switch
    {
        ExtractKind.Subtitle => new SubtitleSink(outPath, result),
        ExtractKind.Lpcm => new LpcmSink(outPath, result),
        ExtractKind.DtsHd => new DtsHdSink(outPath, result),
        ExtractKind.TrueHd => new TrueHdSink(outPath, result),
        ExtractKind.Ac3 or ExtractKind.Eac3 or ExtractKind.VideoAvc or ExtractKind.VideoHevc
            => new RawSink(outPath, result, kind),
        _ => throw new InvalidDataException($"不支持的提取类型：{kind}"),
    };

    /// <summary>PES 包的扫描结果统计（多条轨道共享一次扫描时汇总到各自结果里）。</summary>
    private sealed class PesScanStats
    {
        public long Records;
        public long BadSync;
        public long PesProcessed;
        public long HeaderErrors;
        public long LengthMismatches;
        public readonly List<string> Warnings = new();

        public void Warn(string text)
        {
            if (Warnings.Count < 16) Warnings.Add(text);
        }
    }

    /// <summary>嗅探模式：只取目标 PID 第一个 PES 的载荷。</summary>
    private sealed class SniffState
    {
        public ushort Pid;
        public PayloadSniffer OnPayload = _ => false;
    }

    /// <summary>载荷嗅探回调；返回 false = 可以停止扫描。</summary>
    private delegate bool PayloadSniffer(ReadOnlySpan<byte> payload);

    /// <summary>PES 包（缓冲由扫描器持有，回调返回后可能被下一次读取覆盖，消费方必须立即写出/复制）。</summary>
    private readonly struct PesPacket
    {
        public readonly long Pts;       // -1 = 无
        public readonly long Dts;       // -1 = 无
        public readonly byte StreamId;
        public readonly int HeaderLen;
        public readonly byte SubPrefix; // PES 扩展首字节（0x0F / 0x01 / 0x00）
        public readonly byte SubId;     // PES 扩展子流号（0x72 / 0x76 / 0x71 / 0x00）
        public readonly byte[] Buffer;
        public readonly int PayloadStart;
        public readonly int PayloadLength;

        public PesPacket(long pts, long dts, byte streamId, int headerLen, byte subPrefix, byte subId,
                         byte[] buffer, int payloadStart, int payloadLength)
        {
            Pts = pts;
            Dts = dts;
            StreamId = streamId;
            HeaderLen = headerLen;
            SubPrefix = subPrefix;
            SubId = subId;
            Buffer = buffer;
            PayloadStart = payloadStart;
            PayloadLength = payloadLength;
        }

        public ReadOnlySpan<byte> Payload => new(Buffer, PayloadStart, PayloadLength);
    }

    private sealed class PesState
    {
        public readonly ByteBuf Buf = new();
        public bool Started;
    }

    /// <summary>可增长字节缓冲（避免 List&lt;byte&gt; 的逐字节开销）。</summary>
    private sealed class ByteBuf
    {
        public byte[] Data = new byte[1 << 16];
        public int Len;

        public void Clear() => Len = 0;

        public void Append(ReadOnlySpan<byte> src)
        {
            Ensure(Len + src.Length);
            src.CopyTo(Data.AsSpan(Len));
            Len += src.Length;
        }

        private void Ensure(int need)
        {
            if (need <= Data.Length) return;
            int n = Data.Length;
            while (n < need) n = n >= (1 << 30) ? need : n * 2;
            Array.Resize(ref Data, n);
        }
    }

    /// <summary>
    /// 扫描一条 m2ts，按 PID 重组 PES 并回调。jobs 为空时只做嗅探（<paramref name="sniff"/>）或统计。
    /// 进度：<paramref name="progress"/> 收到 (百分比, 文字)，百分比 = baseProgress + 已处理记录 / 总记录 × progressSpan。
    /// </summary>
    private static void ScanClip(string m2tsPath, HashSet<ushort> pids, List<Job> jobs, bool useTimeline,
                                 int baseProgress, int progressSpan, Action<string>? log,
                                 Action<int, string>? progress, CancellationToken token, PesScanStats stats,
                                 SniffState? sniff = null)
    {
        long fileLen = new FileInfo(m2tsPath).Length;
        long totalRecords = fileLen / RecordSize;
        var states = new Dictionary<ushort, PesState>();
        foreach (var pid in pids) states[pid] = new PesState();

        var buf = new byte[ChunkRecords * RecordSize];
        long recordIndex = 0;
        bool stop = false;
        long lastPct = -1;

        void FlushOne(ushort pid)
        {
            if (!states.TryGetValue(pid, out var st) || !st.Started) return;
            st.Started = false;
            var pes = ParsePes(st.Buf, stats);
            st.Buf.Clear();
            if (pes == null) return;

            var packet = pes.Value;
            stats.PesProcessed++;
            if (!stop) stop = Dispatch(pid, packet, jobs, stats, sniff);
        }

        try
        {
            using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                          1 << 20, FileOptions.SequentialScan);
            while (!stop)
            {
                token.ThrowIfCancellationRequested();
                int read = 0;
                while (read < buf.Length)
                {
                    int n = fs.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                int whole = read / RecordSize;
                for (int i = 0; i < whole && !stop; i++)
                {
                    int o = i * RecordSize;
                    if (buf[o + 4] != 0x47)
                    {
                        stats.BadSync++;
                        continue;
                    }
                    ushort pid = (ushort)(((buf[o + 5] & 0x1F) << 8) | buf[o + 6]);
                    if (!states.TryGetValue(pid, out var st)) continue;

                    bool pusi = (buf[o + 5] & 0x40) != 0;
                    int afc = (buf[o + 7] >> 4) & 0x03;
                    if ((afc & 0x01) == 0) continue;                 // 无负载（纯 adaptation）
                    int start = 8 + (afc == 0x03 ? 1 + buf[o + 8] : 0);   // 记录内：4 ATS + 4 TS 头 + 可选 AF
                    if (start >= RecordSize) continue;
                    int count = RecordSize - start;

                    if (pusi)
                    {
                        FlushOne(pid);
                        st.Started = true;
                    }
                    else if (!st.Started)
                    {
                        continue;                                     // 从半截 PES 中间开始（文件起点不干净），丢弃
                    }

                    st.Buf.Append(new ReadOnlySpan<byte>(buf, o + start, count));
                    if (st.Buf.Len > MaxPesBytes)
                    {
                        stats.Warn($"PID {PidText(pid)} 的 PES 缓冲超过 {MaxPesBytes >> 20} MB，疑似损坏，已丢弃");
                        st.Buf.Clear();
                        st.Started = false;
                    }
                }
                recordIndex += whole;
                stats.Records += whole;
                if (progress != null && totalRecords > 0)
                {
                    long pct = baseProgress + (long)(progressSpan * Math.Min(1.0, (double)recordIndex / totalRecords));
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        progress((int)Math.Clamp(pct, 0, 100), "提取中");
                    }
                }
                if (read < buf.Length) break;
            }
            if (!stop)
            {
                foreach (var pid in pids) FlushOne(pid);
            }
        }
        catch (IOException)
        {
            throw;
        }
    }

    /// <summary>把重组好的 PES 分给各条轨道的 Sink；返回 true = 所有轨道都已完成（可提前停止扫描）。</summary>
    private static bool Dispatch(ushort pid, PesPacket pes, List<Job> jobs, PesScanStats stats, SniffState? sniff)
    {
        if (sniff != null && sniff.Pid == pid)
        {
            if (pes.PayloadLength > 0)
            {
                bool keep = sniff.OnPayload(pes.Payload);
                if (!keep) return true;
            }
            return false;
        }
        if (jobs.Count == 0) return false;

        bool allDone = true;
        foreach (var job in jobs)
        {
            if (job.Pid != pid || job.PiDone) continue;
            if (pes.Pts >= 0)
            {
                if (job.ClipIn >= 0 && pes.Pts < job.ClipIn)
                {
                    allDone = false;
                    continue;
                }
                // 字幕按显示集整组处理：允许越过 out 点最多 1 秒，把跨边界的显示集补完；
                // 是否写进 SUP 由 sink 按映射后的 PCS PTS 判断。
                long outLimit = job.Kind == ExtractKind.Subtitle && job.ClipOut >= 0
                    ? job.ClipOut + 90000
                    : job.ClipOut;
                if (outLimit >= 0 && pes.Pts >= outLimit)
                {
                    job.PiDone = true;
                    continue;
                }
            }
            long mappedPts = pes.Pts < 0 ? -1 : pes.Pts + job.MapOffset;
            long mappedDts = pes.Dts < 0 ? -1 : pes.Dts + job.MapOffset;
            job.Sink.OnPes(pes, mappedPts, mappedDts);
            if (job.Sink.RangeExhausted) job.PiDone = true;
            if (!job.PiDone) allDone = false;
        }
        return allDone && jobs.All(j => j.PiDone);
    }

    /// <summary>校验 / 解析一个重组好的 PES；不合法返回 null（并累计统计）。</summary>
    private static PesPacket? ParsePes(ByteBuf buf, PesScanStats stats)
    {
        int len = buf.Len;
        if (len < 9)
        {
            stats.HeaderErrors++;
            return null;
        }
        var b = buf.Data;
        if (b[0] != 0x00 || b[1] != 0x00 || b[2] != 0x01)
        {
            stats.HeaderErrors++;
            stats.Warn("PES 缺起始码 00 00 01，已跳过");
            return null;
        }
        int declared = (b[4] << 8) | b[5];
        int hdrLen = b[8];
        int payloadStart = 9 + hdrLen;
        if (payloadStart > len)
        {
            stats.HeaderErrors++;
            stats.Warn($"PES header_data_length={hdrLen} 越界（PES 共 {len} 字节），已跳过");
            return null;
        }
        int payloadLen = len - payloadStart;
        if (declared > 0)
        {
            int expectPayload = declared - 3 - hdrLen;
            if (expectPayload != payloadLen)
                stats.LengthMismatches++;
            if (expectPayload >= 0 && expectPayload < payloadLen)
                payloadLen = expectPayload;     // 以 PES_packet_length 为准（尾部多出的不是本 PES 数据）
        }

        long pts = -1, dts = -1;
        byte flags2 = b[7];
        if ((flags2 & 0x80) != 0 && hdrLen >= 5 && len >= 14) pts = ReadTimestamp(b, 9);
        if ((flags2 & 0x40) != 0 && hdrLen >= 10 && len >= 19) dts = ReadTimestamp(b, 14);

        byte subPrefix = 0, subId = 0;
        if (hdrLen >= 8 && len >= 17 && b[15] == 0x81)
        {
            subPrefix = b[14];
            subId = b[16];
        }

        return new PesPacket(pts, dts, b[3], hdrLen, subPrefix, subId, b, payloadStart, payloadLen);
    }

    /// <summary>MPEG PTS/DTS 五字节解码（33 位）。</summary>
    private static long ReadTimestamp(byte[] b, int o) =>
        ((long)(b[o] & 0x0E) << 29)
        | ((long)b[o + 1] << 22)
        | ((long)(b[o + 2] & 0xFE) << 14)
        | ((long)b[o + 3] << 7)
        | ((long)(b[o + 4] & 0xFE) >> 1);

    // ================================================================ Sink 基类

    private abstract class Sink
    {
        protected readonly string OutPath;
        protected readonly ExtractResult Result;
        protected long RangeStart = -1;
        protected long RangeEnd = -1;

        protected Sink(string outPath, ExtractResult result)
        {
            OutPath = outPath;
            Result = result;
        }

        /// <summary>当前 PI 的映射后时间区间 [start, end)（-1 = 不限）。</summary>
        public virtual void SetRange(long start, long end)
        {
            RangeStart = start;
            RangeEnd = end;
            RangeExhausted = false;
        }

        /// <summary>当前区间已经处理完（调用方据此把该轨道当前 PI 标记为完成）。</summary>
        public bool RangeExhausted { get; protected set; }

        public abstract void OnPes(in PesPacket pes, long pts, long dts);

        /// <summary>收尾：关闭文件、补写长度字段等。</summary>
        public abstract void Finish();

        /// <summary>写完后回读自检（用项目里的解析器），结果写进 <see cref="Result"/>。</summary>
        public abstract void Verify();

        protected bool BeforeStart(long pts) => RangeStart >= 0 && pts >= 0 && pts < RangeStart;

        protected bool AtOrAfterEnd(long pts) => RangeEnd >= 0 && pts >= 0 && pts >= RangeEnd;

        /// <summary>统一记录首末 PTS（-1 表示未知）。</summary>
        protected void NotePts(long pts)
        {
            if (pts < 0) return;
            if (Result.FirstPts < 0 || pts < Result.FirstPts) Result.FirstPts = pts;
            if (pts > Result.LastPts) Result.LastPts = pts;
        }

        protected void AddWarningOnce(ref bool flag, string text)
        {
            if (flag) return;
            flag = true;
            Result.Warnings.Add(text);
        }
    }

    /// <summary>裸载荷串接（AC-3 / E-AC-3 / 视频 ES）。</summary>
    private class RawSink : Sink
    {
        protected readonly FileStream Fs;
        protected readonly ExtractKind Kind;

        public RawSink(string outPath, ExtractResult result, ExtractKind kind) : base(outPath, result)
        {
            Kind = kind;
            Fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        }

        public override void OnPes(in PesPacket pes, long pts, long dts)
        {
            Result.PesCount++;
            NotePts(pts);
            if (pes.PayloadLength <= 0) return;
            Fs.Write(pes.Buffer, pes.PayloadStart, pes.PayloadLength);
            Result.PayloadBytes += pes.PayloadLength;
        }

        public override void Finish()
        {
            Fs.Flush();
            Fs.Dispose();
        }

        public override void Verify()
        {
            switch (Kind)
            {
                case ExtractKind.Ac3:
                {
                    var a = Ac3File.LoadStreaming(OutPath);
                    Result.Units = a.Frames.Count;
                    Result.DurationSeconds = a.DurationSeconds;
                    Result.VerifyText = $"AC-3 回读 {a.Frames.Count:N0} 帧 / {a.SampleRate}Hz / {a.Channels}ch / "
                                        + $"{TimeSpan.FromSeconds(a.DurationSeconds):hh\\:mm\\:ss\\.fff} ✓";
                    break;
                }
                case ExtractKind.Eac3:
                {
                    if (new FileInfo(OutPath).Length <= 256L << 20)
                    {
                        var e = Eac3File.Load(OutPath);
                        Result.Units = e.Frames.Count;
                        Result.DurationSeconds = e.DurationSeconds;
                        Result.VerifyText = $"E-AC-3 回读 {e.Frames.Count:N0} 帧 / {e.SampleRate}Hz / {e.Channels}ch / "
                                            + $"{TimeSpan.FromSeconds(e.DurationSeconds):hh\\:mm\\:ss\\.fff} ✓";
                    }
                    else
                    {
                        Result.DurationSeconds = Result.LastPts > Result.FirstPts
                            ? (Result.LastPts - Result.FirstPts) / 90000.0 : 0;
                        Result.VerifyText = $"文件 {new FileInfo(OutPath).Length:N0} 字节（>256MB，跳过整文件回读，ffprobe 可独立校验）";
                    }
                    break;
                }
                case ExtractKind.VideoAvc:
                case ExtractKind.VideoHevc:
                {
                    Result.DurationSeconds = Result.LastPts > Result.FirstPts
                        ? (Result.LastPts - Result.FirstPts) / 90000.0 : 0;
                    Result.VerifyText = $"Annex-B 裸 ES：{Result.PayloadBytes:N0} 字节（视频 PTS 跨度 "
                                        + $"{Result.DurationSeconds:F3}s；帧数请用 ffprobe / EpScan 统计）";
                    break;
                }
            }
        }
    }

    /// <summary>TrueHD：剔除同一 PID 的 AC-3 伴轨子流（0F 81 76），其余 PES 载荷（一个 AU）直接串接。</summary>
    private sealed class TrueHdSink : RawSink
    {
        public TrueHdSink(string outPath, ExtractResult result) : base(outPath, result, ExtractKind.TrueHd) { }

        public override void OnPes(in PesPacket pes, long pts, long dts)
        {
            // TrueHD 轨在零售盘上常把 AC-3 兼容伴轨交织进同一个 PID：
            // 同一个 PES 头扩展里 0F 81 72 = TrueHD，0F 81 76 = AC-3，提取 .thd 时只保留前者。
            if (pes.SubId == TrueHdAc3Companion)
            {
                Result.PesCount++;
                return;
            }
            base.OnPes(pes, pts, dts);
        }

        public override void Verify()
        {
            var h = TrueHdFile.Load(OutPath);
            Result.Units = h.Frames.Count;
            Result.DurationSeconds = h.DurationSeconds;
            var crc = h.MajorSyncChecksumFailed == 0
                ? $"major sync CRC 全部通过（{h.MajorSyncChecked:N0}/{h.MajorSyncFrames:N0}）"
                : $"major sync CRC 失败 {h.MajorSyncChecksumFailed:N0} 个";
            var param = h.ParametersConsistent ? "参数一致" : $"参数不一致（{h.ParamSignatureCount} 组，首个在偏移 {h.FirstDivergenceOffset:N0}）";
            Result.VerifyText = $"TrueHD 回读 {h.Frames.Count:N0} 帧 / {h.SampleRate}Hz / {h.Channels}ch / {h.BitDepth}bit / "
                                + $"{TimeSpan.FromSeconds(h.DurationSeconds):hh\\:mm\\:ss\\.fff}；{crc}；{param}";
            if (!h.ParametersConsistent)
                Result.Warnings.Add("TrueHD 参数在全片内发生变化（采样率/声道/位深/每 AU 样本数），部分播放器可能无法连续解码");
            if (h.MajorSyncChecksumFailed > 0)
                Result.Warnings.Add($"TrueHD 有 {h.MajorSyncChecksumFailed:N0} 个 major sync 的 16-bit checksum 校验失败（源流可能损坏）");
            foreach (var w in h.Warnings.Take(6)) Result.Warnings.Add("TrueHD：" + w);
        }
    }

    /// <summary>
    /// DTS / DTS-HD：PES 载荷（核心帧 / EXSS 扩展帧）串接成 STRMDATA，
    /// 容器 = DTSHDHDR（140 字节：8 ID + 8 长度 + 124 负载）+ STRMDATA + NAVI-TBL。
    /// 与 <see cref="DtsFile"/> 的容器解析口径反向对齐：DTSHDHDR 块 124 字节负载 → STRMDATA 起点 156。
    /// </summary>
    private sealed class DtsHdSink : Sink
    {
        private const int DtsHdHdrPayload = 124;         // 整个 chunk = 8 + 8 + 124 = 140 字节（DTS 工具常见形态）
        private const int DtsHdHdrChunk = 16 + DtsHdHdrPayload;
        private const int NaviPayload = 4;               // Num_Entries=0（uint16）+ Entry_Byte_Size=0 + reserved

        private readonly FileStream _fs;
        private long _streamLenPos = -1;
        private long _streamBytes;
        private bool _sawExtension;

        public DtsHdSink(string outPath, ExtractResult result) : base(outPath, result)
        {
            _fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            WriteHeader();
        }

        private void WriteHeader()
        {
            // DTSHDHDR：ID + 大端长度 + 124 字节负载（Hdr_Version=1，其余保留 0 —— ffmpeg/dtshd 与
            // 本项目的 DtsFile 都只按块链找 STRMDATA，不解析这些可选字段）
            var hdr = new byte[DtsHdHdrChunk];
            Encoding.ASCII.GetBytes("DTSHDHDR").CopyTo(hdr, 0);
            WriteBe64(hdr, 8, DtsHdHdrPayload);
            hdr[16] = 0x00; hdr[17] = 0x00; hdr[18] = 0x00; hdr[19] = 0x01;   // Hdr_Version = 1
            _fs.Write(hdr, 0, hdr.Length);

            // STRMDATA 头：长度先占位，收尾时回填（DtsFile / ffmpeg 都按这个长度限定裸流范围）
            var strm = new byte[16];
            Encoding.ASCII.GetBytes("STRMDATA").CopyTo(strm, 0);
            _streamLenPos = _fs.Position + 8;
            _fs.Write(strm, 0, strm.Length);
        }

        public override void OnPes(in PesPacket pes, long pts, long dts)
        {
            Result.PesCount++;
            NotePts(pts);
            if (pes.PayloadLength <= 0) return;
            _fs.Write(pes.Buffer, pes.PayloadStart, pes.PayloadLength);
            _streamBytes += pes.PayloadLength;
            Result.PayloadBytes += pes.PayloadLength;
            if (pes.SubId == DtsHdExtension) _sawExtension = true;
        }

        public override void Finish()
        {
            long end = _fs.Position;
            _fs.Position = _streamLenPos;
            var len = new byte[8];
            WriteBe64(len, 0, (ulong)_streamBytes);
            _fs.Write(len, 0, 8);

            // NAVI-TBL：0 个导航项（VBR 寻址表；本项目解析器/ffmpeg 都只跳过它）
            _fs.Position = end;
            var navi = new byte[16 + NaviPayload];
            Encoding.ASCII.GetBytes("NAVI-TBL").CopyTo(navi, 0);
            WriteBe64(navi, 8, NaviPayload);
            // Num_Entries_In_Navi_Tbl (2B) = 0 + Navi_Tbl_Entry_Byte_Size (1B) = 0 + reserved (1B) = 0
            _fs.Write(navi, 0, navi.Length);
            _fs.Flush();
            _fs.Dispose();
        }

        public override void Verify()
        {
            var d = DtsFile.Load(OutPath);
            Result.Units = d.AuCount;
            Result.DurationSeconds = d.DurationSeconds;
            var hd = d.IsDtsHd ? (d.HasXll ? "DTS-HD MA" : "DTS-HD HRA") : "DTS 核心";
            Result.VerifyText = $"{hd} 回读 AU {d.AuCount:N0}（核心帧 {d.CoreFrames:N0} / 扩展帧 {d.ExtensionFrames:N0}）"
                                + $" / {d.SampleRate}Hz / {d.Channels}ch / {d.BitDepth}bit / "
                                + $"{TimeSpan.FromSeconds(d.DurationSeconds):hh\\:mm\\:ss\\.fff}；"
                                + $"容器 {(d.Container.Length > 0 ? d.Container : "裸流")}，STRMDATA {d.DeclaredStreamLength:N0} 字节";
            if (d.Container != "DTSHDHDR")
                Result.Warnings.Add("回读没有识别出 DTSHDHDR 容器头（提取结果可能被其它工具当裸流处理）");
            if (d.DeclaredStreamLength > 0 && d.DeclaredStreamLength != d.StreamBytes)
                Result.Warnings.Add($"STRMDATA 声明 {d.DeclaredStreamLength:N0} 字节，实际解析出 {d.StreamBytes:N0} 字节"
                                    + "（PES 边界与 AU 不对齐或尾部被截断）");
            if (d.IsDtsHd && !_sawExtension)
                Result.Warnings.Add("回读识别为 DTS-HD，但 PES 头里没有看到扩展子流标记 0x72（可能是普通 DTS 核心流）");
        }

        private static void WriteBe64(byte[] b, int o, ulong v)
        {
            for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * (7 - i)));
        }
    }

    /// <summary>
    /// LPCM：每个 PES = 一个 5ms 帧（4 字节帧头 + 大端样本）。
    /// 提取时把 BD 声道顺序还原成 WAV 顺序、样本大端转小端、丢弃奇数声道的补零声道，写标准 WAV。
    /// </summary>
    private sealed class LpcmSink : Sink
    {
        private FileStream? _fs;
        private int _channels, _sampleRate, _bitDepth, _bytesPerSample, _paddedChannels, _samplesPerFrame;
        private int[] _wavChannelOfBd = Array.Empty<int>();   // BD 通道位置 → WAV 通道号（-1 = 补零声道，丢弃）
        private byte[] _frameBuf = Array.Empty<byte>();
        private long _frames;
        private bool _headerWritten;
        private bool _badHeaderWarned;
        private bool _shortFrameWarned;
        private long _dataBytes;
        private bool _isExtensible;

        public LpcmSink(string outPath, ExtractResult result) : base(outPath, result) { }

        public override void OnPes(in PesPacket pes, long pts, long dts)
        {
            Result.PesCount++;
            NotePts(pts);
            var p = pes.Payload;
            if (p.Length < 4)
            {
                AddWarningOnce(ref _badHeaderWarned, "LPCM PES 载荷不足 4 字节帧头，已跳过");
                return;
            }

            int declared = (p[0] << 8) | p[1];
            int chCode = p[2] >> 4;
            int srCode = p[2] & 0x0F;
            int bitsCode = p[3] >> 6;
            if (!_headerWritten)
            {
                InitFormat(chCode, srCode, bitsCode);
                WriteHeader();
            }

            int want = _samplesPerFrame * _paddedChannels * _bytesPerSample;
            int avail = Math.Min(declared, p.Length - 4);
            if (avail < want)
            {
                AddWarningOnce(ref _shortFrameWarned,
                    $"LPCM 帧载荷 {avail} 字节 < 期望 {want} 字节（5ms × {_paddedChannels} 声道 × {_bytesPerSample} 字节），不足部分按静音补齐");
            }

            if (_frameBuf.Length != want) _frameBuf = new byte[want];
            Array.Clear(_frameBuf);
            var src = p[4..];
            int bps = _bytesPerSample;
            for (int s = 0; s < _samplesPerFrame; s++)
            {
                for (int bdPos = 0; bdPos < _paddedChannels; bdPos++)
                {
                    int wavCh = _wavChannelOfBd[bdPos];
                    if (wavCh < 0) continue;
                    int srcPos = (s * _paddedChannels + bdPos) * bps;
                    if (srcPos + bps > avail) continue;
                    int dstPos = (s * _channels + wavCh) * bps;
                    // 大端 → 小端（20bit 也按 3 字节容器整段翻转，与 LpcmFile.ReadFrame 的口径对称）
                    for (int k = 0; k < bps; k++) _frameBuf[dstPos + k] = src[srcPos + bps - 1 - k];
                }
            }
            _fs!.Write(_frameBuf, 0, want);
            _dataBytes += want;
            _frames++;
            Result.PayloadBytes += want;
        }

        private void InitFormat(int chCode, int srCode, int bitsCode)
        {
            var (channels, lfe) = LpcmChannels(chCode);
            if (channels <= 0)
                throw new InvalidDataException($"不支持的 LPCM channel_assignment={chCode}（1/3/4..11 之外的保留值）");
            int rate = srCode switch { 1 => 48000, 4 => 96000, 5 => 192000, _ => 0 };
            if (rate == 0)
                throw new InvalidDataException($"不支持的 LPCM 采样率代码 {srCode}（Blu-ray 只有 48/96/192 kHz）");
            int bits = bitsCode * 4 + 12;
            if (bits is not (16 or 20 or 24))
                throw new InvalidDataException($"不支持的 LPCM 位深代码 {bitsCode}（解析出 {bits}bit）");

            _channels = channels;
            _sampleRate = rate;
            _bitDepth = bits;
            _bytesPerSample = bits == 16 ? 2 : 3;
            _paddedChannels = channels + (channels & 1);
            _samplesPerFrame = rate / 200;                   // 5 ms
            _wavChannelOfBd = BuildWavChannelMap(channels, lfe);
            _isExtensible = channels > 2 || bits == 20;
        }

        /// <summary>WAV 头（PCM 或 WAVE_FORMAT_EXTENSIBLE）。先占位，收尾时回填 RIFF / data 长度。</summary>
        private void WriteHeader()
        {
            _fs = new FileStream(OutPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            int containerBits = _bitDepth == 20 ? 24 : _bitDepth;
            int blockAlign = _channels * _bytesPerSample;
            int avgBytes = _sampleRate * blockAlign;
            var ms = new MemoryStream(_isExtensible ? 68 : 44);
            using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(0);                                  // RIFF size（收尾回填）
                w.Write(Encoding.ASCII.GetBytes("WAVE"));
                w.Write(Encoding.ASCII.GetBytes("fmt "));
                w.Write(_isExtensible ? 40 : 16);
                w.Write((ushort)(_isExtensible ? 0xFFFE : 0x0001));
                w.Write((ushort)_channels);
                w.Write(_sampleRate);
                w.Write(avgBytes);
                w.Write((ushort)blockAlign);
                w.Write((ushort)containerBits);
                if (_isExtensible)
                {
                    w.Write((ushort)22);                     // cbSize
                    w.Write((ushort)_bitDepth);              // wValidBitsPerSample
                    w.Write(ChannelMask(_channels, _bitDepth));   // dwChannelMask
                    w.Write(new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
                                         0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });   // PCM 子格式 GUID
                }
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(0);                                  // data size（收尾回填）
            }
            var bytes = ms.ToArray();
            _fs.Write(bytes, 0, bytes.Length);
            _headerWritten = true;
        }

        public override void Finish()
        {
            if (_fs == null)
            {
                // 一个 LPCM 帧都没收到：写一个空文件（让调用方看到 0 字节并给出警告）
                File.WriteAllBytes(OutPath, Array.Empty<byte>());
                return;
            }
            long fileLen = _fs.Position;
            if ((_dataBytes & 1) != 0) { _fs.WriteByte(0); fileLen++; }   // WAV 规范：data 块奇数长度要补 1 字节
            uint riffSize = (uint)(fileLen - 8);
            uint dataSize = (uint)_dataBytes;
            _fs.Position = 4;
            var tmp = new byte[4];
            WriteLe32(tmp, 0, riffSize);
            _fs.Write(tmp, 0, 4);
            _fs.Position = _isExtensible ? 64 : 40;           // data 长度字段位置
            WriteLe32(tmp, 0, dataSize);
            _fs.Write(tmp, 0, 4);
            _fs.Flush();
            _fs.Dispose();
            _fs = null;
        }

        public override void Verify()
        {
            if (_frames == 0)
            {
                Result.Warnings.Add("没有提取到任何 LPCM 帧（输出为空）");
                Result.VerifyText = "LPCM 回读：0 帧";
                return;
            }
            var lp = LpcmFile.Load(OutPath);                   // 复用注入侧的 WAV 解析器做自检
            Result.Units = lp.FrameCount;
            Result.DurationSeconds = lp.FrameCount * 5.0 / 1000.0;
            long expectBytes = _frames * _samplesPerFrame * _channels * _bytesPerSample;
            Result.VerifyText = $"WAV 回读 {lp.SampleRate}Hz / {lp.Channels}ch / {lp.BitDepth}bit / "
                                + $"{lp.FrameCount:N0} 帧（{TimeSpan.FromSeconds(Result.DurationSeconds):hh\\:mm\\:ss\\.fff}）/ "
                                + $"data {lp.DataBytes:N0} 字节";
            if (lp.Channels != _channels || lp.SampleRate != _sampleRate || lp.BitDepth != _bitDepth)
                Result.Warnings.Add($"WAV 头与盘上 LPCM 参数不一致：回读 {lp.SampleRate}Hz/{lp.Channels}ch/{lp.BitDepth}bit，"
                                    + $"盘上 {_sampleRate}Hz/{_channels}ch/{_bitDepth}bit");
            if (lp.DataBytes != expectBytes)
                Result.Warnings.Add($"WAV data 字节 {lp.DataBytes:N0} ≠ 期望 {expectBytes:N0}（帧数或声道数对不上）");
        }

        private static void WriteLe32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v;
            b[o + 1] = (byte)(v >> 8);
            b[o + 2] = (byte)(v >> 16);
            b[o + 3] = (byte)(v >> 24);
        }

        /// <summary>WAV 声道掩码（信息性字段；按常见布局给，奇数声道/无 LFE 的少见布局取近似值）。</summary>
        private static uint ChannelMask(int channels, int bits)
        {
            _ = bits;
            return channels switch
            {
                1 => 0x4,          // FC
                2 => 0x3,          // FL FR
                3 => 0x7,          // FL FR FC
                4 => 0x33,         // FL FR BL BR
                5 => 0x37,         // FL FR FC BL BR
                6 => 0x3F,         // FL FR FC LFE BL BR
                7 => 0x13F,        // FL FR FC LFE BL BR SL
                8 => 0x63F,        // FL FR FC LFE BL BR SL SR
                _ => 0,
            };
        }
    }

    /// <summary>PGS 字幕 → SUP：按显示集整组（PCS…END）写入，PTS/DTS 取各段 PES 的时间戳。</summary>
    private sealed class SubtitleSink : Sink
    {
        private readonly FileStream _fs;
        private readonly List<byte> _pending = new();
        private long _pendingPts = -1, _pendingDts = -1;
        private bool _pendingHasTs;
        private readonly List<(byte[] Seg, long Pts, long Dts)> _set = new();
        private bool _setOpen;
        private bool _skipSet;
        private bool _orphanWarned;
        private bool _badPtsWarned;
        private long _sets;

        public SubtitleSink(string outPath, ExtractResult result) : base(outPath, result)
        {
            _fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        }

        public override void SetRange(long start, long end)
        {
            base.SetRange(start, end);
            FlushSet();
            _pending.Clear();
            _pendingHasTs = false;
        }

        public override void OnPes(in PesPacket pes, long pts, long dts)
        {
            Result.PesCount++;
            if (RangeExhausted || pes.PayloadLength <= 0) return;

            if (!_pendingHasTs)
            {
                _pendingPts = pts;
                _pendingDts = dts;
                _pendingHasTs = true;
            }
            for (int i = 0; i < pes.PayloadLength; i++) _pending.Add(pes.Buffer[pes.PayloadStart + i]);
            ParsePending();
        }

        private void ParsePending()
        {
            int off = 0;
            long curPts = _pendingPts, curDts = _pendingDts;
            while (_pending.Count - off >= 3)
            {
                byte type = _pending[off];
                int size = (_pending[off + 1] << 8) | _pending[off + 2];
                if (_pending.Count - off < 3 + size) break;      // 段还没收全，等下一个 PES
                var seg = new byte[3 + size];
                _pending.CopyTo(off, seg, 0, seg.Length);
                off += seg.Length;
                HandleSegment(type, seg, curPts, curDts);
            }
            if (off > 0)
            {
                _pending.RemoveRange(0, off);
                if (_pending.Count == 0) _pendingHasTs = false;
            }
        }

        private void HandleSegment(byte type, byte[] seg, long pts, long dts)
        {
            if (type == PgsReader.TypePcs)
            {
                if (_setOpen) FlushSet();                        // 容错：缺 END 的显示集按已收到的段收尾
                bool beyond = AtOrAfterEnd(pts);
                _set.Clear();
                _setOpen = true;
                _skipSet = beyond || BeforeStart(pts);
                if (beyond) RangeExhausted = true;               // 之后的显示集都在区间外
                _set.Add((seg, pts, dts));
                return;
            }
            if (type == PgsReader.TypeEnd)
            {
                if (!_setOpen)
                {
                    if (!_orphanWarned)
                    {
                        _orphanWarned = true;
                        Result.Warnings.Add("发现没有 PCS 的孤立 END 段，已忽略");
                    }
                    return;
                }
                _set.Add((seg, pts, dts));
                FlushSet();
                return;
            }
            if (type is PgsReader.TypePds or PgsReader.TypeOds or PgsReader.TypeWds)
            {
                if (!_setOpen)
                {
                    if (!_orphanWarned)
                    {
                        _orphanWarned = true;
                        Result.Warnings.Add($"发现 PCS 之前的段（类型 0x{type:X2}），已忽略");
                    }
                    return;
                }
                _set.Add((seg, pts, dts));
                return;
            }
            // 未知段类型：按容错原则带着走（播放器/其它工具也常见未知段）
            if (_setOpen) _set.Add((seg, pts, dts));
        }

        /// <summary>把当前显示集整组写出；早于区间起点的整组丢弃。</summary>
        private void FlushSet()
        {
            if (!_setOpen)
            {
                _set.Clear();
                return;
            }
            _setOpen = false;
            if (_skipSet || _set.Count == 0)
            {
                _set.Clear();
                return;
            }

            long setPts = -1;
            foreach (var (seg, pts, dts) in _set)
            {
                if (seg.Length < 3) continue;
                int size = seg.Length - 3;
                byte type = seg[0];
                long p = pts < 0 ? 0 : pts;
                long d = dts < 0 || dts <= 0 ? 0 : dts;
                if (pts < 0 && !_badPtsWarned)
                {
                    _badPtsWarned = true;
                    Result.Warnings.Add("PGS 显示集没有 PES PTS，SUP 里按 0 写入（时间轴不可信）");
                }
                var head = new byte[13];
                head[0] = 0x50; head[1] = 0x47;
                head[2] = (byte)(p >> 24); head[3] = (byte)(p >> 16); head[4] = (byte)(p >> 8); head[5] = (byte)p;
                head[6] = (byte)(d >> 24); head[7] = (byte)(d >> 16); head[8] = (byte)(d >> 8); head[9] = (byte)d;
                head[10] = type;
                head[11] = (byte)(size >> 8);
                head[12] = (byte)size;
                _fs.Write(head, 0, head.Length);
                _fs.Write(seg, 3, size);
                Result.PayloadBytes += head.Length + size;
                if (setPts < 0) setPts = p;
                NotePts(p);
            }
            _sets++;
            Result.Units = _sets;
            _set.Clear();
        }

        public override void Finish()
        {
            FlushSet();
            if (_pending.Count > 0)
            {
                Result.Warnings.Add($"末尾有 {_pending.Count} 字节不完整的 PGS 段，已忽略");
                _pending.Clear();
            }
            _fs.Flush();
            _fs.Dispose();
            if (_sets == 0) Result.Warnings.Add("没有提取到任何 PGS 显示集（PID/时间段可能不对，或该轨不是 PGS）");
        }

        public override void Verify()
        {
            var doc = PgsReader.ReadDisplaySets(OutPath, out var warnings);
            var sup = SupFile.Load(OutPath);
            Result.Units = doc.Count;
            Result.DurationSeconds = sup.DurationSeconds;
            Result.VerifyText = $"PGS 回读 {doc.Count:N0} 个显示集 / {sup.SegmentCount:N0} 段 / "
                                + $"{sup.ResolutionText} / {sup.FrameRateText} fps / "
                                + $"{TimeSpan.FromSeconds(sup.DurationSeconds):hh\\:mm\\:ss\\.fff}";
            if (!sup.Valid) Result.Warnings.Add("SupFile 回读判为无效：" + string.Join("；", sup.Warnings.Take(4)));
            foreach (var w in warnings.Take(6)) Result.Warnings.Add("PGS 回读：" + w);
            if (warnings.Count > 6) Result.Warnings.Add($"PGS 回读另有 {warnings.Count - 6} 条警告未列出");
            if (doc.Count != _sets)
                Result.Warnings.Add($"PGS 回读显示集数 {doc.Count:N0} ≠ 写入数 {_sets:N0}（SUP 结构可能有问题）");
        }
    }

    // ================================================================ 收尾 / 汇总 / 回读

    /// <summary>Finish + Verify + 常规警告汇总。</summary>
    private static void FinishJob(Job job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        job.Sink.Finish();
        try
        {
            job.Sink.Verify();
        }
        catch (Exception ex)
        {
            job.Result.Warnings.Add("回读自检失败：" + ex.Message);
        }
        var r = job.Result;
        if (r.PayloadBytes == 0)
            r.Warnings.Add("输出为空（没有写到任何载荷）");
        if (r.DurationSeconds <= 0 && IsAudio(job.Kind) && r.PayloadBytes > 0)
            r.Warnings.Add("回读得到的时长为 0（输出可能不完整）");
    }

    private static void MergeStats(PesScanStats stats, ExtractResult result)
    {
        result.Packets = Math.Max(result.Packets, stats.Records);
        if (stats.BadSync > 0)
            result.Warnings.Add($"有 {stats.BadSync:N0} 条记录的 TS 同步字节不是 0x47（源文件可能损坏；已跳过）");
        if (stats.HeaderErrors > 0)
            result.Warnings.Add($"有 {stats.HeaderErrors:N0} 个 PES 头非法/不完整（已跳过）");
        if (stats.LengthMismatches > 0)
            result.Warnings.Add($"有 {stats.LengthMismatches:N0} 个 PES 的 PES_packet_length 与实际载荷不一致（按声明长度截断）");
        foreach (var w in stats.Warnings) result.Warnings.Add(w);
    }

    private static void MergeWarnings(PesScanStats stats, ExtractResult result)
    {
        result.Packets = Math.Max(result.Packets, stats.Records);
        foreach (var w in stats.Warnings) result.Warnings.Add(w);
    }

    // ================================================================ 路径 / 小工具

    /// <summary>输出文件所在目录不存在时创建；输出不能是目录。</summary>
    private static void PrepareOutput(string outPath)
    {
        var full = Path.GetFullPath(outPath);
        if (Directory.Exists(full)) throw new InvalidDataException($"输出路径是目录：{full}");
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    /// <summary>输出绝不能等于源 m2ts（否则会把源盘文件截断）。</summary>
    private static void EnsureNotSourceFile(string outPath, string sourcePath)
    {
        var o = Path.GetFullPath(outPath);
        var s = Path.GetFullPath(sourcePath);
        if (string.Equals(o, s, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"输出不能覆盖源文件：{sourcePath}");
    }

    /// <summary>输出不能放进源 BDMV 目录（避免把提取产物混进源盘 / 覆盖源文件）。</summary>
    private static void EnsureNotInsideBdmv(string outPath, string bdmv)
    {
        var o = Path.GetFullPath(outPath);
        var root = Path.GetFullPath(bdmv).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        if (o.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                             root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"输出不能放在源 BDMV 目录内（{bdmv}）——请换一个输出位置，避免污染源盘");
    }

    private static string ResolveMpls(string bdmv, string mplsNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(mplsNameOrPath))
            throw new InvalidDataException("播放列表名为空");
        if (File.Exists(mplsNameOrPath)) return Path.GetFullPath(mplsNameOrPath);
        var name = Path.GetFileName(mplsNameOrPath.Trim());
        if (!name.EndsWith(".mpls", StringComparison.OrdinalIgnoreCase)) name += ".mpls";
        var p = Path.Combine(bdmv, "PLAYLIST", name);
        if (!File.Exists(p)) throw new InvalidDataException($"播放列表不存在：{p}");
        return p;
    }

    /// <summary>解析 hex PID（可带 0x）；失败返回 false。</summary>
    public static bool TryParsePid(string? text, out ushort pid)
    {
        pid = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return ushort.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pid);
    }

    // ================================================================ PMT 搜索（DetectKind 用）

    /// <summary>在文件开头最多 maxRecords 条记录里找第一个完整 PMT section（支持跨包 / 与其它流交织）。</summary>
    private static PmtSection? FindFirstPmt(string m2tsPath, long maxRecords)
    {
        var collectors = new Dictionary<ushort, PmtCollector>();
        var chunk = new byte[ChunkRecords * RecordSize];
        long recordIndex = 0;
        try
        {
            using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                          1 << 20, FileOptions.SequentialScan);
            while (recordIndex < maxRecords)
            {
                int read = 0;
                while (read < chunk.Length)
                {
                    int n = fs.Read(chunk, read, chunk.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                int whole = read / RecordSize;
                for (int i = 0; i < whole; i++)
                {
                    int o = i * RecordSize;
                    if (chunk[o + 4] != 0x47) continue;
                    ushort pid = (ushort)(((chunk[o + 5] & 0x1F) << 8) | chunk[o + 6]);
                    bool pusi = (chunk[o + 5] & 0x40) != 0;
                    int afc = (chunk[o + 7] >> 4) & 0x03;
                    if ((afc & 0x01) == 0) continue;
                    int start = 8 + (afc == 0x03 ? 1 + chunk[o + 8] : 0);
                    if (start >= RecordSize) continue;
                    int count = RecordSize - start;

                    var payload = new ReadOnlySpan<byte>(chunk, o + start, count);
                    if (pusi)
                    {
                        collectors.Remove(pid);
                        if (payload.Length < 1) continue;
                        int ptr = payload[0];
                        if (1 + ptr + 3 > payload.Length) continue;
                        int secStart = 1 + ptr;
                        if (payload[secStart] != 0x02) continue;   // 只要 PMT
                        int secLen = ((payload[secStart + 1] & 0x0F) << 8) | payload[secStart + 2];
                        int total = 3 + secLen;
                        if (total < 12 || total > 4096) continue;
                        var c = new PmtCollector { Buf = new byte[total], Total = total, Have = 0, Pid = pid };
                        int take = Math.Min(total, payload.Length - secStart);
                        payload.Slice(secStart, take).CopyTo(c.Buf);
                        c.Have = take;
                        if (c.Have >= c.Total)
                        {
                            if (PmtSection.TryParse(c.Buf, out var pmt, out _) && pmt != null && pmt.CrcOk) return pmt;
                        }
                        else
                        {
                            collectors[pid] = c;
                        }
                    }
                    else if (collectors.TryGetValue(pid, out var c2))
                    {
                        int take = Math.Min(c2.Total - c2.Have, payload.Length);
                        payload.Slice(0, take).CopyTo(c2.Buf.AsSpan(c2.Have));
                        c2.Have += take;
                        if (c2.Have >= c2.Total)
                        {
                            collectors.Remove(pid);
                            if (PmtSection.TryParse(c2.Buf, out var pmt, out _) && pmt != null && pmt.CrcOk) return pmt;
                        }
                    }
                }
                recordIndex += whole;
                if (read < chunk.Length) break;
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private sealed class PmtCollector
    {
        public ushort Pid;
        public byte[] Buf = Array.Empty<byte>();
        public int Total;
        public int Have;
    }

    // ================================================================ LPCM 声道表（与 LpcmFile 的写入口径对称）

    /// <summary>channel_assignment → (声道数, 是否含 LFE)。</summary>
    private static (int Channels, bool Lfe) LpcmChannels(int chCode) => chCode switch
    {
        1 => (1, false),
        3 => (2, false),
        4 => (3, false),
        5 => (3, true),
        6 => (4, true),
        7 => (4, false),
        8 => (5, false),
        9 => (6, false),
        10 => (7, false),
        11 => (8, false),
        _ => (0, false),
    };

    /// <summary>BD 通道位置 → WAV 通道号（与 LpcmFile.ChannelOrder 的 WAV→BD 重排互逆）。</summary>
    private static int[] BuildWavChannelMap(int channels, bool lfe)
    {
        _ = lfe;
        int[] order = channels switch
        {
            6 => new[] { 0, 1, 2, 4, 5, 3 },        // WAV: FL FR FC LFE BL BR → BD: FL FR FC BL BR LFE
            7 => new[] { 0, 1, 2, 5, 3, 4, 6 },
            8 => new[] { 0, 1, 2, 6, 4, 5, 7, 3 },
            _ => Enumerable.Range(0, channels).ToArray(),
        };
        int padded = channels + (channels & 1);
        var map = new int[padded];
        Array.Fill(map, -1);
        for (int bdPos = 0; bdPos < order.Length && bdPos < padded; bdPos++) map[bdPos] = order[bdPos];
        return map;
    }
}
