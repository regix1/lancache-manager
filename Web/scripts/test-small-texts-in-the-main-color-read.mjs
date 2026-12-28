import assert from 'node:assert/strict';
import { checkContrast, contrastRatio, MIN_CONTRAST, rgbOf, toHsb } from './contrast.mjs';
import { measureHover, rgbText } from './hover-look.mjs';
import {
  downloadsRoute,
  eventRow,
  idleSpeeds,
  openPrefillDialog,
  schedulesAnswers,
  themeAnswers
} from './live-refetch-harness.mjs';
import { answers, expandAll, openTab } from './tab-page.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// Small texts of the built app (run `npm run build` first) that wear the theme's main color or sit
// on a filled primary control. Each stands out from the ground it is drawn on by 4.5 to 1 or more
// in each built-in theme. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const t = translator('en');
const THEMES = ['dark-default', 'graphite', 'light-default'];
const EVENT = 'Harbor LAN';
const events = [eventRow(1, EVENT, '2026-12-01T10:00:00Z', '2026-12-02T10:00:00Z')];
const addSchedule = t('management.schedules.services.scheduledPrefill.config.records.addSchedule');
const timeFilterTitle = t('common.timeFilter.title');

const dayIso = (offset) => {
  const now = new Date();
  return new Date(
    Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + offset, 10)
  ).toISOString();
};
// Seven events today and seven on a past day of the same month (omitted on the 1st through the 4th).
const crowdedEvents = [0, ...(new Date().getUTCDate() > 4 ? [-4] : [])].flatMap((offset, at) =>
  Array.from({ length: 7 }, (_, index) =>
    eventRow(
      at * 7 + index + 1,
      `LAN ${index + 1}`,
      dayIso(offset),
      dayIso(offset).replace('T10', 'T14')
    )
  )
);

const signInFree = {
  mode: 'anonymous',
  isAuthenticated: false,
  canManage: true,
  canSignIn: true,
  canCancel: false,
  canLogout: false,
  canRecover: false
};

const downloadsRetroTarget = (theme) => ({
  route: downloadsRoute({
    ...themeAnswers(theme),
    '/api/events': events,
    '/api/speeds/current': idleSpeeds,
    '/api/game-images/available': { images: [] }
  }),
  stored: { lancache_downloads_view_mode: 'retro' },
  tab: 'downloads',
  shown: '.retro-cache-label-hit'
});

const openCustomRangeWithSelection = async (page) => {
  await page.getByRole('button', { name: timeFilterTitle, exact: true }).first().click();
  await page.evaluate(settle);
  await page
    .locator('.ed-option')
    .filter({ hasText: t('common.timeFilter.options.custom.description') })
    .click();
  await page.getByRole('button', { name: t('common.apply'), exact: true }).waitFor();
  const days = page.locator('.grid.grid-cols-7 button');
  await days.filter({ hasText: /^10$/ }).click();
  await days.filter({ hasText: /^14$/ }).click();
  await page.mouse.move(5, 5);
  await page.evaluate(settle);
};

const scheduleTargetWithSelectedGame = (theme) => {
  const stub = schedulesAnswers(theme);
  stub['/api/system/schedules/scheduledPrefill/config'].steam.schedules[0].selectedAppIds = ['730'];
  return {
    stored: { 'management-active-section': 'schedules' },
    route: server(stub),
    tab: 'management',
    shown: '.scheduled-prefill-schedule-table__cell--interval'
  };
};

const PLACES = {
  '"Clear" in the time filter': {
    target: (theme) => ({
      route: server(themeAnswers(theme, { '/api/events': events })),
      tab: 'dashboard',
      shown: '.recent-downloads-panel'
    }),
    open: async (page) => {
      await page
        .getByRole('button', { name: timeFilterTitle, exact: true })
        .locator('visible=true')
        .first()
        .click();
      // The menu closes when it is scrolled before it has opened.
      await page.evaluate(settle);
      await page.locator('.ed-dropdown').getByText(EVENT, { exact: true }).click();
      await page.evaluate(settle);
    },
    scope: (page) =>
      page.locator('.ed-dropdown').getByRole('button', { name: t('common.clear'), exact: true }),
    texts: [t('common.clear')]
  },
  'the label of an open menu button': {
    target: (theme) => ({
      stored: { 'management-active-section': 'schedules' },
      route: server(schedulesAnswers(theme)),
      tab: 'management',
      shown: `button:has-text("${addSchedule}")`
    }),
    open: async (page) => {
      await page.getByRole('button', { name: addSchedule, exact: true }).click();
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('button[aria-expanded="true"]', { hasText: addSchedule }),
    texts: [addSchedule]
  },
  'the picked segment of a segmented control': {
    target: downloadsRetroTarget,
    scope: (page) => page.locator('.segmented-control-button[aria-checked="true"]').first(),
    texts: [t('downloads.header.recentTab')],
    widths: [1440]
  },
  'the count on the time filter': {
    target: downloadsRetroTarget,
    open: async (page) => {
      await page.getByRole('button', { name: timeFilterTitle, exact: true }).first().click();
      await page.evaluate(settle);
      await page.locator('.ed-dropdown').getByText(EVENT, { exact: true }).click();
      await page.keyboard.press('Escape');
      await page.mouse.move(5, 5);
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('.badge-count-on-color').first(),
    texts: ['1'],
    widths: [1440]
  },
  'the active tab of the top menu': {
    target: downloadsRetroTarget,
    scope: (page) => page.locator('nav button[aria-current="page"]').first(),
    texts: [t('nav.downloads')],
    widths: [1440]
  },
  '"Apply" in the date range picker': {
    target: (theme) => ({
      route: server(themeAnswers(theme, { '/api/events': events })),
      tab: 'dashboard',
      shown: '.recent-downloads-panel'
    }),
    open: openCustomRangeWithSelection,
    scope: (page) => page.getByRole('button', { name: t('common.apply'), exact: true }),
    texts: [t('common.apply')],
    widths: [1440]
  },
  'the picked days in the date range picker': {
    target: (theme) => ({
      route: server(themeAnswers(theme, { '/api/events': events })),
      tab: 'dashboard',
      shown: '.recent-downloads-panel'
    }),
    open: openCustomRangeWithSelection,
    scope: (page) => page.locator('.grid.grid-cols-7 button').filter({ hasText: /^(10|14)$/ }),
    texts: ['10', '14'],
    widths: [1440]
  },
  'the picked day in the event date picker': {
    target: (theme) => ({
      route: server(themeAnswers(theme, { '/api/events': [], '/api/events/active': [] })),
      tab: 'events',
      shown: '.calendar-controls'
    }),
    open: async (page) => {
      await page.getByRole('button', { name: t('events.newEvent'), exact: true }).click();
      const dialog = page.locator('[role="dialog"]').first();
      await dialog.waitFor();
      await dialog
        .locator('button', { hasText: /\d{4}|\d:\d\d/ })
        .first()
        .click();
      await page.locator('.grid.grid-cols-7 button.font-semibold').first().waitFor();
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('.grid.grid-cols-7 button.font-semibold').first(),
    texts: [],
    widths: [1440]
  },
  'the count on a multi-select field': {
    target: scheduleTargetWithSelectedGame,
    open: async (page) => {
      const dialog = await openPrefillDialog(page, t);
      await dialog.locator('.msd-trigger .badge-count-on-color').first().waitFor();
    },
    scope: (page) => page.locator('[role="dialog"] .msd-trigger .badge-count-on-color').first(),
    texts: [],
    widths: [1440]
  },
  'the count of a crowded calendar day': {
    target: (theme) => ({
      route: server(
        themeAnswers(theme, { '/api/events': crowdedEvents, '/api/events/active': [] })
      ),
      tab: 'events',
      shown: '.calendar-day-count'
    }),
    scope: (page) => page.locator('.calendar-day-count'),
    // Past calendar days are intentionally dimmed with opacity on the whole cell.
    skip: '.calendar-day--past .calendar-day-count',
    texts: ['7'],
    widths: [1440]
  },
  'the day number in the calendar day list': {
    target: (theme) => ({
      route: server(
        themeAnswers(theme, { '/api/events': crowdedEvents, '/api/events/active': [] })
      ),
      tab: 'events',
      shown: '.calendar-day-count'
    }),
    open: async (page) => {
      await page.locator('.calendar-day-count').last().click();
      await page.locator('.calendar-day-popover').waitFor();
      await page.mouse.move(5, 5);
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('.calendar-day-popover .w-6.h-6').first(),
    texts: [],
    widths: [1440]
  },
  'the current step of a sign-in': {
    target: (theme) => {
      const base = answers();
      return {
        stored: { 'management-active-section': 'integrations' },
        route: server({
          ...base,
          ...themeAnswers(theme, {
            '/api/xbox/game-mappings/auth-status': signInFree,
            '/api/epic/game-mappings/auth-status': signInFree,
            '/api/steam-auth/status': signInFree
          })
        }),
        tab: 'management',
        shown: 'main div[role="button"][aria-expanded]'
      };
    },
    open: async (page) => {
      await expandAll(page);
      const opener = page.locator('.steam-integration .mgmt-row__actions button').first();
      await opener.scrollIntoViewIfNeeded();
      await opener.click();
      await page.locator('.login-steps').waitFor();
      await page.evaluate(settle);
    },
    scope: (page) => page.locator('.login-steps__item[aria-current="step"] span').first(),
    texts: ['1'],
    widths: [1440]
  },
  'the active Management tab on a phone': {
    target: (theme) => ({
      stored: { 'management-active-section': 'settings' },
      route: server(themeAnswers(theme)),
      tab: 'management',
      shown: '.management-nav-tab--mobile[aria-selected="true"]'
    }),
    scope: (page) => page.locator('.management-nav-tab--mobile[aria-selected="true"]'),
    texts: [t('management.nav.settings')],
    widths: [390]
  }
};

for (const [place, check] of Object.entries(PLACES))
  browserTest(`${place} stands out from its background`, (browser) =>
    checkContrast(browser, {
      ...check,
      boxless: true,
      themes: THEMES
    })
  );

browserTest(
  '"Apply" in the date range picker reads and darkens under the pointer',
  async (browser) => {
    const issues = [];
    for (const theme of THEMES) {
      const { context, page } = await openTab(browser, {
        width: 1440,
        deviceScaleFactor: 3,
        language: 'en',
        stored: { lancache_selected_theme: theme },
        route: server(themeAnswers(theme, { '/api/events': events })),
        tab: 'dashboard',
        shown: '.recent-downloads-panel'
      });
      try {
        await openCustomRangeWithSelection(page);
        const apply = page.getByRole('button', { name: t('common.apply'), exact: true });
        const measured = await measureHover(page, apply);
        const hoverColor = await apply.evaluate((el) => globalThis.getComputedStyle(el).color);
        const ratio = contrastRatio(rgbOf(hoverColor), measured.hoverBg);
        if (ratio < MIN_CONTRAST) {
          issues.push(
            `${theme}: hovered "Apply" reads at ${ratio} to 1 on ${rgbText(measured.hoverBg)}`
          );
        }
        if (rgbText(measured.hoverBg) === rgbText(measured.restBg)) {
          issues.push(
            `${theme}: "Apply" did not change fill under the pointer (${rgbText(measured.restBg)})`
          );
        }
        if (toHsb(rgbText(measured.hoverBg)).b >= toHsb(rgbText(measured.restBg)).b) {
          issues.push(
            `${theme}: "Apply" did not darken under the pointer (${rgbText(measured.restBg)} -> ${rgbText(measured.hoverBg)})`
          );
        }
      } finally {
        await context.close();
      }
    }
    assert.deepEqual(issues, [], issues.join('\n'));
  }
);
