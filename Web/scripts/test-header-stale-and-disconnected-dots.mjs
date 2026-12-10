import assert from 'node:assert/strict';
import test from 'node:test';
import { adminAnswers, buildBatch } from './live-refetch-harness.mjs';
import { desktopDots, openTab, readTooltipOnFocus } from './tab-page.mjs';
import { server, settle, withBrowser } from './transpile-module.mjs';

// The header's stale-data and disconnected dots in the built app (run `npm run build` first): each
// is drawn still, in its own tone, can be reached with the Tab key from the start of the header,
// shows a visible focus ring, and opens its tooltip on focus.

const DESKTOP_DOTS = 'header .hidden.md\\:flex .header-status-dot-trigger';
const STALE_TOOLTIP = 'Some dashboard data could not be refreshed. Showing the last good values.';
const DISCONNECTED_TOOLTIP = 'API Status: Disconnected - Unable to connect to backend services';

// The focus ring is asserted inside readTooltipOnFocus.
const readDotOnFocus = async (page) => {
  const trigger = desktopDots(page);
  assert.equal(await trigger.count(), 1, 'one header dot drawn');
  const tooltip = await readTooltipOnFocus(page, trigger);
  const look = await trigger.evaluate((el) => {
    const dot = el.querySelector('.status-dot');
    return {
      tone: ['warning', 'error'].filter((tone) => dot.classList.contains(tone)),
      animationName: globalThis.getComputedStyle(dot).animationName
    };
  });
  return { ...look, tooltip };
};

const assertDot = (dot, { tone, tooltip }, where) => {
  assert.deepEqual(dot.tone, [tone], `${where}: dot tone`);
  assert.equal(dot.animationName, 'none', `${where}: dot moves at rest`);
  assert.equal(dot.tooltip, tooltip, `${where}: tooltip on focus`);
};

test(
  'the stale-data dot is still, warning-toned, reachable by Tab and says its tooltip on focus',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      const batch = buildBatch({ servicesCount: 3, downloadsCount: 2, gamesCount: 1 });
      const stub = { ...adminAnswers, '/api/dashboard/batch': batch };
      const { context, page, hub } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server(stub),
        tab: 'dashboard',
        shown: 'header',
        fixedClock: true
      });
      try {
        await hub.handshakesReach(1);
        await page.evaluate(settle);
        assert.equal(await desktopDots(page).count(), 0, 'no dot while every section loads');

        // A refresh whose services section fails keeps the earlier figures on screen as stale.
        stub['/api/dashboard/batch'] = { ...batch, services: null };
        hub.send('DownloadsRefresh', {});
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        assertDot(
          await readDotOnFocus(page),
          { tone: 'warning', tooltip: STALE_TOOLTIP },
          'stale-data dot'
        );
      } finally {
        await context.close();
      }
    });
  }
);

test(
  'the disconnected dot is still, error-toned, reachable by Tab and says its tooltip on focus',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      // With sign-in turned off and no session, the app is drawn and the live connection is never
      // opened, which is the state the header reports as disconnected.
      const { context, page } = await openTab(browser, {
        width: 1440,
        language: 'en',
        route: server({
          ...adminAnswers,
          '/api/auth/status': {
            ...adminAnswers['/api/auth/status'],
            isAuthenticated: false,
            authenticationEnabled: false
          },
          '/api/dashboard/batch': buildBatch({ servicesCount: 3, downloadsCount: 2, gamesCount: 1 })
        }),
        tab: 'dashboard',
        shown: DESKTOP_DOTS,
        fixedClock: true
      });
      try {
        await page.evaluate(settle);
        assertDot(
          await readDotOnFocus(page),
          { tone: 'error', tooltip: DISCONNECTED_TOOLTIP },
          'disconnected dot'
        );
      } finally {
        await context.close();
      }
    });
  }
);
