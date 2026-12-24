import assert from 'node:assert/strict';
import test from 'node:test';
import { openMinutesBox, openScheduleEditor, schedulesAnswers } from './live-refetch-harness.mjs';
import { closeMenu, isFocused, openTab, resize, scrollBottomAbove, waitGone } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Checks ScheduleIntervalPicker in the Service Schedules table, the Scheduled Prefill table and the
// Edit schedule dialog: full label at 1440 px, minutes box fully on screen and hit-testable when
// anchored low or inside a short dialog, box width bounded by its trigger or content, 44 px input
// height on phone widths, click-inside vs click-outside, Enter commit, and Tab/Shift+Tab traversal.
// Runs only with PLAYWRIGHT_PATH set, after `npm run build`.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const POP = '.schedule-interval-popover';
const INPUT = `${POP} .schedule-interval-picker-input`;

const measureBoxOnScreen = (page, triggerLocator) =>
  page
    .evaluate(
      async ({ popSel }) => {
        const box = globalThis.document.querySelector(popSel);
        if (!box) return { present: false };
        const r = box.getBoundingClientRect();
        const input = box.querySelector('input');
        const apply = box.querySelector('button');
        const hitCenter = (el) => {
          if (!el) return false;
          const b = el.getBoundingClientRect();
          const hit = globalThis.document.elementFromPoint(
            b.left + b.width / 2,
            b.top + b.height / 2
          );
          return hit !== null && (hit === el || el.contains(hit));
        };
        const clippedBy = [];
        for (
          let a = box.parentElement;
          a && a !== globalThis.document.documentElement;
          a = a.parentElement
        ) {
          if (a === globalThis.document.body) continue;
          const oy = globalThis.getComputedStyle(a).overflowY;
          if (!/hidden|clip|auto|scroll/.test(oy)) continue;
          const ar = a.getBoundingClientRect();
          if (r.top < ar.top - 0.5 || r.bottom > ar.bottom + 0.5) {
            clippedBy.push(
              `${a.className || a.tagName} (${ar.top.toFixed(1)}..${ar.bottom.toFixed(1)})`
            );
          }
        }
        const children = [...box.children].map((child) => {
          const cr = child.getBoundingClientRect();
          return { tag: child.tagName, width: cr.width, right: cr.right, left: cr.left };
        });
        const contentWidth =
          children.reduce((sum, child) => sum + child.width, 0) +
          (children.length - 1) * parseFloat(globalThis.getComputedStyle(box).gap || '0') +
          parseFloat(globalThis.getComputedStyle(box).paddingLeft || '0') +
          parseFloat(globalThis.getComputedStyle(box).paddingRight || '0') +
          parseFloat(globalThis.getComputedStyle(box).borderLeftWidth || '0') +
          parseFloat(globalThis.getComputedStyle(box).borderRightWidth || '0');
        return {
          present: true,
          left: r.left,
          right: r.right,
          top: r.top,
          bottom: r.bottom,
          width: r.width,
          height: r.height,
          contentWidth,
          innerWidth: globalThis.innerWidth,
          innerHeight: globalThis.innerHeight,
          inputHeight: input?.getBoundingClientRect().height ?? 0,
          inputHit: hitCenter(input),
          applyHit: hitCenter(apply),
          clippedBy
        };
      },
      { popSel: POP }
    )
    .then(async (box) => ({
      ...box,
      triggerWidth: (await triggerLocator.boundingBox())?.width ?? 0
    }));

const assertBoxWhole = (m, where, { expectPhoneInput = false, checkCompactWidth = false } = {}) => {
  assert.equal(m.present, true, `${where}: minutes box is not rendered`);
  assert.ok(
    m.top >= -0.5 && m.bottom <= m.innerHeight + 0.5,
    `${where}: minutes box clipped vertically (${m.top.toFixed(1)}..${m.bottom.toFixed(1)} in ${m.innerHeight})`
  );
  assert.ok(
    m.left >= -0.5 && m.right <= m.innerWidth + 0.5,
    `${where}: minutes box clipped horizontally (${m.left.toFixed(1)}..${m.right.toFixed(1)} in ${m.innerWidth})`
  );
  assert.deepEqual(m.clippedBy, [], `${where}: clipped by ancestor scroll/overflow container`);
  assert.equal(
    m.inputHit,
    true,
    `${where}: center of minutes input failed elementFromPoint hit test`
  );
  assert.equal(
    m.applyHit,
    true,
    `${where}: center of Apply button failed elementFromPoint hit test`
  );
  if (expectPhoneInput) {
    assert.ok(
      m.inputHeight >= 44 - 0.5,
      `${where}: minutes input height ${m.inputHeight.toFixed(1)} px < 44 px`
    );
  }
  if (checkCompactWidth) {
    const maxExpected = Math.max(m.triggerWidth, m.contentWidth) + 2;
    assert.ok(
      m.width <= maxExpected,
      `${where}: minutes box width ${m.width.toFixed(1)} px exceeds trigger (${m.triggerWidth.toFixed(1)}) and content (${m.contentWidth.toFixed(1)})`
    );
  }
};

test(
  'Service Schedules closed picker shows the full "Every few minutes…" label at 1440 px',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'schedules' },
        route: server(schedulesAnswers('dark-default')),
        tab: 'management',
        shown: '.schedule-interval-picker--ghost .ed-trigger'
      });
      try {
        assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440);
        const trigger = page.locator('.schedule-interval-picker--ghost .ed-trigger').first();
        await openMinutesBox(page, trigger, t);
        const label = await trigger.evaluate((el) => {
          const leaf = [...el.querySelectorAll('*')].find(
            (node) => node.children.length === 0 && node.textContent.trim().length > 0
          );
          return {
            text: leaf?.textContent.trim() ?? '',
            scrollWidth: leaf?.scrollWidth ?? 0,
            clientWidth: leaf?.clientWidth ?? 0
          };
        });
        assert.equal(label.text, t('management.schedules.intervals.custom'));
        assert.ok(
          label.scrollWidth <= label.clientWidth,
          `closed picker label clipped at 1440 px: "${label.text}" (${label.scrollWidth} > ${label.clientWidth})`
        );
        // Box width at 1440 px must stay bounded by trigger/content, never the whole page.
        const box = await measureBoxOnScreen(page, trigger);
        assertBoxWhole(box, 'Service Schedules row 1 at 1440x900', { checkCompactWidth: true });
      } finally {
        await context.close();
      }
    })
);

test(
  'minutes box stays whole on screen in the dialog and low table rows across viewports',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      // Dialog sizes: 390x540, 390x844, 1440x900.
      for (const [width, height, expectPhoneInput] of [
        [390, 540, true],
        [390, 844, true],
        [1440, 900, false]
      ]) {
        const where = `Edit schedule dialog at ${width}x${height}`;
        const { context, page, dialog, trigger } = await openScheduleEditor(browser, {
          width,
          height,
          t
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
          await openMinutesBox(page, trigger, t);
          const box = await measureBoxOnScreen(page, trigger);
          assertBoxWhole(box, where, {
            expectPhoneInput,
            checkCompactWidth: width === 1440
          });

          // Clicking inside the input keeps the box open; clicking a label outside closes it.
          await page.locator(INPUT).click();
          await page.evaluate(settle);
          assert.equal(
            await page.locator(POP).count(),
            1,
            `${where}: clicking input closed the box`
          );
          await dialog.locator('.scheduled-prefill-config-modal__global-label').first().click();
          await waitGone(page, POP);
          assert.equal(
            await page.locator(POP).count(),
            0,
            `${where}: outside click kept the box open`
          );
          assert.equal(await dialog.isVisible(), true, `${where}: outside click closed the dialog`);

          // Reopen, enter 25, press Enter -> commits and focuses trigger.
          await openMinutesBox(page, trigger, t);
          await page.keyboard.type('25');
          await page.keyboard.press('Enter');
          await waitGone(page, POP);
          assert.equal(await page.locator(POP).count(), 0, `${where}: Enter did not close the box`);
          assert.ok(
            (await trigger.innerText()).includes('25'),
            `${where}: Enter did not commit 25 minutes`
          );
          assert.equal(
            await isFocused(trigger),
            true,
            `${where}: focus did not return to trigger after Enter`
          );
        } finally {
          await context.close();
        }
      }

      // Low Scheduled Prefill row at 1440x900 (30 px above bottom edge).
      {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'schedules' },
          route: server(schedulesAnswers('dark-default')),
          tab: 'management',
          shown: '.scheduled-prefill-schedule-table__cell--interval'
        });
        try {
          const last = page
            .locator('.scheduled-prefill-schedule-table__cell--interval .ed-trigger')
            .filter({ visible: true })
            .last();
          await last.scrollIntoViewIfNeeded();
          await scrollBottomAbove(last, 30);
          await openMinutesBox(page, last, t);
          const box = await measureBoxOnScreen(page, last);
          assertBoxWhole(box, 'Scheduled Prefill low row at 1440x900', { checkCompactWidth: true });
          await closeMenu(page);
          await waitGone(page, POP);
          assert.equal(await page.locator(POP).count(), 0);
        } finally {
          await context.close();
        }
      }

      // Low Service Schedules row at 390x844 (28 px above bottom edge).
      {
        const { context, page } = await openTab(browser, {
          width: 390,
          language: 'en',
          stored: { 'management-active-section': 'schedules' },
          route: server(schedulesAnswers('dark-default')),
          tab: 'management',
          shown: '.schedule-interval-picker .ed-trigger'
        });
        try {
          await resize(page, 390);
          const last = page
            .locator('.schedule-interval-picker .ed-trigger')
            .filter({ visible: true })
            .first();
          await last.scrollIntoViewIfNeeded();
          await scrollBottomAbove(last, 28);
          await openMinutesBox(page, last, t);
          const box = await measureBoxOnScreen(page, last);
          assertBoxWhole(box, 'Service Schedules low row at 390x844', { expectPhoneInput: true });
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'Tab and Shift+Tab move out of the minutes box and close it in both the dialog and a table row',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const checkTraversal = async (page, trigger, where) => {
        const nextAfterTrigger = () =>
          trigger.evaluateHandle((el) => {
            const selector =
              'a[href],input:not([disabled]),select:not([disabled]),textarea:not([disabled]),button:not([disabled]),[tabindex]:not([tabindex="-1"])';
            const all = [...globalThis.document.querySelectorAll(selector)].filter(
              (node) => node.offsetParent !== null && !node.closest('.schedule-interval-popover')
            );
            const idx = all.indexOf(el);
            return all[idx + 1] ?? null;
          });

        // 1. Tab -> Apply -> Tab -> control after trigger, box closed.
        await openMinutesBox(page, trigger, t);
        await page.waitForFunction(
          (sel) => globalThis.document.activeElement === globalThis.document.querySelector(sel),
          INPUT
        );
        await page.keyboard.press('Tab');
        await page.evaluate(settle);
        const onApply = await page.evaluate(
          (popSel) =>
            globalThis.document.activeElement ===
            globalThis.document.querySelector(`${popSel} button`),
          POP
        );
        assert.equal(onApply, true, `${where}: first Tab did not focus Apply`);

        const expectedNextHandle = await nextAfterTrigger();
        await page.keyboard.press('Tab');
        await waitGone(page, POP);
        assert.equal(
          await page.locator(POP).count(),
          0,
          `${where}: Tab past Apply did not close box`
        );
        const isNext = await page.evaluate(
          (el) => el === globalThis.document.activeElement,
          expectedNextHandle
        );
        assert.equal(isNext, true, `${where}: Tab past Apply did not focus control after trigger`);

        // 2. Shift+Tab from input -> trigger, box closed.
        await openMinutesBox(page, trigger, t);
        await page.waitForFunction(
          (sel) => globalThis.document.activeElement === globalThis.document.querySelector(sel),
          INPUT
        );
        await page.keyboard.press('Shift+Tab');
        await waitGone(page, POP);
        assert.equal(await page.locator(POP).count(), 0, `${where}: Shift+Tab did not close box`);
        assert.equal(await isFocused(trigger), true, `${where}: Shift+Tab did not focus trigger`);

        // 3. Empty input (Apply disabled, input is last control) -> Tab -> control after trigger, box closed.
        await openMinutesBox(page, trigger, t);
        await page.waitForFunction(
          (sel) => globalThis.document.activeElement === globalThis.document.querySelector(sel),
          INPUT
        );
        await page.locator(INPUT).fill('');
        await page.evaluate(settle);
        const expectedAfterEmpty = await nextAfterTrigger();
        await page.keyboard.press('Tab');
        await waitGone(page, POP);
        assert.equal(
          await page.locator(POP).count(),
          0,
          `${where}: Tab from empty input did not close box`
        );
        const isNextAfterEmpty = await page.evaluate(
          (el) => el === globalThis.document.activeElement,
          expectedAfterEmpty
        );
        assert.equal(
          isNextAfterEmpty,
          true,
          `${where}: Tab from empty input did not focus control after trigger`
        );
      };

      // Inside Edit schedule dialog
      {
        const { context, page, trigger } = await openScheduleEditor(browser, {
          width: 1440,
          height: 900,
          t
        });
        try {
          await checkTraversal(page, trigger, 'Edit schedule dialog');
        } finally {
          await context.close();
        }
      }

      // Inside Scheduled Prefill table row
      {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { 'management-active-section': 'schedules' },
          route: server(schedulesAnswers('dark-default')),
          tab: 'management',
          shown: '.scheduled-prefill-schedule-table__cell--interval'
        });
        try {
          const trigger = page
            .locator('.scheduled-prefill-schedule-table__cell--interval .ed-trigger')
            .filter({ visible: true })
            .first();
          await trigger.scrollIntoViewIfNeeded();
          await page.evaluate(settle);
          await checkTraversal(page, trigger, 'Scheduled Prefill table row');
        } finally {
          await context.close();
        }
      }
    })
);
