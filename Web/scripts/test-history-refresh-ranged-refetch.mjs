import assert from 'node:assert/strict';
import test from 'node:test';
import {
  adminAnswers,
  dashboardBatch,
  emptyRows,
  requestLog,
  serverSends
} from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, server, withBrowser } from './transpile-module.mjs';

// Reset evictions, an orphaned-downloads removal, the Battle.net, Epic and Xbox naming passes and
// an event date edit change download rows of any age, so a page open on a bounded range (24h here)
// shows the change too. Opens the built app (run `npm run build` first) on the Downloads page at 24h with every API
// answer faked, sends what each of those server paths sends over the live connection, and checks
// that both the dashboard batch and the Downloads rows are asked for again. The messages are read
// from the server's own source for each path, so the test follows whatever that path sends. While a
// dashboard request is still unanswered a new one starts only when it is forced, so every batch
// request after the first is left unanswered. A live log pass is the control: on 24h it must not
// refetch. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const senders = [
  ['Reset evictions', 'Controllers/Dashboard/StatsController.cs', 'ResetEvictionsAsync'],
  [
    'an orphaned-downloads removal',
    'Controllers/Dashboard/StatsController.cs',
    'RemoveOrphanedDownloadsAsync'
  ],
  [
    'the Battle.net naming pass',
    'Core/Services/BattleNet/BattleNetMappingService.cs',
    'ResolveDownloadsAsync'
  ],
  [
    'the Epic naming pass',
    'Core/Services/EpicMapping/EpicMappingService.Mapping.cs',
    'ResolveDownloadsAsync'
  ],
  ['the Xbox naming pass', 'Core/Services/Xbox/XboxMappingService.cs', 'ResolveDownloadsAsync'],
  ['an event date edit', 'Controllers/Downloads/EventsController.cs', 'OnUpdatedAsync']
].map(([name, file, method]) => ({ name, messages: serverSends(file, method) }));

const livePass = {
  name: 'a live log pass that saved entries',
  messages: serverSends(
    'Infrastructure/Services/Rust/RustLogProcessorService.cs',
    'NotifyCommittedDownloadsAsync'
  )
};

// Longer than every debounce between a completion and its refetch (the dashboard's forced refresh
// waits one second), by a wide margin.
const REFETCH_WAIT_MS = 6000;

test(
  'a 24h dashboard and Downloads page refetch, forced, after every server path that changes rows of any age and an event date edit',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    for (const sender of senders) {
      assert.ok(sender.messages.length > 0, `${sender.name} sends nothing, so it proves nothing`);
    }
    assert.ok(livePass.messages.length > 0, 'the live log pass sends nothing');

    await withBrowser(async (browser) => {
      const { asked, arrived, askedBeyond, untilQuiet } = requestLog(['batch', 'rows']);
      const answer = server(adminAnswers);
      const { context, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: '24h' },
        route: async (route) => {
          const url = route.request().url();
          if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
            arrived('batch', url);
            // The first batch is answered so the page draws; every later one is left unanswered,
            // so the next only starts if it is forced past the request still running.
            if (asked.batch.length === 1) await route.fulfill({ json: dashboardBatch() });
          } else if (url.startsWith(`${builtAppOrigin}/api/downloads/retro`)) {
            arrived('rows', url);
            await route.fulfill({ json: emptyRows(url) });
          } else {
            await answer(route);
          }
        },
        tab: 'downloads',
        shown: () => askedBeyond('rows', 0, 500)
      });
      await hub.handshakesReach(1);
      assert.ok(asked.rows.length > 0, 'the Downloads page never asked for its rows');
      assert.ok(
        new URL(asked.batch[0]).searchParams.has('startTime'),
        `the dashboard asked for ${asked.batch[0]}, not a 24h window, so this case proves nothing`
      );
      // Startup requests end before the first message, so each count below belongs to one message.
      await untilQuiet();

      const problems = [];
      const send = (messages) => {
        for (const [eventName, json] of messages) hub.send(eventName, json);
      };

      const liveAgain = Promise.all([
        askedBeyond('batch', asked.batch.length, 2500),
        askedBeyond('rows', asked.rows.length, 2500)
      ]);
      send(livePass.messages);
      const [liveBatch, liveRows] = await liveAgain;
      if (liveBatch || liveRows) {
        problems.push(
          `${livePass.name} made the 24h page refetch (dashboard ${liveBatch}, rows ${liveRows}), ` +
            'which the live ingest must never do off Live'
        );
      }
      await untilQuiet();

      for (const sender of senders) {
        const batchBefore = asked.batch.length;
        const rowsBefore = asked.rows.length;
        const batchAgain = askedBeyond('batch', batchBefore, REFETCH_WAIT_MS);
        const rowsAgain = askedBeyond('rows', rowsBefore, REFETCH_WAIT_MS);
        send(sender.messages);
        const missed = [];
        if (!(await batchAgain)) missed.push('the dashboard batch');
        if (!(await rowsAgain)) missed.push('the Downloads rows');
        if (missed.length > 0) {
          problems.push(
            `after ${sender.name} (sent ${sender.messages.map(([name]) => name).join(', ')}), ` +
              `the page open on 24h never asked for ${missed.join(' or ')} again, so it keeps ` +
              'showing the rows as they were before'
          );
        }
      }

      await context.close();
      assert.deepEqual(problems, [], problems.join('\n'));
    });
  }
);
