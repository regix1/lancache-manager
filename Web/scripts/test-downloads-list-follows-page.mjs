import assert from 'node:assert/strict';
import test from 'node:test';
import { downloadsRoute, TOTAL } from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { assertDragsScrollPage, openTab, resize, touchBrowser, waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// On a phone (below 1024 px), the Downloads page lists (Normal, Card grid, Compact, and Retro
// above 100 rows) follow the page scroll via window virtualization instead of sitting inside an
// inner scroll box that captures every finger drag. On desktop (1024 px and up), the inner box
// stays. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is ready.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const PHONE = 390;
const NARROW_PHONE = 320;
const DESKTOP = 1440;
const TALL_WINDOWS = [
  { width: 1440, height: 1200 },
  { width: 1920, height: 1080 }
];

const openDownloads = async (
  browser,
  {
    view,
    width,
    touch = false,
    stored = {},
    route = downloadsRoute(),
    shown = '.virtual-list-inner'
  }
) => {
  const result = await openTab(touch ? touchBrowser(browser) : browser, {
    width,
    language: 'en',
    stored: {
      lancache_downloads_view_mode: view,
      lancache_downloads_items: '0',
      lancache_downloads_items_retro: '100',
      ...stored
    },
    route,
    tab: 'downloads',
    shown,
    fixedClock: true
  });
  await result.page.evaluate(settle);
  const measuredWidth = await result.page.evaluate(() => globalThis.innerWidth);
  assert.equal(measuredWidth, width, `viewport width should be ${width} px`);
  return result;
};

const readListGeometry = () => {
  const inner = globalThis.document.querySelector('.virtual-list-inner');
  if (!inner || !inner.parentElement) return null;
  const parent = inner.parentElement;
  const style = globalThis.getComputedStyle(parent);
  const rect = parent.getBoundingClientRect();
  const rows = [...inner.querySelectorAll('.virtual-row')];
  const innerScrollers = [...globalThis.document.querySelectorAll('main *')]
    .filter((element) => {
      const computed = globalThis.getComputedStyle(element);
      const verticalScroll = computed.overflowY === 'auto' || computed.overflowY === 'scroll';
      return (
        verticalScroll &&
        element.scrollHeight > element.clientHeight + 1 &&
        element.getBoundingClientRect().height > 0
      );
    })
    .map((element) => ({
      className: String(element.className),
      scrollTop: Math.round(element.scrollTop),
      height: Math.round(element.getBoundingClientRect().height)
    }));
  return {
    parentClass: String(parent.className),
    maxHeight: style.maxHeight,
    overflowY: style.overflowY,
    contain: style.contain,
    overscrollBehaviorY: style.overscrollBehaviorY,
    parentTop: Math.round(rect.top + globalThis.scrollY),
    parentHeight: Math.round(rect.height),
    innerHeight: Math.round(inner.getBoundingClientRect().height),
    rowCount: rows.length,
    innerScrollers,
    scrollY: Math.round(globalThis.scrollY),
    pageOverflow: globalThis.document.documentElement.scrollHeight - globalThis.innerHeight
  };
};

test(
  'below 1024 px, Normal, Card, Compact and Retro lists follow the page scroll without an inner box',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const view of ['normal', 'card', 'compact', 'retro']) {
        const { context, page } = await openDownloads(browser, {
          view,
          width: PHONE,
          touch: true
        });
        try {
          const geometry = await page.evaluate(readListGeometry);
          assert.ok(geometry, `${view}: virtualized list inner container did not render`);
          assert.equal(geometry.maxHeight, 'none', `${view}: wrapper max-height should be none`);
          assert.ok(
            geometry.overflowY !== 'auto' && geometry.overflowY !== 'scroll',
            `${view}: wrapper overflow-y was ${geometry.overflowY}`
          );
          assert.equal(geometry.contain, 'none', `${view}: wrapper contain should be none`);
          assert.equal(
            geometry.overscrollBehaviorY,
            'auto',
            `${view}: wrapper overscroll-behavior-y should be auto`
          );
          assert.deepEqual(
            geometry.innerScrollers,
            [],
            `${view}: found inner vertical scroller on phone: ${JSON.stringify(geometry.innerScrollers)}`
          );
          assert.ok(
            geometry.rowCount > 0 && geometry.rowCount < 60,
            `${view}: expected far fewer than ${TOTAL} rows rendered, got ${geometry.rowCount}`
          );

          await assertDragsScrollPage(page, '.virtual-list-inner .virtual-row', view);

          const afterDrag = await page.evaluate(readListGeometry);
          assert.deepEqual(
            afterDrag.innerScrollers,
            [],
            `${view}: an inner scroller appeared after touch drag`
          );
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'when a banner appears above the list on a phone, row positions follow the new page offset',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const view of ['normal', 'compact', 'retro']) {
        const { context, page } = await openDownloads(browser, {
          view,
          width: PHONE,
          touch: true
        });
        try {
          const before = await page.evaluate(readListGeometry);
          const bannerHeight = 180;
          await page.evaluate((height) => {
            const main = globalThis.document.querySelector('main');
            const banner = globalThis.document.createElement('div');
            banner.setAttribute('data-banner-probe', 'true');
            banner.style.height = `${height}px`;
            main.prepend(banner);
          }, bannerHeight);
          await page.evaluate(settle);

          const after = await page.evaluate(readListGeometry);
          assert.ok(
            after.parentTop - before.parentTop >= bannerHeight - 2,
            `${view}: parent top moved ${after.parentTop - before.parentTop} px, expected ~${bannerHeight}`
          );

          // Scroll back to the new list top and confirm row 0 starts flush with the inner list top.
          await page.evaluate((top) => globalThis.scrollTo(0, top), after.parentTop);
          await page.evaluate(settle);
          const alignment = await page.evaluate(() => {
            const inner = globalThis.document.querySelector('.virtual-list-inner');
            const firstRow = inner.querySelector('.virtual-row[data-index="0"]');
            if (!firstRow) return null;
            return {
              innerTop: Math.round(inner.getBoundingClientRect().top + globalThis.scrollY),
              firstRowTop: Math.round(firstRow.getBoundingClientRect().top + globalThis.scrollY)
            };
          });
          assert.ok(alignment, `${view}: row 0 was not rendered at the updated list top`);
          assert.ok(
            Math.abs(alignment.firstRowTop - alignment.innerTop) <= 2,
            `${view}: row 0 top (${alignment.firstRowTop}) drifted from list top (${alignment.innerTop})`
          );

          // Scroll deep past the banner and confirm rendered rows still fill the viewport.
          await page.evaluate((top) => globalThis.scrollTo(0, top + 1200), after.parentTop);
          await page.evaluate(settle);
          const coverage = await page.evaluate(() => {
            const rows = [
              ...globalThis.document.querySelectorAll('.virtual-list-inner .virtual-row')
            ];
            const tops = rows.map((row) => row.getBoundingClientRect().top);
            const bottoms = rows.map((row) => row.getBoundingClientRect().bottom);
            return {
              count: rows.length,
              minTop: Math.round(Math.min(...tops)),
              maxBottom: Math.round(Math.max(...bottoms)),
              viewportHeight: globalThis.innerHeight
            };
          });
          assert.ok(
            coverage.minTop <= 40 && coverage.maxBottom >= coverage.viewportHeight - 40,
            `${view}: rows after banner did not cover viewport: ${JSON.stringify(coverage)}`
          );
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'a filter change on a phone scrolls to the list top only when the page was scrolled below it',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const view of ['normal', 'card', 'compact']) {
        const { context, page } = await openDownloads(browser, {
          view,
          width: PHONE,
          touch: true
        });
        try {
          const initial = await page.evaluate(readListGeometry);
          const listTop = initial.parentTop;

          // Scrolled well below the list top: changing a filter returns the page to the list top.
          await page.evaluate((top) => globalThis.scrollTo(0, top + 1400), listTop);
          await page.evaluate(settle);
          await page.getByRole('radio', { name: 'Hit', exact: true }).dispatchEvent('click');
          await page.evaluate(settle);
          const afterBelow = await page.evaluate(() => Math.round(globalThis.scrollY));
          assert.ok(
            Math.abs(afterBelow - listTop) <= 4,
            `${view}: filter change below list top landed at scrollY=${afterBelow}, expected ~${listTop}`
          );

          // Scrolled above the list top: changing a filter leaves the page where it is.
          const aboveY = Math.max(0, Math.min(100, listTop - 80));
          await page.evaluate((y) => globalThis.scrollTo(0, y), aboveY);
          await page.evaluate(settle);
          const beforeAbove = await page.evaluate(() => Math.round(globalThis.scrollY));
          await page.getByRole('radio', { name: 'All', exact: true }).dispatchEvent('click');
          await page.evaluate(settle);
          const afterAbove = await page.evaluate(() => Math.round(globalThis.scrollY));
          assert.ok(
            Math.abs(afterAbove - beforeAbove) <= 2,
            `${view}: filter change above list top moved page from ${beforeAbove} to ${afterAbove}`
          );
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'at 1440 px desktop, every virtualized Downloads view keeps its inner scroll box without overscroll containment',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const view of ['normal', 'card', 'compact', 'retro']) {
        const { context, page } = await openDownloads(browser, {
          view,
          width: DESKTOP,
          touch: false
        });
        try {
          const geometry = await page.evaluate(readListGeometry);
          assert.ok(geometry, `${view}: desktop virtualized list did not render`);
          assert.ok(
            geometry.parentClass.includes('virtual-list-parent'),
            `${view}: desktop parent lost virtual-list-parent class (${geometry.parentClass})`
          );
          assert.equal(
            geometry.overflowY,
            'auto',
            `${view}: desktop parent should scroll internally`
          );
          assert.notEqual(geometry.maxHeight, 'none', `${view}: desktop parent should cap height`);
          assert.equal(
            geometry.overscrollBehaviorY,
            'auto',
            `${view}: overscroll-behavior: contain should be removed`
          );
          assert.ok(
            geometry.rowCount > 0 && geometry.rowCount < 60,
            `${view}: desktop rendered ${geometry.rowCount} rows`
          );
          assert.equal(geometry.parentHeight, 400, `${view}: box height in a 900 px high window`);

          for (const { width, height } of TALL_WINDOWS) {
            await page.setViewportSize({ width, height });
            await page.evaluate(settle);
            const tall = await page.evaluate(readListGeometry);
            const boxEnd = tall.parentTop + tall.parentHeight;
            if (tall.parentHeight <= 400 || boxEnd > height || tall.pageOverflow > 1) {
              issues.push(
                `${view} ${width}x${height}: box of ${tall.parentHeight} px ends at ${boxEnd}, page ${tall.pageOverflow} px longer than the window`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, []);
    })
);

test(
  'at 320 px narrow phone, virtualized lists follow the page without horizontal overflow',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const view of ['normal', 'card', 'compact', 'retro']) {
        const { context, page } = await openDownloads(browser, {
          view,
          width: NARROW_PHONE,
          touch: true
        });
        try {
          const geometry = await page.evaluate(readListGeometry);
          assert.ok(geometry, `${view} @320: list did not render`);
          assert.equal(geometry.maxHeight, 'none', `${view} @320: max-height should be none`);
          assert.ok(
            geometry.rowCount > 0 && geometry.rowCount < 60,
            `${view} @320: rendered ${geometry.rowCount} rows`
          );
          const overflow = await page.evaluate(() => {
            const pageOverflow =
              globalThis.document.documentElement.scrollWidth - globalThis.innerWidth;
            const badRows = [
              ...globalThis.document.querySelectorAll('.virtual-list-inner .virtual-row')
            ]
              .filter((row) => row.scrollWidth > row.clientWidth + 1)
              .map((row) => ({
                index: row.getAttribute('data-index'),
                scrollWidth: row.scrollWidth,
                clientWidth: row.clientWidth
              }));
            return { pageOverflow, badRows };
          });
          assert.ok(
            overflow.pageOverflow <= 1,
            `${view} @320: page horizontal overflow ${overflow.pageOverflow} px`
          );
          assert.deepEqual(
            overflow.badRows,
            [],
            `${view} @320: rows overflowed horizontally: ${JSON.stringify(overflow.badRows)}`
          );
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'records per-frame row render time while scrolling through the phone list',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const view of ['normal', 'compact', 'retro']) {
        const { context, page } = await openDownloads(browser, {
          view,
          width: PHONE,
          touch: true
        });
        try {
          const metrics = await page.evaluate(async () => {
            const inner = globalThis.document.querySelector('.virtual-list-inner');
            const top = Math.round(inner.getBoundingClientRect().top + globalThis.scrollY);
            const total = Math.max(1, inner.getBoundingClientRect().height);
            const steps = 20;
            const samples = [];
            const nextFrame = () =>
              new Promise((resolve) => globalThis.requestAnimationFrame(resolve));
            for (let step = 0; step <= steps; step += 1) {
              const target = top + Math.round((total * step) / steps);
              const started = globalThis.performance.now();
              globalThis.scrollTo(0, target);
              await nextFrame();
              await nextFrame();
              samples.push(globalThis.performance.now() - started);
            }
            const avgMs = samples.reduce((sum, value) => sum + value, 0) / samples.length;
            const maxMs = Math.max(...samples);
            return {
              avgMs: Math.round(avgMs * 10) / 10,
              maxMs: Math.round(maxMs * 10) / 10,
              steps: samples.length
            };
          });
          console.log(
            `scroll-frame-render ${view} @390: avg=${metrics.avgMs}ms max=${metrics.maxMs}ms (${metrics.steps} steps)`
          );
        } finally {
          await context.close();
        }
      }
    })
);

// While the page waits for its first answer it stands as it will stand once the rows are there:
// the speed card, the toolbar, the page bar, the first row and the list's lower edge keep their
// places, and only the rows are gray.

const t = translator('en');

/** The page's own gray rows; the Dashboard, which shows first, keeps hidden ones in its cards. */
const LOADING_ROWS = 'main .skeleton-shimmer >> visible=true';

/** The Downloads page's rows, held until the test lets them go. */
const heldRows = () => heldRoute(downloadsRoute(), { hold: under('/api/downloads/retro') });

/** Runs in the page: where each part of the page stands, and the drawn rows of the list's box. */
const readPlaces = () => {
  const { document, scrollY } = globalThis;
  const edges = (element) => {
    if (!element) return null;
    const rect = element.getBoundingClientRect();
    return { top: rect.top + scrollY, bottom: rect.bottom + scrollY };
  };
  const box = document.querySelector('.virtual-list-parent');
  const headers = [...document.querySelectorAll('.retro-table-container [data-header]')];
  const rows = [...(box?.querySelectorAll('.virtual-row, .virtual-list-loading > *') ?? [])];
  return {
    speedCard: edges(document.querySelector('.downloads-header')),
    toolbar: edges(document.querySelector('#downloads-settings-panel')?.parentElement),
    pageBar: edges(document.querySelector('.pagination-sticky > div')),
    firstRow: rows.length ? { top: edges(rows[0]).top } : null,
    listEnd: box ? { bottom: edges(box).bottom } : null,
    listHeight: box ? { height: box.getBoundingClientRect().height } : null,
    // The card inside a row that keeps its space below it, else the row itself.
    grayRows: [...document.querySelectorAll('.virtual-list-loading > *')]
      .map((row) => edges(row.querySelector('.dl-card, .card-grid-item') ?? row))
      .filter((row) => row.top < edges(box).bottom - 1),
    lastColumn: headers.length ? { right: headers.at(-1).getBoundingClientRect().right } : null
  };
};

/** Each part of `before` that is missing or stands more than 1 px elsewhere in `after`. */
const moved = (where, before, after, parts) =>
  parts.flatMap((part) => {
    if (!before[part] || !after[part]) {
      return [
        `${where}: ${part} is ${before[part] ? 'drawn' : 'missing'} while loading and ${after[part] ? 'drawn' : 'missing'} once loaded`
      ];
    }
    return Object.keys(before[part]).flatMap((edge) =>
      Math.abs(before[part][edge] - after[part][edge]) <= 1
        ? []
        : [
            `${where}: the ${edge} of ${part} is at ${Math.round(before[part][edge])} px while loading and at ${Math.round(after[part][edge])} px once loaded`
          ]
    );
  });

test(
  'while the first answer is out, the page stands where it stands once the rows are there',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const view of ['normal', 'card', 'compact', 'retro']) {
        for (const { width, height } of TALL_WINDOWS) {
          const where = `${view} ${width}x${height}`;
          const held = heldRows();
          const { context, page } = await openDownloads(browser, {
            view,
            width,
            route: held.route,
            shown: LOADING_ROWS
          });
          try {
            await page.setViewportSize({ width, height });
            if (view === 'retro') await page.locator('.retro-table-container').waitFor();
            await page.evaluate(settle);
            const loading = await page.evaluate(readPlaces);
            await held.release(downloadsRoute());
            await page.locator('.virtual-list-inner').waitFor();
            await page.evaluate(settle);
            const loaded = await page.evaluate(readPlaces);

            const parts = ['speedCard', 'toolbar', 'firstRow', 'listEnd'];
            if (view === 'retro') parts.push('pageBar', 'lastColumn');
            issues.push(...moved(where, loading, loaded, parts));
            const boxEnd = loaded.listEnd.bottom;
            const lastRow = Math.max(...loading.grayRows.map((row) => row.bottom));
            if (Math.abs(lastRow - boxEnd) > 1) {
              issues.push(
                `${where}: the last of ${loading.grayRows.length} gray rows ends at ${Math.round(lastRow)} px, the list at ${Math.round(boxEnd)} px`
              );
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(issues, []);
    })
);

test(
  'with 50 rows per page, the page bar and the first row stand where they stand once loaded',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const held = heldRows();
      const { context, page } = await openDownloads(browser, {
        view: 'normal',
        width: DESKTOP,
        stored: { lancache_downloads_items: '50' },
        route: held.route,
        shown: LOADING_ROWS
      });
      try {
        const loading = await page.evaluate(readPlaces);
        await held.release(downloadsRoute());
        const firstCard = page.locator('main .section-divider').first();
        await firstCard.waitFor();
        await page.evaluate(settle);
        const loaded = await page.evaluate(readPlaces);
        loaded.firstRow = {
          top: await firstCard.evaluate(
            (element) => element.getBoundingClientRect().top + globalThis.scrollY
          )
        };
        assert.deepEqual(
          moved('normal, 50 per page', loading, loaded, [
            'speedCard',
            'toolbar',
            'pageBar',
            'firstRow'
          ]),
          []
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'a list with few rows or none leaves the toolbar in place, and an empty one says why in the full box',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const failedRead = (route) =>
        under('/api/downloads/retro')(new URL(route.request().url()))
          ? route.fulfill({ status: 500, json: {} })
          : downloadsRoute()(route);
      const answersOf = {
        three: downloadsRoute({}, 3),
        none: downloadsRoute({}, 0),
        failed: failedRead
      };
      const issues = [];
      const emptyText = t('downloads.tab.emptyRecorded');
      for (const view of ['normal', 'retro']) {
        for (const [name, answer] of Object.entries(answersOf)) {
          const where = `${view}, ${name}`;
          const held = heldRows();
          const { context, page } = await openDownloads(browser, {
            view,
            width: DESKTOP,
            route: held.route,
            shown: LOADING_ROWS
          });
          try {
            await page.setViewportSize(TALL_WINDOWS[0]);
            if (view === 'retro') await page.locator('.retro-table-container').waitFor();
            await page.evaluate(settle);
            const loading = await page.evaluate(readPlaces);
            await held.release(answer);
            await waitFor(
              async () =>
                (await page.locator(LOADING_ROWS).count()) === 0 &&
                ((await page
                  .locator('main [data-download-group-id], main .retro-table-container [data-row]')
                  .count()) > 0 ||
                  (await page.getByText(emptyText, { exact: true }).count()) > 0 ||
                  (await page.locator('main [role="alert"]').count()) > 0),
              `${where}: the list never settled after releasing the read`
            );
            await page.waitForTimeout(600);
            await page.evaluate(settle);
            const loaded = await page.evaluate(readPlaces);
            issues.push(...moved(where, loading, loaded, ['speedCard', 'toolbar']));
            const texts = await page.getByText(emptyText, { exact: true }).count();
            const errors = await page.locator('main [role="alert"]').count();
            if (texts !== (name === 'none' ? 1 : 0)) {
              issues.push(`${where}: the empty text shows ${texts} times`);
            }
            if (errors !== (name === 'failed' ? 1 : 0)) {
              issues.push(`${where}: ${errors} error boxes show`);
            }
            if (name === 'none') {
              // The retro table keeps its height too, and moves up by the page bar that goes.
              issues.push(
                ...moved(where, loading, loaded, [view === 'normal' ? 'listEnd' : 'listHeight'])
              );
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(issues, []);
    })
);

test(
  'a saved client group is asked for once, by its addresses, after the groups are known',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      for (const view of ['normal', 'retro']) {
        const asked = [];
        const rows = downloadsRoute();
        const counted = (route) => {
          const url = new URL(route.request().url());
          // "All" is read in several pages, so the first page of each read counts it once.
          if (url.pathname === '/api/downloads/retro' && url.searchParams.get('page') === '1') {
            asked.push(url.searchParams.get('client'));
          }
          return rows(route);
        };
        const held = heldRoute(counted, { hold: under('/api/client-groups') });
        const { context, page } = await openDownloads(browser, {
          view,
          width: DESKTOP,
          stored: { lancache_downloads_client: 'group-1' },
          route: held.route,
          shown: '.downloads-header'
        });
        try {
          await page.waitForTimeout(600);
          assert.deepEqual(asked, [], `${view}: rows were asked for before the groups were known`);
          await held.release(counted);
          await page.locator('.virtual-list-inner').waitFor();
          await page.evaluate(settle);
          assert.deepEqual(asked, ['192.168.1.30'], view);
        } finally {
          await context.close();
        }
      }
    })
);

/** Runs in the page: the left edge and the width of the first three loaded cards. */
const cardPlaces = () =>
  [...globalThis.document.querySelectorAll('.card-grid-item:not(.virtual-list-loading *)')]
    .slice(0, 3)
    .map((card) => {
      const { left, width } = card.getBoundingClientRect();
      return { left, width };
    });

test(
  'a card list of more than 200 groups stands in the same columns as a shorter one',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const size of ['small', 'medium', 'large']) {
        const read = { long: {}, short: {} };
        for (const [list, route] of [
          ['long', downloadsRoute()],
          ['short', downloadsRoute({}, 3)]
        ]) {
          const { context, page } = await openDownloads(browser, {
            view: 'card',
            width: PHONE,
            stored: { lancache_downloads_card_size: size },
            route,
            shown: '.card-grid-item:not(.virtual-list-loading *)'
          });
          try {
            for (const width of [PHONE, 630, DESKTOP]) {
              await resize(page, width);
              read[list][width] = await page.evaluate(cardPlaces);
            }
          } finally {
            await context.close();
          }
        }
        for (const width of [PHONE, 630, DESKTOP]) {
          const [long, short] = [read.long[width], read.short[width]];
          assert.equal(short.length, 3, `${size} ${width} px: the short list draws three cards`);
          const apart = short.some(
            (card, index) =>
              Math.abs(card.left - long[index].left) > 1 ||
              Math.abs(card.width - long[index].width) > 1
          );
          if (apart) {
            const places = (cards) =>
              cards
                .map(({ left, width: wide }) => `${Math.round(left)}+${Math.round(wide)}`)
                .join(', ');
            issues.push(
              `${size} ${width} px: the cards stand at ${places(long)} in the long list and at ${places(short)} in the short one`
            );
          }
        }
      }
      assert.deepEqual(issues, []);
    })
);

/** Runs in the page: how far each drawn row starts from the end of the one before it. */
const rowOffsets = () => {
  const rows = [...globalThis.document.querySelectorAll('.virtual-list-inner .virtual-row')].map(
    (row) => row.getBoundingClientRect()
  );
  return rows.slice(1).map((row, index) => Math.round(row.top - rows[index].bottom));
};

test(
  'each row of a long list starts where the one before it ends, after every change of the window and of the card size',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const view of ['normal', 'card', 'compact', 'retro']) {
        const { context, page } = await openDownloads(browser, { view, width: DESKTOP });
        const readRows = async (step) => {
          await page.evaluate(settle);
          const offsets = await page.evaluate(rowOffsets);
          assert.ok(offsets.length > 0, `${view}, ${step}: fewer than two rows are drawn`);
          if (offsets.some((offset) => Math.abs(offset) > 1)) {
            issues.push(`${view}, ${step}: the rows stand ${offsets.join(', ')} px apart`);
          }
        };
        try {
          await readRows('opened at 1440 px');
          for (const width of [1024, 768, 640, PHONE]) {
            await resize(page, width);
            await readRows(`made narrower to ${width} px`);
          }
          await page.setViewportSize({ width: 844, height: PHONE });
          await readRows('phone turned on its side');
          await resize(page, PHONE);
          await readRows('phone turned back');
          await resize(page, DESKTOP);
          await readRows('back at 1440 px');
          if (view === 'card') {
            await page
              .getByRole('button', { name: t('common.moreActions'), exact: true })
              .locator('visible=true')
              .click();
            await page.getByText(t('downloads.tab.tooltips.settings'), { exact: true }).click();
            for (const size of ['small', 'large']) {
              await page
                .locator('#downloads-settings-panel')
                .getByRole('radio', {
                  name: t(`downloads.tab.display.cardSizeOptions.${size}`),
                  exact: true
                })
                .click();
              await readRows(`${size} cards picked`);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, []);
    })
);
