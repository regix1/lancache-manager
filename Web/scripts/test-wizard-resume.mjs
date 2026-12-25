import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { heldPage, mount } from './component-hooks.mjs';
import { assertOk, failedAttempt, isTimeoutError } from './failure-attempt.mjs';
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
        stripNulls({ ...install({ isCompleted: server.isCompleted }), ...server.stored })
      );
      return server.holdReads ? hold(server.heldReads, answer) : answer;
    }
    const save = JSON.parse(body);
    server.saves.push(save);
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
  const setupStatus = mount('src/contexts/SetupStatusContext.tsx', 'SetupStatusProvider', {
    i18n: { t: (key) => key },
    useAuth: () => ({ isLoading: false, authMode: 'authenticated' }),
    ApiService: api,
    assertOk,
    API_BASE: '/api',
    getErrorMessage: (error) => error.message,
    isTimeoutError,
    failedAttempt,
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
    isAdminAccountRequired: () => false,
    ApiService: api,
    isTimeoutError
  });
  let wizard;
  const page = heldPage(
    () => {
      drawSetup();
      wizard = flow.draw({ onInitialized: () => undefined });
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
    message: () => setup.syncError?.text ?? null,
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
