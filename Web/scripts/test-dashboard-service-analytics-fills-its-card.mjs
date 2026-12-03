import assert from 'node:assert/strict';
import test from 'node:test';
import { CARD, openDashboard, showView } from './service-analytics-page.mjs';
import { resize } from './tab-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// The Service Analytics card on the Dashboard of the built app (run `npm run build` first), filled
// by the app's own Demo Mode, at 1440, 1366, 1280, 1180, 1024 and 390 px on every view: the chart
// and its content fill the card between its title and its range footer with no large empty area;
// the donut is drawn larger than the card drew it on 2026-12-01 at 1440 and 1024 px and no smaller
// at 390 px; and the Compare bars span the inner box that holds them.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 1366, 1280, 1180, 1024, 390];
const PHONE = 390;
const VIEWS = ['service', 'hitRatio', 'bandwidth', 'misses', 'games'];
// The largest empty rectangle in the card body may cover at most this share of it.
const EMPTY_SHARE = 0.1;
// The grid the empty area is measured on, in px.
const CELL_PX = 4;
// The chart must grow past its 2026-12-01 size by more than this factor, so rounding never counts.
const GROWTH = 1.05;
// How far a phone chart may fall short of its 2026-12-01 size and still count as no smaller, in px.
const SAME_PX = 1;
// The range chip row every Dashboard card ends with: a fixed row of the card, not its body.
const FOOTER = '.dash-range-footer';
// A data row reads as one piece of content across its whole box, gaps between its columns included.
const LIST_ROWS = '.legend-item, .analytics-compare-row';
// The inner box the Dashboard cards draw their lists in.
const INNER_BOX = '.dash-well';
// The view whose chart is its bars: they span at least this share of the inner box's inner width,
// with no bound from their old size, since that box takes width and height from them.
const COMPARE = 'hitRatio';
const BARS_SPAN_SHARE = 0.95;
// What the donut measured on 2026-12-01 (width x height in px), by width.
const DONUT_BEFORE = { 1440: [175, 175], 1024: [176, 176], 390: [270, 270] };

/**
 * Runs in the page: the card body (inside its padding, from under its title to the top of its range
 * footer less the footer's top margin, or to its bottom padding with no footer), the box of every
 * drawn piece of content there (each line of text, each data row, each drawing, each element with
 * a visible fill), and the boxes of the chart (a drawing at least 24 px square, or an element with
 * a visible fill and no text at least 24 px wide, neither inside a control), with the inner width
 * (inside border and padding) of the `innerBox` around the first such filled box, or `null`.
 */
const cardContent = ({ card, footer, listRows, innerBox }) => {
  const doc = globalThis.document;
  const panel = doc.querySelector(card);
  const panelBox = panel.getBoundingClientRect();
  const style = globalThis.getComputedStyle(panel);
  const drawn = (box) => box.width > 0 && box.height > 0;
  const title = panel.querySelector('h3').getBoundingClientRect();
  const footerRow = [...panel.querySelectorAll(footer)].find((element) =>
    drawn(element.getBoundingClientRect())
  );
  const area = {
    left: panelBox.left + parseFloat(style.paddingLeft) + parseFloat(style.borderLeftWidth),
    right: panelBox.right - parseFloat(style.paddingRight) - parseFloat(style.borderRightWidth),
    top: title.bottom,
    bottom: footerRow
      ? footerRow.getBoundingClientRect().top -
        parseFloat(globalThis.getComputedStyle(footerRow).marginTop)
      : panelBox.bottom - parseFloat(style.paddingBottom) - parseFloat(style.borderBottomWidth)
  };
  const edges = (box) => [box.left, box.top, box.right, box.bottom];
  const content = [];
  const chart = [];
  let wellWidth = null;
  const walker = doc.createTreeWalker(panel, globalThis.NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    if (node.textContent.trim() === '') continue;
    const range = doc.createRange();
    range.selectNodeContents(node);
    content.push(...[...range.getClientRects()].filter(drawn).map(edges));
  }
  const controls = 'button, select, input, [role="radio"], [role="combobox"]';
  for (const element of panel.querySelectorAll('*')) {
    const box = element.getBoundingClientRect();
    const look = globalThis.getComputedStyle(element);
    if (!drawn(box) || look.visibility === 'hidden' || look.opacity === '0') continue;
    if (element.closest(footer)) continue;
    const control = element.closest(controls) !== null;
    if (element.matches('canvas, svg, [role="img"]')) {
      content.push(edges(box));
      if (box.width >= 24 && box.height >= 24 && !control) chart.push(edges(box));
    } else if (look.backgroundColor !== 'rgba(0, 0, 0, 0)') {
      content.push(edges(box));
      if (!control && element.textContent.trim() === '' && box.width >= 24 && box.height >= 4) {
        chart.push(edges(box));
        const well = element.closest(innerBox);
        if (wellWidth === null && well !== null && panel.contains(well)) {
          const wellStyle = globalThis.getComputedStyle(well);
          wellWidth =
            well.clientWidth -
            parseFloat(wellStyle.paddingLeft) -
            parseFloat(wellStyle.paddingRight);
        }
      }
    } else if (element.matches(listRows)) {
      content.push(edges(box));
    }
  }
  return { area, content, chart, wellWidth };
};

/** The share of `area` the largest rectangle holding no content covers, and that rectangle's size. */
const largestEmpty = ({ area, content }) => {
  const columns = Math.max(1, Math.floor((area.right - area.left) / CELL_PX));
  const rows = Math.max(1, Math.floor((area.bottom - area.top) / CELL_PX));
  const filled = Array.from({ length: rows }, () => new Uint8Array(columns));
  for (const [left, top, right, bottom] of content) {
    const firstColumn = Math.max(0, Math.floor((left - area.left) / CELL_PX));
    const endColumn = Math.min(columns, Math.ceil((right - area.left) / CELL_PX));
    const firstRow = Math.max(0, Math.floor((top - area.top) / CELL_PX));
    const endRow = Math.min(rows, Math.ceil((bottom - area.top) / CELL_PX));
    for (let row = firstRow; row < endRow; row += 1) filled[row].fill(1, firstColumn, endColumn);
  }
  // Each row's run of empty cells above it, then the largest rectangle under that skyline.
  const heights = new Array(columns).fill(0);
  let best = { cells: 0, width: 0, height: 0 };
  for (let row = 0; row < rows; row += 1) {
    for (let column = 0; column < columns; column += 1) {
      heights[column] = filled[row][column] ? 0 : heights[column] + 1;
    }
    const stack = [];
    for (let column = 0; column <= columns; column += 1) {
      const height = column === columns ? 0 : heights[column];
      let start = column;
      while (stack.length > 0 && stack.at(-1).height >= height) {
        const open = stack.pop();
        const cells = open.height * (column - open.start);
        if (cells > best.cells) {
          best = { cells, width: column - open.start, height: open.height };
        }
        start = open.start;
      }
      stack.push({ start, height });
    }
  }
  return {
    share: best.cells / (rows * columns),
    size: `${best.width * CELL_PX}x${best.height * CELL_PX}`,
    area: `${Math.round(area.right - area.left)}x${Math.round(area.bottom - area.top)}`
  };
};

/** The width and height of the box around every chart drawing, or zeros when none is drawn. */
const chartSize = (chart) =>
  chart.length === 0
    ? [0, 0]
    : [
        Math.max(...chart.map((box) => box[2])) - Math.min(...chart.map((box) => box[0])),
        Math.max(...chart.map((box) => box[3])) - Math.min(...chart.map((box) => box[1]))
      ];

test(
  'the Service Analytics card fills its body with a larger chart and no large empty area on every view at 1440, 1366, 1280, 1180, 1024 and 390 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDashboard(browser);
      try {
        for (const view of VIEWS) {
          await showView(page, view);
          for (const width of WIDTHS) {
            await resize(page, width);
            const measured = await page.evaluate(cardContent, {
              card: CARD,
              footer: FOOTER,
              listRows: LIST_ROWS,
              innerBox: INNER_BOX
            });
            assert.ok(measured.content.length > 0, `${view}, ${width} px: the card draws nothing`);
            const empty = largestEmpty(measured);
            if (empty.share > EMPTY_SHARE) {
              wrong.push(
                `${view}, ${width} px: an empty ${empty.size} px area covers ${(empty.share * 100).toFixed(1)}% of the ${empty.area} px card body`
              );
            }
            const [chartWidth, chartHeight] = chartSize(measured.chart);
            const before = DONUT_BEFORE[width];
            const drawnAs = `${Math.round(chartWidth)}x${Math.round(chartHeight)} px`;
            if (view === COMPARE) {
              if (measured.wellWidth === null) {
                wrong.push(`${view}, ${width} px: no inner box holds the bars`);
              } else if (chartWidth < measured.wellWidth * BARS_SPAN_SHARE) {
                wrong.push(
                  `${view}, ${width} px: the bars span ${Math.round(chartWidth)} px, under ${BARS_SPAN_SHARE * 100}% of the ${Math.round(measured.wellWidth)} px inside their inner box`
                );
              }
            } else if (before !== undefined) {
              const [beforeWidth, beforeHeight] = before;
              if (width === PHONE) {
                if (chartWidth < beforeWidth - SAME_PX || chartHeight < beforeHeight - SAME_PX) {
                  wrong.push(
                    `${view}, ${width} px: the chart is ${drawnAs}, smaller than the ${beforeWidth}x${beforeHeight} px it was`
                  );
                }
              } else if (chartWidth * chartHeight <= beforeWidth * beforeHeight * GROWTH) {
                wrong.push(
                  `${view}, ${width} px: the chart is ${drawnAs}, not larger than the ${beforeWidth}x${beforeHeight} px it was`
                );
              }
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Service Analytics card leaves empty space or a small chart:\n${wrong.join('\n')}`
      );
    })
);
