using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Mutter.Core.Interfaces;
using Mutter.Core.Services;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Web.Controllers;
using Mutter.Web.Models;

internal static partial class RuntimeChecks
{
    private static async Task SearchProbeContractsAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var capabilities = new AiSearchCapabilityStore();
        var compat = AddConnection("openai", "zhipu");
        var gemini = AddConnection("gemini", "custom");
        await db.SaveChangesAsync();
        using var client = new HttpClient(env.Http, disposeHandler: false);
        var runner = new WebSearchProbeRunner(client, NullLogger<WebSearchProbeRunner>.Instance);
        var controller = new ConfigController(db, capabilities);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        env.Http.Handler = (request, body, _) =>
        {
            Require(request.Headers.GetValues("X-Probe-Connection").Single() == "fixture",
                "公网网关的探测沿用保存的请求头");
            if (request.RequestUri!.AbsolutePath == "/v1/responses")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            Require(request.RequestUri.AbsolutePath == "/v1/chat/completions",
                "兼容检测沿用保存的协议、路径与请求头");
            using var document = JsonDocument.Parse(body);
            var payload = document.RootElement;
            if (!payload.TryGetProperty("tools", out var tools) || !tools[0].TryGetProperty("web_search", out var searchTool))
                return Task.FromResult(JsonReply("NO_SEARCH"));
            Require(searchTool.GetProperty("search_result").GetBoolean(), "智谱工具请求返回真实检索结果");
            var content = payload.GetProperty("messages")[0].GetProperty("content");
            var text = content.ValueKind == JsonValueKind.Array
                ? AnswerImage(content[1].GetProperty("image_url").GetProperty("url").GetString()!)
                : "News release";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    choices = new[] { new { message = new { content = text } } },
                    web_search = new[] { new { link = "https://example.invalid/news" } }
                })
            });
        };
        await using var stream = new MemoryStream();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.Response.Body = stream;
        await controller.ProbeWebSearchStream(Target(compat), runner, default);
        stream.Position = 0;
        using var reader = new StreamReader(stream, leaveOpen: true);
        var events = (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<WebSearchProbeEventDto>(line, jsonOptions)!).ToArray();
        var report = events[^1].Report!;
        Require(events[0].Type == "start" && events[^1].Type == "done" &&
                events.Count(e => e.Type == "case") == events[0].Cases!.Count &&
                env.Http.Requests.Count == 2 && report.Results[0].Status == "verified" &&
                report.Results[0].ImageStatus == "verified" && report.Results.Skip(1).All(r => r.Status == "not_tested"),
            "常见快速路径只发文字、图文各一次；流式报告明确标出未测项");
        Require(capabilities.GetProbeResult(compat.ApiBaseUrl, compat.DefaultModel, "web_search_tool", compat.Id, compat.Revision) == (true, true),
            "文字与图文的有效证据都可读回");
        Require(capabilities.GetProbeResult(compat.ApiBaseUrl, compat.DefaultModel, "web_search_tool", compat.Id, "new-version") == (false, null),
            "同一账号修改连接后不继承旧版本的检测结论");

        env.Http.Requests.Clear();
        var fullScan = Target(compat);
        fullScan.StopOnVerified = false;
        fullScan.PreferredShape = "web_search_options";
        report = (WebSearchProbeReportDto)((OkObjectResult)await controller.ProbeWebSearch(fullScan, runner, default)).Value!;
        Require(report.Results[0] is { Shape: "web_search_options", Status: "no_evidence" } &&
                report.Results[1] is { Shape: "web_search_tool", Status: "verified" } &&
                report.Results.All(r => r.Status != "not_tested") &&
                env.Http.Requests.Count == report.Results.Count + 1,
            "证据不足时继续尝试可用候选，完整检测在命中后仍扫描其余兼容形状");

        env.Http.Requests.Clear();
        env.Http.Handler = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        report = (WebSearchProbeReportDto)((OkObjectResult)await controller.ProbeWebSearch(fullScan, runner, default)).Value!;
        Require(env.Http.Requests.Count == 1 && report.Reachable && !report.AuthFailed &&
                report.Results[0].Status == "rate_limited" && report.Results.Skip(1).All(r => r.Status == "not_tested"),
            "限流后即使完整检测也停止追加请求，仍返回完整报告");
        Require(capabilities.GetProbeResult(compat.ApiBaseUrl, compat.DefaultModel, "web_search_tool", compat.Id, compat.Revision) == (true, true),
            "限流不覆盖已验证的图文能力");

        env.Http.Requests.Clear();
        env.Http.Handler = (request, _, _) => Task.FromResult(request.RequestUri!.AbsolutePath.StartsWith("/v1beta/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"candidates":[{"content":{"parts":[{"text":"没有输出图片答案"}]},
                      "groundingMetadata":{"groundingChunks":[{"web":{"uri":"https://example.invalid/news"}}]}}]}
                    """)
            });
        report = (WebSearchProbeReportDto)((OkObjectResult)await controller.ProbeWebSearch(Target(gemini), runner, default)).Value!;
        var result = report.Results.Single();
        Require(env.Http.Requests.Count == 3 && env.Http.Requests[2].Url == env.Http.Requests[1].Url &&
                env.Http.Requests[2].Body.Contains("inline_data") &&
                result.Status == "verified" && result.ImageStatus == "image_unconfirmed",
            "原生探测只回退一次路径，图文复用命中路径，缺少图片答案时保留文字验证");
        Require(capabilities.GetProbeResult(gemini.ApiBaseUrl, gemini.DefaultModel, "gemini_native", gemini.Id, gemini.Revision) == (true, null),
            "图片未确认时不记录图文失败");

        AiProviderConnectionEntity AddConnection(string protocol, string template)
        {
            var connection = new AiProviderConnectionEntity
            {
                ApiBaseUrl = "https://example.invalid/v1", ApiKey = "synthetic",
                Name = protocol, Protocol = protocol, TemplateId = template, DefaultModel = "fixture",
                ModelsJson = """[{"id":"fixture"}]""", HeadersJson = """{"X-Probe-Connection":"fixture"}"""
            };
            db.AiProviderConnections.Add(connection);
            return connection;
        }

        static WebSearchProbeDto Target(AiProviderConnectionEntity connection) => new()
        {
            ProviderConnectionId = connection.Id, ProviderConnectionVersion = connection.Revision,
            ApiBaseUrl = connection.ApiBaseUrl, ModelName = connection.DefaultModel, StopOnVerified = true
        };
    }

    private static async Task OpenAiResponsesSearchAsync()
    {
        await using var env = await TestEnvironment.CreateAsync();
        using var scope = env.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var connection = new AiProviderConnectionEntity
        {
            Name = "OpenAI fixture", Protocol = "openai", TemplateId = "openai", ApiBaseUrl = "https://api.openai.com/v1",
            ApiKey = "synthetic", DefaultModel = "gpt-6.1-terra", ModelsJson = """[{"id":"gpt-6.1-terra"}]""",
            HeadersJson = """{"X-Probe-Connection":"fixture"}"""
        };
        db.AiProviderConnections.Add(connection);
        await db.SaveChangesAsync();
        var capabilities = services.GetRequiredService<AiSearchCapabilityStore>();
        var controller = new ConfigController(db, capabilities);
        using var client = new HttpClient(env.Http, disposeHandler: false);
        var runner = new WebSearchProbeRunner(client, NullLogger<WebSearchProbeRunner>.Instance,
            services.GetRequiredService<IAiCallStore>(), env.Clock);

        const string citationUrl = "https://example.invalid/citation";
        const string sourceUrl = "https://example.invalid/source";
        env.Http.Handler = (request, body, ct) =>
        {
            Require(request.RequestUri!.AbsolutePath == "/v1/responses" &&
                request.Headers.Authorization?.Parameter == "synthetic" &&
                request.Headers.GetValues("X-Probe-Connection").Single() == "fixture",
                "探测与正式联网都走同一个 Responses 路径、凭据与请求头");
            using var doc = JsonDocument.Parse(body);
            var payload = doc.RootElement;
            Require(payload.GetProperty("tools")[0].GetProperty("type").GetString() == "web_search"
                && payload.GetProperty("include")[0].GetString() == "web_search_call.action.sources"
                && !payload.GetProperty("store").GetBoolean() && !payload.TryGetProperty("temperature", out _),
                "Responses 请求使用官方联网工具、来源字段和无状态设置");
            var input = payload.GetProperty("input");
            var content = input[input.GetArrayLength() - 1].GetProperty("content");
            var text = "News release";
            if (content.ValueKind == JsonValueKind.Array)
            {
                var imagePart = content[1];
                Require(imagePart.GetProperty("type").GetString() == "input_image", "图片遵循 Responses 格式");
                text = AnswerImage(imagePart.GetProperty("image_url").GetString()!);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    status = "completed",
                    output = new object[]
                    {
                        new { type = "reasoning", summary = new[] { new { text = "hidden" } } },
                        new { type = "web_search_call", status = "completed",
                            action = new { type = "search", sources = new[] { new { type = "url", url = sourceUrl } } } },
                        new { type = "message", content = new[] { new { type = "output_text", text,
                            annotations = new[] { new { type = "url_citation", url = citationUrl } } } } }
                    },
                    usage = new { input_tokens = 13, output_tokens = 7 }
                })
            });
        };

        var result = (OkObjectResult)await controller.ProbeWebSearch(new WebSearchProbeDto
        {
            ProviderConnectionId = connection.Id, ProviderConnectionVersion = connection.Revision,
            ApiBaseUrl = connection.ApiBaseUrl, ModelName = connection.DefaultModel
        }, runner, default);
        var row = ((WebSearchProbeReportDto)result.Value!).Results.Single();
        Require(row is { Status: "verified", ImageStatus: "verified", Endpoint: OpenAiResponsesSearch.Endpoint,
                    Shape: OpenAiResponsesSearch.Shape } && env.Http.Requests.Count == 2 &&
                env.Http.Requests.All(r => r.Body.Contains("\"tool_choice\":\"required\"", StringComparison.Ordinal)),
            "OpenAI 官方地址各发一次强制文字与图文探测，报告提供可选用的策略");

        var input = new AiConfigInputDto
        {
            ProviderConnectionId = connection.Id, ProviderConnectionVersion = connection.Revision,
            ModelName = connection.DefaultModel, WebSearchEndpoint = row.Endpoint, WebSearchShape = row.Shape,
            WebSearchEnabled = true, MaxTokens = 2048
        };
        Require(await controller.UpdateAiConfig(input) is NoContentResult, "OpenAI 兼容连接可选用 Responses 策略");
        var config = await services.GetRequiredService<IConfigRepository>().GetAiConfigAsync()
            ?? throw new InvalidOperationException("未保存 AI 配置");
        Require(config.WebSearchVerifiedAt is not null && config.WebSearchImageCapable == true &&
            AiChatService.HasConfiguredSearch(config), "重新读回配置后可用于实际请求");

        var chat = services.GetRequiredService<IAiChatService>();
        var reply = await chat.ChatAsync("系统提示", [("user", "帮我搜一下新闻")], config);
        Require(reply.Content == "News release" && reply.GroundedUrls.SequenceEqual([citationUrl, sourceUrl]) &&
                reply.PromptTokens == 13 && reply.CompletionTokens == 7 &&
                env.Http.Requests[^1].Body.Contains("\"tool_choice\":\"auto\"", StringComparison.Ordinal),
            "普通搜索回复允许模型按需搜索，并映射正文、结构化来源和用量");
        await chat.ChatWithSearchQueryAsync("系统提示", [("user", "核实最近的消息")], config, "科技新闻");
        Require(env.Http.Requests.Count == 4 &&
                env.Http.Requests[^1].Body.Contains("\"tool_choice\":\"required\"", StringComparison.Ordinal),
            "明确核实请求强制执行搜索");
        Require(await db.AiCallRecords.CountAsync(call => call.Transport == OpenAiResponsesSearch.Endpoint &&
                    call.State == "success" && call.PromptTokens == 13 && call.CompletionTokens == 7) == 4,
            "探测与正式请求均使用 Responses 的用量字段记账");

        env.Http.Handler = (request, _, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/v1/responses"
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : JsonReply("普通回复"));
        reply = await chat.ChatAsync("系统提示", [("user", "帮我搜一下新闻")], config);
        Require(reply.Content == "普通回复" && env.Http.Requests.Count == 6 &&
                env.Http.Requests[^1].Url.AbsolutePath == "/v1/chat/completions" &&
                !env.Http.Requests[^1].Body.Contains("\"tools\"", StringComparison.Ordinal),
            "Responses 明确不可用时回退一次不带检索工具的普通聊天");
    }

    private static string AnswerImage(string dataUrl)
    {
        var png = Convert.FromBase64String(dataUrl[(dataUrl.IndexOf(',') + 1)..]);
        var colors = new List<string>();
        for (var offset = 41; offset < 53; offset += 3)
        {
            colors.Add(Convert.ToHexString(png.AsSpan(offset, 3)) switch
            {
                "FF0000" => "red", "00B000" => "green", "003BFF" => "blue", "FFEB00" => "yellow",
                "FF8500" => "orange", "8E27CC" => "purple", "FFFFFF" => "white", "000000" => "black",
                _ => throw new InvalidOperationException("未知的探测图颜色")
            });
        }
        return "COLORS: " + string.Join(", ", colors) + "\nNews release";
    }
}
