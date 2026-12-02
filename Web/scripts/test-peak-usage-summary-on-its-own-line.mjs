import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard's Peak usage card in the built app (run `npm run build` first), filled by the app's
// own Demo Mode, on a 390 px phone: its summary line ("7 days · Most active: Afternoon") sits on one
// line of its own under the title, every word whole, with the range dropdown after it, never beside
// it. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const PHONE = 390;
const CARD = '.widget-card';
// The card's range dropdown.
const PICKER = '.peak-usage-metric-select';

/**
 * Runs in the page: in the card whose title is `title`, the pieces of the summary line that holds
 * `mostActive` (each with its box and whether its text is cut), the title's box and the box of the
 * summary's range dropdown.
 */
const summaryLine = ({ card, title, mostActive, picker }) => {
  const heading = [...globalThis.document.querySelectorAll(`${card} h3`)].find(
    (element) => element.textContent.trim() === title
  );
  const panel = heading?.closest(card);
  const label = [...(panel?.querySelectorAll('span') ?? [])].find(
    (element) => element.textContent.trim() === mostActive
  );
  if (!label) return null;
  const line = label.parentElement;
  const boxOf = (element) => {
    const box = element.getBoundingClientRect();
    return {
      top: Math.round(box.top),
      bottom: Math.round(box.bottom),
      right: Math.round(box.right)
    };
  };
  const dropdown = panel.querySelector(picker);
  return {
    title: boxOf(heading),
    pieces: [...line.children].map((piece) => ({
      text: piece.innerText.trim(),
      lines: piece.getClientRects().length,
      cut: piece.scrollWidth > piece.clientWidth + 1,
      ...boxOf(piece)
    })),
    line: boxOf(line),
    dropdown: dropdown ? boxOf(dropdown) : null
  };
};

test(
  'the Peak usage summary sits whole on its own line under the title on a phone',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const title = t('widgets.peakUsageHours.title');
      const { context, page } = await openDemo(browser, { width: PHONE });
      let summary;
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, `${CARD} h3:text-is("${title}")`)),
          'the Dashboard never drew the Peak usage card'
        );
        await page.evaluate(settle);
        summary = await page.evaluate(summaryLine, {
          card: CARD,
          title,
          mostActive: t('widgets.peakUsageHours.mostActive'),
          picker: PICKER
        });
      } finally {
        await context.close();
      }
      assert.ok(summary, 'the Peak usage card shows no "Most active" summary');
      const wrong = [];
      const tops = new Set(summary.pieces.map(({ top }) => top));
      if (tops.size > 1) wrong.push(`its pieces start on ${tops.size} different lines`);
      for (const piece of summary.pieces) {
        if (piece.lines > 1) wrong.push(`"${piece.text}" breaks over ${piece.lines} lines`);
        if (piece.cut) wrong.push(`"${piece.text}" is cut`);
      }
      if (summary.line.top < summary.title.bottom) wrong.push('it sits beside the title');
      assert.ok(summary.dropdown, 'the Peak usage card draws no range dropdown');
      if (summary.dropdown.top < summary.line.bottom) {
        wrong.push(
          `the range dropdown (top ${summary.dropdown.top} px) sits beside the summary (bottom ${summary.line.bottom} px), not after it`
        );
      }
      assert.deepEqual(
        wrong,
        [],
        `the Peak usage summary does not read whole at ${PHONE} px:\n${wrong.join('\n')}`
      );
    })
);
