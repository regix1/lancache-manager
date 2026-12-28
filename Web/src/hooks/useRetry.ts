// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useRef, useState } from 'react';

/**
 * The Retry of a failed read: `running` is true from the click until the promise `onRetry` returned
 * settles, and a click in between is ignored.
 */
export function useRetry(onRetry: () => void | Promise<unknown>): {
  running: boolean;
  retry: () => void;
} {
  const runningRef = useRef(false);
  const [running, setRunning] = useState(false);

  const retry = (): void => {
    if (runningRef.current) return;
    const read = onRetry();
    if (read instanceof Promise) {
      runningRef.current = true;
      setRunning(true);
      const done = (): void => {
        runningRef.current = false;
        setRunning(false);
      };
      read.then(done, done);
    }
  };

  return { running, retry };
}
