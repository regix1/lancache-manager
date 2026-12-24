import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { dashboardServiceIcons } from './service-icons.mjs';
import { showCardTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard chart cards of the built app (run `npm run build` first), filled by the app's own
// Demo Mode: the Peak Usage and Cache Growth readout labels draw inside their own box at every
// width the app lays out, in English and Chinese; every legend label of the Bandwidth and Compare
// Events cards draws its letters whole, descenders included, in both themes; and the Compare
// Events metric switch stays inside the card's inset on a phone with every label whole. Runs only
// with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const zh = translator('zh');
// Every layout the Dashboard draws: desktop, the 1024 break and just under it, tablet, the 640
// break, a phone and a phone turned sideways.
const VIEWPORTS = [
  { width: 1440, height: 900 },
  { width: 1100, height: 900 },
  { width: 1023, height: 900 },
  { width: 768, height: 1024 },
  { width: 640, height: 900 },
  { width: 390, height: 844 },
  { width: 844, height: 390 }
];
const READOUT_LABELS = '.dash-readout-label';
const BANDWIDTH = '.line-trend-card';
const LEGEND_LABELS = `${BANDWIDTH} .line-trend-legend-label`;
const METRIC_SWITCH = `${BANDWIDTH} .line-trend-actions .segmented-control-container`;
// How far a drawn edge may stray past its box and still count as inside.
const SAME_PX = 1;
const PHONE = 390;

/** Runs in the page: each drawn element matching `selector` whose text runs past its own box. */
const textPastBox = (selector) =>
  [...globalThis.document.querySelectorAll(selector)]
    .filter((element) => element.getBoundingClientRect().width > 0)
    .map((element) => {
      const box = element.getBoundingClientRect();
      const range = globalThis.document.createRange();
      range.selectNodeContents(element);
      const text = range.getBoundingClientRect();
      return {
        label: element.textContent.trim(),
        out: Math.round(Math.max(text.right - box.right, box.left - text.left) * 10) / 10
      };
    });

test(
  'the Peak Usage and Cache Growth readout labels draw inside their own box at every Dashboard width, in English and Chinese',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let measured = 0;
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        await dashboardServiceIcons(page);
        for (const language of ['English', 'Chinese']) {
          if (language === 'Chinese') {
            await page.setViewportSize(VIEWPORTS[0]);
            await page
              .getByRole('combobox', { name: t('common.languageSelector.title') })
              .first()
              .click();
            await page.evaluate(settle);
            await page.getByRole('option', { selected: false }).first().click();
            await page
              .getByText(zh('nav.dashboard'), { exact: true })
              .first()
              .waitFor({ state: 'attached' });
          }
          for (const viewport of VIEWPORTS) {
            await page.setViewportSize(viewport);
            await page.evaluate(settle);
            const labels = await page.evaluate(textPastBox, READOUT_LABELS);
            measured += labels.length;
            for (const { label, out } of labels.filter(({ out }) => out > SAME_PX)) {
              wrong.push(
                `${language} ${viewport.width}x${viewport.height}: "${label}" draws ${out} px past its box`
              );
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.ok(measured > 0, 'the Dashboard drew no readout label');
      assert.deepEqual(wrong, [], `a readout label draws past its box:\n${wrong.join('\n')}`);
    })
);

/**
 * Runs in the page: each drawn element matching `selector` whose letters, descenders included,
 * reach past the bottom or top of a box that clips them (the element itself or an ancestor up to
 * the card that hides its overflow). The letters' own ink is measured in the element's font from
 * its baseline, which an empty inline-block placed in it for the read marks, so a box that holds
 * the ink of the letters a label has counts as whole.
 */
const lettersClipped = ({ selector, card }) => {
  const drawing = globalThis.document.createElement('canvas').getContext('2d');
  return [...globalThis.document.querySelectorAll(selector)]
    .filter((element) => element.getBoundingClientRect().width > 0)
    .flatMap((element) => {
      const style = globalThis.getComputedStyle(element);
      drawing.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
      const label = element.textContent.trim();
      const ink = drawing.measureText(label);
      const mark = globalThis.document.createElement('span');
      mark.style.display = 'inline-block';
      element.append(mark);
      const baseline = mark.getBoundingClientRect().bottom;
      mark.remove();
      const top = baseline - ink.actualBoundingBoxAscent;
      const bottom = baseline + ink.actualBoundingBoxDescent;
      const stop = element.closest(card);
      const cuts = [];
      for (let box = element; box && box !== stop; box = box.parentElement) {
        if (globalThis.getComputedStyle(box).overflowY === 'visible') continue;
        const clip = box.getBoundingClientRect();
        const cut = Math.max(bottom - clip.bottom, clip.top - top);
        if (cut > 0.5) cuts.push(Math.round(cut * 10) / 10);
      }
      return cuts.length === 0 ? [] : [{ label, cut: Math.max(...cuts) }];
    });
};

test(
  'every Bandwidth and Compare Events legend label draws its letters whole, descenders included, in both themes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let measured = 0;
      for (const theme of ['dark-default', 'light-default']) {
        for (const width of [1440, PHONE]) {
          const { context, page } = await openDemo(browser, { width, theme });
          try {
            await dashboardServiceIcons(page);
            for (const tab of ['widgets.bandwidthTrend.title', 'widgets.eventCompare.title']) {
              await showCardTab(page, BANDWIDTH, tab);
              await page.evaluate(settle);
              measured += await page.locator(LEGEND_LABELS).locator('visible=true').count();
              const clipped = await page.evaluate(lettersClipped, {
                selector: LEGEND_LABELS,
                card: BANDWIDTH
              });
              for (const { label, cut } of clipped) {
                wrong.push(
                  `${theme} ${width} px, ${t(tab)}: "${label}" loses ${cut} px of its letters`
                );
              }
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.ok(measured > 0, 'the Bandwidth card drew no legend label');
      assert.deepEqual(wrong, [], `a chart legend label is cut:\n${wrong.join('\n')}`);
    })
);

/**
 * Runs in the page: the switch's edges, the card's content edges inside its padding, and each of
 * the switch's labels that is cut.
 */
const switchInCard = ({ control, card }) => {
  const element = globalThis.document.querySelector(control);
  if (!element) return null;
  const panel = globalThis.document.querySelector(card);
  const style = globalThis.getComputedStyle(panel);
  const outer = panel.getBoundingClientRect();
  const box = element.getBoundingClientRect();
  return {
    left: Math.round(box.left * 10) / 10,
    right: Math.round(box.right * 10) / 10,
    innerLeft: Math.round((outer.left + parseFloat(style.paddingLeft)) * 10) / 10,
    innerRight: Math.round((outer.right - parseFloat(style.paddingRight)) * 10) / 10,
    cut: [...element.querySelectorAll('.segmented-control-label')]
      .filter((label) => label.scrollWidth > label.clientWidth + 1)
      .map((label) => label.textContent.trim())
  };
};

test(
  "the phone's Compare Events metric switch stays inside the card's inset with every label whole",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDemo(browser, { width: PHONE });
      try {
        await dashboardServiceIcons(page);
        await showCardTab(page, BANDWIDTH, 'widgets.eventCompare.title');
        await page.evaluate(settle);
        const drawn = await page.evaluate(switchInCard, {
          control: METRIC_SWITCH,
          card: BANDWIDTH
        });
        assert.ok(drawn, 'the Compare Events card drew no metric switch');
        const wrong = [];
        if (drawn.right > drawn.innerRight + SAME_PX) {
          wrong.push(
            `its right edge is at ${drawn.right} px, past the card's inner edge at ${drawn.innerRight}`
          );
        }
        if (drawn.left < drawn.innerLeft - SAME_PX) {
          wrong.push(
            `its left edge is at ${drawn.left} px, before the card's inner edge at ${drawn.innerLeft}`
          );
        }
        if (drawn.cut.length > 0) wrong.push(`its labels ${drawn.cut.join(', ')} are cut`);
        assert.deepEqual(
          wrong,
          [],
          `the metric switch leaves the card's inset:\n${wrong.join('\n')}`
        );
      } finally {
        await context.close();
      }
    })
);
