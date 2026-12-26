import assert from 'node:assert/strict';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { prefillAnswers, session, SESSION_ID, steamHubRoute } from './prefill-page.mjs';
import { canPress, openTab, waitFor } from './tab-page.mjs';
import { browserTest, server, translator } from './transpile-module.mjs';

/**
 * The Prefill page while its saved settings are not read: a picked game gets no size, because the
 * size depends on the platforms, and a read that never answers ends in the box with Retry. Needs a
 * build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const DEFAULTS = '/api/system/prefill-defaults';
const SESSION = `/api/steam-daemon/sessions/${SESSION_ID}`;
const GAME = { appId: '10', name: 'Game 10' };
const SIZE = t('prefill.commands.estimatedSizeValue', { size: '4.88 KB' });
/** The three platforms the page starts with, so the answer changes no platform. */
const SAVED = {
  ...prefillAnswers()[DEFAULTS],
  operatingSystems: ['windows', 'linux', 'macos'],
  mode: 'full'
};

/** The Steam page with its settings read held; `asked.sizes` counts the sizes it asked for. */
const openPrefill = async (browser) => {
  const asked = { sizes: 0 };
  const serve = server({ ...prefillAnswers(), [DEFAULTS]: SAVED, [`${SESSION}/games`]: [GAME] });
  const posts = {
    [`${SESSION}/cache-status`]: { upToDateAppIds: [], outdatedAppIds: [], unknownAppIds: [] },
    [`${SESSION}/selected-apps`]: { message: 'Apps selected', count: 1 }
  };
  const answer = (route) => {
    const request = route.request();
    const post = request.method() === 'POST' && posts[new URL(request.url()).pathname];
    return post ? route.fulfill({ json: post }) : serve(route);
  };
  const held = heldRoute(answer, { hold: under(DEFAULTS) });
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'lancache-selected-service': 'steam' },
    tab: 'prefill',
    shown: '.prefill-log-card',
    route: steamHubRoute(held.route, {
      GetMySessions: [session()],
      get GetSelectedAppsStatusAsync() {
        asked.sizes += 1;
        return {
          totalDownloadSize: 5000,
          apps: [{ ...GAME, downloadSize: 5000, isUpToDate: false }]
        };
      }
    })
  });
  return { ...opened, asked, release: () => held.release(answer) };
};

const command = (page, name) =>
  page.getByRole('button', { name: t(`prefill.commands.${name}.label`) }).first();

browserTest(
  'a game picked before the settings are read gets its size when they arrive',
  async (browser) => {
    const { context, page, asked, release } = await openPrefill(browser);
    try {
      await command(page, 'select-apps').click();
      const dialog = page.locator('[role="dialog"]');
      await dialog.getByText(GAME.name, { exact: true }).first().click();
      await dialog.getByRole('button', { name: t('prefill.gameSelection.saveSelection') }).click();
      await dialog.waitFor({ state: 'detached' });
      await page.getByText(t('prefill.commands.calculatingSize'), { exact: true }).waitFor();
      // Longer than the pause before a size is asked for.
      await page.waitForTimeout(1500);
      assert.equal(asked.sizes, 0, 'a size was asked for with platforms nobody saved');
      await release();
      await page.getByText(SIZE, { exact: true }).waitFor();
    } finally {
      await context.close();
    }
  }
);

browserTest('a settings read that never answers ends in the box with Retry', async (browser) => {
  const { context, page, release } = await openPrefill(browser);
  try {
    const card = page.locator('.cmd-center');
    await card.waitFor();
    const box = page.locator('.alert', { hasText: t('prefill.errors.failedLoadSettings') });
    const ended = await box.waitFor({ timeout: 15_000 }).then(
      () => true,
      () => false
    );
    assert.ok(ended, 'the read is still out after 15 seconds');
    assert.equal(await command(page, 'prefill-all').isVisible(), false, 'a run can be started');
    await release();
    await box.getByRole('button', { name: t('common.retry'), exact: true }).click();
    await box.waitFor({ state: 'detached' });
    await waitFor(() => canPress(command(page, 'prefill-all')), 'no run can be started');
    assert.equal(await card.locator('.skeleton-shimmer').count(), 0, 'a setting still loads');
  } finally {
    await context.close();
  }
});
