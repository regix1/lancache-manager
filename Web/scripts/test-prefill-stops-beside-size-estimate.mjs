import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { prefillAnswers, runningRun, runningSession, SESSION_ID } from './prefill-page.mjs';
import { GUEST, openTab, waitFor } from './tab-page.mjs';
import { english as t, fakeHub, server, settle, withBrowser } from './transpile-module.mjs';

/**
 * The stops of the built Prefill page (run `npm run build` first) while its hub is held by a size
 * estimate or a cache clear. The server runs the hub calls of one connection one after another, so
 * a held call keeps every later one waiting; the page's stops and its read of the run list go over
 * HTTP and wait for none of them. Runs only with PLAYWRIGHT_PATH set.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const HUB = 'steam-daemon';
const SESSION = `/api/${HUB}/sessions/${SESSION_ID}`;
const GAME = { appId: '10', name: 'Portal 2' };
const REMOVAL_FAILED = {
  status: 503,
  json: {
    error: 'Docker did not remove the container.',
    stageKey: 'errors.prefill.containerRemovalFailed',
    context: { service: 'Steam' }
  }
};
const REMOVAL_FAILED_TEXT = t('errors.prefill.containerRemovalFailed', { service: 'Steam' });
const GONE = { status: 404, json: { error: 'Session not found' } };

const runNamed = (runId, fields = {}) => {
  const run = { ...runningRun(), runId, scheduleName: runId, ...fields };
  return { ...run, snapshot: { ...run.snapshot, operationId: runId } };
};

/**
 * One signed-in Steam session and its server. `held` names the hub call that is never answered, and
 * `ends` gives the answers to End session in order (a plain 200 when it runs out).
 */
const prefillServer = ({ held, ends = [], account = {} } = {}) => {
  const base = prefillAnswers();
  const never = deferred().promise;
  const page = { runs: [], requests: [], held: false, hub: null, answerEnd: null };
  const shown = () => ({ ...runningSession(), runs: page.runs });
  const slow = (name, answer) => {
    if (name !== held) return answer;
    page.held = true;
    return never;
  };
  const results = {
    get GetMySessions() {
      return [shown()];
    },
    get SubscribeToSessionAsync() {
      page.hub.send('SessionSubscribed', shown());
      return null;
    },
    get GetSelectedAppsStatusAsync() {
      return slow('GetSelectedAppsStatusAsync', {
        totalDownloadSize: 5000,
        apps: [{ ...GAME, downloadSize: 5000, isUpToDate: false }]
      });
    },
    get ClearCacheAsync() {
      return slow('ClearCacheAsync', { success: true });
    }
  };
  page.listRuns = (runs) => {
    page.runs = runs;
    page.hub.send('DaemonSessionUpdated', shown());
  };
  page.endSession = () =>
    page.hub.send('SessionEnded', {
      sessionId: SESSION_ID,
      reason: 'User ended session',
      reasonKey: 'signalr.prefillSession.endedByUser'
    });

  const posts = {
    [`${SESSION}/cache-status`]: { upToDateAppIds: [], outdatedAppIds: ['10'], unknownAppIds: [] },
    [`${SESSION}/selected-apps`]: { message: 'Apps selected', count: 1 }
  };
  const serve = server({
    ...base,
    '/api/auth/status': { ...base['/api/auth/status'], ...account },
    [`${SESSION}/games`]: [GAME]
  });
  let hubReady = null;
  page.route = async (route) => {
    const request = route.request();
    hubReady ??= fakeHub(request.frame().page(), HUB, results);
    page.hub = await hubReady;
    const { pathname } = new URL(request.url());
    const method = request.method();
    if (method === 'GET' && pathname === `${SESSION}/runs`)
      return route.fulfill({ json: page.runs });
    if (method === 'POST' && posts[pathname]) return route.fulfill({ json: posts[pathname] });
    if (method === 'POST' && pathname === `${SESSION}/prefill`) {
      page.runs = [...page.runs, runNamed('run-1')];
      return route.fulfill({ json: { success: true, runId: 'run-1' } });
    }
    if (method === 'GET' || !pathname.startsWith(SESSION)) return serve(route);
    page.requests.push(`${method} ${pathname.slice(SESSION.length)}`);
    if (method !== 'DELETE') return route.fulfill({ status: 200, body: '' });
    if (page.answerEnd) await page.answerEnd.promise;
    return route.fulfill(ends.shift() ?? { status: 200, body: '' });
  };
  return page;
};

const openPrefill = (browser, prefill) =>
  openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'lancache-selected-service': 'steam' },
    route: prefill.route,
    tab: 'prefill',
    shown: '.prefill-end-session'
  });

const click = (page, name) => page.getByRole('button', { name, exact: true }).first().click();

const startEstimate = async (page) => {
  await click(page, t('prefill.commands.select-apps.label'));
  const dialog = page.locator('[role="dialog"]');
  await dialog.getByText(GAME.name).first().click();
  await dialog.getByRole('button', { name: t('prefill.gameSelection.saveSelection') }).click();
  await dialog.waitFor({ state: 'detached' });
};
const startClear = (page) =>
  page
    .getByRole('button', { name: t('prefill.commands.clear-temp.label') })
    .first()
    .click();

const HOLDS = [
  ['a size estimate', 'GetSelectedAppsStatusAsync', startEstimate],
  ['a cache clear', 'ClearCacheAsync', startClear]
];
const STOPS = [
  ['Cancel run', t('prefill.runs.cancel', { name: 'run-1' }), 'POST /runs/run-1/cancel'],
  ['End', t('prefill.runs.endRun', { name: 'run-2' }), 'POST /runs/run-2/end-reconnecting'],
  ['End session', t('prefill.endSession'), 'DELETE ']
];

for (const [label, held, start] of HOLDS) {
  for (const [stop, button, request] of STOPS) {
    test(`${stop} goes out at once while ${label} runs`, runsIfPlaywright, () =>
      withBrowser(async (browser) => {
        const prefill = prefillServer({ held });
        const { context, page } = await openPrefill(browser, prefill);
        try {
          await start(page);
          await waitFor(() => prefill.held, `${label} never started`);
          prefill.listRuns([runNamed('run-1'), runNamed('run-2', { recovering: true })]);
          await click(page, button);
          await waitFor(
            () => prefill.requests.includes(request),
            `${stop} did not go out while the hub holds ${held}`
          );
        } finally {
          await context.close();
        }
      })
    );
  }
}

test(
  'a preset started while a size estimate runs frees the command buttons',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const prefill = prefillServer({ held: 'GetSelectedAppsStatusAsync' });
      const { context, page } = await openPrefill(browser, prefill);
      try {
        await startEstimate(page);
        await waitFor(() => prefill.held, 'the size estimate never started');
        const preset = page
          .getByRole('button', { name: t('prefill.commands.prefill-top.label') })
          .first();
        await preset.click();
        await page.getByRole('button', { name: t('prefill.confirm.yesContinue') }).click();
        await waitFor(() => prefill.runs.length === 1, 'the preset never started');
        await page.evaluate(settle);
        await waitFor(
          () => preset.isEnabled(),
          'the command buttons stay off while the hub holds the size estimate'
        );
      } finally {
        await context.close();
      }
    })
);

/** How often the page draws `text`; the copy for screen readers in a notification card does not count. */
const count = (page, text) => page.getByText(text).and(page.locator(':not(.sr-only)')).count();
const FAILED = t('prefill.errors.endSessionFailed');

test(
  'a second End session is ignored while the first is out, and a 404 shows no notice',
  runsIfPlaywright,
  () =>
    withBrowser(async (browser) => {
      const prefill = prefillServer({ ends: [{ status: 200, body: '' }, GONE] });
      prefill.answerEnd = deferred();
      const { context, page } = await openPrefill(browser, prefill);
      try {
        await click(page, t('prefill.endSession'));
        await click(page, t('prefill.endSession'));
        await page.evaluate(settle);
        assert.deepEqual(prefill.requests, ['DELETE '], 'the second click sent a request');
        const firstAnswered = page.waitForResponse(
          (response) => response.request().method() === 'DELETE'
        );
        prefill.answerEnd.resolve();
        await firstAnswered;
        await page.evaluate(settle);
        await click(page, t('prefill.endSession'));
        await waitFor(
          () => prefill.requests.length === 2,
          'the click after the answer sent no request'
        );
        await page.locator('.prefill-end-session').waitFor({ state: 'detached' });
        await page.evaluate(settle);
        assert.equal(await count(page, FAILED), 0, 'the 404 shows a notice');
        assert.equal(await count(page, GONE.json.error), 0, 'the 404 shows a notice');
        prefill.endSession();
        await page.evaluate(settle);
        assert.equal(await page.locator('.prefill-end-session').count(), 0);
        assert.equal(await count(page, FAILED), 0, 'the late push shows a notice');
        assert.equal(await count(page, GONE.json.error), 0, 'the late push shows a notice');
      } finally {
        await context.close();
      }
    })
);

for (const [who, account, notice] of [
  ['an admin', {}, '.notification-card'],
  ['a guest', GUEST, '.prefill-log-card']
]) {
  test(
    `${who} reads once why the container was not removed, and can end the session again`,
    runsIfPlaywright,
    () =>
      withBrowser(async (browser) => {
        const prefill = prefillServer({ ends: [REMOVAL_FAILED], account });
        const { context, page } = await openPrefill(browser, prefill);
        try {
          await click(page, t('prefill.endSession'));
          await page.getByText(REMOVAL_FAILED_TEXT).first().waitFor();
          await page.evaluate(settle);
          assert.equal(await count(page, REMOVAL_FAILED_TEXT), 1);
          assert.equal(await page.locator(notice, { hasText: REMOVAL_FAILED_TEXT }).count(), 1);
          assert.equal(await count(page, FAILED), 0);
          await click(page, t('prefill.endSession'));
          await waitFor(() => prefill.requests.length === 2, 'the retry sent no request');
        } finally {
          await context.close();
        }
      })
  );
}

for (const [order, closesFirst] of [
  ['the session ends and the hub closes before the answer', true],
  ['the answer comes before the session ends and the hub closes', false]
]) {
  test(
    `End session: ${order}: the page goes back to its start with no notice`,
    runsIfPlaywright,
    () =>
      withBrowser(async (browser) => {
        const prefill = prefillServer();
        prefill.answerEnd = deferred();
        const { context, page } = await openPrefill(browser, prefill);
        const end = async () => {
          prefill.endSession();
          await prefill.hub.close();
          await page.locator('.prefill-end-session').waitFor({ state: 'detached' });
        };
        try {
          await click(page, t('prefill.endSession'));
          await waitFor(() => prefill.requests.length === 1, 'End session sent no request');
          if (closesFirst) await end();
          const answered = page.waitForResponse(
            (response) => response.request().method() === 'DELETE'
          );
          prefill.answerEnd.resolve();
          await answered;
          await page.evaluate(settle);
          if (!closesFirst) await end();
          await page.evaluate(settle);
          assert.equal(await count(page, FAILED), 0, 'an error for a session that ended');
          assert.equal(await count(page, t('prefill.log.connectionLostReconnecting')), 0);
          assert.equal(await count(page, t('prefill.errors.failedConnect')), 0);
        } finally {
          await context.close();
        }
      })
  );
}
