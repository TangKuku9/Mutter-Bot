using System.Text.Json;

namespace Mutter.Core.Models.QQOfficial;

public sealed class QqGroupState
{
    public required string Id { get; set; }
    public string? Name { get; set; }
    public int? MemberCount { get; set; }
    public string? Scope { get; set; }
    public bool? Proactive { get; set; }
    public string? Role { get; set; }
    public bool? AtAll { get; set; }
    public bool? Recall { get; set; }
    public bool? Remove { get; set; }
    public long ScopeAt { get; set; }
    public long ProactiveAt { get; set; }
    public long RoleAt { get; set; }
    public long PermissionsAt { get; set; }
    public string? Source { get; set; }
    public bool UseNotices { get; set; }
    public string? ManualNotice { get; set; }
    public string? PanelId { get; set; }

    public string ScopeText => Scope switch
    {
        "all" => "全部消息", "only_mention" => "仅 @", "mention_and_context" => "@ 及上下文", _ => "未知"
    };
    public string Summary => $"QQ 接收 · {ScopeText}　主动推送 · {Proactive switch { true => "允许", false => "关闭", _ => "未知" }}";

    public string RoleText => Role switch { "member" => "成员", "admin" => "管理员", "owner" => "群主", _ => "未知" };

    public string ManagementSummary =>
        $"机器人 · {RoleText}　@全体 · {Grant(AtAll)}　撤回 · {Grant(Recall)}　移除 · {Grant(Remove)}";

    private static string Grant(bool? value) => value switch { true => "允许", false => "关闭", _ => "未知" };

    public void Apply(string type, JsonElement data, long at)
    {
        bool snapshot = type == "snapshot";
        if ((snapshot || type == "GROUP_BOT_RECV_SCOPE_CHANGE") && at >= ScopeAt
            && data.Text("recv_msg_setting") is "all" or "only_mention" or "mention_and_context")
        {
            Scope = data.Text("recv_msg_setting");
            ScopeAt = at;
        }
        bool? active = type switch
        {
            "GROUP_MSG_REJECT" => false, "GROUP_MSG_RECEIVE" => true,
            "GROUP_BOT_PROACTIVE_MSG_CHANGE" or "snapshot" => data.Flag("allow_proactive_msg"), _ => null
        };
        if (active.HasValue && at >= ProactiveAt)
        {
            Proactive = active;
            ProactiveAt = at;
        }
        if ((snapshot || type == "GROUP_MEMBER_ROLE_CHANGE") && at >= RoleAt
            && data.Text("member_role") is "member" or "admin" or "owner")
        {
            Role = data.Text("member_role");
            RoleAt = at;
            if (at >= PermissionsAt)
            {
                AtAll = Recall = Remove = null;
                PermissionsAt = at;
            }
        }
        var delta = type == "GROUP_BOT_PERMISSION_CHANGE";
        if (at >= PermissionsAt && (delta || snapshot || type == "GROUP_MEMBER_ROLE_CHANGE")
            && data.TryGetProperty(delta ? "changes" : "admin_permissions", out var list)
            && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var granted = item.Flag(delta ? "enabled" : "group_authorized");
                switch (item.Text("permission"))
                {
                    case "remove_member": Remove = granted; break;
                    case "recall_others_message": Recall = granted; break;
                    case "at_all_members": AtAll = granted; break;
                }
            }
            PermissionsAt = at;
        }
        if (at == Math.Max(Math.Max(RoleAt, PermissionsAt), Math.Max(ScopeAt, ProactiveAt)))
            Source = snapshot ? "QQ 查询" : "QQ 事件";
    }
}

public static class QqFields
{
    public static string? Text(this JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static bool? Flag(this JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}

public sealed class QqFeedback
{
    public required string Id { get; set; }
    public required string MessageId { get; set; }
    public string? GroupId { get; set; }
    public string? Vote { get; set; }
    public DateTime At { get; set; }
}

public sealed class QqProfile
{
    public required string Id { get; set; }
    public string? Avatar { get; set; }
    public string? Nickname { get; set; }
}

public interface IQqCommunity
{
    Task ApplyAsync(string type, JsonElement data, CancellationToken ct);
    Task<QqGroupState?> StateAsync(string group, CancellationToken ct);
    Task<string?> NoticesAsync(string group, bool explicitRequest, CancellationToken ct);
    Task FeedbackAsync(InteractionCreateEvent evt, CancellationToken ct);
    Task ProfileAsync(string id, string? name, string? avatar, CancellationToken ct);
}
