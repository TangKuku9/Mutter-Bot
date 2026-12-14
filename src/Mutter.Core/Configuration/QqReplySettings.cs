namespace Mutter.Core.Configuration;

/// <summary>面板可编辑的全局回复设置。其余限制仍取自启动配置。</summary>
public sealed record QqReplySettings
{
    public required bool MessageReference { get; init; }
    public required bool PrivateTyping { get; init; }
    public required bool PrivateStreaming { get; init; }
    public required bool SearchCards { get; init; }
    public required bool Enabled { get; init; }
    public required bool Markdown { get; init; }
    public required string KeyboardMode { get; init; }
    public required bool InteractionIntent { get; init; }

    public static QqReplySettings From(RichUiOptions options) => new()
    {
        MessageReference = options.MessageReference,
        PrivateTyping = options.PrivateTyping,
        PrivateStreaming = options.PrivateStreaming,
        SearchCards = options.SearchCards,
        Enabled = options.Enabled,
        Markdown = options.Markdown,
        KeyboardMode = options.ResolveKeyboardMode().ToString(),
        InteractionIntent = options.InteractionIntent
    };
}
