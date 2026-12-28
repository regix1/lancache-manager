// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService, { type PersistentSessionConflictInfo } from '@services/api.service';
import { ApiError } from '@services/apiError';
import { getErrorMessage, isAbortError, isUnansweredError } from '@utils/error';
import { createUuid } from '@utils/uuid';
import { splitLoginKey } from '@components/features/prefill/persistentPrefillConstants';
import type { LoginKey } from '@components/features/prefill/persistentPrefillTypes';
import type { CredentialChallenge } from '@/types';
import { loginAttemptTimeoutMs } from './loginAttemptTimeout';
import { getAuthStage } from './authStage';
import type { SteamAuthActions, SteamLoginFlowState } from './useSteamAuthentication';
import {
  applyPersistentLoginChallenge,
  armPersistentLoginTimeout,
  beginPersistentLoginStart,
  beginPersistentLoginStep,
  clearPersistentLoginIntegrationReuse,
  consumePersistentLoginStartRequest,
  derivePersistentChallengeFlags,
  endPersistentLogin,
  endPersistentLoginClock,
  ensurePersistentLoginTimeout,
  extractPersistentSessionId,
  getPersistentLoginEpoch,
  getPersistentLoginState,
  getPersistentLoginSessionId,
  getPersistentLoginStartPromise,
  finishPersistentLoginStep,
  isPersistentLoginAuthenticatedResponse,
  isPersistentLoginCanceled,
  isPersistentLoginCredentialChallenge,
  isPersistentLoginSuspended,
  markPersistentLoginAuthenticated,
  persistentLoginMessages,
  resetPersistentLoginSessionReplaced,
  resetPersistentLoginState,
  setPersistentLoginCanceled,
  setPersistentLoginStartPromise,
  settlePersistentLoginRefusal,
  updatePersistentLoginState,
  usePersistentLoginStoreState,
  waitForPersistentLoginChange
} from '@components/features/management/schedules/scheduled-prefill/persistentLoginStore';

// RC3 fix: the provide-credential 409
// structurally when the pinned sessionId no longer matches the active session, or
// when the daemon reported it dropped the credential (RC4 manager leg). Detected
// via `.cause` - never by message-sniffing.
function isPersistentSessionConflictError(
  error: unknown
): error is Error & { cause: PersistentSessionConflictInfo } {
  if (!(error instanceof Error)) {
    return false;
  }
  const cause = (error as Error & { cause?: unknown }).cause;
  return (
    typeof cause === 'object' &&
    cause !== null &&
    ((cause as { error?: unknown }).error === 'session_replaced' ||
      (cause as { error?: unknown }).error === 'credential_rejected')
  );
}

// A login POST refused because something else already holds this session's login. The daemon throws
// ConflictException, which the global exception middleware renders as a 409 whose body is
// { error, stageKey, context, statusCode, traceId } - none of the structured conflict fields buildApiError looks for
// (apiError.ts), so `.cause` stays unset and isPersistentSessionConflictError above can never see
// it. Hence a second guard rather than widening that one: the two are different endings, and only
// that one resets the store as a replaced session. Only the login-in-progress key is busy; every
// other 409 (a running prefill, a session that must be started again, a held account) shows its own
// stage key's text. Matched on status and key, never on the message text (the rule is written at
// the top of apiError.ts).
function isPersistentLoginBusyError(error: unknown): error is ApiError {
  return (
    error instanceof ApiError &&
    error.status === 409 &&
    error.body?.stageKey === 'errors.prefill.loginInProgress'
  );
}

interface UsePersistentPrefillAuthOptions {
  /** The sign-in this hook works on; null starts, reads and sends nothing. */
  loginKey: LoginKey | null;
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

interface PersistentPrefillAuthState extends SteamLoginFlowState {
  error: string | null;
  authenticated: boolean;
  /** True once a challenge has been obtained for the current attempt (drives modal visibility). */
  hasChallenge: boolean;
  /** True if the user hid the auth modal without canceling; the flow stays alive/resumable. */
  dismissed: boolean;
  /** Xbox refused the saved Microsoft account before the device code this state holds. */
  accountRefused: boolean;
}

export interface PersistentPrefillAuthActions extends SteamAuthActions {
  start: () => Promise<CredentialChallenge | null>;
  submit: (credential: string) => Promise<boolean>;
  cancel: () => Promise<boolean>;
  /** Hides the auth modal without canceling the daemon login (default close behavior). */
  dismissModal: () => void;
  /** Reveals the auth modal for an already-pending login again, without starting a new one. */
  resumeModal: () => void;
}

interface PersistentPrefillAuthResult {
  state: PersistentPrefillAuthState;
  actions: PersistentPrefillAuthActions;
}

type PollResult =
  | { status: 'authenticated' }
  | { status: 'challenge'; challenge: CredentialChallenge }
  | { status: 'pending' };

export function usePersistentPrefillAuth({
  loginKey,
  onSuccess,
  onError
}: UsePersistentPrefillAuthOptions): PersistentPrefillAuthResult {
  const splitKey = useMemo(() => (loginKey === null ? null : splitLoginKey(loginKey)), [loginKey]);
  const isPageKey = splitKey !== null && splitKey.sessionId !== null;

  const { t } = useTranslation();
  const messages = useMemo(() => persistentLoginMessages(t, loginKey), [loginKey, t]);
  const stored = usePersistentLoginStoreState(loginKey);
  // Single derivation point for the challenge-type UI flags - see derivePersistentChallengeFlags's
  // doc comment. Recomputed each render from `stored.pendingChallenge`, which is cheap (a switch
  // over one string) and only actually changes reference when a new challenge is applied or the
  // store resets.
  const challengeFlags = derivePersistentChallengeFlags(
    stored.pendingChallenge,
    stored.codeBoxOpen
  );

  const [useManualCode, setUseManualCode] = useState(false);
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [twoFactorCode, setTwoFactorCode] = useState('');
  const [emailCode, setEmailCode] = useState('');
  const [authorizationCode, setAuthorizationCode] = useState('');
  const cancelingVersionRef = useRef<number | null>(null);
  const hadAttemptRef = useRef(false);
  const sawPromptRef = useRef(false);

  const clearCredentialFields = useCallback(() => {
    if (!isPageKey) setUsername('');
    setPassword('');
    setTwoFactorCode('');
    setEmailCode('');
    setAuthorizationCode('');
    setUseManualCode(false);
  }, [isPageKey]);

  // A new ask unlocks the dialog before the last send has its reply, so a box that holds something newer is kept.
  const clearSubmittedField = useCallback(
    (credentialType: CredentialChallenge['credentialType'], submitted: string) => {
      const unlessRetyped = (current: string): string => (current === submitted ? '' : current);
      if (credentialType === 'password') setPassword(unlessRetyped);
      else if (credentialType === '2fa') setTwoFactorCode(unlessRetyped);
      else if (credentialType === 'steamguard') setEmailCode(unlessRetyped);
      else if (credentialType === 'authorization-url') setAuthorizationCode(unlessRetyped);
    },
    []
  );

  useEffect(() => {
    const active =
      stored.loading || stored.pendingChallenge !== null || stored.loginDeadline !== null;
    if (active) hadAttemptRef.current = true;
    if (stored.pendingChallenge !== null || stored.loginAttempt !== null) {
      sawPromptRef.current = true;
    }
    if (
      stored.authenticated ||
      (!active &&
        hadAttemptRef.current &&
        (sawPromptRef.current || stored.endReason === 'timedOut'))
    ) {
      clearCredentialFields();
      hadAttemptRef.current = false;
      sawPromptRef.current = false;
      return;
    }
    if (!active && hadAttemptRef.current) {
      hadAttemptRef.current = false;
    }
  }, [
    clearCredentialFields,
    stored.authenticated,
    stored.endReason,
    stored.loading,
    stored.loginAttempt,
    stored.loginDeadline,
    stored.pendingChallenge
  ]);

  // The challenge-type flags (needsTwoFactor/waitingForMobileConfirmation/etc.) are now derived
  // read-only from `stored.pendingChallenge` (see derivePersistentChallengeFlags) instead of being
  // independently-settable store fields. SteamAuthModal only calls these two setters from its
  // "switch to manual code entry" button, after `switchToManualCode` below has already applied the
  // held code ask to the store, which derives the same flags. So they stay no-ops, kept to satisfy
  // the shared SteamAuthActions interface.
  const setNeedsTwoFactor = useCallback((_value: boolean) => undefined, []);
  const setWaitingForMobileConfirmation = useCallback((_value: boolean) => undefined, []);

  const applyChallenge = useCallback(
    (challenge: CredentialChallenge, sessionId?: string | null) => {
      if (loginKey === null) return false;
      return applyPersistentLoginChallenge(loginKey, challenge, messages, sessionId);
    },
    [loginKey, messages]
  );

  // Single choke point for the RC3 409 conflict: both
  // `pollForResult` (challenge GET) and `submitChallenge` (provide-credential) funnel their 409
  // here so the reset + translated message are applied exactly once, from exactly one place,
  // regardless of which REST call surfaced the conflict.
  const handleSessionConflict = useCallback(
    (err: Error & { cause: PersistentSessionConflictInfo }) => {
      if (loginKey === null) return;
      const message =
        err.cause.error === 'session_replaced'
          ? t('prefill.persistent.sessionReplaced')
          : t('prefill.persistent.credentialRejected');
      resetPersistentLoginSessionReplaced(loginKey, message);
    },
    [loginKey, t]
  );

  const finishAuthenticated = useCallback(() => {
    if (loginKey === null || isPersistentLoginSuspended()) return;
    markPersistentLoginAuthenticated(loginKey);
    onSuccess?.();
  }, [loginKey, onSuccess]);

  const fail = useCallback(
    (message: string, key?: string) => {
      if (loginKey === null) return;
      const step = getPersistentLoginState(loginKey).step;
      if (step) finishPersistentLoginStep(loginKey, step.actionId);
      clearPersistentLoginIntegrationReuse(loginKey);
      updatePersistentLoginState(loginKey, (current) => ({
        ...current,
        error: { text: message, key },
        confirmationErrorChallengeId: null,
        loading: false
      }));
      settlePersistentLoginRefusal(loginKey);
      onError?.(message);
    },
    [loginKey, onError]
  );

  const submitChallenge = useCallback(
    async (
      challenge: CredentialChallenge,
      credential: string,
      actionId?: number
    ): Promise<PollResult> => {
      if (loginKey === null) return { status: 'pending' };
      if (
        !ensurePersistentLoginTimeout(loginKey, messages) ||
        getPersistentLoginState(loginKey).pendingChallenge?.challengeId !== challenge.challengeId ||
        getPersistentLoginState(loginKey).pendingChallenge?.operationId !== challenge.operationId
      ) {
        return { status: 'pending' };
      }
      const stage = getAuthStage(challenge.credentialType);
      if (!stage) throw new Error(messages.noResult);
      const submitted =
        actionId === undefined
          ? beginPersistentLoginStep(loginKey, stage)
          : getPersistentLoginState(loginKey).step;
      if (
        !submitted ||
        submitted.stage !== stage ||
        submitted.actionId !== (actionId ?? submitted.actionId)
      ) {
        return { status: 'pending' };
      }
      const ownsStep = () =>
        getPersistentLoginState(loginKey).step?.actionId === submitted.actionId;
      // Captured before the first await and re-checked each time the wait below wakes. An ending that
      // lands while the wait is open (the modal's X/Cancel, Logout, the overall timeout) resets
      // the store, and that reset CLEARS the cancel flag - so the flag alone stops being a usable
      // "this attempt is over" signal by the time the response arrives. The epoch survives it, the
      // same way start() fences its own settlement.
      const attemptEpoch = getPersistentLoginEpoch(loginKey);
      // Asked for the same thing again: what was sent did not work, so its box is emptied.
      const clearWhenAskedAgain = (): void => {
        const next = getPersistentLoginState(loginKey).pendingChallenge;
        if (!next || next.challengeId === challenge.challengeId) return;
        if (
          next.credentialType === challenge.credentialType ||
          (challenge.credentialType === 'password' && next.credentialType === 'username')
        ) {
          clearSubmittedField(challenge.credentialType, credential);
        }
      };
      try {
        await ApiService.providePersistentCredential(
          loginKey,
          challenge,
          credential,
          getPersistentLoginSessionId(loginKey) ?? splitKey?.sessionId ?? ''
        );
      } catch (err) {
        if (!ownsStep()) {
          clearWhenAskedAgain();
          return { status: 'pending' };
        }
        clearSubmittedField(challenge.credentialType, credential);
        if (!isPersistentLoginSuspended() && getPersistentLoginEpoch(loginKey) === attemptEpoch) {
          if (isPersistentSessionConflictError(err)) handleSessionConflict(err);
          // Canceled on its run card: an ending like the dialog's own Cancel, not a failure. The
          // reset moves the epoch, so the callers write no error either.
          else if (isAbortError(err)) resetPersistentLoginState(loginKey);
        }
        // Rethrown either way so this submit still ends where it always did.
        throw err;
      }

      if (!ownsStep()) {
        clearWhenAskedAgain();
        return { status: 'pending' };
      }
      const loginId = getPersistentLoginState(loginKey).loginId;
      // The next challenge, the sign-in's success and its ending are pushed over SignalR into the store (and read once when
      // the connection comes back), so this waits for the store to move instead of asking the server again.
      for (;;) {
        const state = getPersistentLoginState(loginKey);
        if (state.authenticated && state.loginId === loginId) return { status: 'authenticated' };
        // The store no longer belongs to this attempt: write nothing, and report 'pending' so a caller never reads a
        // dead attempt as a success that closes whatever attempt is live now.
        if (isPersistentLoginSuspended() || getPersistentLoginEpoch(loginKey) !== attemptEpoch) {
          return { status: 'pending' };
        }
        if (isPersistentLoginCanceled(loginKey)) {
          finishPersistentLoginStep(loginKey, submitted.actionId);
          return { status: 'pending' };
        }
        if (
          state.pendingChallenge &&
          state.pendingChallenge.challengeId !== challenge.challengeId
        ) {
          clearWhenAskedAgain();
          return { status: 'challenge', challenge: state.pendingChallenge };
        }
        if (!ownsStep()) return { status: 'pending' };
        await waitForPersistentLoginChange(loginKey);
      }
    },
    [clearSubmittedField, handleSessionConflict, loginKey, messages, splitKey]
  );

  const submit = useCallback(
    async (credential: string): Promise<boolean> => {
      if (loginKey === null || !ensurePersistentLoginTimeout(loginKey, messages)) return false;
      const attemptEpoch = getPersistentLoginEpoch(loginKey);
      if (!stored.pendingChallenge) {
        fail(t('prefill.persistent.errors.noPendingChallenge'));
        return false;
      }

      try {
        const result = await submitChallenge(stored.pendingChallenge, credential);
        return result.status === 'authenticated';
      } catch (err) {
        if (
          getPersistentLoginEpoch(loginKey) !== attemptEpoch ||
          isPersistentLoginSuspended() ||
          getPersistentLoginState(loginKey).loginDeadline === null
        )
          return false;
        if (isPersistentSessionConflictError(err)) {
          // Not a real failure - see the session-conflict handling above; a generic fail() here
          // would stomp whatever the originating catch already did.
          return false;
        }
        const message = getErrorMessage(err);
        fail(message);
        return false;
      }
    },
    [fail, loginKey, messages, stored.pendingChallenge, submitChallenge, t]
  );

  const start = useCallback(async (): Promise<CredentialChallenge | null> => {
    if (loginKey === null || isPersistentLoginSuspended()) return null;
    const inFlight = getPersistentLoginStartPromise(loginKey);
    if (inFlight) {
      return inFlight;
    }
    const current = getPersistentLoginState(loginKey);
    if (current.pendingChallenge || current.loginDeadline !== null) {
      return ensurePersistentLoginTimeout(loginKey, messages) ? current.pendingChallenge : null;
    }

    const startPromise = (async (): Promise<CredentialChallenge | null> => {
      if (
        !armPersistentLoginTimeout(
          loginKey,
          Date.now() + loginAttemptTimeoutMs(splitKey!.service),
          messages
        )
      )
        return null;
      setPersistentLoginCanceled(loginKey, false);
      const submitted = beginPersistentLoginStep(loginKey, 'start');
      if (!submitted) return getPersistentLoginState(loginKey).pendingChallenge;
      const loginId = createUuid();
      updatePersistentLoginState(loginKey, (state) => ({
        ...state,
        authenticated: false,
        loginId
      }));
      const startRequest = consumePersistentLoginStartRequest(loginKey);
      const startSessionId =
        startRequest?.sessionId ??
        getPersistentLoginState(loginKey).sessionId ??
        splitKey!.sessionId;
      const cancelStale = async (response?: unknown): Promise<void> => {
        // Page cancels carry the loginId and are already sent by Cancel or the clock.
        if (isPageKey) return;
        const sessionId = startSessionId ?? extractPersistentSessionId(response);
        if (!sessionId) return;
        const loginAttempt = isPersistentLoginCredentialChallenge(response)
          ? (response.loginAttempt ?? null)
          : null;
        // Only the open-tab clock ending this wait names the expiry reason, the same one its own
        // ending sends. A reset or a person's Cancel sends none, so a person's Cancel is not
        // stored as a sign-in that ran out of time.
        const identity = { loginId, loginAttempt };
        await (
          getPersistentLoginState(loginKey).endReason === 'timedOut'
            ? ApiService.cancelPersistentLogin(
                loginKey,
                sessionId,
                identity,
                'common.notifications.warnings.signInExpired'
              )
            : ApiService.cancelPersistentLogin(loginKey, sessionId, identity)
        ).catch(() => undefined);
      };
      // Captured AFTER the synchronous writes above: every reset path (container stop/start, the
      // cleanup retire, an explicit cancel, the overall timeout) bumps the store's login epoch, so
      // comparing against this snapshot below tells this attempt that the store no longer belongs
      // to it by the time its REST call settles - the backend can hold this call open for tens of
      // seconds waiting for a daemon challenge, easily spanning a whole stop/start cycle.
      const startEpoch = getPersistentLoginEpoch(loginKey);
      beginPersistentLoginStart(loginKey);

      try {
        const challenge = await ApiService.startPersistentLogin(
          loginKey,
          startRequest?.sessionId,
          startRequest?.reuseIntegration,
          loginId
        );
        const settled = getPersistentLoginState(loginKey);
        const epochStale = getPersistentLoginEpoch(loginKey) !== startEpoch;
        if (settled.authenticated && settled.loginId === loginId) {
          return null;
        }
        if (isPersistentLoginSuspended()) {
          if (epochStale) await cancelStale(challenge);
          return null;
        }
        if (!epochStale && settled.step?.actionId !== submitted.actionId) {
          return settled.pendingChallenge;
        }
        if (epochStale || isPersistentLoginCanceled(loginKey)) {
          if (!epochStale) {
            // Same attempt, an explicit cancel racing this response (cancel() sets the flag before
            // its own reset runs): stop the spinner this attempt still owns. A stale epoch writes
            // NOTHING - the store already belongs to whatever came after the reset, and stomping it
            // with loading=false/fail() is exactly how a hung start from a stopped container used
            // to close or wedge the replacement attempt's auth modal.
            finishPersistentLoginStep(loginKey, submitted.actionId);
          }
          // Either way the daemon answered a login attempt that no longer has an owner - tear a
          // late challenge down so its daemon login is not left running orphaned.
          // cancelPersistentLogin is idempotent, session-pinned and names this challenge's attempt,
          // so this can never cancel a newer attempt's login.
          await cancelStale(challenge);
          return null;
        }
        if (isPersistentLoginAuthenticatedResponse(challenge)) {
          // Container already authenticated (daemon self-authed from its own volume).
          finishAuthenticated();
          return null;
        }
        if (isPersistentLoginCredentialChallenge(challenge)) {
          if (!applyChallenge(challenge, extractPersistentSessionId(challenge))) return null;
          return challenge;
        }
        // Empty/no-op response: previously stopped the spinner in silence, which is exactly how a
        // login could go invisible forever - nothing else ever re-fetches this attempt's result
        // (diagnostic §3.2, wedge W1). Surface it as a real error instead so the card's existing
        // error alert shows it.
        endPersistentLoginClock(loginKey);
        fail(messages.noResult);
        return null;
      } catch (err) {
        const settled = getPersistentLoginState(loginKey);
        const attemptStale = getPersistentLoginEpoch(loginKey) !== startEpoch;
        if (settled.authenticated && settled.loginId === loginId) {
          return null;
        }
        if (!attemptStale && settled.step?.actionId !== submitted.actionId) {
          return settled.pendingChallenge;
        }
        if (isPersistentLoginSuspended() || getPersistentLoginEpoch(loginKey) !== startEpoch) {
          if (getPersistentLoginEpoch(loginKey) !== startEpoch) await cancelStale();
          // The flow this call belonged to was already reset/superseded - its failure (typically
          // the backend's "Login timeout" 400 for a container that has since been stopped) is not
          // the current attempt's failure. Discard it instead of writing a stale error over live
          // state.
          return null;
        }
        if (getPersistentLoginState(loginKey).step?.actionId !== submitted.actionId) {
          await cancelStale();
          return null;
        }
        // Canceled on its run card before the first prompt: an ending like the dialog's own Cancel,
        // not a failure. The server's ending push names an attempt this window does not know yet.
        if (isAbortError(err)) {
          resetPersistentLoginState(loginKey);
          return null;
        }
        const refusalKey = err instanceof ApiError ? err.body?.stageKey : undefined;
        // A page's sign-in is its own session's, so the server's sentence says it.
        if (!isPageKey && isPersistentLoginBusyError(err)) {
          // A retryable ending, not a broken login: another attempt already holds this session's
          // login. The persistent session is shared per service rather than per user, so the other
          // attempt is either the automatic one made at startup or a different admin who is
          // mid-login and may be sitting on a device code for some time. The server sentence names
          // the internal session id, so show a translated one instead. Deliberately no automatic
          // retry - the server already waits before refusing, so a click that gets here has
          // genuinely lost the race and the wait could be a long one.
          endPersistentLoginClock(loginKey);
          fail(t('prefill.persistent.loginBusy'), refusalKey);
          return null;
        }
        const message = getErrorMessage(err);
        endPersistentLoginClock(loginKey);
        fail(message, refusalKey);
        return null;
      }
    })();

    setPersistentLoginStartPromise(loginKey, startPromise);
    try {
      return await startPromise;
    } finally {
      if (getPersistentLoginStartPromise(loginKey) === startPromise) {
        setPersistentLoginStartPromise(loginKey, null);
      }
    }
  }, [applyChallenge, fail, finishAuthenticated, isPageKey, loginKey, messages, splitKey, t]);

  // The username of a container's sign-in is cleared here, and a page's is kept, which is deliberate.
  // A page signs in the person using the app, so their account name is worth keeping across a retry. A
  // container has an account of its own, and the modal is mounted per service, so a name left behind
  // would pre-fill the wrong account the next time a different container asks for a login.
  const resetAuthForm = useCallback(() => {
    clearCredentialFields();
    if (loginKey === null || cancelingVersionRef.current === getPersistentLoginEpoch(loginKey)) {
      return;
    }
    resetPersistentLoginState(loginKey);
  }, [clearCredentialFields, loginKey]);

  const cancel = useCallback(async (): Promise<boolean> => {
    if (loginKey === null) {
      clearCredentialFields();
      return true;
    }
    setPersistentLoginCanceled(loginKey, true);
    clearCredentialFields();
    // One shared ending for every way a login stops (see endPersistentLogin): it reads the pinned
    // sessionId live rather than from the `stored` snapshot closed over here - a cancel fired from
    // the same synchronous flow that just started a login must still see the id written moments
    // ago - and it skips the round trip when nothing was ever pinned, which is only the brief
    // window before start()'s very first response lands (RC3). Skipping it there is safe rather
    // than a silent no-op: nothing server-side has been told about this attempt yet either, and
    // the store reset inside bumps the login epoch, so a still-hanging start() recognizes its own
    // settlement as stale and discards it.
    let refusal: unknown = null;
    const ending = endPersistentLogin(loginKey, undefined, undefined, (error) => {
      refusal = error;
    });
    const cancelVersion = getPersistentLoginEpoch(loginKey);
    cancelingVersionRef.current = cancelVersion;
    let ended = true;
    try {
      ended = await ending;
    } finally {
      if (cancelingVersionRef.current === cancelVersion) cancelingVersionRef.current = null;
    }
    // A newer attempt, stop, or logout moved the epoch before this cancel settled; leave it alone.
    if (getPersistentLoginEpoch(loginKey) !== cancelVersion) return true;
    // A refusal the server named carries its reason, a cancel without an answer may still land, and any other did not.
    if (!ended) {
      const unanswered = isUnansweredError(refusal);
      updatePersistentLoginState(loginKey, (current) => ({
        ...current,
        error: {
          text: unanswered
            ? t('common.errors.changeNoAnswer')
            : refusal instanceof ApiError && refusal.body?.stageKey
              ? getErrorMessage(refusal)
              : t(
                  isPageKey
                    ? 'prefill.errors.cancelLoginFailed'
                    : 'prefill.persistent.loginNotCanceled'
                ),
          ...(unanswered ? { unanswered: true } : {})
        },
        endReason: 'cancelFailed'
      }));
      return false;
    }
    updatePersistentLoginState(loginKey, (current) => ({
      ...current,
      error: null,
      refusedCodeError: null
    }));
    return true;
  }, [clearCredentialFields, isPageKey, loginKey, t]);

  const cancelPendingRequest = useCallback(() => {
    void cancel();
  }, [cancel]);

  const dismissModal = useCallback(() => {
    if (loginKey === null) return;
    updatePersistentLoginState(loginKey, (current) => ({ ...current, dismissed: true }));
  }, [loginKey]);

  const resumeModal = useCallback(() => {
    if (loginKey === null) return;
    updatePersistentLoginState(loginKey, (current) => ({ ...current, dismissed: false }));
  }, [loginKey]);

  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    if (loginKey === null || isPersistentLoginSuspended()) return false;
    if (
      getPersistentLoginState(loginKey).pendingChallenge &&
      !ensurePersistentLoginTimeout(loginKey, messages)
    )
      return false;
    let attemptEpoch = getPersistentLoginEpoch(loginKey);
    const flags = derivePersistentChallengeFlags(stored.pendingChallenge, stored.codeBoxOpen);

    if (flags.needsTwoFactor) {
      if (!twoFactorCode.trim()) {
        fail(t('prefill.auth.errors.twoFactorRequired'));
        return false;
      }
      // A code sent beside the phone approval that Steam refuses comes back as a new ask, which shows this.
      if (getPersistentLoginState(loginKey).codeBoxOpen)
        updatePersistentLoginState(loginKey, (current) => ({
          ...current,
          codeSentDuringPhoneWait: true
        }));
      return submit(twoFactorCode);
    }

    if (flags.needsEmailCode) {
      if (!emailCode.trim()) {
        fail(t('prefill.auth.errors.emailCodeRequired'));
        return false;
      }
      return submit(emailCode);
    }

    if (flags.needsAuthorizationCode) {
      if (!authorizationCode.trim()) {
        fail(t('prefill.auth.errors.authCodeRequired'));
        return false;
      }
      return submit(authorizationCode);
    }

    if (!username.trim() || !password.trim()) {
      fail(t('prefill.auth.errors.credentialsRequired'));
      return false;
    }

    try {
      let challenge = stored.pendingChallenge ?? (await start());
      if (!challenge) {
        return false;
      }
      attemptEpoch = getPersistentLoginEpoch(loginKey);

      const stage = getAuthStage(challenge.credentialType);
      const credentialsStep =
        stage === 'credentials' ? beginPersistentLoginStep(loginKey, stage) : null;
      if (stage === 'credentials' && !credentialsStep) return false;

      if (challenge.credentialType === 'username') {
        const usernameResult = await submitChallenge(
          challenge,
          username,
          credentialsStep?.actionId
        );
        if (usernameResult.status === 'authenticated') {
          return true;
        }
        if (usernameResult.status !== 'challenge') {
          return false;
        }
        challenge = usernameResult.challenge;
      }

      if (challenge.credentialType === 'password') {
        const passwordResult = await submitChallenge(
          challenge,
          password,
          credentialsStep?.actionId
        );
        if (passwordResult.status === 'authenticated') {
          return true;
        }
        if (passwordResult.status !== 'challenge') {
          return false;
        }
        challenge = passwordResult.challenge;
      }

      return getPersistentLoginState(loginKey).authenticated;
    } catch (err) {
      if (isPersistentSessionConflictError(err)) {
        // Not a real failure - see the session-conflict handling above; avoid a second, unrelated
        // fail() write here.
        return false;
      }
      if (
        getPersistentLoginEpoch(loginKey) !== attemptEpoch ||
        isPersistentLoginSuspended() ||
        getPersistentLoginState(loginKey).loginDeadline === null
      )
        return false;
      const message = getErrorMessage(err);
      fail(message);
      return false;
    }
  }, [
    authorizationCode,
    emailCode,
    fail,
    loginKey,
    messages,
    password,
    start,
    stored.codeBoxOpen,
    stored.pendingChallenge,
    submit,
    submitChallenge,
    t,
    twoFactorCode,
    username
  ]);

  // Opens the code box on the held ask; the daemon keeps waiting for the phone approval meanwhile.
  const heldCode = challengeFlags.waitingForMobileConfirmation ? stored.phoneWaitCode : null;
  const switchToManualCode = useCallback(() => {
    if (loginKey === null) return;
    const held = getPersistentLoginState(loginKey).phoneWaitCode;
    if (!held) return;
    updatePersistentLoginState(loginKey, (current) => ({
      ...current,
      phoneWaitCode: null,
      phoneDeadline: null,
      codeBoxOpen: true
    }));
    applyChallenge(held);
  }, [applyChallenge, loginKey]);

  const state: PersistentPrefillAuthState = {
    loading: stored.loading,
    ...challengeFlags,
    useManualCode: useManualCode || stored.codeBoxOpen,
    username,
    password,
    twoFactorCode,
    emailCode,
    authorizationCode,
    // The sign-in window shows a refused code here too; the store keeps it apart from its own `error`, so the
    // scheduled card's alert shows only a sign-in that failed.
    error: stored.error === null ? stored.refusedCodeError : stored.error.text,
    authenticated: stored.authenticated,
    hasChallenge: stored.pendingChallenge !== null,
    dismissed: stored.dismissed
  };

  const actions: PersistentPrefillAuthActions = {
    setUsername,
    setPassword,
    setTwoFactorCode,
    setEmailCode,
    setUseManualCode,
    setNeedsTwoFactor,
    setWaitingForMobileConfirmation,
    setAuthorizationCode,
    handleAuthenticate,
    resetAuthForm,
    cancelPendingRequest,
    start,
    submit,
    cancel,
    dismissModal,
    resumeModal,
    ...(heldCode ? { switchToManualCode } : {})
  };

  return { state, actions };
}
