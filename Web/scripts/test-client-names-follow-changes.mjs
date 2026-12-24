import assert from 'node:assert/strict';
import test from 'node:test';
import { DESK_IP, guestServer, shows, switchPush } from './downloads-page.mjs';
import { dashboardBatch, eventNameOf, readApi } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// The Dashboard's Top Clients table and the Clients page draw the client names the server put in the
// dashboard batch. Opens each of them in the built app (run `npm run build` first) as a guest, on the
// live range and on a past one, then sends every event the server sends after a change to those names
// and expects the open page to draw the new name, or the address when the names were hidden. Runs
// only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const FIRST_NAME = 'uitest-first-name';

/** The one client of the batch, drawn as `displayName` or, when that is null, by its address. */
const batchNaming = (displayName) => ({
  ...dashboardBatch(),
  clients: [
    {
      clientIp: DESK_IP,
      displayName,
      isGrouped: false,
      totalCacheHitBytes: 3072,
      totalCacheMissBytes: 1024,
      totalBytes: 4096,
      cacheHitPercent: 75,
      totalDownloads: 1,
      averageBytesPerSecond: 100,
      lastActivityUtc: new Date().toISOString()
    }
  ]
});

/** Every client event for which the server expires its dashboard batches, by its wire name. */
const clientEvents = [
  ...new Set(
    readApi('Infrastructure/Services/SignalRNotificationService.cs').match(
      /SignalREvents\.Client\w+/g
    )
  )
].map(eventNameOf);

/** Each change to the names: the event it sends, its argument, and the name drawn after it. */
const changes = [
  ...clientEvents.map((event) => ({
    event,
    argument: event === 'ClientHostnamesChanged' ? null : { id: 1 },
    name: `uitest-after-${event}`
  })),
  { event: 'DefaultGuestPreferencesChanged', argument: switchPush(false), name: null }
];

test(
  'an open Dashboard or Clients page draws the new client names after every change to them',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      assert.ok(
        clientEvents.includes('ClientHostnamesChanged'),
        `the server expires its batches for ${clientEvents.join(', ')}`
      );
      const stale = [];
      for (const tab of ['dashboard', 'clients']) {
        for (const range of ['live', '24h']) {
          const state = guestServer(true);
          state.batch = batchNaming(FIRST_NAME);
          const { context, page, hub } = await openTab(browser, {
            width: 1440,
            language: 'en',
            stored: { lancache_time_range: range },
            route: state.route,
            tab,
            shown: `main :text-is("${FIRST_NAME}")`
          });
          try {
            await hub.handshakesReach(1);
            for (const { event, argument, name } of changes) {
              if (event === 'DefaultGuestPreferencesChanged') state.nicknames = argument.value;
              state.batch = batchNaming(name);
              hub.send(event, argument);
              if (!(await shows(page, name ?? DESK_IP, 'visible'))) {
                stale.push(`${tab}, ${range}: still draws the old client name after ${event}`);
              }
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(stale, []);
    })
);
