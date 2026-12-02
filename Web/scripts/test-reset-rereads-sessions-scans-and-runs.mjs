import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { failReset, finishReset, rereadsAfter } from './reset-readers.mjs';

/**
 * A database reset run from another window or tab deletes rows that an open Management page is
 * showing. The page has to read its list again when the reset finishes, and when it fails after
 * naming the page's table (its delete can still have committed), or the deleted rows stay on screen
 * until a reload. A failed reset of other tables leaves the page alone.
 *
 * Each screen is driven the way the screens of `test-failed-reset-drops-deleted-rows.mjs` are: its
 * subscribing effects are lifted out of the source and sent the reset's events, and the test reads
 * which of the calls that read its lists from the server ran. An event the screen already reads
 * again on must reach one of them first, so the check can see a reread at all.
 */

/**
 * Which of a screen's lists stay on screen after a finished reset, and after a failed one naming
 * the list's table, and whether a failed reset of other tables read anything.
 *
 * @param {object} screen `reader`, `file`, `values`, `rereadsOn` (an event it already reads again
 *   on), `lists` (each `shows`, its `rereads` and the `tables` a failed reset of it names: the keys
 *   `ResolveResetTables` in `DatabaseService.cs` leaves, which the failed report carries) and
 *   `elsewhere`.
 * @returns {Promise<string[]>} One line per list a reset leaves stale, or per needless read.
 */
const staleAfterReset = async ({ reader, file, values, rereadsOn, lists, elsewhere }) => {
  const rereads = lists.flatMap((list) => list.rereads);
  const screen = { file, values, rereads };
  const known = await rereadsAfter(screen, (socket) => socket.deliver(...rereadsOn));
  assert.ok(
    known.asked.length > 0,
    `${reader}: ${rereadsOn[0]} reached none of ${rereads.join(', ')}; threw: ${known.threw.join(' | ')}`
  );

  const stale = [];
  const finished = await rereadsAfter(screen, finishReset);
  for (const list of lists) {
    const reads = (seen) => list.rereads.some((name) => seen.asked.includes(name));
    if (!reads(finished))
      stale.push(
        `${reader} keeps showing the ${list.shows} a finished reset deleted: nothing reads them again`
      );
    const failed = await rereadsAfter(screen, (socket) => failReset(socket, list.tables));
    if (!reads(failed))
      stale.push(
        `${reader} keeps showing the ${list.shows} after a failed reset of ` +
          `${list.tables.join(' + ')}, whose delete can have committed: nothing reads them again`
      );
  }
  const other = await rereadsAfter(screen, (socket) => failReset(socket, elsewhere));
  if (other.asked.length > 0)
    stale.push(
      `${reader} read again (${other.asked.join(', ')}) after a failed reset of ` +
        `${elsewhere.join(', ')}, which holds none of its rows`
    );
  return stale;
};

test('an open Prefill Sessions page reads its sessions and bans again after a reset', async () => {
  const stale = await quietConsole(() =>
    staleAfterReset({
      reader: 'Management > Prefill Sessions',
      file: 'src/components/features/management/sections/PrefillSessionsSection.tsx',
      values: { mockMode: false },
      rereadsOn: ['DaemonSessionTerminated', { sessionId: 'session-a' }],
      lists: [
        { shows: 'session history', rereads: ['loadSessions'], tables: ['PrefillSessions'] },
        { shows: 'bans', rereads: ['loadBans'], tables: ['BannedPrefillUsers'] }
      ],
      elsewhere: ['Events']
    })
  );
  assert.deepEqual(stale, [], 'the Prefill Sessions page follows a database reset');
});

test('an open Corruption card reads its scan results again after a reset', async () => {
  const stale = await quietConsole(() =>
    staleAfterReset({
      reader: 'Management > Storage > Corruption',
      file: 'src/components/features/management/cache/CorruptionManager.tsx',
      values: { mockMode: false, detectionMethod: 'repeated_miss' },
      rereadsOn: ['CorruptionDetectionComplete', { detectionMethod: 'repeated_miss' }],
      lists: [
        {
          shows: 'scan results',
          // The cached-results read, its start mark, or emptying the shown results.
          rereads: ['loadCachedData', 'beginLoad', 'clearLoadedResults', 'resyncSnapshot'],
          // A corruption pick always resolves to both tables (`DatabaseService.ResolveResetTables`).
          tables: ['CachedCorruptionDetections', 'CachedCorruptionScans']
        }
      ],
      elsewhere: ['Events']
    })
  );
  assert.deepEqual(stale, [], 'the Corruption card follows a database reset');
});

test('an open Schedules history reads its runs again after a reset', async () => {
  const stale = await quietConsole(() =>
    staleAfterReset({
      reader: 'Management > Schedules history',
      file: 'src/components/features/management/schedules/ScheduleHistory.tsx',
      values: {},
      rereadsOn: ['SchedulesUpdated', []],
      lists: [{ shows: 'runs', rereads: ['fetchHistory'], tables: ['ScheduleExecutions'] }],
      elsewhere: ['Events']
    })
  );
  assert.deepEqual(stale, [], 'the Schedules history follows a database reset');
});
