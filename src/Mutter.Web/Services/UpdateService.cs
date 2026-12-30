using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mutter.Core;
using Mutter.Web.Models;

namespace Mutter.Web.Services;

public sealed class UpdateService
{
    private const string RepoUrl = "https://github.com/TangKuku9/Mutter-Bot";
    private const string LatestReleaseApi = "https://api.github.com/repos/TangKuku9/Mutter-Bot/releases/latest";
    private const string LatestReleasePage = RepoUrl + "/releases/latest";
    public const string OfficialManifestUrl = RepoUrl + "/releases/latest/download/update.json";

    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    internal static readonly IReadOnlyList<string> MirrorHosts = ["gh-proxy.com", "ghproxy.net"];
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(7);
    private const int MaxManifestBytes = 1024 * 1024;
    private const int MaxSignatureBytes = 16 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UpdateSettingsStore _settingsStore;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private ManifestCache? _cache;

    public UpdateService(
        IHttpClientFactory httpClientFactory,
        UpdateSettingsStore settingsStore,
        ILogger<UpdateService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settingsStore = settingsStore;
        _logger = logger;
    }

    /// <summary>
    /// 查询最新正式版并计算当前进程是否具备一键更新条件。
    /// 官方源先直连 GitHub，再尝试签名镜像。手动指定的源不参与自动切换。
    /// </summary>
    public async Task<SelfUpdateCheck> GetStatusAsync(CancellationToken ct = default, string? forceKind = null)
    {
        var currentVersion = GetCurrentVersion();
        var settings = _settingsStore.Get();
        forceKind = NormalizeKind(forceKind);

        var info = new UpdateInfoDto
        {
            CurrentVersion = currentVersion,
            ReleaseUrl = LatestReleasePage,
            CheckedAt = DateTimeOffset.UtcNow,
            Source = settings.Source
        };

        var fetch = await FetchManifestAsync(settings, ct, useCache: true);
        if (fetch.Manifest is not null)
        {
            info.MirrorHost = fetch.MirrorHost;
            if (fetch.MirrorHost is not null) info.Source = UpdateSettings.SourceMirror;
            var (plan, reason) = ApplyManifestInfo(info, fetch, settings, currentVersion, forceKind);
            info.CanSelfUpdate = plan is not null;
            info.SelfUpdateReason = reason;
            return new SelfUpdateCheck(info, plan);
        }

        if (fetch.AllowLegacy)
        {
            // 兼容没有清单的旧版本，但不能用旧版 API 绕过验签失败。
            var (release, error) = await GetReleaseAsync(ct);
            if (release is not null)
            {
                var (plan, reason) = ApplyLegacyRelease(info, release, currentVersion);
                if (settings.Mode == UpdateSettings.ModeCheck && info.HasUpdate)
                    (plan, reason) = (null, "更新方式为“仅检查”，未启用一键更新");
                info.CanSelfUpdate = plan is not null;
                info.SelfUpdateReason = reason;
                info.SignatureStatus = "legacy";
                if (fetch.Error is not null)
                    _logger.LogInformation("更新清单不可用，已回退 GitHub API：{Error}", fetch.Error);
                return new SelfUpdateCheck(info, plan);
            }

            info.Error = fetch.Error ?? error;
            info.SignatureStatus = fetch.SignatureStatus;
            return new SelfUpdateCheck(info, null);
        }

        info.Error = fetch.Error;
        info.SignatureStatus = fetch.SignatureStatus;
        info.ManifestSigned = fetch.Signed;
        return new SelfUpdateCheck(info, null);
    }

    /// <summary>面板“测试更新源”使用：只取清单并校验签名，不下载更新包。</summary>
    public async Task<UpdateSourceTestDto> TestSourceAsync(UpdateSettings settings, CancellationToken ct)
    {
        var normalized = (settings ?? new UpdateSettings()).Clone();
        normalized.Normalize();
        if (!normalized.Validate(out var configError))
            return new UpdateSourceTestDto { Error = configError };

        var started = Stopwatch.StartNew();
        var fetch = await FetchManifestAsync(normalized, ct, useCache: false);
        started.Stop();

        var result = new UpdateSourceTestDto
        {
            Reachable = fetch.Manifest is not null,
            MirrorHost = fetch.MirrorHost,
            Error = fetch.Error,
            Version = fetch.Manifest?.Version,
            LatencyMs = (int)Math.Min(int.MaxValue, started.ElapsedMilliseconds),
            SignatureStatus = fetch.SignatureStatus,
            AssetCount = fetch.Manifest?.Assets.Count ?? 0
        };

        if (fetch.Manifest is not null)
        {
            var (rid, flavor, _) = GetEnvironment();
            var assets = fetch.Manifest.Assets
                .Where(a => string.IsNullOrEmpty(rid) || (a.Rid == rid && a.Flavor == flavor))
                .ToList();
            result.AppAssetSize = assets.Where(a => a.Kind == "app").Select(a => a.Size).DefaultIfEmpty(0).Max();
            result.FullAssetSize = assets.Where(a => a.Kind == "full").Select(a => a.Size).DefaultIfEmpty(0).Max();
        }

        return result;
    }

    private (SelfUpdatePlan? Plan, string? Reason) ApplyManifestInfo(
        UpdateInfoDto info,
        ManifestFetch fetch,
        UpdateSettings settings,
        string currentVersion,
        string? forceKind)
    {
        var manifest = fetch.Manifest!;
        info.LatestVersion = NormalizeVersion(manifest.Version);
        info.ReleaseUrl = string.IsNullOrWhiteSpace(manifest.ReleaseUrl)
            ? LatestReleasePage
            : manifest.ReleaseUrl;
        info.SignatureStatus = fetch.SignatureStatus;
        info.ManifestSigned = fetch.Signed;

        var latest = ParseVersion(info.LatestVersion);
        var running = ParseVersion(currentVersion);
        if (latest is null || running is null)
        {
            info.Error = $"无法解析版本号：{info.LatestVersion}";
            return (null, null);
        }

        info.HasUpdate = latest > running;

        var (rid, flavor, envReason) = GetEnvironment();
        var assets = string.IsNullOrEmpty(rid)
            ? new List<UpdateAsset>()
            : manifest.Assets.Where(a => a.Rid == rid && a.Flavor == flavor).ToList();
        var full = assets.FirstOrDefault(a => a.Kind == "full");
        var app = assets.FirstOrDefault(a => a.Kind == "app");

        info.FullAssetName = full?.Name;
        info.FullAssetSize = full?.Size ?? 0;
        info.AppAssetName = app?.Name;
        info.AppAssetSize = app?.Size ?? 0;

        var appReason = string.Empty;
        var appCompatible = app is not null &&
                            IsAppRuntimeCompatible(app.RuntimeVersion, flavor, out appReason);
        info.RecommendedKind = appCompatible ? "app" : "full";
        info.RuntimeChanged = app is not null && !appCompatible;

        if (!info.HasUpdate)
            return (null, null);

        if (settings.Mode == UpdateSettings.ModeCheck)
            return (null, "更新方式为“仅检查”，未启用一键更新");

        if (envReason is not null)
            return (null, envReason);

        if (full is null)
            return (null, $"最新版本缺少匹配的完整包（{rid}-{flavor}）");

        var desired = forceKind ??
                      (settings.Mode == UpdateSettings.ModeFull ? "full" : info.RecommendedKind);
        if (desired == "app" && !appCompatible)
        {
            info.RuntimeChanged = true;
            info.RecommendedKind = "full";
            return (null, string.IsNullOrWhiteSpace(appReason)
                ? "应用层包与当前 .NET 运行时版本不匹配，请改用完整包"
                : appReason);
        }

        var asset = desired == "app" ? app : full;
        if (asset is null)
            return (null, "最新版本缺少匹配的更新包");

        if (!TryResolveAssetUrl(fetch.ManifestUrl, asset.Url, out var assetUrl, out var urlError))
            return (null, urlError);

        info.AssetName = asset.Name;
        info.AssetSize = asset.Size;
        info.AssetKind = asset.Kind;

        var urls = settings.Source == UpdateSettings.SourceGitHub && fetch.SignatureVerified
            ? OfficialAssetUrls(manifest, asset, assetUrl, fetch.MirrorHost)
            : [assetUrl];
        var plan = new SelfUpdatePlan(
            info.LatestVersion,
            asset.Name,
            urls[0],
            asset.Size,
            asset.Kind,
            asset.Sha256,
            null,
            asset.RuntimeVersion,
            fetch.SignatureVerified,
            urls[1..]);
        return (plan, null);
    }

    internal static string[] OfficialAssetUrls(
        UpdateManifest manifest, UpdateAsset asset, string resolvedUrl, string? preferredMirror)
    {
        // 只转发本仓库的公开 Release 文件，不把任意地址、查询参数或自定义源交给第三方。
        var name = Uri.EscapeDataString(asset.Name);
        var latest = $"{LatestReleasePage}/download/{name}";
        var versioned = $"{RepoUrl}/releases/download/v{manifest.Version}/{name}";
        var direct = manifest.Tag == $"v{manifest.Version}" ? versioned : latest;
        if (resolvedUrl != latest && resolvedUrl != direct) return [resolvedUrl];

        var mirrors = MirrorHosts.OrderByDescending(host => host == preferredMirror)
            .Select(host => $"https://{host}/{direct}");
        return preferredMirror is null ? [direct, .. mirrors] : [.. mirrors, direct];
    }

    private static (SelfUpdatePlan? Plan, string? Reason) ApplyLegacyRelease(
        UpdateInfoDto info, GitHubRelease release, string currentVersion)
    {
        info.LatestVersion = NormalizeVersion(release.TagName);
        info.ReleaseUrl = string.IsNullOrWhiteSpace(release.HtmlUrl) ? LatestReleasePage : release.HtmlUrl;
        info.Source = UpdateSettings.SourceGitHub;
        info.RecommendedKind = "full";
        info.AssetKind = "full";

        var latest = ParseVersion(info.LatestVersion);
        var running = ParseVersion(currentVersion);
        if (latest is null || running is null)
        {
            info.Error = $"无法解析版本号：{info.LatestVersion}";
            return (null, null);
        }

        info.HasUpdate = latest > running;
        var (plan, reason) = BuildLegacyPlan(release, info.LatestVersion);
        info.FullAssetName = plan?.AssetName;
        info.FullAssetSize = plan?.AssetSize ?? 0;
        info.RecommendedKind = "full";
        info.RuntimeChanged = false;

        if (plan is not null)
        {
            info.AssetName = plan.AssetName;
            info.AssetSize = plan.AssetSize;
            info.AssetKind = "full";
        }

        return (info.HasUpdate ? plan : null, info.HasUpdate ? reason : null);
    }

    private async Task<ManifestFetch> FetchManifestAsync(
        UpdateSettings settings, CancellationToken ct, bool useCache)
    {
        var manifestUrl = settings.Source == UpdateSettings.SourceGitHub
            ? OfficialManifestUrl
            : settings.ManifestUrl;

        if (useCache && TryGetCached(settings, manifestUrl, out var cached))
            return cached;

        await _fetchLock.WaitAsync(ct);
        try
        {
            if (useCache && TryGetCached(settings, manifestUrl, out cached))
                return cached;

            var fetch = await FetchFromSourceAsync(settings, manifestUrl, ct);
            if (settings.Source == UpdateSettings.SourceGitHub &&
                fetch.Manifest is null && fetch.SignatureStatus != "invalid")
            {
                var errors = new List<string> { $"GitHub：{fetch.Error}" };
                foreach (var host in MirrorHosts)
                {
                    ct.ThrowIfCancellationRequested();
                    var candidate = await FetchFromSourceAsync(settings, manifestUrl, ct, host);
                    if (candidate.Manifest is not null)
                    {
                        _logger.LogInformation("GitHub 直连失败，已使用签名镜像 {Host}", host);
                        fetch = candidate;
                        break;
                    }

                    errors.Add($"{host}：{candidate.Error}");
                    if (candidate.SignatureStatus == "invalid") fetch = candidate;
                }

                if (fetch.Manifest is null)
                    return fetch with { Error = string.Join("；", errors) };
            }

            if (useCache && fetch.Manifest is not null)
                _cache = new ManifestCache(settings.Source, manifestUrl, settings.PublicKey, fetch, DateTime.UtcNow);
            return fetch;
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private async Task<ManifestFetch> FetchFromSourceAsync(
        UpdateSettings settings, string manifestUrl, CancellationToken ct, string? mirrorHost = null)
    {
        var direct = settings.Source == UpdateSettings.SourceGitHub && mirrorHost is null;
        var url = mirrorHost is null ? manifestUrl : $"https://{mirrorHost}/{manifestUrl}";
        // 同一线路并发取清单与签名，每条线路只占一个超时窗口。
        var manifestTask = GetBytesAsync(url, MaxManifestBytes, ct);
        var signatureTask = GetBytesAsync(url + ".sig", MaxSignatureBytes, ct);
        await Task.WhenAll(manifestTask, signatureTask);
        var (bytes, _, error) = await manifestTask;
        if (bytes is null)
            return new ManifestFetch(null, error, false, false, "missing", manifestUrl, AllowLegacy: direct);

        var (sigBytes, sigStatus, sigError) = await signatureTask;
        var signed = sigBytes is not null;
        if (sigBytes is not null)
        {
            if (!UpdateSignature.TryVerify(bytes, Encoding.UTF8.GetString(sigBytes), settings.PublicKey, out var verifyError))
                return new ManifestFetch(null, verifyError, false, true, "invalid", manifestUrl);
        }
        else if (!direct || sigStatus != HttpStatusCode.NotFound)
        {
            // 只有 GitHub 直连明确返回 404 时才兼容未签名的旧发布。
            return new ManifestFetch(null, $"无法获取更新清单签名（{sigError}）", false, false, "missing", manifestUrl);
        }

        var manifest = UpdateManifest.TryParse(bytes, out var parseError);
        return new ManifestFetch(manifest, manifest is null ? parseError : null, signed, signed,
            signed ? "valid" : "missing", manifestUrl, mirrorHost);
    }

    private bool TryGetCached(UpdateSettings settings, string manifestUrl, out ManifestFetch fetch)
    {
        var cached = _cache;
        if (cached is not null &&
            DateTime.UtcNow - cached.FetchedAt < CacheDuration &&
            string.Equals(cached.Source, settings.Source, StringComparison.Ordinal) &&
            string.Equals(cached.ManifestUrl, manifestUrl, StringComparison.Ordinal) &&
            string.Equals(cached.PublicKey, settings.PublicKey, StringComparison.Ordinal))
        {
            fetch = cached.Fetch;
            return true;
        }

        fetch = default!;
        return false;
    }

    private async Task<(byte[]? Bytes, HttpStatusCode? Status, string? Error)> GetBytesAsync(
        string url, int maxBytes, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ManifestTimeout);

            var client = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"Mutter-Bot/{GetCurrentVersion()}");
            request.Headers.Accept.ParseAdd("application/json, text/plain, */*");

            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return (null, response.StatusCode, $"HTTP {(int)response.StatusCode}");
            if (string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                return (null, response.StatusCode, "更新源返回了网页");

            if (response.Content.Headers.ContentLength > maxBytes)
                return (null, response.StatusCode, "更新清单响应过大");

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, timeout.Token);
                if (read <= 0)
                    break;
                if (buffer.Length + read > maxBytes)
                    return (null, response.StatusCode, "更新清单响应过大");
                buffer.Write(chunk, 0, read);
            }

            return (buffer.ToArray(), response.StatusCode, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, null, "连接更新源超时");
        }
        catch (HttpRequestException ex)
        {
            return (null, null, $"无法连接更新源：{ex.Message}");
        }
        catch (IOException ex)
        {
            return (null, null, $"读取更新源失败：{ex.Message}");
        }
    }

    private async Task<(GitHubRelease? Release, string? Error)> GetReleaseAsync(CancellationToken ct)
    {
        await _fetchLock.WaitAsync(ct);
        try
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));

                var client = _httpClientFactory.CreateClient();
                using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
                request.Headers.UserAgent.ParseAdd($"Mutter-Bot/{GetCurrentVersion()}");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

                using var response = await client.SendAsync(request, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var message = response.StatusCode switch
                    {
                        HttpStatusCode.Forbidden => "GitHub API 限流，请稍后再试",
                        HttpStatusCode.NotFound => "未找到正式 Release",
                        _ => $"GitHub API 返回 {(int)response.StatusCode}"
                    };
                    return (null, message);
                }

                var release = await response.Content.ReadFromJsonAsync<GitHubRelease>(timeout.Token);
                if (release is null || string.IsNullOrWhiteSpace(release.TagName))
                    return (null, "GitHub 返回的版本信息不完整");

                return (release, null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (null, "连接 GitHub 超时");
            }
            catch (HttpRequestException)
            {
                return (null, "无法连接 GitHub");
            }
            catch (JsonException)
            {
                return (null, "GitHub 响应格式异常");
            }
            catch (NotSupportedException)
            {
                return (null, "GitHub 响应格式异常");
            }
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private static (SelfUpdatePlan? Plan, string? Reason) BuildLegacyPlan(
        GitHubRelease release, string latestVersion)
    {
        var (rid, flavor, envReason) = GetEnvironment();
        if (envReason is not null)
            return (null, envReason);

        var extension = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        var assetName = $"mutter-bot-v{latestVersion}-{rid}-{flavor}.{extension}";
        var asset = release.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, assetName, StringComparison.Ordinal));
        if (asset is null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            return (null, $"最新版本缺少匹配的更新包：{assetName}");

        var checksum = release.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.Ordinal));
        if (checksum is null || string.IsNullOrWhiteSpace(checksum.BrowserDownloadUrl))
            return (null, "最新版本缺少 SHA256SUMS.txt，无法安全更新");

        var plan = new SelfUpdatePlan(
            latestVersion,
            asset.Name,
            asset.BrowserDownloadUrl,
            asset.Size,
            "full",
            null,
            checksum.BrowserDownloadUrl,
            null,
            false);
        return (plan, null);
    }

    private static (string Rid, string Flavor, string? Reason) GetEnvironment()
    {
        if (!IsPublishedRuntime())
            return (string.Empty, string.Empty, "开发运行模式不支持一键更新，请手动更新");

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return (string.Empty, string.Empty, "当前操作系统不支持一键更新");

        if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("INVOCATION_ID")))
            return (string.Empty, string.Empty, "当前不是 systemd 服务，请手动更新");

        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return (string.Empty, string.Empty, "当前架构不支持一键更新");

        var appDir = GetAppDirectory();
        if (!CanWrite(appDir))
            return (string.Empty, string.Empty, "安装目录不可写，请手动更新");

        var rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        return (rid, DetectFlavor(appDir), null);
    }

    public static bool IsAppRuntimeCompatible(string? manifestRuntime, string flavor, out string reason)
    {
        reason = string.Empty;
        if (string.Equals(flavor, "framework-dependent", StringComparison.Ordinal))
            return true;

        if (string.IsNullOrWhiteSpace(manifestRuntime))
        {
            reason = "应用层包未声明运行时版本";
            return false;
        }

        if (!Version.TryParse(manifestRuntime.Trim().TrimStart('v', 'V'), out var expected))
        {
            reason = $"无法解析应用层包的运行时版本：{manifestRuntime}";
            return false;
        }

        var current = Environment.Version;
        if (expected.Major != current.Major ||
            expected.Minor != current.Minor ||
            expected.Build != current.Build)
        {
            reason = $"应用层包需要 .NET {expected}，本机为 {current}";
            return false;
        }

        return true;
    }

    public static bool TryResolveAssetUrl(
        string manifestUrl, string assetUrl, out string resolved, out string error)
    {
        resolved = string.Empty;
        error = string.Empty;

        if (!Uri.TryCreate(manifestUrl, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme != Uri.UriSchemeHttps)
        {
            error = "更新清单地址必须是 HTTPS";
            return false;
        }

        if (!Uri.TryCreate(baseUri, assetUrl, out var uri))
        {
            error = $"更新包地址无效：{assetUrl}";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "更新包地址必须是 HTTPS";
            return false;
        }

        resolved = uri.ToString();
        return true;
    }

    private static string? NormalizeKind(string? kind)
    {
        var value = (kind ?? string.Empty).Trim().ToLowerInvariant();
        return value is "app" or "full" ? value : null;
    }

    private static string GetCurrentVersion() => AppVersion.Current;

    private static string NormalizeVersion(string value) => AppVersion.Normalize(value);

    private static Version? ParseVersion(string value) =>
        AppVersion.TryParse(value, out var parsed) ? parsed : null;

    private static string GetAppDirectory() =>
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsPublishedRuntime()
    {
        var processName = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        return string.Equals(processName, "mutter-bot", StringComparison.OrdinalIgnoreCase) &&
               File.Exists(Path.Combine(GetAppDirectory(), "install.json"));
    }

    private static string DetectFlavor(string appDir)
    {
        var hasHostFxr =
            File.Exists(Path.Combine(appDir, "hostfxr.dll")) ||
            File.Exists(Path.Combine(appDir, "libhostfxr.so"));
        return hasHostFxr ? "self-contained" : "framework-dependent";
    }

    private static bool CanWrite(string appDir)
    {
        var probe = Path.Combine(appDir, $".update-write-test-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe)) { }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(probe); } catch { }
        }
    }

    private sealed record ManifestFetch(
        UpdateManifest? Manifest,
        string? Error,
        bool SignatureVerified,
        bool Signed,
        string SignatureStatus,
        string ManifestUrl,
        string? MirrorHost = null,
        bool AllowLegacy = false);

    private sealed record ManifestCache(
        string Source,
        string ManifestUrl,
        string PublicKey,
        ManifestFetch Fetch,
        DateTime FetchedAt);

    private sealed class GitHubRelease
    {
        [JsonPropertyName("tag_name")]
        public string TagName { get; set; } = string.Empty;

        [JsonPropertyName("html_url")]
        public string HtmlUrl { get; set; } = string.Empty;

        [JsonPropertyName("assets")]
        public List<GitHubAsset> Assets { get; set; } = [];
    }

    private sealed class GitHubAsset
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("browser_download_url")]
        public string BrowserDownloadUrl { get; set; } = string.Empty;

        [JsonPropertyName("size")]
        public long Size { get; set; }
    }
}

public sealed record SelfUpdateCheck(UpdateInfoDto Info, SelfUpdatePlan? Plan);
