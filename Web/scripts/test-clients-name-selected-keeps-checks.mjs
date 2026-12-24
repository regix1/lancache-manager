import assert from 'node:assert/strict';
import test from 'node:test';
import {
  listState,
  nameSelected,
  openNewNickname,
  PICKED,
  pickAnswers
} from './clients-new-nickname.mjs';
import { pickRow } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium with every API answer faked, on
// Management > Clients, checks two unnamed addresses, and names them with the list's foot button.
// Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');

const DESK = 'uitest-desk';
const NICKNAME = 'uitest-console';

const addNickname = translate('management.sections.clients.addNickname');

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
        await page.evaluate(settle);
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
