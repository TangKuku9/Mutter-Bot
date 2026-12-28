using System.Globalization;
using System.Text.RegularExpressions;
using Mutter.Core.Models.Config;
using Mutter.Core.Services.DecisionModels;

namespace Mutter.Core.Proactive;

/// <summary>一次择机评估的决策来源，写入留痕用于区分原 LLM 判定、决策模型、退回与影子运行。</summary>
public static class ProactiveDecisionSources
{
    public const string LlmJudge = "llm_judge";
    public const string DecisionModel = "decision_model";
    public const string LlmFallback = "llm_fallback";
    public const string Shadow = "shadow";
}

/// <summary>发给外部决策模型的最小状态：当前窗口 + 更早背景，不含人设与群记忆；图片默认只传 hasImage，开启图片输入后才附编号。</summary>
public sealed record ProactiveDecisionState(
    string Now,
    string Note,
    IReadOnlyList<ProactiveDecisionMessage> Window,
    IReadOnlyList<string> Background);

public sealed record ProactiveDecisionMessage(
    string Speaker, string Text, bool HasImage, int SecondsAgo, IReadOnlyList<int>? ImageIndexes = null);

public sealed class ProactiveDecisionStateBuilder
{
    public const int MaxMessageChars = 300;
    public const int MaxSpeakerChars = 40;
    public const int MaxWindowChars = 2400;
    public const int MaxBackgroundChars = 1200;
    public const int MaxBackgroundLines = 8;
    public const string StateNote =
        "window 是本次判断对象，按时间正序；background 只是更早的聊天，不要接旧话题；" +
        "hasImage=true 表示消息带图。你看不到图片内容，不要臆测。若文字明确在邀请解读附图，可交给写话阶段。";
    public const string StateNoteWithImages =
        "window 是本次判断对象，按时间正序；background 只是更早的聊天，不要接旧话题；" +
        "hasImage=true 表示消息原本带图；imageIndexes 列出本条消息随请求附上的图片编号（从 1 开始，对应本次请求 images 中的第 N 张）。" +
        "只依据随请求附上的图片内容判断；未列出的图片你看不到，不要臆测。";

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.Compiled);

    public static ProactiveDecisionState Build(
        ProactiveWindow window,
        IReadOnlyList<(string Role, string Content)> history,
        DateTime utcNow,
        IReadOnlyDictionary<string, int>? imageIndexes = null,
        IReadOnlySet<string>? fallbackSenderNames = null)
    {
        // 原始窗口与历史仍用于本地去重和写话。外部决策只使用本次请求内的临时称呼。
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        string Speaker(string name, bool isId = false)
        {
            if (aliases.TryGetValue(name, out var alias)) return alias;
            if (!isId && fallbackSenderNames?.Contains(name) != true) return name;
            alias = $"成员{aliases.Count + 1}";
            aliases.Add(name, alias);
            return alias;
        }

        var messages = new List<ProactiveDecisionMessage>();
        var windowChars = 0;
        for (var i = window.Messages.Count - 1; i >= 0; i--)
        {
            var m = window.Messages[i];
            var speaker = Truncate(Collapse(Speaker(m.SenderName, m.SenderNameIsId)), MaxSpeakerChars);
            var text = Truncate(Collapse(m.Text), MaxMessageChars);
            var cost = speaker.Length + text.Length;
            if (messages.Count > 0 && windowChars + cost > MaxWindowChars) break;
            var secondsAgo = m.UtcAt == default
                ? 0
                : (int)Math.Clamp((utcNow - m.UtcAt).TotalSeconds, 0, int.MaxValue);
            messages.Add(new ProactiveDecisionMessage(speaker, text, m.ImageUrls is { Count: > 0 }, secondsAgo));
            windowChars += cost;
        }
        messages.Reverse();

        var background = new List<string>();
        var backgroundChars = 0;
        for (var i = history.Count - 1; i >= 0 && background.Count < MaxBackgroundLines; i--)
        {
            var (role, content) = history[i];
            // ContextBuilder 的用户行格式为「[昵称]: 正文」。只替换署名，不改消息正文。
            if (role == "user" && content.StartsWith('['))
            {
                var end = content.IndexOf("]: ", StringComparison.Ordinal);
                if (end > 0) content = "[" + Speaker(content[1..end]) + content[end..];
            }
            var line = Truncate(Collapse(content), MaxMessageChars * 2);
            if (line.Length == 0) continue;
            if (background.Count > 0 && backgroundChars + line.Length > MaxBackgroundChars) break;
            background.Add(line);
            backgroundChars += line.Length;
        }
        background.Reverse();

        var state = new ProactiveDecisionState(ProactivePrompts.NowText(utcNow), StateNote, messages, background);
        return imageIndexes is { Count: > 0 } ? WithImages(state, window, imageIndexes) : state;
    }

    public static ProactiveDecisionState WithImages(ProactiveDecisionState state, ProactiveWindow window,
        IReadOnlyDictionary<string, int> imageIndexes)
    {
        var messages = state.Window.ToArray();
        var start = window.Messages.Count - messages.Length;
        for (var i = 0; i < messages.Length; i++)
        {
            if (window.Messages[start + i].ImageUrls is not { Count: > 0 } urls) continue;
            var indexes = urls.Where(url => url is not null).Select(url => imageIndexes.GetValueOrDefault(url))
                .Where(index => index > 0).Distinct().Order().ToArray();
            if (indexes.Length > 0) messages[i] = messages[i] with { ImageIndexes = indexes };
        }
        return messages.Any(m => m.ImageIndexes is not null)
            ? state with { Window = messages, Note = StateNoteWithImages } : state;
    }

    private static string Collapse(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : WhitespaceRun.Replace(text.Trim(), " ");

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>版本化问题集：只有 should_speak 参与闸门，其余问题只作量化诊断。</summary>
public static class ProactiveDecisionQuestions
{
    public const string Version = "v2";
    public const string ShouldSpeakId = "should_speak";
    public const string ValueId = "value";
    public const string BlockerId = "blocker";
    public const int ValueLevels = 4;

    private static readonly IReadOnlyDictionary<string, string?> BlockerCriteria =
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["none"] = "适合发言",
            ["already_answered"] = "问题已经被回答或正在被回答",
            ["private_dialogue"] = "群友正在一对一对话或争吵，外人插话尴尬",
            ["low_value"] = "只能说出附和、+1、哈哈等没有信息量的话",
            ["spam"] = "刷屏、表情接龙、重复短句或纯玩梗",
            ["risk"] = "涉及隐私、财务、健康、争议立场，或事实没把握",
            ["other"] = "其他原因"
        };

    public static IReadOnlyList<DecisionQuestion> Build(int liveliness, bool withImages = false) =>
    [
        new(ShouldSpeakId, DecisionQuestionKind.Noul,
            "QQ 群里的助手 Mutter 正在围观群聊。此刻它以普通群友身份插一句话，是否自然且值得？\n"
            + "本群发言倾向：" + ProactivePrompts.Tendency(liveliness)
            + (withImages
                ? "\n本次请求附带了部分窗口图片（见消息的 imageIndexes，从 1 开始）；请结合图片内容判断是否适合接话，不要臆测未附带的图片。"
                : ""),
            NoulCriteria: (
                "窗口里出现了 Mutter 能自然接上的问题、话题、信息补充或梗"
                + (withImages ? "（包括图片中可补充或自然接梗的内容）" : "")
                + "，且不会打断正在进行的一对一对话；符合本群的发言倾向。",
                (withImages ? "图片只是表情包接龙、看不清或与话题无关时不要硬接；" : "")
                + "刷屏、表情接龙、重复短句、只能附和；"
                + (liveliness == ProactiveChatConfig.LivelinessEager
                    ? "问题已有回答且没有新角度可补充；"
                    : "问题已被回答或正有人回答；")
                + "两人私聊或争吵；"
                + "涉及隐私、财务、健康、争议立场而 Mutter 没有可靠信息；或不符合本群的发言倾向。")),
        new(ValueId, DecisionQuestionKind.Score,
            "如果此刻适合 Mutter 插话，这句话对当前群聊的信息量或情绪价值有多高？",
            ScoreCriteria:
            [
                "没有价值：只会附和或打断",
                "价值较低：可有可无",
                "价值明确：能补充信息、角度或自然接梗",
                "价值很高：正是群聊需要的一句"
            ], Optional: true),
        new(BlockerId, DecisionQuestionKind.Choice,
            "此刻不适合 Mutter 发言时，最主要的原因是什么？如果适合发言，选择 none。",
            ChoiceCriteria: BlockerCriteria, Optional: true)
    ];

    public static string BlockerLabel(string? blocker)
    {
        if (string.IsNullOrWhiteSpace(blocker)) return "未达发言阈值";
        var key = blocker.Trim();
        return key.Equals("none", StringComparison.Ordinal) ? "未达发言阈值"
            : BlockerCriteria.TryGetValue(key, out var label) && !string.IsNullOrWhiteSpace(label) ? label!
            : key.Length <= 60 ? key : key[..60];
    }

    public static string FormatProbability(double probability, double threshold, int decimals = 2)
    {
        var format = $"F{decimals}";
        var text = probability.ToString(format, CultureInfo.InvariantCulture);
        return probability != threshold && text == threshold.ToString(format, CultureInfo.InvariantCulture)
            ? probability.ToString("R", CultureInfo.InvariantCulture) : text;
    }

    public static string DescribeDecline(ProactiveDecisionVerdict verdict, double threshold)
    {
        var p = FormatProbability(verdict.SpeakProbability, threshold);
        var t = threshold.ToString("0.00", CultureInfo.InvariantCulture);
        return $"决策模型：{BlockerLabel(verdict.Blocker)}（p={p} < {t}）";
    }
}

public sealed record ProactiveDecisionVerdict(
    double SpeakProbability,
    double? ValueExpected = null,
    string? Blocker = null,
    IReadOnlyDictionary<string, double>? ValueProbabilities = null,
    IReadOnlyDictionary<string, double>? BlockerProbabilities = null);

public static class ProactiveDecisionParser
{
    public static bool ShouldSpeak(ProactiveDecisionVerdict verdict, double threshold) =>
        double.IsFinite(verdict.SpeakProbability) && verdict.SpeakProbability >= threshold;

    public static bool TryParse(DecisionProviderResponse response, out ProactiveDecisionVerdict? verdict, out string? error)
    {
        verdict = null;
        error = null;
        if (!response.Answers.TryGetValue(ProactiveDecisionQuestions.ShouldSpeakId, out var primary)
            || !string.Equals(primary.Type, "noul", StringComparison.Ordinal)
            || primary.Noul is not { } probability
            || !double.IsFinite(probability) || probability < 0 || probability > 1)
        {
            error = "缺少有效的 should_speak 概率";
            return false;
        }

        double? value = null;
        IReadOnlyDictionary<string, double>? valueProbabilities = null;
        if (response.Answers.TryGetValue(ProactiveDecisionQuestions.ValueId, out var valueAnswer)
            && valueAnswer.Score is { } score && double.IsFinite(score))
        {
            value = Math.Clamp(score, 0, ProactiveDecisionQuestions.ValueLevels - 1);
            valueProbabilities = valueAnswer.Probabilities;
        }

        string? blocker = null;
        IReadOnlyDictionary<string, double>? blockerProbabilities = null;
        if (response.Answers.TryGetValue(ProactiveDecisionQuestions.BlockerId, out var blockerAnswer))
        {
            blocker = string.IsNullOrWhiteSpace(blockerAnswer.Choice) ? null : Truncate(blockerAnswer.Choice.Trim(), 60);
            blockerProbabilities = blockerAnswer.Probabilities;
        }

        verdict = new ProactiveDecisionVerdict(probability, value, blocker, valueProbabilities, blockerProbabilities);
        return true;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
