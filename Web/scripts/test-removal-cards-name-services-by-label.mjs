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
 * A removal card names its service the way every page does ("Wsus", "Epic Games"), never by the
 * service key the server sends ("wsus", "epicgames"): on the live card of a corruption removal from
 * its start to its end, on the card a reload recovers for a service or corruption removal, and in
 * the warning a bulk removal leaves when a service never started. Each event and row carries the
 * key exactly as the server sends it today.
 */

globalThis.removalCardTranslator = appTranslator;
const modules = await loadNotificationModules(
  moduleUrl('export default globalThis.removalCardTranslator;')
);
const { createRecoveryRunner, createRunStoreState, deriveNotifications } = modules;
const { formatServiceLabel } = await import(
  await compileTree('../src/utils/serviceDisplayName.ts')
);

const SERVICES = ['wsus', 'epicgames'];
const entry = (type) => modules.NOTIFICATION_REGISTRY.find((candidate) => candidate.type === type);

/** Every sentence a removal card shows for `service`, each with where it was drawn. */
const drawnFor = async (service) => {
  const drawn = [];
  const corruption = entry('corruption_removal');

  // Live corruption removal: start (CacheController.cs StartCorruptionRemoval's start context).
  for (const [stageKey, detectionMethod, bulk] of [
    ['signalr.corruptionRemove.starting', 'repeated_miss', false],
    ['signalr.corruptionRemove.startingStructural', 'structural', false],
    ['signalr.corruptionRemove.startingService', 'repeated_miss', true],
    ['signalr.corruptionRemove.startingStructuralService', 'structural', true]
  ]) {
    const context = {
      service,
      detectionMethod,
      ...(bulk ? { serviceIndex: 1, serviceCount: 2 } : {})
    };
    drawn.push([
      `live start ${stageKey}`,
      corruption.started.getMessage({
        service,
        operationId: 'live',
        stageKey,
        context,
        detectionMethod
      })
    ]);
  }

  // Live corruption removal: a relayed progress checkpoint, which names the service in its context.
  drawn.push([
    'live progress signalr.corruptionRemove.logsPartial',
    corruption.progress.getMessage({
      service,
      operationId: 'live',
      status: 'failed',
      stageKey: 'signalr.corruptionRemove.logsPartial',
      percentComplete: 90,
      context: { service, logLines: 3, permissionErrors: 1, detectionMethod: 'repeated_miss' },
      detectionMethod: 'repeated_miss'
    })
  ]);

  // Live corruption removal: its end (BuildRemovalContext, and the nothing-found ending).
  const removed = {
    service,
    files: 4,
    bytesFreed: 4096,
    count: 4,
    logLines: 3,
    downloads: 1,
    logEntries: 2,
    alreadyMissing: 0,
    healed: 0
  };
  for (const [stageKey, context] of [
    ['signalr.corruptionRemove.complete', removed],
    ['signalr.corruptionRemove.completeStructural', removed],
    ['signalr.corruptionRemove.noChunksFoundService', { service }]
  ]) {
    drawn.push([
      `live end ${stageKey}`,
      corruption.complete.getSuccessMessage({
        success: true,
        service,
        stageKey,
        operationId: 'live',
        context,
        detectionMethod: 'repeated_miss'
      })
    ]);
  }

  // Live service removal: its start and first progress (CacheController.cs RemoveServiceFromCache).
  const serviceRemoval = entry('service_removal');
  const byName = {
    serviceName: service,
    operationId: 'live',
    stageKey: 'signalr.serviceRemove.starting.byName',
    percentComplete: 0,
    context: { name: service }
  };
  drawn.push(['live service removal start', serviceRemoval.started.getMessage(byName)]);
  drawn.push(['live service removal progress', serviceRemoval.progress.getMessage(byName)]);

  // Live eviction removal of one service's records: its start (CacheReconciliationService.cs
  // StartScopedEvictionRemovalAsync), which names the service as the `key` of its scope.
  drawn.push([
    'live eviction removal start',
    entry('eviction_removal').started.getMessage({
      operationId: 'live',
      stageKey: 'signalr.evictionRemove.starting.service',
      context: { scope: 'Service', key: service }
    })
  ]);

  // A reload while a service removal, two corruption removals and an eviction removal run.
  const recover = createRecoveryRunner(async () => ({
    ok: true,
    status: 200,
    json: async () => ({
      isProcessing: true,
      serviceRemovals: [{ operationId: 'svc', serviceName: service }],
      corruptionRemovals: [
        { operationId: 'cor-miss', service, detectionMethod: 'repeated_miss' },
        { operationId: 'cor-structural', service, detectionMethod: 'structural' }
      ],
      evictionRemovals: [{ operationId: 'evict', scope: 'service', key: service }]
    })
  }));
  await recover(
    new Set(['service_removal', 'corruption_removal', 'eviction_removal']),
    (type, operationId, detail) => drawn.push([`recovered ${type} ${operationId}`, detail.message])
  );

  // The card of a cache file count kept in the background, whose target is the service's key.
  const counting = pushRun(
    modules,
    createRunStoreState(),
    operationRunRow(`count-${service}`, {
      operationType: 'cacheFileCount',
      status: 'running',
      message: 'signalr.cacheFileCount.running',
      target: service,
      targetKind: 'service',
      targetKey: service
    })
  );
  drawn.push(['cache file count', deriveNotifications(counting, [])[0]?.detailMessage]);

  // A bulk removal whose service never started leaves a warning on the last card.
  const state = pushRun(
    modules,
    createRunStoreState(),
    operationRunRow(`bulk-${service}`, {
      operationType: 'corruptionRemoval',
      name: 'Corruption Removal',
      status: 'completed',
      retained: true,
      warnings: [
        {
          stageKey: 'common.notifications.warnings.serviceNotStarted',
          context: { failedCount: 1, serviceCount: 2, service }
        }
      ]
    })
  );
  const card = deriveNotifications(state, []).find((shown) => shown.id === `bulk-${service}`);
  drawn.push(['bulk warning serviceNotStarted', card?.detailMessage]);

  // The same warning when two services never started (`services`, a list of keys).
  const several = pushRun(
    modules,
    createRunStoreState(),
    operationRunRow(`bulk-several-${service}`, {
      operationType: 'corruptionRemoval',
      name: 'Corruption Removal',
      status: 'completed',
      retained: true,
      warnings: [
        {
          stageKey: 'common.notifications.warnings.servicesNotStarted',
          context: { failedCount: 2, serviceCount: 3, services: [service, 'steam'] }
        }
      ]
    })
  );
  const severalCard = deriveNotifications(several, []).find(
    (shown) => shown.id === `bulk-several-${service}`
  );
  drawn.push(['bulk warning servicesNotStarted', severalCard?.detailMessage]);
  return drawn;
};

test('removal cards name a service by its label, never by its key', async () => {
  const wrong = [];
  for (const service of SERVICES) {
    const label = formatServiceLabel(service);
    assert.notEqual(label, service, `${service} has a label of its own`);
    const keyWord = new RegExp(`\\b${service}\\b`);
    for (const [where, text] of await drawnFor(service)) {
      if (!String(text).includes(label) || keyWord.test(String(text)))
        wrong.push(`${where}: "${text}" (expected "${label}")`);
    }
  }
  assert.deepEqual(wrong, [], `a removal card names the service by its key:\n${wrong.join('\n')}`);
});

test('a card names a game by its app id or its name exactly as sent', () => {
  assert.match(
    entry('eviction_removal').started.getMessage({
      operationId: 'live',
      stageKey: 'signalr.evictionRemove.starting.entity',
      context: { scope: 'Epic', key: 'fn9d1' }
    }),
    /'fn9d1'/
  );
  const counting = pushRun(
    modules,
    createRunStoreState(),
    operationRunRow('count-game', {
      operationType: 'cacheFileCount',
      status: 'running',
      message: 'signalr.cacheFileCount.running',
      target: 'osu!',
      targetKind: 'steam',
      targetKey: '607260'
    })
  );
  assert.equal(deriveNotifications(counting, [])[0].detailMessage, 'osu!');
});
