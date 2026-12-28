// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Infrastructure.Services.Scheduling;

namespace LancacheManager.Models;

public class ServiceScheduleInfo
{
    public string Key { get; set; } = "";
    public double IntervalHours { get; set; }
    public bool RunOnStartup { get; set; }
    public bool IsRunning { get; set; }
    public DateTime? LastRunUtc { get; set; }
    public DateTime? NextRunUtc { get; set; }
    public NotificationMode NotificationMode { get; set; }
    public bool SupportsNotifications { get; set; }
    public NotificationDisplayMode NotificationDisplayMode { get; set; }
    // True when this schedule has its own style; false when it follows the global default.
    public bool NotificationDisplayModeOverridden { get; set; }

    /// <summary>
    /// The custom schedule driving this service, or null when it runs on <see cref="IntervalHours"/>.
    /// When one is set it decides the next run outright and the interval is only what the service
    /// falls back to once the schedule is cleared, so the UI must read this before the interval.
    /// </summary>
    public CustomSchedule? CustomSchedule { get; set; }

    /// <summary>
    /// Set only on the Steam depot mapping schedule, and only while the scheduler has abandoned an
    /// incremental scan because Steam demands a full one. Null on every other service and whenever
    /// incremental is viable, so its presence alone answers "is a full scan required right now".
    /// </summary>
    public FullScanRequirement? PendingFullScan { get; set; }

    /// <summary>
    /// Set only on the game detection schedule, which is the one service whose run type the user
    /// chooses: the full scan, the incremental one, or hybrid, which picks between them from the
    /// clock. Null on every other service, so its presence alone answers "does this card offer a
    /// scan mode". Never null on game detection - a state file written before the setting existed
    /// reads as Full.
    /// </summary>
    public GameDetectionScanMode? ScanMode { get; set; }

    /// <summary>
    /// Set only on the game detection schedule: the scan type its next Run Now would request ("incremental"
    /// or "full"). Hybrid resolves it from the clock, so the browser cannot derive it from
    /// <see cref="ScanMode"/>. Null on every other service.
    /// </summary>
    public DetectionScanType? RunNowScanType { get; set; }

    /// <summary>
    /// Set only on the Xbox mapping schedule, and only while its sign-in is waiting for the user to
    /// approve a device code. The wait registers a tracked XboxMapping operation, which is what turns
    /// <see cref="IsRunning"/> true and grays out Run Now, so its presence alone answers "why is this
    /// row busy when no refresh was scheduled". Null on every other service.
    /// </summary>
    public bool? AwaitingSignIn { get; set; }

    /// <summary>
    /// Set only on the scheduled prefill schedule, which is the one service that runs several
    /// platforms under a single key. Keys are platform names and platform:scheduleId pairs, with
    /// schedule IDs in dashed GUID format. Each saved schedule owns its style; platform entries are
    /// fallbacks for older cards without a schedule ID. JSON dictionary keys may be camel-cased.
    /// It rides this snapshot rather than being fetched on its
    /// own so it reaches the notification bar through the same broadcast, which is also the only
    /// channel a guest session gets (the config endpoint itself is account-holder only).
    /// Null on every other service.
    /// </summary>
    public IReadOnlyDictionary<string, NotificationDisplayMode>? PlatformNotificationDisplayModes { get; set; }
}

/// <summary>
/// The two figures the viability check measured at the moment it gave up on an incremental depot
/// scan. They travel with the schedule so the Schedules card can put the "Full Scan Required" prompt
/// back on screen with the numbers the backend actually found, including after a page reload has
/// thrown away the SignalR event that carried them the first time.
/// </summary>
public class FullScanRequirement
{
    public uint ChangeGap { get; set; }
    public int EstimatedAppsToScan { get; set; }
}

/// <summary>
/// Live run status for a single scheduled service, consumed by the frontend notification recovery
/// pipeline to rehydrate an in-progress card after a page refresh. Serialized camelCase on the wire.
/// </summary>
public class ScheduleRunStatus
{
    public string? Status { get; set; }
    public bool IsRunning { get; set; }
    public string? OperationId { get; set; }
    public double PercentComplete { get; set; }
    public string? StageKey { get; set; }
    public IReadOnlyDictionary<string, object?>? Context { get; set; }
}

/// <summary>
/// How every notification without a style of its own renders. The body of the global display-mode
/// endpoint and the payload pushed to every client when it changes, so both read one shape.
/// </summary>
public sealed record GlobalNotificationDisplayMode(NotificationDisplayMode Mode);
