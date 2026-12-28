import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import typescript from 'typescript';
import {
  appTranslator as translator,
  bindLifted,
  collectNodes,
  compileToUrl,
  declaredValue,
  englishI18n,
  findSoleNode,
  liftHookCallback,
  moduleUrl,
  parseSource,
  transpile
} from './transpile-module.mjs';
import { shippedUtils } from './lifted-handlers.mjs';
import { ApiError } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';

const componentPath = 'src/components/features/prefill/PrefillHomePage.tsx';
const panelPath = 'src/components/features/prefill/PrefillPanel.tsx';
const panelUtil = await shippedUtils(panelPath, {
  '@/i18n': englishI18n,
  '@services/auth.service': moduleUrl('export default { sessionId: null };')
});
const MAX_THREAD_VALUE = declaredValue(
  'src/components/features/prefill/hooks/prefillConstants.ts',
  'MAX_THREAD_VALUE'
);
const eventPath = 'src/components/features/prefill/hooks/usePrefillEventHandlers.ts';
const signalRPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
const prefillTypes = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts')
);
const source = parseSource(componentPath, typescript.ScriptKind.TSX);

const functionSource = (name) =>
  findSoleNode(
    source,
    `${name} function`,
    (node) => typescript.isFunctionDeclaration(node) && node.name?.getText(source) === name
  ).getText(source);

const Button = Symbol('Button');
const Fragment = Symbol('Fragment');
const services = ['steam', 'epic', 'battlenet', 'riot', 'xbox'].map((id) => ({
  id,
  displayName: id,
  icon: Symbol(`${id} icon`),
  homeCardClass: `prefill-service-card--${id}`,
  homeDescriptionKey: `prefill.home.${id}.description`,
  homeFeatureKeys: [`prefill.home.${id}.feature`],
  homeLoginNoteKey: `prefill.home.${id}.loginNote`
}));

const h = (type, props, ...children) => ({
  type,
  props: {
    ...props,
    children: children.length <= 1 ? children[0] : children
  }
});

const compiled = transpile(
  `${functionSource('ServiceFeatureList')}\n${functionSource('PrefillHomePage').replace(/^export\s+/, '')}`,
  typescript.ModuleKind.CommonJS,
  {
    jsx: typescript.JsxEmit.React,
    jsxFactory: 'h',
    jsxFragmentFactory: 'Fragment'
  }
);

const PrefillHomePage = new Function(
  'useEffect',
  'useMemo',
  'useState',
  'useTranslation',
  'useMediaQuery',
  'useMockMode',
  'PREFILL_SERVICES',
  'Button',
  'DisabledActionGate',
  'CollapsibleRegion',
  'Shield',
  'ChevronDown',
  'h',
  'Fragment',
  `${compiled}\nreturn PrefillHomePage;`
)(
  (effect) => effect(),
  (create) => create(),
  (initial) => [initial, () => undefined],
  () => ({ t: (key) => key }),
  () => false,
  () => ({ mockMode: false }),
  services,
  Button,
  Symbol('DisabledActionGate'),
  Symbol('CollapsibleRegion'),
  Symbol('Shield'),
  Symbol('ChevronDown'),
  h,
  Fragment
);

const render = (onServiceStart, overrides = {}) =>
  PrefillHomePage({
    onServiceStart,
    isAdmin: false,
    steamPrefillEnabled: true,
    epicPrefillEnabled: false,
    battlenetPrefillEnabled: false,
    riotPrefillEnabled: false,
    xboxPrefillEnabled: false,
    ...overrides
  });

const visit = (value, found = []) => {
  if (Array.isArray(value)) {
    value.forEach((item) => visit(item, found));
    return found;
  }
  if (!value || typeof value !== 'object') return found;
  found.push(value);
  visit(value.props?.children, found);
  return found;
};

const startButtons = (tree) =>
  visit(tree).filter(
    (node) => node.type === Button && node.props.children === 'prefill.home.startSession'
  );

const eventCallback = (eventName) => {
  const eventSource = parseSource(eventPath, typescript.ScriptKind.TSX);
  const registration = findSoleNode(eventSource, `${eventName} registration`, (node) => {
    if (!typescript.isCallExpression(node) || node.arguments.length < 2) return false;
    if (!typescript.isPropertyAccessExpression(node.expression)) return false;
    return (
      node.expression.name.getText(eventSource) === 'on' &&
      node.arguments[0].getText(eventSource).includes(`'${eventName}'`) &&
      typescript.isArrowFunction(node.arguments[1])
    );
  });
  return registration.arguments[1].getText(eventSource);
};

test('one-service guest waits for the existing Start Session button', () => {
  const starts = [];
  const tree = render((service) => starts.push(service));

  assert.equal(starts.length, 0);
  assert.notEqual(tree, null);
  const buttons = startButtons(tree);
  assert.equal(buttons.length, 1);

  buttons[0].props.onClick();
  assert.deepEqual(starts, ['steam']);

  render((service) => starts.push(service));
  render((service) => starts.push(service));
  assert.deepEqual(starts, ['steam']);
});

test('the owner terminal callback returns to Start without replacement', () => {
  const starts = [];
  const ended = [];
  const state = [];
  const bindings = {
    sessionRef: { current: { id: 'steam-session' } },
    addLog: () => undefined,
    t: (key) => key,
    setSession: (value) => state.push(['session', value]),
    setIsLoggedIn: (value) => state.push(['loggedIn', value]),
    clearAllPrefillStorage: () => undefined,
    onSessionEnd: () => ended.push('ended'),
    endSession: () => {
      state.push(['session', null]);
      ended.push('ended');
    }
  };
  const ownerEnded = bindLifted(eventCallback('SessionEnded'), bindings);

  ownerEnded({
    sessionId: 'steam-session',
    reason: 'ended',
    reasonKey: 'signalr.prefillSession.stopped'
  });
  assert.ok(state.some(([name, value]) => name === 'session' && value === null));
  assert.equal(startButtons(render((service) => starts.push(service))).length, 1);

  ownerEnded({
    sessionId: 'steam-session',
    reason: 'duplicate',
    reasonKey: 'signalr.prefillSession.stopped'
  });
  assert.equal(startButtons(render((service) => starts.push(service))).length, 1);
  assert.equal(starts.length, 0);
  assert.equal(ended.length, 2);
});

test('grant filtering and create-error retry remain explicit', () => {
  const starts = [];
  const multiple = render((service) => starts.push(service), { epicPrefillEnabled: true });
  assert.equal(startButtons(multiple).length, 2);

  const none = render((service) => starts.push(service), { steamPrefillEnabled: false });
  assert.equal(startButtons(none).length, 0);

  const retry = startButtons(render((service) => starts.push(service)));
  assert.equal(retry.length, 1);
  retry[0].props.onClick();
  assert.deepEqual(starts, ['steam']);
});

test('no card claims Ready or draws its own error box', () => {
  const nodes = visit(
    render(() => undefined, { epicPrefillEnabled: true, xboxPrefillEnabled: true })
  );
  assert.equal(nodes.filter((node) => node.props?.children === 'prefill.home.ready').length, 0);
  assert.equal(nodes.filter((node) => node.props?.className === 'prefill-service-error').length, 0);
});

test('a failed or overtaken settings read never shows values nobody saved', async () => {
  const shownOS = [];
  const errors = [];
  const replies = [];
  const services = [];
  const load = bindLifted(liftHookCallback(panelPath, 'useCallback', 'setMaxThreadLimit'), {
    ApiService: {
      getPrefillDefaults: (service) => {
        services.push(service);
        return new Promise((resolve, reject) => replies.push({ resolve, reject }));
      }
    },
    serviceId: 'steam',
    MAX_THREAD_VALUE,
    getErrorMessage: (error) => error.message,
    defaultsRequestRef: { current: 0 },
    setDefaultsLoading: () => undefined,
    localPickRef: { current: null },
    localOsPickRef: { current: null },
    localModePickRef: { current: null },
    localLanguagesPickRef: { current: null },
    setMode: () => undefined,
    setSelectedOS: (next) => shownOS.push(next([])),
    setMaxThreadLimit: () => undefined,
    setAutoMaxConcurrency: () => undefined,
    setMaxConcurrency: () => undefined,
    setDefaultsError: (value) => errors.push(value)
  });
  const saved = (operatingSystems) => ({ operatingSystems });

  const overtaken = load();
  const current = load();
  replies[1].resolve(saved(['linux']));
  await current;
  replies[0].resolve(saved(['windows']));
  await overtaken;
  assert.deepEqual(shownOS, [['linux']]);

  const failed = load();
  replies[2].reject(new Error('HTTP 502'));
  await failed;
  assert.deepEqual(errors, [null, 'HTTP 502']);
  // Each panel reads the settings of its own service.
  assert.deepEqual(services, Array(3).fill('steam'));
});

test('a settings read keeps an unsaved pick and caps every value at the thread limit', async () => {
  const shown = [];
  const autoBudgets = [];
  const localPickRef = { current: null };
  let reply;
  const load = bindLifted(liftHookCallback(panelPath, 'useCallback', 'setMaxThreadLimit'), {
    ApiService: { getPrefillDefaults: async () => reply },
    serviceId: 'steam',
    MAX_THREAD_VALUE,
    getErrorMessage: (error) => error.message,
    defaultsRequestRef: { current: 0 },
    setDefaultsLoading: () => undefined,
    localPickRef,
    localOsPickRef: { current: null },
    localModePickRef: { current: null },
    localLanguagesPickRef: { current: null },
    setMode: () => undefined,
    setSelectedOS: () => undefined,
    setMaxThreadLimit: () => undefined,
    setAutoMaxConcurrency: (value) => autoBudgets.push(value),
    setMaxConcurrency: (value) => shown.push(value),
    setDefaultsError: () => undefined
  });
  const defaults = (maxConcurrency, maxThreadLimit) => ({
    operatingSystems: ['windows'],
    maxConcurrency,
    maxThreadLimit,
    autoMaxConcurrency: 64
  });

  reply = defaults('256', null);
  await load();
  reply = defaults('max', null);
  await load();
  reply = defaults('max', 256);
  await load();
  reply = defaults('32', 8);
  await load();
  // A pick whose save has not answered yet.
  localPickRef.current = { value: '16', save: new Promise(() => undefined) };
  reply = defaults('32', null);
  await load();
  reply = defaults('32', 8);
  await load();
  assert.deepEqual(shown, ['128', '128', '128', '8', '16', '8']);
  assert.deepEqual(autoBudgets, Array(6).fill(64));
});

test('a reconnect reload clears a failed settings read and brings the controls back', async () => {
  const panel = parseSource(panelPath, typescript.ScriptKind.TSX);
  const reconnect = findSoleNode(
    panel,
    'settings reload on reconnect',
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(panel) === 'useReconnectRefetch' &&
      node.arguments[1]?.getText(panel).includes('loadPrefillDefaults')
  );
  const replies = [
    () => Promise.reject(new Error('HTTP 502')),
    () => Promise.resolve({ operatingSystems: ['linux'] })
  ];
  let shownError;
  const load = bindLifted(liftHookCallback(panelPath, 'useCallback', 'setMaxThreadLimit'), {
    ApiService: { getPrefillDefaults: () => replies.shift()() },
    serviceId: 'steam',
    MAX_THREAD_VALUE,
    getErrorMessage: (error) => error.message,
    defaultsRequestRef: { current: 0 },
    setDefaultsLoading: () => undefined,
    localPickRef: { current: null },
    localOsPickRef: { current: null },
    localModePickRef: { current: null },
    localLanguagesPickRef: { current: null },
    setMode: () => undefined,
    setSelectedOS: () => undefined,
    setMaxThreadLimit: () => undefined,
    setAutoMaxConcurrency: () => undefined,
    setMaxConcurrency: () => undefined,
    setDefaultsError: (value) => {
      shownError = value;
    }
  });

  await load();
  assert.equal(shownError, 'HTTP 502');
  let reload;
  bindLifted(reconnect.arguments[1].getText(panel), {
    loadPrefillDefaults: () => (reload = load())
  })();
  await reload;
  // A null error is what swaps the box back to the command controls.
  assert.equal(shownError, null);
});

test('a failed settings save raises one popup, and a guest sends no save', async () => {
  const failure = new Error('Server refused');
  const sent = [];
  const notified = [];
  const save = (isAdmin, sessionType = isAdmin ? 'admin' : 'guest') =>
    bindLifted(liftHookCallback(panelPath, 'useCallback', 'ApiService.updatePrefillDefaults'), {
      isAdmin,
      sessionType,
      API_BASE: '/api',
      fetch: async (...request) => {
        sent.push(request);
        throw failure;
      },
      ApiService: {
        getJsonFetchOptions: () => ({}),
        updatePrefillDefaults: async (body) => {
          sent.push(body);
          throw failure;
        }
      },
      notifyError: (...popup) => notified.push(popup),
      isUnansweredError: panelUtil('isUnansweredError'),
      t: (key) => key
    });

  await save(false)({ operatingSystems: ['linux'] });
  assert.equal(sent.length, 0);
  // A user-role account passes isAdmin, but the stored defaults are everyone's, so it keeps its choice local.
  await save(true, 'user')({ operatingSystems: ['linux'] });
  assert.equal(sent.length, 0);
  await save(true)({ operatingSystems: ['linux'] });
  assert.deepEqual(notified, [['prefill.errors.saveSettingsFailed', failure]]);
});

test('a failed End Session or Cancel Login reaches an admin as one popup and a guest as one log line', async () => {
  const failure = new Error('Server down');
  for (const isAdmin of [true, false]) {
    const notified = [];
    const logged = [];
    await bindLifted(liftHookCallback(panelPath, 'useCallback', 'ApiService.endPrefillSession'), {
      isAdmin,
      signalR: { session: { id: 'session-a' } },
      endingSessionsRef: { current: new Set() },
      serviceBasePath: 'steam-daemon',
      ApiError,
      ApiService: {
        endPrefillSession: async () => {
          throw failure;
        }
      },
      addLog: (type, message) => logged.push([type, message]),
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message,
      isUnansweredError: () => false,
      notifyError: (...popup) => notified.push(popup),
      t: (text) => text
    })();
    const errorLines = logged.filter(([type]) => type === 'error');
    assert.deepEqual(
      notified,
      isAdmin ? [['prefill.errors.endSessionFailed', failure]] : [],
      `End session admin ${isAdmin}`
    );
    assert.deepEqual(
      errorLines,
      isAdmin ? [] : [['error', 'prefill.errors.endSessionFailed']],
      `End session admin ${isAdmin}`
    );
  }
  for (const isAdmin of [true, false]) {
    const notified = [];
    const logged = [];
    await bindLifted(
      liftHookCallback(panelPath, 'useCallback', "addLog('info', t('prefill.log.loginCanceled'))"),
      {
        isAdmin,
        loginKey: 'Steam:session-a',
        serviceId: 'steam',
        hasActivePersistentLogin: () => true,
        getPersistentLoginState: () => ({
          authenticated: false,
          error: { text: 'prefill.errors.cancelLoginFailed' }
        }),
        steamAuth: { actions: { cancel: async () => false } },
        epicAuth: { cancelLogin: async () => false },
        xboxAuth: { cancelLogin: async () => false },
        addLog: (type, message) => logged.push([type, message]),
        notifyError: (...popup) => notified.push(popup),
        t: (text) => text
      }
    )();
    const errorLines = logged.filter(([type]) => type === 'error');
    assert.deepEqual(
      notified,
      isAdmin ? [['prefill.errors.cancelLoginFailed']] : [],
      `cancelLogin admin ${isAdmin}`
    );
    assert.deepEqual(
      errorLines,
      isAdmin ? [] : [['error', 'prefill.errors.cancelLoginFailed']],
      `cancelLogin admin ${isAdmin}`
    );
  }
  for (const isAdmin of [true, false]) {
    const notified = [];
    const logged = [];
    const timeout = LOST_ANSWERS['the answer took too long']();
    await bindLifted(liftHookCallback(panelPath, 'useCallback', 'ApiService.endPrefillSession'), {
      isAdmin,
      signalR: { session: { id: 'session-a' } },
      endingSessionsRef: { current: new Set() },
      serviceBasePath: 'steam-daemon',
      ApiError,
      ApiService: {
        endPrefillSession: async () => {
          throw timeout;
        }
      },
      addLog: (type, message) => logged.push([type, message]),
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: () => 'common.errors.changeNoAnswer',
      isUnansweredError: () => true,
      notifyError: (...popup) => notified.push(popup),
      t: (text) => text
    })();
    assert.deepEqual(
      notified,
      isAdmin ? [['prefill.endSession', 'common.errors.changeNoAnswer']] : [],
      `unanswered End session admin ${isAdmin}`
    );
    assert.deepEqual(
      logged.filter(([type]) => type === 'error'),
      isAdmin ? [] : [['error', 'common.errors.changeNoAnswer']],
      `unanswered End session admin ${isAdmin}`
    );
  }
  for (const isAdmin of [true, false]) {
    const notified = [];
    const logged = [];
    await bindLifted(
      liftHookCallback(panelPath, 'useCallback', "addLog('info', t('prefill.log.loginCanceled'))"),
      {
        isAdmin,
        loginKey: 'Steam:session-a',
        serviceId: 'steam',
        hasActivePersistentLogin: () => true,
        getPersistentLoginState: () => ({
          authenticated: false,
          error: { text: 'common.errors.changeNoAnswer', unanswered: true }
        }),
        steamAuth: { actions: { cancel: async () => false } },
        epicAuth: { cancelLogin: async () => false },
        xboxAuth: { cancelLogin: async () => false },
        addLog: (type, message) => logged.push([type, message]),
        notifyError: (...popup) => notified.push(popup),
        t: (text) => text
      }
    )();
    assert.deepEqual(
      notified,
      isAdmin ? [['common.notifications.cancelPrefillLogin', 'common.errors.changeNoAnswer']] : [],
      `unanswered cancelLogin admin ${isAdmin}`
    );
    assert.deepEqual(
      logged.filter(([type]) => type === 'error'),
      isAdmin ? [] : [['error', 'common.errors.changeNoAnswer']],
      `unanswered cancelLogin admin ${isAdmin}`
    );
  }
});

test('an End Session the server answers with a failure key reaches an admin as one popup and a guest as one log line', async () => {
  for (const isAdmin of [true, false]) {
    const notified = [];
    const logged = [];
    await bindLifted(liftHookCallback(panelPath, 'useCallback', 'ApiService.endPrefillSession'), {
      isAdmin,
      signalR: { session: { id: 'session-a' } },
      endingSessionsRef: { current: new Set() },
      serviceBasePath: 'steam-daemon',
      ApiError,
      ApiService: {
        endPrefillSession: async () => {
          throw new ApiError(503, {
            error: 'Docker did not remove the container.',
            stageKey: 'errors.prefill.containerRemovalFailed',
            context: { service: 'Steam' }
          });
        }
      },
      addLog: (type, message) => logged.push([type, message]),
      getErrorMessage: ({ body }) => `${body.stageKey}|${body.context.service}`,
      getChangeErrorMessage: ({ body }) => `${body.stageKey}|${body.context.service}`,
      isUnansweredError: () => false,
      notifyError: (...popup) => notified.push(popup),
      t: (key) => key
    })();
    const shown = 'errors.prefill.containerRemovalFailed|Steam';
    assert.deepEqual(notified, isAdmin ? [[shown]] : [], `admin ${isAdmin}`);
    assert.deepEqual(
      logged.filter(([type]) => type === 'error'),
      isAdmin ? [] : [['error', shown]],
      `admin ${isAdmin}`
    );
  }
});

test('a 404 on End Session ends the session only while the page still holds it', async () => {
  for (const [label, heldId, expectedEnds] of [
    ['same session', 'session-a', 1],
    ['other session', 'session-b', 0],
    ['no session', null, 0]
  ]) {
    const notified = [];
    const logged = [];
    let ended = 0;
    await bindLifted(liftHookCallback(panelPath, 'useCallback', 'ApiService.endPrefillSession'), {
      isAdmin: true,
      signalR: { session: { id: 'session-a' } },
      sessionRef: { current: heldId ? { id: heldId } : null },
      endSession: () => {
        ended += 1;
      },
      endingSessionsRef: { current: new Set() },
      serviceBasePath: 'steam-daemon',
      ApiError,
      ApiService: {
        endPrefillSession: async () => {
          throw new ApiError(404, { error: 'Session not found' });
        }
      },
      addLog: (type, message) => logged.push([type, message]),
      getErrorMessage: (error) => error.message,
      getChangeErrorMessage: (error) => error.message,
      isUnansweredError: () => false,
      notifyError: (...popup) => notified.push(popup),
      t: (key) => key
    })();
    assert.equal(ended, expectedEnds, label);
    assert.deepEqual(notified, [], label);
    assert.deepEqual(
      logged.filter(([type]) => type === 'error'),
      [],
      label
    );
  }
});

test('Cancel Login logs a cancel only when the sign-in was canceled', async () => {
  for (const [answer, expected] of [
    [false, []],
    [true, [['info', 'prefill.log.loginCanceled']]]
  ]) {
    const logged = [];
    await bindLifted(
      liftHookCallback(panelPath, 'useCallback', "addLog('info', t('prefill.log.loginCanceled'))"),
      {
        isAdmin: true,
        loginKey: 'Steam:session-a',
        serviceId: 'steam',
        hasActivePersistentLogin: () => true,
        getPersistentLoginState: () => ({
          authenticated: false,
          error: { text: 'prefill.errors.cancelLoginFailed' }
        }),
        steamAuth: { actions: { cancel: async () => answer } },
        epicAuth: { cancelLogin: async () => answer },
        xboxAuth: { cancelLogin: async () => answer },
        addLog: (type, message) => logged.push([type, message]),
        notifyError: () => undefined,
        t: (text) => text
      }
    )();
    assert.deepEqual(logged, expected, `cancel answered ${answer}`);
  }
});

test('Cancel Login with no sign-in running sends nothing and logs nothing', async () => {
  let called = 0;
  const logged = [];
  const notified = [];
  await bindLifted(
    liftHookCallback(panelPath, 'useCallback', "addLog('info', t('prefill.log.loginCanceled'))"),
    {
      isAdmin: true,
      loginKey: 'Steam:session-a',
      serviceId: 'steam',
      hasActivePersistentLogin: () => false,
      steamAuth: {
        actions: {
          cancel: async () => {
            called += 1;
            return true;
          }
        }
      },
      epicAuth: { cancelLogin: async () => true },
      xboxAuth: { cancelLogin: async () => true },
      addLog: (type, message) => logged.push([type, message]),
      notifyError: (...popup) => notified.push(popup),
      t: (text) => text
    }
  )();
  assert.equal(called, 0);
  assert.deepEqual(logged, []);
  assert.deepEqual(notified, []);
});

test('an expiring session writes no second error beside the expired panel', () => {
  const written = [];
  const countdown = bindLifted(
    liftHookCallback(panelPath, 'useEffect', 'hasExpiredRef.current = true'),
    {
      signalR: {
        session: { status: 'Active', expiresAt: '2000-01-01T00:00:00Z' },
        setTimeRemaining: () => undefined,
        setIsLoggedIn: () => undefined,
        setError: (value) => written.push(value)
      },
      hasExpiredRef: { current: false },
      parseUtcDate: (value) => new Date(value),
      setInterval: (tick) => {
        tick();
        return 0;
      },
      clearInterval: () => undefined,
      t: (key) => key
    }
  );
  countdown();
  assert.deepEqual(written, []);
});

test('a session with no time left logs no "expires in" line, and one with time left still does', async () => {
  const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
  const noop = () => undefined;
  const session = (secondsLeft) => ({
    id: 'session-a',
    status: 'Active',
    authState: 'Authenticated',
    containerName: 'prefill-a',
    activeRunCount: 0,
    expiresAt: new Date(Date.now() + secondsLeft * 1000).toISOString()
  });
  const connection = (current) => ({
    state: 'Connected',
    invoke: async (name) =>
      name === 'GetMySessions'
        ? [current]
        : name === 'OpenSessionAsync'
          ? { session: current, stageKey: null, context: null }
          : null
  });
  const shared = (logged) => ({
    addLog: (_type, message) => logged.push(message),
    t: (key) => key,
    ApiService: { mockMode: false },
    setHubConnectFailed: noop,
    setSession: noop,
    setTimeRemaining: noop,
    setIsLoggedIn: noop,
    formatTimeRemaining: (seconds) => `${seconds}s`,
    requiresLogin: true,
    serviceNameKey: 'steam',
    getErrorMessage: (error) => error.message
  });
  const adopt = (current, logged) =>
    bindLifted(liftHookCallback(hookPath, 'useCallback', "'GetMySessions'"), {
      ...shared(logged),
      initializationAttempted: { current: false },
      initGenerationRef: { current: 0 },
      setIsInitializing: noop,
      setIsConnected: noop,
      connectToHub: async () => connection(current),
      sessionRef: { current: null },
      acceptedConnectionRef: { current: null },
      startStopPollingRef: { current: false },
      startFollowingRef: { current: false },
      startGenerationRef: { current: 0 },
      startEmptyCountRef: { current: 0 },
      START_CALL_TIMEOUT_MS: 10000,
      invokeWithin: (conn, method, args) => conn.invoke(method, ...args),
      stopStartTracking: noop,
      takeCreatedSession: noop,
      followStart: noop,
      setStart: noop,
      setIsCreating: noop,
      supportsConcurrentPrefill: () => false,
      updateRuns: noop,
      rehydratePrefillProgress: async () => undefined,
      sessionStore: { getItem: () => null, removeItem: noop },
      STORAGE_KEYS: {},
      clearAllPrefillStorage: noop
    })();
  const create = (current, logged) => {
    const startGenerationRef = { current: 0 };
    const takeCreatedSession = bindLifted(
      liftHookCallback(hookPath, 'useCallback', 'createdSession.expiresAt'),
      {
        ...shared(logged),
        startGenerationRef,
        stopStartTracking: noop,
        setStartResultLost: noop,
        setIsConnected: noop,
        acceptedConnectionRef: { current: null },
        sessionRef: { current: null },
        setIsCreating: noop,
        START_CALL_TIMEOUT_MS: 10000,
        invokeWithin: (conn, method, args) => conn.invoke(method, ...args)
      }
    );
    return bindLifted(liftHookCallback(hookPath, 'useCallback', "'OpenSessionAsync'"), {
      ...shared(logged),
      setIsCreating: noop,
      setCreateSessionError: noop,
      setCreateSessionErrorRetryable: noop,
      setStart: noop,
      setStartResultLost: noop,
      startGenerationRef,
      startFollowingRef: { current: false },
      startStopPollingRef: { current: false },
      startEmptyCountRef: { current: 0 },
      followStart: noop,
      stopStartTracking: noop,
      takeCreatedSession,
      sessionRef: { current: null },
      acceptedConnectionRef: { current: null },
      hubConnection: { current: connection(current) },
      connectToHub: async () => null,
      notifyError: noop,
      HubConnectionState: { Connected: 'Connected' }
    })(noop);
  };

  for (const start of [adopt, create]) {
    for (const [secondsLeft, lines] of [
      [-60, 0],
      [0, 0],
      [3600, 1]
    ]) {
      const logged = [];
      await start(session(secondsLeft), logged);
      assert.equal(
        logged.filter((message) => message === 'prefill.log.sessionExpiresIn').length,
        lines,
        `${start.name} with ${secondsLeft}s left`
      );
    }
  }
});

test('a create the server refuses with a key shows that key translated with its values', async () => {
  const hookPath = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
  const noop = () => undefined;
  const shown = [];
  const logged = [];
  const sessions = [];
  const create = bindLifted(liftHookCallback(hookPath, 'useCallback', "'OpenSessionAsync'"), {
    addLog: (_type, message) => logged.push(message),
    t: (key, values) => `${key}|${values?.service ?? ''}`,
    ApiService: { mockMode: false },
    setHubConnectFailed: noop,
    setSession: (session) => sessions.push(session),
    setTimeRemaining: noop,
    setIsLoggedIn: noop,
    formatTimeRemaining: (seconds) => `${seconds}s`,
    serviceId: 'steam',
    serviceNameKey: 'steam',
    getErrorMessage: (error) => error.message,
    setIsCreating: noop,
    setCreateSessionError: (message) => shown.push(message),
    setCreateSessionErrorRetryable: noop,
    NON_RETRYABLE_CREATE_STAGE_KEYS: declaredValue(
      'src/components/features/prefill/hooks/usePrefillSignalR.ts',
      'NON_RETRYABLE_CREATE_STAGE_KEYS'
    ),
    setStart: noop,
    setStartResultLost: noop,
    startGenerationRef: { current: 0 },
    startFollowingRef: { current: false },
    startStopPollingRef: { current: false },
    startEmptyCountRef: { current: 0 },
    followStart: noop,
    stopStartTracking: noop,
    takeCreatedSession: noop,
    acceptedConnectionRef: { current: null },
    hubConnection: {
      current: {
        state: 'Connected',
        invoke: async () => ({
          session: null,
          stageKey: 'errors.prefill.containerRemovalFailed',
          context: { service: 'Steam' }
        })
      }
    },
    connectToHub: async () => null,
    notifyError: noop
  });

  await create(noop);

  assert.deepEqual(sessions, []);
  assert.deepEqual(shown, [null, 'errors.prefill.containerRemovalFailed|Steam']);
  assert.ok(logged.includes('errors.prefill.containerRemovalFailed|Steam'));
});

test('a Prefill wrapper whose content can be empty renders only with that content', () => {
  // An empty wrapper still takes its container's 1rem gap, which pushed the controls column
  // below the Activity Log and left a gap under the header title on phones.
  const panel = parseSource(panelPath, typescript.ScriptKind.TSX);
  const withClass = (className) => (node) =>
    typescript.isJsxOpeningElement(node) &&
    node.attributes.properties.some(
      (attribute) => attribute.getText(panel) === `className="${className}"`
    );
  const conditionOf = (label, matches) => {
    const found = findSoleNode(panel, label, matches);
    let node = typescript.isJsxOpeningElement(found) ? found.parent.parent : found.parent;
    while (typescript.isParenthesizedExpression(node)) node = node.parent;
    assert.ok(typescript.isBinaryExpression(node), `${label} is rendered unconditionally`);
    return node.left.getText(panel);
  };
  // The network status sits in the header line with no wrapper of its own.
  assert.match(
    conditionOf(
      'header network status',
      (node) =>
        typescript.isJsxSelfClosingElement(node) &&
        node.tagName.getText(panel) === 'NetworkStatusSection'
    ),
    /networkDiagnostics/
  );
  assert.match(
    conditionOf(
      'timer and End wrapper',
      withClass('flex flex-wrap items-center gap-3 w-full sm:w-auto')
    ),
    /!isSessionExpired/
  );
  assert.match(conditionOf('run list wrapper', withClass('space-y-3')), /shownRuns\.length/);
});

test('dismissed finished runs keep no run list, and the settings box carries its own spacing', () => {
  const panel = parseSource(panelPath, typescript.ScriptKind.TSX);
  const declaration = findSoleNode(
    panel,
    'shown run list',
    (node) => typescript.isVariableDeclaration(node) && node.name.getText(panel) === 'shownRuns'
  );
  const run = (runId, state) => ({
    runId,
    sessionId: 'session-a',
    snapshot: { startedAt: '', state }
  });
  const shownRuns = (runs, dismissed) =>
    bindLifted(`() => ${declaration.initializer.getText(panel)}`, {
      signalR: { runs, session: { id: 'session-a' } },
      runCompletions: [],
      isPrefillRunActive: (item) => item.snapshot.state === 'running',
      isRunCompletionDismissed: (item) => dismissed.includes(item.runId)
    })();
  assert.equal(shownRuns([run('done', 'completed')], ['done']).length, 0);
  assert.equal(shownRuns([run('done', 'completed')], []).length, 1);
  assert.equal(shownRuns([run('live', 'running')], ['live']).length, 1);

  const settingsBox = findSoleNode(
    panel,
    'settings load box',
    (node) =>
      typescript.isJsxSelfClosingElement(node) &&
      node.tagName.getText(panel) === 'ErrorBlock' &&
      node.getText(panel).includes('failedLoadSettings')
  );
  const holderOf = (node) => {
    let holder = node.parent;
    while (!typescript.isJsxElement(holder)) holder = holder.parent;
    return holder;
  };
  // It keeps the room of the settings it replaces, straight in the Prefill card's column, whose
  // gap spaces it.
  const room = holderOf(settingsBox);
  assert.equal(room.openingElement.getText(panel), '<HeldHeight loading={runSettings}>');
  assert.equal(
    holderOf(room).openingElement.attributes.getText(panel),
    'className="flex flex-col gap-6"',
    'the settings box sits in a wrapper of its own instead of the Prefill card column'
  );
});

test('Start new session sits in the expired panel action slot, right and centered like Retry', () => {
  const panel = parseSource(panelPath, typescript.ScriptKind.TSX);
  const startNew = findSoleNode(
    panel,
    'Start new session button',
    (node) =>
      (typescript.isJsxOpeningElement(node) || typescript.isJsxSelfClosingElement(node)) &&
      node.tagName.getText(panel) === 'Button' &&
      node.getText(panel).includes('onClick={handleStartNewSession}')
  );
  let node = startNew.parent;
  while (node && !typescript.isJsxAttribute(node)) node = node.parent;
  assert.ok(node, 'the button is not passed as an attribute');
  assert.equal(node.name.getText(panel), 'action');
  assert.equal(node.parent.parent.tagName.getText(panel), 'Alert');
});

const localeFile = (name) =>
  JSON.parse(readFileSync(new URL(`../src/i18n/locales/${name}.json`, import.meta.url), 'utf8'));
const keyText = (locale, key) => key.split('.').reduce((value, part) => value?.[part], locale);

test('an errored session is never described as expired, in the notice or in the refused command', () => {
  const panel = parseSource(panelPath, typescript.ScriptKind.TSX);
  const errored = findSoleNode(
    panel,
    'isSessionErrored declaration',
    (node) =>
      typescript.isVariableDeclaration(node) && node.name.getText(panel) === 'isSessionErrored'
  );
  const isErrored = (status) =>
    bindLifted(`() => ${errored.initializer.getText(panel)}`, {
      signalR: { session: { status } }
    })();
  assert.equal(isErrored('Failed'), true);
  assert.equal(isErrored('Active'), false);
  assert.equal(isErrored('Canceled'), false);

  const keysIn = (node) =>
    collectNodes(node, typescript.isStringLiteralLike).map((literal) => literal.text);
  const choices = collectNodes(
    panel,
    (node) =>
      typescript.isConditionalExpression(node) &&
      node.condition.getText(panel) === 'isSessionErrored'
  ).map((node) => [node.whenTrue.getText(panel), keysIn(node.whenFalse)]);
  // A session an admin ended reads as canceled; only one that ran out of time reads as expired.
  assert.deepEqual(choices, [
    [
      "'prefill.sessionErrored.title'",
      ['prefill.sessionCanceled.title', 'prefill.sessionExpired.title']
    ],
    [
      "'prefill.sessionErrored.message'",
      ['prefill.sessionCanceled.message', 'prefill.sessionExpired.message']
    ]
  ]);
  assert.ok(keysIn(panel).includes('prefill.errors.sessionErrored'));

  const refusal = async (session, timeRemaining) => {
    const logged = [];
    await bindLifted(
      liftHookCallback(panelPath, 'useCallback', "'prefill.errors.sessionExpired'"),
      {
        signalR: {
          session,
          timeRemaining,
          hubConnection: { current: {} },
          isPrefillActive: false,
          runs: []
        },
        addLog: (type, message) => logged.push([type, message]),
        t: (key) => key
      }
    )('prefill');
    return logged;
  };
  return Promise.all([
    refusal({ status: 'Failed' }, 600),
    refusal({ status: 'Active' }, 0),
    refusal({ status: 'Canceled' }, 600)
  ]).then(([whenErrored, whenOutOfTime, whenTerminated]) => {
    assert.deepEqual(whenErrored, [['warning', 'prefill.errors.sessionErrored']]);
    assert.deepEqual(whenOutOfTime, [['warning', 'prefill.errors.sessionExpired']]);
    assert.deepEqual(whenTerminated, [['warning', 'prefill.log.sessionEndedOnServer']]);
  });
});

test('a failed run logs its own reason key, and the new keys read in both languages', () => {
  const events = parseSource(eventPath);
  const call = findSoleNode(
    events,
    'PrefillStateChanged handler',
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(events) === 'connection.on' &&
      node.arguments[0]?.getText(events).includes("'PrefillStateChanged'")
  );
  // A run ends with the per-run event, whose run carries the reason the run card draws.
  const runLogged = [];
  const runHandler = bindLifted(call.arguments[1].getText(events), {
    rehydratePrefillProgress: () => undefined,
    connection: undefined,
    sessionRef: { current: { id: 's' } },
    getPrefillRunReasonKey: prefillTypes.getPrefillRunReasonKey,
    serviceId: 'steam',
    addLog: (type, message) => runLogged.push([type, message]),
    t: (key) => key
  });
  const runEvent = (state, reason) => ({
    sessionId: 's',
    state,
    operationId: 'run-1',
    daemonInstanceId: 'daemon-1',
    run: { snapshot: { state, reason } }
  });
  runHandler(runEvent('failed', 'stalled'));
  runHandler(runEvent('failed', 'no-such-reason'));
  runHandler(runEvent('completed', null));
  assert.deepEqual(runLogged, [['error', 'signalr.scheduledPrefill.failedStalled']]);

  const en = localeFile('en');
  const zh = localeFile('zh');
  for (const key of [
    'prefill.sessionErrored.title',
    'prefill.sessionErrored.message',
    'prefill.errors.sessionErrored',
    'signalr.prefillSession.stopped',
    'signalr.prefillSession.expired',
    'signalr.prefillSession.serviceShutdown',
    'prefill.log.sessionEndedOnServer'
  ]) {
    assert.equal(typeof keyText(en, key), 'string', `${key} in en`);
    assert.equal(typeof keyText(zh, key), 'string', `${key} in zh`);
    assert.notEqual(keyText(zh, key), keyText(en, key), `${key} is translated`);
  }
});

test('every reason a daemon or the manager stores on a failed run names a key for the run card and the log', () => {
  const events = parseSource(eventPath);
  const call = findSoleNode(
    events,
    'PrefillStateChanged handler',
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(events) === 'connection.on' &&
      node.arguments[0]?.getText(events).includes("'PrefillStateChanged'")
  );
  const en = localeFile('en');
  const zh = localeFile('zh');
  for (const [service, reason, key] of [
    // A run in which a game failed: Battle.net and Xbox send download-failed, Epic and Riot prefill-failed.
    ['battlenet', 'download-failed', 'errors.prefill.requestFailed'],
    ['xbox', 'download-failed', 'errors.prefill.requestFailed'],
    ['epic', 'prefill-failed', 'errors.prefill.requestFailed'],
    ['riot', 'prefill-failed', 'errors.prefill.requestFailed'],
    // A Start the daemon refused, stored with the refusal's code.
    ['steam', 'run-limit', 'errors.prefill.runLimit'],
    ['epic', 'operation-conflict', 'errors.prefill.operationConflict'],
    ['xbox', 'daemon-outdated', 'errors.prefill.daemonOutdated'],
    ['steam', 'game-details-unavailable', 'errors.steam.gameDetailsUnavailable']
  ]) {
    // The run card and the activity dialog read the same function.
    assert.equal(prefillTypes.getPrefillRunReasonKey(reason, service), key, `${service} ${reason}`);
    const logged = [];
    bindLifted(call.arguments[1].getText(events), {
      rehydratePrefillProgress: () => undefined,
      connection: undefined,
      sessionRef: { current: { id: 's' } },
      getPrefillRunReasonKey: prefillTypes.getPrefillRunReasonKey,
      serviceId: service,
      addLog: (type, message) => logged.push([type, message]),
      t: (text) => text
    })({
      sessionId: 's',
      state: 'failed',
      operationId: 'run-1',
      daemonInstanceId: 'daemon-1',
      run: { snapshot: { state: 'failed', reason } }
    });
    assert.deepEqual(logged, [['error', key]], `${service} ${reason} log`);
    assert.equal(typeof keyText(en, key), 'string', `${key} in en`);
    assert.equal(typeof keyText(zh, key), 'string', `${key} in zh`);
  }
});

test("the owner's log shows the stop reason through its key", () => {
  const logged = [];
  const ended = bindLifted(eventCallback('SessionEnded'), {
    sessionRef: { current: { id: 's' } },
    addLog: (type, message) => logged.push([type, message]),
    t: (key, values) => (values ? `${key}(${values.reason})` : `${key}!`),
    setSession: () => undefined,
    setIsLoggedIn: () => undefined,
    clearAllPrefillStorage: () => undefined,
    onSessionEnd: () => undefined,
    endSession: () => undefined
  });
  ended({ sessionId: 's', reason: 'Session expired', reasonKey: 'signalr.prefillSession.expired' });
  assert.deepEqual(logged, [
    ['warning', 'prefill.log.sessionEnded(signalr.prefillSession.expired!)']
  ]);
});

test('an end notice for another session keeps the session this page holds', () => {
  const logged = [];
  const ended = [];
  const onEnded = bindLifted(eventCallback('SessionEnded'), {
    sessionRef: { current: { id: 'A' } },
    addLog: (type, message) => logged.push([type, message]),
    t: (key) => key,
    endSession: () => ended.push('ended')
  });
  const notice = (sessionId) => ({
    sessionId,
    reason: 'User requested',
    reasonKey: 'signalr.prefillSession.stopped'
  });
  onEnded(notice('B'));
  assert.deepEqual(ended, []);
  assert.deepEqual(logged, []);

  onEnded(notice('A'));
  assert.deepEqual(ended, ['ended']);
});

const olderSession = (overrides = {}) => ({
  id: 's',
  status: 'Active',
  authState: 'Authenticated',
  expiresAt: new Date(Date.now() + 3600 * 1000).toISOString(),
  features: [],
  ...overrides
});

// The resubscribe outcomes both resubscribe paths must handle. `subscribes` lists each SubscribeToSessionAsync
// answer in order; `listed` is what GetMySessions answers (null: the read fails); `stateAfter` is the socket
// state once the first subscribe fails.
const resubscribeCases = [
  // The server no longer has the session: the page drops it.
  {
    name: 'unlisted',
    subscribes: [false],
    listed: [],
    stateAfter: 'Connected',
    ended: 1,
    subscribed: 1,
    reads: 0
  },
  // A slow or timed-out reply for a session the server still has: subscribe again, then read the runs.
  {
    name: 'listed',
    subscribes: [false, true],
    listed: ['s'],
    stateAfter: 'Connected',
    ended: 0,
    subscribed: 2,
    reads: 1
  },
  {
    name: 'listed, second subscribe fails',
    subscribes: [false, false],
    listed: ['s'],
    stateAfter: 'Connected',
    ended: 0,
    subscribed: 2,
    reads: 0
  },
  {
    name: 'list read fails',
    subscribes: [false],
    listed: null,
    stateAfter: 'Connected',
    ended: 0,
    subscribed: 1,
    reads: 0
  },
  {
    name: 'socket dropped',
    subscribes: [false],
    listed: [],
    stateAfter: 'Reconnecting',
    ended: 0,
    subscribed: 1,
    reads: 0
  }
];

const resubscribeConnection = (outcome) => {
  const calls = [];
  const answers = [...outcome.subscribes];
  const connection = {
    state: 'Connected',
    calls,
    invoke: async (name) => {
      calls.push(name);
      if (name === 'SubscribeToSessionAsync') {
        if (answers.shift()) return null;
        if (calls.length === 1) connection.state = outcome.stateAfter;
        throw new Error('Invocation timed out');
      }
      if (name === 'GetMySessions') {
        if (connection.state !== 'Connected' || outcome.listed === null)
          throw new Error('read failed');
        return outcome.listed.map((id) => olderSession({ id }));
      }
      return null;
    }
  };
  return connection;
};

const settle = async () => {
  for (let turn = 0; turn < 20; turn++) await new Promise((resolve) => setImmediate(resolve));
};

test('a reconnect drops the session only when the server no longer lists it, and resubscribes one it still has', async () => {
  const events = parseSource(eventPath);
  const call = findSoleNode(
    events,
    'onreconnected registration',
    (node) =>
      typescript.isCallExpression(node) &&
      node.expression.getText(events) === 'connection.onreconnected'
  );
  for (const outcome of resubscribeCases) {
    const logged = [];
    let ended = 0;
    let reads = 0;
    const connection = resubscribeConnection(outcome);
    const reconnected = bindLifted(call.arguments[0].getText(events), {
      addLog: (_type, message) => logged.push(message),
      t: (key) => key,
      sessionRef: { current: olderSession() },
      connection,
      rehydratePrefillProgress: async () => {
        reads++;
      },
      endSession: () => ended++
    });
    await reconnected();
    assert.equal(ended, outcome.ended, outcome.name);
    assert.equal(
      logged.filter((message) => message === 'prefill.log.sessionEndedOnServer').length,
      outcome.ended,
      outcome.name
    );
    assert.equal(
      connection.calls.filter((name) => name === 'SubscribeToSessionAsync').length,
      outcome.subscribed,
      outcome.name
    );
    assert.equal(reads, outcome.reads, outcome.name);
  }
});

test('a tab coming back into view drops the session only when the server no longer lists it, and resubscribes one it still has', async () => {
  for (const outcome of resubscribeCases) {
    const logged = [];
    let ended = 0;
    let reads = 0;
    let onVisible = null;
    const connection = resubscribeConnection(outcome);
    const effect = bindLifted(liftHookCallback(signalRPath, 'useEffect', "'visibilitychange'"), {
      document: {
        hidden: false,
        addEventListener: (_name, handler) => {
          onVisible = handler;
        },
        removeEventListener: () => undefined
      },
      setTimeout: (callback) => {
        callback();
        return 1;
      },
      clearTimeout: () => undefined,
      hubConnection: { current: connection },
      sessionRef: { current: olderSession() },
      rehydratePrefillProgress: async () => {
        reads++;
      },
      addLog: (_type, message) => logged.push(message),
      t: (key) => key,
      endSession: () => ended++
    });
    effect();
    onVisible();
    await settle();
    assert.equal(ended, outcome.ended, outcome.name);
    assert.equal(
      logged.filter((message) => message === 'prefill.log.sessionEndedOnServer').length,
      outcome.ended,
      outcome.name
    );
    assert.equal(
      connection.calls.filter((name) => name === 'SubscribeToSessionAsync').length,
      outcome.subscribed,
      outcome.name
    );
    assert.equal(reads, outcome.reads, outcome.name);
  }
});

test('a hub connect that finishes after the page left stops its socket and is never kept', async () => {
  let finishStart = null;
  const built = [];
  // Stands in for the SignalR class the hook constructs by that name.
  const hubConnectionClass = class {
    withUrl() {
      return this;
    }
    withAutomaticReconnect() {
      return this;
    }
    configureLogging() {
      return this;
    }
    build() {
      const connection = {
        state: 'Connecting',
        stopped: 0,
        on: () => undefined,
        onreconnecting: () => undefined,
        onreconnected: () => undefined,
        onclose: () => undefined,
        start: () =>
          new Promise((resolve) => {
            finishStart = () => {
              connection.state = 'Connected';
              resolve();
            };
          }),
        stop: async () => {
          connection.stopped++;
          connection.state = 'Disconnected';
        }
      };
      built.push(connection);
      return connection;
    }
  };
  const hubConnection = { current: null };
  const bindings = {
    hubConnection,
    connectInFlightRef: { current: null },
    connectGenerationRef: { current: 0 },
    cancelConnectRef: { current: null },
    initGenerationRef: { current: 0 },
    mountedRef: { current: true },
    rebuildTimerRef: { current: null },
    initializeSession: () => undefined,
    HubConnectionBuilder: hubConnectionClass,
    InfiniteBackoffRetryPolicy: class {},
    LogLevel: { Information: 1 },
    SIGNALR_BASE: '/hubs',
    hubConnectionOptions: {},
    hubPath: '/steam-daemon',
    registerPrefillEventHandlers: () => undefined,
    applyRunProgress: () => undefined,
    addLog: () => undefined,
    onAuthStateChanged: () => undefined,
    setSession: () => undefined,
    setTimeRemaining: () => undefined,
    setIsLoggedIn: () => undefined,
    setCreateSessionError: () => undefined,
    endSession: () => undefined,
    sessionRef: { current: null },
    isCanceling: { current: false },
    serviceId: 'steam',
    rehydratePrefillProgress: async () => undefined,
    setIsConnecting: () => undefined,
    setIsConnected: () => undefined,
    setHubConnectFailed: () => undefined,
    startGenerationRef: { current: 0 },
    startFollowingRef: { current: false },
    startTimerRef: { current: null },
    updateRuns: () => undefined,
    runsRef: { current: [] },
    isPrefillRunActive: () => false,
    console: { warn: () => undefined }
  };
  const connect = bindLifted(
    liftHookCallback(signalRPath, 'useCallback', 'new HubConnectionBuilder()'),
    bindings
  );
  const mount = bindLifted(
    liftHookCallback(signalRPath, 'useEffect', 'initializeSession();'),
    bindings
  );
  const unmount = mount();
  const connecting = connect();
  await settle();
  // The page leaves while the socket is still connecting.
  unmount();
  finishStart();
  const result = await connecting;
  await settle();
  assert.equal(built.length, 1);
  assert.equal(built[0].stopped, 1, 'the socket opened after the page left is stopped');
  assert.equal(hubConnection.current, null, 'no hub connection is kept for a page that left');
  assert.equal(result, null);
});

test('a session whose features are not known yet offers Start when it has no active run', () => {
  const activeRun = { runId: 'a', snapshot: { state: 'downloading' } };
  const endedRun = { runId: 'b', snapshot: { state: 'completed' } };
  assert.equal(prefillTypes.canStartPrefill({ features: [], runs: [] }), true);
  assert.equal(prefillTypes.canStartPrefill({ features: [] }), true);
  assert.equal(prefillTypes.canStartPrefill({ features: [], runs: [endedRun] }), true);
  assert.equal(prefillTypes.canStartPrefill({ features: [], runs: [activeRun] }), false);
});

test('a session with known features compares its active runs with the run limit', () => {
  const features = [
    'concurrentPrefill',
    'operationProgress',
    'targetedCancel',
    'inlineSelection',
    'activeOperations'
  ];
  const activeRun = { runId: 'a', snapshot: { state: 'downloading' } };
  const canStart = (session) => prefillTypes.canStartPrefill({ features, ...session });
  assert.equal(canStart({ maxConcurrentRuns: 2, runs: [activeRun] }), true);
  assert.equal(canStart({ maxConcurrentRuns: 1, runs: [activeRun] }), false);
  assert.equal(canStart({ maxConcurrentRuns: 2, activeRunCount: 2 }), false);
});

test('the panel reads whether a prefill is active from the run list alone', () => {
  const signalR = parseSource(signalRPath);
  const property = (name) =>
    findSoleNode(
      signalR,
      `${name} return property`,
      (node) =>
        typescript.isPropertyAssignment(node) &&
        node.name.getText(signalR) === name &&
        typescript.isReturnStatement(node.parent.parent)
    ).initializer.getText(signalR);
  const read = (name, runs) =>
    bindLifted(`() => (${property(name)})`, {
      session: olderSession(),
      isConnected: true,
      canStartPrefill: prefillTypes.canStartPrefill,
      isPrefillRunActive: prefillTypes.isPrefillRunActive,
      runs
    })();
  const activeRun = { runId: 'a', snapshot: { state: 'downloading' } };
  assert.equal(read('canStart', []), true);
  assert.equal(read('isPrefillActive', []), false);
  assert.equal(read('canStart', [activeRun]), false);
  assert.equal(read('isPrefillActive', [activeRun]), true);
});

test('the run a session row describes is the first active run, else the one that ended last', () => {
  const run = (runId, state, completedAtUtc) => ({ runId, snapshot: { state }, completedAtUtc });
  const { currentPrefillRun } = prefillTypes;
  assert.equal(
    currentPrefillRun([run('first', 'downloading'), run('second', 'downloading')]).runId,
    'first'
  );
  assert.equal(
    currentPrefillRun([
      run('ended', 'completed', '2026-10-28T16:00:00Z'),
      run('active', 'downloading')
    ]).runId,
    'active'
  );
  assert.equal(
    currentPrefillRun([
      run('old', 'completed', '2026-10-28T15:00:00Z'),
      run('new', 'failed', '2026-10-28T16:00:00Z')
    ]).runId,
    'new'
  );
  assert.equal(currentPrefillRun(undefined), undefined);
  assert.equal(currentPrefillRun([]), undefined);
});

test('two runs that end within the same second are told apart by their fractions', () => {
  const ended = (runId, completedAtUtc) => ({
    runId,
    snapshot: { state: 'completed' },
    completedAtUtc
  });
  const earlier = ended('earlier', '2026-10-28T16:00:00.5Z');
  const later = ended('later', '2026-10-28T16:00:00.51Z');
  assert.equal(prefillTypes.currentPrefillRun([earlier, later]).runId, 'later');
  assert.equal(prefillTypes.currentPrefillRun([later, earlier]).runId, 'later');
});

test("a refusal that names its key shows that key in the reader's language, never the English sentence", async () => {
  const en = localeFile('en');
  const zh = localeFile('zh');
  globalThis.testTranslator = translator;
  const i18nStub = moduleUrl('export default globalThis.testTranslator;');
  const apiErrorUrl = await compileToUrl('../src/services/apiError.ts', {
    '@/i18n': i18nStub,
    '@utils/constants': moduleUrl('export const APP_EVENTS = {};')
  });
  const { ApiError } = await import(apiErrorUrl);
  const { getErrorMessage } = await import(
    await compileToUrl('../src/utils/error.ts', {
      '@/i18n': i18nStub,
      '../services/apiError': apiErrorUrl
    })
  );
  const key = 'errors.prefill.daemonOutdated';
  const sentence = 'The English log sentence';
  const refusal = new ApiError({
    message: sentence,
    status: 409,
    kind: 'http',
    body: { stageKey: key }
  });
  for (const language of ['en', 'zh']) {
    await translator.changeLanguage(language);
    const shown = getErrorMessage(refusal);
    assert.equal(shown, translator.t(key), language);
    assert.notEqual(shown, sentence, language);
    assert.notEqual(shown, key, language);
  }
  assert.notEqual(zh.errors.prefill.daemonOutdated, en.errors.prefill.daemonOutdated);
  // A key the locale has no words for shows as its path, not as the server's sentence.
  const unknown = new ApiError({
    message: sentence,
    status: 409,
    kind: 'http',
    body: { stageKey: 'errors.prefill.noSuchKey' }
  });
  assert.equal(getErrorMessage(unknown), 'errors.prefill.noSuchKey');
});
