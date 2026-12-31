using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Mutter.Core.Interfaces;
using Mutter.Core.Models.Config;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Services;
using Mutter.Web.Controllers;

internal static partial class RuntimeChecks
{
    public static async Task ScheduledTasksAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(legacy: true);
        using var scope = env.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var configs = services.GetRequiredService<IConfigRepository>();
        var runner = services.GetRequiredService<ScheduledTaskRunner>();
        var scheduler = new ScheduledTaskScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IConversationWorkQueue>(), env.Clock, NullLogger<ScheduledTaskScheduler>.Instance);
        using var lifetime = scheduler;
        var panel = new ScheduledTasksController(db, runner, env.Clock);
        var ct = CancellationToken.None;
        Require(await db.ChatMessages.AnyAsync(m => m.MessageId == "legacy-row" && m.ScheduledRunId == null)
            && !await db.ScheduledTasks.AnyAsync(), "旧库应保留消息且无默认任务");
        await configs.AddKnownGroupAsync("GROUP", "测试群");
        await configs.SaveProactiveConfigAsync(new() { Enabled = false, QuietStartHour = 23, QuietEndHour = 8 });
        await configs.UpdateGroupConfigAsync("GROUP", g => g.AiProactiveEnabled = false);
        var groupPanel = new ProactiveController(db, configs, services.GetRequiredService<IActiveMessageService>(),
            null!, null!, services.GetRequiredService<IGroupMemoryRepository>());
        var summaryResult = (OkObjectResult)await groupPanel.GetGroupMemory("GROUP", ct);
        var summary = System.Text.Json.JsonSerializer.SerializeToElement(summaryResult.Value);
        Require(summary.GetProperty("Version").GetInt64() == 0 && summary.GetProperty("Summary").GetString() == ""
            && !summary.GetProperty("Usage").GetProperty("Learning").GetBoolean()
            && !summary.GetProperty("Usage").GetProperty("ProactiveEnabled").GetBoolean(), "群记忆摘要兼容与开关来源");
        var rule = new ScheduledTaskOptions { Name = "轮班", GroupId = "GROUP", Prompt = "{date} {weekday} {time} 交接",
            Times = ["12:01", "12:02", "12:03", "12:04", "12:05"], Enabled = true };
        var friday = new DateTime(2026, 12, 25, 5, 0, 0, DateTimeKind.Utc);
        Require((rule with { Frequency = "workdays" }).NextAfter(friday) == friday.AddDays(3).AddMinutes(-59)
            && (rule with { Frequency = "weekly", Weekdays = [0] }).NextAfter(friday) == friday.AddDays(2).AddMinutes(-59)
            && (rule with { Frequency = "once", Date = "2027-01-01", Times = ["00:01"] }).NextAfter(friday)
                == new DateTime(2026, 12, 31, 16, 1, 0, DateTimeKind.Utc), "北京时间与周末计算");
        Require((rule with { Times = ["25:01"] }).Error() != null && (rule with { Frequency = "weekly" }).Error() != null, "错误计划");
        var templateRule = rule with { Kind = "search", Frequency = "once", Date = "2027-01-02", Times = ["08:00"],
            SystemPrompt = "简明", Template = "早报 {content}", Queries = ["新闻"], Counts = [2], Strict = false,
            ProviderConnectionId = "provider", ModelName = "model", Range = "24h" };
        Require(await panel.CreateTemplate(new(templateRule with { Prompt = "" }), ct) is BadRequestObjectResult
            && await panel.CreateTemplate(new(templateRule), ct) is OkObjectResult, "旧库可保存模板并校验内容");
        db.ChangeTracker.Clear();
        var template = await db.ScheduledTaskTemplates.AsNoTracking().SingleAsync(ct);
        var copy = template.Options;
        Require(copy.GroupId == "" && !copy.Enabled && copy.Date == "" && copy.Times.Single() == "08:00"
            && copy.Template == "早报 {content}" && copy.Queries.Single() == "新闻" && copy.Counts.Single() == 2
            && !copy.Strict && copy.ModelName == "model" && copy.Range == "24h"
            && !await db.ScheduledTasks.AnyAsync(ct) && env.Http.Requests.Count == 0, "模板不关联群、不执行、不调用模型");
        Require(await panel.UpdateTemplate(template.Id, new(copy with { Name = "早报" }, 1), ct) is OkObjectResult
            && await panel.UpdateTemplate(template.Id, new(copy, 1), ct) is ConflictObjectResult
            && await panel.DeleteTemplate(template.Id, 1, ct) is ConflictObjectResult, "模板修改及删除需校验版本");
        var listed = (OkObjectResult)await panel.List(ct);
        Require(System.Text.Json.JsonSerializer.SerializeToElement(listed.Value).GetProperty("Templates")[0]
            .GetProperty("Options").GetProperty("Name").GetString() == "早报", "列表返回更新后的模板");
        Require(await panel.Create(new(copy with { GroupId = "GROUP" }), ct) is BadRequestObjectResult,
            "套用单次模板后仍需选择日期");
        Require(await panel.Create(new(rule), ct) is OkObjectResult, "创建失败");
        Require(await panel.DeleteTemplate(template.Id, 2, ct) is NoContentResult
            && !await db.ScheduledTaskTemplates.AnyAsync(ct) && await db.ScheduledTasks.CountAsync(ct) == 1, "删除模板不影响任务");
        var job = await db.ScheduledTasks.AsNoTracking().SingleAsync();
        Require(await panel.Update(job.Id, new(rule, 0), ct) is ConflictObjectResult, "冲突写入");
        Require(await panel.Preview(rule, ct) is OkObjectResult && env.Api.ActiveCalls == 0 && !await db.ScheduledRuns.AnyAsync(), "预览不可投递");
        async Task<ScheduledRun> Next()
        {
            env.Clock.Advance(TimeSpan.FromMinutes(1));
            await scheduler.TickAsync(ct);
            await scheduler.TickAsync(ct);
            db.ChangeTracker.Clear();
            return await db.ScheduledRuns.AsNoTracking().SingleAsync(r => r.SlotUtc == env.Clock.GetUtcNow().UtcDateTime);
        }
        var first = await Next();
        await runner.RunAsync(first.Id, ct);
        await runner.RunAsync(first.Id, ct);
        Require(env.Api.ActiveCalls == 1 && env.Api.RichMessages.Single().PlainText == "2026-11-03 星期二 12:01 交接"
            && env.Http.Requests.Count == 0 && await db.ChatMessages.AnyAsync(m => m.ScheduledRunId == first.Id && !m.IsProactive),
            "关闭择机后定时仍独立发送一次");
        Require(await panel.List(ct) is OkObjectResult && await panel.Runs(job.Id, null, ct) is OkObjectResult, "列表查询");
        Require((await services.GetRequiredService<IMessageRepository>().GetGroupHistoryAsync("GROUP")).Count == 0, "任务不可进入聊天背景");
        var second = await Next();
        env.Api.Rich = _ => throw new HttpRequestException("missing ack");
        await runner.RunAsync(second.Id, ct);
        await scheduler.RecoverAsync(ct);
        await runner.RunAsync(second.Id, ct);
        Require(env.Api.ActiveCalls == 2 && await db.ScheduledRuns.AnyAsync(r => r.Id == second.Id && r.State == "unknown"), "未知回执不得重发");
        var third = await Next();
        var aiRule = rule with { Kind = "ai", Prompt = "compose unique quiz", SystemPrompt = "editor only", Template = "题目：{content}" };
        Require(await panel.Update(job.Id, new(aiRule, 1), ct) is OkObjectResult, "任务编辑");
        await runner.RunAsync(third.Id, ct);
        Require(env.Api.ActiveCalls == 2 && await db.ScheduledRuns.AnyAsync(r => r.Id == third.Id && r.State == "skipped"), "旧时段必须作废");
        var fourth = await Next();
        await configs.UpdateGroupConfigAsync("GROUP", g => g.IsEnabled = false);
        await runner.RunAsync(fourth.Id, ct);
        Require(env.Http.Requests.Count == 0, "禁用群不得调用模型");
        await configs.UpdateGroupConfigAsync("GROUP", g => g.IsEnabled = true);
        var fifth = await Next();
        env.Api.Rich = null;
        await runner.RunAsync(fifth.Id, ct);
        Require(env.Api.ActiveCalls == 3 && env.Api.RichMessages.Last().PlainText == "题目：合成回复"
            && env.Http.Requests.Single().Body.Contains("editor only") && env.Http.Requests.Single().Body.Contains("compose unique quiz")
            && !env.Http.Requests.Single().Body.Contains("legacy-row"), "独立上下文和模板");
        await configs.SaveAiConfigAsync(env.Config() with { WebSearchEnabled = true,
            ExternalSearch = new() { Enabled = true, Provider = "tavily", ApiKey = "test-key" } });
        env.SearchHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("""{"results":[{"title":"news","url":"https://example.com/a","content":"news item"}]}""") });
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("今日要点：news item 已确认。"));
        var search = aiRule with { Kind = "search", Range = "24h", Queries = ["news"], Counts = [2] };
        Require(await panel.Preview(search, ct) is OkObjectResult, "联网简报直接采用模型文本");
        var run = new ScheduledRun { SlotUtc = env.Clock.GetUtcNow().UtcDateTime };
        await runner.GenerateAsync(search with { Strict = false }, run, true, ct);
        Require(run.Content.Contains("今日要点") && run.Sources.Contains("https://example.com/a")
            && run.Detail.Contains("引用 1 个来源") && env.Api.ActiveCalls == 3, "联网简报发送自由文本并记录来源");
        env.SearchHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("""{"results":[]}""") });
        Require(await panel.Preview(search with { Queries = ["missing"] }, ct) is BadRequestObjectResult, "严格模式无来源不得发送");
        try
        {
            await runner.GenerateAsync(search with { Queries = ["missing"], Strict = false },
                new ScheduledRun { SlotUtc = env.Clock.GetUtcNow().UtcDateTime }, true, ct);
            throw new InvalidOperationException("无来源仍应失败");
        }
        catch (ScheduledTaskError) { }
        Require(await panel.Delete(job.Id, 1, ct) is ConflictObjectResult && await panel.Delete(job.Id, 2, ct) is NoContentResult
            && await db.ScheduledRuns.CountAsync() == 5, "删除保留运行记录");

        await services.GetRequiredService<IActiveMessageService>().MarkGroupRejectedAsync("GROUP", ct);
        Require(await services.GetRequiredService<Mutter.Core.Services.ReplyDispatcher>().ScheduledBlockAsync("GROUP", ct)
            == "群已拒收主动消息", "拒收群拦截");
        await services.GetRequiredService<IActiveMessageService>().ClearGroupRejectedAsync("GROUP", ct);
        var aiPanel = new ConfigController(db, services.GetRequiredService<Mutter.Core.Services.AiSearchCapabilityStore>());
        Require(await aiPanel.UpdateAiConfig(new() { EditRevision = 99 }) is ConflictObjectResult, "拒绝过期 AI 配置");
        var once = rule with { Frequency = "once", Date = "2026-11-03", Times = ["12:06"], GraceMinutes = 0 };
        Require(await panel.Create(new(once), ct) is OkObjectResult, "创建单次任务");
        var repeat = rule with { Times = ["12:07", "12:08", "12:09"], GraceMinutes = 1 };
        Require(await panel.Create(new(repeat), ct) is OkObjectResult, "创建多时刻任务");
        env.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(4));
        var queue = services.GetRequiredService<ConversationWorkQueue>();
        await queue.StartAsync(ct);
        await scheduler.TickAsync(ct);
        await scheduler.TickAsync(ct);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await queue.StopAsync(timeout.Token);
        Require(await db.ScheduledRuns.CountAsync(r => r.State == "missed") == 1
            && await db.ScheduledRuns.CountAsync() == 7 && env.Api.ActiveCalls == 4
            && env.Api.RichMessages.Last().PlainText == "2026-11-04 星期三 12:09 交接", "离线后只补最新有效时段");
        db.ScheduledRuns.Add(new() { TaskId = job.Id, SlotUtc = env.Clock.GetUtcNow().UtcDateTime, State = "sending" });
        await db.SaveChangesAsync(ct);
        await scheduler.RecoverAsync(ct);
        Require(await db.ScheduledRuns.CountAsync(r => r.State == "unknown") == 2 && env.Api.ActiveCalls == 4,
            "发送中断后不得自动重投");

        env.SearchHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            { Content = new StringContent("""{"results":[{"title":"news","url":"https://example.com/a","content":"news item"}]}""") });
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("今日要点：news item。详见 https://example.com/very/long/path?token=abc 了解更多。"));
        var deliveryTask = search with { Name = "联网送达", Enabled = true, Frequency = "once", Date = "2027-06-01",
            Times = ["12:00"], Queries = ["delivery"], Counts = [1], Strict = false };
        Require(await panel.Create(new(deliveryTask), ct) is OkObjectResult, "创建联网送达任务");
        var deliveryJob = (await db.ScheduledTasks.AsNoTracking().ToListAsync()).Single(t => t.Options.Name == "联网送达");
        var deliveryRun = new ScheduledRun { TaskId = deliveryJob.Id, Revision = deliveryJob.Revision, GroupId = "GROUP",
            Name = "联网送达", SlotUtc = env.Clock.GetUtcNow().UtcDateTime, State = "queued" };
        db.ScheduledRuns.Add(deliveryRun);
        await db.SaveChangesAsync(ct);
        await runner.RunAsync(deliveryRun.Id, ct);
        db.ChangeTracker.Clear();
        var delivered = await db.ScheduledRuns.AsNoTracking().SingleAsync(r => r.Id == deliveryRun.Id);
        Require(delivered.State == "sent" && delivered.Content.Contains("今日要点")
            && !delivered.Content.Contains("https://example.com/very/long") && delivered.Sources.Contains("https://example.com/a"),
            "定时联网正文去除长网址");
        var message = env.Api.RichMessages.Last();
        Require(message.PlainText!.Contains("检索来源：example.com") && !message.PlainText.Contains("https://example.com/very/long")
            && message.MarkdownText!.Contains("检索来源：[example.com](https://example.com/a)"),
            "定时联网使用短来源脚注");
    }
}
