// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Stateless push-ordering helpers shared by the Prefill Sessions section and the page header.
 * Each caller holds its own per-session push counter map in a ref and passes it in.
 */

export function recordSessionPush(pushCounts: Map<string, number>, sessionId: string): void {
  pushCounts.set(sessionId, (pushCounts.get(sessionId) ?? 0) + 1);
}

export function snapshotSessionPushes(
  pushCounts: ReadonlyMap<string, number>
): Map<string, number> {
  return new Map(pushCounts);
}

export function pushedSessionsSince<T extends { id: string }>(
  current: readonly T[],
  pushCounts: ReadonlyMap<string, number>,
  pushesAtStart: ReadonlyMap<string, number>
): T[] {
  return current.filter((session) => pushCounts.get(session.id) !== pushesAtStart.get(session.id));
}

export function overlayPushedSessions<T extends { id: string }>(
  fetched: readonly T[],
  pushed: readonly T[]
): T[] {
  return fetched.map((session) => pushed.find((entry) => entry.id === session.id) ?? session);
}
