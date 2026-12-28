import assert from 'node:assert/strict';
import {
  builtAppOrigin,
  declaredValue,
  english,
  fakeHub,
  server,
  settle,
  stripNulls,
  translator
} from './transpile-module.mjs';

const navigateToTab = declaredValue('src/utils/constants.ts', 'APP_EVENTS').NAVIGATE_TO_TAB;
// The labels the helpers here click and find, in the English the browser tests open the app in.
const t = translator('en');

/**
 * Asks the app to show `tab`, the way its own links between pages do, again until `shown()`
 * resolves true (the app listens for its tab links only once it has mounted), at most twenty
 * times, then settles. Without `shown` the link is sent once. Returns whether the tab showed.
 */
export const showTab = async (page, tab, shown = async () => true) => {
  let showed = false;
  for (let attempt = 0; attempt < 20 && !showed; attempt += 1) {
    await page.evaluate(
      ({ name, chosen }) =>
        globalThis.dispatchEvent(new globalThis.CustomEvent(name, { detail: { tab: chosen } })),
      { name: navigateToTab, chosen: tab }
    );
    showed = await shown();
  }
  await page.evaluate(settle);
  return showed;
};

/** Goes to the Dashboard and waits until nothing matches `selector`; fails when the old page stays. */
export const leaveTab = async (page, selector) => {
  await showTab(page, 'dashboard');
  await page.locator(selector).first().waitFor({ state: 'detached' });
};

/** Waits up to 1.5 s for `selector` on the page, for `showTab`. */
export const showing = (page, selector) => () =>
  page
    .locator(selector)
    .first()
    .waitFor({ state: 'attached', timeout: 1500 })
    .then(
      () => true,
      () => false
    );

/** Opens the app in a new page of `context` and shows `tab`, with `openTab`'s `route` and `shown`. */
export const addPage = async (context, { route, tab, shown }) => {
  const page = await context.newPage();
  await page.route('**/*', route);
  const hub = await fakeHub(page);
  await page.goto(`${builtAppOrigin}/`);
  const tabShown = typeof shown === 'string' ? showing(page, shown) : shown;
  if (!(await showTab(page, tab, tabShown))) {
    throw new Error(`the ${tab} tab never showed ${shown}`);
  }
  return { page, hub };
};

/**
 * Opens one tab of the built app (run `npm run build` first) in Chromium, the way the browser tests
 * of the Users page and of Management reach it: at `width` by 900 (390 by 844 on a phone), in UTC,
 * dark, at `deviceScaleFactor` when one is given, in `language`, with `stored` written to
 * localStorage before the app boots, every request answered by `route` (a `server` handler from
 * `transpile-module.mjs`) and the download hub faked. It sends the app's tab link to `tab` with
 * `showTab` until an element matching `shown` (a selector) is on the page, or until `shown()` (a
 * function) resolves true, then settles. With `fixedClock`, the page's time stands still from its
 * first draw (its timers still run): the header clock redraws every second and a new minute
 * changes its width, which would move the header row under a measure that spans the minute. With
 * `installedClock`, the page's time runs from now and the test can stop, step or jump it with
 * `page.clock`, which fires the timers that fall due; the faked hub sends no pings, so a step past
 * the app's server timeout drops the live connection. The caller closes the returned context;
 * `hub` is the faked hub.
 */
export const openTab = async (
  browser,
  { width, deviceScaleFactor, language, stored = {}, route, tab, shown, fixedClock, installedClock }
) => {
  const context = await browser.newContext({
    viewport: { width, height: width < 640 ? 844 : 900 },
    deviceScaleFactor,
    timezoneId: 'UTC',
    colorScheme: 'dark'
  });
  if (fixedClock) await context.clock.setFixedTime(Date.now());
  if (installedClock) await context.clock.install();
  await context.addInitScript(
    (entries) => {
      for (const [key, value] of Object.entries(entries)) {
        globalThis.localStorage.setItem(key, value);
      }
    },
    { lancache_language: language, ...stored }
  );
  return { context, ...(await addPage(context, { route, tab, shown })) };
};

const PHONE_WIDTHS = [320, 390];
const LANGUAGES = ['en', 'zh'];

/**
 * Opens `target` (`openTab`'s options) with `open` at each of `widths` (by default the two phone
 * widths) in each language, and hands `read` the page and its `translate`. Fails with every problem
 * the reads return.
 */
export const onPhones = async (
  browser,
  { open = openTab, target, read, widths = PHONE_WIDTHS }
) => {
  const problems = [];
  for (const width of widths) {
    for (const language of LANGUAGES) {
      const at = `${width} px, ${language}`;
      const { context, page } = await open(browser, { width, language, ...target });
      try {
        assert.equal(await page.evaluate(() => globalThis.innerWidth), width, `${at}: viewport`);
        const found = await read(page, translator(language));
        problems.push(...found.map((problem) => `${at}: ${problem}`));
      } finally {
        await context.close();
      }
    }
  }
  assert.deepEqual(problems, [], problems.join('\n'));
};

/** Opens the Users page with `openTab`'s options and waits for its list. */
export const openUsers = (browser, options) =>
  openTab(browser, { ...options, tab: 'users', shown: '.split-view ul.list-rows--items > li' });

/** Opens Management > Clients with `openTab`'s options and waits for its split view. */
export const openClients = (browser, options) =>
  openTab(browser, { ...options, tab: 'management', shown: '.clients-split' });

/**
 * On a phone, where a picked row covers the list with its pane, goes back to the list with the
 * Back to list button `translate` names; does nothing on a wide screen.
 */
export const showList = async (page, translate) => {
  const back = page.getByRole('button', { name: translate('user.panes.list.back'), exact: true });
  if (await back.isVisible()) {
    await back.click();
    await page.evaluate(settle);
  }
};

/** The list row titled `title`; on a wide screen it is on screen, so a click does not scroll. */
export const listRow = (page, title) =>
  page.locator('.split-view li > button', { has: page.getByText(title, { exact: true }) }).first();

/** The Management card (or the card inside one) whose title is `key` in the language of `translate`. */
export const managementCard = (page, key, translate = t) =>
  page
    .locator('.group.themed-border-radius', {
      has: page.getByText(translate(key), { exact: true })
    })
    .last();

/** The detail pane's setting row whose translated label has the key `key`. */
export const settingRow = (page, translate, key) =>
  page.locator('.split-view-detail .user-settings-field-row', {
    has: page.getByText(translate(key), { exact: true })
  });

/** The detail pane's Sharp corners row, found by its translated label. */
export const sharpCornersRow = (page, translate) =>
  settingRow(page, translate, 'user.guest.preferences.sharpCorners.label');

/**
 * The faked server of `stub` (defaulting to `answers()`), handing `method` requests for `path` to
 * `handle` (a Playwright route handler). Every other request falls through to `server(stub)`.
 */
export const answerRequest = (method, path, handle, stub = answers()) => {
  const base = server(stub);
  return async (route) => {
    const request = route.request();
    if (request.method() === method && new URL(request.url()).pathname === path) {
      return handle(route);
    }
    return base(route);
  };
};

/** `answerRequest` for the GET requests of `path`. */
export const answerGet = (path, handle, stub) => answerRequest('GET', path, handle, stub);

/** Answers a save the way the server refuses it when `current` was stored since the page read it. */
export const refuseSave = (route, current) =>
  route.fulfill({ status: 409, json: stripNulls({ error: 'changed-elsewhere', current }) });

/** The button of `dialog` that gives the typed values back after a refused save. */
export const putBackButton = (dialog) =>
  dialog.getByRole('button', { name: t('common.changedElsewhere.putBack') });

/**
 * The faked server of `stub`, answering the GET of `path` as `reads.mode` says when it arrives: at
 * once (`'now'`), 500 ms late (`'late'`) or with a 503 (`'fail'`). Every write is answered 503 by
 * `server`.
 */
export const lateServer = (stub, path, reads) =>
  answerGet(
    path,
    async (route) => {
      if (reads.mode === 'fail') return route.fulfill({ status: 503, json: {} });
      if (reads.mode === 'late') await new Promise((resolve) => setTimeout(resolve, 500));
      return route.fulfill({ json: stub[path] });
    },
    stub
  );

/**
 * Polls `check` (sync or async) every 50 ms for up to 10 s; fails with `message` if it never
 * returns true. Counts time in Node, so it keeps running while a page clock is paused.
 */
export const waitFor = async (check, message) => {
  for (let attempt = 0; attempt < 200; attempt += 1) {
    if (await check()) return;
    await new Promise((resolve) => setTimeout(resolve, 50));
  }
  assert.fail(message);
};

/** Waits until the page's next read of `path` has been answered with `status`. */
export const nextRead = (page, path, status) =>
  page.waitForResponse(
    (response) => new URL(response.url()).pathname === path && response.status() === status
  );

/** Answers a request the way a server with a fault does. */
export const failed = (route) => route.fulfill({ status: 500, json: {} });

/** Whether a person can press `button`: it is drawn and not switched off. */
export const canPress = async (button) => (await button.isVisible()) && (await button.isEnabled());

/**
 * Picks the split view's list row titled `title`, going back to the list first on a phone with
 * `showList` and `translate`, then settles.
 */
export const pickRow = async (page, translate, title) => {
  await showList(page, translate);
  await listRow(page, title).click();
  await page.evaluate(settle);
};

/**
 * Chooses the split view's list filter whose label has the key `filterKey`, going back to the list
 * first on a phone, then settles.
 */
export const pickFilter = async (page, translate, filterKey) => {
  await showList(page, translate);
  await page
    .locator('.split-view .segmented-control-button', { hasText: translate(filterKey) })
    .first()
    .click();
  await page.evaluate(settle);
};

/** Picks the list row titled `title`, after the list filter `filterKey` when one is given. */
export const openPane = async (page, translate, title, filterKey = null) => {
  if (filterKey !== null) await pickFilter(page, translate, filterKey);
  await pickRow(page, translate, title);
};

/** The visible detail pane of the split view. */
export const detail = (page) => page.locator('.split-view-detail').locator('visible=true').first();

/**
 * Picks the item `item`, its words filled with `values`, in the menu that the button `button` opens
 * in the part `within(page)` of the page.
 */
export const fromMenu =
  (within, button) =>
  (item, values) =>
  async ({ page }) => {
    await within(page)
      .getByRole('button', { name: t(button), exact: true })
      .first()
      .click();
    await page.evaluate(settle);
    await page.getByText(english(item, values), { exact: true }).last().click();
  };

/** `fromMenu` for the menu of the split view's detail pane. */
export const fromPaneMenu = fromMenu(
  (page) => page.locator('.split-view-detail'),
  'common.moreActions'
);

/** `fromMenu` for the menu of the Management card titled `card`. */
export const fromCardMenu = (card, item, values) =>
  fromMenu((page) => managementCard(page, card), 'management.actions.menuLabel')(item, values);

// An open menu or dropdown, wherever the app portals it.
export const POPUP = '.am-dropdown, .ed-dropdown, [role="menu"], [role="listbox"]';

/**
 * Runs in the page: the open popups, and the items of the first one (each marked `mark` with its
 * index) with whether an item opens a popup of its own, its `aria-pressed` value, and whether it
 * sits in one of the menu's labeled groups of choices.
 */
export const openMenu = ({ popup, mark }) => {
  const items = 'button, [role^="menuitem"], [role="option"], [role="radio"]';
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  globalThis.document
    .querySelectorAll(`[${mark}^="item-"]`)
    .forEach((element) => element.removeAttribute(mark));
  const menus = [...globalThis.document.querySelectorAll(popup)]
    .filter(drawn)
    .filter((element) => !element.parentElement.closest(popup));
  const found = menus[0]
    ? [...menus[0].querySelectorAll(items)].filter(
        (element) => drawn(element) && !element.parentElement.closest(items)
      )
    : [];
  found.forEach((element, index) => element.setAttribute(mark, `item-${index}`));
  return {
    menus: menus.length,
    items: found.map((element) => ({
      name: element.getAttribute('aria-label') ?? element.textContent.trim(),
      nested:
        element.matches('.ed-trigger') ||
        (element.hasAttribute('aria-haspopup') &&
          element.getAttribute('aria-haspopup') !== 'false'),
      pressed: element.getAttribute('aria-pressed'),
      grouped: element.closest('.action-menu-group') !== null
    }))
  };
};

/**
 * Runs in the page: the card's header controls other than its tabs and help button (each marked
 * `mark` with its index), and the names of the controls in the card that start below the tab row.
 */
export const headerControls = ({ card, header, tabRow, skip, mark }) => {
  const controls = 'button, select, input, [role="radio"], [role="combobox"]';
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const outer = (element) =>
    drawn(element) && !element.parentElement.closest(controls) && !element.matches(skip);
  const name = (element) => element.getAttribute('aria-label') ?? element.textContent.trim();
  globalThis.document
    .querySelectorAll(`[${mark}]`)
    .forEach((element) => element.removeAttribute(mark));
  const panel = globalThis.document.querySelector(card);
  const head = globalThis.document.querySelector(header);
  const tabs = [...head.querySelectorAll(tabRow)].filter(drawn);
  const tabBottom = Math.max(...tabs.map((element) => element.getBoundingClientRect().bottom));
  const settings = [...head.querySelectorAll(controls)]
    .filter(outer)
    .filter((element) => !element.closest(tabRow) && !element.matches('[role="radio"]'));
  settings.forEach((element, index) => element.setAttribute(mark, `button-${index}`));
  const below = [...panel.querySelectorAll(controls)]
    .filter(outer)
    .filter((element) => element.getBoundingClientRect().top >= tabBottom - 1)
    .map(name);
  return { settings: settings.map(name), tabsFound: tabs.length > 0, below };
};

/**
 * Runs in the page: the toolbar's right-hand controls (each marked `mark` with its index), the
 * toolbar's height, the search field's height, the gap from the toolbar to the next block, and
 * each control's box measured from the toolbar's top left corner.
 */
export const toolbarControls = ({ searchRow, toolbar, skip, mark }) => {
  const controls = 'button, select, input, [role="radio"], [role="combobox"]';
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  globalThis.document
    .querySelectorAll(`[${mark}]`)
    .forEach((element) => element.removeAttribute(mark));
  const row = globalThis.document.querySelector(searchRow);
  const card = row.closest(toolbar);
  const right = [...card.querySelectorAll(controls)].filter(
    (element) =>
      drawn(element) && !element.parentElement.closest(controls) && !element.matches(skip)
  );
  right.forEach((element, index) => element.setAttribute(mark, `button-${index}`));
  const cardBox = card.getBoundingClientRect();
  // The first drawn block after the toolbar (the pagination bar or the list; a hidden view is not).
  let next = card.nextElementSibling;
  while (next && !drawn(next)) next = next.nextElementSibling;
  const below = next?.getBoundingClientRect();
  return {
    names: right.map((element) => element.getAttribute('aria-label') ?? element.textContent.trim()),
    heights: right.map((element) => element.getBoundingClientRect().height),
    toolbarHeight: cardBox.height,
    searchHeight: row.querySelector('input')?.getBoundingClientRect().height ?? 0,
    gap: below ? below.top - cardBox.bottom : null,
    boxes: right.map((element) => {
      const box = element.getBoundingClientRect();
      return {
        x: box.left - cardBox.left,
        y: box.top - cardBox.top,
        width: box.width,
        height: box.height
      };
    })
  };
};

/** Clicks the settings button `trigger` (a locator) and returns what `openMenu` read of the menu. */
export const clickSettings = async (page, trigger, mark) => {
  await trigger.click();
  await page.evaluate(settle);
  return page.evaluate(openMenu, { popup: POPUP, mark });
};

/**
 * Runs in the page, after `openMenu` marked the open menu's items: the panel's shadow and fill, the
 * theme's selected text color, and each item's height, fill, `aria-pressed`, drawn icons, distance
 * from the panel's left edge, the gap between its last icon and its right end, where its text
 * starts and how many drawn icons sit before its text; and, in `box`, the panel's size, padding,
 * border and corner radius, with each item's width, its distance from the panel's top and where
 * its text starts measured from the panel's left edge.
 */
export const menuLook = ({ popup, mark }) => {
  const style = (element) => globalThis.getComputedStyle(element);
  const panel = [...globalThis.document.querySelectorAll(popup)].find((element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0 && !element.parentElement.closest(popup);
  });
  const panelBox = panel.getBoundingClientRect();
  const probe = globalThis.document.createElement('span');
  probe.style.color = 'var(--theme-selected-text)';
  panel.appendChild(probe);
  const selectedText = style(probe).color;
  probe.remove();
  const items = [...panel.querySelectorAll(`[${mark}^="item-"]`)].map((element) => {
    const rect = element.getBoundingClientRect();
    const icons = [...element.querySelectorAll('svg')].filter((icon) => {
      const box = icon.getBoundingClientRect();
      return box.width > 0 && box.height > 0;
    });
    const walker = globalThis.document.createTreeWalker(element, globalThis.NodeFilter.SHOW_TEXT);
    let text = walker.nextNode();
    while (text && text.textContent.trim() === '') text = walker.nextNode();
    const range = globalThis.document.createRange();
    if (text) range.selectNodeContents(text);
    const textLeft = text ? range.getBoundingClientRect().left : null;
    return {
      name: element.getAttribute('aria-label') ?? element.textContent.trim(),
      height: rect.height,
      fill: style(element).backgroundColor,
      pressed: element.getAttribute('aria-pressed'),
      iconColors: icons.map((icon) => style(icon).color),
      leftInset: rect.left - panelBox.left,
      lastIconGap: icons.length
        ? rect.right - icons[icons.length - 1].getBoundingClientRect().right
        : null,
      textLeft,
      leadingIcons: icons.filter(
        (icon) => textLeft !== null && icon.getBoundingClientRect().right <= textLeft
      ).length
    };
  });
  const panelStyle = style(panel);
  return {
    shadow: panelStyle.boxShadow,
    fill: panelStyle.backgroundColor,
    selectedText,
    items,
    box: {
      width: panelBox.width,
      height: panelBox.height,
      padding: panelStyle.padding,
      border: `${panelStyle.borderTopWidth} ${panelStyle.borderTopStyle}`,
      radius: panelStyle.borderTopLeftRadius,
      items: [...panel.querySelectorAll(`[${mark}^="item-"]`)].map((element, index) => {
        const rect = element.getBoundingClientRect();
        return {
          width: rect.width,
          top: rect.top - panelBox.top,
          textInset: items[index].textLeft === null ? null : items[index].textLeft - panelBox.left
        };
      })
    }
  };
};

/**
 * Runs in the page: in the open menu, the scroll box each item scrolls in (by its index among the
 * menu's scrolling boxes, -1 for none), and the right edge of each drawn check mark.
 */
export const menuScrollsAndChecks = ({ popup }) => {
  const drawn = (element) => {
    const box = element.getBoundingClientRect();
    return box.width > 0 && box.height > 0;
  };
  const menu = [...globalThis.document.querySelectorAll(popup)]
    .filter(drawn)
    .find((element) => !element.parentElement.closest(popup));
  if (!menu) return null;
  const scrolls = [menu, ...menu.querySelectorAll('*')].filter((element) => {
    const overflow = globalThis.getComputedStyle(element).overflowY;
    return (
      (overflow === 'auto' || overflow === 'scroll') &&
      element.scrollHeight > element.clientHeight + 1
    );
  });
  const items = [...menu.querySelectorAll('button')].filter(drawn);
  const scrollOf = (item) => scrolls.findIndex((box) => box.contains(item));
  return {
    scrolls: scrolls.length,
    items: items.map((item) => ({ name: item.textContent.trim(), scroll: scrollOf(item) })),
    checks: items
      .filter((item) => item.getAttribute('aria-pressed') === 'true')
      .map((item) => ({
        name: item.textContent.trim(),
        right: [...item.querySelectorAll('svg')].map((icon) => icon.getBoundingClientRect().right)
      }))
      .filter(({ right }) => right.length > 0)
      .map(({ name, right }) => ({ name, right: Math.round(Math.max(...right) * 10) / 10 }))
  };
};

/**
 * Runs in the page: marks the drawn menu buttons `trigger` finds in the region (`scope`, or its
 * closest `around` when given) as `trigger-<index>` and returns their names.
 */
export const markTriggers = ({ scope, around, trigger, mark }) => {
  globalThis.document
    .querySelectorAll(`[${mark}^="trigger-"]`)
    .forEach((element) => element.removeAttribute(mark));
  const start = globalThis.document.querySelector(scope);
  const region = around ? start?.closest(around) : start;
  const found = region
    ? [...region.querySelectorAll(trigger)].filter((element) => {
        const box = element.getBoundingClientRect();
        return box.width > 0 && box.height > 0;
      })
    : [];
  found.forEach((element, index) => element.setAttribute(mark, `trigger-${index}`));
  return found.map((element) => element.getAttribute('aria-label') ?? element.textContent.trim());
};

/**
 * Runs in the page: the open tooltip's box and text, and the card's and viewport's widths; `null`
 * when no tooltip is drawn.
 */
export const openTooltip = (card) => {
  const box = [...globalThis.document.querySelectorAll('.tooltip-edge, .tooltip-overlay')].find(
    (element) => element.getBoundingClientRect().width > 0
  );
  const panel = globalThis.document.querySelector(card).getBoundingClientRect();
  if (!box) return null;
  const drawn = box.getBoundingClientRect();
  const lineHeight = parseFloat(globalThis.getComputedStyle(box).lineHeight);
  return {
    text: box.innerText.trim(),
    left: Math.round(drawn.left),
    right: Math.round(drawn.right),
    width: Math.round(drawn.width),
    lines: Math.round(
      (drawn.height -
        parseFloat(globalThis.getComputedStyle(box).paddingTop) -
        parseFloat(globalThis.getComputedStyle(box).paddingBottom)) /
        lineHeight
    ),
    overflows: box.scrollWidth > box.clientWidth + 1,
    cardWidth: Math.round(panel.width),
    viewport: globalThis.innerWidth
  };
};

/** The header's status dot triggers in the desktop layout. */
export const desktopDots = (page) =>
  page.locator('header .hidden.md\\:flex .header-status-dot-trigger');

/**
 * Tabs from the start of the header to `trigger`, asserts it shows a focus ring of at least 2 px
 * under `:focus-visible`, and returns the text of the tooltip that focus opens.
 */
export const readTooltipOnFocus = async (page, trigger) => {
  await page.evaluate(() => {
    const start = globalThis.document.querySelector('header');
    if (start instanceof globalThis.HTMLElement) {
      start.setAttribute('tabindex', '-1');
      start.focus();
      start.removeAttribute('tabindex');
    }
  });
  await tabTo(page, trigger, 26);
  const focused = await trigger.evaluate((el) => ({
    focusVisible: el.matches(':focus-visible'),
    outlineStyle: globalThis.getComputedStyle(el).outlineStyle,
    outlineWidth: parseFloat(globalThis.getComputedStyle(el).outlineWidth)
  }));
  assert.ok(focused.focusVisible, 'focused dot trigger did not match :focus-visible');
  assert.notEqual(focused.outlineStyle, 'none', 'focused dot trigger has no focus ring');
  assert.ok(focused.outlineWidth >= 2, `expected focus ring >= 2px, got ${focused.outlineWidth}`);
  const tooltip = page.locator('.tooltip-edge, .tooltip-overlay').last();
  await tooltip.waitFor({ state: 'visible', timeout: 3000 });
  return (await tooltip.innerText()).trim();
};

/** Opens the dropdown of `trigger` and picks its first option that holds `label`, then settles. */
export const pickOption = async (page, trigger, label) => {
  await trigger.click();
  await page.evaluate(settle);
  await page.locator('.ed-dropdown [role="option"]', { hasText: label }).first().click();
  await page.evaluate(settle);
};

/** Clicks the tab of the card `card` whose English label key is `key`, falling back to its dropdown below 640 px. */
export const showCardTab = async (page, card, key) => {
  const label = t(key);
  const segment = page.locator(`${card} .segmented-control-button`, { hasText: label }).first();
  if (await segment.isVisible().catch(() => false)) {
    await segment.click();
  } else {
    const trigger = page.locator(`${card} .ed-trigger`).first();
    if (await trigger.isVisible().catch(() => false)) {
      await pickOption(page, trigger, label);
    } else {
      await segment.click();
    }
  }
  await page.evaluate(settle);
};

/** Closes any open menu. */
export const closeMenu = async (page) => {
  await page.keyboard.press('Escape');
  await page.evaluate(settle);
};

/** Resolves true when `locator` is the document's active element. */
export const isFocused = (locator) =>
  locator.evaluate((el) => el === globalThis.document.activeElement);

/** Presses Tab until `target` has the focus, so `:focus-visible` matches; fails after `maxTabs` presses. */
export const tabTo = async (page, target, maxTabs = 80) => {
  for (let step = 0; step < maxTabs; step += 1) {
    await page.keyboard.press('Tab');
    if (await isFocused(target)) return;
  }
  assert.fail(`Tab did not reach ${target} within ${maxTabs} presses`);
};

/** The keys of the Dashboard's cards, in the order the page draws them. */
export const cardOrder = (page) =>
  page.evaluate(() =>
    [...globalThis.document.querySelectorAll('[data-card-key]')].map((card) => card.dataset.cardKey)
  );

/** Describes the page's active element for focus failure messages. */
export const activeLabel = (page) =>
  page.evaluate(() => {
    const el = globalThis.document.activeElement;
    return `${el?.tagName ?? 'NONE'}.${String(el?.className ?? '').slice(0, 60)} (${el?.getAttribute('aria-label') ?? el?.textContent?.trim().slice(0, 30) ?? ''})`;
  });

/** Waits up to 1 s for no element to match `selector`, leaving any assertion to the caller. */
export const waitGone = (page, selector) =>
  page
    .waitForFunction((sel) => globalThis.document.querySelectorAll(sel).length === 0, selector, {
      timeout: 1000
    })
    .catch(() => undefined);

/** Waits up to 5 s until the page holds `count` dialogs; fails when it does not. */
export const waitForDialogClosed = async (page, count = 0) => {
  await page.waitForFunction(
    (expected) => globalThis.document.querySelectorAll('[role="dialog"]').length === expected,
    count,
    { timeout: 5000 }
  );
};

/** Sets the viewport to `width`, 844 px tall on a phone and 900 px otherwise, then settles. */
export const resize = async (page, width) => {
  await page.setViewportSize({ width, height: width < 640 ? 844 : 900 });
  await page.evaluate(settle);
};

/**
 * Runs in the page right before a pick. Records the box and opacity of every drawn element outside
 * the detail pane, then samples the detail rail's opacity on every frame for 300 ms, the loading
 * placeholders in the detail on every frame for 1 s, and those boxes every 50 ms for 1 s, into
 * `globalThis.pickWatch`. The rail is queried each frame, since a remounted scroller replaces it; a
 * missing rail counts as opacity 0.
 */
export const watchPick = () => {
  const document = globalThis.document;
  const nearestHalf = (value) => Math.round(value * 2) / 2;
  const label = (element) =>
    [element.tagName.toLowerCase(), ...(element.getAttribute('class') ?? '').split(/\s+/)]
      .filter(Boolean)
      .slice(0, 4)
      .join('.');
  const path = (element) =>
    [element, element.parentElement, element.parentElement?.parentElement]
      .filter(Boolean)
      .map(label)
      .join(' < ');
  const boxOf = (element) => {
    const rect = element.getBoundingClientRect();
    return {
      left: nearestHalf(rect.left),
      top: nearestHalf(rect.top),
      width: nearestHalf(rect.width),
      height: nearestHalf(rect.height),
      opacity: globalThis.getComputedStyle(element).opacity
    };
  };
  // An element that runs an endless animation of its own (the header logo) moves whether or not
  // anything is picked, so it and what it holds are left out.
  const looping = document
    .getAnimations()
    .filter((animation) => animation.effect?.getComputedTiming().endTime === Infinity)
    .map((animation) => animation.effect.target)
    .filter(Boolean);
  const outside = () => {
    const detail = document.querySelector('.split-view-detail');
    return [...document.body.querySelectorAll('*')].filter(
      (element) =>
        element !== detail &&
        !detail?.contains(element) &&
        !looping.some((target) => target.contains(element)) &&
        element.getClientRects().length > 0
    );
  };
  const nodes = outside();
  const before = nodes.map(boxOf);
  const watch = {
    railMin: Infinity,
    railFrames: 0,
    loadingFrames: 0,
    moved: [],
    appeared: 0,
    disappeared: 0,
    finished: false
  };
  globalThis.pickWatch = watch;
  const started = globalThis.performance.now();
  const sampleFrame = () => {
    const elapsed = globalThis.performance.now() - started;
    if (elapsed < 300) {
      const rail = document.querySelector('.split-view-detail .csb-track--rail');
      watch.railMin = Math.min(
        watch.railMin,
        rail ? Number(globalThis.getComputedStyle(rail).opacity) : 0
      );
      watch.railFrames += 1;
    }
    if (document.querySelector('.split-view-detail .skeleton-shimmer')) watch.loadingFrames += 1;
    if (elapsed < 1000) globalThis.requestAnimationFrame(sampleFrame);
  };
  globalThis.requestAnimationFrame(sampleFrame);
  const reported = new Set();
  const timer = globalThis.setInterval(() => {
    const live = new Set(outside());
    watch.disappeared = Math.max(
      watch.disappeared,
      nodes.filter((element) => !live.has(element)).length
    );
    watch.appeared = Math.max(
      watch.appeared,
      [...live].filter((element) => !nodes.includes(element)).length
    );
    nodes.forEach((element, index) => {
      if (!live.has(element) || reported.has(element) || watch.moved.length >= 10) return;
      const now = boxOf(element);
      if (JSON.stringify(now) === JSON.stringify(before[index])) return;
      reported.add(element);
      watch.moved.push(
        `${path(element)} ${JSON.stringify(before[index])} -> ${JSON.stringify(now)}`
      );
    });
    if (globalThis.performance.now() - started < 1000) return;
    globalThis.clearInterval(timer);
    watch.finished = true;
  }, 50);
};

const ownSessionId = '7822aea4-66f6-4a1a-891c-3473a6fd64a5';

/** The main admin `answers` signs in as; its own session row on the Users page carries this title. */
export const adminName = 'uitest-admin';

/** The fields of `/api/auth/status` that make the page's reader a guest. */
export const GUEST = { sessionType: 'guest', accountId: null, isMainAdmin: false };

/** The fields of `/api/auth/status` that make the page's reader a visitor who is signed out. */
export const SIGNED_OUT = {
  isAuthenticated: false,
  sessionType: null,
  sessionId: null,
  accountId: null,
  isMainAdmin: false,
  expiresAt: null
};

/** `stub` as the reader `account`, fields of `/api/auth/status`, gets it. */
export const readBy = (stub, account) => ({
  ...stub,
  '/api/auth/status': { ...stub['/api/auth/status'], ...account }
});

/** Opens the Events page of an install without events for the reader `account`. */
export const openEvents = (browser, account = {}) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    route: server(readBy({ ...answers(), '/api/events': [], '/api/events/active': [] }, account)),
    tab: 'events',
    shown: '.calendar-controls'
  });

/** Picks the time range `range` in the header of the page. */
export const pickRange = async (page, range) => {
  await page.getByRole('button', { name: t('common.timeFilter.title'), exact: true }).click();
  await page.evaluate(settle);
  await page
    .locator('.ed-option')
    .filter({ hasText: t(`common.timeFilter.options.${range}.description`) })
    .click();
};

/** `value` with one digit after the point, for a size in a message. */
export const tenths = (value) => Math.round(value * 10) / 10;

/** The Management page's section ids, in the order its navigation lists them. */
export const sectionIds = [
  'settings',
  'integrations',
  'storage',
  'data',
  'schedules',
  'preferences',
  'clients',
  'prefill-sessions',
  'status-check'
];

const preferences = {
  selectedTheme: 'dark-default',
  sharpCorners: false,
  disableFocusOutlines: true,
  disableTooltips: false,
  picsAlwaysVisible: false,
  disableStickyNotifications: false,
  useLocalTimezone: false,
  useUtcTimezone: false,
  use24HourFormat: true,
  showDatasourceLabels: true
};

/**
 * The API answers, for `server`, of the Users page and Management > Clients with a Save bar in
 * every pane the split view checks pick: signed in as the main admin `adminName` with sign-in on,
 * its own session, guest access on, one prefill rule for any address and one nicknamed client
 * `uitest-desk`. The times are counted from the moment of the call.
 */
export const answers = () => {
  const now = Date.now();
  const at = (seconds) => new Date(now + seconds * 1000).toISOString();
  return {
    '/api/auth/status': {
      isAuthenticated: true,
      authenticationEnabled: true,
      accountMode: 'password',
      authenticationSetupRequired: false,
      sessionType: 'admin',
      sessionId: ownSessionId,
      accountId: 'account-admin',
      isMainAdmin: true,
      expiresAt: at(86400 * 20),
      guestAccessEnabled: true,
      guestDurationHours: 6,
      loginServices: [],
      incompleteLoginServices: [],
      ownerLoginServices: [],
      hasData: true,
      hasBeenInitialized: true,
      hasDataLoaded: true
    },
    '/api/system/setup': {
      isCompleted: true,
      hasProcessedLogs: true,
      needsPostgresCredentials: false,
      accountExists: true,
      mainAdminRecoveryAvailable: false,
      currentSetupStep: null,
      dataSourceChoice: null,
      completedPlatforms: null,
      mode: 'embedded'
    },
    '/api/system/config': {
      cachePath: '/cache',
      logsPath: '/logs',
      dataPath: '/data',
      cacheDeleteMode: 'preserve',
      steamAuthMode: 'anonymous',
      timeZone: 'UTC',
      cacheWritable: true,
      logsWritable: true,
      dataSources: [
        {
          name: 'default',
          cachePath: '/cache',
          logsPath: '/logs',
          cacheWritable: true,
          logsWritable: true,
          enabled: true
        }
      ]
    },
    '/api/user-preferences': {
      ...preferences,
      refreshRate: null,
      refreshRateLocked: null,
      allowedTimeFormats: null
    },
    '/api/sessions': {
      sessions: [
        {
          id: ownSessionId,
          sessionType: 'admin',
          username: adminName,
          accountId: 'account-admin',
          accountDeleted: false,
          ipAddress: '192.168.1.20',
          userAgent:
            'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) ' +
            'Chrome/131.0.0.0 Safari/537.36',
          createdAt: at(-86400),
          lastSeenAt: at(-10),
          expiresAt: at(86400 * 20),
          isExpired: false,
          isRevoked: false,
          revokedAt: null,
          isCurrentSession: true,
          isSharedSession: false,
          signedOut: false,
          prefillEnabled: false,
          steamPrefillEnabled: false,
          epicPrefillEnabled: false,
          battlenetPrefillEnabled: false,
          riotPrefillEnabled: false,
          xboxPrefillEnabled: false
        }
      ],
      pagination: { totalPages: 1, totalCount: 1, page: 1 },
      historySessions: []
    },
    [`/api/user-preferences/session/${ownSessionId}`]: preferences,
    '/api/accounts': [
      {
        id: 'account-admin',
        username: adminName,
        role: 'admin',
        isMainAdmin: true,
        isDisabled: false,
        createdAtUtc: at(-86400 * 120),
        lastLoginAtUtc: at(-3600)
      }
    ],
    '/api/auth/guest/config': { durationHours: 6, isLocked: false },
    '/api/auth/guest/config/duration': {
      durationHours: 6,
      source: 'default',
      canEdit: true,
      envVarValue: 6
    },
    '/api/themes/preferences/guest': { themeId: 'dark-default' },
    '/api/themes': [],
    '/api/system/default-guest-refresh-rate': { refreshRate: 'STANDARD', locked: false },
    '/api/system/default-guest-preferences': {
      useLocalTimezone: true,
      useUtcTimezone: false,
      use24HourFormat: true,
      sharpCorners: false,
      disableTooltips: false,
      showDatasourceLabels: true,
      allowedTimeFormats: ['server-24h', 'server-12h', 'local-24h', 'local-12h', 'utc']
    },
    '/api/auth/guest/prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/epic-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/battlenet-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/riot-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/auth/guest/xbox-prefill/config': { enabledByDefault: false, durationHours: 2 },
    '/api/stats/exclusions': {
      ips: [],
      rules: [{ ip: '', mode: 'exclude', traffic: 'prefill', services: [] }],
      unmeasuredPrefillPlatforms: []
    },
    '/api/client-groups': [
      {
        id: 1,
        nickname: 'uitest-desk',
        separateMemberRows: false,
        createdAtUtc: at(-86400 * 10),
        memberIps: ['192.168.1.30']
      }
    ],
    '/api/stats/clients': [],
    // No prefill session runs, so the header draws no prefill health dot.
    '/api/prefill-admin/sessions/active': []
  };
};

/** A saved Cache Size scan, as GET /api/cache/size returns it. */
export const savedScan = {
  totalBytes: 4096,
  totalFiles: 18,
  totalDirectories: 3,
  hexDirectories: 2,
  scanDurationMs: 40,
  formattedSize: '4 KB',
  timestamp: '2026-11-19T12:00:00Z',
  isCached: true,
  estimatedDeletionTimes: {
    preserveSeconds: 1,
    fullSeconds: 1,
    rsyncSeconds: 1,
    preserveFormatted: '1s',
    fullFormatted: '1s',
    rsyncFormatted: '1s'
  }
};

/** The session id of the guest `withGuest` signs in. */
export const GUEST_SESSION = '4a6c8e0b-2d4f-4a6c-9e0b-000000000001';

/** `answers()` with one guest signed in beside the admin, whose stored preferences hold `stored`. */
export const withGuest = (stored = {}) => {
  const stub = answers();
  const [own] = stub['/api/sessions'].sessions;
  stub['/api/sessions'] = {
    ...stub['/api/sessions'],
    sessions: [
      own,
      {
        ...own,
        id: GUEST_SESSION,
        sessionType: 'guest',
        username: null,
        accountId: null,
        isCurrentSession: false,
        ipAddress: '192.168.2.10'
      }
    ],
    pagination: { totalPages: 1, totalCount: 2, page: 1 }
  };
  stub[`/api/user-preferences/session/${GUEST_SESSION}`] = {
    ...stub['/api/user-preferences'],
    ...stored
  };
  return stub;
};

/** The second client `withLivingRoom` adds. */
export const LIVING_ROOM = 'Living Room PC';

/**
 * Runs in the page: the tallest strip, through the middle of `element`, where a tap lands on
 * `element` (or on something inside it). A control can draw a small box and still take taps
 * across a larger area around it.
 */
export const tapHeight = (element) => {
  const document = globalThis.document;
  element.scrollIntoView({ block: 'center', inline: 'nearest' });
  const box = element.getBoundingClientRect();
  const x = box.left + box.width / 2;
  const middle = box.top + box.height / 2;
  const lands = (y) => {
    const hit = document.elementFromPoint(x, y);
    return hit !== null && (hit === element || element.contains(hit));
  };
  let top = middle;
  while (top > middle - 40 && lands(top - 0.5)) top -= 0.5;
  let bottom = middle;
  while (bottom < middle + 40 && lands(bottom + 0.5)) bottom += 0.5;
  return { drawn: box.height, taps: bottom - top + 0.5 };
};

/** Runs in the page: whether a press on the middle of `entry` reaches it. */
export const takesPress = (entry) => {
  const { left, top, width, height } = entry.getBoundingClientRect();
  const hit = globalThis.document.elementFromPoint(left + width / 2, top + height / 2);
  return hit !== null && entry.contains(hit);
};

/** The name, drawn height and tap height of every drawn control `controls` finds. */
export const measureTaps = async (controls) => {
  const measured = [];
  for (const control of await controls.filter({ visible: true }).all()) {
    const name = await control.evaluate((element) =>
      (element.getAttribute('aria-label') ?? element.innerText).replace(/\s+/g, ' ').trim()
    );
    measured.push({ name, ...(await control.evaluate(tapHeight)) });
  }
  return measured;
};

/** `answers()` with a second client, `LIVING_ROOM`, at two addresses. */
export const withLivingRoom = () => {
  const stub = answers();
  stub['/api/client-groups'] = [
    ...stub['/api/client-groups'],
    {
      id: 2,
      nickname: LIVING_ROOM,
      separateMemberRows: false,
      createdAtUtc: new Date().toISOString(),
      memberIps: ['192.168.1.20', '192.168.1.21']
    }
  ];
  return stub;
};

export const STORAGE_STATE = {
  'management-active-section': 'storage',
  'management-cache-settings-expanded': 'true'
};

/**
 * Opens Management > Storage with Cache Settings expanded on `route` at `width`, once `shown` (by
 * default the slice-size control) is drawn.
 */
export const openStorage = async (
  browser,
  { width, route, shown = '[aria-label="Cache slice size"]' }
) => {
  const opened = await openTab(browser, {
    width,
    language: 'en',
    stored: STORAGE_STATE,
    route,
    tab: 'management',
    shown
  });
  const viewportWidth = await opened.page.evaluate(() => globalThis.innerWidth);
  assert.equal(viewportWidth, width, `viewport width ${viewportWidth} !== expected ${width}`);
  return opened;
};

/** The removal mode block: the group under its sub-label. */
export const removalModeBlock = (page) =>
  page
    .locator('div.space-y-3', {
      has: page.locator('p.mgmt-subhead', { hasText: t('management.cacheRemovalMode.label') })
    })
    .first();

export const epicMappings = (count = 25) =>
  Array.from({ length: count }, (_, index) => ({
    appId: `epic-app-${String(index + 1).padStart(3, '0')}`,
    name: `Epic Catalog Title ${index + 1}`,
    source: index % 2 === 0 ? 'mapping-login' : 'free-games',
    discoveredAtUtc: '2026-12-01T10:00:00Z',
    lastSeenAtUtc: '2026-12-07T08:00:00Z'
  }));

/** Clicks the page's Expand all button, named in the language of `translate`, then settles. */
export const expandAll = async (page, translate = t) => {
  await page
    .getByRole('button', { name: translate('management.gameDetection.expandAll'), exact: true })
    .first()
    .click();
  await page.evaluate(settle);
};

/** Goes to the Management section whose navigation label has the key `management.nav.<name>`, then settles. */
export const openSection = async (page, name) => {
  await page.getByRole('tab', { name: t(`management.nav.${name}`) }).click();
  await page.evaluate(settle);
};

/** The expand button of the collapsible section whose title has the English label key `titleKey`. */
export const sectionToggle = (page, titleKey) =>
  page
    .locator(`[role="button"]:has-text("${t(titleKey)}")`)
    .first()
    .locator('button[aria-expanded]')
    .first();

/** Expands the Epic daemon section of Management > Integrations and the Epic Game Library in it. */
export const expandEpicSections = async (page) => {
  const daemonToggle = sectionToggle(
    page,
    'management.sections.integrations.epicDaemonStatus.title'
  );
  await daemonToggle.scrollIntoViewIfNeeded();
  await daemonToggle.click();
  await page.evaluate(settle);
  const libraryToggle = sectionToggle(
    page,
    'management.sections.integrations.epicGameMappings.title'
  );
  await libraryToggle.waitFor({ state: 'visible', timeout: 5000 });
  await libraryToggle.scrollIntoViewIfNeeded();
  await libraryToggle.click();
  await page.locator('.data-table-row').first().waitFor({ state: 'visible', timeout: 5000 });
  await page.evaluate(settle);
};

/**
 * Opens Management > Integrations at `width` in `browser` (wrap it in `touchBrowser` for a phone)
 * in `theme` and expands the Epic Game Library.
 */
export const openEpicLibrary = async (browser, width, theme = 'dark-default') => {
  const mappings = epicMappings(25);
  const daemonTitle = 'management.sections.integrations.epicDaemonStatus.title';
  const base = answers();
  const opened = await openTab(browser, {
    width,
    language: 'en',
    stored: { 'management-active-section': 'integrations', selectedTheme: theme },
    route: server({
      ...base,
      '/api/user-preferences': { ...base['/api/user-preferences'], selectedTheme: theme },
      '/api/epic/game-mappings/auth-status': {
        isAuthenticated: true,
        canManage: true,
        canSignIn: false,
        canRecover: false,
        canLogout: true,
        displayName: 'TestUser'
      },
      '/api/epic/game-mappings': mappings,
      '/api/epic/game-mappings/stats': { totalGames: mappings.length }
    }),
    tab: 'management',
    shown: `[role="button"]:has-text("${t(daemonTitle)}")`,
    fixedClock: true
  });
  await expandEpicSections(opened.page);
  return opened;
};

/** `browser`, with every context it makes taking touch input, so `page.touchscreen` can tap. */
export const touchBrowser = (browser) => ({
  newContext: (options) => browser.newContext({ ...options, hasTouch: true })
});

/**
 * One-finger touch drag through CDP `Input.dispatchTouchEvent`: one `touchStart` at `(x, y)`, ten
 * `touchMove` steps ending at `(x + dx, y + dy)`, then `touchEnd`. `dy < 0` moves the finger up
 * (scrolling content down); `dx < 0` moves it left (a sideways swipe). Waits for momentum to settle
 * before returning.
 */
export const touchDrag = async (page, x, y, dy, dx = 0) => {
  const steps = 10;
  const cdp = await page.context().newCDPSession(page);
  try {
    await cdp.send('Input.dispatchTouchEvent', {
      type: 'touchStart',
      touchPoints: [{ x, y }]
    });
    for (let step = 1; step <= steps; step += 1) {
      await cdp.send('Input.dispatchTouchEvent', {
        type: 'touchMove',
        touchPoints: [{ x: x + (dx * step) / steps, y: y + (dy * step) / steps }]
      });
      await page.waitForTimeout(16);
    }
    await cdp.send('Input.dispatchTouchEvent', {
      type: 'touchEnd',
      touchPoints: []
    });
    await page.waitForTimeout(600);
  } finally {
    await cdp.detach();
  }
};

export const DRAG_PX = 200;
export const MIN_SCROLL_PX = 150;

/** Scrolls the page so `locator`'s bottom edge sits `px` above the viewport bottom, then settles. */
export const scrollBottomAbove = async (locator, px) => {
  await locator.evaluate((el, offset) => {
    globalThis.scrollBy({
      top: el.getBoundingClientRect().bottom - (globalThis.innerHeight - offset),
      behavior: 'instant'
    });
  }, px);
  await locator.page().evaluate(settle);
};

/**
 * Scrolls the page so element `index` (negative counts from the end) matching `selector` sits in
 * the lower or upper part of the viewport with room for a vertical touch drag in `direction`, and
 * returns the drag start coordinates and remaining page scroll room.
 */
export const scrollTargetIntoRoom = async (page, selector, index, direction) =>
  page.evaluate(
    ({ sel, idx, dir }) => {
      const nodes = [...globalThis.document.querySelectorAll(sel)].filter((node) => {
        const rect = node.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0;
      });
      if (nodes.length === 0) return null;
      const target = idx < 0 ? nodes.at(idx) : nodes[Math.min(idx, nodes.length - 1)];
      if (!target) return null;
      const docHeight = globalThis.document.documentElement.scrollHeight;
      const vh = globalThis.innerHeight;
      const maxScroll = Math.max(0, docHeight - vh);
      const rect = target.getBoundingClientRect();
      const targetDocY = rect.top + globalThis.scrollY + rect.height / 2;
      // Place target near the lower half when dragging finger up (so 200 px up stays in viewport),
      // or near the upper half when dragging finger down (so 200 px down stays in viewport).
      const desiredViewY = dir === 'up' ? Math.round(vh * 0.72) : Math.round(vh * 0.28);
      const desiredScroll = Math.max(0, Math.min(maxScroll, Math.round(targetDocY - desiredViewY)));
      globalThis.scrollTo(0, desiredScroll);
      const placed = target.getBoundingClientRect();
      const midY = placed.top + placed.height / 2;
      const y =
        dir === 'up'
          ? Math.round(Math.max(260, Math.min(vh - 80, midY)))
          : Math.round(Math.max(80, Math.min(vh - 260, midY)));
      return {
        x: Math.round(placed.left + Math.min(placed.width / 2, 120)),
        y,
        scrollY: Math.round(globalThis.scrollY),
        roomBelow: Math.round(maxScroll - globalThis.scrollY),
        roomAbove: Math.round(globalThis.scrollY)
      };
    },
    { sel: selector, idx: index, dir: direction }
  );

/**
 * Asserts that a 200 px vertical touch drag starting on a row matching `rowSelector` moves the
 * page at least 150 px in both directions, including from the last rendered row.
 */
export const assertDragsScrollPage = async (page, rowSelector, label) => {
  const count = await page.locator(rowSelector).count();
  assert.ok(count >= 4, `${label}: expected at least 4 rows (${rowSelector}), got ${count}`);

  // Pick a row with room below for a finger-up drag (scrolls page down).
  let upPoint = null;
  for (const idx of [Math.floor(count / 2), 2, 0]) {
    const candidate = await scrollTargetIntoRoom(page, rowSelector, idx, 'up');
    if (candidate && candidate.roomBelow >= MIN_SCROLL_PX + 50) {
      upPoint = candidate;
      break;
    }
  }
  assert.ok(upPoint, `${label}: no row positioned with room to scroll page down`);
  await page.evaluate(settle);
  const beforeUp = await page.evaluate(() => Math.round(globalThis.scrollY));
  await touchDrag(page, upPoint.x, upPoint.y, -DRAG_PX);
  const afterUp = await page.evaluate(() => Math.round(globalThis.scrollY));
  assert.ok(
    afterUp - beforeUp >= MIN_SCROLL_PX,
    `${label}: finger-up 200 px drag moved page ${afterUp - beforeUp} px (${beforeUp} -> ${afterUp}), expected >= ${MIN_SCROLL_PX}`
  );

  // Pick a row with room above for a finger-down drag (scrolls page up).
  let downPoint = null;
  for (const idx of [Math.floor(count / 2), -2, -1]) {
    const candidate = await scrollTargetIntoRoom(page, rowSelector, idx, 'down');
    if (candidate && candidate.roomAbove >= MIN_SCROLL_PX + 50) {
      downPoint = candidate;
      break;
    }
  }
  assert.ok(downPoint, `${label}: no row positioned with room to scroll page up`);
  await page.evaluate(settle);
  const beforeDown = await page.evaluate(() => Math.round(globalThis.scrollY));
  await touchDrag(page, downPoint.x, downPoint.y, DRAG_PX);
  const afterDown = await page.evaluate(() => Math.round(globalThis.scrollY));
  assert.ok(
    beforeDown - afterDown >= MIN_SCROLL_PX,
    `${label}: finger-down 200 px drag moved page ${beforeDown - afterDown} px (${beforeDown} -> ${afterDown}), expected >= ${MIN_SCROLL_PX}`
  );

  // Starting at the end of the list (last row): drag finger-down moves page up, and when there is
  // content below the list, drag finger-up moves page down.
  const endDown = await scrollTargetIntoRoom(page, rowSelector, -1, 'down');
  assert.ok(
    endDown && endDown.roomAbove >= MIN_SCROLL_PX + 50,
    `${label}: last row has no room above`
  );
  await page.evaluate(settle);
  const beforeEndDown = await page.evaluate(() => Math.round(globalThis.scrollY));
  await touchDrag(page, endDown.x, endDown.y, DRAG_PX);
  const afterEndDown = await page.evaluate(() => Math.round(globalThis.scrollY));
  assert.ok(
    beforeEndDown - afterEndDown >= MIN_SCROLL_PX,
    `${label} (last row): finger-down 200 px drag moved page ${beforeEndDown - afterEndDown} px, expected >= ${MIN_SCROLL_PX}`
  );

  const endUp = await scrollTargetIntoRoom(page, rowSelector, -1, 'up');
  await page.evaluate(settle);
  const endRoomBelow = await page.evaluate(() =>
    Math.round(
      globalThis.document.documentElement.scrollHeight - globalThis.innerHeight - globalThis.scrollY
    )
  );
  if (endUp && endRoomBelow >= MIN_SCROLL_PX + 50) {
    const beforeEndUp = await page.evaluate(() => Math.round(globalThis.scrollY));
    await touchDrag(page, endUp.x, endUp.y, -DRAG_PX);
    const afterEndUp = await page.evaluate(() => Math.round(globalThis.scrollY));
    assert.ok(
      afterEndUp - beforeEndUp >= MIN_SCROLL_PX,
      `${label} (last row): finger-up 200 px drag moved page ${afterEndUp - beforeEndUp} px, expected >= ${MIN_SCROLL_PX}`
    );
  }
};

/** The column resize handle at `index` and its cell's unrounded drawn width, or null when missing. */
export const readColumnHandle = (page, index) =>
  page.evaluate((idx) => {
    const handle = globalThis.document.querySelectorAll('.data-table-resize-handle')[idx];
    const cell = handle?.parentElement;
    if (!handle || !cell) return null;
    return {
      ariaValueNow: Number(handle.getAttribute('aria-valuenow')),
      drawnWidth: cell.getBoundingClientRect().width
    };
  }, index);

/** True when two boxes share an area more than half a pixel wide and high. */
export const rectsOverlap = (a, b) =>
  a.left < b.right - 0.5 &&
  a.right > b.left + 0.5 &&
  a.top < b.bottom - 0.5 &&
  a.bottom > b.top + 0.5;

/**
 * Runs in the page: an element's drawn text, in capitals where CSS draws them; `.sr-only` live
 * regions and text faded to opacity 0 or hidden are left out, since nobody sees them.
 */
export const shownText = (card) => {
  const walker = globalThis.document.createTreeWalker(card, globalThis.NodeFilter.SHOW_TEXT);
  const parts = [];
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const holder = node.parentElement;
    if (!node.textContent.trim() || holder.closest('.sr-only')) continue;
    let painted = holder;
    while (painted && globalThis.getComputedStyle(painted).display === 'contents') {
      painted = painted.parentElement;
    }
    if (!painted || !painted.checkVisibility({ opacityProperty: true, visibilityProperty: true })) {
      continue;
    }
    const transform = globalThis.getComputedStyle(holder).textTransform;
    const text = node.textContent.trim();
    parts.push(transform === 'uppercase' ? text.toUpperCase() : text);
  }
  return parts.join('\n');
};

/**
 * Runs in the page: reports every visible text node that extends past a clipping ancestor that
 * does not draw an ellipsis, skipping boxes collapsed to 1 px or less for screen readers. With
 * `frame` (a selector), a box it matches counts as clipping too, so text drawn past its side is
 * reported although nothing hides it. With `whole`, a text that ends in an ellipsis is reported
 * too. With `everySide`, a text drawn past the left side, the top or the bottom of a box `frame`
 * matches is reported too. A text whose own element has no box, as the words of the shared Button,
 * is passed over unless `boxless` is set. Only the text inside the element `within` (a selector)
 * names is read. `sideways` says whether the page is wider than the window.
 */
export const readCutText = ({
  frame = null,
  within = 'body',
  whole = false,
  everySide = false,
  boxless = false
} = {}) => {
  const document = globalThis.document;
  const cut = [];
  const walker = document.createTreeWalker(
    document.querySelector(within),
    globalThis.NodeFilter.SHOW_TEXT
  );
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    if (!node.textContent.trim()) continue;
    const holder = node.parentElement;
    let painted = holder;
    while (boxless && globalThis.getComputedStyle(painted).display === 'contents') {
      painted = painted.parentElement;
    }
    if (!painted.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
    const range = document.createRange();
    range.selectNodeContents(node);
    const text = range.getBoundingClientRect();
    if (!text.width) continue;
    let right = text.right;
    for (let box = holder; box; box = box.parentElement) {
      const style = globalThis.getComputedStyle(box);
      const rect = box.getBoundingClientRect();
      const ends = style.overflowX !== 'visible' || (frame !== null && box.matches(frame));
      if (ends && rect.width <= 1) break;
      if (ends && right > rect.right + 1) {
        if (style.textOverflow === 'ellipsis' && !whole) {
          right = rect.right;
          continue;
        }
        cut.push(
          `${holder.tagName}.${(holder.getAttribute('class') ?? '').slice(0, 44)} ends ${right.toFixed(1)} cut at ${rect.right.toFixed(1)} by .${(box.getAttribute('class') ?? '').split(' ')[0]} [${style.overflowX}] "${node.textContent.slice(0, 30)}"`
        );
        break;
      }
      const past =
        everySide && frame !== null && box.matches(frame)
          ? Math.max(rect.left - text.left, rect.top - text.top, text.bottom - rect.bottom)
          : 0;
      if (past > 1) {
        cut.push(
          `"${node.textContent.slice(0, 30)}" is drawn ${past.toFixed(1)} px past the left side, the top or the bottom of its box`
        );
        break;
      }
      if (style.position === 'fixed') break;
    }
  }
  const doc = document.documentElement;
  return { cut, sideways: doc.scrollWidth > doc.clientWidth };
};
