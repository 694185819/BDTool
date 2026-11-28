using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using L = BDTool.Localization.Strings;

namespace BDTool.Engine;

/// <summary>更新检查结果的状态（网络 / 接口失败不算“没有更新”，GUI 与命令行要分开提示）。</summary>
public enum UpdateCheckStatus
{
    /// <summary>成功取到 GitHub 最新 Release（是否有更新看 <see cref="UpdateCheckResult.HasUpdate"/>）。</summary>
    Ok,

    /// <summary>网络 / 接口 / 返回内容异常；<see cref="UpdateCheckResult.ErrorMessage"/> 给出原因。</summary>
    NetworkError,
}

/// <summary>Release 里一个可下载资产（zip）。Digest 来自 GitHub API 的 digest 字段（sha256:...），可能为空。</summary>
public sealed record UpdateAsset(string Name, string DownloadUrl, long Size, string? Digest);

/// <summary>GitHub 最新 Release（只取自动更新需要的字段）。</summary>
public sealed class ReleaseInfo
{
    public string TagName { get; init; } = "";
    public string Name { get; init; } = "";
    public string Body { get; init; } = "";
    public string PublishedAt { get; init; } = "";
    public List<UpdateAsset> Assets { get; } = new();
}

/// <summary>一次更新检查的结果：当前版本 / 最新版本 / 是否有更新 / 选中的 win-x64 zip 资产。</summary>
public sealed class UpdateCheckResult
{
    public UpdateCheckStatus Status { get; init; } = UpdateCheckStatus.Ok;
    public string CurrentVersion { get; init; } = UpdateChecker.CurrentVersion;
    public string? LatestTag { get; init; }
    public string? LatestVersion { get; init; }
    public bool HasUpdate { get; init; }
    public ReleaseInfo? Release { get; init; }
    public UpdateAsset? Asset { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>Release 说明（可能为空）。</summary>
    public string Body => Release?.Body ?? "";

    /// <summary>给命令行 / GUI 用的一行结论。</summary>
    public string Summary => Status != UpdateCheckStatus.Ok
        ? $"check failed: {ErrorMessage}"
        : HasUpdate ? $"update available: {CurrentVersion} -> {LatestVersion}" : $"up to date: {CurrentVersion}";
}

/// <summary>下载进度；Total 为 0 表示服务器没给 Content-Length（Percent = -1）。</summary>
public sealed record DownloadProgress(long Received, long Total, int Percent);

/// <summary>zip 载荷校验结果：条目数、解压后总字节、BDTool.exe 在 zip 里的完整路径。</summary>
public sealed record ZipPayloadInfo(int EntryCount, long TotalBytes, string BDToolEntry);

/// <summary>
/// 版本检测与下载（不碰本地安装目录，只读网络 + 写临时文件）：
///   · 本地版本 = 程序集版本（与 --version 一致，三段 M.m.b）
///   · 远端最新版本 = GET api.github.com/repos/694185819/BDTool/releases/latest 的 tag_name（v0.4.3）
///   · 资产 = assets[] 里第一个名字以 -win-x64.zip 结尾的 browser_download_url
///   · 5 秒超时；网络失败只返回 NetworkError，绝不抛异常、绝不阻塞启动
///   · 下载完成后校验：长度、GitHub digest（sha256:...，没有就跳过）、zip 能打开且含 BDTool.exe
/// 版本解析 / 比较 / JSON 解析 / digest / zip 校验都是纯函数，--selftest 直接回归（不联网）。
/// </summary>
public static class UpdateChecker
{
    /// <summary>仓库主页（写进 User-Agent 与提示）。</summary>
    public const string RepositoryUrl = "https://github.com/694185819/BDTool";

    /// <summary>GitHub “最新正式 Release”接口。</summary>
    public const string LatestReleaseApi = "https://api.github.com/repos/694185819/BDTool/releases/latest";

    /// <summary>检查超时（秒）：网络慢或断网都不能把启动 / GUI 卡住。</summary>
    public const int CheckTimeoutSeconds = 5;

    /// <summary>Release 资产的命名后缀（如 BDTool-v0.4.2-win-x64.zip）。</summary>
    public const string AssetSuffix = "-win-x64.zip";

    /// <summary>当前程序版本（程序集版本，三段；与 --version 显示一致）。</summary>
    public static string CurrentVersion { get; } = ReadAssemblyVersion();

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // 超时全部用 CancellationToken 控制
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd($"BDTool/{CurrentVersion} (+{RepositoryUrl})"); } catch { }
        try { c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json"); } catch { }
        // 可选：环境变量里带 GitHub token 时用认证请求（未认证限流 60 次/小时/IP，开发者本机更容易撞限流）。
        var token = ReadGitHubToken();
        if (token != null)
        {
            try { c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token); }
            catch { }
        }
        return c;
    }

    /// <summary>可选的 GitHub token：BDTOOL_GITHUB_TOKEN / GITHUB_TOKEN / GH_TOKEN（只读公开仓库其实不需要）。</summary>
    private static string? ReadGitHubToken()
    {
        foreach (var name in new[] { "BDTOOL_GITHUB_TOKEN", "GITHUB_TOKEN", "GH_TOKEN" })
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }

    /// <summary>读程序集版本；异常时回退 0.0.0。</summary>
    private static string ReadAssemblyVersion()
    {
        try
        {
            var v = typeof(UpdateChecker).Assembly.GetName().Version;
            if (v == null) return "0.0.0";
            int build = v.Build < 0 ? 0 : v.Build;
            return $"{v.Major}.{v.Minor}.{build}";
        }
        catch
        {
            return "0.0.0";
        }
    }

    // ================================================================ 检查

    /// <summary>
    /// 检查 GitHub 最新 Release（最长 5 秒）。不抛异常：任何网络 / 接口 / 解析失败都折算成
    /// <see cref="UpdateCheckStatus.NetworkError"/>，调用方据此决定是否静默。
    /// </summary>
    public static async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var current = CurrentVersion;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(CheckTimeoutSeconds));

            using var resp = await Http.GetAsync(LatestReleaseApi, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                return await FailOrAtomAsync(current, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}{ExtractApiMessage(json)}", ct).ConfigureAwait(false);

            var release = ParseLatestJson(json);
            if (release == null || release.TagName.Length == 0)
                return await FailOrAtomAsync(current, "GitHub 返回内容无法解析（缺少 tag_name）", ct).ConfigureAwait(false);

            var latest = TryNormalizeVersion(release.TagName);
            var asset = PickAsset(release.Assets);
            bool hasUpdate = false;
            if (latest == null)
                return Fail(current, $"无法解析最新版本号：{release.TagName}");

            hasUpdate = CompareVersions(current, latest) is int cmp && cmp < 0;
            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.Ok,
                CurrentVersion = current,
                LatestTag = release.TagName,
                LatestVersion = latest,
                HasUpdate = hasUpdate,
                Release = release,
                Asset = asset,
            };
        }
        catch (OperationCanceledException)
        {
            return await FailOrAtomAsync(current, L.T("update.errTimeout", CheckTimeoutSeconds), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return await FailOrAtomAsync(current, ex.Message, ct).ConfigureAwait(false);
        }
    }

    private const string AtomFeedUrl = "https://github.com/694185819/BDTool/releases.atom";

    /// <summary>API 失败时先试 Atom（免限流），仍失败才返回错误。</summary>
    private static async Task<UpdateCheckResult> FailOrAtomAsync(string current, string message, CancellationToken ct)
    {
        var atom = await TryAtomAsync(current, ct).ConfigureAwait(false);
        return atom ?? Fail(current, message);
    }

    /// <summary>解析 releases.atom 取最新 tag（GitHub API 限流时的兜底；资产按命名约定推导）。</summary>
    private static async Task<UpdateCheckResult?> TryAtomAsync(string current, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(CheckTimeoutSeconds));
            using var resp = await Http.GetAsync(AtomFeedUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var xml = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var m = System.Text.RegularExpressions.Regex.Match(xml,
                "<entry>.*?<title>([^<]+)</title>", System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success) return null;

            var tag = m.Groups[1].Value.Trim();
            var latest = TryNormalizeVersion(tag);
            if (latest == null) return null;

            var assetName = $"BDTool-{tag}-win-x64.zip";
            var asset = new UpdateAsset(assetName, $"{RepositoryUrl}/releases/download/{tag}/{assetName}", 0, null);
            var rel = new ReleaseInfo { TagName = tag, Name = tag, Body = "(来自 Atom 源，无发布说明)" };
            rel.Assets.Add(asset);
            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.Ok,
                CurrentVersion = current,
                LatestTag = tag,
                LatestVersion = latest,
                HasUpdate = CompareVersions(current, latest) is int cmp && cmp < 0,
                Release = rel,
                Asset = asset,
            };
        }
        catch { return null; }
    }
    private static UpdateCheckResult Fail(string current, string message) => new()
    {
        Status = UpdateCheckStatus.NetworkError,
        CurrentVersion = current,
        ErrorMessage = message,
    };

    /// <summary>GitHub 错误响应里通常有 {"message": "..."}，拼到异常信息后面方便定位（如限流）。</summary>
    private static string ExtractApiMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("message", out var m)
                && m.ValueKind == JsonValueKind.String
                && m.GetString() is { Length: > 0 } msg)
                return "（" + msg + "）";
        }
        catch { }
        return "";
    }

    /// <summary>解析 releases/latest 的 JSON（纯函数，--selftest 用合成 JSON 回归）。无法解析时返回 null。</summary>
    public static ReleaseInfo? ParseLatestJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;
            var release = new ReleaseInfo
            {
                TagName = GetString(root, "tag_name") ?? "",
                Name = GetString(root, "name") ?? "",
                Body = GetString(root, "body") ?? "",
                PublishedAt = GetString(root, "published_at") ?? "",
            };
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = GetString(a, "name");
                    var url = GetString(a, "browser_download_url");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
                    long size = 0;
                    if (a.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number)
                        sizeEl.TryGetInt64(out size);
                    var digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString()
                        : null;
                    release.Assets.Add(new UpdateAsset(name, url, size, digest));
                }
            }
            return release;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    /// <summary>
    /// 从 Release 资产里挑安装包：优先 *-win-x64.zip；其次名字含 win-x64 的 zip。
    /// 没有合适的资产返回 null（调用方提示 Release 不完整；宁可不动也不装错架构）。
    /// </summary>
    public static UpdateAsset? PickAsset(IEnumerable<UpdateAsset> assets)
    {
        var list = assets?.Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.DownloadUrl)).ToList()
                   ?? new List<UpdateAsset>();
        if (list.Count == 0) return null;

        var exact = list.FirstOrDefault(a => a.Name.EndsWith(AssetSuffix, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        return list.FirstOrDefault(a =>
            a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            && a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase));
    }

    // ================================================================ 版本号

    /// <summary>
    /// 把 tag / 版本文本规范成三段 "M.m.b"：接受 v0.4.3、V0.4.3、0.4.3、0.4、0.4.3-beta、0.4.3+build。
    /// 无法解析返回 null。
    /// </summary>
    public static string? TryNormalizeVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s[1..];
        int cut = s.IndexOfAny(new[] { '-', '+', ' ', '\t' });
        if (cut >= 0) s = s[..cut];
        var parts = s.Split('.');
        if (parts.Length < 1 || parts.Length > 4) return null;
        var nums = new int[3];
        for (int i = 0; i < parts.Length && i < 3; i++)
        {
            if (parts[i].Length == 0
                || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
                return null;
        }
        return $"{nums[0]}.{nums[1]}.{nums[2]}";
    }

    /// <summary>
    /// 数值比较两个版本（忽略前缀 v 与预发布后缀）。a&lt;b 返回负，相等返回 0，a&gt;b 返回正；任一方非法返回 null。
    /// </summary>
    public static int? CompareVersions(string? a, string? b)
    {
        var na = TryNormalizeVersion(a);
        var nb = TryNormalizeVersion(b);
        if (na == null || nb == null) return null;
        var pa = na.Split('.').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        var pb = nb.Split('.').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray();
        for (int i = 0; i < 3; i++)
        {
            int c = pa[i].CompareTo(pb[i]);
            if (c != 0) return c;
        }
        return 0;
    }

    /// <summary>latest 是否比 current 新（任一非法 → false，宁可当作没有更新也不误提示）。</summary>
    public static bool IsNewer(string? current, string? latest) =>
        CompareVersions(current, latest) is int c && c < 0;

    /// <summary>Release 说明前 N 行（GUI 对话框显示；CRLF/LF 都兼容，去掉开头 BOM / 结尾空行）。</summary>
    public static string FirstLines(string? text, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        return string.Join(Environment.NewLine, lines.Take(count)).TrimEnd().TrimStart('\uFEFF');
    }

    // ================================================================ 下载与校验

    /// <summary>下载最多尝试次数（网络抖动 / SSL 握手失败 / 半截包都值得重试一次）。</summary>
    public const int DownloadAttempts = 3;

    /// <summary>
    /// 下载 Release 资产到 destPath（先写 .part，全部校验通过后才改名；失败会删掉半成品）。
    /// 网络抖动自动重试（最多 3 次）；校验项：HTTP 状态、Content-Length / 资产大小、
    /// GitHub digest（若有）、zip 可打开且含 BDTool.exe。
    /// </summary>
    public static async Task<string> DownloadAsync(
        UpdateAsset asset,
        string destPath,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        Exception? last = null;
        for (int attempt = 1; attempt <= DownloadAttempts; attempt++)
        {
            try
            {
                if (attempt > 1) progress?.Report(new DownloadProgress(0, asset.Size, 0));
                return await DownloadOnceAsync(asset, destPath, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // 用户主动取消：不重试
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt < DownloadAttempts)
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }
        throw new IOException(L.T("update.errDownloadRetries", DownloadAttempts, last?.Message ?? "?"), last);
    }

    private static async Task<string> DownloadOnceAsync(
        UpdateAsset asset,
        string destPath,
        IProgress<DownloadProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(asset?.DownloadUrl))
            throw new InvalidDataException(L.T("update.errNoAsset"));

        var dest = Path.GetFullPath(destPath);
        var dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var part = dest + ".part";
        TryDelete(part);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(30));

            using var resp = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");

            long total = resp.Content.Headers.ContentLength ?? asset.Size;
            EnsureDownloadSpace(dest, total);

            await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None,
                                                    81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int lastPercent = -1;
                long lastReport = -1;
                var sw = Stopwatch.StartNew();
                int n;
                while ((n = await src.ReadAsync(buffer, cts.Token).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                    received += n;
                    int percent = total > 0 ? (int)Math.Clamp(received * 100 / total, 0, 100) : -1;
                    if (progress != null && (percent != lastPercent || sw.ElapsedMilliseconds - lastReport >= 500))
                    {
                        lastPercent = percent;
                        lastReport = sw.ElapsedMilliseconds;
                        progress.Report(new DownloadProgress(received, total, percent));
                    }
                }
            }

            long actual = new FileInfo(part).Length;
            if (actual <= 0)
                throw new InvalidDataException(L.T("update.errEmptyDownload"));
            if (total > 0 && actual != total)
                throw new InvalidDataException(L.T("update.errSizeMismatch", actual, total));

            if (!string.IsNullOrWhiteSpace(asset.Digest) && !VerifyDigest(part, asset.Digest))
                throw new InvalidDataException(L.T("update.errDigestMismatch", asset.Digest));

            ValidateZip(part); // 解压前先确认 zip 结构完整、里面确实有 BDTool.exe

            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
            progress?.Report(new DownloadProgress(actual, actual, 100));
            return dest;
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    private static void EnsureDownloadSpace(string destPath, long total)
    {
        if (total <= 0) return;
        try
        {
            var root = Path.GetPathRoot(destPath);
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            long need = total + (32L * 1024 * 1024);
            if (drive.AvailableFreeSpace < need)
                throw new IOException(L.T("update.errDiskSpace", FormatBytes(drive.AvailableFreeSpace), FormatBytes(need)));
        }
        catch (IOException) { throw; }
        catch { /* 拿不到磁盘信息就不预检，交给写入异常兜底 */ }
    }

    /// <summary>
    /// 校验 sha256 digest（GitHub 格式 "sha256:hex"，也接受裸 hex）。expected 为空返回 true。
    /// 长度不是 64 位 hex / 文件读不了都返回 false（下载侧会按校验失败处理）。
    /// </summary>
    public static bool VerifyDigest(string filePath, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        if (!File.Exists(filePath)) return false;
        var hex = expected.Trim();
        int colon = hex.IndexOf(':');
        if (colon >= 0)
        {
            var alg = hex[..colon].Trim();
            if (!alg.Equals("sha256", StringComparison.OrdinalIgnoreCase)) return false; // 目前只支持 sha256
            hex = hex[(colon + 1)..].Trim();
        }
        if (hex.Length != 64) return false;
        foreach (var ch in hex)
            if (!Uri.IsHexDigit(ch)) return false;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = SHA256.HashData(fs);
            return Convert.ToHexString(actual).Equals(hex, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 校验更新 zip：能打开、条目数 &gt; 0、至少有一个 BDTool.exe（大小写不敏感）。
    /// 损坏 / 不是 zip / 缺主程序都会抛出带可读原因的异常（SelfUpdater 转成退出码 3）。
    /// </summary>
    public static ZipPayloadInfo ValidateZip(string zipPath)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException(L.T("update.errZipMissing", zipPath), zipPath);
        using var zip = ZipFile.OpenRead(zipPath); // 损坏的 zip 在这里抛 InvalidDataException
        int count = 0;
        long total = 0;
        string? hit = null;
        foreach (var entry in zip.Entries)
        {
            count++;
            total += entry.Length;
            if (hit == null
                && string.Equals(Path.GetFileName(entry.FullName), "BDTool.exe", StringComparison.OrdinalIgnoreCase))
                hit = entry.FullName;
        }
        if (count == 0) throw new InvalidDataException(L.T("update.errZipEmpty"));
        if (hit == null) throw new InvalidDataException(L.T("update.errZipNoExe"));
        return new ZipPayloadInfo(count, total, hit);
    }

    // ================================================================ 小工具

    /// <summary>把字节数格式化成可读文本（B/KB/MB/GB）。</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "?";
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes / 1024.0;
        if (v < 1024) return $"{v:F1} KB";
        v /= 1024.0;
        if (v < 1024) return $"{v:F1} MB";
        return $"{v / 1024.0:F2} GB";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>更新包下载目录（%TEMP%\BDTool_update），首次使用时创建。</summary>
    public static string CreateDownloadDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BDTool_update");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
