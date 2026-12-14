using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Services;

public partial class ContextBuilder
{
    private static readonly TimeSpan GroupFollowUpAge = TimeSpan.FromMinutes(10);
    private static readonly string[] ImageReferences = ["这张", "那张", "上一张", "刚才的图", "刚发的图", "前面的图", "上面的图",
        "这幅", "那幅", "图里"];
    private static readonly string[] FollowUpPrefixes = ["这个几点", "那个几点", "这个什么时候", "那个什么时候",
        "这个怎么", "那个怎么", "这个行吗", "那个行吗"];

    private sealed record ReplyContextSource(string Title, string Text, IReadOnlyList<string> Images, string Topic);

    private static bool IsReplyHistory(ChatMessage message, bool includeOrdinary) =>
        !string.IsNullOrWhiteSpace(message.PlainText) && (message.IsBotMessage
            ? message.AiModelUsed is not null
            : message.HasAtBot || includeOrdinary)
        && ConversationTurnScope.Current?.MessageIds.Contains(message.MessageId) != true;

    private static bool IsGroupFollowUp(string text)
    {
        // 冒号后明确给出的问题决定是否缺少指代，例如「请核对这件事：展览周五开放吗？」
        var delimiter = text.IndexOfAny(['：', ':']);
        if (delimiter >= 0 && delimiter < text.Length - 1)
            text = text[(delimiter + 1)..];
        var question = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)));
        if (question.Length is 0 or > 48) return false;
        return ShortRecallFollowUps.Contains(question)
            || RecallReferences.Any(reference => question.Contains(reference, StringComparison.Ordinal))
            || ImageReferences.Any(reference => question.Contains(reference, StringComparison.Ordinal))
            || FollowUpPrefixes.Any(prefix => question.StartsWith(prefix, StringComparison.Ordinal));
    }

    private static async Task<(List<(string Role, string Content)> Messages, string RecallQuery)> BuildGroupReplyAsync(
        ConversationReplyBatch batch, List<ChatMessage> history, bool includeOrdinary,
        IMessageRepository repository, BuildContextResult result, CancellationToken ct)
    {
        var latest = batch.Latest;
        var groupId = latest.GroupId!;
        var question = latest.PlainText;
        var followUp = IsGroupFollowUp(question);
        var imageFollowUp = ImageReferences.Any(reference => question.Contains(reference, StringComparison.Ordinal));
        var quote = batch.Items.Select(item => item.Parsed.Quote)
            .LastOrDefault(value => value is { Text.Length: > 0 } || value is { ImageUrls.Count: > 0 })
            ?? batch.LatestInput.Quote;
        var hasNewImage = batch.Items.Any(item => item.Parsed.ImageUrls.Count > 0);

        ReplyContextSource? focus = null;
        if (quote is not null)
            focus = await ResolveQuoteAsync(quote, groupId, repository, ct);
        else if (followUp && !hasNewImage)
        {
            var since = latest.CreatedAt - GroupFollowUpAge;
            if (latest.UserId.Length > 0)
                focus = await ResolveMemberTurnAsync(repository, groupId, latest.UserId, since, includeOrdinary, imageFollowUp, ct);
            if (focus is null && includeOrdinary)
                focus = ResolveNearbyMessage(history, since, latest.CreatedAt, imageFollowUp);
        }

        var searchText = string.Join('\n', batch.Items.Select(item => item.Message.PlainText));
        string? clarification = null;
        if (focus is null && (quote is not null || (followUp && !hasNewImage)))
            clarification = quote is not null ? "这条引用的内容暂时读不到，可以把原文或图片再发一下吗？"
                : imageFollowUp ? "你指的是哪张图？可以引用一下或再发一遍。"
                : "你指的是哪件事？可以引用那条消息再问我。";

        var attachments = batch.Items.SelectMany((item, i) => item.Parsed.ImageUrls.Select(url =>
            new ReplyAttachment(url, batch.Items.Count == 1 ? "本次 @ 的附件" : $"本次 @ 第 {i + 1} 条的附件")));
        if (focus is not null)
            attachments = attachments.Concat(focus.Images.Select(url => new ReplyAttachment(url, focus.Title)));
        var selectedImages = attachments.DistinctBy(image => image.Url, StringComparer.Ordinal)
            .Take(Math.Clamp(result.EffectiveConfig.MaxAttachedImages, 0, AiConfig.CeilingAttachedImages)).ToArray();
        result.GroupReply = new GroupReplyContext(selectedImages, searchText, clarification);

        var labels = GroupSpeakerLabels(history.Concat(batch.Messages));
        var messages = new List<(string Role, string Content)>();
        if (!followUp && quote is null)
        {
            foreach (var message in history.TakeLast(result.EffectiveConfig.MaxContextMessages))
            {
                if (message.IsBotMessage)
                {
                    var answer = GroupReplyContext.StripSelfLabel(message.PlainText);
                    if (answer.Length > 0) messages.Add(("assistant", answer));
                }
                else
                    messages.Add(("user", $"【群聊背景】发言人 [{SpeakerLabel(message, labels)}]\n{message.PlainText}"));
            }
        }

        // 一个批次只含同一位群成员的提问与补充，不在每句前重复演示“[昵称]: 台词”。
        var current = $"提问人 [{SpeakerLabel(latest, labels)}]\n{searchText}";
        if (focus is not null)
        {
            var config = result.EffectiveConfig;
            var budget = AiRequestBudget.InputBudget(config.MaxTokens, config.ContextWindowTokens, config.MaxInputTokens);
            var room = Math.Max(0, budget - result.ComposeSystemPrompt().Length - current.Length - 64);
            if (selectedImages.Length > 0 && room > AiRequestBudget.ImageTokens + 96)
                room -= AiRequestBudget.ImageTokens + 96;
            var text = GroupMessageQuote.Clip(focus.Text, Math.Min(3000, room));
            current = $"【{focus.Title}】\n{text}\n\n【当前 @】\n{current}";
        }
        messages.Add(("user", current));

        var recallQuery = focus is not null && focus.Topic.Length > 0
            ? string.Join('\n', searchText, GroupMessageQuote.Clip(focus.Topic, GroupMessageQuote.MaxTextLength))
            : searchText;
        return (messages, recallQuery);
    }

    private static async Task<ReplyContextSource?> ResolveQuoteAsync(
        GroupMessageQuote quote, string groupId, IMessageRepository repository, CancellationToken ct)
    {
        var reference = quote.ReferenceIndex;
        var stored = reference is not null && !reference.StartsWith("TMP_", StringComparison.Ordinal)
            ? await repository.FindGroupQuoteAsync(groupId, reference, ct) : null;
        var text = quote.Text.Length > 0 ? quote.Text : stored?.PlainText ?? string.Empty;
        var urls = quote.ImageUrls.Count > 0 ? quote.ImageUrls
            : MessageParser.ReadStoredImageUrls(stored?.RawSegmentsJson);
        text = ReferenceText(text);
        if (stored?.IsBotMessage == true) text = GroupReplyContext.StripSelfLabel(text);
        if (text.Length == 0 && urls.Count == 0) return null;
        if (stored?.IsBotMessage == true) return new("被引用的旧回复", text, urls, text);
        return new("被引用的消息", stored is null ? text : $"发言人 [{SafeSpeakerName(stored)}]\n{text}", urls, text);
    }

    private static async Task<ReplyContextSource?> ResolveMemberTurnAsync(
        IMessageRepository repository, string groupId, string memberId, DateTime since,
        bool includeOrdinary, bool imageFollowUp, CancellationToken ct)
    {
        var previous = await repository.GetRecentGroupMemberMessagesAsync(groupId, memberId, since, includeOrdinary, ct);
        foreach (var message in previous)
        {
            var reference = GroupMessageQuote.Read(message.QuotedContextJson);
            var quote = reference is null ? null : await ResolveQuoteAsync(reference, groupId, repository, ct);
            var images = MessageParser.ReadStoredImageUrls(message.RawSegmentsJson);
            if (images.Count == 0 && quote is not null) images = quote.Images;
            if (imageFollowUp && images.Count == 0) continue;

            var text = ReferenceText(message.PlainText);
            var reply = message.HasAtBot ? await repository.FindDeliveredGroupReplyAsync(groupId, message.MessageId, ct) : null;
            if (reply is not null) reply = GroupReplyContext.StripSelfLabel(reply);
            if ((text.Length == 0 || IsGroupFollowUp(text)) && quote is null && images.Count == 0 && string.IsNullOrWhiteSpace(reply))
                continue;

            var parts = new List<string>();
            if (text.Length > 0) parts.Add("该成员此前的话\n" + GroupMessageQuote.Clip(text, 950));
            if (quote is { Text.Length: > 0 }) parts.Add("那一轮的引用\n" + GroupMessageQuote.Clip(quote.Text, 950));
            if (!string.IsNullOrWhiteSpace(reply)) parts.Add("你当时的回复\n" + GroupMessageQuote.Clip(reply, 850));
            var topic = quote?.Topic ?? (IsGroupFollowUp(text) ? reply ?? text : text);
            return new("该成员的上一轮", string.Join("\n\n", parts), images, topic);
        }
        return null;
    }

    private static ReplyContextSource? ResolveNearbyMessage(List<ChatMessage> history, DateTime since, DateTime through,
        bool imageFollowUp)
    {
        var candidates = history.Where(m => !m.IsBotMessage && !m.HasAtBot && m.CreatedAt >= since && m.CreatedAt <= through)
            .Select(m => new { Text = ReferenceText(m.PlainText), Images = MessageParser.ReadStoredImageUrls(m.RawSegmentsJson) })
            .Where(m => imageFollowUp ? m.Images.Count > 0 :
                m.Text.Length > 3 && !IsGroupFollowUp(m.Text))
            .Take(2).ToArray();
        return candidates is [var only] ? new("紧邻的群聊消息", only.Text, only.Images, only.Text) : null;
    }

    private static string ReferenceText(string text)
    {
        var trimmed = text.Trim();
        return trimmed is "[Image]" or "[图片]" or "[Voice]" or "[Video]" or "[表情图]" ? string.Empty : trimmed;
    }

    private static Dictionary<string, string> GroupSpeakerLabels(IEnumerable<ChatMessage> messages)
    {
        var names = messages.Where(m => !m.IsBotMessage && m.UserId.Length > 0)
            .GroupBy(m => m.UserId).Select(member => member.Last())
            .GroupBy(SafeSpeakerName);
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in names)
        {
            var members = group.ToArray();
            for (var i = 0; i < members.Length; i++)
                labels[members[i].UserId] = members.Length == 1 ? group.Key : $"{group.Key}（{i + 1}）";
        }
        return labels;
    }

    private static string SpeakerLabel(ChatMessage message, Dictionary<string, string> labels) =>
        labels.TryGetValue(message.UserId, out var label) ? label : SafeSpeakerName(message);

    private static string SafeSpeakerName(ChatMessage message)
    {
        if (message.UserName == message.UserId) return "群成员";
        var name = string.Concat(message.UserName.Where(c => !char.IsControl(c) && c is not ('[' or ']' or '【' or '】'))).Trim();
        return name.Length == 0 ? "群成员" : GroupMessageQuote.Clip(name, 40);
    }
}
