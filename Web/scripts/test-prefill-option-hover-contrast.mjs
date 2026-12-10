import assert from 'node:assert/strict';
import test from 'node:test';
import { contrastRatio, MIN_CONTRAST, resolveTokens, rgbOf } from './contrast.mjs';
import { measureHover, rgbText } from './hover-look.mjs';
import { prefillAnswers, steamHubRoute } from './prefill-page.mjs';
import { openTab } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

// Hovering a Prefill option tile or service card shifts its fill quietly to --theme-bg-tertiary
// rather than lighting up to --theme-bg-surface-hover: dark themes step darker, light-default
// stays visibly distinct from rest, and every text element inside keeps at least 4.5:1 contrast.
// Runs against `Web/dist` (run `npm run build` first) when PLAYWRIGHT_PATH is set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const THEMES = [
  { id: 'dark-default', dark: true },
  { id: 'light-default', dark: false },
  { id: 'graphite', dark: true }
];

const themeAnswers = (theme) => {
  const base = prefillAnswers();
  return {
    ...base,
    '/api/user-preferences': {
      ...base['/api/user-preferences'],
      selectedTheme: theme
    }
  };
};

const collectQuietContrastIssues = ({ label, theme, dark, tertiary, measured, issues }) => {
  const { restBg, hoverBg, restBrightness, hoverBrightness, texts } = measured;
  if (rgbText(hoverBg) === rgbText(restBg)) {
    issues.push(
      `${theme} ${label}: hover background ${rgbText(hoverBg)} must differ from rest ${rgbText(restBg)}`
    );
  }
  if (rgbText(hoverBg) !== rgbText(tertiary)) {
    issues.push(
      `${theme} ${label}: expected --theme-bg-tertiary (${rgbText(tertiary)}), got ${rgbText(hoverBg)}`
    );
  }
  if (dark && hoverBrightness > restBrightness) {
    issues.push(
      `${theme} ${label}: hover brightness ${hoverBrightness.toFixed(1)}% is brighter than rest ${restBrightness.toFixed(1)}%`
    );
  }
  if (texts.length < 2) {
    issues.push(`${theme} ${label}: expected at least two text elements, got ${texts.length}`);
  }
  for (const item of texts) {
    const ratio = contrastRatio(rgbOf(item.color), hoverBg);
    if (ratio < MIN_CONTRAST) {
      issues.push(
        `${theme} ${label}: "${item.text}" contrast on hover is ${ratio.toFixed(2)}:1, below ${MIN_CONTRAST}:1`
      );
    }
  }
};

test(
  'Prefill option tiles hover subtly with readable text across dark-default, light-default, and graphite',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const { id: theme, dark } of THEMES) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_selected_theme: theme },
          route: steamHubRoute(server(themeAnswers(theme))),
          tab: 'prefill',
          shown: '.cmd-tile'
        });
        try {
          const activeTheme = await page.evaluate(() =>
            globalThis.document.documentElement.getAttribute('data-theme-id')
          );
          assert.equal(activeTheme, theme, `expected active theme ${theme}`);
          const tertiary = rgbOf(
            (await page.evaluate(resolveTokens, ['--theme-bg-tertiary']))['--theme-bg-tertiary']
          );

          const nonDestructiveTiles = page.locator('.cmd-tile:not(.cmd-tile--destructive)');
          const count = await nonDestructiveTiles.count();
          assert.ok(count >= 2, `${theme}: expected Prefill Options and Utilities tiles`);

          // First tile is in Prefill Options; last non-destructive tile is in Utilities.
          for (const [label, locator] of [
            ['Prefill Options .cmd-tile', nonDestructiveTiles.first()],
            ['Utilities .cmd-tile', nonDestructiveTiles.last()]
          ]) {
            const measured = await measureHover(page, locator);
            collectQuietContrastIssues({ label, theme, dark, tertiary, measured, issues });
          }

          // Destructive utility tile keeps its own subtle tint and readable text.
          const destructive = await measureHover(
            page,
            page.locator('.cmd-tile.cmd-tile--destructive').first()
          );
          if (rgbText(destructive.hoverBg) === rgbText(destructive.restBg)) {
            issues.push(`${theme} destructive .cmd-tile: hover fill must change`);
          }
          if (rgbText(destructive.hoverBg) === rgbText(tertiary)) {
            issues.push(`${theme} destructive .cmd-tile: must keep its destructive hover tint`);
          }
          for (const item of destructive.texts) {
            const ratio = contrastRatio(rgbOf(item.color), destructive.hoverBg);
            if (ratio < MIN_CONTRAST) {
              issues.push(
                `${theme} destructive .cmd-tile: "${item.text}" contrast ${ratio.toFixed(2)}:1 < ${MIN_CONTRAST}:1`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, [], `Prefill option hover issues:\n${issues.join('\n')}`);
    })
);

test(
  'Prefill home service cards hover subtly with readable text across dark-default, light-default, and graphite',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const { id: theme, dark } of THEMES) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_selected_theme: theme },
          route: steamHubRoute(server(themeAnswers(theme)), { GetMySessions: [] }),
          tab: 'prefill',
          shown: '.prefill-service-card'
        });
        try {
          const activeTheme = await page.evaluate(() =>
            globalThis.document.documentElement.getAttribute('data-theme-id')
          );
          assert.equal(activeTheme, theme, `expected active theme ${theme}`);
          const tertiary = rgbOf(
            (await page.evaluate(resolveTokens, ['--theme-bg-tertiary']))['--theme-bg-tertiary']
          );

          const measured = await measureHover(page, page.locator('.prefill-service-card').first());
          collectQuietContrastIssues({
            label: '.prefill-service-card',
            theme,
            dark,
            tertiary,
            measured,
            issues
          });
          if (measured.hoverBorder === measured.restBorder) {
            issues.push(`${theme} .prefill-service-card: hover border accent must stay intact`);
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, [], `Prefill home card hover issues:\n${issues.join('\n')}`);
    })
);
