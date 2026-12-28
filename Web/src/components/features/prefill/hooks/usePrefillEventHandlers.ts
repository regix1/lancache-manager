// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import type { HubConnection } from '@microsoft/signalr';
import type { PrefillSessionDto } from '../types';
import type { DaemonAuthState } from '@/types/operations';
import type { CredentialChallenge } from '@/types';
import type { GameServiceId } from '@/types/gameService';
import type { LogEntryType } from '../ActivityLog.utils';
import { PERSISTENT_PREFILL_SERVICES } from '../persistentPrefillConstants';
import type { LoginKey } from '../persistentPrefillTypes';
import {
  handleLoginAuthState,
  handleLoginChallenge,
  handleLoginSession
} from '@components/features/management/schedules/scheduled-prefill/usePersistentLoginChallengeSignalR';
import {
  getPersistentLoginState,
  hasActivePersistentLogin,
  persistentLoginMessages,
  reconcilePersistentLoginFromServer,
  restorePersistentLoginClock
} from '@components/features/management/schedules/scheduled-prefill/persistentLoginStore';
import i18n from '@/i18n';
import { getEventName } from './prefillConstants';
import {
  getPrefillRunReasonKey,
  supportsConcurrentPrefill,
  type PrefillRun,
  type PrefillProgress
} from './prefillTypes';

/** Maps a Prefill page service and session to its sign-in store key, or null for anonymous services. */
export function getPrefillLoginKey(
  serviceId: GameServiceId,
  sessionId: string | null
): LoginKey | null {
  if (!sessionId || (serviceId !== 'steam' && serviceId !== 'epic' && serviceId !== 'xbox')) {
    return null;
  }
  const entry = PERSISTENT_PREFILL_SERVICES.find((item) => item.key === serviceId);
  return entry ? `${entry.service}:${sessionId}` : null;
}

interface UsePrefillEventHandlersOptions {
  applyRunProgress?: (progress: PrefillProgress) => void;
  addLog: (type: LogEntryType, message: string, details?: string) => void;
  onAuthStateChanged: (state: DaemonAuthState) => void;
  setSession: React.Dispatch<React.SetStateAction<PrefillSessionDto | null>>;
  setTimeRemaining: React.Dispatch<React.SetStateAction<number>>;
  setIsLoggedIn: React.Dispatch<React.SetStateAction<boolean>>;
  /** Clears a create failure once the server has subscribed the session it made. */
  setCreateSessionError: React.Dispatch<React.SetStateAction<string | null>>;
  /** Drops a session the server has ended and returns the page to its start. */
  endSession: () => void;
  sessionRef: React.RefObject<PrefillSessionDto | null>;
  serviceId: GameServiceId;
  /** Reads the session's run list and binds the live bar. */
  rehydratePrefillProgress: (sessionId: string) => Promise<void>;
}

/**
 * Registers SignalR event handlers for the prefill feature.
 * This is a plain function (not a hook) so it can be called from callbacks.
 */
export function registerPrefillEventHandlers(
  connection: HubConnection,
  options: UsePrefillEventHandlersOptions
): void {
  const {
    addLog,
    onAuthStateChanged,
    setSession,
    setTimeRemaining,
    setIsLoggedIn,
    setCreateSessionError,
    endSession,
    sessionRef,
    serviceId,
    rehydratePrefillProgress
  } = options;

  const t = i18n.t.bind(i18n);

  // Handle auth state changes from backend. Another session's sign-in is not this tab's.
  connection.on(
    getEventName('AuthStateChanged', serviceId),
    ({
      sessionId,
      authState,
      loginAttempt
    }: {
      sessionId: string;
      authState: DaemonAuthState;
      loginAttempt: number;
    }) => {
      if (sessionId !== sessionRef.current?.id) return;
      const key = getPrefillLoginKey(serviceId, sessionId);
      if (key !== null) {
        handleLoginAuthState(key, { sessionId, authState, loginAttempt });
        if (authState === 'Authenticated' && !getPersistentLoginState(key).authenticated) return;
      }
      onAuthStateChanged(authState);
    }
  );

  connection.on(
    getEventName('CredentialChallenge', serviceId),
    (event: { sessionId: string; challenge: CredentialChallenge }) => {
      if (event.sessionId !== sessionRef.current?.id) return;
      const key = getPrefillLoginKey(serviceId, event.sessionId);
      if (key !== null) handleLoginChallenge(key, event, t);
    }
  );

  // Handle session subscribed confirmation. Every subscribe that works sends it (a reconnect, the
  // rebuild's adoption, a visibility resync), so an earlier create failure no longer describes the page.
  connection.on(getEventName('SessionSubscribed', serviceId), (session: PrefillSessionDto) => {
    sessionRef.current = session;
    setSession(session);
    setTimeRemaining(Math.max(0, Math.floor((Date.parse(session.expiresAt) - Date.now()) / 1000)));
    setIsLoggedIn(session.authState === 'Authenticated');
    setCreateSessionError(null);
    const key = getPrefillLoginKey(serviceId, session.id);
    if (key === null) return;
    handleLoginSession(key, session, t);
    const messages = persistentLoginMessages(t, key);
    restorePersistentLoginClock(key, session.id, messages);
    if (
      hasActivePersistentLogin(key) ||
      (session.authState !== 'NotAuthenticated' && session.authState !== 'Authenticated')
    ) {
      void reconcilePersistentLoginFromServer(key, session.id, messages, (ending) =>
        t(ending.stageKey, ending.context ?? {})
      );
    }
  });

  // Handle session ended (sent to session owner). A connection can still be subscribed to a session
  // whose stop is being retried after this tab moved on, so only the held session's notice ends it.
  connection.on(
    getEventName('SessionEnded', serviceId),
    ({ sessionId, reasonKey }: { sessionId: string; reasonKey: string }) => {
      if (sessionId !== sessionRef.current?.id) return;
      addLog('warning', t('prefill.log.sessionEnded', { reason: t(reasonKey) }));
      endSession();
    }
  );

  // Handle prefill progress updates
  connection.on(
    getEventName('PrefillProgress', serviceId),
    ({
      sessionId,
      progress
    }: {
      sessionId: string;
      progress: PrefillProgress & { totalApps: number };
    }) => {
      if (progress.operationId && progress.daemonInstanceId) {
        if (sessionRef.current?.id === sessionId) options.applyRunProgress?.(progress);
      }
    }
  );

  // Handle status changes
  connection.on(
    getEventName('StatusChanged', serviceId),
    ({
      status
    }: {
      sessionId: string;
      status: { status: string; isInitialized?: boolean | null };
    }) => {
      // Only a status read says whether the daemon is ready; a pushed status leaves it unset.
      if (typeof status.isInitialized === 'boolean') {
        addLog(
          'info',
          t('prefill.log.statusMessage', {
            message: t(
              status.isInitialized
                ? 'signalr.prefill.daemonInitialized'
                : 'signalr.prefill.daemonNotInitialized'
            )
          })
        );
      }
    }
  );

  // Handle prefill state changes
  connection.on(
    getEventName('PrefillStateChanged', serviceId),
    ({
      sessionId: stateSessionId,
      state,
      operationId,
      daemonInstanceId,
      run
    }: {
      sessionId: string;
      state: string;
      operationId?: string;
      daemonInstanceId?: string;
      /** The ended run, sent with every per-run event; its reason is what the run card shows. */
      run: PrefillRun;
    }) => {
      if (operationId && daemonInstanceId) {
        if (sessionRef.current?.id !== stateSessionId) return;
        if (state === 'failed') {
          const reasonKey = getPrefillRunReasonKey(run.snapshot.reason, serviceId);
          if (reasonKey) addLog('error', t(reasonKey));
        }
        void rehydratePrefillProgress(stateSessionId);
      }
    }
  );

  // Handle daemon session updates
  connection.on(getEventName('DaemonSessionCreated', serviceId), (session: PrefillSessionDto) => {
    setSession((currentSession) => {
      if (currentSession && session.id === currentSession.id) {
        setTimeRemaining(
          Math.max(0, Math.floor((Date.parse(session.expiresAt) - Date.now()) / 1000))
        );
        return session;
      }
      return currentSession;
    });
  });

  connection.on(getEventName('DaemonSessionUpdated', serviceId), (session: PrefillSessionDto) => {
    setSession((currentSession) => {
      if (currentSession && session.id === currentSession.id) {
        setTimeRemaining(
          Math.max(0, Math.floor((Date.parse(session.expiresAt) - Date.now()) / 1000))
        );
        return session;
      }
      return currentSession;
    });
    // The update's runs only merge into the card, so a run a reset deleted leaves only through the run list.
    // A session whose features are not known yet has no run list to read.
    if (sessionRef.current?.id === session.id) {
      const key = getPrefillLoginKey(serviceId, session.id);
      if (key !== null) handleLoginSession(key, session, t);
      if (supportsConcurrentPrefill(session)) void rehydratePrefillProgress(session.id);
    }
  });

  connection.onreconnecting(() => {
    addLog('warning', t('prefill.log.connectionLostReconnecting'));
  });

  connection.onreconnected(async () => {
    addLog('success', t('prefill.log.reconnected'));
    const currentSession = sessionRef.current;
    if (currentSession) {
      try {
        await connection.invoke('SubscribeToSessionAsync', currentSession.id);
      } catch {
        // A failed or slow reply does not end the session; only a server that no longer lists it has ended it.
        // A session it still lists is subscribed once more, because run events go only to subscribers.
        if (connection.state !== 'Connected') return;
        try {
          const listed = await connection.invoke<PrefillSessionDto[]>('GetMySessions');
          if (!listed.some((entry: PrefillSessionDto) => entry.id === currentSession.id)) {
            addLog('warning', t('prefill.log.sessionEndedOnServer'));
            endSession();
            return;
          }
          await connection.invoke('SubscribeToSessionAsync', currentSession.id);
        } catch {
          // The next reconnect or visibility change tries again.
          return;
        }
      }
      try {
        // The run list is read again, because a run can end while the socket is down.
        await rehydratePrefillProgress(currentSession.id);
      } catch {
        // The next live event reads the run list again.
      }
    }
  });
}
