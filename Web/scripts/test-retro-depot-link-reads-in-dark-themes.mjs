import assert from 'node:assert/strict';
import test from 'node:test';
import { contrastRatio, MIN_CONTRAST, rgbOf } from './contrast.mjs';
import { measureHover } from './hover-look.mjs';
import { downloadsRoute, themeAnswers } from './live-refetch-harness.mjs';
import { openTab, resize } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Downloads page's Retro view in the built app (run `npm run build` first), in the dark
// themes, at 320, 390, 1024 and 1440 px. A Steam row's depot number links to SteamDB; it reads at
// 4.5:1 or more against its row's fill, with the pointer away and with the pointer on the row. In
// dark themes the link drew in the primary blue at 4.0:1 at rest and 4.36:1 on hover. Runs only
// with PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH, timeout: 240000 };
const DARK_THEMES = ['dark-default', 'graphite'];
const WIDTHS = [320, 390, 1024, 1440];
const DEPOT_LINK = 'a[href^="https://steamdb.info/depot/"]';

/** Runs in the page: the drawn depot link of the first row that has one, as text and color. */
const depotLink = (selector) => {
  const link = [...globalThis.document.querySelectorAll(`.retro-row ${selector}`)].find(
    (element) => element.getBoundingClientRect().width > 0
  );
  if (!link) return null;
  const row = link.closest('.retro-row');
  return {
    row: [...globalThis.document.querySelectorAll('.retro-row')].indexOf(row),
    text: link.textContent.trim(),
    color: globalThis.getComputedStyle(link).color
  };
};

test('a Retro depot link keeps 4.5:1 in dark themes, at rest and on hover', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const wrong = [];
    let read = 0;
    for (const theme of DARK_THEMES) {
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { lancache_selected_theme: theme, lancache_downloads_view_mode: 'retro' },
        route: downloadsRoute({
          '/api/user-preferences': themeAnswers(theme)['/api/user-preferences']
        }),
        tab: 'downloads',
        shown: `.retro-row ${DEPOT_LINK}`
      });
      try {
        for (const width of WIDTHS) {
          await resize(page, width);
          await page.evaluate(settle);
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
          const link = await page.evaluate(depotLink, DEPOT_LINK);
          if (!link) {
            wrong.push(`${theme} ${width} px: no depot link drawn`);
            continue;
          }
          read += 1;
          const look = await measureHover(page, page.locator('.retro-row').nth(link.row));
          // The link's own color, read again with the pointer on its row.
          const hovered = await page.evaluate(depotLink, DEPOT_LINK);
          const atRest = contrastRatio(rgbOf(link.color), look.restBg);
          const onHover = contrastRatio(rgbOf(hovered.color), look.hoverBg);
          if (atRest < MIN_CONTRAST || onHover < MIN_CONTRAST) {
            wrong.push(
              `${theme} ${width} px: depot "${link.text}" reads ${atRest}:1 at rest, ` +
                `${onHover}:1 on hover (${link.color})`
            );
          }
        }
      } finally {
        await context.close();
      }
    }
    assert.ok(read > 0, 'no depot link was read');
    assert.deepEqual(wrong, [], `a depot link reads under ${MIN_CONTRAST}:1`);
  })
);
