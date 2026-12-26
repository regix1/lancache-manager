import assert from 'node:assert/strict';
import test from 'node:test';
import { ApiError, failedWith, loadApiService, slot } from './failure-attempt.mjs';
import { LOST_ANSWERS, refusedChange } from './lost-answers.mjs';
import { normalizePath, sourceFiles } from './source-contracts.mjs';
import {
  bindLifted,
  compileTree,
  liftConstArrow,
  loadPreferencesService,
  moduleUrl
} from './transpile-module.mjs';

/**
 * A change whose answer never came may have been stored, whether the time ran out, the connection
 * broke, a gateway answered in the server's place or the answer could not be read. None of these
 * may be called failed. A refusal may, also when its answer names no reason.
 */

const NO_ANSWER = 'common.errors.changeNoAnswer';
const TITLE = 'Failed to save';

const answer = (status, kind = 'http') =>
  new ApiError({ status, kind, body: null, message: `HTTP ${status}` });

const NOT_ANSWERED = {
  ...Object.fromEntries(Object.entries(LOST_ANSWERS).map(([name, make]) => [name, make()])),
  'an empty 503': answer(503),
  'an empty 504': answer(504),
  'a gateway page with status 522': answer(522),
  'a 200 that cannot be read': answer(200, 'parse')
};

const REFUSED = {
  'a 400 with a reason': refusedChange(),
  'a 503 with a reason': new ApiError({
    status: 503,
    kind: 'http',
    body: { error: 'Busy' },
    message: 'Busy'
  }),
  ...Object.fromEntries(
    [400, 401, 403, 404, 409, 500, 501].map((status) => [`an empty ${status}`, answer(status)])
  )
};

const i18n = moduleUrl('export default { t: (key) => key };');
const errors = await import(await compileTree('../src/utils/error.ts', { '@/i18n': i18n }));

test('a change without an answer is not called failed, and a refused one is', () => {
  const wrong = [];
  for (const [name, error] of Object.entries(NOT_ANSWERED)) {
    const { title, text } = errors.changeFailure(TITLE, error);
    const unanswered = errors.isUnansweredError(error);
    if (title !== undefined || text !== NO_ANSWER || !unanswered)
      wrong.push(`${name}: ${title} / ${text}, counted as unanswered: ${unanswered}`);
  }
  for (const [name, error] of Object.entries(REFUSED)) {
    const { title, text } = errors.changeFailure(TITLE, error);
    const unanswered = errors.isUnansweredError(error);
    if (title !== TITLE || text === NO_ANSWER || unanswered)
      wrong.push(`${name}: ${title} / ${text}, counted as unanswered: ${unanswered}`);
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

const empty = (status) => async () => new Response(null, { status });
/** What `fetch` does with a change whose answer is lost, by what went wrong. */
const LOST_ON_THE_WAY = {
  'the time limit': () => Promise.reject(LOST_ANSWERS['the answer took too long']()),
  'a broken connection': () => Promise.reject(LOST_ANSWERS['the connection broke']()),
  'a 200 that cannot be read': async () => new Response('<html></html>', { status: 200 }),
  'an empty 502': empty(502),
  'an empty 503': empty(503),
  'an empty 504': empty(504),
  'a gateway page with status 522': async () => new Response('<html></html>', { status: 522 })
};
const REFUSED_BY_THE_SERVER = Object.fromEntries(
  [400, 401, 403, 404, 409, 500].map((status) => [`an empty ${status}`, empty(status)])
);

const ApiService = await loadApiService(i18n);

const SCHEDULE = { serviceKey: 'steam', scheduleId: 'nightly' };

/**
 * The confirm handler of three dialogs, the title of its failure, the setter that shows it and what
 * the handler reads. A schedule that is gone is deleted, and no answer body is read for it.
 */
const DIALOGS = {
  'clearing the cache': {
    file: 'src/components/features/management/cache/CacheManager.tsx',
    handler: 'startCacheClear',
    title: 'management.cache.errors.startCacheClearing',
    setter: 'setClearCacheError',
    reads: {
      cacheOperationInProgressRef: { current: false },
      clearingTargetMissing: false,
      clearingDatasource: null,
      showConfirmModalRef: { current: true }
    }
  },
  'clearing a table': {
    file: 'src/components/features/management/sections/DataSection.tsx',
    handler: 'confirmClear',
    title: 'management.database.errors.failedToClear',
    setter: 'setClearError',
    reads: {
      clearInProgressRef: { current: false },
      authMode: 'authenticated',
      selectedTables: ['Events'],
      showClearModalRef: { current: true }
    }
  },
  'deleting a prefill schedule': {
    file: 'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx',
    handler: 'remove',
    title: 'schedule.deleteFailed',
    setter: 'setDeleteFailure',
    reads: {
      baseKey: 'schedule',
      deleteTarget: SCHEDULE,
      deleteTargetRef: { current: SCHEDULE },
      getPersistentServiceId: (service) => service,
      records: { current: new Map() },
      revision: { current: 0 },
      rowRefs: { current: new Map() },
      addTriggerRef: { current: null },
      actionsRef: { current: null }
    },
    done: ['a 200 that cannot be read', 'an empty 404']
  }
};

test('a dialog names no failure for a change that got no answer, and names it for a refused one', async (t) => {
  t.mock.method(console, 'error', () => undefined);
  t.mock.method(console, 'warn', () => undefined);
  // A 401 tells the page to read the sign-in state again.
  const shippedWindow = globalThis.window;
  globalThis.window = new EventTarget();
  t.after(() => {
    globalThis.window = shippedWindow;
  });
  const wrong = [];
  for (const [dialog, { file, handler, title, setter, reads, done = [] }] of Object.entries(
    DIALOGS
  )) {
    for (const [answers, unanswered] of [
      [LOST_ON_THE_WAY, true],
      [REFUSED_BY_THE_SERVER, false]
    ]) {
      for (const [name, respond] of Object.entries(answers)) {
        t.mock.method(globalThis, 'fetch', respond);
        const failure = slot(null);
        const confirm = bindLifted(
          liftConstArrow(file, handler),
          {
            ...reads,
            ApiService,
            changeFailure: errors.changeFailure,
            isUnansweredError: errors.isUnansweredError,
            failedWith,
            t: (key) => key,
            pending: { current: new Set() },
            [setter]: failure.set
          },
          {},
          () => () => undefined
        );
        await confirm();
        const shown = failure.value;
        const right = done.includes(name)
          ? shown === null
          : shown !== null &&
            shown.title === (unanswered ? undefined : title) &&
            (shown.text === NO_ANSWER) === unanswered;
        if (!right) wrong.push(`${dialog}, ${name}: ${shown?.title} / ${shown?.text}`);
      }
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('a preference save says whether its answer was lost or it was refused', async (t) => {
  t.mock.method(console, 'error', () => undefined);
  const { preferencesService } = await loadPreferencesService();
  for (const [respond, expected] of [
    [() => Promise.reject(LOST_ANSWERS['the connection broke']()), 'noAnswer'],
    [async () => new Response(null, { status: 502 }), 'noAnswer'],
    [async () => new Response(null, { status: 400 }), 'failed'],
    [async () => new Response(null, { status: 500 }), 'failed'],
    [async () => new Response(null, { status: 204 }), 'saved']
  ]) {
    t.mock.method(globalThis, 'fetch', respond);
    assert.equal(await preferencesService.setPreference('sharpCorners', true), expected);
  }
});

/** Each asks about the time limit alone: it reads something, or it words the failure of a sign-in. */
const TIME_LIMIT_ONLY = [
  'src/App.tsx',
  'src/contexts/SetupStatusContext.tsx',
  'src/services/auth.service.ts',
  'src/utils/error.ts',
  'src/utils/fetchTimeout.ts'
];

test('a change is asked for a missing answer, not only for the time limit', () => {
  const askingForTheLimit = sourceFiles()
    .filter(({ text }) => text.includes('isTimeoutError'))
    .map(({ file }) => normalizePath(file).split('/Web/').at(-1))
    .filter((file) => file.startsWith('src/'))
    .sort();
  assert.deepEqual(askingForTheLimit, TIME_LIMIT_ONLY);
});
