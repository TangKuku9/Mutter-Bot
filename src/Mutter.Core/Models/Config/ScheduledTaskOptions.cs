using System.Globalization;

namespace Mutter.Core.Models.Config;

/// <summary>北京时间的计划。0 表示星期日，工作日按周一至周五计算。</summary>
public sealed record ScheduledTaskOptions
{
    public string Name { get; init; } = "";
    public string GroupId { get; init; } = "";
    public bool Enabled { get; init; }
    public string Frequency { get; init; } = "daily";
    public string[] Times { get; init; } = [];
    public int[] Weekdays { get; init; } = [];
    public string Date { get; init; } = "";
    public string Kind { get; init; } = "text";
    public string Prompt { get; init; } = "";
    public string SystemPrompt { get; init; } = "";
    public string Template { get; init; } = "{content}";
    public string ProviderConnectionId { get; init; } = "";
    public string ModelName { get; init; } = "";
    public string Range { get; init; } = "any";
    public string[] Queries { get; init; } = [];
    public int[] Counts { get; init; } = [];
    public bool Strict { get; init; } = true;
    public int GraceMinutes { get; init; } = 10;

    public string? Error(bool forTemplate = false)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80)
            return forTemplate ? "请填写 1 至 80 字的模板名称" : "请填写任务名称";
        if (!forTemplate && (string.IsNullOrWhiteSpace(GroupId) || GroupId.Length > 256))
            return "请选择目标群";
        if (Kind is not ("text" or "ai" or "search") || string.IsNullOrWhiteSpace(Prompt)
            || Prompt.Length > (Kind == "text" ? 2000 : 4000)) return "请检查任务类型和任务内容";
        if (SystemPrompt is null or { Length: > 2000 } || Template is null or { Length: > 1000 }
            || Kind != "text" && !Template.Contains("{content}")) return "输出模板需包含 {content}";
        if (ProviderConnectionId is null or { Length: > 256 } || ModelName is null or { Length: > 256 }
            || (ProviderConnectionId.Length == 0) != (ModelName.Length == 0)) return "请同时选择服务商与模型";
        if (Range is not ("any" or "yesterday" or "24h") || Queries is null or { Length: > 3 }
            || Queries.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 300)) return "最多设置 3 组检索词，每组 1 至 300 字";
        if (Counts is null || Counts.Length > 0 && Counts.Length != Queries.Length || Counts.Any(n => n is < 1 or > 10))
            return "请为每组检索设置 1 至 10 条结果";
        if (Frequency is not ("daily" or "workdays" or "weekly" or "once") || GraceMinutes is < 0 or > 60
            || Times is null or { Length: < 1 or > 12 } || Times.Any(t => !TimeOnly.TryParseExact(t, "HH:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))) return "请设置有效的频率、宽限时间和 1 至 12 个时刻";
        if (Weekdays is null || Weekdays.Length > 7 || Weekdays.Any(d => d is < 0 or > 6)
            || Frequency == "weekly" && Weekdays.Length == 0) return "请选择星期";
        if (Frequency == "once" && Times.Length != 1) return "单次任务只能设置一个时刻";
        if (!forTemplate && (Date is null || Date.Length > 10 || Frequency == "once" &&
            (!DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            || day.Year is < 1970 or > 9998))) return "单次任务需要有效日期和一个时刻";
        return null;
    }

    public DateTime? NextAfter(DateTime utc)
    {
        var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).AddHours(8);
        if (Frequency == "once")
        {
            var at = DateTime.ParseExact($"{Date} {Times[0]}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return at > local ? DateTime.SpecifyKind(at.AddHours(-8), DateTimeKind.Utc) : null;
        }
        var days = Frequency == "weekly" ? Weekdays : [1];
        return (from time in Times from weekday in days
                let rule = new MemorySchedule { Frequency = Frequency, Weekday = weekday, Time = time }
                select rule.NextAfter(utc)).Min();
    }

    public string Expand(string value, DateTime utc)
    {
        var local = utc.AddHours(8);
        return value.Replace("{date}", local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Replace("{time}", local.ToString("HH:mm", CultureInfo.InvariantCulture))
            .Replace("{yesterday}", local.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Replace("{weekday}", "星期" + "日一二三四五六"[(int)local.DayOfWeek]);
    }
}
