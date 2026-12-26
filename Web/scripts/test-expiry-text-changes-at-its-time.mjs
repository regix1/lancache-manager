import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, eventRow } from './live-refetch-harness.mjs';
import { openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Text that reads an end time against the clock while it draws changes when that time passes,
// with nothing else happening on the page (no read, no event, no click). Each screen below is
// opened in the built app (run `npm run build` first) with its end time a few seconds ahead; the
// page's clock then runs past it, staying under the live connection's timeout so no reconnect
// draws the page again. The screens: an event bar on the Events calendar, which reads "(Ended)"
// once its event ends, and the Xbox sign-in card in Management > Integrations, whose "Login valid
// for about N more days" line must go once the sign-in has expired. Runs only with PLAYWRIGHT_PATH
// set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH, timeout: 120000 };
const en = translator('en');
// How far after its first answer each end time sits, and how far past it the clock then runs. Both stay
// well under the live connection's 30 s timeout, counted from the page's load.
const AHEAD_MS = 15000;
const PAST_MS = 2000;

const EVENT_NAME = 'Winter LAN';
const XBOX_TITLE = en('management.sections.integrations.xboxDaemonStatus.title');

// The end time of the open screen, in ms since 1970: the page's clock runs from real time. The first
// answer sets it and every later one repeats it, since the page reads again while its clock runs.
let endsMs = null;

/** A route answering `paths` with a body built around `endsMs`, then `answers` for the rest. */
const answeredAt = (answers, paths) => {
  const rest = server(answers);
  endsMs = null;
  return async (route) => {
    const { pathname } = new URL(route.request().url());
    if (route.request().method() === 'GET' && paths[pathname]) {
      endsMs ??= Date.now() + AHEAD_MS;
      await route.fulfill({ json: paths[pathname](endsMs) });
      return;
    }
    await rest(route);
  };
};

const screens = [
  {
    name: 'Events calendar bar',
    open: (browser) =>
      openTab(browser, {
        width: 1440,
        language: 'en',
        installedClock: true,
        route: answeredAt(adminAnswers, {
          '/api/events': (ends) => [
            {
              ...eventRow(
                7,
                EVENT_NAME,
                new Date(ends - 3600000).toISOString(),
                new Date(ends).toISOString()
              ),
              colorIndex: 2
            }
          ],
          '/api/events/active': () => []
        }),
        tab: 'events',
        shown: '.event-span-label'
      }),
    read: (page) =>
      page.evaluate(
        (name) =>
          [...globalThis.document.querySelectorAll('.event-span-label')]
            .map((label) => label.textContent.trim())
            .find((text) => text.includes(name)) ?? null,
        EVENT_NAME
      ),
    before: (text) => text === EVENT_NAME,
    after: (text) => text?.includes(en('events.ended'))
  },
  {
    name: 'Xbox sign-in card',
    open: async (browser) => {
      const opened = await openTab(browser, {
        width: 1440,
        language: 'en',
        installedClock: true,
        stored: { 'management-active-section': 'integrations' },
        route: answeredAt(adminAnswers, {
          '/api/xbox/game-mappings/auth-status': (ends) => ({
            isAuthenticated: true,
            canManage: true,
            canSignIn: true,
            canLogout: true,
            canCancel: false,
            canRecover: false,
            displayName: 'uitest-player',
            lastCollectionUtc: null,
            gamesDiscovered: 0,
            loginInProgress: false,
            expiresAtUtc: new Date(ends).toISOString()
          })
        }),
        tab: 'management',
        shown: `text=${XBOX_TITLE}`
      });
      await opened.page.getByText(XBOX_TITLE, { exact: true }).first().click();
      await opened.page.waitForTimeout(400);
      return opened;
    },
    read: (page) =>
      page.evaluate(
        () =>
          [...globalThis.document.querySelectorAll('p')]
            .map((line) => line.textContent.trim())
            .find((text) => /Login valid for about/.test(text)) ?? null
      ),
    before: (text) =>
      text ===
      en('management.sections.integrations.xboxDaemonStatus.loginExpiresInDays', { count: 1 }),
    // Past its expiry the sign-in is no longer valid, so no line may say it is.
    after: (text) => text === null
  }
];

test('an end time read while drawing changes its text once it passes', runsIfPlaywright, () =>
  withBrowser(async (browser) => {
    const wrong = [];
    for (const screen of screens) {
      const { context, page } = await screen.open(browser);
      try {
        await page.evaluate(settle);
        const before = await screen.read(page);
        assert.ok(
          screen.before(before),
          `${screen.name}: before its end time it reads "${before}"`
        );
        const pageNow = await page.evaluate(() => Date.now());
        const runMs = Math.max(0, endsMs - pageNow) + PAST_MS;
        await page.clock.runFor(runMs);
        await page.evaluate(settle);
        const pageAfter = await page.evaluate(() => Date.now());
        assert.ok(
          pageAfter > endsMs,
          `${screen.name}: the page's clock reads ${pageAfter}, not past the end time`
        );
        const after = await screen.read(page);
        if (!screen.after(after)) {
          wrong.push(`${screen.name}: ${runMs} ms on, past its end time, still "${after}"`);
        }
      } finally {
        await context.close();
      }
    }
    assert.ok(screens.length > 0, 'no screen was read');
    assert.deepEqual(wrong, [], 'text kept reading an end time that had passed');
  })
);
