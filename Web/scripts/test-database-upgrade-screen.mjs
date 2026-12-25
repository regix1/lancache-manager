import assert from 'node:assert/strict';
import test from 'node:test';
import { mountConfigContext, turns } from './component-hooks.mjs';
import { answerGet, answers, openTab, waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * Verifies the database upgrade card during startup: Running polls every 3 s and opens the app
 * without reload or flicker while keeping one card DOM element; dropped requests, timeouts, and
 * plain-text 404s hold the card for 2 minutes from one stored deadline that language switches do
 * not move; reasons take over at once; Failed shows each localized reason with no Retry; Retry
 * returns to the upgrade card if it still runs; and no `/hubs/` request leaves while the card shows.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const REASONS = [
  'errors.databaseUpgrade.outOfSpace',
  'errors.databaseUpgrade.noAnswer',
  'errors.databaseUpgrade.notAllowed',
  'errors.databaseUpgrade.unexpected'
];

const readCard = (page) =>
  page.evaluate(() => {
    const card = globalThis.document.querySelector('.config-error-card');
    if (!card) return null;
    const status = card.querySelector('[role="status"]');
    const alert = card.querySelector('[role="alert"]');
    const buttons = [...card.querySelectorAll('button')].map((b) =>
      (b.textContent ?? '').replace(/\s+/g, ' ').trim()
    );
    return {
      text: (card.textContent ?? '').replace(/\s+/g, ' ').trim(),
      statusText: status ? (status.textContent ?? '').replace(/\s+/g, ' ').trim() : null,
      alertText: alert ? (alert.textContent ?? '').replace(/\s+/g, ' ').trim() : null,
      hasSpinner: card.querySelector('.animate-spin') !== null,
      buttons,
      mark: card.__upgradeCardMark ?? null
    };
  });

const flushPaused = async (page) => {
  await new Promise((resolve) => setTimeout(resolve, 60));
  await page.clock.runFor(50);
};

// Advance past any ticks that elapse between reading the page clock and pausing it.
const pauseAhead = async (page) => {
  await page.clock.pauseAt((await page.evaluate(() => Date.now())) + 1000);
};

test(
  'Running keeps one card across dropped request and plain-text 404, then opens the app with no reload',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      let calls = 0;
      const goodConfig = answers()['/api/system/config'];
      const route = answerGet('/api/system/config', (reqRoute) => {
        calls += 1;
        if (calls === 1) {
          return reqRoute.fulfill({
            status: 503,
            json: { code: 'databaseUpgradeRunning' }
          });
        }
        if (calls === 2) {
          return reqRoute.abort();
        }
        if (calls === 3) {
          return reqRoute.fulfill({
            status: 404,
            contentType: 'text/plain',
            body: '404 page not found'
          });
        }
        return reqRoute.fulfill({ json: goodConfig });
      });

      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.config-error-card',
        installedClock: true
      });
      try {
        await pauseAhead(page);
        await page.evaluate(() => {
          globalThis.__pageMark = 'same';
          const card = globalThis.document.querySelector('.config-error-card');
          if (card) card.__upgradeCardMark = 'one';
        });

        const first = await readCard(page);
        assert.ok(
          first.text.includes(t('app.databaseUpgrade.title')),
          `missing title: ${first.text}`
        );
        assert.ok(
          first.text.includes(t('status.words.running')),
          `missing Running badge: ${first.text}`
        );
        assert.ok(first.statusText?.includes(t('app.databaseUpgrade.running')));
        assert.equal(first.alertText, null);
        assert.equal(first.hasSpinner, true);
        assert.deepEqual(first.buttons, []);

        // Poll 2: dropped request keeps the exact same card node.
        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= 2,
          'the page never sent the second config request after the first poll interval'
        );
        await flushPaused(page);
        const afterDrop = await readCard(page);
        assert.equal(afterDrop.mark, 'one', 'dropped request replaced the upgrade card');
        assert.ok(afterDrop.text.includes(t('app.databaseUpgrade.title')));
        assert.ok(afterDrop.text.includes(t('status.words.running')));

        // Poll 3: plain-text 404 keeps the exact same card node.
        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= 3,
          'the page never sent the third config request after the dropped request'
        );
        await flushPaused(page);
        const after404 = await readCard(page);
        assert.equal(after404.mark, 'one', 'plain-text 404 replaced the upgrade card');
        assert.ok(after404.text.includes(t('app.databaseUpgrade.title')));

        // Poll 4: good config opens the app by itself without reload or click.
        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= 4,
          'the page never sent the fourth config request after the plain-text 404'
        );
        await flushPaused(page);
        await page.clock.resume();
        await page.locator('footer').waitFor({ state: 'attached', timeout: 5000 });
        assert.equal(await page.evaluate(() => globalThis.__pageMark), 'same');
        assert.equal(await readCard(page), null);
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'Failed shows each reason with Failed badge, alert region, no spinner, and no Retry in en and zh',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      for (const language of ['en', 'zh']) {
        const t = translator(language);
        for (const stageKey of REASONS) {
          const route = answerGet('/api/system/config', (reqRoute) =>
            reqRoute.fulfill({
              status: 503,
              json: {
                code: 'databaseUpgradeFailed',
                stageKey,
                // The sentence for a tab older than the stage keys. This page has a text for each key.
                context: {
                  defaultValue:
                    'The database upgrade did not finish. Reload this page to see the reason.'
                }
              }
            })
          );
          const { context, page } = await openTab(browser, {
            width: 1440,
            language,
            route,
            tab: 'users',
            shown: '.config-error-card'
          });
          try {
            await page.evaluate(settle);
            const card = await readCard(page);
            assert.ok(
              card.text.includes(t('app.databaseUpgrade.title')),
              `${language} ${stageKey}: missing title (${card.text})`
            );
            assert.ok(
              card.text.includes(t('status.words.failed')),
              `${language} ${stageKey}: missing Failed badge (${card.text})`
            );
            assert.equal(
              card.alertText,
              t(stageKey),
              `${language} ${stageKey}: wrong alert sentence`
            );
            assert.equal(card.hasSpinner, false, `${language} ${stageKey}: spinner must not show`);
            assert.deepEqual(card.buttons, [], `${language} ${stageKey}: Retry must not show`);
          } finally {
            await context.close();
          }
        }
      }
    });
  }
);

test(
  '2 minutes without an answer shows the error card, and Retry restores Running',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      let calls = 0;
      let mode = 'running';
      const route = answerGet('/api/system/config', (reqRoute) => {
        calls += 1;
        if (mode === 'running') {
          return reqRoute.fulfill({ status: 503, json: { code: 'databaseUpgradeRunning' } });
        }
        return reqRoute.abort();
      });

      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.config-error-card',
        installedClock: true
      });
      try {
        await pauseAhead(page);
        const initial = await readCard(page);
        assert.ok(initial.text.includes(t('app.databaseUpgrade.title')));

        mode = 'drop';
        // Poll 2 starts the 2-minute stored deadline.
        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= 2,
          'the page never sent the second config request to start the unanswered deadline'
        );
        await flushPaused(page);
        assert.ok((await readCard(page)).text.includes(t('app.databaseUpgrade.title')));

        // Just before 2 minutes (115 s after poll 2): upgrade card stays.
        await page.clock.fastForward(115000);
        await waitFor(
          () => calls >= 3,
          'the page never sent the third config request before the 2-minute deadline'
        );
        await flushPaused(page);
        const beforeExpiry = await readCard(page);
        assert.ok(
          beforeExpiry.text.includes(t('app.databaseUpgrade.title')),
          'upgrade card must stay before 2 minutes pass'
        );

        // Past 2 minutes (121 s after poll 2): error card with Retry takes over.
        await page.clock.fastForward(6000);
        await waitFor(
          () => calls >= 4,
          'the page never sent the fourth config request past the 2-minute deadline'
        );
        await flushPaused(page);
        const afterExpiry = await readCard(page);
        assert.ok(
          afterExpiry.text.includes(t('app.configError.failedTitle')),
          `expected error card after 2 minutes, got: ${afterExpiry.text}`
        );
        assert.ok(afterExpiry.buttons.includes(t('common.retry')));

        // Retry meets an upgrade that still runs: upgrade card returns.
        mode = 'running';
        await page.getByRole('button', { name: t('common.retry'), exact: true }).click();
        await waitFor(() => calls >= 5, 'Retry never sent the fifth config request');
        await flushPaused(page);
        const restored = await readCard(page);
        assert.ok(
          restored.text.includes(t('app.databaseUpgrade.title')),
          `expected upgrade card back after Retry, got: ${restored.text}`
        );
        assert.ok(restored.text.includes(t('status.words.running')));
        assert.deepEqual(restored.buttons, []);
      } finally {
        await context.close();
      }
    });
  }
);

test('a timeout keeps the upgrade card up', runsIfPlaywright, async () => {
  const t = translator('en');
  await withBrowser(async (browser) => {
    let calls = 0;
    const goodConfig = answers()['/api/system/config'];
    const heldRoutes = [];
    const route = answerGet('/api/system/config', (reqRoute) => {
      calls += 1;
      if (calls === 1) {
        return reqRoute.fulfill({ status: 503, json: { code: 'databaseUpgradeRunning' } });
      }
      if (calls === 2) {
        // Hold this response so the 15 s request deadline aborts it.
        heldRoutes.push(reqRoute);
        return;
      }
      return reqRoute.fulfill({ json: goodConfig });
    });

    const { context, page } = await openTab(browser, {
      width: 1440,
      language: 'en',
      route,
      tab: 'users',
      shown: '.config-error-card',
      installedClock: true
    });
    try {
      await pauseAhead(page);
      assert.ok((await readCard(page)).text.includes(t('app.databaseUpgrade.title')));

      await page.clock.fastForward(3000);
      await waitFor(() => calls >= 2, 'the page never sent the second config request to hold open');
      // Advance past CONFIG_TIMEOUT_MS (15 s).
      await page.clock.fastForward(15000);
      await flushPaused(page);

      const afterTimeout = await readCard(page);
      assert.ok(
        afterTimeout.text.includes(t('app.databaseUpgrade.title')),
        `timeout should keep upgrade card, got: ${afterTimeout.text}`
      );
      assert.ok(afterTimeout.text.includes(t('status.words.running')));
      assert.deepEqual(afterTimeout.buttons, []);

      // Next poll succeeds and opens the app.
      await page.clock.fastForward(3000);
      await waitFor(
        () => calls >= 3,
        'the page never sent the third config request after the timeout'
      );
      await flushPaused(page);
      await page.clock.resume();
      await page.locator('footer').waitFor({ state: 'attached', timeout: 5000 });
    } finally {
      for (const held of heldRoutes) {
        await held.abort().catch(() => undefined);
      }
      await context.close();
    }
  });
});

test(
  'an answer that names a reason switches to the error card at once',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      let calls = 0;
      const route = answerGet('/api/system/config', (reqRoute) => {
        calls += 1;
        if (calls === 1) {
          return reqRoute.fulfill({ status: 503, json: { code: 'databaseUpgradeRunning' } });
        }
        return reqRoute.fulfill({
          status: 500,
          json: { error: 'Config storage unreadable' }
        });
      });

      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.config-error-card',
        installedClock: true
      });
      try {
        await pauseAhead(page);
        assert.ok((await readCard(page)).text.includes(t('app.databaseUpgrade.title')));

        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= 2,
          'the page never sent the second config request for the reason response'
        );
        await flushPaused(page);

        const card = await readCard(page);
        assert.ok(
          card.text.includes(t('app.configError.failedTitle')),
          `reason response must show error card at once, got: ${card.text}`
        );
        assert.ok(card.text.includes('Config storage unreadable'));
        assert.ok(card.buttons.includes(t('common.retry')));
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'a 503 without a code on first load shows the error card with Retry',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      const route = answerGet('/api/system/config', (reqRoute) =>
        reqRoute.fulfill({ status: 503, json: {} })
      );
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.config-error-card'
      });
      try {
        await page.evaluate(settle);
        const card = await readCard(page);
        assert.ok(card.text.includes(t('app.configError.failedTitle')));
        assert.ok(card.buttons.includes(t('common.retry')));
      } finally {
        await context.close();
      }
    });
  }
);

test('changing the language translator does not move the stored 2-minute deadline', async () => {
  const originalNow = Date.now;
  let clock = 1_000_000;
  Date.now = () => clock;
  const ctx = mountConfigContext();
  try {
    assert.equal(typeof ctx.setTranslator, 'function', 'mountConfigContext needs setTranslator');
    ctx.render();
    await turns(2);
    ctx.requests[0].resolve({
      ok: false,
      status: 503,
      body: { code: 'databaseUpgradeRunning' }
    });
    await turns(4);
    assert.equal(ctx.render().props.status, 'running');

    // First unanswered poll at clock = 1_000_000 sets deadline to 1_120_000.
    ctx.runScheduled();
    await turns(2);
    ctx.requests[1].reject(new TypeError('Failed to fetch'));
    await turns(4);
    assert.equal(ctx.render().props.status, 'running');

    // Change language at +60 s; the load reruns and gets another dropped request, deadline stays 1_120_000.
    clock = 1_060_000;
    ctx.setTranslator((key) => `zh:${key}`);
    ctx.render();
    await turns(2);
    assert.equal(ctx.requests.length, 3);
    ctx.requests[2].reject(new TypeError('Failed to fetch'));
    await turns(4);
    assert.equal(ctx.render().props.status, 'running');

    // At +119 s the upgrade card is still shown.
    clock = 1_119_000;
    ctx.runScheduled();
    await turns(2);
    ctx.requests[3].reject(new TypeError('Failed to fetch'));
    await turns(4);
    assert.equal(ctx.render().props.status, 'running');

    // At +120 s (from the original first unanswered ask, NOT +60 s from language change) the error card takes over.
    clock = 1_120_000;
    ctx.runScheduled();
    await turns(2);
    ctx.requests[4].reject(new TypeError('Failed to fetch'));
    await turns(4);
    assert.equal(ctx.render().type, 'StartupErrorCard');
  } finally {
    Date.now = originalNow;
    ctx.unmount();
  }
});

test(
  'no /hubs/ request leaves the page during upgrade, and one connects after the app opens',
  runsIfPlaywright,
  async () => {
    const t = translator('en');
    await withBrowser(async (browser) => {
      let phase = 'running';
      let calls = 0;
      const goodConfig = answers()['/api/system/config'];
      const route = answerGet('/api/system/config', (reqRoute) => {
        calls += 1;
        if (phase === 'running') {
          return reqRoute.fulfill({ status: 503, json: { code: 'databaseUpgradeRunning' } });
        }
        return reqRoute.fulfill({ json: goodConfig });
      });

      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route,
        tab: 'users',
        shown: '.config-error-card',
        installedClock: true
      });
      try {
        let hubRequests = 0;
        page.on('request', (request) => {
          if (new URL(request.url()).pathname.startsWith('/hubs/')) {
            hubRequests += 1;
          }
        });

        await page.reload();
        await page.locator('.config-error-card').waitFor({ state: 'attached', timeout: 5000 });
        await pauseAhead(page);
        const before = await readCard(page);
        assert.ok(before.text.includes(t('app.databaseUpgrade.title')));

        const callsAtReload = calls;
        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= callsAtReload + 1,
          'the reloaded page never sent the next config request while the upgrade ran'
        );
        await flushPaused(page);
        assert.equal(hubRequests, 0, 'no /hubs/ request may leave while upgrade card shows');

        phase = 'ready';
        await page.clock.fastForward(3000);
        await waitFor(
          () => calls >= callsAtReload + 2,
          'the reloaded page never sent the config request that reports ready'
        );
        await flushPaused(page);
        await page.clock.resume();
        await hub.handshakesReach(1);
        assert.ok(hubRequests > 0, 'expected /hubs/ request after the app opened');
      } finally {
        await context.close();
      }
    });
  }
);
