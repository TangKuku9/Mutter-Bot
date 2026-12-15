namespace Mutter.Infrastructure.Entities;

/// <summary>
/// 严格模式仅响应已启用的用户，未配置策略时沿用原有开放模式。
/// </summary>
public sealed class PrivateChatPolicy
{
    public int Id { get; set; }
    public bool AllowListOnly { get; set; }
}

public class PrivateChatConfigEntity
{
    public string UserId { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    /// <summary>管理员可在私聊中使用 / 开头的内置命令</summary>
    public bool IsAdmin { get; set; }
}
