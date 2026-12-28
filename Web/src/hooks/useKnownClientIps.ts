// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId,
  type SignalREventName
} from '@contexts/SignalRContext/types';
import type { ClientStat } from '../types';
import { useErrorHandler } from './useErrorHandler';
import { useLoadLifecycle } from './useLoadLifecycle';
import { useReconnectRefetch } from './useReconnectRefetch';
import { useTimeoutCallback } from './useTimeoutCallback';

interface KnownClientIps {
  clientIps: string[];
  loading: boolean;
  /** Whether a read has worked, so an empty list means that there are no addresses. */
  loaded: boolean;
  /** Why the last read failed. */
  error: string | null;
  /** Reloads if the list has gone stale. Safe to call whenever the list becomes visible. */
  refresh: () => Promise<void>;
}

/** Successive group writes can land within a moment of each other, so the burst collapses into one load. */
const REFRESH_DEBOUNCE_MS = 1000;

/** Matches the API's own ceiling: the server clamps this to its configured MaxClientsPerRequest. */
const CLIENT_LIMIT = 2147483647;

/** The reset tables that change how these addresses group; a failed reset of any of them reads again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['ClientGroups', 'ClientGroupMembers'];

const CLIENT_GROUP_EVENTS: readonly SignalREventName[] = [
  'ClientGroupCreated',
  'ClientGroupUpdated',
  'ClientGroupDeleted',
  'ClientGroupsCleared'
];

/**
 * The client IPs behind the Management > Clients pickers, kept in step with client group changes.
 *
 * Fetched without time params: management surfaces must not be narrowed by the dashboard's range.
 * A group event means the rows changed, so it reloads unconditionally; `refresh` only asks to be
 * current, which a load in flight or a recent one already satisfies.
 */
export function useKnownClientIps(): KnownClientIps {
  const { authMode, isLoading: authLoading } = useAuth();
  const { mockMode } = useMockMode();
  const { on, off, isConnected } = useSignalR();
  const { notifyError } = useErrorHandler();
  const { t } = useTranslation();
  const [clientIps, setClientIps] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [loaded, setLoaded] = useState(false);
  const authModeRef = useRef(authMode);
  const scheduleReload = useTimeoutCallback(REFRESH_DEBOUNCE_MS);

  const { error, load, reset } = useLoadLifecycle<ClientStat[]>({
    // Mock mode shows the generated groups, never a real network's addresses.
    canLoad: () =>
      !mockMode && (authModeRef.current === 'authenticated' || authModeRef.current === 'guest'),
    request: (signal: AbortSignal) =>
      ApiService.getClientStats(
        signal,
        undefined,
        undefined,
        undefined,
        true,
        undefined,
        CLIENT_LIMIT
      ),
    onLoaded: (stats: ClientStat[]) => {
      setClientIps(stats.map((stat) => stat.clientIp));
      setLoaded(true);
    },
    onFailed: (error: unknown) => {
      notifyError(t('management.sections.clients.errors.failedToLoadIps'), error, {
        silent: true,
        logLabel: 'Failed to fetch all client IPs'
      });
    },
    onSettled: () => {
      setLoading(false);
    }
  });

  useEffect(() => {
    // Written here rather than in its own effect so its ordering against the load below is defined.
    authModeRef.current = authMode;
    if (authLoading) return;
    if (!mockMode && (authMode === 'authenticated' || authMode === 'guest')) {
      void load(false);
    } else {
      reset();
      setClientIps([]);
      setLoaded(false);
      setLoading(false);
    }
  }, [authLoading, authMode, load, mockMode, reset]);

  // Stable, so a caller can depend on it without its effect re-running for the hook's own reasons.
  const refresh = useCallback(() => load(false), [load]);

  // Events raised while the socket was down are never delivered, which is exactly what the
  // freshness window cannot account for, so a genuine reconnect forces a reload.
  useReconnectRefetch(isConnected, () => {
    void load(true);
  });

  useEffect(() => {
    const handleGroupsChanged = () => {
      scheduleReload(() => {
        void load(true);
      });
    };

    // A reset can fail after its delete was committed, and then ClientGroupsCleared never goes out.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      void load(true);
    };

    CLIENT_GROUP_EVENTS.forEach((eventName) => on(eventName, handleGroupsChanged));
    on('DatabaseResetProgress', handleDatabaseResetProgress);

    return () => {
      CLIENT_GROUP_EVENTS.forEach((eventName) => off(eventName, handleGroupsChanged));
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }, [on, off, load, scheduleReload]);

  return { clientIps, loading, loaded, error, refresh };
}
