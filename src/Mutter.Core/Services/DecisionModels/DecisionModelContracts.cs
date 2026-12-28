using Mutter.Core.Models.Config;

namespace Mutter.Core.Services.DecisionModels;

public enum DecisionQuestionKind
{
    Noul,
    Choice,
    Score
}

/// <summary>一个类型化决策问题。Noul 返回「是」概率，Choice 返回选项，Score 返回分档期望分。</summary>
public sealed record DecisionQuestion(
    string Id,
    DecisionQuestionKind Kind,
    string Instructions,
    (string True, string False)? NoulCriteria = null,
    IReadOnlyDictionary<string, string?>? ChoiceCriteria = null,
    IReadOnlyList<string>? ScoreCriteria = null,
    bool Optional = false);

/// <summary>准备随决策请求发送的单张图片。Provider 只接受 png/jpeg/webp，不序列化来源地址。</summary>
public sealed record DecisionImage(string MimeType, byte[] Data);

public sealed record DecisionRequest(object State, IReadOnlyList<DecisionQuestion> Questions)
{
    /// <summary>单次请求最多附带的图片数；服务端按问题共享图片的上限为 4 张。</summary>
    public const int MaxImages = 4;

    public IReadOnlyList<DecisionImage> Images { get; init; } = [];

    // 仅用于本地记账。影子与面板探测不消耗正式生成的尝试次数。
    public bool IsShadow { get; init; }
    internal bool IsProbe { get; init; }
}

public sealed record DecisionAnswer(
    string Type,
    double? Noul = null,
    string? Choice = null,
    double? Score = null,
    IReadOnlyDictionary<string, double>? Probabilities = null,
    double? Confidence = null);

public sealed record DecisionProviderResponse(
    string Model,
    IReadOnlyDictionary<string, DecisionAnswer> Answers,
    int? InputTokens,
    int? OutputTokens,
    long LatencyMs);

public enum DecisionFailureKind
{
    NotConfigured,
    Auth,
    PaymentRequired,
    RateLimited,
    Timeout,
    Network,
    Server,
    InvalidRequest,
    InvalidResponse,
    CircuitOpen
}

public sealed record DecisionFailure(DecisionFailureKind Kind, int? HttpStatus, string Reason)
{
    public string Describe() => HttpStatus is { } status
        ? $"{Kind.ToString().ToLowerInvariant()}(http {status})"
        : Kind.ToString().ToLowerInvariant();
}

public sealed record DecisionModelOutcome(
    DecisionProviderResponse? Response, DecisionFailure? Failure, bool RequestAttempted = false)
{
    public bool Success => Failure is null && Response is not null;
}

/// <summary>决策模型 Provider：只负责一次 HTTP 决策调用与响应解析，编排由 <see cref="DecisionModelService"/> 统一处理。</summary>
public interface IDecisionModelProvider
{
    string Id { get; }

    Task<DecisionProviderResponse> DecideAsync(
        DecisionModelConfig config, DecisionRequest request, CancellationToken ct);
}

public sealed class DecisionModelRequestException(DecisionFailureKind kind, int? httpStatus, string reason)
    : Exception(reason)
{
    public DecisionProviderResponse? PartialResponse { get; init; }
    public DecisionFailureKind Kind { get; } = kind;
    public int? HttpStatus { get; } = httpStatus;
}
