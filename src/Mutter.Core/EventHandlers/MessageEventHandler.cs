using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mutter.Core;
using Mutter.Core.Configuration;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Proactive;
using Mutter.Core.Services;

namespace Mutter.Core.EventHandlers;

public class MessageEventHandler
{
    private readonly IMessageParser _parser;
    private readonly Services.MessageRouter _router;
    private readonly Services.BotCommandService _commandService;
    private readonly IContextBuilder _contextBuilder;
    private readonly IAiChatService _aiService;
    private readonly IQqBotApiService _apiService;
    private readonly IActiveMessageService _activeMessage;
    private readonly INotificationService _notificationService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConversationWorkQueue _workQueue;
    private readonly ReplyDispatcher _dispatcher;
    private readonly RichUiCapability _richUi;
    private readonly ProactiveObserveService _observe;
    private readonly GroupMessageGate _groupGate;
    private readonly UpstreamHealthTracker _health;
    private readonly RuntimeOptions _runtime;
    private readonly ILogger<MessageEventHandler> _logger;
    private readonly IGroupStickerCollector? _stickerCollector;
    private readonly GroupStickerReplies? _stickerReplies;
    private string _botId = string.Empty;

    private readonly ConcurrentDictionary<string, DateTime> _processedMsgIds = new();

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public MessageEventHandler(
        IMessageParser parser,
        Services.MessageRouter router,
        Services.BotCommandService commandService,
        IContextBuilder contextBuilder,
        IAiChatService aiService,
        IQqBotApiService apiService,
        IActiveMessageService activeMessage,
        INotificationService notificationService,
        IServiceScopeFactory scopeFactory,
        IConversationWorkQueue workQueue,
        ReplyDispatcher dispatcher,
        RichUiCapability richUi,
        ProactiveObserveService observe,
        GroupMessageGate groupGate,
        UpstreamHealthTracker health,
        RuntimeOptions runtime,
        ILogger<MessageEventHandler> logger,
        IGroupStickerCollector? stickerCollector = null,
        GroupStickerReplies? stickerReplies = null)
    {
        _parser = parser;
        _router = router;
        _commandService = commandService;
        _contextBuilder = contextBuilder;
        _aiService = aiService;
        _apiService = apiService;
        _activeMessage = activeMessage;
        _notificationService = notificationService;
        _scopeFactory = scopeFactory;
        _workQueue = workQueue;
        _dispatcher = dispatcher;
        _richUi = richUi;
        _observe = observe;
        _groupGate = groupGate;
        _health = health;
        _runtime = runtime;
        _logger = logger;
        _stickerCollector = stickerCollector;
        _stickerReplies = stickerReplies;
    }

    public void SetBotId(string id) => _botId = id;

    private bool MarkProcessed(string msgId)
    {
        if (!_processedMsgIds.TryAdd(msgId, DateTime.UtcNow)) return false;

        if (_processedMsgIds.Count > 5000)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-10);
            foreach (var kv in _processedMsgIds)
            {
                if (kv.Value < cutoff)
                    _processedMsgIds.TryRemove(kv.Key, out _);
            }
        }

        return true;
    }

    public async Task HandleDispatchAsync(QqDispatch dispatch, CancellationToken ct = default)
    {
        switch (dispatch.EventType)
        {
            case "GROUP_AT_MESSAGE_CREATE":
            case "GROUP_MESSAGE_CREATE":
            {
                var evt = dispatch.Data.Deserialize<GroupMessageEvent>(JsonOptions);
                if (evt is null) return;
                await HandleGroupMessageAsync(evt, isAtBot: dispatch.EventType == "GROUP_AT_MESSAGE_CREATE", ct);
                break;
            }
            case "C2C_MESSAGE_CREATE":
            {
                var evt = dispatch.Data.Deserialize<C2cMessageEvent>(JsonOptions);
                if (evt is null) return;
                await HandleC2cMessageAsync(evt, ct);
                break;
            }
            case "GROUP_ADD_ROBOT":
            {
                var e = dispatch.Data.Deserialize<GroupRobotEvent>(JsonOptions);
                if (e is null) return;
                using var scope = _scopeFactory.CreateScope();
                var configRepo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await configRepo.AddKnownGroupAsync(e.GroupOpenid, null);
                // 自动创建默认群配置（启用），入群即可使用
                var existingConfig = await configRepo.GetGroupConfigAsync(e.GroupOpenid);
                if (existingConfig == null)
                {
                    await configRepo.SaveGroupConfigAsync(new GroupConfig
                    {
                        GroupId = e.GroupOpenid,
                        IsEnabled = true,
                        TriggerMode = 0
                    });
                    _logger.LogInformation("已为群 {GroupOpenid} 自动创建默认配置", e.GroupOpenid);
                }
                _logger.LogInformation("机器人被加入群组 GroupOpenid={GroupOpenid}", e.GroupOpenid);
                break;
            }
            case "GROUP_DEL_ROBOT":
            {
                var e = dispatch.Data.Deserialize<GroupRobotEvent>(JsonOptions);
                if (e is null) return;
                using var scope = _scopeFactory.CreateScope();
                var configRepo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await configRepo.RemoveKnownGroupAsync(e.GroupOpenid);
                _logger.LogInformation("机器人被移出群组 GroupOpenid={GroupOpenid}", e.GroupOpenid);
                break;
            }
            case "FRIEND_ADD":
            {
                var e = dispatch.Data.Deserialize<FriendEvent>(JsonOptions);
                if (e is null) return;
                using var scope = _scopeFactory.CreateScope();
                var configRepo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await configRepo.AddKnownUserAsync(e.Openid, null);
                // 自动启用私聊
                await configRepo.SetPrivateChatEnabledAsync(e.Openid, true);
                _logger.LogInformation("新增好友 UserOpenid={Openid}，已自动启用私聊", e.Openid);
                break;
            }
            case "FRIEND_DEL":
                _logger.LogInformation("用户删除好友");
                break;
            case "C2C_MSG_REJECT":
            {
                var e = dispatch.Data.Deserialize<MsgOptEvent>(JsonOptions);
                if (e?.UserOpenid is not null)
                    await _activeMessage.MarkUserRejectedAsync(e.UserOpenid);
                break;
            }
            case "GROUP_MSG_REJECT":
            {
                var e = dispatch.Data.Deserialize<MsgOptEvent>(JsonOptions);
                if (e?.GroupOpenid is not null)
                    await _activeMessage.MarkGroupRejectedAsync(e.GroupOpenid);
                break;
            }
            case "GROUP_MSG_RECEIVE":
            {
                var e = dispatch.Data.Deserialize<MsgOptEvent>(JsonOptions);
                if (e?.GroupOpenid is not null)
                    await _activeMessage.ClearGroupRejectedAsync(e.GroupOpenid);
                _logger.LogInformation("群 {GroupOpenid} 重新允许接收主动消息", e?.GroupOpenid);
                break;
            }
            case "C2C_MSG_RECEIVE":
            {
                var e = dispatch.Data.Deserialize<MsgOptEvent>(JsonOptions);
                if (e?.UserOpenid is not null)
                    await _activeMessage.ClearUserRejectedAsync(e.UserOpenid);
                _logger.LogInformation("用户 {UserOpenid} 重新允许接收主动消息", e?.UserOpenid);
                break;
            }
            case "INTERACTION_CREATE":
            {
                var evt = dispatch.Data.Deserialize<InteractionCreateEvent>(JsonOptions);
                if (evt is null || string.IsNullOrEmpty(evt.Id)) return;
                if (evt.NeedsResponse) _richUi.ReportInteractionAvailable();   // 回调链路已实通，允许下发回调按钮
                if (!evt.NeedsResponse)
                {
                    // 13 赞踩 / 14 清空会话 / 18~ 授权等无需回应，先留痕便于后续做反馈统计
                    _logger.LogDebug("互动事件（无需回应）type={Type} scene={Scene}", evt.Type, evt.Scene);
                    return;
                }
                await HandleButtonInteractionAsync(evt);
                break;
            }
            case "READY":
                _logger.LogInformation("机器人已就绪 Ready");
                break;
            default:
                _logger.LogDebug("未处理事件 {EventType}", dispatch.EventType);
                break;
        }
    }

    private async Task HandleGroupMessageAsync(GroupMessageEvent evt, bool isAtBot, CancellationToken ct)
    {
        if (evt.Author?.Bot == true || string.IsNullOrEmpty(evt.Id)) return;
        var route = await _router.RouteGroupAsync(evt.GroupOpenid, isAtBot, evt.Content, ct);
        if (!route.ShouldProcess && !route.ShouldObserve && !route.CollectStickers) return;
        var mention = isAtBot || route.BotMentionCode is not null;
        var messageIndex = evt.MessageScene?.MsgIdx;
        if (!_groupGate.ShouldHandle(evt.GroupOpenid, evt.Id, messageIndex, mention, out var observedId)) return;

        var parsed = _parser.Parse(evt.Content, evt.Attachments);
        if (route.BotMentionCode is not null)
        {
            _logger.LogInformation("按识别码判定为 @ 机器人（本次未收到 @ 事件）: GroupId={GroupId}, MsgId={MessageId}",
                evt.GroupOpenid, evt.Id);
            parsed.PlainText = BotMention.Strip(parsed.PlainText, route.BotMentionCode);
        }
        parsed.HasAtBot = mention;
        if (mention) parsed.Quote = MessageParser.ParseGroupQuote(evt);
        var senderId = !string.IsNullOrWhiteSpace(evt.Author?.MemberOpenid)
            ? evt.Author.MemberOpenid : evt.Author?.Id ?? string.Empty;
        var senderName = new[] { evt.Author?.MemberNickname, evt.Author?.Username, senderId }
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "Member";

        var role = evt.Author?.MemberRole;

        var chatMsg = new ChatMessage
        {
            MessageId = evt.Id,
            QqMessageIndex = messageIndex,
            QuotedContextJson = parsed.Quote is null ? null : JsonSerializer.Serialize(parsed.Quote),
            ChatType = 0,
            GroupId = evt.GroupOpenid,
            UserId = senderId,
            UserName = senderName,
            PlainText = parsed.PlainText,
            RawSegmentsJson = parsed.RawSegmentsJson,
            HasImage = parsed.HasImage,
            HasAtBot = parsed.HasAtBot,
            IsBotMessage = false,
            CreatedAt = DateTime.UtcNow
        };

        if (route.ShouldProcess && !await SaveGroupIncomingAsync(chatMsg, parsed, observedId, ct)) return;
        if (observedId is null && route.CollectStickers && parsed.Sticker is { } sticker)
            _stickerCollector?.TryEnqueue(evt.GroupOpenid, sticker);
        if (!route.ShouldProcess && !route.ShouldObserve) return;

        _logger.LogDebug("Message queued: MsgId={MessageId}, Type={MessageType}, User={UserName}",
            evt.Id, "group", senderName);

        if (Services.BotCommandService.LooksLikeCommand(parsed.PlainText) && role is "owner" or "admin")
        {
            await EnqueueAsync(chatMsg, async token =>
            {
                var reply = await _commandService.ExecuteGroupCommandAsync(senderId, parsed.PlainText, evt.GroupOpenid, role, token);
                await SendReplyAsync(evt.GroupOpenid, null, evt.Id, reply, token);
            }, ct);
            return;
        }

        if (mention)
        {
            await EnqueueAiReplyAsync(chatMsg, parsed, ct);
        }
        else if (route.ShouldObserve)
        {
            _observe.Observe(evt.GroupOpenid, senderName, parsed.PlainText, evt.Id, parsed.ImageUrls);
        }
    }

    private async Task<bool> SaveGroupIncomingAsync(ChatMessage incoming, ParsedMessage parsed, string? observedId, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        var stableIndex = MessageScene.IsStableIndex(incoming.QqMessageIndex) ? incoming.QqMessageIndex : null;
        var existing = await repo.FindGroupMessageAsync(incoming.GroupId!, incoming.MessageId, stableIndex, ct);
        if (existing is null && observedId is not null && observedId != incoming.MessageId)
            existing = await repo.FindGroupMessageAsync(incoming.GroupId!, observedId, null, ct);
        if (existing is not null)
        {
            if (!incoming.HasAtBot || existing.HasAtBot) return false;
            if (string.IsNullOrEmpty(incoming.UserId)) incoming.UserId = existing.UserId;
            if (await repo.MarkAtBotAsync(existing.MessageId, ct, incoming) != 1) return false;
            incoming.Id = existing.Id;
            incoming.CreatedAt = existing.CreatedAt;
            if (!incoming.HasImage && existing.HasImage)
            {
                incoming.HasImage = true;
                incoming.RawSegmentsJson = existing.RawSegmentsJson;
                parsed.ImageUrls = MessageParser.ReadStoredImageUrls(existing.RawSegmentsJson).ToList();
                parsed.HasImage = parsed.ImageUrls.Count > 0;
            }
            return true;
        }

        await repo.SaveMessageAsync(incoming, ct);
        try
        {
            await _notificationService.NotifyNewMessageAsync(new
            {
                incoming.Id, incoming.ChatType, incoming.GroupId, incoming.UserId, incoming.UserName,
                incoming.PlainText, incoming.HasImage, incoming.HasAtBot, incoming.IsBotMessage, incoming.CreatedAt
            });
        }
        catch (Exception ex) { _logger.LogError(ex, "Notify new message failed"); }
        return true;
    }

    private async Task HandleC2cMessageAsync(C2cMessageEvent evt, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(evt.Id)) return;
        if (!MarkProcessed(evt.Id)) return;

        var parsed = _parser.Parse(evt.Content, evt.Attachments);

        var shouldProcess = await _router.ShouldProcessPrivateAsync(evt.Author?.UserOpenid ?? string.Empty, ct);
        if (!shouldProcess) return;

        var senderId = evt.Author?.UserOpenid ?? string.Empty;
        var senderName = !string.IsNullOrWhiteSpace(evt.Author?.Username)
            ? evt.Author!.Username!
            : senderId.Length > 0 ? senderId : "User";

        var chatMsg = new ChatMessage
        {
            MessageId = evt.Id,
            ChatType = 1,
            GroupId = null,
            UserId = senderId,
            UserName = senderName,
            PlainText = parsed.PlainText,
            RawSegmentsJson = parsed.RawSegmentsJson,
            HasImage = parsed.HasImage,
            HasAtBot = parsed.HasAtBot,
            IsBotMessage = false,
            CreatedAt = DateTime.UtcNow
        };

        if (!await SaveIncomingAsync(chatMsg, ct)) return;
        try
        {
            await _notificationService.NotifyNewMessageAsync(new
            {
                chatMsg.Id, chatMsg.ChatType, chatMsg.GroupId, chatMsg.UserId,
                chatMsg.UserName, chatMsg.PlainText, chatMsg.HasImage,
                chatMsg.HasAtBot, chatMsg.IsBotMessage, chatMsg.CreatedAt
            });
        }
        catch (Exception ex) { _logger.LogError(ex, "Notify new message failed"); }

        _logger.LogDebug("Message queued: MsgId={MessageId}, Type={MessageType}, User={UserName}",
            evt.Id, "private", senderName);

        if (Services.BotCommandService.LooksLikeCommand(parsed.PlainText))
        {
            using var scope = _scopeFactory.CreateScope();
            var configRepo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            if (await configRepo.IsPrivateChatAdminAsync(senderId))
            {
                await EnqueueAsync(chatMsg, async token =>
                {
                    var reply = await _commandService.ExecuteAsync(senderId, parsed.PlainText, token);
                    await SendReplyAsync(null, senderId, evt.Id, reply, token);
                }, ct);
                return;
            }
        }

        await EnqueueAiReplyAsync(chatMsg, parsed, ct);
    }

    /// <summary>返回是否真正入库；重复事件不落库，也不再把 Id=0 推送给面板。</summary>
    private async Task<bool> SaveIncomingAsync(ChatMessage message, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        if (await repo.IsMessageIdExistsAsync(message.MessageId, ct)) return false;
        await repo.SaveMessageAsync(message, ct);
        return true;
    }

    private Task EnqueueAiReplyAsync(ChatMessage incoming, ParsedMessage parsed, CancellationToken ct)
    {
        var batch = new ConversationReplyBatch(incoming, parsed);
        return EnqueueAsync(incoming, token => ProcessAiReplyAsync(batch, token), ct, batch);
    }

    private async Task EnqueueAsync(ChatMessage incoming, Func<CancellationToken, Task> work, CancellationToken ct,
        ConversationReplyBatch? replyBatch = null)
    {
        var conversation = incoming.GroupId is not null ? $"g:{incoming.GroupId}" : $"u:{incoming.UserId}";
        // 满足批次条件的补充可以合并进同一会话中尚未开始的回复。
        // 上游降级时同步缩短队龄：早点给一句诚实的提示，而不是让消息排到自然超时。
        var result = _workQueue.TryEnqueue(conversation, async token =>
        {
            var latest = replyBatch?.Latest ?? incoming;
            using var turn = new ConversationTurnScope(latest.MessageId, latest.CreatedAt,
                latest.Id > 0 ? latest.Id : null, replyBatch?.Messages);
            await work(token);
        }, onExpired: token => SendReplyAsync(incoming.GroupId, incoming.GroupId is null ? incoming.UserId : null,
            replyBatch?.Latest.MessageId ?? incoming.MessageId, "等待回复超时，请稍后再试。", token), description: incoming.UserName,
            coalesce: replyBatch is not null, replyBatch: replyBatch,
            maxQueueAge: replyBatch is not null && _health.IsDegraded
                ? TimeSpan.FromSeconds(_runtime.DegradedQueueAgeSeconds) : null);
        if (result == EnqueueResult.Accepted) return;
        if (result == EnqueueResult.Coalesced)
        {
            // 实际输入已加入排队批次，执行时统一构建上下文，不再单独发送提示。
            _logger.LogInformation("会话已有排队回复，合并本次消息 conversation={Conversation} msg={MessageId}",
                conversation, incoming.MessageId);
            return;
        }
        await SendReplyAsync(incoming.GroupId, incoming.GroupId is null ? incoming.UserId : null,
            incoming.MessageId, "AI 繁忙，请稍后再试。", ct);
    }

    private async Task ProcessAiReplyAsync(ConversationReplyBatch batch, CancellationToken ct)
    {
        var latest = batch.Latest;
        var groupOpenId = latest.GroupId;
        var userOpenId = groupOpenId is null ? latest.UserId : null;
        var senderId = latest.UserId;
        var senderName = latest.UserName;
        var msgId = latest.MessageId;
        var parsed = batch.LatestInput;
        // 队列令牌只负责“宿主是否还在跑”；120 秒生成期限只覆盖模型调用。
        // 生成成功后必须用一个独立的投递期限，否则截止时间一到，已经写好的回复会被丢掉。
        var hostToken = ct;
        using var operation = AiCallScope.Begin(ct, "reply", new(groupOpenId, senderId, senderName, msgId));
        RuntimeActivity.Current?.Mark("context");
        ct = operation.Token;
        AiChatResponse response;
        var stickerChoices = StickerChoices.Empty;
        GroupStickerSelection? requestedSticker = null;
        var clarificationOnly = false;
        var useMarkdown = groupOpenId is not null && _richUi.UseMarkdown(groupOpenId);
        try
        {
            var context = groupOpenId is not null
                ? await _contextBuilder.BuildGroupReplyContextAsync(batch, ct)
                : await _contextBuilder.BuildPrivateContextAsync(senderId, parsed.PlainText, senderName, ct);
            if (context.GroupReply?.Clarification is { } question)
            {
                RuntimeActivity.Current?.Mark("clarify");
                response = new AiChatResponse { Content = question };
                clarificationOnly = true;
            }
            else
            {
                try { await _notificationService.NotifyAiResponseStartedAsync(groupOpenId, senderName); }
                catch (Exception ex) { _logger.LogWarning(ex, "Notify AI start failed"); }
                if (AiCallScope.Current is { } callScope)
                    callScope.AutomaticMemory = context.AutomaticMemory;

                var systemPrompt = context.ComposeSystemPrompt();
                var aiConfig = context.EffectiveConfig;
                var imageUrls = context.GroupReply is null
                    ? aiConfig.CapAttachedImages(batch.Items.SelectMany(item => item.Parsed.ImageUrls).ToArray()) : [];
                if (useMarkdown && _stickerReplies is not null)
                {
                    var choices = await _stickerReplies.ChoicesAsync(groupOpenId!, proactive: false, aiConfig, ct);
                    requestedSticker = GroupStickerReplies.RequestedOnlineSticker(parsed.PlainText, choices);
                    var suffix = GroupStickerReplies.Prompt(choices);
                    var currentSize = systemPrompt.Length + 8 + context.Messages.Sum(message => message.Content.Length + 8)
                        + (context.GroupReply?.Attachments.Count ?? imageUrls.Count) * AiRequestBudget.ImageTokens;
                    var budget = AiRequestBudget.InputBudget(aiConfig.MaxTokens,
                        aiConfig.ContextWindowTokens, aiConfig.MaxInputTokens);
                    if (suffix.Length > 0 && currentSize + suffix.Length <= budget)
                    {
                        systemPrompt += suffix;
                        stickerChoices = choices;
                    }
                }
                if (requestedSticker is not null) aiConfig = aiConfig with { WebSearchEnabled = false };
                response = context.GroupReply is { } groupReply
                    ? await _aiService.ChatReplyAsync(systemPrompt, context.Messages, groupReply, aiConfig, useMarkdown, ct)
                    : await _aiService.ChatReplyAsync(systemPrompt, context.Messages, imageUrls, aiConfig, useMarkdown, ct);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("AI reply cancelled msg={Message}", msgId);
            RuntimeActivity.Current?.Outcome(hostToken.IsCancellationRequested ? "cancelled" : "timeout");
            if (!hostToken.IsCancellationRequested)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await SendReplyAsync(groupOpenId, userOpenId, msgId, "AI 处理超时，请稍后再试。", deadline.Token);
                RuntimeActivity.Current?.Outcome("timeout");
            }
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI generation failed");
            var (error, detail) = ex switch
            {
                AiInputTooLargeException => (ex.Message, ex.Message),
                AiRequestException { StatusCode: 429 } => ("AI 服务暂时限流，请稍后再试。", "模型限流（HTTP 429）"),
                _ => ("AI 处理失败，请稍后再试。", "模型生成失败")
            };
            // 生成已经失败，不能再让生成期限决定错误提示发不发得出去。
            using var errorDeadline = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            errorDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            await SendReplyAsync(groupOpenId, userOpenId, msgId, error, errorDeadline.Token);
            RuntimeActivity.Current?.Outcome("failed", detail);
            return;
        }

        using var deliveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        deliveryDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        DeliveryResult delivery;
        var sticker = GroupStickerReplies.TakeChoice(response, stickerChoices) ?? requestedSticker;
        if (requestedSticker is not null && string.IsNullOrWhiteSpace(response.Content)) response.Content = "我找找看。";
        try
        {
            delivery = await _dispatcher.SendAsync(new OutgoingReply
            {
                GroupId = groupOpenId, PeerUserId = userOpenId, BotId = _botId,
                ReplyToMessageId = msgId, Content = response.Content, Model = response.Model,
                PromptTokens = response.PromptTokens, CompletionTokens = response.CompletionTokens
            }, allowActive: true, deliveryDeadline.Token, response.SearchMarkdown, sticker);
        }
        catch (OperationCanceledException) when (!hostToken.IsCancellationRequested)
        {
            _logger.LogWarning("AI reply delivery deadline reached msg={Message}", msgId);
            return;
        }
        if (!delivery.Sent)
        {
            _logger.LogWarning("AI reply not confirmed msg={Message} state={State}", msgId, delivery.State);
            return;
        }
        if (clarificationOnly) return;
        try
        {
            await _notificationService.NotifyAiResponseCompletedAsync(new
            {
                GroupId = groupOpenId, Model = response.Model,
                TotalTokens = response.TotalTokens, Content = response.Content,
                DeliveryState = delivery.State, delivery.HasImage
            });
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Notify AI complete failed"); }
    }

    private Task<DeliveryResult> SendReplyAsync(string? groupOpenId, string? userOpenId,
        string? msgId, string content, CancellationToken ct = default) =>
        _dispatcher.SendAsync(new OutgoingReply
        {
            GroupId = groupOpenId, PeerUserId = userOpenId, BotId = _botId,
            ReplyToMessageId = msgId, Content = content
        }, allowActive: true, ct);

    /// <summary>
    /// 按钮回调。
    /// 主分支不做按钮业务（菜单随修仙域移到 xianxia 分支），但仍要 ACK：
    /// 官方要求 3 秒内回应互动，否则客户端一直 loading；
    /// 同时 Ack 成功本身是"回调链路已实通"的证据，供富交互能力门控决策。
    /// </summary>
    private async Task HandleButtonInteractionAsync(InteractionCreateEvent evt)
    {
        // 无论后续能不能处理，先 ACK 解除用户侧 loading（最多等 1.5s，不拖死事件回包）
        await AckInteractionAsync(evt.Id);
        _logger.LogDebug("按钮互动已 ACK（主分支无按钮业务）data={Data} scene={Scene}", evt.ButtonData, evt.Scene);
    }

    private async Task AckInteractionAsync(string interactionId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
            await _apiService.ReplyInteractionAsync(interactionId, InteractionReply.Ok(), cts.Token);
        }
        catch (Exception ex)
        {
            // ACK 失败只影响用户侧按钮转圈超时
            _logger.LogWarning(ex, "回应互动失败 interaction={Id}", interactionId);
        }
    }

}
