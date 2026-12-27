import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { heldPage, mount } from './component-hooks.mjs';
import { assertOk, failedAttempt, isTimeoutError, isUnansweredError } from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { closedUnionMembers } from './source-contracts.mjs';
import { collectNodes, loadApi, parseSource, stripNulls, transpile } from './transpile-module.mjs';

/**
 * The setup wizard writes the step it is on to the server and reads it back on the next visit, so
 * an operator who closes the browser halfway through returns to the step they left. The reading
 * half is two plain declarations inside the flow hook with no runtime imports, so they are lifted
 * out of the source and run here exactly as the wizard runs them.
 */

const hookFile = parseSource('src/hooks/useInitializationFlow.ts');

const { resolveInitialStep, normalizeServerStep } = (() => {
  const wanted = new Set([
    'resolveInitialStep',
    'resolveStepForPostgresMode',
    'normalizeServerStep'
  ]);
  const declarations = collectNodes(
    hookFile,
    (node) => ts.isFunctionDeclaration(node) && node.name && wanted.has(node.name.text)
  ).map((node) => node.getText(hookFile));
  assert.equal(declarations.length, wanted.size, 'missing a wizard entry-step declaration');

  const harness = `${declarations.join('\n')}\nmodule.exports = { resolveInitialStep, normalizeServerStep };`;
  const module = { exports: {} };
  new Function('module', 'exports', transpile(harness, ts.ModuleKind.CommonJS))(
    module,
    module.exports
  );
  return module.exports;
})();

/** Every step the wizard can be on, read from the InitStep union so a new step is covered. */
const wizardSteps = closedUnionMembers(hookFile, 'InitStep');

// The account step is never resumed from the stored value: it is chosen from the account state,
// and a stored 'admin-account' would otherwise reopen the wizard on an installation that has one.
const resumableSteps = wizardSteps.filter((step) => step !== 'admin-account');

const install = (overrides) => ({
  isCompleted: false,
  hasProcessedLogs: false,
  needsPostgresCredentials: false,
  accountExists: true,
  currentSetupStep: null,
  dataSourceChoice: null,
  completedPlatforms: null,
  mode: 'embedded',
  postgresHost: null,
  postgresPort: null,
  postgresDatabase: null,
  postgresUser: null,
  ...overrides
});

test('every step the wizard can store is read back as itself', () => {
  assert.ok(resumableSteps.includes('platform-setup'));
  for (const step of resumableSteps) {
    assert.equal(normalizeServerStep(step), step);
  }
});

test('the retired API key step resumes at the step that followed it', () => {
  assert.equal(normalizeServerStep('api-key'), 'permissions-check');
});

test('a missing or unknown stored step is reported as none rather than guessed', () => {
  for (const stored of [null, '', 'admin-account', 'API-KEY', 'platform', 'permissions-check ']) {
    assert.equal(normalizeServerStep(stored), null, JSON.stringify(stored));
  }
});

test('a wizard left on the platform step reopens on the platform step', () => {
  const step = resolveInitialStep(
    install({ currentSetupStep: 'platform-setup', dataSourceChoice: null }),
    false
  );
  assert.equal(step, 'platform-setup');
});

test('every stored step past the database reopens where it was left', () => {
  const pastDatabase = resumableSteps.filter(
    (step) => !['database-setup', 'external-db-form', 'external-db-confirm'].includes(step)
  );
  for (const stored of pastDatabase) {
    for (const mode of ['embedded', 'external']) {
      assert.equal(
        resolveInitialStep(install({ currentSetupStep: stored, mode }), false),
        stored,
        `${stored} on ${mode}`
      );
    }
  }
});

test('a wizard stored on the database step still asks for the missing credentials', () => {
  // Reading the stored step as a later one would skip straight past the credentials the server is
  // still waiting for, and every step after that fails without a database.
  assert.equal(
    resolveInitialStep(
      install({ currentSetupStep: 'database-setup', needsPostgresCredentials: true }),
      false
    ),
    'database-setup'
  );
  assert.equal(
    resolveInitialStep(
      install({
        currentSetupStep: 'database-setup',
        needsPostgresCredentials: true,
        mode: 'external'
      }),
      false
    ),
    'external-db-form'
  );
  // Once the credentials are on disk the same stored step confirms the connection instead.
  assert.equal(
    resolveInitialStep(install({ currentSetupStep: 'database-setup' }), false),
    'external-db-confirm'
  );
});

test('a wizard with nothing stored starts at the database step', () => {
  assert.equal(
    resolveInitialStep(install({ needsPostgresCredentials: true }), false),
    'database-setup'
  );
  assert.equal(
    resolveInitialStep(install({ currentSetupStep: 'api-key' }), false),
    'permissions-check'
  );
});

// Below, the shipped wizard hook runs on the shipped setup provider against a stand-in server.

const NO_PLATFORM = { steam: null, epic: false, xbox: false };
const FIELDS = ['currentSetupStep', 'dataSourceChoice', 'completedPlatforms'];

/**
 * A server that stores every field a save holds, null included, and leaves empty fields out of its
 * answers. While `holdReads` is set a status read waits in `heldReads` with the answer the server
 * had when it arrived. A save `loses` picks gets no answer: it waits in `lost` until the test lets
 * it land and time out. While `away` is set nothing gets a reply.
 */
const setupServer = (t, stored = {}) => {
  const server = {
    stored: { currentSetupStep: null, dataSourceChoice: null, completedPlatforms: null, ...stored },
    isCompleted: false,
    needsPostgresCredentials: false,
    refuseSave: () => false,
    saves: [],
    requests: 0,
    away: false,
    holdReads: false,
    heldReads: [],
    holdPics: false,
    heldPics: [],
    loses: () => false,
    lost: []
  };
  const hold = async (list, answer) => {
    const { promise, resolve, reject } = Promise.withResolvers();
    list.push({
      answer: () => resolve(answer),
      fail: () => reject(LOST_ANSWERS['the connection broke']())
    });
    return promise;
  };
  t.mock.method(globalThis, 'fetch', async (url, { method = 'GET', body } = {}) => {
    server.requests += 1;
    if (server.away) throw LOST_ANSWERS['the connection broke']();
    if (String(url) === '/api/depots/status') {
      return server.holdPics ? hold(server.heldPics, Response.json({})) : Response.json({});
    }
    assert.equal(String(url), '/api/system/setup');
    if (method === 'GET') {
      const answer = Response.json(
        stripNulls({
          ...install({
            isCompleted: server.isCompleted,
            needsPostgresCredentials: server.needsPostgresCredentials
          }),
          ...server.stored
        })
      );
      return server.holdReads ? hold(server.heldReads, answer) : answer;
    }
    const save = JSON.parse(body);
    server.saves.push(save);
    if (server.refuseSave(save)) {
      return Response.json({ error: 'Refused' }, { status: 401 });
    }
    const land = () => Object.assign(server.stored, save);
    if (!server.loses(save)) {
      land();
      return Response.json({});
    }
    const { promise, reject } = Promise.withResolvers();
    server.lost.push({
      save,
      land,
      timeOut: () => reject(new DOMException('The operation timed out.', 'TimeoutError')),
      drop: () => reject(LOST_ANSWERS['the connection broke']())
    });
    return promise;
  });
  return server;
};

let opened = 0;

/** The wizard as a page load opens it: the provider's own read has answered before it is drawn. */
const openWizard = async (t) => {
  t.mock.method(console, 'error', () => undefined);
  t.mock.method(console, 'warn', () => undefined);
  const api = await loadApi(`wizard-resume-${(opened += 1)}`);
  const waits = [];
  const browserStorage = new Map();
  const fakeStorage = { clear: () => browserStorage.clear() };
  const signalR = { isConnected: true };
  let initialized = 0;
  const setupStatus = mount('src/contexts/SetupStatusContext.tsx', 'SetupStatusProvider', {
    i18n: { t: (key) => key },
    useAuth: () => ({ isLoading: false, authMode: 'authenticated' }),
    ApiService: api,
    assertOk,
    API_BASE: '/api',
    getErrorMessage: (error) => error.message,
    isTimeoutError,
    SetupStatusContext: { Provider: 'Provider' },
    // The read's own limit never passes here; the wait before a repeated save is run by `passWaits`.
    setTimeout: (callback, delay) => (delay < 10000 ? waits.push(callback) : 0),
    clearTimeout: () => undefined
  });
  let setup;
  const drawSetup = () => {
    setup = setupStatus.draw({ children: null }).props.value;
  };
  await heldPage(drawSetup, setupStatus.unmount).settle();
  const translation = { t: (key) => key };
  const handler = { notifyError: () => undefined };
  const flow = mount('src/hooks/useInitializationFlow.ts', 'useInitializationFlow', {
    useTranslation: () => translation,
    useErrorHandler: () => handler,
    useSetupStatus: () => setup,
    useAuth: () => ({ authenticationEnabled: true, accountMode: 'password' }),
    useSignalR: () => signalR,
    storage: fakeStorage,
    isAdminAccountRequired: () => false,
    ApiService: api,
    isUnansweredError,
    failedAttempt
  });
  let wizard;
  const page = heldPage(
    () => {
      drawSetup();
      wizard = flow.draw({
        onInitialized: () => {
          initialized += 1;
        }
      });
    },
    () => {
      flow.unmount();
      setupStatus.unmount();
    }
  );
  page.drawOnce();
  return {
    settle: page.settle,
    unmount: page.unmount,
    /** Presses a control: the wizard's own handler, then a draw. */
    press: async (name, ...args) => {
      void wizard[name](...args);
      await page.settle();
    },
    passWaits: async () => {
      for (const wait of waits.splice(0)) wait();
      await page.settle();
    },
    message: () => wizard.syncError?.text ?? null,
    storage: browserStorage,
    initialized: () => initialized,
    setConnected: async (connected) => {
      signalR.isConnected = connected;
      page.drawOnce();
      await page.settle();
    },
    shown: () => ({
      currentSetupStep: wizard.currentStep,
      dataSourceChoice: wizard.dataSourceChoice,
      completedPlatforms: wizard.completedPlatforms
    })
  };
};

/** What the server stores, in the form the wizard shows it. */
const kept = (server) => ({
  ...server.stored,
  completedPlatforms: JSON.parse(server.stored.completedPlatforms ?? JSON.stringify(NO_PLATFORM))
});

const platforms = (done) => JSON.stringify({ ...NO_PLATFORM, ...done });

/** What a person does while the first read is out, and what the page and a reload then show. */
const early = {
  'a move to the next step': {
    stored: { currentSetupStep: 'import-historical-data', completedPlatforms: platforms({}) },
    presses: [['handleImportComplete']],
    expected: { currentSetupStep: 'platform-setup', dataSourceChoice: null }
  },
  'a picked data source': {
    stored: { currentSetupStep: 'platform-setup', completedPlatforms: platforms({ xbox: true }) },
    presses: [['handleSelectPlatform', 'epic']],
    expected: {
      currentSetupStep: 'epic-auth',
      dataSourceChoice: 'epic',
      completedPlatforms: { ...NO_PLATFORM, xbox: true }
    }
  },
  'a skipped platform': {
    stored: { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' },
    presses: [['handleEpicAuthSkip']],
    expected: { currentSetupStep: 'platform-setup', dataSourceChoice: null }
  },
  'a finished platform': {
    stored: { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' },
    presses: [['handleEpicAuthComplete']],
    expected: {
      currentSetupStep: 'platform-setup',
      dataSourceChoice: null,
      completedPlatforms: { ...NO_PLATFORM, epic: true }
    }
  },
  'a step, a platform and a data source': {
    stored: { currentSetupStep: 'import-historical-data' },
    presses: [
      ['handleImportComplete'],
      ['handleSelectPlatform', 'epic'],
      ['handleEpicAuthComplete'],
      ['handleSelectPlatform', 'xbox']
    ],
    expected: {
      currentSetupStep: 'xbox-auth',
      dataSourceChoice: 'xbox',
      completedPlatforms: { ...NO_PLATFORM, epic: true }
    }
  }
};
for (const [name, { stored, presses, expected }] of Object.entries(early)) {
  for (const end of ['answer', 'fail']) {
    const how = end === 'answer' ? 'answers late' : 'fails';
    test(`${name} before the first read of the stored state stays when that read ${how}`, async (t) => {
      const server = setupServer(t, stored);
      const wizard = await openWizard(t);
      server.holdReads = true;
      await wizard.settle();
      for (const press of presses) await wizard.press(...press);
      server.holdReads = false;
      assert.ok(server.heldReads.length > 0, 'no read is out');
      // The provider's refresh first, then the wizard's own read of the state from before the presses.
      server.holdReads = true;
      server.heldReads.shift()[end]();
      await wizard.settle();
      server.holdReads = false;
      for (const read of server.heldReads.splice(0)) read[end]();
      await wizard.settle();
      const wanted = { completedPlatforms: NO_PLATFORM, ...expected };
      assert.deepEqual(wizard.shown(), wanted, 'the page changed what the person picked');
      assert.deepEqual(kept(server), wanted, 'the server keeps something else');
      wizard.unmount();

      const again = await openWizard(t);
      await again.settle();
      assert.deepEqual(again.shown(), wanted, 'a reload opens something else');
      again.unmount();
    });
  }
}

test('a move while the first read has answered and the depot status is still out stays', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'log-processing', dataSourceChoice: 'skip' });
  const wizard = await openWizard(t);
  server.holdPics = true;
  await wizard.settle();
  assert.equal(server.heldPics.length, 1, 'the depot status is not read');
  await wizard.press('handleGoBack');
  for (const read of server.heldPics) read.answer();
  await wizard.settle();
  assert.equal(wizard.shown().currentSetupStep, 'platform-setup');
  assert.equal(server.stored.currentSetupStep, 'platform-setup');
  assert.equal(wizard.shown().dataSourceChoice, 'skip');
  wizard.unmount();
});

test('a person who touched nothing gets the stored values, and nothing is saved', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'permissions-check' });
  const wizard = await openWizard(t);
  server.stored = {
    currentSetupStep: 'xbox-auth',
    dataSourceChoice: 'xbox',
    completedPlatforms: platforms({ epic: true })
  };
  await wizard.settle();
  assert.deepEqual(wizard.shown(), kept(server));
  assert.deepEqual(server.saves, []);
  wizard.unmount();
});

/** Two presses that change one field twice, and what the server must end with. */
const overtaken = {
  currentSetupStep: {
    stored: { currentSetupStep: 'permissions-check' },
    older: ['handlePermissionsCheckComplete'],
    newer: ['handleImportComplete'],
    ends: 'platform-setup'
  },
  dataSourceChoice: {
    stored: { currentSetupStep: 'platform-setup' },
    older: ['handleSelectPlatform', 'epic'],
    newer: ['handleEpicAuthSkip'],
    ends: null
  },
  completedPlatforms: {
    stored: { currentSetupStep: 'platform-setup' },
    older: ['handleEpicAuthComplete'],
    newer: ['handleXboxAuthComplete'],
    ends: platforms({ epic: true, xbox: true })
  }
};
for (const field of FIELDS) {
  const { stored, older, newer, ends } = overtaken[field];
  test(`a lost save of ${field} that lands after a newer one does not stay`, async (t) => {
    const server = setupServer(t, stored);
    const wizard = await openWizard(t);
    await wizard.settle();
    server.loses = (save) => field in save && server.lost.length === 0;
    await wizard.press(...older);
    assert.equal(server.lost.length, 1, 'the older save is not out');
    await wizard.press(...newer);
    assert.equal(server.stored[field], ends, 'the newer save did not land');
    server.lost[0].land();
    server.lost[0].timeOut();
    await wizard.settle();
    await wizard.passWaits();
    assert.equal(server.stored[field], ends, 'the server ends with the older value');
    assert.equal(wizard.message(), null, 'the page still says that the save failed');
    wizard.unmount();
  });

  test(`a repeated try of an older save of ${field} does not stay over a newer one`, async (t) => {
    const server = setupServer(t, stored);
    const wizard = await openWizard(t);
    await wizard.settle();
    server.loses = (save) => field in save && server.lost.length === 0;
    await wizard.press(...older);
    server.lost[0].drop();
    await wizard.settle();
    await wizard.press(...newer);
    await wizard.passWaits();
    await wizard.settle();
    assert.equal(server.stored[field], ends, 'the server ends with the older value');
    wizard.unmount();
  });
}

test('a lost save the server stored is not sent again and leaves no failure', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'permissions-check' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = () => server.lost.length === 0;
  await wizard.press('handlePermissionsCheckComplete');
  server.lost[0].land();
  server.lost[0].timeOut();
  for (let draw = 0; draw < 5; draw += 1) await wizard.settle();
  assert.deepEqual(server.saves, [{ currentSetupStep: 'import-historical-data' }]);
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('a lost save that never landed is sent once more', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'permissions-check' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = () => server.lost.length === 0;
  await wizard.press('handlePermissionsCheckComplete');
  server.lost[0].timeOut();
  for (let draw = 0; draw < 5; draw += 1) await wizard.settle();
  assert.equal(server.saves.length, 2);
  assert.equal(server.stored.currentSetupStep, 'import-historical-data');
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('the failure shows once the resend failed too, and a read of the stored state leaves it there', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'permissions-check' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = () => true;
  await wizard.press('handlePermissionsCheckComplete');
  server.lost[0].timeOut();
  await wizard.settle();
  assert.equal(server.lost.length, 2, 'the save is not sent once more');
  assert.equal(wizard.message(), null, 'the failure shows while the resend is out');
  server.lost[1].timeOut();
  await wizard.settle();
  assert.equal(wizard.message(), 'initialization.errors.syncProgressFailed');

  await wizard.press('handleExternalDbFormComplete');
  assert.equal(wizard.message(), 'initialization.errors.syncProgressFailed');
  server.loses = () => false;
  await wizard.press('handleImportComplete');
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

const FAILURE = 'initialization.errors.syncProgressFailed';

test('fields that failed while the server was away are stored with the next save that works', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.away = true;
  for (const press of [['handleEpicAuthComplete'], ['handleXboxAuthComplete']]) {
    await wizard.press(...press);
    for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  }
  assert.equal(wizard.message(), FAILURE);

  server.away = false;
  await wizard.press('handlePlatformContinue');
  const wanted = {
    currentSetupStep: 'log-processing',
    dataSourceChoice: null,
    completedPlatforms: { ...NO_PLATFORM, epic: true, xbox: true }
  };
  assert.deepEqual(kept(server), wanted, 'the server misses a field that failed before');
  assert.equal(wizard.message(), null, 'the message stays although every field is stored');
  assert.deepEqual(
    server.saves.map((save) => Object.keys(save)[0]).toSorted(),
    FIELDS.toSorted(),
    'each field is sent once, with its newest value'
  );
  wizard.unmount();

  const again = await openWizard(t);
  await again.settle();
  assert.deepEqual(again.shown(), wanted);
  again.unmount();
});

/** What the other browser window of the next tests stored while this one could not reach the server. */
const OTHER_WINDOW = {
  dataSourceChoice: 'steam',
  completedPlatforms: platforms({ epic: true, xbox: true })
};

/** A wizard whose finished Epic step failed in an outage that is over: two fields and the step are unsaved. */
const openAfterOutage = async (t) => {
  const server = setupServer(t, { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.away = true;
  await wizard.press('handleEpicAuthComplete');
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  assert.equal(wizard.message(), FAILURE);
  server.away = false;
  return { server, wizard };
};

test('what another window stored during an outage is shown and not written over', async (t) => {
  const { server, wizard } = await openAfterOutage(t);
  Object.assign(server.stored, OTHER_WINDOW);
  await wizard.press('handlePlatformContinue');
  const wanted = { currentSetupStep: 'log-processing', ...OTHER_WINDOW };
  assert.deepEqual(server.stored, wanted, 'the server lost what the other window stored');
  assert.deepEqual(wizard.shown(), kept(server), 'the page shows something else than the server');
  assert.equal(wizard.message(), null);
  assert.deepEqual(server.saves, [{ currentSetupStep: 'log-processing' }]);

  // The source this page sent last, before the outage, is a change again.
  await wizard.press('handleGoBack');
  await wizard.press('handleEpicAuthSkip');
  assert.equal(server.stored.dataSourceChoice, null);
  assert.equal(server.stored.completedPlatforms, OTHER_WINDOW.completedPlatforms);
  wizard.unmount();
});

for (const { name, stored, press, source, ends } of [
  {
    name: 'a step another window stored is shown on a page with no source, and not written over',
    stored: { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' },
    press: ['handleEpicAuthSkip'],
    source: null,
    ends: 'xbox-auth'
  },
  {
    name: 'a step another window stored does not move a person who is in the steps of a source',
    stored: { currentSetupStep: 'platform-setup' },
    press: ['handleSelectPlatform', 'steam'],
    source: 'steam',
    ends: 'steam-api-key'
  }
]) {
  test(name, async (t) => {
    const server = setupServer(t, stored);
    const wizard = await openWizard(t);
    await wizard.settle();
    const lostWith = (field) => server.lost.filter(({ save }) => field in save);
    server.loses = (save) =>
      'currentSetupStep' in save || lostWith('dataSourceChoice').length === 0;
    await wizard.press(...press);
    for (let tries = 0; tries < 2; tries += 1) {
      lostWith('currentSetupStep').at(-1).timeOut();
      await wizard.settle();
    }
    assert.equal(wizard.message(), FAILURE);

    server.stored.currentSetupStep = 'xbox-auth';
    server.loses = () => false;
    lostWith('dataSourceChoice')[0].timeOut();
    await wizard.settle();
    assert.deepEqual(kept(server), {
      currentSetupStep: ends,
      dataSourceChoice: source,
      completedPlatforms: NO_PLATFORM
    });
    assert.deepEqual(wizard.shown(), kept(server));
    assert.equal(wizard.message(), null);
    wizard.unmount();
  });
}

test('a page with no source is not moved into the steps of a source another window picked', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' });
  const wizard = await openWizard(t);
  await wizard.settle();
  const lostWith = (field) => server.lost.filter(({ save }) => field in save);
  server.loses = (save) => !('dataSourceChoice' in save);
  await wizard.press('handleEpicAuthComplete');
  for (let tries = 0; tries < 2; tries += 1) {
    lostWith('currentSetupStep').at(-1).timeOut();
    await wizard.settle();
  }
  assert.equal(wizard.message(), FAILURE);

  Object.assign(server.stored, { currentSetupStep: 'depot-init', dataSourceChoice: 'github' });
  server.loses = () => false;
  lostWith('completedPlatforms')[0].timeOut();
  await wizard.settle();
  assert.equal(wizard.shown().currentSetupStep, 'platform-setup');
  assert.equal(wizard.shown().dataSourceChoice, null);
  assert.equal(server.stored.currentSetupStep, 'platform-setup');
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('platforms two windows finished during an outage are joined', async (t) => {
  const { server, wizard } = await openAfterOutage(t);
  server.stored.completedPlatforms = platforms({ steam: 'github', xbox: true });
  server.loses = (save) => 'completedPlatforms' in save;
  await wizard.press('handlePlatformContinue');
  const joined = { steam: 'github', epic: true, xbox: true };
  assert.deepEqual(wizard.shown().completedPlatforms, joined);
  assert.equal(wizard.message(), FAILURE, 'the message is gone before the platforms are stored');
  server.loses = () => false;
  server.lost[0].timeOut();
  await wizard.settle();
  assert.deepEqual(kept(server).completedPlatforms, joined);
  assert.equal(server.saves.filter((save) => 'completedPlatforms' in save).length, 2);
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('a lost save of the platforms is repeated with those another window finished meanwhile', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = (save) => 'completedPlatforms' in save && server.lost.length === 0;
  await wizard.press('handleEpicAuthComplete');
  server.stored.completedPlatforms = platforms({ xbox: true });
  server.lost[0].timeOut();
  await wizard.settle();
  assert.deepEqual(kept(server).completedPlatforms, { ...NO_PLATFORM, epic: true, xbox: true });
  assert.deepEqual(wizard.shown(), kept(server));
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('a source picked during an outage stays when another window stored one too', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'platform-setup' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.away = true;
  await wizard.press('handleSelectPlatform', 'steam');
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  server.away = false;
  server.stored.dataSourceChoice = 'github';
  await wizard.press('handleSteamApiKeyComplete');
  assert.equal(wizard.shown().dataSourceChoice, 'steam', 'the source changed under the person');
  assert.equal(server.stored.dataSourceChoice, 'steam');
  assert.equal(wizard.message(), null);

  await wizard.press('handleSteamAuthComplete', true);
  await wizard.press('handleDepotInitComplete');
  assert.deepEqual(wizard.shown(), {
    currentSetupStep: 'log-processing',
    dataSourceChoice: 'steam',
    completedPlatforms: { ...NO_PLATFORM, steam: 'steam' }
  });
  assert.deepEqual(kept(server), wizard.shown());
  wizard.unmount();
});

test('the message goes when another window has completed the setup', async (t) => {
  const { server, wizard } = await openAfterOutage(t);
  server.isCompleted = true;
  server.stored = { currentSetupStep: null, dataSourceChoice: null, completedPlatforms: null };
  await wizard.press('handlePlatformContinue');
  assert.equal(wizard.message(), null);
  assert.deepEqual(server.saves, [{ currentSetupStep: 'log-processing' }]);
  wizard.unmount();
});

test('a late save that is lost is not repeated over what another window stored meanwhile', async (t) => {
  const { server, wizard } = await openAfterOutage(t);
  server.loses = (save) => 'completedPlatforms' in save;
  await wizard.press('handlePlatformContinue');
  assert.equal(server.lost.length, 1, 'the platforms are not sent late');
  server.stored.completedPlatforms = OTHER_WINDOW.completedPlatforms;
  server.lost[0].timeOut();
  await wizard.settle();
  assert.equal(server.lost.length, 1, 'the platforms are sent again');
  assert.equal(server.stored.completedPlatforms, OTHER_WINDOW.completedPlatforms);
  assert.deepEqual(wizard.shown(), kept(server));
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('an older save of this page that landed during an outage does not count as another window', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'platform-setup' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = (save) => save.dataSourceChoice === 'epic';
  await wizard.press('handleSelectPlatform', 'epic');
  server.away = true;
  await wizard.press('handleEpicAuthSkip');
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  server.lost[0].land();
  server.away = false;
  await wizard.press('handlePlatformContinue');
  assert.equal(server.stored.dataSourceChoice, null);
  assert.equal(wizard.shown().dataSourceChoice, null);
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('a failed read before a late save sends nothing and keeps the message', async (t) => {
  const { server, wizard } = await openAfterOutage(t);
  Object.assign(server.stored, OTHER_WINDOW);
  server.holdReads = true;
  await wizard.press('handlePlatformContinue');
  assert.equal(server.heldReads.length, 2, 'the stored state is not read for both fields');
  server.holdReads = false;
  for (const read of server.heldReads.splice(0)) read.fail();
  await wizard.settle();
  const sent = server.requests;
  for (let draw = 0; draw < 20; draw += 1) await wizard.passWaits();
  assert.equal(server.requests, sent, 'the page keeps asking');
  assert.deepEqual(server.saves, [{ currentSetupStep: 'log-processing' }]);
  assert.equal(wizard.shown().dataSourceChoice, null, 'the page dropped what it could not check');
  assert.equal(wizard.message(), FAILURE);

  // The next save that works asks again.
  await wizard.press('handleGoBack');
  assert.deepEqual(kept(server), wizard.shown());
  assert.equal(server.stored.dataSourceChoice, OTHER_WINDOW.dataSourceChoice);
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('the repeat of an older save that lands over a newer value does not stay', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'platform-setup' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = (save) => save.dataSourceChoice === 'epic';
  await wizard.press('handleSelectPlatform', 'epic');
  server.lost[0].timeOut();
  await wizard.settle();
  assert.equal(server.lost.length, 2, 'the older save is not sent once more');
  await wizard.press('handleSelectPlatform', 'xbox');
  assert.equal(server.stored.dataSourceChoice, 'xbox');
  server.lost[1].land();
  server.lost[1].timeOut();
  await wizard.settle();
  assert.equal(server.stored.dataSourceChoice, 'xbox', 'the server ends with the older value');
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('a field that fails for good keeps its message while another field of the same press is stored', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'epic-auth', dataSourceChoice: 'epic' });
  const wizard = await openWizard(t);
  await wizard.settle();
  const lostWith = (field) => server.lost.filter(({ save }) => field in save);
  server.loses = (save) =>
    'completedPlatforms' in save ||
    ('dataSourceChoice' in save && lostWith('dataSourceChoice').length === 0);
  /** Ends every save of the platforms that is out, and the one resend each of them gets. */
  const failPlatforms = async () => {
    for (let tries = 0; tries < 2; tries += 1) {
      lostWith('completedPlatforms').at(-1).timeOut();
      await wizard.settle();
    }
  };
  await wizard.press('handleEpicAuthComplete');
  await failPlatforms();
  assert.equal(wizard.message(), FAILURE);
  assert.equal(lostWith('completedPlatforms').length, 2);

  lostWith('dataSourceChoice')[0].timeOut();
  await wizard.settle();
  assert.equal(server.stored.dataSourceChoice, null, 'the resend of the source did not land');
  assert.equal(wizard.message(), FAILURE, 'the stored source hides that the platforms failed');
  await failPlatforms();
  const sent = server.requests;
  for (let draw = 0; draw < 20; draw += 1) await wizard.passWaits();
  assert.equal(server.requests, sent, 'the page keeps sending the field the server never answers');
  assert.equal(lostWith('completedPlatforms').length, 4);
  assert.equal(wizard.message(), FAILURE);

  server.loses = () => false;
  await wizard.press('handlePlatformContinue');
  assert.deepEqual(kept(server), wizard.shown());
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

for (const { name, newer, ends } of [
  { name: 'another step', newer: ['handleImportComplete'], ends: 'platform-setup' },
  {
    name: 'the same step again',
    newer: ['handleGoBack', 'handlePermissionsCheckComplete'],
    ends: 'import-historical-data'
  }
]) {
  test(`an older save that runs out of time after ${name} was stored shows no message`, async (t) => {
    const server = setupServer(t, { currentSetupStep: 'permissions-check' });
    const wizard = await openWizard(t);
    await wizard.settle();
    server.loses = () => server.lost.length === 0;
    await wizard.press('handlePermissionsCheckComplete');
    for (const press of newer) await wizard.press(press);
    assert.equal(server.stored.currentSetupStep, ends);

    server.away = true;
    server.lost[0].timeOut();
    await wizard.settle();
    assert.equal(wizard.message(), null);
    wizard.unmount();
  });
}

test('a lost save is not repeated once the setup is completed', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'platform-setup' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.loses = () => true;
  await wizard.press('handlePlatformContinue');
  server.isCompleted = true;
  server.stored = { currentSetupStep: null, dataSourceChoice: null, completedPlatforms: null };
  server.loses = () => false;
  server.lost[0].timeOut();
  for (let draw = 0; draw < 5; draw += 1) await wizard.settle();
  assert.equal(server.saves.length, 1);
  assert.equal(server.stored.currentSetupStep, null);
  wizard.unmount();
});

test('a server that stays away gets no endless row of requests', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'platform-setup' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.away = true;
  await wizard.press('handleSelectPlatform', 'epic');
  const drawAgainAndAgain = async () => {
    for (let draw = 0; draw < 20; draw += 1) await wizard.passWaits();
  };
  await drawAgainAndAgain();
  const sent = server.requests;
  await drawAgainAndAgain();
  assert.equal(server.requests, sent, 'the page keeps sending while the server is away');
  assert.equal(wizard.message(), 'initialization.errors.syncProgressFailed');

  // The next change is sent as always.
  server.away = false;
  await wizard.press('handleEpicAuthComplete');
  assert.deepEqual(kept(server), wizard.shown());
  assert.equal(wizard.message(), null);
  wizard.unmount();
});

test('a completed setup with missing database credentials sends no clearing patch and completes cleanly', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'database-setup' });
  server.isCompleted = true;
  server.needsPostgresCredentials = true;
  server.refuseSave = () => true;
  const wizard = await openWizard(t);
  await wizard.settle();
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  assert.deepEqual(server.saves, [], 'a clearing PATCH was sent for a completed setup');
  assert.equal(wizard.message(), null, 'syncError was set on a completed setup');
  assert.equal(wizard.initialized(), 1, 'onInitialized did not run');
  wizard.unmount();
});

test('completing the log step sends only the completing patch even if other patches are refused', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'log-processing' });
  server.refuseSave = (save) => !save.completed;
  const wizard = await openWizard(t);
  await wizard.settle();
  await wizard.press('handleLogProcessingComplete');
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  assert.deepEqual(server.saves, [{ completed: true }]);
  assert.equal(wizard.message(), null);
  assert.equal(wizard.initialized(), 1);
  wizard.unmount();
});

test('browser storage stays intact when the completing patch fails and clears once it succeeds', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'log-processing' });
  server.refuseSave = (save) => Boolean(save.completed);
  const wizard = await openWizard(t);
  await wizard.settle();
  wizard.storage.set('lancache_selected_theme', 'dark');
  await wizard.press('handleLogProcessingComplete');
  assert.equal(
    wizard.storage.get('lancache_selected_theme'),
    'dark',
    'storage was cleared before the completing PATCH succeeded'
  );
  assert.equal(wizard.initialized(), 0);

  server.refuseSave = () => false;
  await wizard.press('handleLogProcessingComplete');
  assert.equal(wizard.storage.size, 0, 'storage was not cleared after completion succeeded');
  assert.equal(wizard.initialized(), 1);
  wizard.unmount();
});

test('a step saved while the server was away is stored once the connection returns', async (t) => {
  const server = setupServer(t, { currentSetupStep: 'permissions-check' });
  const wizard = await openWizard(t);
  await wizard.settle();
  server.away = true;
  await wizard.setConnected(false);
  await wizard.press('handlePermissionsCheckComplete');
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  assert.equal(server.stored.currentSetupStep, 'permissions-check');
  assert.equal(wizard.message(), FAILURE);

  server.away = false;
  await wizard.setConnected(true);
  for (let draw = 0; draw < 5; draw += 1) await wizard.passWaits();
  assert.equal(
    server.stored.currentSetupStep,
    'import-historical-data',
    'the step was not stored after reconnecting'
  );
  assert.equal(wizard.message(), null, 'the sync failure stayed after reconnecting');

  const sent = server.requests;
  await wizard.setConnected(false);
  await wizard.setConnected(true);
  assert.equal(server.requests, sent, 'reconnecting with nothing unsaved sent requests');
  wizard.unmount();
});
