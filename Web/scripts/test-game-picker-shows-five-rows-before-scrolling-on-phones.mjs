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
  'the game picker shows at least five full not-cached rows on phones without scrolling',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const games = Array.from({ length: 12 }, (_, index) => ({
      appId: String(1000 + index),
      name: `Game ${String(index + 1).padStart(2, '0')}`
    }));

    const html = gameSelectionModalHtml({ games, isLoading: false });

    await withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.route('**/*', (route) => route.abort());

      const failures = [];
      for (const viewport of PHONE_VIEWPORTS) {
        const label = `${viewport.width}x${viewport.height}`;
        await page.setViewportSize(viewport);
        await page.setContent(html);

        const metrics = await page.evaluate(() => {
          const document = globalThis.document;
          const gamesPane = document.querySelector('.game-selection-modal__pane--games');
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

          const clips = [
            paneViewport.getBoundingClientRect(),
            panesViewport.getBoundingClientRect(),
            contentViewport.getBoundingClientRect(),
            modalBody.getBoundingClientRect(),
            { top: 0, bottom: globalThis.innerHeight, left: 0, right: globalThis.innerWidth }
          ];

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

          return {
            visibleRows,
            gamesPaneTop: gamesPane.getBoundingClientRect().top,
            contentBottom: contentViewport.getBoundingClientRect().bottom,
            innerHeight: globalThis.innerHeight,
            scrollTops: [
              paneViewport.scrollTop,
              panesViewport.scrollTop,
              contentViewport.scrollTop,
              globalThis.scrollY
            ]
          };
        });

        assert.deepEqual(
          metrics.scrollTops,
          [0, 0, 0, 0],
          `${label}: expected zero scroll offsets on initial open`
        );

        if (metrics.visibleRows < 5) {
          failures.push(
            `${label}: expected at least 5 visible not-cached rows without scrolling, got ${metrics.visibleRows} ` +
              `(gamesPaneTop=${metrics.gamesPaneTop.toFixed(1)}px, contentBottom=${metrics.contentBottom.toFixed(1)}px, ` +
              `innerHeight=${metrics.innerHeight}px)`
          );
        }
      }

      await page.close();
      assert.equal(failures.length, 0, failures.join('\n'));
    });
  }
);
