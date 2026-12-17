import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl, operationRunRow, server, settle, withBrowser } from './transpile-module.mjs';
import { openTab } from './tab-page.mjs';
import { iso, schedulesAnswers, themeAnswers } from './live-refetch-harness.mjs';
import { contrastRatio, flatten, resolveTokens, rgbOf, toHsb } from './contrast.mjs';
import { domain } from './status-check-page.mjs';

// Every status drawer (Badge, Alert, StatusDot, notification card, Status Check glyph) draws each
// seriousness level using that drawer's own specified theme token in dark-default, light-default,
// and graphite, and a running container or running schedule draws a blue dot (--theme-info-indicator)
// while green (--theme-success-indicator) means live presence or finished well.
// Run after `npm run build` with PLAYWRIGHT_PATH set.

const { PRESENCE_LEVEL } = await import(await compileToUrl('../src/utils/statusVariant.ts'));

const THEMES = ['dark-default', 'light-default', 'graphite'];
const ALL_LEVELS = ['error', 'warning', 'success', 'info', 'neutral', 'waiting', 'repairing'];
const FIVE_LEVELS = ['error', 'warning', 'success', 'info', 'neutral'];
const CHROMATIC_FIVE = ['error', 'warning', 'success', 'info'];

const BADGE_TOKENS = {
  error: { bg: '--theme-error-bg', text: '--theme-error-text' },
  warning: { bg: '--theme-warning-bg', text: '--theme-warning-text' },
  success: { bg: '--theme-success-bg', text: '--theme-success-text' },
  info: { bg: '--theme-info-bg', text: '--theme-info-text' },
  neutral: { bg: '--theme-text-secondary-muted', text: '--theme-text-secondary' },
  waiting: { bg: '--theme-waiting-muted', text: '--theme-waiting-text' },
  repairing: { bg: '--theme-repairing-muted', text: '--theme-repairing-text' }
};

const ALERT_TOKENS = {
  error: { bg: '--theme-error-bg', text: '--theme-error-text', icon: '--theme-error' },
  warning: { bg: '--theme-warning-bg', text: '--theme-warning-text', icon: '--theme-warning' },
  success: { bg: '--theme-success-bg', text: '--theme-success-text', icon: '--theme-success' },
  info: { bg: '--theme-info-bg', text: '--theme-info-text', icon: '--theme-info' },
  neutral: {
    bg: '--theme-bg-tertiary',
    text: '--theme-text-primary',
    icon: '--theme-text-secondary'
  }
};

const DOT_TOKENS = {
  error: '--theme-error-indicator',
  warning: '--theme-warning-indicator',
  success: '--theme-success-indicator',
  info: '--theme-info-indicator',
  neutral: '--theme-text-muted'
};

const CARD_ICON_TOKENS = {
  error: '--theme-error',
  warning: '--theme-warning',
  success: '--theme-success',
  info: '--theme-info',
  neutral: '--theme-text-secondary',
  waiting: '--theme-waiting',
  repairing: '--theme-repairing'
};

const GLYPH_TOKENS = {
  error: { bg: '--theme-error-bg', icon: '--theme-error' },
  warning: { bg: '--theme-warning-bg', icon: '--theme-warning' },
  success: { bg: '--theme-success-bg', icon: '--theme-success' },
  info: { bg: '--theme-info-bg', icon: '--theme-info' },
  neutral: { bg: '--theme-bg-tertiary', icon: '--theme-text-secondary' }
};

const hueDistance = (a, b) => {
  const diff = Math.abs(a - b) % 360;
  return diff > 180 ? 360 - diff : diff;
};

const sameRgb = (actual, expected, context) => {
  assert.deepEqual(
    rgbOf(actual),
    rgbOf(expected),
    `${context}: expected ${expected}, got ${actual}`
  );
};

const statusCheckAnswers = (theme) => {
  const steam = {
    service: 'steam',
    description: 'steam',
    status: 'partial',
    totalCount: 2,
    resolvedCount: 1,
    domains: [
      domain('steam', 'lancache.steamcontent.com', 'resolved'),
      domain('steam', 'blocked.steamcontent.com', 'blocked')
    ]
  };
  return themeAnswers(theme, {
    '/api/status-check': {
      lastResult: {
        startedAtUtc: iso(-120),
        completedAtUtc: iso(-108),
        resolverSource: 'detected',
        dnsServer: '10.0.0.2',
        expectedCacheIps: ['10.0.0.5'],
        expectedIpSource: 'dns',
        heartbeat: { reachable: true, servedBy: 'lancache', cacheIp: '10.0.0.5', error: null },
        services: [steam],
        summary: {
          totalServices: 1,
          resolvedServices: 0,
          partialServices: 1,
          unresolvedServices: 0,
          disabledServices: 0,
          unverifiedServices: 0,
          totalDomains: 2,
          resolvedDomains: 1,
          unverifiedDomains: 0
        },
        avgLatencyMs: 4,
        cacheNodes: [{ servedBy: 'lancache', ips: ['10.0.0.5'] }],
        contentReport: {
          availability: 'noSamples',
          checkedAtUtc: iso(-108),
          scannedBytes: 1024,
          scanTruncated: false,
          paths: []
        }
      },
      domainsSource: {
        repoUrl: 'https://github.com/uklans/cache-domains.git',
        branch: 'master',
        envFilePath: null,
        envSource: 'defaults',
        noFetch: false,
        fetchedAtUtc: iso(-3600),
        fromCache: false,
        error: null
      },
      isRunning: false,
      operationId: null,
      resolverMode: 'auto'
    },
    '/api/status-check/domains': {
      services: [
        {
          name: 'steam',
          description: 'steam',
          domains: ['lancache.steamcontent.com', 'blocked.steamcontent.com']
        }
      ]
    }
  });
};

test(
  'running containers and running schedules draw a blue StatusDot while stopped draws gray',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      for (const theme of THEMES) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: theme, 'management-active-section': 'schedules' },
          route: server(schedulesAnswers(theme)),
          tab: 'management',
          shown: '.scheduled-prefill-schedule-table__row',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          const resolved = await page.evaluate(resolveTokens, [
            '--theme-info-indicator',
            '--theme-success-indicator',
            '--theme-text-muted'
          ]);
          const dots = await page.evaluate(() => {
            const readBg = (el) => (el ? globalThis.getComputedStyle(el).backgroundColor : null);
            const steamRow = globalThis.document.querySelector(
              '.scheduled-prefill-platform--steam .scheduled-prefill-schedule-table__cell--container .status-dot'
            );
            const xboxRow = globalThis.document.querySelector(
              '.scheduled-prefill-platform--xbox .scheduled-prefill-schedule-table__cell--container .status-dot'
            );
            const bnetRow = globalThis.document.querySelector(
              '.scheduled-prefill-platform--battlenet .scheduled-prefill-schedule-table__cell--container .status-dot'
            );
            const runningSchedule = globalThis.document.querySelector(
              '[data-schedule-key="gameDetection"] .status-dot'
            );
            const idleSchedule = globalThis.document.querySelector(
              '[data-schedule-key="cacheReconciliation"] .status-dot'
            );
            return {
              steam: { cls: steamRow?.className ?? null, bg: readBg(steamRow) },
              xbox: { cls: xboxRow?.className ?? null, bg: readBg(xboxRow) },
              battleNet: { cls: bnetRow?.className ?? null, bg: readBg(bnetRow) },
              runningSchedule: {
                cls: runningSchedule?.className ?? null,
                bg: readBg(runningSchedule)
              },
              idleSchedule: { cls: idleSchedule?.className ?? null, bg: readBg(idleSchedule) }
            };
          });

          sameRgb(
            dots.steam.bg,
            resolved['--theme-info-indicator'],
            `${theme} running Steam container StatusDot (${dots.steam.cls}) must be blue (--theme-info-indicator), not green (${resolved['--theme-success-indicator']})`
          );
          sameRgb(
            dots.battleNet.bg,
            resolved['--theme-info-indicator'],
            `${theme} downloading Battle.net container StatusDot (${dots.battleNet.cls})`
          );
          sameRgb(
            dots.runningSchedule.bg,
            resolved['--theme-info-indicator'],
            `${theme} running schedule StatusDot (${dots.runningSchedule.cls}) must be blue (--theme-info-indicator), not green (${resolved['--theme-success-indicator']})`
          );
          sameRgb(
            dots.xbox.bg,
            resolved['--theme-text-muted'],
            `${theme} stopped Xbox container StatusDot (${dots.xbox.cls})`
          );
          sameRgb(
            dots.idleSchedule.bg,
            resolved['--theme-text-muted'],
            `${theme} idle schedule StatusDot (${dots.idleSchedule.cls})`
          );
        } finally {
          await context.close();
        }
      }
    });
  }
);

test(
  'all five status drawers match their own specified level token in all three themes',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const tokenSet = new Set([
      '--theme-card-bg',
      ...Object.values(BADGE_TOKENS).flatMap(({ bg, text }) => [bg, text]),
      ...Object.values(ALERT_TOKENS).flatMap(({ bg, text, icon }) => [bg, text, icon]),
      ...Object.values(DOT_TOKENS),
      ...Object.values(CARD_ICON_TOKENS),
      ...Object.values(GLYPH_TOKENS).flatMap(({ bg, icon }) => [bg, icon])
    ]);

    await withBrowser(async (browser) => {
      for (const theme of THEMES) {
        const { context, page } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: theme, 'management-active-section': 'status-check' },
          route: server(statusCheckAnswers(theme)),
          tab: 'management',
          shown: '.status-check-glyph',
          fixedClock: true
        });
        try {
          await page.evaluate(settle);
          if (!(await page.locator('.status-check-check-icon.icon-neutral').count())) {
            await page
              .locator('.management-content')
              .getByText('Steam', { exact: true })
              .last()
              .click();
            await page.locator('.status-check-check-icon.icon-neutral').first().waitFor();
            await page.evaluate(settle);
          }
          const resolved = await page.evaluate(resolveTokens, [...tokenSet]);
          const measured = await page.evaluate(
            ({ allLevels, fiveLevels, presenceLevel }) => {
              const host = globalThis.document.createElement('div');
              globalThis.document.body.appendChild(host);
              try {
                const badges = {};
                const alerts = {};
                const dots = {};
                const cards = {};
                const glyphs = {};
                const checkIcons = {};

                for (const level of allLevels) {
                  const badge = globalThis.document.createElement('span');
                  badge.className = `themed-badge status-badge-${level}`;
                  badge.textContent = level;
                  host.appendChild(badge);
                  const badgeStyle = globalThis.getComputedStyle(badge);
                  badges[level] = {
                    bg: badgeStyle.backgroundColor,
                    text: badgeStyle.color
                  };

                  const card = globalThis.document.createElement('div');
                  card.className = `notification-card notification-status--${level}`;
                  const cardIcon = globalThis.document.createElement('span');
                  cardIcon.className = 'notification-card__icon';
                  card.appendChild(cardIcon);
                  host.appendChild(card);
                  cards[level] = {
                    icon: globalThis.getComputedStyle(cardIcon).color
                  };
                }

                for (const level of fiveLevels) {
                  const alert = globalThis.document.createElement('div');
                  alert.className = `alert alert-${level}`;
                  const alertIcon = globalThis.document.createElement('span');
                  alertIcon.className = 'alert-icon';
                  alert.appendChild(alertIcon);
                  host.appendChild(alert);
                  const alertStyle = globalThis.getComputedStyle(alert);
                  alerts[level] = {
                    bg: alertStyle.backgroundColor,
                    text: alertStyle.color,
                    icon: globalThis.getComputedStyle(alertIcon).color
                  };

                  const dot = globalThis.document.createElement('span');
                  dot.className = `status-dot ${level}`;
                  host.appendChild(dot);
                  dots[level] = globalThis.getComputedStyle(dot).backgroundColor;

                  const glyph = globalThis.document.createElement('div');
                  glyph.className = `status-check-glyph status-check-glyph--${level}`;
                  host.appendChild(glyph);
                  const glyphStyle = globalThis.getComputedStyle(glyph);
                  glyphs[level] = {
                    bg: glyphStyle.backgroundColor,
                    icon: glyphStyle.color
                  };

                  const checkIcon = globalThis.document.createElement('span');
                  checkIcon.className = `status-check-check-icon icon-${level}`;
                  host.appendChild(checkIcon);
                  checkIcons[level] = globalThis.getComputedStyle(checkIcon).color;
                }

                const liveBlockedIcon = globalThis.document.querySelector(
                  '.status-check-check-icon.icon-neutral'
                );
                const blockedCheckIcon = liveBlockedIcon
                  ? globalThis.getComputedStyle(liveBlockedIcon).color
                  : null;

                const presenceDot = globalThis.document.createElement('span');
                presenceDot.className = `status-dot ${presenceLevel}`;
                host.appendChild(presenceDot);
                const activeDot = globalThis.getComputedStyle(presenceDot).backgroundColor;

                return {
                  badges,
                  alerts,
                  dots,
                  cards,
                  glyphs,
                  checkIcons,
                  blockedCheckIcon,
                  activeDot
                };
              } finally {
                host.remove();
              }
            },
            { allLevels: ALL_LEVELS, fiveLevels: FIVE_LEVELS, presenceLevel: PRESENCE_LEVEL.active }
          );

          sameRgb(
            measured.activeDot,
            resolved['--theme-success-indicator'],
            `${theme} presence active dot`
          );
          assert.ok(
            measured.blockedCheckIcon,
            `${theme} Status Check blocked row check icon was not rendered`
          );
          sameRgb(
            measured.blockedCheckIcon,
            resolved['--theme-text-muted'],
            `${theme} Status Check blocked row icon`
          );

          for (const level of ALL_LEVELS) {
            sameRgb(
              measured.badges[level].bg,
              resolved[BADGE_TOKENS[level].bg],
              `${theme} Badge ${level} fill`
            );
            sameRgb(
              measured.badges[level].text,
              resolved[BADGE_TOKENS[level].text],
              `${theme} Badge ${level} text`
            );
            const badgeSurface = flatten([measured.badges[level].bg, resolved['--theme-card-bg']]);
            const badgeContrast = contrastRatio(rgbOf(measured.badges[level].text), badgeSurface);
            assert.ok(
              badgeContrast >= 3,
              `${theme} Badge ${level} contrast ${badgeContrast} is below 3.0`
            );

            sameRgb(
              measured.cards[level].icon,
              resolved[CARD_ICON_TOKENS[level]],
              `${theme} notification card ${level} icon`
            );
          }

          for (const level of FIVE_LEVELS) {
            sameRgb(
              measured.alerts[level].bg,
              resolved[ALERT_TOKENS[level].bg],
              `${theme} Alert ${level} fill`
            );
            sameRgb(
              measured.alerts[level].text,
              resolved[ALERT_TOKENS[level].text],
              `${theme} Alert ${level} text`
            );
            sameRgb(
              measured.alerts[level].icon,
              resolved[ALERT_TOKENS[level].icon],
              `${theme} Alert ${level} icon`
            );

            sameRgb(
              measured.dots[level],
              resolved[DOT_TOKENS[level]],
              `${theme} StatusDot ${level} fill`
            );

            sameRgb(
              measured.glyphs[level].bg,
              resolved[GLYPH_TOKENS[level].bg],
              `${theme} Status Check glyph ${level} fill`
            );
            sameRgb(
              measured.glyphs[level].icon,
              resolved[GLYPH_TOKENS[level].icon],
              `${theme} Status Check glyph ${level} icon`
            );
            sameRgb(
              measured.checkIcons[level],
              resolved[level === 'neutral' ? '--theme-text-muted' : ALERT_TOKENS[level].icon],
              `${theme} Status Check check icon ${level}`
            );
          }

          for (const level of CHROMATIC_FIVE) {
            const dotHue = toHsb(measured.dots[level]).h;
            const cardHue = toHsb(measured.cards[level].icon).h;
            const glyphHue = toHsb(measured.glyphs[level].icon).h;
            assert.ok(
              hueDistance(dotHue, cardHue) <= 20,
              `${theme} ${level} StatusDot hue (${dotHue.toFixed(1)}) disagrees with notification card icon hue (${cardHue.toFixed(1)})`
            );
            assert.ok(
              hueDistance(cardHue, glyphHue) <= 1,
              `${theme} ${level} notification card icon hue (${cardHue.toFixed(1)}) disagrees with Status Check glyph hue (${glyphHue.toFixed(1)})`
            );
          }
        } finally {
          await context.close();
        }
      }
    });
  }
);

test(
  'live notification cards draw their level color for queued, running, completed, retained failed, and canceled runs',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    const initialRuns = () => [
      operationRunRow('q1', {
        operationType: 'cacheFileCount',
        name: 'Cache File Count',
        target: 'Counter-Strike 2',
        status: 'queued',
        percentComplete: 0,
        message: 'signalr.cacheFileCount.running'
      }),
      operationRunRow('r1', {
        operationType: 'gameRemoval',
        name: 'Game Removal',
        target: 'Fortnite',
        status: 'running',
        percentComplete: 40,
        message: 'signalr.gameRemove.starting'
      }),
      operationRunRow('c1', {
        operationType: 'serviceRemoval',
        name: 'Service Removal',
        target: 'wsus',
        status: 'running',
        percentComplete: 60,
        message: 'signalr.serviceRemove.starting.default'
      }),
      operationRunRow('f1', {
        operationType: 'logRemoval',
        name: 'Log Removal',
        target: 'riot',
        status: 'running',
        percentComplete: 30,
        message: 'signalr.logRemoval.removing'
      }),
      operationRunRow('x1', {
        operationType: 'gameRemoval',
        name: 'Game Removal',
        target: 'Elden Ring',
        status: 'running',
        percentComplete: 20,
        message: 'signalr.gameRemove.starting'
      })
    ];
    const terminalUpdates = () => [
      operationRunRow('c1', {
        operationType: 'serviceRemoval',
        name: 'Service Removal',
        target: 'wsus',
        status: 'completed',
        percentComplete: 100,
        message: 'signalr.serviceRemove.starting.default'
      }),
      operationRunRow('f1', {
        operationType: 'logRemoval',
        name: 'Log Removal',
        target: 'riot',
        status: 'failed',
        percentComplete: 30,
        message: 'signalr.logRemoval.removing',
        error: 'Permission denied',
        retained: true
      }),
      operationRunRow('x1', {
        operationType: 'gameRemoval',
        name: 'Game Removal',
        target: 'Elden Ring',
        status: 'canceled',
        percentComplete: 20,
        message: 'signalr.gameRemove.starting'
      })
    ];

    await withBrowser(async (browser) => {
      for (const theme of THEMES) {
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: theme },
          route: server(
            themeAnswers(theme, {
              '/api/operations/runs': { runs: initialRuns(), revision: 999 },
              '/api/system/schedules/notification-display-mode': { mode: 'full' }
            })
          ),
          tab: 'dashboard',
          shown: '.notification-card.notification-status--waiting',
          fixedClock: true
        });
        try {
          for (const row of terminalUpdates()) {
            hub.send('OperationUpdated', row);
          }
          await page.waitForFunction(
            () =>
              ['waiting', 'info', 'success', 'error', 'neutral'].every((level) =>
                Boolean(
                  globalThis.document.querySelector(
                    `.notification-card.notification-status--${level} .notification-card__icon`
                  )
                )
              ),
            { timeout: 10000 }
          );
          await page.evaluate(settle);
          const resolved = await page.evaluate(resolveTokens, [
            '--theme-waiting',
            '--theme-info',
            '--theme-success',
            '--theme-error',
            '--theme-text-secondary'
          ]);
          const icons = await page.evaluate(() =>
            Object.fromEntries(
              ['waiting', 'info', 'success', 'error', 'neutral'].map((level) => {
                const icon = globalThis.document.querySelector(
                  `.notification-card.notification-status--${level} .notification-card__icon`
                );
                return [level, icon ? globalThis.getComputedStyle(icon).color : null];
              })
            )
          );
          for (const level of ['waiting', 'info', 'success', 'error', 'neutral']) {
            sameRgb(
              icons[level],
              resolved[CARD_ICON_TOKENS[level]],
              `${theme} live notification card ${level} icon`
            );
          }
        } finally {
          await context.close();
        }
      }
    });
  }
);
