import assert from 'node:assert/strict';
import test from 'node:test';
import { downloadsRoute } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

/**
 * Opening a download card in card view moves keyboard focus into the slide-over panel, keeps
 * focus inside during background redraws, returns focus to the card on Escape or Close, and
 * releases the scroll lock and background inert state.
 */

test(
  'download card drawer takes focus, survives redraws, and restores focus and page state',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      for (const width of [1440, 390]) {
        const baseRoute = downloadsRoute({}, 12);
        let retroRequests = 0;
        let waitRetro = null;
        const route = async (request) => {
          const isRetro = new URL(request.request().url()).pathname === '/api/downloads/retro';
          await baseRoute(request);
          if (isRetro) {
            retroRequests += 1;
            if (waitRetro) {
              const done = waitRetro;
              waitRetro = null;
              done();
            }
          }
        };
        const { context, page, hub } = await openTab(browser, {
          width,
          language: 'en',
          tab: 'downloads',
          route,
          shown: '.download-banner-placeholder',
          stored: { lancache_downloads_view_mode: 'card', lancache_downloads_items: '50' },
          fixedClock: true
        });
        try {
          await hub.handshakesReach(1);
          const firstCard = page
            .locator(
              '[role="button"]:has(.download-banner-placeholder), button:has(.download-banner-placeholder)'
            )
            .first();
          await firstCard.focus();
          await page.keyboard.press('Enter');

          const panel = page.locator('.custom-drawer-panel');
          await panel.waitFor({ state: 'visible', timeout: 5000 });
          await page.evaluate(settle);

          const openState = await page.evaluate(() => {
            const el = globalThis.document.querySelector('.custom-drawer-panel');
            const labelledBy = el?.getAttribute('aria-labelledby') ?? '';
            const titleEl = labelledBy ? globalThis.document.getElementById(labelledBy) : null;
            return {
              focusedOnPanel: globalThis.document.activeElement === el,
              labelledBy,
              titleText: titleEl?.textContent?.trim() ?? ''
            };
          });
          assert.equal(openState.focusedOnPanel, true, `width ${width}: panel takes focus on open`);
          assert.ok(openState.labelledBy.length > 0, `width ${width}: panel has aria-labelledby`);
          assert.equal(
            openState.titleText,
            'Game Title 1',
            `width ${width}: drawer title matches the first download group`
          );

          await page.keyboard.press('Tab');
          const focusInside = await page.evaluate(() => {
            const el = globalThis.document.querySelector('.custom-drawer-panel');
            return Boolean(el && el.contains(globalThis.document.activeElement));
          });
          assert.equal(focusInside, true, `width ${width}: first Tab lands inside drawer panel`);

          const closeBtn = page.locator('.custom-drawer-close');
          await closeBtn.focus();
          await page.evaluate(settle);
          const priorRetro = retroRequests;
          const redrawRead = new Promise((resolve) => {
            waitRetro = resolve;
          });
          hub.send('DownloadsRefresh');
          await redrawRead;
          assert.ok(retroRequests > priorRetro, `width ${width}: hub event caused a refetch`);
          await page.evaluate(settle);
          const stillOnClose = await page.evaluate(
            () =>
              globalThis.document.activeElement ===
              globalThis.document.querySelector('.custom-drawer-close')
          );
          assert.equal(stillOnClose, true, `width ${width}: redraw keeps focus on Close button`);

          const assertClosedAndRestored = async (how) => {
            await panel.waitFor({ state: 'hidden', timeout: 5000 });
            await page.evaluate(settle);
            const afterClose = await page.evaluate(() => {
              const card = globalThis.document.querySelector(
                '[role="button"]:has(.download-banner-placeholder), button:has(.download-banner-placeholder)'
              );
              const root = globalThis.document.getElementById('root');
              return {
                focusBackOnCard: globalThis.document.activeElement === card,
                rootInert: Boolean(root?.inert),
                rootAriaHidden: root?.getAttribute('aria-hidden') ?? null,
                htmlModalOpen: globalThis.document.documentElement.classList.contains('modal-open')
              };
            });
            assert.equal(afterClose.focusBackOnCard, true, `width ${width} ${how}: focus on card`);
            assert.equal(afterClose.rootInert, false, `width ${width} ${how}: #root not inert`);
            assert.equal(
              afterClose.rootAriaHidden,
              null,
              `width ${width} ${how}: #root not aria-hidden`
            );
            assert.equal(
              afterClose.htmlModalOpen,
              false,
              `width ${width} ${how}: html has no modal-open class`
            );
          };

          await page.keyboard.press('Escape');
          await assertClosedAndRestored('Escape');

          await firstCard.focus();
          await page.keyboard.press('Enter');
          await panel.waitFor({ state: 'visible', timeout: 5000 });
          await page.evaluate(settle);
          await closeBtn.focus();
          await page.keyboard.press('Enter');
          await assertClosedAndRestored('Close button');
        } finally {
          await context.close();
        }
      }
    })
);
