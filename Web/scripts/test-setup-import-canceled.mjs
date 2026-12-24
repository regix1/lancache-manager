import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount } from './component-hooks.mjs';
import { buttonLabeled, ofType, textsIn } from './component-tree.mjs';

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
  IMPORT_CANCELED_STAGE_KEY: CANCELED
};

/** The setup's import step after a passed check, with one import answered by `stageKey`. */
const runImport = async (stageKey) => {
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
  const hub = eventHub();
  let page;
  const form = mount(
    'src/components/features/management/data/DatabaseImportForm.tsx',
    'DatabaseImportForm',
    {
      ...shared,
      useSignalR: () => hub,
      noAutofill: {},
      formatCount: String,
      ApiService: {
        validateMigrationConnection: (...args) => page.held('check')(...args),
        importFromLancacheManager: (...args) => page.held('import')(...args)
      }
    }
  );
  page = heldPage(() => form.draw(props), form.unmount);
  for (const [label, answer] of [
    [BUTTONS[0], { valid: true, message: '', stageKey: 'ok', recordCount: 3 }],
    [BUTTONS[1], { message: '', stageKey, totalRecords: 3, imported: 1, skipped: 0, errors: 0 }]
  ]) {
    buttonLabeled(page.drawOnce(), label).props.onClick();
    await page.settle();
    await page.answer([page.reads[0]], answer);
  }
  const tree = page.drawOnce();
  return {
    buttons: BUTTONS.filter((label) => buttonLabeled(tree, label) !== undefined),
    note: textsIn(tree).includes(NOTE),
    locked: ofType(tree, 'PostgresConnectionFields')[0].props.disabled,
    color: ofType(tree, 'Alert').find((alert) => alert.props.title === stageKey).props.color,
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
