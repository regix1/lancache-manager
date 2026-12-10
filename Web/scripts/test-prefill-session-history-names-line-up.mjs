import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openTab } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

/**
 * Management > Prefill Sessions > Session History with every status shown: the active row carries
 * a status dot and the ended rows carry a badge instead, and the session names of all of them still
 * start at one left edge, so the list reads as one column.
 */

const SESSIONS = '/api/prefill-admin/sessions';
const iso = (seconds) => new Date(Date.now() + seconds * 1000).toISOString();
const history = ['Active', 'Orphaned', 'Canceled', 'Failed'].map((status, index) => ({
  id: index + 1,
  sessionId: `history-${index}`,
  containerName: `prefill-steam-${index}`,
  accountUsername: 'history-admin',
  status,
  isAuthenticated: status === 'Active',
  createdAtUtc: iso(-3600 * (index + 1)),
  endedAtUtc: status === 'Active' ? undefined : iso(-600),
  expiresAtUtc: iso(3600),
  isLive: status === 'Active',
  platform: 'Steam',
  username: `steamuser${index}`
}));

for (const width of [1440, 390, 320]) {
  test(
    `session history names start at one left edge at ${width} px`,
    { skip: !process.env.PLAYWRIGHT_PATH },
    async () => {
      await withBrowser(async (browser) => {
        const { context, page } = await openTab(browser, {
          width,
          language: 'en',
          stored: { 'management-active-section': 'prefill-sessions' },
          route: server({
            ...answers(),
            [SESSIONS]: { sessions: history, totalCount: history.length, page: 1, pageSize: 20 },
            [`${SESSIONS}/active`]: []
          }),
          tab: 'management',
          shown: '.session-row .mgmt-row__title'
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), width);
          const rows = await page.$$eval('.session-row', (found) =>
            found.map((row) => ({
              name: row.querySelector('.mgmt-row__title')?.textContent ?? '',
              nameLeft: Math.round(
                row.querySelector('.mgmt-row__title')?.getBoundingClientRect().left ?? Number.NaN
              )
            }))
          );
          assert.deepEqual(
            rows.map((row) => row.name),
            history.map((session) => session.username),
            'the history list did not draw one row per stored session'
          );
          const lefts = new Set(rows.map((row) => row.nameLeft));
          assert.equal(
            lefts.size,
            1,
            `session names start at different left edges: ${rows
              .map((row) => `${row.name}=${row.nameLeft}px`)
              .join(', ')}`
          );
        } finally {
          await context.close();
        }
      });
    }
  );
}
