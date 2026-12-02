import assert from 'node:assert/strict';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, featureTree, inert, withStubs } from './component-tree.mjs';
import { compileTree, make } from './transpile-module.mjs';

/**
 * The shipped Prefill page (`ServicePrefillPanel`) drawn on a hook store, with its child components
 * standing in, so a test reads the props the page hands them and acts through their own props. The
 * defaults endpoint is a stand-in server: every read answers at once with what it stores, every
 * save is held until the test answers or fails it, and an answered save broadcasts
 * PrefillDefaultsChanged, as the server does after a stored save.
 */

const PANEL = 'src/components/features/prefill/PrefillPanel.tsx';

/** A server call that never answers: the page's other reads stay pending and change nothing. */
const never = () => new Promise(() => undefined);

const typeName = (element) =>
  typeof element.type === 'string' ? element.type : (element.type?.name ?? '');

/** The page's translator: the key, then the values it was given. */
export const t = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);

/** The byte formatter, without the app's translations module the harness does not load. */
export const formatBytes = (bytes) => `${bytes} B`;

const ESTIMATE_TEXT = 'src/components/features/prefill/estimateText.ts';

/** The shipped estimate helpers, on the harness byte formatter. */
export const estimateText = {
  cachedEstimateText: make(ESTIMATE_TEXT, 'cachedEstimateText', { formatBytes }),
  ESTIMATE_REASON_KEYS: make(ESTIMATE_TEXT, 'ESTIMATE_REASON_KEYS', { formatBytes })
};

const REACT_HOOKS = [
  'useCallback',
  'useContext',
  'useEffect',
  'useId',
  'useMemo',
  'useRef',
  'useState'
];

/**
 * Stands in for an import: draws an `x-<name>` element with the plain props it was handed as
 * attributes and its children inside, so the markup shows which control a part drew and how.
 */
const tagged = (importName) => {
  const component = ({ children, ...props }) =>
    React.createElement(
      `x-${importName.toLowerCase()}`,
      Object.fromEntries(
        Object.entries(props).filter(([, value]) =>
          ['string', 'number', 'boolean'].includes(typeof value)
        )
      ),
      children
    );
  Object.defineProperty(component, 'name', { value: importName });
  return component;
};

/**
 * The static markup of one shipped component. Every import is a tagged stand-in unless `bindings`
 * gives it; React's hooks and the page translator are bound.
 */
export const markupOf = (file, name, bindings, props) => {
  const component = make(
    file,
    name,
    withStubs(
      file,
      {
        React,
        ...Object.fromEntries(REACT_HOOKS.map((hook) => [hook, React[hook]])),
        useTranslation: () => ({ t }),
        formatBytes,
        ...estimateText,
        ...bindings
      },
      tagged
    )
  );
  return renderToStaticMarkup(React.createElement(component, props));
};

const COMMANDS = 'src/components/features/prefill/PrefillCommandButtons.tsx';
const RUN_CARD = 'src/components/features/prefill/PrefillProgressCard.tsx';

const {
  getPrefillProgressStateKey,
  getPrefillRunProgress,
  getPrefillRunReasonKey,
  isPrefillRunActive
} = await import(await compileTree('../src/components/features/prefill/hooks/prefillTypes.ts'));

const icon = () => null;

/**
 * The command card's markup for a signed-in Steam session with two games picked; `fields` override
 * its props.
 */
export const commandCard = (fields) =>
  markupOf(
    COMMANDS,
    'PrefillCommandButtons',
    {
      PREFILL_COMMANDS: [{ id: 'prefill', icon, variant: 'filled' }],
      UTILITY_COMMANDS: [],
      OS_OPTIONS: [],
      getThreadOptions: () => []
    },
    {
      isLoggedIn: true,
      isExecuting: false,
      isPrefillActive: false,
      isSessionActive: true,
      isUserAuthenticated: true,
      selectedAppIds: ['10', '20'],
      selectedOS: ['windows'],
      maxConcurrency: 'auto',
      maxThreadLimit: null,
      autoMaxConcurrency: 8,
      supportedCommands: ['prefill'],
      supportedOperatingSystems: ['windows'],
      cachedAppIds: [],
      estimatedSize: {
        bytes: 1060,
        loading: false,
        apps: [
          { appId: '10', name: 'Portal 2', downloadSize: 530, isUpToDate: false },
          { appId: '20', name: 'Half-Life 2', downloadSize: 530, isUpToDate: false }
        ]
      },
      mode: null,
      onCommandClick: () => undefined,
      onSelectedOSChange: () => undefined,
      onMaxConcurrencyChange: () => undefined,
      onModeChange: () => undefined,
      ...fields
    }
  );

/** The run card's markup for `run`; `props` add to or override the card's props. */
export const runCard = (run, props) =>
  markupOf(
    RUN_CARD,
    'PrefillProgressCard',
    {
      PrefillContext: React.createContext(null),
      // A closed details region draws nothing, as the shipped one does once its close has run.
      CollapsibleRegion: ({ open, children }) =>
        open ? React.createElement(React.Fragment, null, children) : null,
      isPrefillRunActive,
      getPrefillProgressStateKey,
      getPrefillRunReasonKey,
      formatSpeed: (value) => `${value} b/s`,
      formatPercent: (value) => `${value}%`,
      formatCount: String,
      formatTimeRemaining: String,
      formatEtaShort: String
    },
    {
      run,
      serviceId: 'steam',
      progress: getPrefillRunProgress(run),
      onCancel: () => undefined,
      ...props
    }
  );

export const mountPanel = async ({
  auth = { isAdmin: true, sessionType: 'admin' },
  stored = {},
  signalR: signalRFields = {},
  serviceId = 'steam',
  supportedOperatingSystems = ['windows', 'linux', 'macos']
} = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const server = {
    stored: {
      operatingSystems: ['windows'],
      maxConcurrency: 'auto',
      maxThreadLimit: null,
      autoMaxConcurrency: 16,
      mode: 'full',
      ...stored
    },
    reads: 0,
    sent: [],
    pending: [],
    // Every body the page hands to a direct fetch, with what the server stored when it was sent.
    requests: []
  };
  const broadcasts = new Map();
  const logs = [];
  const prefillContext = {
    logEntries: [],
    addLog: (type, message) => logs.push({ type, message }),
    clearLogs: () => undefined,
    runCompletions: [],
    isRunCompletionDismissed: () => false,
    clearAllPrefillStorage: () => undefined
  };
  const signalR = {
    session: { id: 'session-1', loginAttempt: null, maxConcurrentRuns: 1 },
    runs: [],
    runErrors: {},
    endingRunIds: [],
    canStart: true,
    isConnected: true,
    isConnecting: false,
    isCreating: false,
    isInitializing: false,
    isLoggedIn: true,
    isPrefillActive: false,
    hubConnectFailed: false,
    createSessionError: null,
    timeRemaining: 3600,
    hubConnection: { current: null },
    expectedAppCountRef: { current: 0 },
    cancelPrefill: never,
    createSession: never,
    refreshRuns: never,
    setIsLoggedIn: () => undefined,
    setSession: () => undefined,
    setTimeRemaining: () => undefined,
    ...signalRFields
  };
  const ApiService = new Proxy(
    {
      getPrefillDefaults: async () => {
        server.reads += 1;
        return structuredClone(server.stored);
      },
      updatePrefillDefaults: (body) =>
        new Promise((resolve, reject) => {
          const save = { index: server.sent.length, body, resolve, reject };
          server.sent.push(save);
          server.pending.push(save);
        }),
      getJsonFetchOptions: (body) => {
        server.requests.push({ body, stored: structuredClone(server.stored) });
        return {};
      }
    },
    { get: (target, method) => (method in target ? target[method] : never) }
  );
  const childStubs = Object.fromEntries(
    [
      'ActivityLog',
      'GameSelectionModal',
      'NetworkStatusSection',
      'PrefillHomePage',
      'PrefillLoadingState',
      'PrefillProgressCard',
      'PrefillCommandButtons'
    ].map((name) => [name, inert(name)])
  );
  const { Root, draw: drawTree } = await featureTree(PANEL, 'ServicePrefillPanel', {
    React: { ...React, ...hooks },
    ...hooks,
    ...childStubs,
    useTranslation: () => ({ t }),
    // One context value for every draw, as the provider keeps its callbacks stable.
    usePrefillContext: () => prefillContext,
    useAuth: () => ({
      ...auth,
      steamPrefillEnabled: true,
      epicPrefillEnabled: false,
      battlenetPrefillEnabled: false,
      riotPrefillEnabled: false,
      xboxPrefillEnabled: false
    }),
    useSignalR: () => ({
      on: (event, handler) => broadcasts.set(event, handler),
      off: (event, handler) => {
        if (broadcasts.get(event) === handler) broadcasts.delete(event);
      },
      isConnected: true
    }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useReconnectRefetch: () => undefined,
    usePrefillSignalR: () => signalR,
    usePrefillSteamAuth: () => ({
      state: {},
      actions: {},
      loginDeadline: null,
      loginAttemptRef: { current: null },
      trigger2FAPrompt: () => undefined,
      triggerEmailPrompt: () => undefined
    }),
    ApiService,
    assertOk: () => undefined,
    // The service table imports the service icons, which the harness does not compile from a .ts file.
    prefillServiceConfig: () => ({
      hubPath: '/hubs/prefill',
      guestConfigChangedEvent: 'SteamGuestConfigChanged',
      icon: inert('SteamIcon'),
      iconBgClass: 'steam',
      prefillCommands: ['prefill'],
      serviceBasePath: '/api/prefill-admin',
      serviceNameKey: 'steam',
      supportedOperatingSystems
    }),
    // These helpers read the app's translations module, which the harness does not load.
    getErrorMessage: (error) => error.message,
    formatBytes,
    ...estimateText,
    formatTimeRemaining: (seconds) => `${seconds} s`
  });
  const props = {
    onSessionEnd: () => undefined,
    hubPath: '/hubs/prefill',
    serviceId,
    pendingService: null,
    onPendingServiceHandled: () => undefined,
    onServiceStart: () => undefined
  };
  let drawn = [];
  const render = () => {
    drawn = elementsIn(draw(() => drawTree(Root(props))));
  };
  const settle = async () => {
    for (let pass = 0; pass < 8; pass += 1) {
      await turn();
      render();
    }
  };
  /** The props the page hands its one child component of this name. */
  const propsOf = (component) => {
    const found = drawn.filter((element) => typeName(element) === component);
    assert.equal(found.length, 1, `expected one ${component}, found ${found.length}`);
    return found[0].props;
  };
  render();
  await settle();
  return {
    server,
    logs,
    settle,
    propsOf,
    drawn: () => drawn,
    unmount,
    broadcast: async (event) => {
      await broadcasts.get(event)?.();
      await settle();
    },
    /** The server stores the save, answers it and broadcasts PrefillDefaultsChanged. */
    answer: async (save) => {
      server.pending.splice(server.pending.indexOf(save), 1);
      Object.assign(server.stored, save.body);
      save.resolve(undefined);
      await settle();
      await broadcasts.get('PrefillDefaultsChanged')?.();
      await settle();
    },
    /** The server refuses the save; a refused save stores nothing and broadcasts nothing. */
    fail: async (save) => {
      server.pending.splice(server.pending.indexOf(save), 1);
      save.reject(new Error('refused'));
      await settle();
    }
  };
};
