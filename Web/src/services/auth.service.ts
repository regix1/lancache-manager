// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import i18n from '@/i18n';
import { assertOk, assertOkOrGone, type ApiErrorData } from './apiError';
import { isAbortError, isTimeoutError } from '@utils/error';
import { antiforgeryHeaders } from '@utils/antiforgery';
import { getApiUrl } from '@utils/constants';
import { hasRecentUserInteraction } from '@utils/userInteractionTracker';
import type { AccountMode } from '@utils/accountMode';
import type { LoginKind, LoginService } from '@utils/loginService';
export type { AccountMode } from '@utils/accountMode';

export type AuthMode = 'authenticated' | 'guest' | 'unauthenticated';

type SignOutOutcome = 'ended' | 'cookieCleared' | 'unchanged';

export interface SignOutResult {
  outcome: SignOutOutcome;
  status: number | null;
  message: string | null;
}

interface AccessSetupRequest {
  mode: AccountMode;
  apiKey: string;
  acknowledgeUnauthenticated: boolean;
  /**
   * The account count the person confirmed deleting by switching to unauthenticated access. Left out,
   * or no longer the count on the server, the server asks for the confirm with the current count.
   */
  confirmedAccountCount?: number;
  /**
   * One named connection to stage for testing. Absent when the request only changes the mode or
   * keeps connections that were tested before. Only the fields the kind needs are sent.
   */
  login?: {
    kind: LoginKind;
    /** Absent when an environment variable sets it. */
    clientId?: string;
    clientSecret?: string;
    /** Left out, the server keeps the stored name. */
    displayName?: string;
    tenant?: string;
    authority?: string;
    /** Left out, the server keeps the stored list while the issuer stays the same. */
    allowedSubjects?: string[];
    teamId?: string;
    keyId?: string;
    privateKey?: string;
  };
  /** Legacy custom OpenID Connect body; new callers send `login` with kind `customOidc`. */
  oidc?: {
    authority: string;
    clientId: string;
    clientSecret: string;
    displayName: string;
    allowedSubjects: string[];
  };
}

interface AccessSetupResponse {
  success: boolean;
  /** Compatibility alias of requiresLoginTest. */
  requiresOidcTest: boolean;
  requiresLoginTest: boolean;
  pendingLoginId: string | null;
  callbackUrls: string[];
  /** i18n key for an account or sessions the switch to sign-in off could not remove; else null. */
  stageKey: string | null;
}
export type SessionType = 'admin' | 'user' | 'guest';

/**
 * True for a session backed by an account (admin or user); a guest holds none. The server limits a
 * user-role account's writes to itself. Mirrors SessionTypeExtensions.IsAccountHolder on the server.
 */
export function isAccountHolder(sessionType: SessionType | null): boolean {
  return sessionType === 'admin' || sessionType === 'user';
}

export interface AuthStatusResponse {
  isAuthenticated: boolean;
  authenticationEnabled: boolean;
  accountMode: AccountMode;
  authenticationSetupRequired: boolean;
  /** Sent true only to an account holder, or while setup is required. */
  signInModeFromEnvironment: boolean;
  oidcPending: boolean;
  ownerOidcEnabled: boolean;
  /** False for a main administrator created by external sign-in who never set a local password. */
  ownerPasswordEnabled: boolean;
  /** Every tested connection, dormant ones included. Filter with signInServices() before showing. */
  loginServices: LoginService[];
  /**
   * Services that lack a setting they need. Those environment variables set are sent like
   * `environmentFields`, those only stored to whoever may set sign-in up.
   */
  incompleteLoginServices: LoginService[];
  /** Ids from loginServices the stored owner may reauthenticate through. */
  ownerLoginServices: string[];
  loginSetupPending: boolean;
  pendingLoginKind: LoginKind | null;
  sessionType: SessionType | null;
  sessionId: string | null;
  expiresAt: string | null;
  accountId: string | null;
  isMainAdmin: boolean;
  hasData: boolean;
  hasBeenInitialized: boolean;
  hasDataLoaded: boolean;
  guestAccessEnabled: boolean;
  guestDurationHours: number;
  prefillEnabled: boolean;
  prefillExpiresAt: string | null;
  steamPrefillEnabled: boolean;
  steamPrefillExpiresAt: string | null;
  epicPrefillEnabled: boolean;
  epicPrefillExpiresAt: string | null;
  battlenetPrefillEnabled: boolean;
  battlenetPrefillExpiresAt: string | null;
  riotPrefillEnabled: boolean;
  riotPrefillExpiresAt: string | null;
  xboxPrefillEnabled: boolean;
  xboxPrefillExpiresAt: string | null;
  /**
   * False whenever the status route did not answer 200 (no answer, or any error status), so a
   * caller can tell "unknown" from "empty".
   */
  reachable?: boolean;
}

interface LoginResponse {
  success: boolean;
  sessionType: SessionType;
  expiresAt: string;
}

/**
 * `refused` is true only when the server answered and turned the attempt down. False means no
 * answer came, so the server may still have started the session.
 */
export type SignInResult =
  | { success: true }
  | { success: false; message: string; refused: boolean };

const API_URL = getApiUrl();
// Every auth call waits for the one before it, so each request ends by this deadline.
const AUTH_TIMEOUT_MS = 10000;

class AuthService {
  private authQueue: Promise<void> = Promise.resolve();

  public isAuthenticated = false;
  public authenticationSetupRequired = true;
  public authChecked = false;
  public authMode: AuthMode = 'unauthenticated';
  public sessionType: SessionType | null = null;
  public sessionId: string | null = null;
  // The sign-in screen shows the guest duration and offers the guest button to a visitor who has no
  // session at all, and the guest config routes all require one, so both settings are kept from the
  // status call instead. Until the first call answers they hold the same values the server ships.
  public guestAccessEnabled = true;
  public guestDurationHours = 6;
  /** True while Demo Mode is on. MockModeProvider writes it. */
  public mockMode = false;

  /** Signing in and out works in Demo Mode; changing how people sign in does not. */
  private refuseInMockMode(): void {
    if (this.mockMode) throw new Error(i18n.t('management.sections.settings.mockModeActive'));
  }

  /**
   * Session status responses set cookies as well as local state. Keep every status read and session
   * change in request order so an older guest response cannot arrive after an account sign-in and
   * replace the account cookie.
   */
  private serialize<T>(work: () => Promise<T>): Promise<T> {
    const result = this.authQueue.then(work, work);
    this.authQueue = result.then(
      () => undefined,
      () => undefined
    );
    return result;
  }

  checkAuth(): Promise<AuthStatusResponse> {
    return this.serialize(() => this.fetchAuthStatus());
  }

  private async fetchAuthStatus(): Promise<AuthStatusResponse> {
    const controller = new AbortController();
    const timeoutId = setTimeout(() => {
      controller.abort();
    }, AUTH_TIMEOUT_MS);

    try {
      // Reachable from a SignalR-reconnect effect with no user action involved (a network blip or
      // laptop wake can reconnect while the tab is genuinely idle) - carry the same activity signal
      // as ApiService.getFetchOptions() so this doesn't keep LastSeenAtUtc artificially fresh.
      const response = await fetch(`${API_URL}/api/auth/status`, {
        credentials: 'include',
        signal: controller.signal,
        headers: {
          'X-User-Active': hasRecentUserInteraction(120_000) ? 'true' : 'false'
        }
      });

      await assertOk(response);

      const data: AuthStatusResponse = await response.json();

      this.isAuthenticated = data.isAuthenticated;
      this.authenticationSetupRequired = data.authenticationSetupRequired === true;
      this.sessionType = data.sessionType;
      this.sessionId = data.sessionId;
      this.authChecked = true;
      this.guestAccessEnabled = data.guestAccessEnabled;
      this.guestDurationHours = data.guestDurationHours;

      if (data.isAuthenticated && isAccountHolder(data.sessionType)) {
        this.authMode = 'authenticated';
      } else if (data.isAuthenticated && data.sessionType === 'guest') {
        this.authMode = 'guest';
      } else {
        this.authMode = 'unauthenticated';
      }

      return { ...data, reachable: true };
    } catch (error: unknown) {
      const aborted = isAbortError(error);
      if (aborted) {
        console.warn(`[AuthService] checkAuth timed out after ${AUTH_TIMEOUT_MS}ms`);
      }
      console.error('[AuthService] checkAuth error:', error);
      // The route answers a dead or missing session with a 200 "not signed in", so a call that
      // failed (the 10s abort above, a dropped network, any error status from the server or a
      // proxy) says nothing about the session and keeps the last-known one. AuthContext keeps its
      // own state on that answer, and these flags gate the SignalR connection - zeroing them here
      // made the AUTH_SESSION_UPDATED dispatched in its finally stop a live socket, with nothing
      // left to restart it.
      this.authChecked = true;

      return {
        isAuthenticated: false,
        authenticationEnabled: true,
        accountMode: 'apiKeyPassword',
        authenticationSetupRequired: false,
        signInModeFromEnvironment: false,
        oidcPending: false,
        ownerOidcEnabled: false,
        ownerPasswordEnabled: false,
        loginServices: [],
        incompleteLoginServices: [],
        ownerLoginServices: [],
        loginSetupPending: false,
        pendingLoginKind: null,
        sessionType: null,
        sessionId: null,
        expiresAt: null,
        accountId: null,
        isMainAdmin: false,
        hasData: false,
        hasBeenInitialized: false,
        hasDataLoaded: false,
        guestAccessEnabled: true,
        guestDurationHours: 6,
        prefillEnabled: false,
        prefillExpiresAt: null,
        steamPrefillEnabled: false,
        steamPrefillExpiresAt: null,
        epicPrefillEnabled: false,
        epicPrefillExpiresAt: null,
        battlenetPrefillEnabled: false,
        battlenetPrefillExpiresAt: null,
        riotPrefillEnabled: false,
        riotPrefillExpiresAt: null,
        xboxPrefillEnabled: false,
        xboxPrefillExpiresAt: null,
        reachable: false
      };
    } finally {
      clearTimeout(timeoutId);
    }
  }

  login(apiKey: string, username: string, password: string): Promise<SignInResult> {
    return this.serialize(async () => {
      try {
        // The antiforgery token the server issues belongs to whoever asked for it, so one left over
        // from a session that has since ended - signed out, revoked by an admin, expired - is refused
        // here rather than at the call the user is actually making. Reading the status first is what
        // makes the token match the caller the server is about to see, and it is the same call the
        // page already makes on load, so this only does real work when the caller has changed.
        await this.fetchAuthStatus();

        const response = await fetch(`${API_URL}/api/auth/login`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', ...antiforgeryHeaders() },
          credentials: 'include',
          body: JSON.stringify({ apiKey, username, password }),
          signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
        });

        if (!response.ok) {
          // Deliberate exception to the "throw ApiError" rule (documented in the error-handling
          // standard): this method's contract is to RETURN {success,message} so the caller can render
          // a form error, not to throw. It still parses the shared ApiErrorData shape.
          const data: ApiErrorData = await response.json().catch(() => ({}));
          return {
            success: false,
            message: data.stageKey
              ? i18n.t(data.stageKey, data.context ?? undefined)
              : i18n.t('auth.errors.loginFailedStatus', { status: response.status }),
            refused: true
          };
        }

        // The server answers 200 only with Success = true.
        const data: LoginResponse = await response.json();
        this.isAuthenticated = true;
        this.authMode = 'authenticated';
        // The role comes from the account that signed in, so a user session is not recorded as admin.
        this.sessionType = data.sessionType;

        return { success: true };
      } catch (error: unknown) {
        console.error('[AuthService] login error:', error);
        return {
          success: false,
          message: isTimeoutError(error)
            ? i18n.t('errors.http.timeout')
            : i18n.t('auth.errors.networkDuringLogin'),
          refused: false
        };
      }
    });
  }

  configureAccess(request: AccessSetupRequest): Promise<AccessSetupResponse> {
    return this.serialize(async () => {
      this.refuseInMockMode();
      await this.fetchAuthStatus();
      const response = await fetch(`${API_URL}/api/auth/setup`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json', ...antiforgeryHeaders() },
        body: JSON.stringify(request),
        signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
      });
      await assertOk(response);
      return response.json();
    });
  }

  startOidc(apiKey: string, setup = false, owner = false): Promise<{ url: string }> {
    return this.serialize(async () => {
      if (setup || owner) this.refuseInMockMode();
      await this.fetchAuthStatus();
      const response = await fetch(`${API_URL}/api/auth/oidc/start`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json', ...antiforgeryHeaders() },
        body: JSON.stringify({ apiKey, setup, owner }),
        signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
      });
      await assertOk(response);
      return response.json();
    });
  }

  /**
   * Fetches the single-use challenge URL for one named connection; the caller navigates the whole
   * page to it. `setup` picks the one pending connection, `owner` reauthenticates the stored owner
   * through an active or dormant connection, and the key travels only for the flows that need it.
   */
  startLogin(
    loginId: string,
    apiKey: string,
    setup = false,
    owner = false
  ): Promise<{ url: string }> {
    return this.serialize(async () => {
      if (setup || owner) this.refuseInMockMode();
      await this.fetchAuthStatus();
      const response = await fetch(`${API_URL}/api/auth/login/start`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json', ...antiforgeryHeaders() },
        body: JSON.stringify({ loginId, apiKey, setup, owner }),
        signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
      });
      await assertOk(response);
      return response.json();
    });
  }

  /**
   * Gives a main administrator created by external sign-in a first local password. The server
   * requires the current main-admin session, the installation key and the usual credential rules,
   * and refuses once a password exists; reset-main-admin-password.sh on the host changes that one.
   */
  setMainAdminPassword(apiKey: string, username: string, password: string): Promise<void> {
    return this.serialize(async () => {
      this.refuseInMockMode();
      await this.fetchAuthStatus();
      const response = await fetch(`${API_URL}/api/account-setup/main-admin-password`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json', ...antiforgeryHeaders() },
        body: JSON.stringify({ apiKey, username, password }),
        signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
      });
      await assertOk(response);
    });
  }

  /** Drops one tested connection. The server refuses the last active one while SSO is selected. */
  removeLoginService(id: string, apiKey: string): Promise<void> {
    return this.serialize(async () => {
      this.refuseInMockMode();
      await this.fetchAuthStatus();
      const response = await fetch(`${API_URL}/api/auth/login-services/${encodeURIComponent(id)}`, {
        method: 'DELETE',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json', ...antiforgeryHeaders() },
        body: JSON.stringify({ apiKey }),
        signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
      });
      await assertOkOrGone(response);
    });
  }

  startGuestSession(): Promise<SignInResult> {
    return this.serialize(async () => {
      try {
        // Same reason as login above: a guest whose session was cleared still holds that session's
        // antiforgery token, and starting another one is a POST that would be refused for it.
        await this.fetchAuthStatus();

        const response = await fetch(`${API_URL}/api/auth/guest`, {
          method: 'POST',
          headers: antiforgeryHeaders(),
          credentials: 'include',
          signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
        });

        if (!response.ok) {
          // Same deliberate {success,message} return contract as login() above.
          const data: ApiErrorData = await response.json().catch(() => ({}));
          return {
            success: false,
            message: data.stageKey
              ? i18n.t(data.stageKey, data.context ?? undefined)
              : i18n.t('auth.errors.guestSessionFailed'),
            refused: true
          };
        }

        this.isAuthenticated = true;
        this.authMode = 'guest';
        this.sessionType = 'guest';

        return { success: true };
      } catch (error: unknown) {
        console.error('[AuthService] startGuestSession error:', error);
        return {
          success: false,
          message: isTimeoutError(error)
            ? i18n.t('errors.http.timeout')
            : i18n.t('auth.errors.network'),
          refused: false
        };
      }
    });
  }

  // 'ended' when the server ended the session, 'cookieCleared' when it could not but cleared this
  // browser's cookie, 'unchanged' when the cookie is still set or no answer came.
  logout(): Promise<SignOutResult> {
    return this.serialize(async () => {
      let outcome: SignOutOutcome = 'unchanged';
      let status: number | null = null;
      try {
        const response = await fetch(`${API_URL}/api/auth/logout`, {
          method: 'POST',
          headers: antiforgeryHeaders(),
          credentials: 'include',
          signal: AbortSignal.timeout(AUTH_TIMEOUT_MS)
        });
        status = response.status;
        if (response.ok) {
          outcome = 'ended';
        } else {
          console.error('[AuthService] logout refused:', response.status);
          if (response.status === 500) {
            const body: ApiErrorData = await response.json().catch(() => ({}));
            if (body.code === 'sessionCookieCleared') outcome = 'cookieCleared';
          }
        }
      } catch (error: unknown) {
        console.error('[AuthService] logout error:', error);
      }
      // A sign-out that did not end the session carries the notice for its status, raised by
      // AuthContext only if a post-logout status check finds the server unreachable or this window
      // still signed in. A 500 says the server could not end the session; any other refusal (such
      // as a 400 antiforgery mismatch or a proxy 502/503/504) never reached the sign-out.
      const message =
        outcome === 'ended'
          ? null
          : status === null
            ? i18n.t('auth.errors.logoutUnreachable')
            : status === 500
              ? i18n.t('auth.errors.logoutIncomplete')
              : i18n.t('auth.errors.logoutUnconfirmed');
      return { outcome, status, message };
    });
  }

  isAdmin(): boolean {
    return this.sessionType === 'admin';
  }

  isGuest(): boolean {
    return this.sessionType === 'guest';
  }

  getSessionType(): SessionType | null {
    return this.sessionType;
  }

  isGuestModeActive(): boolean {
    return this.authMode === 'guest';
  }
}

const authService = new AuthService();
export default authService;
