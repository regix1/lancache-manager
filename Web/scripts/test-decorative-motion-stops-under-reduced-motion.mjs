import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { builtStyles, server, withBrowser } from './transpile-module.mjs';

// A reader who asks the system for reduced motion sees no decorative entrance, float or flourish
// move: the empty Downloads table's icon, the schedule interval and calendar settings popovers,
// both drawers and the edit-mode banner stand still, and opening the GitHub menu neither spins its
// icon nor launches the fireworks. Without the preference each still moves, which proves the
// page loaded what it checks. Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

/** Each element, built from the classes the app draws it with, and the keyframes it runs. */
const ANIMATED = [
  ['retro-empty-float', 'retro-empty-float'],
  ['schedule-interval-popover', 'dropdownSlideDown'],
  ['custom-drawer-panel custom-drawer-right', 'drawer-slide-in'],
  ['custom-drawer-panel custom-drawer-left', 'drawer-slide-in-left'],
  ['edit-mode-banner', 'bannerSlideIn'],
  ['calendar-settings-popover--upward', 'dropdownSlideUp'],
  ['calendar-settings-popover--downward', 'dropdownSlideDown']
];

const page = (css) => `<!doctype html>
<html><head><style>${css}</style></head>
<body>${ANIMATED.map(([classes]) => `<div class="${classes}"></div>`).join('')}</body></html>`;

test(
  'decorative entrances and floats outside the dropdowns stop under reduced motion',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const css = builtStyles();
      const namesWith = async (reducedMotion) => {
        const context = await browser.newContext({ reducedMotion });
        const tab = await context.newPage();
        await tab.setContent(page(css));
        // The animation name each element of ANIMATED computes, keyed by its classes.
        const names = await tab.evaluate(() =>
          Object.fromEntries(
            [...globalThis.document.body.children].map((element) => [
              element.className,
              globalThis.getComputedStyle(element).animationName
            ])
          )
        );
        await context.close();
        return names;
      };
      assert.deepEqual(
        await namesWith('no-preference'),
        Object.fromEntries(ANIMATED),
        'without reduced motion these do not run their keyframes, so this check reads nothing'
      );
      const moving = Object.entries(await namesWith('reduce'))
        .filter(([, name]) => name !== 'none')
        .map(([classes, name]) => `.${classes.replace(' ', '.')} runs ${name}`);
      assert.deepEqual(moving, [], `still animated under reduced motion: ${moving.join(', ')}`);
    })
);

/** Runs in the page: records whether the GitHub icon spins or a firework is drawn from now on. */
const watchFlourish = () => {
  const seen = { spun: false, launched: false };
  globalThis.flourish = seen;
  new globalThis.MutationObserver(() => {
    const document = globalThis.document;
    if (document.querySelector('.github-icon-container.spinning')) seen.spun = true;
    if (document.querySelector('.firework-rocket')) seen.launched = true;
  }).observe(globalThis.document.body, {
    attributes: true,
    childList: true,
    subtree: true
  });
};

// The icon spins for 0.5 s and the first firework leaves when it stops.
const FLOURISH_MS = 1500;

test(
  'opening the GitHub menu under reduced motion neither spins its icon nor launches fireworks',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const opened = {};
      for (const reducedMotion of ['no-preference', 'reduce']) {
        const { context, page: tab } = await openTab(browser, {
          width: 1440,
          language: 'en',
          route: server(answers()),
          tab: 'dashboard',
          shown: '.github-trigger'
        });
        try {
          await tab.emulateMedia({ reducedMotion });
          await tab.evaluate(watchFlourish);
          await tab.locator('.github-trigger').filter({ visible: true }).first().click();
          await tab.waitForTimeout(FLOURISH_MS);
          opened[reducedMotion] = await tab.evaluate(() => ({
            ...globalThis.flourish,
            open: globalThis.document.querySelector('.github-repo-item') !== null
          }));
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        opened['no-preference'],
        { spun: true, launched: true, open: true },
        'without reduced motion the icon never spun or no firework left, so this check reads nothing'
      );
      assert.deepEqual(
        opened.reduce,
        { spun: false, launched: false, open: true },
        'under reduced motion the GitHub menu still spins its icon or launches fireworks'
      );
    })
);

test(
  'reduced motion turned on while the GitHub icon spins stops it, clears the spin and launches nothing',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page: tab } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server(answers()),
        tab: 'dashboard',
        shown: '.github-trigger'
      });
      try {
        await tab.evaluate(watchFlourish);
        await tab.locator('.github-trigger').filter({ visible: true }).first().click();
        await tab.emulateMedia({ reducedMotion: 'reduce' });
        await tab.waitForTimeout(FLOURISH_MS);
        const after = await tab.evaluate(() => ({
          spun: globalThis.flourish.spun,
          launched: globalThis.flourish.launched,
          spinning: globalThis.document.querySelector('.github-icon-container.spinning') !== null
        }));
        assert.ok(after.spun, 'the icon never started its spin, so this check reads nothing');
        assert.deepEqual(
          { launched: after.launched, spinning: after.spinning },
          { launched: false, spinning: false },
          'the spin cut short by reduced motion left its state set or still launched fireworks'
        );
      } finally {
        await context.close();
      }
    })
);
