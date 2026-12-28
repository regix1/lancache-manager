// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import ApiService from '@services/api.service';
import { assertOk } from '@services/apiError';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { getErrorMessage } from '@utils/error';
import {
  PREFILL_SERVICES,
  type GuestPrefillConfigChangedPayload,
  type PrefillServiceConfig
} from '@components/features/prefill/hooks/prefillServiceConfig';
import type { GameServiceId } from '@/types/gameService';
import { type GuestPrefillConfigResponse, toGuestPrefillConfig } from './guestPrefillConfig';

/** The install-wide guest thread limits a guest pane shows beside its own, and their read. */
export interface GuestThreadDefaults {
  /** A service's limit, `null` for no limit; a service whose limit is not read yet has no entry. */
  values: Partial<Record<GameServiceId, number | null>>;
  error: string | null;
  retrying: boolean;
  retry: () => Promise<void>;
}

/**
 * Reads the guest thread limits once for the Users page rather than once per guest pane, since a
 * switch between guests remounts the pane but changes none of them. Kept apart from the page's
 * other guest defaults because only a guest pane needs these five reads. `guestSessionId` is the
 * shown pane's session when it is a guest: picking one reads while nothing has been read yet or
 * the last read failed.
 */
export const useGuestThreadDefaults = (guestSessionId: string | null): GuestThreadDefaults => {
  const { on, off, isConnected } = useSignalR();
  const [values, setValues] = useState<GuestThreadDefaults['values']>({});
  const [error, setError] = useState<string | null>(null);
  // A Retry's read can be replaced by a reconnect read, so the Retry stays busy until the newest
  // read settles.
  const [retrying, setRetrying] = useState(false);
  const requestRef = useRef(0);
  // Set once a pane asks for the limits. A push never sets it, so the first pick still reads.
  const askedRef = useRef(false);
  // Services whose limit was pushed since the newest read left: that read's answer is older for
  // them, so they keep the pushed limit.
  const pushedServicesRef = useRef(new Set<GameServiceId>());

  // Reconnect, a pick and Retry can overlap; only the newest request writes values or the error.
  const load = useCallback(async (): Promise<void> => {
    const request = ++requestRef.current;
    pushedServicesRef.current.clear();
    try {
      const loaded = await Promise.all(
        PREFILL_SERVICES.filter((service: PrefillServiceConfig) => service.supportsMaxThreads).map(
          async (service: PrefillServiceConfig) => {
            const response = await fetch(service.guestConfigPath, ApiService.getFetchOptions());
            await assertOk(response);
            const config = (await response.json()) as GuestPrefillConfigResponse;
            return {
              id: service.id,
              maxThreadCount: toGuestPrefillConfig(service, config).maxThreadCount
            };
          }
        )
      );
      if (request !== requestRef.current) return;
      const fresh = loaded.filter(
        (item: { id: GameServiceId; maxThreadCount: number | null }) =>
          !pushedServicesRef.current.has(item.id)
      );
      setValues((previous: GuestThreadDefaults['values']) => {
        const next = { ...previous };
        for (const item of fresh) next[item.id] = item.maxThreadCount;
        return next;
      });
      setError(null);
      setRetrying(false);
    } catch (err: unknown) {
      if (request !== requestRef.current) return;
      setError(getErrorMessage(err));
      setRetrying(false);
    }
  }, []);

  useEffect(() => {
    if (guestSessionId === null) return;
    if (askedRef.current && error === null) return;
    askedRef.current = true;
    void load();
    // Only a new guest pick reads; the error is read at that moment, not watched.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [guestSessionId, load]);

  // Each service names its thread limit after itself on its own event.
  useEffect(() => {
    const subscriptions = PREFILL_SERVICES.flatMap((service: PrefillServiceConfig) =>
      service.supportsMaxThreads
        ? [
            {
              eventName: service.guestConfigChangedEvent,
              handler: (event: GuestPrefillConfigChangedPayload): void => {
                if (!(service.configEventThreadField in event)) return;
                const threadCount = event[service.configEventThreadField] ?? null;
                pushedServicesRef.current.add(service.id);
                setValues((previous: GuestThreadDefaults['values']) => ({
                  ...previous,
                  [service.id]: threadCount
                }));
              }
            }
          ]
        : []
    );
    for (const subscription of subscriptions) on(subscription.eventName, subscription.handler);
    return () => {
      for (const subscription of subscriptions) off(subscription.eventName, subscription.handler);
    };
  }, [on, off]);

  // A push missed while the socket was down is recovered by reading again, once a pane has asked.
  useReconnectRefetch(isConnected, () => {
    if (askedRef.current) void load();
  });

  const retry = (): Promise<void> => {
    askedRef.current = true;
    setRetrying(true);
    return load();
  };

  return { values, error, retrying, retry };
};
