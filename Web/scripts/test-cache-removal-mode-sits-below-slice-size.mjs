import assert from 'node:assert/strict';
import test from 'node:test';
import { server, settle, withBrowser } from './transpile-module.mjs';
import { answers, openStorage } from './tab-page.mjs';

// Management > Storage > Cache Settings in the built app (run `npm run build` first): the removal
// mode block sits below the slice-size block in the same section, its help line stays short with
// the longer reason behind its help button, and no line of the page spills past its box on a phone.

const SLICE_LABEL = 'Cache slice size';
const REMOVAL_LABEL = 'Cache removal mode';
// The help line is meant to read as about twelve words; anything longer belongs in the popover.
const HELP_LINE_MAX_WORDS = 14;

const readSettings = ({ sliceLabel, removalLabel }) => {
  const doc = globalThis.document;
  const blockOf = (label) =>
    [...doc.querySelectorAll('p.mgmt-subhead')]
      .find((subhead) => subhead.textContent?.trim().toLowerCase() === label.toLowerCase())
      ?.closest('div.space-y-3');
  const slice = blockOf(sliceLabel);
  const removal = blockOf(removalLabel);
  const helpLine = removal?.querySelector('p.mgmt-subhead + p');
  const helpText = [...(helpLine?.childNodes ?? [])]
    .filter((node) => node.nodeType === globalThis.Node.TEXT_NODE)
    .map((node) => node.textContent)
    .join(' ')
    .trim();
  const overflowing = [];
  for (const el of doc.querySelectorAll('p, button, li')) {
    const box = el.getBoundingClientRect();
    // An icon-only help button reaches past its box on purpose: `pointer-target-44` widens its tap
    // area, which scrollWidth counts. Only text can spill.
    if (box.width === 0 || box.height === 0 || !el.textContent?.trim()) continue;
    if (el.scrollWidth > el.clientWidth + 2) {
      overflowing.push(
        `${el.textContent?.trim().slice(0, 40)} (${el.scrollWidth}/${el.clientWidth})`
      );
    }
  }
  return {
    innerWidth: globalThis.innerWidth,
    found: { slice: Boolean(slice), removal: Boolean(removal) },
    sameSection: Boolean(slice && removal && slice.parentElement === removal.parentElement),
    sliceBottom: slice?.getBoundingClientRect().bottom ?? null,
    removalTop: removal?.getBoundingClientRect().top ?? null,
    helpWords: helpText.split(/\s+/).filter(Boolean).length,
    helpButtonInLine: Boolean(helpLine?.querySelector('.help-popover-trigger')),
    overflowing
  };
};

test(
  'the cache removal mode block sits below the slice-size block with a short help line, and no text spills at phone widths',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      for (const width of [1440, 390, 320]) {
        const stub = answers();
        stub['/api/system/cache-slice-size'] = { sliceSizeBytes: 1048576 };
        stub['/api/system/cache-removal-mode'] = { mode: 'thorough' };
        const { context, page } = await openStorage(browser, { width, route: server(stub) });
        try {
          await page
            .locator('p.mgmt-subhead', { hasText: REMOVAL_LABEL })
            .locator('xpath=../..')
            .locator('[role="radiogroup"]')
            .waitFor({ state: 'visible', timeout: 5000 });
          await page.evaluate(settle);
          const shown = await page.evaluate(readSettings, {
            sliceLabel: SLICE_LABEL,
            removalLabel: REMOVAL_LABEL
          });
          assert.equal(shown.innerWidth, width);
          assert.deepEqual(shown.found, { slice: true, removal: true }, `blocks at ${width}px`);
          assert.ok(shown.sameSection, `both blocks share one section at ${width}px`);
          assert.ok(
            shown.removalTop >= shown.sliceBottom,
            `removal block top ${shown.removalTop} sits above slice-size bottom ${shown.sliceBottom} at ${width}px`
          );
          assert.ok(
            shown.helpWords > 0 && shown.helpWords <= HELP_LINE_MAX_WORDS,
            `help line has ${shown.helpWords} words at ${width}px`
          );
          assert.ok(
            shown.helpButtonInLine,
            `the longer reason sits behind a help button at ${width}px`
          );
          if (width < 1024) {
            assert.deepEqual(shown.overflowing, [], `text spills past its box at ${width}px`);
          }
        } finally {
          await context.close();
        }
      }
    });
  }
);
