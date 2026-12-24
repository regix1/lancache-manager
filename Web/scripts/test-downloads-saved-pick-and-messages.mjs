import assert from 'node:assert/strict';
import test from 'node:test';
import {
  DESK_IP,
  guestServer,
  openDownloads,
  SESSION_ADDRESSES,
  sessionGroupRoute,
  shows,
  switchPush
} from './downloads-page.mjs';
import { dashboardBatch } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { openTab, pickOption, waitFor } from './tab-page.mjs';
import { settle, translator, withBrowser } from './transpile-module.mjs';

// The Downloads page in the built app (run `npm run build` first): a client group picked before the
// nicknames were hidden stays saved whatever else the guest uses, the retro table calls itself empty
// only after an answer, the card drawer says why its sessions could not be read and offers Retry, and
// a display preset is marked only while every option matches it. Runs only with PLAYWRIGHT_PATH set
// to a playwright-core install whose Chromium is downloaded.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');

const SAVED_PICK = 'group-1';
const PANEL = '#downloads-settings-panel';
const PRESET_NAMES = ['pretty', 'minimal', 'showAll', 'default'].map((key) =>
  t(`downloads.tab.presets.${key}`)
);
const VIEW_NAMES = ['compact', 'card', 'normal', 'retro'].map((key) =>
  t(`downloads.tab.view.${key}`)
);

const storedPick = (page) =>
  page.evaluate(() => globalThis.localStorage.getItem('lancache_downloads_client'));

const openPanel = async (page) => {
  await page
    .getByRole('button', { name: t('common.moreActions'), exact: true })
    .locator('visible=true')
    .click();
  await page.getByText(t('downloads.tab.tooltips.settings'), { exact: true }).click();
  await page.locator(`${PANEL}.is-open`).waitFor();
  await page.evaluate(settle);
};

const radio = (scope, name) =>
  scope.getByRole('radio', { name, exact: true }).locator('visible=true');

/** The labels of the settings panel's checkboxes, as drawn now. */
const checkboxLabels = (page) => page.locator(`${PANEL} label:visible`).allInnerTexts();

const toggle = (page, label) =>
  page.locator(PANEL).getByLabel(label, { exact: true }).locator('visible=true').click();

/** The names of the choices that `scope` draws, without the disabled ones. */
const choiceNames = (scope) =>
  scope
    .locator('[role="radio"]:not([disabled]):visible')
    .evaluateAll((buttons) =>
      buttons.map((button) => button.getAttribute('aria-label') ?? button.textContent.trim())
    );

/**
 * Every control the toolbar card draws in the view named `view`, except the client picker itself,
 * as [name, use()]: the search field, the dropdowns, the toolbar's choices, and the settings
 * panel's presets, choices and checkboxes. Expects the settings panel open.
 */
const controlsOf = async (page, view) => {
  const main = page.locator(`main div:has(> ${PANEL})`);
  const search = main.getByPlaceholder(t('downloads.tab.searchPlaceholder'));
  const dropdowns = main.locator('[role="combobox"]:visible');
  const dropdownTexts = await dropdowns.allInnerTexts();
  const clientPicker = dropdownTexts.findIndex((text) =>
    text.includes(t('downloads.tab.filters.allClients'))
  );
  assert.notEqual(clientPicker, -1, `no client picker among ${dropdownTexts.join(', ')}`);
  return [
    ['search field', () => search.fill('portal')],
    [
      'search clear button',
      async () => {
        await search.fill('portal');
        await main.getByRole('button', { name: t('common.clearSearch') }).click();
      }
    ],
    ...dropdownTexts
      .map((text, index) => [
        `dropdown ${text.trim()}`,
        async () => {
          await dropdowns.nth(index).click();
          await page.locator('.ed-dropdown [role="option"][aria-selected="false"]').first().click();
        }
      ])
      .filter((_, index) => index !== clientPicker),
    ...(await checkboxLabels(page)).map((label) => [
      `checkbox ${label}`,
      () => toggle(page, label)
    ]),
    // Another view draws other controls, so its choice is followed by the way back.
    ...(await choiceNames(main)).map((name) => [
      `choice ${name}`,
      async () => {
        await radio(main, name).click();
        if (VIEW_NAMES.includes(name)) await radio(main, view).click();
      }
    ])
  ];
};

test(
  'a client group saved before the nicknames were hidden survives every other Downloads control',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      const openHidden = async (view, width) => {
        const state = guestServer(false);
        state.batch = {
          ...dashboardBatch(),
          serviceOptions: [{ service: 'steam', count: 1 }],
          clientOptions: [DESK_IP]
        };
        const opened = await openDownloads(browser, state, {
          width,
          stored: {
            lancache_downloads_view_mode: view,
            lancache_downloads_client: SAVED_PICK,
            downloads_banner_only: 'false'
          }
        });
        await opened.hub.handshakesReach(1);
        return { ...opened, state };
      };

      // The sort changes while the nicknames are hidden, then they come back.
      {
        const { context, page, hub, state } = await openHidden('normal', 1440);
        try {
          await pickOption(
            page,
            page.locator('main [role="combobox"]:visible', {
              hasText: t('downloads.tab.sort.recent')
            }),
            t('downloads.tab.sort.oldest')
          );
          assert.ok(!state.clientsAsked.includes(DESK_IP), 'the group filter is off while hidden');
          state.nicknames = true;
          hub.send('DefaultGuestPreferencesChanged', switchPush(true));
          await waitFor(
            () => state.clientsAsked.includes(DESK_IP),
            'sort: the saved group filter did not come back with the nicknames'
          ).catch((error) => issues.push(error.message));
        } finally {
          await context.close();
        }
      }

      // A view draws some controls of its own beside the ones every view shares, and a phone draws
      // its own dropdowns and choices beside the same checkboxes. The pages share the controls out,
      // so each control is used once.
      const used = new Set();
      const useControls = async ([view, width]) => {
        const viewName = t(`downloads.tab.view.${view}`);
        let opened = await openHidden(view, width);
        try {
          await openPanel(opened.page);
          const names = (await controlsOf(opened.page, viewName)).map(([name]) => name);
          assert.ok(names.length > 10, `${view} at ${width} px draws only ${names.join(', ')}`);
          for (const name of names) {
            const control = name.startsWith('checkbox') ? name : `${name} at ${width} px`;
            if (used.has(control)) continue;
            used.add(control);
            const controls = new Map(await controlsOf(opened.page, viewName));
            const use = controls.get(name);
            // A dropdown shows its new pick and a choice can hide other controls: those controls
            // are used on a page opened again.
            if (!use) {
              await opened.context.close();
              opened = await openHidden(view, width);
              await openPanel(opened.page);
              await new Map(await controlsOf(opened.page, viewName)).get(name)();
            } else {
              await use();
            }
            await opened.page.evaluate(settle);
            const pick = await storedPick(opened.page);
            if (pick === SAVED_PICK) continue;
            issues.push(`${view} at ${width} px, ${name}: the saved client became ${pick}`);
            await opened.context.close();
            opened = await openHidden(view, width);
            await openPanel(opened.page);
          }
        } finally {
          await opened.context.close();
        }
      };
      await Promise.all(
        [
          ['compact', 1440],
          ['card', 1440],
          ['normal', 1440],
          ['retro', 1440],
          ['compact', 390]
        ].map(useControls)
      );
      assert.deepEqual(issues.sort(), []);
    })
);

const SESSIONS_FAILED = 'session read failed';

/**
 * Opens the card view on one group of sessions and clicks its card. Each read of the sessions waits
 * in `reads` until the test calls it with whether it fails.
 */
const openCardDrawer = async (browser) => {
  const reads = [];
  const baseRoute = sessionGroupRoute();
  const route = async (reqRoute) => {
    if (new URL(reqRoute.request().url()).pathname !== '/api/downloads/by-ids') {
      await baseRoute(reqRoute);
      return;
    }
    const answer = deferred();
    reads.push(answer.resolve);
    if (await answer.promise) {
      await reqRoute.fulfill({ status: 500, json: { error: SESSIONS_FAILED } });
      return;
    }
    await baseRoute(reqRoute);
  };
  const { context, page, hub } = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { lancache_time_range: 'live', lancache_downloads_view_mode: 'card' },
    route,
    tab: 'downloads',
    shown: '.card-grid-item'
  });
  await page.locator('.card-grid-item').first().click();
  const drawer = page.locator('.drawer-content');
  const loading = drawer.getByText(t('common.loading'), { exact: true });
  await loading.waitFor({ state: 'visible' });
  await waitFor(() => reads.length === 1, 'opening the card did not read its sessions');
  // The newest session, which the row already carries, came from the other address.
  const sessions = drawer.getByText(SESSION_ADDRESSES[0], { exact: true }).first();
  return { context, page, hub, reads, drawer, loading, sessions };
};

/** Whether `locator` reaches `state` within five seconds. */
const reaches = (locator, state) =>
  locator.waitFor({ state, timeout: 5000 }).then(
    () => true,
    () => false
  );

test(
  'the card drawer shows why its sessions could not be read, and Retry reads them again',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page, reads, drawer, loading, sessions } = await openCardDrawer(browser);
      try {
        reads[0](true);
        assert.ok(
          await reaches(loading, 'hidden'),
          'the drawer still says Loading after the read of its sessions failed'
        );
        await page.evaluate(settle);
        assert.ok(await drawer.isVisible(), 'the drawer closed when the read failed');
        assert.ok(
          await reaches(drawer.getByText(SESSIONS_FAILED), 'visible'),
          'the drawer does not say why its sessions could not be read'
        );

        await drawer.getByRole('button', { name: t('common.retry'), exact: true }).click();
        await waitFor(() => reads.length === 2, 'Retry did not read the sessions again');
        assert.ok(await drawer.isVisible(), 'the drawer closed on Retry');
        reads[1](false);
        assert.ok(await reaches(sessions, 'visible'), 'the sessions do not show after Retry');
        assert.ok(
          await reaches(drawer.getByText(SESSIONS_FAILED), 'hidden'),
          'the failure stays beside the sessions that were read'
        );
      } finally {
        for (const answer of reads) answer(false);
        await context.close();
      }
    })
);

test(
  'the card drawer keeps its sessions readable when a background refresh of them fails',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const { context, page, hub, reads, drawer, loading, sessions } =
        await openCardDrawer(browser);
      try {
        await hub.handshakesReach(1);
        reads[0](false);
        assert.ok(await reaches(sessions, 'visible'), 'the drawer draws the sessions it read');

        hub.send('DownloadHistoryChanged', {});
        await waitFor(() => reads.length === 2, 'the refresh did not read the sessions again');
        const failed = page.waitForResponse(
          (response) => response.url().includes('/api/downloads/by-ids') && !response.ok()
        );
        reads[1](true);
        await failed;
        await page.evaluate(settle);
        assert.ok(await drawer.isVisible(), 'the drawer closed when the refresh failed');
        assert.ok(await sessions.isVisible(), 'the sessions went away when the refresh failed');
        assert.equal(await loading.count(), 0, 'the drawer says Loading after the refresh failed');
      } finally {
        for (const answer of reads) answer(false);
        await context.close();
      }
    })
);

test(
  'the retro table says No matches at no time while a saved group filter comes back',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const state = guestServer(false);
      const noMatches = t('ui.dropdown.noMatches');
      const issues = [];
      const { context, page, hub } = await openDownloads(browser, state, {
        stored: { lancache_downloads_client: SAVED_PICK }
      });
      const readEmptyText = async (moment) => {
        await page.evaluate(settle);
        const drawn = page.getByText(noMatches, { exact: true }).locator('visible=true');
        if ((await drawn.count()) > 0) {
          issues.push(`the table says "${noMatches}" while ${moment}`);
        }
      };
      try {
        await hub.handshakesReach(1);
        assert.ok(await shows(page, 'Portal 2', 'visible'), 'the table draws its row');

        state.holdGroups = true;
        state.holdRows = true;
        state.nicknames = true;
        hub.send('DefaultGuestPreferencesChanged', switchPush(true));
        await waitFor(() => state.held.length > 0, 'the nicknames were not read again');
        await readEmptyText('the nicknames are being read');

        state.releaseGroups();
        await waitFor(() => state.heldRows.length > 0, 'the rows of the group were not read');
        await readEmptyText('the rows are being read');

        state.releaseRows();
        assert.ok(await shows(page, 'Portal 2', 'visible'), 'the table draws the row of the group');
        assert.deepEqual(issues, []);
      } finally {
        state.releaseGroups();
        state.releaseRows();
        await context.close();
      }
    })
);

test(
  'a display preset loses its mark when any option of the settings panel changes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const kept = [];
      for (const view of ['compact', 'card', 'normal', 'retro']) {
        const { context, page } = await openDownloads(browser, guestServer(true), {
          stored: { lancache_downloads_view_mode: view }
        });
        try {
          await openPanel(page);
          const panel = page.locator(PANEL);
          for (const preset of PRESET_NAMES) {
            await radio(panel, preset).click();
            const labels = await checkboxLabels(page);
            assert.ok(labels.length > 0, `${view}, ${preset}: the panel draws no checkbox`);
            for (const label of labels) {
              await radio(panel, preset).click();
              assert.equal(
                await radio(panel, preset).getAttribute('aria-checked'),
                'true',
                `${view}: picking ${preset} marks it`
              );
              await toggle(page, label);
              if ((await radio(panel, preset).getAttribute('aria-checked')) === 'true') {
                kept.push(`${view}: ${preset} stays marked after "${label}" changed`);
              }
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(kept, []);
    })
);
