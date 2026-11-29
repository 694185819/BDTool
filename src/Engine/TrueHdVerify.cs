using System.IO;
using System.Text;
using System.Text.Json;

namespace BDTool.Engine;

/// <summary>--thdverify / 注入后自动校验的结果（PES 结构、AU 逐字节、major sync CRC、参数、ffprobe）。</summary>
public sealed class TrueHdVerifyResult
{
    /// <summary>PASS = 全部检查通过（没有失败项）。</summary>
    public bool Pass;

    /// <summary>PES / TS 结构是否可用（false = 结构错误，成品基本不可播）。</summary>
    public bool StructureOk = true;

    public int PesCount;                 // 目标 PID 的 PES 总数（TrueHD + AC-3 伴轨）
    public int AuCount;                  // TrueHD 子流 PES 数（一 PES 一 AU）
    public int Ac3PesCount;              // 同一 PID 上 AC-3 伴轨子流（0F 81 76）
    public int PesHeaderErrors;          // PES 头错误条数
    public int ExtensionErrors;          // 0F 81 72 / 0F 81 76 子流标记错误条数

    public int MajorSyncCount;           // 载荷里出现的 major sync 数
    public int MajorSyncChecked;         // 头完整、做了 checksum 校验的个数
    public int MajorSyncCrcFailed;       // checksum 失败个数
    public int MajorSyncExtended;        // 带扩展头的 major sync 数
    public int FirstBadCrcPes = -1;
    public long FirstBadCrcOffset = -1;

    public int SampleRate, Channels, BitDepth, SamplesPerAu, Substreams;
    public int ParamSets;                // 不同的参数签名个数（>1 = 全片参数不一致）

    public long PtsMin = -1, PtsMax = -1;
    public long PtsStepMin, PtsStepMax;
    public int PtsStepBad;               // 步进与期望值不符的条数
    public long PayloadBytes;

    public bool SourceProvided;
    public int SourceFrames;             // 源 .thd 的 AU 总数（能走到的）
    public int SourceCompared;           // 与输出逐字节比对过的 AU 数
    public int SourceMismatches;         // 内容/长度不一致的 AU 数
    public int FirstMismatchPes = -1;
    public bool SourceTailTruncated;     // 输出比源短（尾部被剪辑出点截掉，通常是故意的）
    public bool SourceWalkBroken;        // 源帧链中途断裂，逐字节比对只覆盖了前缀
    public string? SourceError;

    public bool FfprobeAvailable;
    public bool FfprobeOk;
    public int FfprobeTrueHdCount;
    public string FfprobeText = "";
    public string? FfprobeError;

    public readonly List<string> Failures = new();
    public readonly List<string> Warnings = new();

    public string Verdict => Pass ? "PASS" : "FAIL";
    public int FailCount => Failures.Count;
}

/// <summary>
/// 注入后 TrueHD 闭环校验（新命令 --thdverify；--apply2 注入后由 InjectGuard 自动调用）：
///   1) PES 结构：stream_id 0xFD、PES 扩展 0F 81 72、header_data_length 8、PTS 步进 = SamplesPerAu/SampleRate；
///   2) 载荷：AU 数量与内容（给源 .thd 时逐字节比对；流式读取，不占内存）；
///   3) 每个 major sync 的 16-bit checksum（与 TrueHdFile / FFmpeg 同一算法）；
///   4) major sync 参数一致（采样率 / 声道 / 位深 / 每 AU 样本数）；
///   5) 第三方识别：ffprobe 能识别出 truehd 流且参数正确（找不到 ffprobe 时记警告跳过）。
/// 只读文件，不写任何中间文件。
/// </summary>
public static class TrueHdVerify
{
    private const int RecordSize = 192;
    private const long PtsWrap = 1L << 33;
    private const int MaxDetailLines = 12;

    /// <summary>从注入后的 m2ts 里抽出指定 PID 的 TrueHD 流并逐帧校验（不带源比对）。</summary>
    public static TrueHdVerifyResult VerifyFromM2ts(string m2tsPath, ushort pid)
        => VerifyFromM2ts(m2tsPath, pid, null);

    /// <summary>
    /// 从注入后的 m2ts 里抽出指定 PID 的 TrueHD 流并逐帧校验。
    /// <paramref name="sourceThdPath"/> 非空时，额外把每个 AU 与源 .thd 的帧逐字节比对（数量 + 内容）。
    /// </summary>
    public static TrueHdVerifyResult VerifyFromM2ts(string m2tsPath, ushort pid, string? sourceThdPath)
    {
        var r = new TrueHdVerifyResult();
        var v = new Verifier(r, sourceThdPath);
        try
        {
            v.Run(m2tsPath, pid);
        }
        catch (Exception ex)
        {
            r.StructureOk = false;
            r.Failures.Add("校验过程异常：" + ex.Message);
        }
        finally
        {
            v.Dispose();
        }
        RunFfprobe(r, m2tsPath);
        r.Pass = r.StructureOk && r.Failures.Count == 0;
        return r;
    }

    /// <summary>ffprobe JSON（streams 数组）里的一条流。</summary>
    public sealed class FfprobeStream
    {
        public int Index;
        public string Codec = "";
        public int SampleRate;
        public int Channels;
        public string Layout = "";
        public string Text => $"#{Index} {Codec} {SampleRate}Hz {Channels}ch{(Layout.Length > 0 ? " " + Layout : "")}";
    }

    /// <summary>解析 ffprobe -show_entries stream=... 的 JSON（自检里也直接用这个解析器）。</summary>
    public static List<FfprobeStream> ParseFfprobeStreams(string json)
    {
        var list = new List<FfprobeStream>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("streams", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var s in arr.EnumerateArray())
        {
            var f = new FfprobeStream();
            if (s.TryGetProperty("index", out var i) && i.TryGetInt32(out int iv)) f.Index = iv;
            if (s.TryGetProperty("codec_name", out var cn) && cn.ValueKind == JsonValueKind.String)
                f.Codec = cn.GetString() ?? "";
            if (s.TryGetProperty("sample_rate", out var sr))
            {
                if (sr.ValueKind == JsonValueKind.String && int.TryParse(sr.GetString(), out int srv)) f.SampleRate = srv;
                else if (sr.ValueKind == JsonValueKind.Number && sr.TryGetInt32(out srv)) f.SampleRate = srv;
            }
            if (s.TryGetProperty("channels", out var ch))
            {
                if (ch.ValueKind == JsonValueKind.Number && ch.TryGetInt32(out int chv)) f.Channels = chv;
                else if (ch.ValueKind == JsonValueKind.String && int.TryParse(ch.GetString(), out chv)) f.Channels = chv;
            }
            if (s.TryGetProperty("channel_layout", out var cl) && cl.ValueKind == JsonValueKind.String)
                f.Layout = cl.GetString() ?? "";
            list.Add(f);
        }
        return list;
    }

    // ================================================================ 报告文本

    /// <summary>给人看的完整报告（--thdverify 写盘内容：PES 数 / AU 数 / major sync / CRC 失败数 / 参数 / PTS / ffprobe / 结论）。</summary>
    public static string FormatReport(TrueHdVerifyResult r, string m2tsPath, ushort pid, string? sourceThdPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("TrueHD 注入后校验（--thdverify）");
        sb.AppendLine($"m2ts  : {m2tsPath}");
        sb.AppendLine($"PID   : 0x{pid:X4}");
        sb.AppendLine($"源 THD: {(string.IsNullOrEmpty(sourceThdPath) ? "（未提供：跳过 AU 逐字节比对）" : sourceThdPath)}");
        sb.AppendLine();

        sb.AppendLine("== PES 结构 ==");
        sb.AppendLine($"PES 数            : {r.PesCount:N0}"
                      + (r.Ac3PesCount > 0 ? $"（TrueHD {r.AuCount:N0} + AC-3 伴轨 {r.Ac3PesCount:N0}）" : ""));
        if (r.PesHeaderErrors == 0 && r.ExtensionErrors == 0)
            sb.AppendLine("PES 头            : 全部 00 00 01 FD / 81 / 08 / PTS / 0F 81 72 ✓");
        else
            sb.AppendLine($"PES 头            : ✗ 头错误 {r.PesHeaderErrors} 条，子流标记错误 {r.ExtensionErrors} 条");
        if (r.PtsMin >= 0)
            sb.AppendLine($"PTS               : {r.PtsMin:N0} ～ {r.PtsMax:N0}"
                          + $"（步进 {r.PtsStepMin}～{r.PtsStepMax}，期望 {(r.SamplesPerAu > 0 && r.SampleRate > 0 ? Math.Max(1, (long)Math.Round(r.SamplesPerAu * 90000.0 / r.SampleRate)) : 75)}）"
                          + (r.PtsStepBad == 0 ? " ✓" : $" ✗ 异常 {r.PtsStepBad} 条"));
        sb.AppendLine($"载荷字节          : {r.PayloadBytes:N0}");
        sb.AppendLine();

        sb.AppendLine("== TrueHD 载荷 ==");
        sb.AppendLine($"AU 数             : {r.AuCount:N0}");
        sb.AppendLine($"major sync 数     : {r.MajorSyncCount:N0}（已校验 {r.MajorSyncChecked:N0}"
                      + (r.MajorSyncExtended > 0 ? $"，含扩展头 {r.MajorSyncExtended}" : "") + "）");
        if (r.MajorSyncChecked == 0)
            sb.AppendLine("major sync CRC    : ⚠ 本段没有 major sync，无法校验（短片段/从流中间截取时正常）");
        else if (r.MajorSyncCrcFailed == 0)
            sb.AppendLine($"major sync CRC    : {r.MajorSyncChecked:N0} / {r.MajorSyncChecked:N0} 通过 ✓");
        else
            sb.AppendLine($"major sync CRC    : ✗ 失败 {r.MajorSyncCrcFailed:N0} / {r.MajorSyncChecked:N0}"
                          + (r.FirstBadCrcPes >= 0 ? $"（首个在 PES #{r.FirstBadCrcPes}，文件偏移 {r.FirstBadCrcOffset:N0}）" : ""));
        if (r.SampleRate > 0)
            sb.AppendLine($"参数              : {r.SampleRate}Hz / {r.Channels}ch / {r.BitDepth}bit / 每 AU {r.SamplesPerAu} 样本"
                          + $" / substream {r.Substreams}"
                          + (r.ParamSets <= 1 ? " ✓" : $" ✗ 全片出现 {r.ParamSets} 组不同参数（参数不一致）"));
        if (r.SourceProvided)
        {
            sb.AppendLine($"源 AU 逐字节比对   : 比对 {r.SourceCompared:N0} / 源 {r.SourceFrames:N0} 帧"
                          + (r.SourceMismatches == 0
                              ? " 全部一致 ✓"
                              : $" ✗ 不一致 {r.SourceMismatches:N0} 帧" + (r.FirstMismatchPes >= 0 ? $"（首个 PES #{r.FirstMismatchPes}）" : "")));
            if (r.SourceTailTruncated)
                sb.AppendLine($"                    ⚠ 输出比源少 {r.SourceFrames - r.AuCount:N0} 帧（尾部被剪辑出点截断，属正常裁切）");
            if (r.SourceWalkBroken)
                sb.AppendLine($"                    ⚠ 源帧链中途断裂，逐字节比对只覆盖前 {r.SourceCompared:N0} 帧"
                              + (r.SourceError is { Length: > 0 } ? $"：{r.SourceError}" : ""));
        }
        sb.AppendLine();

        sb.AppendLine("== 第三方识别（ffprobe） ==");
        if (!r.FfprobeAvailable)
            sb.AppendLine("ffprobe           : ⚠ 未找到（跳过；--mkac3 同样依赖它，可装到 C:\\ffmpeg\\bin）");
        else if (r.FfprobeOk)
            sb.AppendLine($"ffprobe           : truehd ×{r.FfprobeTrueHdCount}，参数匹配 ✓  {r.FfprobeText}");
        else
            sb.AppendLine($"ffprobe           : ✗ {(r.FfprobeError is { Length: > 0 } ? r.FfprobeError : "未识别出 truehd 流或参数不符")}"
                          + (r.FfprobeText.Length > 0 ? $"  （识别到：{r.FfprobeText}）" : ""));

        if (r.Failures.Count > 0 || r.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("== 失败 / 警告 ==");
            foreach (var f in r.Failures.Take(MaxDetailLines)) sb.AppendLine("  ✗ " + f);
            if (r.Failures.Count > MaxDetailLines) sb.AppendLine($"  … 另有 {r.Failures.Count - MaxDetailLines} 项失败");
            foreach (var w in r.Warnings.Take(MaxDetailLines)) sb.AppendLine("  ⚠ " + w);
            if (r.Warnings.Count > MaxDetailLines) sb.AppendLine($"  … 另有 {r.Warnings.Count - MaxDetailLines} 条警告");
        }

        sb.AppendLine();
        if (r.Pass)
        {
            var checks = new List<string> { "PES 结构", "major sync CRC", "参数" };
            if (r.SourceProvided) checks.Add("源 AU 逐字节");
            checks.Add(r.FfprobeAvailable ? "ffprobe" : "ffprobe 未安装（跳过）");
            sb.AppendLine($"结论：PASS（{string.Join(" / ", checks)} 全部通过）");
        }
        else
        {
            sb.AppendLine($"结论：FAIL（{r.Failures.Count} 项失败）");
        }
        return sb.ToString();
    }

    /// <summary>一行摘要（注入后自检报告用）。</summary>
    public static string CompactText(TrueHdVerifyResult r)
    {
        var sb = new StringBuilder();
        sb.Append($"PES {r.PesCount:N0} / AU {r.AuCount:N0}");
        if (r.Ac3PesCount > 0) sb.Append($" + AC-3 {r.Ac3PesCount:N0}");
        sb.Append($" / major sync {r.MajorSyncCount:N0}（CRC 失败 {r.MajorSyncCrcFailed:N0}）");
        if (r.SampleRate > 0)
            sb.Append($" / {r.SampleRate}Hz·{r.Channels}ch·{r.BitDepth}bit·{r.SamplesPerAu} 样本/AU");
        if (r.PtsMin >= 0) sb.Append($" / PTS {r.PtsMin}～{r.PtsMax} 步进 {r.PtsStepMin}～{r.PtsStepMax}");
        if (r.SourceProvided)
            sb.Append($" / 源比对 {r.SourceCompared:N0} 帧" + (r.SourceMismatches == 0 ? "一致" : $"不一致 {r.SourceMismatches}"));
        sb.Append(r.FfprobeAvailable ? (r.FfprobeOk ? " / ffprobe ✓" : " / ffprobe ✗") : " / ffprobe 跳过");
        sb.Append(" → ").Append(r.Verdict);
        return sb.ToString();
    }

    // ================================================================ 扫描实现

    private sealed class Verifier : IDisposable
    {
        private readonly TrueHdVerifyResult _r;
        private readonly SourceWalker? _src;
        private readonly List<byte> _pes = new();
        private long _pesIndex;
        private long _pesFileOffset = -1;
        private long _prevPts = -1;
        private long _ptsEnd;
        private long _expectedStep = 75;
        private readonly HashSet<string> _signatures = new(StringComparer.Ordinal);
        private int _detailCount;
        private int _failCount;
        private bool _reportedParamMismatch;

        public Verifier(TrueHdVerifyResult r, string? sourceThdPath)
        {
            _r = r;
            if (!string.IsNullOrWhiteSpace(sourceThdPath))
            {
                if (File.Exists(sourceThdPath))
                {
                    try
                    {
                        _src = new SourceWalker(sourceThdPath);
                        _r.SourceProvided = true;
                    }
                    catch (Exception ex)
                    {
                        _r.SourceError = "无法打开源 THD：" + ex.Message;
                        _r.Warnings.Add(_r.SourceError);
                    }
                }
                else
                {
                    _r.SourceError = $"源 THD 不存在：{sourceThdPath}";
                    _r.Warnings.Add(_r.SourceError);
                }
            }
        }

        public void Dispose() => _src?.Dispose();

        public void Run(string m2tsPath, ushort pid)
        {
            if (!File.Exists(m2tsPath))
            {
                _r.StructureOk = false;
                _r.Failures.Add($"m2ts 不存在：{m2tsPath}");
                return;
            }
            long fileLen = new FileInfo(m2tsPath).Length;
            if (fileLen < RecordSize || fileLen % RecordSize != 0)
            {
                _r.StructureOk = false;
                _r.Failures.Add($"m2ts 长度 {fileLen:N0} 不是 {RecordSize} 的整数倍（文件可能被截断）");
            }

            const int RecordsPerChunk = 32768;
            const int chunkBytes = RecordsPerChunk * RecordSize;
            var buf = new byte[chunkBytes];
            long recordIndex = 0;

            using var fs = new FileStream(m2tsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                          1 << 20, FileOptions.SequentialScan);
            while (true)
            {
                int read = 0;
                while (read < chunkBytes)
                {
                    int n = fs.Read(buf, read, chunkBytes - read);
                    if (n <= 0) break;
                    read += n;
                }
                int whole = read / RecordSize;
                for (int i = 0; i < whole; i++)
                {
                    int o = i * RecordSize;
                    if (buf[o + 4] != 0x47) continue;                       // 非同步记录：跳过（InjectGuard 另有抽检）
                    ushort rpid = (ushort)(((buf[o + 5] & 0x1F) << 8) | buf[o + 6]);
                    if (rpid != pid) continue;

                    bool pusi = (buf[o + 5] & 0x40) != 0;
                    int afc = (buf[o + 7] >> 4) & 0x03;
                    if ((afc & 0x01) == 0) continue;                        // 无负载
                    int start = 4 + (afc == 3 ? 5 + buf[o + 8] : 4);
                    if (start >= RecordSize) continue;
                    int count = RecordSize - start;
                    if (pusi)
                    {
                        if (_pes.Count > 0) ProcessPes();
                        _pes.Clear();
                        _pesFileOffset = recordIndex * RecordSize + start;
                    }
                    for (int k = 0; k < count; k++) _pes.Add(buf[o + start + k]);
                }
                recordIndex += whole;
                if (read < chunkBytes) break;
            }
            if (_pes.Count > 0) ProcessPes();

            if (_r.PesCount == 0)
            {
                _r.StructureOk = false;
                _r.Failures.Add($"目标 PID 0x{pid:X4} 在 m2ts 里没有任何 TS 包/PES");
            }
            else if (_r.AuCount == 0)
            {
                _r.StructureOk = false;
                _r.Failures.Add($"目标 PID 0x{pid:X4} 没有 TrueHD 子流（0F 81 72）的 PES");
            }

            FinishSource();
            CheckParams();
        }

        private void ProcessPes()
        {
            long idx = _pesIndex++;
            var pes = _pes;
            _r.PesCount++;
            if (pes.Count < 17)
            {
                PesError($"PES #{idx} 只有 {pes.Count} 字节，装不下 17 字节头");
                return;
            }
            if (pes[0] != 0x00 || pes[1] != 0x00 || pes[2] != 0x01)
            {
                PesError($"PES #{idx} 缺起始码 00 00 01");
                return;
            }
            if (pes[3] != 0xFD)
            {
                PesError($"PES #{idx} stream_id = 0x{pes[3]:X2}，TrueHD 应为 0xFD");
                return;
            }
            int pesLen = (pes[4] << 8) | pes[5];
            if (pesLen != 0 && pesLen != pes.Count - 6)
                PesError($"PES #{idx} PES_packet_length = {pesLen}，实际载荷后长度 {pes.Count - 6}");
            int hdrLen = pes[8];
            if (hdrLen != 8)
            {
                _r.ExtensionErrors++;
                Detail($"PES #{idx} header_data_length = {hdrLen}，TrueHD 蓝光封装应为 8（仅 PTS + 0F 81 72）");
                return;
            }
            if (9 + hdrLen > pes.Count)
            {
                PesError($"PES #{idx} header_data_length 越界");
                return;
            }
            if (pes[14] != 0x0F || pes[15] != 0x81 || (pes[16] != 0x72 && pes[16] != 0x76))
            {
                _r.ExtensionErrors++;
                Detail($"PES #{idx} 子流标记 = {pes[14]:X2} {pes[15]:X2} {pes[16]:X2}，应为 0F 81 72（TrueHD）或 0F 81 76（AC-3 伴轨）");
                return;
            }
            long pts = ReadPts(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pes), 9);
            byte marker = pes[16];
            if (marker == 0x76)
            {
                _r.Ac3PesCount++;                 // 同一 PID 的 AC-3 伴轨：不参与 TrueHD 校验/比对
                return;
            }

            // ---- TrueHD AU ----
            _r.AuCount++;
            int payloadStart = 9 + hdrLen;
            int payloadLen = pes.Count - payloadStart;
            _r.PayloadBytes += payloadLen;

            // PTS：范围（按增量展开，33 位回绕不破坏范围）+ 步进
            if (_prevPts < 0)
            {
                _r.PtsMin = pts;
                _ptsEnd = pts;
            }
            else
            {
                long step = pts - _prevPts;
                if (step < 0) step += PtsWrap;              // 33 位 PTS 回绕
                if (step != _expectedStep)
                {
                    _r.PtsStepBad++;
                    if (_r.PtsStepBad <= 8) Detail($"PES #{idx} PTS 步进 {step} ≠ 期望 {_expectedStep}");
                }
                if (_r.PtsStepMin == 0 || step < _r.PtsStepMin) _r.PtsStepMin = step;
                if (step > _r.PtsStepMax) _r.PtsStepMax = step;
                _ptsEnd += step;
            }
            _prevPts = pts;
            _r.PtsMax = _ptsEnd;

            var payload = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_pes)[payloadStart..];

            // 载荷首部若有 major sync：校验 16-bit checksum + 记录参数
            if (TrueHdFile.TryParseMajorSync(payload, out var info, out _))
            {
                _r.MajorSyncCount++;
                _r.MajorSyncChecked++;
                if (!info.ChecksumOk)
                {
                    _r.MajorSyncCrcFailed++;
                    if (_r.FirstBadCrcPes < 0)
                    {
                        _r.FirstBadCrcPes = (int)idx;
                        _r.FirstBadCrcOffset = _pesFileOffset;
                    }
                    Fail($"PES #{idx}（文件偏移 {_pesFileOffset:N0}）major sync 16-bit checksum 校验失败");
                }
                if (info.HeaderSize > 28) _r.MajorSyncExtended++;
                RecordParams(info, idx);
            }
            else if (LooksLikeMajorSync(payload))
            {
                _r.MajorSyncCount++;
                Fail($"PES #{idx} major sync 头不完整（载荷只有 {payload.Length} 字节）");
            }

            // 与源 .thd 逐字节比对（源帧链一旦断裂就不再继续比，只报告覆盖到哪）
            if (_src != null && !_r.SourceWalkBroken)
            {
                var cmp = _src.Compare(payload);
                if (cmp == SourceWalker.Cmp.Match)
                {
                    _r.SourceCompared++;
                }
                else if (cmp == SourceWalker.Cmp.SourceShorter)
                {
                    _r.SourceCompared++;
                    _r.SourceMismatches++;
                    if (_r.FirstMismatchPes < 0) _r.FirstMismatchPes = (int)idx;
                    Fail($"PES #{idx} 在源 .thd 里已经没有对应 AU（输出比源多）");
                    _src.Stop();
                }
                else if (cmp == SourceWalker.Cmp.Mismatch)
                {
                    _r.SourceCompared++;
                    _r.SourceMismatches++;
                    if (_r.FirstMismatchPes < 0) _r.FirstMismatchPes = (int)idx;
                    Fail($"PES #{idx} 载荷与源 AU 不一致（长度或内容不同）");
                }
                else if (cmp == SourceWalker.Cmp.Broken)
                {
                    _r.SourceWalkBroken = true;
                    _r.SourceError = _src.Error;
                    _src.Stop();
                }
            }
        }

        /// <summary>载荷开头（含 4 字节帧头形态）是否是 major sync 同步字。</summary>
        private static bool LooksLikeMajorSync(ReadOnlySpan<byte> au)
        {
            static bool IsSync(ReadOnlySpan<byte> s, int o)
                => s[o] == 0xF8 && s[o + 1] == 0x72 && s[o + 2] == 0x6F && (s[o + 3] == 0xBA || s[o + 3] == 0xBB);
            if (au.Length >= 4 && IsSync(au, 0)) return true;
            if (au.Length >= 8 && IsSync(au, 4)) return true;
            return false;
        }

        private void RecordParams(TrueHdMajorSyncInfo info, long pesIndex)
        {
            if (!info.IsTrueHd) return;
            if (_r.SampleRate == 0 && info.SampleRate > 0)
            {
                _r.SampleRate = info.SampleRate;
                _r.Channels = info.Channels;
                _r.BitDepth = info.BitDepth;
                _r.SamplesPerAu = info.SamplesPerAu;
                _r.Substreams = info.Substreams;
                _expectedStep = Math.Max(1, (long)Math.Round(info.SamplesPerAu * 90000.0 / info.SampleRate));
            }
            if (!_signatures.Add(info.Signature)) return;
            _r.ParamSets = _signatures.Count;
            if (_signatures.Count > 1)
            {
                _reportedParamMismatch = true;
                if (_r.Warnings.Count < 10)
                    _r.Warnings.Add($"PES #{pesIndex} major sync 参数 {info.Signature} 与首个 major sync 不一致（全片参数必须恒定）");
            }
        }

        private void CheckParams()
        {
            if (_reportedParamMismatch)
                _r.Failures.Add($"全片出现 {_r.ParamSets} 组不同 major sync 参数（采样率/声道/位深/每 AU 样本数必须恒定）");
            if (_r.PtsStepBad > 0)
                _r.Failures.Add($"PTS 步进异常 {_r.PtsStepBad} 条（期望 {_expectedStep} tick = {_r.SamplesPerAu} 样本 @ {_r.SampleRate}Hz）");
        }

        private void FinishSource()
        {
            if (_src == null) return;
            _src.CountRemaining(out int remaining, out bool broken);
            _r.SourceFrames = _r.SourceCompared + remaining;
            if (broken && !_r.SourceWalkBroken)
            {
                _r.SourceWalkBroken = true;
                _r.SourceError = _src.Error;
            }
            if (remaining > 0 && _r.SourceMismatches == 0) _r.SourceTailTruncated = true;
            if (_r.SourceMismatches > 0) _r.Failures.Add($"与源 .thd 逐字节比对不一致 {_r.SourceMismatches:N0} 帧");
            if (_r.SourceWalkBroken)
                _r.Warnings.Add("源 .thd 帧链中途断裂（可能被重对齐过），逐字节比对只覆盖前缀");
            if (_r.SourceTailTruncated)
                _r.Warnings.Add($"输出比源少 {remaining:N0} 帧（尾部按剪辑出点截断，属正常裁切）");
        }

        private void PesError(string message)
        {
            _r.PesHeaderErrors++;
            Detail(message);
        }

        /// <summary>结构类错误：计入失败明细（有上限，避免坏文件刷出海量行）。</summary>
        private void Detail(string message)
        {
            if (_detailCount < MaxDetailLines * 2)
            {
                _r.Failures.Add("PES 结构：" + message);
                _detailCount++;
            }
            else if (_detailCount == MaxDetailLines * 2)
            {
                _r.Failures.Add("PES 结构：另有更多错误未逐条列出");
                _detailCount++;
            }
        }

        /// <summary>非结构类失败（checksum / 源比对等）：同样有上限。</summary>
        private void Fail(string message)
        {
            if (_failCount < MaxDetailLines * 2)
            {
                _r.Failures.Add(message);
                _failCount++;
            }
            else if (_failCount == MaxDetailLines * 2)
            {
                _r.Failures.Add("另有更多失败未逐条列出");
                _failCount++;
            }
        }
    }

    // ================================================================ 源 .thd 流式帧读取（逐字节比对，不建帧表）

    private sealed class SourceWalker : IDisposable
    {
        public enum Cmp { Match, Mismatch, SourceShorter, Broken }

        private readonly FileStream _fs;
        private readonly long _len;
        private readonly byte[] _buf = new byte[0x0FFF * 2];
        private long _pos;
        private bool _stopped;

        public bool Broken { get; private set; }
        public string? Error { get; private set; }

        public SourceWalker(string path)
        {
            _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            _len = _fs.Length;
            FindStart();
        }

        public void Dispose() => _fs.Dispose();

        private int ReadAt(long off, byte[] dst, int count)
        {
            if (off < 0 || off >= _len) return 0;
            _fs.Position = off;
            int total = 0;
            while (total < count)
            {
                int n = _fs.Read(dst, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private bool IsSyncAt(long off)
        {
            if (off + 4 > _len) return false;
            var b = new byte[4];
            return ReadAt(off, b, 4) == 4 && b[0] == 0xF8 && b[1] == 0x72 && b[2] == 0x6F && (b[3] == 0xBA || b[3] == 0xBB);
        }

        private bool IsFrameAt(long off, out int size)
        {
            size = 0;
            if (off + 4 > _len) return false;
            var b = new byte[4];
            if (ReadAt(off, b, 4) != 4) return false;
            size = (((b[0] << 8) | b[1]) & 0x0FFF) * 2;
            return size >= 10 && off + size <= _len;
        }

        /// <summary>与 TrueHdFile.Load 一致：开头可能是杂字节，优先找“帧头 + major sync”的起点。</summary>
        private void FindStart()
        {
            if (IsFrameAt(0, out _)) return;
            long limit = Math.Min(_len, 1 << 20);
            for (long c = 0; c + 4 < limit; c++)
                if (IsSyncAt(c + 4) && IsFrameAt(c, out _)) { _pos = c; return; }
            for (long c = 0; c + 4 < limit; c++)
                if (IsFrameAt(c, out _)) { _pos = c; return; }
            _pos = 0;
        }

        public void Stop() => _stopped = true;

        public Cmp Compare(ReadOnlySpan<byte> payload)
        {
            if (_stopped) return Cmp.SourceShorter;      // 已判定源走完 / 断裂：后续 AU 都算源更短
            if (!IsFrameAt(_pos, out int size))
            {
                if (_pos <= 0 && _len > 0) { Broken = true; Error = "源 .thd 开头没有可解析帧"; return Cmp.Broken; }
                if (_pos >= _len) return Cmp.SourceShorter;     // 源已经走完，输出还有 AU
                Broken = true;
                Error = $"源 .thd 在偏移 {_pos:N0} 处帧链断裂";
                return Cmp.Broken;
            }
            if (size != payload.Length)
            {
                _pos += size;
                return Cmp.Mismatch;
            }
            if (ReadAt(_pos, _buf, size) != size) { Broken = true; Error = "源 .thd 读取失败"; return Cmp.Broken; }
            _pos += size;
            return new ReadOnlySpan<byte>(_buf, 0, size).SequenceEqual(payload) ? Cmp.Match : Cmp.Mismatch;
        }

        /// <summary>数一数源里还剩多少帧（供“输出比源短=正常截断”判断）。</summary>
        public void CountRemaining(out int count, out bool broken)
        {
            count = 0;
            broken = false;
            if (_stopped) return;
            while (_pos < _len)
            {
                if (!IsFrameAt(_pos, out int size))
                {
                    broken = true;
                    Error = $"源 .thd 在偏移 {_pos:N0} 处帧链断裂";
                    return;
                }
                _pos += size;
                count++;
            }
        }
    }

    // ================================================================ ffprobe

    private static void RunFfprobe(TrueHdVerifyResult r, string m2tsPath)
    {
        var exe = FfmpegTool.Find("ffprobe");
        if (exe == null)
        {
            r.FfprobeAvailable = false;
            r.Warnings.Add("未找到 ffprobe（可放到 C:\\ffmpeg\\bin 或加入 PATH），跳过第三方识别");
            return;
        }
        r.FfprobeAvailable = true;
        try
        {
            var res = FfmpegTool.Run(exe, new[]
            {
                "-v", "error",
                "-show_entries", "stream=index,codec_name,sample_rate,channels,channel_layout",
                "-of", "json",
                m2tsPath,
            });
            if (res.ExitCode != 0)
            {
                r.FfprobeError = $"ffprobe 退出码 {res.ExitCode}：" + string.Join(" / ", FfmpegTool.TailLines(res.StdErr, 3));
                r.Failures.Add("ffprobe 无法读取该 m2ts（" + r.FfprobeError + "）");
                return;
            }
            var streams = ParseFfprobeStreams(res.StdOut);
            var thd = streams.Where(s => s.Codec.Equals("truehd", StringComparison.OrdinalIgnoreCase)).ToList();
            r.FfprobeTrueHdCount = thd.Count;
            r.FfprobeText = streams.Count == 0 ? "（无流）" : string.Join("；", streams.Select(s => s.Text));
            if (thd.Count == 0)
            {
                r.Failures.Add("ffprobe 没有识别出 truehd 流");
                return;
            }
            bool ParamOk(FfprobeStream s) =>
                (r.SampleRate <= 0 || s.SampleRate == r.SampleRate)
                && (r.Channels <= 0 || s.Channels == r.Channels);
            var match = thd.FirstOrDefault(ParamOk);
            if (match == null)
            {
                r.Failures.Add($"ffprobe 识别到 truehd 但参数不符：期望 {r.SampleRate}Hz/{r.Channels}ch，实际 "
                               + string.Join("；", thd.Select(s => $"{s.SampleRate}Hz/{s.Channels}ch")));
                return;
            }
            r.FfprobeOk = true;
            r.FfprobeText = $"识别到 {match.Text}";
        }
        catch (Exception ex)
        {
            r.FfprobeError = ex.Message;
            r.Warnings.Add("ffprobe 调用失败：" + ex.Message);
        }
    }

    private static long ReadPts(ReadOnlySpan<byte> pes, int offset)
        => ((long)((pes[offset] >> 1) & 0x07) << 30)
         | ((long)pes[offset + 1] << 22)
         | ((long)((pes[offset + 2] >> 1) & 0x7F) << 15)
         | ((long)pes[offset + 3] << 7)
         | ((long)(pes[offset + 4] >> 1) & 0x7F);
}
