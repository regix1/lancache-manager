import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { failedAttempt, shownText, upgradeBindings } from './failure-attempt.mjs';
import {
  bindLifted,
  compileToUrl,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  parseSource
} from './transpile-module.mjs';

/**
 * A failed read shows an error box with Retry. Clicking Retry keeps that box drawn, with Retry
 * busy, until the new read answers: no loader clears its error before the request settles, no
 * loading line takes the box's place, and a Retry that joins a read already out waits for it.
 *
 * Each loader that ships is lifted out of its file and run against a request the test holds open;
 * each box is found in the file that draws it and its render conditions are evaluated with the
 * loading flag up and the error set.
 */

const noop = () => undefined;
const quiet = { error: noop, warn: noop, log: noop };
const flush = () => new Promise((resolve) => setImmediate(resolve));

/** A promise the test settles by hand. */
const held = () => {
  const gate = {};
  gate.promise = new Promise((resolve, reject) => {
    gate.resolve = resolve;
    gate.reject = reject;
  });
  return gate;
};

/** A state setter that records each value, applying updaters to the last recorded value. */
const recorder = (initial) => {
  const values = [];
  let current = initial;
  const set = (next) => {
    current = typeof next === 'function' ? next(current) : next;
    values.push(current);
  };
  return { set, values, current: () => current };
};

/** `true` when a value counts as the error being gone: null, undefined or a map without `key`. */
const cleared = (value, key) =>
  value === null || value === undefined || (key !== undefined && !(key in value));

/** The sole `<ErrorBlock ...>` whose `onRetry` text contains `retryText`. */
const errorBlock = (path, retryText) => {
  const file = parseSource(path);
  const node = findSoleNode(
    file,
    `ErrorBlock with onRetry ${retryText}`,
    (candidate) =>
      typescript.isJsxSelfClosingElement(candidate) &&
      candidate.tagName.getText(file) === 'ErrorBlock' &&
      candidate.attributes.properties.some(
        (attribute) =>
          typescript.isJsxAttribute(attribute) &&
          attribute.name.getText(file) === 'onRetry' &&
          attribute.initializer?.getText(file).includes(retryText)
      )
  );
  return { file, node };
};

/** Every `ErrorBlock` whose `onRetry` text contains `retryText`. */
const errorBlocks = (path, retryText) => {
  const file = parseSource(path);
  const found = [];
  const visit = (candidate) => {
    if (
      typescript.isJsxSelfClosingElement(candidate) &&
      candidate.tagName.getText(file) === 'ErrorBlock' &&
      candidate.attributes.properties.some(
        (attribute) =>
          typescript.isJsxAttribute(attribute) &&
          attribute.name.getText(file) === 'onRetry' &&
          attribute.initializer?.getText(file).includes(retryText)
      )
    )
      found.push(candidate);
    typescript.forEachChild(candidate, visit);
  };
  typescript.forEachChild(file, visit);
  return { file, nodes: found };
};

/** The expression text of a block's `retrying` attribute, or `undefined` when it has none. */
const retryingText = (file, node) => {
  const attribute = node.attributes.properties.find(
    (candidate) =>
      typescript.isJsxAttribute(candidate) && candidate.name.getText(file) === 'retrying'
  );
  const value = attribute?.initializer;
  return value && typescript.isJsxExpression(value) ? value.expression.getText(file) : undefined;
};

/**
 * Whether the block is drawn under `state`: every ternary above it must take the branch that holds
 * it, and every `&&` above it must pass. Only conditions that name `flag` are evaluated, so the
 * state needs to carry only the names those conditions read.
 */
const drawnWith = (file, node, flag, state) => {
  let child = node;
  for (
    let parent = node.parent;
    parent && !typescript.isSourceFile(parent);
    parent = parent.parent
  ) {
    if (typescript.isArrowFunction(parent) || typescript.isFunctionDeclaration(parent)) break;
    let condition;
    let wanted;
    if (typescript.isConditionalExpression(parent) && parent.condition !== child) {
      condition = parent.condition;
      wanted = parent.whenTrue === child;
    } else if (
      typescript.isBinaryExpression(parent) &&
      parent.operatorToken.kind === typescript.SyntaxKind.AmpersandAmpersandToken &&
      parent.right === child
    ) {
      condition = parent.left;
      wanted = true;
    }
    if (condition && condition.getText(file).includes(flag)) {
      const value = bindLifted(`() => (${condition.getText(file)})`, state)();
      if (Boolean(value) !== wanted) return false;
    }
    child = parent;
  }
  return true;
};

test('game cache detection keeps its box while the Retry read runs, and Retry shows busy', async () => {
  const path = 'src/components/features/management/game-detection/GameCacheDetector.tsx';
  const errors = recorder('the read failed');
  const read = held();
  const effect = bindLifted(liftHookCallback(path, 'useEffect', 'const loadCachedGames'), {
    mockMode: false,
    setLoadError: errors.set,
    setIsLoadingInitialCache: noop,
    imagesOwedRef: { current: false },
    syncCachedDetection: () => read.promise,
    getErrorMessage: (error) => error.message
  });
  effect();
  await flush();
  assert.deepEqual(errors.values, [], 'the box is not cleared before the read answers');
  read.resolve(null);
  await flush();

  const { file, node } = errorBlock(path, 'setInitialLoadRetry');
  assert.equal(retryingText(file, node), 'isLoadingInitialCache');
});

test('the failed games box stays inside the open dialog with Retry busy until the read answers', async () => {
  const path =
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillActivityModal.tsx';
  const errors = recorder(new Error('the read failed'));
  const read = held();
  const loadFailedGames = bindLifted(liftConstArrow(path, 'loadFailedGames'), {
    abortRef: { current: null },
    setFailedGamesError: errors.set,
    setFailedGamesLoading: noop,
    setFailedGames: noop,
    ApiService: { getPersistentPrefillRunFailedGames: () => read.promise },
    getPersistentServiceId: (key) => key,
    serviceKey: 'steam',
    run: { runId: 'run-1' }
  });
  const retry = loadFailedGames();
  await flush();
  assert.deepEqual(errors.values, [], 'the box is not cleared before the read answers');
  assert.ok(retry instanceof Promise, 'Retry gets the read, so it shows busy while it runs');
  read.resolve([]);
  await retry;
  assert.equal(errors.current(), null, 'an answer clears the box');

  const { file, node } = errorBlock(path, 'loadFailedGames');
  assert.equal(
    drawnWith(file, node, 'failedGamesLoading', {
      failedGamesLoading: true,
      failedGamesError: new Error('the read failed')
    }),
    true,
    'the loading line does not take the box’s place while the Retry read runs'
  );
});

test('the prefill connection box stays up through Retry, which shows busy for any running start', async () => {
  const hook = 'src/components/features/prefill/hooks/usePrefillSignalR.ts';
  const panel = 'src/components/features/prefill/PrefillPanel.tsx';
  const failed = recorder(true);
  const connect = held();
  const initializeSession = bindLifted(liftHookCallback(hook, 'useCallback', "'GetMySessions'"), {
    initializationAttempted: { current: false },
    initGenerationRef: { current: 0 },
    setHubConnectFailed: failed.set,
    setIsConnected: noop,
    setIsInitializing: noop,
    connectToHub: () => connect.promise,
    addLog: noop,
    t: (key) => key,
    sessionStore: { getItem: () => null },
    STORAGE_KEYS: { PREFILL_SESSION_ID: 'prefill-session' },
    clearAllPrefillStorage: noop,
    acceptedConnectionRef: { current: null },
    sessionRef: { current: null },
    startStopPollingRef: { current: false },
    startFollowingRef: { current: false },
    startGenerationRef: { current: 0 },
    startEmptyCountRef: { current: 0 },
    START_CALL_TIMEOUT_MS: 10000,
    invokeWithin: (connection, method, args) => connection.invoke(method, ...args),
    stopStartTracking: noop,
    takeCreatedSession: noop,
    followStart: noop,
    setStart: noop,
    setIsCreating: noop,
    HubConnectionState: { Connected: 'Connected' },
    getErrorMessage: (error) => String(error),
    console: quiet
  });
  const start = initializeSession();
  await flush();
  assert.deepEqual(failed.values, [], 'the box is not cleared before the hub answers');
  connect.resolve({ state: 'Connected', invoke: async () => [] });
  await start;
  assert.equal(failed.current(), false, 'the hub answering clears the box');

  let runs = 0;
  const retryConnection = bindLifted(
    liftHookCallback(hook, 'useCallback', 'initializationAttempted.current = false'),
    {
      initializationAttempted: { current: true },
      initializeSession: async () => {
        runs += 1;
      }
    }
  );
  assert.ok(retryConnection() instanceof Promise, 'Retry gets the start it runs');
  assert.equal(runs, 1);

  const { file, nodes } = errorBlocks(panel, 'retryConnection');
  assert.equal(nodes.length, 2);
  for (const node of nodes) {
    assert.equal(retryingText(file, node), 'signalR.isConnecting || signalR.isInitializing');
  }

  // A reconnect while a start runs folds into that start instead of beginning a second one.
  const panelFile = parseSource(panel);
  const reconnect = findSoleNode(
    panelFile,
    'reconnect callback that reloads games',
    (candidate) =>
      typescript.isCallExpression(candidate) &&
      candidate.expression.getText(panelFile) === 'useReconnectRefetch' &&
      candidate.arguments[1]?.getText(panelFile).includes('refreshGames')
  );
  let retries = 0;
  const retryAfterStartRef = { current: false };
  bindLifted(reconnect.arguments[1].getText(panelFile), {
    refreshGames: async () => undefined,
    signalR: { hubConnectFailed: true, isConnecting: false, isInitializing: true },
    retryConnection: async () => {
      retries += 1;
    },
    retryAfterStartRef
  })();
  assert.equal(retries, 0, 'no second start runs beside the one already out');
  assert.equal(retryAfterStartRef.current, true);
});

test('schedules: a Retry during a read already out waits for that read', async () => {
  const path = 'src/components/features/management/schedules/SchedulesSection.tsx';
  const reads = [];
  const fetchSchedules = bindLifted(liftHookCallback(path, 'useCallback', 'getSchedules()'), {
    mockMode: false,
    setSchedules: noop,
    isFetchingRef: { current: null },
    pendingRefetchRef: { current: false },
    signalrGenerationRef: { current: 0 },
    ApiService: {
      getSchedules: () => {
        const read = held();
        reads.push(read);
        return read.promise;
      }
    },
    readSchedules: (schedules) => schedules,
    setError: noop,
    getErrorMessage: (error) => error.message
  });
  const first = fetchSchedules();
  let retrySettled = false;
  const retry = fetchSchedules().then(() => {
    retrySettled = true;
  });
  await flush();
  assert.equal(retrySettled, false, 'Retry stays busy while the read it joined is out');
  reads[0].resolve([]);
  await flush();
  reads[1].resolve([]);
  await Promise.all([first, retry]);
  assert.equal(retrySettled, true);
});

test('community themes: a Retry during a load already out waits for that load', async () => {
  const path = 'src/components/features/management/theme/CommunityThemeImporter.tsx';
  const response = held();
  const errors = recorder('GitHub could not be reached');
  const loadCommunityThemes = bindLifted(liftConstArrow(path, 'loadCommunityThemes'), {
    loadingInProgressRef: { current: null },
    setLoading: noop,
    rateLimitRemaining: { current: null },
    storage: { getItem: () => null, setItem: noop },
    GITHUB_CACHE_KEY: 'cache',
    GITHUB_ETAG_KEY: 'etag',
    GITHUB_API_BASE: 'https://example.test/themes',
    fetch: () => response.promise,
    t: (key) => key,
    setLoadError: errors.set,
    getErrorMessage: (error) => error.message,
    fetchThemeContents: async () => [],
    setCommunityThemes: noop,
    autoCheckUpdates: false,
    isAdmin: false,
    checkAndUpdateThemes: async () => undefined,
    console: quiet
  });
  const first = loadCommunityThemes();
  let retrySettled = false;
  const retry = loadCommunityThemes().then(() => {
    retrySettled = true;
  });
  await flush();
  assert.equal(retrySettled, false, 'Retry stays busy while the load it joined is out');
  response.reject(new Error('offline'));
  await Promise.all([first, retry]);
  assert.equal(retrySettled, true);
});

test('cache size: the box stays through Retry and Retry shows busy while the read is out', async () => {
  const path = 'src/contexts/CacheSizeContext.tsx';
  const errors = recorder('the read failed');
  const read = held();
  const fetchCacheSize = bindLifted(liftHookCallback(path, 'useCallback', 'getCacheSize('), {
    abortControllerRef: { current: null },
    pendingRefetchRef: { current: false },
    document: { hidden: false },
    setIsLoading: noop,
    setError: errors.set,
    setDenialReason: noop,
    ApiService: { getCacheSize: () => read.promise },
    setHasFetched: noop,
    setCacheSize: noop,
    isAbortError: () => false,
    isRefusal: () => false,
    getErrorMessage: (error) => error.message,
    i18n: { t: (key) => key },
    fetchRef: { current: noop },
    console: quiet
  });
  const retry = fetchCacheSize();
  await flush();
  assert.deepEqual(errors.values, [], 'the box is not cleared before the read answers');
  read.resolve({ usedBytes: 1 });
  await retry;
  assert.equal(errors.current(), null);

  const { file, node } = errorBlock(
    'src/components/features/management/cache/CacheManager.tsx',
    'fetchCacheSize'
  );
  assert.equal(retryingText(file, node), 'cacheSizeLoading');
});

test('shared list loads: the box stays through Retry and a Retry that folds in waits', async () => {
  const path = 'src/hooks/useLoadLifecycle.ts';
  const errors = recorder('the read failed');
  const reads = [];
  const load = bindLifted(liftHookCallback(path, 'useCallback', 'settings.canLoad()'), {
    mountedRef: { current: true },
    optionsRef: {
      current: {
        canLoad: () => true,
        request: () => {
          const read = held();
          reads.push(read);
          return read.promise;
        },
        onLoaded: noop,
        onFailed: noop
      }
    },
    abortControllerRef: { current: null },
    runningLoadRef: { current: null },
    loadedAtRef: { current: 0 },
    STALE_AFTER_MS: 30_000,
    LOAD_TIMEOUT_MS: 30_000,
    setError: errors.set,
    getErrorMessage: (error) => error.message,
    isAbortError: () => false
  });
  const running = load(false);
  let retrySettled = false;
  const retry = load(false).then(() => {
    retrySettled = true;
  });
  await flush();
  assert.deepEqual(errors.values, [], 'the box is not cleared before the read answers');
  assert.equal(retrySettled, false, 'Retry stays busy while the load it folded into is out');
  reads[0].resolve([]);
  await Promise.all([running, retry]);
  assert.equal(retrySettled, true);
  assert.equal(errors.current(), null);
});

test('events: the box stays through Retry until the pair of reads answers', async () => {
  const path = 'src/contexts/EventContext.tsx';
  const errors = recorder('the read failed');
  const read = held();
  const refreshEvents = bindLifted(liftHookCallback(path, 'useCallback', 'getActiveEvents()'), {
    refreshRequestIdRef: { current: 0 },
    boundaryRequestIdRef: { current: 0 },
    storedBoundaryIdRef: { current: 0 },
    setListReadFailed: noop,
    hasLoadedRef: { current: true },
    setLoading: noop,
    setError: errors.set,
    mockMode: false,
    ApiService: { getEvents: () => read.promise, getActiveEvents: async () => [] },
    setActiveEvents: noop,
    setEvents: noop,
    authMode: 'authenticated',
    getErrorMessage: (error) => error.message,
    console: quiet
  });
  const retry = refreshEvents();
  await flush();
  assert.deepEqual(errors.values, [], 'the box is not cleared before the reads answer');
  read.reject(new Error('still failing'));
  await retry;
  assert.deepEqual(errors.values, ['still failing'], 'one write of the pair’s failure');
});

test('hostnames: the box stays through Retry until the read answers', async () => {
  const path = 'src/contexts/ClientHostnameContext.tsx';
  const errors = recorder('the read failed');
  const read = held();
  const refreshHostnames = bindLifted(
    liftHookCallback(path, 'useCallback', 'getClientHostnames()'),
    {
      mockModeRef: { current: false },
      attemptRef: { current: 0 },
      setLoading: noop,
      setLoaded: noop,
      setError: errors.set,
      ApiService: { getClientHostnames: () => read.promise },
      setHostnameLookup: noop,
      getErrorMessage: (error) => error.message,
      console: quiet
    }
  );
  const retry = refreshHostnames();
  await flush();
  assert.deepEqual(errors.values, [], 'the box is not cleared before the read answers');
  read.resolve({ enabled: true, hostnames: {} });
  await retry;
  assert.equal(errors.current(), null);
});

test('corruption results: both boxes stay through Retry, with Retry busy', async () => {
  const path = 'src/components/features/management/cache/CorruptionManager.tsx';
  const cachedErrors = recorder('the read failed');
  const cachedRead = held();
  const loadCachedResults = bindLifted(
    liftHookCallback(path, 'useCallback', 'getCachedCorruptionDetection('),
    {
      mockMode: false,
      markLoaded: noop,
      markFailed: noop,
      detectionMethod: 'repeated_miss',
      beginLoad: noop,
      setCachedLoadError: cachedErrors.set,
      resultEpochRef: { current: 0 },
      cachedReadRef: { current: 0 },
      ApiService: { getCachedCorruptionDetection: () => cachedRead.promise },
      getErrorMessage: (error) => error.message,
      notifyError: noop,
      t: (key) => key
    }
  );
  const cachedRetry = loadCachedResults();
  await flush();
  assert.deepEqual(
    cachedErrors.values,
    [],
    'the cached box is not cleared before the read answers'
  );
  cachedRead.reject(new Error('still failing'));
  await cachedRetry;

  const detailErrors = recorder({ steam: 'the read failed' });
  const detailRead = held();
  const loadDetails = bindLifted(liftConstArrow(path, 'loadDetails'), {
    scanId: 'scan-1',
    loadingDetailsServices: new Set(),
    resultEpochRef: { current: 0 },
    setDetailErrors: detailErrors.set,
    setLoadingDetailsServices: noop,
    setCorruptionDetails: noop,
    ApiService: { getCorruptionDetails: () => detailRead.promise },
    getErrorMessage: (error) => error.message,
    formatServiceLabel: (service) => service,
    notifyError: noop,
    t: (key) => key
  });
  const detailRetry = loadDetails('steam');
  await flush();
  assert.ok(
    detailErrors.values.every((value) => !cleared(value, 'steam')),
    'the detail box is not cleared before the read answers'
  );
  detailRead.resolve([{ url: 'chunk' }]);
  await detailRetry;
  assert.equal(cleared(detailErrors.current(), 'steam'), true, 'an answer clears the detail box');

  const cached = errorBlock(path, 'loadCachedData()');
  assert.equal(
    drawnWith(cached.file, cached.node, 'isLoading', {
      isLoading: true,
      cachedLoadError: 'the read failed'
    }),
    true
  );
  // The menu's Load reads a loaded card again under `isRefreshing`.
  assert.equal(retryingText(cached.file, cached.node), 'isLoading || isRefreshing');
  const detail = errorBlock(path, 'loadDetails(service)');
  assert.equal(
    drawnWith(detail.file, detail.node, 'loadingDetailsServices', {
      loadingDetailsServices: new Set(['steam']),
      detailErrors: { steam: 'the read failed' },
      service: 'steam'
    }),
    true
  );
  assert.equal(retryingText(detail.file, detail.node), 'loadingDetailsServices.has(service)');
});

test('corruption scan history: list and detail boxes stay through Retry', async () => {
  const path = 'src/components/features/management/cache/CorruptionScanHistory.tsx';
  const listErrors = recorder('the read failed');
  const listRead = held();
  const loadHistory = bindLifted(
    liftHookCallback(path, 'useCallback', 'getCorruptionScanHistory()'),
    {
      mockMode: false,
      setEntries: noop,
      setListLoading: noop,
      listRequestSeqRef: { current: 0 },
      setListError: listErrors.set,
      ApiService: { getCorruptionScanHistory: () => listRead.promise },
      validateCorruptionScanHistory: (value) => value,
      getErrorMessage: (error) => error.message,
      notifyError: noop,
      t: (key) => key
    }
  );
  const listRetry = loadHistory();
  await flush();
  assert.deepEqual(listErrors.values, [], 'the list box is not cleared before the read answers');
  listRead.resolve([]);
  await listRetry;
  assert.equal(listErrors.current(), null);

  const detailErrors = recorder({ steam: 'the read failed' });
  const detailRead = held();
  const loadHistoryDetails = bindLifted(
    liftHookCallback(path, 'useCallback', 'getCorruptionHistoryDetails('),
    {
      detailRequestSeqRef: { current: 0 },
      setDetailErrorServices: detailErrors.set,
      setDetailLoadingService: noop,
      setDetailChunks: noop,
      ApiService: { getCorruptionHistoryDetails: () => detailRead.promise },
      validateCorruptionHistoryDetails: (value) => value,
      getErrorMessage: (error) => error.message,
      formatServiceLabel: (service) => service,
      notifyError: noop,
      t: (key) => key
    }
  );
  const detailRetry = loadHistoryDetails(
    { scanId: 'scan-1', detectionMethod: 'structural' },
    'steam'
  );
  await flush();
  assert.ok(
    detailErrors.values.every((value) => !cleared(value, 'steam')),
    'the detail box is not cleared before the read answers'
  );
  detailRead.resolve([{ url: 'chunk' }]);
  await detailRetry;
  assert.equal(cleared(detailErrors.current(), 'steam'), true);

  const detail = errorBlock(path, 'loadHistoryDetails(');
  assert.equal(
    drawnWith(detail.file, detail.node, 'detailLoadingService', {
      detailLoadingService: 'steam',
      detailErrorServices: { steam: 'the read failed' },
      service: 'steam'
    }),
    true
  );
  assert.equal(retryingText(detail.file, detail.node), 'detailLoadingService === service');
});

test('log positions, log counts and themes keep their boxes through Retry', async () => {
  const cases = [
    {
      path: 'src/components/features/management/datasources/DatasourcesInfo.tsx',
      lift: (path) => liftHookCallback(path, 'useCallback', 'setLoading(true)'),
      setter: 'setLoadError',
      bindings: (read) => ({
        positionsRequestRef: { current: 0 },
        setLoading: noop,
        fetchLogPositions: () => read.promise,
        refreshLogResetRunning: async () => undefined,
        setLogPositions: noop,
        getErrorMessage: (error) => error.message
      }),
      answer: []
    },
    {
      path: 'src/components/features/management/log-processing/LogRemovalManager.tsx',
      lift: (path) => liftConstArrow(path, 'loadData'),
      setter: 'setLoadError',
      bindings: (read) => ({
        mockMode: false,
        markLoaded: noop,
        markFailed: noop,
        countsRequestRef: { current: null },
        beginLoad: noop,
        ApiService: { getServiceLogCountsByDatasource: () => read.promise },
        setDatasourceCounts: noop,
        getErrorMessage: (error) => error.message,
        console: quiet
      }),
      answer: []
    },
    {
      path: 'src/components/features/management/theme/ThemeManager.tsx',
      lift: (path) => liftHookCallback(path, 'useCallback', 'themeService.loadThemes()'),
      setter: 'setLoadError',
      bindings: (read) => ({
        themesRequestRef: { current: 0 },
        setLoading: noop,
        markLoaded: noop,
        themeService: { loadThemes: () => read.promise },
        setThemes: noop,
        setListRead: noop,
        getErrorMessage: (error) => error.message
      }),
      answer: { themes: [], loadError: null }
    }
  ];
  for (const { path, lift, setter, bindings, answer } of cases) {
    const errors = recorder('the read failed');
    const read = held();
    const loader = bindLifted(lift(path), { ...bindings(read), [setter]: errors.set });
    const retry = loader();
    await flush();
    assert.deepEqual(errors.values, [], `${path}: the box is not cleared before the read answers`);
    read.resolve(answer);
    await retry;
    assert.equal(errors.current(), null, `${path}: an answer clears the box`);
  }

  const positions = errorBlock(
    'src/components/features/management/datasources/DatasourcesInfo.tsx',
    'loadData()'
  );
  assert.equal(
    drawnWith(positions.file, positions.node, 'loading', {
      loading: true,
      loadError: 'the read failed'
    }),
    true,
    'the skeleton does not take the box’s place while the Retry read runs'
  );
});

test('eviction settings keep their box through Retry, with Retry busy', () => {
  const { file, node } = errorBlock(
    'src/components/features/management/sections/StorageSection.tsx',
    'reloadEvictionMode'
  );
  assert.equal(
    drawnWith(file, node, 'evictionLoading', {
      evictionLoading: true,
      evictionLoadError: 'the read failed'
    }),
    true,
    'the loading line does not take the box’s place while the Retry read runs'
  );
  assert.equal(retryingText(file, node), 'evictionLoading');
});

/**
 * Screens outside dialogs whose failure is a line or box beside a retry. Each one is run twice
 * from a failure already on screen: a retry that answers clears it, and a retry that fails again
 * replaces it, with nothing written in between while the retry waits.
 */

const AUTHENTICATE_TAB = 'src/components/features/auth/AuthenticateTab.tsx';

test('Authenticate tab: a sign-in retry keeps the refusal until it answers', async () => {
  const signIn = (authError, login) =>
    bindLifted(liftConstArrow(AUTHENTICATE_TAB, 'handleAuthenticate'), {
      authenticateInProgressRef: { current: false },
      requiresApiKey: () => false,
      usesOidc: () => false,
      accountMode: 'local',
      apiKey: '',
      username: 'admin',
      password: 'wrong',
      setAuthError: (next) => authError.set(shownText(next)),
      failedAttempt,
      setLoading: noop,
      authService: { login: () => login.promise },
      notifySuccess: noop,
      notifyError: noop,
      refreshAuth: async () => undefined,
      setApiKey: noop,
      setUsername: noop,
      setPassword: noop,
      setTimeout: noop,
      window: { location: { reload: noop } },
      getErrorMessage: (error) => error.message,
      t: (key) => key
    });

  const answered = recorder('Wrong username or password');
  const accepted = held();
  const acceptedRetry = signIn(answered, accepted)();
  await flush();
  assert.deepEqual(answered.values, [], 'the refusal is not cleared before the retry answers');
  accepted.resolve({ success: true });
  await acceptedRetry;
  assert.equal(answered.current(), null, 'an accepted sign-in clears the refusal');

  const refusedAgain = recorder('Wrong username or password');
  const refusal = held();
  const refusedRetry = signIn(refusedAgain, refusal)();
  await flush();
  refusal.resolve({ success: false, message: 'Wrong username or password' });
  await refusedRetry;
  assert.deepEqual(refusedAgain.values, ['Wrong username or password'], 'no empty value between');

  const thrown = recorder('Wrong username or password');
  const down = held();
  const thrownRetry = signIn(thrown, down)();
  await flush();
  assert.deepEqual(thrown.values, []);
  down.reject(new Error('server unreachable'));
  await thrownRetry;
  assert.deepEqual(thrown.values, ['server unreachable']);
});

test('Authenticate tab: a sign-in service retry keeps the failure until it answers', async () => {
  const run = (authError, start, location) =>
    bindLifted(liftConstArrow(AUTHENTICATE_TAB, 'startService'), {
      startingService: null,
      requiresApiKey: () => false,
      accountMode: 'local',
      apiKey: '',
      setAuthError: (next) => authError.set(shownText(next)),
      failedAttempt,
      setStartingService: noop,
      authService: { startLogin: () => start.promise },
      window: { location },
      getErrorMessage: (error) => error.message,
      t: (key) => key
    })({ id: 'google' });

  // An accepted start leaves the page; the failure stays drawn until the browser navigates.
  const answered = recorder('could not start');
  const accepted = held();
  const visited = [];
  const acceptedRetry = run(answered, accepted, { assign: (url) => visited.push(url) });
  await flush();
  assert.deepEqual(answered.values, [], 'the failure is not cleared before the start answers');
  accepted.resolve({ url: 'https://sign-in.example/' });
  await acceptedRetry;
  assert.deepEqual(visited, ['https://sign-in.example/']);

  const failedAgain = recorder('could not start');
  const refused = held();
  const refusedRetry = run(failedAgain, refused, { assign: noop });
  await flush();
  assert.deepEqual(failedAgain.values, []);
  refused.reject(new Error('could not start'));
  await refusedRetry;
  assert.deepEqual(failedAgain.values, ['could not start'], 'no empty value between');
});

test('Status check: a domain retest keeps the failure until it answers', async () => {
  const run = (testError, request) =>
    bindLifted(
      liftConstArrow(
        'src/components/features/management/status-check/TestDomainCard.tsx',
        'handleTest'
      ),
      {
        domain: 'lancache.steamcontent.com',
        testing: false,
        setTesting: noop,
        setTestError: testError.set,
        setResponse: noop,
        ApiService: { testStatusCheckDomain: () => request.promise },
        getErrorMessage: (error) => error.message
      }
    )();

  const answered = recorder('the probe failed');
  const ok = held();
  const okRetry = run(answered, ok);
  await flush();
  assert.deepEqual(answered.values, [], 'the box is not cleared before the test answers');
  ok.resolve({ result: {}, heartbeat: null });
  await okRetry;
  assert.equal(answered.current(), null, 'a test that answers clears the box');

  const failedAgain = recorder('the probe failed');
  const down = held();
  const downRetry = run(failedAgain, down);
  await flush();
  down.reject(new Error('the probe failed'));
  await downRetry;
  assert.deepEqual(failedAgain.values, ['the probe failed'], 'no empty value between');
});

test('Startup config card: the recovery form keeps its failure until a save answers', async () => {
  const { failedAttempt } = await import(await compileToUrl('../src/utils/failureAttempt.ts'));
  const run = (failure, saved, request) =>
    bindLifted(
      liftHookCallback('src/contexts/ConfigContext.tsx', 'useCallback', 'setup/credentials'),
      {
        canSubmit: true,
        isSaving: false,
        setIsSaving: noop,
        setFailureMessage: failure.set,
        setSavedMessage: saved.set,
        failedAttempt,
        fetch: () => request.promise,
        API_BASE: '/api',
        ApiService: {
          getJsonFetchOptions: () => ({}),
          handleResponse: async (answer) => {
            if (!answer.ok) throw new Error(answer.message);
            return { success: true, message: 'saved' };
          }
        },
        username: 'postgres',
        password: 'a-long-password',
        apiKey: 'key',
        setApiKey: noop,
        setPassword: noop,
        t: (key) => key,
        onSaved: noop,
        getErrorMessage: (error) => error.message,
        getChangeErrorMessage: (error) => error.message
      }
    )();

  const failure = recorder({ text: 'wrong key', attempt: 1 });
  const saved = recorder(null);
  const accepted = held();
  const acceptedRetry = run(failure, saved, accepted);
  await flush();
  assert.deepEqual(failure.values, [], 'the failure is not cleared before the save answers');
  accepted.resolve({ ok: true });
  await acceptedRetry;
  assert.equal(failure.current(), null, 'a save clears the failure');
  assert.equal(saved.current(), 'app.configError.recovery.saved');

  const failedAgain = recorder({ text: 'wrong key', attempt: 1 });
  const savedBefore = recorder('app.configError.recovery.saved');
  const refused = held();
  const refusedRetry = run(failedAgain, savedBefore, refused);
  await flush();
  assert.deepEqual(failedAgain.values, []);
  assert.deepEqual(savedBefore.values, [], 'the saved note is not cleared before the answer');
  refused.resolve({ ok: false, message: 'wrong key' });
  await refusedRetry;
  assert.deepEqual(failedAgain.values, [{ text: 'wrong key', attempt: 2 }], 'a new attempt');
  assert.equal(savedBefore.current(), null, 'a refused save drops the saved note');
});

test('Startup config card: Retry keeps the card up and busy until the read answers', async () => {
  const run = (error, loading, request) =>
    bindLifted(
      liftHookCallback('src/contexts/ConfigContext.tsx', 'useCallback', '/system/config'),
      {
        configRequestRef: { current: 0 },
        setError: error.set,
        setIsLoading: loading.set,
        ...upgradeBindings(),
        window: { setTimeout: () => 1, clearTimeout: noop },
        CONFIG_TIMEOUT_MS: 8000,
        API_BASE: '/api',
        fetch: () => request.promise,
        ApiService: {
          getFetchOptions: () => ({}),
          handleResponse: async (response) => response.body
        },
        setServerTimezone: noop,
        setConfig: noop,
        configRef: { current: null },
        console: quiet,
        t: (key) => key,
        getErrorMessage: (failure) => failure.message
      }
    )();

  const error = recorder({ message: 'database refused', isTimeout: false });
  const loading = recorder(false);
  const read = held();
  const retry = run(error, loading, read);
  await flush();
  assert.deepEqual(error.values, [], 'the card is not cleared before the read answers');
  assert.equal(loading.current(), true, 'Retry is busy while the read runs');
  read.resolve({ body: { timeZone: 'UTC' } });
  await retry;
  assert.equal(error.current(), null, 'a read that answers clears the card');
  assert.equal(loading.current(), false);

  const failedAgain = recorder({ message: 'database refused', isTimeout: false });
  const stillLoading = recorder(false);
  const refused = held();
  const refusedRetry = run(failedAgain, stillLoading, refused);
  await flush();
  assert.deepEqual(failedAgain.values, []);
  refused.reject(new Error('database refused'));
  await refusedRetry;
  assert.deepEqual(failedAgain.values, [{ message: 'database refused', isTimeout: false }]);
  assert.equal(stillLoading.current(), false, 'Retry is idle again after the answer');
});

test('Setup status card: Retry shows busy while the status read runs', async () => {
  const file = parseSource('src/components/AppProviders.tsx');
  const card = findSoleNode(
    file,
    'StartupErrorCard',
    (candidate) =>
      typescript.isJsxSelfClosingElement(candidate) &&
      candidate.tagName.getText(file) === 'StartupErrorCard'
  );
  const flag = retryingText(file, card);
  assert.ok(flag, 'the setup status card passes no retrying flag, so its Retry never shows busy');

  const onRetry = card.attributes.properties.find(
    (candidate) =>
      typescript.isJsxAttribute(candidate) && candidate.name.getText(file) === 'onRetry'
  );
  const setterName = `set${flag[0].toUpperCase()}${flag.slice(1)}`;
  const busy = recorder(false);
  const read = held();
  bindLifted(onRetry.initializer.expression.getText(file), {
    [setterName]: busy.set,
    refreshSetupStatus: () => read.promise
  })();
  await flush();
  assert.equal(busy.current(), true, 'Retry is busy while the read runs');
  read.resolve();
  await flush();
  assert.deepEqual(busy.values, [true, false], 'Retry is idle again once the read answers');
});

test('Corruption results: Start scan keeps the saved-scan failure until the start answers', async () => {
  const path = 'src/components/features/management/cache/CorruptionManager.tsx';
  const run = (cachedErrors, start, cachedReadRef) =>
    bindLifted(liftHookCallback(path, 'useCallback', 'startCorruptionDetection('), {
      detectionMethod: 'repeated_miss',
      scanBlocked: false,
      scanRequestInFlightRef: { current: false },
      scanRequestRef: { current: 0 },
      waitForRunEnd: () => new Promise(() => undefined),
      setStartingScanAction: noop,
      cachedReadPendingRef: { current: false },
      resultEpochRef: { current: 0 },
      cachedReadRef,
      setCachedLoadError: cachedErrors.set,
      ApiService: { startCorruptionDetection: () => start.promise },
      missThreshold: 3,
      lookbackDays: 30,
      loadCachedData: noop,
      notifyError: noop,
      isUnansweredError: () => false,
      t: (key) => key
    })();

  const answered = recorder('the read failed');
  const accepted = held();
  const acceptedStart = run(answered, accepted, { current: 0 });
  await flush();
  assert.deepEqual(answered.values, [], 'the box is not cleared before the start answers');
  accepted.resolve({ status: 'running' });
  await acceptedStart;
  assert.equal(answered.current(), null, 'an accepted start clears the box');

  const refusedErrors = recorder('the read failed');
  const refused = held();
  const refusedStart = run(refusedErrors, refused, { current: 0 });
  await flush();
  refused.reject(new Error('refused'));
  await refusedStart;
  assert.deepEqual(refusedErrors.values, [], 'a refused start leaves the read failure drawn');

  // A saved-scan read that starts and fails while the start is out wrote the newer failure; the
  // start's answer must not erase it.
  const shared = recorder('the read failed');
  const cachedReadRef = { current: 0 };
  const start = held();
  const read = held();
  const startRun = run(shared, start, cachedReadRef);
  await flush();
  const readRun = bindLifted(
    liftHookCallback(path, 'useCallback', 'getCachedCorruptionDetection('),
    {
      mockMode: false,
      markLoaded: noop,
      markFailed: noop,
      detectionMethod: 'repeated_miss',
      beginLoad: noop,
      setCachedLoadError: shared.set,
      resultEpochRef: { current: 0 },
      cachedReadRef,
      ApiService: { getCachedCorruptionDetection: () => read.promise },
      getErrorMessage: (error) => error.message,
      notifyError: noop,
      t: (key) => key
    }
  )();
  read.reject(new Error('the read failed again'));
  await readRun;
  start.resolve({ status: 'running' });
  await startRun;
  assert.equal(shared.current(), 'the read failed again', 'the newer read failure stays');
});

// A scan or removal that finishes reloads the saved scan. When that reload fails while a Start is
// out, the start's answer must leave the reload's failure on screen.
for (const [ending, handler, event] of [
  ['a finished scan', 'handleDetectionComplete', { detectionMethod: 'repeated_miss' }],
  [
    'a finished removal',
    'handleRemovalComplete',
    { service: 'steam', detectionMethod: 'repeated_miss' }
  ]
]) {
  test(`Corruption results: the reload after ${ending} keeps its failure when Start answers`, async () => {
    const path = 'src/components/features/management/cache/CorruptionManager.tsx';
    const shown = recorder(null);
    const cachedReadRef = { current: 0 };
    const resultGeneration = { current: 0 };
    const start = held();
    const reload = held();
    const startRun = bindLifted(
      liftHookCallback(path, 'useCallback', 'startCorruptionDetection('),
      {
        detectionMethod: 'repeated_miss',
        scanBlocked: false,
        scanRequestInFlightRef: { current: false },
        scanRequestRef: { current: 0 },
        waitForRunEnd: () => new Promise(() => undefined),
        setStartingScanAction: noop,
        cachedReadPendingRef: { current: false },
        resultEpochRef: resultGeneration,
        cachedReadRef,
        setCachedLoadError: shown.set,
        ApiService: { startCorruptionDetection: () => start.promise },
        missThreshold: 3,
        lookbackDays: 30,
        loadCachedData: noop,
        notifyError: noop,
        isUnansweredError: () => false,
        t: (key) => key
      }
    )();
    await flush();
    bindLifted(liftConstArrow(path, handler), {
      setStartingScanAction: noop,
      scanRequestInFlightRef: { current: true },
      setHistoryRefreshKey: noop,
      startingRemoveAllRef: { current: false },
      detectionMethod: 'repeated_miss',
      beginLoad: noop,
      cachedReadRef,
      resultEpochRef: resultGeneration,
      ApiService: { getCachedCorruptionDetection: () => reload.promise },
      applyCachedScan: noop,
      setCachedLoadError: shown.set,
      getErrorMessage: (error) => error.message,
      notifyError: noop,
      t: (key) => key,
      markLoaded: noop
    })(event);
    reload.reject(new Error('the reload failed'));
    await flush();
    assert.equal(shown.current(), 'the reload failed', 'the reload failure is shown');
    start.resolve({ status: 'running' });
    await startRun;
    assert.equal(
      shown.current(),
      'the reload failed',
      'the start answer erased the reload failure'
    );
  });
}
