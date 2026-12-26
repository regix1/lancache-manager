import assert from 'node:assert/strict';
import { openDemo } from './downloads-demo.mjs';
import { dashboardAnswers } from './live-refetch-harness.mjs';
import { answers, openTab, showing, shownText, showTab } from './tab-page.mjs';
import { browserTest, declaredValue, server, settle, translator } from './transpile-module.mjs';

// An empty view tells a reader to do something only when this reader can do it. A plain account and
// Demo Mode create no events, so an empty month tells them only that it is empty, and a plain
// account cannot open the page where the cache is scanned. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');
const CALENDAR = '.calendar-controls';
const PLAIN = { sessionType: 'user', isMainAdmin: false };

/** Opens the Events page of an install without events, signed in with the fields `account`. */
const openEvents = (browser, account = {}) => {
  const stub = answers();
  stub['/api/auth/status'] = { ...stub['/api/auth/status'], ...account };
  stub['/api/events'] = [];
  stub['/api/events/active'] = [];
  return openTab(browser, {
    width: 1440,
    language: 'en',
    route: server(stub),
    tab: 'events',
    shown: CALENDAR
  });
};

const READERS = {
  'the main admin': { creates: true, open: openEvents },
  'another admin': {
    creates: true,
    open: (browser) => openEvents(browser, { isMainAdmin: false })
  },
  'a plain account': {
    creates: false,
    open: (browser) => openEvents(browser, PLAIN)
  },
  'Demo Mode': {
    creates: false,
    open: async (browser) => {
      const opened = await openDemo(browser, { width: 1440 });
      assert.ok(
        await showTab(opened.page, 'events', showing(opened.page, CALENDAR)),
        'the Events page never showed'
      );
      return opened;
    }
  }
};

for (const [reader, { creates, open }] of Object.entries(READERS))
  browserTest(
    `an empty month ${creates ? 'tells' : 'does not tell'} ${reader} to click a day`,
    async (browser) => {
      const { context, page } = await open(browser);
      try {
        const body = page.locator('body');
        const read = async () => {
          await page.evaluate(settle);
          return body.evaluate(shownText);
        };
        // A later month has only days to come, and Demo Mode has events in the first ones.
        const empty = t('events.calendar.emptyMonth', { month: '' }).trim();
        let shown = '';
        for (let months = 0; months < 12 && !shown.includes(empty); months += 1) {
          await page.locator('.calendar-nav__next').click();
          shown = await read();
        }
        assert.ok(shown.includes(empty), 'no month without events within a year');

        await page.locator('.calendar-day').nth(9).click();
        await page.evaluate(settle);
        assert.equal(
          (await page.getByRole('dialog').count()) > 0,
          creates,
          `whether a click on a day opens the new event of ${reader}`
        );
        assert.equal(
          shown.includes(t('events.calendar.emptyMonthHint')),
          creates,
          `whether the empty month tells ${reader} to click a day to create an event`
        );
      } finally {
        await context.close();
      }
    }
  );

// The Cache Files card is hidden until a reader turns it on.
const CARDS_SHOWN = declaredValue(
  'src/utils/constants.ts',
  'STORAGE_KEYS'
).DASHBOARD_CARD_VISIBILITY;

browserTest('only an admin is told to scan the cache in Management', async (browser) => {
  /** Everything the Dashboard says to the reader `account` while no cache scan is stored. */
  const dashboardOf = async (account) => {
    const stub = dashboardAnswers();
    const batch = stub['/api/dashboard/batch'];
    stub['/api/auth/status'] = { ...stub['/api/auth/status'], ...account };
    stub['/api/dashboard/batch'] = { ...batch, cache: { ...batch.cache, hasCacheScan: false } };
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: { [CARDS_SHOWN]: JSON.stringify({ cacheFiles: true }) },
      route: server(stub),
      tab: 'dashboard',
      shown: `text="${t('dashboard.statCards.cacheFiles.term')}"`
    });
    try {
      await page.evaluate(settle);
      return await page.locator('body').evaluate(shownText);
    } finally {
      await context.close();
    }
  };
  const advice = t('dashboard.cards.noCacheScanData');
  const [admin, plain] = [await dashboardOf({}), await dashboardOf(PLAIN)];
  assert.ok(admin.includes(advice), `an admin is not told how to get the number: ${admin}`);
  assert.ok(
    !plain.includes(advice),
    `a plain account cannot open Management > Cache, yet the Dashboard tells it: ${advice}`
  );
});
