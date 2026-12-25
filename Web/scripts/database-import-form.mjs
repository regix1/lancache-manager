import assert from 'node:assert/strict';
import { eventHub, heldPage, mount } from './component-hooks.mjs';
import { buttonLabeled, ofType } from './component-tree.mjs';

const VALIDATE = 'initialization.importHistorical.validate';
const IMPORT = 'management.dataImporter.buttons.importRecords';

/**
 * The shipped database import form with the `props` its parent gives it; `reads` holds each check
 * and import it sends. `bindings` add to or replace the stand-ins, and an `ApiService` in them adds
 * its calls to the check and the import. Moved from `test-database-import-form.mjs`.
 */
export const openImportForm = async (props, { ApiService, ...bindings } = {}) => {
  const hub = eventHub();
  let page;
  const form = mount(
    'src/components/features/management/data/DatabaseImportForm.tsx',
    'DatabaseImportForm',
    {
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => hub,
      noAutofill: {},
      formatCount: String,
      getErrorMessage: (error) => error.message,
      ApiService: {
        validateMigrationConnection: (...args) => page.held('check')(...args),
        importFromLancacheManager: (...args) => page.held('import')(...args),
        ...ApiService
      },
      ...bindings
    }
  );
  page = heldPage(() => form.draw(props), form.unmount);
  const fields = () => ofType(page.drawOnce(), 'PostgresConnectionFields')[0].props;
  const button = (label) => buttonLabeled(page.drawOnce(), label);
  const press = async (label) => {
    assert.ok(button(label), `the form draws no ${label} button`);
    assert.ok(!button(label).props.disabled, `the ${label} button is off`);
    button(label).props.onClick();
    await page.settle();
  };
  /** Clicks `label` and answers the request it sends; returns the connection string sent. */
  const send = async (label, answer) => {
    await press(label);
    const [request] = page.reads;
    await page.answer([request], answer);
    return request.args[0];
  };
  await page.settle();
  return {
    ...page,
    hub,
    fields,
    button,
    check: () => send(VALIDATE, { valid: true, message: '', stageKey: 'ok', recordCount: 3 }),
    /** Clicks Import and leaves its request out. */
    startImport: () => press(IMPORT),
    runImport: (answer) => send(IMPORT, answer)
  };
};
