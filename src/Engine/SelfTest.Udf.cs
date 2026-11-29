using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace BDTool.Engine;

/// <summary>
/// S 组：UDF 2.50 自写 ISO（<see cref="UdfWriter"/>）——盘面结构、回读一致性、
/// 可复现性、多 extent、卷标、IsoRunner 接线与 ImgBurn 回退。
/// 全部用合成目录树（放 %TEMP%\bdtool_selftest），不依赖真实盘素材、不挂载镜像。
/// </summary>
public static partial class SelfTest
{
    private const long UdfMaxExtentDefault = 0x3FFFF800L;

    private static void RunUdf(Checklist c, string tempDir)
    {
        c.Line("");
        c.Line("【S】UDF 2.50 自写 ISO（UdfWriter / UdfReader 回读：结构、可复现、多 extent、IsoRunner 回退）");

        var work = Path.Combine(tempDir, "udf");
        Directory.CreateDirectory(work);
        string? src = null;
        string? iso1 = null;
        UdfWriteResult? res1 = null;
        Dictionary<string, FileFingerprint>? fingerprints = null;

        c.Item("S1 合成 BDMV 目录树写出 UDF 2.50 镜像（VRS→AVDP→VDS→LVID→Metadata Partition→FSD→FE/FID）", () =>
        {
            src = BuildUdfTree(work, "disc1");
            iso1 = Path.Combine(work, "disc1.iso");
            var logs = new List<string>();
            res1 = UdfWriter.Write(src, iso1, new UdfWriteOptions
            {
                VolumeId = "BDROM",
                Deterministic = true,
            }, s => logs.Add(s));
            Must(res1.Files == 60 + 40 + 5 + 2 + 1 + 2 + 1,
                 $"文件数应为 111，实际 {res1.Files}");
            Must(res1.Directories == 9, $"目录数应为 9，实际 {res1.Directories}");
            Must(res1.SizeBytes % 2048 == 0, $"镜像大小 {res1.SizeBytes} 不是 2048 的整数倍");
            Must(File.Exists(iso1), "ISO 未生成");
            Must(res1.SelfCheck.Contains("名字与大小一致"), "写后自检没有通过：" + res1.SelfCheck);
            fingerprints = FingerprintTree(src);
        });

        c.Item("S2 回读盘面结构：VRS=NSR03、UDF 2.50、LVID 闭合、Metadata Mirror 一致、AVDP 256/N-256/N-1", () =>
        {
            var img = OpenUdf(iso1);
            Must(img.VrsOk, "VRS 不是 BEA01/NSR03/TEA01");
            Must(img.UdfRevision == 0x0250, $"LVD 里的 UDF 版本是 0x{img.UdfRevision:X4}，应为 0x0250");
            Must(img.IuvdOk, "IUVD 不是 *UDF LV Info");
            Must(img.LvidClosed, "LVID 不是闭合状态");
            Must(img.LvidSizesMatch, "LVID 的分区大小表与 PD/metadata 不一致");
            Must(img.LvidRevisionsOk, "LVID 里的 UDF 读/写版本不是 0x0250");
            Must(img.MetadataBitmapNone, "metadata bitmap 位置不是 0xFFFFFFFF");
            Must(img.MetadataMirrorMatches, "Metadata Mirror 与 Metadata 不一致");
            Must(img.AnchorAt256 == 256, "缺少 256 号 AVDP");
            Must(img.AnchorAtNMinus256 == img.PartitionStart + img.PartitionLength,
                 $"N-256 锚点位置 {img.AnchorAtNMinus256} 不等于分区结束块 {img.PartitionStart + img.PartitionLength}");
            Must(img.AnchorAtLast == img.TotalSectors - 1, "末尾缺少 AVDP");
            Must(img.ReserveVdsSector == img.PartitionStart + img.PartitionLength + 32,
                 $"卷尾备用 VDS 位置 {img.ReserveVdsSector} 不在分区结束后 32 块");
            Must(img.Problems.Count == 0, "结构问题：" + string.Join("；", img.Problems.Take(5)));
            Must(img.FileEntries == res1!.Files, $"文件 Entry 数 {img.FileEntries} ≠ {res1.Files}");
        });

        c.Item("S3 回读目录树：文件名 / 类型 / 大小与源目录逐项一致（含 60 文件大目录的 FID 跨块对齐）", () =>
        {
            var img = OpenUdf(iso1);
            var expected = new Dictionary<string, (bool IsDir, long Size)>(StringComparer.Ordinal);
            foreach (var (path, fp) in fingerprints!) expected[path] = (fp.IsDir, fp.Size);
            var got = img.Entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
            var missing = expected.Keys.Where(p => !got.ContainsKey(p)).ToList();
            Must(missing.Count == 0, "缺少：" + string.Join(", ", missing.Take(5)));
            var extra = got.Keys.Where(p => !expected.ContainsKey(p)).ToList();
            Must(extra.Count == 0, "多出：" + string.Join(", ", extra.Take(5)));
            foreach (var (path, fp) in fingerprints)
            {
                var e = got[path];
                Must(e.IsDir == fp.IsDir, $"{path} 类型不一致");
                if (!fp.IsDir) Must(e.Size == fp.Size, $"{path} 大小 {e.Size} ≠ 源 {fp.Size}");
                else Must(e.Size > 0, $"{path} 是目录但 FE 里的 InformationLength 为 0");
            }
            // 60 个文件的 STREAM 目录必然超过 1 块，验证 FID 没有跨块、所有条目都被读回
            var stream = img.Entries.Where(e => e.Path.StartsWith("/BDMV/STREAM/", StringComparison.Ordinal) && !e.IsDir).ToList();
            Must(stream.Count == 60, $"STREAM 回读 {stream.Count} 个文件，应为 60");
            var streamDir = img.Entries.First(e => e.Path == "/BDMV/STREAM");
            Must(streamDir.Size > 2048, $"STREAM 目录数据只有 {streamDir.Size} 字节，未覆盖跨块场景");
        });

        c.Item("S4 回读文件内容：所有文件从镜像读出的 SHA-256 与源文件一致（含 0 字节 / 1 字节 / 1MB+1 / 3MB）", () =>
        {
            var img = OpenUdf(iso1);
            var checkedFiles = 0;
            foreach (var e in img.Entries.Where(x => !x.IsDir))
            {
                var fp = fingerprints![e.Path];
                var data = img.ReadFile(e);
                var hash = Convert.ToHexString(SHA256.HashData(data));
                Must(hash == fp.Sha256, $"{e.Path} 内容不一致（{data.Length} / {e.Size} 字节）");
                checkedFiles++;
            }
            Must(checkedFiles == res1!.Files, $"只校验了 {checkedFiles} 个文件，应 {res1.Files} 个");
        });

        c.Item("S5 可复现：同一源目录连续两次输出逐字节相同，时间戳固定为 2020-01-01T00:00:00Z", () =>
        {
            var iso2 = Path.Combine(work, "disc1_again.iso");
            var res2 = UdfWriter.Write(src!, iso2, new UdfWriteOptions { VolumeId = "BDROM", Deterministic = true }, null);
            Must(res2.SizeBytes == res1!.SizeBytes, $"两次大小不同：{res1.SizeBytes} / {res2.SizeBytes}");
            Must(FileSha256(iso1!) == FileSha256(iso2), "同一源目录两次生成的 ISO SHA-256 不同");
            var fixedTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var img = OpenUdf(iso1);
            foreach (var e in img.Entries)
            {
                Must(e.Modified == fixedTime,
                     $"{e.Path} 的修改时间 {e.Modified?.ToString() ?? "无"} 不是固定的 2020-01-01T00:00:00Z");
            }
            // 非确定性模式下时间戳应是当前时间（只验证秒级合理，不参与可复现断言）
            var isoNow = Path.Combine(work, "disc1_now.iso");
            UdfWriter.Write(src!, isoNow, new UdfWriteOptions { VolumeId = "BDROM", Deterministic = false }, null);
            var imgNow = OpenUdf(isoNow);
            Must(imgNow.Entries.Any(e => e.Modified != fixedTime), "Deterministic=false 时时间戳不应还是固定值");
        });

        c.Item("S6 多 extent：1 MiB 分块写出 3 MiB 文件 → 3 个 long_ad extent，回读内容一致", () =>
        {
            var isoMulti = Path.Combine(work, "disc1_multiextent.iso");
            var r = UdfWriter.Write(src!, isoMulti, new UdfWriteOptions
            {
                VolumeId = "BDROM",
                Deterministic = true,
                MaxExtentBytes = 1024 * 1024,
            }, null);
            Must(r.Files == res1!.Files, "多 extent 模式文件数不一致");
            var img = OpenUdf(isoMulti);
            var big = img.Entries.First(e => e.Path == "/BDMV/STREAM/00058.m2ts");
            Must(big.Size == 3 * 1024 * 1024, $"3MB 文件回读大小 {big.Size}");
            Must(big.Extents.Count == 3, $"3MB/1MB 应该拆成 3 个 extent，实际 {big.Extents.Count}");
            var data = img.ReadFile(big);
            Must(data.Length == big.Size, $"回读长度 {data.Length} ≠ {big.Size}");
            Must(Convert.ToHexString(SHA256.HashData(data)) == fingerprints!["/BDMV/STREAM/00058.m2ts"].Sha256,
                 "多 extent 文件内容不一致");
            Must(img.Problems.Count == 0, "多 extent 镜像结构问题：" + string.Join("；", img.Problems.Take(5)));
        });

        c.Item("S7 卷标：非 ASCII 卷标写入 PVD/LVD/FSD 后能正确回读", () =>
        {
            var isoLabel = Path.Combine(work, "disc1_label.iso");
            UdfWriter.Write(src!, isoLabel, new UdfWriteOptions { VolumeId = "蓝光测试BD", Deterministic = true }, null);
            var img = OpenUdf(isoLabel);
            Must(img.VolumeId == "蓝光测试BD", $"回读卷标 \"{img.VolumeId}\"，应为 \"蓝光测试BD\"");
            Must(img.Problems.Count == 0, "卷标镜像结构问题：" + string.Join("；", img.Problems.Take(5)));
        });

        c.Item("S8 参数校验：源目录不存在 / 块大小不是 2048 时明确报错，且不留下半个 ISO", () =>
        {
            var bad = Path.Combine(work, "bad.iso");
            var thrown = 0;
            try { UdfWriter.Write(Path.Combine(work, "no_such_dir"), bad, new UdfWriteOptions(), null); }
            catch (DirectoryNotFoundException) { thrown++; }
            Must(thrown == 1, "源目录不存在时应抛 DirectoryNotFoundException");
            Must(!File.Exists(bad), "失败后不应留下部分 ISO");
            thrown = 0;
            try { UdfWriter.Write(src!, bad, new UdfWriteOptions { BlockSize = 4096 }, null); }
            catch (NotSupportedException) { thrown++; }
            Must(thrown == 1, "BlockSize=4096 时应抛 NotSupportedException");
            Must(!File.Exists(bad), "失败后不应留下部分 ISO");
        });

        c.Item("S9 IsoRunner 接线：BACKEND=udf（默认）走自写 UDF 并成功", () =>
        {
            var specs = new List<string>();
            var isoRun = Path.Combine(work, "disc1_runner_udf.iso");
            var r = IsoRunner.Run(new IsoRunner.Options
            {
                RootFolder = src!,
                IsoPath = isoRun,
                Label = "BDROM",
                Backend = "udf",
                Log = s => specs.Add(s),
            });
            Must(r.Ok, "IsoRunner(BACKEND=udf) 失败：" + r.Summary);
            Must(r.Backend == "udf", $"实际后端 {r.Backend}，应为 udf");
            Must(File.Exists(isoRun), "IsoRunner 没有生成 ISO");
            Must(specs.Any(s => s.Contains("自检通过：")), "日志里没有 UDF 自检结论");
            Must(specs.Any(s => s.Contains("UDF 标识: BEA01 → NSR03 → TEA01")), "日志里没有 NSR03 版本校验");
        });

        c.Item("S10 回退：UDF 后端失败时自动回退 ImgBurn 并给出提示", () =>
        {
            var ib = IsoRunner.FindImgBurn();
            if (ib == null)
            {
                c.Skip("S10 回退 ImgBurn", "未找到 ImgBurn.exe");
                return;
            }
            var specs = new List<string>();
            var isoRun = Path.Combine(work, "disc1_runner_fallback.iso");
            var r = IsoRunner.Run(new IsoRunner.Options
            {
                RootFolder = src!,
                IsoPath = isoRun,
                Label = "BDROM",
                Backend = "udf",
                ForceUdfFailure = true,
                Log = s => specs.Add(s),
            });
            Must(r.Ok, "回退 ImgBurn 后仍失败：" + r.Summary);
            Must(r.Backend == "imgburn", $"实际后端 {r.Backend}，应为 imgburn");
            Must(specs.Any(s => s.Contains("UDF 后端失败")), "日志里没有 UDF 失败提示");
            Must(specs.Any(s => s.Contains("回退 ImgBurn")), "日志里没有回退提示");
            Must(File.Exists(isoRun), "回退后没有生成 ISO");
        });

        c.Item("S11 回退失败提示：UDF 与 ImgBurn 都不可用时，Summary 同时给出两条原因", () =>
        {
            var specs = new List<string>();
            var r = IsoRunner.Run(new IsoRunner.Options
            {
                RootFolder = src!,
                IsoPath = Path.Combine(work, "disc1_runner_nofallback.iso"),
                Label = "BDROM",
                Backend = "udf",
                ForceUdfFailure = true,
                ImgBurnPathOverride = Path.Combine(work, "no_imgburn.exe"),
                Log = s => specs.Add(s),
            });
            Must(!r.Ok, "UDF 与 ImgBurn 都不可用时应失败");
            Must(r.Summary.Contains("UDF") && r.Summary.Contains("ImgBurn"),
                 "失败摘要没有同时说明 UDF 与 ImgBurn 的原因：" + r.Summary);
        });

        c.Item("S12 BACKEND 值解析：auto/udf → 先自写、imgburn → 直连、未知值 → 按 auto", () =>
        {
            Must(IsoRunner.NormalizeBackend("auto") == "udf", "auto 应解析为 udf 优先");
            Must(IsoRunner.NormalizeBackend("UDF") == "udf", "UDF 应解析为 udf 优先");
            Must(IsoRunner.NormalizeBackend("") == "udf", "空值应解析为 udf 优先");
            Must(IsoRunner.NormalizeBackend("imgburn") == "imgburn", "imgburn 应直连 ImgBurn");
            Must(IsoRunner.NormalizeBackend("Imgburn") == "imgburn", "大小写不敏感");
            Must(IsoRunner.NormalizeBackend("xxx") == "udf", "未知值应回退到 auto");
        });
    }

    // ================================================================ 素材合成

    private readonly record struct FileFingerprint(bool IsDir, long Size, string Sha256);

    /// <summary>合成一棵结构接近 BDMV 的目录树；大小与内容固定，便于逐字节比较。</summary>
    private static string BuildUdfTree(string tempDir, string name)
    {
        var root = Path.Combine(tempDir, name);
        var bdmv = Path.Combine(root, "BDMV");
        foreach (var d in new[] { "PLAYLIST", "CLIPINF", "STREAM", "AUXDATA", Path.Combine("META", "DL") })
            Directory.CreateDirectory(Path.Combine(bdmv, d));
        Directory.CreateDirectory(Path.Combine(root, "CERTIFICATE"));

        WritePattern(Path.Combine(bdmv, "index.bdmv"), 2048, 1);
        WritePattern(Path.Combine(bdmv, "MovieObject.bdmv"), 1234, 2);
        for (var i = 0; i < 40; i++)
            WritePattern(Path.Combine(bdmv, "PLAYLIST", $"{i:00000}.mpls"), 100 + i * 37, 10 + i);
        for (var i = 0; i < 5; i++)
            WritePattern(Path.Combine(bdmv, "CLIPINF", $"{i:00000}.clpi"), 1000 + i * 101, 60 + i);
        for (var i = 0; i < 60; i++)
        {
            long size = i switch
            {
                59 => 0,
                58 => 3 * 1024 * 1024,
                57 => 1024 * 1024 + 1,
                56 => 2048,
                _ => 100 + i * 53,
            };
            WritePattern(Path.Combine(bdmv, "STREAM", $"{i:00000}.m2ts"), size, 100 + i);
        }
        WritePattern(Path.Combine(bdmv, "AUXDATA", "tiny.bin"), 1, 99);
        WritePattern(Path.Combine(bdmv, "AUXDATA", "empty.bin"), 0, 98);
        WritePattern(Path.Combine(bdmv, "META", "DL", "bdmt_eng.xml"), 467, 97);
        WritePattern(Path.Combine(root, "CERTIFICATE", "BACKUP"), 1, 0);
        return root;
    }

    private static void WritePattern(string path, long size, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var buf = new byte[1 << 16];
        long written = 0;
        long counter = 0;
        while (written < size)
        {
            var n = (int)Math.Min(buf.Length, size - written);
            for (var i = 0; i < n; i++)
            {
                counter++;
                buf[i] = (byte)((seed + counter * 131 + (counter >> 8)) & 0xFF);
            }
            fs.Write(buf, 0, n);
            written += n;
        }
    }

    /// <summary>源目录指纹：相对路径 → (是否目录, 大小, 文件 SHA-256)。</summary>
    private static Dictionary<string, FileFingerprint> FingerprintTree(string root)
    {
        var result = new Dictionary<string, FileFingerprint>(StringComparer.Ordinal)
        {
            ["/"] = new FileFingerprint(true, 0, ""),
        };
        Walk(root, "");
        return result;

        void Walk(string dir, string rel)
        {
            var entries = Directory.EnumerateFileSystemEntries(dir).ToList();
            entries.Sort((a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
            foreach (var e in entries)
            {
                var name = Path.GetFileName(e);
                var childRel = rel.Length == 0 ? "/" + name : rel + "/" + name;
                if (Directory.Exists(e))
                {
                    result[childRel] = new FileFingerprint(true, 0, "");
                    Walk(e, childRel);
                }
                else
                {
                    var bytes = File.ReadAllBytes(e);
                    result[childRel] = new FileFingerprint(false, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
                }
            }
        }
    }

    private static UdfImage OpenUdf(string? isoPath)
    {
        if (isoPath == null || !File.Exists(isoPath)) throw new CheckFailed("S1 没有生成镜像");
        return UdfImage.Open(isoPath);
    }

    private static string FileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}
