// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, useCallback, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import ApiService from '@services/api.service';
import { useErrorHandler } from './useErrorHandler';
import { useReconnectRefetch } from './useReconnectRefetch';
import {
  attemptAfterRefusal,
  isOwnSignInSaved,
  useEndedAttemptAccess,
  useRunningSignInRefusal,
  type SignInFailure
} from './useEndedAttemptAccess';
import { ENDING_STATUS_RETRIES, ENDING_STATUS_RETRY_MS } from './useSignInEndingWait';
import { useTimeoutCallback } from './useTimeoutCallback';
import { useNewestRead } from './useNewestRead';
import { useAuth } from '@contexts/useAuth';
import { getChangeErrorMessage, getErrorMessage } from '@utils/error';
import { ApiError } from '@services/apiError';
import { createUuid } from '@utils/uuid';
import { signInRefusalKey } from '@components/modals/auth/accessReason';
import type { XboxMappingAuthStatus } from '../types';

interface UseXboxMappingAuthOptions {
  onSuccess?: () => void;
  onError?: (message: string) => void;
}

export interface XboxAuthState {
  attemptId?: string | null;
  canAuthenticate?: boolean;
  accessUnavailable?: boolean;
  ownershipReason?: string | null;
  recovering?: boolean;
  loading: boolean;
  needsDeviceCode: boolean;
  deviceUserCode: string;
  deviceVerificationUri: string;
  /** Why the last attempt failed, or `null` while nothing has failed. */
  error: string | null;
  /** The i18n key `error` was translated from, when the hook or the server's refusal named one. */
  errorKey?: string;
  /** True while `error` says that another sign-in or a sign-out uses the login. */
  loginInUse?: boolean;
}

export interface XboxAuthActions {
  handleAuthenticate: () => Promise<boolean>;
  resetAuthForm: () => void;
  cancelPendingRequest: () => void;
}

export function useXboxMappingAuth(options: UseXboxMappingAuthOptions = {}) {
  const { onSuccess, onError } = options;
  const { on, off, isConnected } = useSignalR();
  const { notifyError } = useErrorHandler();
  const { t } = useTranslation();
  const { authenticationEnabled, authMode, accountId, sessionId, isLoading } = useAuth();
  const identity = JSON.stringify([authenticationEnabled, authMode, accountId, sessionId]);
  const identityRef = useRef(identity);
  identityRef.current = identity;
  const requestRef = useRef(0);
  const statusRequestRef = useRef(0);
  const refreshStatusRef = useRef<() => Promise<unknown>>(async () => undefined);
  const attemptRef = useRef<string | null>(null);
  // The attempt id the stored status was asked for. Only a status asked for this sign-in after its start answer can
  // say the server no longer knows it.
  const statusAttemptRef = useRef<string | null>(null);
  const busyRef = useRef(false);
  const wasSignedInRef = useRef(false);
  const uncertainEndingRef = useRef(false);
  // Failed status reads tried again since the last undecided ending.
  const statusRetriesRef = useRef(0);
  const scheduleStatusRetry = useTimeoutCallback(ENDING_STATUS_RETRY_MS);
  const [attemptId, setAttemptId] = useState<string | null>(null);
  const [loginDeadline, setLoginDeadline] = useState<number | null>(null);
  const [status, setStatus] = useState<XboxMappingAuthStatus | null>(null);
  const [statusIdentity, setStatusIdentity] = useState<string | null>(null);
  const [statusLoading, setStatusLoading] = useState(true);
  const [statusError, setStatusError] = useState<string | null>(null);
  const hasAccess =
    !isLoading &&
    (authenticationEnabled === false ||
      (authMode === 'authenticated' && Boolean(accountId && sessionId)));
  const formIdentityRef = useRef(identity);
  const formCurrent = formIdentityRef.current === identity && hasAccess;
  const storedStatus = statusIdentity === identity && hasAccess ? status : null;
  // A saved sign-in is not reported as ended: the server maps its games next and calls that a sign-in in progress too.
  const { access: authStatus, attemptStarted, attemptEnded } = useEndedAttemptAccess(storedStatus);
  const accessUnavailable = !formCurrent || authStatus === null || statusError !== null;
  const runStatusRefresh = useCallback(async () => {
    if (!hasAccess || identityRef.current !== identity) return null;
    const request = ++statusRequestRef.current;
    const askedAttempt = attemptRef.current;
    try {
      const next = await ApiService.getXboxMappingAuthStatus(askedAttempt);
      if (identityRef.current !== identity || statusRequestRef.current !== request) return null;
      statusAttemptRef.current = askedAttempt;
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
      return next;
    } catch (error: unknown) {
      if (identityRef.current !== identity || statusRequestRef.current !== request) return null;
      setStatus(null);
      setStatusError(getErrorMessage(error));
      notifyError('Xbox integration status unavailable', error, { silent: true });
      // An undecided ending keeps its failure on screen until a read answers, so a failed read is tried again.
      if (uncertainEndingRef.current && statusRetriesRef.current < ENDING_STATUS_RETRIES) {
        statusRetriesRef.current += 1;
        scheduleStatusRetry(() => {
          if (!uncertainEndingRef.current) return;
          void refreshStatusRef.current();
        });
      }
      return null;
    } finally {
      if (identityRef.current === identity && statusRequestRef.current === request)
        setStatusLoading(false);
    }
  }, [identity, hasAccess, notifyError, scheduleStatusRetry]);

  const { read: refreshStatus, forget: forgetStatusRead } = useNewestRead(runStatusRefresh);
  refreshStatusRef.current = refreshStatus;
  const [loading, setLoading] = useState(false);
  const [needsDeviceCode, setNeedsDeviceCode] = useState(false);
  const [deviceUserCode, setDeviceUserCode] = useState('');
  const [deviceVerificationUri, setDeviceVerificationUri] = useState('');
  const [error, setError] = useState<SignInFailure | null>(null);
  const loginInUse = useRunningSignInRefusal(storedStatus, error, setError);
  const [abortController, setAbortController] = useState<AbortController | null>(null);

  // True while a manager-side login is in flight; gates the auth-state listener so
  // unrelated terminal events (catalog refresh) do not close the modal prematurely.
  const loginInProgressRef = useRef(false);

  const resetAuthForm = useCallback(() => {
    requestRef.current += 1;
    busyRef.current = false;
    uncertainEndingRef.current = false;
    attemptRef.current = null;
    setAttemptId(null);
    if (abortController) {
      abortController.abort();
    }
    loginInProgressRef.current = false;
    setLoading(false);
    // The last failure is left for the next answer to replace: a new start begins here, and its
    // click must not take the failure off the screen. The paths that end the form clear it themselves.
    setNeedsDeviceCode(false);
    setDeviceUserCode('');
    setDeviceVerificationUri('');
    setLoginDeadline(null);
    setAbortController(null);
  }, [abortController]);

  useEffect(() => {
    formIdentityRef.current = identity;
    wasSignedInRef.current = false;
    uncertainEndingRef.current = false;
    forgetStatusRead();
    resetAuthForm();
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

  // The one way a login ends in success, so the reconnect resync below can end it the same way the
  // backend's own event does.
  const finishLogin = useCallback(() => {
    attemptRef.current = null;
    setAttemptId(null);
    loginInProgressRef.current = false;
    setNeedsDeviceCode(false);
    setLoginDeadline(null);
    setLoading(false);
    uncertainEndingRef.current = false;
    setError(null);
    onSuccess?.();
  }, [onSuccess]);

  // The one way a login ends in failure, for the same reason finishLogin exists.
  const failLogin = useCallback(
    (message: string) => {
      attemptRef.current = null;
      setAttemptId(null);
      loginInProgressRef.current = false;
      setNeedsDeviceCode(false);
      // The attempt is over, so its countdown is too.
      setLoginDeadline(null);
      setLoading(false);
      uncertainEndingRef.current = false;
      setError({ text: message });
      onError?.(message);
    },
    [onError]
  );

  // Every status read asks for the waiting sign-in's ending by its attempt id, so whichever read lands (after the
  // ending event, a reconnect, a retry or the card's own reload) ends the dialog on this sign-in's own result. That
  // is the status as it was read, never the access that stands in for it after another attempt ended.
  useEffect(() => {
    const submittedAttempt = attemptRef.current;
    if (!storedStatus || !submittedAttempt || !loginInProgressRef.current || !needsDeviceCode)
      return;
    const ending = storedStatus.loginEnding;
    if (ending?.attemptId === submittedAttempt) {
      if (ending.status !== 'completed') {
        failLogin(t(ending.stageKey, ending.context ?? {}));
      } else if (isOwnSignInSaved(storedStatus, true)) {
        finishLogin();
      } else {
        // The account was saved, then signed out (a logout from another tab) before this read.
        failLogin(t('modals.xboxAuth.errors.loginFailed'));
      }
    } else if (
      statusAttemptRef.current === submittedAttempt &&
      storedStatus.attemptId !== submittedAttempt
    ) {
      // No ending and no longer this caller's own pending sign-in: an ending is recorded before an attempt stops being
      // its caller's pending sign-in, so only a restart reads this way.
      failLogin(t('errors.integration.attemptExpired'));
    }
  }, [storedStatus, needsDeviceCode, finishLogin, failLogin, t]);

  // At the device code's deadline the dialog reads once; a read that failed or no longer names this attempt as the
  // caller's pending one ends it.
  useEffect(() => {
    const waitingAttempt = attemptRef.current;
    if (!waitingAttempt || !needsDeviceCode || loginDeadline === null) return;
    const expire = setTimeout(
      () => {
        void refreshStatus().then((next) => {
          if (
            attemptRef.current === waitingAttempt &&
            loginInProgressRef.current &&
            next?.loginEnding?.attemptId !== waitingAttempt &&
            // Still this caller's pending sign-in: its own window ends it and the server announces that.
            next?.attemptId !== waitingAttempt
          ) {
            failLogin(t('errors.integration.attemptExpired'));
            uncertainEndingRef.current = true;
            statusRetriesRef.current = 0;
            // This read failed before the ending was marked undecided, so its retry starts here.
            if (next === null) {
              statusRetriesRef.current += 1;
              scheduleStatusRetry(() => {
                if (!uncertainEndingRef.current) return;
                void refreshStatus();
              });
            }
          }
        });
      },
      Math.max(0, loginDeadline - Date.now())
    );
    return () => clearTimeout(expire);
  }, [needsDeviceCode, loginDeadline, refreshStatus, failLogin, t, scheduleStatusRetry]);

  useEffect(() => {
    const handleAuthStateChanged = () => {
      void refreshStatus();
    };
    on('XboxMappingAuthStateChanged', handleAuthStateChanged);
    on('XboxAuthStatusChanged', handleAuthStateChanged);
    return () => {
      off('XboxMappingAuthStateChanged', handleAuthStateChanged);
      off('XboxAuthStatusChanged', handleAuthStateChanged);
    };
  }, [on, off, refreshStatus]);

  useReconnectRefetch(isConnected, () => {
    void refreshStatus();
  });

  // Cancels a pending login poll server-side, so an abandoned device-code poll stops immediately
  // instead of hammering Microsoft until expiry. An already-authenticated account is NOT signed out.
  const cancelAttempt = useCallback(
    async (canceled: string) => {
      try {
        await ApiService.cancelXboxMappingLogin(canceled);
        attemptEnded(canceled);
      } catch (error) {
        // Best-effort: the poll will expire on its own if the cancel request fails.
        notifyError('Failed to cancel Xbox mapping login', error, {
          silent: true,
          logLabel: 'useXboxMappingAuth cancelLogin'
        });
      } finally {
        void refreshStatus();
      }
    },
    [notifyError, refreshStatus, attemptEnded]
  );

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
    loginInProgressRef.current = true;
    setLoading(true);
    const controller = new AbortController();
    setAbortController(controller);

    try {
      const response = await ApiService.startXboxMappingLogin(controller.signal, {
        attemptId: submittedAttempt,
        recover: authStatus.canRecover === true
      });
      if (!current()) return false;
      attemptRef.current = response.attemptId;
      // A status read while the start request was out may predate the server's attempt.
      statusAttemptRef.current = null;
      setAttemptId(response.attemptId);
      setLoginDeadline(Date.parse(response.expiresAtUtc));
      setDeviceUserCode(response.userCode);
      setDeviceVerificationUri(response.verificationUri);
      setNeedsDeviceCode(true);
      setError(null);
      setLoading(false);
      return true;
    } catch (error) {
      if (!current()) return false;
      attemptRef.current = null;
      setAttemptId(null);
      loginInProgressRef.current = false;
      setLoading(false);
      if (error instanceof Error && error.name === 'AbortError') return false;
      // The server may hold an attempt whose answer was lost, and a held attempt keeps every new sign-in off.
      // A refusal the server sends before it looks at the sign-in never opened this one.
      if (error instanceof ApiError && attemptAfterRefusal(error) !== 'unknown')
        attemptEnded(submittedAttempt);
      else void cancelAttempt(submittedAttempt);
      const message = getChangeErrorMessage(error);
      setError({
        text: message,
        key: error instanceof ApiError ? error.body?.stageKey : undefined
      });
      onError?.(message);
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

  // The backend polls the device code automatically, so there is no code-paste "complete" step.
  // The modal's Continue button instead RE-STARTS the login: this gives a working retry if the
  // initial device-code request failed. It returns false so the modal stays open and the
  // loading/device-code state drives the UI; the backend supersedes any stale poll.
  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    await startLogin();
    return false;
  }, [startLogin]);

  // Runs when the modal is closed: the client form is already reset by resetAuthForm.
  const cancelLogin = useCallback(async () => {
    if (identityRef.current !== identity || !formCurrent || !attemptId) return;
    await cancelAttempt(attemptId);
  }, [cancelAttempt, formCurrent, identity, attemptId]);

  const cancelPendingRequest = useCallback(() => {
    resetAuthForm();
    setError(null);
  }, [resetAuthForm]);

  const state: XboxAuthState = {
    attemptId: formCurrent ? attemptId : null,
    accessUnavailable,
    canAuthenticate:
      formCurrent &&
      (authStatus?.canSignIn === true ||
        authStatus?.canRecover === true ||
        (authStatus?.canCancel === true && authStatus.attemptId === attemptId)),
    ownershipReason: authStatus?.ownershipReason,
    recovering: authStatus?.canRecover === true,
    loading: formCurrent && loading,
    needsDeviceCode: formCurrent && needsDeviceCode,
    deviceUserCode: formCurrent ? deviceUserCode : '',
    deviceVerificationUri: formCurrent ? deviceVerificationUri : '',
    error: formCurrent && error ? error.text : null,
    errorKey: formCurrent ? error?.key : undefined,
    loginInUse: formCurrent && loginInUse
  };

  const actions: XboxAuthActions = {
    handleAuthenticate,
    resetAuthForm: () => {
      if (identityRef.current !== identity || attemptRef.current !== attemptId) return;
      resetAuthForm();
      setError(null);
    },
    cancelPendingRequest: () => {
      if (identityRef.current === identity && attemptRef.current === attemptId)
        cancelPendingRequest();
    }
  };

  return {
    state,
    actions,
    startLogin,
    cancelLogin,
    authStatus,
    refreshStatus,
    loginDeadline: formCurrent ? loginDeadline : null,
    statusLoading,
    statusError,
    identity
  };
}
