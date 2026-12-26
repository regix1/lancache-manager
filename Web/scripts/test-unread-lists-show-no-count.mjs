import assert from 'node:assert/strict';
import { pickAnswers, PICKED } from './clients-new-nickname.mjs';
import { FREE, openIntegrations, PLATFORMS } from './integration-sign-in-page.mjs';
import { grafanaAnswers, SLACK_PX } from './live-refetch-harness.mjs';
import { heldRoute, under } from './loading-pieces-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { openThemePage, themeToml } from './stored-theme-files.mjs';
import {
  answers,
  lateServer,
  listRow,
  managementCard,
  openClients,
  openTab,
  pickFilter,
  pickRow,
  waitFor
} from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// A list that was not read is not an empty list. When one read fails, or is still out, while the
// others answer, the built app gives no count, no "none" and no "Off" for what it could not read,
// and still counts what it did read, also after a later read fails. An access setting or an account
// that was not read is not called public or signed out. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');
const DESKTOP = { width: 1440, language: 'en' };
const FILTER = '.split-view-tools .segmented-control-button';

/** The count each filter over a list shows, by the label key of the filter; null for no number. */
const countsOf = async (page, keys) => {
  await page.evaluate(settle);
  const shown = await page.locator(FILTER).allInnerTexts();
  return keys.map((key) => {
    const text = shown.find((each) => each.startsWith(t(key)));
    assert.ok(text !== undefined, `no filter "${t(key)}" in ${shown}`);
    return text.match(/\d+/)?.[0] ?? null;
  });
};

const SESSION_FILTERS = ['signedIn', 'guests', 'ended'].map(
  (name) => `user.panes.list.filters.${name}`
);
const ACCOUNT_FILTERS = ['activeSessions.accountFilter'];

for (const [path, unread, read] of [
  ['/api/sessions', SESSION_FILTERS, ACCOUNT_FILTERS],
  ['/api/accounts', ACCOUNT_FILTERS, SESSION_FILTERS]
])
  browserTest(`Users: after ${path} failed its filters give no count`, async (browser) => {
    const { context, page } = await openTab(browser, {
      ...DESKTOP,
      route: lateServer(answers(), path, { mode: 'fail' }),
      tab: 'users',
      shown: FILTER
    });
    try {
      await page.locator(FILTER, { hasText: t(unread[0]) }).click();
      await page.locator('.split-view-list .alert').waitFor();
      const [failed, counted] = [await countsOf(page, unread), await countsOf(page, read)];
      assert.ok(!counted.includes(null), `the counts of the list that was read: ${counted}`);
      assert.deepEqual(
        failed,
        unread.map(() => null),
        `the counts of the list that was not read: ${failed}`
      );
    } finally {
      await context.close();
    }
  });

browserTest('Themes: after a failed read the Theme tab gives no 0', async (browser) => {
  const { context, page } = await openTab(browser, {
    ...DESKTOP,
    route: lateServer(answers(), '/api/themes', { mode: 'fail' }),
    stored: { 'management-active-section': 'preferences' },
    tab: 'management',
    shown: '.management-nav-container'
  });
  try {
    const card = managementCard(page, 'management.themes.title');
    await card.locator('.alert').first().waitFor();
    await page.evaluate(settle);
    const kinds = `${t('management.themes.system')}|${t('management.themes.custom')}`;
    const zeros = (await card.innerText()).match(new RegExp(`\\b0 (${kinds})`, 'g')) ?? [];
    assert.deepEqual(zeros, [], 'a 0 for themes that were not read');
  } finally {
    await context.close();
  }
});

const CLIENTS = 'management.sections.clients';
const LOOKUP = t(`${CLIENTS}.list.hostnameLookup`);
const HOSTNAMES = '/api/clients/hostnames';
const KNOWN = '/api/stats/clients';
/** One named client and two unnamed addresses, of which the DNS server names one. */
const clients = () => {
  const stub = pickAnswers();
  stub[HOSTNAMES] = { ...stub[HOSTNAMES], hostnames: { [PICKED[0]]: 'uitest-laptop.lan' } };
  return stub;
};

/** Opens Management > Clients once its nicknames are counted. */
const openCounted = async (browser, route) => {
  const opened = await openClients(browser, {
    ...DESKTOP,
    route,
    stored: { 'management-active-section': 'clients' }
  });
  await waitFor(
    async () => (await countsOf(opened.page, [`${CLIENTS}.filters.named`]))[0] !== null,
    'the nicknames were never counted'
  );
  return opened;
};

/** The "1 of 2 unnamed addresses" that the open Hostname lookup pane says, or null. */
const namedOf = async (page) => {
  await page.evaluate(settle);
  return (await page.locator('.split-view-detail').innerText()).match(/\d+ of \d+/)?.[0] ?? null;
};

browserTest('Clients: All and Unnamed give no count of unread addresses', async (browser) => {
  const route = lateServer(clients(), KNOWN, { mode: 'fail' });
  const { context, page } = await openCounted(browser, route);
  try {
    const counts = await countsOf(
      page,
      ['named', 'all', 'unnamed'].map((name) => `${CLIENTS}.filters.${name}`)
    );
    assert.deepEqual(counts, ['1', null, null], `Named, All and Unnamed say ${counts}`);
  } finally {
    await context.close();
  }
});

browserTest('Clients: the hostname lookup counts no unread addresses', async (browser) => {
  const route = lateServer(clients(), KNOWN, { mode: 'fail' });
  const { context, page } = await openCounted(browser, route);
  try {
    const row = (await listRow(page, LOOKUP).innerText()).match(/\d+ names? found/)?.[0] ?? null;
    await pickRow(page, t, LOOKUP);
    assert.deepEqual(
      { row, pane: await namedOf(page) },
      { row: null, pane: null },
      'the row or the pane counts addresses that were not read'
    );
  } finally {
    await context.close();
  }
});

browserTest('Clients: a list with unread addresses does not say it is empty', async (browser) => {
  const stub = { ...clients(), '/api/client-groups': [] };
  const route = lateServer(stub, KNOWN, { mode: 'fail' });
  const { context, page } = await openCounted(browser, route);
  try {
    const list = await page.locator('.split-view-list').innerText();
    assert.ok(!list.includes(t(`${CLIENTS}.noClientsYet`)), `the list says: ${list}`);
  } finally {
    await context.close();
  }
});

browserTest('Clients: the hostname lookup counts no names while they are read', async (browser) => {
  const held = heldRoute(server(clients()), { hold: under(HOSTNAMES) });
  const { context, page } = await openCounted(browser, held.route);
  try {
    await pickRow(page, t, LOOKUP);
    const whileOut = await namedOf(page);
    await held.release(server(clients()));
    await waitFor(async () => (await namedOf(page)) === '1 of 2', 'the names were never counted');
    assert.equal(whileOut, null, 'the pane counts names that were not read');
  } finally {
    await context.close();
  }
});

for (const [when, routeOf] of [
  ['while they are read', () => heldRoute(server(clients()), { hold: under(HOSTNAMES) }).route],
  ['after that read failed', () => lateServer(clients(), HOSTNAMES, { mode: 'fail' })]
])
  browserTest(`Clients: the hostname row does not say Off ${when}`, async (browser) => {
    const { context, page } = await openCounted(browser, routeOf());
    try {
      const row = await listRow(page, LOOKUP).innerText();
      assert.ok(!row.includes(t(`${CLIENTS}.hostnames.disabled`)), `the row says: ${row}`);
    } finally {
      await context.close();
    }
  });

const CLIENT_FILTERS = ['all', 'named', 'unnamed', 'notCounted'].map(
  (name) => `${CLIENTS}.filters.${name}`
);
/** Waits until the page's next read of `path` has been answered with `status`. */
const nextRead = (page, path, status) =>
  page.waitForResponse(
    (response) => new URL(response.url()).pathname === path && response.status() === status
  );
/** Has the page read its nicknames and addresses again, as after a change in another window. */
const changedElsewhere = async ({ page, hub }, status) => {
  const read = nextRead(page, KNOWN, status);
  hub.send('ClientGroupCreated', {});
  await read;
  await page.evaluate(settle);
};

browserTest('Clients: Not counted says that nothing matches', async (browser) => {
  const stub = clients();
  stub['/api/stats/exclusions'] = { ...stub['/api/stats/exclusions'], rules: [] };
  const route = lateServer(stub, KNOWN, { mode: 'fail' });
  const { context, page } = await openCounted(browser, route);
  try {
    await pickFilter(page, t, `${CLIENTS}.filters.notCounted`);
    const list = await page.locator('.split-view-list').innerText();
    assert.ok(
      list.includes(t('modals.clientGroup.emptyStates.noAddressMatches')),
      `the rules and nicknames were read, yet the list says: ${list}`
    );
  } finally {
    await context.close();
  }
});

browserTest('Clients: an empty list stays empty when a later read fails', async (browser) => {
  const stub = { ...clients(), '/api/client-groups': [], [KNOWN]: [] };
  const reads = { mode: 'now' };
  const opened = await openCounted(browser, lateServer(stub, KNOWN, reads));
  const { context, page } = opened;
  const shown = async () => ({
    counts: await countsOf(page, CLIENT_FILTERS),
    empty: (await page.locator('.split-view-list').innerText()).includes(
      t(`${CLIENTS}.noClientsYet`)
    )
  });
  try {
    const before = { counts: ['0', '0', '0', '0'], empty: true };
    assert.deepEqual(await shown(), before, 'the empty list that was read');
    reads.mode = 'fail';
    await changedElsewhere(opened, 503);
    assert.deepEqual(await shown(), before, 'the last list that was read is gone');
  } finally {
    await context.close();
  }
});

browserTest('Clients: the filters keep their width when the addresses fail', async (browser) => {
  const reads = { mode: 'fail' };
  const answer = lateServer(clients(), KNOWN, reads);
  const held = heldRoute(answer, { hold: under(KNOWN) });
  const opened = await openClients(browser, {
    ...DESKTOP,
    route: held.route,
    stored: { 'management-active-section': 'clients' }
  });
  const { context, page } = opened;
  const widths = async () => {
    await page.evaluate(settle);
    return page
      .locator(FILTER)
      .evaluateAll((all) => all.map((button) => button.getBoundingClientRect().width));
  };
  try {
    const waiting = await widths();
    const failed = nextRead(page, KNOWN, 503);
    await held.release(answer);
    await failed;
    const unread = await widths();
    reads.mode = 'now';
    await changedElsewhere(opened, 200);
    await waitFor(
      async () => (await countsOf(page, CLIENT_FILTERS))[0] === '3',
      'the addresses were never counted'
    );
    const loaded = await widths();
    assert.equal(loaded.length, CLIENT_FILTERS.length, 'the number of filters');
    const moved = [waiting, loaded].some((read) =>
      read.some((width, index) => Math.abs(width - unread[index]) > SLACK_PX)
    );
    assert.ok(!moved, `waiting ${waiting}, failed ${unread}, loaded ${loaded}`);
  } finally {
    await context.close();
  }
});

browserTest('Themes: the custom themes stay counted when a later read fails', async (browser) => {
  const { context, page, hub, state } = await openThemePage(browser, {
    harbor: themeToml('harbor', 'Harbor')
  });
  const card = managementCard(page, 'management.themes.title');
  const custom = async () =>
    (await card.innerText()).match(new RegExp(`(\\d+) ${t('management.themes.custom')}`))?.[1];
  try {
    assert.equal(await custom(), '1', 'the custom theme that was read');
    state.failReads = true;
    hub.send('ThemesChanged', {});
    await card.locator('.alert').first().waitFor();
    await page.evaluate(settle);
    assert.equal(await custom(), '1', 'the last number of custom themes that was read is gone');
  } finally {
    await context.close();
  }
});

/**
 * Each card of Integrations: its title, the read that is held, the answers of all its reads, and
 * what it says of the held one.
 */
const UNREAD_CARDS = {
  'the Grafana card does not say that its endpoints are public': {
    title: 'management.grafana.title',
    held: '/api/metrics/security',
    reads: grafanaAnswers(),
    // The second one stands in the Prometheus example, which Expand All opens too.
    claims: ['management.grafana.publicDescription', 'management.grafana.prometheusConfigPublic']
  },
  'the Steam card does not say that no account is signed in': {
    title: 'management.sections.integrations.steamCard.title',
    held: PLATFORMS.Steam.status,
    reads: { [PLATFORMS.Steam.status]: FREE },
    claims: ['management.steamAuth.status.anonymous', 'management.steamAuth.status.publicOnly']
  }
};

for (const [name, { title, held, reads, claims }] of Object.entries(UNREAD_CARDS))
  browserTest(`Integrations: while it reads, ${name}`, async (browser) => {
    const read = deferred();
    const own = {};
    for (const [path, json] of Object.entries(reads))
      own[`GET ${path}`] = async (route) => {
        if (path === held) await read.promise;
        return route.fulfill({ json });
      };
    const { context, page } = await openIntegrations(browser, DESKTOP.width, own);
    const card = managementCard(page, title);
    const said = async () => {
      await page.evaluate(settle);
      const text = await card.innerText();
      return claims.map((key) => t(key)).filter((claim) => text.includes(claim));
    };
    try {
      const whileOut = await said();
      read.resolve();
      await waitFor(
        async () => (await said()).length === claims.length,
        'the card never said what was read'
      );
      assert.deepEqual(whileOut, [], `before anything was read the card says: ${whileOut}`);
    } finally {
      read.resolve();
      await context.close();
    }
  });
