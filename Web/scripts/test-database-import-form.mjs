import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount, quietConsole, reconnectHub } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, ofType, textsIn } from './component-tree.mjs';
import { openImportForm } from './database-import-form.mjs';
import { ApiError, isUnansweredError } from './failure-attempt.mjs';
import { english } from './transpile-module.mjs';

/**
 * The database import form: the connection it sends is the one that was typed, once an import has
 * ended the form is ready for the next one, and an import whose request got no answer is followed
 * until it ends.
 */

const FOLDER = 'src/components/features/management/data';
const VALIDATE = 'initialization.importHistorical.validate';
const IMPORT = 'management.dataImporter.buttons.importRecords';

/** The form with the props the Data page gives it. */
const openForm = () => {
  const card = mount(`${FOLDER}/DataImporter.tsx`, 'DataImporter', {
    useTranslation: () => ({ t: (key) => key })
  });
  const [{ props }] = ofType(
    card.draw({ isAdmin: true, mockMode: false, onDataRefresh: () => undefined }),
    'DatabaseImportForm'
  );
  return openImportForm(props);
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

const PORT_RANGE = 'initialization.externalDb.errors.portRange';

test('the port and the batch size can be emptied and typed anew', async () => {
  const wrong = [];
  for (const [port, batchSize, expected] of [
    ['', '', { port: '5432', batchSize: 1000 }],
    ['6543', '250', { port: '6543', batchSize: 250 }]
  ]) {
    const form = await openForm();
    const batchField = () =>
      elementsIn(form.drawOnce()).find(
        ({ type, props }) => type === 'input' && props.type === 'number'
      ).props;
    form.fields().onFieldChange('port', '');
    batchField().onChange({ target: { value: '' } });
    form.fields().onFieldChange('port', port);
    batchField().onChange({ target: { value: batchSize } });
    const shown = {
      port: form.fields().values.port,
      batchSize: batchField().value,
      portPlaceholder: form.fields().portPlaceholder,
      batchPlaceholder: batchField().placeholder
    };
    const typed = { port, batchSize, portPlaceholder: '5432', batchPlaceholder: '1000' };
    for (const [field, value] of Object.entries(typed))
      if (shown[field] !== value) wrong.push(`${field} shows ${shown[field]}, not ${value}`);

    const checked = readConnection(await form.check()).port;
    if (checked !== expected.port) wrong.push(`the check sends port ${checked}`);
    await form.startImport();
    const [connection, sentBatchSize] = form.reads[0].args;
    if (readConnection(connection).port !== expected.port)
      wrong.push(`the import sends ${connection}`);
    if (sentBatchSize !== expected.batchSize) wrong.push(`the import sends ${sentBatchSize} rows`);
    await form.answer([...form.reads], COMPLETED);
    form.unmount();
  }
  assert.deepEqual(wrong, []);
});

test('a port outside 1 to 65535 is named before anything is sent, only while its field is shown', async () => {
  const wrong = [];
  for (const port of ['abc', '54x32', '0', '65536', '-1', '5432.5']) {
    const form = await openForm();
    form.fields().onFieldChange('port', port);
    form.button(VALIDATE).props.onClick();
    await form.settle();
    if (form.reads.length > 0) wrong.push(`${port}: a request went out`);
    const box = ofType(form.drawOnce(), 'Alert').find(({ props }) => props.color === 'error');
    if (!box || !textsIn(box).includes(PORT_RANGE)) wrong.push(`${port}: the box does not name it`);

    form.button('initialization.importHistorical.useConnectionString').props.onClick();
    elementsIn(form.drawOnce(), {})
      .find(({ type, props }) => type === 'input' && props.type === 'text')
      .props.onChange({ target: { value: 'Host=db' } });
    form.button(VALIDATE).props.onClick();
    await form.settle();
    if (form.reads.length !== 1) wrong.push(`${port}: the hidden port stops a connection string`);
    form.unmount();
  }
  assert.deepEqual(wrong, []);
});

test('the setup step refuses an empty port and shows no default for it', async () => {
  const sent = [];
  const step = mount(
    'src/components/initialization/steps/ExternalDatabaseSetupStep.tsx',
    'ExternalDatabaseSetupStep',
    {
      useTranslation: () => ({ t: (key) => key }),
      ApiService: { setExternalDbCredentials: async (...args) => sent.push(args) }
    }
  );
  const draw = () => step.draw({ onSetupComplete: () => undefined });
  const fields = () => ofType(draw(), 'PostgresConnectionFields')[0].props;
  fields().onFieldChange('port', '');
  assert.equal(fields().portPlaceholder, undefined);
  await buttonLabeled(draw(), 'initialization.externalDb.submit').props.onClick();
  assert.deepEqual(sent, []);
  assert.equal(fields().errors.port, PORT_RANGE);
  step.unmount();
});

// Below, the import runs on while its request ends without an answer.

const CANCELED = 'management.database.import.canceledWithCount';
const SKIP = english('initialization.importHistorical.skip');
const CHECK = english(VALIDATE);
const START = english(IMPORT, { count: 3, formattedCount: '3' });
const NO_ANSWER = english('common.errors.changeNoAnswer');
const RUNNING = `${english('signalr.dataImport.progress', { processed: '4', total: '7' })} (57%)`;
const own = 'import-own';
const other = 'import-other';

const httpError = (status, body = null) =>
  new ApiError({ status, body, kind: 'http', message: body?.error ?? `HTTP ${status}` });
const losses = {
  'a 504 of a proxy': () => httpError(504),
  'a lost connection': () => new TypeError('Failed to fetch')
};

const counts = { recordsImported: 5, recordsSkipped: 2, recordsErrors: 0, totalRecords: 7 };
/** Each ending as the server announces it, with what the form then shows. */
const announced = {
  finished: {
    event: { success: true, stageKey: COMPLETED.stageKey, ...counts },
    text: english(COMPLETED.stageKey, { imported: '5', skipped: '2', errors: '0' }),
    grid: true
  },
  canceled: {
    event: {
      success: false,
      canceled: true,
      stageKey: 'signalr.dataImport.canceled',
      ...counts
    },
    text: english(CANCELED, { imported: '5' }),
    grid: true
  },
  failed: {
    event: {
      success: false,
      stageKey: 'signalr.dataImport.allRecordsFailed',
      context: { count: 7 },
      ...counts
    },
    text: english('signalr.dataImport.allRecordsFailed', { count: 7 }),
    grid: false
  }
};
/** Each ending as the server still knows it once its event is lost: without counts. */
const looked = {
  finished: { status: 'completed', text: english('signalr.generic.complete') },
  canceled: { status: 'canceled', text: english('signalr.dataImport.canceled') },
  failed: { status: 'failed', text: english('signalr.dataImport.failed') }
};

/** The form of the setup, or of the Data page, with a started import; `lose` ends its request. */
const startImport = async (setup) => {
  const hub = eventHub();
  const finished = [];
  const timer = { delay: 0, callback: null };
  const schedule = (callback) => {
    timer.callback = callback;
  };
  let page;
  const held =
    (api) =>
    (...args) =>
      page.held(api)(...args);
  const form = mount(`${FOLDER}/DatabaseImportForm.tsx`, 'DatabaseImportForm', {
    useTranslation: () => ({ t: english }),
    useSignalR: () => hub,
    useTimeoutCallback: (delay) => {
      timer.delay = delay;
      return schedule;
    },
    noAutofill: {},
    formatCount: String,
    getErrorMessage: (error) => error.message,
    isUnansweredError,
    ApiError,
    IMPORT_CANCELED_STAGE_KEY: CANCELED,
    ApiService: {
      validateMigrationConnection: held('check'),
      importFromLancacheManager: held('import'),
      getDatabaseImportStatus: held('status'),
      getTrackedOperation: held('run')
    }
  });
  const props = { onImportComplete: (ending) => finished.push(ending) };
  if (setup) Object.assign(props, { showSkipButton: true, onSkip: () => undefined });
  page = heldPage(() => form.draw(props), form.unmount);
  const out = (api) => page.reads.filter((read) => read.api === api);
  const button = (label) => buttonLabeled(page.drawOnce(), label)?.props;
  const answer = async (api, value) => {
    assert.equal(out(api).length, 1, `${out(api).length} ${api} requests are out`);
    await page.answer(out(api), value);
  };
  const fail = async (api, error) => {
    const [read] = out(api);
    assert.ok(read, `no ${api} request is out`);
    page.reads.splice(page.reads.indexOf(read), 1);
    read.reject(error);
    await page.settle();
  };
  const check = async () => {
    button(CHECK).onClick();
    await page.settle();
    await answer('check', { valid: true, message: '', stageKey: 'ok', recordCount: 3 });
  };
  const deliver = async (name, event) => {
    hub.deliver(name, event);
    await page.settle();
  };
  await page.settle();
  await check();
  button(START).onClick();
  await page.settle();
  return {
    timer,
    finished,
    out,
    answer,
    fail,
    hub,
    unmount: page.unmount,
    progress: (operationId = own) =>
      deliver('DataImportProgress', {
        operationId,
        status: 'running',
        percentComplete: 57,
        recordsProcessed: operationId === own ? 4 : 1,
        totalRecords: 7
      }),
    complete: (ending, operationId = own) =>
      deliver('DataImportComplete', { operationId, ...ending }),
    reconnect: () => reconnectHub(hub, page),
    passTimer: async () => {
      assert.ok(timer.callback, 'no later read is planned');
      const { callback } = timer;
      // The read that starts now plans the next one.
      timer.callback = null;
      callback();
      await page.settle();
    },
    shows: (text) => textsIn(page.drawOnce()).some((shown) => shown.includes(text)),
    texts: () => textsIn(page.drawOnce()),
    titles: () =>
      ofType(page.drawOnce(), 'Alert')
        .map((alert) => alert.props.title)
        .filter(Boolean),
    grid: () =>
      textsIn(page.drawOnce()).some((shown) => /^(Total|Imported|Skipped|Errors)\b/.test(shown)),
    button,
    check
  };
};

/** Asserts that `form` shows `text`, told its page of a finished run once, and works again. */
const assertEnded = async (form, { text, grid, finished }, setup) => {
  assert.ok(
    form.titles().includes(text) || form.texts().includes(text),
    `shown: ${JSON.stringify([...form.titles(), ...form.texts()])}`
  );
  assert.equal(form.shows(RUNNING), false, 'the progress is still shown');
  assert.equal(form.grid(), grid, grid ? 'the counts are missing' : 'counts are shown');
  assert.equal(form.finished.length, finished ? 1 : 0, 'calls of onImportComplete');
  assert.equal(form.out('status').length, 0, 'a status read is still out');
  if (setup && finished) {
    // The setup moves on by itself, so its form stays locked until then.
    assert.equal(form.button(CHECK), undefined);
    return;
  }
  if (setup) assert.equal(form.button(SKIP).disabled, false, 'Skip is off');
  await form.check();
  assert.equal(form.button(START).disabled, false, 'Import is off after a passed check');
  assert.equal(form.button(START).loading, false, 'Import is still busy');
};

const running = { isProcessing: true, status: 'running', operationId: own, percentComplete: 57 };
const idle = { isProcessing: false };

for (const setup of [true, false]) {
  const place = setup ? 'in the setup' : 'on the Data page';
  for (const [ending, { event, text, grid }] of Object.entries(announced)) {
    const finished = ending === 'finished';
    for (const [loss, error] of Object.entries(losses)) {
      test(`after ${loss} the form ${place} follows its import until it ${ending}`, async () => {
        const form = await startImport(setup);
        await form.progress();
        await form.fail('import', error());
        assert.ok(form.shows(RUNNING), `shown: ${JSON.stringify(form.texts())}`);
        await form.answer('status', running);
        assert.ok(form.shows(RUNNING), 'the progress went although the import runs on');
        assert.equal(form.button(START).loading, true);

        await form.complete(announced.failed.event, other);
        assert.ok(form.shows(RUNNING), "another import's end is shown here");
        await form.complete(event);
        await assertEnded(form, { text, grid, finished }, setup);
        form.unmount();
      });
    }

    test(`an import that ${ending} before its request ended without an answer is shown ${place}`, async () => {
      const form = await startImport(setup);
      await form.progress();
      await form.complete(event);
      assert.equal(form.finished.length, 0, 'the request can still answer');
      await form.fail('import', httpError(504));
      await assertEnded(form, { text, grid, finished }, setup);
      form.unmount();
    });

    test(`an import that ${ending} without counts shows none ${place}`, async () => {
      const form = await startImport(setup);
      await form.progress();
      await form.fail('import', httpError(504));
      await form.answer('status', running);
      const { success, canceled, stageKey, context } = event;
      await form.complete({ success, canceled, stageKey, context });
      const wanted = ending === 'failed' ? text : looked[ending].text;
      await assertEnded(form, { text: wanted, grid: false, finished }, setup);
      form.unmount();
    });

    for (const [how, wake] of Object.entries({
      'a reconnect': (form) => form.reconnect(),
      'the timer': (form) => form.passTimer()
    })) {
      test(`an import that ${ending} while the connection was down is found by ${how} ${place}`, async () => {
        const form = await startImport(setup);
        await form.progress();
        await form.fail('import', httpError(504));
        await form.answer('status', running);
        assert.ok(form.timer.delay <= 60_000, 'an ended run answers for about 5 minutes only');
        await wake(form);
        await form.answer('status', idle);
        assert.deepEqual(form.out('run')[0].args, [own]);
        await form.answer('run', { id: own, active: false, status: looked[ending].status });
        await assertEnded(form, { text: looked[ending].text, grid: false, finished }, setup);
        form.unmount();
      });
    }
  }
}

test('an answered import that was also announced is told to the page once', async () => {
  const form = await startImport(true);
  await form.progress();
  await form.complete(announced.finished.event);
  await form.answer('import', COMPLETED);
  await form.complete(announced.finished.event);
  assert.equal(form.finished.length, 1);
  form.unmount();
});

test('an answered canceled import is not told to the page', async () => {
  const form = await startImport(true);
  await form.answer('import', result(CANCELED, 0));
  assert.equal(form.finished.length, 0);
  form.unmount();
});

test('a failed status read decides nothing and is tried again', async () => {
  for (const wake of ['passTimer', 'reconnect']) {
    const form = await startImport(true);
    await form.fail('import', httpError(502));
    await quietConsole(() => form.fail('status', new TypeError('Failed to fetch')));
    assert.equal(form.button(START).loading, true, `${wake}: the form gave the import up`);
    await form[wake]();
    // No progress event named the run, so the status does.
    await form.answer('status', running);
    await form.complete(announced.failed.event, other);
    assert.equal(form.button(START).loading, true, "another import's end is shown here");
    await form.complete(announced.finished.event);
    await assertEnded(form, { ...announced.finished, finished: true }, true);
    form.unmount();
  }
});

test('a run read that fails, or says that the run still ends, is tried again', async () => {
  const form = await startImport(true);
  await form.progress();
  await form.fail('import', httpError(503));
  await form.answer('status', idle);
  await quietConsole(() => form.fail('run', new TypeError('Failed to fetch')));
  await form.passTimer();
  await form.answer('status', idle);
  await form.answer('run', { id: own, active: true, status: 'canceling' });
  assert.equal(form.button(START).loading, true, 'the form gave the import up');
  await form.passTimer();
  await form.answer('status', idle);
  await form.answer('run', { id: own, active: false, status: 'canceled' });
  await assertEnded(form, { text: looked.canceled.text, grid: false, finished: false }, true);
  form.unmount();
});

test("another import in the status or in the progress does not fill the form's own", async () => {
  const form = await startImport(true);
  await form.progress();
  await form.progress(other);
  assert.ok(form.shows(RUNNING), "another import's progress is shown here");
  await form.fail('import', httpError(504));
  await form.answer('status', { ...running, operationId: other });
  assert.deepEqual(form.out('run')[0].args, [own], 'the own run is not asked for');
  await form.answer('run', { id: own, active: false, status: 'completed' });
  await assertEnded(form, { text: looked.finished.text, grid: false, finished: true }, true);
  form.unmount();
});

test('a lost import request that left no import behind says that no answer came', async () => {
  for (const named of [false, true]) {
    const form = await startImport(true);
    if (named) await form.progress();
    await form.fail('import', new TypeError('Failed to fetch'));
    await form.answer('status', idle);
    // The server answers for a run it no longer knows, without a status.
    if (named) await form.answer('run', { id: own, active: false, percentComplete: 100 });
    assert.equal(form.out('run').length, 0);
    const start = english(IMPORT, { count: 0, formattedCount: '0' });
    assert.equal(form.button(start).disabled, true, 'Import works without a new check');
    await assertNoAnswer(form);
    form.unmount();
  }
});

const assertNoAnswer = (form) =>
  assertEnded(form, { text: NO_ANSWER, grid: false, finished: false }, true);

test('a refused import shows its reason and is not followed', async () => {
  const refusals = {
    'a conflict': [httpError(409, { error: 'Another job is running' }), 'Another job is running'],
    'a 503 of the app itself': [
      httpError(503, { stageKey: 'errors.x', error: 'The app is starting' }),
      'The app is starting'
    ],
    'a bare 401': [httpError(401), 'HTTP 401'],
    'a bare 500': [httpError(500), 'HTTP 500']
  };
  for (const [name, [error, detail]] of Object.entries(refusals)) {
    const form = await startImport(true);
    await form.fail('import', error);
    assert.equal(form.out('status').length, 0, `${name} is read as no answer`);
    const text = english('initialization.importHistorical.importFailed', { detail });
    await assertEnded(form, { text, grid: false, finished: false }, true);
    form.unmount();
  }
});
