import assert from 'node:assert/strict';
import test from 'node:test';
import { NORMAL_ROWS, openDemo } from './downloads-demo.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, withBrowser } from './transpile-module.mjs';

// The Downloads page keeps the look it had before the Dashboard's Downloads card was restyled, in
// the built app (run `npm run build` first) filled by the app's own Demo Mode: on the Normal view
// each card's banner fills its whole column, as wide as that column and as tall as the Steam header
// ratio makes it, with its artwork or placeholder filling the banner; on the Cards view a tile with
// no artwork draws its service icon at the big placeholder size. Runs only with PLAYWRIGHT_PATH
// set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const WIDTHS = [1440, 390];
// The banner column of a Normal card from 640 px up (`downloads.css` `.dl-card-banner`), and the
// Steam header ratio (460 x 215) every banner keeps.
const BANNER_COLUMN_PX = 280;
const BANNER_RATIO = 460 / 215;
// The service icon a Cards view tile without artwork draws (`NormalView.tsx`, the card grid's
// placeholder size).
const CARD_ICON_PX = 48;
// How far two measures may stray and still count as the same, in px.
const SAME_PX = 1;
// The cards measured on each view.
const MEASURED = 6;

/**
 * Runs in the page: for the first `count` Normal view cards, the card header's inner width and,
 * when drawn, the banner's outer and inner (inside its border) size and the size of what it holds.
 */
const normalBanners = ({ rows, count }) =>
  [...globalThis.document.querySelectorAll(rows)].slice(0, count).map((row) => {
    const header = row.querySelector('button[aria-expanded]') ?? row;
    const banner = row.querySelector('.dl-card-banner');
    const box = banner?.getBoundingClientRect();
    const held = banner?.firstElementChild?.getBoundingClientRect();
    return {
      key: row.getAttribute('data-download-group-id'),
      headerWidth: header.getBoundingClientRect().width,
      banner:
        box && box.width > 0 && box.height > 0
          ? {
              width: box.width,
              height: box.height,
              innerWidth: banner.clientWidth,
              innerHeight: banner.clientHeight,
              heldWidth: held?.width ?? 0,
              heldHeight: held?.height ?? 0
            }
          : null
    };
  });

/**
 * Runs in the page: for the first `count` Cards view tiles that show no artwork, the larger side of
 * the largest icon the tile draws.
 */
const cardIcons = ({ count }) =>
  [...globalThis.document.querySelectorAll('main .card-grid-item')]
    .filter(
      (tile) =>
        ![...tile.querySelectorAll('img')].some((image) => image.getBoundingClientRect().width > 0)
    )
    .slice(0, count)
    .map((tile, index) => ({
      index,
      icon: Math.max(
        0,
        ...[...tile.querySelectorAll('svg')]
          .filter((svg) => !svg.parentElement.closest('svg'))
          .map((svg) => {
            const box = svg.getBoundingClientRect();
            return Math.max(box.width, box.height);
          })
      )
    }));

const tenths = (value) => Math.round(value * 10) / 10;

/** Shows the Downloads page and waits for its first `rows`. */
const showRows = async (page, rows) => {
  assert.ok(
    await showTab(page, 'downloads', showing(page, rows)),
    `the Downloads page never drew ${rows}`
  );
  await page.evaluate(settle);
};

test(
  'Normal view banners fill their column and Cards view tiles without artwork draw the big icon',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const normal = await openDemo(browser, { width: 1440, view: 'normal' });
      try {
        await showRows(normal.page, NORMAL_ROWS);
        for (const width of WIDTHS) {
          await normal.page.setViewportSize({ width, height: width < 640 ? 844 : 900 });
          await normal.page.evaluate(settle);
          const cards = await normal.page.evaluate(normalBanners, {
            rows: NORMAL_ROWS,
            count: MEASURED
          });
          assert.ok(cards.length > 0, `${width} px: the Normal view drew no card`);
          for (const { key, headerWidth, banner } of cards) {
            const where = `${width} px, Normal card ${key}`;
            if (!banner) {
              wrong.push(`${where}: no banner`);
              continue;
            }
            const column = width < 640 ? headerWidth : BANNER_COLUMN_PX;
            if (banner.width < column - SAME_PX) {
              wrong.push(
                `${where}: banner ${tenths(banner.width)} px wide, its column is ${tenths(column)} px`
              );
            }
            if (Math.abs(banner.height - banner.width / BANNER_RATIO) > SAME_PX) {
              wrong.push(
                `${where}: banner ${tenths(banner.width)} x ${tenths(banner.height)} px, not the 460:215 header shape`
              );
            }
            if (
              Math.abs(banner.heldWidth - banner.innerWidth) > SAME_PX ||
              Math.abs(banner.heldHeight - banner.innerHeight) > SAME_PX
            ) {
              wrong.push(
                `${where}: the banner's art fills ${tenths(banner.heldWidth)} x ${tenths(banner.heldHeight)} px of ${banner.innerWidth} x ${banner.innerHeight} px`
              );
            }
          }
        }
      } finally {
        await normal.context.close();
      }
      const cardsView = await openDemo(browser, {
        width: 1440,
        view: 'card',
        stored: { downloads_banner_only: 'false' }
      });
      try {
        await showRows(cardsView.page, 'main .card-grid-item');
        for (const width of WIDTHS) {
          await cardsView.page.setViewportSize({ width, height: width < 640 ? 844 : 900 });
          await cardsView.page.evaluate(settle);
          const tiles = await cardsView.page.evaluate(cardIcons, { count: MEASURED });
          assert.ok(tiles.length > 0, `${width} px: the Cards view drew no tile without artwork`);
          for (const { index, icon } of tiles) {
            if (icon < CARD_ICON_PX - SAME_PX) {
              wrong.push(
                `${width} px, Cards view tile ${index + 1}: service icon ${tenths(icon)} px, not the ${CARD_ICON_PX} px placeholder icon`
              );
            }
          }
        }
      } finally {
        await cardsView.context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads page lost its banner and icon sizes:\n${wrong.join('\n')}`
      );
    })
);
