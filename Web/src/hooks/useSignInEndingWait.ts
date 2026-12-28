// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useRef } from 'react';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from './useReconnectRefetch';

interface SignInEndingWait {
  attemptId: string;
  deadline: number;
}

/**
 * After a sign-in's ending stayed undecided, a status read that fails is tried again this often, at most
 * this many times, so a sign-in that saved shows once the server answers again.
 */
export const ENDING_STATUS_RETRY_MS = 5_000;
export const ENDING_STATUS_RETRIES = 6;

/**
 * Waits for the ending of a sign-in whose answer this page lost, without asking the server on a timer: `read` runs when
 * the server announces that attempt's ending, once right after it starts listening, when the hub connection comes back,
 * and once at the attempt's own deadline
 * with `final` set, where a read that still decides nothing ends the attempt. `finalOnPush` makes the read after the
 * server's announcement final, for a sign-in the server announces only once it has ended.
 */
export function useSignInEndingWait(
  wait: SignInEndingWait | null,
  read: (final: boolean) => void,
  finalOnPush = false
): void {
  const { on, off, isConnected } = useSignalR();
  const readRef = useRef(read);
  readRef.current = read;
  const waitRef = useRef(wait);
  waitRef.current = wait;

  const attemptId = wait?.attemptId;
  useEffect(() => {
    if (!attemptId) return;
    const handleEnded = ({ attemptId: ended }: { attemptId: string }) => {
      if (ended === attemptId) readRef.current(finalOnPush);
    };
    on('IntegrationLoginEnded', handleEnded);
    // An ending pushed before this subscription existed is read here, once.
    readRef.current(false);
    return () => off('IntegrationLoginEnded', handleEnded);
  }, [attemptId, on, off, finalOnPush]);

  const deadline = wait?.deadline;
  useEffect(() => {
    if (deadline === undefined) return;
    const expire = setTimeout(() => readRef.current(true), Math.max(0, deadline - Date.now()));
    return () => clearTimeout(expire);
  }, [deadline]);

  useReconnectRefetch(isConnected, () => {
    if (waitRef.current) readRef.current(false);
  });
}
