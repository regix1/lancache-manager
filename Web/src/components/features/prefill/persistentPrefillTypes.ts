// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { PrefillRun } from './hooks/prefillTypes';
import type { IntegrationReason } from '../../../types';

export type PersistentPrefillServiceId = 'Steam' | 'Epic' | 'Xbox' | 'BattleNet' | 'Riot';

export type LoginKey = PersistentPrefillServiceId | `${PersistentPrefillServiceId}:${string}`;

export type PersistentPrefillServiceKey = 'steam' | 'epic' | 'xbox' | 'battleNet' | 'riot';

export interface PersistentPrefillContainerDto {
  runs?: PrefillRun[];
  daemonInstanceId?: string | null;
  features?: string[];
  maxConcurrentRuns?: number;
  activeRunCount?: number;
  recovering?: boolean;
  sessionId: string;
  service: PersistentPrefillServiceId;
  isRunning: boolean;
  isAuthenticated: boolean;
  authUnknown?: boolean;
  daemonAuthExpiresAtUtc: string | null;
  authExpiresAtUtc: string;
  needsRelogin: boolean;
}

export type PersistentIntegrationLoginAvailability = {
  account?: string | null;
} & (
  | { available: true; reason?: IntegrationReason | null }
  | { available: false; reason: IntegrationReason }
);

export interface PersistentPrefillValiditySettings {
  days: number;
}

/**
 * Discriminator for a 404 from GET .../persistent/challenge (PersistentPrefillController's
 * ResolveRunningPersistentSession; wire shape PersistentSessionNotFoundResponse). Distinguishes a
 * persistent session that flipped to Failed (daemon socket dropped) from one that was simply never
 * started, so the UI can show different copy for each.
 */
export type PersistentSessionNotFoundState = 'notStarted' | 'errored';
