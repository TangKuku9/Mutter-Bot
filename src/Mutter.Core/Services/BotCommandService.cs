using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;

namespace Mutter.Core.Services;

internal sealed record CommandReply(string Text, string Markdown, AiChatResponse? Ai = null, string? OperationId = null, bool MentionAll = false);

public sealed partial class BotCommandService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<BotCommandService> _logger;
    private readonly Command[] _commands;

    [Flags]
    private enum ChatScope { Group = 1, Private = 2, Both = Group | Private }

    private sealed record Command(string Path, string? Parameters, string Description, ChatScope Scope, bool AdminOnly,
        Func<Invocation, CancellationToken, Task<CommandReply>> Run)
    {
        public string Root { get; } = Path.Split(' ', 2)[0];
        public string Usage => Parameters is null ? Path : $"{Path} {Parameters}";
    }

    private readonly record struct Invocation(ChatMessage Message, string? Role, bool IsAdmin, ChatScope Scope,
        IServiceProvider Services, string Arguments = "", string Usage = "")
    {
        public IConfigRepository Config => Services.GetRequiredService<IConfigRepository>();
        public string GroupId => Message.GroupId!;
    }

    public BotCommandService(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<BotCommandService> logger)
    {
        _scopeFactory = scopeFactory;
        _clock = clock;
        _logger = logger;

        _commands =
        [
            new("/help", null, "查看可用指令", ChatScope.Both, false, (request, _) => Task.FromResult(Help(request))),
            new("/whoami", null, "查看 Mutter 识别到的身份", ChatScope.Both, false, (request, _) => Task.FromResult(WhoAmI(request))),
            new("/status", null, "查看本群的生效设置", ChatScope.Group, false, GroupStatusAsync),
            new("/status", null, "查看机器人运行状态和用量", ChatScope.Private, true, PrivateStatusAsync),
            new("/groups", null, "查看已知群及群 OpenID", ChatScope.Private, true, GroupListAsync),
            new("/group on", "<群 OpenID>", "启用指定群", ChatScope.Private, true, (request, ct) => ToggleGroupAsync(request, true, ct)),
            new("/group off", "<群 OpenID>", "停用指定群", ChatScope.Private, true, (request, ct) => ToggleGroupAsync(request, false, ct)),
            new("/private on", "<用户 OpenID>", "允许指定用户私聊", ChatScope.Private, true, (request, ct) => TogglePrivateAsync(request, true, ct)),
            new("/private off", "<用户 OpenID>", "关闭指定用户的私聊", ChatScope.Private, true, (request, ct) => TogglePrivateAsync(request, false, ct)),
            new("/char list", null, "列出可选人设", ChatScope.Both, true, CharacterListAsync),
            new("/char current", null, "查看本群生效人设", ChatScope.Group, false, CurrentCharacterAsync),
            new("/char set", "<名称>", "切换本群人设", ChatScope.Group, true, SetCharacterAsync),
            new("/char reset", null, "恢复使用全局人设", ChatScope.Group, true, ResetCharacterAsync),
            new("/proactive status", null, "查看择机发言开关和静默时段", ChatScope.Group, false, ProactiveStatusAsync),
            new("/proactive on", null, "允许本群择机发言", ChatScope.Group, true, (request, ct) => ToggleProactiveAsync(request, true, ct)),
            new("/proactive off", null, "关闭本群择机发言", ChatScope.Group, true, (request, ct) => ToggleProactiveAsync(request, false, ct)),
            new("/proactive pause", "<时长，如 30m 或 2h>", "临时暂停本群择机发言", ChatScope.Group, true, PauseAsync),
            new("/proactive resume", null, "提前结束本群临时暂停", ChatScope.Group, true, ResumeAsync),
            new("/proactive quiet", "<起始小时> <结束小时>", "设置北京时间静默时段", ChatScope.Group, true, SetQuietHoursAsync),
            new("/group mode", "<at/observe>", "切换本群普通消息的记录模式", ChatScope.Group, true, SetGroupModeAsync),
            new("/memory status", null, "查看本群记忆使用状态", ChatScope.Group, false, MemoryStatusAsync),
            new("/memory use", "<on/off>", "切换本群记忆使用开关", ChatScope.Group, true, SetMemoryUseAsync),
            new("/sticker collect", "<on/off>", "切换本群表情自动收集", ChatScope.Group, true, SetStickerCollectionAsync),
            new("/sticker reply", "<on/off>", "切换本群回复使用表情", ChatScope.Group, true, SetStickerRepliesAsync),
            new("/notice", null, "查看本群公告与入群须知", ChatScope.Group, false, NoticeAsync),
            new("/announce", "确认 <正文>", "通知全体成员（每天一次）", ChatScope.Group, true, AnnounceAsync),
            new("/summary", "[条数]", "总结本群已记录的消息（默认 30 条）", ChatScope.Group, true, SummarizeAsync),
            new("/search", "<问题>", "使用已配置的联网搜索回答问题", ChatScope.Both, false, SearchAsync),
            new("/new", null, "开启一轮新的私聊上下文", ChatScope.Private, false, StartPrivateConversationAsync)
        ];
    }

    private static bool LooksLikeCommand(string text) => text.AsSpan().TrimStart().StartsWith("/", StringComparison.Ordinal);
    private static bool IsGroupAdmin(string? role) => role is "owner" or "admin";

    public bool IsRegistered(string text)
    {
        if (!LooksLikeCommand(text)) return false;
        var root = Split(text, 2)[0];
        return _commands.Any(command => command.Root.Equals(root, StringComparison.OrdinalIgnoreCase));
    }

    internal bool ShouldHandleGroup(string text, string? role) =>
        IsRegistered(text) || (IsGroupAdmin(role) && LooksLikeCommand(text));

    internal async Task<bool> ShouldHandlePrivateAsync(string text, string senderId, CancellationToken ct)
    {
        if (!LooksLikeCommand(text)) return false;
        if (IsRegistered(text)) return true;

        using var scope = _scopeFactory.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IConfigRepository>().IsPrivateChatAdminAsync(senderId, ct);
    }

    internal async Task<CommandReply> ExecuteAsync(ChatMessage message, string? role, CancellationToken ct)
    {
        var parts = Split(message.PlainText, 2);
        var root = parts[0].ToLowerInvariant();
        var arguments = parts.Length == 2 ? parts[1] : string.Empty;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var scene = message.GroupId is null ? ChatScope.Private : ChatScope.Group;
            var isAdmin = scene == ChatScope.Group ? IsGroupAdmin(role)
                : await scope.ServiceProvider.GetRequiredService<IConfigRepository>().IsPrivateChatAdminAsync(message.UserId, ct);
            var request = new Invocation(message, role, isAdmin, scene, scope.ServiceProvider);
            var matches = _commands.Where(command => command.Root == root && (command.Scope & scene) != 0).ToArray();
            if (matches.Length == 0)
            {
                var knownRoot = _commands.Any(command => command.Root == root);
                return Note(knownRoot ? "当前聊天场景没有这条指令。发送 /help 查看可用指令。"
                    : "未知指令。发送 /help 查看可用指令。");
            }

            var command = matches.FirstOrDefault(item => item.Path == root);
            if (command is null)
            {
                var subcommand = Split(arguments, 2);
                if (subcommand.Length > 0)
                {
                    var path = $"{root} {subcommand[0]}";
                    command = matches.FirstOrDefault(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                    if (command is null && _commands.Any(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                        return Note("当前聊天场景没有这条指令。发送 /help 查看可用指令。");
                }
                if (command is null)
                    return matches.Any(item => CanRun(item, request)) ? Help(request, matches) : PermissionRequired(scene);
                arguments = subcommand.Length == 2 ? subcommand[1] : string.Empty;
            }

            if (!CanRun(command, request)) return PermissionRequired(scene);
            request = request with { Arguments = arguments, Usage = command.Usage };
            if (command.Parameters is null && arguments.Length > 0) return Usage(request);

            return await command.Run(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return Note("指令处理超时，请稍后再试。");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Chat command {Command} failed in {ChatType}", root, message.ChatType);
            return Note("指令执行失败，请稍后再试。");
        }
    }

    private CommandReply Help(Invocation request, IEnumerable<Command>? commands = null)
    {
        var items = (commands ?? _commands).Where(command => CanRun(command, request) && (command.Scope & request.Scope) != 0).ToArray();
        const string title = "可用指令";
        return new CommandReply(
            title + "\n" + string.Join("\n", items.Select(command => $"{command.Usage}  {command.Description}")),
            $"**{title}**\n\n" + string.Join("\n", items.Select(command => $"- `{command.Usage}` · {command.Description}")));
    }

    private static bool CanRun(Command command, Invocation request) => !command.AdminOnly || request.IsAdmin;

    private static CommandReply WhoAmI(Invocation request)
    {
        if (request.Scope == ChatScope.Private)
            return List("当前身份", $"私聊身份 · {(request.IsAdmin ? "私聊管理员" : "普通用户")}",
                $"用户 OpenID · {request.Message.UserId}");
        var role = request.Role switch
        {
            "owner" => "群主",
            "admin" => "群管理员",
            "member" => "普通成员",
            _ => "普通成员（QQ 未提供可识别的群角色）"
        };
        return List("当前身份", $"群聊身份 · {role}");
    }

    private async Task<CommandReply> PrivateStatusAsync(Invocation request, CancellationToken ct)
    {
        var messages = request.Services.GetRequiredService<IMessageRepository>();
        using var process = Process.GetCurrentProcess();
        var uptime = _clock.GetUtcNow().UtcDateTime - process.StartTime.ToUniversalTime();
        var today = _clock.GetUtcNow().ToOffset(TimeSpan.FromHours(8)).Date.AddHours(-8);
        return List("Mutter 运行状态",
            $"运行时长 · {(int)uptime.TotalHours} 小时 {uptime.Minutes} 分钟",
            $"消息总数 · {await messages.CountMessagesAsync(null, ct)}",
            $"今日消息 · {await messages.CountMessagesAsync(DateTime.SpecifyKind(today, DateTimeKind.Utc), ct)}",
            $"AI 调用 · {await messages.CountAiCallsAsync(ct)}",
            $"已知 Token · {await messages.SumTokensAsync(ct)}");
    }

    private static async Task<CommandReply> GroupListAsync(Invocation request, CancellationToken ct)
    {
        var groups = await request.Config.GetKnownGroupsAsync(ct);
        if (groups.Count == 0) return Note("当前没有已知群。");
        var enabled = (await request.Config.GetAllGroupConfigsAsync(ct)).Where(group => group.IsEnabled)
            .Select(group => group.GroupId).ToHashSet(StringComparer.Ordinal);
        return List("已知群", groups.Select(group =>
            $"{group.GroupName} · {OnOff(enabled.Contains(group.GroupId))} · {group.GroupId}").ToArray());
    }

    private static async Task<CommandReply> ToggleGroupAsync(Invocation request, bool enabled, CancellationToken ct)
    {
        if (Split(request.Arguments, 2) is not [var groupId]) return Usage(request);
        await request.Config.UpdateGroupConfigAsync(groupId, group => group.IsEnabled = enabled, ct);
        return Note($"群 {groupId} 已{OnOff(enabled)}。");
    }

    private static async Task<CommandReply> TogglePrivateAsync(Invocation request, bool enabled, CancellationToken ct)
    {
        if (Split(request.Arguments, 2) is not [var userId]) return Usage(request);
        if (!enabled && userId == request.Message.UserId) return Note("这条指令只能关闭其他用户的私聊。");
        await request.Config.SetPrivateChatEnabledAsync(userId, enabled, ct);
        return Note($"用户 {userId} 的私聊已{OnOff(enabled)}。");
    }

    private static string[] Split(string text, int count) =>
        text.Split((char[]?)null, count, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static CommandReply PermissionRequired(ChatScope scope) => Note(scope == ChatScope.Group
        ? "此指令需要群主或群管理员权限。发送 /whoami 可查看当前身份。"
        : "此指令需要 Mutter 私聊管理员权限。发送 /whoami 可查看当前身份。");

    private static CommandReply Usage(Invocation request) =>
        new($"用法 · {request.Usage}", $"**用法** · `{request.Usage}`");

    private static CommandReply Note(string text) => new(text, EscapeMarkdown(text));

    private static CommandReply List(string title, params string[] lines) =>
        new(title + "\n" + string.Join("\n", lines),
            $"**{EscapeMarkdown(title)}**\n\n" + string.Join("\n", lines.Select(line => "- " + EscapeMarkdown(line.ReplaceLineEndings(" ")))));

    private static string OnOff(bool enabled) => enabled ? "开启" : "关闭";

    private static string EscapeMarkdown(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            switch (character)
            {
                case '&': escaped.Append("&amp;"); break;
                case '<': escaped.Append("&lt;"); break;
                case '>': escaped.Append("&gt;"); break;
                case '\\' or '*' or '_' or '`' or '[' or ']' or '~' or '|':
                    escaped.Append('\\').Append(character);
                    break;
                default: escaped.Append(character); break;
            }
        }
        return escaped.ToString();
    }
}
