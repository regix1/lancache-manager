import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { declaredValue, inert, make } from './transpile-module.mjs';

const SCHEDULES = 'src/components/features/management/schedules/SchedulesSection.tsx';

/**
 * Mounts `SchedulesSection` on a hook store with shared stand-in hooks and helpers.
 * `bindings` replaces individual stand-ins (or receives `hooks` to build a hook on the same store).
 * Stand-in objects are created once per mount so effects that depend on them stay stable across draws.
 */
export const mountSchedulesSection = (bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const translation = { t: (key) => key };
  const scheduleDisplayModes = { defaultMode: 'full' };
  const mockMode = { mockMode: false };
  const managerLoading = {
    isLoading: false,
    setLoading: () => undefined,
    markLoaded: () => undefined
  };
  const optimisticPending = {
    isPending: () => false,
    markStarting: () => undefined,
    clearPending: () => undefined
  };
  const signalR = { on: () => undefined, off: () => undefined, isConnected: true };
  const notifications = { addNotification: () => undefined, runs: [] };
  const notifySuccess = { notifySuccess: () => undefined };
  const errorHandler = { notifyError: () => undefined };
  const picsProgress = {
    progress: null,
    isLoading: false,
    refreshProgress: async () => undefined,
    updateProgress: () => undefined
  };
  const steamWebApiStatus = { status: null };
  const setupStatus = { setupStatus: null, isSetupStatusKnown: false };
  const resolvedBindings = typeof bindings === 'function' ? bindings(hooks) : bindings;
  const Section = make(
    SCHEDULES,
    'SchedulesSection',
    withStubs(
      SCHEDULES,
      {
        React: { ...React, ...hooks },
        ...hooks,
        memo: React.memo,
        useTranslation: () => translation,
        useScheduleDisplayModes: () => scheduleDisplayModes,
        useMockMode: () => mockMode,
        useManagerLoading: () => managerLoading,
        useOptimisticPending: () => optimisticPending,
        useSignalR: () => signalR,
        useNotifications: () => notifications,
        useNotifySuccess: () => notifySuccess,
        useErrorHandler: () => errorHandler,
        usePicsProgress: () => picsProgress,
        useSteamWebApiStatus: () => steamWebApiStatus,
        useSetupStatus: () => setupStatus,
        useReconnectRefetch: () => undefined,
        readSchedules: declaredValue(
          'src/components/features/management/schedules/types.ts',
          'readSchedules'
        ),
        getErrorMessage: (error) => String(error),
        isUnansweredError: () => false,
        ...resolvedBindings
      },
      () => inert()
    )
  );
  return {
    draw: () => draw(() => Section({ isAdmin: true })),
    unmount
  };
};
