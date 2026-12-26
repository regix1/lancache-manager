import assert from 'node:assert/strict';
import { downloadsRoute, runningEvent } from './live-refetch-harness.mjs';
import { onPhones, readCutText } from './tab-page.mjs';
import { browserTest, settle } from './transpile-module.mjs';

// The quick presets in the display settings of the Downloads page lie whole inside their frame on
// a phone, in one row or in more, also in the smaller room a running event leaves. Needs a build
// and `PLAYWRIGHT_PATH`.

const PANEL = '#downloads-settings-panel';
const PRESETS = ['pretty', 'minimal', 'showAll', 'default', 'custom'];

/** Runs in the page: how far `button` reaches past the frame of its switch, on its worst side. */
const pastFrame = (button) => {
  const box = button.getBoundingClientRect();
  const frame = button.closest('[role="radiogroup"]').getBoundingClientRect();
  return Math.max(
    box.right - frame.right,
    frame.left - box.left,
    box.bottom - frame.bottom,
    frame.top - box.top
  );
};

for (const [when, events] of [
  ['without an event', []],
  ['while an event runs', [runningEvent]]
])
  browserTest(`${when} every quick preset lies whole inside its frame on a phone`, (browser) =>
    onPhones(browser, {
      target: {
        route: downloadsRoute({ '/api/events': events, '/api/events/active': events }),
        tab: 'downloads',
        shown: `${events.length > 0 ? '.event-frame-wrapper ' : ''}.downloads-header`
      },
      read: async (page, translate) => {
        await page
          .getByRole('button', { name: translate('common.moreActions'), exact: true })
          .locator('visible=true')
          .click();
        await page.evaluate(settle);
        await page.getByText(translate('downloads.tab.tooltips.settings'), { exact: true }).click();
        await page.locator(`${PANEL}.is-open`).waitFor();
        await page.evaluate(settle);
        const problems = [];
        for (const preset of PRESETS) {
          const name = translate(`downloads.tab.presets.${preset}`);
          const button = page.locator(PANEL).getByRole('radio', { name, exact: true });
          assert.equal(await button.count(), 1, `the preset "${name}" is drawn once`);
          const past = await button.evaluate(pastFrame);
          if (past > 1) problems.push(`"${name}" reaches ${past.toFixed(1)} px past its frame`);
        }
        const { cut } = await page.evaluate(readCutText, {
          within: `${PANEL} [role="radiogroup"]`,
          frame: '[role="radio"], [role="radiogroup"]',
          whole: true,
          everySide: true
        });
        return [...problems, ...cut];
      }
    })
  );
