import assert from 'node:assert/strict';
import test from 'node:test';
import { operationRunRow, server, settle, withBrowser } from './transpile-module.mjs';
import { cachedDetection, makeFinishedCountRow, makeStub } from './count-dialog-harness.mjs';
import { openTab, tapHeight } from './tab-page.mjs';
import { makeBaseStub } from './live-refetch-harness.mjs';

test(
  'finished count card button opens Management > Storage with typed target from Clients, Logs & Cache, and Dashboard',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const cases = [
        {
          label: 'Dashboard -> Storage (steam, display name differs from key)',
          tab: 'dashboard',
          shown: '.notification-card',
          stored: { 'management-active-section': 'clients' },
          target: 'Counter-Strike 2',
          targetKind: 'steam',
          targetKey: '730',
          delayGames: true
        },
        {
          label: 'Management > Clients -> Storage (epic)',
          tab: 'management',
          shown: '.clients-split',
          stored: { 'management-active-section': 'clients' },
          target: 'Fortnite Display Name',
          targetKind: 'epic',
          targetKey: 'fn-epic-id'
        },
        {
          label: 'Management > Logs & Cache -> Storage (service)',
          tab: 'management',
          shown: '.notification-card',
          stored: { 'management-active-section': 'storage' },
          target: 'Windows Update Display',
          targetKind: 'service',
          targetKey: 'wsus'
        },
        {
          label: 'Dashboard -> Storage (named)',
          tab: 'dashboard',
          shown: '.notification-card',
          stored: { 'management-active-section': 'settings' },
          target: 'World of Warcraft Display',
          targetKind: 'named',
          targetKey: 'blizzard:wow'
        }
      ];

      for (const entry of cases) {
        const row = makeFinishedCountRow(`count-${entry.targetKind}`, entry);
        const baseRoute = server(
          entry.delayGames ? makeStub({ runs: [row] }) : makeBaseStub([row])
        );
        const route = async (reqRoute) => {
          const url = new URL(reqRoute.request().url());
          if (entry.delayGames && url.pathname === '/api/games/detect/cached') {
            await new Promise((r) => setTimeout(r, 150));
            return reqRoute.fulfill({ json: cachedDetection });
          }
          return baseRoute(reqRoute);
        };

        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: entry.stored,
          route,
          tab: entry.tab,
          shown: entry.shown,
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          // Capture the dispatched OPEN_REMOVE_FOR_TARGET event detail.
          await page.evaluate(() => {
            globalThis.__removeJumpEvents = [];
            globalThis.addEventListener('open-remove-for-target', (event) => {
              globalThis.__removeJumpEvents.push(event.detail);
            });
          });

          const removeBtn = page
            .locator('.notification-card')
            .first()
            .getByRole('button', { name: 'Remove from Cache', exact: true });
          const dismissBtn = page
            .locator('.notification-card')
            .first()
            .getByRole('button', { name: 'Dismiss', exact: true });

          // Button has no icon, draws 32 px tall with a 44 px tap target, and has a visible focus ring.
          const geometry = await page.evaluate(() => {
            const card = globalThis.document.querySelector('.notification-card');
            const buttons = [...card.querySelectorAll('button')];
            const remove = buttons.find((b) => b.textContent?.trim() === 'Remove from Cache');
            const dismiss = buttons.find((b) => b.getAttribute('aria-label') === 'Dismiss');
            return {
              hasIcon: remove.querySelector('svg') !== null,
              removeHeight: remove.getBoundingClientRect().height,
              dismissHeight: dismiss.getBoundingClientRect().height
            };
          });
          const { taps: removeTapHeight } = await removeBtn.evaluate(tapHeight);
          assert.equal(geometry.hasIcon, false, `${entry.label}: button has no icon`);
          assert.equal(
            Math.round(geometry.removeHeight),
            32,
            `${entry.label}: Remove button draws 32 px tall`
          );
          assert.ok(
            removeTapHeight >= 44,
            `${entry.label}: Remove button tap target is at least 44 px (got ${removeTapHeight})`
          );
          assert.equal(
            Math.round(geometry.dismissHeight),
            44,
            `${entry.label}: Dismiss button stays 44 px tall`
          );
          assert.ok(await dismissBtn.isVisible());

          // Keyboard focus ring check.
          await removeBtn.focus();
          await page.keyboard.press('Tab');
          await page.keyboard.press('Shift+Tab');
          const focusRing = await removeBtn.evaluate((el) => {
            const s = globalThis.getComputedStyle(el);
            return {
              outlineStyle: s.outlineStyle,
              outlineWidth: s.outlineWidth,
              boxShadow: s.boxShadow
            };
          });
          assert.ok(
            (focusRing.outlineStyle !== 'none' && focusRing.outlineWidth !== '0px') ||
              focusRing.boxShadow !== 'none',
            `${entry.label}: focus-visible ring present`
          );

          await removeBtn.click();
          await page.evaluate(settle);

          // Assert typed { kind, key } was dispatched (never display name), stored section is 'storage',
          // and Management > Logs & Cache is open.
          const state = await page.evaluate(() => ({
            events: globalThis.__removeJumpEvents,
            storedSection: globalThis.localStorage.getItem('management-active-section'),
            hasStorageNavActive:
              globalThis.document.querySelector('.management-tab-container') !== null
          }));
          assert.equal(state.events.length, 1, `${entry.label}: dispatched OPEN_REMOVE_FOR_TARGET`);
          assert.deepEqual(
            state.events[0],
            { kind: entry.targetKind, key: entry.targetKey },
            `${entry.label}: typed target stored, never display name`
          );
          assert.equal(
            state.storedSection,
            'storage',
            `${entry.label}: management section set to storage`
          );
          assert.equal(state.hasStorageNavActive, true, `${entry.label}: Management tab open`);

          if (entry.delayGames) {
            // The games list answers after Storage opens; the jump still opens that game's dialog.
            const dialog = page.locator('[role="dialog"]');
            await dialog.waitFor({ state: 'visible', timeout: 5000 });
            assert.match(
              await dialog.innerText(),
              /Counter-Strike 2/,
              `${entry.label}: Remove dialog opens once the late games list arrives`
            );
          }
        } finally {
          await context.close();
        }
      }

      // 320 px overflow check on finished count card + waiting card.
      const narrowCtx = await openTab(browser, {
        width: 320,
        language: 'en',
        route: server(
          makeBaseStub([
            makeFinishedCountRow('narrow-done', {
              target: 'Counter-Strike 2',
              targetKind: 'steam',
              targetKey: '730'
            }),
            operationRunRow('narrow-wait', {
              operationType: 'gameRemoval',
              name: 'Game Cache Removal (Fortnite)',
              target: 'Fortnite',
              status: 'queued',
              percentComplete: 0,
              message: 'signalr.gameRemove.starting',
              blockedByOperationType: 'cacheFileCount',
              blockedByTarget: 'Counter-Strike 2'
            })
          ])
        ),
        tab: 'dashboard',
        shown: '.notification-card',
        fixedClock: true
      });
      try {
        const vw = await narrowCtx.page.evaluate(() => globalThis.innerWidth);
        assert.equal(vw, 320);
        await narrowCtx.page.evaluate(settle);
        const overflow = await narrowCtx.page.evaluate(() => {
          const docOverflow =
            globalThis.document.documentElement.scrollWidth >
            globalThis.document.documentElement.clientWidth;
          const cards = [...globalThis.document.querySelectorAll('.notification-card')].map(
            (el) => ({
              scrollWidth: el.scrollWidth,
              clientWidth: el.clientWidth,
              overflow: el.scrollWidth > el.clientWidth + 1
            })
          );
          return { docOverflow, cards };
        });
        assert.equal(overflow.docOverflow, false, '320 px page has no horizontal overflow');
        for (const card of overflow.cards) {
          assert.equal(
            card.overflow,
            false,
            `320 px card overflow: scrollWidth=${card.scrollWidth}, clientWidth=${card.clientWidth}`
          );
        }
      } finally {
        await narrowCtx.context.close();
      }
    });
  }
);
