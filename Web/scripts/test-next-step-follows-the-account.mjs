import assert from 'node:assert/strict';
import { openDemo } from './downloads-demo.mjs';
import { dashboardAnswers } from './live-refetch-harness.mjs';
import { prefillSessionAnswers } from './prefill-page.mjs';
import {
  answerGet,
  GUEST,
  openEvents,
  openSection,
  openTab,
  readBy,
  showCardTab,
  shownText,
  waitFor
} from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// An empty list names the next step only to a reader who can take it: only an admin outside Demo
// Mode creates events, bans a guest and adds a persistent container. Compare Events is open to a
// guest too, and a guest whose events could not be read is told so and gets a Retry. Needs a build
// and `PLAYWRIGHT_PATH`.

const t = translator('en');
const PLAIN = { sessionType: 'user', isMainAdmin: false };
const EVENTS = '/api/events';

const openCompare = async (browser, account, answer = { json: [] }) => {
  const stub = { ...dashboardAnswers(), [`${EVENTS}/active`]: [] };
  let answered = 0;
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    route: answerGet(
      EVENTS,
      async (route) => {
        await route.fulfill(typeof answer === 'function' ? answer() : answer);
        answered += 1;
      },
      readBy(stub, account)
    ),
    tab: 'dashboard',
    shown: '.line-trend-card'
  });
  await showCardTab(opened.page, '.line-trend-card', 'widgets.eventCompare.title');
  await waitFor(() => answered > 0, 'the page never read its events');
  return opened;
};

const openPrefillSessions = (browser, account) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'prefill-sessions' },
    route: server(readBy(prefillSessionAnswers(), account)),
    tab: 'management',
    shown: '.prefill-filter-status'
  });

/** Each empty list: its page, what says that it is empty, and the next step it may name. */
const LISTS = {
  'the event list': {
    open: async (browser, account) => {
      const opened = await openEvents(browser, account);
      await opened.page.getByRole('radio', { name: t('events.view.list'), exact: true }).click();
      return opened;
    },
    empty: 'events.list.empty.title',
    next: 'events.list.empty.description'
  },
  'Compare Events': {
    open: openCompare,
    empty: 'widgets.eventCompare.noEventsTitle',
    next: 'widgets.eventCompare.noEventsDesc'
  },
  'the banned guests': {
    open: openPrefillSessions,
    empty: 'management.prefillSessions.bannedUsers.noBannedUsers',
    next: 'management.prefillSessions.bannedUsers.noBannedUsersDesc'
  },
  'the persistent containers': {
    open: openPrefillSessions,
    empty: 'management.prefillSessions.persistentSessions.noContainers',
    next: 'management.prefillSessions.persistentSessions.noContainersDesc'
  }
};

for (const [name, { open, empty, next }] of Object.entries(LISTS))
  browserTest(`${name}: only an admin is told the next step`, async (browser) => {
    for (const [reader, account, told] of [
      ['an admin', {}, true],
      ['a plain account', PLAIN, false]
    ]) {
      const { context, page } = await open(browser, account);
      try {
        if (name === 'the banned guests' && account === PLAIN) {
          await page
            .getByText(t('management.prefillSessions.sessionHistory'), { exact: true })
            .first()
            .waitFor();
          await page.evaluate(settle);
          const shown = await page.locator('body').evaluate(shownText);
          assert.ok(
            !shown.includes(t('management.prefillSessions.bannedUsers.title')),
            `a plain account still sees Banned Users: ${shown}`
          );
          assert.ok(!shown.includes(t(empty)), `a plain account still sees ${empty}: ${shown}`);
          continue;
        }
        await page.getByText(t(empty), { exact: true }).first().waitFor();
        await page.evaluate(settle);
        const shown = await page.locator('body').evaluate(shownText);
        assert.equal(shown.includes(t(next)), told, `${reader} reads: ${shown}`);
      } finally {
        await context.close();
      }
    }
  });

browserTest('a guest whose events were not read gets the reason and a Retry', async (browser) => {
  let next = { status: 503, json: {} };
  const { context, page } = await openCompare(browser, GUEST, () => next);
  const card = page.locator('.line-trend-card').first();
  const says = () => card.evaluate(shownText);
  try {
    await waitFor(
      async () => (await says()).includes(t('events.errors.fetchFailed')),
      'the card never says that the events could not be read'
    );
    const failed = await says();
    assert.ok(failed.includes(t('common.errors.serverUnreachable')), `no reason: ${failed}`);
    assert.ok(!failed.includes(t('widgets.eventCompare.noEventsTitle')), `called empty: ${failed}`);

    next = { json: [] };
    await card.getByRole('button', { name: t('common.retry'), exact: true }).click();
    await waitFor(
      async () => (await says()).includes(t('widgets.eventCompare.noEventsTitle')),
      'the Retry did not read the events again'
    );
    const read = await says();
    assert.ok(!read.includes(t('events.errors.fetchFailed')), `the failure stays: ${read}`);
    assert.ok(!read.includes(t('widgets.eventCompare.noEventsDesc')), `a guest reads: ${read}`);
  } finally {
    await context.close();
  }
});

browserTest('Demo Mode is told to ban nobody', async (browser) => {
  const { context, page } = await openDemo(browser, { width: 1440 });
  try {
    await openSection(page, 'prefillSessions');
    const shown = await page.locator('body').evaluate(shownText);
    const { empty, next } = LISTS['the banned guests'];
    assert.ok(shown.includes(t(empty)), `the list of banned guests is not empty: ${shown}`);
    assert.ok(!shown.includes(t(next)), `Demo Mode bans nobody, yet it reads: ${t(next)}`);
  } finally {
    await context.close();
  }
});
