// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect } from 'react';
import { useTranslation } from 'react-i18next';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type { EventHandler } from '@contexts/SignalRContext/types';
import type {
  LoginKey,
  PersistentPrefillContainerDto,
  PersistentPrefillServiceId
} from '@components/features/prefill/persistentPrefillTypes';
import type { TFunction } from 'i18next';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import ApiService from '@services/api.service';
import type { CredentialChallenge } from '@/types';
import { SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS } from './constants';
import { getPersistentServiceId } from './scheduledPrefillPlatformUi';
import {
  getPersistentPrefillAuthStateChangedEvent,
  getPersistentPrefillCredentialChallengeEvent,
  getPersistentPrefillSessionUpdatedEvent
} from './persistentPrefillSignalREvents';
import { splitLoginKey } from '@components/features/prefill/persistentPrefillConstants';
import {
  applyPersistentLoginChallenge,
  dropIfForeignPersistentOperation,
  endPersistentLoginOnEnding,
  getPersistentLoginSessionId,
  getPersistentLoginStartPromise,
  getPersistentLoginStartRequest,
  getPersistentLoginState,
  hasPersistentLoginIntent,
  isPersistentLoginAuthenticatedResponse,
  isPersistentLoginCredentialChallenge,
  lastLoginSessions,
  markPersistentLoginAuthenticated,
  notePersistentLoginSession,
  notePageLoginAttempt,
  persistentLoginMessages,
  pushedStepCounts,
  readPersistentLoginClock,
  resetPersistentLoginState,
  sessionPushCounts,
  updatePersistentLoginState,
  type LoginSessionState,
  type PersistentLoginWaitKey
} from './persistentLoginStore';

const LOGIN_REQUIRED_SERVICE_IDS: readonly PersistentPrefillServiceId[] =
  SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS.map(getPersistentServiceId);

// Shared sessionId fence: only act on an event whose session matches the currently known
// container for the service AND the login store's pinned session (when pinned). Drops a stale
// event or a concurrent guest login for the same platform.
function sessionMatches(
  containersByService: Map<PersistentPrefillServiceId, PersistentPrefillContainerDto>,
  serviceId: PersistentPrefillServiceId,
  eventSessionId: string
): boolean {
  const container = containersByService.get(serviceId);
  if (!container || container.sessionId !== eventSessionId) {
    return false;
  }
  const saved = readPersistentLoginClock(serviceId);
  if (!hasPersistentLoginIntent(serviceId) && saved?.sessionId !== eventSessionId) {
    return false;
  }
  const pinnedSessionId = getPersistentLoginSessionId(serviceId);
  const requestedSessionId = getPersistentLoginStartRequest(serviceId)?.sessionId;
  return (pinnedSessionId ?? requestedSessionId ?? saved?.sessionId) === eventSessionId;
}

function writeLoginWaitKey(serviceId: LoginKey, loginWaitKey: PersistentLoginWaitKey | null): void {
  if (getPersistentLoginState(serviceId).loginWaitKey !== loginWaitKey)
    updatePersistentLoginState(serviceId, (current) => ({ ...current, loginWaitKey }));
}

interface CredentialChallengePayload {
  sessionId: string;
  challenge: CredentialChallenge;
}

interface AuthStateChangedPayload {
  sessionId: string;
  authState: string;
  loginAttempt: number;
}

interface UpdatedSession extends LoginSessionState {
  id: string;
  loginWaitKey?: PersistentLoginWaitKey | null;
}

/** Handles one pushed credential challenge for a sign-in key after session matching. */
export function handleLoginChallenge(
  key: LoginKey,
  event: CredentialChallengePayload,
  t: TFunction
): void {
  if (notePageLoginAttempt(key, event.challenge.loginAttempt, false, true)) {
    return;
  }
  if (splitLoginKey(key).sessionId !== null) {
    sessionPushCounts.set(key, (sessionPushCounts.get(key) ?? 0) + 1);
  }
  if (dropIfForeignPersistentOperation(key, event.challenge)) {
    return;
  }
  pushedStepCounts.set(key, (pushedStepCounts.get(key) ?? 0) + 1);
  applyPersistentLoginChallenge(
    key,
    event.challenge,
    persistentLoginMessages(t, key),
    event.sessionId
  );
}

/** Handles one pushed auth-state change for a sign-in key after session matching. */
export function handleLoginAuthState(key: LoginKey, event: AuthStateChangedPayload): void {
  if (notePageLoginAttempt(key, event.loginAttempt, event.authState === 'Authenticated')) {
    return;
  }
  const isPage = splitLoginKey(key).sessionId !== null;
  if (event.authState === 'Authenticated') {
    if (isPage) sessionPushCounts.set(key, (sessionPushCounts.get(key) ?? 0) + 1);
    markPersistentLoginAuthenticated(key, event.sessionId);
    return;
  }
  if (isPage && event.authState === 'NotAuthenticated') {
    sessionPushCounts.set(key, (sessionPushCounts.get(key) ?? 0) + 1);
    if (getPersistentLoginState(key).authenticated) {
      updatePersistentLoginState(key, (current) => ({ ...current, authenticated: false }));
    }
  }
}

/** Handles one pushed session update for a sign-in key after session matching. */
export function handleLoginSession(key: LoginKey, session: UpdatedSession, t: TFunction): void {
  const isPage = splitLoginKey(key).sessionId !== null;
  if (isPage) {
    notePersistentLoginSession(key, session);
    if (notePageLoginAttempt(key, session.loginAttempt, session.authState === 'Authenticated')) {
      return;
    }
    if (session.authState === 'Authenticated') {
      sessionPushCounts.set(key, (sessionPushCounts.get(key) ?? 0) + 1);
      if (!getPersistentLoginState(key).authenticated) {
        markPersistentLoginAuthenticated(key, session.id);
      }
      return;
    }
    if (getPersistentLoginState(key).authenticated) {
      updatePersistentLoginState(key, (current) => ({ ...current, authenticated: false }));
    }
    if (session.authState === 'NotAuthenticated') {
      sessionPushCounts.set(key, (sessionPushCounts.get(key) ?? 0) + 1);
      const saved = readPersistentLoginClock(key);
      const current = getPersistentLoginState(key);
      if (
        current.pendingChallenge === null &&
        ((saved !== null && saved.loginAttempt === null) ||
          (getPersistentLoginStartPromise(key) === null &&
            current.loading &&
            current.loginAttempt === null))
      ) {
        resetPersistentLoginState(key);
        return;
      }
    }
  } else {
    sessionPushCounts.set(key, (sessionPushCounts.get(key) ?? 0) + 1);
  }
  if (session.loginWaitKey !== undefined) {
    writeLoginWaitKey(key, session.loginWaitKey);
  }
  if (!session.loginEnding) {
    return;
  }
  endPersistentLoginOnEnding(
    key,
    session.loginEnding,
    t(session.loginEnding.stageKey, session.loginEnding.context ?? {})
  );
}

interface UsePersistentLoginChallengeSignalROptions {
  /** When false, listeners are not registered. */
  enabled: boolean;
  /** Current persistent container per service, used to filter events by sessionId. */
  containersByService: Map<PersistentPrefillServiceId, PersistentPrefillContainerDto>;
}

/**
 * Delivers daemon credential challenges (username/2FA/device-code/etc.) into the persistent login
 * store the instant the daemon emits them, via the same CredentialChallenge event family the
 * mapping-flow live login already listens for - PrefillDaemonServiceBase.Notifications.cs now
 * mirrors it to this hub too, alongside AuthStateChanged/SessionUpdated. The REST challenge read
 * (getPersistentChallenge) is no longer a poll: it runs once when the connection comes back, to pick up
 * whatever was pushed while the socket was down.
 *
 * Filters by sessionId against the currently known persistent container for the service, so a
 * concurrent guest login for the same platform (a different session, same event family) can never
 * leak its challenge into the admin's persistent login flow, and a stale event for a service with
 * no login pending is silently ignored.
 *
 * `containersByService` is React state that
 * refreshes on its own cadence, so at the exact moment of a stop-then-start race it can itself
 * still report the just-replaced session for a beat. Once the login store has pinned a sessionId
 * (from this login flow's own login/challenge response - see `applyPersistentLoginChallenge`),
 * that pin is checked too and wins over a stale container lookup: a push for any other session id
 * is dropped even if `containersByService` hasn't caught up yet.
 */
export function usePersistentLoginChallengeSignalR({
  enabled,
  containersByService
}: UsePersistentLoginChallengeSignalROptions): void {
  const { on, off, isConnected } = useSignalR();
  const { t } = useTranslation();

  useEffect(() => {
    if (!enabled) {
      return;
    }

    const handlers = LOGIN_REQUIRED_SERVICE_IDS.flatMap((serviceId) => {
      const challengeEvent = getPersistentPrefillCredentialChallengeEvent(serviceId);
      const challengeHandler: EventHandler = (payload) => {
        const event = payload as CredentialChallengePayload;
        if (!sessionMatches(containersByService, serviceId, event.sessionId)) {
          return;
        }
        handleLoginChallenge(serviceId, event, t);
      };

      // AuthStateChanged: Authenticated is the reliable, event-driven completion signal (the daemon
      // logged in - e.g. the user just approved a Steam mobile device-confirmation on their phone).
      // Without this listener the persistent flow had NO event path to completion and relied solely
      // on the REST challenge poll, which could miss the transition, so the modal stayed on
      // "Waiting for Confirmation" even though the daemon was already logged in.
      const authEvent = getPersistentPrefillAuthStateChangedEvent(serviceId);
      const authHandler: EventHandler = (payload) => {
        const event = payload as AuthStateChangedPayload;
        if (!sessionMatches(containersByService, serviceId, event.sessionId)) {
          return;
        }
        handleLoginAuthState(serviceId, event);
      };

      const sessionUpdatedEvent = getPersistentPrefillSessionUpdatedEvent(serviceId);
      const sessionUpdatedHandler: EventHandler = (message) => {
        const session = message as UpdatedSession;
        // Also while no sign-in of this window waits: a refused Log in shows what holds the container.
        if (containersByService.get(serviceId)?.sessionId === session.id)
          notePersistentLoginSession(serviceId, session);
        if (!sessionMatches(containersByService, serviceId, session.id)) return;
        handleLoginSession(serviceId, session, t);
      };

      on(challengeEvent, challengeHandler);
      on(authEvent, authHandler);
      on(sessionUpdatedEvent, sessionUpdatedHandler);
      return [
        { eventName: challengeEvent, handler: challengeHandler },
        { eventName: authEvent, handler: authHandler },
        { eventName: sessionUpdatedEvent, handler: sessionUpdatedHandler }
      ];
    });

    return () => {
      for (const { eventName, handler } of handlers) {
        off(eventName, handler);
      }
    };
  }, [enabled, on, off, containersByService, t]);

  // Once nobody listens, no update can end a refusal that one has confirmed.
  useEffect(() => {
    if (!enabled) return;
    return () => {
      for (const serviceId of LOGIN_REQUIRED_SERVICE_IDS)
        notePersistentLoginSession(serviceId, null);
    };
  }, [enabled]);

  // The pushes above are the only way a waiting sign-in moves; after a reconnect, whatever was pushed while the socket was
  // down is read once. A failed read leaves the dialog to the next push or its own deadline.
  useReconnectRefetch(isConnected, () => {
    if (!enabled) return;
    const messages = persistentLoginMessages(t);
    for (const serviceId of LOGIN_REQUIRED_SERVICE_IDS) {
      const sessionId = getPersistentLoginSessionId(serviceId);
      const state = getPersistentLoginState(serviceId);
      const loginAttempt = state.loginAttempt ?? state.pendingChallenge?.loginAttempt ?? null;
      if (!sessionId || loginAttempt === null) continue;
      const pushedSteps = pushedStepCounts.get(serviceId);
      void ApiService.getPersistentChallenge(serviceId, sessionId, loginAttempt).then(
        (response) => {
          if (getPersistentLoginSessionId(serviceId) !== sessionId) return;
          if (pushedStepCounts.get(serviceId) !== pushedSteps) return;
          if (isPersistentLoginAuthenticatedResponse(response))
            markPersistentLoginAuthenticated(serviceId, sessionId);
          else if (isPersistentLoginCredentialChallenge(response)) {
            if (dropIfForeignPersistentOperation(serviceId, response)) return;
            applyPersistentLoginChallenge(serviceId, response, messages, sessionId);
          } else if (typeof response === 'object' && response !== null && 'loginEnding' in response)
            endPersistentLoginOnEnding(
              serviceId,
              response.loginEnding,
              t(response.loginEnding.stageKey, response.loginEnding.context ?? {})
            );
        },
        () => undefined
      );
    }

    // What a waiting Log in waits for arrives only with a session push, and no challenge exists yet
    // to read it from, so the session itself is read. So is one whose Log in was refused for a reason
    // the server named, which can be over by now.
    const waiting = LOGIN_REQUIRED_SERVICE_IDS.flatMap((serviceId) => {
      const sessionId = containersByService.get(serviceId)?.sessionId;
      return sessionId &&
        (sessionMatches(containersByService, serviceId, sessionId) ||
          getPersistentLoginState(serviceId).error?.key !== undefined)
        ? [
            {
              serviceId,
              sessionId,
              pushes: sessionPushCounts.get(serviceId) ?? 0,
              last: lastLoginSessions.get(serviceId)
            }
          ]
        : [];
    });
    if (waiting.length === 0) return;
    void ApiService.getActivePrefillSessions().then(
      (sessions) => {
        for (const { serviceId, sessionId, pushes, last } of waiting) {
          // A session the caller may not see is left out of the answer, which says nothing about its key.
          const session = sessions.find((candidate) => candidate.id === sessionId);
          // An update that came during the read is newer than its answer.
          if (session && lastLoginSessions.get(serviceId) === last)
            notePersistentLoginSession(serviceId, session);
          if (
            !session ||
            (sessionPushCounts.get(serviceId) ?? 0) !== pushes ||
            !sessionMatches(containersByService, serviceId, sessionId)
          )
            continue;
          writeLoginWaitKey(serviceId, session.loginWaitKey ?? null);
        }
      },
      () => undefined
    );
  });
}
