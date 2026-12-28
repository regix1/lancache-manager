// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type {
  LoginKey,
  PersistentPrefillServiceId,
  PersistentPrefillServiceKey
} from './persistentPrefillTypes';

/** Splits a login key into its service id and, for a Prefill page session, its session id. */
export function splitLoginKey(key: LoginKey): {
  service: PersistentPrefillServiceId;
  sessionId: string | null;
} {
  const colon = key.indexOf(':');
  if (colon === -1) {
    return { service: key as PersistentPrefillServiceId, sessionId: null };
  }
  return {
    service: key.slice(0, colon) as PersistentPrefillServiceId,
    sessionId: key.slice(colon + 1)
  };
}

export const PERSISTENT_PREFILL_SERVICES = [
  {
    key: 'steam',
    service: 'Steam',
    labelKey: 'prefill.persistent.services.steam'
  },
  {
    key: 'epic',
    service: 'Epic',
    labelKey: 'prefill.persistent.services.epic'
  },
  {
    key: 'xbox',
    service: 'Xbox',
    labelKey: 'prefill.persistent.services.xbox'
  },
  {
    key: 'battleNet',
    service: 'BattleNet',
    labelKey: 'prefill.persistent.services.battleNet'
  },
  {
    key: 'riot',
    service: 'Riot',
    labelKey: 'prefill.persistent.services.riot'
  }
] as const satisfies readonly {
  key: PersistentPrefillServiceKey;
  service: PersistentPrefillServiceId;
  labelKey: string;
}[];

export const PERSISTENT_PREFILL_VALIDITY_BOUNDS = {
  min: 1,
  max: 365
} as const;
