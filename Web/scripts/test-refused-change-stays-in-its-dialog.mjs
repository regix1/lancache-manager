import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, failuresIn } from './component-tree.mjs';
import { cachedDetection, openCard } from './count-dialog-harness.mjs';
import {
  adminAnswers,
  cachedCorruptionScan,
  iso,
  runningEvent,
  schedulesAnswers
} from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { prefillSessionAnswers } from './prefill-page.mjs';
import { countsRow, mountHistory, scanRow } from './removal-managers.mjs';
import {
  answers,
  GUEST_SESSION,
  managementCard,
  openPane,
  openTab,
  openUsers,
  readBy,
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

/**
 * The Users page with one guest signed in and the pane `title` open, behind `filter` if given, over
 * the answers `stub`.
 */
const openUsersPane =
  (title, filter, stub = withGuest()) =>
  async (browser) => {
    const opened = await openUsers(browser, {
      width: 1440,
      language: 'en',
      route: server(stub)
    });
    await openPane(opened.page, t, title, filter);
    return opened;
  };

/**
 * Picks the item `item`, its words filled with `values`, in the menu that the button `button` opens
 * in the part `within(page)` of the page.
 */
const fromMenu =
  (within, button) =>
  (item, values) =>
  async ({ page }) => {
    await within(page)
      .getByRole('button', { name: t(button), exact: true })
      .first()
      .click();
    await page.evaluate(settle);
    await page.getByText(english(item, values), { exact: true }).last().click();
  };

const fromPaneMenu = fromMenu((page) => page.locator('.split-view-detail'), 'common.moreActions');

/** `fromMenu` for the menu of the Management card titled `card`. */
const fromCardMenu = (card, item, values) =>
  fromMenu((page) => managementCard(page, card), 'management.actions.menuLabel')(item, values);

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
          createdAt: iso(-600),
          expiresAt: iso(3600),
          authState: 'Authenticated',
          loginAttempt: 0
        }
      ],
      '/api/prefill-admin/bans': [{ ...BAN, bannedAtUtc: iso(-3600) }]
    }),
    tab: 'management',
    shown: `text="${BAN.username}"`
  });

/** Presses the button `key` of the page, its words filled with `values`. */
const press =
  (key, values) =>
  ({ page }) =>
    page.getByRole('button', { name: english(key, values), exact: true }).click();

/** Management > Storage with twelve flagged Steam files in the Corruption card, Steam picked. */
const openCorruption = async (browser) => {
  const opened = await openCard(browser, 'management-corruption-expanded', null, {
    '/api/cache/corruption/cached': cachedCorruptionScan(12)
  });
  await managementCard(opened.page, 'management.corruption.title')
    .getByRole('checkbox', {
      name: t('management.batchSelect.selectItem', { name: 'Steam' }),
      exact: true
    })
    .click();
  return opened;
};

/** Management > Storage with one evicted game and one download record without a known game. */
const openEviction = (browser) =>
  openCard(browser, 'management-evicted-data-expanded-v2', null, {
    '/api/stats/eviction': { evictedDataMode: 'show', evictionScanNotifications: true },
    '/api/games/detect/cached': {
      ...cachedDetection,
      games: cachedDetection.games.map((game, index) => ({ ...game, is_evicted: index === 0 }))
    },
    '/api/stats/eviction/orphans': {
      groups: [
        {
          key: 'steam|harbor',
          service: 'steam',
          gameName: 'Harbor Quest',
          downloadCount: 1,
          totalBytes: 5000,
          lastSeenUtc: iso(-3600),
          downloadIds: [1]
        }
      ]
    }
  });

/** Management > Schedules with one prefill schedule for each service, over `answers` too. */
const openSchedules = (browser, answers = {}) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'schedules' },
    route: server({ ...schedulesAnswers('dark-default'), ...answers }),
    tab: 'management',
    shown: '.scheduled-prefill-schedule-table__cell--container'
  });

const GUEST_ACCESS = t('activeSessions.access.title');
const SESSIONS = 'management.prefillSessions';
const RECORDS = 'management.sections.data';
const CORRUPTION = 'management.corruption';
const PREFILL = 'management.schedules.services.scheduledPrefill.config';
const ACCOUNT = { id: 'account-desk', username: 'harbor-desk', role: 'user', isMainAdmin: false };
const COMPANY = {
  id: 'company',
  kind: 'oidc',
  displayName: 'Harbor sign-in',
  environmentFields: []
};

/**
 * Each dialog: the page, the way to it, its button, its request and the title of its failure, with
 * the `values` that button and title name. `over` is its own title when it lies over another dialog.
 */
const DIALOGS = {
  'clearing the cache': {
    open: (browser) => openCard(browser, 'management-disk-cache-expanded', 'default'),
    ask: press('management.cache.clearCache'),
    path: '/api/cache/datasources/default',
    confirm: 'management.cache.modal.deleteDatasourceCache',
    title: 'management.cache.errors.startCacheClearing',
    values: { datasource: 'default' }
  },
  'removing the flagged files of one service': {
    open: openCorruption,
    ask: press(`${CORRUPTION}.removeSuspect`),
    path: '/api/cache/services/steam/corruption?*',
    confirm: `${CORRUPTION}.modal.removeSuspects`,
    title: `${CORRUPTION}.errors.removeCorrupted`,
    values: { service: 'Steam' }
  },
  'removing the flagged files of the picked services': {
    open: openCorruption,
    ask: fromCardMenu(`${CORRUPTION}.title`, `${CORRUPTION}.removeSelectedSuspects`),
    path: '/api/cache/corruption?*',
    confirm: `${CORRUPTION}.modal.removeSelectedRepeatedMissConfirm`,
    title: `${CORRUPTION}.errors.removeAllCorrupted`,
    values: { count: 1 }
  },
  'removing every flagged file': {
    open: openCorruption,
    ask: fromCardMenu(`${CORRUPTION}.title`, `${CORRUPTION}.removeAllSuspects`),
    path: '/api/cache/corruption?*',
    confirm: `${CORRUPTION}.modal.removeAllRepeatedMissConfirm`,
    title: `${CORRUPTION}.errors.removeAllCorrupted`
  },
  'removing the log entries of a service': {
    open: (browser) =>
      openCard(browser, 'management-log-removal-expanded', 'default', {
        '/api/logs/service-counts/by-datasource': [
          { ...countsRow(false), datasource: 'default', logsPath: '/logs' }
        ]
      }),
    ask: press('management.logRemoval.buttons.clear'),
    path: '/api/logs/datasources/default/services/steam',
    confirm: 'management.logRemoval.buttons.removeLogs',
    title: 'management.logRemoval.errors.removeServiceFailed',
    values: { service: 'Steam' }
  },
  'saving that evicted downloads are removed': {
    open: openEviction,
    ask: async ({ page }) => {
      const card = managementCard(page, `${RECORDS}.evictionSettingsHeading`);
      await card.locator('input[value="remove"]').click();
      await card
        .getByRole('button', { name: t('management.sections.clients.saveChanges'), exact: true })
        .click();
    },
    path: '/api/stats/eviction',
    confirm: `${RECORDS}.evictionRemoveConfirmButton`,
    title: `${RECORDS}.evictionSaveError`
  },
  'removing every evicted item': {
    open: openEviction,
    ask: fromCardMenu(`${RECORDS}.evictedCacheData`, `${RECORDS}.evictionRemoveAll`),
    path: '/api/cache/evicted',
    confirm: `${RECORDS}.evictionRemoveAll`,
    title: `${RECORDS}.removeAllEvictedFailed`
  },
  'removing the records without a known game': {
    open: async (browser) => {
      const opened = await openEviction(browser);
      const records = managementCard(opened.page, `${RECORDS}.orphanedDownloadsHeading`);
      await records.getByText(t(`${RECORDS}.orphanedDownloadsHeading`), { exact: true }).click();
      await records.getByText(t('management.batchSelect.selectAll'), { exact: true }).click();
      return opened;
    },
    ask: press(`${RECORDS}.orphanedDownloadsRemoveSelected`, { count: 1 }),
    path: '/api/stats/eviction/orphans/remove',
    confirm: `${RECORDS}.orphanedDownloadsRemoveSelected`,
    title: `${RECORDS}.orphanedDownloadsRemoveFailed`,
    values: { count: 1 }
  },
  'clearing a table': {
    open: async (browser) => {
      const heading = t(`${RECORDS}.databaseManagement`);
      const opened = await openTab(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'data' },
        route: server(adminAnswers),
        tab: 'management',
        shown: `text=${heading}`
      });
      await opened.page.getByRole('button', { name: heading }).first().click();
      await opened.page.locator('.db-table-item input').last().click();
      return opened;
    },
    ask: press(`${RECORDS}.clearSelected`),
    path: '/api/database/tables',
    confirm: `${RECORDS}.clearTables`,
    title: 'management.database.errors.failedToClear',
    values: { count: 1 }
  },
  'running every schedule': {
    open: openSchedules,
    ask: press('management.schedules.runAll'),
    path: '/api/system/schedules/run-all',
    confirm: 'management.schedules.runAllConfirmButton',
    title: 'management.schedules.runAllFailed'
  },
  'resetting every schedule': {
    open: openSchedules,
    ask: press('management.schedules.resetToDefaults'),
    path: '/api/system/schedules/reset',
    confirm: 'management.schedules.resetConfirmButton',
    title: 'management.schedules.resetFailed'
  },
  'deleting a prefill schedule': {
    open: openSchedules,
    ask: fromMenu(
      (page) =>
        page.locator('.scheduled-prefill-schedule-table__row', { hasText: 'Steam nightly' }),
      'common.moreActions'
    )(`${PREFILL}.records.delete`),
    path: '/schedules/Steam-1',
    confirm: `${PREFILL}.records.delete`,
    title: `${PREFILL}.deleteFailed`
  },
  'deleting an event': {
    open: async (browser) => {
      const opened = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server({ ...answers(), '/api/events': [runningEvent], '/api/events/active': [] }),
        tab: 'events',
        shown: '.calendar-controls'
      });
      await opened.page.locator('.event-active-chip').click();
      await opened.page.getByRole('dialog').waitFor();
      return opened;
    },
    ask: press('events.modal.actions.delete'),
    path: `/api/events/${runningEvent.id}`,
    over: 'events.modal.deleteTitle',
    confirm: 'events.modal.actions.delete',
    title: 'events.modal.errors.deleteFailed'
  },
  'deleting an account': {
    open: openUsersPane(ACCOUNT.username, 'activeSessions.accountFilter', {
      ...withGuest(),
      '/api/accounts': [
        ...answers()['/api/accounts'],
        { ...ACCOUNT, isDisabled: false, createdAtUtc: iso(-86400), lastLoginAtUtc: null }
      ]
    }),
    ask: fromPaneMenu('user.panes.menu.deleteAccount'),
    path: `/api/accounts/${ACCOUNT.id}`,
    confirm: 'common.delete',
    title: 'user.accounts.errors.delete'
  },
  'removing a sign-in service': {
    open: openUsersPane(
      t('user.panes.list.signIn'),
      undefined,
      readBy(withGuest(), { loginServices: [COMPANY] })
    ),
    ask: async (opened) => {
      await press('accessSetup.remove')(opened);
      await opened.page.getByRole('dialog').locator('input').fill('key');
    },
    path: `/api/auth/login-services/${COMPANY.id}`,
    confirm: 'accessSetup.remove',
    title: 'accessSetup.removeFailed'
  },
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
    ask: fromCardMenu(`${SESSIONS}.liveSessions`, `${SESSIONS}.endAll`, { count: 1 }),
    path: '/api/prefill-admin/sessions/terminate-all',
    confirm: `${SESSIONS}.modals.terminateAll.confirm`,
    title: `${SESSIONS}.errors.terminateAll`
  },
  'lifting a ban': {
    open: openPrefillSessions,
    ask: press(`${SESSIONS}.tooltips.liftBan`),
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

for (const [name, target] of Object.entries(DIALOGS))
  browserTest(`${name}: the dialog says why it failed`, async (browser) => {
    const { open, ask, path, over, values } = target;
    const opened = await open(browser);
    const { context, page } = opened;
    const title = english(target.title, values);
    const dialog = page.getByRole('dialog', over && { name: t(over) });
    const button = dialog.getByRole('button', {
      name: english(target.confirm, values),
      exact: true
    });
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

browserTest('the shared prefill settings say why each of their changes failed', async (browser) => {
  const validity = '/api/system/prefill/persistent/validity';
  const { context, page } = await openSchedules(browser, { [validity]: { days: 90 } });
  const settings = page.getByRole('dialog', { name: t(`${PREFILL}.settings.title`) });
  const count = async (words) => (await settings.evaluate(shownText)).split(words).length - 1;
  const save = async () => {
    await settings
      .getByRole('button', { name: t(`${PREFILL}.settings.save`), exact: true })
      .click();
    await page
      .getByRole('dialog', { name: t(`${PREFILL}.settings.clearLogins.confirmTitle`) })
      .getByRole('button', { name: t(`${PREFILL}.settings.clearLogins.confirmButton`) })
      .click();
  };
  let held = false;
  for (const path of [
    validity,
    '/api/system/schedules/scheduledPrefill/settings',
    '/api/system/prefill/persistent/clear-logins'
  ])
    await page.route(`**${path}`, (route) => {
      if (route.request().method() === 'GET') return route.fallback();
      return held ? undefined : route.fulfill({ status: 500, json: { error: DATABASE_DOWN } });
    });
  try {
    await fromMenu(
      () => page.locator('.scheduled-prefill-card-summary'),
      'management.actions.menuLabel'
    )(`${PREFILL}.actions.sharedSettings`)({ page });
    await settings.getByLabel(t(`${PREFILL}.settings.persistentValidityLabel`)).fill('45');
    await settings
      .getByText(t(`${PREFILL}.settings.persistenceMode.fullPersistence`), { exact: true })
      .click();
    await settings.getByText(t(`${PREFILL}.fields.toggleOn`), { exact: true }).click();
    await page.evaluate(holdLimits);
    const saveFailed = t(`${PREFILL}.settings.saveError`, { error: '' });
    const clearFailed = t(`${PREFILL}.settings.clearLogins.failed`, { error: '' });
    await save();
    await waitFor(
      async () =>
        (await count(saveFailed + DATABASE_DOWN)) === 2 &&
        (await count(clearFailed + DATABASE_DOWN)) === 1,
      'the dialog does not say what failed and why'
    );

    held = true;
    await save();
    await waitFor(async () => {
      await page.evaluate(() => globalThis.endLimits());
      return (await count(NO_ANSWER)) === 3;
    }, 'nobody hears of the silence');
    assert.equal(await count(DATABASE_DOWN), 0, 'the reason of the try before stays');
    assert.equal(
      (await count(saveFailed)) + (await count(clearFailed)),
      0,
      `called failed, though it may still land: ${await settings.evaluate(shownText)}`
    );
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
