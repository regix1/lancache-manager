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
  'the game picker empty and loading states stay visible without scrolling on phones',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const emptyHtml = gameSelectionModalHtml({ games: [], isLoading: false });
    const loadingHtml = gameSelectionModalHtml({ games: [], isLoading: true });
    const allCachedGames = [
      { appId: '1000', name: 'Game 01' },
      { appId: '1001', name: 'Game 02' },
      { appId: '1002', name: 'Game 03' }
    ];
    const noGamesAvailableHtml = gameSelectionModalHtml({
      games: allCachedGames,
      cachedAppIds: allCachedGames.map((game) => game.appId),
      isLoading: false
    });

    await withBrowser(async (browser) => {
      const page = await browser.newPage();
      await page.route('**/*', (route) => route.abort());

      for (const viewport of PHONE_VIEWPORTS) {
        const label = `${viewport.width}x${viewport.height}`;
        await page.setViewportSize(viewport);

        await page.setContent(emptyHtml);
        const emptyMetrics = await page.evaluate(() => {
          const document = globalThis.document;
          const contentViewport =
            document.querySelector('.game-selection-modal__content > .csb-viewport') ||
            document.querySelector('.game-selection-modal__content > .overflow-y-auto');
          const emptyBox = document.querySelector(
            '.game-selection-modal__whole-empty .empty-state'
          );
          const title = document.querySelector('.game-selection-modal__whole-empty .empty-title');
          const description = document.querySelector(
            '.game-selection-modal__whole-empty .empty-desc'
          );
          const rectOf = (element) => {
            const rect = element.getBoundingClientRect();
            return { top: rect.top, bottom: rect.bottom, height: rect.height };
          };
          return {
            content: rectOf(contentViewport),
            emptyBox: rectOf(emptyBox),
            title: rectOf(title),
            description: rectOf(description),
            innerHeight: globalThis.innerHeight
          };
        });

        const visibleBottom = Math.min(emptyMetrics.content.bottom, emptyMetrics.innerHeight);
        assert.ok(
          emptyMetrics.title.top >= emptyMetrics.content.top - 0.5 &&
            emptyMetrics.description.bottom <= visibleBottom + 0.5,
          `${label} empty state: message (${emptyMetrics.title.top.toFixed(1)}-${emptyMetrics.description.bottom.toFixed(1)}px) falls outside visible content area (${emptyMetrics.content.top.toFixed(1)}-${visibleBottom.toFixed(1)}px)`
        );
        assert.ok(
          emptyMetrics.emptyBox.top >= emptyMetrics.content.top - 0.5 &&
            emptyMetrics.emptyBox.bottom <= visibleBottom + 0.5,
          `${label} empty state: EmptyState box (${emptyMetrics.emptyBox.top.toFixed(1)}-${emptyMetrics.emptyBox.bottom.toFixed(1)}px) falls outside visible content area (${emptyMetrics.content.top.toFixed(1)}-${visibleBottom.toFixed(1)}px)`
        );

        await page.setContent(loadingHtml);
        const loadingMetrics = await page.evaluate(() => {
          const document = globalThis.document;
          const contentViewport =
            document.querySelector('.game-selection-modal__content > .csb-viewport') ||
            document.querySelector('.game-selection-modal__content > .overflow-y-auto');
          const status = document.querySelector('[role="status"]');
          const loadingBox = document.querySelector('.game-selection-modal__loading');
          const firstSkeleton = loadingBox.firstElementChild;
          const rectOf = (element) => {
            const rect = element.getBoundingClientRect();
            return { top: rect.top, bottom: rect.bottom, height: rect.height };
          };
          return {
            content: rectOf(contentViewport),
            status: rectOf(status),
            firstSkeleton: rectOf(firstSkeleton),
            innerHeight: globalThis.innerHeight
          };
        });

        const loadingVisibleBottom = Math.min(
          loadingMetrics.content.bottom,
          loadingMetrics.innerHeight
        );
        assert.ok(
          loadingMetrics.status.top >= loadingMetrics.content.top - 0.5 &&
            loadingMetrics.status.bottom <= loadingVisibleBottom + 0.5,
          `${label} loading state: status (${loadingMetrics.status.top.toFixed(1)}-${loadingMetrics.status.bottom.toFixed(1)}px) falls outside visible content area (${loadingMetrics.content.top.toFixed(1)}-${loadingVisibleBottom.toFixed(1)}px)`
        );
        assert.ok(
          loadingMetrics.firstSkeleton.top >= loadingMetrics.content.top - 0.5 &&
            loadingMetrics.firstSkeleton.bottom <= loadingVisibleBottom + 0.5,
          `${label} loading state: first skeleton row (${loadingMetrics.firstSkeleton.top.toFixed(1)}-${loadingMetrics.firstSkeleton.bottom.toFixed(1)}px) falls outside visible content area (${loadingMetrics.content.top.toFixed(1)}-${loadingVisibleBottom.toFixed(1)}px)`
        );

        await page.setContent(noGamesAvailableHtml);
        const gamesEmptyMetrics = await page.evaluate(() => {
          const document = globalThis.document;
          const contentViewport =
            document.querySelector('.game-selection-modal__content > .csb-viewport') ||
            document.querySelector('.game-selection-modal__content > .overflow-y-auto');
          const gamesViewport =
            document.querySelector('.game-selection-modal__pane--games .csb-viewport') ||
            document.querySelector('.game-selection-modal__pane--games .overflow-y-auto');
          const emptyMessage = document.querySelector(
            '.game-selection-modal__pane--games .game-selection-modal__pane-empty'
          );
          const rectOf = (element) => {
            const rect = element.getBoundingClientRect();
            return { top: rect.top, bottom: rect.bottom, height: rect.height };
          };
          return {
            content: rectOf(contentViewport),
            gamesViewport: rectOf(gamesViewport),
            emptyMessage: rectOf(emptyMessage),
            text: emptyMessage.textContent.trim(),
            innerHeight: globalThis.innerHeight,
            scrollTops: [contentViewport.scrollTop, gamesViewport.scrollTop, globalThis.scrollY]
          };
        });

        assert.deepEqual(
          gamesEmptyMetrics.scrollTops,
          [0, 0, 0],
          `${label} games-pane empty state: expected zero scroll offsets on open`
        );
        const gamesVisibleTop = Math.max(
          gamesEmptyMetrics.content.top,
          gamesEmptyMetrics.gamesViewport.top,
          0
        );
        const gamesVisibleBottom = Math.min(
          gamesEmptyMetrics.content.bottom,
          gamesEmptyMetrics.gamesViewport.bottom,
          gamesEmptyMetrics.innerHeight
        );
        assert.ok(
          gamesEmptyMetrics.text.length > 0 &&
            gamesEmptyMetrics.emptyMessage.top >= gamesVisibleTop - 0.5 &&
            gamesEmptyMetrics.emptyMessage.bottom <= gamesVisibleBottom + 0.5,
          `${label} games-pane empty state: message (${gamesEmptyMetrics.emptyMessage.top.toFixed(1)}-${gamesEmptyMetrics.emptyMessage.bottom.toFixed(1)}px) falls outside visible area (${gamesVisibleTop.toFixed(1)}-${gamesVisibleBottom.toFixed(1)}px)`
        );
      }

      await page.close();
    });
  }
);
