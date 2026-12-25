import { useCallback, useRef, useState } from 'react';
import type { ApiError } from '@services/apiError';
import type { IntegrationAccess } from '../types';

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
