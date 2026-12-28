import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { answers, detail, openClients, waitFor } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, goes to
// Management > Clients and saves the Prefill traffic pane against a faked rules store that checks
// the version a save sends, the way the server does: a save naming a version older than the stored
// rules is refused with 409, a save naming none is not checked. Runs only with PLAYWRIGHT_PATH set
// to a playwright-core install whose Chromium is downloaded.

const english = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url), 'utf8')
);
const clients = english.management.sections.clients;
const conflict = english.errors.conflict.exclusionsChanged;

const PATH = '/api/stats/exclusions';
const DESK_RULE = { ip: '192.168.1.30', mode: 'exclude', traffic: 'all', services: [] };

/**
 * A faked rules store. `version` names the stored rules; `reads` counts the GETs; `sent` holds each
 * PUT body; `holdReads` makes every GET wait until `releaseReads()`; `write(rules)` stores rules the
 * way another session's save would.
 */
const rulesStore = () => {
  const stub = answers();
  const store = {
    rules: stub[PATH].rules,
    generation: 1,
    reads: 0,
    sent: [],
    holdReads: false,
    heldReads: [],
    get version() {
      return `v${store.generation}`;
    },
    write(rules) {
      store.rules = rules;
      store.generation += 1;
    },
    releaseReads() {
      store.holdReads = false;
      for (const release of store.heldReads.splice(0)) release();
    }
  };
  const body = () => ({
    ips: [],
    rules: store.rules,
    unmeasuredPrefillPlatforms: [],
    version: store.version
  });
  const answer = server(stub);
  store.route = async (route) => {
    const request = route.request();
    if (new URL(request.url()).pathname !== PATH) return answer(route);
    if (request.method() === 'GET') {
      store.reads += 1;
      if (store.holdReads) await new Promise((resolve) => store.heldReads.push(resolve));
      return route.fulfill({ json: body() });
    }
    const sent = JSON.parse(request.postData());
    store.sent.push(sent);
    if (sent.version != null && sent.version !== store.version) {
      return route.fulfill({
        status: 409,
        json: { stageKey: 'errors.conflict.exclusionsChanged' }
      });
    }
    store.write(sent.rules);
    return route.fulfill({ json: body() });
  };
  return store;
};

const openPrefillPane = async (browser, store) => {
  const opened = await openClients(browser, {
    width: 1280,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route: store.route
  });
  await opened.page.getByText(clients.list.prefillTraffic, { exact: true }).first().click();
  await opened.page.locator('.split-view-detail .clients-exclusion-row').first().waitFor();
  await opened.page.evaluate(settle);
  return opened;
};

const pickAndSave = async (page, choice) => {
  await detail(page).getByRole('radio', { name: choice, exact: true }).click();
  await detail(page).getByRole('button', { name: english.common.save, exact: true }).click();
};

test(
  'a save sends the version of the rules the page loaded',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const store = rulesStore();
    await withBrowser(async (browser) => {
      const { context, page } = await openPrefillPane(browser, store);
      try {
        await pickAndSave(page, clients.modeHide);
        await waitFor(() => store.sent.length >= 1, 'the save was not sent');
        await page.evaluate(settle);
        assert.equal(store.sent.length, 1, 'the save was sent');
        assert.equal(store.sent[0].version, 'v1', 'the save names the version it was built from');
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'a save over rules another session changed shows the conflict and builds the next save from the reloaded rules',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const store = rulesStore();
    await withBrowser(async (browser) => {
      const { context, page } = await openPrefillPane(browser, store);
      try {
        // Another session saves a rule for uitest-desk while this page holds the older list.
        store.write([...store.rules, DESK_RULE]);
        const readsBefore = store.reads;
        await pickAndSave(page, clients.modeHide);
        await waitFor(() => store.sent.length >= 1, 'the save was not sent');
        await detail(page).getByText(conflict, { exact: true }).waitFor();
        await page.evaluate(settle);
        assert.equal(store.sent.length, 1, 'the save was sent');
        assert.equal(
          await detail(page).getByText(conflict, { exact: true }).count(),
          1,
          `the pane shows "${conflict}"`
        );
        assert.ok(store.reads > readsBefore, 'the refused save reloaded the rules');

        await detail(page).getByRole('button', { name: english.common.retry, exact: true }).click();
        await waitFor(() => store.sent.length >= 2, 'the retry save was not sent');
        await detail(page).getByText(conflict, { exact: true }).waitFor({ state: 'hidden' });
        await page.evaluate(settle);
        assert.equal(store.sent.length, 2, 'the retry was sent');
        assert.equal(store.sent[1].version, 'v2', 'the retry names the reloaded version');
        assert.ok(
          store.sent[1].rules.some((rule) => rule.ip === DESK_RULE.ip && rule.traffic === 'all'),
          'the retry keeps the rule the other session saved'
        );
        assert.equal(
          await detail(page).getByText(conflict, { exact: true }).count(),
          0,
          'the conflict message is gone once the retry saved'
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'two saves back to back with no other writer both save, the second naming the version the first moved to',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const store = rulesStore();
    await withBrowser(async (browser) => {
      const { context, page } = await openPrefillPane(browser, store);
      try {
        // The reload after the first save is held, so the second save starts before it answers.
        store.holdReads = true;
        await pickAndSave(page, clients.modeHide);
        // The first PUT answers at once; its reload stays held.
        await waitFor(
          () => store.sent.length >= 1 && store.heldReads.length >= 1,
          'the first save or its reload never arrived'
        );
        await new Promise((resolve) => setTimeout(resolve, 300));
        assert.equal(store.sent.length, 1, 'the first save was sent');
        await pickAndSave(page, clients.modeCount);
        await waitFor(() => store.sent.length >= 2, 'the second save was not sent');
        await new Promise((resolve) => setTimeout(resolve, 300));
        store.releaseReads();
        await page.evaluate(settle);
        assert.equal(store.sent.length, 2, 'both saves were sent');
        assert.deepEqual(
          store.sent.map((sent) => sent.version),
          ['v1', 'v2'],
          'the second save names the version the first one moved to'
        );
        assert.equal(store.version, 'v3', 'both saves were stored');
        assert.equal(
          await detail(page).getByText(conflict, { exact: true }).count(),
          0,
          'no conflict message shows'
        );
      } finally {
        await context.close();
      }
    });
  }
);
