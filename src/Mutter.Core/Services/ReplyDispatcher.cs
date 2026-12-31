using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mutter.Core.Interfaces;
using Mutter.Core.Configuration;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Proactive;
using Mutter.Core.Services.WebSearch;

namespace Mutter.Core.Services;

/// <summary>统一投递出口：最终策略、持久化意图、平台回执和聊天历史各有明确语义。</summary>
public sealed class ReplyDispatcher(
    IQqBotApiService api, IActiveMessageService active, ReplySeqTracker sequences,
    IOutgoingReplyStore store, IServiceScopeFactory scopes, TimeProvider clock,
    RichUiCapability richUi, ILogger<ReplyDispatcher> logger, GroupStickerReplies? stickerReplies = null)
{
    internal PrivateReplyStream? PrivateStream(string? peer, string source, string bot, string operation) =>
        peer != null && api is IQqPrivateTransport transport
            ? new(api, transport, store, sequences, clock, logger, peer, source, bot, operation) : null;

    // 与择机聊天共用群开关、静默时段和真实主动通道限额，不消耗接话额度。
    public async Task<string?> ScheduledBlockAsync(string groupId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var configs = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var group = await configs.GetGroupConfigAsync(groupId, ct);
        if (group?.IsEnabled != true) return "群未启用";
        var limits = (await configs.GetProactiveConfigAsync(ct)).WithOverrides(group.ProactiveOverrides);
        if (!limits.AllowActiveChannel) return "已关闭主动通道";
        if (limits.IsQuietNow(clock.GetUtcNow().UtcDateTime)) return "当前处于静默时段";
        var quota = await active.GetGroupQuotaStatusAsync(groupId, ct);
        if (quota.Rejected) return "群已拒收主动消息";
        if (quota.UsedToday >= quota.Quota || quota.SentLastMinute >= quota.MinuteQuota) return "群主动发送次数已达上限";
        return null;
    }

    public async Task<DeliveryResult> SendAsync(OutgoingReply reply, bool allowActive, CancellationToken ct = default,
        SearchReplyMarkdown? searchMarkdown = null, GroupStickerSelection? stickerSelection = null,
        string? markdownText = null)
    {
        if (ct.IsCancellationRequested)
            return new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedCancelled);
        reply.AiOperationId ??= AiCallScope.Current?.OperationId ?? RuntimeActivity.Current?.Id;
        RuntimeActivity.Current?.Mark("delivery_policy");
        ProactiveChatConfig? limits = null;
        if (reply.ScheduledRunId is not null)
        {
            if (reply.GroupId is null || reply.ReplyToMessageId != null || reply.IsProactive || !allowActive)
                return new DeliveryResult(DeliveryStates.Skipped, Detail: "无有效的定时投递通道");
            if (await ScheduledBlockAsync(reply.GroupId, ct) is { } reason)
                return new DeliveryResult(DeliveryStates.Skipped, Detail: reason);
        }
        else if (reply.IsProactive)
        {
            using var scope = scopes.CreateScope();
            var configs = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            limits = await configs.GetProactiveConfigAsync(ct);
            var group = await configs.GetGroupConfigAsync(reply.GroupId!, ct);
            if (!limits.Enabled || group is not { IsEnabled: true, AiProactiveEnabled: true } || group.PausedUntilUtc > clock.GetUtcNow().UtcDateTime)
                return new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedDisabled);
            limits = limits.WithOverrides(group.ProactiveOverrides);
            if (limits.IsQuietNow(clock.GetUtcNow().UtcDateTime))
                return new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedQuietHours);
            allowActive = limits.AllowActiveChannel;
        }

        reply.CreatedAt = clock.GetUtcNow().UtcDateTime;
        string? blocked;
        try { blocked = await store.PrepareAsync(reply, limits, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedCancelled);
        }
        if (blocked is not null) return new DeliveryResult(DeliveryStates.Skipped, Detail: blocked);
        if (reply.IsProactive || reply.ReplyToMessageId is null && reply.ScheduledRunId is null
            || !richUi.UseMarkdown(reply.GroupId))
            searchMarkdown = null;
        PreparedGroupSticker? sticker = null;
        if (searchMarkdown is null && stickerSelection is not null && stickerReplies is not null
            && reply.GroupId is not null && (reply.ReplyToMessageId is not null || reply.IsProactive && allowActive)
            && richUi.UseMarkdown(reply.GroupId))
        {
            var prepared = await stickerReplies.PrepareAsync(reply.GroupId, stickerSelection, reply.Content, reply.IsProactive,
                richUi.Options.MaxMarkdownChars, ct);
            if (prepared is not null && richUi.UseMarkdown(reply.GroupId))
            {
                sticker = prepared;
                searchMarkdown = sticker.Message;
            }
        }
        var result = limits?.IsQuietNow(clock.GetUtcNow().UtcDateTime) == true
            ? new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedQuietHours)
            : await SendCoreAsync(reply, allowActive, searchMarkdown, markdownText, ct);

        // 取消/超时可能发生在平台已接受之后，记账使用独立的有限截止时间。
        using var completionDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await store.CompleteAsync(reply, result, completionDeadline.Token); }
        catch (Exception ex)
        {
            // 已有平台回执不能因数据库故障变成发送失败，更不能触发再次发送。
            logger.LogError(ex, "Delivery receipt could not be persisted id={Id} state={State}", reply.Id, result.State);
            result = result with { Detail = $"{result.Detail}；投递回执暂未写入，待发送记录保留供核查" };
        }
        if (sticker is not null)
            await stickerReplies!.CompleteAsync(reply.GroupId!, sticker, result);
        RuntimeActivity.Current?.Outcome(result.State, result.Detail);
        return result;
    }

    private async Task<DeliveryResult> SendCoreAsync(OutgoingReply reply, bool allowActive,
        SearchReplyMarkdown? searchMarkdown, string? markdownText, CancellationToken ct)
    {
        // 只有真正开始调用平台接口之后的取消才算“结果未知”。发送前取消没有副作用，
        // 记为 skipped 才能和网络中断区分开，也不会白占主动发言配额。
        var sendStarted = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            RuntimeActivity.Current?.Mark("sending");
            if (reply.Interaction || reply.MentionAll)
            {
                if (!reply.IsCommand || reply.ReplyToMessageId == null || (reply.MentionAll && reply.GroupId == null))
                    return new DeliveryResult(DeliveryStates.Failed, Detail: "缺少指令来源");
                sendStarted = true;
                var result = await SendRichPassiveAsync(reply, new OutboundMessage
                {
                    PlainText = reply.Content, MentionAll = reply.MentionAll,
                    MsgId = reply.Interaction ? null : reply.ReplyToMessageId,
                    EventId = reply.Interaction ? reply.ReplyToMessageId : null,
                    MsgSeq = sequences.Next(reply.ReplyToMessageId)
                }, ct);
                return result.MessageId == null ? new DeliveryResult(DeliveryStates.Unknown)
                    : new DeliveryResult(DeliveryStates.Sent, result.MessageId, "passive", ReferenceIndex: result.ReferenceIndex);
            }
            if (searchMarkdown is not null && reply.ReplyToMessageId is not null)
            {
                var result = await SendPassiveSearchReplyAsync(reply, searchMarkdown, ct);
                if (result is not null) return result;
            }
            else if (reply.ReplyToMessageId is not null)
            {
                var seq = sequences.Next(reply.ReplyToMessageId) ?? 0;
                var markdown = TryCreateMarkdown(reply, reply.ReplyToMessageId, seq, markdownText);
                sendStarted = true;
                try
                {
                    var receipt = markdown is null
                        ? await SendPlainPassiveAsync(reply, reply.ReplyToMessageId, seq, ct)
                        : await SendRichPassiveAsync(reply, markdown, ct);
                    if (markdown is not null)
                    {
                        richUi.MarkOk(RichUiCapability.CapMarkdown);
                        richUi.CountMarkdownSent();
                    }
                    return string.IsNullOrEmpty(receipt.MessageId) ? new DeliveryResult(DeliveryStates.Unknown)
                        : new DeliveryResult(DeliveryStates.Sent, receipt.MessageId, "passive", ReferenceIndex: receipt.ReferenceIndex);
                }
                catch (QqApiException ex) when (markdown is not null && !QqApiErrorCodes.IsDeliveryUncertain(ex)
                    && (QqApiErrorCodes.IsMarkdownDenied(ex.ErrCode) || QqApiErrorCodes.IsKeyboardDenied(ex.ErrCode)))
                {
                    // 平台已明确拒绝 Markdown；重发纯文本是明确的降级，不是回执不明时的盲重试。
                    richUi.ReportDenied(QqApiErrorCodes.IsKeyboardDenied(ex.ErrCode) ? RichUiCapability.CapKeyboard : RichUiCapability.CapMarkdown, ex.ErrCode);
                    richUi.CountPlainFallback();
                    richUi.CountDegradeRetry();
                    logger.LogWarning("Markdown 回复被拒，降级纯文本 id={Id} code={Code}", reply.Id, ex.ErrCode);
                    var retrySeq = sequences.Next(reply.ReplyToMessageId) ?? 0;
                    try
                    {
                        var receipt = await SendPlainPassiveAsync(reply, reply.ReplyToMessageId, retrySeq, ct);
                        return string.IsNullOrEmpty(receipt.MessageId) ? new DeliveryResult(DeliveryStates.Unknown)
                            : new DeliveryResult(DeliveryStates.Sent, receipt.MessageId, "passive", ReferenceIndex: receipt.ReferenceIndex);
                    }
                    catch (QqApiException plainEx)
                    {
                        if (QqApiErrorCodes.IsDeliveryUncertain(plainEx))
                            return new DeliveryResult(DeliveryStates.Unknown, Detail: plainEx.Message);
                        // 纯文本也被平台明确拒收：恢复原有被动失败→主动通道策略，不能误记未知。
                        sendStarted = false;
                        logger.LogWarning("Passive fallback rejected id={Id} code={Code}", reply.Id, plainEx.ErrCode);
                        if (!allowActive) return new DeliveryResult(DeliveryStates.Failed, Detail: ProactiveOutcomes.FailedNoChannel);
                    }
                }
                catch (QqApiException ex)
                {
                    if (QqApiErrorCodes.IsDeliveryUncertain(ex))
                        return new DeliveryResult(DeliveryStates.Unknown, Detail: ex.Message);
                    // 平台明确拒收，本条没有发出去；后续改走主动通道仍属发送前。
                    sendStarted = false;
                    logger.LogWarning("Passive reply rejected id={Id} code={Code}", reply.Id, ex.ErrCode);
                    if (!allowActive) return new DeliveryResult(DeliveryStates.Failed, Detail: ProactiveOutcomes.FailedNoChannel);
                }
            }
            if (!allowActive) return new DeliveryResult(DeliveryStates.Failed, Detail: ProactiveOutcomes.FailedNoChannel);
            ct.ThrowIfCancellationRequested();
            sendStarted = true;
            var activeMarkdown = reply.IsProactive && searchMarkdown?.Image is { } image
                ? new OutboundMessage
                {
                    PlainText = reply.Content, MarkdownText = searchMarkdown.Text + "\n\n" + image,
                    MarkdownWithoutImage = searchMarkdown.Text, ForceVerifyImageResource = true
                }
                : reply.ScheduledRunId is not null && searchMarkdown is not null && reply.GroupId is not null
                    && searchMarkdown.Text.Length <= richUi.Options.MaxMarkdownChars
                    ? new OutboundMessage
                    {
                        PlainText = reply.Content, MarkdownText = searchMarkdown.Text,
                        MarkdownWithoutImage = searchMarkdown.Text
                    }
                    : reply.ScheduledRunId is null && reply.GroupId is not null ? TryCreateMarkdown(reply, null, null, markdownText) : null;
            var activeResult = reply.GroupId is not null
                ? activeMarkdown is not null
                    ? await active.SendGroupActiveRichAsync(reply.GroupId, activeMarkdown, ct)
                    : await active.SendGroupActiveAsync(reply.GroupId, reply.Content, ct)
                : await active.SendPrivateActiveAsync(reply.PeerUserId!, reply.Content, ct);
            if (reply.ScheduledRunId is not null && activeResult.Success && string.IsNullOrEmpty(activeResult.MessageId))
                return new DeliveryResult(DeliveryStates.Unknown, Detail: "缺少平台回执");
            return activeResult.Success
                ? new DeliveryResult(DeliveryStates.Sent, activeResult.MessageId, "active",
                    HasImage: activeResult.HasImage, ImageMaterialRejected: activeResult.ImageMaterialRejected,
                    ReferenceIndex: activeResult.ReferenceIndex)
                : new DeliveryResult(activeResult.Reason == "unknown" ? DeliveryStates.Unknown : DeliveryStates.Failed,
                    Detail: activeResult.Reason is "rejected" ? ProactiveOutcomes.FailedReceiverRejected
                        : activeResult.Reason is "quota_exhausted" or "rate_limited" ? ProactiveOutcomes.FailedRateLimited
                        : activeResult.ErrorMessage ?? ProactiveOutcomes.FailedApiError,
                    ImageMaterialRejected: activeResult.ImageMaterialRejected);
        }
        catch (OperationCanceledException) when (!sendStarted)
        {
            logger.LogInformation("Delivery cancelled before platform call id={Id}", reply.Id);
            return new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedCancelled);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Delivery outcome unknown id={Id}; will not replay", reply.Id);
            return new DeliveryResult(DeliveryStates.Unknown, Detail: ex.Message);
        }
    }

    /// <summary>明确拒收时可以更换格式。不确定时保留原发送意图。</summary>
    private async Task<DeliveryResult?> SendPassiveSearchReplyAsync(OutgoingReply reply,
        SearchReplyMarkdown search, CancellationToken ct)
    {
        if (richUi.Options.SearchCards && search.Card is { } card)
        {
            try
            {
                var receipt = await SendRichPassiveAsync(reply, new OutboundMessage
                {
                    Card = card, MsgId = reply.ReplyToMessageId, MsgSeq = sequences.Next(reply.ReplyToMessageId)
                }, ct);
                return receipt.MessageId == null ? new DeliveryResult(DeliveryStates.Unknown)
                    : new DeliveryResult(DeliveryStates.Sent, receipt.MessageId, "passive",
                        HasImage: true, ReferenceIndex: receipt.ReferenceIndex);
            }
            catch (QqApiException ex) when (!QqApiErrorCodes.IsDeliveryUncertain(ex)
                && ex.ErrCode is 304004 or 340069 or 22006 or 40034004 or 40054010 or 40054007 or 304003)
            {
                logger.LogInformation("QQ 不支持本次图文卡片，改用常规回复 code={Code}", ex.ErrCode);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "图文卡片未确认，停止重发");
                return new DeliveryResult(DeliveryStates.Unknown);
            }
        }
        var maxChars = richUi.Options.MaxMarkdownChars;
        string? markdown = search.Text.Length <= maxChars ? search.Text : null;
        var withImage = markdown is not null && search.Image is { } image
            && markdown.Length + image.Length + 2 <= maxChars;
        if (withImage) markdown += "\n\n" + search.Image;
        var materialRejected = false;

        while (true)
        {
            if (ct.IsCancellationRequested)
                return new DeliveryResult(DeliveryStates.Skipped, Detail: ProactiveOutcomes.SkippedCancelled);
            var message = new OutboundMessage
            {
                PlainText = reply.Content,
                MarkdownText = markdown,
                ForceVerifyImageResource = withImage,
                MsgId = reply.ReplyToMessageId,
                MsgSeq = sequences.Next(reply.ReplyToMessageId)
            };
            try
            {
                var receipt = await SendRichPassiveAsync(reply, message, ct);
                if (string.IsNullOrEmpty(receipt.MessageId))
                    return new DeliveryResult(DeliveryStates.Unknown, Detail: "QQ 未返回确认消息 ID");
                if (markdown is not null)
                {
                    richUi.MarkOk(RichUiCapability.CapMarkdown);
                    richUi.CountMarkdownSent();
                }
                return new DeliveryResult(DeliveryStates.Sent, receipt.MessageId, "passive",
                    HasImage: withImage, ImageMaterialRejected: materialRejected, ReferenceIndex: receipt.ReferenceIndex);
            }
            catch (QqApiException ex)
            {
                var code = ex.ErrCode;
                if (QqApiErrorCodes.IsDeliveryUncertain(ex))
                    return new DeliveryResult(DeliveryStates.Unknown, Detail: $"QQ 未确认送达 ({code})");
                if (ex.HttpStatus == 429 || code == 40034100)
                    return new DeliveryResult(DeliveryStates.Failed, Detail: ProactiveOutcomes.FailedRateLimited);
                if (code is 304027 or 304103 or 40034005 or 40034128)
                    return null; // 被动槽位失效，交回现有主动通道策略；不再携带图片。
                if (markdown is null)
                    return new DeliveryResult(DeliveryStates.Failed, Detail: $"QQ 拒收搜索回复 ({code})");

                if (withImage && QqApiErrorCodes.IsImageDenied(code))
                {
                    materialRejected = QqApiErrorCodes.IsImageMaterialDenied(code);
                    markdown = search.Text;
                }
                else if (QqApiErrorCodes.IsMarkdownDenied(code) || code is 40054007 or 40054010 or 304003)
                {
                    if (code is 304036 or 40034127 or 50056)
                        richUi.ReportDenied(RichUiCapability.CapMarkdown, code);
                    richUi.CountPlainFallback();
                    markdown = null;
                }
                else
                    return new DeliveryResult(DeliveryStates.Failed, Detail: $"QQ 拒收搜索回复 ({code})");

                withImage = false;
                richUi.CountDegradeRetry();
                logger.LogInformation("搜索回复降级 id={Id} code={Code} trace={TraceId}", reply.Id, code, ex.TraceId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "搜索回复未确认 id={Id}", reply.Id);
                return new DeliveryResult(DeliveryStates.Unknown, Detail: "QQ 发送结果未确认");
            }
        }
    }

    private OutboundMessage? TryCreateMarkdown(OutgoingReply reply, string? msgId, int? msgSeq, string? markdownText)
    {
        if (!richUi.UseMarkdown(reply.GroupId)) return null;
        var formatted = markdownText is not null
            ? new OutboundMessage { PlainText = reply.Content, MarkdownText = markdownText, MsgId = msgId, MsgSeq = msgSeq }
            : AiReplyMarkdownFormatter.Format(reply.Content, msgId, msgSeq);
        if (reply.IsCommand && reply.Content.StartsWith("可用指令", StringComparison.Ordinal)
            && richUi.EffectiveKeyboardMode(reply.GroupId) is var mode && mode != GameKeyboardMode.None)
        {
            bool group = reply.GroupId is not null;
            var command = group ? "/status" : "/new";
            formatted = formatted with { Keyboard = new KeyboardSpec
            {
                Content = new KeyboardContentSpec { Rows = [new KeyboardRowSpec { Buttons =
                [
                    new KeyboardButtonSpec
                    {
                        Id = "primary", RenderData = new() { Label = group ? "本群状态" : "新对话", VisitedLabel = "已选择" },
                        Action = mode == GameKeyboardMode.Callback
                            ? new() { Type = 1, Data = group ? "mutter.status" : "mutter.new" }
                            : new() { Type = 2, Data = command }
                    },
                    new KeyboardButtonSpec { Id = "search", RenderData = new() { Label = "联网搜索", VisitedLabel = "搜索" },
                        Action = new() { Type = 2, Data = "/search " } }
                ] }] }
            }};
        }
        return formatted.MarkdownText is { Length: > 0 } markdown
            && markdown.Length <= richUi.Options.MaxMarkdownChars ? formatted : null;
    }

    private Task<QqMessageReceipt> SendPlainPassiveAsync(OutgoingReply reply, string? msgId, int? msgSeq, CancellationToken ct) =>
        reply.GroupId is not null && reply.ReplyToMessageIndex is null
            ? api.SendGroupMessageWithReceiptAsync(reply.GroupId, reply.Content, msgId, msgSeq, ct)
            : SendRichPassiveAsync(reply, OutboundMessage.Text(reply.Content, msgId, msgSeq), ct);

    private async Task<QqMessageReceipt> SendRichPassiveAsync(OutgoingReply reply, OutboundMessage message, CancellationToken ct)
    {
        if (reply.GroupId is null)
            return await api.SendPrivateWithReceiptAsync(reply.PeerUserId!, message, ct);

        var index = MessageScene.NormalizeIndex(reply.ReplyToMessageIndex);
        if (reply.IsProactive || reply.Interaction || message.MsgId is null || !richUi.UseMessageReference(reply.GroupId)
            || !MessageScene.IsStableIndex(index) || index == "REFIDX_")
            return await api.SendGroupRichWithReceiptAsync(reply.GroupId, message, ct);

        try
        {
            return await api.SendGroupRichWithReceiptAsync(reply.GroupId, message with { RefMessageId = index }, ct);
        }
        catch (QqApiException ex) when (ex.ErrCode == 304061 && !QqApiErrorCodes.IsDeliveryUncertain(ex))
        {
            // QQ 明确拒收消息内容时，保留原被动回复目标，只去掉可选引用再试一次。
            reply.ReplyToMessageIndex = null;
            return await api.SendGroupRichWithReceiptAsync(reply.GroupId,
                message with { MsgSeq = sequences.Next(message.MsgId) }, ct);
        }
    }
}
