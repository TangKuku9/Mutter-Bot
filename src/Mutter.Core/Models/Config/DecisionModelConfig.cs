namespace Mutter.Core.Models.Config;

/// <summary>
/// 择机发言决策模型连接配置。只保存接入与容错参数；是否启用哪条通路、阈值由
/// <see cref="ProactiveChatConfig.DecisionPath"/> / <see cref="ProactiveChatConfig.DecisionThreshold"/> 管理。
/// 默认配置不完整，未显式配置时不会产生任何决策模型调用。
/// </summary>
public record DecisionModelConfig
{
    public const string PathLlm = "llm";
    public const string PathDecisionModel = "decision_model";
    public const string PathShadow = "shadow";

    public const string ProviderJev = "jev";

    public const string FailureFallbackLlm = "fallback_llm";
    public const string FailureSkip = "skip";

    public const int DefaultTimeoutSeconds = 5;
    public const int CeilingTimeoutSeconds = 15;
    public const double DefaultThreshold = 0.5;
    public const double MinThreshold = 0.05;
    public const double MaxThreshold = 0.95;

    public const int MaxEndpointChars = 500;
    public const int MaxModelChars = 120;
    public const int MaxApiKeyChars = 512;

    public string Provider { get; set; } = ProviderJev;

    /// <summary>完整的 decisions 端点，如 https://router.example.com/api/v1/decisions。</summary>
    public string Endpoint { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = "typesafe/jev-latest";

    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    public string OnFailure { get; set; } = FailureFallbackLlm;

    /// <summary>开启后，观察窗口里可解析的聊天图片会随决策请求一起发送；默认关闭。</summary>
    public bool IncludeImages { get; set; }

    /// <summary>最近一次「测试决策模型」通过的时间；为空表示尚未验证。</summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>连接保存时更新。旧配置 JSON 缺少此字段时使用空字符串。</summary>
    public string Revision { get; init; } = string.Empty;

    public static bool IsValidPath(string? path) =>
        (path ?? string.Empty).Trim().ToLowerInvariant() is PathLlm or PathDecisionModel or PathShadow;

    public static string NormalizePath(string? path) => (path ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        PathDecisionModel => PathDecisionModel,
        PathShadow => PathShadow,
        _ => PathLlm
    };

    public static bool IsValidProvider(string? provider) =>
        string.Equals((provider ?? string.Empty).Trim(), ProviderJev, StringComparison.OrdinalIgnoreCase);

    public static string NormalizeProvider(string? provider) =>
        (provider ?? string.Empty).Trim().ToLowerInvariant();

    public static bool IsValidFailurePolicy(string? policy) =>
        string.Equals((policy ?? string.Empty).Trim(), FailureSkip, StringComparison.OrdinalIgnoreCase)
        || string.Equals((policy ?? string.Empty).Trim(), FailureFallbackLlm, StringComparison.OrdinalIgnoreCase);

    public static string NormalizeFailurePolicy(string? policy) =>
        string.Equals((policy ?? string.Empty).Trim(), FailureSkip, StringComparison.OrdinalIgnoreCase)
            ? FailureSkip
            : FailureFallbackLlm;

    public static double NormalizeThreshold(double threshold) =>
        double.IsFinite(threshold)
            ? Math.Round(Math.Clamp(threshold, MinThreshold, MaxThreshold), 2)
            : DefaultThreshold;

    public static bool IsHttpEndpoint(string? endpoint) =>
        Uri.TryCreate((endpoint ?? string.Empty).Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrWhiteSpace(uri.Host);

    public DecisionModelConfig Normalized() => this with
    {
        Provider = NormalizeProvider(Provider),
        Endpoint = TrimTo((Endpoint ?? string.Empty).Trim(), MaxEndpointChars),
        ApiKey = TrimTo((ApiKey ?? string.Empty).Trim(), MaxApiKeyChars),
        Model = TrimTo((Model ?? string.Empty).Trim(), MaxModelChars),
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 1, CeilingTimeoutSeconds),
        OnFailure = NormalizeFailurePolicy(OnFailure),
        Revision = Revision ?? string.Empty
    };

    /// <summary>运行前完整性检查：字段齐全且端点合法；不要求先点过测试。</summary>
    public bool IsConfigured
    {
        get
        {
            var normalized = Normalized();
            return IsValidProvider(normalized.Provider)
                   && IsHttpEndpoint(normalized.Endpoint)
                   && !string.IsNullOrWhiteSpace(normalized.ApiKey)
                   && !string.IsNullOrWhiteSpace(normalized.Model);
        }
    }

    /// <summary>日志/自检用公开描述：只含 provider 与模型，不含地址或密钥。</summary>
    public string Describe() => $"provider={NormalizeProvider(Provider)} model={TrimTo((Model ?? string.Empty).Trim(), MaxModelChars)}";

    private static string TrimTo(string value, int max) => value.Length <= max ? value : value[..max];
}
