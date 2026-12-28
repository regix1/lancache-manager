// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

/**
 * Shared classification for game-removal notifications (Steam / Epic / named
 * [Blizzard/Riot/Xbox]). Extracted because the epic/steam/named decision, its associated
 * i18n stage-key naming (epicRemove.* / gameRemove.* / namedRemove.* for the starting
 * phase), and the conditional identity-field spread (`{gameName, ...(steam && {steamAppId}),
 * ...(epic && {epicAppId})}`) were duplicated across detailMessageFormatters.ts,
 * notificationRegistry.ts, and recovery.ts and had to be kept in lockstep by hand.
 */

type RemovalKind = 'epic' | 'steam' | 'named';

interface RemovalKindEntity {
  steamAppId?: number | null;
  epicAppId?: string | null;
  entityKind?: 'steam' | 'epic' | 'named' | null;
}

/**
 * Classifies a removal entity into epic/steam/named. `entityKind` (only present on the REST
 * batch-recovery payload) is consulted first; SignalR event payloads carry no entityKind
 * field at all, so for them this reduces to the epicAppId-truthy / positive-steamAppId checks
 * every call site already used on its own.
 */
export function classifyRemovalKind(entity: RemovalKindEntity): RemovalKind {
  const isEpic = entity.entityKind === 'epic' || !!entity.epicAppId;
  if (isEpic) {
    return 'epic';
  }
  if (typeof entity.steamAppId === 'number' && entity.steamAppId > 0) {
    return 'steam';
  }
  return 'named';
}

/** i18n stage key for a removal kind at its start. */
export function removalStageKey(kind: RemovalKind): string {
  const family = kind === 'epic' ? 'epicRemove' : kind === 'steam' ? 'gameRemove' : 'namedRemove';
  return `signalr.${family}.starting`;
}

/**
 * Appends the scope-exclusive identity field (steamAppId for steam, epicAppId for epic,
 * neither for named) onto a base context/details object. `epicAppId` is only added when
 * truthy - even for an entity classified 'epic' via entityKind alone - matching the recovery
 * batch path's original guard.
 */
export function withRemovalIdentity<T extends object>(
  base: T,
  kind: RemovalKind,
  steamAppId?: number | null,
  epicAppId?: string | null
): T & { steamAppId?: number; epicAppId?: string } {
  return {
    ...base,
    ...(kind === 'steam' && typeof steamAppId === 'number' && { steamAppId }),
    ...(kind === 'epic' && epicAppId && { epicAppId })
  };
}
