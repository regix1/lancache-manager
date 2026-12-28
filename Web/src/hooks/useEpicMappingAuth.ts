// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, useCallback, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { getChangeErrorMessage, getErrorMessage } from '@utils/error';
import { useAuth } from '@contexts/useAuth';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { createUuid } from '@utils/uuid';
import { ApiError } from '@services/apiError';
import { signInRefusalKey } from '@components/modals/auth/accessReason';
import type { EpicMappingAuthStatus } from '../types';
import { useReconnectRefetch } from './useReconnectRefetch';
import {
  attemptAfterRefusal,
  isOwnSignInSaved,
  useEndedAttemptAccess,
  useRunningSignInRefusal,
  type SignInFailure
} from './useEndedAttemptAccess';
import {
  ENDING_STATUS_RETRIES,
  ENDING_STATUS_RETRY_MS,
  useSignInEndingWait
} from './useSignInEndingWait';
import { useTimeoutCallback } from './useTimeoutCallback';
import { useNewestRead } from './useNewestRead';
import { useEpicMappingRun, type EpicMappingRun } from './useEpicMappingRun';

interface UseEpicMappingAuthOptions {
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

export interface EpicAuthState {
  attemptId?: string | null;
  canAuthenticate?: boolean;
  accessUnavailable?: boolean;
  ownershipReason?: string | null;
  recovering?: boolean;
  loading: boolean;
  /** True while the dialog waits for a lost answer's ending: nothing is being sent, and the attempt can still be canceled. */
  awaitingEnding?: boolean;
  needsAuthorizationCode: boolean;
  authorizationUrl: string;
  authorizationCode: string;
  /** Why the last attempt failed, or `null` while nothing has failed. */
  error: string | null;
  /** The i18n key `error` was translated from, when the hook or the server's refusal named one. */
  errorKey?: string;
  /** True while `error` says that another sign-in or a sign-out uses the login. */
  loginInUse?: boolean;
  /** True from the moment the server accepted the code: the account is saved and the games are mapped in the background. */
  codeAccepted?: boolean;
  /** How the mapping after the accepted code is going, or ended. */
  mapping?: EpicMappingRun;
}

export interface EpicAuthActions {
  setAuthorizationCode: (code: string) => void;
  handleAuthenticate: () => Promise<boolean>;
  resetAuthForm: () => void;
  cancelPendingRequest: () => void;
  cancelLogin?: () => void;
  /** Starts a new sign-in after the mapping failed or was canceled. */
  retryLogin?: () => void;
}

export function useEpicMappingAuth(options: UseEpicMappingAuthOptions = {}) {
  const { onSuccess, onError } = options;

  const { t } = useTranslation();
  const { authenticationEnabled, authMode, accountId, sessionId, isLoading } = useAuth();
  const identity = JSON.stringify([authenticationEnabled, authMode, accountId, sessionId]);
  const identityRef = useRef(identity);
  identityRef.current = identity;
  const requestRef = useRef(0);
  const statusRequestRef = useRef(0);
  const refreshStatusRef = useRef<() => Promise<unknown>>(async () => undefined);
  const attemptRef = useRef<string | null>(null);
  const busyRef = useRef(false);
  const wasSignedInRef = useRef(false);
  const uncertainEndingRef = useRef(false);
  // Failed status reads tried again since the last undecided ending.
  const statusRetriesRef = useRef(0);
  const scheduleStatusRetry = useTimeoutCallback(ENDING_STATUS_RETRY_MS);
  const [attemptId, setAttemptId] = useState<string | null>(null);
  const [loginDeadline, setLoginDeadline] = useState<number | null>(null);
  // The attempt whose code check lost its answer and whose ending this dialog is waiting to be told about.
  const [endingWait, setEndingWait] = useState<{ attemptId: string; deadline: number } | null>(
    null
  );
  const [status, setStatus] = useState<EpicMappingAuthStatus | null>(null);
  const [statusIdentity, setStatusIdentity] = useState<string | null>(null);
  const [statusLoading, setStatusLoading] = useState(true);
  const [statusError, setStatusError] = useState<string | null>(null);
  const hasAccess =
    !isLoading &&
    (authenticationEnabled === false ||
      (authMode === 'authenticated' && Boolean(accountId && sessionId)));
  const formIdentityRef = useRef(identity);
  const formCurrent = formIdentityRef.current === identity && hasAccess;
  // A saved sign-in is not reported as ended: the server maps its games next and calls that a sign-in in progress too.
  const {
    access: authStatus,
    attemptStarted,
    attemptEnded
  } = useEndedAttemptAccess(statusIdentity === identity && hasAccess ? status : null);
  const accessUnavailable = !formCurrent || authStatus === null || statusError !== null;
  const canAuthenticate =
    formCurrent &&
    (authStatus?.canSignIn === true ||
      authStatus?.canRecover === true ||
      (authStatus?.canCancel === true && authStatus.attemptId === attemptId));
  const runStatusRefresh = useCallback(async () => {
    if (!hasAccess || identityRef.current !== identity) return;
    const request = ++statusRequestRef.current;
    try {
      const next = await ApiService.getEpicMappingAuthStatus();
      if (identityRef.current !== identity || statusRequestRef.current !== request) return;
      setStatus(next);
      setStatusIdentity(identity);
      setStatusError(null);
      if (isOwnSignInSaved(next, wasSignedInRef.current || uncertainEndingRef.current)) {
        if (!wasSignedInRef.current || uncertainEndingRef.current) {
          setError(null);
          uncertainEndingRef.current = false;
        }
        wasSignedInRef.current = true;
      } else {
        wasSignedInRef.current = false;
      }
    } catch (error: unknown) {
      if (identityRef.current !== identity || statusRequestRef.current !== request) return;
      setStatus(null);
      setStatusError(getErrorMessage(error));
      console.warn('Epic integration status unavailable:', getErrorMessage(error));
      // An undecided ending keeps its failure on screen until a read answers, so a failed read is tried again.
      if (uncertainEndingRef.current && statusRetriesRef.current < ENDING_STATUS_RETRIES) {
        statusRetriesRef.current += 1;
        scheduleStatusRetry(() => {
          if (!uncertainEndingRef.current) return;
          void refreshStatusRef.current();
        });
      }
    } finally {
      if (identityRef.current === identity && statusRequestRef.current === request)
        setStatusLoading(false);
    }
  }, [identity, hasAccess, scheduleStatusRetry]);

  const { read: refreshStatus, forget: forgetStatusRead } = useNewestRead(runStatusRefresh);
  refreshStatusRef.current = refreshStatus;
  const [loading, setLoading] = useState(false);
  const [codeAccepted, setCodeAccepted] = useState(false);
  // From the moment a code is sent, so the mapping's first event, which arrives before the answer, is not missed.
  const [mappingArmed, setMappingArmed] = useState(false);
  const [retryRequested, setRetryRequested] = useState(false);
  const { run: mapping, clear: clearMapping } = useEpicMappingRun(mappingArmed, codeAccepted);
  const [needsAuthorizationCode, setNeedsAuthorizationCode] = useState(false);
  const [authorizationUrl, setAuthorizationUrl] = useState('');
  const [authorizationCode, setAuthorizationCode] = useState('');
  const [error, setError] = useState<SignInFailure | null>(null);
  const loginInUse = useRunningSignInRefusal(status, error, setError);
  const [abortController, setAbortController] = useState<AbortController | null>(null);

  const resetAuthForm = useCallback(() => {
    requestRef.current += 1;
    busyRef.current = false;
    uncertainEndingRef.current = false;
    attemptRef.current = null;
    setAttemptId(null);
    if (abortController) {
      abortController.abort();
    }
    setLoading(false);
    // The last failure is left for the next answer to replace: a retry starts here, and its click
    // must not take the failure off the screen. The paths that end the form clear it themselves.
    setNeedsAuthorizationCode(false);
    setAuthorizationUrl('');
    setAuthorizationCode('');
    setAbortController(null);
    setEndingWait(null);
    setCodeAccepted(false);
    setMappingArmed(false);
    clearMapping();
    setRetryRequested(false);
  }, [abortController, clearMapping]);

  const cancelPendingRequest = useCallback(() => {
    resetAuthForm();
    setError(null);
  }, [resetAuthForm]);

  const cancelAttempt = useCallback(
    (canceled: string) => {
      void ApiService.cancelEpicMappingLogin(canceled)
        .then(() => attemptEnded(canceled))
        .catch((error: unknown) => {
          console.warn('Epic sign-in cancellation was not acknowledged:', getErrorMessage(error));
        })
        .finally(() => {
          void refreshStatus();
        });
    },
    [refreshStatus, attemptEnded]
  );

  const cancelLogin = useCallback(() => {
    if (identityRef.current !== identity || !formCurrent || !attemptId) return;
    cancelAttempt(attemptId);
  }, [cancelAttempt, formCurrent, identity, attemptId]);

  useEffect(() => {
    formIdentityRef.current = identity;
    wasSignedInRef.current = false;
    uncertainEndingRef.current = false;
    resetAuthForm();
    forgetStatusRead();
    setError(null);
    setStatus(null);
    setStatusIdentity(null);
    setStatusLoading(hasAccess);
    setStatusError(null);
    void refreshStatus();
    return () => {
      requestRef.current += 1;
      statusRequestRef.current += 1;
    };
    // Authority refreshes do not reset a live same-caller form.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [identity, refreshStatus]);

  // Resolves true once the start answered for this attempt; a failure reaches onError.
  const startLogin = useCallback(async (): Promise<boolean> => {
    if (identityRef.current !== identity || !formCurrent || busyRef.current || attemptRef.current)
      return false;
    if (authStatus?.canSignIn !== true && authStatus?.canRecover !== true) {
      const key = signInRefusalKey(accessUnavailable, authStatus?.ownershipReason);
      setError({ text: t(key), key });
      return false;
    }
    resetAuthForm();
    const submittedAttempt = createUuid();
    attemptRef.current = submittedAttempt;
    setAttemptId(submittedAttempt);
    attemptStarted();
    busyRef.current = true;
    const request = ++requestRef.current;
    const current = () => identityRef.current === identity && requestRef.current === request;
    setLoading(true);
    const controller = new AbortController();
    setAbortController(controller);

    try {
      // Backend returns the Epic authorization URL directly (no Docker needed)
      const response = await ApiService.startEpicMappingLogin(controller.signal, {
        attemptId: submittedAttempt,
        recover: authStatus.canRecover === true
      });
      if (!current()) return false;
      attemptRef.current = response.attemptId;
      setAttemptId(response.attemptId);
      setLoginDeadline(Date.parse(response.expiresAtUtc));
      setAuthorizationUrl(response.authorizationUrl);
      setNeedsAuthorizationCode(true);
      setError(null);
      setLoading(false);
      return true;
    } catch (error) {
      if (!current()) return false;
      attemptRef.current = null;
      setAttemptId(null);
      if (error instanceof Error && error.name === 'AbortError') {
        setLoading(false);
        return false;
      }
      // The server may hold an attempt whose answer was lost, and a held attempt keeps every new sign-in off.
      // A refusal the server sends before it looks at the sign-in never opened this one.
      if (error instanceof ApiError && attemptAfterRefusal(error) !== 'unknown')
        attemptEnded(submittedAttempt);
      else cancelAttempt(submittedAttempt);
      const message = getChangeErrorMessage(error);
      setError({
        text: message,
        key: error instanceof ApiError ? error.body?.stageKey : undefined
      });
      onError?.(message);
      setLoading(false);
      return false;
    } finally {
      if (current()) {
        busyRef.current = false;
        setAbortController(null);
        void refreshStatus();
      }
    }
  }, [
    resetAuthForm,
    onError,
    t,
    authStatus,
    identity,
    refreshStatus,
    cancelAttempt,
    attemptStarted,
    attemptEnded,
    formCurrent,
    accessUnavailable
  ]);

  // Reads once how the sign-in with this attempt id ended and acts on it: true when it saved, false when it ended
  // another way (or the form moved on to another attempt), null while the server still runs it with nothing to show.
  // `unknownAttempt` is the failure shown when the server no longer knows the attempt.
  const readLoginEnding = useCallback(
    async (
      askedAttempt: string,
      final: boolean,
      unknownAttempt = t('errors.integration.attemptExpired')
    ): Promise<boolean | null> => {
      const next = await ApiService.getEpicMappingAuthStatus(askedAttempt).catch(() => null);
      if (identityRef.current !== identity || attemptRef.current !== askedAttempt) return false;
      const endWithError = (message: string): false => {
        attemptRef.current = null;
        uncertainEndingRef.current = false;
        setAttemptId(null);
        setNeedsAuthorizationCode(false);
        setAuthorizationCode('');
        setAuthorizationUrl('');
        setError({ text: message });
        onError?.(message);
        return false;
      };
      // A sign-in known to have ended without an account takes its mapping progress along. One whose ending could not
      // be read may have been saved, so its mapping stays followed.
      const endWithoutAccount = (message: string): false => {
        attemptEnded(askedAttempt);
        setMappingArmed(false);
        clearMapping();
        return endWithError(message);
      };
      if (next === null) {
        if (!final) return null;
        const result = endWithError(t('errors.integration.attemptExpired'));
        uncertainEndingRef.current = true;
        statusRetriesRef.current = 0;
        return result;
      }
      const ending = next.loginEnding?.attemptId === askedAttempt ? next.loginEnding : null;
      if (ending?.status === 'completed') {
        if (isOwnSignInSaved(next, true)) {
          attemptRef.current = null;
          setAttemptId(null);
          setCodeAccepted(true);
          setError(null);
          onSuccess?.();
          return true;
        }
        // Saved, then signed out (a logout from another tab) before this read.
        return endWithoutAccount(t('modals.epicAuth.errors.loginFailed'));
      }
      if (ending) return endWithoutAccount(t(ending.stageKey, ending.context ?? {}));
      // With no ending and another attempt (or none) running, the server no longer knows this one.
      if (next.attemptId !== askedAttempt) return endWithoutAccount(unknownAttempt);
      // Still this caller's pending sign-in. A final read (at the attempt's deadline, or after the server announced its
      // end) decides anyway: a browser clock that runs ahead or a host clock that stepped back must not leave the dialog
      // waiting with nothing left to come. A sign-in that still saves shows on the next status read.
      if (final) {
        const result = endWithError(t('errors.integration.attemptExpired'));
        uncertainEndingRef.current = true;
        statusRetriesRef.current = 0;
        return result;
      }
      return null;
    },
    [identity, onSuccess, onError, t, clearMapping, attemptEnded]
  );

  // Epic announces an attempt only once it has ended, so the read after that announcement decides even when it fails.
  useSignInEndingWait(
    endingWait,
    (final) => {
      if (!endingWait) return;
      const waited = endingWait.attemptId;
      void readLoginEnding(waited, final).then((decided) => {
        if (decided === null) return;
        // A slow read for an attempt the form already left must not end the wait of a newer one.
        setEndingWait((wait) => (wait?.attemptId === waited ? null : wait));
        // Refresh status so controls reflect the ending. An undecided ending keeps its failure
        // visible until this read finds the account signed in and clears it.
        void refreshStatus();
      });
    },
    true
  );

  // A status read that failed while the connection was down is read again when it comes back.
  const { on, off, isConnected } = useSignalR();
  useReconnectRefetch(isConnected, refreshStatus);

  // Any sign-in's end can free Epic for this caller, an attempt this dialog gave up on included: a cancel that never
  // reached the server leaves that attempt running until its window ends, and the server announces that end.
  useEffect(() => {
    const handleEnded = () => {
      void refreshStatus();
    };
    on('IntegrationLoginEnded', handleEnded);
    on('EpicAuthStatusChanged', handleEnded);
    return () => {
      off('IntegrationLoginEnded', handleEnded);
      off('EpicAuthStatusChanged', handleEnded);
    };
  }, [on, off, refreshStatus]);

  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    if (
      identityRef.current !== identity ||
      !canAuthenticate ||
      busyRef.current ||
      endingWait !== null
    )
      return false;
    // The prompt's Continue button and the code box's Submit button share this handler, so the step
    // the modal is on decides what it means. Until the authorization URL comes back there is no
    // code to send, and asking Epic for that URL is the only thing left to do - which is also the
    // retry after a first request that failed. Returning false keeps the modal open for the code.
    if (!needsAuthorizationCode) {
      await startLogin();
      return false;
    }

    if (!authorizationCode.trim() || !attemptRef.current) return false;
    const submittedAttempt = attemptRef.current;
    const request = ++requestRef.current;
    const current = () => identityRef.current === identity && requestRef.current === request;
    busyRef.current = true;

    // The last attempt's failure stays on screen until this code is answered.
    setLoading(true);
    setMappingArmed(true);
    const controller = new AbortController();
    setAbortController(controller);
    try {
      // Send the authorization code directly to the backend
      // Backend exchanges it for tokens and saves the sign-in; the games are mapped in the background
      await ApiService.completeEpicMappingAuth(
        authorizationCode.trim(),
        controller.signal,
        submittedAttempt
      );
      if (!current()) return false;
      attemptRef.current = null;
      setAttemptId(null);
      setCodeAccepted(true);
      setError(null);
      onSuccess?.();
      return true;
    } catch (error) {
      if (!current()) return false;
      if (!(error instanceof ApiError && error.body?.stageKey)) {
        // No answer from the server, only a lost connection, a page from a proxy, or the card's X in another tab
        // stopping the request (closing the dialog moves the request on before it aborts, so a current request that
        // aborted was ended by the server). The server may have saved the account, so read how this attempt ended once;
        // when that decides nothing, wait for the server's ending push, a reconnect, or the code window's deadline.
        const decided = await readLoginEnding(submittedAttempt, false);
        if (decided === null && current() && loginDeadline !== null)
          setEndingWait({ attemptId: submittedAttempt, deadline: loginDeadline });
        return decided === true;
      }
      const message = getErrorMessage(error);
      const attempt = attemptAfterRefusal(error);
      if (attempt === 'unknown') {
        const decided = await readLoginEnding(submittedAttempt, false, message);
        if (decided !== null || !current()) return decided === true;
      }
      // A sign-in still open on the server stays at its code step, so the person can send the code again or cancel.
      if (attempt === 'ended') {
        attemptRef.current = null;
        setAttemptId(null);
        attemptEnded(submittedAttempt);
        setNeedsAuthorizationCode(false);
        setAuthorizationCode('');
        setAuthorizationUrl('');
      }
      setMappingArmed(false);
      clearMapping();
      setError({ text: message, key: error.body.stageKey });
      onError?.(message);
      return false;
    } finally {
      if (current()) {
        busyRef.current = false;
        setLoading(false);
        setAbortController(null);
        void refreshStatus();
      }
    }
  }, [
    authorizationCode,
    needsAuthorizationCode,
    startLogin,
    onSuccess,
    onError,
    identity,
    refreshStatus,
    canAuthenticate,
    readLoginEnding,
    loginDeadline,
    endingWait,
    clearMapping,
    attemptEnded
  ]);

  // A retry waits for the status read that shows the sign-in free again, then starts the new sign-in.
  const retryLogin = useCallback(() => {
    resetAuthForm();
    setRetryRequested(true);
    void refreshStatus();
  }, [resetAuthForm, refreshStatus]);

  useEffect(() => {
    if (!retryRequested) return;
    if (authStatus?.canSignIn === true || authStatus?.canRecover === true) {
      setRetryRequested(false);
      void startLogin();
    }
  }, [retryRequested, authStatus, startLogin]);

  const state: EpicAuthState = {
    attemptId: formCurrent ? attemptId : null,
    canAuthenticate,
    accessUnavailable,
    ownershipReason: authStatus?.ownershipReason,
    // The open code step is the recovery. Until it opens the note stays, so the start's button does not move at the click.
    recovering: !needsAuthorizationCode && authStatus?.canRecover === true,
    loading: formCurrent && (loading || endingWait !== null),
    awaitingEnding: formCurrent && endingWait !== null,
    needsAuthorizationCode: formCurrent && needsAuthorizationCode,
    authorizationUrl: formCurrent ? authorizationUrl : '',
    authorizationCode: formCurrent ? authorizationCode : '',
    error: formCurrent && error ? error.text : null,
    errorKey: formCurrent ? error?.key : undefined,
    loginInUse: formCurrent && loginInUse,
    codeAccepted: formCurrent && codeAccepted,
    mapping
  };

  const actions: EpicAuthActions = {
    setAuthorizationCode,
    handleAuthenticate,
    resetAuthForm: () => {
      if (identityRef.current !== identity || attemptRef.current !== attemptId) return;
      resetAuthForm();
      setError(null);
    },
    cancelPendingRequest: () => {
      if (identityRef.current === identity && attemptRef.current === attemptId)
        cancelPendingRequest();
    },
    cancelLogin,
    retryLogin
  };

  return {
    state,
    actions,
    startLogin,
    authStatus,
    refreshStatus,
    // Only a sign-in at its code step has a time left.
    loginDeadline: formCurrent && needsAuthorizationCode ? loginDeadline : null,
    statusLoading,
    statusError,
    identity
  };
}
