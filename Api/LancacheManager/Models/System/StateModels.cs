// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json.Serialization;
using LancacheManager.Infrastructure.Services.Scheduling;

namespace LancacheManager.Models;

/// <summary>
/// Every clock setting the app recognizes, and the list a guest gets when an admin has not narrowed it.
/// "utc" carries no 12/24 half because UTC has no 12-hour face worth offering, so it is one entry where
/// the server and local clocks are two each. It lives here because the state defaults, the persisted
/// defaults and the endpoint that validates an admin's choice all have to agree on it, and they drifted
/// apart while each held its own copy.
/// </summary>
public static class TimeFormats
{
    public static readonly IReadOnlyList<string> All =
        new[] { "server-24h", "server-12h", "local-24h", "local-12h", "utc" };
}

/// <summary>
/// Persisted order for a platform's owed persistent prefill login clear.
/// </summary>
public sealed record PersistentLoginClearOrder(
    [property: JsonRequired] DateTime OrderedAtUtc,
    Guid? WipeCallerAccountId = null);

/// <summary>
/// Application state model (with decrypted sensitive fields in memory)
/// </summary>
public class AppState
{
    public AccessSettings Access { get; set; } = new();
    public LogProcessingState LogProcessing { get; set; } = new();
    public DepotProcessingState DepotProcessing { get; set; } = new();
    // LEGACY: CacheClearOperations moved to separate file (data/operations/cache_operations.json)
    [JsonIgnore]
    public List<CacheClearOperation> CacheClearOperations { get; set; } = new();
    // LEGACY: OperationStates moved to separate file (data/operations/operation_history.json)
    [JsonIgnore]
    public List<OperationState> OperationStates { get; set; } = new();
    public bool SetupCompleted { get; set; } = false;
    public DateTime? LastPicsCrawl { get; set; }
    // Null permits legacy JSON fallback; zero explicitly records no committed baseline.
    public uint? LastPicsChangeNumber { get; set; }
    // When a full PICS crawl last finished, kept apart from LastPicsCrawl because that one is
    // stamped by every successful mode, so it cannot answer "when was the last
    // FULL crawl". Hybrid mode reads this to decide whether the run it is about to start is the
    // weekly full one. Null means no full crawl has been recorded, so the next hybrid run is full.
    public DateTime? LastFullPicsCrawl { get; set; }
    // Last completed Status Check sweep result, so GET api/status-check survives a restart.
    public StatusCheckResult? StatusCheckResult { get; set; }
    // User-selected DNS resolver mode for Status Check ("auto" | "bridge" | "host"). Default "auto".
    public string StatusCheckResolverMode { get; set; } = "auto";
    public DateTime? EpicMappingLastCollection { get; set; } // Last time the Epic catalog/CDN patterns were collected
    public int TopGameCount { get; set; } = 50; // How many games /metrics reports per per-game gauge
    public int MetricsUpdateIntervalSeconds { get; set; } = 15; // How often the /metrics figures are collected
    // Values are true (incremental), false (full) or "github". A fresh install starts on "github"
    // because it is the only mode that can succeed there: incremental has no depot baseline to diff
    // against, and full cannot enumerate app ids without a working Steam Web API. Installs that
    // already chose a mode keep it, since the stored value is present in state.json.
    public object CrawlIncrementalMode { get; set; } = "github";
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
    public bool HasDataLoaded { get; set; } = false;
    public bool HasProcessedLogs { get; set; } = false; // Track if logs have been processed at least once
    public int? GuestSessionDurationHours { get; set; } // null = no UI override; merged via SessionService.GetGuestDurationHours()
    public bool GuestModeLocked { get; set; } = false; // When true, guest mode login is disabled
    public const string DefaultThemeId = "dark-default";
    public string? DefaultGuestTheme { get; set; } = DefaultThemeId; // Default theme for guest users
    [JsonConverter(typeof(RefreshRateWireConverter))]
    public RefreshRate RefreshRate { get; set; } = RefreshRate.Standard; // Default to 10 seconds (LIVE, ULTRA, REALTIME, STANDARD, RELAXED, SLOW)
    [JsonConverter(typeof(RefreshRateWireConverter))]
    public RefreshRate DefaultGuestRefreshRate { get; set; } = RefreshRate.Standard; // Default refresh rate for guest users
    public bool GuestRefreshRateLocked { get; set; } = true; // When true, guests cannot change their refresh rate

    // The session every cookie-less caller runs as while authentication is disabled. Clock and guest
    // refresh-rate preferences hang off a session id, so minting a new session on each start orphaned
    // them and the header fell back to defaults after every restart. Only the id is kept: the raw token
    // is a credential and is reissued on startup instead of stored.
    public Guid? SharedAdminSessionId { get; set; }

    // The session every X-Api-Key caller runs as, kept so a restart uses it again. Only the id is
    // kept; the key authenticates each request.
    public Guid? ApiKeySessionId { get; set; }

    // Default guest preferences (applied to new guest sessions)
    public bool DefaultGuestUseLocalTimezone { get; set; } = false;
    public bool DefaultGuestUseUtcTimezone { get; set; } = false;
    public bool DefaultGuestUse24HourFormat { get; set; } = true;
    public bool DefaultGuestSharpCorners { get; set; } = false;
    public bool DefaultGuestDisableTooltips { get; set; } = false;
    public bool DefaultGuestShowDatasourceLabels { get; set; } = true;
    public bool DefaultGuestShowClientNicknames { get; set; } = false;

    // Allowed time formats for guests (e.g., ["server-24h", "server-12h", "local-24h", "local-12h", "utc"])
    // If empty or null, all formats are allowed
    public List<string> AllowedTimeFormats { get; set; } = new(TimeFormats.All);

    // Marks that the one-time offer of "utc" to installs that predate it has run. Persisted so a restart
    // never reruns it and cannot put "utc" back after an admin removes it on purpose.
    public bool UtcTimeFormatMigrated { get; set; } = false;

    // Marks that the one-time copy of the Steam guest thread limit into the Battle.net and Riot limits has
    // run. Persisted so a restart never reruns it and cannot overwrite a "no limit" an admin chose later.
    public bool GuestThreadLimitsSeeded { get; set; } = false;

    // Marks that the one-time removal of the saved prefill rules has run, which leaves prefill traffic
    // at Count. Persisted so a restart never reruns it and cannot delete the setting an admin picked later.
    public bool PrefillRulesMigrated { get; set; } = false;

    // Guest prefill permissions - controls access to the Prefill tab for guests
    public bool GuestPrefillEnabledByDefault { get; set; } = false; // Whether new guests get prefill access by default
    public int GuestPrefillDurationHours { get; set; } = 2; // Default duration for prefill access (1 or 2 hours); also caps that service's guest container lifetime.

    // Validity window (days, 1-365) for a persistent admin login before re-login is required.
    // Default 90. See StateService.GetAdminPersistentLoginValidityDays.
    public int AdminPersistentLoginValidityDays { get; set; } = 90;

    // Prefill panel default settings
    public List<string> DefaultPrefillOperatingSystems { get; set; } = new() { "windows", "linux", "macos" };
    public string DefaultPrefillMaxConcurrency { get; set; } = "default";
    // Steam download mode for prefill runs: "full" or "incremental".
    public string DefaultPrefillMode { get; set; } = "full";
    // Languages every Riot prefill downloads: values of RiotLanguages.All, never empty.
    public List<string> DefaultPrefillLanguages { get; set; } = new() { "en" };

    // Id of the cache record the prefill daemons compare against; replaced when the cache is cleared or repaired.
    public string? CacheGeneration { get; set; }

    // When CacheGeneration last changed; a state file of an older version holds none.
    public DateTime? CacheGenerationChangedAtUtc { get; set; }

    // 12-hex identifier minted once per install to isolate persistent prefill containers and login volumes across installs sharing one Docker host.
    public string? PrefillInstallId { get; set; }

    // Per-platform persistent prefill auth volume name stored on first use (keyed by PrefillPlatform name).
    public Dictionary<string, string> PersistentPrefillVolumes { get; set; } = new();

    // Platforms whose persistent prefill login clear is owed, paired with the order time and optional wipe caller id.
    public Dictionary<string, PersistentLoginClearOrder> PersistentLoginClearsOwed { get; set; } = new();

    // Max thread count limit for guest users (null = no limit)
    public int? DefaultGuestMaxThreadCount { get; set; } = null;

    // Epic prefill settings
    public bool EpicGuestPrefillEnabledByDefault { get; set; } = false;
    public int EpicGuestPrefillDurationHours { get; set; } = 2;
    public int? EpicDefaultGuestMaxThreadCount { get; set; } = null;

    // Battle.net prefill settings (anonymous service - default-grant flag only gates feature access)
    public bool BattleNetGuestPrefillEnabledByDefault { get; set; } = false;
    public int BattleNetGuestPrefillDurationHours { get; set; } = 2;
    public int? BattleNetDefaultGuestMaxThreadCount { get; set; } = null;

    // Riot prefill settings (anonymous service - default-grant flag only gates feature access)
    public bool RiotGuestPrefillEnabledByDefault { get; set; } = false;
    public int RiotGuestPrefillDurationHours { get; set; } = 2;
    public int? RiotDefaultGuestMaxThreadCount { get; set; } = null;

    // Xbox prefill settings (login-required service - mirrors Epic, has a thread limit)
    public bool XboxGuestPrefillEnabledByDefault { get; set; } = false;
    public int XboxGuestPrefillDurationHours { get; set; } = 2;
    public int? XboxDefaultGuestMaxThreadCount { get; set; } = null;

    // PICS viability check caching (prevents repeated Steam API calls)
    public bool RequiresFullScan { get; set; } = false; // True if Steam requires full scan due to large change gap
    public DateTime? LastViabilityCheck { get; set; } // When we last checked with Steam
    public uint LastViabilityCheckChangeNumber { get; set; } = 0; // Change number at time of last check
    public uint ViabilityChangeGap { get; set; } = 0; // Change gap at time of last check

    // Metrics authentication toggle (null = use env var default, true/false = UI override)
    public bool? RequireAuthForMetrics { get; set; } = null;

    // Client IPs to exclude from stats calculations
    public List<string> ExcludedClientIps { get; set; } = new();

    // Client IP exclusion rules (mode controls stats-only vs hide)
    public List<ClientExclusionRule> ExcludedClientRules { get; set; } = new();

    // Evicted data display mode. Stored as the wire string ("show"/"hide"/"showClean"/"remove")
    // for backward compatibility with older state.json files.
    [JsonConverter(typeof(EvictedDataModeWireConverter))]
    public EvictedDataMode EvictedDataMode { get; set; } = EvictedDataMode.Show;

    // Whether the eviction scan shows the universal notification bar (false = silent/no notification)
    public bool EvictionScanNotifications { get; set; } = false;

    // Whether client addresses are looked up on the network's DNS server and shown by name.
    // Off by default: a network without reverse DNS entries can be slow to answer.
    public bool ClientHostnameLookup { get; set; } = false;

    // The old switch that left prefill traffic out of served, saved, hit ratio and client numbers.
    // Nothing reads it and it is only ever written false; it stays so the stored value is not dropped.
    public bool SeparatePrefillTraffic { get; set; } = false;

    // Per datasource name, the ingest start time of the last log pass whose prefill marking finished.
    // A run that ended before it was marked then, so a restart does not read it again.
    public Dictionary<string, DateTime> PrefillMarkingCursorsUtc { get; set; } = new();

    // The cache slice size in bytes. Null means Auto (taken from the detected slices).
    public long? CacheSliceSizeBytes { get; set; }

    // How game and service removals locate cache slices on disk. Defaults to Thorough.
    public CacheRemovalMode CacheRemovalMode { get; set; } = CacheRemovalMode.Thorough;

    // How a cache clear deletes the files. Defaults to Preserve.
    public CacheDeleteMode CacheDeleteMode { get; set; } = CacheDeleteMode.Preserve;

    // The DNS server an admin named for those lookups, asked ahead of any that were discovered.
    // Null means work one out from the host's network configuration and Docker.
    public string? ClientHostnameResolver { get; set; }

    // Whether guest sessions are shown client machine names. Off by default: a guest is given a
    // view of the cache, not an inventory of who is on the network.
    public bool ClientHostnameGuestAccess { get; set; } = false;

    // Whether the lookup may ask the .1 and .254 of each client's own subnet. On by default,
    // because that is where a home router publishes the names it hands out over DHCP. Switch it
    // off on a network where the app should only talk to servers someone configured.
    public bool ClientHostnameRouterLookup { get; set; } = true;

    // Whether the lookup may ask Docker which containers publish DNS, and the Docker host itself.
    // On by default. Switch it off to keep the lookup away from the Docker socket entirely.
    public bool ClientHostnameDockerLookup { get; set; } = true;

    // Setup wizard state (persisted for resumption across page refreshes)
    [JsonConverter(typeof(SetupStepWireConverter))]
    public SetupStep? CurrentSetupStep { get; set; }
    [JsonConverter(typeof(DataSourceChoiceWireConverter))]
    public DataSourceChoice? DataSourceChoice { get; set; }
    public string? CompletedPlatforms { get; set; } // JSON string: {"steam":"github"|"steam"|null,"epic":true|false}

    // LEGACY: SteamAuth has been migrated to separate file (data/security/steam_auth/credentials.json)
    // This property is kept temporarily for backward compatibility during migration.
    // Excluded from state.json once null (always, after migration); RefreshToken is encrypted on
    // disk - StateService swaps in an encrypted copy before serializing and decrypts on load.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SteamAuthState? SteamAuth { get; set; }

    // Per-service interval overrides (keyed by ServiceKey, value in hours)
    public Dictionary<string, double> ServiceIntervals { get; set; } = new();

    // Positive per-datasource cache-size limits in bytes. Missing entries use automatic detection.
    public Dictionary<string, long> DatasourceCacheSizeOverrides { get; set; } = new();

    // Per-service "run on startup" overrides (keyed by ServiceKey).
    // Absent key = use the service's hardcoded DefaultRunOnStartup. The user controls
    // this via the Schedules UI and the value is loaded by each service in its constructor.
    public Dictionary<string, bool> ServiceRunOnStartup { get; set; } = new();

    // Per-service notification-mode overrides (keyed by ServiceKey).
    // Absent key = use the service's hardcoded DefaultNotificationMode. The user controls this via
    // the Schedules UI and the value is loaded by each service in its constructor.
    public Dictionary<string, NotificationMode> ServiceNotificationMode { get; set; } = new();

    // Per-service custom schedules (keyed by ServiceKey). Absent key = the service runs on its
    // interval exactly as before; a present one replaces the interval as the source of the next run
    // time. Stored beside ServiceIntervals rather than inside it because the interval is kept intact,
    // so clearing the schedule puts the service straight back on the cadence it had.
    public Dictionary<string, CustomSchedule> ServiceCustomSchedule { get; set; } = new();

    // Per-service notification-DISPLAY-mode overrides (keyed by ServiceKey): full card vs condensed
    // status line in the universal notification bar. Absent key = GlobalNotificationDisplayMode below.
    // Pure UI display state - no service reads this, so it has no per-service compiled default.
    public Dictionary<string, NotificationDisplayMode> ServiceNotificationDisplayMode { get; set; } = new();

    // How every notification without a style of its own renders, schedules without an override
    // included. One value rather than a key per notification type, because the setting is "the
    // default" and the overrides above are what vary. A state file written before this setting
    // existed has no value here, and the initializer is what makes those installs read as Condensed.
    public NotificationDisplayMode GlobalNotificationDisplayMode { get; set; } = NotificationDisplayMode.Condensed;

    // The scan the game detection schedule runs. Not keyed by ServiceKey like the settings above
    // because game detection is the only schedule that has one - a dictionary that can only ever
    // hold a single key would invite writing the others. A state file written before this setting
    // existed has no value here, and the initializer is what makes those installs read as Full.
    public GameDetectionScanMode GameDetectionScanMode { get; set; } = GameDetectionScanMode.Full;

    // When a full game detection scan last finished, which is what hybrid mode counts its week from.
    // Kept apart from the schedule's own LastRunUtc because that one is stamped by every mode and so
    // cannot answer "when was the last FULL scan". Null means no full scan has been recorded, so the
    // next hybrid run is full.
    public DateTime? GameDetectionLastFullScanUtc { get; set; }

    // What the last successful cache clear in each delete mode ("preserve" / "full" / "rsync")
    // actually took. The scanner's own estimate comes from deleting freshly written 11-byte files,
    // which is page-cache-hot work that runs several times faster than unlinking a cold cache on a
    // NAS. A real clear is the only measurement that includes that cost, so its rate wins.
    public Dictionary<string, CacheClearRate> CacheClearRates { get; set; } = new();

    // Set the first time the legacy EvictionScanNotifications flag is migrated into
    // ServiceNotificationMode["cacheReconciliation"]. Absence of the per-service key alone can't
    // tell "never migrated" apart from "user reset to defaults" - Reset to Defaults removes the
    // key but must NOT be reinterpreted as an unmigrated install on the next load, or the legacy
    // flag would keep resurrecting the old value every restart. Never cleared by a reset.
    public bool EvictionNotificationsMigrated { get; set; } = false;

    // Scheduled prefill configuration (per-service settings + per-run runtime guards).
    // NOTE: the schedule INTERVAL itself is stored in ServiceIntervals["scheduledPrefill"]
    // (hours) like every other ConfigurableScheduledService; this object never holds the interval.
    // Always non-null in memory: StateService default-constructs and validates it via
    // ScheduledPrefillConfigFactory at the read/write boundaries.
    public ScheduledPrefillConfigDto ScheduledPrefill { get; set; } = ScheduledPrefillConfigFactory.CreateDefault();

    // Per-service scheduled-prefill last-run timestamps (UTC), keyed by PrefillPlatform name
    // (e.g. "Steam"). Drives the independent per-service due-check + next-run computation and is
    // durable across restart (state.json) so a recurring service is never double-run or skipped.
    // NOTE: this is the SCHEDULE BASIS, not the display "last run" - it is stamped on first-run
    // anchoring (enable/save/load/reset) and advanced on every poll attempt (including skips), so it
    // can hold a time before the service has ever genuinely run. Use ScheduledPrefillServiceLastActualRunUtc
    // for the honest "Last run" the UI shows.
    public Dictionary<string, DateTime> ScheduledPrefillServiceLastRunUtc { get; set; } = new();

    // Per-service timestamp (UTC) of the last time a service GENUINELY ran (its persistent container
    // actually engaged a prefill), keyed by PrefillPlatform name. Stamped ONLY on a real run - never on
    // anchoring or a skip/needs-login attempt - so the schedule view shows "Never" until a service has
    // truly run at least once. Durable across restart.
    public Dictionary<string, DateTime> ScheduledPrefillServiceLastActualRunUtc { get; set; } = new();

    /// <summary>
    /// Member-for-member copy for StateService's save path: the wire form differs from the cached
    /// in-memory state in a few fields (encrypted SteamAuth token, rebuilt legacy IP list,
    /// normalized overrides), so serialization works on a copy and never mutates the live state.
    /// </summary>
    public AppState ShallowClone() => (AppState)MemberwiseClone();
}

/// <summary>
/// Steam authentication state (legacy - kept for backward compatibility during migration)
/// </summary>
public class SteamAuthState
{
    public SteamAuthMode Mode { get; set; } = SteamAuthMode.Anonymous;
    public string? Username { get; set; }
    public string? RefreshToken { get; set; } // Decrypted in memory, encrypted in storage
    // NOTE: GuardData removed - modern Steam auth uses refresh tokens only
    public DateTime? LastAuthenticated { get; set; }
}

/// <summary>
/// Log processing state for tracking log file positions
/// </summary>
public class LogProcessingState
{
    /// <summary>
    /// Legacy single position (for backward compatibility with single datasource).
    /// Use DatasourcePositions for multi-datasource support.
    /// </summary>
    public long Position { get; set; } = 0;

    /// <summary>
    /// Per-datasource log positions. Key is datasource name, value is line number.
    /// </summary>
    public Dictionary<string, long> DatasourcePositions { get; set; } = new();

    /// <summary>
    /// Per-datasource total line counts. Key is datasource name, value is total lines.
    /// Populated by Rust processor to avoid C# recounting.
    /// </summary>
    public Dictionary<string, long> DatasourceTotalLines { get; set; } = new();

    /// <summary>
    /// Per-datasource, per-source-stem series offsets (outer key: datasource name; inner
    /// key: logical stem like "access.log" or "steam-access.log"). Each value is one
    /// offset into that stem's oldest-to-newest rotation series. Persisted only from a
    /// validated completed / completed_with_warnings terminal checkpoint.
    /// </summary>
    public Dictionary<string, Dictionary<string, long>> DatasourceSourcePositions { get; set; } = new();

    // Datasources the install's first start still has to seed from SeedPendingSinceUtc onward. Null until the
    // first start lists them, so no later start lists them again. A datasource leaves the set when any of
    // its positions is written or when a start reaches it without seeding it. Kept across restarts so a
    // stop during seeding keeps the first-start cutoff and does not import the backlog of the ones left.
    public HashSet<string>? SeedPendingDatasources { get; set; }

    // Every datasource listed so far on an install whose first start searched the folders for them. A folder that
    // could not be read, or a cache still empty, hides a datasource from that search, so a later start adds the
    // names it finds. Null: the list above is final.
    public HashSet<string>? SeedListedDatasources { get; set; }

    // UTC time when the install's first start first tried to seed logs; used by every pending datasource
    // so lines written while a log mount stalls are imported once it answers.
    public DateTime? SeedPendingSinceUtc { get; set; }

    /// <summary>
    /// Per-datasource ingestion diagnostics from the most recent run that examined
    /// meaningful new input (warnings are never cleared by a no-op run).
    /// </summary>
    public Dictionary<string, LogIngestDiagnostics> DatasourceDiagnostics { get; set; } = new();

    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Diagnostic counters from one Rust log-processor run, persisted per datasource so the
/// UI can explain a zero-ingest run instead of reporting truthful-looking empty success.
/// </summary>
public class LogIngestDiagnostics
{
    public string Layout { get; set; } = string.Empty;
    public string TerminalStatus { get; set; } = string.Empty;
    public long UnparsedLines { get; set; }
    public long HintlessHttpDetailedLines { get; set; }
    public long SkippedFallbackLines { get; set; }
    public long InvalidEncodingLines { get; set; }
    public long RecognizedIgnoredLines { get; set; }
    public long IncompleteFinalRecords { get; set; }
    public List<string> FilesWithErrors { get; set; } = new();
    /// <summary>
    /// Set by the live monitor while a datasource directory has no access-log sources at
    /// all; cleared when a source reopens successfully. Independent of run counters.
    /// </summary>
    public string? MissingSourcesMessage { get; set; }
    public DateTime LastRunUtc { get; set; }
}

/// <summary>
/// Depot processing state for tracking Steam depot crawling progress.
/// </summary>
public class DepotProcessingState
{
    public bool IsActive { get; set; } = false;
    public DepotScanPhase Status { get; set; } = DepotScanPhase.Idle;
    public int TotalApps { get; set; } = 0;
    public int ProcessedApps { get; set; } = 0;
    public int TotalBatches { get; set; } = 0;
    public int ProcessedBatches { get; set; } = 0;
    public double ProgressPercent { get; set; } = 0;
    public int DepotMappingsFound { get; set; } = 0;
    public DateTime? StartTime { get; set; }
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
    public uint LastChangeNumber { get; set; } = 0;
    public List<uint> RemainingApps { get; set; } = new();
}

/// <summary>
/// Cache clear operation tracking
/// </summary>
public class CacheClearOperation
{
    [System.Text.Json.Serialization.JsonConverter(typeof(LancacheManager.Infrastructure.Json.TolerantGuidJsonConverter))]
    public Guid Id { get; set; }
    public OperationStatus Status { get; set; } = OperationStatus.Running;
    public string Message { get; set; } = string.Empty;
    public int Progress { get; set; } = 0;
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public string? Error { get; set; }
    public string? DatasourceName { get; set; }
}

/// <summary>
/// One completed cache clear as measured on the wall clock: files removed and seconds taken.
/// </summary>
public class CacheClearRate
{
    public long FilesDeleted { get; set; }
    public double DurationSeconds { get; set; }
}

/// <summary>
/// General operation state tracking - persisted row in <c>data/operations/operation_history.json</c>.
/// Reads tolerate legacy snake_case ("log_processing") and camelCase ("logProcessing") values on
/// the <see cref="Type"/> field via <see cref="OperationTypeJsonConverter"/>; writes emit the
/// canonical camelCase wire string.
/// </summary>
public class OperationState
{
    [System.Text.Json.Serialization.JsonConverter(typeof(LancacheManager.Infrastructure.Json.TolerantGuidJsonConverter))]
    public Guid Id { get; set; }
    public OperationType Type { get; set; }
    public OperationStatus Status { get; set; } = OperationStatus.Running;
    public object? Data { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
