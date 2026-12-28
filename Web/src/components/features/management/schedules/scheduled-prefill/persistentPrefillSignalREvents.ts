// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { PERSISTENT_PREFILL_SERVICES } from '@components/features/prefill/persistentPrefillConstants';
import { getEventName } from '@components/features/prefill/hooks/prefillConstants';
import type { PersistentPrefillServiceId } from '@components/features/prefill/persistentPrefillTypes';

const PERSISTENT_PREFILL_EVENT_KEY: Record<PersistentPrefillServiceId, string> = {
  Steam: 'steam',
  Epic: 'epic',
  Xbox: 'xbox',
  BattleNet: 'battlenet',
  Riot: 'riot'
};

const CONTAINER_WATCH_BASE_EVENTS = [
  'AuthStateChanged',
  'DaemonSessionUpdated',
  'DaemonSessionCreated',
  'DaemonSessionTerminated',
  'PrefillStateChanged'
] as const;

export const persistentPrefillServiceToEventKey = (serviceId: PersistentPrefillServiceId): string =>
  PERSISTENT_PREFILL_EVENT_KEY[serviceId];

/** Resolves the platform-specific CredentialChallenge event name. */
export const getPersistentPrefillCredentialChallengeEvent = (
  serviceId: PersistentPrefillServiceId
): string => getEventName('CredentialChallenge', persistentPrefillServiceToEventKey(serviceId));

/** Resolves the platform-specific AuthStateChanged event name (the daemon-logged-in signal that
 *  completes a persistent login, e.g. once a Steam mobile device-confirmation is approved). */
export const getPersistentPrefillAuthStateChangedEvent = (
  serviceId: PersistentPrefillServiceId
): string => getEventName('AuthStateChanged', persistentPrefillServiceToEventKey(serviceId));

/** Resolves the platform-specific DaemonSessionUpdated event name; its session carries how the last sign-in ended. */
export const getPersistentPrefillSessionUpdatedEvent = (
  serviceId: PersistentPrefillServiceId
): string => getEventName('DaemonSessionUpdated', persistentPrefillServiceToEventKey(serviceId));

/** All SignalR events that should trigger a persistent-container list refresh. */
export const PERSISTENT_PREFILL_CONTAINER_SIGNALR_EVENTS = PERSISTENT_PREFILL_SERVICES.flatMap(
  ({ service }) =>
    CONTAINER_WATCH_BASE_EVENTS.map((base) =>
      getEventName(base, persistentPrefillServiceToEventKey(service))
    )
);
