import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { eventHub, heldReads, hookStore, quietConsole, turns } from './component-hooks.mjs';
import {
  errorBlockOn,
  inert as stub,
  newestReadOn,
  retryOn,
  withStubs
} from './component-tree.mjs';
import { mountContainers } from './scheduled-containers.mjs';
import { bindLifted, liftHookCallback, make, parseSource } from './transpile-module.mjs';

const Button = stub('Button');

const errorBlockHarness = () => {
  const blockStore = hookStore({ effects: false });
  const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });
  const retryButtons = (tree) => {
    const found = [];
    const seen = new Set();
    const walk = (node) => {
      if (node === null || typeof node !== 'object' || seen.has(node)) return;
      seen.add(node);
      if (Array.isArray(node)) {
        node.forEach(walk);
        return;
      }
      if (!React.isValidElement(node)) return;
      if (node.type === ErrorBlock) {
        walk(blockStore.draw(() => ErrorBlock(node.props)));
        return;
      }
      if (node.type === Button && node.props.children === 'common.retry') found.push(node.props);
      Object.values(node.props).forEach(walk);
    };
    walk(tree);
    return found;
  };
  return { ErrorBlock, retryButtons };
};

const errorBlockJsx = (path, match) => {
  const source = parseSource(path, typescript.ScriptKind.TSX);
  let found = null;
  const visit = (node) => {
    if (found) return;
    if (typescript.isJsxSelfClosingElement(node) && node.tagName.getText(source) === 'ErrorBlock') {
      const text = node.getText(source);
      if (text.includes(match)) found = text;
    }
    typescript.forEachChild(node, visit);
  };
  visit(source);
  assert.ok(found, `ErrorBlock matching "${match}" not found in ${path}`);
  return found;
};

const drawBox = (expression, bindings) =>
  bindLifted(`() => (${expression})`, { React, ...bindings }, { jsx: typescript.JsxEmit.React })();

const mountWithHub = (path, name, bindings) => {
  const store = hookStore();
  const signalR = eventHub();
  let reconnect = () => undefined;
  const Component = make(
    path,
    name,
    withStubs(path, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key, i18n: { exists: () => false, language: 'en' } }),
      useSignalR: () => signalR,
      useReconnectRefetch: (_isConnected, fn) => {
        reconnect = fn;
      },
      useNewestRead: newestReadOn(store.hooks),
      getErrorMessage: (error) => error.message,
      isAbortError: (error) => error?.name === 'AbortError',
      assertOk: async () => undefined,
      Button,
      ...(typeof bindings === 'function' ? bindings(store.hooks) : bindings)
    })
  );
  return {
    draw: (props) => store.draw(() => Component(props)),
    emit: (eventName, eventValue) => signalR.deliver(eventName, eventValue),
    reconnect: () => reconnect(),
    unmount: () => store.unmount()
  };
};

const waitStatus = (promise) => {
  let settled = false;
  promise.then(
    () => {
      settled = true;
    },
    () => {
      settled = true;
    }
  );
  return () => settled;
};

// Row 1 (point 1): DatasourcesInfo loadError ErrorBlock passes retrying={loading}
test('DatasourcesInfo Retry stays busy until an overlapping LogProcessingComplete refresh ends', async () => {
  const path = 'src/components/features/management/datasources/DatasourcesInfo.tsx';
  const reads = heldReads();
  const block = errorBlockHarness();
  const mounted = mountWithHub(path, 'DatasourcesManager', {
    ErrorBlock: block.ErrorBlock,
    ApiService: {
      getLogPositions: () => reads.start(),
      getFetchOptions: (options) => options ?? {}
    },
    useConfig: () => ({
      config: { dataSources: [] },
      refreshConfig: () => undefined,
      updateConfig: () => undefined
    }),
    useDirectoryPermissionsContext: () => ({ checkingPermissions: false }),
    useSelectionSet: () => ({
      selected: new Set(),
      toggle: () => undefined,
      isSelected: () => false,
      count: 0
    }),
    useOperationBusy: () => false,
    useSectionExpanded: () => [true, () => undefined],
    useAccordionGroupItem: () => undefined,
    fetch: async () => ({ ok: true, json: async () => ({ running: false }) })
  });
  const props = { isAdmin: true, mockMode: false };
  try {
    mounted.draw(props);
    await turns(5);
    reads.reads[0].reject(new Error('down'));
    await turns(5);
    const [failed] = block.retryButtons(mounted.draw(props));
    assert.ok(failed, 'expected Retry button');
    failed.onClick();
    await turns(5);
    assert.equal(reads.reads.length, 2, 'Retry should start read 2');
    mounted.emit('LogProcessingComplete', {});
    await turns(5);
    assert.equal(reads.reads.length, 3, 'LogProcessingComplete should start read 3');
    reads.reads[1].reject(new Error('older failed'));
    await turns(5);
    const [duringNewer] = block.retryButtons(mounted.draw(props));
    assert.equal(duringNewer.loading, true, 'Retry went idle while newer read was still out');
    reads.reads[2].resolve([]);
    await turns(5);
    assert.equal(block.retryButtons(mounted.draw(props)).length, 0);
  } finally {
    mounted.unmount();
  }
});

// Row 2 (point 3): ScheduledPrefillPersistentCard integrationLoginError Retry uses useRetry
test('ScheduledPrefillPersistentCard integrationLoginError Retry shows busy and ignores repeat clicks', async () => {
  const path =
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPersistentCard.tsx';
  const store = hookStore({ effects: false });
  const Card = make(
    path,
    'ScheduledPrefillPersistentCard',
    withStubs(path, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useRetry: retryOn(store.hooks),
      useTranslation: () => ({ t: (key) => key }),
      useFormattedDateTime: () => '',
      useCountdownTimer: () => 0,
      loginAttemptTimeoutMs: () => 60000,
      failedWith: (value) => (prev) => ({ ...value, attempt: (prev?.attempt ?? 0) + 1 }),
      getPersistentServiceId: () => 'steam',
      getScheduledPrefillServiceStatus: () => ({ container: 'stopped', account: 'loginRequired' }),
      getScheduledPrefillStatusFact: () => ({ tone: null, busy: false, label: 'status' }),
      isScheduledPrefillAnonymousService: () => false,
      SCHEDULED_PREFILL_PLATFORM_UI: { steam: { icon: () => null } },
      getPersistentLoginFailure: () => null,
      isPersistentLoginIntegrationReuse: () => false,
      usePersistentLoginCanceling: () => false,
      usePersistentLoginStoreState: () => ({ error: null, endReason: null }),
      getIntegrationReasonKey: (reason) => reason ?? 'reason',
      Button,
      Alert: ({ action, children }) => React.createElement('div', { action }, children)
    })
  );
  const reads = heldReads();
  const props = {
    serviceKey: 'steam',
    onStop: () => undefined,
    onLogout: () => undefined,
    listLoaded: true,
    listFailed: false,
    justLoggedIn: false,
    loginDialogOpen: false,
    integrationLoginError: { text: 'summary unavailable', attempt: 1 },
    integrationLoginAvailabilityLoading: false,
    onStart: () => undefined,
    onLogin: () => undefined,
    onReadSavedLogin: () => reads.start()
  };
  const findRetry = (tree) => {
    const found = [];
    const walk = (node) => {
      if (node === null || typeof node !== 'object') return;
      if (Array.isArray(node)) return node.forEach(walk);
      if (!React.isValidElement(node)) return;
      if (node.type === Button && node.props.children === 'common.retry') found.push(node.props);
      Object.values(node.props).forEach(walk);
    };
    walk(tree);
    return found[0];
  };
  const first = findRetry(store.draw(() => Card(props)));
  assert.ok(first, 'expected Retry button on integrationLoginError');
  assert.equal(Boolean(first.loading), false);
  first.onClick();
  const busy = findRetry(store.draw(() => Card(props)));
  assert.equal(busy.loading, true, 'Retry did not turn busy on click');
  busy.onClick();
  assert.equal(reads.reads.length, 1, 'repeat click sent a second read');
  reads.reads[0].reject(new Error('still down'));
  await turns(5);
  const idle = findRetry(store.draw(() => Card(props)));
  assert.equal(idle.loading, false, 'Retry stayed busy after read settled');
});

// Row 3 (point 6, #68): SessionDetail receives loadingGuestDefaults from UserTab and passes retrying
test('SessionDetail guest defaults ErrorBlock stays busy while loadingGuestDefaults is true', () => {
  const userTabSource = parseSource(
    'src/components/features/user/UserTab.tsx',
    typescript.ScriptKind.TSX
  );
  let sessionDetailTag = null;
  const visit = (node) => {
    if (sessionDetailTag) return;
    if (
      typescript.isJsxSelfClosingElement(node) &&
      node.tagName.getText(userTabSource) === 'SessionDetail'
    ) {
      sessionDetailTag = node.getText(userTabSource);
    }
    typescript.forEachChild(node, visit);
  };
  visit(userTabSource);
  assert.ok(
    sessionDetailTag?.includes('loadingGuestDefaults={loadingGuestDefaults}'),
    'UserTab must pass loadingGuestDefaults to SessionDetail'
  );

  const block = errorBlockHarness();
  const expr = errorBlockJsx(
    'src/components/features/user/SessionDetail.tsx',
    'onRetryGuestDefaults'
  );
  const tree = drawBox(expr, {
    t: (key) => key,
    guestDefaultsError: 'failed',
    onRetryGuestDefaults: async () => undefined,
    loadingGuestDefaults: true,
    ErrorBlock: block.ErrorBlock
  });
  assert.equal(block.retryButtons(tree)[0].loading, true);
});

// Row 4 (point 6, #1): App.tsx Docker check ErrorBlock passes retrying={dockerLoading}
test('App dockerLoadError ErrorBlock stays busy while dockerLoading is true', () => {
  const block = errorBlockHarness();
  const expr = errorBlockJsx('src/App.tsx', 'refreshDockerStatus');
  const tree = drawBox(expr, {
    t: (key) => key,
    dockerLoadError: 'failed',
    refreshDockerStatus: async () => undefined,
    dockerLoading: true,
    ErrorBlock: block.ErrorBlock
  });
  assert.equal(block.retryButtons(tree)[0].loading, true);
});

// Row 5 (point 6, #19): CacheManager rsync probe ErrorBlock stays busy on overlapping reconnect
test('CacheManager rsync Retry stays busy until an overlapping reconnect probe ends', async () => {
  const path = 'src/components/features/management/cache/CacheManager.tsx';
  const reads = heldReads();
  const block = errorBlockHarness();
  const mounted = mountWithHub(path, 'CacheManager', {
    ErrorBlock: block.ErrorBlock,
    ApiService: { isRsyncAvailable: () => reads.start() },
    useConfig: () => ({
      config: { dataSources: [] },
      updateConfig: () => undefined,
      refreshConfig: () => undefined
    }),
    useCacheScanBlocked: () => ({ blocked: false, reason: '' }),
    useCacheSize: () => ({
      hasFetched: true,
      fetchCacheSize: () => undefined,
      cacheSize: null,
      isLoading: false,
      error: null,
      denialReason: null
    }),
    useStats: () => ({ cacheInfo: null, refreshStats: () => undefined }),
    useNotifications: () => ({ isAnyRemovalRunning: false, runs: [] }),
    useDirectoryPermissionsContext: () => ({
      cacheReadOnly: false,
      cacheDiskFull: false,
      cacheExist: true,
      checkingPermissions: false
    }),
    useSectionExpanded: () => [true, () => undefined],
    useSelectionSet: () => ({
      selected: new Set(),
      toggle: () => undefined,
      isSelected: () => false,
      count: 0
    }),
    useAccordionGroupItem: () => undefined,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useNotifySuccess: () => ({ notifySuccess: () => undefined }),
    useOperationBusy: () => false,
    useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
    getNginxReopenGate: () => ({ available: true })
  });
  const props = { isAdmin: true, authMode: 'authenticated', mockMode: false };
  try {
    mounted.draw(props);
    await turns(5);
    reads.reads[0].reject(new Error('rsync down'));
    await turns(5);
    const [failed] = block.retryButtons(mounted.draw(props));
    assert.ok(failed, 'expected rsync Retry button');
    failed.onClick();
    await turns(5);
    mounted.reconnect();
    await turns(5);
    assert.equal(reads.reads.length, 3, 'expected overlapping reconnect probe');
    reads.reads[1].reject(new Error('older failed'));
    await turns(5);
    const [duringNewer] = block.retryButtons(mounted.draw(props));
    assert.equal(duringNewer.loading, true, 'rsync Retry went idle while newer probe ran');
    reads.reads[2].resolve({ available: true });
    await turns(5);
    assert.equal(block.retryButtons(mounted.draw(props)).length, 0);
  } finally {
    mounted.unmount();
  }
});

// Rows 6 & 7 (point 6, #20 & #21): CacheSettings slice size and removal mode ErrorBlocks
for (const [label, apiName, eventName] of [
  ['slice size', 'getCacheSliceSize', 'CacheSliceSizeChanged'],
  ['removal mode', 'getCacheRemovalMode', 'CacheRemovalModeChanged']
]) {
  test(`CacheSettings ${label} Retry stays busy until an overlapping ${eventName} read ends`, async () => {
    const path = 'src/components/features/management/cache/CacheSettings.tsx';
    const sliceReads = heldReads();
    const modeReads = heldReads();
    const reads = apiName === 'getCacheSliceSize' ? sliceReads : modeReads;
    const otherReads = apiName === 'getCacheSliceSize' ? modeReads : sliceReads;
    const block = errorBlockHarness();
    const mounted = mountWithHub(path, 'CacheSettings', {
      ErrorBlock: block.ErrorBlock,
      ApiService: {
        getCacheSliceSize: () => sliceReads.start(),
        setCacheSliceSize: async () => undefined,
        getCacheRemovalMode: () => modeReads.start(),
        setCacheRemovalMode: async () => undefined
      },
      useSectionExpanded: () => [true, () => undefined],
      useAccordionGroupItem: () => undefined,
      getChangeErrorMessage: (err) => err.message,
      formatBytes: (bytes) => `${bytes} B`
    });
    const props = { authMode: 'authenticated', mockMode: false, onError: () => undefined };
    await quietConsole(async () => {
      try {
        mounted.draw(props);
        await turns(5);
        otherReads.reads[0].resolve(apiName === 'getCacheSliceSize' ? 'thorough' : null);
        reads.reads[0].reject(new Error('failed'));
        await turns(5);
        const [failed] = block.retryButtons(mounted.draw(props));
        assert.ok(failed, `expected ${label} Retry button`);
        failed.onClick();
        await turns(5);
        mounted.emit(eventName, {});
        await turns(5);
        assert.equal(reads.reads.length, 3);
        reads.reads[1].reject(new Error('older failed'));
        await turns(5);
        const [duringNewer] = block.retryButtons(mounted.draw(props));
        assert.equal(duringNewer.loading, true, `${label} Retry went idle while newer read ran`);
        reads.reads[2].resolve(apiName === 'getCacheSliceSize' ? null : 'thorough');
        await turns(5);
        assert.equal(block.retryButtons(mounted.draw(props)).length, 0);
      } finally {
        mounted.unmount();
      }
    });
  });
}

// Row 8a (point 6, #26): AnonymousDaemonStatus chains overlapping loadStatus reads
test('AnonymousDaemonStatus loadStatus promise waits for an overlapping refresh', async () => {
  const path = 'src/components/features/management/daemon-status/AnonymousDaemonStatus.tsx';
  const reads = heldReads();
  const store = hookStore();
  const service = {
    integrationKey: 'riot',
    accordionId: 'integrations-riot',
    icon: () => null,
    iconColor: '--theme-riot',
    refreshEvents: ['RiotUpdated'],
    loadStatus: () => reads.start()
  };
  let capturedRetry = null;
  const Component = make(
    path,
    'AnonymousDaemonStatus',
    withStubs(path, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useNewestRead: newestReadOn(store.hooks),
      useActivityStatus: () => ({ isActiveOrFallback: (_a, _b, _c, fallback) => fallback }),
      useMockMode: () => ({ mockMode: false }),
      getErrorMessage: (err) => err.message,
      DaemonStatusCard: (props) => {
        capturedRetry = props.onRetry;
        return null;
      }
    })
  );
  const props = {
    service,
    copy: {
      title: 'Riot',
      summary: '',
      loadingStatus: '',
      loadError: '',
      help: {},
      sessionCount: () => ''
    }
  };
  try {
    const tree = store.draw(() => Component(props));
    await turns(5);
    reads.reads[0].reject(new Error('down'));
    await turns(5);
    capturedRetry = store.draw(() => Component(props)).props.onRetry;
    void tree;
    const first = capturedRetry();
    const isFirstDone = waitStatus(first);
    const second = capturedRetry();
    await turns(5);
    assert.equal(reads.reads.length, 3);
    reads.reads[1].reject(new Error('older failed'));
    await turns(5);
    assert.equal(isFirstDone(), false, 'first loadStatus resolved while newer read ran');
    reads.reads[2].resolve({ dockerAvailable: true, activeSessions: 0 });
    await first;
    await second;
    assert.equal(isFirstDone(), true);
  } finally {
    store.unmount();
  }
});

// Row 8b & 8c (point 6, #26): useEpicMappingAuth and useXboxMappingAuth chain overlapping refreshStatus
for (const [name, path, apiMethod] of [
  ['useEpicMappingAuth', 'src/hooks/useEpicMappingAuth.ts', 'getEpicMappingAuthStatus'],
  ['useXboxMappingAuth', 'src/hooks/useXboxMappingAuth.ts', 'getXboxMappingAuthStatus']
]) {
  test(`${name} refreshStatus promise waits for an overlapping refresh`, async () => {
    const reads = heldReads();
    const store = hookStore();
    const hook = make(
      path,
      name,
      withStubs(path, {
        React: { ...React, ...store.hooks },
        ...store.hooks,
        useTranslation: () => ({ t: (key) => key }),
        useAuth: () => ({
          authMode: 'authenticated',
          authenticationEnabled: true,
          accountId: 'acc-1',
          sessionId: 'sess-1',
          isLoading: false
        }),
        useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
        useReconnectRefetch: () => undefined,
        useNewestRead: newestReadOn(store.hooks),
        useErrorHandler: () => ({ notifyError: () => undefined }),
        useTimeoutCallback: () => () => undefined,
        useMockMode: () => ({ mockMode: false }),
        useEpicMappingRun: () => ({ run: null, clear: () => undefined }),
        useEndedAttemptAccess: (status) => ({
          access: status,
          attemptStarted: () => undefined,
          attemptEnded: () => undefined
        }),
        useRunningSignInRefusal: () => null,
        getErrorMessage: (err) => err.message,
        getChangeErrorMessage: (err) => err.message,
        isAbortError: (err) => err?.name === 'AbortError',
        ApiError: class ApiError extends Error {},
        ApiService: { [apiMethod]: () => reads.start() },
        attemptAfterRefusal: () => 'none',
        isOwnSignInSaved: () => false
      })
    );
    await quietConsole(async () => {
      try {
        const result = store.draw(() => hook({}));
        await turns(5);
        for (const entry of reads.reads) entry.reject(new Error('down'));
        await turns(5);
        const refreshed = store.draw(() => hook({})).refreshStatus;
        await turns(5);
        const before = reads.reads.length;
        const first = refreshed();
        const isFirstDone = waitStatus(first);
        const second = refreshed();
        await turns(5);
        assert.equal(reads.reads.length, before + 2);
        reads.reads[before].reject(new Error('older failed'));
        await turns(5);
        assert.equal(isFirstDone(), false, `${name}.refreshStatus resolved while newer read ran`);
        reads.reads[before + 1].resolve({ isAuthenticated: false, canManage: true });
        await first;
        await second;
        assert.equal(isFirstDone(), true);
        void result;
      } finally {
        store.unmount();
      }
    });
  });
}

// Row 9 (point 6, #29): GameMappingsCatalog ErrorBlock stays busy on overlapping refresh
test('GameMappingsCatalog Retry stays busy until an overlapping reconnect read ends', async () => {
  const path = 'src/components/features/management/game-mappings/GameMappingsCatalog.tsx';
  const reads = heldReads();
  const block = errorBlockHarness();
  const mounted = mountWithHub(path, 'GameMappingsCatalog', {
    ErrorBlock: block.ErrorBlock,
    useMockMode: () => ({ mockMode: false }),
    useAccordionGroupItem: () => undefined
  });
  const props = {
    accordionId: 'epic-mappings',
    title: 'Epic',
    icon: () => null,
    accentColor: '--theme-epic',
    columnWidthStorageKey: 'epic-cols',
    refreshEvents: [],
    labels: {
      gamesInLibrary: 'lib',
      description: 'desc',
      search: 'search',
      noResults: 'noResults',
      noGames: 'noGames'
    },
    nameColumn: { key: 'name', label: 'name', width: 200, value: (row) => row.name },
    identifierColumn: { key: 'id', label: 'id', width: 100, value: (row) => row.id },
    sourceColumn: { key: 'src', label: 'src', width: 100, value: () => 'src' },
    dateColumnWidth: 100,
    loadMappings: () => reads.start(),
    loadStats: async () => ({ totalGames: 0 }),
    searchMappings: () => reads.start(),
    loadErrorMessage: 'load failed'
  };
  try {
    mounted.draw(props);
    await turns(5);
    reads.reads[0].reject(new Error('failed'));
    await turns(5);
    const [failed] = block.retryButtons(mounted.draw(props));
    assert.ok(failed, 'expected GameMappingsCatalog Retry button');
    failed.onClick();
    await turns(5);
    mounted.reconnect();
    await turns(5);
    assert.equal(reads.reads.length, 3);
    reads.reads[1].reject(new Error('older failed'));
    await turns(5);
    const [duringNewer] = block.retryButtons(mounted.draw(props));
    assert.equal(duringNewer.loading, true, 'Retry went idle while newer catalog read ran');
    reads.reads[2].resolve([]);
    await turns(5);
    assert.equal(block.retryButtons(mounted.draw(props)).length, 0);
  } finally {
    mounted.unmount();
  }
});

// Row 10 (point 6, #30): GrafanaEndpoints ErrorBlock stays busy on overlapping reconnect
test('GrafanaEndpoints Retry stays busy until an overlapping reconnect read ends', async () => {
  const path = 'src/components/features/management/grafana/GrafanaEndpoints.tsx';
  const reads = heldReads();
  const block = errorBlockHarness();
  const mounted = mountWithHub(path, 'GrafanaEndpoints', {
    ErrorBlock: block.ErrorBlock,
    ApiService: {
      getMetricsSecurity: () => reads.start(),
      getFetchOptions: (options) => options ?? {}
    },
    fetch: async () => ({ ok: true, json: async () => ({ interval: 15, gameLimit: 10 }) }),
    useConfig: () => ({ config: {}, refreshConfig: () => undefined }),
    useSectionExpanded: () => [true, () => undefined],
    useAccordionGroupItem: () => undefined,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useNotifySuccess: () => ({ notifySuccess: () => undefined }),
    useFormattedDateTime: () => '',
    useCopyFeedback: () => [false, () => undefined],
    copyText: async () => true,
    window: { location: { origin: 'http://localhost', host: 'localhost', protocol: 'http:' } }
  });
  const props = { isAdmin: true, mockMode: false };
  try {
    mounted.draw(props);
    await turns(5);
    reads.reads[0].reject(new Error('down'));
    await turns(5);
    const [failed] = block.retryButtons(mounted.draw(props));
    assert.ok(failed, 'expected Grafana Retry button');
    failed.onClick();
    await turns(5);
    mounted.reconnect();
    await turns(5);
    assert.equal(reads.reads.length, 3);
    reads.reads[1].reject(new Error('older failed'));
    await turns(5);
    const [duringNewer] = block.retryButtons(mounted.draw(props));
    assert.equal(duringNewer.loading, true, 'Grafana Retry went idle while newer read ran');
    reads.reads[2].resolve({ requiresAuthentication: false });
    await turns(5);
    assert.equal(block.retryButtons(mounted.draw(props)).length, 0);
  } finally {
    mounted.unmount();
  }
});

// Row 11 (point 6, #34, #35, #37): retryingPersistentContainers stays true on reload, passed to all 3 modals
test('useScheduledPrefillContainers keeps retryingPersistentContainers true on reload and all 3 modals pass retrying', async () => {
  const hookPath =
    'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts';
  const reads = heldReads();
  let loading = false;
  let retrying = false;
  const loadPersistentContainers = bindLifted(
    liftHookCallback(hookPath, 'useCallback', 'const nextContainers'),
    {
      mergePrefillRuns: (prev) => prev,
      dropUnlistedFinishedRuns: (_prev, next) => next,
      persistentContainersRequestRef: { current: null },
      persistentContainersRef: { current: [] },
      ApiService: { getPersistentPrefillContainers: () => reads.start() },
      setLoadingPersistentContainers: (value) => {
        loading = value;
      },
      setRetryingPersistentContainers: (value) => {
        retrying = value;
      },
      setPersistentContainers: () => undefined,
      setPersistentError: () => undefined,
      unansweredCancelsRef: { current: new Set() },
      failedAttempt: (text) => () => ({ text, attempt: 1 }),
      getErrorMessage: (err) => err.message,
      isAbortError: (err) => err?.name === 'AbortError'
    }
  );
  const first = loadPersistentContainers();
  assert.equal(loading, false, 'loadingPersistentContainers must stay false after first load');
  assert.equal(retrying, true, 'retryingPersistentContainers must turn true on reload');
  reads.reads[0].resolve([]);
  await first;
  await turns(5);
  assert.equal(retrying, false);

  for (const modalPath of [
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillActivityModal.tsx',
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillContainerModal.tsx',
    'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx'
  ]) {
    const block = errorBlockHarness();
    const expr = errorBlockJsx(modalPath, 'loadPersistentContainers');
    const tree = drawBox(expr, {
      t: (key) => key,
      baseKey: 'base',
      containers: {
        persistentError: { text: 'down', attempt: 1 },
        loadPersistentContainers: async () => null,
        retryingPersistentContainers: true
      },
      ErrorBlock: block.ErrorBlock
    });
    assert.equal(
      block.retryButtons(tree)[0].loading,
      true,
      `${modalPath} must pass retrying={containers.retryingPersistentContainers}`
    );
  }
});

// Row 12 (point 6, #44): SessionPreferencesContext resyncPreferences waits for queued readAgain
test('SessionPreferencesContext resyncPreferences waits for a reconnect readAgain queued behind it', async () => {
  const path = 'src/contexts/SessionPreferencesContext.tsx';
  const reads = heldReads();
  globalThis.fetch = () => reads.start();
  const mounted = mountWithHub(path, 'SessionPreferencesProvider', {
    useAuth: () => ({ isAdmin: true, hasSession: true, sessionId: 'session-1', isLoading: false }),
    SessionPreferencesContext: { Provider: stub('Provider') },
    ApiService: { getFetchOptions: (options) => options ?? {} }
  });
  await quietConsole(async () => {
    try {
      mounted.draw({ children: null });
      await turns(5);
      reads.reads[0].reject(new Error('down'));
      await turns(5);
      const ctx = mounted.draw({ children: null }).props.value;
      const retryPromise = ctx.resyncPreferences();
      const isRetryDone = waitStatus(retryPromise);
      mounted.reconnect();
      await turns(5);
      reads.reads[1].reject(new Error('older failed'));
      await turns(5);
      assert.equal(isRetryDone(), false, 'resyncPreferences resolved while queued readAgain ran');
      reads.reads[2].resolve({ ok: true, status: 200, json: async () => ({}) });
      await retryPromise;
      await turns(5);
      assert.equal(isRetryDone(), true);
    } finally {
      mounted.unmount();
    }
  });
});

// Row 13 (point 6, #55): SteamAuthContext refreshSteamAuth waits for overlapping fetchSteamAuth
test('SteamAuthContext refreshSteamAuth waits for an overlapping SteamAuthStatusChanged read', async () => {
  const path = 'src/contexts/SteamAuthContext.tsx';
  const reads = heldReads();
  const mounted = mountWithHub(path, 'SteamAuthProvider', {
    useAuth: () => ({
      authMode: 'authenticated',
      authenticationEnabled: true,
      accountId: 'acc-1',
      sessionId: 'sess-1',
      isLoading: false
    }),
    SteamAuthContext: { Provider: stub('Provider') },
    ApiService: {
      getFetchOptions: (options) => options ?? {},
      handleResponse: async (res) => res.json(),
      assertIntegrationAccess: () => undefined
    },
    fetch: () => reads.start()
  });
  await quietConsole(async () => {
    try {
      mounted.draw({ children: null });
      await turns(5);
      reads.reads[0].reject(new Error('down'));
      await turns(5);
      const first = mounted.draw({ children: null }).props.value.refreshSteamAuth();
      const isFirstDone = waitStatus(first);
      mounted.emit('SteamAuthStatusChanged', {});
      await turns(5);
      assert.equal(reads.reads.length, 3);
      reads.reads[1].reject(new Error('older failed'));
      await turns(5);
      assert.equal(isFirstDone(), false, 'refreshSteamAuth resolved while newer read ran');
      reads.reads[2].resolve({ json: async () => ({ mode: 'anonymous', isAuthenticated: false }) });
      await first;
      await turns(5);
      assert.equal(isFirstDone(), true);
    } finally {
      mounted.unmount();
    }
  });
});

// Row 14 (point 6, #56): useSteamWebApiStatus refresh waits for overlapping fetchStatus
test('useSteamWebApiStatus refresh waits for an overlapping SteamWebApiKeyChanged read', async () => {
  const path = 'src/hooks/useSteamWebApiStatus.ts';
  const reads = heldReads();
  const store = hookStore();
  const hub = eventHub();
  const useStatus = make(
    path,
    'useSteamWebApiStatusState',
    withStubs(path, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useAuth: () => ({
        authMode: 'authenticated',
        authenticationEnabled: true,
        accountId: 'acc-1',
        sessionId: 'sess-1',
        isLoading: false
      }),
      useSignalR: () => hub,
      useReconnectRefetch: () => undefined,
      useNewestRead: newestReadOn(store.hooks),
      ApiService: {
        getFetchOptions: (options) => options ?? {},
        assertIntegrationAccess: () => undefined
      },
      assertOk: async () => undefined,
      getErrorMessage: (err) => err.message,
      fetch: () => reads.start()
    })
  );
  await quietConsole(async () => {
    try {
      store.draw(() => useStatus());
      await turns(5);
      reads.reads[0].reject(new Error('down'));
      await turns(5);
      const first = store.draw(() => useStatus()).refresh();
      const isFirstDone = waitStatus(first);
      hub.deliver('SteamWebApiKeyChanged');
      await turns(5);
      assert.equal(reads.reads.length, 3);
      reads.reads[1].reject(new Error('older failed'));
      await turns(5);
      assert.equal(isFirstDone(), false, 'refresh resolved while newer status read ran');
      reads.reads[2].resolve({
        status: 200,
        json: async () => ({ canManage: true, isFullyOperational: true })
      });
      await first;
      await turns(5);
      assert.equal(isFirstDone(), true);
    } finally {
      store.unmount();
    }
  });
});

// Row 15 (point 6, #58): ThemeManager loadError ErrorBlock passes retrying={isLoading}
test('ThemeManager loadError ErrorBlock stays busy while isLoading is true', () => {
  const block = errorBlockHarness();
  const expr = errorBlockJsx(
    'src/components/features/management/theme/ThemeManager.tsx',
    'loadThemes'
  );
  const tree = drawBox(expr, {
    t: (key) => key,
    loadError: 'failed',
    loadThemes: async () => undefined,
    isLoading: true,
    ErrorBlock: block.ErrorBlock
  });
  assert.equal(block.retryButtons(tree)[0].loading, true);
});

const SAMPLE_MEMORY_STATS = {
  totalSystemMemoryMB: 1024,
  totalSystemMemoryGB: 1,
  workingSetMB: 100,
  workingSetGB: 0.1,
  managedMB: 50,
  managedGB: 0.05,
  unmanagedMB: 50,
  unmanagedGB: 0.05,
  totalAllocatedMB: 200,
  totalAllocatedGB: 0.2,
  heapSizeMB: 60,
  heapSizeGB: 0.06,
  committedMB: 80,
  committedGB: 0.08,
  fragmentedMB: 5,
  fragmentedGB: 0.005,
  threadCount: 10,
  handleCount: 20,
  gen0Collections: 1,
  gen1Collections: 0,
  gen2Collections: 0,
  timestamp: '2026-12-27T00:00:00Z'
};

// Row 16 (point 6, #59 & #60): MemoryDiagnostics both ErrorBlocks stay busy on overlapping reconnect
for (const hasStats of [false, true]) {
  test(`MemoryDiagnostics Retry (${hasStats ? 'with' : 'without'} stats) stays busy until overlapping reconnect ends`, async () => {
    const path = 'src/components/features/memory/MemoryDiagnostics.tsx';
    const reads = heldReads();
    const block = errorBlockHarness();
    const mounted = mountWithHub(path, 'MemoryDiagnostics', {
      ErrorBlock: block.ErrorBlock,
      ApiService: { getMemoryStats: () => reads.start() },
      useFormattedDateTime: () => ''
    });
    await quietConsole(async () => {
      try {
        mounted.draw({});
        await turns(5);
        if (hasStats) {
          reads.reads[0].resolve(SAMPLE_MEMORY_STATS);
          await turns(5);
          mounted.reconnect();
          await turns(5);
          reads.reads[1].reject(new Error('down'));
        } else {
          reads.reads[0].reject(new Error('down'));
        }
        await turns(5);
        const [failed] = block.retryButtons(mounted.draw({}));
        assert.ok(failed, 'expected MemoryDiagnostics Retry button');
        failed.onClick();
        await turns(5);
        mounted.reconnect();
        await turns(5);
        const olderIndex = hasStats ? 2 : 1;
        reads.reads[olderIndex].reject(new Error('older failed'));
        await turns(5);
        const [duringNewer] = block.retryButtons(mounted.draw({}));
        assert.equal(duringNewer.loading, true, 'Memory Retry went idle while newer read ran');
        reads.reads[olderIndex + 1].resolve({
          ...SAMPLE_MEMORY_STATS,
          timestamp: '2026-12-27T00:01:00Z'
        });
        await turns(5);
        assert.equal(block.retryButtons(mounted.draw({})).length, 0);
      } finally {
        mounted.unmount();
      }
    });
  });
}

test('useEpicMappingAuth clicked status read waits for the 5 second retry read it overlaps', async () => {
  const path = 'src/hooks/useEpicMappingAuth.ts';
  const reads = heldReads();
  const timers = [];
  let onEnding = null;
  const store = hookStore();
  const translation = { t: (key) => key };
  const clearMapping = () => undefined;
  const mapping = { run: null, clear: clearMapping };
  const attemptStarted = () => undefined;
  const attemptEnded = () => undefined;
  const scheduleStatusRetry = (callback) => {
    timers.push(callback);
  };
  const useTimeoutCallback = () => scheduleStatusRetry;
  const hook = make(
    path,
    'useEpicMappingAuth',
    withStubs(path, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => translation,
      useAuth: () => ({
        authMode: 'authenticated',
        authenticationEnabled: true,
        accountId: 'acc-1',
        sessionId: 'sess-1',
        isLoading: false
      }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useNewestRead: newestReadOn(store.hooks),
      useTimeoutCallback,
      useSignInEndingWait: (_wait, callback) => {
        onEnding = callback;
      },
      useEpicMappingRun: () => mapping,
      useEndedAttemptAccess: (status) => ({
        access: status,
        attemptStarted,
        attemptEnded
      }),
      useRunningSignInRefusal: () => null,
      ENDING_STATUS_RETRIES: 6,
      ENDING_STATUS_RETRY_MS: 5000,
      getErrorMessage: (err) => err.message,
      getChangeErrorMessage: (err) => err.message,
      createUuid: () => 'attempt-1',
      ApiError: class ApiError extends Error {},
      ApiService: {
        getEpicMappingAuthStatus: () => reads.start(),
        startEpicMappingLogin: async () => ({
          attemptId: 'attempt-1',
          expiresAtUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
          authorizationUrl: 'https://epic.example/auth'
        }),
        completeEpicMappingAuth: async () => {
          throw new Error('lost');
        }
      },
      attemptAfterRefusal: () => 'none',
      isOwnSignInSaved: () => false
    })
  );
  await quietConsole(async () => {
    try {
      store.draw(() => hook({}));
      await turns(5);
      reads.reads[0].resolve({
        canManage: true,
        canSignIn: true,
        canCancel: false,
        isAuthenticated: false,
        attemptId: null
      });
      await turns(5);
      await store.draw(() => hook({})).startLogin();
      await turns(5);
      reads.reads[1].resolve({
        canManage: true,
        canSignIn: false,
        canCancel: true,
        isAuthenticated: false,
        attemptId: 'attempt-1'
      });
      await turns(5);
      const view = store.draw(() => hook({}));
      view.actions.setAuthorizationCode('code-1');
      const sending = store.draw(() => hook({})).actions.handleAuthenticate();
      await turns(5);
      // The first ending check still sees the attempt running, so endingWait is armed.
      reads.reads[2].resolve({
        canManage: true,
        canSignIn: false,
        canCancel: true,
        isAuthenticated: false,
        attemptId: 'attempt-1'
      });
      await sending;
      await turns(5);
      store.draw(() => hook({}));
      assert.equal(typeof onEnding, 'function', 'ending wait callback was not registered');
      onEnding(true);
      await turns(5);
      // handleAuthenticate's finally read settles, then onEnding(true) runs the final ending read.
      reads.reads[3].reject(new Error('down'));
      await turns(5);
      // Final ending read fails: marks uncertainEndingRef = true and kicks refreshStatus.
      reads.reads[4].reject(new Error('down'));
      await turns(5);
      reads.reads[5].reject(new Error('down'));
      await turns(5);
      assert.equal(
        timers.length,
        1,
        `expected one 5 second retry timer (reads=${reads.reads.length})`
      );
      const refreshed = store.draw(() => hook({})).refreshStatus;
      const clicked = refreshed();
      const isClickedDone = waitStatus(clicked);
      timers[0]();
      await turns(5);
      const clickedIndex = 6;
      const timerIndex = 7;
      assert.equal(reads.reads.length, 8, 'expected clicked and timer status reads');
      reads.reads[clickedIndex].reject(new Error('clicked failed'));
      await turns(5);
      assert.equal(isClickedDone(), false, 'clicked read resolved while timer retry read ran');
      reads.reads[timerIndex].resolve({ canManage: true, isAuthenticated: false });
      await clicked;
      assert.equal(isClickedDone(), true);
    } finally {
      store.unmount();
    }
  });
});

test('useXboxMappingAuth clicked status read waits for the 5 second retry read it overlaps', async () => {
  const path = 'src/hooks/useXboxMappingAuth.ts';
  const reads = heldReads();
  const timers = [];
  const deadlines = [];
  const savedSetTimeout = globalThis.setTimeout;
  const savedClearTimeout = globalThis.clearTimeout;
  globalThis.setTimeout = (callback, delay, ...args) => {
    if (delay >= 60000) {
      deadlines.push(callback);
      return 0;
    }
    return savedSetTimeout(callback, delay, ...args);
  };
  globalThis.clearTimeout = (id) => {
    if (id !== 0) savedClearTimeout(id);
  };
  const store = hookStore();
  const translation = { t: (key) => key };
  const attemptStarted = () => undefined;
  const attemptEnded = () => undefined;
  const errorHandler = { notifyError: () => undefined };
  const scheduleStatusRetry = (callback) => {
    timers.push(callback);
  };
  const useErrorHandler = () => errorHandler;
  const useTimeoutCallback = () => scheduleStatusRetry;
  const hook = make(
    path,
    'useXboxMappingAuth',
    withStubs(path, {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => translation,
      useAuth: () => ({
        authMode: 'authenticated',
        authenticationEnabled: true,
        accountId: 'acc-1',
        sessionId: 'sess-1',
        isLoading: false
      }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useNewestRead: newestReadOn(store.hooks),
      useErrorHandler,
      useTimeoutCallback,
      useEndedAttemptAccess: (status) => ({
        access: status,
        attemptStarted,
        attemptEnded
      }),
      useRunningSignInRefusal: () => null,
      ENDING_STATUS_RETRIES: 6,
      ENDING_STATUS_RETRY_MS: 5000,
      getErrorMessage: (err) => err.message,
      getChangeErrorMessage: (err) => err.message,
      createUuid: () => 'attempt-1',
      ApiError: class ApiError extends Error {},
      ApiService: {
        getXboxMappingAuthStatus: () => reads.start(),
        startXboxMappingLogin: async () => ({
          attemptId: 'attempt-1',
          expiresAtUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
          userCode: 'ABC-123',
          verificationUri: 'https://aka.ms/link'
        })
      },
      attemptAfterRefusal: () => 'none',
      isOwnSignInSaved: () => false
    })
  );
  await quietConsole(async () => {
    try {
      store.draw(() => hook({}));
      await turns(5);
      reads.reads[0].resolve({
        canManage: true,
        canSignIn: true,
        canCancel: false,
        isAuthenticated: false,
        attemptId: null
      });
      await turns(5);
      await store.draw(() => hook({})).startLogin();
      await turns(5);
      // Draw once so the deadline effect sees needsDeviceCode and loginDeadline.
      store.draw(() => hook({}));
      await turns(5);
      reads.reads[1].resolve({
        canManage: true,
        canSignIn: false,
        canCancel: true,
        isAuthenticated: false,
        attemptId: 'attempt-1'
      });
      await turns(5);
      store.draw(() => hook({}));
      assert.equal(deadlines.length, 1, 'expected device code deadline timer');
      deadlines[0]();
      await turns(5);
      reads.reads[2].reject(new Error('down'));
      await turns(5);
      // The deadline effect's timer calls refreshStatus; let that retry fail so runStatusRefresh's catch arms its own timer.
      assert.equal(timers.length, 1, 'expected deadline retry timer');
      timers[0]();
      await turns(5);
      reads.reads[3].reject(new Error('down'));
      await turns(5);
      assert.equal(timers.length, 2, 'expected catch retry timer');
      const refreshed = store.draw(() => hook({})).refreshStatus;
      const clicked = refreshed();
      const isClickedDone = waitStatus(clicked);
      timers[1]();
      await turns(5);
      const clickedIndex = 4;
      const timerIndex = 5;
      assert.equal(reads.reads.length, 6, 'expected clicked and timer status reads');
      reads.reads[clickedIndex].reject(new Error('clicked failed'));
      await turns(5);
      assert.equal(isClickedDone(), false, 'clicked read resolved while timer retry read ran');
      reads.reads[timerIndex].resolve({ canManage: true, isAuthenticated: false });
      await clicked;
      assert.equal(isClickedDone(), true);
    } finally {
      globalThis.setTimeout = savedSetTimeout;
      globalThis.clearTimeout = savedClearTimeout;
      store.unmount();
    }
  });
});

test('useScheduledPrefillContainers saved-login read waits for an overlapping EpicAuthStatusChanged read', async () => {
  const reads = [];
  const mounted = mountContainers([], {
    useAuth: () => ({
      authenticationEnabled: true,
      authMode: 'authenticated',
      accountId: 'acc-1',
      sessionId: 'sess-1',
      isLoading: false
    }),
    isAbortError: (err) => err?.name === 'AbortError'
  });
  mounted.api.getPersistentIntegrationLoginAvailability = (_service, signal) =>
    new Promise((resolve, reject) => {
      const entry = { resolve, reject };
      signal?.addEventListener('abort', () => {
        reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
      });
      reads.push(entry);
    });
  try {
    await mounted.settle();
    const initialCount = reads.length;
    assert.ok(initialCount > 0, 'expected initial saved-login reads');
    for (const entry of reads.slice(0, initialCount)) {
      entry.resolve({ available: false, reason: 'not-signed-in' });
    }
    await mounted.settle();
    const readSavedLogin = mounted.draw().loadIntegrationLoginAvailability;
    const clicked = readSavedLogin();
    const isClickedDone = waitStatus(clicked);
    await turns(5);
    const clickedEnd = reads.length;
    assert.ok(clickedEnd > initialCount, 'expected clicked saved-login reads');
    mounted.emit('EpicAuthStatusChanged', {});
    await turns(5);
    assert.ok(reads.length > clickedEnd, 'expected EpicAuthStatusChanged to start newer reads');
    assert.equal(isClickedDone(), false, 'clicked read resolved while newer saved-login read ran');
    for (const entry of reads.slice(clickedEnd)) {
      entry.resolve({ available: true, account: 'alice' });
    }
    await clicked;
    assert.equal(isClickedDone(), true);
  } finally {
    mounted.unmount();
  }
});
