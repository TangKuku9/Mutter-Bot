namespace Mutter.Web.Models;

/// <summary>
/// AI 配置的可写字段。面板保存、配置预设的创建/覆盖/应用共用这一份契约，
/// 避免几处各写一套字段后逐渐漂移。
/// </summary>
public class AiConfigInputDto
{
    /// <summary>旧客户端可省略，新面板提交读取时的全局草稿版本。</summary>
    public long? EditRevision { get; set; }
    public string FallbackConnectionId { get; set; } = string.Empty;
    public string FallbackModelName { get; set; } = string.Empty;
    public string ProviderConnectionId { get; set; } = string.Empty;
    public string ProviderConnectionVersion { get; set; } = string.Empty;
    public string ApiBaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ModelName { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public string Personality { get; set; } = string.Empty;
    public double Temperature { get; set; }
    public int MaxTokens { get; set; }
    public int MaxContextMessages { get; set; }
    public int ContextWindowTokens { get; set; } = 32768;
    public int MaxInputTokens { get; set; } = Mutter.Core.Services.AiRequestBudget.DefaultInputBudget;
    public bool GroupMemoryInjectionEnabled { get; set; } = true;

    /// <summary>@ 回复 / 私聊最多附带几张图，0=不带图。</summary>
    public int MaxAttachedImages { get; set; }

    public bool WebSearchEnabled { get; set; }

    /// <summary>联网搜索通道：空=按地址推断，openai=Chat Completions，openai_responses=Responses，gemini=Gemini 原生。</summary>
    public string WebSearchEndpoint { get; set; } = string.Empty;

    /// <summary>已选用的探测形状 id。</summary>
    public string WebSearchShape { get; set; } = string.Empty;

    /// <summary>带图联网策略：auto / two_stage / off。</summary>
    public string WebSearchImageMode { get; set; } = "auto";

    /// <summary>
    /// 独立搜索服务（预检索注入）。null=面板没提交这块（保持库中原值），
    /// 使「只保存主表单」不会误清外搜配置。
    /// </summary>
    public ExternalSearchInputDto? ExternalSearch { get; set; }
}

/// <summary>独立搜索服务的可写字段。普通读写只使用打码值（提交打码值=未修改），已保存明文仅由专用查看接口返回。</summary>
public class ExternalSearchInputDto
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "searxng";
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public int MaxResults { get; set; } = 5;
    public int TimeoutSeconds { get; set; } = 8;
    public bool FallbackToBuiltin { get; set; }
}

/// <summary>面板读取的外搜状态（只读部分）。</summary>
public class ExternalSearchStatusDto
{
    /// <summary>“测试搜索”的验证时间；空=未测或未通过。</summary>
    public DateTime? VerifiedAt { get; set; }
}

/// <summary>
/// 面板读取的完整 AI 配置：可写字段 + 只读状态与可选项。
/// </summary>
public class AiConfigDto : AiConfigInputDto
{
    /// <summary>附图张数上限，供面板对齐输入框。</summary>
    public int CeilingAttachedImages { get; set; } = Mutter.Core.Models.Config.AiConfig.CeilingAttachedImages;

    /// <summary>内置默认系统提示词，供面板在用户留空时展示全文。</summary>
    public string DefaultSystemPrompt { get; set; } = Mutter.Core.Models.Config.AiConfig.DefaultSystemPrompt;

    /// <summary>该策略的验证时间（只读，由服务端在选用时写入）。</summary>
    public DateTime? WebSearchVerifiedAt { get; set; }

    /// <summary>“图片 + 搜索”是否实测可用（只读，由探测/运行结果写入）。</summary>
    public bool? WebSearchImageCapable { get; set; }

    /// <summary>图文组合的验证时间（只读）。</summary>
    public DateTime? WebSearchImageVerifiedAt { get; set; }

    /// <summary>独立搜索服务整卡（继承自输入 DTO；Key 已打码）。</summary>
    public ExternalSearchStatusDto ExternalSearchStatus { get; set; } = new();

    public List<CharacterDto> AvailableCharacters { get; set; } = new();
    public List<ProviderPresetDto> AvailableProviders { get; set; } = new();
    public List<AiConnectionDto> Connections { get; set; } = [];
}

public class CharacterDto
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public bool IsCustom { get; set; }
}

public class ProviderPresetDto
{
    public string Category { get; set; } = "china";
    public string Protocol { get; set; } = "openai";
    public string ModelsUpdatedAt { get; set; } = string.Empty;
    public string DocumentationUrl { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ApiBaseUrl { get; set; } = string.Empty;
    public string DefaultModel { get; set; } = string.Empty;
    public List<string> Models { get; set; } = new();
    public bool WebSearchSupported { get; set; }
    public string WebSearchMode { get; set; } = "none";
    public string Description { get; set; } = string.Empty;
    public string KeyHelpUrl { get; set; } = string.Empty;
    public string KeyHelpText { get; set; } = string.Empty;
}
