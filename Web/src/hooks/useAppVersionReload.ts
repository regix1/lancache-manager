// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import ApiService from '@services/api.service';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';

/**
 * Whether the server came back on a version other than the bundle's own version (or, in dev builds
 * with no baked version, the version this page first read from `/api/version`), so the page runs
 * code the server has moved past.
 */
export function useAppVersionReload(isConnected: boolean): boolean {
  const firstVersionRef = useRef<string | null>(
    typeof __APP_VERSION__ !== 'undefined' && __APP_VERSION__ ? __APP_VERSION__ : null
  );
  const [newVersionRunning, setNewVersionRunning] = useState(false);

  const readVersion = useCallback(() => {
    ApiService.getVersion()
      .then((version: string) => {
        if (!version) return;
        if (firstVersionRef.current === null) firstVersionRef.current = version;
        else if (version !== firstVersionRef.current) setNewVersionRunning(true);
      })
      .catch((error: unknown) => {
        console.error('Failed to read the server version:', error);
      });
  }, []);

  useEffect(readVersion, [readVersion]);
  useReconnectRefetch(isConnected, readVersion);

  return newVersionRunning;
}
