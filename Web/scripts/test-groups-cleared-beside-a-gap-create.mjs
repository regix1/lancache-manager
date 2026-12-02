import assert from 'node:assert/strict';
import test from 'node:test';
import { lounge, mountClientGroups } from './reset-readers.mjs';

/**
 * A database reset that clears the client groups deletes them and commits, and only then sends
 * `ClientGroupsCleared`. A group an admin creates between that delete and the clear is kept by the
 * server, and its `ClientGroupCreated` push can reach the windows before the clear. Every open window
 * must end listing the groups the server holds once both pushes are in, whatever order the two pushes
 * and the read the create starts arrive in.
 */

const workshop = {
  ...lounge,
  id: 9,
  nickname: 'Workshop',
  createdAtUtc: '2026-11-02T10:00:00Z',
  updatedAtUtc: '2026-11-02T10:00:00Z',
  memberIps: ['10.0.0.7']
};

/** What the server holds once the reset committed and the create was stored after its delete. */
const stored = [workshop];

/** The window's steps; each order below runs all three. */
const steps = {
  created: (page) => page.socket.deliver('ClientGroupCreated', workshop),
  createdReadAnswers: (page) => {
    for (const read of page.reads.splice(0)) read.resolve(stored);
  },
  cleared: (page) =>
    page.socket.deliver('ClientGroupsCleared', {
      message: 'All client groups have been cleared',
      timestamp: '2026-11-02T10:00:01Z'
    })
};

const orders = [
  ['created', 'createdReadAnswers', 'cleared'],
  ['created', 'cleared', 'createdReadAnswers'],
  ['cleared', 'created', 'createdReadAnswers']
];

const listedIds = (page) => page.drawOnce().clientGroups.map((group) => group.id);

test('a group created between the reset delete and its clear push stays listed in every window', async () => {
  const storedIds = stored.map((group) => group.id);
  const wrong = [];
  for (const order of orders) {
    const page = mountClientGroups();
    try {
      page.drawOnce();
      await page.settle();
      for (const read of page.reads.splice(0)) read.resolve([lounge]);
      await page.settle();
      assert.deepEqual(
        listedIds(page),
        [lounge.id],
        `${order.join(', ')}: the window listed its group first`
      );

      for (const step of order) {
        steps[step](page);
        await page.settle();
      }
      // Any read the window starts from here on reads what the server holds.
      for (let reread = 0; reread < 3; reread += 1) {
        for (const read of page.reads.splice(0)) read.resolve(stored);
        await page.settle();
      }

      const listed = listedIds(page);
      if (
        !listed.every((id, index) => id === storedIds[index]) ||
        listed.length !== storedIds.length
      ) {
        wrong.push(
          `${order.join(', ')}: the window lists group ids [${listed.join(', ')}] while the server holds [${storedIds.join(', ')}]`
        );
      }
    } finally {
      page.unmount();
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `a group stored during a database reset is missing from the windows until a reload: ${wrong.join('; ')}`
  );
});
