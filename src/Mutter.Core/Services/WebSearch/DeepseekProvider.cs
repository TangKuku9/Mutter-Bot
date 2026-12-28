using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Services.WebSearch;

/// <summary>
/// DeepSeek 搜索工具 API（POST /v1/tools/search）。Key 必填。
/// 结果同时带 snippet（约 100–200 字）与 summary（约 600–800 字），
/// 优先取信息量更大的 summary；注入层仍会按统一预算截断。
/// </summary>
public sealed class DeepseekProvider(HttpClient httpClient, ILogger<DeepseekProvider> logger)
    : WebSearchProviderBase(httpClient, logger), IWebSearchProvider
{
    public string Id => "deepseek";
    public bool RequiresApiKey => true;
    public string DisplayName => "DeepSeek 搜索";

    private const string DefaultEndpoint = "https://api.deepseek.com/v1/tools/search";

    public async Task<WebSearchOutcome> SearchAsync(
        ExternalSearchConfig config, string query, CancellationToken ct)
    {
        var endpoint = ResolveEndpoint(config.BaseUrl);
        RequireHttpUrl(endpoint);

        var count = Math.Clamp(config.MaxResults, 1, ExternalSearchConfig.CeilingMaxResults);
        var body = new Dictionary<string, object> { ["count"] = count };
        if (!config.QueryImage.IsEmpty)
        {
            body["type"] = "image_to_image";
            // System.Text.Json 将字节序列写为纯 Base64，不传 QQ 临时链接或 data URI。
            body["image"] = new { base64 = config.QueryImage };
        }
        else if (config.IncludeReplyImages)
            body["type"] = "text_to_image";
        if (!string.IsNullOrWhiteSpace(query))
            body["query"] = query;

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Authorization = new("Bearer", config.ApiKey);
        request.Headers.Add("Accept", "application/json");

        using var document = await SendAsync(request, config, ct);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array)
            throw new WebSearchRequestException(WebSearchFailureKind.InvalidResponse, null, "缺少 results 数组");

        var hits = new List<WebSearchHit>();
        var images = new List<WebSearchImage>();
        foreach (var item in results.EnumerateArray())
        {
            if (hits.Count >= count) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = ReadString(item, "title");
            var url = ReadString(item, "url");
            var snippet = ReadString(item, "summary", "snippet", "content");
            if (config.IncludeReplyImages)
            {
                var source = SearchReplyMarkdown.PublicUrl(url);
                item.TryGetProperty("image", out var image);
                var picture = SearchReplyMarkdown.PublicUrl(ReadString(image, "url"), httpsOnly: true)
                    ?? SearchReplyMarkdown.PublicUrl(ReadString(image, "thumbnail_url"), httpsOnly: true)
                    ?? SearchReplyMarkdown.PublicUrl(ReadString(image, "originurl"), httpsOnly: true);
                if (picture is not null && images.Count < Math.Min(count, 4) && !images.Any(i => i.Url == picture))
                    images.Add(ReadImage(image, picture, source));
                if (source is null) continue;
                url = source;
                if (title.Length == 0) title = ReadString(image, "image_alt");
                if (title.Length == 0) title = "图片来源";
            }
            if (title.Length == 0 || url.Length == 0) continue;
            hits.Add(new WebSearchHit { Title = title, Url = url, Snippet = snippet });
        }
        return new WebSearchOutcome { Hits = hits, Images = images };
    }

    /// <summary>
    /// BaseUrl 可填站点根、/v1、/v1/tools 或完整端点，统一补全到 /v1/tools/search；
    /// 兼容网关给完整端点时原样使用，避免重复拼路径。
    /// </summary>
    private static string ResolveEndpoint(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return DefaultEndpoint;
        var url = baseUrl.Trim().TrimEnd('/');
        if (url.EndsWith("/search", StringComparison.OrdinalIgnoreCase)) return url;
        if (url.EndsWith("/tools", StringComparison.OrdinalIgnoreCase)) return url + "/search";
        if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return url + "/tools/search";
        return url + "/v1/tools/search";
    }
}
