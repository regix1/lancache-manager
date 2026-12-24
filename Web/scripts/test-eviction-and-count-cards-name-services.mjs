import assert from 'node:assert/strict';
import test from 'node:test';
import {
  appTranslator,
  compileTree,
  loadNotificationModules,
  moduleUrl,
  operationRunRow,
  pushRun
} from './transpile-module.mjs';

/**
 * Eviction removals for a single service (live start and after reload) and background cache file
 * count cards for a service must show the service label ("Wsus", "Epic Games", "Xbox"), never the
 * raw service key sent by the server ("wsus", "epicgames", "xboxlive"). Game file counts keep
 * their game name unchanged.
 */

globalThis.evictionCountTranslator = appTranslator;
const modules = await loadNotificationModules(
  moduleUrl('export default globalThis.evictionCountTranslator;')
);
const { createRecoveryRunner, createRunStoreState, deriveNotifications } = modules;
const { formatServiceLabel } = await import(
  await compileTree('../src/utils/serviceDisplayName.ts')
);

const SERVICES = ['wsus', 'epicgames', 'xboxlive'];
const entry = (type) => modules.NOTIFICATION_REGISTRY.find((candidate) => candidate.type === type);

const drawnFor = async (service) => {
  const drawn = [];
  const eviction = entry('eviction_removal');
  assert.ok(eviction, 'eviction_removal missing from NOTIFICATION_REGISTRY');

  // Live eviction removal start (CacheReconciliationService.cs sends scope "Service" and the raw key).
  drawn.push([
    'live eviction_removal start',
    eviction.started.getMessage({
      operationId: `ev-live-${service}`,
      stageKey: 'signalr.evictionRemove.starting.service',
      context: { scope: 'Service', key: service }
    })
  ]);

  // Reload recovery for an active service-scoped eviction removal (EvictionRemovalInfo).
  let recoveredCount = 0;
  const recover = createRecoveryRunner(async () => ({
    ok: true,
    status: 200,
    json: async () => ({
      isProcessing: true,
      evictionRemovals: [{ operationId: `ev-rec-${service}`, scope: 'service', key: service }]
    })
  }));
  await recover(new Set(['eviction_removal']), (type, operationId, detail) => {
    recoveredCount += 1;
    drawn.push([`recovered ${type} ${operationId}`, detail.message]);
  });
  assert.equal(recoveredCount, 1, `expected one recovered eviction_removal card for ${service}`);

  // Background cache file count row for a service (CacheController.cs sets entityKind "service").
  const state = pushRun(
    modules,
    createRunStoreState(),
    operationRunRow(`count-${service}`, {
      operationType: 'cacheFileCount',
      name: `Cache file count: ${service}`,
      status: 'running',
      target: service,
      targetKind: 'service',
      targetKey: service
    })
  );
  const card = deriveNotifications(state, []).find((shown) => shown.id === `count-${service}`);
  drawn.push(['background cache_file_count detailMessage', card?.detailMessage]);

  return drawn;
};

test('service eviction removal cards and service file count cards show the service label', async () => {
  const wrong = [];
  for (const service of SERVICES) {
    const label = formatServiceLabel(service);
    assert.notEqual(label, service, `${service} has a label of its own`);
    const keyWord = new RegExp(`\\b${service}\\b`);
    for (const [where, text] of await drawnFor(service)) {
      if (!String(text).includes(label) || keyWord.test(String(text))) {
        wrong.push(`${where}: "${text}" (expected "${label}")`);
      }
    }
  }

  // A game file count keeps its game name untouched.
  const gameState = pushRun(
    modules,
    createRunStoreState(),
    operationRunRow('count-game', {
      operationType: 'cacheFileCount',
      name: 'Cache file count: Counter-Strike 2',
      status: 'running',
      target: 'Counter-Strike 2',
      targetKind: 'steam',
      targetKey: '730'
    })
  );
  const gameCard = deriveNotifications(gameState, []).find((shown) => shown.id === 'count-game');
  if (gameCard?.detailMessage !== 'Counter-Strike 2') {
    wrong.push(
      `steam cache_file_count detailMessage: "${gameCard?.detailMessage}" (expected "Counter-Strike 2")`
    );
  }

  assert.deepEqual(wrong, [], `raw service key shown on notification card:\n${wrong.join('\n')}`);
});

test('a service eviction removal reads the same live and after a reload, in the reader language', async () => {
  try {
    for (const [language, sentence] of [
      ['en', 'Removing evicted records for Wsus...'],
      ['zh', '正在移除 Wsus 的已淘汰记录...']
    ]) {
      await appTranslator.changeLanguage(language);
      const [live, recovered] = await drawnFor('wsus');
      assert.equal(live[1], sentence, `${language} live card`);
      assert.equal(recovered[1], sentence, `${language} card after a reload`);
    }
  } finally {
    await appTranslator.changeLanguage('en');
  }
});
