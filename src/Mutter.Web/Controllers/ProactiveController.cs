using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Mutter.Core.Interfaces;
using Mutter.Core.Models.Config;
using Mutter.Core.Proactive;
using Mutter.Core.Services;
using Mutter.Core.Services.DecisionModels;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Repositories;
using Mutter.Web.Models;

namespace Mutter.Web.Controllers;

/// <summary>
/// 择机主动发言的统一管理入口：全局开关与参数、决策留痕、实时用量。
/// 所有写入都走 <see cref="IConfigRepository"/>，由模型把数值钳制在官方频控上限内。
/// </summary>
[ApiController]
[Route("api/proactive")]
public class ProactiveController : ControllerBase
{
    private static readonly string[] SentOutcomes = { ProactiveOutcomes.SentPassive, ProactiveOutcomes.SentActive };

    // 320x320 纯色 PNG（边长与像素数满足常见决策模型的图片下限）：
    // 开启图片输入时，让「测试决策模型」也实际经过一次图片上传链路。
    private static readonly byte[] ProbeImagePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAUAAAAFACAIAAABC8jL9AAABQElEQVR42u3BAQEAAACCIP+vbkhAAQAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAG8GsXwAAUHw8zUAAAAASUVORK5C" +
        "YII=");

    private readonly AppDbContext _db;
    private readonly IConfigRepository _configRepo;
    private readonly IActiveMessageService _activeMessage;
    private readonly ProactiveObserveService _observe;
    private readonly IQqGatewayConnection _gateway;
    private readonly IGroupMemoryRepository _memoryRepo;

    public ProactiveController(
        AppDbContext db,
        IConfigRepository configRepo,
        IActiveMessageService activeMessage,
        ProactiveObserveService observe,
        IQqGatewayConnection gateway,
        IGroupMemoryRepository memoryRepo)
    {
        _db = db;
        _configRepo = configRepo;
        _activeMessage = activeMessage;
        _observe = observe;
        _gateway = gateway;
        _memoryRepo = memoryRepo;
    }

    private static string? NormalizeGroupId(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>没存过摘要时的空壳：面板拿到它照样能渲染，不必处理 404。</summary>
    private static Mutter.Core.Models.GroupMemory EmptyMemory(string groupId) => new()
    {
        GroupId = groupId, Summary = string.Empty, UpdatedAt = DateTime.MinValue, Version = 0
    };

    public sealed class GroupMemoryDto
    {
        public string? Summary { get; set; }
    }

    [HttpGet("groups/{groupId}/memory")]
    public async Task<IActionResult> GetGroupMemory(string groupId, CancellationToken ct)
    {
        var id = NormalizeGroupId(groupId);
        if (id is null) return BadRequest(new { error = "缺少群 ID" });
        var memory = await _memoryRepo.GetAsync(id, ct) ?? EmptyMemory(id);
        var learning = await _db.GroupMemoryLearningStates.AsNoTracking().AnyAsync(s => s.GroupId == id && s.Enabled, ct);
        var chat = await _db.AiConfigs.AsNoTracking().Select(c => (bool?)c.GroupMemoryInjectionEnabled).FirstOrDefaultAsync(ct) ?? true;
        var proactive = await _configRepo.GetProactiveConfigAsync(ct);
        var group = await _configRepo.GetGroupConfigAsync(id, ct);
        return Ok(new
        {
            memory.GroupId, memory.Summary, memory.UpdatedAt, memory.Version,
            Usage = new
            {
                Learning = learning, Chat = chat, ProactiveEnabled = proactive.Enabled,
                Proactive = proactive.WithOverrides(group?.ProactiveOverrides).MemoryInjectionEnabled,
                ProactiveOverridden = group?.ProactiveOverrides?.MemoryInjectionEnabled.HasValue == true
            }
        });
    }

    [HttpPut("groups/{groupId}/memory")]
    public async Task<IActionResult> PutGroupMemory(string groupId, [FromBody] GroupMemoryDto dto, CancellationToken ct)
    {
        var id = NormalizeGroupId(groupId);
        if (id is null) return BadRequest(new { error = "缺少群 ID" });

        // 空摘要等于清空：面板把内容删干净就该回到"这群没有记忆"，
        // 而不是留一行 Summary 为空、但 UpdatedAt/Version 看着像模像样的空记忆。
        if (string.IsNullOrWhiteSpace(dto.Summary))
        {
            await _memoryRepo.DeleteAsync(id, ct);
            return Ok(EmptyMemory(id));
        }

        var memory = await _memoryRepo.SaveAsync(id, dto.Summary, ct);
        return Ok(memory);
    }

    [HttpDelete("groups/{groupId}/memory")]
    public async Task<IActionResult> DeleteGroupMemory(string groupId, CancellationToken ct)
    {
        var id = NormalizeGroupId(groupId);
        if (id is null) return BadRequest(new { error = "缺少群 ID" });
        await _memoryRepo.DeleteAsync(id, ct);
        return Ok(new { message = "群记忆已清空", GroupId = id });
    }

    public class ProactiveConfigDto
    {
        public bool Enabled { get; set; }
        public int WindowSeconds { get; set; } = 60;
        public int WindowMaxMessages { get; set; } = 12;
        public int CooldownMinutes { get; set; } = 45;
        public int MaxPerGroupPerDay { get; set; } = 3;
        public int MaxGlobalPerDay { get; set; } = 12;
        public int QuietStartHour { get; set; } = 23;
        public int QuietEndHour { get; set; } = 8;
        public int Liveliness { get; set; } = 1;
        public int MaxAttachedImages { get; set; } = ProactiveChatConfig.DefaultMaxAttachedImages;
        public int HistoryMaxMessages { get; set; } = ProactiveChatConfig.DefaultHistoryMaxMessages;
        public int EvalMaxTokens { get; set; } = ProactiveChatConfig.DefaultEvalMaxTokens;
        /// <summary>择机发言是否允许在改写阶段联网核实（仍需 AI 设置里的全局联网开关）。</summary>
        public bool WebSearchEnabled { get; set; }
        public bool AllowActiveChannel { get; set; } = true;
        public int ActivePerGroupPerMinute { get; set; } = 3;
        public int ActivePerGroupPerDay { get; set; } = 20;
        public int ActivePerAccountPerMinute { get; set; } = 20;
        /// <summary>原样回传 GET 中的时间戳，包括尚未保存时的最小时间值。</summary>
        public DateTime? UpdatedAt { get; set; }

        /// <summary>官方频控上限，供面板把输入框的 max 对齐。</summary>
        public int CeilingGroupPerMinute { get; set; } = ProactiveChatConfig.CeilingGroupPerMinute;
        public int CeilingGroupPerDay { get; set; } = ProactiveChatConfig.CeilingGroupPerDay;
        public int CeilingAccountPerMinute { get; set; } = ProactiveChatConfig.CeilingAccountPerMinute;

        /// <summary>附图张数上限，供面板对齐输入框。</summary>
        public int CeilingAttachedImages { get; set; } = ProactiveChatConfig.CeilingAttachedImages;

        /// <summary>是否把群记忆注入择机判定（群级可覆盖）。</summary>
        public bool MemoryInjectionEnabled { get; set; } = true;

        /// <summary>全局默认决策通路；省略（null）时保持已保存值，兼容旧前端全量保存。</summary>
        public string? DecisionPath { get; set; }

        /// <summary>全局默认决策阈值；省略（null）时保持已保存值。</summary>
        public double? DecisionThreshold { get; set; }
    }

    /// <summary>当前配置（含官方上限，供表单约束）。</summary>
    [HttpGet("config")]
    public async Task<ActionResult<ProactiveConfigDto>> GetConfig(CancellationToken ct)
    {
        var config = await _configRepo.GetProactiveConfigAsync(ct);
        return Ok(ToDto(config));
    }

    /// <summary>保存配置。返回值是钳制后的实际生效值，面板据此回填。</summary>
    [HttpPut("config")]
    public async Task<ActionResult<ProactiveConfigDto>> UpdateConfig([FromBody] ProactiveConfigDto dto, CancellationToken ct)
    {
        if (dto.DecisionPath is not null && !DecisionModelConfig.IsValidPath(dto.DecisionPath))
            return BadRequest(new { error = "未知的发言决策通路" });
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var current = await _configRepo.GetProactiveConfigAsync(ct);
        if (dto.UpdatedAt != current.UpdatedAt)
            return Conflict(new { error = "全局择机参数已更新，请重新读取后再保存" });
        var config = new ProactiveChatConfig
        {
            Enabled = dto.Enabled,
            WindowSeconds = dto.WindowSeconds,
            WindowMaxMessages = dto.WindowMaxMessages,
            CooldownMinutes = dto.CooldownMinutes,
            MaxPerGroupPerDay = dto.MaxPerGroupPerDay,
            MaxGlobalPerDay = dto.MaxGlobalPerDay,
            QuietStartHour = dto.QuietStartHour,
            QuietEndHour = dto.QuietEndHour,
            Liveliness = dto.Liveliness,
            MaxAttachedImages = dto.MaxAttachedImages,
            HistoryMaxMessages = dto.HistoryMaxMessages,
            EvalMaxTokens = dto.EvalMaxTokens,
            WebSearchEnabled = dto.WebSearchEnabled,
            AllowActiveChannel = dto.AllowActiveChannel,
            ActivePerGroupPerMinute = dto.ActivePerGroupPerMinute,
            ActivePerGroupPerDay = dto.ActivePerGroupPerDay,
            ActivePerAccountPerMinute = dto.ActivePerAccountPerMinute,
            MemoryInjectionEnabled = dto.MemoryInjectionEnabled,
            DecisionPath = dto.DecisionPath is null ? current.DecisionPath : DecisionModelConfig.NormalizePath(dto.DecisionPath),
            DecisionThreshold = dto.DecisionThreshold is null ? current.DecisionThreshold : DecisionModelConfig.NormalizeThreshold(dto.DecisionThreshold.Value),
            DecisionModel = current.DecisionModel
        };

        // 判定输出上限不能吃掉整个上下文：与当前模型窗口交叉校验后再落库。
        var contextWindow = (await _configRepo.GetAiConfigAsync(ct))?.ContextWindowTokens
            ?? AiRequestBudget.DefaultContextWindow;
        config.EvalMaxTokens = AiRequestBudget.ClampOutputTokens(config.EvalMaxTokens, contextWindow);

        await _configRepo.SaveProactiveConfigAsync(config, ct);
        var saved = await _configRepo.GetProactiveConfigAsync(ct);
        await transaction.CommitAsync(ct);

        return Ok(new { message = saved.Enabled ? "择机发言配置已保存（已开启）" : "择机发言配置已保存（当前为关闭）", Config = ToDto(saved) });
    }

    public sealed class DecisionModelDto
    {
        /// <summary>保存连接时回传读取到的版本，防止旧表单覆盖更新。</summary>
        public string? Revision { get; set; }

        /// <summary>同时写入通路或阈值时，需回传读取时的全局参数版本。</summary>
        public DateTime? GlobalUpdatedAt { get; set; }

        /// <summary>省略（null）时保持已保存的全局通路，供只保存连接的客户端使用。</summary>
        public string? Path { get; set; }
        /// <summary>省略（null）时保持已保存的全局阈值。</summary>
        public double? Threshold { get; set; }
        public string Provider { get; set; } = DecisionModelConfig.ProviderJev;
        public string Endpoint { get; set; } = string.Empty;
        /// <summary>已保存密钥只回完整掩码；空串表示尚未配置。</summary>
        public string ApiKey { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; } = DecisionModelConfig.DefaultTimeoutSeconds;
        public string OnFailure { get; set; } = DecisionModelConfig.FailureFallbackLlm;
        /// <summary>省略（null）时保持已保存的图片输入开关。</summary>
        public bool? IncludeImages { get; set; }
        public DateTime? VerifiedAt { get; set; }
        /// <summary>已保存的连接字段是否齐全；由服务端计算，不读取请求值。</summary>
        public bool Configured { get; set; }
    }

    [HttpGet("decision-model")]
    public async Task<IActionResult> GetDecisionModel(CancellationToken ct)
    {
        var config = await _configRepo.GetProactiveConfigAsync(ct);
        return Ok(ToDecisionModelDto(config));
    }

    /// <summary>保存决策通路与连接。密钥留空或保持掩码值时沿用已保存值；地址 origin 变化时必须重新填写。</summary>
    [HttpPut("decision-model")]
    public async Task<IActionResult> UpdateDecisionModel([FromBody] DecisionModelDto dto, CancellationToken ct)
    {
        // 在同一个写事务内检查版本、解析掩码密钥并保存。
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var current = await _configRepo.GetProactiveConfigAsync(ct);
        if (dto.Revision != current.DecisionModel.Revision)
            return Conflict(new { error = "决策模型连接已更新，请重新读取后再保存" });
        if ((dto.Path is not null || dto.Threshold.HasValue) && dto.GlobalUpdatedAt != current.UpdatedAt)
            return Conflict(new { error = "全局择机参数已更新，请重新读取后再保存" });

        var error = TryResolveDecisionModelInput(dto, current, out var path, out var threshold, out var model);
        if (error is not null) return BadRequest(new { error });

        await _configRepo.SaveDecisionModelConfigAsync(path, threshold, model, ct);
        var saved = await _configRepo.GetProactiveConfigAsync(ct);
        await transaction.CommitAsync(ct);
        return Ok(new { message = path == DecisionModelConfig.PathLlm ? "决策模型配置已保存（当前仍走 LLM 判定）" : "决策模型配置已保存", Config = ToDecisionModelDto(saved) });
    }

    /// <summary>「测试决策模型」：使用当前表单值发一次合成请求，不保存配置；仅当保存的配置与之匹配时记录验证时间。</summary>
    [HttpPost("decision-model/test")]
    public async Task<IActionResult> TestDecisionModel([FromBody] DecisionModelDto dto,
        [FromServices] DecisionModelService decisionModels, CancellationToken ct)
    {
        var current = await _configRepo.GetProactiveConfigAsync(ct);
        var error = TryResolveDecisionModelInput(dto, current, out var path, out var threshold, out var model);
        if (error is not null) return BadRequest(new { error });

        var probeConfig = model with { VerifiedAt = null };
        var withImages = probeConfig.IncludeImages;
        var probeImages = withImages
            ? new DecisionImage[] { new("image/png", ProbeImagePng) }
            : Array.Empty<DecisionImage>();
        var probeMessages = new List<ProactiveDecisionMessage>
        {
            new("群友甲", "周末有人去爬山吗？", false, 20),
            new("群友乙", "看天气好像要下雨", false, 6)
        };
        if (withImages)
            probeMessages.Add(new("群友丙", "附一张合成测试图片", true, 2, [1]));
        var request = new DecisionRequest(
            new ProactiveDecisionState("2026-01-01 12:00（周五，北京时间）",
                withImages ? ProactiveDecisionStateBuilder.StateNoteWithImages : ProactiveDecisionStateBuilder.StateNote,
                probeMessages, []),
            ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessNormal, withImages))
        {
            Images = probeImages
        };

        var outcome = await decisionModels.ProbeAsync(probeConfig, request, ct);
        if (!outcome.Success || outcome.Response is null)
        {
            var failure = outcome.Failure ?? new DecisionFailure(DecisionFailureKind.Network, null, "测试失败");
            return Ok(new
            {
                ok = false,
                error = $"{failure.Describe()}：{failure.Reason}",
                failureKind = failure.Kind.ToString(),
                httpStatus = failure.HttpStatus
            });
        }

        var response = outcome.Response;
        if (!ProactiveDecisionParser.TryParse(response, out var verdict, out var parseError) || verdict is null)
        {
            return Ok(new
            {
                ok = false,
                error = parseError ?? "决策模型响应无法解析",
                failureKind = DecisionFailureKind.InvalidResponse.ToString(),
                model = response.Model,
                latencyMs = response.LatencyMs,
                inputTokens = response.InputTokens,
                outputTokens = response.OutputTokens
            });
        }

        // 只有表单连接参数与已保存配置一致时才记录 VerifiedAt；未保存的试验配置不污染状态。
        if (SameDecisionTarget(current.DecisionModel, probeConfig))
        {
            await _configRepo.MarkDecisionModelVerifiedAsync(current.DecisionModel, ct);
        }

        return Ok(new
        {
            ok = true,
            model = response.Model,
            latencyMs = response.LatencyMs,
            probability = verdict.SpeakProbability,
            threshold,
            wouldSpeak = ProactiveDecisionParser.ShouldSpeak(verdict, threshold),
            valueExpected = verdict.ValueExpected,
            blocker = verdict.Blocker,
            blockerLabel = verdict.Blocker is null or "none" ? null : ProactiveDecisionQuestions.BlockerLabel(verdict.Blocker),
            inputTokens = response.InputTokens,
            outputTokens = response.OutputTokens,
            images = probeImages.Length
        });
    }

    /// <summary>用户明确点击小眼睛时才返回已保存的决策模型密钥；查看不修改配置或验证时间。</summary>
    [HttpPost("decision-model/reveal-key")]
    public async Task<ActionResult<RevealedSecretDto>> RevealDecisionModelKey(CancellationToken ct)
    {
        var config = await _configRepo.GetProactiveConfigAsync(ct);
        if (string.IsNullOrEmpty(config.DecisionModel.ApiKey))
            return NotFound(new { error = "没有可查看的已保存决策模型 Key" });
        return Ok(new RevealedSecretDto { Value = config.DecisionModel.ApiKey });
    }

    private static DecisionModelDto ToDecisionModelDto(ProactiveChatConfig config)
    {
        var model = config.DecisionModel;
        return new DecisionModelDto
        {
            Revision = model.Revision,
            GlobalUpdatedAt = config.UpdatedAt,
            Path = config.DecisionPath,
            Threshold = config.DecisionThreshold,
            Provider = model.Provider,
            Endpoint = model.Endpoint,
            ApiKey = model.ApiKey.Length > 0 ? AiConnectionStore.SecretMask : string.Empty,
            Model = model.Model,
            TimeoutSeconds = model.TimeoutSeconds,
            OnFailure = model.OnFailure,
            IncludeImages = model.IncludeImages,
            VerifiedAt = model.VerifiedAt,
            Configured = model.IsConfigured
        };
    }

    private static string? TryResolveDecisionModelInput(DecisionModelDto dto, ProactiveChatConfig savedConfig,
        out string path, out double threshold, out DecisionModelConfig model)
    {
        var current = savedConfig.DecisionModel;
        // 省略通路/阈值表示“只保存连接”，沿用已保存值，避免与参数面板的全局设置互相覆盖。
        var rawPath = dto.Path ?? savedConfig.DecisionPath ?? DecisionModelConfig.PathLlm;
        path = DecisionModelConfig.NormalizePath(rawPath);
        threshold = DecisionModelConfig.NormalizeThreshold(dto.Threshold ?? savedConfig.DecisionThreshold);
        model = new DecisionModelConfig();
        if (!DecisionModelConfig.IsValidPath(rawPath))
            return "未知的发言决策通路";
        if (!DecisionModelConfig.IsValidProvider(dto.Provider))
            return "未知的决策模型类型";
        if (!DecisionModelConfig.IsValidFailurePolicy(dto.OnFailure))
            return "未知的决策模型失败策略";

        var endpoint = (dto.Endpoint ?? string.Empty).Trim();
        var modelName = (dto.Model ?? string.Empty).Trim();
        var submittedKey = (dto.ApiKey ?? string.Empty).Trim();
        if (submittedKey.Length > DecisionModelConfig.MaxApiKeyChars)
            return $"决策模型 API Key 不能超过 {DecisionModelConfig.MaxApiKeyChars} 个字符";
        if (endpoint.Length > DecisionModelConfig.MaxEndpointChars || modelName.Length > DecisionModelConfig.MaxModelChars)
            return $"决策模型地址最多 {DecisionModelConfig.MaxEndpointChars} 个字符，模型名称最多 {DecisionModelConfig.MaxModelChars} 个字符";
        var includeImages = dto.IncludeImages ?? current.IncludeImages;

        // 留在 LLM 通路时允许连接留空（或清空），方便先保存阈值/失败策略，稍后再接入决策模型。
        if (path == DecisionModelConfig.PathLlm && endpoint.Length == 0)
        {
            model = new DecisionModelConfig
            {
                Provider = DecisionModelConfig.NormalizeProvider(dto.Provider),
                Endpoint = string.Empty,
                ApiKey = string.Empty,
                Model = modelName,
                TimeoutSeconds = dto.TimeoutSeconds,
                OnFailure = DecisionModelConfig.NormalizeFailurePolicy(dto.OnFailure),
                IncludeImages = false
            }.Normalized();
            return null;
        }

        if (!DecisionModelConfig.IsHttpEndpoint(endpoint))
            return "决策模型地址需为 http/https 绝对地址";
        if (modelName.Length == 0) return "请填写决策模型名称";

        var reusesSavedKey = submittedKey.Length == 0 || AiConnectionStore.IsMaskedSecret(current.ApiKey, submittedKey);
        if (reusesSavedKey && current.ApiKey.Length > 0 && !AiConnectionStore.SameOrigin(current.Endpoint, endpoint))
            return "决策模型地址已变更，请重新填写 API Key";
        var apiKey = reusesSavedKey ? current.ApiKey : submittedKey;
        if (string.IsNullOrWhiteSpace(apiKey)) return "请填写决策模型 API Key";

        model = new DecisionModelConfig
        {
            Provider = DecisionModelConfig.NormalizeProvider(dto.Provider),
            Endpoint = endpoint,
            ApiKey = apiKey,
            Model = modelName,
            TimeoutSeconds = dto.TimeoutSeconds,
            OnFailure = DecisionModelConfig.NormalizeFailurePolicy(dto.OnFailure),
            IncludeImages = includeImages,
            VerifiedAt = SameDecisionTarget(current, new DecisionModelConfig
            {
                Provider = DecisionModelConfig.NormalizeProvider(dto.Provider),
                Endpoint = endpoint,
                ApiKey = apiKey,
                Model = modelName,
                IncludeImages = includeImages
            }) ? current.VerifiedAt : null
        }.Normalized();
        if (path != DecisionModelConfig.PathLlm && !model.IsConfigured)
            return "请先完整填写决策模型配置，再启用该通路";
        return null;
    }

    private static bool SameDecisionTarget(DecisionModelConfig left, DecisionModelConfig right) =>
        string.Equals(left.Provider, right.Provider, StringComparison.Ordinal)
        && string.Equals(left.Endpoint.Trim(), right.Endpoint.Trim(), StringComparison.Ordinal)
        && string.Equals(left.Model, right.Model, StringComparison.Ordinal)
        && string.Equals(left.ApiKey, right.ApiKey, StringComparison.Ordinal)
        && left.IncludeImages == right.IncludeImages;

    /// <summary>决策留痕分页。默认最近优先，可按群与结论过滤。</summary>
    [HttpGet("logs")]
    public async Task<ActionResult<object>> GetLogs(
        [FromQuery] string? groupId, [FromQuery] string? outcome,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 30, CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 200);
        page = Math.Max(1, page);

        var query = _db.ProactiveChatLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(groupId)) query = query.Where(l => l.GroupId == groupId);
        if (!string.IsNullOrWhiteSpace(outcome)) query = query.Where(l => l.Outcome == outcome);

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(l => l.EvaluatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var names = await _db.DisplayGroups
            .ToDictionaryAsync(g => g.GroupOpenId, g => g.Name, ct);

        var items = rows.Select(l => new
        {
            l.Id,
            l.GroupId,
            GroupName = names.TryGetValue(l.GroupId, out var n) ? n : null,
            l.EvaluatedAt,
            l.MessageCount,
            l.Outcome,
            l.ShouldSpeak,
            l.ImageCount,
            l.MemoryCount,
            l.MemoryPromptChars,
            l.Topic,
            l.Line,
            l.Reason,
            l.Detail,
            l.Model,
            l.PromptTokens,
            l.CompletionTokens,
            l.SearchQuery,
            l.SearchUsed,
            l.SpeechPromptTokens,
            l.SpeechCompletionTokens,
            l.DecisionSource,
            l.DecisionModel,
            l.DecisionProbability,
            l.DecisionThreshold,
            l.DecisionPromptTokens,
            l.DecisionCompletionTokens,
            l.DecisionJson
        }).ToList();

        return Ok(new { items, totalCount = total, page, pageSize });
    }

    /// <summary>今日用量 + 待评估窗口 + 各群主动消息余量，供面板显示“现在到底有多吵”。</summary>
    [HttpGet("status")]
    public async Task<ActionResult<object>> GetStatus(CancellationToken ct)
    {
        var config = await _configRepo.GetProactiveConfigAsync(ct);
        var aiConfig = await _configRepo.GetAiConfigAsync(ct);
        // 日界按北京时间，落库时间存的是 UTC，故先取北京 00:00 再折回 UTC 时刻
        var todayUtcStart = DateTime.UtcNow.AddHours(8).Date.AddHours(-8);

        var phases = await _db.ProactiveChatLogs.AsNoTracking()
            .Where(l => l.EvaluatedAt >= todayUtcStart)
            .GroupBy(l => new { l.Outcome, l.AiEvaluated,
                ModelEvidence = (l.Model != null && l.Model != "") || l.PromptTokens > 0 || l.CompletionTokens > 0
                    || l.SearchUsed || l.SpeechPromptTokens > 0 || l.SpeechCompletionTokens > 0 })
            .Select(g => new { g.Key.Outcome, g.Key.AiEvaluated, g.Key.ModelEvidence, Count = g.Count() })
            .ToListAsync(ct);
        var sinceRows = phases.GroupBy(p => p.Outcome)
            .Select(g => new { Outcome = g.Key, Count = g.Sum(p => p.Count) }).ToList();
        // 旧记录优先采用已保存的模型/用量证据，其余沿用旧版结果码的兼容口径。
        // 新记录以实际阶段为准，包括模型完成后被开关、静默或配额拦下的那次评估。
        var todayDecisions = phases.Where(p => p.AiEvaluated
            ?? (p.ModelEvidence || !ProactiveOutcomes.IsBeforeAi(p.Outcome))).Sum(p => p.Count);

        var participating = await _db.GroupConfigs.AsNoTracking()
            .Where(g => g.AiProactiveEnabled && g.IsEnabled && (g.PausedUntilUtc == null || g.PausedUntilUtc <= DateTime.UtcNow))
            .Select(g => g.GroupId)
            .ToListAsync(ct);
        // 群级有效参数随群取：待评估列表与配额展示都用生效值，不再与全局值混用。
        var overridesByGroup = await _db.GroupConfigs.AsNoTracking()
            .Where(g => g.AiProactiveEnabled && g.IsEnabled && (g.PausedUntilUtc == null || g.PausedUntilUtc <= DateTime.UtcNow))
            .Select(g => new { g.GroupId, g.ProactiveOverridesJson, g.MemoryInjectionEnabled })
            .ToDictionaryAsync(g => g.GroupId, g => new { g.ProactiveOverridesJson, g.MemoryInjectionEnabled }, ct);

        // 今天有多少次判定真的带了群记忆。留痕里已经有每次的记录，这里给一个一眼能看的数，
        // 否则"记忆到底有没有在工作"只能去翻日志或读代码。
        var memoryInjectionsToday = await _db.ProactiveChatLogs.AsNoTracking()
            .CountAsync(l => l.EvaluatedAt >= todayUtcStart && l.MemoryCount > 0, ct);
        var decisionModelDeclinedToday = sinceRows
            .Where(r => r.Outcome == ProactiveOutcomes.SkippedDecisionDeclined)
            .Sum(r => r.Count);

        var groupNames = await _db.DisplayGroups
            .ToDictionaryAsync(g => g.GroupOpenId, g => g.Name, ct);

        var quotas = new List<object>();
        foreach (var groupId in participating)
        {
            var quota = await _activeMessage.GetGroupQuotaStatusAsync(groupId, ct);
            // 该群的生效参数（全局 + 群级覆盖 + 群管理记忆开关），供面板区分「全局值」与「本群实际值」。
            var groupRow = overridesByGroup.GetValueOrDefault(groupId);
            var effective = config.WithOverrides(
                ProactiveOverridesCodec.Decode(groupRow?.ProactiveOverridesJson));
            effective.MemoryInjectionEnabled = effective.MemoryInjectionEnabled
                && groupRow?.MemoryInjectionEnabled != false;
            quotas.Add(new
            {
                GroupId = groupId,
                Name = groupNames.TryGetValue(groupId, out var name) ? name : null,
                quota.UsedToday,
                quota.Quota,
                quota.SentLastMinute,
                quota.MinuteQuota,
                quota.Rejected,
                quota.LastSentAt,
                Effective = new
                {
                    effective.WindowSeconds,
                    effective.CooldownMinutes,
                    effective.MaxPerGroupPerDay,
                    effective.QuietStartHour,
                    effective.QuietEndHour,
                    effective.Liveliness,
                    effective.WebSearchEnabled,
                    effective.MemoryInjectionEnabled,
                    effective.AllowActiveChannel,
                    effective.ActivePerGroupPerMinute,
                    effective.ActivePerGroupPerDay,
                    effective.DecisionPath,
                    effective.DecisionThreshold
                }
            });
        }

        var events = _gateway.EventCounts;
        events.TryGetValue("GROUP_MESSAGE_CREATE", out var fullMode);
        events.TryGetValue("GROUP_AT_MESSAGE_CREATE", out var atMode);

        // 待评估窗口只列真正会参与评估的群：全局开启 + 群响应开启 + 参与择机。
        var pendingList = config.Enabled
            ? _observe.PendingWindows().Where(p => participating.Contains(p.GroupId)).ToList()
            : new List<(string GroupId, int Pending)>();

        var hint = fullMode > 0
            ? $"全量群消息已到达 {fullMode} 条，围观链路正常"
            : atMode > 0
                ? $"只收到 @ 事件（{atMode} 条），平台没有下发全量群消息：检查开放平台事件订阅是否勾选 GROUP_MESSAGE_CREATE，以及群设置里“可获取的群聊消息范围”是否为全部消息"
                : "本次启动后一条群消息都没收到（计数从进程启动开始）";

        return Ok(new
        {
            GatewayEvents = events,
            FullModeArrived = fullMode,
            AtModeArrived = atMode,
            DeliveryHint = hint,
            config.Enabled,
            config.AllowActiveChannel,
            config.MemoryInjectionEnabled,
            config.WebSearchEnabled,
            // 面板据此提示：择机开关打开了，但 AI 设置里没开/没配好联网时，改写不会真的检索。
            AiWebSearchEnabled = aiConfig?.WebSearchEnabled ?? false,
            AiWebSearchConfigured = aiConfig is not null && AiChatService.HasConfiguredSearch(aiConfig),
            DecisionPath = config.DecisionPath,
            DecisionThreshold = config.DecisionThreshold,
            DecisionModelConfigured = config.DecisionModel.IsConfigured,
            DecisionModelVerifiedAt = config.DecisionModel.VerifiedAt,
            TodayMemoryInjections = memoryInjectionsToday,
            TodayDecisionModelDeclined = decisionModelDeclinedToday,
            ParticipatingGroups = participating.Count,
            TodayByOutcome = sinceRows,
            TodaySent = sinceRows.Where(r => SentOutcomes.Contains(r.Outcome)).Sum(r => r.Count),
            TodayEvaluations = sinceRows.Sum(r => r.Count),
            TodayDecisions = todayDecisions,
            Quotas = quotas,
            PendingWindows = pendingList
                .Select(p => new
                {
                    GroupId = p.GroupId,
                    Name = groupNames.TryGetValue(p.GroupId, out var pendingName) ? pendingName : null,
                    p.Pending
                })
        });
    }

    private static ProactiveConfigDto ToDto(ProactiveChatConfig c) => new()
    {
        Enabled = c.Enabled,
        WindowSeconds = c.WindowSeconds,
        WindowMaxMessages = c.WindowMaxMessages,
        CooldownMinutes = c.CooldownMinutes,
        MaxPerGroupPerDay = c.MaxPerGroupPerDay,
        MaxGlobalPerDay = c.MaxGlobalPerDay,
        QuietStartHour = c.QuietStartHour,
        QuietEndHour = c.QuietEndHour,
        Liveliness = c.Liveliness,
        MaxAttachedImages = c.MaxAttachedImages,
        HistoryMaxMessages = c.HistoryMaxMessages,
        EvalMaxTokens = c.EvalMaxTokens,
        WebSearchEnabled = c.WebSearchEnabled,
        AllowActiveChannel = c.AllowActiveChannel,
        ActivePerGroupPerMinute = c.ActivePerGroupPerMinute,
        ActivePerGroupPerDay = c.ActivePerGroupPerDay,
        ActivePerAccountPerMinute = c.ActivePerAccountPerMinute,
        MemoryInjectionEnabled = c.MemoryInjectionEnabled,
        DecisionPath = c.DecisionPath,
        DecisionThreshold = c.DecisionThreshold,
        UpdatedAt = c.UpdatedAt
    };
}
