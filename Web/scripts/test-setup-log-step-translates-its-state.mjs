import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The log step of setup, opened while logs are read. Its state line reads the app's own word in the
 * reader's language, not the word the server sent.
 * Needs a build and `PLAYWRIGHT_PATH`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

for (const language of ['en', 'zh']) {
  test(`the running log step names its state in ${language}`, runsIfPlaywright, async () => {
    const t = translator(language);
    const base = answers();
    const stub = server({
      ...base,
      '/api/system/setup': {
        ...base['/api/system/setup'],
        isCompleted: false,
        currentSetupStep: 'log-processing'
      },
      '/api/logs/process/status': {
        isProcessing: true,
        operationId: '22222222-2222-4222-8222-222222222222',
        progress: 40,
        status: 'processing',
        linesProcessed: 120
      }
    });
    await withBrowser(async (browser) => {
      const { context, page } = await openTab(browser, {
        width: 390,
        language,
        route: (route) =>
          route.request().method() === 'GET' ? stub(route) : route.fulfill({ json: {} }),
        tab: 'dashboard',
        shown: `p:text-is("${t('initialization.logProcessing.lines')}")`
      });
      try {
        await page.evaluate(settle);
        const state = page
          .getByText(t('initialization.logProcessing.status'), { exact: true })
          .locator('xpath=following-sibling::p');
        assert.equal(await state.innerText(), t('status.words.running'));
      } finally {
        await context.close();
      }
    });
  });
}
