// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useRef, type ReactNode } from 'react';
import ApiService, {
  type ClientHostnamesResponse,
  type ClientHostnameSettings
} from '@services/api.service';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { getErrorMessage } from '@utils/error';
import { ClientHostnameContext } from './ClientHostnameContext.types';

// What the panel shows before the server has answered, and after an older server that does not
// send settings at all. Discovery on, guests not shown names: the same defaults the server holds.
const DEFAULT_SETTINGS: ClientHostnameSettings = {
  resolver: null,
  guestAccess: false,
  routerLookup: true,
  dockerLookup: true
};

interface ClientHostnameProviderProps {
  children: ReactNode;
}

export const ClientHostnameProvider: React.FC<ClientHostnameProviderProps> = ({ children }) => {
  const { authMode, isLoading: authLoading } = useAuth();
  const { mockMode } = useMockMode();
  const { on, off, isConnected } = useSignalR();
  const [hostnameLookup, setHostnameLookup] = useState<ClientHostnamesResponse>({
    enabled: false,
    hostnames: {},
    reason: 'none',
    settings: DEFAULT_SETTINGS
  });
  const [loading, setLoading] = useState(false);
  const [loaded, setLoaded] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // A hostname fetch waits on DNS, so it can take seconds and two of them can overlap and finish
  // out of order. Only the newest attempt may write, otherwise an older answer reinstates names the
  // toggle has just cleared and they stay on screen until something else refreshes.
  const attemptRef = useRef(0);
  // The Clients save holds the setEnabled and setSettings of the render it started in, so a save
  // still out when mock mode turns on would read the old flag; the read checks the current one.
  const mockModeRef = useRef(mockMode);
  mockModeRef.current = mockMode;
  // The handler outlives each render, and authMode changes while it is subscribed, so it reads the
  // mode from a ref rather than closing over the value it was created with.
  const authModeRef = useRef(authMode);
  useEffect(() => {
    authModeRef.current = authMode;
  }, [authMode]);

  // Fetch the whole address-to-name map in one request. Rows read it from memory, so no row ever
  // waits on a lookup and a missing entry simply leaves the raw address showing.
  const refreshHostnames = useCallback(async () => {
    // Reverse lookup names a real network's machines, so mock mode drops back to the raw generated
    // addresses instead of labeling them with someone's real hostnames.
    if (mockModeRef.current) {
      // A real read still out must not land on the generated addresses, and since it will no
      // longer clear the spinner itself, this branch does.
      attemptRef.current++;
      setHostnameLookup({
        enabled: false,
        hostnames: {},
        reason: 'none',
        settings: DEFAULT_SETTINGS
      });
      setLoading(false);
      setError(null);
      return;
    }
    const attempt = ++attemptRef.current;
    // A failure on screen stays until this read answers, so its Retry keeps the box.
    setLoading(true);
    try {
      const result = await ApiService.getClientHostnames();
      if (attempt !== attemptRef.current) return;
      setHostnameLookup(result);
      setLoaded(true);
      setError(null);
    } catch (err: unknown) {
      if (attempt !== attemptRef.current) return;
      // A guest may have lost the right to see the names, and this read was to say so.
      if (authModeRef.current === 'guest') {
        setHostnameLookup((previous) => ({
          ...previous,
          enabled: false,
          hostnames: {},
          reason: 'none'
        }));
      }
      setError(getErrorMessage(err));
      console.error('Failed to fetch client hostnames:', err);
    } finally {
      if (attempt === attemptRef.current) {
        setLoading(false);
      }
    }
  }, []);

  // Every signed-in viewer asks, guest included. The server decides what a guest is told: it
  // answers one as though the lookup were off until an admin allows guests to see client names,
  // so the map is simply empty rather than the request being an error the page has to explain.
  // Mock mode is listed so that turning it on or off runs the read again, which then checks it.
  useEffect(() => {
    if (authLoading) return;
    setLoaded(false);
    if (authMode === 'authenticated' || authMode === 'guest') {
      refreshHostnames();
    } else {
      // Retiring the attempt in flight means its own finally will not clear the spinner, and
      // nothing replaces it here, so this branch owns that.
      attemptRef.current++;
      setLoading(false);
      // A failure belongs to the session that read it, so the next sign-in starts without it.
      setError(null);
      setHostnameLookup((previous) => ({
        ...previous,
        enabled: false,
        hostnames: {},
        reason: 'none'
      }));
    }
  }, [authLoading, authMode, mockMode, refreshHostnames]);

  const setEnabled = useCallback(
    async (enabled: boolean): Promise<boolean> => {
      // Mock mode shows generated data, so nothing done on it reaches the real server, and the
      // caller is told nothing was written.
      if (mockModeRef.current) return false;
      const result = await ApiService.setClientHostnameLookup(enabled);
      if (!result.enabled) {
        // Labels built from this map fall back to raw addresses on the next render. The client
        // tables carry names the server wrote, so the ClientHostnamesChanged push refetches those.
        // Retiring any fetch still in flight keeps an older response from putting the names
        // straight back, and because that retired fetch will no longer clear the spinner itself,
        // this branch clears it.
        attemptRef.current++;
        setLoading(false);
        setHostnameLookup((previous) => ({
          ...previous,
          enabled: false,
          hostnames: {},
          reason: 'none'
        }));
        return true;
      }
      setHostnameLookup((previous) => ({ ...previous, enabled: true }));
      await refreshHostnames();
      return true;
    },
    [refreshHostnames]
  );

  // The server refuses anything outside the private ranges, so the rejection reaches the caller as
  // an error rather than being swallowed into a silently unchanged field.
  const setSettings = useCallback(
    async (settings: ClientHostnameSettings): Promise<boolean> => {
      // The mock page shows default settings, and a save sends every field, so writing it would
      // put those defaults over the real ones. The caller is told nothing was written.
      if (mockModeRef.current) return false;
      const result = await ApiService.setClientHostnameSettings(settings);
      setHostnameLookup((previous) => ({ ...previous, settings: result }));
      await refreshHostnames();
      return true;
    },
    [refreshHostnames]
  );

  const getHostnameForIp = useCallback(
    (clientIp: string): string | null => {
      return hostnameLookup.hostnames[clientIp] ?? null;
    },
    [hostnameLookup]
  );

  // A ClientHostnamesChanged raised while the socket was down is never delivered, so the labels stay
  // as they were until something else refreshes them. Same signed-in check as the handler below.
  useReconnectRefetch(isConnected, () => {
    if (authModeRef.current !== 'authenticated' && authModeRef.current !== 'guest') return;
    void refreshHostnames();
  });

  // An admin flipping the setting changes every viewer's labels, so refresh for any signed-in
  // viewer rather than only the one who made the change.
  useEffect(() => {
    const handleHostnamesChanged = () => {
      if (authModeRef.current !== 'authenticated' && authModeRef.current !== 'guest') return;
      refreshHostnames();
    };

    on('ClientHostnamesChanged', handleHostnamesChanged);

    return () => {
      off('ClientHostnamesChanged', handleHostnamesChanged);
    };
  }, [on, off, refreshHostnames]);

  return (
    <ClientHostnameContext.Provider
      value={{
        enabled: hostnameLookup.enabled,
        reason: hostnameLookup.reason,
        settings: hostnameLookup.settings ?? DEFAULT_SETTINGS,
        loading,
        loaded,
        error,
        getHostnameForIp,
        refreshHostnames,
        setEnabled,
        setSettings
      }}
    >
      {children}
    </ClientHostnameContext.Provider>
  );
};
