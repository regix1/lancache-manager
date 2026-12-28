// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { useNotifications } from '@contexts/notifications';
import { getErrorMessage } from '@utils/error';
import { ApiError } from '@services/apiError';
import { createUuid } from '@utils/uuid';
import { SAVE_TIMEOUT_MS } from '@utils/saveQueue';
import { signInRefusalKey } from '@components/modals/auth/accessReason';
import type { IntegrationAccess, IntegrationLoginEnding } from '../types';
import { STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS } from './loginAttemptTimeout';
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
import type { SteamAuthActions, SteamLoginFlowState } from './steamAuthTypes';

interface SteamLoginFlowOptions {
  integration?: {
    identity: string;
    access: IntegrationAccess | null;
    isAuthenticated?: boolean;
    statusError?: string | null;
    refresh: () => Promise<void>;
  };
  loginUrl: string;
  /** Runs once the sign-in is saved; `username` is the name it was sent with. */
  onSuccess?: (message: string, username: string) => void;
  onError?: (message: string) => void;
  getExtraRequestBody?: () => Record<string, unknown>;
}

interface SteamLoginApiResult {
  attemptId?: string;
  expiresAtUtc?: string;
  sessionExpired?: boolean;
  requiresTwoFactor?: boolean;
  requiresEmailCode?: boolean;
  success?: boolean;
  message?: string;
  error?: string;
}

function buildSteamOnlyState(
  loading: boolean,
  needsTwoFactor: boolean,
  needsEmailCode: boolean,
  waitingForMobileConfirmation: boolean,
  useManualCode: boolean,
  username: string,
  password: string,
  twoFactorCode: string,
  emailCode: string,
  error: string | null
): SteamLoginFlowState {
  return {
    loading,
    needsTwoFactor,
    needsEmailCode,
    waitingForMobileConfirmation,
    useManualCode,
    username,
    password,
    twoFactorCode,
    emailCode,
    error,
    needsAuthorizationCode: false,
    authorizationUrl: '',
    authorizationCode: '',
    needsDeviceCode: false,
    deviceUserCode: '',
    deviceVerificationUri: ''
  };
}

export function useSteamLoginFlow(options: SteamLoginFlowOptions) {
  const { loginUrl, onSuccess, onError, getExtraRequestBody, integration } = options;
  const { t } = useTranslation();
  const identityRef = useRef(integration?.identity);
  identityRef.current = integration?.identity;
  const formIdentityRef = useRef(integration?.identity);
  const formCurrent = formIdentityRef.current === integration?.identity;
  const requestRef = useRef(0);
  const attemptRef = useRef<string | null>(null);
  const busyRef = useRef(false);
  const integrationIdentity = integration?.identity;
  const integrationAccess = integration?.access ?? null;
  const integrationAuthenticated = integration?.isAuthenticated;
  const integrationStatusError = integration?.statusError ?? null;
  const initialSignedIn =
    integrationStatusError === null &&
    integrationAccess !== null &&
    integrationAuthenticated === true &&
    (integrationAccess.canManage === true ||
      integrationAccess.ownershipReason === 'login-in-progress');
  const wasSignedInRef = useRef(initialSignedIn);
  const uncertainEndingRef = useRef(false);
  const uncertainRefreshTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  // Each clear of the follow-up timer ends its run of reads, a read still in flight included.
  const uncertainRefreshRunRef = useRef(0);
  const integrationRefreshRef = useRef(integration?.refresh);
  integrationRefreshRef.current = integration?.refresh;
  const integrationAccessRef = useRef<IntegrationAccess | null>(integrationAccess);
  integrationAccessRef.current = integrationAccess;
  const integrationStatusErrorRef = useRef(integrationStatusError);
  integrationStatusErrorRef.current = integrationStatusError;
  const errorAccessRef = useRef<IntegrationAccess | null>(null);
  const clearUncertainRefreshTimer = () => {
    uncertainRefreshRunRef.current += 1;
    if (uncertainRefreshTimerRef.current !== null) {
      clearTimeout(uncertainRefreshTimerRef.current);
      uncertainRefreshTimerRef.current = null;
    }
  };
  const [attemptId, setAttemptId] = useState<string | null>(null);
  const { access, endedAccess, attemptStarted, attemptEnded, attemptSaved } =
    useEndedAttemptAccess(integrationAccess);
  // The attempt whose answer this page lost and whose ending it is waiting to be told about. `sentCode` is the kind of
  // code that request carried, null for the name and password or an empty code box.
  const [endingWait, setEndingWait] = useState<{
    attemptId: string;
    username: string;
    sentCode: 'twoFactor' | 'email' | null;
    deadline: number;
  } | null>(null);
  // The phone approval the code box was opened beside. It keeps waiting on the server, so its ending is read here
  // while the code box stays usable: a phone approval given meanwhile still closes the window. A read for an attempt
  // the form has left decides at once (readLoginEnding answers false), which ends this wait too.
  const [phoneWait, setPhoneWait] = useState<{
    attemptId: string;
    username: string;
    deadline: number;
  } | null>(null);
  const accessUnavailable = Boolean(integration && (!formCurrent || access === null));
  const canAuthenticate =
    formCurrent &&
    (!integration ||
      access?.canSignIn === true ||
      access?.canRecover === true ||
      (access?.canCancel === true && access.attemptId === attemptId));
  const { addNotification } = useNotifications();

  const [loading, setLoading] = useState(false);
  const [needsTwoFactor, setNeedsTwoFactor] = useState(false);
  const [needsEmailCode, setNeedsEmailCode] = useState(false);
  const [waitingForMobileConfirmation, setWaitingForMobileConfirmation] = useState(false);
  const [useManualCode, setUseManualCode] = useState(false);
  const [error, setError] = useState<SignInFailure | null>(null);
  useRunningSignInRefusal(integrationAccess, error, setError);
  const [abortController, setAbortController] = useState<AbortController | null>(null);
  // When the phone-approval wait gives up, so the modal counts down the same window that will end
  // it instead of running a clock of its own. Null the rest of the time, which is the truth: the
  // Steam Guard step waits on the person, and checking a code it hands over is done in seconds.
  const [loginDeadline, setLoginDeadline] = useState<number | null>(null);

  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [twoFactorCode, setTwoFactorCode] = useState('');
  const [emailCode, setEmailCode] = useState('');

  useEffect(() => {
    return () => {
      if (abortController) {
        abortController.abort();
      }
    };
  }, [abortController]);

  const cancelPendingRequest = () => {
    requestRef.current += 1;
    busyRef.current = false;
    setLoading(false);
    if (abortController) {
      abortController.abort();
      setAbortController(null);
    }
  };

  const resetAuthForm = () => {
    attemptRef.current = null;
    setAttemptId(null);
    cancelPendingRequest();
    uncertainEndingRef.current = false;
    clearUncertainRefreshTimer();
    errorAccessRef.current = null;
    setError(null);
    // The account name survives, because it was almost never the thing that was wrong. Every path
    // that lands here - a refused password, a timeout, a cancel, a close - leaves the person
    // wanting to try the same account again, and retyping it is pure friction. The password does
    // not survive: it is the field that has to be entered again anyway.
    setPassword('');
    setTwoFactorCode('');
    setEmailCode('');
    setNeedsTwoFactor(false);
    setNeedsEmailCode(false);
    setWaitingForMobileConfirmation(false);
    setUseManualCode(false);
    setLoading(false);
    // The attempt is over, so its countdown is too; a clock left running beside the reason would
    // say the same thing twice.
    setLoginDeadline(null);
    setEndingWait(null);
  };

  // Steam now wants the emailed code, so an app-code box opened during the phone wait closes: its empty field
  // would keep Verify off.
  const openEmailStep = () => {
    setNeedsEmailCode(true);
    setNeedsTwoFactor(false);
    setUseManualCode(false);
  };

  // Reads once how the sign-in with this attempt id ended and acts on it: true when it saved, false when it ended
  // another way (or the form moved on to another attempt), null while the server still runs it with nothing to show.
  // `sentCode` is the kind of code whose answer was lost, null when no code was sent or its refusal named the reason.
  // `unknownAttempt` is the failure shown when the server no longer knows the attempt.
  const readLoginEnding = async (
    askedAttempt: string,
    askedUsername: string,
    final: boolean,
    sentCode: 'twoFactor' | 'email' | null,
    unknownAttempt: SignInFailure = {
      text: t('errors.integration.attemptExpired')
    }
  ): Promise<boolean | null> => {
    const identity = integration?.identity;
    const status = await fetch(
      `/api/steam-auth/status?attemptId=${encodeURIComponent(askedAttempt)}`,
      // A sign-in whose answer was lost waits for this read, so it ends by itself.
      ApiService.getFetchOptions({ signal: AbortSignal.timeout(SAVE_TIMEOUT_MS) })
    )
      .then((response) =>
        ApiService.handleResponse<
          IntegrationAccess & {
            loginEnding?: IntegrationLoginEnding;
            pendingPrompt?: 'twoFactor' | 'email';
            isAuthenticated: boolean;
          }
        >(response)
      )
      .catch(() => null);
    if (identityRef.current !== identity || attemptRef.current !== askedAttempt) return false;
    const endWithError = (failure: SignInFailure, undecided = false): false => {
      resetAuthForm();
      if (!undecided) attemptEnded(askedAttempt);
      setError(failure);
      onError?.(failure.text);
      return false;
    };
    if (status === null) {
      if (!final) return null;
      const result = endWithError({ text: t('errors.integration.attemptExpired') }, true);
      uncertainEndingRef.current = true;
      errorAccessRef.current = integrationAccessRef.current;
      return result;
    }
    const ending = status.loginEnding?.attemptId === askedAttempt ? status.loginEnding : null;
    if (ending?.status === 'completed') {
      if (isOwnSignInSaved(status, true)) {
        attemptRef.current = null;
        attemptSaved(askedAttempt);
        onSuccess?.(
          t('modals.steamAuth.success.authenticatedAs', { username: askedUsername }),
          askedUsername
        );
        resetAuthForm();
        return true;
      }
      // Saved, then signed out (a logout from another tab) before this read.
      return endWithError({ text: t('modals.steamAuth.errors.authenticationFailed') });
    }
    if (ending) return endWithError({ text: t(ending.stageKey, ending.context ?? {}) });
    // With no ending and another attempt (or none) running, the server no longer knows this one.
    if (status.attemptId !== askedAttempt) return endWithError(unknownAttempt);
    if (status.pendingPrompt) {
      // The server still wants the kind of code whose answer was lost: the step it was sent from says so, unless it
      // already shows a reason. A step that opens now shows none, and one opened beside the phone approval keeps what
      // it shows.
      if (status.pendingPrompt === sentCode) {
        const failure = { text: t('modals.steamAuth.errors.codeNoAnswer') };
        setError((shown) => (shown === null ? failure : shown));
      } else if (sentCode !== null || (!needsTwoFactor && !needsEmailCode)) setError(null);
      setWaitingForMobileConfirmation(false);
      if (status.pendingPrompt === 'email') openEmailStep();
      else setNeedsTwoFactor(true);
      if (status.loginExpiresAtUtc) setLoginDeadline(Date.parse(status.loginExpiresAtUtc));
      setEndingWait(null);
      setLoading(false);
      return false;
    }
    // A final read (at the attempt's deadline) decides even while the server still names the attempt: a browser clock
    // that runs ahead must not leave the dialog waiting with nothing left to come.
    if (final) {
      const result = endWithError({ text: t('errors.integration.attemptExpired') }, true);
      uncertainEndingRef.current = true;
      errorAccessRef.current = integrationAccessRef.current;
      return result;
    }
    // Still this caller's pending sign-in: wait until the server's own window for it ends, which the server announces.
    if (status.loginExpiresAtUtc) {
      const deadline = Date.parse(status.loginExpiresAtUtc);
      setEndingWait((wait) =>
        wait?.attemptId === askedAttempt && wait.deadline !== deadline
          ? { ...wait, deadline }
          : wait
      );
    }
    return null;
  };

  // While the ending stays undecided, a follow-up read that failed is tried again, a bounded number of
  // times. Each try is armed only once the read before it has settled, so a read that takes longer than
  // the wait to fail still shows its failure when the next try checks for it.
  const retryFailedRead = (left: number) => {
    const run = uncertainRefreshRunRef.current;
    void integrationRefreshRef.current?.().then(() => {
      if (left === 0 || uncertainRefreshRunRef.current !== run) return;
      uncertainRefreshTimerRef.current = setTimeout(() => {
        uncertainRefreshTimerRef.current = null;
        if (!uncertainEndingRef.current || integrationStatusErrorRef.current === null) return;
        retryFailedRead(left - 1);
      }, ENDING_STATUS_RETRY_MS);
    });
  };

  const refreshAfterEnding = (waitedDeadline: number) => {
    // When the ending was decided by a server answer, refresh access so controls reflect it.
    // An undecided ending keeps its failure visible until a later read settles, and schedules one
    // follow-up read at the attempt's stored window end so controls recover if no push arrives.
    if (!uncertainEndingRef.current) {
      void integrationRefreshRef.current?.();
      return;
    }
    clearUncertainRefreshTimer();
    uncertainRefreshTimerRef.current = setTimeout(
      () => {
        uncertainRefreshTimerRef.current = null;
        retryFailedRead(ENDING_STATUS_RETRIES);
      },
      Math.max(0, waitedDeadline - Date.now())
    );
  };

  useSignInEndingWait(endingWait, (final) => {
    if (!endingWait) return;
    const waited = endingWait.attemptId;
    const waitedDeadline = endingWait.deadline;
    const { username: askedUsername, sentCode } = endingWait;
    void readLoginEnding(waited, askedUsername, final, sentCode).then((decided) => {
      if (decided === null) return;
      // A slow read for an attempt the form already left must not end the wait of a newer one.
      setEndingWait((wait) => (wait?.attemptId === waited ? null : wait));
      refreshAfterEnding(waitedDeadline);
    });
  });

  useSignInEndingWait(phoneWait, (final) => {
    if (!phoneWait) return;
    const waited = phoneWait.attemptId;
    const waitedDeadline = phoneWait.deadline;
    void readLoginEnding(waited, phoneWait.username, final, null).then((decided) => {
      if (decided === null) return;
      setPhoneWait((wait) => (wait?.attemptId === waited ? null : wait));
      refreshAfterEnding(waitedDeadline);
    });
  });

  // Only this side's request for the phone wait ends; the server's wait goes on and takes the code.
  const switchToManualCode = () => {
    if (!formCurrent || identityRef.current !== integration?.identity) return;
    const waiting = attemptRef.current;
    cancelPendingRequest();
    if (integration && waiting)
      setPhoneWait({ attemptId: waiting, username, deadline: Date.now() + 15 * 60 * 1000 });
  };

  const cancelAttempt = (canceled: string) => {
    void ApiService.cancelSteamLogin(canceled)
      .then(() => attemptEnded(canceled))
      .catch((error: unknown) => {
        console.warn('Steam sign-in cancellation was not acknowledged:', getErrorMessage(error));
      })
      .finally(() => {
        void integration?.refresh();
      });
  };

  const cancelLogin = () => {
    if (!formCurrent || identityRef.current !== integration?.identity) return;
    if (!integration || !attemptId) return;
    cancelAttempt(attemptId);
  };

  useEffect(() => {
    formIdentityRef.current = integration?.identity;
    requestRef.current += 1;
    busyRef.current = false;
    wasSignedInRef.current = initialSignedIn;
    uncertainEndingRef.current = false;
    clearUncertainRefreshTimer();
    errorAccessRef.current = null;
    attemptRef.current = null;
    setAttemptId(null);
    setUsername('');
    resetAuthForm();
    return () => {
      requestRef.current += 1;
      clearUncertainRefreshTimer();
    };
    // The identity, not an authority refresh during this attempt, owns the form lifetime.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [integration?.identity]);

  useEffect(() => {
    if (integrationAccess === null || integrationStatusError !== null) return;
    const nowSignedIn =
      integrationAuthenticated === true &&
      (integrationAccess.canManage === true ||
        integrationAccess.ownershipReason === 'login-in-progress');
    if (nowSignedIn) {
      if (
        !wasSignedInRef.current ||
        (uncertainEndingRef.current && integrationAccess !== errorAccessRef.current)
      ) {
        setError(null);
        uncertainEndingRef.current = false;
        clearUncertainRefreshTimer();
        errorAccessRef.current = null;
      }
      wasSignedInRef.current = true;
    } else {
      wasSignedInRef.current = false;
    }
  }, [integrationIdentity, integrationAccess, integrationAuthenticated, integrationStatusError]);

  const handleAuthenticate = async (): Promise<boolean> => {
    if (
      !canAuthenticate ||
      identityRef.current !== integration?.identity ||
      busyRef.current ||
      endingWait !== null
    )
      return false;
    const continuation = needsTwoFactor || needsEmailCode || useManualCode;
    if (
      integration &&
      (continuation
        ? !attemptRef.current
        : access?.canSignIn !== true && access?.canRecover !== true)
    ) {
      const key = signInRefusalKey(
        accessUnavailable || (continuation && !attemptRef.current),
        access?.ownershipReason
      );
      setError({ text: t(key), key });
      return false;
    }
    if (!username.trim() || !password.trim()) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('modals.steamAuth.errors.credentialsRequired'),
        details: { notificationType: 'error' }
      });
      return false;
    }

    if (needsEmailCode && !emailCode.trim()) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('modals.steamAuth.errors.emailCodeRequired'),
        details: { notificationType: 'error' }
      });
      return false;
    }

    if (useManualCode && !twoFactorCode.trim()) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('modals.steamAuth.errors.twoFactorRequired'),
        details: { notificationType: 'error' }
      });
      return false;
    }

    // The last attempt's failure stays on screen until this one answers; its answer replaces it.
    setLoading(true);
    busyRef.current = true;
    const request = ++requestRef.current;
    const identity = integration?.identity;
    const current = () => requestRef.current === request && identityRef.current === identity;
    const submittedAttempt = integration ? (attemptRef.current ?? createUuid()) : null;
    attemptRef.current = submittedAttempt;
    setAttemptId(submittedAttempt);
    if (!continuation) attemptStarted();

    // An app code step sent with an empty box starts the phone approval, so no code went out.
    const sentCode = needsEmailCode
      ? 'email'
      : (needsTwoFactor || useManualCode) && twoFactorCode.trim()
        ? 'twoFactor'
        : null;
    // The answer was lost (this page's two-minute wait ran out, the connection dropped, or something in between
    // answered in its own words) while the server can still finish this sign-in. Read how it ended once; when nothing
    // is decided, wait for the server's ending push, a reconnect, or the attempt's own deadline.
    const readLostAnswer = async (): Promise<boolean> => {
      setLoginDeadline(null);
      if (!submittedAttempt) return false;
      const decided = await readLoginEnding(submittedAttempt, username, false, sentCode);
      if (decided === null && current()) {
        // The server's attempt window, from the moment the answer was lost.
        setEndingWait({
          attemptId: submittedAttempt,
          username,
          sentCode,
          deadline: Date.now() + 15 * 60 * 1000
        });
      }
      return decided === true;
    };

    const controller = new AbortController();
    setAbortController(controller);

    const willWaitForMobileConfirmation = !needsTwoFactor && !needsEmailCode && !useManualCode;
    if (willWaitForMobileConfirmation) {
      setWaitingForMobileConfirmation(true);
    }
    let requestTimeout: ReturnType<typeof setTimeout> | null = null;
    let timedOut = false;
    try {
      requestTimeout = setTimeout(() => {
        timedOut = true;
        controller.abort();
      }, STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS);
      // Only the phone-approval wait gets a countdown drawn over it. Every request runs under the
      // same abort timer, but sending a Steam Guard code takes about two seconds, and putting a
      // two-minute clock over those two seconds made the line appear and vanish on every submit,
      // sliding the centered panel each way. A wait that ends in seconds does not need a countdown.
      // The timer arms here, after the click, never while a field is being filled, so a short
      // window cannot cut anyone off mid-typing.
      if (willWaitForMobileConfirmation) {
        setLoginDeadline(Date.now() + STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS);
      }

      const response = await fetch(
        loginUrl,
        ApiService.getJsonFetchOptions(
          {
            username,
            password,
            twoFactorCode: needsTwoFactor || useManualCode ? twoFactorCode : undefined,
            emailCode: needsEmailCode ? emailCode : undefined,
            allowMobileConfirmation: !useManualCode,
            ...getExtraRequestBody?.(),
            ...(integration
              ? {
                  attemptId: submittedAttempt,
                  recover: !continuation && access?.canRecover === true
                }
              : {})
          },
          { method: 'POST', signal: controller.signal }
        )
      );
      if (!current()) return false;

      let refusal: ApiError | null = null;
      if (!response.ok) {
        try {
          await ApiService.handleResponse(response.clone());
        } catch (error: unknown) {
          if (!(error instanceof ApiError)) throw error;
          refusal = error;
        }
        if (!current()) return false;
      }

      let result: SteamLoginApiResult;
      try {
        result = await response.json();
        if (!current()) return false;
      } catch (_jsonError) {
        return await readLostAnswer();
      }
      const refusalKey = refusal?.body?.stageKey;
      const failure = {
        text: refusalKey
          ? t(refusalKey, refusal?.body?.context ?? {})
          : t('modals.steamAuth.errors.authenticationFailed'),
        key: refusalKey
      };
      const attempt =
        submittedAttempt && !response.ok && !result.attemptId ? attemptAfterRefusal(refusal) : null;
      if (submittedAttempt && attempt === 'unknown') {
        const decided = await readLoginEnding(submittedAttempt, username, false, null, failure);
        if (decided === true || !current()) return decided === true;
        if (!continuation) {
          // The read opened the code step the server waits at.
          if (decided === false) return false;
          // The server may hold the attempt, and a held attempt keeps every new sign-in off.
          cancelAttempt(submittedAttempt);
        }
      }
      // The sign-in is still open at its code step, so the person can send the code again or cancel.
      if (continuation && (attempt === 'kept' || attempt === 'unknown')) {
        setError(failure);
        return false;
      }
      // The attempt answered. Nothing below waits, so a new failure replaces this in the same render.
      setError(null);

      if (response.ok) {
        if (result.attemptId) {
          attemptRef.current = result.attemptId;
          setAttemptId(result.attemptId);
        }
        if (result.expiresAtUtc) setLoginDeadline(Date.parse(result.expiresAtUtc));
        if (result.sessionExpired) {
          setWaitingForMobileConfirmation(false);
          setNeedsTwoFactor(true);
          setUseManualCode(true);
          addNotification({
            type: 'generic',
            status: 'failed',
            message: t('modals.steamAuth.errors.mobileConfirmationTimedOut')
          });
          return false;
        }

        if (result.requiresTwoFactor) {
          setWaitingForMobileConfirmation(false);
          setNeedsTwoFactor(true);
          return false;
        }

        if (result.requiresEmailCode) {
          setWaitingForMobileConfirmation(false);
          openEmailStep();
          return false;
        }

        if (result.success) {
          attemptRef.current = null;
          if (submittedAttempt) attemptSaved(submittedAttempt);
          onSuccess?.(t('modals.steamAuth.success.authenticatedAs', { username }), username);
          resetAuthForm();
          return true;
        }

        setWaitingForMobileConfirmation(false);
        setLoginDeadline(null);
        const refused = t('modals.steamAuth.errors.authenticationFailed');
        setError({ text: refused });
        return false;
      }

      setWaitingForMobileConfirmation(false);
      setLoading(false);
      // A refusal that keeps the attempt asks for a code again with its reason, a code Steam refused among them.
      if (result.attemptId) {
        attemptRef.current = result.attemptId;
        setAttemptId(result.attemptId);
        if (result.requiresEmailCode) {
          openEmailStep();
        } else {
          setNeedsTwoFactor(true);
          setUseManualCode(true);
        }
        // The refused code leaves its box; one typed since it was sent stays.
        setEmailCode((typed) => (typed === emailCode ? '' : typed));
        setTwoFactorCode((typed) => (typed === twoFactorCode ? '' : typed));
        if (result.expiresAtUtc) setLoginDeadline(Date.parse(result.expiresAtUtc));
        if (refusalKey) setError(failure);
        return false;
      }
      if (submittedAttempt && attempt === 'ended') attemptEnded(submittedAttempt);
      resetAuthForm();
      // After the reset, which clears the previous attempt's error along with the typed
      // credentials. A wrong password lands here, and this is the line the modal shows.
      setError(failure);
      onError?.(failure.text);
      return false;
    } catch (err: unknown) {
      if (!current()) return false;
      // Closing the dialog or switching to a code moves the request on before it aborts, so an abort that is still
      // current is this page's own two-minute wait; a dropped connection is the other way here. The server keeps the
      // sign-in going in both.
      if (!(err instanceof Error && err.name === 'AbortError') || timedOut)
        return await readLostAnswer();
      return false;
    } finally {
      if (requestTimeout) {
        clearTimeout(requestTimeout);
      }
      if (current()) {
        busyRef.current = false;
        setLoading(false);
        setAbortController(null);
      }
      if (identityRef.current === integration?.identity) void integration?.refresh();
    }
  };

  const nowSignedIn =
    integrationAccess !== null &&
    integrationStatusError === null &&
    integrationAuthenticated === true &&
    (integrationAccess.canManage === true ||
      integrationAccess.ownershipReason === 'login-in-progress');
  const staleErrorCleared =
    nowSignedIn &&
    (!wasSignedInRef.current ||
      (uncertainEndingRef.current && integrationAccess !== errorAccessRef.current));
  const shownError = formCurrent && !staleErrorCleared ? error : null;

  const state = buildSteamOnlyState(
    formCurrent && (loading || endingWait !== null),
    formCurrent && needsTwoFactor,
    formCurrent && needsEmailCode,
    formCurrent && waitingForMobileConfirmation,
    formCurrent && useManualCode,
    formCurrent ? username : '',
    formCurrent ? password : '',
    formCurrent ? twoFactorCode : '',
    formCurrent ? emailCode : '',
    shownError ? shownError.text : null
  );

  const actions: SteamAuthActions = {
    setUsername,
    setPassword,
    setTwoFactorCode,
    setEmailCode,
    setUseManualCode,
    setNeedsTwoFactor,
    setWaitingForMobileConfirmation,
    // eslint-disable-next-line @typescript-eslint/no-empty-function
    setAuthorizationCode: () => {},
    handleAuthenticate,
    resetAuthForm: () => {
      if (identityRef.current === integration?.identity && attemptRef.current === attemptId)
        resetAuthForm();
    },
    cancelPendingRequest: () => {
      if (identityRef.current === integration?.identity && attemptRef.current === attemptId)
        cancelPendingRequest();
    },
    switchToManualCode,
    ...(integration ? { cancelLogin } : {})
  };

  return {
    state: {
      ...state,
      errorKey: shownError?.key,
      ...(integration
        ? {
            attemptId: formCurrent ? attemptId : null,
            canAuthenticate,
            accessUnavailable,
            ownershipReason: access?.ownershipReason,
            // An open attempt is the recovery, so the note comes back only with the form that starts another.
            recovering: attemptId === null && access?.canRecover === true
          }
        : {})
    },
    actions,
    endedAccess,
    loginDeadline: formCurrent ? loginDeadline : null
  };
}
