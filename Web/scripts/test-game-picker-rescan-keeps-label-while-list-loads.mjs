import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardBatch } from './live-refetch-harness.mjs';
import { LIVE, reach, under } from './loading-pieces-harness.mjs';
import { SESSION_ID, prefillAnswers, steamHubRoute } from './prefill-page.mjs';
import { resize } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Steam prefill game picker of the built app (run `npm run build` first), opened with Select
// Apps while its game list is still loading. Nobody clicked Rescan, so the green Rescan button
// beside "Import App IDs" keeps its label on screen; it drew only a spinner with no label, a
// button a person cannot name. Read at 320, 390, 1024 and 1440 px. Runs only with
// PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const WIDTHS = [320, 390, 1024, 1440];
const RESCAN = translator('en')('prefill.gameSelection.rescan');

const pickerLoading = {
  tab: 'prefill',
  stored: { ...LIVE, 'lancache-selected-service': 'steam' },
  stub: { ...prefillAnswers(), '/api/dashboard/batch': dashboardBatch() },
  hold: under(`/api/steam-daemon/sessions/${SESSION_ID}/games`),
  wrap: steamHubRoute,
  shown: '.prefill-log-card',
  act: async (page) => {
    await page.getByRole('button', { name: 'Select Apps' }).first().click();
    await page.locator('[role="dialog"] .skeleton-shimmer').first().waitFor({ state: 'visible' });
  }
};

/**
 * Runs in the page: whether the dialog's button named `name` paints its label, read from the
 * label text's own color and from whether anything between it and the button hides it.
 */
const labelPainted = (name) => {
  const button = [...globalThis.document.querySelectorAll('[role="dialog"] button')].find(
    (candidate) => candidate.textContent.trim() === name
  );
  if (!button) return null;
  const walker = globalThis.document.createTreeWalker(button, globalThis.NodeFilter.SHOW_TEXT);
  const text = walker.nextNode();
  const holder = text.parentElement;
  const color = globalThis.getComputedStyle(holder).color;
  let hidden = false;
  for (let up = holder; up && up !== button.parentElement; up = up.parentElement) {
    const style = globalThis.getComputedStyle(up);
    if (style.opacity === '0' || style.visibility === 'hidden') hidden = true;
  }
  const transparent = color === 'transparent' || /rgba\([^)]*,\s*0\)$/.test(color);
  return { painted: !hidden && !transparent, color, busy: button.getAttribute('aria-disabled') };
};

test('while the game list loads, Rescan keeps its label on screen', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const opened = await reach(browser, pickerLoading, 1440);
    assert.ok(opened, 'the game picker never showed its loading list');
    const { context, page } = opened;
    try {
      const wrong = [];
      for (const width of WIDTHS) {
        await resize(page, width);
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
        const read = await page.evaluate(labelPainted, RESCAN);
        assert.ok(read, `${width} px: the picker draws a ${RESCAN} button`);
        if (!read.painted) wrong.push(`${width} px: label not painted (${JSON.stringify(read)})`);
      }
      assert.deepEqual(wrong, [], `the ${RESCAN} button shows a spinner with no label`);
    } finally {
      await context.close();
    }
  })
);
