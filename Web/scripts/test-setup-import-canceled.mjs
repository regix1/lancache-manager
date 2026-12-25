import assert from 'node:assert/strict';
import test from 'node:test';
import { mount } from './component-hooks.mjs';
import { buttonLabeled, ofType, textsIn } from './component-tree.mjs';
import { openImportForm } from './database-import-form.mjs';
import { ApiError, isUnansweredError } from './failure-attempt.mjs';
import { make } from './transpile-module.mjs';

/**
 * The import step of the setup: a canceled import leaves the step open and its form usable, and a
 * completed one moves the setup on after two seconds.
 */

const CANCELED = 'management.database.import.canceledWithCount';
const COMPLETED = 'management.database.import.completed';
const BUTTONS = [
  'initialization.importHistorical.validate',
  'management.dataImporter.buttons.importRecords',
  'initialization.importHistorical.skip'
];
const NOTE = 'initialization.importHistorical.skipNotice';

const shared = {
  useTranslation: () => ({ t: (key) => key }),
  IMPORT_CANCELED_STAGE_KEY: CANCELED,
  VARIANT_BY_STATUS: make('src/utils/statusVariant.ts', 'VARIANT_BY_STATUS', {})
};

/** Answers the import request that is out on `page` with an ending that has `stageKey`. */
const answered = (stageKey) => (page) =>
  page.answer([page.reads[0]], {
    message: '',
    stageKey,
    totalRecords: 3,
    imported: 1,
    skipped: 0,
    errors: 0
  });

/** Ends the import request with a proxy's 504; the server then announces `ending`, twice. */
const lostThenAnnounced = (ending) => async (page) => {
  const [request] = page.reads.splice(0);
  request.reject(
    new ApiError({ status: 504, kind: 'http', body: null, message: 'HTTP 504: Gateway Timeout' })
  );
  await page.settle();
  await page.answer(page.reads.slice(0), { isProcessing: true, operationId: 'run' });
  for (let time = 0; time < 2; time += 1) {
    page.hub.deliver('DataImportComplete', { operationId: 'run', ...ending });
    await page.settle();
  }
};

/** The setup's import step after a passed check, with one import that `end` ends. */
const runImport = async (stageKey, end = answered(stageKey)) => {
  let movedOn = 0;
  const step = mount(
    'src/components/initialization/steps/ImportHistoricalDataStep.tsx',
    'ImportHistoricalDataStep',
    shared
  );
  const [{ props }] = ofType(
    step.draw({ onComplete: () => (movedOn += 1), onSkip: () => undefined }),
    'DatabaseImportForm'
  );
  const page = await openImportForm(props, {
    ...shared,
    isUnansweredError,
    ApiError,
    useTimeoutCallback: () => () => undefined,
    ApiService: { getDatabaseImportStatus: (...args) => page.held('status')(...args) }
  });
  await page.check();
  await page.startImport();
  await end(page);
  const tree = page.drawOnce();
  return {
    buttons: BUTTONS.filter((label) => buttonLabeled(tree, label) !== undefined),
    note: textsIn(tree).includes(NOTE),
    locked: ofType(tree, 'PostgresConnectionFields')[0].props.disabled,
    color: ofType(tree, 'Alert').find(
      (alert) => alert.props.title === stageKey || textsIn(alert).includes(stageKey)
    )?.props.color,
    movedOn: () => movedOn
  };
};

test('a canceled import can be tried again in the setup', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { movedOn, ...form } = await runImport(CANCELED);
  t.mock.timers.tick(2000);
  assert.deepEqual(
    { ...form, movedOn: movedOn() },
    { buttons: BUTTONS, note: true, locked: false, color: 'warning', movedOn: 0 }
  );
});

test('a completed import locks the form and moves the setup on after two seconds', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const { movedOn, ...form } = await runImport(COMPLETED);
  assert.deepEqual(form, { buttons: [], note: false, locked: true, color: 'success' });
  t.mock.timers.tick(1999);
  assert.equal(movedOn(), 0);
  t.mock.timers.tick(1);
  assert.equal(movedOn(), 1);
});

test('an import whose request got no answer moves the setup on once, and only when it finished', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const counts = { recordsImported: 1, recordsSkipped: 0, recordsErrors: 0, totalRecords: 3 };
  const success = { success: true, stageKey: COMPLETED };
  const canceled = { success: false, canceled: true, stageKey: 'signalr.dataImport.canceled' };
  const failed = { success: false, stageKey: 'signalr.dataImport.failed' };
  const free = { buttons: BUTTONS, note: true, locked: false };
  const locked = { buttons: [], note: false, locked: true };
  for (const [shown, ending, expected] of [
    [COMPLETED, { ...success, ...counts }, { ...locked, color: 'success', movedOn: 1 }],
    ['signalr.generic.complete', success, { ...locked, color: 'success', movedOn: 1 }],
    [CANCELED, { ...canceled, ...counts }, { ...free, color: 'warning', movedOn: 0 }],
    [canceled.stageKey, canceled, { ...free, color: 'neutral', movedOn: 0 }],
    [failed.stageKey, failed, { ...free, color: 'error', movedOn: 0 }]
  ]) {
    const { movedOn, ...form } = await runImport(shown, lostThenAnnounced(ending));
    t.mock.timers.tick(10_000);
    assert.deepEqual({ ...form, movedOn: movedOn() }, expected, shown);
  }
});
