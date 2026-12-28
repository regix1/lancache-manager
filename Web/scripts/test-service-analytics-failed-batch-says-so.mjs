import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers } from './live-refetch-harness.mjs';
import { CARD, HEADER } from './service-analytics-page.mjs';
import { openTab, resize } from './tab-page.mjs';
import { builtAppOrigin, server, settle, translator, withBrowser } from './transpile-module.mjs';

// The Dashboard of the built app (run `npm run build` first) when its batch read answers 500.
// The page says the read failed and offers Retry, and the Service Analytics card never stands as
// a title and tabs over an empty body, at 320, 390, 1024 and 1440 px. Runs only with
// PLAYWRIGHT_PATH set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const en = translator('en');
const WIDTHS = [320, 390, 1024, 1440];

/** Runs in the page: the Service Analytics card's drawn text below its header, and its height. */
const cardBelowHeader = ({ card, header }) => {
  const element = globalThis.document.querySelector(card);
  if (!element) return null;
  const head = globalThis.document.querySelector(header);
  return {
    text: element.innerText
      .replace(head?.innerText ?? '', '')
      .replace(/\s+/g, ' ')
      .trim(),
    height: Math.round(element.getBoundingClientRect().height)
  };
};

test('a failed batch never leaves Service Analytics empty under its title', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const answer = server(adminAnswers);
    const route = async (request) => {
      if (request.request().url().startsWith(`${builtAppOrigin}/api/dashboard/batch`)) {
        await request.fulfill({ status: 500, json: { error: 'boom' } });
        return;
      }
      await answer(request);
    };
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: { lancache_time_range: 'live' },
      route,
      tab: 'dashboard',
      shown: CARD
    });
    try {
      await page
        .getByRole('alert')
        .filter({ hasText: en('dashboard.errors.loadFailed') })
        .getByRole('button', { name: en('common.retry') })
        .first()
        .waitFor({ state: 'visible' });
      await page.waitForTimeout(1500);
      const wrong = [];
      for (const width of WIDTHS) {
        await resize(page, width);
        await page.evaluate(settle);
        assert.equal(await page.evaluate(() => globalThis.innerWidth), width, 'viewport');
        const retries = await page
          .getByRole('button', { name: en('common.retry') })
          .filter({ visible: true })
          .count();
        if (retries === 0) wrong.push(`${width} px: no Retry on the page`);
        const below = await page.evaluate(cardBelowHeader, { card: CARD, header: HEADER });
        if (below && below.text === '') {
          wrong.push(`${width} px: Service Analytics is ${below.height} px with nothing in it`);
        }
      }
      assert.deepEqual(wrong, [], 'the failed batch leaves no reason or way on');
    } finally {
      await context.close();
    }
  })
);
