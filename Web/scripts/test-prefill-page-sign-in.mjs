import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import {
  ApiError,
  ask,
  CODE_STEPS,
  deferred,
  messages,
  openTabOn,
  sendCode
} from './login-hook-drivers.mjs';
import { compileToUrl, loadApi } from './transpile-module.mjs';

const { cancelAuthModalLogin } = await import(
  await compileToUrl('../src/components/modals/auth/authModalCancel.ts')
);

const PLATFORMS = ['Steam', 'Epic', 'Xbox'];
const FIRST_PROMPT = { Steam: 'username', Epic: 'authorization-url', Xbox: 'device-code' };
const ATTEMPT_MS = { Steam: 600_000, Epic: 300_000, Xbox: 600_000 };
const PHONE_MS = 120_000;
const EXPIRED = 'common.notifications.warnings.signInExpired';

const freezeClock = (t) =>
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'], now: Date.parse('2026-09-13T12:00:00Z') });
const pass = async (t, ms) => {
  t.mock.timers.tick(ms);
  await turns(2);
};

/** Answers each sign-in's own start: `replies` maps a login key to its prompt. */
const answerStarts = (flow, replies) => {
  flow.startReply = async (key) => replies[key];
};

const cancelInDialog = (page) => {
  const { actions } = page.render();
  cancelAuthModalLogin({
    setIsSubmitting: () => undefined,
    cancelPendingRequest: actions.cancelPendingRequest,
    resetAuthForm: actions.resetAuthForm,
    onClose: () => undefined
  });
};

/** Signs a page in as far as its first prompt; for Steam the name and the password went out. */
const reachFirstPrompt = async (flow, page, platform) => {
  answerStarts(flow, { [page.key]: ask('first', FIRST_PROMPT[platform]) });
  void page.logIn();
  await turns(3);
};

/** Steam, after the name and the password: the phone approval is asked. */
const reachPhone = async (flow, page) => {
  answerStarts(flow, { [page.key]: ask('first', 'username') });
  void page.logIn();
  await turns(2);
  page.prompt(ask('second', 'password'));
  await turns(2);
  page.prompt(ask('phone', 'device-confirmation'));
  await turns(2);
};

const besidePhone = () => ask('code', '2fa', { duringPhoneApproval: true });

// ---- 1. Two sign-ins at once ------------------------------------------------------------------

/** The always-on container of `platform`, spoken to as the pages are. */
const containerSide = (flow, platform) => ({
  key: platform,
  start: () => {
    flow.store.setPersistentLoginStartSessionId(platform, 'session');
    return flow.render().actions.start();
  },
  prompt: () =>
    flow.handlers.get(`challenge:${platform}`)({
      sessionId: 'session',
      challenge: ask('container-next', FIRST_PROMPT[platform], { sessionId: 'session' })
    }),
  refusal: () =>
    flow.handlers.get(`session:${platform}`)({
      id: 'session',
      loginWaitKey: null,
      loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'container-refused' }
    }),
  success: () =>
    flow.handlers.get(`auth:${platform}`)({ sessionId: 'session', authState: 'Authenticated' })
});
const pageSide = (page, platform) => ({
  key: page.key,
  start: () => page.render().actions[platform === 'Steam' ? 'start' : 'handleAuthenticate'](),
  prompt: () =>
    page.prompt(ask('page-next', FIRST_PROMPT[platform], { sessionId: page.sessionId })),
  refusal: () =>
    page.session({
      authState: 'NotAuthenticated',
      loginAttempt: 8,
      loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'page-refused' }
    }),
  success: () => page.state('Authenticated', 8)
});

for (const platform of PLATFORMS)
  for (const pair of ['container and page', 'page and page'])
    for (const order of ['first moves', 'second moves'])
      test(`1 ${platform}, ${pair}, ${order}: a prompt, a refusal, a time-out and a success change nothing in the other`, async (t) => {
        for (const event of ['prompt', 'refusal', 'success', 'time-out']) {
          t.mock.timers.reset();
          freezeClock(t);
          const flow = await openTabOn(t, undefined, platform);
          const second = pageSide(await flow.sessionDriver(platform, 'page'), platform);
          const first =
            pair === 'container and page'
              ? containerSide(flow, platform)
              : pageSide(await flow.sessionDriver(platform, 'other'), platform);
          answerStarts(flow, {
            [platform]: ask('container', FIRST_PROMPT[platform], { sessionId: 'session' }),
            [`${platform}:page`]: ask('page', FIRST_PROMPT[platform]),
            [`${platform}:other`]: ask('other', FIRST_PROMPT[platform], { sessionId: 'other' })
          });
          const [mover, still] = order === 'first moves' ? [first, second] : [second, first];
          await mover.start();
          await pass(t, 30_000);
          await still.start();
          const before = flow.store.getPersistentLoginState(still.key);
          assert.notEqual(before.pendingChallenge, null, 'the other sign-in shows its prompt');
          if (event === 'time-out') await pass(t, ATTEMPT_MS[platform] - 30_000);
          else mover[event]();
          await turns(2);
          const moved = flow.store.getPersistentLoginState(mover.key);
          if (event === 'prompt') assert.match(moved.pendingChallenge.challengeId, /-next$/);
          if (event === 'refusal') assert.match(moved.error.text, /-refused$/);
          if (event === 'success') assert.equal(moved.authenticated, true);
          if (event === 'time-out') assert.equal(moved.endReason, 'timedOut');
          assert.equal(flow.store.getPersistentLoginState(still.key), before, event);
          assert.equal(
            flow.calls.filter(([call, key]) => call === 'cancel' && key === still.key).length,
            0
          );
        }
      });

// ---- 2. The first form is submitted and refused -------------------------------------------------

for (const [label, refusal, shown] of [
  [
    '403',
    new ApiError(403, { error: 'errors.prefill.banned', stageKey: 'errors.prefill.banned' }),
    'errors.prefill.banned'
  ],
  ['503', new ApiError(503, { error: 'unavailable' }), 'unavailable'],
  ['dropped connection', new TypeError('Failed to fetch'), 'common.errors.serverUnreachable']
])
  test(`2 Steam: the name goes out and is refused (${label}): the text shows and Log in works again`, async (t) => {
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    flow.provide = async () => {
      throw refusal;
    };
    await reachFirstPrompt(flow, page, 'Steam');
    const { state } = page.render();
    assert.equal(state.error, shown);
    assert.equal(state.loading, false);
    flow.provide = async () => undefined;
    void page.logIn();
    await turns(2);
    assert.deepEqual(
      page.sent('submit').map(([, , , credential]) => credential),
      ['alice', 'alice']
    );
  });

test('2 Steam: a banned name, whose ending is pushed before the refusal: the text shows and the next Log in resumes the prompt', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  const sent = deferred();
  flow.provide = () => sent.promise;
  await reachFirstPrompt(flow, page, 'Steam');
  page.session({
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'errors.prefill.banned' }
  });
  sent.reject(new ApiError(403, { error: 'banned', stageKey: 'errors.prefill.banned' }));
  await turns(2);
  assert.equal(page.render().state.error, 'errors.prefill.banned');
  assert.equal(page.render().state.loading, false);
  flow.provide = async () => undefined;
  // The server resumes the open prompt under the same id and the same number.
  void page.logIn();
  await turns(3);
  page.prompt(ask('second', 'password'));
  await turns(2);
  assert.deepEqual(
    page.sent('submit').map(([, , , credential]) => credential),
    ['alice', 'alice', 'secret']
  );
});

test('2 Steam: a refused sign-in shows its reason in the dialog and draws no popup of its own', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  globalThis.loginTest.notified = [];
  await reachFirstPrompt(flow, page, 'Steam');
  page.session({
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'prefill.auth.signInRefused' }
  });
  assert.equal(page.render().state.error, 'prefill.auth.signInRefused');
  assert.deepEqual(globalThis.loginTest.notified, []);
});

// ---- 3. A session that was signed in and dropped ------------------------------------------------

test('3 Steam: after a dropped sign-in the first Log in sends name and password and ends only with the push', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  page.state('Authenticated', 7);
  assert.equal(page.render().state.authenticated, true);
  page.state('NotAuthenticated', 7);
  let done = false;
  answerStarts(flow, { [page.key]: ask('first', 'username') });
  const submitted = page.logIn().then((result) => {
    done = true;
    return result;
  });
  await turns(2);
  page.prompt(ask('second', 'password'));
  await turns(2);
  assert.deepEqual(
    page.sent('submit').map(([, , , credential]) => credential),
    ['alice', 'secret']
  );
  assert.equal(page.render().state.authenticated, false);
  assert.equal(done, false);
  page.state('Authenticated', 8);
  assert.equal(await submitted, true);
  assert.equal(page.render().state.authenticated, true);
});

for (const platform of ['Epic', 'Xbox'])
  test(`3 ${platform}: after a dropped sign-in the first Log in shows its prompt`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    page.state('Authenticated', 7);
    await reachFirstPrompt(flow, page, platform);
    assert.equal(page.render().state.authenticated, false);
    assert.equal(page.render().state.hasChallenge, true);
  });

// ---- 4 and 5. Cancel ----------------------------------------------------------------------------

for (const platform of PLATFORMS)
  for (const order of ['before', 'after', 'before, and the first start never began,'])
    test(`4 ${platform}: Cancel while the start is held; the next prompt comes ${order} the answer to the cancel`, async (t) => {
      const flow = await openTabOn(t, undefined, platform);
      const page = await flow.sessionDriver(platform);
      page.session({ authState: 'NotAuthenticated', loginAttempt: 7 });
      const held = deferred();
      const canceled = deferred();
      flow.startReply = () => held.promise;
      flow.cancel = () => canceled.promise;
      void page.logIn();
      await turns(1);
      const loginId = page.sent('start')[0].at(-1);
      cancelInDialog(page);
      const cancels = page.sent('cancel');
      assert.equal(cancels.length, 1);
      assert.equal(cancels[0][3].loginId, loginId);
      assert.equal(cancels[0][4], undefined, 'a person cancels without a reason');

      const began = !order.includes('never began');
      if (began) {
        page.state('LoggingIn', 8);
        page.prompt(ask('on-its-way', FIRST_PROMPT[platform], { attempt: 8 }));
        assert.equal(page.render().state.hasChallenge, false);
        assert.equal(page.render().state.error, null);
      }

      const next = deferred();
      flow.startReply = () => next.promise;
      void page.logIn();
      await turns(1);
      if (order === 'after') {
        canceled.resolve();
        await turns(2);
      }
      page.prompt(ask('next', FIRST_PROMPT[platform], { attempt: began ? 9 : 8 }));
      assert.equal(page.entry.pendingChallenge?.challengeId, 'next');
      canceled.resolve();
      held.reject(new ApiError(400, { error: 'canceled' }));
      await turns(3);
      assert.equal(page.entry.pendingChallenge?.challengeId, 'next');
      assert.equal(page.render().state.error, null);
      assert.equal(
        page.sent('cancel').length,
        1,
        'the late answer of the first start sends no second cancel'
      );
    });

for (const platform of PLATFORMS)
  test(`5 ${platform}: a Cancel fails, Log in resumes the same attempt, and the next prompt shows`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    page.session({ authState: 'NotAuthenticated', loginAttempt: 7 });
    await reachFirstPrompt(flow, page, platform);
    flow.cancel = async () => {
      throw new ApiError(502, {});
    };
    cancelInDialog(page);
    await turns(3);
    assert.equal(page.render().state.error, 'prefill.errors.cancelLoginFailed');
    void page.logIn();
    await turns(3);
    assert.equal(page.render().state.hasChallenge, true);
    page.prompt(ask('later', platform === 'Steam' ? 'password' : FIRST_PROMPT[platform]));
    assert.equal(page.entry.pendingChallenge.challengeId, 'later');
  });

// ---- 6. Signed in while nobody listened ---------------------------------------------------------

for (const platform of PLATFORMS)
  test(`6 ${platform}: signed in while no push arrived: the session says so after the clock ended`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    await reachFirstPrompt(flow, page, platform);
    await pass(t, ATTEMPT_MS[platform]);
    assert.notEqual(page.render().state.error, null);
    page.session({ authState: 'Authenticated', loginAttempt: 8 });
    assert.equal(page.render().state.authenticated, true);
    assert.equal(page.render().state.error, null);
  });

for (const platform of PLATFORMS)
  test(`6 ${platform}: a success after an answered Cancel counts, and "signed out" of that attempt clears it`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    await reachFirstPrompt(flow, page, platform);
    cancelInDialog(page);
    await turns(3);
    assert.equal(page.sent('cancel').length, 1);
    page.state('Authenticated', 8);
    assert.equal(page.render().state.authenticated, true, 'signed in');
    page.state('NotAuthenticated', 8);
    assert.equal(page.render().state.authenticated, false, 'signed out');
  });

// ---- 7. An older sign-in while this tab's start has no answer -------------------------------------

for (const platform of PLATFORMS)
  test(`7 ${platform}: a push and a read of the attempt before this start are ignored until it answers`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    page.session({ authState: 'LoggingIn', loginAttempt: 7 });
    const held = deferred();
    flow.startReply = () => held.promise;
    void page.logIn();
    await turns(1);
    page.prompt(ask('old', FIRST_PROMPT[platform], { attempt: 7 }));
    assert.equal(page.entry.pendingChallenge, null, 'push');
    flow.poll = async () => ask('old', FIRST_PROMPT[platform], { attempt: 7 });
    await page.read();
    assert.equal(page.entry.pendingChallenge, null, 'read');
    page.session({
      authState: 'NotAuthenticated',
      loginAttempt: 7,
      loginEnding: { loginAttempt: 7, status: 'failed', stageKey: 'old-refused' }
    });
    assert.equal(page.render().state.error, null, 'ending');
    held.resolve(ask('own', FIRST_PROMPT[platform], { attempt: 8 }));
    await turns(3);
    assert.equal(page.entry.pendingChallenge.challengeId, 'own');
    page.prompt(ask('own-2', FIRST_PROMPT[platform], { attempt: 8 }));
    assert.equal(page.entry.pendingChallenge.challengeId, 'own-2');
  });

for (const platform of PLATFORMS)
  for (const [late, order] of [
    ['the start', ['start']],
    ['the start, then of its Cancel', ['start', 'cancel']],
    ['its Cancel, then of the start', ['cancel', 'start']]
  ])
    test(`7 ${platform}: an older success counts while a new start is out, and the late answer of ${late} changes nothing`, async (t) => {
      const flow = await openTabOn(t, undefined, platform);
      const page = await flow.sessionDriver(platform);
      await reachFirstPrompt(flow, page, platform);
      cancelInDialog(page);
      await turns(3);
      const start = deferred();
      const canceled = deferred();
      flow.startReply = () => start.promise;
      flow.cancel = () => canceled.promise;
      void page.logIn();
      await turns(1);
      if (order.includes('cancel')) cancelInDialog(page);
      page.state('Authenticated', 8);
      assert.equal(page.render().state.authenticated, true, 'an older success');
      const answers = {
        start: () => start.resolve({ status: 'logged-in', sessionId: page.sessionId }),
        cancel: () => canceled.reject(new ApiError(502, {}))
      };
      for (const answer of order) {
        answers[answer]();
        await turns(3);
        assert.equal(page.render().state.authenticated, true, `after the answer of the ${answer}`);
        assert.equal(page.render().state.error, null);
        assert.equal(page.render().state.hasChallenge, false);
      }
      page.state('NotAuthenticated', 8);
      assert.equal(page.render().state.authenticated, false, 'signed out');
    });

// ---- 8. A reload ----------------------------------------------------------------------------------

/** Leaves the page as a reload does and opens it again on what the tab saved. */
const reload = async (t, flow, platform, session, answer) => {
  const storage = globalThis.sessionStorage;
  flow.hide();
  flow.depart();
  const back = await openTabOn(t, storage, platform);
  const page = await back.sessionDriver(platform);
  back.poll = async () => answer;
  page.session(session);
  back.store.restorePersistentLoginClock(page.key, page.sessionId, messages);
  await page.read();
  return { back, page };
};

for (const [label, platform, type] of [
  ['email code', 'Steam', 'steamguard'],
  ['app code', 'Steam', '2fa'],
  ['Epic code', 'Epic', 'authorization-url'],
  ['device code', 'Xbox', 'device-code']
])
  test(`8 ${platform}, ${label}: a reload comes back to the same step with the same end`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    await reachFirstPrompt(flow, page, platform);
    page.prompt(ask('step', type));
    await pass(t, 40_000);
    const { loginDeadline } = page.entry;
    const after = await reload(
      t,
      flow,
      platform,
      { authState: 'LoggingIn', loginAttempt: 8 },
      ask('step', type)
    );
    assert.equal(after.page.entry.pendingChallenge?.challengeId, 'step');
    assert.equal(after.page.entry.loginDeadline, loginDeadline);
    assert.equal(after.page.render().state.error, null);
    assert.equal(after.back.calls.filter(([call]) => call === 'start').length, 0);
  });

test('8 Steam, phone approval: a reload keeps the rest of the 2 minutes', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  await pass(t, 40_000);
  const after = await reload(
    t,
    flow,
    'Steam',
    { authState: 'DeviceConfirmationRequired', loginAttempt: 8 },
    besidePhone()
  );
  assert.equal(after.page.render().state.waitingForMobileConfirmation, true);
  await pass(t, PHONE_MS - 40_000 - 1000);
  assert.equal(after.page.render().state.waitingForMobileConfirmation, true);
  await pass(t, 1000);
  assert.equal(after.page.render().state.error, 'prefill.auth.approvalTimedOut');
  assert.deepEqual(
    after.page.sent('cancel').map(([, , , identity, reason]) => [identity.loginAttempt, reason]),
    [[8, EXPIRED]]
  );
});

test('8 Steam, open code box: a reload keeps it open and starts no phone limit', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  page.prompt(besidePhone());
  page.render().actions.switchToManualCode();
  assert.equal(page.render().state.needsTwoFactor, true);
  const after = await reload(
    t,
    flow,
    'Steam',
    { authState: 'DeviceConfirmationRequired', loginAttempt: 8 },
    besidePhone()
  );
  assert.equal(after.page.render().state.needsTwoFactor, true);
  await pass(t, PHONE_MS + 1000);
  assert.equal(after.page.render().state.needsTwoFactor, true);
  assert.equal(after.page.sent('cancel').length, 0);
});

for (const platform of ['Steam', 'Epic'])
  test(`8 ${platform}: a reload after a step went out keeps the sign-in running with the same end`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    await reachFirstPrompt(flow, page, platform);
    if (platform === 'Steam') page.prompt(ask('second', 'password'));
    else void sendCode(page, 'authorization-url');
    await pass(t, 20_000);
    const { loginDeadline } = page.entry;
    const after = await reload(
      t,
      flow,
      platform,
      { authState: 'LoggingIn', loginAttempt: 8 },
      undefined
    );
    assert.equal(after.page.entry.loading, true);
    assert.equal(after.page.entry.loginDeadline, loginDeadline);
    after.page.prompt(ask('next', platform === 'Steam' ? '2fa' : 'authorization-url'));
    assert.equal(after.page.entry.pendingChallenge?.challengeId, 'next');
    assert.equal(after.page.entry.loginDeadline, loginDeadline);
  });

for (const platform of PLATFORMS)
  test(`8 ${platform}: a reload before the first prompt keeps the sign-in, and its prompt is taken`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    flow.startReply = () => new Promise(() => undefined);
    void page.logIn();
    await turns(1);
    await pass(t, 5000);
    const { loginDeadline, loginId } = page.entry;
    const after = await reload(
      t,
      flow,
      platform,
      { authState: 'LoggingIn', loginAttempt: 8 },
      undefined
    );
    assert.equal(after.page.entry.loading, true);
    assert.equal(after.page.entry.loginDeadline, loginDeadline);
    after.page.prompt(ask('first', FIRST_PROMPT[platform]));
    assert.equal(after.page.entry.pendingChallenge?.challengeId, 'first');
    assert.equal(after.page.render().state.error, null);
    assert.equal(after.page.entry.loginDeadline, loginDeadline);
    cancelInDialog(after.page);
    assert.equal(after.page.sent('cancel')[0][3].loginId, loginId);
  });

test('8 Steam: a reload before the first prompt, and the session says that nothing runs: at rest, no cancel', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  flow.startReply = () => new Promise(() => undefined);
  void page.logIn();
  await turns(1);
  const after = await reload(
    t,
    flow,
    'Steam',
    { authState: 'NotAuthenticated', loginAttempt: 7 },
    undefined
  );
  assert.equal(after.page.entry.loading, false);
  assert.equal(after.page.render().state.error, null);
  await pass(t, ATTEMPT_MS.Steam);
  assert.equal(after.page.sent('cancel').length, 0);
  assert.equal(after.page.render().state.error, null);
});

// ---- 9. Two tabs --------------------------------------------------------------------------------

test('9 Steam, two tabs: the code box open in the tab that started it, 2 minutes pass, then its Cancel', async (t) => {
  freezeClock(t);
  const one = await openTabOn(t);
  const starter = await one.sessionDriver();
  const two = await openTabOn(t);
  const other = await two.sessionDriver();
  await reachPhone(one, starter);
  other.prompt(ask('phone', 'device-confirmation'));
  for (const tab of [starter, other]) tab.prompt(besidePhone());
  starter.render().actions.switchToManualCode();
  await pass(t, PHONE_MS + 1000);
  assert.equal(starter.sent('cancel').length + other.sent('cancel').length, 0);
  assert.equal(starter.render().state.needsTwoFactor, true);
  assert.equal(other.render().state.waitingForMobileConfirmation, true);
  assert.equal(other.render().state.error, null);

  cancelInDialog(starter);
  await turns(2);
  const canceled = {
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: { loginAttempt: 8, status: 'canceled', stageKey: 'canceled-text' }
  };
  starter.session(canceled);
  other.session(canceled);
  assert.equal(other.render().state.error, null);
  assert.equal(other.render().state.hasChallenge, false);
  assert.equal(other.sent('cancel').length, 0);
});

for (const platform of PLATFORMS)
  test(`9 ${platform}, two tabs: a prompt shows in the other tab, whose clock ends nothing`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const other = await flow.sessionDriver(platform);
    other.session({ authState: 'LoggingIn', loginAttempt: 8 });
    const type = platform === 'Steam' ? '2fa' : FIRST_PROMPT[platform];
    other.prompt(ask('step', type));
    assert.equal(other.render().state.error, null);
    assert.equal(other.render().state.hasChallenge, true);
    assert.equal(other.entry.loginDeadline, Date.now() + ATTEMPT_MS[platform]);
    await pass(t, ATTEMPT_MS[platform] + 1000);
    assert.equal(other.sent('cancel').length, 0);
    assert.equal(other.render().state.error, null);
    other.state('Authenticated', 8);
    assert.equal(other.render().state.authenticated, true);
  });

test('9 Steam, two tabs: the other tab reloads, and its clock still ends nothing', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const other = await flow.sessionDriver();
  other.session({ authState: 'TwoFactorRequired', loginAttempt: 8 });
  other.prompt(ask('step', '2fa'));
  const after = await reload(
    t,
    flow,
    'Steam',
    { authState: 'TwoFactorRequired', loginAttempt: 8 },
    ask('step', '2fa')
  );
  assert.equal(after.page.render().state.needsTwoFactor, true);
  assert.equal(after.page.render().state.error, null);
  await pass(t, ATTEMPT_MS.Steam + 1000);
  assert.equal(after.page.sent('cancel').length, 0);
});

test('9 Steam: this tab shows the text of its own canceled sign-in', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  page.session({
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: { loginAttempt: 8, status: 'canceled', stageKey: 'canceled-text' }
  });
  assert.equal(page.render().state.error, 'canceled-text');
});

// ---- 10. The confirm of a phone approval ----------------------------------------------------------

for (const order of ['push before the answer', 'push after the answer', 'push twice'])
  test(`10 Steam, ${order}: one confirm goes out`, async (t) => {
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    const phone = ask('phone', 'device-confirmation');
    const held = deferred();
    flow.startReply = () => held.promise;
    void page.logIn();
    await turns(1);
    if (order === 'push before the answer') page.prompt(phone);
    held.resolve(phone);
    await turns(3);
    if (order !== 'push before the answer') page.prompt(phone);
    if (order === 'push twice') page.prompt(phone);
    await turns(3);
    assert.equal(page.render().state.waitingForMobileConfirmation, true);
    assert.deepEqual(
      page.sent('submit').map(([, , sentFor, credential]) => [sentFor.challengeId, credential]),
      [['phone', 'confirm']]
    );
  });

// ---- 11. Time-outs --------------------------------------------------------------------------------

test('11 Steam: a phone approval that nobody gives ends after 2 minutes with its own sentence', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  const loginId = page.sent('start')[0].at(-1);
  await pass(t, PHONE_MS - 1000);
  assert.equal(page.sent('cancel').length, 0);
  await pass(t, 1000);
  assert.equal(page.render().state.error, 'prefill.auth.approvalTimedOut');
  assert.deepEqual(
    page.sent('cancel').map(([, , , identity, reason]) => [identity, reason]),
    [[{ loginId, loginAttempt: 8 }, EXPIRED]]
  );
});

test('11 Steam: a phone approval that comes back as its code ask after a failed Cancel gets its own 2 minutes', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  page.prompt(besidePhone());
  await pass(t, 40_000);
  const answerCancel = flow.cancel;
  flow.cancel = async () => {
    throw new ApiError(502, {});
  };
  cancelInDialog(page);
  await turns(3);
  assert.equal(page.render().state.error, 'prefill.errors.cancelLoginFailed');
  flow.cancel = answerCancel;

  answerStarts(flow, { [page.key]: besidePhone() });
  void page.logIn();
  await turns(3);
  assert.equal(page.render().state.waitingForMobileConfirmation, true);
  assert.equal(page.entry.phoneWaitCode?.challengeId, 'code', 'the page offers the code');
  assert.equal(page.entry.phoneDeadline, Date.now() + PHONE_MS);
  const canceled = page.sent('cancel').length;
  await pass(t, PHONE_MS - 1000);
  assert.equal(page.sent('cancel').length, canceled);
  await pass(t, 1000);
  assert.equal(page.render().state.error, 'prefill.auth.approvalTimedOut');
  const loginId = page.sent('start').at(-1).at(-1);
  assert.deepEqual(
    page
      .sent('cancel')
      .slice(canceled)
      .map(([, , , identity, reason]) => [identity, reason]),
    [[{ loginId, loginAttempt: 8 }, EXPIRED]]
  );
});

for (const [platform, type, sentence] of [
  ['Steam', 'steamguard', 'prefill.persistent.loginTimedOut'],
  ['Epic', 'authorization-url', 'prefill.persistent.loginTimedOut'],
  ['Xbox', 'device-code', 'prefill.auth.deviceCodeExpired']
])
  test(`11 ${platform}: the whole sign-in ends with ${sentence}, and the cancel names it`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    await reachFirstPrompt(flow, page, platform);
    page.prompt(ask('step', type));
    if (platform !== 'Xbox') {
      void sendCode(page, type);
      await turns(2);
    }
    const loginId = page.sent('start')[0].at(-1);
    await pass(t, ATTEMPT_MS[platform]);
    assert.equal(page.render().state.error, sentence);
    assert.deepEqual(
      page.sent('cancel').map(([, , , identity, reason]) => [identity, reason]),
      [[{ loginId, loginAttempt: 8 }, EXPIRED]]
    );
  });

test('11 Steam: the open code box ends the phone limit, and no later prompt starts it again', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  page.prompt(besidePhone());
  page.render().actions.switchToManualCode();
  page.prompt(ask('phone-2', 'device-confirmation'));
  await pass(t, PHONE_MS + 1000);
  assert.equal(page.sent('cancel').length, 0);
  assert.equal(page.render().state.error, null);
  assert.equal(page.entry.loginDeadline, Date.now() - PHONE_MS - 1000 + ATTEMPT_MS.Steam);
});

// ---- 12. An ending that was missed ------------------------------------------------------------------

for (const platform of PLATFORMS)
  test(`12 ${platform}: a sign-in that ended while the connection was down: the read shows it at once`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    await reachFirstPrompt(flow, page, platform);
    flow.poll = async () => ({
      status: 'ended',
      sessionId: 'page',
      loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'refused-text' }
    });
    await page.read();
    assert.equal(page.render().state.error, 'refused-text');
    assert.equal(page.render().state.loading, false);
    assert.equal(page.sent('poll')[0][3], 8);
  });

// ---- 13. The account name ---------------------------------------------------------------------------

test('13 Steam: after a Cancel the account name stays for the page and goes for the container', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachFirstPrompt(flow, page, 'Steam');
  cancelInDialog(page);
  await turns(3);
  assert.equal(page.render().state.username, 'alice');
  assert.equal(page.render().state.password, '');

  flow.reply = ask('container', 'username', { sessionId: 'session' });
  flow.startReply = async () => flow.reply;
  await flow.start();
  flow.render().actions.setUsername('bob');
  cancelInDialog(flow);
  await turns(3);
  assert.equal(flow.render().state.username, '');
});

for (const ending of ['refused', 'timed out', 'signed in'])
  test(`13 Steam: ${ending}: the account name stays for the page, the password goes`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    await reachPhone(flow, page);
    page.render();
    if (ending === 'refused')
      page.session({
        authState: 'NotAuthenticated',
        loginAttempt: 8,
        loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'refused' }
      });
    if (ending === 'timed out') await pass(t, ATTEMPT_MS.Steam);
    if (ending === 'signed in') page.state('Authenticated', 8);
    assert.equal(page.render().state.username, 'alice');
    assert.equal(page.render().state.password, '');
  });

// ---- 14. No session -----------------------------------------------------------------------------------

for (const platform of PLATFORMS)
  test(`14 ${platform}: without a session nothing is sent and nothing starts`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform, null);
    void page.logIn();
    await turns(3);
    cancelInDialog(page);
    await turns(3);
    assert.deepEqual(flow.calls, []);
    assert.equal(page.render().state.loading, false);
    assert.equal(flow.store.getPersistentLoginState(platform).loading, false);
  });

// ---- 15. The routes ------------------------------------------------------------------------------------

for (const [platform, daemon] of [
  ['Steam', 'steam-daemon'],
  ['Epic', 'epic-daemon'],
  ['Xbox', 'xbox-daemon']
])
  test(`15 ${platform}: a page key calls ${daemon}, a bare service the container's routes`, async (t) => {
    t.mock.method(console, 'error', () => undefined);
    const api = await loadApi(`routes-${platform}`);
    const requests = [];
    t.mock.method(globalThis, 'fetch', async (input, init) => {
      requests.push([
        init?.method ?? 'GET',
        String(input),
        init?.body ? JSON.parse(init.body) : undefined
      ]);
      return new Response(JSON.stringify({ message: 'ok' }), {
        headers: { 'Content-Type': 'application/json' }
      });
    });
    const prompt = ask('first', FIRST_PROMPT[platform]);
    const callAll = async (key, sessionId) => {
      requests.length = 0;
      await api.startPersistentLogin(key, sessionId, undefined, 'login-id');
      await api.providePersistentCredential(key, prompt, 'secret', sessionId);
      await api.getPersistentChallenge(key, sessionId, 8);
      await api.cancelPersistentLogin(
        key,
        sessionId,
        { loginId: 'login-id', loginAttempt: 8 },
        EXPIRED
      );
      return [...requests];
    };
    const root = `/api/${daemon}/sessions/page`;
    assert.deepEqual(await callAll(`${platform}:page`, 'page'), [
      ['POST', `${root}/login`, { loginId: 'login-id' }],
      [
        'POST',
        `${root}/credential`,
        { challenge: JSON.parse(JSON.stringify(prompt)), credential: 'secret' }
      ],
      ['GET', `${root}/challenge?loginAttempt=8`, undefined],
      [
        'POST',
        `${root}/cancel-login`,
        { loginId: 'login-id', loginAttempt: 8, stopReason: EXPIRED }
      ]
    ]);
    const container = '/api/system/prefill/persistent';
    assert.deepEqual(
      (await callAll(platform, 'session')).map(([method, url]) => [method, url]),
      [
        ['POST', `${container}/login`],
        ['POST', `${container}/credential`],
        ['GET', `${container}/challenge?service=${platform}&sessionId=session&loginAttempt=8`],
        ['POST', `${container}/cancel-login`]
      ]
    );
  });

// ---- 16. The session ends ------------------------------------------------------------------------------

for (const when of ['while its sign-in runs', 'after a reload, before its record was taken up'])
  test(`16 Steam: the session ends ${when}: entry, timer and record go, and nothing is sent`, async (t) => {
    freezeClock(t);
    let flow = await openTabOn(t);
    let page = await flow.sessionDriver();
    await reachFirstPrompt(flow, page, 'Steam');
    const storage = globalThis.sessionStorage;
    if (when.startsWith('after')) {
      flow.hide();
      flow.depart();
      assert.notEqual(storage.getItem(`persistent-login-deadline:${page.key}`), null);
      flow = await openTabOn(t, storage);
      page = await flow.sessionDriver();
    }
    const sent = flow.calls.length;
    flow.store.resetPersistentLoginState(page.key);
    await pass(t, ATTEMPT_MS.Steam);
    assert.equal(page.render().state.error, null);
    assert.equal(page.render().state.hasChallenge, false);
    flow.hide();
    assert.equal(storage.getItem(`persistent-login-deadline:${page.key}`), null);
    assert.equal(flow.calls.length, sent);
  });

// ---- 17. Multiple cancels, direct password, 5s wait, drops, and step cancels -------------------

test('17 Steam: canceled twice while starts are held, third start shows its own prompt and sends username', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  page.session({ authState: 'NotAuthenticated', loginAttempt: 6 });
  const starts = [deferred(), deferred(), deferred()];
  let index = 0;
  flow.startReply = () => starts[index++].promise;
  void page.logIn();
  await turns(1);
  cancelInDialog(page);
  void page.logIn();
  await turns(1);
  cancelInDialog(page);
  void page.logIn();
  await turns(1);
  for (let i = 0; i < 3; i += 1) {
    starts[i].resolve(ask(`u${7 + i}`, 'username', { attempt: 7 + i }));
    await turns(3);
  }
  assert.equal(page.entry.pendingChallenge?.challengeId, 'u9');
  assert.deepEqual(
    page.sent('submit').map(([, , sentFor, credential]) => [sentFor.challengeId, credential]),
    [['u9', 'alice']]
  );
});

for (const ending of ['time-out', 'failed', 'authenticated'])
  test(`18 Steam: code box open beside phone wait, code typed, then ${ending} clears boxes and lets Log in work`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    await reachPhone(flow, page);
    page.prompt(besidePhone());
    page.render().actions.switchToManualCode();
    page.render().actions.setTwoFactorCode('12345');
    await turns(1);
    assert.equal(page.render().state.twoFactorCode, '12345');
    assert.equal(page.render().state.useManualCode, true);
    if (ending === 'time-out') await pass(t, ATTEMPT_MS.Steam);
    if (ending === 'failed')
      page.session({
        authState: 'NotAuthenticated',
        loginAttempt: 8,
        loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'refused' }
      });
    if (ending === 'authenticated') page.state('Authenticated', 8);
    await turns(2);
    const cleared = page.render().state;
    assert.equal(cleared.twoFactorCode, '');
    assert.equal(cleared.password, '');
    assert.equal(cleared.useManualCode, false);
    answerStarts(flow, { [page.key]: ask('next', 'username', { attempt: 9 }) });
    void page.logIn();
    await turns(3);
    assert.equal(page.entry.pendingChallenge?.challengeId, 'next');
  });

test('19 Steam: Log in answered straight with password prompt sends typed password and no username', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  answerStarts(flow, { [page.key]: ask('pw-first', 'password') });
  void page.logIn();
  await turns(3);
  assert.deepEqual(
    page.sent('submit').map(([, , sentFor, credential]) => [sentFor.credentialType, credential]),
    [['password', 'secret']]
  );
});

test('20 Steam: 5 s silence between username and password prompt continues and signs in', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  answerStarts(flow, { [page.key]: ask('u', 'username') });
  const loginTask = page.logIn();
  await turns(2);
  await pass(t, 5000);
  assert.equal(page.sent('cancel').length, 0);
  page.prompt(ask('p', 'password'));
  await turns(2);
  assert.deepEqual(
    page.sent('submit').map(([, , sentFor, credential]) => [sentFor.credentialType, credential]),
    [
      ['username', 'alice'],
      ['password', 'secret']
    ]
  );
  page.state('Authenticated', 8);
  assert.equal(await loginTask, true);
});

for (const [when, outcome] of [
  ['during start', 'cancel'],
  ['during start', 'prompt'],
  ['before step', 'cancel'],
  ['before step', 'ended'],
  ['after step', 'cancel'],
  ['after step', 'logged-in']
])
  test(`21 Steam: connection drop ${when} handles ${outcome} without polling`, async (t) => {
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    if (when === 'during start') {
      const held = deferred();
      flow.startReply = () => held.promise;
      void page.logIn();
      await turns(1);
    } else if (when === 'before step') {
      await reachFirstPrompt(flow, page, 'Steam');
      page.prompt(ask('code', '2fa'));
      await turns(1);
    } else {
      await reachFirstPrompt(flow, page, 'Steam');
      page.prompt(ask('code', '2fa'));
      void sendCode(page, '2fa');
      await turns(2);
    }
    assert.equal(page.sent('poll').length, 0);
    if (outcome === 'cancel') {
      cancelInDialog(page);
      await turns(2);
      assert.equal(page.sent('cancel').length, 1);
    } else if (outcome === 'prompt') {
      flow.poll = async () => ask('reconnected', 'username');
      await page.read();
      assert.equal(page.entry.pendingChallenge?.challengeId, 'reconnected');
    } else if (outcome === 'ended') {
      flow.poll = async () => ({
        status: 'ended',
        sessionId: 'page',
        loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'dropped-refused' }
      });
      await page.read();
      assert.equal(page.render().state.error, 'dropped-refused');
    } else {
      flow.poll = async () => ({ status: 'logged-in', sessionId: 'page' });
      await page.read();
      assert.equal(page.render().state.authenticated, true);
    }
  });

for (const [label, platform, type, needsReload] of [
  ['start held', 'Steam', null, false],
  ['username', 'Steam', 'username', false],
  ['password', 'Steam', 'password', false],
  ['phone', 'Steam', 'device-confirmation', false],
  ['app code', 'Steam', '2fa', false],
  ['email code', 'Steam', 'steamguard', false],
  ['Epic code', 'Epic', 'authorization-url', false],
  ['Xbox code', 'Xbox', 'device-code', false],
  ['username', 'Steam', 'username', true],
  ['password', 'Steam', 'password', true],
  ['phone', 'Steam', 'device-confirmation', true],
  ['app code', 'Steam', '2fa', true],
  ['email code', 'Steam', 'steamguard', true],
  ['Epic code', 'Epic', 'authorization-url', true],
  ['Xbox code', 'Xbox', 'device-code', true]
])
  test(`22 ${platform}, ${label}${needsReload ? ' after reload' : ''}: Cancel sends loginId and attempt`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    let page = await flow.sessionDriver(platform);
    let loginId;
    if (type === null) {
      flow.startReply = () => new Promise(() => undefined);
      void page.logIn();
      await turns(1);
      loginId = page.entry.loginId;
    } else {
      await reachFirstPrompt(flow, page, platform);
      if (type !== FIRST_PROMPT[platform]) page.prompt(ask('step', type));
      await turns(2);
      loginId = page.entry.loginId;
      if (needsReload) {
        const after = await reload(
          t,
          flow,
          platform,
          { authState: 'LoggingIn', loginAttempt: 8 },
          ask('step', type)
        );
        page = after.page;
      }
    }
    cancelInDialog(page);
    await turns(2);
    const cancels = page.sent('cancel');
    assert.equal(cancels.length, 1);
    assert.equal(cancels[0][3].loginId, loginId);
    assert.equal(cancels[0][3].loginAttempt, type === null ? null : 8);
  });

// ---- 18. Late reads, NotAuthenticated, empty Cancel, and closed-dialog start failure -----------

for (const platform of PLATFORMS)
  for (const push of ['authenticated', 'ending', 'newer-prompt'])
    test(`23 ${platform}: a held read drops its stale prompt after ${push}`, async (t) => {
      const flow = await openTabOn(t, undefined, platform);
      const page = await flow.sessionDriver(platform);
      const held = deferred();
      flow.poll = () => held.promise;
      page.session({ authState: 'LoggingIn', loginAttempt: 8 });
      const read = page.read();
      if (push === 'authenticated') page.state('Authenticated', 8);
      if (push === 'ending')
        page.session({
          authState: 'NotAuthenticated',
          loginAttempt: 8,
          loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'refused' }
        });
      if (push === 'newer-prompt') page.prompt(ask('newer', FIRST_PROMPT[platform]));
      held.resolve(ask('older', FIRST_PROMPT[platform]));
      await read;
      await turns(1);
      if (push === 'newer-prompt') {
        assert.equal(page.entry.pendingChallenge?.challengeId, 'newer');
      } else {
        assert.equal(page.entry.pendingChallenge, null);
      }
      if (push === 'authenticated') {
        assert.equal(page.entry.authenticated, true);
      }
    });

for (const platform of PLATFORMS)
  test(`23b ${platform}: a held read keeps its prompt when only LoggingIn arrives in between`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    const held = deferred();
    flow.poll = () => held.promise;
    page.session({ authState: 'LoggingIn', loginAttempt: 8 });
    const read = page.read();
    page.session({ authState: 'LoggingIn', loginAttempt: 8 });
    held.resolve(ask('from-read', FIRST_PROMPT[platform]));
    await read;
    await turns(1);
    assert.equal(page.entry.pendingChallenge?.challengeId, 'from-read');
  });

for (const platform of PLATFORMS)
  test(`24 ${platform}: NotAuthenticated clears authenticated before another tab prompts`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    page.state('Authenticated', 8);
    page.session({ authState: 'NotAuthenticated', loginAttempt: 8 });
    assert.equal(page.entry.authenticated, false);
    page.prompt(ask('other-tab', FIRST_PROMPT[platform], { attempt: 9 }));
    assert.equal(page.entry.pendingChallenge?.challengeId, 'other-tab');
    assert.equal(page.entry.authenticated, false);
  });

for (const platform of PLATFORMS)
  test(`24 ${platform}: LoggingIn in a session update clears authenticated`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    page.state('Authenticated', 8);
    page.session({ authState: 'LoggingIn', loginAttempt: 9 });
    assert.equal(page.entry.authenticated, false);
  });

for (const platform of PLATFORMS)
  test(`25 ${platform}: Cancel with nothing running sends no request and sets no error`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    page.session({ authState: 'NotAuthenticated', loginAttempt: 0 });
    page.render();
    const ended =
      (await page.render().actions.cancel?.()) ??
      (await (async () => {
        page.render().actions.cancelPendingRequest();
        await turns(2);
        return page.entry.endReason !== 'cancelFailed';
      })());
    assert.equal(ended, true);
    assert.equal(page.sent('cancel').length, 0);
    assert.equal(page.render().state.error, null);
    assert.equal(page.entry.endReason, null);
  });

for (const platform of PLATFORMS)
  test(`26 ${platform}: a start refused behind a closed dialog clears dismissed on the page key`, async (t) => {
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    const start = deferred();
    flow.startReply = () => start.promise;
    void page.logIn();
    await turns(1);
    page.render().dismissModal();
    start.reject(new ApiError(400, { error: 'refused', stageKey: 'refused' }));
    await turns(3);
    assert.equal(page.entry.error?.text, 'refused');
    assert.equal(page.entry.loading, false);
    assert.equal(page.entry.dismissed, false);
    page.prompt(ask('other-tab', FIRST_PROMPT[platform], { attempt: 9 }));
    assert.equal(page.entry.pendingChallenge?.challengeId, 'other-tab');
    assert.equal(page.entry.dismissed, false);

    // Container key keeps dismissed across a refused start.
    const containerStart = deferred();
    flow.store.setPersistentLoginStartSessionId(platform, 'session');
    flow.startReply = () => containerStart.promise;
    void flow.render().actions.start();
    await turns(1);
    flow.render().actions.dismissModal();
    containerStart.reject(new ApiError(400, { error: 'refused', stageKey: 'refused' }));
    await turns(3);
    assert.equal(flow.store.getPersistentLoginState(platform).dismissed, true);
  });

// ---- 27. The clock of a wait ------------------------------------------------------------------------

/** The end that the page's countdown shows: the earlier of the phone approval's and the whole sign-in's. */
const shownEnd = ({ loginDeadline, phoneDeadline }) =>
  phoneDeadline === null ? loginDeadline : Math.min(loginDeadline, phoneDeadline);
const inMs = (ms) => ({ expiresAt: new Date(Date.now() + ms).toISOString() });

for (const [platform, type, limit] of [
  ['Steam', 'device-confirmation', PHONE_MS],
  ['Xbox', 'device-code', ATTEMPT_MS.Xbox]
])
  test(`27 ${platform}: the same prompt again, a new language and a new connection keep the end of the wait`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t, undefined, platform);
    const page = await flow.sessionDriver(platform);
    if (platform === 'Steam') await reachPhone(flow, page);
    else await reachFirstPrompt(flow, page, platform);
    const prompt = ask(platform === 'Steam' ? 'phone' : 'first', type);
    const end = Date.now() + limit;
    assert.equal(shownEnd(page.entry), end);
    await pass(t, 90_000);
    globalThis.loginTest.translate = (text) => text;
    page.render();
    page.session({ authState: 'LoggingIn', loginAttempt: 8 });
    flow.poll = async () => prompt;
    await page.read();
    page.prompt(prompt);
    assert.equal(shownEnd(page.entry), end);
    assert.equal(page.sent('cancel').length, 0);
    await pass(t, limit - 90_000);
    assert.equal(page.sent('cancel').length, 1);
    assert.equal(page.entry.loginDeadline, null);
  });

test('27 Steam: a phone prompt that replaces another in the same instant still ends after 2 minutes', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  page.prompt(ask('phone-2', 'device-confirmation'));
  await pass(t, PHONE_MS);
  assert.equal(page.sent('cancel').length, 1);
  assert.equal(page.render().state.error, 'prefill.auth.approvalTimedOut');
});

test('27 Steam: a new phone prompt with an earlier expiry shortens the wait', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  await pass(t, 90_000);
  page.prompt(ask('phone-2', 'device-confirmation', inMs(10_000)));
  assert.equal(shownEnd(page.entry), Date.now() + 10_000);
  await pass(t, 10_000);
  assert.equal(page.sent('cancel').length, 1);
});

test('27 Steam: the shortest expiry of a code step counts, a later one does not lengthen it, and it ends once', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachFirstPrompt(flow, page, 'Steam');
  page.prompt(ask('code', '2fa', inMs(10_000)));
  void sendCode(page, '2fa');
  await turns(2);
  page.prompt(ask('shorter', '2fa', inMs(5000)));
  page.prompt(ask('later', '2fa', inMs(20_000)));
  await pass(t, 5000);
  assert.equal(page.render().state.loading, false);
  assert.equal(page.render().state.error, 'prefill.persistent.loginTimedOut');
  assert.equal(page.sent('cancel').length, 1);
  await pass(t, 20_000);
  assert.equal(page.sent('cancel').length, 1);
});

test('27 Steam: a prompt whose expiry cannot be read is refused', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  answerStarts(flow, {
    [page.key]: ask('first', 'device-confirmation', { expiresAt: 'invalid' })
  });
  void page.logIn();
  await turns(3);
  assert.equal(page.entry.loginDeadline, null);
  assert.equal(page.render().state.error, 'prefill.auth.errors.noChallenge');
});

for (const late of ['a push', 'a read'])
  test(`27 Steam: a prompt that is over ends the sign-in once, and ${late} of it later opens nothing`, async (t) => {
    freezeClock(t);
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    const past = ask('past', 'device-confirmation', inMs(-1));
    answerStarts(flow, { [page.key]: past });
    void page.logIn();
    await pass(t, 0);
    assert.equal(page.sent('cancel').length, 1);
    const again = { ...past, ...inMs(86_400_000) };
    if (late === 'a push') page.prompt(again);
    else {
      flow.poll = async () => again;
      await page.read();
    }
    await turns(2);
    assert.equal(page.entry.loginDeadline, null);
    assert.equal(page.render().state.waitingForMobileConfirmation, false);
    assert.equal(page.sent('submit').length, 0);
  });

test('27 Steam: the late answer to the cancel of a time-out leaves the next sign-in alone, and no confirm goes out after its Cancel', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  const canceled = deferred();
  flow.cancel = () => canceled.promise;
  await pass(t, PHONE_MS);
  page.render().actions.resetAuthForm();
  const phone = ask('retry', 'device-confirmation', { attempt: 9 });
  answerStarts(flow, { [page.key]: phone });
  void page.logIn();
  await turns(3);
  const end = shownEnd(page.entry);
  assert.equal(end, Date.now() + PHONE_MS);
  canceled.resolve();
  await turns(2);
  assert.equal(shownEnd(page.entry), end);
  const sent = page.sent('submit').length;
  cancelInDialog(page);
  page.prompt(phone);
  page.prompt(ask('retry-2', 'device-confirmation', { attempt: 9 }));
  await pass(t, 1000);
  assert.equal(page.sent('submit').length, sent);
  assert.equal(page.entry.loginDeadline, null);
});

test('27 Steam: an approval that lands after the time-out still signs in and takes the text away', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  await pass(t, PHONE_MS);
  assert.equal(page.render().state.error, 'prefill.auth.approvalTimedOut');
  page.state('Authenticated', 8);
  assert.equal(page.render().state.authenticated, true);
  assert.equal(page.render().state.error, null);
});

test('27 Steam: a refusal after the time-out keeps the text of the time-out', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  await pass(t, PHONE_MS);
  assert.equal(page.render().state.error, 'prefill.auth.approvalTimedOut');
  page.session({
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'prefill.auth.signInRefused' }
  });
  assert.equal(page.render().state.error, 'prefill.auth.approvalTimedOut');
});

// ---- 28. A step that went out -----------------------------------------------------------------------

test('28 Steam: name and password stay on their way, and a second submit sends nothing', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachFirstPrompt(flow, page, 'Steam');
  page.prompt(ask('second', 'password'));
  await turns(2);
  assert.equal(page.render().state.loading, true);
  await page.render().actions.handleAuthenticate();
  page.prompt(ask('second', 'password'));
  await turns(2);
  assert.equal(page.render().state.loading, true);
  assert.equal(page.render().state.authenticated, false);
  assert.equal(page.sent('submit').length, 2);
});

/** What each code box says once its code was refused, and the field that holds the typed code. */
const REFUSED_CODES = {
  '2fa': ['modals.steamAuth.errors.codeRejected', 'twoFactorCode'],
  steamguard: ['modals.steamAuth.errors.emailCodeRejected', 'emailCode'],
  'authorization-url': ['modals.epicAuth.errors.codeRejected', 'authorizationCode']
};

/** A page at its code step of `type`. */
const reachCode = async (t, type) => {
  const [platform] = CODE_STEPS[type];
  const flow = await openTabOn(t, undefined, platform);
  const page = await flow.sessionDriver(platform);
  await reachFirstPrompt(flow, page, platform);
  page.prompt(ask('code', type));
  return { flow, page };
};

for (const type of Object.keys(CODE_STEPS))
  test(`28 ${type}: a code goes out once and stays on its way until an answer comes`, async (t) => {
    const { flow, page } = await reachCode(t, type);
    const taken = deferred();
    flow.provide = () => taken.promise;
    void sendCode(page, type);
    await turns(1);
    await page.render().actions.handleAuthenticate();
    page.prompt(ask('code', type));
    assert.equal(page.render().state.loading, true, 'the same prompt again is no answer');
    taken.resolve();
    await turns(2);
    page.prompt(ask('code-again', type));
    await turns(2);
    const [refusal, box] = REFUSED_CODES[type];
    const { state } = page.render();
    assert.equal(state.loading, false, 'the same kind of code asked again is the answer');
    assert.equal(state[CODE_STEPS[type][2]], true);
    assert.equal(state.error, refusal);
    assert.equal(state[box], '');
    assert.equal(state.authenticated, false);
    void sendCode(page, type);
    await turns(2);
    assert.equal(page.render().state.loading, true);
    assert.equal(page.render().state.error, refusal, 'the reason stays until the next answer');
    assert.deepEqual(
      page
        .sent('submit')
        .map(([, , sentFor]) => sentFor.challengeId)
        .filter((id) => id.startsWith('code')),
      ['code', 'code-again']
    );
    page.state('Authenticated', 8);
    assert.equal(page.render().state.authenticated, true);
    assert.equal(page.render().state.error, null);
  });

for (const type of Object.keys(CODE_STEPS))
  for (const reply of ['taken', 'lost'])
    test(`28 ${type}: an ask before the ${reply} reply empties the box and keeps a code typed since`, async (t) => {
      const [refusal, box] = REFUSED_CODES[type];
      for (const retyped of [false, true]) {
        const { flow, page } = await reachCode(t, type);
        const held = deferred();
        flow.provide = () => held.promise;
        const sending = sendCode(page, type);
        await turns(1);
        page.prompt(ask('code-again', type));
        assert.equal(page.render().state.loading, false);
        if (retyped) page.render().actions[CODE_STEPS[type][1]]('67890');
        if (reply === 'taken') held.resolve();
        else held.reject(new ApiError(503, { error: 'late failure' }));
        await sending;
        const { state } = page.render();
        assert.equal(state[box], retyped ? '67890' : '');
        assert.equal(state.error, refusal);
      }
    });

for (const [type, next] of [
  ['2fa', 'steamguard'],
  ['steamguard', '2fa']
])
  test(`28 ${type}, then ${next}: the next step opens, a late failure of the last one is dropped, and it signs in once`, async (t) => {
    const { flow, page } = await reachCode(t, type);
    const late = deferred();
    flow.provide = () => late.promise;
    const submitted = sendCode(page, type);
    await turns(1);
    page.prompt(ask('next', next));
    late.reject(new ApiError(503, { error: 'late failure' }));
    await submitted;
    const { state } = page.render();
    assert.equal(state[CODE_STEPS[next][2]], true);
    assert.equal(state.loading, false);
    assert.equal(state.error, null);
    page.state('Authenticated', 8);
    page.state('Authenticated', 8);
    assert.equal(page.render().state.authenticated, true);
    assert.equal(page.render().state.hasChallenge, false);
    assert.equal(page.entry.loginDeadline, null);
  });

// ---- 29. The sign-in of somebody else --------------------------------------------------------------

test('29 Steam: an ending of another attempt leaves the wait as it is, and one from before any sign-in leaves the form', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  const end = shownEnd(page.entry);
  const ending = (loginAttempt, status) => ({ loginAttempt, status, stageKey: 'another-ending' });
  page.session({ authState: 'LoggingIn', loginAttempt: 8, loginEnding: ending(7, 'completed') });
  page.session({ authState: 'LoggingIn', loginAttempt: 8, loginEnding: ending(7, 'failed') });
  page.session({
    authState: 'NotAuthenticated',
    loginAttempt: 9,
    loginEnding: ending(9, 'failed')
  });
  assert.equal(page.render().state.waitingForMobileConfirmation, true);
  assert.equal(page.render().state.authenticated, false);
  assert.equal(page.render().state.error, null);
  assert.equal(shownEnd(page.entry), end);

  const idle = await flow.sessionDriver('Steam', 'idle');
  idle.render().actions.setPassword('typing-a-password');
  idle.state('NotAuthenticated', 7);
  idle.session({
    authState: 'NotAuthenticated',
    loginAttempt: 7,
    loginEnding: ending(7, 'failed')
  });
  assert.equal(idle.render().state.password, 'typing-a-password');
  assert.equal(idle.render().state.error, null);
  assert.equal(idle.render().state.authenticated, false);
});

test('29 Steam: a newer sign-in gets no confirm from this tab, whose clock cancels its own', async (t) => {
  freezeClock(t);
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  await reachPhone(flow, page);
  page.prompt(ask('newer', 'device-confirmation', { attempt: 9 }));
  await pass(t, PHONE_MS);
  assert.deepEqual(
    page.sent('submit').filter(([, , sentFor]) => sentFor.challengeId === 'newer'),
    []
  );
  assert.deepEqual(
    page.sent('cancel').map(([, , , identity]) => identity.loginAttempt),
    [8]
  );
});

for (const [step, loginAttempt] of [
  ['name', 9],
  ['name', undefined],
  ['password', 9],
  ['2fa', 9],
  ['steamguard', 9]
])
  test(`29 Steam, after the ${step}: a prompt of another sign-in (attempt ${loginAttempt}) gets no answer from this tab`, async (t) => {
    const flow = await openTabOn(t);
    const page = await flow.sessionDriver();
    await reachFirstPrompt(flow, page, 'Steam');
    if (step !== 'name') page.prompt(ask('second', 'password'));
    await turns(2);
    if (CODE_STEPS[step]) {
      page.prompt(ask('code', step));
      void sendCode(page, step);
      await turns(2);
    }
    const before = page.entry.pendingChallenge.challengeId;
    const sent = page.sent('submit').length;
    const type = { name: 'password', password: '2fa', '2fa': 'steamguard', steamguard: '2fa' }[
      step
    ];
    const newer = { ...ask('newer', type, { attempt: 9 }), loginAttempt };
    page.prompt(newer);
    flow.poll = async () => newer;
    await page.read();
    await turns(2);
    assert.equal(page.entry.pendingChallenge.challengeId, before);
    assert.equal(page.render().state.loading, true);
    assert.equal(page.sent('submit').length, sent);
  });

test('29 Steam: after a refusal, that refusal again does not end the next sign-in', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  const refused = {
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: { loginAttempt: 8, status: 'failed', stageKey: 'prefill.auth.signInRefused' }
  };
  await reachPhone(flow, page);
  page.session(refused);
  assert.equal(page.render().state.error, 'prefill.auth.signInRefused');
  const held = deferred();
  flow.startReply = () => held.promise;
  void page.logIn();
  await turns(1);
  page.session(refused);
  held.resolve(ask('second', 'device-confirmation', { attempt: 9 }));
  await turns(3);
  assert.equal(page.render().state.waitingForMobileConfirmation, true);
  assert.equal(page.render().state.error, null);
});

// ---- 30. How a sign-in ends -------------------------------------------------------------------------

for (const platform of PLATFORMS)
  for (const status of ['completed', 'failed'])
    test(`30 ${platform}: a subscribe tells that the open sign-in ended as ${status}: no prompt, no clock`, async (t) => {
      const flow = await openTabOn(t, undefined, platform);
      const page = await flow.sessionDriver(platform);
      await reachFirstPrompt(flow, page, platform);
      page.session({
        authState: status === 'completed' ? 'Authenticated' : 'NotAuthenticated',
        loginAttempt: 8,
        loginEnding: { loginAttempt: 8, status, stageKey: 'how-it-ended' }
      });
      const { state } = page.render();
      assert.equal(state.authenticated, status === 'completed');
      assert.equal(state.error, status === 'completed' ? null : 'how-it-ended');
      assert.equal(state.hasChallenge, false);
      assert.equal(state.loading, false);
      assert.equal(page.entry.loginDeadline, null);
    });

for (const platform of PLATFORMS)
  for (const stageKey of ['errors.prefill.loginInProgress', 'errors.prefill.signInLost'])
    test(`30 ${platform}: a Log in refused with ${stageKey} shows that reason`, async (t) => {
      const flow = await openTabOn(t, undefined, platform);
      const page = await flow.sessionDriver(platform);
      flow.startReply = async () => {
        throw new ApiError(409, { error: stageKey, stageKey });
      };
      await page.logIn();
      assert.equal(page.render().state.error, stageKey);
      assert.equal(page.render().state.loading, false);
    });

// ---- 31. An approval that did not go out ------------------------------------------------------------

test('31 Steam: a failed confirm says so and goes out again with the next push, and the wait goes on', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  flow.provide = async (_key, sentFor) => {
    if (sentFor.credentialType === 'device-confirmation') throw new TypeError('Failed to fetch');
  };
  await reachPhone(flow, page);
  assert.equal(page.render().state.error, 'prefill.auth.errors.confirmationSendFailed');
  flow.provide = async () => undefined;
  page.prompt(ask('phone', 'device-confirmation'));
  await turns(2);
  assert.equal(
    page.sent('submit').filter(([, , , credential]) => credential === 'confirm').length,
    2
  );
  assert.equal(page.render().state.error, null);
  assert.equal(page.render().state.waitingForMobileConfirmation, true);
  assert.notEqual(page.entry.phoneDeadline, null);
});

test('31 Steam: a confirm that arrives late leaves the error of a later prompt', async (t) => {
  const flow = await openTabOn(t);
  const page = await flow.sessionDriver();
  flow.provide = async (_key, sentFor) => {
    if (sentFor.credentialType === 'device-confirmation') throw new TypeError('Failed to fetch');
  };
  await reachPhone(flow, page);
  const taken = deferred();
  flow.provide = () => taken.promise;
  page.prompt(ask('phone', 'device-confirmation'));
  await turns(1);
  page.prompt(ask('other', 'device-confirmation', { expiresAt: 'invalid' }));
  assert.equal(page.render().state.error, 'prefill.auth.errors.noChallenge');
  taken.resolve();
  await turns(2);
  assert.equal(page.render().state.error, 'prefill.auth.errors.noChallenge');
});
