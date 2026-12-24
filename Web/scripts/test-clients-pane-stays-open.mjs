import assert from 'node:assert/strict';
import test from 'node:test';
import { DESK, DESK_ADDRESS, DESK_ID, group, mountClients } from './clients-page.mjs';

/**
 * Management > Clients opens on the first client of the list. The pane stays on that client, with
 * what was typed in it, when the list is sorted anew and when a background read fails.
 */

const LAPTOP = group(2, 'Laptop', ['192.168.1.31']);
const TYPED = 'Zebra';

const openPage = async () => {
  const page = mountClients({
    groups: [group(DESK_ID, DESK, [DESK_ADDRESS]), LAPTOP],
    knownIps: [DESK_ADDRESS, ...LAPTOP.memberIps]
  });
  await page.settle();
  assert.equal(page.nicknameInput().value, DESK, 'the page opens on the first client');
  await page.typeNickname(TYPED);
  assert.equal(page.nicknameInput().value, TYPED);
  return page;
};

/** The nickname field's text, or what stands in its place when no client pane is drawn. */
const shownNickname = (page) =>
  page.of(page.components.ClientPane).length === 0 ? 'no pane' : page.nicknameInput().value;

test('the client the page opened on stays open when its place in the list changes', async () => {
  const changes = {
    'its rename is saved': (page) => page.save(),
    'someone else adds a nickname that sorts before it': async (page) => {
      page.nicknames.groups = [...page.nicknames.groups, group(3, 'Attic', ['192.168.1.32'])];
      await page.settle();
    }
  };
  const wrong = [];
  for (const [name, change] of Object.entries(changes)) {
    const page = await openPage();
    await change(page);
    const shown = shownNickname(page);
    if (shown !== TYPED) wrong.push(`${name}: the pane shows ${shown} instead of ${TYPED}`);
  }
  assert.deepEqual(wrong, [], 'the pane jumped to another client');
});

test('a background read that fails leaves the open client pane and its typed text in place', async () => {
  const reads = {
    'nickname list': {
      fail: async (page) => {
        page.nicknames.error = 'The connection is down';
        await page.settle();
      },
      recover: async (page) => {
        page.nicknames.error = null;
        await page.settle();
      }
    },
    'rule list, loaded with no rule in it': {
      fail: async (page) => {
        page.api.getStatsExclusions = async () => {
          throw new Error('The connection is down');
        };
        await page.deliver('DownloadsRefresh');
      },
      recover: async (page) => {
        page.api.getStatsExclusions = async () => ({ rules: [], unmeasuredPrefillPlatforms: [] });
        await page.deliver('DownloadsRefresh');
      }
    }
  };
  const wrong = [];
  for (const [name, { fail, recover }] of Object.entries(reads)) {
    const page = await openPage();
    await fail(page);
    const during = shownNickname(page);
    await recover(page);
    const after = shownNickname(page);
    if (during !== TYPED || after !== TYPED)
      wrong.push(`${name}: ${during} after the failed read, ${after} after the next good one`);
  }
  assert.deepEqual(wrong, [], `the nickname field no longer holds the typed ${TYPED}`);
});
