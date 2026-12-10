import assert from 'node:assert/strict';
import test from 'node:test';
import {
  BODY,
  CARD,
  HEADER,
  legendRows,
  openDashboard,
  showView
} from './service-analytics-page.mjs';
import { clickSettings, closeMenu, resize, showCardTab, showing } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The two Dashboard cards of the built app (run `npm run build` first), filled by the app's own
// Demo Mode, at 1440 and 390 px: at 1440 px the Downloads card keeps one height on its Recent and
// Active tabs, and the trend card keeps one height on its tabs at both widths;
// the Service Analytics Games legend reads whole on a phone; a service picked in the Games menu is
// named on the card outside the menu, with one tap to clear it; both settings menus name their
// show-or-hide item by the thing it shows and check it when that thing is on; and the Games menu
// lists its services in one fixed order by their names. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 390];
const PHONE = 390;
const DOWNLOADS = '.recent-downloads-panel';
const BANDWIDTH = '.line-trend-card';
// The gear of each card's settings menu, named by the menu's label key.
const SERVICE_GEAR = `${HEADER} button[aria-label="${t('dashboard.serviceAnalytics.settings')}"]`;
const DOWNLOADS_GEAR = `${DOWNLOADS} button[aria-label="${t('dashboard.downloadsPanel.settings')}"]`;
// Marks the menu items and header controls for the clicks.
const MARK = 'data-cards-check';
// How far two measures of one box may stray, in px.
const SAME_PX = 1;

// The Dashboard cards whose tab row swaps the body under it, with each tab's label key and the
// widths where the card holds one height across tabs (Downloads follows its content below 1024 px).
const TABBED_CARDS = [
  {
    card: DOWNLOADS,
    widths: [1440],
    tabs: ['dashboard.downloadsPanel.recent', 'dashboard.downloadsPanel.active']
  },
  {
    card: BANDWIDTH,
    widths: WIDTHS,
    tabs: ['widgets.bandwidthTrend.title', 'widgets.eventCompare.title']
  }
];

/** Runs in the page: the drawn height of the element `selector` names. */
const heightOf = (selector) =>
  Math.round(globalThis.document.querySelector(selector).getBoundingClientRect().height * 10) / 10;

/** Runs in the page: the header's height, and whether anything in it runs past it or the window. */
const headerFit = (header) => {
  const head = globalThis.document.querySelector(header);
  const box = head.getBoundingClientRect();
  const past = [...head.querySelectorAll('*')]
    .map((element) => element.getBoundingClientRect())
    .filter((part) => part.width > 0 && part.height > 0)
    .some((part) => part.right > Math.min(box.right, globalThis.innerWidth) + 1);
  return {
    height: Math.round(box.height),
    overflows: past || head.scrollWidth > head.clientWidth + 1
  };
};

/**
 * Runs in the page: the drawn chip inside the card body (marked `mark`="chip"), its words, whether
 * its label draws whole, and whether it sits above the donut; null when the body draws no chip.
 */
const bodyChip = ({ body, mark }) => {
  const region = [...globalThis.document.querySelectorAll(body)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  const chip = [...(region?.querySelectorAll('.ip-chip') ?? [])].find(
    (element) => element.getBoundingClientRect().width > 0
  );
  if (!chip) return null;
  chip.setAttribute(mark, 'chip');
  const label = chip.querySelector('.ip-chip__label');
  const donut = region.querySelector('.analytics-chart-container')?.getBoundingClientRect();
  return {
    text: chip.innerText.replace(/\s+/g, ' ').trim(),
    whole: label !== null && label.scrollWidth <= label.clientWidth,
    above: donut === undefined || chip.getBoundingClientRect().bottom <= donut.top + 1
  };
};

/** Opens the Service Analytics menu and returns which service choice is checked, then closes it. */
const pickedService = async (page) => {
  const { items } = await clickSettings(page, page.locator(SERVICE_GEAR).first(), MARK);
  await closeMenu(page);
  return items.filter(({ grouped }) => grouped).findIndex(({ pressed }) => pressed === 'true');
};

test(
  'the Downloads card at 1440 px and the trend card at 1440 and 390 px keep one height on each of their tabs',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const moved = [];
      const { context, page } = await openDashboard(browser);
      try {
        for (const { card, widths, tabs } of TABBED_CARDS) {
          assert.ok(await showing(page, card)(), `the Dashboard never drew ${card}`);
          for (const width of widths) {
            await resize(page, width);
            const heights = [];
            for (const key of tabs) {
              await showCardTab(page, card, key);
              heights.push({ tab: t(key), height: await page.evaluate(heightOf, card) });
            }
            await showCardTab(page, card, tabs[0]);
            const [first, ...rest] = heights;
            for (const { tab, height } of rest) {
              if (Math.abs(height - first.height) > SAME_PX) {
                moved.push(
                  `${width} px: ${card} is ${first.height} px tall on ${first.tab} and ${height} px on ${tab}, so the page below moves ${Math.round(Math.abs(height - first.height))} px`
                );
              }
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        moved,
        [],
        `a Dashboard card changes height on a tab switch:\n${moved.join('\n')}`
      );
    })
);

test('every Games legend name reads whole and every figure stays at 390 px', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const wrong = [];
    const { context, page } = await openDashboard(browser);
    try {
      await showView(page, 'games');
      await resize(page, PHONE);
      const { rows } = await page.evaluate(legendRows, { body: BODY });
      assert.ok(rows.length > 0, `${PHONE} px: the Games legend lists no row`);
      for (const { name, cut, figures, figuresCut } of rows) {
        if (cut) wrong.push(`${PHONE} px: the legend name "${name}" is cut`);
        if (figuresCut || figures === '') {
          wrong.push(`${PHONE} px: the figures "${figures}" of "${name}" are cut or gone`);
        }
      }
    } finally {
      await context.close();
    }
    assert.deepEqual(wrong, [], `the Games legend does not read whole:\n${wrong.join('\n')}`);
  })
);

test(
  'a service picked in the Games menu is named on the card outside the menu, with one tap to clear it',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const spaceBelowLegend = ({ card, body }) => {
        const panel = globalThis.document.querySelector(card);
        const region = [...globalThis.document.querySelectorAll(body)].find(
          (element) => element.getBoundingClientRect().height > 0
        );
        const lastRow = [...(region?.querySelectorAll('.legend-item') ?? [])].at(-1);
        if (!panel || !lastRow) return null;
        return (
          Math.round(
            (panel.getBoundingClientRect().bottom - lastRow.getBoundingClientRect().bottom) * 10
          ) / 10
        );
      };
      const { context, page } = await openDashboard(browser);
      try {
        await showView(page, 'games');
        const before = {};
        for (const width of WIDTHS) {
          await resize(page, width);
          before[width] = {
            ...(await page.evaluate(headerFit, HEADER)),
            card: await page.evaluate(heightOf, CARD),
            spaceBelowRows: await page.evaluate(spaceBelowLegend, { card: CARD, body: BODY })
          };
        }
        await resize(page, 1440);
        const { items } = await clickSettings(page, page.locator(SERVICE_GEAR).first(), MARK);
        const choices = items
          .map((item, index) => ({ ...item, index }))
          .filter(({ grouped }) => grouped);
        assert.ok(choices.length > 1, 'the Games menu offers no service to pick');
        const picked = choices[1];
        await page.locator(`[${MARK}="item-${picked.index}"]`).click();
        await page.evaluate(settle);
        assert.equal(
          await pickedService(page),
          1,
          `the Games menu did not keep ${picked.name} picked`
        );
        for (const width of WIDTHS) {
          await resize(page, width);
          const after = await page.evaluate(headerFit, HEADER);
          if (Math.abs(after.height - before[width].height) > SAME_PX) {
            wrong.push(
              `${width} px: the header grows from ${before[width].height} to ${after.height} px when a service is picked`
            );
          }
          if (after.overflows) {
            wrong.push(`${width} px: the header runs past the card or the window`);
          }
        }
        // 640 px and up: the title row names the picked service.
        await resize(page, 1440);
        if (!(await page.locator(HEADER).innerText()).includes(picked.name)) {
          wrong.push(
            `1440 px: ${picked.name} is picked, but the title row says nothing of it outside the menu`
          );
        }
        // On a phone: a chip on its own line at the top of the Games view, drawn whole; the card
        // follows its filtered content height rather than holding an unfiltered box.
        await resize(page, PHONE);
        const chip = await page.evaluate(bodyChip, { body: BODY, mark: MARK });
        if (chip === null || !chip.text.includes(picked.name)) {
          wrong.push(
            `${PHONE} px: ${picked.name} is picked, but no chip in the Games view names it (chip: ${chip?.text ?? 'none'})`
          );
        } else {
          if (!chip.whole) wrong.push(`${PHONE} px: the chip "${chip.text}" is cut`);
          if (!chip.above) {
            wrong.push(`${PHONE} px: the chip "${chip.text}" is not above the donut`);
          }
        }
        const card = await page.evaluate(heightOf, CARD);
        if (card > before[PHONE].card + SAME_PX) {
          wrong.push(
            `${PHONE} px: the card grew from ${before[PHONE].card} px to ${card} px when narrowed to ${picked.name}`
          );
        }
        // A card held at its unfiltered height leaves empty space under the fewer legend rows.
        const spaceBelowRows = await page.evaluate(spaceBelowLegend, { card: CARD, body: BODY });
        if (
          before[PHONE].spaceBelowRows === null ||
          spaceBelowRows === null ||
          spaceBelowRows > before[PHONE].spaceBelowRows + SAME_PX
        ) {
          wrong.push(
            `${PHONE} px: the space under the legend's last row went from ${before[PHONE].spaceBelowRows} to ${spaceBelowRows} px when narrowed to ${picked.name}`
          );
        }
        let cleared = false;
        const clears = page.locator(`[${MARK}="chip"] button`);
        for (let index = 0; index < (await clears.count()) && !cleared; index += 1) {
          await clears.nth(index).click();
          await page.evaluate(settle);
          cleared = (await pickedService(page)) === 0;
        }
        if (!cleared) {
          wrong.push(`${PHONE} px: no one tap on the Games view's chip clears ${picked.name}`);
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the picked Games service is not shown on the card:\n${wrong.join('\n')}`
      );
    })
);

test(
  'both Dashboard settings menus name their show-or-hide item by the thing it shows and check it when on',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const menus = [
        {
          card: 'Service Analytics',
          gear: SERVICE_GEAR,
          show: (page) => showView(page, 'service'),
          on: (page) =>
            page.evaluate(
              (body) =>
                globalThis.document.querySelector(body)?.getAttribute('data-show-list') === 'true',
              BODY
            )
        },
        {
          card: 'Downloads',
          gear: DOWNLOADS_GEAR,
          show: (page) => showCardTab(page, DOWNLOADS, 'dashboard.downloadsPanel.recent'),
          on: async (page) => (await page.locator(`${DOWNLOADS} .rdl-row-detail`).count()) > 0
        }
      ];
      const { context, page } = await openDashboard(browser);
      try {
        for (const { card, gear, show, on } of menus) {
          await resize(page, 1440);
          await show(page);
          const reads = [];
          for (let step = 0; step < 2; step += 1) {
            const shown = await on(page);
            const { items } = await clickSettings(page, page.locator(gear).first(), MARK);
            const index = items.findIndex(({ grouped }) => !grouped);
            assert.ok(index >= 0, `the ${card} menu has no show-or-hide item`);
            reads.push({ shown, name: items[index].name, pressed: items[index].pressed });
            await page.locator(`[${MARK}="item-${index}"]`).click();
            await page.evaluate(settle);
          }
          assert.notEqual(
            reads[0].shown,
            reads[1].shown,
            `the ${card} menu item showed and hid nothing`
          );
          if (reads[0].name !== reads[1].name) {
            wrong.push(
              `${card}: the item reads "${reads[0].name}" in one state and "${reads[1].name}" in the other, not one name for the thing it shows`
            );
          }
          for (const { shown, name, pressed } of reads) {
            if (pressed !== String(shown)) {
              wrong.push(
                `${card}: with its list ${shown ? 'shown' : 'hidden'} the item "${name}" is checked: ${pressed}`
              );
            }
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the two settings menus teach two toggle patterns:\n${wrong.join('\n')}`
      );
    })
);

test(
  'the Games menu lists its services after All services in order of their names',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDashboard(browser);
      let services;
      try {
        await showView(page, 'games');
        const { items } = await clickSettings(page, page.locator(SERVICE_GEAR).first(), MARK);
        await closeMenu(page);
        services = items
          .filter(({ grouped }) => grouped)
          .slice(1)
          .map(({ name }) => name);
      } finally {
        await context.close();
      }
      assert.ok(services.length > 1, 'the Games menu offers fewer than two services');
      assert.deepEqual(
        services,
        [...services].sort((first, second) => first.localeCompare(second)),
        'the Games menu lists its services in data order, not by their names'
      );
    })
);
