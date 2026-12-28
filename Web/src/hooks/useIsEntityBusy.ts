// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useMemo } from 'react';
import { useNotifications } from '../contexts/notifications/useNotifications';
import type { NotificationType } from '../contexts/notifications/types';
import type { EntityIdentifier } from '@components/features/management/game-detection/gameRemovalEntity';

const DEFAULT_KINDS: NotificationType[] = [
  'game_removal',
  'service_removal',
  'eviction_removal',
  'unmapped_file_removal'
];

export function useIsEntityBusy(
  identifier: EntityIdentifier,
  kinds: NotificationType[] = DEFAULT_KINDS
): boolean {
  const { runs } = useNotifications();

  const identifierKind = identifier.kind;
  const steamAppId = identifier.kind === 'steamGame' ? identifier.steamAppId : undefined;
  const epicAppId = identifier.kind === 'epicGame' ? identifier.epicAppId : undefined;
  const service =
    identifier.kind === 'service' || identifier.kind === 'namedGame'
      ? identifier.service
      : undefined;
  const gameKey = identifier.kind === 'namedGame' ? identifier.gameKey : null;

  return useMemo(() => {
    return runs.some((n) => {
      // A canceling removal still owns its entity until it unwinds. A waiting one carries no
      // game or service yet (its record holds only the queue's park state), so it never matches.
      if (!kinds.includes(n.type) || (n.status !== 'running' && n.status !== 'canceling')) {
        return false;
      }
      if (identifierKind === 'steamGame') return n.details?.steamAppId === steamAppId;
      // An Epic card matches a run of its own Epic id; a card without one matches nothing.
      if (identifierKind === 'epicGame')
        return epicAppId !== undefined && n.details?.epicAppId === epicAppId;
      // A named card matches a run of its own key and service, since two Xbox editions can share
      // a title; a card without a key matches nothing.
      if (identifierKind === 'namedGame')
        return gameKey != null && n.details?.gameKey === gameKey && n.details.service === service;
      // A service card is busy only for a run over the whole service, one that names no game.
      return (
        n.details?.service === service && !n.details?.gameName && n.details?.epicAppId === undefined
      );
    });
  }, [runs, kinds, identifierKind, steamAppId, epicAppId, service, gameKey]);
}
