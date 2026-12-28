using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Services.DecisionModels;

/// <summary>
/// 负责 Provider 路由、单次超时与失败归类。同一连接的正式和影子请求独立熔断（连续 3 次失败歇 5 分钟）。
/// 不缓存、不自动重试：每次窗口内容都不同，失败由调用方按配置选择退回 LLM 或跳过。
/// </summary>
public sealed class DecisionModelService
{
    public const int BreakerThreshold = 3;
    public static readonly TimeSpan BreakerCooldown = TimeSpan.FromMinutes(5);

    private sealed class BreakerState
    {
        public int ConsecutiveFailures;
        public DateTimeOffset OpenedAt;
        public bool Tripped;
    }

    private readonly IReadOnlyDictionary<string, IDecisionModelProvider> _providers;
    private readonly TimeProvider _clock;
    private readonly ILogger<DecisionModelService> _logger;
    private readonly Dictionary<(string Connection, bool Shadow), BreakerState> _breaker = new();
    private readonly object _sync = new();

    public DecisionModelService(
        IEnumerable<IDecisionModelProvider> providers, TimeProvider clock, ILogger<DecisionModelService> logger)
    {
        _providers = providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
        _clock = clock;
        _logger = logger;
    }

    public IDecisionModelProvider? ResolveProvider(string? providerId) =>
        providerId is not null && _providers.TryGetValue(providerId, out var provider) ? provider : null;

    /// <summary>连接是否完整且未被熔断：调用方可在抓取图片等重操作前先判断。</summary>
    public bool CanAttempt(DecisionModelConfig config, bool isShadow = false)
    {
        var normalized = (config ?? new DecisionModelConfig()).Normalized();
        return normalized.IsConfigured
               && ResolveProvider(normalized.Provider) is not null
               && !IsBreakerOpen((ConnectionKey(normalized), isShadow));
    }

    /// <summary>实际调用一次决策模型；异常统一转换为失败结果，调用方取消原样抛出。</summary>
    public async Task<DecisionModelOutcome> DecideAsync(
        DecisionModelConfig config, DecisionRequest request, CancellationToken ct = default)
    {
        var normalized = (config ?? new DecisionModelConfig()).Normalized();
        if (!normalized.IsConfigured)
            return new(null, new DecisionFailure(DecisionFailureKind.NotConfigured, null, "决策模型配置不完整"));
        var provider = ResolveProvider(normalized.Provider);
        if (provider is null)
            return new(null, new DecisionFailure(DecisionFailureKind.NotConfigured, null, $"未知的决策模型 provider：{normalized.Provider}"));

        var key = (ConnectionKey(normalized), request.IsShadow);
        if (!request.IsProbe && IsBreakerOpen(key))
            return new(null, new DecisionFailure(DecisionFailureKind.CircuitOpen, null, "决策模型连续失败，熔断中"));

        try
        {
            var response = await provider.DecideAsync(normalized, request, ct);
            if (!request.IsProbe) RecordSuccess(key);
            _logger.LogDebug(
                "决策模型完成 provider={Provider} model={Model} tokens={Input}+{Output} elapsedMs={Elapsed}",
                normalized.Provider, response.Model, response.InputTokens, response.OutputTokens, response.LatencyMs);
            return new(response, null, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (DecisionModelRequestException ex)
        {
            if (!request.IsProbe) RecordFailure(key);
            _logger.LogWarning(
                "决策模型调用失败 provider={Provider} model={Model} kind={Kind} status={Status}",
                normalized.Provider, normalized.Model, ex.Kind, ex.HttpStatus);
            return new(ex.PartialResponse, new DecisionFailure(ex.Kind, ex.HttpStatus, ex.Message), true);
        }
        catch (Exception ex)
        {
            if (!request.IsProbe) RecordFailure(key);
            _logger.LogWarning("决策模型调用异常 provider={Provider} model={Model} error={Error}",
                normalized.Provider, normalized.Model, ex.GetType().Name);
            return new(null, new DecisionFailure(DecisionFailureKind.Network, null, "决策模型调用异常"), true);
        }
    }

    /// <summary>面板「测试决策模型」入口：绕过熔断且不改变熔断状态，便于运维确认当前配置是否恢复。</summary>
    public Task<DecisionModelOutcome> ProbeAsync(
        DecisionModelConfig config, DecisionRequest request, CancellationToken ct = default) =>
        DecideAsync(config, request with { IsProbe = true }, ct);

    private static string ConnectionKey(DecisionModelConfig config)
    {
        var raw = $"{config.Provider}\n{config.Endpoint}\n{config.ApiKey}\n{config.Model}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private bool IsBreakerOpen((string Connection, bool Shadow) key)
    {
        lock (_sync)
        {
            if (!_breaker.TryGetValue(key, out var state) || !state.Tripped) return false;
            if (_clock.GetUtcNow() - state.OpenedAt >= BreakerCooldown)
            {
                state.Tripped = false;
                state.ConsecutiveFailures = 0;
                return false;
            }
            return true;
        }
    }

    private void RecordSuccess((string Connection, bool Shadow) key)
    {
        lock (_sync)
        {
            _breaker.Remove(key);
        }
    }

    private void RecordFailure((string Connection, bool Shadow) key)
    {
        lock (_sync)
        {
            if (!_breaker.TryGetValue(key, out var state))
            {
                state = new BreakerState();
                _breaker[key] = state;
            }
            state.ConsecutiveFailures++;
            if (state.ConsecutiveFailures >= BreakerThreshold)
            {
                state.Tripped = true;
                state.OpenedAt = _clock.GetUtcNow();
            }
        }
    }
}
