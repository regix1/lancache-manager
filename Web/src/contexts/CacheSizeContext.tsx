// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useCallback, useRef, useEffect, type ReactNode } from 'react';
import i18n from '@/i18n';
import ApiService from '@services/api.service';
import { getErrorMessage, isAbortError, isRefusal } from '@utils/error';
import type { CacheSizeInfo } from '@/types';
import { useSignalR } from './SignalRContext/useSignalR';
import { useAuth } from '@contexts/useAuth';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useRepairEnd } from '@hooks/useRepairEnd';
import { CacheSizeContext, type CacheSizeContextType } from './CacheSizeContext.types';

interface CacheSizeProviderProps {
  children: ReactNode;
}

export const CacheSizeProvider: React.FC<CacheSizeProviderProps> = ({ children }) => {
  const { on, off, isConnected } = useSignalR();
  const { isAdmin } = useAuth();
  const [cacheSize, setCacheSize] = useState<CacheSizeInfo | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const [hasFetched, setHasFetched] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [denialReason, setDenialReason] = useState<string | null>(null);
  const abortControllerRef = useRef<AbortController | null>(null);
  // A completion event can land while the single-flight read is still open. Remember that a
  // refetch was requested and run exactly one once the in-flight read settles, so the fresh
  // persisted result is never dropped by the single-flight guard.
  const pendingRefetchRef = useRef(false);
  // Stable handle to the latest fetch so the settle path can trigger the pending refetch without
  // widening the callback's dependency list.
  const fetchRef = useRef<(force?: boolean) => Promise<void>>(() => Promise.resolve());
  // A read asked for while the tab is hidden is held, not dropped: the event that asked for it
  // will not come again, so it runs when the tab is shown.
  const readSkippedWhileHiddenRef = useRef(false);

  const fetchCacheSize = useCallback(async (force?: boolean) => {
    // Force refresh supersedes an in-flight read; non-force requests stay single-flight but
    // queue one refetch so a completion event that arrives mid-flight still reloads the result.
    if (!force) {
      if (abortControllerRef.current) {
        pendingRefetchRef.current = true;
        return;
      }
      if (document.hidden) {
        readSkippedWhileHiddenRef.current = true;
        return;
      }
    }

    // Cancel any in-flight request, then arm a fresh controller so this fetch is actually
    // abortable (a real cancel then rejects with an AbortError, filtered below).
    if (abortControllerRef.current) {
      abortControllerRef.current.abort();
    }
    const controller = new AbortController();
    abortControllerRef.current = controller;

    // A failure already on screen stays until this read answers, so its Retry keeps the box.
    setIsLoading(true);
    setDenialReason(null);

    try {
      const size = await ApiService.getCacheSize(force, controller.signal);
      // Mark fetched even for a scanning/waiting response. hasFetched gates only the CONSUMER's
      // one-shot mount fetch; leaving it false while a scan runs makes that effect re-fire every
      // time isLoading toggles back, spinning GET /cache/size for the scan's whole duration. The
      // authoritative result is still delivered by CacheScanComplete (and the reconnect resync),
      // which call fetchCacheSize directly and do not consult hasFetched. Keep the last size.
      setHasFetched(true);
      setError(null);
      if ('scanning' in size || 'status' in size) {
        return;
      }
      if ('available' in size) {
        // No persisted scan exists yet. This is the cache panel's normal empty state; only
        // the configured schedule or an explicit cache-size scan should launch the full-disk walk.
        setCacheSize(null);
        return;
      }
      setCacheSize(size);
    } catch (err) {
      // A real cancel (superseded request or unmount) rejects with an AbortError; it is not a
      // failure.
      if (isAbortError(err)) {
        return;
      }

      // A 400 is the server declining to scan right now, not a failure. Recorded separately so
      // the card keeps the last known size and the mount fetch, which is gated on `error`, is
      // still free to run on the next mount.
      if (isRefusal(err)) {
        setHasFetched(true);
        setError(null);
        setDenialReason(err.message);
        return;
      }

      console.error('[CacheSize] Failed to fetch cache size:', err);
      setHasFetched(true);
      setError(
        err instanceof Error
          ? getErrorMessage(err)
          : i18n.t('management.cache.errors.calculateSizeFailed')
      );
    } finally {
      // Only clear the ref if this fetch still owns it - a newer request may have already
      // replaced the controller. The superseded request must not mark that newer fetch idle.
      if (abortControllerRef.current === controller) {
        setIsLoading(false);
        abortControllerRef.current = null;
        if (pendingRefetchRef.current) {
          // Drain the single pending refetch now that the guard is clear.
          pendingRefetchRef.current = false;
          void fetchRef.current();
        }
      }
    }
  }, []);

  // Keep a stable handle to the latest fetch for the settle-path drain above.
  useEffect(() => {
    fetchRef.current = fetchCacheSize;
  }, [fetchCacheSize]);

  // Explicit and scheduled scans emit this only after the new result has been persisted.
  // Keep the global cache-size state current even when the management cache panel is unmounted.
  // Admin-only: /cache/size 403s for guests, and this provider is global (mounted for every
  // session), so a guest's page must not send it.
  useEffect(() => {
    const handleCacheScanComplete = () => {
      if (isAdmin) {
        void fetchCacheSize();
      }
    };

    on('CacheScanComplete', handleCacheScanComplete);
    return () => off('CacheScanComplete', handleCacheScanComplete);
  }, [on, off, isAdmin, fetchCacheSize]);

  // A reconnect can swallow the CacheScanComplete of a scan that finished while the socket was
  // down - resync the persisted size on a genuine reconnect. Admin-only, as above, so an
  // admin->guest switch does not fire it either.
  useReconnectRefetch(isConnected, () => {
    if (isAdmin) {
      void fetchCacheSize();
    }
  });

  // The server applies a clear's ending to the saved scan before the clear's Complete event (a
  // finished Clear all deletes it), and the clear's repair can change it again when it ends. Both
  // reads live here rather than in the cache card, which unmounts when the page changes; the read
  // keeps the last figure on screen until the server answers. Admin-only, as above.
  useEffect(() => {
    const handleCacheClearingComplete = () => {
      if (isAdmin) {
        void fetchCacheSize();
      }
    };

    on('CacheClearingComplete', handleCacheClearingComplete);
    return () => off('CacheClearingComplete', handleCacheClearingComplete);
  }, [on, off, isAdmin, fetchCacheSize]);

  useRepairEnd(['cache_clearing'], () => {
    if (isAdmin) {
      void fetchCacheSize();
    }
  });

  useEffect(() => {
    const handleVisibilityChange = () => {
      if (!document.hidden && readSkippedWhileHiddenRef.current) {
        readSkippedWhileHiddenRef.current = false;
        void fetchCacheSize();
      }
    };

    document.addEventListener('visibilitychange', handleVisibilityChange);
    return () => document.removeEventListener('visibilitychange', handleVisibilityChange);
  }, [fetchCacheSize]);

  // Cleanup on unmount
  useEffect(() => {
    return () => {
      if (abortControllerRef.current) {
        abortControllerRef.current.abort();
      }
    };
  }, []);

  const contextValue: CacheSizeContextType = {
    cacheSize,
    isLoading,
    hasFetched,
    error,
    denialReason,
    fetchCacheSize
  };

  return <CacheSizeContext.Provider value={contextValue}>{children}</CacheSizeContext.Provider>;
};
