using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace BDTool.Engine;

/// <summary>
/// IMAPI2（Windows 自带 imapi2fs.dll）后端：与 BDMV2ISO 同一套机制，不依赖外部 exe。
/// 关键点：必须把 UDFRevision 设为 0x0250，默认的 0x0102（UDF 1.02）蓝光播放器不认。
/// </summary>
public static class Imapi2Iso
{
    private const int FsiFileSystemUDF = 4;   // 只写 UDF（7 会带 ISO9660+Joliet，VRS 变成 CD001，蓝光不认）
    private const int Udf250 = 0x0250;

    public sealed class Result
    {
        public bool Ok;
        public long Size;
        public string Message = "";
    }

    public static Result Write(string srcRoot, string isoPath, string volumeLabel, Action<string>? log = null)
    {
        var r = new Result();
        object? fsi = null;
        object? root = null;
        object? result = null;
        try
        {
            var t = Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage")
                    ?? throw new InvalidOperationException("IMAPI2 不可用（找不到 IMAPI2FS.MsftFileSystemImage）");
            fsi = Activator.CreateInstance(t)!;
            dynamic d = fsi;

            d.FileSystemsToCreate = FsiFileSystemUDF;
            d.UDFRevision = Udf250;
            d.VolumeName = string.IsNullOrWhiteSpace(volumeLabel) ? "BDAREA" : volumeLabel;
            // 解除默认介质容量上限（否则添加超过 ~8.5 GB 的文件会报"大小超过当前配置的限制"）
            d.FreeMediaBlocks = 60_000_000;   // 60M 块 × 2 KB ≈ 120 GB

            if (d.UDFRevision != Udf250)
                throw new InvalidOperationException($"UDF 修订设置失败（当前 0x{d.UDFRevision:X4}）");

            log?.Invoke($"IMAPI2：UDF 0x{d.UDFRevision:X4}，卷标 {d.VolumeName}");
            log?.Invoke("IMAPI2：扫描源目录…");

            root = d.Root;
            dynamic dr = root;
            dr.AddTree(Path.GetFullPath(srcRoot), false);

            log?.Invoke("IMAPI2：生成文件系统镜像…");
            result = d.CreateResultImage();
            dynamic dres = result;
            int blockSize = dres.BlockSize;
            int totalBlocks = dres.TotalBlocks;
            long expected = (long)blockSize * totalBlocks;
            log?.Invoke($"IMAPI2：镜像 {expected / 1024.0 / 1024 / 1024:F2} GB（{totalBlocks:N0} 块 × {blockSize} 字节）");

            object imageStream = dres.ImageStream;
            var comStream = (IStream)imageStream;

            if (File.Exists(isoPath)) File.Delete(isoPath);
            using (var outFs = new FileStream(isoPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buf = new byte[1 << 20];
                IntPtr read = Marshal.AllocHGlobal(4);
                try
                {
                    while (true)
                    {
                        comStream.Read(buf, buf.Length, read);
                        int n = Marshal.ReadInt32(read);
                        if (n <= 0) break;
                        outFs.Write(buf, 0, n);
                    }
                }
                finally { Marshal.FreeHGlobal(read); }
            }

            r.Size = new FileInfo(isoPath).Length;
            r.Ok = true;
            r.Message = $"ISO 完成（IMAPI2，{r.Size / 1024.0 / 1024 / 1024:F2} GB）";
            log?.Invoke(r.Message);
            return r;
        }
        catch (Exception ex)
        {
            r.Ok = false;
            r.Message = "IMAPI2 失败：" + ex.Message;
            log?.Invoke(r.Message);
            return r;
        }
        finally
        {
            for (var o = result; o != null; o = null) if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
            if (root != null && Marshal.IsComObject(root)) Marshal.ReleaseComObject(root);
            if (fsi != null && Marshal.IsComObject(fsi)) Marshal.ReleaseComObject(fsi);
        }
    }
}
