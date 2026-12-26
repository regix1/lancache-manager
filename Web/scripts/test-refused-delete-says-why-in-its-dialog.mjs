import assert from 'node:assert/strict';
import { makeStub } from './count-dialog-harness.mjs';
import { prefillAnswers, SESSION_ID, steamHubRoute } from './prefill-page.mjs';
import { scanRow } from './removal-managers.mjs';
import { openThemePage, themeToml } from './stored-theme-files.mjs';
import {
  answerRequest,
  answers,
  GUEST_SESSION,
  managementCard,
  openClients,
  openPane,
  openTab,
  openUsers,
  shownText,
  takesPress,
  waitFor,
  withGuest
} from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// A delete that the server refuses leaves its question open, and the question itself says why, in
// front of the page and for as long as it is open. The message card of the page lies behind the
// question and leaves after some seconds. Clearing the cached files is the delete the others
// follow. Needs a build and `PLAYWRIGHT_PATH`.

const t = translator('en');
const HISTORY = '/api/cache/corruption/history';
const SCAN = '11111111-1111-4111-8111-111111111111';
const SAVED_SCANS = t('management.corruption.history.title');
const DELETE_SCAN = t('management.corruption.history.deleteSavedScan');
const DELETE_NICKNAME = t('management.sections.clients.deleteNickname');
const GUEST_FILTER = 'user.panes.list.filters.guests';
const DATASOURCE = 'default';
const DATABASE_DOWN = 'The database is unavailable';
const GAME = { appId: 730, name: 'Harbor Quest' };
const STEAM_SESSION = `/api/steam-daemon/sessions/${SESSION_ID}`;
// Longer than a message card of the page stays.
const CARD_GONE_MS = 30_000;

/** Management > Storage with the card `expanded` (its storage key) open; clicks the text `row`. */
const openCard = async (browser, expanded, row, answers = {}) => {
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'storage', [expanded]: 'true' },
    route: server({ ...makeStub(), ...answers }),
    tab: 'management',
    shown: '.management-nav-container'
  });
  await opened.page.getByText(row, { exact: true }).locator('visible=true').first().click();
  await opened.page.evaluate(settle);
  return opened;
};

const openThemesOf = (browser) =>
  openThemePage(browser, {
    harbor: themeToml('harbor', 'Harbor'),
    lagoon: themeToml('lagoon', 'Lagoon')
  });
const themeRefusal = {
  path: '/api/themes/',
  confirm: t('modals.theme.delete.confirmButton'),
  status: 500,
  stageKey: 'errors.themes.deletePermission'
};

/**
 * Each delete: the page, the way to its question, the button that deletes, and the refusal, as the
 * server words it: the start of the path, the status and the key. Without a key the server sends
 * only a sentence, here `DATABASE_DOWN`.
 */
const DELETES = {
  'the cached files': {
    open: (browser) => openCard(browser, 'management-disk-cache-expanded', DATASOURCE),
    ask: ({ page }) =>
      page.getByRole('button', { name: t('management.cache.clearCache'), exact: true }).click(),
    path: '/api/cache/datasources/',
    confirm: t('management.cache.modal.deleteDatasourceCache', { datasource: DATASOURCE }),
    status: 503,
    stageKey: 'errors.cache.mountNotAnswering',
    context: { path: '/cache' }
  },
  'the saved scan': {
    open: (browser) =>
      openCard(browser, 'management-corruption-expanded', SAVED_SCANS, {
        [HISTORY]: { scans: [scanRow(SCAN, '2026-12-07T08:00:00Z', true)] }
      }),
    ask: ({ page }) => page.getByRole('button', { name: DELETE_SCAN, exact: true }).click(),
    path: `${HISTORY}/`,
    confirm: DELETE_SCAN,
    status: 409,
    stageKey: 'errors.corruption.deleteBlockedByRemoval'
  },
  'one theme': {
    open: openThemesOf,
    ask: ({ openDelete }) => openDelete('Harbor'),
    ...themeRefusal
  },
  'all custom themes': {
    open: openThemesOf,
    ask: async ({ page }) => {
      await managementCard(page, 'management.themes.title')
        .getByRole('button', { name: t('management.actions.menuLabel'), exact: true })
        .click();
      await page.getByText(t('management.themes.deleteAllCustom'), { exact: true }).click();
    },
    ...themeRefusal
  },
  'a client nickname': {
    open: async (browser) => {
      const opened = await openClients(browser, {
        width: 1440,
        language: 'en',
        stored: { 'management-active-section': 'clients' },
        route: server(answers())
      });
      await openPane(opened.page, t, 'uitest-desk');
      return opened;
    },
    ask: async ({ page }) => {
      await page
        .locator('.split-view-detail')
        .getByRole('button', { name: t('common.moreActions'), exact: true })
        .first()
        .click();
      await page.evaluate(settle);
      await page.getByText(DELETE_NICKNAME, { exact: true }).last().click();
    },
    path: '/api/client-groups/',
    confirm: t('management.sections.clients.delete'),
    status: 500
  },
  // The server revokes a signed-in session and keeps its row.
  'a guest session': {
    open: async (browser) => {
      const opened = await openUsers(browser, {
        width: 1440,
        language: 'en',
        route: server(withGuest())
      });
      await openPane(opened.page, t, t('activeSessions.filters.guest'), GUEST_FILTER);
      return opened;
    },
    ask: ({ page }) =>
      page
        .locator('.split-view-detail')
        .getByRole('button', { name: t('activeSessions.actions.revoke'), exact: true })
        .click(),
    path: `/api/sessions/${GUEST_SESSION}/revoke`,
    confirm: t('activeSessions.revokeModal.confirm'),
    status: 500
  }
};

/**
 * Has the server refuse every change under `path` on `page`, with `reason` as its sentence and
 * `stageKey` and `context` as its key, and counts the refusals.
 */
const refuse = async (page, { path, status, stageKey, context }, reason) => {
  const refusals = { count: 0 };
  await page.route(`**${path}**`, (route) => {
    if (route.request().method() === 'GET') return route.fallback();
    refusals.count += 1;
    return route.fulfill({ status, json: { error: reason, stageKey, context } });
  });
  return refusals;
};

for (const [name, target] of Object.entries(DELETES))
  browserTest(`a refused delete of ${name} says why in its dialog`, async (browser) => {
    const { open, ask, confirm, stageKey, context: values } = target;
    const opened = await open(browser);
    const { context, page } = opened;
    const reason = stageKey === undefined ? DATABASE_DOWN : t(stageKey, values);
    const refusals = await refuse(page, target, reason);
    const dialog = page.getByRole('dialog');
    const question = async () => {
      await ask(opened);
      await dialog.waitFor();
      await page.evaluate(settle);
    };
    const said = async () => ({
      open: await dialog.isVisible(),
      saysWhy: (await dialog.evaluate(shownText)).includes(reason)
    });
    try {
      await question();
      // The page's timers run on a clock that the test can move from here on.
      await page.clock.install();
      const button = dialog.getByRole('button', { name: confirm, exact: true });
      await button.click();
      await waitFor(
        async () => refusals.count > 0 && (await button.getAttribute('aria-disabled')) !== 'true',
        'the refused delete never ended'
      );
      await page.evaluate(settle);
      assert.deepEqual(
        await said(),
        { open: true, saysWhy: true },
        `refused because "${reason}", the question reads: ${await dialog.evaluate(shownText)}`
      );
      const line = dialog.getByText(reason).first();
      await line.scrollIntoViewIfNeeded();
      assert.ok(await line.evaluate(takesPress), 'something lies over the reason');

      await page.clock.runFor(CARD_GONE_MS);
      assert.deepEqual(
        await said(),
        { open: true, saysWhy: true },
        'the reason left while the question is still open'
      );

      await dialog.getByRole('button', { name: t('common.cancel'), exact: true }).click();
      await dialog.waitFor({ state: 'detached' });
      await question();
      assert.deepEqual(
        await said(),
        { open: true, saysWhy: false },
        'the question asked again gives the reason of the delete before it'
      );
    } finally {
      await context.close();
    }
  });

// This question lies over the game picker, so the picker still covers the page when it closes.
browserTest('a refused clear of the prefill cache says why in a dialog', async (browser) => {
  const { context, page } = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'lancache-selected-service': 'steam' },
    route: steamHubRoute(
      answerRequest(
        'POST',
        `${STEAM_SESSION}/cache-status`,
        (route) =>
          route.fulfill({
            json: { upToDateAppIds: ['730'], outdatedAppIds: [], unknownAppIds: [] }
          }),
        {
          ...prefillAnswers(),
          [`${STEAM_SESSION}/games`]: [GAME],
          '/api/prefill-admin/cache': [{ appId: '730' }]
        }
      )
    ),
    tab: 'prefill',
    shown: '.prefill-log-card'
  });
  const refusals = await refuse(
    page,
    { path: '/api/prefill-admin/cache', status: 500 },
    DATABASE_DOWN
  );
  const dialogs = page.getByRole('dialog');
  const clear = { name: t('prefill.gameSelection.clearAllCached'), exact: true };
  try {
    await page.getByRole('button', { name: 'Select Apps' }).first().click();
    await dialogs.getByRole('button', clear).click();
    const question = page.getByRole('dialog', { name: t('prefill.confirm.clearDbTitle') });
    await question.waitFor();
    await page.evaluate(settle);
    await question.getByRole('button', clear).click();
    await waitFor(() => refusals.count > 0, 'the page never asked to clear the prefill cache');
    await page.evaluate(settle);
    const shown = [];
    for (const dialog of await dialogs.all()) shown.push(await dialog.evaluate(shownText));
    assert.ok(shown.length > 0, 'no dialog is open after the refusal');
    assert.ok(
      shown.some((text) => text.includes(DATABASE_DOWN)),
      `refused because "${DATABASE_DOWN}", the open dialogs read: ${shown.join('\n---\n')}`
    );
  } finally {
    await context.close();
  }
});
