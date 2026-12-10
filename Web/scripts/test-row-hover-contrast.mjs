import assert from 'node:assert/strict';
import test from 'node:test';
import { flatten, resolveTokens, rgbOf } from './contrast.mjs';
import { hoverTextIssues, measureHover, rgbText } from './hover-look.mjs';
import { downloadsRoute, themeAnswers } from './live-refetch-harness.mjs';
import { openTab, openUsers } from './tab-page.mjs';
import { server, translator, withBrowser } from './transpile-module.mjs';

// Supplemental hover visibility, ground, and contrast assertions for Retro rows (even, odd,
// evicted, desktop and mobile), plain Users and SessionDetail ListRows, and static theme
// color-group tiles across dark-default, light-default, and graphite. Runs against `Web/dist`
// (run `npm run build` first) when PLAYWRIGHT_PATH is set.

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };

const THEMES = [
  { id: 'dark-default', dark: true },
  { id: 'light-default', dark: false },
  { id: 'graphite', dark: true }
];

const MIN_CHANNEL_STEP = 4;
const t = translator('en');
const GB = 1024 ** 3;

const maxChannelDelta = (one, two) =>
  Math.max(Math.abs(one.r - two.r), Math.abs(one.g - two.g), Math.abs(one.b - two.b));

// Four Retro rows covering even/odd zebra parity, evicted/non-evicted, and all four efficiency tiers.
const RETRO_KINDS = [
  { hitRatio: 0.9, evicted: false, service: 'steam' },
  { hitRatio: 0.6, evicted: false, service: 'epicgames' },
  { hitRatio: 0.3, evicted: true, service: 'wsus' },
  { hitRatio: 0.0, evicted: true, service: 'blizzard' }
].map(({ hitRatio, evicted, service }, index) => {
  const total = (10 + index * 5) * GB;
  const hit = Math.round(total * hitRatio);
  const start = new Date(Date.UTC(2026, 11, 7, 11, 30) - index * 1800000).toISOString();
  const end = new Date(Date.UTC(2026, 11, 7, 12, 0) - index * 1800000).toISOString();
  return {
    id: `retro-kind-${index}`,
    startTimeUtc: start,
    endTimeUtc: end,
    lastStartTimeUtc: start,
    depotId: service === 'steam' ? 1000 + index : null,
    depotIds: service === 'steam' ? [1000 + index] : [],
    appName: `Retro Title ${index + 1}`,
    hasRealGameName: true,
    steamAppId: service === 'steam' ? 100000 + index : null,
    epicAppId: null,
    battleNetAppId: null,
    riotAppId: null,
    xboxAppId: null,
    service,
    datasource: 'default',
    clientIp: `10.0.0.${index + 2}`,
    clientIps: [`10.0.0.${index + 2}`],
    averageBytesPerSecond: 20_000_000,
    cacheHitBytes: hit,
    cacheMissBytes: total - hit,
    cacheHitPercent: Math.round(hitRatio * 100),
    totalBytes: total,
    requestCount: 10 + index,
    downloadIds: [index + 1],
    isEvicted: evicted,
    isPartiallyEvicted: false
  };
});

const retroKindsRoute = (theme) => {
  const baseRoute = downloadsRoute({
    '/api/user-preferences': themeAnswers(theme)['/api/user-preferences'],
    '/api/state/get-evicted-data-mode': { mode: 'show' }
  });
  return async (route) => {
    const url = new URL(route.request().url());
    if (url.pathname === '/api/downloads/retro') {
      return route.fulfill({
        json: {
          items: RETRO_KINDS,
          totalItems: RETRO_KINDS.length,
          totalDownloads: RETRO_KINDS.length,
          totalPages: 1,
          currentPage: 1,
          pageSize: 50
        }
      });
    }
    return baseRoute(route);
  };
};

// `themeAnswers` (the signed-in main admin of tab-page.mjs `answers()`) with the admin also signed
// in on a second device and a member account with one session, so the Users list holds a plain
// row and the admin's pane lists another device.
const usersMultiDeviceAnswers = (theme) => {
  const base = themeAnswers(theme);
  const prefs = base['/api/user-preferences'];
  const [own] = base['/api/sessions'].sessions;
  const [admin] = base['/api/accounts'];
  const secondDeviceId = '22222222-2222-4222-8222-222222222222';
  const memberId = '33333333-3333-4333-8333-333333333333';
  return {
    ...base,
    '/api/sessions': {
      ...base['/api/sessions'],
      sessions: [
        own,
        {
          ...own,
          id: secondDeviceId,
          isCurrentSession: false,
          ipAddress: '192.168.1.21',
          userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Firefox/132.0'
        },
        {
          ...own,
          id: memberId,
          isCurrentSession: false,
          sessionType: 'user',
          username: 'member-two',
          accountId: 'account-member',
          ipAddress: '192.168.1.50'
        }
      ],
      pagination: { totalPages: 1, totalCount: 3, page: 1 }
    },
    [`/api/user-preferences/session/${own.id}`]: prefs,
    [`/api/user-preferences/session/${secondDeviceId}`]: prefs,
    [`/api/user-preferences/session/${memberId}`]: prefs,
    '/api/accounts': [
      admin,
      { ...admin, id: 'account-member', username: 'member-two', role: 'user', isMainAdmin: false }
    ],
    '/api/metrics/security': {
      requiresAuthentication: true,
      source: 'default',
      canToggle: true,
      envVarValue: false
    }
  };
};

test(
  'Retro rows step visibly darker on hover across all row kinds, desktop and mobile, in all three themes',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const { id: theme, dark } of THEMES) {
        for (const width of [1440, 390]) {
          const { context, page } = await openTab(browser, {
            width,
            language: 'en',
            stored: {
              lancache_selected_theme: theme,
              lancache_downloads_view_mode: 'retro'
            },
            route: retroKindsRoute(theme),
            tab: 'downloads',
            shown: '.retro-row'
          });
          try {
            const tokens = await page.evaluate(resolveTokens, [
              '--theme-card-bg',
              '--theme-bg-tertiary',
              '--theme-bg-tertiary-strong'
            ]);
            const expectedHover = dark
              ? rgbOf(tokens['--theme-bg-tertiary'])
              : flatten([tokens['--theme-bg-tertiary-strong'], tokens['--theme-card-bg']]);
            const rows = page.locator('.retro-row');
            const count = await rows.count();
            assert.equal(count, 4, `${theme} ${width}px: expected 4 Retro row kinds`);
            const indices = width === 1440 ? [0, 1, 2, 3] : [0, 1];
            for (const index of indices) {
              const where = `${theme} ${width}px Retro row ${index}`;
              const measured = await measureHover(page, rows.nth(index));
              const step = maxChannelDelta(measured.restBg, measured.hoverBg);
              if (step < MIN_CHANNEL_STEP) {
                issues.push(
                  `${where}: rest ${rgbText(measured.restBg)} to hover ${rgbText(measured.hoverBg)} moved only ${step.toFixed(1)} channel units (< ${MIN_CHANNEL_STEP})`
                );
              }
              if (rgbText(measured.hoverBg) !== rgbText(expectedHover)) {
                issues.push(
                  `${where}: expected hover ${rgbText(expectedHover)}, got ${rgbText(measured.hoverBg)}`
                );
              }
              if (measured.hoverBrightness >= measured.restBrightness) {
                issues.push(
                  `${where}: hover brightness ${measured.hoverBrightness.toFixed(1)}% is not darker than rest ${measured.restBrightness.toFixed(1)}%`
                );
              }
              issues.push(...hoverTextIssues(where, measured));
            }
          } finally {
            await context.close();
          }
        }
      }
      assert.deepEqual(issues, [], `Retro row hover issues:\n${issues.join('\n')}`);
    })
);

test(
  'Plain Users and SessionDetail ListRows sit on card ground and step visibly to tertiary on hover',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const { id: theme, dark } of THEMES) {
        const { context, page } = await openUsers(browser, {
          width: 1440,
          language: 'en',
          stored: { lancache_selected_theme: theme },
          route: server(usersMultiDeviceAnswers(theme))
        });
        try {
          const tokens = await page.evaluate(resolveTokens, [
            '--theme-card-bg',
            '--theme-bg-tertiary'
          ]);
          const cardBg = rgbOf(tokens['--theme-card-bg']);
          const tertiary = rgbOf(tokens['--theme-bg-tertiary']);

          const plainListRow = page
            .locator('.split-view-list .list-rows--items .list-row:not([aria-current="true"])')
            .first();
          const detailDeviceRow = page.locator('.split-view-detail .list-rows .list-row').first();
          await detailDeviceRow.waitFor();

          for (const [label, locator] of [
            ['Users plain list row', plainListRow],
            ['SessionDetail other-devices row', detailDeviceRow]
          ]) {
            const where = `${theme} ${label}`;
            const measured = await measureHover(page, locator);
            if (rgbText(measured.restBg) !== rgbText(cardBg)) {
              issues.push(
                `${where}: expected resting card ground ${rgbText(cardBg)}, got ${rgbText(measured.restBg)}`
              );
            }
            if (rgbText(measured.hoverBg) !== rgbText(tertiary)) {
              issues.push(
                `${where}: expected hover ${rgbText(tertiary)}, got ${rgbText(measured.hoverBg)}`
              );
            }
            const step = maxChannelDelta(measured.restBg, measured.hoverBg);
            if (step < MIN_CHANNEL_STEP) {
              issues.push(`${where}: rest-to-hover step ${step.toFixed(1)} < ${MIN_CHANNEL_STEP}`);
            }
            if (dark && measured.hoverBrightness >= measured.restBrightness) {
              issues.push(
                `${where}: dark hover ${measured.hoverBrightness.toFixed(1)}% must be darker than rest ${measured.restBrightness.toFixed(1)}%`
              );
            }
            issues.push(...hoverTextIssues(where, measured));
          }
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, [], `Plain ListRow hover issues:\n${issues.join('\n')}`);
    })
);

test(
  'Static theme color-group tile does not change background on hover and keeps readable text',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const issues = [];
      for (const { id: theme } of THEMES) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            lancache_selected_theme: theme,
            'management-active-section': 'preferences'
          },
          route: server(themeAnswers(theme)),
          tab: 'management',
          shown: `text=${t('management.themes.tabs.customize')}`
        });
        try {
          const heading = page.getByRole('heading', {
            name: t('management.themes.customize.colorGroups'),
            exact: true
          });
          await page
            .getByText(t('management.themes.tabs.customize'), { exact: true })
            .first()
            .click();
          await heading.waitFor();
          const tile = heading.locator('xpath=../div[last()]/*[1]');
          const where = `${theme} theme color-group tile`;
          const measured = await measureHover(page, tile);
          if (rgbText(measured.hoverBg) !== rgbText(measured.restBg)) {
            issues.push(
              `${where}: non-clickable tile changed fill ${rgbText(measured.restBg)} -> ${rgbText(measured.hoverBg)}`
            );
          }
          issues.push(...hoverTextIssues(where, measured));
        } finally {
          await context.close();
        }
      }
      assert.deepEqual(issues, [], `Static theme tile hover issues:\n${issues.join('\n')}`);
    })
);
