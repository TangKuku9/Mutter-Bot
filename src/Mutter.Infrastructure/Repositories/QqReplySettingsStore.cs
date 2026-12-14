using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mutter.Core.Configuration;
using Mutter.Core.Services;
using Mutter.Infrastructure.Data;

namespace Mutter.Infrastructure.Repositories;

public sealed class QqReplySettingsStore(IServiceScopeFactory scopes, RichUiCapability richUi) : IHostedService, IDisposable
{
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly QqReplySettings _defaults = QqReplySettings.From(richUi.Options);
    private volatile QqReplySettings? _saved;

    public QqReplySettings Current => _saved ?? _defaults;
    public bool HasOverride => _saved is not null;
    public bool RestartRequired => Current.InteractionIntent != richUi.Options.InteractionIntent;

    public async Task StartAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var json = await db.Database.SqlQueryRaw<string>(
            """SELECT "SettingsJson" AS "Value" FROM "QqReplySettings" WHERE "Id" = 1""").SingleOrDefaultAsync(ct);
        _saved = json is null ? null : JsonSerializer.Deserialize<QqReplySettings>(json);
        richUi.SetReplySettings(Current);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task SaveAsync(QqReplySettings? settings, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (settings is null)
                await db.Database.ExecuteSqlRawAsync("""DELETE FROM "QqReplySettings" WHERE "Id" = 1""", ct);
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "QqReplySettings" ("Id", "SettingsJson") VALUES (1, {JsonSerializer.Serialize(settings)})
                    ON CONFLICT ("Id") DO UPDATE SET "SettingsJson" = excluded."SettingsJson";
                    """, ct);

            // 不在网关连接期间更换订阅，避免回调按钮提前生效或强制断线。
            richUi.SetReplySettings((settings ?? _defaults) with { InteractionIntent = richUi.Options.InteractionIntent });
            _saved = settings;
        }
        finally { _writes.Release(); }
    }

    public void Dispose() => _writes.Dispose();
}
