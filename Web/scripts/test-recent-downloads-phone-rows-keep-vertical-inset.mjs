import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, openDemo } from './downloads-demo.mjs';
import { adminAnswers, buildBatch, idleSpeeds, measureWellEdges } from './live-refetch-harness.mjs';
import { CARD as ANALYTICS_CARD } from './service-analytics-page.mjs';
import { openTab, resize, showCardTab, showing, showTab } from './tab-page.mjs';
import { declaredValue, server, settle, withBrowser } from './transpile-module.mjs';

// On phones the Recent Downloads rows drop only their side padding to the compact gap; the room
// above the first row's content and below the last row's content stays the list row inset
// (`--list-row-inset`) the wider cards use, within 2 px, in the default, detailed and Active views
// at 320 and 390 px. Runs only with PLAYWRIGHT_PATH set.

const PHONE_WIDTHS = [320, 390];
const GAP_TOLERANCE_PX = 2;
// The card inner width at or below which the rows use the compact side gap
// (`recent-downloads.css`, `@container (max-width: 419.98px)`).
const COMPACT_CARD_PX = 420;
const DETAILED_KEY = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).RECENT_DOWNLOADS_DETAILED;

/**
 * The well's room above the first row's content and below the last row's, and the inset token in
 * px; `null` when the well or its rows are not drawn.
 */
const readVerticalRoom = async (page) => {
  const { innerWidth, downloads } = await page.evaluate(measureWellEdges, {
    analyticsCard: ANALYTICS_CARD,
    downloadsCard: CARD
  });
  if (!downloads) return null;
  const inset = await page.evaluate((card) => {
    const well = globalThis.document.querySelector(card).querySelector('.rdl-well');
    const probe = globalThis.document.createElement('div');
    probe.style.paddingTop = 'var(--list-row-inset)';
    well.append(probe);
    const value = parseFloat(globalThis.getComputedStyle(probe).paddingTop);
    probe.remove();
    return value;
  }, CARD);
  const { cardWidth, topGap, bottomGap } = downloads;
  return { innerWidth, cardWidth, inset, topGap, bottomGap };
};

/** Measures `page` at each phone width and pushes every gap off the inset onto `failures`. */
const checkPhoneRoom = async (page, label, failures) => {
  for (const width of PHONE_WIDTHS) {
    await resize(page, width);
    await page.evaluate(settle);
    const room = await readVerticalRoom(page);
    if (!room) {
      failures.push(`${label} @ ${width}px: well or rows did not render`);
      continue;
    }
    assert.equal(room.innerWidth, width, `viewport width mismatch for ${width}`);
    assert.ok(room.cardWidth <= COMPACT_CARD_PX, `${label} @ ${width}px: card is not phone width`);
    for (const [edge, gap] of [
      ['top', room.topGap],
      ['bottom', room.bottomGap]
    ]) {
      if (Math.abs(gap - room.inset) > GAP_TOLERANCE_PX) {
        failures.push(
          `${label} @ ${width}px: ${edge} gap ${gap}px differs from the row inset ${room.inset}px`
        );
      }
    }
  }
};

test(
  'on phones the Recent Downloads list keeps the row inset above its first row and below its last row',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const failures = [];
      const shortBatch = buildBatch({ servicesCount: 1, downloadsCount: 2, gamesCount: 1 });
      for (const detailed of [false, true]) {
        const { context, page } = await openTab(browser, {
          width: 390,
          language: 'en',
          stored: { lancache_time_range: 'live', [DETAILED_KEY]: String(detailed) },
          route: server({
            ...adminAnswers,
            '/api/dashboard/batch': shortBatch,
            '/api/speeds/current': idleSpeeds,
            '/api/games/detect/cached': shortBatch.detection
          }),
          tab: 'dashboard',
          shown: `${CARD} .rdl-row`
        });
        try {
          await checkPhoneRoom(page, detailed ? 'detailed' : 'default', failures);
        } finally {
          await context.close();
        }
      }

      const { context, page } = await openDemo(browser, { width: 390 });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, `${CARD} .rdl-row`)),
          'Demo Dashboard Recent Downloads did not render'
        );
        await showCardTab(page, CARD, 'dashboard.downloadsPanel.active');
        await checkPhoneRoom(page, 'Active', failures);
      } finally {
        await context.close();
      }

      assert.deepEqual(failures, [], `Recent Downloads phone row room:\n${failures.join('\n')}`);
    });
  }
);
