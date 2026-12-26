import assert from 'node:assert/strict';
import test from 'node:test';
import {
  base,
  leastRoom,
  LIVE,
  loadedBatch,
  MARK,
  markLoaded,
  PIECES,
  reach,
  readLoaded,
  readLoading,
  under
} from './loading-pieces-harness.mjs';
import { resize } from './tab-page.mjs';
import { builtAppOrigin, settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) with every API answer faked, holds the answer
// each list or card waits on, and reads how far its placeholder bars sit from the top, bottom and
// left edge of the box they are drawn in. Then it answers, and reads how far the loaded text,
// icons and controls sit from the same edges of the box that replaces them. While something loads,
// no placeholder sits nearer an edge than the loaded content does, so nothing shifts toward or
// away from the border when the answer arrives. The right edge is not compared: loaded text ends
// where its words end, while a bar runs to the padding. Spinners and progress bars stand in for no
// line of content and are left out. Runs only with PLAYWRIGHT_PATH set to a playwright-core install
// whose Chromium is downloaded.

const WIDTHS = [320, 390, 1024, 1440];
const SIDES = ['top', 'bottom', 'left'];

// The loading pieces that stand in for a line of content.
const PLACEHOLDERS = '.skeleton-shimmer, .text-skeleton';

// How far under the loaded content's room a placeholder may sit: both are read to a tenth of a
// pixel, so this covers rounding only.
const ROUNDING_PX = 0.5;

/**
 * Runs in the page. The key of each box `readLoading` marked that matches `selector`: the value of
 * its `key` attribute, or its place among the boxes `selector` matches. Boxes that do not match
 * `selector` are left out.
 */
const boxKeys = ({ ids, selector, key, mark }) => {
  const matching = [...globalThis.document.querySelectorAll(selector)];
  return Object.fromEntries(
    ids.flatMap((id) => {
      const box = globalThis.document.querySelector(`[${mark}="${id}"]`);
      if (!box || !matching.includes(box)) return [];
      return [[id, key ? box.getAttribute(key) : String(matching.indexOf(box))]];
    })
  );
};

const winterLan = {
  id: 7,
  name: 'Winter LAN',
  description: '',
  startTimeUtc: '2026-12-10T10:00:00Z',
  endTimeUtc: '2026-12-11T18:00:00Z',
  colorIndex: 2,
  createdAtUtc: '2026-10-01T09:00:00Z'
};

const memoryStats = {
  totalSystemMemoryMB: 16384,
  totalSystemMemoryGB: 16,
  workingSetMB: 512,
  workingSetGB: 0.5,
  managedMB: 256,
  managedGB: 0.25,
  unmanagedMB: 256,
  unmanagedGB: 0.25,
  totalAllocatedMB: 1024,
  totalAllocatedGB: 1,
  heapSizeMB: 300,
  heapSizeGB: 0.29,
  committedMB: 600,
  committedGB: 0.59,
  fragmentedMB: 10,
  fragmentedGB: 0.01,
  threadCount: 40,
  handleCount: 900,
  gen0Collections: 10,
  gen1Collections: 5,
  gen2Collections: 1,
  timestamp: '2026-12-07T12:00:00Z'
};

/** The Dashboard with its batch held until the loaded batch answers it. */
const dashboardHeld = {
  tab: 'dashboard',
  stored: LIVE,
  stub: base(),
  hold: under('/api/dashboard/batch'),
  shown: '.recent-downloads-panel .recent-downloads-skeleton',
  loaded: loadedBatch()
};

/** The Events page with its event list held until one event answers it. */
const eventsHeld = {
  tab: 'events',
  stored: LIVE,
  stub: base(),
  hold: under('/api/events'),
  shown: 'main .skeleton-shimmer >> visible=true',
  loaded: { ...base(), '/api/events': [winterLan], '/api/events/active': [] }
};

/**
 * Each list or card whose placeholder bars sit nearer an edge than its loaded content: how it is
 * reached and answered, the box its placeholders are drawn in (`loading`), the box its loaded
 * content is drawn in (`loaded`), what shows once loaded (`ready`), and the attribute that pairs
 * one box of many (`key`; without one, the least room over every box is compared).
 */
const sites = [
  {
    name: 'Dashboard stat cards',
    state: dashboardHeld,
    loading: '[data-stat-card]',
    loaded: '[data-stat-card]',
    ready: '.rdl-row',
    key: 'data-stat-card'
  },
  {
    name: 'Recent Downloads well',
    state: dashboardHeld,
    loading: '.rdl-well',
    loaded: '.rdl-well',
    ready: '.rdl-row'
  },
  {
    name: 'Top Clients well',
    state: dashboardHeld,
    loading: '.dash-well:has(.top-clients-table)',
    loaded: '.dash-well:has(.top-clients-table)',
    ready: '.top-clients-table tbody td'
  },
  {
    name: 'Clients page well',
    state: {
      tab: 'clients',
      stored: LIVE,
      stub: base(),
      hold: under('/api/dashboard/batch'),
      shown: '.clients-skeleton-line',
      loaded: loadedBatch()
    },
    loading: '.clients-well',
    loaded: '.clients-well',
    ready: '.clients-well .clients-cell'
  },
  {
    name: 'Events calendar card',
    state: eventsHeld,
    loading: 'main [aria-busy="true"] .rounded-lg.border:has(.grid-cols-7)',
    loaded: 'main .themed-card:has(.calendar-grid)',
    ready: '.calendar-grid'
  },
  {
    name: 'Events calendar day cells',
    state: eventsHeld,
    loading: 'main [aria-busy="true"] .grid-cols-7 > .rounded.border',
    loaded: 'main .calendar-cell',
    ready: '.calendar-grid'
  },
  {
    name: 'Memory page cards',
    state: {
      tab: 'dashboard',
      stored: LIVE,
      stub: base(),
      hold: under('/api/memory'),
      shown: '.recent-downloads-panel',
      act: async (page) => {
        await page.goto(`${builtAppOrigin}/memory`);
        // The lazy page's own placeholder cards, not the shimmer of the fallback drawn while its
        // code loads (`App.tsx:748`).
        await page
          .locator('[aria-busy="true"] .rounded-lg.p-6.border .skeleton-shimmer')
          .first()
          .waitFor();
      },
      loaded: { ...base(), '/api/memory': memoryStats }
    },
    loading: '[aria-busy="true"] .rounded-lg.p-6.border',
    loaded: '.rounded-lg.p-6.border',
    ready: 'h2'
  }
];

test(
  'while a list or card loads, no placeholder bar sits nearer the top, bottom or left edge of its box than the loaded content does',
  { skip: !process.env.PLAYWRIGHT_PATH, timeout: 600000 },
  async (t) => {
    await withBrowser(async (browser) => {
      for (const site of sites) {
        await t.test(site.name, async () => {
          const opened = await reach(browser, site.state, WIDTHS.at(-1));
          assert.ok(opened, `${site.name}: the loading state never showed`);
          const { context, page, held } = opened;
          try {
            await page.evaluate(settle);
            const loading = {};
            for (const width of WIDTHS) {
              await resize(page, width);
              const read = await page.evaluate(readLoading, {
                scope: site.loading,
                pieces: PLACEHOLDERS,
                mark: MARK,
                skip: ':not(*)'
              });
              assert.equal(read.innerWidth, width, 'viewport width');
              const keys = await page.evaluate(boxKeys, {
                ids: read.boxes.map((box) => box.id),
                selector: site.loading,
                key: site.key,
                mark: MARK
              });
              loading[width] = read.boxes
                .filter((box) => box.id in keys)
                .map((box) => ({ ...box, key: keys[box.id] }));
            }
            await held.release(site.state.loaded);
            await page.locator(site.ready).first().waitFor({ state: 'visible' });
            await page.waitForTimeout(600);
            const problems = [];
            let compared = 0;
            for (const width of WIDTHS) {
              await resize(page, width);
              const ids = await page.evaluate(markLoaded, {
                selector: site.loaded,
                key: site.key,
                mark: MARK
              });
              const loaded = await page.evaluate(readLoaded, {
                ids,
                pieces: PIECES,
                mark: MARK,
                rows: null
              });
              const rooms = Object.values(loaded).map((room) => room?.content);
              const twinOf = (key) =>
                site.key
                  ? loaded[`loaded-${key}`]?.content
                  : Object.fromEntries(SIDES.map((side) => [side, leastRoom(rooms, side)]));
              const boxes = site.key
                ? loading[width]
                : [
                    {
                      box: [...new Set(loading[width].map((box) => box.box))].join(', '),
                      ...Object.fromEntries(
                        SIDES.map((side) => [side, leastRoom(loading[width], side)])
                      )
                    }
                  ];
              for (const box of boxes) {
                const twin = twinOf(box.key);
                if (process.env.LOADING_GAPS_REPORT) {
                  console.log(JSON.stringify({ site: site.name, width, box, twin }));
                }
                for (const side of SIDES) {
                  if (box[side] === null || twin?.[side] === null || twin?.[side] === undefined) {
                    continue;
                  }
                  compared += 1;
                  if (box[side] < twin[side] - ROUNDING_PX) {
                    problems.push(
                      `${site.name} at ${width} px: a placeholder sits ${box[side]} px from the ` +
                        `${side} edge of ${box.box}${box.key ? ` (${box.key})` : ''}, the loaded ` +
                        `content sits ${twin[side]} px in`
                    );
                  }
                }
              }
            }
            assert.ok(compared > 0, `${site.name}: no placeholder had loaded content to compare`);
            assert.deepEqual(
              [...new Set(problems)],
              [],
              `${site.name}: a placeholder sits nearer its box edge than the loaded content does`
            );
          } finally {
            await context.close();
          }
        });
      }
    });
  }
);
