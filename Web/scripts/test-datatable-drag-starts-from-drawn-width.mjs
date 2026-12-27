import assert from 'node:assert/strict';
import test from 'node:test';
import { openEpicLibrary, readColumnHandle } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// Dragging the right edge of the stretched flexible column starts from its drawn width,
// so a 50 px drag to the right widens the column by 50 px right away.

test(
  'dragging a stretched flexible DataTable column edge widens it by the drag distance',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openEpicLibrary(browser, 1440);
      try {
        await page.evaluate(settle);
        const handle = page.locator('.data-table-resize-handle').nth(1);
        const beforeHandle = await readColumnHandle(page, 1);
        const before = beforeHandle ? Math.round(beforeHandle.drawnWidth) : null;
        assert.ok(
          before !== null && before > 260,
          `expected stretched column (>260), got ${before}`
        );

        const box = await handle.boundingBox();
        assert.ok(box, 'expected resize handle bounding box');
        const startX = box.x + box.width / 2;
        const startY = box.y + box.height / 2;

        await page.mouse.move(startX, startY);
        await page.mouse.down();
        await page.mouse.move(startX + 50, startY, { steps: 5 });
        await page.mouse.up();
        await page.evaluate(settle);

        const afterHandle = await readColumnHandle(page, 1);
        const after = afterHandle ? Math.round(afterHandle.drawnWidth) : null;
        assert.equal(
          after - before,
          50,
          `50 px drag should widen column from ${before} to ${before + 50}, got ${after}`
        );
      } finally {
        await context.close();
      }
    })
);
