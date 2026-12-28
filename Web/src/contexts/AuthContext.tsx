// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useEffect, useState, useCallback, useRef, type ReactNode } from 'react';
import authService, {
  isAccountHolder,
  type AccountMode,
  type AuthMode,
  type AuthStatusResponse,
  type SessionType,
  type SignInResult,
  type SignOutResult
} from '@services/auth.service';
import { useSignalR } from './SignalRContext/useSignalR';
import { AuthContext } from './AuthContext.types';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { APP_EVENTS } from '@utils/constants';
import type { LoginKind, LoginService } from '@utils/loginService';

interface AuthProviderProps {
  children: ReactNode;
}

export const AuthProvider: React.FC<AuthProviderProps> = ({ children }) => {
  const [authMode, setAuthMode] = useState<AuthMode>('unauthenticated');
  const [sessionType, setSessionType] = useState<SessionType | null>(null);
  const [sessionId, setSessionId] = useState<string | null>(null);
  const [accountId, setAccountId] = useState<string | null>(null);
  const [isMainAdmin, setIsMainAdmin] = useState(false);
  const [isLoading, setIsLoading] = useState(true);
  const [sessionExpiresAt, setSessionExpiresAt] = useState<string | null>(null);
  const [authenticationEnabled, setAuthenticationEnabled] = useState(true);
  const [accountMode, setAccountMode] = useState<AccountMode>('apiKeyPassword');
  const [authenticationSetupRequired, setAuthenticationSetupRequired] = useState(false);
  const [signInModeFromEnvironment, setSignInModeFromEnvironment] = useState(false);
  const [oidcPending, setOidcPending] = useState(false);
  const [ownerOidcEnabled, setOwnerOidcEnabled] = useState(false);
  const [ownerPasswordEnabled, setOwnerPasswordEnabled] = useState(false);
  const [loginServices, setLoginServices] = useState<LoginService[]>([]);
  const [incompleteLoginServices, setIncompleteLoginServices] = useState<LoginService[]>([]);
  const [ownerLoginServices, setOwnerLoginServices] = useState<string[]>([]);
  const [loginSetupPending, setLoginSetupPending] = useState(false);
  const [pendingLoginKind, setPendingLoginKind] = useState<LoginKind | null>(null);
  const [steamPrefillEnabled, setSteamPrefillEnabled] = useState(false);
  const [steamPrefillExpiresAt, setSteamPrefillExpiresAt] = useState<string | null>(null);
  const [epicPrefillEnabled, setEpicPrefillEnabled] = useState(false);
  const [epicPrefillExpiresAt, setEpicPrefillExpiresAt] = useState<string | null>(null);
  const [battlenetPrefillEnabled, setBattlenetPrefillEnabled] = useState(false);
  const [battlenetPrefillExpiresAt, setBattlenetPrefillExpiresAt] = useState<string | null>(null);
  const [riotPrefillEnabled, setRiotPrefillEnabled] = useState(false);
  const [riotPrefillExpiresAt, setRiotPrefillExpiresAt] = useState<string | null>(null);
  const [xboxPrefillEnabled, setXboxPrefillEnabled] = useState(false);
  const [xboxPrefillExpiresAt, setXboxPrefillExpiresAt] = useState<string | null>(null);
  const signalR = useSignalR();

  // Derive isAdmin and hasSession from authMode. A user session is authenticated too and reaches
  // everything an admin does, so isAdmin covers both; sessionType tells them apart where it matters.
  const isAdmin = authMode === 'authenticated';
  const hasSession = authMode !== 'unauthenticated';

  // Refs to avoid stale closures in SignalR handlers.
  // Handlers must read current values without being recreated on every state change.
  const sessionIdRef = useRef<string | null>(sessionId);
  const sessionTypeRef = useRef<SessionType | null>(sessionType);
  const authenticationEnabledRef = useRef(authenticationEnabled);
  const isFetchingAuthRef = useRef(false);
  const authCheckCountRef = useRef(0);
  const droppedAuthAnswerRef = useRef<Awaited<ReturnType<typeof authService.checkAuth>> | null>(
    null
  );
  // The status read a prefill permission push started; an older read's answer predates the push,
  // so it is never kept as the fallback answer
  const pushedAtCallRef = useRef(0);
  // The session the server said has ended, or this window signed out of. A status read already
  // out may still name it, and that answer predates the end
  const endedSessionIdRef = useRef<string | null>(null);
  // Active holds from dialogs whose own request ends this session before answering or before close.
  const sessionHoldCountRef = useRef(0);
  const sessionChannelRef = useRef<BroadcastChannel | null>(null);
  useEffect(() => {
    sessionIdRef.current = sessionId;
  }, [sessionId]);
  useEffect(() => {
    sessionTypeRef.current = sessionType;
  }, [sessionType]);
  useEffect(() => {
    authenticationEnabledRef.current = authenticationEnabled;
  }, [authenticationEnabled]);
  const notifyAuthSessionUpdated = useCallback(() => {
    window.dispatchEvent(new Event(APP_EVENTS.AUTH_SESSION_UPDATED));
  }, []);

  const holdAuth = useCallback((): (() => void) => {
    sessionHoldCountRef.current += 1;
    let released = false;
    return () => {
      if (released) return;
      released = true;
      sessionHoldCountRef.current = Math.max(0, sessionHoldCountRef.current - 1);
    };
  }, []);

  const fetchAuth = useCallback(async (): Promise<AuthStatusResponse | null> => {
    const call = ++authCheckCountRef.current;
    let heldSignedOut = false;
    // Timeout is handled by AbortController in auth.service.ts (10s)
    try {
      let data = await authService.checkAuth();
      // Status reads answer in the order they start, so a newer read is still out. A read a 401
      // started can carry the cookie a sign-in is replacing, and showing its "signed out" until the
      // newer answer lands would put the sign-in screen in front of the new session. It is kept in
      // case the newer read gets no answer, since it is then the last word from the server.
      if (call !== authCheckCountRef.current) {
        if (data.reachable !== false && call >= pushedAtCallRef.current) {
          droppedAuthAnswerRef.current = data;
        }
        return null;
      }
      if (data.reachable === false) {
        // The status call got no 200 answer, and the stub checkAuth returns for that is
        // isAuthenticated: false, which would sign a live session out over a blip.
        if (droppedAuthAnswerRef.current === null) return null;
        data = droppedAuthAnswerRef.current;
      }
      if (data.sessionId !== null && data.sessionId === endedSessionIdRef.current) return null;
      const signedOut =
        !data.isAuthenticated ||
        (!isAccountHolder(data.sessionType) && data.sessionType !== 'guest');
      if (signedOut && sessionHoldCountRef.current > 0) {
        heldSignedOut = true;
        return data;
      }
      droppedAuthAnswerRef.current = null;
      // Compared before any state write, since a render can move the ref to the new id. A read that
      // answers signed out is not sent: a database fault or a 401 read with a replaced cookie answers
      // that too, and sign-out sends its own message.
      if (data.sessionId !== null && data.sessionId !== sessionIdRef.current) {
        sessionChannelRef.current?.postMessage(data.sessionId);
      }
      // Moved here as well as in the effect, so a server event that lands before this answer is drawn
      // is compared with the session the window is about to show.
      sessionIdRef.current = data.sessionId;

      setAuthenticationEnabled(data.authenticationEnabled);
      setAccountMode(data.accountMode ?? 'apiKeyPassword');
      setAuthenticationSetupRequired(data.authenticationSetupRequired === true);
      setSignInModeFromEnvironment(data.signInModeFromEnvironment === true);
      setOidcPending(data.oidcPending === true);
      setOwnerOidcEnabled(data.ownerOidcEnabled === true);
      setOwnerPasswordEnabled(data.ownerPasswordEnabled === true);
      setLoginServices(data.loginServices ?? []);
      setIncompleteLoginServices(data.incompleteLoginServices);
      setOwnerLoginServices(data.ownerLoginServices ?? []);
      setLoginSetupPending(data.loginSetupPending === true);
      setPendingLoginKind(data.pendingLoginKind ?? null);
      setSessionType(data.sessionType);
      setSessionId(data.sessionId);
      setAccountId(data.accountId);
      setIsMainAdmin(data.isMainAdmin);
      setSessionExpiresAt(data.expiresAt);
      setSteamPrefillEnabled(data.steamPrefillEnabled ?? data.prefillEnabled);
      setSteamPrefillExpiresAt(data.steamPrefillExpiresAt);
      setEpicPrefillEnabled(data.epicPrefillEnabled);
      setEpicPrefillExpiresAt(data.epicPrefillExpiresAt);
      setBattlenetPrefillEnabled(data.battlenetPrefillEnabled);
      setBattlenetPrefillExpiresAt(data.battlenetPrefillExpiresAt);
      setRiotPrefillEnabled(data.riotPrefillEnabled);
      setRiotPrefillExpiresAt(data.riotPrefillExpiresAt);
      setXboxPrefillEnabled(data.xboxPrefillEnabled);
      setXboxPrefillExpiresAt(data.xboxPrefillExpiresAt);

      if (data.isAuthenticated && isAccountHolder(data.sessionType)) {
        setAuthMode('authenticated');
      } else if (data.isAuthenticated && data.sessionType === 'guest') {
        setAuthMode('guest');
      } else {
        setAuthMode('unauthenticated');
      }
      return data;
    } finally {
      if (call === authCheckCountRef.current && !heldSignedOut) {
        setIsLoading(false);
        notifyAuthSessionUpdated();
      }
    }
  }, [notifyAuthSessionUpdated]);

  const refreshAuth = useCallback(async () => {
    return await fetchAuth();
  }, [fetchAuth]);

  const login = useCallback(
    async (apiKey: string, username: string, password: string): Promise<SignInResult> => {
      const result = await authService.login(apiKey, username, password);
      // A sign-in with no answer may still have started a session on the server, so the status
      // read decides what this window shows.
      if (result.success || !result.refused) {
        const status = await fetchAuth();
        if (status && isAccountHolder(status.sessionType)) return { success: true };
      }
      return result;
    },
    [fetchAuth]
  );

  const startGuestSession = useCallback(async (): Promise<SignInResult> => {
    const result = await authService.startGuestSession();
    if (result.success || !result.refused) {
      const status = await fetchAuth();
      if (status?.sessionType === 'guest') return { success: true };
    }
    return result;
  }, [fetchAuth]);

  const logout = useCallback(async () => {
    const { outcome, message }: SignOutResult = await authService.logout();
    const ended = outcome === 'ended';
    // A cookie-cleared 500 already removed the browser cookie without ending the server session,
    // so it always raises its incomplete-logout notice and signs the window out. When the sign-out
    // left the cookie untouched ('unchanged'), check /api/auth/status first: an already-expired or
    // revoked session fails antiforgery with 400 even though it is already signed out, whereas an
    // unreachable server or a still-live session needs the error toast and keeps the live session.
    if (outcome === 'cookieCleared') {
      if (message !== null) {
        window.dispatchEvent(
          new CustomEvent(APP_EVENTS.SHOW_TOAST, {
            detail: { type: 'error', message }
          })
        );
      }
    } else if (!ended) {
      const check = await authService.checkAuth();
      if (check.reachable === false || check.isAuthenticated) {
        if (message !== null) {
          window.dispatchEvent(
            new CustomEvent(APP_EVENTS.SHOW_TOAST, {
              detail: { type: 'error', message }
            })
          );
        }
        return false;
      }
    }
    if (!authenticationEnabled) return ended;
    endedSessionIdRef.current = sessionIdRef.current;
    if (sessionIdRef.current !== null) {
      sessionChannelRef.current?.postMessage(null);
    }
    setAuthMode('unauthenticated');
    setSessionType(null);
    setSessionId(null);
    setAccountId(null);
    setIsMainAdmin(false);
    setSessionExpiresAt(null);
    setSteamPrefillEnabled(false);
    setSteamPrefillExpiresAt(null);
    setEpicPrefillEnabled(false);
    setEpicPrefillExpiresAt(null);
    setBattlenetPrefillEnabled(false);
    setBattlenetPrefillExpiresAt(null);
    setRiotPrefillEnabled(false);
    setRiotPrefillExpiresAt(null);
    setXboxPrefillEnabled(false);
    setXboxPrefillExpiresAt(null);
    // Cleared here, not in the service, because only this decides the window signs out, and the
    // live connection stops when the service reads signed out.
    authService.isAuthenticated = false;
    authService.authMode = 'unauthenticated';
    authService.sessionType = null;
    authService.sessionId = null;
    notifyAuthSessionUpdated();
    return ended;
  }, [authenticationEnabled, notifyAuthSessionUpdated]);

  // Every tab of this browser sends the same session cookie, and the server ends the old session's
  // live connections before the tab that signed in, out, or as a guest has its answer and new cookie.
  // So the tab that read the new session tells the others, which then read their own status: it is
  // sent after the cookie landed, and their own connections start again from it.
  useEffect(() => {
    const channel = new BroadcastChannel('lancache-session');
    sessionChannelRef.current = channel;
    channel.onmessage = (event: MessageEvent<string | null>) => {
      if (event.data !== sessionIdRef.current) {
        void fetchAuth();
      }
    };
    return () => {
      channel.close();
      sessionChannelRef.current = null;
    };
  }, [fetchAuth]);

  // Initial fetch
  useEffect(() => {
    fetchAuth();
  }, [fetchAuth]);

  // Listen for 401 events from API calls to trigger re-auth.
  // Deduplicate concurrent 401s to avoid multiple fetchAuth calls in quick succession.
  useEffect(() => {
    const handleAuthStateChanged = () => {
      if (isFetchingAuthRef.current) {
        return;
      }
      isFetchingAuthRef.current = true;
      fetchAuth().finally(() => {
        isFetchingAuthRef.current = false;
      });
    };

    window.addEventListener(APP_EVENTS.AUTH_STATE_CHANGED, handleAuthStateChanged);
    return () => window.removeEventListener(APP_EVENTS.AUTH_STATE_CHANGED, handleAuthStateChanged);
  }, [fetchAuth]);

  // Listen for session revocation/deletion via SignalR.
  // All handlers read sessionId/sessionType from refs to avoid stale closures.
  // This keeps the dependency array minimal so handlers are registered once and
  // never miss events during re-registration windows.
  useEffect(() => {
    const clearAuthState = () => {
      if (sessionHoldCountRef.current > 0) return;
      setAuthMode('unauthenticated');
      setSessionType(null);
      setSessionId(null);
      setAccountId(null);
      setIsMainAdmin(false);
      setSessionExpiresAt(null);
      setSteamPrefillEnabled(false);
      setSteamPrefillExpiresAt(null);
      setEpicPrefillEnabled(false);
      setEpicPrefillExpiresAt(null);
      setBattlenetPrefillEnabled(false);
      setBattlenetPrefillExpiresAt(null);
      setRiotPrefillEnabled(false);
      setRiotPrefillExpiresAt(null);
      setXboxPrefillEnabled(false);
      setXboxPrefillExpiresAt(null);
      // The service holds the copy the rest of the app reads, so a revoked session that only cleared
      // this component would still report itself signed in and keep its live download feed until the
      // page was reloaded. These are the four fields logout above resets.
      // guestAccessEnabled and guestDurationHours stay as they are: they describe the installation
      // rather than the session, and the sign-in screen this lands on shows them.
      authService.isAuthenticated = false;
      authService.authMode = 'unauthenticated';
      authService.sessionType = null;
      authService.sessionId = null;
      notifyAuthSessionUpdated();
    };

    const handleSessionRevoked = (data: { sessionId: string; sessionType: string }) => {
      if (data.sessionId === sessionIdRef.current) {
        endedSessionIdRef.current = sessionIdRef.current;
        clearAuthState();
      }
    };

    const handleSessionDeleted = (data: { sessionId: string; sessionType: string }) => {
      if (data.sessionId === sessionIdRef.current) {
        endedSessionIdRef.current = sessionIdRef.current;
        clearAuthState();
      }
    };

    // A guests-only clear and a User sessions reset both name the sessions they ended: each tells
    // the windows only after its work, so a window may have signed in again by then and keeps that
    // session. With authentication off the server makes the shared session again on the next
    // request, so that window stays signed in.
    const handleSessionsCleared = (cleared: { sessionIds: string[] }) => {
      const ended =
        sessionIdRef.current !== null &&
        cleared.sessionIds.includes(sessionIdRef.current) &&
        (sessionTypeRef.current === 'guest' || authenticationEnabledRef.current);
      if (ended) {
        endedSessionIdRef.current = sessionIdRef.current;
        clearAuthState();
      }
    };

    const handlePrefillPermissionChanged = (data: {
      sessionId?: string;
      enabled?: boolean;
      service?: string;
      prefillExpiresAt: string | null;
    }) => {
      if (data.sessionId && data.sessionId === sessionIdRef.current) {
        const isEnabled = data.enabled ?? false;
        const expiresAt = isEnabled ? data.prefillExpiresAt : null;
        if (data.service === 'epic') {
          setEpicPrefillEnabled(isEnabled);
          setEpicPrefillExpiresAt(expiresAt);
        } else if (data.service === 'battlenet') {
          setBattlenetPrefillEnabled(isEnabled);
          setBattlenetPrefillExpiresAt(expiresAt);
        } else if (data.service === 'riot') {
          setRiotPrefillEnabled(isEnabled);
          setRiotPrefillExpiresAt(expiresAt);
        } else if (data.service === 'xbox') {
          setXboxPrefillEnabled(isEnabled);
          setXboxPrefillExpiresAt(expiresAt);
        } else {
          // 'steam' or legacy (no service field) - default to steam
          setSteamPrefillEnabled(isEnabled);
          setSteamPrefillExpiresAt(expiresAt);
        }
        // A status read already out predates the push, so its answer is dropped; this newer read
        // gives the final answer and ends the loading state of any sign-in whose read it replaced
        void fetchAuth();
        pushedAtCallRef.current = authCheckCountRef.current;
        droppedAuthAnswerRef.current = null;
      }
    };

    // The status read carries the sign-in connections, which the sign-in screens and the Users page show.
    const handleConnectionsChanged = () => {
      void fetchAuth();
    };

    signalR.on('SignInConnectionsChanged', handleConnectionsChanged);
    signalR.on('UserSessionRevoked', handleSessionRevoked);
    signalR.on('UserSessionDeleted', handleSessionDeleted);
    signalR.on('UserSessionsCleared', handleSessionsCleared);
    signalR.on('GuestPrefillPermissionChanged', handlePrefillPermissionChanged);

    return () => {
      signalR.off('SignInConnectionsChanged', handleConnectionsChanged);
      signalR.off('UserSessionRevoked', handleSessionRevoked);
      signalR.off('UserSessionDeleted', handleSessionDeleted);
      signalR.off('UserSessionsCleared', handleSessionsCleared);
      signalR.off('GuestPrefillPermissionChanged', handlePrefillPermissionChanged);
    };
  }, [signalR, notifyAuthSessionUpdated, fetchAuth]);

  // Join the AuthenticatedUsersGroup when SignalR is connected and has a session (admin or guest).
  // Also refresh auth state on reconnect to pick up any changes missed while disconnected
  // (e.g. prefill permission grants that arrived via SignalR while the connection was down).
  useEffect(() => {
    if (signalR.isConnected && hasSession) {
      // Best-effort group join for live session-revocation pushes - HTTP-based auth/session
      // state (fetchAuth) still works if this fails. Deliberately silent; not user-actionable.
      signalR.invoke('JoinAuthenticatedGroupAsync').catch((err: unknown) => {
        console.error('[Auth] Failed to join AuthenticatedUsersGroup:', err);
      });
      fetchAuth();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [signalR.isConnected, signalR.invoke, hasSession]);

  // Derive combined prefillEnabled as OR of all services (for backward compat - nav tab visibility)
  const prefillEnabled =
    steamPrefillEnabled ||
    epicPrefillEnabled ||
    battlenetPrefillEnabled ||
    riotPrefillEnabled ||
    xboxPrefillEnabled;

  // Clear each guest prefill grant as soon as its stored expiry passes, without waiting on a reload.
  // These calls render the provider when an expiry passes; the effect below checks the stored pairs
  // after every render, so a grant that arrives already past is cleared too.
  useActiveExpiry(steamPrefillExpiresAt, steamPrefillEnabled);
  useActiveExpiry(epicPrefillExpiresAt, epicPrefillEnabled);
  useActiveExpiry(battlenetPrefillExpiresAt, battlenetPrefillEnabled);
  useActiveExpiry(riotPrefillExpiresAt, riotPrefillEnabled);
  useActiveExpiry(xboxPrefillExpiresAt, xboxPrefillEnabled);

  // Runs after every render on purpose; each clear sets its own flag false, so it settles in one pass.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => {
    const now = Date.now();
    if (steamPrefillEnabled && steamPrefillExpiresAt && Date.parse(steamPrefillExpiresAt) <= now) {
      setSteamPrefillEnabled(false);
      setSteamPrefillExpiresAt(null);
    }
    if (epicPrefillEnabled && epicPrefillExpiresAt && Date.parse(epicPrefillExpiresAt) <= now) {
      setEpicPrefillEnabled(false);
      setEpicPrefillExpiresAt(null);
    }
    if (
      battlenetPrefillEnabled &&
      battlenetPrefillExpiresAt &&
      Date.parse(battlenetPrefillExpiresAt) <= now
    ) {
      setBattlenetPrefillEnabled(false);
      setBattlenetPrefillExpiresAt(null);
    }
    if (riotPrefillEnabled && riotPrefillExpiresAt && Date.parse(riotPrefillExpiresAt) <= now) {
      setRiotPrefillEnabled(false);
      setRiotPrefillExpiresAt(null);
    }
    if (xboxPrefillEnabled && xboxPrefillExpiresAt && Date.parse(xboxPrefillExpiresAt) <= now) {
      setXboxPrefillEnabled(false);
      setXboxPrefillExpiresAt(null);
    }
  });

  return (
    <AuthContext.Provider
      value={{
        isAdmin,
        hasSession,
        authMode,
        sessionType,
        sessionId,
        sessionExpiresAt,
        accountId,
        isMainAdmin,
        authenticationEnabled,
        accountMode,
        authenticationSetupRequired,
        signInModeFromEnvironment,
        oidcPending,
        ownerOidcEnabled,
        ownerPasswordEnabled,
        loginServices,
        incompleteLoginServices,
        ownerLoginServices,
        loginSetupPending,
        pendingLoginKind,
        isLoading,
        login,
        startGuestSession,
        logout,
        refreshAuth,
        holdAuth,
        prefillEnabled,
        steamPrefillEnabled,
        epicPrefillEnabled,
        battlenetPrefillEnabled,
        riotPrefillEnabled,
        xboxPrefillEnabled
      }}
    >
      {children}
    </AuthContext.Provider>
  );
};
