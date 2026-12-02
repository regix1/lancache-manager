import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn } from './component-tree.mjs';
import { mountUsersPage, sessionRow } from './users-page.mjs';

/**
 * The Users page marks no row as picked from a guess. When the first sessions read fails, the page
 * cannot know whether the viewer has a session of their own, so no row is drawn selected and the
 * pane shows the failure with its Retry. A Retry and the sessions that then land leave one selection
 * on screen, the viewer's own session, with no row drawn selected on the way there.
 */

const LOAD_FAILURE = 'The server could not be reached.';
const SESSIONS_FAILED = 'activeSessions.initialLoadFailed';
const OWN_SESSION_ID = 'session-admin';

const ADMIN = {
  accountId: 'account-admin',
  isMainAdmin: true,
  authenticationEnabled: true,
  accountMode: 'apiKeyPassword',
  sessionType: 'admin',
  sessionId: OWN_SESSION_ID,
  logout: async () => undefined,
  refreshAuth: async () => undefined
};
const OWN_SESSION = sessionRow({
  id: OWN_SESSION_ID,
  sessionType: 'admin',
  accountId: 'account-admin',
  username: 'owner',
  isCurrentSession: true
});

const shippedFetch = globalThis.fetch;
test.afterEach(() => {
  globalThis.fetch = shippedFetch;
});

test('a failed first sessions load selects no row, and Retry selects only your own session', async () => {
  let sessions = { sessions: [], loading: false, loaded: false, loadError: LOAD_FAILURE };
  const page = await mountUsersPage({ viewer: ADMIN, sessionsState: () => sessions });
  /** Each list row drawn selected, by its key, or by its title for a settings row. */
  const selectedRows = (drawn) =>
    elementsIn(drawn)
      .filter((element) => element.type === page.ListRow && element.props.selected === true)
      .map((element) => element.key ?? element.props.title);
  /** Whether the pane holds the sessions load failure. */
  const paneShowsFailure = (drawn) =>
    elementsIn(drawn)
      .filter((element) => element.type === page.CustomScrollbar)
      .some((pane) =>
        elementsIn(pane.props.children).some(
          (element) => element.type === page.ErrorBlock && element.props.title === SESSIONS_FAILED
        )
      );

  await page.settle();
  const failed = page.view();
  assert.deepEqual(
    selectedRows(failed),
    [],
    'after the first sessions read failed, a row was drawn selected from a guess'
  );
  assert.ok(paneShowsFailure(failed), 'the pane does not show the failed sessions read');

  // The person clicks Retry; the read is out and nothing has loaded yet.
  sessions = { sessions: [], loading: true, loaded: false, loadError: LOAD_FAILURE };
  await page.settle();
  assert.deepEqual(
    selectedRows(page.view()),
    [],
    'while Retry is out, a row was drawn selected before the sessions arrived'
  );

  sessions = { sessions: [OWN_SESSION], loading: false, loaded: true, loadError: null };
  await page.settle();
  assert.deepEqual(
    selectedRows(page.view()),
    [OWN_SESSION_ID],
    'once the sessions landed, your own session is not the one row drawn selected'
  );
});
