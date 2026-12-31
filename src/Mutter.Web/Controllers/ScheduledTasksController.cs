using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Mutter.Core.Models.Config;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;
using Mutter.Infrastructure.Services;

namespace Mutter.Web.Controllers;

[ApiController]
[Route("api/scheduled-tasks")]
public sealed class ScheduledTasksController(AppDbContext db, ScheduledTaskRunner runner, TimeProvider clock) : ControllerBase
{
    private static object ViewOf(ScheduledTaskEntity task) => new
    {
        task.Id, task.Revision, task.Options,
        NextUtc = task.NextUtc is { } next ? DateTime.SpecifyKind(next, DateTimeKind.Utc) : (DateTime?)null
    };

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var tasks = await db.ScheduledTasks.AsNoTracking().OrderBy(t => t.NextUtc == null).ThenBy(t => t.NextUtc).ToListAsync(ct);
        var latest = await db.ScheduledRuns.AsNoTracking().GroupBy(r => r.TaskId)
            .Select(g => g.OrderByDescending(r => r.SlotUtc).Select(r => new { r.TaskId, r.State, r.SlotUtc, r.Detail }).First())
            .ToListAsync(ct);
        var templates = await db.ScheduledTaskTemplates.AsNoTracking().OrderByDescending(t => t.UpdatedUtc).ToListAsync(ct);
        return Ok(new { Tasks = tasks.Select(ViewOf), Latest = latest, Templates = templates.Select(TemplateView) });
    }

    [HttpGet("summary")]
    public async Task<IActionResult> Summary(CancellationToken ct)
    {
        var next = await db.ScheduledTasks.AsNoTracking().Where(t => t.NextUtc != null)
            .OrderBy(t => t.NextUtc).FirstOrDefaultAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-1);
        var issues = await db.ScheduledRuns.AsNoTracking().CountAsync(r => r.SlotUtc >= since &&
            (r.State == "failed" || r.State == "unknown" || r.State == "missed" || r.State == "interrupted"), ct);
        return Ok(new { Name = next?.Options.Name, NextUtc = next?.NextUtc, Issues = issues });
    }

    [HttpGet("runs")]
    public async Task<IActionResult> Runs(string? taskId, string? groupId, CancellationToken ct, string? runId = null)
    {
        var rows = db.ScheduledRuns.AsNoTracking();
        if (!string.IsNullOrEmpty(runId)) rows = rows.Where(r => r.Id == runId);
        if (!string.IsNullOrEmpty(taskId)) rows = rows.Where(r => r.TaskId == taskId);
        if (!string.IsNullOrEmpty(groupId)) rows = rows.Where(r => r.GroupId == groupId);
        return Ok(await rows.OrderByDescending(r => r.SlotUtc).Take(50).ToListAsync(ct));
    }

    public sealed record Edit(ScheduledTaskOptions Options, long Revision = 0);

    private static object TemplateView(ScheduledTaskTemplate template) =>
        new { template.Id, template.Revision, template.Options };

    [HttpPost("templates")]
    public Task<IActionResult> CreateTemplate(Edit edit, CancellationToken ct) => SaveTemplate(null, edit, ct);

    [HttpPut("templates/{id}")]
    public Task<IActionResult> UpdateTemplate(string id, Edit edit, CancellationToken ct) => SaveTemplate(id, edit, ct);

    private async Task<IActionResult> SaveTemplate(string? id, Edit edit, CancellationToken ct)
    {
        var options = edit.Options;
        if (options.Error(forTemplate: true) is { } error) return BadRequest(new { error });
        var template = id == null ? new ScheduledTaskTemplate() : await db.ScheduledTaskTemplates.FindAsync([id], ct);
        if (template == null) return NotFound(new { error = "模板已被删除" });
        if (template.Revision != edit.Revision) return Conflict(new { error = "模板已修改，请刷新后重试" });
        template.Options = options with { Name = options.Name.Trim(), Times = options.Times.Distinct().Order().ToArray() };
        template.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
        template.Revision++;
        if (id == null) db.ScheduledTaskTemplates.Add(template);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { error = "模板已更改，请刷新后重试" }); }
        return Ok(TemplateView(template));
    }

    [HttpDelete("templates/{id}")]
    public async Task<IActionResult> DeleteTemplate(string id, [FromQuery] long revision, CancellationToken ct)
    {
        var deleted = await db.ScheduledTaskTemplates.Where(t => t.Id == id && t.Revision == revision).ExecuteDeleteAsync(ct);
        return deleted == 1 ? NoContent() : Conflict(new { error = "模板已更改，请刷新后确认" });
    }

    [HttpPost]
    public Task<IActionResult> Create(Edit edit, CancellationToken ct) => Save(null, edit, ct);

    [HttpPut("{id}")]
    public Task<IActionResult> Update(string id, Edit edit, CancellationToken ct) => Save(id, edit, ct);

    private async Task<IActionResult> Save(string? id, Edit edit, CancellationToken ct)
    {
        var options = edit.Options;
        if (options.Error() is { } error) return BadRequest(new { error });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var task = id == null ? new ScheduledTaskEntity() : await db.ScheduledTasks.FindAsync([id], ct);
        if (task == null) return NotFound(new { error = "任务已被删除" });
        if (task.Revision != edit.Revision) return Conflict(new { error = "任务已修改，请刷新后重试" });
        if (options.Enabled || id == null)
        {
            if (!await db.KnownGroups.AnyAsync(g => g.GroupOpenId == options.GroupId, ct))
                return BadRequest(new { error = "请选择已加入的群" });
        }
        if (options.Kind == "text") options = options with { ModelName = "", ProviderConnectionId = "" };
        else if (options.Enabled || options.ProviderConnectionId.Length > 0)
        {
            try { await runner.ResolveModelAsync(options, ct); }
            catch (ScheduledTaskError ex)
            {
                // 连接失效或联网关闭时仍允许停用已有任务。
                if (options.Enabled || id == null || task.Options.ProviderConnectionId != options.ProviderConnectionId
                    || task.Options.ModelName != options.ModelName) return BadRequest(new { error = ex.Message });
            }
        }
        task.NextUtc = options.Enabled ? options.NextAfter(clock.GetUtcNow().UtcDateTime) : null;
        if (options.Enabled && task.NextUtc == null) return BadRequest(new { error = "请选择未来的执行时间" });
        task.Options = options with { Times = options.Times.Distinct().Order().ToArray() };
        task.Revision++;
        if (id == null) db.ScheduledTasks.Add(task);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(ViewOf(task));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, [FromQuery] long revision, CancellationToken ct)
    {
        var deleted = await db.ScheduledTasks.Where(t => t.Id == id && t.Revision == revision).ExecuteDeleteAsync(ct);
        return deleted == 1 ? NoContent() : Conflict(new { error = "任务已更改，请刷新后确认" });
    }

    [HttpPost("preview")]
    public async Task<IActionResult> Preview(ScheduledTaskOptions options, CancellationToken ct)
    {
        if (options.Error() is { } error) return BadRequest(new { error });
        if (!await db.KnownGroups.AnyAsync(g => g.GroupOpenId == options.GroupId, ct))
            return BadRequest(new { error = "请选择已加入的群" });
        var run = new ScheduledRun { SlotUtc = clock.GetUtcNow().UtcDateTime, GroupId = options.GroupId };
        try { await runner.GenerateAsync(options, run, true, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return BadRequest(new { error = ScheduledTaskRunner.Failure(ex) });
        }
        return Ok(new { run.Content, run.Sources, run.Model, run.PromptTokens, run.CompletionTokens, run.Detail });
    }
}
