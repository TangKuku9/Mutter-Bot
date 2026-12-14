using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Mutter.Core;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Services;

namespace Mutter.Web.Controllers;

[ApiController]
[Route("api/qq")]
public sealed class QqCommunityController(AppDbContext db, QqCommunity qq) : ControllerBase
{
    public sealed record NoticeSettings(bool Enabled, string? Manual);

    [HttpGet("feedback")]
    public async Task<IActionResult> Feedback([FromQuery] string? group, CancellationToken ct)
    {
        var rows = db.QqFeedbacks.AsNoTracking().Where(v => v.GroupId == group && v.Vote != null);
        var latest = await rows.GroupBy(v => v.MessageId).Select(g => new
        {
            MessageId = g.Key, Likes = g.Count(v => v.Vote == "LIKE"), Dislikes = g.Count(v => v.Vote == "UNLIKE"),
            At = g.Max(v => v.At)
        }).OrderByDescending(v => v.At).Take(20).ToListAsync(ct);
        return Ok(new { likes = await rows.CountAsync(v => v.Vote == "LIKE", ct),
            dislikes = await rows.CountAsync(v => v.Vote == "UNLIKE", ct), latest });
    }

    [HttpGet("groups/{group}")]
    public async Task<IActionResult> Group(string group, CancellationToken ct) =>
        Ok(new { state = await qq.StateAsync(group, ct) });

    [HttpPost("groups/{group}/sync")]
    public Task<IActionResult> Sync(string group, CancellationToken ct) => RunAsync(group, async () =>
        Ok(new { warnings = await qq.SyncAsync(group, ct), state = await qq.StateAsync(group, ct) }), ct);

    [HttpPut("groups/{group}/notices")]
    public Task<IActionResult> Notices(string group, NoticeSettings settings, CancellationToken ct) => RunAsync(group, async () =>
    {
        if (settings.Manual?.Length > 1200) return BadRequest(new { error = "群规最多 1200 字" });
        await qq.ConfigureAsync(group, settings.Enabled, settings.Manual, ct);
        return Ok();
    }, ct);

    [HttpGet("groups/{group}/notices")]
    public Task<IActionResult> Preview(string group, CancellationToken ct) => RunAsync(group, async () =>
        Ok(new { text = await qq.NoticesAsync(group, true, ct) }), ct);

    [HttpPost("groups/{group}/panel")]
    public Task<IActionResult> PublishPanel(string group, CancellationToken ct) => RunAsync(group, async () =>
    {
        await qq.PublishAsync(group, ct);
        return Ok();
    }, ct);

    [HttpPost("menu")]
    public Task<IActionResult> PublishMenu(CancellationToken ct) => RunAsync(null, async () =>
    {
        await qq.PublishAsync(null, ct);
        return Ok();
    }, ct);

    [HttpPost("users/{id}/sync")]
    public Task<IActionResult> Profile(string id, CancellationToken ct) => RunAsync(null, async () =>
    {
        if (!await db.PrivateChatConfigs.AnyAsync(p => p.UserId == id, ct)) return NotFound();
        await qq.SyncProfileAsync(id, ct);
        return Ok();
    }, ct);

    private async Task<IActionResult> RunAsync(string? group, Func<Task<IActionResult>> action, CancellationToken ct)
    {
        if (group != null && !await db.KnownGroups.AnyAsync(g => g.GroupOpenId == group, ct)) return NotFound();
        try { return await action(); }
        catch (QqApiException ex) { return BadRequest(new { error = $"QQ 拒绝操作 ({ex.ErrCode})，请核对机器人权限和配置。" }); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("菜单空间不足", StringComparison.Ordinal))
        { return BadRequest(new { error = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(502, new { error = "QQ 请求未确认，请刷新后检查。" }); }
    }
}
