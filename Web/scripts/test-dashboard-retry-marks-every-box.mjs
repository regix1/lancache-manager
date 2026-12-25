import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { mountDashboard } from './dashboard-provider.mjs';

/**
 * Every failed card of the dashboard stands on one batch read, so one Retry marks them all busy
 * through the provider's `batchRetrying`. It goes up only for a Retry, never for a read nobody
 * asked for, and comes down with the read that settles the dashboard, however that read ends. Runs
 * the whole shipped provider.
 */

const RANGE = '24h';
const FINISHED_SCAN = { success: true };

/** A dashboard whose first batch was refused, with the next one held until `answer` runs. */
const failedDashboard = async () => {
  const server = { scanStale: false, refused: true };
  const dashboard = mountDashboard(RANGE, server);
  dashboard.draw();
  await dashboard.settle();
  assert.equal(dashboard.value().error, 'HTTP 503');
  const read = Promise.withResolvers();
  server.held = read.promise;
  return { server, dashboard, answer: read.resolve };
};

/** Presses Retry and draws the answer to the press, before any read ends. */
const pressRetry = (dashboard) => {
  const sent = dashboard.batches();
  void dashboard.value().retryBatch();
  dashboard.draw();
  assert.equal(dashboard.batches(), sent + 1, 'Retry sent no read');
  assert.equal(dashboard.value().batchRetrying, true, 'the boxes look idle right after the press');
};

const ENDINGS = {
  'the read answers': ({ answer }) => answer(),
  'the read fails': ({ answer }) => answer(),
  'the read runs into its time limit': ({ dashboard }) => dashboard.reachTimeLimit(),
  'the person is signed out': ({ dashboard }) => dashboard.signOut()
};

for (const [ending, end] of Object.entries(ENDINGS)) {
  test(`Retry marks the boxes busy until ${ending}`, () =>
    quietConsole(async () => {
      const page = await failedDashboard();
      page.server.refused = ending === 'the read fails';
      pressRetry(page.dashboard);
      await page.dashboard.settle();
      assert.equal(page.dashboard.value().batchRetrying, true, 'the boxes look idle too early');

      end(page);
      await page.dashboard.settle();
      assert.equal(page.dashboard.value().batchRetrying, false, 'the boxes stay busy for good');
    }));
}

test('a read that replaces the one of a Retry keeps the boxes busy until it answers', () =>
  quietConsole(async () => {
    const { server, dashboard } = await failedDashboard();
    pressRetry(dashboard);

    const newest = Promise.withResolvers();
    server.held = newest.promise;
    const sent = dashboard.batches();
    dashboard.fire('GameDetectionComplete', FINISHED_SCAN);
    assert.equal(dashboard.batches(), sent + 1, 'the finished scan sent no read');
    await dashboard.settle();
    assert.equal(dashboard.value().batchRetrying, true, 'the aborted read freed the boxes');

    newest.resolve();
    await dashboard.settle();
    assert.equal(dashboard.value().batchRetrying, false, 'the boxes stay busy for good');
  }));

const UNASKED = {
  'a finished scan': (dashboard) => dashboard.fire('GameDetectionComplete', FINISHED_SCAN),
  'a finished import': (dashboard) => dashboard.fire('LogProcessingComplete', { success: true }),
  'a reconnect': (dashboard) => dashboard.reconnect(),
  'a filter change': (dashboard) =>
    dashboard.value().setDownloadFilters({ service: 'steam', client: 'all' }),
  'the refresh after a removal': (dashboard) => void dashboard.value().refreshData(true)
};

for (const [cause, start] of Object.entries(UNASKED)) {
  test(`${cause} leaves the boxes alone`, () =>
    quietConsole(async () => {
      const { dashboard, answer } = await failedDashboard();
      const sent = dashboard.batches();
      const drawn = dashboard.frames().length;
      start(dashboard);
      await dashboard.settle();
      assert.equal(dashboard.batches(), sent + 1, `${cause} sent no read`);
      answer();
      await dashboard.settle();
      const since = dashboard.frames().slice(drawn);
      assert.ok(
        since.every((value) => value.batchRetrying === false),
        `${cause} marked the boxes busy`
      );
    }));
}
