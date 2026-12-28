import assert from 'node:assert/strict';
import test from 'node:test';
import { schedulesAnswers } from './live-refetch-harness.mjs';
import { leaveTab, openTab, showing, showTab, waitFor } from './tab-page.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { fillAndSubmitSteam, makeChallenge, secondsLeft } from './prefill-page.mjs';
import { server, settle, translator, withBrowser } from './transpile-module.mjs';

const runsIfPlaywright = { skip: !process.env.PLAYWRIGHT_PATH };
const t = translator('en');
const CONFIG = 'management.schedules.services.scheduledPrefill.config';
const LOGGING_IN = t(`${CONFIG}.serviceStatus.loggingIn`);
const LOGGED_IN = t(`${CONFIG}.platforms.status.loggedIn`);
const LOGIN_REQUIRED = t(`${CONFIG}.platforms.status.loginRequired`);
const LOGIN_FAILED = t(`${CONFIG}.serviceStatus.loginFailed`);
const REUSE_BUTTON = t(`${CONFIG}.persistentContainers.reuseIntegrationLogin`);
const REFUSED_STAGE_KEY = 'prefill.auth.signInRefused';
const REFUSED_TEXT = t(REFUSED_STAGE_KEY);
const TIMED_OUT_TEXT = t('prefill.persistent.loginTimedOut');
const EXPIRED_REASON = 'common.notifications.warnings.signInExpired';
const LEAVE_EMPTY_HINT = t('modals.steamAuth.twoFactor.leaveEmptyHint');
const PERSISTENT = '/api/system/prefill/persistent/';
const SESSIONS = '/api/prefill-admin/sessions/active';
const CONTAINER_CELL = '.scheduled-prefill-schedule-table__cell--container';

const SERVICES = {
  Steam: {
    row: 'steam',
    event: '',
    login: t(`${CONFIG}.loginToSteam`),
    waiting: t('modals.steamAuth.connectingSubtitle'),
    minutes: 10
  },
  Epic: {
    row: 'epic',
    event: 'Epic',
    login: t(`${CONFIG}.loginToEpic`),
    waiting: t('modals.epicAuth.connectingSubtitle'),
    minutes: 5
  },
  Xbox: {
    row: 'xbox',
    event: 'Xbox',
    login: t(`${CONFIG}.loginToXbox`),
    waiting: t('modals.xboxAuth.connectingSubtitle'),
    minutes: 10
  }
};

const FIRST_PROMPT = {
  Steam: { credentialType: 'username' },
  Epic: { credentialType: 'authorization-url', authUrl: 'https://epic.test/login' },
  Xbox: {
    credentialType: 'device-code',
    userCode: 'ABCD-1234',
    verificationUri: 'https://microsoft.test/link'
  }
};

const ALL_STATES = [
  ['Steam', 'phone wait'],
  ['Steam', 'code box'],
  ['Steam', 'sent code'],
  ['Steam', 'sent password'],
  ['Epic', 'epic form'],
  ['Epic', 'sent epic code'],
  ['Xbox', 'device code']
];

/**
 * A server that holds one container per service the way the manager does: a start answers with the
 * prompt it still holds, an answered prompt is gone, a confirmed phone wait is read back under the
 * same id, a read that names an ended attempt tells how it ended, and any other read is empty.
 */
const signInServer = (services) => {
  const calls = [];
  const containers = new Map(
    services.map((service) => [
      service,
      {
        attempt: 0,
        prompt: null,
        phoneWait: null,
        authState: 'NotAuthenticated',
        ending: null,
        omitFromSessions: false
      }
    ])
  );
  let ids = 0;
  const prompt = (service, fields) => {
    const container = containers.get(service);
    ids += 1;
    return makeChallenge(fields.credentialType, {
      challengeId: `prompt-${ids}`,
      serverPublicKey: 'key',
      expiresAt: new Date(Date.now() + 30 * 60_000).toISOString(),
      operationId: `operation-${service}-${container.attempt}`,
      loginAttempt: container.attempt,
      sessionId: `pc-${service}`,
      ...fields
    });
  };
  const stub = schedulesAnswers('dark-default');
  const lists = () => ({
    ...stub,
    [`${PERSISTENT}list`]: services.map((service) => ({
      sessionId: `pc-${service}`,
      service,
      isRunning: true,
      isAuthenticated: containers.get(service).authState === 'Authenticated',
      daemonAuthExpiresAtUtc: null,
      authExpiresAtUtc: new Date(Date.now() + 20 * 86_400_000).toISOString(),
      needsRelogin: false,
      activeRunCount: 0,
      runs: []
    })),
    [`${PERSISTENT}integration-login`]: { available: true, reason: null, account: 'saved' },
    [SESSIONS]: services
      .filter((service) => !containers.get(service).omitFromSessions)
      .map((service) => ({
        id: `pc-${service}`,
        platform: service,
        isPersistent: true,
        authState: containers.get(service).authState
      }))
  });
  const route = async (request) => {
    const url = new URL(request.request().url());
    const method = request.request().method();
    const name = url.pathname.startsWith(PERSISTENT) ? url.pathname.slice(PERSISTENT.length) : '';
    const body = method === 'POST' ? (request.request().postDataJSON() ?? {}) : {};
    const service = body.service ?? url.searchParams.get('service');
    const container = containers.get(service);
    if (url.pathname === SESSIONS) calls.push({ name: 'sessions' });
    if (method === 'POST' && name === 'login') {
      calls.push({ name, service, ...body });
      if (state.holdStart) return undefined;
      if (!container.prompt) {
        container.attempt += 1;
        container.ending = null;
        container.phoneWait = null;
        container.authState = 'LoggingIn';
        container.prompt = prompt(service, FIRST_PROMPT[service]);
      }
      return request.fulfill({ json: container.prompt });
    }
    if (method === 'POST' && name === 'credential') {
      calls.push({ name, service, id: body.challenge.challengeId, credential: body.credential });
      if (container.prompt?.challengeId === body.challenge.challengeId) {
        const phone =
          container.prompt.credentialType === 'device-confirmation' ||
          container.prompt.duringPhoneApproval === true;
        container.phoneWait = phone ? container.prompt : null;
        container.prompt = null;
      }
      return request.fulfill({ json: { message: 'Credential sent' } });
    }
    if (method === 'POST' && name === 'cancel-login') {
      calls.push({ name, ...body });
      if (state.failCancel) {
        return request.fulfill({ status: 502, json: { error: 'bad gateway' } });
      }
      container.prompt = null;
      container.phoneWait = null;
      container.authState = 'NotAuthenticated';
      return request.fulfill({ json: { message: 'Login canceled' } });
    }
    if (method === 'GET' && name === 'challenge') {
      const loginAttempt = url.searchParams.get('loginAttempt');
      calls.push({ name, service, loginAttempt });
      if (state.holdChallenge) {
        await state.holdChallenge.promise;
      }
      if (state.failChallenge) {
        return request.fulfill({ status: 500, json: { error: 'challenge read failed' } });
      }
      if (container.ending && loginAttempt === String(container.ending.loginAttempt))
        return request.fulfill({
          json: { status: 'ended', sessionId: `pc-${service}`, loginEnding: container.ending }
        });
      if (container.prompt) return request.fulfill({ json: container.prompt });
      if (container.phoneWait)
        return request.fulfill({
          json: {
            ...container.phoneWait,
            credentialType: 'device-confirmation',
            duringPhoneApproval: false,
            serverPublicKey: ''
          }
        });
      if (container.authState === 'Authenticated')
        return request.fulfill({ json: { status: 'logged-in', sessionId: `pc-${service}` } });
      return request.fulfill({ status: 204, body: '' });
    }
    return server(lists())(request);
  };
  const state = {
    calls,
    containers,
    route,
    holdStart: false,
    holdChallenge: null,
    failChallenge: false,
    failCancel: false,
    named: (name, service) =>
      calls.filter((call) => call.name === name && (!service || call.service === service)),
    /** The daemon asks for `fields` next; `hub` pushes it as the server does. */
    ask: (hub, service, fields) => {
      const container = containers.get(service);
      container.prompt = prompt(service, fields);
      if (fields.credentialType === 'device-confirmation')
        container.authState = 'DeviceConfirmationRequired';
      hub?.send(`${SERVICES[service].event}CredentialChallenge`, {
        sessionId: `pc-${service}`,
        challenge: container.prompt
      });
      return container.prompt;
    },
    /** Another person starts a new sign-in on the container: higher attempt number and operation. */
    otherSignIn: (hub, service, fields = FIRST_PROMPT[service]) => {
      const container = containers.get(service);
      container.attempt += 1;
      container.ending = null;
      container.phoneWait = null;
      container.authState = 'LoggingIn';
      container.prompt = prompt(service, fields);
      hub?.send(`${SERVICES[service].event}CredentialChallenge`, {
        sessionId: `pc-${service}`,
        challenge: container.prompt
      });
      return container.prompt;
    },
    /** The sign-in ends; with `hub` the ending is pushed, without it the page missed the push. */
    end: (hub, service, ending) => {
      const container = containers.get(service);
      container.prompt = null;
      container.phoneWait = null;
      container.authState = 'NotAuthenticated';
      container.ending = { loginAttempt: container.attempt, ...ending };
      hub?.send(`${SERVICES[service].event}DaemonSessionUpdated`, {
        id: `pc-${service}`,
        loginWaitKey: null,
        loginEnding: container.ending
      });
    },
    authenticate: (hub, service) => {
      const container = containers.get(service);
      container.prompt = null;
      container.phoneWait = null;
      container.authState = 'Authenticated';
      hub?.send(`${SERVICES[service].event}AuthStateChanged`, {
        sessionId: `pc-${service}`,
        authState: 'Authenticated'
      });
    }
  };
  return state;
};

/** Opens Schedules on `daemon`, with the actions a person takes there. */
const openSchedules = async (browser, daemon) => {
  const opened = await openTab(browser, {
    width: 1440,
    language: 'en',
    stored: { 'management-active-section': 'schedules' },
    route: daemon.route,
    tab: 'management',
    shown: CONTAINER_CELL
  });
  const { page } = opened;
  const row = (service) =>
    page.locator(
      `.scheduled-prefill-schedule-table__row.scheduled-prefill-platform--${SERVICES[service].row}`
    );
  const dialogs = page.locator('[role=dialog]:visible');
  const flow = {
    ...opened,
    dialogs,
    rowText: async (service) => (await row(service).first().innerText()).replace(/\s+/g, ' '),
    openContainer: async (service) => {
      await row(service).first().locator('button').first().click();
      await dialogs.first().waitFor();
      await page.evaluate(settle);
    },
    logInButton: (service) =>
      dialogs.first().getByRole('button', { name: SERVICES[service].login, exact: true }),
    reuseButton: () => dialogs.first().getByRole('button', { name: REUSE_BUTTON, exact: true }),
    logIn: async (service) => {
      await flow.logInButton(service).click();
      await waitFor(async () => (await dialogs.count()) === 2, 'the sign-in dialog never opened');
      await page.evaluate(settle);
    },
    /** Seconds left on the open sign-in dialog's clock, or null without one. */
    clock: () => secondsLeft(dialogs.last()),
    record: (service) =>
      page.evaluate(
        (key) => JSON.parse(globalThis.sessionStorage.getItem(key)),
        `persistent-login-deadline:${service}`
      ),
    backToSchedules: async () => {
      assert.ok(await showTab(page, 'management', showing(page, CONTAINER_CELL)));
      await page.waitForTimeout(500);
      await page.evaluate(settle);
    },
    reload: async () => {
      await page.reload();
      await flow.backToSchedules();
      await opened.hub.handshakesReach(1);
    },
    leave: () => leaveTab(page, CONTAINER_CELL)
  };
  await opened.hub.handshakesReach(1);
  return flow;
};

const sendPassword = async (flow, daemon) => {
  await fillAndSubmitSteam(flow.page);
  await waitFor(() => daemon.named('credential').length >= 1, 'the name never went out');
  daemon.ask(flow.hub, 'Steam', { credentialType: 'password' });
  await waitFor(() => daemon.named('credential').length >= 2, 'the password never went out');
};

/** Brings a new sign-in of `service` to `step`. */
const STEPS = {
  'phone wait': async (flow, daemon) => {
    await sendPassword(flow, daemon);
    daemon.ask(flow.hub, 'Steam', { credentialType: 'device-confirmation' });
    await waitFor(() => daemon.named('credential').length >= 3, 'the confirm never went out');
    daemon.ask(flow.hub, 'Steam', { credentialType: '2fa', duringPhoneApproval: true });
    await flow.page.evaluate(settle);
  },
  'code box': async (flow, daemon) => {
    await STEPS['phone wait'](flow, daemon);
    const other = flow.dialogs
      .last()
      .getByRole('button', { name: t('modals.steamAuth.actions.enterCodeManually') });
    await other.click();
    await flow.dialogs.last().locator('input').first().waitFor();
  },
  'sent code': async (flow, daemon) => {
    await STEPS['code box'](flow, daemon);
    await flow.dialogs.last().locator('input').first().fill('ABCDE');
    await flow.dialogs
      .last()
      .getByRole('button', { name: t('modals.steamAuth.actions.confirm'), exact: true })
      .click();
    await waitFor(
      () => daemon.named('credential').some(({ credential }) => credential === 'ABCDE'),
      'the code never went out'
    );
  },
  'sent password': sendPassword,
  'epic form': async () => undefined,
  'sent epic code': async (flow, daemon) => {
    await flow.dialogs.last().locator('input').first().fill('epic-code');
    await flow.dialogs.last().locator('input').first().press('Enter');
    await waitFor(() => daemon.named('credential').length >= 1, 'the code never went out');
  },
  'device code': async () => undefined
};

const reachState = async (flow, daemon, service, step) => {
  await flow.openContainer(service);
  await flow.logIn(service);
  await STEPS[step](flow, daemon);
  await flow.page.evaluate(settle);
  assert.match(await flow.rowText(service), new RegExp(LOGGING_IN));
};

const assertStepShown = async (flow, service, step) => {
  const dialog = flow.dialogs.last();
  const text = (await dialog.innerText()).replace(/\s+/g, ' ');
  if (step === 'phone wait') {
    assert.ok(text.includes(t('modals.steamAuth.mobileConfirmation.title')), text);
    assert.equal(await dialog.locator('input').count(), 0);
  } else if (step === 'code box') {
    assert.ok(text.includes(t('modals.steamAuth.twoFactor.title')), text);
    assert.equal(text.includes(LEAVE_EMPTY_HINT), false, 'leave-empty hint shown after reload');
    assert.equal(await dialog.locator('input').count(), 1);
    assert.equal(
      await dialog
        .getByRole('button', { name: t('modals.steamAuth.actions.confirm'), exact: true })
        .isDisabled(),
      true
    );
  } else if (step === 'sent code') {
    assert.ok(text.includes(t('modals.steamAuth.twoFactor.title')), text);
    assert.equal(text.includes(t('modals.steamAuth.mobileConfirmation.title')), false, text);
    assert.equal(await dialog.locator('input').count(), 1);
    assert.equal(
      await dialog
        .getByRole('button', { name: t('modals.steamAuth.actions.confirm'), exact: true })
        .isDisabled(),
      true
    );
  } else if (step === 'sent password' || step === 'sent epic code') {
    assert.ok(text.includes(SERVICES[service].waiting), text);
    assert.equal(await dialog.locator('input[type=password]').count(), 0);
    assert.equal(await dialog.locator('input').count(), 0);
  } else if (step === 'epic form') {
    assert.ok(text.includes(t('modals.epicAuth.enterCodeTitle')), text);
    assert.equal(await dialog.locator('input').count(), 1);
  } else if (step === 'device code') {
    assert.ok(text.includes('ABCD-1234'), text);
  }
};

const assertOldClock = (before, after, service) => {
  assert.notEqual(after, null, 'clock disappeared after reload');
  assert.ok(after <= before, `clock grew from ${before}s to ${after}s`);
  assert.ok(after < SERVICES[service].minutes * 60, `clock restarted to ${after}s`);
};

for (const [service, step] of ALL_STATES) {
  test(
    `P1 ${service}, ${step}: reload keeps Logging in, reads with attempt, opens same step with old clock`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, service, step);
          await flow.page.waitForTimeout(2000);
          const before = await flow.clock();
          assert.notEqual(before, null);
          daemon.calls.length = 0;
          await flow.reload();

          assert.equal(await flow.dialogs.count(), 0, 'a dialog opened by itself after reload');
          assert.match(await flow.rowText(service), new RegExp(LOGGING_IN));
          const reads = daemon.named('challenge', service);
          assert.equal(reads.length, 1, `expected one read, got ${JSON.stringify(reads)}`);
          assert.equal(reads[0].loginAttempt, '1');
          assert.equal(daemon.named('login', service).length, 0);

          await flow.openContainer(service);
          assert.match(await flow.dialogs.first().innerText(), new RegExp(LOGGING_IN));
          assert.equal(await flow.reuseButton().isDisabled(), true);
          assert.equal(await flow.logInButton(service).isDisabled(), false);

          daemon.calls.length = 0;
          await flow.logIn(service);
          assert.equal(daemon.named('login', service).length, 0);
          await assertStepShown(flow, service, step);
          assertOldClock(before, await flow.clock(), service);

          if (step === 'sent password') {
            daemon.ask(flow.hub, 'Steam', { credentialType: 'device-confirmation' });
            await waitFor(
              async () =>
                (await flow.dialogs.last().innerText()).includes(
                  t('modals.steamAuth.mobileConfirmation.title')
                ),
              'next prompt did not replace the waiting form'
            );
            assertOldClock(before, await flow.clock(), service);
          }
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

test(
  'P1 Steam, sent password: a failed challenge read (500) keeps Logging in with old clock',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await reachState(flow, daemon, 'Steam', 'sent password');
        await flow.page.waitForTimeout(2000);
        const before = await flow.clock();
        daemon.failChallenge = true;
        daemon.calls.length = 0;
        await flow.reload();

        assert.equal(await flow.dialogs.count(), 0);
        assert.match(await flow.rowText('Steam'), new RegExp(LOGGING_IN));
        assert.equal(daemon.named('challenge', 'Steam').length, 1);
        assert.equal(daemon.named('login', 'Steam').length, 0);
        await flow.openContainer('Steam');
        await flow.logIn('Steam');
        await assertStepShown(flow, 'Steam', 'sent password');
        assertOldClock(before, await flow.clock(), 'Steam');
      } finally {
        await flow.context.close();
      }
    });
  }
);

for (const [service, step] of ALL_STATES) {
  test(
    `P2 ${service}, ${step}: pushed sign-in after reload marks row Logged in and clears record`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, service, step);
          await flow.reload();
          assert.match(await flow.rowText(service), new RegExp(LOGGING_IN));
          daemon.authenticate(flow.hub, service);
          await waitFor(
            async () => (await flow.rowText(service)).includes(LOGGED_IN),
            `${service} row did not show ${LOGGED_IN}`
          );
          const matches = (await flow.rowText(service)).match(new RegExp(LOGGED_IN, 'g')) ?? [];
          assert.equal(matches.length, 1);
          assert.equal(await flow.record(service), null);
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

for (const [service, step] of ALL_STATES) {
  test(
    `P3 ${service}, ${step}: pushed refusal after reload shows failure and clears record`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, service, step);
          await flow.reload();
          assert.match(await flow.rowText(service), new RegExp(LOGGING_IN));
          daemon.calls.length = 0;
          daemon.end(flow.hub, service, { status: 'failed', stageKey: REFUSED_STAGE_KEY });
          await waitFor(
            async () => (await flow.rowText(service)).includes(LOGIN_FAILED),
            `${service} row did not show ${LOGIN_FAILED}`
          );
          await flow.openContainer(service);
          assert.ok((await flow.dialogs.first().innerText()).includes(REFUSED_TEXT));
          assert.equal(await flow.record(service), null);
          assert.equal(daemon.named('cancel-login', service).length, 0);
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

for (const [service, step] of ALL_STATES) {
  test(
    `P3 ended read ${service}, ${step}: refusal during reload is shown from read with no cancel`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, service, step);
          daemon.end(null, service, { status: 'failed', stageKey: REFUSED_STAGE_KEY });
          daemon.calls.length = 0;
          await flow.reload();
          await waitFor(
            async () => (await flow.rowText(service)).includes(LOGIN_FAILED),
            `${service} row did not show ${LOGIN_FAILED} from ended read`
          );
          await flow.openContainer(service);
          assert.ok((await flow.dialogs.first().innerText()).includes(REFUSED_TEXT));
          assert.equal(await flow.record(service), null);
          assert.equal(daemon.named('cancel-login', service).length, 0);
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

for (const [service, step] of ALL_STATES) {
  test(
    `P4 ${service}, ${step}: saved end expiring after reload cancels with signInExpired and shows timeout once`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, service, step);
          await flow.page.addInitScript((key) => {
            const raw = globalThis.sessionStorage.getItem(key);
            if (!raw) return;
            const saved = JSON.parse(raw);
            // Counted from the load, with time to open the dialog on a busy machine: an end that
            // passes before that click makes it start a new sign-in.
            saved.deadline = Date.now() + 8000;
            globalThis.sessionStorage.setItem(key, JSON.stringify(saved));
          }, `persistent-login-deadline:${service}`);
          daemon.calls.length = 0;
          await flow.reload();
          await flow.openContainer(service);
          await flow.logIn(service);
          await waitFor(
            () => daemon.named('cancel-login', service).length === 1,
            'expired sign-in did not cancel'
          );
          await flow.page.evaluate(settle);
          const cancels = daemon.named('cancel-login', service);
          assert.equal(cancels.length, 1);
          assert.equal(cancels[0].stopReason, EXPIRED_REASON);
          const dialogText = await flow.dialogs.last().innerText();
          const timeoutMatches = dialogText.split(TIMED_OUT_TEXT).length - 1;
          assert.equal(timeoutMatches, 1, `expected timeout once in: ${dialogText}`);
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

for (const [service, step] of ALL_STATES) {
  test(
    `P5 ${service}, ${step}: Cancel after reload sends session, first loginId, and attempt number`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, service, step);
          const [firstStart] = daemon.named('login', service);
          assert.ok(firstStart?.loginId);
          daemon.calls.length = 0;
          await flow.reload();
          await flow.openContainer(service);
          await flow.logIn(service);
          await flow.dialogs.last().getByRole('button', { name: 'Cancel', exact: true }).click();
          await waitFor(
            () => daemon.named('cancel-login', service).length === 1,
            'cancel-login was not sent'
          );
          await waitFor(
            async () => (await flow.rowText(service)).includes(LOGIN_REQUIRED),
            `row did not return to ${LOGIN_REQUIRED}`
          );
          const [cancel] = daemon.named('cancel-login', service);
          assert.equal(cancel.sessionId, `pc-${service}`);
          assert.equal(cancel.loginId, firstStart.loginId);
          assert.equal(cancel.loginAttempt, 1);
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

test(
  'P6 Steam: phone prompt arriving while page reloads sends exactly one confirm after read',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await reachState(flow, daemon, 'Steam', 'sent password');
        const phone = daemon.ask(null, 'Steam', { credentialType: 'device-confirmation' });
        daemon.calls.length = 0;
        await flow.reload();
        await waitFor(
          () =>
            daemon
              .named('credential', 'Steam')
              .some(({ id, credential }) => id === phone.challengeId && credential === 'confirm'),
          'confirm did not go out after read'
        );
        const confirms = daemon
          .named('credential', 'Steam')
          .filter(({ id, credential }) => id === phone.challengeId && credential === 'confirm');
        assert.equal(confirms.length, 1);
      } finally {
        await flow.context.close();
      }
    });
  }
);

test(
  'P7 Steam: rebuilt phone wait after reload still ends signed in',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await flow.openContainer('Steam');
        await flow.logIn('Steam');
        await sendPassword(flow, daemon);
        daemon.ask(flow.hub, 'Steam', { credentialType: 'device-confirmation' });
        await waitFor(() => daemon.named('credential').length >= 3, 'the confirm never went out');
        await flow.page.evaluate(settle);
        daemon.calls.length = 0;
        await flow.reload();
        assert.match(await flow.rowText('Steam'), new RegExp(LOGGING_IN));
        daemon.authenticate(flow.hub, 'Steam');
        await waitFor(
          async () => (await flow.rowText('Steam')).includes(LOGGED_IN),
          'rebuilt phone wait did not end signed in'
        );
        assert.equal(await flow.record('Steam'), null);
      } finally {
        await flow.context.close();
      }
    });
  }
);

test(
  'P8 a: held read with pushed prompt from another operation clears record and writes no error',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await reachState(flow, daemon, 'Steam', 'phone wait');
        daemon.end(null, 'Steam', { status: 'failed', stageKey: REFUSED_STAGE_KEY });
        daemon.holdChallenge = deferred();
        daemon.calls.length = 0;
        await flow.reload();
        await waitFor(() => daemon.named('challenge', 'Steam').length === 1, 'read never went out');
        daemon.otherSignIn(flow.hub, 'Steam', { credentialType: 'username' });
        await waitFor(
          async () => (await flow.rowText('Steam')).includes(LOGIN_REQUIRED),
          'row did not return to Login required on foreign push'
        );
        daemon.holdChallenge.resolve();
        await flow.page.waitForTimeout(300);
        assert.match(await flow.rowText('Steam'), new RegExp(LOGIN_REQUIRED));
        assert.equal(await flow.record('Steam'), null);
        assert.equal(daemon.named('cancel-login', 'Steam').length, 0);
        await flow.openContainer('Steam');
        assert.equal((await flow.dialogs.first().innerText()).includes(REFUSED_TEXT), false);
      } finally {
        await flow.context.close();
      }
    });
  }
);

test(
  'P8 b: read returning another operation prompt clears record and writes no error',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await reachState(flow, daemon, 'Steam', 'phone wait');
        daemon.end(null, 'Steam', { status: 'failed', stageKey: REFUSED_STAGE_KEY });
        daemon.otherSignIn(null, 'Steam', { credentialType: 'username' });
        daemon.calls.length = 0;
        await flow.reload();
        await waitFor(
          async () => (await flow.rowText('Steam')).includes(LOGIN_REQUIRED),
          'row did not return to Login required on foreign read'
        );
        assert.equal(await flow.record('Steam'), null);
        assert.equal(daemon.named('cancel-login', 'Steam').length, 0);
        await flow.openContainer('Steam');
        assert.equal(
          (await flow.dialogs.first().innerText()).includes(
            t('prefill.persistent.errors.noResult')
          ),
          false
        );
      } finally {
        await flow.context.close();
      }
    });
  }
);

for (const mode of ['NotAuthenticated', 'LoggingIn', 'omitted']) {
  test(
    `P9 Steam, sent password: 204 followed by session list ${mode}`,
    runsIfPlaywright,
    async () => {
      await withBrowser(async (browser) => {
        const daemon = signInServer(Object.keys(SERVICES));
        const flow = await openSchedules(browser, daemon);
        try {
          await reachState(flow, daemon, 'Steam', 'sent password');
          const steam = daemon.containers.get('Steam');
          if (mode === 'omitted') steam.omitFromSessions = true;
          else steam.authState = mode;
          daemon.calls.length = 0;
          await flow.reload();
          if (mode === 'NotAuthenticated') {
            await waitFor(
              async () => (await flow.rowText('Steam')).includes(LOGIN_REQUIRED),
              'NotAuthenticated did not clear running sign-in'
            );
            assert.equal(await flow.record('Steam'), null);
            assert.equal(daemon.named('cancel-login', 'Steam').length, 0);
          } else {
            await waitFor(
              () => daemon.named('sessions').length > 0,
              'the session list was not read after reload'
            );
            await flow.page.waitForTimeout(300);
            assert.match(await flow.rowText('Steam'), new RegExp(LOGGING_IN));
          }
        } finally {
          await flow.context.close();
        }
      });
    }
  );
}

test(
  'P10 Steam phone wait survives another page and back, sees missed refusal, and stays independent of Epic',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await reachState(flow, daemon, 'Steam', 'phone wait');
        await flow.page.waitForTimeout(2000);
        const before = await flow.clock();
        await flow.reload();
        await flow.leave();
        await flow.backToSchedules();
        assert.match(await flow.rowText('Steam'), new RegExp(LOGGING_IN));
        await flow.openContainer('Steam');
        await flow.logIn('Steam');
        assertOldClock(before, await flow.clock(), 'Steam');

        // Reload without canceling so Steam stays active while Epic starts beside it.
        await flow.reload();
        await flow.openContainer('Epic');
        await flow.logIn('Epic');
        assert.match(await flow.rowText('Steam'), new RegExp(LOGGING_IN));
        assert.match(await flow.rowText('Epic'), new RegExp(LOGGING_IN));

        await flow.leave();
        daemon.end(null, 'Steam', { status: 'failed', stageKey: REFUSED_STAGE_KEY });
        await flow.backToSchedules();
        await waitFor(
          async () => !(await flow.rowText('Steam')).includes(LOGGING_IN),
          'Steam still reads Logging in after a missed refusal'
        );
      } finally {
        await flow.context.close();
      }
    });
  }
);

test(
  'P11 a tab without a record ignores another person sign-in push',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      daemon.containers.get('Steam').authState = 'LoggingIn';
      const flow = await openSchedules(browser, daemon);
      try {
        daemon.ask(flow.hub, 'Steam', { credentialType: 'username' });
        await flow.page.waitForTimeout(300);
        assert.match(await flow.rowText('Steam'), new RegExp(LOGIN_REQUIRED));
        assert.equal(daemon.named('challenge', 'Steam').length, 0);
        assert.equal(daemon.named('cancel-login', 'Steam').length, 0);
      } finally {
        await flow.context.close();
      }
    });
  }
);

test(
  'P12 saved login in flight disables Log in to Steam after another page and back',
  runsIfPlaywright,
  async () => {
    await withBrowser(async (browser) => {
      const daemon = signInServer(Object.keys(SERVICES));
      const flow = await openSchedules(browser, daemon);
      try {
        await flow.openContainer('Steam');
        daemon.holdStart = true;
        await flow.reuseButton().click();
        await waitFor(
          () => daemon.named('login', 'Steam').length === 1,
          'saved login never started'
        );
        assert.equal(await flow.logInButton('Steam').isDisabled(), true);
        await flow.leave();
        await flow.backToSchedules();
        await flow.openContainer('Steam');
        assert.equal(await flow.logInButton('Steam').isDisabled(), true);
      } finally {
        await flow.context.close();
      }
    });
  }
);
