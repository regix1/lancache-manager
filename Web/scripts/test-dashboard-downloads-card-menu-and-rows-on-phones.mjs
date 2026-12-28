import assert from 'node:assert/strict';
import test from 'node:test';
import { NORMAL_ROWS, openDemo } from './downloads-demo.mjs';
import { dashboardServiceIcons } from './service-icons.mjs';
import {
  closeMenu,
  markTriggers,
  menuScrollsAndChecks,
  openTooltip,
  POPUP,
  showing,
  showTab,
  waitFor
} from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard Downloads card of the built app (run `npm run build` first), filled by the app's
// own Demo Mode, at 1440 and 390 px: a menu never opens over the button that opened it; the card's
// settings menu scrolls its Service and Client sections each in its own box, apart from the
// "Detailed stats" row, and the checks in one section share one right edge; a Service or Client filter
// shows in the card's tab row with a one-tap clear; a phone tap on a row's hit bar shows its
// tooltip and stays on the Dashboard; and a row's "Partially Evicted" badge never sits on its date.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 390];
const PHONE = 390;
const CARD = '.recent-downloads-panel';
const HEADER = `${CARD} .rdl-header`;
const ROWS = `${CARD} .rdl-row`;
// The card's settings button, and the Recent/Active tab buttons its row holds.
const CARD_GEAR = `${HEADER} button[aria-expanded]`;
const TAB_ROW = '.segmented-control-button';
// How far two edges may stray and still count as one, and how much shared area counts as cover.
const SAME_PX = 1;
// Marks each menu button for the clicks, and each button the tab row held before a filter.
const MARK = 'data-menu-trigger-check';
const BEFORE = 'data-tab-row-before-filter';
// How long a menu's entrance and a tooltip's show take before they are measured.
const OPEN_WAIT_MS = 400;
const TOOLTIP_WAIT_MS = 800;

/**
 * Runs in the page: the menu drawn after the trigger marked `trigger-<index>` was clicked, with
 * the trigger's and the menu's boxes and how much of the trigger the menu covers; `null` when no
 * menu is drawn.
 */
const menuOverTrigger = ({ mark, index, popup }) => {
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const trigger = globalThis.document.querySelector(`[${mark}="trigger-${index}"]`);
  const menus = [...globalThis.document.querySelectorAll(popup)]
    .filter(drawn)
    .filter((element) => !element.parentElement.closest(popup));
  if (!trigger || menus.length === 0) return null;
  const button = trigger.getBoundingClientRect();
  const menu = menus[menus.length - 1].getBoundingClientRect();
  const wide = Math.min(button.right, menu.right) - Math.max(button.left, menu.left);
  const tall = Math.min(button.bottom, menu.bottom) - Math.max(button.top, menu.top);
  const under = globalThis.document.elementFromPoint(
    button.left + button.width / 2,
    button.top + button.height / 2
  );
  const span = (box) => `${Math.round(box.top)}-${Math.round(box.bottom)}`;
  return {
    covered: Math.max(0, wide) * Math.max(0, tall),
    button: span(button),
    menu: span(menu),
    centerHitsButton: Boolean(under && trigger.contains(under))
  };
};

test(
  'a menu on the Dashboard or the Downloads page never opens over the button that opened it',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      let checked = 0;
      for (const width of WIDTHS) {
        for (const surface of ['Dashboard', 'Downloads page']) {
          const { context, page } = await openDemo(browser, { width });
          try {
            await dashboardServiceIcons(page);
            // The Downloads page, opened from the Dashboard the way the app's own links open it.
            if (surface === 'Downloads page') {
              await showTab(page, 'downloads', showing(page, NORMAL_ROWS));
            }
            // Every drawn button in the main area that says whether its menu is open.
            const names = await page.evaluate(markTriggers, {
              scope: 'main',
              trigger: 'button[aria-expanded="false"]',
              mark: MARK
            });
            for (const [index, name] of names.entries()) {
              const trigger = page.locator(`[${MARK}="trigger-${index}"]`);
              if ((await trigger.count()) === 0) continue;
              await trigger.click();
              await waitFor(
                async () => (await trigger.getAttribute('aria-expanded')) === 'true',
                `${surface} ${width} px: the "${name}" button never opened`
              );
              await page.waitForTimeout(OPEN_WAIT_MS);
              await page.evaluate(settle);
              const shown = await page.evaluate(menuOverTrigger, {
                mark: MARK,
                index,
                popup: POPUP
              });
              if (shown === null) {
                // A button that opened no menu (a section toggle) is put back as it was.
                await trigger.click();
                await page.evaluate(settle);
                continue;
              }
              checked += 1;
              await closeMenu(page);
              if (shown.covered > SAME_PX) {
                wrong.push(
                  `${surface} ${width} px: the "${name}" menu (${shown.menu} px) covers its button (${shown.button} px), ${Math.round(shown.covered)} px² of it; a tap on the button's center ${shown.centerHitsButton ? 'still reaches it' : 'lands in the menu'}`
                );
              }
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.ok(checked > 0, 'no menu button on the Dashboard or the Downloads page opened a menu');
      assert.deepEqual(wrong, [], `a menu opens over its own button:\n${wrong.join('\n')}`);
    })
);

test(
  'the Dashboard Downloads card menu scrolls each section in its own box and the checks in a section share one right edge',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        const { context, page } = await openDemo(browser, { width });
        try {
          await dashboardServiceIcons(page);
          await page.locator(CARD_GEAR).first().click();
          await page.locator(POPUP).and(page.locator(':not([data-closing])')).first().waitFor();
          await page.evaluate(settle);
          const menu = await page.evaluate(menuScrollsAndChecks, { popup: POPUP });
          assert.ok(menu, `${width} px: the card's settings button opened no menu`);
          assert.ok(
            menu.checks.length > 1,
            `${width} px: the menu drew ${menu.checks.length} checks`
          );
          const scrollOf = (name) => menu.items.find((item) => item.name === name)?.scroll;
          const details = scrollOf(t('dashboard.downloadsPanel.showDetails'));
          const services = scrollOf(t('dashboard.downloadsPanel.allServices'));
          const clients = scrollOf(t('dashboard.downloadsPanel.allClients'));
          if (services === undefined || clients === undefined) {
            wrong.push(`${width} px: the menu draws no All services or All clients choice`);
          } else {
            if (services >= 0 && services === clients) {
              wrong.push(`${width} px: the Service and Client sections scroll in one box`);
            }
            if (details !== undefined && details >= 0) {
              wrong.push(`${width} px: the Detailed stats row scrolls with a section`);
            }
          }
          const sections = new Map();
          for (const check of menu.checks) {
            const box = menu.items.find((item) => item.name === check.name)?.scroll;
            sections.set(box, [...(sections.get(box) ?? []), check]);
          }
          for (const checks of sections.values()) {
            const edges = checks.map(({ right }) => right);
            const spread = Math.max(...edges) - Math.min(...edges);
            if (spread > SAME_PX) {
              wrong.push(
                `${width} px: the checks of one section end at ${checks.map(({ name, right }) => `${name} ${right}`).join(', ')} px, ${spread.toFixed(1)} px apart`
              );
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the card's settings menu does not keep its sections apart:\n${wrong.join('\n')}`
      );
    })
);

/**
 * Runs in the page: in the open menu, the group named `group`, its first item not chosen now, and
 * that item marked `mark` for the click.
 */
const markFirstUnchosen = ({ popup, group, mark }) => {
  const menu = [...globalThis.document.querySelectorAll(popup)].find(
    (element) => element.getBoundingClientRect().height > 0
  );
  const groups = [...(menu?.querySelectorAll('[role="group"][aria-labelledby]') ?? [])];
  const found = groups.find(
    (element) =>
      globalThis.document.getElementById(element.getAttribute('aria-labelledby'))?.textContent ===
      group
  );
  const item = [...(found?.querySelectorAll('button') ?? [])].find(
    (element) => element.getAttribute('aria-pressed') !== 'true'
  );
  if (!item) return null;
  item.setAttribute(mark, 'pick');
  return item.textContent.trim();
};

// Below this width the filter chips sit at the top of the Recent list; from it up, in the tab row.
const CHIPS_IN_TAB_ROW_PX = 640;

/**
 * Runs in the page: what the card shows of the chosen filters named `labels`, in `zone`: `tabRow`
 * is the band the Recent/Active buttons span; `aboveList` is the space under that band and above
 * the first list row. A label counts when an element whose own text holds it is drawn with its
 * middle in the zone; each such element says whether it is cut or runs past the card. A chip is the
 * nearest ancestor of a zone button not marked `before` that holds exactly one label; each label's
 * chip clear is marked `before` as `clear-<index>`. Also the heights of the card, its header, the
 * row that holds the tabs and the settings button, and the space above the first list row; the
 * space under the last row; and each list row's text and height.
 */
const filterChips = ({ card, header, tabRow, labels, before, zone }) => {
  const panel = globalThis.document.querySelector(card);
  const head = globalThis.document.querySelector(header);
  panel
    .querySelectorAll(`[${before}^="clear-"]`)
    .forEach((element) => element.setAttribute(before, 'found'));
  const tabs = [...head.querySelectorAll(tabRow)];
  const boxes = tabs.map((element) => element.getBoundingClientRect());
  const bandTop = Math.min(...boxes.map((box) => box.top));
  const bandBottom = Math.max(...boxes.map((box) => box.bottom));
  const firstRow = panel.querySelector('.rdl-row');
  const listTop = firstRow ? firstRow.getBoundingClientRect().top : Infinity;
  const [top, bottom] = zone === 'tabRow' ? [bandTop, bandBottom] : [bandBottom, listTop];
  const inZone = (element) => {
    const box = element.getBoundingClientRect();
    const middle = box.top + box.height / 2;
    return box.width > 0 && box.height > 0 && middle >= top && middle <= bottom;
  };
  const cardBox = panel.getBoundingClientRect();
  const named = labels.map((label) =>
    [...panel.querySelectorAll('*')]
      .filter((element) =>
        [...element.childNodes].some(
          (node) => node.nodeType === 3 && node.textContent.includes(label)
        )
      )
      .filter(inZone)
      .map((element) => {
        const box = element.getBoundingClientRect();
        return {
          cut: element.scrollWidth > element.clientWidth + 1,
          outside: box.left < cardBox.left - 0.5 || box.right > cardBox.right + 0.5
        };
      })
  );
  // A button marked with an empty `before` was drawn before any filter; one marked `found` is a
  // chip clear an earlier read of this function found, so it counts again.
  const added = [...panel.querySelectorAll('button, [role="button"]')].filter(
    (element) => element.getAttribute(before) !== '' && inZone(element)
  );
  const chipOf = (button) => {
    for (let element = button; element && element !== panel; element = element.parentElement) {
      const held = labels.filter((label) => element.textContent.includes(label));
      if (held.length > 1) return null;
      if (held.length === 1) return { element, label: held[0] };
    }
    return null;
  };
  const chips = new Set();
  const clears = labels.map((label, index) => {
    const button = added.find((element) => chipOf(element)?.label === label);
    if (!button) return false;
    chips.add(chipOf(button).element);
    button.setAttribute(before, `clear-${index}`);
    return true;
  });
  const gear = head.querySelector('button[aria-expanded]');
  let row = tabs[0]?.parentElement ?? null;
  while (row && gear && !row.contains(gear)) row = row.parentElement;
  const height = (element) => Math.round(element.getBoundingClientRect().height * 10) / 10;
  const listRows = [...panel.querySelectorAll('.rdl-row')];
  const lastRow = listRows.at(-1);
  return {
    named,
    clears,
    chips: chips.size,
    cardHeight: height(panel),
    aboveListHeight: firstRow ? Math.round((listTop - bandBottom) * 10) / 10 : null,
    spaceBelowRows: lastRow
      ? Math.round((cardBox.bottom - lastRow.getBoundingClientRect().bottom) * 10) / 10
      : null,
    rowHeights: listRows.map((element) => [element.textContent, height(element)]),
    headerHeight: height(head),
    tabRowHeight: row ? height(row) : 0
  };
};

/** Runs in the page: marks every button the card draws now as there before any filter. */
const markButtonsBefore = ({ card, before }) =>
  globalThis.document
    .querySelectorAll(`${card} button, ${card} [role="button"]`)
    .forEach((element) => element.setAttribute(before, ''));

/** Opens the card's settings menu and picks the first unpicked choice of `group`; its label. */
const pickFilter = async (page, group) => {
  await page.locator(CARD_GEAR).first().click();
  await page.locator(POPUP).and(page.locator(':not([data-closing])')).first().waitFor();
  const label = await page.evaluate(markFirstUnchosen, { popup: POPUP, group, mark: MARK });
  if (label) {
    const chips = page.locator(`${CARD} .ip-chip`);
    const chipsBefore = await chips.count();
    await page.locator(`[${MARK}="pick"]`).click();
    await waitFor(
      async () => (await chips.count()) > chipsBefore,
      `picking "${label}" never drew its chip`
    );
    await page.evaluate(settle);
  }
  return label;
};

/** Settles the page after a click on the card. */
const afterClick = async (page) => {
  await page.waitForTimeout(OPEN_WAIT_MS);
  await page.evaluate(settle);
};

test(
  'a Service or Client filter on the Dashboard Downloads card shows as a chip with its own one-tap clear',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        // From 640 px up the chips sit in the tab row; below it, at the top of the Recent list.
        const zone = width >= CHIPS_IN_TAB_ROW_PX ? 'tabRow' : 'aboveList';
        const zoneName = zone === 'tabRow' ? 'the tab row' : 'the top of the Recent list';
        const read = (page, labels) =>
          page.evaluate(filterChips, {
            card: CARD,
            header: HEADER,
            tabRow: TAB_ROW,
            before: BEFORE,
            labels,
            zone
          });
        for (const group of [
          t('dashboard.downloadsPanel.serviceLabel'),
          t('dashboard.downloadsPanel.clientLabel')
        ]) {
          const where = `${width} px, ${group}`;
          const { context, page } = await openDemo(browser, { width });
          try {
            await dashboardServiceIcons(page);
            await page.evaluate(markButtonsBefore, { card: CARD, before: BEFORE });
            await page.locator(CARD_GEAR).first().click();
            await page.locator(POPUP).and(page.locator(':not([data-closing])')).first().waitFor();
            const label = await page.evaluate(markFirstUnchosen, {
              popup: POPUP,
              group,
              mark: MARK
            });
            assert.ok(label, `${where}: the menu has no ${group} choice to pick`);
            const unfiltered = await read(page, [label]);
            assert.equal(
              unfiltered.named[0].length,
              0,
              `${where}: "${label}" shows in ${zoneName} before it is picked`
            );
            await page.locator(`[${MARK}="pick"]`).click();
            await afterClick(page);
            const filtered = await read(page, [label]);
            if (filtered.named[0].length === 0) {
              wrong.push(
                `${where}: "${label}" is picked and ${zoneName} does not show it outside the menu`
              );
              continue;
            }
            if (filtered.named[0].some(({ cut, outside }) => cut || outside)) {
              wrong.push(`${where}: "${label}" in ${zoneName} is cut or runs past the card`);
            }
            if (zone === 'tabRow') {
              if (Math.abs(filtered.headerHeight - unfiltered.headerHeight) > SAME_PX) {
                wrong.push(
                  `${where}: the header grew from ${unfiltered.headerHeight} to ${filtered.headerHeight} px`
                );
              }
            } else {
              if (Math.abs(filtered.headerHeight - unfiltered.headerHeight) > SAME_PX) {
                wrong.push(
                  `${where}: the header went from ${unfiltered.headerHeight} to ${filtered.headerHeight} px tall when the filter was set`
                );
              }
              // A filter keeps each row it leaves as tall as it was: rows stretched to fill a held
              // card show here. A row is matched by its text.
              const before = new Map(unfiltered.rowHeights);
              const stretched = filtered.rowHeights.filter(
                ([text, rowHeight]) => before.has(text) && rowHeight > before.get(text) + SAME_PX
              );
              if (filtered.rowHeights.length === 0 || stretched.length > 0) {
                wrong.push(
                  `${where}: ${stretched.length} of ${filtered.rowHeights.length} list rows grew taller when narrowed by a filter`
                );
              }
              // The chips take room between the tabs and the first row; fewer rows can only shrink
              // the list, so the card grows by no more than that room did.
              const chipRoom = filtered.aboveListHeight - unfiltered.aboveListHeight;
              if (
                filtered.aboveListHeight === null ||
                filtered.cardHeight - unfiltered.cardHeight > chipRoom + SAME_PX
              ) {
                wrong.push(
                  `${where}: the phone card grew from ${unfiltered.cardHeight} to ${filtered.cardHeight} px when narrowed by a filter, more than the ${chipRoom} px the room above the list grew`
                );
              }
              // A card held at its unfiltered height leaves empty space under the fewer rows. The
              // footer under the list can shrink with fewer rows, so only growth is a fault.
              if (
                filtered.spaceBelowRows === null ||
                filtered.spaceBelowRows > unfiltered.spaceBelowRows + SAME_PX
              ) {
                wrong.push(
                  `${where}: the space under the last row went from ${unfiltered.spaceBelowRows} to ${filtered.spaceBelowRows} px when narrowed by a filter`
                );
              }
              const tabs = page.locator(`${HEADER} ${TAB_ROW}`);
              await tabs.nth(1).click();
              await afterClick(page);
              const active = await read(page, [label]);
              await tabs.nth(0).click();
              await afterClick(page);
              const recent = await read(page, [label]);
              if (Math.abs(active.tabRowHeight - recent.tabRowHeight) > SAME_PX) {
                wrong.push(
                  `${where}: with the filter set the tab row is ${recent.tabRowHeight} px on Recent and ${active.tabRowHeight} px on Active`
                );
              }
              filtered.clears = recent.clears;
            }
            if (!filtered.clears[0]) {
              wrong.push(`${where}: ${zoneName} has no button that clears "${label}"`);
              continue;
            }
            await page.locator(`[${BEFORE}="clear-0"]`).click();
            await afterClick(page);
            const cleared = await read(page, [label]);
            if (cleared.named[0].length > 0) {
              wrong.push(`${where}: one tap on the chip's clear left "${label}" picked`);
            }
          } finally {
            await context.close();
          }
        }
        // Both filters at once: one chip each, and each chip's own clear leaves the other set.
        const where = `${width} px, both filters`;
        const { context, page } = await openDemo(browser, { width });
        try {
          await dashboardServiceIcons(page);
          await page.evaluate(markButtonsBefore, { card: CARD, before: BEFORE });
          const service = await pickFilter(page, t('dashboard.downloadsPanel.serviceLabel'));
          const client = await pickFilter(page, t('dashboard.downloadsPanel.clientLabel'));
          assert.ok(service && client, `${where}: the menu has no Service or Client choice`);
          const both = await read(page, [service, client]);
          if (both.chips !== 2 || both.clears.includes(false)) {
            wrong.push(
              `${where}: ${zoneName} draws ${both.chips} chips with their own clear (Service "${service}" ${both.clears[0] ? 'has one' : 'has none'}, Client "${client}" ${both.clears[1] ? 'has one' : 'has none'}), not two`
            );
          }
          if (both.named.flat().some(({ cut, outside }) => cut || outside)) {
            wrong.push(`${where}: a chip in ${zoneName} is cut or runs past the card`);
          }
          if (both.clears[0]) {
            await page.locator(`[${BEFORE}="clear-0"]`).click();
            await afterClick(page);
            const after = await read(page, [service, client]);
            if (after.named[0].length > 0) {
              wrong.push(`${where}: the Service chip's clear left "${service}" picked`);
            }
            if (after.named[1].length === 0) {
              wrong.push(`${where}: the Service chip's clear also cleared the Client "${client}"`);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `a picked filter does not show on the card:\n${wrong.join('\n')}`
      );
    })
);

test(
  "a phone tap on a Dashboard Downloads row's hit bar shows its tooltip and the rest of the row opens the Downloads page",
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openDemo(browser, { width: PHONE });
      try {
        await dashboardServiceIcons(page);
        const row = page
          .locator(`${ROWS}.rdl-row-clickable`)
          .filter({ has: page.locator('.rdl-row-hit [data-tooltip]') });
        assert.ok((await row.count()) > 0, 'the card drew no row with a hit bar tooltip');
        const first = row.first();
        await first.scrollIntoViewIfNeeded();
        await first.locator('.rdl-row-hit [data-tooltip]').click();
        await page
          .locator('.tooltip-edge, .tooltip-overlay')
          .locator('visible=true')
          .first()
          .waitFor();
        await page.waitForTimeout(TOOLTIP_WAIT_MS);
        await page.evaluate(settle);
        const cardStays = await page.locator(CARD).isVisible();
        const shown = cardStays && (await page.evaluate(openTooltip, CARD)) !== null;
        assert.ok(
          cardStays && shown,
          `a tap on the hit bar ${cardStays ? 'showed no tooltip' : 'left the Dashboard for the Downloads page, with no tooltip'}`
        );
        await first.locator('.rdl-row-figure').click();
        await page.locator(CARD).waitFor({ state: 'detached' });
        await page.evaluate(settle);
        assert.equal(
          await page.locator(CARD).isVisible(),
          false,
          "a tap on the row's size figure did not open the Downloads page"
        );
      } finally {
        await context.close();
      }
    })
);

/**
 * Runs in the page: for each row that shows `badge`, the badge's box and the box of the row's
 * date text (the text holding a clock time), and how much they share.
 */
const badgesOverDates = ({ rows, badge }) => {
  const clock = /\d{1,2}:\d{2}/;
  return [...globalThis.document.querySelectorAll(rows)].flatMap((row) => {
    const pill = [...row.querySelectorAll('*')].find(
      (element) => element.children.length === 0 && element.textContent.trim() === badge
    );
    if (!pill) return [];
    const walker = globalThis.document.createTreeWalker(row, 4);
    const dates = [];
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (clock.test(node.textContent)) dates.push(node);
    }
    const box = pill.getBoundingClientRect();
    return dates.map((node) => {
      const range = globalThis.document.createRange();
      range.selectNodeContents(node);
      const date = range.getBoundingClientRect();
      const wide = Math.min(box.right, date.right) - Math.max(box.left, date.left);
      const tall = Math.min(box.bottom, date.bottom) - Math.max(box.top, date.top);
      return {
        date: node.textContent.trim(),
        shared: Math.max(0, wide) * Math.max(0, tall),
        badgeBox: `${Math.round(box.left)}-${Math.round(box.right)} x ${Math.round(box.top)}-${Math.round(box.bottom)}`,
        dateBox: `${Math.round(date.left)}-${Math.round(date.right)} x ${Math.round(date.top)}-${Math.round(date.bottom)}`
      };
    });
  });
};

test(
  'a partially evicted Dashboard Downloads row never draws its badge over its date with Detailed stats on',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      for (const width of WIDTHS) {
        const { context, page } = await openDemo(browser, { width });
        try {
          await dashboardServiceIcons(page);
          await page.locator(CARD_GEAR).first().click();
          await page.waitForTimeout(OPEN_WAIT_MS);
          await page
            .locator(POPUP)
            .getByRole('button', { name: t('dashboard.downloadsPanel.showDetails') })
            .click();
          await page
            .locator(`${ROWS}:not([aria-hidden="true"]) .rdl-row-detail`)
            .first()
            .waitFor({ state: 'visible' });
          await page.evaluate(settle);
          const pairs = await page.evaluate(badgesOverDates, {
            rows: ROWS,
            badge: t('common.partiallyEvicted')
          });
          assert.ok(pairs.length > 0, `${width} px: no partially evicted row drew a date`);
          for (const pair of pairs.filter(({ shared }) => shared > SAME_PX)) {
            wrong.push(
              `${width} px: the badge (${pair.badgeBox}) covers the date "${pair.date}" (${pair.dateBox}), ${Math.round(pair.shared)} px² shared`
            );
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(wrong, [], `a badge is drawn over its row's date:\n${wrong.join('\n')}`);
    })
);
