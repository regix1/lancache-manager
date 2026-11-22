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
import {
  builtAppOrigin,
  declaredValue,
  server,
  settle,
  translator,
  withBrowser
} from './transpile-module.mjs';

// One browser saves the evicted display mode on the Management page; every other open browser has
// to follow it. Opens the built app (run `npm run build` first) as that OTHER browser, with every
// API answer faked, on the dashboard, the Downloads page and the Management page's eviction card,
// on Live and on 24h. The save is played as the server plays it: the stored mode changes (what the
// settings read answers) and the page gets exactly what the server's save method sends over the
// live connection, read from its C# source, so the event name and its fields are not pinned. Each
// page must show the new mode: the dashboard drops a wholly evicted game and asks for its batch
// again, the Downloads page asks for its rows with evicted rows hidden, and the eviction card
// selects the new mode. The control is the browser that clicked Save: it also gets the in-tab
// event its own card raises, and must still follow the save. Runs only with PLAYWRIGHT_PATH set to
// a playwright-core install whose Chromium is downloaded.

const t = translator('en');
const settingsChanged = declaredValue(
  'src/components/features/management/sections/managementStorageKeys.ts',
  'EVICTION_SETTINGS_CHANGED_EVENT'
);

const OLD_MODE = 'show';
const NEW_MODE = 'hide';

// What the save sends once the stored mode is NEW_MODE. A value the server reads at run time (the
// request's mode, or the stored mode read back) is that new mode.
const saveMessages = serverSends(
  'Controllers/Dashboard/StatsController.cs',
  'UpdateEvictionSettingsAsync',
  (expression) => (/evicteddatamode|\bmode\b/i.test(expression) ? NEW_MODE : undefined)
);

const EVICTED_GAME = 'Wholly Evicted Game';
const evictedGroup = {
  id: 'game-steam-1',
  name: EVICTED_GAME,
  type: 'content',
  service: 'steam',
  totalBytes: 4_000_000_000,
  cacheHitBytes: 1_000_000_000,
  cacheMissBytes: 3_000_000_000,
  count: 1,
  lastSeen: new Date(Date.now() - 30 * 60 * 1000).toISOString(),
  isEvicted: true,
  isPartiallyEvicted: false,
  hasRealGameName: true,
  steamAppId: 1,
  gameName: EVICTED_GAME,
  clientIps: ['10.0.0.5'],
  downloadIds: [1]
};

// Longer than every debounce between an event and what it changes on screen, by a wide margin.
const FOLLOW_WAIT_MS = 6000;

/** Polls `holds()` in the page's own frames until it is true, or false after FOLLOW_WAIT_MS. */
const becomes = (page, holds, argument) =>
  page
    .waitForFunction(holds, argument, { timeout: FOLLOW_WAIT_MS })
    .then(() => true)
    .catch(() => false);

/**
 * Waits until the evicted game's name is drawn on the page (`state` 'visible') or no longer drawn
 * anywhere ('hidden'); true once it is, false after FOLLOW_WAIT_MS.
 */
const evictedGame = (page, state) =>
  page
    .getByText(EVICTED_GAME, { exact: true })
    .filter({ visible: true })
    .first()
    .waitFor({ state, timeout: FOLLOW_WAIT_MS })
    .then(
      () => true,
      () => false
    );

const checkedMode = () =>
  globalThis.document.querySelector('input[name="evictionMode"]:checked')?.value ?? null;

const cardTitle = t('management.sections.data.evictedCacheData');

/** Opens the app at `range` on `tab` with the stored mode at OLD_MODE. */
const openApp = async (browser, { range, tab }) => {
  const saved = { mode: OLD_MODE };
  const log = requestLog(['batch', 'rows']);
  const answer = server(adminAnswers);
  const route = async (route) => {
    const request = route.request();
    const url = request.url();
    if (url.startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
      log.arrived('batch', url);
      await route.fulfill({ json: dashboardBatch([evictedGroup]) });
    } else if (url.startsWith(`${builtAppOrigin}/api/downloads/retro`)) {
      log.arrived('rows', url);
      await route.fulfill({ json: emptyRows(url) });
    } else if (url === `${builtAppOrigin}/api/stats/eviction`) {
      if (request.method() === 'PUT') {
        saved.mode = JSON.parse(request.postData() ?? '{}').evictedDataMode ?? saved.mode;
      }
      await route.fulfill({ json: { evictedDataMode: saved.mode } });
    } else {
      await answer(route);
    }
  };
  // How each tab shows that it is open: the dashboard and the Downloads page ask for their data,
  // and the Management page draws the eviction card's title.
  const shown = {
    dashboard: () => log.askedBeyond('batch', 0, 500),
    downloads: () => log.askedBeyond('rows', 0, 500),
    management: `text="${cardTitle}"`
  }[tab];
  const { context, page, hub } = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: {
      lancache_time_range: range,
      lancache_downloads_evicted_data_mode: 'show',
      'management-active-section': 'storage'
    },
    route,
    tab,
    shown
  });
  await hub.handshakesReach(1);
  if (tab === 'management') {
    // The eviction card starts folded; the person opens it, and its settings block if that is
    // folded too, to see the mode.
    await page.getByText(cardTitle, { exact: true }).first().click();
    if (!(await becomes(page, checkedMode))) {
      await page
        .getByText(t('management.sections.data.evictionSettingsHeading'), { exact: true })
        .first()
        .click();
      await becomes(page, checkedMode);
    }
  }
  await page.evaluate(settle);
  await log.untilQuiet();

  /** Plays the save as the server does: the stored mode changes, then its messages go out. */
  const serverSaves = () => {
    saved.mode = NEW_MODE;
    for (const [eventName, json] of saveMessages) hub.send(eventName, json);
  };
  /** What the browser that clicked Save raises in its own tab after the save answers. */
  const ownTabEvent = () =>
    page.evaluate(
      ({ name, mode }) =>
        globalThis.dispatchEvent(
          new globalThis.CustomEvent(name, { detail: { evictedDataMode: mode } })
        ),
      { name: settingsChanged, mode: NEW_MODE }
    );
  return { context, page, log, serverSaves, ownTabEvent };
};

/** The dashboard: the evicted game is listed under OLD_MODE, and must go, with a new batch. */
const dashboardFollows = async (browser, range, clickedHere) => {
  const app = await openApp(browser, { range, tab: 'dashboard' });
  try {
    const listed = await evictedGame(app.page, 'visible');
    if (!listed) {
      return `on ${range} the dashboard never listed the evicted game, so this proves nothing`;
    }
    const refetched = app.log.askedBeyond('batch', app.log.asked.batch.length, FOLLOW_WAIT_MS);
    if (clickedHere) await app.ownTabEvent();
    app.serverSaves();
    const dropped = await evictedGame(app.page, 'hidden');
    const missed = [];
    if (!dropped) missed.push(`kept listing "${EVICTED_GAME}", which the new mode hides`);
    // The browser that saved asks for its batch from the Management page it saved on, not here.
    if (!clickedHere && !(await refetched)) missed.push('never asked for its batch again');
    return missed.length === 0 ? null : `on ${range} the dashboard ${missed.join(' and ')}`;
  } finally {
    await app.context.close();
  }
};

/** The Downloads page: its next rows request must hide evicted rows. */
const downloadsFollows = async (browser, range, clickedHere) => {
  const app = await openApp(browser, { range, tab: 'downloads' });
  try {
    const { asked } = app.log;
    if (asked.rows.length === 0) return `on ${range} the Downloads page never asked for its rows`;
    const hidesEvicted = (url) => new URL(url).searchParams.get('hideEvicted') === 'true';
    if (hidesEvicted(asked.rows.at(-1))) {
      return `on ${range} the Downloads page hid evicted rows before the save, so this proves nothing`;
    }
    const before = asked.rows.length;
    if (clickedHere) await app.ownTabEvent();
    app.serverSaves();
    for (let seen = before; await app.log.askedBeyond('rows', seen, FOLLOW_WAIT_MS); seen += 1) {
      if (hidesEvicted(asked.rows[seen])) return null;
    }
    return (
      `on ${range} the Downloads page never asked for its rows with evicted rows hidden ` +
      `(${asked.rows.length - before} requests after the save), so it keeps listing them`
    );
  } finally {
    await app.context.close();
  }
};

/** The Management page's eviction card: it must select the new mode. */
const cardFollows = async (browser, range, clickedHere) => {
  const app = await openApp(browser, { range, tab: 'management' });
  try {
    const before = await app.page.evaluate(checkedMode);
    if (before !== OLD_MODE) {
      return `on ${range} the eviction card selected ${before} before the save, so this proves nothing`;
    }
    if (clickedHere) {
      await app.page
        .locator(`input[name="evictionMode"][value="${NEW_MODE}"]`)
        .check({ force: true });
      await app.page
        .locator('div.space-y-3', { has: app.page.locator('input[name="evictionMode"]') })
        .last()
        .getByRole('button', { name: t('management.sections.clients.saveChanges') })
        .click();
    }
    app.serverSaves();
    const selected = await becomes(
      app.page,
      (mode) => {
        const checked = globalThis.document.querySelector('input[name="evictionMode"]:checked');
        return checked?.value === mode;
      },
      NEW_MODE
    );
    if (selected) return null;
    const shown = await app.page.evaluate(checkedMode);
    return `on ${range} the eviction card still selects ${shown} after another browser saved ${NEW_MODE}`;
  } finally {
    await app.context.close();
  }
};

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

test(
  'a second open browser follows an evicted display mode saved in another: dashboard, Downloads page and eviction card, on Live and 24h',
  runsIfPlaywright,
  async () => {
    assert.ok(
      saveMessages.length > 0,
      'saving the evicted mode sends nothing, so this proves nothing'
    );
    await withBrowser(async (browser) => {
      const problems = [];
      for (const range of ['live', '24h']) {
        for (const follows of [dashboardFollows, downloadsFollows, cardFollows]) {
          const problem = await follows(browser, range, false);
          if (problem) problems.push(problem);
        }
      }
      assert.deepEqual(problems, [], problems.join('\n'));
    });
  }
);

test(
  'the browser that clicked Save still follows its own save on every page',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const problems = [];
      for (const follows of [dashboardFollows, downloadsFollows, cardFollows]) {
        const problem = await follows(browser, '24h', true);
        if (problem) problems.push(`in the browser that saved, ${problem}`);
      }
      assert.deepEqual(problems, [], problems.join('\n'));
    });
  }
);
