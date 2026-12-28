// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useSyncExternalStore } from 'react';
import ApiService from '@services/api.service';
import type {
  LoginKey,
  PersistentIntegrationLoginAvailability
} from '@components/features/prefill/persistentPrefillTypes';
import { splitLoginKey } from '@components/features/prefill/persistentPrefillConstants';
import { getAuthStage, type AuthStage, type AuthStep } from '@hooks/authStage';
import {
  loginAttemptTimeoutMs,
  STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS
} from '@hooks/loginAttemptTimeout';
import {
  endPassingRefusal,
  LOGIN_IN_USE_REASONS,
  type SignInFailure
} from '@hooks/useEndedAttemptAccess';
import { sessionStore } from '@utils/storage';
import type { TFunction } from 'i18next';
import type { CredentialChallenge, PrefillLoginEnding } from '@/types';
import { isRecord } from './typeGuards';

/**
 * Login-flow state for the persistent-container auth flows (Steam/Epic/Xbox), keyed by service
 * and held OUTSIDE the modal component tree. Reopening the config modal (or a PersistentLoginHost
 * remount from container-list churn) no longer loses an in-progress login: this module-level store
 * is the single source of truth for the UI, and `reconcilePersistentLoginFromServer` is what makes
 * it safe to resume even after a full page reload, by reading the backend's own pending-challenge
 * cache (see PersistentPrefillController / DaemonSession).
 *
 * The store keeps only the raw `pendingChallenge` from the daemon - it does NOT also flatten the
 * challenge into separate `needsTwoFactor`/`needsDeviceCode`/etc. fields. Those are UI rendering
 * detail (which form fields the auth modal shows), not state-machine detail, so they are derived
 * on read by `derivePersistentChallengeFlags` instead of being duplicated storage that every
 * challenge-applying code path had to keep in sync with `pendingChallenge` by hand.
 */
interface PersistentLoginStoreState {
  loading: boolean;
  error: SignInFailure | null;
  authenticated: boolean;
  pendingChallenge: CredentialChallenge | null;
  /**
   * True once the user has hidden the auth modal without canceling. The daemon login flow (and
   * the cached challenge) stays alive; the modal reopens showing the same challenge next time
   * instead of restarting the login.
   */
  dismissed: boolean;
  /**
   * The `DaemonSession.Id` this login flow is
   * currently pinned to, taken from the `sessionId` every persistent-login REST response now
   * carries. Every follow-up call (challenge read, provide-credential, cancel-login) sends this
   * back so the server can reject a request that has been superseded by a newer session instead of
   * silently substituting it (the pre-fix cross-session leak). `null` when no login is pinned yet.
   */
  sessionId: string | null;
  loginId: string | null;
  /** Attempt number from the first prompt on, used by reads, endings, and cancel after reload. */
  loginAttempt: number | null;
  /**
   * Absolute browser attempt expiry, persisted with session and challenge identity. Null when no
   * attempt is admitted; a cached challenge without matching clock authority remains recoverable
   * through explicit Cancel but cannot submit credentials or start polling.
   */
  loginDeadline: number | null;
  /** Absolute expiry for a Prefill page's Steam phone approval; null when none applies. */
  phoneDeadline: number | null;
  step: AuthStep | null;
  /**
   * Why the last attempt ended, when that is not a server failure: 'timedOut' after the attempt's
   * deadline passed, 'cancelFailed' when the server could not confirm a cancel. Lets the UI word
   * these differently without reading the error text; a failed cancel is not a failed login, so the
   * account keeps its real status. Cleared by a reset and when a new attempt starts.
   */
  endReason: 'timedOut' | 'cancelFailed' | null;
  /**
   * The challenge whose failed device-confirmation send wrote `error`, so a later send of that
   * challenge that succeeds clears only that error. A sign-in failure written over it, and every
   * reset, set it back to null.
   */
  confirmationErrorChallengeId: string | null;
  /** What the server says this Log in waits for before it starts; null when it waits for nothing. */
  loginWaitKey: PersistentLoginWaitKey | null;
  /** The daemon's code ask held behind the phone approval until the person opens the code box. */
  phoneWaitCode: CredentialChallenge | null;
  /** True once the person opened the code box beside the phone approval on this attempt. */
  codeBoxOpen: boolean;
  /** True once a code was sent beside the phone approval and has not yet been answered. */
  codeSentDuringPhoneWait: boolean;
  /**
   * The code box's error once a sent code was refused. The sign-in still waits for a code, so this is not `error`,
   * which says a sign-in failed. Cleared when the next code is answered.
   */
  refusedCodeError: string | null;
}

/** The i18n keys the server sends while a person's Log in waits before it starts. */
export type PersistentLoginWaitKey = 'prefill.persistent.finishingSavedSignIn';

interface PersistentChallengeFlags {
  needsTwoFactor: boolean;
  needsEmailCode: boolean;
  waitingForMobileConfirmation: boolean;
  needsAuthorizationCode: boolean;
  authorizationUrl: string;
  needsDeviceCode: boolean;
  deviceUserCode: string;
  deviceVerificationUri: string;
  /** Xbox refused the saved Microsoft account, so the container asks with this new device code. */
  accountRefused: boolean;
}

interface PersistentLoginMessages {
  noResult: string;
  timedOut: string;
  codeRejected: string;
  emailCodeRejected: string;
  authorizationCodeRejected: string;
  confirmationSendFailed: string;
  approvalTimedOut: string;
}

/** The texts a persistent sign-in shows when it fails, in the reader's language. */
export function persistentLoginMessages(
  t: TFunction,
  key?: LoginKey | null
): PersistentLoginMessages {
  const split = key ? splitLoginKey(key) : null;
  const page = split !== null && split.sessionId !== null;
  return {
    noResult: t(page ? 'prefill.auth.errors.noChallenge' : 'prefill.persistent.errors.noResult'),
    timedOut: t(
      page && split.service === 'Xbox'
        ? 'prefill.auth.deviceCodeExpired'
        : 'prefill.persistent.loginTimedOut'
    ),
    codeRejected: t('modals.steamAuth.errors.codeRejected'),
    emailCodeRejected: t('modals.steamAuth.errors.emailCodeRejected'),
    authorizationCodeRejected: t('modals.epicAuth.errors.codeRejected'),
    confirmationSendFailed: t('prefill.auth.errors.confirmationSendFailed'),
    approvalTimedOut: t('prefill.auth.approvalTimedOut')
  };
}

/** The steps a person answers with a typed code. */
type CodeStage = Extract<AuthStage, 'two-factor' | 'email-code' | 'authorization-code'>;

function isCodeStage(stage: unknown): stage is CodeStage {
  return stage === 'two-factor' || stage === 'email-code' || stage === 'authorization-code';
}

/** What the code box says once the code sent at `stage` was refused. */
function refusedCodeMessage(stage: CodeStage, messages: PersistentLoginMessages): string {
  switch (stage) {
    case 'two-factor':
      return messages.codeRejected;
    case 'email-code':
      return messages.emailCodeRejected;
    case 'authorization-code':
      return messages.authorizationCodeRejected;
  }
}

interface PersistentLoginClock {
  version: 1;
  deadline: number;
  phoneDeadline?: number | null;
  sessionId: string | null;
  operationId: string | null;
  challengeId: string | null;
  loginId: string | null;
  loginAttempt: number | null;
  codeBoxOpen: boolean;
  codeSentDuringPhoneWait: boolean;
  /**
   * The step whose code was sent for the question `challengeId` and is not answered yet. Another question of
   * that step means the code was refused, also after a reload.
   */
  sentCodeStage?: CodeStage;
}

const EMPTY_CHALLENGE_FLAGS: PersistentChallengeFlags = {
  needsTwoFactor: false,
  needsEmailCode: false,
  waitingForMobileConfirmation: false,
  needsAuthorizationCode: false,
  authorizationUrl: '',
  needsDeviceCode: false,
  deviceUserCode: '',
  deviceVerificationUri: '',
  accountRefused: false
};

const INITIAL_PERSISTENT_LOGIN_STATE: PersistentLoginStoreState = {
  loading: false,
  error: null,
  authenticated: false,
  pendingChallenge: null,
  dismissed: false,
  sessionId: null,
  loginId: null,
  loginAttempt: null,
  loginDeadline: null,
  phoneDeadline: null,
  step: null,
  endReason: null,
  confirmationErrorChallengeId: null,
  loginWaitKey: null,
  phoneWaitCode: null,
  codeBoxOpen: false,
  codeSentDuringPhoneWait: false,
  refusedCodeError: null
};

/**
 * Reads the `sessionId` field a persistent-login REST response now carries,
 * regardless of which response variant it is (challenge object,
 * `{authenticated:true}`, `{status:...}`, or the SignalR `CredentialChallengePayload` wrapper -
 * all of them put `sessionId` at the top level). Returns `null` for the legacy bare `'authenticated'`
 * string variant or any shape missing the field.
 */
export function extractPersistentSessionId(response: unknown): string | null {
  if (isRecord(response) && typeof response.sessionId === 'string') {
    return response.sessionId;
  }
  return null;
}

export function isPersistentLoginAuthenticatedResponse(response: unknown): boolean {
  return (
    response === 'authenticated' ||
    (isRecord(response) && response.authenticated === true) ||
    (isRecord(response) && (response.status === 'authenticated' || response.status === 'logged-in'))
  );
}

export function isPersistentLoginCredentialChallenge(
  response: unknown
): response is CredentialChallenge {
  return isRecord(response) && typeof response.credentialType === 'string';
}

/**
 * Derives the challenge-type UI flags (which fields the auth modal should show) from the store's
 * raw `pendingChallenge` - the ONLY place this mapping happens, so the flags can never drift out
 * of sync with the challenge that produced them. `null` (no pending challenge) maps to all-false.
 */
export function derivePersistentChallengeFlags(
  challenge: CredentialChallenge | null,
  codeBoxOpen: boolean
): PersistentChallengeFlags {
  if (!challenge) {
    return EMPTY_CHALLENGE_FLAGS;
  }
  const flags: PersistentChallengeFlags = { ...EMPTY_CHALLENGE_FLAGS };
  switch (challenge.credentialType) {
    case '2fa':
      // A code ask beside the phone approval is that wait until the person opens the code box.
      if (challenge.duringPhoneApproval && !codeBoxOpen) flags.waitingForMobileConfirmation = true;
      else flags.needsTwoFactor = true;
      break;
    case 'steamguard':
      flags.needsEmailCode = true;
      break;
    case 'authorization-url':
      flags.needsAuthorizationCode = true;
      flags.authorizationUrl = challenge.authUrl ?? '';
      break;
    case 'device-confirmation':
      // After reload with a code sent beside the phone approval, the server replays the wait under the code id.
      if (codeBoxOpen) flags.needsTwoFactor = true;
      else flags.waitingForMobileConfirmation = true;
      break;
    case 'device-code':
      flags.needsDeviceCode = true;
      flags.deviceUserCode = challenge.userCode ?? '';
      flags.deviceVerificationUri = challenge.verificationUri ?? challenge.authUrl ?? '';
      flags.accountRefused = challenge.reasonCode === 'account-refused';
      break;
  }
  return flags;
}

type Listener = () => void;

const states = new Map<LoginKey, PersistentLoginStoreState>();
const listeners = new Map<LoginKey, Set<Listener>>();
// Per-service cancel token, separate from the persisted UI state above: a poll loop started by a
// since-remounted component instance still needs to observe a later cancel() call correctly.
const cancelFlags = new Map<LoginKey, { current: boolean }>();
const startPromises = new Map<LoginKey, Promise<CredentialChallenge | null>>();
// Also kept separate from the persisted state above (and NOT cleared by resetPersistentLoginState):
// an explicit "Log in" click must always be observable by an already-mounted login component, even
// across a store reset, so this counter's value is never reused/collided with a prior click.
const loginAttemptCounters = new Map<LoginKey, number>();
const loginAttemptListeners = new Map<LoginKey, Set<Listener>>();
// Monotonic per-service epoch, bumped by every reset/terminal transition. An async login flow
// (start()'s REST call, which the backend can hold open ~40s waiting for a daemon challenge)
// captures the epoch when it begins and compares on settlement: a mismatch means the store was
// reset out from under it (container stop/start, cleanup retire, explicit cancel, overall timeout)
// and its result must be DISCARDED, not written - a stale fail()/setLoading(false) landing in the
// NEXT attempt's store is exactly how a hung start from a stopped container used to close or wedge
// the replacement attempt's auth modal.
const loginEpochs = new Map<LoginKey, number>();
const integrationReuseEpochs = new Map<LoginKey, number>();
const stepCounters = new Map<LoginKey, number>();
const retiredChallengeIds = new Map<LoginKey, Set<string>>();

interface PersistentLoginStartRequest {
  sessionId: string;
  reuseIntegration?: boolean;
}

const requestedLoginStarts = new Map<LoginKey, PersistentLoginStartRequest>();
// Cancel round trips still in flight per service; see usePersistentLoginCanceling.
const cancelingLogins = new Map<LoginKey, number>();
/**
 * Session pushes seen per login key. A reconnect read that was sent before a later push is older
 * than that push, so its answer must not overwrite what the push wrote.
 */
export const sessionPushCounts = new Map<LoginKey, number>();
/**
 * Sign-in steps pushed per login key. A container's read that was sent before a step came is older than that step.
 * `sessionPushCounts` counts a container's session updates, which carry no step, so it cannot tell this.
 */
export const pushedStepCounts = new Map<LoginKey, number>();
// Per-page-session attempt tracking kept outside the entry so resets and retries preserve it.
const highestSeenAttempts = new Map<LoginKey, number>();
const startAttemptFloors = new Map<LoginKey, number>();
// Null while the number of the canceled attempt is not known yet.
const canceledAttemptBlocks = new Map<LoginKey, number | null>();

/**
 * Notes the attempt number of a page session's event. True when the event belongs to an attempt that
 * this tab's held start has replaced or that its Cancel or its clock has ended, so the caller leaves the
 * event alone. A success is always taken, because the server speaks of the session and not of one attempt.
 * It lifts the block and the floor too: a later "signed out" of that session carries the same number.
 * `step` marks a sign-in step. Only its number names an attempt canceled before its number was known: the
 * answer to a subscribe can still carry the number from before that attempt.
 */
export function notePageLoginAttempt(
  key: LoginKey,
  attempt: number | null | undefined,
  signedIn = false,
  step = false
): boolean {
  if (splitLoginKey(key).sessionId === null) return false;
  if (typeof attempt !== 'number' || !Number.isInteger(attempt)) return false;
  if (signedIn) {
    canceledAttemptBlocks.delete(key);
    startAttemptFloors.delete(key);
  }
  // A floor counts only while the start it belongs to has no answer.
  const floor = startPromises.has(key) ? startAttemptFloors.get(key) : undefined;
  if (step && canceledAttemptBlocks.get(key) === null) canceledAttemptBlocks.set(key, attempt);
  const blocked = canceledAttemptBlocks.get(key) ?? null;
  const highest = highestSeenAttempts.get(key);
  if (highest === undefined || attempt > highest) {
    highestSeenAttempts.set(key, attempt);
  }
  return (floor !== undefined && attempt <= floor) || (blocked !== null && attempt <= blocked);
}

export function beginPersistentLoginStart(key: LoginKey): void {
  if (splitLoginKey(key).sessionId === null) return;
  canceledAttemptBlocks.delete(key);
  const highest = highestSeenAttempts.get(key);
  if (highest !== undefined) {
    startAttemptFloors.set(key, highest);
  } else {
    startAttemptFloors.delete(key);
  }
}

export function setPersistentLoginStartSessionId(
  service: LoginKey,
  sessionId: string,
  reuseIntegration?: boolean
): void {
  requestedLoginStarts.set(service, { sessionId, reuseIntegration });
  if (reuseIntegration) {
    integrationReuseEpochs.set(service, getPersistentLoginEpoch(service));
  } else {
    integrationReuseEpochs.delete(service);
  }
}

export function setPersistentLoginStartRequest(
  service: LoginKey,
  request: PersistentLoginStartRequest
): void {
  requestedLoginStarts.set(service, request);
  if (request.reuseIntegration) {
    integrationReuseEpochs.set(service, getPersistentLoginEpoch(service));
  } else {
    integrationReuseEpochs.delete(service);
  }
}

export function isPersistentLoginIntegrationReuse(service: LoginKey): boolean {
  return integrationReuseEpochs.get(service) === getPersistentLoginEpoch(service);
}

export function clearPersistentLoginIntegrationReuse(service: LoginKey): void {
  integrationReuseEpochs.delete(service);
}

export function getPersistentLoginStartRequest(
  service: LoginKey
): PersistentLoginStartRequest | undefined {
  return requestedLoginStarts.get(service);
}

export function consumePersistentLoginStartRequest(
  service: LoginKey
): PersistentLoginStartRequest | undefined {
  const request = requestedLoginStarts.get(service);
  requestedLoginStarts.delete(service);
  return request;
}

/** Reads the current login epoch for a service - see `loginEpochs`. Captured by start() when an
 *  attempt begins; a later mismatch marks that attempt's settlement as stale. */
export function getPersistentLoginEpoch(service: LoginKey): number {
  return loginEpochs.get(service) ?? 0;
}

/**
 * Invalidates everything a still-running async login flow could later write through: bumps the
 * epoch (so an in-flight start()'s eventual settlement is recognized as stale and discarded),
 * drops the registered in-flight start promise (so the NEXT "Log in" click fires a real daemon
 * login instead of silently awaiting a dead session's hung REST call - the wedge where every
 * click after a container stop/start did nothing until that call timed out server-side), and
 * clears the cancel flag (which otherwise leaked `true` into a later challenge that arrived
 * without a fresh start() ever re-running, making that modal's submit poll loop bail instantly).
 * Called by every reset/terminal transition below.
 */
function invalidateInFlightLogin(service: LoginKey): void {
  loginEpochs.set(service, (loginEpochs.get(service) ?? 0) + 1);
  integrationReuseEpochs.delete(service);
  startPromises.delete(service);
  retiredChallengeIds.delete(service);
  const cancelFlag = cancelFlags.get(service);
  if (cancelFlag) {
    cancelFlag.current = false;
  }
}

// Counter bumped by every store write, whichever service it belonged to, plus the listener set that
// watches it. `listeners` above is keyed by service, which is right for a card that renders one
// service, but a value derived across SEVERAL services at once cannot subscribe that way - a hook
// cannot be called inside a loop over the service ids. Such a caller reads the store through the
// plain non-hook getters and takes this counter as its re-render trigger instead.
let storeVersion = 0;
const storeVersionListeners = new Set<Listener>();

function notify(service: LoginKey): void {
  listeners.get(service)?.forEach((listener) => listener());
  storeVersion += 1;
  storeVersionListeners.forEach((listener) => listener());
}

function subscribePersistentLoginStoreVersion(listener: Listener): () => void {
  storeVersionListeners.add(listener);
  return () => {
    storeVersionListeners.delete(listener);
  };
}

/**
 * Subscribes a component to EVERY login-store write, not just one service's. The returned number
 * carries no meaning beyond "something changed" - only the change matters, so it belongs in a
 * dependency array, never in rendered output. Every reset path already writes `states` and then
 * calls `notify`, so bumping the counter inside `notify` covers them all with no extra call.
 */
export function usePersistentLoginStoreVersion(): number {
  return useSyncExternalStore(subscribePersistentLoginStoreVersion, () => storeVersion);
}

export function getPersistentLoginState(service: LoginKey): PersistentLoginStoreState {
  return states.get(service) ?? INITIAL_PERSISTENT_LOGIN_STATE;
}

export function updatePersistentLoginState(
  service: LoginKey,
  updater: (current: PersistentLoginStoreState) => PersistentLoginStoreState
): void {
  states.set(service, updater(getPersistentLoginState(service)));
  notify(service);
}

function setSentCodeStage(service: LoginKey, sentCodeStage: CodeStage | undefined): void {
  const clock = clocks.get(service);
  if (clock) clocks.set(service, { ...clock, sentCodeStage });
}

function retirePersistentLoginStep(service: LoginKey, step: AuthStep): void {
  if (step.challengeIds.size === 0) return;
  setSentCodeStage(service, undefined);
  const retired = retiredChallengeIds.get(service) ?? new Set<string>();
  for (const challengeId of step.challengeIds) retired.add(challengeId);
  retiredChallengeIds.set(service, retired);
}

export function beginPersistentLoginStep(service: LoginKey, stage: AuthStage): AuthStep | null {
  const current = getPersistentLoginState(service);
  if (current.step) return null;
  const challengeIds = new Set<string>();
  if (current.pendingChallenge && getAuthStage(current.pendingChallenge.credentialType) === stage) {
    challengeIds.add(current.pendingChallenge.challengeId);
  }
  const step: AuthStep = {
    actionId: (stepCounters.get(service) ?? 0) + 1,
    stage,
    challengeIds
  };
  stepCounters.set(service, step.actionId);
  if (isCodeStage(stage)) setSentCodeStage(service, stage);
  // The last failure stays on screen until this step is answered (applyPersistentLoginChallenge,
  // the sign-in's end, or the step's own failure).
  updatePersistentLoginState(service, (state) => ({
    ...state,
    step,
    loading: true,
    endReason: null
  }));
  return step;
}

export function finishPersistentLoginStep(service: LoginKey, actionId: number): boolean {
  const current = getPersistentLoginState(service);
  if (current.step?.actionId !== actionId) return false;
  retirePersistentLoginStep(service, current.step);
  updatePersistentLoginState(service, (state) => ({
    ...state,
    step: null,
    loading: false
  }));
  return true;
}

// The ceiling here runs from the explicit "Log in" click that starts the attempt, not from a
// resumed or re-shown challenge - see armPersistentLoginTimeout below. None of the three services
// had one before this: Steam/Epic could poll forever on a stuck 2FA/email/auth-code step, and
// Xbox's only ceiling was the daemon's own ~15min device-code expiry (Microsoft's `expires_in`),
// which only fires AFTER the daemon gives up - this manager-side timer is a service-agnostic
// backstop that fires first for a hung UI step regardless of what the daemon does.
const loginTimeoutHandles = new Map<LoginKey, ReturnType<typeof setTimeout>>();

function clearPersistentLoginTimeout(service: LoginKey): void {
  const handle = loginTimeoutHandles.get(service);
  if (handle !== undefined) {
    clearTimeout(handle);
    loginTimeoutHandles.delete(service);
  }
}

const clocks = new Map<LoginKey, PersistentLoginClock>();
const snapshots = new Map<LoginKey, PersistentLoginClock>();
const clockMessages = new Map<LoginKey, PersistentLoginMessages>();
// The device-confirmation ack ('confirm') must be sent once per challenge id across every delivery path.
const acknowledgedDeviceConfirmationIds = new Set<string>();
let suspended = false;

function acknowledgeDeviceConfirmation(
  service: LoginKey,
  challenge: CredentialChallenge,
  sessionId: string,
  confirmationSendFailed: string
): void {
  if (
    challenge.credentialType !== 'device-confirmation' ||
    acknowledgedDeviceConfirmationIds.has(challenge.challengeId)
  )
    return;
  acknowledgedDeviceConfirmationIds.add(challenge.challengeId);
  void ApiService.providePersistentCredential(service, challenge, 'confirm', sessionId).then(
    () => {
      const state = getPersistentLoginState(service);
      // A sign-in whose clock is gone keeps its error: it no longer waits on this approval.
      if (
        state.pendingChallenge?.challengeId !== challenge.challengeId ||
        state.loginDeadline === null ||
        state.confirmationErrorChallengeId !== challenge.challengeId
      )
        return;
      updatePersistentLoginState(service, (current) => ({
        ...current,
        error: null,
        confirmationErrorChallengeId: null
      }));
    },
    () => {
      acknowledgedDeviceConfirmationIds.delete(challenge.challengeId);
      if (getPersistentLoginState(service).pendingChallenge?.challengeId !== challenge.challengeId)
        return;
      updatePersistentLoginState(service, (current) => ({
        ...current,
        error: { text: confirmationSendFailed },
        confirmationErrorChallengeId: challenge.challengeId
      }));
    }
  );
}

export function isPersistentLoginSuspended(): boolean {
  return suspended;
}

export function readPersistentLoginClock(service: LoginKey): PersistentLoginClock | null {
  const clock = sessionStore.getJSON<unknown>(`persistent-login-deadline:${service}`);
  if (
    !isRecord(clock) ||
    clock.version !== 1 ||
    typeof clock.deadline !== 'number' ||
    !Number.isFinite(clock.deadline) ||
    !Number.isFinite(new Date(clock.deadline).getTime()) ||
    !(
      clock.phoneDeadline === undefined ||
      clock.phoneDeadline === null ||
      (typeof clock.phoneDeadline === 'number' &&
        Number.isFinite(clock.phoneDeadline) &&
        Number.isFinite(new Date(clock.phoneDeadline).getTime()))
    ) ||
    !(clock.sessionId === null || typeof clock.sessionId === 'string') ||
    !(clock.operationId === null || typeof clock.operationId === 'string') ||
    !(clock.challengeId === null || typeof clock.challengeId === 'string') ||
    !(clock.loginId === null || typeof clock.loginId === 'string') ||
    !(
      clock.loginAttempt === null ||
      (typeof clock.loginAttempt === 'number' && Number.isInteger(clock.loginAttempt))
    ) ||
    typeof clock.codeBoxOpen !== 'boolean' ||
    typeof clock.codeSentDuringPhoneWait !== 'boolean' ||
    !(clock.sentCodeStage === undefined || isCodeStage(clock.sentCodeStage))
  )
    return null;
  return {
    version: 1,
    deadline: clock.deadline,
    ...(clock.phoneDeadline !== undefined ? { phoneDeadline: clock.phoneDeadline } : {}),
    sessionId: clock.sessionId,
    operationId: clock.operationId,
    challengeId: clock.challengeId,
    loginId: clock.loginId,
    loginAttempt: clock.loginAttempt,
    codeBoxOpen: clock.codeBoxOpen,
    codeSentDuringPhoneWait: clock.codeSentDuringPhoneWait,
    sentCodeStage: clock.sentCodeStage
  };
}

function clearPersistentLoginClock(service: LoginKey): void {
  const clock = snapshots.get(service);
  const stored = readPersistentLoginClock(service);
  if (
    clock &&
    stored &&
    clock.deadline === stored.deadline &&
    (clock.phoneDeadline ?? null) === (stored.phoneDeadline ?? null) &&
    clock.sessionId === stored.sessionId &&
    clock.operationId === stored.operationId &&
    clock.challengeId === stored.challengeId &&
    clock.loginId === stored.loginId &&
    clock.loginAttempt === stored.loginAttempt &&
    clock.codeBoxOpen === stored.codeBoxOpen &&
    clock.codeSentDuringPhoneWait === stored.codeSentDuringPhoneWait &&
    clock.sentCodeStage === stored.sentCodeStage
  ) {
    sessionStore.removeItem(`persistent-login-deadline:${service}`);
  }
  clocks.delete(service);
  snapshots.delete(service);
  clockMessages.delete(service);
}

/**
 * Restores a container's saved sign-in record into the live entry and arms its saved deadline so
 * reads, pushes, timers, and Cancel share one source of truth without re-reading sessionStorage.
 */
export function restorePersistentLoginClock(
  service: LoginKey,
  sessionId: string,
  messages: PersistentLoginMessages
): boolean {
  if (
    suspended ||
    hasActivePersistentLogin(service) ||
    getPersistentLoginStartRequest(service) !== undefined
  )
    return false;
  const record = readPersistentLoginClock(service);
  if (!record) return false;
  const isPage = splitLoginKey(service).sessionId !== null;
  if (
    record.sessionId !== sessionId ||
    (!isPage && (record.operationId === null || record.loginAttempt === null))
  ) {
    sessionStore.removeItem(`persistent-login-deadline:${service}`);
    snapshots.delete(service);
    return false;
  }
  if (!sessionStore.removeItem(`persistent-login-deadline:${service}`)) return false;
  snapshots.delete(service);
  const phoneDeadline = record.phoneDeadline ?? null;
  clocks.set(service, { ...record, phoneDeadline });
  clockMessages.set(service, messages);
  updatePersistentLoginState(service, () => ({
    ...INITIAL_PERSISTENT_LOGIN_STATE,
    loading: true,
    sessionId: record.sessionId,
    loginId: record.loginId,
    loginAttempt: record.loginAttempt,
    loginDeadline: record.deadline,
    phoneDeadline,
    codeBoxOpen: record.codeBoxOpen,
    codeSentDuringPhoneWait: record.codeSentDuringPhoneWait
  }));
  return armPersistentLoginTimeout(service, record.deadline, messages);
}

/** When the attempt ends: at the limit of the phone approval when that comes first. */
export function loginEndsAt(deadline: number, phoneDeadline: number | null): number {
  return phoneDeadline === null ? deadline : Math.min(deadline, phoneDeadline);
}

export function armPersistentLoginTimeout(
  service: LoginKey,
  deadline: number,
  messages: PersistentLoginMessages
): boolean {
  if (suspended) return false;
  clearPersistentLoginTimeout(service);
  const keySessionId = splitLoginKey(service).sessionId;
  const isPage = keySessionId !== null;
  const current = getPersistentLoginState(service);
  if (!clocks.has(service)) {
    readPersistentLoginClock(service);
    if (!sessionStore.removeItem(`persistent-login-deadline:${service}`)) {
      if (current.step) retirePersistentLoginStep(service, current.step);
      updatePersistentLoginState(service, (state) => ({
        ...state,
        sessionId:
          state.sessionId ?? getPersistentLoginStartRequest(service)?.sessionId ?? keySessionId,
        loading: false,
        loginDeadline: null,
        phoneDeadline: null,
        step: null,
        error: { text: messages.noResult },
        endReason: null
      }));
      return false;
    }
    snapshots.delete(service);
  }
  if (current.loginDeadline === null && current.pendingChallenge === null) {
    const reuseIntegration = getPersistentLoginStartRequest(service)?.reuseIntegration === true;
    invalidateInFlightLogin(service);
    if (reuseIntegration) {
      integrationReuseEpochs.set(service, getPersistentLoginEpoch(service));
    }
  }
  const clock = clocks.get(service);
  if (clock) deadline = Math.min(deadline, clock.deadline);
  const phoneDeadline = current.codeBoxOpen
    ? null
    : (current.phoneDeadline ?? clock?.phoneDeadline ?? null);
  const sessionId =
    current.sessionId ?? getPersistentLoginStartRequest(service)?.sessionId ?? keySessionId;
  const admitted: PersistentLoginClock = {
    version: 1,
    deadline,
    phoneDeadline,
    sessionId,
    operationId: clock?.operationId ?? current.pendingChallenge?.operationId ?? null,
    challengeId: current.pendingChallenge?.challengeId ?? clock?.challengeId ?? null,
    loginId: current.loginId,
    loginAttempt: current.loginAttempt,
    codeBoxOpen: current.codeBoxOpen,
    codeSentDuringPhoneWait: current.codeSentDuringPhoneWait,
    sentCodeStage: clock?.sentCodeStage
  };
  clocks.set(service, admitted);
  clockMessages.set(service, messages);
  updatePersistentLoginState(service, (state) => ({
    ...state,
    sessionId,
    loginDeadline: deadline,
    phoneDeadline,
    endReason: null
  }));
  const epoch = getPersistentLoginEpoch(service);
  const effectiveDeadline = loginEndsAt(deadline, phoneDeadline);
  const expire = () => {
    const latest = getPersistentLoginState(service);
    if (
      suspended ||
      getPersistentLoginEpoch(service) !== epoch ||
      latest.loginDeadline !== deadline ||
      latest.phoneDeadline !== phoneDeadline
    )
      return;
    loginTimeoutHandles.delete(service);
    // Another tab never started this page sign-in, so its local timer leaves the server and prompt alone.
    if (isPage && latest.loginId === null) return;
    invalidateInFlightLogin(service);
    // The same reason the server uses when it gives up on a sign-in nobody is answering. Omitting it
    // would store this clock as the person's Cancel.
    void endPersistentLogin(service, undefined, 'common.notifications.warnings.signInExpired');
    const text =
      phoneDeadline !== null && phoneDeadline <= deadline
        ? messages.approvalTimedOut
        : messages.timedOut;
    updatePersistentLoginState(service, () => ({
      ...INITIAL_PERSISTENT_LOGIN_STATE,
      error: { text },
      endReason: 'timedOut'
    }));
  };
  const remaining = effectiveDeadline - Date.now();
  if (remaining <= 0) {
    expire();
    return false;
  }
  loginTimeoutHandles.set(service, setTimeout(expire, remaining));
  return true;
}

export function ensurePersistentLoginTimeout(
  service: LoginKey,
  messages: PersistentLoginMessages
): boolean {
  if (suspended) return false;
  const current = getPersistentLoginState(service);
  if (
    current.loginDeadline === null &&
    current.pendingChallenge === null &&
    current.endReason === 'timedOut'
  )
    return false;
  if (
    current.loginDeadline === null ||
    !Number.isFinite(current.loginDeadline) ||
    clocks.get(service)?.deadline !== current.loginDeadline
  ) {
    if (current.step) retirePersistentLoginStep(service, current.step);
    clearPersistentLoginTimeout(service);
    updatePersistentLoginState(service, (state) => ({
      ...state,
      loading: false,
      loginDeadline: null,
      phoneDeadline: null,
      step: null,
      error: { text: messages.noResult }
    }));
    return false;
  }
  const effectiveDeadline = loginEndsAt(current.loginDeadline, current.phoneDeadline);
  if (effectiveDeadline <= Date.now() || !loginTimeoutHandles.has(service)) {
    armPersistentLoginTimeout(service, current.loginDeadline, messages);
  }
  return getPersistentLoginState(service).loginDeadline !== null;
}

if (typeof window !== 'undefined') {
  window.addEventListener('pagehide', () => {
    if (suspended) return;
    suspended = true;
    for (const [service, clock] of clocks) {
      clearPersistentLoginTimeout(service);
      const state = getPersistentLoginState(service);
      const saved: PersistentLoginClock = {
        ...clock,
        phoneDeadline: state.phoneDeadline,
        loginId: state.loginId,
        loginAttempt: state.loginAttempt,
        codeBoxOpen: state.codeBoxOpen,
        codeSentDuringPhoneWait: state.codeSentDuringPhoneWait
      };
      if (sessionStore.setJSON(`persistent-login-deadline:${service}`, saved)) {
        snapshots.set(service, saved);
      }
    }
  });
  window.addEventListener('pageshow', () => {
    if (!suspended) return;
    for (const [service] of clocks) {
      if (sessionStore.removeItem(`persistent-login-deadline:${service}`)) {
        snapshots.delete(service);
      } else {
        const messages = clockMessages.get(service)!;
        const current = getPersistentLoginState(service);
        if (current.step) retirePersistentLoginStep(service, current.step);
        clocks.delete(service);
        updatePersistentLoginState(service, (state) => ({
          ...state,
          loading: false,
          loginDeadline: null,
          step: null,
          error: { text: messages.noResult }
        }));
      }
    }
    suspended = false;
    for (const [service, clock] of clocks) {
      armPersistentLoginTimeout(service, clock.deadline, clockMessages.get(service)!);
    }
  });
}

/**
 * Ends one service's login attempt completely: tells the daemon to abandon it, then leaves the
 * store at rest. The modal's Cancel, the modal's X/Escape/backdrop, and Logout while a login is
 * in flight omit `stopReason`, and that omission is what the server stores as the person's Cancel.
 * The overall timeout passes the sign-in expiry reason so the same ending does not do that.
 *
 * The store reset runs FIRST and synchronously, before the round trip is awaited. That is what
 * lets the card leave "Authenticating..." on the click rather than a second later, and it is also
 * what keeps a slow cancel from writing over an attempt the user started while it was in flight.
 * The pinned session id is read before the reset clears it; `fallbackSessionId` covers the window
 * where a login was dispatched against a known container session but never pinned one of its own.
 *
 * Never throws: a cancel for a session the server already superseded is a deliberate idempotent
 * no-op there, and a cancel that fails on the wire must still leave the browser at rest, so the
 * transport failure is a documented best-effort swallow rather than a surfaced error.
 *
 * Returns false when that round trip failed, true otherwise (including when there was no session to
 * cancel). The browser is at rest either way, but the daemon is not: the backend restores its cached
 * challenge and rethrows when its own daemon call fails, so a failed cancel leaves a live login
 * nobody is watching. Callers that a person is waiting on - Logout in particular - use the false to
 * say so instead of reporting a clean logout. The others ignore it, which is why this returns rather
 * than throws. `onRefused` receives the failure, so a caller can show the reason the server named.
 */
export async function endPersistentLogin(
  service: LoginKey,
  fallbackSessionId?: string | null,
  stopReason?: string,
  onRefused?: (error: unknown) => void
): Promise<boolean> {
  const current = getPersistentLoginState(service);
  const keySessionId = splitLoginKey(service).sessionId;
  const sessionId = current.sessionId ?? fallbackSessionId ?? keySessionId;
  const loginId = current.loginId;
  const loginAttempt = current.loginAttempt ?? current.pendingChallenge?.loginAttempt ?? null;
  if (keySessionId !== null) {
    const highest = highestSeenAttempts.get(service);
    canceledAttemptBlocks.set(
      service,
      loginAttempt ?? (highest !== undefined ? highest + 1 : null)
    );
  }
  resetPersistentLoginAttempt(service);
  if (!sessionId) {
    return true;
  }
  if (!loginId && loginAttempt === null) return keySessionId !== null;
  cancelingLogins.set(service, (cancelingLogins.get(service) ?? 0) + 1);
  notify(service);
  const identity = loginId ? { loginId, loginAttempt } : { loginAttempt: loginAttempt! };
  const cancel = stopReason
    ? ApiService.cancelPersistentLogin(service, sessionId, identity, stopReason)
    : ApiService.cancelPersistentLogin(service, sessionId, identity);
  const ended = await cancel.then(
    () => true,
    (error: unknown) => {
      onRefused?.(error);
      return false;
    }
  );
  const remaining = cancelingLogins.get(service)! - 1;
  if (remaining === 0) cancelingLogins.delete(service);
  else cancelingLogins.set(service, remaining);
  notify(service);
  return ended;
}

/**
 * True while a cancel round trip for this service is still in flight. The store is already at
 * rest by then, but the server is still ending the old attempt: its cancel takes no login lock,
 * and its late answer settles whichever attempt is current. A login started in that window would
 * be reported canceled while its prompt is open, so login controls wait for this to clear.
 */
export function usePersistentLoginCanceling(service: LoginKey): boolean {
  return useSyncExternalStore(
    (listener) => subscribePersistentLoginState(service, listener),
    () => cancelingLogins.has(service)
  );
}

/**
 * Stops the clock of a start that failed before the service asked for anything. That attempt is
 * over, so the next start begins one of its own with a full window; the failure and the pinned
 * session stay as they are. A page key clears `dismissed` so a later prompt from another tab still
 * opens the dialog.
 */
export function endPersistentLoginClock(service: LoginKey): void {
  const isPage = splitLoginKey(service).sessionId !== null;
  clearPersistentLoginClock(service);
  clearPersistentLoginTimeout(service);
  updatePersistentLoginState(service, (state) => ({
    ...state,
    loginDeadline: null,
    ...(isPage ? { dismissed: false } : {})
  }));
}

function clearPersistentLoginFlow(service: LoginKey): void {
  clearPersistentLoginClock(service);
  clearPersistentLoginTimeout(service);
  requestedLoginStarts.delete(service);
  integrationReuseEpochs.delete(service);
}

/**
 * Resets the flow like `resetPersistentLoginState` but keeps the failure the dialog shows: a new
 * start or an ending begins here, and its answer replaces or clears that failure, so the click
 * does not take it off the screen to draw it again when the attempt fails too.
 */
export function resetPersistentLoginAttempt(service: LoginKey): void {
  clearPersistentLoginFlow(service);
  const current = states.get(service);
  // Already at rest, with no failure to keep: the same skip as resetPersistentLoginState.
  if (current === undefined || current === INITIAL_PERSISTENT_LOGIN_STATE) return;
  const { error, refusedCodeError } = current;
  invalidateInFlightLogin(service);
  states.set(service, { ...INITIAL_PERSISTENT_LOGIN_STATE, error, refusedCodeError });
  notify(service);
}

export function resetPersistentLoginState(service: LoginKey): void {
  clearPersistentLoginFlow(service);
  if (splitLoginKey(service).sessionId !== null) {
    sessionStore.removeItem(`persistent-login-deadline:${service}`);
    snapshots.delete(service);
  }
  const current = states.get(service);
  if (current === undefined || current === INITIAL_PERSISTENT_LOGIN_STATE) {
    // Already at rest - skip the Map write + subscriber notify. Matters because a container-list
    // cleanup pass now calls this for every persistent service on every refresh (see
    // ScheduledPrefillConfigModal's authenticated-or-stopped cleanup effect), and most services are
    // simply idle/never touched most of the time - without this guard every refresh would re-render
    // every subscribed card for no reason. Skipping invalidateInFlightLogin here is safe for the
    // same reason: a start() attempt writes loading=true synchronously before anything can await,
    // so the state can only be at rest again after a reset that already invalidated it.
    return;
  }
  invalidateInFlightLogin(service);
  states.set(service, INITIAL_PERSISTENT_LOGIN_STATE);
  notify(service);
}

/**
 * Terminal reset for a REST call (challenge read or credential submit) that came back 409 because
 * the pinned session was superseded by a newer one:
 * the daemon session this login flow was pinned to is no longer the active one for this service
 * (the user stopped it and a fresh container started, or a scheduled run replaced it). Continuing
 * to poll/submit against the dead session is exactly the cross-session leak that was closed on the
 * backend, so the flow resets to idle - like `resetPersistentLoginState` - but carries a translated
 * `message` (set as `error`, the same field the card's existing login-error alert already renders)
 * so the reset explains itself instead of just silently going blank.
 */
export function resetPersistentLoginSessionReplaced(service: LoginKey, message: string): void {
  clearPersistentLoginClock(service);
  clearPersistentLoginTimeout(service);
  invalidateInFlightLogin(service);
  states.set(service, { ...INITIAL_PERSISTENT_LOGIN_STATE, error: { text: message } });
  notify(service);
}

/**
 * Applies a challenge to the store - from either delivery path (the REST read, or
 * the SignalR CredentialChallenge push). The two can race and deliver the SAME challenge twice
 * (e.g. the read's in-flight response lands right after SignalR already applied it): when the
 * incoming challenge's id matches what's already stored, this is a re-delivery, not a new
 * challenge, so `dismissed` is left untouched instead of being force-reset to false - otherwise a
 * modal the user deliberately dismissed would silently reopen itself.
 *
 * `sessionId` pins the store to the session this
 * challenge came from, when the caller has one to supply - omit it (`undefined`) to leave an
 * already-pinned session untouched (e.g. a caller that hasn't resolved a session id itself yet).
 * Pass `null` explicitly only to deliberately clear the pin.
 */
/**
 * Marks a service's persistent login authenticated (resets the flow to a clean state, then sets
 * `authenticated: true`) - the same store transition `finishAuthenticated`/the reconcile probe make.
 * Called from the SignalR `AuthStateChanged: Authenticated` push (see usePersistentLoginChallengeSignalR),
 * which is the RELIABLE, event-driven signal that the daemon logged in - e.g. the moment the user
 * approves a Steam mobile device-confirmation on their phone. Without this the persistent flow had no
 * event path to completion and relied solely on a REST challenge read, which can miss the login
 * transition. Setting `authenticated: true` drives the login component's own `onAuthenticated`
 * effect, closing the modal.
 */
export function markPersistentLoginAuthenticated(service: LoginKey, sessionId?: string): void {
  if (suspended) return;
  if (!clocks.has(service) && sessionId !== undefined) {
    const saved = readPersistentLoginClock(service);
    if (saved?.sessionId === sessionId) snapshots.set(service, saved);
  }
  const loginId = getPersistentLoginState(service).loginId;
  resetPersistentLoginState(service);
  updatePersistentLoginState(service, (current) => ({ ...current, authenticated: true, loginId }));
}

export function endPersistentLoginOnEnding(
  service: LoginKey,
  ending: PrefillLoginEnding,
  reason: string
): void {
  const state = getPersistentLoginState(service);
  const currentAttempt = state.loginAttempt ?? state.pendingChallenge?.loginAttempt ?? null;
  if (currentAttempt === null || currentAttempt !== ending.loginAttempt) return;
  if (ending.status === 'completed') markPersistentLoginAuthenticated(service);
  else if (
    ending.status === 'canceled' &&
    splitLoginKey(service).sessionId !== null &&
    state.loginId === null
  )
    resetPersistentLoginState(service);
  else resetPersistentLoginSessionReplaced(service, reason);
}

export function dropIfForeignPersistentOperation(
  service: LoginKey,
  challenge: CredentialChallenge
): boolean {
  const saved = readPersistentLoginClock(service);
  const expected = clocks.get(service)?.operationId ?? saved?.operationId ?? null;
  const incoming = challenge.operationId ?? null;
  if (expected === null || incoming === null || expected === incoming) return false;
  // Ignore a stale push when a live prompt is already on screen; clear only a record-backed wait.
  if (getPersistentLoginState(service).pendingChallenge === null) {
    if (!clocks.has(service) && saved) snapshots.set(service, saved);
    resetPersistentLoginState(service);
  }
  return true;
}

export function applyPersistentLoginChallenge(
  service: LoginKey,
  challenge: CredentialChallenge,
  messages: PersistentLoginMessages,
  sessionId?: string | null
): boolean {
  if (suspended) return false;
  const current = getPersistentLoginState(service);
  const session = sessionId !== undefined ? sessionId : current.sessionId;
  const active = clocks.get(service);
  const operationId = challenge.operationId ?? null;
  const stage = getAuthStage(challenge.credentialType);
  if (current.sessionId && current.sessionId !== session) return false;
  if (active?.operationId && operationId !== null && active.operationId !== operationId)
    return false;

  const { service: platform, sessionId: keySessionId } = splitLoginKey(service);
  const isPage = keySessionId !== null;
  const expiry = Date.parse(challenge.expiresAt);
  const stored = active ?? readPersistentLoginClock(service);
  const consumed =
    active !== undefined || sessionStore.removeItem(`persistent-login-deadline:${service}`);
  if (consumed) snapshots.delete(service);
  const codeBesideWait = challenge.duringPhoneApproval === true && !current.codeBoxOpen;
  const validShape =
    Boolean(session) &&
    typeof challenge.challengeId === 'string' &&
    Boolean(challenge.challengeId) &&
    stage !== null &&
    Number.isFinite(expiry) &&
    consumed &&
    (operationId === null || (typeof operationId === 'string' && Boolean(operationId.trim())));
  if (isPage && active === undefined && stored === null && validShape) {
    // Another tab never started this sign-in: display the prompt without owning or canceling it.
    const otherDeadline = Math.min(expiry, Date.now() + loginAttemptTimeoutMs(platform));
    const loginAttempt =
      typeof challenge.loginAttempt === 'number' ? challenge.loginAttempt : current.loginAttempt;
    notePageLoginAttempt(service, loginAttempt);
    clocks.set(service, {
      version: 1,
      deadline: otherDeadline,
      phoneDeadline: null,
      sessionId: session,
      operationId,
      challengeId: challenge.challengeId,
      loginId: null,
      loginAttempt,
      codeBoxOpen: current.codeBoxOpen,
      codeSentDuringPhoneWait: current.codeSentDuringPhoneWait
    });
    updatePersistentLoginState(service, (state) => ({
      ...state,
      pendingChallenge: challenge,
      loading: false,
      dismissed: state.dismissed,
      sessionId: session,
      loginId: null,
      loginAttempt,
      loginDeadline: otherDeadline,
      phoneDeadline: null,
      step: null,
      error: null,
      ...(codeBesideWait ? { phoneWaitCode: challenge } : {})
    }));
    armPersistentLoginTimeout(service, otherDeadline, messages);
    acknowledgeDeviceConfirmation(service, challenge, session!, messages.confirmationSendFailed);
    return true;
  }
  const matches =
    stored !== null &&
    (stored.sessionId === session || (active !== undefined && stored.sessionId === null)) &&
    (active !== undefined ||
      (operationId !== null
        ? stored.operationId === operationId
        : stored.challengeId === challenge.challengeId));
  if (!validShape || !matches) {
    if (current.step) retirePersistentLoginStep(service, current.step);
    clearPersistentLoginTimeout(service);
    clocks.delete(service);
    updatePersistentLoginState(service, (state) => ({
      ...state,
      pendingChallenge: challenge,
      sessionId: session,
      loading: false,
      dismissed: state.dismissed,
      loginDeadline: null,
      phoneDeadline: null,
      step: null,
      error: { text: messages.noResult }
    }));
    return false;
  }

  if (retiredChallengeIds.get(service)?.has(challenge.challengeId)) {
    acknowledgeDeviceConfirmation(service, challenge, session!, messages.confirmationSendFailed);
    return true;
  }

  if (
    codeBesideWait &&
    derivePersistentChallengeFlags(current.pendingChallenge, false).waitingForMobileConfirmation
  ) {
    // The phone approval keeps waiting, with its own deadline; the code is offered beside it.
    updatePersistentLoginState(service, (state) => ({ ...state, phoneWaitCode: challenge }));
    return true;
  }
  const submitted = current.step;
  const awaitingCodeAnswer =
    current.codeSentDuringPhoneWait &&
    challenge.challengeId === stored.challengeId &&
    challenge.credentialType === 'device-confirmation';
  // With no phone wait shown (a reload or a reopened window), the code ask is all the server still holds of the
  // wait, so it is shown as the wait below and keeps its clock.
  // Asked again after a code went in: that code was refused. The step tells it for a code sent since the page
  // loaded, `sentCodeStage` for one sent before a reload, and `codeSentDuringPhoneWait` for one sent beside the
  // phone approval before a reload.
  const refusedCode =
    isCodeStage(stage) &&
    ((submitted !== null &&
      submitted.stage === stage &&
      !submitted.challengeIds.has(challenge.challengeId)) ||
      (stored.sentCodeStage === stage && challenge.challengeId !== stored.challengeId) ||
      (challenge.duringPhoneApproval &&
        current.codeSentDuringPhoneWait &&
        challenge.challengeId !== current.pendingChallenge?.challengeId &&
        challenge.challengeId !== stored.challengeId))
      ? refusedCodeMessage(stage, messages)
      : null;

  const loginAttempt =
    typeof challenge.loginAttempt === 'number' ? challenge.loginAttempt : current.loginAttempt;
  notePageLoginAttempt(service, loginAttempt);
  const deadline = Math.min(stored.deadline, expiry);
  const nextPhoneDeadline =
    !isPage || current.loginId === null || current.codeBoxOpen
      ? null
      : challenge.credentialType === 'device-confirmation' || codeBesideWait
        ? (stored.phoneDeadline ??
          current.phoneDeadline ??
          Date.now() + STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS)
        : (stored.phoneDeadline ?? current.phoneDeadline ?? null);
  const nextStep =
    submitted && submitted.stage === stage && refusedCode === null
      ? {
          ...submitted,
          challengeIds: new Set([...submitted.challengeIds, challenge.challengeId])
        }
      : null;
  if (submitted && !nextStep) retirePersistentLoginStep(service, submitted);
  // A new ask answers the submitted step: a new stage, or a refused code asked again (a re-push of the
  // ask the step holds is not an answer). The username and password asks are two parts of one
  // credentials submit, whose answer comes after both; the username ask that answers a start is that
  // start's answer. A refused code below still lands in refusedCodeError.
  const answered = submitted !== null && !nextStep;
  const codeSentDuringPhoneWait =
    refusedCode !== null
      ? false
      : awaitingCodeAnswer
        ? true
        : answered
          ? false
          : current.codeSentDuringPhoneWait;
  clocks.set(service, {
    version: 1,
    deadline,
    phoneDeadline: nextPhoneDeadline,
    sessionId: session,
    operationId: stored.operationId ?? operationId,
    challengeId: challenge.challengeId,
    loginId: current.loginId,
    loginAttempt,
    codeBoxOpen: current.codeBoxOpen,
    codeSentDuringPhoneWait,
    // The same question again leaves a sent code unanswered; any other question answers it.
    sentCodeStage: challenge.challengeId === stored.challengeId ? stored.sentCodeStage : undefined
  });
  updatePersistentLoginState(service, (state) => {
    return {
      ...state,
      pendingChallenge: challenge,
      loading: nextStep !== null || awaitingCodeAnswer,
      dismissed: state.dismissed,
      sessionId: session,
      loginAttempt,
      loginDeadline: deadline,
      phoneDeadline: nextPhoneDeadline,
      step: nextStep,
      codeSentDuringPhoneWait,
      ...(answered ? { error: null, refusedCodeError: null } : {}),
      ...(codeBesideWait ? { phoneWaitCode: challenge } : {}),
      ...(refusedCode === null ? {} : { refusedCodeError: refusedCode })
    };
  });
  armPersistentLoginTimeout(service, deadline, messages);
  if (getPersistentLoginState(service).loginDeadline === null) return false;
  acknowledgeDeviceConfirmation(service, challenge, session!, messages.confirmationSendFailed);
  return true;
}

function subscribePersistentLoginState(service: LoginKey, listener: Listener): () => void {
  const set = listeners.get(service) ?? new Set<Listener>();
  set.add(listener);
  listeners.set(service, set);
  return () => {
    set.delete(listener);
  };
}

/** Resolves at the next write to this service's login state, so a submit waits on the pushes instead of asking again. */
export function waitForPersistentLoginChange(service: LoginKey): Promise<void> {
  return new Promise((resolve) => {
    const stop = subscribePersistentLoginState(service, () => {
      stop();
      resolve();
    });
  });
}

export function usePersistentLoginStoreState(service: LoginKey | null): PersistentLoginStoreState {
  return useSyncExternalStore(
    service === null
      ? () => () => undefined
      : (listener) => subscribePersistentLoginState(service, listener),
    () => (service === null ? INITIAL_PERSISTENT_LOGIN_STATE : getPersistentLoginState(service))
  );
}

/** The error that makes the account read "Login failed"; a failed cancel shows its text but is not one. */
export function getPersistentLoginFailure(state: PersistentLoginStoreState): string | null {
  return state.endReason === 'cancelFailed' || state.error === null ? null : state.error.text;
}

/** What a session's update says that can keep a refused Log in true. */
export interface LoginSessionState {
  authState: string;
  loginAttempt: number;
  loginEnding?: PrefillLoginEnding;
  activeRunCount?: number;
}

/** The last update of each login's session, kept so a refusal that comes after it can be weighed too. */
export const lastLoginSessions = new Map<LoginKey, LoginSessionState>();
const lastSavedLogins = new Map<LoginKey, PersistentIntegrationLoginAvailability>();
// The wait of a refusal nothing has confirmed. One per refusal: another answer that does not confirm it either
// must not start its few seconds again.
const refusalWaits = new WeakMap<SignInFailure, () => void>();

const CONTAINER_BUSY_KEY = 'errors.prefill.persistentContainerBusy';

/** Whether the last answers confirm the refusal `key`; undefined when it is not one that ends by itself. */
function isRefusalConfirmed(service: LoginKey, key: string): boolean | undefined {
  const session = lastLoginSessions.get(service);
  switch (key) {
    case 'errors.prefill.loginInProgress':
      // The server keeps the last ending while the next attempt runs, so only this attempt's own ending counts.
      return (
        session !== undefined &&
        session.authState !== 'NotAuthenticated' &&
        session.authState !== 'Authenticated' &&
        session.loginEnding?.loginAttempt !== session.loginAttempt
      );
    case 'errors.prefill.prefillRunning':
      return (session?.activeRunCount ?? 0) > 0;
    // A sign-out of the container: no update names it, and one that fails sends none.
    case CONTAINER_BUSY_KEY:
      return false;
  }
  const reason = LOGIN_IN_USE_REASONS.get(key);
  return reason === undefined ? undefined : lastSavedLogins.get(service)?.reason === reason;
}

function dropPersistentLoginError(service: LoginKey, refusal: SignInFailure): void {
  // Only the failure this was about: a newer one can have taken its place.
  if (getPersistentLoginState(service).error !== refusal) return;
  updatePersistentLoginState(service, (current) => ({ ...current, error: null }));
}

/**
 * Ends the shown refusal once what it names is over. Runs after a refusal is written and after each answer that can
 * confirm one. An answer that confirms it writes nothing: every new entry adds the failure to the activity log again.
 */
export function settlePersistentLoginRefusal(service: LoginKey): void {
  const refusal = getPersistentLoginState(service).error;
  if (!refusal?.key) return;
  const confirmed = isRefusalConfirmed(service, refusal.key);
  if (confirmed === undefined) return;
  if (confirmed) {
    refusalWaits.get(refusal)?.();
    refusalWaits.delete(refusal);
  } else if (refusalWaits.has(refusal)) return;
  const stop = endPassingRefusal(refusal, confirmed, () =>
    dropPersistentLoginError(service, refusal)
  );
  if (stop) refusalWaits.set(refusal, stop);
}

/** Notes the update of a login's session, or null once nobody listens for the next one. */
export function notePersistentLoginSession(
  service: LoginKey,
  session: LoginSessionState | null
): void {
  if (session === null) lastLoginSessions.delete(service);
  else lastLoginSessions.set(service, session);
  const refusal = getPersistentLoginState(service).error;
  if (session?.authState === 'NotAuthenticated' && refusal?.key === CONTAINER_BUSY_KEY)
    dropPersistentLoginError(service, refusal);
  settlePersistentLoginRefusal(service);
}

/** Notes what the server says of the app's own login, which "Use saved login" signs in with. */
export function noteSavedLogin(
  service: LoginKey,
  availability: PersistentIntegrationLoginAvailability
): void {
  lastSavedLogins.set(service, availability);
  settlePersistentLoginRefusal(service);
}

/**
 * Plain (non-hook) read of whether a service has a login actively in flight - the same
 * `loading || pendingChallenge !== null` check `PersistentLoginHost` uses to decide whether a
 * reported stop is real. Exposed for callers outside a component's render (e.g. a loop over every
 * service inside an effect body) that cannot call the `usePersistentLoginStoreState` hook there.
 */
export function hasActivePersistentLogin(service: LoginKey): boolean {
  const state = getPersistentLoginState(service);
  return state.loading || state.pendingChallenge !== null;
}

export function hasPersistentLoginIntent(service: LoginKey): boolean {
  return requestedLoginStarts.has(service) || hasActivePersistentLogin(service);
}

/**
 * Plain (non-hook) read of whether the user explicitly hid this service's auth modal
 * (`dismissModal`) without canceling the login. Used by the reconcile effect so it never
 * re-surfaces a challenge the user just closed - reconcile is for restoring state lost to a
 * reload/unmount, not for undoing an explicit dismiss.
 */
export function isPersistentLoginDismissed(service: LoginKey): boolean {
  return getPersistentLoginState(service).dismissed;
}

/**
 * Plain (non-hook) read of the sessionId a service's in-flight login is currently pinned to.
 * Used by the SignalR credential-challenge handler
 * (`usePersistentLoginChallengeSignalR`), which runs outside render and cannot subscribe via
 * `usePersistentLoginStoreState`: it fences an incoming push against this pin so a challenge for
 * an already-superseded session can never be applied, even if the caller's own `containersByService`
 * (React state, refreshed on its own cadence) is momentarily stale and would otherwise let the same
 * stale push through.
 */
export function getPersistentLoginSessionId(service: LoginKey): string | null {
  return getPersistentLoginState(service).sessionId;
}

function notifyLoginAttempt(service: LoginKey): void {
  loginAttemptListeners.get(service)?.forEach((listener) => listener());
}

function subscribeLoginAttempt(service: LoginKey, listener: Listener): () => void {
  const set = loginAttemptListeners.get(service) ?? new Set<Listener>();
  set.add(listener);
  loginAttemptListeners.set(service, set);
  return () => {
    set.delete(listener);
  };
}

/**
 * Bumped once per explicit "Log in" click (ScheduledPrefillConfigModal's `handlePersistentLogin`),
 * independent of whether `persistentLoginTarget`'s value actually changes. Setting the target to a
 * service it already points at (a dismissed-but-still-pending challenge, or a wedge where `start()`
 * settled with nothing) is a same-value no-op for React, so an already-mounted login component would
 * otherwise never see the click. Its autostart effect watches this nonce instead of firing only once
 * per mount, so an explicit click always reaches `beginLogin` again.
 */
export function requestPersistentLoginAttempt(service: LoginKey): void {
  const nonce = (loginAttemptCounters.get(service) ?? 0) + 1;
  loginAttemptCounters.set(service, nonce);
  const current = getPersistentLoginState(service);
  if (current.dismissed) {
    states.set(service, { ...current, dismissed: false });
    notify(service);
  }
  notifyLoginAttempt(service);
}

/** Reads the nonce `requestPersistentLoginAttempt` bumps - see its doc comment for why this exists
 *  as a hook a login component subscribes to, rather than a one-shot mount ref alone. */
export function usePersistentLoginRequestNonce(service: LoginKey): number {
  return useSyncExternalStore(
    (listener) => subscribeLoginAttempt(service, listener),
    () => loginAttemptCounters.get(service) ?? 0
  );
}

// Highest login-attempt nonce (see loginAttemptCounters above) that has already triggered exactly
// one beginLogin() attempt for a service. -1 means "nothing consumed yet", so nonce 0 (the value
// before any explicit click ever happens this session) still attempts once - matching the old
// per-component ref's null-sentinel behavior, which is what lets a reconciled/resumed challenge
// reveal itself on mount without a click. Deliberately NOT cleared by resetPersistentLoginState,
// for the same reason loginAttemptCounters isn't: it tracks nonce VALUES already acted on, not
// login-flow state, and a stale service that later starts fresh still must not re-attempt a nonce
// it already consumed.
const consumedLoginAttemptNonces = new Map<LoginKey, number>();

/**
 * Attempts to consume `nonce` for `service`. Returns true exactly once per nonce value - the first
 * caller (any component instance, across any number of remounts) to observe a given nonce gets
 * true and should proceed with `beginLogin()`; every subsequent observation of that same (or an
 * older) nonce - including from a component that just remounted, losing its own local state -
 * gets false. This is what closes the diagnostic §2 wedge: a `PersistentLoginHost` remount used to
 * reset a per-component ref and let an already-settled nonce re-fire `start()` with no user click;
 * consuming the nonce here instead, in the module-level store, survives the remount.
 */
export function consumeLoginAttemptNonce(service: LoginKey, nonce: number): boolean {
  if (
    nonce !== (loginAttemptCounters.get(service) ?? 0) ||
    getPersistentLoginState(service).dismissed
  ) {
    return false;
  }
  const consumed = consumedLoginAttemptNonces.get(service) ?? -1;
  if (nonce <= consumed) {
    return false;
  }
  consumedLoginAttemptNonces.set(service, nonce);
  return true;
}

/**
 * Peek-only companion to `consumeLoginAttemptNonce`: true when a login-attempt nonce has been
 * bumped (an explicit "Log in" click happened, or this is a fresh service that has never consumed
 * its initial nonce 0) but not yet consumed by any login component this session. Does not mutate
 * `consumedLoginAttemptNonces` - only `consumeLoginAttemptNonce` itself does that, exactly once per
 * nonce. Used by `PersistentLoginHost` to derive `autoStart` structurally instead of hardcoding it,
 * alongside `pendingChallenge !== null` (an already reconcile-confirmed cached challenge) - see its
 * doc comment for why either signal alone is what makes auto-firing `beginLogin()` legitimate.
 *
 * `nonce` defaults to a live Map read, but callers that already hold a value subscribed via
 * `usePersistentLoginRequestNonce` should pass it explicitly - this function itself is not
 * reactive, so a caller relying only on the default would need its own re-render trigger to ever
 * observe a bump.
 */
export function hasUnconsumedLoginAttempt(
  service: LoginKey,
  nonce: number = loginAttemptCounters.get(service) ?? 0
): boolean {
  if (
    nonce !== (loginAttemptCounters.get(service) ?? 0) ||
    getPersistentLoginState(service).dismissed
  ) {
    return false;
  }
  const consumed = consumedLoginAttemptNonces.get(service) ?? -1;
  return nonce > consumed;
}

export function isPersistentLoginCanceled(service: LoginKey): boolean {
  return cancelFlags.get(service)?.current ?? false;
}

export function setPersistentLoginCanceled(service: LoginKey, canceled: boolean): void {
  const flag = cancelFlags.get(service);
  if (flag) {
    flag.current = canceled;
  } else {
    cancelFlags.set(service, { current: canceled });
  }
}

/** Service-scoped (not component-instance-scoped) in-flight start() dedup, so a remount can never
 *  fire a second daemon login while a first one from a prior mount is still awaiting its challenge. */
export function getPersistentLoginStartPromise(
  service: LoginKey
): Promise<CredentialChallenge | null> | null {
  return startPromises.get(service) ?? null;
}

export function setPersistentLoginStartPromise(
  service: LoginKey,
  promise: Promise<CredentialChallenge | null> | null
): void {
  if (promise) {
    startPromises.set(service, promise);
  } else {
    startPromises.delete(service);
  }
}

type PersistentLoginReconcileResult =
  | 'authenticated'
  | 'challenge'
  | 'ended'
  | 'empty'
  | 'none'
  | 'unavailable';

/**
 * Used when the config modal reopens (or on first load): asks the backend for the CACHED pending
 * challenge without ever issuing a fresh daemon login (see the pending-challenge cache in
 * PersistentPrefillController/DaemonSession) and hydrates the store when one is found, so a login
 * survives a full page reload, not just a component remount. Transport failure remains a best-effort
 * probe miss; a cached challenge without matching clock authority exposes the admission error.
 *
 * `sessionId` is now REQUIRED by the challenge GET -
 * the caller passes the currently-known container's session id (`PersistentPrefillContainerDto.sessionId`,
 * already loaded for the reconcile effect's own running/authenticated checks). A 409
 * `session_replaced` here (the container list was momentarily stale) is just another "no pending
 * login" outcome for this best-effort probe, not a special case - the catch-all below covers it.
 */
export async function reconcilePersistentLoginFromServer(
  service: LoginKey,
  sessionId: string,
  messages: PersistentLoginMessages,
  formatEnding?: (ending: PrefillLoginEnding) => string
): Promise<PersistentLoginReconcileResult> {
  if (suspended) return 'none';
  const isPage = splitLoginKey(service).sessionId !== null;
  const pushCounts = isPage ? sessionPushCounts : pushedStepCounts;
  const pushCount = pushCounts.get(service);
  const epoch = getPersistentLoginEpoch(service);
  const saved = clocks.get(service) ?? readPersistentLoginClock(service);
  const attempt = getPersistentLoginState(service).loginAttempt ?? saved?.loginAttempt ?? null;
  try {
    const response = await ApiService.getPersistentChallenge(service, sessionId, attempt);
    if (suspended || getPersistentLoginEpoch(service) !== epoch) return 'none';
    // The answer is older than what was pushed since. A container's window still opens, for the pushed step.
    if (pushCounts.get(service) !== pushCount) return isPage ? 'none' : 'challenge';
    const responseSession = extractPersistentSessionId(response);
    if (responseSession !== null && responseSession !== sessionId) return 'none';
    if (typeof response === 'object' && response !== null && 'loginEnding' in response) {
      const ending = response.loginEnding;
      if (notePageLoginAttempt(service, ending.loginAttempt)) return 'none';
      if (!clocks.has(service) && saved?.sessionId === sessionId) snapshots.set(service, saved);
      if (!formatEnding) return 'none';
      endPersistentLoginOnEnding(service, ending, formatEnding(ending));
      return 'ended';
    }
    if (isPersistentLoginAuthenticatedResponse(response)) {
      if (startPromises.has(service) && startAttemptFloors.has(service)) return 'none';
      markPersistentLoginAuthenticated(service, sessionId);
      return 'authenticated';
    }
    if (isPersistentLoginCredentialChallenge(response)) {
      if (notePageLoginAttempt(service, response.loginAttempt, false, true)) return 'none';
      if (clocks.has(service) && dropIfForeignPersistentOperation(service, response)) return 'none';
      const admitted = applyPersistentLoginChallenge(
        service,
        response,
        messages,
        extractPersistentSessionId(response) ?? sessionId
      );
      return admitted ? 'challenge' : 'unavailable';
    }
    if (response === undefined || response === null) return 'empty';
    return 'none';
  } catch {
    return 'none';
  }
}
