using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mutter.Core.Configuration;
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
    private static async Task GroupMentionQuotesAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
        env.Images.Handler = (url, _) => Task.FromResult<AiResolvedImage?>(
            new("image/png", [(byte)(url.Contains("blue", StringComparison.Ordinal) ? 1 : 2)], url));
        var blue = new MessageElement
        {
            Children =
            [
                new() { MessageIndex = "TMP_blue", Content = "蓝湾展览请走北门", Attachments = [MentionImage("blue")] },
                new() { MessageIndex = "TMP_unrelated", Content = "其他引用不属于当前问题" }
            ]
        };
        var red = new MessageElement { Content = "红桥影院请走南门", Attachments = [MentionImage("red")] };
        await handler.HandleDispatchAsync(MentionEvent("quote-blue", "A", "小乔", "那这个呢？",
            index: "REFIDX_delivery_blue", reference: "TMP_blue", elements: [blue]));
        await handler.HandleDispatchAsync(MentionEvent("quote-blue-alias", "A", "小乔", "那这个呢？",
            index: "REFIDX_delivery_blue", reference: "TMP_blue", elements: [blue]));
        await handler.HandleDispatchAsync(MentionEvent("quote-red", "A", "小乔", "那这个呢？",
            index: "REFIDX_delivery_red", reference: "TMP_red", elements: [red]));
        await handler.HandleDispatchAsync(MentionEvent("quote-only", "A", "小乔", " ",
            reference: "TMP_only", elements: [new() { Content = "只有引用原文" }]));
        Require(queue.Snapshot().Coalesced == 0, "identical text aimed at different references must get distinct work");
        await DrainMentionQueueAsync(queue);

        Require(env.Http.Requests.Count == 3 && env.Api.PassiveCalls == 1 && env.Api.PassiveRichCalls == 2
            && env.Api.RichMessages.Select(m => m.RefMessageId).SequenceEqual(["REFIDX_delivery_blue", "REFIDX_delivery_red"]),
            "reply once per current @, never quote the nested message on behalf of the bot");
        var first = ReadMentionRequest(env.Http.Requests[0]);
        var second = ReadMentionRequest(env.Http.Requests[1]);
        var third = ReadMentionRequest(env.Http.Requests[2]);
        Require(first.Current.Contains("蓝湾展览请走北门") && !first.Current.Contains("其他引用") &&
            first.Current.Contains("图片 1 来自被引用的消息") && first.Images.SequenceEqual(["data:image/png;base64,AQ=="]),
            "a nested exact reference must carry only that element and its image");
        Require(second.Current.Contains("红桥影院请走南门") && !second.Current.Contains("蓝湾") &&
            second.Images.SequenceEqual(["data:image/png;base64,Ag=="]), "same words in two @ messages bind to their own inline quote");
        Require(third.Current.Contains("只有引用原文"), "a bare @ with a quote remains a valid turn");
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var replies = await db.OutgoingReplies.Where(reply => reply.State == DeliveryStates.Sent)
            .Select(reply => reply.ReplyToMessageId).ToListAsync();
        Require(replies.Order().SequenceEqual(new[] { "quote-blue", "quote-only", "quote-red" }),
            "each distinct quote reply must use its original QQ delivery anchor");
        Require(!await db.ChatMessages.AnyAsync(message => message.MessageId == "quote-blue-alias"),
            "a replay alias is not persisted as a second message");
    }

    private static async Task GroupMentionQuoteHistoryAsync()
    {
        await using var env = await TestEnvironment.CreateAsync(legacy: true);
        var settings = Options.Create(new MutterOptions { ApiBaseUrl = "https://qq.example.invalid" });
        var qq = new FakeHttp
        {
            Handler = (request, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath == "/app/getAppAccessToken"
                    ? JsonContent.Create(new { access_token = "synthetic", expires_in = 7200 })
                    : JsonContent.Create(new { id = "platform-reply", ext_info = new { ref_idx = "REFIDX_bot_reply" } })
            })
        };
        using var client = new HttpClient(qq);
        var tokenManager = new AccessTokenManager(client, settings, NullLogger<AccessTokenManager>.Instance);
        var api = new QqBotApiService(client, tokenManager, settings, NullLogger<QqBotApiService>.Instance);
        var receipt = await api.SendGroupMessageWithReceiptAsync("GROUP", "合成旧答复", "previous", 1);
        Require(receipt is { MessageId: "platform-reply", ReferenceIndex: "REFIDX_bot_reply" },
            "QQ send receipts yield both the delivery ID and the reference index");

        using var scope = env.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        await config.SaveGroupConfigAsync(new GroupConfig { GroupId = "GROUP", IsEnabled = true, TriggerMode = 2 });
        var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        await repo.SaveMessagesAsync([
            new() { GroupId = "GROUP", MessageId = "old-quoted", QqMessageIndex = "REFIDX_old", UserId = "A", UserName = "甲",
                PlainText = "本群旧指南", HasImage = true, CreatedAt = DateTime.UtcNow.AddDays(-3),
                RawSegmentsJson = JsonSerializer.Serialize(new[] { MentionImage("recorded").Url }) },
            new() { GroupId = "other-group", MessageId = "elsewhere", QqMessageIndex = "REFIDX_elsewhere", UserName = "乙",
                PlainText = "隔壁群的内容" },
            new() { GroupId = "GROUP", MessageId = "early-full", QqMessageIndex = "REFIDX_full_alias", UserId = "B",
                UserName = "乙", PlainText = "已有一条全量记录" }
        ]);
        var store = env.Services.GetRequiredService<IOutgoingReplyStore>();
        var outgoing = new OutgoingReply { GroupId = "GROUP", BotId = "BOT", Model = "synthetic", Content = "本群 Bot 旧答复" };
        Require(await store.PrepareAsync(outgoing, null, default) is null, "prepare synthetic delivery");
        await store.CompleteAsync(outgoing, new DeliveryResult(DeliveryStates.Sent, receipt.MessageId, "passive",
            ReferenceIndex: receipt.ReferenceIndex), default);

        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        await handler.HandleDispatchAsync(MentionEvent("ref-history", "C", "丙", "图里写了什么？", reference: "REFIDX_old"));
        await handler.HandleDispatchAsync(MentionEvent("ref-bot", "C", "丙", "那这个呢？", reference: "REFIDX_bot_reply"));
        await handler.HandleDispatchAsync(MentionEvent("ref-cross-group", "C", "丙", "那这个呢？", reference: "REFIDX_elsewhere"));
        await handler.HandleDispatchAsync(MentionEvent("ref-missing", "D", "丁", "那这个呢？", reference: "REFIDX_missing"));
        await handler.HandleDispatchAsync(MentionEvent("late-at", "B", "乙", "补记的 @", index: "REFIDX_full_alias",
            reference: "TMP_full", elements: [new() { Content = "随后收到的引用内容" }]));
        await DrainMentionQueueAsync(env.Services.GetRequiredService<ConversationWorkQueue>());

        Require(env.Http.Requests.Count == 3 && env.Api.PassiveCalls == 4 && env.Api.PassiveRichCalls == 1
            && env.Api.RichMessages.Single().RefMessageId == "REFIDX_full_alias",
            "missing or foreign quotes clarify locally, promoted mention keeps the current reference index");
        var referenced = ReadMentionRequest(env.Http.Requests[0]);
        var bot = ReadMentionRequest(env.Http.Requests[1]);
        var promoted = ReadMentionRequest(env.Http.Requests[2]);
        Require(referenced.Current.Contains("本群旧指南") && referenced.Images.Length == 1,
            "a reference ID can recover stored text and media in the same group");
        Require(bot.Current.Contains("本群 Bot 旧答复"), "bot-message reference indices survive in the delivery history");
        Require(promoted.Current.Contains("随后收到的引用内容"), "the late @ enriches the earlier full-mode row");
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var fullRow = await db.ChatMessages.AsNoTracking().SingleAsync(message => message.QqMessageIndex == "REFIDX_full_alias");
        Require(fullRow.HasAtBot && fullRow.MessageId == "late-at" && fullRow.QuotedContextJson?.Contains("TMP_full") == true,
            "a persisted upstream alias promotes one row and preserves the @ reply anchor");
        Require(await db.OutgoingReplies.CountAsync(reply => reply.Model == null && reply.State == DeliveryStates.Sent) == 2,
            "missing references are delivered as clarifications without a model charge");
    }

    private static async Task GroupMentionFollowUpsAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var now = DateTime.UtcNow;
        env.Clock.Set(new DateTimeOffset(now));
        await ConfigureMemoryAsync(env);
        using var scope = env.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        await config.SaveGroupConfigAsync(new GroupConfig { GroupId = "GROUP", IsEnabled = true, TriggerMode = 2 });
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChatMessages.AddRange(
            new ChatMessage { GroupId = "GROUP", MessageId = "prior-ask", UserId = "A", UserName = "小林",
                PlainText = "星河展览的开幕安排是什么？", HasAtBot = true, CreatedAt = now.AddMinutes(-4) },
            new ChatMessage { GroupId = "GROUP", MessageId = "ordinary-b", UserId = "B", UserName = "小林",
                PlainText = "红桥影院晚上营业", CreatedAt = now.AddMinutes(-3) },
            new ChatMessage { GroupId = "GROUP", MessageId = "ordinary-c", UserId = "C", UserName = "阿锦",
                PlainText = "春溪跑团晚饭前集合", CreatedAt = now.AddMinutes(-2) },
            new ChatMessage { GroupId = "GROUP", MessageId = "ordinary-photo", UserId = "E", UserName = "阿静",
                PlainText = "[图片]", HasImage = true, RawSegmentsJson = JsonSerializer.Serialize(new[] { MentionImage("nearby").Url }),
                CreatedAt = now.AddMinutes(-1) });
        db.OutgoingReplies.Add(new OutgoingReply
        {
            GroupId = "GROUP", ReplyToMessageId = "prior-ask", State = DeliveryStates.Sent, Model = "synthetic",
            Content = "星河展览四点开场。", CompletedAt = now.AddMinutes(-3)
        });
        db.ChatMessages.AddRange(Enumerable.Range(1, 44).Select(i => new ChatMessage
        {
            GroupId = "GROUP", MessageId = $"busy-background-{i}", UserId = "C", UserName = "阿锦",
            PlainText = $"话题无关的群聊消息 {i}", CreatedAt = now.AddMinutes(-2).AddSeconds(i)
        }));
        foreach (var (tag, text) in new[] { ("星河展览", "星河展览群约定：参观前先登记。"), ("红桥影院", "红桥影院群约定：周五购票。") })
            db.GroupMemoryItems.Add(new GroupMemoryItemEntity
            {
                GroupId = "GROUP", Content = text, TagsJson = JsonSerializer.Serialize(new[] { tag }),
                FirstSeenAt = now.AddDays(-1), LastSeenAt = now.AddDays(-1), ExpiresAt = now.AddDays(1)
            });
        await db.SaveChangesAsync();

        var handler = env.Services.GetRequiredService<MessageEventHandler>();
        var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
        await handler.HandleDispatchAsync(MentionEvent("followup-a", "A", "小林", "几点开始？"));
        await handler.HandleDispatchAsync(MentionEvent("followup-unknown", "D", "路人丁", "那这个呢？"));
        await handler.HandleDispatchAsync(MentionEvent("followup-photo", "F", "阿玉", "上面那张图是什么？"));
        await handler.HandleDispatchAsync(MentionEvent("same-name-a", "A", "小林", "请核对这件事：蓝湾展览周五开放吗？"));
        await handler.HandleDispatchAsync(MentionEvent("same-name-b", "B", "小林", "红桥影院可以订票吗？"));
        Require(queue.Snapshot().Coalesced == 0, "unrelated @ questions stay distinct even at the same nickname");
        await DrainMentionQueueAsync(queue);

        Require(env.Http.Requests.Count == 4 && env.Api.PassiveCalls == 5, "only the underdetermined question bypasses the model");
        var first = ReadMentionRequest(env.Http.Requests[0]);
        Require(first.Current.Contains("该成员的上一轮") && first.Current.Contains("星河展览四点开场") &&
            first.AllText.Contains("参观前先登记") && !first.AllText.Contains("红桥影院") && !first.AllText.Contains("春溪跑团"),
            "the previous exchange and memory both use that member's subject rather than newer speakers");
        var photo = ReadMentionRequest(env.Http.Requests[1]);
        Require(photo.Current.Contains("紧邻的群聊消息") && photo.Images.Length == 1, "one nearby recorded image resolves a visual follow-up");
        var a = ReadMentionRequest(env.Http.Requests[2]);
        var b = ReadMentionRequest(env.Http.Requests[3]);
        Require(a.Current.Contains("蓝湾") && !a.AllText.Contains("可以订票") && b.Current.Contains("可以订票") &&
            b.Current.Contains("[小林（2）]") && b.AllText.Contains("[小林（1）]"),
            "pending future questions are excluded and same-name speakers get distinct local labels");
        Require(await db.OutgoingReplies.AnyAsync(reply => reply.ReplyToMessageId == "followup-unknown" &&
            reply.State == DeliveryStates.Sent && reply.Model == null && reply.Content.Contains("你指的是哪件事")),
            "ambiguous follow-up requests clarification on the correct @");
    }

    private static async Task GroupMentionRepeatedHistoryAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
        var now = DateTime.UtcNow;
        var earlier = new ChatMessage { GroupId = "GROUP", MessageId = "separate-one", UserId = "A",
            UserName = "同名", PlainText = "继续", CreatedAt = now.AddMinutes(-1) };
        var current = new ChatMessage { GroupId = "GROUP", MessageId = "separate-two", UserId = "B",
            UserName = "同名", PlainText = "继续", CreatedAt = now };
        await repo.SaveMessagesAsync([earlier, current]);
        using var turn = new ConversationTurnScope(current.MessageId, now, current.Id);
        var context = await env.Services.GetRequiredService<IContextBuilder>().BuildGroupContextAsync("GROUP", current.PlainText, current.UserName);
        Require(context.Messages.Count(message => message.Content == "[同名]: 继续") == 2,
            "equal display text from two distinct stored rows must survive the history boundary");
    }

    private static async Task RepliesBySourceAsync()
    {
        foreach (var isPrivate in new[] { false, true })
        {
            await using var env = await TestEnvironment.CreateAsync();
            var handler = env.Services.GetRequiredService<MessageEventHandler>();
            var queue = env.Services.GetRequiredService<ConversationWorkQueue>();
            QqDispatch Input(string id, string text) => isPrivate
                ? new("C2C_MESSAGE_CREATE", id, 1, JsonSerializer.SerializeToElement(new C2cMessageEvent
                {
                    Id = id, Content = text, Author = new() { UserOpenid = "USER" }
                }))
                : MentionEvent(id, "USER", "合成用户", text);

            var first = Input("source-one", "蓝湾展览什么时候开门？");
            await handler.HandleDispatchAsync(first);
            await handler.HandleDispatchAsync(first);
            if (isPrivate) queue.TryEnqueue("u:USER", _ => Task.CompletedTask);
            await handler.HandleDispatchAsync(Input("source-two", "蓝湾展览什么时候开门？"));
            if (isPrivate) queue.TryEnqueue("u:USER", _ => Task.CompletedTask);
            await handler.HandleDispatchAsync(Input("source-three", "红桥影院什么时候开门？"));
            await DrainMentionQueueAsync(queue);

            using var scope = env.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var replies = await db.OutgoingReplies.OrderBy(r => r.ReplyToMessageId).ToListAsync();
            Require(env.Http.Requests.Count == 3 && env.Api.PassiveCalls == 3
                && replies.Select(r => r.ReplyToMessageId).SequenceEqual(["source-one", "source-three", "source-two"])
                && replies.All(r => r is { Content: "合成回复", State: DeliveryStates.Sent }),
                "equal questions with different IDs and equal answers all get deliveries; a repeated ID is handled once");
        }
    }

    private static QqDispatch MentionEvent(string id, string member, string nickname, string text, string? index = null,
        string? reference = null, List<MessageElement?>? elements = null) =>
        new("GROUP_AT_MESSAGE_CREATE", id, 1, JsonSerializer.SerializeToElement(new GroupMessageEvent
        {
            Id = id, GroupOpenid = "GROUP", Content = text,
            Author = new() { MemberOpenid = member, MemberNickname = nickname },
            MessageType = reference is not null ? 103 : 0,
            MessageScene = new() { Ext = new[] { index is null ? "" : $"msg_idx={index}", reference is null ? "" : $"ref_msg_idx={reference}" }.ToList() },
            MessageElements = elements
        }));

    private static Attachment MentionImage(string name) => new() { ContentType = "image/png", Url = $"https://qq.example.invalid/{name}.png" };

    private static async Task DrainMentionQueueAsync(ConversationWorkQueue queue)
    {
        await queue.StartAsync(default);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await queue.StopAsync(stop.Token);
    }

    private static (string Current, string AllText, string[] Images) ReadMentionRequest(FakeHttp.Request request)
    {
        using var document = JsonDocument.Parse(request.Body);
        var messages = document.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var current = messages[^1].GetProperty("content");
        if (current.ValueKind == JsonValueKind.String)
            return (current.GetString()!, string.Join('\n', messages.Select(m => m.GetProperty("content").GetString())), []);
        var parts = current.EnumerateArray().ToArray();
        var text = parts.Single(part => part.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!;
        return (text, string.Join('\n', messages[..^1].Select(m => m.GetProperty("content").GetString()).Append(text)),
            parts.Where(part => part.GetProperty("type").GetString() == "image_url")
                .Select(part => part.GetProperty("image_url").GetProperty("url").GetString()!).ToArray());
    }
}
