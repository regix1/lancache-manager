import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, buildBatch, idleSpeeds } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Both Dashboard cards at 1440 px in the built app (run `npm run build` first) with 20 services and
// 32 downloads: each list overflows and draws its scroll rail, really scrolls to its middle, and at
// the top and in the middle its content keeps at least 8 px from the rail. Measuring only when the
// list overflows and a rail is found would let a layout that stops the overflow, or a renamed
// rail, pass without a check, so both are asserted first.

const LISTS = [
  {
    label: 'Service Analytics',
    scroller: '.service-chart-panel .legend-scroll',
    item: '.legend-item',
    right: '.legend-value'
  },
  {
    label: 'Recent Downloads',
    scroller: '.recent-downloads-panel .rdl-scroll',
    item: '.rdl-row',
    right: '.rdl-row-figure'
  }
];
const RAIL_GAP_PX = 8;

const readRail = ({ scroller, item, right, middle }) => {
  const root = globalThis.document.querySelector(scroller);
  const viewport = root?.querySelector(':scope > .csb-viewport');
  if (!viewport) return { found: false };
  viewport.scrollTop = middle ? Math.floor((viewport.scrollHeight - viewport.clientHeight) / 2) : 0;
  const track = root.querySelector('.csb-track--rail, .csb-track--float');
  const railLeft = track?.getBoundingClientRect().left;
  const viewportTop = viewport.getBoundingClientRect().top;
  const viewportBottom = viewport.getBoundingClientRect().bottom;
  // Rows in view at this scroll position, so the middle pass reads rows the top pass did not.
  const shown = [...viewport.querySelectorAll(item)].filter((row) => {
    const box = row.getBoundingClientRect();
    return box.bottom > viewportTop && box.top < viewportBottom;
  });
  return {
    found: true,
    overflows: viewport.scrollHeight > viewport.clientHeight + 1,
    scrollTop: viewport.scrollTop,
    track: Boolean(track && track.getBoundingClientRect().height > 0),
    rows: shown.length,
    gaps: shown.map(
      (row) => railLeft - (row.querySelector(right) ?? row).getBoundingClientRect().right
    )
  };
};

test(
  'both Dashboard lists overflow, show a rail, scroll to the middle and keep 8 px from the rail at 1440 px',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 20, downloadsCount: 32, gamesCount: 20 });
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: server({
          ...adminAnswers,
          '/api/dashboard/batch': batch,
          '/api/speeds/current': idleSpeeds,
          '/api/games/detect/cached': batch.detection
        }),
        tab: 'dashboard',
        shown: '.recent-downloads-panel .rdl-row'
      });
      try {
        await page.evaluate(settle);
        for (const list of LISTS) {
          for (const middle of [false, true]) {
            const where = `${list.label} ${middle ? 'mid-scroll' : 'top'}`;
            const rail = await page.evaluate(readRail, { ...list, middle });
            assert.ok(rail.found, `${where}: list viewport not found`);
            assert.ok(
              rail.overflows,
              `${where}: the list does not overflow, so its rail is never measured`
            );
            assert.ok(rail.track, `${where}: no scroll rail drawn`);
            if (middle) assert.ok(rail.scrollTop > 0, `${where}: the list did not scroll`);
            assert.ok(rail.rows > 0, `${where}: no row in view`);
            const nearest = Math.min(...rail.gaps);
            assert.ok(
              nearest >= RAIL_GAP_PX - 0.5,
              `${where}: content ${nearest.toFixed(1)}px from the rail, under ${RAIL_GAP_PX}px`
            );
          }
        }
      } finally {
        await context.close();
      }
    });
  }
);
