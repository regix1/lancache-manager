// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import ApiService from '@services/api.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type { NotificationDisplayModeChangedEvent } from '@contexts/SignalRContext/types';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { getErrorMessage } from '@utils/error';
import type {
  NotificationDisplayMode,
  ServiceScheduleInfo
} from '@components/features/management/schedules/types';

type ScheduleDisplayModeMap = Record<string, NotificationDisplayMode>;

interface ScheduleDisplayModes {
  modes: ScheduleDisplayModeMap;
  defaultMode: NotificationDisplayMode;
  /** False until the first read of both settles, answered or not. */
  ready: boolean;
  /** False until the global default was read or pushed; `defaultMode` is then nobody's choice. */
  defaultModeRead: boolean;
  /** Why the last read of the global default failed, only while it was never read. */
  defaultModeError: string | null;
  /** Reads both again; Retry for the global default. */
  retry: () => Promise<void>;
}

/**
 * A schedule that runs several platforms under one key contributes an entry per platform as well as
 * its own, keyed `<serviceKey>:<platform>[:<scheduleId>]`. Normalize the casing used by REST
 * dictionary keys and SignalR platform names. Scheduled prefill is the only one today.
 */
export const platformDisplayModeKey = (
  serviceKey: string,
  platform: string,
  scheduleId?: string
): string =>
  `${serviceKey}:${platform.toLowerCase()}${scheduleId ? `:${scheduleId.toLowerCase()}` : ''}`;

const toDisplayModeMap = (schedules: ServiceScheduleInfo[]): ScheduleDisplayModeMap => {
  const map: ScheduleDisplayModeMap = {};
  for (const schedule of schedules) {
    map[schedule.key] = schedule.notificationDisplayMode;
    for (const [platform, mode] of Object.entries(
      schedule.platformNotificationDisplayModes ?? {}
    )) {
      map[platformDisplayModeKey(schedule.key, platform)] = mode;
    }
  }
  return map;
};

/** A failed first read leaves notifications as full cards until a push or later read succeeds. */
export function useScheduleDisplayModes(): ScheduleDisplayModes {
  const [displayModes, setDisplayModes] = useState<ScheduleDisplayModeMap>({});
  const [defaultMode, setDefaultMode] = useState<NotificationDisplayMode>('full');
  const [ready, setReady] = useState(false);
  const [defaultModeRead, setDefaultModeRead] = useState(false);
  const [defaultReadError, setDefaultReadError] = useState<string | null>(null);
  const { on, off, invoke, isConnected } = useSignalR();
  const isConnectedRef = useRef(isConnected);
  isConnectedRef.current = isConnected;
  const schedulesGeneration = useRef(0);
  const defaultGeneration = useRef(0);
  const resyncPending = useRef({ schedules: false, defaultMode: false });
  const active = useRef(true);

  const applySchedules = useCallback((schedules: ServiceScheduleInfo[]): void => {
    schedulesGeneration.current += 1;
    resyncPending.current.schedules = false;
    setDisplayModes(toDisplayModeMap(schedules));
  }, []);

  const applyDefault = useCallback((event: NotificationDisplayModeChangedEvent): void => {
    defaultGeneration.current += 1;
    resyncPending.current.defaultMode = false;
    setDefaultMode(event.mode);
    setDefaultModeRead(true);
  }, []);

  const refresh = useCallback(async (): Promise<void> => {
    // Joining first closes the connection window in which a GET could miss a settings push. Before the
    // first connect there is nothing to join yet, and that connect runs this again.
    if (isConnectedRef.current) await Promise.allSettled([invoke('JoinAuthenticatedGroupAsync')]);
    if (!active.current) return;

    const schedulesRequest = schedulesGeneration.current;
    const defaultRequest = defaultGeneration.current;
    await Promise.all([
      ApiService.getSchedules()
        .then((schedules) => {
          if (active.current && schedulesGeneration.current === schedulesRequest) {
            applySchedules(schedules);
          }
        })
        .catch((error: unknown) => {
          if (active.current && schedulesGeneration.current === schedulesRequest) {
            resyncPending.current.schedules = true;
          }
          console.error('useScheduleDisplayModes seed failed:', error);
        }),
      ApiService.getGlobalNotificationDisplayMode()
        .then((mode) => {
          if (active.current && defaultGeneration.current === defaultRequest) {
            applyDefault({ mode });
          }
        })
        .catch((error: unknown) => {
          if (active.current && defaultGeneration.current === defaultRequest) {
            resyncPending.current.defaultMode = true;
            setDefaultReadError(getErrorMessage(error));
          }
          console.error('useScheduleDisplayModes default seed failed:', error);
        })
    ]);
    // The bar draws no card before this, so a reload never shows one full and then moves it.
    if (active.current) setReady(true);
  }, [invoke, applySchedules, applyDefault]);

  const retryPending = useCallback((): void => {
    if (resyncPending.current.schedules || resyncPending.current.defaultMode) {
      void refresh();
    }
  }, [refresh]);

  useEffect(() => {
    active.current = true;
    on('SchedulesUpdated', applySchedules);
    on('NotificationDisplayModeChanged', applyDefault);
    on('OperationUpdated', retryPending);
    const handleVisibility = (): void => {
      if (document.visibilityState === 'visible') retryPending();
    };
    document.addEventListener('visibilitychange', handleVisibility);
    void refresh();
    return () => {
      active.current = false;
      schedulesGeneration.current += 1;
      defaultGeneration.current += 1;
      off('SchedulesUpdated', applySchedules);
      off('NotificationDisplayModeChanged', applyDefault);
      off('OperationUpdated', retryPending);
      document.removeEventListener('visibilitychange', handleVisibility);
    };
  }, [on, off, applySchedules, applyDefault, retryPending, refresh]);

  useReconnectRefetch(isConnected, () => {
    void refresh();
  });

  return {
    modes: displayModes,
    defaultMode,
    ready,
    defaultModeRead,
    defaultModeError: defaultModeRead ? null : defaultReadError,
    retry: refresh
  };
}
