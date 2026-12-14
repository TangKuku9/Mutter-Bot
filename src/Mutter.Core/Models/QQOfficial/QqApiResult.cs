using System.Text.Json.Serialization;

namespace Mutter.Core.Models.QQOfficial;

public class QqApiResult
{
    [JsonPropertyName("code")]
    public int? Code { get; set; }

    [JsonPropertyName("err_code")]
    public int? ErrCode { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("trace_id")]
    public string? TraceId { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("timestamp")]
    public System.Text.Json.JsonElement? Timestamp { get; set; }

    public bool IsSuccess => (ErrCode ?? 0) == 0 && (Code ?? 0) == 0;
}
