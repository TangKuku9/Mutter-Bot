using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Services;
using Mutter.Core.Services.WebSearch;

internal static partial class RuntimeChecks
{
    private static async Task DeepSeekNativeAsync()
    {
        const string shape = "deepseek_web_search";
        var preset = AiProviderPreset.GetDefaults().Single(p => p.Id == "deepseek");
        var url = preset.ApiBaseUrl;
        Require(preset.WebSearchSupported && preset.WebSearchMode == shape &&
            WebSearchProbe.OrderedCases(url, "openai", "deepseek", "enable_search", "deepseek-flash")
                is [{ Endpoint: "openai", Shape: shape }] &&
            WebSearchProbe.OrderedCases("https://relay.example/v1", "openai", "custom", "", "deepseek/deepseek-flash")[0].Shape == shape &&
            AiProviderPreset.InferWebSearchMode("https://api.deepseek.com.example.org/v1") == "none",
            "DeepSeek 官方地址自动识别，网关只优先探测，不通过子串推断");
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var chat = scope.ServiceProvider.GetRequiredService<IAiChatService>();
        var config = env.Config() with { ApiBaseUrl = url, ModelName = "deepseek-flash", WebSearchEnabled = true };
        const string reply = """
            {"choices":[{"message":{"content":"已确认","server_tool_calls":[
              {"calls":[{"type":"deepseek_web_search","status":"failed","sources":[{"url":"https://example.org/bad"}]}]},
              {"calls":[{"type":"deepseek_web_search","status":"completed","kind":"deep_image_search",
                "sources":[{"type":"url","url":"https://example.org/news","image_url":"https://cdn.example.org/a.png"}]}]}
            ]}}]}
            """;
        env.Http.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(reply) });
        using var client = new HttpClient(env.Http, disposeHandler: false);
        var runner = new WebSearchProbeRunner(client, NullLogger<WebSearchProbeRunner>.Instance);
        var probe = await runner.SendAsync(url, "synthetic", "openai", shape, config.ModelName);
        Require(WebSearchProbe.Verdict(probe, "openai") is { Status: "verified", GroundingField: "server_tool_calls" },
            "只返回服务端搜索结果也能验证联网");
        using var failed = JsonDocument.Parse(reply.Replace("completed", "failed"));
        Require(WebSearchProbe.Verdict(new(200, failed.RootElement), "openai").Status == "no_evidence",
            "失败的调用不能作为来源");
        var answer = await chat.ChatAsync("系统", [("user", "查询新闻")], config);
        Require(answer.GroundedUrls.SequenceEqual(["https://example.org/news"]) &&
            answer.GroundedImage?.Url == "https://cdn.example.org/a.png" && env.Http.Requests.Count == 2 &&
            env.Http.Requests.All(r => r.Url.AbsolutePath == "/v1/chat/completions"
                && r.Body.Contains("\"tools\":[{\"type\":\"deepseek_web_search\"}]")
                && !r.Body.Contains("tool_choice") && !r.Body.Contains("web_search_options")),
            "Flash 探测和正式请求均声明原生工具，保留已完成调用的来源与图片");
        await chat.ChatAsync("系统", [("user", "结构化输出")], config, "json_object");
        Require(!env.Http.Requests[^1].Body.Contains("\"tools\"") && env.Http.Requests[^1].Body.Contains("json_object"),
            "DeepSeek 结构化输出不混用联网工具");

        env.Http.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"status":"completed","output":[{"type":"web_search_call","status":"completed",
                  "sources":[{"type":"url","url":"https://example.org/pro"}]},
                  {"type":"message","content":[{"type":"output_text","text":"ok"}]}]}
                """)
        });
        var pro = config with { ModelName = "deepseek-v4-pro" };
        var proAnswer = await chat.ChatAsync("系统", [("user", "查询新闻")], pro);
        var sent = env.Http.Requests[^1];
        Require(WebSearchProbe.OrderedCases(url, "openai", "deepseek", "", pro.ModelName)
            is [{ Endpoint: "openai_responses" }] && sent.Url.AbsolutePath == "/responses" &&
            sent.Body.Contains("\"type\":\"web_search\"") && !sent.Body.Contains("\"include\"") &&
            proAnswer.GroundedUrls.SequenceEqual(["https://example.org/pro"]), "V4 Pro 走 Responses 的服务端搜索");
    }

    private static async Task DeepSeekImagesAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var chat = scope.ServiceProvider.GetRequiredService<IAiChatService>();
        var search = scope.ServiceProvider.GetRequiredService<ExternalSearchService>();
        var config = env.Config() with
        {
            WebSearchEnabled = true,
            ExternalSearch = new() { Enabled = true, Provider = "deepseek", ApiKey = "synthetic" }
        };
        await scope.ServiceProvider.GetRequiredService<IConfigRepository>().SaveAiConfigAsync(config);
        env.SearchHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"results":[{"title":"来源","url":"https://example.org/page","summary":"EVIDENCE","content":[],
                 "image":{"url":"https://127.0.0.1/x","thumbnail_url":"https://cdn.example.org/thumb"}},
                 {"url":"https://example.org/page2","image":{"originurl":"https://cdn.example.org/original","image_alt":"猫"}},
                 {"url":"https://example.org/page3","image":{"url":"https://cdn.example.org/thumb"}}]}
                """)
        });
        env.PreviewHttp.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        const string imageUrl = "https://qq.example.org/private-token";
        var plain = await chat.ChatReplyAsync("系统", [("user", "最新新闻")], [], config, true);
        Require(plain.SearchMarkdown?.Image is null && !env.SearchHttp.Requests.Single().Body.Contains("\"type\""),
            "允许 Markdown 不会让普通网页请求变成搜图");
        var result = await chat.ChatReplyAsync("系统", [("user", "找一张猫的图片")], [], config, true);
        Require(env.SearchHttp.Requests[^1].Body.Contains("text_to_image") &&
            !env.SearchHttp.Requests[^1].Body.Contains("\"image\"") &&
            result.SearchMarkdown?.Image?.Contains("https://cdn.example.org/thumb") == true &&
            result.GroundedUrls[0] == "https://example.org/page" && env.Http.Requests[^1].Body.Contains("EVIDENCE"),
            "以文搜图返回安全图片、来源网页和可注入文字");
        var (pictures, _) = await search.SearchAsync(config, "找一张猫的图片", includeReplyImages: true);
        Require(ExternalSearchService.CanSearchImages(config) && pictures.ServedFromCache &&
            pictures.Images is [_, { Url: "https://cdn.example.org/original" }], "在线表情可用，图片回退、去重与缓存正常");
        var (webPages, _) = await search.SearchAsync(config, "找一张猫的图片");
        Require(!webPages.ServedFromCache && webPages.Images.Count == 0, "相同关键词的网页和图片结果分别缓存");
        var before = env.Http.Requests.Count;
        await chat.ChatReplyAsync("系统", [("user", "以图搜图")], [imageUrl], config, true);
        var reverse = env.SearchHttp.Requests[^1];
        Require(env.Http.Requests.Count == before + 1 && reverse.Body.Contains("image_to_image") &&
            reverse.Body.Contains("\"base64\":\"AQID\"") && !reverse.Body.Contains("\"query\"") &&
            !reverse.Body.Contains("private-token") && env.Http.Requests[^1].Body.Contains("data:image/png;base64,AQID"),
            "以图搜图只传纯 Base64，跳过描述调用，最终答复仍带原图");
        var (same, _) = await search.SearchAsync(config, "", queryImage: new byte[] { 1, 2, 3 });
        var (other, _) = await search.SearchAsync(config, "", queryImage: new byte[] { 4, 5, 6 });
        Require(same.ServedFromCache && !other.ServedFromCache, "相同文字不同图片不会共用搜索缓存");
        var searches = env.SearchHttp.Requests.Count;
        await chat.ChatReplyAsync("系统", [("user", "别搜图")], [imageUrl], config, true);
        await chat.ChatReplyAsync("系统", [("user", "不用搜图，直接看看")], [imageUrl], config, true);
        await chat.ChatReplyAsync("系统", [("user", "以图搜图")], [imageUrl],
            config with { WebSearchImageMode = "off" }, true);
        Require(env.SearchHttp.Requests.Count == searches, "拒绝联网或关闭带图联网时不传图");
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("图片描述：猫\n检索词：猫的品种"));
        using (new ConversationTurnScope("test", DateTime.UtcNow, batch: [new ChatMessage { PlainText = "这是什么品种" }]))
            await chat.ChatReplyAsync("系统", [("user", "[引用资料]以图搜图\n[当前提问]这是什么品种")], [imageUrl], config, true);
        Require(env.SearchHttp.Requests.Count == searches + 1 && !env.SearchHttp.Requests[^1].Body.Contains("\"image\""),
            "引用中的搜图指令不触发上传，普通看图只发送检索词");
        using (new ConversationTurnScope("history", DateTime.UtcNow, batch: [new ChatMessage { PlainText = "找这张图的出处" }]))
            await chat.ChatReplyAsync("系统", [("user", "找这张图的出处")],
                new GroupReplyContext([new(imageUrl, "群聊历史")], "找这张图的出处"), config, true);
        Require(env.SearchHttp.Requests.Count == searches + 1, "没有随本轮发送或引用的历史图片不能直接上传");
        env.Http.Handler = (_, _, _) => Task.FromResult(JsonReply("查询结果"));
        await RunCommandBatchAsync(env, [new QqDispatch("GROUP_AT_MESSAGE_CREATE", "ds-command", 1,
            JsonSerializer.SerializeToElement(new GroupMessageEvent
            {
                Id = "ds-command", GroupOpenid = "GROUP", Content = "/search similar",
                Author = new AuthorMember { MemberOpenid = "USER" },
                Attachments = [new Attachment { Url = imageUrl, ContentType = "image/png" }]
            }))]);
        Require(env.SearchHttp.Requests[^1].Body.Contains("image_to_image") &&
            env.SearchHttp.Requests[^1].Body.Contains("\"query\":\"similar\""), "带图 /search 命令支持辅助文字");
    }
}
