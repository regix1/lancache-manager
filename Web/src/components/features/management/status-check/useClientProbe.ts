// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useState } from 'react';
import { isAbortError } from '@utils/error';
import { CLIENT_PROBE_TIMEOUT_MS, CLIENT_PROBE_URL } from './constants';
import type { ClientProbeState } from './types';

/**
 * Best-effort browser-side heartbeat probe ("From this device" card).
 *
 * Constraints this encodes (see the mixed-content / no-cors research):
 * - On an https: page the browser blocks plain-http fetches outright (mixed
 *   content applies below Fetch's CORS layer), so no probe is attempted.
 * - A cors-mode fetch can read X-LanCache-Processed-By ONLY when the cache's
 *   nginx opts in; interception still requires the exact heartbeat contract:
 *   HTTP 204 plus a non-empty readable header.
 * - A no-cors fetch yields an opaque response: it proves something answered,
 *   never WHAT answered, so it can only ever be "inconclusive".
 * - A rejected fetch (or the probe timing out) means "unreachable".
 */
export function useClientProbe(): {
  state: ClientProbeState;
  retry: () => void;
  retrying: boolean;
} {
  const [state, setState] = useState<ClientProbeState>({ status: 'checking', servedBy: null });
  const [attempt, setAttempt] = useState(0);
  // A Retry keeps the last outcome drawn until the new probe ends, so the card shows the probe
  // running on its Retry button instead of swapping back to "checking".
  const [retrying, setRetrying] = useState(false);

  useEffect(() => {
    if (window.location.protocol === 'https:') {
      setState({ status: 'blocked', servedBy: null });
      return;
    }

    let canceled = false;
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), CLIENT_PROBE_TIMEOUT_MS);

    const probe = async (): Promise<void> => {
      try {
        const response = await fetch(CLIENT_PROBE_URL, {
          mode: 'cors',
          cache: 'no-store',
          signal: controller.signal
        });
        const servedBy = response.headers.get('X-LanCache-Processed-By')?.trim() ?? null;
        if (canceled) return;
        if (response.status === 204 && servedBy) {
          setState({ status: 'intercepted', servedBy });
        } else {
          setState({ status: 'inconclusive', servedBy: null });
        }
      } catch (corsError) {
        if (isAbortError(corsError)) {
          // Timed out (or unmounted - guarded below): nothing answered in time.
          if (!canceled) setState({ status: 'unreachable', servedBy: null });
          return;
        }
        // A cors-mode TypeError usually just means the server didn't send CORS
        // headers - retry opaquely to at least learn "reachable vs not".
        try {
          await fetch(CLIENT_PROBE_URL, {
            mode: 'no-cors',
            cache: 'no-store',
            signal: controller.signal
          });
          if (!canceled) setState({ status: 'inconclusive', servedBy: null });
        } catch (_fallbackError) {
          if (!canceled) setState({ status: 'unreachable', servedBy: null });
        }
      } finally {
        clearTimeout(timer);
        if (!canceled) setRetrying(false);
      }
    };

    void probe();

    return () => {
      canceled = true;
      controller.abort();
      clearTimeout(timer);
    };
  }, [attempt]);

  const retry = useCallback(() => {
    setRetrying(true);
    setAttempt((previous) => previous + 1);
  }, []);

  return { state, retry, retrying };
}
