import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers } from './live-refetch-harness.mjs';
import { openTab, resize } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

// The LANCache logo at the start of the header, in the built app (run `npm run build` first) with
// every API answer faked, at 1440 and 390 px. With motion allowed, the logo floats at rest (its
// top moves up and back over one beat) and the soft shadow under it pulses (an element beside the
// logo in its holder changes its opacity or transform). With reduced motion, neither moves. Runs
// only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
// How long the logo is watched: longer than one beat of its float.
const WATCH_MS = 2800;
// The least rise that reads as a float, in px.
const LEAST_RISE_PX = 2;

/**
 * Runs in the page: watches the first drawn logo in the header for `ms` and returns how far its top
 * moved, and how many of the other elements in its holder changed their opacity or transform.
 */
const watchLogo = (ms) =>
  new Promise((resolve) => {
    const logo = [...globalThis.document.querySelectorAll('header svg')].find(
      (element) => element.getBoundingClientRect().width > 0
    );
    if (!logo) {
      resolve(null);
      return;
    }
    const holder = logo.parentElement;
    const others = [...holder.querySelectorAll('*')].filter(
      (element) => element !== logo && !logo.contains(element)
    );
    const look = (element) => {
      const style = globalThis.getComputedStyle(element);
      return `${style.opacity} ${style.transform}`;
    };
    const firstLooks = others.map(look);
    const changed = new Set();
    const tops = [];
    const start = globalThis.performance.now();
    const step = () => {
      tops.push(logo.getBoundingClientRect().top);
      others.forEach((element, index) => {
        if (look(element) !== firstLooks[index]) changed.add(index);
      });
      if (globalThis.performance.now() - start < ms) {
        globalThis.requestAnimationFrame(step);
      } else {
        resolve({ moved: Math.max(...tops) - Math.min(...tops), pulsing: changed.size });
      }
    };
    step();
  });

test(
  'the header logo floats over a pulsing shadow at rest and holds still under reduced motion',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        for (const motion of ['no-preference', 'reduce']) {
          const { context, page } = await openTab(browser, {
            width,
            language: 'en',
            route: server(adminAnswers),
            tab: 'dashboard',
            shown: 'header svg'
          });
          try {
            await page.emulateMedia({ reducedMotion: motion });
            await resize(page, width);
            const read = await page.evaluate(watchLogo, WATCH_MS);
            assert.ok(read, `${width} px: the header draws no logo`);
            const where = `${width} px, ${motion}`;
            const moved = Math.round(read.moved * 10) / 10;
            if (motion === 'no-preference') {
              if (read.moved < LEAST_RISE_PX) {
                wrong.push(
                  `${where}: the logo moves ${moved} px in ${WATCH_MS} ms, so it does not float`
                );
              }
              if (read.pulsing === 0) {
                wrong.push(`${where}: nothing beside the logo pulses, so it has no shadow pulse`);
              }
            } else {
              if (read.moved > 0) wrong.push(`${where}: the logo still moves ${moved} px`);
              if (read.pulsing > 0) {
                wrong.push(`${where}: ${read.pulsing} element(s) beside the logo still pulse`);
              }
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the header logo does not move as it should:\n${wrong.join('\n')}`
      );
    })
);
