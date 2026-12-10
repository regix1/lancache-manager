import assert from 'node:assert/strict';
import test from 'node:test';
import { contrastRatio, flatten, rgbOf } from './contrast.mjs';
import { openDemo } from './downloads-demo.mjs';
import { CARD, openDashboard, showView } from './service-analytics-page.mjs';
import { resize, showCardTab, showing, showTab } from './tab-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// The Service Analytics card's donut views, in the built app (run `npm run build` first) filled by
// the app's own Demo Mode. At 1440, 1280, 1180, 1100 and 390 px the donut's square chart box and a
// legend beside it sit at the top of the view's body, 24 px under the tab row (matching the
// Downloads card's header gap so both wells start on one line), with the spare height left at the
// bottom, and every view keeps one body height.
// On the Games view the gray "Other" slice is the quietest shape in the ring: it stays gray, sits
// closer to the card than any of the five colored slices, and still parts from the card at least
// as much as the card's own border does and at least 3:1. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const TABS = ['service', 'hitRatio', 'bandwidth', 'misses', 'games'];
// The gap under the header's control row (matching the Downloads card's 24 px header gap so both
// side-by-side wells start on one line), measured to the view's body, and the rounding a measure
// may carry.
const UNDER_TABS_PX = 24;
const SAME_PX = 1;
const LAYOUT_WIDTHS = [1440, 1280, 1180, 1100, 390];
// The five colored game slices and the folded catch-all, by the legend's color class keys.
const GAME_CLASSES = [1, 2, 3, 4, 5].map((index) => `legend-color-game-${index}`);
const OTHER_CLASS = 'legend-color-game-other';
// A gray keeps its three channels within this many steps of each other (slate-500 spreads 39).
const GRAY_SPREAD = 40;
// WCAG 1.4.11: a chart slice a reader must tell apart stands at least 3:1 from what it sits on.
const SLICE_FLOOR = 3;
// How far a drawn ring pixel may sit from its legend color, per channel, and how many must match.
const RING_NEAR = 4;
const RING_PIXELS = 100;
const THEMES = ['dark-default', 'light-default'];

/**
 * Runs in the page: the card's last control row bottom, its body height and bottom, and, on a donut
 * view, the donut's chart box, the legend's first row box, the card's fill chain and border color,
 * each legend swatch color by its class, and how many ring pixels sit within `near` of each swatch
 * color.
 */
const viewLayout = async ({ card, near, classes }) => {
  const root = globalThis.document.querySelector(card);
  // The ring turns into place over 600 ms on a canvas the page's own settle does not see, so its
  // pixels are read once they hold still for five frames.
  const ring = root.querySelector('.service-analytics-view canvas');
  const frame = () => new Promise((resolve) => globalThis.requestAnimationFrame(resolve));
  let last = '';
  for (let frames = 0, still = 0; ring && still < 5 && frames < 240; frames += 1) {
    await frame();
    const now = ring.toDataURL();
    still = now === last ? still + 1 : 0;
    last = now;
  }
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const head = root.querySelector('.service-analytics-header');
  const controls = [...head.querySelectorAll('button, [role="radio"]')].filter(drawn);
  const controlsBottom = Math.max(
    ...controls.map((element) => element.getBoundingClientRect().bottom)
  );
  const cardHeight = root.getBoundingClientRect().height;
  const body = root.querySelector('.service-analytics-body').getBoundingClientRect();
  const canvas = root.querySelector('.service-analytics-view canvas');
  if (!canvas) return { controlsBottom, cardHeight, bodyHeight: body.height, donut: false };
  const pixels = canvas.getContext('2d').getImageData(0, 0, canvas.width, canvas.height).data;
  const fills = [];
  for (let element = root; element; element = element.parentElement) {
    const fill = globalThis.getComputedStyle(element).backgroundColor;
    if (fill !== 'rgba(0, 0, 0, 0)') fills.push(fill);
    if (/^rgb\(/.test(fill)) break;
  }
  const swatches = {};
  for (const name of classes) {
    const dot = root.querySelector(`.legend-item.${name} .legend-dot`);
    if (dot) swatches[name] = globalThis.getComputedStyle(dot).backgroundColor;
  }
  const targets = Object.entries(swatches).map(([name, color]) => [
    name,
    color.match(/\d+/g).slice(0, 3).map(Number)
  ]);
  const matches = Object.fromEntries(targets.map(([name]) => [name, 0]));
  for (let at = 0; at < pixels.length; at += 4) {
    if (pixels[at + 3] !== 255) continue;
    for (const [name, [r, g, b]] of targets) {
      if (
        Math.abs(pixels[at] - r) <= near &&
        Math.abs(pixels[at + 1] - g) <= near &&
        Math.abs(pixels[at + 2] - b) <= near
      ) {
        matches[name] += 1;
      }
    }
  }
  const box = (element) => {
    const { top, bottom, left, right } = element.getBoundingClientRect();
    return { top, bottom, left, right, width: right - left, height: bottom - top };
  };
  const firstRow = root.querySelector('.legend-item');
  return {
    controlsBottom,
    cardHeight,
    bodyHeight: body.height,
    bodyBottom: body.bottom,
    donut: true,
    chart: box(canvas.closest('.chart-wrapper') ?? canvas),
    legend: firstRow && drawn(firstRow) ? box(firstRow) : null,
    fills,
    border: globalThis.getComputedStyle(root).borderTopColor,
    swatches,
    matches
  };
};

test(
  'every donut view sits 24 px under the tab row, and the card holds one height across desktop tabs',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let donuts = 0;
      const under = (top, layout) => Math.round((top - layout.controlsBottom) * 10) / 10;
      const { context, page } = await openDashboard(browser);
      try {
        for (const width of LAYOUT_WIDTHS) {
          await resize(page, width);
          const heights = [];
          for (const key of TABS) {
            if (width >= 640) {
              await showCardTab(page, CARD, `dashboard.serviceAnalytics.tabs.${key}`);
            } else {
              await showView(page, key);
              await resize(page, width);
            }
            const layout = await page.evaluate(viewLayout, {
              card: CARD,
              near: RING_NEAR,
              classes: []
            });
            heights.push({ key, height: layout.cardHeight });
            if (!layout.donut) continue;
            donuts += 1;
            const where = `${width} px, ${key}`;
            const { chart, legend } = layout;
            // The body, whose top the data panel's well shares, starts one control-row gap under
            // the tabs; the donut sits on the card inside the body, at its middle when beside the
            // list, and the list's rows start inside the body too.
            const bodyTop = layout.bodyBottom - layout.bodyHeight;
            const bodyGap = under(bodyTop, layout);
            if (Math.abs(bodyGap - UNDER_TABS_PX) > SAME_PX) {
              wrong.push(
                `${where}: the view's body starts ${bodyGap} px under the tab row, not ${UNDER_TABS_PX}`
              );
            }
            if (Math.abs(chart.width - chart.height) > SAME_PX) {
              wrong.push(
                `${where}: the donut's chart box is ${Math.round(chart.width)} x ${Math.round(chart.height)} px, not square`
              );
            }
            if (chart.top < bodyTop - SAME_PX || chart.bottom > layout.bodyBottom + SAME_PX) {
              wrong.push(`${where}: the donut's chart box runs outside the view's body`);
            }
            if (legend && legend.top < bodyTop - SAME_PX) {
              wrong.push(`${where}: the legend's first row starts above the view's body`);
            }
          }
          if (width >= 1024) {
            const firstHeight = heights[0].height;
            for (const { key, height } of heights.filter(
              (each) => Math.abs(each.height - firstHeight) > SAME_PX
            )) {
              wrong.push(
                `${width} px, ${key}: the card is ${Math.round(height)} px tall, not ${Math.round(firstHeight)}`
              );
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.ok(donuts > 0, 'no donut view was found');
      assert.deepEqual(
        wrong,
        [],
        `the donut views do not sit under their tabs:\n${wrong.join('\n')}`
      );
    })
);

test(
  'the Games donut draws Other as the quietest slice, gray, with its edge still parted from the card',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const theme of THEMES) {
        const { context, page } = await openDemo(browser, { width: 1440, theme });
        try {
          assert.ok(
            await showTab(page, 'dashboard', showing(page, CARD)),
            'Service Analytics never drew'
          );
          await showView(page, 'games');
          const layout = await page.evaluate(viewLayout, {
            card: CARD,
            near: RING_NEAR,
            classes: [...GAME_CLASSES, OTHER_CLASS]
          });
          assert.ok(layout.donut, `${theme}: the Games view drew no donut`);
          assert.ok(
            layout.swatches[OTHER_CLASS] && GAME_CLASSES.every((name) => layout.swatches[name]),
            `${theme}: the Games legend does not list five games and Other`
          );
          const card = flatten(layout.fills);
          const other = rgbOf(layout.swatches[OTHER_CLASS]);
          const otherRatio = contrastRatio(other, card);
          const where = `${theme}, Other ${layout.swatches[OTHER_CLASS]}`;
          if (layout.matches[OTHER_CLASS] < RING_PIXELS) {
            wrong.push(`${where}: the ring does not draw Other in its legend color`);
          }
          const spread = Math.max(other.r, other.g, other.b) - Math.min(other.r, other.g, other.b);
          if (spread > GRAY_SPREAD) {
            wrong.push(`${where}: Other is not gray (its channels spread ${spread})`);
          }
          for (const name of GAME_CLASSES) {
            const ratio = contrastRatio(rgbOf(layout.swatches[name]), card);
            if (otherRatio >= ratio) {
              wrong.push(
                `${where}: Other stands ${otherRatio}:1 from the card, not under the ${ratio}:1 of ${layout.swatches[name]}`
              );
            }
          }
          const borderRatio = contrastRatio(flatten([layout.border, ...layout.fills]), card);
          if (otherRatio < borderRatio) {
            wrong.push(
              `${where}: Other stands ${otherRatio}:1 from the card, under the card border's ${borderRatio}:1`
            );
          }
          if (otherRatio < SLICE_FLOOR) {
            wrong.push(
              `${where}: Other stands ${otherRatio}:1 from the card, under the ${SLICE_FLOOR}:1 a chart slice needs`
            );
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], `the Other slice leads the Games donut:\n${wrong.join('\n')}`);
    })
);
