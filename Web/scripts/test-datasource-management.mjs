import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import typescript from 'typescript';
import {
  bindLifted,
  compileToUrl,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  parseSource
} from './transpile-module.mjs';
import { ApiError, failedAttempt, shownText, upgradeBindings } from './failure-attempt.mjs';

const CONFIG_CONTEXT = 'src/contexts/ConfigContext.tsx';
const DATASOURCES = 'src/components/features/management/datasources/DatasourcesInfo.tsx';
const CACHE_MANAGER = 'src/components/features/management/cache/CacheManager.tsx';
const CACHE_SETTINGS = 'src/components/features/management/cache/CacheSettings.tsx';
const LOG_REMOVAL = 'src/components/features/management/log-processing/LogRemovalManager.tsx';

const heldReads = () => {
  const reads = [];
  const start = () =>
    new Promise((resolve, reject) => {
      reads.push({ resolve, reject });
    });
  return { reads, start };
};

const datasource = (name, overrides = {}) => ({
  name,
  cachePath: `/cache/${name}`,
  logsPath: `/logs/${name}`,
  cacheWritable: true,
  logsWritable: true,
  enabled: true,
  layout: 'monolithic',
  nginxReopenAvailable: true,
  nginxReopenRequirement: 'required',
  nginxReopenCheckOnAction: false,
  cacheSizeOverrideBytes: null,
  resolvedCacheSizeBytes: 100,
  cacheSizeSource: 'fullDisk',
  ...overrides
});

const config = (sources, marker) => ({
  cachePath: '/cache',
  logsPath: '/logs',
  dataPath: '/data',
  cacheDeleteMode: 'preserve',
  steamAuthMode: 'anonymous',
  timeZone: 'UTC',
  cacheWritable: true,
  logsWritable: true,
  dataSources: sources,
  marker
});

const setValue = (state, key) => (value) => {
  state[key] = typeof value === 'function' ? value(state[key]) : value;
};

const buildSaveHarness = (initialConfig) => {
  const state = {
    config: initialConfig,
    saving: {},
    draft: { alpha: '250G' },
    errors: {},
    successes: [],
    refreshes: 0,
    dataRefreshes: 0,
    requested: []
  };
  const configRef = { current: state.config };
  const cacheSizeSaveRequestRef = { current: new Map() };
  const cacheSizeSaveAllowedRef = { current: true };
  const requests = heldReads();
  const setConfig = (update) => {
    state.config = update(state.config);
    configRef.current = state.config;
  };
  const updateConfig = bindLifted(
    liftHookCallback(CONFIG_CONTEXT, 'useCallback', "typeof patch === 'function'"),
    {
      setConfig,
      configRef,
      configRequestRef: { current: 0 },
      refreshInFlightRef: { current: 0 },
      refreshConfig: async () => undefined
    }
  );
  const saveSource = liftConstArrow(DATASOURCES, 'saveCacheSize');
  // Each click runs the handler of the render it happened in, so it reads the state of that moment.
  const saveCacheSize = (name, raw, action) =>
    bindLifted(saveSource, {
      cacheSizeSaving: state.saving,
      cacheSizeDraft: state.draft,
      isAdmin: true,
      mockMode: false,
      config: initialConfig,
      cacheSizeSaveRequestRef,
      cacheSizeSaveAllowedRef,
      configRef,
      setCacheSizeSaving: setValue(state, 'saving'),
      setCacheSizeError: setValue(state, 'errors'),
      failedAttempt,
      ApiService: {
        setDatasourceCacheSize: (requestedName, value) => {
          state.requested.push([requestedName, value]);
          return requests.start();
        }
      },
      updateConfig,
      setCacheSizeDraft: setValue(state, 'draft'),
      onSuccess: (message) => state.successes.push(message),
      t: (key) => key,
      refreshConfig: async () => {
        state.refreshes += 1;
      },
      onDataRefresh: () => {
        state.dataRefreshes += 1;
      },
      getErrorMessage: (error) => error.message
    })(name, raw, action);

  const render = ({ nextConfig = state.config, allowed = true, mockMode = false } = {}) => {
    state.config = nextConfig;
    configRef.current = nextConfig;
    cacheSizeSaveAllowedRef.current = allowed && !mockMode;
    if (Object.keys(state.saving).length === 0) return;
    bindLifted(liftHookCallback(DATASOURCES, 'useEffect', 'saving.cachePath'), {
      cacheSizeSaving: state.saving,
      config: nextConfig,
      isAdmin: allowed,
      mockMode,
      cacheSizeSaveRequestRef,
      setCacheSizeSaving: setValue(state, 'saving')
    })();
  };

  return { state, requests, saveCacheSize, render, cacheSizeSaveRequestRef };
};

test('only the newest config response updates configuration and errors', async () => {
  const state = { configs: [], errors: [], zones: [] };
  const requests = heldReads();
  const loadConfig = bindLifted(liftHookCallback(CONFIG_CONTEXT, 'useCallback', '/system/config'), {
    configRequestRef: { current: 0 },
    setError: (value) => state.errors.push(value),
    setIsLoading: () => undefined,
    ...upgradeBindings(),
    window: { setTimeout: () => 1, clearTimeout: () => undefined },
    CONFIG_TIMEOUT_MS: 8000,
    API_BASE: '/api',
    fetch: requests.start,
    ApiService: {
      getFetchOptions: () => ({}),
      handleResponse: async (response) => response.body
    },
    setServerTimezone: (value) => state.zones.push(value),
    setConfig: (value) => state.configs.push(value),
    configRef: { current: null },
    t: (key) => key,
    getErrorMessage: (error) => error.message
  });

  const older = loadConfig();
  const newer = loadConfig();
  const newest = config([datasource('new')], 'new');
  requests.reads[1].resolve({ body: newest });
  await newer;
  requests.reads[0].resolve({ body: config([datasource('old')], 'old') });
  await older;

  assert.deepEqual(state.configs, [newest]);
  assert.deepEqual(state.zones, ['UTC']);

  const staleFailure = loadConfig();
  const current = loadConfig();
  requests.reads[3].resolve({ body: newest });
  await current;
  requests.reads[2].reject(new Error('stale config failure'));
  await staleFailure;
  assert.equal(
    state.errors.some((value) => value?.message === 'stale config failure'),
    false
  );
});

test('only the newest datasource count response controls rows and loading', async () => {
  const state = { counts: [], errors: [], loaded: 0, failed: 0, loads: [] };
  const requests = heldReads();
  const loadCounts = bindLifted(liftConstArrow(LOG_REMOVAL, 'loadData'), {
    mockMode: false,
    markLoaded: () => {
      state.loaded += 1;
    },
    countsRequestRef: { current: null },
    beginLoad: (force) => state.loads.push(force),
    setLoadError: (value) => state.errors.push(value),
    ApiService: { getServiceLogCountsByDatasource: requests.start },
    setDatasourceCounts: (value) =>
      state.counts.push(typeof value === 'function' ? value(state.counts.at(-1) ?? []) : value),
    getErrorMessage: (error) => error.message,
    markFailed: () => {
      state.failed += 1;
    }
  });

  const older = loadCounts();
  const newer = loadCounts(true);
  const newest = [{ datasource: 'beta', serviceCounts: { steam: 4 } }];
  requests.reads[1].resolve(newest);
  await newer;
  requests.reads[0].resolve([{ datasource: 'alpha', serviceCounts: { steam: 1 } }]);
  await older;
  assert.deepEqual(state.counts, [newest]);
  assert.equal(state.loaded, 1);

  const staleFailure = loadCounts();
  const current = loadCounts(true);
  requests.reads[3].resolve(newest);
  await current;
  requests.reads[2].reject(new Error('stale count failure'));
  await staleFailure;
  assert.equal(state.errors.includes('stale count failure'), false);
  assert.equal(state.failed, 0);
});

test('a failed log file delete still reloads the counts', async () => {
  const state = { loads: 0, errors: [] };
  const executeDeleteLogFile = bindLifted(liftConstArrow(LOG_REMOVAL, 'executeDeleteLogFile'), {
    authMode: 'authenticated',
    onError: (message) => state.errors.push(message),
    t: (key) => key,
    pendingLogFileDeletionRef: { current: 'alpha' },
    setPendingLogFileDeletion: () => undefined,
    deletingLogFiles: { isSelected: () => false, setMany: () => undefined },
    deletingLogFileRef: { current: new Set() },
    setLogFileDeleteError: (update) => state.errors.push(shownText(update)),
    failedAttempt,
    ApiError,
    ApiService: { deleteLogFile: () => Promise.reject(new Error('unlink failed')) },
    loadData: async () => {
      state.loads += 1;
    },
    getErrorMessage: (error) => error.message
  });

  await executeDeleteLogFile('alpha');
  assert.equal(state.loads, 1);
  // The failure shows inside the still-open delete dialog.
  assert.deepEqual(state.errors, ['unlink failed']);
});

test('the delete dialog opens at once with text that holds for every log layout', () => {
  const source = parseSource(LOG_REMOVAL).text.replace(/\s+/g, '');
  assert.ok(
    source.includes(
      'e.stopPropagation();setLogFileDeleteError(null);setPendingLogFileDeletion(ds.datasource);'
    ),
    'the delete button opens the dialog without waiting for a fetch'
  );
  assert.equal(source.includes('refreshConfig'), false);
  assert.equal(source.includes('deleteAccessLogQuestion'), false);
  assert.ok(source.includes("'management.logRemoval.modal.deleteQuestion'"));
});

test('the positions panel reloads when the log files change', () => {
  const subscribed = [];
  const unsubscribed = [];
  let refreshes = 0;
  const cleanup = bindLifted(liftHookCallback(DATASOURCES, 'useEffect', 'LogProcessingComplete'), {
    mockMode: false,
    signalR: {
      on: (name, handler) => subscribed.push({ name, handler }),
      off: (name, handler) => unsubscribed.push({ name, handler })
    },
    refreshPositions: async () => {
      refreshes += 1;
    }
  })();

  assert.deepEqual(
    subscribed.map(({ name }) => name),
    ['LogProcessingComplete', 'ServiceCountsChanged', 'DirectoryPermissionsChanged']
  );
  subscribed.find(({ name }) => name === 'ServiceCountsChanged').handler();
  assert.equal(refreshes, 1);
  cleanup();
  assert.deepEqual(unsubscribed, subscribed);
});

test('a deferred cache-size save merges three values into the current datasource', async () => {
  const initial = config([datasource('alpha'), datasource('beta')], 'initial');
  const harness = buildSaveHarness(initial);
  const saving = harness.saveCacheSize('alpha', '250G', 'save');
  const currentAlpha = datasource('alpha', {
    cacheWritable: false,
    logsWritable: false,
    sourceCount: 0,
    cacheSizeOverrideBytes: 20,
    resolvedCacheSizeBytes: 200,
    cacheSizeSource: 'docker'
  });
  harness.render({
    nextConfig: config([currentAlpha, datasource('gamma')], 'current')
  });
  harness.requests.reads[0].resolve({
    cacheSizeOverrideBytes: 250,
    resolvedCacheSizeBytes: 500,
    cacheSizeSource: 'manual'
  });
  await saving;

  assert.equal(harness.state.config.marker, 'current');
  assert.deepEqual(
    harness.state.config.dataSources.map((source) => source.name),
    ['alpha', 'gamma']
  );
  assert.deepEqual(harness.state.config.dataSources[0], {
    ...currentAlpha,
    cacheSizeOverrideBytes: 250,
    resolvedCacheSizeBytes: 500,
    cacheSizeSource: 'manual'
  });
  assert.equal(harness.state.successes.length, 1);
  assert.equal(harness.state.refreshes, 1);
  assert.equal(harness.state.dataRefreshes, 1);
  assert.equal(harness.state.draft.alpha, '');
  assert.deepEqual(harness.state.saving, {});
});

test('removed, renamed, and rebound save targets are never restored', async () => {
  const changedConfigs = [
    config([datasource('gamma')], 'removed'),
    config([datasource('alpha-renamed'), datasource('gamma')], 'renamed'),
    config([datasource('alpha', { cachePath: '/replacement/alpha' })], 'rebound')
  ];

  for (const nextConfig of changedConfigs) {
    const harness = buildSaveHarness(config([datasource('alpha'), datasource('beta')], 'initial'));
    const saving = harness.saveCacheSize('alpha', '250G', 'save');
    harness.render({ nextConfig });
    harness.requests.reads[0].resolve({
      cacheSizeOverrideBytes: 250,
      resolvedCacheSizeBytes: 500,
      cacheSizeSource: 'manual'
    });
    await saving;
    assert.deepEqual(harness.state.config, nextConfig);
    assert.deepEqual(harness.state.successes, []);
    assert.equal(harness.state.refreshes, 0);
    assert.deepEqual(harness.state.saving, {});
  }
});

test('current authorization loss and a newer save owner suppress stale effects', async () => {
  const denied = buildSaveHarness(config([datasource('alpha')], 'initial'));
  const deniedSave = denied.saveCacheSize('alpha', '250G', 'save');
  denied.render({ allowed: false });
  denied.requests.reads[0].reject(new Error('late denied failure'));
  await deniedSave;
  assert.deepEqual(denied.state.errors, { alpha: undefined });
  assert.deepEqual(denied.state.successes, []);
  assert.deepEqual(denied.state.saving, {});

  const superseded = buildSaveHarness(config([datasource('alpha')], 'initial'));
  const olderSave = superseded.saveCacheSize('alpha', '250G', 'save');
  superseded.cacheSizeSaveRequestRef.current.set('alpha', {});
  superseded.state.saving = {
    alpha: {
      name: 'alpha',
      action: 'reset',
      cachePath: '/cache/alpha',
      logsPath: '/logs/alpha'
    }
  };
  superseded.requests.reads[0].reject(new Error('stale save failure'));
  await olderSave;
  assert.equal(superseded.state.saving.alpha.action, 'reset');
  assert.equal(superseded.state.errors.alpha, undefined);
});

test('a cache size typed while its row saves is kept', async () => {
  const harness = buildSaveHarness(config([datasource('alpha')], 'initial'));
  const saving = harness.saveCacheSize('alpha', '250G', 'save');
  setValue(harness.state, 'draft')((previous) => ({ ...previous, alpha: '300G' }));
  harness.requests.reads[0].resolve({
    cacheSizeOverrideBytes: 250,
    resolvedCacheSizeBytes: 500,
    cacheSizeSource: 'manual'
  });
  await saving;

  assert.equal(harness.state.draft.alpha, '300G');
});

test('another row saves while one row saves, a repeat on the same row does not', async () => {
  const harness = buildSaveHarness(config([datasource('alpha'), datasource('beta')], 'initial'));
  const first = harness.saveCacheSize('alpha', '250G', 'save');
  const second = harness.saveCacheSize('beta', '1T', 'save');
  const repeat = harness.saveCacheSize('alpha', '250G', 'save');

  assert.deepEqual(harness.state.requested, [
    ['alpha', '250G'],
    ['beta', '1T']
  ]);
  for (const read of harness.requests.reads)
    read.resolve({
      cacheSizeOverrideBytes: 1,
      resolvedCacheSizeBytes: 1,
      cacheSizeSource: 'manual'
    });
  await Promise.all([first, second, repeat]);
  assert.deepEqual(harness.state.saving, {}, 'both rows end their busy state');
});

test('datasource rows and empty states preserve enabled and empty meanings', () => {
  const cacheSource = parseSource(CACHE_MANAGER).text;
  const logSource = parseSource(LOG_REMOVAL).text;
  const datasourceSource = parseSource(DATASOURCES).text;

  for (const [name, source] of [
    ['cache', cacheSource],
    ['log', logSource]
  ]) {
    const enabledValues = [
      ...source.matchAll(/<DatasourceListItem[\s\S]*?enabled=\{([^}]+)\}/g)
    ].map((match) => match[1].trim());
    assert.ok(enabledValues.length > 0, `${name} rendered no datasource row`);
    assert.deepEqual(
      enabledValues,
      enabledValues.map(() => 'ds.enabled')
    );
  }

  assert.equal(
    (cacheSource.match(/management\.datasources\.noActiveDatasources/g) ?? []).length,
    1
  );
  assert.equal(
    (datasourceSource.match(/management\.datasources\.noActiveDatasources/g) ?? []).length,
    1
  );
  assert.doesNotMatch(cacheSource, /['"]unknown['"]/);
});

test('a missing cache-clear target sends no request while an existing target does', async () => {
  const cacheSource = parseSource(CACHE_MANAGER).text;
  assert.doesNotMatch(cacheSource, /NginxReopenActionGate|getNginxReopenGate/);
  const calls = [];
  const startMissing = bindLifted(liftConstArrow(CACHE_MANAGER, 'startCacheClear'), {
    cacheOperationInProgressRef: { current: false },
    clearingTargetMissing: true,
    setActionLoading: () => undefined,
    setShowConfirmModal: () => undefined,
    clearingDatasource: 'removed',
    ApiService: {
      clearDatasourceCache: (name) => calls.push(name),
      clearAllCache: () => calls.push('all')
    },
    onError: () => undefined,
    t: (key) => key
  });
  await startMissing();
  assert.deepEqual(calls, []);

  const startExisting = bindLifted(liftConstArrow(CACHE_MANAGER, 'startCacheClear'), {
    cacheOperationInProgressRef: { current: false },
    clearingTargetMissing: false,
    setActionLoading: () => undefined,
    setShowConfirmModal: () => undefined,
    clearingDatasource: 'alpha',
    ApiService: {
      clearDatasourceCache: async (name) => calls.push(name),
      clearAllCache: async () => calls.push('all')
    },
    onError: () => undefined,
    t: (key) => key
  });
  await startExisting();
  assert.deepEqual(calls, ['alpha']);
});

test('the slice-size control lists a stored size outside the powers of two', () => {
  const sourceFile = parseSource(CACHE_SETTINGS);
  const initializerOf = (constName) =>
    findSoleNode(
      sourceFile,
      `${constName} declaration`,
      (node) =>
        typescript.isVariableDeclaration(node) &&
        node.name.getText(sourceFile) === constName &&
        node.initializer !== undefined
    ).initializer.getText(sourceFile);
  const mebibyte = 1024 * 1024;
  const manualSizes = bindLifted(initializerOf('MANUAL_SLICE_SIZES'), {});
  const optionsFor = (sliceSize) =>
    bindLifted(initializerOf('sliceSizeOptions'), {
      MANUAL_SLICE_SIZES: manualSizes,
      sliceSize,
      formatBytes: (bytes) => `${bytes / mebibyte} MB`,
      t: (key) => key
    });

  // The dropdown selects the option whose value equals String(sliceSize).
  const stored = optionsFor(10 * mebibyte);
  assert.deepEqual(
    stored.map((option) => option.value),
    ['auto', ...[1, 2, 4, 8, 10, 16, 32, 64].map((size) => String(size * mebibyte))]
  );
  assert.equal(stored.find((option) => option.value === String(10 * mebibyte))?.label, '10 MB');

  const listed = [1, 2, 4, 8, 16, 32, 64].map((size) => String(size * mebibyte));
  assert.deepEqual(
    optionsFor(8 * mebibyte).map((option) => option.value),
    ['auto', ...listed]
  );
  assert.deepEqual(
    optionsFor(null).map((option) => option.value),
    ['auto', ...listed]
  );
  assert.deepEqual(
    optionsFor(undefined).map((option) => option.value),
    ['auto', ...listed]
  );
});

test('an open page reloads the slice size when another save announces it', async () => {
  const subscribed = [];
  const unsubscribed = [];
  let loads = 0;
  const cleanup = bindLifted(
    liftHookCallback(CACHE_SETTINGS, 'useEffect', 'CacheSliceSizeChanged'),
    {
      signalR: {
        on: (name, handler) => subscribed.push({ name, handler }),
        off: (name, handler) => unsubscribed.push({ name, handler })
      },
      loadSliceSize: () => {
        loads += 1;
      },
      sliceSizePushesRef: { current: 0 }
    }
  )();

  assert.deepEqual(
    subscribed.map(({ name }) => name),
    ['CacheSliceSizeChanged']
  );
  subscribed[0].handler();
  assert.equal(loads, 1);
  cleanup();
  assert.deepEqual(unsubscribed, subscribed);

  // The hub connection dispatches only the names in this list.
  const { SIGNALR_EVENTS } = await import(
    await compileToUrl('../src/contexts/SignalRContext/types.ts')
  );
  assert.ok(SIGNALR_EVENTS.includes('CacheSliceSizeChanged'));
});

test('the slice size has its own card above Disk Cache Management', async () => {
  // Disk Cache Management no longer holds the setting, so its collapsed chip cannot count it.
  assert.doesNotMatch(
    parseSource(CACHE_MANAGER).text,
    /sliceSize|SliceSize|MANUAL_SLICE_SIZES|cacheSliceSize/
  );

  // Read from the TSX tree, not the text, so a card hidden behind `{false && ...}` or moved out
  // of the group fails.
  const storage = parseSource(
    'src/components/features/management/sections/StorageSection.tsx',
    typescript.ScriptKind.TSX
  );
  const diskCache = findSoleNode(
    storage,
    'Disk Cache Management glow',
    (node) =>
      typescript.isJsxElement(node) &&
      node.openingElement.getText(storage).startsWith('<HighlightGlow enabled={highlightCacheScan}')
  );
  const group = diskCache.parent;
  assert.ok(
    typescript.isJsxElement(group) &&
      group.openingElement.getText(storage) === '<div className="space-y-4">'
  );
  const card = group.children.find(
    (child) =>
      typescript.isJsxSelfClosingElement(child) &&
      child.tagName.getText(storage) === 'CacheSettings'
  );
  assert.ok(card, 'CacheSettings is a direct child of the Disk Cache Management group');
  assert.ok(group.children.indexOf(card) < group.children.indexOf(diskCache));

  const settings = parseSource(CACHE_SETTINGS, typescript.ScriptKind.TSX);
  const badge = findSoleNode(
    settings,
    'card badge',
    (node) => typescript.isJsxAttribute(node) && node.name.getText(settings) === 'badge'
  );
  assert.match(
    badge.initializer.getText(settings),
    /\(sliceSizeLoadError !== null \|\| removalModeLoadError !== null\)\s*&&\s*!sectionExpanded && <SectionErrorChip \/>/
  );

  for (const locale of ['en', 'zh']) {
    const strings = JSON.parse(
      await readFile(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
    );
    assert.equal(typeof strings.management.cacheSliceSize.cardTitle, 'string');
  }
});

test('new datasource strings exist with matching placeholders in both locales', async () => {
  const locales = await Promise.all(
    ['en', 'zh'].map(async (locale) =>
      JSON.parse(
        await readFile(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url), 'utf8')
      )
    )
  );
  const paths = [
    ['management', 'nginxReopen', 'windowsDockerUnsupported'],
    ['management', 'nginxReopen', 'writerUnknown'],
    ['management', 'nginxReopen', 'checkOnAction'],
    ['management', 'cache', 'modal', 'datasourceGone'],
    ['management', 'gameDetection', 'removalScope', 'allSources'],
    ['management', 'gameDetection', 'removalScope', 'filtered'],
    ['management', 'datasources', 'noActiveDatasources'],
    ['management', 'logRemoval', 'modal', 'deleteQuestion'],
    ['errors', 'logs', 'fileUnreadable'],
    ['errors', 'logs', 'filesChanged'],
    ['errors', 'logs', 'fileMovedDuringDelete'],
    ['errors', 'logs', 'writerCheckFailed'],
    ['signalr', 'cacheClear', 'forDatasource'],
    ['signalr', 'logProcessing', 'progressSource']
  ];

  for (const path of paths) {
    const messages = locales.map((locale) => path.reduce((value, key) => value[key], locale));
    assert.ok(messages.every((message) => typeof message === 'string' && message.length > 0));
    const placeholders = messages.map((message) =>
      [...message.matchAll(/{{(\w+)}}/g)].map((match) => match[1]).sort()
    );
    assert.deepEqual(placeholders[0], placeholders[1], `${path.join('.')} placeholders differ`);
  }
});
