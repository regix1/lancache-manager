import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, featureTree, inert, ofType, textsIn, withStubs } from './component-tree.mjs';
import { changeFailure } from './failure-attempt.mjs';
import { shippedUtils } from './lifted-handlers.mjs';
import { ApiError, deferred } from './login-hook-drivers.mjs';
import {
  appTranslator,
  authModule,
  builtStyles,
  compileToUrl,
  compileTree,
  declaredValue,
  english,
  englishI18n,
  make,
  moduleUrl,
  translator
} from './transpile-module.mjs';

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

/** A server call held until the test answers it, failing as fetch does when `signal` aborts it. */
export const abortableHold = (signal) => {
  const gate = deferred();
  const rejectAborted = () => gate.reject(new DOMException('aborted', 'AbortError'));
  if (signal?.aborted) {
    rejectAborted();
  } else {
    signal?.addEventListener('abort', rejectAborted, { once: true });
  }
  return gate;
};

const typeName = (element) =>
  typeof element.type === 'string' ? element.type : (element.type?.name ?? '');

/** The page's translator: the key, then the values it was given. */
export const t = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);

/** The byte formatter, without the app's translations module the harness does not load. */
export const formatBytes = (bytes) => `${bytes} B`;

/** The shipped name of a game in a list: its own, or its app number. */
export const shownGameName = make('src/utils/shownGameName.ts', 'shownGameName', {});

const { ALL_LANGUAGES, RIOT_LANGUAGES, shownLanguageName } = await import(
  await compileTree('../src/components/features/prefill/types.ts', {
    '@/i18n': moduleUrl("export default { language: 'en', t: (key) => key };")
  })
);

/** The shipped list of Riot languages, the pick for all of them, and their names in English. */
export const riotLanguages = { ALL_LANGUAGES, RIOT_LANGUAGES, shownLanguageName };

const ESTIMATE_TEXT = 'src/components/features/prefill/estimateText.ts';

/** The shipped estimate helpers, on the harness byte formatter. */
export const estimateText = {
  ESTIMATE_REASON_KEYS: make(ESTIMATE_TEXT, 'ESTIMATE_REASON_KEYS', { formatBytes }),
  isSizeUnread: make(ESTIMATE_TEXT, 'isSizeUnread', { formatBytes }),
  partialEstimateText: make(ESTIMATE_TEXT, 'partialEstimateText', { formatBytes })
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
const PICKER = 'src/components/features/prefill/GameSelectionModal.tsx';

const {
  getPrefillProgressStateKey,
  getPrefillRunProgress,
  getPrefillRunReasonKey,
  isPrefillRunActive
} = await import(await compileTree('../src/components/features/prefill/hooks/prefillTypes.ts'));
const { CACHE_REASON_KEYS } = await import(
  await compileToUrl('../src/components/features/prefill/cacheStatus.ts')
);
const { resolveCacheStatus } = await import(
  await compileToUrl('../src/components/features/prefill/cachedApps.ts')
);

const MODAL_CLASSES = {
  backdrop: 'modal-backdrop fixed inset-0 overflow-hidden py-2 sm:py-4',
  centering: 'min-h-full flex items-center justify-center px-4',
  card: 'themed-card border themed-border-radius',
  size: 'max-w-6xl',
  panelRest: 'w-full max-h-[calc(100dvh-1rem)] sm:max-h-[calc(100dvh-2rem)] flex flex-col',
  header:
    'modal-header flex items-center justify-between p-4 sm:p-6 border-b border-themed-secondary flex-shrink-0',
  title: 'modal-title text-base sm:text-lg font-semibold text-themed-primary',
  close: 'modal-close p-0 hover:bg-themed-hover themed-border-radius-sm smooth-transition',
  body: 'modal-body p-4 sm:p-6 flex-1 min-h-0 flex flex-col overflow-hidden'
};

/**
 * Renders the shipped `GameSelectionModal` inside the `Modal` layout classes with the built CSS,
 * ready for `page.setContent(...)` in a browser layout test.
 */
export const gameSelectionModalHtml = (props) => {
  const modalSource = readFileSync(
    new URL('../src/components/ui/Modal.tsx', import.meta.url),
    'utf8'
  );
  for (const [part, classString] of Object.entries(MODAL_CLASSES)) {
    assert.ok(
      modalSource.includes(classString),
      `Modal.tsx no longer contains the ${part} class string: ${classString}`
    );
  }

  const en = translator('en');
  const svgIcon = ({ className }) =>
    React.createElement('svg', { className, width: 16, height: 16, 'aria-hidden': true });
  const LoadingSpinner = make('src/components/common/LoadingSpinner.tsx', 'LoadingSpinner', {
    React,
    Loader2: svgIcon
  });
  const Button = make('src/components/ui/Button.tsx', 'Button', {
    React,
    LoadingSpinner,
    useOptionalDirectoryPermissionsContext: () => null
  });
  const CustomScrollbar = make('src/components/ui/CustomScrollbar.tsx', 'CustomScrollbar', {
    React,
    useRef: React.useRef,
    useState: React.useState,
    useEffect: React.useEffect,
    useLayoutEffect: React.useLayoutEffect
  });
  const EmptyState = make('src/components/ui/ManagerCard.tsx', 'EmptyState', { React });
  const Modal = ({ opened, title, children }) =>
    opened
      ? React.createElement(
          'div',
          { className: MODAL_CLASSES.backdrop },
          React.createElement(
            'div',
            { className: MODAL_CLASSES.centering },
            React.createElement(
              'div',
              {
                role: 'dialog',
                'aria-modal': 'true',
                className: `${MODAL_CLASSES.card} ${MODAL_CLASSES.size} ${MODAL_CLASSES.panelRest}`
              },
              title
                ? React.createElement(
                    'div',
                    { className: MODAL_CLASSES.header },
                    React.createElement('div', { className: MODAL_CLASSES.title }, title),
                    React.createElement(
                      'button',
                      {
                        type: 'button',
                        'aria-label': en('common.close'),
                        className: MODAL_CLASSES.close
                      },
                      React.createElement(svgIcon, { className: 'w-5 h-5 text-themed-muted' })
                    )
                  )
                : null,
              React.createElement('div', { className: MODAL_CLASSES.body }, children)
            )
          )
        )
      : null;

  const GameSelectionModal = make(PICKER, 'GameSelectionModal', {
    React,
    useState: React.useState,
    useMemo: React.useMemo,
    useCallback: React.useCallback,
    useEffect: React.useEffect,
    useLayoutEffect: React.useLayoutEffect,
    useRef: React.useRef,
    useTranslation: () => ({ t: en }),
    Modal,
    Button,
    Tooltip: ({ children }) => children,
    Badge: ({ className, children }) => React.createElement('span', { className }, children),
    Alert: ({ className, children }) => React.createElement('div', { className }, children),
    ErrorBlock: ({ className, title, message }) =>
      React.createElement('div', { className }, title, message),
    CollapsibleRegion: ({ open, children }) =>
      open ? React.createElement('div', null, children) : null,
    CustomScrollbar,
    SearchInput: ({ placeholder, value }) =>
      React.createElement(
        'div',
        { className: 'relative' },
        React.createElement('input', {
          type: 'text',
          placeholder,
          value,
          readOnly: true,
          className: 'themed-input w-full pl-10 control-h-md py-2 pr-11 text-sm'
        })
      ),
    Check: svgIcon,
    Gamepad2: svgIcon,
    Database: svgIcon,
    LoadingSpinner,
    ConfirmationModal: () => null,
    EmptyState,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    noAutofill: {},
    formatBytes,
    shownGameName,
    CACHE_REASON_KEYS,
    resolveCacheStatus
  });

  const markup = renderToStaticMarkup(
    React.createElement(GameSelectionModal, {
      opened: true,
      onClose: () => undefined,
      onSave: async () => undefined,
      onRescan: async () => undefined,
      serviceId: 'epic',
      games: [],
      selectedAppIds: [],
      cachedAppIds: [],
      isLoading: false,
      ...props
    })
  );

  return `<!doctype html><html><head><style>${builtStyles()}</style></head><body>${markup}</body></html>`;
};

/**
 * The element tree the shipped game picker draws for `props`, opened on a Steam library, with its
 * real cache status modules and byte formatter and its English text.
 */
export const drawPicker = async (props) => {
  const { hooks, draw } = hookStore({ effects: false });
  const { Root: GameSelectionModal } = await featureTree(PICKER, 'GameSelectionModal', {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t: english }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    // The shipped formatter; its module reaches the app's i18n setup, which a test cannot load, and
    // reads the translator only for a negative size.
    formatBytes: make('src/utils/formatters.ts', 'formatBytes', {
      i18n: appTranslator,
      FILE_SIZE_UNITS: declaredValue('src/utils/constants.ts', 'FILE_SIZE_UNITS')
    }),
    changeFailure,
    isUnansweredError: () => false
  });
  return draw(() =>
    GameSelectionModal({
      opened: true,
      onClose: () => undefined,
      serviceId: 'steam',
      games: [],
      selectedAppIds: [],
      onSave: async () => undefined,
      ...props
    })
  );
};

const icon = () => null;

/**
 * The command card's markup for a signed-in Steam session with two games picked; `fields` override
 * its props and `bindings` its stand-ins.
 */
export const commandCard = (fields, bindings = {}) =>
  markupOf(
    COMMANDS,
    'PrefillCommandButtons',
    {
      PREFILL_COMMANDS: [{ id: 'prefill', icon, variant: 'filled' }],
      UTILITY_COMMANDS: [],
      OS_OPTIONS: [],
      ...riotLanguages,
      resolveDisplayLocale: () => 'en',
      getThreadOptions: () => [],
      resolveCacheStatus,
      ...bindings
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
      languages: null,
      onCommandClick: () => undefined,
      onSelectedOSChange: () => undefined,
      onMaxConcurrencyChange: () => undefined,
      onModeChange: () => undefined,
      onLanguagesChange: () => undefined,
      ...fields
    }
  );

/** The card as the page draws it now. */
export const cardText = (page) =>
  commandCard(page.propsOf('PrefillCommandButtons')).replaceAll('&quot;', '"');
/** The number the line `key` gives in `text`, or 0 when the line is not there. */
export const countOf = (key, text) =>
  Number(text.split(`${key} {"count":`)[1]?.match(/^\d+/)?.[0] ?? 0);
export const cachedOnCard = (page) =>
  countOf('prefill.commands.cachedSelectedLabel', cardText(page));

const spinner = () => React.createElement('span', { className: 'test-spinner' });

/** The run card's markup for `run`; `props` add to or override the card's props, and `bindings` its stand-ins. */
export const runCard = (run, props, bindings = {}) =>
  markupOf(
    RUN_CARD,
    'PrefillProgressCard',
    {
      PrefillContext: React.createContext(null),
      // A closed details region draws nothing, as the shipped one does once its close has run.
      CollapsibleRegion: ({ open, children }) =>
        open ? React.createElement(React.Fragment, null, children) : null,
      LoadingSpinner: spinner,
      isPrefillRunActive,
      getPrefillProgressStateKey,
      getPrefillRunReasonKey,
      shownGameName,
      formatSpeed: (value) => `${value} b/s`,
      formatPercent: (value) => `${value}%`,
      formatCount: String,
      formatTimeRemaining: String,
      formatEtaShort: String,
      ...bindings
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
  supportedOperatingSystems = ['windows', 'linux', 'macos'],
  api = {},
  cancelLogin,
  fetch: fetchOverride,
  saveInTurn: sharedSaveInTurn,
  unfinishedSave: sharedUnfinishedSave,
  bindings = {}
} = {}) => {
  let store = hookStore();
  const hooks = Object.fromEntries(
    Object.keys(store.hooks).map((hook) => [hook, (...args) => store.hooks[hook](...args)])
  );
  const { url: authUrl, auth: queueAuth } = await authModule(auth.sessionId ?? 'session-1');
  const utils = await shippedUtils(PANEL, {
    '@/i18n': englishI18n,
    '@services/auth.service': authUrl
  });
  const saveInTurn = sharedSaveInTurn ?? utils('saveInTurn');
  // From the module of `saveInTurn`: a page that shares the one shares the other.
  const unfinishedSave = sharedUnfinishedSave ?? utils('unfinishedSave');
  const server = {
    stored: {
      operatingSystems: ['windows'],
      maxConcurrency: 'auto',
      maxThreadLimit: null,
      autoMaxConcurrency: 16,
      mode: 'full',
      languages: ['en'],
      ...stored
    },
    reads: 0,
    sent: [],
    pending: [],
    // Every body the page hands to a direct fetch, with what the server stored when it was sent.
    requests: []
  };
  const broadcasts = new Map();
  // The page's latest reconnect handler; `reconnect()` runs it as the main hub coming back would.
  let onReconnect = () => undefined;
  const logs = [];
  // Every app-wide error popup the page raises, as the message it shows.
  const notified = [];
  let authFormResets = 0;
  // The entry of the page's sign-in, at rest.
  const signIn = {
    loading: false,
    pendingChallenge: null,
    loginDeadline: null,
    phoneDeadline: null,
    authenticated: false,
    dismissed: false,
    error: null
  };
  const cancelSignIn = cancelLogin ?? (async () => true);
  const useSignIn = () => ({
    state: {},
    actions: {
      resetAuthForm: () => {
        authFormResets += 1;
      },
      cancel: cancelSignIn
    },
    cancelLogin: cancelSignIn,
    dismissModal: () => undefined,
    resumeModal: () => undefined
  });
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
    createSessionErrorRetryable: true,
    timeRemaining: 3600,
    hubConnection: { current: null },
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
      mockMode: false,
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
      },
      ...api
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
    useErrorHandler: () => ({
      notifyError: (message, _error, options) => {
        if (!options?.silent) notified.push(message);
      }
    }),
    useReconnectRefetch: (_isConnected, handler) => {
      onReconnect = handler;
    },
    usePrefillSignalR: () => signalR,
    usePersistentSteamAuth: useSignIn,
    usePersistentEpicAuth: useSignIn,
    usePersistentXboxAuth: useSignIn,
    usePersistentLoginStoreState: () => signIn,
    getPersistentLoginState: () => signIn,
    getPersistentLoginFailure: () => null,
    hasActivePersistentLogin: () => true,
    loginEndsAt: () => undefined,
    getPrefillLoginKey: (service, sessionId) =>
      sessionId && ['steam', 'epic', 'xbox'].includes(service)
        ? `${service[0].toUpperCase()}${service.slice(1)}:${sessionId}`
        : null,
    resetPersistentLoginState: () => undefined,
    ApiService,
    ApiError,
    assertOk: () => undefined,
    // The service table imports the service icons, which the harness does not compile from a .ts file.
    prefillServiceConfig: () => ({
      requiresLogin: serviceId !== 'battlenet' && serviceId !== 'riot',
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
    changeFailure,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    isUnansweredError: utils('isUnansweredError'),
    saveInTurn,
    unfinishedSave,
    LONG_CHANGE_TIMEOUT_MS: 120000,
    formatBytes,
    ...riotLanguages,
    ...estimateText,
    shownGameName,
    formatTimeRemaining: (seconds) => `${seconds} s`,
    ...bindings
  });
  const props = {
    onSessionEnd: () => undefined,
    hubPath: '/hubs/prefill',
    serviceId,
    pendingService: null,
    onPendingServiceHandled: () => undefined,
    onServiceStart: () => undefined
  };
  const previousFetch = globalThis.fetch;
  if (fetchOverride) globalThis.fetch = fetchOverride;
  const cleanup = () => {
    try {
      store.unmount();
    } finally {
      if (fetchOverride) globalThis.fetch = previousFetch;
    }
  };
  let drawn = [];
  const render = () => {
    drawn = elementsIn(store.draw(() => drawTree(Root(props))));
  };
  const settle = async () => {
    for (let pass = 0; pass < 8; pass += 1) {
      await turn();
      render();
    }
  };
  const revisit = async () => {
    store.unmount();
    store = hookStore();
    render();
    await settle();
  };
  /** The props the page hands its one child component of this name. */
  const propsOf = (component) => {
    const found = drawn.filter((element) => typeName(element) === component);
    assert.equal(found.length, 1, `expected one ${component}, found ${found.length}`);
    return found[0].props;
  };
  try {
    render();
    await settle();
  } catch (error) {
    cleanup();
    throw error;
  }
  return {
    server,
    signalR,
    /** What `PrefillPanel` hands the page; a change shows at the next draw. */
    panelProps: props,
    logs,
    notified,
    saveInTurn,
    unfinishedSave,
    queueAuth,
    authFormResets: () => authFormResets,
    settle,
    propsOf,
    drawn: () => drawn,
    unmount: cleanup,
    revisit,
    broadcast: async (event, sent) => {
      await broadcasts.get(event)?.(sent);
      await settle();
    },
    /** The main hub comes back after a drop. */
    reconnect: async () => {
      onReconnect();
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

/** A session of one container that is signed in and runs. */
export const SESSION = {
  id: 'session-1',
  status: 'Active',
  expiresAt: '2999-01-01T00:00:00Z',
  loginAttempt: null,
  maxConcurrentRuns: 1
};

/**
 * The page of a signed-in session whose library is `games`; `invoke` answers the hub calls, and
 * every other field goes to `mountPanel`. Moved from
 * `test-prefill-page-follows-session-and-cache.mjs`.
 */
export const mountLibrary = ({ games, invoke = async () => undefined, ...fields }) =>
  mountPanel({
    signalR: {
      session: SESSION,
      hubConnection: { current: { state: 'Connected', invoke } },
      refreshRuns: async () => undefined
    },
    fetch: async (url) => ({
      ok: true,
      json: async () => (String(url).endsWith('/games') ? games : {})
    }),
    ...fields
  });

/**
 * The Prefill page with the games of `status` picked, its estimate read and the confirm dialog open.
 * Moved from `test-prefill-estimate-already-cached.mjs`.
 */
export const confirmOpen = async (status) => {
  const page = await mountPanel({
    signalR: {
      session: {
        id: 'session-1',
        status: 'Active',
        expiresAt: '2999-01-01T00:00:00Z',
        loginAttempt: null,
        maxConcurrentRuns: 1
      },
      hubConnection: {
        current: {
          state: 'Connected',
          invoke: async (target) => (target === 'GetSelectedAppsStatusAsync' ? status : undefined)
        }
      }
    }
  });
  globalThis.fetch = async () => ({ ok: true, json: async () => ({}) });
  await page.propsOf('GameSelectionModal').onSave(status.apps.map((app) => app.appId));
  await page.settle();
  // The estimate read waits 400 ms after the pick.
  await new Promise((resolve) => setTimeout(resolve, 500));
  await page.settle();
  page.propsOf('PrefillCommandButtons').onCommandClick('prefill');
  await page.settle();
  const dialog = page.propsOf('ConfirmationModal').children;
  const rows = elementsIn(dialog).filter(
    (element) => element.key !== null && element.key !== undefined
  );
  const result = {
    texts: textsIn(dialog),
    rowTexts: (appId) => textsIn(rows.find((row) => row.key === appId)),
    tooltips: ofType(dialog, 'Tooltip').map((element) => element.props.content),
    logs: page.logs.map((entry) => entry.message)
  };
  page.unmount();
  return result;
};
