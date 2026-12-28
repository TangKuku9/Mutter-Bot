using System.Text.Json.Serialization;

namespace Mutter.Core.Models.Config;

/// <summary>
/// 择机主动发言配置（全局单行，只由管理面板读写）。
/// Enabled 默认 false：不开启时观察链路完全不接管消息，行为与旧版一致。
/// </summary>
public class ProactiveChatConfig
{
    /// <summary>官方频控硬上限：单群主动消息 20 条/分钟。</summary>
    public const int CeilingGroupPerMinute = 20;

    /// <summary>官方频控硬上限：单群主动消息 1000 条/日。</summary>
    public const int CeilingGroupPerDay = 1000;

    /// <summary>官方频控硬上限：机器人账号维度 60 条/分钟（已认证）。</summary>
    public const int CeilingAccountPerMinute = 60;

    public bool Enabled { get; set; }

    /// <summary>攒批窗口长度（秒）。窗口内消息攒够一起问 AI，而不是逐条调用。</summary>
    public int WindowSeconds { get; set; } = 60;

    /// <summary>单个窗口最多带入的消息条数（超出取最近的）。</summary>
    public int WindowMaxMessages { get; set; } = 12;

    /// <summary>同群两次插话的最小间隔（分钟）。</summary>
    public int CooldownMinutes { get; set; } = 45;

    /// <summary>同群每日最多插话条数。</summary>
    public int MaxPerGroupPerDay { get; set; } = 3;

    /// <summary>全部群每日合计最多插话条数。</summary>
    public int MaxGlobalPerDay { get; set; } = 12;

    /// <summary>静默起始小时（北京时间，含）。与结束小时相等表示不设静默时段。</summary>
    public int QuietStartHour { get; set; } = 23;

    /// <summary>静默结束小时（北京时间，不含）。</summary>
    public int QuietEndHour { get; set; } = 8;

    /// <summary>
    /// 发言倾向：0=克制（宁可不说话）、1=正常、2=主动（有机会就接）。
    /// 它改的是判定标准本身，不是阈值 —— 之前的置信度旋钮就是死旋钮，这次换成模型看得懂的话。
    /// </summary>
    public int Liveliness { get; set; } = LivelinessNormal;

    /// <summary>
    /// 判定时最多附带给 AI 的图片张数。0=一张不带（纯文字判定）。
    /// 默认 3：QQ 图链约一小时失效，取窗口内最近的几张足以覆盖当下话题，再多只是白烧 token。
    /// </summary>
    public int MaxAttachedImages { get; set; } = DefaultMaxAttachedImages;

    public const int DefaultMaxAttachedImages = 3;
    public const int CeilingAttachedImages = 10;

    /// <summary>
    /// 判定时可参考的背景历史条数。故意与 AI 面板的「上下文条数」分开：
    /// 择机要的只是"认人设、别接错旧话题"这点背景，跟 @ 回复那种整轮对话需要的量不是一回事。
    /// </summary>
    public int HistoryMaxMessages { get; set; } = DefaultHistoryMaxMessages;

    public const int DefaultHistoryMaxMessages = 8;

    /// <summary>
    /// 单次判定调用的输出上限，同时也是输入预算的换算基准。
    /// 即使判定结果是短 JSON，也需为模型思考留出足够预算；与 @ 回复设置分开。
    /// </summary>
    public int EvalMaxTokens { get; set; } = DefaultEvalMaxTokens;

    public const int DefaultEvalMaxTokens = 5120;

    /// <summary>
    /// 是否允许择机发言在改写阶段联网核实。需同时在「AI 设置」里开启联网搜索；
    /// 默认关：升级后不静默产生检索费用，也不改变现有群的说话风格。
    /// 即使打开，也只有判定阶段给出了 query 的窗口才会多打一次调用。
    /// </summary>
    public bool WebSearchEnabled { get; set; }

    public const int LivelinessRestrained = 0;
    public const int LivelinessNormal = 1;
    public const int LivelinessEager = 2;

    /// <summary>被动回复槽位过期后，是否允许改走 msg_id=null 的真主动消息。</summary>
    public bool AllowActiveChannel { get; set; } = true;

    /// <summary>真主动消息：单群每分钟上限（自行收紧，不超官方 20）。</summary>
    public int ActivePerGroupPerMinute { get; set; } = 3;

    /// <summary>真主动消息：单群每日上限（自行收紧，不超官方 1000）。</summary>
    public int ActivePerGroupPerDay { get; set; } = 20;

    /// <summary>真主动消息：账号维度每分钟上限（不超官方 60）。</summary>
    public int ActivePerAccountPerMinute { get; set; } = 20;

    /// <summary>
    /// 是否把群记忆注入择机判定提示词。
    /// 默认开：群记忆已经上线，改成默认关等于静默改变现有群的行为。
    /// 关掉只暂停注入，摘要在库里原样保留（要连内容一起删就用面板的「清空」）。
    /// </summary>
    public bool MemoryInjectionEnabled { get; set; } = true;

    /// <summary>
    /// 发言决策通路：llm（默认，原链路）/ decision_model（决策模型先判，通过后 LLM 只写话）/ shadow（影子运行）。
    /// 可分群覆盖。
    /// </summary>
    public string DecisionPath { get; set; } = DecisionModelConfig.PathLlm;

    /// <summary>决策模型判定发言的概率阈值；p &gt;= 阈值即通过。可分群覆盖。</summary>
    public double DecisionThreshold { get; set; } = DecisionModelConfig.DefaultThreshold;

    /// <summary>决策模型连接配置（全局单份，不参与分群覆盖与参数预设），含密钥，绝不随配置对象序列化到接口。</summary>
    [JsonIgnore]
    public DecisionModelConfig DecisionModel { get; set; } = new();

    public DateTime UpdatedAt { get; set; }

    /// <summary>生成本群的独立配置，不修改全局实例，也不允许覆盖账号范围的限制。</summary>
    public ProactiveChatConfig WithOverrides(ProactiveOverrides? overrides)
    {
        var effective = (ProactiveChatConfig)MemberwiseClone();
        overrides?.ApplyTo(effective);
        return effective.Normalize();
    }

    /// <summary>
    /// 把面板传入的值收敛到可用区间：下限保 1（0 等于静默熔断，交给 Enabled），
    /// 上限锁死官方频控，避免误填把机器人推到 QQ 侧限流封禁。
    /// </summary>
    public ProactiveChatConfig Normalize()
    {
        WindowSeconds = Clamp(WindowSeconds, 15, 600);
        WindowMaxMessages = Clamp(WindowMaxMessages, 2, 50);
        CooldownMinutes = Clamp(CooldownMinutes, 1, 24 * 60);
        MaxPerGroupPerDay = Clamp(MaxPerGroupPerDay, 1, 200);
        MaxGlobalPerDay = Clamp(MaxGlobalPerDay, 1, 500);
        QuietStartHour = ClampHour(QuietStartHour);
        QuietEndHour = ClampHour(QuietEndHour);
        Liveliness = Clamp(Liveliness, LivelinessRestrained, LivelinessEager);
        MaxAttachedImages = Clamp(MaxAttachedImages, 0, CeilingAttachedImages);
        HistoryMaxMessages = Clamp(HistoryMaxMessages, 0, 50);
        EvalMaxTokens = Clamp(EvalMaxTokens, 64, 8192);
        ActivePerGroupPerMinute = Clamp(ActivePerGroupPerMinute, 1, CeilingGroupPerMinute);
        ActivePerGroupPerDay = Clamp(ActivePerGroupPerDay, 1, CeilingGroupPerDay);
        ActivePerAccountPerMinute = Clamp(ActivePerAccountPerMinute, 1, CeilingAccountPerMinute);
        DecisionPath = DecisionModelConfig.NormalizePath(DecisionPath);
        DecisionThreshold = DecisionModelConfig.NormalizeThreshold(DecisionThreshold);
        DecisionModel = (DecisionModel ?? new DecisionModelConfig()).Normalized();
        return this;
    }

    /// <summary>按北京时间判断当前是否处于静默时段（跨零点区间同样成立）。</summary>
    public bool IsQuietNow(DateTime utcNow)
    {
        if (QuietStartHour == QuietEndHour) return false;
        var hour = utcNow.AddHours(8).Hour;
        return QuietStartHour < QuietEndHour
            ? hour >= QuietStartHour && hour < QuietEndHour
            : hour >= QuietStartHour || hour < QuietEndHour;
    }

    private static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));

    /// <summary>越界小时钳回 0–23，与 ProactiveOverrides 的静默小时口径一致。</summary>
    private static int ClampHour(int value) => Math.Clamp(value, 0, 23);
}
