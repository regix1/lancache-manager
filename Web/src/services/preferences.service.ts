import { API_BASE } from '../utils/constants';
import ApiService from './api.service';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId,
  type UserSessionRevokedEvent
} from '../contexts/SignalRContext/types';
import { APP_EVENTS } from '@utils/constants';
import {
  CLOCK_KEYS,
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
}

type UserPreferences = Omit<SessionUserPreferences, 'refreshRateLocked'>;

type PreferenceValue = UserPreferences[keyof UserPreferences];

/** The reset tables whose rows these preferences are; a failed reset of any of them reads again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['UserPreferences'];

/**
 * How long a preference save has to answer. The click it belongs to holds the pick on screen until
 * this request says yes or no, later saves of the same preference wait behind it, and a socket that
 * is never answered nor reset has no end of its own, so the request is given one.
 */
const SAVE_TIMEOUT_MS = 10000;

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
  // Held only to queue behind and to recognize the tail, never read for what a save answered.
  private pendingUpdates = new Map<string, Promise<unknown>>();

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
        credentials: 'include'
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
  async setPreference<K extends keyof UserPreferences>(
    key: K,
    value: UserPreferences[K]
  ): Promise<SaveAnswer> {
    const keyStr = key as string;
    const inFlight = this.pendingUpdates.get(keyStr);

    // A second value for the same key waits behind the request already out rather than being
    // dropped for it, so the server ends on the value picked last and the caller is told what
    // happened to its own value instead of the earlier one's.
    const sendOne = (): Promise<SaveAnswer> => this.sendPreference(keyStr, value);
    const send = inFlight ? inFlight.then(sendOne) : sendOne();

    const tracked: Promise<SaveAnswer> = send.finally(() => {
      // Only the tail clears the slot; an earlier link finishing must not free a key that a
      // later value is still waiting behind.
      if (this.pendingUpdates.get(keyStr) === tracked) {
        this.pendingUpdates.delete(keyStr);
      }
    });

    this.pendingUpdates.set(keyStr, tracked);
    return tracked;
  }

  /**
   * Update the three clock flags in one request.
   *
   * They share the in-flight map with the per-key path, so a second click still waits behind the
   * request already out and the server ends on the clock picked last. What the single request buys is
   * that the three columns commit together: no second click can be applied between two writes of the
   * first and leave the row naming a clock nobody chose.
   */
  async setClockPreferences(clock: ClockPreferences): Promise<SaveAnswer> {
    const inFlight = CLOCK_KEYS.map((key) => this.pendingUpdates.get(key)).filter(
      (update): update is Promise<unknown> => update !== undefined
    );

    const send =
      inFlight.length > 0
        ? Promise.all(inFlight).then(() => this.sendPreference('clock', clock))
        : this.sendPreference('clock', clock);

    const tracked: Promise<SaveAnswer> = send.finally(() => {
      // Only the tail clears a slot; an earlier link finishing must not free a key that a later
      // value is still waiting behind.
      CLOCK_KEYS.forEach((key) => {
        if (this.pendingUpdates.get(key) === tracked) {
          this.pendingUpdates.delete(key);
        }
      });
    });

    CLOCK_KEYS.forEach((key) => this.pendingUpdates.set(key, tracked));
    return tracked;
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
        ApiService.getJsonFetchOptions(value, { method: 'PATCH', signal: controller.signal })
      );

      if (response.ok) {
        return 'saved';
      }

      console.error(`[PreferencesService] Failed to update preference ${key}:`, response.status);
      return 'failed';
    } catch (error: unknown) {
      // The deadline arrives here as an abort, and it is the one outcome the client cannot read as
      // a refusal: the request it gave up on may be committing.
      console.error(`[PreferencesService] Error updating preference ${key}:`, error);
      return controller.signal.aborted ? 'noAnswer' : 'failed';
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
   * Guest default preference events are handled by SessionPreferencesContext.
   *
   * Returns a function that removes both listeners; the connection state changes often, so each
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

    signalR.on('UserPreferencesReset', handlePreferencesReset);
    signalR.on('UserSessionRevoked', handleSessionRevoked);
    signalR.on('DatabaseResetProgress', handleDatabaseResetProgress);

    return () => {
      signalR.off('UserPreferencesReset', handlePreferencesReset);
      signalR.off('UserSessionRevoked', handleSessionRevoked);
      signalR.off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }
}

export default new PreferencesService();
