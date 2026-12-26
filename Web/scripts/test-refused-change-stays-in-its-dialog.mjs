import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, failuresIn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { prefillSessionAnswers } from './prefill-page.mjs';
import { mountHistory, scanRow } from './removal-managers.mjs';
import {
  GUEST_SESSION,
  managementCard,
  openPane,
  openTab,
  openUsers,
  shownText,
  waitFor,
  withGuest
} from './tab-page.mjs';
import { browserTest, english, server, settle, translator } from './transpile-module.mjs';

// A dialog that asked for a change says why it failed: no popup repeats it, the message stays until
// the next answer, a change nothing answered is not called failed, and a new opening starts without
// it. Needs a build and `PLAYWRIGHT_PATH`, apart from the tests drawn by hand at the end.

const t = translator('en');
const GUEST_FILTER = 'user.panes.list.filters.guests';
const DATABASE_DOWN = 'The database is unavailable';
const NO_ANSWER = t('common.errors.changeNoAnswer');
const BAN = { id: 7, username: 'harbor-guest', isLifted: false, isActive: true };
const at = (seconds) => new Date(Date.now() + seconds * 1000).toISOString();

/** The Users page with one guest signed in and the pane `title` open, behind `filter` if given. */
const openUsersPane = (title, filter) => async (browser) => {
  const opened = await openUsers(browser, {
    width: 1440,
    language: 'en',
    route: server(withGuest())
  });
  await openPane(opened.page, t, title, filter);
  return opened;
};

/** Picks the item `key` in the menu of the open pane. */
const fromPaneMenu =
  (key) =>
  async ({ page }) => {
    await page
      .locator('.split-view-detail')
      .getByRole('button', { name: t('common.moreActions'), exact: true })
      .first()
      .click();
    await page.evaluate(settle);
    await page.getByText(t(key), { exact: true }).last().click();
  };

/** Management > Prefill Sessions with one live guest session and one banned guest. */
const openPrefillSessions = (browser) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'prefill-sessions' },
    route: server({
      ...prefillSessionAnswers(),
      '/api/prefill-admin/sessions/active': [
        {
          id: 'live-guest',
          userId: 'guest-1',
          containerId: 'container-1',
          containerName: 'prefill-steam-1',
          status: 'Active',
          createdAt: at(-600),
          expiresAt: at(3600),
          authState: 'Authenticated',
          loginAttempt: 0
        }
      ],
      '/api/prefill-admin/bans': [{ ...BAN, bannedAtUtc: at(-3600) }]
    }),
    tab: 'management',
    shown: `text="${BAN.username}"`
  });

const GUEST_ACCESS = t('activeSessions.access.title');
const SESSIONS = 'management.prefillSessions';

/** Each dialog: the page, the way to it, its button, its request and the title of its failure. */
const DIALOGS = {
  'deleting a session': {
    open: openUsersPane(t('activeSessions.filters.guest'), GUEST_FILTER),
    ask: fromPaneMenu('user.panes.menu.deleteSession'),
    path: `/api/sessions/${GUEST_SESSION}`,
    confirm: 'activeSessions.deleteModal.confirm',
    title: 'activeSessions.errors.deleteSession'
  },
  'resetting every guest': {
    open: openUsersPane(GUEST_ACCESS),
    ask: fromPaneMenu('user.bulkActions.buttons.reset'),
    path: '/api/sessions/bulk/reset-to-defaults',
    confirm: 'user.bulkActions.resetModal.confirm',
    title: 'user.bulkActions.errors.resetFailed'
  },
  'clearing every guest': {
    open: openUsersPane(GUEST_ACCESS),
    ask: fromPaneMenu('user.bulkActions.buttons.clear'),
    path: '/api/sessions/bulk/clear-guests',
    confirm: 'user.bulkActions.clearModal.confirm',
    title: 'user.bulkActions.errors.clearFailed'
  },
  'wiping every account': {
    open: openUsersPane(t('user.panes.list.signIn')),
    ask: fromPaneMenu('user.accounts.actions.wipe'),
    path: '/api/accounts/wipe',
    confirm: 'user.accounts.actions.wipe',
    title: 'user.accounts.errors.wipe'
  },
  'ending every prefill session': {
    open: openPrefillSessions,
    ask: async ({ page }) => {
      await managementCard(page, `${SESSIONS}.liveSessions`)
        .getByRole('button', { name: t('management.actions.menuLabel'), exact: true })
        .click();
      await page.getByText(english(`${SESSIONS}.endAll`, { count: 1 }), { exact: true }).click();
    },
    path: '/api/prefill-admin/sessions/terminate-all',
    confirm: `${SESSIONS}.modals.terminateAll.confirm`,
    title: `${SESSIONS}.errors.terminateAll`
  },
  'lifting a ban': {
    open: openPrefillSessions,
    ask: ({ page }) =>
      page.getByRole('button', { name: t(`${SESSIONS}.tooltips.liftBan`), exact: true }).click(),
    path: `/api/prefill-admin/bans/${BAN.id}/lift`,
    confirm: `${SESSIONS}.modals.liftBan.confirm`,
    title: `${SESSIONS}.errors.liftBan`
  }
};

/** Runs in the page: every time limit set from now on runs out when `endLimits` is called. */
const holdLimits = () => {
  const limits = [];
  AbortSignal.timeout = () => {
    const limit = new AbortController();
    limits.push(limit);
    return limit.signal;
  };
  globalThis.endLimits = () => {
    const reason = new DOMException('The operation timed out.', 'TimeoutError');
    for (const limit of limits.splice(0)) limit.abort(reason);
  };
};

for (const [name, { open, ask, path, confirm, title: titleKey }] of Object.entries(DIALOGS))
  browserTest(`${name}: the dialog says why it failed`, async (browser) => {
    const opened = await open(browser);
    const { context, page } = opened;
    const title = t(titleKey);
    const dialog = page.getByRole('dialog');
    const button = dialog.getByRole('button', { name: t(confirm), exact: true });
    const ended = async () => (await button.getAttribute('aria-disabled')) !== 'true';
    const says = () => dialog.evaluate(shownText);
    const shownOutside = async () =>
      (await page.locator('body').evaluate(shownText)).split(title).length -
      (await says()).split(title).length;
    const question = async () => {
      await ask(opened);
      await dialog.waitFor();
      await page.evaluate(settle);
    };
    const sent = { count: 0, held: false };
    await page.route(`**${path}`, (route) => {
      if (route.request().method() === 'GET') return route.fallback();
      sent.count += 1;
      return sent.held ? undefined : route.fulfill({ status: 500, json: { error: DATABASE_DOWN } });
    });
    try {
      await question();
      await page.evaluate(holdLimits);
      await button.click();
      await waitFor(async () => sent.count === 1 && (await ended()), 'the refusal never ended');
      await page.evaluate(settle);
      const refused = await says();
      assert.ok(refused.includes(title), `the dialog does not say what failed: ${refused}`);
      assert.ok(refused.includes(DATABASE_DOWN), `the dialog does not say why: ${refused}`);
      assert.equal(await shownOutside(), 0, 'a popup repeats what the open dialog says');

      sent.held = true;
      await button.click();
      await waitFor(() => sent.count === 2, 'the second try was never sent');
      await page.evaluate(settle);
      const whileOut = await says();
      assert.ok(whileOut.includes(DATABASE_DOWN), `the reason left at the click: ${whileOut}`);
      await page.evaluate(() => globalThis.endLimits());
      await waitFor(async () => (await says()).includes(NO_ANSWER), 'nobody hears of the silence');
      const silent = await says();
      assert.ok(!silent.includes(DATABASE_DOWN), `the reason of the try before stays: ${silent}`);
      assert.ok(!silent.includes(title), `called failed, though it may still land: ${silent}`);

      await waitFor(ended, 'the dialog stays locked after the time limit');
      await dialog.getByRole('button', { name: t('common.cancel'), exact: true }).click();
      await dialog.waitFor({ state: 'detached' });
      await question();
      const again = await says();
      assert.ok(!again.includes(NO_ANSWER), `a new opening starts with an old message: ${again}`);
    } finally {
      await context.close();
    }
  });

const SCAN = scanRow('55555555-5555-4555-8555-555555555555', '2026-10-04T20:00:00Z', false);

test('a saved scan the server still has after a delete without an answer stays in the open dialog', async () => {
  const view = mountHistory();
  const dialog = () =>
    elementsIn(view.draw()).find((element) => element.type === view.ConfirmationModal);
  const openDelete = async () => {
    elementsIn(view.draw())
      .find((element) => element.props?.entry?.scanId === SCAN.scanId && element.props.onDelete)
      .props.onDelete();
    await view.settle();
  };
  try {
    view.draw();
    await view.settle();
    view.reads.shift().resolve({ scans: [SCAN] });
    await view.settle();
    await openDelete();
    assert.deepEqual(failuresIn(dialog()), []);

    dialog().props.onConfirm();
    await view.settle();
    view.deletes.shift().reject(new DOMException('The operation timed out.', 'TimeoutError'));
    await view.settle();
    view.reads.shift().resolve({ scans: [SCAN] });
    await view.settle();
    const silence = [[undefined, 'common.errors.changeNoAnswer']];
    assert.equal(dialog().props.opened, true, 'the dialog closed over a scan that is still there');
    assert.deepEqual(failuresIn(dialog()), silence);
    assert.deepEqual(view.succeeded, [], 'a scan that is still there is reported as deleted');

    dialog().props.onConfirm();
    await view.settle();
    assert.deepEqual(failuresIn(dialog()), silence, 'the message left at the click');
    view.deletes.shift().reject(new Error('the scan is in use'));
    await view.settle();
    assert.deepEqual(failuresIn(dialog()), [
      ['management.corruption.history.deleteError', 'the scan is in use']
    ]);
    assert.deepEqual(view.notified, [], 'a popup repeats what the open dialog says');

    dialog().props.onClose();
    await view.settle();
    assert.ok(
      elementsIn(dialog()).some((element) => element.props.entry?.scanId === SCAN.scanId),
      'the scan leaves the dialog before it has faded'
    );
    await openDelete();
    assert.deepEqual(failuresIn(dialog()), [], 'the next opening starts with an old message');
  } finally {
    view.unmount();
  }
});

test('the game picker shows why "Clear all cached" failed until a later clear is done', async () => {
  const clears = [];
  const panel = await mountPanel({
    signalR: {
      session: { id: 'session-1', status: 'Active', loginAttempt: null, maxConcurrentRuns: 1 },
      hubConnection: { current: { invoke: async () => undefined } }
    },
    fetch: async (url) => ({
      ok: true,
      json: async () => (String(url).endsWith('/games') ? [{ appId: '10', name: 'Portal 2' }] : {})
    }),
    api: {
      getPrefillCachedApps: async () => [{ appId: '10' }],
      getPrefillCacheStatus: async () => ({ outdatedAppIds: [], unknownAppIds: [] }),
      clearAllPrefillCache: () => {
        const answer = deferred();
        clears.push(answer);
        return answer.promise;
      }
    }
  });
  const picker = () => panel.propsOf('GameSelectionModal');
  const openPicker = async () => {
    await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await panel.settle();
  };
  const refuse = async () => {
    const clearing = picker().onClearAllCache();
    await panel.settle();
    clears.at(-1).reject(new Error('refused'));
    await clearing;
    await panel.settle();
  };
  try {
    await openPicker();
    await refuse();
    const { title, text } = picker().clearCacheError;
    assert.deepEqual(
      { title, text },
      { title: 'prefill.errors.clearAllFromCacheFailed', text: 'refused' }
    );
    assert.deepEqual(panel.notified, [], 'a popup repeats what the open picker says');

    const clearing = picker().onClearAllCache();
    await panel.settle();
    assert.equal(picker().clearCacheError.text, 'refused', 'the message left at the click');
    clears.at(-1).resolve(undefined);
    await clearing;
    await panel.settle();
    assert.equal(picker().clearCacheError, null, 'the message outlives the clear that worked');

    await refuse();
    picker().onClose();
    await panel.settle();
    await openPicker();
    assert.equal(picker().clearCacheError, null, 'the next opening starts with an old message');
  } finally {
    panel.unmount();
  }
});
