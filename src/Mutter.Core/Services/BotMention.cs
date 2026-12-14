namespace Mutter.Core.Services;

/// <summary>
/// 缺少结构化 mentions 信息时，用已配置的识别码匹配正文中的旧式 @ 标记。
/// </summary>
public static class BotMention
{
    public static bool IsMentioned(string? content, string? code)
    {
        if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(code)) return false;
        return content.Contains($"<@{code}>", StringComparison.OrdinalIgnoreCase)
            || content.Contains($"<@!{code}>", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 去掉 at 机器人自己的那一段，交给 LLM 的是纯问题文本
    /// （官方 @ 事件下发的 content 本来就是去掉前缀的，这里保持一致）。
    /// </summary>
    public static string Strip(string content, string? code)
    {
        if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(code)) return content;
        return content
            .Replace($"<@!{code}>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace($"<@{code}>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();
    }
}
