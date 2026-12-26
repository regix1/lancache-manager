import assert from 'node:assert/strict';
import test from 'node:test';
import { gameSelectionModalHtml } from './prefill-panel.mjs';
import { withBrowser } from './transpile-module.mjs';

const PHONE_VIEWPORTS = [
  { width: 360, height: 640 },
  { width: 375, height: 667 },
  { width: 390, height: 844 }
];

test(
  'the game picker shows at least five full not-cached rows on phones on open without scrolling',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const games = Array.from({ length: 12 }, (_, index) => ({
      appId: String(1000 + index),
      name: `Game ${String(index + 1).padStart(2, '0')}`
    }));

    const cases = [
      {
        name: 'epic',
        html: gameSelectionModalHtml({ serviceId: 'epic', games, isLoading: false })
      },
      {
        name: 'steam-cached',
        html: gameSelectionModalHtml({
          serviceId: 'steam',
          games,
          cachedAppIds: ['1010', '1011'],
          onClearAllCache: async () => undefined,
          isLoading: false
        })
      },
      {
        name: 'scheduled',
        html: gameSelectionModalHtml({
          serviceId: 'epic',
          games,
          onRescan: undefined,
          isLoading: false
        })
      },
      {
        name: 'scheduled, its container running',
        html: gameSelectionModalHtml({
          serviceId: 'epic',
          games,
          cachedAppIds: ['1010', '1011'],
          onRescan: async () => undefined,
          isLoading: false
        })
      }
    ];

    await withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.route('**/*', (route) => route.abort());

      for (const fixture of cases) {
        for (const viewport of PHONE_VIEWPORTS) {
          await page.setViewportSize(viewport);
          await page.setContent(fixture.html);

          const metrics = await page.evaluate(() => {
            const document = globalThis.document;
            const gamesPane = document.querySelector('.game-selection-modal__pane--games');
            const selectedPane = document.querySelector('.game-selection-modal__pane--selected');
            const cachedPane = document.querySelector('.game-selection-modal__pane--cached');
            const paneViewport =
              document.querySelector('.game-selection-modal__pane--games .csb-viewport') ||
              document.querySelector('.game-selection-modal__pane--games .overflow-y-auto');
            const panesViewport =
              document.querySelector('.game-selection-modal__panes-scroll > .csb-viewport') ||
              document.querySelector('.game-selection-modal__panes-scroll > .overflow-y-auto');
            const contentViewport =
              document.querySelector('.game-selection-modal__content > .csb-viewport') ||
              document.querySelector('.game-selection-modal__content > .overflow-y-auto');
            const modalBody = document.querySelector('.modal-body');
            const rows = [
              ...document.querySelectorAll(
                '.game-selection-modal__pane--games .game-selection-modal__row'
              )
            ];
            const footerButtons = [
              ...document.querySelectorAll('.game-selection-modal__actions > button')
            ].map((button) => {
              const rect = button.getBoundingClientRect();
              return { width: rect.width, height: rect.height };
            });

            const clips = [
              paneViewport.getBoundingClientRect(),
              panesViewport.getBoundingClientRect(),
              contentViewport.getBoundingClientRect(),
              modalBody.getBoundingClientRect(),
              { top: 0, bottom: globalThis.innerHeight, left: 0, right: globalThis.innerWidth }
            ];

            const rowHeights = rows.map((row) => row.getBoundingClientRect().height);
            const visibleRows = rows.filter((row) => {
              const rect = row.getBoundingClientRect();
              return clips.every(
                (clip) =>
                  rect.top >= clip.top - 0.5 &&
                  rect.bottom <= clip.bottom + 0.5 &&
                  rect.left >= clip.left - 0.5 &&
                  rect.right <= clip.right + 0.5
              );
            }).length;

            const gamesRect = gamesPane.getBoundingClientRect();
            const selectedRectBefore = selectedPane.getBoundingClientRect();
            const cachedRectBefore = cachedPane.getBoundingClientRect();
            const scrollTops = [
              paneViewport.scrollTop,
              panesViewport.scrollTop,
              contentViewport.scrollTop,
              globalThis.scrollY
            ];

            selectedPane.scrollIntoView({ block: 'nearest' });
            const selectedRectAfter = selectedPane.getBoundingClientRect();
            const contentRect = contentViewport.getBoundingClientRect();
            const selectedReachable =
              selectedRectAfter.top >= contentRect.top - 0.5 &&
              selectedRectAfter.bottom <=
                Math.min(contentRect.bottom, globalThis.innerHeight) + 0.5;

            const selectedStyle = globalThis.getComputedStyle(selectedPane);
            const cachedStyle = globalThis.getComputedStyle(cachedPane);

            return {
              visibleRows,
              scrollTops,
              minRowHeight: Math.min(...rowHeights),
              firstRowHeight: rowHeights[0],
              gamesBottom: gamesRect.bottom,
              selectedTop: selectedRectBefore.top,
              selectedBottom: selectedRectBefore.bottom,
              cachedTop: cachedRectBefore.top,
              selectedReachable,
              footerButtons,
              contentHeight: contentRect.height,
              gamesPaneHeight: gamesRect.height,
              scrollWidth: document.documentElement.scrollWidth,
              innerWidth: globalThis.innerWidth,
              selectedMaxHeight: selectedStyle.maxHeight,
              selectedMinHeight: selectedStyle.minHeight,
              cachedMaxHeight: cachedStyle.maxHeight,
              cachedMinHeight: cachedStyle.minHeight
            };
          });

          const label = `${fixture.name} ${viewport.width}x${viewport.height}`;
          assert.deepEqual(
            metrics.scrollTops,
            [0, 0, 0, 0],
            `${label}: expected zero scroll offsets on open`
          );
          assert.ok(
            metrics.visibleRows >= 5,
            `${label}: expected at least 5 visible rows without scrolling, got ${metrics.visibleRows} ` +
              `(rowHeight=${metrics.firstRowHeight.toFixed(1)}, gamesPaneHeight=${metrics.gamesPaneHeight.toFixed(1)}, ` +
              `contentHeight=${metrics.contentHeight.toFixed(1)})`
          );
          assert.ok(
            metrics.selectedTop >= metrics.gamesBottom - 0.5,
            `${label}: expected Selected pane below Games pane`
          );
          assert.ok(
            metrics.cachedTop >= metrics.selectedBottom - 0.5,
            `${label}: expected Cached pane below Selected pane`
          );
          assert.ok(
            metrics.selectedReachable,
            `${label}: Selected pane could not be scrolled into view`
          );
          assert.ok(
            metrics.minRowHeight >= 44,
            `${label}: smallest row height ${metrics.minRowHeight.toFixed(1)} is below 44px`
          );
          assert.equal(metrics.footerButtons.length, 2, `${label}: expected 2 footer buttons`);
          assert.ok(
            Math.abs(metrics.footerButtons[0].width - metrics.footerButtons[1].width) <= 1,
            `${label}: footer buttons must share one width (${metrics.footerButtons.map((b) => b.width.toFixed(1)).join(', ')})`
          );
          assert.ok(
            metrics.footerButtons.every((button) => button.height >= 44),
            `${label}: footer buttons must stay at least 44px tall`
          );
          assert.ok(
            metrics.scrollWidth <= metrics.innerWidth,
            `${label}: scrollWidth ${metrics.scrollWidth} exceeds innerWidth ${metrics.innerWidth}`
          );
          assert.equal(metrics.selectedMaxHeight, '224px', `${label}: Selected pane max-height`);
          assert.equal(metrics.selectedMinHeight, '128px', `${label}: Selected pane min-height`);
          assert.equal(metrics.cachedMaxHeight, '224px', `${label}: Cached pane max-height`);
          assert.equal(metrics.cachedMinHeight, '128px', `${label}: Cached pane min-height`);
        }
      }

      // Check keyboard Tab order from the search box at 375x667: CSS order moves the toolbar below
      // the panes visually while keeping DOM order search -> toolbar -> panes.
      await page.setViewportSize({ width: 375, height: 667 });
      await page.setContent(cases[0].html);
      await page.locator('.game-selection-modal__search input').focus();
      await page.keyboard.press('Tab');
      const tabTarget = await page.evaluate(() => {
        const active = globalThis.document.activeElement;
        return {
          tagName: active?.tagName ?? null,
          text: active?.textContent?.trim() ?? null,
          inToolbar: Boolean(active?.closest('.game-selection-modal__toolbar'))
        };
      });
      assert.equal(tabTarget.tagName, 'BUTTON', '375x667 Tab from search lands on a button');
      assert.equal(
        tabTarget.inToolbar,
        true,
        `375x667 Tab from search expected first toolbar button, got ${tabTarget.text}`
      );

      await page.setViewportSize({ width: 1280, height: 800 });
      await page.setContent(cases[0].html);

      const desktop = await page.evaluate(() => {
        const document = globalThis.document;
        const panes = [...document.querySelectorAll('.game-selection-modal__pane')];
        const gamesPane = document.querySelector('.game-selection-modal__pane--games');
        return {
          tops: panes.map((pane) => pane.getBoundingClientRect().top),
          gamesMaxHeight: globalThis.getComputedStyle(gamesPane).maxHeight
        };
      });

      assert.equal(desktop.tops.length, 3, 'desktop: expected 3 panes');
      for (const top of desktop.tops) {
        assert.ok(
          Math.abs(top - desktop.tops[0]) <= 0.5,
          `desktop: panes do not share one top (${desktop.tops.join(', ')})`
        );
      }
      assert.equal(desktop.gamesMaxHeight, 'none', 'desktop: Games pane max-height');

      await page.close();
    });
  }
);
