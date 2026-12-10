import assert from 'node:assert/strict';
import test from 'node:test';
import { openDemo } from './downloads-demo.mjs';
import { resize, showCardTab, showing, showTab } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The space between a row of controls (tabs, filters, view buttons, pickers) and the content below
// it on the Dashboard's Service Analytics card (every view), its
// Downloads card (both views) and its Peak Usage Hours card, in the built app (run `npm run build`
// first) filled by the app's own Demo Mode, measured at 1440 and 390 px: every view leaves at least
// GAP_PX between its last control row and its first content row. Runs only with PLAYWRIGHT_PATH
// set to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const t = translator('en');
const WIDTHS = [1440, 390];
// Design rules 11 and 31: space comes from the 8 px rhythm (8, 16, 24), and rows inside a section
// sit 8 to 16 px apart. The user found 12 px under a control row too close, so a control row keeps
// the top of that range from the content under it.
const GAP_PX = 16;
const SERVICE_CARD = '.service-chart-panel';
const DOWNLOADS_CARD = '.recent-downloads-panel';
// The Peak Usage Hours widget has no class of its own; its heatmap block names it.
const PEAK_USAGE_CARD = '.widget-card:has(.peak-usage-heatmap-block)';
const SERVICE_TABS = ['service', 'hitRatio', 'bandwidth', 'misses', 'games'];
const DOWNLOADS_VIEWS = ['recent', 'active'];
// A help button beside a card's title is not a control row.
const NOT_A_CONTROL = '.help-popover-trigger';

/**
 * Runs in the page: the gap in px from the last control row of `scope`'s first drawn child (its
 * header) to the first content edge after it, and what those two edges are. Controls after the
 * header are not measured (no view keeps a control row in its body). A content edge is a box with its own fill or border, a line of text, or a chart, picture or
 * progress bar, the points a reader's eye meets (design rule 14). Returns `null` when the header
 * holds no control or nothing follows it.
 */
const controlGap = ({ scope, skip }) => {
  const INTERACTIVE = 'button, [role=radio], [role=tab], [role=combobox], select, input, a[href]';
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    const style = globalThis.getComputedStyle(element);
    return (
      box.width > 0 && box.height > 0 && style.visibility !== 'hidden' && style.opacity !== '0'
    );
  };
  const root = globalThis.document.querySelector(scope);
  const head = [...(root?.children ?? [])].find(drawn);
  if (!head) return null;
  const isControl = (element) =>
    element.matches(INTERACTIVE) &&
    !element.matches(skip) &&
    !element.parentElement.closest(INTERACTIVE);
  const alphaOf = (color) => {
    const [, , , alpha = 1] = (color.match(/[\d.]+/g) ?? [0, 0, 0, 0]).map(Number);
    return alpha;
  };
  const shows = (element) => {
    const style = globalThis.getComputedStyle(element);
    const bordered = parseFloat(style.borderTopWidth) > 0 && alphaOf(style.borderTopColor) > 0;
    const text = [...element.childNodes].some(
      (node) => node.nodeType === globalThis.Node.TEXT_NODE && node.textContent.trim() !== ''
    );
    const media =
      element.matches('canvas, img, progress, svg') && !element.parentElement.closest('svg');
    return alphaOf(style.backgroundColor) > 0 || bordered || text || media;
  };
  const describe = (element) =>
    `${element.tagName.toLowerCase()}.${String(element.className?.baseVal ?? element.className)
      .trim()
      .split(/\s+/)
      .slice(0, 2)
      .join('.')}`;
  const controls = [...head.querySelectorAll(INTERACTIVE)].filter(
    (element) => drawn(element) && isControl(element)
  );
  if (controls.length === 0) return null;
  const last = Math.max(...controls.map((element) => element.getBoundingClientRect().bottom));
  const from = describe(controls.at(-1));
  const pieces = [...root.querySelectorAll('*')]
    .filter(
      (element) =>
        head.compareDocumentPosition(element) & globalThis.Node.DOCUMENT_POSITION_FOLLOWING &&
        !head.contains(element) &&
        drawn(element) &&
        !element.closest('[aria-hidden="true"]') &&
        !element.parentElement.closest(INTERACTIVE) &&
        globalThis.getComputedStyle(element).position !== 'absolute'
    )
    .map((element) => ({ element, control: isControl(element) }))
    .filter(({ element, control }) => control || (!element.matches(INTERACTIVE) && shows(element)))
    .map((piece) => ({ ...piece, box: piece.element.getBoundingClientRect() }))
    .sort((a, b) => a.box.top - b.box.top);
  const first = pieces.find(({ control, box }) => !control && box.top >= last - 0.5);
  return first
    ? { gap: Math.round((first.box.top - last) * 10) / 10, from, to: describe(first.element) }
    : null;
};

// Each card, the switch its views hang on (none for a card with one view) and the views measured,
// by their translation keys.
const CARDS = [
  {
    name: 'Service Analytics',
    card: SERVICE_CARD,
    switch: `${SERVICE_CARD} .segmented-control-button`,
    views: SERVICE_TABS.map((key) => t(`dashboard.serviceAnalytics.tabs.${key}`))
  },
  {
    name: 'Downloads',
    card: DOWNLOADS_CARD,
    switch: `${DOWNLOADS_CARD} .rdl-view-switch .segmented-control-button`,
    views: DOWNLOADS_VIEWS.map((key) => t(`dashboard.downloadsPanel.${key}`))
  },
  {
    name: 'Peak Usage Hours',
    card: PEAK_USAGE_CARD,
    views: [t('widgets.peakUsageHours.title')]
  }
];

test(
  'the Service Analytics, Downloads and Peak Usage Hours cards keep at least 16 px between their control rows and their content',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const gaps = [];
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, SERVICE_CARD)),
          'the Dashboard never drew'
        );
        for (const { name, card, switch: views, views: labels } of CARDS) {
          for (const label of labels) {
            await resize(page, 1440);
            if (views) {
              await page.locator(views, { hasText: label }).first().click();
              await page.evaluate(settle);
            }
            for (const width of WIDTHS) {
              await resize(page, width);
              const where = `${width} px, ${name}, ${label}`;
              const found = await page.evaluate(controlGap, { scope: card, skip: NOT_A_CONTROL });
              assert.ok(found, `${where}: no control row with content under it was measured`);
              gaps.push({ where, ...found });
            }
          }
        }
      } finally {
        await context.close();
      }
      const line = ({ where, gap, from, to }) => `${where}: ${gap} px from ${from} to ${to}`;
      const wrong = gaps
        .filter(({ gap }) => gap < GAP_PX - 0.5)
        .map((each) => `${line(each)}, under ${GAP_PX} px`);
      assert.deepEqual(
        wrong,
        [],
        `a control row sits too close to the content under it:\n${wrong.join('\n')}`
      );
    })
);

// The Downloads card's list scrolls, so a scrolled row's content can sit right at the list's top
// edge: the gap from its last control row to the list's scroll box is the next step of the 8 px
// rhythm (design rule 11) above GAP_PX.
const LIST_GAP_PX = 24;
const DOWNLOADS_HEADER = `${DOWNLOADS_CARD} .rdl-header`;
const DOWNLOADS_LIST = `${DOWNLOADS_CARD} .rdl-scroll`;

/**
 * Runs in the page: the Downloads card's last control row bottom, its list's scroll box top, and
 * the top of the topmost row content a reader sees (a line of text or a picture, clipped at the
 * box's top edge). With `scrolled`, first scrolls the list by half its first row so that row is
 * cut by the box's top edge; `scrolls` says whether the list could scroll at all.
 */
const listGap = ({ header, list, skip, scrolled }) => {
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const controls = [
    ...globalThis.document
      .querySelector(header)
      .querySelectorAll('button, [role=radio], [role=combobox], select, input')
  ].filter((element) => drawn(element) && !element.matches(skip));
  const scroller = globalThis.document.querySelector(list);
  const viewport =
    [scroller, ...scroller.querySelectorAll('*')].find(
      (element) => element.scrollHeight > element.clientHeight + 1
    ) ?? scroller;
  const scrolls = viewport.scrollHeight > viewport.clientHeight + 1;
  if (scrolled && scrolls) {
    const firstRow = viewport.querySelector('.rdl-row');
    viewport.scrollTop = (firstRow?.offsetTop ?? 0) + (firstRow?.offsetHeight ?? 0) / 2;
  }
  const boxTop = scroller.getBoundingClientRect().top;
  const boxBottom = scroller.getBoundingClientRect().bottom;
  const seen = [...scroller.querySelectorAll('*')]
    .filter((element) => drawn(element) && !element.closest('[aria-hidden="true"]'))
    .filter(
      (element) =>
        element.matches('img, svg, canvas') ||
        [...element.childNodes].some(
          (node) => node.nodeType === globalThis.Node.TEXT_NODE && node.textContent.trim() !== ''
        )
    )
    .map((element) => element.getBoundingClientRect())
    .filter((box) => box.bottom > boxTop && box.top < boxBottom)
    .map((box) => Math.max(box.top, boxTop));
  return {
    controlBottom: Math.max(...controls.map((element) => element.getBoundingClientRect().bottom)),
    boxTop,
    contentTop: seen.length > 0 ? Math.min(...seen) : null,
    scrolls
  };
};

test(
  'the Dashboard Downloads card keeps 24 px between its last control row and its list, scrolled or not',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const wrong = [];
      const { context, page } = await openDemo(browser, { width: 1440 });
      try {
        assert.ok(
          await showTab(page, 'dashboard', showing(page, DOWNLOADS_CARD)),
          'the Dashboard never drew'
        );
        for (const key of DOWNLOADS_VIEWS) {
          const label = t(`dashboard.downloadsPanel.${key}`);
          await resize(page, 1440);
          await showCardTab(
            page,
            `${DOWNLOADS_CARD} .rdl-view-switch`,
            `dashboard.downloadsPanel.${key}`
          );
          for (const width of WIDTHS) {
            await resize(page, width);
            for (const scrolled of [false, true]) {
              const where = `${width} px, ${label}, ${scrolled ? 'scrolled' : 'unscrolled'}`;
              const found = await page.evaluate(listGap, {
                header: DOWNLOADS_HEADER,
                list: DOWNLOADS_LIST,
                skip: NOT_A_CONTROL,
                scrolled
              });
              await page.evaluate(settle);
              if (scrolled && !found.scrolls) {
                assert.ok(
                  key !== 'recent' || width < 1024,
                  `${where}: the Recent list does not scroll`
                );
                continue;
              }
              assert.ok(found.contentTop !== null, `${where}: the list shows no row content`);
              const box = Math.round((found.boxTop - found.controlBottom) * 10) / 10;
              const content = Math.round((found.contentTop - found.controlBottom) * 10) / 10;
              if (box < LIST_GAP_PX - 0.5 || content < LIST_GAP_PX - 0.5) {
                wrong.push(
                  `${where}: ${box} px to the list's box, ${content} px to the topmost row content, under ${LIST_GAP_PX} px`
                );
              }
            }
            await page.evaluate(
              (list) =>
                [
                  globalThis.document.querySelector(list),
                  ...globalThis.document.querySelector(list).querySelectorAll('*')
                ].forEach((element) => {
                  element.scrollTop = 0;
                }),
              DOWNLOADS_LIST
            );
          }
        }
      } finally {
        await context.close();
      }
      assert.deepEqual(
        wrong,
        [],
        `the Downloads card's list sits too close to its controls:\n${wrong.join('\n')}`
      );
    })
);
