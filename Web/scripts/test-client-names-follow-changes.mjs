import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, mount, quietConsole, reconnectHub, turns } from './component-hooks.mjs';
import { inert } from './component-tree.mjs';
import { mountListingOneClient, RANGES } from './dashboard-provider.mjs';
import { DESK_IP, guestServer, shows, switchPush } from './downloads-page.mjs';
import { dashboardBatch, eventNameOf, readApi } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { builtAppOrigin, withBrowser } from './transpile-module.mjs';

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
          let refused = false;
          const { context, page, hub } = await openTab(browser, {
            width: 1440,
            language: 'en',
            stored: { lancache_time_range: range },
            route: (route) =>
              refused && route.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)
                ? route.fulfill({ status: 503, json: {} })
                : state.route(route),
            tab,
            // The Dashboard stays drawn while the Clients page loads, and it lists the name too.
            shown: `${tab === 'clients' ? '.clients-grid' : 'main'} :text-is("${FIRST_NAME}")`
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
            state.batch = batchNaming(FIRST_NAME);
            hub.send('ClientHostnamesChanged', null);
            assert.ok(await shows(page, FIRST_NAME, 'visible'), 'the name is back on the page');
            refused = true;
            hub.send('ClientHostnamesChanged', null);
            if (!(await shows(page, FIRST_NAME, 'hidden'))) {
              stale.push(`${tab}, ${range}: keeps the client name after a failed read`);
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(stale, []);
    })
);

/** What a dashboard holds that can carry a client's name. */
const namedRows = () => {
  const named = { clientIp: DESK_IP, displayName: FIRST_NAME };
  return {
    scanStale: false,
    clients: [named],
    clientOptions: [FIRST_NAME],
    recentDownloads: { groups: [named], rows: [named] }
  };
};

const NAMED_SLICES = ['clientStats', 'clientOptions', 'latestDownloads', 'downloadGroups'];

/** What can reach an open dashboard, each ending in a batch read that fails. */
const FAILED_READS = {
  'a change of the host names': (dashboard) => dashboard.fire('ClientHostnamesChanged', null),
  'nicknames hidden from guests': (dashboard) =>
    dashboard.fire('DefaultGuestPreferencesChanged', switchPush(false)),
  'a reconnect': (dashboard) => dashboard.reconnect(),
  'nicknames shown to guests': (dashboard) =>
    dashboard.fire('DefaultGuestPreferencesChanged', switchPush(true)),
  'an event date edit': (dashboard) => dashboard.fire('EventUpdated')
};
const TAKES_NAMES = new Set([
  'a change of the host names',
  'nicknames hidden from guests',
  'a reconnect'
]);

test('after names may have been taken from a guest, a failed dashboard read keeps no row, and any other keeps all', async () => {
  const wrong = [];
  for (const range of Object.keys(RANGES)) {
    for (const authMode of ['guest', 'authenticated']) {
      for (const [reason, happen] of Object.entries(FAILED_READS)) {
        for (const olderRead of [false, true]) {
          const server = namedRows();
          const { dashboard, loaded } = await mountListingOneClient(
            range,
            server,
            reason,
            authMode
          );
          let answer = () => undefined;
          if (olderRead) {
            // A read that was sent before the change and answers, names included, after it.
            server.held = new Promise((resolve) => (answer = resolve));
            dashboard.fire('EventUpdated');
            await dashboard.settle();
            assert.equal(dashboard.batches(), loaded + 1, 'the older read is out');
            server.held = undefined;
          }
          server.refused = true;
          happen(dashboard);
          answer();
          await turns(3);
          await quietConsole(() => dashboard.settle());

          const kept = NAMED_SLICES.filter((slice) => dashboard.value()[slice].length > 0);
          const expected = authMode === 'guest' && TAKES_NAMES.has(reason) ? [] : NAMED_SLICES;
          if (kept.join() !== expected.join())
            wrong.push(
              `${range}, ${authMode}, ${reason}${olderRead ? ', older read last' : ''}: keeps [${kept}]`
            );
        }
      }
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});

test('a failed host name read after a change leaves a guest no name, and an account its names', async () => {
  const wrong = [];
  for (const [authMode, expected] of [
    ['guest', null],
    ['authenticated', FIRST_NAME]
  ]) {
    for (const reason of ['ClientHostnamesChanged', 'a reconnect']) {
      const socket = eventHub();
      let refused = false;
      const { draw, unmount } = mount(
        'src/contexts/ClientHostnameContext.tsx',
        'ClientHostnameProvider',
        {
          useAuth: () => ({ authMode, isLoading: false }),
          useMockMode: () => ({ mockMode: false }),
          useSignalR: () => socket,
          getErrorMessage: (error) => error.message,
          ApiService: {
            getClientHostnames: async () => {
              if (refused) throw new Error('HTTP 503');
              return { enabled: true, hostnames: { [DESK_IP]: FIRST_NAME }, reason: 'none' };
            }
          },
          ClientHostnameContext: { Provider: inert('ClientHostnameContext') }
        }
      );
      const drawOnce = () => draw({ children: null }).props.value;
      const settle = async () => {
        for (let step = 0; step < 4; step += 1) {
          await turns(1);
          drawOnce();
        }
      };
      drawOnce();
      await settle();
      assert.equal(drawOnce().getHostnameForIp(DESK_IP), FIRST_NAME, 'the first read names the PC');

      refused = true;
      await quietConsole(async () => {
        if (reason === 'a reconnect') await reconnectHub(socket, { drawOnce, settle });
        else socket.deliver(reason, null);
        await settle();
      });
      const shown = drawOnce();
      if (shown.getHostnameForIp(DESK_IP) !== expected)
        wrong.push(`${authMode}, ${reason}: shows ${shown.getHostnameForIp(DESK_IP)}`);
      if (shown.error !== 'HTTP 503') wrong.push(`${authMode}, ${reason}: names no failure`);
      unmount();
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
