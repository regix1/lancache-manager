import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, GEAR, openDemo } from './downloads-demo.mjs';
import { buildBatch, downloadsRoute, eventRow, iso, requestLog } from './live-refetch-harness.mjs';
import { leaveTab, openTab, pickOption, showing, showTab, waitFor } from './tab-page.mjs';
import { ordersOf, settle, translator, withBrowser } from './transpile-module.mjs';

// The Downloads page in the built app (run `npm run build` first) shows what the person picked: the
// Retro table keeps its own page size, the ticked events are the ones the rows are read for, "Show
// all" on the Dashboard opens the whole list, and Demo Mode shows no figure of the server. Runs only
// with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const WIDTH = 1440;
const SEARCH = `main input[placeholder="${t('downloads.tab.searchPlaceholder')}"]`;
const VIEW_KEY = 'lancache_downloads_view_mode';
const RETRO_SIZE_KEY = 'lancache_downloads_items_retro';
const LIST = '/api/downloads/retro';
const BATCH = '/api/dashboard/batch';

/** `downloadsRoute` with `overrides`, and a log of the reads of the list and of the Dashboard. */
const loggedRoute = (overrides) => {
  const log = requestLog([LIST, BATCH]);
  const answer = downloadsRoute(overrides);
  const route = (request) => {
    const url = new URL(request.request().url());
    if (url.pathname in log.asked) log.arrived(url.pathname, url);
    return answer(request);
  };
  return { log, route };
};

/** The query the page sent with its newest read of `path`, once it sends no more. */
const newestRead = async (log, path) => {
  await log.untilQuiet();
  const newest = log.asked[path].at(-1);
  assert.ok(newest, `the page never asked for ${path}`);
  return newest.searchParams;
};

const openAt = (browser, tab, { route, stored = {} }) =>
  openTab(browser, {
    width: WIDTH,
    language: 'en',
    stored: { lancache_time_range: 'live', ...stored },
    route,
    tab,
    shown: tab === 'downloads' ? SEARCH : CARD
  });

/** The page size dropdown, whose text starts with "Show:". */
const sizeTrigger = (page) =>
  page
    .locator('main [role="combobox"]:visible', { hasText: t('downloads.tab.filters.showPrefix') })
    .first();

const shownSize = async (page) => Number(/\d+/.exec(await sizeTrigger(page).innerText())?.[0]);

const pickView = async (page, view) => {
  await page
    .getByRole('radio', { name: t(`downloads.tab.view.${view}`), exact: true })
    .locator('visible=true')
    .click();
  await page.evaluate(settle);
};

test(
  'the Retro table shows its own page size on every return, and its default on the first visit',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const sizes = [];
      const expected = [];
      const note = (step, shown, wanted) => {
        sizes.push(`${step}: ${shown}`);
        expected.push(`${step}: ${wanted}`);
      };
      for (const other of ['compact', 'card', 'normal']) {
        const { context, page } = await openAt(browser, 'downloads', {
          route: loggedRoute({}).route,
          stored: { [VIEW_KEY]: 'retro', lancache_downloads_items: '50' }
        });
        try {
          await pickOption(page, sizeTrigger(page), '20');
          assert.equal(await shownSize(page), 20, 'the Retro table did not take the size 20');
          await pickView(page, other);
          note(`${other} after Retro`, await shownSize(page), 50);
          await pickView(page, 'retro');
          note(`Retro after ${other}`, await shownSize(page), 20);
          const stored = await page.evaluate(
            (key) => globalThis.localStorage.getItem(key),
            RETRO_SIZE_KEY
          );
          note(`Retro size saved after ${other}`, stored, 20);
        } finally {
          await context.close();
        }
      }
      const { context, page } = await openAt(browser, 'downloads', {
        route: loggedRoute({}).route,
        stored: { [VIEW_KEY]: 'normal', lancache_downloads_items: '50' }
      });
      try {
        await pickView(page, 'retro');
        note('first visit to Retro', await shownSize(page), 100);
      } finally {
        await context.close();
      }
      assert.deepEqual(sizes, expected, 'the page size picked for the Retro table is lost');
    })
);

const EVENTS = [
  eventRow(1, 'Spring party', iso(-86400 * 3), iso(-86400 * 2)),
  eventRow(2, 'Autumn party', iso(-86400 * 6), iso(-86400 * 5))
];

test(
  'the ticked events are the events every page is read for, whichever is ticked first',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      const clickOrders = ordersOf(EVENTS);
      assert.equal(clickOrders.length, 2, 'both click orders run');
      for (const [tab, path] of [
        ['dashboard', BATCH],
        ['downloads', LIST]
      ]) {
        for (const order of clickOrders) {
          const { log, route } = loggedRoute({
            '/api/events': EVENTS,
            '/api/events/active': [],
            [BATCH]: buildBatch()
          });
          const { context, page } = await openAt(browser, tab, { route });
          try {
            const trigger = page
              .getByRole('button', { name: t('common.timeFilter.title'), exact: true })
              .locator('visible=true');
            await trigger.click();
            await page.evaluate(settle);
            const row = ({ name }) => page.locator('button.ed-option', { hasText: name });
            for (const event of order) {
              await row(event).click();
              const read = (await newestRead(log, path)).getAll('eventId').map(Number);
              const ticked = [];
              for (const { id, name } of EVENTS) {
                if (await page.locator('.ed-option-selected', { hasText: name }).count()) {
                  ticked.push(id);
                }
              }
              const badge = Number(await trigger.locator('.badge-count').innerText());
              if (!ticked.includes(event.id)) {
                issues.push(`${tab}: ${event.name} is not ticked after a click on it`);
              }
              if (ticked.join() !== read.join() || badge !== read.length) {
                issues.push(
                  `${tab}, ${order.map(({ name }) => name).join(' then ')}: ticked ${ticked}, badge ${badge}, read for ${read}`
                );
              }
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(issues, [], 'more events are ticked than the page is read for');
    })
);

const batch = buildBatch({ downloadsCount: 20 });
const STEAM_BATCH = {
  ...batch,
  recentDownloads: {
    ...batch.recentDownloads,
    groups: batch.recentDownloads.groups.map((group) => ({ ...group, service: 'steam' }))
  }
};
const LEFT_FILTERS = {
  lancache_downloads_service: 'steam',
  lancache_downloads_client: '10.0.0.1',
  lancache_downloads_hit_miss_filter: 'hit',
  lancache_downloads_search: 'left over'
};

test(
  'a click on the Dashboard opens the Downloads list it promises, whatever was picked before',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const lists = [];
      const expected = [];
      const row = (page) => page.locator(`${CARD} .rdl-row-clickable`).first();
      const showAll = (page) =>
        page.locator(CARD).getByRole('button', {
          name: t('dashboard.downloads.showAll', { count: batch.recentDownloads.groups.length })
        });
      /** Clicks `control` on the Dashboard and notes what the Downloads page then narrows by. */
      const follow = async (page, log, step, control, wanted) => {
        log.asked[LIST].length = 0;
        await control.click();
        await page.locator(SEARCH).first().waitFor();
        const read = await newestRead(log, LIST);
        // A filter at "all" is sent as that word or left out.
        const narrowed = ['search', 'service', 'client', 'hitMiss']
          .map((name) => [name, read.get(name)])
          .filter(([, value]) => value !== null && value !== 'all');
        lists.push({ step, ...Object.fromEntries(narrowed) });
        expected.push({ step, ...wanted });
      };
      const open = async (stored = {}) => {
        const { log, route } = loggedRoute({ [BATCH]: STEAM_BATCH });
        const opened = await openAt(browser, 'dashboard', { route, stored });
        await showAll(opened.page).waitFor();
        return { ...opened, log };
      };

      const first = await open();
      try {
        const { page, log } = first;
        const name = (await row(page).locator('.rdl-name-text').innerText()).trim();
        await follow(page, log, 'a game', row(page), { search: name });
        await leaveTab(page, SEARCH);
        await showAll(page).waitFor();
        await follow(page, log, 'Show all after the game', showAll(page), {});
      } finally {
        await first.context.close();
      }

      const second = await open(LEFT_FILTERS);
      try {
        const { page, log } = second;
        const name = (await row(page).locator('.rdl-name-text').innerText()).trim();
        await follow(page, log, 'a game after left filters', row(page), { search: name });
      } finally {
        await second.context.close();
      }

      const third = await open(LEFT_FILTERS);
      try {
        const { page, log } = third;
        await follow(page, log, 'Show all after left filters', showAll(page), {});
        await leaveTab(page, SEARCH);
        await page.locator(GEAR).first().click();
        await page.evaluate(settle);
        await page.locator('.am-dropdown button', { hasText: 'Steam' }).first().click();
        await page.evaluate(settle);
        await follow(page, log, 'Show all of the Steam rows', showAll(page), { service: 'steam' });
      } finally {
        await third.context.close();
      }
      assert.deepEqual(lists, expected, 'the Downloads list is narrowed by an earlier pick');
    })
);

const SERVER_TOTAL = { totalBytes: 123 * 1024 ** 3 };

test(
  "Demo Mode shows a dash for Today, never the server's own 24-hour total",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const today = (page) => page.locator('.today-stats .stat-pair__value').first();
      const route = downloadsRoute({ '/api/speeds/history': SERVER_TOTAL });

      const live = await openAt(browser, 'downloads', { route });
      try {
        await waitFor(
          async () => (await today(live.page).innerText()).includes('123'),
          "outside Demo Mode the page never showed the server's total"
        );
      } finally {
        await live.context.close();
      }

      const demo = await openDemo(browser, { width: WIDTH, route });
      try {
        assert.ok(
          await showTab(demo.page, 'downloads', showing(demo.page, SEARCH)),
          'Demo Mode never showed the Downloads page'
        );
        await waitFor(
          async () => (await today(demo.page).innerText()).trim() !== '',
          'Today stayed empty in Demo Mode'
        );
        assert.equal(
          (await today(demo.page).innerText()).trim(),
          '—',
          "Today shows the server's own total among the demo figures"
        );
      } finally {
        await demo.context.close();
      }
    })
);
