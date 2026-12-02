import assert from 'node:assert/strict';
import test from 'node:test';
import { RANGES, mountListingOneClient } from './dashboard-provider.mjs';
import { finishReset } from './reset-readers.mjs';

/**
 * A database reset that clears Downloads deletes every client's downloads, then the dashboard reads
 * its batch again. When a section of that batch fails (its sub-query answers null), the dashboard
 * keeps the section's previous figures only while they still describe the same data; after the
 * reset they describe deleted rows, so the section is drawn empty instead.
 */

/** A client the dashboard lists before the reset deletes its downloads. */
const CLIENT = {
  clientIp: '10.0.0.7',
  totalCacheHitBytes: 4096,
  totalCacheMissBytes: 1024,
  totalBytes: 5120,
  cacheHitPercent: 80,
  totalDownloads: 3,
  lastActivityUtc: '2026-11-19T12:00:00Z'
};

/** The progress report the reset sends once it deleted the downloads (`DatabaseService.cs`). */
const clearedDownloads = {
  operationId: '7d4e2b1a-0c3f-4a8e-9b6d-5f1e2a3c4b5d',
  isProcessing: true,
  percentComplete: 40,
  status: 'running',
  stageKey: 'signalr.dbReset.clearedDownloads',
  message: 'Cleared downloads (3 rows)',
  context: { count: 3 }
};

test('a reset that cleared Downloads never leaves the deleted rows behind a failed section', async () => {
  const wrong = [];
  for (const range of Object.keys(RANGES)) {
    const server = { scanStale: false, clients: [CLIENT] };
    const { dashboard, loaded } = await mountListingOneClient(range, server, 'the reset');

    // The reset deletes the downloads; the clients sub-query of the next batch fails.
    server.clients = null;
    dashboard.fire('DatabaseResetProgress', clearedDownloads);
    finishReset({ deliver: dashboard.fire });
    await dashboard.settle();

    const listed = dashboard.clientStats().map((client) => client.clientIp);
    if (listed.includes(CLIENT.clientIp))
      wrong.push(
        `${range} range: ${dashboard.batches() - loaded} batch(es) fetched after the reset, the ` +
          `dashboard still lists client ${CLIENT.clientIp}`
      );
  }
  assert.deepEqual(
    wrong,
    [],
    'a reset deleted every download, and the dashboard kept drawing the deleted rows as the ' +
      "failed section's previous figures:\n" +
      wrong.join('\n')
  );
});
