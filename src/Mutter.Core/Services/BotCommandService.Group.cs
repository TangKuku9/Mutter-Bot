using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Mutter.Core.Models.QQOfficial;
using Mutter.Core.Models.Config;

namespace Mutter.Core.Services;

public sealed partial class BotCommandService
{
    private static async Task<GroupConfig> GetGroupAsync(Invocation request, CancellationToken ct) =>
        await request.Config.GetGroupConfigAsync(request.GroupId, ct)
        ?? new GroupConfig { GroupId = request.GroupId, IsEnabled = true };

    private static async Task<CommandReply> NoticeAsync(Invocation request, CancellationToken ct)
    {
        var qq = request.Services.GetRequiredService<IQqCommunity>();
        return Note(await qq.NoticesAsync(request.GroupId, true, ct) ?? "暂无可读公告。");
    }

    private static async Task<CommandReply> AnnounceAsync(Invocation request, CancellationToken ct)
    {
        if (!request.Message.HasAtBot || Split(request.Arguments, 2) is not ["确认", var text]
            || text.Length > 500 || text.Contains('<') || text.Contains("@everyone", StringComparison.OrdinalIgnoreCase))
            return Note("请直接 @Mutter 再发 /announce 确认 <正文>，限 500 字，每群每天一次。");
        var qq = request.Services.GetRequiredService<IQqCommunity>();
        if (await qq.StateAsync(request.GroupId, ct) is not { Role: "admin" or "owner", AtAll: true })
            return Note("尚未确认机器人有 @全体 权限。请检查 QQ 群授权并同步状态。");
        return Note(text) with { MentionAll = true };
    }

    private async Task<CommandReply> GroupStatusAsync(Invocation request, CancellationToken ct)
    {
        var group = await GetGroupAsync(request, ct);
        var globalAi = await request.Config.GetAiConfigAsync(ct) ?? new AiConfig();
        var globalProactive = await request.Config.GetProactiveConfigAsync(ct);
        var proactive = globalProactive.WithOverrides(group.ProactiveOverrides);
        var character = await CharacterLabelAsync(request, group, globalAi.Personality, ct);

        var qq = request.Services.GetService<IQqCommunity>();
        var state = qq == null ? null : await qq.StateAsync(request.GroupId, ct);
        return List("本群状态",
            state?.Summary ?? "QQ 权限 · 尚未收到状态",
            state?.ManagementSummary ?? "机器人身份和管理权限 · 未知",
            state?.Scope is "only_mention" or "mention_and_context" ? "普通消息接收受限，摘要和择机观察可能不完整" : "识别 @ · QQ 事件优先",
            $"Mutter · {OnOff(group.IsEnabled)}",
            $"响应模式 · {GroupMode(group.TriggerMode)}",
            $"当前人设 · {character}",
            $"择机发言 · {OnOff(ProactiveEnabled(group, proactive))}",
            $"普通回复使用记忆 · {OnOff(group.IsEnabled && MemoryAllowed(group) && globalAi.GroupMemoryInjectionEnabled)}",
            $"表情 · 自动收集{OnOff(group.AutoCollectStickers)}，回复发送{OnOff(group.UseStickersInReplies)}");
    }

    private static async Task<CommandReply> CharacterListAsync(Invocation request, CancellationToken ct)
    {
        var customs = await request.Config.GetCustomCharactersAsync(ct);
        return List("可用人设", AiCharacter.GetDefaults().Concat(customs)
            .Select(character => $"{character.Name} · {character.Description}").ToArray());
    }

    private static async Task<CommandReply> CurrentCharacterAsync(Invocation request, CancellationToken ct)
    {
        var group = await GetGroupAsync(request, ct);
        var personality = (await request.Config.GetAiConfigAsync(ct))?.Personality;
        return List("当前人设", await CharacterLabelAsync(request, group, personality, ct));
    }

    private static async Task<string> CharacterLabelAsync(Invocation request, GroupConfig group, string? personality,
        CancellationToken ct)
    {
        var customs = await request.Config.GetCustomCharactersAsync(ct);
        var groupCharacter = AiCharacter.Resolve(group.ActiveCharacter, customs);
        if (groupCharacter is not null && !string.IsNullOrEmpty(groupCharacter.SystemPromptOverride))
            return $"{CharacterName(groupCharacter)}（本群设置）";
        var globalCharacter = AiCharacter.Resolve(personality, customs);
        if (globalCharacter is not null)
            return $"{CharacterName(globalCharacter)}（全局设置）";
        return string.IsNullOrWhiteSpace(personality) ? "默认助手（全局设置）" : "自定义描述（全局设置）";
    }

    private static string CharacterName(AiCharacter character) =>
        string.IsNullOrWhiteSpace(character.DisplayName) ? character.Name : $"{character.DisplayName}（{character.Name}）";

    private static async Task<CommandReply> SetCharacterAsync(Invocation request, CancellationToken ct)
    {
        if (request.Arguments.Length == 0) return Usage(request);
        var customs = await request.Config.GetCustomCharactersAsync(ct);
        var character = AiCharacter.Resolve(request.Arguments, customs);
        if (character is null) return Note("没有找到这个人设。发送 /char list 查看可用人设。");

        var group = await request.Config.UpdateGroupConfigAsync(request.GroupId, config => config.ActiveCharacter = character.Name, ct);
        var personality = (await request.Config.GetAiConfigAsync(ct))?.Personality;
        return List("人设已更新", await CharacterLabelAsync(request, group, personality, ct));
    }

    private static async Task<CommandReply> ResetCharacterAsync(Invocation request, CancellationToken ct)
    {
        await request.Config.UpdateGroupConfigAsync(request.GroupId, group => group.ActiveCharacter = null, ct);
        return Note("已恢复使用全局人设。");
    }

    private async Task<CommandReply> ProactiveStatusAsync(Invocation request, CancellationToken ct)
    {
        var group = await GetGroupAsync(request, ct);
        var global = await request.Config.GetProactiveConfigAsync(ct);
        return ProactiveStatus(group, global);
    }

    private async Task<CommandReply> ToggleProactiveAsync(Invocation request, bool enabled, CancellationToken ct)
    {
        var group = await request.Config.UpdateGroupConfigAsync(request.GroupId, config => config.AiProactiveEnabled = enabled, ct);
        var global = await request.Config.GetProactiveConfigAsync(ct);
        return ProactiveStatus(group, global);
    }

    private Task<CommandReply> PauseAsync(Invocation request, CancellationToken ct)
    {
        var text = request.Arguments.Trim().ToLowerInvariant();
        var unit = text.LastOrDefault() switch { 'm' => 1, 'h' => 60, 'd' => 1440, _ => 0 };
        if (unit == 0 || !int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            || n < 1 || n > 10080 / unit)
            return Task.FromResult(Note("用法 /proactive pause 30m、2h 或 1d，范围为 1 分钟至 7 天。"));
        return SetPauseAsync(request, _clock.GetUtcNow().UtcDateTime.AddMinutes(n * unit), ct);
    }

    private Task<CommandReply> ResumeAsync(Invocation request, CancellationToken ct) =>
        SetPauseAsync(request, null, ct);

    private async Task<CommandReply> SetPauseAsync(Invocation request, DateTime? until, CancellationToken ct)
    {
        var group = await request.Config.UpdateGroupConfigAsync(request.GroupId, g => g.PausedUntilUtc = until, ct);
        request.Services.GetService<Proactive.ProactiveObserveService>()?.Discard(request.GroupId);
        return ProactiveStatus(group, await request.Config.GetProactiveConfigAsync(ct));
    }

    private async Task<CommandReply> SetQuietHoursAsync(Invocation request, CancellationToken ct)
    {
        if (Split(request.Arguments, 3) is not [var start, var end]
            || !int.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var startHour)
            || !int.TryParse(end, NumberStyles.None, CultureInfo.InvariantCulture, out var endHour)
            || startHour is < 0 or > 23 || endHour is < 0 or > 23)
            return List("静默时段用法", request.Usage, "小时范围为 0–23，起止相同表示全天可参与择机发言。");

        var group = await request.Config.UpdateGroupConfigAsync(request.GroupId, config =>
        {
            config.ProactiveOverrides ??= new ProactiveOverrides();
            config.ProactiveOverrides.QuietStartHour = startHour;
            config.ProactiveOverrides.QuietEndHour = endHour;
        }, ct);
        return ProactiveStatus(group, await request.Config.GetProactiveConfigAsync(ct));
    }

    private CommandReply ProactiveStatus(GroupConfig group, ProactiveChatConfig global)
    {
        var effective = global.WithOverrides(group.ProactiveOverrides);
        var quiet = effective.IsQuietNow(_clock.GetUtcNow().UtcDateTime);
        var status = group.PausedUntilUtc is { } until && until > _clock.GetUtcNow().UtcDateTime
            ? $"暂停至北京时间 {until.AddHours(8):MM-dd HH:mm:ss}"
            : quiet && ProactiveEnabled(group, effective) ? "静默中" : OnOff(ProactiveEnabled(group, effective));
        return List("本群择机发言",
            $"全局开关 · {OnOff(global.Enabled)}",
            $"本群开关 · {OnOff(group.AiProactiveEnabled)}",
            $"当前状态 · {status}",
            $"静默时段 · {QuietHours(effective)}",
            $"冷却 · {effective.CooldownMinutes} 分钟");
    }

    private bool ProactiveEnabled(GroupConfig group, ProactiveChatConfig config) =>
        group.IsEnabled && group.AiProactiveEnabled && config.Enabled && !(group.PausedUntilUtc > _clock.GetUtcNow().UtcDateTime);

    private static string QuietHours(ProactiveChatConfig config)
    {
        if (config.QuietStartHour == config.QuietEndHour) return "全天可参与";
        var nextDay = config.QuietStartHour > config.QuietEndHour ? "次日 " : string.Empty;
        return $"{config.QuietStartHour:00}:00 至 {nextDay}{config.QuietEndHour:00}:00（北京时间）";
    }

    private static async Task<CommandReply> SetGroupModeAsync(Invocation request, CancellationToken ct)
    {
        var mode = request.Arguments.ToLowerInvariant() switch { "at" => 0, "observe" => 2, _ => -1 };
        if (mode < 0) return Usage(request);

        await request.Config.UpdateGroupConfigAsync(request.GroupId, group => group.TriggerMode = mode, ct);
        return Note($"本群响应模式已设为{GroupMode(mode)}。");
    }

    private static string GroupMode(int mode) => mode == 2 ? "围观记录普通群消息" : "仅记录 @ 机器人的消息";

    private async Task<CommandReply> MemoryStatusAsync(Invocation request, CancellationToken ct) =>
        await MemoryStatusAsync(request, await GetGroupAsync(request, ct), ct);

    private async Task<CommandReply> MemoryStatusAsync(Invocation request, GroupConfig group, CancellationToken ct)
    {
        var globalAi = await request.Config.GetAiConfigAsync(ct) ?? new AiConfig();
        var proactive = (await request.Config.GetProactiveConfigAsync(ct)).WithOverrides(group.ProactiveOverrides);
        return List("本群记忆",
            $"本群使用开关 · {OnOff(MemoryAllowed(group))}",
            $"普通回复可用 · {OnOff(group.IsEnabled && MemoryAllowed(group) && globalAi.GroupMemoryInjectionEnabled)}",
            $"择机判定可用 · {OnOff(ProactiveEnabled(group, proactive) && MemoryAllowed(group) && proactive.MemoryInjectionEnabled)}");
    }

    private static bool MemoryAllowed(GroupConfig group) => group.MemoryInjectionEnabled != false;

    private async Task<CommandReply> SetMemoryUseAsync(Invocation request, CancellationToken ct)
    {
        if (!TryReadSwitch(request.Arguments, out var enabled)) return Usage(request);
        var group = await request.Config.UpdateGroupConfigAsync(request.GroupId, config => config.MemoryInjectionEnabled = enabled, ct);
        return await MemoryStatusAsync(request, group, ct);
    }

    private static async Task<CommandReply> SetStickerCollectionAsync(Invocation request, CancellationToken ct)
    {
        if (!TryReadSwitch(request.Arguments, out var enabled)) return Usage(request);
        await request.Config.UpdateGroupConfigAsync(request.GroupId, group => group.AutoCollectStickers = enabled, ct);
        return Note($"本群自动收集表情已{OnOff(enabled)}。");
    }

    private static async Task<CommandReply> SetStickerRepliesAsync(Invocation request, CancellationToken ct)
    {
        if (!TryReadSwitch(request.Arguments, out var enabled)) return Usage(request);
        await request.Config.UpdateGroupConfigAsync(request.GroupId, group => group.UseStickersInReplies = enabled, ct);
        return Note($"本群回复时发送表情已{OnOff(enabled)}。");
    }

    private static bool TryReadSwitch(string argument, out bool enabled)
    {
        enabled = argument.Equals("on", StringComparison.OrdinalIgnoreCase);
        return enabled || argument.Equals("off", StringComparison.OrdinalIgnoreCase);
    }
}
