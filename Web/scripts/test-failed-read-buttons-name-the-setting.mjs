import assert from 'node:assert/strict';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { answers, openTab, openUsers, pickRow, rectsOverlap, waitFor } from './tab-page.mjs';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

/**
 * Every FailedReadButton names its setting beside the "Failed to load" chip (or in its aria-label
 * for the phone header's icon-only squares), announces the setting, failed read, and retry action,
 * keeps the control height with readable room at 320, 390, 768, and 1440 px in English and Chinese,
 * keeps the failure reason out from over the Schedules section heading on hover, and shows busy on
 * the pressed button only until the retry answers.
 */

const STYLE_PATH = '/api/system/schedules/notification-display-mode';
const RATE_PATH = '/api/system/refresh-rate';
const PREFS_PATH = '/api/user-preferences';
const USER_SESSION_ID = '4a6c8e0b-2d4f-4a6c-9e0b-000000000002';
const FAILURE_TEXT = 'Stand-in failure';
const SCREENSHOT_DIR = process.env.SCREENSHOT_DIR ?? null;

if (SCREENSHOT_DIR) mkdirSync(SCREENSHOT_DIR, { recursive: true });

const saveShot = async (page, fileName, options = {}) => {
  if (!SCREENSHOT_DIR) return;
  await page.screenshot({ path: join(SCREENSHOT_DIR, fileName), ...options });
};

/** Route wrapper that fails GETs for `paths` until `release(path)` switches that path to `stub`. */
const controllableFailureRoute = (stub, paths) => {
  const serve = server(stub);
  const modes = new Map(paths.map((path) => [path, 'fail']));
  const pending = [];
  const asked = [];

  const route = async (req) => {
    const request = req.request();
    const pathname = new URL(request.url()).pathname;
    if (request.method() === 'GET' && modes.has(pathname)) {
      asked.push(pathname);
      const mode = modes.get(pathname);
      if (mode === 'fail') {
        return req.fulfill({
          status: 503,
          contentType: 'application/json',
          body: JSON.stringify({ error: FAILURE_TEXT })
        });
      }
      if (mode === 'hold') {
        await new Promise((resolve) => pending.push({ pathname, resolve }));
        return serve(req);
      }
    }
    return serve(req);
  };

  return {
    route,
    asked,
    hold: (path) => modes.set(path, 'hold'),
    answer: (path) => {
      modes.set(path, 'answer');
      for (let index = pending.length - 1; index >= 0; index -= 1) {
        if (pending[index].pathname === path) {
          pending[index].resolve();
          pending.splice(index, 1);
        }
      }
    }
  };
};

const withUserSession = (theme = 'dark-default') => {
  const stub = answers();
  const [own] = stub['/api/sessions'].sessions;
  stub[PREFS_PATH] = { ...stub[PREFS_PATH], selectedTheme: theme };
  stub['/api/sessions'] = {
    ...stub['/api/sessions'],
    sessions: [
      own,
      {
        ...own,
        id: USER_SESSION_ID,
        sessionType: 'user',
        username: 'viewer-user',
        accountId: 'account-1',
        isCurrentSession: false,
        ipAddress: '192.168.2.20'
      }
    ],
    pagination: { totalPages: 1, totalCount: 2, page: 1 }
  };
  stub[`/api/user-preferences/session/${USER_SESSION_ID}`] = {
    ...stub[PREFS_PATH],
    refreshRate: null,
    refreshRateLocked: false
  };
  return stub;
};

/**
 * Runs in the page: inspects one button matched by `index` within `selector` for its visible text,
 * aria-label, height, icon count, text clipping, border gaps, busy state, and horizontal overflow.
 */
const measureButton = ({ selector, index = 0 }) => {
  const document = globalThis.document;
  const matches = [...document.querySelectorAll(selector)].filter(
    (element) => element.getBoundingClientRect().width > 0
  );
  const button = matches[index];
  if (!button) return null;

  const box = button.getBoundingClientRect();
  const textRects = [];
  const walker = document.createTreeWalker(button, globalThis.NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = node.textContent.trim();
    if (!text) continue;
    const range = document.createRange();
    range.selectNodeContents(node);
    for (const rect of range.getClientRects()) {
      if (rect.width > 0 && rect.height > 0) textRects.push({ text, rect });
    }
  }

  let minLeft = Infinity;
  let minRight = Infinity;
  let minTop = Infinity;
  let minBottom = Infinity;
  const clipped = [];
  for (const { text, rect } of textRects) {
    const leftGap = rect.left - box.left;
    const rightGap = box.right - rect.right;
    const topGap = rect.top - box.top;
    const bottomGap = box.bottom - rect.bottom;
    minLeft = Math.min(minLeft, leftGap);
    minRight = Math.min(minRight, rightGap);
    minTop = Math.min(minTop, topGap);
    minBottom = Math.min(minBottom, bottomGap);
    if (leftGap < 2 || rightGap < 2 || topGap < 2 || bottomGap < 2) {
      clipped.push(
        `"${text}" gaps L:${leftGap.toFixed(1)} R:${rightGap.toFixed(1)} T:${topGap.toFixed(1)} B:${bottomGap.toFixed(1)}`
      );
    }
  }

  const svgs = [...button.querySelectorAll('svg')];
  const spinnerShown = button.querySelector('.animate-spin, [role="status"]') !== null;
  const busyContent = button.querySelector('.btn-busy-content') !== null;

  return {
    text: button.textContent.replace(/\s+/g, ' ').trim(),
    ariaLabel: button.getAttribute('aria-label'),
    ariaDisabled: button.getAttribute('aria-disabled'),
    width: box.width,
    height: box.height,
    left: box.left,
    right: box.right,
    top: box.top,
    bottom: box.bottom,
    scrollWidth: button.scrollWidth,
    clientWidth: button.clientWidth,
    scrollHeight: button.scrollHeight,
    clientHeight: button.clientHeight,
    svgCount: svgs.length,
    spinnerShown,
    busyContent,
    clipped,
    minGaps:
      textRects.length > 0
        ? {
            left: Number(minLeft.toFixed(1)),
            right: Number(minRight.toFixed(1)),
            top: Number(minTop.toFixed(1)),
            bottom: Number(minBottom.toFixed(1))
          }
        : null,
    pageScrollWidth: document.documentElement.scrollWidth,
    innerWidth: globalThis.innerWidth
  };
};

const checkNaming = (problems, where, read, label, translate, iconOnly) => {
  const failed = translate('common.failedToLoad');
  const retry = translate('common.retry');
  if (!read) {
    problems.push(`${where}: failed button was not rendered`);
    return;
  }
  if (!iconOnly) {
    if (!read.text.includes(label)) {
      problems.push(`${where}: visible text "${read.text}" does not name "${label}"`);
    }
    if (!read.text.toLowerCase().includes(failed.toLowerCase())) {
      problems.push(`${where}: visible text "${read.text}" does not include "${failed}"`);
    }
  }
  if (!read.ariaLabel) {
    problems.push(`${where}: aria-label is missing`);
  } else {
    if (!read.ariaLabel.includes(label)) {
      problems.push(`${where}: aria-label "${read.ariaLabel}" does not name "${label}"`);
    }
    if (!read.ariaLabel.includes(failed)) {
      problems.push(`${where}: aria-label "${read.ariaLabel}" does not include "${failed}"`);
    }
    if (!read.ariaLabel.includes(retry)) {
      problems.push(`${where}: aria-label "${read.ariaLabel}" does not include "${retry}"`);
    }
  }
};

const checkGeometry = (problems, where, read, expectedHeight, iconOnly) => {
  if (!read) return;
  if (Math.abs(read.height - expectedHeight) > 1) {
    problems.push(`${where}: height ${read.height.toFixed(1)} px, expected ${expectedHeight} px`);
  }
  if (read.svgCount > 1) {
    problems.push(`${where}: expected at most 1 icon, found ${read.svgCount}`);
  }
  if (!iconOnly) {
    if (read.scrollWidth > read.clientWidth + 1) {
      problems.push(
        `${where}: text overflows horizontally (${read.scrollWidth} > ${read.clientWidth})`
      );
    }
    if (read.scrollHeight > read.clientHeight + 1) {
      problems.push(
        `${where}: text overflows vertically (${read.scrollHeight} > ${read.clientHeight})`
      );
    }
    for (const issue of read.clipped) {
      problems.push(`${where}: ${issue}`);
    }
  } else if (Math.abs(read.width - expectedHeight) > 1) {
    problems.push(
      `${where}: icon-only width ${read.width.toFixed(1)} px, expected ${expectedHeight} px`
    );
  }
  if (read.pageScrollWidth > read.innerWidth + 1) {
    problems.push(`${where}: page overflows (${read.pageScrollWidth} > ${read.innerWidth})`);
  }
};

const checkBusy = async (
  problems,
  { page, net, where, selector, index = 0, path, label, shot }
) => {
  const idleRead = await page.evaluate(measureButton, { selector, index });
  if (!idleRead) {
    problems.push(`${where}: failed button missing before retry`);
    return null;
  }
  const beforeCount = net.asked.filter((askedPath) => askedPath === path).length;
  net.hold(path);
  const button = page.locator(selector).nth(index);
  await button.click();
  await waitFor(
    async () => net.asked.filter((askedPath) => askedPath === path).length >= beforeCount + 1,
    `${where}: pressing Retry did not send ${path}`
  );
  await page.evaluate(settle);
  const busyRead = await page.evaluate(measureButton, { selector, index });
  if (!busyRead) {
    problems.push(`${where}: failed button disappeared while busy`);
    return null;
  }
  if (busyRead.ariaDisabled !== 'true') {
    problems.push(`${where}: button did not set aria-disabled="true" while busy`);
  }
  if (!busyRead.busyContent || !busyRead.spinnerShown) {
    problems.push(`${where}: busy state did not keep text behind a spinner`);
  }
  if (!busyRead.text.includes(label) || busyRead.text !== idleRead.text) {
    problems.push(`${where}: busy button text "${busyRead.text}" changed from "${idleRead.text}"`);
  }
  if (
    Math.abs(busyRead.width - idleRead.width) > 0.5 ||
    Math.abs(busyRead.height - idleRead.height) > 0.5
  ) {
    problems.push(
      `${where}: busy button size ${busyRead.width.toFixed(1)}x${busyRead.height.toFixed(1)} px changed from ${idleRead.width.toFixed(1)}x${idleRead.height.toFixed(1)} px`
    );
  }
  if (shot) await saveShot(page, shot);
  await button.click({ force: true });
  await page.evaluate(settle);
  const duringCount = net.asked.filter((askedPath) => askedPath === path).length;
  if (duringCount !== beforeCount + 1) {
    problems.push(
      `${where}: expected 1 retry request while busy, saw ${duringCount - beforeCount}`
    );
  }
  return busyRead;
};

browserTest(
  'Schedules default notification style failed button names the setting, keeps height, retries cleanly, and leaves the heading uncovered',
  async (browser) => {
    const problems = [];
    const cases = [
      { width: 320, language: 'zh', theme: 'dark-default', shot: 'schedules-320-zh-dark.png' },
      { width: 320, language: 'zh', theme: 'light-default', shot: 'schedules-320-zh-light.png' },
      { width: 320, language: 'en', theme: 'dark-default' },
      {
        width: 390,
        language: 'en',
        theme: 'dark-default',
        shot: 'schedules-390-en-dark.png',
        hover: true
      },
      { width: 390, language: 'en', theme: 'light-default', shot: 'schedules-390-en-light.png' },
      { width: 768, language: 'en', theme: 'dark-default' },
      { width: 1440, language: 'en', theme: 'dark-default', shot: 'schedules-1440-en-dark.png' },
      { width: 1440, language: 'en', theme: 'light-default', shot: 'schedules-1440-en-light.png' }
    ];
    const selector = '.schedule-default-style-control button.ed-trigger:has(.status-badge-error)';

    for (const item of cases) {
      const translate = translator(item.language);
      const label = translate('management.schedules.defaultNotificationStyle');
      const expectedHeight = item.width < 640 ? 44 : 40;
      const where = `Schedules ${item.width}px ${item.language} ${item.theme}`;
      const stub = schedulesAnswers(item.theme);
      stub[PREFS_PATH] = { ...stub[PREFS_PATH], selectedTheme: item.theme };
      stub[STYLE_PATH] = { mode: 'full' };
      const net = controllableFailureRoute(stub, [STYLE_PATH]);
      const { context, page } = await openTab(browser, {
        width: item.width,
        language: item.language,
        stored: { 'management-active-section': 'schedules', selectedTheme: item.theme },
        tab: 'management',
        shown: selector,
        route: net.route
      });
      try {
        await page.evaluate(settle);
        const read = await page.evaluate(measureButton, { selector });
        checkNaming(problems, where, read, label, translate, false);
        checkGeometry(problems, where, read, expectedHeight, false);

        if (item.shot) await saveShot(page, item.shot);

        if (item.hover) {
          const button = page.locator(selector).first();
          await button.hover();
          const tooltip = page.locator('.tooltip-edge').first();
          await tooltip.waitFor({ state: 'visible', timeout: 3000 });
          await page.evaluate(settle);
          const tipCheck = await page.evaluate(() => {
            const tip = globalThis.document.querySelector('.tooltip-edge');
            const heading = globalThis.document.querySelector('.schedules-section-header h3');
            if (!tip || !heading) return { found: false };
            const t = tip.getBoundingClientRect();
            const h = heading.getBoundingClientRect();
            return {
              found: true,
              text: tip.textContent.trim(),
              tipBox: { left: t.left, top: t.top, right: t.right, bottom: t.bottom },
              headingBox: { left: h.left, top: h.top, right: h.right, bottom: h.bottom }
            };
          });
          if (!tipCheck.found) {
            problems.push(`${where}: tooltip or heading missing on hover`);
          } else {
            if (!tipCheck.text.includes(FAILURE_TEXT)) {
              problems.push(`${where}: tooltip "${tipCheck.text}" omits reason "${FAILURE_TEXT}"`);
            }
            if (rectsOverlap(tipCheck.tipBox, tipCheck.headingBox)) {
              problems.push(
                `${where}: tooltip (${Math.round(tipCheck.tipBox.top)}-${Math.round(tipCheck.tipBox.bottom)}) covers heading (${Math.round(tipCheck.headingBox.top)}-${Math.round(tipCheck.headingBox.bottom)})`
              );
            }
          }
          await saveShot(page, 'schedules-390-en-tip.png');
          await page.mouse.move(0, 0);
          await page.evaluate(settle);
        }

        if (item.width === 390 && item.theme === 'dark-default') {
          await checkBusy(problems, {
            page,
            net,
            where,
            selector,
            path: STYLE_PATH,
            label,
            shot: 'schedules-390-en-busy.png'
          });
          net.answer(STYLE_PATH);
          await waitFor(
            async () =>
              (await page.locator('.schedule-default-style-control [role="combobox"]').count()) ===
              1,
            `${where}: dropdown did not replace failed button after retry succeeded`
          );
        }
      } finally {
        await context.close();
      }
    }

    assert.deepEqual(problems, [], problems.join('\n'));
  }
);

browserTest(
  'Header time and refresh-rate failed buttons name their settings, fit across widths, and only mark the pressed button busy',
  async (browser) => {
    const problems = [];
    const cases = [
      {
        width: 320,
        language: 'zh',
        theme: 'dark-default',
        iconOnly: true,
        shot: 'header-320-zh-dark.png'
      },
      { width: 320, language: 'en', theme: 'dark-default', iconOnly: true },
      { width: 390, language: 'en', theme: 'dark-default', iconOnly: true },
      { width: 768, language: 'en', theme: 'dark-default', iconOnly: false },
      { width: 768, language: 'zh', theme: 'dark-default', iconOnly: false },
      {
        width: 1440,
        language: 'en',
        theme: 'dark-default',
        iconOnly: false,
        shot: 'header-1440-en-dark.png'
      },
      {
        width: 1440,
        language: 'en',
        theme: 'light-default',
        iconOnly: false,
        shot: 'header-1440-en-light.png'
      }
    ];

    for (const item of cases) {
      const translate = translator(item.language);
      const timeLabel = translate('common.timezoneSelector.title');
      const rateLabel = translate('common.refreshRate.title');
      const expectedHeight = item.iconOnly ? 44 : 40;
      const where = `Header ${item.width}px ${item.language} ${item.theme}`;
      const stub = answers();
      stub[PREFS_PATH] = { ...stub[PREFS_PATH], selectedTheme: item.theme };
      stub[RATE_PATH] = { refreshRate: 'LIVE' };
      const net = controllableFailureRoute(stub, [PREFS_PATH, RATE_PATH]);
      const { context, page } = await openTab(browser, {
        width: item.width,
        language: item.language,
        stored: { selectedTheme: item.theme },
        tab: 'dashboard',
        shown: 'main',
        route: net.route
      });
      try {
        const container = item.iconOnly ? '.header-mobile-controls' : '.header-controls';
        const selector = `${container} button.ed-trigger:has(.status-badge-error, .icon-error)`;
        await waitFor(
          async () =>
            (await page.evaluate(
              (sel) =>
                [...globalThis.document.querySelectorAll(sel)].filter(
                  (el) => el.getBoundingClientRect().width > 0
                ).length,
              selector
            )) >= 2,
          `${where}: expected both failed header buttons`
        );
        await page.evaluate(settle);

        const timeRead = await page.evaluate(measureButton, { selector, index: 0 });
        const rateRead = await page.evaluate(measureButton, { selector, index: 1 });
        checkNaming(problems, `${where} (Time)`, timeRead, timeLabel, translate, item.iconOnly);
        checkNaming(
          problems,
          `${where} (Refresh Rate)`,
          rateRead,
          rateLabel,
          translate,
          item.iconOnly
        );
        checkGeometry(problems, `${where} (Time)`, timeRead, expectedHeight, item.iconOnly);
        checkGeometry(problems, `${where} (Refresh Rate)`, rateRead, expectedHeight, item.iconOnly);

        if (timeRead && rateRead && rectsOverlap(timeRead, rateRead)) {
          problems.push(`${where}: Time and Refresh Rate failed buttons overlap`);
        }

        const headerOverflow = await page.evaluate((sel) => {
          const row = globalThis.document.querySelector(sel);
          if (!row) return null;
          const items = [...row.querySelectorAll('button.ed-trigger')].filter(
            (el) => el.getBoundingClientRect().width > 0
          );
          const bad = [];
          for (const el of items) {
            const box = el.getBoundingClientRect();
            if (box.left < -0.5 || box.right > globalThis.innerWidth + 0.5) {
              bad.push(
                `"${el.getAttribute('aria-label') ?? el.textContent.trim()}" runs past viewport`
              );
            }
          }
          return bad;
        }, container);
        for (const issue of headerOverflow ?? []) problems.push(`${where}: ${issue}`);

        if (item.shot) {
          await saveShot(page, item.shot, {
            clip: { x: 0, y: 0, width: item.width, height: 110 }
          });
        }

        if (item.width === 1440 && item.theme === 'dark-default') {
          const beforeRate = net.asked.filter((path) => path === RATE_PATH).length;
          await checkBusy(problems, {
            page,
            net,
            where: `${where} (Time)`,
            selector,
            index: 0,
            path: PREFS_PATH,
            label: timeLabel,
            shot: 'header-1440-en-time-busy.png'
          });
          const rateIdle = await page.evaluate(measureButton, { selector, index: 1 });
          if (rateIdle?.ariaDisabled === 'true') {
            problems.push(`${where}: pressing Time marked Refresh Rate busy too`);
          }
          if (net.asked.filter((path) => path === RATE_PATH).length !== beforeRate) {
            problems.push(`${where}: pressing Time also re-read refresh rate`);
          }
          net.answer(PREFS_PATH);
          await waitFor(
            async () =>
              (await page.evaluate(
                (sel) =>
                  [...globalThis.document.querySelectorAll(sel)].filter(
                    (el) => el.getBoundingClientRect().width > 0
                  ).length,
                selector
              )) === 1,
            `${where}: Time dropdown did not return after retry`
          );
          await checkBusy(problems, {
            page,
            net,
            where: `${where} (Refresh Rate)`,
            selector,
            index: 0,
            path: RATE_PATH,
            label: rateLabel,
            shot: 'header-1440-en-rate-busy.png'
          });
          net.answer(RATE_PATH);
          await waitFor(
            async () =>
              (await page.evaluate(
                (sel) =>
                  [...globalThis.document.querySelectorAll(sel)].filter(
                    (el) => el.getBoundingClientRect().width > 0
                  ).length,
                selector
              )) === 0,
            `${where}: Refresh Rate dropdown did not return after retry`
          );
        }
      } finally {
        await context.close();
      }
    }

    assert.deepEqual(problems, [], problems.join('\n'));
  }
);

browserTest(
  'Users pane refresh-rate failed button names the setting, keeps height, and retries on press',
  async (browser) => {
    const problems = [];
    const cases = [
      { width: 320, language: 'zh', theme: 'dark-default', shot: 'users-rate-320-zh-dark.png' },
      { width: 390, language: 'en', theme: 'dark-default', shot: 'users-rate-390-en-dark.png' },
      { width: 1440, language: 'en', theme: 'dark-default', shot: 'users-rate-1440-en-dark.png' },
      { width: 1440, language: 'en', theme: 'light-default', shot: 'users-rate-1440-en-light.png' }
    ];

    for (const item of cases) {
      const translate = translator(item.language);
      const label = translate('user.panes.prefs.refreshRate');
      const expectedHeight = item.width < 640 ? 44 : 40;
      const where = `Users ${item.width}px ${item.language} ${item.theme}`;
      const stub = withUserSession(item.theme);
      stub[RATE_PATH] = { refreshRate: 'LIVE' };
      const net = controllableFailureRoute(stub, [RATE_PATH]);
      const { context, page } = await openUsers(browser, {
        width: item.width,
        language: item.language,
        stored: { selectedTheme: item.theme },
        route: net.route
      });
      try {
        await pickRow(page, translate, 'viewer-user');
        const selector = '.user-settings-dropdown button.ed-trigger:has(.status-badge-error)';
        await waitFor(
          async () => (await page.evaluate(measureButton, { selector })) !== null,
          `${where}: Refresh rate failed button was not rendered`
        );
        await page.evaluate(settle);

        const read = await page.evaluate(measureButton, { selector });
        checkNaming(problems, where, read, label, translate, false);
        checkGeometry(problems, where, read, expectedHeight, false);

        if (item.shot) {
          await page.locator(selector).first().scrollIntoViewIfNeeded();
          await page.evaluate(settle);
          await saveShot(page, item.shot);
        }

        if (item.width === 1440 && item.theme === 'dark-default') {
          await checkBusy(problems, {
            page,
            net,
            where,
            selector,
            path: RATE_PATH,
            label,
            shot: 'users-rate-1440-en-busy.png'
          });
          net.answer(RATE_PATH);
          await waitFor(
            async () =>
              (await page.locator('.user-settings-dropdown button[role="combobox"]').count()) >=
                1 && (await page.evaluate(measureButton, { selector })) === null,
            `${where}: dropdown did not replace failed button after retry`
          );
        }
      } finally {
        await context.close();
      }
    }

    assert.deepEqual(problems, [], problems.join('\n'));
  }
);
