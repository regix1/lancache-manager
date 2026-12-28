import assert from 'node:assert/strict';
import test from 'node:test';
import { openScheduleEditor } from './live-refetch-harness.mjs';
import { loadedBatch, reach, under } from './loading-pieces-harness.mjs';
import { scrollBottomAbove } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// Checks that an open anchored menu stays open and keeps its trigger in place when late data or
// layout shifts push the trigger out of view, while a user wheel scroll, a closing transition, or
// hiding the trigger closes without scrolling back. Runs only with PLAYWRIGHT_PATH set, after
// `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const gearSelector = `button[aria-label="${t('dashboard.downloadsPanel.settings')}"]`;
const timeSelector = `button[aria-label="${t('common.timeFilter.title')}"]`;
const dialogTriggerSelector =
  '.scheduled-prefill-focused-dialog .schedule-interval-picker .ed-trigger';
const dialogViewportSelector = '.scheduled-prefill-focused-dialog .csb-viewport';
const detailedStatsLabel = t('dashboard.downloadsPanel.showDetails');

const dashboard = (shown, held) => ({
  tab: 'dashboard',
  stub: loadedBatch(),
  hold: held ? under('/api/dashboard/batch') : () => false,
  shown
});

const readState = (page, triggerSelector, panelSelector, scrollBoxSelector = null) =>
  page.evaluate(
    ({ trigger, panel, scrollBox }) => {
      const target = [...globalThis.document.querySelectorAll(trigger)].find(
        (element) => element.getBoundingClientRect().width > 0
      );
      const rect = target?.getBoundingClientRect() ?? null;
      const menu = globalThis.document.querySelector(panel);
      const menuRect = menu?.getBoundingClientRect() ?? null;
      const scroller = scrollBox ? globalThis.document.querySelector(scrollBox) : null;
      return {
        innerWidth: globalThis.innerWidth,
        innerHeight: globalThis.innerHeight,
        scrollY: Math.round(globalThis.scrollY),
        boxScrollTop: scroller ? Math.round(scroller.scrollTop) : null,
        top: rect ? Math.round(rect.top) : null,
        bottom: rect ? Math.round(rect.bottom) : null,
        panelTop: menuRect ? Math.round(menuRect.top) : null,
        panelBottom: menuRect ? Math.round(menuRect.bottom) : null,
        closing: menu ? menu.hasAttribute('data-closing') : null,
        open: menu !== null && !menu.hasAttribute('data-closing')
      };
    },
    { trigger: triggerSelector, panel: panelSelector, scrollBox: scrollBoxSelector }
  );

const clickTriggerCenter = async (page, selector) => {
  const box = await page.locator(`${selector}:visible`).first().boundingBox();
  assert.ok(box, `visible trigger for ${selector}`);
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
  await page.evaluate(settle);
};

const insertBlock = (page, selector, where, heightPx) =>
  page.evaluate(
    ({ targetSelector, position, height }) => {
      const block = globalThis.document.createElement('div');
      block.style.height = `${height}px`;
      block.style.flexShrink = '0';
      const target = globalThis.document.querySelector(targetSelector);
      if (!target) throw new Error(`missing insert target ${targetSelector}`);
      target.insertAdjacentElement(position, block);
    },
    { targetSelector: selector, position: where, height: heightPx }
  );

const watchClosingAndInsert = async (page, panelSelector, targetSelector, position, heightPx) => {
  await page.evaluate(
    ({ panel, target, where, height }) => {
      const menu = globalThis.document.querySelector(panel);
      if (!menu) throw new Error(`missing panel ${panel}`);
      globalThis.__sawClosing = false;
      const observer = new globalThis.MutationObserver(() => {
        if (!menu.hasAttribute('data-closing')) return;
        globalThis.__sawClosing = true;
        observer.disconnect();
        const block = globalThis.document.createElement('div');
        block.style.height = `${height}px`;
        block.style.flexShrink = '0';
        const anchor = globalThis.document.querySelector(target);
        if (!anchor) throw new Error(`missing target ${target}`);
        anchor.insertAdjacentElement(where, block);
      });
      observer.observe(menu, { attributes: true, attributeFilter: ['data-closing'] });
    },
    { panel: panelSelector, target: targetSelector, where: position, height: heightPx }
  );
};

for (const width of [390, 320]) {
  test(
    `page (gear, ${width}px): late data keeps menu open and usable`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const opened = await reach(browser, dashboard(gearSelector, true), width);
        assert.ok(opened, 'the Dashboard never showed the gear');
        const { context, page, held } = opened;
        try {
          const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
          assert.equal(measuredWidth, width, 'dashboard viewport width');
          // Low enough that seven services, two more than the loading chart holds room for, push the
          // gear off the screen.
          await scrollBottomAbove(page.locator(gearSelector), 20);
          await clickTriggerCenter(page, gearSelector);
          const before = await readState(page, gearSelector, '.am-dropdown');
          assert.equal(before.open, true, 'gear menu opens while batch is held');

          const detailedBefore = await page
            .locator('.am-dropdown button', { hasText: detailedStatsLabel })
            .first()
            .getAttribute('aria-pressed');
          assert.equal(detailedBefore, 'false', 'detailed stats starts off');

          await held.release(loadedBatch());
          await page.waitForTimeout(1500);

          const after = await readState(page, gearSelector, '.am-dropdown');
          assert.equal(
            after.open,
            true,
            `gear menu stayed open: ${JSON.stringify({ before, after })}`
          );
          assert.ok(
            after.top !== null &&
              after.bottom !== null &&
              after.top >= 0 &&
              after.bottom <= after.innerHeight,
            `gear stayed inside viewport: ${JSON.stringify(after)}`
          );
          assert.ok(
            Math.abs(after.top - before.top) <= 40,
            `gear stayed near its previous screen position: ${JSON.stringify({ before, after })}`
          );

          await page
            .locator('.am-dropdown button', { hasText: detailedStatsLabel })
            .first()
            .click();
          await page.locator('.am-dropdown').waitFor({ state: 'detached', timeout: 2000 });
          await page.evaluate(settle);

          await clickTriggerCenter(page, gearSelector);
          const detailedAfter = await page
            .locator('.am-dropdown button', { hasText: detailedStatsLabel })
            .first()
            .getAttribute('aria-pressed');
          assert.equal(
            detailedAfter,
            'true',
            'clicking detailed stats inside kept menu toggles state'
          );
        } finally {
          await context.close();
        }
      });
    }
  );
}

for (const blockHeight of [1500, 100]) {
  test(
    `dialog (Run every, 390x540): ${blockHeight}px shift keeps menu open and page still`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const { context, page, trigger } = await openScheduleEditor(browser, {
          width: 390,
          height: 540,
          t
        });
        try {
          const width = await page.evaluate(() => globalThis.innerWidth);
          assert.equal(width, 390, 'dialog viewport width');
          await trigger.scrollIntoViewIfNeeded();
          await page.evaluate(settle);
          await clickTriggerCenter(page, dialogTriggerSelector);

          const before = await readState(
            page,
            dialogTriggerSelector,
            '.ed-dropdown',
            dialogViewportSelector
          );
          assert.equal(before.open, true, 'interval menu opens in dialog');

          await insertBlock(page, dialogViewportSelector, 'afterbegin', blockHeight);
          await page.waitForTimeout(1500);

          const after = await readState(
            page,
            dialogTriggerSelector,
            '.ed-dropdown',
            dialogViewportSelector
          );
          assert.equal(
            after.open,
            true,
            `dialog menu stayed open: ${JSON.stringify({ before, after })}`
          );
          assert.ok(
            Math.abs(after.top - before.top) <= 40,
            `dialog trigger returned near its position: ${JSON.stringify({ before, after })}`
          );
          assert.equal(
            after.scrollY,
            before.scrollY,
            `page behind dialog stayed still: ${JSON.stringify({ before, after })}`
          );
        } finally {
          await context.close();
        }
      });
    }
  );
}

for (const width of [390, 1440]) {
  test(
    `header (time range, ${width}px): 1500px shift keeps menu open`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const opened = await reach(browser, dashboard(timeSelector, false), width);
        assert.ok(opened, 'the Dashboard never showed the time range button');
        const { context, page } = opened;
        try {
          const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
          assert.equal(measuredWidth, width, 'dashboard viewport width');
          await clickTriggerCenter(page, timeSelector);
          const before = await readState(page, timeSelector, '.ed-dropdown');
          assert.equal(before.open, true, 'time range menu opens');

          await insertBlock(page, 'header', 'beforebegin', 1500);
          await page.waitForTimeout(1500);

          const after = await readState(page, timeSelector, '.ed-dropdown');
          assert.equal(
            after.open,
            true,
            `time range menu stayed open: ${JSON.stringify({ before, after })}`
          );
          assert.ok(
            Math.abs(after.top - before.top) <= 40,
            `time range trigger returned near its position: ${JSON.stringify({ before, after })}`
          );
        } finally {
          await context.close();
        }
      });
    }
  );
}

test(
  'page (gear, 390px): user wheel scroll closes menu without scrolling back',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const opened = await reach(browser, dashboard(gearSelector, false), 390);
      assert.ok(opened, 'the Dashboard never showed the gear');
      const { context, page } = opened;
      try {
        const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(measuredWidth, 390, 'dashboard viewport width');
        await scrollBottomAbove(page.locator(gearSelector), 120);
        await clickTriggerCenter(page, gearSelector);
        const before = await readState(page, gearSelector, '.am-dropdown');
        assert.equal(before.open, true, 'gear menu opens');

        await page.mouse.move(20, 300);
        await page.mouse.wheel(0, -900);
        await page.locator('.am-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const after = await readState(page, gearSelector, '.am-dropdown');
        assert.equal(
          after.open,
          false,
          `gear menu closed on user scroll: ${JSON.stringify(after)}`
        );
        assert.ok(
          after.scrollY <= before.scrollY - 500,
          `page stayed scrolled after user wheel: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'header (time range, 390px): user wheel scroll closes menu without scrolling back',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const opened = await reach(browser, dashboard(timeSelector, false), 390);
      assert.ok(opened, 'the Dashboard never showed the time range button');
      const { context, page } = opened;
      try {
        const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(measuredWidth, 390, 'dashboard viewport width');
        await clickTriggerCenter(page, timeSelector);
        const before = await readState(page, timeSelector, '.ed-dropdown');
        assert.equal(before.open, true, 'time range menu opens');

        await page.mouse.move(20, 600);
        await page.mouse.wheel(0, 900);
        await page.locator('.ed-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const after = await readState(page, timeSelector, '.ed-dropdown');
        assert.equal(
          after.open,
          false,
          `time range menu closed on user scroll: ${JSON.stringify(after)}`
        );
        assert.ok(
          after.scrollY >= before.scrollY + 500,
          `page stayed scrolled after user wheel: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'dialog (Run every, 390x540): user wheel scroll closes menu without scrolling back',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page, trigger } = await openScheduleEditor(browser, {
        width: 390,
        height: 540,
        t
      });
      try {
        const width = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(width, 390, 'dialog viewport width');
        await trigger.scrollIntoViewIfNeeded();
        await page.evaluate(settle);
        await clickTriggerCenter(page, dialogTriggerSelector);
        const before = await readState(
          page,
          dialogTriggerSelector,
          '.ed-dropdown',
          dialogViewportSelector
        );
        assert.equal(before.open, true, 'dialog menu opens');

        await page.mouse.move(40, 150);
        await page.mouse.wheel(0, 900);
        await page.locator('.ed-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const after = await readState(
          page,
          dialogTriggerSelector,
          '.ed-dropdown',
          dialogViewportSelector
        );
        assert.equal(
          after.open,
          false,
          `dialog menu closed on user scroll: ${JSON.stringify(after)}`
        );
        assert.ok(
          after.boxScrollTop >= before.boxScrollTop + 500,
          `dialog box stayed scrolled after user wheel: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'page (gear, 390px): closing menu does not scroll when data arrives',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      let baselineScrollY = null;
      {
        const opened = await reach(browser, dashboard(gearSelector, true), 390);
        assert.ok(opened, 'the Dashboard never showed the gear');
        const { context, page, held } = opened;
        try {
          const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
          assert.equal(measuredWidth, 390, 'dashboard viewport width');
          await scrollBottomAbove(page.locator(gearSelector), 120);
          await held.release(loadedBatch());
          await page.waitForTimeout(1500);
          baselineScrollY = await page.evaluate(() => Math.round(globalThis.scrollY));
        } finally {
          await context.close();
        }
      }

      const opened = await reach(browser, dashboard(gearSelector, true), 390);
      assert.ok(opened, 'the Dashboard never showed the gear');
      const { context, page, held } = opened;
      try {
        await scrollBottomAbove(page.locator(gearSelector), 120);
        await clickTriggerCenter(page, gearSelector);
        await page.exposeFunction('__releaseClosingBatch', () => held.release(loadedBatch()));
        await page.evaluate(() => {
          const menu = globalThis.document.querySelector('.am-dropdown');
          if (!menu) throw new Error('missing gear menu');
          globalThis.__sawClosing = false;
          const observer = new globalThis.MutationObserver(() => {
            if (!menu.hasAttribute('data-closing')) return;
            globalThis.__sawClosing = true;
            observer.disconnect();
            globalThis.__releaseClosingBatch();
          });
          observer.observe(menu, { attributes: true, attributeFilter: ['data-closing'] });
        });

        await page.keyboard.press('Escape');
        await page.locator('.am-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const sawClosing = await page.evaluate(() => globalThis.__sawClosing);
        const after = await readState(page, gearSelector, '.am-dropdown');
        assert.equal(sawClosing, true, 'batch released while gear menu carried data-closing');
        assert.equal(after.open, false, 'gear menu finished closing');
        assert.ok(
          Math.abs(after.scrollY - baselineScrollY) <= 1,
          `closing gear menu matched unopened scrollY: ${JSON.stringify({ baselineScrollY, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'header (time range, 390px): closing menu does not scroll on 1500px shift',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const opened = await reach(browser, dashboard(timeSelector, false), 390);
      assert.ok(opened, 'the Dashboard never showed the time range button');
      const { context, page } = opened;
      try {
        const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(measuredWidth, 390, 'dashboard viewport width');
        await clickTriggerCenter(page, timeSelector);
        const before = await readState(page, timeSelector, '.ed-dropdown');
        await watchClosingAndInsert(page, '.ed-dropdown', 'header', 'beforebegin', 1500);

        await page.keyboard.press('Escape');
        await page.locator('.ed-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const sawClosing = await page.evaluate(() => globalThis.__sawClosing);
        const after = await readState(page, timeSelector, '.ed-dropdown');
        assert.equal(sawClosing, true, 'shift ran while time range menu was closing');
        assert.equal(after.open, false, 'time range menu finished closing');
        assert.equal(
          after.scrollY,
          before.scrollY,
          `closing menu did not scroll: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'dialog (Run every, 390x540): closing menu does not scroll on 1500px shift',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page, trigger } = await openScheduleEditor(browser, {
        width: 390,
        height: 540,
        t
      });
      try {
        const width = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(width, 390, 'dialog viewport width');
        await trigger.scrollIntoViewIfNeeded();
        await page.evaluate(settle);
        await clickTriggerCenter(page, dialogTriggerSelector);
        const before = await readState(
          page,
          dialogTriggerSelector,
          '.ed-dropdown',
          dialogViewportSelector
        );
        await watchClosingAndInsert(
          page,
          '.ed-dropdown',
          dialogViewportSelector,
          'afterbegin',
          1500
        );

        await page.keyboard.press('Escape');
        await page.locator('.ed-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const sawClosing = await page.evaluate(() => globalThis.__sawClosing);
        const after = await readState(
          page,
          dialogTriggerSelector,
          '.ed-dropdown',
          dialogViewportSelector
        );
        assert.equal(sawClosing, true, 'shift ran while dialog menu carried data-closing');
        assert.equal(after.open, false, 'dialog menu finished closing');
        assert.equal(
          after.boxScrollTop,
          before.boxScrollTop,
          `dialog box did not scroll: ${JSON.stringify({ before, after })}`
        );
        assert.equal(
          after.scrollY,
          before.scrollY,
          `page behind dialog did not scroll: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'page (gear, 390px): hiding trigger wrapper closes menu without scrolling',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const opened = await reach(browser, dashboard(gearSelector, false), 390);
      assert.ok(opened, 'the Dashboard never showed the gear');
      const { context, page } = opened;
      try {
        const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(measuredWidth, 390, 'dashboard viewport width');
        await scrollBottomAbove(page.locator(gearSelector), 120);
        await clickTriggerCenter(page, gearSelector);
        const before = await readState(page, gearSelector, '.am-dropdown');
        assert.equal(before.open, true, 'gear menu opens');

        await page.evaluate((selector) => {
          const triggerBox = globalThis.document
            .querySelector(selector)
            ?.closest('[data-action-menu-trigger="true"]');
          if (!triggerBox) throw new Error('missing action menu trigger box');
          triggerBox.style.display = 'none';
        }, gearSelector);
        await page.locator('.am-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const after = await readState(page, gearSelector, '.am-dropdown');
        assert.equal(
          after.open,
          false,
          `gear menu closed when wrapper hidden: ${JSON.stringify(after)}`
        );
        assert.equal(
          after.scrollY,
          before.scrollY,
          `page did not scroll: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'header (time range, 390px): hiding trigger closes menu without scrolling',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const opened = await reach(browser, dashboard(timeSelector, false), 390);
      assert.ok(opened, 'the Dashboard never showed the time range button');
      const { context, page } = opened;
      try {
        const measuredWidth = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(measuredWidth, 390, 'dashboard viewport width');
        await clickTriggerCenter(page, timeSelector);
        const before = await readState(page, timeSelector, '.ed-dropdown');
        assert.equal(before.open, true, 'time range menu opens');

        await page.evaluate((selector) => {
          for (const button of globalThis.document.querySelectorAll(selector)) {
            button.style.display = 'none';
          }
        }, timeSelector);
        await page.locator('.ed-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const after = await readState(page, timeSelector, '.ed-dropdown');
        assert.equal(
          after.open,
          false,
          `time range menu closed when hidden: ${JSON.stringify(after)}`
        );
        assert.equal(
          after.scrollY,
          before.scrollY,
          `page did not scroll: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'dialog (Run every, 390x540): hiding trigger closes menu without scrolling',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page, trigger } = await openScheduleEditor(browser, {
        width: 390,
        height: 540,
        t
      });
      try {
        const width = await page.evaluate(() => globalThis.innerWidth);
        assert.equal(width, 390, 'dialog viewport width');
        await trigger.scrollIntoViewIfNeeded();
        await page.evaluate(settle);
        await clickTriggerCenter(page, dialogTriggerSelector);
        const before = await readState(
          page,
          dialogTriggerSelector,
          '.ed-dropdown',
          dialogViewportSelector
        );
        assert.equal(before.open, true, 'dialog menu opens');

        await trigger.evaluate((element) => {
          element.style.display = 'none';
        });
        await page.locator('.ed-dropdown').waitFor({ state: 'detached' });
        await page.waitForTimeout(1500);

        const after = await readState(
          page,
          dialogTriggerSelector,
          '.ed-dropdown',
          dialogViewportSelector
        );
        assert.equal(after.open, false, `dialog menu closed when hidden: ${JSON.stringify(after)}`);
        assert.equal(
          after.boxScrollTop,
          before.boxScrollTop,
          `dialog box did not scroll: ${JSON.stringify({ before, after })}`
        );
        assert.equal(
          after.scrollY,
          before.scrollY,
          `page behind dialog did not scroll: ${JSON.stringify({ before, after })}`
        );
      } finally {
        await context.close();
      }
    });
  }
);
