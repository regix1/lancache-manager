import { useState, useEffect, useCallback, useRef } from 'react';
import { useTranslation } from 'react-i18next';
import ApiService from '@services/api.service';
import { useSetupStatus } from '@contexts/useSetupStatus';
import { useAuth } from '@contexts/useAuth';
import { isAdminAccountRequired } from '@utils/adminAccountSetup';
import { failedAttempt, type FailureAttempt } from '@utils/failureAttempt';
import { storage } from '@utils/storage';
import { isUnansweredError } from '@utils/error';
import { useErrorHandler } from './useErrorHandler';
import type { SetupStatus, WizardStateUpdate } from '@contexts/SetupStatusContext.types';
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

/** The platforms finished on this page together with those another window finished. */
function joinPlatforms(own: CompletedPlatforms, theirs: CompletedPlatforms): CompletedPlatforms {
  return {
    steam: own.steam ?? theirs.steam,
    epic: own.epic || theirs.epic,
    xbox: own.xbox || theirs.xbox
  };
}

type SetupField = keyof WizardStateUpdate;
type SetupValues = Required<WizardStateUpdate>;

/** The stored setup fields as the page would send them, so both sides compare. The answer leaves empty ones out. */
function storedSetupValues(stored: Pick<SetupStatus, SetupField>): SetupValues {
  return {
    currentSetupStep: stored.currentSetupStep ?? null,
    dataSourceChoice: stored.dataSourceChoice ?? null,
    completedPlatforms: JSON.stringify(parseCompletedPlatforms(stored.completedPlatforms))
  };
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

  // True once the first read of the stored setup state has ended; nothing is saved before it.
  const [hydrated, setHydrated] = useState(false);

  // The fields the person changed. The first read can answer after that and must leave them alone,
  // and a field nobody changed holds what the server gave, so it is never saved.
  const touchedRef = useRef(new Set<SetupField>());

  // The value each field was last sent with, or read with at the start. Every render of the setup
  // provider runs the save effects again, and a save that is out or that failed must not be sent
  // again by a render.
  const sentRef = useRef<Partial<SetupValues>>({});

  // Every value each field was sent with, so an older save knows that a newer one speaks for the field,
  // and a save of this page that landed late is told apart from one of another window.
  const sendsRef = useRef<Partial<Record<SetupField, (string | null)[]>>>({});

  // What the server held when the page opened or after the last save that worked.
  const storedRef = useRef<Partial<SetupValues>>(setupStatus ? storedSetupValues(setupStatus) : {});

  // The fields whose newest value may not be stored, each with whether it is being sent again now.
  const unsavedRef = useRef(new Map<SetupField, boolean>());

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

  // What the page holds now, for a save whose answer comes after the person went on.
  const heldValues: SetupValues = {
    currentSetupStep: currentStep,
    dataSourceChoice,
    completedPlatforms: JSON.stringify(completedPlatforms)
  };
  const heldRef = useRef(heldValues);
  heldRef.current = heldValues;

  // Set only once nothing more is sent for a save, and kept until no field is left unsaved.
  const [syncError, setSyncError] = useState<FailureAttempt | null>(null);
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

  // The person's own changes go through these three.
  const moveToStep = useCallback((step: InitStep): void => {
    touchedRef.current.add('currentSetupStep');
    setCurrentStep(step);
  }, []);

  const pickSource = useCallback((choice: DataSourceChoice): void => {
    touchedRef.current.add('dataSourceChoice');
    setDataSourceChoice(choice);
  }, []);

  const completePlatform = useCallback((completed: Partial<CompletedPlatforms>): void => {
    touchedRef.current.add('completedPlatforms');
    setCompletedPlatforms((prev) => ({ ...prev, ...completed }));
  }, []);

  const goToStep = useCallback(
    (step: InitStep): void => {
      moveToStep(transitionTo(step));
    },
    [moveToStep, transitionTo]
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
      if (isUnansweredError(error)) {
        notifyError(t('common.errors.changeNoAnswer'));
      } else {
        notifyError(t('initialization.modal.errors.markCompletedFailed'), error, {
          logLabel: 'markSetupCompleted'
        });
      }
      return false;
    }
  }, [markSetupCompletedLocally, refreshSetupStatus, notifyError, t]);

  const showSyncFailure = useCallback((): void => {
    setSyncError(failedAttempt(t('initialization.errors.syncProgressFailed')));
  }, [t]);

  const clearServerWizardState = useCallback(async (): Promise<boolean> => {
    const cleared = await updateWizardState({
      currentSetupStep: null,
      dataSourceChoice: null,
      completedPlatforms: null
    });
    if (cleared) {
      unsavedRef.current.clear();
      setSyncError(null);
    } else showSyncFailure();
    return cleared;
  }, [updateWizardState, showSyncFailure]);

  const handleInitializationComplete = useCallback(async (): Promise<void> => {
    const cleared = await clearServerWizardState();
    if (!cleared) {
      return;
    }
    onInitialized();
  }, [onInitialized, clearServerWizardState]);

  // --- Persist state changes to server ---
  // Sends what the page holds in `field`. A save that got no answer may land after a newer one, so the
  // stored state is read again then, and the page's value is sent once more when the server keeps
  // another one. A field that is still not stored waits for the next save that works. By then another
  // window may have stored its own value, so such a `late` save reads first. It leaves another window's
  // step or source there, unless the person here is in the steps of a source.
  const sendSetupField = useCallback(
    async function send(field: SetupField, late = false): Promise<void> {
      let readFirst = late;
      let sentOnceMore = false;
      for (;;) {
        const value = heldRef.current[field];
        const sent = (sendsRef.current[field] ??= []);
        if (!readFirst) {
          sentRef.current[field] = value;
          sent.push(value);
        }
        const count = sent.length;
        if (unsavedRef.current.has(field)) unsavedRef.current.set(field, true);

        const markSaved = (): void => {
          unsavedRef.current.delete(field);
          if (unsavedRef.current.size === 0) setSyncError(null);
        };
        const markStored = (): void => {
          markSaved();
          for (const [other, sending] of unsavedRef.current) if (!sending) void send(other, true);
        };
        const markUnsaved = (): void => {
          unsavedRef.current.set(field, false);
          if (sent.length === count) showSyncFailure();
        };

        if (!readFirst && (await updateWizardState({ [field]: value }))) {
          storedRef.current[field] = value;
          if (heldRef.current[field] === value) {
            markStored();
            return;
          }
          // The person went on while this save was out, and it may have landed after the newer one.
          continue;
        }

        let stored: Pick<SetupStatus, SetupField | 'isCompleted'>;
        try {
          stored = await ApiService.getSetupStatus();
        } catch {
          // The server is away. The next change is sent as always.
          markUnsaved();
          return;
        }
        // A completed setup keeps none of the fields.
        if (stored.isCompleted) {
          markSaved();
          return;
        }
        const storedValue = storedSetupValues(stored)[field];
        if (field === 'completedPlatforms') {
          // A finished platform is never taken back, so the page adds those another window finished.
          const theirs = parseCompletedPlatforms(storedValue);
          const own = parseCompletedPlatforms(heldRef.current.completedPlatforms);
          const joined = JSON.stringify(joinPlatforms(own, theirs));
          if (joined !== heldRef.current.completedPlatforms) {
            setCompletedPlatforms((prev) => joinPlatforms(prev, theirs));
            heldRef.current = { ...heldRef.current, completedPlatforms: joined };
            sentRef.current.completedPlatforms = joined;
          }
        }
        if (storedValue === heldRef.current[field]) {
          // The save landed after all, so the provider reads what it missed.
          storedRef.current[field] = storedValue;
          markStored();
          await refreshSetupStatus();
          return;
        }
        // A person in the steps of a source keeps that source and the step, and both are sent. A step
        // of another window's source is not taken over either, because it would come without its source.
        if (
          late &&
          field !== 'completedPlatforms' &&
          heldRef.current.dataSourceChoice === null &&
          (field !== 'currentSetupStep' || storedSetupValues(stored).dataSourceChoice === null) &&
          storedValue !== storedRef.current[field] &&
          !sent.includes(storedValue)
        ) {
          // The person went on while the read was out, and that newer save speaks for the field.
          if (sent.length !== count) return;
          // Another window stored this. The page shows it as its own first read would.
          touchedRef.current.delete(field);
          sentRef.current[field] = storedValue;
          storedRef.current[field] = storedValue;
          if (field === 'currentSetupStep') {
            setCurrentStep(transitionTo(normalizeServerStep(storedValue) ?? 'database-setup'));
          } else {
            setDataSourceChoice(storedValue as DataSourceChoice);
          }
          markSaved();
          await refreshSetupStatus();
          return;
        }
        if (readFirst) {
          readFirst = false;
          continue;
        }
        // A newer value the person picked meanwhile is still owed its own save.
        if (sentOnceMore && heldRef.current[field] === value) {
          markUnsaved();
          return;
        }
        sentOnceMore = true;
      }
    },
    [updateWizardState, refreshSetupStatus, showSyncFailure, transitionTo]
  );

  // Once per value: a render sends nothing again.
  const saveSetupField = useCallback(
    (field: SetupField): void => {
      if (!touchedRef.current.has(field) || sentRef.current[field] === heldRef.current[field]) {
        return;
      }
      void sendSetupField(field);
    },
    [sendSetupField]
  );

  useEffect(() => {
    if (hydrated) saveSetupField('currentSetupStep');
  }, [hydrated, currentStep, saveSetupField]);

  useEffect(() => {
    if (hydrated) saveSetupField('dataSourceChoice');
  }, [hydrated, dataSourceChoice, saveSetupField]);

  useEffect(() => {
    if (hydrated) saveSetupField('completedPlatforms');
  }, [hydrated, completedPlatforms, saveSetupField]);

  // --- Initial setup status check ---
  useEffect(() => {
    const checkSetupStatus = async (): Promise<void> => {
      try {
        // An installation reopened only to create its first account has finished setup, so the
        // completion check below would close the wizard again before it rendered. It has no wizard
        // state to resume either, and no session: PATCH /api/system/setup requires one
        // (SystemController.UpdateSetupStatus), so the sent values are primed here to keep the
        // persistence effects from retrying a write that can only 401. The step itself was already
        // chosen by resolveInitialStep.
        if (adminAccountRequired) {
          sentRef.current = {
            currentSetupStep: 'admin-account',
            dataSourceChoice: null,
            completedPlatforms: JSON.stringify(completedPlatforms)
          };
          setHydrated(true);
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

        sentRef.current = storedSetupValues(setupData);
        storedRef.current = storedSetupValues(setupData);
        setHydrated(true);

        const serverStep = normalizeServerStep(setupData.currentSetupStep);
        if (serverStep && serverStep !== 'database-setup') {
          const serverChoice = setupData.dataSourceChoice;
          if (serverChoice && !touchedRef.current.has('dataSourceChoice')) {
            setDataSourceChoice(serverChoice as DataSourceChoice);
          }

          const serverCompleted = setupData.completedPlatforms;
          if (serverCompleted && !touchedRef.current.has('completedPlatforms')) {
            setCompletedPlatforms(parseCompletedPlatforms(serverCompleted));
          }

          if (
            serverStep === 'depot-init' ||
            serverStep === 'pics-progress' ||
            serverStep === 'log-processing'
          ) {
            await checkPicsDataStatus();
          }
          if (!touchedRef.current.has('currentSetupStep')) {
            setCurrentStep(transitionTo(serverStep));
          }
          return;
        }

        // No stored step - start at the first required wizard step.
        await checkPicsDataStatus();
        if (!touchedRef.current.has('currentSetupStep')) {
          setCurrentStep(transitionTo('database-setup'));
        }
      } catch (error: unknown) {
        // The startup read answered moments ago and already chose this step, so a failed re-read
        // keeps it; the PICS status still loads for a resumed depot or PICS step.
        notifyError(t('initialization.modal.errors.setupStatusCheckFailed'), error, {
          silent: true,
          logLabel: 'checkSetupStatus'
        });
        setHydrated(true);
        await checkPicsDataStatus();
      } finally {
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
          pickSource('github');
          goToStep('depot-init');
          break;
        case 'steam':
          pickSource('steam');
          goToStep('steam-api-key');
          break;
        case 'epic':
          pickSource('epic');
          goToStep('epic-auth');
          break;
        case 'xbox':
          pickSource('xbox');
          goToStep('xbox-auth');
          break;
      }
    },
    [pickSource, goToStep]
  );

  const handlePlatformContinue = useCallback((): void => {
    goToStep('log-processing');
  }, [goToStep]);

  const handlePlatformSkip = useCallback((): void => {
    pickSource('skip');
    goToStep('log-processing');
  }, [pickSource, goToStep]);

  const handleEpicAuthComplete = useCallback((): void => {
    completePlatform({ epic: true });
    pickSource(null);
    goToStep('platform-setup');
  }, [completePlatform, pickSource, goToStep]);

  const handleEpicAuthSkip = useCallback((): void => {
    // User skipped Epic auth - return to hub without marking complete
    pickSource(null);
    goToStep('platform-setup');
  }, [pickSource, goToStep]);

  const handleXboxAuthComplete = useCallback((): void => {
    completePlatform({ xbox: true });
    pickSource(null);
    goToStep('platform-setup');
  }, [completePlatform, pickSource, goToStep]);

  const handleXboxAuthSkip = useCallback((): void => {
    // User skipped Xbox auth - return to hub without marking complete
    pickSource(null);
    goToStep('platform-setup');
  }, [pickSource, goToStep]);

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
      completePlatform({ steam: 'github' });
      pickSource(null);
      goToStep('platform-setup');
    } else {
      // Steam PICS path - depot init done, go to log processing
      completePlatform({ steam: 'steam' });
      goToStep('log-processing');
    }
  }, [dataSourceChoice, completePlatform, pickSource, goToStep]);

  const handleDepotInitGenerateOwn = useCallback((): void => {
    goToStep('pics-progress');
  }, [goToStep]);

  const handleDepotInitContinue = useCallback((): void => {
    goToStep('pics-progress');
  }, [goToStep]);

  const handlePicsProgressComplete = useCallback((): void => {
    completePlatform({ steam: 'steam' });
    pickSource(null);
    goToStep('platform-setup');
  }, [completePlatform, pickSource, goToStep]);

  const handlePicsProgressCancel = useCallback((): void => {
    pickSource(null);
    goToStep('platform-setup');
  }, [pickSource, goToStep]);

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
          moveToStep('external-db-confirm');
        } else if (setupStatus?.mode === 'external') {
          moveToStep('external-db-form');
        } else {
          moveToStep('database-setup');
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
  }, [currentStep, dataSourceChoice, goToStep, moveToStep, setupStatus]);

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
