import assert from 'node:assert/strict';
import { buttonOf, openPrefill, pickGame, prefillAnswers } from './prefill-page.mjs';
import { canPress, waitFor } from './tab-page.mjs';
import { browserTest, translator } from './transpile-module.mjs';
import { prefillServiceConfig } from './user-sessions-hook.mjs';

/**
 * The Prefill page while its saved settings are not read: a picked game gets no size, because the
 * size depends on the platforms, and a read that never answers ends in the box with Retry. Needs a
 * build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const STEAM = prefillServiceConfig('steam');
const SIZE = t('prefill.commands.estimatedSizeValue', { size: '4.88 KB' });
/** The three platforms the page starts with, so the answer changes no platform. */
const SAVED = {
  ...prefillAnswers()['/api/system/prefill-defaults'],
  operatingSystems: ['windows', 'linux', 'macos'],
  mode: 'full'
};

browserTest(
  'a game picked before the settings are read gets its size when they arrive',
  async (browser) => {
    const { context, page, asked, release } = await openPrefill(browser, STEAM, SAVED);
    try {
      await pickGame(page);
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
  const { context, page, release } = await openPrefill(browser, STEAM, SAVED);
  try {
    const card = page.locator('.cmd-center');
    await card.waitFor();
    const box = page.locator('.alert', { hasText: t('prefill.errors.failedLoadSettings') });
    const ended = await box.waitFor({ timeout: 15_000 }).then(
      () => true,
      () => false
    );
    assert.ok(ended, 'the read is still out after 15 seconds');
    assert.equal(await buttonOf(page, 'prefill-all').isVisible(), false, 'a run can be started');
    await release();
    await box.getByRole('button', { name: t('common.retry'), exact: true }).click();
    await box.waitFor({ state: 'detached' });
    await waitFor(() => canPress(buttonOf(page, 'prefill-all')), 'no run can be started');
    assert.equal(await card.locator('.skeleton-shimmer').count(), 0, 'a setting still loads');
  } finally {
    await context.close();
  }
});
