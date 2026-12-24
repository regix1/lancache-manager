import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { openNewNickname, PICKED, pickAnswers } from './clients-new-nickname.mjs';
import { detail, listRow, openClients, pickRow, waitFor } from './tab-page.mjs';
import {
  collectNodes,
  ordersOf,
  parseSource,
  server,
  settle,
  stripNulls,
  translator,
  withBrowser
} from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium on Management > Clients against a
// faked server that stores nicknames and rules and checks the time each save sends, the way the
// server does. A save's answer can be held or lost after the save was stored. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const translate = translator('en');
const clientsText = (key, values) => translate(`management.sections.clients.${key}`, values);

const GROUPS = '/api/client-groups';
const RULES = '/api/stats/exclusions';
const DESK = 'uitest-desk';
const SECOND_ADDRESS = '192.168.1.31';
const NICKNAME = 'uitest-console';
const TYPED = 'typed while the save ran';

/**
 * The faked server's store. `hold` names the request whose answer waits for `release()`; `lose`
 * names the request whose first save is stored and never answered. The nickname `DESK` has no
 * change time unless `change` gives it one.
 */
const clientsStore = ({ hold = null, lose = null } = {}) => {
  const stub = pickAnswers();
  const gate = Promise.withResolvers();
  let stamps = 0;
  let version = 1;
  let lost = false;
  const store = {
    desk: stub[GROUPS][0],
    groups: stub[GROUPS],
    rules: stub[RULES].rules,
    groupReads: 0,
    ruleReads: 0,
    saves: 0,
    release: gate.resolve,
    change: (group, fields) => {
      stamps += 1;
      Object.assign(group, fields, {
        updatedAtUtc: `2026-12-05T10:00:${String(stamps).padStart(2, '0')}.111111Z`
      });
      return group;
    }
  };
  const rulesAnswer = () => ({ ...stub[RULES], rules: store.rules, version: `v${version}` });
  const checked = (id, body, fields) => {
    const group = store.groups.find((entry) => entry.id === id);
    const expected = body.expectedUpdatedAtUtc ?? null;
    if (expected !== null && expected !== (group.updatedAtUtc ?? group.createdAtUtc)) {
      return { status: 409, json: { error: 'client-group-changed', currentGroup: group } };
    }
    return { status: 200, json: store.change(group, fields) };
  };
  const write = {
    createClientGroup: (body) => {
      if (store.groups.some((entry) => entry.nickname === body.nickname)) {
        return {
          status: 400,
          json: {
            stageKey: 'errors.clientGroups.nicknameTaken',
            error: 'A client group with this nickname already exists'
          }
        };
      }
      const { initialIps, ...fields } = body;
      const group = store.change(
        { id: 100 + store.groups.length, createdAtUtc: new Date().toISOString() },
        { ...fields, memberIps: initialIps }
      );
      store.groups.push(group);
      return { status: 201, json: { ...group, rejectedIps: [] } };
    },
    updateClientGroup: (body, id) =>
      checked(id, body, {
        nickname: body.nickname,
        description: body.description,
        separateMemberRows: body.separateMemberRows
      }),
    setClientGroupMembers: (body, id) => {
      const answer = checked(id, body, { memberIps: body.clientIps });
      return answer.status === 200
        ? { status: 200, json: { group: answer.json, rejectedIps: [] } }
        : answer;
    },
    updateStatsExclusionRules: (body) => {
      if (body.version !== `v${version}`) {
        return { status: 409, json: { stageKey: 'errors.conflict.exclusionsChanged' } };
      }
      version += 1;
      store.rules = body.rules;
      return { status: 200, json: rulesAnswer() };
    }
  };
  const requestOf = (method, path) => {
    if (path === RULES && method === 'PUT') return 'updateStatsExclusionRules';
    if (path === GROUPS && method === 'POST') return 'createClientGroup';
    if (!path.startsWith(`${GROUPS}/`) || method !== 'PUT') return null;
    return path.endsWith('/members') ? 'setClientGroupMembers' : 'updateClientGroup';
  };
  const base = server(stub);
  store.route = async (route) => {
    const request = route.request();
    const method = request.method();
    const path = new URL(request.url()).pathname;
    if (method === 'GET' && path === GROUPS) {
      store.groupReads += 1;
      return route.fulfill({ json: stripNulls(store.groups) });
    }
    if (method === 'GET' && path === RULES) {
      store.ruleReads += 1;
      return route.fulfill({ json: rulesAnswer() });
    }
    const name = requestOf(method, path);
    if (name === null) return base(route);
    const { status, json } = write[name](request.postDataJSON(), Number(path.split('/')[3]));
    const body = JSON.stringify(stripNulls(json));
    store.saves += 1;
    if (name === lose && !lost) {
      lost = true;
      return route.abort();
    }
    if (name === hold) await gate.promise;
    return route.fulfill({ status, contentType: 'application/json', body });
  };
  return store;
};

/** The controls of the pane on screen and what it says. */
const paneOf = (page) => {
  const pane = detail(page);
  const field = (key) =>
    pane.getByRole('textbox', { name: clientsText(`fields.${key}`), exact: true });
  const saveButton = pane.locator('.save-bar .pane-btn');
  const alerts = pane.locator('.save-bar .alert');
  const finished = async () => {
    await waitFor(
      async () => (await saveButton.getAttribute('aria-disabled')) === null,
      'the save never ended'
    );
    await page.evaluate(settle);
  };
  return {
    nickname: field('nickname'),
    description: field('description'),
    hide: pane.getByRole('radio', { name: clientsText('modeHide'), exact: true }).first(),
    remove: (address) =>
      pane.getByRole('button', { name: `${translate('common.remove')} ${address}`, exact: true }),
    alerts,
    saveButton,
    alertTexts: async () =>
      (await alerts.allInnerTexts()).map((text) => text.replaceAll(/\s+/g, ' ').trim()),
    save: async () => {
      await saveButton.click();
      await finished();
    },
    /** Retry, when the pane still offers a save after the last one failed. */
    saveAgain: async () => {
      if (!(await saveButton.isEnabled())) return;
      await saveButton.click();
      await finished();
    }
  };
};

/** Opens the page on `store` and picks the list row `title`. */
const openRow = async (browser, store, title) => {
  const opened = await openClients(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route: store.route
  });
  await pickRow(opened.page, translate, title);
  return opened;
};

/** Sends the nickname event and waits until the page has read the list again. */
const announceGroup = async ({ page, hub }, store) => {
  const reads = store.groupReads;
  hub.send('ClientGroupUpdated', store.desk);
  await waitFor(() => store.groupReads > reads, 'the event did not read the nicknames again');
  await page.evaluate(settle);
};

test(
  "a nickname with no change time is not saved over another person's change",
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const seen = {};
      for (const listRead of [false, true]) {
        const store = clientsStore();
        const opened = await openRow(browser, store, DESK);
        try {
          const pane = paneOf(opened.page);
          await pane.nickname.fill(NICKNAME);
          store.change(store.desk, { description: 'Upstairs' });
          if (listRead) await announceGroup(opened, store);
          await pane.save();
          seen[listRead ? 'list read before the save' : 'list not read'] = {
            storedDescription: store.desk.description,
            told: (await pane.alerts.count()) > 0
          };
        } finally {
          await opened.context.close();
        }
      }
      const kept = { storedDescription: 'Upstairs', told: true };
      assert.deepEqual(
        seen,
        { 'list not read': kept, 'list read before the save': kept },
        "the other person's description stays stored and the second save is told about it"
      );
    })
);

const newEntrySaves = [
  {
    name: 'a new nickname',
    request: 'createClientGroup',
    addresses: PICKED,
    fill: (pane) => pane.nickname.fill(NICKNAME),
    answered: ({ page }) => listRow(page, NICKNAME).waitFor()
  },
  {
    name: 'a rule of a new entry without a nickname',
    request: 'updateStatsExclusionRules',
    addresses: PICKED.slice(0, 1),
    fill: (pane) => pane.hide.click(),
    answered: (_opened, store, reads) =>
      waitFor(() => store.ruleReads > reads, 'the rules were not read after the save')
  }
];

test(
  'a new entry saved while another row is open leaves that row open with its typed text',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const seen = {};
      const expected = {};
      for (const entry of newEntrySaves) {
        for (const order of ordersOf(['answer', 'pick another row'])) {
          const store = clientsStore({ hold: entry.request });
          const opened = await openNewNickname(browser, store.route, entry.addresses);
          try {
            const { page } = opened;
            const pane = paneOf(page);
            await entry.fill(pane);
            const reads = store.ruleReads;
            await pane.saveButton.click();
            await waitFor(() => store.saves === 1, `${entry.name}: the save was not sent`);
            const steps = {
              answer: async () => {
                store.release();
                await entry.answered(opened, store, reads);
                await page.evaluate(settle);
              },
              'pick another row': async () => {
                await pickRow(page, translate, DESK);
                await pane.description.fill(TYPED);
              }
            };
            for (const step of order) await steps[step]();
            const label = `${entry.name}: ${order.join(', then ')}`;
            seen[label] = {
              nickname: await pane.nickname.inputValue(),
              description:
                (await pane.description.count()) === 0 ? null : await pane.description.inputValue()
            };
            expected[label] = { nickname: DESK, description: TYPED };
          } finally {
            await opened.context.close();
          }
        }
      }
      assert.deepEqual(seen, expected, 'the row the person picked stays open with what was typed');
    })
);

const openDesk = (browser, store) => {
  store.change(store.desk, { memberIps: [store.desk.memberIps[0], SECOND_ADDRESS] });
  return openRow(browser, store, DESK);
};
const renameAndRemove = async (pane) => {
  await pane.nickname.fill(NICKNAME);
  await pane.remove(SECOND_ADDRESS).click();
};
const storedGroups = (store) =>
  store.groups.map(({ nickname, memberIps }) => `${nickname}: ${memberIps.join(' ')}`);
const storedModes = (store) => store.rules.map((rule) => `${rule.ip}|${rule.traffic}|${rule.mode}`);

/** Every save of the Clients page, by the request whose first answer is lost. */
const lostSaves = [
  {
    name: 'create a nickname',
    request: 'createClientGroup',
    open: (browser, store) => openNewNickname(browser, store.route),
    edit: (pane) => pane.nickname.fill(NICKNAME),
    stored: storedGroups,
    expected: [`${DESK}: 192.168.1.30`, `${NICKNAME}: ${PICKED.join(' ')}`]
  },
  {
    name: 'edit a nickname, its fields lost',
    request: 'updateClientGroup',
    open: openDesk,
    edit: renameAndRemove,
    stored: storedGroups,
    expected: [`${NICKNAME}: 192.168.1.30`]
  },
  {
    name: 'edit a nickname, its addresses lost',
    request: 'setClientGroupMembers',
    open: openDesk,
    edit: renameAndRemove,
    stored: storedGroups,
    expected: [`${NICKNAME}: 192.168.1.30`]
  },
  {
    name: 'rule of a client',
    request: 'updateStatsExclusionRules',
    open: (browser, store) => openRow(browser, store, DESK),
    edit: (pane) => pane.hide.click(),
    stored: storedModes,
    expected: ['|prefill|exclude', '192.168.1.30|all|hide']
  },
  {
    name: 'rule of Prefill traffic',
    request: 'updateStatsExclusionRules',
    open: (browser, store) => openRow(browser, store, clientsText('list.prefillTraffic')),
    edit: (pane) => pane.hide.click(),
    stored: storedModes,
    expected: ['|prefill|hide']
  }
];

/** Runs `save` until its first answer is lost and the page has shown that. */
const loseAnswer = async (browser, save, store) => {
  const opened = await save.open(browser, store);
  const pane = paneOf(opened.page);
  await save.edit(pane);
  const reads = store.ruleReads;
  await pane.save();
  if (save.request === 'updateStatsExclusionRules') {
    await waitFor(() => store.ruleReads > reads, `${save.name}: the rules were not read again`);
    await opened.page.evaluate(settle);
  }
  assert.ok((await pane.alerts.count()) > 0, `${save.name}: the lost answer shows no failure`);
  return { ...opened, pane };
};

test(
  'a Clients page save that was stored without an answer goes through on Retry',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const api = parseSource('src/services/api.service.ts');
    const saveRequests = collectNodes(api, (node) => {
      if (!typescript.isMethodDeclaration(node)) return false;
      const text = node.getText(api);
      return (
        /\/(client-groups|stats\/exclusions)\b/.test(text) && /method: '(POST|PUT)'/.test(text)
      );
    }).map((node) => node.name.getText(api));
    assert.ok(saveRequests.length > 0, 'the page has at least one save request');
    assert.deepEqual(
      saveRequests.sort(),
      [...new Set(lostSaves.map((save) => save.request))].sort(),
      'every save request of the Clients page has a case here'
    );

    await withBrowser(async (browser) => {
      const seen = {};
      const expected = {};
      for (const save of lostSaves) {
        // A nickname event can reach the page before Retry; the rules are read again either way.
        for (const listRead of save.stored === storedGroups ? [false, true] : [false]) {
          const store = clientsStore({ lose: save.request });
          const { context, pane, ...opened } = await loseAnswer(browser, save, store);
          try {
            if (listRead) await announceGroup(opened, store);
            await pane.saveAgain();
            const label = `${save.name}${listRead ? ', list read before Retry' : ''}`;
            seen[label] = { stored: save.stored(store), shown: await pane.alertTexts() };
            expected[label] = { stored: save.expected, shown: [] };
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(seen, expected, "Retry finishes the person's own save and shows no refusal");
    });
  }
);

test(
  'Retry after a lost answer keeps an address another person added in between',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const save = lostSaves.find((entry) => entry.request === 'updateClientGroup');
      const store = clientsStore({ lose: save.request });
      const { context, pane } = await loseAnswer(browser, save, store);
      try {
        const added = '192.168.1.99';
        store.change(store.desk, { memberIps: [...store.desk.memberIps, added] });
        await pane.saveAgain();
        assert.ok(store.desk.memberIps.includes(added), 'the added address is still stored');
        assert.ok((await pane.alerts.count()) > 0, 'the person is told about the change');
      } finally {
        await context.close();
      }
    })
);
