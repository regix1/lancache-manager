import assert from 'node:assert/strict';
import { answers, openClients } from './tab-page.mjs';
import { server, settle, stripNulls, translator } from './transpile-module.mjs';

// Management > Clients in the built app with two unnamed addresses checked and named with the
// list's foot button, which opens a new nickname's pane holding both addresses, and a faked server
// that stores nicknames and rules.

const translate = translator('en');
const GROUPS = '/api/client-groups';
const RULES = '/api/stats/exclusions';

export const PICKED = ['192.168.1.60', 'fd00::1a2b'];

export const nameSelected = translate('management.sections.clients.nameSelected', {
  count: PICKED.length
});

/** `answers` plus the two unnamed addresses in `PICKED` beside the one address of `DESK`. */
export const pickAnswers = () => {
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
 * The faked server's store. `hold` names the request whose answer waits for `release()`; `lose`
 * names the request whose first save is stored and never answered. The nickname `DESK` has no
 * change time unless `change` gives it one.
 */
export const clientsStore = ({ hold = null, lose = null } = {}) => {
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
    const operation = requestOf(method, path);
    if (operation === null) return base(route);
    const { status, json } = write[operation](request.postDataJSON(), Number(path.split('/')[3]));
    const body = JSON.stringify(stripNulls(json));
    store.saves += 1;
    if (operation === lose && !lost) {
      lost = true;
      return route.abort();
    }
    if (operation === hold) await gate.promise;
    return route.fulfill({ status, contentType: 'application/json', body });
  };
  return store;
};

/** Starts a new nickname from the list foot and settles. */
export const addNickname = async (page) => {
  await page
    .locator('.split-view-list-foot')
    .getByRole('button', {
      name: translate('management.sections.clients.addNickname'),
      exact: true
    })
    .click();
  await page.evaluate(settle);
};

/** Runs in the page. Which of `addresses` the list draws checked, and what its foot button says. */
export const listState = (addresses) => {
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
 * Opens Management > Clients at 1440 wide answered by `route`, checks `addresses` (both `PICKED`
 * addresses unless given), clicks "Name N selected", and waits for the new-nickname pane that lists
 * them. The caller closes the returned context.
 */
export const openNewNickname = async (browser, route, addresses = PICKED) => {
  const foot = translate('management.sections.clients.nameSelected', { count: addresses.length });
  const opened = await openClients(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'clients' },
    route
  });
  const { page } = opened;
  assert.equal(await page.evaluate(() => globalThis.innerWidth), 1440, 'the page opens 1440 wide');
  for (const address of addresses) {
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
    { checked: addresses, foot },
    'the list draws the addresses checked before the click'
  );
  await page
    .locator('.split-view-list-foot')
    .getByRole('button', { name: foot, exact: true })
    .click();
  await page.evaluate(settle);
  const detail = page.locator('.split-view-detail');
  await detail
    .getByText(translate('management.sections.clients.pane.newNickname'), { exact: true })
    .first()
    .waitFor();
  for (const address of addresses) {
    await detail.getByText(address, { exact: true }).first().waitFor();
  }
  return opened;
};
