using System.IO;

namespace BDTool.Engine;

/// <summary>SUP（PGS）时间轴整体平移的结果统计。</summary>
public sealed class SupShiftResult
{
    /// <summary>源段数（一条 SUP 记录 = 一段）。</summary>
    public int TotalSegments { get; init; }

    /// <summary>实际写出的段数。</summary>
    public int WrittenSegments { get; init; }

    /// <summary>因整组时间戳越界（&lt;= 0）被丢弃的段数。</summary>
    public int DroppedSegments { get; init; }

    /// <summary>被丢弃的显示集数（每个显示集含其全部段）。</summary>
    public int DroppedDisplaySets { get; init; }

    /// <summary>写出后的首段 PTS（90kHz）；没有写出任何段时为 0。</summary>
    public long FirstPts { get; init; }

    /// <summary>写出后的末段 PTS（90kHz）；没有写出任何段时为 0。</summary>
    public long LastPts { get; init; }

    /// <summary>源文件首段 PTS（90kHz）。</summary>
    public long OriginalFirstPts { get; init; }

    /// <summary>源文件末段 PTS（90kHz）。</summary>
    public long OriginalLastPts { get; init; }

    /// <summary>源显示集数（按 PCS 切组）。</summary>
    public int TotalDisplaySets { get; init; }

    /// <summary>最早被丢弃显示集的原首段 PTS（90kHz）；-1 = 没有丢弃任何显示集。</summary>
    public long FirstDroppedOriginalPts { get; init; } = -1;
}

/// <summary>
/// SUP（PGS）字幕时间轴整体偏移：把每条记录的 PTS/DTS 统一平移 shiftMs 毫秒。
///
/// 关键：必须按“显示集”整组处理，不能按单段处理。一个显示集以 PCS（0x16）开头、
/// 以 END（0x80）结尾，中间可能有 WDS（0x17）/ PDS（0x14）/ ODS（0x15）。平移后
/// 只要该显示集整组会落到时间 0（含）之前，就必须整组丢弃——只丢 PCS 而保留 ODS
/// 会让解码器保留上一状态、后续显示集错乱。做法：先按 PCS…END 切组，再决定丢/留。
///
/// 具体规则：
///   · PTS 是每个段的必填时间戳，全部平移；
///   · DTS=0 视为“该段没有单独的 DTS”（零售/转换工具生成的 SUP 里 PDS、END 常见），
///     保持 0 不参与平移；非 0 的 DTS 与 PTS 同步平移，保持组内解码/显示相对时序；
///   · 判定整组丢弃的条件：平移后组内任一时间戳（含非 0 DTS）&lt;= 0。首段（PCS）PTS
///     是最严格的要求，同时检查组内其它时间戳，避免写出负的 PES 时间戳；
///   · 结果按显示集首段 PTS 升序写出（稳定排序，组内段顺序保持原样）；
///   · 写完立刻回读自检：段数守恒、每段字节与源逐字节相同、PTS 单调（非递减）。
///     shiftMs=0 时还额外校验输出与输入整文件逐字节相同。
/// </summary>
public static class SupShift
{
    /// <summary>SUP 记录头长度：PG(2) + PTS(4) + DTS(4) + type(1) + size(2) = 13。</summary>
    private const int HeaderSize = 13;

    /// <summary>90kHz 下 1 ms 的 tick 数（90000 / 1000）。</summary>
    private const long TicksPerMs = 90;

    /// <summary>32 位无符号 PTS/DTS 的上限。</summary>
    private const long MaxTimestamp = uint.MaxValue;

    /// <summary>支持的最大偏移（ms）：再大 90kHz tick 就超出 32 位时间戳范围。</summary>
    private const long MaxShiftMs = MaxTimestamp / TicksPerMs;

    private const byte TypePcs = 0x16;
    private const byte TypeEnd = 0x80;

    /// <summary>
    /// 把 srcSup 的全部时间戳整体平移 shiftMs 毫秒后写成 dstSup（正数延后，负数提前）。
    /// 平移后超出时间 0 的显示集整组丢弃。任何结构/IO 问题都抛异常，不产出半成品文件。
    /// </summary>
    public static SupShiftResult Shift(string srcSup, string dstSup, long shiftMs)
    {
        if (string.IsNullOrWhiteSpace(srcSup)) throw new InvalidDataException("输入 SUP 路径为空");
        if (string.IsNullOrWhiteSpace(dstSup)) throw new InvalidDataException("输出 SUP 路径为空");

        var srcFull = Path.GetFullPath(srcSup);
        var dstFull = Path.GetFullPath(dstSup);
        if (srcFull.Equals(dstFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("输出路径不能与输入相同（会覆盖源字幕）");
        if (!File.Exists(srcFull))
            throw new InvalidDataException($"输入 SUP 不存在：{srcFull}");
        if (shiftMs < -MaxShiftMs || shiftMs > MaxShiftMs)
            throw new InvalidDataException(
                $"偏移量 {shiftMs} ms 超出支持范围（±{MaxShiftMs:N0} ms；90kHz 32 位时间戳上限）");

        long delta = shiftMs * TicksPerMs;
        var srcBytes = File.ReadAllBytes(srcFull);
        var records = ParseRecords(srcBytes, "输入");
        var sets = GroupDisplaySets(records);

        // ---- 先按显示集整组决定丢 / 留 ----
        var kept = new List<DisplaySet>(sets.Count);
        int droppedSegments = 0;
        int droppedSets = 0;
        long firstDroppedOriginalPts = -1;
        foreach (var set in sets)
        {
            bool drop = false;
            foreach (var rec in set.Records)
            {
                long pts = rec.Pts + delta;
                if (pts <= 0) drop = true;
                else if (pts > MaxTimestamp)
                    throw new InvalidDataException(
                        $"平移后 PTS 超出 32 位上限（源 PTS {rec.Pts} + {delta}）；请减小正偏移量");
                if (rec.Dts != 0)   // 0 = 源文件里该段没有单独 DTS，保持 0
                {
                    long dts = rec.Dts + delta;
                    if (dts <= 0) drop = true;
                    else if (dts > MaxTimestamp)
                        throw new InvalidDataException(
                            $"平移后 DTS 超出 32 位上限（源 DTS {rec.Dts} + {delta}）；请减小正偏移量");
                }
            }

            if (drop)
            {
                droppedSets++;
                droppedSegments += set.Records.Count;
                if (firstDroppedOriginalPts < 0) firstDroppedOriginalPts = set.FirstPts;
            }
            else
            {
                kept.Add(set);
            }
        }

        // ---- 按显示集首段 PTS 升序（OrderBy 是稳定排序：PTS 相同时保持源顺序，组内顺序也原样）----
        var ordered = kept.OrderBy(s => s.FirstPts).ToList();

        // ---- 写临时文件 → 回读自检 → 原子改名到目标路径；失败时删除临时文件、不留半成品 ----
        var tmp = dstFull + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            WriteFile(tmp, ordered, delta);
            VerifyWrite(tmp, srcBytes, ordered, delta);
            File.Move(tmp, dstFull, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不掩盖原始异常 */ }
            throw;
        }

        int writtenSegments = ordered.Sum(s => s.Records.Count);
        if (writtenSegments + droppedSegments != records.Count)
            throw new InvalidOperationException(
                $"段数守恒自检失败：写出 {writtenSegments} + 丢弃 {droppedSegments} ≠ 总段数 {records.Count}");

        return new SupShiftResult
        {
            TotalSegments = records.Count,
            WrittenSegments = writtenSegments,
            DroppedSegments = droppedSegments,
            DroppedDisplaySets = droppedSets,
            FirstPts = ordered.Count > 0 ? ordered[0].FirstPts + delta : 0,
            LastPts = ordered.Count > 0 ? ordered[^1].Records[^1].Pts + delta : 0,
            OriginalFirstPts = records[0].Pts,
            OriginalLastPts = records[^1].Pts,
            TotalDisplaySets = sets.Count,
            FirstDroppedOriginalPts = firstDroppedOriginalPts,
        };
    }

    // ================================================================ 解析数据结构

    /// <summary>一条 SUP 记录：记录头里的 PTS/DTS + 段字节（[type][size hi][size lo][data...]）。</summary>
    private sealed class RawRecord
    {
        public long Pts { get; init; }

        /// <summary>0 = 源文件里该段没有单独 DTS（不参与平移）。</summary>
        public long Dts { get; init; }

        /// <summary>段字节，与 <see cref="PgsSegment.Bytes"/> 同构：[type][size hi][size lo][data...]。</summary>
        public byte[] Segment { get; init; } = Array.Empty<byte>();

        public byte Type => Segment[0];
    }

    /// <summary>一个显示集：PCS 开头、END 结尾，中间是 WDS/PDS/ODS。</summary>
    private sealed class DisplaySet
    {
        public List<RawRecord> Records { get; } = new();

        /// <summary>首段（PCS）PTS，90kHz。</summary>
        public long FirstPts => Records[0].Pts;
    }

    // ================================================================ 解析 / 切组

    /// <summary>严格解析整个 SUP：必须每条记录都是 PG 开头且长度合法，不允许尾部残留。</summary>
    private static List<RawRecord> ParseRecords(byte[] bytes, string role)
    {
        var list = new List<RawRecord>();
        int p = 0;
        while (p < bytes.Length)
        {
            if (p + HeaderSize > bytes.Length)
                throw new InvalidDataException(
                    $"{role} SUP 偏移 {p} 处剩余 {bytes.Length - p} 字节，不足一个记录头（{HeaderSize} 字节）");
            if (bytes[p] != 0x50 || bytes[p + 1] != 0x47)
                throw new InvalidDataException(
                    $"{role} SUP 偏移 {p} 处不是 PG 标记（0x{bytes[p]:X2} 0x{bytes[p + 1]:X2}），不是有效的 PGS 字幕");

            long pts = ((long)bytes[p + 2] << 24) | ((long)bytes[p + 3] << 16) | ((long)bytes[p + 4] << 8) | bytes[p + 5];
            long dts = ((long)bytes[p + 6] << 24) | ((long)bytes[p + 7] << 16) | ((long)bytes[p + 8] << 8) | bytes[p + 9];
            byte type = bytes[p + 10];
            int size = (bytes[p + 11] << 8) | bytes[p + 12];
            if (p + HeaderSize + size > bytes.Length)
                throw new InvalidDataException(
                    $"{role} SUP 偏移 {p} 处段长度 {size} 越界（文件剩余 {bytes.Length - p - HeaderSize} 字节）");

            var segment = new byte[3 + size];
            segment[0] = type;
            segment[1] = (byte)(size >> 8);
            segment[2] = (byte)(size & 0xFF);
            Array.Copy(bytes, p + HeaderSize, segment, 3, size);

            list.Add(new RawRecord { Pts = pts, Dts = dts, Segment = segment });
            p += HeaderSize + size;
        }

        if (list.Count == 0) throw new InvalidDataException($"{role} SUP 里没有可解析的段（空文件）");
        return list;
    }

    /// <summary>
    /// 按 PCS（0x16）切显示集，END（0x80）收尾。结构不完整（首段不是 PCS、PCS 前一个显示集
    /// 还没 END、文件结束时仍未 END）直接报错——不做猜测，避免把错的组写出更错的文件。
    /// </summary>
    private static List<DisplaySet> GroupDisplaySets(List<RawRecord> records)
    {
        var sets = new List<DisplaySet>();
        DisplaySet? current = null;
        foreach (var rec in records)
        {
            if (current == null)
            {
                if (rec.Type != TypePcs)
                    throw new InvalidDataException(
                        $"显示集必须以 PCS（0x16）开头，但遇到 0x{rec.Type:X2}（偏移段 PTS={rec.Pts}）");
                current = new DisplaySet();
                sets.Add(current);
            }
            else if (rec.Type == TypePcs)
            {
                throw new InvalidDataException(
                    $"上一个显示集缺少 END（0x80）就出现新的 PCS（PTS={rec.Pts}），显示集结构不完整");
            }

            current.Records.Add(rec);
            if (rec.Type == TypeEnd) current = null;
        }

        if (current != null)
            throw new InvalidDataException("最后一个显示集缺少 END（0x80），显示集结构不完整");
        return sets;
    }

    // ================================================================ 写出 / 自检

    /// <summary>按给定的显示集顺序写 SUP：PG + 平移后的 PTS/DTS + 原样段字节。</summary>
    private static void WriteFile(string path, List<DisplaySet> sets, long delta)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        var head = new byte[HeaderSize];
        foreach (var set in sets)
        {
            foreach (var rec in set.Records)
            {
                head[0] = 0x50;   // 'P'
                head[1] = 0x47;   // 'G'
                WriteBe32(head, 2, rec.Pts + delta);
                WriteBe32(head, 6, rec.Dts == 0 ? 0 : rec.Dts + delta);
                head[10] = rec.Segment[0];
                head[11] = rec.Segment[1];
                head[12] = rec.Segment[2];
                fs.Write(head, 0, HeaderSize);
                fs.Write(rec.Segment, 3, rec.Segment.Length - 3);
            }
        }
    }

    /// <summary>
    /// 回读刚写出的文件逐项自检：显示集/段数守恒、每段字节与源逐字节相同、PTS 精确平移、
    /// 显示集首段 PTS 单调非递减；shiftMs=0 时再校验整文件与源逐字节相同。
    /// </summary>
    private static void VerifyWrite(string path, byte[] srcBytes, List<DisplaySet> ordered, long delta)
    {
        var writtenBytes = File.ReadAllBytes(path);
        var written = GroupDisplaySets(ParseRecords(writtenBytes, "输出"));

        if (written.Count != ordered.Count)
            throw new InvalidOperationException($"自检失败：写出显示集 {written.Count} 个 ≠ 期望 {ordered.Count} 个");

        long previousFirstPts = long.MinValue;
        for (int i = 0; i < ordered.Count; i++)
        {
            var expected = ordered[i];
            var actual = written[i];
            if (actual.Records.Count != expected.Records.Count)
                throw new InvalidOperationException(
                    $"自检失败：显示集 #{i + 1} 写出 {actual.Records.Count} 段 ≠ 源 {expected.Records.Count} 段");
            if (actual.Records[0].Type != TypePcs || actual.Records[^1].Type != TypeEnd)
                throw new InvalidOperationException(
                    $"自检失败：显示集 #{i + 1} 没有保持 PCS…END 结构（首 0x{actual.Records[0].Type:X2} / 末 0x{actual.Records[^1].Type:X2}）");

            long firstPts = actual.FirstPts;
            if (firstPts != expected.FirstPts + delta)
                throw new InvalidOperationException(
                    $"自检失败：显示集 #{i + 1} 首段 PTS {firstPts} ≠ 源 {expected.FirstPts} + {delta}");
            if (firstPts < previousFirstPts)
                throw new InvalidOperationException(
                    $"自检失败：显示集 #{i + 1} 首段 PTS {firstPts} 小于前一组 {previousFirstPts}（未按升序写出）");
            previousFirstPts = firstPts;

            for (int j = 0; j < expected.Records.Count; j++)
            {
                var er = expected.Records[j];
                var ar = actual.Records[j];
                if (!ar.Segment.AsSpan().SequenceEqual(er.Segment))
                    throw new InvalidOperationException(
                        $"自检失败：显示集 #{i + 1} 第 {j + 1} 段字节与源不一致");
                if (ar.Pts != er.Pts + delta)
                    throw new InvalidOperationException(
                        $"自检失败：显示集 #{i + 1} 第 {j + 1} 段 PTS {ar.Pts} ≠ 源 {er.Pts} + {delta}");
                long expectedDts = er.Dts == 0 ? 0 : er.Dts + delta;
                if (ar.Dts != expectedDts)
                    throw new InvalidOperationException(
                        $"自检失败：显示集 #{i + 1} 第 {j + 1} 段 DTS {ar.Dts} ≠ 期望 {expectedDts}（源 {(er.Dts == 0 ? "0=未设置" : er.Dts.ToString())}）");
            }
        }

        if (delta == 0 && !writtenBytes.AsSpan().SequenceEqual(srcBytes))
            throw new InvalidOperationException("自检失败：偏移为 0 时输出与输入不是逐字节相同");
    }

    /// <summary>把 90kHz 时间戳按 4 字节大端写入（超出 32 位范围直接抛异常，绝不回绕）。</summary>
    private static void WriteBe32(byte[] buffer, int offset, long value)
    {
        if (value < 0 || value > MaxTimestamp)
            throw new InvalidDataException($"时间戳 {value} 超出 32 位无符号范围，拒绝写出");
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}
