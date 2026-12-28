import assert from 'node:assert/strict';
import { checkContrast, contrastRatio, MIN_CONTRAST, readContrasts, rgbOf } from './contrast.mjs';
import { makeStub } from './count-dialog-harness.mjs';
import { measureHover, rgbText } from './hover-look.mjs';
import {
  buildBatch,
  downloadsRoute,
  eventRow,
  idleSpeeds,
  openActiveDownloads,
  openCustomDialog,
  openPrefillDialog,
  schedulesAnswers,
  snapshot,
  themeAnswers
} from './live-refetch-harness.mjs';
import { LIVE, memoryStats } from './loading-pieces-harness.mjs';
import { answers, expandAll, listRow, managementCard, openTab, savedScan } from './tab-page.mjs';
import {
  browserTest,
  builtAppOrigin,
  operationRunRow,
  server,
  settle,
  translator
} from './transpile-module.mjs';

/**
 * Less important texts of the built app that a person still has to read: explanations, hints, a
 * folder path, status/accent badges, active switches, menu labels, and a small button. Each stands
 * out from its ground by 4.5 to 1 or more in all three built-in themes. And a removed game says so
 * on the Dashboard's short list. Needs a build and `PLAYWRIGHT_PATH`.
 */

const t = translator('en');
const THEMES = ['dark-default', 'light-default', 'graphite'];
const PREFILL = 'management.schedules.services.scheduledPrefill.config';

const management = (section, stored = {}) => ({
  stored: { 'management-active-section': section, ...stored },
  tab: 'management',
  shown: '.management-nav-container'
});

const scheduleRoute = (theme, change = {}) => {
  const stub = schedulesAnswers(theme);
  Object.assign(stub['/api/system/schedules/scheduledPrefill/config'].steam.schedules[0], change);
  return server(stub);
};

const LAYOUTS = { default: 'bare_metal', lan2: 'monolithic' };
const storageStub = () => {
  const stub = makeStub();
  const [first] = stub['/api/system/config'].dataSources;
  const names = Object.keys(LAYOUTS);
  return {
    '/api/system/config': {
      ...stub['/api/system/config'],
      dataSources: names.map((name) => ({
        ...first,
        name,
        cachePath: `/cache/${name}`,
        logsPath: `/logs/${name}`,
        layout: LAYOUTS[name]
      }))
    },
    '/api/games/detect/cached': {
      ...stub['/api/games/detect/cached'],
      games: stub['/api/games/detect/cached'].games.map((game) => ({ ...game, datasources: names }))
    },
    '/api/system/schedules': [],
    '/api/cache/size': savedScan,
    '/api/logs/service-counts/by-datasource': names.map((name) => ({
      datasource: name,
      logsPath: `/logs/${name}`,
      logsWritable: true,
      logsDiskFull: false,
      enabled: true,
      layout: LAYOUTS[name],
      countFailed: false,
      countQueued: false,
      unreadableLogs: [],
      serviceCounts: { steam: 1200, epicgames: 340 }
    }))
  };
};

const CUSTOM_THEME_TOML =
  '[meta]\nname = "Harbor"\nid = "harbor"\nversion = "1.0.0"\nauthor = "admin"\ndescription = "A copy"\nisDark = true\nbasedOn = "Dark"\n\n[colors]\nprimaryColor = "#3b82f6"\nbgPrimary = "#101018"\ntextPrimary = "#f0f0f0"\nbgSecondary = "#181824"\n';

const nineEvents = Array.from({ length: 9 }, (_, index) =>
  eventRow(
    index + 1,
    `Event ${index + 1}`,
    `2026-12-${String(index + 1).padStart(2, '0')}T10:00:00Z`,
    `2026-12-${String(index + 1).padStart(2, '0')}T14:00:00Z`
  )
);

/** Each place: how it is opened in `theme`, what brings its texts on the screen, and the texts. */
const PLACES = {
  'the GitHub menu': {
    target: { stored: LIVE, tab: 'dashboard', shown: '.rdl-row' },
    stub: { '/api/dashboard/batch': buildBatch() },
    open: (page) =>
      page
        .getByRole('button', { name: t('nav.githubProjects.ariaLabel'), exact: true })
        .filter({ visible: true })
        .first()
        .click(),
    texts:
      '.github-section-hint, .github-section-label.dependency, .github-profile-link, .github-repo-description'
  },
  'the memory page': {
    target: { stored: LIVE, tab: 'dashboard', shown: 'body' },
    stub: { '/api/memory': memoryStats },
    open: (page) => page.goto(`${builtAppOrigin}/memory`),
    texts: '.text-xs.mt-1.text-themed-muted'
  },
  'the database tables': {
    target: management('data'),
    stub: {},
    open: (page) => expandAll(page),
    texts: '.db-table-destinations-label'
  },
  'the path of a closed data source': {
    target: management('storage', { 'management-disk-cache-expanded': 'true' }),
    stub: {
      '/api/system/config': makeStub()['/api/system/config'],
      '/api/cache/size': savedScan
    },
    texts: 'main code.truncate'
  },
  'the sign-in state in Management settings': {
    target: management('settings'),
    stub: {},
    open: (page) => expandAll(page),
    texts: '.alert p.text-xs.mt-1'
  },
  'the same card while sign-in is switched off': {
    target: management('settings'),
    stub: {
      '/api/auth/status': { ...answers()['/api/auth/status'], authenticationEnabled: false }
    },
    open: (page) => expandAll(page),
    texts: '.alert p.text-xs.mt-1'
  },
  'the group titles of the Schedules actions menu': {
    target: {
      stored: { 'management-active-section': 'schedules' },
      tab: 'management',
      shown: '.scheduled-prefill-schedule-table__cell--interval'
    },
    route: (theme) => scheduleRoute(theme),
    open: async (page) => {
      await page
        .locator(
          '.scheduled-prefill-card-summary__add ~ * button, .scheduled-prefill-card-summary button'
        )
        .filter({ hasText: t('management.actions.menuLabel') })
        .last()
        .click();
      await page.evaluate(settle);
    },
    texts: '.action-menu-group__label'
  },
  'the enabled switch on Users Guest access': {
    target: { tab: 'users', shown: '.split-view ul.list-rows--items > li' },
    stub: {
      '/api/system/default-guest-preferences': {
        ...answers()['/api/system/default-guest-preferences'],
        allowedTimeFormats: ['server-24h']
      }
    },
    open: async (page) => {
      await listRow(page, t('activeSessions.access.title')).click();
      await page.evaluate(settle);
    },
    scope: (page) =>
      page
        .locator('.split-view-detail button.rounded-full span.shadow-sm', {
          hasText: t('common.on')
        })
        .filter({ visible: true })
        .first(),
    boxless: true
  },
  'the choice descriptions of a multi-select menu': {
    target: { tab: 'users', shown: '.split-view ul.list-rows--items > li' },
    stub: {
      '/api/system/default-guest-preferences': {
        ...answers()['/api/system/default-guest-preferences'],
        allowedTimeFormats: ['server-24h']
      }
    },
    open: async (page) => {
      await listRow(page, t('activeSessions.access.title')).click();
      await page.evaluate(settle);
      const formats = page.locator('.split-view-detail .msd-trigger').first();
      await formats.evaluate((element) => element.scrollIntoView({ block: 'center' }));
      await page.evaluate(settle);
      await formats.click();
      await page.evaluate(settle);
    },
    texts: '.msd-option:not(.msd-option-selected) .msd-option-desc'
  },
  'the switches in the schedule editor': {
    target: {
      stored: { 'management-active-section': 'schedules' },
      tab: 'management',
      shown: '.scheduled-prefill-schedule-table__cell--interval'
    },
    route: (theme) => scheduleRoute(theme, { force: true, selectedAppIds: ['730'] }),
    open: async (page) => {
      const dialog = await openPrefillDialog(page, t);
      const orange = dialog
        .locator('button.rounded-full', { hasText: t(`${PREFILL}.fields.toggleOn`) })
        .last();
      await orange.scrollIntoViewIfNeeded();
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('[role="dialog"] button.rounded-full span.shadow-sm'),
    boxless: true
  },
  'the empty search text of a dropdown': {
    target: {
      stored: { 'management-active-section': 'schedules' },
      tab: 'management',
      shown: '.scheduled-prefill-schedule-table__cell--interval'
    },
    route: (theme) => scheduleRoute(theme),
    open: async (page) => {
      const dialog = await openPrefillDialog(page, t);
      const custom = await openCustomDialog(
        page,
        dialog.locator('.schedule-interval-picker .ed-trigger'),
        t('management.schedules.customSchedule.optionLabel')
      );
      await custom.locator('.ed-trigger').first().click();
      await page.evaluate(settle);
      await page.keyboard.type('zzzz');
      await page
        .locator('[role="listbox"]')
        .getByText(t('ui.dropdown.noMatches'), { exact: true })
        .waitFor();
      await page.evaluate(settle);
    },
    scope: (page) =>
      page.locator('[role="listbox"]').getByText(t('ui.dropdown.noMatches'), { exact: true })
  },
  'the empty search text of a multi-select menu': {
    target: { stored: LIVE, tab: 'dashboard', shown: '.line-trend-card' },
    stub: { '/api/dashboard/batch': buildBatch(), '/api/events': nineEvents },
    open: async (page) => {
      await page
        .locator('.line-trend-card .segmented-control-button', {
          hasText: t('widgets.eventCompare.title')
        })
        .click();
      await page.evaluate(settle);
      const trigger = page.locator('.line-trend-card .msd-trigger').first();
      await trigger.scrollIntoViewIfNeeded();
      await trigger.click();
      await page.evaluate(settle);
      await page.keyboard.type('zzzz');
      await page
        .locator('.msd-dropdown')
        .getByText(t('ui.multiSelect.noMatches'), { exact: true })
        .waitFor();
      await page.evaluate(settle);
    },
    scope: (page) =>
      page.locator('.msd-dropdown').getByText(t('ui.multiSelect.noMatches'), { exact: true })
  },
  'the cache hit amount in the Downloads table': {
    target: {
      stored: { lancache_downloads_view_mode: 'retro' },
      tab: 'downloads',
      shown: '.retro-cache-label-hit'
    },
    route: (theme) =>
      downloadsRoute({
        ...themeAnswers(theme),
        '/api/speeds/current': idleSpeeds,
        '/api/game-images/available': { images: [] }
      }),
    scope: (page) => page.locator('.retro-cache-label-hit').first()
  },
  'the layout badge of an open data source': {
    target: management('storage', {
      'management-log-removal-expanded': 'true',
      'management-game-cache-expanded': 'true'
    }),
    stub: storageStub(),
    open: async (page) => {
      await page.locator('main code').first().waitFor();
      const list = managementCard(page, 'management.logRemoval.title');
      const source = list.locator('div[aria-expanded="false"]:has(code)').first();
      if (await source.count()) await source.click();
      await page.evaluate(settle);
    },
    scope: (page) =>
      managementCard(page, 'management.logRemoval.title')
        .locator('span.rounded-full')
        .filter({ hasText: t('management.datasources.layout.bareMetal') })
        .first()
  },
  'the status badge of an open data source': {
    target: management('storage', {
      'management-log-removal-expanded': 'true',
      'management-game-cache-expanded': 'true'
    }),
    stub: storageStub(),
    open: async (page) => {
      await page.locator('main code').first().waitFor();
      const list = managementCard(page, 'management.logRemoval.title');
      const source = list.locator('div[aria-expanded="false"]:has(code)').first();
      if (await source.count()) await source.click();
      await page.evaluate(settle);
    },
    scope: (page) =>
      managementCard(page, 'management.logRemoval.title')
        .locator('span.rounded-full')
        .filter({ hasText: t('management.logRemoval.labels.entries') })
        .first()
  },
  'the data source badge on a game': {
    target: management('storage', {
      'management-log-removal-expanded': 'true',
      'management-game-cache-expanded': 'true'
    }),
    stub: storageStub(),
    open: async (page) => {
      await page.locator('.themed-badge.bg-themed-accent-subtle').first().waitFor();
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('.themed-badge.bg-themed-accent-subtle').first()
  },
  'the count of an open card': {
    target: management('storage', {
      'management-log-removal-expanded': 'true',
      'management-game-cache-expanded': 'true'
    }),
    stub: storageStub(),
    open: async (page) => {
      await page.locator('.badge-count.scale-105').first().waitFor();
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('.badge-count.scale-105').first()
  },
  'the Custom badge on a theme card': {
    target: management('preferences'),
    route: (theme) => {
      const base = server({
        ...themeAnswers(theme),
        '/api/themes': [{ id: 'harbor', name: 'Harbor', format: 'toml', fileName: 'harbor.toml' }]
      });
      return async (route) => {
        const request = route.request();
        if (
          request.method() === 'GET' &&
          new URL(request.url()).pathname === '/api/themes/harbor'
        ) {
          return route.fulfill({ contentType: 'text/plain', body: CUSTOM_THEME_TOML });
        }
        return base(route);
      };
    },
    open: async (page) => {
      await page
        .getByRole('button', { name: t('management.actions.menuLabel'), exact: true })
        .first()
        .waitFor();
      const badge = page.getByText(t('management.themes.customBadge'), { exact: true }).first();
      if (!(await badge.isVisible())) await expandAll(page);
      await badge.evaluate((element) => element.scrollIntoView({ block: 'center' }));
      await page.evaluate(settle);
    },
    scope: (page) => page.getByText(t('management.themes.customBadge'), { exact: true }).first()
  }
};

for (const [place, { target, stub, route, open, texts, scope, boxless }] of Object.entries(PLACES))
  browserTest(`the smaller texts of ${place} read in every theme`, (browser) =>
    checkContrast(browser, {
      target: (theme) => ({
        ...target,
        route: route ? route(theme) : server({ ...themeAnswers(theme), ...stub })
      }),
      open,
      scope: scope ?? ((page) => page.locator(texts)),
      texts: [],
      themes: THEMES,
      widths: [1440],
      boxless
    })
  );

browserTest(
  '"Cancel" on a notification row reads under the pointer in every theme',
  async (browser) => {
    const backgroundRun = operationRunRow('op-background', {
      operationType: 'evictionScan',
      visibility: 'background',
      percentComplete: 40
    });
    const issues = [];
    for (const theme of THEMES) {
      const { context, page } = await openTab(browser, {
        width: 1440,
        deviceScaleFactor: 3,
        language: 'en',
        stored: { lancache_selected_theme: theme },
        route: server(
          themeAnswers(theme, {
            '/api/system/schedules/notification-display-mode': { mode: 'full' },
            '/api/system/schedules': [],
            '/api/operations/runs': { runs: [backgroundRun], revision: 999 }
          })
        ),
        tab: 'dashboard',
        shown: '.background-task-control-row'
      });
      try {
        const cancel = page.locator('.background-task-control-row__cancel').first();
        const measured = await measureHover(page, cancel);
        const hoverColor = await cancel.evaluate((el) => globalThis.getComputedStyle(el).color);
        const ratio = contrastRatio(rgbOf(hoverColor), measured.hoverBg);
        if (ratio < MIN_CONTRAST) {
          issues.push(
            `${theme}: hovered "Cancel" reads at ${ratio} to 1 on ${rgbText(measured.hoverBg)}`
          );
        }
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(issues, [], issues.join('\n'));
  }
);

browserTest('the Refresh button of the active downloads reads', async (browser) => {
  const { context, page } = await openActiveDownloads(browser, {
    width: 1440,
    language: 'en',
    speeds: snapshot({}),
    events: []
  });
  try {
    const button = page.locator('.active-downloads-view .refresh-btn');
    const read = await readContrasts(page, button, { boxless: true });
    assert.deepEqual(
      read.filter(({ ratio }) => ratio < MIN_CONTRAST),
      []
    );
  } finally {
    await context.close();
  }
});

browserTest(
  "a removed game says so in both forms of the Dashboard's Downloads card",
  async (browser) => {
    const batch = buildBatch();
    batch.recentDownloads.groups[0].isEvicted = true;
    const { name } = batch.recentDownloads.groups[0];
    for (const detailed of ['false', 'true']) {
      const { context, page } = await openTab(browser, {
        width: 390,
        language: 'en',
        stored: { ...LIVE, lancache_dashboard_recent_detailed: detailed },
        route: server({
          ...themeAnswers('dark-default', {
            '/api/state/get-evicted-data-mode': { mode: 'show' }
          }),
          '/api/dashboard/batch': batch
        }),
        tab: 'dashboard',
        shown: '.rdl-row'
      });
      try {
        const row = page.locator('.rdl-row', { hasText: name });
        const marks = await row.getByText(t('common.evicted'), { exact: true }).count();
        assert.equal(marks, 1, `with detailed stats ${detailed}, the row of ${name}`);
      } finally {
        await context.close();
      }
    }
  }
);
