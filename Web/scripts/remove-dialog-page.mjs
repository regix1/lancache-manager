import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { openTab, takesPress } from './tab-page.mjs';
import { server, settle } from './transpile-module.mjs';

/**
 * Counter-Strike 2's Remove dialog in Management > Storage of the built app (run `npm run build`
 * first), for browser tests of the dialog's count.
 */

export const COUNT_ID = 'cnt-dialog';

/** A route handler that answers the count's start POST. */
export const started = (status) => (route) =>
  route.fulfill({ json: { operationId: COUNT_ID, status } });

/**
 * The `makeStub` answers (or `answers`), with the count posted to `startPath` (Counter-Strike 2's
 * by default) started by `start` (a route handler) and every status read answered with `status`.
 */
export const countRoute = (
  start,
  status,
  answers = makeStub(),
  startPath = '/api/cache/count/game/730'
) => {
  const base = server(answers);
  return (route) => {
    const request = route.request();
    const { pathname } = new URL(request.url());
    if (request.method() === 'POST' && pathname === startPath) {
      return start(route);
    }
    if (request.method() === 'GET' && pathname === `/api/cache/count/${COUNT_ID}/status`) {
      return route.fulfill({ json: { operationId: COUNT_ID, ...status } });
    }
    return base(route);
  };
};

/**
 * A finished count of 1,234 files whose result the server keeps until `expiresAt` (ms or an ISO
 * string).
 */
export const finishedCount = (expiresAt) => ({
  isProcessing: false,
  percentComplete: 100,
  cacheFilesFound: 1234,
  bytesFound: 35 * 1024 * 1024 * 1024,
  expiresAt: new Date(expiresAt).toISOString(),
  removalPath: 'logged'
});

/** Clicks Counter-Strike 2's Remove in Management > Storage. */
export const removeCounterStrike = (page) =>
  page
    .locator('.mgmt-row', { hasText: 'Counter-Strike 2' })
    .first()
    .locator('button[aria-label="Remove"]')
    .click();

/**
 * Opens Management > Storage on `route` at 1440 px and opens a remove dialog with `open` (a
 * function of the page; by default it clicks Counter-Strike 2's Remove).
 */
export const openRemoveDialog = async (browser, route, open = removeCounterStrike) => {
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: {
      'management-active-section': 'storage',
      'management-game-cache-expanded': 'true'
    },
    route,
    tab: 'management',
    shown: '.mgmt-row',
    fixedClock: true
  });
  await opened.page.evaluate(settle);
  await open(opened.page);
  await opened.page.locator('[role="dialog"]').waitFor({ state: 'visible' });
  await opened.page.waitForTimeout(200);
  await opened.page.evaluate(settle);
  return opened;
};

// Management > Storage has an Actions menu per section; the game cache one holds Full Scan.
export const fromActions = (item) => async (page) => {
  const menu = page.locator('.am-dropdown');
  const triggers = page.getByRole('button', { name: 'Actions', exact: true });
  for (let index = 0; index < (await triggers.count()); index += 1) {
    await triggers.nth(index).click();
    await menu.waitFor();
    await page.evaluate(settle);
    if ((await menu.getByRole('button', { name: 'Full Scan', exact: true }).count()) > 0) {
      await menu.getByRole('button', { name: item, exact: true }).click();
      return;
    }
    await page.keyboard.press('Escape');
    await menu.waitFor({ state: 'detached' });
  }
  assert.fail('no Actions menu holds Full Scan');
};

/**
 * Read without scrolling: whether any part of the dialog body holds more content than it shows,
 * where the row holding the buttons labeled `labels` ends, and whether a tap at each button's
 * center lands on it.
 */
export const readFooter = async (dialog, labels) => {
  const seen = await dialog.evaluate((element, names) => {
    const buttons = names.map((label) =>
      [...element.querySelectorAll('button')].find((b) => b.textContent.trim() === label)
    );
    if (buttons.includes(undefined)) return { buttonsFound: false };
    let row = buttons[0].parentElement;
    while (!buttons.every((button) => row.contains(button))) row = row.parentElement;
    // The body starts at its first element that holds no other element; it has more content than
    // fits when one of that element's holders up to the dialog scrolls.
    const first = [...element.querySelectorAll('.modal-body *')].find(
      (node) => node.childElementCount === 0
    );
    let bodyScrolls = false;
    for (let owner = first; owner !== element; owner = owner.parentElement) {
      if (owner.scrollHeight > owner.clientHeight + 1) bodyScrolls = true;
    }
    return {
      buttonsFound: true,
      bodyScrolls,
      rowBottom: Math.round(row.getBoundingClientRect().bottom),
      innerHeight: globalThis.innerHeight
    };
  }, labels);
  if (!seen.buttonsFound) return seen;
  const buttons = dialog.locator('button');
  const texts = (await buttons.allTextContents()).map((text) => text.trim());
  const tappable = await Promise.all(
    labels.map((label) => buttons.nth(texts.indexOf(label)).evaluate(takesPress))
  );
  return { ...seen, tappable };
};

// Shorter than the dialog, so only the dialog's max height keeps the footer reachable.
const SHORT = [320, 480];
const VIEWPORTS = [SHORT, [320, 844], [390, 844], [1440, 600], [1080, 1920]];

/**
 * At every checked size the open dialog still shows `line` and its depot line, its footer sits
 * inside the viewport, and nothing spills sideways. Only the short size scrolls the dialog body to
 * its end first; at every other size the footer must be on screen with the body at its top.
 */
export const assertFooterFits = async (page, line) => {
  for (const viewport of VIEWPORTS) {
    const [width, height] = viewport;
    await page.setViewportSize({ width, height });
    await page.evaluate(settle);
    const box = await page.evaluate((scrollToEnd) => {
      const dialog = globalThis.document.querySelector('[role="dialog"]');
      const body = dialog.querySelector('.modal-body .csb-viewport');
      body.scrollTop = scrollToEnd ? body.scrollHeight : 0;
      const footer = dialog.querySelector('.confirmation-modal__actions').getBoundingClientRect();
      return {
        innerWidth: globalThis.innerWidth,
        text: dialog.innerText,
        bodyScrolls: body.scrollHeight > body.clientHeight + 1,
        top: footer.top,
        bottom: footer.bottom,
        left: footer.left,
        right: footer.right,
        dialogOverflow: dialog.scrollWidth > dialog.clientWidth + 1,
        pageOverflow:
          globalThis.document.documentElement.scrollWidth >
          globalThis.document.documentElement.clientWidth + 1
      };
    }, viewport === SHORT);
    const where = `${line} at ${width}x${height}`;
    assert.equal(box.innerWidth, width, `page is not the asked width: ${where}`);
    assert.ok(box.text.includes(line), `line missing: ${where}`);
    assert.ok(box.text.includes('Covers 1 depot.'), `depot line cleared: ${where}`);
    assert.ok(
      box.top >= 0 && box.bottom <= height + 1 && box.left >= 0 && box.right <= width + 1,
      `footer off screen: ${where}: ${JSON.stringify(box)}`
    );
    // Without a body that scrolls here, the short size never reaches the dialog's max height.
    if (viewport === SHORT) assert.ok(box.bodyScrolls, `dialog fits without scrolling: ${where}`);
    assert.equal(box.dialogOverflow, false, `dialog spills sideways: ${where}`);
    assert.equal(box.pageOverflow, false, `page spills sideways: ${where}`);
  }
};

/** Scrolls the open dialog and every descendant back to the top, then settles the page. */
export const scrollDialogToTop = async (page, dialog) => {
  await dialog.evaluate((element) => {
    for (const owner of [element, ...element.querySelectorAll('*')]) {
      owner.scrollTop = 0;
    }
  });
  await page.evaluate(settle);
};
