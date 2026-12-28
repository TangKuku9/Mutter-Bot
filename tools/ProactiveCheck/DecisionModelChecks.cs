using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Proactive;
using Mutter.Core.Services;
using Mutter.Core.Services.DecisionModels;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Repositories;
using Mutter.Infrastructure.Services;
using Mutter.Web.Controllers;
using Mutter.Web.Models;
using Mutter.Web.Services;
using SkiaSharp;

internal static partial class RuntimeChecks
{
    private const string DecisionEndpoint = "https://decision.example.invalid/api/v1/decisions";
    private const string DecisionKey = "synthetic-decision-key";
    private static readonly Lazy<byte[]> DecisionPng = new(() => TestStickerPng(320, 320));
    private static byte[] DecisionPngBytes => DecisionPng.Value;

    private static DecisionModelConfig DecisionConfig(
        string endpoint = DecisionEndpoint, string key = DecisionKey, string model = "typesafe/jev-latest",
        int timeoutSeconds = 5, string onFailure = DecisionModelConfig.FailureFallbackLlm,
        string provider = DecisionModelConfig.ProviderJev, bool includeImages = false) => new()
    {
        Provider = provider,
        Endpoint = endpoint,
        ApiKey = key,
        Model = model,
        TimeoutSeconds = timeoutSeconds,
        OnFailure = onFailure,
        IncludeImages = includeImages
    };

    private static HttpResponseMessage DecisionPayloadResponse(
        double probability, double? value = 2.0, string? blocker = "none", int input = 123, int output = 45,
        string model = "jev-test")
    {
        var answers = new Dictionary<string, object>
        {
            ["should_speak"] = new { type = "noul", noul = probability }
        };
        if (value is { } score)
        {
            answers["value"] = new
            {
                type = "score",
                score,
                probabilities = new Dictionary<string, double> { ["0"] = 0.1, ["1"] = 0.2, ["2"] = 0.4, ["3"] = 0.3 },
                confidence = 0.8
            };
        }
        if (blocker is not null)
        {
            answers["blocker"] = new
            {
                type = "choice",
                choice = blocker,
                probabilities = new Dictionary<string, double> { [blocker] = 0.9 },
                confidence = 0.9
            };
        }
        return JsonPayload(new
        {
            model,
            answers,
            usage = new { input_tokens = input, output_tokens = output }
        });
    }

    private static HttpResponseMessage JsonPayload(object payload, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };

    private static ProactiveWindow DecisionWindow(TestEnvironment env, string id, string text = "合成窗口消息",
        bool withImage = false, int minutesAgo = 0)
    {
        var at = env.Clock.GetUtcNow().UtcDateTime.AddMinutes(-minutesAgo);
        return new ProactiveWindow
        {
            GroupId = "GROUP",
            Messages = [new ObservedMessage("合成群友", text, id, at,
                withImage ? ["https://img.example.invalid/synthetic.png"] : null)],
            LastMessageId = id,
            LastMessageUtcAt = at
        };
    }

    private static async Task ConfigureDecisionAsync(TestEnvironment env, string path, double threshold,
        DecisionModelConfig model, int? triggerMode = null)
    {
        using var scope = env.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        await repo.SaveDecisionModelConfigAsync(path, threshold, model);
        if (triggerMode is { } mode)
        {
            var group = (await repo.GetGroupConfigAsync("GROUP"))!;
            group.TriggerMode = mode;
            await repo.SaveGroupConfigAsync(group);
        }
    }

    private static Task RunDecisionWindowAsync(TestEnvironment env, ProactiveWindow window) =>
        env.Services.GetRequiredService<ProactiveWorkflow>().RunAsync(window, default);

    private static async Task<ProactiveChatLogEntity> LastDecisionLogAsync(TestEnvironment env)
    {
        using var scope = env.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ProactiveChatLogs
            .OrderBy(l => l.Id).LastAsync();
    }

    private static JsonElement ParseJson(string? json) =>
        JsonDocument.Parse(json ?? "null").RootElement.Clone();

    private static JsonElement OkPayload(IActionResult result) =>
        JsonSerializer.SerializeToElement(((OkObjectResult)result).Value!);

    private static async Task<ProactiveController.DecisionModelDto> ReadDecisionModelAsync(ProactiveController controller) =>
        (ProactiveController.DecisionModelDto)((OkObjectResult)await controller.GetDecisionModel(default)).Value!;

    private static async Task<IActionResult> SaveCurrentDecisionModelAsync(
        ProactiveController controller, ProactiveController.DecisionModelDto dto)
    {
        var view = await ReadDecisionModelAsync(controller);
        dto.Revision = view.Revision;
        dto.GlobalUpdatedAt = view.GlobalUpdatedAt;
        return await controller.UpdateDecisionModel(dto, default);
    }

    private static async Task DecisionModelProviderProtocolAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var provider = env.Services.GetRequiredService<JevDecisionModelProvider>();
        var config = DecisionConfig();
        var request = new DecisionRequest(
            new ProactiveDecisionState("2026-10-23 12:15（周五，北京时间）", ProactiveDecisionStateBuilder.StateNote,
                [new ProactiveDecisionMessage("群友甲", "合成窗口消息", true, 5)],
                ["合成背景消息"]),
            ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessEager));

        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            DecisionPayloadResponse(0.72, 2.4, "none", 123, 45));
        var response = await provider.DecideAsync(config, request, default);
        Require(response.Model == "jev-test" && response.InputTokens == 123 && response.OutputTokens == 45
            && response.Answers["should_speak"].Noul == 0.72 && response.Answers["value"].Score == 2.4
            && response.Answers["blocker"].Choice == "none"
            && response.Answers["value"].Probabilities is { Count: 4 },
            "JEV 响应解析 model / answers / probabilities / usage");
        Require(env.DecisionHttp.Requests.Count == 1
            && env.DecisionHttp.Requests[0].Url.ToString() == DecisionEndpoint
            && env.DecisionHttp.Requests[0].Authorization == $"Bearer {DecisionKey}",
            "决策请求命中配置端点并携带 Bearer 密钥");
        var sentBody = ParseJson(env.DecisionHttp.Requests[0].Body);
        Require(sentBody.GetProperty("model").GetString() == "typesafe/jev-latest"
            && sentBody.GetProperty("questions").GetProperty("should_speak").GetProperty("type").GetString() == "noul"
            && sentBody.GetProperty("questions").GetProperty("should_speak").GetProperty("criteria").TryGetProperty("true", out _)
            && sentBody.GetProperty("questions").GetProperty("should_speak").GetProperty("criteria").TryGetProperty("false", out _)
            && sentBody.GetProperty("questions").GetProperty("value").GetProperty("type").GetString() == "score"
            && sentBody.GetProperty("questions").GetProperty("value").GetProperty("criteria").GetArrayLength() == 4
            && sentBody.GetProperty("questions").GetProperty("blocker").GetProperty("type").GetString() == "choice"
            && sentBody.GetProperty("questions").GetProperty("blocker").GetProperty("criteria").TryGetProperty("none", out _),
            "JEV 请求包含 model 与三类问题及 criteria");
        var sentState = sentBody.GetProperty("state");
        Require(sentState.GetProperty("now").GetString()!.Contains("北京时间")
            && sentState.GetProperty("note").GetString() == ProactiveDecisionStateBuilder.StateNote
            && sentState.GetProperty("window")[0].GetProperty("speaker").GetString() == "群友甲"
            && sentState.GetProperty("window")[0].GetProperty("text").GetString() == "合成窗口消息"
            && sentState.GetProperty("window")[0].GetProperty("hasImage").GetBoolean()
            && sentState.GetProperty("window")[0].GetProperty("secondsAgo").GetInt32() == 5
            && sentState.GetProperty("background")[0].GetString() == "合成背景消息",
            "JEV 请求状态含 now / note / window / background，图片仅传 hasImage");
        Require(sentBody.GetProperty("questions").GetProperty("should_speak").GetProperty("instructions").GetString()!
                .Contains(ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessEager)),
            "should_speak 问题带入当前发言倾向");
        Require(!env.DecisionHttp.Requests[0].Body.Contains(DecisionKey), "请求体不含决策模型密钥");
        Require(!sentBody.TryGetProperty("images", out _), "未附图片时请求不含 images 字段");

        // 图片输入：开关关闭时协议层忽略调用方图片；开启后按端点选择兼容载荷。
        var dataUrl = $"data:image/png;base64,{Convert.ToBase64String(DecisionPngBytes)}";
        var imageRequest = request with { Images = [new DecisionImage("image/png", DecisionPngBytes)] };
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.72));
        await provider.DecideAsync(DecisionConfig(), imageRequest, default);
        var hiddenImageBody = ParseJson(env.DecisionHttp.Requests[^1].Body);
        Require(!hiddenImageBody.TryGetProperty("images", out _),
            "includeImages 关闭时协议层不发送图片，即使调用方传入图片");
        await provider.DecideAsync(DecisionConfig(includeImages: true), imageRequest, default);
        var decisionImageBody = ParseJson(env.DecisionHttp.Requests[^1].Body);
        var decisionImages = decisionImageBody.GetProperty("images");
        Require(decisionImages.GetArrayLength() == 1 && decisionImages[0].GetString() == dataUrl
            && !env.DecisionHttp.Requests[^1].Body.Contains("img.example.invalid")
            && !decisionImageBody.TryGetProperty("assets", out _),
            "OpenJev /decisions 图片输入发送 data URL 字符串且不携带来源地址");
        await provider.DecideAsync(DecisionConfig(
            endpoint: "https://ws-synthetic.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/systemone",
            model: "decision-model", includeImages: true), imageRequest, default);
        var systemImageBody = ParseJson(env.DecisionHttp.Requests[^1].Body);
        var systemImages = systemImageBody.GetProperty("images");
        Require(systemImages.GetArrayLength() == 1
            && systemImages[0].GetProperty("url").GetString() == dataUrl
            && !systemImageBody.TryGetProperty("assets", out _)
            && !env.DecisionHttp.Requests[^1].Body.Contains("img.example.invalid"),
            "阿里云 SystemOne 图片输入发送 {url: data URL} 对象且不携带来源地址");
        async Task RequireImageRejected(DecisionRequest badRequest, string label)
        {
            var before = env.DecisionHttp.Requests.Count;
            try
            {
                await provider.DecideAsync(DecisionConfig(includeImages: true), badRequest, default);
                Require(false, $"应拒绝非法图片请求：{label}");
            }
            catch (DecisionModelRequestException ex)
            {
                Require(ex.Kind == DecisionFailureKind.InvalidRequest && env.DecisionHttp.Requests.Count == before,
                    $"非法图片请求在发送前归类为 InvalidRequest：{label}");
            }
        }
        await RequireImageRejected(request with
        {
            Images = Enumerable.Range(0, DecisionRequest.MaxImages + 1)
                .Select(_ => new DecisionImage("image/png", DecisionPngBytes)).ToList()
        }, "超过 4 张图片");
        await RequireImageRejected(request with
        {
            Images = [new DecisionImage("image/gif", DecisionPngBytes)]
        }, "GIF 不受支持");
        await RequireImageRejected(request with
        {
            Images = [new DecisionImage("image/png", [])]
        }, "空图片数据");

        async Task RequireHttpFailure(HttpStatusCode status, DecisionFailureKind kind)
        {
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                JsonPayload(new { error = new { message = "synthetic upstream failure" } }, status));
            try
            {
                await provider.DecideAsync(config, request, default);
                Require(false, $"HTTP {(int)status} 应映射为 {kind}");
            }
            catch (DecisionModelRequestException ex)
            {
                Require(ex.Kind == kind && ex.HttpStatus == (int)status && ex.Message == $"HTTP {(int)status}",
                    $"HTTP {(int)status} 映射为 {kind} 且不透传错误原文");
            }
        }

        await RequireHttpFailure(HttpStatusCode.Unauthorized, DecisionFailureKind.Auth);
        await RequireHttpFailure(HttpStatusCode.Forbidden, DecisionFailureKind.Auth);
        await RequireHttpFailure(HttpStatusCode.PaymentRequired, DecisionFailureKind.PaymentRequired);
        await RequireHttpFailure(HttpStatusCode.TooManyRequests, DecisionFailureKind.RateLimited);
        await RequireHttpFailure(HttpStatusCode.BadRequest, DecisionFailureKind.InvalidRequest);
        await RequireHttpFailure(HttpStatusCode.UnprocessableEntity, DecisionFailureKind.InvalidRequest);
        await RequireHttpFailure(HttpStatusCode.NotFound, DecisionFailureKind.InvalidRequest);
        await RequireHttpFailure(HttpStatusCode.InternalServerError, DecisionFailureKind.Server);
        await RequireHttpFailure(HttpStatusCode.ServiceUnavailable, DecisionFailureKind.Server);

        async Task RequireInvalidResponse(Func<HttpResponseMessage> reply, string label)
        {
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(reply());
            try
            {
                await provider.DecideAsync(config, request, default);
                Require(false, $"应拒绝非法响应：{label}");
            }
            catch (DecisionModelRequestException ex)
            {
                Require(ex.Kind == DecisionFailureKind.InvalidResponse, $"非法响应归类为 InvalidResponse：{label}");
            }
        }

        await RequireInvalidResponse(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not-json", Encoding.UTF8, "application/json")
        }, "非法 JSON");
        await RequireInvalidResponse(() => JsonPayload(new { model = "jev-test" }), "缺少 answers");
        await RequireInvalidResponse(() => JsonPayload(new { answers = new { should_speak = "yes" } }), "answer 非对象");
        await RequireInvalidResponse(() => JsonPayload(new
        {
            answers = new { should_speak = new { type = "noul", noul = 1.2 } }
        }), "noul 越界");
        await RequireInvalidResponse(() => JsonPayload(new
        {
            answers = new { should_speak = new { type = "binary", noul = 0.5 } }
        }), "未知 answer type");
        await RequireInvalidResponse(() =>
        {
            var oversized = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            oversized.Content.Headers.ContentLength = JevDecisionModelProvider.MaxResponseBytes + 1;
            return oversized;
        }, "响应体超限");

        env.DecisionHttp.Handler = async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return DecisionPayloadResponse(0.5);
        };
        try
        {
            await provider.DecideAsync(DecisionConfig(timeoutSeconds: 1), request, default);
            Require(false, "决策模型超时应失败");
        }
        catch (DecisionModelRequestException ex)
        {
            Require(ex.Kind == DecisionFailureKind.Timeout && ex.HttpStatus is null, "按配置超时映射为 Timeout");
        }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await provider.DecideAsync(config, request, canceled.Token);
            Require(false, "调用方取消应原样抛出");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task DecisionModelServiceBreakerAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var service = env.Services.GetRequiredService<DecisionModelService>();
        var config = DecisionConfig();
        var request = new DecisionRequest(
            new ProactiveDecisionState("2026-10-23 12:15（北京时间）", ProactiveDecisionStateBuilder.StateNote, [], []),
            ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessNormal));

        var notConfigured = await service.DecideAsync(new DecisionModelConfig(), request);
        Require(!notConfigured.Success && !notConfigured.RequestAttempted
            && notConfigured.Failure?.Kind == DecisionFailureKind.NotConfigured && env.DecisionHttp.Requests.Count == 0,
            "未配置的决策模型不发起请求且标记 RequestAttempted=false");
        Require(service.ResolveProvider("unknown-provider") is null && service.ResolveProvider("jev") is not null,
            "未知决策 provider 不会被静默替换");

        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            JsonPayload(new { error = new { message = "synthetic failure" } }, HttpStatusCode.InternalServerError));
        for (var i = 0; i < DecisionModelService.BreakerThreshold; i++)
        {
            var failed = await service.DecideAsync(config, request);
            Require(!failed.Success && failed.RequestAttempted && failed.Failure?.Kind == DecisionFailureKind.Server,
                $"连续失败第 {i + 1} 次返回 Server 且确实发起过请求");
        }
        Require(env.DecisionHttp.Requests.Count == 3, "连续三次失败各发起一次请求");
        var open = await service.DecideAsync(config, request);
        Require(!open.Success && !open.RequestAttempted && open.Failure?.Kind == DecisionFailureKind.CircuitOpen
            && env.DecisionHttp.Requests.Count == 3,
            "熔断打开后不再发起请求且 RequestAttempted=false");

        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.8));
        var probe = await service.ProbeAsync(config, request);
        Require(probe.Success && env.DecisionHttp.Requests.Count == 4,
            "ProbeAsync 绕过熔断直接探测");
        var stillOpen = await service.DecideAsync(config, request);
        Require(stillOpen.Failure?.Kind == DecisionFailureKind.CircuitOpen && env.DecisionHttp.Requests.Count == 4,
            "探测不修改熔断状态，正常调用仍被熔断拦截");

        var otherConfig = DecisionConfig(endpoint: "https://decision-2.example.invalid/api/v1/decisions");
        var other = await service.DecideAsync(otherConfig, request);
        Require(other.Success && env.DecisionHttp.Requests.Count == 5, "不同连接独立熔断，不受已熔断连接影响");

        env.Clock.Advance(DecisionModelService.BreakerCooldown);
        var recovered = await service.DecideAsync(config, request);
        Require(recovered.Success && env.DecisionHttp.Requests.Count == 6, "冷却期过后熔断自动恢复");

        var resetConfig = DecisionConfig(endpoint: "https://reset.example.invalid/api/v1/decisions");
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            JsonPayload(new { error = new { message = "fail" } }, HttpStatusCode.InternalServerError));
        Require((await service.DecideAsync(resetConfig, request)).Failure?.Kind == DecisionFailureKind.Server
            && (await service.DecideAsync(resetConfig, request)).Failure?.Kind == DecisionFailureKind.Server,
            "重置连接先失败两次");
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.6));
        Require((await service.DecideAsync(resetConfig, request)).Success, "一次成功清零连续失败计数");
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            JsonPayload(new { error = new { message = "fail" } }, HttpStatusCode.InternalServerError));
        for (var i = 0; i < DecisionModelService.BreakerThreshold - 1; i++)
        {
            var outcome = await service.DecideAsync(resetConfig, request);
            Require(outcome.RequestAttempted && outcome.Failure?.Kind == DecisionFailureKind.Server,
                "成功后的前两次失败仍正常请求");
        }
        var third = await service.DecideAsync(resetConfig, request);
        Require(third.RequestAttempted && third.Failure?.Kind == DecisionFailureKind.Server,
            "第三次连续失败仍返回真实失败结果");
        Require((await service.DecideAsync(resetConfig, request)).Failure?.Kind == DecisionFailureKind.CircuitOpen,
            "第三次连续失败后下一次进入熔断");

        var probeConfig = DecisionConfig(endpoint: "https://probe.example.invalid/api/v1/decisions");
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            JsonPayload(new { error = new { message = "probe fail" } }, HttpStatusCode.InternalServerError));
        for (var i = 0; i < DecisionModelService.BreakerThreshold + 1; i++)
        {
            var probeFailure = await service.ProbeAsync(probeConfig, request);
            Require(probeFailure.Failure?.Kind == DecisionFailureKind.Server,
                "ProbeAsync 失败不累计熔断次数");
        }
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.7));
        Require((await service.DecideAsync(probeConfig, request)).Success,
            "多次探测失败后正常调用仍可用");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await service.DecideAsync(config, request, canceled.Token);
            Require(false, "调用方取消应由 DecideAsync 原样抛出");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task ProactiveDecisionModelFlowAsync()
    {
        // 决策模型拒绝：只调用一次决策模型，不调用 LLM / 记忆 / 图片，留下完整量化诊断。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            using (var scope = env.Services.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
                var group = (await repo.GetGroupConfigAsync("GROUP"))!;
                group.TriggerMode = 2;
                group.CustomSystemPrompt = "合成人设不应发给决策模型";
                group.ProactiveOverrides = new() { Liveliness = ProactiveChatConfig.LivelinessEager };
                await repo.SaveGroupConfigAsync(group);
                await scope.ServiceProvider.GetRequiredService<IGroupMemoryRepository>()
                    .SaveAsync("GROUP", "合成群记忆不应发给决策模型");
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.ChatMessages.Add(new ChatMessage
                {
                    MessageId = "old-background", GroupId = "GROUP", UserId = "u-old", UserName = "旧群友",
                    PlainText = "更早的背景消息", CreatedAt = env.Clock.GetUtcNow().UtcDateTime.AddMinutes(-10)
                });
                await db.SaveChangesAsync();
            }
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                DecisionPayloadResponse(0.30, 2.4, "private_dialogue", 123, 45));
            var window = DecisionWindow(env, "declined-1", "合成窗口消息", withImage: true, minutesAgo: 1);
            await RunDecisionWindowAsync(env, window);

            Require(env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 0
                && env.Api.PassiveCalls == 0 && env.Api.ActiveCalls == 0 && env.Api.PassiveRichCalls == 0
                && env.Api.RichMessages.Count == 0,
                "决策模型拒绝时只调用决策模型，不请求 LLM，也不发送消息");
            using (var accounting = env.Services.CreateScope())
            {
                var db = accounting.ServiceProvider.GetRequiredService<AppDbContext>();
                var call = await db.AiCallRecords.SingleAsync();
                Require(call is { Transport: "jev", Stage: "decision", GroupId: "GROUP", PromptTokens: 123,
                    CompletionTokens: 45, State: "success" }, "仅决策模型拒绝时仍记入实际调用总账");
            }
            var dmBody = env.DecisionHttp.Requests[0].Body;
            Require(!dmBody.Contains("合成人设不应发给决策模型") && !dmBody.Contains("合成群记忆不应发给决策模型")
                && !dmBody.Contains("img.example.invalid") && !dmBody.Contains("data:image"),
                "决策模型状态不包含人设、群记忆与图片本体/地址");
            var dmState = ParseJson(dmBody).GetProperty("state");
            Require(dmState.GetProperty("window")[0].GetProperty("hasImage").GetBoolean()
                && dmState.GetProperty("window")[0].GetProperty("text").GetString() == "合成窗口消息"
                && dmState.GetProperty("background").EnumerateArray().Any(e => e.GetString()!.Contains("更早的背景消息"))
                && dmState.GetProperty("background").EnumerateArray().All(e => !e.GetString()!.Contains("合成窗口消息")),
                "决策模型状态只带窗口文本与更早背景");
            Require(ParseJson(dmBody).GetProperty("questions").GetProperty("should_speak").GetProperty("instructions")
                    .GetString()!.Contains(ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessEager)),
                "决策模型问题集使用本群生效的发言倾向");

            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome == ProactiveOutcomes.SkippedDecisionDeclined && log.AiEvaluated == true
                && log.DecisionSource == ProactiveDecisionSources.DecisionModel && log.DecisionModel == "jev-test"
                && log.DecisionProbability == 0.30 && log.DecisionThreshold == 0.5
                && log.DecisionPromptTokens == 123 && log.DecisionCompletionTokens == 45
                && log.PromptTokens == 0 && log.CompletionTokens == 0 && log.MemoryCount == 0 && log.ImageCount == 0
                && log.WindowSnapshotJson is not null && !log.ShouldSpeak && log.Line is null && log.Model is null
                && log.Reason!.Contains("正在一对一对话或争吵") && log.Reason.Contains("p=0.30 < 0.50")
                && log.Detail == "p=0.300 < 0.50"
                && log.DetailVersion == ProactiveChatLogEntity.PrivacyGatedWindowVersion,
                "决策模型拒绝留痕记录来源、概率、阈值、用量、原因与窗口快照");
            var decision = ParseJson(log.DecisionJson);
            Require(decision.GetProperty("source").GetString() == ProactiveDecisionSources.DecisionModel
                && decision.GetProperty("questionSetVersion").GetString() == ProactiveDecisionQuestions.Version
                && decision.GetProperty("provider").GetString() == DecisionModelConfig.ProviderJev
                && decision.GetProperty("model").GetString() == "jev-test"
                && decision.GetProperty("probability").GetDouble() == 0.30
                && decision.GetProperty("threshold").GetDouble() == 0.5
                && decision.GetProperty("valueExpected").GetDouble() == 2.4
                && decision.GetProperty("blocker").GetString() == "private_dialogue"
                && decision.GetProperty("blockerProbabilities").GetProperty("private_dialogue").GetDouble() == 0.9
                && decision.GetProperty("passed").GetBoolean() == false
                && decision.TryGetProperty("latencyMs", out _) && !decision.TryGetProperty("failureKind", out _),
                "决策 JSON 保存量化诊断且不含失败字段");
        }

        // 决策模型通过（p == threshold 边界）：进入写话阶段；记忆仍然只进 LLM，不进决策模型。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            using (var scope = env.Services.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
                await scope.ServiceProvider.GetRequiredService<IGroupMemoryRepository>()
                    .SaveAsync("GROUP", "合成群记忆只给写话模型");
            }
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                DecisionPayloadResponse(0.50, 3.0, "none", 111, 33));
            env.Http.Handler = (_, _, _) => Task.FromResult(
                JsonReply("{\"line\":\"合成发言\",\"topic\":\"合成话题\",\"query\":\"\",\"image_note\":\"\",\"reason\":\"\"}", 200, 20));
            var window = DecisionWindow(env, "approved-1", "合成通过窗口");
            await RunDecisionWindowAsync(env, window);

            Require(env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 1,
                "决策模型达到阈值（p >= threshold）后调用一次写话模型");
            Require(!env.DecisionHttp.Requests[0].Body.Contains("合成群记忆只给写话模型"),
                "人设与群记忆不会发给决策模型");
            var llmBody = ParseJson(env.Http.Requests[0].Body);
            var systemPrompt = llmBody.GetProperty("messages")[0].GetProperty("content").GetString()!;
            var userPrompt = llmBody.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Require(systemPrompt.Contains("已经确认此刻适合插一句话")
                && systemPrompt.Contains("【你的身份与说话风格】")
                && !systemPrompt.Contains("该留空 line（不插话）的情形")
                && userPrompt.Contains("已经确认此刻适合接话") && userPrompt.Contains("合成群记忆只给写话模型"),
                "写话阶段使用写话专用系统提示词并继续注入人设与记忆");

            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && log.Line == "合成发言" && log.ShouldSpeak && log.SentMessageId is not null
                && log.DecisionSource == ProactiveDecisionSources.DecisionModel
                && log.DecisionProbability == 0.50 && log.DecisionThreshold == 0.5
                && log.DecisionPromptTokens == 111 && log.DecisionCompletionTokens == 33
                && log.PromptTokens == 200 && log.CompletionTokens == 20 && log.Model == "synthetic-model"
                && log.MemoryCount >= 1 && log.AiEvaluated == true,
                "写话成功留痕分别记录决策模型与写话模型用量");
            var decision = ParseJson(log.DecisionJson);
            Require(decision.GetProperty("passed").GetBoolean()
                && decision.GetProperty("valueExpected").GetDouble() == 3.0
                && decision.GetProperty("blocker").GetString() == "none",
                "通过时决策 JSON 标记 passed=true 并保留诊断");
        }

        // 写话阶段主动留空：安全阀生效，不发送。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.8));
            env.Http.Handler = (_, _, _) => Task.FromResult(
                JsonReply("{\"line\":\"\",\"reason\":\"写不好\",\"topic\":\"写话失败\"}", 120, 12));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "writer-declined-1"));
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome == ProactiveOutcomes.SkippedWriterDeclined && log.Line is null && !log.ShouldSpeak
                && log.Detail == "写话阶段主动留空" && log.Reason == "写不好"
                && log.DecisionSource == ProactiveDecisionSources.DecisionModel
                && ParseJson(log.DecisionJson).GetProperty("passed").GetBoolean()
                && env.Api.PassiveCalls == 0 && env.Api.ActiveCalls == 0 && env.Api.RichMessages.Count == 0
                && env.Http.Requests.Count == 1,
                "写话模型留空记为 skipped_writer_declined 并保留决策通过诊断");

            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{}"));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "bad-draft"));
            Require((await LastDecisionLogAsync(env)).Outcome == ProactiveOutcomes.SkippedAiUnparsable
                && env.Http.Requests.Count == 3, "缺失 line 的空对象走格式降级，仍失败时记为解析失败");
        }
    }

    private static async Task ProactiveDecisionFailureAsync()
    {
        // fallback_llm：决策模型 500 后退回原 LLM 判定。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5,
                DecisionConfig(onFailure: DecisionModelConfig.FailureFallbackLlm), triggerMode: 2);
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                JsonPayload(new { error = new { message = "synthetic upstream failure" } }, HttpStatusCode.InternalServerError));
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"reason\":\"LLM 判定不发言\"}", 180, 18));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "fallback-1"));

            Require(env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 1,
                "fallback_llm 在决策模型失败后调用原 LLM 判定");
            var llmSystem = ParseJson(env.Http.Requests[0].Body).GetProperty("messages")[0].GetProperty("content").GetString()!;
            Require(llmSystem.Contains("该留空 line（不插话）的情形") && !llmSystem.Contains("已经确认此刻适合插一句话"),
                "退回时使用原判定提示词而不是写话提示词");
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome == ProactiveOutcomes.SkippedAiDeclined && log.AiEvaluated == true
                && log.DecisionSource == ProactiveDecisionSources.LlmFallback
                && log.DecisionProbability is null && log.DecisionModel is null
                && log.PromptTokens == 180 && log.CompletionTokens == 18 && log.DecisionPromptTokens == 0
                && log.WindowSnapshotJson is not null && log.Reason == "LLM 判定不发言"
                && log.DetailVersion == ProactiveChatLogEntity.PrivacyGatedWindowVersion,
                "退回 LLM 的留痕标记 llm_fallback 与写话/判定用量");
            var decision = ParseJson(log.DecisionJson);
            Require(decision.GetProperty("source").GetString() == ProactiveDecisionSources.LlmFallback
                && decision.GetProperty("failureKind").GetString() == DecisionFailureKind.Server.ToString()
                && decision.GetProperty("failureDetail").GetString() == "HTTP 500"
                && decision.GetProperty("fallbackReason").GetString() == "server(http 500)"
                && !decision.TryGetProperty("passed", out _)
                && decision.GetProperty("threshold").GetDouble() == 0.5,
                "退回留痕保留失败类型、详情与退回原因");
        }

        // skip：决策模型 500 直接失败，不调用 LLM；仅发起过请求且群允许记录时保存窗口快照。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5,
                DecisionConfig(onFailure: DecisionModelConfig.FailureSkip), triggerMode: 2);
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                JsonPayload(new { error = new { message = "synthetic upstream failure" } }, HttpStatusCode.InternalServerError));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "skip-1"));
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome == ProactiveOutcomes.FailedDecisionCall && log.AiEvaluated == true
                && log.DecisionSource == ProactiveDecisionSources.DecisionModel
                && log.DecisionPromptTokens == 0 && log.PromptTokens == 0 && log.Line is null
                && log.WindowSnapshotJson is not null && env.Http.Requests.Count == 0
                && log.Detail!.Contains("server(http 500)") && !log.Detail.Contains("synthetic upstream failure"),
                "skip 策略下请求失败记 failed_decision_call 并保留窗口快照");
            Require(ParseJson(log.DecisionJson).GetProperty("failureKind").GetString() == DecisionFailureKind.Server.ToString(),
                "skip 失败留痕带失败类型");

            // 同一个群关掉记录窗口后，失败留痕不再保存观察窗口。
            using (var scope = env.Services.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                var group = (await repo.GetGroupConfigAsync("GROUP"))!;
                group.TriggerMode = 0;
                await repo.SaveGroupConfigAsync(group);
            }
            const string marker = "synthetic-private-message";
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                JsonPayload(new { error = new { message = $"{DecisionKey} {marker}" } }, HttpStatusCode.BadRequest));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "skip-2", marker));
            var second = await LastDecisionLogAsync(env);
            var stored = $"{second.Detail} {second.DecisionJson}";
            Require(!stored.Contains(DecisionKey) && !stored.Contains(marker), "错误回显不允许将密钥与窗口原文写入诊断");
            Require(second.Outcome == ProactiveOutcomes.FailedDecisionCall
                && second.WindowSnapshotJson is null && env.DecisionHttp.Requests.Count == 2,
                "不允许记录窗口的群在决策失败时不落窗口快照");
            Require(env.Http.Requests.Count == 0, "skip 策略失败不调用 LLM");
        }

        // skip + 未配置：不发请求、不计入今日决策、不落快照。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5,
                new DecisionModelConfig { OnFailure = DecisionModelConfig.FailureSkip }, triggerMode: 2);
            await RunDecisionWindowAsync(env, DecisionWindow(env, "skip-unconfigured"));
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome == ProactiveOutcomes.SkippedDecisionUnavailable && log.AiEvaluated == false
                && log.DecisionSource == ProactiveDecisionSources.DecisionModel
                && log.WindowSnapshotJson is null && env.DecisionHttp.Requests.Count == 0 && env.Http.Requests.Count == 0
                && log.Detail!.Contains("notconfigured")
                && ProactiveOutcomes.IsBeforeAi(log.Outcome),
                "未配置且 skip 时记 skipped_decision_unavailable，不计入模型评估");
            Require(ParseJson(log.DecisionJson).GetProperty("failureKind").GetString() == DecisionFailureKind.NotConfigured.ToString(),
                "未配置留痕带 NotConfigured 失败类型");
        }

        // fallback_llm + 未配置：退回 LLM 判定。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, new DecisionModelConfig());
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"line\":\"未配置降级发言\",\"topic\":\"降级\"}"));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "fallback-unconfigured"));
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && log.Line == "未配置降级发言" && log.DecisionSource == ProactiveDecisionSources.LlmFallback
                && log.DecisionJson is not null
                && ParseJson(log.DecisionJson).GetProperty("failureKind").GetString() == DecisionFailureKind.NotConfigured.ToString()
                && env.DecisionHttp.Requests.Count == 0 && env.Http.Requests.Count == 1,
                "未配置但策略为 fallback_llm 时退回 LLM 写话链路");
        }

        // 连续失败熔断：skip 记不可用且不发请求；切到 fallback_llm 后退回 LLM。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5,
                DecisionConfig(onFailure: DecisionModelConfig.FailureSkip), triggerMode: 2);
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                JsonPayload(new { error = new { message = "synthetic failure" } }, HttpStatusCode.InternalServerError));
            for (var i = 0; i < DecisionModelService.BreakerThreshold; i++)
            {
                await RunDecisionWindowAsync(env, DecisionWindow(env, $"breaker-fail-{i}"));
                var failedLog = await LastDecisionLogAsync(env);
                Require(failedLog.Outcome == ProactiveOutcomes.FailedDecisionCall,
                    $"熔断前的第 {i + 1} 次失败记为 failed_decision_call");
            }
            Require(env.DecisionHttp.Requests.Count == 3, "熔断前每次失败都真实发起请求");

            await RunDecisionWindowAsync(env, DecisionWindow(env, "breaker-open-skip"));
            var openLog = await LastDecisionLogAsync(env);
            Require(openLog.Outcome == ProactiveOutcomes.SkippedDecisionUnavailable && openLog.AiEvaluated == false
                && openLog.WindowSnapshotJson is null && env.DecisionHttp.Requests.Count == 3
                && ParseJson(openLog.DecisionJson).GetProperty("failureKind").GetString() == DecisionFailureKind.CircuitOpen.ToString(),
                "熔断中且 skip 策略不发请求、记 skipped_decision_unavailable");

            using (var scope = env.Services.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5,
                    DecisionConfig(onFailure: DecisionModelConfig.FailureFallbackLlm));
            }
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"line\":\"熔断降级发言\",\"topic\":\"熔断\"}"));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "breaker-open-fallback"));
            var fallbackLog = await LastDecisionLogAsync(env);
            Require(fallbackLog.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && fallbackLog.DecisionSource == ProactiveDecisionSources.LlmFallback
                && env.DecisionHttp.Requests.Count == 3 && env.Http.Requests.Count == 1
                && ParseJson(fallbackLog.DecisionJson).GetProperty("failureKind").GetString() == DecisionFailureKind.CircuitOpen.ToString()
                && ParseJson(fallbackLog.DecisionJson).GetProperty("fallbackReason").GetString() == "circuitopen",
                "熔断中且 fallback_llm 策略不请求决策模型，直接退回 LLM");
        }

        // 响应缺少 should_speak：按 InvalidResponse 走 fallback，且保留决策模型用量与模型名。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5,
                DecisionConfig(onFailure: DecisionModelConfig.FailureFallbackLlm));
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(JsonPayload(new
            {
                model = "jev-test",
                answers = new { value = new { type = "score", score = 2 } },
                usage = new { input_tokens = 10, output_tokens = 5 }
            }));
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"reason\":\"响应异常退回 LLM\"}", 190, 19));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "invalid-response"));
            var log = await LastDecisionLogAsync(env);
            var decision = ParseJson(log.DecisionJson);
            Require(log.Outcome == ProactiveOutcomes.SkippedAiDeclined
                && log.DecisionSource == ProactiveDecisionSources.LlmFallback
                && log.DecisionModel == "jev-test" && log.DecisionPromptTokens == 10 && log.DecisionCompletionTokens == 5
                && decision.GetProperty("failureKind").GetString() == DecisionFailureKind.InvalidResponse.ToString()
                && decision.GetProperty("failureDetail").GetString()!.Contains("should_speak")
                && env.Http.Requests.Count == 1,
                "缺少 should_speak 视为 InvalidResponse 并退回 LLM，保留失败前用量");
            for (var i = 2; i <= 4; i++)
                await RunDecisionWindowAsync(env, DecisionWindow(env, $"missing-{i}"));
            Require(env.DecisionHttp.Requests.Count == 3
                && ParseJson((await LastDecisionLogAsync(env)).DecisionJson).GetProperty("failureKind").GetString() == "CircuitOpen",
                "连续三次缺少主答案后必须熔断");
        }

        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(JsonPayload(new
            {
                answers = new { should_speak = new { type = "noul", noul = 0.10 }, value = (string?)null,
                    blocker = new { type = "unexpected" }, other = "unused" }
            }));
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("""{"line":"不应发出"}"""));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "optional-invalid"));
            Require((await LastDecisionLogAsync(env)).Outcome == ProactiveOutcomes.SkippedDecisionDeclined
                && env.Http.Requests.Count == 0, "可选诊断数据损坏不能导致已明确拒绝的窗口退回 LLM");
        }
    }

    private static async Task ProactiveDecisionWriterTimeoutAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.65, DecisionConfig());
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.89, input: 123, output: 45));
        env.Http.Handler = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("预期写话等待由生成期限取消");
        };

        var workflow = env.Services.GetRequiredService<ProactiveWorkflow>();
        AiCallScope.Configure(TimeSpan.FromSeconds(4));
        try
        {
            await workflow.RunAsync(DecisionWindow(env, "writer-timeout"), default);
        }
        finally { AiCallScope.Configure(default); }

        var log = await LastDecisionLogAsync(env);
        var decision = ParseJson(log.DecisionJson);
        Require(log.Outcome == ProactiveOutcomes.FailedAiCall && log.Detail == "AI 调用超时"
            && log.AiEvaluated == true && env.Api.PassiveCalls == 0 && env.Http.Requests.Count == 1
            && log.DecisionSource == ProactiveDecisionSources.DecisionModel && log.DecisionModel == "jev-test"
            && log.DecisionProbability == 0.89 && log.DecisionThreshold == 0.65
            && log.DecisionPromptTokens == 123 && log.DecisionCompletionTokens == 45
            && decision.GetProperty("passed").GetBoolean(),
            "写话超过生成期限时保留已完成的决策来源、概率、阈值和实际用量");
        using var scope = env.Services.CreateScope();
        var calls = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AiCallRecords.ToListAsync();
        Require(calls.Count == 2 && calls.Any(c => c.Stage == "write" && c.State == "timeout")
            && calls.Any(c => c.Stage == "decision" && c.State == "success"
                && c.PromptTokens == 123 && c.CompletionTokens == 45)
            && calls.Select(c => c.OperationId).Distinct().Count() == 1,
            "决策和写话超时的调用账本归入同一轮评估");
    }

    private static async Task ProactiveDecisionShadowAsync()
    {
        // 影子模式：决策模型只记录，不改变 LLM 判定与发送。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.6, DecisionConfig(), triggerMode: 2);
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                DecisionPayloadResponse(0.25, 1.2, "low_value", 77, 11));
            env.Http.Handler = (_, _, _) => Task.FromResult(
                JsonReply("{\"line\":\"影子仍发言\",\"topic\":\"影子话题\"}", 150, 15));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "shadow-1"));

            Require(env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 1,
                "影子模式同时调用决策模型和原 LLM 判定");
            var llmSystem = ParseJson(env.Http.Requests[0].Body).GetProperty("messages")[0].GetProperty("content").GetString()!;
            Require(llmSystem.Contains("该留空 line（不插话）的情形") && !llmSystem.Contains("已经确认此刻适合插一句话"),
                "影子模式仍使用原 LLM 判定提示词");
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && log.Line == "影子仍发言" && log.DecisionSource == ProactiveDecisionSources.Shadow
                && log.DecisionModel == "jev-test" && log.DecisionProbability == 0.25 && log.DecisionThreshold == 0.6
                && log.DecisionPromptTokens == 77 && log.DecisionCompletionTokens == 11
                && log.PromptTokens == 150 && log.CompletionTokens == 15 && log.AiEvaluated == true
                && log.WindowSnapshotJson is not null,
                "影子留痕同时记录决策模型诊断、LLM 结果与用量");
            var decision = ParseJson(log.DecisionJson);
            Require(decision.GetProperty("source").GetString() == ProactiveDecisionSources.Shadow
                && decision.GetProperty("passed").GetBoolean() == false
                && decision.GetProperty("valueExpected").GetDouble() == 1.2
                && decision.GetProperty("blocker").GetString() == "low_value",
                "影子决策 JSON 记录低于阈值的通过标记与诊断");
        }

        // 影子模式决策模型失败/响应异常，不阻塞 LLM 判定，也不受 skip 策略影响。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.5,
                DecisionConfig(onFailure: DecisionModelConfig.FailureSkip));
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                JsonPayload(new { error = new { message = "synthetic shadow failure" } }, HttpStatusCode.InternalServerError));
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"reason\":\"影子失败仍判定\"}", 170, 17));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "shadow-failure"));
            var log = await LastDecisionLogAsync(env);
            var decision = ParseJson(log.DecisionJson);
            Require(log.Outcome == ProactiveOutcomes.SkippedAiDeclined && log.DecisionSource == ProactiveDecisionSources.Shadow
                && log.PromptTokens == 170 && log.CompletionTokens == 17
                && decision.GetProperty("failureKind").GetString() == DecisionFailureKind.Server.ToString()
                && decision.GetProperty("failureDetail").GetString() == "HTTP 500"
                && !decision.TryGetProperty("passed", out _) && env.Http.Requests.Count == 1,
                "影子模式决策模型失败不影响 LLM 判定，失败信息写入决策 JSON");
            await RunDecisionWindowAsync(env, DecisionWindow(env, "shadow-failure-2"));
            Require((await LastDecisionLogAsync(env)).Outcome == ProactiveOutcomes.SkippedAiDeclined
                && env.Http.Requests.Count == 2, "影子失败不影响后续评估");
        }

        // 慢影子请求保持阻塞，验证投递及队列都能先结束，随后只补写同一条留痕。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.5,
                DecisionConfig(timeoutSeconds: DecisionModelConfig.CeilingTimeoutSeconds));
            var shadowStarted = Signal();
            var release = Signal();
            var backfilled = Signal();
            var notifications = 0;
            env.Notifications.OnProactiveEvaluated = () =>
            {
                if (Interlocked.Increment(ref notifications) == 2) backfilled.TrySetResult();
            };
            env.DecisionHttp.Handler = async (_, _, ct) =>
            {
                shadowStarted.TrySetResult();
                await release.Task.WaitAsync(ct);
                return DecisionPayloadResponse(0.20);
            };
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("""{"line":"影子不挡投递"}"""));
            var work = RunDecisionWindowAsync(env, DecisionWindow(env, "slow-shadow"));
            try
            {
                await shadowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await work.WaitAsync(TimeSpan.FromSeconds(10));
                var first = await LastDecisionLogAsync(env);
                Require(first.Outcome == ProactiveOutcomes.SentPassive && first.DecisionProbability == null
                    && !backfilled.Task.IsCompleted,
                    "影子未完成时应正常发送，且不阻塞队列");
            }
            finally { release.TrySetResult(); }
            // 补记通知发生在提交之后。等通知再读库，避免轮询连接争抢 SQLite 写入。
            await backfilled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var scope = env.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.ProactiveChatLogs.SingleAsync();
            Require(saved.DecisionProbability == 0.2 && saved.Outcome == ProactiveOutcomes.SentPassive
                && saved.DecisionPromptTokens == 123 && saved.Line == "影子不挡投递", "影子补记不改变正式投递");
            var calls = await db.AiCallRecords.ToListAsync();
            Require(calls.Count == 2 && calls.Any(c => c.Stage == "shadow") && calls.Any(c => c.Stage == "judge")
                && calls.Select(c => c.OperationId).Distinct().Count() == 1, "影子与判定共享操作 ID，独立记录调用阶段");
        }

        // 影子模式未配置：LLM 照常判定，留痕记录 NotConfigured。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.5, new DecisionModelConfig());
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"line\":\"未配置影子仍发言\",\"topic\":\"影子\"}"));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "shadow-unconfigured"));
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && log.DecisionSource == ProactiveDecisionSources.Shadow
                && ParseJson(log.DecisionJson).GetProperty("failureKind").GetString() == DecisionFailureKind.NotConfigured.ToString()
                && env.DecisionHttp.Requests.Count == 0 && env.Http.Requests.Count == 1,
                "影子模式未配置时仍执行原 LLM 判定并记录 NotConfigured");
        }
    }

    private static async Task ProactiveDecisionImageInputAsync()
    {
        // 关闭开关：不解析图片，请求保持纯文本 hasImage 与无图说明。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            var imageCalls = 0;
            env.Images.Handler = (url, _) =>
            {
                Interlocked.Increment(ref imageCalls);
                return Task.FromResult<AiResolvedImage?>(new AiResolvedImage("image/png", DecisionPngBytes, url));
            };
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.2));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "img-off-1", "合成带图消息", withImage: true));
            var body = ParseJson(env.DecisionHttp.Requests[0].Body);
            var state = body.GetProperty("state");
            Require(imageCalls == 0 && !body.TryGetProperty("images", out _)
                && !state.GetProperty("window")[0].TryGetProperty("imageIndexes", out _)
                && state.GetProperty("window")[0].GetProperty("hasImage").GetBoolean()
                && state.GetProperty("note").GetString() == ProactiveDecisionStateBuilder.StateNote,
                "图片输入关闭时不解析图片，请求保持纯文本 hasImage 与无图说明");
        }

        // 开启开关：解析窗口图片、映射编号、失效图片跳过，留痕只记数量。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5,
                DecisionConfig(includeImages: true, onFailure: DecisionModelConfig.FailureSkip), triggerMode: 2);
            var resolvedUrls = new List<string>();
            env.Images.Handler = (url, _) =>
            {
                lock (resolvedUrls) resolvedUrls.Add(url);
                return Task.FromResult<AiResolvedImage?>(url.EndsWith("/bad.png", StringComparison.Ordinal)
                    ? null : new AiResolvedImage("image/png", DecisionPngBytes, url));
            };
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                DecisionPayloadResponse(0.20, 2.0, "low_value", 140, 25));
            var at = env.Clock.GetUtcNow().UtcDateTime;
            var window = new ProactiveWindow
            {
                GroupId = "GROUP",
                Messages =
                [
                    new ObservedMessage("群友甲", "第一条带图", "img-1", at.AddSeconds(-15),
                        ["https://img.example.invalid/one.png"]),
                    new ObservedMessage("群友乙", "失效图片", "img-2", at.AddSeconds(-10),
                        ["https://img.example.invalid/bad.png"]),
                    new ObservedMessage("群友丙", "第二张带图", "img-3", at.AddSeconds(-5),
                        ["https://img.example.invalid/two.png"])
                ],
                LastMessageId = "img-3",
                LastMessageUtcAt = at.AddSeconds(-5)
            };
            await RunDecisionWindowAsync(env, window);
            var body = ParseJson(env.DecisionHttp.Requests[0].Body);
            var images = body.GetProperty("images");
            var dataUrl = $"data:image/png;base64,{Convert.ToBase64String(DecisionPngBytes)}";
            Require(env.DecisionHttp.Requests.Count == 1 && resolvedUrls.Count == 3
                && images.GetArrayLength() == 2
                && images[0].GetString() == dataUrl && images[1].GetString() == dataUrl
                && !env.DecisionHttp.Requests[0].Body.Contains("img.example.invalid"),
                "图片输入开启后仅发送可解析的窗口图片 data URL，且不泄露原图地址");
            var state = body.GetProperty("state");
            var messages = state.GetProperty("window");
            Require(state.GetProperty("note").GetString() == ProactiveDecisionStateBuilder.StateNoteWithImages
                && messages[0].GetProperty("imageIndexes")[0].GetInt32() == 1
                && !messages[1].TryGetProperty("imageIndexes", out _)
                && messages[1].GetProperty("hasImage").GetBoolean()
                && messages[2].GetProperty("imageIndexes")[0].GetInt32() == 2
                && body.GetProperty("questions").GetProperty("should_speak").GetProperty("instructions").GetString()!
                    .Contains("imageIndexes"),
                "开启图片输入后状态把图片编号映射到消息并切换看图说明与问题集");
            var log = await LastDecisionLogAsync(env);
            var decision = ParseJson(log.DecisionJson);
            Require(log.Outcome == ProactiveOutcomes.SkippedDecisionDeclined && log.ImageCount == 2
                && decision.GetProperty("images").GetInt32() == 2
                && !log.DecisionJson!.Contains("data:image") && !log.DecisionJson.Contains("img.example.invalid"),
                "决策留痕只记录图片数量，不保存图片内容或来源地址");
        }

        // 最多 4 张：群级附图张数调大时也按协议上限截断到最近 4 张。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            using (var scope = env.Services.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5,
                    DecisionConfig(includeImages: true));
                var group = (await repo.GetGroupConfigAsync("GROUP"))!;
                group.ProactiveOverrides = new ProactiveOverrides { MaxAttachedImages = 10 };
                await repo.SaveGroupConfigAsync(group);
            }
            var resolveCount = 0;
            env.Images.Handler = (url, _) =>
            {
                Interlocked.Increment(ref resolveCount);
                return Task.FromResult<AiResolvedImage?>(new AiResolvedImage("image/png", DecisionPngBytes, url));
            };
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.20));
            var at = env.Clock.GetUtcNow().UtcDateTime;
            var messages = Enumerable.Range(1, 5)
                .Select(i => new ObservedMessage($"群友{i}", $"带图{i}", $"img-limit-{i}",
                    at.AddSeconds(-30 + i * 5), [$"https://img.example.invalid/{i}.png"])).ToList();
            var window = new ProactiveWindow
            {
                GroupId = "GROUP", Messages = messages,
                LastMessageId = "img-limit-5", LastMessageUtcAt = at.AddSeconds(-5)
            };
            await RunDecisionWindowAsync(env, window);
            var body = ParseJson(env.DecisionHttp.Requests[0].Body);
            var stateMessages = body.GetProperty("state").GetProperty("window");
            Require(resolveCount == 4 && body.GetProperty("images").GetArrayLength() == 4
                && !stateMessages[0].TryGetProperty("imageIndexes", out _)
                && stateMessages[1].GetProperty("imageIndexes")[0].GetInt32() == 1
                && stateMessages[4].GetProperty("imageIndexes")[0].GetInt32() == 4,
                "决策图片按协议与附图预算取最近 4 张，旧消息只保留 hasImage");
        }

        // 影子对照同样遵循图片开关。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.5,
                DecisionConfig(includeImages: true), triggerMode: 2);
            env.Images.Handler = (url, _) =>
                Task.FromResult<AiResolvedImage?>(new AiResolvedImage("image/png", DecisionPngBytes, url));
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                DecisionPayloadResponse(0.25, 1.0, "low_value", 77, 11));
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"line\":\"影子带图仍发言\",\"topic\":\"影子\"}"));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "shadow-img-1", "带图影子消息", withImage: true));
            var body = ParseJson(env.DecisionHttp.Requests[0].Body);
            var log = await LastDecisionLogAsync(env);
            Require(env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 1
                && body.GetProperty("images").GetArrayLength() == 1
                && body.GetProperty("state").GetProperty("note").GetString() == ProactiveDecisionStateBuilder.StateNoteWithImages
                && log.DecisionSource == ProactiveDecisionSources.Shadow
                && ParseJson(log.DecisionJson).GetProperty("images").GetInt32() == 1,
                "影子对照同样按开关附带图片并记录决策图片数量");
        }
    }

    private static async Task ProactiveDecisionGroupOverrideAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using (var scope = env.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
            var group = (await repo.GetGroupConfigAsync("GROUP"))!;
            group.ProactiveOverrides = new ProactiveOverrides
            {
                DecisionPath = DecisionModelConfig.PathDecisionModel,
                DecisionThreshold = 0.90,
                Liveliness = ProactiveChatConfig.LivelinessEager
            };
            await repo.SaveGroupConfigAsync(group);
        }
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.60));
        await RunDecisionWindowAsync(env, DecisionWindow(env, "override-threshold"));
        var log = await LastDecisionLogAsync(env);
        Require(log.Outcome == ProactiveOutcomes.SkippedDecisionDeclined && log.DecisionThreshold == 0.90
            && log.DecisionProbability == 0.60 && log.Reason!.Contains("p=0.60 < 0.90")
            && ParseJson(env.DecisionHttp.Requests[0].Body).GetProperty("questions").GetProperty("should_speak")
                .GetProperty("instructions").GetString()!.Contains(ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessEager)),
            "群级阈值与发言倾向覆盖影响决策模型闸门");
        Require(env.Http.Requests.Count == 0, "群级阈值拦截时未调用 LLM");

        // 群级覆盖把通路切回 llm：全局仍配置 decision_model 也不应调用决策模型。
        using (var scope = env.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            var group = (await repo.GetGroupConfigAsync("GROUP"))!;
            group.ProactiveOverrides = new ProactiveOverrides
            {
                DecisionPath = DecisionModelConfig.PathLlm, DecisionThreshold = null
            };
            await repo.SaveGroupConfigAsync(group);
        }
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"line\":\"群级切回LLM\",\"topic\":\"覆盖\"}"));
        await RunDecisionWindowAsync(env, DecisionWindow(env, "override-llm"));
        log = await LastDecisionLogAsync(env);
        Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
            && log.Line == "群级切回LLM" && log.DecisionSource == ProactiveDecisionSources.LlmJudge
            && log.DecisionJson is null && log.DecisionProbability is null && log.DecisionThreshold is null
            && env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 1,
            "群级覆盖 DecisionPath=llm 时走原 LLM 判定且不调用决策模型");

        // 群级覆盖切到 shadow：LLM 判决定结果，决策模型只留痕。
        using (var scope = env.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            var group = (await repo.GetGroupConfigAsync("GROUP"))!;
            group.ProactiveOverrides = new ProactiveOverrides { DecisionPath = DecisionModelConfig.PathShadow };
            await repo.SaveGroupConfigAsync(group);
        }
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.40));
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("{\"line\":\"群级影子发言\",\"topic\":\"影子\"}"));
        env.Clock.Advance(TimeSpan.FromMinutes(46));
        await RunDecisionWindowAsync(env, DecisionWindow(env, "override-shadow"));
        log = await LastDecisionLogAsync(env);
        Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
            && log.DecisionSource == ProactiveDecisionSources.Shadow
            && env.DecisionHttp.Requests.Count == 2 && env.Http.Requests.Count == 2,
            "群级覆盖 DecisionPath=shadow 时同时运行两者并由 LLM 决定结果");
    }

    private static async Task ProactiveDecisionControllerAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var observe = new ProactiveObserveService(env.Clock);
        var controller = new ProactiveController(db, repo,
            scope.ServiceProvider.GetRequiredService<IActiveMessageService>(), observe, new BoundaryGateway(), null!);

        var initial = OkPayload(await controller.GetDecisionModel(default));
        Require(initial.GetProperty("Path").GetString() == DecisionModelConfig.PathLlm
            && initial.GetProperty("Threshold").GetDouble() == DecisionModelConfig.DefaultThreshold
            && initial.GetProperty("Revision").GetString() == ""
            && initial.GetProperty("Provider").GetString() == DecisionModelConfig.ProviderJev
            && initial.GetProperty("Endpoint").GetString() == ""
            && initial.GetProperty("ApiKey").GetString() == ""
            && initial.GetProperty("Model").GetString() == "typesafe/jev-latest"
            && initial.GetProperty("TimeoutSeconds").GetInt32() == DecisionModelConfig.DefaultTimeoutSeconds
            && initial.GetProperty("OnFailure").GetString() == DecisionModelConfig.FailureFallbackLlm
            && initial.GetProperty("IncludeImages").ValueKind == JsonValueKind.False
            && initial.GetProperty("Configured").GetBoolean() == false,
            "决策模型面板默认值读取为 llm / 0.5 / 未配置连接 / 图片输入关闭");
        var defaultConfig = OkPayload((await controller.GetConfig(default)).Result!);
        Require(defaultConfig.GetProperty("DecisionPath").GetString() == DecisionModelConfig.PathLlm
            && defaultConfig.GetProperty("DecisionThreshold").GetDouble() == DecisionModelConfig.DefaultThreshold,
            "全局配置接口返回决策通路与阈值");

        var savedResponse = await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel,
            Threshold = 0.65,
            Provider = DecisionModelConfig.ProviderJev,
            Endpoint = DecisionEndpoint,
            ApiKey = DecisionKey,
            Model = "typesafe/jev-latest",
            TimeoutSeconds = 4,
            OnFailure = DecisionModelConfig.FailureSkip,
            IncludeImages = true
        });
        Require(savedResponse is OkObjectResult, "完整决策模型配置保存成功");
        var savedView = OkPayload(savedResponse);
        var savedConfig = savedView.GetProperty("Config");
        Require(savedConfig.GetProperty("Path").GetString() == DecisionModelConfig.PathDecisionModel
            && savedConfig.GetProperty("Threshold").GetDouble() == 0.65
            && !string.IsNullOrEmpty(savedConfig.GetProperty("Revision").GetString())
            && savedConfig.GetProperty("ApiKey").GetString() == AiConnectionStore.SecretMask
            && !savedView.ToString().Contains(DecisionKey)
            && savedConfig.GetProperty("Configured").GetBoolean()
            && savedConfig.GetProperty("TimeoutSeconds").GetInt32() == 4
            && savedConfig.GetProperty("OnFailure").GetString() == DecisionModelConfig.FailureSkip
            && savedConfig.GetProperty("IncludeImages").GetBoolean(),
            "保存后密钥只回完整掩码，其他字段与归一化结果返回");
        var stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionPath == DecisionModelConfig.PathDecisionModel && stored.DecisionThreshold == 0.65
            && stored.DecisionModel.ApiKey == DecisionKey && stored.DecisionModel.Endpoint == DecisionEndpoint
            && stored.DecisionModel.OnFailure == DecisionModelConfig.FailureSkip && stored.DecisionModel.IncludeImages,
            "决策模型连接与通路阈值落库");
        var configView = OkPayload((await controller.GetConfig(default)).Result!);
        Require(configView.GetProperty("DecisionPath").GetString() == DecisionModelConfig.PathDecisionModel
            && configView.GetProperty("DecisionThreshold").GetDouble() == 0.65,
            "全局配置接口反映新决策通路与阈值");

        // 旧前端全量保存不带新字段：保持已存通路/阈值/连接不变。
        var legacySave = await controller.UpdateConfig(new ProactiveController.ProactiveConfigDto
        {
            UpdatedAt = stored.UpdatedAt,
            Enabled = true, QuietStartHour = 0, QuietEndHour = 0
        }, default);
        Require(legacySave.Result is OkObjectResult, "旧客户端全量保存全局配置成功");
        stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionPath == DecisionModelConfig.PathDecisionModel && stored.DecisionThreshold == 0.65
            && stored.DecisionModel.ApiKey == DecisionKey && stored.DecisionModel.Endpoint == DecisionEndpoint,
            "全量保存全局配置不会清空决策通路、阈值或已存密钥");
        var maskedAfterLegacy = OkPayload(await controller.GetDecisionModel(default));
        Require(maskedAfterLegacy.GetProperty("ApiKey").GetString() == AiConnectionStore.SecretMask
            && maskedAfterLegacy.GetProperty("Configured").GetBoolean(),
            "全量保存后决策模型仍显示已保存掩码与可用状态");

        var invalidPathSave = await controller.UpdateConfig(new ProactiveController.ProactiveConfigDto
        {
            Enabled = true, QuietStartHour = 0, QuietEndHour = 0, DecisionPath = "bogus"
        }, default);
        Require(invalidPathSave.Result is BadRequestObjectResult, "非法决策通路保存被拒绝");
        stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionPath == DecisionModelConfig.PathDecisionModel, "非法通路拒绝后不改变已保存值");
        var clampedSave = await controller.UpdateConfig(new ProactiveController.ProactiveConfigDto
        {
            UpdatedAt = stored.UpdatedAt,
            Enabled = true, QuietStartHour = 0, QuietEndHour = 0,
            DecisionPath = DecisionModelConfig.PathShadow, DecisionThreshold = 1.5
        }, default);
        Require(clampedSave.Result is OkObjectResult, "合法通路与超界阈值保存成功");
        stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionPath == DecisionModelConfig.PathShadow && stored.DecisionThreshold == DecisionModelConfig.MaxThreshold,
            "配置接口阈值被钳制到上限");

        // 同源改路径 + 掩码/空 Key 沿用已保存密钥；跨源必须重新填写。
        var pathChangedEndpoint = "https://decision.example.invalid/api/v1/decisions/v2";
        Require(await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Provider = DecisionModelConfig.ProviderJev, Endpoint = pathChangedEndpoint,
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-latest",
            TimeoutSeconds = 4, OnFailure = DecisionModelConfig.FailureSkip
        }) is OkObjectResult, "同源改路径并提交掩码、省略通路阈值也可保存连接");
        stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionPath == DecisionModelConfig.PathShadow
            && stored.DecisionThreshold == DecisionModelConfig.MaxThreshold
            && stored.DecisionModel.Endpoint == pathChangedEndpoint,
            "只保存连接时默认保留已保存的通路与阈值");
        using (var revealScope = env.Services.CreateScope())
        {
            var revealController = new ProactiveController(revealScope.ServiceProvider.GetRequiredService<AppDbContext>(),
                revealScope.ServiceProvider.GetRequiredService<IConfigRepository>(),
                revealScope.ServiceProvider.GetRequiredService<IActiveMessageService>(),
                observe, new BoundaryGateway(), null!);
            var revealed = await revealController.RevealDecisionModelKey(default);
            Require(revealed.Result is OkObjectResult okReveal && ((RevealedSecretDto)okReveal.Value!).Value == DecisionKey,
                "同源改路径后沿用原密钥，小眼睛可显式查看");
            Require(await SaveCurrentDecisionModelAsync(revealController, new ProactiveController.DecisionModelDto
            {
                Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.65,
                Provider = DecisionModelConfig.ProviderJev, Endpoint = "https://decision.example.invalid/api/v1/decisions/v3",
                ApiKey = "", Model = "typesafe/jev-latest",
                TimeoutSeconds = 4, OnFailure = DecisionModelConfig.FailureSkip
            }) is OkObjectResult, "同源改路径并留空 Key 可保存");
            var stillSaved = await repo.GetProactiveConfigAsync();
            Require(stillSaved.DecisionModel.ApiKey == DecisionKey, "留空 Key 沿用已保存密钥");
        }
        Require(await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.65,
            Provider = DecisionModelConfig.ProviderJev, Endpoint = "https://other.example.invalid/api/v1/decisions",
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-latest",
            TimeoutSeconds = 4, OnFailure = DecisionModelConfig.FailureSkip
        }) is BadRequestObjectResult, "跨源地址配合掩码 Key 被拒绝，必须重新填写");
        Require(await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.65,
            Provider = DecisionModelConfig.ProviderJev, Endpoint = "https://other.example.invalid/api/v1/decisions",
            ApiKey = "", Model = "typesafe/jev-latest",
            TimeoutSeconds = 4, OnFailure = DecisionModelConfig.FailureSkip
        }) is BadRequestObjectResult, "跨源地址留空 Key 也被拒绝");
        Require(await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.65,
            Provider = DecisionModelConfig.ProviderJev, Endpoint = DecisionEndpoint,
            ApiKey = "synthetic-rotated-key", Model = "typesafe/jev-latest",
            TimeoutSeconds = 4, OnFailure = DecisionModelConfig.FailureSkip
        }) is OkObjectResult, "提交新 Key 可轮换密钥");
        stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionModel.ApiKey == "synthetic-rotated-key", "轮换后的新密钥落库");

        async Task RequireDecisionModelRejected(ProactiveController.DecisionModelDto dto, string label)
        {
            Require(await SaveCurrentDecisionModelAsync(controller, dto) is BadRequestObjectResult,
                $"非法决策配置被拒绝：{label}");
        }
        await RequireDecisionModelRejected(new() { Path = "bogus", Provider = "jev", Endpoint = DecisionEndpoint,
            ApiKey = DecisionKey, Model = "m" }, "未知通路");
        await RequireDecisionModelRejected(new() { Path = DecisionModelConfig.PathLlm, Provider = "openai",
            Endpoint = DecisionEndpoint, ApiKey = DecisionKey, Model = "m" }, "未知 provider");
        await RequireDecisionModelRejected(new() { Path = DecisionModelConfig.PathLlm, Provider = "jev",
            Endpoint = DecisionEndpoint, ApiKey = DecisionKey, Model = "m", OnFailure = "explode" }, "未知失败策略");
        await RequireDecisionModelRejected(new() { Path = DecisionModelConfig.PathLlm, Provider = "jev",
            Endpoint = "ftp://decision.example.invalid/decisions", ApiKey = DecisionKey, Model = "m" }, "非 http 端点");
        await RequireDecisionModelRejected(new() { Path = DecisionModelConfig.PathLlm, Provider = "jev",
            Endpoint = DecisionEndpoint, ApiKey = DecisionKey, Model = " " }, "空模型名");
        await RequireDecisionModelRejected(new() { Path = DecisionModelConfig.PathDecisionModel, Provider = "jev",
            Endpoint = "", ApiKey = "", Model = "typesafe/jev-latest" }, "启用决策模型但连接不完整");

        // LLM 通路下允许清空连接和密钥。
        var clearResult = await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathLlm, Threshold = 0.5, Provider = DecisionModelConfig.ProviderJev,
            Endpoint = "", ApiKey = "", Model = "", TimeoutSeconds = 5,
            OnFailure = DecisionModelConfig.FailureFallbackLlm
        });
        Require(clearResult is OkObjectResult, "留在 llm 通路时允许清空决策模型连接");
        stored = await repo.GetProactiveConfigAsync();
        Require(stored.DecisionPath == DecisionModelConfig.PathLlm && stored.DecisionModel.ApiKey == ""
            && stored.DecisionModel.Endpoint == "" && !stored.DecisionModel.IsConfigured
            && !stored.DecisionModel.IncludeImages,
            "清空后决策模型连接恢复未配置状态并关闭图片输入");
        var noKeyReveal = await controller.RevealDecisionModelKey(default);
        Require(noKeyReveal.Result is NotFoundObjectResult, "未保存密钥时查看接口返回 404");
    }

    private static async Task ProactiveDecisionSaveConflictAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.65, DecisionConfig(includeImages: true));
        using var firstScope = env.Services.CreateScope();
        using var secondScope = env.Services.CreateScope();

        ProactiveController CreateController(IServiceProvider provider) => new(
            provider.GetRequiredService<AppDbContext>(), provider.GetRequiredService<IConfigRepository>(),
            provider.GetRequiredService<IActiveMessageService>(), new ProactiveObserveService(env.Clock),
            new BoundaryGateway(), null!);

        var first = CreateController(firstScope.ServiceProvider);
        var second = CreateController(secondScope.ServiceProvider);
        var firstView = await ReadDecisionModelAsync(first);
        var staleView = await ReadDecisionModelAsync(second);
        Require(firstView.Revision == staleView.Revision && staleView.IncludeImages == true,
            "两个页面从同一版本开始编辑");

        firstView.IncludeImages = false;
        Require(await first.UpdateDecisionModel(firstView, default) is OkObjectResult, "第一个页面关闭图片输入");
        staleView.TimeoutSeconds = 8;
        Require(await second.UpdateDecisionModel(staleView, default) is ConflictObjectResult,
            "旧页面只改超时也会被拒绝，避免重新开启图片输入");
        staleView.Revision = null;
        Require(await second.UpdateDecisionModel(staleView, default) is ConflictObjectResult,
            "缺少版本的整表保存同样无法覆盖当前连接");

        var freshView = await ReadDecisionModelAsync(second);
        Require(freshView.Revision != firstView.Revision && freshView.IncludeImages == false && freshView.TimeoutSeconds == 5,
            "只有第一次保存生效，且返回新的连接版本");
        freshView.TimeoutSeconds = 8;
        freshView.IncludeImages = null;
        freshView.Path = null;
        freshView.Threshold = null;
        Require(await second.UpdateDecisionModel(freshView, default) is OkObjectResult, "重新读取后可以保存超时");
        var saved = await ReadDecisionModelAsync(first);
        Require(saved.IncludeImages == false && saved.TimeoutSeconds == 8
            && saved.Path == DecisionModelConfig.PathShadow && saved.Threshold == 0.65
            && saved.ApiKey == AiConnectionStore.SecretMask,
            "更新超时保留图片开关、参数页设置和密钥");

        var concurrentView = await ReadDecisionModelAsync(second);
        saved.TimeoutSeconds = 9;
        concurrentView.TimeoutSeconds = 10;
        var results = await Task.WhenAll(Task.Run(() => first.UpdateDecisionModel(saved, default)),
            Task.Run(() => second.UpdateDecisionModel(concurrentView, default)));
        Require(results.Count(result => result is OkObjectResult) == 1
            && results.Count(result => result is ConflictObjectResult) == 1,
            "使用同一版本并发保存时，写事务只允许一个请求成功");
    }

    private static async Task ProactiveDecisionControllerProbeAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var observe = new ProactiveObserveService(env.Clock);
        var controller = new ProactiveController(db, repo,
            scope.ServiceProvider.GetRequiredService<IActiveMessageService>(), observe, new BoundaryGateway(), null!);
        var decisionService = env.Services.GetRequiredService<DecisionModelService>();
        await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.70,
            DecisionConfig(onFailure: DecisionModelConfig.FailureSkip));

        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            DecisionPayloadResponse(0.80, 2.6, "none", 91, 17));
        var formDto = new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.5,
            Provider = DecisionModelConfig.ProviderJev, Endpoint = DecisionEndpoint,
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-latest",
            TimeoutSeconds = 5, OnFailure = DecisionModelConfig.FailureSkip
        };
        var probe = OkPayload(await controller.TestDecisionModel(formDto, decisionService, default));
        Require(probe.GetProperty("ok").GetBoolean()
            && probe.GetProperty("model").GetString() == "jev-test"
            && probe.GetProperty("probability").GetDouble() == 0.80
            && probe.GetProperty("threshold").GetDouble() == 0.5
            && probe.GetProperty("wouldSpeak").GetBoolean()
            && probe.GetProperty("valueExpected").GetDouble() == 2.6
            && probe.GetProperty("blocker").GetString() == "none"
            && probe.GetProperty("blockerLabel").ValueKind == JsonValueKind.Null
            && probe.GetProperty("inputTokens").GetInt32() == 91
            && probe.GetProperty("outputTokens").GetInt32() == 17
            && probe.TryGetProperty("latencyMs", out _),
            "测试决策模型返回概率、表单阈值预览、诊断、耗时与用量");
        Require(await db.AiCallRecords.AnyAsync(c => c.Transport == "jev" && c.Stage == "probe"
            && c.PromptTokens == 91 && c.CompletionTokens == 17), "面板决策探测记入实际调用总账");
        var probeRequest = ParseJson(env.DecisionHttp.Requests[0].Body);
        Require(probeRequest.GetProperty("state").GetProperty("window").GetArrayLength() == 2
            && probeRequest.GetProperty("questions").GetProperty("should_speak").GetProperty("type").GetString() == "noul"
            && env.DecisionHttp.Requests[0].Authorization == $"Bearer {DecisionKey}",
            "测试决策模型发送合成状态与真实 v2 问题集，并使用已保存密钥");
        var savedAfterProbe = await repo.GetProactiveConfigAsync();
        Require(savedAfterProbe.DecisionThreshold == 0.70 && savedAfterProbe.DecisionPath == DecisionModelConfig.PathDecisionModel,
            "测试只预览表单阈值，不改动已保存通路口径");
        Require(savedAfterProbe.DecisionModel.VerifiedAt is not null,
            "测试目标与已保存配置一致时记录验证时间");
        var verifiedView = OkPayload(await controller.GetDecisionModel(default));
        Require(verifiedView.GetProperty("VerifiedAt").ValueKind == JsonValueKind.String
            && verifiedView.GetProperty("ApiKey").GetString() == AiConnectionStore.SecretMask,
            "验证时间可回读，密钥仍保持掩码");

        // 未保存的实验目标不写 VerifiedAt。
        using (var resetScope = env.Services.CreateScope())
        {
            var resetRepo = resetScope.ServiceProvider.GetRequiredService<IConfigRepository>();
            await resetRepo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.70,
                DecisionConfig(onFailure: DecisionModelConfig.FailureSkip));
        }
        db.ChangeTracker.Clear();
        var unsaved = await controller.TestDecisionModel(new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.70,
            Provider = DecisionModelConfig.ProviderJev, Endpoint = DecisionEndpoint,
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-other",
            TimeoutSeconds = 5, OnFailure = DecisionModelConfig.FailureSkip
        }, decisionService, default);
        Require(unsaved is OkObjectResult && (await repo.GetProactiveConfigAsync()).DecisionModel.VerifiedAt is null,
            "测试未保存的模型目标成功但不污染已保存验证时间");

        // 上游失败：返回 ok=false 与归类信息，不返回 500。
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            JsonPayload(new { error = new { message = "synthetic bad key" } }, HttpStatusCode.Unauthorized));
        var failedProbe = OkPayload(await controller.TestDecisionModel(formDto, decisionService, default));
        Require(!failedProbe.GetProperty("ok").GetBoolean()
            && failedProbe.GetProperty("failureKind").GetString() == DecisionFailureKind.Auth.ToString()
            && failedProbe.GetProperty("httpStatus").GetInt32() == 401
            && !failedProbe.GetProperty("error").GetString()!.Contains("synthetic bad key"),
            "测试上游失败返回 ok=false、失败归类与状态码");

        // 正常调用连续失败触发熔断，测试入口仍可绕过熔断探测恢复。
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            JsonPayload(new { error = new { message = "synthetic failure" } }, HttpStatusCode.InternalServerError));
        var request = new DecisionRequest(
            new ProactiveDecisionState("2026-10-23 12:15（北京时间）", ProactiveDecisionStateBuilder.StateNote, [], []),
            ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessNormal));
        var liveConfig = (await repo.GetProactiveConfigAsync()).DecisionModel;
        for (var i = 0; i < DecisionModelService.BreakerThreshold; i++)
            await decisionService.DecideAsync(liveConfig, request);
        Require((await decisionService.DecideAsync(liveConfig, request)).Failure?.Kind == DecisionFailureKind.CircuitOpen,
            "正常调用连续失败进入熔断");
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.75));
        var probeRequestsBefore = env.DecisionHttp.Requests.Count;
        var recoveredProbe = OkPayload(await controller.TestDecisionModel(formDto, decisionService, default));
        Require(recoveredProbe.GetProperty("ok").GetBoolean()
            && env.DecisionHttp.Requests.Count == probeRequestsBefore + 1,
            "面板测试入口绕过熔断实际发出探测请求");
        Require((await decisionService.DecideAsync(liveConfig, request)).Failure?.Kind == DecisionFailureKind.CircuitOpen,
            "面板测试成功不改变熔断状态");
        Require(await controller.TestDecisionModel(new ProactiveController.DecisionModelDto
        {
            Path = "bogus", Endpoint = DecisionEndpoint, ApiKey = DecisionKey, Model = "m"
        }, decisionService, default) is BadRequestObjectResult, "测试接口同样校验非法配置");

        // 协议响应非法：ok=false + InvalidResponse。
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(JsonPayload(new { answers = new { } }));
        var invalidProbe = OkPayload(await controller.TestDecisionModel(formDto, decisionService, default));
        Require(!invalidProbe.GetProperty("ok").GetBoolean()
            && invalidProbe.GetProperty("failureKind").GetString() == DecisionFailureKind.InvalidResponse.ToString(),
            "测试接口对缺少 should_speak 的响应返回 InvalidResponse");

        var newer = DecisionConfig("https://new.example.invalid/decisions", "new-synthetic-key", "new-model");
        env.DecisionHttp.Handler = async (_, _, _) =>
        {
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathLlm, 0.85, newer);
            return DecisionPayloadResponse(0.8);
        };
        await controller.TestDecisionModel(formDto, decisionService, default);
        db.ChangeTracker.Clear();
        var latest = await repo.GetProactiveConfigAsync();
        Require((latest.DecisionModel with { Revision = newer.Revision }) == newer
            && latest.DecisionPath == "llm" && latest.DecisionThreshold == 0.85,
            "探测旧连接期间保存的新连接、密钥与通路不会被覆盖或误标为已验证");
    }

    private static async Task ProactiveDecisionImageProbeAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var observe = new ProactiveObserveService(env.Clock);
        var controller = new ProactiveController(db, repo,
            scope.ServiceProvider.GetRequiredService<IActiveMessageService>(), observe, new BoundaryGateway(), null!);
        var decisionService = env.Services.GetRequiredService<DecisionModelService>();
        await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5,
            DecisionConfig(includeImages: true, onFailure: DecisionModelConfig.FailureSkip));

        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.8, 2.5, "none", 111, 22));
        var dto = new ProactiveController.DecisionModelDto
        {
            Path = DecisionModelConfig.PathDecisionModel, Threshold = 0.5,
            Provider = DecisionModelConfig.ProviderJev, Endpoint = DecisionEndpoint,
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-latest",
            TimeoutSeconds = 5, OnFailure = DecisionModelConfig.FailureSkip, IncludeImages = true
        };
        var revision = (await ReadDecisionModelAsync(controller)).Revision;
        var probe = OkPayload(await controller.TestDecisionModel(dto, decisionService, default));
        Require(probe.GetProperty("ok").GetBoolean() && probe.GetProperty("images").GetInt32() == 1,
            "开启图片输入时测试接口附带合成图并回报图片数量");
        var body = ParseJson(env.DecisionHttp.Requests[0].Body);
        var images = body.GetProperty("images");
        const string pngPrefix = "data:image/png;base64,";
        var dataUrl = images[0].GetString()!;
        Require(images.GetArrayLength() == 1 && dataUrl.StartsWith(pngPrefix, StringComparison.Ordinal)
            && body.GetProperty("state").GetProperty("window").GetArrayLength() == 3
            && body.GetProperty("state").GetProperty("window")[2].GetProperty("imageIndexes")[0].GetInt32() == 1
            && body.GetProperty("state").GetProperty("note").GetString() == ProactiveDecisionStateBuilder.StateNoteWithImages,
            "测试接口图片输入发送 PNG data URL、图片编号与看图说明");
        using var stream = new MemoryStream(Convert.FromBase64String(dataUrl[pngPrefix.Length..]));
        using var codec = SKCodec.Create(stream) ?? throw new InvalidOperationException("探测图片无法打开");
        Require(codec.EncodedFormat == SKEncodedImageFormat.Png && codec.Info.Width == 320 && codec.Info.Height == 320,
            "测试请求附带 320×320 的 PNG");
        using var pixels = new SKBitmap(codec.Info);
        Require(codec.GetPixels(codec.Info, pixels.GetPixels()) == SKCodecResult.Success,
            "探测图片可以完整解码");
        var verified = (await repo.GetProactiveConfigAsync()).DecisionModel;
        Require(verified.VerifiedAt is not null && verified.Revision == revision,
            "图片探测成功后更新验证时间，连接版本保持原值");

        // 省略 includeImages 时保留已保存开关与验证时间。
        var omitted = await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Provider = DecisionModelConfig.ProviderJev, Endpoint = DecisionEndpoint,
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-latest",
            TimeoutSeconds = 5, OnFailure = DecisionModelConfig.FailureSkip
        });
        Require(omitted is OkObjectResult, "省略图片开关保存连接成功");
        db.ChangeTracker.Clear();
        var kept = await repo.GetProactiveConfigAsync();
        Require(kept.DecisionModel.IncludeImages && kept.DecisionModel.VerifiedAt is not null,
            "省略 includeImages 时保留已保存开关与验证时间");

        // 切换图片输入改变验证目标：旧验证时间清除，重新测试后才恢复。
        var toggled = await SaveCurrentDecisionModelAsync(controller, new ProactiveController.DecisionModelDto
        {
            Provider = DecisionModelConfig.ProviderJev, Endpoint = DecisionEndpoint,
            ApiKey = AiConnectionStore.SecretMask, Model = "typesafe/jev-latest",
            TimeoutSeconds = 5, OnFailure = DecisionModelConfig.FailureSkip, IncludeImages = false
        });
        Require(toggled is OkObjectResult, "关闭图片输入保存成功");
        db.ChangeTracker.Clear();
        var savedOff = await repo.GetProactiveConfigAsync();
        Require(!savedOff.DecisionModel.IncludeImages && savedOff.DecisionModel.VerifiedAt is null,
            "切换图片输入开关会清除旧验证时间");
        dto.IncludeImages = false;
        var textProbe = OkPayload(await controller.TestDecisionModel(dto, decisionService, default));
        var textBody = ParseJson(env.DecisionHttp.Requests[^1].Body);
        Require(textProbe.GetProperty("ok").GetBoolean() && textProbe.GetProperty("images").GetInt32() == 0
            && !textBody.TryGetProperty("images", out _)
            && textBody.GetProperty("state").GetProperty("window").GetArrayLength() == 2
            && textBody.GetProperty("state").GetProperty("note").GetString() == ProactiveDecisionStateBuilder.StateNote,
            "关闭图片输入的测试请求保持纯文本且不附带图片");
    }

    private static async Task ProactiveDecisionControllerLogsStatusAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        env.Clock.Set(DateTimeOffset.UtcNow);
        using (var scope = env.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            await repo.SaveDecisionModelConfigAsync(DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
            var group = (await repo.GetGroupConfigAsync("GROUP"))!;
            group.TriggerMode = 2;
            group.ProactiveOverrides = new ProactiveOverrides { DecisionThreshold = 0.80 };
            await repo.SaveGroupConfigAsync(group);
        }
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
            DecisionPayloadResponse(0.60, 2.0, "low_value", 123, 45));
        await RunDecisionWindowAsync(env, DecisionWindow(env, "status-declined"));

        using var readScope = env.Services.CreateScope();
        var db = readScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repoRead = readScope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var observe = new ProactiveObserveService(env.Clock);
        observe.Observe("GROUP", "合成群友", "待评估消息", "pending-1");
        var controller = new ProactiveController(db, repoRead,
            readScope.ServiceProvider.GetRequiredService<IActiveMessageService>(), observe, new BoundaryGateway(), null!);

        var logsPayload = OkPayload((await controller.GetLogs("GROUP", ProactiveOutcomes.SkippedDecisionDeclined, 1, 30, default)).Result!);
        var items = logsPayload.GetProperty("items");
        var item = items[0];
        Require(items.GetArrayLength() == 1 && logsPayload.GetProperty("totalCount").GetInt32() == 1
            && item.GetProperty("DecisionSource").GetString() == ProactiveDecisionSources.DecisionModel
            && item.GetProperty("DecisionModel").GetString() == "jev-test"
            && item.GetProperty("DecisionProbability").GetDouble() == 0.60
            && item.GetProperty("DecisionThreshold").GetDouble() == 0.80
            && item.GetProperty("DecisionPromptTokens").GetInt32() == 123
            && item.GetProperty("DecisionCompletionTokens").GetInt32() == 45
            && item.GetProperty("DecisionJson").GetString()!.Contains("low_value")
            && item.GetProperty("Outcome").GetString() == ProactiveOutcomes.SkippedDecisionDeclined,
            "日志接口投影全部决策字段并支持按结论/群筛选");
        var otherOutcome = OkPayload((await controller.GetLogs(null, ProactiveOutcomes.SentActive, 1, 30, default)).Result!);
        Require(otherOutcome.GetProperty("totalCount").GetInt32() == 0, "日志按结论过滤生效");

        var status = OkPayload((await controller.GetStatus(default)).Result!);
        Require(status.GetProperty("DecisionPath").GetString() == DecisionModelConfig.PathDecisionModel
            && status.GetProperty("DecisionThreshold").GetDouble() == 0.5
            && status.GetProperty("DecisionModelConfigured").GetBoolean()
            && status.GetProperty("TodayDecisionModelDeclined").GetInt32() == 1
            && status.GetProperty("TodayDecisions").GetInt32() == 1
            && status.GetProperty("TodayByOutcome").EnumerateArray().Any(e =>
                e.GetProperty("Outcome").GetString() == ProactiveOutcomes.SkippedDecisionDeclined
                && e.GetProperty("Count").GetInt32() == 1),
            "状态接口返回决策通路、连接状态、今日决策模型拒绝数与今日决策统计");
        var quota = status.GetProperty("Quotas").EnumerateArray().Single(q => q.GetProperty("GroupId").GetString() == "GROUP");
        var effective = quota.GetProperty("Effective");
        Require(effective.GetProperty("DecisionPath").GetString() == DecisionModelConfig.PathDecisionModel
            && effective.GetProperty("DecisionThreshold").GetDouble() == 0.80,
            "配额行生效参数包含群级决策通路与阈值");
        Require(status.GetProperty("PendingWindows").GetArrayLength() == 1, "状态接口仍正确列出待评估窗口");

        // 群参数接口：覆盖读写往返保留决策通路/阈值，并出现在 EffectiveConfig 中。
        var parameters = new ProactiveParametersController(db, repoRead, env.Clock);
        db.ChangeTracker.Clear();
        var groupView = OkPayload(await parameters.GetGroup("GROUP", default));
        Require(!groupView.ToString().Contains(DecisionKey)
            && !groupView.GetProperty("EffectiveConfig").TryGetProperty("DecisionModel", out _)
            && groupView.GetProperty("Overrides").GetProperty("DecisionThreshold").GetDouble() == 0.80
            && groupView.GetProperty("EffectiveConfig").GetProperty("DecisionPath").GetString() == DecisionModelConfig.PathDecisionModel
            && groupView.GetProperty("EffectiveConfig").GetProperty("DecisionThreshold").GetDouble() == 0.80,
            "群参数接口回读覆盖值与生效决策参数，且不泄露决策模型连接/密钥");
        var groupSave = await parameters.SaveGroup("GROUP", new()
        {
            Overrides = new ProactiveOverrides
            {
                DecisionPath = DecisionModelConfig.PathShadow,
                DecisionThreshold = 0.88,
                CooldownMinutes = 10
            }
        }, default);
        Require(groupSave is OkObjectResult, "群参数接口保存决策通路/阈值覆盖");
        db.ChangeTracker.Clear();
        var loadedGroup = (await repoRead.GetGroupConfigAsync("GROUP"))!;
        Require(loadedGroup.ProactiveOverrides is
            {
                DecisionPath: DecisionModelConfig.PathShadow,
                DecisionThreshold: 0.88,
                CooldownMinutes: 10
            }, "群级决策通路/阈值覆盖经编解码落库往返不丢失");
        var preset = await parameters.CreatePreset(new()
        {
            Name = "决策影子预设",
            Values = new ProactiveOverrides { DecisionPath = DecisionModelConfig.PathShadow, DecisionThreshold = 0.75 }
        }, default);
        Require(preset is OkObjectResult, "包含决策通路/阈值的参数预设可保存");
        var presetView = OkPayload(preset).GetProperty("Values");
        Require(presetView.GetProperty("DecisionPath").GetString() == DecisionModelConfig.PathShadow
            && presetView.GetProperty("DecisionThreshold").GetDouble() == 0.75,
            "参数预设保留决策通路与阈值");
    }

    private static async Task ProactiveDecisionSearchRewriteAsync()
    {
        static async Task EnableSearchAsync(TestEnvironment env)
        {
            using var scope = env.Services.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            await repo.SaveAiConfigAsync(env.Config() with
            {
                WebSearchEnabled = true,
                ExternalSearch = new()
                {
                    Enabled = true, Provider = "tavily", ApiKey = "synthetic-search-key",
                    BaseUrl = "https://search.example.com"
                }
            });
            await repo.SaveProactiveConfigAsync(new ProactiveChatConfig
            {
                Enabled = true, WebSearchEnabled = true, QuietStartHour = 0, QuietEndHour = 0
            });
        }

        static HttpResponseMessage TavilyReply() => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"results":[{"title":"合成结果","url":"https://example.org/source","content":"合成摘要"}]}
                """, Encoding.UTF8, "application/json")
        };

        // LLM 判定通路：判定给出检索词后，仍按全局联网配置走第二阶段搜索改写。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await EnableSearchAsync(env);
            env.SearchHttp.Handler = (_, _, _) => Task.FromResult(TavilyReply());
            var calls = 0;
            env.Http.Handler = (_, _, _) => Task.FromResult(++calls == 1
                ? JsonReply("{\"line\":\"草稿待核实\",\"topic\":\"合成话题\",\"query\":\"合成检索词\",\"reason\":\"\"}", 100, 10)
                : JsonReply("核实后的发言", 30, 5));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "search-llm-1", "合成检索话题"));

            Require(env.Http.Requests.Count == 2 && env.SearchHttp.Requests.Count == 1
                && ParseJson(env.SearchHttp.Requests[0].Body).GetProperty("query").GetString() == "合成检索词",
                "LLM 判定给出检索词后发起搜索并追加一次联网改写调用");
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && log.Line == "核实后的发言" && log.SearchUsed == true && log.SearchQuery == "合成检索词"
                && log.PromptTokens == 100 && log.CompletionTokens == 10
                && log.SpeechPromptTokens == 30 && log.SpeechCompletionTokens == 5
                && log.DecisionSource == ProactiveDecisionSources.LlmJudge,
                "LLM 通路联网改写保留检索词、改写正文与分阶段用量");
        }

        // 决策模型通路：写话阶段给出检索词同样触发搜索改写，但判定与写话不受搜索配置影响。
        await using (var env = await TestEnvironment.CreateAsync())
        {
            await EnableSearchAsync(env);
            await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig());
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(
                DecisionPayloadResponse(0.90, 2.5, "none", 123, 45));
            env.SearchHttp.Handler = (_, _, _) => Task.FromResult(TavilyReply());
            var calls = 0;
            env.Http.Handler = (_, _, _) => Task.FromResult(++calls == 1
                ? JsonReply("{\"line\":\"草稿待核实\",\"topic\":\"合成话题\",\"query\":\"合成检索词\",\"reason\":\"\"}", 200, 20)
                : JsonReply("核实后的发言", 30, 5));
            await RunDecisionWindowAsync(env, DecisionWindow(env, "search-dm-1", "合成检索话题"));

            Require(env.DecisionHttp.Requests.Count == 1 && env.Http.Requests.Count == 2
                && env.SearchHttp.Requests.Count == 1
                && ParseJson(env.SearchHttp.Requests[0].Body).GetProperty("query").GetString() == "合成检索词",
                "决策模型通过后写话给出检索词会发起搜索并追加一次联网改写调用");
            var log = await LastDecisionLogAsync(env);
            Require(log.Outcome is ProactiveOutcomes.SentPassive or ProactiveOutcomes.SentActive
                && log.Line == "核实后的发言" && log.SearchUsed == true && log.SearchQuery == "合成检索词"
                && log.DecisionSource == ProactiveDecisionSources.DecisionModel
                && log.DecisionPromptTokens == 123 && log.DecisionCompletionTokens == 45
                && log.PromptTokens == 200 && log.CompletionTokens == 20
                && log.SpeechPromptTokens == 30 && log.SpeechCompletionTokens == 5,
                "决策模型通路联网改写分别记录决策、写话与改写三阶段用量");
            using var scope = env.Services.CreateScope();
            var detail = await new ChatTimelineReader(scope.ServiceProvider.GetRequiredService<AppDbContext>()).DecisionAsync(log.Id);
            Require(detail is { DecisionSource: ProactiveDecisionSources.DecisionModel, DecisionModel: "jev-test",
                DecisionProbability: 0.9, DecisionThreshold: 0.5, DecisionPromptTokens: 123, DecisionCompletionTokens: 45,
                PromptTokens: 200, CompletionTokens: 20, SpeechPromptTokens: 30, SpeechCompletionTokens: 5 },
                "聊天决策详情展示同一条留痕的决策、写话与改写三段用量");
        }
    }

    private static async Task ProactiveDecisionSchemaAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(legacy: true);
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var configColumns = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('ProactiveChatConfigs') "
            + "WHERE name IN ('DecisionPath','DecisionThreshold','DecisionModelJson')").SingleAsync();
        var logColumns = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('ProactiveChatLogs') "
            + "WHERE name IN ('DecisionSource','DecisionModel','DecisionProbability','DecisionThreshold',"
            + "'DecisionPromptTokens','DecisionCompletionTokens','DecisionJson')").SingleAsync();
        Require(configColumns == 3 && logColumns == 7,
            "旧库升级补齐决策配置三列与留痕七列（重复执行幂等）");
        var configDefaults = await db.Database.SqlQueryRaw<string>(
            "SELECT dflt_value AS \"Value\" FROM pragma_table_info('ProactiveChatConfigs') WHERE name = 'DecisionPath'").SingleAsync();
        var thresholdDefault = await db.Database.SqlQueryRaw<string>(
            "SELECT dflt_value AS \"Value\" FROM pragma_table_info('ProactiveChatConfigs') WHERE name = 'DecisionThreshold'").SingleAsync();
        var modelDefault = await db.Database.SqlQueryRaw<string>(
            "SELECT dflt_value AS \"Value\" FROM pragma_table_info('ProactiveChatConfigs') WHERE name = 'DecisionModelJson'").SingleAsync();
        var sourceDefault = await db.Database.SqlQueryRaw<string>(
            "SELECT dflt_value AS \"Value\" FROM pragma_table_info('ProactiveChatLogs') WHERE name = 'DecisionSource'").SingleAsync();
        Require(configDefaults == "'llm'" && thresholdDefault == "0.5" && modelDefault == "''" && sourceDefault == "'llm_judge'",
            "升级列默认值为 llm / 0.5 / 空连接 / llm_judge");
        var config = await repo.GetProactiveConfigAsync();
        Require(config.DecisionPath == DecisionModelConfig.PathLlm
            && config.DecisionThreshold == DecisionModelConfig.DefaultThreshold
            && !config.DecisionModel.IsConfigured && !config.DecisionModel.IncludeImages,
            "旧库升级后默认走原 LLM 通路、图片输入关闭且不产生决策模型调用");
    }
}
