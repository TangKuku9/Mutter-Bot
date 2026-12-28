using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mutter.Core.Proactive;

/// <summary>
/// 决策模型通过后，LLM 写话阶段的输出。与 <see cref="ProactiveVerdict"/> 分开：
/// 判定阶段的「line 为空且没有理由」是解析失败，而写话阶段主动留空是合法的安全阀。
/// </summary>
public class ProactiveDraft
{
    // 显式空字符串表示主动放弃，缺字段交给结构化服务按格式错误处理。
    [JsonRequired, JsonPropertyName("line")]
    public string? Line { get; set; }

    [JsonPropertyName("sticker_id")]
    public JsonElement? StickerId { get; set; }

    [JsonPropertyName("sticker_query")]
    public JsonElement? StickerQuery { get; set; }

    [JsonPropertyName("topic")]
    public string? Topic { get; set; }

    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("image_note")]
    public string? ImageNote { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}
