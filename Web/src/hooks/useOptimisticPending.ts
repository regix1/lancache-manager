// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import type { UnifiedNotification } from '@contexts/notifications/types';

/**
 * Tracks optimistic "pending" state for operations that follow the pattern:
 *   user clicks → POST 202 Accepted → wait for *Started SignalR event → registry opens notification
 *
 * Usage:
 *   const { isPending, markStarting, clearOnNotification } = useOptimisticPending<string>();
 *
 *   // On click:
 *   const request = ApiService.start(key);
 *   markStarting(key, request);      // sets pending; arms the 5 s safety timeout once it answers
 *   await request;
 *
 *   // In a useEffect watching notifications:
 *   clearOnNotification(key, notifications, (n, k) => n.type === 'foo' && n.details?.service === k);
 */
export function useOptimisticPending<K extends string>(): {
  isPending: (key: K) => boolean;
  anyPending: boolean;
  markStarting: (key: K, request: Promise<unknown>) => void;
  clearPending: (key: K) => void;
  clearOnNotification: (
    key: K,
    notifications: UnifiedNotification[],
    matches: (n: UnifiedNotification, key: K) => boolean
  ) => void;
} {
  const [pendingKeys, setPendingKeys] = useState<Set<K>>(new Set());
  const timeoutRefs = useRef<Map<K, ReturnType<typeof setTimeout>>>(new Map());
  // The request each key is waiting on. While it is out, nothing but the caller drops the key.
  const requestRefs = useRef<Map<K, Promise<unknown>>>(new Map());
  // Keys whose run was listed while their request was still out. A run that ends before the answer
  // lists nothing after it, so the answer clears these keys at once.
  const listedRefs = useRef<Set<K>>(new Set());

  const clearKey = useCallback((key: K) => {
    requestRefs.current.delete(key);
    listedRefs.current.delete(key);
    setPendingKeys((prev) => {
      if (!prev.has(key)) return prev;
      const next = new Set(prev);
      next.delete(key);
      return next;
    });
    const existing = timeoutRefs.current.get(key);
    if (existing !== undefined) {
      clearTimeout(existing);
      timeoutRefs.current.delete(key);
    }
  }, []);

  const markStarting = useCallback(
    (key: K, request: Promise<unknown>, safetyTimeoutMs = 5000) => {
      // Clear any existing timeout for this key before re-arming
      const existing = timeoutRefs.current.get(key);
      if (existing !== undefined) {
        clearTimeout(existing);
        timeoutRefs.current.delete(key);
      }

      setPendingKeys((prev) => {
        const next = new Set(prev);
        next.add(key);
        return next;
      });
      requestRefs.current.set(key, request);
      listedRefs.current.delete(key);

      // The safety timeout covers a start event that never comes, so it runs from the answer: a
      // slow answer must not drop the busy state while its request is still out.
      const armTimeout = () => {
        if (requestRefs.current.get(key) !== request) return;
        if (listedRefs.current.has(key)) {
          clearKey(key);
          return;
        }
        requestRefs.current.delete(key);
        const handle = setTimeout(() => {
          clearKey(key);
        }, safetyTimeoutMs);
        timeoutRefs.current.set(key, handle);
      };
      void request.then(armTimeout, armTimeout);
    },
    [clearKey]
  );

  const clearOnNotification = useCallback(
    (
      key: K,
      notifications: UnifiedNotification[],
      matches: (n: UnifiedNotification, key: K) => boolean
    ) => {
      if (!pendingKeys.has(key) || !notifications.some((n) => matches(n, key))) return;
      if (requestRefs.current.has(key)) {
        listedRefs.current.add(key);
      } else {
        clearKey(key);
      }
    },
    [pendingKeys, clearKey]
  );

  const isPending = useCallback((key: K) => pendingKeys.has(key), [pendingKeys]);

  const anyPending = pendingKeys.size > 0;

  // Cleanup all timeouts on unmount
  useEffect(() => {
    return () => {
      // eslint-disable-next-line react-hooks/exhaustive-deps
      timeoutRefs.current.forEach((handle) => clearTimeout(handle));
    };
  }, []);

  return { isPending, anyPending, markStarting, clearPending: clearKey, clearOnNotification };
}
