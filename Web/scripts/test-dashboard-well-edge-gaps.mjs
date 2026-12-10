import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD as DOWNLOADS_CARD, openDemo } from './downloads-demo.mjs';
import { adminAnswers, buildBatch, idleSpeeds, measureWellEdges } from './live-refetch-harness.mjs';
import { CARD as ANALYTICS_CARD, showView } from './service-analytics-page.mjs';
import { openTab, resize, showCardTab, showing, showTab } from './tab-page.mjs';
import { declaredValue, server, settle, withBrowser } from './transpile-module.mjs';

// Dashboard inner well edge gaps across Service Analytics (all five views) and Recent Downloads
// (default, detailed, and Active views) at 320, 390, 1024, 1180, and 1440 px:
// - The bottom gap below the last row's content (including the last legend share bar, read at the
//   end of the scroll when the legend scrolls) matches the top gap above the first row and the
//   well's side gap within 2 px.
// - On phones, where Recent Downloads uses compact 8 px side padding, vertical top and bottom gaps
//   stay symmetric and at least as wide as the side gap.
// Runs only with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const WIDTHS = [320, 390, 1024, 1180, 1440];
const DONUT_VIEWS = ['service', 'bandwidth', 'misses', 'games'];
const GAP_TOLERANCE_PX = 2;
const DETAILED_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).RECENT_DOWNLOADS_DETAILED;

const checkSymmetricEdges = (label, metrics, failures, { compactSides = false } = {}) => {
  if (!metrics) {
    failures.push(`${label}: well or rows did not render`);
    return;
  }
  const { topGap, bottomGap, leftGap } = metrics;
  if (topGap === null || bottomGap === null || leftGap === null) {
    failures.push(`${label}: missing gap measurement (${JSON.stringify(metrics)})`);
    return;
  }
  if (Math.abs(bottomGap - topGap) > GAP_TOLERANCE_PX) {
    failures.push(
      `${label}: bottom gap ${bottomGap}px differs from top gap ${topGap}px by more than ${GAP_TOLERANCE_PX}px`
    );
  }
  if (compactSides) {
    if (topGap < leftGap - GAP_TOLERANCE_PX || bottomGap < leftGap - GAP_TOLERANCE_PX) {
      failures.push(
        `${label}: vertical gaps (${topGap}px / ${bottomGap}px) smaller than side gap ${leftGap}px`
      );
    }
    return;
  }
  if (Math.abs(bottomGap - leftGap) > GAP_TOLERANCE_PX) {
    failures.push(
      `${label}: bottom gap ${bottomGap}px differs from side gap ${leftGap}px by more than ${GAP_TOLERANCE_PX}px`
    );
  }
  if (Math.abs(topGap - leftGap) > GAP_TOLERANCE_PX) {
    failures.push(
      `${label}: top gap ${topGap}px differs from side gap ${leftGap}px by more than ${GAP_TOLERANCE_PX}px`
    );
  }
};

test(
  'Service Analytics list rows keep symmetric outer top, bottom, and side gaps across views and widths',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];

      // 1-service batch matches a single-service card where the bottom border directly hugs row 1.
      const singleBatch = buildBatch({ servicesCount: 1, downloadsCount: 2, gamesCount: 1 });
      const { context: singleCtx, page: singlePage } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_time_range: 'live' },
        route: server({
          ...adminAnswers,
          '/api/dashboard/batch': singleBatch,
          '/api/speeds/current': idleSpeeds,
          '/api/games/detect/cached': singleBatch.detection
        }),
        tab: 'dashboard',
        shown: `${ANALYTICS_CARD} .legend-item`
      });
      try {
        for (const view of DONUT_VIEWS) {
          await showView(singlePage, view);
          for (const width of WIDTHS) {
            await resize(singlePage, width);
            await singlePage.evaluate(settle);
            const m = await singlePage.evaluate(measureWellEdges, {
              analyticsCard: ANALYTICS_CARD,
              downloadsCard: DOWNLOADS_CARD
            });
            assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
            if (width === 320 && m.pageOverflow) {
              failures.push(`1svc ${view} @ 320px: horizontal page overflow`);
            }
            checkSymmetricEdges(`1svc ${view} @ ${width}px`, m.legend, failures);
          }
        }

        await showView(singlePage, 'hitRatio');
        for (const width of WIDTHS) {
          await resize(singlePage, width);
          await singlePage.evaluate(settle);
          const m = await singlePage.evaluate(measureWellEdges, {
            analyticsCard: ANALYTICS_CARD,
            downloadsCard: DOWNLOADS_CARD
          });
          assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
          checkSymmetricEdges(`1svc Compare @ ${width}px`, m.compare, failures);
        }
      } finally {
        await singleCtx.close();
      }

      // Demo Mode (7 services): outer edge symmetry, with the bottom read at the end of the scroll
      // where the list scrolls inside the capped desktop body.
      const { context: demoCtx, page: demoPage } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(demoPage, 'dashboard', showing(demoPage, `${ANALYTICS_CARD} .legend-item`)),
          'Demo Dashboard Service Analytics did not render legend items'
        );
        for (const width of WIDTHS) {
          await resize(demoPage, width);
          await demoPage.evaluate(settle);
          const m = await demoPage.evaluate(measureWellEdges, {
            analyticsCard: ANALYTICS_CARD,
            downloadsCard: DOWNLOADS_CARD
          });
          assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
          checkSymmetricEdges(`Demo Services @ ${width}px`, m.legend, failures);
        }
      } finally {
        await demoCtx.close();
      }

      assert.deepEqual(
        failures,
        [],
        `Service Analytics well edge gaps out of tolerance:\n${failures.join('\n')}`
      );
    });
  }
);

test(
  'Recent Downloads list rows keep symmetric outer top, bottom, and side gaps in default, detailed, and active views',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];
      const shortBatch = buildBatch({ servicesCount: 1, downloadsCount: 2, gamesCount: 1 });

      for (const detailed of [false, true]) {
        const mode = detailed ? 'detailed' : 'default';
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_time_range: 'live', [DETAILED_KEY]: String(detailed) },
          route: server({
            ...adminAnswers,
            '/api/dashboard/batch': shortBatch,
            '/api/speeds/current': idleSpeeds,
            '/api/games/detect/cached': shortBatch.detection
          }),
          tab: 'dashboard',
          shown: `${DOWNLOADS_CARD} .rdl-row`
        });
        try {
          for (const width of WIDTHS) {
            await resize(page, width);
            await page.evaluate(settle);
            const m = await page.evaluate(measureWellEdges, {
              analyticsCard: ANALYTICS_CARD,
              downloadsCard: DOWNLOADS_CARD
            });
            assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
            checkSymmetricEdges(`RDL ${mode} @ ${width}px`, m.downloads, failures, {
              compactSides: (m.downloads?.cardWidth ?? 0) <= 420
            });
          }
        } finally {
          await context.close();
        }
      }

      // Demo Mode Active tab (3 active downloads, non-scrolling).
      const { context: activeCtx, page: activePage } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(activePage, 'dashboard', showing(activePage, `${DOWNLOADS_CARD} .rdl-row`)),
          'Demo Dashboard Recent Downloads did not render'
        );
        await showCardTab(activePage, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
        for (const width of WIDTHS) {
          await resize(activePage, width);
          await activePage.evaluate(settle);
          const m = await activePage.evaluate(measureWellEdges, {
            analyticsCard: ANALYTICS_CARD,
            downloadsCard: DOWNLOADS_CARD
          });
          assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
          checkSymmetricEdges(`RDL Active @ ${width}px`, m.downloads, failures, {
            compactSides: (m.downloads?.cardWidth ?? 0) <= 420
          });
        }
      } finally {
        await activeCtx.close();
      }

      assert.deepEqual(
        failures,
        [],
        `Recent Downloads well edge gaps out of tolerance:\n${failures.join('\n')}`
      );
    });
  }
);

test(
  'Light theme keeps the same Dashboard well edge gaps at 390 and 1440 px',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];
      const { context, page } = await openDemo(browser, { width: 1440, theme: 'light-default' });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, `${ANALYTICS_CARD} .legend-item`)),
          'Light theme Dashboard did not render'
        );
        await showCardTab(page, DOWNLOADS_CARD, 'dashboard.downloadsPanel.active');
        for (const width of [390, 1440]) {
          await resize(page, width);
          await page.evaluate(settle);
          const m = await page.evaluate(measureWellEdges, {
            analyticsCard: ANALYTICS_CARD,
            downloadsCard: DOWNLOADS_CARD
          });
          assert.equal(m.innerWidth, width, `viewport width mismatch for ${width}`);
          checkSymmetricEdges(`Light Services @ ${width}px`, m.legend, failures);
          checkSymmetricEdges(`Light RDL Active @ ${width}px`, m.downloads, failures, {
            compactSides: (m.downloads?.cardWidth ?? 0) <= 420
          });
        }
      } finally {
        await context.close();
      }

      assert.deepEqual(
        failures,
        [],
        `Light theme Dashboard well edge gaps out of tolerance:\n${failures.join('\n')}`
      );
    });
  }
);
