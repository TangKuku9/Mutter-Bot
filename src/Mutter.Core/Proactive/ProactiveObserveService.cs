using System.Text.RegularExpressions;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Proactive;

/// <summary>
/// 观察窗口与内存快速门禁。发送前另用持久化账本复核配额与冷却；重启只丢失观察窗口。
/// </summary>
public sealed class ProactiveObserveService
{
    private readonly TimeProvider _clock;
    public ProactiveObserveService(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;
    /// <summary>窗口硬上限。评估被关掉或长时间失败时防止内存无界增长。</summary>
    private const int MaxBufferedMessages = 64;

    private readonly object _gate = new();
    private readonly Dictionary<string, GroupState> _states = new();
    private string _globalDate = string.Empty;
    private int _globalSentCount;

    private static readonly Regex SpaceRun = new(@"\s+", RegexOptions.Compiled);

    /// <summary>采集一条非 @ 群聊消息进本群窗口。文本为空或纯 @ 段则忽略。</summary>
    public void Observe(
        string groupId, string senderName, string text, string messageId,
        IReadOnlyList<string>? imageUrls = null, bool senderNameIsId = false)
    {
        var normalized = Normalize(text);
        if (normalized.Length == 0 || messageId.Length == 0) return;

        lock (_gate)
        {
            var state = GetState(groupId);
            if (state.Buffer.Count == 0)
                state.FirstBufferedAtUtc = _clock.GetUtcNow().UtcDateTime;

            state.Buffer.Add(new ObservedMessage(
                senderName, normalized, messageId, _clock.GetUtcNow().UtcDateTime, imageUrls, senderNameIsId));

            // 长期没人评估时窗口会一直涨，只保留最近的若干条，旧话题直接过期
            while (state.Buffer.Count > MaxBufferedMessages)
                state.Buffer.RemoveAt(0);
        }
    }

    /// <summary>
    /// 窗口是否攒够到了该评估的时候。静默期与日限达到时直接清空缓冲并返回 false：
    /// 这些窗口反正发不出去，留着只会被“跳过”消费或在第二天早上回复昨晚话题。
    /// </summary>
    public bool IsDue(string groupId, ProactiveChatConfig config, DateTime utcNow)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(groupId, out var state) || state.Buffer.Count == 0) return false;
            // 静默期消息不补评：清空缓冲，静默结束后从新话题开始，也不产生 skipped 留痕。
            if (config.IsQuietNow(utcNow))
            {
                ClearWindow(state);
                return false;
            }
            // 日限（群级与全局）与 BlockReason 同一套北京日界翻转逻辑；到量后评估没有意义。
            var today = BeijingDate(utcNow);
            RollDate(state, today);
            if (today != _globalDate)
            {
                _globalDate = today;
                _globalSentCount = 0;
            }
            if (state.SentTodayCount >= config.MaxPerGroupPerDay || _globalSentCount >= config.MaxGlobalPerDay)
            {
                ClearWindow(state);
                return false;
            }
            // 冷却/上游降级期间，老消息不能把新话题提前带入评估。
            if (state.Buffer.RemoveAll(m => IsStale(m.UtcAt, utcNow, config)) > 0)
            {
                state.FirstBufferedAtUtc = state.Buffer.Count == 0 ? DateTime.MinValue : state.Buffer[0].UtcAt;
                if (state.Buffer.Count == 0) return false;
            }
            // 首条消息攒够一个窗口时长
            if (utcNow - state.FirstBufferedAtUtc < TimeSpan.FromSeconds(config.WindowSeconds)) return false;
            // 两次评估至少隔一个窗口，防止消息不断流时评估连着打
            if (utcNow - state.LastEvaluatedUtc < TimeSpan.FromSeconds(config.WindowSeconds)) return false;
            if (utcNow - state.LastSentUtc < TimeSpan.FromMinutes(config.CooldownMinutes)) return false;
            return true;
        }
    }

    public void Discard(string groupId)
    {
        lock (_gate)
            if (_states.TryGetValue(groupId, out var state)) ClearWindow(state);
    }

    public static bool IsStale(DateTime at, DateTime now, ProactiveChatConfig config) =>
        now - at > TimeSpan.FromSeconds(Math.Max(300, 2 * config.WindowSeconds));

    private static void ClearWindow(GroupState state)
    {
        state.Buffer.Clear();
        state.FirstBufferedAtUtc = DateTime.MinValue;
    }

    /// <summary>取走当前窗口并清空，只保留最近 maxMessages 条。取走后旧消息不再参与下一次评估。</summary>
    public ProactiveWindow? Take(string groupId, int maxMessages)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(groupId, out var state) || state.Buffer.Count == 0) return null;

            var snapshot = state.Buffer.ToArray();
            state.Buffer.Clear();
            state.FirstBufferedAtUtc = DateTime.MinValue;

            if (snapshot.Length > maxMessages)
                snapshot = snapshot[^maxMessages..];

            return new ProactiveWindow
            {
                GroupId = groupId,
                Messages = snapshot,
                LastMessageId = snapshot[^1].MessageId,
                LastMessageUtcAt = snapshot[^1].UtcAt
            };
        }
    }

    public void MarkEvaluated(string groupId, DateTime utcNow)
    {
        lock (_gate) GetState(groupId).LastEvaluatedUtc = utcNow;
    }

    /// <summary>
    /// 发言前的门禁复核：静默时段、同群间隔、群与全局日上限。
    /// 调用方应在拿到 AI 判定后再问一次，因为评估本身可能跨了几分钟。
    /// </summary>
    public string? BlockReason(string groupId, ProactiveChatConfig config, DateTime utcNow)
    {
        lock (_gate)
        {
            if (config.IsQuietNow(utcNow)) return ProactiveOutcomes.SkippedQuietHours;

            var state = GetState(groupId);
            if (utcNow - state.LastSentUtc < TimeSpan.FromMinutes(config.CooldownMinutes))
                return ProactiveOutcomes.SkippedCooldown;

            var today = BeijingDate(utcNow);
            RollDate(state, today);
            if (state.SentTodayCount >= config.MaxPerGroupPerDay) return ProactiveOutcomes.SkippedGroupCap;

            if (today != _globalDate)
            {
                _globalDate = today;
                _globalSentCount = 0;
            }
            if (_globalSentCount >= config.MaxGlobalPerDay) return ProactiveOutcomes.SkippedGlobalCap;

            return null;
        }
    }

    public void MarkSent(string groupId, DateTime utcNow)
    {
        lock (_gate)
        {
            var state = GetState(groupId);
            var today = BeijingDate(utcNow);
            RollDate(state, today);
            state.SentTodayCount++;
            state.LastSentUtc = utcNow;

            if (today != _globalDate)
            {
                _globalDate = today;
                _globalSentCount = 0;
            }
            _globalSentCount++;
        }
    }

    /// <summary>面板展示用：当前有消息待评估的群。</summary>
    public IReadOnlyList<(string GroupId, int Pending)> PendingWindows()
    {
        lock (_gate)
        {
            return _states.Where(kv => kv.Value.Buffer.Count > 0)
                .Select(kv => (kv.Key, kv.Value.Buffer.Count))
                .ToList();
        }
    }

    private static void RollDate(GroupState state, string today)
    {
        if (state.CountDate == today) return;
        state.CountDate = today;
        state.SentTodayCount = 0;
    }

    private GroupState GetState(string groupId)
    {
        if (!_states.TryGetValue(groupId, out var state))
        {
            state = new GroupState();
            _states[groupId] = state;
        }
        return state;
    }

    /// <summary>剥离 QQ 的 &lt;@!id&gt;/&lt;image&gt; 等占位段并压缩空白。</summary>
    private static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new System.Text.StringBuilder(text.Length);
        var inSegment = false;
        foreach (var c in text)
        {
            if (c == '<') { inSegment = true; continue; }
            if (inSegment)
            {
                if (c == '>') inSegment = false;
                continue;
            }
            sb.Append(c);
        }

        return SpaceRun.Replace(sb.ToString().Trim(), " ");
    }

    // 官方频控与"每日"都以北京日界为准；服务器时区可能不是 CST，故显式偏移而非取本地时间
    private static string BeijingDate(DateTime utcNow) => utcNow.AddHours(8).ToString("yyyy-MM-dd");

    private sealed class GroupState
    {
        public readonly List<ObservedMessage> Buffer = new();
        public DateTime FirstBufferedAtUtc;
        public DateTime LastEvaluatedUtc = DateTime.MinValue;
        public DateTime LastSentUtc = DateTime.MinValue;
        public string CountDate = string.Empty;
        public int SentTodayCount;
    }
}
