import {
  builtAppOrigin,
  declaredValue,
  fakeHub,
  server,
  settle,
  translator
} from './transpile-module.mjs';

const navigateToTab = declaredValue('src/utils/constants.ts', 'APP_EVENTS').NAVIGATE_TO_TAB;
// The tab labels `showCardTab` clicks, in the English the browser tests open the app in.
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

/**
 * Opens one tab of the built app (run `npm run build` first) in Chromium, the way the browser tests
 * of the Users page and of Management reach it: at `width` by 900 (390 by 844 on a phone), in UTC,
 * dark, at `deviceScaleFactor` when one is given, in `language`, with `stored` written to
 * localStorage before the app boots, every request answered by `route` (a `server` handler from
 * `transpile-module.mjs`) and the download hub faked. It sends the app's tab link to `tab` with
 * `showTab` until an element matching `shown` (a selector) is on the page, or until `shown()` (a
 * function) resolves true, then settles. With `fixedClock`, the page's time stands still from its
 * first draw (its timers still run): the header clock redraws every second and a new minute
 * changes its width, which would move the header row under a measure that spans the minute. The
 * caller closes the returned context; `hub` is the faked hub.
 */
export const openTab = async (
  browser,
  { width, deviceScaleFactor, language, stored = {}, route, tab, shown, fixedClock }
) => {
  const context = await browser.newContext({
    viewport: { width, height: width < 640 ? 844 : 900 },
    deviceScaleFactor,
    timezoneId: 'UTC',
    colorScheme: 'dark'
  });
  if (fixedClock) await context.clock.setFixedTime(Date.now());
  await context.addInitScript(
    (entries) => {
      for (const [key, value] of Object.entries(entries)) {
        globalThis.localStorage.setItem(key, value);
      }
    },
    { lancache_language: language, ...stored }
  );
  const page = await context.newPage();
  await page.route('**/*', route);
  const hub = await fakeHub(page);
  await page.goto(`${builtAppOrigin}/`);
  const tabShown = typeof shown === 'string' ? showing(page, shown) : shown;
  if (!(await showTab(page, tab, tabShown))) {
    throw new Error(`the ${tab} tab never showed ${shown}`);
  }
  return { context, page, hub };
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

/** The detail pane's Sharp corners row, found by its translated label. */
export const sharpCornersRow = (page, translate) =>
  page.locator('.split-view-detail .user-settings-field-row', {
    has: page.getByText(translate('user.guest.preferences.sharpCorners.label'), { exact: true })
  });

/**
 * The faked server of `stub`, answering the GET of `path` as `reads.mode` says when it arrives: at
 * once (`'now'`), 500 ms late (`'late'`) or with a 503 (`'fail'`). Every write is answered 503 by
 * `server`.
 */
export const lateServer = (stub, path, reads) => {
  const answer = server(stub);
  return async (route) => {
    const request = route.request();
    if (new URL(request.url()).pathname !== path || request.method() !== 'GET') {
      return answer(route);
    }
    if (reads.mode === 'fail') return route.fulfill({ status: 503, json: {} });
    if (reads.mode === 'late') await new Promise((resolve) => setTimeout(resolve, 500));
    return route.fulfill({ json: stub[path] });
  };
};

/**
 * Picks the split view's list row titled `title`, going back to the list first on a phone with
 * `showList` and `translate`, then settles.
 */
export const pickRow = async (page, translate, title) => {
  await showList(page, translate);
  await listRow(page, title).click();
  await page.evaluate(settle);
};

/** The visible detail pane of the split view. */
export const detail = (page) => page.locator('.split-view-detail').locator('visible=true').first();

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

/** Clicks the tab of the card `card` whose English label key is `key`. */
export const showCardTab = async (page, card, key) => {
  await page
    .locator(`${card} .segmented-control-button`, { hasText: t(key) })
    .first()
    .click();
  await page.evaluate(settle);
};

/** Closes any open menu. */
export const closeMenu = async (page) => {
  await page.keyboard.press('Escape');
  await page.evaluate(settle);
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
    '/api/stats/clients': []
  };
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
