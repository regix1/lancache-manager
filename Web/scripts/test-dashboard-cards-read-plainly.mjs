import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { brightnessAt } from './hover-look.mjs';
import { POPUP, showTab, waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard's Service Analytics and Downloads cards in the built app (run `npm run build`
// first), filled by the app's own Demo Mode in the Live range, read the way a person reads them:
// no pulsing status mark repeats what the range picker or a row already says; the Compare view's
// key marks stand out from the card and its chart fills the card; each Downloads row keeps the
// figure on its name's line in a right-aligned tabular column and a quiet hover; no list row or text runs
// under or beside its scrollbar, and the two cards share one padding on a phone; the Downloads
// card's filters never put a field button inside a menu. Runs only with PLAYWRIGHT_PATH set.

const translate = translator('en');
const WIDTHS = [1440, 390];
const SERVICE_CARD = '.service-chart-panel';
const DOWNLOADS_CARD = '.recent-downloads-panel';
// The rows of the cards' scrolling lists: Downloads, the Service legend and the Compare view.
const LIST_ROWS = '.rdl-row, .legend-item, .analytics-compare-row';

// Rule 18 of the design rules: a fill within 12 points of HSB brightness of its ground reads as the
// same layer. A hover step stays inside it; a key mark has to leave it to be seen at all.
const SAME_LAYER_POINTS = 12;
// Method file section 7: text keeps at least 8 px from a scrollbar's left edge.
const RAIL_ROOM_PX = 8;

/**
 * Opens the built app at `width` with Demo Mode on (`openDemo`) and shows the Dashboard in its
 * default Live range with both cards filled. The caller closes the returned context.
 */
const openDemoDashboard = async (browser, width) => {
  const { context, page } = await openDemo(browser, { width });
  const filled = async () =>
    (await page.locator(`${DOWNLOADS_CARD} .csb-viewport [role="button"]`).count()) > 0 &&
    (await page.locator(`${SERVICE_CARD} .service-analytics-body`).count()) > 0;
  assert.ok(await showTab(page, 'dashboard', filled), 'the Dashboard shows both cards filled');
  await page.waitForTimeout(600);
  await page.evaluate(settle);
  return { context, page };
};

/**
 * Runs in the page: a point on `card`'s own fill, the first of the middles of its left, top and
 * bottom padding where the card itself is what draws, and whether one was found.
 */
const cardGroundSource = `(card) => {
  const box = card.getBoundingClientRect();
  const style = globalThis.getComputedStyle(card);
  const points = [
    { x: box.left + parseFloat(style.paddingLeft) / 2, y: box.top + box.height / 2 },
    { x: box.left + box.width / 2, y: box.top + parseFloat(style.paddingTop) / 2 },
    { x: box.left + box.width / 2, y: box.bottom - parseFloat(style.paddingBottom) / 2 }
  ];
  const point = points.find(
    ({ x, y }) => globalThis.document.elementFromPoint(x, y) === card
  );
  return { point: point ?? points[0], onCard: point !== undefined };
}`;

/** Runs in the page. The visible text-bearing leaves under `root`, screen-reader text left out. */
const textLeavesSource = `(root) =>
  [...root.querySelectorAll('*')].filter((element) => {
    if (element.children.length > 0 || element.textContent.trim() === '') return false;
    if (element.closest('.sr-only')) return false;
    const box = element.getBoundingClientRect();
    return box.width > 1 && box.height > 1;
  })`;

test(
  'the two Dashboard cards draw no status dot and nothing pulses in the Live range',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDemoDashboard(browser, 1440);
      const marks = await page.evaluate(
        ([cards]) => {
          const cardNodes = cards.map((selector) => globalThis.document.querySelector(selector));
          const owned = (element) => cardNodes.some((card) => card?.contains(element));
          return {
            found: cardNodes.filter(Boolean).length,
            dots: [...globalThis.document.querySelectorAll('.status-dot')].filter(owned).length,
            looping: globalThis.document
              .getAnimations()
              .filter((animation) => {
                const target = animation.effect?.target;
                const name = animation.animationName ?? '';
                return (
                  target instanceof globalThis.Element &&
                  owned(target) &&
                  animation.effect.getTiming().iterations === Infinity &&
                  !/spin|shimmer/.test(name)
                );
              })
              .map(
                (animation) => `${animation.animationName} on .${animation.effect.target.className}`
              )
          };
        },
        [[SERVICE_CARD, DOWNLOADS_CARD]]
      );
      await context.close();
      assert.equal(marks.found, 2, 'both cards are on the Dashboard');
      assert.equal(marks.dots, 0, `the two cards draw ${marks.dots} status dots in the Live range`);
      assert.deepEqual(marks.looping, [], 'nothing in the two cards pulses without end');
    })
);

/**
 * Shows the Service Analytics card's view whose tab label is the i18n key `labelKey`, by its tab
 * or, on a phone, its view picker.
 */
const showView = async (page, labelKey) => {
  const card = page.locator(SERVICE_CARD);
  const name = translate(labelKey);
  const tab = card.getByRole('radio', { name, exact: true });
  if (await tab.isVisible()) {
    await tab.click();
  } else {
    await card.getByRole('combobox').locator('visible=true').first().click();
    await page.evaluate(settle);
    await page.getByRole('option', { name, exact: true }).first().click();
  }
  await page.waitForTimeout(500);
};

test(
  "the Compare view's key marks stand out from the card and its chart fills the card",
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openDemoDashboard(browser, width);
        await showView(page, 'dashboard.serviceAnalytics.tabs.hitRatio');
        const compare = await page.evaluate(
          ([card, brightnessText, groundText, leavesText, sameLayer]) => {
            const brightness = new Function(`return ${brightnessText}`)();
            const groundOf = new Function(`return ${groundText}`)();
            const textLeaves = new Function(`return ${leavesText}`)();
            const panel = globalThis.document.querySelector(card);
            const body = panel.querySelector('.service-analytics-body');
            const ground = groundOf(panel);
            const groundBrightness = brightness(ground.point);
            const centerOf = (element) => {
              const box = element.getBoundingClientRect();
              return { x: box.left + box.width / 2, y: box.top + box.height / 2 };
            };
            // A key mark: a small colored box with no text of its own.
            const swatches = [...body.querySelectorAll('*')].filter((element) => {
              const box = element.getBoundingClientRect();
              const fill = globalThis.getComputedStyle(element).backgroundColor;
              return (
                element.textContent.trim() === '' &&
                box.width >= 4 &&
                box.width <= 16 &&
                box.height >= 4 &&
                box.height <= 16 &&
                fill !== 'rgba(0, 0, 0, 0)'
              );
            });
            const drawn = [
              ...textLeaves(body),
              ...body.querySelectorAll('svg, canvas'),
              ...swatches
            ].map((element) => element.getBoundingClientRect());
            const room = body.getBoundingClientRect();
            const top = Math.min(...drawn.map((box) => box.top));
            const bottom = Math.max(...drawn.map((box) => box.bottom));
            return {
              groundOnCard: ground.onCard,
              faint: swatches
                .map((swatch) => ({
                  fill: globalThis.getComputedStyle(swatch).backgroundColor,
                  step: Math.abs(brightness(centerOf(swatch)) - groundBrightness)
                }))
                .filter((swatch) => swatch.step <= sameLayer),
              drawnCount: drawn.length,
              filledShare: Math.round(((bottom - top) / room.height) * 100)
            };
          },
          [
            SERVICE_CARD,
            String(brightnessAt),
            cardGroundSource,
            textLeavesSource,
            SAME_LAYER_POINTS
          ]
        );
        await context.close();
        assert.ok(compare.groundOnCard, `${width}: the card's padding shows the card's own fill`);
        assert.ok(compare.drawnCount > 0, `${width}: the Compare view draws something`);
        assert.deepEqual(
          compare.faint,
          [],
          `${width}: a Compare key mark sits within ${SAME_LAYER_POINTS} brightness points of the card`
        );
        assert.ok(
          compare.filledShare >= 80,
          `${width}: the Compare view fills ${compare.filledShare}% of the card body, the rest is empty`
        );
      }
    })
);

test(
  'each Downloads row keeps a tabular figure column and a quiet hover',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openDemoDashboard(browser, width);
        const rowSelector = `${DOWNLOADS_CARD} .csb-viewport [role="button"]`;
        const rows = await page.evaluate(
          ([selector, leavesText]) => {
            const textLeaves = new Function(`return ${leavesText}`)();
            return [...globalThis.document.querySelectorAll(selector)].map((row) => {
              const leaves = textLeaves(row).map((leaf) => ({
                box: leaf.getBoundingClientRect().toJSON(),
                numeric: globalThis.getComputedStyle(leaf).fontVariantNumeric
              }));
              const [first] = leaves;
              // The figure is the rightmost text on the name's line; a detail line under it may
              // carry more figures of its own.
              const figure = leaves
                .filter(
                  (leaf) => leaf.box.top < first.box.bottom && leaf.box.bottom > first.box.top
                )
                .reduce((right, leaf) => (leaf.box.right > right.box.right ? leaf : right));
              return {
                icons: row.querySelectorAll('svg').length,
                dots: row.querySelectorAll('.status-dot').length,
                figureRight: figure.box.right,
                figureNumeric: figure.numeric
              };
            });
          },
          [rowSelector, textLeavesSource]
        );
        assert.ok(rows.length > 0, `${width}: the Downloads card draws rows`);
        rows.forEach((row, index) => {
          assert.ok(row.icons <= 1, `${width}: row ${index} draws ${row.icons} icons`);
          assert.equal(row.dots, 0, `${width}: row ${index} draws a status dot`);
          assert.match(row.figureNumeric, /tabular-nums/, `${width}: row ${index} figure digits`);
        });
        const rights = rows.map((row) => row.figureRight);
        assert.ok(
          Math.max(...rights) - Math.min(...rights) <= 1,
          `${width}: the figures' right edges spread over ${Math.max(...rights) - Math.min(...rights)} px`
        );

        const row = page.locator(rowSelector).first();
        await row.hover();
        await page.waitForTimeout(400);
        const { step, groundOnCard } = await row.evaluate(
          (element, [card, brightnessText, groundText]) => {
            const brightness = new Function(`return ${brightnessText}`)();
            const groundOf = new Function(`return ${groundText}`)();
            const ground = groundOf(element.closest(card));
            // The row's own fill at its left end, middle height, clear of its rounded corners.
            const box = element.getBoundingClientRect();
            const fill = brightness({ x: box.left + 1, y: box.top + box.height / 2 });
            return {
              step: Math.abs(fill - brightness(ground.point)),
              groundOnCard: ground.onCard
            };
          },
          [DOWNLOADS_CARD, String(brightnessAt), cardGroundSource]
        );
        await context.close();
        assert.ok(groundOnCard, `${width}: the card's padding shows the card's own fill`);
        assert.ok(
          step <= SAME_LAYER_POINTS,
          `${width}: a hovered row jumps ${step.toFixed(1)} brightness points from the card`
        );
      }
    })
);

test(
  'no row or text of the two Dashboard lists runs under or beside its scrollbar',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openDemoDashboard(browser, width);
        // No Service Analytics view lists enough rows to scroll (Games shows five games and one
        // Other row), so only the Downloads card must hold a scrolling list; a Service list that
        // scrolls is still checked.
        const lists = await page.evaluate(
          ([cards, leavesText, rowSelector]) => {
            const textLeaves = new Function(`return ${leavesText}`)();
            return cards.map((card) => {
              const panel = globalThis.document.querySelector(card);
              const style = globalThis.getComputedStyle(panel);
              // Only a list that scrolls shows a thumb on its rail.
              const scrollers = [...panel.querySelectorAll('.csb')].filter((scroller) =>
                scroller.querySelector('.csb-thumb')
              );
              const measured = scrollers.map((scroller) => {
                const rail = scroller
                  .querySelector(':scope > .csb-track--rail, :scope > .csb-track--float')
                  .getBoundingClientRect();
                const viewport = scroller.querySelector(':scope > .csb-viewport');
                // The rows by name: a Downloads row, a Service legend row and a Compare row.
                const rowNodes = [...viewport.querySelectorAll(rowSelector)];
                const rows = rowNodes.map((row) => row.getBoundingClientRect().right);
                const texts = rowNodes
                  .flatMap((row) => textLeaves(row))
                  .map((leaf) => leaf.getBoundingClientRect().right);
                return {
                  rowCount: rowNodes.length,
                  railLeft: rail.left,
                  rowRight: Math.max(...rows),
                  textRight: Math.max(...texts)
                };
              });
              return {
                card,
                padding: [style.paddingLeft, style.paddingRight],
                measured
              };
            });
          },
          [[SERVICE_CARD, DOWNLOADS_CARD], textLeavesSource, LIST_ROWS]
        );
        await context.close();
        for (const { card, measured } of lists) {
          if (width >= 1024) {
            if (card === DOWNLOADS_CARD) {
              assert.ok(measured.length > 0, `${width}: ${card} has a list that scrolls`);
            }
          } else {
            assert.equal(
              measured.length,
              0,
              `${width}: ${card} draws an inner scrollbar below 1024 px`
            );
          }
          for (const { rowCount, railLeft, rowRight, textRight } of measured) {
            assert.ok(rowCount > 0, `${width}: ${card} scrolls a list with no named rows`);
            assert.ok(
              rowRight <= railLeft,
              `${width}: ${card} rows end at ${rowRight}, under the rail that starts at ${railLeft}`
            );
            assert.ok(
              railLeft - textRight >= RAIL_ROOM_PX,
              `${width}: ${card} text ends ${railLeft - textRight} px from its rail`
            );
          }
        }
        if (width < 640) {
          assert.deepEqual(
            lists[0].padding,
            lists[1].padding,
            `${width}: the two cards' side padding differs`
          );
        }
      }
    })
);

test(
  "the Downloads card's filters never put a field button inside a menu",
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        const { context, page } = await openDemoDashboard(browser, width);
        const triggers = page.locator(`${DOWNLOADS_CARD} [aria-expanded]`).locator('visible=true');
        const count = await triggers.count();
        assert.ok(count > 0, `${width}: the Downloads card has a filter control`);
        const nested = [];
        for (let index = 0; index < count; index += 1) {
          const trigger = triggers.nth(index);
          await trigger.click();
          await waitFor(
            async () => (await trigger.getAttribute('aria-expanded')) === 'true',
            `${width}: filter control ${index} never opened`
          );
          await page.waitForTimeout(400);
          nested.push(
            ...(await page.evaluate((selector) => {
              const popups = [...globalThis.document.querySelectorAll(selector)].filter(
                (popup) => !popup.hasAttribute('data-closing') && popup.getClientRects().length > 0
              );
              const controlInControl = globalThis.document.querySelectorAll(
                'button button, button [role=button], [role=option] button, [role=menuitemcheckbox] button, [role=option] [role=checkbox]'
              ).length;
              return [
                ...popups.flatMap((popup) =>
                  [...popup.querySelectorAll('[aria-haspopup], [aria-expanded]')].map(
                    (field) =>
                      `${popup.className.split(' ')[0]} holds ${field.className.split(' ')[0]}`
                  )
                ),
                ...(controlInControl > 0 ? [`${controlInControl} controls inside controls`] : [])
              ];
            }, POPUP))
          );
          await page.keyboard.press('Escape');
          await page.keyboard.press('Escape');
          await page.waitForTimeout(400);
        }
        await context.close();
        assert.deepEqual(nested, [], `${width}: an open filter popup holds a field button`);
      }
    })
);
