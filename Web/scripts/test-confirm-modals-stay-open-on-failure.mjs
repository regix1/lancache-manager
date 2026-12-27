import assert from 'node:assert/strict';
import test, { mock } from 'node:test';
import React from 'react';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, errorAlertsIn, inert, textsIn, withStubs } from './component-tree.mjs';
import { changeFailure, failedAttempt, failedWith, isUnansweredError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { cachedCorruptionScan } from './removal-managers.mjs';
import { compileTree, make } from './transpile-module.mjs';

/**
 * Every confirmation dialog across the management sections (`Web/src/App.tsx` intentionally left
 * out) stays open with its busy state and non-self-disabling confirm button while its request runs,
 * also past every timer the page armed when the answer is slow,
 * shows a keyed inline error `Alert` inside the open dialog when the request fails without raising
 * an outside error notification, and closes only once the request succeeds while holding its
 * subject for the exit fade.
 */

const CORRUPTION_MANAGER = 'src/components/features/management/cache/CorruptionManager.tsx';
const CACHE_MANAGER = 'src/components/features/management/cache/CacheManager.tsx';
const LOG_REMOVAL = 'src/components/features/management/log-processing/LogRemovalManager.tsx';
const TABLES_SECTION = 'src/components/features/management/sections/DataSection.tsx';
const SCHEDULE_DETAIL =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx';
const STORAGE_SECTION = 'src/components/features/management/sections/StorageSection.tsx';

const HELD_VALUE = 'src/hooks/useHeldValue.ts';
const SELECTION_SET = 'src/hooks/useSelectionSet.ts';
const OPTIMISTIC_PENDING = 'src/hooks/useOptimisticPending.ts';
const MANAGER_LOADING = 'src/hooks/useManagerLoading.ts';

const { projectCorruptionCounts } = await import(
  await compileTree('../src/components/features/management/cache/corruptionCountProjection.ts')
);
const corruptionValidation = await import(
  await compileTree('../src/components/features/management/cache/corruptionContractValidation.ts')
);

const t = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);
const SLOW_ANSWER_MS = 60_000;

const sharedHooksOn = (hooks) => ({
  React: { ...React, ...hooks },
  ...hooks,
  changeFailure,
  failedAttempt,
  failedWith,
  useHeldValue: make(HELD_VALUE, 'useHeldValue', hooks),
  useSelectionSet: make(SELECTION_SET, 'useSelectionSet', hooks),
  useOptimisticPending: make(OPTIMISTIC_PENDING, 'useOptimisticPending', hooks),
  useManagerLoading: make(MANAGER_LOADING, 'useManagerLoading', hooks),
  useTranslation: () => ({ t }),
  getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
  getChangeErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
  isUnansweredError,
  isAbortError: (error) => error?.name === 'AbortError',
  formatCount: String,
  formatServiceLabel: (service) => service,
  AccordionSection: inert('AccordionSection'),
  TabPanel: inert('TabPanel'),
  CustomScrollbar: inert('CustomScrollbar'),
  DiskObjectActionGate: inert('DiskObjectActionGate'),
  DisabledActionGate: inert('DisabledActionGate'),
  NginxReopenActionGate: inert('NginxReopenActionGate'),
  DatasourceListItem: inert('DatasourceListItem'),
  SectionHeaderActions: inert('SectionHeaderActions'),
  HighlightGlow: inert('HighlightGlow'),
  SectionActionsMenu: inert('SectionActionsMenu'),
  RowActionsMenu: inert('RowActionsMenu')
});

const verifyDialogLifecycle = async ({
  label,
  draw,
  findModal,
  holdNextCall,
  outsideErrors,
  successAnswer,
  subjectCheck
}) => {
  const openedModal = findModal(draw());
  assert.equal(openedModal?.props.opened, true, `${label}: dialog must open before confirm`);

  const firstCall = holdNextCall();
  const firstConfirm = Promise.resolve(openedModal.props.onConfirm());
  await turns(1);

  const inFlight = findModal(draw());
  if (!inFlight?.props.opened) {
    firstCall.reject(new Error('errors.dialog.refused'));
    await quietConsole(() => firstConfirm);
    await turns(2);
    return `${label}: dialog closed before its request settled`;
  }
  if (!(inFlight.props.loading || inFlight.props.confirmBusy)) {
    firstCall.reject(new Error('errors.dialog.refused'));
    await quietConsole(() => firstConfirm);
    await turns(2);
    return `${label}: dialog did not mark loading/confirmBusy while in flight`;
  }
  if (inFlight.props.confirmDisabled) {
    firstCall.reject(new Error('errors.dialog.refused'));
    await quietConsole(() => firstConfirm);
    await turns(2);
    return `${label}: confirmDisabled turned true from the dialog's own busy state`;
  }

  // A slow answer: every timer the page armed fires while the request is still out.
  mock.timers.tick(SLOW_ANSWER_MS);
  await turns(1);
  const stillInFlight = findModal(draw());
  if (
    !stillInFlight?.props.opened ||
    !(stillInFlight.props.loading || stillInFlight.props.confirmBusy)
  ) {
    firstCall.reject(new Error('errors.dialog.refused'));
    await quietConsole(() => firstConfirm);
    await turns(2);
    return `${label}: dialog dropped its busy state while its request was still out`;
  }

  firstCall.reject(new Error('errors.dialog.refused'));
  await quietConsole(() => firstConfirm);
  await turns(3);

  const afterFailure = findModal(draw());
  if (!afterFailure?.props.opened) {
    return `${label}: dialog closed when its request failed`;
  }
  if (outsideErrors.length > 0) {
    return `${label}: open dialog sent its failure to an external error handler`;
  }
  const firstAlerts = errorAlertsIn(afterFailure.props.children);
  if (
    firstAlerts.length !== 1 ||
    !textsIn(firstAlerts[0]).join(' ').includes('errors.dialog.refused') ||
    firstAlerts[0].key == null
  ) {
    return `${label}: failed dialog did not render a keyed error Alert with the refusal`;
  }

  const secondCall = holdNextCall();
  const secondConfirm = Promise.resolve(afterFailure.props.onConfirm());
  secondCall.reject(new Error('errors.dialog.refused'));
  await quietConsole(() => secondConfirm);
  await turns(3);

  const afterRepeatFailure = findModal(draw());
  const secondAlerts = errorAlertsIn(afterRepeatFailure.props.children);
  if (secondAlerts.length !== 1 || secondAlerts[0].key === firstAlerts[0].key) {
    return `${label}: repeating the same failure did not advance the error Alert key`;
  }

  const thirdCall = holdNextCall();
  const thirdConfirm = Promise.resolve(afterRepeatFailure.props.onConfirm());
  thirdCall.resolve(successAnswer);
  await thirdConfirm;
  await turns(3);

  const afterSuccess = findModal(draw());
  if (afterSuccess?.props.opened !== false) {
    return `${label}: dialog did not close once its request succeeded`;
  }
  if (subjectCheck && !subjectCheck(afterSuccess)) {
    return `${label}: closing dialog lost its held subject during the exit fade`;
  }
  return null;
};

/** Closes the dialog while its request is out, fails that request and returns the page's notice. */
const failAfterClose =
  (failure) =>
  async ({ draw, findModal, holdNextCall, outsideErrors }) => {
    const request = holdNextCall();
    const confirm = Promise.resolve(findModal(draw()).props.onConfirm());
    await turns(1);
    findModal(draw()).props.onClose();
    assert.equal(findModal(draw()).props.opened, false, 'the dialog did not close');
    request.reject(failure);
    await quietConsole(() => confirm);
    await turns(3);
    return outsideErrors;
  };

const runCorruptionFlow = async (mode, verify = verifyDialogLifecycle) => {
  const { hooks, draw, unmount } = hookStore();
  const outsideErrors = [];
  let heldCall = null;
  const holdNextCall = () => {
    heldCall = deferred();
    return heldCall;
  };

  const Manager = make(
    CORRUPTION_MANAGER,
    'CorruptionManager',
    withStubs(CORRUPTION_MANAGER, {
      ...sharedHooksOn(hooks),
      ...corruptionValidation,
      projectCorruptionCounts,
      rowToggleHandlers: () => ({}),
      getNginxReopenGate: () => ({ available: true, reason: '' }),
      useAuth: () => ({ sessionId: 'session-1' }),
      sessionStore: { getItem: () => 'session-1', setItem: () => undefined },
      useNotifications: () => ({
        runs: [],
        addNotification: () => undefined,
        isAnyRemovalRunning: false
      }),
      useErrorHandler: () => ({ notifyError: (...args) => outsideErrors.push(args) }),
      useNotifySuccess: () => ({ notifySuccess: () => undefined }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useConfig: () => ({
        config: {
          dataSources: [{ name: 'alpha', cachePath: '/cache', logsPath: '/logs', enabled: true }]
        }
      }),
      useDirectoryPermissionsContext: () => ({
        logsReadOnly: false,
        cacheReadOnly: false,
        logsExist: true,
        cacheExist: true,
        checkingPermissions: false
      }),
      useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
      useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
      useOperationBusy: () => false,
      useFormattedDateTime: () => '2026-11-28',
      useReconnectRefetch: () => undefined,
      useRepairEnd: () => undefined,
      useAccordionGroupItem: () => undefined,
      useSectionExpanded: () => [true, () => undefined],
      ApiService: {
        getCachedCorruptionDetection: async () => cachedCorruptionScan,
        removeAllCorruptedChunks: () => heldCall.promise,
        removeCorruptedChunks: () => heldCall.promise,
        getFetchOptions: () => ({})
      }
    })
  );

  const render = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  try {
    render();
    await turns(4);
    const tree = render();

    if (mode === 'all') {
      const items = elementsIn(tree, () => undefined).filter(
        (el) => el.type?.name === 'ActionMenuDangerItem'
      );
      items[1].props.onClick();
      return await verify({
        label: 'CorruptionManager remove all',
        draw: render,
        findModal: (root) =>
          elementsIn(root).find(
            (el) =>
              el.type?.name === 'ConfirmationModal' && String(el.props.title).includes('removeAll')
          ),
        holdNextCall,
        outsideErrors,
        successAnswer: { started: true, operationId: 'op-all' }
      });
    }

    if (mode === 'selected') {
      const checkboxes = elementsIn(tree, () => undefined).filter(
        (el) => el.type?.name === 'Checkbox'
      );
      checkboxes[1].props.onChange();
      const withSelected = render();
      const items = elementsIn(withSelected, () => undefined).filter(
        (el) => el.type?.name === 'ActionMenuDangerItem'
      );
      items[0].props.onClick();
      return await verify({
        label: 'CorruptionManager remove selected',
        draw: render,
        findModal: (root) =>
          elementsIn(root).find(
            (el) =>
              el.type?.name === 'ConfirmationModal' &&
              String(el.props.title).includes('removeSelected')
          ),
        holdNextCall,
        outsideErrors,
        successAnswer: { started: true, operationId: 'op-selected' }
      });
    }

    const rowButtons = elementsIn(tree).filter(
      (el) => el.type?.name === 'Button' && el.props.color === 'destructive'
    );
    rowButtons[0].props.onClick();
    return await verify({
      label: 'CorruptionManager service removal',
      draw: render,
      findModal: (root) =>
        elementsIn(root).find(
          (el) =>
            el.type?.name === 'ConfirmationModal' &&
            String(el.props.title).includes('repeatedMissTitle')
        ),
      holdNextCall,
      outsideErrors,
      successAnswer: {},
      subjectCheck: (modal) => textsIn(modal.props.children).join(' ').includes('steam')
    });
  } finally {
    unmount();
  }
};

const runCacheManagerFlow = async () => {
  const { hooks, draw, unmount } = hookStore();
  const outsideErrors = [];
  let heldCall = null;
  const holdNextCall = () => {
    heldCall = deferred();
    return heldCall;
  };

  const Manager = make(
    CACHE_MANAGER,
    'CacheManager',
    withStubs(CACHE_MANAGER, {
      ...sharedHooksOn(hooks),
      isCardDiskActionBlocked: () => false,
      useDirectoryPermissionsContext: () => ({
        cacheReadOnly: false,
        logsReadOnly: false,
        cacheExist: true,
        logsExist: true,
        checkingPermissions: false
      }),
      useSignalR: () => ({ isConnected: true, on: () => undefined, off: () => undefined }),
      useConfig: () => ({
        config: {
          cacheDeleteMode: 'preserve',
          dataSources: [{ name: 'alpha', cachePath: '/cache', logsPath: '/logs', enabled: true }]
        },
        updateConfig: () => undefined
      }),
      useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
      useCacheSize: () => ({
        cacheSize: null,
        isLoading: false,
        hasFetched: true,
        error: null,
        denialReason: null,
        fetchCacheSize: () => Promise.resolve()
      }),
      useStats: () => ({ cacheInfo: null, refreshStats: () => Promise.resolve() }),
      useNotifications: () => ({ isAnyRemovalRunning: false, runs: [] }),
      useOperationBusy: () => false,
      useReconnectRefetch: () => undefined,
      useAccordionGroupItem: () => undefined,
      useSectionExpanded: () => [true, () => undefined],
      ApiService: {
        isRsyncAvailable: async () => ({ available: false }),
        clearDatasourceCache: () => heldCall.promise,
        clearAllCache: () => heldCall.promise
      }
    })
  );

  const render = () =>
    draw(() =>
      Manager({
        isAdmin: true,
        authMode: 'authenticated',
        mockMode: false,
        onError: (...args) => outsideErrors.push(args),
        onSuccess: () => undefined
      })
    );

  try {
    const tree = render();
    const clearButton = elementsIn(tree).find(
      (el) => el.type?.name === 'Button' && el.props.color === 'destructive'
    );
    clearButton.props.onClick({ stopPropagation: () => undefined });
    return await verifyDialogLifecycle({
      label: 'CacheManager clear cache',
      draw: render,
      findModal: (root) => elementsIn(root).find((el) => el.type?.name === 'ConfirmationModal'),
      holdNextCall,
      outsideErrors,
      successAnswer: {},
      subjectCheck: (modal) => String(modal.props.title).includes('alpha')
    });
  } finally {
    unmount();
  }
};

const runLogRemovalFlow = async (verify = verifyDialogLifecycle) => {
  const { hooks, draw, unmount } = hookStore();
  const outsideErrors = [];
  let heldCall = null;
  const holdNextCall = () => {
    heldCall = deferred();
    return heldCall;
  };

  const Manager = make(
    LOG_REMOVAL,
    'LogRemovalManager',
    withStubs(LOG_REMOVAL, {
      ...sharedHooksOn(hooks),
      REMOVAL_TYPES: [],
      NOTIFICATION_TITLE_KEYS: {},
      getNginxReopenGate: () => ({ available: true, reason: '' }),
      useNotifications: () => ({ runs: [], isAnyRemovalRunning: false }),
      useBulkRemoval: () => ({
        runLogRemoval: async () => undefined,
        isLogRemovalRunning: false
      }),
      useConfig: () => ({
        config: {
          dataSources: [{ name: 'alpha', cachePath: '/cache', logsPath: '/logs', enabled: true }]
        }
      }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useOperationBusy: () => false,
      useReconnectRefetch: () => undefined,
      useAccordionGroupItem: () => undefined,
      useSectionExpanded: () => [true, () => undefined],
      useDirectoryPermissionsContext: () => ({
        logsReadOnly: false,
        cacheReadOnly: false,
        logsExist: true,
        cacheExist: true,
        checkingPermissions: false
      }),
      ApiService: {
        getServiceLogCountsByDatasource: async () => [
          {
            datasource: 'alpha',
            enabled: true,
            logsWritable: true,
            serviceCounts: { steam: 12 },
            unreadableLogs: []
          }
        ],
        removeServiceFromDatasourceLogs: () => heldCall.promise
      }
    })
  );

  const render = () =>
    draw(() =>
      Manager({
        authMode: 'authenticated',
        mockMode: false,
        onError: (...args) => outsideErrors.push(args)
      })
    );

  try {
    render();
    await turns(4);
    const tree = render();
    const serviceRow = elementsIn(tree).find((el) => el.type?.name === 'ServiceRow');
    serviceRow.props.onClick();
    return await verify({
      label: 'LogRemovalManager service log removal',
      draw: render,
      findModal: (root) =>
        elementsIn(root).find(
          (el) =>
            el.type?.name === 'ConfirmationModal' &&
            String(el.props.title).includes('removeServiceLogs')
        ),
      holdNextCall,
      outsideErrors,
      successAnswer: { operationId: 'op-log', status: 'running' },
      subjectCheck: (modal) => textsIn(modal.props.children).join(' ').includes('steam')
    });
  } finally {
    unmount();
  }
};

const runTablesClearFlow = async () => {
  const { hooks, draw, unmount } = hookStore();
  const outsideErrors = [];
  const sent = [];
  let heldCall = null;
  const holdNextCall = () => {
    heldCall = deferred();
    return heldCall;
  };

  const Section = make(
    TABLES_SECTION,
    'DataSection',
    withStubs(TABLES_SECTION, {
      ...sharedHooksOn(hooks),
      APP_EVENTS: { NAVIGATE_TO_TAB: 'navigate-to-tab' },
      useAccordionGroupItem: () => undefined,
      ApiService: {
        resetSelectedTables: (tables) => {
          sent.push(tables);
          return heldCall.promise;
        }
      }
    })
  );

  const render = () =>
    draw(() =>
      Section({
        isAdmin: true,
        authMode: 'authenticated',
        mockMode: false,
        onError: (...args) => outsideErrors.push(args),
        onSuccess: () => undefined,
        onDataRefresh: () => undefined
      })
    );

  try {
    const initial = render();
    const checkboxes = elementsIn(initial).filter((el) => el.type?.name === 'Checkbox');
    checkboxes[1].props.onChange();
    const withSelection = render();
    const clearButton = elementsIn(withSelection).find(
      (el) => el.type?.name === 'Button' && el.props.color === 'destructive'
    );
    clearButton.props.onClick();
    return await verifyDialogLifecycle({
      label: 'DataSection clear selected tables',
      draw: render,
      findModal: (root) => elementsIn(root).find((el) => el.type?.name === 'ConfirmationModal'),
      holdNextCall,
      outsideErrors,
      successAnswer: { status: 'started' },
      subjectCheck: (modal) => {
        const pair = ['LogEntries', 'Downloads'];
        assert.deepEqual(sent, [pair, pair, pair]);
        return (
          modal.props.confirmLabel.includes('{"count":2}') &&
          textsIn(modal.props.children).includes('management.sections.data.tables.logEntries.label')
        );
      }
    });
  } finally {
    unmount();
  }
};

const runScheduleDetailFlow = async () => {
  const { hooks, draw, unmount } = hookStore();
  const outsideErrors = [];
  let heldCall = null;
  const holdNextCall = () => {
    heldCall = deferred();
    return heldCall;
  };
  const noopIcon = () => null;

  const Detail = make(
    SCHEDULE_DETAIL,
    'ScheduledPrefillScheduleDetail',
    withStubs(SCHEDULE_DETAIL, {
      ...sharedHooksOn(hooks),
      SCHEDULED_PREFILL_BUTTON_SIZE: 'xs',
      SCHEDULED_PREFILL_SERVICE_RUN_ORDER: ['steam'],
      SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY: { Steam: 'steam' },
      SCHEDULED_PREFILL_PLATFORM_UI: {
        steam: { icon: noopIcon, rowClassName: '' }
      },
      MODAL_EXIT_MS: 180,
      useExitPresence: (open) => ({ present: open }),
      getPersistentServiceId: () => 'Steam',
      getScheduledPrefillServiceStatus: () => ({
        container: 'running',
        account: 'loggedIn',
        next: 'manage'
      }),
      getScheduledPrefillStatusFact: () => ({ busy: false, tone: 'success', label: 'ok' }),
      getPersistentLoginFailure: () => undefined,
      getPersistentLoginState: () => ({ authenticated: true }),
      usePersistentLoginStoreState: () => ({}),
      useScheduledPrefillContainers: () => ({
        containersByServiceKey: new Map([
          ['steam', { isRunning: true, isAuthenticated: true, authExpiresAtUtc: null }]
        ]),
        persistentContainers: [],
        persistentError: null,
        actions: {},
        errorActions: {},
        errors: {},
        authenticatingServiceKeys: [],
        persistentLoginTarget: null,
        loadPersistentContainers: () => Promise.resolve(),
        handleStartPersistent: () => Promise.resolve(),
        handleLogoutPersistent: () => Promise.resolve(),
        handleDismissPersistentLogin: () => undefined,
        handlePersistentLogin: () => Promise.resolve()
      }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useErrorHandler: () => ({ notifyError: (...args) => outsideErrors.push(args) }),
      useFormattedDateTime: () => '2026-11-28',
      useReconnectRefetch: () => undefined,
      formatIntervalLabel: () => '6h',
      formatLastRun: () => 'never',
      getScheduleIntervalOptions: () => [],
      uniqueScheduleName: (name) => name,
      createUuid: () => 'uuid-1',
      ApiService: {
        getScheduledPrefillConfig: async () => ({
          steam: {
            schedules: [
              {
                id: 'sched-1',
                name: 'Nightly',
                enabled: true,
                intervalHours: 6,
                customSchedule: null
              }
            ]
          }
        }),
        getScheduledPrefillSchedule: async () => [
          {
            serviceId: 'Steam',
            scheduleId: 'sched-1',
            name: 'Nightly',
            enabled: true,
            intervalHours: 6,
            customSchedule: null,
            nextRunUtc: null,
            lastRunUtc: null,
            isRunning: false
          }
        ],
        deleteScheduledPrefillSchedule: () => heldCall.promise
      }
    })
  );

  const render = () =>
    draw(() =>
      Detail({
        disabled: false,
        dimmed: false,
        onRunNow: () => undefined,
        runNowLoading: false,
        runNowDisabled: false,
        onRunService: () => undefined,
        isRunServicePending: () => false,
        runServiceDisabled: false
      })
    );

  try {
    render();
    await turns(4);
    const tree = render();
    const scheduleRow = elementsIn(tree).find(
      (el) => el.type?.name === 'ScheduledPrefillServiceScheduleRow'
    );
    scheduleRow.props.onDelete('steam', 'sched-1');
    return await verifyDialogLifecycle({
      label: 'ScheduledPrefillScheduleDetail delete schedule',
      draw: render,
      findModal: (root) => elementsIn(root).find((el) => el.type?.name === 'ConfirmationModal'),
      holdNextCall,
      outsideErrors,
      successAnswer: {},
      subjectCheck: (modal) => String(modal.props.title).includes('Nightly')
    });
  } finally {
    unmount();
  }
};

const runStorageEvictionFlow = async () => {
  const { hooks, draw, unmount } = hookStore({ effects: false });
  const outsideErrors = [];
  let heldCall = null;
  const holdNextCall = () => {
    heldCall = deferred();
    return heldCall;
  };

  const Content = make(
    STORAGE_SECTION,
    'StorageSectionContent',
    withStubs(STORAGE_SECTION, {
      ...sharedHooksOn(hooks),
      EVICTION_SETTINGS_CHANGED_EVENT: 'eviction-settings-changed',
      MANAGEMENT_STORAGE_KEYS: {},
      CACHED_DETECTION_RELOAD_DELAY_MS: 0,
      FAILED_TO_REMOVE_GAME_I18N_KEY: 'errors.remove',
      getEvictedGames: () => [],
      getEvictedServices: () => [],
      getNginxReopenGate: () => ({ available: true, reason: '' }),
      getNginxReopenGateForEntities: () => ({ available: true, reason: '' }),
      isCardDiskActionBlocked: () => false,
      resolveCardNotice: () => null,
      useDirectoryPermissionsContext: () => ({
        logsReadOnly: false,
        cacheReadOnly: false,
        logsExist: true,
        cacheExist: true,
        checkingPermissions: false,
        reload: () => Promise.resolve()
      }),
      useConfig: () => ({
        config: {
          dataSources: [{ name: 'alpha', cachePath: '/cache', logsPath: '/logs', enabled: true }]
        }
      }),
      useEvictionMode: () => ({
        mode: 'show',
        loading: false,
        error: null,
        reload: () => Promise.resolve(),
        requestRef: { current: 0 }
      }),
      useNotifications: () => ({ addNotification: () => undefined, runs: [] }),
      useErrorHandler: () => ({ notifyError: (...args) => outsideErrors.push(args) }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useOperationBusy: () => false,
      useCacheRemovalActive: () => false,
      useReconnectRefetch: () => undefined,
      useRepairEnd: () => undefined,
      useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
      useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
      useBulkRemoval: () => ({
        runEvictedRemoval: async () => undefined,
        isEvictedRemovalRunning: false
      }),
      useCompletedRemovalPruning: () => undefined,
      useScheduledRemovalRefresh: () => undefined,
      useTimeoutCallback: () => [() => undefined, () => undefined],
      useAccordionGroupItem: () => undefined,
      useSectionExpanded: () => [true, () => undefined],
      window: { dispatchEvent: () => true },
      CustomEvent: class {
        constructor(type, init) {
          this.type = type;
          this.detail = init?.detail;
        }
      },
      ApiService: {
        updateEvictionSettings: () => heldCall.promise
      }
    })
  );

  const render = () =>
    draw(() =>
      Content({
        isAdmin: true,
        authMode: 'authenticated',
        mockMode: false,
        gameCacheRefreshKey: 0,
        onError: (...args) => outsideErrors.push(args),
        onSuccess: () => undefined,
        onDataRefresh: () => undefined
      })
    );

  try {
    const initial = render();
    const removeRadio = elementsIn(initial).find(
      (el) => el.type === 'input' && el.props.type === 'radio' && el.props.value === 'remove'
    );
    removeRadio.props.onChange();
    const dirty = render();
    const saveButton = elementsIn(dirty).find(
      (el) => el.type?.name === 'Button' && String(el.props.children).includes('saveChanges')
    );
    await saveButton.props.onClick();
    return await verifyDialogLifecycle({
      label: 'StorageSection eviction remove confirmation',
      draw: render,
      findModal: (root) =>
        elementsIn(root).find(
          (el) =>
            el.type?.name === 'ConfirmationModal' &&
            String(el.props.title).includes('evictionRemoveConfirmTitle')
        ),
      holdNextCall,
      outsideErrors,
      successAnswer: { evictedDataMode: 'remove' }
    });
  } finally {
    unmount();
  }
};

test('all 8 management ConfirmationModal flows stay open with loading and inline error Alerts until their request succeeds', async () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const results = [
      await runCorruptionFlow('all'),
      await runCorruptionFlow('selected'),
      await runCorruptionFlow('service'),
      await runCacheManagerFlow(),
      await runLogRemovalFlow(),
      await runTablesClearFlow(),
      await runScheduleDetailFlow(),
      await runStorageEvictionFlow()
    ].filter((failure) => failure !== null);

    assert.deepEqual(results, []);
  } finally {
    mock.timers.reset();
  }
});

// `name` is the title the dialog had: without an answer the notice names the removal by it, as
// nobody knows whether it failed.
for (const [removal, run, name, title] of [
  [
    'a corruption removal (service)',
    (verify) => runCorruptionFlow('service', verify),
    'management.corruption.modal.repeatedMissTitle',
    'management.corruption.errors.removeCorrupted {"service":"steam"}'
  ],
  [
    'a corruption removal (selected)',
    (verify) => runCorruptionFlow('selected', verify),
    'management.corruption.modal.removeSelectedRepeatedMissTitle',
    'management.corruption.errors.removeAllCorrupted'
  ],
  [
    'a corruption removal (all)',
    (verify) => runCorruptionFlow('all', verify),
    'management.corruption.modal.removeAllRepeatedMissTitle',
    'management.corruption.errors.removeAllCorrupted'
  ],
  [
    'a removal of log entries',
    runLogRemovalFlow,
    'management.logRemoval.modal.removeServiceLogs',
    'management.logRemoval.errors.removeServiceFailed {"service":"steam"}'
  ]
])
  test(`${removal} that ends after its dialog closed says which removal and why`, async () => {
    const timedOut = new DOMException('The operation timed out.', 'TimeoutError');
    const unanswered = await run(failAfterClose(timedOut));
    assert.deepEqual(unanswered, [[name, 'common.errors.changeNoAnswer']]);

    const refusal = new Error('errors.dialog.refused');
    const refused = await run(failAfterClose(refusal));
    assert.equal(refused.length, 1);
    assert.deepEqual(refused[0].slice(0, 2), [title, refusal]);
  });
