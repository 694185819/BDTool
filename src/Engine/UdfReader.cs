using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace BDTool.Engine;

/// <summary>回读出来的一个 UDF 目录项 / 文件项。</summary>
internal sealed class UdfEntry
{
    public string Path = "";
    public bool IsDir;
    public long Size;
    public byte FileType;
    public long FeBlock;          // 分区块号（相对所属分区）
    public bool FeInMetadata = true;
    public int UniqueId;
    public DateTimeOffset? Modified;
    public List<UdfExtent> Extents = new();
}

/// <summary>UDF 文件数据的一个 extent。</summary>
internal readonly record struct UdfExtent(long Length, long Block, ushort PartRef);

/// <summary>
/// 最小 UDF 2.50 读取器（libudfread 风格）：只解析蓝光镜像需要的结构，
/// 用于「写完后自检」与对拍，不参与正式读取盘（正式播放由系统/播放器负责）。
///
/// 解析顺序：VRS → AVDP(256) → 主/备 VDS（PVD/IUVD/PD/LVD/USD/TD）→ LVID →
/// Metadata Partition Map → Metadata File/Mirror 的 Extended FE → FSD → 根目录 FE →
/// 逐层 FID + FE。所有描述符都校验 tag checksum 与 CRC-16（ECMA-167 3/7.2）。
/// </summary>
internal sealed class UdfImage : IDisposable
{
    private const int SectorSize = 2048;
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

    private FileStream _fs = null!;

    public string IsoPath = "";
    public long SizeBytes;
    public long TotalSectors;

    public bool VrsOk;
    public bool DescriptorLocationsOk = true;
    public bool IuvdOk;
    public bool LvidClosed;
    public bool LvidSizesMatch;
    public bool LvidRevisionsOk;
    public bool MetadataBitmapNone;
    public bool MetadataMirrorMatches;

    public long AnchorAt256 = -1;
    public long? AnchorAtNMinus256;
    public long? AnchorAtLast;
    public long ReserveVdsSector = -1;

    public int PartitionStart;
    public int PartitionLength;
    public int MetadataFileBlock;
    public int MetadataStartBlock;
    public int MetadataBlocks;
    public int MetadataMirrorBlock;
    public ushort UdfRevision;
    public string VolumeId = "";
    public string VolumeSetId = "";
    public uint NextUniqueId;
    public int FileEntries;
    public int DirEntries;

    public List<UdfEntry> Entries = new();
    public List<string> Problems = new();

    public static UdfImage Open(string isoPath)
    {
        var img = new UdfImage { IsoPath = Path.GetFullPath(isoPath) };
        img._fs = new FileStream(img.IsoPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                 1 << 16, FileOptions.RandomAccess);
        try
        {
            img.Parse();
            return img;
        }
        catch
        {
            img.Dispose();
            throw;
        }
    }

    public void Dispose() => _fs.Dispose();

    // ================================================================ 解析

    private void Parse()
    {
        SizeBytes = _fs.Length;
        TotalSectors = SizeBytes / SectorSize;
        if (SizeBytes % SectorSize != 0)
            Problems.Add($"镜像长度 {SizeBytes} 不是 2048 的整数倍");
        if (TotalSectors < 300)
            throw new InvalidDataException($"镜像太小，不像 UDF（{TotalSectors} 块）");

        // ---- VRS ----
        var expect = new[] { "BEA01", "NSR03", "TEA01" };
        var vrs = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var s = ReadSector(16 + i);
            vrs.Add(Encoding.ASCII.GetString(s, 1, 5));
        }
        VrsOk = vrs.SequenceEqual(expect);

        // ---- AVDP @256 ----
        if (!TryReadTagged(256, out var avdp, out var avdpTag))
            throw new InvalidDataException("256 号块上不是有效的 UDF 描述符（缺主 AVDP）");
        if (avdpTag != TagAvdp)
            throw new InvalidDataException($"256 号块的 tag 是 {avdpTag}，应为 AVDP(2)");
        AnchorAt256 = 256;
        var mainLen = (int)ReadU32(avdp, 16);
        var mainLoc = (int)ReadU32(avdp, 20);
        var reserveLen = (int)ReadU32(avdp, 24);
        var reserveLoc = (int)ReadU32(avdp, 28);

        // ---- 主 VDS ----
        ParseVds(mainLoc, mainLen, "主 VDS");
        ParseVds(reserveLoc, reserveLen, "备用 VDS", requireAll: false);
        if (reserveLoc > 0) ReserveVdsSector = reserveLoc;

        // ---- 卷尾 AVDP ----
        var nMinus256 = TotalSectors - 256;
        if (nMinus256 > 256 && TryReadTagged(nMinus256, out _, out var t2) && t2 == TagAvdp)
            AnchorAtNMinus256 = nMinus256;
        var last = TotalSectors - 1;
        if (TryReadTagged(last, out _, out var t3) && t3 == TagAvdp)
            AnchorAtLast = last;

        // ---- 分区 + Metadata Partition Map ----
        if (PartitionStart <= 0 || PartitionLength <= 0)
            throw new InvalidDataException("Partition Descriptor 缺失或无效");
        ParseMetadataPartition();

        // ---- LVID（大小表要等 metadata 块数解析出来才能比对）----
        ParseLvid();

        // ---- FSD → 目录树 ----
        var fsd = ReadDescriptorAbs(PartitionStart + MetadataStartBlock + _fsdBlock, TagFsd, "FSD");
        var rootLen = ReadU32(fsd, 400);
        var rootBlock = ReadU32(fsd, 404);
        var rootRef = ReadU16(fsd, 408);
        if (rootLen == 0) Problems.Add("FSD 的 RootDirectoryICB 为空");
        if (rootRef != 1) Problems.Add($"FSD RootDirectoryICB 的分区号是 {rootRef}，应为 metadata 分区 1");
        WalkDir(rootBlock, "/", new HashSet<long>());

        if (FileEntries != Entries.Count(e => !e.IsDir)) FileEntries = Entries.Count(e => !e.IsDir);
        DirEntries = Entries.Count(e => e.IsDir);
    }

    private long _fsdBlock;

    private void ParseVds(int location, int length, string what, bool requireAll = true)
    {
        if (location < 0 || length <= 0) throw new InvalidDataException($"{what} 位置无效");
        var sectors = Math.Min(length, 64 * SectorSize) / SectorSize;
        var seen = new HashSet<ushort>();
        var i = 0;
        for (; i < sectors; i++)
        {
            var lba = location + i;
            if (!TryReadTagged(lba, out var b, out var tag)) continue;
            if ((long)TagLocation(b) != lba)
            {
                DescriptorLocationsOk = false;
                Problems.Add($"{what} 里块 {lba} 的描述符 tag location 写的是 {TagLocation(b)}");
            }
            seen.Add(tag);
            switch (tag)
            {
                case TagPvd:
                    VolumeId = DecodeDString(b, 24, 32);
                    VolumeSetId = DecodeDString(b, 72, 128);
                    break;
                case TagIuvd:
                    IuvdOk = Encoding.ASCII.GetString(b, 21, 12) == "*UDF LV Info";
                    break;
                case TagPd:
                {
                    var contents = Encoding.ASCII.GetString(b, 25, 6);
                    if (!contents.StartsWith("+NSR03", StringComparison.Ordinal))
                        Problems.Add($"{what} 的 PartitionContents 是 \"{contents}\"，应为 +NSR03");
                    var access = ReadU32(b, 184);
                    if (access != 1) Problems.Add($"{what} 的 AccessType={access}，只读盘应为 1");
                    PartitionStart = (int)ReadU32(b, 188);
                    PartitionLength = (int)ReadU32(b, 192);
                    break;
                }
                case TagLvd:
                    ParseLvd(b);
                    break;
                case TagTd:
                    i = sectors;   // 终止描述符：后面不用看了
                    break;
            }
        }
        if (requireAll)
        {
            foreach (var (tag, name) in new[]
                     {
                         (TagPvd, "PVD"), (TagIuvd, "IUVD"), (TagPd, "PD"),
                         (TagLvd, "LVD"), (TagUsd, "USD"), (TagTd, "TD"),
                     })
            {
                if (!seen.Contains(tag)) Problems.Add($"{what} 缺少 {name}(tag {tag})");
            }
        }
    }

    private void ParseLvd(byte[] b)
    {
        var blockSize = ReadU32(b, 212);
        if (blockSize != SectorSize) Problems.Add($"LVD LogicalBlockSize={blockSize}，应为 2048");
        var domain = Encoding.ASCII.GetString(b, 217, 19);
        if (!domain.StartsWith("*OSTA UDF Compliant", StringComparison.Ordinal))
            Problems.Add($"LVD DomainIdentifier 是 \"{domain}\"");
        // DomainIdentifier 的 suffix 前 2 字节 = UDFRevision
        UdfRevision = ReadU16(b, 240);
        var fsdLen = ReadU32(b, 248);
        var fsdLoc = ReadU32(b, 252);
        var fsdRef = ReadU16(b, 256);
        _fsdBlock = fsdLoc;
        if (fsdLen < SectorSize) Problems.Add($"LVD ContentsUse 的 FSD 长度是 {fsdLen}，应 ≥ 2048");
        if (fsdRef != 1) Problems.Add($"LVD ContentsUse 的分区号是 {fsdRef}，应为 metadata 分区 1");
        var mapLen = ReadU32(b, 264);
        var mapCount = ReadU32(b, 268);
        if (mapLen <= 0 || mapCount < 2) Problems.Add($"LVD 分区 map 异常（len={mapLen}, count={mapCount}）");
        var integrityLen = ReadU32(b, 432);
        var integrityLoc = ReadU32(b, 436);
        if (integrityLen != 2 * SectorSize || integrityLoc != 64)
            Problems.Add($"LVD IntegritySequenceExtent=({integrityLen},{integrityLoc})，期望 (4096,64)");
        _lvidSector = (int)integrityLoc;

        var m = 440;
        var end = 440 + Math.Min(mapLen, 160);
        for (var k = 0; k < mapCount && m + 2 <= end && m + 2 <= b.Length; k++)
        {
            var type = b[m];
            var len = b[m + 1];
            if (len < 2) break;
            if (type == 1)
            {
                var volSeq = ReadU16(b, m + 2);
                var partNum = ReadU16(b, m + 4);
                if (volSeq != 1 || partNum != 0)
                    Problems.Add($"Type 1 分区 map 异常（volSeq={volSeq}, part={partNum}）");
            }
            else if (type == 2)
            {
                var id = Encoding.ASCII.GetString(b, m + 5, 23);
                if (!id.StartsWith("*UDF Metadata Partition", StringComparison.Ordinal))
                    Problems.Add($"Type 2 分区 map 的 ID 是 \"{id}\"");
                var seq = ReadU16(b, m + 36);
                var partNum = ReadU16(b, m + 38);
                MetadataFileBlock = (int)ReadU32(b, m + 40);
                var mirrorBlock = (int)ReadU32(b, m + 44);
                var bitmapBlock = ReadU32(b, m + 48);
                var allocUnit = ReadU32(b, m + 52);
                var alignUnit = ReadU16(b, m + 56);
                var flags = ReadU16(b, m + 58);
                MetadataBitmapNone = bitmapBlock == 0xFFFFFFFF;
                if (!MetadataBitmapNone) Problems.Add($"metadata bitmap 位置为 {bitmapBlock}（本实现只支持 0xFFFFFFFF=无 bitmap）");
                if (seq != 1 || partNum != 0) Problems.Add($"Type 2 map 的卷序号/分区号异常（{seq}/{partNum}）");
                if (allocUnit != 32) Problems.Add($"metadata AllocationUnitSize={allocUnit}，期望 32");
                if (alignUnit != 32) Problems.Add($"metadata AlignmentUnitSize={alignUnit}，期望 32");
                if (flags != 1) Problems.Add($"metadata map Flags={flags}，期望 1");
                _metaMirrorBlock = mirrorBlock;
            }
            m += len;
        }
    }

    private int _lvidSector = 64;
    private int _metaMirrorBlock;

    private void ParseLvid()
    {
        if (!TryReadTagged(_lvidSector, out var b, out var tag) || tag != TagLvid) return;
        var integrity = ReadU32(b, 28);
        LvidClosed = integrity == 1;
        NextUniqueId = (uint)ReadU64(b, 40);
        var n = (int)ReadU32(b, 72);
        var implUseLen = (int)ReadU32(b, 76);
        if (n != 2)
        {
            Problems.Add($"LVID NumberOfPartitions={n}，期望 2（physical + metadata）");
            return;
        }
        var sizeStart = 80 + 4 * n;
        var physicalSize = (int)ReadU32(b, sizeStart);
        var metaSize = (int)ReadU32(b, sizeStart + 4);
        LvidSizesMatch = physicalSize == PartitionLength && metaSize == MetadataBlocks;
        if (!LvidSizesMatch)
            Problems.Add($"LVID 里的分区大小 ({physicalSize},{metaSize}) 与 PD/metadata 文件 ({PartitionLength},{MetadataBlocks}) 不一致");
        var imp = 80 + 8 * n;
        if (implUseLen >= 46 && imp + 46 <= b.Length)
        {
            var minRead = ReadU16(b, imp + 40);
            var minWrite = ReadU16(b, imp + 42);
            var maxWrite = ReadU16(b, imp + 44);
            LvidRevisionsOk = minRead == UdfRevision && minWrite == UdfRevision && maxWrite == UdfRevision;
            if (!LvidRevisionsOk)
                Problems.Add($"LVID 里 UDF 版本 ({minRead:X4},{minWrite:X4},{maxWrite:X4}) 不是 0x0250");
        }
        if (!LvidClosed) Problems.Add("LVID IntegrityType 不是闭合(1)");
    }

    private void ParseMetadataPartition()
    {
        // Metadata File 的 Extended FE：物理分区块 MetadataFileBlock（map 里写 0）
        var metaFe = ReadFeAtAbsolute(PartitionStart + MetadataFileBlock, inMetadata: false);
        if (metaFe.FileType is not (250 or 251))
            Problems.Add($"Metadata File 的 FE 文件类型是 {metaFe.FileType}，应为 250");
        if (metaFe.Extents.Count == 0) throw new InvalidDataException("Metadata File 的 FE 没有 allocation descriptor");
        MetadataStartBlock = (int)metaFe.Extents[0].Block;
        MetadataBlocks = (int)((metaFe.Size + SectorSize - 1) / SectorSize);
        if (metaFe.Extents.Sum(e => (e.Length + SectorSize - 1) / SectorSize) != MetadataBlocks)
            Problems.Add("Metadata File 的 extent 长度与 InformationLength 不一致");

        // Metadata Mirror 的 Extended FE：物理分区块 MetadataMirrorFileBlock（map 里写 1）
        try
        {
            var mirrorFe = ReadFeAtAbsolute(PartitionStart + _metaMirrorBlock, inMetadata: false);
            if (mirrorFe.FileType != 251)
                Problems.Add($"Metadata Mirror 的 FE 文件类型是 {mirrorFe.FileType}，应为 251");
            if (mirrorFe.Extents.Count == 0) throw new InvalidDataException("Metadata Mirror FE 没有 allocation descriptor");
            MetadataMirrorBlock = (int)mirrorFe.Extents[0].Block;
            var mirrorBlocks = (int)((mirrorFe.Size + SectorSize - 1) / SectorSize);
            if (mirrorBlocks != MetadataBlocks)
                Problems.Add($"Metadata Mirror 块数 {mirrorBlocks} ≠ Metadata 块数 {MetadataBlocks}");
            var a = ReadBytes(MetaAbs(0), (long)MetadataBlocks * SectorSize);
            var b = ReadBytes((long)PartitionStart + MetadataMirrorBlock, (long)Math.Min(MetadataBlocks, mirrorBlocks) * SectorSize);
            MetadataMirrorMatches = a.AsSpan().SequenceEqual(b);
            if (!MetadataMirrorMatches) Problems.Add("Metadata Mirror 与 Metadata 内容不一致");
        }
        catch (InvalidDataException ex)
        {
            Problems.Add("Metadata Mirror 无法解析：" + ex.Message);
        }
    }

    private long MetaAbs(long metaBlock) => PartitionStart + MetadataStartBlock + metaBlock;
    private long PhysAbs(long block) => PartitionStart + block;

    // ================================================================ 目录树

    private readonly Dictionary<long, UdfFe> _feCache = new();

    private sealed record UdfFe(byte FileType, long Size, int UniqueId, List<UdfExtent> Extents, DateTimeOffset? Modified);

    private void WalkDir(long feBlock, string path, HashSet<long> visited)
    {
        if (!visited.Add(feBlock))
        {
            Problems.Add($"目录循环引用：{path}（FE 块 {feBlock}）");
            return;
        }
        UdfFe fe;
        try { fe = ReadFeAtRelative(feBlock, inMetadata: true); }
        catch (InvalidDataException ex)
        {
            Problems.Add($"目录 {path} 的 FE 无法解析：{ex.Message}");
            return;
        }
        if (fe.FileType != 4)
        {
            Problems.Add($"目录 {path} 的 FE 文件类型是 {fe.FileType}，应为 4");
            return;
        }
        Entries.Add(new UdfEntry
        {
            Path = path,
            IsDir = true,
            Size = fe.Size,
            FileType = fe.FileType,
            FeBlock = feBlock,
            FeInMetadata = true,
            UniqueId = fe.UniqueId,
            Modified = fe.Modified,
            Extents = fe.Extents,
        });

        byte[] data;
        try { data = ReadExtents(fe.Extents, 64L * 1024 * 1024); }
        catch (InvalidDataException ex)
        {
            Problems.Add($"目录 {path} 的数据无法读取：{ex.Message}");
            return;
        }
        var pos = 0;
        var guard = 0;
        while (pos + 38 <= data.Length)
        {
            if (++guard > 2_000_000) { Problems.Add($"目录 {path} 条目过多，停止解析"); break; }
            var blockEnd = (pos / SectorSize + 1) * SectorSize;
            if (blockEnd - pos < 38) { pos = blockEnd; continue; }
            if (!TryReadTagAt(data, pos, out var tagId, out var crclen, out _))
            {
                if (data[pos] == 0) { pos = blockEnd; continue; }   // 块尾补零
                Problems.Add($"目录 {path} 在偏移 {pos} 处不是有效描述符");
                break;
            }
            if (tagId != TagFid) { Problems.Add($"目录 {path} 在偏移 {pos} 处 tag={tagId}，应为 FID(257)"); break; }
            var identLen = data[pos + 19];
            var implUseLen = ReadU16(data, pos + 36);
            var total = (38 + implUseLen + identLen + 3) & ~3;
            if (total < 40 || pos + total > data.Length) { pos = blockEnd; continue; }
            var characteristics = data[pos + 18];
            var icbBlock = (long)ReadU32(data, pos + 24);
            var icbRef = ReadU16(data, pos + 28);
            var name = identLen == 0 ? "" : DecodeCs0(data.AsSpan(pos + 38, identLen));
            pos += total;
            if (name.Length == 0) continue;                                  // 父目录项
            if ((characteristics & 0x08) != 0) continue;                      // parent 标志
            var childPath = path == "/" ? "/" + name : path + "/" + name;
            UdfFe child;
            try { child = ReadFeAtRelative(icbBlock, icbRef == 1); }
            catch (InvalidDataException ex)
            {
                Problems.Add($"条目 {childPath} 的 FE 无法解析：{ex.Message}");
                continue;
            }
            if (child.FileType == 4)
            {
                WalkDir(icbBlock, childPath, visited);
            }
            else
            {
                Entries.Add(new UdfEntry
                {
                    Path = childPath,
                    IsDir = false,
                    Size = child.Size,
                    FileType = child.FileType,
                    FeBlock = icbBlock,
                    FeInMetadata = icbRef == 1,
                    UniqueId = child.UniqueId,
                    Modified = child.Modified,
                    Extents = child.Extents,
                });
                FileEntries++;
            }
        }
    }

    private UdfFe ReadFeAtRelative(long block, bool inMetadata)
        => ReadFeAtAbsolute(inMetadata ? MetaAbs(block) : PhysAbs(block), inMetadata);

    private UdfFe ReadFeAtAbsolute(long absoluteSector, bool inMetadata)
    {
        var cacheKey = inMetadata ? absoluteSector : -absoluteSector;
        if (_feCache.TryGetValue(cacheKey, out var cached)) return cached;
        var b = ReadSector(absoluteSector);
        if (!TryReadTagAt(b, 0, out var tagId, out _, out _))
            throw new InvalidDataException($"块 {absoluteSector} 上没有有效描述符");
        if (tagId != TagFe && tagId != TagEfe)
            throw new InvalidDataException($"块 {absoluteSector} 的 tag={tagId}，不是 File Entry(261/266)");
        var fileType = b[27];
        var icbFlags = ReadU16(b, 34);
        var size = (long)ReadU64(b, 56);
        var uniqueId = tagId == TagEfe ? (int)ReadU32(b, 200) : (int)ReadU32(b, 160);
        var lenEa = (int)ReadU32(b, tagId == TagEfe ? 208 : 168);
        var lenAd = (int)ReadU32(b, tagId == TagEfe ? 212 : 172);
        var adsOff = (tagId == TagEfe ? 216 : 176) + lenEa;
        if (lenAd < 0 || adsOff + lenAd > b.Length)
            throw new InvalidDataException($"块 {absoluteSector} 的 allocation descriptor 越界（len={lenAd}）");
        var adType = icbFlags & 7;
        var extents = new List<UdfExtent>();
        if (adType == 0)   // short_ad
        {
            for (var off = adsOff; off + 8 <= adsOff + lenAd; off += 8)
            {
                var len = ReadU32(b, off);
                var loc = ReadU32(b, off + 4);
                if (len == 0) continue;
                extents.Add(new UdfExtent(len, loc, inMetadata ? (ushort)1 : (ushort)0));
            }
        }
        else if (adType == 1)   // long_ad
        {
            for (var off = adsOff; off + 16 <= adsOff + lenAd; off += 16)
            {
                var len = ReadU32(b, off);
                var loc = ReadU32(b, off + 4);
                var partRef = ReadU16(b, off + 8);
                if (len == 0 && loc == 0) continue;
                extents.Add(new UdfExtent(len, loc, partRef));
            }
        }
        else if (adType == 3)   // embedded data（本实现不产生，读取时容错）
        {
            var emb = new byte[lenAd];
            Array.Copy(b, adsOff, emb, 0, lenAd);
            _embedded[absoluteSector] = emb;
        }
        else
        {
            throw new InvalidDataException($"块 {absoluteSector} 的 AD 类型 {adType} 不支持");
        }
        var t = ReadTimestamp(b, 84);   // modification time
        var fe = new UdfFe(fileType, size, uniqueId, extents, t);
        _feCache[cacheKey] = fe;
        return fe;
    }

    private readonly Dictionary<long, byte[]> _embedded = new();

    private byte[] ReadExtents(List<UdfExtent> extents, long maxBytes)
    {
        var total = extents.Sum(e => e.Length);
        if (total > maxBytes) throw new InvalidDataException($"数据长度 {total} 超过自检上限 {maxBytes}");
        var outBuf = new byte[total];
        var off = 0;
        foreach (var e in extents)
        {
            var abs = e.PartRef == 1 ? MetaAbs(e.Block) : PhysAbs(e.Block);
            var remaining = e.Length;
            var sector = abs;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(remaining, 1 << 20);
                var data = ReadBytes(sector, chunk);
                data.CopyTo(outBuf, off);
                off += chunk;
                remaining -= chunk;
                sector += (chunk + SectorSize - 1) / SectorSize;
            }
        }
        return outBuf;
    }

    /// <summary>读出某个文件的全部内容（自检用，限制 256 MB）。</summary>
    public byte[] ReadFile(UdfEntry entry)
    {
        if (entry.IsDir) throw new InvalidOperationException("不能按文件读取目录：" + entry.Path);
        return ReadExtents(entry.Extents, 256L * 1024 * 1024);
    }

    // ================================================================ 底层读取

    private byte[] ReadSector(long lba)
    {
        if (lba < 0 || (lba + 1) * SectorSize > SizeBytes)
            throw new InvalidDataException($"块号 {lba} 越界（镜像 {TotalSectors} 块）");
        return ReadBytes(lba, SectorSize);
    }

    private byte[] ReadBytes(long lba, long count)
    {
        var b = new byte[count];
        _fs.Seek(lba * SectorSize, SeekOrigin.Begin);
        var off = 0;
        while (off < count)
        {
            var n = _fs.Read(b, off, (int)Math.Min(count - off, 1 << 20));
            if (n <= 0) throw new InvalidDataException($"读镜像失败：块 {lba} 处提前结束");
            off += n;
        }
        return b;
    }

    private bool TryReadTagged(long lba, out byte[] buffer, out ushort tagId)
    {
        buffer = ReadBytes(lba, SectorSize);
        return TryReadTagAt(buffer, 0, out tagId, out _, out _);
    }

    private byte[] ReadDescriptorAbs(long lba, ushort expectedTag, string what)
    {
        if (!TryReadTagged(lba, out var b, out var tag))
            throw new InvalidDataException($"{what}：块 {lba} 没有有效描述符");
        if (tag != expectedTag)
            throw new InvalidDataException($"{what}：块 {lba} 的 tag={tag}，应为 {expectedTag}");
        return b;
    }

    private static bool TryReadTagAt(byte[] b, int off, out ushort tagId, out ushort crcLen, out uint location)
    {
        tagId = 0;
        crcLen = 0;
        location = 0;
        if (b.Length - off < 16) return false;
        tagId = ReadU16(b, off);
        var version = ReadU16(b, off + 2);
        var checksum = b[off + 4];
        crcLen = ReadU16(b, off + 10);
        location = ReadU32(b, off + 12);
        if (version != 3) return false;                       // NSR03
        if (crcLen > SectorSize - 16 || crcLen <= 0) return false;
        if (off + 16 + crcLen > b.Length) return false;
        var sum = 0;
        for (var i = 0; i < 4; i++) sum += b[off + i];
        for (var i = 5; i < 16; i++) sum += b[off + i];
        if ((byte)sum != checksum) return false;
        if (Crc16(b.AsSpan(off + 16, crcLen)) != ReadU16(b, off + 8)) return false;
        return true;
    }

    private static uint TagLocation(byte[] b) => ReadU32(b, 12);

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
        var t = _crcTable;
        ushort crc = 0;
        foreach (var v in data)
            crc = (ushort)(((crc << 8) & 0xFFFF) ^ t[((crc >> 8) ^ v) & 0xFF]);
        return crc;
    }

    // ================================================================ 字段解码

    private static ushort ReadU16(byte[] b, int off) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(off));
    private static uint ReadU32(byte[] b, int off) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(off));
    private static ulong ReadU64(byte[] b, int off) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(off));

    private static string DecodeDString(byte[] b, int off, int size)
    {
        var used = b[off + size - 1];
        if (used == 0 || used > size - 1) return "";
        return DecodeCs0(b.AsSpan(off, used));
    }

    private static string DecodeCs0(ReadOnlySpan<byte> raw)
    {
        if (raw.Length == 0) return "";
        if (raw[0] == 8)
            return Encoding.Latin1.GetString(raw[1..]);
        if (raw[0] == 16)
            return Encoding.BigEndianUnicode.GetString(raw[1..]);
        return Encoding.Latin1.GetString(raw);     // 兜底：无压缩 ID
    }

    private static DateTimeOffset? ReadTimestamp(byte[] b, int off)
    {
        var type = ReadU16(b, off);
        if ((type & 0x0FFF) == 0 && type != 0x1000) { /* type 0 = 未指定 */ }
        var year = ReadU16(b, off + 2);
        if (year == 0) return null;
        var month = b[off + 4]; var day = b[off + 5];
        var hour = b[off + 6]; var min = b[off + 7]; var sec = b[off + 8];
        if (month is < 1 or > 12 || day is < 1 or > 31 || hour > 23 || min > 59 || sec > 60)
            return null;
        int offsetMinutes = type & 0x0FFF;
        if ((offsetMinutes & 0x800) != 0) offsetMinutes -= 0x1000;   // 12-bit 有符号
        try
        {
            return new DateTimeOffset(year, month, day, hour, min, sec, TimeSpan.FromMinutes(offsetMinutes));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>人类可读的简单清单（自检/对拍用）。</summary>
    public string ListText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"镜像 {IsoPath}：{SizeBytes:N0} 字节 / {TotalSectors:N0} 块");
        sb.AppendLine($"VRS {(VrsOk ? "BEA01/NSR03/TEA01" : "缺失")}；UDF 2.50 = 0x{UdfRevision:X4}；卷标 {VolumeId}");
        sb.AppendLine($"分区 {PartitionStart}+{PartitionLength}；metadata {MetadataBlocks} 块 @分区块 {MetadataStartBlock}；mirror @{MetadataMirrorBlock}；"
                      + $"AVDP 256/{(AnchorAtNMinus256?.ToString() ?? "-")}/{(AnchorAtLast?.ToString() ?? "-")}");
        sb.AppendLine($"LVID {(LvidClosed ? "闭合" : "未闭合")}，大小表{(LvidSizesMatch ? "一致" : "不一致")}，"
                      + $"NextUniqueID={NextUniqueId}；镜像一致={(MetadataMirrorMatches ? "是" : "否")}");
        foreach (var e in Entries)
            sb.AppendLine($"{(e.IsDir ? "d" : "-")} {e.Path,-50} {e.Size,12:N0}  FE@{e.FeBlock} extents={e.Extents.Count}");
        if (Problems.Count > 0)
            sb.AppendLine("问题：" + string.Join("；", Problems.Take(10)));
        return sb.ToString();
    }
}
