import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { answers, openTab } from './tab-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

// Management > Status Check while a check runs, in the built app (run `npm run build` first) with
// every API answer faked. A Cancel button beside Run Check stops the run: one POST per run, busy
// until the canceled result arrives, the canceled note when it does, and "Failed to cancel
// operation" in the card's red box when the request fails. The cancel state belongs to one run, so
// a lost result, an "already finished" answer, or a run another browser started while this tab was
// offline leaves the next run's Cancel idle. Runs only with PLAYWRIGHT_PATH set to a
// playwright-core install whose Chromium is downloaded.

const t = translator('en');
const keys = 'management.sections.statusCheck';
const runA = '00000000-0000-0000-0000-00000000000a';
const runB = '00000000-0000-0000-0000-00000000000b';
const canceledText = t('signalr.statusCheck.canceled');
const cancelFailedText = t('common.notifications.cancelOperationFailed');
const shotFolder = process.env.INTEGRATION_UI_OUTPUT;

const statusOf = (operationId) => ({
  lastResult: null,
  domainsSource: null,
  isRunning: operationId !== null,
  operationId,
  resolverMode: 'auto'
});

const canceledEnd = (operationId) => ({
  operationId,
  success: false,
  error: 'canceled',
  result: null,
  stageKey: 'signalr.statusCheck.canceled',
  context: null,
  canceled: true
});

/**
 * Opens Status Check with `operationId` running (or idle for null) in `theme` at `width`. The
 * status GET answers from `state.status`, Run answers `state.nextRun`, and each cancel POST is
 * recorded in `state.cancels` and answered by `state.cancelReply(id)` ({ status, json }).
 */
const openStatusCheck = async (browser, { width = 1440, theme = 'dark-default', operationId }) => {
  const base = answers();
  const state = {
    status: statusOf(operationId),
    statusReads: 0,
    nextRun: null,
    runs: 0,
    cancels: [],
    cancelReply: async () => ({ status: 200, json: {} })
  };
  const rest = server({
    ...base,
    '/api/user-preferences': {
      ...base['/api/user-preferences'],
      selectedTheme: theme,
      disableFocusOutlines: false
    },
    '/api/status-check/domains': { services: [] }
  });
  const route = async (request) => {
    const { pathname } = new URL(request.request().url());
    const method = request.request().method();
    if (pathname === '/api/status-check' && method === 'GET') {
      state.statusReads += 1;
      return request.fulfill({ json: state.status });
    }
    if (pathname === '/api/status-check/run' && method === 'POST') {
      state.runs += 1;
      state.status = statusOf(state.nextRun);
      return request.fulfill({ json: { operationId: state.nextRun } });
    }
    const cancel = pathname.match(/^\/api\/operations\/([^/]+)\/cancel$/);
    if (cancel && method === 'POST') {
      state.cancels.push(cancel[1]);
      return request.fulfill(await state.cancelReply(cancel[1]));
    }
    return rest(request);
  };
  const { context, page, hub } = await openTab(browser, {
    width,
    language: 'en',
    stored: { 'management-active-section': 'status-check' },
    route,
    tab: 'management',
    shown: '.status-check-verdict-actions'
  });
  await hub.handshakesReach(1);
  await page.evaluate(settle);
  const actions = page.locator('.status-check-verdict-actions');
  return {
    context,
    page,
    hub,
    state,
    cancelButton: actions.getByRole('button', { name: t('common.cancel'), exact: true }),
    runButton: actions.getByRole('button', { name: t(`${keys}.runCheck`), exact: true })
  };
};

/** Runs in the page: whether a button is disabled and shows the busy spinner over its label. */
const buttonState = (button) => ({
  disabled: button.disabled,
  busy: button.querySelector('.btn-busy-content') !== null
});

/** Runs in the page: a box in CSS pixels. */
const boxOf = (element) => {
  const { width, height } = element.getBoundingClientRect();
  return { width, height };
};

/** Clicks twice inside one task, before the page can draw the first click's busy state. */
const clickTwice = (button) => {
  button.click();
  button.click();
};

const waitFor = async (check, message) => {
  for (let attempt = 0; attempt < 100; attempt += 1) {
    if (await check()) return;
    await new Promise((resolve) => setTimeout(resolve, 50));
  }
  assert.fail(message);
};

const browserTest = (name, body) =>
  test(name, { skip: !process.env.PLAYWRIGHT_PATH }, () => withBrowser(body));

browserTest(
  'Cancel beside Run Check sends one cancel, stays busy at its size, and ends on the canceled note',
  async (browser) => {
    const { context, page, hub, state, cancelButton, runButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      await cancelButton.waitFor({ timeout: 5000 });
      const runAtRest = await runButton.evaluate(buttonState);
      const restBox = await cancelButton.evaluate(boxOf);
      assert.deepEqual(await cancelButton.evaluate(buttonState), { disabled: false, busy: false });

      // Keyboard focus shows a ring on Cancel.
      await cancelButton.focus();
      await page.keyboard.press('Shift+Tab');
      await page.keyboard.press('Tab');
      const ring = await cancelButton.evaluate((button) => {
        const style = globalThis.getComputedStyle(button);
        return {
          focusVisible: button.matches(':focus-visible'),
          drawn: style.outlineStyle !== 'none' || style.boxShadow !== 'none'
        };
      });
      assert.deepEqual(ring, { focusVisible: true, drawn: true }, 'Cancel shows no focus ring');

      const reply = deferred();
      state.cancelReply = () => reply.promise;
      await cancelButton.evaluate(clickTwice);
      await waitFor(
        async () => (await cancelButton.evaluate(buttonState)).busy,
        'Cancel never showed busy'
      );
      assert.deepEqual(state.cancels, [runA], 'the two clicks did not send exactly one cancel');
      assert.deepEqual(
        await cancelButton.evaluate(boxOf),
        restBox,
        'Cancel changed size while busy'
      );
      assert.deepEqual(
        await runButton.evaluate(buttonState),
        runAtRest,
        'Run Check changed its state for the cancel'
      );
      await cancelButton.click({ force: true });
      reply.resolve({ status: 200, json: {} });
      await page.evaluate(settle);
      assert.deepEqual(state.cancels, [runA], 'a repeat click sent another cancel');
      assert.equal(
        (await cancelButton.evaluate(buttonState)).busy,
        true,
        'Cancel went idle before the canceled result arrived'
      );

      hub.send('StatusCheckComplete', canceledEnd(runA));
      await page.getByText(canceledText, { exact: true }).waitFor({ timeout: 5000 });
      await cancelButton.waitFor({ state: 'detached', timeout: 5000 });
      assert.deepEqual(await runButton.evaluate(buttonState), { disabled: false, busy: false });
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'Cancel pressed from the keyboard keeps focus while busy, and the busy Run Check starts nothing',
  async (browser) => {
    const { context, page, state, cancelButton, runButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      state.cancelReply = () => new Promise(() => undefined);
      await cancelButton.focus({ timeout: 5000 });
      await page.keyboard.press('Enter');
      await waitFor(
        async () => (await cancelButton.evaluate(buttonState)).busy,
        'Cancel never showed busy'
      );
      await page.evaluate(settle);
      assert.ok(
        await cancelButton.evaluate((button) => button === globalThis.document.activeElement),
        'keyboard focus left the busy Cancel button'
      );

      await runButton.click({ force: true });
      await page.evaluate(settle);
      assert.equal(state.runs, 0, 'a click on the busy Run Check started a run');
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'a failed cancel shows its message in the red box and returns Cancel to idle',
  async (browser) => {
    const { context, page, state, cancelButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      state.cancelReply = async () => ({ status: 500, json: {} });
      await cancelButton.click({ timeout: 5000 });
      await page.getByText(cancelFailedText, { exact: true }).waitFor({ timeout: 5000 });
      await waitFor(
        async () => !(await cancelButton.evaluate(buttonState)).busy,
        'Cancel stayed busy after the failed cancel'
      );
      assert.deepEqual(await cancelButton.evaluate(buttonState), { disabled: false, busy: false });
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'a cancel that fails after the canceled result arrived leaves the canceled note',
  async (browser) => {
    const { context, page, hub, state, cancelButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      const reply = deferred();
      state.cancelReply = () => reply.promise;
      await cancelButton.click({ timeout: 5000 });
      hub.send('StatusCheckComplete', canceledEnd(runA));
      await page.getByText(canceledText, { exact: true }).waitFor({ timeout: 5000 });
      reply.resolve({ status: 500, json: {} });
      await page.evaluate(settle);
      await page.evaluate(settle);
      assert.equal(await page.getByText(canceledText, { exact: true }).count(), 1);
      assert.equal(await page.getByText(cancelFailedText, { exact: true }).count(), 0);
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'an "already finished" answer returns Cancel to idle and reads the status again',
  async (browser) => {
    const { context, state, cancelButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      const readsBefore = state.statusReads;
      state.cancelReply = async () => {
        state.status = statusOf(null);
        return { status: 200, json: { alreadyFinished: true } };
      };
      await cancelButton.click({ timeout: 5000 });
      await waitFor(
        async () => state.statusReads > readsBefore,
        'the section did not read the status again'
      );
      await cancelButton.waitFor({ state: 'detached', timeout: 5000 });
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'after a cancel whose result was lost to a reconnect, the next run gets an idle Cancel',
  async (browser) => {
    const { context, page, hub, state, cancelButton, runButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      await cancelButton.click({ timeout: 5000 });
      await waitFor(async () => state.cancels.length === 1, 'the cancel was never sent');
      // The run ends while the socket is down, so its canceled result reaches no one.
      state.status = statusOf(null);
      hub.drop();
      await hub.handshakesReach(2);
      await cancelButton.waitFor({ state: 'detached', timeout: 5000 });
      state.nextRun = runB;
      await runButton.click();
      await cancelButton.waitFor({ timeout: 5000 });
      assert.deepEqual(await cancelButton.evaluate(buttonState), { disabled: false, busy: false });
      await cancelButton.click();
      await waitFor(async () => state.cancels.length === 2, 'the new run sent no cancel');
      await page.evaluate(settle);
      assert.deepEqual(state.cancels, [runA, runB]);
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'a run another browser started while this tab was offline gets an idle Cancel',
  async (browser) => {
    const { context, page, hub, state, cancelButton } = await openStatusCheck(browser, {
      operationId: runA
    });
    try {
      await cancelButton.click({ timeout: 5000 });
      await waitFor(async () => state.cancels.length === 1, 'the cancel was never sent');
      // Run A ends and run B starts elsewhere while the socket is down.
      state.status = statusOf(runB);
      hub.drop();
      await hub.handshakesReach(2);
      await waitFor(
        async () => !(await cancelButton.evaluate(buttonState)).busy,
        "run B's Cancel stayed busy from run A's cancel"
      );
      await cancelButton.click();
      await waitFor(async () => state.cancels.length === 2, 'run B sent no cancel');
      await page.evaluate(settle);
      assert.deepEqual(state.cancels, [runA, runB]);
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'a run that starts while the page is open, after an idle read, gets a Cancel',
  async (browser) => {
    const { context, hub, state, cancelButton } = await openStatusCheck(browser, {
      operationId: null
    });
    try {
      hub.send('StatusCheckProgress', {
        operationId: runB,
        completedDomains: 0,
        totalDomains: 4,
        currentService: null
      });
      await cancelButton.click({ timeout: 5000 });
      await waitFor(async () => state.cancels.length === 1, 'the cancel was never sent');
      assert.deepEqual(state.cancels, [runB]);
    } finally {
      await context.close();
    }
  }
);

browserTest(
  'the running card with Cancel at rest and busy, dark and light, at 1440 and 390',
  async (browser) => {
    for (const theme of ['dark-default', 'light-default']) {
      for (const width of [1440, 390]) {
        const { context, page, state, cancelButton } = await openStatusCheck(browser, {
          width,
          theme,
          operationId: runA
        });
        try {
          await cancelButton.waitFor({ timeout: 5000 });
          const restBox = await cancelButton.evaluate(boxOf);
          if (shotFolder) {
            await page.screenshot({ path: `${shotFolder}/cancel-${theme}-${width}-rest.png` });
          }
          state.cancelReply = () => new Promise(() => undefined);
          await cancelButton.click();
          await waitFor(
            async () => (await cancelButton.evaluate(buttonState)).busy,
            'Cancel never showed busy'
          );
          await page.evaluate(settle);
          assert.deepEqual(
            await cancelButton.evaluate(boxOf),
            restBox,
            `Cancel changed size while busy (${theme}, ${width})`
          );
          if (shotFolder) {
            await page.screenshot({ path: `${shotFolder}/cancel-${theme}-${width}-busy.png` });
          }
        } finally {
          await context.close();
        }
      }
    }
  }
);
