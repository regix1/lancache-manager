// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Text.Json;
using System.Text.Json.Serialization;
using LancacheManager.Core.Services.SteamPrefill;
using LancacheManager.Infrastructure.Services.Scheduling;

namespace LancacheManager.Models;

/// <summary>
/// Per-service prefill preset chosen for a scheduled run.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScheduledPrefillPreset>))]
public enum ScheduledPrefillPreset
{
    All,
    Recent,
    Top
}

/// <summary>
/// Target operating system filter for a scheduled prefill run.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScheduledPrefillOperatingSystem>))]
public enum ScheduledPrefillOperatingSystem
{
    Windows,
    Linux,
    Macos
}

/// <summary>
/// Concurrency selection mode for a scheduled prefill run.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScheduledPrefillMaxConcurrencyMode>))]
public enum ScheduledPrefillMaxConcurrencyMode
{
    Auto,
    Fixed
}

/// <summary>
/// Controls what happens to a persistent prefill container and its saved login across a
/// manager restart. Serialized as camelCase strings on the wire ("killOnRestart",
/// "keepAcrossRestart", "fullPersistence") to match the frontend's JSON contract - see
/// <see cref="PersistenceModeJsonConverter"/> for why a dedicated converter (not the bare
/// <c>JsonStringEnumConverter&lt;TEnum&gt;</c> attribute used elsewhere in this file) is
/// required to actually get camelCase here.
/// </summary>
[JsonConverter(typeof(PersistenceModeJsonConverter))]
public enum PersistenceMode
{
    /// <summary>
    /// Today's behavior: on manager shutdown the container is stopped, its login is erased,
    /// and the container is removed.
    /// </summary>
    KillOnRestart,

    /// <summary>
    /// Default for new and migrated installs. On manager shutdown the container is left
    /// running with its login intact and is re-adopted on the next start. A container that
    /// died while the manager was down still gets today's stopped-container cleanup and a
    /// fresh login on its next create.
    /// </summary>
    KeepAcrossRestart,

    /// <summary>
    /// Like <see cref="KeepAcrossRestart"/>, but a container that died while the manager was
    /// down is also recreated automatically, and its saved login is preserved (the fresh-login
    /// guard is skipped) so the daemon self-authenticates from its named volume.
    /// </summary>
    FullPersistence
}

/// <summary>
/// Serializes <see cref="PersistenceMode"/> as camelCase strings ("killOnRestart",
/// "keepAcrossRestart", "fullPersistence"). The bare <c>JsonStringEnumConverter&lt;TEnum&gt;</c>
/// attribute (used elsewhere in this file for <see cref="ScheduledPrefillPreset"/> etc.) ignores
/// the globally-configured <c>PropertyNamingPolicy</c> and emits PascalCase member names instead
/// (confirmed by <c>ScheduledPrefillPreset</c>'s own frontend mirror, which is
/// <c>'All' | 'Recent' | 'Top'</c> - PascalCase, not camelCase); the identical gotcha is
/// documented on <see cref="SessionType"/>, which uses this same dedicated-converter pattern.
/// </summary>
internal sealed class PersistenceModeJsonConverter : JsonStringEnumConverter<PersistenceMode>
{
    public PersistenceModeJsonConverter()
        : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
    {
    }
}

/// <summary>
/// Strongly typed connection-concurrency setting. <see cref="Value"/> is only meaningful
/// (and required) when <see cref="Mode"/> is <see cref="ScheduledPrefillMaxConcurrencyMode.Fixed"/>.
/// </summary>
public sealed class ScheduledPrefillMaxConcurrencyDto
{
    public required ScheduledPrefillMaxConcurrencyMode Mode { get; init; }
    public int? Value { get; init; }
}

/// <summary>
/// One named scheduled-prefill record. Disabled records are saved setups and remain available for
/// manual runs, but the scheduler excludes them from its due scan.
/// </summary>
public class ScheduledPrefillSchedule
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public double IntervalHours { get; init; } = ScheduledPrefillConfigFactory.DefaultIntervalHours;
    public CustomSchedule? CustomSchedule { get; init; }
    public ScheduledPrefillPreset Preset { get; init; }
    public int? TopCount { get; init; }
    public List<string> SelectedAppIds { get; init; } = [];
    public List<ScheduledPrefillOperatingSystem> OperatingSystems { get; init; } = [];
    public bool Force { get; init; }
    public ScheduledPrefillMaxConcurrencyDto MaxConcurrency { get; init; } = new()
    {
        Mode = ScheduledPrefillMaxConcurrencyMode.Auto
    };
    public NotificationMode NotificationMode { get; init; } = NotificationMode.All;
    public NotificationDisplayMode NotificationDisplayMode { get; init; } = NotificationDisplayMode.Full;
}

/// <summary>
/// Per-service scheduled prefill configuration. One instance exists per supported
/// <see cref="PrefillPlatform"/> on the parent <see cref="ScheduledPrefillConfigDto"/>.
/// </summary>
public sealed class ScheduledPrefillServiceConfigDto
{
    public required PrefillPlatform ServiceId { get; init; }
    public List<ScheduledPrefillSchedule> Schedules { get; init; } = [];

    [JsonIgnore]
    public Guid ScheduleId { get; init; }

    [JsonIgnore]
    public string ScheduleName { get; init; } = string.Empty;

    // The members below are the v1-v5 wire shape. They remain readable for lossless migration; v6
    // validation and runtime behavior consume Schedules.
    public bool Enabled { get; init; }

    /// <summary>
    /// Legacy visible/silent toggle. Kept only so pre-v4 saved configs still deserialize cleanly;
    /// new code MUST NOT branch on this value - use <see cref="NotificationMode"/> instead.
    /// <see cref="ScheduledPrefillConfigFactory.Migrate"/> performs a one-time migration that maps
    /// this into <see cref="NotificationMode"/> (true/absent -> All, false -> Silent).
    /// </summary>
    [Obsolete("Replaced by NotificationMode. Kept for legacy JSON deserialization.")]
    public bool ShowNotification { get; init; } = true;

    /// <summary>
    /// Whether this service's run progress is shown in the universal notification bar, and for
    /// which triggers. Null means "use the per-service default" (All) - only possible on a config
    /// that predates this field and has not yet been through <see cref="ScheduledPrefillConfigFactory.Migrate"/>.
    /// </summary>
    public NotificationMode? NotificationMode { get; init; }

    /// <summary>
    /// How this service's notification renders once <see cref="NotificationMode"/> has let it
    /// through: the full card, or a condensed status line. Per service for the same reason the mode
    /// is: a long Steam run is worth a card while four short ones are better as lines. Null means
    /// the default (Full), which is also what every config saved before this field deserializes to,
    /// so no migration is needed.
    /// </summary>
    public NotificationDisplayMode? NotificationDisplayMode { get; init; }

    /// <summary>
    /// Per-service schedule cadence in hours, driving the independent due-check in
    /// <c>ScheduledPrefillService</c>. Follows the shared <c>ScheduleIntervalPicker</c> convention:
    /// <c>&gt; 0</c> = run every N hours, <c>0</c> = paused, <c>-1</c> = run once on startup only.
    /// NOT <c>required</c> so a pre-v2 state.json (which had no per-service interval) still
    /// deserializes; the v1→v2 migration in <see cref="ScheduledPrefillConfigFactory.Migrate"/>
    /// seeds it from the legacy global <c>ServiceIntervals["scheduledPrefill"]</c> value.
    /// </summary>
    public double IntervalHours { get; init; } = ScheduledPrefillConfigFactory.DefaultIntervalHours;
    public ScheduledPrefillPreset Preset { get; init; }
    public int? TopCount { get; init; }

    /// <summary>
    /// Explicit daemon app ids to prefill for this service. When non-empty, these specific apps
    /// are prefilled and <see cref="Preset"/> (All/Recent/Top) is ignored at run time. When empty,
    /// the preset selection is used. Never null.
    /// </summary>
    public List<string> SelectedAppIds { get; init; } = new();
    public List<ScheduledPrefillOperatingSystem> OperatingSystems { get; init; } = [];
    public bool Force { get; init; }
    public ScheduledPrefillMaxConcurrencyDto MaxConcurrency { get; init; } = new()
    {
        Mode = ScheduledPrefillMaxConcurrencyMode.Auto
    };

    /// <summary>
    /// Per-service override for what happens to this service's persistent container across a
    /// manager restart. <c>null</c> means "use the global
    /// <see cref="ScheduledPrefillConfigDto.PersistenceMode"/>". NOT required so a pre-v3 (or a
    /// v3 config that never set an override) config deserializes. Every DTO-rebuilding copy site
    /// in <see cref="ScheduledPrefillConfigFactory"/> (<c>WithInterval</c>,
    /// <c>CreateDefaultService</c>, <c>ReconcileServicePreset</c>,
    /// <c>ReconcileServiceOperatingSystems</c>) must thread this value through explicitly or a
    /// saved override silently resets on the next load/save.
    /// </summary>
    public PersistenceMode? PersistenceMode { get; init; }

    /// <summary>
    /// Cron recurrence plus optional nightly window this service runs on instead of its plain
    /// <see cref="IntervalHours"/>. <c>null</c> means the interval is in charge exactly as before;
    /// when one is set it wins outright and the interval value is left untouched on the record so
    /// clearing the schedule restores the previous cadence. NOT required so a pre-v5 state.json
    /// (which had no custom-schedule concept) still deserializes. Every DTO-rebuilding copy site in
    /// <see cref="ScheduledPrefillConfigFactory"/> (<c>WithMigratedNotificationMode</c>,
    /// <c>WithInterval</c>, <c>WithNotificationMode</c>, <c>CreateDefaultService</c>,
    /// <c>ReconcileServicePreset</c>, <c>ReconcileServiceOperatingSystems</c>) must thread this
    /// value through explicitly or a saved schedule silently resets on the next load/save.
    /// </summary>
    public CustomSchedule? CustomSchedule { get; init; }
}

/// <summary>
/// Root scheduled prefill configuration persisted in state.json. Each platform's named children
/// hold their own cadence and run settings; the shared outer service interval remains only the
/// scheduler's due-check frequency.
/// </summary>
public sealed class ScheduledPrefillConfigDto
{
    public required int Version { get; init; }
    public required TimeSpan MaxServiceRuntime { get; init; }
    public required TimeSpan StallTimeout { get; init; }
    public required ScheduledPrefillServiceConfigDto Steam { get; init; }
    public required ScheduledPrefillServiceConfigDto Epic { get; init; }
    public required ScheduledPrefillServiceConfigDto Xbox { get; init; }
    public required ScheduledPrefillServiceConfigDto BattleNet { get; init; }
    public required ScheduledPrefillServiceConfigDto Riot { get; init; }

    /// <summary>
    /// Global default for what happens to a persistent container across a manager restart, used
    /// whenever a service has no <see cref="ScheduledPrefillServiceConfigDto.PersistenceMode"/>
    /// override. Nullable only so a pre-v3 state.json (which had no persistence-mode concept)
    /// deserializes; the v2→v3 migration in <see cref="ScheduledPrefillConfigFactory.Migrate"/>
    /// seeds it to <see cref="LancacheManager.Models.PersistenceMode.KeepAcrossRestart"/>.
    /// <see cref="ScheduledPrefillConfigFactory.Validate"/> throws if this is still null at
    /// <see cref="ScheduledPrefillConfigFactory.CurrentVersion"/> - there is no silent fallback
    /// for a required global setting.
    /// </summary>
    public PersistenceMode? PersistenceMode { get; init; }

    /// <summary>
    /// Returns the per-service configs in a stable run order: Steam, Epic, Xbox, Battle.net, Riot.
    /// </summary>
    public IReadOnlyList<ScheduledPrefillServiceConfigDto> GetServicesInRunOrder()
        => new[] { Steam, Epic, Xbox, BattleNet, Riot };

    /// <summary>
    /// Flattens the persisted parent/child shape into immutable per-run settings in platform and
    /// child-list order. The scheduler and status endpoints use these copies so a config save cannot
    /// change a run already in progress.
    /// </summary>
    public IReadOnlyList<ScheduledPrefillServiceConfigDto> GetSchedulesInRunOrder()
        => GetServicesInRunOrder()
            .SelectMany(service => service.Schedules.Select(schedule => new ScheduledPrefillServiceConfigDto
            {
                ServiceId = service.ServiceId,
                PersistenceMode = service.PersistenceMode,
                ScheduleId = schedule.Id,
                ScheduleName = schedule.Name,
                Enabled = schedule.Enabled,
                NotificationMode = schedule.NotificationMode,
                NotificationDisplayMode = schedule.NotificationDisplayMode,
                IntervalHours = schedule.IntervalHours,
                CustomSchedule = schedule.CustomSchedule,
                Preset = schedule.Preset,
                TopCount = schedule.TopCount,
                SelectedAppIds = [.. schedule.SelectedAppIds],
                OperatingSystems = [.. schedule.OperatingSystems],
                Force = schedule.Force,
                MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto
                {
                    Mode = schedule.MaxConcurrency.Mode,
                    Value = schedule.MaxConcurrency.Value
                }
            }))
            .ToList();

    /// <summary>
    /// Returns the effective persistence mode for <paramref name="serviceId"/>: its own
    /// per-service override when set, otherwise the global <see cref="PersistenceMode"/>.
    /// Reused by shutdown (<c>PrefillDaemonServiceBase.StopAsync</c>), startup reconcile, and
    /// the fresh-login guard so all three read the same override-then-global precedence rule.
    /// Throws if the global mode is null, which <see cref="ScheduledPrefillConfigFactory.Validate"/>
    /// should already have rejected - this is a defensive fail-loud guard, not a silent default.
    /// </summary>
    public PersistenceMode GetEffectivePersistenceMode(PrefillPlatform serviceId)
    {
        var service = GetServicesInRunOrder().FirstOrDefault(s => s.ServiceId == serviceId)
            ?? throw new ArgumentOutOfRangeException(nameof(serviceId), serviceId, "Unknown scheduled prefill service id.");

        if (service.PersistenceMode is { } overrideMode)
        {
            return overrideMode;
        }

        if (PersistenceMode is { } globalMode)
        {
            return globalMode;
        }

        throw new InvalidOperationException(
            $"Scheduled prefill config's global PersistenceMode is null for {serviceId}; ScheduledPrefillConfigFactory.Validate() must run before GetEffectivePersistenceMode is called.");
    }
}

/// <summary>
/// Single source of truth for constructing and validating <see cref="ScheduledPrefillConfigDto"/>.
/// Used by StateService at the read/write boundaries (default construction for missing config,
/// validation on load and save) so callers never scatter <c>??</c>/<c>||</c> repairs.
/// </summary>
public static class ScheduledPrefillConfigFactory
{
    // Bumped 1 -> 2 when per-service IntervalHours was added (see Migrate).
    // Bumped 2 -> 3 when global + per-service PersistenceMode was added (see Migrate).
    // Bumped 3 -> 4 when per-service ShowNotification (bool) was replaced by NotificationMode (see Migrate).
    // Bumped 4 -> 5 when the per-service CustomSchedule was added (see Migrate).
    // Bumped 5 -> 6 when each platform gained named child schedules (see Migrate).
    // Bumped 6 -> 7 when the Fixed request bound dropped to the daemon ceiling: Validate refuses a
    // saved value above it, and a refused config is replaced by the defaults (see Migrate).
    public const int CurrentVersion = 7;
    public const int MinFixedConcurrency = 1;
    public const int MaxFixedConcurrency = DaemonStatus.RequestCeiling;

    /// <summary>Default per-service schedule cadence (hours) when none is configured / migrated.</summary>
    public const double DefaultIntervalHours = 24d;

    /// <summary>Upper bound (hours) for a recurring per-service interval (365 days).</summary>
    public const double MaxIntervalHours = 8760d;

    public static readonly TimeSpan DefaultMaxServiceRuntime = TimeSpan.FromHours(12);
    public static readonly TimeSpan MaxAllowedServiceRuntime = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromMinutes(30);

    public static Guid GetDefaultScheduleId(PrefillPlatform serviceId) => serviceId switch
    {
        PrefillPlatform.Steam => Guid.Parse("5a4ec1a6-f8e6-4a60-a2c8-6b4f2478ef01"),
        PrefillPlatform.Epic => Guid.Parse("5a4ec1a6-f8e6-4a60-a2c8-6b4f2478ef02"),
        PrefillPlatform.Xbox => Guid.Parse("5a4ec1a6-f8e6-4a60-a2c8-6b4f2478ef03"),
        PrefillPlatform.BattleNet => Guid.Parse("5a4ec1a6-f8e6-4a60-a2c8-6b4f2478ef04"),
        PrefillPlatform.Riot => Guid.Parse("5a4ec1a6-f8e6-4a60-a2c8-6b4f2478ef05"),
        _ => throw new ArgumentOutOfRangeException(nameof(serviceId), serviceId, "Unknown scheduled prefill service id.")
    };

    /// <summary>
    /// Builds the default scheduled prefill configuration used when state.json has no
    /// scheduled prefill block yet (migration case). Anonymous services (Battle.net, Riot)
    /// default to enabled; account services default to disabled until login is configured.
    /// </summary>
    public static ScheduledPrefillConfigDto CreateDefault()
    {
        return new ScheduledPrefillConfigDto
        {
            Version = CurrentVersion,
            MaxServiceRuntime = DefaultMaxServiceRuntime,
            StallTimeout = DefaultStallTimeout,
            PersistenceMode = PersistenceMode.KeepAcrossRestart,
            Steam = CreateDefaultService(PrefillPlatform.Steam, enabled: false),
            Epic = CreateDefaultService(PrefillPlatform.Epic, enabled: false),
            Xbox = CreateDefaultService(PrefillPlatform.Xbox, enabled: false),
            BattleNet = CreateDefaultService(PrefillPlatform.BattleNet, enabled: true),
            Riot = CreateDefaultService(PrefillPlatform.Riot, enabled: true)
        };
    }

    /// <summary>
    /// Upgrades an older persisted config to <see cref="CurrentVersion"/> before validation, one
    /// version step at a time. v1 had no per-service <c>IntervalHours</c> (a single global cadence
    /// lived in <c>StateService.ServiceIntervals["scheduledPrefill"]</c>); the v1→v2 step seeds
    /// every service's interval from that legacy global value (sanitized; fallback
    /// <see cref="DefaultIntervalHours"/>) so a pre-feature schedule keeps firing on its old
    /// cadence, now independently per service. v2 had no <c>PersistenceMode</c> concept; the
    /// v2→v3 step seeds the global mode to <see cref="LancacheManager.Models.PersistenceMode.KeepAcrossRestart"/>
    /// (the new default) when it is null and leaves every per-service override null (inherit
    /// global). A config already at the current version is returned unchanged.
    /// </summary>
    public static ScheduledPrefillConfigDto Migrate(ScheduledPrefillConfigDto config, double? legacyGlobalIntervalHours)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.Version >= CurrentVersion)
        {
            return config;
        }

        if (config.Version < 2)
        {
            var seededInterval = legacyGlobalIntervalHours is double legacy && IsIntervalHoursValid(legacy)
                ? legacy
                : DefaultIntervalHours;

            config = new ScheduledPrefillConfigDto
            {
                Version = 2,
                MaxServiceRuntime = config.MaxServiceRuntime,
                StallTimeout = config.StallTimeout,
                PersistenceMode = config.PersistenceMode,
                Steam = WithInterval(config.Steam, seededInterval),
                Epic = WithInterval(config.Epic, seededInterval),
                Xbox = WithInterval(config.Xbox, seededInterval),
                BattleNet = WithInterval(config.BattleNet, seededInterval),
                Riot = WithInterval(config.Riot, seededInterval)
            };
        }

        if (config.Version < 3)
        {
            config = new ScheduledPrefillConfigDto
            {
                Version = 3,
                MaxServiceRuntime = config.MaxServiceRuntime,
                StallTimeout = config.StallTimeout,
                PersistenceMode = config.PersistenceMode ?? PersistenceMode.KeepAcrossRestart,
                Steam = config.Steam,
                Epic = config.Epic,
                Xbox = config.Xbox,
                BattleNet = config.BattleNet,
                Riot = config.Riot
            };
        }

        if (config.Version < 4)
        {
            config = new ScheduledPrefillConfigDto
            {
                Version = 4,
                MaxServiceRuntime = config.MaxServiceRuntime,
                StallTimeout = config.StallTimeout,
                PersistenceMode = config.PersistenceMode,
                Steam = WithMigratedNotificationMode(config.Steam),
                Epic = WithMigratedNotificationMode(config.Epic),
                Xbox = WithMigratedNotificationMode(config.Xbox),
                BattleNet = WithMigratedNotificationMode(config.BattleNet),
                Riot = WithMigratedNotificationMode(config.Riot)
            };
        }

        if (config.Version < 5)
        {
            // Nothing to seed: a pre-v5 config has no custom schedule, and a null
            // ScheduledPrefillServiceConfigDto.CustomSchedule already means "keep running on the
            // plain interval", which is exactly the behavior that config had. The step exists only
            // to stamp the version, because Validate rejects anything that is not CurrentVersion.
            config = new ScheduledPrefillConfigDto
            {
                Version = 5,
                MaxServiceRuntime = config.MaxServiceRuntime,
                StallTimeout = config.StallTimeout,
                PersistenceMode = config.PersistenceMode,
                Steam = config.Steam,
                Epic = config.Epic,
                Xbox = config.Xbox,
                BattleNet = config.BattleNet,
                Riot = config.Riot
            };
        }

        if (config.Version < 6)
        {
            config = new ScheduledPrefillConfigDto
            {
                Version = 6,
                MaxServiceRuntime = config.MaxServiceRuntime,
                StallTimeout = config.StallTimeout,
                PersistenceMode = config.PersistenceMode,
                Steam = WithDefaultSchedule(config.Steam),
                Epic = WithDefaultSchedule(config.Epic),
                Xbox = WithDefaultSchedule(config.Xbox),
                BattleNet = WithDefaultSchedule(config.BattleNet),
                Riot = WithDefaultSchedule(config.Riot)
            };
        }

        if (config.Version < 7)
        {
            config = new ScheduledPrefillConfigDto
            {
                Version = 7,
                MaxServiceRuntime = config.MaxServiceRuntime,
                StallTimeout = config.StallTimeout,
                PersistenceMode = config.PersistenceMode,
                Steam = WithCappedConcurrency(config.Steam),
                Epic = WithCappedConcurrency(config.Epic),
                Xbox = WithCappedConcurrency(config.Xbox),
                BattleNet = WithCappedConcurrency(config.BattleNet),
                Riot = WithCappedConcurrency(config.Riot)
            };
        }

        return config;
    }

    /// <summary>
    /// v6->v7 step of <see cref="Migrate"/>: a schedule's Fixed request count saved above the daemon ceiling
    /// becomes <see cref="MaxFixedConcurrency"/>, so the config validates instead of being replaced by the defaults.
    /// Only schedules carry a run's request count from v6 on; the service's own v1-v5 field is copied as it is.
    /// A null service, schedule list or schedule (a hand-edited state.json) passes through for Validate to refuse.
    /// </summary>
    private static ScheduledPrefillServiceConfigDto WithCappedConcurrency(ScheduledPrefillServiceConfigDto service)
        => service is not { Schedules: not null } ? service : CopyServiceWithSchedules(service, service.Schedules.Select(schedule =>
            schedule is { MaxConcurrency: { Mode: ScheduledPrefillMaxConcurrencyMode.Fixed, Value: > MaxFixedConcurrency } }
                ? new ScheduledPrefillSchedule
                {
                    Id = schedule.Id,
                    Name = schedule.Name,
                    Enabled = schedule.Enabled,
                    IntervalHours = schedule.IntervalHours,
                    CustomSchedule = schedule.CustomSchedule,
                    Preset = schedule.Preset,
                    TopCount = schedule.TopCount,
                    SelectedAppIds = schedule.SelectedAppIds,
                    OperatingSystems = schedule.OperatingSystems,
                    Force = schedule.Force,
                    MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto
                    {
                        Mode = ScheduledPrefillMaxConcurrencyMode.Fixed,
                        Value = MaxFixedConcurrency
                    },
                    NotificationMode = schedule.NotificationMode,
                    NotificationDisplayMode = schedule.NotificationDisplayMode
                }
                : schedule).ToList());

    private static ScheduledPrefillServiceConfigDto WithDefaultSchedule(ScheduledPrefillServiceConfigDto service)
    {
#pragma warning disable CS0618 // Legacy v1-v5 wire field must survive the v6 migration.
        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            PersistenceMode = service.PersistenceMode,
            Schedules = [CreateSchedule(service)],
            Enabled = service.Enabled,
            ShowNotification = service.ShowNotification,
            NotificationMode = service.NotificationMode,
            NotificationDisplayMode = service.NotificationDisplayMode,
            IntervalHours = service.IntervalHours,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = [.. service.SelectedAppIds],
            OperatingSystems = [.. service.OperatingSystems],
            Force = service.Force,
            MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto
            {
                Mode = service.MaxConcurrency.Mode,
                Value = service.MaxConcurrency.Value
            },
            CustomSchedule = service.CustomSchedule
        };
#pragma warning restore CS0618
    }

    private static ScheduledPrefillSchedule CreateSchedule(ScheduledPrefillServiceConfigDto service)
    {
        return new ScheduledPrefillSchedule
        {
            Id = GetDefaultScheduleId(service.ServiceId),
            Name = "Default",
            Enabled = service.Enabled,
            IntervalHours = service.IntervalHours,
            CustomSchedule = service.CustomSchedule,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = [.. service.SelectedAppIds],
            OperatingSystems = [.. service.OperatingSystems],
            Force = service.Force,
            MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto
            {
                Mode = service.MaxConcurrency.Mode,
                Value = service.MaxConcurrency.Value
            },
            NotificationMode = service.NotificationMode ?? NotificationMode.All,
            NotificationDisplayMode = service.NotificationDisplayMode ?? NotificationDisplayMode.Full
        };
    }

    /// <summary>
    /// v3->v4 step of <see cref="Migrate"/>: seeds <see cref="ScheduledPrefillServiceConfigDto.NotificationMode"/>
    /// from the legacy <see cref="ScheduledPrefillServiceConfigDto.ShowNotification"/> bool when the new
    /// field is absent (true/absent -> All, false -> Silent). A config already carrying
    /// <see cref="ScheduledPrefillServiceConfigDto.NotificationMode"/> is left untouched.
    /// </summary>
    private static ScheduledPrefillServiceConfigDto WithMigratedNotificationMode(ScheduledPrefillServiceConfigDto service)
    {
        if (service.NotificationMode is not null)
        {
            return service;
        }

#pragma warning disable CS0618 // Type or member is obsolete - migration path only
        var migratedMode = service.ShowNotification ? NotificationMode.All : NotificationMode.Silent;
#pragma warning restore CS0618

        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            Schedules = service.Schedules,
            Enabled = service.Enabled,
#pragma warning disable CS0618 // migration keeps the legacy value intact so older builds reading this state still see it
            ShowNotification = service.ShowNotification,
#pragma warning restore CS0618
            NotificationMode = migratedMode,
            // Always null on the configs this path runs for (they predate the field), copied so the
            // next rebuild written from this one starts out carrying it.
            NotificationDisplayMode = service.NotificationDisplayMode,
            IntervalHours = service.IntervalHours,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = service.SelectedAppIds,
            OperatingSystems = service.OperatingSystems,
            Force = service.Force,
            MaxConcurrency = service.MaxConcurrency,
            PersistenceMode = service.PersistenceMode,
            CustomSchedule = service.CustomSchedule
        };
    }

    /// <summary>
    /// Returns a copy of <paramref name="service"/> with <see cref="ScheduledPrefillServiceConfigDto.IntervalHours"/>
    /// replaced. Used by <see cref="Migrate"/> to seed the new per-service cadence while preserving
    /// every other setting (enabled / preset / selected apps / OS / concurrency / persistence mode).
    /// </summary>
    private static ScheduledPrefillServiceConfigDto WithInterval(ScheduledPrefillServiceConfigDto service, double intervalHours)
    {
        ArgumentNullException.ThrowIfNull(service);

        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            Enabled = service.Enabled,
#pragma warning disable CS0618 // legacy value must survive DTO rebuilds so Migrate's v3->v4 step can still read it
            ShowNotification = service.ShowNotification,
#pragma warning restore CS0618
            NotificationMode = service.NotificationMode,
            NotificationDisplayMode = service.NotificationDisplayMode,
            IntervalHours = intervalHours,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = service.SelectedAppIds,
            OperatingSystems = service.OperatingSystems,
            Force = service.Force,
            MaxConcurrency = service.MaxConcurrency,
            PersistenceMode = service.PersistenceMode,
            CustomSchedule = service.CustomSchedule
        };
    }

    /// <summary>
    /// Returns <paramref name="config"/> with every named record's notification mode and display
    /// mode forced back to their factory defaults. Scheduled prefill's notification settings live
    /// on these records, not in the base
    /// <c>ConfigurableScheduledService</c> override the Schedules-page "Reset to Defaults" action
    /// resets - that base-class reset is a no-op for this service, so the registry's reset path
    /// must call this explicitly or a platform left on Manual/Silent survives a reset unchanged.
    /// </summary>
    public static ScheduledPrefillConfigDto ResetNotificationModes(ScheduledPrefillConfigDto config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return new ScheduledPrefillConfigDto
        {
            Version = config.Version,
            MaxServiceRuntime = config.MaxServiceRuntime,
            StallTimeout = config.StallTimeout,
            PersistenceMode = config.PersistenceMode,
            Steam = WithNotificationMode(config.Steam, NotificationMode.All),
            Epic = WithNotificationMode(config.Epic, NotificationMode.All),
            Xbox = WithNotificationMode(config.Xbox, NotificationMode.All),
            BattleNet = WithNotificationMode(config.BattleNet, NotificationMode.All),
            Riot = WithNotificationMode(config.Riot, NotificationMode.All)
        };
    }

    /// <summary>
    /// Returns a copy of <paramref name="service"/> with every child record reset to
    /// <paramref name="mode"/> and full-card display. The legacy parent fields are reset too for
    /// compatibility with older readers.
    /// </summary>
    private static ScheduledPrefillServiceConfigDto WithNotificationMode(ScheduledPrefillServiceConfigDto service, NotificationMode mode)
    {
        ArgumentNullException.ThrowIfNull(service);

        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            Schedules = service.Schedules.Select(schedule => new ScheduledPrefillSchedule
            {
                Id = schedule.Id,
                Name = schedule.Name,
                Enabled = schedule.Enabled,
                IntervalHours = schedule.IntervalHours,
                CustomSchedule = schedule.CustomSchedule,
                Preset = schedule.Preset,
                TopCount = schedule.TopCount,
                SelectedAppIds = [.. schedule.SelectedAppIds],
                OperatingSystems = [.. schedule.OperatingSystems],
                Force = schedule.Force,
                MaxConcurrency = schedule.MaxConcurrency,
                NotificationMode = mode,
                NotificationDisplayMode = NotificationDisplayMode.Full
            }).ToList(),
            Enabled = service.Enabled,
#pragma warning disable CS0618 // legacy value must survive DTO rebuilds so Migrate's v3->v4 step can still read it
            ShowNotification = service.ShowNotification,
#pragma warning restore CS0618
            NotificationMode = mode,
            // Cleared alongside the mode rather than by omission: a platform left on the condensed
            // line would otherwise survive "Reset to Defaults", exactly the trap the mode reset above
            // exists to close. Null reads as the default (full card).
            NotificationDisplayMode = null,
            IntervalHours = service.IntervalHours,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = service.SelectedAppIds,
            OperatingSystems = service.OperatingSystems,
            Force = service.Force,
            MaxConcurrency = service.MaxConcurrency,
            PersistenceMode = service.PersistenceMode,
            CustomSchedule = service.CustomSchedule
        };
    }

    /// <summary>
    /// True when an interval value is acceptable: <c>-1</c> (run on startup only), <c>0</c> (paused),
    /// or a positive value up to <see cref="MaxIntervalHours"/>.
    /// </summary>
    public static bool IsIntervalHoursValid(double intervalHours)
        => intervalHours == -1d || intervalHours == 0d || (intervalHours > 0d && intervalHours <= MaxIntervalHours);

    private static ScheduledPrefillServiceConfigDto CreateDefaultService(PrefillPlatform serviceId, bool enabled)
    {
        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = serviceId,
            Schedules =
            [
                new ScheduledPrefillSchedule
                {
                    Id = GetDefaultScheduleId(serviceId),
                    Name = "Default",
                    Enabled = enabled,
                    IntervalHours = DefaultIntervalHours,
                    Preset = ScheduledPrefillPreset.All,
                    OperatingSystems = SupportsOperatingSystemSelection(serviceId)
                        ? [ScheduledPrefillOperatingSystem.Windows]
                        : [],
                    MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto
                    {
                        Mode = ScheduledPrefillMaxConcurrencyMode.Auto
                    }
                }
            ],
            Enabled = enabled,
            NotificationMode = NotificationMode.All,
            IntervalHours = DefaultIntervalHours,
            Preset = ScheduledPrefillPreset.All,
            TopCount = null,
            SelectedAppIds = new List<string>(),
            // Must stay consistent with _supportedOperatingSystemsByService, or Validate() would
            // reconcile (reallocate) the factory's own default config instead of being a no-op.
            OperatingSystems = SupportsOperatingSystemSelection(serviceId)
                ? new List<ScheduledPrefillOperatingSystem> { ScheduledPrefillOperatingSystem.Windows }
                : new List<ScheduledPrefillOperatingSystem>(),
            Force = false,
            MaxConcurrency = new ScheduledPrefillMaxConcurrencyDto { Mode = ScheduledPrefillMaxConcurrencyMode.Auto },
            PersistenceMode = null,
            CustomSchedule = null
        };
    }

    /// <summary>
    /// Presets each service's daemon can actually back with real per-user/catalog data. Mirrors
    /// <c>SCHEDULED_PREFILL_SUPPORTED_PRESETS</c> in
    /// <c>Web/src/components/features/management/schedules/scheduled-prefill/constants.ts</c> — keep
    /// both in sync if a daemon's capabilities change. BattleNet/Riot are anonymous catalog mirrors
    /// with no per-user history or popularity signal to sort by; Epic's API exposes cumulative
    /// playtime but no last-played timestamp, so "Recent" has nothing to order by.
    /// </summary>
    private static readonly Dictionary<PrefillPlatform, IReadOnlySet<ScheduledPrefillPreset>> _supportedPresetsByService =
        new()
        {
            [PrefillPlatform.Steam] = new HashSet<ScheduledPrefillPreset>
            {
                ScheduledPrefillPreset.All, ScheduledPrefillPreset.Recent, ScheduledPrefillPreset.Top
            },
            [PrefillPlatform.Epic] = new HashSet<ScheduledPrefillPreset>
            {
                ScheduledPrefillPreset.All, ScheduledPrefillPreset.Top
            },
            [PrefillPlatform.Xbox] = new HashSet<ScheduledPrefillPreset>
            {
                ScheduledPrefillPreset.All, ScheduledPrefillPreset.Recent, ScheduledPrefillPreset.Top
            },
            [PrefillPlatform.BattleNet] = new HashSet<ScheduledPrefillPreset> { ScheduledPrefillPreset.All },
            [PrefillPlatform.Riot] = new HashSet<ScheduledPrefillPreset> { ScheduledPrefillPreset.All }
        };

    /// <summary>
    /// Operating systems each service's daemon can actually filter downloads by. Mirrors
    /// <c>SCHEDULED_PREFILL_SUPPORTED_OPERATING_SYSTEMS</c> in
    /// <c>Web/src/components/features/management/schedules/scheduled-prefill/constants.ts</c> — keep
    /// both in sync if a daemon's capabilities change. Steam is the only daemon that filters depots
    /// by its own PICS <c>config.oslist</c> metadata; Epic/Xbox/BattleNet/Riot either hardcode a
    /// single platform or have no platform concept at all and silently ignore any OS filter sent to
    /// them, so they support none (unlike <see cref="_supportedPresetsByService"/>, there is no
    /// universally-safe non-empty fallback value here).
    /// </summary>
    private static readonly Dictionary<PrefillPlatform, IReadOnlySet<ScheduledPrefillOperatingSystem>> _supportedOperatingSystemsByService =
        new()
        {
            [PrefillPlatform.Steam] = new HashSet<ScheduledPrefillOperatingSystem>
            {
                ScheduledPrefillOperatingSystem.Windows, ScheduledPrefillOperatingSystem.Linux, ScheduledPrefillOperatingSystem.Macos
            },
            [PrefillPlatform.Epic] = new HashSet<ScheduledPrefillOperatingSystem>(),
            [PrefillPlatform.Xbox] = new HashSet<ScheduledPrefillOperatingSystem>(),
            [PrefillPlatform.BattleNet] = new HashSet<ScheduledPrefillOperatingSystem>(),
            [PrefillPlatform.Riot] = new HashSet<ScheduledPrefillOperatingSystem>()
        };

    /// <summary>
    /// True when <paramref name="serviceId"/>'s daemon actually supports filtering downloads by
    /// operating system. Shared by <see cref="ReconcileServiceOperatingSystems"/> (self-heals a
    /// persisted config on load) and <see cref="Core.Services.PrefillDaemonServiceBase.PrefillAsync"/>
    /// (the single runtime enforcement point that strips any OS filter before it reaches a daemon
    /// that would silently ignore it).
    /// </summary>
    public static bool SupportsOperatingSystemSelection(PrefillPlatform serviceId)
        => _supportedOperatingSystemsByService.TryGetValue(serviceId, out var supported) && supported.Count > 0;

    /// <summary>
    /// Coerces any service whose persisted <see cref="ScheduledPrefillServiceConfigDto.Preset"/> is no
    /// longer supported by that service (e.g. saved before per-service preset capability gating
    /// existed, or written directly via the API) back to <see cref="ScheduledPrefillPreset.All"/>,
    /// clearing <see cref="ScheduledPrefillServiceConfigDto.TopCount"/> to match. Called from
    /// <see cref="Validate"/> before its throwing rules run, so a stale value self-heals on the next
    /// read/save instead of rejecting the whole config. Returns <paramref name="config"/> unchanged
    /// when nothing needs reconciling.
    /// </summary>
    private static ScheduledPrefillConfigDto ReconcileUnsupportedPresets(ScheduledPrefillConfigDto config)
    {
        var steam = ReconcileServicePreset(config.Steam);
        var epic = ReconcileServicePreset(config.Epic);
        var xbox = ReconcileServicePreset(config.Xbox);
        var battleNet = ReconcileServicePreset(config.BattleNet);
        var riot = ReconcileServicePreset(config.Riot);

        if (ReferenceEquals(steam, config.Steam) && ReferenceEquals(epic, config.Epic) &&
            ReferenceEquals(xbox, config.Xbox) && ReferenceEquals(battleNet, config.BattleNet) &&
            ReferenceEquals(riot, config.Riot))
        {
            return config;
        }

        return new ScheduledPrefillConfigDto
        {
            Version = config.Version,
            MaxServiceRuntime = config.MaxServiceRuntime,
            StallTimeout = config.StallTimeout,
            PersistenceMode = config.PersistenceMode,
            Steam = steam,
            Epic = epic,
            Xbox = xbox,
            BattleNet = battleNet,
            Riot = riot
        };
    }

    private static ScheduledPrefillServiceConfigDto ReconcileServicePreset(ScheduledPrefillServiceConfigDto service)
    {
        if (service.Schedules is { Count: > 0 })
        {
            var changed = false;
            var schedules = service.Schedules.Select(schedule =>
            {
                if (!_supportedPresetsByService.TryGetValue(service.ServiceId, out var supportedPresets)
                    || supportedPresets.Contains(schedule.Preset))
                {
                    return schedule;
                }

                changed = true;
                return new ScheduledPrefillSchedule
                {
                    Id = schedule.Id,
                    Name = schedule.Name,
                    Enabled = schedule.Enabled,
                    IntervalHours = schedule.IntervalHours,
                    CustomSchedule = schedule.CustomSchedule,
                    Preset = ScheduledPrefillPreset.All,
                    TopCount = null,
                    SelectedAppIds = [.. schedule.SelectedAppIds],
                    OperatingSystems = [.. schedule.OperatingSystems],
                    Force = schedule.Force,
                    MaxConcurrency = schedule.MaxConcurrency,
                    NotificationMode = schedule.NotificationMode,
                    NotificationDisplayMode = schedule.NotificationDisplayMode
                };
            }).ToList();

            return changed ? CopyServiceWithSchedules(service, schedules) : service;
        }

        if (!_supportedPresetsByService.TryGetValue(service.ServiceId, out var supported)
            || supported.Contains(service.Preset))
        {
            return service;
        }

        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            Enabled = service.Enabled,
#pragma warning disable CS0618
            ShowNotification = service.ShowNotification,
#pragma warning restore CS0618
            NotificationMode = service.NotificationMode,
            NotificationDisplayMode = service.NotificationDisplayMode,
            IntervalHours = service.IntervalHours,
            Preset = ScheduledPrefillPreset.All,
            TopCount = null,
            SelectedAppIds = service.SelectedAppIds,
            OperatingSystems = service.OperatingSystems,
            Force = service.Force,
            MaxConcurrency = service.MaxConcurrency,
            PersistenceMode = service.PersistenceMode,
            CustomSchedule = service.CustomSchedule
        };
    }

    /// <summary>
    /// Coerces any service whose persisted <see cref="ScheduledPrefillServiceConfigDto.OperatingSystems"/>
    /// contains a value that service's daemon doesn't actually support (see
    /// <see cref="_supportedOperatingSystemsByService"/>) down to only the still-supported subset —
    /// an empty list for every service except Steam, since there is no lesser fallback value. Called
    /// from <see cref="Validate"/> alongside <see cref="ReconcileUnsupportedPresets"/>, before its
    /// throwing rules run. Returns <paramref name="config"/> unchanged when nothing needs reconciling.
    /// </summary>
    private static ScheduledPrefillConfigDto ReconcileUnsupportedOperatingSystems(ScheduledPrefillConfigDto config)
    {
        var steam = ReconcileServiceOperatingSystems(config.Steam);
        var epic = ReconcileServiceOperatingSystems(config.Epic);
        var xbox = ReconcileServiceOperatingSystems(config.Xbox);
        var battleNet = ReconcileServiceOperatingSystems(config.BattleNet);
        var riot = ReconcileServiceOperatingSystems(config.Riot);

        if (ReferenceEquals(steam, config.Steam) && ReferenceEquals(epic, config.Epic) &&
            ReferenceEquals(xbox, config.Xbox) && ReferenceEquals(battleNet, config.BattleNet) &&
            ReferenceEquals(riot, config.Riot))
        {
            return config;
        }

        return new ScheduledPrefillConfigDto
        {
            Version = config.Version,
            MaxServiceRuntime = config.MaxServiceRuntime,
            StallTimeout = config.StallTimeout,
            PersistenceMode = config.PersistenceMode,
            Steam = steam,
            Epic = epic,
            Xbox = xbox,
            BattleNet = battleNet,
            Riot = riot
        };
    }

    private static ScheduledPrefillServiceConfigDto ReconcileServiceOperatingSystems(ScheduledPrefillServiceConfigDto service)
    {
        var supportedOperatingSystems = _supportedOperatingSystemsByService.TryGetValue(service.ServiceId, out var supported)
            ? supported
            : new HashSet<ScheduledPrefillOperatingSystem>();

        if (service.Schedules is { Count: > 0 })
        {
            var changed = false;
            var schedules = service.Schedules.Select(schedule =>
            {
                if (schedule.OperatingSystems.All(supportedOperatingSystems.Contains))
                {
                    return schedule;
                }

                changed = true;
                return new ScheduledPrefillSchedule
                {
                    Id = schedule.Id,
                    Name = schedule.Name,
                    Enabled = schedule.Enabled,
                    IntervalHours = schedule.IntervalHours,
                    CustomSchedule = schedule.CustomSchedule,
                    Preset = schedule.Preset,
                    TopCount = schedule.TopCount,
                    SelectedAppIds = [.. schedule.SelectedAppIds],
                    OperatingSystems = schedule.OperatingSystems.Where(supportedOperatingSystems.Contains).ToList(),
                    Force = schedule.Force,
                    MaxConcurrency = schedule.MaxConcurrency,
                    NotificationMode = schedule.NotificationMode,
                    NotificationDisplayMode = schedule.NotificationDisplayMode
                };
            }).ToList();

            return changed ? CopyServiceWithSchedules(service, schedules) : service;
        }

        if (service.OperatingSystems.All(supportedOperatingSystems.Contains))
        {
            return service;
        }

        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            Enabled = service.Enabled,
#pragma warning disable CS0618
            ShowNotification = service.ShowNotification,
#pragma warning restore CS0618
            NotificationMode = service.NotificationMode,
            NotificationDisplayMode = service.NotificationDisplayMode,
            IntervalHours = service.IntervalHours,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = service.SelectedAppIds,
            OperatingSystems = service.OperatingSystems.Where(supportedOperatingSystems.Contains).ToList(),
            Force = service.Force,
            MaxConcurrency = service.MaxConcurrency,
            PersistenceMode = service.PersistenceMode,
            CustomSchedule = service.CustomSchedule
        };
    }

    /// <summary>
    /// The Xbox daemon refuses a Top count above this (<c>PrefillRun.Capture</c> accepts 1 through 100);
    /// the Steam and Epic daemons take any positive count.
    /// </summary>
    private const int XboxTopCountLimit = 100;

    /// <summary>
    /// Refuses a Top count the platform's daemon cannot run. Called where a count is entered: the schedule
    /// save endpoints and <see cref="Core.Services.PrefillDaemonServiceBase.PrefillAsync"/>.
    /// </summary>
    public static void RefuseTopCountAboveLimit(PrefillPlatform serviceId, int? topCount)
    {
        if (serviceId == PrefillPlatform.Xbox && topCount > XboxTopCountLimit)
        {
            throw new Middleware.ValidationException($"Xbox prefills at most {XboxTopCountLimit} top games.")
            {
                StageKey = "errors.prefill.topCountAboveLimit",
                Context = new Dictionary<string, object?> { ["max"] = XboxTopCountLimit }
            };
        }
    }

    /// <summary>
    /// Lowers an Xbox Top schedule stored above <see cref="XboxTopCountLimit"/> before that limit was enforced
    /// to the limit, so such a config still loads: a throw here would replace every schedule with the defaults
    /// on load. A new count above the limit never reaches this, since <see cref="RefuseTopCountAboveLimit"/>
    /// refuses it where it is entered. Returns <paramref name="config"/> unchanged when nothing is above it.
    /// </summary>
    private static ScheduledPrefillConfigDto ReconcileTopCountAboveLimit(ScheduledPrefillConfigDto config)
    {
        if (!config.Xbox.Schedules.Any(schedule => schedule.TopCount > XboxTopCountLimit))
        {
            return config;
        }

        var schedules = config.Xbox.Schedules.Select(schedule => schedule.TopCount > XboxTopCountLimit
            ? new ScheduledPrefillSchedule
            {
                Id = schedule.Id,
                Name = schedule.Name,
                Enabled = schedule.Enabled,
                IntervalHours = schedule.IntervalHours,
                CustomSchedule = schedule.CustomSchedule,
                Preset = schedule.Preset,
                TopCount = XboxTopCountLimit,
                SelectedAppIds = [.. schedule.SelectedAppIds],
                OperatingSystems = [.. schedule.OperatingSystems],
                Force = schedule.Force,
                MaxConcurrency = schedule.MaxConcurrency,
                NotificationMode = schedule.NotificationMode,
                NotificationDisplayMode = schedule.NotificationDisplayMode
            }
            : schedule).ToList();

        return new ScheduledPrefillConfigDto
        {
            Version = config.Version,
            MaxServiceRuntime = config.MaxServiceRuntime,
            StallTimeout = config.StallTimeout,
            PersistenceMode = config.PersistenceMode,
            Steam = config.Steam,
            Epic = config.Epic,
            Xbox = CopyServiceWithSchedules(config.Xbox, schedules),
            BattleNet = config.BattleNet,
            Riot = config.Riot
        };
    }

    public static ScheduledPrefillServiceConfigDto CopyServiceWithSchedules(
        ScheduledPrefillServiceConfigDto service,
        List<ScheduledPrefillSchedule> schedules)
    {
#pragma warning disable CS0618 // Preserve the legacy wire field while rebuilding a v6 parent.
        return new ScheduledPrefillServiceConfigDto
        {
            ServiceId = service.ServiceId,
            PersistenceMode = service.PersistenceMode,
            Schedules = schedules,
            ScheduleId = service.ScheduleId,
            ScheduleName = service.ScheduleName,
            Enabled = service.Enabled,
            ShowNotification = service.ShowNotification,
            NotificationMode = service.NotificationMode,
            NotificationDisplayMode = service.NotificationDisplayMode,
            IntervalHours = service.IntervalHours,
            Preset = service.Preset,
            TopCount = service.TopCount,
            SelectedAppIds = service.SelectedAppIds,
            OperatingSystems = service.OperatingSystems,
            Force = service.Force,
            MaxConcurrency = service.MaxConcurrency,
            CustomSchedule = service.CustomSchedule
        };
#pragma warning restore CS0618
    }

    /// <summary>
    /// Validates a scheduled prefill config. First reconciles any per-service preset or operating
    /// system selection that its own service no longer supports (see
    /// <see cref="ReconcileUnsupportedPresets"/>, <see cref="ReconcileUnsupportedOperatingSystems"/>),
    /// then throws <see cref="ScheduledPrefillConfigValidationException"/> with an explicit message
    /// on the first remaining failed rule. Returns the reconciled instance (the same instance when
    /// nothing needed reconciling).
    /// </summary>
    public static ScheduledPrefillConfigDto Validate(ScheduledPrefillConfigDto config)
    {
        if (config is null)
            throw new ScheduledPrefillConfigValidationException("Scheduled prefill config is required.");

        // Check structural and enum validity before reconciliation reads or filters these members.
        foreach (var service in config.GetServicesInRunOrder())
        {
            if (service is null || service.Schedules is null)
                throw new ScheduledPrefillConfigValidationException("Every service must include its schedules.");
            if (service.SelectedAppIds is null || service.OperatingSystems is null)
                throw new ScheduledPrefillConfigValidationException("Service selections must not be null.");
            foreach (var schedule in service.Schedules)
            {
                if (schedule is null || schedule.SelectedAppIds is null || schedule.OperatingSystems is null)
                    throw new ScheduledPrefillConfigValidationException("Schedule members and selections must not be null.");
                if (!Enum.IsDefined(schedule.Preset) || schedule.OperatingSystems.Any(os => !Enum.IsDefined(os))
                    || schedule.OperatingSystems.Distinct().Count() != schedule.OperatingSystems.Count)
                    throw new ScheduledPrefillConfigValidationException("Schedule selections contain an unsupported value.");
            }
        }

        config = ReconcileUnsupportedPresets(config);
        config = ReconcileUnsupportedOperatingSystems(config);
        config = ReconcileTopCountAboveLimit(config);

        if (config.Version != CurrentVersion)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"Unsupported scheduled prefill config version {config.Version}; expected {CurrentVersion}.");
        }

        if (config.PersistenceMode is not { } globalPersistenceMode)
        {
            throw new ScheduledPrefillConfigValidationException("PersistenceMode is required and must not be null.");
        }

        if (!Enum.IsDefined(globalPersistenceMode))
        {
            throw new ScheduledPrefillConfigValidationException(
                $"PersistenceMode '{globalPersistenceMode}' is not a supported value.");
        }

        if (config.MaxServiceRuntime <= TimeSpan.Zero)
        {
            throw new ScheduledPrefillConfigValidationException("MaxServiceRuntime must be positive.");
        }

        if (config.MaxServiceRuntime > MaxAllowedServiceRuntime)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"MaxServiceRuntime must not exceed {MaxAllowedServiceRuntime.TotalHours} hours.");
        }

        if (config.StallTimeout <= TimeSpan.Zero)
        {
            throw new ScheduledPrefillConfigValidationException("StallTimeout must be positive.");
        }

        if (config.StallTimeout >= config.MaxServiceRuntime)
        {
            throw new ScheduledPrefillConfigValidationException(
                "StallTimeout must be less than MaxServiceRuntime.");
        }

        ValidateService(config.Steam, PrefillPlatform.Steam);
        ValidateService(config.Epic, PrefillPlatform.Epic);
        ValidateService(config.Xbox, PrefillPlatform.Xbox);
        ValidateService(config.BattleNet, PrefillPlatform.BattleNet);
        ValidateService(config.Riot, PrefillPlatform.Riot);

        var duplicateId = config.GetSchedulesInRunOrder()
            .GroupBy(schedule => schedule.ScheduleId)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateId is not null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"Schedule id '{duplicateId.Key}' must be unique across all platforms.");
        }

        return config;
    }

    private static void ValidateService(ScheduledPrefillServiceConfigDto? service, PrefillPlatform expectedServiceId)
    {
        if (service is null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"Missing scheduled prefill config for {expectedServiceId}.");
        }

        if (service.ServiceId != expectedServiceId)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"Service config ServiceId '{service.ServiceId}' does not match its container slot '{expectedServiceId}'.");
        }

        if (service.PersistenceMode is { } persistenceMode && !Enum.IsDefined(persistenceMode))
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{expectedServiceId} PersistenceMode '{persistenceMode}' is not a supported value.");
        }

        if (service.Schedules is null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{expectedServiceId} Schedules must not be null.");
        }

        var duplicateName = service.Schedules
            .GroupBy(schedule => schedule.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateName is not null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{expectedServiceId} schedule name '{duplicateName.Key}' must be unique.");
        }

        foreach (var schedule in service.Schedules)
        {
            ValidateSchedule(schedule, expectedServiceId);
        }
    }

    private static void ValidateSchedule(
        ScheduledPrefillSchedule schedule,
        PrefillPlatform serviceId)
    {
        if (schedule.Id == Guid.Empty)
        {
            throw new ScheduledPrefillConfigValidationException($"{serviceId} schedule Id must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(schedule.Name)
            || schedule.Name.Length > 100
            || schedule.Name != schedule.Name.Trim())
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule Name must be trimmed, non-empty, and no longer than 100 characters.");
        }

        if (!Enum.IsDefined(schedule.NotificationMode)
            || !Enum.IsDefined(schedule.NotificationDisplayMode))
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' has an unsupported notification setting.");
        }

        if (!IsIntervalHoursValid(schedule.IntervalHours))
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' IntervalHours must be -1, 0, or between 0 and {MaxIntervalHours} hours.");
        }

        if (schedule.CustomSchedule is { } customSchedule
            && ScheduleTiming.Validate(customSchedule) is { } scheduleProblem)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' is not usable. {scheduleProblem}");
        }

        if (schedule.SelectedAppIds is null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' SelectedAppIds must not be null.");
        }

        if (schedule.SelectedAppIds.Any(string.IsNullOrWhiteSpace)
            || schedule.SelectedAppIds.Distinct(StringComparer.Ordinal).Count() != schedule.SelectedAppIds.Count)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' SelectedAppIds must contain distinct, non-empty values.");
        }

        if (schedule.OperatingSystems is null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' OperatingSystems must not be null.");
        }

        if (schedule.OperatingSystems.Distinct().Count() != schedule.OperatingSystems.Count
            || schedule.OperatingSystems.Any(os => !Enum.IsDefined(os)))
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' OperatingSystems contains duplicate or unsupported values.");
        }

        if (SupportsOperatingSystemSelection(serviceId) && schedule.OperatingSystems.Count == 0)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' must select at least one operating system.");
        }

        if (!Enum.IsDefined(schedule.Preset))
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' Preset is not supported.");
        }

        if (schedule.Preset == ScheduledPrefillPreset.Top)
        {
            if (schedule.TopCount is null or <= 0)
            {
                throw new ScheduledPrefillConfigValidationException(
                    $"{serviceId} schedule '{schedule.Name}' requires a positive TopCount.");
            }
        }
        else if (schedule.TopCount is not null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} schedule '{schedule.Name}' TopCount must be null unless Preset is Top.");
        }

        ValidateMaxConcurrency(schedule.MaxConcurrency, serviceId);
    }

    private static void ValidateMaxConcurrency(ScheduledPrefillMaxConcurrencyDto? concurrency, PrefillPlatform serviceId)
    {
        if (concurrency is null)
        {
            throw new ScheduledPrefillConfigValidationException(
                $"{serviceId} MaxConcurrency must not be null.");
        }

        switch (concurrency.Mode)
        {
            case ScheduledPrefillMaxConcurrencyMode.Auto:
                if (concurrency.Value is not null)
                {
                    throw new ScheduledPrefillConfigValidationException(
                        $"{serviceId} MaxConcurrency.Value must be null when Mode is Auto.");
                }
                break;

            case ScheduledPrefillMaxConcurrencyMode.Fixed:
                if (concurrency.Value is null)
                {
                    throw new ScheduledPrefillConfigValidationException(
                        $"{serviceId} MaxConcurrency.Value is required when Mode is Fixed.");
                }

                if (concurrency.Value < MinFixedConcurrency || concurrency.Value > MaxFixedConcurrency)
                {
                    throw new ScheduledPrefillConfigValidationException(
                        $"{serviceId} MaxConcurrency.Value must be between {MinFixedConcurrency} and {MaxFixedConcurrency}.");
                }
                break;

            default:
                throw new ScheduledPrefillConfigValidationException(
                    $"{serviceId} MaxConcurrency.Mode '{concurrency.Mode}' is not a supported value.");
        }
    }
}

/// <summary>
/// Thrown by <see cref="ScheduledPrefillConfigFactory.Validate"/> when a scheduled prefill
/// configuration fails a validation rule. Carries an explicit, admin-facing message.
/// </summary>
public sealed class ScheduledPrefillConfigValidationException : Exception
{
    public ScheduledPrefillConfigValidationException(string message) : base(message)
    {
    }
}
