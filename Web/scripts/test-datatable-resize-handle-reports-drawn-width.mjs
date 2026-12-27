import assert from 'node:assert/strict';
import test from 'node:test';
import { openEpicLibrary, readColumnHandle, resize, tabTo } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// In a wide window CSS Grid stretches the flexible column wider than its stored width.
// Its resize handle's aria-valuenow reports the drawn width before resize, after an arrow key,
// and after the window changes width.

test(
  'flexible DataTable resize handle reports its drawn width in aria-valuenow',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openEpicLibrary(browser, 1440);
      try {
        await page.evaluate(settle);
        const initial = await readColumnHandle(page, 1);
        assert.ok(initial, 'expected flexible column resize handle');
        const initialWidth = Math.round(initial.drawnWidth);
        assert.ok(
          initialWidth > 260,
          `expected stretched column (>260 px), got ${initialWidth} px`
        );
        assert.equal(
          initial.ariaValueNow,
          initialWidth,
          `initial aria-valuenow ${initial.ariaValueNow} should match drawn width ${initialWidth}`
        );

        await tabTo(page, page.locator('.data-table-resize-handle').nth(1));
        await page.keyboard.press('ArrowRight');
        await page.evaluate(settle);
        const afterArrow = await readColumnHandle(page, 1);
        const afterArrowWidth = Math.round(afterArrow.drawnWidth);
        assert.equal(
          afterArrowWidth - initialWidth,
          8,
          `ArrowRight should widen from ${initialWidth} to ${initialWidth + 8}`
        );
        assert.equal(
          afterArrow.ariaValueNow,
          afterArrowWidth,
          `aria-valuenow after ArrowRight ${afterArrow.ariaValueNow} should match drawn width ${afterArrowWidth}`
        );

        await resize(page, 1680);
        await page.evaluate(settle);
        const afterWiden = await readColumnHandle(page, 1);
        const afterWidenWidth = Math.round(afterWiden.drawnWidth);
        assert.equal(
          afterWiden.ariaValueNow,
          afterWidenWidth,
          `aria-valuenow at 1680 px ${afterWiden.ariaValueNow} should match drawn width ${afterWidenWidth}`
        );

        await resize(page, 1280);
        await page.evaluate(settle);
        const afterNarrow = await readColumnHandle(page, 1);
        const afterNarrowWidth = Math.round(afterNarrow.drawnWidth);
        assert.equal(
          afterNarrow.ariaValueNow,
          afterNarrowWidth,
          `aria-valuenow at 1280 px ${afterNarrow.ariaValueNow} should match drawn width ${afterNarrowWidth}`
        );
      } finally {
        await context.close();
      }
    })
);
