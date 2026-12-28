// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Controllers;
using LancacheManager.Infrastructure.Services.Scheduling;
using LancacheManager.Models;

namespace LancacheManager.Core.Interfaces;

public interface IServiceScheduleRegistry
{
    IReadOnlyList<ServiceScheduleInfo> GetAll();
    ServiceScheduleInfo? Get(string serviceKey);
    void SetInterval(string serviceKey, double intervalHours);
    void SetRunOnStartup(string serviceKey, bool runOnStartup);
    void SetNotificationMode(string serviceKey, NotificationMode mode);

    /// <summary>
    /// Sets how the service's run notifications render in the notification bar (full card vs a
    /// condensed status line). Pure UI display state - no live service instance reads it, unlike
    /// <see cref="SetNotificationMode"/>.
    /// </summary>
    void SetNotificationDisplayMode(string serviceKey, NotificationDisplayMode mode);

    /// <summary>
    /// Removes the service's own display style, so its notifications follow the global default
    /// again.
    /// </summary>
    void ClearNotificationDisplayMode(string serviceKey);

    /// <summary>
    /// How every notification without a style of its own renders.
    /// </summary>
    NotificationDisplayMode GetGlobalNotificationDisplayMode();

    /// <summary>
    /// Stores the global display default, pushes it to every client, and re-sends the schedule
    /// list, because every schedule without a style of its own now resolves to it. The caller does
    /// not broadcast the schedules again.
    /// </summary>
    Task SetGlobalNotificationDisplayModeAsync(NotificationDisplayMode mode);

    /// <summary>
    /// Pushes the stored global display default to every client via
    /// <c>NotificationDisplayModeChanged</c>, serialized with <see cref="BroadcastSchedulesAsync"/>.
    /// The reset route calls it after <see cref="ResetToDefaults"/>, which stores the value and sends
    /// nothing.
    /// </summary>
    Task PublishGlobalNotificationDisplayModeAsync();

    /// <summary>
    /// Sets the scan the schedule runs on each automatic tick and on Run Now. Returns false when the
    /// key names a schedule that has no scan mode, in which case nothing is stored: game detection is
    /// the only schedule with one, and storing its mode under another key would hide a value the user
    /// can never see or clear behind a card that shows no dropdown.
    /// </summary>
    bool SetScanMode(string serviceKey, GameDetectionScanMode mode);

    /// <summary>
    /// Sets the custom schedule that decides when the service runs, or clears it with <c>null</c> so
    /// the service returns to its interval. Returns false when the key names a service whose loop
    /// cannot honor a schedule, in which case nothing is stored: a schedule the UI shows as active
    /// while the service keeps running on its old interval is worse than refusing to save one.
    /// When <paramref name="expected"/> is given, compares it against the running interval and custom
    /// schedule under lock before writing.
    /// </summary>
    bool SetCustomSchedule(string serviceKey, CustomSchedule? schedule, StoredTiming? expected = null);

    /// <summary>
    /// Triggers an immediate run of the service, bypassing the scheduled interval, and reports the
    /// run state observed immediately before the trigger was armed. When that state already reports
    /// <see cref="ScheduleRunStatus.IsRunning"/> = <c>true</c>, this call could not start a second run
    /// (see the run queue in <c>ScheduledServiceBase</c>, which admits one waiting run) - the caller is
    /// colliding with the run described by the returned status, not starting a new one.
    ///
    /// SkippedReason identifies a retained download hold before the loop is armed.
    /// FollowUpWaiting reports whether admission retained an additional run behind current work.
    /// Throws a conflict when the service is scheduled prefill and no prefill schedule is enabled.
    /// </summary>
    Task<(ScheduleRunStatus Status, string? SkippedReason, bool FollowUpWaiting)> TriggerRunAsync(
        string serviceKey,
        ScheduleActor? actor = null);

    /// <summary>
    /// Returns the live run status for a service by its key, or <c>null</c> when the key maps to no
    /// tracked operation type (an unknown key). When the key is known but no operation is currently
    /// active, the returned status reports <see cref="ScheduleRunStatus.IsRunning"/> = <c>false</c>.
    /// </summary>
    ScheduleRunStatus? GetRunStatus(string serviceKey);

    /// <summary>
    /// Triggers an immediate run of every VISIBLE idle service (both scheduled and configurable),
    /// regardless of their interval, using the same visibility gate as <see cref="GetAll"/> so the
    /// counts never exceed the rows the user can see. A service with a pending, starting or active
    /// run is left alone and counted as already running; no second run waits behind it.
    /// Services refused before they were armed are counted separately
    /// with the single reason they all share, so the fan-out still triggers everything that can run
    /// rather than being blocked as a whole.
    /// </summary>
    Task<(int TriggeredCount, int AlreadyRunningCount, int SkippedCount, string? SkippedReason)> TriggerAllAsync(
        ScheduleActor? actor = null);

    void ResetToDefaults();

    /// <summary>
    /// Broadcasts the current schedule list to all SignalR clients via <c>SchedulesUpdated</c>.
    /// Call this when a service's visibility changes (e.g. after GC Aggressiveness is flipped)
    /// so the Schedules UI can show/hide conditionally visible cards without a page reload.
    /// Fire-and-forget - matches the existing <c>OnServiceExecutionStateChangedAsync</c> pattern.
    /// </summary>
    void NotifySchedulesChanged();

    /// <summary>
    /// Broadcasts the current schedule list to all SignalR clients via <c>SchedulesUpdated</c>, awaiting
    /// the send. Serialized so it never interleaves with a concurrent run start/end broadcast: the
    /// snapshot is taken at send time and only one send is in flight at once, so the last delivered
    /// payload is always current. Every SchedulesUpdated emitter (controllers included) must route
    /// through here rather than calling the notification service directly, or an out-of-order stale
    /// snapshot could leave a finished service stuck showing "running".
    /// </summary>
    Task BroadcastSchedulesAsync();
}
