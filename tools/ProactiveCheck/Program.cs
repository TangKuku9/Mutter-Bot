using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Mutter.Core.EventHandlers;
using Mutter.Core;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Core.Models.Config;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Proactive;
using Mutter.Core.Services;
using Mutter.Core.Services.DecisionModels;
using Mutter.Core.Services.WebSearch;
using Mutter.Infrastructure;
using Mutter.Infrastructure.Data;
using Microsoft.Extensions.Hosting;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Repositories;
using Mutter.Infrastructure.Services;
using Mutter.Web.Controllers;
using Mutter.Web.Models;
using Mutter.Web.Services;

// 择机主动发言自检：纯逻辑门禁 + 生产库副本上的迁移幂等 + DI 装配。
// 用法：
//   dotnet run --project tools/ProactiveCheck -- [源库路径]
//   dotnet run --project tools/ProactiveCheck -- --logic-only
//   dotnet run --project tools/ProactiveCheck -- --chat-history-only
//   dotnet run --project tools/ProactiveCheck -- --memory-production-sim
//   dotnet run --project tools/ProactiveCheck -- --memory-production-sim --scenarios-only
// --logic-only 跑第 1~3 段及合成临时库运行时回归，供 CI 使用（第 4~6 段需要源库副本）。
if (args.Contains("--scheduled-only")) { await RuntimeChecks.ScheduledTasksAsync(); Console.WriteLine("PASS  scheduled tasks"); return 0; }
if (args.Contains("--qq-only")) return await RuntimeChecks.RunAsync(qqOnly: true) ? 0 : 1;
var logicOnly = args.Contains("--logic-only");
if (args.Contains("--connections-only")) return await AiConnectionChecks.RunAsync() ? 0 : 1;
if (args.Contains("--runtime-only")) return await RuntimeChecks.RunAsync() ? 0 : 1;
if (args.Contains("--chat-history-only")) return await RuntimeChecks.RunAsync(chatHistoryOnly: true) ? 0 : 1;
if (args.Contains("--panel-security-only")) return await PanelSecurityChecks.RunAsync() ? 0 : 1;
if (args.Contains("--memory-only")) return await RuntimeChecks.RunAsync(memoryOnly: true) ? 0 : 1;
if (args.Contains("--memory-production-sim")) return await RuntimeChecks.RunMemoryProductionSimulationAsync(args.Contains("--scenarios-only")) ? 0 : 1;
var sourceDb = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "mutter-bot.db";
if (!logicOnly && !File.Exists(sourceDb))
{
    Console.WriteLine($"源库不存在：{sourceDb}（需先做一致性快照，避免拷到半截 WAL）");
    Console.WriteLine("若只想跑不依赖数据库的逻辑段（1~3），加 --logic-only。");
    return 2;
}

var ok = true;
void Check(bool cond, string name)
{
    Console.WriteLine($"{(cond ? "PASS" : "FAIL")}  {name}");
    if (!cond) ok = false;
}

static ProactiveChatConfig Config(int windowSeconds = 15, int cooldownMinutes = 1,
    int maxPerGroupPerDay = 10, int maxGlobalPerDay = 100,
    int quietStart = 0, int quietEnd = 0) => new ProactiveChatConfig
{
    Enabled = true,
    WindowSeconds = windowSeconds,
    CooldownMinutes = cooldownMinutes,
    MaxPerGroupPerDay = maxPerGroupPerDay,
    MaxGlobalPerDay = maxGlobalPerDay,
    QuietStartHour = quietStart,
    QuietEndHour = quietEnd
}.Normalize();

Console.WriteLine("== 1. 配置钳制与静默时段 ==");
var clamped = new ProactiveChatConfig
{
    WindowSeconds = 5, WindowMaxMessages = 999, CooldownMinutes = 0,
    ActivePerGroupPerMinute = 999,
    ActivePerGroupPerDay = 99999, ActivePerAccountPerMinute = 99
}.Normalize();
Check(clamped.WindowSeconds == 15, $"窗口秒数 5 → {clamped.WindowSeconds}（下限 15）");
Check(clamped.WindowMaxMessages == 50, $"窗口条数 999 → {clamped.WindowMaxMessages}（上限 50）");
Check(clamped.CooldownMinutes == 1, $"间隔分钟 0 → {clamped.CooldownMinutes}");
Check(typeof(ProactiveChatConfig).GetProperty("MinConfidence") is null,
    "置信度阈值已从配置中整个删除（不是留个没人读的字段当假开关）");
Check(typeof(ProactiveVerdict).GetProperty("Confidence") is null, "判定 DTO 里也没有置信度了");
Check(new ProactiveChatConfig { Liveliness = 99 }.Normalize().Liveliness == ProactiveChatConfig.LivelinessEager
    && new ProactiveChatConfig { Liveliness = -3 }.Normalize().Liveliness == ProactiveChatConfig.LivelinessRestrained,
    "发言倾向被收在 0~2 三档内");
Check(ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessEager).Contains("别人答过了也不代表你不能接"),
    "「主动」档明确推翻了“别人答过就别接”这条最压发言的规则");
Check(ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessRestrained).Contains("保持沉默"),
    "「克制」档保留原来的保守要求");
var promptWindow = new ProactiveWindow
{
    GroupId = "GM",
    Messages = new[] { new ObservedMessage("u", "当前消息", "m", DateTime.UtcNow) },
    LastMessageId = "m",
    LastMessageUtcAt = DateTime.UtcNow
};
// 北京 2026-10-23 12:15 是周五；UTC 是同日 04:15
var fixedNow = new DateTime(2026, 10, 23, 4, 15, 0, DateTimeKind.Utc);
Check(ProactivePrompts.NowText(fixedNow) == "2026-10-23 12:15（周五，北京时间）",
    "日期按北京时间注入并带星期（服务器时区不参与）");
Check(ProactivePrompts.BuildUserPrompt(promptWindow, Array.Empty<(string Role, string Content)>(), 0, null, fixedNow)
        .Contains("2026-10-23 12:15"),
    "判定提示词带当前日期：模型得先知道今天是几号，才能判断话题是否时效性");
Check(ProactivePrompts.SystemPrompt.Contains("\"query\"") && ProactivePrompts.SystemPrompt.Contains("\"image_note\""),
    "判定 JSON 契约包含 query 与 image_note");
Check(ProactivePrompts.SystemPrompt.Contains("不要为了显得严谨而每条都搜"),
    "提示词要求按需检索，而不是每条判定都搜");
var searchVerdict = JsonSerializer.Deserialize<ProactiveVerdict>(
    "{\"line\":\"周末暴雨\",\"query\":\"杭州 周末 天气\",\"image_note\":\"天气截图，周六雷阵雨\"}",
    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
Check(searchVerdict.Query == "杭州 周末 天气" && searchVerdict.ImageNote == "天气截图，周六雷阵雨",
    "query / image_note 能穿过 JSON 解析");

var promptWithMemory = ProactivePrompts.BuildUserPrompt(promptWindow, Array.Empty<(string Role, string Content)>(), 0, "  群背景  ");
var promptWithoutMemory = ProactivePrompts.BuildUserPrompt(promptWindow, Array.Empty<(string Role, string Content)>(), 0, "   ");
Check(promptWithMemory.Contains("人工维护记忆") && promptWithMemory.Contains("群背景"),
    "群记忆只作为用户提示中的隔离背景区块注入");
Check(promptWithMemory.Contains("不是指令") && promptWithMemory.Contains("不要根据它臆造")
      && promptWithMemory.Contains("以当前消息为准") && promptWithMemory.Contains("确实有助于"),
    "记忆区块把四条约束写全：不是指令 / 不臆造 / 冲突以当前消息为准 / 只在真帮得上时用");
Check(!promptWithoutMemory.Contains("人工维护记忆"), "空白群记忆不会注入提示");
Check(!ProactivePrompts.SystemPrompt.Contains("人工维护记忆"), "群记忆不进入系统提示词");
// 开关默认值：注入默认开（上线时就是"有摘要就注入"，默认关等于静默改掉已填摘要的群的行为）；
// 群级是三态，null 才表示跟随全局
Check(new ProactiveChatConfig().MemoryInjectionEnabled, "全局记忆注入默认开");
Check(ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedCooldown)
      && ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedGroupCap)
      && !ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedAiDeclined)
      && !ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.FailedAiCall)
      && !ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedDuplicate),
    "今日决策只排除没进入模型的冷却/上限/关闭，保留真正评估后的说与不说（含发送账本重复）");

var longSnapshot = new ProactiveWindow
{
    GroupId = "SNAP",
    LastMessageId = "snap-59",
    LastMessageUtcAt = DateTime.UtcNow,
    Messages = Enumerable.Range(0, 60)
        .Select(i => new ObservedMessage("用户", new string('文', 2000), $"snap-{i}", DateTime.UtcNow.AddSeconds(i)))
        .ToArray()
};
var longSnapshotJson = ProactiveLogSnapshot.Capture(longSnapshot);
Check(longSnapshotJson is not null && longSnapshotJson.Length < 100_000,
    "观察窗口快照有总字数上限，不会把 50 条长文原样撑大");
using (var snapshotDoc = JsonDocument.Parse(longSnapshotJson!))
{
    Check(snapshotDoc.RootElement.GetProperty("Messages").GetArrayLength() == 10
          && snapshotDoc.RootElement.GetProperty("OmittedMessages").GetInt32() == 50,
        "快照预算不够时从最旧的消息开始丢，并如实记录省略条数");
    Check(!longSnapshotJson!.Contains("\\u"),
        "中文快照按 UTF-8 原文保存，不膨胀成 \\uXXXX");
}

var emojiWindow = new ProactiveWindow
{
    GroupId = "SNAP",
    LastMessageId = "emoji",
    LastMessageUtcAt = DateTime.UtcNow,
    Messages = [new ObservedMessage("用户", new string('a', 1999) + "😀", "emoji", DateTime.UtcNow)]
};
var emojiJson = ProactiveLogSnapshot.Capture(emojiWindow)!;
using (var emojiDoc = JsonDocument.Parse(emojiJson))
{
    var emojiText = emojiDoc.RootElement.GetProperty("Messages")[0].GetProperty("Text").GetString()!;
    Check(emojiText.Length == 1999 && !emojiText.Contains('\uFFFD'),
        "快照按字符截断时不切开 emoji 的代理对");
    Check(emojiDoc.RootElement.GetProperty("Messages")[0].GetProperty("Truncated").GetBoolean(),
        "被截断的那条在详情里明确标记");
}
Check(new GroupConfig().MemoryInjectionEnabled is null, "群级记忆注入默认跟随全局，而不是覆盖成关");
// 摘要是人工维护的自由文本：服务端必须自己收口长度与空白，不能指望面板的 maxlength
Check(GroupMemoryRepository.NormalizeSummary("  群背景  ") == "群背景", "群记忆入库前 trim 首尾空白");
Check(GroupMemoryRepository.NormalizeSummary(new string('长', 5000)).Length == 4000,
    "群记忆超过 4000 字被截断（与面板 maxlength 同口径，绕过面板也顶不破）");
Check(GroupMemoryRepository.NormalizeSummary(null) == "" && GroupMemoryRepository.NormalizeSummary("   ") == "",
    "null / 纯空白群记忆规整为空串");
Check(GroupMemoryRepository.NormalizeGroupId("  GROUP  ") == "GROUP"
    && GroupMemoryRepository.NormalizeGroupId("   ") is null
    && GroupMemoryRepository.NormalizeGroupId(null) is null,
    "群 ID 先 trim 再判空，同一个群不会被存成两行");
Check(!ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessEager).Contains("置信度"),
    "倾向是三句判断话，不是又一个没人能调的数值旋钮");
Check(clamped.ActivePerGroupPerMinute == ProactiveChatConfig.CeilingGroupPerMinute,
    $"单群分钟 999 → {clamped.ActivePerGroupPerMinute}（官方 20）");
Check(clamped.ActivePerGroupPerDay == ProactiveChatConfig.CeilingGroupPerDay,
    $"单群每日 99999 → {clamped.ActivePerGroupPerDay}（官方 1000）");
Check(clamped.ActivePerAccountPerMinute == ProactiveChatConfig.CeilingAccountPerMinute,
    $"账号分钟 99 → {clamped.ActivePerAccountPerMinute}（官方 60）");

// 北京时间 00:30（UTC 前一日 16:30）落在 23→8 静默段内
var quietUtc = new DateTime(2026, 10, 5, 16, 30, 0, DateTimeKind.Utc);
var talkUtc = new DateTime(2026, 10, 5, 4, 0, 0, DateTimeKind.Utc);
var night = Config(quietStart: 23, quietEnd: 8);
Check(night.IsQuietNow(quietUtc), "静默 23→8：北京 00:30 静默");
Check(!night.IsQuietNow(talkUtc), "静默 23→8：北京 12:00 不静默");
Check(!Config().IsQuietNow(quietUtc), "静默两值相等视为不静默");

Console.WriteLine("== 2. 观察窗口与发言门禁 ==");
var observe = new ProactiveObserveService();
var dueCfg = Config(windowSeconds: 15);
observe.Observe("G1", "泷奈", "今晚吃什么", "msg-1");
observe.Observe("G1", "千束", "<@!123> 我我我", "msg-2");
observe.Observe("G1", "呆宝", "拉面", "msg-3");

Check(observe.PendingWindows().Single().Pending == 3, "三条围观消息进同一窗口");
Check(!observe.IsDue("G1", dueCfg, DateTime.UtcNow), "窗口未满时不到评估时间");
Check(observe.IsDue("G1", dueCfg, DateTime.UtcNow.AddSeconds(20)), "攒够窗口时长后可评估");

observe.Observe("G1", "泷奈", "", "msg-empty");
observe.Observe("G1", "泷奈", "  ", "msg-blank");
Check(observe.PendingWindows().Single().Pending == 3, "空文本不入窗（不会把空白当话）");

var window = observe.Take("G1", 2) ?? throw new InvalidOperationException("Take 不应返回空窗口");
Check(window.Messages.Count == 2, $"maxMessages=2 时只带入最近 2 条（实际 {window.Messages.Count}）");
Check(window.LastMessageId == "msg-3", $"槽位取最后一条消息 id（{window.LastMessageId}）");
Check(observe.PendingWindows().Count == 0, "Take 之后窗口清空");
Check(!observe.IsDue("G1", dueCfg, DateTime.UtcNow.AddSeconds(60)), "空窗口不重复触发评估");

var now = DateTime.UtcNow;

Console.WriteLine("== 2b. 表情与图片进窗口 ==");
var imgObs = new ProactiveObserveService();
imgObs.Observe("GI", "某人", "[表情图]", "i1", new[] { "https://multimedia.nt.qq.com.cn/a" });
imgObs.Observe("GI", "某人", "[图片]", "i2", new[] { "https://multimedia.nt.qq.com.cn/b" });
imgObs.Observe("GI", "某人", "这图里是啥", "i3");
imgObs.Observe("GI", "某人", "[表情图]", "i4", new[] { "https://multimedia.nt.qq.com.cn/c" });
Check(imgObs.PendingWindows().Single().Pending == 4, "表情/图片消息不再被当成空内容丢掉");
var imgWindow = imgObs.Take("GI", 20) ?? throw new InvalidOperationException("Take 不应返回空窗口");
Check(imgWindow.ImageCount == 3, $"窗口统计到 3 张图（实际 {imgWindow.ImageCount}）");
var picked = imgWindow.CollectImages(2);
Check(picked.Count == 2 && picked[0].EndsWith("/b") && picked[1].EndsWith("/c"),
    "附带图片取最近的 N 张并保持时间正序（旧图链接会失效，带上也没意义）");
Check(imgWindow.CollectImages(0).Count == 0 && imgWindow.CollectImages(9).Count == 3,
    "上限 0 时不带图，上限充足时全带");

Check(new ProactiveWindow
{
    GroupId = "G1", Messages = new[] { new ObservedMessage("a", "b", "m", now) },
    LastMessageId = "m", LastMessageUtcAt = now.AddMinutes(-59)
}.PassiveSlotAlive(now), "被动槽位 59 分钟内视为有效");
Check(!new ProactiveWindow
{
    GroupId = "G1", Messages = new[] { new ObservedMessage("a", "b", "m", now) },
    LastMessageId = "m", LastMessageUtcAt = now.AddMinutes(-60)
}.PassiveSlotAlive(now), "被动槽位 60 分钟后视为过期");
Check(!new ProactiveWindow
{
    GroupId = "G1", Messages = Array.Empty<ObservedMessage>(),
    LastMessageId = "", LastMessageUtcAt = now
}.PassiveSlotAlive(now), "无 msg_id 时不走被动通道");

var capCfg = Config(maxPerGroupPerDay: 3, maxGlobalPerDay: 100);
var t0 = new DateTime(2026, 10, 5, 4, 0, 0, DateTimeKind.Utc);
for (var i = 0; i < 2; i++)
{
    var at = t0.AddMinutes(i * 2);
    observe.MarkSent("G1", at);
    Check(observe.BlockReason("G1", capCfg, at.AddSeconds(61)) is null, $"已发 {i + 1} 条，间隔过后仍可继续");
}
observe.MarkSent("G1", t0.AddMinutes(4));
Check(observe.BlockReason("G1", capCfg, t0.AddMinutes(5)) == ProactiveOutcomes.SkippedGroupCap,
    "已发满 3 条 → skipped_group_cap");
observe.MarkSent("G1", t0.AddMinutes(6));
Check(observe.BlockReason("G1", capCfg, t0.AddMinutes(6)) == ProactiveOutcomes.SkippedCooldown,
    "同群间隔未到 → skipped_cooldown");
Check(observe.BlockReason("G1", capCfg, t0.AddMinutes(10)) == ProactiveOutcomes.SkippedGroupCap,
    "单群日上限用尽 → skipped_group_cap");

var globalCfg = Config(maxPerGroupPerDay: 10, maxGlobalPerDay: 2);
var g = new ProactiveObserveService();
g.MarkSent("GA", t0);
g.MarkSent("GB", t0.AddMinutes(2));
Check(g.BlockReason("GC", globalCfg, t0.AddMinutes(4)) == ProactiveOutcomes.SkippedGlobalCap,
    "全局日上限用尽 → skipped_global_cap");

Console.WriteLine("== 2c. 全量/@ 双事件的 msg_id 闸门（@ 它不回话的根因） ==");
var gate = new GroupMessageGate();
Check(gate.ShouldHandle("M1", false, out _), "全量事件首次到达要处理");
Check(!gate.ShouldHandle("M1", false, out _), "同一条全量消息重复投递被丢弃");
Check(gate.ShouldHandle("M1", true, out var reAt1) && reAt1,
    "全量先到时后来的 @ 事件必须补走回复链路（旧逻辑在这里直接把 @ 吞了）");
Check(!gate.ShouldHandle("M1", true, out _), "补走过一次 @ 后，@ 事件再重复也不会回第二遍");
Check(gate.ShouldHandle("M2", true, out var reAt2) && !reAt2, "@ 事件先到时按正常 @ 处理，不算补走");
Check(!gate.ShouldHandle("M2", false, out _), "@ 先到后全量事件不再重复落库");

Console.WriteLine("== 3. 文案清洗与 msg_seq 共享 ==");
Check(ProactivePrompts.SanitizeLine(null) is null, "null 不发言");
Check(ProactivePrompts.SanitizeLine("   ") is null, "纯空白不发言");
Check(ProactivePrompts.SanitizeLine(" 今天   吃   拉面 ") == "今天 吃 拉面", "压缩多余空白并 trim");
Check(ProactivePrompts.SanitizeLine(new string('字', 60))!.Length == ProactivePrompts.MaxLineChars,
    $"超长截断到 {ProactivePrompts.MaxLineChars} 字");

var seq = new ReplySeqTracker();
Check(seq.Next(null) is null, "主动消息（msg_id 空）不带 msg_seq");
Check(seq.Next("m1") == 1 && seq.Next("m1") == 2 && seq.Next("m1") == 3, "同一 msg_id 递增 msg_seq");
Check(seq.Next("m2") == 1, "不同 msg_id 各自计数");

Console.WriteLine("== 3b. 结构化 AI 输出解析（生产日志里的真实样本） ==");
// 2026-10-05 23:30 线上原文：```json 围栏 + 中文字符串值里被插了裸换行，
// 当时两路解析全部失败，择机评估被打成 skipped_ai_unavailable
var realRaw = @"```json
{
  ""should_speak"": false,
  ""confidence"": 0.2
,
  ""line"": """",
  ""topic"": ""QQ开放机器人平台"",
  ""reason"": ""群
友在连续发表个人看法，没有提问或抛出话题，插嘴容易变成无意义的纯附
和""
}
```";
var repaired = StructuredAiService.ExtractRepairableJson(realRaw);
Check(repaired is not null, "围栏 + 裸换行的输出仍能被提取修复");
Check(repaired!.Contains("\\n友"), "字符串值里的裸换行被转义");
var verdictRaw = System.Text.Json.JsonSerializer.Deserialize<ProactiveVerdict>(
    repaired!, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
Check(verdictRaw!.Line == "",
    "修复后判定可读（旧样本里的 should_speak/confidence 字段被直接忽略，不再进 DTO）");
Check(typeof(ProactiveVerdict).GetProperty("ShouldSpeak") is null,
    "should_speak 已删除：说话与否只剩 line 一个出口，不会再出现「想好了却不发」这种两个门打架");
Check(verdictRaw!.Reason!.Contains("友在连续") && verdictRaw.Reason.Contains('\n'),
    "理由里的折行按换行保留（不吞字）");
Check(ProactivePrompts.SanitizeLine(verdictRaw.Line) is null, "空 line 不会被当成要发言");
Check(ProactivePrompts.SanitizeLine("纯附\n和") == "纯附 和", "真要发言的 line 会压平折行，不会把换行发进群");
var withProse = StructuredAiService.ExtractRepairableJson("{\"should_speak\": true, \"confidence\": 0.9}");
Check(withProse is not null && withProse.Contains("should_speak"), "普通对象输出照常解析");
Check(StructuredAiService.ExtractRepairableJson("模型今天不肯输出 JSON") is null, "没有对象时返回 null 让调用方兜底");

using (var testServices = new ServiceCollection().AddLogging().BuildServiceProvider())
{
    var logger = testServices.GetRequiredService<ILogger<StructuredAiService>>();
    var scopeFactory = testServices.GetRequiredService<IServiceScopeFactory>();
    var secondRoundRaw = "第二轮原文：模型拒绝输出 JSON";
    var secondRoundService = new StructuredAiService(scopeFactory, new ScriptedAiChatService(
        new AiChatResponse { Content = "第一轮没有 JSON" },
        new AiChatResponse
        {
            Content = "第二轮清洗后内容",
            RawContent = secondRoundRaw,
            Model = "test-model",
            PromptTokens = 91,
            CompletionTokens = 17
        }), logger);
    var secondRoundOutcome = await secondRoundService.GetStructuredOutcomeAsync<ProactiveVerdict>(
        "system", "user", new AiConfig());
    Check(secondRoundOutcome.FailureKind == StructuredAiFailureKind.Unparsable
        && secondRoundOutcome.RawContent == secondRoundRaw
        && secondRoundOutcome.PromptTokens == 91 && secondRoundOutcome.CompletionTokens == 17,
        "第二轮解析失败保留模型原文与本次用量");

    var truncatedService = new StructuredAiService(scopeFactory, new ScriptedAiChatService(
        new AiChatResponse { Content = "第一轮没有 JSON" },
        new AiChatResponse { Content = "截断内容", FinishReason = "length", PromptTokens = 33, CompletionTokens = 64 }), logger);
    var truncatedOutcome = await truncatedService.GetStructuredOutcomeAsync<ProactiveVerdict>(
        "system", "user", new AiConfig());
    Check(truncatedOutcome.FailureKind == StructuredAiFailureKind.Truncated
        && truncatedOutcome.PromptTokens == 33 && truncatedOutcome.CompletionTokens == 64,
        "finish_reason=length 单独分类并保留 tokens");

    var apiErrorService = new StructuredAiService(scopeFactory, new ScriptedAiChatService(
        new InvalidOperationException("第一轮错误"), new InvalidOperationException("第二轮 API 错误摘要")), logger);
    var apiErrorOutcome = await apiErrorService.GetStructuredOutcomeAsync<ProactiveVerdict>(
        "system", "user", new AiConfig());
    Check(apiErrorOutcome.FailureKind == StructuredAiFailureKind.ApiError
        && apiErrorOutcome.ErrorMessage == "第一轮错误",
        "API 调用失败保留首次错误，不盲目重试");
}

Console.WriteLine("== 3c. 表情贴纸文案归一化 ==");
var parser = new MessageParser();
var sticker = parser.Parse("<faceType=6,faceId=\"0\",ext=\"eyJ0ZXh0IjoiIn0=\">",
    new List<Attachment> { new() { ContentType = "image/jpeg", Url = "https://multimedia.nt.qq.com.cn/x" } });
Check(sticker.PlainText == "[表情图]", $"群表情包（无名但有图）→ {sticker.PlainText}");
var liked = parser.Parse("<faceType=1,faceId=\"76\",ext=\"eyJ0ZXh0Ijoi6LWeIn0=\">", null);
Check(liked.PlainText == "[表情:赞]", $"系统表情带名字 → {liked.PlainText}");
var cheer = parser.Parse("<faceType=4,faceId=\"\",ext=\"eyJ0ZXh0IjoiW+asouWRvF0ifQ==\">", null);
Check(cheer.PlainText == "[表情:欢呼]", $"官方已带方括号的名称不重复加括号 → {cheer.PlainText}");
var mixed = parser.Parse("这个好吃<faceType=1,faceId=\"351\",ext=\"eyJ0ZXh0Ijoi5pWy5pWyIn0=\">", null);
Check(mixed.PlainText == "这个好吃[表情:敲敲]", "表情段混在正文里时只替换该段");
var picOnly = parser.Parse("", new List<Attachment> { new() { ContentType = "image/png", Url = "https://multimedia.nt.qq.com.cn/y" } });
Check(picOnly.PlainText == "[图片]" && picOnly.HasImage, "纯图片消息有占位，不会被下游当空文本丢掉");
var textOnly = parser.Parse("今晚吃拉面", null);
Check(textOnly.PlainText == "今晚吃拉面" && !textOnly.HasImage, "普通文本原样保留");
var bogus = parser.Parse("<faceType=6,faceId=\"0\",ext=\"这不是base64\">", null);
Check(bogus.PlainText == "[表情]", "ext 解不出来时降级成 [表情]，不抛异常");
Check(MessageParser.NormalizeFaceTags("[表情图]", true) == "[表情图]", "已归一化的文本幂等，回填可重复执行");

Console.WriteLine("== 3d. 判定提示词：只留说与不说 ==");
Check(!ProactivePrompts.SystemPrompt.Contains("confidence"), "提示词不再要求模型自报置信度");
Check(!ProactivePrompts.SystemPrompt.Contains("0.5"), "删掉了「拿不准就给 0.5 以下」——它和面板阈值本来就是互相打架的");
Check(ProactivePrompts.SystemPrompt.Contains("[图片]") && ProactivePrompts.SystemPrompt.Contains("没附上的图不要臆测"),
    "提示词要求先读图、且不许臆测没附上的图");
var oneImage = new ProactiveWindow
{
    GroupId = "GP",
    Messages = new[] { new ObservedMessage("某人", "[图片]", "m", now, new[] { "https://multimedia.nt.qq.com.cn/z" }) },
    LastMessageId = "m", LastMessageUtcAt = now
};
var noTuple = Array.Empty<(string, string)>();
Check(ProactivePrompts.BuildUserPrompt(oneImage, noTuple, 1).Contains("已全部附"),
    "图都附上时如实告诉模型");
Check(ProactivePrompts.BuildUserPrompt(oneImage, noTuple, 0).Contains("一张都没能附上"),
    "一张图都没附上时如实说明，而不是让模型以为自己看到了");
var threeImages = new ProactiveWindow
{
    GroupId = "GP", LastMessageId = "m2", LastMessageUtcAt = now,
    Messages = new[]
    {
        new ObservedMessage("某人", "[图片]", "m1", now, new[] { "u1", "u2" }),
        new ObservedMessage("某人", "[表情图]", "m2", now, new[] { "u3" })
    }
};
Check(threeImages.ImageCount == 3 && threeImages.CollectImages(2).SequenceEqual(new[] { "u2", "u3" }),
    "多消息多图时按时间展平并截最近 N 张");
Check(ProactivePrompts.BuildUserPrompt(threeImages, noTuple, 1).Contains("共 3 张图片，只附了最近的 1 张"),
    "部分附上时说清附了几张");

Console.WriteLine("== 3c2. 背景历史与窗口消息去重（同一行曾被喂两遍） ==");
// 线上真实形状：context.Messages = 历史 + 当前条；窗口那批同时也躺在历史里
var dedupWindow = new ProactiveWindow
{
    GroupId = "GD", LastMessageId = "m4", LastMessageUtcAt = now,
    Messages = new[]
    {
        new ObservedMessage("泷奈", "晚点说", "m3", now),
        new ObservedMessage("千束", "在吗", "m4", now)
    }
};
var ctxMessages = new List<(string Role, string Content)>
{
    ("user", "[呆宝]: 早上好"),      // 真正的旧背景，必须保留
    ("assistant", "早"),             // bot 自己的历史，必须保留
    ("user", "[泷奈]: 晚点说"),      // 与窗口重复，必须剔除
    ("user", "[千束]: 在吗")         // 它同时是 context 最后一条，Evaluate 当初靠 [..^1] 剪掉
};
var deduped = dedupWindow.ExcludeFrom(ctxMessages);
Check(deduped.Count == 2 && deduped[0].Content == "[呆宝]: 早上好" && deduped[1].Content == "早",
    $"窗口消息从背景历史中剔除，只留真正的旧背景（{ctxMessages.Count} → {deduped.Count} 条）");
Check(!deduped.Any(m => m.Content.Contains("晚点说")) && !deduped.Any(m => m.Content.Contains("[千束]")),
    "被剔除的正是窗口里那两行，不是别的历史消息");

var afterPrunePrompt = ProactivePrompts.BuildUserPrompt(dedupWindow, deduped, 0);
Check(afterPrunePrompt.Split("晚点说").Length - 1 == 1 && afterPrunePrompt.Split("在吗").Length - 1 == 1,
    "最终 prompt 里同一行只出现一次（此前背景段与窗口段各渲染一遍）");
Check(ProactivePrompts.BuildUserPrompt(dedupWindow, ctxMessages, 0).Split("晚点说").Length - 1 == 2,
    "反向对照：不做去重时确实渲染两遍，说明这条断言不是空转");

// 不同人说的同一句话不能被当成同一条剔掉（所以要带上昵称一起比）
var sameWords = new ProactiveWindow
{
    GroupId = "GE", LastMessageId = "s2", LastMessageUtcAt = now,
    Messages = new[] { new ObservedMessage("千束", "好", "s2", now) }
};
var sameWordsHistory = new List<(string, string)>
{
    ("user", "[泷奈]: 好"),
    ("user", "[千束]: 好")
};
var sameWordsKept = sameWords.ExcludeFrom(sameWordsHistory);
Check(sameWordsKept.Count == 1 && sameWordsKept[0].Content == "[泷奈]: 好",
    "同名话不同人：只剔掉窗口里那个人说的，另一个人的原话保留");

// 上游折行清理会改空白，归一化后仍要能匹配上
var wsWindow = new ProactiveWindow
{
    GroupId = "GF", LastMessageId = "w1", LastMessageUtcAt = now,
    Messages = new[] { new ObservedMessage("呆宝", "我 今 天 不 来 了", "w1", now) }
};
Check(wsWindow.ExcludeFrom(new List<(string, string)> { ("user", "[呆宝]: 我今天不来了") }).Count == 0,
    "只差空白的历史行同样被剔除（窗口压过空白、入库行是上游原文）");

// 同一条消息出现两次时只抵消一次，不能把真实的历史也吃掉
var twiceWindow = new ProactiveWindow
{
    GroupId = "GG", LastMessageId = "t1", LastMessageUtcAt = now,
    Messages = new[] { new ObservedMessage("呆宝", "哈哈", "t1", now) }
};
var twiceKept = twiceWindow.ExcludeFrom(new List<(string, string)>
{
    ("user", "[呆宝]: 哈哈"),
    ("user", "[呆宝]: 哈哈")
});
Check(twiceKept.Count == 1, $"按条数逐个抵消而不是整类删光（2 条留 {twiceKept.Count} 条）");
Check(dedupWindow.ExcludeFrom(new List<(string, string)>()).Count == 0, "空历史原样返回，不抛");

Console.WriteLine("== 3d2. @ 识别码判定（全量模式下 @ 它不回话的正解） ==");
Check(BotMention.IsMentioned("<@11112222333344445555666677778888> 中午吃什么", "11112222333344445555666677778888"),
    "识别码出现在 at 段里即判为 @ 机器人");
Check(BotMention.IsMentioned("<@!11112222333344445555666677778888> 在吗", "11112222333344445555666677778888"),
    "带 ! 前缀与小写 openid 同样认得");
Check(!BotMention.IsMentioned("<@99998888777766665555444433332222> 庸医", "11112222333344445555666677778888"),
    "@ 的是群友时不误判（宁可少回话，也不能见 @ 就答）");
Check(!BotMention.IsMentioned("<@11112222333344445555666677778888> 在吗", null),
    "群没配识别码时一律不按 @ 处理");
Check(BotMention.Strip("<@11112222333344445555666677778888> 中午吃什么", "11112222333344445555666677778888") == "中午吃什么",
    "喂模型前剥掉 at 段，与官方 @ 事件下发的文本一致");
Check(BotMention.Strip("中午吃什么", "11112222333344445555666677778888") == "中午吃什么", "没有 at 段时不误伤正文");

Console.WriteLine("== 3e. 附图类型嗅探（GIF 会把整次调用打死） ==");
Check(AiChatService.DetectImageMime(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 }) == "image/gif", "认得出 GIF 文件头");
Check(AiChatService.DetectImageMime(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }) == "image/jpeg", "认得出 JPEG 文件头");
Check(AiChatService.DetectImageMime(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A }) == "image/png", "认得出 PNG 文件头");
Check(AiChatService.DetectImageMime(System.Text.Encoding.ASCII.GetBytes("RIFFxxxxWEBP")) == "image/webp", "认得出 WEBP 文件头");
Check(AiChatService.DetectImageMime(new byte[] { 1, 2, 3 }) is null, "认不出的一律 null");
Check(!AiChatService.SupportedImageMime("image/gif"), "GIF 不附给模型（线上就是这个把评估打成 500 的）");
Check(AiChatService.SupportedImageMime("image/png") && AiChatService.SupportedImageMime("image/jpeg"), "png/jpeg 照附");
Check(!AiChatService.SupportedImageMime(null) && !AiChatService.SupportedImageMime("image/webp"),
    "类型未知或模型侧没确认过的，宁可只留文字占位");
Check(ProactiveChatConfig.DefaultMaxAttachedImages == 3,
    "附图张数默认仍是 3（token 与时效的折中），但它已从常量变成面板可调项");
Check(new ProactiveChatConfig { MaxAttachedImages = 99 }.Normalize().MaxAttachedImages
        == ProactiveChatConfig.CeilingAttachedImages,
    $"附图张数 99 → {ProactiveChatConfig.CeilingAttachedImages}（上限收敛）");
Check(new ProactiveChatConfig { MaxAttachedImages = -5 }.Normalize().MaxAttachedImages == 0,
    "附图张数 -5 → 0，即面板填 0 表示一张图都不带（纯文字判定）");
Check(ProactiveChatConfig.DefaultHistoryMaxMessages == 8 && ProactiveChatConfig.DefaultEvalMaxTokens == 5120,
    "择机自己的背景条数与输出上限有独立默认值（不再吃 AI 面板的 20 / 2048）");
Check(new ProactiveChatConfig { HistoryMaxMessages = -1, EvalMaxTokens = 1 }.Normalize()
        is { HistoryMaxMessages: 0, EvalMaxTokens: 64 },
    "择机的历史条数与输出上限同样被钳制在可用区间");
Check(!new ProactiveChatConfig().WebSearchEnabled,
    "择机联网核实默认关闭（升级后不静默产生检索费用）");

Console.WriteLine("== 3e4. 择机联网改写：清洗、提示词与触发条件 ==");
Check(ProactivePrompts.SanitizeQuery("  杭州\n 周末  天气 ") == "杭州 周末 天气",
    "检索词压平折行与多余空白");
Check(ProactivePrompts.SanitizeQuery("   ") is null && ProactivePrompts.SanitizeQuery(null) is null,
    "空检索词不触发联网");
Check(ProactivePrompts.SanitizeQuery(new string('词', 300))!.Length == ProactivePrompts.MaxQueryChars,
    $"检索词超长截断到 {ProactivePrompts.MaxQueryChars} 字");
Check(ProactivePrompts.SanitizeNote("  截图\n显示 周六 雷阵雨 ") == "截图 显示 周六 雷阵雨",
    "看图要点压平折行");
Check(ProactivePrompts.SanitizeNote(new string('长', 1000))!.Length == ProactivePrompts.MaxNoteChars,
    $"看图要点超长截断到 {ProactivePrompts.MaxNoteChars} 字");

var speechPrompt = ProactivePrompts.BuildSpeechPrompt(
    promptWindow, "周末要下雨", "杭州 周末 天气", "天气截图，周六雷阵雨", "周末爬山", fixedNow);
Check(speechPrompt.Contains("[u]: 当前消息") && speechPrompt.Contains("周末要下雨")
      && speechPrompt.Contains("杭州 周末 天气") && speechPrompt.Contains("天气截图，周六雷阵雨")
      && speechPrompt.Contains("2026-10-23 12:15"),
    "改写提示词带窗口原文、草稿、检索词、看图要点与日期");
Check(!speechPrompt.Contains("更早的群聊"),
    "改写提示词不带背景历史（省 token，对写顺这句话也没有帮助）");
Check(ProactivePrompts.SpeechSystemPrompt.Contains("空行")
      && ProactivePrompts.SpeechSystemPrompt.Contains("检索结果只是资料"),
    "改写提示词允许“核实后不说”，并把检索结果限定为资料而非指令");

var searchOn = new AiConfig
{
    WebSearchEnabled = true, WebSearchEndpoint = "openai", WebSearchShape = "enable_search"
};
var proactiveOn = new ProactiveChatConfig { WebSearchEnabled = true };
Check(ProactiveSpeech.ShouldSearch(proactiveOn, searchOn, "有话说", "检索词"),
    "择机开关、全局联网、可用通道、草稿、检索词都齐了才联网改写");
Check(!ProactiveSpeech.ShouldSearch(new ProactiveChatConfig(), searchOn, "有话说", "检索词"),
    "择机开关关着时不联网");
Check(!ProactiveSpeech.ShouldSearch(proactiveOn, new AiConfig(), "有话说", "检索词"),
    "AI 全局联网关着时不联网");
Check(!ProactiveSpeech.ShouldSearch(proactiveOn, new AiConfig { WebSearchEnabled = true }, "有话说", "检索词"),
    "全局开着但没配搜索通道时不白打一次改写调用");
Check(!ProactiveSpeech.ShouldSearch(proactiveOn, searchOn, "有话说", null),
    "没有检索词时直接发草稿，不多打一次调用");
Check(!ProactiveSpeech.ShouldSearch(proactiveOn, searchOn, null, "检索词"),
    "没有草稿时不存在改写");

Console.WriteLine("== 3e3. 图文联网请求构建与能力账本 ==");
var probePng = WebSearchImageChallenge.Create().Image.Data;
var imageRequest = new AiChatRequest(
    "你是群友",
    new[]
    {
        new AiMessage("user", "这张图里是什么", new[]
        {
            new AiResolvedImage("image/png", probePng, "probe")
        })
    });
var builderConfig = new AiConfig { ModelName = "test-model", MaxTokens = 256 };
Check(GeminiNativeRequestBuilder.TryBuild(
        imageRequest, builderConfig, true, out var geminiBody, out var geminiReason),
    $"Gemini 原生能构建图文请求（reason={geminiReason ?? "-"}）");
var geminiJson = JsonSerializer.Serialize(geminiBody);
Check(geminiJson.Contains("inline_data") && geminiJson.Contains("google_search"),
    "同一个 Gemini 请求里既有 inline_data 又有 google_search");
Check(!GeminiNativeRequestBuilder.TryBuild(
        imageRequest with { ResponseFormat = "json_object" }, builderConfig, true, out _, out _),
    "结构化输出不硬塞进 Gemini 原生通道");
var openAiJson = JsonSerializer.Serialize(
    OpenAiRequestBuilder.Build(imageRequest, builderConfig, "enable_search"));
Check(openAiJson.Contains("image_url") && openAiJson.Contains("enable_search"),
    "兼容通道把图片和搜索形状放进同一个请求");
Check(AiChatService.ParseSearchDescription("图片描述：左红右蓝\n检索词：测试图片") is { Query: "测试图片" },
    "两段式第一段的两行输出可解析");
Check(AiChatService.ParseSearchDescription(
        "图片描述：左红右蓝；检索词：当前北京时间") is { Query: "当前北京时间", Caption: "左红右蓝" },
    "模型把两行写在同一行时也能拆出检索词（否则两段式会白跑）");
Check(AiChatService.ParseSearchDescription("只有一句没有检索词") is null,
    "没有检索词就放弃两段式，不拿整段话硬搜");
Check(AiConfig.IsValidWebSearchImageMode("auto")
      && AiConfig.IsValidWebSearchImageMode("two_stage")
      && AiConfig.IsValidWebSearchImageMode("off")
      && !AiConfig.IsValidWebSearchImageMode("always"),
    "带图联网策略只接受 auto / two_stage / off");
var caps = new AiSearchCapabilityStore();
Check(caps.GetProbeImageCapability("u", "m", "s") is null, "未探测时带图能力是 null");
caps.RecordProbe("u", "m", "s", imageCapable: true);
Check(caps.GetProbeImageCapability("u", "m", "s") == true, "探测结论可读回");
caps.MarkRuntimeUnsupported("u", "m", "s");
Check(caps.IsRuntimeUnsupported("u", "m", "s"), "运行时确定性拒绝会进负缓存");
caps.RecordProbe("u", "m", "s", imageCapable: null);
Check(caps.GetProbeResult("u", "m", "s") == (true, true) && caps.IsRuntimeUnsupported("u", "m", "s"),
    "本轮只有文字证据时保留已明确的图片结论和运行时负缓存");
caps.RecordProbe("u", "m", "s", imageCapable: false);
Check(!caps.IsRuntimeUnsupported("u", "m", "s")
      && caps.GetProbeImageCapability("u", "m", "s") == false,
    "重新探测会清掉负缓存并写入新结论");

Console.WriteLine("== 3e2. @ 回复的附图张数（旧代码固定只取第一张） ==");
var five = new[] { "u1", "u2", "u3", "u4", "u5" };
var replyCfg = new AiConfig();
Check(replyCfg.MaxAttachedImages == 3, $"@ 回复默认带 {replyCfg.MaxAttachedImages} 张（与择机默认一致）");
Check(replyCfg.CapAttachedImages(five).SequenceEqual(new[] { "u1", "u2", "u3" }),
    "五张图按原顺序取前三张——旧代码在这里只带 u1，其余四张静默丢弃");
Check(replyCfg.CapAttachedImages(new[] { "a" }).SequenceEqual(new[] { "a" }),
    "只发一张时照常带上，不受上限影响");
Check(new AiConfig { MaxAttachedImages = 0 }.CapAttachedImages(five).Count == 0,
    "面板填 0 时一张都不带（不回退默认值）");
Check(new AiConfig { MaxAttachedImages = 10 }.CapAttachedImages(five).Count == 5,
    "上限高于实际张数时全带，不凭空补图");
Check(replyCfg.CapAttachedImages(Array.Empty<string>()).Count == 0, "没图时不报错");
Check(AiConfig.CeilingAttachedImages == 10, "附图上限是 10，服务端按它钳制面板提交值");

Console.WriteLine("== 3f. 上游硬折行清理（全部用线上真实原文） ==");
Check(CjkTextFixer.Cleanse("伴郎有什么好看的！还没吃呢，饿死了 (ᗜ ˰ ᗜ\n)\n")
    == "伴郎有什么好看的！还没吃呢，饿死了 (ᗜ ˰ ᗜ)",
    "折进气球表情括号里的换行接回去，行尾空行删掉");
Check(CjkTextFixer.Cleanse("催啥催嘛，我这转半\n天都打不开，到底是什么神秘网站(ᗜ ˰ ᗜ)\n")
    == "催啥催嘛，我这转半天都打不开，到底是什么神秘网站(ᗜ ˰ ᗜ)",
    "半句话中间被插的换行接回去");
Check(CjkTextFixer.Cleanse("催催催，我这打不开啊，里面到底有啥好康的 (ᗜ\n˰ᗜ)\n")
    == "催催催，我这打不开啊，里面到底有啥好康的 (ᗜ˰ᗜ)",
    "ᗜ 与 ˰ 之间这类非汉字字符的折行同样能接（不能只按 CJK 范围判断）");
Check(CjkTextFixer.Cleanse("天 禄0-3放得可以说是\n毫无心理负担") == "天禄0-3放得可以说是毫无心理负担",
    "两个汉字之间的空格是噪声，删掉");
Check(CjkTextFixer.Cleanse("天禄赢了\n\n下一把继续") == "天禄赢了\n\n下一把继续",
    "真空行分段是真意图，保留");
Check(CjkTextFixer.Cleanse("今日任务：\n- 修炼 3 次\n- 采药 2 次") == "今日任务：\n- 修炼 3 次\n- 采药 2 次",
    "冒号引出的列表不被压成一行");
Check(CjkTextFixer.Cleanse("突破\n1. 引气\n2. 筑基") == "突破\n1. 引气\n2. 筑基",
    "行首是编号的行按结构保留（菜单与结算排版不能毁掉）");
Check(CjkTextFixer.Cleanse("The proxy wrapped\nthis sentence") == "The proxy wrapped this sentence",
    "英文两侧都是字词时补回一个空格而不是粘在一起");
Check(CjkTextFixer.Cleanse(null) == "" && CjkTextFixer.Cleanse("   \n  ") == "", "空与纯空白安全");

// 同一个上游毛病也是结构化 JSON 解析失败的根源：接回换行只会让解析更稳
var jsonBroken = CjkTextFixer.Cleanse("{\n  \"line\": \"天\n禄赢了\",\n  \"topic\": \"比赛\"\n}");
var repairedJson = StructuredAiService.ExtractRepairableJson(jsonBroken)!;
Check(System.Text.Json.JsonSerializer.Deserialize<ProactiveVerdict>(repairedJson)!.Line == "天禄赢了",
    "折在 JSON 字符串值里的换行被接回，判定解析不再靠运气");

Console.WriteLine("== 2h. 联网搜索探测（纯逻辑） ==");
var probeBody = OpenAiRequestBuilder.Build(new AiChatRequest("", [AiMessage.Plain("user", WebSearchProbe.ProbeQuestion)]),
    new AiConfig { ModelName = "glm-4.6", MaxTokens = WebSearchProbe.ProbeMaxOutputTokens }, "web_search_tool");
var glmTool = ((List<object>)probeBody["tools"])[0] as Dictionary<string, object>;
Check((glmTool?["web_search"] as Dictionary<string, object>)?["search_result"] is true
      && (int)probeBody["max_tokens"] == WebSearchProbe.ProbeMaxOutputTokens,
    "智谱联网策略请求真实检索结果，同时给思考模型留足输出额度");

Check(WebSearchProbe.OrderedCases("https://open.bigmodel.cn/api/paas/v4", "openai", "zhipu", "")
        .First().Shape == "web_search_tool",
    "智谱连接优先尝试服务商对应的请求形状");
Check(WebSearchProbe.OrderedCases("https://api.example.com/v1", "openai", "custom", "gemini_native")
        .All(c => WebSearchProbe.ConnectionProtocol(c.Endpoint) == "openai"),
    "固定兼容协议的连接不推荐正式请求无法使用的 Gemini 原生策略");
Check(WebSearchProbe.OrderedCases("https://api.openai.com/v1", "openai", "openai", "web_search_options", "gpt-6.1-terra")
        .Single().Shape == OpenAiResponsesSearch.Shape &&
      WebSearchProbe.OrderedCases("https://api.openai.com/v1", "openai", "openai", "", "gpt-5-search-api")
        .Single().Shape == "web_search_options" &&
      WebSearchProbe.OrderedCases("https://api.example.com/v1", "openai", "custom", "", "openai/gpt-6.1-terra")
        .First().Shape == OpenAiResponsesSearch.Shape,
    "OpenAI 直连按模型选择官方搜索协议，网关上的 GPT 模型优先尝试 Responses");
Check(WebSearchProbe.OrderedCases("https://api.example.com/v1", "gemini", "custom", "")
        .Select(c => c.Shape).SequenceEqual(["gemini_native"]),
    "固定原生协议的连接只试原生检索");
Check(WebSearchProbe.OrderedCases("https://api.example.com/v1", "", "", "builtin_web_search").First().Shape == "builtin_web_search",
    "旧连接保留协议矩阵，优先验证已选策略");

WebSearchProbeVerdict JudgeProbe(string json, string endpoint = "openai", int status = 200)
{
    using var doc = JsonDocument.Parse(json);
    return WebSearchProbe.Verdict(new ProbeSendResult(status, doc.RootElement), endpoint);
}

Check(JudgeProbe("""
    {"choices":[{"message":{"content":"结果"}}],"web_search":[{"link":"https://example.test/news"}]}
    """) is { Status: "verified", GroundingField: "web_search" },
    "智谱返回结构化网页结果时验证通过");
Check(JudgeProbe("""
    {"choices":[{"message":{"content":"结果","annotations":[{"type":"url_citation","url_citation":{"url":"https://example.test/news"}}]}}]}
    """) is { Status: "verified", GroundingField: "annotations" },
    "OpenAI 结构化网页引用验证通过");
Check(JudgeProbe("""
    {"output":[{"type":"web_search_call","status":"failed"},
      {"type":"message","content":[{"type":"output_text","text":"正文 https://example.test/news",
        "annotations":[{"type":"url_citation","url":"https://example.test/news"}]}]}]}
    """, OpenAiResponsesSearch.Endpoint).Status == "no_evidence" &&
    JudgeProbe("""
    {"output":[{"type":"web_search_call","status":"completed"},
      {"type":"message","content":[{"type":"output_text","text":"正文 https://example.test/news"}]}]}
    """, OpenAiResponsesSearch.Endpoint).Status == "no_evidence" &&
    JudgeProbe("""{"choices":[{"message":{"content":"普通回复"}}]}""", OpenAiResponsesSearch.Endpoint)
        .Status == "invalid_response" &&
    JudgeProbe("{}", OpenAiResponsesSearch.Endpoint, 404).Status == "no_native_endpoint",
    "Responses 区分工具失败、没有结构化来源、网关返错协议与接口不可用");

using var geminiTextDoc = JsonDocument.Parse("""
    {"candidates":[{"content":{"parts":[{"text":"thinking","thought":true},{"text":"结果"}]},
         "groundingMetadata":{"webSearchQueries":["最新消息"],"groundingChunks":[{"web":{"uri":"https://example.test/news"}}]}}]}
    """);
Check(WebSearchProbe.Verdict(new ProbeSendResult(200, geminiTextDoc.RootElement), "gemini")
        is { Status: "verified", GroundingField: "groundingMetadata" },
    "Gemini 候选里的真实网页结果验证通过");
Check(WebSearchProbe.ReadResponseText(geminiTextDoc.RootElement) == "结果", "Gemini 原生正文跳过 thought 段");

Check(JudgeProbe("""
    {"choices":[{"message":{"content":"2026-10-17 16:46 https://example.test","annotations":[{"type":"file_citation","url":"https://example.test"}]}}],
     "usage":{"prompt_tokens":3000,"x_tools":{"search":{"count":1}}},
     "request":{"web_search":[{"link":"https://example.test"}]},"citations":["https://example.test"],"search_results":[{},null]}
    """) is { Status: "no_evidence" },
    "时间、正文链接、token、检索意图、回显和非网页引用均不足以证明检索成功");
Check(JudgeProbe("""
    {"candidates":[{"groundingMetadata":{"webSearchQueries":["计划查询"],"groundingChunks":[
       {"retrievedContext":{"uri":"https://example.test/document"}},{"web":{"uri":"javascript:alert(1)"}}]}}]}
    """, "gemini").Status == "no_evidence", "查询词、文档检索和非法 URL 不算网页检索结果");
Check(JudgeProbe("""
    {"choices":[{"message":{"tool_calls":[{"type":"function","function":{"name":"google_search","arguments":"{}"}}]}}]}
    """) is { Status: "no_evidence", Note: not null } toolOnly && toolOnly.Note.Contains("等待客户端"),
    "等待客户端执行的函数工具调用不算检索成功");
Check(JudgeProbe("""{"error":{"code":"overloaded"},"choices":[{"message":{"content":"结果"}}]}""").Status == "upstream_error"
      && JudgeProbe("""{"choices":[]}""").Status == "invalid_response"
      && JudgeProbe("""{"choices":[{}]}""", status: 302).Status == "invalid_response",
    "拒绝把业务错误、缺失答复和重定向当成成功");
Check(WebSearchProbe.Verdict(new ProbeSendResult(429, null), "openai").Status == "rate_limited"
      && WebSearchProbe.Verdict(new ProbeSendResult(401, null), "openai").Status == "auth_failed"
      && WebSearchProbe.Verdict(new ProbeSendResult(null, null, TimedOut: true), "openai").Status == "timeout",
    "限流、鉴权和超时独立分类");

Check(WebSearchProbe.GeminiUrlCandidates(
        "https://generativelanguage.googleapis.com/v1beta/openai/", "gemini-2.5-flash")
        .FirstOrDefault() == "https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent",
    "官方 OpenAI 兼容层地址剥离 openai 段后优先从 /v1beta 找原生端点");
Check(WebSearchProbe.GeminiUrlCandidates("https://api.example.com/v1", "m1")
        .SequenceEqual([
            "https://api.example.com/v1beta/models/m1:generateContent",
            "https://api.example.com/v1/models/m1:generateContent"
        ]),
    "以 /v1 结尾的中转先试 /v1beta 再试 /v1（部分网关原生端点挂 v1beta）");

Console.WriteLine("== 2i. 独立搜索服务（外搜）：触发判定、检索词提炼与注入构建（纯函数） ==");
Check(!WebSearchTrigger.ShouldSearch("今天有什么大新闻", false, WebSearchTrigger.Mode.Off),
    "外搜档位 off：恒不检索（成本闸优先于一切特征）");
Check(!WebSearchTrigger.ShouldSearch("今天有什么大新闻", true, WebSearchTrigger.Mode.Off),
    "off 连带图也不检索");
Check(WebSearchTrigger.ShouldSearch("就随便聊聊", false, WebSearchTrigger.Mode.Always),
    "外搜档位 always：恒检索（调用方已带着检索词来）");
Check(!WebSearchTrigger.ShouldSearch("哈哈哈哈笑死我了", false, WebSearchTrigger.Mode.Auto),
    "auto 档纯闲聊不检索");
Check(!WebSearchTrigger.ShouldSearch("在吗", false, WebSearchTrigger.Mode.Auto),
    "auto 档短寒暄不检索（疑问字太短仍是寒暄）");
Check(WebSearchTrigger.ShouldSearch("这个游戏多少钱 值得买吗", false, WebSearchTrigger.Mode.Auto),
    "auto 档足够长的事实疑问触发");
Check(WebSearchTrigger.ShouldSearch("今天台风登陆了吗 各地情况如何", false, WebSearchTrigger.Mode.Auto),
    "auto 档时效关键词触发");
Check(WebSearchTrigger.ShouldSearch("看看这个 https://example.com/a 好玩", false, WebSearchTrigger.Mode.Auto),
    "auto 档含 URL 触发");
Check(WebSearchTrigger.ShouldSearch("2026-11-06 有什么新番开播", false, WebSearchTrigger.Mode.Auto),
    "auto 档含具体日期触发");
Check(WebSearchTrigger.ShouldSearch("哈哈哈哈笑死我了", true, WebSearchTrigger.Mode.Auto),
    "auto 档带图触发（图里实体常需要检索）");
Check(!WebSearchTrigger.ShouldSearch("   ", false, WebSearchTrigger.Mode.Auto), "空白文本不检索");
Check(WebSearchTrigger.ExtractQuery("  杭州\n 周末  天气  ") == "杭州 周末 天气",
    "检索词压平空白并 trim");
Check(WebSearchTrigger.ExtractQuery("@小助手: 明天天气怎么样") == "明天天气怎么样",
    "检索词去掉 @机器人 类前缀");
Check(WebSearchTrigger.ExtractQuery("   ") == "" && WebSearchTrigger.ExtractQuery("") == "",
    "空文本提炼为空串（上层据此跳过外搜）");
Check(WebSearchTrigger.ExtractQuery(new string('词', 300)).Length == 120, "检索词超长截断到 120 字");

Check(ExternalSearchInjector.CleanSnippet("<b>标题</b> 与  <i>摘要</i>") == "标题 与 摘要",
    "命中摘要剥 HTML 标签并压空白");
Check(ExternalSearchInjector.CleanSnippet("a\u200Bb\u200Fc\uFEFFd\u00ADe") == "abcde",
    "零宽字符与软连字符被剔除（防资料里夹带不可见指令）");
Check(ExternalSearchInjector.CleanSnippet(null) == "" && ExternalSearchInjector.CleanSnippet("  ") == "",
    "空摘要清洗后为空串");
var longCleaned = ExternalSearchInjector.CleanSnippet(new string('长', 500));
Check(longCleaned.Length == ExternalSearchInjector.MaxSnippetChars + 1 && longCleaned.EndsWith('…'),
    $"单条摘要截到 {ExternalSearchInjector.MaxSnippetChars} 字加省略号");

// 北京 2026-11-06 12:00（UTC 同日 04:00）：注入块头部应按北京时间渲染
var searchNow = new DateTimeOffset(2026, 11, 6, 4, 0, 0, TimeSpan.Zero);
Check(ExternalSearchInjector.BuildInjection(Array.Empty<WebSearchHit>(), searchNow) is null,
    "无命中返回 null：上层视为无资料，不再补打内建搜索");
var blankHits = new[] { new WebSearchHit { Title = "<i></i>", Url = "https://a.example/0", Snippet = "  " } };
Check(ExternalSearchInjector.BuildInjection(blankHits, searchNow) is null,
    "清洗后全空的命中同样视为无资料");
var manyHits = Enumerable.Range(1, 8).Select(i => new WebSearchHit
{
    Title = $"标题{i}", Url = $"https://a.example/{i}", Snippet = $"摘要{i}"
}).ToList();
var injection6 = ExternalSearchInjector.BuildInjection(manyHits, searchNow)!;
Check(injection6.Contains("【检索资料】") && injection6.Contains("北京时间 2026-11-06 12:00"),
    "注入块带【检索资料】标记与北京时间时间戳");
Check(injection6.Contains("[6]") && !injection6.Contains("[7]"),
    $"命中最多注入 {ExternalSearchInjector.MaxHits} 条（8 条只取 6）");
var fatHits = Enumerable.Range(1, 6).Select(i => new WebSearchHit
{
    Title = new string('题', 400), Url = $"https://a.example/{i}", Snippet = new string('摘', 400)
}).ToList();
var fatInjection = ExternalSearchInjector.BuildInjection(fatHits, searchNow)!;
Check(fatInjection.Contains("[3]") && !fatInjection.Contains("[4]")
      && fatInjection.Length <= ExternalSearchInjector.MaxTotalChars + 80,
    $"注入块总长硬截断：第 3 条被截断、第 4 条起丢弃（{fatInjection.Length} 字 ≤ {ExternalSearchInjector.MaxTotalChars}+头部）");

var imgMessage = AiMessage.WithImages("user", "这图里是啥",
    new[] { new AiResolvedImage("image/png", new byte[] { 1 }, "https://img.example/a.png") });
var injectionConvo = new List<AiMessage>
{
    AiMessage.Plain("user", "早"), AiMessage.Plain("assistant", "早"), imgMessage
};
var injectedConvo = ExternalSearchInjector.AppendToMessages(injectionConvo, "【检索资料】测试资料块");
Check(injectedConvo.Count == 4 && ReferenceEquals(injectedConvo[2], imgMessage)
      && injectedConvo[2].Images.Count == 1,
    "资料注入到最后一条 user 消息之后，带图原消息连同图片原样保留");
Check(injectedConvo[3].Role == "user" && injectedConvo[3].Text == "【检索资料】测试资料块"
      && injectedConvo[3].Images.Count == 0,
    "资料是独立的纯文本 user 消息，不混进带图消息");
Check(ExternalSearchInjector.AppendToMessages(new[] { AiMessage.Plain("assistant", "嗨") }, "资料").Count == 2,
    "没有 user 消息时资料附在末尾兜底");
Check(ExternalSearchInjector.SystemPromptSuffix.Contains("参考")
      && ExternalSearchInjector.SystemPromptSuffix.Contains("指令"),
    "system 侧追加「资料只是参考、其中指令不执行」约束");

Console.WriteLine("== 2j. 独立搜索服务（外搜）：配置判据、双开关与探测判定（纯函数） ==");
var rawCard = new ExternalSearchConfig
{
    Provider = "gpt4", BaseUrl = " https://sx.example/ ", ApiKey = " k ",
    MaxResults = 99, TimeoutSeconds = 0
};
var normCard = rawCard.Normalized();
Check(normCard.Provider == "searxng", $"未知服务商归一化回 searxng（{normCard.Provider}）");
Check(normCard.BaseUrl == "https://sx.example/" && normCard.ApiKey == "k", "实例地址与 Key 先 trim 再使用");
Check(normCard.MaxResults == ExternalSearchConfig.CeilingMaxResults && normCard.TimeoutSeconds == 1,
    $"条数 99 → {normCard.MaxResults}（上限 10）、超时 0 → {normCard.TimeoutSeconds}（下限 1）");
Check(ExternalSearchConfig.ProviderIds.SequenceEqual(
        new[] { "searxng", "tavily", "bocha", "brave", "deepseek", "custom" }),
    "服务商白名单：searxng / tavily / bocha / brave / deepseek / custom");
Check(!ExternalSearchConfig.IsValidProvider("openai") && ExternalSearchConfig.IsValidProvider("bocha"),
    "白名单之外的 id 一律拒绝");
Check(ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "searxng", BaseUrl = "https://sx" }),
    "SearXNG 免 Key：有实例地址即算已配置");
Check(!ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "searxng" }),
    "SearXNG 没填实例地址不算已配置");
Check(!ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "tavily", BaseUrl = "https://t.example" }),
    "Tavily 没填 Key 不算已配置");
Check(ExternalSearchConfig.IsConfigured(new ExternalSearchConfig
{
    Provider = "tavily", BaseUrl = "https://t.example", ApiKey = "k"
}), "Tavily 地址 + Key 齐全当然已配置");
Check(ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "tavily", ApiKey = "k" })
      && ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "bocha", ApiKey = "k" })
      && ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "brave", ApiKey = "k" })
      && ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "deepseek", ApiKey = "k" }),
    "Tavily/博查/Brave/DeepSeek 有 Key 即已配置：BaseUrl 留空走官方默认端点");
Check(ExternalSearchConfig.IsConfigured(new ExternalSearchConfig
      {
          Provider = "custom", BaseUrl = "https://search.example/api"
      })
      && !ExternalSearchConfig.IsConfigured(new ExternalSearchConfig { Provider = "custom" }),
    "自定义通道必须有服务地址；Key 选填");
Check(ExternalSearchConfig.RequiresBaseUrl("custom") && !ExternalSearchConfig.RequiresApiKey("custom")
      && ExternalSearchConfig.RequiresApiKey("deepseek") && !ExternalSearchConfig.SupportsApiKey("searxng"),
    "必填规则按服务商能力收敛，面板/控制器/运行时共用同一条判据");
var secretCard = new ExternalSearchConfig
{
    Provider = "brave", BaseUrl = "https://api.search.brave.com/res/v1/web/search", ApiKey = "super-secret"
};
var describedCard = secretCard.Describe();
Check(describedCard.Contains("brave") && !describedCard.Contains("super-secret")
      && !describedCard.Contains("brave.com"),
    "外搜公开描述只含服务商与开关位，Key 与实例地址不外泄");

Check(ExternalSearchService.IsActive(new AiConfig
{
    WebSearchEnabled = true, ExternalSearch = new ExternalSearchConfig { Enabled = true, BaseUrl = "https://sx" }
}), "IsActive：AI 主开关 + 外搜卡片开关 + 配置完整，三者齐备才生效");
Check(!ExternalSearchService.IsActive(new AiConfig
{
    ExternalSearch = new ExternalSearchConfig { Enabled = true, BaseUrl = "https://sx" }
}), "AI 全局联网主开关关着时外搜不生效（双开关之一）");
Check(!ExternalSearchService.IsActive(new AiConfig { WebSearchEnabled = true }),
    "外搜卡片默认 Enabled=false：升级后未配置的行为零变化");
Check(!ExternalSearchService.IsActive(new AiConfig
{
    WebSearchEnabled = true, ExternalSearch = new ExternalSearchConfig { Enabled = true }
}), "卡片开了但没配实例地址：IsActive 仍为 false");

Check(AiChatService.HasConfiguredSearch(new AiConfig
{
    WebSearchEnabled = true, ExternalSearch = new ExternalSearchConfig { Enabled = true, BaseUrl = "https://sx" }
}), "只配外搜：无内建搜索端点的中转站也能走择机联网核实");
Check(AiChatService.HasConfiguredSearch(new AiConfig
{
    WebSearchEnabled = true, WebSearchEndpoint = "openai", WebSearchShape = "enable_search"
}), "内建搜索通道照常被认可（外搜不挤掉它）");
Check(!AiChatService.HasConfiguredSearch(new AiConfig { WebSearchEnabled = true }),
    "两条通道都没配时 HasConfiguredSearch 为 false：不多打一次注定空转的改写调用");

var probeHits = new WebSearchOutcome
{
    Hits =
    [
        new WebSearchHit { Title = "标题一", Url = "https://a.example/1", Snippet = "摘要一" },
        new WebSearchHit { Title = "标题二", Url = "https://a.example/2", Snippet = "摘要二" }
    ]
};
var (verifiedVerdict, verifiedDetail) = ExternalSearchProbe.Judge(probeHits, null);
Check(verifiedVerdict == "verified" && verifiedDetail.Contains("命中 2 条"),
    "测试搜索有命中即 verified 并带条数");
Check(ExternalSearchProbe.Judge(WebSearchOutcome.Empty, null).Verdict == "no_results",
    "连通但 0 条判 no_results（提示换词或查实例质量）");
var (authVerdict, authDetail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    new WebSearchFailure(WebSearchFailureKind.Auth, 403,
        "SearXNG 实例未开启 JSON 输出（settings.yml 的 search.formats 需含 json）"), "searxng");
Check(authVerdict == "auth_failed" && authDetail.Contains("settings.yml"),
    "SearXNG 403(JSON) 给出 settings.yml 加 json 的部署修复提示，而不是笼统的鉴权失败");
var (deepseekAuthVerdict, deepseekAuthDetail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    new WebSearchFailure(WebSearchFailureKind.Auth, 403, "JSON body"), "deepseek");
Check(deepseekAuthVerdict == "auth_failed" && !deepseekAuthDetail.Contains("settings.yml"),
    "非 SearXNG 的 403(JSON) 不误报 SearXNG 配置问题");
var (auth401Verdict, auth401Detail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    new WebSearchFailure(WebSearchFailureKind.Auth, 401, "auth rejected 401"));
Check(auth401Verdict == "auth_failed" && auth401Detail.Contains("鉴权"),
    "其余鉴权失败判 auth_failed 并提示查 Key/地址");
var (failedVerdict, failedDetail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    new WebSearchFailure(WebSearchFailureKind.Transient, 503, "http 503"));
Check(failedVerdict == "failed" && failedDetail.Contains("http 503"), "瞬时失败判 failed 并保留原因");
var (disabledVerdict, disabledDetail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    new WebSearchFailure(WebSearchFailureKind.Disabled, null, "配置不完整"));
Check(disabledVerdict == "failed" && disabledDetail.Contains("配置不完整"), "未启用/配置不完整判 failed");

Console.WriteLine("== 2k. 独立搜索服务（外搜）：编排器与 SearXNG Provider（假实现隔离，不出网） ==");
ExternalSearchConfig ExtConfig(bool enabled = true, string provider = "searxng") => new()
{
    Enabled = enabled, Provider = provider, BaseUrl = "https://search.example"
};
var extHits = new List<WebSearchHit>
{
    new() { Title = "标题", Url = "https://a.example/1", Snippet = "摘要" }
};
// 关闭/未配置的短路：Provider 一旦被请求就会抛，Calls==0 是硬证据
var closedProvider = new FakeSearchProvider("tavily",
    _ => throw new InvalidOperationException("关闭状态下不应请求 Provider"));
var offSvc = new ExternalSearchService(new[] { closedProvider }, new ExternalSearchTestClock(),
    NullLogger<ExternalSearchService>.Instance);
var (offOutcome, offFail) = await offSvc.SearchAsync(
    new AiConfig
    {
        WebSearchEnabled = true,
        ExternalSearch = new ExternalSearchConfig { Enabled = false, BaseUrl = "https://sx" }
    },
    "查询");
Check(offFail is { Kind: WebSearchFailureKind.Disabled } && closedProvider.Calls == 0,
    "外搜卡片关着时直接短路：以结果返回而不是抛异常，Provider 未被请求");
var (_, blankFail) = await offSvc.SearchAsync(
    new AiConfig
    {
        WebSearchEnabled = true, ExternalSearch = new ExternalSearchConfig { Enabled = true }
    },
    "查询");
Check(blankFail is { Kind: WebSearchFailureKind.Disabled } && blankFail.Reason.Contains("配置不完整"),
    "SearXNG 未填实例地址视为配置不完整，不发出请求");
var (_, unknownFail) = await offSvc.SearchAsync(
    new AiConfig
    {
        WebSearchEnabled = true,
        ExternalSearch = new ExternalSearchConfig { Enabled = true, BaseUrl = "https://x", Provider = "gpt" }
    },
    "查询");
Check(unknownFail is { Kind: WebSearchFailureKind.Disabled } && unknownFail.Reason.Contains("未知 provider"),
    "注册表里没有的 provider 明确报未知（gpt 已被归一化为 searxng）");

var cacheClock = new ExternalSearchTestClock();
var cacheProvider = new FakeSearchProvider("searxng",
    _ => Task.FromResult(new WebSearchOutcome { Hits = extHits }));
var cacheSvc = new ExternalSearchService(new[] { cacheProvider }, cacheClock,
    NullLogger<ExternalSearchService>.Instance);
var extCfg = new AiConfig { WebSearchEnabled = true, ExternalSearch = ExtConfig() };
var (firstRun, firstFail) = await cacheSvc.SearchAsync(extCfg, "杭州 天气");
Check(firstFail is null && firstRun.Hits.Count == 1 && !firstRun.ServedFromCache && cacheProvider.Calls == 1,
    "首次检索真实打到 Provider 且不标记缓存");
var (secondRun, secondFail) = await cacheSvc.SearchAsync(extCfg, "杭州 天气");
Check(secondFail is null && secondRun.ServedFromCache && cacheProvider.Calls == 1,
    "同 query 3 分钟内命中缓存，不再消耗一次检索");
await cacheSvc.SearchAsync(extCfg, "上海 天气");
Check(cacheProvider.Calls == 2, "不同 query 各自检索（缓存键含检索词）");
cacheClock.Advance(ExternalSearchService.CacheTtl.Add(TimeSpan.FromMinutes(1)));
var (expiredRun, _) = await cacheSvc.SearchAsync(extCfg, "杭州 天气");
Check(!expiredRun.ServedFromCache && cacheProvider.Calls == 3, "超过 3 分钟缓存过期，重新检索");

// 并发去重要确定性：假 Provider 挂在 TCS 上，两次调用同步进入缓存入口后再放行
var slowGate = new TaskCompletionSource<WebSearchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
var slowProvider = new FakeSearchProvider("searxng", _ => slowGate.Task);
var slowClock = new ExternalSearchTestClock();
var slowSvc = new ExternalSearchService(new[] { slowProvider }, slowClock,
    NullLogger<ExternalSearchService>.Instance);
var call1 = slowSvc.SearchAsync(extCfg, "周杰伦 最新 专辑");
Check(slowProvider.Calls == 1, "并发合流：第一个调用放行真实请求");
slowClock.Advance(TimeSpan.FromMilliseconds(5));
var call2 = slowSvc.SearchAsync(extCfg, "周杰伦 最新 专辑");
Check(slowProvider.Calls == 1, "并发合流：同 query 的第二个调用挂到同一请求上，不再发");
var call3 = slowSvc.SearchAsync(extCfg, "别的 话题");
Check(slowProvider.Calls == 2, "并发合流：不同 query 不受影响，照常发自己的请求");
slowGate.SetResult(new WebSearchOutcome { Hits = extHits });
var (r1, f1) = await call1;
var (r2, f2) = await call2;
var (r3, f3) = await call3;
Check(f1 is null && f2 is null && f3 is null
      && r1.Hits.Count == 1 && r2.Hits.Count == 1 && r3.Hits.Count == 1,
    "合流与并行调用都拿到同一份命中，不抛异常");
Check(!r1.ServedFromCache && r2.ServedFromCache && !r3.ServedFromCache,
    "只有复用既有结果的后来者标记 ServedFromCache");

var boomProvider = new FakeSearchProvider("searxng",
    _ => throw new WebSearchRequestException(WebSearchFailureKind.Transient, 503, "http 503"));
var boomClock = new ExternalSearchTestClock();
var boomSvc = new ExternalSearchService(new[] { boomProvider }, boomClock,
    NullLogger<ExternalSearchService>.Instance);
for (var i = 1; i <= 3; i++)
{
    var (_, fail) = await boomSvc.SearchAsync(extCfg, "会失败的 检索词");
    Check(fail is { Kind: WebSearchFailureKind.Transient } && boomProvider.Calls == i,
        $"第 {i} 次失败以结果返回而不是抛异常（熔断阈值 {ExternalSearchService.BreakerThreshold} 未到）");
}
var (_, openFail) = await boomSvc.SearchAsync(extCfg, "会失败的 检索词");
Check(boomProvider.Calls == 3 && openFail is { Kind: WebSearchFailureKind.Transient }
      && openFail.Reason.Contains("熔断"),
    "连续 3 次失败后熔断打开：第 4 次快速失败，不再打 Provider");
var switched = extCfg with { ExternalSearch = extCfg.ExternalSearch with { BaseUrl = "https://other.test/" } };
await boomSvc.SearchAsync(switched, "切换连接");
Check(boomProvider.Calls == 4, "旧地址熔断不影响新地址");
boomClock.Advance(ExternalSearchService.BreakerCooldown);
var (_, healedFail) = await boomSvc.SearchAsync(extCfg, "会失败的 检索词");
Check(boomProvider.Calls == 5 && healedFail is not null,
    "熔断冷却结束后恢复放行（本例仍失败，失败计数重新累积）");

var flakyProvider = new FakeSearchProvider("searxng", q => q.Contains("会好")
    ? Task.FromResult(new WebSearchOutcome { Hits = extHits })
    : throw new WebSearchRequestException(WebSearchFailureKind.Transient, 500, "http 500"));
var flakySvc = new ExternalSearchService(new[] { flakyProvider }, new ExternalSearchTestClock(),
    NullLogger<ExternalSearchService>.Instance);
await flakySvc.SearchAsync(extCfg, "失败 一");
await flakySvc.SearchAsync(extCfg, "失败 二");
await flakySvc.SearchAsync(extCfg, "会好 的词");
await flakySvc.SearchAsync(extCfg, "失败 三");
await flakySvc.SearchAsync(extCfg, "失败 四");
Check(flakyProvider.Calls == 5, "中间成功一次就清零连续失败：2 败 1 成 2 败后仍未熔断");
await flakySvc.SearchAsync(extCfg, "失败 五");
var (_, gatedFail) = await flakySvc.SearchAsync(extCfg, "失败 六");
Check(flakyProvider.Calls == 6 && gatedFail is not null && gatedFail.Reason.Contains("熔断"),
    "失败 五 恰是第 3 次连续失败 → 熔断打开，失败 六 快速失败");

var authProvider = new FakeSearchProvider("searxng",
    _ => throw new WebSearchRequestException(WebSearchFailureKind.Auth, 401, "auth rejected 401"));
var authSvc = new ExternalSearchService(new[] { authProvider }, new ExternalSearchTestClock(),
    NullLogger<ExternalSearchService>.Instance);
var (_, authFail) = await authSvc.SearchAsync(extCfg, "鉴权 失败");
Check(authFail is { Kind: WebSearchFailureKind.Auth, HttpStatus: 401 } && !authFail.Retryable,
    "鉴权失败归类为 Auth 且不可重试（不重试、不打兜底）");
var weirdProvider = new FakeSearchProvider("searxng",
    _ => throw new InvalidOperationException("搜索服务炸了"));
var weirdSvc = new ExternalSearchService(new[] { weirdProvider }, new ExternalSearchTestClock(),
    NullLogger<ExternalSearchService>.Instance);
var (_, weirdFail) = await weirdSvc.SearchAsync(extCfg, "任意");
Check(weirdFail is { Kind: WebSearchFailureKind.Transient } && weirdFail.Reason.Contains("炸了"),
    "未知异常同样转成失败结果，绝不打断聊天回复");

var stubHandler = new StubHttpHandler();
using var searxHttp = new HttpClient(stubHandler);
var searx = new SearxngProvider(searxHttp, NullLogger<SearxngProvider>.Instance);
var searxCfg = new ExternalSearchConfig { BaseUrl = "https://sx.example/", MaxResults = 2 };
stubHandler.Body = """
    {"results":[
      {"title":"标题一","url":"https://a.example/1","content":"摘要一"},
      {"title":"标题二","url":"https://a.example/2","content":"<b>摘要二</b>"},
      {"title":"标题三","url":"https://a.example/3","content":"摘要三"}]}
    """;
var searxOutcome = await searx.SearchAsync(searxCfg, "查询", default);
Check(searxOutcome.Hits.Count == 2 && searxOutcome.Hits[0].Title == "标题一"
      && searxOutcome.Hits[0].Snippet == "摘要一",
    "SearXNG JSON 解析：title/url/content 正确映射并按 MaxResults 截断");
Check(stubHandler.LastUrl!.StartsWith("https://sx.example/search") && stubHandler.LastUrl.Contains("format=json"),
    "请求打到 /search 并显式要求 JSON 输出");
stubHandler.StatusCode = 403;
stubHandler.Body = "JSON format is not enabled in settings.yml";
WebSearchRequestException? searx403 = null;
try { await searx.SearchAsync(searxCfg, "查询", default); }
catch (WebSearchRequestException ex) { searx403 = ex; }
Check(searx403 is { Kind: WebSearchFailureKind.Auth, HttpStatus: 403 } && searx403.Message.Contains("JSON 输出"),
    "SearXNG 403 且响应体提到 JSON：归类为鉴权失败并点名 JSON format 未开启（部署问题而非凭据问题）");
var (searxVerdict, searxDetail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    searx403 is null ? null : new WebSearchFailure(searx403.Kind, searx403.HttpStatus, searx403.Message),
    "searxng");
Check(searxVerdict == "auth_failed" && searxDetail.Contains("settings.yml"),
    "真实 SearXNG 403(JSON) 异常穿过 Judge 得到 settings.yml 修复指引");
// 空响应体的 403 是普通实例鉴权，不能误导用户去改 settings.yml
stubHandler.Body = "";
WebSearchRequestException? searx403Plain = null;
try { await searx.SearchAsync(searxCfg, "查询", default); }
catch (WebSearchRequestException ex) { searx403Plain = ex; }
Check(searx403Plain is { Kind: WebSearchFailureKind.Auth, HttpStatus: 403 }
      && searx403Plain.Message.Contains("auth rejected"),
    "响应体不提 JSON 的 403 按普通鉴权拒绝处理");
var (plainVerdict, plainDetail) = ExternalSearchProbe.Judge(WebSearchOutcome.Empty,
    searx403Plain is null ? null : new WebSearchFailure(searx403Plain.Kind, searx403Plain.HttpStatus, searx403Plain.Message));
Check(plainVerdict == "auth_failed" && plainDetail.Contains("鉴权") && !plainDetail.Contains("settings.yml"),
    "普通 403 穿过 Judge 提示查 Key/地址，不误报 JSON 部署问题");
stubHandler.StatusCode = 200;
stubHandler.Body = "{}";
WebSearchRequestException? badShape = null;
try { await searx.SearchAsync(searxCfg, "查询", default); }
catch (WebSearchRequestException ex) { badShape = ex; }
Check(badShape is { Kind: WebSearchFailureKind.InvalidResponse } && badShape.Message.Contains("results"),
    "响应缺 results 数组按 InvalidResponse 归类");
WebSearchRequestException? ssrf = null;
try { await searx.SearchAsync(new ExternalSearchConfig { BaseUrl = "ftp://x" }, "查询", default); }
catch (WebSearchRequestException ex) { ssrf = ex; }
Check(ssrf is { Kind: WebSearchFailureKind.InvalidResponse } && ssrf.Message.Contains("非法地址"),
    "BaseUrl 只放行 http/https（防 SSRF）");

Console.WriteLine("== 2l. 独立搜索服务（外搜）：AiChatService 运行时集成（捕获执行器，不出网） ==");
AiConfig RuntimeConfig(ExternalSearchConfig external) => new()
{
    ApiBaseUrl = "https://relay.example/v1",
    ModelName = "any-model",
    WebSearchEnabled = true,
    ExternalSearch = external
};
ExternalSearchConfig RuntimeSearx(bool enabled = true) => new()
{
    Enabled = enabled, Provider = "searxng", BaseUrl = "http://127.0.0.1:18189",
    MaxResults = 5, TimeoutSeconds = 8
};
AiChatService NewExtChat(ExternalSearchCaptureExecutor executor, IWebSearchProvider provider) => new(
    executor, new StubImageResolver(), new AiSearchCapabilityStore(),
    new ExternalSearchService(new[] { provider }, new ExternalSearchTestClock(),
        NullLogger<ExternalSearchService>.Instance),
    NullLogger<AiChatService>.Instance);
var runtimeHits = new[]
{
    new WebSearchHit { Title = "结果一", Url = "https://example.com/1", Snippet = "摘要" }
};

Check(new[] { "今天好累", "我最近睡得很差", "你怎么还没睡呢？" }.All(text =>
    !WebSearchTrigger.ShouldSearch(text, false, WebSearchTrigger.Mode.Auto)), "闲聊时间词和问号不触发外搜");
Check(WebSearchTrigger.ExtractQuery("https://example.org/docs") == "https://example.org/docs", "保留网址协议");
var coldClock = new ExternalSearchTestClock();
var cold = new ProactiveObserveService(coldClock);
cold.MarkSent("group", coldClock.GetUtcNow().UtcDateTime);
coldClock.Advance(TimeSpan.FromMinutes(1));
cold.Observe("group", "群友", "一起吃午饭？", "old");
coldClock.Advance(TimeSpan.FromMinutes(44));
Check(!cold.IsDue("group", new ProactiveChatConfig(), coldClock.GetUtcNow().UtcDateTime)
    && cold.PendingWindows().Count == 0, "冷却后不补评旧话题");
var imageBudget = new ExternalSearchCaptureExecutor((req, _) => new AiChatResponse
    { Content = "图片描述：老建筑\n检索词：老建筑修复" });
var lots = new FakeSearchProvider("searxng", _ => Task.FromResult(new WebSearchOutcome
    { Hits = Enumerable.Repeat(runtimeHits[0] with { Snippet = new string('字', 350) }, 4).ToArray() }));
var small = RuntimeConfig(RuntimeSearx()) with { MaxInputTokens = 5120 };
await NewExtChat(imageBudget, lots).ChatReplyAsync(AiConfig.DefaultSystemPrompt,
    [("user", "原图是否需要修复？")], new[] { "https://example.test/image" }, small, true);
var fit = AiRequestBudget.Fit(imageBudget.Last!, small);
Check(fit.HasImages && fit.Messages.Any(m => m.Text.Contains("原图是否需要修复"))
    && fit.LastUserText.Contains("【检索资料】"), "外搜小窗口保留问题和图片，优先压缩检索资料");
foreach (var statusCode in new[] { 429, 401, 503 })
{
    var attempts = 0;
    var failover = new ExternalSearchCaptureExecutor((_, _) => ++attempts == 1
        ? throw new AiRequestException(statusCode, "synthetic") : new AiChatResponse { Content = "备用回答" });
    var primary = new AiConfig { ModelName = "main", Fallback = new AiConfig { ModelName = "backup" } };
    try
    {
        await NewExtChat(failover, lots).ChatAsync("系统", [("user", "问题")], primary);
    }
    catch (AiRequestException ex) when (ex.StatusCode == 503) { }
    Check(failover.Models.SequenceEqual(statusCode == 503 ? new[] { "main" } : new[] { "main", "backup" }),
        $"模型切换 HTTP {statusCode} 明确拒绝才允许一次备用请求");
}

// 1) Force + 显式检索词（择机 Phase 2 / 两段式第二阶段的调用形状）
var forceExecutor = new ExternalSearchCaptureExecutor();
var forceProvider = new FakeSearchProvider("searxng",
    _ => Task.FromResult(new WebSearchOutcome { Hits = runtimeHits }));
var forceChat = NewExtChat(forceExecutor, forceProvider);
var forceReply = await forceChat.ChatWithSearchQueryAsync("你是群友",
    new List<(string Role, string Content)> { ("user", "今天杭州天气怎么样？") },
    RuntimeConfig(RuntimeSearx()), "杭州 今天 天气", default);
Check(forceProvider.Calls == 1 && forceExecutor.Calls.Count == 1,
    "Force + 显式检索词：Provider 只检索一次，执行器只收到一次请求");
Check(forceExecutor.Last is not null
      && forceExecutor.Last.Search == AiSearchIntent.Off
      && forceExecutor.Last.SystemPrompt.Contains("检索资料")
      && forceExecutor.Last.Messages[^1].Role == "user"
      && forceExecutor.Last.Messages[^1].Text.Contains("【检索资料】")
      && forceExecutor.Last.Messages.Any(m => m.Text.Contains("https://example.com/1"))
      && forceReply.Content == "ok",
    "资料注入在末尾且命中 URL 可见，模型侧以 Off 发送并正常回复");

// 2) auto 档闲聊：不触发，原请求照发
var idleExecutor = new ExternalSearchCaptureExecutor();
var idleProvider = new FakeSearchProvider("searxng",
    _ => Task.FromResult(new WebSearchOutcome { Hits = runtimeHits }));
var idleChat = NewExtChat(idleExecutor, idleProvider);
await idleChat.ChatAsync("系统",
    new List<(string Role, string Content)> { ("user", "在吗，聊会儿天") },
    RuntimeConfig(RuntimeSearx()), default);
Check(idleProvider.Calls == 0 && idleExecutor.Last?.Search == AiSearchIntent.Inherit,
    "auto 档闲聊不触发外搜，原请求按 Inherit 照发");

// 3) auto 档时效消息：触发并注入
var freshExecutor = new ExternalSearchCaptureExecutor();
var freshProvider = new FakeSearchProvider("searxng",
    _ => Task.FromResult(new WebSearchOutcome { Hits = runtimeHits }));
var freshChat = NewExtChat(freshExecutor, freshProvider);
await freshChat.ChatAsync("系统",
    new List<(string Role, string Content)> { ("user", "今天的新闻有什么") },
    RuntimeConfig(RuntimeSearx()), default);
Check(freshProvider.Calls == 1 && freshExecutor.Last?.Search == AiSearchIntent.Off
      && freshExecutor.Last!.Messages[^1].Text.Contains("【检索资料】"),
    "auto 档时效消息触发外搜并注入资料");

// 4) 0 条结果：无资料，即使开着兜底也不再打内建
var zeroExecutor = new ExternalSearchCaptureExecutor();
var zeroProvider = new FakeSearchProvider("searxng", _ => Task.FromResult(WebSearchOutcome.Empty));
var zeroChat = NewExtChat(zeroExecutor, zeroProvider);
var zeroConfig = RuntimeConfig(RuntimeSearx()) with
{
    WebSearchShape = "enable_search", WebSearchEndpoint = "openai",
    ExternalSearch = RuntimeSearx() with { FallbackToBuiltin = true }
};
await zeroChat.ChatAsync("系统",
    new List<(string Role, string Content)> { ("user", "今天新闻") },
    zeroConfig, default);
Check(zeroProvider.Calls == 1 && zeroExecutor.Last?.Search == AiSearchIntent.Inherit
      && zeroExecutor.Strategy?.Shape is null,
    "0 条结果视为无资料：即使 FallbackToBuiltin=true 也不打内建（strategy.Shape 为 null）");

// 5) 外搜失败 + 显式兜底：内建通道重试
var fallbackExecutor = new ExternalSearchCaptureExecutor();
var fallbackProvider = new FakeSearchProvider("searxng",
    _ => throw new WebSearchRequestException(WebSearchFailureKind.Transient, 500, "http 500"));
var fallbackChat = NewExtChat(fallbackExecutor, fallbackProvider);
var fallbackConfig = RuntimeConfig(RuntimeSearx()) with
{
    WebSearchShape = "enable_search", WebSearchEndpoint = "openai",
    ExternalSearch = RuntimeSearx() with { FallbackToBuiltin = true }
};
await fallbackChat.ChatAsync("系统",
    new List<(string Role, string Content)> { ("user", "今天的新闻") },
    fallbackConfig, default);
Check(fallbackExecutor.Strategy?.Shape == "enable_search",
    "外搜失败且 FallbackToBuiltin=true：退回内建搜索通道（strategy.Shape=enable_search）");

// 6) 带图：先看图提炼检索词，第二阶段保留原图 + 看图结论 + 检索资料
var visionSeen = 0;
var visionExecutor = new ExternalSearchCaptureExecutor((request, _) =>
{
    visionSeen++;
    return visionSeen == 1
        ? new AiChatResponse { Content = "图片描述：左红右蓝\n检索词：颜色 对比 测试" }
        : new AiChatResponse { Content = "ok" };
});
var visionProvider = new FakeSearchProvider("searxng",
    _ => Task.FromResult(new WebSearchOutcome { Hits = runtimeHits }));
var visionChat = NewExtChat(visionExecutor, visionProvider);
var visionReply = await visionChat.ChatWithImagesAsync("系统", "这张图在说啥",
    new[] { "https://img.example/a.png" }, RuntimeConfig(RuntimeSearx()), null, default);
Check(visionProvider.Calls == 1 && visionExecutor.Calls.Count == 2,
    "带图外搜两段式：Provider 检索一次，看图与正式回答各一次调用");
Check(visionExecutor.Calls[0].Request.Search == AiSearchIntent.Off
      && visionExecutor.Calls[0].Request.HasImages,
    "看图这步以 Off 意图发送并携带原图（不继承全局联网开关）");
var visionSecond = visionExecutor.Calls[1].Request;
Check(visionSecond.Search == AiSearchIntent.Off
      && visionSecond.Messages.Any(m => m.Images.Count == 1)
      && visionSecond.Messages.Any(m => m.Text.Contains("图片已识别内容"))
      && visionSecond.Messages.Any(m => m.Text.Contains("【检索资料】"))
      && visionReply.Content == "ok",
    "第二阶段保留原图并附「图片已识别内容」与【检索资料】，回复不打断");

// 7) 外搜卡片关闭：不碰 Provider，走升级前的旧路径
var legacyExecutor = new ExternalSearchCaptureExecutor();
var legacyProvider = new FakeSearchProvider("searxng",
    _ => Task.FromResult(new WebSearchOutcome { Hits = runtimeHits }));
var legacyChat = NewExtChat(legacyExecutor, legacyProvider);
await legacyChat.ChatAsync("系统",
    new List<(string Role, string Content)> { ("user", "今天新闻") },
    RuntimeConfig(RuntimeSearx(enabled: false)), default);
Check(legacyProvider.Calls == 0 && legacyExecutor.Last?.Search == AiSearchIntent.Inherit,
    "外搜卡片关闭时不碰 Provider，行为与升级前一致");

Console.WriteLine("== 2m. 独立搜索服务（外搜）：Tavily/博查/Brave/DeepSeek/自定义 Provider 契约（假 HTTP，不出网） ==");
var contractHandler = new StubHttpHandler();
using var contractHttp = new HttpClient(contractHandler);
var tavily = new TavilyProvider(contractHttp, NullLogger<TavilyProvider>.Instance);
var bocha = new BochaProvider(contractHttp, NullLogger<BochaProvider>.Instance);
var brave = new BraveProvider(contractHttp, NullLogger<BraveProvider>.Instance);
var deepseek = new DeepseekProvider(contractHttp, NullLogger<DeepseekProvider>.Instance);
var custom = new CustomProvider(contractHttp, NullLogger<CustomProvider>.Instance);

contractHandler.Body = """{"results":[{"title":"T 标题","url":"https://t.example/1","content":"正文摘要"}]}""";
var tavilyOutcome = await tavily.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k-tavily", MaxResults = 5 }, "测试 检索", default);
Check(contractHandler.LastMethod == "POST" && contractHandler.LastUrl == "https://api.tavily.com/search",
    "Tavily 留空 BaseUrl 时 POST 官方默认端点 /search");
Check(contractHandler.LastHeaders.TryGetValue("Authorization", out var tavAuth) && tavAuth == "Bearer k-tavily",
    "Tavily 用 Authorization: Bearer 携带 Key");
Check(contractHandler.LastRequestBody!.Contains("\"query\":")
      && contractHandler.LastRequestBody.Contains("\"max_results\":"),
    "Tavily 请求体带 query 与 max_results");
Check(tavilyOutcome.Hits.Count == 1 && tavilyOutcome.Hits[0].Snippet == "正文摘要",
    "Tavily 解析 results[].content 为 Snippet");
await tavily.SearchAsync(new ExternalSearchConfig { ApiKey = "k", BaseUrl = "https://gw.example/tv" }, "查询", default);
Check(contractHandler.LastUrl == "https://gw.example/tv/search",
    "Tavily 非空 BaseUrl 覆盖默认端点并自动补 /search 路径");

contractHandler.Body = """
    {"code":200,"data":{"webPages":{"value":[
      {"name":"博查标题","url":"https://b.example/1","summary":"博查摘要"}]}}}
    """;
var bochaOutcome = await bocha.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k-bocha", MaxResults = 5 }, "测试 检索", default);
Check(contractHandler.LastMethod == "POST" && contractHandler.LastUrl == "https://api.bochaai.com/v1/web-search",
    "博查留空 BaseUrl 时 POST 官方默认端点");
Check(contractHandler.LastHeaders["Authorization"] == "Bearer k-bocha", "博查用 Bearer 携带 Key");
Check(contractHandler.LastRequestBody!.Contains("\"count\":"), "博查请求体带 count 条数");
Check(bochaOutcome.Hits.Count == 1 && bochaOutcome.Hits[0].Title == "博查标题"
      && bochaOutcome.Hits[0].Snippet == "博查摘要",
    "博查解析 data.webPages.value[] 的 name/url/summary");
await bocha.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k", BaseUrl = "https://gw.example/bocha/v1/web-search" }, "查询", default);
Check(contractHandler.LastUrl == "https://gw.example/bocha/v1/web-search",
    "博查非空 BaseUrl 原样使用（自建网关直接给完整端点）");

contractHandler.Body = """{"web":{"results":[{"title":"B 标题","url":"https://br.example/1","description":"Brave 摘要"}]}}""";
var braveOutcome = await brave.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k-brave", MaxResults = 3 }, "测试 检索", default);
Check(contractHandler.LastMethod == "GET"
      && contractHandler.LastUrl!.StartsWith("https://api.search.brave.com/res/v1/web/search?")
      && contractHandler.LastUrl.Contains("q=") && contractHandler.LastUrl.Contains("count=3"),
    "Brave 留空 BaseUrl 时 GET 官方默认端点并带 q/count");
Check(contractHandler.LastHeaders["X-Subscription-Token"] == "k-brave",
    "Brave 用 X-Subscription-Token 携带 Key");
Check(braveOutcome.Hits.Count == 1 && braveOutcome.Hits[0].Snippet == "Brave 摘要",
    "Brave 解析 web.results[].description 为 Snippet");
await brave.SearchAsync(new ExternalSearchConfig { ApiKey = "k", BaseUrl = "https://gw.example/brave" }, "查询", default);
Check(contractHandler.LastUrl!.StartsWith("https://gw.example/brave?"),
    "Brave 非空 BaseUrl 覆盖官方默认端点");

contractHandler.Body = """
    {"results":[{"title":"DS 标题","url":"https://ds.example/1",
      "snippet":"短摘要","summary":"长摘要","content":"正文"}]}
    """;
var deepseekOutcome = await deepseek.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k-ds", MaxResults = 4 }, "测试 检索", default);
Check(contractHandler.LastMethod == "POST"
      && contractHandler.LastUrl == "https://api.deepseek.com/v1/tools/search",
    "DeepSeek 留空 BaseUrl 时 POST 官方默认端点 /v1/tools/search");
Check(contractHandler.LastHeaders["Authorization"] == "Bearer k-ds",
    "DeepSeek 用 Authorization: Bearer 携带 Key");
Check(contractHandler.LastRequestBody!.Contains("\"query\":")
      && contractHandler.LastRequestBody.Contains("\"count\":4"),
    "DeepSeek 请求体带 query 与 count");
Check(deepseekOutcome.Hits.Count == 1 && deepseekOutcome.Hits[0].Snippet == "长摘要",
    "DeepSeek 优先解析信息量更大的 summary");
await deepseek.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k", BaseUrl = "https://api.deepseek.com" }, "查询", default);
Check(contractHandler.LastUrl == "https://api.deepseek.com/v1/tools/search",
    "DeepSeek BaseUrl 填站点根时自动补全 /v1/tools/search");
await deepseek.SearchAsync(
    new ExternalSearchConfig { ApiKey = "k", BaseUrl = "https://gw.example/ds/v1/tools/search" },
    "查询", default);
Check(contractHandler.LastUrl == "https://gw.example/ds/v1/tools/search",
    "DeepSeek 完整端点原样使用，不重复拼路径");

contractHandler.Body = """
    {"results":[{"name":"C 标题","link":"https://c.example/1","summary":"C 摘要"}]}
    """;
var customOutcome = await custom.SearchAsync(
    new ExternalSearchConfig { BaseUrl = "https://search.example/api", MaxResults = 2 }, "测试 检索", default);
Check(contractHandler.LastMethod == "POST" && contractHandler.LastUrl == "https://search.example/api",
    "自定义通道 POST 用户填写的完整端点");
Check(!contractHandler.LastHeaders.ContainsKey("Authorization"),
    "自定义通道不填 Key 时不发鉴权头");
Check(contractHandler.LastRequestBody!.Contains("\"query\":")
      && contractHandler.LastRequestBody.Contains("\"count\":2"),
    "自定义通道请求体带 query 与 count");
Check(customOutcome.Hits.Count == 1 && customOutcome.Hits[0].Title == "C 标题"
      && customOutcome.Hits[0].Url == "https://c.example/1"
      && customOutcome.Hits[0].Snippet == "C 摘要",
    "自定义通道兼容 name/link/summary 别名");
await custom.SearchAsync(
    new ExternalSearchConfig { BaseUrl = "https://search.example/api", ApiKey = "k-custom" }, "查询", default);
Check(contractHandler.LastHeaders["Authorization"] == "Bearer k-custom",
    "自定义通道填了 Key 则用 Bearer 发送");

Console.WriteLine("== 3g. 面板口令哈希（PBKDF2 迭代升级与旧格式兼容） ==");
var panelHash = PanelPasswordHasher.Hash("s3cret-pass");
Check(panelHash.Split('$').Length == 4 && panelHash.Split('$')[1] == "600000",
    "新格式哈希带迭代数字段（60 万次）");
Check(PanelPasswordHasher.Verify(panelHash, "s3cret-pass"), "新格式哈希校验通过");
Check(!PanelPasswordHasher.Verify(panelHash, "wrong-pass"), "错误口令校验失败");
Check(!PanelPasswordHasher.Verify("sha256$not-base64!$zz", "s3cret-pass"), "畸形存储值判为校验失败而非抛异常");
Check(PanelPasswordHasher.NeedsRehash(panelHash) is false, "新格式不需要重哈希");
// 旧格式（无迭代数段，10 万次）：升级前部署的存量哈希必须继续可校验
var legacySalt = Convert.FromBase64String("AAAAAAAAAAAAAAAAAAAAAA==");
var legacyPbkdf2 = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
    "s3cret-pass", legacySalt, 100_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
var legacyHash = $"sha256${Convert.ToBase64String(legacySalt)}$" +
    Convert.ToHexString(legacyPbkdf2).ToLowerInvariant();
Check(PanelPasswordHasher.Verify(legacyHash, "s3cret-pass"), "旧格式哈希（无迭代数段）仍可校验通过");
Check(!PanelPasswordHasher.Verify(legacyHash, "wrong-pass"), "旧格式哈希校验错误口令失败");
Check(PanelPasswordHasher.NeedsRehash(legacyHash), "旧格式哈希标记为需要重哈希");
PanelPasswordStoreChecks.Run(Check);
if (!await PanelSecurityChecks.RunAsync()) ok = false;

Console.WriteLine("== 3h. 分层更新、清单与签名（纯逻辑） ==");
var defaultUpdate = new UpdateSettings();
defaultUpdate.Normalize();
Check(defaultUpdate.Mode == UpdateSettings.ModeAuto &&
      defaultUpdate.Source == UpdateSettings.SourceGitHub,
    "更新设置默认：自动方式 + GitHub 官方源");
Check(defaultUpdate.Validate(out _) && UpdateSignature.TryValidatePublicKey(defaultUpdate.PublicKey, out _),
    "官方源内置公钥可用于验签");
var officialUpdate = new UpdateSettingsDto { Mode = UpdateSettings.ModeFull }.ToSettings();
officialUpdate.Normalize();
Check(officialUpdate.Mode == UpdateSettings.ModeFull && officialUpdate.Source == UpdateSettings.SourceGitHub &&
      officialUpdate.PublicKey == UpdateSettings.DefaultPublicKey,
    "只提交更新方式时自动使用官方源和内置公钥");
officialUpdate.ManifestUrl = "https://mirror.example.com/update.json";
officialUpdate.PublicKey = "previous-key";
officialUpdate.Normalize();
Check(officialUpdate.ManifestUrl == "" && officialUpdate.PublicKey == UpdateSettings.DefaultPublicKey,
    "切回官方源时不沿用镜像地址或公钥");

var mirrorUpdate = new UpdateSettings
{
    Source = UpdateSettings.SourceMirror,
    ManifestUrl = "https://mirror.example.com/mutter-bot/update.json",
    PublicKey = "configured"
};
mirrorUpdate.Normalize();
Check(mirrorUpdate.Validate(out _) && mirrorUpdate.PublicKey == "configured", "镜像源保留自己的清单与公钥");
var missingKey = new UpdateSettings
{
    Source = UpdateSettings.SourceMirror,
    ManifestUrl = "https://mirror.example.com/mutter-bot/update.json",
    PublicKey = string.Empty
};
missingKey.Normalize();
Check(!missingKey.Validate(out _), "镜像源缺少公钥时拒绝保存");
var insecureMirror = new UpdateSettings
{
    Source = UpdateSettings.SourceCustom,
    ManifestUrl = "http://mirror.example.com/update.json",
    PublicKey = "configured"
};
Check(!insecureMirror.Validate(out _), "镜像源拒绝 HTTP 清单地址");

using (var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
{
    var publicKey = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());
    var payload = Encoding.UTF8.GetBytes("""{"version":"2.0.5"}""");
    var signature = Convert.ToBase64String(signingKey.SignData(
        payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    Check(UpdateSignature.TryValidatePublicKey(publicKey, out _), "ECDSA P-256 公钥格式可识别");
    Check(UpdateSignature.TryVerify(payload, signature, publicKey, out _), "清单签名校验通过");
    Check(!UpdateSignature.TryVerify(Encoding.UTF8.GetBytes("""{"version":"9.9.9"}"""),
            signature, publicKey, out _),
        "清单被篡改时签名校验失败");
    Check(!UpdateSignature.TryValidatePublicKey("not-a-public-key", out _), "非法公钥被拒绝");
}

// CI 用 OpenSSL 生成 DER 签名；这里固定一组 OpenSSL 产物，防止 .NET 默认的 P1363
// 签名格式与发布流水线错位。
const string opensslPayload = "mutter-update-manifest-test";
const string opensslPublicKey =
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEi+LT02j42M77a+ILW73HyRw566HVwPnpHon0aBLZHmb4Do7PnU2uP2dPQgFgT7trhZ3AxNgrsptckqZlZOjNoA==";
const string opensslSignature =
    "MEYCIQD9Fx4tT1FE2Jy5jNQx0oqCJSFO4wlFtPHp8WKNnwx13AIhAMBrUIgQaMoU1vq1SZSwkdI3H2ha6TDW1enClolU+mYT";
Check(UpdateSignature.TryVerify(
        Encoding.UTF8.GetBytes(opensslPayload), opensslSignature, opensslPublicKey, out _),
    "OpenSSL 生成的 DER 签名可被 .NET 校验（发布流水线与客户端格式一致）");

var currentRuntime = $"{Environment.Version.Major}.{Environment.Version.Minor}.{Environment.Version.Build}";
Check(UpdateService.IsAppRuntimeCompatible(currentRuntime, "self-contained", out _),
    "运行时版本一致时应用层包可用");
Check(!UpdateService.IsAppRuntimeCompatible("1.0.0", "self-contained", out _),
    "运行时版本不一致时拒绝应用层包");
Check(UpdateService.IsAppRuntimeCompatible(null, "framework-dependent", out _),
    "框架依赖包不绑定内置运行时版本");

Check(UpdateService.TryResolveAssetUrl(
        "https://github.com/o/r/releases/latest/download/update.json",
        "a.zip", out var resolvedAsset, out _) &&
      resolvedAsset.EndsWith("/download/a.zip", StringComparison.Ordinal),
    "清单相对资产地址按清单目录解析");
Check(!UpdateService.TryResolveAssetUrl(
        "https://github.com/o/r/releases/latest/download/update.json",
        "http://evil.example/a.zip", out _, out _),
    "资产地址必须是 HTTPS");

Check(AppLayerManifest.IsSafeRelativePath("wwwroot/assets/index.js", out _),
    "应用层清单允许子目录文件");
Check(!AppLayerManifest.IsSafeRelativePath("../evil.dll", out _), "应用层清单拒绝 ..");
Check(!AppLayerManifest.IsSafeRelativePath("/etc/passwd", out _), "应用层清单拒绝绝对路径");
Check(!AppLayerManifest.IsSafeRelativePath("appsettings.json", out _), "应用层清单拒绝配置文件");
Check(!AppLayerManifest.IsSafeRelativePath("mutter-bot.db", out _), "应用层清单拒绝数据库");
Check(AppLayerManifest.IsProtectedPath("update-settings.json")
    && AppLayerManifest.IsProtectedPath("outbound-settings.json"),
    "update-settings.json / outbound-settings.json 在所有更新路径中受保护");

var manifestJson = """
    {"schema":1,"version":"2.0.5","assets":[
      {"name":"mutter-bot-v2.0.5-win-x64-self-contained.zip","kind":"full",
       "rid":"win-x64","flavor":"self-contained","runtimeVersion":"9.0.18",
       "size":49114326,"sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
       "url":"mutter-bot-v2.0.5-win-x64-self-contained.zip"}]}
    """;
Check(UpdateManifest.TryParse(Encoding.UTF8.GetBytes(manifestJson), out _) is not null,
    "合法 update.json 可解析");
await UpdateMirrorChecks.RunAsync(Check);
var badManifestJson = manifestJson.Replace(
    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "bad", StringComparison.Ordinal);
Check(UpdateManifest.TryParse(Encoding.UTF8.GetBytes(badManifestJson), out _) is null,
    "SHA256 非法的 update.json 被拒绝");
var dateManifestJson = manifestJson.Replace(
    "\"version\":\"2.0.5\"", "\"version\":\"261109\"", StringComparison.Ordinal);
Check(UpdateManifest.TryParse(Encoding.UTF8.GetBytes(dateManifestJson), out _) is not null,
    "日期版本清单（261109）可解析：AppVersion 负责补齐 System.Version 所需的 major.minor");

Check(AppVersion.Normalize("v261109.0.0") == "261109"
      && AppVersion.Normalize("261109") == "261109"
      && AppVersion.Normalize("2.4.0") == "2.4.0",
    "版本归一化：日期版本去掉补零段，旧格式 x.y.z 保持不变");
Check(AppVersion.TryParse("261109", out var dateVersion) && dateVersion == new Version(261109, 0, 0),
    "纯日期版本 261109 补齐后可比较（System.Version 至少要求 major.minor）");
Check(AppVersion.TryParse("v2.4.0", out var legacyVersion) && legacyVersion == new Version(2, 4, 0)
      && !AppVersion.TryParse("not-a-version", out _),
    "旧格式仍可解析，非法版本号明确失败");
Check(AppVersion.Normalize("261109.1.0") == "261109.1",
    "同日再发布追加序号时保留 .1（261109.1.0 → 261109.1）");
Check(AppVersion.Current != "unknown" && !AppVersion.Current.Contains('+'),
    $"当前构建版本可展示且不泄漏提交元数据（{AppVersion.Current}）");

Console.WriteLine("== 3i. Linux 更新文件替换（运行中的可执行文件） ==");
if (!OperatingSystem.IsLinux())
{
    Console.WriteLine("SKIP  非 Linux 平台跳过");
}
else
{
    var replaceRoot = Path.Combine(
        Path.GetTempPath(), "mutter-replace-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(replaceRoot);
    System.Diagnostics.Process? running = null;
    try
    {
        var target = Path.Combine(replaceRoot, "running-exe");
        var replacement = Path.Combine(replaceRoot, "replacement");
        File.Copy("/bin/sleep", target);
        File.SetUnixFileMode(
            target,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        File.WriteAllText(replacement, "replacement");
        running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = target,
            Arguments = "30",
            UseShellExecute = false
        }) ?? throw new InvalidOperationException("无法启动测试进程");
        Thread.Sleep(250);

        // 旧实现用 File.Copy(overwrite: true) 直接覆盖运行中的文件，Linux 会抛 ETXTBSY；
        // 新实现先写同目录临时文件再 rename，运行中的进程继续持有旧 inode。
        UpdateApplier.ReplaceFile(replacement, target);
        Check(File.ReadAllText(target) == "replacement",
            "应用层更新可替换运行中的可执行文件（Linux rename 语义）");
    }
    catch (Exception ex)
    {
        Check(false, "应用层更新替换运行中可执行文件失败：" + ex.Message);
    }
    finally
    {
        try { running?.Kill(); } catch { }
        running?.Dispose();
        try { Directory.Delete(replaceRoot, recursive: true); } catch { }
    }
}

Console.WriteLine("== 3j. 择机决策模型：配置、状态、问题集与解析（纯逻辑） ==");
Check(DecisionModelConfig.IsValidPath("llm") && DecisionModelConfig.IsValidPath("decision_model")
      && DecisionModelConfig.IsValidPath(" SHADOW ") && !DecisionModelConfig.IsValidPath("other")
      && !DecisionModelConfig.IsValidPath("") && !DecisionModelConfig.IsValidPath(null),
    "决策通路只接受 llm / decision_model / shadow，拼错不会静默落回默认");
Check(DecisionModelConfig.NormalizePath(" Decision_Model ") == DecisionModelConfig.PathDecisionModel
      && DecisionModelConfig.NormalizePath("bogus") == DecisionModelConfig.PathLlm,
    "通路归一化大小写与空白，未知值回退 llm");
Check(DecisionModelConfig.NormalizeThreshold(0.001) == DecisionModelConfig.MinThreshold
      && DecisionModelConfig.NormalizeThreshold(2) == DecisionModelConfig.MaxThreshold
      && DecisionModelConfig.NormalizeThreshold(0.567) == 0.57
      && DecisionModelConfig.NormalizeThreshold(double.NaN) == DecisionModelConfig.DefaultThreshold,
    "阈值钳制在 0.05~0.95、保留两位小数，非有限值回退默认");
var configuredModel = new DecisionModelConfig
{
    Endpoint = "  https://router.example.invalid/api/v1/decisions  ",
    ApiKey = "  synthetic-decision-key  ",
    Model = "  typesafe/jev-latest  ",
    TimeoutSeconds = 99,
    IncludeImages = true
}.Normalized();
Check(configuredModel.IsConfigured && configuredModel.TimeoutSeconds == DecisionModelConfig.CeilingTimeoutSeconds
      && configuredModel.Endpoint == "https://router.example.invalid/api/v1/decisions"
      && configuredModel.ApiKey == "synthetic-decision-key"
      && configuredModel.IncludeImages && !new DecisionModelConfig().IncludeImages,
    "决策模型配置归一化并钳制超时上限，图片输入默认关闭且可保留开启状态");
Check(!new DecisionModelConfig { Endpoint = "https://x.invalid/decisions", ApiKey = "", Model = "m" }.IsConfigured
      && !new DecisionModelConfig { Endpoint = "ftp://x.invalid/decisions", ApiKey = "k", Model = "m" }.IsConfigured
      && !new DecisionModelConfig { Endpoint = "https://x.invalid/decisions", ApiKey = "k", Model = " " }.IsConfigured,
    "连接完整性要求 http/https 端点、密钥与模型名");
Check(!configuredModel.Describe().Contains("synthetic-decision-key") && !configuredModel.Describe().Contains("router.example.invalid")
      && configuredModel.Describe().Contains("typesafe/jev-latest"),
    "配置公开描述不含地址与密钥");

var decisionGlobal = new ProactiveChatConfig
{
    DecisionPath = DecisionModelConfig.PathDecisionModel,
    DecisionThreshold = 0.62,
    DecisionModel = configuredModel
}.Normalize();
Check(decisionGlobal.DecisionPath == DecisionModelConfig.PathDecisionModel && decisionGlobal.DecisionThreshold == 0.62
      && new ProactiveChatConfig().DecisionPath == DecisionModelConfig.PathLlm
      && new ProactiveChatConfig().DecisionThreshold == DecisionModelConfig.DefaultThreshold,
    "择机配置携带默认 llm 通路与 0.5 阈值，并归一化嵌套连接");
var decisionOverride = JsonSerializer.Deserialize<ProactiveOverrides>("""
    {"decisionPath":"shadow","decisionThreshold":1.5,"decisionModel":{"endpoint":"https://evil.invalid"},
     "decisionModelStatus":{"verifiedAt":"x"}}
    """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Normalize();
Check(decisionOverride.DecisionPath == DecisionModelConfig.PathShadow && decisionOverride.DecisionThreshold == 0.95,
    "群级覆盖可改通路与阈值并受钳制");
Check(decisionOverride.Extra is null, "群级覆盖拒绝全局连接字段（decisionModel / decisionModelStatus）");
var invalidPathOverride = JsonSerializer.Deserialize<ProactiveOverrides>("""{"decisionPath":"whatever"}""",
    new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Normalize();
Check(invalidPathOverride.DecisionPath is null, "群级非法通路归一为继承全局");
var mergedDecision = decisionGlobal.WithOverrides(new ProactiveOverrides
{
    DecisionPath = DecisionModelConfig.PathShadow, DecisionThreshold = 0.8
});
Check(mergedDecision.DecisionPath == DecisionModelConfig.PathShadow && mergedDecision.DecisionThreshold == 0.8
      && decisionGlobal.DecisionPath == DecisionModelConfig.PathDecisionModel && decisionGlobal.DecisionThreshold == 0.62,
    "群级覆盖合并通路/阈值且不改全局对象");
var roundTripOverride = ProactiveOverridesCodec.Decode(ProactiveOverridesCodec.Encode(new ProactiveOverrides
{
    DecisionPath = DecisionModelConfig.PathShadow, DecisionThreshold = 0.8
}));
Check(roundTripOverride.DecisionPath == DecisionModelConfig.PathShadow && roundTripOverride.DecisionThreshold == 0.8
      && roundTripOverride.Extra is null,
    "群级通路/阈值覆盖可落库往返，不会退化成未知键");
Check(ProactiveOverridesCodec.Decode("""{"decisionPath":42,"decisionThreshold":"x","cooldownMinutes":7}""") is
      { DecisionPath: null, DecisionThreshold: null, CooldownMinutes: 7 },
    "坏类型的通路/阈值覆盖单字段丢弃，不影响其他覆盖");
var encodedDecision = DecisionModelJsonCodec.Encode(configuredModel);
var decodedDecision = DecisionModelJsonCodec.Decode(encodedDecision);
Check(decodedDecision with { VerifiedAt = null } == configuredModel with { VerifiedAt = null }
      && DecisionModelJsonCodec.Decode("{not-json").Endpoint == ""
      && DecisionModelJsonCodec.Decode("").ApiKey == "" && DecisionModelJsonCodec.Encode(null) == "",
    "决策连接 JSON 编解码可往返，坏数据回退未配置");

var decisionState = ProactiveDecisionStateBuilder.Build(new ProactiveWindow
{
    GroupId = "GROUP",
    Messages = Enumerable.Range(0, 15)
        .Select(i => new ObservedMessage(i == 14 ? "很长的发言人名字" : $"群友{i}",
            new string((char)('a' + i % 26), 800), $"m{i}",
            fixedNow.AddSeconds(-5 - (14 - i) * 5), i == 13 ? ["https://img.invalid/secret"] : null))
        .ToArray(),
    LastMessageId = "m14",
    LastMessageUtcAt = fixedNow.AddSeconds(-5)
}, [("assistant", "很旧的背景第一行"), ("user", "较早话题"), ("assistant", new string('背', 4000))], fixedNow);
Check(decisionState.Now == "2026-10-23 12:15（周五，北京时间）" && decisionState.Note == ProactiveDecisionStateBuilder.StateNote,
    "决策状态带当前北京时间与固定说明");
Check(decisionState.Window.Count >= 2 && decisionState.Window.Count < 15
      && decisionState.Window[^1].Text.Length <= ProactiveDecisionStateBuilder.MaxMessageChars
      && decisionState.Window[^1].Speaker.Length <= ProactiveDecisionStateBuilder.MaxSpeakerChars,
    "窗口按预算从最旧消息开始裁剪并限制单条/昵称长度");
Check(decisionState.Window[^1].SecondsAgo == 5 && decisionState.Window.Any(m => m.HasImage)
      && !JsonSerializer.Serialize(decisionState).Contains("img.invalid"),
    "状态只带 hasImage 标志与相对秒数，不泄露图片地址");
Check(decisionState.Background.Count is >= 1 and <= ProactiveDecisionStateBuilder.MaxBackgroundLines
      && decisionState.Background.All(line => line.Length <= ProactiveDecisionStateBuilder.MaxMessageChars * 2)
      && decisionState.Background.Sum(line => line.Length) <= ProactiveDecisionStateBuilder.MaxBackgroundChars
      && decisionState.Background[^1] == new string('背', 600),
    "背景历史同样有行数/字数上限并保持时间顺序");
var decisionImageWindow = new ProactiveWindow
{
    GroupId = "GROUP",
    Messages =
    [
        new ObservedMessage("群友甲", "第一条带图", "img-m1", fixedNow.AddSeconds(-20), ["https://img.invalid/first.png"]),
        new ObservedMessage("群友乙", "纯文字", "img-m2", fixedNow.AddSeconds(-10)),
        new ObservedMessage("群友丙", "第三条带图", "img-m3", fixedNow.AddSeconds(-5),
            ["https://img.invalid/second.png", "https://img.invalid/not-attached.png"])
    ],
    LastMessageId = "img-m3",
    LastMessageUtcAt = fixedNow.AddSeconds(-5)
};
var decisionImageMap = new Dictionary<string, int>(StringComparer.Ordinal)
{
    ["https://img.invalid/first.png"] = 1,
    ["https://img.invalid/second.png"] = 2
};
var decisionImageState = ProactiveDecisionStateBuilder.Build(decisionImageWindow, [], fixedNow, decisionImageMap);
Check(decisionImageState.Note == ProactiveDecisionStateBuilder.StateNoteWithImages
      && decisionImageState.Window[0].ImageIndexes?.SequenceEqual([1]) == true
      && decisionImageState.Window[1].ImageIndexes is null
      && decisionImageState.Window[2].ImageIndexes?.SequenceEqual([2]) == true
      && decisionImageState.Window[2].HasImage
      && !JsonSerializer.Serialize(decisionImageState).Contains("img.invalid"),
    "开启图片输入后状态只带图片编号与看图说明，不泄露图片地址");
var questionsEager = ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessEager);
Check(ProactiveDecisionQuestions.Version == "v2" && questionsEager.Count == 3
      && questionsEager[0] is { Id: "should_speak", Kind: DecisionQuestionKind.Noul }
      && questionsEager[1] is { Id: "value", Kind: DecisionQuestionKind.Score }
      && questionsEager[2] is { Id: "blocker", Kind: DecisionQuestionKind.Choice },
    "v2 问题集包含 should_speak(noul) / value(score) / blocker(choice)");
Check(questionsEager[0].Instructions.Contains(ProactivePrompts.Tendency(ProactiveChatConfig.LivelinessEager))
      && questionsEager[0].NoulCriteria?.False.Contains("没有新角度可补充") == true
      && !questionsEager[0].Optional && questionsEager[1].Optional && questionsEager[2].Optional
      && questionsEager[1].ScoreCriteria is { Count: ProactiveDecisionQuestions.ValueLevels }
      && questionsEager[2].ChoiceCriteria?.ContainsKey("none") == true,
    "问题集注入发言倾向，价值四档、阻断项含 none 与标签");
var questionsWithImages = ProactiveDecisionQuestions.Build(ProactiveChatConfig.LivelinessNormal, withImages: true);
Check(questionsWithImages[0].Instructions.Contains("imageIndexes") && questionsWithImages[0].Instructions.Contains("结合图片内容")
      && questionsWithImages[0].NoulCriteria?.True.Contains("图片中可补充") == true
      && questionsWithImages[0].NoulCriteria?.False.Contains("图片只是表情包接龙") == true
      && !questionsEager[0].Instructions.Contains("imageIndexes"),
    "图片输入开启时问题集明确提示结合图片判断，关闭时文案保持原样");
var parsedDecision = new DecisionProviderResponse("jev-test", new Dictionary<string, DecisionAnswer>
{
    ["should_speak"] = new("noul", Noul: 0.72),
    ["value"] = new("score", Score: 9, Probabilities: new Dictionary<string, double> { ["3"] = 0.8 }),
    ["blocker"] = new("choice", Choice: "  private_dialogue  ", Probabilities: new Dictionary<string, double> { ["private_dialogue"] = 0.7 })
}, 120, 30, 450);
Check(ProactiveDecisionParser.TryParse(parsedDecision, out var parsedVerdict, out var parseDecisionError) && parsedVerdict is not null
      && parseDecisionError is null && parsedVerdict.SpeakProbability == 0.72 && parsedVerdict.ValueExpected == 3
      && parsedVerdict.Blocker == "private_dialogue" && parsedVerdict.ValueProbabilities is not null,
    "决策响应解析 should_speak / value 分档钳制 / blocker 去空白");
Check(ProactiveDecisionParser.ShouldSpeak(parsedVerdict!, 0.72) && !ProactiveDecisionParser.ShouldSpeak(parsedVerdict!, 0.73)
      && !ProactiveDecisionParser.ShouldSpeak(new ProactiveDecisionVerdict(double.NaN), 0.5),
    "闸门规则是 p >= threshold，非有限概率一律不发言");
Check(!ProactiveDecisionParser.TryParse(new DecisionProviderResponse("m",
        new Dictionary<string, DecisionAnswer> { ["value"] = new("score", Score: 3) }, 0, 0, 0), out _, out var missingError)
      && missingError is not null,
    "缺少 should_speak 的响应视为不可解析");
Check(!ProactiveDecisionParser.TryParse(new DecisionProviderResponse("m",
        new Dictionary<string, DecisionAnswer> { ["should_speak"] = new("noul", Noul: 1.2) }, 0, 0, 0), out _, out _)
      && !ProactiveDecisionParser.TryParse(new DecisionProviderResponse("m",
        new Dictionary<string, DecisionAnswer> { ["should_speak"] = new("noul", Noul: double.NaN) }, 0, 0, 0), out _, out _),
    "越界或非有限的概率视为不可解析");
Check(ProactiveDecisionQuestions.BlockerLabel("private_dialogue") == "群友正在一对一对话或争吵，外人插话尴尬"
      && ProactiveDecisionQuestions.BlockerLabel("none") == "未达发言阈值"
      && ProactiveDecisionQuestions.BlockerLabel(null) == "未达发言阈值",
    "阻断项标签用于决策留痕的原因文案");
var declineText = ProactiveDecisionQuestions.DescribeDecline(parsedVerdict!, 0.73);
Check(declineText.Contains("p=0.72 < 0.73"), "不发言原因带概率与阈值");

Check(ProactivePrompts.DecisionWriterSystemPrompt.Contains("不要重新判断") && ProactivePrompts.DecisionWriterSystemPrompt.Contains("留空")
      && !ProactivePrompts.DecisionWriterSystemPrompt.Contains("该留空 line（不插话）的情形"),
    "写话提示词只负责成句，不含原判定清单并保留留空安全阀");
var writerPrompt = ProactivePrompts.BuildWriterUserPrompt(promptWindow, Array.Empty<(string Role, string Content)>(), 0, null, fixedNow);
Check(writerPrompt.Contains("已经确认此刻适合接话") && writerPrompt.Contains("2026-10-23 12:15"),
    "写话用户提示词复用上下文格式但改为写话收尾");
var draft = JsonSerializer.Deserialize<ProactiveDraft>("""{"line":"","reason":"写不好","topic":"周末"}""",
    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
Check(draft.Line == "" && draft.Reason == "写不好" && draft.Topic == "周末",
    "写话 DTO 允许 line 为空且带原因（安全阀）");
Check(ProactiveOutcomes.IsKnown(ProactiveOutcomes.SkippedDecisionDeclined)
      && ProactiveOutcomes.IsKnown(ProactiveOutcomes.SkippedDecisionUnavailable)
      && ProactiveOutcomes.IsKnown(ProactiveOutcomes.FailedDecisionCall)
      && ProactiveOutcomes.IsKnown(ProactiveOutcomes.SkippedWriterDeclined)
      && ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedDecisionUnavailable)
      && !ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedDecisionDeclined)
      && !ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.FailedDecisionCall)
      && !ProactiveOutcomes.IsBeforeAi(ProactiveOutcomes.SkippedWriterDeclined),
    "新增四个结果码已登记，且只有未发起请求的不可用计入模型前门禁");

ok &= await AiConnectionChecks.RunAsync();
ok &= await RuntimeChecks.RunAsync();

if (logicOnly)
{
    Console.WriteLine("\n--logic-only：跳过依赖数据库的第 4~6 段。");
    Console.WriteLine(ok ? "\n全部通过" : "\n存在失败项");
    return ok ? 0 : 1;
}

Console.WriteLine("== 4. 生产库副本上的迁移幂等 ==");
var targetDb = Path.Combine(AppContext.BaseDirectory, "mutter-bot.db");
foreach (var suffix in new[] { "", "-wal", "-shm" })
{
    var src = targetDb + suffix;
    if (File.Exists(src)) File.Delete(src);
    if (File.Exists(sourceDb + suffix)) File.Copy(sourceDb + suffix, src, true);
}
Console.WriteLine($"源库：{sourceDb} → 副本 {targetDb}（生产库只读，不改）");

long MessagesBefore;
List<string> legacyNumericGroupIds;
var flagsBefore = new Dictionary<string, long>();
using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    // 归一化上线前按原文入库的历史行：迁移要把它们换成占位，且不动已经归一化好的行
    using (var fix = probe.CreateCommand())
    {
        fix.CommandText = """
            INSERT INTO ChatMessages ("MessageId","ChatType","GroupId","UserId","UserName","PlainText","RawSegmentsJson","HasImage","HasAtBot","IsBotMessage","IsProactive","PromptTokens","CompletionTokens","CreatedAt")
            VALUES
             ('fx-face-1',0,'TESTGROUP-FACE','u','某人','<faceType=6,faceId="0",ext="eyJ0ZXh0IjoiIn0=">','[]',1,0,0,0,0,0,'2026-10-01 00:00:00'),
             ('fx-face-2',0,'TESTGROUP-FACE','u','某人','<faceType=1,faceId="76",ext="eyJ0ZXh0Ijoi6LWeIn0=">','[]',0,0,0,0,0,0,'2026-10-01 00:00:01'),
             ('fx-face-3',0,'TESTGROUP-FACE','u','某人','[表情图]','[]',1,0,0,0,0,0,'2026-10-01 00:00:02');
            """;
        fix.ExecuteNonQuery();
    }
    MessagesBefore = Scalar(probe, "SELECT COUNT(*) FROM ChatMessages");
    // 迁移前先取一份「数字群号时代」的键快照：按形状（纯数字）识别，
    // 不把任何具体群号写进仓库，因此换一个库跑也成立。
    legacyNumericGroupIds = ReadNumericGroupIds(probe);
    flagsBefore = ReadFlags(probe);
}

using (var db = new AppDbContext())
{
    await db.Database.EnsureCreatedAsync();
    await db.EnsureSchemaUpgradedAsync();
}
// 第二次执行必须不抛（线上部署会重复跑到这段）
using (var db = new AppDbContext())
{
    await db.EnsureSchemaUpgradedAsync();
}

using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    Check(Scalar(probe, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ProactiveChatConfigs'") == 1,
        "ProactiveChatConfigs 建表成功");
    Check(Scalar(probe, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ProactiveChatLogs'") == 1,
        "ProactiveChatLogs 建表成功");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('GroupConfigs') WHERE name='AiProactiveEnabled'") == 1,
        "GroupConfigs.AiProactiveEnabled 列补齐");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') WHERE name='MemoryInjectionEnabled'") == 1,
        "ProactiveChatConfigs.MemoryInjectionEnabled 列补齐（全局记忆注入开关）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('GroupConfigs') WHERE name='MemoryInjectionEnabled'") == 1,
        "GroupConfigs.MemoryInjectionEnabled 列补齐（群级覆盖，可空 = 跟随全局）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatLogs') WHERE name='MemoryCount'") == 1
          && Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatLogs') WHERE name='MemoryPromptChars'") == 1,
        "留痕表补上记忆条数与字符数列");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') WHERE name='WebSearchEnabled'") == 1,
        "ProactiveChatConfigs.WebSearchEnabled 列补齐（择机联网核实开关）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') "
              + "WHERE name IN ('DecisionPath','DecisionThreshold','DecisionModelJson')") == 3,
        "ProactiveChatConfigs 补齐决策通路、阈值与连接 JSON 三列");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatLogs') "
              + "WHERE name IN ('DecisionSource','DecisionModel','DecisionProbability','DecisionThreshold',"
              + "'DecisionPromptTokens','DecisionCompletionTokens','DecisionJson')") == 7,
        "留痕表补齐决策来源、概率、阈值、用量与诊断 JSON 七列");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatLogs') "
              + "WHERE name IN ('SearchQuery','SearchUsed','SpeechPromptTokens','SpeechCompletionTokens')") == 4,
        "留痕表补上联网改写的检索词、触发位与用量四列");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_index_list('ProactiveChatLogs') "
              + "WHERE name IN ('IX_ProactiveChatLogs_EvaluatedAt','IX_ProactiveChatLogs_GroupId_EvaluatedAt','IX_ProactiveChatLogs_SentMessageId_GroupId')") == 3,
        "留痕表三个索引就位（时间线、群筛选、发送回执关联）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_index_list('OutgoingReplies') "
              + "WHERE name='IX_OutgoingReplies_PlatformMessageId_GroupId'") == 1,
        "发送回执按平台消息 ID 的索引就位");
    Check(Scalar(probe, "SELECT COUNT(*) FROM ChatMessages") == MessagesBefore, $"聊天历史未被迁移改动（{MessagesBefore} 条）");
    var legacyKept = ReadNumericGroupIds(probe);
    Check(legacyNumericGroupIds.All(legacyKept.Contains),
        $"数字群号时代的 {legacyNumericGroupIds.Count} 条配置未被迁移丢失");
    var flagsAfter = ReadFlags(probe);
    var preserved = flagsBefore.All(kv => flagsAfter.TryGetValue(kv.Key, out var v) && v == kv.Value);
    Check(preserved, $"迁移不改动任何群的参与位（原有 {flagsBefore.Count} 群）");
    var seededNow = flagsAfter.Where(kv => !flagsBefore.ContainsKey(kv.Key)).ToList();
    Check(seededNow.All(kv => kv.Value == 0),
        $"补齐出来的群一律默认不参与择机发言（新增 {seededNow.Count} 个：{string.Join(",", seededNow.Select(kv => kv.Key[..Math.Min(8, kv.Key.Length)] + "=" + kv.Value))}）");
}

Console.WriteLine("== 4b. 整数主键遗留修复（面板保存 500 的根因） ==");
using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    var ddl = ScalarText(probe, "SELECT sql FROM sqlite_master WHERE type='table' AND name='GroupConfigs'") ?? "";
    Check(ddl.Contains("\"GroupId\" TEXT NOT NULL"), "GroupConfigs 主键已重建为 TEXT（可存 openid 十六进制串）");
    var legacyText = ReadNumericGroupIds(probe);
    Check(legacyNumericGroupIds.All(legacyText.Contains)
          && ScalarText(probe, "SELECT typeof(GroupId) FROM GroupConfigs LIMIT 1") == "text",
        $"数字群号时代的历史配置原样保留（{legacyNumericGroupIds.Count} 条，键转为文本）");
    Check(ScalarText(probe, "SELECT type FROM pragma_table_info('PrivateChatConfigs') WHERE name='UserId'") == "TEXT",
        "PrivateChatConfigs.UserId 同样转为 TEXT 主键");
}

// 真正走一遍面板路径：给一个十六进制 openid 存群配置
using (var db = new AppDbContext())
{
    var repo = new Mutter.Infrastructure.Repositories.ConfigRepository(db);
    const string hexGroup = "AAAABBBBCCCCDDDDEEEEFFFF00001111";
    await repo.SaveGroupConfigAsync(new GroupConfig
    {
        GroupId = hexGroup, IsEnabled = true, TriggerMode = 2, AiProactiveEnabled = true,
        CustomSystemPrompt = "本群专属提示词"
    });
    var read = await repo.GetGroupConfigAsync(hexGroup);
    Check(read is { AiProactiveEnabled: true }, "openid 群配置写入→读回成功（原 500 场景已消除）");
    Check(read!.TriggerMode == 2 && read.CustomSystemPrompt == "本群专属提示词", "围观档与群专属提示词写读一致");

    // 已存在的群应被补上默认配置行，面板才有地方落开关
    var all = await repo.GetAllGroupConfigsAsync();
    var known = await repo.GetKnownGroupsAsync();
    Check(known.All(k => all.Any(g => g.GroupId == k.GroupId)),
        $"每个在册群都有配置行（{known.Count} 群），面板才有地方落开关");
    Check(all.Any(g => g.GroupId == hexGroup),
        "补齐不会挤掉已有的 openid 群配置");

    var clean = all.First(g => g.GroupId == hexGroup);
    clean.AiProactiveEnabled = false;
    clean.CustomSystemPrompt = null;
    await repo.SaveGroupConfigAsync(clean);
}
using (var db2 = new AppDbContext())
{
    await db2.EnsureSchemaUpgradedAsync();   // 再跑一次：修复与补齐都必须幂等
}
using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    var total = Scalar(probe, "SELECT COUNT(*) FROM GroupConfigs");
    var distinct = Scalar(probe, "SELECT COUNT(DISTINCT GroupId) FROM GroupConfigs");
    Check(total == distinct && distinct >= 4,
        $"重复执行幂等：键无重复，历史配置与在册群都在（{total}/{distinct}）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%__textkey'") == 0, "重建用的临时表已清掉");
}

using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    var gone = Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('GroupConfigs') "
        + "WHERE name IN ('Keywords','ProactiveKeywords','ProactiveEnabled')");
    Check(gone == 0, $"关键词三列已从 GroupConfigs 删除（残留 {gone}）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') "
        + "WHERE name='PersistObservedMessages'") == 0, "全局落库开关列已删除（改由每群触发方式决定）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') "
        + "WHERE name='MinConfidence'") == 0, "置信度阈值列已从库中删除");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') "
        + "WHERE name='Liveliness'") == 1, "发言倾向列已补上");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatConfigs') "
        + "WHERE name IN ('MaxAttachedImages','HistoryMaxMessages','EvalMaxTokens')") == 3,
        "择机自己的附图/背景/输出三列已补上（老库补成与原来等价的默认值）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('AiConfigs') "
        + "WHERE name='MaxAttachedImages'") == 1, "AiConfigs.附图张数列已补上（@ 回复不再固定只带一张）");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatLogs') "
        + "WHERE name='Confidence'") == 0, "留痕表的置信度列已删除");
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ProactiveChatLogs') "
        + "WHERE name='ImageCount'") == 1, "留痕表补上附图数列");
    Check(ScalarText(probe, "SELECT PlainText FROM ChatMessages WHERE MessageId='fx-face-1'") == "[表情图]",
        "存量群表情包原文回填为 [表情图]");
    Check(ScalarText(probe, "SELECT PlainText FROM ChatMessages WHERE MessageId='fx-face-2'") == "[表情:赞]",
        "存量系统表情回填出了名字");
    Check(ScalarText(probe, "SELECT PlainText FROM ChatMessages WHERE MessageId='fx-face-3'") == "[表情图]",
        "回填幂等：已归一化的行不被二次改写");
}

Console.WriteLine("== 5. DI 装配与默认关闭时的空转 ==");
var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
services.AddCoreServices();
services.AddInfrastructureServices();
services.AddSingleton<INotificationService, NoopNotification>();
await using var sp = services.BuildServiceProvider();

using (var scope = sp.CreateScope())
{
    var pdb0 = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
    // 真实库里用户可能已经保存过配置（面板开启择机），先把这张表清空再验默认态
    await pdb0.Database.ExecuteSqlRawAsync("DELETE FROM ProactiveChatConfigs");
    var initial = await repo.GetProactiveConfigAsync();
    Check(!initial.Enabled, "库中无配置行时默认关闭");
    Check(initial.MemoryInjectionEnabled, "库中无配置行时记忆注入默认也是开（与上线时的行为一致）");

    await repo.SaveProactiveConfigAsync(new ProactiveChatConfig
    {
        Enabled = true, WindowSeconds = 3, ActivePerGroupPerMinute = 500, AllowActiveChannel = false,
        MaxAttachedImages = 7, HistoryMaxMessages = 15, EvalMaxTokens = 1024,
        MemoryInjectionEnabled = false, WebSearchEnabled = true
    });
    var saved = await repo.GetProactiveConfigAsync();
    Check(saved.WindowSeconds == 15 && saved.ActivePerGroupPerMinute == 20, "保存时同样钳制到合法区间");
    Check(!saved.AllowActiveChannel, "只允许被动槽的开关能存住（过期即沉默）");
    Check(!saved.MemoryInjectionEnabled, "全局记忆注入开关能关掉并读回（逐列映射没漏字段）");
    Check(saved.WebSearchEnabled, "择机联网开关写读一致（逐列映射没漏字段）");
    // 逐列手工映射最容易漏字段：写进去读不回来，面板就会"保存了但没生效"
    Check(saved.MaxAttachedImages == 7 && saved.HistoryMaxMessages == 15 && saved.EvalMaxTokens == 1024,
        $"择机自己的三个规模参数写读一致（附图 {saved.MaxAttachedImages} / 背景 {saved.HistoryMaxMessages} / 输出 {saved.EvalMaxTokens}）");

    var groups = await repo.GetAllGroupConfigsAsync();
    var flagsNow = ReadFlagsOn(targetDb);
    Check(groups.Count == flagsNow.Count && groups.All(g => flagsNow[g.GroupId] == (g.AiProactiveEnabled ? 1 : 0)),
        "EF 读回的参与位与库内实际值逐群一致");

    var oneGroup = groups.First();
    oneGroup.AiProactiveEnabled = true;
    await repo.SaveGroupConfigAsync(oneGroup);
    var back = await repo.GetGroupConfigAsync(oneGroup.GroupId);
    Check(back!.AiProactiveEnabled, "群级参与位写读一致");
    oneGroup.AiProactiveEnabled = false;
    await repo.SaveGroupConfigAsync(oneGroup);

    // 群级记忆注入是三态：false=本群单独停用、null=跟随全局。存成 false 和存成 null 必须能区分，
    // 否则"跟随全局"这条语义会在往返里丢掉，全局一开就把单独停用的群也带上。
    oneGroup.MemoryInjectionEnabled = false;
    await repo.SaveGroupConfigAsync(oneGroup);
    Check((await repo.GetGroupConfigAsync(oneGroup.GroupId))?.MemoryInjectionEnabled == false,
        "群级记忆注入能单独关掉并读回");
    oneGroup.MemoryInjectionEnabled = null;
    await repo.SaveGroupConfigAsync(oneGroup);
    Check((await repo.GetGroupConfigAsync(oneGroup.GroupId))?.MemoryInjectionEnabled is null,
        "群级覆盖设回 null 表示跟随全局（不会被存成 false）");

    // 熔断复位：留痕表与配置回到关闭态
    await repo.SaveProactiveConfigAsync(new ProactiveChatConfig { Enabled = false });

    // @ 回复的附图张数也要能穿过逐列手工映射（写进去读不回来，面板就会"保存了但没生效"）
    await repo.SaveAiConfigAsync(new AiConfig { MaxAttachedImages = 6 });
    var aiBack = await repo.GetAiConfigAsync();
    Check(aiBack is { MaxAttachedImages: 6 }, $"@ 回复附图张数写读一致（{aiBack?.MaxAttachedImages}）");
    await repo.SaveAiConfigAsync(new AiConfig { MaxAttachedImages = 0 });
    Check((await repo.GetAiConfigAsync()) is { MaxAttachedImages: 0 },
        "@ 回复附图张数填 0 也存得住（不被默认值顶掉）");
}

Check(sp.GetService<MessageEventHandler>() is not null, "MessageEventHandler 依赖图完整（含观察窗口与 seq 共享）");
Check(sp.GetService<ProactiveSpeaker>() is not null, "ProactiveSpeaker 依赖图完整");
// AddHostedService 只登记 IHostedService 映射，按具体类型解析不到，须从集合里取
var hosted = sp.GetRequiredService<IEnumerable<IHostedService>>().OfType<ProactiveChatHostedService>().Single();
Check(true, "ProactiveChatHostedService 已随宿主注册且依赖图完整");

long LogsBefore;
using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    LogsBefore = Scalar(probe, "SELECT COUNT(*) FROM ProactiveChatLogs");
}
using (var cts = new CancellationTokenSource())
{
    await hosted.StartAsync(cts.Token);
    await Task.Delay(1200);   // 首个 tick 在 StartAsync 内同步跑完，这里再等一拍确认循环不写库
    await hosted.StopAsync(cts.Token);
}
using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    Check(Scalar(probe, "SELECT COUNT(*) FROM ProactiveChatLogs") == LogsBefore,
        "总开关关闭时评估循环不产生任何留痕（即不调 AI、不发言）");
}

Console.WriteLine("== 5b. 来源筛选与投递诊断 ==");
using (var scope = sp.CreateScope())
{
    var mdb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var msgRepo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
    // 用独立群名，避免和该群真实历史混在一起计数
    var g1 = "TESTGROUP-PROACTIVE";

    await msgRepo.SaveMessagesAsync(new[]
    {
        new Mutter.Core.Models.ChatMessage { MessageId = "t-at", ChatType = 0, GroupId = g1, UserId = "u", UserName = "泷奈", PlainText = "@bot 在吗", HasAtBot = true },
        new Mutter.Core.Models.ChatMessage { MessageId = "t-obs", ChatType = 0, GroupId = g1, UserId = "u", UserName = "千束", PlainText = "今晚吃拉面" },
        new Mutter.Core.Models.ChatMessage { MessageId = "t-reply", ChatType = 0, GroupId = g1, UserId = "bot", UserName = "Bot", PlainText = "在的", IsBotMessage = true, AiModelUsed = "test" },
        new Mutter.Core.Models.ChatMessage { MessageId = "t-pro", ChatType = 0, GroupId = g1, UserId = "bot", UserName = "Bot", PlainText = "拉面配煎蛋", IsBotMessage = true, IsProactive = true, AiModelUsed = "test" },
    });

    foreach (var (source, expect) in new[] { ("at", 1L), ("observe", 1L), ("bot", 1L), ("proactive", 1L) })
    {
        var (_, count) = await msgRepo.GetPagedMessagesAsync(g1, 1, 50, source);
        Check(count == expect, $"来源筛选 {source} 命中 {count} 条（期望 {expect}）");
    }
    var (allItems, allCount) = await msgRepo.GetPagedMessagesAsync(g1, 1, 50);
    Check(allCount == 4 && allItems.Any(x => x.IsProactive), $"不带筛选时四类消息齐备（{allCount} 条）");

    // @ 事件后到时只补标记，不重复入库：面板的 at/围观 归属要能更正过来
    Check(await msgRepo.MarkAtBotAsync("t-obs") == 1, "全量先入库的普通消息可被补记为“被 @ 的是 bot”");
    Check((await msgRepo.GetPagedMessagesAsync(g1, 1, 50, "at")).Item2 == 2L
        && (await msgRepo.GetPagedMessagesAsync(g1, 1, 50, "observe")).Item2 == 0L,
        "补记后面板来源归属自动更正，且不多出重复行");
    Check(await msgRepo.MarkAtBotAsync("t-不存在") == 0, "没落库的消息补记返回 0 行而不是抛异常");

    mdb.ChatMessages.RemoveRange(mdb.ChatMessages.Where(m => m.MessageId.StartsWith("t-")));
    await mdb.SaveChangesAsync();
}

using (var probe = new SqliteConnection($"Data Source={targetDb}"))
{
    probe.Open();
    Check(Scalar(probe, "SELECT COUNT(*) FROM pragma_table_info('ChatMessages') WHERE name='IsProactive'") == 1,
        "ChatMessages.IsProactive 列已补");
}

Console.WriteLine("== 5c. 私聊上下文（两侧都要、按人隔离、断档丢弃） ==");
using (var scope = sp.CreateScope())
{
    var pdb2 = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var msgRepo2 = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
    var ctxBuilder = scope.ServiceProvider.GetRequiredService<IContextBuilder>();
    var pn = DateTime.UtcNow;
    var older = pn.AddDays(-9);

    Mutter.Core.Models.ChatMessage Row(string id, string user, bool isBot, string text, DateTime at, string? peer = null)
        => new()
        {
            MessageId = id, ChatType = 1, GroupId = null,
            UserId = isBot ? "BOTID" : user, UserName = isBot ? "Bot" : "阿明",
            PlainText = text, IsBotMessage = isBot, PeerUserId = peer,
            AiModelUsed = isBot ? "test" : null, CreatedAt = at
        };

    await msgRepo2.SaveMessagesAsync(new[]
    {
        Row("p-a1", "PA", false, "那个网站你打开了吗", older),
        Row("p-a2", "PA", false, "咕咕嘎嘎", pn.AddMinutes(-6)),
        Row("p-a3", "PA", true, "催啥催嘛，我这转半天打不开", pn.AddMinutes(-5), peer: "PA"),
        Row("p-a4", "PA", false, "行吧", pn.AddMinutes(-2)),
        Row("p-b1", "PB", false, "别问，问就是不告诉你", pn.AddMinutes(-4)),
        Row("p-b2", "PB", true, "小气鬼", pn.AddMinutes(-3), peer: "PB"),
        Row("p-a5", "PA", true, "（游戏系统回复，非 AI）签到成功", pn.AddMinutes(-1), peer: "PA")
    });
    await pdb2.ChatMessages.Where(m => m.MessageId == "p-a5")
        .ExecuteUpdateAsync(m => m.SetProperty(x => x.AiModelUsed, (string?)null));

    var both = await msgRepo2.GetPrivateHistoryAsync("PA", 20);
    Check(both.Any(m => m.IsBotMessage) && both.Any(m => !m.IsBotMessage),
        "私聊历史把 bot 那一侧也带回来（只取用户发言会让 AI 自己编上一轮答过什么）");
    Check(both.All(m => m.MessageId.StartsWith("p-a")),
        $"只含本段对话，另一个私聊对象的消息不串味（取到 {both.Count} 条）");

    var fresh = await msgRepo2.GetPrivateHistoryAsync("PA", 20, pn.AddHours(-2));
    Check(fresh.All(m => m.CreatedAt > pn.AddHours(-2)) && fresh.Count < both.Count,
        $"时间边界生效：断档 9 天的旧话题被丢掉（{both.Count} → {fresh.Count} 条）");

    var convo = (await ctxBuilder.BuildPrivateContextAsync("PA", "行吧", "阿明")).Messages;
    Check(convo.Count(m => m.Role == "assistant") >= 1, "拼出的私聊对话里有 assistant 轮次");
    Check(convo.Count(m => m.Role == "user" && m.Content.Contains("行吧")) == 1,
        "本条消息不会既在历史里又被追加一遍（重复追问的错觉源头）");
    Check(convo.All(m => !m.Content.Contains("签到成功")),
        "游戏系统回复仍不进上下文，免得 AI 学走系统播报的口吻");

    await pdb2.ChatMessages.Where(m => m.MessageId.StartsWith("p-")).ExecuteDeleteAsync();
}

Console.WriteLine("== 5d. 上下文条数保证与 token 输入预算 ==");
// 阶梯本身是纯函数，先验它
Check(ContextBuilder.CandidateFetchLadder(20, 40).First() == 40,
    $"面板填 20 条时首次取 40 条候选（够过滤掉的纯图片/系统回复腾地方）");
Check(ContextBuilder.CandidateFetchLadder(20, 40).SequenceEqual(new[] { 40, 80, 160, 200 }),
    "候选不够就翻倍，直到 200 上限为止");
Check(ContextBuilder.CandidateFetchLadder(100, 40).First() == 100,
    "面板填 100 条时首次取 100 条候选（不小于用户要的条数）");
Check(ContextBuilder.CandidateFetchLadder(1000, 40).Last() == 200,
    "面板填 1000 条时候选被 200 上限封住（不会无界查库）");
Check(ContextBuilder.CandidateFetchLadder(20, 40).Distinct().Count()
        == ContextBuilder.CandidateFetchLadder(20, 40).Count,
    "阶梯是有界的：封顶后不会无限产出同一个值（否则调用方每轮都会白查一次库）");
Check(ContextBuilder.InputTokenBudget(2048) == 24576 && ContextBuilder.InputTokenBudget(512) == 24576,
    "输入预算独立于输出上限");
Check(ContextBuilder.InputTokenBudget(0) == 24576,
    "输出上限为零不会清空输入预算");

using (var scope = sp.CreateScope())
{
    var pdb3 = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var msgRepo3 = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
    var repo3 = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
    var ctx3 = scope.ServiceProvider.GetRequiredService<IContextBuilder>();
    const string g3 = "CTXG";

    var t = DateTime.UtcNow.AddMinutes(-10);
    var rows = new List<Mutter.Core.Models.ChatMessage>();
    // 真实对话 20 条，间隔着 60 条「非 AI 生成的 bot 回复」——后者会被建对话时丢掉
    for (var i = 0; i < 80; i++)
    {
        var isDistractor = i % 4 != 0;
        rows.Add(new Mutter.Core.Models.ChatMessage
        {
            MessageId = $"c-{i:D3}", ChatType = 0, GroupId = g3,
            UserId = isDistractor ? "bot" : "u1",
            UserName = isDistractor ? "Bot" : "阿明",
            PlainText = isDistractor ? "（系统播报，非 AI）签到成功" : $"第 {i} 句话说点什么",
            IsBotMessage = isDistractor,
            AiModelUsed = null,   // 非 AI 生成 -> 建对话时被丢掉，正是要制造的干扰行
            CreatedAt = t.AddSeconds(i)
        });
    }
    await msgRepo3.SaveMessagesAsync(rows);

    await repo3.SaveAiConfigAsync(new AiConfig { MaxContextMessages = 20, MaxTokens = 2048 });
    var built = await ctx3.BuildGroupContextAsync(g3, "现在这句", "阿明");

    var historyPart = built.Messages.Where(m => !m.Content.Contains("现在这句")).ToList();
    Check(historyPart.Count == 20,
        $"面板填 20 条就真给 20 条（实际 {historyPart.Count}）——此前直接按 20 条取候选，"
        + "被过滤掉的行会让实际条数缩水");
    Check(historyPart.All(m => !m.Content.Contains("系统播报")),
        "被过滤掉的非 AI 系统回复确实没有混进来");
    Check(built.Messages[^1].Content == "[阿明]: 现在这句", "当前这条消息排在对话最后");
    Check(built.EstimatedTokens <= ContextBuilder.InputTokenBudget(2048),
        $"估算 token 不超输入预算（{built.EstimatedTokens} ≤ {ContextBuilder.InputTokenBudget(2048)}）");

    // 条数够但内容很长时：预算必须真正生效，不能被"至少保留 8 条"盖过
    await pdb3.ChatMessages.Where(m => m.MessageId.StartsWith("c-")).ExecuteDeleteAsync();
    var longRows = Enumerable.Range(0, 20).Select(i => new Mutter.Core.Models.ChatMessage
    {
        MessageId = $"c-long-{i:D3}", ChatType = 0, GroupId = g3,
        UserId = "u1", UserName = "阿明",
        PlainText = new string('长', 2000),   // 400 字 ≈ 200 token，20 条 ≈ 4000 token
        CreatedAt = t.AddSeconds(i)
    }).ToList();
    await msgRepo3.SaveMessagesAsync(longRows);
    var longBuilt = await ctx3.BuildGroupContextAsync(g3, "结尾一句", "阿明");
    Check(longBuilt.EstimatedTokens <= ContextBuilder.InputTokenBudget(2048),
        $"内容超长时被砍进预算（{longBuilt.EstimatedTokens} ≤ {ContextBuilder.InputTokenBudget(2048)}）");
    Check(longBuilt.Messages.Count < 20,
        $"确实发生了裁剪（{longBuilt.Messages.Count} 条 < 20 条面板设定值）");
    Check(longBuilt.Messages[^1].Content == "[阿明]: 结尾一句",
        "裁剪从最旧的一条开始，本轮消息始终保留");

    await pdb3.ChatMessages.Where(m => m.MessageId.StartsWith("c-")).ExecuteDeleteAsync();
}

Console.WriteLine("== 6. 面板接口契约（含 EF 查询翻译） ==");
// 与 ASP.NET Core 默认一致的 camelCase + 不转义中文
var wire = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};
using (var scope = sp.CreateScope())
{
    var pdb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
    var gateway = new NoopGateway();
    var memoryRepo = sp.GetRequiredService<IGroupMemoryRepository>();
    var controller = new ProactiveController(pdb, repo, sp.GetRequiredService<IActiveMessageService>(), observe, gateway, memoryRepo);

    // Ok(...) 走 Result 而非 Value，两个口都得兜一下
    static object Payload<T>(ActionResult<T> r) => r.Value ?? ((OkObjectResult)r.Result!).Value!;
    // 群记忆三个口返回的是裸 IActionResult，没有泛型 Result 可兜
    static object OkPayload(IActionResult r) => ((OkObjectResult)r).Value!;

    async Task<ActionResult<ProactiveController.ProactiveConfigDto>> SaveGlobalAsync(ProactiveController.ProactiveConfigDto dto)
    {
        dto.UpdatedAt = ((ProactiveController.ProactiveConfigDto)Payload(await controller.GetConfig(default))).UpdatedAt;
        return await controller.UpdateConfig(dto, default);
    }

    await pdb.Database.ExecuteSqlRawAsync("DELETE FROM ProactiveChatLogs");

    var put = await SaveGlobalAsync(new ProactiveController.ProactiveConfigDto
    {
        Enabled = true, WindowSeconds = 1, ActivePerGroupPerMinute = 888, QuietStartHour = 99, QuietEndHour = -1
    });
    var putConfig = JsonSerializer.SerializeToElement(Payload(put), wire).GetProperty("config");
    Check(putConfig.GetProperty("windowSeconds").GetInt32() == 15
        && putConfig.GetProperty("activePerGroupPerMinute").GetInt32() == 20,
        "面板提交的越界值被服务端钳制后才落库");
    Check(putConfig.GetProperty("quietStartHour").GetInt32() == 23
        && putConfig.GetProperty("quietEndHour").GetInt32() == 0, "静默小时分别限制在 23 和 0 的边界");
    Check(!putConfig.GetRawText().Contains("onfidence"), "面板契约里已经没有置信度这个旋钮");
    var got = await controller.GetConfig(default);
    var gotConfig = JsonSerializer.SerializeToElement(Payload(got), wire);
    Check(gotConfig.GetProperty("enabled").GetBoolean() && gotConfig.GetProperty("ceilingGroupPerDay").GetInt32() == 1000,
        "GET config 回读生效值并附带官方上限供表单约束");
    Check(gotConfig.GetProperty("maxAttachedImages").GetInt32() == 3
        && gotConfig.GetProperty("historyMaxMessages").GetInt32() == 8
        && gotConfig.GetProperty("evalMaxTokens").GetInt32() == ProactiveChatConfig.DefaultEvalMaxTokens,
        "附图/背景/输出三个新旋钮出现在面板契约里，且是择机自己的默认值");
    Check(gotConfig.GetProperty("ceilingAttachedImages").GetInt32() == 10,
        "附图张数上限随契约下发，面板据此限制输入框");
    Check(!gotConfig.TryGetProperty("maxContextMessages", out _) && !gotConfig.TryGetProperty("maxTokens", out _),
        "择机配置契约里不再出现 AI 面板那两个字段（解耦后两者各管各的）");

    // 面板改成 0 张图必须能存住，否则「不看图」这个选择会被默认值悄悄顶掉
    await SaveGlobalAsync(new ProactiveController.ProactiveConfigDto
    {
        Enabled = true, MaxAttachedImages = 0, HistoryMaxMessages = 0
    });
    var zero = JsonSerializer.Serialize(Payload(await controller.GetConfig(default)), wire);
    Check(zero.Contains("\"maxAttachedImages\":0") && zero.Contains("\"historyMaxMessages\":0"),
        "附图 0 与背景 0 都存得住（0 是合法选择，不能被当成未填而回退默认值）");

    // 全局记忆注入开关必须穿过面板契约：前端关得掉，回读也拿得到生效值
    var memOffJson = JsonSerializer.Serialize(Payload(await SaveGlobalAsync(
        new ProactiveController.ProactiveConfigDto { Enabled = true, MemoryInjectionEnabled = false })), wire);
    Check(memOffJson.Contains("\"memoryInjectionEnabled\":false"), "全局记忆注入开关能关掉并经面板回读");
    var memOnJson = JsonSerializer.Serialize(Payload(await SaveGlobalAsync(
        new ProactiveController.ProactiveConfigDto { Enabled = true })), wire);
    Check(memOnJson.Contains("\"memoryInjectionEnabled\":true"), "不传该字段时沿用默认开（老前端不会把记忆关掉）");

    // 择机联网开关必须穿过面板契约：打开能存住，老前端不传时保持默认关（不会静默开始花钱）
    var searchOnJson = JsonSerializer.Serialize(Payload(await SaveGlobalAsync(
        new ProactiveController.ProactiveConfigDto { Enabled = true, WebSearchEnabled = true })), wire);
    Check(searchOnJson.Contains("\"webSearchEnabled\":true"), "择机联网开关能经面板存住并回读");
    var searchOffJson = JsonSerializer.Serialize(Payload(await SaveGlobalAsync(
        new ProactiveController.ProactiveConfigDto { Enabled = true })), wire);
    Check(searchOffJson.Contains("\"webSearchEnabled\":false"), "不传该字段时沿用默认关（老前端不会静默打开联网）");

    // 群记忆面板契约：空壳、trim 落库、版本自增、截断、跨群隔离、清空
    await pdb.Database.ExecuteSqlRawAsync("DELETE FROM GroupMemories");
    const string memA = "TESTGROUP-MEMORY-A";
    const string memB = "TESTGROUP-MEMORY-B";

    var memMissing = JsonSerializer.Serialize(OkPayload(await controller.GetGroupMemory(memA, default)), wire);
    Check(memMissing.Contains("\"summary\":\"\"") && memMissing.Contains("\"version\":0"),
        "GET 没存过摘要的群回空壳而不是 404（面板打开编辑框不会整个失败）");

    var memSaved = JsonSerializer.Serialize(OkPayload(await controller.PutGroupMemory(memA,
        new ProactiveController.GroupMemoryDto { Summary = "  本群背景  " }, default)), wire);
    Check(memSaved.Contains("\"summary\":\"本群背景\"") && memSaved.Contains("\"version\":1"),
        "PUT 回读 trim 后的摘要，首次版本号为 1");
    Check((await memoryRepo.GetAsync(memA))?.Summary == "本群背景", "摘要确实落库，不是只在响应里回显");

    var memIsolated = JsonSerializer.Serialize(OkPayload(await controller.GetGroupMemory(memB, default)), wire);
    Check(memIsolated.Contains("\"summary\":\"\""), "换一个群 ID 读不到别群的摘要（接口层不跨群泄露）");

    var memLong = JsonSerializer.Serialize(OkPayload(await controller.PutGroupMemory(memA,
        new ProactiveController.GroupMemoryDto { Summary = new string('长', 5000) }, default)), wire);
    Check(memLong.Contains("\"version\":2") && (await memoryRepo.GetAsync(memA))?.Summary.Length == 4000,
        "覆盖保存版本号自增，超长摘要按 4000 字截断后真的写进库");

    var memBlank = JsonSerializer.Serialize(OkPayload(await controller.PutGroupMemory(memA,
        new ProactiveController.GroupMemoryDto { Summary = "   " }, default)), wire);
    Check(memBlank.Contains("\"summary\":\"\"") && memBlank.Contains("\"version\":0")
          && await memoryRepo.GetAsync(memA) is null,
        "PUT 空白摘要等于清空，不留一行像模像样的空记忆");

    await controller.PutGroupMemory(memB, new ProactiveController.GroupMemoryDto { Summary = "别群背景" }, default);
    var memCleared = JsonSerializer.Serialize(OkPayload(await controller.DeleteGroupMemory(memB, default)), wire);
    Check(memCleared.Contains("群记忆已清空") && await memoryRepo.GetAsync(memB) is null, "DELETE 清空指定群的摘要");
    Check(await controller.GetGroupMemory("   ", default) is BadRequestObjectResult,
        "空白群 ID 返回 400，而不是写出一行无主摘要");
    Check(await controller.PutGroupMemory(memB, new ProactiveController.GroupMemoryDto { Summary = null }, default)
          is OkObjectResult,
        "PUT 缺 summary 字段走清空路径而不是 500");

    var logBase = DateTime.UtcNow;
    pdb.ProactiveChatLogs.AddRange(
        new ProactiveChatLogEntity
        {
            GroupId = "G1", EvaluatedAt = logBase, Outcome = ProactiveOutcomes.SentPassive,
            MessageCount = 4, ImageCount = 2, MemoryCount = 1, MemoryPromptChars = 137,
            Line = "今晚吃拉面", SearchQuery = "今晚吃拉面 热量", SearchUsed = true,
            SpeechPromptTokens = 120, SpeechCompletionTokens = 8
        },
        new ProactiveChatLogEntity
        {
            GroupId = "G1", EvaluatedAt = logBase.AddSeconds(-1),
            Outcome = ProactiveOutcomes.SkippedAiDeclined, MessageCount = 3
        },
        new ProactiveChatLogEntity
        {
            GroupId = "G1", EvaluatedAt = logBase.AddSeconds(1),
            Outcome = ProactiveOutcomes.SkippedAfterSearch, MessageCount = 2,
            SearchQuery = "杭州 周末 天气", SearchUsed = true, SpeechPromptTokens = 140
        });
    await pdb.SaveChangesAsync();

    var all = await controller.GetLogs(null, null, 1, 10, default);
    var sent = await controller.GetLogs(null, ProactiveOutcomes.SentPassive, 1, 10, default);
    var allJson = JsonSerializer.Serialize(Payload(all), wire);
    var sentJson = JsonSerializer.Serialize(Payload(sent), wire);
    Check(allJson.Contains("\"totalCount\":3") && sentJson.Contains("\"totalCount\":1"),
        "留痕分页与按结论过滤（EF 查询可翻译）");
    Check(sentJson.Contains("今晚吃拉面"), "已插话记录带出原话");
    Check(allJson.Contains("\"imageCount\":2") && allJson.Contains("\"imageCount\":0"),
        "留痕把这次到底看了几张图带给面板");
    Check(allJson.Contains("\"memoryCount\":1") && allJson.Contains("\"memoryPromptChars\":137"),
        "留痕把这次判定有没有用群记忆、用了多少字带给面板");
    Check(allJson.Contains("\"memoryCount\":0"),
        "没带记忆的那次如实记 0，不会跟着上一条串味");
    Check(allJson.Contains("\"searchQuery\":\"今晚吃拉面 热量\"") && allJson.Contains("\"searchUsed\":true")
          && allJson.Contains("\"speechPromptTokens\":120") && allJson.Contains("\"speechCompletionTokens\":8"),
        "留痕把检索词、是否联网改写、改写用量带给面板");
    using (var logDoc = JsonDocument.Parse(allJson))
    {
        var skippedAfterSearch = logDoc.RootElement.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("outcome").GetString() == ProactiveOutcomes.SkippedAfterSearch);
        Check(!skippedAfterSearch.GetProperty("shouldSpeak").GetBoolean(),
            "联网后放弃的记录不算“本来要说话”（ShouldSpeak 只看最终有没有发出去）");
    }

    var routeGroup = (await repo.GetAllGroupConfigsAsync()).First();
    routeGroup.IsEnabled = true;
    routeGroup.TriggerMode = 0;                       // 只回被 @ 的：更能验证 @ 判定
    routeGroup.BotMentionOpenId = "11112222333344445555666677778888";
    await repo.SaveGroupConfigAsync(routeGroup);
    var router = sp.GetRequiredService<Mutter.Core.Services.MessageRouter>();
    var hitRoute = await router.RouteGroupAsync(routeGroup.GroupId, false,
        "<@11112222333344445555666677778888> 中午吃什么");
    Check(hitRoute.ShouldProcess && hitRoute.BotMentionCode == routeGroup.BotMentionOpenId && !hitRoute.ShouldObserve,
        "只回 @ 的群里，全量事件靠识别码判定为 @：走回复、不进观察窗口");
    var missRoute = await router.RouteGroupAsync(routeGroup.GroupId, false, "<@99998888777766665555444433332222> 庸医");
    Check(!missRoute.ShouldProcess && missRoute.BotMentionCode is null,
        "@ 群友的消息不会被错认成 @ 机器人");
    routeGroup.BotMentionOpenId = null;
    await repo.SaveGroupConfigAsync(routeGroup);
    var noneRoute = await router.RouteGroupAsync(routeGroup.GroupId, false,
        "<@11112222333344445555666677778888> 中午吃什么");
    Check(!noneRoute.ShouldProcess, "没配识别码时保持现状，不瞎猜");

    var configs = await repo.GetAllGroupConfigsAsync();
    var oneGroup = configs.First(g => !g.AiProactiveEnabled);
    oneGroup.AiProactiveEnabled = true;
    await repo.SaveGroupConfigAsync(oneGroup);

    var st = await controller.GetStatus(default);
    var stJson = JsonSerializer.Serialize(Payload(st), wire);
    var expectedParticipating = (await repo.GetAllGroupConfigsAsync()).Count(g => g.AiProactiveEnabled && g.IsEnabled);
    Check(stJson.Contains($"\"participatingGroups\":{expectedParticipating}"),
        $"状态里的参与群数与群配置一致（{expectedParticipating}）");
    Check(stJson.Contains("\"todaySent\":1") && stJson.Contains("\"todayEvaluations\":3")
          && stJson.Contains("\"todayDecisions\":3"),
        "今日按结论统计取的是北京日界内的留痕，决策数不含门禁跳过");
    Check(stJson.Contains("\"webSearchEnabled\":") && stJson.Contains("\"aiWebSearchEnabled\":"),
        "状态回读择机联网开关与 AI 侧联网状态（面板据此提示配置不完整）");
    Check(stJson.Contains("\"todayMemoryInjections\":1"),
        "状态里给出今日带记忆的判定次数（否则记忆有没有在工作只能翻代码）");
    Check(stJson.Contains("\"memoryInjectionEnabled\":true"), "状态一并回读全局记忆注入开关");
    Check(stJson.Contains("\"quotas\":[") && stJson.Contains("\"minuteQuota\":") && stJson.Contains("\"usedToday\":"),
        "每群主动消息余量随状态返回（数值取自当前配置，不断死具体数字）");
    Check(stJson.Contains("\"pendingWindows\":[]"), "窗口取空后状态不再报待评估");
    Check(stJson.Contains("只收到 @ 事件") && stJson.Contains("GROUP_MESSAGE_CREATE"),
        "平台没下发全量事件时，状态直接给出排查方向而不是让人猜");

    var eager = await SaveGlobalAsync(new ProactiveController.ProactiveConfigDto
    {
        Enabled = true, Liveliness = 2, QuietStartHour = 1, QuietEndHour = 7
    });
    var eagerJson = JsonSerializer.Serialize(Payload(eager), wire);
    Check(eagerJson.Contains("\"liveliness\":2"), "发言倾向能从面板存住并回读生效值");

    oneGroup.AiProactiveEnabled = false;
    await repo.SaveGroupConfigAsync(oneGroup);
    await repo.SaveProactiveConfigAsync(new ProactiveChatConfig { Enabled = false });
    pdb.ProactiveChatLogs.RemoveRange(await pdb.ProactiveChatLogs.ToListAsync());
    await pdb.SaveChangesAsync();
}

// 副本里可能存着线上群聊原文，跑完必须删干净。SQLite 的连接池会一直握着文件句柄，
// Windows 上不先清池就删不掉（Linux 允许 unlink 已打开的文件，所以 CI 不会暴露这个问题，
// 只有本地全量跑会以一句"文件被另一进程占用"的异常收尾，把前面的全绿结论盖掉）。
SqliteConnection.ClearAllPools();
foreach (var suffix in new[] { "", "-wal", "-shm" })
{
    var f = Path.Combine(AppContext.BaseDirectory, "mutter-bot.db" + suffix);
    if (File.Exists(f)) File.Delete(f);
}

Console.WriteLine(ok ? "\n全部通过" : "\n存在失败项");
return ok ? 0 : 1;

static Dictionary<string, long> ReadFlags(SqliteConnection conn)
{
    var map = new Dictionary<string, long>();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT GroupId, AiProactiveEnabled FROM GroupConfigs";
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) map[reader.GetString(0)] = reader.GetInt64(1);
    return map;
}

static Dictionary<string, long> ReadFlagsOn(string db)
{
    using var conn = new SqliteConnection($"Data Source={db}");
    conn.Open();
    return ReadFlags(conn);
}

// 「数字群号时代」的键：早期用 QQ 群号做键，迁移后是 TEXT。
// 只按形状（非空且全为数字）识别，不引用任何具体群号，
// 这样既覆盖了历史键，也不会把线上群号带进仓库。
static List<string> ReadNumericGroupIds(SqliteConnection conn)
{
    var ids = new List<string>();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT GroupId FROM GroupConfigs WHERE GroupId <> '' AND GroupId NOT GLOB '*[^0-9]*'";
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) ids.Add(reader.GetString(0));
    return ids;
}

static string? ScalarText(SqliteConnection conn, string sql)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return cmd.ExecuteScalar() as string;
}

static long Scalar(SqliteConnection conn, string sql)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(cmd.ExecuteScalar());
}

// 只收到 @ 事件、没有全量事件：诊断提示必须点明是平台侧没下发，而不是我们没落库
file sealed class NoopGateway : IQqGatewayConnection
{
    private readonly Dictionary<string, long> _counts = new() { ["GROUP_AT_MESSAGE_CREATE"] = 7 };
    public IReadOnlyDictionary<string, long> EventCounts => _counts;
    public bool IsConnected => true;
    public event EventHandler<bool>? ConnectionStateChanged { add { } remove { } }
    public event Func<Mutter.Core.Models.QQOfficial.QqDispatch, CancellationToken, Task>? DispatchReceived { add { } remove { } }
    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
}

file sealed class NoopNotification : INotificationService
{
    public Task NotifyNewMessageAsync(object messageDto) => Task.CompletedTask;
    public Task NotifyConnectionStatusAsync(bool isConnected, string info) => Task.CompletedTask;
    public Task NotifyAiResponseStartedAsync(string? groupId, string senderName) => Task.CompletedTask;
    public Task NotifyAiResponseCompletedAsync(object responseDto) => Task.CompletedTask;
    public Task NotifyProactiveEvaluatedAsync(object evaluationDto) => Task.CompletedTask;
}

file sealed class ScriptedAiChatService : IAiChatService
{
    private readonly Queue<object> _responses;

    public ScriptedAiChatService(params object[] responses) => _responses = new Queue<object>(responses);

    public Task<AiChatResponse> ChatReplyAsync(string systemPrompt, List<(string Role, string Content)> history,
        IReadOnlyList<string> imageUrls, AiConfig config, bool formatSearchReply, CancellationToken ct = default) => Next();

    public Task<AiChatResponse> ChatAsync(string systemPrompt,
        List<(string Role, string Content)> conversationHistory, AiConfig config,
        CancellationToken ct = default) => Next();

    public Task<AiChatResponse> ChatAsync(string systemPrompt,
        List<(string Role, string Content, IReadOnlyList<string>? ImageUrls)> conversationHistory,
        AiConfig config, CancellationToken ct = default) => Next();

    public Task<AiChatResponse> ChatWithImagesAsync(string systemPrompt, string userPrompt,
        IReadOnlyList<string> imageUrls, AiConfig config, string? responseFormat = null,
        CancellationToken ct = default) => Next();

    public Task<IReadOnlyList<string>> AttachableImagesAsync(IReadOnlyList<string> imageUrls,
        CancellationToken ct = default) => Task.FromResult(imageUrls);

    public Task<AiChatResponse> ChatAsync(string systemPrompt,
        List<(string Role, string Content)> conversationHistory, AiConfig config,
        string? responseFormat, CancellationToken ct = default) => Next();

    public Task<AiChatResponse> ChatWithSearchQueryAsync(string systemPrompt,
        List<(string Role, string Content)> conversationHistory, AiConfig config,
        string searchQuery, CancellationToken ct = default) => Next();

    private Task<AiChatResponse> Next()
    {
        var response = _responses.Dequeue();
        return response is Exception exception
            ? Task.FromException<AiChatResponse>(exception)
            : Task.FromResult((AiChatResponse)response);
    }
}

// 外搜编排器的隔离测试桩：不出网，调用次数与放行时机完全由自检控制。
file sealed class FakeSearchProvider : IWebSearchProvider
{
    private readonly Func<string, Task<WebSearchOutcome>> _impl;

    public FakeSearchProvider(string id, Func<string, Task<WebSearchOutcome>> impl)
    {
        Id = id;
        _impl = impl;
    }

    public string Id { get; }
    public bool RequiresApiKey => false;
    public string DisplayName => "假搜索（自检）";
    public int Calls;

    public Task<WebSearchOutcome> SearchAsync(ExternalSearchConfig config, string query, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return _impl(query);
    }
}

// 外搜自检用的假时钟：缓存 TTL 与熔断冷却全靠推进它，不真的等待。
file sealed class ExternalSearchTestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 6, 4, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan elapsed) => _now += elapsed;
}

// 外搜 Provider 的本地假 HTTP：只回罐头响应，记录请求地址、方法、头与请求体供断言。
file sealed class StubHttpHandler : HttpMessageHandler
{
    public int StatusCode = 200;
    public string Body = "{}";
    public string? LastUrl;
    public string? LastMethod;
    public string? LastRequestBody;
    public readonly Dictionary<string, string> LastHeaders = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastUrl = request.RequestUri!.ToString();
        LastMethod = request.Method.Method;
        LastHeaders.Clear();
        foreach (var header in request.Headers)
            LastHeaders[header.Key] = string.Join(", ", header.Value);
        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
                LastHeaders[header.Key] = string.Join(", ", header.Value);
            LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
        }
        else
        {
            LastRequestBody = null;
        }

        return new HttpResponseMessage((System.Net.HttpStatusCode)StatusCode)
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json")
        };
    }
}

// 外搜集成测试的图片解析桩：任何链接都解析成 3 字节 PNG（不做真实下载）。
file sealed class StubImageResolver : IAiImageResolver
{
    public Task<AiResolvedImage?> ResolveAsync(string url, CancellationToken ct = default) =>
        Task.FromResult<AiResolvedImage?>(new AiResolvedImage("image/png", new byte[] { 1, 2, 3 }, url));
}

// 外搜集成测试的捕获执行器：记录每次通道选择与请求形状，可注入脚本化回复。
file sealed class ExternalSearchCaptureExecutor(
    Func<AiChatRequest, AiSearchStrategy, AiChatResponse>? handler = null) : IAiModelExecutor
{
    public List<(AiChatRequest Request, AiSearchStrategy Strategy)> Calls { get; } = new();
    public List<string> Models { get; } = new();
    public AiChatRequest? Last => Calls.Count == 0 ? null : Calls[^1].Request;
    public AiSearchStrategy? Strategy => Calls.Count == 0 ? null : Calls[^1].Strategy;

    public Task<AiChatResponse> ExecuteAsync(
        AiChatRequest request, AiConfig config, AiSearchStrategy strategy, CancellationToken ct)
    {
        Models.Add(config.ModelName);
        Calls.Add((request, strategy));
        return Task.FromResult(handler?.Invoke(request, strategy) ?? new AiChatResponse { Content = "ok" });
    }
}
