using System.Text.Json;
using Mutter.Core.Models.Config;

namespace Mutter.Infrastructure.Repositories;

/// <summary>
/// DecisionModelConfig 的 JSON 单列编解码。空串 = 未配置（走代码默认值）；
/// 损坏内容回退默认配置，不能连累择机全局配置读取。
/// </summary>
public static class DecisionModelJsonCodec
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip
    };

    public static string Encode(DecisionModelConfig? config)
    {
        if (config is null) return string.Empty;
        try
        {
            return JsonSerializer.Serialize(config.Normalized(), Options);
        }
        catch
        {
            return string.Empty;
        }
    }

    public static DecisionModelConfig Decode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new DecisionModelConfig();
        try
        {
            return (JsonSerializer.Deserialize<DecisionModelConfig>(json, Options) ?? new DecisionModelConfig()).Normalized();
        }
        catch
        {
            return new DecisionModelConfig();
        }
    }
}
