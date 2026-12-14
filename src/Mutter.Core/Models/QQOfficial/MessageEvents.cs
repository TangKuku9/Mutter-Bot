using System.Text.Json.Serialization;

namespace Mutter.Core.Models.QQOfficial;

public class AuthorUser
{
    [JsonPropertyName("user_openid")]
    public string UserOpenid { get; set; } = string.Empty;

    [JsonPropertyName("avatar")]
    public string? Avatar { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }
}

public class AuthorMember
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("member_openid")]
    public string MemberOpenid { get; set; } = string.Empty;

    [JsonPropertyName("member_role")]
    public string? MemberRole { get; set; }

    [JsonPropertyName("bot")]
    public bool Bot { get; set; }

    [JsonPropertyName("avatar")]
    public string? Avatar { get; set; }

    [JsonPropertyName("username")]
    public string? Username { get; set; }

    [JsonPropertyName("member_nickname")]
    public string? MemberNickname { get; set; }
}

/// <summary>消息场景上下文。ext 里的 msg_idx=REFIDX_xxx 用于引用回复。</summary>
public class MessageScene
{
    /// <summary>default=普通聊天窗口</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("ext")]
    public List<string>? Ext { get; set; }

    /// <summary>取引用回复用的消息索引（msg_idx=REFIDX_…）。</summary>
    public string? MsgIdx => ReadIndex("msg_idx=");
    public string? ReferencedIndex => ReadIndex("ref_msg_idx=");

    private string? ReadIndex(string prefix)
    {
        if (Ext is null) return null;
        foreach (var value in Ext)
        {
            if (value?.StartsWith(prefix, StringComparison.Ordinal) == true)
                return NormalizeIndex(value[prefix.Length..]);
        }
        return null;
    }

    public static string? NormalizeIndex(string? value) =>
        value is { Length: > 0 and <= 512 } && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? value : null;

    public static bool IsStableIndex(string? value) => value?.StartsWith("REFIDX_", StringComparison.Ordinal) == true;
}

public sealed class Mention
{
    [JsonPropertyName("member_openid")] public string? MemberId { get; set; }
    [JsonPropertyName("is_you")] public bool? IsYou { get; set; }
    [JsonPropertyName("scope")] public string? Scope { get; set; }
}

public sealed class SharedCard
{
    [JsonPropertyName("ark_type")] public string? Type { get; set; }
    [JsonPropertyName("fields")] public System.Text.Json.JsonElement Fields { get; set; }

    public string Describe(string? text)
    {
        if (Type is not ("tuwen" or "feed" or "miniapp" or "video_share" or "music_together" or "picture")
            || Fields.ValueKind != System.Text.Json.JsonValueKind.Object) return text ?? "";
        var parts = new List<string>();
        foreach (var key in new[] { "source", "title", "desc" })
            if (Fields.TryGetProperty(key, out var field) && field.ValueKind == System.Text.Json.JsonValueKind.String
                && field.GetString()?.Trim() is { Length: > 0 } value)
                parts.Add(GroupMessageQuote.Clip(value.ReplaceLineEndings(" "), 240));
        return parts.Count == 0 ? text ?? "" : $"{text}\n[分享卡片摘要，未读取原文或视频] {string.Join(" · ", parts)}".Trim();
    }
}

public class C2cMessageEvent
{
    [JsonPropertyName("message_scene")] public MessageScene? MessageScene { get; set; }
    [JsonPropertyName("message_type")] public int? MessageType { get; set; }
    [JsonPropertyName("msg_elements")] public List<MessageElement?>? MessageElements { get; set; }
    [JsonPropertyName("ark_data")] public SharedCard? Card { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public AuthorUser Author { get; set; } = new();

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("attachments")]
    public List<Attachment>? Attachments { get; set; }
}

// Serves both GROUP_AT_MESSAGE_CREATE and GROUP_MESSAGE_CREATE; the handler distinguishes by event name (t).
public class GroupMessageEvent
{
    [JsonPropertyName("mentions")] public List<Mention?>? Mentions { get; set; }
    [JsonPropertyName("ark_data")] public SharedCard? Card { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public AuthorMember Author { get; set; } = new();

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("group_openid")]
    public string GroupOpenid { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; set; } = string.Empty;

    [JsonPropertyName("message_scene")]
    public MessageScene? MessageScene { get; set; }

    [JsonPropertyName("message_type")]
    public int? MessageType { get; set; }

    [JsonPropertyName("msg_elements")]
    public List<MessageElement?>? MessageElements { get; set; }

    [JsonPropertyName("attachments")]
    public List<Attachment>? Attachments { get; set; }
}

public sealed class MessageElement
{
    [JsonPropertyName("ark_data")] public SharedCard? Card { get; set; }

    [JsonPropertyName("msg_idx")]
    public string? MessageIndex { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("attachments")]
    public List<Attachment>? Attachments { get; set; }

    [JsonPropertyName("msg_elements")]
    public List<MessageElement?>? Children { get; set; }
}
