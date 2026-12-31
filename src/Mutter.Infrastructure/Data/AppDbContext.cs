using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mutter.Core.Models;
using Mutter.Core.Models.QQOfficial;
using Mutter.Infrastructure.Entities;

namespace Mutter.Infrastructure.Data;

public class AppDbContext : DbContext
{
    private readonly ILogger? _logger;
    public AppDbContext() { }
    public AppDbContext(DbContextOptions<AppDbContext> options, ILogger<AppDbContext>? logger = null) : base(options)
    {
        _logger = logger;
    }
    public DbSet<PrivateChatPolicy> PrivateChatPolicies => Set<PrivateChatPolicy>();
    public IQueryable<KnownGroupEntity> DisplayGroups =>
        from g in KnownGroups.AsNoTracking()
        join qq in QqGroups on g.GroupOpenId equals qq.Id into states
        from state in states.DefaultIfEmpty()
        select new KnownGroupEntity { GroupOpenId = g.GroupOpenId, Name = g.Name ?? state.Name, AddedAt = g.AddedAt };

    public DbSet<QqGroupState> QqGroups => Set<QqGroupState>();
    public DbSet<QqFeedback> QqFeedbacks => Set<QqFeedback>();
    public DbSet<QqProfile> QqProfiles => Set<QqProfile>();
    public DbSet<ScheduledTaskEntity> ScheduledTasks => Set<ScheduledTaskEntity>();
    public DbSet<ScheduledTaskTemplate> ScheduledTaskTemplates => Set<ScheduledTaskTemplate>();
    public DbSet<ScheduledRun> ScheduledRuns => Set<ScheduledRun>();
    public DbSet<OutgoingReply> OutgoingReplies => Set<OutgoingReply>();
    public DbSet<AiCallRecord> AiCallRecords => Set<AiCallRecord>();
    public DbSet<AiUsageArchiveEntity> AiUsageArchives => Set<AiUsageArchiveEntity>();
    public DbSet<ActiveMessageAttempt> ActiveMessageAttempts => Set<ActiveMessageAttempt>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<GroupInfo> GroupInfos => Set<GroupInfo>();
    public DbSet<GroupConfigEntity> GroupConfigs => Set<GroupConfigEntity>();
    public DbSet<GroupMarkdownSettingsEntity> GroupMarkdownSettings => Set<GroupMarkdownSettingsEntity>();
    public DbSet<StickerAssetEntity> StickerAssets => Set<StickerAssetEntity>();
    public DbSet<GroupStickerEntity> GroupStickers => Set<GroupStickerEntity>();
    public DbSet<QqStickerMaterialEntity> QqStickerMaterials => Set<QqStickerMaterialEntity>();
    public DbSet<AiConfigEntity> AiConfigs => Set<AiConfigEntity>();
    public DbSet<AiProviderConnectionEntity> AiProviderConnections => Set<AiProviderConnectionEntity>();
    public DbSet<PrivateChatConfigEntity> PrivateChatConfigs => Set<PrivateChatConfigEntity>();
    public DbSet<PrivateConversationBoundary> PrivateConversationBoundaries => Set<PrivateConversationBoundary>();
    public DbSet<KnownGroupEntity> KnownGroups => Set<KnownGroupEntity>();
    public DbSet<KnownUserEntity> KnownUsers => Set<KnownUserEntity>();
    public DbSet<ActiveMessageQuotaEntity> ActiveMessageQuotas => Set<ActiveMessageQuotaEntity>();
    public DbSet<CustomCharacterEntity> CustomCharacters => Set<CustomCharacterEntity>();
    public DbSet<AiConfigPresetEntity> AiPresets => Set<AiConfigPresetEntity>();
    public DbSet<ProactiveChatConfigEntity> ProactiveChatConfigs => Set<ProactiveChatConfigEntity>();
    public DbSet<ProactivePresetEntity> ProactivePresets => Set<ProactivePresetEntity>();
    public DbSet<ProactiveChatLogEntity> ProactiveChatLogs => Set<ProactiveChatLogEntity>();
    public DbSet<GroupMemoryEntity> GroupMemories => Set<GroupMemoryEntity>();
    public DbSet<GroupMemoryItemEntity> GroupMemoryItems => Set<GroupMemoryItemEntity>();
    public DbSet<GroupMemoryLearningStateEntity> GroupMemoryLearningStates => Set<GroupMemoryLearningStateEntity>();

    // 修仙RPG 的 5 张表（PlayerProfiles / GroupWorlds / PlayerInventories /
    // GameCooldowns / CultivationEventLogs）保留建表语句与补列迁移，但不再建实体：
    // 功能已拆到 xianxia 分支，主分支只保证已有部署的库结构不被破坏、数据不丢。
    // 将来若在修仙分支继续迭代，这里的 DDL 需要与那边的实体保持同步。

    protected override void OnConfiguring(DbContextOptionsBuilder options)
    {
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mutter-bot.db");
        if (!options.IsConfigured) options.UseSqlite($"Data Source={dbPath}");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GroupMemoryItemEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.GroupId, x.ExpiresAt });
        });
        modelBuilder.Entity<GroupMemoryLearningStateEntity>(e =>
        {
            e.HasKey(x => x.GroupId);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => x.Enabled);
        });
        modelBuilder.Entity<AiProviderConnectionEntity>(e =>
        {
            e.HasKey(c => c.Id);
            // UpdatedAt 每次保存都会刷新，用它做乐观并发令牌：两个会话同时编辑连接时，
            // 后提交者会拿到 DbUpdateConcurrencyException 而不是静默覆盖对方的密钥/模型。
            e.Property(c => c.UpdatedAt).IsConcurrencyToken();
        });
        modelBuilder.Entity<AiCallRecord>(e =>
        {
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.StartedAt);
            e.HasIndex(r => r.OperationId);
            e.HasIndex(r => new { r.GroupId, r.StartedAt });
        });
        modelBuilder.Entity<AiConfigEntity>().Property(a => a.EditRevision).HasDefaultValue(0L);
        modelBuilder.Entity<ScheduledTaskEntity>().HasIndex(t => t.NextUtc);
        modelBuilder.Entity<ScheduledRun>().HasIndex(t => new { t.TaskId, t.SlotUtc }).IsUnique();
        modelBuilder.Entity<ScheduledRun>().HasIndex(t => t.SlotUtc);
        modelBuilder.Entity<ScheduledRun>().HasIndex(t => new { t.State, t.SlotUtc });
        modelBuilder.Entity<OutgoingReply>(e =>
        {
            e.HasKey(r => r.Id);
            e.HasIndex(r => new { r.IsProactive, r.GroupId, r.CreatedAt });
            e.HasIndex(r => new { r.PlatformMessageId, r.GroupId });
            e.HasIndex(r => new { r.GroupId, r.ReplyToMessageId });
        });
        modelBuilder.Entity<ActiveMessageAttempt>(e =>
        {
            e.HasKey(r => r.Id);
            e.HasIndex(r => new { r.Scope, r.Key, r.AttemptedAt });
            e.HasIndex(r => r.AttemptedAt);
        });
        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ChatType, x.GroupId, x.CreatedAt });
            e.Property(x => x.IsCommand).HasDefaultValue(false);
            e.HasIndex(x => new { x.ChatType, x.UserId, x.CreatedAt });
            e.HasIndex(x => x.MessageId).IsUnique().HasFilter("\"MessageId\" <> ''");
            e.HasIndex(x => new { x.GroupId, x.QqMessageIndex }).HasFilter("\"QqMessageIndex\" IS NOT NULL");
            e.HasIndex(x => new { x.GroupId, x.UserId, x.CreatedAt, x.Id })
                .HasFilter("\"ChatType\" = 0 AND NOT \"IsBotMessage\"");
            // 留痕去重只需发送标识及消息分类，不应逐条回表读取原始消息大字段。
            e.HasIndex(x => new { x.MessageId, x.GroupId, x.ChatType, x.Id, x.IsBotMessage, x.IsProactive })
                .HasDatabaseName("IX_ChatMessages_Timeline_Link")
                .HasFilter("\"IsBotMessage\" AND \"IsProactive\" AND \"MessageId\" <> ''");
            // 来源筛选与时间排序一起走覆盖索引，避免 SQLite 为了 Id 快照改扫整个群。
            // 这组来源部分索引只收录对应消息类型，每条消息至多进入全局、单群各一份。
            foreach (var (name, filter) in new[]
            {
                ("Observe", "\"ChatType\" = 0 AND NOT \"IsBotMessage\" AND NOT \"HasAtBot\""),
                ("At", "\"ChatType\" = 0 AND NOT \"IsBotMessage\" AND \"HasAtBot\""),
                ("Bot", "\"IsBotMessage\" AND NOT \"IsProactive\""),
                ("Proactive", "\"IsBotMessage\" AND \"IsProactive\"")
            })
            {
                // SQLite 不把 WHERE 布尔列视作等值约束，故把来源放入部分索引条件，
                // 排序键前只保留真正的等值列；否则仍会退化成全群临时排序。
                if (name is "Observe" or "At")
                    e.HasIndex(x => new { x.ChatType, x.CreatedAt, x.Id, x.IsBotMessage, x.HasAtBot, x.IsProactive },
                        $"IX_ChatMessages_Timeline_{name}").HasFilter(filter);
                else
                    e.HasIndex(x => new { x.CreatedAt, x.Id, x.ChatType, x.IsBotMessage, x.HasAtBot, x.IsProactive },
                        $"IX_ChatMessages_Timeline_{name}").HasFilter(filter);
                e.HasIndex(x => new { x.ChatType, x.GroupId, x.CreatedAt, x.Id, x.IsBotMessage, x.HasAtBot, x.IsProactive },
                    $"IX_ChatMessages_Timeline_Group{name}")
                    .HasFilter(filter);
            }
        });

        modelBuilder.Entity<GroupInfo>(e =>
        {
            e.HasKey(x => x.GroupId);
        });

        modelBuilder.Entity<GroupConfigEntity>(e =>
        {
            e.HasKey(x => x.GroupId);
        });

        modelBuilder.Entity<StickerAssetEntity>().HasKey(x => x.Hash);
        modelBuilder.Entity<GroupStickerEntity>(e =>
        {
            e.HasKey(x => new { x.GroupId, x.Hash });
            e.HasOne<StickerAssetEntity>().WithMany().HasForeignKey(x => x.Hash).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<QqStickerMaterialEntity>().HasKey(x => new { x.AppId, x.Hash });

        modelBuilder.Entity<AiConfigEntity>(e =>
        {
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<PrivateChatConfigEntity>(e =>
        {
            e.HasKey(x => x.UserId);
        });
        modelBuilder.Entity<PrivateConversationBoundary>().HasKey(x => x.UserId);

        modelBuilder.Entity<KnownGroupEntity>(e =>
        {
            e.HasKey(x => x.GroupOpenId);
        });

        modelBuilder.Entity<KnownUserEntity>(e =>
        {
            e.HasKey(x => x.UserOpenId);
        });

        modelBuilder.Entity<ActiveMessageQuotaEntity>(e =>
        {
            e.HasKey(x => new { x.Key, x.Scope, x.Month });
        });

        modelBuilder.Entity<CustomCharacterEntity>(e =>
        {
            e.HasKey(x => x.Name);
        });

        modelBuilder.Entity<AiConfigPresetEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<ProactiveChatConfigEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.DecisionPath).HasDefaultValue("llm");
            e.Property(x => x.DecisionThreshold).HasDefaultValue(0.5);
            e.Property(x => x.DecisionModelJson).HasDefaultValue("");
        });

        modelBuilder.Entity<ProactivePresetEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).UseCollation("NOCASE").IsRequired();
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<ProactiveChatLogEntity>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.DecisionSource).HasDefaultValue("llm_judge");
            e.Property(x => x.DecisionPromptTokens).HasDefaultValue(0);
            e.Property(x => x.DecisionCompletionTokens).HasDefaultValue(0);
            e.HasIndex(x => x.EvaluatedAt);
            e.HasIndex(x => new { x.GroupId, x.EvaluatedAt });
            e.HasIndex(x => new { x.SentMessageId, x.GroupId });
            e.HasIndex(x => new { x.EvaluatedAt, x.Id, x.GroupId, x.SentMessageId })
                .HasDatabaseName("IX_ProactiveChatLogs_Timeline");
            e.HasIndex(x => new { x.GroupId, x.EvaluatedAt, x.Id, x.SentMessageId })
                .HasDatabaseName("IX_ProactiveChatLogs_Timeline_Group");
        });

        modelBuilder.Entity<GroupMemoryEntity>(e =>
        {
            e.HasKey(x => x.GroupId);
            e.Property(x => x.Summary).IsRequired();
            e.HasIndex(x => x.UpdatedAt);
        });
    }

    public async Task EnsureSchemaUpgradedAsync(CancellationToken ct = default)
    {
        await EnsureRuntimeSchemaAsync(ct);
        // 不扫描或总结已有聊天，不创建开启状态；旧端升级保持零学习调用。
        // 注意：ExecuteSqlRawAsync 把 SQL 当复合格式字符串，DEFAULT '{{}}' 落库后才是 '{}'。
        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "GroupMemoryItems" (
                "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, "GroupId" TEXT NOT NULL,
                "SubjectUserId" TEXT NULL, "Content" TEXT NOT NULL, "TagsJson" TEXT NOT NULL,
                "SourceRowIdsJson" TEXT NOT NULL, "FirstSeenAt" TEXT NOT NULL, "LastSeenAt" TEXT NOT NULL,
                "LastSourceRowId" INTEGER NOT NULL, "ExpiresAt" TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS "IX_GroupMemoryItems_GroupId_ExpiresAt" ON "GroupMemoryItems" ("GroupId", "ExpiresAt");
            CREATE TABLE IF NOT EXISTS "GroupMemoryLearningStates" (
                "GroupId" TEXT NOT NULL PRIMARY KEY, "Enabled" INTEGER NOT NULL DEFAULT 0,
                "ConfigJson" TEXT NOT NULL DEFAULT '{{}}', "Revision" INTEGER NOT NULL DEFAULT 0,
                "LastProcessedRowId" INTEGER NOT NULL DEFAULT 0, "LastCompletedAt" TEXT NOT NULL,
                "LastScheduleCheckAt" TEXT NOT NULL, "NextAttemptAt" TEXT NOT NULL,
                "ConsecutiveFailures" INTEGER NOT NULL DEFAULT 0, "TransientFailures" INTEGER NOT NULL DEFAULT 0,
                "RetryThroughRowId" INTEGER NOT NULL DEFAULT 0, "QuotaDay" TEXT NOT NULL DEFAULT '',
                "CallsToday" INTEGER NOT NULL DEFAULT 0, "LastOutcome" TEXT NOT NULL DEFAULT 'not_enabled',
                "RecentRunsJson" TEXT NOT NULL DEFAULT '[]');
            CREATE INDEX IF NOT EXISTS "IX_GroupMemoryLearningStates_Enabled" ON "GroupMemoryLearningStates" ("Enabled");
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_MemoryCursor" ON "ChatMessages" ("GroupId", "Id");
            """, ct);
        try
        {
            await using var upgrade = await Database.BeginTransactionAsync(ct);
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"GroupMemoryLearningStates\" ADD COLUMN \"TransientFailures\" INTEGER NOT NULL DEFAULT 0", ct);
            // 旧版把超时/HTTP 故障也算作坏批次，升级不能把这些计数带入新的三次弃批规则。
            await Database.ExecuteSqlRawAsync("""
                UPDATE "GroupMemoryLearningStates"
                SET "TransientFailures" = "ConsecutiveFailures", "ConsecutiveFailures" = 0
                WHERE "LastOutcome" NOT IN ('invalid_json', 'truncated');
                """, ct);
            await upgrade.CommitAsync(ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"GroupMemoryLearningStates\" ADD COLUMN \"RetryThroughRowId\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "AiProviderConnections" (
                "Id" TEXT NOT NULL PRIMARY KEY, "Revision" TEXT NOT NULL, "Name" TEXT NOT NULL, "TemplateId" TEXT NOT NULL,
                "Protocol" TEXT NOT NULL, "ApiBaseUrl" TEXT NOT NULL, "ApiKey" TEXT NOT NULL,
                "HeadersJson" TEXT NOT NULL, "TimeoutSeconds" INTEGER NOT NULL,
                "DefaultModel" TEXT NOT NULL, "ModelsJson" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL, "UpdatedAt" TEXT NOT NULL
            );
            """, ct);
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"AiConfigs\" ADD COLUMN \"ProviderConnectionId\" TEXT NOT NULL DEFAULT ''", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"AiProviderConnections\" ADD COLUMN \"Revision\" TEXT NOT NULL DEFAULT ''", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        // 历史遗留修复：GroupConfigs / PrivateChatConfigs 是从 Windows 版带过来的，主键建成了
        // INTEGER AUTOINCREMENT（那时的群号是纯数字）。QQ 官方现在下发的是十六进制 openid，
        // 而 EF 按 string 映射这两个键 → 任何新群/新好友的配置写入都会 "datatype mismatch" 500。
        await RepairIntegerKeyAsync("GroupConfigs", "GroupId", ct);
        await RepairIntegerKeyAsync("PrivateChatConfigs", "UserId", ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "KnownGroups" (
                "GroupOpenId" TEXT NOT NULL CONSTRAINT "PK_KnownGroups" PRIMARY KEY,
                "Name" TEXT,
                "AddedAt" TEXT NOT NULL
            );
            """, ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "KnownUsers" (
                "UserOpenId" TEXT NOT NULL CONSTRAINT "PK_KnownUsers" PRIMARY KEY,
                "Nickname" TEXT,
                "AddedAt" TEXT NOT NULL
            );
            """, ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ActiveMessageQuotas" (
                "Key" TEXT NOT NULL,
                "Scope" TEXT NOT NULL,
                "Month" TEXT NOT NULL,
                "Count" INTEGER NOT NULL,
                "Rejected" INTEGER NOT NULL,
                CONSTRAINT "PK_ActiveMessageQuotas" PRIMARY KEY ("Key", "Scope", "Month")
            );
            """, ct);

        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ActiveMessageQuotas\" ADD COLUMN \"LastSentAt\" TEXT", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // AiConfigs 表增加联网搜索开关列（兼容已有数据库）
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchEnabled\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // @ 回复 / 私聊的附图张数。老库补成 3，与它此前"固定只带 ImageUrls[0]"的行为相比是放宽，
        // 但仍是可用区间内的保守值。
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"AiConfigs\" ADD COLUMN \"MaxAttachedImages\" INTEGER NOT NULL DEFAULT 3", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 已选用的联网搜索策略：探测结果“选用”后落库，运行时优先于按 URL 推断。
        // 老库补空值，行为与升级前一致（继续按地址推断）。
        foreach (var sql in new[]
                 {
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchEndpoint\" TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchShape\" TEXT NOT NULL DEFAULT ''",
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchVerifiedAt\" TEXT",
                     // 带图联网：策略 + 图文组合的实测结论。老库默认 auto / 未测，行为与升级前一致。
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchImageMode\" TEXT NOT NULL DEFAULT 'auto'",
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchImageCapable\" INTEGER NULL",
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"WebSearchImageVerifiedAt\" TEXT",
                     // 独立搜索服务（预检索注入）：整卡 JSON 单列。老库补空串 = 未配置，
                     // ExternalSearch 走代码内默认值（Enabled=false），行为与升级前一致。
                     "ALTER TABLE \"AiConfigs\" ADD COLUMN \"ExternalSearchJson\" TEXT NOT NULL DEFAULT ''"
                 })
        {
            try
            {
                await Database.ExecuteSqlRawAsync(sql, ct);
            }
            catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
            {
            }
        }

        // 自定义人设表（兼容已有数据库）
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "CustomCharacters" (
                "Name" TEXT NOT NULL CONSTRAINT "PK_CustomCharacters" PRIMARY KEY,
                "DisplayName" TEXT NOT NULL DEFAULT '',
                "Description" TEXT NOT NULL DEFAULT '',
                "SystemPrompt" TEXT NOT NULL DEFAULT '',
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            """, ct);

        // AI 配置预设：整套可写配置的快照。Key 单独一列，ConfigJson 里永远不含明文 Key。
        // 新库由 EnsureCreated 按模型建表，老库靠这里补齐；两步都必须能重复执行。
        // ExecuteSqlRawAsync 会把 SQL 当 format string，JSON 默认值里的花括号必须双写转义。
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "AiPresets" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AiPresets" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL,
                "Description" TEXT NOT NULL DEFAULT '',
                "ConfigJson" TEXT NOT NULL DEFAULT '{{}}',
                "ApiKey" TEXT NOT NULL DEFAULT '',
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            """, ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_AiPresets_Name\" ON \"AiPresets\" (\"Name\")", ct);

        // 群记忆：每群一条人工维护的摘要，择机发言判定时作背景参考。
        // 幂等建表，兼容没有这张表的历史库；不回填，旧库升级后从"没有记忆"开始。
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "GroupMemories" (
                "GroupId" TEXT NOT NULL CONSTRAINT "PK_GroupMemories" PRIMARY KEY,
                "Summary" TEXT NOT NULL DEFAULT '',
                "UpdatedAt" TEXT NOT NULL,
                "Version" INTEGER NOT NULL DEFAULT 1
            );
            """, ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_GroupMemories_UpdatedAt\" ON \"GroupMemories\" (\"UpdatedAt\")", ct);

        // ===== 修仙RPG 游戏域建表（主分支不再使用，仅保留结构） =====
        // 功能已拆到 xianxia 分支。这里刻意保留建表与补列：
        //   1) 已有部署的库里这 5 张表可能存着玩家数据，删表不可逆；
        //   2) 切回修仙分支时无需再补 schema。
        // 主分支不对它们做任何读写，纯粹是"留着不碍事"。
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "PlayerProfiles" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PlayerProfiles" PRIMARY KEY AUTOINCREMENT,
                "GroupId" TEXT NOT NULL,
                "MemberOpenId" TEXT NOT NULL,
                "Nickname" TEXT NOT NULL DEFAULT '',
                "RealmIndex" INTEGER NOT NULL DEFAULT 0,
                "CultivationPoints" INTEGER NOT NULL DEFAULT 0,
                "SpiritRootType" INTEGER NOT NULL DEFAULT 0,
                "SpiritRootGrade" INTEGER NOT NULL DEFAULT 3,
                "TechniqueId" TEXT NULL,
                "LastSettledAt" TEXT NOT NULL,
                "IdleRateMultiplier" REAL NOT NULL DEFAULT 1.0,
                "SpiritStones" INTEGER NOT NULL DEFAULT 0,
                "Lifespan" INTEGER NOT NULL DEFAULT 100,
                "CheckinStreak" INTEGER NOT NULL DEFAULT 0,
                "LastCheckinAt" TEXT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL,
                "IsActive" INTEGER NOT NULL DEFAULT 1
            );
            """, ct);

        await Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_PlayerProfiles_GroupId_MemberOpenId\" ON \"PlayerProfiles\" (\"GroupId\", \"MemberOpenId\")", ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_PlayerProfiles_GroupId_CultivationPoints\" ON \"PlayerProfiles\" (\"GroupId\", \"CultivationPoints\" DESC)", ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "GroupWorlds" (
                "GroupId" TEXT NOT NULL CONSTRAINT "PK_GroupWorlds" PRIMARY KEY,
                "WorldQiLevel" INTEGER NOT NULL DEFAULT 1,
                "WorldQiUpdatedAt" TEXT NOT NULL,
                "PendingEventJson" TEXT NULL,
                "PendingEventExpiresAt" TEXT NULL,
                "PendingEventParticipants" INTEGER NOT NULL DEFAULT 0,
                "LastEventGeneratedAt" TEXT NOT NULL,
                "LeaderboardSnapshotAt" TEXT NOT NULL
            );
            """, ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "PlayerInventories" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PlayerInventories" PRIMARY KEY AUTOINCREMENT,
                "GroupId" TEXT NOT NULL,
                "MemberOpenId" TEXT NOT NULL,
                "ItemId" TEXT NOT NULL,
                "ItemType" TEXT NOT NULL DEFAULT '',
                "ItemName" TEXT NOT NULL DEFAULT '',
                "Quantity" INTEGER NOT NULL DEFAULT 0,
                "UpdatedAt" TEXT NOT NULL
            );
            """, ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_PlayerInventories_GroupId_MemberOpenId_ItemId\" ON \"PlayerInventories\" (\"GroupId\", \"MemberOpenId\", \"ItemId\")", ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "GameCooldowns" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_GameCooldowns" PRIMARY KEY AUTOINCREMENT,
                "GroupId" TEXT NOT NULL,
                "MemberOpenId" TEXT NOT NULL,
                "ActionType" TEXT NOT NULL,
                "AvailableAt" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL
            );
            """, ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_GameCooldowns_GroupId_MemberOpenId_ActionType\" ON \"GameCooldowns\" (\"GroupId\", \"MemberOpenId\", \"ActionType\")", ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "CultivationEventLogs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_CultivationEventLogs" PRIMARY KEY AUTOINCREMENT,
                "GroupId" TEXT NOT NULL,
                "MemberOpenId" TEXT NULL,
                "EventType" TEXT NOT NULL DEFAULT '',
                "DetailJson" TEXT NOT NULL DEFAULT '',
                "AiRawOutput" TEXT NULL,
                "AppliedChangesJson" TEXT NOT NULL DEFAULT '',
                "CreatedAt" TEXT NOT NULL
            );
            """, ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_CultivationEventLogs_GroupId_MemberOpenId_CreatedAt\" ON \"CultivationEventLogs\" (\"GroupId\", \"MemberOpenId\", \"CreatedAt\")", ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_CultivationEventLogs_GroupId_EventType_CreatedAt\" ON \"CultivationEventLogs\" (\"GroupId\", \"EventType\", \"CreatedAt\")", ct);

        // GroupWorlds 表增加渡劫护法会话列（兼容已有数据库）
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"GroupWorlds\" ADD COLUMN \"TribulationSessionJson\" TEXT", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // PlayerProfiles 表增加待消耗突破加成列（兼容已有数据库）
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"PlayerProfiles\" ADD COLUMN \"PendingBreakthroughBonus\" REAL NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // ===== 择机主动发言 =====
        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ProactiveChatConfigs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ProactiveChatConfigs" PRIMARY KEY,
                "Enabled" INTEGER NOT NULL DEFAULT 0,
                "WindowSeconds" INTEGER NOT NULL DEFAULT 60,
                "WindowMaxMessages" INTEGER NOT NULL DEFAULT 12,
                "CooldownMinutes" INTEGER NOT NULL DEFAULT 45,
                "MaxPerGroupPerDay" INTEGER NOT NULL DEFAULT 3,
                "MaxGlobalPerDay" INTEGER NOT NULL DEFAULT 12,
                "QuietStartHour" INTEGER NOT NULL DEFAULT 23,
                "QuietEndHour" INTEGER NOT NULL DEFAULT 8,
                "Liveliness" INTEGER NOT NULL DEFAULT 1,
                "MaxAttachedImages" INTEGER NOT NULL DEFAULT 3,
                "HistoryMaxMessages" INTEGER NOT NULL DEFAULT 8,
                "EvalMaxTokens" INTEGER NOT NULL DEFAULT 512,
                "AllowActiveChannel" INTEGER NOT NULL DEFAULT 1,
                "ActivePerGroupPerMinute" INTEGER NOT NULL DEFAULT 3,
                "ActivePerGroupPerDay" INTEGER NOT NULL DEFAULT 20,
                "ActivePerAccountPerMinute" INTEGER NOT NULL DEFAULT 20,
                "DecisionPath" TEXT NOT NULL DEFAULT 'llm',
                "DecisionThreshold" REAL NOT NULL DEFAULT 0.5,
                "DecisionModelJson" TEXT NOT NULL DEFAULT '',
                "UpdatedAt" TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            """, ct);

        await Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ProactiveChatLogs" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ProactiveChatLogs" PRIMARY KEY AUTOINCREMENT,
                "GroupId" TEXT NOT NULL,
                "EvaluatedAt" TEXT NOT NULL,
                "MessageCount" INTEGER NOT NULL DEFAULT 0,
                "ImageCount" INTEGER NOT NULL DEFAULT 0,
                "MemoryCount" INTEGER NOT NULL DEFAULT 0,
                "MemoryPromptChars" INTEGER NOT NULL DEFAULT 0,
                "Outcome" TEXT NOT NULL DEFAULT '',
                "ShouldSpeak" INTEGER NOT NULL DEFAULT 0,
                "Topic" TEXT,
                "Line" TEXT,
                "Reason" TEXT,
                "Detail" TEXT,
                "SentMessageId" TEXT,
                "Model" TEXT,
                "PromptTokens" INTEGER NOT NULL DEFAULT 0,
                "CompletionTokens" INTEGER NOT NULL DEFAULT 0,
                "DecisionSource" TEXT NOT NULL DEFAULT 'llm_judge',
                "DecisionModel" TEXT,
                "DecisionProbability" REAL,
                "DecisionThreshold" REAL,
                "DecisionPromptTokens" INTEGER NOT NULL DEFAULT 0,
                "DecisionCompletionTokens" INTEGER NOT NULL DEFAULT 0,
                "DecisionJson" TEXT
            );
            """, ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_ProactiveChatLogs_EvaluatedAt\" ON \"ProactiveChatLogs\" (\"EvaluatedAt\")", ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_ProactiveChatLogs_GroupId_EvaluatedAt\" ON \"ProactiveChatLogs\" (\"GroupId\", \"EvaluatedAt\")", ct);

        // 增量补列，不给历史留痕补造观察窗口或诊断结果。
        foreach (var sql in new[]
        {
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DetailVersion\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"WindowSnapshotJson\" TEXT",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"AiEvaluated\" INTEGER",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionSource\" TEXT NOT NULL DEFAULT 'llm_judge'",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionModel\" TEXT",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionProbability\" REAL",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionThreshold\" REAL",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionPromptTokens\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionCompletionTokens\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"DecisionJson\" TEXT"
        })
        {
            try { await Database.ExecuteSqlRawAsync(sql, ct); }
            catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        }
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_ProactiveChatLogs_SentMessageId_GroupId\" ON \"ProactiveChatLogs\" (\"SentMessageId\", \"GroupId\")", ct);
        await Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_OutgoingReplies_PlatformMessageId_GroupId\" ON \"OutgoingReplies\" (\"PlatformMessageId\", \"GroupId\")", ct);

        // ChatMessages 标记“Bot 主动插话”，面板据此把择机发言与被动应答分开展示
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ChatMessages\" ADD COLUMN \"IsProactive\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 择机发言的群级参与位
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"AiProactiveEnabled\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 稀疏群级覆盖：不复制全局值，老群自动保持继承。
        try
        {
            await Database.ExecuteSqlRawAsync("ALTER TABLE \"GroupConfigs\" ADD COLUMN \"ProactiveOverridesJson\" TEXT", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "ProactivePresets" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ProactivePresets" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL COLLATE NOCASE,
                "Description" TEXT NOT NULL DEFAULT '',
                "ValuesJson" TEXT NOT NULL DEFAULT '{{}}',
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ProactivePresets_Name" ON "ProactivePresets" ("Name");
            """, ct);

        // 发言倾向（0 克制 / 1 正常 / 2 主动）。老库补成"正常"，不改用户已保存的值
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"Liveliness\" INTEGER NOT NULL DEFAULT 1", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 择机自己的规模参数：附图张数 / 背景历史条数 / 输出上限。
        // 它们此前分别硬编码、或借 AI 面板的全局值，老库补成与原来等价的默认值。
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"MaxAttachedImages\" INTEGER NOT NULL DEFAULT 3", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"HistoryMaxMessages\" INTEGER NOT NULL DEFAULT 8", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"EvalMaxTokens\" INTEGER NOT NULL DEFAULT 512", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 群记忆注入开关。老库补成 1（开着）—— 群记忆上线时是"有摘要就注入"，
        // 补成 0 等于给所有已填摘要的群静默关掉功能。
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"MemoryInjectionEnabled\" INTEGER NOT NULL DEFAULT 1", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 择机联网核实开关。老库补 0：不改变升级前的行为，也不会静默产生检索费用。
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"WebSearchEnabled\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 决策模型通路：老库补 llm / 0.5 / 空连接配置，升级后默认行为零变化。
        foreach (var sql in new[]
        {
            "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"DecisionPath\" TEXT NOT NULL DEFAULT 'llm'",
            "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"DecisionThreshold\" REAL NOT NULL DEFAULT 0.5",
            "ALTER TABLE \"ProactiveChatConfigs\" ADD COLUMN \"DecisionModelJson\" TEXT NOT NULL DEFAULT ''"
        })
        {
            try { await Database.ExecuteSqlRawAsync(sql, ct); }
            catch (Exception ex) when (ex.Message.Contains("duplicate column name")) { }
        }

        // 群级覆盖：NULL = 跟随全局，所以刻意不给默认值（给了 0 就变成"默认全群停用"）
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"MemoryInjectionEnabled\" INTEGER", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 私聊 bot 回复的对话对象：没有它就无法把某条回复归到具体某段私聊，多个私聊对象会串味
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ChatMessages\" ADD COLUMN \"PeerUserId\" TEXT", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 机器人群内 @ 识别码：缺少结构化提及时的兼容选项
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"BotMentionOpenId\" TEXT", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 决策留痕记下这次评估实际附带了几张图，否则"bot 看着图却说不清"无从分辨
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"ImageCount\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 同理记下这次判定有没有用群记忆、用了多少字：否则"记忆到底有没有在工作"只能翻代码
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"MemoryCount\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"MemoryPromptChars\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        // 联网改写留痕：检索词、是否发起改写、改写那一步的用量。
        // 与判定那一步分开记，面板才能分清 token 花在“判断”还是“写话”上。
        foreach (var sql in new[]
                 {
                     "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"SearchQuery\" TEXT NULL",
                     "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"SearchUsed\" INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"SpeechPromptTokens\" INTEGER NOT NULL DEFAULT 0",
                     "ALTER TABLE \"ProactiveChatLogs\" ADD COLUMN \"SpeechCompletionTokens\" INTEGER NOT NULL DEFAULT 0"
                 })
        {
            try
            {
                await Database.ExecuteSqlRawAsync(sql, ct);
            }
            catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
            {
            }
        }

        // 关键词触发/关键词搭话两条旁路已被择机发言取代，列一并删除（这两项配置在整数主键年代
        // 就没能写进现役群，实际从未生效）。AI 自报的置信度同样删掉：它不是概率、不可校准，
        // 真实拦截力全在 should_speak 这个布尔上，留着一个旋钮只会让人去拧没用的那颗。
        // DROP 失败（列已不存在）按幂等忽略。
        foreach (var ddl in new[]
        {
            "ALTER TABLE \"GroupConfigs\" DROP COLUMN \"Keywords\"",
            "ALTER TABLE \"GroupConfigs\" DROP COLUMN \"ProactiveKeywords\"",
            "ALTER TABLE \"GroupConfigs\" DROP COLUMN \"ProactiveEnabled\"",
            "ALTER TABLE \"ProactiveChatConfigs\" DROP COLUMN \"PersistObservedMessages\"",
            "ALTER TABLE \"ProactiveChatConfigs\" DROP COLUMN \"MinConfidence\"",
            "ALTER TABLE \"ProactiveChatLogs\" DROP COLUMN \"Confidence\""
        })
        {
            try
            {
                await Database.ExecuteSqlRawAsync(ddl, ct);
            }
            catch (Exception ex) when (ex.Message.Contains("no such column")
                                       || ex.Message.Contains("drop column"))
            {
            }
        }

        // 为已在册但从未有配置行的群补一条默认配置（等价于原来的“无配置”行为：仅 @ 响应、
        // 不参与择机发言）。补上后面板才有地方写群级开关，也避免各处 null 判断分叉。
        await Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "GroupConfigs" ("GroupId", "IsEnabled", "TriggerMode", "AiProactiveEnabled")
            SELECT k."GroupOpenId", 1, 0, 0
            FROM "KnownGroups" k
            WHERE NOT EXISTS (SELECT 1 FROM "GroupConfigs" g WHERE g."GroupId" = k."GroupOpenId");
            """, ct);

        // PlayerProfiles 表增加乐观并发令牌列（兼容已有数据库）
        try
        {
            await Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"PlayerProfiles\" ADD COLUMN \"Version\" INTEGER NOT NULL DEFAULT 0", ct);
        }
        catch (Exception ex) when (ex.Message.Contains("duplicate column name"))
        {
        }

        await EnsureGroupStickerSchemaAsync(ct);
        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "PrivateChatPolicies" (
                "Id" INTEGER NOT NULL PRIMARY KEY,
                "AllowListOnly" INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS "QqReplySettings" (
                "Id" INTEGER NOT NULL PRIMARY KEY,
                "SettingsJson" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "GroupMarkdownSettings" (
                "Id" INTEGER NOT NULL PRIMARY KEY,
                "Mode" INTEGER NOT NULL,
                "GroupIdsJson" TEXT NOT NULL
            );
            """, ct);
        await EnsureChatTimelineIndexesAsync(ct);
        await BackfillFacePlaceholdersAsync(ct);
        await Repositories.AiConnectionStore.MigrateLegacyAsync(this, _logger, ct);
    }

    /// <summary>新旧库使用相同索引；只增索引，不改写历史记录，可重复执行。</summary>
    private Task EnsureChatTimelineIndexesAsync(CancellationToken ct) => Database.ExecuteSqlRawAsync("""
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_Link"
            ON "ChatMessages" ("MessageId", "GroupId", "ChatType", "Id", "IsBotMessage", "IsProactive")
            WHERE "IsBotMessage" AND "IsProactive" AND "MessageId" <> '';
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_Bot"
            ON "ChatMessages" ("CreatedAt", "Id", "ChatType", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "IsBotMessage" AND NOT "IsProactive";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_GroupBot"
            ON "ChatMessages" ("ChatType", "GroupId", "CreatedAt", "Id", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "IsBotMessage" AND NOT "IsProactive";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_Proactive"
            ON "ChatMessages" ("CreatedAt", "Id", "ChatType", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "IsBotMessage" AND "IsProactive";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_GroupProactive"
            ON "ChatMessages" ("ChatType", "GroupId", "CreatedAt", "Id", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "IsBotMessage" AND "IsProactive";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_Observe"
            ON "ChatMessages" ("ChatType", "CreatedAt", "Id", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "ChatType" = 0 AND NOT "IsBotMessage" AND NOT "HasAtBot";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_GroupObserve"
            ON "ChatMessages" ("ChatType", "GroupId", "CreatedAt", "Id", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "ChatType" = 0 AND NOT "IsBotMessage" AND NOT "HasAtBot";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_At"
            ON "ChatMessages" ("ChatType", "CreatedAt", "Id", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "ChatType" = 0 AND NOT "IsBotMessage" AND "HasAtBot";
        CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Timeline_GroupAt"
            ON "ChatMessages" ("ChatType", "GroupId", "CreatedAt", "Id", "IsBotMessage", "HasAtBot", "IsProactive") WHERE "ChatType" = 0 AND NOT "IsBotMessage" AND "HasAtBot";
        CREATE INDEX IF NOT EXISTS "IX_ProactiveChatLogs_Timeline"
            ON "ProactiveChatLogs" ("EvaluatedAt", "Id", "GroupId", "SentMessageId");
        CREATE INDEX IF NOT EXISTS "IX_ProactiveChatLogs_Timeline_Group"
            ON "ProactiveChatLogs" ("GroupId", "EvaluatedAt", "Id", "SentMessageId");
        """, ct);

    /// <summary>新增表和预算列，保留所有既有业务表与数据。</summary>
    private async Task EnsureGroupStickerSchemaAsync(CancellationToken ct)
    {
        foreach (var sql in new[]
        {
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"PausedUntilUtc\" TEXT NULL",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"Revision\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"AutoCollectStickers\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"AutoNameStickers\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"UseStickersInReplies\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"UseStickersInProactive\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"StickerSource\" TEXT NOT NULL DEFAULT 'library'",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"LastOnlineStickerSentAt\" TEXT NULL",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"StickerReplyTendency\" INTEGER NOT NULL DEFAULT 1",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"StickerProactiveTendency\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"GroupConfigs\" ADD COLUMN \"StickerIntervalMinutes\" INTEGER NOT NULL DEFAULT 3"
        })
        {
            try { await Database.ExecuteSqlRawAsync(sql, ct); }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1
                && ex.Message.Contains("duplicate column name", StringComparison.Ordinal)) { }
        }

        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "StickerAssets" (
                "Hash" TEXT NOT NULL PRIMARY KEY, "ContentType" TEXT NOT NULL,
                "Width" INTEGER NOT NULL, "Height" INTEGER NOT NULL, "Bytes" INTEGER NOT NULL,
                "VisualFingerprint" BLOB NULL
            );
            CREATE TABLE IF NOT EXISTS "GroupStickers" (
                "GroupId" TEXT NOT NULL, "Hash" TEXT NOT NULL, "Label" TEXT NOT NULL,
                "IsEnabled" INTEGER NOT NULL, "SeenCount" INTEGER NOT NULL, "SentCount" INTEGER NOT NULL,
                "FirstSeenAt" TEXT NOT NULL, "LastSeenAt" TEXT NOT NULL, "LastSentAt" TEXT NULL,
                PRIMARY KEY ("GroupId", "Hash"), FOREIGN KEY ("Hash") REFERENCES "StickerAssets" ("Hash") ON DELETE RESTRICT
            );
            CREATE INDEX IF NOT EXISTS "IX_GroupStickers_Hash" ON "GroupStickers" ("Hash");
            CREATE TABLE IF NOT EXISTS "QqStickerMaterials" (
                "AppId" TEXT NOT NULL, "Hash" TEXT NOT NULL, "ImageId" TEXT NOT NULL,
                "Reference" TEXT NOT NULL, "ExpiresAt" TEXT NOT NULL, PRIMARY KEY ("AppId", "Hash")
            );
            """, ct);

        try { await Database.ExecuteSqlRawAsync("ALTER TABLE \"StickerAssets\" ADD COLUMN \"VisualFingerprint\" BLOB NULL", ct); }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1
            && ex.Message.Contains("duplicate column name", StringComparison.Ordinal)) { }
    }

    private async Task EnsureRuntimeSchemaAsync(CancellationToken ct)
    {
        await Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "ScheduledTasks" (
                "Id" TEXT NOT NULL PRIMARY KEY, "ConfigJson" TEXT NOT NULL, "Revision" INTEGER NOT NULL, "NextUtc" TEXT
            );
            CREATE INDEX IF NOT EXISTS "IX_ScheduledTasks_NextUtc" ON "ScheduledTasks" ("NextUtc");
            CREATE TABLE IF NOT EXISTS "ScheduledTaskTemplates" (
                "Id" TEXT NOT NULL PRIMARY KEY, "ConfigJson" TEXT NOT NULL, "Revision" INTEGER NOT NULL, "UpdatedUtc" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "ScheduledRuns" (
                "Id" TEXT NOT NULL PRIMARY KEY, "TaskId" TEXT NOT NULL, "Revision" INTEGER NOT NULL,
                "GroupId" TEXT NOT NULL, "Name" TEXT NOT NULL, "SlotUtc" TEXT NOT NULL,
                "StartedUtc" TEXT, "FinishedUtc" TEXT, "State" TEXT NOT NULL, "Detail" TEXT NOT NULL,
                "Content" TEXT NOT NULL, "Sources" TEXT NOT NULL, "Model" TEXT, "OperationId" TEXT,
                "PromptTokens" INTEGER NOT NULL, "CompletionTokens" INTEGER NOT NULL, "Receipt" TEXT
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_ScheduledRuns_TaskId_SlotUtc" ON "ScheduledRuns" ("TaskId", "SlotUtc");
            CREATE INDEX IF NOT EXISTS "IX_ScheduledRuns_SlotUtc" ON "ScheduledRuns" ("SlotUtc");
            CREATE INDEX IF NOT EXISTS "IX_ScheduledRuns_State_SlotUtc" ON "ScheduledRuns" ("State", "SlotUtc");
            CREATE TABLE IF NOT EXISTS "OutgoingReplies" (
                "Id" TEXT NOT NULL PRIMARY KEY,
                "GroupId" TEXT, "PeerUserId" TEXT, "BotId" TEXT NOT NULL,
                "ReplyToMessageId" TEXT, "Content" TEXT NOT NULL, "IsProactive" INTEGER NOT NULL,
                "Model" TEXT, "PromptTokens" INTEGER NOT NULL, "CompletionTokens" INTEGER NOT NULL,
                "State" TEXT NOT NULL, "PlatformMessageId" TEXT, "Channel" TEXT, "Detail" TEXT,
                "CreatedAt" TEXT NOT NULL, "CompletedAt" TEXT
            );
            CREATE INDEX IF NOT EXISTS "IX_OutgoingReplies_Proactive_Group_Time"
                ON "OutgoingReplies" ("IsProactive", "GroupId", "CreatedAt");
            CREATE TABLE IF NOT EXISTS "ActiveMessageAttempts" (
                "Id" TEXT NOT NULL PRIMARY KEY, "Key" TEXT NOT NULL,
                "Scope" TEXT NOT NULL, "AttemptedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ActiveMessageAttempts_Subject_Time"
                ON "ActiveMessageAttempts" ("Scope", "Key", "AttemptedAt");
            CREATE INDEX IF NOT EXISTS "IX_ActiveMessageAttempts_Time"
                ON "ActiveMessageAttempts" ("AttemptedAt");
            CREATE TABLE IF NOT EXISTS "QqGroups" (
                "Id" TEXT NOT NULL PRIMARY KEY, "Name" TEXT, "MemberCount" INTEGER,
                "Scope" TEXT, "Proactive" INTEGER, "Role" TEXT, "AtAll" INTEGER,
                "Recall" INTEGER, "Remove" INTEGER, "ScopeAt" INTEGER NOT NULL,
                "ProactiveAt" INTEGER NOT NULL, "RoleAt" INTEGER NOT NULL, "PermissionsAt" INTEGER NOT NULL,
                "Source" TEXT, "UseNotices" INTEGER NOT NULL, "ManualNotice" TEXT, "PanelId" TEXT
            );
            CREATE TABLE IF NOT EXISTS "QqFeedbacks" (
                "Id" TEXT NOT NULL PRIMARY KEY, "MessageId" TEXT NOT NULL,
                "GroupId" TEXT, "Vote" TEXT, "At" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "QqProfiles" (
                "Id" TEXT NOT NULL PRIMARY KEY, "Avatar" TEXT, "Nickname" TEXT
            );
            CREATE TABLE IF NOT EXISTS "PrivateConversationBoundaries" (
                "UserId" TEXT NOT NULL PRIMARY KEY,
                "InputThroughRowId" INTEGER NOT NULL,
                "ReplyThroughRowId" INTEGER NOT NULL
            );
            """, ct);
        foreach (var sql in new[]
        {
            "ALTER TABLE \"ChatMessages\" ADD COLUMN \"AiOperationId\" TEXT",
            "ALTER TABLE \"ChatMessages\" ADD COLUMN \"QqMessageIndex\" TEXT",
            "ALTER TABLE \"ChatMessages\" ADD COLUMN \"QuotedContextJson\" TEXT",
            "ALTER TABLE \"ChatMessages\" ADD COLUMN \"IsCommand\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"AiConfigs\" ADD COLUMN \"FallbackConnectionId\" TEXT NOT NULL DEFAULT ''",
            "ALTER TABLE \"AiConfigs\" ADD COLUMN \"FallbackModelName\" TEXT NOT NULL DEFAULT ''",
            "ALTER TABLE \"AiConfigs\" ADD COLUMN \"GroupMemoryInjectionEnabled\" INTEGER NOT NULL DEFAULT 1",
            "ALTER TABLE \"OutgoingReplies\" ADD COLUMN \"ScheduledRunId\" TEXT",
            "ALTER TABLE \"ChatMessages\" ADD COLUMN \"ScheduledRunId\" TEXT",
            "ALTER TABLE \"AiConfigs\" ADD COLUMN \"EditRevision\" INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE \"OutgoingReplies\" ADD COLUMN \"AiOperationId\" TEXT",
            "ALTER TABLE \"AiConfigs\" ADD COLUMN \"ContextWindowTokens\" INTEGER NOT NULL DEFAULT 32768",
            "ALTER TABLE \"AiConfigs\" ADD COLUMN \"MaxInputTokens\" INTEGER NOT NULL DEFAULT 16384"
        })
        {
            try { await Database.ExecuteSqlRawAsync(sql, ct); }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 1
                && ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
        }
        await Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_Scheduled_Global" ON "ChatMessages" ("CreatedAt","Id","ScheduledRunId","ChatType")
                WHERE "ScheduledRunId" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_Scheduled_Group" ON "ChatMessages" ("ChatType","GroupId","CreatedAt","Id","ScheduledRunId")
                WHERE "ScheduledRunId" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_Response_Global" ON "ChatMessages" ("CreatedAt","Id","ChatType","IsBotMessage","IsProactive","ScheduledRunId")
                WHERE "IsBotMessage" AND NOT "IsProactive" AND "ScheduledRunId" IS NULL;
            CREATE INDEX IF NOT EXISTS "IX_Response_Group" ON "ChatMessages" ("ChatType","GroupId","CreatedAt","Id","IsBotMessage","IsProactive","ScheduledRunId")
                WHERE "IsBotMessage" AND NOT "IsProactive" AND "ScheduledRunId" IS NULL;
            CREATE TABLE IF NOT EXISTS "AiUsageArchives" (
                "Id" INTEGER NOT NULL PRIMARY KEY,
                "CallCount" INTEGER NOT NULL, "FailedCount" INTEGER NOT NULL,
                "UnknownUsageCount" INTEGER NOT NULL, "LegacyCount" INTEGER NOT NULL,
                "PromptTokens" INTEGER NOT NULL, "CompletionTokens" INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "AiCallRecords" (
                "Id" TEXT NOT NULL PRIMARY KEY, "OperationId" TEXT NOT NULL,
                "TriggerMessageId" TEXT, "GroupId" TEXT, "RequesterId" TEXT, "RequesterName" TEXT,
                "Purpose" TEXT NOT NULL, "Stage" TEXT NOT NULL, "Model" TEXT NOT NULL,
                "Transport" TEXT NOT NULL, "StartedAt" TEXT NOT NULL, "CompletedAt" TEXT NOT NULL,
                "ElapsedMs" INTEGER NOT NULL, "State" TEXT NOT NULL, "HttpStatus" INTEGER,
                "PromptTokens" INTEGER, "CompletionTokens" INTEGER
            );
            CREATE INDEX IF NOT EXISTS "IX_AiCallRecords_StartedAt" ON "AiCallRecords" ("StartedAt");
            CREATE INDEX IF NOT EXISTS "IX_AiCallRecords_OperationId" ON "AiCallRecords" ("OperationId");
            CREATE INDEX IF NOT EXISTS "IX_AiCallRecords_GroupId_StartedAt" ON "AiCallRecords" ("GroupId", "StartedAt");
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Time_Id" ON "ChatMessages" ("CreatedAt", "Id");
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Operation" ON "ChatMessages" ("AiOperationId");
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_GroupId_QqMessageIndex"
                ON "ChatMessages" ("GroupId", "QqMessageIndex") WHERE "QqMessageIndex" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_GroupId_UserId_CreatedAt_Id"
                ON "ChatMessages" ("GroupId", "UserId", "CreatedAt", "Id") WHERE "ChatType" = 0 AND NOT "IsBotMessage";
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_Proactive_Group_Time"
                ON "ChatMessages" ("IsProactive", "GroupId", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_ChatMessages_AiModel_Time"
                ON "ChatMessages" ("AiModelUsed", "CreatedAt") WHERE "AiModelUsed" IS NOT NULL;
            CREATE INDEX IF NOT EXISTS "IX_OutgoingReplies_Operation" ON "OutgoingReplies" ("AiOperationId");
            CREATE INDEX IF NOT EXISTS "IX_OutgoingReplies_GroupId_ReplyToMessageId"
                ON "OutgoingReplies" ("GroupId", "ReplyToMessageId");
            CREATE INDEX IF NOT EXISTS "IX_OutgoingReplies_Model_Operation"
                ON "OutgoingReplies" ("Model", "AiOperationId");
            """, ct);
    }

    /// <summary>
    /// 把历史上按原文存进库的 &lt;faceType=...&gt; 表情段回填成可读占位。这些原文还会作为
    /// 背景上下文喂给模型，且下游剥 &lt;...&gt; 的规范化会把它变成空串，等于白占 token 又丢信息。
    /// 回填过的行不再匹配 WHERE，所以只跑一次。
    /// </summary>
    private async Task BackfillFacePlaceholdersAsync(CancellationToken ct)
    {
        var connection = Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);

        try
        {
            var rows = new List<(long Id, string Text, bool HasImage)>();
            using (var read = connection.CreateCommand())
            {
                read.CommandText = """
                    SELECT "Id", "PlainText", "HasImage" FROM "ChatMessages" WHERE "PlainText" LIKE '%<faceType=%'
                    """;
                using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2) == 1));
            }

            foreach (var (id, text, hasImage) in rows)
            {
                var normalized = Mutter.Core.Services.MessageParser.NormalizeFaceTags(text, hasImage);
                if (normalized == text) continue;

                using var update = connection.CreateCommand();
                update.CommandText = "UPDATE \"ChatMessages\" SET \"PlainText\" = $text WHERE \"Id\" = $id";
                var pText = update.CreateParameter();
                pText.ParameterName = "$text";
                pText.Value = normalized;
                var pId = update.CreateParameter();
                pId.ParameterName = "$id";
                pId.Value = id;
                update.Parameters.Add(pText);
                update.Parameters.Add(pId);
                await update.ExecuteNonQueryAsync(ct);
            }
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }
    }

    /// <summary>
    /// 把主键被建成 INTEGER 的表重建为 TEXT 主键（保留原行，键值转为字符串）。
    /// 表名与列名均为调用方写死的内部常量，不接受外部输入，故拼接 DDL 安全。
    /// </summary>
    private async Task RepairIntegerKeyAsync(string table, string pkColumn, CancellationToken ct)
    {
        var connection = Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere) await connection.OpenAsync(ct);

        try
        {
            var ddl = await ScalarTextAsync(connection,
                $"SELECT \"sql\" FROM sqlite_master WHERE type='table' AND name='{table}'", ct);
            // 表还不存在（全新库由 EnsureCreated 按模型建 TEXT 主键）或已是 TEXT → 不动
            if (string.IsNullOrEmpty(ddl) || !ddl.Contains($"\"{pkColumn}\" INTEGER", StringComparison.Ordinal))
                return;

            var columns = new List<(string Name, string Type, bool NotNull, string? Default)>();
            using (var read = connection.CreateCommand())
            {
                read.CommandText = $"PRAGMA table_info(\"{table}\")";
                using var reader = await read.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    columns.Add((
                        reader.GetString(reader.GetOrdinal("name")),
                        reader.IsDBNull(reader.GetOrdinal("type")) ? "TEXT" : reader.GetString(reader.GetOrdinal("type")),
                        reader.GetInt32(reader.GetOrdinal("notnull")) == 1,
                        reader.IsDBNull(reader.GetOrdinal("dflt_value")) ? null : reader.GetString(reader.GetOrdinal("dflt_value"))));
                }
            }

            var repaired = $"{table}__textkey";
            var definitions = columns.Select(c => c.Name == pkColumn
                ? $"\"{c.Name}\" TEXT NOT NULL CONSTRAINT \"PK_{table}\" PRIMARY KEY"
                : $"\"{c.Name}\" {c.Type}"
                  + (c.NotNull ? " NOT NULL" : string.Empty)
                  + (string.IsNullOrEmpty(c.Default) ? string.Empty : $" DEFAULT {c.Default}"));
            var columnList = string.Join(", ", columns.Select(c => $"\"{c.Name}\""));
            var selectList = string.Join(", ", columns.Select(c => c.Name == pkColumn
                ? $"CAST(\"{c.Name}\" AS TEXT)"
                : $"\"{c.Name}\""));

            using var tx = await connection.BeginTransactionAsync(ct);
            await ExecuteAsync(connection, tx, $"CREATE TABLE \"{repaired}\" ({string.Join(", ", definitions)})", ct);
            await ExecuteAsync(connection, tx,
                $"INSERT INTO \"{repaired}\" ({columnList}) SELECT {selectList} FROM \"{table}\"", ct);
            await ExecuteAsync(connection, tx, $"DROP TABLE \"{table}\"", ct);
            await ExecuteAsync(connection, tx, $"ALTER TABLE \"{repaired}\" RENAME TO \"{table}\"", ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            if (openedHere) await connection.CloseAsync();
        }

        static async Task ExecuteAsync(System.Data.Common.DbConnection conn, System.Data.Common.DbTransaction tx,
            string sql, CancellationToken ct)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        static async Task<string?> ScalarTextAsync(System.Data.Common.DbConnection conn, string sql, CancellationToken ct)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var value = await cmd.ExecuteScalarAsync(ct);
            return value as string ?? (value is System.DBNull or null ? null : value.ToString());
        }
    }
}
