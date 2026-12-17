import { useState, useCallback, useEffect, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import type { TFunction } from 'i18next';
import type { HubConnection } from '@microsoft/signalr';
import { useNotifications } from '@contexts/notifications';
import { useErrorHandler, useNotifySuccess } from './useErrorHandler';
import { type SteamLoginFlowState, type SteamAuthActions } from './useSteamAuthentication';
import { loginAttemptTimeoutMs, STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS } from './loginAttemptTimeout';
import { getEventName } from '@components/features/prefill/hooks/prefillConstants';
import { getAuthStage, type AuthStage, type AuthStep } from './authStage';
import type { PrefillLoginEnding } from '../types';

export interface CredentialChallenge {
  type: string;
  challengeId: string;
  credentialType: string;
  serverPublicKey: string;
  email?: string;
  authUrl?: string;
  /** Microsoft device-code (Xbox): short code the user types at the verification URL. */
  userCode?: string;
  /** Microsoft device-code (Xbox): URL the user opens to enter the userCode. */
  verificationUri?: string;
  createdAt: string;
  expiresAt: string;
  /** Tracker id of the daemon sign-in this challenge belongs to. */
  operationId?: string;
  /** The server's attempt number: a persistent cancel names it, and a missed sign-in ending is matched by it. */
  loginAttempt?: number | null;
  /** A `2fa` ask the daemon sends while Steam keeps waiting for the phone approval: the code is offered beside it. */
  duringPhoneApproval?: boolean;
}

// The hub's Log in answer: the first challenge, or the key and values of the refusal.
type StartLoginResult =
  | { challenge: CredentialChallenge | null; stageKey: null; context: null }
  | { challenge: null; stageKey: string; context: Record<string, unknown> | null };

// A refusal whose text was already translated from the server's key.
class SignInRefusal extends Error {}

// Starts the sign-in and returns its first challenge. A refusal carries its reason as a key, so it is thrown
// translated into the start's own failure path.
async function startLogin(
  hubConnection: HubConnection,
  sessionId: string,
  t: TFunction
): Promise<CredentialChallenge | null> {
  const started = await hubConnection.invoke<StartLoginResult>('BeginLoginAsync', sessionId);
  if (started.stageKey !== null) {
    throw new SignInRefusal(t(started.stageKey, started.context ?? {}));
  }
  return started.challenge;
}

interface UsePrefillSteamAuthOptions {
  sessionId: string | null;
  /** The session's current sign-in attempt; a new start ignores endings of this attempt and older ones. */
  sessionLoginAttempt: number | null;
  hubConnection: HubConnection | null;
  onSuccess?: () => void;
  onError?: (message: string) => void;
  serviceId?: string;
}

/**
 * Hook for Steam authentication within a prefill Docker container.
 * Uses SignalR hub methods to handle encrypted credential exchange.
 */
export function usePrefillSteamAuth(options: UsePrefillSteamAuthOptions) {
  const {
    sessionId,
    sessionLoginAttempt,
    hubConnection,
    onSuccess,
    onError,
    serviceId = 'steam'
  } = options;
  const { addNotification } = useNotifications();
  const { notifyError } = useErrorHandler();
  const { notifySuccess } = useNotifySuccess();
  const { t } = useTranslation();

  const [loading, setLoading] = useState(false);
  const [needsTwoFactor, setNeedsTwoFactor] = useState(false);
  const [needsEmailCode, setNeedsEmailCode] = useState(false);
  const [waitingForMobileConfirmation, setWaitingForMobileConfirmation] = useState(false);
  const [useManualCode, setUseManualCode] = useState(false);
  const [pendingChallenge, setPendingChallenge] = useState<CredentialChallenge | null>(null);
  const pendingChallengeRef = useRef<CredentialChallenge | null>(null);
  pendingChallengeRef.current = pendingChallenge;
  const [error, setError] = useState<string | null>(null);
  const deviceConfirmationTimeoutRef = useRef<NodeJS.Timeout | null>(null);
  // Both mutually exclusive waits keep their accepted challenge's deadline across effect reruns.
  const [loginDeadline, setLoginDeadline] = useState<number | null>(null);
  const waitRef = useRef<{ sessionId: string; challengeId: string; deadline: number } | null>(null);
  const loginEpochRef = useRef(0);
  // The daemon's code ask held behind the phone approval until the person opens the code box, and the sign-in
  // (by its login epoch) the code box was opened and a code sent on, so a later ask reads as a refused code.
  const [phoneWaitCode, setPhoneWaitCode] = useState<{
    signIn: number;
    challenge: CredentialChallenge;
  } | null>(null);
  const codeBoxSignInRef = useRef<number | null>(null);
  const codeSentSignInRef = useRef<number | null>(null);
  const authStepRef = useRef<AuthStep | null>(null);
  const authStepCounterRef = useRef(0);
  const retiredChallengeIdsRef = useRef<Set<string>>(new Set());
  // The attempt number on this sign-in's challenges, matched against the session's recorded ending.
  const loginAttemptRef = useRef<number | null>(null);
  const startedAfterAttemptRef = useRef<number | null>(null);
  // Every push and wait answer names the sign-in attempt it belongs to. A dialog with an attempt of its own reads only
  // that one, so an answer with no attempt (a new start's first prompt, which the server stamps only when that start
  // answers) is another sign-in's too. While its start is out it has none yet, and an answer for the attempt the session
  // had when that start went out, or an older one, belongs to the sign-in the start replaced.
  const isOtherAttempt = useCallback((attempt: number | null | undefined): boolean => {
    if (loginAttemptRef.current !== null) return attempt !== loginAttemptRef.current;
    if (attempt === undefined || attempt === null) return false;
    return startedAfterAttemptRef.current !== null && attempt <= startedAfterAttemptRef.current;
  }, []);
  const sessionIdRef = useRef(sessionId);
  sessionIdRef.current = sessionId;

  // SignalR hands back a brand new connection object every time it rebuilds the socket, and the two
  // waits below must not read that as a fresh attempt. While the connection was a dependency of
  // their effects, a reconnect cleared the timer and armed it again from full, so the countdown
  // jumped back to the top and the window stopped being a ceiling at all. The event handlers still
  // list the connection and still re-register on the new one; only the clocks read it through here.
  const hubConnectionRef = useRef(hubConnection);
  useEffect(() => {
    hubConnectionRef.current = hubConnection;
  }, [hubConnection]);

  // Track if we're in device confirmation mode to handle success correctly
  const isWaitingForDeviceConfirmationRef = useRef(false);

  // Device-confirmation challenges are delivered to a subscribed connection twice (once via the
  // session-subscriber broadcast, once via the Clients.All hub mirror the persistent-login modal
  // relies on), so handleCredentialChallenge fires twice for the same challenge. Auto-sending the
  // 'confirm' ack on both drives a second, racy ProvideCredential that clears the pending-challenge
  // the sequential login flow is still waiting on, collapsing the modal. Track which challenge ids
  // we have already acked so the ack is sent at most once per unique challenge.
  const confirmedChallengeIdsRef = useRef<Set<string>>(new Set());
  // The challenge whose failed ack wrote the error on screen, so a later send of it that succeeds
  // clears only that error.
  const confirmationErrorRef = useRef<string | null>(null);

  // Track if we've started authentication (to avoid showing error on initial NotAuthenticated state)
  const hasStartedAuthRef = useRef(false);

  // Form state
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [twoFactorCode, setTwoFactorCode] = useState('');
  const [emailCode, setEmailCode] = useState('');

  // Epic OAuth state
  const [needsAuthorizationCode, setNeedsAuthorizationCode] = useState(false);
  const [authorizationUrl, setAuthorizationUrl] = useState('');
  const [authorizationCode, setAuthorizationCode] = useState('');

  // Xbox device-code state (Microsoft OAuth device flow):
  // the user opens deviceVerificationUri and enters deviceUserCode in their own browser.
  const [needsDeviceCode, setNeedsDeviceCode] = useState(false);
  const [deviceUserCode, setDeviceUserCode] = useState('');
  const [deviceVerificationUri, setDeviceVerificationUri] = useState('');

  // The server's challenge wait ends only on a new challenge or its own timeout, so after a refused
  // password it held the dialog's submit, and with it Cancel and the close button, for up to a minute.
  // Ending a sign-in answers every wait still out with null.
  const releaseWaitsRef = useRef(new Set<() => void>());
  const endSignIn = useCallback(() => {
    loginEpochRef.current += 1;
    for (const release of releaseWaitsRef.current) release();
    releaseWaitsRef.current.clear();
  }, []);

  const waitForChallenge = useCallback(
    (
      connection: HubConnection,
      id: string,
      seconds: number
    ): Promise<CredentialChallenge | null> => {
      let release!: () => void;
      const ended = new Promise<null>((resolve) => {
        release = () => resolve(null);
      });
      releaseWaitsRef.current.add(release);
      return Promise.race([
        connection.invoke<CredentialChallenge | null>('WaitForChallengeAsync', id, seconds),
        ended
      ]).finally(() => releaseWaitsRef.current.delete(release));
    },
    []
  );

  useEffect(() => {
    authStepRef.current = null;
    retiredChallengeIdsRef.current.clear();
    confirmedChallengeIdsRef.current.clear();
    waitRef.current = null;
    setLoginDeadline(null);
    hasStartedAuthRef.current = false;
    loginAttemptRef.current = null;
    startedAfterAttemptRef.current = null;
    setLoading(false);
    setNeedsTwoFactor(false);
    setNeedsEmailCode(false);
    setNeedsAuthorizationCode(false);
    setAuthorizationUrl('');
    pendingChallengeRef.current = null;
    setPendingChallenge(null);
    setWaitingForMobileConfirmation(false);
    setNeedsDeviceCode(false);
    setDeviceUserCode('');
    setDeviceVerificationUri('');
    return () => {
      endSignIn();
      waitRef.current = null;
    };
  }, [sessionId, endSignIn]);

  const beginAuthStep = useCallback((stage: AuthStage): AuthStep | null => {
    if (authStepRef.current) return null;
    const challengeIds = new Set<string>();
    const challenge = pendingChallengeRef.current;
    if (challenge && getAuthStage(challenge.credentialType) === stage) {
      challengeIds.add(challenge.challengeId);
    }
    const step: AuthStep = {
      actionId: ++authStepCounterRef.current,
      stage,
      challengeIds
    };
    authStepRef.current = step;
    // The last failure stays on screen until this step is answered (handleChallengeType, the
    // sign-in's end, or the step's own failure).
    setLoading(true);
    return step;
  }, []);

  const finishAuthStep = useCallback((actionId?: number): boolean => {
    const step = authStepRef.current;
    if (!step || (actionId !== undefined && step.actionId !== actionId)) return false;
    for (const challengeId of step.challengeIds) {
      retiredChallengeIdsRef.current.add(challengeId);
    }
    authStepRef.current = null;
    return true;
  }, []);

  const ownsAuthStep = useCallback(
    (step: AuthStep, challengeId?: string): boolean =>
      authStepRef.current?.actionId === step.actionId &&
      (challengeId === undefined || pendingChallengeRef.current?.challengeId === challengeId),
    []
  );

  // Helper to set state based on challenge type
  const handleChallengeType = useCallback(
    (challenge: CredentialChallenge) => {
      if (!sessionId || sessionIdRef.current !== sessionId || !hasStartedAuthRef.current)
        return false;
      const stage = getAuthStage(challenge.credentialType);
      if (retiredChallengeIdsRef.current.has(challenge.challengeId)) return false;
      const expiry = Date.parse(challenge.expiresAt);
      if (!stage || !Number.isFinite(expiry)) {
        finishAuthStep();
        confirmationErrorRef.current = null;
        setError(t('prefill.auth.errors.noChallenge'));
        setLoading(false);
        return false;
      }
      // A code ask beside the phone approval is that wait until the person opens the code box.
      const phoneWait =
        challenge.credentialType === 'device-confirmation' ||
        (challenge.duringPhoneApproval === true &&
          codeBoxSignInRef.current !== loginEpochRef.current);
      if (challenge.duringPhoneApproval) {
        const signIn = loginEpochRef.current;
        if (codeBoxSignInRef.current !== signIn) {
          // The phone approval keeps waiting; the code is offered beside it.
          setPhoneWaitCode({ signIn, challenge });
          // With no wait shown (a reopened window), the ask is all the server still holds of it, so it is shown below.
          if (isWaitingForDeviceConfirmationRef.current) return true;
        }
        if (codeSentSignInRef.current === signIn) {
          // Asked again after a code went in: Steam refused that code.
          codeSentSignInRef.current = null;
          finishAuthStep();
          setTwoFactorCode('');
          setError(t('modals.steamAuth.errors.codeRejected'));
        }
      }
      const submitted = authStepRef.current;
      const sameStage = submitted?.stage === stage;
      const sameVisibleStage = getAuthStage(pendingChallengeRef.current?.credentialType) === stage;
      // A new ask answers the submitted step: a new stage, or the same stage asked again with a new
      // challenge (a re-push of the one the step holds is not an answer). The username and password
      // asks are two parts of one credentials submit, whose answer comes after both.
      if (
        submitted &&
        stage !== 'credentials' &&
        (!sameStage || !submitted.challengeIds.has(challenge.challengeId))
      )
        setError(null);
      if (submitted && sameStage) {
        submitted.challengeIds.add(challenge.challengeId);
      } else if (submitted) {
        finishAuthStep(submitted.actionId);
      }
      const waiting = phoneWait || challenge.credentialType === 'device-code';
      if (waiting) {
        const current = waitRef.current;
        const duration = phoneWait
          ? STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS
          : loginAttemptTimeoutMs(serviceId);
        const deadline =
          current?.sessionId === sessionId && (sameStage || sameVisibleStage)
            ? Math.min(current.deadline, expiry)
            : Math.min(Date.now() + duration, expiry);
        waitRef.current = { sessionId, challengeId: challenge.challengeId, deadline };
        setLoginDeadline(deadline);
      } else {
        if (expiry <= Date.now()) {
          finishAuthStep();
          confirmationErrorRef.current = null;
          setError(t('prefill.auth.errors.noChallenge'));
          setLoading(false);
          return false;
        }
        const current = waitRef.current;
        waitRef.current = {
          sessionId,
          challengeId: challenge.challengeId,
          deadline:
            current?.sessionId === sessionId && (sameStage || sameVisibleStage)
              ? Math.min(current.deadline, expiry)
              : expiry
        };
        setLoginDeadline(null);
      }
      pendingChallengeRef.current = challenge;
      loginAttemptRef.current = challenge.loginAttempt ?? null;
      setPendingChallenge(challenge);
      setNeedsDeviceCode(false);
      switch (phoneWait ? 'device-confirmation' : challenge.credentialType) {
        case 'password':
          setNeedsTwoFactor(false);
          setNeedsEmailCode(false);
          setNeedsAuthorizationCode(false);
          setWaitingForMobileConfirmation(false);
          isWaitingForDeviceConfirmationRef.current = false;
          break;
        case '2fa':
          setNeedsTwoFactor(true);
          setNeedsEmailCode(false);
          setNeedsAuthorizationCode(false);
          setWaitingForMobileConfirmation(false);
          isWaitingForDeviceConfirmationRef.current = false;
          break;
        case 'steamguard':
          setNeedsEmailCode(true);
          setNeedsTwoFactor(false);
          setNeedsAuthorizationCode(false);
          setWaitingForMobileConfirmation(false);
          isWaitingForDeviceConfirmationRef.current = false;
          break;
        case 'authorization-url':
          setNeedsAuthorizationCode(true);
          setAuthorizationUrl(challenge.authUrl ?? '');
          setNeedsTwoFactor(false);
          setNeedsEmailCode(false);
          setWaitingForMobileConfirmation(false);
          isWaitingForDeviceConfirmationRef.current = false;
          break;
        case 'device-confirmation':
          setWaitingForMobileConfirmation(true);
          setNeedsTwoFactor(false);
          setNeedsEmailCode(false);
          setNeedsAuthorizationCode(false);
          isWaitingForDeviceConfirmationRef.current = true;
          break;
        case 'device-code':
          // Microsoft OAuth device flow (Xbox): show the user code + verification URL and
          // wait for AuthStateChanged once the user approves in their own browser.
          setNeedsDeviceCode(true);
          setDeviceUserCode(challenge.userCode ?? '');
          setDeviceVerificationUri(challenge.verificationUri ?? challenge.authUrl ?? '');
          setNeedsTwoFactor(false);
          setNeedsEmailCode(false);
          setNeedsAuthorizationCode(false);
          setWaitingForMobileConfirmation(false);
          isWaitingForDeviceConfirmationRef.current = true;
          break;
      }
      setLoading(Boolean(authStepRef.current));
      return true;
    },
    [finishAuthStep, sessionId, serviceId, t]
  );

  // Listen for AuthStateChanged - this is the reliable way to know when login succeeds
  useEffect(() => {
    if (!hubConnection || !sessionId) return;

    const handleAuthStateChanged = ({
      sessionId: payloadSessionId,
      authState,
      loginAttempt
    }: {
      sessionId: string;
      authState: string;
      loginAttempt: number;
    }) => {
      if (payloadSessionId !== sessionId) return;

      if (authState === 'Authenticated') {
        if (!hasStartedAuthRef.current) return;
        endSignIn();
        finishAuthStep();
        retiredChallengeIdsRef.current.clear();
        waitRef.current = null;
        setLoginDeadline(null);
        setPendingChallenge(null);
        // Login succeeded - clear any pending timeouts and notify success
        if (deviceConfirmationTimeoutRef.current) {
          clearTimeout(deviceConfirmationTimeoutRef.current);
          deviceConfirmationTimeoutRef.current = null;
        }
        isWaitingForDeviceConfirmationRef.current = false;
        setWaitingForMobileConfirmation(false);
        setNeedsDeviceCode(false);
        setError(null);
        setLoading(false);

        // Note: PrefillPanel's handleAuthStateChanged handles the log entry,
        // so we don't add a notification here to avoid duplicates
        hasStartedAuthRef.current = false;
        loginAttemptRef.current = null;
        onSuccess?.();
      } else if (authState === 'NotAuthenticated') {
        if (isOtherAttempt(loginAttempt)) return;
        // A dialog with no sign-in of its own keeps what the person typed when another tab's sign-in ends.
        if (!hasStartedAuthRef.current && loginAttemptRef.current === null) return;
        endSignIn();
        finishAuthStep();
        retiredChallengeIdsRef.current.clear();
        waitRef.current = null;
        setLoginDeadline(null);
        // Login failed - clear any pending timeouts and reset state
        if (deviceConfirmationTimeoutRef.current) {
          clearTimeout(deviceConfirmationTimeoutRef.current);
          deviceConfirmationTimeoutRef.current = null;
        }

        // Only show error if we were actively trying to authenticate
        const wasAuthenticating = hasStartedAuthRef.current;

        isWaitingForDeviceConfirmationRef.current = false;
        setWaitingForMobileConfirmation(false);
        setNeedsDeviceCode(false);
        setNeedsTwoFactor(false);
        setNeedsEmailCode(false);
        setNeedsAuthorizationCode(false);
        // The password the daemon just refused must not stay in the box. This is the commonest way
        // a sign-in ends badly, and leaving the wrong one sitting there invites a second submit of
        // the same thing.
        setPassword('');
        setLoading(false);
        setPendingChallenge(null);

        if (wasAuthenticating) {
          // This is the sentence a person reads when the daemon or Steam ends the attempt before
          // our own clock does, which is the usual way a phone approval ends, so it is the one
          // that most needs to arrive in their own language. It stays in the dialog: the server's
          // run card is the one notice for the failure.
          const refused = t('prefill.auth.signInRefused');
          setError(refused);
          onError?.('Authentication failed');
        }
        hasStartedAuthRef.current = false;
        loginAttemptRef.current = null;
      }
    };

    // A reconnect gap or a hidden tab can miss that event. Every resubscribe answers with the session, which keeps how
    // its last sign-in ended, so a sign-in still waiting here ends on its own attempt's ending the same way. A wait this
    // dialog's own deadline ended is replaced only by that same attempt's success.
    const handleSessionSubscribed = ({
      id,
      loginEnding
    }: {
      id: string;
      loginEnding?: PrefillLoginEnding;
    }) => {
      if (id !== sessionId || !loginEnding || loginEnding.loginAttempt !== loginAttemptRef.current)
        return;
      if (!hasStartedAuthRef.current) {
        if (loginEnding.status !== 'completed') return;
        hasStartedAuthRef.current = true;
        setError(null);
      }
      handleAuthStateChanged({
        sessionId: id,
        authState: loginEnding.status === 'completed' ? 'Authenticated' : 'NotAuthenticated',
        loginAttempt: loginEnding.loginAttempt
      });
      // An ending other than a refusal (the app stopped it, a timeout, a lost daemon) shows its own reason.
      if (loginEnding.status !== 'completed') setError(t(loginEnding.stageKey));
    };

    const eventName = getEventName('AuthStateChanged', serviceId);
    const subscribedName = getEventName('SessionSubscribed', serviceId);
    hubConnection.on(eventName, handleAuthStateChanged);
    hubConnection.on(subscribedName, handleSessionSubscribed);

    return () => {
      hubConnection.off(eventName, handleAuthStateChanged);
      hubConnection.off(subscribedName, handleSessionSubscribed);
    };
  }, [
    hubConnection,
    sessionId,
    onSuccess,
    onError,
    serviceId,
    endSignIn,
    finishAuthStep,
    isOtherAttempt,
    t
  ]);

  // Listen for credential challenges from the daemon
  useEffect(() => {
    if (!hubConnection || !sessionId) return;

    const handleCredentialChallenge = async ({
      sessionId: payloadSessionId,
      challenge
    }: {
      sessionId: string;
      challenge: CredentialChallenge;
    }) => {
      if (payloadSessionId !== sessionId || isOtherAttempt(challenge.loginAttempt)) return;

      if (!handleChallengeType(challenge)) return;

      if (
        challenge.credentialType === 'device-confirmation' &&
        !confirmedChallengeIdsRef.current.has(challenge.challengeId)
      ) {
        confirmedChallengeIdsRef.current.add(challenge.challengeId);
        const confirmationStep = beginAuthStep('phone-approval');
        const epoch = loginEpochRef.current;
        await new Promise((resolve) => setTimeout(resolve, 300));
        if (
          epoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          waitRef.current?.challengeId !== challenge.challengeId ||
          (confirmationStep && !ownsAuthStep(confirmationStep, challenge.challengeId))
        )
          return;
        try {
          await hubConnectionRef.current?.invoke(
            'ProvideCredentialAsync',
            sessionId,
            challenge,
            'confirm'
          );
          // The resent approval reached the daemon and the wait goes on.
          if (
            confirmationErrorRef.current === challenge.challengeId &&
            waitRef.current?.challengeId === challenge.challengeId
          ) {
            confirmationErrorRef.current = null;
            setError(null);
          }
        } catch (err) {
          // Freed so the next push of this challenge sends it again.
          confirmedChallengeIdsRef.current.delete(challenge.challengeId);
          notifyError('Failed to send device confirmation acknowledgment', err, {
            silent: true,
            logLabel: 'usePrefillSteamAuth device confirmation ack'
          });
          if (waitRef.current?.challengeId === challenge.challengeId) {
            confirmationErrorRef.current = challenge.challengeId;
            setError(t('prefill.auth.errors.confirmationSendFailed'));
          }
        }
        if (epoch !== loginEpochRef.current || sessionIdRef.current !== sessionId) return;
      }
    };

    const eventName = getEventName('CredentialChallenge', serviceId);
    hubConnection.on(eventName, handleCredentialChallenge);

    return () => {
      hubConnection.off(eventName, handleCredentialChallenge);
    };
  }, [
    beginAuthStep,
    handleChallengeType,
    hubConnection,
    isOtherAttempt,
    notifyError,
    ownsAuthStep,
    serviceId,
    sessionId,
    t
  ]);

  // Timeout for device confirmation - cancel daemon login and reset state
  useEffect(() => {
    if (waitingForMobileConfirmation && sessionId && loginDeadline !== null) {
      const epoch = loginEpochRef.current;
      const challengeId = waitRef.current?.challengeId;
      const handle = setTimeout(
        async () => {
          if (
            epoch !== loginEpochRef.current ||
            sessionIdRef.current !== sessionId ||
            waitRef.current?.challengeId !== challengeId
          )
            return;
          // Names its own attempt, so a dialog another tab's newer sign-in replaced never ends that sign-in.
          const attempt = loginAttemptRef.current;
          // End the browser attempt before awaiting cancellation so retries cannot be overwritten.
          endSignIn();
          finishAuthStep();
          retiredChallengeIdsRef.current.clear();
          waitRef.current = null;
          setLoginDeadline(null);
          // Land back on the sign-in form with the account name still typed in, so trying again is
          // one password away.
          setPassword('');
          setTwoFactorCode('');
          setEmailCode('');
          setNeedsTwoFactor(false);
          setNeedsEmailCode(false);
          setWaitingForMobileConfirmation(false);
          setUseManualCode(false);
          setLoading(false);
          pendingChallengeRef.current = null;
          setPendingChallenge(null);
          isWaitingForDeviceConfirmationRef.current = false;
          hasStartedAuthRef.current = false;

          // Said in the modal, not in a card behind it. The card version of this lasted five seconds
          // (AUTO_DISMISS_DELAY_MS) under a modal that was closing in the same tick, so the wait
          // appeared to end for no reason at all. The modal now stays open holding the reason.
          setError(t('prefill.auth.approvalTimedOut'));
          try {
            await hubConnectionRef.current?.invoke('CancelLoginAttemptAsync', sessionId, attempt);
          } catch (err) {
            // The modal already holds the timeout reason; transport cancellation is best effort.
            notifyError('Failed to cancel login on daemon', err, {
              silent: true,
              logLabel: 'usePrefillSteamAuth device confirmation timeout cancel'
            });
          }
        },
        Math.max(0, loginDeadline - Date.now())
      );
      deviceConfirmationTimeoutRef.current = handle;

      return () => {
        clearTimeout(handle);
        if (deviceConfirmationTimeoutRef.current === handle) {
          deviceConfirmationTimeoutRef.current = null;
        }
      };
    }
  }, [
    waitingForMobileConfirmation,
    sessionId,
    pendingChallenge?.challengeId,
    loginDeadline,
    notifyError,
    endSignIn,
    finishAuthStep,
    t
  ]);

  // Timeout for the Xbox device-code flow. Unlike Steam's device-confirmation, Xbox sets
  // `needsDeviceCode` (and leaves `waitingForMobileConfirmation` false), so the effect above never
  // fires for it. Without this, an unapproved device code would poll the daemon forever. The window
  // is the manager's own, and it is the only real one here: the expiry Microsoft puts on the device
  // code stays inside the daemon's polling loop and is never sent, while the expiry the challenge
  // does carry is a placeholder a full day out, wide enough that reading it would promise the
  // person far longer than the sign-in actually gets. The Configure card counts the same window
  // down for the same code, so both Xbox surfaces now show one number. Reuses the shared timeout
  // ref (device-code and device-confirmation are mutually exclusive), so the AuthStateChanged /
  // cancel / reset paths already clear it on success or teardown.
  useEffect(() => {
    if (!needsDeviceCode || !sessionId || loginDeadline === null) return;
    const generation = loginEpochRef.current;
    const challengeId = waitRef.current?.challengeId;
    const handle = setTimeout(
      async () => {
        if (
          generation !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          waitRef.current?.challengeId !== challengeId
        )
          return;
        const attempt = loginAttemptRef.current;
        endSignIn();
        finishAuthStep();
        retiredChallengeIdsRef.current.clear();
        waitRef.current = null;
        setLoginDeadline(null);
        setNeedsDeviceCode(false);
        setDeviceUserCode('');
        setDeviceVerificationUri('');
        setLoading(false);
        pendingChallengeRef.current = null;
        setPendingChallenge(null);
        isWaitingForDeviceConfirmationRef.current = false;
        hasStartedAuthRef.current = false;

        // Same reason as the mobile-approval wait above: the modal keeps the explanation instead of
        // closing on a card that is gone five seconds later.
        setError(t('prefill.auth.deviceCodeExpired'));
        try {
          await hubConnectionRef.current?.invoke('CancelLoginAttemptAsync', sessionId, attempt);
        } catch (err) {
          // The modal already holds the timeout reason; transport cancellation is best effort.
          notifyError('Failed to cancel Xbox device-code login on daemon', err, {
            silent: true,
            logLabel: 'usePrefillSteamAuth Xbox device-code timeout cancel'
          });
        }
      },
      Math.max(0, loginDeadline - Date.now())
    );
    deviceConfirmationTimeoutRef.current = handle;

    return () => {
      clearTimeout(handle);
      if (deviceConfirmationTimeoutRef.current === handle) {
        deviceConfirmationTimeoutRef.current = null;
      }
    };
  }, [
    needsDeviceCode,
    sessionId,
    pendingChallenge?.challengeId,
    loginDeadline,
    notifyError,
    endSignIn,
    finishAuthStep,
    t
  ]);

  useEffect(() => {
    const step = authStepRef.current;
    const challenge = pendingChallenge;
    const deadline = waitRef.current?.deadline;
    if (
      !step ||
      !challenge ||
      deadline === undefined ||
      step.stage === 'phone-approval' ||
      step.stage === 'device-code' ||
      step.stage === 'start'
    )
      return;

    const actionId = step.actionId;
    const epoch = loginEpochRef.current;
    const handle = setTimeout(
      async () => {
        if (
          epoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          authStepRef.current?.actionId !== actionId ||
          waitRef.current?.deadline !== deadline
        )
          return;
        const attempt = loginAttemptRef.current;
        endSignIn();
        finishAuthStep(actionId);
        retiredChallengeIdsRef.current.clear();
        waitRef.current = null;
        setNeedsTwoFactor(false);
        setNeedsEmailCode(false);
        setNeedsAuthorizationCode(false);
        setLoading(false);
        pendingChallengeRef.current = null;
        setPendingChallenge(null);
        hasStartedAuthRef.current = false;
        setError(t('prefill.auth.errors.noChallenge'));
        try {
          await hubConnectionRef.current?.invoke('CancelLoginAttemptAsync', sessionId, attempt);
        } catch (err) {
          notifyError('Failed to cancel expired login on daemon', err, {
            silent: true,
            logLabel: 'usePrefillSteamAuth challenge expiry cancel'
          });
        }
      },
      Math.max(0, deadline - Date.now())
    );
    deviceConfirmationTimeoutRef.current = handle;
    return () => {
      clearTimeout(handle);
      if (deviceConfirmationTimeoutRef.current === handle) {
        deviceConfirmationTimeoutRef.current = null;
      }
    };
  }, [endSignIn, finishAuthStep, notifyError, pendingChallenge, sessionId, t]);

  const cancelPendingRequest = useCallback(() => {
    endSignIn();
    finishAuthStep();
    retiredChallengeIdsRef.current.clear();
    waitRef.current = null;
    setLoginDeadline(null);
    hasStartedAuthRef.current = false;
    loginAttemptRef.current = null;
    setLoading(false);
    setWaitingForMobileConfirmation(false);
    setNeedsAuthorizationCode(false);
    setNeedsDeviceCode(false);
    setDeviceUserCode('');
    setDeviceVerificationUri('');
    isWaitingForDeviceConfirmationRef.current = false;
    pendingChallengeRef.current = null;
    setPendingChallenge(null);
    if (deviceConfirmationTimeoutRef.current) {
      clearTimeout(deviceConfirmationTimeoutRef.current);
      deviceConfirmationTimeoutRef.current = null;
    }
  }, [endSignIn, finishAuthStep]);

  const resetAuthForm = useCallback(() => {
    endSignIn();
    finishAuthStep();
    retiredChallengeIdsRef.current.clear();
    waitRef.current = null;
    setLoginDeadline(null);
    hasStartedAuthRef.current = false;
    loginAttemptRef.current = null;
    setError(null);
    // The account name survives, the same as it does on the other two login surfaces and in the
    // approval-timeout handler above. Every path that lands here, a refused password, a timeout, a
    // cancel, a close, leaves the person wanting the same account again, and retyping it is pure
    // friction. The password does not survive: it has to be entered again anyway.
    setPassword('');
    setTwoFactorCode('');
    setEmailCode('');
    setAuthorizationCode('');
    setAuthorizationUrl('');
    setNeedsTwoFactor(false);
    setNeedsEmailCode(false);
    setNeedsAuthorizationCode(false);
    setWaitingForMobileConfirmation(false);
    setNeedsDeviceCode(false);
    setDeviceUserCode('');
    setDeviceVerificationUri('');
    setUseManualCode(false);
    setLoading(false);
    pendingChallengeRef.current = null;
    setPendingChallenge(null);
    isWaitingForDeviceConfirmationRef.current = false;
    confirmedChallengeIdsRef.current.clear();
    if (deviceConfirmationTimeoutRef.current) {
      clearTimeout(deviceConfirmationTimeoutRef.current);
      deviceConfirmationTimeoutRef.current = null;
    }
  }, [endSignIn, finishAuthStep]);

  const handleAuthenticate = useCallback(async (): Promise<boolean> => {
    const attemptEpoch = loginEpochRef.current;
    if (!sessionId || !hubConnection) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('prefill.auth.errors.noActiveSession'),
        details: { notificationType: 'error' }
      });
      return false;
    }

    // Handle 2FA code
    if (needsTwoFactor && pendingChallenge) {
      if (!twoFactorCode.trim()) {
        addNotification({
          type: 'generic',
          status: 'failed',
          message: t('prefill.auth.errors.twoFactorRequired'),
          details: { notificationType: 'error' }
        });
        return false;
      }
      const step = beginAuthStep('two-factor');
      if (!step) return false;

      try {
        // Marked before the send, so an ask for the code that lands while it is on its way reads
        // as a refusal of this code. A send that fails sent no code, so it takes its mark back;
        // a failure of the wait after it leaves the mark, since the code had reached Steam.
        if (codeBoxSignInRef.current === attemptEpoch) codeSentSignInRef.current = attemptEpoch;
        try {
          await hubConnection.invoke(
            'ProvideCredentialAsync',
            sessionId,
            pendingChallenge,
            twoFactorCode
          );
        } catch (sendError) {
          if (codeSentSignInRef.current === attemptEpoch) codeSentSignInRef.current = null;
          throw sendError;
        }
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step, pendingChallenge.challengeId)
        )
          return false;
        notifySuccess(t('prefill.auth.status.twoFactorSent'));

        // Wait for next challenge or success
        // AuthStateChanged will trigger onSuccess if login succeeds
        const nextChallenge = await waitForChallenge(hubConnection, sessionId, 30);
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        // A wait answers with whatever prompt the session holds, which can belong to a sign-in another tab started.
        if (nextChallenge && !isOtherAttempt(nextChallenge.loginAttempt)) {
          if (!handleChallengeType(nextChallenge)) return false;
        }
        return false;
      } catch (err) {
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        finishAuthStep(step.actionId);
        console.error('Sign-in step failed:', err);
        const errorMessage = t('prefill.auth.errors.signInStepFailed');
        setError(errorMessage);
        onError?.(errorMessage);
        setLoading(false);
        return false;
      }
    }

    // Handle email verification code
    if (needsEmailCode && pendingChallenge) {
      if (!emailCode.trim()) {
        addNotification({
          type: 'generic',
          status: 'failed',
          message: t('prefill.auth.errors.emailCodeRequired'),
          details: { notificationType: 'error' }
        });
        return false;
      }
      const step = beginAuthStep('email-code');
      if (!step) return false;

      try {
        await hubConnection.invoke(
          'ProvideCredentialAsync',
          sessionId,
          pendingChallenge,
          emailCode
        );
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step, pendingChallenge.challengeId)
        )
          return false;
        notifySuccess(t('prefill.auth.status.emailCodeSent'));

        // Wait for next challenge or success
        const nextChallenge = await waitForChallenge(hubConnection, sessionId, 30);
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        if (nextChallenge && !isOtherAttempt(nextChallenge.loginAttempt)) {
          if (!handleChallengeType(nextChallenge)) return false;
        }
        return false;
      } catch (err) {
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        finishAuthStep(step.actionId);
        console.error('Sign-in step failed:', err);
        const errorMessage = t('prefill.auth.errors.signInStepFailed');
        setError(errorMessage);
        onError?.(errorMessage);
        setLoading(false);
        return false;
      }
    }

    // Handle Epic authorization code submission
    if (needsAuthorizationCode && pendingChallenge) {
      if (!authorizationCode.trim()) {
        addNotification({
          type: 'generic',
          status: 'failed',
          message: t('prefill.auth.errors.epicAuthCodeRequired'),
          details: { notificationType: 'error' }
        });
        return false;
      }
      const step = beginAuthStep('authorization-code');
      if (!step) return false;

      try {
        await hubConnection.invoke(
          'ProvideCredentialAsync',
          sessionId,
          pendingChallenge,
          authorizationCode
        );
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step, pendingChallenge.challengeId)
        )
          return false;
        notifySuccess(t('prefill.auth.status.authCodeSent'));

        // Don't call WaitForChallenge here - rely on events instead.
        // The daemon will either:
        //   1. Send AuthStateChanged -> "Authenticated" (handled by useEffect above)
        //   2. Send a new CredentialChallenge -> authorization-url if code was rejected
        //      (handled by handleCredentialChallenge event handler which shows error)
        // This mirrors the device-confirmation pattern which already works correctly.
        // Return false so the modal stays open while we wait for the event
        return false;
      } catch (err) {
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        finishAuthStep(step.actionId);
        console.error('Sign-in step failed:', err);
        const errorMessage = t('prefill.auth.errors.signInStepFailed');
        setError(errorMessage);
        onError?.(errorMessage);
        setLoading(false);
        return false;
      }
    }

    // Epic OAuth: start login to get authorization URL challenge
    if (serviceId === 'epic' && !needsAuthorizationCode) {
      const step = beginAuthStep('start');
      if (!step) return false;
      hasStartedAuthRef.current = true;
      // A new sign-in has no attempt number until its first challenge, so an older attempt's ending on the session never ends it.
      loginAttemptRef.current = null;
      startedAfterAttemptRef.current = sessionLoginAttempt;

      try {
        const challenge = await startLogin(hubConnection, sessionId, t);
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;

        if (challenge && challenge.credentialType === 'authorization-url') {
          handleChallengeType(challenge);
          return false; // Modal stays open, waiting for code
        }

        if (!challenge) {
          // No challenge - might already be logged in, or challenge comes via event
          // Wait briefly for a challenge event
          const eventChallenge = await waitForChallenge(hubConnection, sessionId, 10);
          if (
            attemptEpoch !== loginEpochRef.current ||
            sessionIdRef.current !== sessionId ||
            !ownsAuthStep(step)
          )
            return false;
          if (
            eventChallenge &&
            eventChallenge.credentialType === 'authorization-url' &&
            !isOtherAttempt(eventChallenge.loginAttempt)
          ) {
            handleChallengeType(eventChallenge);
            return false;
          }
          return false;
        }

        // Handle other challenge types
        if (!handleChallengeType(challenge)) return false;
        return false;
      } catch (err) {
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        finishAuthStep(step.actionId);
        if (!(err instanceof SignInRefusal)) {
          console.error('Sign-in step failed:', err);
        }
        const errorMessage =
          err instanceof SignInRefusal ? err.message : t('prefill.auth.errors.signInStepFailed');
        setError(errorMessage);
        onError?.(errorMessage);
        setLoading(false);
        return false;
      }
    }

    // Xbox: Microsoft OAuth device flow - start login to get the device-code challenge.
    // No password ever enters the container; the user approves in their own browser.
    if (serviceId === 'xbox') {
      const step = beginAuthStep('start');
      if (!step) return false;
      hasStartedAuthRef.current = true;
      loginAttemptRef.current = null;
      startedAfterAttemptRef.current = sessionLoginAttempt;

      try {
        const challenge = await startLogin(hubConnection, sessionId, t);
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;

        if (challenge && challenge.credentialType === 'device-code') {
          if (!handleChallengeType(challenge)) return false;
          return false; // Modal stays open while the user approves in their browser
        }

        if (!challenge) {
          // Challenge may arrive via event shortly after StartLogin.
          const eventChallenge = await waitForChallenge(hubConnection, sessionId, 10);
          if (
            attemptEpoch !== loginEpochRef.current ||
            sessionIdRef.current !== sessionId ||
            !ownsAuthStep(step)
          )
            return false;
          if (
            eventChallenge &&
            eventChallenge.credentialType === 'device-code' &&
            !isOtherAttempt(eventChallenge.loginAttempt)
          ) {
            if (!handleChallengeType(eventChallenge)) return false;
            return false;
          }
          return false;
        }

        // Unexpected challenge type - surface it via the generic handler.
        if (!handleChallengeType(challenge)) return false;
        return false;
      } catch (err) {
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        finishAuthStep(step.actionId);
        if (!(err instanceof SignInRefusal)) {
          console.error('Sign-in step failed:', err);
        }
        const errorMessage =
          err instanceof SignInRefusal ? err.message : t('prefill.auth.errors.signInStepFailed');
        setError(errorMessage);
        onError?.(errorMessage);
        setLoading(false);
        return false;
      }
    }

    // Steam: Initial login - start the login process
    if (!username.trim() || !password.trim()) {
      addNotification({
        type: 'generic',
        status: 'failed',
        message: t('prefill.auth.errors.credentialsRequired'),
        details: { notificationType: 'error' }
      });
      return false;
    }

    const step = beginAuthStep('credentials');
    if (!step) return false;
    hasStartedAuthRef.current = true;
    loginAttemptRef.current = null;
    startedAfterAttemptRef.current = sessionLoginAttempt;

    try {
      // Start login to get initial challenge (username)
      const challenge = await startLogin(hubConnection, sessionId, t);
      if (
        attemptEpoch !== loginEpochRef.current ||
        sessionIdRef.current !== sessionId ||
        !ownsAuthStep(step)
      )
        return false;

      if (!challenge) {
        throw new SignInRefusal(t('prefill.auth.errors.noChallenge'));
      }

      if (!handleChallengeType(challenge)) return false;

      // Daemon flow: username -> password -> (optional 2FA/steamguard/device-confirmation)
      if (challenge.credentialType === 'username') {
        if (!ownsAuthStep(step, challenge.challengeId)) return false;
        // Send username
        await hubConnection.invoke('ProvideCredentialAsync', sessionId, challenge, username);
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;

        // Wait for password challenge
        const passChallenge = await waitForChallenge(hubConnection, sessionId, 30);
        if (
          attemptEpoch !== loginEpochRef.current ||
          sessionIdRef.current !== sessionId ||
          !ownsAuthStep(step)
        )
          return false;
        if (!passChallenge || isOtherAttempt(passChallenge.loginAttempt)) {
          throw new SignInRefusal(t('prefill.auth.errors.noPasswordChallenge'));
        }

        if (!handleChallengeType(passChallenge)) return false;
        if (passChallenge.credentialType === 'password') {
          if (!ownsAuthStep(step, passChallenge.challengeId)) return false;
          // Send password
          await hubConnection.invoke('ProvideCredentialAsync', sessionId, passChallenge, password);
          if (
            attemptEpoch !== loginEpochRef.current ||
            sessionIdRef.current !== sessionId ||
            !ownsAuthStep(step)
          )
            return false;

          notifySuccess(t('prefill.auth.status.credentialsSent'));

          // Wait for next challenge (2FA, steamguard, device-confirmation) or success
          const nextChallenge = await waitForChallenge(hubConnection, sessionId, 60);
          if (
            attemptEpoch !== loginEpochRef.current ||
            sessionIdRef.current !== sessionId ||
            !ownsAuthStep(step)
          )
            return false;
          if (nextChallenge && !isOtherAttempt(nextChallenge.loginAttempt)) {
            if (!handleChallengeType(nextChallenge)) return false;
          }
          return false;
        } else {
          return false; // Need more input
        }
      } else {
        return false; // Need more input
      }

      // Reached when the post-password WaitForChallenge returned a challenge that is NOT
      // device-confirmation - most commonly a STALE 'password' challenge re-served from the
      // manager's pending-challenge cache in the moment right before the real device-confirmation
      // challenge arrives (confirmed via diagnostic logging: "WaitForChallenge returned password"
      // then the modal closed). This is NOT a successful login: returning true here made the modal's
      // submit handler call onClose(), so the "Waiting for Confirmation" screen never appeared even
      // though its state (waitingForMobileConfirmation) was set moments later. Keep the modal open
      // and let the real challenge event (device-confirmation / 2FA / Steam Guard) or the
      // authoritative AuthStateChanged: Authenticated event drive what happens next.
      return false;
    } catch (err) {
      if (
        attemptEpoch !== loginEpochRef.current ||
        sessionIdRef.current !== sessionId ||
        !ownsAuthStep(step)
      )
        return false;
      finishAuthStep(step.actionId);
      if (!(err instanceof SignInRefusal)) {
        console.error('Sign-in step failed:', err);
      }
      const errorMessage =
        err instanceof SignInRefusal ? err.message : t('prefill.auth.errors.signInStepFailed');
      setError(errorMessage);
      onError?.(errorMessage);
      setLoading(false);
      return false;
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [
    sessionId,
    sessionLoginAttempt,
    hubConnection,
    username,
    password,
    twoFactorCode,
    emailCode,
    authorizationCode,
    needsTwoFactor,
    needsEmailCode,
    needsAuthorizationCode,
    pendingChallenge,
    addNotification,
    notifySuccess,
    resetAuthForm,
    onSuccess,
    onError,
    serviceId,
    handleChallengeType,
    isOtherAttempt,
    beginAuthStep,
    finishAuthStep,
    ownsAuthStep,
    waitForChallenge
  ]);

  /**
   * Call this when terminal output indicates 2FA is needed
   */
  const trigger2FAPrompt = useCallback(() => {
    setNeedsTwoFactor(true);
    setNeedsEmailCode(false);
  }, []);

  /**
   * Call this when terminal output indicates email code is needed
   */
  const triggerEmailPrompt = useCallback(() => {
    setNeedsEmailCode(true);
    setNeedsTwoFactor(false);
  }, []);

  const state: SteamLoginFlowState = {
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
    needsAuthorizationCode,
    authorizationUrl,
    authorizationCode,
    needsDeviceCode,
    deviceUserCode,
    deviceVerificationUri
  };

  // The code ask held for this sign-in while its phone approval still shows.
  const heldCode =
    waitingForMobileConfirmation && phoneWaitCode?.signIn === loginEpochRef.current
      ? phoneWaitCode.challenge
      : null;

  // Opens the code box on the held ask; the daemon keeps waiting for the phone approval meanwhile.
  const switchToManualCode = () => {
    if (!heldCode) return;
    codeBoxSignInRef.current = loginEpochRef.current;
    setPhoneWaitCode(null);
    isWaitingForDeviceConfirmationRef.current = false;
    handleChallengeType(heldCode);
  };

  const actions: SteamAuthActions = {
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
    ...(heldCode ? { switchToManualCode } : {})
  };

  return {
    state,
    actions,
    loginDeadline,
    // The person's Cancel names this attempt once a prompt gave it one.
    loginAttemptRef,
    trigger2FAPrompt,
    triggerEmailPrompt
  };
}
