using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Mutter.Core.Configuration;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Proactive;
using Mutter.Core.Services;
using Mutter.Core.Services.DecisionModels;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;

namespace Mutter.Infrastructure.Services;

/// <summary>
/// 单次主动发言工作流：观察快照、上下文、判定、按需检索、最终策略与投递。
/// 判定阶段可走原 LLM 链路、决策模型先判后写链路，或影子运行。
/// </summary>
public sealed class ProactiveWorkflow : IAsyncDisposable
{
    private static readonly JsonSerializerOptions DecisionJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ProactiveObserveService _observe;
    private readonly ProactiveSpeaker _speaker;
    private readonly IStructuredAiService _structuredAi;
    private readonly IAiChatService _ai;
    private readonly IContextBuilder _contextBuilder;
    private readonly DecisionModelService _decisionModels;
    private readonly IAiImageResolver _imageResolver;
    private readonly ILogger<ProactiveWorkflow> _logger;
    private readonly TimeProvider _clock;
    private readonly RuntimeOptions _runtime;
    private readonly GroupStickerReplies? _stickerReplies;
    private readonly RichUiCapability? _richUi;
    private readonly IConversationWorkQueue _queue;
    private readonly CancellationTokenSource _shutdown;
    private readonly HashSet<Task> _shadowTasks = [];

    public ProactiveWorkflow(
        IServiceScopeFactory scopeFactory,
        ProactiveObserveService observe,
        ProactiveSpeaker speaker,
        IStructuredAiService structuredAi,
        IAiChatService ai,
        IContextBuilder contextBuilder,
        DecisionModelService decisionModels,
        IAiImageResolver imageResolver,
        ILogger<ProactiveWorkflow> logger, TimeProvider clock, RuntimeOptions runtime,
        IConversationWorkQueue queue, GroupStickerReplies? stickerReplies = null, RichUiCapability? richUi = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _scopeFactory = scopeFactory;
        _observe = observe;
        _speaker = speaker;
        _structuredAi = structuredAi;
        _ai = ai;
        _contextBuilder = contextBuilder;
        _decisionModels = decisionModels;
        _imageResolver = imageResolver;
        _logger = logger;
        _clock = clock;
        _runtime = runtime;
        _stickerReplies = stickerReplies;
        _richUi = richUi;
        _queue = queue;
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(lifetime?.ApplicationStopping ?? default);
    }

    // 投递完成就释放会话队列；停机时仍能取消并排空所有影子请求和补记任务。
    private T TrackShadow<T>(T task) where T : Task
    {
        if (task.IsCompleted) return task;
        lock (_shadowTasks) _shadowTasks.Add(task);
        _ = task.ContinueWith(done =>
        {
            lock (_shadowTasks) _shadowTasks.Remove(done);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        Task[] pending;
        lock (_shadowTasks) pending = _shadowTasks.ToArray();
        await Task.WhenAll(pending);
        _shutdown.Dispose();
    }

    public async Task RunAsync(ProactiveWindow window, CancellationToken ct)
    {
        var config = await LoadConfigAsync(ct);
        using var scope = _scopeFactory.CreateScope();
        var group = await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
            .GetGroupConfigAsync(window.GroupId, ct);
        if (!config.Enabled || group is not { IsEnabled: true, AiProactiveEnabled: true } || group.PausedUntilUtc > _clock.GetUtcNow().UtcDateTime)
        {
            await WriteLogAsync(window, new LogNote(ProactiveOutcomes.SkippedDisabled), ct);
            return;
        }
        config = config.WithOverrides(group.ProactiveOverrides);
        var blocked = _observe.BlockReason(window.GroupId, config, _clock.GetUtcNow().UtcDateTime);
        if (blocked is not null)
        {
            await WriteLogAsync(window, new LogNote(blocked), ct);
            return;
        }
        blocked = await scope.ServiceProvider.GetRequiredService<IOutgoingReplyStore>()
            .CheckProactiveAsync(window.GroupId, config, ct);
        if (blocked is not null)
        {
            await WriteLogAsync(window, new LogNote(blocked), ct);
            return;
        }
        // 群友原话要不要留，跟着群里的「围观并记录全部消息」走；只 @ 的群不把观察窗口
        // 抄进决策留痕，否则等于绕过群级设置把没入库的聊天记录存了下来。
        var recordWindow = group?.TriggerMode == 2;
        var evaluation = new EvaluationState();
        try
        {
            using var operation = AiCallScope.Begin(ct, "proactive", new(GroupId: window.GroupId));
            operation.Stage = "judge";
            await SpeakIfAllowedAsync(window, config, recordWindow, evaluation, ct, operation.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            // 队列令牌仍在，说明是模型 120 秒期限到了；这不是发送取消。
            _logger.LogWarning(ex, "择机发言评估超时 group={GroupId}", window.GroupId);
            await WriteLogAsync(window, new LogNote(ProactiveOutcomes.FailedAiCall,
                Detail: "AI 调用超时", Decision: evaluation.Decision), ct, aiEvaluated: evaluation.AiEvaluated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "择机发言评估失败 group={GroupId}", window.GroupId);
            await WriteLogAsync(window, new LogNote(ProactiveOutcomes.FailedAiCall,
                Detail: ex.Message, Decision: evaluation.Decision), ct, aiEvaluated: evaluation.AiEvaluated);
        }
    }

    private async Task SpeakIfAllowedAsync(ProactiveWindow window, ProactiveChatConfig config,
        bool recordWindow, EvaluationState evaluation, CancellationToken ct, CancellationToken aiToken)
    {
        if (!await _structuredAi.IsAiConfiguredAsync(aiToken))
        {
            await WriteLogAsync(window, new LogNote(ProactiveOutcomes.SkippedAiUnavailable, Detail: "AI 未配置"), ct);
            return;
        }

        var last = window.Messages[^1];
        var nowUtc = _clock.GetUtcNow().UtcDateTime;

        // 只继承人设 / 模型 / 接口地址这类"这个 bot 是谁"的设置；
        // 「上下文条数」与「输出上限」改用择机自己的两个参数。
        // 此前这里直接吃 AI 面板的全局值，于是同一件事被两个面板的旋钮叠乘着控制。
        var context = await _contextBuilder.BuildGroupContextAsync(
            window.GroupId, last.Text, last.SenderName,
            ai => ai with
            {
                MaxContextMessages = config.HistoryMaxMessages,
                // 择机输出上限独立配置，但仍须给上下文留出输入空间；否则小窗口模型会得到 0 预算。
                MaxTokens = AiRequestBudget.ClampOutputTokens(config.EvalMaxTokens, ai.ContextWindowTokens)
            }, aiToken);

        // 窗口消息同时也躺在上下文历史里，渲染出来是同一行「[昵称]: 正文」。
        // 不剔除就会在同一份 prompt 里被喂两遍（背景一次、当前窗口一次），
        // 既白烧 token，又让模型把正在聊的话读成"更早的旧事"。
        var history = window.ExcludeFrom(context.Messages);

        switch (DecisionModelConfig.NormalizePath(config.DecisionPath))
        {
            case DecisionModelConfig.PathDecisionModel:
                await RunDecisionModelAsync(window, config, recordWindow, context, history, nowUtc, evaluation, ct, aiToken);
                return;
            case DecisionModelConfig.PathShadow:
                // 影子结果只用于留痕，不等待它来判定、改写或投递。
                evaluation.Decision = new DecisionTrace(ProactiveDecisionSources.Shadow, Provider: config.DecisionModel.Provider,
                    Threshold: config.DecisionThreshold, Pending: TrackShadow(EvaluateShadowAsync(window, config, history, nowUtc, ct)));
                await RunLlmJudgeAsync(window, config, recordWindow, evaluation, context, history, nowUtc, ct, aiToken);
                return;
            default:
                await RunLlmJudgeAsync(window, config, recordWindow, evaluation, context, history, nowUtc, ct, aiToken);
                return;
        }
    }

    private async Task RunDecisionModelAsync(ProactiveWindow window, ProactiveChatConfig config, bool recordWindow,
        BuildContextResult context, IReadOnlyList<(string Role, string Content)> history, DateTime nowUtc,
        EvaluationState evaluation, CancellationToken ct, CancellationToken aiToken)
    {
        var threshold = config.DecisionThreshold;
        if (AiCallScope.Current is { } scope) scope.Stage = "decision";
        evaluation.Decision = new DecisionTrace(ProactiveDecisionSources.DecisionModel,
            Provider: config.DecisionModel.Provider, Threshold: threshold);

        var request = await BuildDecisionRequestAsync(window, config, history, nowUtc, aiToken);
        DecisionModelOutcome decision;
        try
        {
            decision = await _decisionModels.DecideAsync(config.DecisionModel, request, aiToken);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            evaluation.AiEvaluated = true;
            throw;
        }

        evaluation.AiEvaluated = decision.RequestAttempted;
        var (baseTrace, verdict, failure) = ReadDecision(config, decision, ProactiveDecisionSources.DecisionModel,
            request.Images.Count);
        evaluation.Decision = baseTrace;
        if (failure is not null || verdict is null)
        {
            await HandleDecisionFailureAsync(window, config, recordWindow, context, history, nowUtc, baseTrace,
                failure!, evaluation, ct, aiToken);
            return;
        }

        if (baseTrace.Passed != true)
        {
            var data = new ProactiveVerdict { Reason = ProactiveDecisionQuestions.DescribeDecline(verdict, threshold) };
            await WriteLogAsync(window,
                new LogNote(ProactiveOutcomes.SkippedDecisionDeclined, data,
                    Detail: $"p={verdict.SpeakProbability.ToString("0.000", CultureInfo.InvariantCulture)} < {threshold.ToString("0.00", CultureInfo.InvariantCulture)}",
                    ImageCount: request.Images.Count, Decision: baseTrace, DiagnosticsKnown: true), ct, recordWindow, aiEvaluated: true);
            return;
        }

        await RunWriterAsync(window, config, recordWindow, context, history, nowUtc, baseTrace,
            ct, aiToken);
    }

    private async Task HandleDecisionFailureAsync(ProactiveWindow window, ProactiveChatConfig config, bool recordWindow,
        BuildContextResult context, IReadOnlyList<(string Role, string Content)> history, DateTime nowUtc,
        DecisionTrace trace, DecisionFailure failure, EvaluationState evaluation,
        CancellationToken ct, CancellationToken aiToken)
    {
        if (config.DecisionModel.OnFailure == DecisionModelConfig.FailureFallbackLlm)
        {
            evaluation.Decision = trace with
            {
                Source = ProactiveDecisionSources.LlmFallback,
                Passed = null,
                FallbackReason = failure.Describe()
            };
            await RunLlmJudgeAsync(window, config, recordWindow, evaluation, context, history, nowUtc, ct, aiToken);
            return;
        }

        var outcome = failure.Kind is DecisionFailureKind.NotConfigured or DecisionFailureKind.CircuitOpen
            ? ProactiveOutcomes.SkippedDecisionUnavailable
            : ProactiveOutcomes.FailedDecisionCall;
        await WriteLogAsync(window,
            new LogNote(outcome, Detail: $"{failure.Describe()}：{trace.FailureDetail}", Decision: trace,
                ImageCount: trace.Images ?? 0, DiagnosticsKnown: true),
            ct, captureWindow: recordWindow && evaluation.AiEvaluated, aiEvaluated: evaluation.AiEvaluated);
    }

    private static (DecisionTrace Trace, ProactiveDecisionVerdict? Verdict, DecisionFailure? Failure) ReadDecision(
        ProactiveChatConfig config, DecisionModelOutcome decision, string source, int imageCount = 0)
    {
        var response = decision.Response;
        var trace = new DecisionTrace(source, Provider: config.DecisionModel.Provider, Model: response?.Model,
            Threshold: config.DecisionThreshold, PromptTokens: response?.InputTokens ?? 0,
            CompletionTokens: response?.OutputTokens ?? 0, LatencyMs: response?.LatencyMs,
            Images: imageCount > 0 ? imageCount : null);
        string? error = null;
        if (decision.Success && response is not null
            && ProactiveDecisionParser.TryParse(response, out var verdict, out error) && verdict is not null)
        {
            return (trace with
            {
                Probability = verdict.SpeakProbability,
                ValueExpected = verdict.ValueExpected,
                Blocker = verdict.Blocker,
                ValueProbabilities = verdict.ValueProbabilities,
                BlockerProbabilities = verdict.BlockerProbabilities,
                Passed = ProactiveDecisionParser.ShouldSpeak(verdict, config.DecisionThreshold)
            }, verdict, null);
        }

        var failure = decision.Failure ?? new DecisionFailure(DecisionFailureKind.InvalidResponse, null,
            error ?? "决策模型响应无法解析");
        return (trace with { FailureKind = failure.Kind.ToString(), FailureDetail = failure.Reason }, null, failure);
    }

    private async Task<DecisionTrace> EvaluateShadowAsync(ProactiveWindow window, ProactiveChatConfig config,
        IReadOnlyList<(string Role, string Content)> history, DateTime nowUtc, CancellationToken ct)
    {
        // 跟随队列抢占和宿主停机，单次超时由 Provider 负责。不改共享 AI 作用域的阶段和预算。
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        try
        {
            var request = await BuildDecisionRequestAsync(window, config, history, nowUtc, lifetime.Token)
                with { IsShadow = true };
            var outcome = await _decisionModels.DecideAsync(config.DecisionModel, request, lifetime.Token);
            return ReadDecision(config, outcome, ProactiveDecisionSources.Shadow, request.Images.Count).Trace;
        }
        catch (Exception ex)
        {
            return new DecisionTrace(ProactiveDecisionSources.Shadow, Threshold: config.DecisionThreshold,
                FailureKind: ex is OperationCanceledException ? "Cancelled" : "ShadowError");
        }
    }

    private async Task CompleteShadowLogAsync(long id, Task<DecisionTrace> pending)
    {
        try
        {
            var decision = await pending;
            if (_shutdown.IsCancellationRequested) return;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var log = await db.ProactiveChatLogs.SingleOrDefaultAsync(l => l.Id == id, _shutdown.Token);
            if (log is null) return;
            ApplyDecision(log, decision);
            await db.SaveChangesAsync(_shutdown.Token);
            await scope.ServiceProvider.GetRequiredService<INotificationService>()
                .NotifyProactiveEvaluatedAsync(new { log.GroupId, log.Outcome, log.EvaluatedAt });
        }
        catch (OperationCanceledException) when (_shutdown.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning("影子留痕补记失败 id={Id} error={Error}", id, ex.GetType().Name);
        }
    }

    private async Task RunLlmJudgeAsync(ProactiveWindow window, ProactiveChatConfig config, bool recordWindow,
        EvaluationState evaluation, BuildContextResult context, IReadOnlyList<(string Role, string Content)> history,
        DateTime nowUtc, CancellationToken ct, CancellationToken aiToken)
    {
        if (AiCallScope.Current is { } operation) operation.Stage = "judge";
        var judgePrompt = BuildJudgePrompt(context, config.Liveliness);
        var startedAt = _clock.GetUtcNow().UtcDateTime;
        var prepared = await PrepareInputsAsync(window, config, context, history, judgePrompt, writerMode: false, nowUtc, aiToken);
        aiToken.ThrowIfCancellationRequested();
        evaluation.AiEvaluated = true;
        var outcome = await _structuredAi.GetStructuredOutcomeAsync<ProactiveVerdict>(
            prepared.SystemPrompt, prepared.UserPrompt, prepared.Images, prepared.JudgeConfig, aiToken);
        await CompleteLlmStageAsync(window, config, recordWindow, prepared, startedAt, nowUtc, outcome,
            data => data, ProactiveOutcomes.SkippedAiDeclined, null, evaluation.Decision, ct, aiToken);
    }

    private async Task RunWriterAsync(ProactiveWindow window, ProactiveChatConfig config, bool recordWindow,
        BuildContextResult context, IReadOnlyList<(string Role, string Content)> history, DateTime nowUtc,
        DecisionTrace decision, CancellationToken ct, CancellationToken aiToken)
    {
        if (AiCallScope.Current is { } operation) operation.Stage = "write";
        var writerPrompt = ProactivePrompts.DecisionWriterSystemPrompt
                           + "\n\n【你的身份与说话风格】\n" + BuildPersona(context);
        var startedAt = _clock.GetUtcNow().UtcDateTime;
        var prepared = await PrepareInputsAsync(window, config, context, history, writerPrompt, writerMode: true, nowUtc, aiToken);
        var outcome = await _structuredAi.GetStructuredOutcomeAsync<ProactiveDraft>(
            prepared.SystemPrompt, prepared.UserPrompt, prepared.Images, prepared.JudgeConfig, aiToken);
        await CompleteLlmStageAsync(window, config, recordWindow, prepared, startedAt, nowUtc, outcome,
            ToVerdict, ProactiveOutcomes.SkippedWriterDeclined, "写话阶段主动留空", decision, ct, aiToken);
    }

    private async Task CompleteLlmStageAsync<T>(
        ProactiveWindow window, ProactiveChatConfig config, bool recordWindow, PreparedInputs prepared,
        DateTime startedAt, DateTime nowUtc, StructuredOutcome<T> outcome, Func<T, ProactiveVerdict> map,
        string declineOutcome, string? declineDetail, DecisionTrace? decision, CancellationToken ct, CancellationToken aiToken)
        where T : class
    {
        if (outcome.Result is null)
        {
            var (outcomeCode, detail) = outcome.FailureKind switch
            {
                StructuredAiFailureKind.ApiError => (ProactiveOutcomes.FailedAiCall, Truncate(outcome.ErrorMessage, 160)),
                StructuredAiFailureKind.Truncated => (ProactiveOutcomes.SkippedAiTruncated,
                    $"finish_reason=length；tokens {outcome.PromptTokens}+{outcome.CompletionTokens}"),
                _ => (ProactiveOutcomes.SkippedAiUnparsable, Truncate(outcome.RawContent, 160))
            };
            await WriteLogAsync(window,
                new LogNote(outcomeCode, Detail: detail, Model: outcome.Model,
                    PromptTokens: outcome.PromptTokens, CompletionTokens: outcome.CompletionTokens,
                    MemoryCount: prepared.MemoryCount, MemoryPromptChars: prepared.MemoryChars,
                    ImageCount: prepared.Images.Count, DiagnosticsKnown: true, Decision: decision),
                ct, recordWindow, aiEvaluated: true);
            return;
        }

        var tookMs = (long)(_clock.GetUtcNow().UtcDateTime - startedAt).TotalMilliseconds;
        _logger.LogInformation("择机评估完成 group={GroupId} 用时={Ms}ms 消息={Count} 附图={Images}/{Total}",
            window.GroupId, tookMs, window.Messages.Count, prepared.Images.Count, window.ImageCount);

        var data = map(outcome.Result.Data);
        var line = ProactivePrompts.SanitizeLine(data.Line);
        var model = outcome.Result.Model;

        // 唯一决策口：有话就说，没话就不说。不再有 should_speak 一票否决
        // （它曾把模型已经写好的那句话连同 token 一起丢掉）。
        if (line is null)
        {
            await WriteLogAsync(window,
                new LogNote(declineOutcome, data, Detail: declineDetail, Model: model,
                    PromptTokens: outcome.PromptTokens, CompletionTokens: outcome.CompletionTokens,
                    MemoryCount: prepared.MemoryCount, MemoryPromptChars: prepared.MemoryChars,
                    ImageCount: prepared.Images.Count, DiagnosticsKnown: true, Decision: decision),
                ct, recordWindow, aiEvaluated: true);
            return;
        }

        // 第二阶段：只有判定明确给了检索词才走。闲聊、玩梗、情绪接话不会多打一次调用。
        // 触发条件集中在 ProactiveSpeech.ShouldSearch：少任何一条都直接发草稿，行为与联网上线前一致。
        var searchQuery = ProactivePrompts.SanitizeQuery(data.Query);
        var searchUsed = false;
        var speechPromptTokens = 0;
        var speechCompletionTokens = 0;
        string? searchDetail = null;

        if (ProactiveSpeech.ShouldSearch(config, prepared.Context.EffectiveConfig, line, searchQuery))
        {
            // 判定与改写共享同一条根期限。上游慢时剩余预算可能不够再撑一次完整调用，
            // 与其让改写撞死在期限上（连带把这次发言整个打成超时），不如直接发草稿——改写只是锦上添花。
            if (AiCallScope.Current is { } scope && scope.Remaining < TimeSpan.FromSeconds(_runtime.RewriteMinRemainingSeconds))
            {
                _logger.LogInformation(
                    "生成剩余预算 {Seconds}s 不足以联网改写，直接发草稿 group={GroupId}",
                    (int)scope.Remaining.TotalSeconds, window.GroupId);
            }
            else
            {
                if (AiCallScope.Current is { } operation) operation.Stage = "rewrite";
                searchUsed = true;
                var speech = await RewriteWithSearchAsync(
                    window, prepared.Context, data, line, searchQuery!, nowUtc, aiToken);
                speechPromptTokens = speech.PromptTokens;
                speechCompletionTokens = speech.CompletionTokens;

                if (speech.Declined)
                {
                    await WriteLogAsync(window,
                        new LogNote(ProactiveOutcomes.SkippedAfterSearch, data, Detail: "联网核实后模型选择不说",
                            Model: model, PromptTokens: outcome.PromptTokens, CompletionTokens: outcome.CompletionTokens,
                            MemoryCount: prepared.MemoryCount, MemoryPromptChars: prepared.MemoryChars,
                            SearchQuery: searchQuery, SearchUsed: searchUsed,
                            SpeechPromptTokens: speechPromptTokens, SpeechCompletionTokens: speechCompletionTokens,
                            ImageCount: prepared.Images.Count, DiagnosticsKnown: true, Decision: decision),
                        ct, recordWindow, aiEvaluated: true);
                    return;
                }

                if (speech.Line is not null)
                    line = speech.Line;
                else
                    searchDetail = $"联网改写失败，已发草稿：{Truncate(speech.Error, 160)}";
            }
        }

        var usage = new AiChatResponse
        {
            Model = model,
            PromptTokens = outcome.PromptTokens + speechPromptTokens,
            CompletionTokens = outcome.CompletionTokens + speechCompletionTokens
        };
        // 判定/改写成功后，投递不能再受模型 120 秒期限约束；给平台发送独立的 30 秒窗口。
        using var deliveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deliveryDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        var localId = data.StickerId is { ValueKind: JsonValueKind.Number } choice && choice.TryGetInt32(out var stickerId)
            ? (int?)stickerId : null;
        var onlineQuery = data.StickerQuery is { ValueKind: JsonValueKind.String } query ? query.GetString() : null;
        var sticker = searchUsed ? null : GroupStickerReplies.Select(prepared.StickerChoices, localId, onlineQuery);
        if (ProactiveObserveService.IsStale(window.LastMessageUtcAt, _clock.GetUtcNow().UtcDateTime, config))
        {
            await WriteLogAsync(window, new LogNote(ProactiveOutcomes.SkippedStale, data,
                Detail: "话题已过期", Model: model, PromptTokens: outcome.PromptTokens, CompletionTokens: outcome.CompletionTokens,
                Decision: decision), ct, recordWindow, aiEvaluated: true);
            return;
        }
        _queue.BeginProactiveDelivery(window.GroupId, ct);
        var result = await _speaker.SpeakAsync(window, line, config, deliveryDeadline.Token, usage, sticker);
        if (result.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive)
            _observe.MarkSent(window.GroupId, _clock.GetUtcNow().UtcDateTime);
        var logDetail = string.IsNullOrWhiteSpace(searchDetail)
            ? result.Detail
            : string.IsNullOrWhiteSpace(result.Detail)
                ? searchDetail
                : $"{searchDetail}；{result.Detail}";
        await WriteLogAsync(window,
            new LogNote(result.Outcome, data, line, logDetail, result.MessageId, model,
                outcome.PromptTokens, outcome.CompletionTokens,
                prepared.MemoryCount, prepared.MemoryChars, searchQuery, searchUsed,
                speechPromptTokens, speechCompletionTokens, prepared.Images.Count, true, decision),
            ct, recordWindow, aiEvaluated: true);

        if (result.Outcome is not (ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive))
        {
            _logger.LogWarning("择机发言未送达 group={GroupId} outcome={Outcome} detail={Detail}",
                window.GroupId, result.Outcome, result.Detail);
            return;
        }

        await NotifySentAsync(window.GroupId, line, usage);
        _logger.LogInformation("择机发言已发出 group={GroupId} channel={Outcome} line={Line}",
            window.GroupId, result.Outcome, LogPrivacy.Content(line));
    }

    private async Task<PreparedInputs> PrepareInputsAsync(ProactiveWindow window, ProactiveChatConfig config,
        BuildContextResult context, IReadOnlyList<(string Role, string Content)> history, string systemPrompt,
        bool writerMode, DateTime nowUtc, CancellationToken aiToken)
    {
        // 窗口里的图片直接交给判定/写话这一调用来读，不另起一次"先描述图片再判断"的调用。
        // 先筛再拼提示词：动图和失效链不附，"附了几张"才不会跟实际发出的对不上。
        var images = await _ai.AttachableImagesAsync(window.CollectImages(config.MaxAttachedImages), aiToken);

        // 群记忆：全局开关关了连库都不查；群级覆盖 false 表示这个群单独停用注入（摘要仍保留）
        var memory = await LoadGroupMemoryAsync(window.GroupId, config, aiToken);
        // 记的就是真正喂进去的那段：与 BuildUserPrompt 共用同一个字符串，留痕不会和实际对不上
        var memoryText = memory?.Summary?.Trim();
        var memoryCount = string.IsNullOrWhiteSpace(memoryText) ? 0 : 1;
        var memoryChars = memoryCount == 0 ? 0 : memoryText!.Length;
        var automatic = AutomaticMemoryRecall.Empty;
        using var memoryScope = _scopeFactory.CreateScope();
        var memoryGroup = await memoryScope.ServiceProvider.GetRequiredService<IConfigRepository>().GetGroupConfigAsync(window.GroupId, aiToken);
        if (config.MemoryInjectionEnabled && memoryGroup?.MemoryInjectionEnabled != false)
            automatic = await memoryScope.ServiceProvider.GetRequiredService<IAutomaticMemoryRecall>().RecallAsync(window.GroupId,
                string.Join("\n", window.Messages.TakeLast(3).Select(m => m.Text)), window.LastMessageUtcAt, ct: aiToken);

        // 判定/写话是内部决策与草稿，不该继承全局联网开关：联网只服务于最终话术改写。
        var stageConfig = context.EffectiveConfig with { WebSearchEnabled = false };
        var userPrompt = writerMode
            ? ProactivePrompts.BuildWriterUserPrompt(window, history, images.Count, memoryText, nowUtc, automatic.Text)
            : ProactivePrompts.BuildUserPrompt(window, history, images.Count, memoryText, nowUtc, automatic.Text);
        if (automatic.Count > 0 && systemPrompt.Length + userPrompt.Length + images.Count * AiRequestBudget.ImageTokens + 136
            > AiRequestBudget.InputBudget(stageConfig.MaxTokens, stageConfig.ContextWindowTokens, stageConfig.MaxInputTokens))
        {
            automatic = AutomaticMemoryRecall.Empty;
            userPrompt = writerMode
                ? ProactivePrompts.BuildWriterUserPrompt(window, history, images.Count, memoryText, nowUtc)
                : ProactivePrompts.BuildUserPrompt(window, history, images.Count, memoryText, nowUtc);
        }
        memoryCount += automatic.Count;
        memoryChars += automatic.Text.Length;

        var stickerChoices = StickerChoices.Empty;
        if (_stickerReplies is not null && _richUi?.UseMarkdown(window.GroupId) == true)
        {
            stickerChoices = await _stickerReplies.ChoicesAsync(window.GroupId, proactive: true, context.EffectiveConfig, aiToken);
            var suffix = GroupStickerReplies.Prompt(stickerChoices, proactive: true);
            var inputSize = systemPrompt.Length + userPrompt.Length + images.Count * AiRequestBudget.ImageTokens + 144;
            if (inputSize + suffix.Length <= AiRequestBudget.InputBudget(
                stageConfig.MaxTokens, stageConfig.ContextWindowTokens, stageConfig.MaxInputTokens))
                systemPrompt += suffix;
            else
                stickerChoices = StickerChoices.Empty;
        }

        return new PreparedInputs(context, images, systemPrompt, userPrompt, stageConfig,
            memoryCount, memoryChars, stickerChoices);
    }

    private static ProactiveVerdict ToVerdict(ProactiveDraft draft) => new()
    {
        Line = draft.Line,
        StickerId = draft.StickerId,
        StickerQuery = draft.StickerQuery,
        Topic = draft.Topic,
        Query = draft.Query,
        ImageNote = draft.ImageNote,
        Reason = draft.Reason
    };

    private async Task<DecisionRequest> BuildDecisionRequestAsync(ProactiveWindow window, ProactiveChatConfig config,
        IReadOnlyList<(string Role, string Content)> history, DateTime nowUtc, CancellationToken ct)
    {
        var kept = await ResolveDecisionImagesAsync(window, config, ct);
        if (kept.Count == 0)
            return new DecisionRequest(ProactiveDecisionStateBuilder.Build(window, history, nowUtc),
                ProactiveDecisionQuestions.Build(config.Liveliness));

        var state = ProactiveDecisionStateBuilder.Build(window, history, nowUtc, BuildDecisionImageMap(kept));
        // 文本窗口预算可能裁掉较早的消息；只为仍留在状态里的消息保留图片编号。
        var referenced = state.Window
            .Where(m => m.ImageIndexes is { Count: > 0 })
            .SelectMany(m => m.ImageIndexes!)
            .Distinct().OrderBy(i => i).ToList();
        if (referenced.Count == 0)
            return new DecisionRequest(ProactiveDecisionStateBuilder.Build(window, history, nowUtc),
                ProactiveDecisionQuestions.Build(config.Liveliness));
        if (referenced.Count != kept.Count)
        {
            kept = referenced.Select(index => kept[index - 1]).ToList();
            state = ProactiveDecisionStateBuilder.Build(window, history, nowUtc, BuildDecisionImageMap(kept));
        }

        var images = kept.Select(item => new DecisionImage(item.Image.MimeType, item.Image.Data)).ToList();
        return new DecisionRequest(state, ProactiveDecisionQuestions.Build(config.Liveliness, withImages: true))
        {
            Images = images
        };
    }

    private async Task<List<(string Url, AiResolvedImage Image)>> ResolveDecisionImagesAsync(
        ProactiveWindow window, ProactiveChatConfig config, CancellationToken ct)
    {
        if (!config.DecisionModel.IncludeImages || config.MaxAttachedImages <= 0
            || !_decisionModels.CanAttempt(config.DecisionModel))
            return [];
        var limit = Math.Min(config.MaxAttachedImages, DecisionRequest.MaxImages);
        var urls = window.CollectImages(limit).Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count == 0) return [];
        var resolved = await Task.WhenAll(urls.Select(url => _imageResolver.ResolveAsync(url, ct)));
        var keep = new List<(string Url, AiResolvedImage Image)>(urls.Count);
        long total = 0;
        for (var i = 0; i < urls.Count; i++)
        {
            var image = resolved[i];
            if (image is null || !AiImageResolver.SupportedImageMime(image.MimeType)) continue;
            if (total + image.Data.Length > AiImageResolver.MaxRequestImageBytes)
            {
                _logger.LogInformation("决策模型图片未附带（整请求图片总预算超限）bytes={Bytes} total={Total}",
                    image.Data.Length, total);
                continue;
            }
            total += image.Data.Length;
            keep.Add((urls[i], image));
        }
        return keep;
    }

    private static Dictionary<string, int> BuildDecisionImageMap(IReadOnlyList<(string Url, AiResolvedImage Image)> images)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < images.Count; i++) map[images[i].Url] = i + 1;
        return map;
    }

    /// <summary>判定提示词 = 择机规则 + 发言倾向 + 当前人设，保证真要开口时和 @ 回复是同一个人。</summary>
    private static string BuildJudgePrompt(BuildContextResult context, int liveliness)
        => ProactivePrompts.SystemPrompt
           + "\n\n【本群的发言倾向】\n" + ProactivePrompts.Tendency(liveliness)
           + "\n\n【你的身份与说话风格】\n" + BuildPersona(context);

    private static string BuildPersona(BuildContextResult context)
        => string.IsNullOrWhiteSpace(context.CharacterPrompt)
            ? context.EffectiveConfig.BuildEffectiveSystemPrompt()
            : context.CharacterPrompt;

    /// <summary>
    /// 第二阶段的联网改写。失败/超时不吞掉这次发言：调用方会退回第一阶段草稿。
    /// 只有模型明确返回空行（核实后决定不说）才算“放弃”，记为 skipped_after_search。
    /// 请求不带图、不带背景历史：画面信息已经在第一阶段的 image_note 里压缩好了。
    /// </summary>
    private async Task<SpeechRewrite> RewriteWithSearchAsync(
        ProactiveWindow window, BuildContextResult context, ProactiveVerdict data,
        string draft, string query, DateTime utcNow, CancellationToken ct)
    {
        var systemPrompt = ProactivePrompts.SpeechSystemPrompt
            + "\n\n【你的身份与说话风格】\n" + BuildPersona(context);
        var userPrompt = ProactivePrompts.BuildSpeechPrompt(
            window, draft, query, ProactivePrompts.SanitizeNote(data.ImageNote), data.Topic, utcNow);
        var startedAt = _clock.GetUtcNow().UtcDateTime;

        try
        {
            // 带检索词调用：外搜路线直接用 query 预检索注入；没有外搜时回落内建通道
            //（上游若确定性拒绝搜索，AiChatService 会自动退回不检索重发，不会把改写打没）。
            var response = await _ai.ChatWithSearchQueryAsync(
                systemPrompt,
                new List<(string Role, string Content)> { ("user", userPrompt) },
                context.EffectiveConfig, query, ct);

            var line = ProactivePrompts.SanitizeLine(response.Content);
            var tookMs = (long)(_clock.GetUtcNow().UtcDateTime - startedAt).TotalMilliseconds;
            _logger.LogInformation(
                "择机联网改写完成 group={GroupId} 用时={Ms}ms query={Query} declined={Declined}",
                window.GroupId, tookMs, LogPrivacy.Content(query), line is null);

            return new SpeechRewrite(line, line is null, null,
                response.PromptTokens, response.CompletionTokens);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "择机联网改写失败，退回草稿 group={GroupId}", window.GroupId);
            return new SpeechRewrite(null, false, ex.Message, 0, 0);
        }
    }

    private async Task<ProactiveChatConfig> LoadConfigAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        return await repo.GetProactiveConfigAsync(ct);
    }

    /// <summary>
    /// 取本群的记忆摘要。开关不允许注入时返回 null —— 与"这个群没写摘要"走同一条路，
    /// 调用方不必分叉，提示词那边本来也只认非空文本。
    /// </summary>
    private async Task<GroupMemory?> LoadGroupMemoryAsync(
        string groupId, ProactiveChatConfig config, CancellationToken ct)
    {
        if (!config.MemoryInjectionEnabled) return null;

        using var scope = _scopeFactory.CreateScope();
        var groupConfig = await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
            .GetGroupConfigAsync(groupId, ct);
        if (groupConfig?.MemoryInjectionEnabled == false) return null;

        return await scope.ServiceProvider.GetRequiredService<IGroupMemoryRepository>().GetAsync(groupId, ct);
    }

    private sealed record PreparedInputs(
        BuildContextResult Context,
        IReadOnlyList<string> Images,
        string SystemPrompt,
        string UserPrompt,
        AiConfig JudgeConfig,
        int MemoryCount,
        int MemoryChars,
        StickerChoices StickerChoices);

    private sealed class EvaluationState
    {
        public bool AiEvaluated { get; set; }
        public DecisionTrace? Decision { get; set; }
    }

    private sealed record DecisionTrace(
        string Source,
        string? Provider = null,
        string? Model = null,
        double? Probability = null,
        double? Threshold = null,
        int PromptTokens = 0,
        int CompletionTokens = 0,
        double? ValueExpected = null,
        string? Blocker = null,
        IReadOnlyDictionary<string, double>? ValueProbabilities = null,
        IReadOnlyDictionary<string, double>? BlockerProbabilities = null,
        bool? Passed = null,
        string? FailureKind = null,
        string? FailureDetail = null,
        string? FallbackReason = null,
        long? LatencyMs = null,
        int? Images = null,
        Task<DecisionTrace>? Pending = null);

    private readonly record struct LogNote(
        string Outcome,
        ProactiveVerdict? Data = null,
        string? Line = null,
        string? Detail = null,
        string? SentMessageId = null,
        string? Model = null,
        int PromptTokens = 0,
        int CompletionTokens = 0,
        int MemoryCount = 0,
        int MemoryPromptChars = 0,
        string? SearchQuery = null,
        bool SearchUsed = false,
        int SpeechPromptTokens = 0,
        int SpeechCompletionTokens = 0,
        int ImageCount = 0,
        bool DiagnosticsKnown = false,
        DecisionTrace? Decision = null);

    /// <summary>第二阶段结果。Line 与 Declined 互斥；两者都空表示调用失败，调用方退回草稿。</summary>
    private readonly record struct SpeechRewrite(
        string? Line, bool Declined, string? Error, int PromptTokens, int CompletionTokens);

    private async Task WriteLogAsync(ProactiveWindow window, LogNote note, CancellationToken ct,
        bool captureWindow = false, bool aiEvaluated = false)
    {
        RuntimeActivity.Current?.Outcome(note.Outcome);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var decision = note.Decision;
            if (decision?.Pending is { IsCompletedSuccessfully: true } ready) decision = ready.Result;
            var log = new ProactiveChatLogEntity
            {
                GroupId = window.GroupId,
                EvaluatedAt = _clock.GetUtcNow().UtcDateTime,
                MessageCount = window.Messages.Count,
                AiEvaluated = aiEvaluated,
                // 只有走到模型评估（或明确的门禁结果）才知道诊断值；异常兜底没有 images/记忆
                // 的实际值，写 0 会被详情当成“确实没带”，所以保持旧格式让读取端显示未知。
                DetailVersion = note.DiagnosticsKnown || (!aiEvaluated && ProactiveOutcomes.IsBeforeAi(note.Outcome))
                    ? ProactiveChatLogEntity.PrivacyGatedWindowVersion
                    : 0,
                // 观察窗口可能包含群里没入库的原话，只在群允许记录全部消息、
                // 且这次真的进入模型评估时保存；冷却/日限/关闭等门禁结果不落快照。
                WindowSnapshotJson = captureWindow ? ProactiveLogSnapshot.Capture(window) : null,
                ImageCount = note.ImageCount,
                MemoryCount = note.MemoryCount,
                MemoryPromptChars = note.MemoryPromptChars,
                Outcome = note.Outcome,
                // 留痕里的 ShouldSpeak 由“最终有没有话发出去”推导。不能回退到草稿：
                // 联网改写后放弃的那次，第一阶段虽然写了 line，也不算“本来要说话”。
                ShouldSpeak = !string.IsNullOrWhiteSpace(note.Line),
                Topic = Truncate(note.Data?.Topic),
                Line = Truncate(note.Line),
                Reason = Truncate(note.Data?.Reason),
                Detail = Truncate(note.Detail),
                SentMessageId = note.SentMessageId,
                Model = note.Model,
                PromptTokens = note.PromptTokens,
                CompletionTokens = note.CompletionTokens,
                SearchQuery = Truncate(note.SearchQuery, ProactivePrompts.MaxQueryChars),
                SearchUsed = note.SearchUsed,
                SpeechPromptTokens = note.SpeechPromptTokens,
                SpeechCompletionTokens = note.SpeechCompletionTokens,
            };
            ApplyDecision(log, decision);
            db.ProactiveChatLogs.Add(log);
            await db.SaveChangesAsync(ct);
            if (decision?.Pending is { } pending)
                _ = TrackShadow(CompleteShadowLogAsync(log.Id, pending));

            // 每条留痕（说与不说都算）都推给面板：择机页的今日统计与决策留痕
            // 靠这个事件自动更新，否则管理员看到的一直是进页时的旧数字。
            var evalNotifier = scope.ServiceProvider.GetRequiredService<INotificationService>();
            await evalNotifier.NotifyProactiveEvaluatedAsync(new
            {
                GroupId = window.GroupId,
                Outcome = note.Outcome,
                EvaluatedAt = _clock.GetUtcNow().UtcDateTime
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "择机发言留痕写入失败 group={GroupId}", window.GroupId);
        }
    }

    private static void ApplyDecision(ProactiveChatLogEntity log, DecisionTrace? decision)
    {
        log.DecisionSource = decision?.Source ?? ProactiveDecisionSources.LlmJudge;
        log.DecisionModel = decision?.Model;
        log.DecisionProbability = decision?.Probability;
        log.DecisionThreshold = decision?.Threshold;
        log.DecisionPromptTokens = decision?.PromptTokens ?? 0;
        log.DecisionCompletionTokens = decision?.CompletionTokens ?? 0;
        log.DecisionJson = SerializeDecision(decision);
    }

    private static string? SerializeDecision(DecisionTrace? trace)
    {
        if (trace is null) return null;
        return JsonSerializer.Serialize(new
        {
            trace.Source,
            QuestionSetVersion = ProactiveDecisionQuestions.Version,
            trace.Provider,
            trace.Model,
            trace.Probability,
            trace.Threshold,
            trace.ValueExpected,
            trace.Blocker,
            trace.ValueProbabilities,
            trace.BlockerProbabilities,
            trace.Passed,
            trace.FailureKind,
            trace.FailureDetail,
            trace.FallbackReason,
            trace.LatencyMs,
            trace.Images
        }, DecisionJsonOptions);
    }

    private async Task NotifySentAsync(string groupId, string line, AiChatResponse usage)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var notifier = scope.ServiceProvider.GetRequiredService<INotificationService>();
            await notifier.NotifyAiResponseCompletedAsync(new
            {
                GroupId = groupId, Model = usage.Model,
                TotalTokens = usage.TotalTokens, Content = line
            });
        }
        catch (Exception ex) { _logger.LogWarning(ex, "择机发言通知失败 group={GroupId}", groupId); }
    }

    private static string? Truncate(string? text, int max = 500)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= max ? text : text[..max];
    }
}
