import assert from 'node:assert/strict';
import test from 'node:test';
import { contrastRatio, resolveTokens, rgbOf, toHsb } from './contrast.mjs';
import { themeAnswers } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Status token brightness separation and contrast floors across dark-default, light-default, and
// graphite. Run after `npm run build` with PLAYWRIGHT_PATH set.

const MIN_BRIGHTNESS_GAP = 5;

const TOKEN_NAMES = [
  '--theme-info',
  '--theme-error',
  '--theme-waiting',
  '--theme-bg-secondary',
  '--theme-card-bg',
  '--theme-bg-primary'
];

const THEME_SPECS = [
  {
    theme: 'dark-default',
    pairs: [
      ['--theme-info', '--theme-error'],
      ['--theme-info', '--theme-waiting'],
      ['--theme-error', '--theme-waiting']
    ],
    contrastFloors: {
      '--theme-error': {
        '--theme-bg-secondary': 4.71,
        '--theme-card-bg': 5.65,
        '--theme-bg-primary': 6.82
      },
      '--theme-waiting': {
        '--theme-bg-secondary': 3.1,
        '--theme-card-bg': 3.71,
        '--theme-bg-primary': 4.48
      }
    }
  },
  {
    theme: 'light-default',
    pairs: [['--theme-info', '--theme-waiting']],
    contrastFloors: {
      '--theme-waiting': {
        '--theme-bg-secondary': 5.38,
        '--theme-card-bg': 5.38,
        '--theme-bg-primary': 4.75
      }
    }
  },
  {
    theme: 'graphite',
    pairs: [
      ['--theme-info', '--theme-error'],
      ['--theme-info', '--theme-waiting'],
      ['--theme-error', '--theme-waiting']
    ],
    contrastFloors: {
      '--theme-error': {
        '--theme-bg-secondary': 4.76,
        '--theme-card-bg': 5.61,
        '--theme-bg-primary': 6.58
      },
      '--theme-waiting': {
        '--theme-bg-secondary': 3.25,
        '--theme-card-bg': 3.84,
        '--theme-bg-primary': 4.5
      }
    }
  }
];

test(
  'status tokens separate in HSB brightness and keep contrast floors in all three themes',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      for (const { theme, pairs, contrastFloors } of THEME_SPECS) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: theme },
          route: server(themeAnswers(theme)),
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          const resolved = await page.evaluate(resolveTokens, TOKEN_NAMES);

          for (const [first, second] of pairs) {
            const firstB = toHsb(resolved[first]).b;
            const secondB = toHsb(resolved[second]).b;
            const gap = Math.abs(firstB - secondB);
            assert.ok(
              gap > MIN_BRIGHTNESS_GAP,
              `${theme} ${first} (${firstB.toFixed(1)}) and ${second} (${secondB.toFixed(1)}) differ by ${gap.toFixed(1)} HSB points; need > ${MIN_BRIGHTNESS_GAP}`
            );
          }

          for (const [token, grounds] of Object.entries(contrastFloors)) {
            const ink = rgbOf(resolved[token]);
            for (const [ground, floor] of Object.entries(grounds)) {
              const ratio = contrastRatio(ink, rgbOf(resolved[ground]));
              assert.ok(
                ratio >= floor,
                `${theme} ${token} on ${ground} is ${ratio}:1; need >= ${floor}:1`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
    });
  }
);
