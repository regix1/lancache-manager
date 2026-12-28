// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useRef } from 'react';

/**
 * Wraps a read of which only the newest call writes. The promise of `read` settles once no newer
 * call is out, with the answer of the newest one, so a clicked Retry stays busy until then.
 * `forget` lets the calls that wait end without the read still out, for a change of session.
 */
export function useNewestRead<Args extends unknown[], Answer>(
  send: (...args: Args) => Promise<Answer>
): { read: (...args: Args) => Promise<Answer>; forget: () => void } {
  const newestRef = useRef<Promise<Answer> | null>(null);

  const read = useCallback(
    async (...args: Args): Promise<Answer> => {
      let awaited: Promise<Answer> = send(...args);
      newestRef.current = awaited;
      let answer: Answer = await awaited;
      while (newestRef.current !== null && newestRef.current !== awaited) {
        awaited = newestRef.current;
        answer = await awaited;
      }
      return answer;
    },
    [send]
  );

  const forget = useCallback((): void => {
    newestRef.current = null;
  }, []);

  return { read, forget };
}
