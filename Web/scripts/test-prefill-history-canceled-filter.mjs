import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Management > Prefill Sessions > Session History: the status filter offers the shared Canceled word
 * for sessions a person stopped, and choosing it reads the history with `status=Canceled`, the stored
 * status those rows carry.
 */

const t = translator('en');
const SESSIONS = '/api/prefill-admin/sessions';

test(
  'the session history filter offers Canceled and reads the canceled sessions when chosen',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const statusReads = [];
      const serve = server({
        ...answers(),
        [SESSIONS]: { sessions: [], totalCount: 0 },
        [`${SESSIONS}/active`]: []
      });
      const route = (request) => {
        const url = new URL(request.request().url());
        if (url.pathname === SESSIONS) statusReads.push(url.searchParams.get('status'));
        return serve(request);
      };
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'prefill-sessions' },
        route,
        tab: 'management',
        shown: '.prefill-filter-status'
      });
      try {
        assert.ok(statusReads.length > 0, 'the section never read its session history');
        assert.deepEqual(
          statusReads.filter((status) => status !== null),
          [],
          'the history was read with a status filter before one was chosen'
        );

        await page.locator('.prefill-filter-status .ed-trigger').click();
        await page.evaluate(settle);
        const canceled = page.locator('.ed-dropdown [role="option"]', {
          hasText: t('status.words.canceled')
        });
        assert.equal(await canceled.count(), 1, 'the status filter offers no Canceled choice');

        const filtered = page.waitForRequest((request) => {
          const url = new URL(request.url());
          return url.pathname === SESSIONS && url.searchParams.has('status');
        });
        await canceled.click();
        const sent = new URL((await filtered).url());
        assert.equal(sent.searchParams.get('status'), 'Canceled');
      } finally {
        await context.close();
      }
    });
  }
);
