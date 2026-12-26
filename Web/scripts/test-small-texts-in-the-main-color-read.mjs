import { checkContrast } from './contrast.mjs';
import { eventRow, schedulesAnswers, themeAnswers } from './live-refetch-harness.mjs';
import { browserTest, server, settle, translator } from './transpile-module.mjs';

// Small texts of the built app (run `npm run build` first) that wear the theme's main color: "Clear"
// beside the events of the time filter, and the label of a menu button while its menu is open. Each
// stands out from the ground it is drawn on by 4.5 to 1 or more in each built-in look, on a wide
// window and on a phone. Runs only with PLAYWRIGHT_PATH set to a playwright-core install whose
// Chromium is downloaded.

const t = translator('en');
const EVENT = 'Harbor LAN';
const addSchedule = t('management.schedules.services.scheduledPrefill.config.records.addSchedule');

const PLACES = {
  '"Clear" in the time filter': {
    target: (theme) => ({
      route: server(
        themeAnswers(theme, {
          '/api/events': [eventRow(1, EVENT, '2026-12-01T10:00:00Z', '2026-12-02T10:00:00Z')]
        })
      ),
      tab: 'dashboard',
      shown: '.recent-downloads-panel'
    }),
    open: async (page) => {
      await page
        .getByRole('button', { name: t('common.timeFilter.title'), exact: true })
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
  }
};

for (const [place, check] of Object.entries(PLACES))
  browserTest(`${place} stands out from its background`, (browser) =>
    checkContrast(browser, {
      ...check,
      boxless: true,
      themes: ['dark-default', 'graphite', 'light-default']
    })
  );
