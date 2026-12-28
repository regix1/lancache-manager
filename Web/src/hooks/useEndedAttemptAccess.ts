// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import {
  useCallback,
  useLayoutEffect,
  useRef,
  useState,
  type Dispatch,
  type SetStateAction
} from 'react';
import type { ApiError } from '@services/apiError';
import type { IntegrationAccess, IntegrationReason } from '../types';

/** What the server allows the caller whose sign-in it just saved. */
const SAVED_SIGN_IN_ACCESS = {
  canManage: true,
  canSignIn: true,
  canLogout: true,
  canCancel: false,
  canRecover: false,
  ownershipReason: null,
  attemptId: null,
  loginExpiresAtUtc: null
};

/** The refusals the server sends before it looks at the sign-in, so an open one stays open. */
const ATTEMPT_KEPT_KEYS = new Set([
  'errors.rateLimit.tooManyRequests',
  'errors.antiforgery.tokenMismatch',
  'errors.epic.authInProgress'
]);

/**
 * The refusals that can come before the server looked at the sign-in, after it ended, or after it was saved: the general
 * failures, and Steam's answer to a code while any sign-in runs, which need not be the one the code belongs to.
 */
const ATTEMPT_UNKNOWN_KEYS = new Set([
  'errors.integration.loginInProgress',
  'errors.http.unexpected',
  'errors.http.fileSystem',
  'errors.http.timeout',
  'errors.http.accessDenied',
  'errors.http.invalidParameters'
]);

/**
 * What a refused sign-in request says about its attempt: the server keeps it, it has ended, or only the server's status
 * can tell. A refusal without a key names no reason, so it is of the last kind.
 */
export function attemptAfterRefusal(refusal: ApiError | null): 'kept' | 'ended' | 'unknown' {
  const key = refusal?.body?.stageKey;
  if (!key || ATTEMPT_UNKNOWN_KEYS.has(key)) return 'unknown';
  return ATTEMPT_KEPT_KEYS.has(key) ? 'kept' : 'ended';
}

/**
 * Whether a status answer shows the caller's own sign-in as saved. While a sign-in runs, the server gives a caller who
 * manages nothing the same answer for an account of somebody else, so that one counts only when `ownExpected`: this
 * page has already seen its own sign-in saved, or waits to learn how it ended.
 */
export function isOwnSignInSaved(
  status: IntegrationAccess & { isAuthenticated: boolean },
  ownExpected: boolean
): boolean {
  return (
    status.isAuthenticated &&
    (status.canManage === true || (ownExpected && status.ownershipReason === 'login-in-progress'))
  );
}

/** A sign-in failure as it is shown; `key` is the server's name for its reason, when it sent one. `unanswered` is set only when canceling a sign-in got no answer. */
export interface SignInFailure {
  text: string;
  key?: string;
  unanswered?: true;
}

/**
 * The refusals of a start that are true only while something else uses the login, and what the status and the saved
 * login's availability call that. Epic has its own refusal while it checks a code or maps the games.
 */
export const LOGIN_IN_USE_REASONS: ReadonlyMap<string, IntegrationReason> = new Map([
  ['errors.integration.loginInProgress', 'login-in-progress'],
  ['errors.epic.authInProgress', 'login-in-progress'],
  ['errors.integration.releaseInProgress', 'release-in-progress']
]);

/** How long such a refusal stays readable when no answer after it says that it is still true. */
const REFUSAL_SHOWN_MS = 5_000;

/** The shown refusals an answer has confirmed. */
const confirmedRefusals = new WeakSet<SignInFailure>();

/**
 * Ends a refusal that is true only for a while, by what the last answer says of it. Once an answer has confirmed it, the
 * first one that no longer does calls `drop`. When none has, its reason ended before it could be read, and it stays for
 * a moment so the click is not left without a reason; the returned function stops that wait.
 */
export function endPassingRefusal(
  refusal: SignInFailure,
  stillTrue: boolean,
  drop: () => void
): (() => void) | undefined {
  if (stillTrue) {
    confirmedRefusals.add(refusal);
    return;
  }
  if (confirmedRefusals.has(refusal)) {
    drop();
    return;
  }
  const timer = setTimeout(drop, REFUSAL_SHOWN_MS);
  return () => clearTimeout(timer);
}

/**
 * Drops a shown refusal that names somebody else's sign-in, or the login's sign-out, once that is over; every other
 * failure is left alone. `stored` is the last status answer, null while none could be read, which says nothing. Returns
 * whether the shown failure is such a refusal.
 */
export function useRunningSignInRefusal(
  stored: IntegrationAccess | null,
  failure: SignInFailure | null,
  setFailure: Dispatch<SetStateAction<SignInFailure | null>>
): boolean {
  const answered = stored !== null;
  const reason = failure?.key === undefined ? undefined : LOGIN_IN_USE_REASONS.get(failure.key);
  const stillTrue = stored?.ownershipReason === reason;

  // Before the paint, so the refusal goes in the same frame that lets the person sign in again.
  useLayoutEffect(() => {
    if (!answered || failure === null || reason === undefined) return;
    // A newer failure can be stored and not drawn yet, so only this one is taken away.
    return endPassingRefusal(failure, stillTrue, () =>
      setFailure((shown) => (shown === failure ? null : shown))
    );
  }, [answered, reason, stillTrue, failure, setFailure]);

  return reason !== undefined;
}

/**
 * The access a sign-in form goes by. The `stored` status goes on naming an attempt this page knows has ended until the
 * next status read lands. Until then `access` is the one the last attempt started with, or, once a sign-in was saved,
 * what its owner may do. `endedAccess` is that same answer while it stands in for `stored`, and null the rest of the
 * time. Every ended attempt is remembered, because a second one can end before the status read of the first lands.
 * An attempt whose ending could not be read is not reported here: the server may still run it.
 */
export function useEndedAttemptAccess<T extends IntegrationAccess>(stored: T | null) {
  const [ended, setEnded] = useState<{ attemptIds: string[]; access: T | null }>({
    attemptIds: [],
    access: null
  });
  const endedAccess =
    stored?.attemptId && ended.attemptIds.includes(stored.attemptId) ? ended.access : null;
  const access = endedAccess ?? stored;
  const accessRef = useRef(access);
  accessRef.current = access;
  const startAccessRef = useRef<T | null>(null);

  const attemptStarted = useCallback(() => {
    startAccessRef.current = accessRef.current;
  }, []);
  const endWith = useCallback(
    (attemptId: string, next: T | null) =>
      setEnded(({ attemptIds }) => ({ attemptIds: [...attemptIds, attemptId], access: next })),
    []
  );
  const attemptEnded = useCallback(
    (attemptId: string) => endWith(attemptId, startAccessRef.current),
    [endWith]
  );
  const attemptSaved = useCallback(
    (attemptId: string) =>
      endWith(attemptId, accessRef.current && { ...accessRef.current, ...SAVED_SIGN_IN_ACCESS }),
    [endWith]
  );
  return { access, endedAccess, attemptStarted, attemptEnded, attemptSaved };
}
