import assert from 'node:assert/strict';
import {
  dashboardAnswers,
  dashboardBatch,
  schedulesAnswers,
  SLACK_PX
} from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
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
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// Each card that speaks about the chosen range shows its waiting picture, not its empty text, while
// a newly picked range is read, and keeps its height. A sentence that is true whatever that range
// answers stays. The schedule history and the game library do the same before a first answer and
// for a new filter, and after a failed read. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');
const BATCH = '/api/dashboard/batch';

const metric = { data: [], trend: 'stable' };
/** A range with nothing in it, on a server whose cache holds data and whose every read worked. */
const QUIET = {
  ...dashboardBatch(),
  ...dashboardAnswers()[BATCH],
  sparklines: {
    bandwidthSaved: metric,
    cacheHitRatio: metric,
    totalServed: metric,
    addedToCache: metric,
    period: '24h'
  },
  cacheSnapshot: {
    hasData: false,
    startUsedSize: 0,
    endUsedSize: 0,
    averageUsedSize: 0,
    totalCacheSize: 0,
    snapshotCount: 0,
    isEstimate: false,
    nextSnapshotUtc: null
  }
};

/** A server whose GET of `path` gets what `reads.next` resolves to; null is a failure. */
const heldServer = (path, stub, reads) => {
  const rest = server(stub);
  return async (route) => {
    if (new URL(route.request().url()).pathname !== path) return rest(route);
    reads.asked += 1;
    const answer = await reads.next;
    return answer === null
      ? route.fulfill({ status: 503, json: {} })
      : route.fulfill({ json: answer });
  };
};

const pickRange = async (page, range) => {
  await page.getByRole('button', { name: t('common.timeFilter.title'), exact: true }).click();
  await page.evaluate(settle);
  await page
    .locator('.ed-option')
    .filter({ hasText: t(`common.timeFilter.options.${range}.description`) })
    .click();
};

const heightOf = async (region) => Math.round((await region.boundingBox()).height);

/** The visible loading rows of `region`; the ones that only hold a height are not drawn. */
const loadingRows = (region) => region.locator('[aria-busy="true"]').locator('visible=true');

/**
 * Opens `tab` on the last 24 hours with nothing recorded, waits for the empty text of every card,
 * picks `range` and holds its read. Hands `look` each card's text and height before and while the
 * read is out, then answers and waits for the empty texts again.
 */
const whileRangeIsOut = async (browser, { tab, width, cards, range, look }) => {
  const reads = { next: QUIET, asked: 0 };
  const { context, page } = await openTab(browser, {
    width,
    language: 'en',
    stored: { lancache_time_range: '24h' },
    route: heldServer(BATCH, dashboardAnswers(), reads),
    tab,
    shown: `text="${t(Object.values(cards)[0].empty)}"`
  });
  const held = deferred();
  const readCards = async () => {
    await page.evaluate(settle);
    const seen = {};
    for (const [name, { find }] of Object.entries(cards)) {
      seen[name] = {
        text: await find(page).evaluate(shownText),
        height: await heightOf(find(page))
      };
    }
    return seen;
  };
  const allEmpty = async () =>
    Object.entries(await readCards()).every(([name, { text }]) =>
      text.includes(t(cards[name].empty))
    );
  try {
    await waitFor(allEmpty, 'a card with nothing in its range never said so');
    const before = await readCards();
    const asked = reads.asked;
    reads.next = held.promise;
    await pickRange(page, range);
    await waitFor(() => reads.asked > asked, 'the page never asked for the new range');
    await look(before, await readCards());
    reads.next = QUIET;
    held.resolve(QUIET);
    if (range !== 'live') {
      await waitFor(allEmpty, 'a card never said that the new range is empty too');
    }
  } finally {
    held.resolve(QUIET);
    await context.close();
  }
};

const DASHBOARD = {
  ...Object.fromEntries(
    ['bandwidthSaved', 'cacheHitRatio', 'addedToCache', 'totalServed'].map((key) => [
      t(`dashboard.cards.${key}`),
      {
        find: (page) => page.locator(`[data-card-key="${key}"]`),
        empty: 'common.statCard.noDataInRange'
      }
    ])
  ),
  Bandwidth: {
    find: widget('widgets.bandwidthTrend.title'),
    empty: 'widgets.bandwidthTrend.noDataTitle'
  },
  'Cache Growth': {
    find: widget('widgets.cacheGrowthTrend.title'),
    empty: 'widgets.cacheGrowthTrend.noDataTitle'
  },
  'Top Clients': {
    find: (page) =>
      page
        .locator('.themed-card, .glass-card')
        .filter({ has: page.locator('.top-clients-controls') })
        .last(),
    empty: 'dashboard.topClients.noData'
  },
  'Service Analytics': {
    find: (page) =>
      page
        .locator('.themed-card, .glass-card')
        .filter({ has: page.locator('.service-analytics-controls') })
        .last(),
    empty: 'dashboard.serviceAnalytics.empty.title'
  },
  'Recent Downloads': {
    find: (page) => page.locator('.recent-downloads-panel'),
    empty: 'dashboard.downloadsPanel.emptyStates.noDownloads'
  }
};
const CLIENTS = {
  Clients: {
    find: (page) =>
      page
        .locator('.themed-card, .glass-card')
        .filter({ has: page.locator('.clients-sort-controls') })
        .last(),
    empty: 'clients.empty'
  }
};

for (const [tab, cards] of Object.entries({ dashboard: DASHBOARD, clients: CLIENTS }))
  for (const width of [1440, 390])
    browserTest(`the ${tab} cards wait for a new range at ${width}px`, async (browser) => {
      await whileRangeIsOut(browser, {
        tab,
        width,
        cards,
        range: '7d',
        look: (before, out) => {
          const wrong = Object.entries(cards).flatMap(([name, { empty }]) => [
            ...(out[name].text.includes(t(empty)) ? [`${name} says "${t(empty)}"`] : []),
            ...(out[name].height === before[name].height
              ? []
              : [`${name} goes from ${before[name].height} to ${out[name].height} px`])
          ]);
          assert.deepEqual(wrong, [], `nobody has read this range yet, but ${wrong.join('; ')}`);
        }
      });
    });

browserTest('Cache Growth asks for a range at once on Live', async (browser) => {
  const card = { 'Cache Growth': DASHBOARD['Cache Growth'] };
  await whileRangeIsOut(browser, {
    tab: 'dashboard',
    width: 1440,
    cards: card,
    range: 'live',
    look: (_before, out) =>
      assert.ok(
        out['Cache Growth'].text.includes(t('widgets.cacheGrowthTrend.liveRangeTitle')),
        'Live has no growth to read, so the card has nothing to wait for'
      )
  });
});

browserTest(
  'a drawn figure stays while a range is read, and a failure is named',
  async (browser) => {
    const series = { data: [3, 5, 4], trend: 'up' };
    const filled = {
      ...QUIET,
      sparklines: { ...QUIET.sparklines, bandwidthSaved: series, totalServed: series }
    };
    const reads = { next: filled, asked: 0 };
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: { lancache_time_range: '24h' },
      route: heldServer(BATCH, dashboardAnswers(), reads),
      tab: 'dashboard',
      shown: '[data-card-key="bandwidthSaved"] canvas'
    });
    const drawn = () =>
      page.locator('[data-card-key="bandwidthSaved"] canvas').locator('visible=true').count();
    const note = t('common.statCard.noDataInRange');
    const saved = () => page.locator('[data-card-key="bandwidthSaved"]').evaluate(shownText);
    const held = deferred();
    try {
      const asked = reads.asked;
      reads.next = held.promise;
      await pickRange(page, '7d');
      await waitFor(() => reads.asked > asked, 'the page never asked for the new range');
      await page.evaluate(settle);
      assert.equal(await drawn(), 1, 'the chart on screen was taken away for the read');

      reads.next = null;
      held.resolve(null);
      const retry = page.getByRole('button', { name: t('common.retry'), exact: true }).first();
      await waitFor(() => retry.isVisible(), 'the failed read was never named');
      reads.next = QUIET;
      await retry.click();
      await waitFor(async () => (await saved()).includes(note), 'the empty range is never named');
    } finally {
      held.resolve(null);
      await context.close();
    }
  }
);

browserTest('the run history shows loading rows until a filter is answered', async (browser) => {
  const HISTORY = '/api/system/schedules/history';
  const title = 'management.schedules.history.title';
  const stub = schedulesAnswers('dark-default');
  const none = stub[HISTORY];
  const first = deferred();
  const reads = { next: first.promise, asked: 0 };
  const { context, page } = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'schedules' },
    route: heldServer(HISTORY, stub, reads),
    tab: 'management',
    shown: `text="${t(title)}"`
  });
  const card = managementCard(page, title);
  const says = (key) =>
    waitFor(
      async () => (await card.evaluate(shownText)).includes(t(key)),
      `the history never said "${t(key)}"`
    );
  const second = deferred();
  try {
    const toggle = sectionToggle(page, title);
    if ((await toggle.getAttribute('aria-expanded')) === 'false') await toggle.click();
    await page.evaluate(settle);
    assert.equal(await loadingRows(card).count(), 1, 'no loading rows before the first answer');
    const waiting = await heightOf(card);

    first.resolve(none);
    await says('management.schedules.history.empty');
    assert.equal(await loadingRows(card).count(), 0, 'the loading rows stay beside the answer');
    assert.equal(await heightOf(card), waiting, 'an empty history is not as high as a waiting one');

    const asked = reads.asked;
    reads.next = second.promise;
    await pickOption(
      page,
      page.locator('.schedule-history-filter--status .ed-trigger'),
      t('status.words.failed')
    );
    await waitFor(() => reads.asked > asked, 'the history never asked for the new filter');
    await page.evaluate(settle);
    assert.equal(await loadingRows(card).count(), 1, 'no loading rows while a filter is read');
    assert.equal(await heightOf(card), waiting, 'the history jumps while a filter is read');

    second.resolve(null);
    await says('management.schedules.history.fetchError');
    assert.equal(await loadingRows(card).count(), 0, 'the loading rows stay beside the failure');
    assert.equal(await heightOf(card), waiting, 'the history jumps when a filter fails');
  } finally {
    first.resolve(none);
    second.resolve(none);
    await context.close();
  }
});

browserTest(
  'a failed game library search shows its error alone, as high as its rows',
  async (browser) => {
    const PATH = '/api/epic/game-mappings';
    const CARD = 'management.sections.integrations.epicDaemonStatus.title';
    const labels = 'management.sections.integrations.epicGameMappings';
    const reads = { next: deferred().promise, asked: 0 };
    const stub = {
      ...answers(),
      [PATH]: epicMappings(20),
      [`${PATH}/stats`]: { totalGames: 20 }
    };
    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      stored: { 'management-active-section': 'integrations' },
      route: heldServer(`${PATH}/search`, stub, reads),
      tab: 'management',
      shown: `text="${t(CARD)}"`
    });
    const card = managementCard(page, CARD);
    const text = () => card.evaluate(shownText);
    try {
      await sectionToggle(page, CARD).click();
      await card.getByText(t(`${labels}.title`), { exact: true }).click();
      await waitFor(async () => (await text()).includes('Epic Catalog Title 1'), 'no games shown');
      await page.evaluate(settle);
      const filled = await heightOf(card);

      reads.next = null;
      await card.getByPlaceholder(t(`${labels}.search`)).fill('zz');
      await waitFor(
        async () => (await text()).includes(t(`${labels}.loadError`)),
        'the failed search never said so'
      );
      await page.evaluate(settle);
      const failed = await text();
      assert.ok(
        !failed.includes(t(`${labels}.noResults`)),
        'nobody read whether the search matches'
      );
      assert.ok(!failed.includes(t(`${labels}.noGames`)), 'the library is not empty');
      const change = Math.abs((await heightOf(card)) - filled);
      assert.ok(change <= SLACK_PX, `the library changes by ${change} px when a search fails`);
    } finally {
      await context.close();
    }
  }
);
