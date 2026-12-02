import assert from 'node:assert/strict';
import test from 'node:test';
import { RANGES, mountListingOneClient } from './dashboard-provider.mjs';

/**
 * A removal's Complete event makes the dashboard read its batch again after a one second debounce.
 * When a section of that batch fails (its sub-query answers null), the dashboard keeps the
 * section's previous figures only while they still describe the same data. After an operation
 * that deleted download rows they describe deleted rows, so the section is drawn empty. After an
 * event that deletes no rows, the failed section keeps its previous figures.
 */

/** A client the dashboard lists before the operation deletes its downloads. */
const CLIENT = {
  clientIp: '10.0.0.9',
  totalCacheHitBytes: 4096,
  totalCacheMissBytes: 1024,
  totalBytes: 5120,
  cacheHitPercent: 80,
  totalDownloads: 3,
  lastActivityUtc: '2026-11-19T12:00:00Z'
};

/** The Complete events of operations that delete download rows. */
const DELETING_EVENTS = [
  'EvictionRemovalComplete',
  'CorruptionRemovalComplete',
  'ServiceRemovalComplete',
  'GameRemovalComplete',
  'DownloadHistoryMergeComplete',
  'DownloadHistoryChanged'
];

/** Whether the dashboard still lists the client after `eventName` when its clients read fails. */
const listedAfterFailedRead = async (eventName, range) => {
  const server = { scanStale: false, clients: [CLIENT] };
  const { dashboard, loaded } = await mountListingOneClient(range, server, eventName);

  server.clients = null;
  dashboard.fire(eventName);
  await dashboard.settle();

  const fetched = dashboard.batches() - loaded;
  assert.ok(
    fetched > 0,
    `in the ${range} range ${eventName} fetched no batch, so this case proves nothing`
  );
  return dashboard.clientStats().some((client) => client.clientIp === CLIENT.clientIp);
};

test('an operation that deleted downloads never leaves the deleted rows behind a failed section', async () => {
  const wrong = [];
  for (const eventName of DELETING_EVENTS) {
    for (const range of Object.keys(RANGES)) {
      if (await listedAfterFailedRead(eventName, range))
        wrong.push(
          `${eventName}, ${range} range: the dashboard still lists client ${CLIENT.clientIp}`
        );
    }
  }
  assert.deepEqual(
    wrong,
    [],
    'an operation deleted downloads, and the dashboard kept drawing the deleted rows as the ' +
      "failed section's previous figures:\n" +
      wrong.join('\n')
  );
});

test('an event that deletes no rows keeps the previous figures of a failed section', async () => {
  const wrong = [];
  for (const range of Object.keys(RANGES)) {
    if (!(await listedAfterFailedRead('EventUpdated', range)))
      wrong.push(`${range} range: the dashboard dropped client ${CLIENT.clientIp}`);
  }
  assert.deepEqual(
    wrong,
    [],
    'an event date edit deleted no downloads, and the dashboard dropped the previous figures of ' +
      'the failed section:\n' +
      wrong.join('\n')
  );
});
