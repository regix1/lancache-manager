// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Shared event utility functions for sorting and classifying events by status.
 * Used by DateRangePicker, TimeFilter and EventContext.
 */

import { parseUtcDate } from './timezone';

type EventStatus = 'active' | 'upcoming' | 'past';

interface EventWithTimes {
  startTimeUtc: string;
  endTimeUtc: string;
}

/**
 * Returns the earliest timestamp strictly in the future as a UTC ISO string, or null when none exist.
 */
export function nextFutureTimestamp(
  timestamps: readonly (string | null | undefined)[]
): string | null {
  const nowMs = Date.now();
  let earliestMs = Number.POSITIVE_INFINITY;

  for (const timestamp of timestamps) {
    if (!timestamp) continue;
    const ms = parseUtcDate(timestamp).getTime();
    if (Number.isFinite(ms) && ms > nowMs && ms < earliestMs) {
      earliestMs = ms;
    }
  }

  return Number.isFinite(earliestMs) ? new Date(earliestMs).toISOString() : null;
}

/** An event is active from its start up to, but not including, its end. */
function isEventActive(event: EventWithTimes, nowMs: number): boolean {
  return (
    parseUtcDate(event.startTimeUtc).getTime() <= nowMs &&
    nowMs < parseUtcDate(event.endTimeUtc).getTime()
  );
}

/** The events in `list` that are active at `nowMs`. */
export const filterActiveEvents = <T extends EventWithTimes>(list: T[], nowMs: number): T[] =>
  list.filter((event) => isEventActive(event, nowMs));

/**
 * Determines whether an event is active, upcoming, or past based on current time.
 */
export function getEventStatus(startUtc: string, endUtc: string): EventStatus {
  const now = Date.now();
  if (isEventActive({ startTimeUtc: startUtc, endTimeUtc: endUtc }, now)) return 'active';
  if (now < parseUtcDate(startUtc).getTime()) return 'upcoming';
  return 'past';
}

/**
 * Sorts events by status priority: active first, then upcoming, then past.
 * Within each group, sorts by start time ascending.
 */
export function sortEventsByStatus<T extends EventWithTimes>(events: T[]): T[] {
  const now = Date.now();
  return [...events].sort((a, b) => {
    const aStart = parseUtcDate(a.startTimeUtc).getTime();
    const bStart = parseUtcDate(b.startTimeUtc).getTime();

    const aIsActive = isEventActive(a, now);
    const bIsActive = isEventActive(b, now);
    const aIsUpcoming = now < aStart;
    const bIsUpcoming = now < bStart;

    if (aIsActive && !bIsActive) return -1;
    if (!aIsActive && bIsActive) return 1;
    if (aIsUpcoming && !bIsUpcoming) return -1;
    if (!aIsUpcoming && bIsUpcoming) return 1;

    return aStart - bStart;
  });
}
