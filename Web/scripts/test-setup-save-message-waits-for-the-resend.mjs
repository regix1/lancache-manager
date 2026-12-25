import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab, waitFor } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * A setup save that gets no answer three times is read again and sent once more. The message that
 * the save failed stands on the page only when that failed too, so it never comes and goes by
 * itself, and then it stays until a save works.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const SETUP = '/api/system/setup';
const t = translator('en');
const MESSAGE = t('initialization.errors.syncProgressFailed');
const folder = (path) => ({ path, exists: true, writable: true, readOnly: false, diskFull: false });

/** The wizard on its permissions step; `loses` picks the saves that get no answer. */
const openWizard = async (browser, { loses, stores = false, delay = 0 }) => {
  const base = answers();
  const setup = { ...base[SETUP], isCompleted: false, currentSetupStep: 'permissions-check' };
  const state = { setup, loses, saves: 0 };
  const stub = server({
    ...base,
    [SETUP]: setup,
    '/api/system/permissions': {
      cache: folder('/cache'),
      logs: folder('/logs'),
      dockerSocket: { available: true }
    }
  });
  const route = async (request) => {
    if (new URL(request.request().url()).pathname !== SETUP) return stub(request);
    await new Promise((resolve) => setTimeout(resolve, delay));
    if (request.request().method() !== 'PATCH') return stub(request);
    state.saves += 1;
    const lost = state.loses(state.saves);
    if (!lost || stores) Object.assign(setup, request.request().postDataJSON());
    return lost ? request.abort('failed') : request.fulfill({ json: {} });
  };
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    route,
    tab: 'dashboard',
    shown: `button:has-text("${t('initialization.permissionsCheck.continue')}")`
  });
  await opened.page.evaluate(settle);
  return { ...opened, state };
};

/** Notes at every frame whether `message` is on the page and how high its button `label` stands. */
const record = (page, label) =>
  page.evaluate(
    ({ message, name }) => {
      const frames = (globalThis.frames_ = []);
      const read = () => {
        const button = [...globalThis.document.querySelectorAll('button')].find((one) =>
          one.innerText.startsWith(name)
        );
        frames.push({
          shown: globalThis.document.body.innerText.includes(message),
          top: button ? Math.round(button.getBoundingClientRect().top) : null
        });
        globalThis.requestAnimationFrame(read);
      };
      read();
    },
    { message: MESSAGE, name: label }
  );
const recorded = (page) => page.evaluate(() => globalThis.frames_);
const pressContinue = (page) =>
  page
    .getByRole('button', { name: t('initialization.permissionsCheck.continue'), exact: true })
    .click();

for (const { name, stores } of [
  { name: 'was stored after all', stores: true },
  { name: 'is stored by the resend', stores: false }
]) {
  for (const delay of [0, 300]) {
    test(
      `a save without an answer that ${name} shows no message on a ${delay} ms server`,
      runsIfPlaywright,
      async () => {
        await withBrowser(async (browser) => {
          const { context, page, state } = await openWizard(browser, {
            loses: (save) => save <= 3,
            stores,
            delay
          });
          try {
            await record(page, t('initialization.importHistorical.validate'));
            await pressContinue(page);
            await waitFor(
              () => state.setup.currentSetupStep === 'import-historical-data' && state.saves >= 3,
              'the save never landed'
            );
            await page.waitForTimeout(1200 + 4 * delay);
            const frames = await recorded(page);
            assert.equal(frames.filter(({ shown }) => shown).length, 0, 'the message flashed');
            const tops = new Set(frames.map(({ top }) => top).filter((top) => top !== null));
            assert.equal(tops.size, 1, `the step jumped: ${[...tops]}`);
            assert.equal(state.saves, stores ? 3 : 4);
          } finally {
            await context.close();
          }
        });
      }
    );
  }
}

test(
  'a save that fails for good shows the message once, and it stays until a save works',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const { context, page, state } = await openWizard(browser, { loses: () => true });
      try {
        await record(page, t('initialization.importHistorical.validate'));
        await pressContinue(page);
        const message = page.getByText(MESSAGE, { exact: true });
        await message.waitFor({ state: 'visible' });
        assert.equal(state.saves, 6, 'the message came before the resend had failed');
        await page.waitForTimeout(1000);
        assert.equal(await message.isVisible(), true, 'the message went away by itself');
        const changes = (await recorded(page)).filter(
          ({ shown }, index, frames) => index > 0 && shown !== frames[index - 1].shown
        );
        assert.equal(changes.length, 1, 'the message came and went');

        state.loses = () => false;
        await page.getByRole('button', { name: t('initialization.modal.goBack') }).click();
        await message.waitFor({ state: 'detached' });
        assert.equal(state.setup.currentSetupStep, 'permissions-check');
      } finally {
        await context.close();
      }
    });
  }
);
