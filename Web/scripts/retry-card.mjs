import assert from 'node:assert/strict';
import { deferred } from './login-hook-drivers.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, translator } from './transpile-module.mjs';

const t = translator('en');

/**
 * Opens `tab` at `width` with `stored` in localStorage, and plays the view whose read is `url` (a
 * path of the app, or a whole URL of another site) through a first load that fails, a Retry that
 * fails too and a Retry that `works` answers, holding every read until the page has been measured.
 * `route` answers everything else, a stub or a route handler, but for the stored game scan: there is none.
 *
 * The first load draws `placeholder` (a selector); with `cardHeight`, in a card at least that tall.
 * While a Retry is out the error box titled `title` (a text or a RegExp) stays, no placeholder is
 * drawn and `measured` (by default the whole page) keeps one height. The answer that works draws the
 * text `loaded`.
 *
 * The failure stands in `boxes` boxes. While a read is out, from Retry, from the entry `item` of
 * the Actions menu on the card titled `card` (`menu`) or from `reload` (which starts one in some
 * other way), the button of each box looks busy, keeps its word and width, and sends nothing when
 * it is pressed. The menu's entry is disabled. With `again` the menu's read then fails over the
 * loaded card too, and the buttons are looked at during one more.
 *
 * `failing` is the answer of the failed reads, `prepare` changes the page before its box is looked
 * for, `onFailed` after the first failure, and `picture` gets the page at each step.
 */
export const checkRetryKeepsHeight = async (
  browser,
  {
    width,
    tab = 'management',
    shown = '.management-nav-container',
    stored = {},
    url,
    route,
    title,
    placeholder,
    cardHeight,
    failing = { status: 500, headers: { 'access-control-allow-origin': '*' }, json: {} },
    works,
    loaded,
    measured = 'html',
    boxes = 1,
    menu,
    again = false,
    reload,
    prepare = async () => undefined,
    onFailed = async () => undefined,
    picture = async () => undefined
  }
) => {
  let read = deferred();
  let reads = 0;
  const base = typeof route === 'function' ? route : server(route);
  const { context, page } = await openTab(browser, {
    width,
    language: 'en',
    stored,
    route: async (request) => {
      const asked = new URL(request.request().url());
      // The Storage page announces a stored game scan in a line that fades later and takes its height along.
      if (asked.pathname === '/api/games/detect/cached')
        return request.fulfill({ json: { hasCachedResults: false } });
      if (asked.pathname !== url && asked.href !== url) return base(request);
      reads += 1;
      return request.fulfill(await read.promise);
    },
    tab,
    shown
  });
  const box = page.locator('.alert', { hasText: title }).locator('visible=true').first();
  const drawn = page.locator(placeholder).locator('visible=true');
  const retries = page
    .locator('.alert', { hasText: title })
    .locator('visible=true')
    .locator('.alert-action button');
  /** What the Retry of every error box says, how wide it is and whether it looks busy. */
  const buttons = () =>
    retries.evaluateAll((all) =>
      all.map((button) => ({
        word: button.textContent.trim(),
        width: button.getBoundingClientRect().width,
        busy:
          button.getAttribute('aria-disabled') === 'true' &&
          button.querySelector('.btn-busy-content') !== null
      }))
    );
  const stop = () =>
    page.evaluate(() => {
      const heights = globalThis.watchedHeights_;
      globalThis.watchedHeights_ = null;
      return heights;
    });
  /** Notes each new height of `measured`, frame by frame, until `stop`. */
  const watch = () =>
    page.evaluate((selector) => {
      const heights = (globalThis.watchedHeights_ = []);
      const note = () => {
        if (globalThis.watchedHeights_ !== heights) return;
        // A dialog that `reload` closes and opens again is away for a moment.
        const height = globalThis.document.querySelector(selector)?.scrollHeight ?? heights.at(-1);
        if (heights.at(-1) !== height) heights.push(height);
        globalThis.requestAnimationFrame(note);
      };
      note();
    }, measured);
  try {
    await prepare(page);
    await drawn.first().waitFor();
    await page.evaluate(settle);
    assert.equal(await box.count(), 0, 'an error shows before the first read ends');
    if (cardHeight !== undefined) {
      const height = await page
        .locator('.group.themed-border-radius', { has: page.locator(placeholder) })
        .last()
        .evaluate((card) => card.getBoundingClientRect().height);
      assert.ok(height >= cardHeight, `the card is ${height} px tall while its first load is out`);
    }
    await picture(page, 'first-load');

    read.resolve(failing);
    await onFailed(page);
    await box.waitFor();
    await page.evaluate(settle);
    const idle = await buttons();
    assert.equal(idle.length, boxes, 'the number of error boxes');
    const pressRetry = () => box.getByRole('button', { name: t('common.retry') }).click();
    // Pressed in the page itself: a scroll toward the button would close the menu again.
    const press = (button) => button.evaluate((element) => element.click());
    const openMenu = async () => {
      await press(
        page
          .locator('.group.themed-border-radius', {
            has: page.getByText(t(menu.card), { exact: true })
          })
          .first()
          .getByRole('button', { name: t('management.actions.menuLabel'), exact: true })
      );
      return page.locator('.am-dropdown').getByRole('button', { name: t(menu.item), exact: true });
    };
    const pressMenu = async () => press(await openMenu());
    const play = async (name, start, ending) => {
      read = deferred();
      const sent = reads;
      await watch();
      await start();
      await page.waitForTimeout(400);
      assert.equal(reads, sent + 1, `${name} sent no read`);
      await picture(page, `${name}-${ending}`);
      const waiting = await stop();
      assert.equal(waiting.length, 1, `the page moved while ${name} was out: ${waiting}`);
      assert.equal(await box.isVisible(), true, 'the error box left');
      assert.equal(await drawn.count(), 0, 'the placeholder came back');
      assert.deepEqual(
        await buttons(),
        idle.map((button) => ({ ...button, busy: true })),
        `while ${name} is out, not every box looks busy with its word and width`
      );
      await retries.evaluateAll((all) => all.forEach((button) => button.click()));
      await page.waitForTimeout(100);
      assert.equal(reads, sent + 1, 'a second press sent another read');
      if (menu !== undefined) {
        const item = await openMenu();
        assert.equal(await item.isDisabled(), true, `the menu can read again while ${name} is out`);
        await page.keyboard.press('Escape');
      }
      await watch();
      read.resolve(ending === 'fails' ? failing : works);
      if (ending === 'works') await page.getByText(loaded, { exact: true }).first().waitFor();
      await page.waitForTimeout(400);
      assert.equal(await box.isVisible(), ending === 'fails');
      const answered = await stop();
      if (ending === 'fails') assert.deepEqual(answered, waiting, 'the failure moved the page');
    };
    await play('Retry', pressRetry, 'fails');
    if (menu !== undefined) await play('the menu', pressMenu, 'fails');
    if (reload !== undefined) await play('the reload', () => reload(page), 'fails');
    await play('Retry', pressRetry, 'works');
    await picture(page, 'loaded');
    if (again) {
      // The note that the card loaded comes and goes above it, so no height is measured here.
      read = deferred();
      read.resolve(failing);
      await pressMenu();
      await box.waitFor();
      read = deferred();
      const sent = reads;
      await pressMenu();
      await page.waitForTimeout(400);
      assert.deepEqual(
        (await buttons()).map(({ busy }) => busy),
        idle.map(() => true),
        'while the menu reads a loaded card again, not every box looks busy'
      );
      await retries.evaluateAll((all) => all.forEach((button) => button.click()));
      await page.waitForTimeout(100);
      assert.equal(reads, sent + 1, 'a second press over a loaded card sent another read');
      read.resolve(works);
    }
  } finally {
    await context.close();
  }
};
