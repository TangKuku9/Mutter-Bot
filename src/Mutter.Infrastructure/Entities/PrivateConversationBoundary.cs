namespace Mutter.Infrastructure.Entities;

public sealed class PrivateConversationBoundary
{
    public string UserId { get; set; } = string.Empty;
    public long InputThroughRowId { get; set; }
    public long ReplyThroughRowId { get; set; }
}
