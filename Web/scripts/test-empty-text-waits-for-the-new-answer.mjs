import assert from 'node:assert/strict';
import {
  adminAnswers,
  dashboardBatch,
  downloadsRoute,
  emptyRows,
  schedulesAnswers
} from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { prefillSessionAnswers } from './prefill-page.mjs';
import { widget } from './retry-card.mjs';
import {
  answers,
  epicMappings,
  managementCard,
  openTab,
  pickOption,
  sectionToggle,
  shownText,
  waitFor
} from './tab-page.mjs';
import { browserTest, builtAppOrigin, server, settle, translator } from './transpile-module.mjs';

// A list that holds nothing says so only about the filter, search or range that was read. While
// the read of a newly picked one is out, and after it failed, nobody knows whether anything
// matches it, so the page claims nothing. Each test empties a list, picks something else, holds
// its read and looks at what stands on the page. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');

/**
 * Opens a page whose GETs of `paths` get `next` (null is a failure), or the promise of it; `route`
 * answers the rest. `region` finds the part of the page a test reads. `says` waits until it shows a
 * text. `whileOut` makes `change`, returns what the region shows while the read that follows is
 * held, then answers that read and the later ones with `answer`.
 */
const openHeld = async (browser, { paths, next, route, region, ...target }) => {
  const reads = { next, asked: 0 };
  const { context, page, hub } = await openTab(browser, {
    width: 1440,
    language: 'en',
    ...target,
    route: async (request) => {
      if (!paths.includes(new URL(request.request().url()).pathname)) return route(request);
      reads.asked += 1;
      const answer = await reads.next;
      return answer === null
        ? request.fulfill({ status: 503, json: {} })
        : request.fulfill({ json: answer });
    }
  });
  const read = async () => {
    await page.evaluate(settle);
    return region(page).evaluate(shownText);
  };
  const says = (text) =>
    waitFor(async () => (await read()).includes(text), `the page never said "${text}"`);
  const whileOut = async (change, answer) => {
    const held = deferred();
    const before = reads.asked;
    reads.next = held.promise;
    await change();
    await waitFor(() => reads.asked > before, 'the page never asked for the new choice');
    const shown = await read();
    reads.next = answer;
    held.resolve(answer);
    return shown;
  };
  return { context, page, hub, reads, read, says, whileOut };
};

/** Fails with each of `claims` that a text in `readings` (what was going on: the text) holds. */
const claimsNothing = (claims, readings) => {
  const wrong = Object.entries(readings).flatMap(([when, text]) =>
    [...new Set(claims)]
      .filter((claim) => text.includes(claim))
      .map((claim) => `${when}: "${claim}"`)
  );
  assert.deepEqual(wrong, [], `nobody has read this yet, but the page says ${wrong.join('; ')}`);
};

browserTest('the run history claims nothing about a filter that was not read', async (browser) => {
  const HISTORY = '/api/system/schedules/history';
  const stub = schedulesAnswers('dark-default');
  const none = stub[HISTORY];
  const title = 'management.schedules.history.title';
  const empty = t('management.schedules.history.empty');
  const noMatches = t('management.schedules.history.noMatches');
  const { context, page, reads, read, says, whileOut } = await openHeld(browser, {
    paths: [HISTORY],
    next: none,
    route: server(stub),
    region: (shown) => managementCard(shown, title),
    stored: { 'management-active-section': 'schedules' },
    tab: 'management',
    shown: `text="${t(title)}"`
  });
  const pickStatus = (word) =>
    pickOption(page, page.locator('.schedule-history-filter--status .ed-trigger'), t(word));
  try {
    const toggle = sectionToggle(page, title);
    if ((await toggle.getAttribute('aria-expanded')) === 'false') await toggle.click();
    await says(empty);
    await pickStatus('status.words.failed');
    await says(noMatches);
    const out = await whileOut(() => pickStatus('status.words.canceled'), none);
    await says(noMatches);
    reads.next = null;
    await pickStatus('status.words.completed');
    await says(t('management.schedules.history.fetchError'));
    const failed = await read();
    claimsNothing([empty, noMatches], { 'the read is out': out, 'the read failed': failed });
  } finally {
    await context.close();
  }
});

const INTEGRATIONS = 'management.sections.integrations';
const LIBRARIES = {
  epic: epicMappings(2),
  xbox: epicMappings(2).map(({ appId, name, ...times }) => ({
    ...times,
    productId: appId,
    title: name
  }))
};

/** Opens the Game Library of `service`, whose rows and searches get `next`. `search` types in it. */
const openLibrary = async (browser, service, next) => {
  const path = `/api/${service}/game-mappings`;
  const card = `${INTEGRATIONS}.${service}DaemonStatus.title`;
  const labels = `${INTEGRATIONS}.${service}GameMappings`;
  const opened = await openHeld(browser, {
    paths: [path, `${path}/search`],
    next,
    route: server({ ...answers(), [`${path}/stats`]: { totalGames: 2 } }),
    region: (page) => managementCard(page, card),
    stored: { 'management-active-section': 'integrations' },
    tab: 'management',
    shown: `text="${t(card)}"`
  });
  const region = managementCard(opened.page, card);
  await sectionToggle(opened.page, card).click();
  await region.getByText(t(`${labels}.title`), { exact: true }).click();
  return {
    ...opened,
    noGames: t(`${labels}.noGames`),
    noResults: t(`${labels}.noResults`),
    search: (text) => region.getByPlaceholder(t(`${labels}.search`)).fill(text)
  };
};

browserTest('a game library that was not read is not called empty', async (browser) => {
  const readings = {};
  const claims = [];
  for (const [service, games] of Object.entries(LIBRARIES)) {
    const first = deferred();
    const library = await openLibrary(browser, service, first.promise);
    const { context, reads, read, says, whileOut, noGames, noResults, search } = library;
    try {
      await waitFor(() => reads.asked > 0, `the ${service} library was never read`);
      readings[`${service}, the first read is out`] = await read();
      reads.next = games;
      first.resolve(games);
      await says('Epic Catalog Title 1');
      reads.next = [];
      await search('zz');
      await says(noResults);
      readings[`${service}, the search was cleared`] = await whileOut(() => search(''), []);
      // A library that was read and holds nothing is still called empty.
      await says(noGames);
      claims.push(noGames);
    } finally {
      first.resolve(games);
      await context.close();
    }
  }
  claimsNothing(claims, readings);
});

browserTest('a game library claims nothing about a search that is out', async (browser) => {
  const readings = {};
  const claims = [];
  for (const [service, games] of Object.entries(LIBRARIES)) {
    const library = await openLibrary(browser, service, games);
    const { context, reads, says, whileOut, noResults, search } = library;
    try {
      await says('Epic Catalog Title 1');
      reads.next = [];
      await search('zz');
      await says(noResults);
      readings[`${service}, the next search is out`] = await whileOut(() => search('Title'), games);
      await says('Epic Catalog Title 1');
      claims.push(noResults);
    } finally {
      await context.close();
    }
  }
  claimsNothing(claims, readings);
});

browserTest('the prefill history claims nothing about a filter that is out', async (browser) => {
  const SESSIONS = '/api/prefill-admin/sessions';
  const stub = { ...prefillSessionAnswers(), [`${SESSIONS}/active`]: [] };
  const claims = ['noSessionsFound', 'noSessionsFoundDesc'].map((key) =>
    t(`management.prefillSessions.${key}`)
  );
  const { context, page, says, whileOut } = await openHeld(browser, {
    paths: [SESSIONS],
    next: stub[SESSIONS],
    route: server(stub),
    region: (shown) => managementCard(shown, 'management.prefillSessions.sessionHistory'),
    stored: { 'management-active-section': 'prefill-sessions' },
    tab: 'management',
    shown: '.prefill-filter-status'
  });
  const pick = (filter, label) => () =>
    pickOption(page, page.locator(`.prefill-filter-${filter} .ed-trigger`), label);
  try {
    await says(claims[1]);
    const status = await whileOut(pick('status', t('status.words.canceled')), stub[SESSIONS]);
    await says(claims[1]);
    const platform = await whileOut(
      pick('platform', t('management.prefillSessions.platformFilters.epic')),
      stub[SESSIONS]
    );
    await says(claims[1]);
    claimsNothing(claims, { 'another status': status, 'another service': platform });
  } finally {
    await context.close();
  }
});

/** Picks the time range `range` in the header of the page. */
const pickRange = async (page, range) => {
  await page.getByRole('button', { name: t('common.timeFilter.title'), exact: true }).click();
  await page.evaluate(settle);
  await page.getByText(t(`common.timeFilter.options.${range}.label`), { exact: true }).click();
};

const NO_ROWS = emptyRows(`${builtAppOrigin}/api/downloads/retro`);
const DOWNLOADS_CLAIMS = [
  'downloads.tab.emptyRange.title',
  'downloads.tab.emptyRecorded',
  'ui.dropdown.noMatches'
].map((key) => t(key));

for (const [view, { list, says: said }] of Object.entries({
  normal: { list: 'main', says: 'downloads.tab.emptyRange.title' },
  retro: { list: '.retro-table-container', says: 'ui.dropdown.noMatches' }
}))
  browserTest(`the ${view} Downloads list claims nothing unread`, async (browser) => {
    const { context, page, hub, reads, says, whileOut } = await openHeld(browser, {
      paths: ['/api/downloads/retro'],
      next: NO_ROWS,
      route: downloadsRoute(),
      region: (shown) => shown.locator(list).first(),
      stored: { lancache_time_range: '24h', lancache_downloads_view_mode: view },
      tab: 'downloads',
      shown: '.downloads-header'
    });
    try {
      await hub.handshakesReach(1);
      await says(t(said));
      const range = await whileOut(() => pickRange(page, '7d'), NO_ROWS);
      await says(t(said));
      // The live connection comes back while the read is out, and the page asks once more.
      const reconnected = await whileOut(async () => {
        const before = reads.asked;
        await pickRange(page, '30d');
        await waitFor(() => reads.asked > before, 'the page never asked for the new range');
        hub.drop();
        await hub.handshakesReach(2);
        await waitFor(() => reads.asked > before + 1, 'the page never asked after the reconnect');
      }, NO_ROWS);
      await says(t(said));
      const search = await whileOut(
        () => page.getByPlaceholder(t('downloads.tab.searchPlaceholder')).fill('harbor'),
        NO_ROWS
      );
      await says(t('ui.dropdown.noMatches'));
      claimsNothing(DOWNLOADS_CLAIMS, {
        'another range': range,
        'another range, after a reconnect': reconnected,
        'a search': search
      });
    } finally {
      await context.close();
    }
  });

browserTest('the box above the Retro table claims nothing unread', async (browser) => {
  const title = t('downloads.tab.emptyRange.title');
  const { context, page, says, whileOut } = await openHeld(browser, {
    paths: ['/api/downloads/retro'],
    next: NO_ROWS,
    route: downloadsRoute(),
    region: (shown) => shown.locator('main'),
    stored: { lancache_time_range: '24h', lancache_downloads_view_mode: 'retro' },
    tab: 'downloads',
    shown: '.downloads-header'
  });
  try {
    await says(title);
    const range = await whileOut(() => pickRange(page, '7d'), NO_ROWS);
    await says(title);
    claimsNothing([title], { 'another range': range });
  } finally {
    await context.close();
  }
});

browserTest('a typed Downloads search finds nothing before it is sent', async (browser) => {
  const noMatches = t('ui.dropdown.noMatches');
  const typed = {};
  for (const view of ['normal', 'retro']) {
    const { context, page, reads, says } = await openHeld(browser, {
      paths: ['/api/downloads/retro'],
      next: NO_ROWS,
      route: downloadsRoute(),
      region: (shown) => shown.locator('main'),
      stored: { lancache_time_range: 'live', lancache_downloads_view_mode: view },
      tab: 'downloads',
      shown: '.downloads-header',
      installedClock: true
    });
    try {
      await says(t('downloads.tab.emptyRecorded'));
      // The page sends a search a moment after the last key, so its clock stands still here.
      await page.clock.pauseAt(await page.evaluate(() => Date.now() + 1000));
      const before = reads.asked;
      await page.getByPlaceholder(t('downloads.tab.searchPlaceholder')).fill('harbor');
      // `settle` counts frames, which stand still too: a list that fades out is waited for here.
      await page.evaluate(() =>
        Promise.allSettled(
          globalThis.document
            .getAnimations()
            .filter((animation) => animation instanceof globalThis.CSSTransition)
            .map((animation) => animation.finished)
        )
      );
      typed[view] = await page.locator('main').evaluate(shownText);
      assert.equal(reads.asked, before, `the ${view} view has not sent the search yet`);
      await page.clock.resume();
      await waitFor(() => reads.asked > before, `the ${view} view never sent the search`);
      await says(noMatches);
    } finally {
      await context.close();
    }
  }
  claimsNothing([noMatches], typed);
});

browserTest('Peak Usage Hours claims nothing about a range that is out', async (browser) => {
  const BATCH = '/api/dashboard/batch';
  const now = Math.floor(Date.now() / 1000);
  const quiet = {
    ...dashboardBatch(),
    hourlyActivity: {
      hours: Array.from({ length: 24 }, (_, hour) => ({ hour, downloads: 0, bytesServed: 0 })),
      peakHour: 0,
      totalDownloads: 0,
      totalBytesServed: 0,
      daysInPeriod: 1,
      periodStart: now - 86_400,
      periodEnd: now,
      period: 'filtered'
    }
  };
  const title = 'widgets.peakUsageHours.title';
  const claims = [
    t('widgets.peakUsageHours.noDataTitle'),
    t('widgets.peakUsageHours.noDataAvailable')
  ];
  const { context, page, says, whileOut } = await openHeld(browser, {
    paths: [BATCH],
    next: quiet,
    route: server(adminAnswers),
    region: widget(title),
    stored: { lancache_time_range: '24h' },
    tab: 'dashboard',
    shown: `text="${t(title)}"`
  });
  try {
    await says(claims[1]);
    const range = await whileOut(() => pickRange(page, '7d'), quiet);
    await says(claims[1]);
    claimsNothing(claims, { 'another range': range });
  } finally {
    await context.close();
  }
});
