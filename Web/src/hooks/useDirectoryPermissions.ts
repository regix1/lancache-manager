// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, useEffect, useCallback, useRef } from 'react';
import ApiService from '@services/api.service';
import i18n from '@/i18n';
import { assertOk } from '@services/apiError';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import type { DirectoryPermissions } from '@contexts/DirectoryPermissionsContext.types';

/**
 * Hook to check directory permissions for logs and cache directories.
 * Calls ApiService.getDirectoryPermissions() on mount and provides a reload function.
 * Auto-refreshes when DirectoryPermissionsChanged SignalR event is received.
 *
 * Prefer DirectoryPermissionsProvider + useDirectoryPermissionsContext() under Storage
 * so the permissions API is only called once per page.
 */
export const useDirectoryPermissions = (): DirectoryPermissions => {
  const { on, off, isConnected } = useSignalR();
  const [logsReadOnly, setLogsReadOnly] = useState(false);
  const [cacheReadOnly, setCacheReadOnly] = useState(false);
  const [logsDiskFull, setLogsDiskFull] = useState(false);
  const [cacheDiskFull, setCacheDiskFull] = useState(false);
  const [logsExist, setLogsExist] = useState(true);
  const [cacheExist, setCacheExist] = useState(true);
  const [cacheWritable, setCacheWritable] = useState(false);
  const [logsWritable, setLogsWritable] = useState(false);
  const [cachePath, setCachePath] = useState('');
  const [logsPath, setLogsPath] = useState('');
  const [dockerSocketAvailable, setDockerSocketAvailable] = useState(false);
  const [checkingPermissions, setCheckingPermissions] = useState(true);
  const [timedOut, setTimedOut] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // The mount, a push, a reconnect and Recheck can overlap; only the newest check writes.
  const permissionsRequestRef = useRef(0);

  const loadDirectoryPermissions = useCallback(async () => {
    const request = ++permissionsRequestRef.current;
    const controller = new AbortController();
    // The server answers a stalled log mount after its own 10 s limit; waiting longer lets that answer through.
    const timeoutId = setTimeout(() => controller.abort(), 15000);
    try {
      setCheckingPermissions(true);
      // The last failure and its Recheck stay on screen until this check answers.
      const response = await fetch(
        '/api/system/permissions',
        ApiService.getFetchOptions({ cache: 'no-store', signal: controller.signal })
      );
      await assertOk(response);
      const data = await response.json();
      if (request !== permissionsRequestRef.current) return;
      setTimedOut(false);
      setError(null);
      setLogsReadOnly(data.logs.readOnly);
      setCacheReadOnly(data.cache.readOnly);
      setLogsDiskFull(data.logs.diskFull);
      setCacheDiskFull(data.cache.diskFull);
      setLogsExist(data.logs.exists);
      setCacheExist(data.cache.exists);
      setCacheWritable(data.cache.writable);
      setLogsWritable(data.logs.writable);
      setCachePath(data.cache.path);
      setLogsPath(data.logs.path);
      setDockerSocketAvailable(data.dockerSocket.available);
    } catch (err) {
      if (request !== permissionsRequestRef.current) return;
      if (err instanceof Error && err.name === 'AbortError') {
        setTimedOut(true);
        setError(i18n.t('initialization.permissionsCheck.timedOut'));
      } else {
        console.error('Failed to check directory permissions:', err);
        setTimedOut(false);
        setError(i18n.t('initialization.permissionsCheck.failedToCheck'));
      }
      // Fallback values on error
      setLogsReadOnly(false);
      setCacheReadOnly(false);
      setLogsDiskFull(false);
      setCacheDiskFull(false);
      setLogsExist(true);
      setCacheExist(true);
      setCacheWritable(false);
      setLogsWritable(false);
      setCachePath('');
      setLogsPath('');
      setDockerSocketAvailable(false);
    } finally {
      clearTimeout(timeoutId);
      if (request === permissionsRequestRef.current) {
        setCheckingPermissions(false);
      }
    }
  }, []);

  // Auto-refresh when backend detects permission changes
  const handlePermissionsChanged = useCallback(() => {
    loadDirectoryPermissions();
  }, [loadDirectoryPermissions]);

  useEffect(() => {
    loadDirectoryPermissions();

    on('DirectoryPermissionsChanged', handlePermissionsChanged);

    return () => {
      off('DirectoryPermissionsChanged', handlePermissionsChanged);
    };
  }, [loadDirectoryPermissions, on, off, handlePermissionsChanged]);

  // A DirectoryPermissionsChanged raised while the socket was down is never delivered, and these
  // values decide whether a write is offered at all, so a recovered connection reloads them.
  useReconnectRefetch(isConnected, () => {
    void loadDirectoryPermissions();
  });

  return {
    logsReadOnly,
    cacheReadOnly,
    logsDiskFull,
    cacheDiskFull,
    logsExist,
    cacheExist,
    cacheWritable,
    logsWritable,
    cachePath,
    logsPath,
    dockerSocketAvailable,
    checkingPermissions,
    timedOut,
    error,
    reload: loadDirectoryPermissions
  };
};
