namespace Mutter.Core.Interfaces;

/// <summary>入队结果：Accepted 正常排队；Coalesced 已合并进该会话已有的排队回复；Rejected 有界拒绝。</summary>
public enum EnqueueResult
{
    Accepted = 0,
    Coalesced = 1,
    Rejected = 2
}

public interface IConversationWorkQueue
{
    /// <summary>有界接纳；同会话的用户任务按入队顺序执行，群内主动评估让位于用户请求。
    /// coalesce=true（AI 回复路径）且会话已有可合并的排队回复时，新条目被吸收：
    /// 合并 replyBatch 的实际输入并刷新过期时间，不单独排队、不发任何提示。</summary>
    EnqueueResult TryEnqueue(string conversationId, Func<CancellationToken, Task> work,
        bool background = false, TimeSpan? maxQueueAge = null,
        Func<CancellationToken, Task>? onExpired = null, string? description = null, bool coalesce = false,
        Mutter.Core.Models.ConversationReplyBatch? replyBatch = null);

    /// <summary>主动评估转入投递后，不再因新消息取消，以免中断已经开始的 QQ 请求。</summary>
    void BeginProactiveDelivery(string groupId, CancellationToken workToken);

    Mutter.Core.Models.ConversationQueueSnapshot Snapshot();
}
