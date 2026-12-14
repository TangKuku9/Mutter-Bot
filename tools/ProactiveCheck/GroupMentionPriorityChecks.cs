using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Mutter.Core.EventHandlers;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Proactive;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Services;
using Mutter.Core.Services.WebSearch;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Services;

internal static partial class RuntimeChecks
{
    private static async Task QqMentionSpeakerAsync()
    {
        const string answer = "谢大王赏鱼！小猫讨封成功，这就叼着鱼退下喵～🐱🐟";
        foreach (var label in new[] { "[Mutter]: ", " ［Mutter］：", "【mutter】: [Mutter]：\n" })
            Require(GroupReplyContext.StripSelfLabel(label + answer) == answer, "remove only leading self-labels");
        foreach (var text in new[] { "[小王]: 你好", "提到 [Mutter]: 原句", "[Mutter](https://example.org)", "[mutter_sticker:1]", "Mutter 是谁？" })
            Require(GroupReplyContext.StripSelfLabel(text) == text, "do not strip other content");

        foreach (var search in new[] { false, true })
        {
            await using var env = await TestEnvironment.CreateAsync();
            using var scope = env.Services.CreateScope();
            var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            await config.SaveAiConfigAsync(env.Config() with
            {
                WebSearchEnabled = search, WebSearchEndpoint = "openai", WebSearchShape = "web_search_tool"
            });
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ChatMessages.Add(new ChatMessage
            {
                MessageId = "old", GroupId = "GROUP", QqMessageIndex = "REFIDX_old",
                IsBotMessage = true, AiModelUsed = "test", PlainText = "［Mutter］: 上次的鱼",
                CreatedAt = DateTime.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
            env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply((search ? "[Mutter]: " : "［Mutter］: ") + answer));
            var sent = new List<string>();
            env.Api.Passive = text => { sent.Add(text); return Task.FromResult<string?>("answer-" + sent.Count); };
            await RunCommandBatchAsync(env, [
                MentionEvent("fish", "A", "大王", "赏你一条鱼"),
                MentionEvent("old-reference", "A", "大王", "引用这个", reference: "REFIDX_old")
            ]);
            using var request = JsonDocument.Parse(env.Http.Requests[0].Body);
            var messages = request.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            Require(messages.Any(m => m.GetProperty("role").GetString() == "assistant" &&
                m.GetProperty("content").GetString() == "上次的鱼"), "old labels removed in assistant history");
            Require(ReadMentionRequest(env.Http.Requests[0]).Current == "提问人 [大王]\n赏你一条鱼" &&
                !ReadMentionRequest(env.Http.Requests[1]).Current.Contains("Mutter"), "speaker metadata separate from question and quote");
            Require(sent.SequenceEqual([answer, answer]) && await db.OutgoingReplies.CountAsync(r => r.Content == answer) == 2
                && await db.ChatMessages.CountAsync(m => m.IsBotMessage && m.PlainText == answer) == 2
                && await db.ChatMessages.AnyAsync(m => m.MessageId == "old" && m.PlainText.StartsWith("［Mutter］")),
                "delivery, ledger and new history match without rewriting stored history");
        }
    }

    private static async Task QqMentionReferenceAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(wireQq: true);
        var rich = env.Services.GetRequiredService<RichUiCapability>();
        var sent = new List<JsonElement>();
        env.QqHttp.Handler = (request, body, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("getAppAccessToken"))
                return Task.FromResult(QqReply(new { access_token = "synthetic", expires_in = 7200 }));
            var payload = JsonSerializer.Deserialize<JsonElement>(body);
            sent.Add(payload);
            return Task.FromResult(payload.Text("msg_id") switch
            {
                "denied" when payload.TryGetProperty("message_reference", out _) => QqReply(new { code = 304061 }),
                "uncertain" => QqReply(new { code = 40054005 }),
                _ => QqReply(new { id = $"receipt-{sent.Count}" })
            });
        };
        rich.Options.Enabled = false;
        await RunCommandBatchAsync(env, [
            MentionEvent("ask", "A", "大王", "说说这句", "REFIDX_current==", "REFIDX_other",
                [new() { Content = "引用的内容" }]),
            MentionEvent("missing", "A", "大王", "打个招呼"),
            MentionEvent("temporary", "A", "大王", "随便聊聊", "TMP_123"),
            GroupCommand("command", "/status", index: "REFIDX_command"),
            MentionEvent("denied", "A", "大王", "问一下", "REFIDX_denied"),
            MentionEvent("uncertain", "A", "大王", "再问一下", "REFIDX_uncertain")
        ]);
        static string? Reference(JsonElement payload) => payload.TryGetProperty("message_reference", out var data)
            ? data.Text("message_id") : null;
        Require(sent.Count == 7 && sent[0].Text("msg_id") == "ask" && sent[0].GetProperty("msg_type").GetInt32() == 0
            && Reference(sent[0]) == "REFIDX_current==" && sent.Skip(1).Take(3).All(m => Reference(m) == null),
            "default plain reply quotes the current question only, even with Markdown disabled");
        Require(Reference(sent[4]) == "REFIDX_denied" && Reference(sent[5]) == null
            && sent[5].Text("msg_id") == "denied" && sent[5].GetProperty("msg_seq").GetInt32() > sent[4].GetProperty("msg_seq").GetInt32()
            && sent.Count(m => m.Text("msg_id") == "uncertain") == 1, "retry only a confirmed rejection, never an unknown delivery");
        var dispatcher = env.Services.GetRequiredService<ReplyDispatcher>();
        static OutgoingReply ReplyTo(string id, bool proactive = false) => new()
        {
            GroupId = "GROUP", ReplyToMessageId = id, ReplyToMessageIndex = "REFIDX_current==",
            Content = "合成答复", IsProactive = proactive
        };
        rich.Options.Enabled = true;
        await dispatcher.SendAsync(ReplyTo("markdown"), false, markdownText: "**合成答复**");
        await dispatcher.SendAsync(ReplyTo("card"), false, searchMarkdown: new SearchReplyMarkdown("合成答复", "合成答复", null)
        {
            Card = new SearchCard("标题", "合成答复", "https://example.org/post", "https://example.org/photo.png")
        });
        Require(sent[^2].GetProperty("msg_type").GetInt32() == 2 && sent[^1].GetProperty("msg_type").GetInt32() == 8
            && sent.TakeLast(2).All(m => Reference(m) == "REFIDX_current=="), "Markdown and cards carry the current reference");
        await dispatcher.SendAsync(ReplyTo("background", true), false);
        rich.Options.MessageReference = false;
        await dispatcher.SendAsync(ReplyTo("disabled"), false);
        Require(sent[^2].Text("msg_id") == "background" && sent[^1].Text("msg_id") == "disabled"
            && sent.TakeLast(2).All(m => Reference(m) == null), "no visible quote on proactive replies or when switched off");
    }

    private static async Task QqMentionPriorityAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var ct = limit.Token;
        using (var queue = new ConversationWorkQueue(NullLogger<ConversationWorkQueue>.Instance, TimeProvider.System))
        {
            var started = Signal(); var release = Signal(); var answered = Signal();
            var order = new List<string>();
            queue.TryEnqueue("g:A", async token => { started.SetResult(); await release.Task.WaitAsync(token); }, background: true);
            await queue.StartAsync(ct);
            await started.Task.WaitAsync(ct);
            queue.TryEnqueue("g:B", _ => { order.Add("evaluate"); return Task.CompletedTask; }, background: true);
            queue.TryEnqueue("g:B", _ => { order.Add("first"); return Task.CompletedTask; });
            queue.TryEnqueue("g:B", _ => { order.Add("second"); answered.SetResult(); return Task.CompletedTask; });
            await answered.Task.WaitAsync(ct);
            Require(order.SequenceEqual(["first", "second"]), "another group's slow evaluation must not block queued mentions");
            release.SetResult();
            await queue.StopAsync(ct);
            Require(order.SequenceEqual(["first", "second", "evaluate"]), "deferred work resumes once");
        }
        using (var queue = new ConversationWorkQueue(NullLogger<ConversationWorkQueue>.Instance, TimeProvider.System, capacity: 2))
        {
            Require(queue.TryEnqueue("g:A", _ => Task.CompletedTask, background: true) == EnqueueResult.Accepted &&
                queue.TryEnqueue("g:B", _ => Task.CompletedTask, background: true) == EnqueueResult.Rejected &&
                queue.TryEnqueue("g:A", _ => Task.CompletedTask) == EnqueueResult.Accepted,
                "keep one place available for user requests under load");
            await queue.StartAsync(ct);
            await queue.StopAsync(ct);
        }
        using (var queue = new ConversationWorkQueue(NullLogger<ConversationWorkQueue>.Instance, TimeProvider.System, parallelism: 1))
        {
            var started = Signal(); var answered = Signal();
            queue.TryEnqueue("g:A", async token => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); }, background: true);
            await queue.StartAsync(ct);
            await started.Task.WaitAsync(ct);
            queue.TryEnqueue("g:A", _ => { answered.SetResult(); return Task.CompletedTask; });
            await answered.Task.WaitAsync(ct);
            await queue.StopAsync(ct);
            Require(queue.Snapshot().Tasks.Single(t => t.Background).State == "cancelled", "yield even with a single worker");
        }
    }

    private static async Task QqMentionPreemptionAsync()
    {
        foreach (var sending in new[] { false, true })
        {
            await using var env = await TestEnvironment.CreateAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = limit.Token;
            var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
            var workflow = env.Services.GetRequiredService<ProactiveWorkflow>();
            var handler = env.Services.GetRequiredService<MessageEventHandler>();
            var started = Signal(); var release = Signal(); var answered = Signal();
            var cancelled = Signal(); var finishFirst = Signal();
            var now = env.Clock.GetUtcNow().UtcDateTime;
            var window = new ProactiveWindow
            {
                GroupId = "GROUP", LastMessageId = "previous", LastMessageUtcAt = now,
                Messages = [new ObservedMessage("合成成员", "之前的话题", "previous", now)]
            };
            env.Http.Handler = async (_, _, token) =>
            {
                if (env.Http.Requests.Count > 1) return JsonReply(env.Http.Requests.Count == 2 ? "第一位的答案" : "第二位的答案");
                if (!sending)
                {
                    using var registration = token.Register(() => cancelled.TrySetResult());
                    started.SetResult();
                    // 模拟收到取消后仍在等上游收尾的请求。
                    await release.Task.WaitAsync(ct);
                    token.ThrowIfCancellationRequested();
                }
                return JsonReply("{\"line\":\"已经开始发送\",\"reason\":\"合成判定\"}");
            };
            env.Api.Passive = async text =>
            {
                if (text == "第一位的答案")
                {
                    answered.SetResult();
                    await finishFirst.Task.WaitAsync(ct);
                    return "first-reply";
                }
                if (text == "第二位的答案") return "second-reply";
                started.TrySetResult();
                await release.Task.WaitAsync(ct);
                return "previous-reply";
            };
            queue.TryEnqueue("g:GROUP", token => workflow.RunAsync(window, token), background: true);
            await queue.StartAsync(ct);
            await started.Task.WaitAsync(ct);
            try
            {
                await handler.HandleDispatchAsync(MentionEvent("next", "A", "大王", "赏你一条鱼"), ct);
                await answered.Task.WaitAsync(ct);
                if (!sending) await cancelled.Task.WaitAsync(ct);
                await handler.HandleDispatchAsync(MentionEvent("another", "B", "丞相", "过来吃饭"), ct);
                Require(queue.Snapshot().Tasks.Count(t => !t.Background && t.State == "queued") == 1,
                    "different members in the same group wait for the prior user's receipt");
            }
            finally
            {
                finishFirst.TrySetResult();
                release.TrySetResult();
                await queue.StopAsync(ct);
            }
            using var scope = env.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var active = queue.Snapshot().Tasks.Single(t => t.Background);
            Require(active.State == (sending ? "completed" : "cancelled"), "only cancel while evaluating");
            Require(await db.OutgoingReplies.CountAsync(r => r.State == DeliveryStates.Sent) == (sending ? 3 : 2)
                && await db.OutgoingReplies.AnyAsync(r => r.ReplyToMessageId == "next" && r.Content == "第一位的答案")
                && await db.OutgoingReplies.AnyAsync(r => r.ReplyToMessageId == "another" && r.Content == "第二位的答案")
                && await db.OutgoingReplies.AnyAsync(r => r.IsProactive) == sending,
                "no stale answer and no cancellation of committed delivery");
        }
    }
}
