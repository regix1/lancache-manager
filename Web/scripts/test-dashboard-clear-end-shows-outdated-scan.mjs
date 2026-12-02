import assert from 'node:assert/strict';
import test from 'node:test';
import {
  NO_DETECTION,
  RANGES,
  mountDashboard,
  mountListingOneClient
} from './dashboard-provider.mjs';

/**
 * A clear that is canceled, force-stopped or fails can delete part of the cache before it ends, so
 * the server marks the saved Cache Size scan outdated before it sends the clear's Complete event.
 * The Cache Size card in Management and the Cache Files card on the Dashboard draw their "outdated"
 * badge from the dashboard batch's `cacheInfo.scanStale`. So the Complete event has to bring a new
 * batch for every way a clear ends, in the live range and in a historical one, while the clear's
 * repair still runs; otherwise both cards show the old figure as current for the whole repair.
 *
 * The shipped dashboard data provider runs here on a hook store that runs its effects. Its timers
 * are a list the test runs, and the repair never ends during a case.
 */

/**
 * Each way a clear ends that is not a success, as the server's Complete event spells it
 * (`Api/LancacheManager/Core/Services/Cache/CacheClearingService.cs` `BuildClearCompleteEvent`).
 * A force stop ends the run as canceled, so it sends the canceled event.
 */
const ENDINGS = {
  'canceled or force-stopped': {
    operationId: 'clear-all',
    success: false,
    canceled: true,
    status: 'canceled',
    stageKey: 'signalr.cacheClear.canceled',
    message: 'Cache clear canceled'
  },
  failed: {
    operationId: 'clear-all',
    success: false,
    canceled: false,
    status: 'failed',
    stageKey: 'signalr.cacheClear.error.fatal',
    message: 'signalr.cacheClear.error.fatal'
  }
};

test('a clear that ends without success brings the outdated Cache Size mark to the cards on its Complete event', async () => {
  const wrong = [];
  for (const range of Object.keys(RANGES)) {
    for (const [ending, message] of Object.entries(ENDINGS)) {
      const server = { scanStale: false };
      const dashboard = mountDashboard(range, server);
      dashboard.draw();
      await dashboard.settle();
      assert.equal(
        dashboard.cacheInfo()?.scanStale,
        false,
        `in the ${range} range the dashboard did not load the current scan before the clear, so this case proves nothing`
      );
      const loaded = dashboard.batches();

      // The run end marks the saved scan outdated, then the clear's Complete event arrives.
      server.scanStale = true;
      dashboard.fire('CacheClearingComplete', message);
      await dashboard.settle();

      const shown = dashboard.cacheInfo()?.scanStale;
      if (shown !== true)
        wrong.push(
          `${range} range, ${ending} clear: ${dashboard.batches() - loaded} batch(es) fetched after ` +
            `the Complete event, cacheInfo.scanStale is ${String(shown)}`
        );
    }
  }
  assert.deepEqual(
    wrong,
    [],
    'after a clear ended without success the server marked the Cache Size scan outdated, but the ' +
      'Cache Size and Cache Files cards were left showing the old figure as current while the ' +
      'repair ran:\n' +
      wrong.join('\n')
  );
});

/** A client whose downloads the operation deletes before it ends. */
const DELETED_CLIENT = {
  clientIp: '10.0.0.5',
  totalCacheHitBytes: 2048,
  totalCacheMissBytes: 0,
  totalBytes: 2048,
  cacheHitPercent: 100,
  totalDownloads: 1,
  lastActivityUtc: '2026-11-19T10:00:00Z'
};

/**
 * Each way an operation ends, as its Complete event spells it. A canceled eviction removal sends
 * `Success: false, Canceled: true` (`CacheReconciliationService.cs` `BuildTerminalEmit`).
 */
const OPERATION_ENDINGS = {
  succeeded: { success: true, canceled: false, status: 'completed' },
  'canceled or force-stopped': { success: false, canceled: true, status: 'canceled' },
  failed: { success: false, canceled: false, status: 'failed' }
};

const completeEvent = (name, ending) => ({
  operationId: `${name}-run`,
  ...OPERATION_ENDINGS[ending],
  stageKey: `signalr.${name}.${ending}`,
  processed: 0,
  evicted: 0,
  unEvicted: 0
});

/**
 * The orders in which the run's Complete event and the `DownloadsRefresh` its repair end sends can
 * reach the page, the operation's row deletes having committed before either.
 */
const ORDERS = {
  'the Complete event alone': ['complete'],
  'the Complete event, then the repair-end DownloadsRefresh': ['complete', 'downloadsRefresh'],
  'the repair-end DownloadsRefresh, then the Complete event': ['downloadsRefresh', 'complete']
};

/** Whether the dashboard shows the clients the server lists after `name` ends as `ending`. */
const clientsAfterEnding = async (name, range, ending, order) => {
  const server = { scanStale: false, clients: [DELETED_CLIENT] };
  const { dashboard, loaded } = await mountListingOneClient(range, server, name);

  server.clients = [];
  for (const step of order) {
    if (step === 'complete') dashboard.fire(name, completeEvent(name, ending));
    else dashboard.fire('DownloadsRefresh');
    await dashboard.settle();
  }
  return { refreshed: dashboard.clientStats().length === 0, fetched: dashboard.batches() - loaded };
};

test('an operation that ends without success refreshes the dashboard wherever its successful ending does', async () => {
  // The members are the Complete events the shipped provider subscribes to once it is drawn.
  const subscribed = mountDashboard('live', { scanStale: false });
  subscribed.draw();
  const members = subscribed.events().filter((name) => name.endsWith('Complete'));
  assert.ok(
    members.includes('EvictionRemovalComplete') && members.includes('EvictionScanComplete'),
    `the dashboard subscribed to no eviction Complete event, so this rule checks nothing: ${members.join(', ')}`
  );

  const held = [];
  const wrong = [];
  for (const name of members) {
    for (const range of Object.keys(RANGES)) {
      const { refreshed } = await clientsAfterEnding(
        name,
        range,
        'succeeded',
        ORDERS['the Complete event alone']
      );
      if (!refreshed) continue;
      held.push(`${name} (${range})`);
      for (const ending of ['canceled or force-stopped', 'failed']) {
        for (const [orderName, order] of Object.entries(ORDERS)) {
          const after = await clientsAfterEnding(name, range, ending, order);
          if (!after.refreshed)
            wrong.push(
              `${name}, ${range} range, ${ending}, ${orderName}: ${after.fetched} batch(es) fetched, ` +
                `the dashboard still lists client ${DELETED_CLIENT.clientIp}`
            );
        }
      }
    }
  }
  assert.ok(
    held.some((member) => member.endsWith('(24h)')),
    `no Complete event refreshed a 24h dashboard on success, so the rule held no member there: ${held.join(', ')}`
  );
  assert.deepEqual(
    wrong,
    [],
    'an operation ended without success after it had deleted downloads, and the dashboard kept ' +
      "showing the deleted downloads' client where a successful ending refreshes it:\n" +
      wrong.join('\n')
  );
});

/** A game the server's detection lists, which a Clear all does not change. */
const DETECTED = {
  ...NO_DETECTION,
  hasCachedResults: true,
  games: [
    {
      steam_app_id: 570,
      game_name: 'Dota 2',
      cache_files_found: 12,
      total_size_bytes: 4096,
      service: 'steam'
    }
  ],
  games_on_disk_bytes: 4096,
  games_on_disk_count: 1
};

/**
 * A Clear all that cleared some datasources and failed on another: the run completes as a success
 * and publishes no completion record, so the server sends its default completed event
 * (`CacheClearingService.cs` `BuildClearCompleteEvent`).
 */
const PARTLY_CLEARED = {
  operationId: 'clear-all',
  success: true,
  status: 'completed',
  message: 'Cache clear completed',
  canceled: false,
  filesDeleted: 0,
  directoriesProcessed: 0,
  bytesDeleted: 0,
  datasourcesCleared: 0,
  duration: null,
  error: null,
  stageKey: 'signalr.cacheClear.completed',
  context: null
};

test('a Clear all that failed on one datasource keeps the game list on the dashboard and still brings the outdated mark', async () => {
  const wrong = [];
  for (const range of Object.keys(RANGES)) {
    const server = { scanStale: false, detection: DETECTED };
    const dashboard = mountDashboard(range, server);
    dashboard.draw();
    await dashboard.settle();
    assert.equal(
      dashboard.frames().at(-1).gameDetectionData?.games.length,
      1,
      `in the ${range} range the dashboard did not load the game list before the clear, so this case proves nothing`
    );
    const before = dashboard.frames().length;
    const loaded = dashboard.batches();

    // The clear deleted files, so the run end marks the scan outdated; the detection is unchanged.
    server.scanStale = true;
    dashboard.fire('CacheClearingComplete', PARTLY_CLEARED);
    dashboard.draw();
    await dashboard.settle();

    const blank = dashboard
      .frames()
      .slice(before)
      .filter((frame) => frame.gameDetectionData?.games.length !== 1).length;
    if (blank > 0)
      wrong.push(`${range} range: ${blank} frame(s) after the Complete event drew no game`);
    if (dashboard.cacheInfo()?.scanStale !== true)
      wrong.push(
        `${range} range: ${dashboard.batches() - loaded} batch(es) fetched after the Complete ` +
          `event, cacheInfo.scanStale is ${String(dashboard.cacheInfo()?.scanStale)}`
      );
  }
  assert.deepEqual(
    wrong,
    [],
    'after a Clear all that cleared some datasources and failed on another, whose clear did not ' +
      "change the server's game detection, the dashboard's game list went blank before its " +
      'refetch put it back, or the refetch never came:\n' +
      wrong.join('\n')
  );
});
