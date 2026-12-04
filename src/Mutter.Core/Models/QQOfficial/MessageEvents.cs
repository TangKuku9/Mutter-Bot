using System.Text.Json.Serialization;

namespace Mutter.Core.Models.QQOfficial;

public class AuthorUser
{
    [JsonPropertyName("user_openid")]
    public string UserOpenid { get; set; } = string.Empty;

    /// <summary>用户昵称。官方事件体已提供，用于面板展示真实道号与首行 @ 占宽估算。</summary>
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

    /// <summary>群成员昵称（历史上未解析，导致面板只能显示“道友XXXX”）。</summary>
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

public class C2cMessageEvent
{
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
    [JsonPropertyName("msg_idx")]
    public string? MessageIndex { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("attachments")]
    public List<Attachment>? Attachments { get; set; }

    [JsonPropertyName("msg_elements")]
    public List<MessageElement?>? Children { get; set; }
}
