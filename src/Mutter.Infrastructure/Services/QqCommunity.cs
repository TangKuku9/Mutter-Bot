using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mutter.Core;
using Mutter.Core.Models;
using Mutter.Core.Models.QQOfficial;
using Mutter.Infrastructure.Data;

namespace Mutter.Infrastructure.Services;

public sealed class QqCommunity(AppDbContext db, QqBotApiService api, TimeProvider clock,
    ILogger<QqCommunity> logger) : IQqCommunity
{
    internal static string Segment(string id) => id is "" or "." or ".."
        ? throw new ArgumentException("无效的 QQ 标识") : Uri.EscapeDataString(id);

    public Task<QqGroupState?> StateAsync(string group, CancellationToken ct) =>
        db.QqGroups.AsNoTracking().SingleOrDefaultAsync(s => s.Id == group, ct);

    private async Task<QqGroupState> EditAsync(string id, CancellationToken ct) =>
        await db.QqGroups.FindAsync([id], ct) ?? db.QqGroups.Add(new QqGroupState { Id = id }).Entity;

    public async Task ApplyAsync(string type, JsonElement data, CancellationToken ct)
    {
        if (data.Text("group_openid") is not { Length: > 0 } group) return;
        if (type == "GROUP_DEL_ROBOT")
        {
            await db.QqGroups.Where(g => g.Id == group).ExecuteDeleteAsync(ct);
            return;
        }
        var at = data.TryGetProperty("timestamp", out var value) && long.TryParse(value.ToString(), out var seconds)
            ? seconds : clock.GetUtcNow().ToUnixTimeSeconds();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var state = await EditAsync(group, ct);
        state.Apply(type, data, at);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<string[]> SyncAsync(string group, CancellationToken ct)
    {
        var start = clock.GetUtcNow().ToUnixTimeSeconds();
        var notes = new List<string>();
        foreach (var part in new[] { "info", "bot_state" })
        {
            try
            {
                var data = await api.RequestAsync(HttpMethod.Get, $"/v2/groups/{Segment(group)}/{part}", null, ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                db.ChangeTracker.Clear();
                var state = await EditAsync(group, ct);
                if (part == "info")
                {
                    state.Name = data.Text("group_name");
                    if (data.TryGetProperty("group_member_num", out var count) && count.TryGetInt32(out var n))
                        state.MemberCount = n;
                }
                else
                {
                    state.Apply("snapshot", data, start);
                    if (state.ProactiveAt == start && state.Proactive.HasValue)
                    {
                        var month = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM");
                        await db.ActiveMessageQuotas.Where(q => q.Scope == "group" && q.Key == group && q.Month == month)
                            .ExecuteUpdateAsync(set => set.SetProperty(q => q.Rejected, !state.Proactive.Value), ct);
                    }
                }
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (QqApiException ex)
            {
                notes.Add(part + (ex.ErrCode == 11253 ? " 未获 QQ 白名单权限" : $" 查询失败 ({ex.ErrCode})"));
            }
        }
        return notes.ToArray();
    }

    public async Task ConfigureAsync(string group, bool enabled, string? manual, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var state = await EditAsync(group, ct);
        state.UseNotices = enabled;
        state.ManualNotice = manual?.Trim();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<string?> NoticesAsync(string group, bool explicitRequest, CancellationToken ct)
    {
        var state = await StateAsync(group, ct);
        if (state?.UseNotices != true && !explicitRequest) return null;
        var entries = new List<string>();
        if (!string.IsNullOrWhiteSpace(state?.ManualNotice)) entries.Add("管理员补充\n" + state.ManualNotice);
        if (state?.UseNotices == true)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var data = await api.RequestAsync(HttpMethod.Get, $"/v2/groups/{Segment(group)}/announces?limit=10", null, timeout.Token);
                foreach (var item in data.GetProperty("announces").EnumerateArray().Take(10))
                {
                    var date = DateTimeOffset.TryParse(item.Text("publish_time"), out var time)
                        ? time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd") : "日期未知";
                    var kind = item.Text("type") == "instruction" ? "入群须知" : item.Flag("pinned") == true ? "置顶公告" : "公告";
                    var text = item.Text("content");
                    if (!string.IsNullOrWhiteSpace(text)) entries.Add($"{kind} · {date}\n{GroupMessageQuote.Clip(text, 600)}");
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "QQ 群公告读取失败 group={Group}", group);
                entries.Add(ex is QqApiException { ErrCode: 11253 } ? "QQ 公告查询未获白名单权限。" : "暂时无法读取 QQ 公告。");
            }
        }
        if (entries.Count == 0) return explicitRequest ? "暂无可读的公告。群管理面板可以开启同步或填写群规。" : "未取得公告正文。";
        return GroupMessageQuote.Clip(string.Join("\n\n", entries), explicitRequest ? 1700 : 3500);
    }

    public async Task FeedbackAsync(InteractionCreateEvent evt, CancellationToken ct)
    {
        if (evt.Data?.Resolved is not { MessageId: { Length: > 0 } msg, Feedback: "LIKE" or "UNLIKE", Checked: 0 or 1 } vote
            || evt.ActorOpenid is not { Length: > 0 } actor) return;
        var group = evt.GroupOpenid;
        if (!await db.OutgoingReplies.AnyAsync(r => r.PlatformMessageId == msg && r.GroupId == group
            && (group != null || r.PeerUserId == actor), ct)) return;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{group}\n{msg}\n{actor}")));
        var at = DateTimeOffset.TryParse(evt.Timestamp, out var timestamp) ? timestamp.UtcDateTime : clock.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.QqFeedbacks.FindAsync([id], ct) ?? db.QqFeedbacks.Add(new QqFeedback
            { Id = id, MessageId = msg, GroupId = group }).Entity;
        if (at < row.At) return;
        if (vote.Checked == 1 || row.Vote == vote.Feedback)
            row.Vote = vote.Checked == 1 ? vote.Feedback : null;
        row.At = at;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task ProfileAsync(string id, string? name, string? avatar, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) && string.IsNullOrEmpty(avatar)) return;
        var accepted = Uri.TryCreate(avatar, UriKind.Absolute, out var url) && url.Scheme == "https" && url.UserInfo == ""
            && url.IsDefaultPort && url.Host.EndsWith(".qlogo.cn", StringComparison.OrdinalIgnoreCase) ? url.AbsoluteUri : null;
        var nickname = string.IsNullOrWhiteSpace(name) ? null : name;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "QqProfiles" ("Id", "Nickname", "Avatar") VALUES ({id}, {nickname}, {accepted})
            ON CONFLICT ("Id") DO UPDATE SET
                "Nickname" = COALESCE(excluded."Nickname", "Nickname"),
                "Avatar" = COALESCE(excluded."Avatar", "Avatar")
            WHERE (excluded."Nickname" IS NOT NULL AND excluded."Nickname" IS NOT "Nickname")
                OR (excluded."Avatar" IS NOT NULL AND excluded."Avatar" IS NOT "Avatar");
            """, ct);
    }

    public async Task SyncProfileAsync(string id, CancellationToken ct)
    {
        var data = await api.RequestAsync(HttpMethod.Get, $"/v2/users/{Segment(id)}/info", null, ct);
        await ProfileAsync(id, data.Text("username"), data.Text("avatar"), ct);
    }

    private static readonly SemaphoreSlim Publishing = new(1);
    public async Task PublishAsync(string? group, CancellationToken ct)
    {
        await Publishing.WaitAsync(ct);
        try
        {
            if (group is null)
            {
                var menu = await api.RequestAsync(HttpMethod.Get, "/v2/menu", null, ct);
                var items = new List<object>();
                if (menu.TryGetProperty("menu", out var old) && old.ValueKind != JsonValueKind.Null)
                    items.AddRange(old.GetProperty("items").EnumerateArray().Cast<object>());
                foreach (var (name, command) in new[] { ("新对话", "/new"), ("联网搜索", "/search "), ("帮助", "/help") })
                {
                    if (items.OfType<JsonElement>().Any(i => i.Text("send_message")?.Trim() == command.Trim())) continue;
                    items.Add(new { type = "send_message", name, send_message = command });
                }
                if (items.Count > 10) throw new InvalidOperationException("菜单空间不足，请先在 QQ 管理端整理现有菜单。");
                await api.RequestAsync(HttpMethod.Put, "/v2/menu", new { menu = new { items } }, ct);
                return;
            }

            var panel = new
            {
                remark = "Mutter · " + group,
                items = new[] { ("/status", "本群状态"), ("/search", "输入搜索问题"), ("/char current", "当前人设"),
                    ("/notice", "公告与入群须知"), ("/memory status", "记忆状态"), ("/summary", "群聊总结") }
                    .Select(x => new { type = "command", name = x.Item1, desc = x.Item2, only_admin = x.Item1 == "/summary" })
            };
            var state = await StateAsync(group, ct);
            var panelId = state?.PanelId;
            if (panelId is null)
            {
                var list = await api.RequestAsync(HttpMethod.Get, "/v2/panels?scope=group&limit=50", null, ct);
                panelId = list.GetProperty("records").EnumerateArray().FirstOrDefault(r =>
                    r.Text("target_type") == "specific" && r.GetProperty("panel").Text("remark") == panel.remark).Text("panel_id");
            }
            if (panelId is not null)
                await api.RequestAsync(HttpMethod.Put, "/v2/panels/" + Segment(panelId), new { panel }, ct);
            else
            {
                var result = await api.RequestAsync(HttpMethod.Post, "/v2/panels",
                    new { scope = "group", target_type = "specific", group_openids = new[] { group }, panel }, ct);
                panelId = result.GetProperty("panel_id").GetString();
            }
            (await EditAsync(group, ct)).PanelId = panelId;
            await db.SaveChangesAsync(ct);
        }
        finally { Publishing.Release(); }
    }
}
