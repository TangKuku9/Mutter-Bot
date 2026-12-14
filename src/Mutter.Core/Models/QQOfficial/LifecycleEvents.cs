using System.Text.Json.Serialization;
using System.Text.Json;

namespace Mutter.Core.Models.QQOfficial;

public class GroupRobotEvent
{
    [JsonPropertyName("group_openid")]
    public string GroupOpenid { get; set; } = string.Empty;

    [JsonPropertyName("op_member_openid")]
    public string? OpMemberOpenid { get; set; }

    [JsonPropertyName("timestamp")]
    public JsonElement? Timestamp { get; set; }
}

public class FriendEvent
{
    [JsonPropertyName("openid")]
    public string Openid { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public JsonElement? Timestamp { get; set; }
}

public class MsgOptEvent
{
    [JsonPropertyName("user_openid")]
    public string? UserOpenid { get; set; }

    [JsonPropertyName("openid")]
    public string? Openid { get; set; }

    public string? UserId => string.IsNullOrWhiteSpace(Openid) ? UserOpenid : Openid;

    [JsonPropertyName("group_openid")]
    public string? GroupOpenid { get; set; }
}
