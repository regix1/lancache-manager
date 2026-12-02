import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, GEAR, openDemo } from './downloads-demo.mjs';
import { POPUP, resize, showing, showTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The WSUS service's name, wherever the app draws it as a service label, reads "Wsus": the same
// capitalized key as Steam, Blizzard and Riot. Opens the built app (run `npm run build` first) with
// its own Demo Mode on, at 1440 px, and reads every drawn text that is the service's name alone
// (a label, not a sentence or a download's own name such as "Windows Update") on the Dashboard,
// in the Dashboard Downloads card's settings menu, and on the Downloads page. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTH = 1440;
const SERVICE_KEY = 'wsus';
const LABEL = 'Wsus';
// How long the menu's entrance takes before it is read.
const OPEN_WAIT_MS = 400;

/**
 * Runs in the page: every drawn text node whose whole trimmed text spells the service key `key` in
 * any case, with what it reads and the classes of the element that holds it. Inside the outermost
 * elements matching `within` when given, else in the whole page.
 */
const serviceLabels = ({ key, within }) => {
  const doc = globalThis.document;
  const roots = within
    ? [...doc.querySelectorAll(within)].filter((element) => !element.parentElement.closest(within))
    : [doc.body];
  const found = [];
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const where = (element) =>
    [element.tagName.toLowerCase(), ...(element.getAttribute('class') ?? '').split(/\s+/)]
      .filter(Boolean)
      .slice(0, 3)
      .join('.');
  for (const root of roots) {
    const walker = doc.createTreeWalker(root, globalThis.NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      const text = node.textContent.trim();
      if (text.toLowerCase() !== key || !node.parentElement || !drawn(node.parentElement)) continue;
      found.push({ text, at: where(node.parentElement) });
    }
  }
  return found;
};

test(
  'every drawn WSUS service label reads Wsus like the other service names',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDemo(browser, { width: WIDTH });
      try {
        const seen = [];
        assert.ok(
          await showTab(page, 'dashboard', showing(page, CARD)),
          'the Dashboard never drew the Downloads card'
        );
        await resize(page, WIDTH);
        seen.push(
          ...(await page.evaluate(serviceLabels, { key: SERVICE_KEY })).map((label) => ({
            ...label,
            page: 'Dashboard'
          }))
        );
        await page.locator(GEAR).first().click();
        await page.waitForTimeout(OPEN_WAIT_MS);
        await page.evaluate(settle);
        seen.push(
          ...(await page.evaluate(serviceLabels, { key: SERVICE_KEY, within: POPUP })).map(
            (label) => ({ ...label, page: 'Downloads card settings menu' })
          )
        );
        await page.keyboard.press('Escape');
        assert.ok(
          await showTab(page, 'downloads', showing(page, 'main [data-download-group-id]')),
          'the Downloads page never drew its rows'
        );
        await resize(page, WIDTH);
        seen.push(
          ...(await page.evaluate(serviceLabels, { key: SERVICE_KEY })).map((label) => ({
            ...label,
            page: 'Downloads'
          }))
        );

        assert.ok(
          seen.length > 0,
          'the app drew the WSUS service label nowhere, so this reads nothing'
        );
        const wrong = seen
          .filter(({ text }) => text !== LABEL)
          .map(({ text, at, page: shown }) => `${shown}: ${at} reads "${text}"`);
        assert.deepEqual(
          wrong,
          [],
          `the WSUS service label reads differently from "${LABEL}" in ${wrong.length} of ${seen.length} places:\n${wrong.join('\n')}`
        );
      } finally {
        await context.close();
      }
    })
);
