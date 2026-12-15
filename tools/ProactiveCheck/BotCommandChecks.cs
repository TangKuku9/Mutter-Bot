using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mutter.Core;
using Mutter.Core.EventHandlers;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Services;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Services;

internal static partial class RuntimeChecks
{
    private static async Task BotCommandRoutingAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(legacy: true);
        using (var setup = env.Services.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PrivateChatConfigs.Add(new PrivateChatConfigEntity { UserId = "OPERATOR", IsEnabled = true, IsAdmin = true });
            await db.SaveChangesAsync();
            var config = setup.ServiceProvider.GetRequiredService<IConfigRepository>();
            await config.UpdateGroupConfigAsync("GROUP", group => group.ProactiveOverrides = new ProactiveOverrides
            {
                CooldownMinutes = 12
            });
        }

        env.Api.Rich = message => message.MsgId == "markdown-fallback"
            ? throw new QqApiException(40034011, "synthetic Markdown denied")
            : Task.FromResult<string?>("synthetic-rich");
        var groupCommands = new[]
        {
            ("owner-help", "/help", "owner"),
            ("member-denied", "/proactive off", "member"),
            ("member-role", "/whoami", "member"),
            ("invalid-mode", "/group mode all", "admin"),
            ("mode", "/group mode observe", "admin"),
            ("proactive", "/proactive off", "owner"),
            ("pause-denied", "/proactive pause 1h", "member"),
            ("pause", "/proactive pause 2h", "admin"),
            ("resume", "/proactive resume", "owner"),
            ("quiet", "/proactive quiet 23 8", "admin"),
            ("character", "/char set catgirl", "admin"),
            ("current", "/char current", "member"),
            ("memory", "/memory use off", "owner"),
            ("collect", "/sticker collect on", "admin"),
            ("sticker-reply", "/sticker reply on", "admin"),
            ("markdown-fallback", "/status", "member")
        };
        await RunCommandBatchAsync(env,
        [
            GroupCommand("member-help", "  /HELP  ", "member", "REFIDX_command_help"),
            GroupCommand("member-help-duplicate", "/help", "member", "REFIDX_command_help", "GROUP_AT_MESSAGE_CREATE"),
            ..groupCommands.Select(command => GroupCommand(command.Item1, command.Item2, command.Item3)),
            PrivateCommand("private-help", "/help"),
            PrivateCommand("private-denied", "/group off GROUP"),
            PrivateCommand("private-room", "/char set catgirl"),
            PrivateCommand("private-admin-help", "/help", "OPERATOR")
        ]);

        using var verification = env.Services.CreateScope();
        var replies = await verification.ServiceProvider.GetRequiredService<AppDbContext>().OutgoingReplies.AsNoTracking()
            .ToDictionaryAsync(reply => reply.ReplyToMessageId!);
        Require(replies.Values.All(reply => reply.State == DeliveryStates.Sent) && !replies.ContainsKey("member-help-duplicate"),
            "commands deliver once through both group event shapes");
        Require(replies["member-help"].Content.Contains("/status") && !replies["member-help"].Content.Contains("/proactive off")
            && replies["owner-help"].Content.Contains("/proactive off") && !replies["owner-help"].Content.Contains("/private on"),
            "group help follows group role and hides private actions");
        Require(replies["private-help"].Content.Contains("/new") && !replies["private-help"].Content.Contains("/group off")
            && replies["private-admin-help"].Content.Contains("/group off") && !replies["private-admin-help"].Content.Contains("/char set"),
            "private help shows authorized actions for the private scene");
        Require(replies["member-role"].Content.Contains("普通成员")
            && replies["member-denied"].Content.Contains("群主或群管理员")
            && replies["private-denied"].Content.Contains("私聊管理员")
            && replies["private-room"].Content.Contains("当前聊天场景")
            && replies["invalid-mode"].Content.Contains("用法") && env.Http.Requests.Count == 0,
            "recognized commands give deterministic usage, scope or permission feedback without invoking AI");
        Require(replies["pause-denied"].Content.Contains("群主或群管理员")
            && replies["pause"].Content.Contains("暂停至北京时间") && !replies["resume"].Content.Contains("暂停至北京时间"),
            "temporary pause requires group admin, resumes without enabling a disabled group");
        Require(replies["current"].Content.Contains("catgirl") && replies["current"].Content.Contains("本群设置"),
            "persona status reports the effective persona and origin");
        var group = await verification.ServiceProvider.GetRequiredService<IConfigRepository>().GetGroupConfigAsync("GROUP");
        var admin = new Mutter.Web.Controllers.GroupsController(verification.ServiceProvider.GetRequiredService<AppDbContext>());
        var repository = verification.ServiceProvider.GetRequiredService<IConfigRepository>();
        await admin.SavePrivatePolicy(new(true), default);
        Require(!await repository.IsPrivateChatEnabledAsync("STRANGER") && await repository.IsPrivateChatEnabledAsync("OPERATOR"),
            "strict allowlist excludes unknown users and retains enabled operators");
        await admin.SavePrivatePolicy(new(false), default);
        Require(await repository.IsPrivateChatEnabledAsync("STRANGER"), "open mode restored");
        Require(await admin.UpdateGroupConfig("GROUP", new() { Revision = 0 }, default)
            is Microsoft.AspNetCore.Mvc.ConflictObjectResult, "stale group editor cannot undo QQ commands");
        Require(group is
            {
                IsEnabled: true, TriggerMode: 2, AiProactiveEnabled: false, ActiveCharacter: "catgirl",
                MemoryInjectionEnabled: false, AutoCollectStickers: true, UseStickersInReplies: true,
                ProactiveOverrides: { QuietStartHour: 23, QuietEndHour: 8, CooldownMinutes: 12 }
            }, "group mutations preserve existing settings while committing the requested changes");

        var help = SendMessageRequest.From(env.Api.RichMessages.Single(message => message.MsgId == "member-help"));
        Require(help.MsgType == 2 && help.Markdown?.Content.Contains("- `/help`", StringComparison.Ordinal) == true,
            "help is sent as structured QQ Markdown");
        Require(env.Api.RichMessages.Count(message => message.MsgId == "markdown-fallback") == 1
            && replies["markdown-fallback"].Content.StartsWith("本群状态\n", StringComparison.Ordinal)
            && env.Services.GetRequiredService<RichUiCapability>().Snapshot().MarkdownState == "Denied",
            "QQ rejection retries the plain version once");
    }

    private static async Task BotCommandAiToolsAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using (var setup = env.Services.CreateScope())
        {
            await setup.ServiceProvider.GetRequiredService<IConfigRepository>().SaveAiConfigAsync(env.Config() with
            {
                WebSearchEnabled = true,
                ExternalSearch = new()
                {
                    Enabled = true, Provider = "tavily", ApiKey = "synthetic-key", BaseUrl = "https://search.example.com"
                }
            });
            await setup.ServiceProvider.GetRequiredService<IMessageRepository>().SaveMessagesAsync(
            [
                new ChatMessage { MessageId = "summary-allowed", GroupId = "GROUP", PlainText = "GROUP_DISCUSSION" },
                new ChatMessage { MessageId = "summary-other", GroupId = "OTHER", PlainText = "OTHER_DISCUSSION" },
                new ChatMessage { MessageId = "summary-control", GroupId = "GROUP", PlainText = "/COMMAND_TEXT", IsCommand = true }
            ]);
        }

        env.SearchHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"results":[{"title":"合成搜索","url":"https://example.org/source","content":"SEARCH_EVIDENCE"}]}
                """)
        });
        await RunCommandBatchAsync(env,
        [
            GroupCommand("summary", "/summary 30"),
            GroupCommand("search", "/search QUERY WITH SPACES", "member")
        ]);

        Require(env.Http.Requests.Count == 2 && env.Http.Requests[0].Body.Contains("GROUP_DISCUSSION")
            && !env.Http.Requests[0].Body.Contains("OTHER_DISCUSSION") && !env.Http.Requests[0].Body.Contains("COMMAND_TEXT"),
            "summary sends only the current group's recorded conversation");
        Require(env.SearchHttp.Requests.Count == 1 && env.SearchHttp.Requests[0].Body.Contains("QUERY WITH SPACES")
            && env.Http.Requests[1].Body.Contains("SEARCH_EVIDENCE"),
            "search uses the literal question with the configured provider on demand");
        Require(env.Api.RichMessages.Single(message => message.MsgId == "search").MarkdownText!
            .Contains("https://example.org/source"), "search includes a verified source in QQ Markdown");
    }

    private static async Task BotCommandPrivateResetAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(legacy: true);
        var started = Signal();
        var release = Signal();
        var calls = 0;
        env.Http.Handler = async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return JsonReply("FRESH_ANSWER");
            started.SetResult();
            await release.Task.WaitAsync(ct);
            return JsonReply("OLD_ANSWER");
        };

        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
        await queue.StartAsync(default);
        try
        {
            await handler.HandleDispatchAsync(PrivateCommand("old-private", "OLD_QUESTION"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await handler.HandleDispatchAsync(PrivateCommand("reset-private", "/new"));
            await handler.HandleDispatchAsync(PrivateCommand("fresh-private", "FRESH_QUESTION"));
        }
        finally
        {
            release.TrySetResult();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await queue.StopAsync(deadline.Token);
        }

        Require(env.Http.Requests.Count == 2 && env.Http.Requests[1].Body.Contains("FRESH_QUESTION")
            && !env.Http.Requests[1].Body.Contains("OLD_QUESTION") && !env.Http.Requests[1].Body.Contains("OLD_ANSWER"),
            "new private context excludes prior replies delivered after the reset request was queued");

        using var verification = env.Services.CreateScope();
        var db = verification.ServiceProvider.GetRequiredService<AppDbContext>();
        var messages = verification.ServiceProvider.GetRequiredService<IMessageRepository>();
        var history = await messages.GetPrivateHistoryAsync("PRIVATE_USER", 20);
        Require(history.Count == 2 && history.Any(item => item.PlainText == "FRESH_QUESTION")
            && history.Any(item => item.PlainText == "FRESH_ANSWER")
            && await db.ChatMessages.AnyAsync(item => item.PlainText == "OLD_ANSWER")
            && await db.OutgoingReplies.AnyAsync(reply => reply.ReplyToMessageId == "reset-private" && reply.State == DeliveryStates.Sent),
            "reset survives a new repository scope and retains the recorded chat");
    }

    private static async Task RunCommandBatchAsync(TestEnvironment env, IEnumerable<QqDispatch> events)
    {
        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
        await queue.StartAsync(default);
        try
        {
            foreach (var dispatch in events)
                await handler.HandleDispatchAsync(dispatch);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await queue.StopAsync(deadline.Token);
        }
    }

    private static QqDispatch GroupCommand(string id, string text, string role = "admin", string? index = null,
        string eventType = "GROUP_MESSAGE_CREATE") =>
        new(eventType, id, 1, JsonSerializer.SerializeToElement(new GroupMessageEvent
        {
            Id = id, GroupOpenid = "GROUP", Content = text,
            Author = new AuthorMember { MemberOpenid = role, MemberRole = role, MemberNickname = "合成成员" },
            MessageScene = index is null ? null : new MessageScene { Ext = ["msg_idx=" + index] }
        }));

    private static QqDispatch PrivateCommand(string id, string text, string user = "PRIVATE_USER") =>
        new("C2C_MESSAGE_CREATE", id, 1, JsonSerializer.SerializeToElement(new C2cMessageEvent
        {
            Id = id, Content = text, Author = new AuthorUser { UserOpenid = user, Username = "合成用户" }
        }));
}
