import { useState, useEffect, useCallback, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { useAuth } from '@contexts/useAuth';
import { isAdminAccountRequired } from '@utils/adminAccountSetup';
import type { FailureAttempt } from '@utils/failureAttempt';
import { storage } from '@utils/storage';
import { isTimeoutError } from '@utils/error';
import { useErrorHandler } from './useErrorHandler';
import type { SetupStatus } from '@contexts/SetupStatusContext.types';
import type { PicsStatus } from '@/types';

export type InitStep =
  | 'database-setup'
  | 'external-db-form'
  | 'external-db-confirm'
  | 'permissions-check'
  | 'import-historical-data'
  | 'platform-setup'
  | 'steam-api-key'
  | 'steam-auth'
  | 'depot-init'
  | 'pics-progress'
  | 'epic-auth'
  | 'xbox-auth'
  | 'log-processing'
  | 'admin-account';

type DataSourceChoice = 'github' | 'steam' | 'epic' | 'xbox' | 'skip' | null;

export interface CompletedPlatforms {
  steam: 'github' | 'steam' | null;
  epic: boolean;
  xbox: boolean;
}

interface StepInfo {
  number: number;
  title: string;
  total: number;
}

interface UseInitializationFlowResult {
  // Current state
  currentStep: InitStep;
  stepInfo: StepInfo;
  dataSourceChoice: DataSourceChoice;
  completedPlatforms: CompletedPlatforms;

  syncError: FailureAttempt | null;
  isCheckingAuth: boolean;

  // Step-specific state
  picsData: PicsStatus | null;
  usingSteamAuth: boolean;
  backButtonDisabled: boolean;
  setBackButtonDisabled: (disabled: boolean) => void;

  // Navigation handlers
  handleGoBack: () => void;
  handleDatabaseSetupComplete: () => void;
  handleExternalDbFormComplete: () => void;
  handleExternalDbConfirmContinue: () => void;
  handlePermissionsCheckComplete: () => void;
  handleImportComplete: () => void;
  handleSelectPlatform: (platform: 'github' | 'steam' | 'epic' | 'xbox') => void;
  handlePlatformContinue: () => void;
  handlePlatformSkip: () => void;
  handleEpicAuthComplete: () => void;
  handleEpicAuthSkip: () => void;
  handleXboxAuthComplete: () => void;
  handleXboxAuthSkip: () => void;
  handleSteamApiKeyComplete: () => Promise<void>;
  handleSteamAuthComplete: (usingSteam: boolean) => Promise<void>;
  handleDepotInitComplete: () => void;
  handleDepotInitGenerateOwn: () => void;
  handleDepotInitContinue: () => void;
  handlePicsProgressComplete: () => void;
  handlePicsProgressCancel: () => void;
  handleLogProcessingComplete: () => Promise<void>;
  handleLogProcessingSkip: () => Promise<void>;
  handleBackToSteamAuth: () => void;
}

interface UseInitializationFlowOptions {
  onInitialized: () => void;
}

const buildStepInfoMap = (
  t: (key: string) => string,
  choice: DataSourceChoice
): Record<InitStep, StepInfo> => {
  // Main flow: database-setup(1), permissions-check(2), import(3), platform-setup(4), log-processing(5)
  // Sub-flows extend from the hub (platform-setup = step 4)
  const BASE_TOTAL = 5;

  const getSubFlowInfo = (step: InitStep): { number: number; total: number } | null => {
    switch (choice) {
      case 'github':
        if (step === 'depot-init') return { number: 4, total: BASE_TOTAL + 1 };
        break;
      case 'steam':
        if (step === 'steam-api-key') return { number: 4, total: BASE_TOTAL + 4 };
        if (step === 'steam-auth') return { number: 5, total: BASE_TOTAL + 4 };
        if (step === 'depot-init') return { number: 6, total: BASE_TOTAL + 4 };
        if (step === 'pics-progress') return { number: 7, total: BASE_TOTAL + 4 };
        break;
      case 'epic':
        if (step === 'epic-auth') return { number: 4, total: BASE_TOTAL + 1 };
        break;
      case 'xbox':
        if (step === 'xbox-auth') return { number: 4, total: BASE_TOTAL + 1 };
        break;
    }
    return null;
  };

  const getStepInfo = (step: InitStep): { number: number; total: number } => {
    const commonSteps: Record<string, number> = {
      'database-setup': 1,
      'external-db-form': 1,
      'external-db-confirm': 1,
      'permissions-check': 2,
      'import-historical-data': 3,
      'platform-setup': 4,
      'log-processing': 5
    };

    if (commonSteps[step] !== undefined) {
      return { number: commonSteps[step], total: BASE_TOTAL };
    }

    const subFlow = getSubFlowInfo(step);
    if (subFlow) return subFlow;

    // Fallback for steps not on the current path
    return { number: 4, total: BASE_TOTAL };
  };

  const steps: InitStep[] = [
    'database-setup',
    'external-db-form',
    'external-db-confirm',
    'permissions-check',
    'import-historical-data',
    'platform-setup',
    'steam-api-key',
    'steam-auth',
    'depot-init',
    'pics-progress',
    'epic-auth',
    'xbox-auth',
    'log-processing',
    'admin-account'
  ];

  const titles: Record<InitStep, string> = {
    'database-setup': t('initialization.modal.stepTitles.databaseSetup'),
    'external-db-form': t('initialization.modal.stepTitles.databaseSetup'),
    'external-db-confirm': t('initialization.modal.stepTitles.databaseSetup'),
    'permissions-check': t('initialization.modal.stepTitles.permissionsCheck'),
    'import-historical-data': t('initialization.modal.stepTitles.importHistoricalData'),
    'platform-setup': t('initialization.modal.stepTitles.platformSetup'),
    'steam-api-key': t('initialization.modal.stepTitles.steamApiKey'),
    'steam-auth': t('initialization.modal.stepTitles.steamPicsAuthentication'),
    'depot-init': t('initialization.modal.stepTitles.depotInitialization'),
    'pics-progress': t('initialization.modal.stepTitles.picsDataProgress'),
    'epic-auth': t('initialization.modal.stepTitles.epicAuthentication'),
    'xbox-auth': t('initialization.modal.stepTitles.xboxAuthentication'),
    'log-processing': t('initialization.modal.stepTitles.logProcessing'),
    'admin-account': t('initialization.modal.stepTitles.adminAccount')
  };

  const result = {} as Record<InitStep, StepInfo>;
  for (const step of steps) {
    const info = getStepInfo(step);
    result[step] = { number: info.number, title: titles[step], total: info.total };
  }
  return result;
};

function parseCompletedPlatforms(raw: string | null): CompletedPlatforms {
  if (raw) {
    try {
      // Spread over the defaults rather than casting the parsed JSON directly: a wizard blob
      // saved before a platform existed has no field for it, and would otherwise read as
      // undefined instead of false.
      return { steam: null, epic: false, xbox: false, ...JSON.parse(raw) };
    } catch {
      /* fall through */
    }
  }
  return { steam: null, epic: false, xbox: false };
}

/** Map database-setup and related steps to the correct form for embedded vs external Postgres. */
function resolveStepForPostgresMode(step: InitStep, setupStatus: SetupStatus): InitStep {
  if (setupStatus.mode === 'external') {
    if (step === 'database-setup') {
      return setupStatus.needsPostgresCredentials ? 'external-db-form' : 'external-db-confirm';
    }
    if (step === 'external-db-form' && !setupStatus.needsPostgresCredentials) {
      return 'external-db-confirm';
    }
  } else {
    if (step === 'database-setup') {
      return setupStatus.needsPostgresCredentials ? 'database-setup' : 'external-db-confirm';
    }
    if (step === 'external-db-form') {
      return setupStatus.needsPostgresCredentials ? 'database-setup' : 'external-db-confirm';
    }
    if (step === 'external-db-confirm' && setupStatus.needsPostgresCredentials) {
      return 'database-setup';
    }
  }

  return step;
}

export function resolveInitialStep(
  setupStatus: SetupStatus | null,
  adminAccountRequired: boolean
): InitStep {
  if (setupStatus?.needsPostgresCredentials && setupStatus.accountExists === null) {
    return resolveStepForPostgresMode('database-setup', setupStatus);
  }

  // Replaying database setup on an installation that has been serving traffic would be its own
  // outage, and the account is the only thing it is missing.
  // Only an account table the server actually read and found empty sends the operator here. When
  // the account state came back unknown the database is what the wizard has to sort out first,
  // because the account row is stored in the database this step cannot reach.
  if (
    adminAccountRequired &&
    (setupStatus?.accountExists === false || setupStatus?.mainAdminRecoveryAvailable === true)
  ) {
    return 'admin-account';
  }

  if (!setupStatus) {
    return 'database-setup';
  }

  const stored = setupStatus.currentSetupStep;
  const normalized = stored ? normalizeServerStep(stored) : null;
  const baseStep = normalized ?? 'database-setup';
  return resolveStepForPostgresMode(baseStep, setupStatus);
}

function normalizeServerStep(raw: string | null): InitStep | null {
  switch (raw) {
    case 'database-setup':
    case 'external-db-form':
    case 'external-db-confirm':
    case 'permissions-check':
    case 'import-historical-data':
    case 'platform-setup':
    case 'steam-api-key':
    case 'steam-auth':
    case 'depot-init':
    case 'pics-progress':
    case 'epic-auth':
    case 'xbox-auth':
    case 'log-processing':
      return raw;
    // The API key step no longer exists; a wizard stored on it resumes at the step that followed.
    case 'api-key':
      return 'permissions-check';
    default:
      return null;
  }
}

export function useInitializationFlow({
  onInitialized
}: UseInitializationFlowOptions): UseInitializationFlowResult {
  const { t } = useTranslation();
  const { notifyError } = useErrorHandler();
  const {
    setupStatus,
    isLoading: setupStatusLoading,
    syncError,
    refreshSetupStatus,
    markSetupCompleted: markSetupCompletedLocally,
    updateWizardState
  } = useSetupStatus();
  const { authenticationEnabled, accountMode } = useAuth();

  const adminAccountRequired = isAdminAccountRequired({
    accountMode,
    authenticationEnabled,
    accountExists: setupStatus?.accountExists ?? null,
    needsPostgresCredentials: setupStatus?.needsPostgresCredentials === true,
    mainAdminRecoveryAvailable: setupStatus?.mainAdminRecoveryAvailable === true
  });

  // Track whether we've done the initial hydration from server state
  const hydratedRef = useRef(false);

  // Track last-persisted values to avoid redundant API calls.
  // Without these guards, the persistence effects fire even when the value
  // hasn't changed (e.g., after setupStatus re-renders with the same data),
  // which could still produce unnecessary PATCH requests.
  const lastPersistedStep = useRef<string | null>(null);
  const lastPersistedDataSource = useRef<string | null>(null);
  const lastPersistedPlatforms = useRef<string | null>(null);

  // --- State ---
  const [currentStep, setCurrentStep] = useState<InitStep>(() =>
    resolveInitialStep(setupStatus, adminAccountRequired)
  );

  const [dataSourceChoice, setDataSourceChoice] = useState<DataSourceChoice>(() => {
    if (setupStatus?.dataSourceChoice) {
      return setupStatus.dataSourceChoice as DataSourceChoice;
    }
    return null;
  });

  const [completedPlatforms, setCompletedPlatforms] = useState<CompletedPlatforms>(() => {
    return parseCompletedPlatforms(setupStatus?.completedPlatforms ?? null);
  });

  const [picsData, setPicsData] = useState<PicsStatus | null>(null);
  const [usingSteamAuth, setUsingSteamAuth] = useState(false);
  const [backButtonDisabled, setBackButtonDisabled] = useState(false);
  const [isCheckingAuth, setIsCheckingAuth] = useState(
    () => setupStatusLoading || setupStatus === null
  );
  const transitionTo = useCallback(
    (step: InitStep): InitStep => {
      if (setupStatusLoading || !setupStatus) {
        return step;
      }

      return resolveStepForPostgresMode(step, setupStatus);
    },
    [setupStatusLoading, setupStatus]
  );

  const goToStep = useCallback(
    (step: InitStep): void => {
      setCurrentStep(transitionTo(step));
    },
    [transitionTo]
  );

  // --- Helpers ---
  const checkPicsDataStatus = useCallback(async (): Promise<PicsStatus | null> => {
    try {
      const data = await ApiService.getPicsStatus();
      setPicsData(data);
      return data;
    } catch (error: unknown) {
      notifyError(t('initialization.modal.errors.picsStatusCheckFailed'), error, {
        logLabel: 'checkPicsDataStatus'
      });
      return null;
    }
  }, [notifyError, t]);

  const markSetupCompleted = useCallback(async (): Promise<boolean> => {
    try {
      // Clear all localStorage on setup completion so default values take effect fresh
      storage.clear();
      await ApiService.markSetupComplete();
      markSetupCompletedLocally();
      await refreshSetupStatus();
      return true;
    } catch (error: unknown) {
      if (isTimeoutError(error)) {
        notifyError(t('common.errors.changeNoAnswer'));
      } else {
        notifyError(t('initialization.modal.errors.markCompletedFailed'), error, {
          logLabel: 'markSetupCompleted'
        });
      }
      return false;
    }
  }, [markSetupCompletedLocally, refreshSetupStatus, notifyError, t]);

  const clearServerWizardState = useCallback(async (): Promise<boolean> => {
    return await updateWizardState({
      currentSetupStep: null,
      dataSourceChoice: null,
      completedPlatforms: null
    });
  }, [updateWizardState]);

  const handleInitializationComplete = useCallback(async (): Promise<void> => {
    const cleared = await clearServerWizardState();
    if (!cleared) {
      return;
    }
    onInitialized();
  }, [onInitialized, clearServerWizardState]);

  // --- Persist state changes to server ---
  // Each effect guards against redundant calls by comparing with the last-persisted value.
  // This prevents feedback loops even if updateWizardState or setupStatus causes re-renders.
  useEffect(() => {
    if (!hydratedRef.current) return;
    if (currentStep === lastPersistedStep.current) return;
    void (async () => {
      const persisted = await updateWizardState({ currentSetupStep: currentStep });
      if (persisted) {
        lastPersistedStep.current = currentStep;
      }
    })();
  }, [currentStep, updateWizardState]);

  useEffect(() => {
    if (!hydratedRef.current) return;
    const value = dataSourceChoice ?? null;
    if (value === lastPersistedDataSource.current) return;
    void (async () => {
      const persisted = await updateWizardState({ dataSourceChoice: value });
      if (persisted) {
        lastPersistedDataSource.current = value;
      }
    })();
  }, [dataSourceChoice, updateWizardState]);

  useEffect(() => {
    if (!hydratedRef.current) return;
    const value = JSON.stringify(completedPlatforms);
    if (value === lastPersistedPlatforms.current) return;
    void (async () => {
      const persisted = await updateWizardState({ completedPlatforms: value });
      if (persisted) {
        lastPersistedPlatforms.current = value;
      }
    })();
  }, [completedPlatforms, updateWizardState]);

  // --- Initial setup status check ---
  useEffect(() => {
    const checkSetupStatus = async (): Promise<void> => {
      try {
        // An installation reopened only to create its first account has finished setup, so the
        // completion check below would close the wizard again before it rendered. It has no wizard
        // state to resume either, and no session: PATCH /api/system/setup requires one
        // (SystemController.UpdateSetupStateAsync), so the last-persisted values are primed here to keep the
        // persistence effects from retrying a write that can only 401. The step itself was already
        // chosen by resolveInitialStep.
        if (adminAccountRequired) {
          lastPersistedStep.current = 'admin-account';
          lastPersistedDataSource.current = null;
          lastPersistedPlatforms.current = JSON.stringify(completedPlatforms);
          return;
        }

        // Refresh to get latest server-side wizard state
        await refreshSetupStatus();
        const setupData = await ApiService.getSetupStatus();

        if (setupData.isCompleted) {
          const cleared = await clearServerWizardState();
          if (cleared) {
            onInitialized();
          }
          return;
        }

        const serverStep = normalizeServerStep(setupData.currentSetupStep);
        if (serverStep && serverStep !== 'database-setup') {
          const serverChoice = setupData.dataSourceChoice;
          if (serverChoice) {
            setDataSourceChoice(serverChoice as DataSourceChoice);
          }

          const serverCompleted = setupData.completedPlatforms;
          if (serverCompleted) {
            setCompletedPlatforms(parseCompletedPlatforms(serverCompleted));
          }

          if (
            serverStep === 'depot-init' ||
            serverStep === 'pics-progress' ||
            serverStep === 'log-processing'
          ) {
            await checkPicsDataStatus();
          }
          goToStep(serverStep);
          lastPersistedStep.current = serverStep;
          lastPersistedDataSource.current = setupData.dataSourceChoice ?? null;
          lastPersistedPlatforms.current = setupData.completedPlatforms
            ? JSON.stringify(parseCompletedPlatforms(setupData.completedPlatforms))
            : JSON.stringify({ steam: null, epic: false, xbox: false });
          hydratedRef.current = true;
          setIsCheckingAuth(false);
          return;
        }

        // No stored step - start at the first required wizard step.
        await checkPicsDataStatus();
        goToStep('database-setup');
      } catch (error: unknown) {
        // The startup read answered moments ago and already chose this step, so a failed re-read
        // keeps it; the PICS status still loads for a resumed depot or PICS step.
        notifyError(t('initialization.modal.errors.setupStatusCheckFailed'), error, {
          silent: true,
          logLabel: 'checkSetupStatus'
        });
        await checkPicsDataStatus();
      } finally {
        hydratedRef.current = true;
        setIsCheckingAuth(false);
      }
    };

    checkSetupStatus();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  // --- Navigation handlers ---
  const handleDatabaseSetupComplete = useCallback((): void => {
    refreshSetupStatus();
    // If setup was already completed (e.g. migrated from SQLite) and the wizard
    // was only shown for missing credentials, go straight to the dashboard.
    if (setupStatus?.isCompleted) {
      void handleInitializationComplete();
      return;
    }
    goToStep('permissions-check');
  }, [refreshSetupStatus, goToStep, setupStatus, handleInitializationComplete]);

  // External-mode: user submitted DB connection creds via the wizard form.
  // The backend saved them to postgres-credentials.json, but the running app's
  // DbContext was registered with the (still-broken) startup connection string.
  // Container restart is required to pick up the new creds. We just refresh
  // setup status here; the form component renders the "Restart required" UI.
  const handleExternalDbFormComplete = useCallback((): void => {
    void refreshSetupStatus();
  }, [refreshSetupStatus]);

  // External-mode: user acknowledged the info screen on a container that's
  // already pointed at a working external Postgres. Continue into the rest
  // of the wizard.
  const handleExternalDbConfirmContinue = useCallback((): void => {
    if (setupStatus?.isCompleted) {
      void handleInitializationComplete();
      return;
    }
    goToStep('permissions-check');
  }, [setupStatus, handleInitializationComplete, goToStep]);

  const handlePermissionsCheckComplete = useCallback((): void => {
    goToStep('import-historical-data');
  }, [goToStep]);

  const handleImportComplete = useCallback((): void => {
    goToStep('platform-setup');
  }, [goToStep]);

  const handleSelectPlatform = useCallback(
    (platform: 'github' | 'steam' | 'epic' | 'xbox'): void => {
      switch (platform) {
        case 'github':
          setDataSourceChoice('github');
          goToStep('depot-init');
          break;
        case 'steam':
          setDataSourceChoice('steam');
          goToStep('steam-api-key');
          break;
        case 'epic':
          setDataSourceChoice('epic');
          goToStep('epic-auth');
          break;
        case 'xbox':
          setDataSourceChoice('xbox');
          goToStep('xbox-auth');
          break;
      }
    },
    [goToStep]
  );

  const handlePlatformContinue = useCallback((): void => {
    goToStep('log-processing');
  }, [goToStep]);

  const handlePlatformSkip = useCallback((): void => {
    setDataSourceChoice('skip');
    goToStep('log-processing');
  }, [goToStep]);

  const handleEpicAuthComplete = useCallback((): void => {
    setCompletedPlatforms((prev) => ({ ...prev, epic: true }));
    setDataSourceChoice(null);
    goToStep('platform-setup');
  }, [goToStep]);

  const handleEpicAuthSkip = useCallback((): void => {
    // User skipped Epic auth - return to hub without marking complete
    setDataSourceChoice(null);
    goToStep('platform-setup');
  }, [goToStep]);

  const handleXboxAuthComplete = useCallback((): void => {
    setCompletedPlatforms((prev) => ({ ...prev, xbox: true }));
    setDataSourceChoice(null);
    goToStep('platform-setup');
  }, [goToStep]);

  const handleXboxAuthSkip = useCallback((): void => {
    // User skipped Xbox auth - return to hub without marking complete
    setDataSourceChoice(null);
    goToStep('platform-setup');
  }, [goToStep]);

  const handleSteamApiKeyComplete = useCallback(async (): Promise<void> => {
    await checkPicsDataStatus();
    goToStep('steam-auth');
  }, [checkPicsDataStatus, goToStep]);

  const handleSteamAuthComplete = useCallback(
    async (usingSteam: boolean): Promise<void> => {
      setUsingSteamAuth(usingSteam);
      await checkPicsDataStatus();
      goToStep('depot-init');
    },
    [checkPicsDataStatus, goToStep]
  );

  const handleDepotInitComplete = useCallback((): void => {
    if (dataSourceChoice === 'github') {
      setCompletedPlatforms((prev) => ({ ...prev, steam: 'github' }));
      setDataSourceChoice(null);
      goToStep('platform-setup');
    } else {
      // Steam PICS path - depot init done, go to log processing
      setCompletedPlatforms((prev) => ({ ...prev, steam: 'steam' }));
      goToStep('log-processing');
    }
  }, [dataSourceChoice, goToStep]);

  const handleDepotInitGenerateOwn = useCallback((): void => {
    goToStep('pics-progress');
  }, [goToStep]);

  const handleDepotInitContinue = useCallback((): void => {
    goToStep('pics-progress');
  }, [goToStep]);

  const handlePicsProgressComplete = useCallback((): void => {
    setCompletedPlatforms((prev) => ({ ...prev, steam: 'steam' }));
    setDataSourceChoice(null);
    goToStep('platform-setup');
  }, [goToStep]);

  const handlePicsProgressCancel = useCallback((): void => {
    setDataSourceChoice(null);
    goToStep('platform-setup');
  }, [goToStep]);

  const handleLogProcessingComplete = useCallback(async (): Promise<void> => {
    // Depot mappings are already applied during step 4 (GitHub/Steam download)
    // and inline by the Rust processor during log processing - no separate step needed
    const completed = await markSetupCompleted();
    if (!completed) return;
    await handleInitializationComplete();
  }, [markSetupCompleted, handleInitializationComplete]);

  const handleLogProcessingSkip = useCallback(async (): Promise<void> => {
    const completed = await markSetupCompleted();
    if (!completed) return;
    await handleInitializationComplete();
  }, [markSetupCompleted, handleInitializationComplete]);

  const handleBackToSteamAuth = useCallback((): void => {
    setUsingSteamAuth(false);
    goToStep('steam-auth');
  }, [goToStep]);

  const handleGoBack = useCallback((): void => {
    switch (currentStep) {
      case 'permissions-check': {
        // Intentionally bypass transition guards so "Back" does not bounce forward.
        if (setupStatus && !setupStatus.needsPostgresCredentials) {
          setCurrentStep('external-db-confirm');
        } else if (setupStatus?.mode === 'external') {
          setCurrentStep('external-db-form');
        } else {
          setCurrentStep('database-setup');
        }
        break;
      }
      case 'import-historical-data':
        goToStep('permissions-check');
        break;
      case 'platform-setup':
        goToStep('import-historical-data');
        break;
      case 'steam-api-key':
        goToStep('platform-setup');
        break;
      case 'steam-auth':
        goToStep('steam-api-key');
        break;
      case 'epic-auth':
        goToStep('platform-setup');
        break;
      case 'xbox-auth':
        goToStep('platform-setup');
        break;
      case 'depot-init':
        if (dataSourceChoice === 'steam') {
          goToStep('steam-auth');
        } else {
          goToStep('platform-setup');
        }
        break;
      case 'pics-progress':
        goToStep('depot-init');
        break;
      case 'log-processing':
        goToStep('platform-setup');
        break;
      default:
        break;
    }
  }, [currentStep, dataSourceChoice, goToStep, setupStatus]);

  // --- Computed ---
  // When setup was already completed (e.g. SQLite migration) and only the credentials
  // step is needed, show "1 of 1" instead of "1 of 5". The account step on an installation
  // that upgraded into needing one is the same shape: one step, not a position in the first-run
  // flow it finished long ago.
  const credentialsOnly = setupStatus?.isCompleted && setupStatus.needsPostgresCredentials;
  const stepInfo = adminAccountRequired
    ? { number: 1, total: 1, title: buildStepInfoMap(t, dataSourceChoice)['admin-account'].title }
    : credentialsOnly
      ? {
          number: 1,
          total: 1,
          title: buildStepInfoMap(t, dataSourceChoice)['database-setup'].title
        }
      : buildStepInfoMap(t, dataSourceChoice)[currentStep];

  return {
    currentStep,
    stepInfo,
    dataSourceChoice,
    completedPlatforms,

    isCheckingAuth: isCheckingAuth || setupStatusLoading,
    picsData,
    usingSteamAuth,
    backButtonDisabled,
    setBackButtonDisabled,
    syncError,

    handleGoBack,
    handleDatabaseSetupComplete,
    handleExternalDbFormComplete,
    handleExternalDbConfirmContinue,
    handlePermissionsCheckComplete,
    handleImportComplete,
    handleSelectPlatform,
    handlePlatformContinue,
    handlePlatformSkip,
    handleEpicAuthComplete,
    handleEpicAuthSkip,
    handleXboxAuthComplete,
    handleXboxAuthSkip,
    handleSteamApiKeyComplete,
    handleSteamAuthComplete,
    handleDepotInitComplete,
    handleDepotInitGenerateOwn,
    handleDepotInitContinue,
    handlePicsProgressComplete,
    handlePicsProgressCancel,
    handleLogProcessingComplete,
    handleLogProcessingSkip,
    handleBackToSteamAuth
  };
}
