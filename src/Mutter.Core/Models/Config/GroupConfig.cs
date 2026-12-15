namespace Mutter.Core.Models.Config;

public class GroupConfig
{
    public string GroupId { get; set; } = string.Empty;
    public bool IsEnabled { get; set; }
    public string? CustomSystemPrompt { get; set; }
    public double? CustomTemperature { get; set; }

    /// <summary>0=只回被 @ 的消息；2=围观全部消息并落库。</summary>
    public int TriggerMode { get; set; }

    /// <summary>本群是否参与 AI 择机发言（仍需全局开关同时打开）。</summary>
    public bool AiProactiveEnabled { get; set; }
    public DateTime? PausedUntilUtc { get; set; }
    public long Revision { get; set; }
    public bool AutoCollectStickers { get; set; }
    public bool UseStickersInReplies { get; set; }
    public bool UseStickersInProactive { get; set; }
    public int StickerReplyTendency { get; set; } = StickerSettings.DefaultReplyTendency;
    public int StickerProactiveTendency { get; set; } = StickerSettings.DefaultProactiveTendency;
    public int StickerIntervalMinutes { get; set; } = StickerSettings.DefaultIntervalMinutes;

    public ProactiveOverrides? ProactiveOverrides { get; set; }

    /// <summary>
    /// 兼容旧事件的群成员 OpenID。仅在 QQ 没有提供结构化 @ 标识时用于正文匹配。
    /// </summary>
    public string? BotMentionOpenId { get; set; }

    public string? ActiveCharacter { get; set; }

    /// <summary>
    /// 本群是否允许把群记忆用于普通回复和择机判定。null/true 均受各自全局开关控制。
    /// 只控制"用不用"，不控制"存不存"：设成 false 后摘要仍在，随时能改回来。
    /// </summary>
    public bool? MemoryInjectionEnabled { get; set; }
}
