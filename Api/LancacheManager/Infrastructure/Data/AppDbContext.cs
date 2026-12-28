// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using LancacheManager.Models;
using Microsoft.EntityFrameworkCore;

namespace LancacheManager.Infrastructure.Data;

public class AppDbContext : DbContext
{
    // EF Core cannot model a PostgreSQL expression index in OnModelCreating, so the migration and
    // TestDatabase schema script share this DDL directly.
    public const string LogEntriesLowerServiceIndexSql =
        "CREATE INDEX IF NOT EXISTS \"IX_LogEntries_LowerService\" ON \"LogEntries\" (lower(\"Service\"));";

    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }
    public DbSet<Download> Downloads { get; set; }
    public DbSet<SteamDepotMapping> SteamDepotMappings { get; set; }
    public DbSet<LogEntryRecord> LogEntries { get; set; }
    public DbSet<CachedGameDetection> CachedGameDetections { get; set; }
    public DbSet<CachedServiceDetection> CachedServiceDetections { get; set; }
    public DbSet<CachedDetectionSummary> CachedDetectionSummaries { get; set; }
    public DbSet<CachedCorruptionScan> CachedCorruptionScans { get; set; }
    public DbSet<CachedCorruptionDetection> CachedCorruptionDetections { get; set; }
    public DbSet<UserAccount> UserAccounts { get; set; }
    public DbSet<AccountReset> AccountResets { get; set; }
    public DbSet<DeletedAccount> DeletedAccounts { get; set; }
    public DbSet<UserSession> UserSessions { get; set; }
    public DbSet<UserPreferences> UserPreferences { get; set; }
    public DbSet<IdentityAuditEntry> IdentityAuditEntries { get; set; }
    public DbSet<ScheduleExecution> ScheduleExecutions { get; set; }
    public DbSet<Event> Events { get; set; }
    public DbSet<ClientGroup> ClientGroups { get; set; }
    public DbSet<ClientGroupMember> ClientGroupMembers { get; set; }
    public DbSet<BannedPrefillUser> BannedPrefillUsers { get; set; }
    public DbSet<PrefillSession> PrefillSessions { get; set; }
    public DbSet<PrefillHistoryEntry> PrefillHistoryEntries { get; set; }
    public DbSet<PrefillRun> PrefillRuns => Set<PrefillRun>();
    public DbSet<PrefillAddressProbe> PrefillAddressProbes => Set<PrefillAddressProbe>();
    public DbSet<PrefillCachedDepot> PrefillCachedDepots { get; set; }
    public DbSet<CacheSnapshot> CacheSnapshots { get; set; }
    public DbSet<EvictionScanCheckpoint> EvictionScanCheckpoints { get; set; }
    public DbSet<EpicGameMapping> EpicGameMappings { get; set; }
    public DbSet<EpicCdnPattern> EpicCdnPatterns { get; set; }
    public DbSet<XboxGameMapping> XboxGameMappings { get; set; }
    public DbSet<XboxCdnPattern> XboxCdnPatterns { get; set; }
    public DbSet<GameImage> GameImages { get; set; }

    public DbSet<PrefillCachedApp> PrefillCachedApps { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AccountReset>(reset =>
        {
            reset.ToTable("AccountResets", table => table.HasCheckConstraint("CK_AccountResets_Id", "\"Id\" = 1"));
            reset.HasKey(entry => entry.Id);
            reset.Property(entry => entry.Id).ValueGeneratedNever();
            reset.Property(entry => entry.AccountIds).HasColumnType("uuid[]").IsRequired();
        });

        modelBuilder.Entity<PrefillCachedApp>()
            .Property(a => a.Platform)
            .HasConversion<string>();

        modelBuilder.Entity<PrefillCachedApp>()
            .HasIndex(a => new { a.Platform, a.AppId })
            .IsUnique();

        // Downloads indexes for fast queries
        modelBuilder.Entity<Download>()
            .HasIndex(d => new { d.ClientIp, d.Service, d.IsActive })
            .HasDatabaseName("IX_Downloads_Client_Service_Active");

        // The prefill marking pass updates one run's rows by address, service and EndTimeUtc at or
        // after the run's start; without this range each run reads every row of its address and service.
        modelBuilder.Entity<Download>()
            .HasIndex(d => new { d.ClientIp, d.Service, d.EndTimeUtc })
            .HasDatabaseName("IX_Downloads_Client_Service_EndTime");

        modelBuilder.Entity<Download>()
            .HasIndex(d => d.StartTimeUtc)
            .HasDatabaseName("IX_Downloads_StartTime")
            .IsDescending(); // For ORDER BY DESC queries

        modelBuilder.Entity<Download>()
            .HasIndex(d => d.IsActive)
            .HasDatabaseName("IX_Downloads_IsActive");

        modelBuilder.Entity<Download>()
            .HasIndex(d => d.EndTimeUtc)
            .HasDatabaseName("IX_Downloads_EndTime");

        // Datasource index for multi-datasource filtering
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.Datasource)
            .HasDatabaseName("IX_Downloads_Datasource");

        // DepotId index for efficient JOINs with SteamDepotMappings
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.DepotId)
            .HasDatabaseName("IX_Downloads_DepotId");

        // EpicAppId index for Epic Games download resolution
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.EpicAppId)
            .HasDatabaseName("IX_Downloads_EpicAppId");

        // XboxAppId index for Xbox / Microsoft Store download resolution (metadata + art lookup)
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.XboxAppId)
            .HasDatabaseName("IX_Downloads_XboxAppId");

        // BattleNetAppId index for the cached-apps check (a server-side EXISTS over Downloads)
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.BattleNetAppId)
            .HasDatabaseName("IX_Downloads_BattleNetAppId");

        // RiotAppId index for the cached-apps check (a server-side EXISTS over Downloads)
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.RiotAppId)
            .HasDatabaseName("IX_Downloads_RiotAppId");

        // Every game removal reads Downloads by the game it is removing, several times over: the
        // depot lookup, the URL collection and the delete all filter on one of these two columns.
        // Without them Postgres reads the whole table for each of those, which is what a removal on
        // a busy install spends its time doing. GameName is the named path (Blizzard, Riot,
        // Xbox), SteamAppId the Steam and Epic one.
        modelBuilder.Entity<Download>()
            .HasIndex(d => d.SteamAppId)
            .HasDatabaseName("IX_Downloads_SteamAppId");

        modelBuilder.Entity<Download>()
            .HasIndex(d => d.GameName)
            .HasDatabaseName("IX_Downloads_GameName");

        // Composite index for dashboard query performance. PostgreSQL serves any leading-column
        // subset from a multi-column btree, so this single index also answers plain
        // (IsEvicted, StartTimeUtc) filters. A separate two-column index on the same leading
        // columns would only add write cost on the highest-churn table.
        modelBuilder.Entity<Download>()
            .HasIndex(d => new { d.IsEvicted, d.StartTimeUtc, d.ClientIp })
            .HasDatabaseName("IX_Downloads_IsEvicted_StartTimeUtc_ClientIp");

        // Log ingest and the history import insert Downloads rows with raw SQL that never names
        // this column, so the default has to exist in a schema built from the model as well as
        // in one built by the migration.
        modelBuilder.Entity<Download>()
            .Property(d => d.IsPrefill)
            .HasDefaultValue(false);

        // SteamDepotMapping indexes. DepotId-only lookups (the depot -> app JOINs in cache
        // detection and removal) are served by the leading column of the unique
        // IX_SteamDepotMappings_DepotId_AppId index declared further below.
        modelBuilder.Entity<SteamDepotMapping>()
            .HasIndex(m => m.AppId)
            .HasDatabaseName("IX_SteamDepotMappings_AppId");

        // LogEntryRecord indexes for performance. (ClientIp, Service) lookups are served by the
        // leading columns of IX_LogEntries_DuplicateCheck declared below, so a separate index on
        // that prefix would only add write cost on the highest-volume ingest table.
        modelBuilder.Entity<LogEntryRecord>()
            .HasIndex(l => l.Timestamp)
            .HasDatabaseName("IX_LogEntries_Timestamp");

        modelBuilder.Entity<LogEntryRecord>()
            .HasIndex(l => l.DownloadId)
            .HasDatabaseName("IX_LogEntries_DownloadId");

        // DownloadHistoryUpgradeService adds md5(COALESCE("HttpRange", '')) as the seventh database
        // index key; EF cannot express it, so do not restore the database index to these six properties.
        modelBuilder.Entity<LogEntryRecord>()
            .HasIndex(l => new { l.ClientIp, l.Service, l.Timestamp, l.Url, l.BytesServed, l.Datasource })
            .HasDatabaseName("IX_LogEntries_DuplicateCheck");

        // Datasource index for multi-datasource filtering
        modelBuilder.Entity<LogEntryRecord>()
            .HasIndex(l => l.Datasource)
            .HasDatabaseName("IX_LogEntries_Datasource");

        // Unique constraint on the combination of DepotId and AppId
        modelBuilder.Entity<SteamDepotMapping>()
            .HasIndex(m => new { m.DepotId, m.AppId })
            .HasDatabaseName("IX_SteamDepotMappings_DepotId_AppId")
            .IsUnique();

        // CachedGameDetection indexes
        // Composite unique index on (SteamAppId, EpicAppId) - matches the FixEpicGameDetectionIndex
        // migration that is already applied to live databases. A single-column unique index on
        // SteamAppId would collapse every Epic AND named (Blizzard/Riot) game, since they all share
        // SteamAppId = 0. Steam rows are distinct by SteamAppId; Epic rows by EpicAppId; named rows
        // are (0, NULL) and coexist via PostgreSQL's NULLS-DISTINCT semantics. Identity-keyed
        // upserts in SaveGamesAsync prevent duplicate named rows; this index is non-load-bearing
        // for named uniqueness but must stay composite so it never blocks SteamAppId = 0 rows.
        modelBuilder.Entity<CachedGameDetection>()
            .HasIndex(c => new { c.SteamAppId, c.EpicAppId })
            .HasDatabaseName("IX_CachedGameDetection_SteamAppId_EpicAppId")
            .IsUnique();

        modelBuilder.Entity<CachedGameDetection>()
            .HasIndex(c => c.LastDetectedUtc)
            .HasDatabaseName("IX_CachedGameDetection_LastDetectedUtc");

        // CachedServiceDetection indexes
        modelBuilder.Entity<CachedServiceDetection>()
            .HasIndex(c => c.ServiceName)
            .HasDatabaseName("IX_CachedServiceDetection_ServiceName")
            .IsUnique();

        modelBuilder.Entity<CachedServiceDetection>()
            .HasIndex(c => c.LastDetectedUtc)
            .HasDatabaseName("IX_CachedServiceDetection_LastDetectedUtc");

        // Corruption results retain completed scan headers per method plus
        // per-service/datasource candidate evidence rows. Deleting a header
        // cascades to its evidence inside the scan transaction.
        modelBuilder.Entity<CachedCorruptionScan>()
            .Property(s => s.DetectionMode)
            .HasConversion(
                mode => mode.ToWireString(),
                value => CorruptionDetectionModeExtensions.Parse(value))
            .HasMaxLength(32);

        modelBuilder.Entity<CachedCorruptionScan>()
            .Property(s => s.ScanMode)
            .HasConversion(
                mode => mode.HasValue ? mode.Value.ToWireString() : null,
                value => ParseStructuralScanMode(value))
            .HasMaxLength(16);

        modelBuilder.Entity<CachedCorruptionScan>()
            .HasIndex(s => s.DetectionMode)
            .HasDatabaseName("IX_CachedCorruptionScans_Current_DetectionMode")
            .HasFilter("\"IsCurrent\"")
            .IsUnique();

        modelBuilder.Entity<CachedCorruptionScan>()
            .HasIndex(s => s.CompletedAtUtc)
            .HasDatabaseName("IX_CachedCorruptionScans_CompletedAtUtc")
            .IsDescending();

        modelBuilder.Entity<CachedCorruptionDetection>()
            .HasOne(c => c.Scan)
            .WithMany(s => s.Candidates)
            .HasForeignKey(c => c.ScanId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<CachedCorruptionDetection>()
            .Property(c => c.CandidatesJson)
            .IsConcurrencyToken();

        modelBuilder.Entity<CachedCorruptionDetection>()
            .HasIndex(c => new { c.ScanId, c.ServiceName, c.DatasourceName })
            .HasDatabaseName("IX_CachedCorruptionDetections_Scan_Service_Datasource")
            .IsUnique();

        // UserAccount - citext gives the username column case-insensitive equality, which is what
        // makes the unique index below reject a second "Admin" once "admin" exists. PostgreSQL has
        // no case-insensitive uniqueness on a plain text column.
        modelBuilder.HasPostgresExtension("citext");

        modelBuilder.Entity<UserAccount>()
            .Property(a => a.Username)
            .HasColumnType("citext");

        // Two names differing only in case are one person to a login lookup.
        modelBuilder.Entity<UserAccount>()
            .HasIndex(a => a.Username)
            .HasDatabaseName("IX_UserAccounts_Username")
            .IsUnique();

        // At most one main admin. A partial unique index is what makes creating the first account
        // atomic: two simultaneous requests both setting IsMainAdmin cannot both commit, where a
        // unique username alone would let two different names through.
        modelBuilder.Entity<UserAccount>()
            .HasIndex(a => a.IsMainAdmin)
            .HasDatabaseName("IX_UserAccounts_IsMainAdmin")
            .HasFilter("\"IsMainAdmin\"")
            .IsUnique();

        // Persist Role the same way UserSession persists SessionType, so the account row and the
        // session it mints store the identical string.
        modelBuilder.Entity<UserAccount>()
            .Property(a => a.Role)
            .HasConversion(new Converters.LowercaseStringEnumConverter<SessionType>());

        // IdentityAuditEntry - store the event as its name, the way the other status enums on
        // append-only tables are stored, so a row stays readable after a member is added.
        modelBuilder.Entity<IdentityAuditEntry>()
            .Property(e => e.Event)
            .HasConversion<string>();

        // The timestamp index the other append-only tables carry (IX_BannedPrefillUsers_BannedAtUtc,
        // IX_PrefillHistoryEntries_StartedAtUtc). Nothing deletes from this one, so it only grows,
        // and adding the index later means rebuilding it over every row written until then.
        modelBuilder.Entity<IdentityAuditEntry>()
            .HasIndex(e => e.PerformedAtUtc)
            .HasDatabaseName("IX_IdentityAuditEntries_PerformedAtUtc");

        modelBuilder.Entity<ScheduleExecution>(execution =>
        {
            execution.Property(item => item.Status).HasConversion<string>();
            execution.Property(item => item.Trigger).HasConversion<string>();
            execution.Property(item => item.ActorKind).HasConversion<string>();
            execution.Property(item => item.Platform).HasConversion<string>();
            execution.Property(item => item.Warning)
                .HasConversion(
                    warning => warning == null ? null : JsonSerializer.Serialize(warning, (JsonSerializerOptions?)null),
                    json => json == null ? null : JsonSerializer.Deserialize<RunWarning>(json, (JsonSerializerOptions?)null))
                .HasMaxLength(4096);
            execution.Property(item => item.FailureReason)
                .HasConversion(
                    reason => reason == null ? null : JsonSerializer.Serialize(reason, (JsonSerializerOptions?)null),
                    json => json == null ? null : JsonSerializer.Deserialize<RunWarning>(json, (JsonSerializerOptions?)null))
                .HasMaxLength(4096);

            execution.HasIndex(item => item.OperationId)
                .HasDatabaseName("IX_ScheduleExecutions_OperationId")
                .IsUnique();

            execution.HasIndex(item => new { item.StartedAt, item.Id })
                .HasDatabaseName("IX_ScheduleExecutions_StartedAt_Id")
                .IsDescending();
        });

        // UserSession - persist SessionType enum as LOWERCASE string (existing rows use "admin"/"guest").
        modelBuilder.Entity<UserSession>()
            .Property(s => s.SessionType)
            .HasConversion(new Converters.LowercaseStringEnumConverter<SessionType>());

        // Stored as its name, like IdentityAuditEntry.Event, so a row stays readable after a member is added.
        modelBuilder.Entity<UserSession>()
            .Property(s => s.SignInMethod)
            .HasConversion<string>();

        // UserSession indexes
        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.SessionTokenHash)
            .HasDatabaseName("IX_UserSessions_SessionTokenHash")
            .IsUnique();

        // Validating a cookie matches either hash in one OR, so leaving this column unindexed made
        // every authenticated request scan the whole session table.
        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.PreviousSessionTokenHash)
            .HasDatabaseName("IX_UserSessions_PreviousSessionTokenHash");

        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.SessionType)
            .HasDatabaseName("IX_UserSessions_SessionType");

        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.ExpiresAtUtc)
            .HasDatabaseName("IX_UserSessions_ExpiresAtUtc");

        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.IsRevoked)
            .HasDatabaseName("IX_UserSessions_IsRevoked");

        // Revoking an account's sessions selects them by account, and this table gains a row per login,
        // so the lookup is indexed for the same reason IX_UserSessions_PreviousSessionTokenHash is.
        // No foreign key on the column: cascading a delete would remove the very sessions that have to
        // survive it to be rejected.
        modelBuilder.Entity<UserSession>()
            .HasIndex(s => s.AccountId)
            .HasDatabaseName("IX_UserSessions_AccountId");

        // UserPreferences configuration
        modelBuilder.Entity<UserPreferences>()
            .HasIndex(p => p.SessionId)
            .HasDatabaseName("IX_UserPreferences_SessionId")
            .IsUnique();

        // Persist RefreshRate? as UPPER-CASE string ("LIVE"/"ULTRA"/"REALTIME"/
        // "STANDARD"/"RELAXED"/"SLOW") so existing DB rows round-trip unchanged.
        modelBuilder.Entity<UserPreferences>()
            .Property(p => p.RefreshRate)
            .HasConversion(
                v => v.HasValue ? v.Value.ToWireString() : null,
                s => RefreshRateExtensions.TryParseWire(s));

        // Configure one-to-one relationship between UserSession and UserPreferences
        modelBuilder.Entity<UserSession>()
            .HasOne(s => s.Preferences)
            .WithOne(p => p.Session)
            .HasForeignKey<UserPreferences>(p => p.SessionId)
            .OnDelete(DeleteBehavior.Cascade);

        // Event indexes
        modelBuilder.Entity<Event>()
            .HasIndex(e => e.StartTimeUtc)
            .HasDatabaseName("IX_Events_StartTimeUtc");

        modelBuilder.Entity<Event>()
            .HasIndex(e => e.EndTimeUtc)
            .HasDatabaseName("IX_Events_EndTimeUtc");

        // ClientGroup configuration
        modelBuilder.Entity<ClientGroup>()
            .HasIndex(cg => cg.Nickname)
            .HasDatabaseName("IX_ClientGroups_Nickname")
            .IsUnique();

        // ClientGroupMember configuration
        modelBuilder.Entity<ClientGroupMember>()
            .HasIndex(cgm => cgm.ClientIp)
            .HasDatabaseName("IX_ClientGroupMembers_ClientIp")
            .IsUnique(); // One IP can only belong to one group

        modelBuilder.Entity<ClientGroupMember>()
            .HasIndex(cgm => cgm.ClientGroupId)
            .HasDatabaseName("IX_ClientGroupMembers_ClientGroupId");

        // Configure one-to-many relationship
        modelBuilder.Entity<ClientGroupMember>()
            .HasOne(cgm => cgm.ClientGroup)
            .WithMany(cg => cg.Members)
            .HasForeignKey(cgm => cgm.ClientGroupId)
            .OnDelete(DeleteBehavior.Cascade);

        // BannedPrefillUser configuration
        modelBuilder.Entity<BannedPrefillUser>()
            .HasIndex(b => b.Username)
            .HasDatabaseName("IX_BannedPrefillUsers_Username");

        modelBuilder.Entity<BannedPrefillUser>()
            .HasIndex(b => b.BannedUserId)
            .HasDatabaseName("IX_BannedPrefillUsers_BannedUserId");

        modelBuilder.Entity<BannedPrefillUser>()
            .HasIndex(b => b.BannedAtUtc)
            .HasDatabaseName("IX_BannedPrefillUsers_BannedAtUtc");

        modelBuilder.Entity<BannedPrefillUser>()
            .HasIndex(b => b.IsLifted)
            .HasDatabaseName("IX_BannedPrefillUsers_IsLifted");

        // PrefillSession configuration
        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.SessionId)
            .HasDatabaseName("IX_PrefillSessions_SessionId")
            .IsUnique();

        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.CreatedBySessionId)
            .HasDatabaseName("IX_PrefillSessions_CreatedBySessionId");

        // CreatedBySessionId is a UserSession.Id (Guid) stored in the existing varchar(100) column.
        // Use HasConversion to bridge C# Guid <-> stored string. Empty / unparsable rows read as Guid.Empty (no throw).
        modelBuilder.Entity<PrefillSession>()
            .Property(p => p.CreatedBySessionId)
            .HasMaxLength(100)
            .HasColumnType("character varying(100)")
            .HasConversion(
                g => g == Guid.Empty ? string.Empty : g.ToString(),
                s => string.IsNullOrEmpty(s) ? Guid.Empty : GuidOrEmpty(s));

        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.ContainerId)
            .HasDatabaseName("IX_PrefillSessions_ContainerId");

        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.AccountUsername)
            .HasDatabaseName("IX_PrefillSessions_AccountUsername");

        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.Status)
            .HasDatabaseName("IX_PrefillSessions_Status");

        modelBuilder.Entity<PrefillSession>()
            .Property(p => p.Platform)
            .HasConversion<string>()
            .HasDefaultValue(PrefillPlatform.Steam);

        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.Platform)
            .HasDatabaseName("IX_PrefillSessions_Platform");

        modelBuilder.Entity<PrefillSession>()
            .HasIndex(p => p.CreatedAtUtc)
            .HasDatabaseName("IX_PrefillSessions_CreatedAtUtc");

        // PrefillHistoryEntry configuration
        modelBuilder.Entity<PrefillHistoryEntry>()
            .HasIndex(h => h.SessionId)
            .HasDatabaseName("IX_PrefillHistoryEntries_SessionId");

        modelBuilder.Entity<PrefillRun>()
            .HasOne(r => r.Session).WithMany().HasForeignKey(r => r.SessionId)
            .HasPrincipalKey(s => s.SessionId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PrefillRun>()
            .Property(r => r.Revision).IsConcurrencyToken();
        modelBuilder.Entity<PrefillRun>()
            .HasIndex(r => new { r.SessionId, r.CompletedAtUtc });
        // The token is the run's id, written by the Rust log ingest, never generated here.
        modelBuilder.Entity<PrefillAddressProbe>(probe =>
        {
            probe.ToTable("PrefillAddressProbes");
            probe.HasKey(entry => entry.Token);
            probe.Property(entry => entry.Token).ValueGeneratedNever();
        });
        modelBuilder.Entity<PrefillHistoryEntry>()
            .HasOne(h => h.Run).WithMany().HasForeignKey(h => h.RunId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<PrefillHistoryEntry>()
            .HasIndex(h => new { h.RunId, h.AppId }).IsUnique()
            .HasFilter("\"RunId\" IS NOT NULL");

        modelBuilder.Entity<PrefillHistoryEntry>()
            .HasIndex(h => h.AppId)
            .HasDatabaseName("IX_PrefillHistoryEntries_AppId");

        modelBuilder.Entity<PrefillHistoryEntry>()
            .HasIndex(h => h.StartedAtUtc)
            .HasDatabaseName("IX_PrefillHistoryEntries_StartedAtUtc");

        // Configure one-to-many relationship
        modelBuilder.Entity<PrefillHistoryEntry>()
            .HasOne(h => h.Session)
            .WithMany(s => s.PrefillHistory)
            .HasForeignKey(h => h.SessionId)
            .HasPrincipalKey(s => s.SessionId)
            .OnDelete(DeleteBehavior.Cascade);

        // CacheSnapshot configuration - index for time-based queries
        modelBuilder.Entity<CacheSnapshot>()
            .HasIndex(c => c.TimestampUtc)
            .HasDatabaseName("IX_CacheSnapshots_TimestampUtc");

        modelBuilder.Entity<EvictionScanCheckpoint>(checkpoint =>
        {
            checkpoint.HasKey(entry => entry.OperationId);
            checkpoint.Property(entry => entry.OperationId).ValueGeneratedNever();
        });

        // EpicGameMapping indexes
        modelBuilder.Entity<EpicGameMapping>()
            .HasIndex(m => m.AppId)
            .HasDatabaseName("IX_EpicGameMappings_AppId")
            .IsUnique();

        modelBuilder.Entity<EpicGameMapping>()
            .HasIndex(m => m.Name)
            .HasDatabaseName("IX_EpicGameMappings_Name");

        modelBuilder.Entity<EpicGameMapping>()
            .HasIndex(m => m.DiscoveredAtUtc)
            .HasDatabaseName("IX_EpicGameMappings_DiscoveredAtUtc");

        // EpicCdnPattern indexes
        modelBuilder.Entity<EpicCdnPattern>()
            .HasIndex(p => p.AppId)
            .HasDatabaseName("IX_EpicCdnPatterns_AppId");

        modelBuilder.Entity<EpicCdnPattern>()
            .HasIndex(p => p.ChunkBaseUrl)
            .HasDatabaseName("IX_EpicCdnPatterns_ChunkBaseUrl")
            .IsUnique();

        // XboxGameMapping indexes
        modelBuilder.Entity<XboxGameMapping>()
            .HasIndex(m => m.ProductId)
            .HasDatabaseName("IX_XboxGameMappings_ProductId")
            .IsUnique();

        modelBuilder.Entity<XboxGameMapping>()
            .HasIndex(m => m.Title)
            .HasDatabaseName("IX_XboxGameMappings_Title");

        modelBuilder.Entity<XboxGameMapping>()
            .HasIndex(m => m.DiscoveredAtUtc)
            .HasDatabaseName("IX_XboxGameMappings_DiscoveredAtUtc");

        // XboxCdnPattern indexes
        modelBuilder.Entity<XboxCdnPattern>()
            .HasIndex(p => p.ProductId)
            .HasDatabaseName("IX_XboxCdnPatterns_ProductId");

        modelBuilder.Entity<XboxCdnPattern>()
            .HasIndex(p => p.UrlFragment)
            .HasDatabaseName("IX_XboxCdnPatterns_UrlFragment")
            .IsUnique();

        // GameImage indexes
        modelBuilder.Entity<GameImage>()
            .HasIndex(g => new { g.AppId, g.Service })
            .HasDatabaseName("IX_GameImages_AppId_Service")
            .IsUnique();

        // Enum → string conversions (no schema change - column type stays varchar)
        modelBuilder.Entity<PrefillSession>()
            .Property(s => s.Status)
            .HasConversion<string>();

        modelBuilder.Entity<PrefillHistoryEntry>()
            .Property(e => e.Status)
            .HasConversion<string>();
    }

    /// <summary>
    /// Parses a string to a Guid, returning Guid.Empty for any non-canonical / legacy rows.
    /// Used by EF value converter for PrefillSession.CreatedBySessionId so old varchar rows
    /// containing empty strings or invalid values do not throw on load.
    /// </summary>
    private static Guid GuidOrEmpty(string s)
        => Guid.TryParse(s, out var parsed) ? parsed : Guid.Empty;

    private static StructuralScanMode? ParseStructuralScanMode(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return StructuralScanModeExtensions.TryParseWire(value, out var mode)
            ? mode
            : throw new InvalidOperationException($"Unknown persisted structural scan mode '{value}'");
    }
}
