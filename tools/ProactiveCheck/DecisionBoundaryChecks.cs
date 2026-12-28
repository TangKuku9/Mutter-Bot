using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mutter.Core.EventHandlers;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Proactive;
using Mutter.Core.Services;
using Mutter.Core.Services.DecisionModels;
using Mutter.Infrastructure.Data;
using Mutter.Web.Controllers;
using Mutter.Web.Services;

internal static partial class RuntimeChecks
{
    private static ProactiveController DecisionController(IServiceProvider services) => new(
        services.GetRequiredService<AppDbContext>(), services.GetRequiredService<IConfigRepository>(),
        services.GetRequiredService<IActiveMessageService>(), services.GetRequiredService<ProactiveObserveService>(),
        new BoundaryGateway(), services.GetRequiredService<IGroupMemoryRepository>());

    private static async Task ProactiveGlobalConflictAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var firstScope = env.Services.CreateScope();
        using var secondScope = env.Services.CreateScope();
        var first = DecisionController(firstScope.ServiceProvider);
        var second = DecisionController(secondScope.ServiceProvider);
        static async Task<ProactiveController.ProactiveConfigDto> Read(ProactiveController controller) =>
            (ProactiveController.ProactiveConfigDto)((OkObjectResult)(await controller.GetConfig(default)).Result!).Value!;

        // 新装尚未写入单例行。模拟 GET 序列化到浏览器，再按原样 PUT 回来。
        await firstScope.ServiceProvider.GetRequiredService<AppDbContext>().ProactiveChatConfigs.ExecuteDeleteAsync();
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var initial = JsonSerializer.Deserialize<ProactiveController.ProactiveConfigDto>(
            JsonSerializer.Serialize(await Read(first), wire), wire)!;
        initial.Enabled = true;
        initial.QuietStartHour = initial.QuietEndHour = 0;
        Require(initial.UpdatedAt == DateTime.MinValue && (await first.UpdateConfig(initial, default)).Result is OkObjectResult,
            "初始全局版本可通过 JSON 完整往返并首次保存");
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.6, DecisionConfig());
        var a = await Read(first);
        var b = await Read(second);
        var connection = await ReadDecisionModelAsync(second);
        a.DecisionPath = DecisionModelConfig.PathLlm;
        a.DecisionThreshold = 0.75;
        Require((await first.UpdateConfig(a, default)).Result is OkObjectResult, "第一个页面关闭决策通路");
        b.CooldownMinutes++;
        Require((await second.UpdateConfig(b, default)).Result is ConflictObjectResult,
            "旧页面只改间隔不能重新开启外部请求");
        b.UpdatedAt = null;
        Require((await second.UpdateConfig(b, default)).Result is ConflictObjectResult,
            "缺少全局版本时拒绝覆盖");
        Require(await second.UpdateDecisionModel(connection, default) is ConflictObjectResult,
            "从连接接口同时提交通路和阈值也要校验全局版本");
        var current = await Read(first);
        Require(current.DecisionPath == DecisionModelConfig.PathLlm && current.DecisionThreshold == 0.75
            && current.CooldownMinutes == a.CooldownMinutes && current.UpdatedAt > a.UpdatedAt,
            "固定时钟下保存仍推进版本，拒绝旧草稿后保留新参数");
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("""{"line":"","reason":"略"}"""));
        await RunDecisionWindowAsync(env, DecisionWindow(env, "global-conflict"));
        Require(env.DecisionHttp.Requests.Count == 0, "下一次评估不会向决策模型发送消息");

        connection.Path = null;
        connection.Threshold = null;
        connection.TimeoutSeconds = 8;
        Require(await second.UpdateDecisionModel(connection, default) is OkObjectResult
            && (await Read(second)).UpdatedAt == current.UpdatedAt, "单独修改连接不改变全局版本");

        var other = await Read(second);
        current.CooldownMinutes = 10;
        other.CooldownMinutes = 20;
        var results = await Task.WhenAll(Task.Run(() => first.UpdateConfig(current, default)),
            Task.Run(() => second.UpdateConfig(other, default)));
        Require(results.Count(r => r.Result is OkObjectResult) == 1
            && results.Count(r => r.Result is ConflictObjectResult) == 1, "同版本同时写入只能有一个成功");
        var fresh = await Read(first);
        fresh.CooldownMinutes++;
        Require((await first.UpdateConfig(fresh, default)).Result is OkObjectResult
            && (await Read(second)).UpdatedAt > fresh.UpdatedAt, "复用作用域写入也要从最新版本递增");
        var stale = await Read(first);
        var combined = await ReadDecisionModelAsync(second);
        combined.Path = DecisionModelConfig.PathShadow;
        Require(await second.UpdateDecisionModel(combined, default) is OkObjectResult
            && (await first.UpdateConfig(stale, default)).Result is ConflictObjectResult,
            "连接接口修改通路后，旧全局版本也必须失效");
    }

    private static async Task DecisionKeyLengthAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var services = scope.ServiceProvider;
        var controller = DecisionController(services);
        var key = new string('k', DecisionModelConfig.MaxApiKeyChars);
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig(key: key));
        var view = await ReadDecisionModelAsync(controller);
        Require(view.Configured, "边界长度的密钥可用");
        view.ApiKey = key + "x";
        var invalid = DecisionConfig(key: view.ApiKey).Normalized();
        Require(!invalid.IsConfigured && invalid.ApiKey == view.ApiKey, "超长密钥不会被截断成可用凭据");
        Require(await controller.UpdateDecisionModel(view, default) is BadRequestObjectResult
            && await controller.TestDecisionModel(view, services.GetRequiredService<DecisionModelService>(), default)
                is BadRequestObjectResult, "超长密钥保存和探测均返回 400");
        view.ApiKey = key;
        view.Model = new string('m', DecisionModelConfig.MaxModelChars + 1);
        Require(await controller.UpdateDecisionModel(view, default) is BadRequestObjectResult, "超长模型名不可被截断后保存");
        view.Model = "jev-test";
        view.Endpoint = "https://example.invalid/" + new string('e', DecisionModelConfig.MaxEndpointChars);
        Require(await controller.TestDecisionModel(view, services.GetRequiredService<DecisionModelService>(), default)
            is BadRequestObjectResult, "超长端点不可被截断后探测");
        var saved = (await services.GetRequiredService<IConfigRepository>().GetProactiveConfigAsync()).DecisionModel;
        Require(saved.ApiKey == key && saved.Revision == view.Revision && env.DecisionHttp.Requests.Count == 0,
            "已保存凭据、版本不变且没有外部请求");
    }

    private static async Task DecisionIdentityAndDetailAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        var observe = env.Services.GetRequiredService<ProactiveObserveService>();
        const string member = "AAAABBBBCCCCDDDDEEEEFFFF11112222", other = "other-synthetic-id";
        async Task Receive(string id, string actor, string? nickname = null) =>
            await handler.HandleDispatchAsync(new QqDispatch("GROUP_MESSAGE_CREATE", id, 1,
                JsonSerializer.SerializeToElement(new GroupMessageEvent
                {
                    Id = id, GroupOpenid = "GROUP", Content = "消息" + id,
                    Author = new AuthorMember { MemberOpenid = actor, MemberNickname = nickname }
                })));
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig(), triggerMode: 2);
        await Receive("old1", member);
        await Receive("old2", other);
        observe.Discard("GROUP");
        await Receive("now1", member);
        await Receive("now2", "nickname-id", "小花");
        var window = observe.Take("GROUP", 10)!;
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.4999));
        await RunDecisionWindowAsync(env, window);
        var log = await LastDecisionLogAsync(env);
        Require(log.Outcome == ProactiveOutcomes.SkippedDecisionDeclined && log.Reason!.Contains("p=0.4999 < 0.50")
            && log.Detail == "p=0.4999 < 0.50", "阈值附近的拒绝理由和详情不丢失比较精度");
        using var scope = env.Services.CreateScope();
        var detail = await new ChatTimelineReader(scope.ServiceProvider.GetRequiredService<AppDbContext>()).DecisionAsync(log.Id);
        Require(detail is { DecisionModel: "jev-test", DecisionProbability: 0.4999, DecisionThreshold: 0.5,
            DecisionPromptTokens: 123, DecisionCompletionTokens: 45, PromptTokens: 0, CompletionTokens: 0,
            SpeechPromptTokens: 0, SpeechCompletionTokens: 0 }, "仅调用决策模型的详情可区分实际用量和未调用的阶段");
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathShadow, 0.5, DecisionConfig());
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("""{"reason":"略"}"""));
        await RunDecisionWindowAsync(env, window);
        Require(env.DecisionHttp.Requests.Count == 2, "正式及影子分别发起请求");
        foreach (var req in env.DecisionHttp.Requests)
        {
            var state = ParseJson(req.Body).GetProperty("state");
            var speakers = state.GetProperty("window").EnumerateArray().Select(m => m.GetProperty("speaker").GetString()).ToArray();
            var background = state.GetProperty("background").EnumerateArray().Select(m => m.GetString()).ToArray();
            Require(speakers.SequenceEqual(["成员1", "小花"])
                && background.SequenceEqual(["[成员1]: 消息old1", "[成员2]: 消息old2"])
                && !req.Body.Contains(member) && !req.Body.Contains(other),
                "窗口和背景使用相同临时称呼，保留真昵称，历史独有的 ID 也不外发");
        }
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig(), triggerMode: 1);
        await Receive("only-window", "unsaved-member");
        await RunDecisionWindowAsync(env, observe.Take("GROUP", 10)!);
        Require(!env.DecisionHttp.Requests.Last().Body.Contains("unsaved-member"), "只 @ 群没有入库的消息也能脱敏");
    }

    private static async Task DecisionImageBudgetAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await ConfigureDecisionAsync(env, DecisionModelConfig.PathDecisionModel, 0.5, DecisionConfig(includeImages: true));
        var resolved = new List<string>();
        env.Images.Handler = (url, _) =>
        {
            resolved.Add(url);
            var bytes = new byte[(url == "new" ? 6 : 8) * 1024 * 1024];
            return Task.FromResult<AiResolvedImage?>(new("image/png", bytes, url));
        };
        env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.2));
        var now = env.Clock.GetUtcNow().UtcDateTime;
        List<ObservedMessage> rows = [new("甲", "被裁剪", "old", now, ["clipped"])];
        for (var i = 0; i < 9; i++) rows.Add(new("甲", new string('文', 300), $"text-{i}", now));
        rows.Add(new("乙", "旧图", "prev", now, ["prev"]));
        rows.Add(new("丙", "最新图片", "new", now, ["new"]));
        await RunDecisionWindowAsync(env, new ProactiveWindow
        {
            GroupId = "GROUP", Messages = rows, LastMessageId = "new", LastMessageUtcAt = now
        });
        var body = ParseJson(env.DecisionHttp.Requests.Single().Body);
        var messages = body.GetProperty("state").GetProperty("window").EnumerateArray().ToArray();
        Require(resolved.Count == 2 && !resolved.Contains("clipped") && body.GetProperty("images").GetArrayLength() == 1
            && messages[^1].GetProperty("imageIndexes")[0].GetInt32() == 1 && !messages[^2].TryGetProperty("imageIndexes", out _),
            "文本边界外的图片不下载，12 MB 预算优先保留最新的 6 MB 图片");
    }

    private static async Task DecisionBreakerIsolationAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var service = env.Services.GetRequiredService<DecisionModelService>();
        var config = DecisionConfig(includeImages: true, onFailure: DecisionModelConfig.FailureSkip);
        var request = new DecisionRequest(new { }, ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessNormal));
        env.Images.Handler = (url, _) => Task.FromResult<AiResolvedImage?>(new("image/png", DecisionPngBytes, url));
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("""{"reason":"略"}"""));
        foreach (var shadow in new[] { true, false })
        {
            var failing = request with { IsShadow = shadow };
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            for (var i = 0; i < DecisionModelService.BreakerThreshold; i++)
                Require((await service.DecideAsync(config, failing)).RequestAttempted, "各通路连续失败独立计数");
            Require(!service.CanAttempt(config, shadow) && service.CanAttempt(config, !shadow), "预筛只阻止已熔断的通路");
            env.DecisionHttp.Handler = (_, _, _) => Task.FromResult(DecisionPayloadResponse(0.2));
            await ConfigureDecisionAsync(env, shadow ? DecisionModelConfig.PathDecisionModel : DecisionModelConfig.PathShadow,
                0.5, config);
            var before = env.DecisionHttp.Requests.Count;
            await RunDecisionWindowAsync(env, DecisionWindow(env, $"isolation-{shadow}", withImage: true));
            Require(env.DecisionHttp.Requests.Count == before + 1
                && ParseJson(env.DecisionHttp.Requests.Last().Body).GetProperty("images").GetArrayLength() == 1,
                "另一条通路仍然能带图决策");
            Require((await service.ProbeAsync(config, failing)).Success
                && (await service.DecideAsync(config, failing)).Failure?.Kind == DecisionFailureKind.CircuitOpen,
                "另一通路成功或面板探测不会重置熔断");
            env.Clock.Advance(DecisionModelService.BreakerCooldown);
            Require((await service.DecideAsync(config, failing)).Success, "各自冷却后恢复");
        }
    }
}
