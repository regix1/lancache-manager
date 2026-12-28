// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef } from 'react';

type TimeoutId = ReturnType<typeof setTimeout>;

/**
 * Returns a stable `schedule` function that wraps `setTimeout` with automatic
 * cleanup. Each new schedule cancels any pending timer so only one callback
 * is pending per component instance at a time. The pending timer is also
 * cleared when the component unmounts, and a schedule made after that (from
 * a request that settles later) arms nothing.
 */
export function useTimeoutCallback(delayMs: number): (fn: () => void) => void {
  const timerRef = useRef<TimeoutId | null>(null);
  const stoppedRef = useRef(false);

  const schedule = useCallback(
    (fn: () => void): void => {
      if (stoppedRef.current) return;
      if (timerRef.current !== null) {
        clearTimeout(timerRef.current);
        timerRef.current = null;
      }
      timerRef.current = setTimeout(() => {
        timerRef.current = null;
        fn();
      }, delayMs);
    },
    [delayMs]
  );

  useEffect(() => {
    // Set again on setup, so a remount of the same instance schedules once more.
    stoppedRef.current = false;
    return () => {
      stoppedRef.current = true;
      if (timerRef.current !== null) {
        clearTimeout(timerRef.current);
        timerRef.current = null;
      }
    };
  }, []);

  return schedule;
}
