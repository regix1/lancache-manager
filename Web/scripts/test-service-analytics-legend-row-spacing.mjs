import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { adminAnswers, buildBatch, idleSpeeds, measureWellEdges } from './live-refetch-harness.mjs';
import { CARD as ANALYTICS_CARD, openDashboard, showView } from './service-analytics-page.mjs';
import { openTab, resize, showing, showTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Service Analytics legend list rows across all four donut views (Services, Cache Hits, Cache
// Misses, Games), widths (320, 390, 1024, 1180, 1280, 1366, 1440 px), and dark/light themes:
// - Every row keeps the same gap below its progress bar (.legend-meter) as the last row.
// - Every row keeps the same top gap above its label as the first row.
// - Both row gaps and the well's outer top/bottom edges match the well's side inset within 2 px.
// Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const ALL_WIDTHS = [320, 390, 1024, 1180, 1280, 1366, 1440];
const COMPACT_WIDTHS = [320, 390, 1024, 1180, 1280, 1366, 1440];
const DONUT_VIEWS = ['service', 'bandwidth', 'misses', 'games'];
const ROW_EQUALITY_PX = 1;
const EDGE_TOLERANCE_PX = 2;

/** The page's well edges and the Service Analytics legend's rows, measured in the page. */
const measureLegend = (page) => page.evaluate(measureWellEdges, { analyticsCard: ANALYTICS_CARD });

const checkRowSpacing = (label, legend, failures) => {
  if (!legend) {
    failures.push(`${label}: legend well or rows did not render`);
    return;
  }
  const { rows, topGap, bottomGap, leftGap } = legend;
  if (rows.length < 2) {
    failures.push(`${label}: expected at least 2 rows to compare, got ${rows.length}`);
    return;
  }
  if (topGap === null || bottomGap === null || leftGap === null) {
    failures.push(`${label}: missing well edge measurement`);
    return;
  }

  const lastBarGap = rows.at(-1).barToBottom;
  const firstTopGap = rows[0].topToLabel;

  for (const row of rows) {
    if (row.barToBottom === null || row.topToLabel === null) {
      failures.push(`${label} row ${row.index}: missing label or bar measurement`);
      continue;
    }
    if (Math.abs(row.barToBottom - lastBarGap) > ROW_EQUALITY_PX) {
      failures.push(
        `${label} row ${row.index}: bar-to-bottom gap ${row.barToBottom}px differs from last row ${lastBarGap}px`
      );
    }
    if (Math.abs(row.topToLabel - firstTopGap) > ROW_EQUALITY_PX) {
      failures.push(
        `${label} row ${row.index}: top-to-label gap ${row.topToLabel}px differs from first row ${firstTopGap}px`
      );
    }
    if (Math.abs(row.barToBottom - leftGap) > EDGE_TOLERANCE_PX) {
      failures.push(
        `${label} row ${row.index}: bar-to-bottom gap ${row.barToBottom}px differs from side gap ${leftGap}px by more than ${EDGE_TOLERANCE_PX}px`
      );
    }
    if (Math.abs(row.topToLabel - leftGap) > EDGE_TOLERANCE_PX) {
      failures.push(
        `${label} row ${row.index}: top-to-label gap ${row.topToLabel}px differs from side gap ${leftGap}px by more than ${EDGE_TOLERANCE_PX}px`
      );
    }
  }

  if (Math.abs(topGap - leftGap) > EDGE_TOLERANCE_PX) {
    failures.push(`${label}: outer top gap ${topGap}px differs from side gap ${leftGap}px`);
  }
  if (Math.abs(bottomGap - leftGap) > EDGE_TOLERANCE_PX) {
    failures.push(`${label}: outer bottom gap ${bottomGap}px differs from side gap ${leftGap}px`);
  }
};

test(
  'Service Analytics legend rows keep equal bar-to-bottom and top spacing across every donut view and width',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];
      const { context, page } = await openDashboard(browser);
      try {
        for (const view of DONUT_VIEWS) {
          await showView(page, view);
          for (const width of ALL_WIDTHS) {
            await resize(page, width);
            await page.evaluate(settle);
            const measured = await measureLegend(page);
            assert.ok(measured.legend, `Demo ${view} @ ${width}px: legend did not render`);
            assert.equal(measured.innerWidth, width, `viewport width mismatch for ${width}`);
            if (width === 320 && measured.pageOverflow) {
              failures.push(`Demo ${view} @ 320px: horizontal page overflow`);
            }
            checkRowSpacing(`Demo ${view} @ ${width}px`, measured.legend, failures);
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        failures,
        [],
        `Service Analytics legend row spacing inconsistent:\n${failures.join('\n')}`
      );
    });
  }
);

test(
  'Non-scrolling three-service legend keeps equal row bar spacing and symmetric well edges at every width',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];
      const threeBatch = buildBatch({ servicesCount: 3, downloadsCount: 2, gamesCount: 3 });
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: server({
          ...adminAnswers,
          '/api/dashboard/batch': threeBatch,
          '/api/speeds/current': idleSpeeds,
          '/api/games/detect/cached': threeBatch.detection
        }),
        tab: 'dashboard',
        shown: `${ANALYTICS_CARD} .legend-item`
      });
      try {
        for (const width of COMPACT_WIDTHS) {
          await resize(page, width);
          await page.evaluate(settle);
          const measured = await measureLegend(page);
          assert.ok(measured.legend, `3svc @ ${width}px: legend did not render`);
          assert.equal(measured.innerWidth, width, `viewport width mismatch for ${width}`);
          if (measured.legend.scrolls) {
            failures.push(`3svc @ ${width}px: 3-service legend scrolled unexpectedly`);
          }
          checkRowSpacing(`3svc @ ${width}px`, measured.legend, failures);
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        failures,
        [],
        `Three-service legend row spacing inconsistent:\n${failures.join('\n')}`
      );
    });
  }
);

test(
  'Light theme keeps equal bar-to-bottom and top spacing on every Service Analytics legend row',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];
      const { context, page } = await openDemo(browser, { width: 1440, theme: 'light-default' });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, `${ANALYTICS_CARD} .legend-item`)),
          'Light theme Dashboard Service Analytics did not render legend items'
        );
        for (const width of COMPACT_WIDTHS) {
          await resize(page, width);
          await page.evaluate(settle);
          const measured = await measureLegend(page);
          assert.ok(measured.legend, `Light @ ${width}px: legend did not render`);
          assert.equal(measured.innerWidth, width, `viewport width mismatch for ${width}`);
          checkRowSpacing(`Light @ ${width}px`, measured.legend, failures);
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        failures,
        [],
        `Light theme Service Analytics legend row spacing inconsistent:\n${failures.join('\n')}`
      );
    });
  }
);
