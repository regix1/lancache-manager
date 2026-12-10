import assert from 'node:assert/strict';
import test from 'node:test';
import { downloadsRoute, TOTAL } from './live-refetch-harness.mjs';
import { assertDragsScrollPage, openTab, touchBrowser } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// On a phone (below 1024 px), the Downloads page lists (Normal, Card grid, Compact, and Retro
// above 100 rows) follow the page scroll via window virtualization instead of sitting inside a
// 400 px inner box that captures every finger drag. On desktop (1024 px and up), the inner box
// stays. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is ready.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const PHONE = 390;
const NARROW_PHONE = 320;
const DESKTOP = 1440;

const openDownloads = async (browser, { view, width, touch = false }) => {
  const result = await openTab(touch ? touchBrowser(browser) : browser, {
    width,
    language: 'en',
    stored: {
      lancache_downloads_view_mode: view,
      lancache_downloads_items: '0',
      lancache_downloads_items_retro: '100'
    },
    route: downloadsRoute(),
    tab: 'downloads',
    shown: '.virtual-list-inner',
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
    scrollY: Math.round(globalThis.scrollY)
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
        } finally {
          await context.close();
        }
      }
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
