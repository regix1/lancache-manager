import {
  useCallback,
  useLayoutEffect,
  useRef,
  useState,
  type Dispatch,
  type SetStateAction
} from 'react';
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

/** The refusals of a start that say somebody else signs in; Epic has its own while it checks a code or maps the games. */
const SIGN_IN_RUNNING_KEYS = new Set([
  'errors.integration.loginInProgress',
  'errors.epic.authInProgress'
]);

/** How long such a refusal stays readable when no status answer after it names the other sign-in. */
const REFUSAL_SHOWN_MS = 5_000;

/**
 * Drops a shown refusal that names somebody else's sign-in once that sign-in is over; every other failure is left
 * alone. `stored` is the last status answer, null while none could be read, which says nothing. When an answer has
 * named the sign-in since the refusal, the first one that no longer does ends it. When none has, the sign-in ended
 * before it could be read, and the refusal stays for a moment so the click is not left without a reason.
 */
export function useRunningSignInRefusal(
  stored: IntegrationAccess | null,
  failure: { text: string; key?: string } | null,
  setFailure: Dispatch<SetStateAction<{ text: string; key?: string } | null>>
): void {
  const namedFailureRef = useRef<typeof failure>(null);
  const answered = stored !== null;
  const signInRunning = stored?.ownershipReason === 'login-in-progress';

  // Before the paint, so the refusal goes in the same frame that lets the person sign in again.
  useLayoutEffect(() => {
    if (!answered || !failure?.key || !SIGN_IN_RUNNING_KEYS.has(failure.key)) return;
    if (signInRunning) {
      namedFailureRef.current = failure;
      return;
    }
    // A newer failure can be stored and not drawn yet, so only this one is taken away.
    const drop = () => setFailure((shown) => (shown === failure ? null : shown));
    if (namedFailureRef.current === failure) {
      drop();
      return;
    }
    const timer = setTimeout(drop, REFUSAL_SHOWN_MS);
    return () => clearTimeout(timer);
  }, [answered, signInRunning, failure, setFailure]);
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
