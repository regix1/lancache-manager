import assert from 'node:assert/strict';
import test from 'node:test';
import { downloadsRoute, iso } from './live-refetch-harness.mjs';
import { openTab, readCutText, resize } from './tab-page.mjs';
import { withBrowser } from './transpile-module.mjs';

// On the Downloads page in Cards view with "Banner only" on, a card without artwork shows its
// service logo and under it the game's name (at most two lines, one line on narrow cards) while
// keeping 12 px (11.5 px after rounding) from the card's edge, whole visible lines, an unclipped
// logo, and a single accessible name. Runs only with PLAYWRIGHT_PATH set to a playwright-core
// install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const GB = 1024 ** 3;
const LONG_NAME =
  'The Exceptionally Long Adventures of the Forgotten Harbor: Definitive Anniversary Edition';
const WIDTHS = [1440, 390, 375, 360, 348, 320];
const SIZES = ['small', 'medium'];
const MIN_EDGE_PX = 11.5;
const LOGO_PX = { small: 20, medium: 32 };
const SIZE_SLACK_PX = 0.5;
const LINE_SLACK_PX = 0.1;

const cardRow = (index, appName, overrides = {}) => {
  const end = iso(-3600 * index);
  return {
    id: `card-${index}`,
    startTimeUtc: end,
    endTimeUtc: end,
    lastStartTimeUtc: end,
    depotId: 1000 + index,
    depotIds: [1000 + index],
    appName,
    hasRealGameName: true,
    steamAppId: 100000 + index,
    service: 'steam',
    datasource: 'default',
    clientIp: '10.0.0.5',
    clientIps: ['10.0.0.5'],
    averageBytesPerSecond: 20_000_000,
    cacheHitBytes: 7 * GB,
    cacheMissBytes: 3 * GB,
    cacheHitPercent: 70,
    totalBytes: 10 * GB,
    requestCount: 100,
    downloadIds: [index],
    isEvicted: false,
    isPartiallyEvicted: false,
    ...overrides
  };
};

const CARDS = [
  { label: 'Portal', row: cardRow(1, 'Portal') },
  { label: LONG_NAME, row: cardRow(2, LONG_NAME) },
  { label: '黑神话:悟空', row: cardRow(3, '黑神话:悟空') },
  { label: 'Removed Harbor', row: cardRow(4, 'Removed Harbor', { isEvicted: true }) },
  {
    label: 'Fortnite',
    row: cardRow(5, 'Fortnite', { service: 'epicgames', steamAppId: null, epicAppId: 'fn' })
  },
  {
    label: 'Wsus',
    row: cardRow(6, 'Windows Update', { service: 'wsus', steamAppId: null, hasRealGameName: false })
  }
];

const cardsRoute = () => {
  const list = {
    json: {
      items: CARDS.map((entry) => entry.row),
      totalItems: CARDS.length,
      totalDownloads: CARDS.length,
      totalPages: 1,
      currentPage: 1,
      pageSize: 100
    }
  };
  const fallback = downloadsRoute({ '/api/state/get-evicted-data-mode': { mode: 'show' } });
  return async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    if (request.method() === 'GET' && url.pathname === '/api/downloads/retro') {
      return route.fulfill(list);
    }
    return fallback(route);
  };
};

const readCards = () =>
  [...globalThis.document.querySelectorAll('.card-grid-item')].map((card) => {
    const box = (node) => {
      if (!node) return null;
      const rect = node.getBoundingClientRect();
      return {
        left: rect.left,
        top: rect.top,
        right: rect.right,
        bottom: rect.bottom,
        width: rect.width,
        height: rect.height
      };
    };
    const logoNode = card.querySelector('.download-banner-placeholder svg');
    const nameNodes = card.querySelectorAll('.card-grid-item-name');
    const nameNode = nameNodes[0] ?? null;
    const nameStyle = nameNode ? globalThis.getComputedStyle(nameNode) : null;
    const bannerNode = card.querySelector('.card-grid-item-banner');
    return {
      ariaLabel: card.getAttribute('aria-label'),
      nameCount: nameNodes.length,
      nameText: nameNode?.textContent?.trim() ?? '',
      card: box(card),
      banner: box(bannerNode),
      logo: box(logoNode),
      name: box(nameNode),
      lineHeight: nameStyle ? parseFloat(nameStyle.lineHeight) : 0,
      lineClamp: nameStyle ? nameStyle.webkitLineClamp : '',
      scrollHeight: nameNode ? nameNode.scrollHeight : 0,
      clientHeight: nameNode ? nameNode.clientHeight : 0,
      textOverflow: nameStyle ? nameStyle.textOverflow : '',
      display: nameStyle ? nameStyle.display : '',
      overflow: nameStyle ? nameStyle.overflow : '',
      docScrollWidth: globalThis.document.documentElement.scrollWidth,
      docClientWidth: globalThis.document.documentElement.clientWidth
    };
  });

const tenths = (value) => Math.round(value * 10) / 10;

test(
  'Banner only cards without artwork show their logo and game name cleanly across widths and sizes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const size of SIZES) {
        const expectedLogo = LOGO_PX[size];
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_downloads_view_mode: 'card',
            downloads_banner_only: 'true',
            lancache_downloads_card_size: size
          },
          route: cardsRoute(),
          tab: 'downloads',
          shown: '.card-grid-item'
        });
        try {
          for (const width of WIDTHS) {
            await resize(page, width);
            const shownWidth = await page.evaluate(() => globalThis.innerWidth);
            assert.equal(shownWidth, width, `size ${size}: viewport ${shownWidth} !== ${width}`);
            const drawn = await page.evaluate(readCards);
            assert.equal(
              drawn.length,
              CARDS.length,
              `${size} @ ${width} px: expected ${CARDS.length} cards`
            );

            const cutCheck = await page.evaluate(readCutText, {
              frame: '.card-grid-item-banner',
              within: 'main',
              whole: false
            });
            if (cutCheck.sideways || drawn[0].docScrollWidth > drawn[0].docClientWidth) {
              issues.push(
                `${size} @ ${width} px: page scrolls sideways (${drawn[0].docScrollWidth} > ${drawn[0].docClientWidth})`
              );
            }
            for (const message of cutCheck.cut) {
              issues.push(`${size} @ ${width} px: cut text: ${message}`);
            }

            drawn.forEach((item, index) => {
              const expectedName = CARDS[index].label;
              const where = `${size} @ ${width} px [${expectedName}]`;
              if (item.ariaLabel !== expectedName) {
                issues.push(
                  `${where}: aria-label is "${item.ariaLabel}", expected "${expectedName}"`
                );
              }
              if (item.nameCount !== 1) {
                issues.push(`${where}: expected 1 name element, found ${item.nameCount}`);
                return;
              }
              if (item.nameText !== expectedName) {
                issues.push(
                  `${where}: name text is "${item.nameText}", expected "${expectedName}"`
                );
              }
              if (!item.logo) {
                issues.push(`${where}: missing service logo`);
                return;
              }
              if (
                Math.abs(item.logo.width - expectedLogo) > SIZE_SLACK_PX ||
                Math.abs(item.logo.height - expectedLogo) > SIZE_SLACK_PX
              ) {
                issues.push(
                  `${where}: logo is ${tenths(item.logo.width)}x${tenths(item.logo.height)} px, expected ${expectedLogo} px`
                );
              }

              const logoEdges = [
                ['left', item.logo.left - item.card.left],
                ['right', item.card.right - item.logo.right],
                ['top', item.logo.top - item.card.top],
                ['bottom', item.card.bottom - item.logo.bottom]
              ];
              for (const [edge, gap] of logoEdges) {
                if (gap < MIN_EDGE_PX) {
                  issues.push(
                    `${where}: logo ${edge} edge gap ${tenths(gap)} px < ${MIN_EDGE_PX} px`
                  );
                }
              }

              if (!item.name || item.name.height <= 0 || item.lineHeight <= 0) {
                issues.push(`${where}: name box is not visible`);
                return;
              }
              const nameEdges = [
                ['left', item.name.left - item.card.left],
                ['right', item.card.right - item.name.right],
                ['top', item.name.top - item.card.top],
                ['bottom', item.card.bottom - item.name.bottom]
              ];
              for (const [edge, gap] of nameEdges) {
                if (gap < MIN_EDGE_PX) {
                  issues.push(
                    `${where}: name ${edge} edge gap ${tenths(gap)} px < ${MIN_EDGE_PX} px`
                  );
                }
              }

              const rawLines = item.name.height / item.lineHeight;
              const lines = Math.round(rawLines);
              if (Math.abs(rawLines - lines) > LINE_SLACK_PX || lines < 1 || lines > 2) {
                issues.push(
                  `${where}: name height ${tenths(item.name.height)} px is ${tenths(rawLines)} lines (line-height ${tenths(item.lineHeight)} px), expected 1 or 2 whole lines`
                );
              }
              if (expectedName === LONG_NAME) {
                const expectedClamp = size === 'small' && width >= 348 && width <= 385 ? 1 : 2;
                if (size === 'small' && width === 348 && lines !== 1) {
                  issues.push(`${where}: expected 1 line on tightest card, got ${lines}`);
                } else if (lines !== expectedClamp) {
                  issues.push(
                    `${where}: expected ${expectedClamp} line(s) for long name, got ${lines}`
                  );
                }
                if (item.lineClamp !== String(expectedClamp) || item.overflow !== 'hidden') {
                  issues.push(
                    `${where}: long name clamping styles wrong (lineClamp=${item.lineClamp}, overflow=${item.overflow})`
                  );
                }
                if (item.textOverflow !== 'ellipsis') {
                  issues.push(`${where}: long name textOverflow is ${item.textOverflow}`);
                }
                const expectsEllipsis =
                  (size === 'small' && width >= 320 && width <= 390) ||
                  (size === 'medium' && width === 320);
                if (expectsEllipsis && item.scrollHeight <= item.clientHeight + 1) {
                  issues.push(
                    `${where}: long name expected overflow clamp (scrollHeight=${item.scrollHeight}, clientHeight=${item.clientHeight})`
                  );
                }
              }
              if (item.name.top < item.logo.bottom - 0.5) {
                issues.push(
                  `${where}: name overlaps logo (logo bottom ${tenths(item.logo.bottom)}, name top ${tenths(item.name.top)})`
                );
              }
            });
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, [], `Banner only card failures:\n${issues.join('\n')}`);
    })
);
