using System.IO;

namespace BDTool.Engine;

/// <summary>一个可直接封进 PES 的 PGS 段（type + size + data）。</summary>
public sealed class PgsSegment
{
    public long Pts { get; init; }

    /// <summary>SUP 记录头里的 DTS；0 = 该段没有单独的 DTS（不少转换工具只写 PTS）。</summary>
    public long Dts { get; init; }

    public byte[] Bytes { get; init; } = Array.Empty<byte>();   // [type][size hi][size lo][data...]

    /// <summary>段类型：0x14 PDS / 0x15 ODS / 0x16 PCS / 0x17 WDS / 0x80 END。</summary>
    public byte Type => Bytes.Length > 0 ? Bytes[0] : (byte)0;

    /// <summary>段头声明的数据长度（不含 3 字节 type+len）。</summary>
    public int DeclaredLength => Bytes.Length >= 3 ? (Bytes[1] << 8) | Bytes[2] : 0;

    /// <summary>段数据（不含 3 字节 type+len）。</summary>
    public ReadOnlySpan<byte> Payload => Bytes.Length >= 3 ? Bytes.AsSpan(3) : ReadOnlySpan<byte>.Empty;
}

/// <summary>PCS 里的 composition_state。</summary>
public enum PgsCompositionState
{
    Normal = 0x00,
    AcquisitionPoint = 0x40,
    EpochStart = 0x80,
    EpochContinue = 0xC0,

    /// <summary>PCS 太短 / 无法识别的状态值。</summary>
    Invalid = 0xFF,
}

/// <summary>
/// 调色板的一项（已应用 PGS 解码规则）：
/// 索引 0xFF 恒为全透明（不论文件里的 T 值）；T &lt; 14 的项按全黑处理（避免缩放映像出现灰边）。
/// </summary>
public sealed class PgsPaletteEntry
{
    public byte Index { get; init; }

    /// <summary>亮度（应用低 alpha 黑化规则后的值）。</summary>
    public byte Y { get; init; }

    public byte Cr { get; init; }

    public byte Cb { get; init; }

    /// <summary>有效 alpha：索引 0xFF 恒为 0；其余等于文件里的 T 值。</summary>
    public byte T { get; init; }

    /// <summary>全透明：索引 0xFF，或 T = 0。</summary>
    public bool IsTransparent { get; init; }

    /// <summary>T &lt; 14：颜色按全黑处理（0x000000）。</summary>
    public bool IsBlack { get; init; }

    /// <summary>按 BT.709（limited range）换算出的 RGB；黑化项为 0x000000。</summary>
    public int Rgb { get; init; }
}

/// <summary>一个 PDS 解析出来的 256 项调色板（按 PGS 解码规则修正过透明度/黑边）。</summary>
public sealed class PgsPalette
{
    /// <summary>调色板项数（PGS 固定 256）。</summary>
    public const int EntryCount = 256;

    private readonly PgsPaletteEntry[] _entries;

    public int PaletteId { get; }

    /// <summary>PDS 里的 palette version（每次调色板变化递增）。</summary>
    public int Version { get; }

    public IReadOnlyList<PgsPaletteEntry> Entries => _entries;

    internal PgsPalette(int paletteId, int version, PgsPaletteEntry[] entries)
    {
        PaletteId = paletteId;
        Version = version;
        _entries = entries;
    }

    /// <summary>取一项；越界索引按 0xFF 透明项处理。</summary>
    public PgsPaletteEntry GetEntry(int index) =>
        index >= 0 && index < EntryCount ? _entries[index] : PgsReader.TransparentEntry;

    internal PgsPaletteEntry[] CloneEntries() => (PgsPaletteEntry[])_entries.Clone();
}

/// <summary>一个拼接完成的 ODS 对象（分片按 object_id + seq 归并）。</summary>
public sealed class PgsObject
{
    public int ObjectId { get; init; }

    public int Version { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>首片里声明的 object_data_length（只记录，不用于完整性判定；不同工具口径不一致）。</summary>
    public int DeclaredDataLength { get; init; }

    /// <summary>首片与末片都收到 = 完整。</summary>
    public bool IsComplete { get; init; }

    /// <summary>分片数（单段对象为 1）。</summary>
    public int FragmentCount { get; init; }

    /// <summary>按 seq 拼接后的 RLE 位图数据；单段对象就是该段数据。</summary>
    public byte[] ImageData { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// 一个显示集：PCS（0x16）开头、END（0x80）结尾，中间可能带 WDS/PDS/ODS。
/// 由 <see cref="PgsReader.Read"/> / <see cref="PgsReader.ReadDisplaySets(string, out List{string})"/> 产出。
/// </summary>
public sealed class PgsDisplaySet
{
    /// <summary>显示集首段（PCS）的 PTS，90kHz。</summary>
    public long Pts { get; init; }

    /// <summary>PCS 在原始 segment 列表里的下标（0 起）。</summary>
    public int PcsSegmentIndex { get; init; }

    /// <summary>本显示集全部段（PCS … END，按文件顺序）。</summary>
    public List<PgsSegment> Segments { get; init; } = new();

    public int PaletteId { get; init; } = -1;

    public int PaletteVersion { get; init; } = -1;

    public PgsCompositionState CompositionState { get; init; } = PgsCompositionState.Invalid;

    public bool IsEpochStart => CompositionState == PgsCompositionState.EpochStart;

    /// <summary>PCS 的 palette_update_flag（0x80）。</summary>
    public bool IsPaletteUpdate { get; init; }

    /// <summary>只有 PCS+PDS、没有 ODS 的纯调色板更新显示集（淡入淡出的一帧）。</summary>
    public bool IsPaletteUpdateOnly { get; init; }

    /// <summary>本显示集里是否出现 ODS（可能有多个分片）。</summary>
    public bool HasOds { get; init; }

    /// <summary>本显示集里是否出现 PDS。</summary>
    public bool HasPaletteData { get; init; }

    /// <summary>PCS 里引用的 object_id（按 composition_object 顺序）。</summary>
    public List<int> ObjectIds { get; init; } = new();

    /// <summary>本显示集内拼接完成的 ODS 对象（跨显示集延续的分片只在本集完成时出现在这里）。</summary>
    public List<PgsObject> Objects { get; init; } = new();

    /// <summary>本显示集生效的调色板（PDS 解析结果，已应用 0xFF 透明 / T&lt;14 黑化规则）；没有则为 null。</summary>
    public PgsPalette? Palette { get; init; }

    /// <summary>本显示集相关的警告（同时会汇总到 PgsDocument.Warnings）。</summary>
    public List<string> Warnings { get; init; } = new();

    public long FirstPts => Pts;

    public int SegmentCount => Segments.Count;

    public int FirstObjectId => ObjectIds.Count > 0 ? ObjectIds[0] : -1;
}

/// <summary>一个 SUP 文件的容错解析结果：原始段 + 显示集 + 警告。</summary>
public sealed class PgsDocument
{
    public string Path { get; init; } = "";

    public List<PgsSegment> Segments { get; init; } = new();

    public List<PgsDisplaySet> DisplaySets { get; init; } = new();

    public List<string> Warnings { get; init; } = new();

    public int SegmentCount => Segments.Count;

    public int DisplaySetCount => DisplaySets.Count;

    /// <summary>有 ODS 的显示集数。</summary>
    public int OdsDisplaySetCount => DisplaySets.Count(s => s.HasOds);

    /// <summary>纯调色板更新（PCS+PDS，无 ODS）的显示集数。</summary>
    public int PaletteUpdateOnlyCount => DisplaySets.Count(s => s.IsPaletteUpdateOnly);
}

/// <summary>
/// 把 .sup 拆成与 BD 原盘一致的粒度：一段一个 PES。
///
/// 本文件另提供结构化解析（<see cref="Read"/> / <see cref="ReadDisplaySets(string, out List{string})"/>）：
/// 按 PCS…END 切显示集，解析调色板（0xFF 恒透明、T&lt;14 黑化）与 ODS 分片（object_id + seq 拼接），
/// 对不规范但能播的 SUP 只记 warning 不抛异常。规则来源见 docs/pgs-rules.md
/// （移植自 SubtitleEdit libse/BluRaySup，Apache-2.0）。
/// </summary>
public static class PgsReader
{
    public const byte TypePds = 0x14;
    public const byte TypeOds = 0x15;
    public const byte TypePcs = 0x16;
    public const byte TypeWds = 0x17;
    public const byte TypeEnd = 0x80;

    /// <summary>SUP 记录头长度：PG(2) + PTS(4) + DTS(4) + type(1) + size(2)。</summary>
    private const int HeaderSize = 13;

    /// <summary>SubtitleEdit 的 AlphaCrop：T 低于该值的颜色按全黑处理，避免缩放后出现灰边。</summary>
    private const int AlphaCrop = 14;

    /// <summary>全透明项（索引 0xFF 强制使用它；Y/Cb/Cr 取 limited-range 黑）。</summary>
    internal static readonly PgsPaletteEntry TransparentEntry = CreateTransparentEntry(0xFF);

    private static PgsPaletteEntry CreateTransparentEntry(byte index) => new()
    {
        Index = index,
        Y = 16,
        Cr = 128,
        Cb = 128,
        T = 0,
        IsTransparent = true,
        IsBlack = true,
        Rgb = 0x000000,
    };

    // ================================================================ 兼容入口（行为保持不变）

    /// <summary>把 .sup 拆成与 BD 原盘一致的粒度：一段一个 PES。</summary>
    public static List<PgsSegment> ReadSegments(string supPath, long maxPts = long.MaxValue)
    {
        var b = File.ReadAllBytes(supPath);
        var list = new List<PgsSegment>();

        int p = 0;
        while (p + 13 <= b.Length)
        {
            if (b[p] != 0x50 || b[p + 1] != 0x47) break;

            long pts = ((long)b[p + 2] << 24) | ((long)b[p + 3] << 16) | ((long)b[p + 4] << 8) | b[p + 5];
            long dts = ((long)b[p + 6] << 24) | ((long)b[p + 7] << 16) | ((long)b[p + 8] << 8) | b[p + 9];
            byte type = b[p + 10];
            int size = (b[p + 11] << 8) | b[p + 12];
            int data = p + 13;
            if (data + size > b.Length) break;

            var seg = new byte[3 + size];
            seg[0] = type;
            seg[1] = (byte)(size >> 8);
            seg[2] = (byte)(size & 0xFF);
            Array.Copy(b, data, seg, 3, size);

            if (pts <= maxPts) list.Add(new PgsSegment { Pts = pts, Dts = dts, Bytes = seg });

            p = data + size;
        }

        return list;
    }

    // ================================================================ 结构化解析入口

    /// <summary>
    /// 容错解析整个 SUP：段长度不符 / 缺 END / ODS 分片不完整等都折算成 warning，不抛异常。
    /// 文件读不了时返回空结果并在 Warnings 里说明。
    /// </summary>
    public static PgsDocument Read(string supPath)
    {
        var doc = new PgsDocument { Path = supPath };
        try
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(supPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                         or ArgumentException or NotSupportedException)
            {
                doc.Warnings.Add("读取失败：" + ex.Message);
                return doc;
            }

            var segments = ParseSegments(bytes, doc.Warnings);
            doc.Segments.AddRange(segments);
            doc.DisplaySets.AddRange(BuildDisplaySets(segments, doc.Warnings));
        }
        catch (Exception ex)
        {
            doc.Warnings.Add("解析失败：" + ex.Message);
        }

        return doc;
    }

    /// <summary>容错解析并返回显示集；警告写入 <paramref name="warnings"/>。</summary>
    public static List<PgsDisplaySet> ReadDisplaySets(string supPath, out List<string> warnings)
    {
        var doc = Read(supPath);
        warnings = doc.Warnings;
        return doc.DisplaySets;
    }

    /// <summary>
    /// 从内存字节容错解析显示集。<paramref name="mergeFadeDisplaySets"/> = true 时会把连续
    /// “同 object_id 且只改调色板”的淡入淡出显示集合并成保留最后一个（默认关闭，保持逐字节兼容）。
    /// </summary>
    public static List<PgsDisplaySet> ReadDisplaySets(byte[] supBytes, out List<string> warnings,
        bool mergeFadeDisplaySets = false)
    {
        warnings = new List<string>();
        var segments = ParseSegments(supBytes ?? Array.Empty<byte>(), warnings);
        var sets = BuildDisplaySets(segments, warnings);
        if (mergeFadeDisplaySets)
        {
            sets = MergeFadeDisplaySets(sets, out int removed);
            if (removed > 0)
                warnings.Add($"已合并淡入淡出显示集 {removed} 个（保留每组最后一帧）");
        }
        return sets;
    }

    // ================================================================ 段级解析（容错 / 严格）

    /// <summary>
    /// 容错拆段：PG 标记缺失、尾部不足 13 字节、len 字段越界都记 warning。
    /// len 越界时按实际能读到的字节截断（不抛异常）。
    /// </summary>
    private static List<PgsSegment> ParseSegments(byte[] bytes, List<string> warnings)
    {
        var list = new List<PgsSegment>();
        if (bytes.Length == 0)
        {
            warnings.Add("文件为空");
            return list;
        }

        int p = 0;
        while (p < bytes.Length)
        {
            if (p + HeaderSize > bytes.Length)
            {
                warnings.Add($"偏移 {p} 处剩余 {bytes.Length - p} 字节，不足一个 SUP 记录头（{HeaderSize} 字节），已忽略尾部");
                break;
            }

            if (bytes[p] != 0x50 || bytes[p + 1] != 0x47)
            {
                warnings.Add($"偏移 {p} 处不是 PG 标记（0x{bytes[p]:X2} 0x{bytes[p + 1]:X2}），停止解析（其余 {bytes.Length - p} 字节未处理）");
                break;
            }

            long pts = ((long)bytes[p + 2] << 24) | ((long)bytes[p + 3] << 16) | ((long)bytes[p + 4] << 8) | bytes[p + 5];
            long dts = ((long)bytes[p + 6] << 24) | ((long)bytes[p + 7] << 16) | ((long)bytes[p + 8] << 8) | bytes[p + 9];
            byte type = bytes[p + 10];
            int declared = (bytes[p + 11] << 8) | bytes[p + 12];
            int dataStart = p + HeaderSize;
            int available = bytes.Length - dataStart;

            int actual = declared;
            if (declared > available)
            {
                actual = Math.Max(0, available);
                warnings.Add($"偏移 {p} 处段长度 {declared} 超出文件剩余 {available} 字节，按实际可读 {actual} 字节截断处理");
            }

            if (actual > 0 || declared == 0)
            {
                var segment = new byte[3 + actual];
                segment[0] = type;
                segment[1] = (byte)(actual >> 8);
                segment[2] = (byte)(actual & 0xFF);
                if (actual > 0) Array.Copy(bytes, dataStart, segment, 3, actual);
                list.Add(new PgsSegment { Pts = pts, Dts = dts, Bytes = segment });
            }

            if (actual != declared) break;   // 截断后无法可靠继续定位下一条记录
            p = dataStart + declared;
        }

        if (list.Count == 0)
            warnings.Add("没有解析出任何 PGS 段（可能不是 PGS 字幕，或记录头全部损坏）");

        return list;
    }

    /// <summary>
    /// 严格拆段：结构问题直接抛异常（SupShift 写文件前用，保证不产出半成品）。
    /// 与旧实现逐字节等价，错误文案保持一致。
    /// </summary>
    internal static List<PgsSegment> ParseSegmentsStrict(byte[] bytes, string role)
    {
        var list = new List<PgsSegment>();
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

            list.Add(new PgsSegment { Pts = pts, Dts = dts, Bytes = segment });
            p += HeaderSize + size;
        }

        if (list.Count == 0) throw new InvalidDataException($"{role} SUP 里没有可解析的段（空文件）");
        return list;
    }

    /// <summary>
    /// 严格切显示集：必须以 PCS 开头、END 收尾，否则抛异常（SupShift 沿用旧行为）。
    /// </summary>
    internal static List<PgsDisplaySet> BuildDisplaySetsStrict(List<PgsSegment> segments, string role)
    {
        var sets = new List<PgsDisplaySet>();
        List<PgsSegment>? current = null;
        int pcsIndex = -1;
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (current == null)
            {
                if (seg.Type != TypePcs)
                    throw new InvalidDataException(
                        $"显示集必须以 PCS（0x16）开头，但遇到 0x{seg.Type:X2}（偏移段 PTS={seg.Pts}）");
                current = new List<PgsSegment>();
                pcsIndex = i;
            }
            else if (seg.Type == TypePcs)
            {
                throw new InvalidDataException(
                    $"上一个显示集缺少 END（0x80）就出现新的 PCS（PTS={seg.Pts}），显示集结构不完整");
            }

            current.Add(seg);
            if (seg.Type == TypeEnd)
            {
                sets.Add(new PgsDisplaySet
                {
                    Pts = current[0].Pts,
                    PcsSegmentIndex = pcsIndex,
                    Segments = current,
                });
                current = null;
            }
        }

        if (current != null)
            throw new InvalidDataException("最后一个显示集缺少 END（0x80），显示集结构不完整");
        return sets;
    }

    // ================================================================ 显示集切组 + 调色板/ODS 分析（容错）

    /// <summary>一个正在拼接的 ODS 对象。</summary>
    private sealed class ObjectAssembly
    {
        public int ObjectId;
        public int Version;
        public int Width;
        public int Height;
        public int DeclaredLength;
        public List<ObjectFragment> Fragments = new();

        public PgsObject Build()
        {
            // 按 seq 升序拼接（稳定排序：seq 相同保持到达顺序，零售盘常见首片/末片 seq 都是 0）
            var ordered = Fragments.OrderBy(f => f.Seq).ToList();
            int total = 0;
            foreach (var f in ordered) total += f.Data.Length;
            var image = new byte[total];
            int offset = 0;
            foreach (var f in ordered)
            {
                Buffer.BlockCopy(f.Data, 0, image, offset, f.Data.Length);
                offset += f.Data.Length;
            }

            return new PgsObject
            {
                ObjectId = ObjectId,
                Version = Version,
                Width = Width,
                Height = Height,
                DeclaredDataLength = DeclaredLength,
                IsComplete = true,
                FragmentCount = ordered.Count,
                ImageData = image,
            };
        }
    }

    private sealed class ObjectFragment
    {
        public int Seq;
        public byte[] Data = Array.Empty<byte>();
    }

    private struct PcsInfo
    {
        public bool Valid;
        public int Width;
        public int Height;
        public int FrameRateIndex;
        public int CompositionNumber;
        public PgsCompositionState CompositionState;
        public bool PaletteUpdate;
        public int PaletteId;
        public List<int>? ObjectIds;
    }

    private static List<PgsDisplaySet> BuildDisplaySets(List<PgsSegment> segments, List<string> warnings)
    {
        var sets = new List<PgsDisplaySet>();
        var palettes = new Dictionary<int, PgsPalette>();
        var completedObjects = new Dictionary<int, PgsObject>();
        var pendingObjects = new Dictionary<int, ObjectAssembly>();

        List<PgsSegment>? segs = null;
        long pts = 0;
        int pcsIndex = -1;
        PcsInfo pcs = default;
        var setWarnings = new List<string>();
        bool hasOds = false;
        bool hasPds = false;
        bool warnedUnknown = false;
        var objectsInSet = new List<PgsObject>();
        var startedInSet = new HashSet<int>();

        void Warn(string message)
        {
            setWarnings.Add(message);
            warnings.Add(message);
        }

        void Finish()
        {
            if (segs == null)
            {
                return;
            }

            // PCS 引用的对象必须已经拼接完成；PaletteUpdate 组按规则 3 跳过 ODS 相关校验。
            if (pcs.Valid && !pcs.PaletteUpdate && pcs.ObjectIds != null)
            {
                foreach (int id in pcs.ObjectIds)
                {
                    if (completedObjects.ContainsKey(id)) continue;
                    if (pendingObjects.Remove(id))
                    {
                        startedInSet.Remove(id);
                        Warn($"PCS 引用的 ODS 对象 {id} 分片不完整（缺 last_in_seq），已丢弃");
                    }
                    else
                    {
                        Warn($"PCS 引用的 ODS 对象 {id} 没有任何可用的对象数据");
                    }
                }
            }

            // 本显示集内开始但没收到末片的对象：丢弃而不是让状态机带着半截数据继续。
            if (startedInSet.Count > 0)
            {
                foreach (int id in startedInSet.ToArray())
                {
                    if (pendingObjects.Remove(id))
                        Warn($"ODS 对象 {id} 分片不完整（缺 last_in_seq），已丢弃");
                }
                startedInSet.Clear();
            }

            PgsPalette? palette = null;
            if (pcs.Valid && pcs.PaletteId >= 0) palettes.TryGetValue(pcs.PaletteId, out palette);

            var set = new PgsDisplaySet
            {
                Pts = pts,
                PcsSegmentIndex = pcsIndex,
                Segments = segs,
                PaletteId = pcs.Valid ? pcs.PaletteId : -1,
                PaletteVersion = palette?.Version ?? -1,
                CompositionState = pcs.Valid ? pcs.CompositionState : PgsCompositionState.Invalid,
                IsPaletteUpdate = pcs.Valid && pcs.PaletteUpdate,
                IsPaletteUpdateOnly = pcs.Valid && pcs.PaletteUpdate && !hasOds,
                HasOds = hasOds,
                HasPaletteData = hasPds,
                ObjectIds = pcs.Valid && pcs.ObjectIds != null ? new List<int>(pcs.ObjectIds) : new List<int>(),
                Objects = new List<PgsObject>(objectsInSet),
                Palette = palette,
                Warnings = setWarnings,
            };
            sets.Add(set);

            // 重置当前显示集状态
            segs = null;
            pcs = default;
            setWarnings = new List<string>();
            hasOds = hasPds = warnedUnknown = false;
            objectsInSet = new List<PgsObject>();
            startedInSet.Clear();
        }

        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            byte type = seg.Type;

            if (type == TypePcs)
            {
                if (segs != null)
                {
                    Warn($"显示集在 END 之前出现下一个 PCS（PTS={seg.Pts}），按实际段收尾");
                    Finish();
                }

                segs = new List<PgsSegment>();
                pts = seg.Pts;
                pcsIndex = i;
                pcs = ParsePcs(seg.Payload, setWarnings);
                if (!pcs.Valid)
                {
                    string message = $"段 #{i + 1}（PTS={seg.Pts}）的 PCS 载荷只有 {seg.Payload.Length} 字节，按未知显示集处理";
                    setWarnings.Add(message);
                    warnings.Add(message);
                }

                // 规则 2：EpochStart 且不是 palette update（新 epoch 的首个显示集）时清空调色板与对象表，
                // 避免上一个 epoch 的调色板/对象残留被误用。
                if (pcs.Valid && pcs.CompositionState == PgsCompositionState.EpochStart && !pcs.PaletteUpdate)
                {
                    palettes.Clear();
                    completedObjects.Clear();
                    if (pendingObjects.Count > 0)
                    {
                        string message = $"EpochStart 时有 {pendingObjects.Count} 个 ODS 对象分片未完成，已丢弃";
                        setWarnings.Add(message);
                        warnings.Add(message);
                        pendingObjects.Clear();
                    }
                }

                segs.Add(seg);
                continue;
            }

            if (type == TypeEnd)
            {
                if (segs == null)
                {
                    warnings.Add($"段 #{i + 1}（PTS={seg.Pts}）是孤立的 END（前面没有 PCS），已忽略");
                    continue;
                }
                segs.Add(seg);
                Finish();
                continue;
            }

            if (segs == null)
            {
                warnings.Add($"段 #{i + 1}（PTS={seg.Pts}、类型 0x{type:X2}）出现在 PCS 之前，已忽略");
                continue;
            }

            segs.Add(seg);
            switch (type)
            {
                case TypePds:
                    hasPds = true;
                    ProcessPds(seg, pcs, palettes, setWarnings, warnings);
                    break;
                case TypeOds:
                    hasOds = true;
                    ProcessOds(seg, completedObjects, pendingObjects, objectsInSet, startedInSet, setWarnings, warnings);
                    break;
                case TypeWds:
                    break;
                default:
                    if (!warnedUnknown)
                    {
                        warnedUnknown = true;
                        Warn($"显示集内出现未知段类型 0x{type:X2}（已忽略）");
                    }
                    break;
            }
        }

        if (segs != null)
        {
            Warn("文件结束时最后一个显示集缺少 END（0x80），按实际段收尾");
            Finish();
        }

        return sets;
    }

    /// <summary>解析 PCS 载荷（11 字节固定头 + 8 字节/对象）；太短只记 warning。</summary>
    private static PcsInfo ParsePcs(ReadOnlySpan<byte> data, List<string> setWarnings)
    {
        var info = new PcsInfo
        {
            PaletteId = -1,
            CompositionState = PgsCompositionState.Invalid,
            ObjectIds = new List<int>(),
        };
        if (data.Length < 11)
        {
            return info;
        }

        info.Valid = true;
        info.Width = (data[0] << 8) | data[1];
        info.Height = (data[2] << 8) | data[3];
        info.FrameRateIndex = data[4] >> 4;
        info.CompositionNumber = (data[5] << 8) | data[6];
        info.CompositionState = (data[7] & 0xC0) switch
        {
            0x00 => PgsCompositionState.Normal,
            0x40 => PgsCompositionState.AcquisitionPoint,
            0x80 => PgsCompositionState.EpochStart,
            0xC0 => PgsCompositionState.EpochContinue,
            _ => PgsCompositionState.Invalid,
        };
        info.PaletteUpdate = (data[8] & 0x80) != 0;
        info.PaletteId = data[9];

        int declared = data[10];
        int available = (data.Length - 11) / 8;
        int count = Math.Min(declared, available);
        if (declared > available)
            setWarnings.Add($"PCS 声明 {declared} 个 composition_object，载荷只够 {available} 个（按 {count} 个解析）");

        for (int k = 0; k < count; k++)
        {
            int offset = 11 + k * 8;
            int objectId = (data[offset] << 8) | data[offset + 1];
            info.ObjectIds.Add(objectId);
        }

        return info;
    }

    /// <summary>解析 PDS 并更新对应 palette_id 的调色板；应用 0xFF 透明与 T&lt;14 黑化规则。</summary>
    private static void ProcessPds(PgsSegment seg, PcsInfo pcs, Dictionary<int, PgsPalette> palettes,
        List<string> setWarnings, List<string> warnings)
    {
        var data = seg.Payload;
        if (data.Length < 2)
        {
            string message = $"PTS={seg.Pts} 的 PDS 载荷只有 {data.Length} 字节（不足 palette_id+version），已忽略";
            setWarnings.Add(message);
            warnings.Add(message);
            return;
        }

        int paletteId = data[0];
        int version = data[1];
        int payload = data.Length - 2;
        int entryCount = payload / 5;
        if (payload % 5 != 0)
        {
            string message = $"PTS={seg.Pts} 的 PDS（palette {paletteId}）载荷 {payload} 字节不是 2+5N，按 {entryCount} 项解析";
            setWarnings.Add(message);
            warnings.Add(message);
        }
        if (entryCount > PgsPalette.EntryCount)
        {
            string message = $"PTS={seg.Pts} 的 PDS（palette {paletteId}）声明 {entryCount} 项，超过 256，只解析前 256 项";
            setWarnings.Add(message);
            warnings.Add(message);
            entryCount = PgsPalette.EntryCount;
        }

        // 调色板状态按 palette_id 在显示集之间延续；EpochStart 已把整表清空。
        PgsPalette? previous = palettes.TryGetValue(paletteId, out var old) ? old : null;
        var entries = new PgsPaletteEntry[PgsPalette.EntryCount];
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i] = previous?.GetEntry(i) ?? CreateTransparentEntry((byte)i);
        }

        for (int i = 0; i < entryCount; i++)
        {
            int offset = 2 + i * 5;
            int index = data[offset];
            int y = data[offset + 1];
            int cr = data[offset + 2];
            int cb = data[offset + 3];
            int alpha = data[offset + 4];
            entries[index & 0xFF] = MakePaletteEntry((byte)index, y, cr, cb, alpha);
        }

        // 规则 1：调色板索引 0xFF 恒为全透明，不论文件里的 T 值。
        entries[PgsPalette.EntryCount - 1] = TransparentEntry;
        palettes[paletteId] = new PgsPalette(paletteId, version, entries);
    }

    /// <summary>按 SubtitleEdit 的规则生成调色板项：T&lt;14 的颜色按全黑，T=0 透明。</summary>
    private static PgsPaletteEntry MakePaletteEntry(byte index, int y, int cr, int cb, int alpha)
    {
        bool black = alpha < AlphaCrop;
        if (black)
        {
            // limited-range 黑（Y=16, Cb=Cr=128），避免透明像素参与缩放时产生灰边
            y = 16;
            cr = 128;
            cb = 128;
        }

        return new PgsPaletteEntry
        {
            Index = index,
            Y = (byte)y,
            Cr = (byte)cr,
            Cb = (byte)cb,
            T = (byte)alpha,
            IsTransparent = alpha == 0,
            IsBlack = black,
            Rgb = black ? 0x000000 : YCbCrToRgb(y, cr, cb),
        };
    }

    /// <summary>YCbCr(BT.709 limited range) → RGB，与 SubtitleEdit 的换算口径一致。</summary>
    private static int YCbCrToRgb(int y, int cr, int cb)
    {
        double yf = (y - 16) * 1.164383562;
        double cbF = cb - 128;
        double crF = cr - 128;
        double r = yf + 1.792741071 * crF;
        double g = yf - 0.5329093286 * crF - 0.2132486143 * cbF;
        double b = yf + 2.112401786 * cbF;

        static int Clamp(double v)
        {
            int i = (int)Math.Round(v, MidpointRounding.AwayFromZero);
            return i < 0 ? 0 : i > 255 ? 255 : i;
        }

        return (Clamp(r) << 16) | (Clamp(g) << 8) | Clamp(b);
    }

    /// <summary>解析 ODS：按 object_id 累积分片，first/last 标志齐了才拼成对象。</summary>
    private static void ProcessOds(PgsSegment seg, Dictionary<int, PgsObject> completedObjects,
        Dictionary<int, ObjectAssembly> pendingObjects, List<PgsObject> objectsInSet,
        HashSet<int> startedInSet, List<string> setWarnings, List<string> warnings)
    {
        void Warn(string message)
        {
            setWarnings.Add(message);
            warnings.Add(message);
        }

        var data = seg.Payload;
        if (data.Length < 4)
        {
            Warn($"PTS={seg.Pts} 的 ODS 载荷只有 {data.Length} 字节（不足 object_id/version/seq），已忽略");
            return;
        }

        int objectId = (data[0] << 8) | data[1];
        int version = data[2];
        int flags = data[3];
        bool first = (flags & 0x80) != 0;
        bool last = (flags & 0x40) != 0;
        int seq = flags & 0x3F;

        void Complete(ObjectAssembly assembly)
        {
            var obj = assembly.Build();
            completedObjects[obj.ObjectId] = obj;
            objectsInSet.Add(obj);
            startedInSet.Remove(obj.ObjectId);
        }

        if (first)
        {
            if (data.Length < 11)
            {
                Warn($"PTS={seg.Pts} 的 ODS 首片（对象 {objectId}）载荷只有 {data.Length} 字节（不足 11 字节头），已忽略");
                return;
            }

            int declared = (data[4] << 16) | (data[5] << 8) | data[6];
            int width = (data[7] << 8) | data[8];
            int height = (data[9] << 8) | data[10];

            if (pendingObjects.Remove(objectId, out _))
            {
                Warn($"对象 {objectId} 上一组首片未收到 last_in_seq 就出现新首片，旧分片已丢弃");
            }

            var assembly = new ObjectAssembly
            {
                ObjectId = objectId,
                Version = version,
                Width = width,
                Height = height,
                DeclaredLength = declared,
            };
            assembly.Fragments.Add(new ObjectFragment
            {
                Seq = seq,
                Data = data.Slice(11).ToArray(),
            });

            if (last)
            {
                Complete(assembly);
            }
            else
            {
                pendingObjects[objectId] = assembly;
                startedInSet.Add(objectId);
            }
            return;
        }

        if (!pendingObjects.TryGetValue(objectId, out var current))
        {
            Warn($"对象 {objectId} 的 ODS 续片（seq {seq}）缺少首片，已丢弃该分片");
            return;
        }

        if (current.Version != version)
        {
            Warn($"对象 {objectId} 的续片版本 {version} 与首片版本 {current.Version} 不一致，已丢弃该分片");
            return;
        }

        current.Fragments.Add(new ObjectFragment
        {
            Seq = seq,
            Data = data.Slice(4).ToArray(),
        });

        if (last)
        {
            pendingObjects.Remove(objectId);
            Complete(current);
        }
    }

    // ================================================================ 淡入淡出显示集合并（规则 5）

    /// <summary>
    /// 把连续“引用同一组 object_id、只改调色板”的淡入淡出显示集合并成保留最后一个。
    /// 这不是默认行为：<c>--sup-shift</c> 为保持既有输出逐字节不变默认不合并，需要时显式调用。
    /// </summary>
    /// <returns>合并后的新列表；<paramref name="removedCount"/> 为被移除的显示集数。</returns>
    public static List<PgsDisplaySet> MergeFadeDisplaySets(IReadOnlyList<PgsDisplaySet> sets, out int removedCount)
    {
        removedCount = 0;
        var result = new List<PgsDisplaySet>(sets.Count);
        int i = 0;
        while (i < sets.Count)
        {
            if (!IsFadeCandidate(sets[i]))
            {
                result.Add(sets[i]);
                i++;
                continue;
            }

            int end = i;
            while (end + 1 < sets.Count && IsFadeCandidate(sets[end + 1]) &&
                   SameObjectIds(sets[end], sets[end + 1]))
            {
                end++;
            }

            result.Add(sets[end]);   // 同一淡入淡出组保留最后一帧（最终调色板）
            removedCount += end - i;
            i = end + 1;
        }

        return result;
    }

    private static bool IsFadeCandidate(PgsDisplaySet set) =>
        set.IsPaletteUpdateOnly && set.ObjectIds.Count > 0;

    private static bool SameObjectIds(PgsDisplaySet a, PgsDisplaySet b)
    {
        if (a.ObjectIds.Count != b.ObjectIds.Count) return false;
        for (int i = 0; i < a.ObjectIds.Count; i++)
        {
            if (a.ObjectIds[i] != b.ObjectIds[i]) return false;
        }
        return true;
    }
}
