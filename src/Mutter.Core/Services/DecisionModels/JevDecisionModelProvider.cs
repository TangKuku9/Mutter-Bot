using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Mutter.Core.Interfaces;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Services.DecisionModels;

/// <summary>
/// JEV / System One 决策协议适配器：POST {endpoint}，提交 model + state + questions(noul/choice/score)，
/// 可选附带 images，读取 answers 与 usage。Endpoint 可替换为提供同协议的网关。
/// </summary>
public sealed class JevDecisionModelProvider(HttpClient httpClient,
    ILogger<JevDecisionModelProvider> logger, TimeProvider clock, IAiCallStore? callStore = null) : IDecisionModelProvider
{
    public const int MaxResponseBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HashSet<string> ImageMimeTypes =
        new(StringComparer.OrdinalIgnoreCase) { "image/png", "image/jpeg", "image/webp" };

    public string Id => DecisionModelConfig.ProviderJev;

    public async Task<DecisionProviderResponse> DecideAsync(
        DecisionModelConfig config, DecisionRequest request, CancellationToken ct)
    {
        var normalized = config.Normalized();
        if (!DecisionModelConfig.IsHttpEndpoint(normalized.Endpoint))
            throw new DecisionModelRequestException(DecisionFailureKind.InvalidRequest, null, "决策模型地址需为 http/https 绝对地址");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(normalized.TimeoutSeconds));
        using var message = new HttpRequestMessage(HttpMethod.Post, normalized.Endpoint)
        {
            Content = new StringContent(BuildPayload(normalized, request), Encoding.UTF8, "application/json")
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", normalized.ApiKey);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var stage = request.IsProbe ? "probe" : request.IsShadow ? "shadow" : "decision";
        var call = AiHttpAudit.CreateRecord(normalized.Model, Id, clock, request.IsProbe ? "probe" : null, stage);
        if (!request.IsProbe && !request.IsShadow) AiCallScope.Current?.BeginAttempt();
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            call.HttpStatus = status;
            // 错误响应可能回显密钥或群友原文，不将其作为错误描述。
            if (!response.IsSuccessStatusCode)
                throw new DecisionModelRequestException(MapStatus(response.StatusCode), status, $"HTTP {status}");
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw new DecisionModelRequestException(DecisionFailureKind.InvalidResponse, status, "响应体过大");
            var raw = await ReadCappedAsync(response.Content, timeout.Token);
            var parsed = ParseResponse(raw, normalized, request, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            call.PromptTokens = parsed.InputTokens;
            call.CompletionTokens = parsed.OutputTokens;
            foreach (var question in request.Questions)
            {
                if (!question.Optional && !parsed.Answers.ContainsKey(question.Id))
                    throw new DecisionModelRequestException(DecisionFailureKind.InvalidResponse, status,
                        $"缺少有效的 {question.Id} 答案") { PartialResponse = parsed };
            }
            return parsed;
        }
        catch (OperationCanceledException)
        {
            call.State = (AiCallScope.Current?.HostToken ?? ct).IsCancellationRequested ? "cancelled" : "timeout";
            if (ct.IsCancellationRequested) throw;
            throw new DecisionModelRequestException(DecisionFailureKind.Timeout, call.HttpStatus, "请求超时");
        }
        catch (DecisionModelRequestException ex)
        {
            call.State = ex.Kind == DecisionFailureKind.InvalidResponse ? "invalid_response" : "http_error";
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            call.State = "invalid_response";
            throw new DecisionModelRequestException(DecisionFailureKind.InvalidResponse, call.HttpStatus, "决策响应格式错误");
        }
        catch (Exception)
        {
            call.State = "network_error";
            throw new DecisionModelRequestException(DecisionFailureKind.Network, call.HttpStatus, "决策服务连接失败");
        }
        finally
        {
            await AiHttpAudit.SaveRecordAsync(call, started, callStore, logger, clock);
        }
    }

    private static string BuildPayload(DecisionModelConfig config, DecisionRequest request)
    {
        var questions = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var question in request.Questions)
        {
            var payload = new Dictionary<string, object?>
            {
                ["type"] = question.Kind switch
                {
                    DecisionQuestionKind.Noul => "noul",
                    DecisionQuestionKind.Choice => "choice",
                    DecisionQuestionKind.Score => "score",
                    _ => throw new DecisionModelRequestException(
                        DecisionFailureKind.InvalidRequest, null, $"不支持的问题类型 {question.Kind}")
                },
                ["instructions"] = question.Instructions
            };
            switch (question.Kind)
            {
                case DecisionQuestionKind.Noul:
                    var criteria = question.NoulCriteria ?? ("是", "否");
                    payload["criteria"] = new Dictionary<string, string>
                    {
                        ["true"] = criteria.True,
                        ["false"] = criteria.False
                    };
                    break;
                case DecisionQuestionKind.Choice:
                    payload["criteria"] = question.ChoiceCriteria
                        ?? throw new DecisionModelRequestException(DecisionFailureKind.InvalidRequest, null, $"choice 问题 {question.Id} 缺少 criteria");
                    break;
                case DecisionQuestionKind.Score:
                    payload["criteria"] = question.ScoreCriteria
                        ?? throw new DecisionModelRequestException(DecisionFailureKind.InvalidRequest, null, $"score 问题 {question.Id} 缺少 criteria");
                    break;
            }
            questions[question.Id] = payload;
        }

        var rootPayload = new Dictionary<string, object?>
        {
            ["model"] = config.Model,
            ["state"] = request.State,
            ["questions"] = questions
        };
        if (config.IncludeImages && request.Images.Count > 0)
            rootPayload["images"] = BuildImagesPayload(config, request.Images);
        return JsonSerializer.Serialize(rootPayload, RequestJsonOptions);
    }

    private static List<object> BuildImagesPayload(DecisionModelConfig config, IReadOnlyList<DecisionImage> images)
    {
        if (images.Count > DecisionRequest.MaxImages)
            throw new DecisionModelRequestException(DecisionFailureKind.InvalidRequest, null,
                $"图片数量超过上限 {DecisionRequest.MaxImages} 张");
        // 阿里云百炼 /compatible-mode/v1/systemone 的 image 对象需要 {"url":"data:..."}；
        // OpenJev /decisions 文档接受 data URL 字符串。两条路径都不发送原始图片地址。
        var systemOne = UsesSystemOneImageFormat(config.Endpoint, config.Model);
        var imagesPayload = new List<object>(images.Count);
        foreach (var image in images)
        {
            if (image is null || image.Data.Length == 0)
                throw new DecisionModelRequestException(DecisionFailureKind.InvalidRequest, null, "决策图片数据为空");
            var mime = (image.MimeType ?? string.Empty).Trim().ToLowerInvariant();
            if (!ImageMimeTypes.Contains(mime))
                throw new DecisionModelRequestException(DecisionFailureKind.InvalidRequest, null, "决策图片类型不受支持");
            var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(image.Data)}";
            imagesPayload.Add(systemOne ? new Dictionary<string, string> { ["url"] = dataUrl } : dataUrl);
        }
        return imagesPayload;
    }

    private static bool UsesSystemOneImageFormat(string endpoint, string model)
    {
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.TrimEnd('/').EndsWith("/systemone", StringComparison.OrdinalIgnoreCase))
            return true;
        return model.Contains("decision-model", StringComparison.OrdinalIgnoreCase);
    }

    private static DecisionProviderResponse ParseResponse(string raw, DecisionModelConfig config,
        DecisionRequest request, long latencyMs)
    {
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new DecisionModelRequestException(DecisionFailureKind.InvalidResponse, null, "响应不是 JSON 对象");

        var model = root.TryGetProperty("model", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
        if (string.IsNullOrWhiteSpace(model) || model.Length > DecisionModelConfig.MaxModelChars
            || model.Contains(config.ApiKey, StringComparison.Ordinal) || model.Any(char.IsControl))
            model = config.Model;

        // 只读取声明的问题和选项。缺失或类型错误的可选诊断不影响主答案。
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        if (root.TryGetProperty("answers", out var source) && source.ValueKind == JsonValueKind.Object)
        {
            foreach (var question in request.Questions)
            {
                if (source.TryGetProperty(question.Id, out var item) && item.ValueKind == JsonValueKind.Object
                    && ParseAnswer(question, item) is { } answer)
                    answers[question.Id] = answer;
            }
        }

        int? inputTokens = null, outputTokens = null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            inputTokens = ReadNonNegativeInt(usage, "input_tokens");
            outputTokens = ReadNonNegativeInt(usage, "output_tokens");
        }
        return new DecisionProviderResponse(model, answers, inputTokens, outputTokens, latencyMs);
    }

    private static DecisionAnswer? ParseAnswer(DecisionQuestion question, JsonElement element)
    {
        if (!element.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String) return null;
        switch (question.Kind)
        {
            case DecisionQuestionKind.Noul when type.ValueEquals("noul")
                && ReadOptionalProbability(element, "noul") is { } p:
                return new("noul", Noul: p);
            case DecisionQuestionKind.Choice when type.ValueEquals("choice")
                && element.TryGetProperty("choice", out var choice) && choice.ValueKind == JsonValueKind.String
                && question.ChoiceCriteria is { } options:
                var selected = options.Keys.FirstOrDefault(key => choice.ValueEquals(key));
                return selected is null ? null : new("choice", Choice: selected,
                    Probabilities: ReadProbabilities(element, options.Keys),
                    Confidence: ReadOptionalProbability(element, "confidence"));
            case DecisionQuestionKind.Score when type.ValueEquals("score")
                && TryReadNumber(element, "score", out var score) && question.ScoreCriteria is { } levels:
                return new("score", Score: score,
                    Probabilities: ReadProbabilities(element, Enumerable.Range(0, levels.Count)
                        .Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                    Confidence: ReadOptionalProbability(element, "confidence"));
            default:
                return null;
        }
    }

    private static bool TryReadNumber(JsonElement element, string name, out double value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property)
               && property.ValueKind == JsonValueKind.Number
               && property.TryGetDouble(out value)
               && double.IsFinite(value);
    }

    private static double? ReadOptionalProbability(JsonElement element, string name) =>
        TryReadNumber(element, name, out var value) && value is >= 0 and <= 1 ? value : null;

    private static IReadOnlyDictionary<string, double>? ReadProbabilities(JsonElement element, IEnumerable<string> allowed)
    {
        if (!element.TryGetProperty("probabilities", out var probabilities) || probabilities.ValueKind != JsonValueKind.Object)
            return null;
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var key in allowed)
            if (ReadOptionalProbability(probabilities, key) is { } value) result[key] = value;
        return result.Count == 0 ? null : result;
    }

    private static int? ReadNonNegativeInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number
            || !property.TryGetInt32(out var value) || value < 0) return null;
        return value;
    }

    private static DecisionFailureKind MapStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => DecisionFailureKind.Auth,
        HttpStatusCode.PaymentRequired => DecisionFailureKind.PaymentRequired,
        HttpStatusCode.TooManyRequests => DecisionFailureKind.RateLimited,
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => DecisionFailureKind.InvalidRequest,
        >= HttpStatusCode.InternalServerError => DecisionFailureKind.Server,
        _ => DecisionFailureKind.InvalidRequest
    };

    private static async Task<string> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0) break;
            if (buffer.Length + read > MaxResponseBytes)
                throw new DecisionModelRequestException(DecisionFailureKind.InvalidResponse, null, "response too large");
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }
}
