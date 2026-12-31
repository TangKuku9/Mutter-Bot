using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Mutter.Core.Models.Config;

namespace Mutter.Infrastructure.Entities;

public sealed class ScheduledTaskEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [ConcurrencyCheck] public long Revision { get; set; }
    public string ConfigJson { get; set; } = "";
    public DateTime? NextUtc { get; set; }
    [NotMapped] public ScheduledTaskOptions Options
    {
        get => JsonSerializer.Deserialize<ScheduledTaskOptions>(ConfigJson)!;
        set => ConfigJson = JsonSerializer.Serialize(value);
    }
}

// 模板只保存可复用的配置，不参与调度和投递。
public sealed class ScheduledTaskTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [ConcurrencyCheck] public long Revision { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string ConfigJson { get; set; } = "";
    [NotMapped] public ScheduledTaskOptions Options
    {
        get => JsonSerializer.Deserialize<ScheduledTaskOptions>(ConfigJson)!;
        set => ConfigJson = JsonSerializer.Serialize(value with { GroupId = "", Enabled = false, Date = "" });
    }
}

public sealed class ScheduledRun
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TaskId { get; set; } = "";
    public long Revision { get; set; }
    public string GroupId { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime SlotUtc { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string State { get; set; } = "queued";
    public string Detail { get; set; } = "";
    public string Content { get; set; } = "";
    public string Sources { get; set; } = "";
    public string? Model { get; set; }
    public string? OperationId { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public string? Receipt { get; set; }
}
