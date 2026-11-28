using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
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

/// <summary>检查结果的数据来源（报告 / GUI 日志要标明，便于诊断“为什么没走 API”）。</summary>
public enum UpdateSource
{
    /// <summary>GitHub REST API（releases/latest），能拿到 assets 的 download_url 与 digest。</summary>
    GitHubApi,

    /// <summary>releases.atom 兜底（API 限流 / 失败时使用；没有 digest，资产名与下载地址按命名约定推导）。</summary>
    AtomFallback,

    /// <summary>本地缓存（6 小时内的上次检查结果，不发网络请求）。</summary>
    Cache,
}

/// <summary>检查失败的分类：限流 / 网络不可达 / 仓库或资产不存在（GUI 与命令行据此给出不同提示）。</summary>
public enum UpdateErrorKind
{
    /// <summary>没有失败（默认值）。</summary>
    None,

    /// <summary>GitHub API 限流（403 / 429）或 Atom 也不可用时的限流类失败。</summary>
    RateLimited,

    /// <summary>网络不可达 / 超时 / DNS / SSL / 其它 HTTP 状态异常。</summary>
    Unreachable,

    /// <summary>仓库或 Release / 资产不存在（404 / 内容无法解析）。</summary>
    NotFound,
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

/// <summary>一次更新检查的结果：当前版本 / 最新版本 / 是否有更新 / 选中的 win-x64 zip 资产 / 数据来源。</summary>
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

    /// <summary>本次结果的数据来源（API / Atom 兜底 / 缓存）。</summary>
    public UpdateSource Source { get; init; } = UpdateSource.GitHubApi;

    /// <summary>失败分类（仅 <see cref="Status"/> 为 NetworkError 时有效）。</summary>
    public UpdateErrorKind ErrorKind { get; init; } = UpdateErrorKind.None;

    /// <summary>走 Atom 兜底时保留 API 的失败原因，报告里要写一行「API 失败：…」。</summary>
    public string? ApiErrorMessage { get; init; }

    /// <summary>走 Atom 兜底时保留 API 的失败分类。</summary>
    public UpdateErrorKind ApiErrorKind { get; init; } = UpdateErrorKind.None;

    /// <summary>缓存结果的年龄（仅 Source == Cache 时有效）。</summary>
    public TimeSpan? CacheAge { get; init; }

    /// <summary>缓存结果里记录的“上次真实来源”（仅 Source == Cache 时有效）。</summary>
    public UpdateSource CacheOrigin { get; init; } = UpdateSource.GitHubApi;

    /// <summary>本次结果是否来自本地缓存（缓存命中意味着没有发网络请求）。</summary>
    public bool FromCache => Source == UpdateSource.Cache;

    /// <summary>Release 说明（可能为空）。</summary>
    public string Body => Release?.Body ?? "";

    /// <summary>给命令行 / GUI 用的一行结论。</summary>
    public string Summary => Status != UpdateCheckStatus.Ok
        ? $"check failed: {ErrorMessage}"
        : HasUpdate ? $"update available: {CurrentVersion} -> {LatestVersion} ({Source})" : $"up to date: {CurrentVersion}";
}

/// <summary>写进 settings.txt 的检查结果缓存（时间 / 最新版本 / 来源 / 资产 / 说明）。</summary>
public sealed record UpdateCacheEntry(
    DateTimeOffset CheckedAt,
    string Tag,
    string Version,
    UpdateSource Source,
    string AssetName,
    string AssetUrl,
    long AssetSize,
    string? Digest,
    string Body);

/// <summary>下载进度；Total 为 0 表示服务器没给 Content-Length（Percent = -1）。</summary>
public sealed record DownloadProgress(long Received, long Total, int Percent);

/// <summary>zip 载荷校验结果：条目数、解压后总字节、BDTool.exe 在 zip 里的完整路径。</summary>
public sealed record ZipPayloadInfo(int EntryCount, long TotalBytes, string BDToolEntry);

/// <summary>
/// 版本检测与下载（不碰本地安装目录，只读网络 + 写临时文件）：
///   · 本地版本 = 程序集版本（与 --version 一致，三段 M.m.b）
///   · 远端最新版本 = GET api.github.com/repos/694185819/BDTool/releases/latest 的 tag_name（v0.4.3）
///   · API 失败（403/429/超时/网络错误/内容不可解析）→ 自动退回 releases.atom：
///     <c>&lt;entry&gt;</c> 的 &lt;title&gt; 是 tag，&lt;link rel="alternate" href=".../releases/tag/&lt;tag&gt;"&gt; 再确认一次；
///     资产名按约定推导 BDTool-&lt;tag&gt;-win-x64.zip，下载地址 .../releases/download/&lt;tag&gt;/&lt;资产名&gt;。
///     Atom 没有 digest → 下载时跳过 sha256，但仍校验长度与 zip 结构（含 BDTool.exe）。
///   · 结果缓存：写进 %APPDATA%\BDTool\settings.txt（复用 ReadSetting/WriteSetting），
///     距上次检查不足 6 小时直接复用、不发网络请求；--check-update --force 强制刷新。
///   · 失败分类：限流 / 网络不可达 / 仓库或资产不存在，GUI 与命令行分别提示。
///   · 每次请求（API / Atom）超时 5 秒；网络失败只返回 NetworkError，绝不抛异常、绝不阻塞启动
///   · 下载完成后校验：长度、GitHub digest（sha256:...，没有就跳过）、zip 能打开且含 BDTool.exe
/// 版本解析 / 比较 / JSON / Atom 解析 / digest / zip 校验 / 缓存编码都是纯函数，--selftest 直接回归（不联网）。
/// </summary>
public static class UpdateChecker
{
    /// <summary>仓库主页（写进 User-Agent 与提示）。</summary>
    public const string RepositoryUrl = "https://github.com/694185819/BDTool";

    /// <summary>GitHub “最新正式 Release”接口。</summary>
    public const string LatestReleaseApi = "https://api.github.com/repos/694185819/BDTool/releases/latest";

    /// <summary>GitHub releases.atom 免限流源（API 限流 60 次/小时/IP 用完时的兜底）。</summary>
    public static readonly string ReleasesAtom = RepositoryUrl + "/releases.atom";

    /// <summary>每次请求（API / Atom）的超时（秒）：网络慢或断网都不能把启动 / GUI 卡住。</summary>
    public const int CheckTimeoutSeconds = 5;

    /// <summary>检查结果缓存有效期（小时）：不足 6 小时直接复用缓存，不发网络请求。</summary>
    public const int CacheTtlHours = 6;

    /// <summary>缓存有效期。</summary>
    public static TimeSpan CacheTtl => TimeSpan.FromHours(CacheTtlHours);

    /// <summary>Release 资产的命名后缀（如 BDTool-v0.4.2-win-x64.zip）。</summary>
    public const string AssetSuffix = "-win-x64.zip";

    /// <summary>Release 资产的名字前缀（如 BDTool-v0.4.2-win-x64.zip 的 BDTool-）。</summary>
    public const string AssetNamePrefix = "BDTool-";

    /// <summary>当前程序版本（程序集版本，三段；与 --version 显示一致）。</summary>
    public static string CurrentVersion { get; } = ReadAssemblyVersion();

    /// <summary>可选的 GitHub token（只读公开仓库其实不需要；读一次，进程内不变）。</summary>
    private static readonly string? GitHubToken = ReadGitHubToken();

    /// <summary>GitHub API 客户端：带 API Accept 头 + 可选 Bearer token。</summary>
    private static readonly HttpClient ApiHttp = CreateHttpClient(useGitHubApiHeaders: true);

    /// <summary>Atom 客户端：不带 Authorization（无效 token 不能连累免限流的 Atom 源）。</summary>
    private static readonly HttpClient AtomHttp = CreateHttpClient(useGitHubApiHeaders: false);

    private static HttpClient CreateHttpClient(bool useGitHubApiHeaders)
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // 超时全部用 CancellationToken 控制
        try { c.DefaultRequestHeaders.UserAgent.ParseAdd($"BDTool/{CurrentVersion} (+{RepositoryUrl})"); } catch { }
        if (useGitHubApiHeaders)
        {
            try { c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json"); } catch { }
            // 可选：环境变量里带 GitHub token 时用认证请求（未认证限流 60 次/小时/IP，开发者本机更容易撞限流）。
            if (GitHubToken != null)
            {
                try { c.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", GitHubToken); }
                catch { }
            }
        }
        else
        {
            try { c.DefaultRequestHeaders.Accept.ParseAdd("application/atom+xml"); } catch { }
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
    /// 检查 GitHub 最新 Release（API 每次最长 5 秒，失败再走 Atom 兜底），不抛异常。
    /// <paramref name="force"/> = true 时忽略本地缓存强制刷新；否则 6 小时内的缓存直接返回（不发网络请求）。
    /// </summary>
    public static async Task<UpdateCheckResult> CheckAsync(bool force = false, CancellationToken ct = default)
    {
        var current = CurrentVersion;

        // 1) 缓存：6 小时内直接复用（GUI 启动自动检查靠它避免每次启动都发请求）。
        if (!force && TryLoadCache(current) is { } cached)
            return cached;

        // 2) GitHub API：成功就用它的 assets（含 digest）。
        var (apiResult, apiFailure) = await TryApiAsync(current, ct).ConfigureAwait(false);
        if (apiResult != null)
        {
            SaveCache(apiResult);
            return apiResult;
        }

        // 3) Atom 兜底：API 限流 / 网络失败 / 内容不可解析时从 releases.atom 取最新 tag。
        var (atomResult, atomFailure) = await TryAtomAsync(current, apiFailure, ct).ConfigureAwait(false);
        if (atomResult != null)
        {
            SaveCache(atomResult);
            return atomResult;
        }

        return Fail(current, apiFailure, atomFailure);
    }

    /// <summary>一次失败（分类 + 人类可读原因）。</summary>
    private sealed record CheckFailure(UpdateErrorKind Kind, string Message);

    private static async Task<(UpdateCheckResult? Result, CheckFailure? Failure)> TryApiAsync(
        string current, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(CheckTimeoutSeconds));

            using var resp = await ApiHttp.GetAsync(LatestReleaseApi, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                int status = (int)resp.StatusCode;
                var message = $"HTTP {status} {resp.ReasonPhrase}{ExtractApiMessage(json)}";
                return (null, new CheckFailure(ClassifyHttpFailure(status, json, RateLimitExhausted(resp)), message));
            }

            var release = ParseLatestJson(json);
            if (release == null || release.TagName.Length == 0)
                return (null, new CheckFailure(UpdateErrorKind.NotFound, L.T("update.errApiUnparsable")));

            var latest = TryNormalizeVersion(release.TagName);
            if (latest == null)
                return (null, new CheckFailure(UpdateErrorKind.NotFound, L.T("update.errBadVersion", release.TagName)));

            return (BuildApiResult(current, release, latest), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, new CheckFailure(UpdateErrorKind.Unreachable, L.T("update.errTimeout", CheckTimeoutSeconds)));
        }
        catch (Exception ex)
        {
            return (null, new CheckFailure(ClassifyFailure(null, ex.Message), ex.Message));
        }
    }

    private static UpdateCheckResult BuildApiResult(string current, ReleaseInfo release, string latest) => new()
    {
        Status = UpdateCheckStatus.Ok,
        CurrentVersion = current,
        LatestTag = release.TagName,
        LatestVersion = latest,
        HasUpdate = IsNewer(current, latest),
        Release = release,
        Asset = PickAsset(release.Assets),
        Source = UpdateSource.GitHubApi,
    };

    private static async Task<(UpdateCheckResult? Result, CheckFailure? Failure)> TryAtomAsync(
        string current, CheckFailure? apiFailure, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(CheckTimeoutSeconds));

            using var resp = await AtomHttp.GetAsync(ReleasesAtom, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            var xml = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                int status = (int)resp.StatusCode;
                var message = $"HTTP {status} {resp.ReasonPhrase}";
                return (null, new CheckFailure(ClassifyHttpFailure(status, xml, RateLimitExhausted(resp)), message));
            }

            var release = ParseAtom(xml);
            if (release == null || release.TagName.Length == 0)
                return (null, new CheckFailure(UpdateErrorKind.NotFound, L.T("update.errAtomUnparsable")));

            var latest = TryNormalizeVersion(release.TagName);
            if (latest == null)
                return (null, new CheckFailure(UpdateErrorKind.NotFound, L.T("update.errBadVersion", release.TagName)));

            // Atom 没有 assets 列表：按约定推导资产名与下载地址（digest 为空 → 下载时跳过 sha256）。
            var asset = DeriveAsset(release.TagName);
            release.Assets.Add(asset);
            return (new UpdateCheckResult
            {
                Status = UpdateCheckStatus.Ok,
                CurrentVersion = current,
                LatestTag = release.TagName,
                LatestVersion = latest,
                HasUpdate = IsNewer(current, latest),
                Release = release,
                Asset = asset,
                Source = UpdateSource.AtomFallback,
                ApiErrorMessage = apiFailure?.Message,
                ApiErrorKind = apiFailure?.Kind ?? UpdateErrorKind.None,
            }, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, new CheckFailure(UpdateErrorKind.Unreachable, L.T("update.errTimeout", CheckTimeoutSeconds)));
        }
        catch (Exception ex)
        {
            return (null, new CheckFailure(ClassifyFailure(null, ex.Message), ex.Message));
        }
    }

    /// <summary>API 与 Atom 都失败：合并成一条带分类的错误（命令行 / GUI 共用）。</summary>
    private static UpdateCheckResult Fail(string current, CheckFailure? api, CheckFailure? atom)
    {
        var apiF = api ?? new CheckFailure(UpdateErrorKind.Unreachable, "?");
        var atomF = atom ?? new CheckFailure(UpdateErrorKind.Unreachable, "?");
        var kind = CombineKinds(apiF.Kind, atomF.Kind);
        return new UpdateCheckResult
        {
            Status = UpdateCheckStatus.NetworkError,
            CurrentVersion = current,
            ErrorKind = kind,
            ApiErrorKind = apiF.Kind,
            ApiErrorMessage = apiF.Message,
            ErrorMessage = L.T("update.errBoth", DescribeErrorKind(kind),
                L.T("update.errApiFailedLine", apiF.Message),
                L.T("update.errAtomFailedLine", atomF.Message)),
        };
    }

    /// <summary>合并两次失败的分类：仓库/资产不存在最确定，其次限流（要提示 token），最后网络不可达。</summary>
    private static UpdateErrorKind CombineKinds(UpdateErrorKind api, UpdateErrorKind atom)
    {
        if (api == UpdateErrorKind.NotFound || atom == UpdateErrorKind.NotFound) return UpdateErrorKind.NotFound;
        if (api == UpdateErrorKind.RateLimited || atom == UpdateErrorKind.RateLimited) return UpdateErrorKind.RateLimited;
        return UpdateErrorKind.Unreachable;
    }

    /// <summary>失败分类的显示文本（报告 / GUI 状态栏用）。</summary>
    public static string DescribeErrorKind(UpdateErrorKind kind) => kind switch
    {
        UpdateErrorKind.RateLimited => L.T("update.errKindRateLimited"),
        UpdateErrorKind.NotFound => L.T("update.errKindNotFound"),
        UpdateErrorKind.Unreachable => L.T("update.errKindUnreachable"),
        _ => "",
    };

    /// <summary>失败分类对应的下一步提示（GUI 非阻塞提示用）。</summary>
    public static string ErrorHint(UpdateErrorKind kind) => kind switch
    {
        UpdateErrorKind.RateLimited => L.T("update.errHintRateLimited"),
        UpdateErrorKind.NotFound => L.T("update.errHintNotFound"),
        _ => L.T("update.errHintUnreachable"),
    };

    /// <summary>“限流 — HTTP 403 rate limit exceeded（…）”这类带分类的一行失败原因。</summary>
    public static string DescribeFailure(UpdateErrorKind kind, string? message) =>
        kind == UpdateErrorKind.None || string.IsNullOrWhiteSpace(message)
            ? message ?? ""
            : $"{DescribeErrorKind(kind)} — {message}";

    /// <summary>
    /// HTTP 状态码 → 失败分类。403/429 视为限流（GitHub 未认证 API 用尽 60 次/小时额度就是 403，
    /// 响应头 X-RateLimit-Remaining=0 / Retry-After 也会被识别）；404/410 视为仓库或资产不存在；其余归网络类。
    /// </summary>
    public static UpdateErrorKind ClassifyHttpFailure(int statusCode, string? body, bool rateLimitExhausted = false)
    {
        if (statusCode is 403 or 429) return UpdateErrorKind.RateLimited;
        if (rateLimitExhausted) return UpdateErrorKind.RateLimited;
        if (statusCode is 404 or 410) return UpdateErrorKind.NotFound;
        return UpdateErrorKind.Unreachable;
    }

    /// <summary>异常（没有 HTTP 状态码时）→ 失败分类：靠消息里的关键字识别限流 / 不存在，其余按网络不可达。</summary>
    public static UpdateErrorKind ClassifyFailure(int? statusCode, string? message)
    {
        if (statusCode is int status) return ClassifyHttpFailure(status, message);
        var m = message ?? "";
        if (ContainsRateLimitText(m)) return UpdateErrorKind.RateLimited;
        if (m.Contains("404", StringComparison.Ordinal)
            || m.Contains("410", StringComparison.Ordinal)
            || m.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || m.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || m.Contains("不存在", StringComparison.Ordinal))
            return UpdateErrorKind.NotFound;
        return UpdateErrorKind.Unreachable;
    }

    private static bool ContainsRateLimitText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
               || text.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
               || text.Contains("too many requests", StringComparison.OrdinalIgnoreCase)
               || text.Contains("abuse detection", StringComparison.OrdinalIgnoreCase)
               || text.Contains("限流", StringComparison.Ordinal)
               || text.Contains("额度", StringComparison.Ordinal);
    }

    /// <summary>响应头里是否有“额度已用完 / 需要重试”的信号（配合 403 判断限流）。</summary>
    private static bool RateLimitExhausted(HttpResponseMessage resp)
    {
        try
        {
            if (resp.Headers.RetryAfter != null) return true;
            if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
                && remaining.Any(v => v.Trim() == "0"))
                return true;
        }
        catch { }
        return false;
    }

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

    // ================================================================ Atom 兜底

    /// <summary>
    /// 解析 releases.atom（纯函数，--selftest 用合成 XML 回归）：取第一个 &lt;entry&gt;，
    /// tag 以 &lt;link rel="alternate"&gt; 里的 /releases/tag/&lt;tag&gt; 为准（缺失时退回 &lt;title&gt;），
    /// 正文取 &lt;content type="html"&gt; 并转成纯文本（GUI 更新对话框直接用）。无法解析返回 null。
    /// </summary>
    public static ReleaseInfo? ParseAtom(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;
        try
        {
            var doc = XDocument.Parse(xml, LoadOptions.None);
            var root = doc.Root;
            if (root == null) return null;

            var entry = ElementsNamed(root, "entry").FirstOrDefault();
            if (entry == null) return null;

            var title = (FirstElement(entry, "title")?.Value ?? "").Trim();
            string? linkTag = null;
            foreach (var link in ElementsNamed(entry, "link"))
            {
                var rel = link.Attribute("rel")?.Value?.Trim();
                var href = link.Attribute("href")?.Value?.Trim();
                if (string.IsNullOrEmpty(href)) continue;
                if (!string.IsNullOrEmpty(rel) && !rel.Equals("alternate", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryGetTagFromReleaseUrl(href) is { Length: > 0 } tagFromLink)
                {
                    linkTag = tagFromLink;
                    break;
                }
            }

            var tag = linkTag ?? title;
            if (tag.Length == 0) return null;

            var updated = (FirstElement(entry, "updated")?.Value ?? "").Trim();
            var body = HtmlToText(FirstElement(entry, "content")?.Value);
            return new ReleaseInfo
            {
                TagName = tag,
                Name = title.Length > 0 ? title : tag,
                Body = body,
                PublishedAt = updated,
            };
        }
        catch (XmlException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>从 release 页面 URL 里取 tag：.../releases/tag/v0.5.0 → v0.5.0（取不到返回 null）。</summary>
    public static string? TryGetTagFromReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        const string marker = "/releases/tag/";
        int i = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var rest = url[(i + marker.Length)..];
        int cut = rest.IndexOfAny(new[] { '?', '#' });
        if (cut >= 0) rest = rest[..cut];
        rest = rest.Trim('/');
        if (rest.Length == 0) return null;
        try { return Uri.UnescapeDataString(rest); } catch { return rest; }
    }

    /// <summary>
    /// Atom 的 &lt;content type="html"&gt; 转纯文本：换行标签换行、列表项加 "- "、去标签、解 HTML 实体、压缩空行。
    /// 纯函数，--selftest 可直接回归。
    /// </summary>
    public static string HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var s = html;
        s = Regex.Replace(s, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"</(p|div|li|ul|ol|h[1-6]|tr|table|blockquote)>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<li[^>]*>", "- ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "", RegexOptions.IgnoreCase);
        try { s = WebUtility.HtmlDecode(s); } catch { }
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        s = Regex.Replace(s, @"[ \t]+\n", "\n");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }

    private static IEnumerable<XElement> ElementsNamed(XElement parent, string localName) =>
        parent.Elements().Where(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static XElement? FirstElement(XElement parent, string localName) =>
        ElementsNamed(parent, localName).FirstOrDefault();

    // ================================================================ 资产名 / 下载地址

    /// <summary>按 Release 命名约定推导资产名：BDTool-&lt;tag&gt;-win-x64.zip（如 BDTool-v0.5.0-win-x64.zip）。</summary>
    public static string DeriveAssetName(string tag) => AssetNamePrefix + tag + AssetSuffix;

    /// <summary>按 Release 命名约定推导资产下载地址：.../releases/download/&lt;tag&gt;/&lt;资产名&gt;。</summary>
    public static string DeriveAssetUrl(string tag) => $"{RepositoryUrl}/releases/download/{tag}/{DeriveAssetName(tag)}";

    /// <summary>Atom 兜底用的资产（没有 size / digest；下载时按响应 Content-Length 与 zip 结构校验）。</summary>
    public static UpdateAsset DeriveAsset(string tag) => new(DeriveAssetName(tag), DeriveAssetUrl(tag), 0, null);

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

    // ================================================================ 结果缓存（settings.txt）

    /// <summary>缓存写入 settings.txt 的键（沿用 ReadSetting/WriteSetting 机制）。</summary>
    private const string CacheTimeKey = "UpdateCheckTime";
    private const string CacheTagKey = "UpdateCheckTag";
    private const string CacheVersionKey = "UpdateCheckVersion";
    private const string CacheSourceKey = "UpdateCheckSource";
    private const string CacheAssetNameKey = "UpdateCheckAssetName";
    private const string CacheAssetUrlKey = "UpdateCheckAssetUrl";
    private const string CacheAssetSizeKey = "UpdateCheckAssetSize";
    private const string CacheDigestKey = "UpdateCheckDigest";
    private const string CacheBodyKey = "UpdateCheckNotes";

    /// <summary>读缓存并折算成检查结果：没有缓存 / 已过期 / 内容非法都返回 null（调用方改走网络）。</summary>
    private static UpdateCheckResult? TryLoadCache(string current)
    {
        try
        {
            var timeText = L.ReadSetting(CacheTimeKey)?.Trim();
            if (string.IsNullOrEmpty(timeText)
                || !DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                       DateTimeStyles.RoundtripKind, out var checkedAt))
                return null;

            var tag = L.ReadSetting(CacheTagKey)?.Trim() ?? "";
            var versionText = L.ReadSetting(CacheVersionKey)?.Trim() ?? "";
            if (tag.Length == 0 && versionText.Length == 0) return null;

            long.TryParse(L.ReadSetting(CacheAssetSizeKey)?.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var assetSize);
            var digest = L.ReadSetting(CacheDigestKey)?.Trim();
            var entry = new UpdateCacheEntry(
                checkedAt,
                tag,
                versionText,
                ParseCacheSource(L.ReadSetting(CacheSourceKey)),
                L.ReadSetting(CacheAssetNameKey)?.Trim() ?? "",
                L.ReadSetting(CacheAssetUrlKey)?.Trim() ?? "",
                assetSize,
                string.IsNullOrWhiteSpace(digest) ? null : digest,
                UnescapeCacheText(L.ReadSetting(CacheBodyKey)));
            return BuildResultFromCache(entry, current, DateTimeOffset.UtcNow);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把成功的检查结果写进 settings.txt（失败不写，避免把一次限流/断网当成“最近检查过”）。</summary>
    private static void SaveCache(UpdateCheckResult r)
    {
        try
        {
            if (r.Status != UpdateCheckStatus.Ok || string.IsNullOrEmpty(r.LatestTag)) return;
            var asset = r.Asset;
            L.WriteSetting(CacheTimeKey, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            L.WriteSetting(CacheTagKey, r.LatestTag);
            L.WriteSetting(CacheVersionKey, r.LatestVersion ?? "");
            L.WriteSetting(CacheSourceKey, CacheSourceText(r.Source));
            L.WriteSetting(CacheAssetNameKey, asset?.Name ?? "");
            L.WriteSetting(CacheAssetUrlKey, asset?.DownloadUrl ?? "");
            L.WriteSetting(CacheAssetSizeKey, (asset?.Size ?? 0).ToString(CultureInfo.InvariantCulture));
            L.WriteSetting(CacheDigestKey, asset?.Digest ?? "");
            L.WriteSetting(CacheBodyKey, EscapeCacheText(r.Body));
        }
        catch { }
    }

    /// <summary>
    /// 缓存条目 → 检查结果（纯函数，--selftest 回归）：超过 6 小时返回 null；
    /// 是否“有更新”按**当前**版本重新计算（程序刚被更新过时缓存也不会误报）。
    /// </summary>
    public static UpdateCheckResult? BuildResultFromCache(UpdateCacheEntry entry, string current, DateTimeOffset now)
    {
        var age = now - entry.CheckedAt;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero; // 时钟回拨：当作刚检查过，避免缓存永久失效
        if (age >= CacheTtl) return null;

        var latest = TryNormalizeVersion(entry.Version) ?? TryNormalizeVersion(entry.Tag);
        if (latest == null || string.IsNullOrWhiteSpace(entry.Tag)) return null;

        var asset = BuildCachedAsset(entry);
        var release = new ReleaseInfo
        {
            TagName = entry.Tag,
            Name = entry.Tag,
            Body = entry.Body,
        };
        if (asset != null) release.Assets.Add(asset);
        return new UpdateCheckResult
        {
            Status = UpdateCheckStatus.Ok,
            CurrentVersion = current,
            LatestTag = entry.Tag,
            LatestVersion = latest,
            HasUpdate = IsNewer(current, latest),
            Release = release,
            Asset = asset,
            Source = UpdateSource.Cache,
            CacheAge = age,
            CacheOrigin = entry.Source,
        };
    }

    /// <summary>缓存里的资产：URL 合法就原样用；否则按 tag 命名约定重新推导（老缓存 / 手工改坏兜底）。</summary>
    private static UpdateAsset? BuildCachedAsset(UpdateCacheEntry entry)
    {
        var name = entry.AssetName.Trim();
        var url = entry.AssetUrl.Trim();
        if (name.Length > 0
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return new UpdateAsset(name, url, Math.Max(0, entry.AssetSize), entry.Digest);

        if (string.IsNullOrWhiteSpace(entry.Tag)) return null;
        var derived = DeriveAsset(entry.Tag);
        return new UpdateAsset(derived.Name, derived.DownloadUrl, Math.Max(0, entry.AssetSize), entry.Digest);
    }

    private static UpdateSource ParseCacheSource(string? text) =>
        text?.Trim().ToLowerInvariant() == "atom" ? UpdateSource.AtomFallback : UpdateSource.GitHubApi;

    private static string CacheSourceText(UpdateSource source) =>
        source == UpdateSource.AtomFallback ? "atom" : "api";

    /// <summary>缓存正文写 settings.txt 前转义（该文件按行 Key=Value 读，正文里的换行会破坏格式）。</summary>
    public static string EscapeCacheText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace("\\", "\\\\")
                   .Replace("\r", "\\r")
                   .Replace("\n", "\\n");
    }

    /// <summary><see cref="EscapeCacheText"/> 的逆操作（CRLF/LF 原样还原；未知转义原样保留，不抛异常）。</summary>
    public static string UnescapeCacheText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\\' && i + 1 < text.Length)
            {
                char next = text[i + 1];
                if (next == 'n') { sb.Append('\n'); i++; continue; }
                if (next == 'r') { sb.Append('\r'); i++; continue; }
                if (next == '\\') { sb.Append('\\'); i++; continue; }
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>缓存年龄文本（报告里“来源：缓存（12s 前）”）：60 秒内用秒，1 小时内用 m+s，否则 h+m。</summary>
    public static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        long totalSeconds = (long)Math.Floor(age.TotalSeconds);
        if (totalSeconds < 60) return $"{totalSeconds}s";
        if (totalSeconds < 3600)
            return $"{totalSeconds / 60}m {totalSeconds % 60}s";
        return $"{totalSeconds / 3600}h {(totalSeconds % 3600) / 60}m";
    }

    /// <summary>报告里的“来源”文本：GitHub API / Atom（API 限流兜底）/ 缓存（Xs 前）。</summary>
    public static string DescribeSource(UpdateCheckResult r) => r.Source switch
    {
        UpdateSource.Cache => L.T("update.sourceCache", FormatAge(r.CacheAge ?? TimeSpan.Zero)),
        UpdateSource.AtomFallback => L.T("update.sourceAtom"),
        _ => L.T("update.sourceApi"),
    };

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
    /// GitHub digest（若有）、zip 可打开且含 BDTool.exe。Atom 兜底的资产没有 digest，会跳过 sha256，
    /// 但长度与 zip 结构照样校验。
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

            using var resp = await ApiHttp.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token)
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
