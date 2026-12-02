import assert from 'node:assert/strict';
import test from 'node:test';
import { openTab } from './tab-page.mjs';
import { server, withBrowser } from './transpile-module.mjs';

// Opens the built app (run `npm run build` first) in Chromium at 390 by 844 with every API answer
// faked, on the Management page, in English and in Chinese. Every phone section tab, found by its
// id, must leave at least 12 px between its edges and its icon and label. Runs only with
// PLAYWRIGHT_PATH set to a playwright-core install whose Chromium is downloaded.

const sectionIds = [
  'settings',
  'integrations',
  'storage',
  'data',
  'schedules',
  'preferences',
  'clients',
  'prefill-sessions',
  'status-check'
];

const minimumRoom = 12;

const answers = {
  '/api/system/config': {
    cachePath: '/cache',
    logsPath: '/logs',
    dataPath: '/data',
    cacheDeleteMode: 'preserve',
    steamAuthMode: 'anonymous',
    timeZone: 'UTC',
    cacheWritable: true,
    logsWritable: true,
    dataSources: [
      {
        name: 'default',
        cachePath: '/cache',
        logsPath: '/logs',
        cacheWritable: true,
        logsWritable: true,
        enabled: true
      }
    ]
  },
  '/api/auth/status': {
    isAuthenticated: true,
    sessionType: 'admin',
    sessionId: 'session',
    authenticationSetupRequired: false,
    guestAccessEnabled: false,
    guestDurationHours: 6,
    authenticationEnabled: false
  },
  '/api/system/setup': {
    isCompleted: true,
    hasProcessedLogs: true,
    needsPostgresCredentials: false,
    accountExists: true,
    mainAdminRecoveryAvailable: false,
    currentSetupStep: null,
    dataSourceChoice: null,
    completedPlatforms: null,
    mode: 'embedded'
  },
  '/api/stats/exclusions': { ips: [], rules: [] }
};

/**
 * Runs in the page. For the phone tab of each id, the room between the button's left edge and its
 * icon and between its label and the button's right edge, in CSS pixels.
 */
const tabRoom = (ids) =>
  ids.map((id) => {
    const button = globalThis.document.querySelector(`#tab-${id}.management-nav-tab--mobile`);
    const box = button.getBoundingClientRect();
    const icon = button.querySelector('svg').getBoundingClientRect();
    const label = button.querySelector('span').getBoundingClientRect();
    return {
      id,
      left: Math.round((icon.left - box.left) * 10) / 10,
      right: Math.round((box.right - label.right) * 10) / 10
    };
  });

test(
  'at 390 px every Management section tab leaves at least 12 px beside its icon and label, in English and Chinese',
  { skip: !process.env.PLAYWRIGHT_PATH },
  () =>
    withBrowser(async (browser) => {
      const cramped = [];
      for (const language of ['en', 'zh']) {
        const { context, page } = await openTab(browser, {
          width: 390,
          language,
          stored: { 'management-active-section': 'settings' },
          route: server(answers),
          tab: 'management',
          shown: '.management-nav-container'
        });
        try {
          assert.equal(await page.evaluate(() => globalThis.innerWidth), 390);
          for (const room of await page.evaluate(tabRoom, sectionIds)) {
            if (room.left < minimumRoom || room.right < minimumRoom) {
              cramped.push(`${language} ${room.id}: ${room.left} px left, ${room.right} px right`);
            }
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(cramped, [], 'a phone Management tab has under 12 px beside its content');
    })
);
