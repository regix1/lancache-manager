// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState, type RefObject } from 'react';
import ApiService from '@services/api.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { getErrorMessage, isAbortError } from '@utils/error';
import {
  EVICTION_SETTINGS_CHANGED_EVENT,
  type EvictionSettingsChangedDetail
} from '@components/features/management/sections/managementStorageKeys';

interface EvictionModeState {
  /** The evicted-data mode in force; null until the first read, push or in-tab event answers. */
  mode: string | null;
  loading: boolean;
  error: string | null;
  reload: () => void;
  /** Moved by every read and every push; a read whose number is no longer current writes nothing. */
  requestRef: RefObject<number>;
}

/**
 * The evicted-data mode, from the settings read, the server's push when any browser saves, and the
 * in-tab event the Storage card raises on its own save. The newest of them wins: a push moves the
 * request counter before it writes, so an older read's answer is dropped. The dropped read can no
 * longer end its loading or clear its failure, so the push does both.
 *
 * Mock mode has no stored setting behind it: no read is sent and each caller shows its own mock mode.
 * The server refuses the read to anyone but an account, so a guest's page sends none either.
 */
export function useEvictionMode(): EvictionModeState {
  const { isConnected, on, off } = useSignalR();
  const { isAdmin } = useAuth();
  const { mockMode } = useMockMode();
  const [mode, setMode] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const requestRef = useRef(0);

  const load = useCallback(
    async (signal?: AbortSignal) => {
      const request = ++requestRef.current;
      if (mockMode || !isAdmin) {
        setLoading(false);
        setError(null);
        return;
      }
      setLoading(true);
      try {
        const response = await ApiService.getEvictionSettings(signal);
        if (request !== requestRef.current) return;
        setMode(response.evictedDataMode);
        setError(null);
      } catch (err: unknown) {
        if (isAbortError(err) || request !== requestRef.current) return;
        setError(getErrorMessage(err));
      } finally {
        if (request === requestRef.current) setLoading(false);
      }
    },
    [mockMode, isAdmin]
  );

  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);

  // Called from a Retry button too, whose click event must not reach the read as its signal.
  const reload = useCallback(() => {
    void load();
  }, [load]);

  useReconnectRefetch(isConnected, reload);

  useEffect(() => {
    const apply = (detail: EvictionSettingsChangedDetail): void => {
      requestRef.current += 1;
      setMode(detail.evictedDataMode);
      setLoading(false);
      setError(null);
    };
    const handleSavedHere = (event: Event): void => {
      apply((event as CustomEvent<EvictionSettingsChangedDetail>).detail);
    };
    window.addEventListener(EVICTION_SETTINGS_CHANGED_EVENT, handleSavedHere);
    on('EvictionSettingsChanged', apply);
    return () => {
      window.removeEventListener(EVICTION_SETTINGS_CHANGED_EVENT, handleSavedHere);
      off('EvictionSettingsChanged', apply);
    };
  }, [on, off]);

  return { mode, loading, error, reload, requestRef };
}
