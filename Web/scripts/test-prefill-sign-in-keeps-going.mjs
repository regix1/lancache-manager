import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import {
  fillAndSubmitSteam,
  loginButton,
  makeChallenge,
  phoneStep,
  prefillAnswers,
  secondsLeft,
  session,
  SESSION_ID
} from './prefill-page.mjs';
import {
  addPage,
  GUEST,
  leaveTab,
  openTab,
  showing,
  showTab,
  waitFor,
  waitForDialogClosed,
  waitGone
} from './tab-page.mjs';
import { fakeHub, server, settle, translator, withBrowser } from './transpile-module.mjs';

/**
 * The built Prefill page with one session whose sign-in the test moves by hand: the four sign-in
 * routes, the page's hub, and the events the server pushes. Of the auth states the server sends
 * only `LoggingIn`, `NotAuthenticated` and `Authenticated`; a prompt comes as `CredentialChallenge`.
 */

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const DIALOG = '[role="dialog"]';
const LOG_CARD = '.prefill-log-card';
const LOGGING_IN = t(
  'management.schedules.services.scheduledPrefill.config.serviceStatus.loggingIn'
);
const AT_REST = t('prefill.auth.authenticateToAccess');
const PHONE_TIMEOUT_MS = 120_000;
const CARD_HEIGHT = { 1440: 78, 390: 138 };

const SERVICES = {
  steam: {
    hub: 'steam-daemon',
    api: '/api/steam-daemon',
    event: '',
    name: t('prefill.persistent.services.steam'),
    first: { credentialType: 'username' },
    state: 'UsernameRequired',
    shows: 'input[type="password"]'
  },
  epic: {
    hub: 'epic-prefill-daemon',
    api: '/api/epic-daemon',
    event: 'Epic',
    name: t('prefill.persistent.services.epic'),
    first: { credentialType: 'authorization-url', authUrl: 'https://epic.test/login' },
    state: 'AuthorizationUrlRequired',
    shows: 'input'
  },
  xbox: {
    hub: 'xbox-prefill-daemon',
    api: '/api/xbox-daemon',
    event: 'Xbox',
    name: t('prefill.persistent.services.xbox'),
    first: {
      credentialType: 'device-code',
      userCode: 'ABCD-1234',
      verificationUri: 'https://microsoft.test/link'
    },
    // An Xbox prompt has no state of its own, so the session stays in LoggingIn.
    state: 'LoggingIn',
    shows: 'text=ABCD-1234'
  }
};

const signInServer = (service, { guest = false, role = null } = {}) => {
  const { api, event, first, hub, state: firstState } = SERVICES[service];
  const tabs = [];
  const daemon = {
    calls: [],
    holdStart: null,
    holdNumber: null,
    holdCancel: null,
    holdRead: null,
    refuseStart: null,
    failCancel: false,
    prompt: null,
    record: {
      ...session(),
      features: [],
      maxConcurrentRuns: 1,
      authState: 'NotAuthenticated',
      loginAttempt: 0,
      loginEnding: null
    }
  };
  const base = prefillAnswers();
  const authOverrides = guest
    ? GUEST
    : role === 'user'
      ? {
          sessionType: 'user',
          accountId: 'user-1',
          isMainAdmin: false
        }
      : {};
  const stub = {
    ...base,
    '/api/auth/status': {
      ...base['/api/auth/status'],
      epicPrefillEnabled: true,
      xboxPrefillEnabled: true,
      ...authOverrides
    }
  };
  const named = (name) => daemon.calls.filter((call) => call.name === name);
  const push = (name, value) => tabs.forEach((tab) => tab.hub?.send(`${event}${name}`, value));
  const update = (fields) => {
    Object.assign(daemon.record, fields);
    push('DaemonSessionUpdated', daemon.record);
  };
  const promptOf = (fields) =>
    makeChallenge(fields.credentialType, {
      operationId: `operation-${daemon.record.loginAttempt}`,
      loginAttempt: daemon.record.loginAttempt,
      sessionId: SESSION_ID,
      ...fields
    });
  const root = `${api}/sessions/${SESSION_ID}/`;
  const route = async (request) => {
    const url = new URL(request.request().url());
    const name = url.pathname.startsWith(root) ? url.pathname.slice(root.length) : '';
    const post = request.request().method() === 'POST';
    const body = post ? (request.request().postDataJSON() ?? {}) : {};
    if (post && name === 'login') {
      daemon.calls.push({ name, ...body });
      // Held here, a start has not taken its number yet.
      if (daemon.holdNumber) await daemon.holdNumber.promise;
      daemon.record.loginAttempt += 1;
      if (daemon.record.authState === 'Authenticated') {
        return request.fulfill({ json: { status: 'logged-in', sessionId: SESSION_ID } });
      }
      daemon.record.loginEnding = null;
      daemon.record.authState = firstState;
      update({});
      if (daemon.holdStart) await daemon.holdStart.promise;
      if (daemon.refuseStart) {
        daemon.record.authState = 'NotAuthenticated';
        return request.fulfill({
          status: 400,
          json: { error: daemon.refuseStart, stageKey: daemon.refuseStart }
        });
      }
      daemon.prompt = promptOf(first);
      return request.fulfill({ json: daemon.prompt });
    }
    if (post && name === 'credential') {
      daemon.calls.push({
        name,
        type: body.challenge.credentialType,
        credential: body.credential
      });
      if (
        daemon.prompt?.challengeId === body.challenge.challengeId &&
        body.credential !== 'confirm'
      ) {
        daemon.prompt = null;
      }
      return request.fulfill({ json: { message: 'Credential sent' } });
    }
    if (post && name === 'cancel-login') {
      daemon.calls.push({ name, ...body });
      if (daemon.holdCancel) await daemon.holdCancel.promise;
      if (daemon.failCancel) return request.fulfill({ status: 502, json: { error: 'gateway' } });
      daemon.prompt = null;
      if (daemon.record.authState !== 'Authenticated') {
        daemon.record.authState = 'NotAuthenticated';
      }
      return request.fulfill({ json: { message: 'Login canceled' } });
    }
    if (!post && name === 'challenge') {
      const answer = daemon.prompt;
      const attempt = url.searchParams.get('loginAttempt');
      daemon.calls.push({ name, attempt });
      if (daemon.holdRead) await daemon.holdRead.promise;
      const { loginEnding: ending, authState } = daemon.record;
      if (ending && attempt === String(ending.loginAttempt)) {
        return request.fulfill({
          json: { status: 'ended', sessionId: SESSION_ID, loginEnding: ending }
        });
      }
      if (answer) return request.fulfill({ json: answer });
      if (authState === 'Authenticated') {
        return request.fulfill({ json: { status: 'logged-in', sessionId: SESSION_ID } });
      }
      return request.fulfill({ status: 204, body: '' });
    }
    return server(stub)(request);
  };
  /** Fakes the page's hub before the page's first request is answered; a second tab gets its own. */
  const routeFor = () => {
    const tab = { hub: null, hubReady: null };
    tabs.push(tab);
    return async (request) => {
      if (!tab.hubReady) {
        const results = {
          get GetMySessions() {
            return daemon.record ? [daemon.record] : [];
          },
          get SubscribeToSessionAsync() {
            daemon.calls.push({ name: 'subscribe' });
            tab.hub.send('SessionSubscribed', daemon.record);
            return null;
          },
          get WaitForChallengeAsync() {
            return null;
          },
          get BeginLoginAsync() {
            daemon.calls.push({ name: 'hub-login' });
            return { stageKey: null, context: null, challenge: promptOf(first) };
          },
          get CancelLoginAsync() {
            daemon.calls.push({ name: 'hub-cancel' });
            return true;
          }
        };
        tab.hubReady = fakeHub(request.request().frame().page(), hub, results).then((created) => {
          tab.hub = created;
        });
      }
      await tab.hubReady;
      return route(request);
    };
  };
  return Object.assign(daemon, {
    stub,
    tabs,
    named,
    push,
    update,
    routeFor,
    ask: (fields, { silent = false } = {}) => {
      if (daemon.record.loginAttempt === 0) daemon.record.loginAttempt = 1;
      daemon.prompt = promptOf(fields);
      if (!silent) {
        push('CredentialChallenge', { sessionId: SESSION_ID, challenge: daemon.prompt });
      }
    },
    authState: (authState) => {
      daemon.record.authState = authState;
      push('AuthStateChanged', {
        sessionId: SESSION_ID,
        authState,
        loginAttempt: daemon.record.loginAttempt
      });
    },
    end: (status, stageKey) => {
      daemon.prompt = null;
      daemon.record.authState = 'NotAuthenticated';
      update({
        loginEnding: { loginAttempt: daemon.record.loginAttempt, status, stageKey, context: null }
      });
    }
  });
};

const openPage = (browser, daemon, service, { width = 1440, installedClock = false } = {}) =>
  openTab(browser, {
    width,
    language: 'en',
    stored: { 'lancache-selected-service': service },
    route: daemon.routeFor(),
    tab: 'prefill',
    shown: LOG_CARD,
    installedClock
  });

const cardTitle = (page, service) =>
  page.getByText(t('prefill.auth.loginRequired', { service: SERVICES[service].name }), {
    exact: true
  });
const cardLine = (page, service) =>
  cardTitle(page, service).locator('xpath=following-sibling::p').innerText();
const cardBox = (page, service) =>
  cardTitle(page, service)
    .locator('xpath=ancestor::div[contains(@class,"themed-card")][1]')
    .boundingBox();
const dialogs = (page) => page.locator(DIALOG).count();
const codeStep = (page) => page.getByText(t('modals.steamAuth.twoFactor.title'));
const shows = (locator, label) =>
  locator
    .first()
    .waitFor({ timeout: 5000 })
    .catch(() => assert.fail(label));

/** How many lines of the saved log read as the text of `key`: the card pages its lines. */
const logged = async (page, key, options) => {
  // The log is saved 100 ms after its last line.
  await page.waitForTimeout(300);
  return page.evaluate(
    (text) =>
      JSON.parse(globalThis.sessionStorage.getItem('prefill_activity_log') ?? '[]').filter(
        (item) => item.message === text
      ).length,
    t(key, options)
  );
};

/** Opens the Steam sign-in and sends the name and the password the daemon asks for. */
const sendPassword = async (page, daemon) => {
  const sent = daemon.named('credential').length;
  await loginButton(page, 'steam').click();
  await fillAndSubmitSteam(page);
  await waitFor(() => daemon.named('credential').length === sent + 1, 'the user name went out');
  daemon.ask({ credentialType: 'password' });
  await waitFor(() => daemon.named('credential').length === sent + 2, 'the password went out');
};

const reachPhone = async (page, daemon) => {
  await sendPassword(page, daemon);
  daemon.ask({ credentialType: 'device-confirmation' });
  await shows(phoneStep(page), 'the phone step shows');
  await page.evaluate(settle);
};

const reachCode = async (page, daemon) => {
  await sendPassword(page, daemon);
  daemon.ask({ credentialType: '2fa' });
  await shows(codeStep(page), 'the code step shows');
  await page.evaluate(settle);
};

const CLOSE = {
  'the X': (page) => page.getByRole('button', { name: t('common.close'), exact: true }).click(),
  Escape: (page) => page.keyboard.press('Escape'),
  'a click beside it': (page) => page.mouse.click(20, 450)
};

test('Prefill page sign-in keeps going', runsIfPlaywright, async (group) => {
  await withBrowser(async (browser) => {
    const scene = (name, service, body, options) =>
      group.test(name, async () => {
        const daemon = signInServer(service, options);
        const opened = await openPage(browser, daemon, service, options);
        try {
          await body({ ...opened, daemon });
        } finally {
          await opened.context.close();
        }
      });

    const submit = async (page, service) => {
      if (service === 'steam') await fillAndSubmitSteam(page);
      else
        await page
          .locator(DIALOG)
          .locator('.confirmation-modal__actions button')
          .last()
          .click({ timeout: 3000 });
    };

    // B1: X, Escape (immediately after step change, no click between), and backdrop click in busy, phone, and code steps.
    for (const step of ['busy', 'phone', 'code']) {
      for (const [way, close] of Object.entries(CLOSE)) {
        await scene(
          `B1 ${step} step, closed with ${way}, opened again`,
          'steam',
          async ({ page, daemon }) => {
            if (step === 'busy') {
              daemon.holdStart = deferred();
              await loginButton(page, 'steam').click();
              await fillAndSubmitSteam(page);
              await waitFor(() => daemon.named('login').length === 1, 'the start went out');
            } else if (step === 'phone') {
              await reachPhone(page, daemon);
            } else {
              await reachCode(page, daemon);
            }
            const deadlineBefore = await secondsLeft(page.locator(DIALOG));
            await close(page);
            await waitForDialogClosed(page);
            await page.evaluate(settle);
            assert.equal(await dialogs(page), 0);
            assert.equal(await cardLine(page, 'steam'), LOGGING_IN);
            assert.equal(daemon.named('cancel-login').length, 0);
            await loginButton(page, 'steam').click();
            if (step === 'busy') {
              await shows(
                page.locator(DIALOG).getByText(t('modals.steamAuth.connectingSubtitle')),
                'busy step stays'
              );
              daemon.holdStart.resolve();
            } else if (step === 'phone') {
              await shows(phoneStep(page), 'phone step stays');
            } else {
              await shows(codeStep(page), 'code step stays');
            }
            if (deadlineBefore !== null) {
              const deadlineAfter = await secondsLeft(page.locator(DIALOG));
              assert.ok(deadlineAfter !== null, 'countdown stays shown after reopening');
              assert.ok(
                deadlineAfter <= deadlineBefore,
                `clock restarted: ${deadlineAfter}s > ${deadlineBefore}s`
              );
            }
            assert.equal(daemon.named('login').length, 1);
            assert.equal(daemon.named('cancel-login').length, 0);
          }
        );
      }
    }

    // B2: Close in phone step, reopen, open code box, enter wrong code, daemon asks again -> refusal shows.
    await scene(
      'B2 phone step closed and reopened, wrong code shows refusal',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        daemon.ask({ credentialType: '2fa', duringPhoneApproval: true });
        await shows(
          page.getByRole('button', {
            name: t('modals.steamAuth.actions.enterCodeManually'),
            exact: true
          }),
          'manual code button'
        );
        await page.keyboard.press('Escape');
        await waitForDialogClosed(page);
        await loginButton(page, 'steam').click();
        await shows(phoneStep(page), 'phone step stays');
        await page
          .getByRole('button', {
            name: t('modals.steamAuth.actions.enterCodeManually'),
            exact: true
          })
          .click();
        const input = page
          .locator(DIALOG)
          .getByPlaceholder(t('modals.steamAuth.placeholders.guardCode'));
        await input.fill('12345');
        await page
          .locator(DIALOG)
          .getByRole('button', { name: t('modals.steamAuth.actions.confirm'), exact: true })
          .click();
        await waitFor(
          () => daemon.named('credential').some((c) => c.credential === '12345'),
          'code went out'
        );
        daemon.ask({ credentialType: '2fa', duringPhoneApproval: true });
        await shows(
          page.locator(DIALOG).getByText(t('modals.steamAuth.errors.codeRejected')),
          'refused code error shows'
        );
      }
    );

    // B3: Closed-dialog card line + height (1440 & 390), guest refusal twice with same reason, timeout.
    for (const width of [1440, 390]) {
      await scene(
        `B3 guest (${width}): card line Logging in, height kept, refusal logs once per attempt`,
        'steam',
        async ({ page, daemon }) => {
          const restBox = await cardBox(page, 'steam');
          assert.ok(
            restBox && Math.abs(restBox.height - CARD_HEIGHT[width]) <= 2,
            `rest card height ${restBox?.height} vs ${CARD_HEIGHT[width]}`
          );
          await reachPhone(page, daemon);
          await CLOSE['the X'](page);
          await waitForDialogClosed(page);
          assert.equal(await cardLine(page, 'steam'), LOGGING_IN);
          const busyBox = await cardBox(page, 'steam');
          assert.ok(
            busyBox && Math.abs(busyBox.height - CARD_HEIGHT[width]) <= 2,
            `busy card height ${busyBox?.height} vs ${CARD_HEIGHT[width]}`
          );
          const expectedRefusal = t('prefill.auth.signInRefused');
          daemon.end('failed', 'prefill.auth.signInRefused');
          const line = page.locator(LOG_CARD).getByText(expectedRefusal);
          await shows(line, 'first refusal logged');
          await page.evaluate(settle);
          assert.equal(await line.count(), 1);
          assert.equal(await cardLine(page, 'steam'), AT_REST);

          // Leave page and return: failure already told must not log a second time. The return comes
          // after PrefillContext's 2 s identical-log dedupe window, which would hide a second line.
          await leaveTab(page, LOG_CARD);
          await page.waitForTimeout(2100);
          await showTab(page, 'prefill', showing(page, LOG_CARD));
          await page.evaluate(settle);
          assert.equal(await logged(page, 'prefill.auth.signInRefused'), 1);

          // Second refusal with the same reason behind closed dialog writes a second line.
          await reachPhone(page, daemon);
          await CLOSE['the X'](page);
          await waitForDialogClosed(page);
          daemon.end('failed', 'prefill.auth.signInRefused');
          await waitFor(
            async () => (await logged(page, 'prefill.auth.signInRefused')) === 2,
            'second refusal with same reason logged'
          );
          await loginButton(page, 'steam').click();
          await shows(
            page.locator(DIALOG).getByText(expectedRefusal),
            'failure text shown on reopen'
          );
        },
        { guest: true, width }
      );
    }

    await scene(
      'B3 guest: phone timeout behind closed dialog writes one log line and shows on reopen',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        await CLOSE['the X'](page);
        await waitForDialogClosed(page);
        await page.clock.fastForward(PHONE_TIMEOUT_MS + 500);
        const expected = t('prefill.auth.approvalTimedOut');
        const line = page.locator(LOG_CARD).getByText(expected);
        await shows(line, 'timeout line logged');
        await page.clock.fastForward(150);
        await page.evaluate(settle);
        // The 120 s jump drops the faked hub and appends reconnect lines, which can paginate the
        // activity log; check the full persisted log so every page counts.
        assert.equal(await logged(page, 'prefill.auth.approvalTimedOut'), 1);
        assert.equal(await cardLine(page, 'steam'), AT_REST);
        await loginButton(page, 'steam').click();
        await shows(page.locator(DIALOG).getByText(expected), 'timeout text shown on reopen');
      },
      { guest: true, installedClock: true }
    );

    // B4: Reload in phone step, open code box, and before first prompt for Steam, Epic, Xbox.
    await scene(
      'B4 Steam reload in phone step keeps step and end',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        const before = await secondsLeft(page.locator(DIALOG));
        await page.reload();
        await showTab(page, 'prefill', showing(page, LOG_CARD));
        await shows(phoneStep(page), 'phone step back after reload');
        const after = await secondsLeft(page.locator(DIALOG));
        if (before !== null) {
          assert.ok(
            after !== null && after <= before,
            `phone clock restarted: ${after}s > ${before}s`
          );
        }
        assert.equal(daemon.named('login').length, 1);
        assert.equal(daemon.named('cancel-login').length, 0);
      }
    );

    await scene(
      'B4 Steam reload with open code box keeps code box open',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        daemon.ask({ credentialType: '2fa', duringPhoneApproval: true });
        await page
          .getByRole('button', {
            name: t('modals.steamAuth.actions.enterCodeManually'),
            exact: true
          })
          .click();
        await shows(
          page.locator(DIALOG).getByPlaceholder(t('modals.steamAuth.placeholders.guardCode')),
          'code box open'
        );
        await page.reload();
        await showTab(page, 'prefill', showing(page, LOG_CARD));
        await shows(
          page.locator(DIALOG).getByPlaceholder(t('modals.steamAuth.placeholders.guardCode')),
          'code box back after reload'
        );
        assert.equal(daemon.named('login').length, 1);
      }
    );

    for (const service of Object.keys(SERVICES)) {
      await scene(
        `B4 ${service} reload before first prompt opens when prompt arrives`,
        service,
        async ({ page, daemon }) => {
          daemon.holdStart = deferred();
          await loginButton(page, service).click();
          if (service === 'steam') await fillAndSubmitSteam(page);
          else
            await page
              .locator(DIALOG)
              .locator('.confirmation-modal__actions button')
              .last()
              .click();
          await waitFor(() => daemon.named('login').length === 1, 'start went out');
          await page.reload();
          await showTab(page, 'prefill', showing(page, LOG_CARD));
          assert.equal(await cardLine(page, service), LOGGING_IN);
          daemon.ask(SERVICES[service].first);
          await shows(
            page.locator(DIALOG).locator(SERVICES[service].shows),
            'prompt opens after reload'
          );
          assert.equal(daemon.named('login').length, 1);
        }
      );
    }

    // B5: Navigate to another page and back with dialog open and closed.
    await scene(
      'B5 navigation away and back preserves open and closed dialog',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        await leaveTab(page, LOG_CARD);
        await showTab(page, 'prefill', showing(page, LOG_CARD));
        await shows(phoneStep(page), 'open dialog restored after return');

        await CLOSE['the X'](page);
        await waitForDialogClosed(page);
        await leaveTab(page, LOG_CARD);
        await showTab(page, 'prefill', showing(page, LOG_CARD));
        await page.evaluate(settle);
        assert.equal(await dialogs(page), 0);
        assert.equal(await cardLine(page, 'steam'), LOGGING_IN);
      }
    );

    // B6: Hub drops and reconnects, and tab wakes up via visibilitychange, with missed prompt.
    await scene(
      'B6 hub drop and visibilitychange recover missed prompt',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        daemon.tabs[0].hub.drop();
        daemon.ask({ credentialType: 'steamguard' }, { silent: true });
        await shows(
          page.getByText(t('modals.steamAuth.emailVerification.title')),
          'missed prompt after reconnect'
        );

        daemon.ask({ credentialType: '2fa' }, { silent: true });
        await page.evaluate(() => {
          Object.defineProperty(globalThis.document, 'hidden', { configurable: true, value: true });
          globalThis.document.dispatchEvent(new Event('visibilitychange'));
          Object.defineProperty(globalThis.document, 'hidden', {
            configurable: true,
            value: false
          });
          globalThis.document.dispatchEvent(new Event('visibilitychange'));
        });
        await shows(codeStep(page), 'missed prompt after visibilitychange');
      }
    );

    // B7: Form stands during held start and after refusal; account name stands after Cancel.
    await scene(
      'B7 form stays during held start and refusal, username stays after Cancel',
      'steam',
      async ({ page, daemon }) => {
        daemon.holdStart = deferred();
        daemon.refuseStart = 'prefill.auth.signInRefused';
        await loginButton(page, 'steam').click();
        await fillAndSubmitSteam(page);
        await waitFor(() => daemon.named('login').length === 1, 'start went out');
        const box = page.locator(DIALOG);
        assert.equal(
          await box.locator('input:not([type="password"])').first().inputValue(),
          'alice'
        );
        assert.equal(await box.locator('input[type="password"]').inputValue(), 'secret');
        daemon.holdStart.resolve();
        await shows(box.getByText(t('prefill.auth.signInRefused')), 'refusal shown');
        assert.equal(
          await box.locator('input:not([type="password"])').first().inputValue(),
          'alice'
        );
        assert.equal(await box.locator('input[type="password"]').inputValue(), 'secret');

        daemon.refuseStart = null;
        await box
          .getByRole('button', { name: t('modals.steamAuth.actions.login'), exact: true })
          .click();
        await waitFor(() => daemon.named('credential').length === 1, 'username sent');
        await box.getByRole('button', { name: t('common.cancel'), exact: true }).click();
        await waitForDialogClosed(page);
        await loginButton(page, 'steam').click();
        assert.equal(
          await box.locator('input:not([type="password"])').first().inputValue(),
          'alice'
        );
      }
    );

    // B8: Cancel in phone step, late prompt does not reopen, failed cancel 502 (admin notice & guest log).
    await scene(
      'B8 Cancel sends one request, ignores late prompt',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        await page
          .locator(DIALOG)
          .getByRole('button', { name: t('common.cancel'), exact: true })
          .click();
        await waitForDialogClosed(page);
        await waitFor(() => daemon.named('cancel-login').length === 1, 'one cancel');
        assert.equal(daemon.named('cancel-login')[0].loginAttempt, 1);
        assert.equal(typeof daemon.named('cancel-login')[0].loginId, 'string');
        await shows(
          page.locator(LOG_CARD).getByText(t('prefill.log.loginCanceled')),
          'canceled line'
        );
        daemon.ask({ credentialType: 'steamguard' });
        await page.waitForTimeout(250);
        assert.equal(await dialogs(page), 0);
      }
    );

    for (const isGuest of [false, true]) {
      await scene(
        `B8 failed Cancel (502) as ${isGuest ? 'guest' : 'admin'}`,
        'steam',
        async ({ page, daemon }) => {
          await reachPhone(page, daemon);
          daemon.failCancel = true;
          await page
            .locator(DIALOG)
            .getByRole('button', { name: t('common.cancel'), exact: true })
            .click();
          await waitForDialogClosed(page);
          const expected = t('prefill.errors.cancelLoginFailed');
          if (isGuest) {
            await shows(page.locator(LOG_CARD).getByText(expected), 'guest log line');
          } else {
            await shows(page.getByText(expected), 'admin notice');
            assert.equal(await page.locator(LOG_CARD).getByText(expected).count(), 0);
          }
        },
        { guest: isGuest }
      );
    }

    // B9: Cancel while start is held, then second Log in submits while first is still held.
    for (const service of Object.keys(SERVICES)) {
      await scene(
        `B9 ${service}: Cancel while start held, next Log in goes out at once`,
        service,
        async ({ page, daemon }) => {
          daemon.holdStart = deferred();
          await loginButton(page, service).click();
          await submit(page, service);
          await waitFor(() => daemon.named('login').length === 1, 'first start went out');
          await page
            .locator(DIALOG)
            .getByRole('button', { name: t('common.cancel'), exact: true })
            .click({ timeout: 3000 });
          await waitForDialogClosed(page);
          await waitFor(() => daemon.named('cancel-login').length === 1, 'cancel went out');
          const held = daemon.holdStart;
          daemon.holdStart = null;
          await loginButton(page, service).click();
          await submit(page, service).catch((error) => {
            held.resolve();
            assert.fail(`second Log in blocked: ${error.message.split('\n')[0]}`);
          });
          await waitFor(() => daemon.named('login').length === 2, 'second start went out');
          held.resolve();
          assert.equal(daemon.named('login').length, 2);
        }
      );
    }

    // B10: Cancel on empty form sends nothing and writes nothing.
    await scene(
      'B10 Cancel on empty form sends no request and shows no text',
      'steam',
      async ({ page, daemon }) => {
        await loginButton(page, 'steam').click();
        await page
          .locator(DIALOG)
          .getByRole('button', { name: t('common.cancel'), exact: true })
          .click();
        await waitForDialogClosed(page);
        assert.equal(daemon.named('cancel-login').length + daemon.named('hub-cancel').length, 0);
        assert.equal(await page.getByText(t('prefill.errors.cancelLoginFailed')).count(), 0);
        assert.equal(await page.getByText(t('prefill.log.loginCanceled')).count(), 0);
      }
    );

    // B11: Phone step -> leave page -> Authenticated with no push -> 2 min pass -> return -> no error.
    await scene(
      'B11 phone approved while away produces no timeout error',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        await leaveTab(page, LOG_CARD);
        daemon.prompt = null;
        daemon.record.authState = 'Authenticated';
        await page.clock.fastForward(PHONE_TIMEOUT_MS + 1000);
        await showTab(page, 'prefill', showing(page, LOG_CARD));
        await page.evaluate(settle);
        assert.equal(
          await page.locator(LOG_CARD).getByText(t('prefill.auth.approvalTimedOut')).count(),
          0
        );
      },
      { installedClock: true }
    );

    // B12: Second tab signs in while first is open at rest; second tab opens after prompt; held read after Authenticated.
    await scene(
      'B12 steam: second tab signs in while this tab is at rest',
      'steam',
      async ({ page, daemon }) => {
        assert.equal(await dialogs(page), 0);
        daemon.ask(SERVICES.steam.first);
        await shows(
          page.locator(DIALOG).locator(SERVICES.steam.shows),
          'open tab shows pushed prompt'
        );
        assert.equal(daemon.named('login').length, 0);
        daemon.authState('Authenticated');
        await waitForDialogClosed(page);
        assert.equal(await dialogs(page), 0);
      }
    );

    for (const service of Object.keys(SERVICES)) {
      await scene(
        `B12 ${service}: tab opening after prompt shows it and closes on success`,
        service,
        async ({ context, daemon }) => {
          daemon.ask(SERVICES[service].first, { silent: true });
          daemon.record.authState = SERVICES[service].state;
          const { page: late } = await addPage(context, {
            route: daemon.routeFor(),
            tab: 'prefill',
            shown: LOG_CARD
          });
          await shows(
            late.locator(DIALOG).locator(SERVICES[service].shows),
            'prompt opened on second tab'
          );
          assert.equal(daemon.named('login').length, 0);
          daemon.authState('Authenticated');
          await waitGone(late, DIALOG);
          assert.equal(await dialogs(late), 0);
        }
      );
    }

    await scene(
      'B12 held read after Authenticated opens no dialog',
      'steam',
      async ({ context, daemon }) => {
        daemon.ask({ credentialType: 'steamguard' }, { silent: true });
        daemon.record.authState = 'SteamGuardRequired';
        daemon.holdRead = deferred();
        const { page: late } = await addPage(context, {
          route: daemon.routeFor(),
          tab: 'prefill',
          shown: LOG_CARD
        });
        await waitFor(() => daemon.named('challenge').length > 0, 'read went out');
        daemon.prompt = null;
        daemon.authState('Authenticated');
        daemon.holdRead.resolve();
        await late.evaluate(settle);
        await late.waitForTimeout(300);
        assert.equal(await dialogs(late), 0);
      }
    );

    // B13: Session ends under open dialog -> dialog gone, no cancel sent; Start New Session resets entry.
    await scene(
      'B13 session ends under open dialog closes it without cancel',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        daemon.push('SessionEnded', {
          sessionId: SESSION_ID,
          reasonKey: 'common.notifications.warnings.signInExpired'
        });
        await waitForDialogClosed(page);
        assert.equal(await dialogs(page), 0);
        assert.equal(daemon.named('cancel-login').length, 0);
      }
    );

    await scene(
      'B13 Start New Session with a running sign-in closes dialog and sends no cancel',
      'steam',
      async ({ page, daemon }) => {
        await reachPhone(page, daemon);
        await CLOSE['the X'](page);
        await waitForDialogClosed(page);
        daemon.update({ status: 'Failed' });
        const startNew = page.getByRole('button', {
          name: t('prefill.sessionExpired.startNew'),
          exact: true
        });
        await shows(startNew, 'Start New Session button shown');
        await startNew.click();
        await page.evaluate(settle);
        assert.equal(await dialogs(page), 0);
        assert.equal(daemon.named('cancel-login').length, 0);
      }
    );

    // B14: Phone step stays drawn across every fade frame on Cancel and on success.
    for (const [how, leave] of [
      [
        'Cancel',
        (page) =>
          page
            .locator(DIALOG)
            .getByRole('button', { name: t('common.cancel'), exact: true })
            .click()
      ],
      ['success', (_page, daemon) => daemon.authState('Authenticated')]
    ]) {
      await scene(
        `B14 ${how}: phone step stays visible throughout exit fade`,
        'steam',
        async ({ page, daemon }) => {
          await reachPhone(page, daemon);
          await page.evaluate((title) => {
            globalThis.fadeFrames = [];
            const sample = () => {
              const box = globalThis.document.querySelector('[role="dialog"]');
              if (box) {
                globalThis.fadeFrames.push(box.textContent?.includes(title) ?? false);
                globalThis.requestAnimationFrame(sample);
              }
            };
            globalThis.requestAnimationFrame(sample);
          }, t('modals.steamAuth.mobileConfirmation.title'));
          await leave(page, daemon);
          await waitForDialogClosed(page);
          const frames = await page.evaluate(() => globalThis.fadeFrames);
          assert.ok(frames.length > 0, 'captured fade frames');
          assert.equal(
            frames.every(Boolean),
            true,
            `frames missing phone step: ${frames.filter((x) => !x).length}/${frames.length}`
          );
        }
      );
    }

    // B15: Complete sign-in as guest, user-role account, and admin.
    for (const [label, opts] of [
      ['guest', { guest: true }],
      ['user', { role: 'user' }],
      ['admin', {}]
    ]) {
      await scene(
        `B15 ${label}: complete Steam sign-in logs success`,
        'steam',
        async ({ page, daemon }) => {
          await reachPhone(page, daemon);
          daemon.authState('Authenticated');
          await waitForDialogClosed(page);
          await shows(
            page
              .locator(LOG_CARD)
              .getByText(t('prefill.log.loginSuccess', { service: SERVICES.steam.name })),
            'success logged'
          );
        },
        opts
      );
    }

    // B16: A sign-in that succeeds although Cancel was clicked shows on the page.
    for (const service of Object.keys(SERVICES)) {
      const reachPrompt = async (page, daemon) => {
        if (service === 'steam') return reachPhone(page, daemon);
        await loginButton(page, service).click();
        await submit(page, service);
        await shows(
          page.locator(DIALOG).locator(SERVICES[service].shows),
          'the first prompt shows'
        );
        await page.evaluate(settle);
      };
      const cancel = (page) =>
        page
          .locator(DIALOG)
          .getByRole('button', { name: t('common.cancel'), exact: true })
          .click();
      const succeed = (daemon) => {
        daemon.prompt = null;
        daemon.authState('Authenticated');
        daemon.update({});
      };
      const cardGone = (page, label) =>
        waitFor(async () => (await cardTitle(page, service).count()) === 0, label);
      const name = SERVICES[service].name;

      await scene(
        `B16 ${service}: signed in while the Cancel is on its way`,
        service,
        async ({ page, daemon }) => {
          await reachPrompt(page, daemon);
          daemon.holdCancel = deferred();
          await cancel(page);
          await waitFor(() => daemon.named('cancel-login').length === 1, 'the cancel went out');
          succeed(daemon);
          await cardGone(page, 'signed in before the Cancel is answered');
          daemon.holdCancel.resolve();
          await page.waitForTimeout(300);
          assert.equal(await cardTitle(page, service).count(), 0, 'signed in after the answer');
          assert.equal(await logged(page, 'prefill.log.loginSuccess', { service: name }), 1);
          assert.equal(await logged(page, 'prefill.log.loginCanceled'), 0);
        }
      );

      await scene(
        `B16 ${service}: signed in after a Cancel that failed, then signed out`,
        service,
        async ({ page, daemon }) => {
          await reachPrompt(page, daemon);
          daemon.failCancel = true;
          await cancel(page);
          await shows(page.getByText(t('prefill.errors.cancelLoginFailed')), 'the failed Cancel');
          succeed(daemon);
          await cardGone(page, 'signed in after the failed Cancel');
          assert.equal(await logged(page, 'prefill.log.loginSuccess', { service: name }), 1);
          daemon.authState('NotAuthenticated');
          daemon.update({});
          await shows(cardTitle(page, service), 'signed out');
          await leaveTab(page, LOG_CARD);
          await showTab(page, 'prefill', showing(page, LOG_CARD));
          await page.evaluate(settle);
          await shows(cardTitle(page, service), 'signed out after the return');
          await page.waitForTimeout(300);
          assert.equal(await cardTitle(page, service).count(), 1, 'signed out after the return');
        }
      );

      await scene(
        `B16 ${service}: Log in behind a held Cancel, and the older sign-in succeeds`,
        service,
        async ({ page, daemon }) => {
          await reachPrompt(page, daemon);
          daemon.holdCancel = deferred();
          daemon.holdNumber = deferred();
          await cancel(page);
          await waitForDialogClosed(page);
          await loginButton(page, service).click();
          await submit(page, service);
          await waitFor(() => daemon.named('login').length === 2, 'the second start went out');
          succeed(daemon);
          await cardGone(page, 'signed in while both answers are out');
          await waitForDialogClosed(page);
          assert.equal(await dialogs(page), 0);
          daemon.holdCancel.resolve();
          daemon.holdNumber.resolve();
          await page.waitForTimeout(300);
          assert.equal(await cardTitle(page, service).count(), 0, 'signed in after both answers');
          assert.equal(await dialogs(page), 0);
          assert.equal(daemon.named('login').length, 2);
          assert.equal(await logged(page, 'prefill.log.loginSuccess', { service: name }), 1);
          assert.equal(await logged(page, 'prefill.log.loginCanceled'), 0);
        }
      );
    }
  });
});
