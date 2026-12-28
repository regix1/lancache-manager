// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { API_BASE } from '../utils/constants';
import ApiService from './api.service';
import { assertOk } from './apiError';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId,
  type UserSessionRevokedEvent
} from '../contexts/SignalRContext/types';
import { APP_EVENTS } from '@utils/constants';
import { isUnansweredError } from '@utils/error';
import { SAVE_TIMEOUT_MS, saveInTurn } from '@utils/saveQueue';
import {
  DEFAULT_PREFERENCES,
  type ClockPreferences,
  type UserPreferences as SessionUserPreferences
} from '@/types/userPreferences';

// SignalR connection interface - handler needs to accept any args for compatibility
interface SignalRConnection {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  on: (eventName: string, handler: (...args: any[]) => void) => void;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  off: (eventName: string, handler: (...args: any[]) => void) => void;
  isConnected: boolean;
}

type UserPreferences = Omit<SessionUserPreferences, 'refreshRateLocked'>;

type PreferenceValue = UserPreferences[keyof UserPreferences];

/** The reset tables whose rows these preferences are; a failed reset of any of them reads again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['UserPreferences'];

/**
 * What a preference save came back with. No answer is not a refusal: the request may be committing
 * as the caller reads this, so the caller has to be able to say so instead of naming a failure.
 */
export type SaveAnswer = 'saved' | 'failed' | 'noAnswer';

/**
 * PreferencesService - Pure API layer for user preferences
 *
 * This service handles:
 * - API communication for loading/saving preferences
 * - SignalR session events (logout-related, NOT preference updates)
 *
 * State management is handled by SessionPreferencesContext.
 * UserPreferencesUpdated events are handled by SessionPreferencesContext.
 */
class PreferencesService {
  /**
   * Load preferences from the API (no caching)
   */
  async loadPreferences(): Promise<UserPreferences> {
    return (await this.readPreferences()) ?? DEFAULT_PREFERENCES;
  }

  /**
   * Reads the stored preferences; null when the read failed, so a caller that must not replace
   * the preferences on screen with defaults can tell the two apart.
   */
  async readPreferences(): Promise<UserPreferences | null> {
    try {
      const response = await fetch(`${API_BASE}/user-preferences`, {
        credentials: 'include',
        signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
      });

      if (response.ok) {
        const data = await response.json();
        return {
          selectedTheme: data.selectedTheme || null,
          sharpCorners: data.sharpCorners || false,
          disableFocusOutlines: data.disableFocusOutlines || false,
          disableTooltips: data.disableTooltips || false,
          picsAlwaysVisible: data.picsAlwaysVisible || false,
          disableStickyNotifications: data.disableStickyNotifications || false,
          useLocalTimezone: data.useLocalTimezone || false,
          useUtcTimezone: data.useUtcTimezone || false,
          use24HourFormat: data.use24HourFormat || false,
          showDatasourceLabels: data.showDatasourceLabels ?? true,
          refreshRate: data.refreshRate || null,
          allowedTimeFormats: data.allowedTimeFormats || null
        };
      } else {
        console.warn('[PreferencesService] Failed to load preferences from API');
        return null;
      }
    } catch (error: unknown) {
      console.error('[PreferencesService] Error loading preferences:', error);
      return null;
    }
  }

  /**
   * Update a single preference via API
   * NOTE: This method does NOT dispatch preference-changed events.
   * SessionPreferencesContext handles state management via SignalR.
   */
  setPreference<K extends keyof Omit<UserPreferences, keyof ClockPreferences>>(
    key: K,
    value: UserPreferences[K]
  ): Promise<SaveAnswer> {
    const keyStr = key as string;
    return saveInTurn(keyStr, () => this.sendPreference(keyStr, value));
  }

  /**
   * Update the three clock flags in one request.
   *
   * Queued under `clock` so a second click waits behind the request already out and the server
   * ends on the clock picked last. Sending all three together prevents a second click from landing
   * between individual column writes.
   */
  setClockPreferences(clock: ClockPreferences): Promise<SaveAnswer> {
    return saveInTurn('clock', () => this.sendPreference('clock', clock));
  }

  /**
   * Send one preference, or the clock flags under `clock`, to the API. Reports the outcome by
   * resolving rather than throwing, so callers awaiting several of these have to read the results.
   */
  private async sendPreference(
    key: string,
    value: PreferenceValue | ClockPreferences
  ): Promise<SaveAnswer> {
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), SAVE_TIMEOUT_MS);

    try {
      const response = await fetch(
        `${API_BASE}/user-preferences/${key}`,
        ApiService.getJsonFetchOptions(value, {
          method: 'PATCH',
          signal: controller.signal,
          allowedInMockMode: true
        })
      );

      await assertOk(response);
      return 'saved';
    } catch (error: unknown) {
      // The deadline arrives here as an abort. Neither it nor another missing answer can be read as a
      // refusal: the request may be committing.
      console.error(`[PreferencesService] Error updating preference ${key}:`, error);
      return controller.signal.aborted || isUnansweredError(error) ? 'noAnswer' : 'failed';
    } finally {
      clearTimeout(timeoutId);
    }
  }

  /**
   * Setup SignalR listener for session-related events (NOT preference updates)
   *
   * NOTE: UserPreferencesUpdated is handled by SessionPreferencesContext.
   * This method only handles session management events:
   * - UserPreferencesReset
   * - UserSessionRevoked
   *
   * ThemesChanged is sent on to themeService, also each time the connection is up.
   *
   * Guest default preference events are handled by SessionPreferencesContext.
   *
   * Returns a function that removes the listeners; the connection state changes often, so each
   * run has to take its listeners off before the next run adds its own.
   */
  setupSignalRListener(signalR: SignalRConnection): () => void {
    let isProcessingReset = false;
    const recentRevocations = new Set<string>();

    // Handle preference reset
    const handlePreferencesReset = () => {
      if (isProcessingReset) return;

      try {
        isProcessingReset = true;
        // Dispatch a custom event for themeService to handle
        window.dispatchEvent(new CustomEvent(APP_EVENTS.PREFERENCES_RESET));
      } finally {
        setTimeout(() => {
          isProcessingReset = false;
        }, 2000);
      }
    };

    // Handle session revoked - server will handle session validation via cookies
    // If our session is revoked, subsequent API calls will return 401 and trigger logout
    const handleSessionRevoked = (data: UserSessionRevokedEvent) => {
      const { sessionId, sessionType } = data;
      const revocationKey = `${sessionId}-${sessionType}`;

      if (recentRevocations.has(revocationKey)) return;

      try {
        recentRevocations.add(revocationKey);

        // Server handles session identity via HttpOnly cookies
        // If this is our session, subsequent API calls will fail with 401
        // and authService.handleUnauthorized() will trigger logout
        // We just acknowledge the event here for consistency
      } finally {
        setTimeout(() => {
          recentRevocations.delete(revocationKey);
        }, 5000);
      }
    };

    // A reset can fail after its delete was committed, and then UserPreferencesReset never goes out.
    // The reset's own failure is the one notice, so this reload is quiet.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      window.dispatchEvent(
        new CustomEvent(APP_EVENTS.PREFERENCES_RESET, { detail: { quiet: true } })
      );
    };

    // Dispatch a custom event for themeService to handle
    const handleThemesChanged = () => {
      window.dispatchEvent(new CustomEvent(APP_EVENTS.THEMES_CHANGED));
    };

    signalR.on('UserPreferencesReset', handlePreferencesReset);
    signalR.on('UserSessionRevoked', handleSessionRevoked);
    signalR.on('DatabaseResetProgress', handleDatabaseResetProgress);
    signalR.on('ThemesChanged', handleThemesChanged);
    // A theme edited while the connection was down was announced to nobody here
    if (signalR.isConnected) handleThemesChanged();

    return () => {
      signalR.off('UserPreferencesReset', handlePreferencesReset);
      signalR.off('UserSessionRevoked', handleSessionRevoked);
      signalR.off('DatabaseResetProgress', handleDatabaseResetProgress);
      signalR.off('ThemesChanged', handleThemesChanged);
    };
  }
}

export default new PreferencesService();
