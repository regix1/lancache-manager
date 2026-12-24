import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount } from './component-hooks.mjs';
import { buttonLabeled, ofType } from './component-tree.mjs';

/**
 * The database import form on Management > Data: the connection it sends is the one that was typed,
 * and once an import has ended the form is ready for the next one.
 */

const FOLDER = 'src/components/features/management/data';
const VALIDATE = 'initialization.importHistorical.validate';
const IMPORT = 'management.dataImporter.buttons.importRecords';

const useTranslation = () => ({ t: (key) => key });

/** The form with the props the Data page gives it; `reads` holds each check and import it sends. */
const openForm = async () => {
  const card = mount(`${FOLDER}/DataImporter.tsx`, 'DataImporter', { useTranslation });
  const [{ props }] = ofType(
    card.draw({ isAdmin: true, mockMode: false, onDataRefresh: () => undefined }),
    'DatabaseImportForm'
  );
  const hub = eventHub();
  let page;
  const form = mount(`${FOLDER}/DatabaseImportForm.tsx`, 'DatabaseImportForm', {
    useTranslation,
    useSignalR: () => hub,
    noAutofill: {},
    formatCount: String,
    getErrorMessage: (error) => error.message,
    ApiService: {
      validateMigrationConnection: (...args) => page.held('check')(...args),
      importFromLancacheManager: (...args) => page.held('import')(...args)
    }
  });
  page = heldPage(() => form.draw(props), form.unmount);
  const fields = () => ofType(page.drawOnce(), 'PostgresConnectionFields')[0].props;
  const button = (label) => buttonLabeled(page.drawOnce(), label);
  /** Clicks `label` and answers the request it sends; returns the connection string sent. */
  const send = async (label, answer) => {
    assert.ok(button(label), `the form draws no ${label} button`);
    assert.ok(!button(label).props.disabled, `the ${label} button is off`);
    button(label).props.onClick();
    await page.settle();
    const [request] = page.reads;
    await page.answer([request], answer);
    return request.args[0];
  };
  await page.settle();
  return {
    ...page,
    fields,
    button,
    check: () => send(VALIDATE, { valid: true, message: '', stageKey: 'ok', recordCount: 3 }),
    runImport: (answer) => send(IMPORT, answer)
  };
};

/**
 * The values of a connection string as .NET reads it, by lower-case key, or null when .NET refuses
 * it. A value in quotes ends at its own quote, doubled inside; any other ends at the next `;` and
 * loses the spaces around it.
 */
const readConnection = (text) => {
  const part =
    /\s*([^=;]+?)\s*=\s*(?:"((?:[^"]|"")*)"|'((?:[^']|'')*)'|([^;"'\s][^;]*?)|)\s*(?:;|$)/y;
  const values = {};
  while (part.lastIndex < text.length) {
    const match = part.exec(text);
    if (match === null) return null;
    const [, key, double, single, plain] = match;
    values[key.toLowerCase()] =
      double?.replaceAll('""', '"') ?? single?.replaceAll("''", "'") ?? plain ?? '';
  }
  return values;
};

const result = (stageKey, errors) => ({
  message: '',
  stageKey,
  totalRecords: 3,
  imported: 1,
  skipped: 0,
  errors
});
const COMPLETED = result('management.database.import.completed', 0);

test('the check and the import send the name, the user and the password as they were typed', async () => {
  // The reader above, on strings PowerShell's DbConnectionStringBuilder was given.
  assert.equal(readConnection('Password=a;b'), null);
  assert.deepEqual(readConnection('Password="a""b;c";Host= x '), { password: 'a"b;c', host: 'x' });
  assert.deepEqual(readConnection('Password=a"b=c'), { password: 'a"b=c' });

  const typed = ['plain', 'ab;cdEFgh12!', 'a;Host=other', 'a=b', ' a b ', 'a"b;c', "'a;b", '"a'];
  const wrong = [];
  for (const field of ['password', 'username', 'database']) {
    for (const value of typed) {
      const form = await openForm();
      form.fields().onFieldChange(field, value);
      const sent = { check: await form.check(), import: await form.runImport(COMPLETED) };
      for (const [request, text] of Object.entries(sent)) {
        const values = readConnection(text);
        const expected = {
          host: 'localhost',
          port: '5432',
          database: 'lancache',
          username: 'lancache',
          password: '',
          [field]: value
        };
        const changed = Object.keys(expected).filter((key) => values?.[key] !== expected[key]);
        if (changed.length > 0)
          wrong.push(
            `${field} [${value}], ${request}: ${values === null ? 'refused' : `other ${changed.join(', ')}`}`
          );
      }
      form.unmount();
    }
  }
  assert.deepEqual(wrong, [], 'the server reads another connection than the one typed');
});

test('an import that ended leaves the form ready for another import', async () => {
  const ends = {
    completed: COMPLETED,
    'completed with failed records': result('management.database.import.completed', 2),
    canceled: result('management.database.import.canceledWithCount', 0)
  };
  const wrong = [];
  for (const [name, answer] of Object.entries(ends)) {
    const form = await openForm();
    await form.check();
    await form.runImport(answer);
    const titles = ofType(form.drawOnce(), 'Alert').map((alert) => alert.props.title);
    assert.ok(titles.includes(answer.stageKey), `${name}: the result is not shown`);

    const locked = [
      ...(form.fields().disabled ? ['the connection fields are off'] : []),
      ...[VALIDATE, IMPORT]
        .filter((label) => form.button(label) === undefined)
        .map((label) => `there is no ${label} button`)
    ];
    if (locked.length > 0) {
      wrong.push(`${name}: ${locked.join(', ')}`);
      continue;
    }
    form.fields().onFieldChange('host', 'other-server');
    await form.check();
    const sent = await form.runImport(COMPLETED);
    assert.equal(readConnection(sent).host, 'other-server', `${name}: the next import`);
    form.unmount();
  }
  assert.deepEqual(wrong, [], 'the form is locked after an import ended');
});
