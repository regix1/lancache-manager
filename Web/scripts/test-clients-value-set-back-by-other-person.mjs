import assert from 'node:assert/strict';
import test from 'node:test';
import { DESK, DESK_ADDRESS, DESK_ID, group, mountClients, rulesChanged } from './clients-page.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Management > Clients: a person saves twice in one open pane, and someone else then sets the value
 * back to the first of those saves. That is the other person's change, so the next save here is
 * refused, says that the value was changed, and leaves what the other person stored.
 */

const PREFILL = 'management.sections.clients.list.prefillTraffic';

const openPage = async () => {
  const page = mountClients({
    groups: [group(DESK_ID, DESK, [DESK_ADDRESS])],
    knownIps: [DESK_ADDRESS]
  });
  await page.settle();
  return page;
};

const nicknameForm = async () => {
  const page = await openPage();
  return {
    page,
    values: { first: 'PC-1', second: 'PC-2', next: 'PC-3' },
    edit: page.typeNickname,
    stored: () => page.nicknames.groups[0].nickname,
    storeAgain: async (nickname) => {
      page.nicknames.groups = [
        { ...page.nicknames.groups[0], nickname, updatedAtUtc: 'stored by someone else' }
      ];
      await page.settle();
    },
    refused: /common\.changedElsewhere/
  };
};

/** The rule pane `title` over a server that refuses a list built from an older version. */
const ruleForm = (title) => async () => {
  const page = await openPage();
  let stored = { rules: [], version: 'v0' };
  let saves = 0;
  const store = (rules) => {
    stored = { rules, version: `v${(saves += 1)}` };
  };
  page.api.getStatsExclusions = async () => ({ ...stored, unmeasuredPrefillPlatforms: [] });
  page.api.updateStatsExclusionRules = async (rules, version) => {
    if (version !== stored.version) throw rulesChanged();
    store(rules);
    return stored;
  };
  await page.deliver('DownloadsRefresh');
  await page.choose(title);
  const mode = () => stored.rules[0]?.mode ?? 'count';
  return {
    page,
    values: { first: 'hide', second: 'exclude', next: 'count' },
    edit: page.pickPaneMode,
    stored: mode,
    storeAgain: async (value) => store(stored.rules.map((entry) => ({ ...entry, mode: value }))),
    // The server's refusal, or the pane's own line once it has read the other person's rule.
    refused: /The rules were changed|pane\.reviewChangedRules/
  };
};

test('a value someone else set back to an earlier save is kept, and the next save says it was changed', async () => {
  const forms = {
    nickname: nicknameForm,
    'address rule': ruleForm(DESK),
    'Prefill traffic rule': ruleForm(PREFILL)
  };
  const wrong = [];
  for (const [name, open] of Object.entries(forms)) {
    for (const order of ordersOf(['the next edit', 'the other change'])) {
      const { page, values, edit, stored, storeAgain, refused } = await open();
      for (const value of [values.first, values.second]) {
        await edit(value);
        await page.save();
        assert.equal(page.failureText(), '', `${name}: saving ${value}`);
        assert.equal(stored(), value, `${name}: saving ${value}`);
      }

      const steps = {
        'the next edit': () => edit(values.next),
        'the other change': () => storeAgain(values.first)
      };
      for (const step of order) await steps[step]();
      await page.save();

      if (stored() !== values.first || !refused.test(page.failureText()))
        wrong.push(
          `${name}, ${order.join(' then ')}: ${values.first} from someone else became ${stored()}, and the pane says "${page.failureText()}"`
        );
    }
  }
  assert.deepEqual(wrong, [], "someone else's change was overwritten or not named");
});

test('an address picked before a refused save still counts as unsaved, and the typed name comes back on request', async () => {
  const page = await openPage();
  const picked = '192.168.1.31';
  page.picker().props.onLookupNames('desk-tablet', [picked]);
  page.picker().props.chosen.toggle(picked);
  await page.typeNickname('Desk PC');
  page.nicknames.groups = [
    { ...page.nicknames.groups[0], nickname: 'Study', updatedAtUtc: 'stored by someone else' }
  ];
  await page.settle();
  await page.save();
  assert.match(page.failureText(), /common\.changedElsewhere/);
  assert.equal(page.nicknameInput().value, 'Study', 'the field does not show the newer name');
  assert.equal(page.saveBar().dirty, true, 'the picked address no longer counts as unsaved');
  assert.equal(page.saveBar().label, 'common.save');

  await page.putBack();
  assert.equal(page.nicknameInput().value, 'Desk PC', 'the typed name did not come back');
  assert.equal(page.failureText(), '');
  await page.save();
  assert.equal(page.failureText(), '');
  const [stored] = page.nicknames.groups;
  assert.equal(stored.nickname, 'Desk PC');
  assert.deepEqual(stored.memberIps, [DESK_ADDRESS, picked]);
  assert.equal(page.saveBar().dirty, false);
});
