import assert from 'node:assert/strict';
import test from 'node:test';
import {
  eventHub,
  heldPage,
  hookStore,
  mountConfigContext,
  quietConsole,
  turns
} from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { mountProgress } from './pics-step.mjs';
import { cachedCorruptionScan, corruptionManagerOn, heldTimers } from './removal-managers.mjs';
import { rereadsAfter } from './reset-readers.mjs';
import { answers } from './tab-page.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/** A setting another admin saves reaches an open page without a reload. */

// 1. Config provider refreshes when cache delete mode or datasource cache size changes.
for (const event of ['CacheDeleteModeChanged', 'DatasourceCacheSizeChanged']) {
  test(`${event} makes the config provider read the config again`, async () => {
    const { hub, requests, render, unmount } = mountConfigContext();
    try {
      render();
      await turns(2);
      const config = answers()['/api/system/config'];
      requests[0].resolve({ ok: true, body: { ...config, cacheDeleteMode: 'preserve' } });
      await turns(4);
      hub.deliver(event);
      await turns(2);
      assert.equal(requests.length, 2, 'the config was not read again');
      requests[1].resolve({ ok: true, body: { ...config, cacheDeleteMode: 'full' } });
      await turns(4);
      assert.equal(render().props.value.config.cacheDeleteMode, 'full');
    } finally {
      unmount();
    }
  });
}

// 2. Grafana card, Steam auth context, and Epic and Xbox mapping auth hooks reread on their events.
for (const { event, file, values, read } of [
  {
    event: 'MetricsSettingsChanged',
    file: 'src/components/features/management/grafana/GrafanaEndpoints.tsx',
    values: {},
    read: 'loadStatus'
  },
  {
    event: 'SteamAuthStatusChanged',
    file: 'src/contexts/SteamAuthContext.tsx',
    values: { isAdmin: true },
    read: 'fetchSteamAuth'
  },
  {
    event: 'EpicAuthStatusChanged',
    file: 'src/hooks/useEpicMappingAuth.ts',
    values: {},
    read: 'refreshStatus'
  },
  {
    event: 'XboxAuthStatusChanged',
    file: 'src/hooks/useXboxMappingAuth.ts',
    values: {},
    read: 'refreshStatus'
  }
]) {
  test(`${event} makes the open page read its settings again`, async () => {
    const seen = await quietConsole(() =>
      rereadsAfter({ file, values, rereads: [read] }, (socket) => socket.deliver(event))
    );
    assert.deepEqual(seen.asked, [read]);
  });
}

test('SteamAuthStatusChanged does not read status for a guest', async () => {
  const seen = await quietConsole(() =>
    rereadsAfter(
      {
        file: 'src/contexts/SteamAuthContext.tsx',
        values: { isAdmin: false },
        rereads: ['fetchSteamAuth']
      },
      (socket) => socket.deliver('SteamAuthStatusChanged')
    )
  );
  assert.deepEqual(seen.asked, []);
});

// 3. PicsProgressProvider rereads crawl progress when DepotCrawlModeChanged arrives.
test('DepotCrawlModeChanged makes PicsProgressProvider read progress again', async () => {
  const cached = {
    isProcessing: false,
    status: 'idle',
    totalApps: 0,
    processedApps: 0,
    totalBatches: 0,
    processedBatches: 0,
    progressPercent: 0,
    depotMappingsFound: 0,
    crawlIntervalHours: 1,
    crawlIncrementalMode: true
  };
  const { hub, reads, shown, unmount } = mountProgress(cached);
  try {
    shown();
    await turns(2);
    assert.equal(reads.length, 1, 'initial mount read did not start');
    reads[0].resolve({ ok: true, json: async () => cached });
    await turns(4);

    hub.deliver('DepotCrawlModeChanged');
    await turns(2);
    assert.equal(reads.length, 2, 'progress was not read again after DepotCrawlModeChanged');
    reads[1].resolve({
      ok: true,
      json: async () => ({ ...cached, crawlIncrementalMode: 'hybrid' })
    });
    await turns(4);
    assert.equal(shown().progress.crawlIncrementalMode, 'hybrid');
  } finally {
    unmount();
  }
});

// 4. The Status Check page takes the mode over, and its own late answer does not undo a newer one.
const SECTION = 'src/components/features/management/status-check/StatusCheckSection.tsx';

test('a resolver mode saved elsewhere shows, also when it arrives while a save here is out', async () => {
  const handlers = new Map();
  const statusVersionRef = { current: 0 };
  const savedModeRef = { current: { mode: 'auto' } };
  let status = { resolverMode: 'auto', isRunning: false };
  const setStatus = (update) => {
    status = typeof update === 'function' ? update(status) : update;
  };
  bindLifted(liftHookCallback(SECTION, 'useEffect', 'handleComplete'), {
    on: (name, handler) => handlers.set(name, handler),
    off: () => undefined,
    statusVersionRef,
    savedModeRef,
    setRunError: () => undefined,
    setStatus,
    reloadDomains: () => undefined,
    clearCancel: () => undefined
  })();
  const announce = (resolverMode) =>
    handlers.get('StatusCheckResolverModeChanged')?.({ resolverMode });

  announce('bridge');
  assert.equal(status.resolverMode, 'bridge');
  assert.equal(
    statusVersionRef.current,
    1,
    'a status read already out would put the old mode back'
  );

  const save = Promise.withResolvers();
  const pick = bindLifted(liftHookCallback(SECTION, 'useCallback', 'setStatusCheckResolverMode'), {
    resolverMode: 'bridge',
    isRunning: true,
    savingModeRef: { current: null },
    savedModeRef,
    mountedRef: { current: true },
    saveInTurn: (_key, send) => send(),
    statusVersionRef,
    setStatus,
    setRunError: () => undefined,
    handleRun: () => undefined,
    keys: 'management.sections.statusCheck',
    ApiService: { setStatusCheckResolverMode: () => save.promise }
  });
  const saving = pick('host');
  assert.equal(status.resolverMode, 'host');
  announce('host');
  announce('auto');
  save.resolve({ resolverMode: 'host' });
  await saving;
  assert.equal(status.resolverMode, 'auto', 'the late answer put the older mode back');
});

// 5. The Corruption card drops a scan deleted elsewhere and leaves any other scan alone.
test('a corruption scan deleted elsewhere leaves the card, and another one does not', async () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  let page;
  const Manager = corruptionManagerOn(hooks, heldTimers(), {
    API_BASE: '/api',
    fetch: async () => ({ ok: true, status: 200, json: async () => ({ running: false }) }),
    useSignalR: () => hub,
    ApiService: {
      getCachedCorruptionDetection: (...args) => page.held('cached')(...args),
      getFetchOptions: (options) => options ?? {}
    }
  });
  const drawOnce = () => draw(() => Manager({ authMode: 'authenticated', mockMode: false }));
  page = heldPage(drawOnce, unmount);
  const refreshKey = () =>
    elementsIn(page.drawOnce(), () => undefined).find(
      (element) => element.type?.name === 'CorruptionScanHistory'
    ).props.refreshKey;
  try {
    await page.settle();
    await page.answer([...page.reads], cachedCorruptionScan);
    const before = refreshKey();

    hub.deliver('CorruptionScanDeleted', { scanId: '99999999-2222-4333-8444-555555555555' });
    await page.settle();
    assert.equal(refreshKey(), before + 1, 'the history was not read again');
    assert.equal(page.reads.length, 0, 'the results of another scan were read again');

    hub.deliver('CorruptionScanDeleted', { scanId: cachedCorruptionScan.scanId });
    await page.settle();
    assert.equal(page.reads.length, 1, 'the deleted scan stayed on the card');
  } finally {
    page.unmount();
  }
});
