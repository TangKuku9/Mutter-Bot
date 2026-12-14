using Microsoft.Extensions.Logging;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.QQOfficial;

namespace Mutter.Core.Services;

/// <summary>单轮私聊独有。首片发出前先占用账本，结果不确定时不重放。</summary>
internal sealed class PrivateReplyStream(IQqBotApiService api, IQqPrivateTransport transport,
    IOutgoingReplyStore store, ReplySeqTracker sequences, TimeProvider clock, ILogger logger,
    string peer, string source, string bot, string operation)
{
    private readonly OutgoingReply _reply = new()
    {
        PeerUserId = peer, ReplyToMessageId = source, BotId = bot, AiOperationId = operation
    };
    private QqMessageReceipt _receipt;
    private int _sequence;
    private int _index;
    private bool _fallback;
    private bool _uncertain;
    private bool _duplicate;
    private DateTimeOffset _last;
    private volatile bool _started;
    public bool Started => _started;

    public async Task NotifyAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(1300, ct);
            if (!Started)
                await transport.TypingAsync(peer, source, sequences.Next(source)!.Value, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogDebug(ex, "QQ 输入提示不可用"); }
    }

    public async Task PushAsync(string full, CancellationToken ct)
    {
        if (_uncertain || _duplicate || _fallback || full.Length - _reply.Content.Length < 16
            || clock.GetUtcNow() - _last < TimeSpan.FromMilliseconds(700)) return;
        if (!Started)
        {
            _reply.CreatedAt = clock.GetUtcNow().UtcDateTime;
            _duplicate = await store.PrepareAsync(_reply, null, ct) != null;
            _started = true;
            if (_duplicate) return;
            _sequence = sequences.Next(source)!.Value;
        }
        // 保留最后一个字符给结束片，避免空正文，也不拆开代理项。
        var end = full.Length - (char.IsLowSurrogate(full[^1]) ? 2 : 1);
        try
        {
            _receipt = await transport.StreamAsync(peer, source, _sequence, _index, _receipt.MessageId,
                full[_reply.Content.Length..end], false, ct);
            if (string.IsNullOrEmpty(_receipt.MessageId)) { _uncertain = true; return; }
            _index++;
            _reply.Content = full[..end];
            _last = clock.GetUtcNow();
        }
        catch (QqApiException ex) when (_index == 0 && !QqApiErrorCodes.IsDeliveryUncertain(ex)
            && ex.ErrCode is 11253 or 340069 or 22006 or 404 or 405 or 400 or 403)
        {
            _fallback = true;
        }
        catch (Exception ex)
        {
            _uncertain = true;
            logger.LogWarning(ex, "QQ 流式发送未确认，停止追加");
        }
    }

    public async Task<DeliveryResult> FinishAsync(AiChatResponse? answer, CancellationToken ct)
    {
        if (_duplicate) return new(DeliveryStates.Skipped);
        var content = answer?.RawContent ?? answer?.Content ?? _reply.Content + "\n[生成中断]";
        var result = new DeliveryResult(DeliveryStates.Unknown, _receipt.MessageId, "passive", "流式回复未确认");
        try
        {
            if (!_uncertain && content.StartsWith(_reply.Content, StringComparison.Ordinal))
            {
                _receipt = _fallback
                    ? await api.SendPrivateWithReceiptAsync(peer, OutboundMessage.Text(content, source, sequences.Next(source)), ct)
                    : await transport.StreamAsync(peer, source, _sequence, _index, _receipt.MessageId,
                        content[_reply.Content.Length..], true, ct);
                if (!string.IsNullOrEmpty(_receipt.MessageId))
                    result = new(DeliveryStates.Sent, _receipt.MessageId, "passive", ReferenceIndex: _receipt.ReferenceIndex);
            }
        }
        catch (Exception ex) { logger.LogWarning(ex, "QQ 流式回复结束片未确认"); }
        _reply.Content = content;
        _reply.Model = answer?.Model;
        _reply.PromptTokens = answer?.PromptTokens ?? 0;
        _reply.CompletionTokens = answer?.CompletionTokens ?? 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { await store.CompleteAsync(_reply, result, deadline.Token); }
        catch (Exception ex) { logger.LogError(ex, "QQ 流式投递回执保存失败"); }
        return result;
    }
}
