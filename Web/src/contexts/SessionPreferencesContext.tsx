// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useMemo, useRef } from 'react';
import { useSignalR } from './SignalRContext/useSignalR';
import { useAuth } from './useAuth';
import ApiService from '@services/api.service';
import { assertOk } from '@services/apiError';
import { getErrorMessage } from '@utils/error';
import {
  failedResetIncludes,
  type UserPreferencesUpdatedEvent,
  type GuestRefreshRateUpdatedEvent,
  type DefaultGuestThemeChangedEvent,
  type DefaultGuestPreferencesChangedEvent,
  type AllowedTimeFormatsChangedEvent,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from './SignalRContext/types';
import { preferPendingTimezone, preferPendingValue } from '@utils/pendingPreferences';
import {
  applyGuestClockChanges,
  DEFAULT_GUEST_PREFERENCE_KEYS,
  shouldApplyGuestClockChange,
  shouldApplyGuestDefaultChange
} from '@utils/guestDefaultPreferenceGate';
import {
  applyAllowedTimeFormatsChange,
  applyDefaultGuestPreferencesChange,
  getCachedDefaultGuestPreferences,
  type DefaultGuestPreferences
} from '@hooks/useDefaultGuestPreferences';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { SessionPreferencesContext } from './SessionPreferencesContext.types';
import { APP_EVENTS } from '@utils/constants';
import {
  CLOCK_KEYS,
  DEFAULT_PREFERENCES,
  OPTIMISTIC_TOGGLE_KEYS,
  type ClockPreferences,
  type OptimisticToggleKey,
  type UserPreferences
} from '@/types/userPreferences';

/** The reset tables whose rows these preferences are; a failed reset of any of them reads again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['UserPreferences'];

/**
 * Let a switch whose save is still on the wire outrank the row a broadcast carries.
 *
 * The broadcast is not wrong, only older than the click still in flight: it was built before the
 * server saw that click, so for every key other than the one it announces it repeats what the row
 * held a moment ago. Keys with nothing in flight take the broadcast unchanged, which is what keeps
 * this a settle rather than a reason to ignore broadcasts.
 */
const settlePendingToggles = (prefs: UserPreferences): UserPreferences => {
  const settled: UserPreferences = { ...prefs };
  OPTIMISTIC_TOGGLE_KEYS.forEach((key: OptimisticToggleKey) => {
    settled[key] = preferPendingValue<boolean>(key, prefs[key]);
  });
  return settled;
};

/** Tells the app that preference `key` of this window's own session now holds `value`. */
const dispatchPreferenceChanged = (key: string, value: unknown): void => {
  window.dispatchEvent(
    new CustomEvent(APP_EVENTS.PREFERENCE_CHANGED, {
      detail: { key, value }
    })
  );
};

/**
 * Tells the app about each key of this window's own session that the server's row moved. The theme
 * service keeps its own copies of these values and hears of a change only through this event.
 */
const announceChangedPreferences = (baseline: UserPreferences, settled: UserPreferences): void => {
  const keysToCheck: (keyof UserPreferences)[] = [
    'useLocalTimezone',
    'useUtcTimezone',
    'use24HourFormat',
    'selectedTheme',
    'sharpCorners',
    'disableTooltips',
    'picsAlwaysVisible',
    'disableStickyNotifications',
    'showDatasourceLabels',
    'allowedTimeFormats'
  ];

  keysToCheck.forEach((key) => {
    if (baseline[key] !== settled[key]) dispatchPreferenceChanged(key, settled[key]);
  });
};

export const SessionPreferencesProvider: React.FC<{ children: React.ReactNode }> = ({
  children
}) => {
  const [preferences, setPreferences] = useState<Record<string, UserPreferences>>({});
  /** Each session's last failed preferences read, by session id; only the current session's is shown. */
  const [loadErrors, setLoadErrors] = useState<Record<string, string>>({});
  const loadingIds = useRef<Map<string, Promise<void>>>(new Map());
  const loadedIds = useRef<Set<string>>(new Set());
  const failedIds = useRef<Set<string>>(new Set());
  const preferencesRef = useRef<Record<string, UserPreferences>>({});
  /** The session whose first load was started; another session's id starts its own. */
  const initialLoadDone = useRef<string | null>(null);
  /** The current session once the server sent its row, by a read or a push. */
  const [answeredSessionId, setAnsweredSessionId] = useState<string | null>(null);
  const pendingDefaultClocks = useRef<
    Map<string, { clock: ClockPreferences; previousClock: ClockPreferences }[]>
  >(new Map());
  const loadGenerations = useRef<Map<string, number>>(new Map());
  /** What was pushed for a session while its read was on the wire, laid over that read's answer. */
  const pushedPreferences = useRef<Map<string, Partial<UserPreferences>>>(new Map());
  /** The default theme pushed meanwhile. The row of a guest who follows the default holds null. */
  const pushedThemes = useRef<Map<string, string>>(new Map());
  /** The sessions `readAgain` reads once more when the read on the wire ends. */
  const rereadIds = useRef<Set<string>>(new Set());
  const rereadPromises = useRef<Map<string, Promise<void>>>(new Map());

  const { on, off, isConnected } = useSignalR();
  const { isAdmin, hasSession, sessionId: authSessionId, isLoading: authLoading } = useAuth();

  const getCurrentSessionId = useCallback((): string | null => {
    return authSessionId ?? null;
  }, [authSessionId]);
  // A read can end after another tab signed someone else in, so its end reads the session from here.
  const currentSessionIdRef = useRef(authSessionId);
  currentSessionIdRef.current = authSessionId;

  useEffect(() => {
    preferencesRef.current = preferences;
  }, [preferences]);

  /** The next number for a session, claimed by whoever is about to change what that session holds. */
  const nextLoadGeneration = useCallback((sessionId: string): number => {
    const generation = (loadGenerations.current.get(sessionId) ?? 0) + 1;
    loadGenerations.current.set(sessionId, generation);
    return generation;
  }, []);

  // Gives up a session's read slot without starting another read. The changes held for that read's
  // answer go too, or the session's next read would lay them over a newer answer.
  const dropRead = useCallback((sessionId: string): void => {
    loadingIds.current.delete(sessionId);
    rereadPromises.current.delete(sessionId);
    pendingDefaultClocks.current.delete(sessionId);
    pushedPreferences.current.delete(sessionId);
    pushedThemes.current.delete(sessionId);
  }, []);

  const loadSessionPreferences = useCallback(
    async (sessionId: string): Promise<void> => {
      // A load already on the wire is handed back, so a Retry that folds into it stays busy until
      // it settles.
      const running = loadingIds.current.get(sessionId);
      if (running || loadedIds.current.has(sessionId) || failedIds.current.has(sessionId))
        return running;

      const currentSession = getCurrentSessionId();

      // Only admins can fetch other sessions' preferences
      if (sessionId !== currentSession && !isAdmin) {
        console.warn(
          `[SessionPreferencesContext] Skipping load for session ${sessionId} - not authenticated`
        );
        failedIds.current.add(sessionId);
        loadedIds.current.add(sessionId);
        return;
      }

      const generation = nextLoadGeneration(sessionId);
      const isCurrentSession = sessionId === getCurrentSessionId();

      const runRead = async (): Promise<void> => {
        try {
          // Use cookie-based endpoint for current session, session-specific for others
          const url = isCurrentSession
            ? '/api/user-preferences'
            : `/api/user-preferences/session/${encodeURIComponent(sessionId)}`;
          // A Retry and a read after a change wait for this read, so it cannot be left unanswered.
          const response = await fetch(
            url,
            ApiService.getFetchOptions({ signal: AbortSignal.timeout(10000) })
          );

          if (response.status === 401 && !isCurrentSession) {
            // 401 means unauthorized - mark as failed and loaded to prevent retries. The current
            // session's 401 goes to the catch instead, so Display preferences can show it.
            console.warn(
              `[SessionPreferencesContext] 401 for session ${sessionId} - marking as failed`
            );
            failedIds.current.add(sessionId);
            loadedIds.current.add(sessionId);
            pendingDefaultClocks.current.delete(sessionId);
            pushedPreferences.current.delete(sessionId);
            pushedThemes.current.delete(sessionId);
            return;
          }

          await assertOk(response);

          const prefs = await response.json();

          if (loadGenerations.current.get(sessionId) !== generation) {
            // A write landed while the request was on the wire, so it is newer than this answer. A
            // reset that took this read's slot also wants the session read again, and the held
            // changes now belong to the read that replaced this one, or to the one that waits.
            if (loadingIds.current.get(sessionId) === read) {
              loadedIds.current.add(sessionId);
              if (!rereadIds.current.has(sessionId)) {
                pendingDefaultClocks.current.delete(sessionId);
                pushedPreferences.current.delete(sessionId);
                pushedThemes.current.delete(sessionId);
              }
            }
            return;
          }

          // A pick still waiting on its save outranks the clock this answer carries. A pick the
          // server has confirmed does not: the client just asked it directly, so that pick is let go.
          const incomingUseLocal = prefs.useLocalTimezone ?? false;
          const incomingUseUtc = prefs.useUtcTimezone ?? false;
          const incomingUse24Hour = prefs.use24HourFormat ?? true;

          const {
            useLocal: useLocalTimezone,
            useUtc: useUtcTimezone,
            use24Hour: use24HourFormat
          } = isCurrentSession
            ? preferPendingTimezone(incomingUseLocal, incomingUseUtc, incomingUse24Hour)
            : { useLocal: incomingUseLocal, useUtc: incomingUseUtc, use24Hour: incomingUse24Hour };

          const normalizedPrefs: UserPreferences = {
            selectedTheme: prefs.selectedTheme || null,
            sharpCorners: prefs.sharpCorners ?? false,
            disableFocusOutlines: prefs.disableFocusOutlines ?? true,
            disableTooltips: prefs.disableTooltips ?? false,
            picsAlwaysVisible: prefs.picsAlwaysVisible ?? false,
            disableStickyNotifications: prefs.disableStickyNotifications ?? false,
            showDatasourceLabels: prefs.showDatasourceLabels ?? true,
            useLocalTimezone,
            useUtcTimezone,
            use24HourFormat,
            refreshRate: prefs.refreshRate ?? null,
            refreshRateLocked: prefs.refreshRateLocked ?? null,
            allowedTimeFormats: prefs.allowedTimeFormats ?? null,
            // Only a read carries the thread caps; the Users page draws a held guest from them.
            steamMaxThreadCount: prefs.steamMaxThreadCount ?? null,
            epicMaxThreadCount: prefs.epicMaxThreadCount ?? null,
            xboxMaxThreadCount: prefs.xboxMaxThreadCount ?? null,
            battleNetMaxThreadCount: prefs.battleNetMaxThreadCount ?? null,
            riotMaxThreadCount: prefs.riotMaxThreadCount ?? null
          };

          const pendingClocks = pendingDefaultClocks.current.get(sessionId) ?? [];
          const answeredPrefs = isCurrentSession
            ? settlePendingToggles(normalizedPrefs)
            : normalizedPrefs;
          // What was pushed while this read was on the wire is newer than its answer.
          const settledPrefs: UserPreferences = {
            ...applyGuestClockChanges(answeredPrefs, pendingClocks),
            ...pushedPreferences.current.get(sessionId)
          };
          const pushedTheme = pushedThemes.current.get(sessionId);
          pendingDefaultClocks.current.delete(sessionId);
          pushedPreferences.current.delete(sessionId);
          pushedThemes.current.delete(sessionId);

          // A read again of this window's own row (a reconnect, a Retry, the card's read after a
          // refused save) can carry a change whose broadcast this window missed or held back, so it
          // is announced the way a broadcast is. The first read has nothing held to differ from, so
          // only what was laid over its answer is announced.
          const held = preferencesRef.current[sessionId];
          if (isCurrentSession && sessionId === currentSessionIdRef.current) {
            announceChangedPreferences(held ?? answeredPrefs, settledPrefs);
            if (pushedTheme !== undefined && settledPrefs.selectedTheme === null)
              dispatchPreferenceChanged('selectedTheme', pushedTheme);
          }

          // Keep the ref and loaded marker in step with the state write. A SignalR callback can run after
          // this function returns but before React commits the update; it must see the settled preferences
          // rather than conclude that the event arrived before the load.
          const updated = { ...preferencesRef.current, [sessionId]: settledPrefs };
          preferencesRef.current = updated;
          setPreferences(updated);
          if (sessionId === currentSessionIdRef.current) setAnsweredSessionId(sessionId);
          setLoadErrors((current) => {
            const next = { ...current };
            delete next[sessionId];
            return next;
          });
          loadedIds.current.add(sessionId);
        } catch (err) {
          // Background per-session load, also used to load OTHER users' preferences for admin views:
          // those failures stay silent. The current session's failure is kept for Display
          // preferences, whose switches would otherwise show defaults as if saved. A failure made
          // stale by a newer write or broadcast is dropped, the same as a stale answer above.
          console.error('[SessionPreferencesContext] Failed to load session preferences:', err);
          if (isCurrentSession && loadGenerations.current.get(sessionId) === generation) {
            setLoadErrors((current) => ({ ...current, [sessionId]: getErrorMessage(err) }));
          }
          // Mark as loaded to prevent infinite retries on network errors
          if (loadingIds.current.get(sessionId) === read) {
            loadedIds.current.add(sessionId);
            if (!rereadIds.current.has(sessionId)) {
              pendingDefaultClocks.current.delete(sessionId);
              pushedPreferences.current.delete(sessionId);
              pushedThemes.current.delete(sessionId);
            }
          }
        } finally {
          if (loadingIds.current.get(sessionId) === read) {
            loadingIds.current.delete(sessionId);
          }
        }
      };
      const read = runRead();
      loadingIds.current.set(sessionId, read);
      return read;
    },
    [isAdmin, getCurrentSessionId, nextLoadGeneration]
  );

  // Combined effect: reset and load atomically when session becomes available
  useEffect(() => {
    if (authLoading) return;
    if (!hasSession) return;

    const sessionId = getCurrentSessionId();
    if (sessionId && initialLoadDone.current !== sessionId) {
      // Atomic reset and load - no intermediate state changes
      failedIds.current.clear();
      loadedIds.current.clear();
      initialLoadDone.current = sessionId;
      loadSessionPreferences(sessionId);
    }
  }, [getCurrentSessionId, loadSessionPreferences, authLoading, hasSession]);

  // A Retry clears the two markers that make a load a no-op and asks again; a load already on the
  // wire is handed back to it, and it waits for any `readAgain` queued behind it.
  const resyncPreferences = useCallback(() => {
    const sessionId = getCurrentSessionId();
    if (!sessionId) return;

    loadedIds.current.delete(sessionId);
    failedIds.current.delete(sessionId);
    let awaited: Promise<void> | undefined = loadSessionPreferences(sessionId);
    return awaited.then(async () => {
      while (awaited !== undefined) {
        const next = rereadPromises.current.get(sessionId) ?? loadingIds.current.get(sessionId);
        if (next === undefined || next === awaited) break;
        awaited = next;
        await awaited;
      }
    });
  }, [getCurrentSessionId, loadSessionPreferences]);

  /**
   * Reads a session again after a change that a load already on the wire may predate: that load's
   * answer is dropped and the new read starts once it settles, so this request never gets the
   * older answer. What is held for the running load stays held for the new read.
   */
  const readAgain = useCallback(
    (sessionId: string): Promise<void> => {
      const running = loadingIds.current.get(sessionId);
      nextLoadGeneration(sessionId);
      if (running) rereadIds.current.add(sessionId);
      const read = () => {
        rereadIds.current.delete(sessionId);
        loadedIds.current.delete(sessionId);
        failedIds.current.delete(sessionId);
        return loadSessionPreferences(sessionId);
      };
      const next: Promise<void> = (running ? running.then(read) : read()).finally(() => {
        if (rereadPromises.current.get(sessionId) === next)
          rereadPromises.current.delete(sessionId);
      });
      rereadPromises.current.set(sessionId, next);
      return next;
    },
    [nextLoadGeneration, loadSessionPreferences]
  );

  // Nothing replays a preference changed while the socket was down, so the session is read again.
  useReconnectRefetch(isConnected, () => {
    const sessionId = getCurrentSessionId();
    if (sessionId) void readAgain(sessionId);
  });

  // Reset when session is lost
  useEffect(() => {
    if (!hasSession) {
      initialLoadDone.current = null;
      rereadPromises.current.clear();
      pendingDefaultClocks.current.clear();
      pushedPreferences.current.clear();
      pushedThemes.current.clear();
    }
  }, [hasSession]);

  const handleUserPreferencesUpdated = useCallback(
    (data: UserPreferencesUpdatedEvent) => {
      const { sessionId, preferences: newPrefs } = data;
      const isCurrentSession = sessionId === getCurrentSessionId();
      const existing = preferencesRef.current[sessionId];

      // For the current session, correct stale values from SignalR race conditions
      const incomingUseLocal = newPrefs.useLocalTimezone;
      const incomingUseUtc = newPrefs.useUtcTimezone;
      const incomingUse24Hour = newPrefs.use24HourFormat;

      const {
        useLocal: useLocalTimezone,
        useUtc: useUtcTimezone,
        use24Hour: use24HourFormat
      } = isCurrentSession
        ? preferPendingTimezone(incomingUseLocal, incomingUseUtc, incomingUse24Hour)
        : { useLocal: incomingUseLocal, useUtc: incomingUseUtc, use24Hour: incomingUse24Hour };

      // The server takes the thread caps off every broadcast, so the row held from here carries none.
      const normalizedPrefs: UserPreferences = {
        selectedTheme: newPrefs.selectedTheme || null,
        sharpCorners: newPrefs.sharpCorners,
        disableFocusOutlines: newPrefs.disableFocusOutlines,
        disableTooltips: newPrefs.disableTooltips,
        picsAlwaysVisible: newPrefs.picsAlwaysVisible,
        disableStickyNotifications: newPrefs.disableStickyNotifications,
        showDatasourceLabels: newPrefs.showDatasourceLabels,
        useLocalTimezone,
        useUtcTimezone,
        use24HourFormat,
        refreshRate: newPrefs.refreshRate ?? null,
        refreshRateLocked: newPrefs.refreshRateLocked ?? null,
        allowedTimeFormats: newPrefs.allowedTimeFormats ?? null
      };

      const settledPrefs = isCurrentSession
        ? settlePendingToggles(normalizedPrefs)
        : normalizedPrefs;

      // A row the server sent is a confirmed read of that session, even one that matches what is
      // already held, so it ends any failed read shown for it.
      setLoadErrors((current) => {
        const next = { ...current };
        delete next[sessionId];
        return next;
      });
      // Also claimed for a repeated row, so a read still on the wire cannot bring the error back.
      nextLoadGeneration(sessionId);
      if (isCurrentSession) setAnsweredSessionId(sessionId);

      if (existing && JSON.stringify(existing) === JSON.stringify(settledPrefs)) return;

      const baseline = existing ?? DEFAULT_PREFERENCES;

      // Dispatch preference-changed events for the current session
      if (isCurrentSession) announceChangedPreferences(baseline, settledPrefs);

      setPreferences((prev) => ({ ...prev, [sessionId]: settledPrefs }));
      // Another session's row now lacks its thread caps, so the next ask for it reads it again, and
      // a read already out gives up its slot so its answer cannot mark the session loaded.
      if (isCurrentSession) loadedIds.current.add(sessionId);
      else {
        loadedIds.current.delete(sessionId);
        dropRead(sessionId);
      }
    },
    [getCurrentSessionId, nextLoadGeneration, dropRead]
  );

  // An admin's change of one session's rate carries only that rate, so it moves the held row's rate and
  // leaves the rest. A read on the wire is not dropped, since it may carry keys changed while the socket
  // was down; its answer takes this rate instead of its own.
  const handleGuestRefreshRateUpdated = useCallback((event: GuestRefreshRateUpdatedEvent) => {
    const { sessionId, refreshRate } = event;
    if (loadingIds.current.has(sessionId))
      pushedPreferences.current.set(sessionId, {
        ...pushedPreferences.current.get(sessionId),
        refreshRate
      });

    const existing = preferencesRef.current[sessionId];
    if (!existing) return;
    const updated = { ...preferencesRef.current, [sessionId]: { ...existing, refreshRate } };
    preferencesRef.current = updated;
    setPreferences(updated);
  }, []);

  /**
   * Takes the thread caps off every held row, after a change no read has shown. The Users page draws
   * a held guest only while its row carries its caps, so that guest waits for its own read instead.
   */
  const forgetThreadCaps = useCallback((): void => {
    setPreferences((prev: Record<string, UserPreferences>) => {
      const updated: Record<string, UserPreferences> = {};
      for (const [sessionId, held] of Object.entries(prev)) {
        updated[sessionId] = {
          ...held,
          steamMaxThreadCount: undefined,
          epicMaxThreadCount: undefined,
          xboxMaxThreadCount: undefined,
          battleNetMaxThreadCount: undefined,
          riotMaxThreadCount: undefined
        };
      }
      preferencesRef.current = updated;
      return updated;
    });
  }, []);

  // When bulk preferences are reset, clear all cached prefs so badges refresh.
  // The backend may include sessionType ('guest' | 'authenticated') to scope the reset.
  // If sessionType is 'guest' and this client is admin, its own row is unaffected; the guest rows it
  // holds are gone on the server.
  // If sessionType is 'authenticated' and this client is not admin, ignore it.
  // If sessionType is absent it is a global reset - always apply.
  const handleUserPreferencesReset = useCallback(
    (data?: { sessionType?: string }) => {
      const sessionType = data?.sessionType;

      if (sessionType === 'guest' && isAdmin) {
        // Every other session held is read again the next time it is asked for.
        forgetThreadCaps();
        const ownSession = getCurrentSessionId();
        loadedIds.current.forEach((sessionId: string) => {
          if (sessionId !== ownSession) {
            nextLoadGeneration(sessionId);
            loadedIds.current.delete(sessionId);
          }
        });
        loadingIds.current.forEach((_promise: Promise<void>, sessionId: string) => {
          if (sessionId !== ownSession) {
            nextLoadGeneration(sessionId);
            dropRead(sessionId);
          }
        });
        return;
      }

      if (sessionType === 'authenticated' && !isAdmin) {
        // Admin-scoped reset - guest cache is unaffected, skip
        return;
      }

      // The current session keeps its slot, so readAgain below waits for that read to settle
      const currentSessionId = getCurrentSessionId();
      loadingIds.current.forEach((_promise: Promise<void>, sessionId: string) => {
        nextLoadGeneration(sessionId);
        if (sessionId !== currentSessionId) dropRead(sessionId);
      });
      setPreferences({});
      loadedIds.current.clear();
      failedIds.current.clear();
      initialLoadDone.current = null;

      // Reload current session's preferences immediately
      const sessionId = getCurrentSessionId();
      if (sessionId) {
        void readAgain(sessionId);
      }
    },
    [isAdmin, getCurrentSessionId, nextLoadGeneration, readAgain, forgetThreadCaps, dropRead]
  );

  useEffect(() => {
    // A reset can fail after its delete was committed, and then UserPreferencesReset never goes out.
    // Whether the rows are gone is unknown, so every session read so far is read again and keeps
    // what it shows until its answer lands, all but the thread caps it may no longer have.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      forgetThreadCaps();
      const sessionIds = new Set<string>(loadedIds.current);
      loadingIds.current.forEach((_promise: Promise<void>, sessionId: string) => {
        sessionIds.add(sessionId);
      });
      const currentSession = getCurrentSessionId();
      if (currentSession) sessionIds.add(currentSession);
      sessionIds.forEach((sessionId: string) => {
        if (loadingIds.current.has(sessionId)) {
          nextLoadGeneration(sessionId);
          loadingIds.current.delete(sessionId);
          loadedIds.current.delete(sessionId);
          failedIds.current.delete(sessionId);
          void loadSessionPreferences(sessionId);
        } else {
          void readAgain(sessionId);
        }
      });
    };

    on('UserPreferencesUpdated', handleUserPreferencesUpdated);
    on('UserPreferencesReset', handleUserPreferencesReset);
    on('GuestRefreshRateUpdated', handleGuestRefreshRateUpdated);
    on('DatabaseResetProgress', handleDatabaseResetProgress);
    return () => {
      off('UserPreferencesUpdated', handleUserPreferencesUpdated);
      off('UserPreferencesReset', handleUserPreferencesReset);
      off('GuestRefreshRateUpdated', handleGuestRefreshRateUpdated);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }, [
    on,
    off,
    handleUserPreferencesUpdated,
    handleUserPreferencesReset,
    handleGuestRefreshRateUpdated,
    getCurrentSessionId,
    nextLoadGeneration,
    loadSessionPreferences,
    readAgain,
    forgetThreadCaps
  ]);

  const getSessionPreferences = useCallback(
    (sessionId: string): UserPreferences | null => {
      return preferences[sessionId] || null;
    },
    [preferences]
  );

  const isLoaded = useCallback(
    (sessionId: string): boolean => loadedIds.current.has(sessionId),
    []
  );
  const isLoading = useCallback(
    (sessionId: string): boolean => loadingIds.current.has(sessionId),
    []
  );

  /**
   * Write one or more of the current session's preferences in a single update. The clock is three
   * columns that only mean something together, so it is written through here rather than as three
   * calls: three calls put a render's worth of "UTC on, 12-hour face" between the first and the last.
   */
  const applyOptimisticPreferences = useCallback(
    (changes: Partial<UserPreferences>) => {
      // Session identity is cookie-based, use the current session ID from getCurrentSessionId
      const sessionId = getCurrentSessionId();
      if (!sessionId) return;

      nextLoadGeneration(sessionId);
      setPreferences((prev) => {
        const updated = {
          ...prev,
          [sessionId]: { ...(prev[sessionId] || DEFAULT_PREFERENCES), ...changes }
        };
        // Update ref immediately so SignalR handler sees the new value
        preferencesRef.current = updated;
        return updated;
      });
    },
    [getCurrentSessionId, nextLoadGeneration]
  );

  const setOptimisticPreference = useCallback(
    <K extends keyof UserPreferences>(key: K, value: UserPreferences[K]) => {
      applyOptimisticPreferences({ [key]: value });
    },
    [applyOptimisticPreferences]
  );

  const isGuestWithLoadedPrefs = useCallback((): UserPreferences | null => {
    if (isAdmin || !hasSession) return null;

    const sessionId = getCurrentSessionId();
    if (!sessionId || !loadedIds.current.has(sessionId)) return null;

    return preferencesRef.current[sessionId] ?? null;
  }, [isAdmin, hasSession, getCurrentSessionId]);

  const handleDefaultGuestThemeChanged = useCallback(
    (data: DefaultGuestThemeChangedEvent) => {
      const currentPrefs = isGuestWithLoadedPrefs();
      if (!currentPrefs) {
        const sessionId = getCurrentSessionId();
        if (!isAdmin && hasSession && sessionId && !loadedIds.current.has(sessionId))
          pushedThemes.current.set(sessionId, data.newThemeId);
        return;
      }

      // The theme decision reads only whether this session picked a theme of its own, never the
      // snapshot, so how old the cached defaults are cannot change the answer here.
      const previousDefaults: DefaultGuestPreferences = getCachedDefaultGuestPreferences();
      if (!shouldApplyGuestDefaultChange('selectedTheme', currentPrefs, previousDefaults)) return;

      setOptimisticPreference('selectedTheme', null);
      dispatchPreferenceChanged('selectedTheme', data.newThemeId);
    },
    [isGuestWithLoadedPrefs, setOptimisticPreference, isAdmin, hasSession, getCurrentSessionId]
  );

  /**
   * A guest inherits a new default clock only if it was still reading the old one, and that is one
   * decision about three columns rather than three decisions about one column each: a guest that
   * chose UTC itself while the default moved from server-12h to local-24h matches the old default on
   * use24HourFormat alone, and taking that field on its own would leave it on a clock nobody picked.
   */
  const applyDefaultGuestClock = useCallback(
    (currentPrefs: UserPreferences, previousClock: ClockPreferences, clock: ClockPreferences) => {
      if (!shouldApplyGuestClockChange(currentPrefs, previousClock)) return;

      applyOptimisticPreferences(clock);
      CLOCK_KEYS.forEach((key) => dispatchPreferenceChanged(key, clock[key]));
    },
    [applyOptimisticPreferences]
  );

  const handleDefaultGuestPreferencesChanged = useCallback(
    (data: DefaultGuestPreferencesChangedEvent) => {
      // Fold the broadcast into the shared defaults first and keep what they were: this is the only
      // subscriber that moves them, so `previous` is the snapshot every decision below needs and no
      // other listener can have advanced it.
      const { previous } = applyDefaultGuestPreferencesChange(data);
      if (data.key !== 'clock' && data.previousValue === data.value) return;

      const currentPrefs = isGuestWithLoadedPrefs();
      if (!currentPrefs) {
        const sessionId = getCurrentSessionId();
        if (!isAdmin && hasSession && sessionId && !loadedIds.current.has(sessionId)) {
          if (data.key === 'clock') {
            const pending = pendingDefaultClocks.current.get(sessionId) ?? [];
            pending.push(data);
            pendingDefaultClocks.current.set(sessionId, pending);
          } else if (data.key !== 'showClientNicknames') {
            pushedPreferences.current.set(sessionId, {
              ...pushedPreferences.current.get(sessionId),
              [data.key]: data.value
            });
          }
        }
        return;
      }

      if (data.key === 'clock') {
        // The server captured previousClock under the same lock as the write, so it names the tuple
        // this change replaced even when two admin clients change the clock back to back.
        applyDefaultGuestClock(currentPrefs, data.previousClock, data.clock);
        return;
      }

      // The nickname default is no session preference: useDefaultGuestPreferences reads it.
      if (data.key === 'showClientNicknames' || !DEFAULT_GUEST_PREFERENCE_KEYS.has(data.key))
        return;
      if (!shouldApplyGuestDefaultChange(data.key, currentPrefs, previous)) return;

      setOptimisticPreference(data.key, data.value);
      dispatchPreferenceChanged(data.key, data.value);
    },
    [
      applyDefaultGuestClock,
      isGuestWithLoadedPrefs,
      setOptimisticPreference,
      isAdmin,
      hasSession,
      getCurrentSessionId
    ]
  );

  const handleAllowedTimeFormatsChanged = useCallback(
    (data: AllowedTimeFormatsChangedEvent) => {
      const { previous } = applyAllowedTimeFormatsChange(data);

      const currentPrefs = isGuestWithLoadedPrefs();
      if (!currentPrefs) return;

      if (!shouldApplyGuestDefaultChange('allowedTimeFormats', currentPrefs, previous)) {
        return;
      }

      setOptimisticPreference('allowedTimeFormats', data.formats);
      dispatchPreferenceChanged('allowedTimeFormats', data.formats);
    },
    [isGuestWithLoadedPrefs, setOptimisticPreference]
  );

  useEffect(() => {
    on('DefaultGuestThemeChanged', handleDefaultGuestThemeChanged);
    on('DefaultGuestPreferencesChanged', handleDefaultGuestPreferencesChanged);
    on('AllowedTimeFormatsChanged', handleAllowedTimeFormatsChanged);
    return () => {
      off('DefaultGuestThemeChanged', handleDefaultGuestThemeChanged);
      off('DefaultGuestPreferencesChanged', handleDefaultGuestPreferencesChanged);
      off('AllowedTimeFormatsChanged', handleAllowedTimeFormatsChanged);
    };
  }, [
    on,
    off,
    handleDefaultGuestThemeChanged,
    handleDefaultGuestPreferencesChanged,
    handleAllowedTimeFormatsChanged
  ]);

  const updateSessionPreference = useCallback(
    <K extends keyof UserPreferences>(sessionId: string, key: K, value: UserPreferences[K]) => {
      setPreferences((prev) => {
        if (!prev[sessionId]) return prev;
        return { ...prev, [sessionId]: { ...prev[sessionId], [key]: value } };
      });
    },
    []
  );

  const currentPreferences = useMemo(() => {
    const sessionId = getCurrentSessionId();
    return sessionId ? preferences[sessionId] || null : null;
  }, [preferences, getCurrentSessionId]);

  const error = useMemo(() => {
    const sessionId = getCurrentSessionId();
    return sessionId ? (loadErrors[sessionId] ?? null) : null;
  }, [loadErrors, getCurrentSessionId]);

  // Not `currentPreferences === null`: a pick can lay a row of start values there before any read, and
  // a reset takes the row away while it is read again.
  const unread = authSessionId !== null && answeredSessionId !== authSessionId;

  const contextValue = useMemo(
    () => ({
      getSessionPreferences,
      currentPreferences,
      unread,
      error,
      resyncPreferences,
      isLoaded,
      isLoading,
      loadSessionPreferences,
      setOptimisticPreference,
      updateSessionPreference
    }),
    [
      getSessionPreferences,
      currentPreferences,
      unread,
      error,
      resyncPreferences,
      isLoaded,
      isLoading,
      loadSessionPreferences,
      setOptimisticPreference,
      updateSessionPreference
    ]
  );

  return (
    <SessionPreferencesContext.Provider value={contextValue}>
      {children}
    </SessionPreferencesContext.Provider>
  );
};
