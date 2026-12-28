// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useRef, useState } from 'react';
import { useErrorHandler } from './useErrorHandler';

/** A failed save in words: what was not saved, and the reason when there is one. */
interface SaveFailureText {
  title: string;
  reason: string | null;
}

/**
 * The last failed save of a pane that draws it above its own Save button. A save can answer after
 * the person picked another row; the pane and its box are gone then, so the failure goes to the
 * notifications, which outlive the pane.
 *
 * @param describe The title and the reason the pane's box shows for a failure.
 * @returns The failure to draw, and the setter that takes a `failedWith` update, or null to clear.
 */
export function useSaveFailure<T extends { attempt: number }>(
  describe: (failure: T) => SaveFailureText
): [T | null, (update: ((current: T | null) => T) | null) => void] {
  const { notifyError } = useErrorHandler();
  const [failure, setFailure] = useState<T | null>(null);
  const mountedRef = useRef(true);
  const describeRef = useRef(describe);

  useEffect(() => {
    describeRef.current = describe;
  }, [describe]);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  const showFailure = useCallback(
    (update: ((current: T | null) => T) | null): void => {
      if (mountedRef.current) {
        setFailure(update);
        return;
      }
      if (update === null) return;
      const { title, reason } = describeRef.current(update(null));
      if (reason === null) notifyError(title);
      else notifyError(title, reason);
    },
    [notifyError]
  );

  return [failure, showFailure];
}
