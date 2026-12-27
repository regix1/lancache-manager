import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import typescript from 'typescript';
import {
  appTranslator,
  bindLifted,
  english as translate,
  liftConstArrow,
  liftHookCallback,
  MemoryStorage,
  parseSource,
  compileToUrl,
  moduleUrl
} from './transpile-module.mjs';
import { hookStore, turns } from './component-hooks.mjs';
import { failedAttempt, failedWith, shownTexts } from './failure-attempt.mjs';
import { ask, challenge, deferred, openTabOn } from './login-hook-drivers.mjs';

const { supportsConcurrentPrefill, canStartPrefill, getPrefillRunProgress } = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts')
);

const path =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPersistentCard.tsx';
const source = parseSource(path, typescript.ScriptKind.TSX);
const body = source.statements
  .filter((node) => !typescript.isImportDeclaration(node))
  .map((node) => node.getText(source))
  .join('\n')
  .replace('export function', 'function');
const compiled = typescript.transpileModule(body, {
  compilerOptions: {
    target: typescript.ScriptTarget.ES2022,
    jsx: typescript.JsxEmit.React,
    jsxFactory: 'h',
    jsxFragmentFactory: 'Fragment'
  }
}).outputText;
const en = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url), 'utf8')
);
const zh = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/zh.json', import.meta.url), 'utf8')
);
const components = Object.fromEntries(
  [
    'ActionMenu',
    'ActionMenuDangerItem',
    'ActionMenuDivider',
    'ActionMenuItem',
    'Button',
    'Card',
    'Alert',
    'Badge',
    'Tooltip',
    'CollapsibleRegion',
    'LoadingSpinner',
    'StatusDot',
    'ChevronDown'
  ].map((name) => [name, name])
);
const reasons = await import(await compileToUrl('../src/types.ts'));
const integrationReasonKeys = reasons.integrationReasonKeys;
const reactUrl = moduleUrl(`
export const useCallback = callback => callback;
export const useState = initial => [typeof initial === 'function' ? initial() : initial, () => undefined];
export const useLayoutEffect = () => undefined;
`);
const { useCountdownTimer } = await import(
  await compileToUrl('../src/hooks/useCountdownTimer.ts', { react: reactUrl })
);
const { VARIANT_BY_STATUS } = await import(await compileToUrl('../src/utils/statusVariant.ts'));
const platformUiPath =
  'src/components/features/management/schedules/scheduled-prefill/scheduledPrefillPlatformUi.ts';
const isScheduledPrefillAnonymousService = (key) => key === 'battleNet';
const loginStore = { state: { error: null }, canceling: false };
const bindings = {
  getScheduledPrefillServiceStatus: bindLifted(
    liftConstArrow(platformUiPath, 'getScheduledPrefillServiceStatus'),
    { isScheduledPrefillAnonymousService }
  ),
  getScheduledPrefillStatusFact: bindLifted(
    liftConstArrow(platformUiPath, 'getScheduledPrefillStatusFact'),
    { VARIANT_BY_STATUS }
  ),
  SCHEDULED_PREFILL_PLATFORM_UI: {
    steam: { icon: 'SteamIcon' },
    battleNet: { icon: 'BlizzardIcon' }
  },
  isPersistentLoginIntegrationReuse: () => false,
  integrationReasonKeys,
  getIntegrationReasonKey: reasons.getIntegrationReasonKey,
  useCountdownTimer,
  useRetry: (onRetry) => ({ running: false, retry: () => void onRetry() }),
  supportsConcurrentPrefill,
  canStartPrefill,
  getPrefillRunProgress,
  ...components,
  h: (type, props, ...children) => ({ type, props: props ?? {}, children }),
  Fragment: 'fragment',
  useEffect: () => undefined,
  useRef: (value) => ({ current: value }),
  useState: (value) => [value, () => undefined],
  useId: () => 'container-settings',
  useMediaQuery: () => false,
  useTranslation: () => ({ t: translate }),
  useFormattedDateTime: () => '',
  usePersistentLoginStoreState: () => loginStore.state,
  getPersistentLoginFailure: (state) => state.error,
  usePersistentLoginCanceling: () => loginStore.canceling,
  useActivityStatus: () => ({ isActive: () => true }),
  isScheduledPrefillAnonymousService,
  getPersistentServiceId: (key) => key,
  SCHEDULED_PREFILL_BUTTON_SIZE: 'sm',
  formatTimeRemaining: () => '',
  formatBytes: () => ''
};
const render = new Function(
  ...Object.keys(bindings),
  `${compiled}\nreturn ScheduledPrefillPersistentCard;`
)(...Object.values(bindings));
const flatten = (node) => {
  if (node === null || node === undefined || typeof node === 'boolean') return [];
  if (Array.isArray(node)) return node.flatMap(flatten);
  if (typeof node !== 'object') return [node];
  return [node, ...node.children.flatMap(flatten)];
};
const card = (props = {}) =>
  flatten(
    render({
      serviceKey: 'steam',
      container: { isRunning: true, isAuthenticated: false, activeRunCount: 0 },
      listLoaded: true,
      listFailed: false,
      onStart: () => undefined,
      onStop: () => undefined,
      onLogout: () => undefined,
      onLogin: () => undefined,
      ...props
    })
  );
const text = (nodes) =>
  nodes
    .flatMap((node) =>
      typeof node === 'string' ? [node] : node?.type === 'Tooltip' ? [node.props.content] : []
    )
    .join(' ');
test('a container whose first status is still loading reads Checking like its account and guesses no stopped status', () => {
  const nodes = card({ container: undefined, listLoaded: false });
  const checking = en.management.schedules.services.scheduledPrefill.config.serviceStatus.checking;
  const running = en.status.words.running;

  assert.equal(nodes.filter((node) => node.type === 'StatusDot').length, 0);
  assert.equal(nodes.filter((node) => node.type === 'LoadingSpinner').length, 0);
  assert.equal(nodes.filter((node) => node === checking).length, 2);
  assert.equal(nodes.filter((node) => node === running).length, 0);
  assert.equal(text(nodes).includes(en.status.words.canceled), false);
  assert.equal(text(nodes).includes(en.prefill.persistent.stopped), false);
  const start = nodes.find(
    (node) =>
      node.type === 'Button' &&
      node.children.includes(translate('prefill.persistent.actions.start'))
  );
  assert.equal(start.props.disabled, true);
});

test('container lifecycle states render shared status words in English and Chinese', () => {
  for (const [locale, expected] of [
    [
      'en',
      {
        checking: en.management.schedules.services.scheduledPrefill.config.serviceStatus.checking,
        running: en.status.words.running,
        canceling: en.status.words.canceling,
        stopped: en.prefill.persistent.stopped
      }
    ],
    [
      'zh',
      {
        checking: zh.management.schedules.services.scheduledPrefill.config.serviceStatus.checking,
        running: zh.status.words.running,
        canceling: zh.status.words.canceling,
        stopped: zh.prefill.persistent.stopped
      }
    ]
  ]) {
    const t = appTranslator.getFixedT(locale);
    // A container and an account the browser has not heard about yet share the one word.
    assert.equal(
      bindings.getScheduledPrefillStatusFact('checking', undefined, t).label,
      expected.checking
    );
    assert.equal(
      bindings.getScheduledPrefillStatusFact('starting', undefined, t).label,
      expected.running
    );
    assert.equal(
      bindings.getScheduledPrefillStatusFact('stopping', undefined, t).label,
      expected.canceling
    );
    assert.equal(
      bindings.getScheduledPrefillStatusFact('stopped', undefined, t).label,
      expected.stopped
    );
    assert.equal(
      bindings.getScheduledPrefillStatusFact('running', undefined, t).label,
      expected.running
    );
  }
});

for (const [reason, sentence] of [
  ['account-required', en.errors.integration.accountRequired],
  ['no-saved-login', en.errors.integration.noSavedLogin]
]) {
  test(`saved login explains ${reason} without displaying an unavailable account`, () => {
    const nodes = card({
      integrationLoginAvailability: { available: false, account: 'other-account', reason }
    });
    assert.ok(text(nodes).includes(sentence));
    assert.equal(text(nodes).includes('other-account'), false);
  });
}

test('absent availability explains why saved-login reuse is disabled without displaying an account', () => {
  const nodes = card({ integrationLoginAvailability: undefined });
  assert.ok(text(nodes).includes(en.errors.integration.statusUnavailable));
  assert.equal(text(nodes).includes('other-account'), false);
  const reuse = nodes.find(
    (node) =>
      node.type === 'Button' &&
      node.children.includes(
        translate(
          'management.schedules.services.scheduledPrefill.config.persistentContainers.reuseIntegrationLogin'
        )
      )
  );
  assert.ok(reuse);
  assert.equal(reuse.props.disabled, true);
});

test('available current-account login displays its own username', () => {
  const nodes = card({
    integrationLoginAvailability: { available: true, account: 'my-steam-login', reason: null }
  });
  assert.ok(text(nodes).includes('Saved login: my-steam-login.'));
});

test('loading and authentication display their own status', () => {
  const loading = card({ integrationLoginAvailabilityLoading: true });
  assert.ok(text(loading).includes('Checking your saved login'));
  assert.ok(loading.some((node) => node.type === 'Button' && node.props.disabled));
  const busy = card({
    authenticating: true,
    integrationLoginAvailability: { available: false, reason: 'no-saved-login' }
  });
  assert.ok(busy.some((node) => node.type === 'LoadingSpinner' && node.props.inline));
});

for (const [when, daysAhead, expired] of [
  ['a day ahead', 1, false],
  ['a day ago', -1, true]
])
  test(`the rendered countdown consumes an absolute expiry ${when}`, () => {
    const authExpiresAtUtc = new Date(Date.now() + daysAhead * 86_400_000).toISOString();
    const nodes = card({
      container: { isRunning: true, isAuthenticated: true, activeRunCount: 0, authExpiresAtUtc }
    });
    assert.ok(text(nodes).includes(en.prefill.persistent.reloginRequiredBy));
    assert.equal(text(nodes).includes(en.prefill.persistent.signInExpired), expired);
    if (!expired)
      assert.ok(text(nodes).includes(translate('prefill.persistent.timeRemaining', { time: '' })));
  });

test('REST false flags override stale activity and remove download state', () => {
  const stopped = card({
    container: { isRunning: false, isAuthenticated: false, activeRunCount: 0 }
  });
  assert.ok(text(stopped).includes(translate('prefill.persistent.stopped')));
  assert.ok(
    stopped.some(
      (node) =>
        node.type === 'Button' &&
        node.children.includes(translate('prefill.persistent.actions.start'))
    )
  );
  const loggedOut = card();
  assert.ok(
    text(loggedOut).includes(
      translate(
        'management.schedules.services.scheduledPrefill.config.platforms.status.loginRequired'
      )
    )
  );
  assert.equal(
    loggedOut.some((node) => node.props?.role === 'progressbar'),
    false
  );
});

test('new locale entries match in both languages and preserve placeholders', () => {
  for (const key of ['savedLoginChecking', 'savedLoginAvailable']) {
    const prefix = [
      'management',
      'schedules',
      'services',
      'scheduledPrefill',
      'config',
      'persistentContainers',
      key
    ];
    const english = prefix.reduce((value, name) => value[name], en);
    const chinese = prefix.reduce((value, name) => value[name], zh);
    assert.equal(typeof chinese, 'string');
    assert.deepEqual(chinese.match(/{{\w+}}/g), english.match(/{{\w+}}/g));
  }
});

test('availability responses from a previous LANCache account are discarded', async () => {
  const identity = { current: 'first-account' };
  const availabilityIdentity = { current: '' };
  const errorsIdentity = { current: '' };
  let finish;
  let visible = new Map();
  let errors = {};
  const load = bindLifted(
    liftHookCallback(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'useCallback',
      'const requestIdentity = privateAvailabilityIdentityRef.current'
    ),
    {
      privateAvailabilityIdentityRef: identity,
      integrationLoginRequestRef: { current: null },
      integrationLoginAvailabilityIdentityRef: availabilityIdentity,
      integrationLoginErrorsIdentityRef: errorsIdentity,
      canUseSavedLogin: true,
      requiresIndividualAccount: false,
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam'],
      getPersistentServiceId: (key) => key,
      ApiService: {
        getPersistentIntegrationLoginAvailability: () =>
          new Promise((resolve) => {
            finish = resolve;
          })
      },
      noteSavedLogin: () => undefined,
      setIntegrationLoginAvailabilityByService: (value) => {
        visible = typeof value === 'function' ? value(visible) : value;
      },
      setIntegrationLoginErrors: (value) => {
        errors = typeof value === 'function' ? value(errors) : value;
      },
      setIntegrationLoginAvailabilityIdentity: (value) => {
        availabilityIdentity.current = value;
      },
      setIntegrationLoginErrorsIdentity: (value) => {
        errorsIdentity.current = value;
      },
      setLoadingIntegrationLoginAvailability: () => undefined,
      isAbortError: () => false,
      getErrorMessage: (error) => error.message
    }
  );
  const request = load();
  identity.current = 'second-account';
  finish({ available: true, account: 'first-steam-login', reason: null });
  await request;
  assert.equal(visible.size, 0);
  assert.deepEqual(errors, {});
  assert.equal(availabilityIdentity.current, '');
  assert.equal(errorsIdentity.current, '');
});

test('same-account availability keeps settled services and reports only failed reads', async () => {
  const identity = { current: 'current-account' };
  const availabilityIdentity = { current: 'current-account' };
  const errorsIdentity = { current: 'current-account' };
  let visible = new Map([['steam', { available: true, account: 'settled-steam', reason: null }]]);
  let errors = {};
  let loading = null;
  const load = bindLifted(
    liftHookCallback(
      'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts',
      'useCallback',
      'const requestIdentity = privateAvailabilityIdentityRef.current'
    ),
    {
      privateAvailabilityIdentityRef: identity,
      integrationLoginRequestRef: { current: null },
      integrationLoginAvailabilityIdentityRef: availabilityIdentity,
      integrationLoginErrorsIdentityRef: errorsIdentity,
      failedAttempt,
      canUseSavedLogin: true,
      requiresIndividualAccount: false,
      SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epicGames'],
      getPersistentServiceId: (key) => key,
      ApiService: {
        getPersistentIntegrationLoginAvailability: async (serviceKey) => {
          if (serviceKey === 'steam') throw new Error('steam unavailable');
          return { available: true, account: 'current-epic', reason: null };
        }
      },
      noteSavedLogin: () => undefined,
      setIntegrationLoginAvailabilityByService: (value) => {
        visible = typeof value === 'function' ? value(visible) : value;
      },
      setIntegrationLoginErrors: (value) => {
        errors = typeof value === 'function' ? value(errors) : value;
      },
      setIntegrationLoginAvailabilityIdentity: (value) => {
        availabilityIdentity.current = value;
      },
      setIntegrationLoginErrorsIdentity: (value) => {
        errorsIdentity.current = value;
      },
      setLoadingIntegrationLoginAvailability: (value) => {
        loading = value;
      },
      isAbortError: () => false,
      getErrorMessage: (error) => error.message
    }
  );

  await load();

  assert.equal(loading, false);
  assert.equal(visible.get('steam').account, 'settled-steam');
  assert.equal(visible.get('epicGames').account, 'current-epic');
  assert.deepEqual(shownTexts(errors), { steam: 'steam unavailable' });
  assert.equal(availabilityIdentity.current, 'current-account');
  assert.equal(errorsIdentity.current, 'current-account');
});

test('sign in opens the existing modal and successful login refreshes server state', () => {
  const managerSource = parseSource(
    'src/components/features/management/steam/SteamLoginManager.tsx',
    typescript.ScriptKind.TSX
  );
  const managerBody = managerSource.statements
    .filter((node) => !typescript.isImportDeclaration(node) && !typescript.isExportAssignment(node))
    .map((node) => node.getText(managerSource))
    .join('\n');
  const managerCompiled = typescript.transpileModule(managerBody, {
    compilerOptions: {
      target: typescript.ScriptTarget.ES2022,
      jsx: typescript.JsxEmit.React,
      jsxFactory: 'h',
      jsxFragmentFactory: 'Fragment'
    }
  }).outputText;
  const { hooks, draw } = hookStore({ effects: false });
  let success;
  let refreshes = 0;
  const modes = [];
  const managerBindings = {
    ...bindings,
    ...Object.fromEntries(
      [
        'User',
        'UserCheck',
        'HelpPopover',
        'HelpSection',
        'HelpNote',
        'HelpDefinition',
        'SegmentedControl',
        'HeldHeight',
        'SteamAuthModal'
      ].map((name) => [name, name])
    ),
    useState: hooks.useState,
    useSteamAuth: () => ({
      access: { canManage: true, canSignIn: true, canLogout: true },
      steamAuthMode: 'authenticated',
      username: 'mapping-login',
      error: null,
      refreshSteamAuth: () => {
        refreshes++;
      },
      setSteamAuthMode: (value) => {
        modes.push(value);
      }
    }),
    useSteamAuthentication: (options) => {
      success = options.onSuccess;
      return { state: { loading: false }, actions: {} };
    },
    useAuth: () => ({
      authenticationEnabled: true,
      authMode: 'authenticated',
      accountId: 'a',
      sessionId: 'a'
    })
  };
  const manager = new Function(
    ...Object.keys(managerBindings),
    `${managerCompiled}\nreturn SteamLoginManager;`
  )(...Object.values(managerBindings));
  const renderManager = () =>
    flatten(draw(() => manager({ authMode: 'authenticated', mockMode: false })));
  const nodes = renderManager();
  const button = nodes.find((node) => node.type === 'Button' && node.children.includes('Sign In'));
  assert.ok(button);
  assert.equal(nodes.find((node) => node.type === 'SteamAuthModal')?.props.opened, false);
  button.props.onClick();
  assert.equal(renderManager().find((node) => node.type === 'SteamAuthModal')?.props.opened, true);
  success('Signed in');
  assert.equal(renderManager().find((node) => node.type === 'SteamAuthModal')?.props.opened, false);
  assert.equal(refreshes, 1);
  assert.deepEqual(modes, []);
});

test('while a cancel is ending the old login, the status line says so and Log in waits', () => {
  loginStore.canceling = true;
  try {
    const nodes = card();
    const serviceStatus = en.management.schedules.services.scheduledPrefill.config.serviceStatus;
    assert.ok(text(nodes).includes(serviceStatus.cancelingLogin));
    assert.equal(text(nodes).includes(serviceStatus.loginFailed), false);
    const buttons = nodes.filter((node) => node.type === 'Button');
    const login = buttons.find((node) =>
      node.children.includes(
        translate('management.schedules.services.scheduledPrefill.config.loginToSteam')
      )
    );
    assert.ok(login);
    assert.equal(login.props.disabled, true);
    assert.equal(
      buttons.some((button) =>
        flatten(button.children).some((node) => node.type === 'LoadingSpinner')
      ),
      false
    );
  } finally {
    loginStore.canceling = false;
  }
});

/** The card on a store of its own: `failure(state, running)` is the failure it shows for a stored sign-in. */
const liveCard = () => {
  const store = hookStore();
  const live = {
    ...bindings,
    ...store.hooks,
    failedAttempt,
    failedWith,
    loginAttemptTimeoutMs: () => 600_000
  };
  const Card = new Function(
    ...Object.keys(live),
    `${compiled}\nreturn ScheduledPrefillPersistentCard;`
  )(...Object.values(live));
  const failure = (state, authenticating = false) => {
    loginStore.state = state;
    const draw = () =>
      store.draw(() =>
        Card({
          serviceKey: 'steam',
          container: { isRunning: true, isAuthenticated: false, activeRunCount: 0 },
          listLoaded: true,
          listFailed: false,
          action: null,
          authenticating
        })
      );
    // React draws again at once when a draw sets the component's own state; the store does not.
    draw();
    const alerts = flatten(draw()).filter((node) => node.type === 'Alert');
    assert.ok(alerts.length < 2, 'the card shows two failures');
    return alerts.map(({ props, children }) => ({
      title: props.title ?? null,
      text: children[0]
    }))[0];
  };
  return { failure, unmount: store.unmount };
};

test('a cancel the server did not confirm shows its sentence without "Failed to sign in", also during the next sign-in', () => {
  const NOT_CANCELED = translate('prefill.persistent.loginNotCanceled');
  const SIGN_IN_FAILED = translate('common.errors.signInFailed', {
    platform: translate('prefill.persistent.services.steam')
  });
  const canceled = { error: { text: NOT_CANCELED }, endReason: 'cancelFailed' };
  const running = { error: null, endReason: null };
  const timedOut = {
    title: translate('prefill.persistent.loginTimedOutTitle'),
    text: translate('prefill.persistent.loginTimedOutBody', { count: 10 })
  };
  const account = liveCard();
  try {
    assert.deepEqual(account.failure(canceled), { title: null, text: NOT_CANCELED });
    assert.deepEqual(
      account.failure(running, true),
      { title: null, text: NOT_CANCELED },
      'the sentence changed when the next sign-in started'
    );

    const refused = { title: SIGN_IN_FAILED, text: 'Wrong password' };
    const wrongPassword = { error: { text: 'Wrong password' }, endReason: null };
    assert.deepEqual(account.failure(wrongPassword), refused);
    assert.deepEqual(account.failure(running, true), refused, 'held during the next sign-in');

    const expired = { error: { text: 'Signed out' }, endReason: 'timedOut' };
    assert.deepEqual(account.failure(expired), timedOut);
    assert.deepEqual(account.failure(running, true), timedOut, 'held during the next sign-in');
  } finally {
    account.unmount();
    loginStore.state = { error: null };
  }
});

/** A container's sign-in at its password step, with the read after a reconnect still out. */
const reconnectReadOut = async (t) => {
  const flow = await openTabOn(t);
  await flow.start();
  const read = deferred();
  flow.poll = () => read.promise;
  flow.reconnect();
  return {
    flow,
    answer: async (question) => {
      read.resolve({ ...question, sessionId: 'session' });
      await turns(3);
    },
    question: () => flow.store.getPersistentLoginState('Steam').pendingChallenge.challengeId
  };
};

test('a code step pushed while the read after a reconnect is out stays when the older answer comes', async (t) => {
  const { flow, answer, question } = await reconnectReadOut(t);
  assert.equal(question(), 'first');
  flow.handlers.get('challenge:Steam')({
    sessionId: 'session',
    challenge: challenge('code', '2fa')
  });
  await answer(challenge('first', 'password'));
  assert.equal(question(), 'code');
  assert.equal(flow.render().state.needsTwoFactor, true, 'the code step left the window');
});

test('a session update without a step during the read after a reconnect keeps its code step', async (t) => {
  const { flow, answer, question } = await reconnectReadOut(t);
  flow.handlers.get('session:Steam')({
    id: 'session',
    authState: 'LoggingIn',
    loginAttempt: 7,
    loginWaitKey: null
  });
  await answer(challenge('code', '2fa'));
  assert.equal(question(), 'code');
  assert.equal(flow.render().state.needsTwoFactor, true, 'the missed code step never showed');
});

/** What the server pushes while the read after a page reload is out, with the read's answer and the step to show. */
const DURING_RELOAD_READ = {
  'a code step stays when the older answer comes': {
    push: ['challenge:Steam', { sessionId: 'session', challenge: challenge('code', '2fa') }],
    answered: challenge('first', 'password')
  },
  'a session update without a step keeps the code step of the answer': {
    push: ['session:Steam', { id: 'session', authState: 'LoggingIn', loginAttempt: 7 }],
    answered: challenge('code', '2fa')
  }
};

for (const [order, { push, answered }] of Object.entries(DURING_RELOAD_READ))
  test(`pushed while the read after a page reload is out: ${order}`, async (t) => {
    const storage = new MemoryStorage();
    const left = await openTabOn(t, storage);
    await left.start();
    left.hide();
    left.depart();

    const flow = await openTabOn(t, storage);
    const texts = flow.store.persistentLoginMessages((key) => key, 'Steam');
    assert.equal(flow.store.restorePersistentLoginClock('Steam', 'session', texts), true);
    const read = deferred();
    flow.poll = () => read.promise;
    const reading = flow.store.reconcilePersistentLoginFromServer('Steam', 'session', texts);
    const [name, body] = push;
    flow.handlers.get(name)(body);
    read.resolve({ ...answered, sessionId: 'session' });
    assert.equal(await reading, 'challenge', 'a container window opens only for a step');
    assert.equal(flow.store.getPersistentLoginState('Steam').pendingChallenge.challengeId, 'code');
    assert.equal(flow.render().state.needsTwoFactor, true, 'the code step is not in the window');
  });

/** What reaches the page after the Cancel, before or as the first step of the canceled sign-in. */
const AFTER_EARLY_CANCEL = {
  'the step is the next message': async ({ page, step }) => page.prompt(step),
  'a subscribe answers with the number from before': async ({ page, step }) => {
    page.session({ authState: 'NotAuthenticated', loginAttempt: 0 });
    page.prompt(step);
  },
  'a session update carries the canceled number': async ({ page, step }) => {
    page.session({ authState: 'LoggingIn', loginAttempt: 1 });
    page.prompt(step);
  },
  'a sign-in state carries the canceled number': async ({ page, step }) => {
    page.state('LoggingIn', 1);
    page.prompt(step);
  },
  'the step is read instead of pushed': async ({ flow, page, step }) => {
    flow.poll = async () => step;
    await page.read();
  }
};

for (const [order, arrive] of Object.entries(AFTER_EARLY_CANCEL))
  test(`a sign-in canceled before its number is known stays closed: ${order}`, async (t) => {
    const flow = await openTabOn(t);
    flow.startReply = () => new Promise(() => undefined);
    const page = await flow.sessionDriver();
    void page.logIn();
    await turns(2);
    await page.render().actions.cancel();
    assert.equal(page.sent('cancel').length, 1, 'the cancel was not sent');

    await arrive({ flow, page, step: ask('canceled', '2fa', { attempt: 1 }) });
    await turns(2);
    assert.equal(page.entry.pendingChallenge, null, 'the canceled sign-in opened its step');

    flow.startReply = async () => ask('own', '2fa', { attempt: 2 });
    void page.logIn();
    await turns(4);
    assert.equal(
      page.entry.pendingChallenge?.challengeId,
      'own',
      'the Log in after the cancel did not open its own step'
    );
    page.prompt(ask('own-next', 'steamguard', { attempt: 2 }));
    assert.equal(page.entry.pendingChallenge.challengeId, 'own-next');
  });

/** A sign-in that waits at a question on each page: how the server's session update ends it, and what its window reads. */
const ENDED_ON = {
  Schedules: async (flow, service) => {
    await flow.start();
    return {
      end: (loginEnding) =>
        flow.handlers.get(`session:${service}`)({ id: 'session', loginAttempt: 7, loginEnding }),
      attempt: 7,
      state: () => flow.render().state
    };
  },
  Prefill: async (flow, service) => {
    flow.startReply = async () => ask('question', 'password');
    const page = await flow.sessionDriver(service);
    void page.logIn();
    await turns(4);
    return {
      end: (loginEnding) =>
        page.session({ authState: 'NotAuthenticated', loginAttempt: 8, loginEnding }),
      attempt: 8,
      state: () => page.render().state
    };
  }
};

for (const [place, waiting] of Object.entries(ENDED_ON))
  for (const service of ['Steam', 'Epic', 'Xbox'])
    test(`${place}: the ${service} window names a saved login its container could not read`, async (t) => {
      const flow = await openTabOn(t, new MemoryStorage(), service);
      const signIn = await waiting(flow, service);
      assert.equal(signIn.state().hasChallenge, true, 'the sign-in does not wait at a question');
      signIn.end({
        loginAttempt: signIn.attempt,
        status: 'failed',
        stageKey: 'errors.prefill.loginFileUnreadable'
      });

      const { error, hasChallenge } = signIn.state();
      assert.equal(error, 'errors.prefill.loginFileUnreadable');
      assert.equal(hasChallenge, false, 'the question stays open after the sign-in ended');
      assert.equal(
        translate(error),
        "The container could not read its saved login. Check the server logs and the permissions on the container's Config folder."
      );
      assert.notEqual(zh.errors.prefill.loginFileUnreadable, undefined);
    });
