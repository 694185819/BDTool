using System.IO;
using BDTool.Models;

namespace BDTool.Engine;

public static partial class SelfTest
{
    private static void RunOutputSafety(Checklist c, string tempDir)
    {
        c.Line("【安全】构建、替换与镜像提交");
        var root = Path.Combine(tempDir, "output-safety");
        var src = Path.Combine(root, "source", "BDMV");
        var lists = Directory.CreateDirectory(Path.Combine(src, "PLAYLIST")).FullName;
        File.WriteAllBytes(Path.Combine(lists, "00001.mpls"), BuildSimpleMpls(0));
        File.WriteAllBytes(Path.Combine(lists, "00002.mpls"), BuildSynthMpls(new[]
        {
            new SynthPiSpec { Clip = "00001", OutTime = 90000 },
            new SynthPiSpec { Clip = "00002", OutTime = 90000 }
        }, marks: null));

        c.Item("V117-1 SDR、UHD SDR 和 HDR 使用各自亮度", () =>
        {
            var v = new StreamEntry { RawFormat = 6, DynamicRangeType = 0 };
            Must(SubtitleJob.Profile(v) == ("bluray","235"), "SDR");
            v.RawFormat = 8;
            Must(SubtitleJob.Profile(v) == ("uhd","235"), "UHD SDR");
            foreach (int dr in new[] { 1, 2 })
            {
                v.DynamicRangeType = dr;
                Must(SubtitleJob.Profile(v) == ("uhd","140"), "HDR");
            }
        });
        c.Item("V117-2 UHD 可使用 1080p 字幕画布，其他不匹配仍提示", () =>
        {
            Must(SubtitleJob.Fits(1920,1080,3840,2160) && SubtitleJob.Fits(3840,2160,3840,2160)
                && !SubtitleJob.Fits(1280,720,3840,2160) && !SubtitleJob.Fits(3840,2160,1920,1080), "画布匹配错误");
        });
        c.Item("V117-3 同名字幕隔离，拒绝非零退出码、缺失或损坏文件", () =>
        {
            var a = SubtitleJob.CreateOutput("a/test.srt");
            var b = SubtitleJob.CreateOutput("b/test.ass");
            try
            {
                File.WriteAllBytes(a, BuildSyntheticSup(new long[] { 90000 }, out _));
                Must(a != b && SubtitleJob.Accept(0,a) && !SubtitleJob.Accept(1,a)
                    && !SubtitleJob.Accept(0,b), "复用上次输出");
                File.WriteAllBytes(b, File.ReadAllBytes(a)[..^13]);
                Must(!SubtitleJob.Accept(0,b), "接受未写完的字幕");
                File.WriteAllBytes(b, new byte[64]);
                Must(!SubtitleJob.Accept(0,b), "接受损坏字幕");
            }
            finally { SubtitleJob.Clean(a); SubtitleJob.Clean(b); }
        });
        c.Item("V117-4 不完整的体检不判可刻盘", () =>
        {
            foreach (var r in new[] { new DiscCheckResult(), new DiscCheckResult { Warnings=1 },
                         new DiscCheckResult { Oks=5, Skipped=1 }, new DiscCheckResult { Warnings=1, Skipped=2 } })
                Must(!r.Verdict.Contains("可刻盘"), r.Verdict);
        });
        c.Item("V117-5 主片选择按实际片段去重，忽略无主视频的列表", () =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(root,"rank","STREAM")).FullName;
            var loop = new Playlist();
            var main = new Playlist();
            var other = new Playlist();
            PlayItem Video(string clip) => new PlayItem { Clip=clip, Streams={ new StreamEntry { Kind="主视频" } } };
            File.WriteAllBytes(Path.Combine(folder,"00001.m2ts"), new byte[4]);
            File.WriteAllBytes(Path.Combine(folder,"00002.m2ts"), new byte[7]);
            for (int i=0; i<8; i++) loop.PlayItems.Add(Video("00001"));
            main.PlayItems.Add(Video("00002"));
            other.PlayItems.Add(new PlayItem { Clip="00002", Streams={ new StreamEntry { Kind="次视频" } } });
            Must(DiscDiagnosis.FindMainPlaylist(new() { loop, other, main }, Path.Combine(root,"rank")) == main, "主片错误");
        });
        c.Item("V117-6 自动模式启动 ImgBurn 失败后改用 IMAPI2，手动指定时保留失败", () =>
        {
            if (Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage") == null)
            {
                c.Skip("V117-6", "未安装 IMAPI2FS");
                return;
            }
            var bad = Path.Combine(root,"invalid-imgburn.exe");
            File.WriteAllBytes(bad, new byte[32]);
            var opts = new IsoRunner.Options { RootFolder = BuildUdfTree(root,"auto-iso"),
                IsoPath = Path.Combine(root,"auto.iso"), ImgBurnPathOverride=bad, Backend="auto" };
            var r = IsoRunner.Run(opts);
            Must(r.Ok && r.Backend=="imapi2", r.Summary);
            var hash = FileSha256(opts.IsoPath);
            opts.Backend = "imgburn";
            Must(!IsoRunner.Run(opts).Ok && FileSha256(opts.IsoPath)==hash, "手动模式意外覆盖");
        });

        var previous = Path.Combine(root, "old");
        var marker = Path.Combine(Directory.CreateDirectory(Path.Combine(previous, "BDMV")).FullName, "keep");
        File.WriteAllText(marker, "existing");
        BuildRunner.Result Request(string playlist, string destination, string clip = "00001") =>
            BuildRunner.Run(new BuildRunner.Options
            {
                SourceBdmv = src, OutputRoot = destination, PlaylistFile = playlist, Clip = clip
            });

        c.Item("SAFE01 拒绝多段不清理旧成品", () =>
        {
            var r = Request("00002.mpls", previous);
            Must(!r.Ok && r.Summary.Contains("PlayItem"), "未在多段预检阶段拒绝：" + r.Summary);
            Must(File.ReadAllText(marker) == "existing", "旧成品丢失");
        });
        c.Item("SAFE02 旧成品及旁边的 BDMV.old 均受保护", () =>
        {
            var other = Path.Combine(Directory.CreateDirectory(Path.Combine(previous, "BDMV.old")).FullName, "keep");
            File.WriteAllText(other, "backup");
            var r = Request("00001.mpls", previous);
            Must(!r.Ok && r.Summary.Contains("已有"), "未拒绝非空盘目录");
            Must(File.ReadAllText(marker) == "existing" && File.ReadAllText(other) == "backup", "旧文件被改动");
        });
        c.Item("SAFE03 输出等于源盘、位于源内或片段错配均拒绝", () =>
        {
            var child = Path.Combine(src, "child");
            Must(!Request("00001.mpls", Directory.GetParent(src)!.FullName).Ok, "允许覆盖源盘");
            Must(!Request("00001.mpls", child).Ok && !Directory.Exists(child), "在源盘内创建输出");
            var dest = Path.Combine(root, "wrong");
            Must(!Request("00001.mpls", dest, "00009").Ok && !Directory.Exists(dest), "片段错配未拒绝");
        });
        c.Item("SAFE04 取消只清理此任务的临时目录", () =>
        {
            var dest = Path.Combine(root, "cancel");
            using (var job = new DiscOutput(src, dest, _ => { }))
            {
                Directory.CreateDirectory(job.Bdmv);
                File.WriteAllText(Path.Combine(job.Bdmv, "partial"), "test");
                try { job.Publish(new CancellationToken(true)); throw new CheckFailed("未响应取消"); }
                catch (OperationCanceledException) { }
            }
            Must(!Directory.EnumerateFileSystemEntries(dest).Any(), "取消后残留半成品");
        });
        c.Item("SAFE05 发布前目标被占用则保留后来者", () =>
        {
            using var job = new DiscOutput(src, Path.Combine(root, "occupied"), _ => { });
            Directory.CreateDirectory(job.Bdmv);
            var path = Path.Combine(Directory.CreateDirectory(job.FinalBdmv).FullName, "other");
            File.WriteAllText(path, "other");
            try { job.Publish(default); throw new CheckFailed("错误覆盖并发输出"); }
            catch (IOException) { }
            Must(File.ReadAllText(path) == "other", "并发写入的文件被改动");
        });
        c.Item("SAFE06 发布目录不含分段字幕、报告或工作文件", () =>
        {
            var dest = Path.Combine(root, "success");
            using (var job = new DiscOutput(src, dest, _ => { }))
            {
                Directory.CreateDirectory(job.Bdmv);
                Directory.CreateDirectory(Path.Combine(job.Work, "CERTIFICATE"));
                Directory.CreateDirectory(Path.Combine(job.Work, "_sup"));
                File.WriteAllText(job.Report, "report");
                job.Publish(default);
            }
            Must(Directory.GetFileSystemEntries(dest).Length == 2 && Directory.Exists(Path.Combine(dest, "BDMV"))
                && Directory.Exists(Path.Combine(dest, "CERTIFICATE")), "成品目录混入临时数据");
        });

        var pi = MplsParser.Parse(Path.Combine(lists, "00001.mpls")).PlayItems.Single();
        var audio = pi.Streams.Single(s => s.Pid == 0x1100);
        var replacement = new NewTrack { MediaKind = NewTrack.KindAudio, Replaces = audio };
        c.Item("SAFE07 撤销替换不遗留删除请求", () =>
        {
            var pending = new List<NewTrack> { replacement };
            Must(NewTrack.Removals(pi, pending).SetEquals(new ushort[] { audio.Pid }), "替换缺少原轨");
            pending.Clear();
            Must(!audio.Marked && NewTrack.Removals(pi, pending).Count == 0, "撤销后仍会删除");
        });
        c.Item("SAFE08 跨播放项、重复替换均中止", () =>
        {
            var other = MplsParser.Parse(Path.Combine(lists, "00001.mpls")).PlayItems.Single();
            try { NewTrack.Removals(other, new[] { replacement }); throw new CheckFailed("串入其他播放项"); }
            catch (InvalidOperationException) { }
            try { NewTrack.Removals(pi, new[] { replacement, replacement }); throw new CheckFailed("重复替换"); }
            catch (InvalidOperationException) { }
        });
        c.Item("SAFE09 3D 同 PID 先拒绝，不能退化为仅删除", () =>
        {
            var dest = Path.Combine(root, "dual");
            Directory.CreateDirectory(Path.Combine(dest, "PLAYLIST"));
            var tracks = new List<TrackSpec> { new() { Kind = TrackKind.Audio, Pid = audio.Pid, Path = "missing.ac3" } };
            try
            {
                DualPathBuilder.Build(src, dest, "00001.mpls", tracks, 0x1200, new HashSet<ushort> { audio.Pid }, _ => { });
                throw new CheckFailed("未拒绝 3D 同 PID");
            }
            catch (InvalidDataException ex) { Must(ex.Message.Contains("同 PID"), ex.Message); }
            Must(!Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Any(), "已开始写入");
        });

        c.Item("SAFE10 镜像后端失败、取消均保留原 ISO、日志及 MDS", () =>
        {
            var source = BuildUdfTree(root, "iso-source");
            var target = Path.Combine(root, "existing.iso");
            var keep = new[] { target, target + ".log", Path.ChangeExtension(target, ".mds") };
            foreach (var p in keep) File.WriteAllText(p, "original");
            var o = new IsoRunner.Options
            {
                RootFolder = source, IsoPath = target, Backend = "udf", ForceUdfFailure = true,
                ImgBurnPathOverride = Path.Combine(root, "missing-ImgBurn.exe")
            };
            var failed = IsoRunner.Run(o);
            Must(!failed.Ok && failed.Summary.Contains("ImgBurn"), "未触发回退失败");
            o.Token = new CancellationToken(true);
            Must(!IsoRunner.Run(o).Ok, "未响应取消");
            Must(keep.All(p => File.ReadAllText(p) == "original"), "旧镜像或同名侧文件被改变");
            Must(!Directory.EnumerateDirectories(root, ".bdtool-iso-*").Any(), "ISO 工作目录未清理");
        });
        c.Item("SAFE11 新镜像验证后替换，已有侧文件不变", () =>
        {
            var target = Path.Combine(root, "replace.iso");
            File.WriteAllText(target, "old");
            File.WriteAllText(target + ".log", "keep");
            var r = IsoRunner.Run(new IsoRunner.Options
            {
                RootFolder = BuildUdfTree(root, "iso-success"), IsoPath = target, Backend = "udf"
            });
            Must(r.Ok && new FileInfo(target).Length == r.Size && r.Size > 0, r.Summary);
            Must(File.ReadAllText(target + ".log") == "keep", "误删用户日志");
        });
        c.Item("SAFE12 提交时目标被独占，旧镜像不变", () =>
        {
            var target = Path.Combine(root, "locked.iso");
            File.WriteAllText(target, "locked");
            var options = new IsoRunner.Options
            {
                RootFolder = BuildUdfTree(root, "iso-locked"), IsoPath = target, Backend = "udf"
            };
            using (var handle = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None))
                Must(!IsoRunner.Run(options).Ok, "目标被占用仍然替换");
            Must(File.ReadAllText(target) == "locked", "提交失败破坏旧镜像");
            Must(!Directory.EnumerateDirectories(root, ".bdtool-iso-*").Any(), "ISO 临时目录未清理");
        });
        c.Item("SAFE13 多段字幕缺片段时拒绝写入不一致的播放列表", () =>
        {
            var sup = Path.Combine(root, "partial.sup");
            File.WriteAllBytes(sup, BuildSegmentedSup((9000, 8500, 0x16, 12), (9000, 8500, 0x80, 0)));
            var dest = Path.Combine(root, "partial");
            var result = GuiTasks.RunBranchInjection(new GuiTasks.BranchJob
            {
                SourceBdmv = src, OutputRoot = dest, SupPath = sup,
                MplsPath = Path.Combine(lists, "00002.mpls")
            }, null, null, default);
            Must(!result.Ok && result.Summary.Contains("没有字幕"), "未能在复制前拒绝：" + result.Summary);
            Must(!Directory.Exists(Path.Combine(dest, "BDMV")), "留下半成品");
        });
        c.Item("SAFE14 同名的外盘播放列表不可用于当前盘", () =>
        {
            var foreign = Directory.CreateDirectory(Path.Combine(root, "another", "BDMV", "PLAYLIST")).FullName;
            var wrong = Path.Combine(foreign, "00002.mpls");
            File.Copy(Path.Combine(lists, "00001.mpls"), wrong);
            var sup = Path.Combine(root, "foreign.sup");
            File.WriteAllBytes(sup, Array.Empty<byte>());
            var dest = Path.Combine(root, "foreign");
            var result = GuiTasks.RunBranchInjection(new GuiTasks.BranchJob
            {
                SourceBdmv = src, OutputRoot = dest, SupPath = sup, MplsPath = wrong
            }, null, null, default);
            Must(!result.Ok && result.Summary.Contains("不属于当前源盘") && !Directory.Exists(dest),
                "外盘播放列表未在写入前拒绝：" + result.Summary);
        });
        c.Item("SAFE15 ISO 报告不能覆盖镜像、任务或源文件", () =>
        {
            var iso = Path.Combine(root, "saved.iso");
            var job = Path.Combine(root, "job.txt");
            var source = Directory.GetParent(src)!.FullName;
            IsoRunner.ValidateJobPaths(source, iso, Path.Combine(root, "safe.txt"), job);
            foreach (var bad in new[] { Path.Combine(root, ".", "SAVED.ISO"), job, Path.Combine(lists, "00001.mpls") })
            {
                try { IsoRunner.ValidateJobPaths(source, iso, bad, job); throw new CheckFailed("接受了冲突路径 " + bad); }
                catch (InvalidDataException) { }
            }
        });
    }
}
