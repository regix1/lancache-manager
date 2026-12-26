import React, {
  useState,
  useEffect,
  useCallback,
  useRef,
  useDeferredValue,
  lazy,
  Suspense
} from 'react';
import { useTranslation } from 'react-i18next';
import { useSignalR } from '@contexts/SignalRContext/useSignalR';
import type { DepotMappingCompleteEvent } from '@contexts/SignalRContext/types';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { useSteamAuth } from '@contexts/useSteamAuth';
import { useAuth } from '@contexts/useAuth';
import { useSteamWebApiStatus } from '@contexts/useSteamWebApiStatus';
import { useDockerSocket } from '@contexts/useDockerSocket';
import AppProviders from '@components/AppProviders';
import Header from '@components/layout/Header';
import Navigation from '@components/layout/Navigation';
import Footer from '@components/layout/Footer';
import ConnectionLostBanner from '@components/layout/ConnectionLostBanner';
import LoadingSpinner from '@components/common/LoadingSpinner';
import { LoadingState } from '@components/ui/ManagerCard';
import { Alert } from '@components/ui/Alert';
import { Button } from '@components/ui/Button';
import { ErrorBlock } from '@components/ui/ErrorBlock';
import UniversalNotificationBar from '@components/common/UniversalNotificationBar';
import DepotInitializationModal from '@components/modals/setup/DepotInitializationModal';
import AuthenticationModal from '@components/modals/auth/AuthenticationModal';
import { AccessSetup } from '@components/initialization/AccessSetup';
import { usesOidc } from '@utils/accountMode';
import { FullScanRequiredModal } from '@components/modals/setup/FullScanRequiredModal';
import ApiService from '@services/api.service';
import { useConfig } from '@contexts/useConfig';
import { isAdminAccountRequired } from '@utils/adminAccountSetup';
import { getErrorMessage, isAbortError, isTimeoutError } from '@utils/error';
import { failedWith, type FailureAttempt } from '@utils/failureAttempt';
import { ApiError } from '@services/apiError';
import themeService from '@services/theme.service';
import preferencesService from '@services/preferences.service';
import type { ServiceScheduleInfo } from '@components/features/management/schedules/types';
import { useErrorHandler } from '@hooks/useErrorHandler';
import { MODAL_EXIT_MS, useExitPresence } from '@hooks/useExitPresence';
import { useAppVersionReload } from '@hooks/useAppVersionReload';

const Dashboard = lazy(() => import('@components/features/dashboard/Dashboard'));
const DownloadsTab = lazy(() => import('@components/features/downloads/DownloadsTab'));
const ClientsTab = lazy(() => import('@components/features/clients/ClientsTab'));
const AuthenticateTab = lazy(() => import('@components/features/auth/AuthenticateTab'));
const UserTab = lazy(() => import('@components/features/user/UserTab'));
const EventsTab = lazy(() => import('@components/features/events'));
const ManagementTab = lazy(() => import('@components/features/management/ManagementTab'));
const MemoryDiagnostics = lazy(() => import('@components/features/memory/MemoryDiagnostics'));
const PrefillPanel = lazy(() =>
  import('@components/features/prefill/PrefillPanel').then((m) => ({ default: m.PrefillPanel }))
);
import ActiveEventBorder from '@components/common/ActiveEventBorder';
import { APP_EVENTS } from '@utils/constants';
import { sessionStore } from '@utils/storage';

const preloadMap: Record<string, () => void> = {
  dashboard: () => import('@components/features/dashboard/Dashboard'),
  downloads: () => import('@components/features/downloads/DownloadsTab'),
  clients: () => import('@components/features/clients/ClientsTab'),
  authenticate: () => import('@components/features/auth/AuthenticateTab'),
  prefill: () => import('@components/features/prefill/PrefillPanel'),
  users: () => import('@components/features/user/UserTab'),
  events: () => import('@components/features/events'),
  management: () => import('@components/features/management/ManagementTab')
};

// Eagerly preload the default tab
preloadMap.dashboard();

const AppContent: React.FC = () => {
  const { t } = useTranslation();
  const { notifyError } = useErrorHandler();
  // Check if we're on a special route like /memory
  const isMemoryRoute = window.location.pathname === '/memory';

  const [activeTab, setActiveTab] = useState('dashboard');
  // The navigation follows the click at once; the page area follows this deferred copy, so while a
  // page's code is still loading the previous page stays drawn instead of a loading skeleton.
  const shownTab = useDeferredValue(activeTab);
  const [editingAccess, setEditingAccess] = useState(
    () => new URLSearchParams(window.location.search).get('accessSetup') === '1'
  );
  const [accessSetupShown, setAccessSetupShown] = useState(false);
  const [depotSetupShown, setDepotSetupShown] = useState(false);

  const handleTabChange = useCallback((tab: string) => {
    setActiveTab(tab);
  }, []);

  const handleTabHover = useCallback((tab: string) => {
    preloadMap[tab]?.();
  }, []);
  const { setupStatus, isLoading: checkingSetupStatus } = useSetupStatus();
  const {
    authMode,
    sessionId,
    hasSession,
    isLoading: checkingAuth,
    refreshAuth,
    prefillEnabled,
    isBanned,
    authenticationEnabled,
    accountMode,
    sessionType
  } = useAuth();
  const { status: steamApiStatus, refresh: refreshSteamWebApiStatus } = useSteamWebApiStatus();
  const { refreshSteamAuth } = useSteamAuth();
  const { isDockerAvailable, error: dockerLoadError, refreshDockerStatus } = useDockerSocket();
  const [_depotInitialized, setDepotInitialized] = useState<boolean | null>(null);
  const [checkingDepotStatus, setCheckingDepotStatus] = useState(true);
  const [showFullScanRequiredModal, setShowFullScanRequiredModal] = useState(false);
  // The prompt's button whose request is out.
  const [fullScanAction, setFullScanAction] = useState<'scan' | 'download' | null>(null);
  // Why the last click in the open prompt started nothing. A prompt that opens anew starts without it.
  const [fullScanFailure, setFullScanFailure] = useState<
    (FailureAttempt & { title?: string }) | null
  >(null);
  // Read by handlers whose request outlives the render that started them.
  const fullScanPromptOpenRef = useRef(showFullScanRequiredModal);
  fullScanPromptOpenRef.current = showFullScanRequiredModal;
  // Both come from the viability check the backend already ran. They stay undefined when the
  // backend sends nothing, which the modal renders as "no figure" rather than a made-up one.
  const [fullScanModalChangeGap, setFullScanModalChangeGap] = useState<number | undefined>(
    undefined
  );
  const [fullScanModalEstimatedApps, setFullScanModalEstimatedApps] = useState<number | undefined>(
    undefined
  );
  const signalR = useSignalR();
  const newVersionRunning = useAppVersionReload(signalR.isConnected);
  const hydratedThemeSessionRef = useRef<string | null>(null);
  // True from the click on a scan or download until its run has started or its request is
  // answered, so no schedule read opens or closes the prompt in between.
  const fullScanActionRunningRef = useRef(false);
  // Set when that work failed: the prompt then comes back even when the schedule read that decides
  // about it gets no answer, or an event or a new connection replaces that read with another one.
  const fullScanPromptOwedRef = useRef(false);
  const fullScanRequestRef = useRef<AbortController | null>(null);

  // Shared unauthenticated access is not an individual account identity. Keep account preference
  // hydration tied to sign-in mode and an authenticated session.
  const hasServerSession = authenticationEnabled && hasSession;

  // Derive setup state from context
  const setupCompleted = setupStatus?.isCompleted ?? null;
  const hasProcessedLogs = setupStatus?.hasProcessedLogs ?? null;
  // The setup wizard performs required first-run work (entering Postgres credentials,
  // marking setup complete, initial log processing) independently of sign-in requirements.
  // Show it on setup status regardless of the selected access mode. Unauthenticated access suppresses the login prompt
  // (see the AuthenticationModal gate below), not genuine setup work — otherwise a
  // fresh external-Postgres install with no env credentials would be stranded.
  // An installation with no account row has nothing to sign in with, whether it is brand new or
  // finished setup before accounts existed, so the wizard is the only screen that can get it there.
  const adminAccountRequired = isAdminAccountRequired({
    accountMode,
    authenticationEnabled,
    accountExists: setupStatus?.accountExists ?? null,
    needsPostgresCredentials: setupStatus?.needsPostgresCredentials === true,
    mainAdminRecoveryAvailable: setupStatus?.mainAdminRecoveryAvailable === true
  });
  const shouldShowInitializationFlow =
    !setupCompleted || Boolean(setupStatus?.needsPostgresCredentials) || adminAccountRequired;

  // Switch away from auth-required tabs if auth is lost
  useEffect(() => {
    if (
      authMode !== 'authenticated' &&
      (activeTab === 'users' || activeTab === 'management' || activeTab === 'events')
    ) {
      handleTabChange('dashboard');
    }
  }, [authMode, activeTab, handleTabChange]);

  // Switch away from prefill tab when guest loses prefill access (live via SignalR)
  useEffect(() => {
    if (authMode === 'guest' && !prefillEnabled && activeTab === 'prefill') {
      handleTabChange('dashboard');
    }
  }, [authMode, prefillEnabled, activeTab, handleTabChange]);

  // Handle custom navigation events (used by components that can't access setActiveTab directly)
  useEffect(() => {
    const handleNavigateToTab = (event: Event) => {
      const customEvent = event as CustomEvent<{ tab: string }>;
      if (customEvent.detail.tab) {
        handleTabChange(customEvent.detail.tab);
      }
    };

    window.addEventListener(APP_EVENTS.NAVIGATE_TO_TAB, handleNavigateToTab);
    return () => window.removeEventListener(APP_EVENTS.NAVIGATE_TO_TAB, handleNavigateToTab);
  }, [handleTabChange]);

  // Redirect banned users away from prefill tab (but keep them there to see the error message)
  // The error message is shown in renderContent() when isBanned && activeTab === 'prefill'

  // Setup SignalR listeners for preferences and theme
  useEffect(() => {
    const removeListeners = preferencesService.setupSignalRListener(signalR);
    themeService.setupPreferenceListeners();
    return removeListeners;
  }, [signalR]);

  // Check if modal was dismissed this session
  const wasModalDismissed = useCallback(() => {
    return sessionStore.getItem('fullScanModalDismissed') === 'true';
  }, []);

  const markModalDismissed = useCallback(() => {
    sessionStore.setItem('fullScanModalDismissed', 'true');
  }, []);

  const cancelFullScanCheck = useCallback(() => {
    fullScanRequestRef.current?.abort();
    fullScanRequestRef.current = null;
  }, []);

  const openFullScanPrompt = useCallback(() => {
    if (!fullScanPromptOpenRef.current) setFullScanFailure(null);
    setShowFullScanRequiredModal(true);
  }, []);

  const refreshFullScanPrompt = useCallback(
    async (requested = false) => {
      cancelFullScanCheck();
      const manual = requested || fullScanPromptOwedRef.current;
      if (
        authMode !== 'authenticated' ||
        fullScanActionRunningRef.current ||
        (!manual && wasModalDismissed())
      ) {
        return;
      }

      const controller = new AbortController();
      fullScanRequestRef.current = controller;
      try {
        // A skipped event can arrive after an import has already replaced its mapping baseline.
        const schedules = await ApiService.getSchedules(controller.signal);
        if (
          controller.signal.aborted ||
          fullScanRequestRef.current !== controller ||
          fullScanActionRunningRef.current ||
          (!manual && wasModalDismissed())
        ) {
          return;
        }
        fullScanPromptOwedRef.current = false;
        const schedule = schedules.find((entry) => entry.key === 'depotMapping');
        const requirement = schedule?.pendingFullScan;
        if (!requirement || schedule.isRunning) {
          setShowFullScanRequiredModal(false);
          return;
        }
        setFullScanModalChangeGap(requirement.changeGap);
        setFullScanModalEstimatedApps(requirement.estimatedAppsToScan);
        openFullScanPrompt();
      } catch (error: unknown) {
        if (!controller.signal.aborted && fullScanRequestRef.current === controller) {
          if (fullScanPromptOwedRef.current && isTimeoutError(error)) {
            openFullScanPrompt();
          } else {
            // An open prompt already says why its action failed.
            notifyError(t('management.schedules.fetchError'), error, {
              silent: !manual || fullScanPromptOpenRef.current
            });
          }
        }
      } finally {
        if (fullScanRequestRef.current === controller) fullScanRequestRef.current = null;
      }
    },
    [authMode, cancelFullScanCheck, notifyError, openFullScanPrompt, t, wasModalDismissed]
  );

  useEffect(() => {
    cancelFullScanCheck();
    setShowFullScanRequiredModal(false);
    fullScanActionRunningRef.current = false;
    setFullScanAction(null);
    fullScanPromptOwedRef.current = false;
  }, [authMode, sessionId, cancelFullScanCheck]);

  useEffect(() => {
    if (authMode !== 'authenticated') return;

    const handleShowFullScanModal = () => {
      sessionStore.removeItem('fullScanModalDismissed');
      void refreshFullScanPrompt(true);
    };
    const handleAutomaticScanSkipped = () => {
      void refreshFullScanPrompt();
    };
    const handleDepotMappingStarted = () => {
      cancelFullScanCheck();
      // From here on the schedule's isRunning keeps the prompt closed.
      fullScanActionRunningRef.current = false;
      fullScanPromptOwedRef.current = false;
      setShowFullScanRequiredModal(false);
    };
    const handleDepotMappingComplete = (event: DepotMappingCompleteEvent) => {
      // Any run ending frees the full-scan actions; a skipped one leaves the prompt as it is.
      fullScanActionRunningRef.current = false;
      if (event.status === 'skipped') return;
      cancelFullScanCheck();
      if (event.success) {
        fullScanPromptOwedRef.current = false;
        setShowFullScanRequiredModal(false);
      } else {
        void refreshFullScanPrompt();
      }
    };
    const handleSchedulesUpdated = (schedules: ServiceScheduleInfo[]) => {
      if (
        schedules.some((entry) => entry.key === 'depotMapping') &&
        (showFullScanRequiredModal ||
          fullScanRequestRef.current ||
          schedules.some((entry) => entry.key === 'depotMapping' && entry.pendingFullScan))
      ) {
        void refreshFullScanPrompt();
      }
    };

    window.addEventListener(APP_EVENTS.SHOW_FULL_SCAN_MODAL, handleShowFullScanModal);
    signalR.on('AutomaticScanSkipped', handleAutomaticScanSkipped);
    signalR.on('DepotMappingStarted', handleDepotMappingStarted);
    signalR.on('DepotMappingComplete', handleDepotMappingComplete);
    signalR.on('SchedulesUpdated', handleSchedulesUpdated);
    // Every connection change runs this effect again, and its cleanup ended the read that was out.
    if (fullScanPromptOwedRef.current && !fullScanRequestRef.current) {
      void refreshFullScanPrompt();
    }
    return () => {
      cancelFullScanCheck();
      window.removeEventListener(APP_EVENTS.SHOW_FULL_SCAN_MODAL, handleShowFullScanModal);
      signalR.off('AutomaticScanSkipped', handleAutomaticScanSkipped);
      signalR.off('DepotMappingStarted', handleDepotMappingStarted);
      signalR.off('DepotMappingComplete', handleDepotMappingComplete);
      signalR.off('SchedulesUpdated', handleSchedulesUpdated);
    };
  }, [
    signalR,
    showFullScanRequiredModal,
    authMode,
    sessionId,
    cancelFullScanCheck,
    refreshFullScanPrompt
  ]);

  const { refreshConfig } = useConfig();

  // Check if depot data exists (only after auth check is done)
  useEffect(() => {
    if (checkingAuth || checkingSetupStatus) {
      return; // Don't check depot status until auth and setup checks are complete
    }

    if (authMode === 'guest') {
      setDepotInitialized(true);
      setCheckingDepotStatus(false);
      return;
    }

    // Depot status is an authenticated concern. If unauthenticated, don't call protected endpoint.
    if (authMode !== 'authenticated') {
      setDepotInitialized(null);
      setCheckingDepotStatus(false);
      return;
    }

    const checkDepotStatus = async () => {
      const controller = new AbortController();
      const timeoutId = setTimeout(() => {
        controller.abort();
      }, 10000);

      try {
        const response = await fetch(
          '/api/depots/status',
          ApiService.getFetchOptions({ cache: 'no-store', signal: controller.signal })
        );
        if (response.ok) {
          const data = await response.json();
          const hasData =
            data.database?.totalMappings > 0 ||
            (data.steamKit2?.isReady && data.steamKit2?.depotCount > 0);

          setDepotInitialized(hasData);
        } else {
          setDepotInitialized(false);
        }
      } catch (error) {
        if (error instanceof Error && error.name === 'AbortError') {
          console.warn('[App] checkDepotStatus timed out after 10000ms');
        } else {
          console.error('Failed to check depot initialization status:', error);
        }
        setDepotInitialized(false);
      } finally {
        clearTimeout(timeoutId);
        setCheckingDepotStatus(false);
      }
    };

    checkDepotStatus();
  }, [checkingAuth, checkingSetupStatus, authMode, setupCompleted, hasProcessedLogs]);

  const handleDepotInitialized = async () => {
    // Double-check that depot is actually initialized before updating state
    try {
      const response = await fetch(
        '/api/depots/status',
        ApiService.getFetchOptions({ cache: 'no-store' })
      );
      if (response.ok) {
        const data = await response.json();
        const hasData =
          data.database?.totalMappings > 0 ||
          (data.steamKit2?.isReady && data.steamKit2?.depotCount > 0);
        if (hasData) {
          setDepotInitialized(true);
        } else {
          console.warn('Depot initialization reported complete but no data found');
          // Don't keep showing initialization modal if setup is completed
          // User may have skipped data steps, which is fine
          setDepotInitialized(true);
        }
      }
    } catch (error) {
      console.error('Error verifying depot initialization:', error);
    }

    // Reload theme from server after initialization
    await themeService.reloadThemeAfterAuth(hasServerSession);

    // Refresh Steam-related contexts to pick up data saved during setup
    // This ensures ManagementTab shows the correct Steam API status and auth mode
    await Promise.all([refreshSteamWebApiStatus(), refreshSteamAuth()]);
  };

  // Hydrate session-specific theme/preferences once auth is settled for the current session.
  useEffect(() => {
    if (checkingAuth) {
      return;
    }

    if (authMode === 'unauthenticated') {
      hydratedThemeSessionRef.current = null;
      return;
    }

    const sessionKey = `${authMode}:${sessionId ?? 'no-session'}`;
    if (hydratedThemeSessionRef.current === sessionKey) {
      return;
    }

    hydratedThemeSessionRef.current = sessionKey;
    themeService.reloadThemeAfterAuth(hasServerSession).catch((error) => {
      console.error('[App] Failed to hydrate theme after auth:', error);
    });
  }, [checkingAuth, authMode, sessionId, hasServerSession]);

  const handleFullScanModalDismiss = () => {
    cancelFullScanCheck();
    fullScanPromptOwedRef.current = false;
    setShowFullScanRequiredModal(false);
    markModalDismissed(); // Don't show again this session
  };

  // Says why no run started: inside the prompt while it is open, else in a popup.
  const showFullScanFailure = (error?: unknown) => {
    const failed = t('management.schedules.runNowFailed', {
      service: t('management.schedules.services.depotMapping.displayName')
    });
    if (fullScanPromptOpenRef.current) {
      const failure: { text: string; title?: string } =
        error === undefined
          ? { text: failed }
          : isTimeoutError(error)
            ? { text: t('common.errors.changeNoAnswer') }
            : { title: failed, text: getErrorMessage(error) };
      setFullScanFailure(failedWith(failure));
    } else if (isTimeoutError(error)) {
      notifyError(t('common.errors.changeNoAnswer'));
    } else {
      notifyError(failed, error);
    }
  };

  const handleRunFullScan = async () => {
    cancelFullScanCheck();
    // The prompt stays open until the scan has started. The flag covers only the start
    // request: the server registers the run before it answers, and from then on the schedule's
    // isRunning keeps the prompt closed until the run ends, even when its end event is missed.
    fullScanActionRunningRef.current = true;
    fullScanPromptOwedRef.current = false;
    setFullScanAction('scan');

    // Trigger full scan via API
    try {
      const response = await ApiService.triggerSteamKitRebuild(false); // false = full scan
      fullScanActionRunningRef.current = false;
      setFullScanAction(null);
      if (response.started) {
        setShowFullScanRequiredModal(false);
      } else {
        // Nothing started, so nothing will report back: say so.
        showFullScanFailure();
      }
    } catch (error) {
      fullScanActionRunningRef.current = false;
      setFullScanAction(null);
      if (!isAbortError(error)) showFullScanFailure(error);
      // Another depot run holds the lock, which may be a stopped run that is still ending and
      // shows no card. Only a retry can tell when it is free.
      if (error instanceof ApiError && error.kind === 'conflict') return;
      console.error('Failed to trigger full scan:', error);
      // A prompt the person closed while the request was out stays closed.
      if (wasModalDismissed()) return;
      fullScanPromptOwedRef.current = true;
      await refreshFullScanPrompt(true);
    }
  };

  const handleDownloadFromGitHub = async () => {
    cancelFullScanCheck();
    // The prompt stays open until the import's start event closes it. The request answers only
    // once the import has ended, so its answer closes the prompt and frees the flag even when the
    // events are missed.
    fullScanActionRunningRef.current = true;
    fullScanPromptOwedRef.current = false;
    setFullScanAction('download');

    // Trigger download from GitHub
    try {
      await ApiService.downloadPrecreatedDepotData();
      fullScanActionRunningRef.current = false;
      setFullScanAction(null);
      setShowFullScanRequiredModal(false);
    } catch (error) {
      // The start and end events of a run free the flag, and the run's own card says how it ended.
      const announced = !fullScanActionRunningRef.current;
      fullScanActionRunningRef.current = false;
      setFullScanAction(null);
      const conflict = error instanceof ApiError && error.kind === 'conflict';
      if (conflict || (!isAbortError(error) && (!announced || fullScanPromptOpenRef.current))) {
        showFullScanFailure(error);
      }
      // Another depot run holds the lock, which may be a stopped run that is still ending and
      // shows no card. Only a retry can tell when it is free.
      if (conflict) return;

      // Don't log abort errors (user canceled)
      if (!isAbortError(error)) {
        console.error('Failed to download from GitHub:', error);
        // A prompt the person closed while the request was out stays closed.
        if (wasModalDismissed()) return;
        fullScanPromptOwedRef.current = true;
        await refreshFullScanPrompt(true);
      }
    }
  };

  const renderContent = () => {
    // Tabs that should show the active event border
    const eventBorderTabs = ['dashboard', 'downloads', 'clients'];
    const shouldShowEventBorder = eventBorderTabs.includes(shownTab);

    const TabComponent = (() => {
      switch (shownTab) {
        case 'dashboard':
          return Dashboard;
        case 'downloads':
          return DownloadsTab;
        case 'clients':
          return ClientsTab;
        case 'authenticate':
          return AuthenticateTab;
        case 'prefill':
          return PrefillPanel;
        case 'users':
          return UserTab;
        case 'events':
          return EventsTab;
        case 'management':
          return ManagementTab;
        default:
          return Dashboard;
      }
    })();

    // Wrap content with ActiveEventBorder for applicable tabs
    const wrapWithEventBorder = (content: React.ReactNode) => {
      if (shouldShowEventBorder) {
        return <ActiveEventBorder>{content}</ActiveEventBorder>;
      }
      return content;
    };

    return (
      <>
        {/* The Docker box hides under the connection banner; its page container is then empty,
            and empty:hidden takes the container's padding away with it. The Prefill home brings its
            own top padding, so the container drops its bottom padding above it. */}
        {shownTab === 'prefill' && dockerLoadError !== null && (
          <div className="container mx-auto px-0 py-4 sm:py-6 has-[+_.prefill-home]:pb-0 empty:hidden">
            <ErrorBlock
              title={t('app.prefill.dockerCheckFailed')}
              message={dockerLoadError}
              retryLabel={t('common.retry')}
              onRetry={() => refreshDockerStatus()}
            />
          </div>
        )}
        {/* A failed check keeps the last answer, so a page that Docker already let in stays. */}
        {shownTab === 'prefill' &&
        dockerLoadError !== null &&
        !isDockerAvailable ? null : shownTab === 'prefill' && !isDockerAvailable ? (
          <div className="container mx-auto px-3 sm:px-4 py-4 sm:py-6">
            <Alert color="warning" title={t('app.prefill.dockerNotAvailable.title')}>
              <p className="text-sm mb-3">{t('app.prefill.dockerNotAvailable.description')}</p>

              {/* Linux instructions */}
              <div className="mb-3">
                <p className="text-sm font-medium mb-2">
                  {t('app.prefill.dockerNotAvailable.helpLinux')}
                </p>
                <pre className="px-3 py-2 rounded text-xs overflow-x-auto break-all whitespace-pre-wrap bg-themed-tertiary">
                  /var/run/docker.sock:/var/run/docker.sock
                </pre>
              </div>

              {/* Windows instructions */}
              <div className="mb-3">
                <p className="text-sm font-medium mb-2">
                  {t('app.prefill.dockerNotAvailable.helpWindows')}
                </p>
              </div>

              <p className="text-sm">{t('app.prefill.dockerNotAvailable.helpGeneric')}</p>
            </Alert>
          </div>
        ) : shownTab === 'prefill' && isBanned ? (
          <div className="container mx-auto px-3 sm:px-4 py-4 sm:py-6">
            <div className="rounded-xl p-6 text-center bg-themed-error border border-[var(--theme-error)]">
              <div className="flex flex-col items-center gap-4">
                <div className="w-16 h-16 rounded-full flex items-center justify-center bg-[var(--theme-error)]">
                  <svg
                    className="w-8 h-8 text-white"
                    fill="none"
                    stroke="currentColor"
                    viewBox="0 0 24 24"
                  >
                    <path
                      strokeLinecap="round"
                      strokeLinejoin="round"
                      strokeWidth={2}
                      d="M18.364 18.364A9 9 0 005.636 5.636m12.728 12.728A9 9 0 015.636 5.636m12.728 12.728L5.636 5.636"
                    />
                  </svg>
                </div>
                <div>
                  <h2 className="text-xl font-bold mb-2 icon-error">
                    {t('app.prefill.accessDenied.title')}
                  </h2>
                  <p className="text-themed-secondary">
                    {t('app.prefill.accessDenied.description')}
                  </p>
                  <p className="text-sm mt-2 text-themed-muted">
                    {t('app.prefill.accessDenied.help')}
                  </p>
                </div>
              </div>
            </div>
          </div>
        ) : shownTab === 'management' ? (
          <ManagementTab />
        ) : shownTab === 'users' ? (
          <UserTab />
        ) : shownTab === 'authenticate' ? (
          <AuthenticateTab />
        ) : (
          wrapWithEventBorder(<TabComponent />)
        )}
      </>
    );
  };

  // The sign-in and setup checks only hold back the wizard's first opening. Once open, only closing
  // it (or the installation needing its first account) takes it away, never a later check, and it
  // stays drawn with the pages below so its fade-out plays over the page it closes onto.
  const accessSetupOpen =
    editingAccess &&
    !adminAccountRequired &&
    (accessSetupShown || (!checkingAuth && !checkingSetupStatus));
  if (accessSetupOpen && !accessSetupShown) setAccessSetupShown(true);
  const accessSetup = (accessSetupOpen || accessSetupShown) && (
    <AccessSetup
      key="access-setup"
      opened={accessSetupOpen}
      onClose={() => {
        const url = new URL(window.location.href);
        url.searchParams.delete('accessSetup');
        url.searchParams.delete('oidcError');
        window.history.replaceState(null, '', url);
        setEditingAccess(false);
      }}
    />
  );

  // Show login page if not authenticated. An installation that still needs its first account is the
  // one case where this screen cannot be passed - there is nothing to sign in with - so it goes to
  // the wizard below instead. The setup status has to be in hand before that can be told apart:
  // while it is still loading the account state reads as unknown and this screen would flash in
  // front of the wizard.
  const signInOpen =
    !checkingAuth &&
    !checkingSetupStatus &&
    authMode === 'unauthenticated' &&
    authenticationEnabled &&
    !(usesOidc(accountMode) && !setupCompleted) &&
    !adminAccountRequired;
  const signInPresence = useExitPresence(signInOpen, MODAL_EXIT_MS);
  // The config fetched for this screen came back without the cache, logs and data paths, because
  // it was requested with no session. ConfigProvider sits above AuthProvider and signing in does
  // not remount it, so the paths only arrive if the response is asked for again here.
  // Kept drawn through its fade-out after sign-in, over the screen that follows.
  const signIn = signInPresence.present && (
    <AuthenticationModal
      opened={signInOpen}
      onAuthComplete={() => {
        void refreshAuth();
        void refreshConfig();
      }}
    />
  );

  // Status checks hold back only the wizard's first opening. Log processing marks logs processed
  // before setup is complete, and that reruns the depot check while the wizard is open, so a later
  // check never closes it; finishing setup does, with its fade-out over the screen that follows.
  const checkingStatus = checkingAuth || checkingSetupStatus || checkingDepotStatus;
  const depotOpen =
    shouldShowInitializationFlow && !signInOpen && (depotSetupShown || !checkingStatus);
  if (depotOpen && !depotSetupShown) setDepotSetupShown(true);
  const depotPresence = useExitPresence(depotOpen, MODAL_EXIT_MS);
  const depotSetup = depotPresence.present && (
    <DepotInitializationModal opened={depotOpen} onInitialized={handleDepotInitialized} />
  );

  if (accessSetupOpen) {
    return <>{accessSetup}</>;
  }

  if (signInOpen) {
    return (
      <>
        {accessSetup}
        {signIn}
      </>
    );
  }

  // Show initialization modal if user is authenticated and in the middle of setup
  if (depotOpen) {
    return (
      <>
        {accessSetup}
        {signIn}
        {depotSetup}
      </>
    );
  }

  // Show loading while checking initial status
  if (checkingStatus) {
    return (
      <>
        {accessSetup}
        {signIn}
        {depotSetup}
        <div className="min-h-screen flex items-center justify-center bg-themed-primary">
          <LoadingSpinner
            fullScreen={false}
            message={
              checkingSetupStatus ? t('app.loading.checkingSetup') : t('app.loading.checkingDepot')
            }
          />
        </div>
      </>
    );
  }

  // Handle special routes like /memory
  if (isMemoryRoute) {
    return (
      <>
        {accessSetup}
        {signIn}
        {depotSetup}
        <ConnectionLostBanner />
        <Suspense fallback={<LoadingState shape="cards" rows={3} />}>
          <MemoryDiagnostics />
        </Suspense>
      </>
    );
  }

  return (
    <>
      {accessSetup}
      {signIn}
      {depotSetup}
      {/* Full Scan Required Modal - Shows globally on all pages */}
      <FullScanRequiredModal
        // A rebuild changes the mappings every account reads, which a user-role account may not.
        opened={showFullScanRequiredModal && authMode === 'authenticated' && sessionType !== 'user'}
        onCancel={handleFullScanModalDismiss}
        onConfirm={handleRunFullScan}
        onDownloadFromGitHub={handleDownloadFromGitHub}
        showDownloadOption={true}
        isDownloading={fullScanAction === 'download'}
        isStartingScan={fullScanAction === 'scan'}
        failure={fullScanFailure}
        isSteamWebApiAvailable={steamApiStatus?.isFullyOperational ?? false}
        changeGap={fullScanModalChangeGap}
        estimatedApps={fullScanModalEstimatedApps}
      />

      <div className="flex flex-col min-h-screen bg-themed-primary text-themed-primary">
        <Header />
        <Navigation
          activeTab={activeTab}
          setActiveTab={handleTabChange}
          onTabHover={handleTabHover}
          authMode={authMode}
          prefillEnabled={prefillEnabled}
          isBanned={isBanned}
          dockerAvailable={isDockerAvailable || dockerLoadError !== null}
        />
        {/* Only show Universal Notification Bar to authenticated users */}
        {authMode === 'authenticated' && <UniversalNotificationBar />}
        <ConnectionLostBanner />
        <main className="container mx-auto px-4 py-6 flex-grow">
          {newVersionRunning && (
            <Alert
              color="info"
              className="mb-4"
              action={
                <Button
                  type="button"
                  variant="filled"
                  color="primary"
                  size="sm"
                  className="pointer-target-44"
                  onClick={() => window.location.reload()}
                >
                  {t('appVersion.reload')}
                </Button>
              }
            >
              <p className="text-sm">{t('appVersion.newVersion')}</p>
            </Alert>
          )}
          <div className="app-content-area">
            <Suspense
              fallback={
                <LoadingState
                  shape={
                    shownTab === 'dashboard'
                      ? 'dashboard'
                      : shownTab === 'downloads'
                        ? 'downloads'
                        : shownTab === 'events'
                          ? 'calendar'
                          : shownTab === 'clients'
                            ? 'table'
                            : shownTab === 'authenticate'
                              ? 'form'
                              : shownTab === 'management'
                                ? 'settings'
                                : shownTab === 'users'
                                  ? 'list'
                                  : 'cards'
                  }
                  rows={shownTab === 'dashboard' ? 8 : 5}
                />
              }
            >
              {renderContent()}
            </Suspense>
          </div>
        </main>
        <Footer />
      </div>
    </>
  );
};

const App: React.FC = () => {
  return (
    <AppProviders>
      <AppContent />
    </AppProviders>
  );
};

export default App;
