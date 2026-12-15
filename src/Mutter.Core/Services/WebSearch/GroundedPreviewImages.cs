using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Mutter.Core.Services.WebSearch;

/// <summary>从内建搜索的来源页读取公开预览图，也为独立搜索的配图补充显示尺寸。</summary>
public sealed partial class GroundedPreviewImages(HttpClient client)
{
    private const int MaxHeadBytes = 64 * 1024;
    private const int MaxRedirects = 2;
    private static readonly TimeSpan SourceTimeout = TimeSpan.FromMilliseconds(1500);

    public async Task<WebSearchImage?> FindAsync(IReadOnlyList<string> sources, CancellationToken ct)
    {
        foreach (var source in sources.Take(2))
        {
            if (ct.IsCancellationRequested) break;
            if (SearchReplyMarkdown.PublicUrl(source, httpsOnly: true) is not { } url) continue;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SourceTimeout);
            try
            {
                if (await ReadSourceAsync(new Uri(url), deadline.Token) is { } image)
                    return image;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                or OperationCanceledException or RegexMatchTimeoutException)
            {
                // 配图失败不影响已经生成的答案。来源也可能在请求过程中失效。
            }
        }
        return null;
    }

    internal async Task<WebSearchImage> WithDimensionsAsync(WebSearchImage image, CancellationToken ct)
    {
        if (image is { Width: > 0, Height: > 0 } || ct.IsCancellationRequested
            || SearchReplyMarkdown.PublicUrl(image.Url, httpsOnly: true) is not { } url) return image;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            if (await OpenAsync(new Uri(url), imageOnly: true, deadline.Token) is { } result)
            {
                using var response = result.Response;
                return await PreviewImageSize.ReadAsync(image, response.Content, deadline.Token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            // 探测失败不能丢失图片或触发第二次搜索。
        }
        return image;
    }

    private async Task<WebSearchImage?> ReadSourceAsync(Uri source, CancellationToken ct)
    {
        if (await OpenAsync(source, imageOnly: false, ct) is not { } result) return null;
        WebSearchImage? preview;
        using (var response = result.Response)
        {
            var page = result.Url;
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (type is "image/png" or "image/jpeg" or "image/webp" or "image/gif")
                return await PreviewImageSize.ReadAsync(new WebSearchImage(page.AbsoluteUri, page.AbsoluteUri), response.Content, ct);
            if (type is not ("text/html" or "application/xhtml+xml")) return null;

            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxHeadBytes];
            var length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            preview = FindInHtml(Encoding.UTF8.GetString(buffer, 0, length), page);
        }
        return preview is null ? null : await WithDimensionsAsync(preview, ct);
    }

    private async Task<(Uri Url, HttpResponseMessage Response)?> OpenAsync(Uri page, bool imageOnly, CancellationToken ct)
    {
        for (var hops = 0; ; hops++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, page);
            request.Headers.Accept.ParseAdd(imageOnly ? "image/*" : "text/html, application/xhtml+xml, image/*;q=0.5");
            if (imageOnly) request.Headers.Range = new(0, PreviewImageSize.MaxBytes - 1);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return (page, response);
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return null;
                var location = response.Headers.Location;
                if (hops == MaxRedirects || location is null || !Uri.TryCreate(page, location, out var next)
                    || SearchReplyMarkdown.PublicUrl(next.AbsoluteUri, httpsOnly: true) is not { } safeNext)
                    return null;
                page = new Uri(safeNext);
            }
        }
    }

    private static WebSearchImage? FindInHtml(string html, Uri page)
    {
        WebSearchImage? openGraph = null;
        WebSearchImage? twitterImage = null;
        foreach (Match tag in HeadTags().Matches(html))
        {
            if (tag.Groups["end"].Success) break;
            var meta = tag.Groups["meta"];
            if (!meta.Success) continue;

            string? name = null;
            string? content = null;
            foreach (Match attribute in Attributes().Matches(meta.Value))
            {
                var key = attribute.Groups["key"].Value;
                var value = attribute.Groups["value"].Value;
                if (key.Equals("property", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("name", StringComparison.OrdinalIgnoreCase))
                    name ??= value;
                else if (key.Equals("content", StringComparison.OrdinalIgnoreCase))
                    content ??= value;
            }
            var field = name?.ToLowerInvariant();
            var imageValue = WebUtility.HtmlDecode(content)?.Trim();
            if (openGraph is not null)
            {
                // 只读取第一张图对应的结构化属性，避免混入下一张图片的宽高。
                if (field is "og:image" or "og:image:url") break;
                if (int.TryParse(imageValue, out var size) && size > 0)
                {
                    if (field == "og:image:width") openGraph = openGraph with { Width = size };
                    if (field == "og:image:height") openGraph = openGraph with { Height = size };
                    if (openGraph is { Width: > 0, Height: > 0 }) break;
                }
                continue;
            }
            if (field is not ("og:image" or "og:image:url" or "og:image:secure_url" or "twitter:image")
                || string.IsNullOrEmpty(imageValue)
                || !Uri.TryCreate(page, imageValue, out var uri)
                || SearchReplyMarkdown.PublicUrl(uri.AbsoluteUri, httpsOnly: true) is not { } url
                || url == page.AbsoluteUri)
                continue;

            if (field == "twitter:image") twitterImage ??= new WebSearchImage(url, page.AbsoluteUri);
            else openGraph = new WebSearchImage(url, page.AbsoluteUri);
        }
        return openGraph ?? twitterImage;
    }

    // 跳过注释和脚本内容，只读 head 结束前的 meta。属性分隔允许单双引号和无引号。
    [GeneratedRegex("""<!--[\s\S]*?(?:-->|$)|<(?:script|style)(?=[\s/>])(?:"[^"]*"|'[^']*'|[^'"<>])*?>[\s\S]*?(?:</(?:script|style)\s*>|$)|(?<end></head\s*>|<body(?=[\s/>]))|<meta(?=[\s/>])(?<meta>(?:"[^"]*"|'[^']*'|[^'"<>])*)>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex HeadTags();

    [GeneratedRegex("""(?<key>[\w:-]+)\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'=<>]+))""",
        RegexOptions.CultureInvariant, 100)]
    private static partial Regex Attributes();
}
