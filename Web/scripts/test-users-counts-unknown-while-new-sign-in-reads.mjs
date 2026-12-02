import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, inert } from './component-tree.mjs';
import { mountUsersPage, ownSharedSession } from './users-page.mjs';
import { mountSessions } from './user-sessions-hook.mjs';

/**
 * When this window is handed a new sign-in while the Users page is open, the sessions list is read
 * again from nothing. While that read is out the page does not know how many sessions there are:
 * the Signed in, Guests and Ended filter counts hold their placeholder rather than reading 0, and
 * Guest access, opened by the person, is told the guest count is unknown rather than 0 (a count of
 * 0 takes its Reset item away).
 */

const OLD_SESSION_ID = 'shared-before';
const NEW_SESSION_ID = 'shared-after';
const SESSION_FILTERS = ['signedIn', 'guests', 'ended'];

const shippedFetch = globalThis.fetch;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
});

test('while a new sign-in reads its sessions, the counts read as unknown, not 0', async () => {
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
  // This window's own shared session, the only row the list holds.
  sessions.server.sessions = [ownSharedSession(OLD_SESSION_ID)];
  let hookState = sessions.shown();
  // A refused guest-defaults read still draws the Guest access settings, under its error; the test
  // reads the props the page hands them.
  const GuestConfiguration = inert('GuestConfiguration');
  const page = await mountUsersPage({
    viewer,
    sessionsState: () => hookState,
    answers: {
      getGuestConfig: async () => {
        throw new Error('The server could not be reached.');
      }
    },
    standIns: { GuestConfiguration }
  });
  const settleBoth = async () => {
    await sessions.settle();
    hookState = sessions.shown();
    await page.settle();
  };
  /** The number each sessions filter chip shows, or null while it holds its placeholder. */
  const chipCounts = () => {
    const [filters] = elementsIn(page.view()).filter(
      (element) => element.type === page.SegmentedControl
    );
    assert.ok(filters, 'the list filters are not drawn');
    return Object.fromEntries(
      filters.props.options
        .filter((option) => SESSION_FILTERS.includes(option.value))
        .map((option) => {
          const [badge] = elementsIn(option.label).filter(
            (element) => element.props.className === 'badge-count'
          );
          const count = badge.props.children;
          return [option.value, typeof count === 'number' ? count : null];
        })
    );
  };
  /** The guest count handed to the Guest access settings. */
  const guestCount = () => {
    const [settings] = elementsIn(page.view()).filter(
      (element) => element.type === GuestConfiguration
    );
    assert.ok(settings, 'the Guest access settings are not drawn');
    return settings.props.guestCount;
  };

  await settleBoth();
  await sessions.answerAll();
  await settleBoth();
  assert.deepEqual(chipCounts(), { signedIn: 1, guests: 0, ended: 0 });

  // The person opens Guest access.
  const [guestRow] = elementsIn(page.view()).filter(
    (element) =>
      element.type === page.ListRow && element.props.title === 'activeSessions.access.title'
  );
  guestRow.props.onSelect();
  await settleBoth();
  assert.equal(guestCount(), 0);

  // This window is handed a new sign-in; the sessions read for it is held.
  viewer.sessionId = NEW_SESSION_ID;
  sessions.server.sessions = [ownSharedSession(NEW_SESSION_ID)];
  await settleBoth();
  assert.ok(sessions.reads.length > 0, 'the new sign-in did not read the list');
  assert.deepEqual(
    chipCounts(),
    { signedIn: null, guests: null, ended: null },
    'while the new sign-in read its sessions, the filter counts read 0 instead of their placeholder'
  );
  assert.equal(
    guestCount(),
    null,
    'while the new sign-in read its sessions, Guest access was told there are 0 guests'
  );

  await sessions.answerAll();
  await settleBoth();
  assert.deepEqual(chipCounts(), { signedIn: 1, guests: 0, ended: 0 });
  assert.equal(guestCount(), 0);
});
