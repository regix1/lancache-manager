import assert from 'node:assert/strict';
import test from 'node:test';
import { signedInAnswer } from './auth-provider-window.mjs';
import { mountBulkRemoval } from './bulk-removal-page.mjs';
import { quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { ApiError, isAbortError, isUnansweredError } from './failure-attempt.mjs';
import { saveHarness, shippedUtils } from './lifted-handlers.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { loadAuthService, reply } from './sign-out-auth-service.mjs';
import {
  appTranslator,
  bindLifted,
  declaredValue,
  english,
  liftConstArrow,
  liftHookCallback,
  loadApi,
  moduleUrl,
  ordersOf
} from './transpile-module.mjs';

const SCHEDULED_PREFILL_DETAIL =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx';
const SCHEDULES_SECTION = 'src/components/features/management/schedules/SchedulesSection.tsx';
const STATUS_CHECK_SECTION =
  'src/components/features/management/status-check/StatusCheckSection.tsx';
const GAME_DETECTOR = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
const ACCESS_SETUP = 'src/components/initialization/AccessSetup.tsx';
const NO_ANSWER_KEY = 'common.errors.changeNoAnswer';
const TIMEOUT_KEY = 'errors.http.timeout';
const SAVE_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');
const keyI18nUrl = moduleUrl('export default { t: (key) => key };');
const tWithValues = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);
const withTarget = (title, target) =>
  tWithValues('common.notifications.runNameWithTarget', { title, target });
const t = (key, options) => appTranslator.t(key, options);
const timeoutError = LOST_ANSWERS['the answer took too long'];

const withUnansweredFetch = (run) => {
  const previousFetch = globalThis.fetch;
  const pending = [];
  globalThis.fetch = (_url, options = {}) =>
    new Promise((_resolve, reject) => {
      pending.push(reject);
      options.signal?.addEventListener('abort', () => reject(options.signal.reason), {
        once: true
      });
    });
  return run(pending).finally(() => {
    for (const reject of pending) reject(new DOMException('cleaned up', 'AbortError'));
    globalThis.fetch = previousFetch;
  });
};

test('Scheduled Prefill single and bulk toggles set a timeout, unlock, clear patches, and report no answer', async (testContext) => {
  const { timeouts, controllers } = stubTimeout(testContext);
  const api = await loadApi('unanswered-scheduled-prefill');
  const utils = await shippedUtils(SCHEDULED_PREFILL_DETAIL, { '@/i18n': keyI18nUrl });
  const cases = [
    {
      label: 'row disable',
      name: 'saveServiceConfig',
      args: ['steam', 's1', { enabled: false }],
      expectedTitle: withTarget(
        'management.schedules.services.scheduledPrefill.config.records.disable',
        'My schedule'
      )
    },
    {
      label: 'row enable',
      name: 'saveServiceConfig',
      args: ['steam', 's1', { enabled: true }],
      expectedTitle: withTarget(
        'management.schedules.services.scheduledPrefill.config.records.enable',
        'My schedule'
      )
    },
    {
      label: 'row interval',
      name: 'saveServiceConfig',
      args: ['steam', 's1', { intervalHours: 24 }],
      expectedTitle: withTarget('management.schedules.runEvery', 'My schedule')
    },
    {
      label: 'disable all',
      name: 'bulk',
      args: [false],
      expectedTitle: withTarget(
        'management.schedules.services.scheduledPrefill.config.bulkToggle.disableAll',
        'management.schedules.services.scheduledPrefill.config.title'
      )
    },
    {
      label: 'enable all',
      name: 'bulk',
      args: [true],
      expectedTitle: withTarget(
        'management.schedules.services.scheduledPrefill.config.bulkToggle.enableAll',
        'management.schedules.services.scheduledPrefill.config.title'
      )
    }
  ];

  const failures = [];
  await quietConsole(() =>
    withUnansweredFetch(async () => {
      for (const entry of cases) {
        const notices = [];
        let pendingKeys = [];
        let patches = {};
        let done = false;
        const handler = bindLifted(
          liftConstArrow(SCHEDULED_PREFILL_DETAIL, entry.name),
          {
            pending: { current: new Set() },
            disabled: false,
            baseKey: 'management.schedules.scheduledPrefill',
            t: tWithValues,
            schedule: [
              {
                scheduleId: 's1',
                serviceId: 'Steam',
                name: 'My schedule',
                intervalHours: 12,
                customSchedule: null,
                enabled: true
              }
            ],
            getPersistentServiceId: () => 'Steam',
            setPendingKeys: (keys) => {
              pendingKeys = keys;
            },
            setPatches: (update) => {
              patches = typeof update === 'function' ? update(patches) : update;
            },
            setSchedule: () => undefined,
            setConfig: () => undefined,
            records: { current: new Map() },
            revision: { current: 0 },
            confirmRecord: () => undefined,
            refreshSchedule: async () => undefined,
            notifyError: (message, error) => notices.push({ message, error }),
            isUnansweredError,
            ApiService: api
          },
          {},
          utils
        );

        const timeoutsBefore = timeouts.length;
        const controllersBefore = controllers.length;
        const call = handler(...entry.args).then(() => {
          done = true;
        });
        await turns(4);

        const usedTimeouts = timeouts.slice(timeoutsBefore);
        const usedControllers = controllers.slice(controllersBefore);
        if (usedControllers.length === 0) {
          failures.push(
            `${entry.label}: request passed no timeout signal (pending=${JSON.stringify(pendingKeys)}, patches=${JSON.stringify(patches)}, notices=${JSON.stringify(notices)})`
          );
          continue;
        }

        usedControllers[0].abort(timeoutError());
        await call;
        await turns(2);

        if (!done) {
          failures.push(`${entry.label}: handler did not settle after timeout`);
        }
        if (usedTimeouts.some((ms) => !(ms > 0))) {
          failures.push(`${entry.label}: invalid timeout duration ${JSON.stringify(usedTimeouts)}`);
        }
        if (pendingKeys.length > 0) {
          failures.push(
            `${entry.label}: remained locked with pending=${JSON.stringify(pendingKeys)}`
          );
        }
        if (Object.keys(patches).length > 0) {
          failures.push(
            `${entry.label}: kept unsaved patch ${JSON.stringify(patches)} after timeout`
          );
        }
        const reportedNoAnswer =
          notices.length === 1 &&
          notices[0].message === entry.expectedTitle &&
          notices[0].error === NO_ANSWER_KEY;
        if (!reportedNoAnswer) {
          failures.push(
            `${entry.label}: expected (${entry.expectedTitle}, ${NO_ANSWER_KEY}), got ${JSON.stringify(notices)}`
          );
        }
      }
    })
  );

  assert.deepEqual(failures, [], failures.join('\n'));
});

test('schedule and status check failures report before a hung follow-up read finishes', async (testContext) => {
  const { timeouts, controllers } = stubTimeout(testContext);
  const api = await loadApi('unanswered-follow-up-reads');
  const scheduleUtils = await shippedUtils(SCHEDULES_SECTION, { '@/i18n': keyI18nUrl });
  const statusUtils = await shippedUtils(STATUS_CHECK_SECTION, { '@/i18n': keyI18nUrl });
  const failures = [];

  await quietConsole(async () => {
    const previousFetch = globalThis.fetch;
    const heldReads = [];
    globalThis.fetch = (url, options = {}) => {
      if (String(url).endsWith('/system/schedules') && (options.method ?? 'GET') === 'GET') {
        const read = deferred();
        heldReads.push(read);
        return read.promise;
      }
      return new Promise((_resolve, reject) => {
        options.signal?.addEventListener('abort', () => reject(options.signal.reason), {
          once: true
        });
      });
    };
    try {
      const intervalNotices = [];
      const fetchSchedules = bindLifted(
        liftHookCallback(SCHEDULES_SECTION, 'useCallback', 'ApiService.getSchedules()'),
        {
          mockMode: false,
          isFetchingRef: { current: null },
          pendingRefetchRef: { current: false },
          signalrGenerationRef: { current: 0 },
          ApiService: api,
          readSchedules: (rows) => rows,
          setSchedules: () => undefined,
          setError: () => undefined,
          getErrorMessage: (error) => error.message
        }
      );
      const handleIntervalChange = bindLifted(
        liftHookCallback(
          SCHEDULES_SECTION,
          'useCallback',
          'ApiService.updateSchedule(key, intervalHours)'
        ),
        {
          t: tWithValues,
          schedulesRef: {
            current: [{ key: 'steam', customSchedule: { expression: '0 2 * * *' } }]
          },
          ApiService: api,
          fetchSchedules,
          isUnansweredError,
          notifyError: (message, error) => intervalNotices.push({ message, error })
        },
        {},
        scheduleUtils
      );

      const controllersBefore = controllers.length;
      const intervalRun = handleIntervalChange('steam', 12);
      await turns(4);
      const intervalControllers = controllers.slice(controllersBefore);
      assert.ok(intervalControllers.length > 0, 'custom schedule PUT must set a timeout signal');
      intervalControllers[0].abort(timeoutError());
      await turns(6);

      const expectedIntervalTitle = withTarget(
        'management.schedules.runEvery',
        'management.schedules.services.steam.displayName'
      );
      if (
        intervalNotices.length !== 1 ||
        intervalNotices[0].message !== expectedIntervalTitle ||
        intervalNotices[0].error !== NO_ANSWER_KEY
      ) {
        failures.push(
          `handleIntervalChange: expected (${expectedIntervalTitle}, ${NO_ANSWER_KEY}) before GET /system/schedules (notices=${JSON.stringify(intervalNotices)}, pendingGets=${heldReads.length})`
        );
      }
      for (const read of heldReads) read.resolve(reply(200, []));
      await intervalRun;
    } finally {
      globalThis.fetch = previousFetch;
    }

    const scheduleCases = [
      {
        label: 'handleRunOnStartupChange',
        needle: 'ApiService.setScheduleRunOnStartup(key, runOnStartup)',
        makeApi: (error) => ({
          setScheduleRunOnStartup: async () => {
            throw error;
          }
        }),
        args: ['steam', true],
        expectedTitle: withTarget(
          'management.schedules.runOnStartup',
          'management.schedules.services.steam.displayName'
        )
      },
      {
        label: 'handleNotificationModeChange',
        needle: 'ApiService.setScheduleNotificationMode(key, mode)',
        makeApi: (error) => ({
          setScheduleNotificationMode: async () => {
            throw error;
          }
        }),
        args: ['steam', 'all'],
        expectedTitle: withTarget(
          'management.schedules.notificationsLabel',
          'management.schedules.services.steam.displayName'
        )
      },
      {
        label: 'handleNotificationDisplayModeChange',
        needle: 'ApiService.setScheduleNotificationDisplayMode(key, mode)',
        makeApi: (error) => ({
          setScheduleNotificationDisplayMode: async () => {
            throw error;
          },
          clearScheduleNotificationDisplayMode: async () => {
            throw error;
          }
        }),
        args: ['steam', 'full'],
        expectedTitle: withTarget(
          'management.schedules.notificationStyleLabel',
          'management.schedules.services.steam.displayName'
        )
      },
      {
        label: 'handleScanModeChange',
        needle: 'ApiService.setScheduleScanMode(key, mode)',
        makeApi: (error) => ({
          setScheduleScanMode: async () => {
            throw error;
          }
        }),
        args: ['gameDetection', 'full'],
        expectedTitle: withTarget(
          'management.schedules.services.gameDetection.scanModeLabel',
          'management.schedules.services.gameDetection.displayName'
        )
      },
      {
        label: 'handleDepotScanModeChange',
        needle: 'ApiService.setDepotScheduledScanMode(mode)',
        makeApi: (error) => ({
          setDepotScheduledScanMode: async () => {
            throw error;
          }
        }),
        args: ['full'],
        depot: true,
        expectedTitle: withTarget(
          'management.schedules.services.depotMapping.scanModeLabel',
          'management.schedules.services.depotMapping.displayName'
        )
      }
    ];

    for (const entry of scheduleCases) {
      for (const [ending, failure] of [
        ['refused', new Error('server refused')],
        ['unanswered', timeoutError()]
      ]) {
        const notices = [];
        const read = deferred();
        const handler = bindLifted(
          liftHookCallback(SCHEDULES_SECTION, 'useCallback', entry.needle),
          {
            t: tWithValues,
            defaultMode: 'compact',
            dropScheduleReads: () => undefined,
            setSchedules: () => undefined,
            fetchSchedules: () => read.promise,
            getDepotScanModeRequirement: () => null,
            crawlIncrementalModeRef: { current: true },
            updateProgress: () => undefined,
            toDepotScheduledScanModePayload: () => true,
            refreshProgress: () => read.promise,
            addNotification: (notice) => notices.push(notice),
            ApiService: entry.makeApi(failure),
            isUnansweredError,
            notifyError: (message, error) => notices.push({ message, error })
          },
          {},
          scheduleUtils
        );

        const running = handler(...entry.args);
        await turns(6);
        if (notices.length !== 1) {
          failures.push(
            `${entry.label} (${ending}): waited for hung follow-up read before notifying (notices=${JSON.stringify(notices)})`
          );
        } else if (
          ending === 'unanswered' &&
          (notices[0].message !== entry.expectedTitle || notices[0].error !== NO_ANSWER_KEY)
        ) {
          failures.push(
            `${entry.label} (unanswered): expected (${entry.expectedTitle}, ${NO_ANSWER_KEY}), got ${JSON.stringify(notices)}`
          );
        }
        read.resolve(undefined);
        await running;
      }
    }

    const statusSignals = [];
    const statusPending = [];
    const runErrors = [];
    const statusPreviousFetch = globalThis.fetch;
    globalThis.fetch = (_url, options = {}) => {
      statusSignals.push(options.signal);
      return new Promise((_resolve, reject) => {
        statusPending.push(reject);
        options.signal?.addEventListener('abort', () => reject(options.signal.reason), {
          once: true
        });
      });
    };
    try {
      const handleRun = bindLifted(
        liftHookCallback(STATUS_CHECK_SECTION, 'useCallback', 'runStatusCheck()'),
        {
          keys: 'management.sections.statusCheck',
          lastFinishedOperationRef: { current: null },
          statusVersionRef: { current: 0 },
          finishedOperationIdsRef: { current: new Set() },
          currentOperationRef: { current: null },
          clearCancel: () => undefined,
          setIsRunning: () => undefined,
          setProgress: () => undefined,
          setStatus: () => undefined,
          setRunError: (value) => runErrors.push(value),
          ApiError,
          ApiService: {
            runStatusCheck: async () => {
              throw new ApiError({
                message: 'server error',
                status: 500,
                kind: 'http',
                body: { error: 'server error' }
              });
            },
            // The failed run must wait on this read so a 409 or active sweep is not misreported,
            // so the shipped getStatusCheck call supplies the SAVE_TIMEOUT_MS deadline.
            getStatusCheck: () => api.getStatusCheck()
          },
          keepPickedMode: (current) => current,
          readCurrentStatus: () => api.getStatusCheck()
        },
        {},
        statusUtils
      );

      const timeoutsBefore = timeouts.length;
      const controllersBefore = controllers.length;
      const statusRun = handleRun();
      await turns(4);

      const statusTimeouts = timeouts.slice(timeoutsBefore);
      const statusControllers = controllers.slice(controllersBefore);
      if (
        statusSignals.length !== 1 ||
        !(statusSignals[0] instanceof AbortSignal) ||
        statusTimeouts.length !== 1 ||
        statusTimeouts[0] !== SAVE_TIMEOUT_MS ||
        statusControllers.length !== 1
      ) {
        failures.push(
          `StatusCheckSection handleRun: getStatusCheck did not pass AbortSignal.timeout(${SAVE_TIMEOUT_MS}) to fetch (signals=${statusSignals.length}, hasSignal=${statusSignals[0] instanceof AbortSignal}, timeouts=${JSON.stringify(statusTimeouts)})`
        );
      } else {
        statusControllers[0].abort(timeoutError());
        await statusRun;
        await turns(2);
        if (runErrors.length !== 1 || runErrors[0] === null) {
          failures.push(
            `StatusCheckSection handleRun: timed-out getStatusCheck did not set run error (runErrors=${JSON.stringify(runErrors)})`
          );
        }
      }
      for (const reject of statusPending) reject(new DOMException('cleaned up', 'AbortError'));
      await statusRun;
    } finally {
      globalThis.fetch = statusPreviousFetch;
    }
  });

  assert.deepEqual(failures, [], failures.join('\n'));
});

test('Full and Quick game cache detection report timeouts, offline errors, and 403 refusals while staying silent on abort', async () => {
  const cases = [
    { label: 'timeout', error: timeoutError(), expected: NO_ANSWER_KEY },
    {
      label: 'offline',
      error: new ApiError({ message: 'network', kind: 'network', status: 0, body: null }),
      expected: 'management.gameDetection.errors.startFailed'
    },
    {
      label: 'failed fetch',
      error: new TypeError('Failed to fetch'),
      expected: NO_ANSWER_KEY
    },
    {
      label: 'forbidden 403',
      error: new ApiError({ message: 'forbidden', kind: 'forbidden', status: 403, body: null }),
      expected: 'management.gameDetection.errors.startFailed'
    },
    {
      label: 'control 400',
      error: new ApiError({ message: 'refused', kind: 'http', status: 400, body: null }),
      expected: 'management.gameDetection.errors.startFailed'
    },
    {
      label: 'control 500',
      error: new ApiError({ message: 'server error', kind: 'http', status: 500, body: null }),
      expected: 'management.gameDetection.errors.startFailed'
    },
    {
      label: 'abort',
      error: new DOMException('canceled', 'AbortError'),
      expected: null
    }
  ];

  const failures = [];
  await quietConsole(async () => {
    const utils = await shippedUtils(GAME_DETECTOR, { '@/i18n': keyI18nUrl });
    for (const scan of [
      { forceRefresh: true, mode: 'full' },
      { forceRefresh: false, mode: 'incremental' }
    ]) {
      for (const entry of cases) {
        const notices = [];
        const loadingStates = [];
        const detectionInFlightRef = { current: false };
        const startDetection = bindLifted(
          liftHookCallback(
            GAME_DETECTOR,
            'useCallback',
            'ApiService.startGameCacheDetection(forceRefresh)'
          ),
          {
            mockMode: false,
            loading: false,
            t: tWithValues,
            addNotification: (notice) => notices.push({ message: notice.message, error: null }),
            notifyError: (message, error) => notices.push({ message, error }),
            detectionInFlightRef,
            setIsStartingDetection: (value) => loadingStates.push(value),
            setScanType: () => undefined,
            ApiService: {
              startGameCacheDetection: async () => {
                throw entry.error;
              }
            },
            ApiError,
            isAbortError,
            isUnansweredError
          },
          {},
          utils
        );

        await startDetection(scan.forceRefresh, scan.mode);

        if (detectionInFlightRef.current || loadingStates.at(-1) !== false) {
          failures.push(`${scan.mode} ${entry.label}: did not clear starting state`);
        }
        if (entry.expected === null) {
          if (notices.length !== 0) {
            failures.push(
              `${scan.mode} ${entry.label}: expected no notice, got ${JSON.stringify(notices)}`
            );
          }
          continue;
        }
        const expectedTitle = withTarget(
          scan.mode === 'full'
            ? 'management.gameDetection.fullScanButton'
            : 'management.gameDetection.quick',
          'management.gameDetection.titleShort'
        );
        const matched =
          notices.length === 1 &&
          (entry.expected === NO_ANSWER_KEY
            ? notices[0].message === expectedTitle && notices[0].error === NO_ANSWER_KEY
            : notices[0].message === entry.expected);
        if (!matched) {
          failures.push(
            `${scan.mode} ${entry.label}: expected ${entry.expected === NO_ANSWER_KEY ? `(${expectedTitle}, ${NO_ANSWER_KEY})` : entry.expected}, got ${JSON.stringify(notices)}`
          );
        }
      }
    }
  });

  assert.deepEqual(failures, [], failures.join('\n'));
});

test('batch removals that time out do not count the item as failed and report no answer across all three queues', async () => {
  const noAnswerText = t(NO_ANSWER_KEY);
  const queues = [
    {
      label: 'cache removal',
      method: 'runCacheRemoval',
      apiMethod: 'removeServiceFromCache',
      items: [
        { kind: 'service', service: { service_name: 'steam' } },
        { kind: 'service', service: { service_name: 'wsus' } }
      ],
      partialFailureKey: 'management.sections.data.gameCacheRemoveAllCompleteWithFailures',
      canceledWithFailuresKey: 'management.sections.data.gameCacheRemoveAllCanceledWithFailures'
    },
    {
      label: 'evicted removal',
      method: 'runEvictedRemoval',
      apiMethod: 'removeEvictedForService',
      items: [
        { kind: 'service', service: { service_name: 'steam' } },
        { kind: 'service', service: { service_name: 'wsus' } }
      ],
      partialFailureKey: 'management.sections.data.evictionRemoveSelectedCompleteWithFailures',
      canceledWithFailuresKey: 'management.sections.data.evictionRemoveSelectedCanceledWithFailures'
    },
    {
      label: 'log removal',
      method: 'runLogRemoval',
      apiMethod: 'removeServiceFromDatasourceLogs',
      items: [
        { datasource: 'primary', service: 'steam' },
        { datasource: 'primary', service: 'wsus' }
      ],
      partialFailureKey: 'management.batchSelect.batchCompleteWithFailures',
      canceledWithFailuresKey: 'management.batchSelect.batchCanceledWithFailures'
    }
  ];

  const failures = [];
  for (const queue of queues) {
    // Single item times out.
    {
      const page = mountBulkRemoval({
        [queue.apiMethod]: async () => {
          throw timeoutError();
        }
      });
      await page.shown()[queue.method]([queue.items[0]], {});
      const card = page.card();
      const text = `${card.message ?? ''} ${card.detailMessage ?? ''}`;
      if (
        card.status === 'failed' ||
        card.message === t(queue.partialFailureKey, { count: 0, failed: 1, total: 1 }) ||
        !text.includes(noAnswerText) ||
        card.details?.failedWithoutRun === true
      ) {
        failures.push(
          `${queue.label} (single timeout): status=${card.status}, message=${JSON.stringify(card.message)}, detail=${JSON.stringify(card.detailMessage)}, failedWithoutRun=${String(card.details?.failedWithoutRun)}`
        );
      }
    }

    // First item completes, second item times out.
    {
      let calls = 0;
      const page = mountBulkRemoval({
        [queue.apiMethod]: async () => {
          calls += 1;
          if (calls === 2) throw timeoutError();
          return { operationId: 'run-1', status: 'running' };
        }
      });
      const running = page.shown()[queue.method](queue.items, {});
      await turns(5);
      page.runEnds.get('run-1')({ operationId: 'run-1', status: 'completed' });
      await running;
      const card = page.card();
      const text = `${card.message ?? ''} ${card.detailMessage ?? ''}`;
      if (
        card.message === t(queue.partialFailureKey, { count: 1, failed: 1, total: 2 }) ||
        !text.includes(noAnswerText)
      ) {
        failures.push(
          `${queue.label} (second timeout): status=${card.status}, message=${JSON.stringify(card.message)}, detail=${JSON.stringify(card.detailMessage)}`
        );
      }
    }

    // Both orders of X pressed and first request timing out.
    for (const order of ordersOf(['X pressed', 'first request times out'])) {
      const firstRequest = deferred();
      let calls = 0;
      const page = mountBulkRemoval({
        [queue.apiMethod]: () => {
          calls += 1;
          if (calls === 1) return firstRequest.promise;
          return Promise.resolve({ operationId: `run-${calls}`, status: 'running' });
        }
      });
      const running = page.shown()[queue.method](queue.items, {});
      await turns(5);

      const steps = {
        'X pressed': () => page.pressX(),
        'first request times out': () => firstRequest.reject(timeoutError())
      };
      for (const step of order) {
        steps[step]();
        await turns(5);
        page.shown();
        await turns(5);
      }
      for (const [operationId, end] of page.runEnds) {
        end({ operationId, status: 'canceled' });
      }
      await running;

      const card = page.card();
      const text = `${card.message ?? ''} ${card.detailMessage ?? ''}`;
      if (
        card.status === 'failed' ||
        card.message === t(queue.canceledWithFailuresKey, { count: 0, failed: 1, total: 2 }) ||
        !text.includes(noAnswerText) ||
        card.details?.failedWithoutRun === true
      ) {
        failures.push(
          `${queue.label} (${order.join(' then ')}): status=${card.status}, message=${JSON.stringify(card.message)}, detail=${JSON.stringify(card.detailMessage)}, failedWithoutRun=${String(card.details?.failedWithoutRun)}`
        );
      }
    }
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});

test('AccessSetup save for the method already in use reports no answer on timeout or a lost connection while startOidc keeps Request timed out', async () => {
  const unchangedStatus = {
    ...signedInAnswer('session-under-test', true),
    isMainAdmin: true,
    accountMode: 'apiKeyPassword',
    authenticationEnabled: true,
    authenticationSetupRequired: false,
    loginServices: [],
    incompleteLoginServices: [],
    ownerLoginServices: [],
    loginSetupPending: false,
    oidcPending: false,
    pendingLoginKind: null
  };
  const noAnswerText = english(NO_ANSWER_KEY);
  const timeoutText = english(TIMEOUT_KEY);
  const utils = await shippedUtils(ACCESS_SETUP);
  const previousFetch = globalThis.fetch;
  let lost = timeoutError;
  globalThis.fetch = async (url) => {
    if (String(url).endsWith('/api/auth/status')) return reply(200, unchangedStatus);
    throw lost();
  };

  const failures = [];
  try {
    const authService = await loadAuthService('en');
    await quietConsole(async () => {
      for (const entry of [
        {
          label: 'configureAccess after a lost connection',
          lost: LOST_ANSWERS['the connection broke'],
          confirmedCount: undefined,
          bindings: { mode: 'apiKeyPassword', accountMode: 'apiKeyPassword' },
          read: (calls) => calls.errors.at(-1),
          expected: noAnswerText
        },
        {
          label: 'configureAccess without wipe confirm',
          confirmedCount: undefined,
          bindings: { mode: 'apiKeyPassword', accountMode: 'apiKeyPassword' },
          read: (calls) => calls.errors.at(-1),
          expected: noAnswerText
        },
        {
          label: 'configureAccess with wipe confirm',
          confirmedCount: 2,
          bindings: { mode: 'apiKeyPassword', accountMode: 'apiKeyPassword' },
          read: (calls) => calls.wipeErrors.at(-1),
          expected: noAnswerText
        },
        {
          label: 'startOidc control',
          confirmedCount: undefined,
          bindings: {
            mode: 'oidc',
            accountMode: 'oidc',
            needsSignIn: true,
            ownerSso: true,
            ownerService: null
          },
          read: (calls) => calls.errors.at(-1),
          expected: timeoutText
        }
      ]) {
        lost = entry.lost ?? timeoutError;
        const { save, calls } = saveHarness(
          () => ({}),
          {
            authService,
            refreshAuth: () => authService.checkAuth(),
            refreshSetupStatus: async () => undefined,
            showToast: () => undefined,
            getErrorMessage: utils('getErrorMessage'),
            t: english,
            ...entry.bindings
          },
          utils
        );
        await save(entry.confirmedCount);
        await turns(6);
        const shown = entry.read(calls);
        if (shown !== entry.expected || calls.closed !== 0) {
          failures.push(
            `${entry.label}: expected ${JSON.stringify(entry.expected)} with closed=0, got ${JSON.stringify(shown)} with closed=${calls.closed}`
          );
        }
      }
    });
  } finally {
    globalThis.fetch = previousFetch;
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});
