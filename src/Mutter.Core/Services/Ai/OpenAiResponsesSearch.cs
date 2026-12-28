using System.Text.Json;
using Mutter.Core.Models.Config;
using Mutter.Core.Services.WebSearch;

namespace Mutter.Core.Services;

public static class OpenAiResponsesSearch
{
    public const string Endpoint = "openai_responses";
    public const string Shape = "responses_web_search";

    private static bool IsDeepSeek(string apiBaseUrl) =>
        Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var uri) && uri.Host == "api.deepseek.com";

    public static string Url(string apiBaseUrl)
    {
        var root = apiBaseUrl.TrimEnd('/');
        if (IsDeepSeek(root) && root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            root = root[..^3];
        return $"{root}/responses";
    }

    public static Dictionary<string, object> Build(AiChatRequest request, AiConfig config, bool requireSearch)
    {
        var input = new List<object>();
        foreach (var message in request.Messages)
        {
            if (message.Images.Count == 0)
            {
                input.Add(new { role = message.Role, content = message.Text });
                continue;
            }

            var parts = new List<object>();
            if (message.Text.Length > 0)
                parts.Add(new { type = "input_text", text = message.Text });
            parts.AddRange(message.Images.Select(image => new
            {
                type = "input_image",
                image_url = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Data)}",
                detail = "auto"
            }));
            input.Add(new { role = message.Role, content = parts });
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = config.ModelName,
            ["input"] = input,
            ["max_output_tokens"] = config.MaxTokens,
            ["tools"] = new[] { new { type = "web_search" } },
            ["tool_choice"] = requireSearch ? "required" : "auto"
        };
        if (!IsDeepSeek(config.ApiBaseUrl))
        {
            body["store"] = false;
            body["include"] = new[] { "web_search_call.action.sources" };
        }
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            body["instructions"] = request.SystemPrompt;
        if (request.ResponseFormat is { } format)
            body["text"] = new { format = new { type = format } };
        return body;
    }

    public static string ReadText(JsonElement root) =>
        string.Concat(TextParts(root).Select(part => StringProperty(part, "text")));

    public static bool Failed(JsonElement root) =>
        Property(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
        StringProperty(root, "status") is "failed" or "cancelled";

    public static string? ReadFinishReason(JsonElement root) =>
        StringProperty(root, "status") == "incomplete"
            ? StringProperty(Property(root, "incomplete_details"), "reason") switch
            {
                "max_output_tokens" => "length",
                var reason => reason ?? "incomplete"
            }
            : StringProperty(root, "status");

    public static IReadOnlyList<string> ReadGroundedUrls(JsonElement root)
    {
        var calls = CompletedWebCalls(root).ToArray();
        if (calls.Length == 0) return [];

        var citations = TextParts(root).SelectMany(part => Items(Property(part, "annotations")))
            .Where(annotation => StringProperty(annotation, "type") == "url_citation");
        var sources = calls.SelectMany(call => Items(Property(Property(call, "action"), "sources"))
                .Concat(Items(Property(call, "sources"))))
            .Where(source => StringProperty(source, "type") == "url");
        return citations.Concat(sources).Select(item => SearchReplyMarkdown.PublicUrl(StringProperty(item, "url")))
            .OfType<string>().Distinct(StringComparer.Ordinal).Take(3).ToArray();
    }

    public static WebSearchProbeVerdict Judge(JsonElement root, WebSearchImageChallenge? image)
    {
        if (Failed(root))
            return new("upstream_error", Note: "上游报告 Responses 请求未成功完成");
        if (Property(root, "output").ValueKind != JsonValueKind.Array)
            return new("invalid_response", Note: "上游未返回 Responses API 的 output，请确认连接支持 /responses");
        if (ReadFinishReason(root) == "length")
            return new("no_evidence", Note: "模型输出达到长度上限，未完成探测答复");

        var text = ReadText(root);
        var hasSources = ReadGroundedUrls(root).Count > 0;
        var field = hasSources ? "web_search_call" : null;
        var evidence = hasSources ? "grounding_metadata" : null;
        if (image is not null && !image.Matches(text))
            return new("image_unconfirmed", field, "答复未正确识别本次图片的颜色顺序", evidence);
        if (hasSources && !string.IsNullOrWhiteSpace(text))
            return new("verified", field,
                image is null ? "上游完成网页搜索并返回了来源" : "图片答对，且上游完成网页搜索并返回了来源",
                evidence);

        if (hasSources)
            return new("no_evidence", field, "上游返回了检索来源，但没有给出探测答复", evidence);

        var note = CompletedWebCalls(root).Any()
            ? "上游完成了搜索，但没有返回可核验的网页来源"
            : "上游没有返回已完成的 web_search_call，请确认连接支持 web_search 工具";
        return new("no_evidence", Note: image is null ? note : $"图片已识别。{note}");
    }

    private static IEnumerable<JsonElement> CompletedWebCalls(JsonElement root) =>
        Items(Property(root, "output")).Where(item => StringProperty(item, "type") == "web_search_call" &&
            StringProperty(item, "status") == "completed");

    private static IEnumerable<JsonElement> TextParts(JsonElement root) =>
        Items(Property(root, "output")).Where(item => StringProperty(item, "type") == "message")
            .SelectMany(item => Items(Property(item, "content")))
            .Where(part => StringProperty(part, "type") == "output_text");

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? StringProperty(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static IEnumerable<JsonElement> Items(JsonElement array) =>
        array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];
}
