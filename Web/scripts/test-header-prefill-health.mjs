import assert from 'node:assert/strict';
import test from 'node:test';
import { withBrowser, server, settle } from './transpile-module.mjs';
import { desktopDots, openTab, readTooltipOnFocus, waitFor } from './tab-page.mjs';
import { adminAnswers, dashboardBatch } from './live-refetch-harness.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { sessionNamed } from './prefill-page.mjs';
import { toHsb } from './contrast.mjs';

const makeSession = (id, overrides = {}) => ({
  ...sessionNamed(id, 'Active'),
  userId: '00000000-0000-0000-0000-000000000001',
  containerName: `prefill-${id}`,
  authState: 'Authenticated',
  createdAt: '2026-12-08T10:00:00Z',
  expiresAt: '2026-12-08T14:00:00Z',
  lastSeenAt: '2026-12-08T11:59:00Z',
  platform: 'Steam',
  isPersistent: true,
  needsRelogin: false,
  health: 'Running',
  ...overrides
});

const baseAnswers = ({ theme = 'dark-default', guest = false, activeSessions = [] } = {}) => ({
  ...adminAnswers,
  '/api/dashboard/batch': dashboardBatch(),
  '/api/prefill-admin/sessions/active': activeSessions,
  '/api/prefill-admin/sessions': {
    sessions: [],
    totalCount: 0,
    page: 1,
    pageSize: 20
  },
  '/api/prefill-admin/bans': [],
  '/api/prefill-admin/persistent-containers': [],
  '/api/user-preferences': {
    ...adminAnswers['/api/user-preferences'],
    selectedTheme: theme
  },
  ...(guest
    ? {
        '/api/auth/status': {
          ...adminAnswers['/api/auth/status'],
          sessionType: 'guest',
          isMainAdmin: false
        }
      }
    : {})
});

const assertLinesSayEachFactOnce = (text) => {
  const lines = text
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean);
  assert.equal(new Set(lines).size, lines.length, `duplicate tooltip line in: ${text}`);
  for (const line of lines) {
    const lower = line.toLowerCase();
    assert.ok(
      (lower.match(/\bstalled\b/g) ?? []).length <= 1,
      `repeated stalled status in: ${line}`
    );
    assert.ok((lower.match(/\bfailed\b/g) ?? []).length <= 1, `repeated failed status in: ${line}`);
    assert.ok(
      (lower.match(/\bneeds sign-in\b/g) ?? []).length <= 1,
      `repeated sign-in status in: ${line}`
    );
  }
};

test(
  'header prefill health dots, tooltips, keyboard focus, guest isolation, push ordering, failure recovery and layout',
  { skip: !process.env.PLAYWRIGHT_PATH },
  async () => {
    await withBrowser(async (browser) => {
      // 1. No dot when no containers or only healthy Running containers
      {
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: server(
            baseAnswers({ activeSessions: [makeSession('healthy-1', { health: 'Running' })] })
          ),
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await page.evaluate(settle);
        assert.equal(await desktopDots(page).count(), 0);
        await context.close();
      }

      // 2. Guest never requests active sessions and shows only connection dots
      {
        let activeRequests = 0;
        const base = server(baseAnswers({ guest: true }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              activeRequests += 1;
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await page.evaluate(settle);
        assert.equal(activeRequests, 0, 'guest must not request active prefill sessions');
        assert.equal(await desktopDots(page).count(), 0);
        await context.close();
      }

      // 3. Each health state, all 5 service names, Tab reachability, focus ring, no animation, distinct HSB brightness, single-fact tooltip
      for (const theme of ['dark-default', 'light-default']) {
        const fiveServices = [
          makeSession('s-steam', { platform: 'Steam', health: 'Stalled' }),
          makeSession('s-epic', { platform: 'Epic', health: 'NeedsSignIn' }),
          makeSession('s-xbox', { platform: 'Xbox', health: 'Stalled' }),
          makeSession('s-bnet', { platform: 'battlenet', health: 'Stalled' }),
          makeSession('s-riot', { platform: 'riot', health: 'Stalled' })
        ];
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: theme },
          route: server(baseAnswers({ theme, activeSessions: fiveServices })),
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        await page.evaluate(settle);

        assert.equal(await desktopDots(page).count(), 1);
        const warningDot = desktopDots(page).first().locator('.status-dot');
        assert.ok(await warningDot.evaluate((el) => el.classList.contains('warning')));
        const warningStyle = await warningDot.evaluate((el) => ({
          bg: globalThis.getComputedStyle(el).backgroundColor,
          animationName: globalThis.getComputedStyle(el).animationName
        }));
        assert.equal(warningStyle.animationName, 'none', 'warning dot must not animate at rest');

        const warningText = await readTooltipOnFocus(page, desktopDots(page).first());
        assertLinesSayEachFactOnce(warningText);
        assert.match(warningText, /Steam prefill: stalled/);
        assert.match(warningText, /Epic Games prefill: needs sign-in/);
        assert.match(warningText, /Xbox prefill: stalled/);
        assert.match(warningText, /Battle\.net prefill: stalled/);
        assert.match(warningText, /Riot prefill: stalled/);

        // Promote Xbox to Failed via live push -> dot switches to error tone, brightness differs from warning
        hub.send(
          'XboxDaemonSessionUpdated',
          makeSession('s-xbox', { platform: 'Xbox', status: 'Failed', health: 'Failed' })
        );
        await page.waitForFunction(() =>
          Boolean(globalThis.document.querySelector('header .hidden.md\\:flex .status-dot.error'))
        );
        const errorDot = desktopDots(page).first().locator('.status-dot');
        const errorStyle = await errorDot.evaluate((el) => ({
          bg: globalThis.getComputedStyle(el).backgroundColor,
          animationName: globalThis.getComputedStyle(el).animationName
        }));
        assert.equal(errorStyle.animationName, 'none', 'error dot must not animate at rest');
        const warningHsb = toHsb(warningStyle.bg);
        const errorHsb = toHsb(errorStyle.bg);
        assert.ok(
          Math.abs(warningHsb.b - errorHsb.b) >= 1,
          `expected warning and error HSB brightness to differ in ${theme}: warning=${warningHsb.b.toFixed(1)}, error=${errorHsb.b.toFixed(1)}`
        );

        const errorText = await readTooltipOnFocus(page, desktopDots(page).first());
        assertLinesSayEachFactOnce(errorText);
        assert.match(errorText, /Xbox prefill: failed/);
        await context.close();
      }

      // 4. Connection reconnecting dot is also Tab-reachable and opens its tooltip on focus
      {
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: server(baseAnswers({ activeSessions: [] })),
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await page.route('http://lancache.test/hubs/downloads/negotiate**', (r) => r.abort());
        hub.drop();
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        const text = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.match(text, /Reconnecting/);
        await context.close();
      }

      // 5. Unlisted Updated and Terminated pushes with no fetch in flight are ignored
      {
        let activeRequests = 0;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              activeRequests += 1;
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(() => activeRequests >= 1, 'read 1 of the active sessions never came');
        await page.evaluate(settle);
        const countAfterMount = activeRequests;

        hub.send(
          'DaemonSessionUpdated',
          makeSession('other-account-session', { health: 'Failed', status: 'Failed' })
        );
        hub.send('DaemonSessionTerminated', {
          sessionId: 'other-account-session',
          reason: 'stopped'
        });
        await page.evaluate(settle);
        assert.equal(activeRequests, countAfterMount, 'unlisted pushes must not trigger a refetch');
        assert.equal(await desktopDots(page).count(), 0, 'unlisted push must not draw a dot');
        await context.close();
      }

      // 6. Created refetches; Created for an id omitted by the answer draws nothing
      {
        let activeRequests = 0;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              activeRequests += 1;
              return route.fulfill({ json: [] });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(() => activeRequests >= 1, 'read 1 of the active sessions never came');
        await page.evaluate(settle);
        const before = activeRequests;

        hub.send(
          'DaemonSessionCreated',
          makeSession('hidden-other-user', { health: 'NeedsSignIn' })
        );
        await page.waitForFunction(() => true);
        await waitFor(() => activeRequests >= before + 1, 'Created must refetch active sessions');
        await page.waitForTimeout(250);
        await page.evaluate(settle);
        assert.equal(activeRequests, before + 1, 'Created must refetch active sessions');
        assert.equal(
          await desktopDots(page).count(),
          0,
          'Created session omitted by GET sessions/active must draw nothing'
        );
        await context.close();
      }

      // 7. Created -> held GET -> Updated(NeedsSignIn) -> held GET answers Running => NeedsSignIn shows
      //    Also: held GET -> Updated(NeedsSignIn) for not-yet-listed id -> answer lists Running => NeedsSignIn shows
      {
        let requestNum = 0;
        let heldGet = null;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              requestNum += 1;
              if (requestNum === 1) {
                heldGet = deferred();
                const answer = await heldGet.promise;
                return route.fulfill({ json: answer });
              }
              if (requestNum === 2) {
                heldGet = deferred();
                const answer = await heldGet.promise;
                return route.fulfill({ json: answer });
              }
              return route.fulfill({ json: [] });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(() => requestNum >= 1, 'read 1 of the active sessions never came');
        // Case 7a: Updated arrives during initial held GET for id not yet listed
        hub.send(
          'EpicDaemonSessionUpdated',
          makeSession('s-unlisted-during-load', { platform: 'Epic', health: 'NeedsSignIn' })
        );
        await page.waitForTimeout(50);
        heldGet.resolve([
          makeSession('s-unlisted-during-load', { platform: 'Epic', health: 'Running' })
        ]);
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        const textA = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.match(textA, /Epic Games prefill: needs sign-in/);

        // Case 7b: Created -> held GET #2 -> Updated(NeedsSignIn) -> answer lists Running => NeedsSignIn shows
        hub.send(
          'DaemonSessionCreated',
          makeSession('s-created-then-updated', { platform: 'Steam', health: 'Running' })
        );
        await waitFor(() => requestNum >= 2, 'read 2 of the active sessions never came');
        hub.send(
          'DaemonSessionUpdated',
          makeSession('s-created-then-updated', { platform: 'Steam', health: 'NeedsSignIn' })
        );
        await page.waitForTimeout(50);
        heldGet.resolve([
          makeSession('s-created-then-updated', { platform: 'Steam', health: 'Running' })
        ]);
        await page
          .locator('header .hidden.md\\:flex')
          .getByRole('img', { name: /Steam prefill: needs sign-in/ })
          .waitFor({ timeout: 5000 });
        const textB = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.match(textB, /Steam prefill: needs sign-in/);
        await context.close();
      }

      // 8. Created -> Terminated before held answer that still lists it => answer draws nothing, second fetch runs
      {
        let requestNum = 0;
        let heldSecond = null;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              requestNum += 1;
              if (requestNum === 1) return route.fulfill({ json: [] });
              if (requestNum === 2) {
                heldSecond = deferred();
                const answer = await heldSecond.promise;
                return route.fulfill({ json: answer });
              }
              return route.fulfill({ json: [] });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(() => requestNum >= 1, 'read 1 of the active sessions never came');
        await page.evaluate(settle);

        hub.send('DaemonSessionCreated', makeSession('s-short-lived', { health: 'Stalled' }));
        await waitFor(() => requestNum >= 2, 'read 2 of the active sessions never came');
        await page.waitForTimeout(100);
        assert.equal(requestNum, 2);
        hub.send('DaemonSessionTerminated', { sessionId: 's-short-lived', reason: 'stopped' });
        await waitFor(() => requestNum >= 3, 'Terminated on held id must start a second fetch');
        await page.waitForTimeout(100);
        assert.equal(requestNum, 3, 'Terminated on held id must start a second fetch');
        heldSecond.resolve([makeSession('s-short-lived', { health: 'Stalled' })]);
        await page.evaluate(settle);
        assert.equal(
          await desktopDots(page).count(),
          0,
          'aborted held answer for created-then-terminated session must draw nothing'
        );
        await context.close();
      }

      // 9. Terminated and Updated during a held refetch on already-drawn sessions
      {
        let requestNum = 0;
        let heldRefetch = null;
        const initial = [
          makeSession('s-keep', { platform: 'Steam', health: 'Running' }),
          makeSession('s-end', { platform: 'Xbox', health: 'Stalled' })
        ];
        const base = server(baseAnswers({ activeSessions: initial }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              requestNum += 1;
              if (requestNum === 1) return route.fulfill({ json: initial });
              if (requestNum === 2) {
                heldRefetch = deferred();
                const answer = await heldRefetch.promise;
                return route.fulfill({ json: answer });
              }
              return route.fulfill({
                json: [makeSession('s-keep', { platform: 'Steam', health: 'Running' })]
              });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });

        // Start refetch via Created, then update s-keep to Stalled and terminate s-end while refetch is held
        hub.send('DaemonSessionCreated', makeSession('s-trigger', { health: 'Running' }));
        await waitFor(() => requestNum >= 2, 'Created must refetch active sessions');
        await page.waitForTimeout(100);
        assert.equal(requestNum, 2);
        hub.send(
          'DaemonSessionUpdated',
          makeSession('s-keep', { platform: 'Steam', health: 'Stalled' })
        );
        hub.send('XboxDaemonSessionTerminated', { sessionId: 's-end', reason: 'stopped' });
        await waitFor(() => requestNum >= 3, 'read 3 of the active sessions never came');
        await desktopDots(page).first().waitFor({ state: 'detached', timeout: 5000 });
        // Release old refetch (request 2) that still listed s-end
        heldRefetch.resolve(initial);
        await page.evaluate(settle);
        // Request 3 answered with s-keep Running, then push during request 3? Wait: push landed BEFORE request 3!
        // Verify s-end is gone (not undone by request 2), and now test Updated DURING a held refetch:
        assert.equal(
          await desktopDots(page).count(),
          0,
          's-end must not be restored by superseded refetch'
        );
        await context.close();
      }

      // 9b. Updated landing DURING a held refetch is kept over the refetch's answer
      {
        let requestNum = 0;
        let heldRefetch = null;
        const initial = [makeSession('s-live', { platform: 'Steam', health: 'Running' })];
        const base = server(baseAnswers({ activeSessions: initial }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              requestNum += 1;
              if (requestNum === 1) return route.fulfill({ json: initial });
              heldRefetch = deferred();
              const answer = await heldRefetch.promise;
              return route.fulfill({ json: answer });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(() => requestNum >= 1, 'read 1 of the active sessions never came');
        await page.evaluate(settle);

        hub.send('DaemonSessionCreated', makeSession('s-other', { health: 'Running' }));
        await waitFor(() => requestNum >= 2, 'read 2 of the active sessions never came');
        hub.send(
          'DaemonSessionUpdated',
          makeSession('s-live', { platform: 'Steam', health: 'Stalled' })
        );
        await page.waitForTimeout(50);
        const answered = page.waitForResponse(
          (response) => new URL(response.url()).pathname === '/api/prefill-admin/sessions/active'
        );
        heldRefetch.resolve([makeSession('s-live', { platform: 'Steam', health: 'Running' })]);
        await answered;
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        await page.evaluate(settle);

        assert.equal(await desktopDots(page).count(), 1);
        const text = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.match(text, /Steam prefill: stalled/);
        await context.close();
      }

      // 10. With Prefill Sessions page and Header both mounted, Created and Terminated keep separate push-ordering state
      {
        let activeRequests = 0;
        let afterCreated = false;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: {
            selectedTheme: 'dark-default',
            'management-active-section': 'prefill-sessions'
          },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              activeRequests += 1;
              return route.fulfill({
                json: afterCreated
                  ? [makeSession('s-shared', { platform: 'Steam', health: 'Stalled' })]
                  : []
              });
            }
            return base(route);
          },
          tab: 'management',
          shown: '.prefill-sessions-section',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(
          () => activeRequests >= 2,
          'the header and the sessions section did not both read'
        );
        await page.evaluate(settle);
        const before = activeRequests;
        assert.ok(
          before >= 2,
          `expected both header and PrefillSessionsSection to fetch on mount, got ${before}`
        );

        afterCreated = true;
        hub.send(
          'DaemonSessionCreated',
          makeSession('s-shared', { platform: 'Steam', health: 'Stalled' })
        );
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        assert.ok(
          activeRequests > before,
          'header must refetch on Created while PrefillSessionsSection is mounted'
        );
        const tip = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.match(tip, /Steam prefill: stalled/);

        // Terminated makes both Header and PrefillSessionsSection refetch independently without interfering
        const beforeTerminate = activeRequests;
        afterCreated = false;
        hub.send('DaemonSessionTerminated', { sessionId: 's-shared', reason: 'stopped' });
        await page.waitForFunction(
          () =>
            globalThis.document.querySelectorAll(
              'header .hidden.md\\:flex .header-status-dot-trigger'
            ).length === 0
        );
        await waitFor(
          () => activeRequests >= beforeTerminate + 2,
          'the header and the sessions section did not both read after Terminated'
        );
        assert.ok(
          activeRequests >= beforeTerminate + 2,
          `expected both header and PrefillSessionsSection to refetch on Terminated, got ${activeRequests - beforeTerminate}`
        );
        await context.close();
      }

      // 11. Initial GET answers 500 -> unknown dot shows -> Updated(Failed) for unlisted id triggers refetch -> error dot shows and unknown dot leaves
      {
        let requestNum = 0;
        let heldSecond = null;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              requestNum += 1;
              if (requestNum === 1) {
                return route.fulfill({ status: 500, json: { error: 'Database unavailable' } });
              }
              heldSecond = deferred();
              const answer = await heldSecond.promise;
              return route.fulfill({ json: answer });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        assert.equal(await desktopDots(page).count(), 1);
        const unknownText = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.equal(
          unknownText,
          'Prefill session health is unknown: the session list did not load.'
        );

        // Updated push for unlisted id while error holds starts a second fetch; unknown dot stays until it answers
        hub.send(
          'DaemonSessionUpdated',
          makeSession('s-after-500', { platform: 'Steam', status: 'Failed', health: 'Failed' })
        );
        await waitFor(
          () => requestNum >= 2,
          'Updated push while error holds must start a second fetch'
        );
        await page.waitForTimeout(100);
        assert.equal(requestNum, 2, 'Updated push while error holds must start a second fetch');
        assert.equal(
          await desktopDots(page).count(),
          1,
          'unknown dot stays while second fetch is in flight'
        );

        heldSecond.resolve([
          makeSession('s-after-500', { platform: 'Steam', status: 'Failed', health: 'Failed' })
        ]);
        await page.waitForFunction(() =>
          Boolean(globalThis.document.querySelector('header .hidden.md\\:flex .status-dot.error'))
        );
        assert.equal(
          await desktopDots(page).count(),
          1,
          'unknown dot must leave once refetch succeeds'
        );
        const failedText = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.equal(failedText, 'Steam prefill: failed');
        await context.close();
      }

      // 12. Two fetches started, older one fails after newer one started, Updated lands before newer answer -> push is held and applied
      {
        let requestNum = 0;
        let heldFirst = null;
        let heldSecond = null;
        const base = server(baseAnswers({ activeSessions: [] }));
        const { context, page, hub } = await openTab(browser, {
          width: 1440,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: async (route) => {
            if (new URL(route.request().url()).pathname === '/api/prefill-admin/sessions/active') {
              requestNum += 1;
              if (requestNum === 1) {
                heldFirst = deferred();
                await heldFirst.promise;
                return route.fulfill({ status: 500, json: { error: 'Older failure' } });
              }
              heldSecond = deferred();
              const answer = await heldSecond.promise;
              return route.fulfill({ json: answer });
            }
            return base(route);
          },
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await waitFor(() => requestNum >= 1, 'read 1 of the active sessions never came');
        await page.waitForTimeout(100);
        assert.equal(requestNum, 1);

        // Start newer fetch #2 via Created
        hub.send(
          'DaemonSessionCreated',
          makeSession('s-race', { platform: 'Steam', health: 'Running' })
        );
        await waitFor(() => requestNum >= 2, 'read 2 of the active sessions never came');
        await page.waitForTimeout(100);
        assert.equal(requestNum, 2);

        // Older fetch #1 fails with 500 AFTER fetch #2 started
        heldFirst.resolve();
        await page.waitForTimeout(100);
        assert.equal(
          await desktopDots(page).count(),
          0,
          'older failed fetch must not show unknown dot'
        );

        // Updated push lands before fetch #2 answers
        hub.send(
          'DaemonSessionUpdated',
          makeSession('s-race-2', { platform: 'Epic', health: 'NeedsSignIn' })
        );
        await page.waitForTimeout(50);

        // Fetch #2 answers listing s-race-2 as Running -> held Updated(NeedsSignIn) must win
        heldSecond.resolve([makeSession('s-race-2', { platform: 'Epic', health: 'Running' })]);
        await desktopDots(page).first().waitFor({ state: 'visible', timeout: 5000 });
        const text = await readTooltipOnFocus(page, desktopDots(page).first());
        assert.equal(text, 'Epic Games prefill: needs sign-in');
        await context.close();
      }

      // 13. 320 px phone viewport: no horizontal overflow and mobile worst-of dot shows
      {
        const { context, page, hub } = await openTab(browser, {
          width: 320,
          language: 'en',
          stored: { selectedTheme: 'dark-default' },
          route: server(
            baseAnswers({
              activeSessions: [
                makeSession('s-mobile', { platform: 'Steam', status: 'Failed', health: 'Failed' })
              ]
            })
          ),
          tab: 'dashboard',
          shown: 'header',
          fixedClock: true
        });
        await hub.handshakesReach(1);
        await page.evaluate(settle);
        const metrics = await page.evaluate(() => {
          const header = globalThis.document.querySelector('header');
          return {
            viewport: globalThis.innerWidth,
            docOverflow:
              globalThis.document.documentElement.scrollWidth >
              globalThis.document.documentElement.clientWidth,
            headerOverflow: header ? header.scrollWidth > header.clientWidth : false
          };
        });
        assert.equal(metrics.viewport, 320);
        assert.equal(
          metrics.docOverflow,
          false,
          'document must not overflow horizontally at 320 px'
        );
        assert.equal(
          metrics.headerOverflow,
          false,
          'header must not overflow horizontally at 320 px'
        );
        const mobileTrigger = page
          .locator('header .md\\:hidden .header-status-dot-trigger')
          .first();
        await mobileTrigger.waitFor({ state: 'visible', timeout: 5000 });
        const mobileDot = mobileTrigger.locator('.status-dot.connection-dot');
        assert.ok(await mobileDot.evaluate((el) => el.classList.contains('error')));
        const mobileTip = await readTooltipOnFocus(page, mobileTrigger);
        assert.equal(mobileTip, 'Steam prefill: failed');
        await context.close();
      }
    });
  }
);
