using Microsoft.EntityFrameworkCore;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Services;
using Mutter.Infrastructure.Data;

namespace Mutter.Infrastructure.Repositories;

public class MessageRepository : IMessageRepository
{
    private readonly AppDbContext _dbContext;
    private readonly TimeProvider _clock;

    public MessageRepository(AppDbContext dbContext, TimeProvider? clock = null)
    {
        _dbContext = dbContext;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task SaveMessageAsync(ChatMessage message, CancellationToken ct = default)
    {
        _dbContext.ChatMessages.Add(message);
        if (_dbContext.Database.CurrentTransaction != null)
        {
            await _dbContext.SaveChangesAsync(ct);
            return;
        }

        // 消息接收与配置保存、回复记账在不同队列阶段发生。旧库的 SQLite 回滚日志模式下，
        // 显式事务在写入前等待写锁，避免 INSERT RETURNING 结束时隐式提交直接报忙。
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        await _dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task SaveMessagesAsync(IEnumerable<ChatMessage> messages, CancellationToken ct = default)
    {
        _dbContext.ChatMessages.AddRange(messages);
        await _dbContext.SaveChangesAsync(ct);
    }

    public async Task<List<ChatMessage>> GetGroupHistoryAsync(string groupId, int limit = 20, CancellationToken ct = default)
    {
        var history = await GroupHistoryAtTurnAsync(groupId, ct);
        return await history.Where(m => m.ScheduledRunId == null)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(limit)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);
    }

    public Task<ChatMessage?> FindGroupMessageAsync(
        string groupId, string messageId, string? messageIndex, CancellationToken ct = default)
    {
        var group = _dbContext.ChatMessages.AsNoTracking()
            .Where(m => m.ChatType == 0 && m.GroupId == groupId && !m.IsBotMessage);
        var byId = group.Where(m => m.MessageId != "" && m.MessageId == messageId);
        if (messageIndex is null) return byId.FirstOrDefaultAsync(ct);

        var byIndex = group.Where(m => m.QqMessageIndex != null && m.QqMessageIndex == messageIndex && m.MessageId != messageId);
        // 分开走两个索引，避免 OR 查询在高频入站链路上逐行扫描整群。
        return byId.Concat(byIndex).OrderByDescending(m => m.MessageId == messageId)
            .ThenByDescending(m => m.Id).FirstOrDefaultAsync(ct);
    }

    public async Task<ChatMessage?> FindGroupQuoteAsync(string groupId, string referenceIndex, CancellationToken ct = default)
    {
        var history = await GroupHistoryAtTurnAsync(groupId, ct);
        var currentIds = ConversationTurnScope.Current?.MessageIds.ToArray() ?? [];
        history = history.Where(m => !currentIds.Contains(m.MessageId));
        var byIndex = history.Where(m => m.QqMessageIndex != null && m.QqMessageIndex == referenceIndex);
        var byId = history.Where(m => m.MessageId != "" && m.MessageId == referenceIndex);
        var match = await byIndex.Concat(byId).OrderByDescending(m => m.QqMessageIndex == referenceIndex)
            .ThenByDescending(m => m.Id).FirstOrDefaultAsync(ct);
        if (match is not null) return match;

        // 旧版回执只有平台消息 ID，也允许用户明确引用仍在本群历史里的 Bot 答复。
        return await (from reply in _dbContext.OutgoingReplies.AsNoTracking()
                      join message in history on reply.Id equals message.MessageId
                      where reply.GroupId == groupId && reply.State == DeliveryStates.Sent
                          && reply.PlatformMessageId == referenceIndex
                      select message).FirstOrDefaultAsync(ct);
    }

    public async Task<List<ChatMessage>> GetRecentGroupMemberMessagesAsync(string groupId, string memberId, DateTime since,
        bool includeOrdinaryMessages, CancellationToken ct = default)
    {
        var history = await GroupHistoryAtTurnAsync(groupId, ct);
        var currentIds = ConversationTurnScope.Current?.MessageIds.ToArray() ?? [];
        return await history.Where(m => !m.IsBotMessage && m.UserId == memberId && m.CreatedAt >= since
                    && (includeOrdinaryMessages || m.HasAtBot) && !currentIds.Contains(m.MessageId))
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(6).ToListAsync(ct);
    }

    public Task<string?> FindDeliveredGroupReplyAsync(string groupId, string messageId, CancellationToken ct = default) =>
        _dbContext.OutgoingReplies.AsNoTracking()
            .Where(r => r.GroupId == groupId && r.ReplyToMessageId == messageId && r.Model != null
                && !r.IsProactive && r.State == DeliveryStates.Sent)
            .OrderByDescending(r => r.CompletedAt).Select(r => r.Content).FirstOrDefaultAsync(ct);

    private async Task<IQueryable<ChatMessage>> GroupHistoryAtTurnAsync(string groupId, CancellationToken ct)
    {
        var boundary = ConversationTurnScope.Current?.CreatedAt;
        var boundaryId = await CurrentTurnRowIdAsync(ct);
        return _dbContext.ChatMessages.AsNoTracking().Where(m => m.ChatType == 0 && m.GroupId == groupId && !m.IsCommand)
            .Where(m => boundary == null || m.IsBotMessage
                || (boundaryId != null ? m.Id <= boundaryId : m.CreatedAt <= boundary));
    }

    public async Task<List<ChatMessage>> GetPrivateHistoryAsync(
        string userId, int limit = 20, DateTime? since = null, CancellationToken ct = default)
    {
        // 私聊上下文必须两侧都要：只取用户自己那几行，模型看到的就是一串"没人回答的提问"，
        // 于是它替自己编出上一轮答过什么（线上真实后果：对方只说了句「咕咕嘎嘎」，
        // bot 回「催啥催嘛我这转半天打不开」——它在回答一个不存在的追问）。
        // bot 行的 UserId 是 bot 自己，所以按 PeerUserId 认领对话对象，避免把对 A 说的话带进 B 的上下文。
        var query = _dbContext.ChatMessages.AsNoTracking().Where(m => m.ChatType == 1 && !m.IsCommand &&
            (m.UserId == userId && !m.IsBotMessage || m.IsBotMessage && m.PeerUserId == userId));
        var reset = await _dbContext.PrivateConversationBoundaries.AsNoTracking()
            .SingleOrDefaultAsync(b => b.UserId == userId, ct);
        if (reset is not null)
            query = query.Where(m => m.Id > (m.IsBotMessage ? reset.ReplyThroughRowId : reset.InputThroughRowId));

        if (since is not null)
            query = query.Where(m => m.CreatedAt >= since);
        if (ConversationTurnScope.Current is { } turn)
        {
            var boundaryId = await CurrentTurnRowIdAsync(ct);
            query = query.Where(m => m.IsBotMessage
                || (boundaryId != null ? m.Id <= boundaryId : m.CreatedAt <= turn.CreatedAt));
        }

        return await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Take(limit)
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);
    }

    public async Task StartPrivateConversationAsync(string userId, long commandRowId, CancellationToken ct = default)
    {
        // 命令排在此前的回复之后执行。用户消息按命令行截断，已投递的旧回复则按执行时的行截断。
        // 因此，即便旧回复在 /new 入库后才发出，也不会出现在新对话，排队中的新问题仍可保留。
        await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "PrivateConversationBoundaries" ("UserId", "InputThroughRowId", "ReplyThroughRowId")
            VALUES ({userId}, {commandRowId}, (SELECT COALESCE(MAX("Id"), 0) FROM "ChatMessages"))
            ON CONFLICT ("UserId") DO UPDATE SET
                "InputThroughRowId" = excluded."InputThroughRowId",
                "ReplyThroughRowId" = excluded."ReplyThroughRowId"
            WHERE excluded."InputThroughRowId" > "PrivateConversationBoundaries"."InputThroughRowId";
            """, ct);
    }

    public async Task<bool> IsMessageIdExistsAsync(string messageId, CancellationToken ct = default)
    {
        return await _dbContext.ChatMessages
            .AnyAsync(m => m.MessageId == messageId, ct);
    }

    public async Task<int> MarkAtBotAsync(string messageId, CancellationToken ct = default, ChatMessage? mention = null)
    {
        var ordinary = _dbContext.ChatMessages.Where(m => m.MessageId == messageId && !m.HasAtBot);
        if (mention is null)
            return await ordinary.ExecuteUpdateAsync(s => s.SetProperty(m => m.HasAtBot, true), ct);

        return await ordinary.Where(m => m.ChatType == 0 && m.GroupId == mention.GroupId)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.HasAtBot, true)
                .SetProperty(m => m.MessageId, mention.MessageId)
                .SetProperty(m => m.UserId, mention.UserId)
                .SetProperty(m => m.UserName, mention.UserName)
                .SetProperty(m => m.QqMessageIndex, m => mention.QqMessageIndex ?? m.QqMessageIndex)
                .SetProperty(m => m.QuotedContextJson, m => mention.QuotedContextJson ?? m.QuotedContextJson)
                .SetProperty(m => m.PlainText, mention.PlainText)
                .SetProperty(m => m.IsCommand, m => m.IsCommand || mention.IsCommand)
                .SetProperty(m => m.HasImage, m => mention.HasImage || m.HasImage)
                .SetProperty(m => m.RawSegmentsJson, m => mention.HasImage ? mention.RawSegmentsJson : m.RawSegmentsJson), ct);
    }

    public async Task<(List<ChatMessage> Items, int TotalCount)> GetPagedMessagesAsync(
        string? groupId, int page, int pageSize, string? source = null, CancellationToken ct = default)
    {
        var query = _dbContext.ChatMessages.AsNoTracking();

        if (!string.IsNullOrEmpty(groupId))
            query = query.Where(m => m.GroupId == groupId);

        query = source switch
        {
            "at" => query.Where(m => m.ChatType == 0 && !m.IsBotMessage && m.HasAtBot),
            "observe" => query.Where(m => m.ChatType == 0 && !m.IsBotMessage && !m.HasAtBot),
            "bot" => query.Where(m => m.IsBotMessage && !m.IsProactive && m.ScheduledRunId == null),
            "scheduled" => query.Where(m => m.ScheduledRunId != null),
            "proactive" => query.Where(m => m.IsBotMessage && m.IsProactive),
            _ => query
        };

        var totalCount = await query.CountAsync(ct);

        var items = await query
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return (items, totalCount);
    }

    public async Task<long> CountMessagesAsync(DateTime? since = null, CancellationToken ct = default)
    {
        var query = _dbContext.ChatMessages.AsNoTracking();
        if (since.HasValue)
            query = query.Where(m => m.CreatedAt >= since.Value);
        return await query.LongCountAsync(ct);
    }

    public async Task<long> CountAiCallsAsync(CancellationToken ct = default) =>
        (await GetAiUsageSummaryAsync(ct: ct)).CallCount;

    public async Task<long> SumTokensAsync(CancellationToken ct = default)
    {
        var usage = await GetAiUsageSummaryAsync(ct: ct);
        return usage.PromptTokens + usage.CompletionTokens;
    }

    public Task<AiUsageSummary> GetAiUsageSummaryAsync(int? days = null, CancellationToken ct = default) =>
        new AiUsageQueries(_dbContext).SummaryAsync(days is null ? null : Since(days.Value), ct);

    public Task<List<DailyTokenStats>> GetDailyTokenStatsAsync(int days, CancellationToken ct = default) =>
        new AiUsageQueries(_dbContext).DailyAsync(Since(days), ct);

    public Task<List<GroupTokenStats>> GetGroupTokenStatsAsync(int days, int top, CancellationToken ct = default) =>
        new AiUsageQueries(_dbContext).GroupsAsync(Since(days), top, ct);

    public Task<List<UserTokenStats>> GetUserTokenStatsAsync(int days, int top, CancellationToken ct = default) =>
        new AiUsageQueries(_dbContext).UsersAsync(Since(days), top, ct);

    // 按北京时间的自然日，与仪表盘“今日消息”使用同一边界。
    private DateTime Since(int days) => _clock.GetUtcNow().UtcDateTime.AddHours(8).Date.AddDays(1 - days).AddHours(-8);

    private async Task<long?> CurrentTurnRowIdAsync(CancellationToken ct)
    {
        var turn = ConversationTurnScope.Current;
        if (turn is null) return null;
        if (turn.MessageRowId is not null) return turn.MessageRowId;
        return await _dbContext.ChatMessages.Where(m => m.MessageId == turn.MessageId)
            .Select(m => (long?)m.Id).SingleOrDefaultAsync(ct);
    }

}
