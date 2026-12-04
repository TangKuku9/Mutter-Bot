using Mutter.Core.Models.QQOfficial;

namespace Mutter.Core.Services;

/// <summary>
/// 群消息重复投递闸门。
/// 开启群全量消息后，同一条 @ 机器人的消息会被 GROUP_MESSAGE_CREATE 与 GROUP_AT_MESSAGE_CREATE
/// 各下发一次，且是同一个 msg_id，谁先到不可控。旧的"id 见过就丢"在全量事件先到时会把 @ 事件
/// 一起吞掉，线上表现就是围观档下 bot 对 @ 它的人完全不回话。所以 @ 事件必须有第二次机会。
/// </summary>
public sealed class GroupMessageGate
{
    private const int PruneThreshold = 5000;
    private static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Dictionary<(string Group, string Value, bool IsIndex), Entry> _seen = new();
    private DateTime _nextPrune;

    /// <param name="reprocessAsAt">
    /// true 表示这条之前只按普通消息处理过（已落库），本次要补走 @ 回复链路，调用方不得重复落库。
    /// </param>
    public bool ShouldHandle(string msgId, bool isAtBot, out bool reprocessAsAt)
    {
        var accepted = ShouldHandle(string.Empty, msgId, null, isAtBot, out var observedId);
        reprocessAsAt = observedId is not null;
        return accepted;
    }

    public bool ShouldHandle(string groupId, string msgId, string? messageIndex, bool isAtBot, out string? observedId)
    {
        observedId = null;
        var idKey = (groupId, msgId, false);
        var stableIndex = MessageScene.IsStableIndex(messageIndex);
        var indexKey = (groupId, messageIndex ?? string.Empty, true);
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (_seen.Count > PruneThreshold && now >= _nextPrune)
            {
                _nextPrune = now.AddMinutes(1);
                foreach (var key in _seen.Where(entry => entry.Value.SeenAt < now - KeepFor).Select(entry => entry.Key).ToArray())
                    _seen.Remove(key);
            }

            if (!_seen.TryGetValue(idKey, out var entry) && !(stableIndex && _seen.TryGetValue(indexKey, out entry)))
            {
                entry = new Entry(msgId, now, isAtBot);
                _seen[idKey] = entry;
                if (stableIndex) _seen[indexKey] = entry;
                return true;
            }

            _seen[idKey] = entry;
            if (stableIndex) _seen[indexKey] = entry;
            if (!isAtBot || entry.HandledAsAt) return false;

            entry.HandledAsAt = true;
            observedId = entry.MessageId;
            return true;
        }
    }

    private sealed class Entry(string messageId, DateTime seenAt, bool handledAsAt)
    {
        public string MessageId { get; } = messageId;
        public DateTime SeenAt { get; } = seenAt;
        public bool HandledAsAt { get; set; } = handledAsAt;
    }
}
