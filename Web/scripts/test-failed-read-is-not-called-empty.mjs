import assert from 'node:assert/strict';
import {
  dashboardAnswers,
  openPrefillDialog,
  openSchedules,
  schedulesAnswers
} from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { prefillAnswers, SESSION_ID, steamHubRoute } from './prefill-page.mjs';
import { answerGet, openTab, showCardTab, shownText, waitFor } from './tab-page.mjs';
import { browserTest, english, server, settle, translator } from './transpile-module.mjs';

// The game picker says how many games a library holds, and that it holds none, only once the
// library was read. After a first read that failed it shows the failure and none of that, also
// while a Retry is out. A list that was read stays, with its count, when a later read fails. Both
// places that open the picker are checked. Compare Events on the Dashboard says that there are no
// events under the same rule. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');
const GAME = { appId: 730, name: 'Harbor Quest' };
const FAILURE = 'errors.steam.gameDetailsUnavailable';
const countOf = (games) => english('prefill.gameSelection.libraryTotal', { count: games });
const EMPTY = [countOf(0), t('prefill.gameSelection.libraryEmpty')];
const CLAIMS = [...EMPTY, t('prefill.gameSelection.libraryEmptyHelp')];
const claimsIn = (text) => CLAIMS.filter((claim) => text.includes(claim));

const PREFILL_PAGE = {
  url: `/api/steam-daemon/sessions/${SESSION_ID}/games`,
  listOf: (games) => games,
  route: steamHubRoute(server({ ...prefillAnswers(), '/api/prefill-admin/cache': [] })),
  open: async (browser, route) => {
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: { 'lancache-selected-service': 'steam' },
      route,
      tab: 'prefill',
      shown: '.prefill-log-card'
    });
    return { context, page, button: page.getByRole('button', { name: 'Select Apps' }).first() };
  }
};

const SCHEDULE = {
  url: '/api/system/prefill/persistent/games',
  listOf: (games) => ({
    games,
    cachedAppIds: [],
    outdatedAppIds: [],
    unknownAppIds: [],
    apps: []
  }),
  route: server(schedulesAnswers('dark-default')),
  open: async (browser, route) => {
    const { context, page } = await openSchedules(browser, { route });
    const dialog = await openPrefillDialog(page, t);
    const name = t('management.schedules.services.scheduledPrefill.config.actions.selectGames');
    return { context, page, button: dialog.getByRole('button', { name }) };
  }
};

/**
 * Opens the picker at a place above. `answers.next` is what its next read gets, or the promise of
 * it: a list of games, or null for a failure. `press` opens the picker again. `says` waits until
 * the picker shows a text and returns everything a person reads in it.
 */
const openPicker = async (browser, { url, listOf, route, open }, answers) => {
  const { context, page, button } = await open(browser, async (request) => {
    if (new URL(request.request().url()).pathname !== url) return route(request);
    const games = await answers.next;
    return games === null
      ? request.fulfill({ status: 503, json: { stageKey: FAILURE } })
      : request.fulfill({ json: listOf(games) });
  });
  const picker = page.getByRole('dialog', { name: t('prefill.gameSelection.title') });
  const press = async () => {
    await button.click();
    await picker.waitFor();
  };
  const read = async () => {
    await page.evaluate(settle);
    return picker.evaluate(shownText);
  };
  const says = async (text) => {
    await waitFor(
      async () => (await picker.evaluate(shownText)).includes(text),
      `the picker never said "${text}"`
    );
    return read();
  };
  await press();
  return { context, picker, press, read, says };
};

for (const [place, target] of [
  ['the Prefill page', PREFILL_PAGE],
  ['a schedule', SCHEDULE]
])
  browserTest(`${place}: a library that was not read is not called empty`, async (browser) => {
    const answers = { next: null };
    const { context, picker, press, says } = await openPicker(browser, target, answers);
    try {
      const failed = await says(t(FAILURE));
      // A library that was read and holds nothing is still called empty.
      answers.next = [];
      await picker.getByRole('button', { name: t('common.cancel'), exact: true }).click();
      await picker.waitFor({ state: 'detached' });
      await press();
      const empty = await says(EMPTY[0]);
      assert.ok(empty.includes(EMPTY[1]), `the empty library that was read: ${empty}`);
      assert.deepEqual(
        claimsIn(failed),
        [],
        `nobody has read the library, yet the picker says: ${failed}`
      );
    } finally {
      await context.close();
    }
  });

browserTest('the Prefill page: a Retry that is out claims nothing either', async (browser) => {
  const answers = { next: null };
  const { context, picker, read, says } = await openPicker(browser, PREFILL_PAGE, answers);
  try {
    await says(t(FAILURE));
    const retry = deferred();
    answers.next = retry.promise;
    await picker.getByRole('button', { name: t('common.retry'), exact: true }).click();
    const whileOut = await read();
    retry.resolve([GAME]);
    const loaded = await says(GAME.name);
    assert.ok(loaded.includes(countOf(1)), `the library that was read: ${loaded}`);

    answers.next = null;
    await picker
      .getByRole('button', { name: t('prefill.gameSelection.rescan'), exact: true })
      .click();
    const later = await says(t(FAILURE));
    assert.ok(
      later.includes(GAME.name) && later.includes(countOf(1)),
      `the last library that was read is gone: ${later}`
    );
    assert.deepEqual(
      claimsIn(whileOut),
      [],
      `nobody has read the library, yet the picker says: ${whileOut}`
    );
  } finally {
    await context.close();
  }
});

browserTest('Compare Events does not say that events are missing unread', async (browser) => {
  const EVENTS = '/api/events';
  const stub = { ...dashboardAnswers(), [EVENTS]: [], '/api/events/active': [] };
  /** What the card says once the read of the events got the answer `answer`. */
  const cardAfter = async (answer) => {
    let answered = 0;
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      route: answerGet(
        EVENTS,
        async (route) => {
          await route.fulfill(answer);
          answered += 1;
        },
        stub
      ),
      tab: 'dashboard',
      shown: '.line-trend-card'
    });
    try {
      await showCardTab(page, '.line-trend-card', 'widgets.eventCompare.title');
      await waitFor(() => answered > 0, 'the page never read its events');
      await page.evaluate(settle);
      return await page.locator('.line-trend-card').first().evaluate(shownText);
    } finally {
      await context.close();
    }
  };
  const none = t('widgets.eventCompare.noEventsTitle');
  const read = await cardAfter({ json: [] });
  assert.ok(read.includes(none), `the events were read and there are none: ${read}`);
  const failed = await cardAfter({ status: 503, json: {} });
  assert.ok(!failed.includes(none), `nobody has read the events, yet the card says: ${failed}`);
});
