namespace Mutter.Core.Models;

/// <summary>尚未被 worker 领取的回复输入；合并和领取由会话队列的锁保护。</summary>
public sealed class ConversationReplyBatch(ChatMessage message, ParsedMessage parsed)
{
    private const int MaxMessages = 64;
    private const int MaxGroupMessages = 4;
    private readonly List<(ChatMessage Message, ParsedMessage Parsed)> _items = [(message, parsed)];

    public IReadOnlyList<(ChatMessage Message, ParsedMessage Parsed)> Items => _items;
    public IReadOnlyList<ChatMessage> Messages => _items.Select(item => item.Message).ToArray();
    public ChatMessage Latest => _items[^1].Message;
    public ParsedMessage LatestInput => _items[^1].Parsed;

    public bool TryMerge(ConversationReplyBatch other)
    {
        if (Latest.GroupId != other.Latest.GroupId || Latest.UserId != other.Latest.UserId) return false;
        var mergedCount = _items.Count + other._items.Count;
        if (Latest.GroupId is null)
        {
            if (mergedCount > MaxMessages || LatestInput.Quote != null || other.LatestInput.Quote != null)
                return false;
        }
        else
        {
            var reference = LatestInput.Quote?.ReferenceIndex;
            if (Latest.UserId.Length == 0 || mergedCount > MaxGroupMessages || reference is null ||
                reference.StartsWith("TMP_", StringComparison.Ordinal) ||
                reference != other.LatestInput.Quote?.ReferenceIndex ||
                !IsExplicitSupplement(other.Latest.PlainText) ||
                _items.Concat(other._items).Sum(item => item.Message.PlainText.Length) > 2400)
                return false;
        }
        _items.AddRange(other._items);
        return true;
    }

    private static bool IsExplicitSupplement(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("补充一下", StringComparison.Ordinal) || trimmed.StartsWith("补充说明", StringComparison.Ordinal)
            || trimmed.StartsWith("再补充", StringComparison.Ordinal) || trimmed.StartsWith("我补充", StringComparison.Ordinal)
            || trimmed.StartsWith("补充：", StringComparison.Ordinal) || trimmed.StartsWith("补充:", StringComparison.Ordinal);
    }
}
