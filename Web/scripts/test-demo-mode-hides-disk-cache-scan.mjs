import assert from 'node:assert/strict';
import test from 'node:test';
import { turnOnDemo } from './downloads-demo.mjs';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { answerGet, answers, openSection, openTab, sectionToggle } from './tab-page.mjs';
import { ordersOf, server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The cache size read answers once for the whole app, so its answer is still there when a person
 * turns Demo Mode on in Settings and comes back to Management > Logs & Cache. The Disk Cache card
 * then shows no figure, no error and no refusal of the real cache, in whichever order the answer,
 * the switch and the way back come. A GET request that starts work, such as a forced scan, counts as a
 * change: it does not leave the page and its control is off, while the plain read still goes out. Opens the built app (run `npm run build` first) in Chromium,
 * with every request answered here. Runs only with PLAYWRIGHT_PATH set to a playwright-core
 * install whose Chromium is downloaded.
 */

const t = translator('en');
const SIZE = '/api/cache/size';
const CARD_TITLE = 'management.cache.title';
const REFUSAL = 'A client download is writing to the cache.';

/** What the server answers the cache size read with, and the text the card shows for it. */
const ANSWERS = {
  'the figures': {
    reply: {
      json: {
        totalBytes: 5_000_000_000,
        totalFiles: 123_457,
        totalDirectories: 3,
        hexDirectories: 2,
        scanDurationMs: 40,
        formattedSize: '4.66 GB',
        timestamp: '2026-11-19T12:00:00Z',
        isCached: true,
        estimatedDeletionTimes: {
          preserveSeconds: 1,
          fullSeconds: 1,
          rsyncSeconds: 1,
          preserveFormatted: '1s',
          fullFormatted: '1s',
          rsyncFormatted: '1s'
        }
      }
    },
    text: '123,457'
  },
  'the error': {
    reply: { status: 500, json: { message: 'The cache folder could not be read.' } },
    text: t('management.cache.cacheSizeError')
  },
  'the refusal': { reply: { status: 400, json: { message: REFUSAL } }, text: REFUSAL }
};

const ANSWER = 'the answer arrives';
const SWITCH = 'Demo Mode is turned on';
const BACK = 'the person comes back';

test(
  'with Demo Mode on, the Disk Cache card shows nothing of the real cache size read',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const wrong = [];
    await withBrowser(async (browser) => {
      for (const [kind, { reply, text }] of Object.entries(ANSWERS))
        for (const order of ordersOf([ANSWER, SWITCH, BACK]).filter(
          (steps) => steps.indexOf(SWITCH) < steps.indexOf(BACK)
        )) {
          const held = Promise.withResolvers();
          const asked = Promise.withResolvers();
          const { context, page } = await openTab(browser, {
            width: 1440,
            language: 'en',
            stored: {
              'management-active-section': 'storage',
              'management-disk-cache-expanded': 'true'
            },
            route: answerGet(
              SIZE,
              async (route) => {
                asked.resolve();
                await held.promise;
                return route.fulfill(reply);
              },
              { ...answers(), '/api/system/rsync/available': { available: false } }
            ),
            tab: 'management',
            shown: `text=${t('management.cache.deletionMethod')}`
          });
          const shown = page.getByText(text, { exact: true }).first();
          const steps = {
            [ANSWER]: async () => {
              const answered = page.waitForResponse(
                (response) => new URL(response.url()).pathname === SIZE
              );
              held.resolve();
              await answered;
              await page.evaluate(settle);
            },
            [SWITCH]: async () => {
              await openSection(page, 'settings');
              await turnOnDemo(page);
            },
            [BACK]: () => openSection(page, 'storage')
          };
          try {
            await asked.promise;
            for (const step of order) {
              await steps[step]();
              if (step === ANSWER && step === order[0]) await shown.waitFor({ timeout: 5000 });
            }
            const toggle = sectionToggle(page, CARD_TITLE);
            await toggle.waitFor();
            if (await shown.isVisible()) wrong.push(`${order.join(', ')}: ${kind}`);
            await toggle.click();
            await page.evaluate(settle);
            const header = page.locator(`[role="button"]:has-text("${t(CARD_TITLE)}")`).first();
            const expanded = await toggle.getAttribute('aria-expanded');
            assert.equal(expanded, 'false', 'the card stayed open');
            if (await header.getByText(t('common.failedToLoad')).isVisible())
              wrong.push(`${order.join(', ')}: the error mark on the closed card`);
          } finally {
            await context.close();
          }
        }
    });
    assert.deepEqual(
      wrong,
      [],
      `Demo Mode is on and the Disk Cache card still shows, of the real cache:\n${wrong.join('\n')}`
    );
  }
);

const depotSchedule = () => ({
  ...schedulesAnswers('dark-default')['/api/system/schedules'][1],
  key: 'depotMapping'
});

/**
 * The controls whose GET request starts work on the server. `starts` tells that request from the
 * plain read of the same path, and `reach` brings the control on screen.
 */
const WORK_STARTS = [
  {
    section: 'storage',
    path: SIZE,
    starts: (query) => query.get('force') === 'true',
    reach: async (page) => {
      const header = page.locator(`[role="button"]:has-text("${t(CARD_TITLE)}")`).first();
      await header.getByRole('button', { name: t('management.actions.menuLabel') }).click();
    },
    control: 'management.cache.refreshCacheSize'
  },
  {
    section: 'integrations',
    path: '/api/steam-api-keys/status',
    starts: (query) => query.get('forceRefresh') === 'true',
    reach: (page) =>
      sectionToggle(page, 'management.sections.integrations.steamCard.title').click(),
    control: 'common.refresh'
  },
  {
    section: 'schedules',
    path: '/api/depots/rebuild/check-incremental',
    starts: () => true,
    reach: async (page) => {
      // Demo Mode has no schedules, so there may be no row to open.
      const details = page.getByRole('button', { name: t('management.schedules.showDetails') });
      if ((await details.count()) > 0) await details.first().click();
    },
    control: 'management.schedules.services.depotMapping.checkIncremental'
  }
];

test(
  'with Demo Mode on, no GET request that starts work on the server leaves the page, and its control is off',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const wrong = [];
    await withBrowser(async (browser) => {
      for (const { section, path, starts, reach, control } of WORK_STARTS)
        for (const demo of ['off', 'on']) {
          const sent = [];
          const serve = server({
            ...answers(),
            '/api/system/rsync/available': { available: false },
            '/api/speeds/scan-blocked': { blocked: false },
            '/api/system/schedules': [depotSchedule()],
            '/api/steam-api-keys/status': {
              canManage: true,
              ownershipReason: null,
              version: 'V2Active',
              isV2Available: true,
              isV1Available: false,
              hasApiKey: false,
              isFullyOperational: true,
              message: '',
              lastChecked: '2026-11-19T12:00:00Z'
            }
          });
          const { context, page } = await openTab(browser, {
            width: 1440,
            language: 'en',
            stored: { 'management-active-section': 'settings' },
            route: (route) => {
              const url = new URL(route.request().url());
              if (url.pathname === path && starts(url.searchParams)) sent.push(url.href);
              return serve(route);
            },
            tab: 'management',
            shown: 'text=Demo Mode'
          });
          try {
            if (demo === 'on') await turnOnDemo(page);
            await openSection(page, section);
            await page.waitForLoadState('networkidle');
            await reach(page);
            await page.evaluate(settle);
            const button = page.getByRole('button', { name: t(control), exact: true }).first();
            const usable = (await button.count()) > 0 && (await button.isEnabled());
            if (usable) {
              await button.click();
              await page.evaluate(settle);
            }
            if (demo === 'off') {
              assert.ok(usable, `with Demo Mode off "${t(control)}" cannot be used`);
              assert.ok(sent.length > 0, `with Demo Mode off "${t(control)}" sent nothing`);
              continue;
            }
            if (usable) wrong.push(`"${t(control)}" can be used`);
            if (sent.length > 0) wrong.push(`"${t(control)}" sent GET ${path}`);
          } finally {
            await context.close();
          }
        }
    });
    assert.deepEqual(wrong, [], `Demo Mode is on and work still starts:\n${wrong.join('\n')}`);
  }
);
