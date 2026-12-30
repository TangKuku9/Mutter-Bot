using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Mutter.Core.Interfaces;
using Mutter.Core.Models;
using Mutter.Infrastructure.Data;
using Mutter.Infrastructure.Entities;

namespace Mutter.Infrastructure.Services;

/// <summary>单进程调度。先原子写入时段和下一次时间，提交后才交给有界后台队列。</summary>
public sealed class ScheduledTaskScheduler(IServiceScopeFactory scopes, IConversationWorkQueue queue,
    TimeProvider clock, ILogger<ScheduledTaskScheduler> logger) : BackgroundService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pending = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovered = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
        do
        {
            try
            {
                if (!recovered) { await RecoverAsync(stoppingToken); recovered = true; }
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "定时任务调度异常"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RecoverAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var run in await db.ScheduledRuns.Where(r => r.State == "sending" || r.State == "generating").ToListAsync(ct))
        {
            var reply = await db.OutgoingReplies.AsNoTracking().SingleOrDefaultAsync(r => r.Id == "task-" + run.Id, ct);
            run.State = reply?.State switch
            {
                DeliveryStates.Sent => "sent", DeliveryStates.Failed => "failed", DeliveryStates.Skipped => "skipped",
                null when run.State == "generating" => "interrupted",
                _ => "unknown"
            };
            run.Receipt = reply?.PlatformMessageId;
            run.Detail = run.State == "unknown" ? "发送中断，需核查回执，不自动重发" :
                run.State == "interrupted" ? "生成中断，未发送" : "已从投递记录恢复";
            run.FinishedUtc = now;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        if (await db.ScheduledTasks.AnyAsync(t => t.NextUtc <= now, ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var due = await db.ScheduledTasks.Where(t => t.NextUtc <= now).OrderBy(t => t.NextUtc).Take(64).ToListAsync(ct);
            foreach (var job in due)
            {
                var options = job.Options;
                var slot = job.NextUtc!.Value;
                // 长时间离线后只处理宽限期内最近一次，避免补发一串过时的消息。
                var cursor = now.AddMinutes(-options.GraceMinutes - 1);
                if (slot <= now.AddMinutes(-1))
                {
                    if (cursor < slot) cursor = slot;
                    while (options.NextAfter(cursor) is { } dueSlot && dueSlot <= now && dueSlot > cursor)
                        cursor = slot = dueSlot;
                }
                job.NextUtc = options.NextAfter(now);
                if (!options.Enabled || await db.ScheduledRuns.AnyAsync(r => r.TaskId == job.Id && r.SlotUtc == slot, ct))
                    continue;
                var run = new ScheduledRun { TaskId = job.Id, SlotUtc = slot, Name = options.Name,
                    GroupId = options.GroupId, Revision = job.Revision };
                if (now >= slot.AddMinutes(options.GraceMinutes + 1))
                {
                    run.State = "missed";
                    run.FinishedUtc = now;
                    run.Detail = "已超过执行宽限时间";
                }
                db.ScheduledRuns.Add(run);
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        var waiting = await db.ScheduledRuns.AsNoTracking().Where(r => r.State == "queued")
            .OrderBy(r => r.SlotUtc).Take(64).ToListAsync(ct);
        foreach (var run in waiting)
        {
            if (!_pending.TryAdd(run.Id, 0)) continue;
            var accepted = false;
            try
            {
                accepted = queue.TryEnqueue("scheduled:" + run.GroupId, async token =>
                {
                    try
                    {
                        using var worker = scopes.CreateScope();
                        await worker.ServiceProvider.GetRequiredService<ScheduledTaskRunner>().RunAsync(run.Id, token);
                    }
                    finally { _pending.TryRemove(run.Id, out _); }
                }, background: true, maxQueueAge: TimeSpan.FromMinutes(1),
                onExpired: token => { _pending.TryRemove(run.Id, out _); return Task.CompletedTask; },
                description: "定时任务 · " + run.Name) == EnqueueResult.Accepted;
            }
            finally { if (!accepted) _pending.TryRemove(run.Id, out _); }
            if (!accepted) break; // 仍保留 queued，下一轮重试入队。
        }
    }
}
