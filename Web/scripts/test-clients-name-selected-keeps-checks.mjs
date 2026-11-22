import assert from 'node:assert/strict';
import test from 'node:test';
import { answers, openClients, pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on
// Management > Clients, checks two unnamed addresses, and names them with the list's foot button.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');

const DESK = 'uitest-desk';
const PICKED = ['192.168.1.60', 'fd00::1a2b'];
const NICKNAME = 'uitest-console';

const nameSelected = translate('management.sections.clients.nameSelected', {
  count: PICKED.length
});
const addNickname = translate('management.sections.clients.addNickname');

/** `answers` plus the two unnamed addresses in `PICKED` beside the one address of `DESK`. */
const pickAnswers = () => {
  const base = answers();
  const at = (seconds) => new Date(Date.now() + seconds * 1000).toISOString();
  return {
    ...base,
    '/api/stats/clients': ['192.168.1.30', ...PICKED].map((clientIp, index) => ({
      clientIp,
      totalCacheHitBytes: (10 - index) * 1024 ** 3,
      totalCacheMissBytes: (index + 1) * 1024 ** 3,
      totalBytes: 11 * 1024 ** 3,
      cacheHitPercent: 80,
      totalDownloads: 10 + index,
      lastActivityUtc: at(-3600 * (index + 1)),
      isGrouped: false
    })),
    '/api/clients/hostnames': {
      enabled: true,
      hostnames: {},
      reason: 'noRecords',
      settings: { resolver: null, guestAccess: false, routerLookup: true, dockerLookup: true }
    }
  };
};

/**
 * A `server` handler for `pickAnswers()` that also answers a new nickname's POST and a nickname's
 * DELETE the way the server does: a POST stores the nickname with the addresses it was sent,
 * answers with it and pushes it to `made`; a DELETE drops the nickname. The list's reload after
 * either shows what is stored.
 */
const nameRoute = (made) => {
  const stored = pickAnswers();
  const serve = server(stored);
  return async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (request.method() === 'DELETE' && path.startsWith('/api/client-groups/')) {
      const id = Number(path.slice('/api/client-groups/'.length));
      stored['/api/client-groups'] = stored['/api/client-groups'].filter(
        (group) => group.id !== id
      );
      return route.fulfill({ status: 204 });
    }
    if (request.method() === 'POST' && path === '/api/client-groups') {
      const { nickname, initialIps } = JSON.parse(request.postData());
      const now = new Date().toISOString();
      const group = {
        id: 2,
        nickname,
        separateMemberRows: false,
        createdAtUtc: now,
        updatedAtUtc: now,
        memberIps: initialIps
      };
      stored['/api/client-groups'] = [...stored['/api/client-groups'], group];
      made.push(group);
      return route.fulfill({ json: { ...group, rejectedIps: [] } });
    }
    return serve(route);
  };
};

/** Runs in the page. Which of `addresses` the list draws checked, and what its foot button says. */
const listState = (addresses) => {
  const document = globalThis.document;
  const checked = addresses.filter((address) =>
    [...document.querySelectorAll('.split-view input[type="checkbox"]')].some(
      (box) => box.getAttribute('aria-label')?.endsWith(address) && box.checked
    )
  );
  return {
    checked,
    foot: document.querySelector('.split-view-list-foot button').textContent.trim()
  };
};

/**
 * Opens Management > Clients at 1440 wide answered by `route`, checks both `PICKED` addresses,
 * clicks "Name 2 selected", and waits for the new-nickname pane that lists both. The caller closes
 * the returned context.
 */
const openNewNickname = async (browser, route) => {
  const opened = await openClients(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route
  });
  const { page } = opened;
  assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440, 'the page opens 1440 wide');
  for (const address of PICKED) {
    await page
      .getByRole('checkbox', {
        name: translate('management.sections.clients.list.selectAddress', { address }),
        exact: true
      })
      .check();
  }
  await page.evaluate(settle);
  assert.deepEqual(
    await page.evaluate(listState, PICKED),
    { checked: PICKED, foot: nameSelected },
    'the list draws both addresses checked before the click'
  );
  await page
    .locator('.split-view-list-foot')
    .getByRole('button', { name: nameSelected, exact: true })
    .click();
  await page.evaluate(settle);
  const detail = page.locator('.split-view-detail');
  await detail
    .getByText(translate('management.sections.clients.pane.newNickname'), { exact: true })
    .first()
    .waitFor();
  const paneText = await detail.innerText();
  assert.deepEqual(
    PICKED.filter((address) => !paneText.includes(address)),
    [],
    'the new-nickname pane lists both picked addresses'
  );
  return opened;
};

test(
  'naming two checked addresses keeps them checked while their new-nickname pane is open',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const { context, page } = await openNewNickname(browser, server(pickAnswers()));
      try {
        assert.deepEqual(
          await page.evaluate(listState, PICKED),
          { checked: PICKED, foot: nameSelected },
          'while the new-nickname pane is open the list keeps both addresses checked and its ' +
            `foot says "${nameSelected}", not cleared to "${addNickname}"`
        );

        // Picking another row closes the new-nickname pane, and the selection goes with it.
        await pickRow(page, translate, DESK);
        assert.deepEqual(
          await page.evaluate(listState, PICKED),
          { checked: [], foot: addNickname },
          'once another row closes the new-nickname pane the list clears both checks'
        );
      } finally {
        await context.close();
      }
    })
);

/**
 * In the open new-nickname pane, types `NICKNAME`, clicks Save, waits for its row in the list, and
 * checks that `made` holds that one nickname with both `PICKED` addresses.
 */
const saveNickname = async (page, made) => {
  await page
    .locator('.split-view-detail')
    .getByRole('textbox', {
      name: translate('management.sections.clients.fields.nickname'),
      exact: true
    })
    .fill(NICKNAME);
  await page.evaluate(settle);
  await page.locator('.split-view-detail .save-bar .pane-btn').click();
  await page
    .locator('.split-view li > button', { has: page.getByText(NICKNAME, { exact: true }) })
    .first()
    .waitFor();
  await page.evaluate(settle);
  assert.deepEqual(
    made.map((group) => ({ nickname: group.nickname, memberIps: group.memberIps })),
    [{ nickname: NICKNAME, memberIps: PICKED }],
    'Save sends one new nickname holding both picked addresses'
  );
};

test(
  'saving the new nickname for two checked addresses clears the checks',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const made = [];
      const { context, page } = await openNewNickname(browser, nameRoute(made));
      try {
        await saveNickname(page, made);
        assert.deepEqual(
          await page.evaluate(listState, PICKED),
          { checked: [], foot: addNickname },
          'once the new-nickname pane saves, the list shows no checks and its foot says ' +
            `"${addNickname}"`
        );
      } finally {
        await context.close();
      }
    })
);

test(
  'deleting the saved nickname brings both addresses back unchecked',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const made = [];
      const { context, page } = await openNewNickname(browser, nameRoute(made));
      try {
        await saveNickname(page, made);
        const detail = page.locator('.split-view-detail');
        await detail
          .getByRole('button', { name: translate('common.moreActions'), exact: true })
          .first()
          .click();
        await page
          .getByText(translate('management.sections.clients.deleteNickname'), { exact: true })
          .last()
          .click();
        await page
          .getByRole('dialog')
          .getByRole('button', {
            name: translate('management.sections.clients.delete'),
            exact: true
          })
          .click();
        for (const address of PICKED) {
          await page
            .getByRole('checkbox', {
              name: translate('management.sections.clients.list.selectAddress', { address }),
              exact: true
            })
            .waitFor();
        }
        await page.evaluate(settle);
        assert.deepEqual(
          await page.evaluate(listState, PICKED),
          { checked: [], foot: addNickname },
          'once the saved nickname is deleted, both addresses come back to the unnamed list ' +
            `unchecked and its foot says "${addNickname}", not checked from before the save`
        );
      } finally {
        await context.close();
      }
    })
);
