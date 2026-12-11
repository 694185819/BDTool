using System.Diagnostics;
using System.IO;
using System.Text;
using BDTool.Engine;

namespace BDTool;

/// <summary>
/// 生成 UDF 2.50 的蓝光 ISO，并独立校验 UDF 版本。
/// 后端：默认先用自写 UDF（<see cref="UdfWriter"/>，不依赖 ImgBurn），
/// 失败自动回退 ImgBurn；也可在作业文件里用 BACKEND=udf|imgburn 指定。
/// </summary>
public static class IsoRunner
{
    public sealed class Options
    {
        public string RootFolder = "";     // 含 BDMV 的目录
        public string IsoPath = "";
        public string Label = "BDAREA";   // 实测：BDROM 会被部分播放器/CD2 判为无法识别
    /// <summary>空值兜底：调用方传空串时也用 BDAREA（避免落到 BDROM）。</summary>
    public string EffectiveLabel => string.IsNullOrWhiteSpace(Label) ? "BDAREA" : Label;
        /// <summary>后端：auto/udf（先自写，失败回退 ImgBurn）或 imgburn（只用 ImgBurn）。</summary>
        public string Backend = "auto";
        public Action<string>? Log;
        public Action<int, string>? Progress;
        public CancellationToken Token;

        /// <summary>自检用：强制 UDF 后端失败，验证回退路径。</summary>
        internal bool ForceUdfFailure;
        /// <summary>自检用：覆盖 ImgBurn 路径（可指向不存在的文件以验证回退失败提示）。</summary>
        internal string? ImgBurnPathOverride;
    }

    public sealed class Result
    {
        public bool Ok;
        public long Size;
        public string Backend = "";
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

    /// <summary>作业文件里的 BACKEND= 值规范化：auto/udf/imgburn，无法识别时按 auto。</summary>
    public static string NormalizeBackend(string? raw)
    {
        var v = (raw ?? "").Trim().ToLowerInvariant();
        return v switch
        {
            "" or "auto" or "udf" => "udf",
            "imgburn" or "imagerun" => "imgburn",
            "imapi2" or "bdmv2iso" => "imapi2",
            _ => "udf",
        };
    }

    public static Result Run(Options o)
    {
        var r = new Result();
        void L(string s) => o.Log?.Invoke(s);
        void P(int pct, string msg) => o.Progress?.Invoke(Math.Clamp(pct, 0, 100), msg);
        string? udfError = null;

        try
        {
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
            var log = Path.Combine(Path.GetTempPath(), "bdtool_imgburn_" + Environment.ProcessId + ".log");
            if (File.Exists(log)) File.Delete(log);
            var strayIsoLog = o.IsoPath + ".log";
            var strayMds = Path.ChangeExtension(o.IsoPath, ".mds");   // ImgBurn 生成的是 名字.mds
            if (File.Exists(strayIsoLog)) { try { File.Delete(strayIsoLog); } catch { } L("已移除遗留的 ISO 日志"); }

            var backend = NormalizeBackend(o.Backend);
            // 实测：自研 UDF 写入器产出的镜像，部分播放器/CD2 会判为"无法识别的文件格式"；
            // 有 ImgBurn 时 auto 直接走 ImgBurn（卷标仍用 BDAREA）
            var rawBackend = (o.Backend ?? "").Trim().ToLowerInvariant();
            if (rawBackend is "" or "auto")
            {
                backend = FindImgBurn() != null ? "imgburn" : "imapi2";
                L(backend == "imgburn"
                    ? "后端：ImgBurn（自研 UDF 在部分播放器上兼容性不足，自动优先 ImgBurn）"
                    : "后端：IMAPI2（未找到 ImgBurn，改用系统 imapi2fs）");
            }
            L($"后端：{backend switch { "imgburn" => "ImgBurn", "imapi2" => "IMAPI2（系统 imapi2fs）", _ => "自写 UDF 2.50（失败自动回退 ImgBurn）" }}");

            if (backend == "imapi2")
            {
                var ires = Imapi2Iso.Write(o.RootFolder, o.IsoPath, o.EffectiveLabel, L);
                if (!ires.Ok) { r.Ok = false; r.Summary = ires.Message; return r; }
                VerifyUdfVersion(o.IsoPath, L);
                r.Size = ires.Size;
                r.Backend = "imapi2";
                r.Ok = true;
                r.Summary = ires.Message;
                L("========== " + r.Summary + " ==========");
                P(100, "完成");
                return r;
            }
            if (backend != "imgburn")
            {
                try
                {
                    var ures = RunUdf(o, L, P);
                    if (!File.Exists(o.IsoPath)) throw new IOException("ISO 未生成");
                    VerifyUdfVersion(o.IsoPath, L);
                    r.Size = ures.SizeBytes;
                    r.Backend = "udf";
                    r.Ok = true;
                    r.Summary = $"ISO 完成（UDF 2.50 自写，{Gb(ures.SizeBytes)}，{ures.Files} 个文件）";
                    L($"ISO: {r.Size:N0} 字节 ({Gb(r.Size)})");
                    L("========== " + r.Summary + " ==========");
                    P(100, "完成");
                    return r;
                }
                catch (OperationCanceledException)
                {
                    r.Summary = "已取消";
                    return r;
                }
                catch (Exception ex) when (!o.Token.IsCancellationRequested)
                {
                    udfError = ex.Message;
                    L("⚠ UDF 后端失败：" + ex.Message);
                    L("回退 ImgBurn 后端…");
                }
            }

            // ---------- ImgBurn 后端（保留原有行为，作为回退） ----------
            var ib = o.ImgBurnPathOverride ?? FindImgBurn() ?? throw new FileNotFoundException(
                udfError == null ? "未找到 ImgBurn.exe" : $"UDF 后端失败（{udfError}），且未找到 ImgBurn.exe");
            if (!File.Exists(ib))
                throw new FileNotFoundException(
                    udfError == null ? $"未找到 ImgBurn：{ib}" : $"UDF 后端失败（{udfError}），且 ImgBurn 不可用：{ib}");
            if (backend == "imgburn") L("UDF：跳过（BACKEND=imgburn）");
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
                "/VOLUMELABEL", o.EffectiveLabel,
                "/ROOTFOLDER","YES",
                "/START","/CLOSE","/NOIMAGEDETAILS","/NOSAVESETTINGS",
                "/OVERWRITE","YES",
                "/LOG", log,
            }) psi.ArgumentList.Add(a);

            L($"ImgBurn: {ib}");
            L($"源 {Gb(totalSrc)} → {o.IsoPath}");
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
            L($"ISO: {r.Size:N0} 字节 ({Gb(r.Size)})");

            P(97, "校验 UDF");
            VerifyUdfVersion(o.IsoPath, L);

            if (File.Exists(log))
            {
                var line = File.ReadAllLines(log).FirstOrDefault(x => x.Contains("Image File System"));
                if (line != null) L("ImgBurn: " + line[(line.IndexOf('I') + 1)..].Trim());
                try { File.Delete(log); } catch { }   // 临时日志用完即删
            }

            foreach (var stray in new[] { strayIsoLog, strayMds }) { try { if (File.Exists(stray)) File.Delete(stray); } catch { } }


            r.Ok = true;
            r.Backend = "imgburn";
            r.Summary = $"ISO 完成（ImgBurn，{Gb(r.Size)}）";
            if (udfError != null) r.Summary = $"ISO 完成（UDF 失败已回退 ImgBurn，{Gb(r.Size)}）";
            P(100, "完成");
            return r;
        }
        catch (Exception ex)
        {
            r.Ok = false;
            r.Backend = "";
            r.Summary = udfError != null
                ? $"UDF 后端失败（{udfError}），回退 ImgBurn 也失败（{ex.Message}）"
                : ex.Message;
            L("封装失败：" + r.Summary);
            return r;
        }
    }

    private static UdfWriteResult RunUdf(Options o, Action<string> L, Action<int, string> P)
    {
        if (o.ForceUdfFailure) throw new InvalidOperationException("测试注入：强制 UDF 后端失败");
        var ures = UdfWriter.Write(o.RootFolder, o.IsoPath, new UdfWriteOptions
        {
            VolumeId = o.EffectiveLabel,
            Deterministic = true,
            Progress = (p, msg) => P(p, msg),
            Token = o.Token,
        }, L);
        return ures;
    }

    /// <summary>独立校验镜像的 UDF 版本标识（VRS 里必须是 BEA01/NSR03/TEA01）。</summary>
    private static void VerifyUdfVersion(string isoPath, Action<string> L)
    {
        using var fs = new FileStream(isoPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[2048];
        var ids = new List<string>();
        for (var s = 16; s <= 18; s++)
        {
            fs.Seek(s * 2048L, SeekOrigin.Begin);
            fs.ReadExactly(buf);
            ids.Add(Encoding.ASCII.GetString(buf, 1, 5));
        }
        L("UDF 标识: " + string.Join(" → ", ids));
        if (!ids.Contains("NSR03")) throw new InvalidDataException("UDF 版本不是 2.00 以上");
    }

    private static string Gb(long bytes) => (bytes / 1024.0 / 1024 / 1024).ToString("F2") + " GB";
}
