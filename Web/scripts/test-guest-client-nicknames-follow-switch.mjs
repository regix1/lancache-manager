import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardBatch, emptyRows } from './live-refetch-harness.mjs';
import { answers, openTab } from './tab-page.mjs';
import { builtAppOrigin, server, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium as a guest, with every API answer
// faked, on the Downloads page's retro view, whose one row names its client. uitest-desk is the
// nickname of that client's address. The guest-defaults switch `showClientNicknames` decides
// whether a guest sees it; the tests turn the switch the ways an admin can while the page is open.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const DESK_IP = '192.168.1.30';
const DESK = 'uitest-desk';
const RENAMED = 'uitest-desk-renamed';

// Longer than the nickname list's 1 s event debounce, by a wide margin.
const FOLLOW_WAIT_MS = 6000;

/** One retro row, in the shape the endpoint sends, downloaded by uitest-desk's address. */
const retroRow = {
  id: `depot-621-${DESK_IP}`,
  service: 'steam',
  appName: 'Portal 2',
  steamAppId: 620,
  hasRealGameName: true,
  epicAppId: null,
  depotId: 621,
  clientIp: DESK_IP,
  clientIps: [DESK_IP],
  depotIds: [621],
  datasource: 'Default',
  startTimeUtc: new Date(Date.now() - 3_600_000).toISOString(),
  endTimeUtc: new Date().toISOString(),
  cacheHitBytes: 3072,
  cacheMissBytes: 1024,
  totalBytes: 4096,
  requestCount: 1,
  averageBytesPerSecond: 100,
  downloadIds: [11],
  isEvicted: false,
  isPartiallyEvicted: false
};

/**
 * The faked server for a guest. `state.nicknames` is the stored switch; `state.groups` the stored
 * nicknames; `holdGroups` holds every nickname read until `releaseGroups()`; `groupReads` counts
 * them.
 */
const guestServer = (nicknames) => {
  const stub = answers();
  stub['/api/auth/status'] = {
    ...stub['/api/auth/status'],
    sessionType: 'guest',
    accountId: null,
    isMainAdmin: false
  };
  const state = {
    nicknames,
    groups: stub['/api/client-groups'],
    groupReads: 0,
    rowsAsked: false,
    holdGroups: false,
    held: [],
    releaseGroups() {
      state.holdGroups = false;
      for (const release of state.held.splice(0)) release();
    }
  };
  const answer = server(stub);
  state.route = async (route) => {
    const request = route.request();
    const url = request.url();
    const path = new URL(url).pathname;
    if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      return route.fulfill({ json: dashboardBatch() });
    }
    if (url.startsWith(`${builtAppOrigin}/api/downloads/retro`)) {
      state.rowsAsked = true;
      return route.fulfill({
        json: {
          ...emptyRows(url),
          items: [retroRow],
          totalItems: 1,
          totalDownloads: 1,
          totalPages: 1
        }
      });
    }
    if (path === '/api/system/default-guest-preferences') {
      return route.fulfill({
        json: { ...stub[path], showClientNicknames: state.nicknames }
      });
    }
    if (path === '/api/client-groups' && request.method() === 'GET') {
      state.groupReads += 1;
      // The server answers what it holds when the read arrives.
      const groups = state.nicknames ? state.groups : null;
      if (state.holdGroups) await new Promise((resolve) => state.held.push(resolve));
      return groups === null
        ? route.fulfill({ status: 403, json: {} })
        : route.fulfill({ json: groups });
    }
    return answer(route);
  };
  return state;
};

/** Waits up to 1.5 s for the Downloads page to ask for its rows. */
const rowsAsked = async (state) => {
  for (let step = 0; step < 15 && !state.rowsAsked; step += 1) {
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  return state.rowsAsked;
};

const openDownloads = (browser, state) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { lancache_downloads_view_mode: 'retro', lancache_time_range: 'live' },
    route: state.route,
    tab: 'downloads',
    shown: () => rowsAsked(state)
  });

/** True once `name` is drawn on the page (`state` 'visible') or drawn nowhere ('hidden'). */
const shows = (page, name, visibility) =>
  page
    .getByText(name, { exact: true })
    .filter({ visible: true })
    .first()
    .waitFor({ state: visibility, timeout: FOLLOW_WAIT_MS })
    .then(
      () => true,
      () => false
    );

const switchPush = (value) => ({ key: 'showClientNicknames', value });

test(
  'with the switch off a guest sees host names, and the open page follows the switch both ways',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(false);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, DESK_IP, 'visible'), 'the row names its client by address');
        assert.ok(await shows(page, DESK, 'hidden'), 'with the switch off no nickname shows');
        assert.equal(state.groupReads, 0, 'with the switch off the guest reads no nicknames');

        state.nicknames = true;
        hub.send('DefaultGuestPreferencesChanged', switchPush(true));
        assert.ok(await shows(page, DESK, 'visible'), 'turning the switch on shows the nickname');

        state.nicknames = false;
        hub.send('DefaultGuestPreferencesChanged', switchPush(false));
        assert.ok(await shows(page, DESK, 'hidden'), 'turning the switch off hides the nickname');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'with the switch on a nickname an admin renames shows on the open guest page',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(true);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, DESK, 'visible'), 'with the switch on the nickname shows');
        state.groups = [{ ...state.groups[0], nickname: RENAMED }];
        hub.send('ClientGroupUpdated', state.groups[0]);
        assert.ok(await shows(page, RENAMED, 'visible'), 'the renamed nickname shows');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'a guest whose connection dropped while the switch was turned off sees host names once it reconnects',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(true);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, DESK, 'visible'), 'with the switch on the nickname shows');
        hub.drop();
        // Turned off while the socket is down, so its push never reaches this page.
        state.nicknames = false;
        await hub.handshakesReach(2);
        assert.ok(await shows(page, DESK, 'hidden'), 'after the reconnect no nickname shows');
        assert.ok(await shows(page, DESK_IP, 'visible'), 'the row names its client by address');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  "turning the switch off while the guest's nickname read is out leaves host names",
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const state = guestServer(false);
    await withBrowser(async (browser) => {
      const { context, page, hub } = await openDownloads(browser, state);
      try {
        await hub.handshakesReach(1);
        state.holdGroups = true;
        state.nicknames = true;
        hub.send('DefaultGuestPreferencesChanged', switchPush(true));
        const deadline = Date.now() + FOLLOW_WAIT_MS;
        while (state.held.length === 0 && Date.now() < deadline) {
          await new Promise((resolve) => setTimeout(resolve, 50));
        }
        assert.equal(state.held.length, 1, 'turning the switch on sent a nickname read');
        // The read answers with the nicknames the server held when it arrived.
        state.nicknames = false;
        hub.send('DefaultGuestPreferencesChanged', switchPush(false));
        await new Promise((resolve) => setTimeout(resolve, 300));
        state.releaseGroups();
        await new Promise((resolve) => setTimeout(resolve, 1500));
        assert.ok(await shows(page, DESK, 'hidden'), 'the late answer shows no nickname');
        assert.ok(await shows(page, DESK_IP, 'visible'), 'the row names its client by address');
      } finally {
        await context.close();
      }
    });
  }
);
