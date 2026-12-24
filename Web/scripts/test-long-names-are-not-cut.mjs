import assert from 'node:assert/strict';
import test from 'node:test';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { answers, expandAll, openTab, pickFilter, sectionToggle } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Checks that a 64-character account name without spaces is never cut off without "..." at 320,
// 390, 1024 and 1440 px across the Users list (Signed in and Accounts), the Delete account dialog,
// Integrations (Steam, Epic and Xbox), the Lift Ban dialog, Schedules run history and Clients.
// Also checks that no page scrolls sideways and that the "you" label stays visible on the Users
// list. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is
// downloaded, against the built app.

const t = translator('en');
const LONG_NAME = 'VeryLongAccountNameWithoutBreaksRepeatedForNarrowPortraitLayouts';
const SECOND_NAME = `B${LONG_NAME.slice(1)}`;
const WIDTHS = [320, 390, 1024, 1440];
const ACCESS_RIGHTS = {
  canManage: true,
  canSignIn: true,
  canLogout: true,
  canRecover: false,
  canCancel: false,
  ownershipReason: null
};

const longNameAnswers = () => {
  const replies = { ...schedulesAnswers('dark-default'), ...answers() };
  replies['/api/accounts'][0].username = LONG_NAME;
  replies['/api/sessions'].sessions[0].username = LONG_NAME;
  replies['/api/client-groups'][0].nickname = LONG_NAME;
  replies['/api/accounts'].push({
    ...replies['/api/accounts'][0],
    id: 'account-other',
    isMainAdmin: false,
    username: SECOND_NAME
  });
  replies['/api/steam-auth/status'] = {
    mode: 'authenticated',
    isAuthenticated: true,
    username: LONG_NAME,
    ...ACCESS_RIGHTS
  };
  replies['/api/epic/game-mappings/auth-status'] = {
    isAuthenticated: true,
    ...ACCESS_RIGHTS,
    displayName: LONG_NAME,
    lastCollectionUtc: null,
    gamesDiscovered: 0
  };
  replies['/api/xbox/game-mappings/auth-status'] = {
    isAuthenticated: true,
    ...ACCESS_RIGHTS,
    displayName: LONG_NAME,
    lastCollectionUtc: null,
    gamesDiscovered: 0,
    loginInProgress: false,
    expiresAtUtc: null
  };
  replies['/api/prefill-admin/bans'] = [
    {
      id: 1,
      username: LONG_NAME,
      platform: 'Steam',
      bannedAtUtc: '2026-11-11T18:05:16Z',
      isActive: true,
      bannedBy: 'x',
      banReason: LONG_NAME
    }
  ];
  replies['/api/prefill-admin/sessions'] = {
    sessions: [],
    totalCount: 0,
    page: 1,
    pageSize: 20
  };
  replies['/api/system/schedules/history'] = {
    items: [
      {
        id: 1,
        operationId: 'o',
        serviceKey: 'cacheReconciliation',
        status: 'completed',
        trigger: 'manual',
        actorKind: 'account',
        accountId: 'account-admin',
        username: LONG_NAME,
        startedAt: '2026-12-20T10:00:00Z',
        completedAt: '2026-12-20T10:01:00Z',
        workerStarted: true
      }
    ],
    page: 1,
    pageSize: 20,
    totalCount: 1,
    totalPages: 1
  };
  return replies;
};

// Runs in the page: reports every visible text node that extends past a clipping ancestor that
// does not draw an ellipsis, skipping boxes collapsed to 1 px or less for screen readers.
const readCutText = () => {
  const document = globalThis.document;
  const cut = [];
  const walker = document.createTreeWalker(document.body, globalThis.NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    if (!node.textContent.trim()) continue;
    const holder = node.parentElement;
    if (!holder.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
    const range = document.createRange();
    range.selectNodeContents(node);
    const text = range.getBoundingClientRect();
    if (!text.width) continue;
    let right = text.right;
    for (let box = holder; box; box = box.parentElement) {
      const style = globalThis.getComputedStyle(box);
      const rect = box.getBoundingClientRect();
      if (style.overflowX !== 'visible' && rect.width <= 1) break;
      if (style.overflowX !== 'visible' && right > rect.right + 1) {
        if (style.textOverflow === 'ellipsis') {
          right = rect.right;
          continue;
        }
        cut.push(
          `${holder.tagName}.${(holder.getAttribute('class') ?? '').slice(0, 44)} ends ${right.toFixed(1)} cut at ${rect.right.toFixed(1)} by .${(box.getAttribute('class') ?? '').split(' ')[0]} [${style.overflowX}] "${node.textContent.slice(0, 30)}"`
        );
        break;
      }
      if (style.position === 'fixed') break;
    }
  }
  const doc = document.documentElement;
  return { cut, sideways: doc.scrollWidth > doc.clientWidth };
};

const management = (section, shown) => ({
  tab: 'management',
  shown,
  stored: { 'management-active-section': section }
});

const USERS_TARGET = { tab: 'users', shown: '.split-view ul.list-rows--items > li' };

const openAccounts = (page) => pickFilter(page, t, 'activeSessions.accountFilter');

const PLACES = [
  ['users', USERS_TARGET, LONG_NAME, null],
  ['accounts', USERS_TARGET, LONG_NAME, openAccounts],
  [
    'deleteAccount',
    USERS_TARGET,
    SECOND_NAME,
    async (page) => {
      await openAccounts(page);
      await page.locator('.split-view ul.list-rows--items > li > button').last().click();
      await page.evaluate(settle);
      await page
        .locator(`.split-view-detail button[aria-label="${t('common.moreActions')}"]`)
        .locator('visible=true')
        .first()
        .click({ timeout: 5000 });
      await page.evaluate(settle);
      await page
        .getByText(t('user.panes.menu.deleteAccount'), { exact: true })
        .locator('visible=true')
        .first()
        .click({ timeout: 5000 });
      await page.locator('[role="dialog"]').waitFor({ timeout: 5000 });
    }
  ],
  ['integrations', management('integrations', '[role="tab"]'), LONG_NAME, expandAll],
  [
    'liftBan',
    management('prefill-sessions', '[role="tab"]'),
    LONG_NAME,
    async (page) => {
      const button = page
        .getByRole('button', {
          name: t('management.prefillSessions.tooltips.liftBan'),
          exact: true
        })
        .first();
      if (!(await button.isVisible())) await expandAll(page);
      await button.click({ timeout: 5000 });
      await page.locator('[role="dialog"]').waitFor({ timeout: 5000 });
    }
  ],
  [
    'history',
    management('schedules', '[role="tab"]'),
    LONG_NAME,
    async (page) => {
      await sectionToggle(page, 'management.schedules.history.title').click({ timeout: 5000 });
      await page.locator('.schedule-history-actor').first().waitFor({ timeout: 5000 });
    }
  ],
  ['clients', management('clients', '.clients-split'), LONG_NAME, null]
];

test(
  'at 320, 390, 1024 and 1440 px long unbroken account names are not cut off without an ellipsis',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const problems = [];
    await withBrowser(async (browser) => {
      for (const width of WIDTHS) {
        for (const [place, where, expectedName, reach] of PLACES) {
          const opened = await openTab(browser, {
            width,
            language: 'en',
            route: server(longNameAnswers()),
            fixedClock: true,
            ...where
          });
          try {
            const { page } = opened;
            if (reach) await reach(page);
            await page.evaluate(settle);
            const label = `${width}px ${place}`;
            const seen = await page.evaluate(
              (name) =>
                globalThis.document.body.textContent.includes(name) &&
                globalThis.document.body.innerText.includes(name.slice(1, 20)),
              expectedName
            );
            if (!seen) problems.push(`${label}: long name is not shown`);
            const { cut, sideways } = await page.evaluate(readCutText);
            for (const entry of cut) problems.push(`${label}: ${entry}`);
            if (sideways) problems.push(`${label}: page scrolls sideways`);
            if (place === 'users') {
              const youShown = await page.evaluate(() => {
                const aside = globalThis.document.querySelector('.list-row__aside');
                if (!aside) return false;
                const rect = aside.getBoundingClientRect();
                return (
                  rect.width > 0 &&
                  rect.height > 0 &&
                  globalThis.document.elementFromPoint(
                    rect.x + rect.width / 2,
                    rect.y + rect.height / 2
                  ) === aside
                );
              });
              if (!youShown) problems.push(`${label}: "you" label is hidden or covered`);
            }
          } finally {
            await opened.context.close();
          }
        }
      }
    });
    assert.deepEqual(problems, [], problems.join('\n'));
  }
);
