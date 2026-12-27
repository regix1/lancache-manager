import assert from 'node:assert/strict';
import test from 'node:test';
import { dashboardAnswers } from './live-refetch-harness.mjs';
import {
  cardOrder,
  expandEpicSections,
  isFocused,
  openEpicLibrary,
  openTab,
  readColumnHandle,
  showing,
  showTab,
  tabTo
} from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

const t = translator('en');
const STARTING_CARDS = [
  'bandwidthSaved',
  'cacheHitRatio',
  'activeDownloads',
  'usedSpace',
  'totalCache',
  'addedToCache',
  'totalServed',
  'activeClients'
];
const WIDTH_STORAGE_KEY = 'epic-game-mappings-column-widths-v2';

const openDashboard = (browser, width, stored = {}) =>
  openTab(browser, {
    width,
    language: 'en',
    stored,
    route: server(dashboardAnswers()),
    tab: 'dashboard',
    shown: '[data-card-key]'
  });

const gripName = (cardKey) => t('dashboard.moveCard', { card: t(`dashboard.cards.${cardKey}`) });

const cardGrip = (page, cardKey) =>
  page
    .locator(`[data-card-key="${cardKey}"]`)
    .getByRole('button', { name: gripName(cardKey), exact: true })
    .filter({ visible: true });

const movedText = (cardKey, position, total) =>
  t('dashboard.cardMoved', {
    card: t(`dashboard.cards.${cardKey}`),
    position,
    total
  });

const liveText = (page) =>
  page.evaluate(
    () =>
      globalThis.document.querySelector('.sr-only[aria-live="polite"]')?.textContent?.trim() ?? ''
  );

test(
  'Dashboard cards move with the arrow keys, keep focus, announce positions, and persist',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      // Cases 1-3, 5-6 at 1440 px
      {
        const { context, page } = await openDashboard(browser, 1440);
        try {
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);
          const editVisible = await page
            .getByRole('button', { name: t('dashboard.edit'), exact: true })
            .isVisible();
          assert.equal(editVisible, false, 'no Edit button at 1440 px');

          await tabTo(page, cardGrip(page, 'bandwidthSaved'));
          await page.waitForFunction(() => {
            const active = globalThis.document.activeElement;
            const tooltipBox = active?.closest('[class*="opacity-0"]');
            return tooltipBox ? globalThis.getComputedStyle(tooltipBox).opacity === '1' : false;
          });

          // ArrowRight moves bandwidthSaved to position 2
          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          assert.deepEqual((await cardOrder(page)).slice(0, 2), [
            'cacheHitRatio',
            'bandwidthSaved'
          ]);
          assert.equal(await isFocused(cardGrip(page, 'bandwidthSaved')), true);
          assert.equal(await liveText(page), movedText('bandwidthSaved', 2, 8));

          // ArrowLeft moves it back to position 1
          await page.keyboard.press('ArrowLeft');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);
          assert.equal(await liveText(page), movedText('bandwidthSaved', 1, 8));

          // Extra ArrowLeft at first position changes nothing
          await page.keyboard.press('ArrowLeft');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);

          // ArrowDown and ArrowUp mirror ArrowRight and ArrowLeft
          await page.keyboard.press('ArrowDown');
          await page.evaluate(settle);
          assert.deepEqual((await cardOrder(page)).slice(0, 2), [
            'cacheHitRatio',
            'bandwidthSaved'
          ]);
          assert.equal(await liveText(page), movedText('bandwidthSaved', 2, 8));

          await page.keyboard.press('ArrowUp');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);

          // Case 5: ArrowRight on Hide button or Help button does not move the card
          const firstCard = page.locator('[data-card-key="bandwidthSaved"]');
          const hideBtn = firstCard.getByRole('button', {
            name: t('tooltips.hideThisCard'),
            exact: true
          });
          await hideBtn.focus();
          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);

          const helpBtn = firstCard.locator('button').first();
          await helpBtn.focus();
          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);

          // Case 3: Move again, persist, reload
          await tabTo(page, cardGrip(page, 'bandwidthSaved'));
          await page.keyboard.press('ArrowRight');
          await page.waitForFunction(() => {
            const raw = globalThis.localStorage.getItem('lancache_dashboard_card_order');
            if (!raw) return false;
            const order = JSON.parse(raw);
            return order[0] === 'cacheHitRatio' && order[1] === 'bandwidthSaved';
          });
          await page.reload();
          await page.locator('[data-card-key]').first().waitFor({ state: 'visible' });
          await page.evaluate(settle);
          assert.deepEqual((await cardOrder(page)).slice(0, 2), [
            'cacheHitRatio',
            'bandwidthSaved'
          ]);

          // Case 6: Mouse drag still swaps cards
          await page
            .locator('[data-card-key="cacheHitRatio"]')
            .dragTo(page.locator('[data-card-key="bandwidthSaved"]'));
          await page.evaluate(settle);
          assert.deepEqual((await cardOrder(page)).slice(0, 2), [
            'bandwidthSaved',
            'cacheHitRatio'
          ]);
        } finally {
          await context.close();
        }
      }

      // Case 4: Hidden card never takes a place
      {
        const { context, page } = await openDashboard(browser, 1440, {
          lancache_dashboard_card_visibility: JSON.stringify({ cacheHitRatio: false })
        });
        try {
          await tabTo(page, cardGrip(page, 'bandwidthSaved'));
          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          const order = await cardOrder(page);
          assert.equal(order.length, 7);
          assert.equal(order.includes('cacheHitRatio'), false);
          assert.deepEqual(order.slice(0, 2), ['activeDownloads', 'bandwidthSaved']);
          assert.equal(await liveText(page), movedText('bandwidthSaved', 2, 7));
        } finally {
          await context.close();
        }
      }

      // Case 7: 390 px phone Edit mode
      {
        const { context, page } = await openDashboard(browser, 390);
        try {
          const beforeEditCount = await page
            .getByRole('button', { name: gripName('bandwidthSaved'), exact: true })
            .filter({ visible: true })
            .count();
          assert.equal(beforeEditCount, 0, 'no grip visible before Edit at 390 px');

          await page.getByRole('button', { name: t('dashboard.edit'), exact: true }).click();
          await page.evaluate(settle);

          await cardGrip(page, 'bandwidthSaved').focus();
          await page.keyboard.press('ArrowDown');
          await page.evaluate(settle);
          assert.deepEqual((await cardOrder(page)).slice(0, 2), [
            'cacheHitRatio',
            'bandwidthSaved'
          ]);
          assert.equal(await isFocused(cardGrip(page, 'bandwidthSaved')), true);
          assert.equal(await liveText(page), movedText('bandwidthSaved', 2, 8));

          await page.keyboard.press('ArrowUp');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);

          await page.keyboard.press('ArrowLeft');
          await page.evaluate(settle);
          assert.deepEqual(await cardOrder(page), STARTING_CARDS);

          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          assert.deepEqual((await cardOrder(page)).slice(0, 2), [
            'cacheHitRatio',
            'bandwidthSaved'
          ]);
          assert.equal(await liveText(page), movedText('bandwidthSaved', 2, 8));
        } finally {
          await context.close();
        }
      }
    })
);

test(
  'DataTable column edges resize by keyboard, reset on Enter, persist, stay visible, and avoid container scroll',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      // Cases 8-12 (dark) at 1440 px
      {
        const { context, page } = await openEpicLibrary(browser, 1440);
        try {
          const edgeCount = await page.locator('.data-table-resize-handle').count();
          assert.equal(edgeCount, 5, 'expected five resizable column edges');

          await tabTo(page, page.locator('.data-table-resize-handle').nth(0));
          await page.evaluate(settle);

          // Case 12 (dark): focused edge line has opacity 1 and matches --theme-primary
          await page.waitForFunction(() => {
            const hoverLine = globalThis.document.activeElement?.querySelector(
              '.data-table-resize-line-hover'
            );
            return hoverLine ? globalThis.getComputedStyle(hoverLine).opacity === '1' : false;
          });
          const darkStyle = await page.evaluate(() => {
            const handle = globalThis.document.activeElement;
            const hoverLine = handle?.querySelector('.data-table-resize-line-hover');
            const probe = globalThis.document.createElement('div');
            probe.style.backgroundColor = 'var(--theme-primary)';
            globalThis.document.body.appendChild(probe);
            const primary = globalThis.getComputedStyle(probe).backgroundColor;
            probe.remove();
            const lineStyle = hoverLine ? globalThis.getComputedStyle(hoverLine) : null;
            return {
              opacity: lineStyle?.opacity ?? '',
              backgroundColor: lineStyle?.backgroundColor ?? '',
              primary
            };
          });
          assert.equal(darkStyle.opacity, '1', 'focused edge visible in dark theme');
          assert.equal(
            darkStyle.backgroundColor,
            darkStyle.primary,
            'focused edge uses --theme-primary in dark theme'
          );

          // Case 9: First ArrowRight on flexible GAME column (index 1) widens it on screen by 8 px
          await tabTo(page, page.locator('.data-table-resize-handle').nth(1));
          const gameBefore = (await readColumnHandle(page, 1))?.drawnWidth ?? null;
          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          const gameAfter = (await readColumnHandle(page, 1))?.drawnWidth ?? null;
          assert.equal(
            Math.round(gameAfter - gameBefore),
            8,
            `GAME widened from ${gameBefore} to ${gameAfter}`
          );
          await page.keyboard.press('Enter');
          await page.evaluate(settle);

          // Case 8 & 10: EPIC APP ID (index 2): +8, -8, min floor, Enter reset
          await tabTo(page, page.locator('.data-table-resize-handle').nth(2));
          const idDefault = (await readColumnHandle(page, 2))?.drawnWidth ?? null;
          const idMin = Number(
            await page.locator('.data-table-resize-handle').nth(2).getAttribute('aria-valuemin')
          );
          await page.keyboard.press('ArrowRight');
          await page.evaluate(settle);
          assert.equal(
            Math.round(((await readColumnHandle(page, 2))?.drawnWidth ?? null) - idDefault),
            8
          );

          await page.keyboard.press('ArrowLeft');
          await page.evaluate(settle);
          assert.equal(
            Math.round((await readColumnHandle(page, 2))?.drawnWidth ?? null),
            Math.round(idDefault)
          );

          for (let i = 0; i < 30; i += 1) {
            await page.keyboard.press('ArrowLeft');
          }
          await page.evaluate(settle);
          assert.equal(
            Math.round((await readColumnHandle(page, 2))?.drawnWidth ?? null),
            idMin,
            'stops at aria-valuemin'
          );

          await page.keyboard.press('Enter');
          await page.evaluate(settle);
          assert.equal(
            Math.round((await readColumnHandle(page, 2))?.drawnWidth ?? null),
            Math.round(idDefault),
            'Enter restores default width'
          );

          // Case 11: Persist across reload
          await page.keyboard.press('ArrowRight');
          await page.keyboard.press('ArrowRight');
          const expectedWidth = Math.round(idDefault + 16);
          await page.waitForFunction(
            ({ storageKey, target }) => {
              const raw = globalThis.localStorage.getItem(storageKey);
              if (!raw) return false;
              const saved = JSON.parse(raw);
              return Math.round(saved.appId ?? 0) === target;
            },
            { storageKey: WIDTH_STORAGE_KEY, target: expectedWidth }
          );
          await page.reload();
          const daemonTitle = 'management.sections.integrations.epicDaemonStatus.title';
          const shownSelector = `[role="button"]:has-text("${t(daemonTitle)}")`;
          const showed = await showTab(page, 'management', showing(page, shownSelector));
          assert.equal(showed, true, 'Management > Integrations reopened after reload');
          await expandEpicSections(page);
          assert.equal(
            Math.round((await readColumnHandle(page, 2))?.drawnWidth ?? null),
            expectedWidth,
            'saved column width survives reload'
          );
        } finally {
          await context.close();
        }
      }

      // Case 12 (light-default) at 1440 px
      {
        const { context, page } = await openEpicLibrary(browser, 1440, 'light-default');
        try {
          await tabTo(page, page.locator('.data-table-resize-handle').nth(0));
          await page.evaluate(settle);
          await page.waitForFunction(() => {
            const hoverLine = globalThis.document.activeElement?.querySelector(
              '.data-table-resize-line-hover'
            );
            return hoverLine ? globalThis.getComputedStyle(hoverLine).opacity === '1' : false;
          });
          const lightStyle = await page.evaluate(() => {
            const handle = globalThis.document.activeElement;
            const hoverLine = handle?.querySelector('.data-table-resize-line-hover');
            const probe = globalThis.document.createElement('div');
            probe.style.backgroundColor = 'var(--theme-primary)';
            globalThis.document.body.appendChild(probe);
            const primary = globalThis.getComputedStyle(probe).backgroundColor;
            probe.remove();
            const lineStyle = hoverLine ? globalThis.getComputedStyle(hoverLine) : null;
            return {
              opacity: lineStyle?.opacity ?? '',
              backgroundColor: lineStyle?.backgroundColor ?? '',
              primary
            };
          });
          assert.equal(lightStyle.opacity, '1', 'focused edge visible in light theme');
          assert.equal(
            lightStyle.backgroundColor,
            lightStyle.primary,
            'focused edge uses --theme-primary in light theme'
          );
        } finally {
          await context.close();
        }
      }

      // Case 13: 390 px Tab forward to last edge and Shift+Tab back to first
      {
        const { context, page } = await openEpicLibrary(browser, 390);
        try {
          await tabTo(page, page.locator('.data-table-resize-handle').nth(0));
          const checkEdgeInView = async (stepLabel) => {
            const metrics = await page.evaluate(() => {
              const table = globalThis.document.querySelector('.data-table');
              const active = globalThis.document.activeElement;
              const tRect = table.getBoundingClientRect();
              const eRect = active.getBoundingClientRect();
              return {
                scrollLeft: table.scrollLeft,
                tableLeft: tRect.left,
                tableRight: tRect.right,
                edgeLeft: eRect.left,
                edgeRight: eRect.right
              };
            });
            assert.equal(metrics.scrollLeft, 0, `${stepLabel}: .data-table scrollLeft stays 0`);
            assert.ok(
              metrics.edgeLeft >= metrics.tableLeft - 0.5 &&
                metrics.edgeRight <= metrics.tableRight + 0.5,
              `${stepLabel}: edge [${metrics.edgeLeft}, ${metrics.edgeRight}] inside [${metrics.tableLeft}, ${metrics.tableRight}]`
            );
          };

          await checkEdgeInView('forward edge 0');
          for (let index = 1; index < 5; index += 1) {
            await page.keyboard.press('Tab');
            await checkEdgeInView(`forward edge ${index}`);
          }
          for (let index = 3; index >= 0; index -= 1) {
            await page.keyboard.press('Shift+Tab');
            await checkEdgeInView(`back edge ${index}`);
          }

          // Enter narrows a widened column by more than the table's width; its edge stays in view
          await tabTo(page, page.locator('.data-table-resize-handle').nth(2));
          const standardWidth = (await readColumnHandle(page, 2))?.drawnWidth ?? null;
          for (let press = 0; press < 60; press += 1) {
            await page.keyboard.press('ArrowRight');
          }
          await checkEdgeInView('widened edge 2');
          assert.equal(
            Math.round(((await readColumnHandle(page, 2))?.drawnWidth ?? null) - standardWidth),
            480
          );
          await page.keyboard.press('Enter');
          await checkEdgeInView('edge 2 after Enter');
          assert.equal(
            Math.round((await readColumnHandle(page, 2))?.drawnWidth ?? null),
            Math.round(standardWidth)
          );
        } finally {
          await context.close();
        }
      }
    })
);
