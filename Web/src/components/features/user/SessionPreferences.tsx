// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import React, { useEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react';
import { useTranslation } from 'react-i18next';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import { FailedReadButton } from '@components/ui/FailedReadButton';
import { HeldControl } from '@components/ui/HeldControl';
import { HeldHeight } from '@components/ui/HeldHeight';
import { EnhancedDropdown } from '@components/ui/EnhancedDropdown';
import { MultiSelectDropdown } from '@components/ui/MultiSelectDropdown';
import { ToggleSwitch } from '@components/ui/ToggleSwitch';
import { LoadingState } from '@components/ui/ManagerCard';
import ApiService from '@services/api.service';
import themeService from '@services/theme.service';
import type { SaveAnswer } from '@services/preferences.service';
import { isAccountHolder } from '@services/auth.service';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import { useAuth } from '@contexts/useAuth';
import { useRefreshRate } from '@contexts/useRefreshRate';
import { useSessionPreferences } from '@contexts/useSessionPreferences';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId,
  type GuestRefreshRateUpdatedEvent,
  type UserPreferencesUpdatedEvent
} from '@contexts/SignalRContext/types';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { useActiveExpiry } from '@hooks/useActiveExpiry';
import { useDefaultGuestPreferences } from '@hooks/useDefaultGuestPreferences';
import { useSaveFailure } from '@hooks/useSaveFailure';
import { changeFailure, getErrorMessage, isUnansweredError } from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import {
  dropPendingPreference,
  getPendingValue,
  setPendingPreference,
  subscribe
} from '@utils/pendingPreferences';
import {
  PREFILL_SERVICES,
  type PrefillServiceConfig
} from '@components/features/prefill/hooks/prefillServiceConfig';
import { DEFAULT_PREFERENCES, type UserPreferences } from '@/types/userPreferences';
import type { GameServiceId } from '@/types/gameService';
import { type Session, type ThemeOption, refreshRateOptions } from './types';
import type { GuestThreadDefaults } from './useGuestThreadDefaults';
import { withoutSent } from './draftEdits';
import { sameStoredValue } from './preferenceDraftUtils';
import { getOnOffOptions } from './onOffOptions';
import { getThreadOptions } from './threadOptions';
import { MAX_THREAD_VALUE } from '@components/features/prefill/hooks/prefillConstants';
import { getTimeFormatOptions, guestTimeFormatKeys } from './timeFormatOptions';
import PaneSection from '@components/common/PaneSection';
import PaneSettingRow from '@components/common/PaneSettingRow';
import SaveBar from '@components/common/SaveBar';

/** The reset tables whose rows this pane shows; a failed reset of any of them reads it again. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['UserPreferences'];

interface SessionPreferencesProps {
  session: Session;
  availableThemes: ThemeOption[];
  defaultGuestTheme: string;
  defaultGuestRefreshRate: string;
  guestRefreshRateLocked: boolean;
  guestDefaultsLoaded: boolean;
  guestThreadDefaults: GuestThreadDefaults;
}

/** A service whose rows carry a per-session thread limit. */
type ThreadedService = Extract<PrefillServiceConfig, { supportsMaxThreads: true }>;

// The prefill access section and the preference rows each save with their own Save button. The values
// are read from the server here. A session the shared preferences cache already holds is drawn from it
// until that read answers, so picking it again shows its rows at once instead of a loading state.
const SessionPreferences: React.FC<SessionPreferencesProps> = ({
  session,
  availableThemes,
  defaultGuestTheme,
  defaultGuestRefreshRate,
  guestRefreshRateLocked,
  guestDefaultsLoaded,
  guestThreadDefaults
}) => {
  const { t } = useTranslation();
  const { on, off, isConnected } = useSignalR();
  const {
    prefs: defaultGuestPrefs,
    loading: guestPrefsLoading,
    error: guestPrefsError,
    reload: reloadGuestPrefs
  } = useDefaultGuestPreferences();
  const { sessionType: viewerSessionType } = useAuth();
  const { systemRate, error: rateError, reload: reloadRate } = useRefreshRate();
  const { getSessionPreferences } = useSessionPreferences();
  const guest = session.sessionType === 'guest';
  // Seeds the rows and the confirmed values below on the first draw; later draws ignore it. A guest's
  // rows draw its thread caps, which the cache holds only from a read of the session, so a guest held
  // without them waits for this pane's read.
  const held = getSessionPreferences(session.id);
  const cached =
    held !== null &&
    (!guest ||
      PREFILL_SERVICES.every(
        (service: PrefillServiceConfig): boolean =>
          !service.supportsMaxThreads || held[service.preferenceThreadField] !== undefined
      ))
      ? held
      : null;
  // A guest and a user-role account follow a rate of their own, which an admin may lock; an admin
  // session follows the install-wide rate.
  const hasOwnRate = guest || session.sessionType === 'user';
  // A user-role account reaches only its own account's sessions, and the server keeps the admin-only
  // columns (the lock, the allowed formats) from its writes.
  const viewerIsUser = viewerSessionType === 'user';

  const [prefs, setPrefs] = useState<UserPreferences>(cached ?? DEFAULT_PREFERENCES);
  const [prefsLoaded, setPrefsLoaded] = useState(cached !== null);
  const [loadError, setLoadError] = useState<string | null>(null);
  // The pane saves together with its one Save button: each preference row the admin changed waits
  // here until Save sends it. A Use default is a null entry.
  const [draftPrefs, setDraftPrefs] = useState<Partial<UserPreferences>>({});
  const saveKey = `sessionPreferencesSave:${session.id}`;
  const saving = useSyncExternalStore(subscribe, () => getPendingValue<boolean>(saveKey) !== null);
  // The first failure of the newest Save, shown above Save until the next Save ends. One that got no
  // answer also leaves once no change is left unsaved.
  const [saveFailure, setSaveFailure] = useSaveFailure<ChangeFailure & { unanswered: boolean }>(
    (failed: ChangeFailure) => ({
      title: failed.title === undefined ? t('user.panes.sections.prefs') : failed.title,
      reason: failed.text
    })
  );
  // A Retry's read can be held behind a save or replaced by a pushed reload, so the Retry stays
  // busy until the newest read settles.
  const [prefsRetrying, setPrefsRetrying] = useState(false);
  // Each prefill switch and thread limit the admin changed waits here, per service, until Save
  // sends it.
  const [draftAccess, setDraftAccess] = useState<Partial<Record<GameServiceId, boolean>>>({});
  const [draftThreads, setDraftThreads] = useState<Partial<Record<GameServiceId, number | null>>>(
    {}
  );
  // The access a Save sent, per service, drawn until the session shows it: the call can answer
  // before the permission push redraws the session, and the switch must not fall back meanwhile.
  const [requestedAccess, setRequestedAccess] = useState<Partial<Record<GameServiceId, boolean>>>(
    {}
  );

  // Serializes preference writes for this session so two rapid changes to the same row land in
  // click order and never race each other on the wire.
  const writeChainRef = useRef<Promise<void>>(Promise.resolve());
  // Last value the server confirmed per row (set on load, on a push reload and on each successful
  // write). A failed write restores it only when no later write for that row is waiting, so a
  // queued value never gets undone by an earlier failure.
  const confirmedRef = useRef<UserPreferences>(cached ?? DEFAULT_PREFERENCES);
  const pendingRef = useRef<Map<keyof UserPreferences, number>>(new Map());
  // Writes queued or running across all rows; a push-driven reload waits while it is above 0.
  const pendingTotalRef = useRef(0);
  // Counts clicks. A reload whose GET was read before a click must not write its older value over
  // the clicked row, so the reload compares this before and after its GET.
  const clickCountRef = useRef(0);
  const reloadRequestRef = useRef(0);
  const reloadOwedRef = useRef(false);

  const reloadPrefs = async (): Promise<void> => {
    if (pendingTotalRef.current > 0) {
      reloadOwedRef.current = true;
      return;
    }
    const request = ++reloadRequestRef.current;
    const clicksBefore = clickCountRef.current;
    try {
      const loaded = await ApiService.getSessionPreferences<UserPreferences>(session.id);
      const fresh: UserPreferences = {
        selectedTheme:
          typeof loaded.selectedTheme === 'string' && loaded.selectedTheme.trim() !== ''
            ? loaded.selectedTheme
            : null,
        sharpCorners: loaded.sharpCorners,
        disableFocusOutlines: loaded.disableFocusOutlines,
        disableTooltips: loaded.disableTooltips,
        picsAlwaysVisible: loaded.picsAlwaysVisible,
        disableStickyNotifications: loaded.disableStickyNotifications,
        showDatasourceLabels: loaded.showDatasourceLabels,
        useLocalTimezone: loaded.useLocalTimezone,
        useUtcTimezone: loaded.useUtcTimezone,
        use24HourFormat: loaded.use24HourFormat,
        refreshRate: loaded.refreshRate ?? null,
        refreshRateLocked: loaded.refreshRateLocked ?? null,
        allowedTimeFormats: loaded.allowedTimeFormats ?? null,
        steamMaxThreadCount: loaded.steamMaxThreadCount ?? null,
        epicMaxThreadCount: loaded.epicMaxThreadCount ?? null,
        xboxMaxThreadCount: loaded.xboxMaxThreadCount ?? null,
        battleNetMaxThreadCount: loaded.battleNetMaxThreadCount ?? null,
        riotMaxThreadCount: loaded.riotMaxThreadCount ?? null
      };
      if (request !== reloadRequestRef.current) return;
      if (clickCountRef.current !== clicksBefore) {
        // Read before a click: drop it. The click's own write ends by reloading (finally below);
        // when that write already ended, read again now.
        if (pendingTotalRef.current > 0) reloadOwedRef.current = true;
        else void reloadPrefs();
        return;
      }
      setPrefs(fresh);
      confirmedRef.current = fresh;
      setPrefsLoaded(true);
      setLoadError(null);
      setPrefsRetrying(false);
    } catch (err: unknown) {
      if (request !== reloadRequestRef.current) return;
      // Rows already on screen stay; the error and its Retry show above them.
      setLoadError(getErrorMessage(err));
      setPrefsRetrying(false);
    }
  };

  const retryPrefs = (): Promise<void> => {
    setPrefsRetrying(true);
    return reloadPrefs();
  };

  // Rejects with the error when the write fails, after putting the row back; the caller tells the
  // admin. The chain itself never rejects, so a failed write does not stop the ones queued after it.
  const writePreference = <K extends keyof UserPreferences>(
    key: K,
    value: UserPreferences[K]
  ): Promise<void> => {
    clickCountRef.current += 1;
    setPrefs((current: UserPreferences) => ({ ...current, [key]: value }));
    pendingRef.current.set(key, (pendingRef.current.get(key) ?? 0) + 1);
    pendingTotalRef.current += 1;
    const write = writeChainRef.current.then(async (): Promise<void> => {
      try {
        // The viewer's own display switches go through the app's own store, which also repaints.
        let ownStore: Promise<SaveAnswer> | null = null;
        if (session.isCurrentSession) {
          const flag = value === true;
          if (key === 'sharpCorners') ownStore = themeService.setSharpCorners(flag);
          else if (key === 'disableTooltips') ownStore = themeService.setDisableTooltips(flag);
          else if (key === 'picsAlwaysVisible') ownStore = themeService.setPicsAlwaysVisible(flag);
          else if (key === 'disableStickyNotifications')
            ownStore = themeService.setDisableStickyNotifications(flag);
        }
        if (key === 'refreshRate') {
          // This endpoint also tells the guest's browser about the new rate.
          await ApiService.setSessionRefreshRate(
            session.id,
            typeof value === 'string' ? value : ''
          );
        } else if (ownStore !== null) {
          const answer = await ownStore;
          // No answer is not a refusal: the server may still store it, and its broadcast reloads
          // this pane.
          if (answer === 'noAnswer')
            throw new DOMException('The preference save got no answer.', 'TimeoutError');
          if (answer === 'failed') {
            throw new Error(t('management.sections.displayPreferences.saveFailed'));
          }
        } else {
          // Send only the changed key so a change the session's own browser saved meanwhile is
          // never overwritten by a stale whole-object PUT.
          await ApiService.updateSessionPreference(session.id, key, value);
        }
        confirmedRef.current = { ...confirmedRef.current, [key]: value };
        // Put the saved value back on screen unless a later change to this row is queued, so a
        // reload answer that landed meanwhile cannot leave the row on its older value.
        if (pendingRef.current.get(key) === 1) {
          setPrefs((current: UserPreferences) => ({ ...current, [key]: value }));
        }
        // A theme for this window's own session is painted by the server's preferences broadcast,
        // which also reports a theme that cannot be painted, so this save does neither.
      } catch (err: unknown) {
        if (pendingRef.current.get(key) === 1) {
          setPrefs((current: UserPreferences) => ({
            ...current,
            [key]: confirmedRef.current[key]
          }));
        }
        throw err;
      } finally {
        pendingRef.current.set(key, (pendingRef.current.get(key) ?? 1) - 1);
        pendingTotalRef.current -= 1;
        if (pendingTotalRef.current === 0 && reloadOwedRef.current) {
          reloadOwedRef.current = false;
          void reloadPrefs();
        }
      }
    });
    writeChainRef.current = write.catch((): void => undefined);
    return write;
  };

  // Whether a preference row is drawn now. Save counts and sends only the edits of drawn rows: a row
  // can disappear while its edit waits, as when an admin locks the rate a user-role account was changing.
  const rowDrawn = (key: keyof UserPreferences): boolean => {
    switch (key) {
      case 'selectedTheme':
        return guestDefaultsLoaded;
      case 'refreshRate':
        return (
          hasOwnRate &&
          (!guest || guestDefaultsLoaded) &&
          (!viewerIsUser || prefs.refreshRateLocked !== true)
        );
      case 'refreshRateLocked':
        // A guest's unset lock follows the lock for every guest, which is unknown until it loads.
        return hasOwnRate && !viewerIsUser && (!guest || guestDefaultsLoaded);
      case 'disableStickyNotifications':
      case 'picsAlwaysVisible':
        return isAccountHolder(session.sessionType ?? null);
      case 'allowedTimeFormats':
        return !viewerIsUser;
      default:
        return true;
    }
  };

  // A change back to the stored value is no change, so it leaves the draft. Formats are compared as
  // sets, the way the Use default check below compares them. While Save runs every change stays: the
  // value shown is then the one on its way, which a refused save takes back.
  const editPreference = <K extends keyof UserPreferences>(
    key: K,
    value: UserPreferences[K]
  ): void => {
    const same = !saving && sameStoredValue(value, prefs[key]);
    setDraftPrefs((previous: Partial<UserPreferences>) => {
      const rest = { ...previous };
      if (same) delete rest[key];
      else rest[key] = value;
      return rest;
    });
  };

  // Sends the edit of every drawn preference row, each through the write chain, and drops the edit of
  // a row no longer drawn. A row edited again while Save runs stays a change; a row whose save failed
  // keeps its edit.
  const savePreferences = (): Promise<void>[] => {
    const sent = draftPrefs;
    const keys = Object.keys(sent) as (keyof UserPreferences)[];
    const hidden = keys.filter((key: keyof UserPreferences) => !rowDrawn(key));
    if (hidden.length > 0) {
      setDraftPrefs((previous: Partial<UserPreferences>) => {
        const rest = { ...previous };
        for (const key of hidden) delete rest[key];
        return rest;
      });
    }
    return keys.filter(rowDrawn).map(async (key: keyof UserPreferences): Promise<void> => {
      const value = sent[key];
      await writePreference(key, value);
      setDraftPrefs((previous: Partial<UserPreferences>) => withoutSent(previous, key, value));
    });
  };

  // The pane is keyed by its session, so reloadPrefs only ever reads this session; the handlers are
  // bound once per mount.
  useEffect(() => {
    void reloadPrefs();

    const handlePreferencesUpdated = (event: UserPreferencesUpdatedEvent): void => {
      // An account holder's write of another session is broadcast with the thread caps left out,
      // so the pushed values are never applied: the pane reads the stored row again.
      if (event.sessionId === session.id) void reloadPrefs();
    };
    const handleRefreshRateUpdated = (event: GuestRefreshRateUpdatedEvent): void => {
      if (event.sessionId === session.id) void reloadPrefs();
    };
    const handlePreferencesReset = (): void => {
      void reloadPrefs();
    };
    // A reset can fail after its delete was committed, and then UserPreferencesReset never goes out.
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent): void => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      void reloadPrefs();
    };

    on('UserPreferencesUpdated', handlePreferencesUpdated);
    on('GuestRefreshRateUpdated', handleRefreshRateUpdated);
    on('UserPreferencesReset', handlePreferencesReset);
    on('DatabaseResetProgress', handleDatabaseResetProgress);

    return () => {
      off('UserPreferencesUpdated', handlePreferencesUpdated);
      off('GuestRefreshRateUpdated', handleRefreshRateUpdated);
      off('UserPreferencesReset', handlePreferencesReset);
      off('DatabaseResetProgress', handleDatabaseResetProgress);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [on, off]);

  // A push missed while the socket was down is recovered by reading again.
  useReconnectRefetch(isConnected, () => {
    void reloadPrefs();
  });

  // Any drafted preference or thread cap whose row has no write in flight and now matches the
  // confirmed server value is no longer a change.
  useEffect(() => {
    const confirmed = confirmedRef.current;
    setDraftPrefs((previous: Partial<UserPreferences>) => {
      const keys = Object.keys(previous) as (keyof UserPreferences)[];
      const matched = keys.filter(
        (key: keyof UserPreferences) =>
          (pendingRef.current.get(key) ?? 0) === 0 && sameStoredValue(previous[key], confirmed[key])
      );
      if (matched.length === 0) return previous;
      const rest = { ...previous };
      for (const key of matched) delete rest[key];
      return rest;
    });
    setDraftThreads((previous: Partial<Record<GameServiceId, number | null>>) => {
      const matched = PREFILL_SERVICES.filter(
        (service: PrefillServiceConfig): service is ThreadedService =>
          service.supportsMaxThreads &&
          (pendingRef.current.get(service.preferenceThreadField) ?? 0) === 0 &&
          previous[service.id] !== undefined &&
          previous[service.id] === (confirmed[service.preferenceThreadField] ?? null)
      );
      if (matched.length === 0) return previous;
      const rest = { ...previous };
      for (const service of matched) delete rest[service.id];
      return rest;
    });
  }, [prefs, saving]);

  // Wake when the earliest active guest prefill grant expires so the toggle flips off without
  // waiting for a list reload. Account-holder sessions carry null expiries (no time limit).
  const now = Date.now();
  let nextPrefillExpiry: string | null = null;
  let nextPrefillExpiryMs = Number.POSITIVE_INFINITY;
  if (guest) {
    for (const service of PREFILL_SERVICES) {
      if (!session[service.sessionEnabledField]) continue;
      const expiresAt = session[service.sessionExpiresAtField];
      if (expiresAt == null) continue;
      const expiresAtMs = Date.parse(expiresAt);
      if (expiresAtMs > now && expiresAtMs < nextPrefillExpiryMs) {
        nextPrefillExpiryMs = expiresAtMs;
        nextPrefillExpiry = expiresAt;
      }
    }
  }
  useActiveExpiry(nextPrefillExpiry, guest && nextPrefillExpiry !== null);

  const isGrantActive = (enabled: boolean, expiresAt: string | null | undefined): boolean =>
    enabled && (expiresAt == null || Date.parse(expiresAt) > now);
  const steamGrantActive = isGrantActive(
    session.steamPrefillEnabled,
    session.steamPrefillExpiresAt
  );
  const epicGrantActive = isGrantActive(session.epicPrefillEnabled, session.epicPrefillExpiresAt);
  const battlenetGrantActive = isGrantActive(
    session.battlenetPrefillEnabled,
    session.battlenetPrefillExpiresAt
  );
  const riotGrantActive = isGrantActive(session.riotPrefillEnabled, session.riotPrefillExpiresAt);
  const xboxGrantActive = isGrantActive(session.xboxPrefillEnabled, session.xboxPrefillExpiresAt);
  const grantActive = useMemo<Record<GameServiceId, boolean>>(
    () => ({
      steam: steamGrantActive,
      epic: epicGrantActive,
      battlenet: battlenetGrantActive,
      riot: riotGrantActive,
      xbox: xboxGrantActive
    }),
    [steamGrantActive, epicGrantActive, battlenetGrantActive, riotGrantActive, xboxGrantActive]
  );

  // A requested access is let go once the pushed session shows it, so a later change made
  // elsewhere is drawn as it arrives; any drafted access that now matches the shown session
  // without an active request is also cleared, again at the end of a save, which keeps every change
  // made while it ran.
  useEffect(() => {
    setRequestedAccess((previous: Partial<Record<GameServiceId, boolean>>) => {
      const shown = PREFILL_SERVICES.filter(
        (service: PrefillServiceConfig) => previous[service.id] === grantActive[service.id]
      );
      if (shown.length === 0) return previous;
      const rest = { ...previous };
      for (const service of shown) delete rest[service.id];
      return rest;
    });
    setDraftAccess((previous: Partial<Record<GameServiceId, boolean>>) => {
      const matched = PREFILL_SERVICES.filter(
        (service: PrefillServiceConfig) =>
          requestedAccess[service.id] === undefined &&
          previous[service.id] === grantActive[service.id]
      );
      if (matched.length === 0) return previous;
      const rest = { ...previous };
      for (const service of matched) delete rest[service.id];
      return rest;
    });
  }, [grantActive, requestedAccess, saving]);

  // A change back to the value the row shows without it is no change, so it leaves the draft, except
  // while Save runs, as in editPreference.
  const editAccess = (service: PrefillServiceConfig, enabled: boolean): void => {
    const shown = requestedAccess[service.id] ?? grantActive[service.id];
    setDraftAccess((previous: Partial<Record<GameServiceId, boolean>>) => {
      const rest = { ...previous };
      if (!saving && enabled === shown) delete rest[service.id];
      else rest[service.id] = enabled;
      return rest;
    });
  };

  const editThreads = (service: ThreadedService, threadCount: number | null): void => {
    const stored = prefs[service.preferenceThreadField] ?? null;
    setDraftThreads((previous: Partial<Record<GameServiceId, number | null>>) => {
      const rest = { ...previous };
      if (!saving && threadCount === stored) delete rest[service.id];
      else rest[service.id] = threadCount;
      return rest;
    });
  };

  // Sends every prefill row that changed. Thread limits go through the preferences write chain;
  // grants and revokes write the session row, so they run beside it. Their reply carries nothing; the
  // permission push updates the session shown, and it can arrive before the reply, so the sent access
  // is held from the moment it is sent. A row edited again while Save runs stays a change; a row
  // whose save failed keeps its edit.
  const savePrefillAccess = (): Promise<void>[] => {
    const sentAccess = draftAccess;
    const sentThreads = draftThreads;
    const threadWrites = PREFILL_SERVICES.filter(
      (service: PrefillServiceConfig): service is ThreadedService =>
        service.supportsMaxThreads && sentThreads[service.id] !== undefined
    ).map(async (service: ThreadedService): Promise<void> => {
      const threadCount = sentThreads[service.id] ?? null;
      await writePreference(service.preferenceThreadField, threadCount);
      setDraftThreads((previous: Partial<Record<GameServiceId, number | null>>) =>
        withoutSent(previous, service.id, threadCount)
      );
    });
    const accessWrites = PREFILL_SERVICES.filter(
      (service: PrefillServiceConfig) => sentAccess[service.id] !== undefined
    ).map(async (service: PrefillServiceConfig): Promise<void> => {
      const enabled = sentAccess[service.id] === true;
      setRequestedAccess((previous: Partial<Record<GameServiceId, boolean>>) => ({
        ...previous,
        [service.id]: enabled
      }));
      try {
        await ApiService.toggleGuestPrefillService(session.id, service.id, enabled);
      } catch (err: unknown) {
        setRequestedAccess((previous: Partial<Record<GameServiceId, boolean>>) => {
          const rest = { ...previous };
          delete rest[service.id];
          return rest;
        });
        throw err;
      }
      setDraftAccess((previous: Partial<Record<GameServiceId, boolean>>) =>
        withoutSent(previous, service.id, enabled)
      );
    });
    return [...threadWrites, ...accessWrites];
  };

  // The pane's one Save sends the prefill rows and the preference rows together.
  const saveAll = async (): Promise<void> => {
    if (getPendingValue<boolean>(saveKey) !== null) return;
    setPendingPreference(saveKey, true);
    let results: PromiseSettledResult<void>[];
    try {
      results = await Promise.allSettled([...savePrefillAccess(), ...savePreferences()]);
    } finally {
      dropPendingPreference(saveKey);
    }
    const failed = results.find(
      (result: PromiseSettledResult<void>): result is PromiseRejectedResult =>
        result.status === 'rejected'
    );
    setSaveFailure(
      failed === undefined
        ? null
        : failedWith({
            ...changeFailure(t('activeSessions.errors.savePreferences'), failed.reason),
            unanswered: isUnansweredError(failed.reason)
          })
    );
  };

  const onOffOptions = getOnOffOptions(t);
  const threadOptions = getThreadOptions(t);
  const timeFormatOptions = getTimeFormatOptions(t, guestTimeFormatKeys);
  const translatedRefreshRateOptions = refreshRateOptions.map(
    (option: { value: string; label: string }) => ({
      ...option,
      label: t(`user.guest.refreshRates.${option.value}`)
    })
  );
  // A row draws its edit waiting for Save, else the stored value. A Use default waiting for Save is a
  // null entry, which must not fall through to the stored value.
  const drawnPref = <K extends keyof UserPreferences>(key: K): UserPreferences[K] => {
    const drafted = draftPrefs[key];
    return drafted !== undefined ? drafted : prefs[key];
  };
  const drawnTheme = drawnPref('selectedTheme');
  const drawnRate = drawnPref('refreshRate');
  const drawnLocked = drawnPref('refreshRateLocked');
  const drawnFormats = drawnPref('allowedTimeFormats');
  // A user-role account without a rate of its own follows the install-wide rate, null while that is
  // not read.
  const defaultRate = guest ? defaultGuestRefreshRate : systemRate;
  const shownRate = drawnRate ?? defaultRate;
  const defaultFormats: string[] = defaultGuestPrefs.allowedTimeFormats;
  const defaultFormatsRead = !guestPrefsLoading && !guestPrefsError;
  const formatsKnown = drawnFormats != null || defaultFormatsRead;
  // While the default is not read, a session's own formats count as other than the default, so the
  // place of Use default is there from the start.
  const formatsOverridden =
    drawnFormats != null &&
    !(
      defaultFormatsRead &&
      drawnFormats.length === defaultFormats.length &&
      drawnFormats.every((format: string) => defaultFormats.includes(format))
    );
  const hasChanges =
    Object.keys(draftAccess).length > 0 ||
    Object.keys(draftThreads).length > 0 ||
    (Object.keys(draftPrefs) as (keyof UserPreferences)[]).some(rowDrawn);

  // The server's push showed the change as stored, so the failure has nothing left to say.
  if (saveFailure?.unanswered && !hasChanges) setSaveFailure(null);

  const loadErrorBlock = loadError !== null && (
    <ErrorBlock
      title={t('user.panes.prefs.loadFailed')}
      message={loadError}
      retryLabel={t('common.retry')}
      onRetry={retryPrefs}
      retrying={prefsRetrying}
    />
  );
  const sections = (
    <>
      {guest && (
        <PaneSection title={t('activeSessions.prefill.title')}>
          {guestThreadDefaults.error !== null && (
            <ErrorBlock
              title={t('user.errors.loadThreadConfig')}
              message={guestThreadDefaults.error}
              retryLabel={t('common.retry')}
              onRetry={guestThreadDefaults.retry}
              retrying={guestThreadDefaults.retrying}
            />
          )}
          <div className="users-svc-head" aria-hidden="true">
            <span>{t('user.panes.prefs.threads')}</span>
          </div>
          {PREFILL_SERVICES.map((service: PrefillServiceConfig) => {
            const ServiceIcon = service.icon;
            // A Use default waiting for Save is a null draft, which must not fall through to the
            // stored override.
            const draftThreadCount = draftThreads[service.id];
            const override = service.supportsMaxThreads
              ? draftThreadCount !== undefined
                ? draftThreadCount
                : (prefs[service.preferenceThreadField] ?? null)
              : null;
            // Undefined while the default this session follows is not read. After a failed read the
            // field stays empty and off, and the box above says why.
            const threadLimit = override ?? guestThreadDefaults.values[service.id];
            return (
              <div key={service.id} className="users-svc users-svc--one">
                <ServiceIcon size={20} className="users-svc__icon" />
                <span className="users-svc__name">{service.displayName}</span>
                <ToggleSwitch
                  size="md"
                  options={onOffOptions}
                  value={
                    (draftAccess[service.id] ??
                    requestedAccess[service.id] ??
                    grantActive[service.id])
                      ? 'on'
                      : 'off'
                  }
                  onChange={(value: string): void => editAccess(service, value === 'on')}
                />
                {service.supportsMaxThreads && (
                  <div className="users-svc__cells">
                    <div className="users-svc__cell">
                      <span className="users-svc__cell-label">{t('user.panes.prefs.threads')}</span>
                      <span className="user-settings-dropdown">
                        <HeldControl
                          ready={threadLimit !== undefined || guestThreadDefaults.error !== null}
                          className="w-full"
                        >
                          <EnhancedDropdown
                            variant="button"
                            size="md"
                            // '' is the "no limit" option, so an unread limit gets no options to match
                            options={threadLimit === undefined ? [] : threadOptions}
                            value={
                              threadLimit == null
                                ? ''
                                : String(Math.min(threadLimit, MAX_THREAD_VALUE))
                            }
                            placeholder="—"
                            disabled={threadLimit === undefined}
                            onChange={(value: string): void =>
                              editThreads(service, value === '' ? null : Number(value))
                            }
                            triggerAriaLabel={t('user.panes.prefs.threadsFor', {
                              service: service.displayName
                            })}
                            className="w-full"
                          />
                        </HeldControl>
                      </span>
                      {override !== null && (
                        <Button
                          variant="default"
                          size="md"
                          onClick={() => editThreads(service, null)}
                        >
                          {t('actions.useDefault')}
                        </Button>
                      )}
                    </div>
                  </div>
                )}
              </div>
            );
          })}
        </PaneSection>
      )}

      <PaneSection title={t('user.panes.sections.prefs')}>
        {rowDrawn('allowedTimeFormats') && guestPrefsError && (
          <ErrorBlock
            title={t('user.guest.errors.loadPreferences')}
            message={guestPrefsError}
            retryLabel={t('common.retry')}
            onRetry={reloadGuestPrefs}
          />
        )}
        {rowDrawn('selectedTheme') && (
          <PaneSettingRow label={t('activeSessions.labels.theme')}>
            {drawnTheme !== null && drawnTheme !== defaultGuestTheme && (
              <Button
                variant="default"
                size="md"
                onClick={() => editPreference('selectedTheme', null)}
              >
                {t('actions.useDefault')}
              </Button>
            )}
            <span className="user-settings-dropdown">
              <EnhancedDropdown
                variant="button"
                size="md"
                options={availableThemes.map((theme: ThemeOption) => ({
                  value: theme.id,
                  label: theme.name
                }))}
                value={drawnTheme ?? defaultGuestTheme}
                onChange={(value: string): void => editPreference('selectedTheme', value)}
                triggerAriaLabel={t('activeSessions.labels.theme')}
                className="w-full"
              />
            </span>
          </PaneSettingRow>
        )}

        {rowDrawn('refreshRate') && (
          <PaneSettingRow label={t('user.panes.prefs.refreshRate')}>
            {drawnRate != null && drawnRate !== defaultRate && (
              // Holds its place until the default can be compared, so it never adds a line later.
              <HeldControl ready={defaultRate !== null || Boolean(rateError)}>
                <Button
                  variant="default"
                  size="md"
                  onClick={() => editPreference('refreshRate', null)}
                >
                  {t('actions.useDefault')}
                </Button>
              </HeldControl>
            )}
            <span className="user-settings-dropdown">
              {shownRate === null && rateError ? (
                <FailedReadButton
                  label={t('user.panes.prefs.refreshRate')}
                  error={rateError}
                  onRetry={reloadRate}
                  className="w-full"
                />
              ) : (
                <HeldControl ready={shownRate !== null} className="w-full">
                  <EnhancedDropdown
                    variant="button"
                    size="md"
                    options={translatedRefreshRateOptions}
                    value={shownRate ?? ''}
                    onChange={(value: string): void => editPreference('refreshRate', value)}
                    triggerAriaLabel={t('user.panes.prefs.refreshRate')}
                    className="w-full"
                  />
                </HeldControl>
              )}
            </span>
          </PaneSettingRow>
        )}

        {rowDrawn('refreshRateLocked') && (
          <PaneSettingRow
            label={
              guest
                ? t('user.panes.prefs.mayChangeRate')
                : t('user.panes.prefs.accountMayChangeRate')
            }
          >
            {drawnLocked != null && (
              <Button
                variant="default"
                size="md"
                onClick={() => editPreference('refreshRateLocked', null)}
              >
                {t('actions.useDefault')}
              </Button>
            )}
            {/* Unset, a guest follows the lock for every guest and a user-role account may change its
                rate. */}
            <ToggleSwitch
              size="md"
              options={onOffOptions}
              value={(drawnLocked ?? (guest && guestRefreshRateLocked)) ? 'off' : 'on'}
              onChange={(value: string): void =>
                editPreference('refreshRateLocked', value === 'off')
              }
            />
          </PaneSettingRow>
        )}

        <PaneSettingRow label={t('user.guest.preferences.sharpCorners.label')}>
          <ToggleSwitch
            size="md"
            options={onOffOptions}
            value={drawnPref('sharpCorners') ? 'on' : 'off'}
            onChange={(value: string): void => editPreference('sharpCorners', value === 'on')}
          />
        </PaneSettingRow>

        <PaneSettingRow label={t('activeSessions.preferencesModal.tooltips')}>
          <ToggleSwitch
            size="md"
            options={onOffOptions}
            value={drawnPref('disableTooltips') ? 'off' : 'on'}
            onChange={(value: string): void => editPreference('disableTooltips', value === 'off')}
          />
        </PaneSettingRow>

        {rowDrawn('disableStickyNotifications') && (
          <>
            <PaneSettingRow label={t('activeSessions.preferencesModal.stickyNotifications.title')}>
              <ToggleSwitch
                size="md"
                options={onOffOptions}
                value={drawnPref('disableStickyNotifications') ? 'off' : 'on'}
                onChange={(value: string): void =>
                  editPreference('disableStickyNotifications', value === 'off')
                }
              />
            </PaneSettingRow>

            <PaneSettingRow label={t('user.panes.prefs.keepVisible')}>
              <ToggleSwitch
                size="md"
                options={onOffOptions}
                value={drawnPref('picsAlwaysVisible') ? 'on' : 'off'}
                onChange={(value: string): void =>
                  editPreference('picsAlwaysVisible', value === 'on')
                }
              />
            </PaneSettingRow>
          </>
        )}

        <PaneSettingRow label={t('user.guest.preferences.datasourceLabels.label')}>
          <ToggleSwitch
            size="md"
            options={onOffOptions}
            value={drawnPref('showDatasourceLabels') ? 'on' : 'off'}
            onChange={(value: string): void =>
              editPreference('showDatasourceLabels', value === 'on')
            }
          />
        </PaneSettingRow>

        {rowDrawn('allowedTimeFormats') && (
          <PaneSettingRow label={t('user.panes.prefs.timeFormats')}>
            {formatsOverridden && (
              <HeldControl ready={!guestPrefsLoading}>
                <Button
                  variant="default"
                  size="md"
                  onClick={() => editPreference('allowedTimeFormats', null)}
                >
                  {t('actions.useDefault')}
                </Button>
              </HeldControl>
            )}
            <span className="user-settings-dropdown">
              <HeldControl ready={drawnFormats != null || !guestPrefsLoading} className="w-full">
                <MultiSelectDropdown
                  options={timeFormatOptions}
                  values={drawnFormats ?? (defaultFormatsRead ? defaultFormats : [])}
                  onChange={(formats: string[]): void =>
                    editPreference('allowedTimeFormats', formats)
                  }
                  placeholder={formatsKnown ? t('user.guest.timeFormats.placeholder') : '—'}
                  disabled={!formatsKnown}
                  minSelections={1}
                  dropdownWidth="w-80"
                  alignRight
                  className="w-full"
                />
              </HeldControl>
            </span>
          </PaneSettingRow>
        )}
      </PaneSection>
    </>
  );
  const saveBar = (
    <SaveBar
      dirty={hasChanges}
      saving={saving}
      failure={
        saveFailure === null ? null : (
          <Alert color="error" title={saveFailure.title} key={saveFailure.attempt}>
            <p className="text-sm">{saveFailure.text}</p>
          </Alert>
        )
      }
      label={t('common.save')}
      onSave={() => void saveAll()}
    />
  );

  // Until the preferences are read, the rows stand hidden with their default values, so nothing below
  // moves when the read answers. They are not the pane body's own children yet, so its spacing is
  // repeated here: 32px between sections, and a last Save bar that covers the body's padding.
  if (!prefsLoaded) {
    return (
      <HeldHeight
        loading={
          <div className="flex flex-col gap-6 pt-2 [.pane-body>:last-child_&]:-mb-4 lg:[.pane-body>:last-child_&]:-mb-6">
            <div className="flex flex-col gap-8">{sections}</div>
            {saveBar}
          </div>
        }
      >
        <div className="mb-auto">{loadErrorBlock || <LoadingState shape="fields" rows={4} />}</div>
      </HeldHeight>
    );
  }

  return (
    <>
      {loadErrorBlock}
      {sections}
      {saveBar}
    </>
  );
};

export default SessionPreferences;
