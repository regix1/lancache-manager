// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useState, useEffect, useCallback } from 'react';
import ApiService from '@services/api.service';
import { assertOk } from '@services/apiError';
import { useAuth } from '@contexts/useAuth';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { TIME_SETTING_VALUES } from '@contexts/TimezoneContext.types';
import { CLOCK_KEYS } from '@/types/userPreferences';
import type {
  AllowedTimeFormatsChangedEvent,
  DefaultGuestPreferencesChangedEvent
} from '@contexts/SignalRContext/types';
import { getErrorMessage } from '@utils/error';
import { useErrorHandler } from './useErrorHandler';
import { useReconnectRefetch } from './useReconnectRefetch';

export interface DefaultGuestPreferences {
  useLocalTimezone: boolean;
  useUtcTimezone: boolean;
  use24HourFormat: boolean;
  sharpCorners: boolean;
  disableTooltips: boolean;
  showDatasourceLabels: boolean;
  showClientNicknames: boolean;
  allowedTimeFormats: string[];
}

const defaultPrefs: DefaultGuestPreferences = {
  useLocalTimezone: false,
  useUtcTimezone: false,
  use24HourFormat: true,
  sharpCorners: false,
  disableTooltips: false,
  showDatasourceLabels: true,
  showClientNicknames: false,
  allowedTimeFormats: [...TIME_SETTING_VALUES]
};

// Global cache for default guest preferences
let cachedPrefs: DefaultGuestPreferences = { ...defaultPrefs };
let loaded = false;
const listeners = new Set<() => void>();
// The keys a push wrote since the newest read was sent. That read's answer was built before the
// push reached the server, so it leaves these keys as the push set them.
const pushedKeys = new Set<keyof DefaultGuestPreferences>();
// The read every mounted instance joins rather than sending its own GET; null when none is out.
let inFlight: Promise<void> | null = null;
// The SignalR connection the read in flight was sent after, or null for a read sent at mount. A
// reconnect joins only a read sent after that same connection came up: one sent earlier can answer
// with a value from before a change made while the socket was down.
let inFlightConnection: string | null = null;

const notifyListeners = () => {
  listeners.forEach((listener) => listener());
};

export function getCachedDefaultGuestPreferences(): DefaultGuestPreferences {
  return cachedPrefs;
}

/** The guest defaults either side of one change, so no consumer has to guess at the older one. */
interface DefaultGuestPreferencesChange {
  previous: DefaultGuestPreferences;
  next: DefaultGuestPreferences;
}

/**
 * Fold one broadcast into the cached defaults and hand back the pair either side of it.
 *
 * The defaults as they stood a moment ago exist only here, and only until this line runs. A second
 * listener that reads the cache to answer "was the guest still on the old default" gets whichever
 * snapshot the hub's insertion-ordered handler set happened to leave it, which is a different answer
 * depending on which component mounted first. Returning both snapshots from the one call that moves
 * them is what makes the answer independent of that.
 */
export const applyDefaultGuestPreferencesChange = (
  data: DefaultGuestPreferencesChangedEvent
): DefaultGuestPreferencesChange => {
  const previous = cachedPrefs;
  if (data.key === 'clock') {
    CLOCK_KEYS.forEach((key) => pushedKeys.add(key));
  } else {
    pushedKeys.add(data.key);
  }
  cachedPrefs =
    data.key === 'clock' ? { ...previous, ...data.clock } : { ...previous, [data.key]: data.value };
  notifyListeners();
  return { previous, next: cachedPrefs };
};

export const applyAllowedTimeFormatsChange = (
  data: AllowedTimeFormatsChangedEvent
): DefaultGuestPreferencesChange => {
  const previous = cachedPrefs;
  pushedKeys.add('allowedTimeFormats');
  cachedPrefs = { ...previous, allowedTimeFormats: data.formats };
  notifyListeners();
  return { previous, next: cachedPrefs };
};

const fetchPreferences = async (): Promise<void> => {
  pushedKeys.clear();
  const response = await fetch(
    '/api/system/default-guest-preferences',
    ApiService.getFetchOptions()
  );
  await assertOk(response);
  const stored = await response.json();
  const previous = cachedPrefs;
  const next: DefaultGuestPreferences = {
    useLocalTimezone: stored.useLocalTimezone ?? false,
    useUtcTimezone: stored.useUtcTimezone ?? false,
    use24HourFormat: stored.use24HourFormat ?? true,
    sharpCorners: stored.sharpCorners ?? false,
    disableTooltips: stored.disableTooltips ?? false,
    showDatasourceLabels: stored.showDatasourceLabels ?? true,
    showClientNicknames: stored.showClientNicknames ?? false,
    allowedTimeFormats: stored.allowedTimeFormats ?? [...TIME_SETTING_VALUES]
  };
  for (const key of pushedKeys) Object.assign(next, { [key]: previous[key] });
  cachedPrefs = next;
  loaded = true;
  notifyListeners();
};

/**
 * Sends a new read once the one in flight, if any, has settled, so this answer is written last and
 * every later caller joins it.
 */
const readPreferences = (connection: string | null): Promise<void> => {
  const read: Promise<void> = (inFlight ?? Promise.resolve())
    .then(fetchPreferences, fetchPreferences)
    .finally(() => {
      // An older read settling after this one took the slot leaves it, so a later caller still
      // joins the newer read instead of sending a third.
      if (inFlight === read) inFlight = null;
    });
  inFlight = read;
  inFlightConnection = connection;
  return read;
};

export const useDefaultGuestPreferences = () => {
  const { hasSession, isLoading: authLoading } = useAuth();
  const { isConnected, connectionId } = useSignalR();
  const { notifyError } = useErrorHandler();
  const [prefs, setPrefs] = useState<DefaultGuestPreferences>(cachedPrefs);
  const [loading, setLoading] = useState(!loaded);
  // Why the last read failed, only while no read has answered: until then `prefs` holds start values.
  const [error, setError] = useState<string | null>(null);

  const loadPreferences = useCallback(
    async (read: Promise<void>) => {
      try {
        await read;
      } catch (err) {
        if (!loaded) setError(getErrorMessage(err));
        // Background load: a screen that shows these defaults draws `error` itself, so no notice.
        notifyError('Failed to load default guest preferences', err, {
          silent: true,
          logLabel: 'useDefaultGuestPreferences loadPreferences'
        });
      } finally {
        setLoading(false);
      }
    },
    [notifyError]
  );

  // A switch change pushed while the socket was down never arrives, so a reconnect reads again.
  // The instances that see the same reconnect share one read.
  useReconnectRefetch(isConnected, () => {
    if (authLoading || !hasSession) return;
    void loadPreferences(
      inFlight !== null && inFlightConnection === connectionId
        ? inFlight
        : readPreferences(connectionId)
    );
  });

  // The broadcasts that move these defaults are received once, by SessionPreferencesProvider, which
  // folds them in through applyDefaultGuestPreferencesChange and wakes the subscription below. A
  // second subscription here would be a second writer of the same cache, and which of the two ran
  // first would decide what the other one read.
  useEffect(() => {
    // Subscribe to global updates
    const listener = () => {
      setPrefs({ ...cachedPrefs });
      if (loaded) setError(null);
    };
    listeners.add(listener);
    if (loaded) {
      listener();
      setLoading(false);
    }

    // This endpoint requires a session, so defer until auth has settled.
    if (!authLoading && !hasSession) {
      setLoading(false);
    } else if (!authLoading && hasSession && !loaded) {
      void loadPreferences(inFlight ?? readPreferences(null));
    }

    return () => {
      listeners.delete(listener);
    };
  }, [loadPreferences, authLoading, hasSession]);

  const reload = async (): Promise<void> => {
    let read: Promise<void> = inFlight ?? readPreferences(connectionId);
    await loadPreferences(read);
    while (inFlight !== null && inFlight !== read) {
      read = inFlight;
      await read.catch((): void => undefined);
    }
  };

  return { prefs, loading, error, reload };
};
