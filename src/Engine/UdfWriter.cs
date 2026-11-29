using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>UDF 2.50（蓝光）镜像自写器的选项。</summary>
public sealed class UdfWriteOptions
{
    /// <summary>卷标（写入 PVD / LVD / IUVD / FSD 的卷标识）。空或全控制字符时用 BDROM。</summary>
    public string VolumeId { get; init; } = "BDROM";

    /// <summary>
    /// 可复现：时间戳固定 2020-01-01T00:00:00Z、卷序列号固定、不调用 localtime()/随机数。
    /// 同一源目录两次生成的镜像逐字节相同（本自检用例会验证这一点）。
    /// </summary>
    public bool Deterministic { get; init; } = true;

    /// <summary>逻辑块大小。蓝光只支持 2048，传其它值会抛 NotSupportedException。</summary>
    public int BlockSize { get; init; } = 2048;

    /// <summary>
    /// 单个 extent 的最大字节数（默认 1 GiB - 2 KiB）。ECMA-167 的 extent 长度上限约 1 GiB，
    /// 大文件会被拆成多个连续 extent；单文件上限 117 个 long_ad（约 117 GiB）。
    /// </summary>
    public long MaxExtentBytes { get; init; } = 0x3FFFF800L;

    /// <summary>日志回调（每一行一条）。</summary>
    public Action<string>? Log { get; init; }

    /// <summary>进度回调：百分比 0..100 + 一行说明。</summary>
    public Action<int, string>? Progress { get; init; }

    /// <summary>取消令牌。</summary>
    public CancellationToken Token { get; init; }
}

/// <summary>UDF 镜像写出结果。</summary>
public sealed class UdfWriteResult
{
    /// <summary>镜像字节数（2048 的整数倍）。</summary>
    public long SizeBytes;

    /// <summary>写入的文件数（不含目录）。</summary>
    public int Files;

    /// <summary>写入的目录数（含根目录）。</summary>
    public int Directories;

    /// <summary>实际写入的卷标（可能被规范化/截断）。</summary>
    public string VolumeId = "";

    /// <summary>UDF 版本（2.50 即 0x0250）。</summary>
    public ushort UdfRevision = UdfWriter.UdfRevisionValue;

    /// <summary>写后自检的结论（回读音量/名字/大小、LVID、Metadata Mirror 等）。</summary>
    public string SelfCheck = "";

    /// <summary>警告（省略的结构 / 跳过的链接 / 名称截断等）。</summary>
    public List<string> Warnings = new();
}

/// <summary>
/// UDF 2.50 镜像自写器（蓝光 BDMV 成品目录 → ISO），不依赖 ImgBurn。
///
/// 写入的盘面结构（参考 blue-ray 规范与 tsMuxer/udfkit 的实测布局）：
/// <code>
///   0-15        全零
///   16-18       VRS：BEA01 / NSR03 / TEA01
///   32-47       主 VDS：PVD / IUVD("*UDF LV Info") / PD("+NSR03") /
///               LVD(Type1 + Type2=Metadata Partition Map) / USD / TD
///   48-63       备用 VDS（同一套，tag location 不同）
///   64-65       LVID（闭合）+ TD
///   256         AVDP #1（指向主 VDS 32 与卷尾备用 VDS）
///   P=257       分区块 0：Metadata File 的 Extended FE（文件类型 250）
///               分区块 1：Metadata Mirror File 的 Extended FE（文件类型 251）
///               分区块 32：Metadata File 本体（M 块，32 块分配/对齐单位）
///                 块 0 = File Set Descriptor，块 1 = TD
///                 随后：每个目录一个 FE + 该目录的 FID（根先，前序）
///                 随后：每个文件一个 FE
///               之后：文件数据（连续 extent，2048 对齐）
///               之后：Metadata Mirror（与 Metadata 逐字节相同，32 块对齐）
///   P+len       分区结束；N-256 处 AVDP #2
///   P+len+32    卷尾备用 VDS 副本（6 个描述符）
///   N-1         AVDP #3
/// </code>
///
/// 省略的结构（蓝光不需要，见 docs/deep-bluray-repos.md §9.2）：
/// VAT、ISO 9660 bridge、Metadata Bitmap（map 里填 0xFFFFFFFF）、Sparing Table、
/// Partition Header Descriptor（分区块 0/1 被 Metadata FE 占用，tsMuxer/udfkit 同样省略）。
/// </summary>
public static class UdfWriter
{
    // ---------------- UDF / ECMA-167 常量 ----------------

    /// <summary>UDF 2.50 版本号。</summary>
    public const ushort UdfRevisionValue = 0x0250;

    private const int SectorSize = 2048;
    /// <summary>分区起点（绝对逻辑块）。udfkit 用 257，tsMuxer/零售盘用 288，两者都被读通过。</summary>
    private const int PartitionStart = 257;
    private const int MainVdsSector = 32;
    private const int ReserveVdsSector = 48;
    private const int LvisSector = 64;
    private const int AnchorSector = 256;
    /// <summary>Metadata File 在分区内的起始块（32 = 64 KiB，Metadata 分配/对齐单位）。</summary>
    private const int MetaStart = 32;
    private const int MetaUnit = 32;
    /// <summary>卷尾保留扇区数：让 N-256 与 N-1 两个锚点都落在分区之外的空区。</summary>
    private const int TailSectors = 256;
    /// <summary>卷尾备用 VDS 相对分区结束的扇区偏移。</summary>
    private const int EndReserveVdsOffset = 32;

    private const ushort DescriptorVersion = 3;      // NSR03
    private const ushort TagPvd = 1;
    private const ushort TagAvdp = 2;
    private const ushort TagIuvd = 4;
    private const ushort TagPd = 5;
    private const ushort TagLvd = 6;
    private const ushort TagUsd = 7;
    private const ushort TagTd = 8;
    private const ushort TagLvid = 9;
    private const ushort TagFsd = 256;
    private const ushort TagFid = 257;
    private const ushort TagFe = 261;
    private const ushort TagEfe = 266;

    private const byte FileTypeDirectory = 4;
    private const byte FileTypeFile = 5;
    private const byte FileTypeMetadata = 250;
    private const byte FileTypeMetadataMirror = 251;

    // ICB 标志位（ECMA-167 4/14.6.8）：非可重定位 | 归档 | 连续 + AD 类型
    private const ushort IcbFlagsBase = 0x0010 | 0x0020 | 0x0200;
    private const ushort IcbAdShort = 0;
    private const ushort IcbAdLong = 1;

    private const uint PermFile = 0x1084;            // 只读：owner/group/other read
    private const uint PermDirectory = 0x14A5;       // 只读 + 目录 search
    private const uint UidNone = 0xFFFFFFFF;

    private const int FirstUniqueId = 16;            // UDF 3.2.1.1：1..15 保留
    private const int MaxLongAdsInFe = (SectorSize - 176) / 16;   // 117

    private const string DomainId = "*OSTA UDF Compliant";
    private const string LvInfoId = "*UDF LV Info";
    private const string MetadataPartitionId = "*UDF Metadata Partition";
    private const string ImplId = "*BDTool";

    private static readonly DateTimeOffset FixedTime = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // ================================================================ 入口

    /// <summary>
    /// 把目录写成 UDF 2.50 镜像（含 BD 必需的 Metadata Partition + Metadata Mirror）。
    /// 失败抛异常（调用方可据此回退 ImgBurn）；失败时不会留下半个 ISO。
    /// </summary>
    public static UdfWriteResult Write(string sourceDir, string dstIso, UdfWriteOptions? opt, Action<string>? log)
    {
        opt ??= new UdfWriteOptions();
        if (string.IsNullOrWhiteSpace(sourceDir)) throw new ArgumentException("源目录为空", nameof(sourceDir));
        if (string.IsNullOrWhiteSpace(dstIso)) throw new ArgumentException("输出路径为空", nameof(dstIso));
        if (opt.BlockSize != SectorSize)
            throw new NotSupportedException($"UDF 蓝光镜像只支持 2048 字节逻辑块（收到 {opt.BlockSize}）");
        if (opt.MaxExtentBytes <= 0 || opt.MaxExtentBytes % SectorSize != 0)
            throw new ArgumentOutOfRangeException(nameof(opt.MaxExtentBytes), "最大 extent 必须是 2048 的正整数倍");

        var sourceFull = Path.GetFullPath(sourceDir);
        if (!Directory.Exists(sourceFull)) throw new DirectoryNotFoundException($"源目录不存在：{sourceFull}");
        var dstFull = Path.GetFullPath(dstIso);
        if (!dstFull.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
            log?.Invoke("提示：输出文件扩展名不是 .iso");
        var dstDir = Path.GetDirectoryName(dstFull);
        if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

        var warnings = new List<string>();
        void L(string s)
        {
            try { opt.Log?.Invoke(s); } catch { /* 日志回调异常不影响写盘 */ }
            try { log?.Invoke(s); } catch { }
        }

        // 测试钩子：强制 UDF 后端失败，用于验证 IsoRunner 的 ImgBurn 回退路径（正常使用不会设置）。
        if (Environment.GetEnvironmentVariable("BDTOOL_UDF_FORCE_FAIL") == "1")
            throw new InvalidOperationException("BDTOOL_UDF_FORCE_FAIL=1：强制 UDF 后端失败（测试回退用）");

        var sw = Stopwatch.StartNew();
        try
        {
            var label = NormalizeLabel(opt.VolumeId);
            var date = opt.Deterministic ? FixedTime : DateTimeOffset.Now;
            var volumeSet = BuildVolumeSetIdentifier(label, date);
            L($"UDF 2.50 自写：源 {sourceFull}");
            L($"卷标 {label}  逻辑块 {SectorSize}  时间戳 {(opt.Deterministic ? "固定 2020-01-01T00:00:00Z（可复现）" : date.ToString("yyyy-MM-dd'T'HH:mm:sszzz"))}");

            // 1) 扫描目录树（按名字 ordinal 排序，保证可复现）
            var root = ScanTree(sourceFull, dstFull, warnings, L);
            var fileCount = 0;
            var dirCount = 0;
            long srcBytes = 0;
            foreach (var n in root.Walk())
            {
                if (n.IsDir) dirCount++;
                else { fileCount++; srcBytes += n.Size; }
            }
            L($"扫描：{fileCount} 个文件 / {dirCount} 个目录，共 {Gb(srcBytes)}");

            // 2) 规划块位置（目录/FE 在 metadata 区，文件数据在物理分区，连续分配）
            var lay = Plan(root, opt.MaxExtentBytes, warnings, L);
            if (lay.MetaBlocks > 256L * 1024 * 1024 / SectorSize)
                throw new InvalidDataException($"目录/文件条目过多：metadata 需要 {lay.MetaBlocks} 块（超过 256 MB），无法一次构建");
            L($"布局：metadata {lay.MetaBlocks} 块（{lay.MetaBlocks * 2} KiB）；"
              + $"文件区 {lay.DataEnd - lay.DataStart} 块（{Gb((lay.DataEnd - lay.DataStart) * (long)SectorSize)}）；"
              + $"metadata mirror @分区块 {lay.Mirror}；分区 {lay.PartitionLength} 块；镜像 {lay.TotalSectors} 块（{Gb(lay.TotalSectors * (long)SectorSize)}）");

            // 3) 结构说明 + 省略项说明（一次写进警告，便于报告）
            warnings.Add("Metadata Bitmap 未写入（metadata partition map 的 bitmap 位置填 0xFFFFFFFF，表示无 bitmap；"
                         + "与 tsMuxer / udfkit 一致，可靠性由 Metadata Mirror 冗余保证）");
            warnings.Add("Partition Header Descriptor / Space Bitmap 未写入（UDF 2.50 只读盘可省略；"
                         + "分区块 0/1 被 Metadata File / Mirror 的 Extended File Entry 占用，与 tsMuxer / udfkit 布局相同）");
            warnings.Add("VAT、ISO 9660 bridge、Sparing Table 未写入（蓝光只读盘不需要，tsMuxer / udfkit 也不写）");
            foreach (var w in warnings) L("⚠ " + w);

            // 4) 生成 VDS / LVID / AVDP / Metadata 区
            var head = BuildHeader(lay, label, volumeSet, date);
            var meta = BuildMetadata(root, lay, label, date);

            // 5) 写盘：头部 → metadata → 文件数据（流式）→ 对齐补零 → metadata mirror → 卷尾
            if (File.Exists(dstFull)) File.Delete(dstFull);
            using (var wc = new Writer(dstFull, lay.TotalSectors * (long)SectorSize, opt.Progress, opt.Token))
            {
                wc.Write(head);
                wc.Write(meta);
                foreach (var f in lay.Files)
                {
                    if (f.Size == 0) continue;
                    CopyFile(wc, f, opt.Token);
                    var pad = (int)(((f.Size + SectorSize - 1) / SectorSize) * SectorSize - f.Size);
                    if (pad > 0) wc.WriteZeros(pad);
                }
                long gap = (lay.Mirror - lay.DataEnd) * (long)SectorSize;
                if (gap < 0) throw new InvalidOperationException("内部错误：mirror 位置在文件数据之前");
                wc.WriteZeros(gap);
                wc.Write(meta);                       // Metadata Mirror：与 Metadata 逐字节相同
                wc.Write(BuildTail(lay, label, volumeSet, date));   // AVDP@N-256 / 卷尾备用 VDS / AVDP@N-1
                wc.Complete();
            }

            var size = new FileInfo(dstFull).Length;
            if (size != lay.TotalSectors * (long)SectorSize)
                throw new InvalidDataException($"内部错误：写入 {size} 字节，预期 {lay.TotalSectors * (long)SectorSize} 字节");
            L($"已写入 {Gb(size)}（{sw.Elapsed.TotalSeconds:F1}s）");

            // 6) 自检：用最小 UDF 读取器回读 PVD/LVD/FSD/每个 FE，对比文件名与大小
            L("UDF 自检：回读镜像结构…");
            var check = SelfCheck(dstFull, root, lay, label);
            L("自检通过：" + check);

            return new UdfWriteResult
            {
                SizeBytes = size,
                Files = fileCount,
                Directories = dirCount,
                VolumeId = label,
                UdfRevision = UdfRevisionValue,
                SelfCheck = check,
                Warnings = warnings,
            };
        }
        catch
        {
            TryDelete(dstFull);
            throw;
        }
    }

    // ================================================================ 目录树

    private sealed class Node
    {
        public string Name = "";
        public string FsPath = "";
        public string UdfPath = "";
        public bool IsDir;
        public long Size;
        public Node? Parent;
        public List<Node> Children = new();

        public int UniqueId;
        public long FeBlock;        // metadata 分区块号
        public int DirBytes;        // 目录数据字节数（含 FID 不跨块的对齐补零）
        public long DataBlock;      // 文件数据首块（物理分区块号）
        public List<Extent> Extents = new();

        public IEnumerable<Node> Walk()
        {
            yield return this;
            foreach (var c in Children)
                foreach (var n in c.Walk()) yield return n;
        }
    }

    private readonly record struct Extent(long Length, long Block);

    private sealed class Layout
    {
        public List<Node> Dirs = new();
        public List<Node> Files = new();
        public long MetaBlocks;
        public long DataStart;
        public long DataEnd;
        public long Mirror;
        public long PartitionLength;
        public long PartitionEnd;    // = PartitionStart + PartitionLength（分区结束后的第一个块）
        public long TotalSectors;
        public long NextUniqueId;
    }

    private static Node ScanTree(string rootDir, string dstIsoFull, List<string> warnings, Action<string> log)
    {
        var root = new Node { Name = "", FsPath = rootDir, UdfPath = "", IsDir = true };
        ScanDir(root, dstIsoFull, warnings);
        return root;

        static void ScanDir(Node parent, string dstIsoFull, List<string> warnings)
        {
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(parent.FsPath).ToList();
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"读取目录失败：{parent.FsPath}（{ex.Message}）");
            }
            entries.Sort((a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
            foreach (var e in entries)
            {
                var name = Path.GetFileName(e);
                FileAttributes attrs;
                try { attrs = File.GetAttributes(e); }
                catch (Exception ex) { throw new InvalidDataException($"读取文件属性失败：{e}（{ex.Message}）"); }

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        warnings.Add("跳过目录联接/符号链接：" + e);
                        continue;
                    }
                    var child = new Node
                    {
                        Name = name,
                        FsPath = e,
                        UdfPath = parent.UdfPath.Length == 0 ? "/" + name : parent.UdfPath + "/" + name,
                        IsDir = true,
                        Parent = parent,
                    };
                    parent.Children.Add(child);
                    ScanDir(child, dstIsoFull, warnings);
                }
                else if (File.Exists(e))
                {
                    var full = Path.GetFullPath(e);
                    if (string.Equals(full, dstIsoFull, StringComparison.OrdinalIgnoreCase))
                        continue;   // 输出镜像恰好在源目录里：跳过，避免自己写自己
                    long size;
                    try { size = new FileInfo(e).Length; }
                    catch (Exception ex) { throw new InvalidDataException($"读取文件大小失败：{e}（{ex.Message}）"); }
                    var cs0Len = Cs0(name).Length;
                    if (cs0Len > 255)
                        throw new InvalidDataException($"文件名过长，UDF 上限 255 字节 CS0：{name}");
                    parent.Children.Add(new Node
                    {
                        Name = name,
                        FsPath = e,
                        UdfPath = parent.UdfPath.Length == 0 ? "/" + name : parent.UdfPath + "/" + name,
                        IsDir = false,
                        Size = size,
                        Parent = parent,
                    });
                }
                else
                {
                    warnings.Add("跳过无法识别的文件系统项：" + e);
                }
            }
        }
    }

    // ================================================================ 布局规划

    private static Layout Plan(Node root, long maxExtentBytes, List<string> warnings, Action<string> log)
    {
        var lay = new Layout();
        foreach (var n in root.Walk())
        {
            if (n.IsDir) lay.Dirs.Add(n);
            else lay.Files.Add(n);
        }

        // metadata 文件内：块 0 FSD、块 1 TD，随后目录（FE+FID）前序，随后文件 FE
        long block = 2;
        var uid = FirstUniqueId;
        foreach (var d in lay.Dirs)
        {
            d.UniqueId = ReferenceEquals(d, root) ? 0 : uid++;
            d.DirBytes = ComputeDirBytes(d);
            d.FeBlock = block;
            block += 1 + DivCeil(d.DirBytes, SectorSize);
            if (block * SectorSize > int.MaxValue)
                throw new InvalidDataException("目录/文件条目过多，metadata 超过 2 GB");
        }
        foreach (var f in lay.Files)
        {
            f.UniqueId = uid++;
            f.FeBlock = block;
            block += 1;
            if (block * SectorSize > int.MaxValue)
                throw new InvalidDataException("目录/文件条目过多，metadata 超过 2 GB");
        }
        lay.NextUniqueId = uid;
        lay.MetaBlocks = AlignUp(block, MetaUnit);

        // 文件数据：物理分区内按树序连续分配，每个 extent 2048 对齐
        var pos = (long)MetaStart + lay.MetaBlocks;
        lay.DataStart = pos;
        foreach (var f in lay.Files)
        {
            if (f.Size == 0) { f.DataBlock = 0; continue; }
            f.DataBlock = pos;
            var remaining = f.Size;
            while (remaining > 0)
            {
                var chunk = Math.Min(remaining, maxExtentBytes);
                f.Extents.Add(new Extent(chunk, pos));
                pos += DivCeil(chunk, SectorSize);
                remaining -= chunk;
            }
            if (f.Extents.Count > MaxLongAdsInFe)
                throw new InvalidDataException(
                    $"文件 {f.UdfPath} 需要 {f.Extents.Count} 个 extent，超过单个 File Entry 的上限 {MaxLongAdsInFe} 个"
                    + $"（单 extent {maxExtentBytes / 1024 / 1024} MiB，单文件上限约 {MaxLongAdsInFe * (double)maxExtentBytes / 1024 / 1024 / 1024:F0} GiB）；"
                    + "请先在源目录里拆分该文件");
        }
        lay.DataEnd = pos;
        lay.Mirror = AlignUp(pos, MetaUnit);
        lay.PartitionLength = lay.Mirror + lay.MetaBlocks;
        lay.PartitionEnd = PartitionStart + lay.PartitionLength;
        lay.TotalSectors = lay.PartitionEnd + TailSectors;
        if (lay.DataEnd > lay.Mirror) throw new InvalidOperationException("内部错误：文件数据越过 mirror 起点");
        _ = warnings;
        _ = log;
        return lay;
    }

    private static int ComputeDirBytes(Node dir)
    {
        var off = PlaceFid(0, FidSize(null));      // 父目录 FID
        foreach (var c in dir.Children) off = PlaceFid(off, FidSize(c.Name));
        return off;
    }

    /// <summary>FID 不允许跨逻辑块；放不下就补零到下一块（读取器把全零/长度 0 视为块结束）。</summary>
    private static int PlaceFid(int off, int len)
    {
        var inBlock = off % SectorSize;
        if (inBlock + len > SectorSize) off += SectorSize - inBlock;
        return off + len;
    }

    private static int FidSize(string? name)
        => (38 + (name == null ? 0 : Cs0(name).Length) + 3) & ~3;

    // ================================================================ VDS / LVID / AVDP

    private static byte[] BuildHeader(Layout lay, string label, string volumeSet, DateTimeOffset date)
    {
        var head = new byte[(PartitionStart + MetaStart) * SectorSize];
        Put(head, 16, Vrs("BEA01"));
        Put(head, 17, Vrs("NSR03"));
        Put(head, 18, Vrs("TEA01"));

        // 主/备 VDS 各 6 个描述符（偏移 0..5）
        foreach (var baseSector in new[] { MainVdsSector, ReserveVdsSector })
        {
            Put(head, baseSector + 0, BuildPvd((uint)(baseSector + 0), label, volumeSet, date));
            Put(head, baseSector + 1, BuildIuvd((uint)(baseSector + 1), label, date));
            Put(head, baseSector + 2, BuildPartitionDescriptor((uint)(baseSector + 2), lay));
            Put(head, baseSector + 3, BuildLvd((uint)(baseSector + 3), label, date));
            Put(head, baseSector + 4, BuildUsd((uint)(baseSector + 4)));
            Put(head, baseSector + 5, BuildTd((uint)(baseSector + 5), 0));
        }

        // LVID + TD
        Put(head, LvisSector, BuildLvid(LvisSector, lay, date));
        Put(head, LvisSector + 1, BuildTd((uint)(LvisSector + 1), 0));

        // AVDP #1（256）：主 VDS 32，备用 VDS 在卷尾
        Put(head, AnchorSector, BuildAvdp(AnchorSector, MainVdsSector, lay.PartitionEnd + EndReserveVdsOffset));

        // 分区块 0/1：Metadata File / Mirror 的 Extended FE
        Put(head, PartitionStart, BuildMetadataFe(0, FileTypeMetadata, MetaStart, lay.MetaBlocks, date));
        Put(head, PartitionStart + 1, BuildMetadataFe(1, FileTypeMetadataMirror, lay.Mirror, lay.MetaBlocks, date));
        return head;
    }

    private static byte[] BuildTail(Layout lay, string label, string volumeSet, DateTimeOffset date)
    {
        // 分区结束后：AVDP@N-256（正好是分区后的第一块）、64 KiB 空、卷尾备用 VDS、空、AVDP@N-1
        var bytes = new List<byte[]>();
        var pe = lay.PartitionEnd;
        var reserve = pe + EndReserveVdsOffset;
        bytes.Add(Pad(BuildAvdp((uint)pe, MainVdsSector, (uint)reserve)));
        bytes.Add(new byte[(EndReserveVdsOffset - 1) * SectorSize]);   // AVDP 之后补 31 块，备用 VDS 落在 pe+32
        for (var i = 0; i < 6; i++)
        {
            var loc = (uint)(reserve + i);
            var d = i switch
            {
                0 => BuildPvd(loc, label, volumeSet, date),
                1 => BuildIuvd(loc, label, date),
                2 => BuildPartitionDescriptor(loc, lay),
                3 => BuildLvd(loc, label, date),
                4 => BuildUsd(loc),
                _ => BuildTd(loc, 0),
            };
            bytes.Add(Pad(d));
        }
        var lastAnchor = lay.TotalSectors - 1;
        var zerosBeforeAnchor = (int)(lastAnchor - (reserve + 6));
        if (zerosBeforeAnchor < 0) throw new InvalidOperationException("内部错误：卷尾保留区放不下备用 VDS");
        bytes.Add(new byte[zerosBeforeAnchor * SectorSize]);
        bytes.Add(Pad(BuildAvdp((uint)lastAnchor, MainVdsSector, (uint)reserve)));
        return Concat(bytes);
    }

    private static byte[] BuildPvd(uint location, string label, string volumeSet, DateTimeOffset date)
    {
        var b = new byte[512];
        WriteU32(b, 16, 0);                            // VolumeDescriptorSequenceNumber
        WriteU32(b, 20, 0);                            // PrimaryVolumeDescriptorNumber
        Copy(b, 24, DString(label, 32));               // VolumeIdentifier
        WriteU16(b, 56, 1);                            // VolumeSequenceNumber
        WriteU16(b, 58, 1);                            // MaximumVolumeSequenceNumber
        WriteU16(b, 60, 2);                            // InterchangeLevel
        WriteU16(b, 62, 2);                            // MaximumInterchangeLevel
        WriteU32(b, 64, 1);                            // CharacterSetList
        WriteU32(b, 68, 1);                            // MaximumCharacterSetList
        Copy(b, 72, DString(volumeSet, 128));          // VolumeSetIdentifier
        Copy(b, 200, CharSpec());                      // DescriptorCharacterSet
        Copy(b, 264, CharSpec());                      // ExplanatoryCharacterSet
        Copy(b, 376, Timestamp(date));                 // RecordingDateAndTime
        Copy(b, 388, ImplEntityId());                  // ImplementationIdentifier
        WriteTag(b, TagPvd, location);
        return b;
    }

    private static byte[] BuildIuvd(uint location, string label, DateTimeOffset date)
    {
        var b = new byte[512];
        WriteU32(b, 16, 1);                                       // VolumeDescriptorSequenceNumber
        Copy(b, 20, EntityId(LvInfoId, RevisionSuffix()));        // ImplementationIdentifier = "*UDF LV Info"
        Copy(b, 52, CharSpec());                                  // LVICharset
        Copy(b, 116, DString(label, 128));                        // LogicalVolumeIdentifier
        // LVInfo1..3 留空
        Copy(b, 352, ImplEntityId());                             // ImplementationID
        WriteTag(b, TagIuvd, location);
        _ = date;
        return b;
    }

    private static byte[] BuildPartitionDescriptor(uint location, Layout lay)
    {
        var b = new byte[512];
        WriteU32(b, 16, 2);                                       // VolumeDescriptorSequenceNumber
        WriteU16(b, 20, 1);                                       // PartitionFlags: allocated
        WriteU16(b, 22, 0);                                       // PartitionNumber
        Copy(b, 24, EntityId("+NSR03"));                          // PartitionContents
        WriteU32(b, 184, 1);                                      // AccessType: read only
        WriteU32(b, 188, PartitionStart);                         // PartitionStartingLocation
        WriteU32(b, 192, (uint)lay.PartitionLength);              // PartitionLength
        Copy(b, 196, ImplEntityId());                             // ImplementationIdentifier
        WriteTag(b, TagPd, location);
        return b;
    }

    private static byte[] BuildLvd(uint location, string label, DateTimeOffset date)
    {
        var b = new byte[440 + 70];
        WriteU32(b, 16, 3);                                       // VolumeDescriptorSequenceNumber
        Copy(b, 20, CharSpec());                                  // DescriptorCharacterSet
        Copy(b, 84, DString(label, 128));                         // LogicalVolumeIdentifier
        WriteU32(b, 212, SectorSize);                             // LogicalBlockSize
        Copy(b, 216, DomainEntityId());                           // DomainIdentifier = "*OSTA UDF Compliant"
        // LogicalVolumeContentsUse：FSD（metadata 分区块 0）的 long_ad
        WriteLongAd(b, 248, SectorSize, 0, 1);
        WriteU32(b, 264, 70);                                     // MapTableLength
        WriteU32(b, 268, 2);                                      // NumberOfPartitionMaps
        Copy(b, 272, ImplEntityId());                             // ImplementationIdentifier
        WriteU32(b, 432, 2 * SectorSize);                         // IntegritySequenceExtent.Length
        WriteU32(b, 436, LvisSector);                             // IntegritySequenceExtent.Location
        // --- 分区 map 表（440 起）---
        var m = 440;
        b[m] = 1; b[m + 1] = 6;                                   // Type 1 Partition Map
        WriteU16(b, m + 2, 1);                                    // VolumeSequenceNumber
        WriteU16(b, m + 4, 0);                                    // PartitionNumber
        m += 6;
        b[m] = 2; b[m + 1] = 64;                                  // Type 2 Partition Map
        Copy(b, m + 4, EntityId(MetadataPartitionId, RevisionSuffix()));
        WriteU16(b, m + 36, 1);                                   // VolumeSequenceNumber
        WriteU16(b, m + 38, 0);                                   // PartitionNumber（metadata 分区）
        WriteU32(b, m + 40, 0);                                   // MetadataFileLocation（FE 所在块）
        WriteU32(b, m + 44, 1);                                   // MetadataMirrorFileLocation（镜像 FE 块）
        WriteU32(b, m + 48, 0xFFFFFFFF);                          // MetadataBitmapFileLocation：无 bitmap
        WriteU32(b, m + 52, MetaUnit);                            // AllocationUnitSize（块）
        WriteU16(b, m + 56, MetaUnit);                            // AlignmentUnitSize（块）
        WriteU16(b, m + 58, 1);                                   // Flags
        WriteTag(b, TagLvd, location);
        _ = date;
        return b;
    }

    private static byte[] BuildUsd(uint location)
    {
        var b = new byte[24];
        WriteU32(b, 16, 4);                                       // VolumeDescriptorSequenceNumber
        WriteU32(b, 20, 0);                                       // NumberOfAllocationDescriptors
        WriteTag(b, TagUsd, location);
        return b;
    }

    private static byte[] BuildTd(uint location, uint sequence)
    {
        var b = new byte[512];
        WriteU32(b, 16, sequence);
        WriteTag(b, TagTd, location);
        return b;
    }

    private static byte[] BuildLvid(long location, Layout lay, DateTimeOffset date)
    {
        const int implUseLen = 46;
        var b = new byte[80 + 8 * 2 + implUseLen];
        Copy(b, 16, Timestamp(date));
        WriteU32(b, 28, 1);                                       // IntegrityType: closed
        // NextIntegrityExtent（32..40）留空
        WriteU64(b, 40, (ulong)lay.NextUniqueId);                 // LogicalVolumeContentsUse：NextUniqueID
        WriteU32(b, 72, 2);                                       // NumberOfPartitions（physical + metadata）
        WriteU32(b, 76, implUseLen);                              // LengthOfImplementationUse
        WriteU32(b, 80, 0);                                       // FreeSpaceTable[0]
        WriteU32(b, 84, 0);                                       // FreeSpaceTable[1]
        WriteU32(b, 88, (uint)lay.PartitionLength);               // SizeTable[0]
        WriteU32(b, 92, (uint)lay.MetaBlocks);                    // SizeTable[1]
        const int imp = 80 + 8 * 2;
        Copy(b, imp, ImplEntityId());
        WriteU32(b, imp + 32, (uint)lay.Files.Count);             // NumberOfFiles
        WriteU32(b, imp + 36, (uint)lay.Dirs.Count);              // NumberOfDirectories
        WriteU16(b, imp + 40, UdfRevisionValue);                  // MinimumUDFReadRevision
        WriteU16(b, imp + 42, UdfRevisionValue);                  // MinimumUDFWriteRevision
        WriteU16(b, imp + 44, UdfRevisionValue);                  // MaximumUDFWriteRevision
        WriteTag(b, TagLvid, (uint)location);
        return b;
    }

    private static byte[] BuildAvdp(uint location, int mainVdsSector, long reserveVdsSector)
    {
        var b = new byte[512];
        WriteU32(b, 16, 16 * SectorSize);                         // MainVolumeDescriptorSequenceExtent.Length（16 块）
        WriteU32(b, 20, (uint)mainVdsSector);                     // MainVolumeDescriptorSequenceExtent.Location
        WriteU32(b, 24, 16 * SectorSize);                         // ReserveVolumeDescriptorSequenceExtent.Length
        WriteU32(b, 28, (uint)reserveVdsSector);                  // ReserveVolumeDescriptorSequenceExtent.Location
        WriteTag(b, TagAvdp, location);
        return b;
    }

    // ================================================================ Metadata 区

    private static byte[] BuildMetadata(Node root, Layout lay, string label, DateTimeOffset date)
    {
        var meta = new byte[lay.MetaBlocks * SectorSize];
        Put(meta, 0, BuildFsd(0, label, root.FeBlock, date));
        Put(meta, 1, BuildTd(1, 0));

        foreach (var d in lay.Dirs)
        {
            Put(meta, d.FeBlock, BuildDirFileEntry(d, date));
            var dataBlock = d.FeBlock + 1;
            var off = 0;
            // 父目录 FID（根目录的父目录指向自己）
            var parent = d.Parent ?? d;
            WriteFid(meta, dataBlock, ref off, null, 0x08 | 0x02, parent.FeBlock, parent.UniqueId);
            foreach (var c in d.Children)
            {
                var characteristics = c.IsDir ? (byte)0x02 : (byte)0x00;
                WriteFid(meta, dataBlock, ref off, c.Name, characteristics, c.FeBlock, c.UniqueId);
            }
        }

        foreach (var f in lay.Files) Put(meta, f.FeBlock, BuildFileFileEntry(f, date));
        return meta;
    }

    private static void WriteFid(byte[] meta, long dirDataBlock, ref int off, string? name,
                                 byte characteristics, long icbBlock, int uniqueId)
    {
        var fid = BuildFid((uint)(dirDataBlock + off / SectorSize), name, characteristics, icbBlock, uniqueId);
        if (off % SectorSize + fid.Length > SectorSize) off += SectorSize - off % SectorSize;   // FID 不跨块
        var fidBlock = (uint)(dirDataBlock + off / SectorSize);   // 补零后重新算 tag location
        WriteTag(fid, TagFid, fidBlock);
        var abs = dirDataBlock * SectorSize + off;
        Array.Copy(fid, 0, meta, abs, fid.Length);
        off += fid.Length;
    }

    private static byte[] BuildFid(uint location, string? name, byte characteristics, long icbBlock, int uniqueId)
    {
        var ident = name == null ? Array.Empty<byte>() : Cs0(name);
        if (ident.Length > 255) throw new InvalidDataException($"文件名过长，UDF 上限 255 字节 CS0：{name}");
        var len = (38 + ident.Length + 3) & ~3;
        var b = new byte[len];
        WriteU16(b, 16, 1);                                       // FileVersionNumber
        b[18] = characteristics;
        b[19] = (byte)ident.Length;
        // ICB long_ad：extent 长 2048、块号、分区号 1（metadata 分区）、UniqueID 在 impl use 的 +2 处
        WriteU32(b, 20, SectorSize);
        WriteU32(b, 24, (uint)icbBlock);
        WriteU16(b, 28, 1);
        WriteU32(b, 32, (uint)uniqueId);
        WriteU16(b, 36, 0);                                       // LengthOfImplementationUse
        if (ident.Length > 0) ident.CopyTo(b, 38);
        WriteTag(b, TagFid, location);
        return b;
    }

    private static byte[] BuildFsd(uint location, string label, long rootBlock, DateTimeOffset date)
    {
        var b = new byte[512];
        Copy(b, 16, Timestamp(date));
        WriteU16(b, 28, 3);                                       // InterchangeLevel
        WriteU16(b, 30, 3);                                       // MaximumInterchangeLevel
        WriteU32(b, 32, 1);                                       // CharacterSetList
        WriteU32(b, 36, 1);                                       // MaximumCharacterSetList
        WriteU32(b, 40, 0);                                       // FileSetNumber
        WriteU32(b, 44, 0);                                       // FileSetDescriptorNumber
        Copy(b, 48, CharSpec());                                  // LogicalVolumeIdentifierCharacterSet
        Copy(b, 112, DString(label, 128));                        // LogicalVolumeIdentifier
        Copy(b, 240, CharSpec());                                 // FileSetCharacterSet
        Copy(b, 304, DString(label, 32));                         // FileSetIdentifier
        // copyright / abstract file identifier 留空
        WriteLongAd(b, 400, SectorSize, rootBlock, 1);            // RootDirectoryICB（metadata 分区）
        Copy(b, 416, DomainEntityId());                           // DomainIdentifier
        // NextExtent / SystemStreamDirectoryICB 留空（不写 *UDF Unique ID Mapping Data，与 udfkit 一致）
        WriteTag(b, TagFsd, location);
        return b;
    }

    private static byte[] BuildDirFileEntry(Node dir, DateTimeOffset date)
    {
        var adsLen = 8;                                           // short_ad
        var b = new byte[176 + adsLen];
        WriteIcbTag(b, FileTypeDirectory, IcbAdShort);
        WriteU32(b, 36, UidNone);
        WriteU32(b, 40, UidNone);
        WriteU32(b, 44, PermDirectory);
        WriteU16(b, 48, (ushort)(1 + dir.Children.Count(c => c.IsDir)));   // FileLinkCount
        var blocks = DivCeil(dir.DirBytes, SectorSize);
        WriteU64(b, 56, (ulong)dir.DirBytes);                     // InformationLength
        WriteU64(b, 64, (ulong)blocks);                           // LogicalBlocksRecorded
        var stamp = Timestamp(date);
        Copy(b, 72, stamp);                                       // AccessTime
        Copy(b, 84, stamp);                                       // ModificationTime
        Copy(b, 96, stamp);                                       // AttributeTime
        WriteU32(b, 108, 1);                                      // Checkpoint
        Copy(b, 128, ImplEntityId());
        WriteU64(b, 160, (ulong)dir.UniqueId);
        WriteU32(b, 168, 0);                                      // LengthOfExtendedAttributes
        WriteU32(b, 172, adsLen);                                 // LengthOfAllocationDescriptors
        WriteShortAd(b, 176, dir.DirBytes, dir.FeBlock + 1);      // 目录数据在 metadata 分区，紧随 FE
        WriteTag(b, TagFe, (uint)dir.FeBlock);
        return b;
    }

    private static byte[] BuildFileFileEntry(Node file, DateTimeOffset date)
    {
        var adsLen = file.Extents.Count * 16;
        var b = new byte[176 + adsLen];
        WriteIcbTag(b, FileTypeFile, IcbAdLong);
        WriteU32(b, 36, UidNone);
        WriteU32(b, 40, UidNone);
        WriteU32(b, 44, PermFile);
        WriteU16(b, 48, 1);                                       // FileLinkCount
        var blocks = file.Extents.Sum(e => DivCeil(e.Length, SectorSize));
        WriteU64(b, 56, (ulong)file.Size);
        WriteU64(b, 64, (ulong)blocks);
        var stamp = Timestamp(date);
        Copy(b, 72, stamp);
        Copy(b, 84, stamp);
        Copy(b, 96, stamp);
        WriteU32(b, 108, 1);
        Copy(b, 128, ImplEntityId());
        WriteU64(b, 160, (ulong)file.UniqueId);
        WriteU32(b, 168, 0);
        WriteU32(b, 172, adsLen);
        var off = 176;
        foreach (var e in file.Extents)
        {
            WriteLongAd(b, off, e.Length, e.Block, 0);            // 文件数据在物理分区（分区号 0）
            off += 16;
        }
        WriteTag(b, TagFe, (uint)file.FeBlock);
        return b;
    }

    private static byte[] BuildMetadataFe(long block, byte fileType, long dataBlock, long blocks, DateTimeOffset date)
    {
        const int adsLen = 8;
        var b = new byte[216 + adsLen];                           // Extended File Entry
        WriteIcbTag(b, fileType, IcbAdShort);
        WriteU32(b, 36, UidNone);
        WriteU32(b, 40, UidNone);
        WriteU32(b, 44, 0);                                       // Permissions：内部文件不给权限
        WriteU16(b, 48, 1);                                       // FileLinkCount
        WriteU64(b, 56, (ulong)(blocks * SectorSize));            // InformationLength
        WriteU64(b, 64, (ulong)(blocks * SectorSize));            // ObjectSize
        WriteU64(b, 72, (ulong)blocks);                           // LogicalBlocksRecorded
        var stamp = Timestamp(date);
        Copy(b, 80, stamp);
        Copy(b, 92, stamp);
        Copy(b, 104, stamp);
        Copy(b, 116, stamp);
        WriteU32(b, 128, 1);                                      // Checkpoint
        Copy(b, 168, ImplEntityId());
        WriteU64(b, 200, 0);                                      // UniqueID
        WriteU32(b, 208, 0);                                      // LengthOfExtendedAttributes
        WriteU32(b, 212, adsLen);                                 // LengthOfAllocationDescriptors
        WriteShortAd(b, 216, blocks * SectorSize, dataBlock);     // short_ad：metadata 文件数据（物理分区）
        WriteTag(b, TagEfe, (uint)block);
        return b;
    }

    // ================================================================ 流式写盘

    private sealed class Writer : IDisposable
    {
        private readonly FileStream _fs;
        private readonly byte[] _zeros = new byte[1 << 20];
        private readonly long _total;
        private readonly Action<int, string>? _progress;
        private readonly CancellationToken _token;
        private readonly Stopwatch _reportClock = Stopwatch.StartNew();
        private long _written;

        public Writer(string path, long total, Action<int, string>? progress, CancellationToken token)
        {
            _total = total;
            _progress = progress;
            _token = token;
            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20,
                                 FileOptions.SequentialScan);
            Report(force: true);
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            _token.ThrowIfCancellationRequested();
            _fs.Write(data);
            _written += data.Length;
            Report();
        }

        public void Write(byte[] data) => Write(data.AsSpan());

        public void WriteZeros(long count)
        {
            while (count > 0)
            {
                _token.ThrowIfCancellationRequested();
                var n = (int)Math.Min(count, _zeros.Length);
                _fs.Write(_zeros, 0, n);
                _written += n;
                count -= n;
                Report();
            }
        }

        public void Complete()
        {
            _fs.Flush(true);
            if (_fs.Length != _total)
                throw new IOException($"内部错误：写入 {_fs.Length} 字节，预期 {_total} 字节");
            Report(force: true);
            try { _progress?.Invoke(100, "完成"); } catch { }
        }

        private void Report(bool force = false)
        {
            if (_progress == null) return;
            var pct = _total <= 0 ? 100 : (int)Math.Min(99, _written * 100 / _total);
            if (!force && _reportClock.ElapsedMilliseconds < 400) return;
            _reportClock.Restart();
            try
            {
                _progress(pct, $"UDF 写入 {Gb(_written)}/{Gb(_total)}");
            }
            catch { /* 进度回调异常不影响写盘 */ }
        }

        public void Dispose() => _fs.Dispose();
    }

    private static void CopyFile(Writer wc, Node file, CancellationToken token)
    {
        using var fs = new FileStream(file.FsPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                      1 << 20, FileOptions.SequentialScan);
        var remaining = file.Size;
        var buf = new byte[1 << 20];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var n = fs.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
            if (n <= 0) throw new InvalidDataException($"写入过程中文件变短：{file.FsPath}");
            wc.Write(buf.AsSpan(0, n));
            remaining -= n;
        }
        if (fs.Read(buf, 0, 1) > 0)
            throw new InvalidDataException($"写入过程中文件变长（源目录不稳定）：{file.FsPath}");
    }

    // ================================================================ 写后自检

    private static string SelfCheck(string isoPath, Node root, Layout lay, string label)
    {
        using var img = UdfImage.Open(isoPath);
        if (img.Problems.Count > 0)
            throw new InvalidDataException("UDF 自检失败：" + string.Join("；", img.Problems.Take(8)));
        if (img.UdfRevision != UdfRevisionValue)
            throw new InvalidDataException($"UDF 自检失败：LVD 里的 UDF 版本是 0x{img.UdfRevision:X4}，应为 0x{UdfRevisionValue:X4}");
        if (img.VrsOk != true)
            throw new InvalidDataException("UDF 自检失败：VRS 里没有 BEA01/NSR03/TEA01");
        if (!img.LvidClosed)
            throw new InvalidDataException("UDF 自检失败：LVID 不是闭合状态");
        if (!img.MetadataMirrorMatches)
            throw new InvalidDataException("UDF 自检失败：Metadata Mirror 与 Metadata 不一致");
        if (img.AnchorAt256 != AnchorSector)
            throw new InvalidDataException("UDF 自检失败：缺少 256 号 AVDP");
        if (img.AnchorAtNMinus256 != lay.PartitionEnd)
            throw new InvalidDataException($"UDF 自检失败：N-256 处不是 AVDP（期望块 {lay.PartitionEnd}，实际 {img.AnchorAtNMinus256?.ToString() ?? "无"}）");
        if (img.AnchorAtLast != lay.TotalSectors - 1)
            throw new InvalidDataException("UDF 自检失败：末尾缺少 AVDP");
        if (!img.LvidSizesMatch)
            throw new InvalidDataException("UDF 自检失败：LVID 里的分区大小与写入布局不一致");

        // 文件名 / 大小对比
        var expected = new Dictionary<string, (bool IsDir, long Size)>(StringComparer.Ordinal);
        foreach (var n in root.Walk())
        {
            var path = n.UdfPath.Length == 0 ? "/" : n.UdfPath;
            expected[path] = (n.IsDir, n.IsDir ? n.DirBytes : n.Size);
        }
        var got = new Dictionary<string, UdfEntry>(StringComparer.Ordinal);
        foreach (var e in img.Entries) got[e.Path] = e;

        var missing = expected.Keys.Where(p => !got.ContainsKey(p)).ToList();
        var extra = got.Keys.Where(p => !expected.ContainsKey(p)).ToList();
        var mismatched = expected.Keys
            .Where(p => got.TryGetValue(p, out var e) && (e.IsDir != expected[p].IsDir || e.Size != expected[p].Size))
            .ToList();
        if (missing.Count > 0 || extra.Count > 0 || mismatched.Count > 0)
            throw new InvalidDataException(
                "UDF 自检失败：文件树不一致"
                + (missing.Count > 0 ? $"，缺少 {missing.Count} 项（{string.Join(", ", missing.Take(3))}）" : "")
                + (extra.Count > 0 ? $"，多出 {extra.Count} 项（{string.Join(", ", extra.Take(3))}）" : "")
                + (mismatched.Count > 0 ? $"，大小/类型不符 {mismatched.Count} 项（{string.Join(", ", mismatched.Take(3))}）" : ""));

        if (!string.Equals(img.VolumeId, label, StringComparison.Ordinal) && label.Length <= 31)
            throw new InvalidDataException($"UDF 自检失败：回读卷标 {img.VolumeId}，应为 {label}");
        if (img.FileEntries != root.Walk().Count(n => !n.IsDir))
            throw new InvalidDataException($"UDF 自检失败：回读文件 Entry 数 {img.FileEntries}，应为 {root.Walk().Count(n => !n.IsDir)}");

        return $"回读 {img.Entries.Count(e => !e.IsDir)} 个文件 / {img.Entries.Count(e => e.IsDir)} 个目录，"
               + $"名字与大小一致；UDF 2.50、LVID 闭合、Metadata Mirror 一致、AVDP 256/{lay.PartitionEnd}/{lay.TotalSectors - 1} 齐全";
    }

    // ================================================================ 基础编码

    private static void WriteTag(byte[] b, ushort tagId, uint location)
    {
        var len = b.Length;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0), tagId);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), DescriptorVersion);
        b[4] = 0;                                                 // TagChecksum，最后回填
        b[5] = 0;                                                 // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), 0); // TagSerialNumber
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), Crc16(b.AsSpan(16, len - 16)));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(10), (ushort)(len - 16));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), location);
        var sum = 0;
        for (var i = 0; i < 4; i++) sum += b[i];
        for (var i = 5; i < 16; i++) sum += b[i];
        b[4] = (byte)sum;
    }

    private static ushort[]? _crcTable;

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        if (_crcTable == null)
        {
            var table = new ushort[256];
            for (var i = 0; i < 256; i++)
            {
                var r = i << 8;
                for (var k = 0; k < 8; k++)
                    r = (r & 0x8000) != 0 ? ((r << 1) ^ 0x1021) & 0xFFFF : (r << 1) & 0xFFFF;
                table[i] = (ushort)r;
            }
            _crcTable = table;
        }
        var table2 = _crcTable;
        ushort crc = 0;
        foreach (var b in data)
            crc = (ushort)(((crc << 8) & 0xFFFF) ^ table2[((crc >> 8) ^ b) & 0xFF]);
        return crc;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static byte[] Vrs(string id)
    {
        var b = new byte[SectorSize];
        b[0] = 0;                                                 // StructureType：卷结构描述符
        Encoding.ASCII.GetBytes(id, 0, 5, b, 1);
        b[6] = 1;                                                 // StructureVersion
        return b;
    }

    private static byte[] Cs0(string text)
    {
        var latin = true;
        foreach (var ch in text)
            if (ch >= 256) { latin = false; break; }
        if (latin)
        {
            var body = Encoding.Latin1.GetBytes(text);
            var b = new byte[1 + body.Length];
            b[0] = 8;
            body.CopyTo(b, 1);
            return b;
        }
        else
        {
            var body = Encoding.BigEndianUnicode.GetBytes(text);
            var b = new byte[1 + body.Length];
            b[0] = 16;
            body.CopyTo(b, 1);
            return b;
        }
    }

    /// <summary>ECMA-167 1/7.2.12 dstring：CS0 内容 + 末尾一个字节记录实际字节数。</summary>
    private static byte[] DString(string text, int size)
    {
        var b = new byte[size];
        if (string.IsNullOrEmpty(text) || size <= 1) return b;
        var data = Cs0(text);
        if (data.Length > size - 1)
        {
            var step = data[0] == 8 ? 1 : 2;
            var max = 1 + (size - 2) / step * step;
            Array.Resize(ref data, max);
        }
        data.CopyTo(b, 0);
        b[size - 1] = (byte)data.Length;
        return b;
    }

    private static byte[] CharSpec()
    {
        var b = new byte[64];
        b[0] = 0;                                                 // 字符集类型：0 = CS0（OSTA Compressed Unicode）
        Encoding.ASCII.GetBytes("OSTA Compressed Unicode", 0, 23, b, 1);
        return b;
    }

    private static byte[] EntityId(string identifier, byte[]? suffix = null)
    {
        var b = new byte[32];
        b[0] = 0;                                                 // flags
        var ascii = Encoding.ASCII.GetBytes(identifier);
        Array.Copy(ascii, 0, b, 1, Math.Min(23, ascii.Length));
        if (suffix != null) Array.Copy(suffix, 0, b, 24, Math.Min(8, suffix.Length));
        return b;
    }

    private static byte[] RevisionSuffix()
    {
        var s = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(s, UdfRevisionValue);
        return s;
    }

    private static byte[] DomainEntityId()
    {
        var suffix = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(suffix, UdfRevisionValue);
        suffix[2] = 0x03;                                         // DomainFlags：硬/软写保护
        return EntityId(DomainId, suffix);
    }

    private static byte[] ImplEntityId() => EntityId(ImplId);

    /// <summary>ECMA-167 1/7.3 timestamp（type 1，含 12-bit 有符号时区分钟）。</summary>
    private static byte[] Timestamp(DateTimeOffset date)
    {
        var b = new byte[12];
        var offset = (int)date.Offset.TotalMinutes & 0xFFF;
        var us = date.Millisecond * 1000;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(0), (ushort)(0x1000 | offset));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(2), (ushort)date.Year);
        b[4] = (byte)date.Month;
        b[5] = (byte)date.Day;
        b[6] = (byte)date.Hour;
        b[7] = (byte)date.Minute;
        b[8] = (byte)date.Second;
        b[9] = (byte)(us / 10000);
        b[10] = (byte)(us / 100 % 100);
        b[11] = (byte)(us % 100);
        return b;
    }

    private static void WriteIcbTag(byte[] b, byte fileType, ushort adType)
    {
        WriteU32(b, 16, 0);                                       // PriorRecordedNumberOfDirectEntries
        WriteU16(b, 20, 4);                                       // StrategyType：4（UDF 规定的直接项）
        WriteU16(b, 22, 0);                                       // StrategyParameter
        WriteU16(b, 24, 1);                                       // MaximumNumberOfEntries
        b[26] = 0;                                                // Reserved
        b[27] = fileType;                                         // FileType
        // ParentICBLocation（28..34）留空
        WriteU16(b, 34, (ushort)(IcbFlagsBase | adType));         // ICB flags
    }

    private static void WriteShortAd(byte[] b, int off, long length, long block)
    {
        WriteU32(b, off, (uint)length);
        WriteU32(b, off + 4, (uint)block);
    }

    private static void WriteLongAd(byte[] b, int off, long length, long block, ushort partRef)
    {
        WriteU32(b, off, (uint)length);
        WriteU32(b, off + 4, (uint)block);
        WriteU16(b, off + 8, partRef);
        // 6 字节 ImplementationUse 留空
    }

    private static void WriteU16(byte[] b, int off, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(off), (ushort)v);
    private static void WriteU32(byte[] b, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off), v);
    private static void WriteU32(byte[] b, int off, long v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off), (uint)v);
    private static void WriteU64(byte[] b, int off, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(off), v);

    private static void Copy(byte[] dst, int off, byte[] src) => Array.Copy(src, 0, dst, off, src.Length);

    private static void Put(byte[] image, long sector, byte[] data)
    {
        if (data.Length > SectorSize) throw new InvalidOperationException("内部错误：描述符超过一个扇区");
        var off = checked((int)(sector * SectorSize));
        Array.Copy(data, 0, image, off, data.Length);
    }

    private static byte[] Pad(byte[] descriptor)
    {
        if (descriptor.Length == SectorSize) return descriptor;
        var b = new byte[SectorSize];
        descriptor.CopyTo(b, 0);
        return b;
    }

    private static byte[] Concat(List<byte[]> parts)
    {
        var total = parts.Sum(p => (long)p.Length);
        if (total > int.MaxValue) throw new InvalidOperationException("内部错误：卷尾过大");
        var b = new byte[total];
        var off = 0;
        foreach (var p in parts)
        {
            p.CopyTo(b, off);
            off += p.Length;
        }
        return b;
    }

    // ================================================================ 小工具

    private static string NormalizeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "BDROM";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            if (!char.IsControl(ch)) sb.Append(ch);
        var s = sb.ToString().Trim();
        return s.Length == 0 ? "BDROM" : s;
    }

    private static string BuildVolumeSetIdentifier(string label, DateTimeOffset date)
    {
        // UDF 2.2.2.5：卷集标识前 16 个十六进制字符应唯一。固定时间 + 卷标 CRC，避免随机数。
        var epoch = (uint)(date.ToUnixTimeSeconds() & 0xFFFFFFFF);
        var crc = Crc32(Encoding.UTF8.GetBytes(label));
        return $"{epoch:X8}{crc:X8}        {label}";
    }

    private static long DivCeil(long value, long unit) => (value + unit - 1) / unit;
    private static long AlignUp(long value, long unit) => DivCeil(value, unit) * unit;

    private static string Gb(long bytes) => (bytes / 1024.0 / 1024 / 1024).ToString("F2") + " GB";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
