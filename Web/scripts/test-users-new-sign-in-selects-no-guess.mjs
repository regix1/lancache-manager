import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountUsersPage, ownSharedSession } from './users-page.mjs';
import { mountSessions } from './user-sessions-hook.mjs';

/**
 * With sign-in off, this window can be handed a new shared session while the Users page stays open
 * (another window resets the sessions table, rotates the API key or revokes the shared session).
 * The sessions list then reads again for the new sign-in. With no row clicked, the page marks no
 * row as picked from a guess while that read is out: the only rows it draws selected are this
 * window's own session before the change and its new own session once the list lands. A list read
 * for the old session that is still out when the change comes may answer before or after the new
 * one.
 */

const OLD_SESSION_ID = 'shared-before';
const NEW_SESSION_ID = 'shared-after';

// Whether a read for the old session is out when the change comes, and which read answers first.
const ORDERS = [
  { name: 'no read out for the old session', oldReadOut: false, newAnswersFirst: false },
  { name: 'the old read answers first', oldReadOut: true, newAnswersFirst: false },
  { name: 'the new read answers first', oldReadOut: true, newAnswersFirst: true }
];

const shippedFetch = globalThis.fetch;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
});

/** What the page draws selected before, during and after the sessions read for a new sign-in. */
const selectionsAcrossChange = async ({ oldReadOut, newAnswersFirst }) => {
  // One sign-in state, read by the sessions hook and by the page at every draw.
  const viewer = {
    accountId: null,
    isMainAdmin: false,
    authenticationEnabled: false,
    accountMode: 'apiKeyPassword',
    sessionType: 'admin',
    sessionId: OLD_SESSION_ID,
    logout: async () => undefined,
    refreshAuth: async () => undefined
  };
  const sessions = mountSessions({ useAuth: () => viewer });
  const oldRows = [ownSharedSession(OLD_SESSION_ID)];
  sessions.server.sessions = oldRows;
  let hookState = sessions.shown();
  const page = await mountUsersPage({ viewer, sessionsState: () => hookState });
  /** Each list row drawn selected, by its key, or by its title for a settings row. */
  const selectedRows = () =>
    elementsIn(page.view())
      .filter((element) => element.type === page.ListRow && element.props.selected === true)
      .map((element) => element.key ?? element.props.title);
  /** Settles the real hook, then the page drawn from what the hook now returns. */
  const settleBoth = async () => {
    await sessions.settle();
    hookState = sessions.shown();
    await page.settle();
  };

  await settleBoth();
  if (oldReadOut) await sessions.loadedThenReading(oldRows);
  else await sessions.answerAll();
  await settleBoth();
  const before = selectedRows();

  // This window reconnects with a new shared session; the list read for it is held.
  viewer.sessionId = NEW_SESSION_ID;
  sessions.server.sessions = [ownSharedSession(NEW_SESSION_ID)];
  await settleBoth();
  const readsOut = sessions.reads.length;
  const during = selectedRows();

  if (newAnswersFirst) {
    sessions.reads.pop()();
    await settleBoth();
  }
  await sessions.answerAll();
  await settleBoth();
  return { before, readsOut, during, after: selectedRows() };
};

test('a new sign-in identity draws no row selected until its own session lands', async () => {
  const wrong = [];
  for (const order of ORDERS) {
    const shown = await selectionsAcrossChange(order);
    if (shown.readsOut === 0) wrong.push(`${order.name}: the new sign-in did not read the list`);
    if (shown.before.join() !== OLD_SESSION_ID) {
      wrong.push(
        `${order.name}: before the change, [${shown.before.join(', ')}] was drawn selected instead of the own session of this window`
      );
    }
    if (shown.during.length > 0) {
      wrong.push(
        `${order.name}: while the sessions list read for the new sign-in was out, [${shown.during.join(', ')}] was drawn selected from a guess`
      );
    }
    if (shown.after.join() !== NEW_SESSION_ID) {
      wrong.push(
        `${order.name}: once the sessions of the new sign-in landed, [${shown.after.join(', ')}] was drawn selected instead of its own session`
      );
    }
  }
  assert.deepEqual(wrong, [], wrong.join('; '));
});
