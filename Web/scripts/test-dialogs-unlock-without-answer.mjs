import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { elementsIn, errorAlertsIn, failuresIn, withStubs } from './component-tree.mjs';
import {
  changeFailure,
  failedAttempt,
  failedWith,
  isUnansweredError,
  shownText,
  slot
} from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountEvents } from './reset-readers.mjs';
import { bareAnswer } from './sign-out-auth-service.mjs';
import { customTheme, themeManagerOn, themePage, withBrowserGlobals } from './theme-page.mjs';
import {
  bindLifted,
  compileToUrl,
  declaredValue,
  liftConstArrow,
  liftHookCallback,
  loadApi,
  make,
  moduleUrl
} from './transpile-module.mjs';

const STANDARD_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');
const LONG_TIMEOUT_MS = 120000;
const TIMEOUT_ERROR = () => new DOMException('The operation timed out.', 'TimeoutError');
/** What a dialog shows after the first change of it that got no answer: no title says it failed. */
const NO_ANSWER = { title: undefined, text: 'common.errors.changeNoAnswer', attempt: 1 };

const waitForAbort = (_url, options = {}) =>
  new Promise((_resolve, reject) => {
    options.signal?.addEventListener('abort', () => reject(options.signal.reason), { once: true });
  });

test('case A: dialog change requests carry a 30 s or 120 s AbortSignal.timeout', async (t) => {
  const { timeouts } = stubTimeout(t);
  const api = await loadApi('dialogs-unlock-case-a');
  const shippedFetch = globalThis.fetch;
  try {
    globalThis.fetch = async (url, options = {}) => {
      assert.ok(options.signal instanceof AbortSignal, 'request must carry an AbortSignal');
      const body = String(url).includes('/epic/game-mappings/auth-status')
        ? JSON.stringify({
            canManage: true,
            canSignIn: true,
            canLogout: false,
            canCancel: false,
            canRecover: false
          })
        : '{}';
      return new Response(body, {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
      });
    };
    const checks = [
      ['updateEvictionSettings', () => api.updateEvictionSettings('remove'), STANDARD_TIMEOUT_MS],
      ['removeOrphanedDownloads', () => api.removeOrphanedDownloads([1]), LONG_TIMEOUT_MS],
      ['clearAllCache', () => api.clearAllCache(), STANDARD_TIMEOUT_MS],
      ['clearDatasourceCache', () => api.clearDatasourceCache('primary'), STANDARD_TIMEOUT_MS],
      ['resetSelectedTables', () => api.resetSelectedTables(['Downloads']), STANDARD_TIMEOUT_MS],
      [
        'removeServiceFromDatasourceLogs',
        () => api.removeServiceFromDatasourceLogs('primary', 'steam'),
        STANDARD_TIMEOUT_MS
      ],
      ['setCacheRemovalMode', () => api.setCacheRemovalMode('fast'), STANDARD_TIMEOUT_MS],
      [
        'removeCorruptedChunks',
        () => api.removeCorruptedChunks('steam', 'scan-1'),
        STANDARD_TIMEOUT_MS
      ],
      [
        'removeAllCorruptedChunks',
        () => api.removeAllCorruptedChunks('scan-1'),
        STANDARD_TIMEOUT_MS
      ],
      ['removeGameFromCache', () => api.removeGameFromCache(730), STANDARD_TIMEOUT_MS],
      [
        'removeEpicGameFromCache',
        () => api.removeEpicGameFromCache('Fortnite', 'fn-1'),
        STANDARD_TIMEOUT_MS
      ],
      [
        'removeNamedGameFromCache',
        () => api.removeNamedGameFromCache('xbox', 'Halo', 'halo-1'),
        STANDARD_TIMEOUT_MS
      ],
      ['removeServiceFromCache', () => api.removeServiceFromCache('steam'), STANDARD_TIMEOUT_MS],
      ['removeUnmappedFiles', () => api.removeUnmappedFiles(1, 1024), STANDARD_TIMEOUT_MS],
      ['removeAllEvicted', () => api.removeAllEvicted(), STANDARD_TIMEOUT_MS],
      ['removeEvictedForGame', () => api.removeEvictedForGame(730), STANDARD_TIMEOUT_MS],
      ['removeEvictedForEpicGame', () => api.removeEvictedForEpicGame('fn-1'), STANDARD_TIMEOUT_MS],
      ['removeEvictedForService', () => api.removeEvictedForService('steam'), STANDARD_TIMEOUT_MS],
      [
        'removeEvictedForNamedGame',
        () => api.removeEvictedForNamedGame('xbox', 'Halo', 'halo-1'),
        STANDARD_TIMEOUT_MS
      ],
      [
        'terminateAllPrefillSessions',
        () => api.terminateAllPrefillSessions('reason'),
        STANDARD_TIMEOUT_MS
      ],
      [
        'banPrefillUserBySession',
        () => api.banPrefillUserBySession('session-1', 'reason'),
        STANDARD_TIMEOUT_MS
      ],
      ['revokeSession', () => api.revokeSession('session-1'), STANDARD_TIMEOUT_MS],
      ['bulkResetSessionsToDefaults', () => api.bulkResetSessionsToDefaults(), STANDARD_TIMEOUT_MS],
      ['bulkClearGuestSessions', () => api.bulkClearGuestSessions(), STANDARD_TIMEOUT_MS],
      ['resetSchedules', () => api.resetSchedules(), STANDARD_TIMEOUT_MS],
      [
        'setScheduledPrefillPersistence',
        () => api.setScheduledPrefillPersistence('keepAcrossRestart'),
        STANDARD_TIMEOUT_MS
      ],
      ['clearPersistentLogins', () => api.clearPersistentLogins(), LONG_TIMEOUT_MS],
      [
        'updatePersistentPrefillValidity',
        () => api.updatePersistentPrefillValidity({ days: 7 }),
        STANDARD_TIMEOUT_MS
      ],
      ['runAllSchedules', () => api.runAllSchedules(), STANDARD_TIMEOUT_MS],
      ['deleteEvent', () => api.deleteEvent(1), STANDARD_TIMEOUT_MS],
      ['deleteClientGroup', () => api.deleteClientGroup(2), STANDARD_TIMEOUT_MS],
      ['liftPrefillBan', () => api.liftPrefillBan(3), STANDARD_TIMEOUT_MS],
      ['deleteSession', () => api.deleteSession('session-1'), STANDARD_TIMEOUT_MS],
      [
        'deleteScheduledPrefillSchedule',
        () => api.deleteScheduledPrefillSchedule('steam', 'sched-1'),
        STANDARD_TIMEOUT_MS
      ],
      ['updateStatsExclusionRules', () => api.updateStatsExclusionRules([]), STANDARD_TIMEOUT_MS],
      ['setCacheDeleteMode', () => api.setCacheDeleteMode('preserve'), STANDARD_TIMEOUT_MS],
      ['cancelSteamKitRebuild', () => api.cancelSteamKitRebuild(), STANDARD_TIMEOUT_MS],
      ['getSchedules', () => api.getSchedules(), STANDARD_TIMEOUT_MS],
      ['getStatusCheck', () => api.getStatusCheck(), STANDARD_TIMEOUT_MS],
      ['getEpicMappingAuthStatus', () => api.getEpicMappingAuthStatus(), STANDARD_TIMEOUT_MS],
      ['resetEvictions', () => api.resetEvictions(), LONG_TIMEOUT_MS],
      ['clearImageCache', () => api.clearImageCache(), LONG_TIMEOUT_MS],
      ['processAllLogs', () => api.processAllLogs(), LONG_TIMEOUT_MS],
      ['processDatasourceLogs', () => api.processDatasourceLogs('primary'), LONG_TIMEOUT_MS],
      ['setSteamAuthMode', () => api.setSteamAuthMode('anonymous'), LONG_TIMEOUT_MS],
      ['triggerSteamKitRebuild', () => api.triggerSteamKitRebuild(false), LONG_TIMEOUT_MS],
      ['terminatePrefillSession', () => api.terminatePrefillSession('s'), LONG_TIMEOUT_MS],
      ['endPrefillSession', () => api.endPrefillSession('s', 'steam-daemon'), LONG_TIMEOUT_MS],
      ['clearAllPrefillCache', () => api.clearAllPrefillCache('steam'), LONG_TIMEOUT_MS],
      [
        'validateMigrationConnection',
        () => api.validateMigrationConnection('Host=localhost'),
        LONG_TIMEOUT_MS
      ],
      ['clearSteamAuth', () => api.clearSteamAuth(), LONG_TIMEOUT_MS],
      [
        'logoutPersistentPrefillContainer',
        () => api.logoutPersistentPrefillContainer('Steam', 's'),
        LONG_TIMEOUT_MS
      ],
      [
        'startPersistentPrefillContainer',
        () => api.startPersistentPrefillContainer('Steam'),
        LONG_TIMEOUT_MS
      ],
      [
        'stopPersistentPrefillContainer',
        () => api.stopPersistentPrefillContainer('s'),
        LONG_TIMEOUT_MS
      ],
      ['refreshCacheDomains', () => api.refreshCacheDomains(), LONG_TIMEOUT_MS]
    ];
    for (const [name, run, expectedMs] of checks) {
      timeouts.length = 0;
      await run();
      assert.deepEqual(timeouts, [expectedMs], `${name}: expected timeout ${expectedMs} ms`);
    }

    globalThis.fetch = async (_url, options = {}) => {
      assert.equal(options.signal, null, 'unbounded request must pass signal: null');
      return new Response('{}', {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
      });
    };
    const unbounded = [
      ['resetLogPosition', () => api.resetLogPosition('top')],
      ['resetDatasourceLogPosition', () => api.resetDatasourceLogPosition('primary', 'top')],
      ['deleteLogFile', () => api.deleteLogFile('primary')],
      ['downloadPrecreatedDepotData', () => api.downloadPrecreatedDepotData()],
      [
        'importFromLancacheManager',
        () => api.importFromLancacheManager('Host=localhost', 100, false)
      ],
      ['startPersistentLogin', () => api.startPersistentLogin('Steam', 's')],
      [
        'providePersistentCredential',
        () => api.providePersistentCredential('Steam', 'code', '1', 's')
      ]
    ];
    for (const [name, run] of unbounded) {
      timeouts.length = 0;
      await run();
      assert.deepEqual(timeouts, [], `${name}: unbounded request must not set a timeout`);
    }

    const getOptions = api.getFetchOptions({ method: 'GET' });
    const bareOptions = api.getFetchOptions();
    const ownController = new AbortController();
    const ownOptions = api.getFetchOptions({ method: 'POST', signal: ownController.signal });
    assert.equal(getOptions.signal, undefined, 'GET keeps no default signal');
    assert.equal(bareOptions.signal, undefined, 'bare options keep no default signal');
    assert.equal(ownOptions.signal, ownController.signal, 'caller signal is preserved');
  } finally {
    globalThis.fetch = shippedFetch;
  }
});

test('case B: repeated deletes answering 404 resolve and 500 reject', async (t) => {
  stubTimeout(t);
  const api = await loadApi('dialogs-unlock-case-b');
  const shippedFetch = globalThis.fetch;
  const accountHookFile = 'src/components/features/user/useUserAccounts.ts';
  const accountStore = hookStore({ effects: false });
  const i18nUrl = moduleUrl('export default { t: (key) => key };');
  const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
    '@/i18n': i18nUrl,
    '@utils/constants': moduleUrl('export const APP_EVENTS = { AUTH_STATE_CHANGED: "auth" };')
  });
  const { assertOkOrGone } = await import(apiErrorUrl);
  const deleteAccount = bindLifted(
    liftConstArrow(accountHookFile, 'deleteAccount'),
    withStubs(accountHookFile, {
      ...accountStore.hooks,
      API_BASE: '/api',
      ApiService: api,
      assertOkOrGone,
      SAVE_TIMEOUT_MS: STANDARD_TIMEOUT_MS,
      accountsWriteRef: { current: 0 },
      setAccounts: () => undefined
    })
  );
  try {
    const methods = [
      ['deleteEvent', () => api.deleteEvent(7)],
      ['deleteClientGroup', () => api.deleteClientGroup(3)],
      ['liftPrefillBan', () => api.liftPrefillBan(5)],
      ['deleteSession', () => api.deleteSession('session-1')],
      ['revokeSession', () => api.revokeSession('session-1')],
      [
        'deleteScheduledPrefillSchedule',
        () => api.deleteScheduledPrefillSchedule('steam', 'sched-1')
      ],
      ['deleteAccount', () => deleteAccount({ id: 'account-bob', username: 'bob' })]
    ];
    await quietConsole(async () => {
      for (const [name, run] of methods) {
        globalThis.fetch = async () => bareAnswer(404);
        await run();
        globalThis.fetch = async () => bareAnswer(500);
        await assert.rejects(run, `${name}: HTTP 500 must reject`);
      }
    });
  } finally {
    accountStore.unmount();
    globalThis.fetch = shippedFetch;
  }
});

test('case C: representative dialogs unlock with changeNoAnswer on timeout', async () => {
  const i18nUrl = moduleUrl('export default { t: (key) => key };');
  const { getChangeErrorMessage } = await import(
    await compileToUrl('../src/utils/error.ts', {
      '@/i18n': i18nUrl,
      '../services/apiError': await compileToUrl('../src/services/apiError.ts', {
        '@/i18n': i18nUrl,
        '@utils/constants': moduleUrl('export const APP_EVENTS = { AUTH_STATE_CHANGED: "auth" };')
      })
    })
  );

  // CacheManager clear confirmation
  const cacheStore = hookStore();
  const cacheFile = 'src/components/features/management/cache/CacheManager.tsx';
  const CacheManager = make(
    cacheFile,
    'CacheManager',
    withStubs(cacheFile, {
      React: { ...React, ...cacheStore.hooks },
      ...cacheStore.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useConfig: () => ({
        config: {
          dataSources: [
            { name: 'primary', cachePath: '/cache', enabled: true, cacheWritable: true }
          ]
        }
      }),
      useNotifications: () => ({ runs: [], isAnyRemovalRunning: false }),
      useOperationBusy: () => false,
      useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
      useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
      useDirectoryPermissionsContext: () => ({
        logsReadOnly: false,
        cacheReadOnly: false,
        logsExist: true,
        cacheExist: true,
        checkingPermissions: false
      }),
      useHeldValue: (value) => value,
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useCacheSize: () => ({
        cacheSize: null,
        isScanning: false,
        isLoading: false,
        fetchCacheSize: () => undefined,
        refresh: () => undefined
      }),
      useStats: () => ({ cacheInfo: null, refreshStats: () => undefined }),
      useSelectionSet: () => ({ selected: new Set(['primary']), toggle: () => undefined }),
      useSectionExpanded: () => [true, () => undefined],
      useAccordionGroupItem: () => undefined,
      changeFailure,
      getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
      failedWith,
      ApiService: {
        isRsyncAvailable: async () => ({ available: true }),
        clearAllCache: async () => {
          throw TIMEOUT_ERROR();
        },
        clearDatasourceCache: async () => {
          throw TIMEOUT_ERROR();
        }
      }
    })
  );
  try {
    const drawCache = () =>
      cacheStore.draw(() =>
        CacheManager({ authMode: 'authenticated', mockMode: false, onError: () => undefined })
      );
    drawCache();
    await turns(3);
    const clearButton = elementsIn(drawCache()).find(
      (el) => el.type?.name === 'Button' && el.props.children === 'management.cache.clearCache'
    );
    clearButton.props.onClick({ stopPropagation: () => undefined });
    await turns(2);
    const confirmModal = elementsIn(drawCache()).find(
      (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
    );
    await quietConsole(() => confirmModal.props.onConfirm());
    await turns(2);
    const afterTimeout = elementsIn(drawCache()).find(
      (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
    );
    assert.equal(afterTimeout.props.loading, false);
    const alerts = errorAlertsIn(afterTimeout.props.children);
    assert.equal(alerts.length, 1);
    assert.equal(alerts[0].props.children, 'common.errors.changeNoAnswer');
    afterTimeout.props.onClose();
    await turns(1);
    assert.equal(
      elementsIn(drawCache()).some(
        (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
      ),
      false
    );
  } finally {
    cacheStore.unmount();
  }

  // SessionDialogs delete confirmation
  const sessionStore = hookStore();
  const sessionNotices = [];
  let sessionClosed = false;
  const sessionFile = 'src/components/features/user/SessionDialogs.tsx';
  const SessionDialogs = make(
    sessionFile,
    'SessionDialogs',
    withStubs(sessionFile, {
      React: { ...React, ...sessionStore.hooks },
      ...sessionStore.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useErrorHandler: () => ({
        notifyError: (message, _error, options) => {
          if (!options?.silent) sessionNotices.push(message);
        }
      }),
      useHeldValue: (value) => value,
      isAccountHolder: () => false,
      changeFailure,
      failedWith,
      ApiService: {
        deleteSession: async () => {
          throw TIMEOUT_ERROR();
        },
        revokeSession: async () => {
          throw TIMEOUT_ERROR();
        }
      }
    })
  );
  try {
    const drawSession = () =>
      sessionStore.draw(() =>
        SessionDialogs({
          revoking: null,
          onRevokeClose: () => undefined,
          deleting: { id: 's-1', sessionType: 'guest' },
          onDeleteClose: () => {
            sessionClosed = true;
          },
          onSessionsChange: () => undefined
        })
      );
    const deleteModal = elementsIn(drawSession()).find(
      (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
    );
    await deleteModal.props.onConfirm();
    await turns(2);
    const unlockedModal = elementsIn(drawSession()).find(
      (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
    );
    assert.equal(unlockedModal.props.loading, false);
    // The warning of this dialog is red too and stands first.
    assert.deepEqual(failuresIn(unlockedModal).slice(1), [
      [undefined, 'common.errors.changeNoAnswer']
    ]);
    assert.deepEqual(sessionNotices, [], 'a popup repeats what the open dialog says');
    unlockedModal.props.onClose();
    assert.equal(sessionClosed, true);
  } finally {
    sessionStore.unmount();
  }

  // ClientsSection delete nickname confirmation
  const clientNotices = [];
  let clientConfirm = { id: 3, nickname: 'Desk' };
  let clientBusy = false;
  const deleteClient = bindLifted(
    liftConstArrow(
      'src/components/features/management/sections/ClientsSection.tsx',
      'confirmDeleteGroup'
    ),
    {
      deleteConfirmGroup: clientConfirm,
      deletingGroup: false,
      setDeletingGroup: (value) => {
        clientBusy = value;
      },
      deletedHereRef: { current: null },
      deleteClientGroup: async () => {
        throw TIMEOUT_ERROR();
      },
      onSuccess: () => undefined,
      onError: () => assert.fail('a popup repeats what the open dialog says'),
      setDeleteGroupError: (update) => clientNotices.push(update(null)),
      changeFailure,
      failedWith,
      isUnansweredError,
      t: (key) => key,
      setDeleteConfirmGroup: (value) => {
        clientConfirm = value;
      }
    }
  );
  await deleteClient();
  assert.equal(clientBusy, false);
  assert.notEqual(clientConfirm, null);
  assert.deepEqual(clientNotices, [NO_ANSWER]);

  // ScheduledPrefillSharedSettingsModal clear logins, validity, and persistence timeouts
  const settingsFile =
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillSharedSettingsModal.tsx';
  let clearOutcome = null;
  let clearOpen = true;
  let clearing = false;
  let saveErrors = {};
  const closedNotices = [];
  const session = { current: { opened: true, id: 1 } };
  await bindLifted(liftConstArrow(settingsFile, 'save'), {
    saving: false,
    clearing: false,
    clearPending: true,
    session,
    days: 30,
    mode: 'fullPersistence',
    dirty: { current: { days: true, mode: true } },
    saved: { current: { days: 14, mode: 'keepAcrossRestart' } },
    revisions: { current: { days: 0, mode: 0, clear: 0 } },
    daysWrite: { current: { serial: 0, pending: 0 } },
    modeWrite: { current: { serial: 0, pending: 0 } },
    editedDays: { current: 30 },
    t: (key, values) => (values?.error ? `${key}:${values.error}` : key),
    baseKey: 'base',
    setSaving: () => undefined,
    setClearing: (value) => {
      clearing = value;
    },
    setClearOpen: (value) => {
      clearOpen = value;
    },
    setClearPending: () => undefined,
    setClearOutcome: (update) => {
      clearOutcome = typeof update === 'function' ? update(clearOutcome) : update;
    },
    setSaveErrors: (update) => {
      saveErrors = typeof update === 'function' ? update(saveErrors) : update;
    },
    setPartlySaved: () => undefined,
    setReadErrors: () => undefined,
    setDays: () => undefined,
    setMode: () => undefined,
    onClose: () => undefined,
    notifyError: (message) => closedNotices.push(message),
    getChangeErrorMessage,
    isUnansweredError,
    failedWith,
    failedAttempt,
    containers: {
      clearLogins: async () => {
        throw TIMEOUT_ERROR();
      },
      loadPersistentContainers: () => undefined
    },
    ApiService: {
      updatePersistentPrefillValidity: async () => {
        throw TIMEOUT_ERROR();
      },
      setScheduledPrefillPersistence: async () => {
        throw TIMEOUT_ERROR();
      }
    }
  })();
  assert.equal(clearing, false);
  assert.equal(clearOpen, false);
  assert.equal(clearOutcome.text, 'common.errors.changeNoAnswer');
  assert.equal(saveErrors.days.text, 'common.errors.changeNoAnswer');
  assert.equal(saveErrors.mode.text, 'common.errors.changeNoAnswer');
  assert.deepEqual(closedNotices, []);
});

test('case D: EventContext.deleteEvent resolves while list reads stay held and removes the event', async () => {
  // Both events run now: the provider keeps only events that have started and not ended as active.
  const daysAhead = (days) => new Date(Date.now() + days * 86_400_000).toISOString();
  const times = { startTimeUtc: daysAhead(-1), endTimeUtc: daysAhead(1) };
  const initialEvents = [
    { id: 1, name: 'LAN', ...times },
    { id: 2, name: 'Other', ...times }
  ];
  let holdReads = false;
  const page = mountEvents(() => ({
    ApiService: {
      getEvents: () => (holdReads ? new Promise(() => undefined) : Promise.resolve(initialEvents)),
      getActiveEvents: () =>
        holdReads ? new Promise(() => undefined) : Promise.resolve(initialEvents),
      deleteEvent: async () => undefined
    }
  }));
  try {
    page.drawOnce();
    await page.settle();
    const loaded = page.drawOnce();
    assert.deepEqual(
      loaded.events.map((item) => item.id),
      [1, 2]
    );
    holdReads = true;
    const status = await Promise.race([
      loaded.deleteEvent(1).then(() => 'resolved'),
      turns(6).then(() => 'hanging')
    ]);
    assert.equal(status, 'resolved');
    assert.deepEqual(
      page.drawOnce().events.map((item) => item.id),
      [2]
    );
    assert.deepEqual(
      page.drawOnce().activeEvents.map((item) => item.id),
      [2]
    );
  } finally {
    page.unmount();
  }
});

test('case E: handleLiftBan releases liftingBan without waiting for loadBans and reports timeout', async () => {
  const banRead = deferred();
  let readCalls = 0;
  const states = [];
  const shown = slot(null);
  let confirm = { id: 5 };
  const handler = bindLifted(
    liftConstArrow(
      'src/components/features/management/sections/PrefillSessionsSection.tsx',
      'handleLiftBan'
    ),
    {
      setLiftingBan: (value) => states.push(value),
      ApiService: {
        liftPrefillBan: async () => {
          throw TIMEOUT_ERROR();
        }
      },
      onSuccess: () => assert.fail('timed-out liftBan must not report success'),
      onError: () => assert.fail('a popup repeats what the open dialog says'),
      setLiftBanConfirm: (value) => {
        confirm = value;
      },
      setLiftBanError: shown.set,
      changeFailure,
      failedWith,
      t: (key) => key,
      loadBans: () => {
        readCalls += 1;
        return banRead.promise;
      }
    }
  );
  const done = await Promise.race([
    handler(5).then(() => 'resolved'),
    turns(6).then(() => 'hanging')
  ]);
  assert.equal(done, 'resolved');
  assert.equal(readCalls, 1);
  assert.deepEqual(states, [5, null]);
  assert.notEqual(confirm, null);
  assert.deepEqual(shown.value, NO_ANSWER);
  banRead.resolve();
});

test('case F: timed-out nickname delete keeps deletedHereRef so the deletion raises no warning', async () => {
  const deletedHereRef = { current: null };
  const shown = slot(null);
  let confirm = { id: 3, nickname: 'Desk' };
  const confirmDelete = bindLifted(
    liftConstArrow(
      'src/components/features/management/sections/ClientsSection.tsx',
      'confirmDeleteGroup'
    ),
    {
      deleteConfirmGroup: confirm,
      deletingGroup: false,
      setDeletingGroup: () => undefined,
      deletedHereRef,
      deleteClientGroup: async () => {
        throw TIMEOUT_ERROR();
      },
      onSuccess: () => undefined,
      onError: () => assert.fail('a popup repeats what the open dialog says'),
      setDeleteGroupError: shown.set,
      changeFailure,
      failedWith,
      isUnansweredError,
      t: (key) => key,
      setDeleteConfirmGroup: (value) => {
        confirm = value;
      }
    }
  );
  await confirmDelete();
  assert.equal(deletedHereRef.current, 3);
  assert.notEqual(confirm, null, 'the dialog closed on a delete that may not have run');
  assert.deepEqual(shown.value, NO_ANSWER);
});

test('case G: prefill list reads default to a 30 s limit and preserve a caller signal', async (t) => {
  const { timeouts } = stubTimeout(t);
  const api = await loadApi('dialogs-unlock-case-g');
  const shippedFetch = globalThis.fetch;
  const seenSignals = [];
  try {
    globalThis.fetch = async (_url, options = {}) => {
      seenSignals.push(options.signal);
      return new Response('[]', {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
      });
    };
    timeouts.length = 0;
    await api.getPrefillSessions(1, 20);
    await api.getActivePrefillSessions();
    await api.getPrefillBans(true);
    assert.deepEqual(timeouts, [STANDARD_TIMEOUT_MS, STANDARD_TIMEOUT_MS, STANDARD_TIMEOUT_MS]);

    const caller = new AbortController();
    timeouts.length = 0;
    seenSignals.length = 0;
    await api.getPrefillSessions(1, 20, undefined, undefined, caller.signal);
    await api.getActivePrefillSessions(caller.signal);
    await api.getPrefillBans(true, caller.signal);
    assert.deepEqual(timeouts, []);
    assert.deepEqual(seenSignals, [caller.signal, caller.signal, caller.signal]);
  } finally {
    globalThis.fetch = shippedFetch;
  }
});

test('case H: schedule Reset defaults and Run all unlock while fetchSchedules stays held', async () => {
  const schedulesFile = 'src/components/features/management/schedules/SchedulesSection.tsx';
  for (const [marker, setterOpen, setterBusy] of [
    ['ApiService.resetSchedules()', 'setResetConfirmOpen', 'setResetting'],
    ['ApiService.runAllSchedules()', 'setRunAllConfirmOpen', 'setRunningAll']
  ]) {
    const read = deferred();
    let closed = false;
    const busy = [];
    const handler = bindLifted(liftHookCallback(schedulesFile, 'useCallback', marker), {
      ApiService: {
        resetSchedules: async () => undefined,
        runAllSchedules: async () => ({
          triggeredCount: 1,
          alreadyRunningCount: 0,
          skippedCount: 0
        })
      },
      fetchSchedules: () => read.promise,
      flashAll: () => undefined,
      addNotification: () => undefined,
      notifySuccess: () => undefined,
      notifyError: () => undefined,
      t: (key) => key,
      [setterBusy]: (value) => busy.push(value),
      [setterOpen]: (value) => {
        if (value === false) closed = true;
      },
      setResetError: () => undefined,
      setRunAllError: () => undefined,
      changeFailure,
      failedWith
    });
    const done = await Promise.race([
      handler().then(() => 'resolved'),
      turns(6).then(() => 'hanging')
    ]);
    assert.equal(done, 'resolved', `${marker} waited for fetchSchedules`);
    assert.equal(closed, true);
    assert.deepEqual(busy, [true, false]);
    read.resolve();
  }
});

test('case I: themeService.stopPreview enforces a 30 s limit and confirmDelete unlocks when it times out', async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const shippedFetch = globalThis.fetch;
  const shippedWindow = globalThis.window;
  globalThis.window = Object.assign(new EventTarget(), {
    location: { reload: () => undefined }
  });
  await withBrowserGlobals(async () => {
    try {
      const page = await themePage();
      page.themeService.setOriginalThemeBeforePreview('custom-original');
      page.themeService.setPreviewTheme('dark-default');
      globalThis.fetch = waitForAbort;
      timeouts.length = 0;
      controllers.length = 0;
      const stopPromise = page.themeService.stopPreview();
      await turns(2);
      assert.deepEqual(timeouts, [STANDARD_TIMEOUT_MS]);
      controllers[0].abort(TIMEOUT_ERROR());
      await assert.rejects(stopPromise, (error) => error?.name === 'TimeoutError');
      assert.equal(page.themeService.getPreviewTheme(), 'dark-default');

      const theme = customTheme('custom-original');
      page.themeService.loadThemes = async () => ({
        themes: [...page.themeService.getBuiltInThemes(), theme],
        loadError: null
      });
      const { hooks, draw, unmount } = hookStore();
      const notices = [];
      const Manager = themeManagerOn(hooks, {
        themeService: page.themeService,
        ApiService: { getFetchOptions: (options) => options },
        API_BASE: '/api',
        assertOk: async (response) => {
          if (!response.ok) throw new Error(`HTTP ${response.status}`);
        },
        failedAttempt,
        useNotifications: () => ({ addNotification: () => undefined }),
        useErrorHandler: () => ({ notifyError: (message) => notices.push(message) }),
        useSessionPreferences: () => ({
          currentPreferences: { selectedTheme: 'other-custom' },
          setOptimisticPreference: () => undefined,
          resyncPreferences: () => undefined
        }),
        useThemePreview: () => null
      });
      try {
        const drawn = () => elementsIn(draw(() => Manager({ isAdmin: true })));
        drawn();
        await turns(3);
        const card = drawn().find(
          (el) => el.type?.name === 'ThemeCard' && el.props.theme.meta.id === 'custom-original'
        );
        card.props.onDelete('custom-original', 'custom-original');
        await turns(2);
        const modal = drawn().find(
          (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
        );
        page.themeService.clearPreviewTheme();
        page.themeService.clearOriginalThemeBeforePreview();
        page.themeService.setOriginalThemeBeforePreview('other-custom');
        page.themeService.setPreviewTheme('custom-original');
        globalThis.fetch = async (url, options = {}) => {
          if (options.method === 'DELETE') return bareAnswer(200);
          return waitForAbort(url, options);
        };
        controllers.length = 0;
        const deleting = quietConsole(() => modal.props.onConfirm());
        await turns(3);
        for (const controller of controllers) controller.abort(TIMEOUT_ERROR());
        await deleting;
        await turns(2);
        const after = drawn().find(
          (el) => el.type?.name === 'ConfirmationModal' && el.props.opened
        );
        assert.equal(after, undefined);
        assert.ok(
          notices.includes('management.themes.notifications.previewFailed'),
          `expected previewFailed notice, got ${JSON.stringify(notices)}, controllers=${controllers.length}`
        );
      } finally {
        unmount();
      }
    } finally {
      globalThis.fetch = shippedFetch;
      globalThis.window = shippedWindow;
    }
  });
});

test('case J: AuthenticationManager.handleRegenerate uses a 120 s limit, reports changeNoAnswer, and calls refreshAuth', async (t) => {
  const { timeouts } = stubTimeout(t);
  const errors = [];
  const busy = [];
  let authRefreshes = 0;
  const run = bindLifted(
    liftConstArrow(
      'src/components/features/management/steam/AuthenticationManager.tsx',
      'handleRegenerate'
    ),
    {
      setRegenerating: (value) => busy.push(value),
      fetch: async () => {
        throw TIMEOUT_ERROR();
      },
      ApiService: {
        getFetchOptions: (options) => options,
        handleResponse: async (res) => res
      },
      LONG_CHANGE_TIMEOUT_MS: LONG_TIMEOUT_MS,
      setShowRegenerateConfirm: () => assert.fail('timed-out rotate must keep dialog open'),
      setRotatedStageKey: () => undefined,
      setRotatedKey: () => undefined,
      setRegenerateError: (update) => errors.push(shownText(update)),
      holdAuth: () => () => undefined,
      releaseRotationHoldRef: { current: null },
      releaseRotationHold: () => undefined,
      failedAttempt,
      getChangeErrorMessage: (error) =>
        isUnansweredError(error) ? 'common.errors.changeNoAnswer' : String(error),
      isUnansweredError,
      refreshAuth: () => {
        authRefreshes += 1;
        return Promise.resolve(null);
      }
    }
  );
  await run();
  assert.deepEqual(timeouts, [LONG_TIMEOUT_MS]);
  assert.deepEqual(busy, [true, false]);
  assert.deepEqual(errors, ['common.errors.changeNoAnswer']);
  assert.equal(authRefreshes, 1);
});

test('case K: handleTerminateAll and handleBanBySession hold busy until real ApiService reads time out', async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const api = await loadApi('dialogs-unlock-case-k');
  const shippedFetch = globalThis.fetch;
  const sessionsFile = 'src/components/features/management/sections/PrefillSessionsSection.tsx';
  try {
    globalThis.fetch = waitForAbort;
    for (const [actionName, setterName, title] of [
      ['handleTerminateAll', 'setTerminatingAll', 'management.prefillSessions.errors.terminateAll'],
      ['handleBanBySession', 'setBanningSession', 'management.prefillSessions.errors.banUser']
    ]) {
      timeouts.length = 0;
      controllers.length = 0;
      const busy = [];
      let closed = false;
      const messages = [];
      const loadSessions = bindLifted(
        liftHookCallback(sessionsFile, 'useCallback', 'ApiService.getPrefillSessions('),
        {
          sessionsRequestRef: { current: 0 },
          mockMode: false,
          setSessions: () => undefined,
          setAnsweredFilters: () => undefined,
          setActiveSessions: () => undefined,
          setTotalCount: () => undefined,
          setHasLoadedSessions: () => undefined,
          setLoadingSessions: () => undefined,
          snapshotSessionPushes: () => new Map(),
          sessionPushesRef: { current: new Map() },
          ApiService: api,
          page: 1,
          pageSize: 20,
          statusFilter: '',
          platformFilter: 'all',
          pushedSessionsSince: () => [],
          overlayPushedSessions: (rows) => rows,
          setSessionsError: () => undefined,
          setCacheRoute: () => undefined,
          newestHistoryReadRef: { current: new Map() },
          storeHistory: () => undefined,
          finishHistoryRead: () => undefined,
          getErrorMessage: (error) => (error instanceof Error ? error.message : String(error))
        }
      );
      const loadBans = bindLifted(
        liftHookCallback(sessionsFile, 'useCallback', 'ApiService.getPrefillBans(true)'),
        {
          mockMode: false,
          sessionType: 'admin',
          bansRequestRef: { current: 0 },
          setLoadingBans: () => undefined,
          ApiService: api,
          setBansError: () => undefined,
          setBans: () => undefined,
          setHasLoadedBans: () => undefined,
          getErrorMessage: (error) => (error instanceof Error ? error.message : String(error))
        }
      );
      const action = bindLifted(liftConstArrow(sessionsFile, actionName), {
        [setterName]: (value) => busy.push(value),
        banConfirm: { sessionId: 'guest-1', reason: '' },
        ApiService: {
          terminateAllPrefillSessions: async () => {
            throw Object.assign(new Error('partial cleanup'), { status: 503 });
          },
          banPrefillUserBySession: async () => {
            throw Object.assign(new Error('partial cleanup'), { status: 503 });
          }
        },
        onSuccess: () => undefined,
        onError: () => assert.fail('a popup repeats what the open dialog says'),
        setTerminateAllConfirm: () => {
          closed = true;
        },
        setTerminateAllError: (update) => messages.push(update(null)),
        setBanConfirm: (next) => {
          const shown = typeof next === 'function' ? next({}) : next;
          if (shown === null) closed = true;
          else messages.push(shown.error);
        },
        changeFailure,
        failedWith,
        loadSessions,
        loadBans,
        t: (key) => key
      });
      const pending = quietConsole(() => action());
      await turns(3);
      assert.equal(busy.length, 1, `${actionName} released busy before reads ended`);
      const expectedReads = actionName === 'handleBanBySession' ? 3 : 2;
      assert.equal(timeouts.length, expectedReads);
      assert.ok(timeouts.every((ms) => ms === STANDARD_TIMEOUT_MS));
      for (const controller of controllers) controller.abort(TIMEOUT_ERROR());
      await pending;
      assert.equal(busy.length, 2);
      assert.equal(busy[1], actionName === 'handleTerminateAll' ? false : null);
      assert.equal(closed, false);
      assert.deepEqual(messages, [{ title, text: 'partial cleanup', attempt: 1 }]);
    }
  } finally {
    globalThis.fetch = shippedFetch;
  }
});

test('case L: clearLogins resolves with server results while follow-up reads stay held', async () => {
  const containersFile =
    'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts';
  const expected = [{ service: 'steam', outcome: 'cleared' }];
  const clearLogins = bindLifted(liftConstArrow(containersFile, 'clearLogins'), {
    ApiService: { clearPersistentLogins: async () => expected },
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: ['steam'],
    resetPersistentLoginState: () => undefined,
    getPersistentServiceId: (key) => key,
    login: { current: new Map() },
    setPersistentLoginTarget: () => undefined,
    loadPersistentContainers: () => new Promise(() => undefined),
    loadIntegrationLoginAvailability: () => new Promise(() => undefined),
    normalizePersistentLoginClearResults: (rows) => rows
  });
  const outcome = await Promise.race([clearLogins(), turns(6).then(() => 'hanging')]);
  assert.deepEqual(outcome, expected);
});
