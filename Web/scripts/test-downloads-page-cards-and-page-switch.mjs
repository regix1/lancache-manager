import assert from 'node:assert/strict';
import test from 'node:test';
import { NORMAL_ROWS, openDemo } from './downloads-demo.mjs';
import { buildBatch, openWithBatch } from './live-refetch-harness.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// Moving between the Dashboard, Downloads and Clients pages, with the app's own Demo Mode data on
// (Management > Settings > Demo Mode, the way a user turns it on), never draws an empty content
// area or runs a long fade, and the Service Analytics card keeps its size across its tabs when
// they differ in height. Opens the built app (run `npm run build` first) with every API answer
// faked. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

// The longest fade a page or tab switch may run, and the opacity under which a page is not read.
const LONGEST_SWITCH_MS = 150;
const READABLE_OPACITY = 0.5;
// The bar of a running event, drawn above every page inside the content area: it stays across a
// switch, so its text says nothing about whether the page itself is drawn.
const CHROME = '.event-frame-bar';

/**
 * Runs in the page: starts recording, every frame until `stopSwitchFrames`, whether the content
 * area shows any text at `readable` opacity or more, and every finite animation on the content
 * area, its ancestors or its elements up to three levels down.
 */
const recordSwitchFrames = ({ readable, chrome }) => {
  const area = globalThis.document.querySelector('.app-content-area');
  const frames = [];
  const started = globalThis.performance.now();
  const opacityOf = (element) => {
    let opacity = 1;
    for (let node = element; node; node = node.parentElement) {
      opacity *= Number(globalThis.getComputedStyle(node).opacity);
    }
    return opacity;
  };
  const textShown = () => {
    const walker = globalThis.document.createTreeWalker(area, globalThis.NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.textContent.trim() || node.parentElement.closest(chrome)) continue;
      const box = node.parentElement.getBoundingClientRect();
      const onScreen = box.width > 1 && box.bottom > 0 && box.top < globalThis.innerHeight;
      if (onScreen && opacityOf(node.parentElement) >= readable) return true;
    }
    return false;
  };
  const depthBelow = (element) => {
    let depth = 0;
    for (let node = element; node && node !== area; node = node.parentElement) depth += 1;
    return depth;
  };
  const pageLevel = (element) =>
    element && (element.contains(area) || (area.contains(element) && depthBelow(element) <= 3));
  const tick = () => {
    if (globalThis.switchFramesStopped) return;
    const animations = globalThis.document
      .getAnimations()
      .filter((animation) => animation.effect?.getComputedTiming().endTime !== Infinity)
      .filter((animation) => pageLevel(animation.effect?.target))
      .map((animation) => ({
        name: animation.animationName ?? animation.transitionProperty ?? 'animation',
        ms: Math.round(animation.effect.getComputedTiming().duration)
      }));
    frames.push({
      at: Math.round(globalThis.performance.now() - started),
      text: textShown(),
      animations
    });
    globalThis.requestAnimationFrame(tick);
  };
  globalThis.switchFrames = frames;
  globalThis.switchFramesStopped = false;
  globalThis.requestAnimationFrame(tick);
};

const stopSwitchFrames = () => {
  globalThis.switchFramesStopped = true;
  return globalThis.switchFrames;
};

// Each page, the tab key the app's links send and the element that shows it has drawn.
const PAGES = {
  dashboard: '.service-chart-panel',
  downloads: NORMAL_ROWS,
  clients: 'main .clients-sort-controls'
};
// Every ordered pair of the three pages, the first visit of each lazy page among them.
const ROUTE = [
  'dashboard',
  'downloads',
  'clients',
  'dashboard',
  'clients',
  'downloads',
  'dashboard'
];

test(
  'a page or card tab switch never shows an empty content area and runs one fade of at most 150 ms',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const rough = [];
      const durations = new Set();
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, ROUTE[0], showing(page, PAGES[ROUTE[0]])),
          'the Dashboard never drew'
        );
        await page.evaluate(settle);
        for (let step = 1; step < ROUTE.length; step += 1) {
          const [from, to] = [ROUTE[step - 1], ROUTE[step]];
          await page.evaluate(recordSwitchFrames, { readable: READABLE_OPACITY, chrome: CHROME });
          assert.ok(await showTab(page, to, showing(page, PAGES[to])), `${to} never drew`);
          await page.evaluate(settle);
          const frames = await page.evaluate(stopSwitchFrames);
          const blank = frames.filter(({ text }) => !text);
          if (blank.length) {
            rough.push(
              `${from} to ${to}: ${blank.length} of ${frames.length} frames show no content (first at ${blank[0].at} ms)`
            );
          }
          const long = new Set();
          for (const { animations } of frames) {
            for (const { name, ms } of animations) {
              durations.add(ms);
              if (ms > LONGEST_SWITCH_MS) long.add(`${name} ${ms} ms`);
            }
          }
          if (long.size) rough.push(`${from} to ${to}: runs ${[...long].join(', ')}`);
        }
      } finally {
        await context.close();
      }
      if (durations.size > 1) {
        rough.push(`switches run ${durations.size} durations: ${[...durations].join(', ')} ms`);
      }
      assert.deepEqual(rough, [], `rough switches:\n${rough.join('\n')}`);
    })
);

// A short Recent Downloads list leaves the analytics row below its cap, so only the held height
// keeps the card one size while its tabs differ in height.
test(
  'the Service Analytics card keeps one height across tabs that differ in height',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 1, downloadsCount: 1, gamesCount: 20 });
      const { context, page } = await openWithBatch(browser, { width: 1440, batch });
      try {
        await page
          .locator('.service-chart-panel .legend-item')
          .first()
          .waitFor({ state: 'attached', timeout: 5000 });
        await page.evaluate(settle);
        const segments = page.locator('.service-chart-panel .segmented-control-button');
        const count = await segments.count();
        assert.ok(count > 1, 'the Service Analytics card shows more than one tab');
        // The card frame holds one height across desktop tab switches while its inner body follows content.
        const tabHeight = () =>
          page
            .locator('.service-chart-panel')
            .first()
            .evaluate((card) => card.getBoundingClientRect().height);
        const heights = [];
        for (const index of [...Array(count).keys(), 0]) {
          await segments.nth(index).click();
          await page.evaluate(settle);
          heights.push(Math.round(await tabHeight()));
        }
        assert.equal(
          new Set(heights).size,
          1,
          `the Service Analytics card is ${heights.join(', ')} px tall across its tabs`
        );
      } finally {
        await context.close();
      }
    })
);
