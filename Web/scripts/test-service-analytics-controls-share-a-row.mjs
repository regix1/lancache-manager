import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { BODY, CARD, HEADER, showView } from './service-analytics-page.mjs';
import { showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Service Analytics card keeps its controls in rows that line up: its header is the title row,
// then one row where the tab bar (a dropdown on a phone) and the settings menu share one top and one
// height; no view draws a row of controls below the tab bar; the body's top stays the same on every
// view; at 1440 px the card keeps one height on every view, and at 390 px it takes each view's own
// height. In the Dashboard Downloads card no row of header controls starts
// pushed to the right. Measured at 1440 and 390 px. Opens the built app (run `npm run build`
// first) in Demo Mode with every API answer faked. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const DOWNLOADS_HEADER = '.rdl-header';
const WIDTHS = [1440, 390];
// How far two measures may stray and still count as the same, in px.
const SAME_PX = 1;
// How far right of the content edge a row's first control may start: a tab bar's own inset.
const ROW_START_PX = 8;
const TAB_KEYS = ['service', 'hitRatio', 'bandwidth', 'misses', 'games'];
const TAB_LABELS = TAB_KEYS.map((key) => t(`dashboard.serviceAnalytics.tabs.${key}`));

/**
 * Runs in the page: the Service Analytics card's parts, each as its top, bottom, left, height and
 * width (`null` when not drawn): the card, the title, the tab bar
 * (the smallest header box holding every tab label, or on a phone the header control naming only
 * the shown tab), the settings menu button and the body; and the name of each control in the card (outermost
 * only, a `skip` match left out) that starts below the tab bar.
 */
const analyticsLayout = ({ card, header, body, title, labels, shown, toggleLabels, skip }) => {
  const drawn = (element) => {
    const box = element?.getBoundingClientRect();
    return box && box.width > 0 && box.height > 0 ? element : null;
  };
  const measure = (element) => {
    if (!drawn(element)) return null;
    const { top, bottom, left, height, width } = element.getBoundingClientRect();
    return { top, bottom, left, height, width };
  };
  const area = (element) =>
    element.getBoundingClientRect().width * element.getBoundingClientRect().height;
  const smallest = (elements) => elements.sort((a, b) => area(a) - area(b))[0];
  const panel = globalThis.document.querySelector(card);
  const head = globalThis.document.querySelector(header);
  const region = [...globalThis.document.querySelectorAll(body)].find(drawn);
  const inside = (scope) => [...scope.querySelectorAll('*')].filter(drawn);
  const buttons = (scope) => inside(scope).filter((element) => element.tagName === 'BUTTON');
  const tabs =
    smallest(
      inside(head).filter((element) => labels.every((label) => element.textContent.includes(label)))
    ) ?? smallest(buttons(head).filter((element) => element.textContent.trim() === shown));
  const controls = 'button, select, input, [role="radio"], [role="combobox"]';
  const tabsBottom = tabs?.getBoundingClientRect().bottom ?? Infinity;
  const below = inside(panel)
    .filter(
      (element) =>
        element.matches(controls) &&
        !element.matches(skip) &&
        !element.parentElement.closest(controls) &&
        element.getBoundingClientRect().top >= tabsBottom - 1
    )
    .map((element) => element.getAttribute('aria-label') ?? element.textContent.trim());
  return {
    card: measure(panel),
    title: measure(inside(head).find((element) => element.textContent.trim() === title)),
    tabs: measure(tabs),
    toggle: measure(
      buttons(head).find((element) => toggleLabels.includes(element.getAttribute('aria-label')))
    ),
    body: measure(region),
    below
  };
};

/**
 * Runs in the page: the rows of controls in `header` (its buttons, outermost only, and headings,
 * grouped by the height they share), each row whose first item starts more than `slack` px right
 * of the header's content edge, as its items' text and that offset.
 */
const rowsPushedRight = ({ header, slack }) => {
  const head = globalThis.document.querySelector(header);
  const contentLeft =
    head.getBoundingClientRect().left + parseFloat(globalThis.getComputedStyle(head).paddingLeft);
  const items = [...head.querySelectorAll('button, h2, h3')]
    .filter((element) => !element.parentElement.closest('button'))
    .filter((element) => {
      const box = element.getBoundingClientRect();
      return box.width > 0 && box.height > 0;
    })
    .map((element) => ({ element, box: element.getBoundingClientRect() }));
  const rows = [];
  for (const item of items) {
    const middle = (item.box.top + item.box.bottom) / 2;
    const row = rows.find((each) =>
      each.some(({ box }) => middle > box.top && middle < box.bottom)
    );
    if (row) row.push(item);
    else rows.push([item]);
  }
  return rows
    .map((row) => {
      const left = Math.min(...row.map(({ box }) => box.left));
      return {
        items: row.map(
          ({ element }) => element.getAttribute('aria-label') ?? element.textContent.trim()
        ),
        offset: Math.round(left - contentLeft)
      };
    })
    .filter(({ offset }) => offset > slack);
};

const near = (a, b) => Math.abs(a - b) <= SAME_PX;

test(
  'the Service Analytics header keeps two aligned rows, no view draws a control row below the tabs and only the phone card resizes between views',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const sizes = new Map(WIDTHS.map((width) => [width, []]));
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, CARD)),
          'the Dashboard never drew'
        );
        for (const width of WIDTHS) {
          await page.setViewportSize({ width, height: width < 640 ? 844 : 900 });
          await page.evaluate(settle);
          for (const { items, offset } of await page.evaluate(rowsPushedRight, {
            header: DOWNLOADS_HEADER,
            slack: ROW_START_PX
          })) {
            wrong.push(
              `${width} px, Downloads card: the row of ${items.join(', ')} starts ${offset} px right of the content edge`
            );
          }
        }
        for (const key of TAB_KEYS) {
          const label = t(`dashboard.serviceAnalytics.tabs.${key}`);
          await showView(page, key);
          for (const width of WIDTHS) {
            await page.setViewportSize({ width, height: width < 640 ? 844 : 900 });
            await page.evaluate(settle);
            const where = `${width} px, ${label}`;
            const parts = await page.evaluate(analyticsLayout, {
              card: CARD,
              header: HEADER,
              body: BODY,
              title: t('dashboard.serviceAnalytics.title'),
              labels: TAB_LABELS,
              shown: label,
              toggleLabels: [t('dashboard.serviceAnalytics.settings')],
              skip: '.help-popover-trigger'
            });
            assert.ok(
              parts.card && parts.title && parts.tabs && parts.body,
              `${where}: card parts`
            );
            const { card, title, tabs, toggle, body, below } = parts;
            sizes.get(width).push({
              label,
              card: Math.round(card.height),
              body: Math.round(body.height),
              bodyTop: Math.round(body.top - card.top),
              chrome: Math.round((card.height - body.height) * 10) / 10
            });
            if (tabs.top < title.bottom - SAME_PX) {
              wrong.push(`${where}: the tab bar is not on a row below the title`);
            }
            // Compare draws no list and no filter, so it is the one view without a settings menu.
            if (key !== 'hitRatio' && !toggle) {
              wrong.push(`${where}: no settings menu in the header`);
            } else if (
              toggle &&
              (!near(toggle.top, tabs.top) || !near(toggle.height, tabs.height))
            ) {
              wrong.push(
                `${where}: tab bar top ${Math.round(tabs.top)}, ${Math.round(tabs.height)} px tall; settings menu top ${Math.round(toggle.top)}, ${Math.round(toggle.height)} px tall`
              );
            }
            for (const { items, offset } of await page.evaluate(rowsPushedRight, {
              header: HEADER,
              slack: ROW_START_PX
            })) {
              wrong.push(
                `${where}: the header row of ${items.join(', ')} starts ${offset} px right of the content edge`
              );
            }
            if (below.length > 0) {
              wrong.push(`${where}: a control row below the tab bar: ${below.join(', ')}`);
            }
          }
        }
      } finally {
        await context.close();
      }
      for (const [width, views] of sizes) {
        const constantKeys = width >= 1024 ? ['card', 'bodyTop'] : ['bodyTop'];
        for (const key of constantKeys) {
          if (new Set(views.map((view) => view[key])).size > 1) {
            wrong.push(
              `${width} px: ${key} ${views.map((view) => `${view.label} ${view[key]}`).join(', ')}`
            );
          }
        }
        if (width >= 1024) {
          for (const view of views) {
            if (view.body > view.card) {
              wrong.push(
                `${width} px, ${view.label}: body ${view.body} px exceeds card ${view.card} px`
              );
            }
          }
        } else {
          if (new Set(views.map((view) => view.card)).size <= 1) {
            wrong.push(
              `${width} px: phone card kept one fixed height across tabs (${views.map((view) => `${view.label} ${view.card}`).join(', ')})`
            );
          }
          // A phone card follows its body: what it draws around the body keeps one height in every
          // view, so a card held taller than one view's content shows here.
          const chrome = views.map((view) => view.chrome);
          if (Math.max(...chrome) - Math.min(...chrome) > SAME_PX) {
            wrong.push(
              `${width} px: phone card does not follow its body (${views.map((view) => `${view.label} card ${view.card}, body ${view.body}`).join('; ')})`
            );
          }
        }
      }
      assert.deepEqual(
        wrong,
        [],
        `the Service Analytics card's rows break the one-row layout:\n${wrong.join('\n')}`
      );
    })
);
