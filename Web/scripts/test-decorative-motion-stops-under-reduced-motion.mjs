import assert from 'node:assert/strict';
import test from 'node:test';
import { openMinutesBox, openScheduleEditor } from './live-refetch-harness.mjs';
import { answers, openTab, waitFor } from './tab-page.mjs';
import { builtStyles, server, translator, withBrowser } from './transpile-module.mjs';

// A reader who asks the system for reduced motion sees no decorative entrance, float or flourish
// move: the empty Downloads table's icon, the schedule interval and calendar settings popovers,
// both drawers, the edit-mode banner, and the GitHub menu's icon, rows and heart stand still.
// Without the preference each still moves, and the GitHub icon keeps its size and spins again
// after reduced motion toggles off. Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

/** Each element, built from the classes the app draws it with, and the keyframes it runs. */
const ANIMATED = [
  ['retro-empty-float', 'retro-empty-float'],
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

/** Runs in Node: reads the scale factor of a 2D CSS matrix transform (1 for `none`). */
const readScale = (transform) => {
  if (!transform || transform === 'none') return 1;
  const values = transform.match(/-?[\d.]+(?:e[-+]?\d+)?/gi)?.map(Number) ?? [];
  if (values.length < 4) return 1;
  return Math.hypot(values[0], values[1]);
};

/** Runs in the page: records icon spin start and samples its scale and size every animation frame. */
const watchFlourish = () => {
  const seen = {
    spun: false,
    scales: [],
    widths: [],
    heights: [],
    glowAnim: null,
    bounceAnim: null
  };
  globalThis.spinWatch = seen;
  const record = () => {
    const button = [...globalThis.document.querySelectorAll('.github-trigger')].find(
      (el) => el.getBoundingClientRect().width > 0
    );
    const icon = button?.querySelector('.github-icon-container');
    if (icon) {
      if (icon.classList.contains('spinning')) seen.spun = true;
      const cs = globalThis.getComputedStyle(icon);
      seen.scales.push(cs.transform);
      seen.widths.push(icon.offsetWidth);
      seen.heights.push(icon.offsetHeight);
      const afterAnim = globalThis.getComputedStyle(icon, '::after').animationName;
      if (afterAnim && afterAnim !== 'none') seen.glowAnim = afterAnim;
    }
    if (button) {
      const btnAnim = globalThis.getComputedStyle(button).animationName;
      if (btnAnim && btnAnim !== 'none') seen.bounceAnim = btnAnim;
    }
  };
  record();
  new globalThis.MutationObserver(record).observe(globalThis.document.body, {
    attributes: true,
    childList: true,
    subtree: true
  });
  let running = true;
  const tick = () => {
    if (!running) return;
    record();
    globalThis.requestAnimationFrame(tick);
  };
  globalThis.requestAnimationFrame(tick);
  globalThis.stopSpinWatch = () => {
    running = false;
    record();
    return seen;
  };
};

// The icon spins for 0.5 s; sample past it to cover completion and resting state.
const FLOURISH_MS = 800;

test(
  'GitHub menu icon spins once at constant size, respects reduced motion with rows and heart, and Support Development has no hover shadow',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const results = {};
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
          const trigger = tab.locator('.github-trigger').filter({ visible: true }).first();
          const icon = trigger.locator('.github-icon-container');
          const restMetrics = await icon.evaluate((el) => ({
            transform: globalThis.getComputedStyle(el).transform,
            width: el.offsetWidth,
            height: el.offsetHeight
          }));
          await tab.evaluate(watchFlourish);
          await trigger.click();
          await tab.locator('.github-dropdown').waitFor();
          const motionAnims = await tab.evaluate(() => {
            const row = globalThis.document.querySelector('.github-repo-item');
            const heart = globalThis.document.querySelector('.heart-pulse');
            return {
              rowAnim: row ? globalThis.getComputedStyle(row).animationName : null,
              heartAnim: heart ? globalThis.getComputedStyle(heart).animationName : null
            };
          });
          await tab.waitForTimeout(FLOURISH_MS);
          const watched = await tab.evaluate(() => globalThis.stopSpinWatch());
          // Keep the pointer over the icon after the spin finishes to verify hover never grows it.
          const iconBox = await icon.boundingBox();
          assert.ok(iconBox, 'icon has a bounding box');
          await tab.mouse.move(iconBox.x + iconBox.width / 2, iconBox.y + iconBox.height / 2);
          await tab.waitForTimeout(250);
          const afterHover = await icon.evaluate((el) => ({
            transform: globalThis.getComputedStyle(el).transform,
            width: el.offsetWidth,
            height: el.offsetHeight
          }));
          const support = tab.locator('.github-donation-btn');
          const supportBox = await support.boundingBox();
          assert.ok(supportBox, 'Support Development link has a bounding box');
          await tab.mouse.move(
            supportBox.x + supportBox.width / 2,
            supportBox.y + supportBox.height / 2
          );
          await tab.waitForTimeout(350);
          const supportShadow = await support.evaluate(
            (el) => globalThis.getComputedStyle(el).boxShadow
          );
          results[reducedMotion] = {
            restMetrics,
            watched,
            afterHover,
            motionAnims,
            supportShadow
          };
        } finally {
          await context.close();
        }
      }

      const normal = results['no-preference'];
      assert.equal(normal.watched.spun, true, 'without reduced motion the icon never spun');
      assert.equal(normal.watched.glowAnim, null, 'spin still drew a glow animation');
      assert.equal(normal.watched.bounceAnim, null, 'trigger still bounced on click');
      assert.equal(normal.motionAnims.rowAnim, 'repoItemSlideIn', 'rows stopped sliding in');
      assert.equal(normal.motionAnims.heartAnim, 'heartPulse', 'heart stopped beating');
      assert.equal(normal.supportShadow, 'none', 'Support Development still casts a hover shadow');
      for (const transform of [
        normal.restMetrics.transform,
        ...normal.watched.scales,
        normal.afterHover.transform
      ]) {
        const scale = readScale(transform);
        assert.ok(Math.abs(scale - 1) <= 0.01, `icon scaled to ${scale} (transform: ${transform})`);
      }
      for (const w of normal.watched.widths) assert.equal(w, normal.restMetrics.width);
      for (const h of normal.watched.heights) assert.equal(h, normal.restMetrics.height);
      assert.equal(normal.afterHover.width, normal.restMetrics.width);
      assert.equal(normal.afterHover.height, normal.restMetrics.height);

      const reduced = results.reduce;
      assert.equal(reduced.watched.spun, false, 'under reduced motion the icon still spun');
      assert.equal(
        reduced.motionAnims.rowAnim,
        'none',
        'under reduced motion the rows still slide in'
      );
      assert.equal(
        reduced.motionAnims.heartAnim,
        'none',
        'under reduced motion the heart still beats'
      );
      assert.equal(
        reduced.supportShadow,
        'none',
        'Support Development casts a hover shadow under reduced motion'
      );
    })
);

test(
  'reduced motion toggled on mid-spin clears the spin state so the icon spins again once toggled off',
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
        const trigger = tab.locator('.github-trigger').filter({ visible: true }).first();
        await tab.evaluate(watchFlourish);
        await trigger.click();
        await waitFor(
          () => tab.evaluate(() => globalThis.spinWatch.spun),
          'the icon never started its first spin, so this check reads nothing'
        );
        await tab.emulateMedia({ reducedMotion: 'reduce' });
        await tab.locator('.github-icon-container.spinning').waitFor({ state: 'detached' });
        const mid = await tab.evaluate(() => ({
          spun: globalThis.spinWatch.spun,
          spinning: globalThis.document.querySelector('.github-icon-container.spinning') !== null
        }));
        assert.ok(mid.spun, 'the icon never started its first spin, so this check reads nothing');
        assert.equal(mid.spinning, false, 'reduced motion mid-spin left the spinning class stuck');

        // Close the menu, turn reduced motion back off, and open it again to confirm it spins again.
        await trigger.click();
        await tab.waitForTimeout(250);
        await tab.emulateMedia({ reducedMotion: 'no-preference' });
        await tab.evaluate(() => {
          globalThis.spinWatch.spun = false;
        });
        await trigger.click();
        await waitFor(
          () => tab.evaluate(() => globalThis.spinWatch.spun),
          'icon did not spin again after reduced motion turned off'
        );
        const restarted = await tab.evaluate(() => globalThis.stopSpinWatch().spun);
        assert.equal(restarted, true, 'icon did not spin again after reduced motion turned off');
      } finally {
        await context.close();
      }
    })
);

test(
  'schedule interval minutes box stops animating under reduced motion',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const t = translator('en');
      const names = {};
      for (const reducedMotion of ['no-preference', 'reduce']) {
        const {
          context,
          page: tab,
          trigger
        } = await openScheduleEditor(browser, {
          width: 1440,
          height: 900,
          t
        });
        try {
          await tab.emulateMedia({ reducedMotion });
          await openMinutesBox(tab, trigger, t);
          names[reducedMotion] = await tab
            .locator('.schedule-interval-popover')
            .evaluate((element) => globalThis.getComputedStyle(element).animationName);
        } finally {
          await context.close();
        }
      }
      assert.match(
        names['no-preference'],
        /^dropdownSlide(Down|Up)$/,
        `without reduced motion the minutes box ran ${names['no-preference']}`
      );
      assert.equal(
        names.reduce,
        'none',
        `under reduced motion the minutes box still ran ${names.reduce}`
      );
    })
);
