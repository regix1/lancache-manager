import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { quietConsole } from './component-hooks.mjs';
import {
  bindLifted,
  findSoleNode,
  liftHookCallback,
  loadApi,
  parseSource
} from './transpile-module.mjs';
import { failedAttempt, shownText } from './failure-attempt.mjs';

/**
 * Run All fans a trigger out across every schedule. Each service's own lifecycle or retained-run
 * notice is the acknowledgment owner, so the HTTP response never adds an aggregate success,
 * waiting, held or skipped toast beside those notices. The button still waits for the request,
 * refreshes schedules, flashes the rows and clears its pending state; a real request failure stays
 * in the open dialog and logs silently through notifyError ({ silent: true }) with no duplicate popup.
 *
 * The handler is a callback inside a component, so its branch and its message are lifted out of
 * the file that ships and run here.
 */

const SCHEDULES = 'src/components/features/management/schedules/SchedulesSection.tsx';
const runAllSource = liftHookCallback(SCHEDULES, 'useCallback', 'ApiService.runAllSchedules()');

const runAll = async ({ response, failure } = {}) => {
  const calls = [];
  const notices = [];
  const errors = [];
  const running = [];
  const confirmations = [];
  const shownErrors = [];
  const handler = bindLifted(runAllSource, {
    ApiService: {
      runAllSchedules: async () => {
        calls.push('request');
        if (failure) throw failure;
        return response;
      }
    },
    fetchSchedules: async () => calls.push('refresh'),
    flashAll: () => calls.push('flash'),
    addNotification: (notice) => notices.push(notice),
    notifyError: (message, error, options) => errors.push({ message, error, options }),
    t: (key) => key,
    setRunningAll: (value) => running.push(value),
    setRunAllConfirmOpen: (value) => confirmations.push(value),
    setRunAllError: (update) => shownErrors.push(shownText(update)),
    failedAttempt,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message
  });

  await handler();
  return { calls, notices, errors, running, confirmations, shownErrors };
};

test('result fixtures without follow-up runs rely only on per-service acknowledgments', async () => {
  for (const response of [
    { triggeredCount: 4, alreadyRunningCount: 0, skippedCount: 0 },
    {
      triggeredCount: 1,
      alreadyRunningCount: 0,
      skippedCount: 3,
      skippedReason: 'management.schedules.waitingUntilCacheFree'
    }
  ]) {
    const result = await runAll({ response });
    assert.deepEqual(result.calls, ['request', 'refresh', 'flash']);
    assert.deepEqual(result.notices, [], 'the HTTP fan-out adds no aggregate acknowledgment');
    assert.deepEqual(result.running, [true, false]);
    assert.deepEqual(result.confirmations, [false]);
  }
});

test('a Run All request failure keeps the dialog open with the reason inside and ends the spinner', async () => {
  const failure = new Error('Run All transport failed');
  const result = await runAll({ failure });

  assert.deepEqual(result.calls, ['request']);
  assert.deepEqual(result.notices, []);
  assert.deepEqual(result.errors, [
    { message: 'management.schedules.runAllFailed', error: failure, options: { silent: true } }
  ]);
  assert.deepEqual(result.running, [true, false]);
  assert.deepEqual(result.confirmations, []);
  assert.deepEqual(result.shownErrors, ['Run All transport failed']);
});

const fetchSchedulesSource = liftHookCallback(
  SCHEDULES,
  'useCallback',
  'ApiService.getSchedules()'
);

const fetchSchedulesWith = (getSchedules, generation) => {
  const errors = [];
  const shown = [];
  const fetchSchedules = bindLifted(fetchSchedulesSource, {
    mockMode: false,
    isFetchingRef: { current: false },
    pendingRefetchRef: { current: false },
    signalrGenerationRef: generation,
    ApiService: { getSchedules },
    setSchedules: (value) => shown.push(value),
    setError: (value) => errors.push(value),
    getErrorMessage: (error) => `reason: ${error.message}`
  });
  return { fetchSchedules, errors, shown };
};

test('a failed schedules refresh is reported with its reason while rows are on screen', async () => {
  const { fetchSchedules, errors, shown } = fetchSchedulesWith(
    async () => {
      throw new Error('server down');
    },
    { current: 0 }
  );

  await fetchSchedules();

  assert.deepEqual(errors, ['reason: server down']);
  assert.deepEqual(shown, [], 'the rows already on screen stay under the box');
});

test('a schedules read that fails after a live push leaves the pushed list without an error', async () => {
  const generation = { current: 0 };
  const { fetchSchedules, errors } = fetchSchedulesWith(async () => {
    generation.current += 1;
    throw new Error('server down');
  }, generation);

  await fetchSchedules();

  assert.deepEqual(errors, []);
});

test('a failed interval change refetches the schedules and raises one titled popup', async () => {
  const failure = new Error('server refused');
  const calls = [];
  const errors = [];
  const changeInterval = bindLifted(
    liftHookCallback(SCHEDULES, 'useCallback', 'ApiService.updateSchedule(key, intervalHours)'),
    {
      schedulesRef: {
        current: [{ key: 'cacheReconciliation', customSchedule: { days: [1] }, runOnStartup: true }]
      },
      ApiService: {
        setScheduleCustomSchedule: async (key, schedule) =>
          calls.push(['clearCustom', key, schedule]),
        updateSchedule: async () => {
          calls.push(['interval']);
          throw failure;
        },
        setScheduleRunOnStartup: async () => calls.push(['runOnStartup'])
      },
      fetchSchedules: async () => calls.push(['refresh']),
      isTimeoutError: () => false,
      notifyError: (message, error) => errors.push({ message, error }),
      t: (key, options) => (options ? `${key}(${options.service})` : key)
    }
  );

  await changeInterval('cacheReconciliation', 6);

  // The custom schedule stays until the interval is stored. Part of the change may be stored, so the
  // row has to be read back.
  assert.deepEqual(calls, [['interval'], ['refresh']]);
  assert.deepEqual(errors, [
    {
      message:
        'management.schedules.intervalFailed(management.schedules.services.cacheReconciliation.displayName)',
      error: failure
    }
  ]);
});

/**
 * Four Management sections read the scan gate, and two cards read the cached detection, so one
 * mount and every announcement would ask the server the same question several times. The service
 * shares the read that is out, unless it began before the change its caller asks for.
 */
for (const [name, path] of [
  ['getCacheScanBlocked', '/api/speeds/scan-blocked'],
  ['getCachedGameDetection', '/api/games/detect/cached']
])
  test(`${name} shares a read, but not one from before a change`, async (t) => {
    const api = await loadApi(name);
    assert.equal(
      api[name].length,
      1,
      'a shared promise cannot honor one caller’s AbortSignal without canceling the others'
    );
    const requests = [];
    t.mock.method(globalThis, 'fetch', (url) => {
      const request = Promise.withResolvers();
      requests.push({ url, ...request });
      return request.promise;
    });
    const answer = (index, value) => requests[index].resolve(Response.json({ value }));
    /** Lets the clock move on, so that a later change is later than every read so far. */
    const later = () => new Promise((resolve) => setTimeout(resolve, 5));

    const mounted = [api[name](), api[name]()];
    assert.equal(requests.length, 1, 'two parts that mount together send one request');
    assert.equal(requests[0].url, path);

    await later();
    const heard = [api[name](performance.now()), api[name](performance.now())];
    assert.equal(requests.length, 2, 'two listeners of one event send one new request at once');

    await later();
    const changedAt = performance.now();
    await later();
    const firstTimer = api[name](changedAt);
    await later();
    const secondTimer = api[name](changedAt);
    assert.equal(requests.length, 3, 'two timers set by one event send one new request');

    answer(0, 'oldest');
    assert.deepEqual(await Promise.all(mounted), [{ value: 'oldest' }, { value: 'oldest' }]);
    const joined = api[name]();
    assert.equal(requests.length, 3, 'the end of an older read leaves the newest one shared');

    answer(2, 'newest');
    assert.deepEqual(await Promise.all([firstTimer, secondTimer, joined]), [
      { value: 'newest' },
      { value: 'newest' },
      { value: 'newest' }
    ]);
    answer(1, 'middle');
    assert.deepEqual(await Promise.all(heard), [{ value: 'middle' }, { value: 'middle' }]);

    const failing = api[name]();
    assert.equal(requests.length, 4, 'a read after the last one ended is a new request');
    requests[3].reject(new Error('offline'));
    await quietConsole(() => assert.rejects(failing, /offline/));
    const afterFailure = api[name]();
    assert.equal(requests.length, 5, 'a failed read is not kept for the next caller');
    answer(4, 'again');
    assert.deepEqual(await afterFailure, { value: 'again' });
  });

// A run this browser did not start already shows its running dot and label, so Run Now keeps its
// Play icon (disabled) and spins only for this browser's own click.
test('Run Now spins only for this browser own pending click', () => {
  const page = parseSource(SCHEDULES, typescript.ScriptKind.TSX);
  const runningElsewhere = { isRunningDot: true, isRunningOrPending: true, isPendingRun: false };
  const ownClick = { isRunningDot: false, isRunningOrPending: true, isPendingRun: true };

  const rowButton = findSoleNode(
    page,
    'schedule row Run Now content',
    (node) =>
      typescript.isConditionalExpression(node) &&
      node.whenTrue.getText(page).includes('<LoadingSpinner') &&
      node.whenFalse.getText(page).includes('schedule-run-icon')
  );
  const rowSpins = (state) =>
    Boolean(bindLifted(`() => (${rowButton.condition.getText(page)})`, state)());
  assert.equal(rowSpins(runningElsewhere), false, 'the dot and label already say Running');
  assert.equal(rowSpins(ownClick), true);

  const cardLoading = findSoleNode(
    page,
    'scheduled prefill card Run Now loading',
    (node) => typescript.isJsxAttribute(node) && node.name.getText(page) === 'runNowLoading'
  );
  const cardSpins = (state) =>
    Boolean(bindLifted(`() => (${cardLoading.initializer.expression.getText(page)})`, state)());
  assert.equal(cardSpins(runningElsewhere), false, 'the card dot already says Running');
  assert.equal(cardSpins(ownClick), true);
});
