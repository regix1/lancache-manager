// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useState, useEffect, useCallback, useRef, type ReactNode } from 'react';
import i18n from '@/i18n';
import { APP_EVENTS, REFRESH_RATES, type RefreshRate } from '@utils/constants';
import ApiService from '@services/api.service';
import { assertOk } from '@services/apiError';
import { getErrorMessage, isUnansweredError } from '@utils/error';
import { SAVE_TIMEOUT_MS, saveInTurn } from '@utils/saveQueue';
import type { SaveAnswer } from '@services/preferences.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useAuth } from '@contexts/useAuth';
import { useSessionPreferences } from '@contexts/useSessionPreferences';
import type {
  GuestRefreshRateUpdatedEvent,
  DefaultGuestRefreshRateChangedEvent,
  GuestRefreshRateLockChangedEvent,
  SystemRefreshRateChangedEvent,
  UserPreferencesUpdatedEvent,
  ShowToastEvent
} from '@contexts/SignalRContext/types';
import { RefreshRateContext } from './RefreshRateContext.types';

// RefreshRateProvider is an ancestor of NotificationsProvider in AppProviders.tsx, so
// useErrorHandler (useNotifications) is not reachable from it - it would throw. Use the existing
// show-toast bridge instead (the SHOW_TOAST listener in NotificationsContext.tsx).
const notifyRefreshRateSaveFailed = (message: string, error?: unknown): void => {
  window.dispatchEvent(
    new CustomEvent<ShowToastEvent>(APP_EVENTS.SHOW_TOAST, {
      detail: {
        type: 'error',
        message,
        ...(error !== undefined ? { error: getErrorMessage(error) } : {})
      }
    })
  );
};

export const RefreshRateProvider: React.FC<{ children: ReactNode }> = ({ children }) => {
  // Default to STANDARD (10s) until we fetch from API
  const [refreshRate, setRefreshRateState] = useState<RefreshRate>('STANDARD');
  const [isLoaded, setIsLoaded] = useState(false);
  const [isControlledByAdmin, setIsControlledByAdmin] = useState(false);
  const [defaultGuestRate, setDefaultGuestRate] = useState<string | null>(null);
  const [globalLocked, setGlobalLocked] = useState<boolean>(true);
  // The install-wide rate. An admin follows it; a user-role account follows it while its session has no
  // rate of its own. Null until a read or a push brought it.
  const [systemRate, setSystemRate] = useState<RefreshRate | null>(null);
  const [error, setError] = useState<string | null>(null);
  // The rate the server last confirmed, which a failed pick puts back. Only a pick moves pickRef, so
  // a read that left the rate alone cannot keep a failed pick on screen.
  const savedRateRef = useRef<RefreshRate>('STANDARD');
  const pickRef = useRef(0);
  // The pick whose save last wrote savedRateRef, so an older pick's late push cannot replace a
  // newer saved pick; and this window's saves still queued or on the wire, each with the id the
  // server copies into the push it sends for that save.
  const savedPickRef = useRef(0);
  const savingPicksRef = useRef<{ pick: number; rate: RefreshRate; saveId: string }[]>([]);
  const sentPicksRef = useRef<{ pick: number; rate: RefreshRate; saveId: string }[]>([]);
  // One key per window, so a push names this window's own save and never another window's.
  const [windowKey] = useState(() => Math.random().toString(36).slice(2));
  // The save id of the UserPreferencesUpdated push that brought this session's row, read beside that
  // row by the session effect below; a re-read row carries no save id, so reload clears it first.
  const rowSaveIdRef = useRef<string | null>(null);
  // Set when another writer announces a rate other than the saved one after the newest pick went out.
  // That rate was written after the pick, so the pick's answer does not replace it, and the window
  // draws it once the last save answers. This window's own push for a pick still on the wire clears
  // it: the server sent everything that landed before that push ahead of the pick.
  const rateArrivedDuringSaveRef = useRef(false);
  // Returns true for this window's own pick that is older than the pick it saved since, whose rate is
  // not what the server holds.
  const keepServerRate = useCallback((rate: RefreshRate, saveId: string | null): boolean => {
    const ownPick =
      saveId !== null
        ? sentPicksRef.current.find((saving) => saving.saveId === saveId && saving.rate === rate)
        : undefined;
    if (ownPick) {
      // Each pick's push comes once, so its entry goes with it; until then a late push of an older
      // pick still reads as this window's own, also after a newer pick went out. When this push is
      // for the pick whose answer just arrived, it proves that pick landed after any other writer's
      // push that preceded it.
      sentPicksRef.current = sentPicksRef.current.filter((sent) => sent !== ownPick);
      rateArrivedDuringSaveRef.current = false;
      if (ownPick.pick >= savedPickRef.current) savedRateRef.current = rate;
      return ownPick.pick < savedPickRef.current;
    }
    const newestSaving = savingPicksRef.current[savingPicksRef.current.length - 1];
    if (newestSaving && (rate !== savedRateRef.current || rate !== newestSaving.rate)) {
      rateArrivedDuringSaveRef.current = true;
    }
    savedRateRef.current = rate;
    return false;
  }, []);

  const { on, off, isConnected } = useSignalR();
  const { authMode, sessionId, sessionType } = useAuth();
  const {
    currentPreferences,
    error: preferencesError,
    resyncPreferences
  } = useSessionPreferences();
  // The row this window holds, and the row it held when its own pick last saved. That row is older
  // than the pick, so until a newer row arrives (the pick's own push, or an admin's change) the
  // session effect does not redraw from it.
  const heldRowRef = useRef(currentPreferences);
  heldRowRef.current = currentPreferences;
  const lastRowRef = useRef<typeof currentPreferences>(null);
  const rowBeforeSaveRef = useRef<typeof currentPreferences>(null);
  // A guest and a user-role account follow their own session's row, so a failed read of it is theirs.
  const ownRateSession =
    authMode === 'guest' || (authMode === 'authenticated' && sessionType === 'user');

  // Ref to avoid stale closures in SignalR handlers
  const authModeRef = useRef(authMode);
  // Every read below bumps this, and so do a changed session and an admin's pick, which replaces the
  // install-wide rate. A fetch response only lands if the generation it took still matches. A
  // broadcast never bumps it: it replaces one value, and the read may bring another one too.
  const generationRef = useRef(0);
  // Each counts the pushes of one value: the install-wide rate, the guest default and the guest lock.
  // A read that was out when one landed may have been answered before the push's write, so it leaves
  // that value alone.
  const systemPushesRef = useRef(0);
  const defaultRatePushesRef = useRef(0);
  const guestLockPushesRef = useRef(0);
  useEffect(() => {
    authModeRef.current = authMode;
    generationRef.current += 1;
  }, [authMode]);
  const sessionIdRef = useRef(sessionId);
  useEffect(() => {
    sessionIdRef.current = sessionId;
  }, [sessionId]);
  const sessionTypeRef = useRef(sessionType);
  useEffect(() => {
    sessionTypeRef.current = sessionType;
  }, [sessionType]);

  // Fetch global default guest rate and lock state (for guests only)
  const fetchGlobalDefaults = useCallback(async () => {
    const requestGeneration = ++generationRef.current;
    const ratePushesAtRequest = defaultRatePushesRef.current;
    const lockPushesAtRequest = guestLockPushesRef.current;
    try {
      const response = await fetch('/api/system/default-guest-refresh-rate', {
        credentials: 'include'
      });
      await assertOk(response);
      const body = await response.json();
      if (generationRef.current !== requestGeneration) return;
      if (guestLockPushesRef.current === lockPushesAtRequest) {
        setGlobalLocked(body.locked ?? true);
      }
      if (defaultRatePushesRef.current === ratePushesAtRequest) {
        setDefaultGuestRate(body.refreshRate || null);
      }
      setError(null);
    } catch (err) {
      // The locked STANDARD defaults stay in effect, so the guest still cannot change a rate the
      // admin may have locked; the selector shows the failure instead of that lock.
      console.error('Failed to fetch global guest defaults:', err);
      if (generationRef.current === requestGeneration) setError(getErrorMessage(err));
    }
  }, []);

  useEffect(() => {
    if (authMode !== 'guest') return;

    void fetchGlobalDefaults();
  }, [authMode, fetchGlobalDefaults]);

  // For unauthenticated users, just mark as loaded with defaults so the
  // UI tree below this provider can render (e.g. the login modal).
  useEffect(() => {
    if (authMode === 'unauthenticated') {
      setIsControlledByAdmin(false);
      setIsLoaded(true);
    }
  }, [authMode]);

  // A guest and a user-role account derive refresh state from their own session preferences: the
  // session's rate and lock when the admin set them, else the guest default and the lock for every
  // guest (guest), or the install-wide rate, unlocked (user-role account).
  useEffect(() => {
    const userRole = authMode === 'authenticated' && sessionType === 'user';
    if (authMode !== 'guest' && !userRole) return;

    if (!currentPreferences) {
      lastRowRef.current = null;
      // Not read yet. The window stays locked meanwhile, so its selector never offers a change the
      // server would refuse, also in the frame after a Retry that read the row. A failed read is drawn
      // as the selector's failure with a Retry instead.
      setIsControlledByAdmin(true);
      if (preferencesError !== null) setIsLoaded(true);
      return;
    }

    const isNewRow = currentPreferences !== lastRowRef.current;
    lastRowRef.current = currentPreferences;
    const perSessionRate = currentPreferences.refreshRate;
    const perSessionLocked = currentPreferences.refreshRateLocked;
    const fallbackRate = userRole ? systemRate : defaultGuestRate;
    // The row this window's own earlier pick announced is older than a pick still saving, so while a
    // save is on the wire the row only moves the rate a failure goes back to.
    const redraw = savingPicksRef.current.length === 0;

    // A row older than this window's saved pick still sets the lock below, never the rate.
    if (currentPreferences !== rowBeforeSaveRef.current) {
      rowBeforeSaveRef.current = null;
      if (perSessionRate && perSessionRate in REFRESH_RATES) {
        let olderOwnPick = false;
        if (isNewRow) {
          const saveId = rowSaveIdRef.current;
          rowSaveIdRef.current = null;
          olderOwnPick = keepServerRate(perSessionRate as RefreshRate, saveId);
        }
        // The late push of an older own pick is a row from before the saved pick.
        if (olderOwnPick) rowBeforeSaveRef.current = currentPreferences;
        else if (redraw) setRefreshRateState(perSessionRate as RefreshRate);
      } else if (fallbackRate && fallbackRate in REFRESH_RATES) {
        // A pick that saves becomes the session's own rate, which wins over any fallback, so a
        // fallback that moves during a save never outranks that pick; it is only what a failed pick
        // goes back to.
        savedRateRef.current = fallbackRate as RefreshRate;
        if (redraw) setRefreshRateState(fallbackRate as RefreshRate);
      }
    }

    // Per-session override takes precedence: false means unlocked, true means locked
    // null/undefined means the default for the session's type
    const effectiveLocked =
      perSessionLocked !== null && perSessionLocked !== undefined
        ? perSessionLocked
        : !userRole && globalLocked;
    setIsControlledByAdmin(effectiveLocked);
    setIsLoaded(true);
  }, [
    authMode,
    sessionType,
    currentPreferences,
    preferencesError,
    defaultGuestRate,
    globalLocked,
    systemRate,
    keepServerRate
  ]);

  // An admin follows the install-wide rate, and never inherits guest lock/default behavior. A user-role
  // account reads it too, as the rate it follows while its session has none of its own.
  const fetchSystemRate = useCallback(async () => {
    const requestGeneration = ++generationRef.current;
    const pushesAtRequest = systemPushesRef.current;
    try {
      const response = await fetch('/api/system/refresh-rate', {
        credentials: 'include'
      });
      await assertOk(response);
      const body = await response.json();
      if (generationRef.current === requestGeneration) {
        if (
          systemPushesRef.current === pushesAtRequest &&
          body.refreshRate &&
          body.refreshRate in REFRESH_RATES
        ) {
          setSystemRate(body.refreshRate as RefreshRate);
          // A user-role account's rate is settled by the session effect above. A read can answer from
          // before this window's save was written, so while a save is out it only moves the rate a
          // failure goes back to; the save's answer and its push settle what is drawn.
          if (sessionTypeRef.current !== 'user') {
            savedRateRef.current = body.refreshRate as RefreshRate;
            if (savingPicksRef.current.length === 0) {
              setRefreshRateState(body.refreshRate as RefreshRate);
            }
          }
        }
        setError(null);
      }
    } catch (err) {
      // This browser keeps polling at the STANDARD default, but the selector shows the failure
      // instead of that default, which would read as the saved system rate.
      console.error('Failed to fetch system refresh rate:', err);
      if (generationRef.current === requestGeneration) setError(getErrorMessage(err));
    } finally {
      if (generationRef.current === requestGeneration) {
        setIsLoaded(true);
      }
    }
  }, []);

  useEffect(() => {
    if (authMode !== 'authenticated') return;

    // A user-role account's lock is its own session's, set by the session effect above.
    if (sessionType !== 'user') setIsControlledByAdmin(false);
    void fetchSystemRate();
  }, [authMode, sessionType, fetchSystemRate]);

  // Listen for SignalR events.
  // All handlers read authMode/sessionId from refs to avoid stale closures.
  useEffect(() => {
    // Handle admin pushing a new rate to this specific guest
    // SessionPreferencesContext will handle the UserPreferencesUpdated event,
    // but this event is guest-specific and immediate
    const handleGuestRefreshRateUpdated = (data: GuestRefreshRateUpdatedEvent) => {
      // Sent to every client; only the window of the session that was changed applies it, a guest's or
      // a user-role account's (an admin follows the install-wide rate).
      const ownRate =
        authModeRef.current === 'guest' ||
        (authModeRef.current === 'authenticated' && sessionTypeRef.current === 'user');
      if (!ownRate || data.sessionId !== sessionIdRef.current) return;
      // An admin's change: the row the preferences provider writes from it names no save of this window.
      rowSaveIdRef.current = null;
      if (data.refreshRate && data.refreshRate in REFRESH_RATES) {
        keepServerRate(data.refreshRate as RefreshRate, null);
        if (savingPicksRef.current.length === 0)
          setRefreshRateState(data.refreshRate as RefreshRate);
        return;
      }
      // "Use default" cleared the session's rate, so the window goes to the rate it falls back to.
      const fallbackRate = sessionTypeRef.current === 'user' ? systemRate : defaultGuestRate;
      if (fallbackRate && fallbackRate in REFRESH_RATES) {
        keepServerRate(fallbackRate as RefreshRate, null);
        if (savingPicksRef.current.length === 0) setRefreshRateState(fallbackRate as RefreshRate);
      }
    };

    // The row this push carries reaches the session effect through the preferences provider, which
    // keeps no save id, so the id is held here beside it.
    const handleUserPreferencesUpdated = (event: UserPreferencesUpdatedEvent) => {
      if (event.sessionId !== sessionIdRef.current) return;
      rowSaveIdRef.current = event.saveId ?? null;
    };

    // An admin changed the install-wide rate, which an admin window follows and a user-role account
    // follows while its session has no rate of its own. The generation is left alone: an admin's first
    // read sets isLoaded only while its generation still matches.
    const handleSystemRefreshRateChanged = (event: SystemRefreshRateChangedEvent) => {
      systemPushesRef.current += 1;
      if (authModeRef.current !== 'authenticated' || sessionTypeRef.current === 'user') {
        setSystemRate(event.refreshRate as RefreshRate);
        return;
      }
      // The rate a failed own save goes back to. While this window's own save is on the wire, the
      // last save's answer draws it. An older own pick's late push is not the install-wide rate.
      if (keepServerRate(event.refreshRate as RefreshRate, event.saveId)) return;
      setSystemRate(event.refreshRate as RefreshRate);
      if (savingPicksRef.current.length === 0)
        setRefreshRateState(event.refreshRate as RefreshRate);
    };

    // Handle default guest rate change (affects guests using default)
    // Only apply if guest doesn't have a per-session override
    const handleDefaultGuestRefreshRateChanged = (data: DefaultGuestRefreshRateChangedEvent) => {
      if (
        authModeRef.current === 'guest' &&
        data.refreshRate &&
        data.refreshRate in REFRESH_RATES
      ) {
        defaultRatePushesRef.current += 1;
        setDefaultGuestRate(data.refreshRate);
        // If no per-session rate is set (using default), update immediately
        // SessionPreferencesContext will have currentPreferences.refreshRate === null
      }
    };

    // Handle global lock state change
    // Update global lock state, effective lock will be recalculated in the main effect
    const handleGuestRefreshRateLockChanged = (data: GuestRefreshRateLockChangedEvent) => {
      if (authModeRef.current === 'guest') {
        guestLockPushesRef.current += 1;
        setGlobalLocked(data.locked);
        // The main effect will recalculate effectiveLocked based on per-session override
      }
    };

    on('GuestRefreshRateUpdated', handleGuestRefreshRateUpdated);
    on('UserPreferencesUpdated', handleUserPreferencesUpdated);
    on('DefaultGuestRefreshRateChanged', handleDefaultGuestRefreshRateChanged);
    on('GuestRefreshRateLockChanged', handleGuestRefreshRateLockChanged);
    on('SystemRefreshRateChanged', handleSystemRefreshRateChanged);

    return () => {
      off('GuestRefreshRateUpdated', handleGuestRefreshRateUpdated);
      off('UserPreferencesUpdated', handleUserPreferencesUpdated);
      off('DefaultGuestRefreshRateChanged', handleDefaultGuestRefreshRateChanged);
      off('GuestRefreshRateLockChanged', handleGuestRefreshRateLockChanged);
      off('SystemRefreshRateChanged', handleSystemRefreshRateChanged);
    };
  }, [on, off, systemRate, defaultGuestRate, keepServerRate]);

  // An unlock broadcast while the socket was down is gone for good, and it leaves the control
  // disabled with nothing on screen to say so. One callback: the fetches never both apply. The
  // selector's failure chip repeats the same read. A guest's or user-role account's window also reads
  // its own session's row again, whose failure the chip may be showing.
  const reload = (): Promise<void> => {
    const reads: Promise<void>[] = [];
    if (authModeRef.current === 'guest') {
      reads.push(fetchGlobalDefaults());
    } else if (authModeRef.current === 'authenticated') {
      reads.push(fetchSystemRate());
    }
    if (ownRateSession) {
      rowSaveIdRef.current = null;
      const resync = resyncPreferences();
      if (resync !== undefined) reads.push(resync);
    }
    return Promise.allSettled(reads).then(() => undefined);
  };
  useReconnectRefetch(isConnected, reload);

  const setRefreshRate = useCallback(
    async (rate: RefreshRate) => {
      // Block a locked guest or user-role account from changing its refresh rate
      if (isControlledByAdmin) {
        console.warn('[RefreshRate] This session cannot change its refresh rate (locked by admin)');
        return;
      }

      // A guest or a user-role account saves its own session's rate, an admin the install-wide rate.
      const ownRate = authMode === 'guest' || sessionTypeRef.current === 'user';
      // Optimistically update state. Only an admin's pick replaces what a read still out brings.
      if (!ownRate) generationRef.current += 1;
      const pick = ++pickRef.current;
      const saveId = `${windowKey}-${pick}`;
      const entry = { pick, rate, saveId };
      const askedIn = sessionIdRef.current;
      savingPicksRef.current.push(entry);
      sentPicksRef.current.push(entry);
      setRefreshRateState(rate);

      // Save to API. The server copies the save id into the push it sends for this save.
      const endpoint = ownRate
        ? `/api/user-preferences/refreshRate?saveId=${encodeURIComponent(saveId)}`
        : '/api/system/refresh-rate';
      const body = ownRate ? rate : { refreshRate: rate, saveId };
      let refused = false;
      let failure: unknown;
      let sessionChanged = false;
      try {
        const answer: SaveAnswer = await saveInTurn('refreshRate', async () => {
          // Whatever another writer announced before this request went out was written before it.
          rateArrivedDuringSaveRef.current = false;
          try {
            const response = await fetch(
              endpoint,
              ApiService.getJsonFetchOptions(body, {
                method: 'PATCH',
                signal: AbortSignal.timeout(SAVE_TIMEOUT_MS)
              })
            );
            await assertOk(response);
            return 'saved';
          } catch (error) {
            if (isUnansweredError(error)) {
              return 'noAnswer';
            }
            refused = true;
            failure = error;
            return 'failed';
          }
        });
        // The queue skips sending and returns 'failed' when authService.sessionId moved before
        // sessionIdRef did, so an unrefused 'failed' also came from a session change.
        sessionChanged = sessionIdRef.current !== askedIn || (answer === 'failed' && !refused);
        if (sessionChanged) return;
        if (answer === 'saved') {
          savedPickRef.current = pick;
          if (!rateArrivedDuringSaveRef.current) {
            savedRateRef.current = rate;
            // An admin's saved pick is the install-wide rate the Users page draws as a default.
            if (!ownRate) setSystemRate(rate);
            else rowBeforeSaveRef.current = heldRowRef.current;
          }
        } else {
          // User-initiated action (changing the refresh rate setting). The optimistic state
          // update above already applied, so the newest pick goes back to the saved rate, and
          // without the toast the failure would be invisible. RefreshRateProvider is an ancestor of
          // NotificationsProvider in AppProviders.tsx, so useErrorHandler is not reachable here -
          // use the existing show-toast bridge instead (the SHOW_TOAST listener in
          // NotificationsContext.tsx).
          if (pickRef.current === pick) {
            setRefreshRateState(savedRateRef.current);
          }
          if (answer === 'noAnswer') {
            notifyRefreshRateSaveFailed(
              i18n.t('common.refreshRate.title'),
              i18n.t('common.errors.changeNoAnswer')
            );
          } else {
            console.error('Failed to save refresh rate:', failure);
            notifyRefreshRateSaveFailed(i18n.t('common.refreshRate.errors.saveFailed'), failure);
          }
        }
        // An admin's pick dropped the answer of a first read of the install-wide rate that was still
        // out, and only a saved pick puts a rate in its place, so the rate is read again.
        if (systemRate === null && authMode === 'authenticated' && answer !== 'saved') {
          void fetchSystemRate();
        }
      } finally {
        savingPicksRef.current = savingPicksRef.current.filter((saving) => saving.pick !== pick);
        if (
          savingPicksRef.current.length === 0 &&
          (rateArrivedDuringSaveRef.current || sessionChanged)
        ) {
          rateArrivedDuringSaveRef.current = false;
          setRefreshRateState(savedRateRef.current);
        }
      }
    },
    [isControlledByAdmin, authMode, windowKey, systemRate, fetchSystemRate]
  );

  const getRefreshInterval = useCallback(() => {
    return REFRESH_RATES[refreshRate];
  }, [refreshRate]);

  const value = {
    refreshRate,
    setRefreshRate,
    getRefreshInterval,
    isControlledByAdmin,
    systemRate,
    error: error ?? (ownRateSession ? preferencesError : null),
    reload
  };

  // Only render children after we've loaded the refresh rate from API
  // This prevents a flash of default rate before the actual rate is loaded
  if (!isLoaded) {
    return null;
  }

  return <RefreshRateContext.Provider value={value}>{children}</RefreshRateContext.Provider>;
};
