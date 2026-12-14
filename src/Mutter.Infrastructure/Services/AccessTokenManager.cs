using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mutter.Core.Configuration;

namespace Mutter.Infrastructure.Services;

public class AccessTokenManager
{
    private const int QqRateLimited = 100001;
    private const int MaxRetryDelaySeconds = 30;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AccessTokenManager> _logger;
    private readonly string _appId;
    private readonly string _clientSecret;
    private readonly string _apiBaseUrl;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private string _token = string.Empty;
    private DateTimeOffset _expiresAt;

    public AccessTokenManager(HttpClient httpClient, IOptions<MutterOptions> options, ILogger<AccessTokenManager> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        var opt = options.Value;
        _appId = opt.AppId;
        _clientSecret = opt.ClientSecret;
        _apiBaseUrl = opt.ApiBaseUrl;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var retryDelaySeconds = 1;
        while (true)
        {
            try
            {
                await GetTokenAsync(ct);
                return;
            }
            catch (Exception ex) when (IsTemporaryFailure(ex))
            {
                ct.ThrowIfCancellationRequested();
                _logger.LogWarning(ex, "QQ access_token 暂时获取失败，{Delay}s 后重试", retryDelaySeconds);
                await Task.Delay(TimeSpan.FromSeconds(retryDelaySeconds), ct);
                retryDelaySeconds = Math.Min(retryDelaySeconds * 2, MaxRetryDelaySeconds);
            }
        }
    }

    private static bool IsTemporaryFailure(Exception ex) => ex switch
    {
        OperationCanceledException or TokenUnavailableException => true,
        HttpRequestException http => http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int?)http.StatusCode is >= 500 and < 600,
        _ => false
    };

    public async Task<string> GetTokenAsync(CancellationToken ct = default)
    {
        await _semaphore.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(_token) && _expiresAt - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(60))
            {
                return _token;
            }

            await FetchTokenAsync(ct);
            return _token;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task FetchTokenAsync(CancellationToken ct)
    {
        var url = $"{_apiBaseUrl.TrimEnd('/')}/app/getAppAccessToken";
        var body = new { appId = _appId, clientSecret = _clientSecret };

        using var response = await _httpClient.PostAsJsonAsync(url, body, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"获取 access_token 失败: HTTP {(int)response.StatusCode}", null, response.StatusCode);

        JsonElement json;
        try
        {
            json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        }
        catch (JsonException ex)
        {
            throw new TokenUnavailableException("获取 access_token 失败: 响应非 JSON", ex);
        }

        if (json.ValueKind != JsonValueKind.Object)
            throw new TokenUnavailableException("获取 access_token 失败: 响应无效");

        // QQ 通过 HTTP 200 的 code 区分限流和凭据等业务错误。
        if (json.TryGetProperty("code", out var codeElement) &&
            int.TryParse(codeElement.ToString(), out var code) && code != 0)
        {
            if (code == QqRateLimited)
                throw new TokenUnavailableException($"QQ access_token 请求限流: code={code}");
            throw new InvalidOperationException($"获取 access_token 失败: code={code}");
        }

        if (!json.TryGetProperty("access_token", out var tokenElement) || tokenElement.ValueKind != JsonValueKind.String
            || tokenElement.GetString() is not { Length: > 0 } token
            || !json.TryGetProperty("expires_in", out var expiresElement)
            || !int.TryParse(expiresElement.ToString(), out var expiresIn) || expiresIn <= 0)
            throw new TokenUnavailableException("获取 access_token 失败: 缺少有效的凭证或有效期");

        _token = token;
        _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
        _logger.LogInformation("access_token 获取成功，有效期 {ExpiresIn}s，到期时间 {ExpiresAt}", expiresIn, _expiresAt);
    }

    private sealed class TokenUnavailableException(string message, Exception? inner = null)
        : InvalidOperationException(message, inner);
}
