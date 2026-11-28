using System.Diagnostics;
using System.IO;
using System.Text;

namespace BDTool;

/// <summary>调用 ImgBurn 生成 UDF 2.50 的蓝光 ISO，并独立校验 UDF 版本。</summary>
public static class IsoRunner
{
    public sealed class Options
    {
        public string RootFolder = "";     // 含 BDMV 的目录
        public string IsoPath = "";
        public string Label = "BDROM";
        public Action<string>? Log;
        public Action<int, string>? Progress;
        public CancellationToken Token;
    }

    public sealed class Result
    {
        public bool Ok;
        public long Size;
        public string Summary = "";
    }

    public static string? FindImgBurn()
    {
        var cands = new[]
        {
            @"C:\BDTool\ImgBurn\ImgBurn.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ImgBurn", "ImgBurn.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ImgBurn", "ImgBurn.exe"),
        };
        return cands.FirstOrDefault(File.Exists);
    }

    public static Result Run(Options o)
    {
        var r = new Result();
        void L(string s) => o.Log?.Invoke(s);
        void P(int pct, string msg) => o.Progress?.Invoke(Math.Clamp(pct, 0, 100), msg);

        try
        {
            var ib = FindImgBurn() ?? throw new FileNotFoundException("未找到 ImgBurn.exe");
            if (!Directory.Exists(Path.Combine(o.RootFolder, "BDMV")))
                throw new DirectoryNotFoundException("源目录下没有 BDMV");
            // 成品目录必须干净：只允许 BDMV / CERTIFICATE
            var strays = Directory.EnumerateFileSystemEntries(o.RootFolder)
                .Where(p => !Path.GetFileName(p).Equals("BDMV", StringComparison.OrdinalIgnoreCase)
                         && !Path.GetFileName(p).Equals("CERTIFICATE", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (strays.Count > 0)
                throw new InvalidDataException(
                    "成品目录里有无关内容，拒绝打包（会被封进镜像）："
                    + string.Join("、", strays.Take(5).Select(Path.GetFileName)));

            // 输出不能放在成品目录里
            var rootFull = Path.GetFullPath(o.RootFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(o.IsoPath).StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ISO 不能输出到成品目录内部");

            // 空间检查
            long srcBytes = Directory.GetFiles(o.RootFolder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            var drive = Path.GetPathRoot(Path.GetFullPath(o.IsoPath)) ?? "";
            try
            {
                var di = new DriveInfo(drive);
                long need = (long)(srcBytes * 1.05) + 64L * 1024 * 1024;
                if (di.AvailableFreeSpace < need)
                    throw new InvalidDataException(
                        $"目标盘空间不足：需要 {need / 1024.0 / 1024 / 1024:F1} GB，剩余 {di.AvailableFreeSpace / 1024.0 / 1024 / 1024:F1} GB");
            }
            catch (InvalidDataException) { throw; }
            catch { }
            // 播放器（如 PowerDVD）靠根目录的 CERTIFICATE 识别合法光盘
            var cert = Path.Combine(o.RootFolder, "CERTIFICATE");
            if (!Directory.Exists(cert))
            {
                Directory.CreateDirectory(cert);
                File.WriteAllBytes(Path.Combine(cert, "BACKUP"), new byte[1]);
                L("已补建 CERTIFICATE\\BACKUP（光盘识别所需）");
            // 成品根目录只保留 BDMV / CERTIFICATE，清掉构建报告等杂物
            foreach (var stray in new[] { "build_report.txt" })
            {
                var p = Path.Combine(o.RootFolder, stray);
                if (File.Exists(p)) { File.Delete(p); L("已从根目录移除 " + stray); }
            }
            }

            if (File.Exists(o.IsoPath)) File.Delete(o.IsoPath);
            var log = o.IsoPath + ".log";
            if (File.Exists(log)) File.Delete(log);

            long totalSrc = Directory.GetFiles(o.RootFolder, "*", SearchOption.AllDirectories)
                                     .Sum(f => new FileInfo(f).Length);
            long expected = (long)(totalSrc * 1.12) + 10L * 1024 * 1024;

            var psi = new ProcessStartInfo(ib)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[]
            {
                "/MODE","BUILD","/BUILDMODE","IMAGEFILE",
                "/SRC", o.RootFolder, "/DEST", o.IsoPath,
                "/FILESYSTEM","UDF","/UDFREVISION","2.50",
                "/VOLUMELABEL", o.Label,
                "/ROOTFOLDER","YES",
                "/START","/CLOSE","/NOIMAGEDETAILS","/NOSAVESETTINGS",
                "/OVERWRITE","YES",
                "/LOG", log,
            }) psi.ArgumentList.Add(a);

            L($"ImgBurn: {ib}");
            L($"源 {totalSrc / 1024.0 / 1024 / 1024:F2} GB → {o.IsoPath}");
            P(0, "封装中");

            using (var p = Process.Start(psi) ?? throw new IOException("无法启动 ImgBurn"))
            {
                while (!p.WaitForExit(500))
                {
                    if (o.Token.IsCancellationRequested)
                    {
                        try { p.Kill(true); } catch { }
                        break;
                    }
                    long cur = File.Exists(o.IsoPath) ? new FileInfo(o.IsoPath).Length : 0;
                    P((int)Math.Min(96, cur * 96 / Math.Max(1, expected)), $"封装中 {cur / 1024 / 1024 / 1024.0:F1} GB");
                }
                if (o.Token.IsCancellationRequested)
                {
                    r.Summary = "已取消";
                    return r;
                }
                L($"ImgBurn 退出码 {p.ExitCode}");
            }

            if (!File.Exists(o.IsoPath)) throw new IOException("ISO 未生成");
            r.Size = new FileInfo(o.IsoPath).Length;
            L($"ISO: {r.Size:N0} 字节 ({r.Size / 1024.0 / 1024 / 1024:F2} GB)");

            P(97, "校验 UDF");
            using (var fs = new FileStream(o.IsoPath, FileMode.Open, FileAccess.Read))
            {
                var buf = new byte[2048];
                var ids = new List<string>();
                for (int s = 16; s <= 18; s++)
                {
                    fs.Seek(s * 2048L, SeekOrigin.Begin);
                    fs.Read(buf, 0, 2048);
                    ids.Add(Encoding.ASCII.GetString(buf, 1, 5));
                }
                L("UDF 标识: " + string.Join(" → ", ids));
                if (!ids.Contains("NSR03")) throw new InvalidDataException("UDF 版本不是 2.00 以上");
            }

            if (File.Exists(log))
            {
                var line = File.ReadAllLines(log).FirstOrDefault(x => x.Contains("Image File System"));
                if (line != null) L("ImgBurn: " + line.Substring(line.IndexOf('I') + 1).Trim());
            }

            r.Ok = true;
            r.Summary = $"ISO 完成（{r.Size / 1024.0 / 1024 / 1024:F2} GB）";
            P(100, "完成");
            return r;
        }
        catch (Exception ex)
        {
            r.Ok = false;
            r.Summary = ex.Message;
            L("封装失败：" + ex.Message);
            return r;
        }
    }
}
