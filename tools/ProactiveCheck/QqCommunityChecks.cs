using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Mutter.Core.EventHandlers;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Services;
using Mutter.Core.Services.WebSearch;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Services;
using Mutter.Web.Controllers;

internal static partial class RuntimeChecks
{
    private static QqDispatch Event(string type, object data) =>
        new(type, null, 1, JsonSerializer.SerializeToElement(data));

    private static async Task QqCommunityChecksAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(legacy: true);
        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        Task Apply(string type, object body) => handler.HandleDispatchAsync(Event(type, body));
        await Apply("GROUP_ADD_ROBOT", new { group_openid = "NEW", timestamp = 123 });
        await Apply("FRIEND_ADD", new { openid = "FRIEND", timestamp = 123 });
        await Apply("C2C_MSG_REJECT", new { openid = "FRIEND" });
        var active = env.Services.GetRequiredService<IActiveMessageService>();
        Require((await active.GetUserQuotaStatusAsync("FRIEND")).Rejected, "openid");
        await Apply("C2C_MSG_RECEIVE", new { user_openid = "FRIEND" });
        Require(!(await active.GetUserQuotaStatusAsync("FRIEND")).Rejected, "user_openid");
        await Apply("GROUP_BOT_RECV_SCOPE_CHANGE", new { group_openid = "GROUP", recv_msg_setting = "only_mention", timestamp = 3 });
        await Apply("GROUP_BOT_RECV_SCOPE_CHANGE", new { group_openid = "GROUP", recv_msg_setting = "all", timestamp = 1 });
        await Apply("GROUP_BOT_PROACTIVE_MSG_CHANGE", new { group_openid = "GROUP", allow_proactive_msg = false, timestamp = 3 });
        await Apply("GROUP_MEMBER_ROLE_CHANGE", new { group_openid = "GROUP", member_role = "admin", timestamp = 4,
            admin_permissions = new[] { new { permission = "at_all_members", group_authorized = true } } });
        await Apply("GROUP_BOT_PERMISSION_CHANGE", new { group_openid = "GROUP", timestamp = 5,
            changes = new[] { new { permission = "remove_member", enabled = true } } });
        using var scope = env.Services.CreateScope();
        var qq = scope.ServiceProvider.GetRequiredService<QqCommunity>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Require(await db.KnownGroups.AnyAsync(g => g.GroupOpenId == "NEW"), "numeric group timestamps");
        await Apply("GROUP_DEL_ROBOT", new { group_openid = "NEW", timestamp = "124" });
        Require(!await db.KnownGroups.AnyAsync(g => g.GroupOpenId == "NEW"), "legacy timestamps");
        Require(await qq.StateAsync("GROUP", default) is { Scope: "only_mention", AtAll: true, Remove: true, Proactive: false },
            "capabilities merged by field");
        Require(!(await active.SendGroupActiveAsync("GROUP", "blocked")).Success && env.Api.ActiveCalls == 0, "push disabled");
        await qq.ConfigureAsync("GROUP", false, "周五开会", default);
        Require(await qq.NoticesAsync("OTHER", true, default) is { } other && !other.Contains("周五"), "notice scoped");
        await Apply("INTERACTION_CREATE", new { id = "other", type = 14, scene = "group", group_openid = "GROUP" });
        var mentioned = Event("GROUP_MESSAGE_CREATE", new
        {
            id = "mention", group_openid = "GROUP", author = new { member_openid = "m", member_role = "admin" },
            content = "<@bot> /notice", mentions = new[] { new { member_openid = "bot", is_you = true, scope = "single" } }
        });
        await RunCommandBatchAsync(env, [mentioned, mentioned with { EventType = "GROUP_AT_MESSAGE_CREATE" },
            Event("GROUP_MESSAGE_CREATE", new
            {
                id = "other", group_openid = "GROUP", author = new { member_openid = "other" },
                content = "<@all> 计划", mentions = new[] { new { is_you = true, scope = "all" } }
            }),
            PrivateCommand("private-before", "first"),
            Event("INTERACTION_CREATE", new { type = 14, scene = "c2c", user_openid = "PRIVATE_USER", id = "reset-id" }),
            Event("INTERACTION_CREATE", new { type = 11, scene = "group", group_openid = "GROUP", group_member_openid = "m", id = "status-id",
                data = new { resolved = new { button_data = "mutter.status" } } }),
            Event("C2C_MESSAGE_CREATE", new
            {
                author = new { user_openid = "PRIVATE_USER", username = "user" }, id = "private-after",
                content = "follow up", message_type = 103, msg_elements = new[] { new { content = "quoted article" } }
            }),
            GroupCommand("all-no", "/announce 确认 测试", "member", eventType: "GROUP_AT_MESSAGE_CREATE"),
            GroupCommand("all-ok", "/announce 确认 测试", "admin", eventType: "GROUP_AT_MESSAGE_CREATE")]);
        Require(!await db.OutgoingReplies.AnyAsync(r => r.ReplyToMessageId == "other"), "all members does not trigger");
        Require(env.Api.RichMessages.Any(m => m.EventId == "INTERACTION_CREATE:status-id" && m.MsgId == null), "callback event id");
        Require(await db.OutgoingReplies.AnyAsync(r => r.ReplyToMessageId == "INTERACTION_CREATE:status-id"
            && r.Content.Contains("仅 @") && r.Content.Contains("管理员") && r.Content.Contains("@全体 · 允许")), "status grants");
        var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        Require(!(await repo.GetPrivateHistoryAsync("PRIVATE_USER")).Any(m => m.MessageId == "private-before"), "reset boundary");
        Require(env.Http.Requests.Last().Body.Contains("quoted article") && !env.Http.Requests.Last().Body.Contains("first"), "quote after reset");
        Require(await db.OutgoingReplies.CountAsync(r => r.ReplyToMessageId == "mention" && r.Content.Contains("周五")) == 1,
            "structured mention and duplicate");
        Require(env.Api.RichMessages.Count(r => r.MentionAll) == 1 && env.Api.RichMessages.Single(r => r.MentionAll).MsgId == "all-ok", "only admin");
        await Apply("GROUP_MEMBER_ROLE_CHANGE", new { group_openid = "GROUP", member_role = "member", timestamp = 6 });
        Require((await qq.StateAsync("GROUP", default))?.AtAll == null, "demotion clears privileges");
        var feedback = new { id = "fb", type = 13, group_openid = "GROUP", group_member_openid = "m",
            data = new { resolved = new { message_id = "synthetic-active", feedback_opt = "LIKE", @checked = 1 } } };
        await Apply("INTERACTION_CREATE", feedback);
        await Apply("INTERACTION_CREATE", feedback);
        Require(await db.QqFeedbacks.CountAsync(f => f.Vote == "LIKE") == 1, "vote idempotent");
        await new QqCommunityController(db, qq).Feedback("GROUP", default);
        await Apply("INTERACTION_CREATE", new { id = "fb2", type = 13, group_openid = "GROUP", group_member_openid = "m",
            data = new { resolved = new { message_id = "synthetic-active", feedback_opt = "LIKE", @checked = 0 } } });
        Require(!await db.QqFeedbacks.AnyAsync(f => f.Vote != null), "undo feedback");
    }

    private static HttpResponseMessage QqReply(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static async Task QqStreamChecksAsync()
    {
        foreach (var mode in new[] { "ok", "interrupted", "denied" })
        {
            await using var env = await TestEnvironment.CreateAsync(wireQq: true);
            const string part = "welcome to the private stream";
            env.Http.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    data: {"choices":[{"delta":{"reasoning_content":"hidden","content":"welcome to the private stream"}}]}

                    data: {"choices":[{"delta":{"content":"!"},"finish_reason":"stop"}]}

                    data: {"choices":[],"usage":{"prompt_tokens":12,"completion_tokens":8}}

                    data: [DONE]

                    """, System.Text.Encoding.UTF8, "text/event-stream")
            });
            var chunks = new List<JsonElement>();
            env.QqHttp.Handler = (req, body, _) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("getAppAccessToken"))
                    return Task.FromResult(QqReply(new { access_token = "synthetic", expires_in = 7200 }));
                if (req.RequestUri.AbsolutePath.EndsWith("stream_messages"))
                {
                    chunks.Add(JsonSerializer.Deserialize<JsonElement>(body));
                    if (mode == "interrupted" && chunks.Count == 2) throw new HttpRequestException("disconnect");
                    if (mode == "denied") return Task.FromResult(QqReply(new { code = 11253 }));
                }
                return Task.FromResult(QqReply(new { id = "stream1" }));
            };
            await RunCommandBatchAsync(env, [PrivateCommand("direct", "hello")]);
            using var scope = env.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var record = await db.OutgoingReplies.SingleAsync();
            Require(env.Http.Requests.Single().Body.Contains("\"stream\":true") && chunks.Count == (mode == "denied" ? 1 : 2),
                "SSE is enabled for private messages");
            Require(record.Content == part + "!" && record.CompletionTokens == 8, "final text and usage");
            Require(record.State == (mode == "interrupted" ? "unknown" : "sent"), "no replay of interrupted stream");
            Require(env.QqHttp.Requests.Count(r => r.Url.AbsolutePath.EndsWith("/messages")) == (mode == "denied" ? 1 : 0), "fallback once");
            if (mode != "denied")
                Require(chunks[0].GetProperty("index").GetInt32() == 0 && chunks[1].Text("stream_msg_id") == "stream1"
                    && chunks[1].GetProperty("input_state").GetInt32() == 10
                    && chunks[0].Text("content_raw") + chunks[1].Text("content_raw") == record.Content, "chunk sequence");
        }
    }

    private static async Task QqPublishingChecksAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(wireQq: true);
        bool permitted = false;
        env.QqHttp.Handler = (request, _, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/app/getAppAccessToken" => QqReply(new { access_token = "synthetic", expires_in = 7200 }),
            "/v2/menu" => QqReply(new { menu = new { items = new[] { new { name = "existing", type = "send_message", send_message = "/keep" } } } }),
            "/v2/panels" when request.Method == HttpMethod.Get => QqReply(new { records = Array.Empty<object>() }),
            "/v2/panels" => QqReply(new { panel_id = "test-panel" }),
            "/v2/users/U/info" => QqReply(new { username = "新昵称", avatar = "https://thirdqq.qlogo.cn/test" }),
            "/v2/groups/GROUP/announces" when permitted =>
                QqReply(new { announces = new[] { new { content = "NOTICE_123", publish_time = "2026-12-08T17:00:00Z", pinned = true } } }),
            "/v2/groups/GROUP/announces" => QqReply(new { code = 11253 }),
            "/v2/groups/GROUP/messages" => QqReply(new { id = "reply" }),
            "/v2/groups/GROUP/info" => QqReply(new { group_name = "测试群", group_member_num = 123 }),
            _ => QqReply(new { version = 2 })
        });
        using var scope = env.Services.CreateScope();
        var qq = scope.ServiceProvider.GetRequiredService<QqCommunity>();
        await qq.PublishAsync(null, default);
        await qq.PublishAsync("GROUP", default);
        await qq.PublishAsync("GROUP", default);
        await qq.SyncProfileAsync("U", default);
        await qq.ConfigureAsync("GROUP", true, "手填群规", default);
        await qq.SyncAsync("GROUP", default);
        Require((await qq.StateAsync("GROUP", default)) is { Name: "测试群", MemberCount: 123 }, "group info");
        Require((await qq.NoticesAsync("GROUP", true, default)) is { } text && text.Contains("手填群规") && text.Contains("白名单"), "manual fallback");
        Require(env.QqHttp.Requests.Any(r => r.Body.Contains("/keep") && r.Body.Contains("/new"))
            && env.QqHttp.Requests.Any(r => r.Url.AbsolutePath == "/v2/panels/test-panel"), "menu merge and panel update");
        permitted = true;
        await RunCommandBatchAsync(env, [GroupCommand("notice-question", "本周活动几点？", "member", eventType: "GROUP_AT_MESSAGE_CREATE")]);
        Require(env.Http.Requests.Any(r => r.Body.Contains("NOTICE_123") && r.Body.Contains("2026-12-09"))
            && env.SearchHttp.Requests.Count == 0, "date in local time and no external search");
        const string url = "https://example.com/article";
        var card = SearchReplyMarkdown.Create(new AiChatResponse { Content = "文章摘要" }, [url], new WebSearchImage(url + ".png", url));
        Require(card?.Card != null && SendMessageRequest.From(new OutboundMessage { Card = card.Card }).MsgType == 8, "search card");
        var shared = JsonSerializer.Deserialize<SharedCard>("""{"ark_type":"video_share","fields":{"title":"旅行","jump_url":"private"}}""");
        Require(shared!.Describe("").Contains("旅行") && !shared.Describe("").Contains("private"), "card data only");
    }
}
