// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

import { useEffect, useCallback, useState, useRef, type RefObject } from 'react';
import { useTranslation } from 'react-i18next';
import { currentCachedAppIds, resolveCachedAppIds } from './cachedApps';
import {
  completeCacheApps,
  groupCacheApps,
  markCacheAppsUnknown,
  type AppCacheStatus
} from './cacheStatus';
import { Card, CardContent } from '../../ui/Card';
import { Button } from '../../ui/Button';
import { Tooltip } from '../../ui/Tooltip';
import { Alert } from '../../ui/Alert';
import { ErrorBlock } from '../../ui/ErrorBlock';
import { HeldHeight } from '../../ui/HeldHeight';
import { ConfirmationModal } from '@components/common/ConfirmationModal';
import { CustomScrollbar } from '@components/ui/CustomScrollbar';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { SteamAuthModal } from '@components/modals/auth/SteamAuthModal';
import { EpicAuthModal } from '@components/modals/auth/EpicAuthModal';
import { XboxAuthModal } from '@components/modals/auth/XboxAuthModal';
import { usePersistentSteamAuth } from '@hooks/usePersistentSteamAuth';
import { usePersistentEpicAuth } from '@hooks/usePersistentEpicAuth';
import { usePersistentXboxAuth } from '@hooks/usePersistentXboxAuth';
import {
  getPersistentLoginFailure,
  getPersistentLoginState,
  hasActivePersistentLogin,
  loginEndsAt,
  resetPersistentLoginState,
  usePersistentLoginStoreState
} from '@components/features/management/schedules/scheduled-prefill/persistentLoginStore';
import { getPrefillLoginKey } from './hooks/usePrefillEventHandlers';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { useReconnectRefetch } from '@hooks/useReconnectRefetch';
import { ActivityLog } from './ActivityLog';
import { GameSelectionModal, type OwnedGame } from './GameSelectionModal';
import { NetworkStatusSection } from './NetworkStatusSection';
import ApiService from '@services/api.service';
import { ApiError, assertOk } from '@services/apiError';
import { usePrefillContext } from '@contexts/usePrefillContext';
import { useAuth } from '@contexts/useAuth';
import { useMockMode } from '@contexts/useMockMode';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import {
  failedResetIncludes,
  type DatabaseResetProgressEvent,
  type DatabaseResetTableId
} from '@contexts/SignalRContext/types';
import { API_BASE } from '@utils/constants';
import {
  changeFailure,
  getChangeErrorMessage,
  getErrorMessage,
  isUnansweredError
} from '@utils/error';
import { failedWith, type ChangeFailure } from '@utils/failureAttempt';
import { parseUtcDate } from '@utils/timezone';
import { LONG_CHANGE_TIMEOUT_MS, saveInTurn, unfinishedSave } from '@utils/saveQueue';
import { shownGameName } from '@utils/shownGameName';
import type { SaveAnswer } from '@services/preferences.service';

import { ScrollText, Timer, LogIn } from 'lucide-react';

import { useGameService } from '@contexts/useGameService';
import type { GameServiceId } from '@/types/gameService';

// Import extracted components
import { PrefillHomePage } from './PrefillHomePage';
import { PrefillLoadingState } from './PrefillLoadingState';
import { PrefillProgressCard } from './PrefillProgressCard';
import {
  getPrefillRunProgress,
  isPrefillRunActive,
  supportsConcurrentPrefill
} from './hooks/prefillTypes';
import { PrefillCommandButtons } from './PrefillCommandButtons';
import { usePrefillSignalR } from './hooks/usePrefillSignalR';
import { prefillServiceConfig } from './hooks/prefillServiceConfig';
import {
  type PrefillPanelProps,
  type CommandType,
  type EstimatedSize,
  type EstimatedSizeApp,
  type PrefillDefaults,
  ALL_LANGUAGES,
  formatBytes,
  formatTimeRemaining,
  shownLanguageName
} from './types';
import { MAX_THREAD_VALUE } from './hooks/prefillConstants';
import { ESTIMATE_REASON_KEYS, isSizeUnread, partialEstimateText } from './estimateText';
import type { DaemonAuthState } from '@/types/operations';

export function PrefillPanel({ onSessionEnd }: PrefillPanelProps) {
  const { selectedService, setSelectedService } = useGameService();
  const [pendingService, setPendingService] = useState<GameServiceId | null>(null);

  const hubPath = prefillServiceConfig(selectedService).hubPath;

  const handleServiceStart = useCallback(
    (serviceId: GameServiceId) => {
      if (serviceId !== selectedService) {
        setSelectedService(serviceId);
      }
      setPendingService(serviceId);
    },
    [selectedService, setSelectedService]
  );

  const handlePendingHandled = useCallback(() => {
    setPendingService(null);
  }, []);

  return (
    <ServicePrefillPanel
      key={selectedService}
      onSessionEnd={onSessionEnd}
      hubPath={hubPath}
      serviceId={selectedService}
      pendingService={pendingService}
      onPendingServiceHandled={handlePendingHandled}
      onServiceStart={handleServiceStart}
    />
  );
}

/** The reset tables the library's cached marks come from; a failed reset of either reloads it. */
const SHOWN_TABLES: readonly DatabaseResetTableId[] = ['PrefillCachedDepots', 'PrefillCachedApps'];
// Resting store state objects already handled for failure logging, so returning to the page does
// not repeat a line while a new refusal with the same text (a new object) still logs once.
const reportedFailureStates = new WeakSet<ReturnType<typeof getPersistentLoginState>>();
// Sign-in prompts whose line the activity log already has, so returning to the page while one waits
// does not repeat it. The name and password asks of one sign-in share its operation id.
const loggedPrompts = new Set<string>();

/** The save queue's name for the Riot languages, which a Riot Start asks for too. */
const LANGUAGES_SAVE = 'prefillLanguages';

// The hub's Clear temp cache answer: a refused or failed clear carries the key of its reason.
type ClearCacheResult = { success: true } | { success: false; stageKey: string };

// Runs the calls that share `turnRef` one after another; a failed one lets the next go.
const takeTurn = <T,>(turnRef: RefObject<Promise<void>>, send: () => Promise<T>): Promise<T> => {
  const turn = turnRef.current.then(send);
  turnRef.current = turn.then(
    () => undefined,
    () => undefined
  );
  return turn;
};

interface ServicePrefillPanelProps extends PrefillPanelProps {
  hubPath: string;
  serviceId: GameServiceId;
  pendingService: GameServiceId | null;
  onPendingServiceHandled: () => void;
  onServiceStart: (serviceId: GameServiceId) => void;
}
function ServicePrefillPanel({
  onSessionEnd,
  hubPath,
  serviceId,
  pendingService,
  onPendingServiceHandled,
  onServiceStart
}: ServicePrefillPanelProps) {
  const { t } = useTranslation();
  const { mockMode } = useMockMode();
  const serviceConfig = prefillServiceConfig(serviceId);
  const serviceBasePath = serviceConfig.serviceBasePath;
  const ServiceIcon = serviceConfig.icon;
  const serviceName = t(serviceConfig.serviceNameKey);
  const hasExpiredRef = useRef(false);
  const gamesCacheRef = useRef<{
    sessionId: string | null;
    platforms: string | null;
    fetchedAt: number;
    ownedGames: OwnedGame[];
    cachedAppIds: string[];
    outdatedAppIds: string[];
    unknownAppIds: string[];
    cacheApps: AppCacheStatus[];
    cacheMessage: string | null;
    hasData: boolean;
  } | null>(null);
  const gamesCacheWindowMs = 5 * 60 * 1000;
  const reloadGamesRef = useRef<Promise<void> | null>(null);
  const reloadGamesAgainRef = useRef(false);
  // Whether a click waits for the next forced library pass. The Activity Log names a failed pass only then.
  const reloadAskedRef = useRef(false);
  const gamesRequestRef = useRef<AbortController | null>(null);
  const gamesEpochRef = useRef(0);
  const gamesKeyRef = useRef('');
  const saveSelectionRequestRef = useRef(0);
  const gameAuthRef = useRef<{ key: string; authenticated: boolean } | null>(null);

  // Use context for log entries (persists across tab switches)
  const {
    logEntries,
    addLog,
    clearLogs,
    runCompletions,
    isRunCompletionDismissed,
    clearAllPrefillStorage
  } = usePrefillContext();

  const {
    isAdmin,
    sessionType,
    steamPrefillEnabled,
    epicPrefillEnabled,
    battlenetPrefillEnabled,
    riotPrefillEnabled,
    xboxPrefillEnabled
  } = useAuth();

  // Main SignalR hub for system-level events (PrefillDefaultsChanged). Named apart from
  // `signalR.isConnected` below, which is the per-service prefill daemon hub and carries none of
  // these broadcasts.
  const { on: onSignalR, off: offSignalR, isConnected: isMainHubConnected } = useSignalR();
  const { notifyError } = useErrorHandler();

  // Local UI state
  const [showAuthModal, setShowAuthModal] = useState(false);
  const [isExecuting, setIsExecuting] = useState(false);

  // Game selection state
  const [ownedGames, setOwnedGames] = useState<OwnedGame[]>([]);
  const [selectedAppIds, setSelectedAppIds] = useState<string[]>([]);
  const [showGameSelection, setShowGameSelection] = useState(false);
  const [isLoadingGames, setIsLoadingGames] = useState(false);
  const [cachedAppIds, setCachedAppIds] = useState<string[]>([]);
  const [outdatedAppIds, setOutdatedAppIds] = useState<string[]>([]);
  const [unknownAppIds, setUnknownAppIds] = useState<string[]>([]);
  const [cacheApps, setCacheApps] = useState<AppCacheStatus[]>([]);
  const [cacheMessage, setCacheMessage] = useState<string | null>(null);
  const [gameLoadError, setGameLoadError] = useState<{ title: string; message: string } | null>(
    null
  );
  const [isUsingGamesCache, setIsUsingGamesCache] = useState(false);
  const [isClearingAllCache, setIsClearingAllCache] = useState(false);
  const [clearCacheError, setClearCacheError] = useState<ChangeFailure | null>(null);
  const showGameSelectionRef = useRef(showGameSelection);
  showGameSelectionRef.current = showGameSelection;
  const cachedAppIdsRef = useRef(cachedAppIds);
  cachedAppIdsRef.current = cachedAppIds;
  const cacheAppsRef = useRef(cacheApps);
  cacheAppsRef.current = cacheApps;
  const cacheMessageRef = useRef(cacheMessage);
  cacheMessageRef.current = cacheMessage;

  // Prefill settings state
  const [selectedOS, setSelectedOS] = useState<string[]>(['windows', 'linux', 'macos']);
  const [maxConcurrency, setMaxConcurrency] = useState<string>('auto');
  const [maxThreadLimit, setMaxThreadLimit] = useState<number | null>(null);
  const [autoMaxConcurrency, setAutoMaxConcurrency] = useState<number | null>(null);
  // Every answer brings the Auto budget, so while it is null the settings are start values that
  // nobody saved.
  const settingsRead = autoMaxConcurrency !== null;
  const [mode, setMode] = useState<string>('full');
  const [languages, setLanguages] = useState<string[]>(['en']);
  // The languages the server holds, joined, as the last defaults read gave them. The marks and the
  // size answer for these, not for a pick that is still being saved. Empty on every other service.
  const [languagesKey, setLanguagesKey] = useState('');
  // True from a pick of the languages until its save has ended and the stored list was read.
  const [languagesSettling, setLanguagesSettling] = useState(false);
  const [defaultsError, setDefaultsError] = useState<string | null>(null);
  const [defaultsLoading, setDefaultsLoading] = useState(false);
  // Mount, Retry and three SignalR events all start this read, so only the newest may write.
  const defaultsRequestRef = useRef(0);
  // A pick the server has not stored: a guest or user-role pick, or an admin pick whose save is
  // still in flight. A read that lands meanwhile caps it instead of replacing it. A pick whose save
  // got no answer is `unanswered` and holds until a read answers.
  const localPickRef = useRef<{
    value: string;
    unanswered: boolean;
  } | null>(null);
  // The same hold for the platform list, for the download mode and for the languages.
  const localOsPickRef = useRef<{
    value: string[];
    unanswered: boolean;
  } | null>(null);
  const localModePickRef = useRef<{
    value: string;
    unanswered: boolean;
  } | null>(null);
  const localLanguagesPickRef = useRef<{
    value: string[];
    unanswered: boolean;
  } | null>(null);

  // Load prefill defaults from server (reusable for initial load + SignalR refresh)
  const loadPrefillDefaults = useCallback(async () => {
    const request = ++defaultsRequestRef.current;
    setDefaultsLoading(true);
    try {
      const defaults = await ApiService.getPrefillDefaults(serviceId);
      if (request !== defaultsRequestRef.current) return;
      // This answer says what the server kept of a pick whose save got no answer.
      if (localOsPickRef.current?.unanswered) localOsPickRef.current = null;
      if (localPickRef.current?.unanswered) localPickRef.current = null;
      if (localModePickRef.current?.unanswered) localModePickRef.current = null;
      if (localLanguagesPickRef.current?.unanswered) localLanguagesPickRef.current = null;
      if (defaults.operatingSystems && Array.isArray(defaults.operatingSystems)) {
        const platforms = localOsPickRef.current?.value ?? defaults.operatingSystems;
        // The size is read again when this array changes, so a read of the same platforms keeps it.
        setSelectedOS((shown) => (shown.join(',') === platforms.join(',') ? shown : platforms));
      }
      const limit: number | null = defaults.maxThreadLimit ?? null;
      setMaxThreadLimit(limit);
      setAutoMaxConcurrency(defaults.autoMaxConcurrency);

      // Clamp concurrency to the guest thread limit and the daemon maximum so the dropdown
      // never selects a value that exceeds the allowed maximum
      const cap = Math.min(limit ?? MAX_THREAD_VALUE, MAX_THREAD_VALUE);
      let concurrency: string = localPickRef.current?.value ?? (defaults.maxConcurrency || 'auto');
      // Migrate legacy "max" saved value to numeric equivalent
      if (concurrency === 'max') {
        concurrency = String(cap);
      }
      const numeric = parseInt(concurrency, 10);
      if (!isNaN(numeric) && numeric > cap) {
        concurrency = String(cap);
      }
      setMaxConcurrency(concurrency);
      setMode(localModePickRef.current?.value ?? defaults.mode);
      if (serviceId === 'riot') {
        setLanguages(localLanguagesPickRef.current?.value ?? defaults.languages);
        setLanguagesKey(defaults.languages.join(','));
        setLanguagesSettling(localLanguagesPickRef.current !== null);
      }
      setDefaultsError(null);
    } catch (err) {
      if (request !== defaultsRequestRef.current) return;
      setDefaultsError(getErrorMessage(err));
    } finally {
      if (request === defaultsRequestRef.current) setDefaultsLoading(false);
    }
  }, [serviceId]);

  // Load on mount
  useEffect(() => {
    loadPrefillDefaults();
  }, [loadPrefillDefaults]);

  // A settings broadcast sent while the connection was down is lost, and a read that failed then
  // left the box up. Read again once the main hub is live.
  useReconnectRefetch(isMainHubConnected, () => void loadPrefillDefaults());

  // Listen for PrefillDefaultsChanged (admin changes OS/concurrency),
  // this service's guest config event (admin changes this service's guest thread limit),
  // and UserPreferencesUpdated (admin changes per-session thread limit) - re-fetch
  // to get session-resolved effective maxThreadLimit
  useEffect(() => {
    const guestConfigChangedEvent = prefillServiceConfig(serviceId).guestConfigChangedEvent;
    onSignalR('PrefillDefaultsChanged', loadPrefillDefaults);
    onSignalR(guestConfigChangedEvent, loadPrefillDefaults);
    onSignalR('UserPreferencesUpdated', loadPrefillDefaults);
    return () => {
      offSignalR('PrefillDefaultsChanged', loadPrefillDefaults);
      offSignalR(guestConfigChangedEvent, loadPrefillDefaults);
      offSignalR('UserPreferencesUpdated', loadPrefillDefaults);
    };
  }, [serviceId, onSignalR, offSignalR, loadPrefillDefaults]);

  // Save prefill defaults to API. The endpoint refuses guests and user-role accounts, so their
  // choice stays local and still applies to this session's runs. A failed admin save shows an
  // error, and the pick's hold reads the stored value back onto the control at once. A save that
  // got no answer is not a refusal: the server takes no request token, so it may still store it.
  const savePrefillDefaults = useCallback(
    async (labelKey: string, changes: Partial<PrefillDefaults>): Promise<SaveAnswer> => {
      if (!isAdmin || sessionType === 'user') return 'saved';
      try {
        await ApiService.updatePrefillDefaults(changes);
        return 'saved';
      } catch (err) {
        if (isUnansweredError(err)) {
          notifyError(t(labelKey), t('common.errors.changeNoAnswer'));
          return 'noAnswer';
        }
        notifyError(t('prefill.errors.saveSettingsFailed'), err);
        return 'failed';
      }
    },
    [isAdmin, sessionType, notifyError, t]
  );

  // Holds a settings pick on its control until the server answers its save. Saves run one after
  // another through the page-wide queue, so order survives closing and reopening the page.
  const holdPick = useCallback(
    <T,>(
      key: string,
      ref: { current: { value: T; unanswered: boolean } | null },
      value: T,
      save: (value: T) => Promise<SaveAnswer>
    ) => {
      const pick = { value, unanswered: false };
      ref.current = pick;
      let sent = false;
      void saveInTurn(key, () => {
        sent = true;
        return save(value);
      }).then((answer: SaveAnswer) => {
        if (answer === 'saved') {
          // The PrefillDefaultsChanged read after a stored save carries the new value. A guest's
          // or user's pick is never stored, so it keeps its place. A newer pick still holds its
          // place until its own save answers.
          if (isAdmin && sessionType !== 'user' && ref.current === pick) ref.current = null;
          // The size waits for the stored languages, so a broadcast lost with the connection must
          // not hold it back.
          if (key === LANGUAGES_SAVE) void loadPrefillDefaults();
          return;
        }
        // A save with no answer may still be stored, so the pick keeps its place until the read
        // started here, or any later one, answers with what the server kept.
        if (answer === 'noAnswer') {
          pick.unanswered = true;
          void loadPrefillDefaults();
          return;
        }
        // The queue drops a save unsent when the session changes, so no error was shown for it. A
        // Riot Start that waited for the languages ends without a run and needs that reason.
        if (key === LANGUAGES_SAVE && !sent) notifyError(t('prefill.errors.saveSettingsFailed'));
        // A refused save sends no PrefillDefaultsChanged, and the next run uses the stored value,
        // so read it back now. A newer pick still holds its place.
        if (ref.current === pick) ref.current = null;
        void loadPrefillDefaults();
      });
    },
    [isAdmin, sessionType, loadPrefillDefaults, notifyError, t]
  );

  // Wrapper setters that also persist to API
  const handleOSChange = useCallback(
    (newOS: string[]) => {
      setSelectedOS(newOS);
      holdPick('prefillOperatingSystems', localOsPickRef, newOS, (value) =>
        savePrefillDefaults('prefill.runs.platformsLabel', { operatingSystems: value })
      );
      addLog(
        'info',
        t('prefill.log.platformsChanged', {
          platforms: newOS.map((v) => t(`prefill.settings.os.${v}.label`)).join(', ')
        })
      );
    },
    [holdPick, savePrefillDefaults, addLog, t]
  );

  const handleConcurrencyChange = useCallback(
    (newConcurrency: string) => {
      setMaxConcurrency(newConcurrency);
      holdPick('prefillMaxConcurrency', localPickRef, newConcurrency, (value) =>
        savePrefillDefaults('prefill.settings.downloadThreads', { maxConcurrency: value })
      );
      addLog('info', t('prefill.log.connectionsChanged', { value: newConcurrency }));
    },
    [holdPick, savePrefillDefaults, addLog, t]
  );

  const handleModeChange = useCallback(
    (newMode: string) => {
      setMode(newMode);
      holdPick('prefillMode', localModePickRef, newMode, (value) =>
        savePrefillDefaults('prefill.mode.label', { mode: value })
      );
    },
    [holdPick, savePrefillDefaults]
  );

  const handleLanguagesChange = useCallback(
    (picked: string[]) => {
      // "All languages" stands alone: picking it drops the others, and picking one drops it.
      const newLanguages = !picked.includes(ALL_LANGUAGES)
        ? picked
        : languages.includes(ALL_LANGUAGES)
          ? picked.filter((language) => language !== ALL_LANGUAGES)
          : [ALL_LANGUAGES];
      setLanguages(newLanguages);
      setLanguagesSettling(true);
      holdPick(LANGUAGES_SAVE, localLanguagesPickRef, newLanguages, (value) =>
        savePrefillDefaults('prefill.languages.label', { languages: value })
      );
      addLog(
        'info',
        t('prefill.log.languagesChanged', {
          languages: newLanguages.map(shownLanguageName).join(', ')
        })
      );
    },
    [languages, holdPick, savePrefillDefaults, addLog, t]
  );

  // Confirmation dialog state
  const [pendingConfirmCommand, setPendingConfirmCommand] = useState<CommandType | null>(null);
  const [estimatedSize, setEstimatedSize] = useState<EstimatedSize>({
    bytes: 0,
    loading: false
  });
  // Monotonic id for size-estimate requests. Each fetch captures the current id; a slower
  // in-flight request whose id is no longer current (the selection changed, or a newer retry
  // started) must not commit its result over the newer state.
  const estimateRequestIdRef = useRef(0);
  // Selection+OS+bytes of the last estimate written to the activity log, so refetches of the
  // same answer (reconnects, resolve polling) do not repeat the entry.
  const estimateLoggedRef = useRef<string | null>(null);
  // Goes up when the cached list may have changed, so the estimate below is read again.
  const [estimateRefreshes, setEstimateRefreshes] = useState(0);
  // What the last estimate was started for: a read for the same picks keeps the shown size.
  const estimateInputsRef = useRef<{
    selectedAppIds: string[];
    selectedOS: string[];
    languagesKey: string;
    estimateRefreshes: number;
  } | null>(null);
  const runActiveRef = useRef(false);

  // Handle auth state changes from backend SignalR events.
  const handleAuthStateChanged = useCallback(
    (newState: DaemonAuthState) => {
      // PrefillDaemonServiceBase emits Authenticated, LoggingIn and NotAuthenticated; credential
      // prompts arrive via CredentialChallenge into the shared login store.
      switch (newState) {
        case 'Authenticated':
          signalR.setIsLoggedIn(true);
          setShowAuthModal(false);
          addLog('success', t('prefill.log.loginSuccess', { service: serviceName }));
          break;
        case 'NotAuthenticated':
          signalR.setIsLoggedIn(false);
          break;
        case 'LoggingIn':
          break;
      }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [addLog, t, serviceName]
  );

  // SignalR hook - manages connection, session, and progress
  const signalR = usePrefillSignalR({
    onSessionEnd,
    addLog,
    onAuthStateChanged: handleAuthStateChanged,
    clearAllPrefillStorage,
    hubPath,
    serviceId
  });

  const loginKey = getPrefillLoginKey(serviceId, signalR.session?.id ?? null);
  const steamAuth = usePersistentSteamAuth({ loginKey: serviceId === 'steam' ? loginKey : null });
  const epicAuth = usePersistentEpicAuth({ loginKey: serviceId === 'epic' ? loginKey : null });
  const xboxAuth = usePersistentXboxAuth({ loginKey: serviceId === 'xbox' ? loginKey : null });
  const { dismissModal, resumeModal } =
    serviceId === 'epic' ? epicAuth : serviceId === 'xbox' ? xboxAuth : steamAuth;
  const entry = usePersistentLoginStoreState(loginKey);
  const authLoginDeadline =
    entry.loginDeadline === null ? null : loginEndsAt(entry.loginDeadline, entry.phoneDeadline);
  const promptId = entry.pendingChallenge?.challengeId ?? null;
  const promptType = entry.pendingChallenge?.credentialType ?? null;
  const promptOperationId = entry.pendingChallenge?.operationId ?? null;
  useEffect(() => {
    if (promptId === null || loginKey === null) return;
    const asksCredentials = promptType === 'username' || promptType === 'password';
    const prompt = asksCredentials ? (promptOperationId ?? promptId) : promptId;
    if (!loggedPrompts.has(prompt)) {
      loggedPrompts.add(prompt);
      if (asksCredentials) {
        addLog('auth', t('prefill.log.credentialsRequired', { service: serviceName }));
      } else {
        const line =
          promptType === '2fa'
            ? 'twoFactorRequired'
            : promptType === 'steamguard'
              ? 'steamGuardRequired'
              : promptType === 'device-confirmation'
                ? 'deviceConfirmationRequired'
                : promptType === 'authorization-url'
                  ? 'authorizationUrlRequired'
                  : null;
        if (line) addLog('auth', t(`prefill.log.${line}`));
      }
    }
    if (!getPersistentLoginState(loginKey).dismissed) setShowAuthModal(true);
    // Only a new prompt id opens the dialog and appends its activity line.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [promptId]);
  const signedIn = entry.authenticated;
  const { setIsLoggedIn } = signalR;
  // A start answered "signed in" and a session update come without the state push that marks the page.
  useEffect(() => {
    if (!signedIn) return;
    setIsLoggedIn(true);
    setShowAuthModal(false);
  }, [signedIn, setIsLoggedIn]);
  const currentSessionId = signalR.session?.id ?? null;
  useEffect(() => {
    if (currentSessionId === null) setShowAuthModal(false);
  }, [currentSessionId]);
  const loginRunning = entry.loading || entry.pendingChallenge !== null;
  const failure = getPersistentLoginFailure(entry);
  const sessionAuthState = signalR.session?.authState ?? null;
  useEffect(() => {
    if (loginRunning || failure === null || sessionAuthState === 'Authenticated') return;
    if (reportedFailureStates.has(entry)) return;
    reportedFailureStates.add(entry);
    if (!showAuthModal) addLog('error', failure);
  }, [entry, failure, loginRunning, sessionAuthState, showAuthModal, addLog]);
  const closeAuthModal = useCallback(() => {
    if (loginKey !== null && hasActivePersistentLogin(loginKey)) dismissModal();
    setShowAuthModal(false);
  }, [dismissModal, loginKey]);

  // Timer for session countdown
  useEffect(() => {
    if (!signalR.session || signalR.session.status !== 'Active') return;
    hasExpiredRef.current = false;

    const interval = setInterval(() => {
      const remaining = Math.max(
        0,
        Math.floor((parseUtcDate(signalR.session!.expiresAt).getTime() - Date.now()) / 1000)
      );
      signalR.setTimeRemaining(remaining);

      if (remaining <= 0 && !hasExpiredRef.current) {
        hasExpiredRef.current = true;
        signalR.setTimeRemaining(0);
        signalR.setIsLoggedIn(false);
        // Expiry is already signaled downstream by `timeRemaining <= 0`
        // (every consumer guards with `status === 'Active' && timeRemaining > 0`).
        // Previously we also mutated session.status to a synthetic 'Expired' - nothing
        // read that value, so it was dead state. Dropped to keep the DTO status aligned
        // with the backend's `DaemonSessionStatus` union.
      }
    }, 1000);

    return () => clearInterval(interval);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [signalR.session, signalR.setSession, signalR.setIsLoggedIn, signalR.setTimeRemaining]);

  // Auto-create session when service was started from home page
  useEffect(() => {
    // The page joined a session that was already running, so the start has what it asked for.
    if (pendingService && signalR.session) {
      onPendingServiceHandled();
      return;
    }
    if (pendingService && signalR.startResultLost) {
      onPendingServiceHandled();
      return;
    }
    if (
      pendingService &&
      !signalR.isInitializing &&
      !signalR.isCreating &&
      !signalR.isConnecting &&
      !signalR.hubConnectFailed &&
      !signalR.session
    ) {
      signalR.createSession(clearLogs);
      onPendingServiceHandled();
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [
    pendingService,
    signalR.isInitializing,
    signalR.isCreating,
    signalR.isConnecting,
    signalR.hubConnectFailed,
    signalR.startResultLost,
    signalR.session,
    signalR.createSession,
    clearLogs,
    onPendingServiceHandled
  ]);

  // Helper to call prefill REST API
  const callPrefillApi = useCallback(
    async (
      sessionId: string,
      options: {
        all?: boolean;
        recent?: boolean;
        recentlyPurchased?: boolean;
        top?: number;
        force?: boolean;
      } = {}
    ) => {
      const requestBody: Record<string, unknown> = { ...options };
      if (!options.all && !options.recent && !options.recentlyPurchased && !options.top) {
        requestBody.appIds = [...selectedAppIds];
      }

      if (selectedOS.length > 0 && selectedOS.length < 3) {
        requestBody.operatingSystems = selectedOS;
      }

      if (maxConcurrency !== 'auto') {
        const parsed = parseInt(maxConcurrency, 10);
        if (!isNaN(parsed) && parsed > 0) {
          requestBody.maxConcurrency = parsed;
        }
      }

      // A mode pick whose save has not answered is not stored yet, so the Start names it.
      if (localModePickRef.current) {
        requestBody.mode = localModePickRef.current.value;
      }

      const response = await fetch(
        `${API_BASE}/${serviceBasePath}/sessions/${sessionId}/prefill`,
        ApiService.getJsonFetchOptions(requestBody, {
          method: 'POST',
          signal: AbortSignal.timeout(LONG_CHANGE_TIMEOUT_MS)
        })
      );

      // The 409 "already running" body shape is `{ error: ... }`; other error paths use
      // `{ message: ... }`. assertOk reads both, so the specific reason surfaces either way.
      await assertOk(response);

      const result = await response.json();
      await signalR.refreshRuns();
      return result;
    },
    [selectedOS, maxConcurrency, signalR, selectedAppIds, serviceBasePath]
  );

  useEffect(() => {
    gamesRequestRef.current?.abort();
    gamesKeyRef.current = `${serviceId}:${signalR.session?.id ?? ''}`;
    gamesEpochRef.current += 1;
    reloadGamesRef.current = null;
    reloadGamesAgainRef.current = false;
    gamesCacheRef.current = null;
    setCachedAppIds([]);
    setOutdatedAppIds([]);
    setUnknownAppIds([]);
    setCacheApps([]);
    setCacheMessage(null);
    setGameLoadError(null);
    setOwnedGames([]);
    setSelectedAppIds([]);
    setShowGameSelection(false);
    setPendingConfirmCommand(null);
    setIsLoadingGames(false);
    setIsClearingAllCache(false);
    return () => {
      gamesRequestRef.current?.abort();
      gamesEpochRef.current += 1;
      gamesKeyRef.current = '';
      reloadGamesRef.current = null;
      reloadGamesAgainRef.current = false;
    };
  }, [serviceId, signalR.session?.id]);

  gamesKeyRef.current = `${serviceId}:${signalR.session?.id ?? ''}`;

  // The cached marks answer for the chosen platforms and, on Riot, for the stored languages, so a
  // library read for others is not reused.
  const platformsKey = `${selectedOS.join(',')}|${languagesKey}`;

  const loadGames = useCallback(
    async (force = false) => {
      const asked = !force || reloadAskedRef.current;
      reloadAskedRef.current = false;
      if (!signalR.session) return;
      const key = `${serviceId}:${signalR.session.id}`;
      if (gamesKeyRef.current !== key) return;
      if (force && gamesCacheRef.current) gamesCacheRef.current.platforms = null;
      gamesRequestRef.current?.abort();
      const controller = new AbortController();
      gamesRequestRef.current = controller;
      const signal = controller.signal;
      const isCurrent = () =>
        gamesRequestRef.current === controller &&
        !controller.signal.aborted &&
        gamesKeyRef.current === key;
      setIsLoadingGames(true);
      let fetchedGames: OwnedGame[] | null = null;
      try {
        const gamesCache = gamesCacheRef.current;
        const isCacheFresh =
          !force &&
          gamesCache &&
          gamesCache.hasData &&
          gamesCache.sessionId === signalR.session.id &&
          gamesCache.platforms === platformsKey &&
          Date.now() - gamesCache.fetchedAt < gamesCacheWindowMs;

        if (isCacheFresh) {
          setOwnedGames(gamesCache.ownedGames);
          setCachedAppIds(gamesCache.cachedAppIds);
          setOutdatedAppIds(gamesCache.outdatedAppIds);
          setUnknownAppIds(gamesCache.unknownAppIds);
          setCacheApps(gamesCache.cacheApps);
          setCacheMessage(gamesCache.cacheMessage);
          setIsUsingGamesCache(true);
          return;
        }

        setIsUsingGamesCache(false);
        // The size estimate counts the same cached list. During a run this waits for its end, because
        // a run raises one event per game and each size read holds the prefill connection.
        if (!runActiveRef.current) setEstimateRefreshes((count) => count + 1);

        // Fetch owned games via direct API call
        const gamesResponse = await fetch(
          `${API_BASE}/${serviceBasePath}/sessions/${signalR.session.id}/games`,
          { credentials: 'include', signal }
        );
        await assertOk(gamesResponse);
        const games: OwnedGame[] = await gamesResponse.json();
        const normalizedGames = (games || []).map((game: OwnedGame) => ({
          ...game,
          appId: String(game.appId)
        }));
        fetchedGames = normalizedGames;
        if (!isCurrent()) return;
        if (serviceId !== 'battlenet' && serviceId !== 'riot') {
          // Battle.net/Riot have a fixed public catalog - "owned games" framing is inaccurate
          addLog('info', t('prefill.log.foundGames', { count: normalizedGames.length }));
        }

        // Get cached apps via ApiService and verify against daemon manifests/build versions
        const cachedApps = await ApiService.getPrefillCachedApps(serviceId, signal);
        const gameIdByKey = new Map(
          normalizedGames.map((game) => [game.appId.toLowerCase(), game.appId])
        );
        const eligible = cachedApps
          .map((a) => String(a.appId))
          .map((id) => gameIdByKey.get(id.toLowerCase()))
          .filter((id): id is string => id !== undefined);
        let cachedIds: string[] = eligible;
        let outdatedIds: string[] = [];
        let unknownIds = eligible;
        let nextCacheApps: AppCacheStatus[] = [];
        let nextCacheMessage = cacheMessageRef.current;
        // Tracks whether the cached-status verification produced an authoritative answer. A
        // transient failure here must not be persisted as "nothing is cached" for the whole
        // cache window (that showed wrong cached badges until expiry) - mark the snapshot
        // non-authoritative instead so the next load re-verifies.
        let cacheStatusResolved = true;

        if (eligible.length > 0) {
          try {
            const cacheStatus = await ApiService.getPrefillCacheStatus(
              signalR.session.id,
              eligible,
              serviceBasePath,
              selectedOS,
              signal
            );
            const eligibleKeys = new Set(eligible.map((id) => id.toLowerCase()));
            if (cacheStatus.apps) {
              nextCacheApps = completeCacheApps(eligible, cacheStatus.apps, normalizedGames);
              const groups = groupCacheApps(nextCacheApps);
              outdatedIds = groups.outdated;
              unknownIds = groups.unknown;
            } else {
              outdatedIds = cacheStatus.outdatedAppIds.filter((id) =>
                eligibleKeys.has(id.toLowerCase())
              );
              unknownIds = cacheStatus.unknownAppIds.filter((id) =>
                eligibleKeys.has(id.toLowerCase())
              );
            }
            nextCacheMessage = cacheStatus.message === undefined ? null : cacheStatus.message;
            cacheStatusResolved = unknownIds.length === 0;
          } catch (error: unknown) {
            if (!isCurrent()) return;
            setGameLoadError({
              title: t('prefill.gameSelection.cacheCheckFailed'),
              message: getErrorMessage(error)
            });
            cachedIds = eligible;
            outdatedIds = [];
            unknownIds = eligible;
            nextCacheApps = markCacheAppsUnknown(
              eligible,
              cacheAppsRef.current,
              normalizedGames,
              'StatusUnavailable'
            );
            cacheStatusResolved = false;
          }
        } else {
          nextCacheMessage = null;
        }

        // Same reason the snapshot is withheld: a failed check is not proof nothing is cached, so
        // the badges already on screen stay put rather than blanking mid-run.
        if (!isCurrent()) return;
        setCachedAppIds((previous) => resolveCachedAppIds(previous, cachedIds, unknownIds));
        setOutdatedAppIds(outdatedIds);
        setUnknownAppIds(unknownIds);
        setCacheApps(nextCacheApps);
        setCacheMessage(nextCacheMessage);
        // The list and its cached status land in one render, so no game is drawn without its status.
        setOwnedGames(normalizedGames);
        if (cacheStatusResolved) setGameLoadError(null);
        // A settled empty library is a valid snapshot. Unknown cache rows keep the snapshot
        // refreshable so the next open checks them again instead of waiting for cache expiry.
        gamesCacheRef.current = {
          sessionId: signalR.session.id,
          platforms: platformsKey,
          fetchedAt: Date.now(),
          ownedGames: normalizedGames,
          cachedAppIds: cachedIds,
          outdatedAppIds: outdatedIds,
          unknownAppIds: unknownIds,
          cacheApps: nextCacheApps,
          cacheMessage: nextCacheMessage,
          hasData: cacheStatusResolved
        };
        const currentCount = currentCachedAppIds(cachedIds, outdatedIds, unknownIds).length;
        if (currentCount > 0) {
          addLog('info', t('prefill.log.gamesCached', { count: currentCount }));
        }
      } catch (error: unknown) {
        if (!isCurrent()) return;
        if (fetchedGames) setOwnedGames(fetchedGames);
        gamesCacheRef.current = null;
        const affectedAppIds = cachedAppIdsRef.current;
        setOutdatedAppIds([]);
        setUnknownAppIds(affectedAppIds);
        setCacheApps(
          markCacheAppsUnknown(
            affectedAppIds,
            cacheAppsRef.current,
            fetchedGames ?? ownedGames,
            'StatusUnavailable'
          )
        );
        // Once the library is here, only the list of its cached games can have failed.
        const title = fetchedGames
          ? t('prefill.gameSelection.cacheCheckFailed')
          : t('prefill.log.failedLoadLibrary');
        setGameLoadError({ title, message: getErrorMessage(error) });
        if (asked) addLog('error', title);
      } finally {
        if (isCurrent()) setIsLoadingGames(false);
      }
    },
    [
      signalR.session,
      addLog,
      t,
      serviceBasePath,
      gamesCacheWindowMs,
      serviceId,
      ownedGames,
      selectedOS,
      platformsKey
    ]
  );
  const loadGamesRef = useRef(loadGames);
  loadGamesRef.current = loadGames;

  // Every source of a library reload goes through here: the PrefillCacheChanged broadcast, the
  // reconnect catch-up, and the clear/remove handlers that re-read on their own so the badges are
  // right with the socket down. One click reaches two of them, and a first-ever run emits one
  // event per newly cached game, so without this each reload's three sequential requests (the
  // daemon round trip among them) would stack. A caller arriving mid-pass is held rather than
  // dropped - the running pass may have started before that caller's delete committed, since a
  // game finishing anywhere raises the same event - and awaits the pass that will include it.
  const reloadGamesOnce = useCallback((asked = true): Promise<void> => {
    if (reloadGamesRef.current) {
      reloadGamesAgainRef.current = true;
      if (asked) reloadAskedRef.current = true;
      return reloadGamesRef.current;
    }
    reloadAskedRef.current = asked;
    const epoch = gamesEpochRef.current;
    const key = gamesKeyRef.current;
    const pass = (async () => {
      try {
        do {
          reloadGamesAgainRef.current = false;
          await loadGamesRef.current(true);
        } while (
          reloadGamesAgainRef.current &&
          gamesEpochRef.current === epoch &&
          gamesKeyRef.current === key
        );
      } finally {
        if (gamesEpochRef.current === epoch && gamesKeyRef.current === key)
          reloadGamesRef.current = null;
      }
    })();
    reloadGamesRef.current = pass;
    return pass;
  }, []);

  // Battle.net and Riot prefill are fully anonymous - no account login ever. Treat the client
  // as always "logged in"/ready so the auth login card stays hidden, the "Login Required"
  // notice never shows, and prefill commands are enabled the moment a session is active.
  const isAnonymousService = serviceId === 'battlenet' || serviceId === 'riot';
  const isReadyForCommands = isAnonymousService || signalR.isLoggedIn;
  const isReadyForCommandsRef = useRef(isReadyForCommands);
  isReadyForCommandsRef.current = isReadyForCommands;
  const isSessionActive =
    !!signalR.session && signalR.session.status === 'Active' && signalR.timeRemaining > 0;
  const isSessionActiveRef = useRef(isSessionActive);
  isSessionActiveRef.current = isSessionActive;

  // A reload nobody clicked for. The daemon refuses the library while the account is not signed in,
  // and a session that is over has none, so the page asks for nothing then. The server drops an
  // ending session before it tells this page, so a failure of such a reload writes no line either.
  const refreshGames = useCallback(
    (): Promise<void> =>
      isReadyForCommandsRef.current && isSessionActiveRef.current
        ? reloadGamesOnce(false)
        : Promise.resolve(),
    [reloadGamesOnce]
  );

  useEffect(() => {
    const key = `${serviceId}:${signalR.session?.id ?? ''}`;
    const previous = gameAuthRef.current;
    gameAuthRef.current = { key, authenticated: signalR.isLoggedIn };
    if (previous?.key !== key || previous.authenticated === signalR.isLoggedIn) return;
    gamesCacheRef.current = null;
    if (!signalR.isLoggedIn) {
      gamesRequestRef.current?.abort();
      gamesEpochRef.current += 1;
      reloadGamesRef.current = null;
      reloadGamesAgainRef.current = false;
      setIsLoadingGames(false);
      if (ownedGames.length === 0) {
        setShowGameSelection(false);
      }
      setOutdatedAppIds([]);
      setUnknownAppIds(cachedAppIdsRef.current);
      setCacheApps(
        markCacheAppsUnknown(
          cachedAppIdsRef.current,
          cacheAppsRef.current,
          ownedGames,
          'AuthenticationRequired'
        )
      );
    } else if (showGameSelection) {
      void reloadGamesOnce();
    }
  }, [
    serviceId,
    signalR.session?.id,
    signalR.isLoggedIn,
    showGameSelection,
    ownedGames,
    reloadGamesOnce
  ]);

  useEffect(() => {
    if (showGameSelection) return;
    gamesRequestRef.current?.abort();
    gamesEpochRef.current += 1;
    reloadGamesRef.current = null;
    reloadGamesAgainRef.current = false;
    setIsLoadingGames(false);
    // The Games row still shows the library, so a reload that the close cut off starts again.
    if (gamesCacheRef.current?.platforms === null) void refreshGames();
  }, [showGameSelection, refreshGames]);

  // The Games row counts the same marks with the picker closed, so a change of platforms or of the
  // stored languages reads the library again. `ownedGames` also catches a read that was on its way during the change.
  useEffect(() => {
    const platforms = gamesCacheRef.current?.platforms ?? null;
    if (platforms !== null && platforms !== platformsKey) void refreshGames();
  }, [platformsKey, ownedGames, refreshGames]);

  // The cached-depot table is shared by every container and every browser, so a game finishing
  // anywhere - or a cached entry removed anywhere - must reach this library without a Rescan.
  // Game runs broadcast this only when rows actually changed, so an all-already-cached run
  // cannot turn into one event per game; a database reset of either cache table that finishes
  // sends it once. A reset that fails can do so after its delete was committed, without sending
  // it, so a failed reset of either table reloads the library too.
  useEffect(() => {
    const handlePrefillCacheChanged = () => {
      void refreshGames();
    };
    const handleDatabaseResetProgress = (event: DatabaseResetProgressEvent) => {
      if (!failedResetIncludes(event, SHOWN_TABLES)) return;
      void refreshGames();
    };
    onSignalR('PrefillCacheChanged', handlePrefillCacheChanged);
    onSignalR('DatabaseResetProgress', handleDatabaseResetProgress);
    return () => {
      offSignalR('PrefillCacheChanged', handlePrefillCacheChanged);
      offSignalR('DatabaseResetProgress', handleDatabaseResetProgress);
    };
  }, [onSignalR, offSignalR, refreshGames]);

  // A broadcast that lands while the socket is down is lost, leaving the cached badges stale until
  // the next Rescan. Re-read once the main hub is live again. A prefill page first opened during an
  // outage also retries its failed prefill connection here. A prefill start still on the wire when
  // the connection returns may fail after this runs, so the effect below retries once when that
  // start settles failed.
  const retryAfterStartRef = useRef(false);
  const { retryConnection, sessionRef, endSession } = signalR;
  useReconnectRefetch(isMainHubConnected, () => {
    void refreshGames();
    // A start already running folds the retry in: the connection box stays up while it runs.
    if (signalR.isConnecting || signalR.isInitializing) retryAfterStartRef.current = true;
    else if (signalR.hubConnectFailed) void retryConnection();
  });

  useEffect(() => {
    if (signalR.isConnecting || signalR.isInitializing || !retryAfterStartRef.current) return;
    retryAfterStartRef.current = false;
    if (signalR.hubConnectFailed) void retryConnection();
  }, [signalR.isConnecting, signalR.isInitializing, signalR.hubConnectFailed, retryConnection]);

  const handleClearAllFromCache = useCallback(async () => {
    const key = gamesKeyRef.current;
    setIsClearingAllCache(true);
    try {
      await ApiService.clearAllPrefillCache(serviceId);
      if (gamesKeyRef.current !== key) return;
      setClearCacheError(null);
      gamesRequestRef.current?.abort();
      gamesCacheRef.current = null;
      setCachedAppIds([]);
      setOutdatedAppIds([]);
      setUnknownAppIds([]);
      setCacheApps([]);
      setCacheMessage(null);
      addLog('info', t('prefill.log.clearedAllFromCache'));
      // Re-read rather than waiting for the broadcast so the badges are right even with the socket
      // down. The forced reload also rewrites gamesCacheRef; blanking only the React state leaves
      // the ref holding the pre-clear snapshot, and the next unforced loadGames restores each badge.
      // If a Rescan was running when clear aborted it, continue that pass so it still settles. A
      // session that is over has no library to read, so a queued read is dropped too, and the aborted
      // pass leaves the loading state on.
      if (!isSessionActiveRef.current) {
        reloadGamesAgainRef.current = false;
        setIsLoadingGames(false);
      }
      await (reloadGamesRef.current && isSessionActiveRef.current
        ? reloadGamesOnce()
        : refreshGames());
    } catch (err) {
      // The open picker asked for this, so it shows the reason; a popup answers from anywhere else.
      const inPicker = gamesKeyRef.current === key && showGameSelectionRef.current;
      const title = t('prefill.errors.clearAllFromCacheFailed');
      if (inPicker) setClearCacheError(failedWith(changeFailure(title, err)));
      if (isUnansweredError(err)) {
        notifyError(t('prefill.confirm.clearDbTitle'), t('common.errors.changeNoAnswer'), {
          silent: inPicker
        });
      } else {
        notifyError(title, err, {
          logLabel: 'Failed to clear the prefill cache',
          silent: inPicker
        });
      }
    } finally {
      if (gamesKeyRef.current === key) {
        setIsClearingAllCache(false);
      }
    }
  }, [refreshGames, reloadGamesOnce, notifyError, t, addLog, serviceId]);

  const hubCommandTurnRef = useRef<Promise<void>>(Promise.resolve());

  const executeCommand = useCallback(
    async (commandType: CommandType) => {
      if (!signalR.session || !signalR.hubConnection.current) return;
      if (
        commandType.startsWith('clear-') &&
        (signalR.isPrefillActive || signalR.runs.some(isPrefillRunActive))
      )
        return;
      if (signalR.session.status !== 'Active' || signalR.timeRemaining <= 0) {
        addLog(
          'warning',
          t(
            signalR.session.status === 'Failed'
              ? 'prefill.errors.sessionErrored'
              : signalR.session.status === 'Canceled'
                ? 'prefill.log.sessionEndedOnServer'
                : 'prefill.errors.sessionExpired'
          )
        );
        return;
      }

      // Admission uses the advertised run limit; one Start is offered while features are not known yet.
      const isPrefillCommand = commandType.startsWith('prefill');
      if (isPrefillCommand && !signalR.canStart) {
        addLog('warning', t('errors.prefill.runLimit'));
        return;
      }

      setIsExecuting(true);

      try {
        if (isPrefillCommand && serviceId === 'riot') {
          // A run downloads the languages the server holds, so a Start waits for the newest save of
          // them and does not go out when that one failed. The save has shown its own error.
          let answer: SaveAnswer = 'saved';
          for (
            let save = unfinishedSave(LANGUAGES_SAVE);
            save !== undefined;
            save = unfinishedSave(LANGUAGES_SAVE)
          ) {
            answer = await save;
          }
          if (answer !== 'saved') return;
        }
        switch (commandType) {
          case 'prefill': {
            if (selectedAppIds.length === 0) {
              addLog('warning', t('prefill.log.noGamesSelected'));
              break;
            }
            addLog(
              'download',
              t('prefill.log.startingPrefillSelected', { count: selectedAppIds.length })
            );
            await callPrefillApi(signalR.session.id, {});
            break;
          }
          case 'prefill-all': {
            addLog('download', t('prefill.log.startingPrefillAll'));
            await callPrefillApi(signalR.session.id, { all: true });
            break;
          }
          case 'prefill-recent': {
            addLog('download', t('prefill.log.startingPrefillRecent'));
            await callPrefillApi(signalR.session.id, { recent: true });
            break;
          }
          case 'prefill-recent-purchased': {
            addLog('download', t('prefill.log.startingPrefillRecentPurchased'));
            await callPrefillApi(signalR.session.id, { recentlyPurchased: true });
            break;
          }
          case 'prefill-top': {
            addLog('download', t('prefill.log.startingPrefillTop'));
            await callPrefillApi(signalR.session.id, { top: 50 });
            break;
          }
          case 'prefill-force': {
            addLog('download', t('prefill.log.startingPrefillForce'));
            await callPrefillApi(signalR.session.id, { force: true });
            break;
          }
          case 'select-apps': {
            if (serviceId !== 'battlenet' && serviceId !== 'riot') {
              // Battle.net/Riot have a fixed public catalog - no "library" to load
              addLog('progress', t('prefill.log.loadingGameLibrary'));
            }
            setClearCacheError(null);
            setShowGameSelection(true);
            await loadGames();
            break;
          }
          case 'clear-temp': {
            // This hub call does not pass ApiService, which refuses every other change.
            if (ApiService.mockMode) break;
            addLog('info', t('prefill.log.clearingTempCache'));
            try {
              const sessionId = signalR.session.id;
              const result = await takeTurn(hubCommandTurnRef, async () => {
                const connection = signalR.hubConnection.current;
                if (!connection) throw new Error('Hub connection is unavailable');
                return connection.invoke<ClearCacheResult>('ClearCacheAsync', sessionId);
              });
              if (result.success) {
                addLog('success', t('prefill.log.tempCacheCleared'));
              } else {
                addLog('error', t(result.stageKey));
              }
            } catch (err) {
              console.error('Failed to clear the temporary cache:', err);
              addLog('error', t('prefill.log.failedClearTempCache'));
            }
            break;
          }
          case 'clear-cache-data': {
            await handleClearAllFromCache();
            break;
          }
        }
      } catch (err) {
        addLog('error', getChangeErrorMessage(err));
        if (isPrefillCommand && supportsConcurrentPrefill(signalR.session)) {
          await signalR.refreshRuns();
        }
      } finally {
        setIsExecuting(false);
      }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [
      signalR.session,
      signalR.hubConnection,
      signalR.timeRemaining,
      signalR.isPrefillActive,
      signalR.canStart,
      callPrefillApi,
      selectedAppIds,
      addLog,
      loadGames,
      handleClearAllFromCache,
      t
    ]
  );

  // Keyed by session id, so an end still on its way never swallows the End session of the next session.
  const endingSessionsRef = useRef(new Set<string>());
  const handleEndSession = useCallback(async () => {
    const sessionId = signalR.session?.id;
    if (!sessionId || endingSessionsRef.current.has(sessionId)) return;

    endingSessionsRef.current.add(sessionId);
    addLog('info', t('prefill.log.endingSession'));
    try {
      await ApiService.endPrefillSession(sessionId, serviceBasePath);
    } catch (err) {
      // A 404 means the session has ended. The push that says so can be lost, so the page lets go of the
      // session here too, unless it holds another one or none by now.
      if (err instanceof ApiError && err.status === 404) {
        if (sessionRef.current?.id === sessionId) endSession();
        return;
      }
      // One notice: the popup for an admin, the log line for a guest, who has no notification bar. A container
      // Docker did not remove comes back as the key of that failure; the session stays listed for a retry.
      if (isUnansweredError(err)) {
        if (isAdmin) notifyError(t('prefill.endSession'), t('common.errors.changeNoAnswer'));
        else addLog('error', getChangeErrorMessage(err));
      } else if (err instanceof ApiError && err.body?.stageKey) {
        if (isAdmin) notifyError(getChangeErrorMessage(err));
        else addLog('error', getChangeErrorMessage(err));
      } else if (isAdmin) notifyError(t('prefill.errors.endSessionFailed'), err);
      else addLog('error', t('prefill.errors.endSessionFailed'));
    } finally {
      endingSessionsRef.current.delete(sessionId);
    }
  }, [
    signalR.session?.id,
    sessionRef,
    endSession,
    serviceBasePath,
    addLog,
    t,
    notifyError,
    isAdmin
  ]);

  const handleCancelLogin = useCallback(async () => {
    if (loginKey === null || !hasActivePersistentLogin(loginKey)) return;
    const cancelActive =
      serviceId === 'epic'
        ? epicAuth.cancelLogin
        : serviceId === 'xbox'
          ? xboxAuth.cancelLogin
          : steamAuth.actions.cancel;
    const ended = await cancelActive();
    const { authenticated, error } = getPersistentLoginState(loginKey);
    if (authenticated) return;
    if (ended) addLog('info', t('prefill.log.loginCanceled'));
    else if (error !== null) {
      if (isAdmin) {
        if (error.unanswered) notifyError(t('common.notifications.cancelPrefillLogin'), error.text);
        else notifyError(error.text);
      } else addLog('error', error.text);
    }
  }, [
    loginKey,
    serviceId,
    epicAuth.cancelLogin,
    xboxAuth.cancelLogin,
    steamAuth.actions.cancel,
    addLog,
    t,
    notifyError,
    isAdmin
  ]);

  const handleOpenAuthModal = useCallback(() => {
    resumeModal();
    setShowAuthModal(true);
  }, [resumeModal]);

  // Set while the daemon may hold other picks than this page: a save is on its way, or the last one
  // failed or got no answer. The size estimate reads the daemon's list, not this page's.
  const unansweredSelectionRef = useRef<string | null>(null);
  const selectionTurnRef = useRef<Promise<void>>(Promise.resolve());
  const sendSelection = useCallback(
    async (sessionId: string, appIds: string[]): Promise<void> => {
      unansweredSelectionRef.current = sessionId;
      const response = await fetch(
        `${API_BASE}/${serviceBasePath}/sessions/${sessionId}/selected-apps`,
        ApiService.getJsonFetchOptions({ appIds }, { method: 'POST' })
      );
      await assertOk(response);
      unansweredSelectionRef.current = null;
    },
    [serviceBasePath]
  );

  const handleSaveGameSelection = useCallback(
    async (appIds: string[]) => {
      if (!signalR.session) return;
      const sessionId = signalR.session.id;
      const key = gamesKeyRef.current;
      const saveId = ++saveSelectionRequestRef.current;
      const normalizedAppIds = appIds.map((id) => String(id));

      try {
        await takeTurn(selectionTurnRef, () => sendSelection(sessionId, normalizedAppIds));
        if (gamesKeyRef.current !== key || saveSelectionRequestRef.current !== saveId) return;
        setSelectedAppIds(normalizedAppIds);
        addLog('success', t('prefill.log.selectedGames', { count: normalizedAppIds.length }));
      } catch (err) {
        if (gamesKeyRef.current !== key || saveSelectionRequestRef.current !== saveId) return;
        addLog(
          'error',
          isUnansweredError(err)
            ? t('common.errors.changeNoAnswer')
            : t('prefill.log.failedSaveSelection')
        );
        throw err;
      }
    },
    [signalR.session, addLog, sendSelection, t]
  );

  // Confirmation dialog logic
  // Resolves the estimate and reports whether the daemon has actually RESOLVED the current
  // selection yet. The daemon returns per-app rows (`apps`) once it has looked the selection up;
  // until then it answers with an empty list and a 0 total - which is "not computed yet", not a
  // real answer. Callers use `ready` to refetch precisely while it is still resolving instead of
  // blindly retrying on any 0 (a genuine 0, e.g. a fully cached or unavailable selection, comes
  // back WITH resolved rows and is accepted immediately). Returns null when it could not run at
  // all (no session / selection, hub not Connected, or the invoke threw).
  // Depend on the session id, not the session object: the object is replaced on every
  // timeRemaining tick, which would otherwise re-create this callback constantly and restart
  // the warm-estimate effect's retry chain.
  const estimateSessionId = signalR.session?.id ?? null;
  const fetchEstimatedSize = useCallback(async (): Promise<{
    bytes: number;
    ready: boolean;
  } | null> => {
    if (!estimateSessionId || !signalR.hubConnection.current || selectedAppIds.length === 0) {
      return null;
    }

    // Claim this request. `commit` only writes state while this is still the newest request,
    // so a slow invoke that resolves after the selection changed (or after a newer retry fired)
    // cannot overwrite the fresher estimate.
    const requestId = ++estimateRequestIdRef.current;
    const commit = (next: Parameters<typeof setEstimatedSize>[0]) => {
      if (estimateRequestIdRef.current === requestId) {
        setEstimatedSize(next);
      }
    };

    // On mobile the hub can still be (re)connecting when this first runs; invoking then
    // throws ("connection is not in the 'Connected' State") and would surface a spurious
    // "Unable to estimate size" error. Stay in the loading state and return null so the
    // caller refetches once the socket is up, instead of showing the scary error.
    if (signalR.hubConnection.current.state !== 'Connected') {
      return null;
    }

    try {
      await takeTurn(selectionTurnRef, async () => {
        if (unansweredSelectionRef.current === estimateSessionId)
          await sendSelection(estimateSessionId, selectedAppIds);
      });
      const status = await takeTurn(hubCommandTurnRef, async () => {
        const connection = signalR.hubConnection.current;
        if (!connection || connection.state !== 'Connected') return null;
        return (await connection.invoke(
          'GetSelectedAppsStatusAsync',
          estimateSessionId,
          selectedOS
        )) as {
          totalDownloadSize: number;
          message?: string;
          apps?: EstimatedSizeApp[];
        };
      });
      if (!status) return null;

      const bytes = status.totalDownloadSize || 0;
      // Resolved once the daemon has returned rows for the selection. An empty list back means
      // it has not looked the selection up yet (the transient that showed "0 B" until revisit).
      const ready = (status.apps?.length ?? 0) > 0;

      if (ready) {
        // The estimate refetches on reconnect and while the daemon is still resolving, so
        // key the log entry on what was estimated to avoid repeating the same line.
        const apps = status.apps?.map((a) => ({
          appId: a.appId,
          name: a.name,
          downloadSize: a.downloadSize,
          isUpToDate: a.isUpToDate,
          isUnsupportedOs: a.isUnsupportedOs,
          unavailableReasonCode: a.unavailableReasonCode
        }));
        const signature = `${selectedAppIds.join(',')}|${selectedOS.join(',')}|${bytes}`;
        if (estimateLoggedRef.current !== signature) {
          estimateLoggedRef.current = signature;
          addLog(
            'info',
            apps?.every((app) => app.isUpToDate)
              ? t('prefill.log.estimateAllCached')
              : isSizeUnread(bytes, apps)
                ? t('prefill.confirm.sizeFailed')
                : t('prefill.log.estimatedSizeReady', {
                    size:
                      partialEstimateText({ bytes, loading: false, apps }, t) ?? formatBytes(bytes)
                  })
          );
        }
        commit({ bytes, loading: false, apps, message: status.message });
      } else {
        // Keep the spinner rather than flashing a transient "0 B" while the daemon resolves.
        commit({ bytes: 0, loading: true });
      }

      return { bytes, ready };
    } catch (err) {
      // Background size estimate - already has its own inline error slot (estimatedSize.error) that
      // the UI reads directly, so no notification is needed; log the detail for diagnosis.
      console.error('[PrefillPanel] Failed to estimate size:', getErrorMessage(err));
      commit({
        bytes: 0,
        loading: false,
        error: t('prefill.errors.unableEstimateSize')
      });
      return null;
    }
  }, [
    estimateSessionId,
    signalR.hubConnection,
    selectedAppIds,
    selectedOS,
    sendSelection,
    addLog,
    t
  ]);

  const getConfirmationMessage = useCallback(
    (command: CommandType): { title: string; message: string } => {
      switch (command) {
        case 'prefill':
          return {
            title: t('prefill.confirm.downloadTitle'),
            message: t('prefill.confirm.downloadMessage', { count: selectedAppIds.length })
          };
        case 'prefill-all':
          return {
            title: t('prefill.confirm.downloadAllTitle'),
            message: t('prefill.confirm.downloadAllMessage', { service: serviceName })
          };
        case 'prefill-force':
          return {
            title: t('prefill.confirm.forceTitle'),
            message: t('prefill.confirm.forceMessage')
          };
        case 'prefill-recent':
          return {
            title: t('prefill.confirm.recentTitle'),
            message: t('prefill.confirm.recentMessage', { context: serviceId })
          };
        case 'prefill-recent-purchased':
          return {
            title: t('prefill.confirm.recentPurchasedTitle'),
            message: t('prefill.confirm.recentPurchasedMessage')
          };
        case 'prefill-top':
          return {
            title: t('prefill.confirm.topTitle'),
            message: t('prefill.confirm.topMessage')
          };
        case 'clear-cache-data':
          return {
            title: t('prefill.confirm.clearDbTitle'),
            message: t('prefill.confirm.clearDbMessage')
          };
        default:
          return { title: t('common.confirm'), message: t('prefill.confirm.defaultMessage') };
      }
    },
    [selectedAppIds, t, serviceName, serviceId]
  );

  const handleCommandClick = useCallback(
    (command: CommandType) => {
      const requiresConfirmation = [
        'prefill',
        'prefill-all',
        'prefill-recent',
        'prefill-recent-purchased',
        'prefill-top',
        'prefill-force',
        'clear-cache-data'
      ].includes(command);

      if (requiresConfirmation) {
        setPendingConfirmCommand(command);
        // No refetch here: the warm effect already keeps `estimatedSize` current for the
        // selection (retrying while it resolves), and the confirm modal reads that live state.
        // An uncoordinated one-shot fetch on open could stick in loading or clobber a good value.
      } else {
        executeCommand(command);
      }
    },
    [executeCommand]
  );

  const handleConfirmCommand = useCallback(() => {
    if (!pendingConfirmCommand) return;

    // Continue start-guard: short-circuit if the run limit is reached (the run list is the server's
    // truth) so Continue can't spawn a duplicate run.
    if (pendingConfirmCommand.startsWith('prefill') && !signalR.canStart) {
      addLog('warning', t('errors.prefill.runLimit'));
      setPendingConfirmCommand(null);
      // Keep the resolved estimate for the still-selected games; clearing it to 0 B would stick
      // (the modal no longer refetches on open, and no warm-effect dependency changes here).
      return;
    }

    executeCommand(pendingConfirmCommand);
    setPendingConfirmCommand(null);
    // Do NOT clear the estimate here: the selection is unchanged, so the warm effect's value is
    // still correct. Clearing it to 0 B would stick (the modal no longer refetches on open).
  }, [pendingConfirmCommand, executeCommand, signalR, addLog, t]);

  const handleCancelConfirm = useCallback(() => {
    setPendingConfirmCommand(null);
    // Keep the resolved estimate for the still-selected games (see handleConfirmCommand).
  }, []);

  const isLoadingSession = signalR.isInitializing || signalR.isCreating;
  const isSessionExpired = !!signalR.session && !isSessionActive;
  const isSessionErrored = signalR.session?.status === 'Failed';
  const isSessionCanceled = signalR.session?.status === 'Canceled';

  const handleStartNewSession = useCallback(() => {
    const oldKey = getPrefillLoginKey(serviceId, signalR.session?.id ?? null);
    if (oldKey !== null) resetPersistentLoginState(oldKey);
    setShowAuthModal(false);
    setShowGameSelection(false);
    setOwnedGames([]);
    setCachedAppIds([]);
    setOutdatedAppIds([]);
    setUnknownAppIds([]);
    setCacheApps([]);
    setCacheMessage(null);
    setSelectedAppIds([]);
    setIsUsingGamesCache(false);
    gamesCacheRef.current = null;
    signalR.setSession(null);
    signalR.setIsLoggedIn(false);
    signalR.setTimeRemaining(0);
    signalR.createSession(clearLogs);
  }, [serviceId, signalR, clearLogs]);

  // Re-arm the estimate log for a new selection. Keyed on the selection alone, so the estimate
  // logs again after deselecting and re-picking the same games, while the reconnect and
  // readiness re-runs of the effect below still share one log line per estimate.
  useEffect(() => {
    estimateLoggedRef.current = null;
  }, [selectedAppIds, selectedOS, languagesKey]);

  // A finished run leaves its games cached, so the size from before it no longer holds.
  useEffect(() => {
    if (runActiveRef.current && !signalR.isPrefillActive)
      setEstimateRefreshes((count) => count + 1);
    runActiveRef.current = signalR.isPrefillActive;
  }, [signalR.isPrefillActive]);

  // Warm the size estimate as the selection changes so the split card can show it without
  // waiting for the confirm modal (which reads this live state). Debounced. On mobile the hub
  // can still be (re)connecting or the server-side depot sizes still warming when this first
  // runs, which returns "not ready" and used to stick until the page was revisited; the
  // readiness-keyed refetch below self-heals it, and re-running on reconnect recovers after a
  // long outage where the bounded retries had already given up.
  useEffect(() => {
    if (!settingsRead || !isReadyForCommands || !isSessionActive || selectedAppIds.length === 0)
      return;

    // Invalidate any estimate still in flight for a previous selection right now (not 400ms
    // later when the debounced fetch claims its own id) so a slow prior response cannot commit
    // over - or let the modal confirm - a stale size. Show the spinner immediately, except when only
    // the cached list changed: that happens for each game another container finishes, so the shown
    // size stays until the new one lands.
    estimateRequestIdRef.current += 1;
    const last = estimateInputsRef.current;
    estimateInputsRef.current = { selectedAppIds, selectedOS, languagesKey, estimateRefreshes };
    const onlyRefreshed =
      last !== null &&
      last.estimateRefreshes !== estimateRefreshes &&
      last.selectedAppIds === selectedAppIds &&
      last.selectedOS === selectedOS &&
      last.languagesKey === languagesKey;
    if (!onlyRefreshed) setEstimatedSize({ bytes: 0, loading: true });

    let canceled = false;
    let attempt = 0;
    let handle: ReturnType<typeof setTimeout>;
    const maxAttempts = 5;

    const run = async () => {
      const result = await fetchEstimatedSize();
      if (canceled) return;
      // Refetch ONLY while the estimate is genuinely not ready - the hub was not Connected yet
      // (result === null) or the daemon has not resolved the selection yet (result.ready ===
      // false). A resolved result, even 0 bytes, is accepted immediately, so this is not a blind
      // retry-on-zero. Linear backoff, bounded, so it can never spin.
      const notReady = result === null || !result.ready;
      if (notReady && attempt < maxAttempts) {
        attempt += 1;
        handle = setTimeout(run, 800 * attempt);
      } else if (notReady) {
        // Never became ready within the window (hub stayed down / daemon never answered):
        // settle on the error instead of spinning forever.
        setEstimatedSize({
          bytes: 0,
          loading: false,
          error: t('prefill.errors.unableEstimateSize')
        });
      }
    };

    handle = setTimeout(run, 400);

    return () => {
      canceled = true;
      clearTimeout(handle);
      // Retire this generation on teardown too, so a late response for a now-gone selection
      // (selection cleared, unmount, or reconnect re-run) can never commit.
      estimateRequestIdRef.current += 1;
    };
  }, [
    settingsRead,
    selectedAppIds,
    selectedOS,
    languagesKey,
    isReadyForCommands,
    isSessionActive,
    fetchEstimatedSize,
    t,
    signalR.isConnected,
    estimateRefreshes
  ]);

  const createSessionFailure = signalR.createSessionError ? (
    signalR.createSessionErrorRetryable ? (
      <ErrorBlock
        title={t('prefill.errors.failedCreateSession')}
        message={signalR.createSessionError}
        retryLabel={t('common.retry')}
        onRetry={() => signalR.createSession(clearLogs)}
        retrying={signalR.isCreating || signalR.isConnecting}
      />
    ) : (
      <Alert color="error" title={t('prefill.errors.failedCreateSession')}>
        {signalR.createSessionError}
      </Alert>
    )
  ) : null;

  // No session, not loading, not pending - show home page
  if (
    !signalR.session &&
    !isLoadingSession &&
    (!pendingService || signalR.startResultLost || signalR.hubConnectFailed)
  ) {
    return (
      <>
        {(signalR.hubConnectFailed || signalR.startResultLost || createSessionFailure) && (
          <div className="flex flex-col gap-4">
            {signalR.hubConnectFailed && (
              <ErrorBlock
                title={t('prefill.errors.failedConnect')}
                message={t('common.errors.requestFailed')}
                retryLabel={t('common.retry')}
                onRetry={retryConnection}
                retrying={signalR.isConnecting || signalR.isInitializing}
              />
            )}
            {signalR.startResultLost && (
              <ErrorBlock
                title={t('prefill.errors.failedCreateSession')}
                message={t('prefill.errors.startResultLost')}
                retryLabel={t('common.retry')}
                onRetry={() => signalR.createSession(clearLogs)}
                retrying={signalR.isCreating || signalR.isConnecting}
              />
            )}
            {createSessionFailure}
          </div>
        )}
        <PrefillHomePage
          onServiceStart={(id) => {
            if (id === serviceId && signalR.startResultLost) {
              void signalR.createSession(clearLogs);
              return;
            }
            onServiceStart(id);
            if (
              id === serviceId &&
              signalR.hubConnectFailed &&
              !signalR.isConnecting &&
              !signalR.isInitializing
            ) {
              void retryConnection();
            }
          }}
          isAdmin={isAdmin}
          steamPrefillEnabled={steamPrefillEnabled}
          epicPrefillEnabled={epicPrefillEnabled}
          battlenetPrefillEnabled={battlenetPrefillEnabled}
          riotPrefillEnabled={riotPrefillEnabled}
          xboxPrefillEnabled={xboxPrefillEnabled}
        />
      </>
    );
  }

  // Loading/Creating/Pending state
  if (!signalR.session) {
    const status = signalR.isCreating ? 'creating' : 'checking';
    return (
      <PrefillLoadingState
        status={status}
        serviceId={serviceId}
        start={signalR.start}
        connectionLost={signalR.start !== null && !signalR.isConnected}
      />
    );
  }

  // Active session - full interface
  const confirmMessage = pendingConfirmCommand
    ? getConfirmationMessage(pendingConfirmCommand)
    : null;
  // The size held in state answers for the languages it was asked for. While a pick settles, in the
  // draw that brings other stored languages, and before the settings are read, it reads as being
  // calculated.
  const isSizeForOtherLanguages =
    languagesSettling ||
    (isSessionActive &&
      estimateInputsRef.current !== null &&
      estimateInputsRef.current.languagesKey !== languagesKey);
  const shownSize: EstimatedSize =
    !settingsRead || isSizeForOtherLanguages ? { bytes: 0, loading: true } : estimatedSize;
  const sizeUnread = isSizeUnread(shownSize.bytes, shownSize.apps);

  // A finished run whose card was dismissed draws nothing (PrefillProgressCard), so it is left
  // out here; a list holding only such runs would otherwise keep an empty wrapper and its gap.
  const shownRuns = [
    ...signalR.runs,
    ...runCompletions.filter(
      (run) =>
        run.sessionId === signalR.session?.id &&
        !signalR.runs.some(
          (current) =>
            current.runId === run.runId && current.daemonInstanceId === run.daemonInstanceId
        )
    )
  ]
    .filter((run) => isPrefillRunActive(run) || !isRunCompletionDismissed(run))
    .sort(
      (a, b) =>
        a.snapshot.startedAt.localeCompare(b.snapshot.startedAt) || a.runId.localeCompare(b.runId)
    );

  const runSettings = (
    <PrefillCommandButtons
      serviceId={serviceId}
      isLoggedIn={isReadyForCommands}
      isExecuting={isExecuting}
      isPrefillActive={signalR.isPrefillActive || signalR.runs.some(isPrefillRunActive)}
      canStart={signalR.canStart}
      activeRunCount={signalR.runs.filter(isPrefillRunActive).length}
      maxConcurrentRuns={
        supportsConcurrentPrefill(signalR.session) ? signalR.session.maxConcurrentRuns : undefined
      }
      isSessionActive={isSessionActive && !mockMode}
      isUserAuthenticated={isAdmin && sessionType !== 'user'}
      selectedAppIds={selectedAppIds}
      selectedOS={selectedOS}
      maxConcurrency={maxConcurrency}
      maxThreadLimit={maxThreadLimit}
      autoMaxConcurrency={autoMaxConcurrency}
      mode={serviceId === 'steam' && isAdmin && sessionType !== 'user' ? mode : null}
      languages={serviceId === 'riot' && isAdmin && sessionType !== 'user' ? languages : null}
      supportedCommands={serviceConfig.prefillCommands}
      supportedOperatingSystems={serviceConfig.supportedOperatingSystems}
      cachedAppIds={currentCachedAppIds(cachedAppIds, outdatedAppIds, unknownAppIds)}
      estimatedSize={shownSize}
      onCommandClick={handleCommandClick}
      onSelectedOSChange={handleOSChange}
      onMaxConcurrencyChange={handleConcurrencyChange}
      onModeChange={handleModeChange}
      onLanguagesChange={handleLanguagesChange}
    />
  );

  return (
    <div className="space-y-4">
      {/* Auth Modal - Battle.net and Riot are anonymous, so no modal */}
      {serviceId === 'battlenet' || serviceId === 'riot' ? null : serviceId === 'epic' ? (
        <EpicAuthModal
          opened={showAuthModal}
          onClose={closeAuthModal}
          state={epicAuth.state}
          actions={epicAuth.actions}
          dismissBehavior="hide"
          onCancelLogin={() => void handleCancelLogin()}
          loginDeadline={authLoginDeadline}
        />
      ) : serviceId === 'xbox' ? (
        <XboxAuthModal
          opened={showAuthModal}
          onClose={closeAuthModal}
          state={xboxAuth.state}
          actions={xboxAuth.actions}
          dismissBehavior="hide"
          onCancelLogin={() => void handleCancelLogin()}
          loginDeadline={authLoginDeadline}
        />
      ) : (
        <SteamAuthModal
          opened={showAuthModal}
          onClose={closeAuthModal}
          state={steamAuth.state}
          actions={steamAuth.actions}
          dismissBehavior="hide"
          disableAutoLogoutClose
          onCancelLogin={() => void handleCancelLogin()}
          loginDeadline={authLoginDeadline}
        />
      )}

      {/* Game Selection Modal */}
      <GameSelectionModal
        opened={showGameSelection}
        onClose={() => setShowGameSelection(false)}
        serviceId={serviceId}
        games={ownedGames}
        selectedAppIds={selectedAppIds}
        onSave={handleSaveGameSelection}
        isLoading={isLoadingGames}
        cachedAppIds={cachedAppIds}
        outdatedAppIds={outdatedAppIds}
        unknownAppIds={unknownAppIds}
        cacheApps={cacheApps}
        cacheMessage={cacheMessage}
        error={gameLoadError?.message ?? null}
        errorTitle={gameLoadError?.title}
        isUsingCache={isUsingGamesCache}
        onRescan={reloadGamesOnce}
        onClearAllCache={isAdmin && sessionType !== 'user' ? handleClearAllFromCache : undefined}
        isClearingAllCache={isClearingAllCache}
        clearCacheError={clearCacheError}
      />

      {/* Large Prefill Confirmation Dialog */}
      <ConfirmationModal
        opened={!!pendingConfirmCommand}
        onClose={handleCancelConfirm}
        onConfirm={handleConfirmCommand}
        title={confirmMessage?.title ?? ''}
        confirmLabel={
          pendingConfirmCommand === 'prefill'
            ? t('prefill.confirm.startDownload')
            : t('prefill.confirm.yesContinue')
        }
        confirmColor="run"
        confirmDisabled={pendingConfirmCommand === 'prefill' && shownSize.loading}
      >
        {confirmMessage && <p className="text-sm text-themed-muted">{confirmMessage.message}</p>}

        {pendingConfirmCommand === 'prefill' && (
          <div className="p-3 rounded-lg bg-[var(--theme-bg-secondary)]">
            {shownSize.loading ? (
              <div className="flex items-center gap-2">
                <LoadingSpinner inline size="sm" className="text-[var(--theme-primary)]" />
                <span className="text-sm text-themed-muted">
                  {t('prefill.confirm.calculatingSize')}
                </span>
              </div>
            ) : shownSize.error ? (
              <span className="text-sm text-themed-muted">{shownSize.error}</span>
            ) : (
              <div className="space-y-2">
                <div className="flex items-center justify-between">
                  <span className="text-sm text-themed-muted">
                    {t('prefill.confirm.totalEstimated')}
                  </span>
                  <span
                    className={
                      sizeUnread
                        ? 'text-sm text-themed-muted'
                        : 'text-sm font-semibold text-[var(--theme-text-accent)]'
                    }
                  >
                    {sizeUnread
                      ? t('prefill.confirm.sizeFailed')
                      : (partialEstimateText(shownSize, t) ?? formatBytes(shownSize.bytes))}
                  </span>
                </div>
                {shownSize.apps && shownSize.apps.length > 0 && (
                  <div className="pt-2">
                    <div className="text-xs text-themed-muted mb-1">
                      {t('prefill.confirm.breakdown', { count: shownSize.apps.length })}:
                    </div>
                    <CustomScrollbar
                      maxHeight="8rem"
                      paddingMode="compact"
                      radius="none"
                      contentClassName="space-y-1"
                    >
                      {shownSize.apps.map((app) => {
                        // A row from an older daemon image carries no code; its unsupported-OS
                        // flag still names that reason.
                        const reasonKey = app.unavailableReasonCode
                          ? ESTIMATE_REASON_KEYS[app.unavailableReasonCode]
                          : app.isUnsupportedOs
                            ? ESTIMATE_REASON_KEYS['unsupported-os']
                            : undefined;
                        const gameName = shownGameName(app.name, app.appId, t);
                        return (
                          <div
                            key={app.appId}
                            className={`flex items-center justify-between text-xs ${
                              app.isUnsupportedOs ? 'opacity-50' : ''
                            }`}
                          >
                            <Tooltip content={gameName} position="top" className="flex min-w-0">
                              <span
                                className={`truncate mr-2 max-w-[200px] ${
                                  app.isUnsupportedOs
                                    ? 'text-themed-muted line-through'
                                    : 'text-themed-secondary'
                                }`}
                              >
                                {gameName}
                              </span>
                            </Tooltip>
                            <span
                              className={`whitespace-nowrap ${
                                app.isUnsupportedOs
                                  ? 'text-[var(--theme-warning)]'
                                  : 'text-themed-muted'
                              }`}
                            >
                              {reasonKey
                                ? t(reasonKey)
                                : app.isUpToDate
                                  ? t('prefill.confirm.alreadyCached')
                                  : formatBytes(app.downloadSize)}
                            </span>
                          </div>
                        );
                      })}
                    </CustomScrollbar>
                  </div>
                )}
              </div>
            )}
          </div>
        )}
      </ConfirmationModal>

      {mockMode && <Alert color="info">{t('management.sections.settings.mockModeActive')}</Alert>}

      {/* Session Expired Notice */}
      {isSessionExpired && (
        <Alert
          color="warning"
          action={
            <Button
              variant="filled"
              color="run"
              disabled={mockMode}
              onClick={handleStartNewSession}
            >
              {t('prefill.sessionExpired.startNew')}
            </Button>
          }
        >
          <p className="font-medium text-sm">
            {t(
              isSessionErrored
                ? 'prefill.sessionErrored.title'
                : isSessionCanceled
                  ? 'prefill.sessionCanceled.title'
                  : 'prefill.sessionExpired.title'
            )}
          </p>
          <p className="text-sm">
            {t(
              isSessionErrored
                ? 'prefill.sessionErrored.message'
                : isSessionCanceled
                  ? 'prefill.sessionCanceled.message'
                  : 'prefill.sessionExpired.message',
              { service: serviceName }
            )}
          </p>
        </Alert>
      )}

      {/* Header: the service, its sign-in state and its network status on one line, then the
          session timer and End Session. */}
      <div className="flex flex-col sm:flex-row items-start sm:items-center justify-between gap-4 p-4 rounded-lg bg-[var(--theme-bg-secondary)] border border-[var(--theme-border-primary)]">
        <div className="flex flex-wrap items-center gap-x-6 gap-y-2 min-w-0">
          <div className="flex items-center gap-4">
            <div
              className={`w-12 h-12 rounded-xl flex items-center justify-center flex-shrink-0 ${serviceConfig.iconBgClass}`}
            >
              <ServiceIcon size={24} className="text-white" />
            </div>
            <h1 className="text-xl font-bold text-themed-primary">
              {serviceId === 'epic'
                ? t('prefill.titleEpic')
                : serviceId === 'battlenet'
                  ? t('prefill.titleBattlenet')
                  : serviceId === 'riot'
                    ? t('prefill.titleRiot')
                    : serviceId === 'xbox'
                      ? t('prefill.titleXbox')
                      : t('prefill.title')}
            </h1>
          </div>
          {/* Login state sits in the header once authenticated; the standalone auth card only
              renders while a login is still required. */}
          {!isAnonymousService && signalR.isLoggedIn && (
            <p className="text-sm text-themed-muted">
              {t('prefill.auth.loggedIn', { service: serviceName })}
            </p>
          )}
          {(signalR.session.networkDiagnostics || signalR.session.status === 'Active') && (
            <NetworkStatusSection diagnostics={signalR.session.networkDiagnostics} />
          )}
        </div>

        {/* Timer and End Session. An expired session shows neither (the expired panel says it),
            and the empty cluster would still take the header's gap on phones. */}
        {!isSessionExpired && (
          <div className="flex flex-wrap items-center gap-3 w-full sm:w-auto">
            {/* Session Timer - non-interactive, but shares Button's md padding and the 44px
                control minimum used by this action cluster. */}
            <div
              className={`prefill-session-timer inline-flex h-11 min-h-11 flex-none items-center justify-center gap-2 px-4 py-2 themed-button-radius border ${
                signalR.timeRemaining < 600
                  ? 'bg-[var(--theme-warning-subtle)] border-[var(--theme-warning-strong)]'
                  : 'bg-[var(--theme-bg-tertiary)] border-[var(--theme-border-secondary)]'
              }`}
            >
              <Timer
                className={`h-4 w-4 ${
                  signalR.timeRemaining < 600
                    ? 'text-[var(--theme-warning)]'
                    : 'text-[var(--theme-text-muted)]'
                }`}
              />
              <span
                className={`font-mono font-semibold tabular-nums ${
                  signalR.timeRemaining < 600
                    ? 'text-[var(--theme-warning-text)]'
                    : 'text-[var(--theme-text-primary)]'
                }`}
              >
                {formatTimeRemaining(signalR.timeRemaining)}
              </span>
            </div>

            <Button
              variant="filled"
              color="stop"
              size="md"
              disabled={mockMode}
              onClick={handleEndSession}
              className="prefill-end-session h-11 min-h-11 flex-none"
            >
              {t('prefill.endSession')}
            </Button>
          </div>
        )}
      </div>

      {signalR.hubConnectFailed && (
        <ErrorBlock
          title={t('prefill.errors.failedConnect')}
          message={t('common.errors.requestFailed')}
          retryLabel={t('common.retry')}
          onRetry={retryConnection}
          retrying={signalR.isConnecting || signalR.isInitializing}
        />
      )}
      {createSessionFailure}

      {/* Main Content - the Prefill card beside the Activity Log; on narrower screens the log
          follows the card. */}
      <div className="grid grid-cols-1 xl:grid-cols-3 gap-4">
        {/* Left Column - Controls */}
        <div className="xl:col-span-2 space-y-4">
          {/* Authentication Card - only while a login is still required. Battle.net and Riot are
              anonymous (no login) and a completed login reports through the header status line.
              An expired session cannot sign in, so the expired panel stands alone. */}
          {!isAnonymousService && !signalR.isLoggedIn && !isSessionExpired && (
            <Card padding="md">
              <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-4">
                <div className="flex items-center gap-3">
                  <div className="w-10 h-10 rounded-lg flex items-center justify-center flex-shrink-0 bg-[var(--theme-warning-subtle)]">
                    <LogIn className="h-5 w-5 text-[var(--theme-warning)]" />
                  </div>
                  <div>
                    <p className="font-medium text-themed-primary">
                      {t('prefill.auth.loginRequired', { service: serviceName })}
                    </p>
                    <p className="text-sm text-themed-muted">
                      {loginRunning && !showAuthModal
                        ? t(
                            'management.schedules.services.scheduledPrefill.config.serviceStatus.loggingIn'
                          )
                        : t('prefill.auth.authenticateToAccess')}
                    </p>
                  </div>
                </div>

                <Button
                  variant="filled"
                  color="primary"
                  size="md"
                  disabled={mockMode}
                  onClick={handleOpenAuthModal}
                  className="flex-shrink-0 w-full sm:w-auto min-h-[44px] sm:min-h-10"
                >
                  {t('prefill.auth.loginToService', { service: serviceName })}
                </Button>
              </div>
            </Card>
          )}

          {/* The Prefill card: the runs on top, then what the next run downloads. */}
          <Card padding="md">
            <div className="flex flex-col gap-6">
              <h2 className="text-base font-semibold text-themed-primary">{t('nav.prefill')}</h2>
              {shownRuns.length > 0 && (
                <div className="space-y-3">
                  {shownRuns.map((run) => (
                    <PrefillProgressCard
                      key={`${run.sessionId}:${run.daemonInstanceId}:${run.runId}`}
                      run={run}
                      serviceId={serviceId}
                      progress={getPrefillRunProgress(run)}
                      onCancel={() => void signalR.cancelPrefill(run.runId)}
                      isCanceling={run.cancelRequested}
                      onEnd={() => void signalR.endReconnectingRun(run.runId)}
                      isEnding={signalR.endingRunIds.includes(run.runId)}
                      // A cancel or End that ran out of time can still land, and its text is over with the run.
                      error={isPrefillRunActive(run) ? signalR.runErrors[run.runId] : undefined}
                      disabled={!isSessionActive || mockMode}
                    />
                  ))}
                </div>
              )}

              {/* A failed settings read replaces the settings, so no run starts with platforms
                  and connections nobody saved. */}
              {defaultsError ? (
                <HeldHeight loading={runSettings}>
                  <ErrorBlock
                    title={t('prefill.errors.failedLoadSettings')}
                    message={defaultsError}
                    retryLabel={t('common.retry')}
                    onRetry={() => loadPrefillDefaults()}
                    retrying={defaultsLoading}
                  />
                </HeldHeight>
              ) : (
                runSettings
              )}
            </div>
          </Card>
        </div>

        {/* Right Column - Activity Log */}
        <div className="xl:col-span-1">
          <Card padding="none" className="overflow-hidden prefill-log-card">
            <div className="px-4 pt-4 pb-3 flex items-center gap-3">
              <div className="w-8 h-8 rounded-lg flex items-center justify-center flex-shrink-0 bg-[var(--theme-accent-subtle)]">
                <ScrollText className="h-4 w-4 text-[var(--theme-accent)]" />
              </div>
              <div>
                <h3 className="text-base font-semibold text-themed-primary">
                  {t('prefill.activityLog.title')}
                </h3>
              </div>
            </div>
            <CardContent className="p-0">
              <ActivityLog entries={logEntries} serviceId={serviceId} nested />
            </CardContent>
          </Card>
        </div>
      </div>
    </div>
  );
}
