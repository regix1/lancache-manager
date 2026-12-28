import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl, MemoryStorage } from './transpile-module.mjs';
import { createComponent, turn } from './component-hooks.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import {
  ApiError,
  challenge,
  containerAtCodeStep,
  deferred,
  getAuthStage,
  messages,
  persistent,
  sendCode
} from './login-hook-drivers.mjs';

function clock() {
  const original = {
    Date: globalThis.Date,
    setTimeout: globalThis.setTimeout,
    clearTimeout: globalThis.clearTimeout
  };
  let now = Date.parse('2026-09-13T12:00:00Z');
  let next = 0;
  const timers = new Map();
  globalThis.Date = class extends original.Date {
    constructor(...args) {
      super(...(args.length ? args : [now]));
    }
    static now() {
      return now;
    }
  };
  globalThis.setTimeout = (run, delay) => {
    const id = ++next;
    timers.set(id, { run, at: now + Math.max(0, delay) });
    return id;
  };
  globalThis.clearTimeout = (id) => timers.delete(id);
  return {
    get now() {
      return now;
    },
    timers,
    async advance(ms) {
      const end = now + ms;
      while (true) {
        const entry = [...timers]
          .filter(([, timer]) => timer.at <= end)
          .sort((a, b) => a[1].at - b[1].at)[0];
        if (!entry) break;
        now = entry[1].at;
        timers.delete(entry[0]);
        entry[1].run();
        await Promise.resolve();
        await Promise.resolve();
      }
      now = end;
      await Promise.resolve();
      await Promise.resolve();
    },
    restore() {
      Object.assign(globalThis, original);
    }
  };
}

// What PrefillDaemonServiceBase pushes as DaemonSessionUpdated once a sign-in ended: the session snapshot, which carries
// loginEnding only after a sign-in ended (the hub serializer drops null fields).
const endedSession = (loginEnding) => ({ id: 'session', loginEnding });
const refusedEnding = (loginAttempt) => ({
  loginAttempt,
  status: 'failed',
  stageKey: 'prefill.auth.signInRefused'
});

test('a refused persistent sign-in ends a waiting submit with its refusal, not the deadline', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const submitted = flow.render().actions.submit('password');
    await new Promise((resolve) => setImmediate(resolve));
    flow.handlers.get('session:Steam')(endedSession(refusedEnding(7)));
    assert.equal(await submitted, false);
    assert.equal(
      flow.store.getPersistentLoginState('Steam').error?.text,
      'prefill.auth.signInRefused'
    );
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a pushed refusal resets the persistent sign-in and a retry starts a new one', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    assert.equal(flow.store.getPersistentLoginState('Steam').pendingChallenge.loginAttempt, 7);
    flow.handlers.get('session:Steam')(endedSession(refusedEnding(7)));
    const state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.pendingChallenge, null);
    assert.equal(state.loginDeadline, null);
    assert.equal(state.error?.text, 'prefill.auth.signInRefused');
    await flow.render().actions.start();
    assert.equal(flow.calls.filter(([name]) => name === 'start').length, 2);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a pushed refusal ends a persistent sign-in restored after a page reload', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    storage.setItem(
      'persistent-login-deadline:Steam',
      JSON.stringify({
        version: 1,
        deadline: time.now + 120000,
        sessionId: 'session',
        operationId: 'operation',
        challengeId: 'first',
        loginId: null,
        loginAttempt: null,
        codeBoxOpen: false,
        codeSentDuringPhoneWait: false
      })
    );
    flow = await persistent(storage);
    assert.equal(await flow.restore(), 'challenge');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginId, null);
    flow.handlers.get('session:Steam')(endedSession(refusedEnding(7)));
    const state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.pendingChallenge, null);
    assert.equal(state.error?.text, 'prefill.auth.signInRefused');
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a pushed ending of another attempt leaves the persistent sign-in as it is', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    flow.handlers.get('session:Steam')(endedSession(refusedEnding(8)));
    const state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.pendingChallenge.loginAttempt, 7);
    assert.equal(state.error, null);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('an Xbox Log in waiting behind the saved sign-in shows what it waits for until the server clears it', async () => {
  const time = clock();
  let login;
  try {
    login = await waitingXboxLogin('prefill.persistent.finishingSavedSignIn');
    const { flow } = login;
    assert.equal(
      flow.store.getPersistentLoginState('Xbox').loginWaitKey,
      'prefill.persistent.finishingSavedSignIn'
    );
    flow.handlers.get('session:Xbox')({ id: 'other', loginWaitKey: null });
    assert.equal(
      flow.store.getPersistentLoginState('Xbox').loginWaitKey,
      'prefill.persistent.finishingSavedSignIn'
    );
    flow.handlers.get('session:Xbox')({ id: 'session', loginWaitKey: null });
    assert.equal(flow.store.getPersistentLoginState('Xbox').loginWaitKey, null);
    await login.finish();
  } finally {
    login?.flow.close();
    time.restore();
  }
});

// Starts an Xbox Log in that the server holds open, as it does while the saved sign-in finishes.
async function waitingXboxLogin(waitKey) {
  const flow = await persistent(new MemoryStorage(), 'Xbox');
  const answer = deferred();
  flow.startReply = () => answer.promise;
  flow.reply = { ...challenge('first', 'device-code'), sessionId: 'session' };
  const started = flow.start();
  await new Promise((resolve) => setImmediate(resolve));
  flow.handlers.get('session:Xbox')({ id: 'session', loginWaitKey: waitKey });
  return {
    flow,
    async finish() {
      answer.resolve(flow.reply);
      await started;
    }
  };
}

test('an Xbox Log in waiting behind the saved sign-in rereads what it waits for when the socket comes back', async () => {
  const time = clock();
  let login;
  try {
    login = await waitingXboxLogin('prefill.persistent.finishingSavedSignIn');
    const { flow } = login;
    // REST leaves a null key out of the answer.
    flow.sessions = async () => [{ id: 'session' }];
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.store.getPersistentLoginState('Xbox').loginWaitKey, null);
    assert.deepEqual(
      flow.calls.filter(([name]) => name === 'sessions'),
      [['sessions']]
    );

    flow.sessions = async () => [
      { id: 'other', loginWaitKey: null },
      { id: 'session', loginWaitKey: 'prefill.persistent.finishingSavedSignIn' }
    ];
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(
      flow.store.getPersistentLoginState('Xbox').loginWaitKey,
      'prefill.persistent.finishingSavedSignIn'
    );
    await login.finish();
  } finally {
    login?.flow.close();
    time.restore();
  }
});

test('a reconnect read that does not list the session keeps what the Log in waits for', async () => {
  const time = clock();
  let login;
  try {
    login = await waitingXboxLogin('prefill.persistent.finishingSavedSignIn');
    const { flow } = login;
    flow.sessions = async () => [];
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.calls.filter(([name]) => name === 'sessions').length, 1);
    assert.equal(
      flow.store.getPersistentLoginState('Xbox').loginWaitKey,
      'prefill.persistent.finishingSavedSignIn'
    );
    await login.finish();
  } finally {
    login?.flow.close();
    time.restore();
  }
});

test('a reconnect read older than the next session push is dropped', async () => {
  const time = clock();
  let login;
  try {
    login = await waitingXboxLogin('prefill.persistent.finishingSavedSignIn');
    const { flow } = login;
    const read = deferred();
    flow.sessions = () => read.promise;
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    flow.handlers.get('session:Xbox')({ id: 'session', loginWaitKey: null });
    read.resolve([{ id: 'session', loginWaitKey: 'prefill.persistent.finishingSavedSignIn' }]);
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.store.getPersistentLoginState('Xbox').loginWaitKey, null);
    await login.finish();
  } finally {
    login?.flow.close();
    time.restore();
  }
});

test('a reconnect read that answers after the sign-in was reset writes nothing back', async () => {
  const time = clock();
  let login;
  try {
    login = await waitingXboxLogin(null);
    const { flow } = login;
    const read = deferred();
    flow.sessions = () => read.promise;
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    flow.store.resetPersistentLoginState('Xbox');
    read.resolve([{ id: 'session', loginWaitKey: 'prefill.persistent.finishingSavedSignIn' }]);
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.store.getPersistentLoginState('Xbox').loginWaitKey, null);
    await login.finish();
  } finally {
    login?.flow.close();
    time.restore();
  }
});

test('a persistent sign-in reads its challenge once when the socket comes back', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    flow.poll = async () => ({
      status: 'ended',
      sessionId: 'session',
      loginEnding: refusedEnding(7)
    });
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    assert.deepEqual(
      flow.calls.filter(([name]) => name === 'poll'),
      [['poll', 'Steam', 'session', 7]]
    );
    const state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.pendingChallenge, null);
    assert.equal(state.error?.text, 'prefill.auth.signInRefused');
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a pushed ending carries its context into the container card message', async () => {
  const time = clock();
  let flow;
  try {
    const opening = persistent(new MemoryStorage());
    globalThis.loginTest.translate = (key, values) => `${key}:${values?.host}`;
    flow = await opening;
    await flow.start();
    flow.handlers.get('session:Steam')(
      endedSession({
        ...refusedEnding(7),
        stageKey: 'errors.http.hostUnreachable',
        context: { host: 'api.epicgames.dev' }
      })
    );
    const error = flow.store.getPersistentLoginState('Steam').error?.text;
    assert.equal(error, 'errors.http.hostUnreachable:api.epicgames.dev');
    assert.equal(error.includes('{{'), false);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a reread ending after a reconnect carries its context into the container card message', async () => {
  const time = clock();
  let flow;
  try {
    const opening = persistent(new MemoryStorage());
    globalThis.loginTest.translate = (key, values) => `${key}:${values?.host}`;
    flow = await opening;
    await flow.start();
    flow.poll = async () => ({
      status: 'ended',
      sessionId: 'session',
      loginEnding: {
        ...refusedEnding(7),
        stageKey: 'errors.http.hostUnreachable',
        context: { host: 'api.epicgames.dev' }
      }
    });
    flow.reconnect();
    await new Promise((resolve) => setImmediate(resolve));
    const error = flow.store.getPersistentLoginState('Steam').error?.text;
    assert.equal(error, 'errors.http.hostUnreachable:api.epicgames.dev');
    assert.equal(error.includes('{{'), false);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a submitted credential waits for the pushed challenge and asks the server nothing', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const submitted = flow.render().actions.submit('password');
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.calls.filter(([name]) => name === 'poll').length, 0);
    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: challenge('two-factor-next', '2fa', time.now + 120000)
    });
    assert.equal(await submitted, false);
    assert.equal(
      flow.store.getPersistentLoginState('Steam').pendingChallenge.challengeId,
      'two-factor-next'
    );
    assert.equal(flow.calls.filter(([name]) => name === 'poll').length, 0);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('an Xbox device-code start asks the server for no further challenge', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage(), 'Xbox');
    flow.reply = { ...challenge('first', 'device-code'), sessionId: 'session' };
    const xbox = await flow.platformHook('../src/hooks/usePersistentXboxAuth.ts');
    const instance = createComponent();
    const challengeBack = await instance.render(() => xbox.usePersistentXboxAuth()).startLogin();
    assert.equal(challengeBack.credentialType, 'device-code');
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.calls.filter(([name]) => name === 'poll').length, 0);
    instance.unmount();
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent same-stage SignalR delivery retains the accepted step and deadline', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const deadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    const submitted = flow.render().actions.submit('credential');
    await new Promise((resolve) => setImmediate(resolve));
    assert.equal(flow.store.getPersistentLoginState('Steam').loading, true);

    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: { ...flow.reply, challengeId: 'same-stage-signal' }
    });
    const retained = flow.store.getPersistentLoginState('Steam');
    assert.equal(retained.loading, true);
    assert.equal(retained.loginDeadline, deadline);
    await submitted;
    flow.render().actions.dismissModal();
    flow.render().actions.resumeModal();
    await flow.render().actions.submit('credential');
    assert.equal(flow.calls.filter(([name]) => name === 'submit').length, 1);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent next-stage action fences an older credential failure and retired challenge', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const old = deferred();
    const current = deferred();
    let submissions = 0;
    flow.provide = () => (++submissions === 1 ? old.promise : current.promise);
    const first = flow.render().actions.submit('password');
    await Promise.resolve();

    const next = challenge('two-factor-next', '2fa', time.now + 120000);
    flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: next });
    const second = sendCode(flow, '2fa');
    await Promise.resolve();
    assert.equal(flow.store.getPersistentLoginState('Steam').loading, true);

    old.reject(new Error('old failure'));
    await first;
    let state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.pendingChallenge.challengeId, next.challengeId);
    assert.equal(state.loading, true);
    assert.equal(state.error, null);

    flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: flow.reply });
    state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.pendingChallenge.challengeId, next.challengeId);
    assert.equal(state.loading, true);

    current.resolve();
    await new Promise((resolve) => setImmediate(resolve));
    state = flow.store.getPersistentLoginState('Steam');
    assert.equal(state.loading, true);
    assert.equal(submissions, 2);
    // The second submit now waits for the next push; closing the flow resets the store and ends that wait.
    flow.close();
    await second;
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent same-stage replacements shorten but never extend accepted expiry', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const original = flow.store.getPersistentLoginState('Steam').loginDeadline;
    const shorter = challenge('password-shorter', 'password', time.now + 90000);
    const later = challenge('password-later', 'password', time.now + 180000);
    const pending = flow.render().actions.submit('password');
    await new Promise((resolve) => setImmediate(resolve));
    flow.store.applyPersistentLoginChallenge('Steam', shorter, messages, 'session');
    await pending;
    const shortened = flow.store.getPersistentLoginState('Steam');
    assert.equal(shortened.loading, true);
    assert.ok(shortened.loginDeadline < original);
    flow.store.applyPersistentLoginChallenge('Steam', later, messages, 'session');
    assert.equal(
      flow.store.getPersistentLoginState('Steam').loginDeadline,
      shortened.loginDeadline
    );
  } finally {
    flow?.close();
    time.restore();
  }
});

test('anonymous platform names do not classify as credential stages', () => {
  assert.equal(getAuthStage('battlenet'), null);
  assert.equal(getAuthStage('riot'), null);
});

for (const [service, duration] of [
  ['Steam', 600000],
  ['Epic', 300000],
  ['Xbox', 600000]
]) {
  test(`${service} whole attempt survives hide, duplicate delivery and module reload`, async () => {
    const time = clock();
    const storage = new MemoryStorage();
    let flow;
    try {
      flow = await persistent(storage, service);
      const started = time.now;
      const first = await flow.start();
      assert.equal(first.loginDeadline, started + duration);
      await time.advance(90000);
      flow.render().actions.dismissModal();
      flow.render().actions.resumeModal();
      flow.store.ensurePersistentLoginTimeout(service, messages);
      flow.store.applyPersistentLoginChallenge(service, flow.reply, messages, 'session');
      flow.handlers.get(`challenge:${service}`)({ sessionId: 'session', challenge: flow.reply });
      assert.equal(flow.store.getPersistentLoginState(service).loginDeadline, started + duration);
      assert.equal(storage.getItem(`persistent-login-deadline:${service}`), null);
      flow.hide();
      assert.equal(
        JSON.parse(storage.getItem(`persistent-login-deadline:${service}`)).deadline,
        started + duration
      );
      time.timers.clear();
      flow.depart();
      flow = await persistent(storage, service);
      assert.equal(await flow.restore(), 'challenge');
      assert.equal(flow.store.getPersistentLoginState(service).loginDeadline, started + duration);
      assert.equal(storage.getItem(`persistent-login-deadline:${service}`), null);
      assert.equal([...time.timers.values()][0].at, started + duration);
      await time.advance(duration - 90000);
      assert.equal(flow.store.getPersistentLoginState(service).error?.text, messages.timedOut);
      assert.equal(storage.getItem(`persistent-login-deadline:${service}`), null);
      assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

for (const record of [
  'missing',
  'corrupt',
  'invalid',
  'different-operation',
  'different-session',
  'different-challenge'
]) {
  test(`persistent ${record} restoration exposes recovery without credential work`, async (t) => {
    const errors = t.mock.method(console, 'error', () => undefined);
    const time = clock();
    const storage = new MemoryStorage();
    let flow;
    try {
      const key = 'persistent-login-deadline:Steam';
      if (record === 'corrupt') storage.setItem(key, '{');
      else if (record !== 'missing')
        storage.setItem(
          key,
          JSON.stringify({
            version: 1,
            deadline: record === 'invalid' ? 'invalid' : time.now + 600000,
            sessionId: record === 'different-session' ? 'other' : 'session',
            operationId:
              record === 'different-operation'
                ? 'other'
                : record === 'different-challenge'
                  ? null
                  : 'operation',
            challengeId: record === 'different-challenge' ? 'other' : 'first',
            loginId: null,
            loginAttempt: null,
            codeBoxOpen: false,
            codeSentDuringPhoneWait: false
          })
        );
      flow = await persistent(storage);
      if (record === 'different-challenge') flow.reply = { ...flow.reply, operationId: undefined };
      assert.equal(await flow.restore(), 'unavailable');
      const state = flow.store.getPersistentLoginState('Steam');
      assert.equal(state.error?.text, messages.noResult);
      assert.equal(state.loginDeadline, null);
      assert.equal(state.sessionId, 'session');
      assert.equal(state.pendingChallenge.challengeId, 'first');
      const pollCount = flow.calls.filter(([name]) => name === 'poll').length;
      assert.equal(flow.reveal(), true);
      assert.equal(flow.calls.filter(([name]) => name === 'host-start').length, 0);
      assert.equal(flow.calls.filter(([name]) => name === 'resume').length, 1);
      assert.equal(await flow.render().actions.submit('credential'), false);
      flow.handlers.get('challenge:Steam')({
        sessionId: 'session',
        challenge: { ...flow.reply, credentialType: 'device-confirmation' }
      });
      assert.equal(flow.calls.filter(([name]) => name === 'poll').length, pollCount);
      assert.equal(flow.calls.filter(([name]) => name === 'submit').length, 0);
      assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);
      await flow.render().actions.cancel();
      assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
      const first = await flow.start();
      assert.equal(first.loginDeadline, time.now + 600000);
      assert.equal(flow.calls.filter(([name]) => name === 'start').length, 1);
      if (record === 'corrupt') assert.ok(errors.mock.callCount() > 0);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

test('null-operation restoration requires the exact challenge and retains the stored instant', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    storage.setItem(
      'persistent-login-deadline:Steam',
      JSON.stringify({
        version: 1,
        deadline: time.now + 120000,
        sessionId: 'session',
        operationId: null,
        challengeId: 'first',
        loginId: null,
        loginAttempt: null,
        codeBoxOpen: false,
        codeSentDuringPhoneWait: false
      })
    );
    flow = await persistent(storage);
    flow.reply = { ...flow.reply, operationId: undefined };
    assert.equal(await flow.restore(), 'challenge');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, time.now + 120000);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('first persistent reply pins a previously unknown session without changing its deadline', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    const started = time.now;
    await flow.render().actions.start();
    assert.equal(flow.store.getPersistentLoginState('Steam').sessionId, 'session');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, started + 600000);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a stale persistent operation cannot quarantine an admitted successor', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    await flow.start();
    const state = flow.store.getPersistentLoginState('Steam');
    const saved = storage.getItem('persistent-login-deadline:Steam');
    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: { ...flow.reply, operationId: 'old', credentialType: 'device-confirmation' }
    });
    assert.equal(flow.store.getPersistentLoginState('Steam'), state);
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), saved);
    assert.equal(flow.calls.filter(([name]) => name === 'submit').length, 0);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent redelivery without an operation preserves its pinned identity and deadline', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    await flow.start();
    const saved = flow.store.getPersistentLoginState('Steam').loginDeadline;
    assert.equal(
      flow.store.applyPersistentLoginChallenge(
        'Steam',
        { ...flow.reply, operationId: undefined },
        messages,
        'session'
      ),
      true
    );
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), null);
    flow.hide();
    assert.equal(
      JSON.parse(storage.getItem('persistent-login-deadline:Steam')).operationId,
      'operation'
    );
    time.timers.clear();
    flow.depart();
    flow = await persistent(storage);
    flow.reply = { ...flow.reply, operationId: undefined };
    assert.equal(await flow.restore(), 'challenge');
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), null);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, saved);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent soft close stays dismissed across first and different challenge delivery', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    let release;
    flow.startReply = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    const pending = flow.start();
    const deadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    flow.render().actions.dismissModal();
    assert.equal(flow.store.getPersistentLoginState('Steam').dismissed, true);
    release(flow.reply);
    await pending;
    assert.equal(flow.store.getPersistentLoginState('Steam').dismissed, true);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);

    const next = { ...flow.reply, challengeId: 'different' };
    flow.store.applyPersistentLoginChallenge('Steam', next, messages, 'session');
    assert.equal(flow.store.getPersistentLoginState('Steam').dismissed, true);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);

    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: { ...next, challengeId: 'signal', credentialType: 'device-confirmation' }
    });
    assert.equal(flow.store.getPersistentLoginState('Steam').dismissed, true);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);

    assert.equal(
      flow.store.applyPersistentLoginChallenge(
        'Steam',
        { ...challenge('invalid', 'password'), expiresAt: 'invalid' },
        messages,
        'session'
      ),
      false
    );
    assert.equal(flow.store.getPersistentLoginState('Steam').dismissed, true);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a later explicit nonce resumes a pending same-session start without extending its deadline', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    let release;
    flow.startReply = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    const pending = flow.start();
    const deadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    flow.render().actions.dismissModal();
    flow.store.requestPersistentLoginAttempt('Steam');

    assert.equal(flow.reveal(), true);
    assert.equal(flow.calls.filter(([name]) => name === 'start').length, 1);
    assert.equal(flow.calls.filter(([name]) => name === 'host-start').length, 0);
    assert.equal(flow.calls.filter(([name]) => name === 'resume').length, 1);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);

    release(flow.reply);
    await pending;
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a sign-in the person asked for keeps its prompt open when it fails before any challenge', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    flow.store.requestPersistentLoginAttempt('Steam');
    flow.reveal();
    flow.startReply = async () => {
      throw new Error('daemon unreachable');
    };
    await flow.start();

    const failed = flow.store.getPersistentLoginState('Steam');
    assert.equal(failed.error?.text, 'daemon unreachable');
    assert.equal(failed.loading, false);
    assert.equal(failed.pendingChallenge, null);
    assert.equal(flow.reveal(), true, 'the failure shows in the open prompt instead of closing it');
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a retry keeps the failed attempt error and its Retry until the service asks for something', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    flow.store.requestPersistentLoginAttempt('Steam');
    flow.reveal();
    flow.startReply = async () => {
      throw new Error('daemon unreachable');
    };
    await flow.start();
    assert.deepEqual(flow.view(), { opened: true, retrying: true, error: 'daemon unreachable' });

    let release;
    flow.startReply = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    const pending = flow.start();
    assert.equal(flow.store.getPersistentLoginState('Steam').loading, true);
    assert.deepEqual(flow.view(), { opened: true, retrying: true, error: 'daemon unreachable' });

    release(flow.reply);
    await pending;
    assert.deepEqual(flow.view(), { opened: true, retrying: false, error: null });
  } finally {
    flow?.close();
    time.restore();
  }
});

test('the prompt drops the text that another sign-in runs once that sign-in has ended, and a retry does not bring it back', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    flow.store.requestPersistentLoginAttempt('Steam');
    flow.reveal();
    const stageKey = 'errors.prefill.loginInProgress';
    flow.startReply = async () => {
      throw new ApiError(409, { error: stageKey, stageKey });
    };
    await flow.start();
    const other = { id: 'session', loginAttempt: 8 };
    flow.handlers.get('session:Steam')({ ...other, authState: 'LoggingIn' });
    const running = flow.view();
    assert.equal(running.opened, true);
    assert.notEqual(running.error, null, 'the reason left while the other sign-in ran');

    flow.handlers.get('session:Steam')({ ...other, authState: 'NotAuthenticated' });
    assert.deepEqual(flow.view(), { opened: true, retrying: true, error: null });

    let release;
    flow.startReply = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    const pending = flow.start();
    assert.deepEqual(flow.view(), { opened: true, retrying: true, error: null });
    release(flow.reply);
    await pending;
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a saved-login attempt that fails before any challenge keeps its prompt closed', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    flow.store.setPersistentLoginStartSessionId('Steam', 'session', true);
    flow.store.requestPersistentLoginAttempt('Steam');
    assert.equal(flow.reveal(), false);
    flow.startReply = async () => {
      throw new Error('saved login rejected');
    };
    await flow.render().actions.start();

    assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, 'saved login rejected');
    assert.equal(flow.reveal(), false, 'a saved login reports on the card, not in a prompt');
  } finally {
    flow?.close();
    time.restore();
  }
});

test('dismissal after a request nonce prevents the captured host effect from resuming', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    flow.store.requestPersistentLoginAttempt('Steam');
    flow.render().actions.dismissModal();

    assert.equal(flow.reveal(), false);
    assert.equal(flow.calls.filter(([name]) => name === 'host-start').length, 0);
    assert.equal(flow.calls.filter(([name]) => name === 'resume').length, 0);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('explicit cancellation resets locally before held poll and backend cancellation settle', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    let releasePoll;
    let releaseCancel;
    flow.poll = () =>
      new Promise((resolve) => {
        releasePoll = resolve;
      });
    flow.cancel = () =>
      new Promise((resolve) => {
        releaseCancel = resolve;
      });
    const polling = flow.restore();
    const ending = flow.render().actions.cancel();

    const reset = flow.store.getPersistentLoginState('Steam');
    assert.equal(reset.pendingChallenge, null);
    assert.equal(reset.loginDeadline, null);
    assert.equal(reset.loading, false);
    flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: flow.reply });
    assert.equal(flow.store.getPersistentLoginState('Steam').pendingChallenge, null);

    releasePoll({ ...flow.reply, challengeId: 'late-poll' });
    assert.equal(await polling, 'none');
    assert.equal(flow.store.getPersistentLoginState('Steam').pendingChallenge, null);
    releaseCancel(true);
    await ending;
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
    assert.equal(flow.store.getPersistentLoginState('Steam').pendingChallenge, null);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent approval keeps the whole-attempt deadline and acknowledges each challenge once', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    flow.reply = { ...flow.reply, credentialType: 'device-confirmation' };
    const started = time.now;
    await flow.start();
    const event = { sessionId: 'session', challenge: flow.reply };
    flow.handlers.get('challenge:Steam')(event);
    flow.handlers.get('challenge:Steam')(event);
    assert.equal(flow.calls.filter(([name]) => name === 'submit').length, 1);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, started + 600000);
  } finally {
    flow?.close();
    time.restore();
  }
});

for (const resend of ['push', 'reconnect']) {
  test(`a failed approval acknowledgment shows its error and is sent again on the next ${resend}`, async () => {
    const time = clock();
    const storage = new MemoryStorage();
    let flow;
    try {
      flow = await persistent(storage);
      flow.reply = {
        ...flow.reply,
        challengeId: `approval-${resend}`,
        credentialType: 'device-confirmation'
      };
      flow.provide = async () => {
        throw new Error('boom');
      };
      await flow.start();
      for (let tick = 0; tick < 10; tick++) await Promise.resolve();
      const state = flow.store.getPersistentLoginState('Steam');
      assert.equal(state.error?.text, 'prefill.auth.errors.confirmationSendFailed');
      assert.equal(state.pendingChallenge.challengeId, `approval-${resend}`);

      flow.provide = async () => undefined;
      if (resend === 'push')
        flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: flow.reply });
      else flow.reconnect();
      for (let tick = 0; tick < 10; tick++) await Promise.resolve();
      const acknowledgments = flow.calls.filter(
        ([name, , challenge, credential]) =>
          name === 'submit' &&
          challenge.challengeId === `approval-${resend}` &&
          credential === 'confirm'
      );
      assert.equal(acknowledgments.length, 2);
      // The resent approval reached the daemon and the wait goes on, so the dialog and the card stop showing the failure.
      const resent = flow.store.getPersistentLoginState('Steam');
      assert.equal(resent.error, null);
      assert.equal(resent.pendingChallenge.challengeId, `approval-${resend}`);
      assert.notEqual(resent.loginDeadline, null);
      assert.equal(flow.store.getPersistentLoginFailure(resent), null);
      const dialog = flow.view();
      assert.equal(dialog.opened, true);
      assert.equal(dialog.error, null);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

for (const earlier of ['sent once', 'resent after a failure']) {
  test(`an approval acknowledgment ${earlier} keeps the failure the sign-in wrote meanwhile`, async () => {
    const time = clock();
    const storage = new MemoryStorage();
    let flow;
    try {
      flow = await persistent(storage);
      flow.reply = {
        ...flow.reply,
        challengeId: `approval-${earlier}`,
        credentialType: 'device-confirmation'
      };
      const push = () =>
        flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: flow.reply });
      const acknowledgment = deferred();
      if (earlier === 'resent after a failure') {
        flow.provide = async () => {
          throw new Error('boom');
        };
        await flow.start();
        for (let tick = 0; tick < 10; tick++) await Promise.resolve();
        assert.equal(
          flow.store.getPersistentLoginState('Steam').error?.text,
          'prefill.auth.errors.confirmationSendFailed'
        );
        flow.provide = async () => {
          throw new Error('refused');
        };
        assert.equal(await flow.render().actions.submit('confirm'), false);
        flow.provide = () => acknowledgment.promise;
        push();
      } else {
        let sends = 0;
        flow.provide = async () => {
          sends++;
          if (sends === 1) return acknowledgment.promise;
          throw new Error('refused');
        };
        await flow.start();
        assert.equal(await flow.render().actions.submit('confirm'), false);
      }
      assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, 'refused');

      acknowledgment.resolve();
      for (let tick = 0; tick < 10; tick++) await Promise.resolve();
      // The acknowledgment wrote no error of its own since that failure, so the failure stays on screen.
      const state = flow.store.getPersistentLoginState('Steam');
      assert.equal(state.error?.text, 'refused');
      assert.equal(state.pendingChallenge.challengeId, `approval-${earlier}`);
      assert.equal(flow.store.getPersistentLoginFailure(state), 'refused');
      assert.equal(flow.view().error, 'refused');
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

test('duration-based restored arming extends the whole attempt after reload', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    const started = time.now;
    await flow.start();
    await time.advance(100000);
    flow.hide();
    flow.depart();
    time.timers.clear();
    flow = await persistent(storage, 'Steam', true);
    assert.equal(await flow.restore(), 'challenge');
    flow.store.ensurePersistentLoginTimeout('Steam', messages);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, started + 700000);
    assert.notEqual(flow.store.getPersistentLoginState('Steam').loginDeadline, started + 600000);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('matching past persistent record times out exactly once and never becomes unavailable', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    storage.setItem(
      'persistent-login-deadline:Steam',
      JSON.stringify({
        version: 1,
        deadline: time.now - 1,
        sessionId: 'session',
        operationId: 'operation',
        challengeId: 'first',
        loginId: null,
        loginAttempt: null,
        codeBoxOpen: false,
        codeSentDuringPhoneWait: false
      })
    );
    flow = await persistent(storage);
    assert.equal(await flow.restore(), 'unavailable');
    assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, messages.timedOut);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), null);
    await time.advance(1);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent challenge bounds only narrow the original whole attempt', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    await flow.start();
    const bound = time.now + 100000;
    assert.equal(
      flow.store.applyPersistentLoginChallenge(
        'Steam',
        { ...flow.reply, expiresAt: new Date(bound).toISOString() },
        messages,
        'session'
      ),
      true
    );
    assert.equal(
      flow.store.applyPersistentLoginChallenge(
        'Steam',
        { ...flow.reply, challengeId: 'second' },
        messages,
        'session'
      ),
      true
    );
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, bound);
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), null);
    flow.hide();
    assert.equal(JSON.parse(storage.getItem('persistent-login-deadline:Steam')).deadline, bound);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('persistent success after reload clears matching storage and stale reconciliation cannot replace a retry', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    await flow.start();
    flow.hide();
    flow.depart();
    time.timers.clear();
    flow = await persistent(storage);
    flow.poll = async () => ({ authenticated: true, sessionId: 'session' });
    assert.equal(await flow.restore(), 'authenticated');
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), null);
    flow.store.resetPersistentLoginState('Steam');
    let resolve;
    flow.poll = () =>
      new Promise((done) => {
        resolve = done;
      });
    const restoring = flow.restore();
    flow.store.resetPersistentLoginState('Steam');
    await flow.start();
    const saved = storage.getItem('persistent-login-deadline:Steam');
    resolve({ ...flow.reply, operationId: 'old' });
    assert.equal(await restoring, 'none');
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), saved);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('slow persistent cancellation cannot reset or delete a successor', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    await flow.start();
    let release;
    flow.cancel = () =>
      new Promise((done) => {
        release = done;
      });
    const ending = flow.render().actions.cancel();
    flow.reply = { ...flow.reply, operationId: 'retry', challengeId: 'retry' };
    await flow.start();
    flow.hide();
    const saved = storage.getItem('persistent-login-deadline:Steam');
    assert.equal(JSON.parse(saved).operationId, 'retry');
    release();
    await ending;
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), saved);
    assert.equal(flow.store.getPersistentLoginState('Steam').pendingChallenge.challengeId, 'retry');
  } finally {
    flow?.close();
    time.restore();
  }
});

// X, Escape and Cancel on a container login prompt run cancel() and then close the prompt in the
// same tick, the way the service dialog's dismiss handler writes `dismissed`.
const cancelThenDismiss = async (flow) => {
  let reject;
  flow.cancel = () =>
    new Promise((_done, fail) => {
      reject = fail;
    });
  const ending = flow.render().actions.cancel();
  flow.store.updatePersistentLoginState('Steam', (current) => ({ ...current, dismissed: true }));
  return { ending, reject: () => reject(new Error('cancel request failed')) };
};

test('a failed server cancel after the prompt closes leaves the not-canceled error', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const { ending, reject } = await cancelThenDismiss(flow);
    reject();
    await ending;
    assert.equal(
      flow.store.getPersistentLoginState('Steam').error?.text,
      'prefill.persistent.loginNotCanceled'
    );
    assert.equal(flow.store.getPersistentLoginState('Steam').error?.unanswered, undefined);
    // The red text shows, but the account does not read "Login failed".
    assert.equal(flow.store.getPersistentLoginState('Steam').endReason, 'cancelFailed');
    assert.equal(
      flow.store.getPersistentLoginFailure(flow.store.getPersistentLoginState('Steam')),
      null
    );
  } finally {
    flow?.close();
    time.restore();
  }
});

for (const [refusal, shown] of [
  [
    new ApiError(409, {
      error: 'The sign-in could not be canceled.',
      stageKey: 'errors.prefill.loginCancelUnconfirmed'
    }),
    'The sign-in could not be canceled.'
  ],
  [new ApiError(502, {}), 'prefill.persistent.loginNotCanceled']
]) {
  test(`a cancel refused with status ${refusal.status} shows ${shown}`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage());
      await flow.start();
      flow.cancel = async () => {
        throw refusal;
      };
      await flow.render().actions.cancel();
      assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, shown);
      assert.equal(flow.store.getPersistentLoginState('Steam').error?.unanswered, undefined);
      assert.equal(flow.store.getPersistentLoginState('Steam').endReason, 'cancelFailed');
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

for (const [name, lost] of Object.entries(LOST_ANSWERS)) {
  test(`a cancel where ${name} marks the error unanswered`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage());
      await flow.start();
      flow.cancel = async () => {
        throw lost();
      };
      await flow.render().actions.cancel();
      assert.deepEqual(flow.store.getPersistentLoginState('Steam').error, {
        text: 'common.errors.changeNoAnswer',
        unanswered: true
      });
      assert.equal(flow.store.getPersistentLoginState('Steam').endReason, 'cancelFailed');
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

test('a cancel names the login attempt of the challenge it ends', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    flow.reply = { ...flow.reply, loginAttempt: 7 };
    await flow.start();
    flow.cancel = async () => undefined;
    await flow.render().actions.cancel();
    const startCall = flow.calls.find(([name]) => name === 'start');
    const loginId = startCall.at(-1);
    assert.match(loginId, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i);
    assert.deepEqual(
      flow.calls.filter(([name]) => name === 'cancel'),
      [['cancel', 'Steam', 'session', { loginId, loginAttempt: 7 }]]
    );
  } finally {
    flow?.close();
    time.restore();
  }
});

test('closing before the first response cancels the exact login on every platform', async () => {
  for (const service of ['Steam', 'Epic', 'Xbox']) {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage(), service);
      let resolveStart;
      flow.startReply = () =>
        new Promise((resolve) => {
          resolveStart = resolve;
        });
      flow.store.setPersistentLoginStartSessionId(service, 'session');
      const starting = flow.render().actions.start();
      const startCall = flow.calls.find(([name]) => name === 'start');
      const loginId = startCall.at(-1);
      await flow.render().actions.cancel();
      assert.deepEqual(
        flow.calls.filter(([name]) => name === 'cancel'),
        [['cancel', service, 'session', { loginId, loginAttempt: null }]]
      );
      assert.match(
        loginId,
        /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i
      );
      resolveStart({ authenticated: true, sessionId: 'session' });
      await starting;
      assert.equal(flow.store.getPersistentLoginState(service).loginId, null);
    } finally {
      flow?.close();
      time.restore();
    }
  }
});

for (const [service, credentialType] of [
  ['Steam', 'username'],
  ['Epic', 'authorization-url'],
  ['Xbox', 'device-code']
]) {
  test(`${service} SignalR challenge owns the flow when the start response arrives later`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage(), service);
      const held = deferred();
      flow.startReply = () => held.promise;
      flow.store.setPersistentLoginStartSessionId(service, 'session');
      const starting = flow.render().actions.start();
      const deadline = flow.store.getPersistentLoginState(service).loginDeadline;
      const pushed = {
        ...challenge('signal-first', credentialType),
        sessionId: 'session'
      };
      flow.handlers.get(`challenge:${service}`)({ sessionId: 'session', challenge: pushed });
      held.resolve({ ...challenge('http-late', credentialType), sessionId: 'session' });

      const result = await starting;
      const current = flow.store.getPersistentLoginState(service);
      assert.equal(result.challengeId, 'signal-first');
      assert.equal(current.pendingChallenge.challengeId, 'signal-first');
      assert.equal(current.loginDeadline, deadline);
      assert.equal(current.error, null);
      assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

test('a later SignalR stage keeps ownership when the start request fails late', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    const held = deferred();
    flow.startReply = () => held.promise;
    flow.store.setPersistentLoginStartSessionId('Steam', 'session');
    const starting = flow.render().actions.start();
    const deadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    const first = { ...challenge('credentials', 'username'), sessionId: 'session' };
    flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: first });
    assert.ok(flow.store.beginPersistentLoginStep('Steam', 'credentials'));
    flow.store.updatePersistentLoginState('Steam', (current) => ({
      ...current,
      dismissed: true
    }));
    const second = { ...challenge('two-factor', '2fa'), sessionId: 'session' };
    flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: second });
    held.reject(new Error('late start failed'));

    const result = await starting;
    const current = flow.store.getPersistentLoginState('Steam');
    assert.equal(result.challengeId, 'two-factor');
    assert.equal(current.pendingChallenge.challengeId, 'two-factor');
    assert.equal(current.loginDeadline, deadline);
    assert.equal(current.dismissed, true);
    assert.equal(current.loading, false);
    assert.equal(current.error, null);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);
  } finally {
    flow?.close();
    time.restore();
  }
});

for (const service of ['Steam', 'Epic']) {
  for (const outcome of ['success', 'failure']) {
    test(`${service} SignalR authentication owns the flow after a late start ${outcome}`, async () => {
      const time = clock();
      let flow;
      try {
        flow = await persistent(new MemoryStorage(), service);
        const held = deferred();
        flow.startReply = () => held.promise;
        flow.store.setPersistentLoginStartSessionId(service, 'session');
        const starting = flow.render().actions.start();
        const loginId = flow.calls.find(([name]) => name === 'start').at(-1);
        flow.handlers.get(`auth:${service}`)({
          sessionId: 'session',
          authState: 'Authenticated'
        });
        if (outcome === 'success') held.resolve({ authenticated: true, sessionId: 'session' });
        else held.reject(new Error('late start failed'));

        await starting;
        const current = flow.store.getPersistentLoginState(service);
        assert.equal(current.authenticated, true);
        assert.equal(current.loginId, loginId);
        assert.equal(current.error, null);
        assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);
      } finally {
        flow?.close();
        time.restore();
      }
    });
  }
}

for (const outcome of ['challenge', 'authenticated', 'failure']) {
  test(`a stale ${outcome} start cleans up its original session without changing a successor`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage());
      const old = deferred();
      flow.startReply = () => old.promise;
      flow.store.setPersistentLoginStartSessionId('Steam', 'session-A', outcome !== 'challenge');
      const starting = flow.render().actions.start();
      const oldId = flow.calls.find(([name]) => name === 'start').at(-1);

      flow.store.resetPersistentLoginState('Steam');
      flow.reply = {
        ...flow.reply,
        sessionId: 'session-B',
        challengeId: 'new',
        operationId: 'new'
      };
      flow.startReply = async () => flow.reply;
      flow.store.setPersistentLoginStartSessionId('Steam', 'session-B');
      await flow.render().actions.start();
      const successor = flow.store.getPersistentLoginState('Steam');

      if (outcome === 'failure') old.reject(new Error('old request failed'));
      else if (outcome === 'authenticated')
        old.resolve({ authenticated: true, sessionId: 'session-A' });
      else old.resolve({ ...challenge('old', 'password'), sessionId: 'session-A' });
      await starting;

      assert.equal(flow.store.getPersistentLoginState('Steam'), successor);
      assert.deepEqual(
        flow.calls.filter(([name]) => name === 'cancel'),
        [
          [
            'cancel',
            'Steam',
            'session-A',
            { loginId: oldId, loginAttempt: outcome === 'challenge' ? 7 : null }
          ]
        ]
      );
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

for (const ending of ['clock', 'person']) {
  test(`a start that answers after the ${ending} ended it names the expiry reason only for the clock`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage());
      const held = deferred();
      flow.startReply = () => held.promise;
      const starting = flow.render().actions.start();
      const loginId = flow.calls.find(([name]) => name === 'start').at(-1);

      if (ending === 'clock') await time.advance(24 * 60 * 60 * 1000);
      else await flow.render().actions.cancel();
      assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);

      held.resolve({ ...challenge('late', 'password'), sessionId: 'session-A' });
      await starting;

      const identity = { loginId, loginAttempt: 7 };
      assert.deepEqual(
        flow.calls.filter(([name]) => name === 'cancel'),
        ending === 'clock'
          ? [
              [
                'cancel',
                'Steam',
                'session-A',
                identity,
                'common.notifications.warnings.signInExpired'
              ]
            ]
          : [['cancel', 'Steam', 'session-A', identity]]
      );
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

for (const [stageKey, shown] of [
  ['errors.prefill.loginInProgress', 'prefill.persistent.loginBusy'],
  ['errors.prefill.sessionReplaced', 'needs to be started again'],
  ['errors.prefill.containerBusy', 'needs to be started again']
]) {
  test(`a refused start keyed ${stageKey} shows ${shown}`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage());
      flow.startReply = async () => {
        throw new ApiError(409, { error: 'needs to be started again', stageKey });
      };
      flow.store.setPersistentLoginStartSessionId('Steam', 'session');
      await flow.render().actions.start();
      assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, shown);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

test('an adopted challenge cancels by numeric attempt and an unidentified session sends no request', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    flow.store.updatePersistentLoginState('Steam', (current) => ({
      ...current,
      sessionId: 'session',
      pendingChallenge: { ...flow.reply, loginAttempt: 9 }
    }));
    assert.equal(await flow.store.endPersistentLogin('Steam'), true);
    assert.deepEqual(
      flow.calls.filter(([name]) => name === 'cancel'),
      [['cancel', 'Steam', 'session', { loginAttempt: 9 }]]
    );

    flow.store.updatePersistentLoginState('Steam', (current) => ({
      ...current,
      sessionId: 'session',
      loading: true
    }));
    assert.equal(await flow.store.endPersistentLogin('Steam'), false);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a failed server cancel leaves a newer login attempt without an error', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const { ending, reject } = await cancelThenDismiss(flow);
    flow.cancel = async () => true;
    flow.reply = { ...flow.reply, operationId: 'retry', challengeId: 'retry' };
    await flow.start();
    reject();
    await ending;
    const current = flow.store.getPersistentLoginState('Steam');
    assert.equal(current.pendingChallenge.challengeId, 'retry');
    assert.equal(current.error, null);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('login stays blocked until the server cancel answers, whether it succeeds or fails', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const { ending, reject } = await cancelThenDismiss(flow);
    // The store is at rest at once, but a login started now would race the server's cancel.
    assert.equal(flow.store.getPersistentLoginState('Steam').loading, false);
    assert.equal(flow.store.usePersistentLoginCanceling('Steam'), true);
    reject();
    await ending;
    assert.equal(flow.store.usePersistentLoginCanceling('Steam'), false);

    await flow.start();
    let release;
    flow.cancel = () =>
      new Promise((done) => {
        release = done;
      });
    const succeeding = flow.render().actions.cancel();
    assert.equal(flow.store.usePersistentLoginCanceling('Steam'), true);
    release();
    await succeeding;
    assert.equal(flow.store.usePersistentLoginCanceling('Steam'), false);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('a canceled login with a deadline leaves no timer to send a second cancel', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage());
    await flow.start();
    const deadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    assert.ok(deadline > time.now);
    await flow.render().actions.cancel();
    await time.advance(deadline - time.now + 1000);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('initially blocked storage refuses a persistent lifetime and login request', async (t) => {
  const warnings = t.mock.method(console, 'warn', () => undefined);
  const time = clock();
  let flow;
  const storage = {
    getItem() {
      throw new Error('blocked');
    },
    setItem() {
      throw new Error('blocked');
    },
    removeItem() {
      throw new Error('blocked');
    }
  };
  try {
    flow = await persistent(storage);
    await flow.start();
    await time.advance(100000);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);
    assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, messages.noResult);
    assert.equal(flow.calls.filter(([name]) => name === 'start').length, 0);
    flow.depart();
    time.timers.clear();
    flow = await persistent(storage);
    assert.equal(await flow.restore(), 'unavailable');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);
    assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 0);
    assert.ok(warnings.mock.callCount() > 0);
  } finally {
    flow?.close();
    time.restore();
  }
});

for (const mode of ['recovered', 'blocked', 'continuous'])
  test(`${mode} snapshot cannot silently lose an accepted lower bound`, async (t) => {
    t.mock.method(console, 'error', () => undefined);
    t.mock.method(console, 'warn', () => undefined);
    const time = clock();
    const backing = new MemoryStorage();
    let blocked = false;
    let flow;
    const storage = {
      getItem: (key) => backing.getItem(key),
      removeItem(key) {
        if (blocked && mode === 'blocked') throw new Error('blocked');
        backing.removeItem(key);
      },
      setItem(key, value) {
        if (blocked) throw new Error('blocked');
        backing.setItem(key, value);
      }
    };
    try {
      flow = await persistent(storage, 'Steam', mode === 'continuous' ? mode : false);
      await flow.start();
      const original = time.now + 600000;
      flow.hide();
      assert.equal(
        JSON.parse(backing.getItem('persistent-login-deadline:Steam')).deadline,
        original
      );
      flow.depart();
      time.timers.clear();
      flow = await persistent(storage, 'Steam', mode === 'continuous' ? mode : false);
      assert.equal(await flow.restore(), 'challenge');
      if (mode !== 'continuous')
        assert.equal(backing.getItem('persistent-login-deadline:Steam'), null);
      const narrowed = time.now + 100000;
      blocked = true;
      flow.store.applyPersistentLoginChallenge(
        'Steam',
        { ...flow.reply, expiresAt: new Date(narrowed).toISOString() },
        messages,
        'session'
      );
      assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, narrowed);
      if (mode !== 'blocked') blocked = false;
      flow.hide();
      flow.depart();
      time.timers.clear();
      flow = await persistent(storage);
      flow.reply = { ...flow.reply, challengeId: 'second' };
      if (mode === 'blocked') {
        assert.equal(await flow.restore(), 'unavailable');
        assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);
        assert.equal(backing.getItem('persistent-login-deadline:Steam'), null);
        assert.equal(await flow.render().actions.submit('credential'), false);
        flow.handlers.get('challenge:Steam')({
          sessionId: 'session',
          challenge: { ...flow.reply, credentialType: 'device-confirmation' }
        });
        assert.deepEqual(
          flow.calls.map(([name]) => name),
          ['poll']
        );
        blocked = false;
        flow.depart();
        flow = await persistent(storage);
        assert.equal(await flow.restore(), 'unavailable');
        assert.equal(backing.getItem('persistent-login-deadline:Steam'), null);
      } else {
        assert.equal(await flow.restore(), 'challenge');
        assert.equal(
          flow.store.getPersistentLoginState('Steam').loginDeadline,
          mode === 'continuous' ? original : narrowed
        );
        if (mode === 'continuous')
          assert.notEqual(flow.store.getPersistentLoginState('Steam').loginDeadline, narrowed);
      }
    } finally {
      flow?.close();
      time.restore();
    }
  });

test('failed removal refuses restore and fresh start until the original snapshot can be consumed', async (t) => {
  t.mock.method(console, 'error', () => undefined);
  const time = clock();
  const backing = new MemoryStorage();
  const key = 'persistent-login-deadline:Steam';
  const saved = JSON.stringify({
    version: 1,
    deadline: time.now + 400000,
    sessionId: 'session',
    operationId: 'operation',
    challengeId: 'first',
    loginId: null,
    loginAttempt: null,
    codeBoxOpen: false,
    codeSentDuringPhoneWait: false
  });
  backing.setItem(key, saved);
  let blocked = true;
  const storage = {
    getItem: (key) => backing.getItem(key),
    setItem: (key, value) => backing.setItem(key, value),
    removeItem(key) {
      if (blocked && key !== '__storage_test__') throw new Error('blocked');
      backing.removeItem(key);
    }
  };
  let flow;
  try {
    flow = await persistent(storage);
    flow.reply = { ...flow.reply, expiresAt: new Date(time.now + 100000).toISOString() };
    assert.equal(await flow.restore(), 'unavailable');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);
    assert.equal(backing.getItem(key), saved);
    flow.store.resetPersistentLoginState('Steam');
    await flow.start();
    assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, messages.noResult);
    assert.equal(flow.calls.filter(([name]) => name === 'start').length, 0);
    assert.equal(backing.getItem(key), saved);
    blocked = false;
    flow.reply = { ...flow.reply, expiresAt: new Date(time.now + 86400000).toISOString() };
    assert.equal(await flow.restore(), 'challenge');
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, time.now + 400000);
    assert.equal(backing.getItem(key), null);
  } finally {
    flow?.close();
    time.restore();
  }
});

for (const mode of ['resume', 'elapsed', 'remove-failed'])
  test(`back-forward cache ${mode} consumes before any progress`, async (t) => {
    t.mock.method(console, 'error', () => undefined);
    const time = clock();
    const backing = new MemoryStorage();
    const key = 'persistent-login-deadline:Steam';
    let blocked = false;
    const storage = {
      getItem: (key) => backing.getItem(key),
      setItem: (key, value) => backing.setItem(key, value),
      removeItem(key) {
        if (blocked) throw new Error('blocked');
        backing.removeItem(key);
      }
    };
    let flow;
    try {
      flow = await persistent(storage);
      await flow.start();
      const original = flow.store.getPersistentLoginState('Steam').loginDeadline;
      let release;
      flow.poll = () =>
        new Promise((resolve) => {
          release = resolve;
        });
      const pending = flow.restore();
      flow.hide();
      const saved = backing.getItem(key);
      assert.equal(JSON.parse(saved).deadline, original);
      assert.equal(time.timers.size, 0);
      flow.handlers.get('challenge:Steam')({
        sessionId: 'session',
        challenge: {
          ...flow.reply,
          credentialType: 'device-confirmation',
          expiresAt: new Date(time.now + 100000).toISOString()
        }
      });
      release({ authenticated: true, sessionId: 'session' });
      assert.equal(await pending, 'none');
      assert.equal(await flow.render().actions.submit('credential'), false);
      assert.equal(await flow.render().actions.start(), null);
      assert.equal(await flow.restore(), 'none');
      assert.deepEqual(
        flow.calls.map(([name]) => name),
        ['start', 'poll']
      );
      assert.equal(backing.getItem(key), saved);
      assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, original);
      if (mode === 'elapsed') await time.advance(600001);
      if (mode === 'remove-failed') blocked = true;
      flow.show();
      if (mode === 'resume') {
        assert.equal(backing.getItem(key), null);
        assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, original);
        const narrowed = time.now + 100000;
        assert.equal(
          flow.store.applyPersistentLoginChallenge(
            'Steam',
            { ...flow.reply, expiresAt: new Date(narrowed).toISOString() },
            messages,
            'session'
          ),
          true
        );
        flow.hide();
        assert.equal(JSON.parse(backing.getItem(key)).deadline, narrowed);
        flow.show();
        assert.equal(backing.getItem(key), null);
      } else if (mode === 'elapsed') {
        assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, messages.timedOut);
        flow.show();
        assert.equal(flow.calls.filter(([name]) => name === 'cancel').length, 1);
        assert.equal(backing.getItem(key), null);
      } else {
        assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, messages.noResult);
        assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);
        assert.equal(await flow.render().actions.submit('credential'), false);
        assert.equal(backing.getItem(key), saved);
        assert.deepEqual(
          flow.calls.map(([name]) => name),
          ['start', 'poll']
        );
      }
    } finally {
      blocked = false;
      flow?.close();
      time.restore();
    }
  });

for (const mode of ['abrupt', 'legacy'])
  test(`${mode} document cannot reconstruct a reload lifetime`, async () => {
    const time = clock();
    const storage = new MemoryStorage();
    const key = 'persistent-login-deadline:Steam';
    let flow;
    try {
      flow = await persistent(storage);
      await flow.start();
      flow.render().actions.dismissModal();
      flow.depart();
      assert.equal(storage.getItem(key), null);
      time.timers.clear();
      if (mode === 'legacy')
        storage.setItem(
          key,
          JSON.stringify({
            deadline: time.now + 600000,
            sessionId: 'session',
            operationId: 'operation',
            challengeId: 'first'
          })
        );
      flow = await persistent(storage);
      assert.equal(await flow.restore(), 'unavailable');
      assert.equal(flow.store.getPersistentLoginState('Steam').error?.text, messages.noResult);
      assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, null);
      assert.deepEqual(
        flow.calls.map(([name]) => name),
        ['poll']
      );
    } finally {
      flow?.close();
      time.restore();
    }
  });

test('suspended start and authentication pushes cannot replace or remove a saved clock', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  const key = 'persistent-login-deadline:Steam';
  let flow;
  try {
    flow = await persistent(storage);
    let release;
    flow.startReply = () =>
      new Promise((resolve) => {
        release = resolve;
      });
    const pending = flow.start();
    const deadline = flow.store.getPersistentLoginState('Steam').loginDeadline;
    flow.hide();
    const saved = storage.getItem(key);
    release({ ...flow.reply, expiresAt: new Date(time.now + 100000).toISOString() });
    await pending;
    flow.handlers.get('auth:Steam')({ sessionId: 'session', authState: 'Authenticated' });
    assert.equal(storage.getItem(key), saved);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);
    assert.equal(flow.store.getPersistentLoginState('Steam').authenticated, false);
    assert.deepEqual(
      flow.calls.map(([name]) => name),
      ['start']
    );
    flow.show();
    assert.equal(storage.getItem(key), null);
    assert.equal(flow.store.getPersistentLoginState('Steam').loginDeadline, deadline);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('terminal cleanup removes only the matching suspended service snapshot', async () => {
  const time = clock();
  const storage = new MemoryStorage();
  let flow;
  try {
    flow = await persistent(storage);
    await flow.start();
    flow.store.setPersistentLoginStartSessionId('Epic', 'epic-session');
    assert.equal(flow.store.armPersistentLoginTimeout('Epic', time.now + 300000, messages), true);
    flow.hide();
    const epic = storage.getItem('persistent-login-deadline:Epic');
    assert.equal(JSON.parse(epic).deadline, time.now + 300000);
    flow.store.resetPersistentLoginState('Steam');
    assert.equal(storage.getItem('persistent-login-deadline:Steam'), null);
    assert.equal(storage.getItem('persistent-login-deadline:Epic'), epic);
    flow.show();
    flow.store.resetPersistentLoginState('Epic');
    assert.equal(storage.getItem('persistent-login-deadline:Epic'), null);
  } finally {
    flow?.close();
    time.restore();
  }
});

test('storage receipts report backing mutations while preserving fallback contents', async (t) => {
  const errors = t.mock.method(console, 'error', () => undefined);
  const warnings = t.mock.method(console, 'warn', () => undefined);
  const backing = new MemoryStorage();
  let writes = true,
    reads = true,
    deletes = true;
  const storage = {
    getItem(key) {
      if (!reads) throw new Error('blocked');
      return backing.getItem(key);
    },
    setItem(key, value) {
      if (!writes) throw new Error('blocked');
      backing.setItem(key, value);
    },
    removeItem(key) {
      if (!deletes) throw new Error('blocked');
      backing.removeItem(key);
    }
  };
  let flow;
  try {
    flow = await persistent(storage);
    const safe = flow.storage;
    assert.equal(safe.setItem('key', 'original'), true);
    assert.equal(safe.setJSON('json', { a: 1 }), true);
    assert.equal(safe.removeItem('json'), true);
    assert.equal(safe.removeItem('absent'), true);
    writes = false;
    assert.equal(safe.setItem('key', 'memory'), false);
    assert.equal(safe.getItem('key'), 'original');
    reads = false;
    assert.equal(safe.getItem('key'), 'memory');
    deletes = false;
    assert.equal(safe.removeItem('key'), false);
    assert.equal(safe.getItem('key'), null);
    assert.equal(safe.setJSON('bad', 1n), false);
    assert.equal(safe.isAvailable(), true);
    flow.depart();
    flow = await persistent(storage);
    assert.equal(flow.storage.isAvailable(), false);
    assert.equal(flow.storage.setJSON('key', { a: 2 }), false);
    assert.deepEqual(flow.storage.getJSON('key'), { a: 2 });
    assert.equal(flow.storage.removeItem('key'), false);
    assert.equal(flow.storage.getItem('key'), null);
    assert.ok(errors.mock.callCount() > 0);
    assert.ok(warnings.mock.callCount() > 0);
  } finally {
    flow?.close();
  }
});

const cancelAuthModalLogin = (
  await import(await compileToUrl('../src/components/modals/auth/authModalCancel.ts'))
).cancelAuthModalLogin;

const dismissOf = (flow, service) => () => {
  if (!flow.store.hasActivePersistentLogin(service)) return;
  flow.store.updatePersistentLoginState(service, (current) => ({ ...current, dismissed: true }));
};

for (const service of ['Steam', 'Epic', 'Xbox']) {
  for (const [label, refusal, expected] of [
    ['502', new ApiError(502, {}), 'prefill.persistent.loginNotCanceled'],
    [
      'stageKey',
      new ApiError(409, {
        error: 'The sign-in could not be canceled.',
        stageKey: 'errors.prefill.loginCancelUnconfirmed'
      }),
      'The sign-in could not be canceled.'
    ]
  ]) {
    test(`D1 ${service} cancelAuthModalLogin reports ${label} failure, keeps typed name, and sets no dismissed mark`, async () => {
      const time = clock();
      let flow;
      try {
        flow = await persistent(new MemoryStorage(), service);
        flow.reply = {
          ...challenge(
            'ask-1',
            service === 'Epic'
              ? 'authorization-url'
              : service === 'Xbox'
                ? 'device-code'
                : 'username'
          ),
          sessionId: 'session'
        };
        await flow.start();
        const held = deferred();
        flow.cancel = () => held.promise;
        const view = flow.render();
        cancelAuthModalLogin({
          setIsSubmitting: () => undefined,
          cancelPendingRequest: view.actions.cancelPendingRequest,
          resetAuthForm: view.actions.resetAuthForm,
          onClose: dismissOf(flow, service)
        });
        flow.render().actions.setUsername('typed-after-cancel');
        held.reject(refusal);
        await turn();
        const state = flow.store.getPersistentLoginState(service);
        assert.equal(state.error?.text, expected);
        assert.equal(state.endReason, 'cancelFailed');
        assert.equal(state.dismissed, false);
        assert.equal(flow.render().state.username, 'typed-after-cancel');

        flow.reply = {
          ...challenge(
            'ask-2',
            service === 'Epic'
              ? 'authorization-url'
              : service === 'Xbox'
                ? 'device-code'
                : 'username'
          ),
          sessionId: 'session'
        };
        await flow.start();
        flow.cancel = async () => {
          throw refusal;
        };
        assert.equal(await flow.render().actions.cancel(), false);
      } finally {
        flow?.close();
        time.restore();
      }
    });
  }
}

for (const intervention of ['start', 'stop', 'logout']) {
  test(`D2 ${intervention} before a held cancel fails drops the late cancel failure`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage(), 'Steam');
      flow.reply = { ...challenge('ask-1', 'username'), sessionId: 'session' };
      await flow.start();
      const held = deferred();
      flow.cancel = () => held.promise;
      const view = flow.render();
      cancelAuthModalLogin({
        setIsSubmitting: () => undefined,
        cancelPendingRequest: view.actions.cancelPendingRequest,
        resetAuthForm: view.actions.resetAuthForm,
        onClose: dismissOf(flow, 'Steam')
      });
      if (intervention === 'start') {
        flow.reply = { ...challenge('ask-2', 'username'), sessionId: 'session' };
        await flow.start();
      } else {
        flow.store.resetPersistentLoginState('Steam');
      }
      const before = flow.store.getPersistentLoginState('Steam');
      held.reject(new ApiError(502, {}));
      await turn();
      const after = flow.store.getPersistentLoginState('Steam');
      assert.equal(after.error, before.error);
      assert.equal(after.endReason, before.endReason);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

const CODE_REFUSED = 'modals.steamAuth.errors.codeRejected';
const EMAIL_CODE_REFUSED = 'modals.steamAuth.errors.emailCodeRejected';
const EPIC_REFUSED = 'modals.epicAuth.errors.codeRejected';
for (const [label, service, firstType, field, value, duringPhone, reason] of [
  ['password', 'Steam', 'password', 'password', 'secret', false, null],
  ['app code', 'Steam', '2fa', 'twoFactorCode', '12345', false, CODE_REFUSED],
  ['email code', 'Steam', 'steamguard', 'emailCode', 'ABCDE', false, EMAIL_CODE_REFUSED],
  ['Epic code', 'Epic', 'authorization-url', 'authorizationCode', 'epic-123', false, EPIC_REFUSED],
  ['code beside phone wait', 'Steam', '2fa', 'twoFactorCode', '54321', true, CODE_REFUSED]
]) {
  test(`D3 refused ${label} empties its box and keeps the name`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage(), service);
      const first = {
        ...challenge('first-ask', firstType),
        sessionId: 'session',
        ...(duringPhone ? { duringPhoneApproval: true } : {})
      };
      flow.reply = duringPhone
        ? { ...challenge('phone-wait', 'device-confirmation'), sessionId: 'session' }
        : first;
      await flow.start();
      if (duringPhone) {
        flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: first });
        flow.render().actions.switchToManualCode();
      }
      const view = flow.render();
      view.actions.setUsername('alice');
      if (field === 'password') view.actions.setPassword(value);
      if (field === 'twoFactorCode') view.actions.setTwoFactorCode(value);
      if (field === 'emailCode') view.actions.setEmailCode(value);
      if (field === 'authorizationCode') view.actions.setAuthorizationCode(value);
      const sending = flow.render().actions.handleAuthenticate();
      await turn();
      flow.handlers.get(`challenge:${service}`)({
        sessionId: 'session',
        challenge: {
          ...challenge('retry-ask', firstType),
          sessionId: 'session',
          ...(duringPhone ? { duringPhoneApproval: true } : {})
        }
      });
      await sending;
      const state = flow.render().state;
      assert.equal(state[field], '');
      assert.equal(state.username, 'alice');
      assert.equal(state.error, reason);
      if (reason !== null) assert.equal(state.loading, false);
      // The card behind the dialog must not call a sign-in that still waits a failed one.
      const entry = flow.store.getPersistentLoginState(service);
      assert.equal(flow.store.getPersistentLoginFailure(entry), null);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

for (const ending of ['authenticated', 'refused', 'timedOut', 'sessionGone']) {
  test(`D4 ${ending} ending empties every box and clears useManualCode while keeping failure text`, async () => {
    const time = clock();
    let flow;
    try {
      flow = await persistent(new MemoryStorage(), 'Steam');
      flow.reply = { ...challenge('ask-1', '2fa'), sessionId: 'session' };
      await flow.start();
      const view = flow.render();
      view.actions.setUsername('alice');
      view.actions.setPassword('secret');
      view.actions.setTwoFactorCode('12345');
      view.actions.setEmailCode('ABCDE');
      view.actions.setAuthorizationCode('epic-123');
      view.actions.setUseManualCode(true);
      flow.render();

      if (ending === 'authenticated') {
        flow.store.markPersistentLoginAuthenticated('Steam');
      } else if (ending === 'refused') {
        flow.store.resetPersistentLoginSessionReplaced('Steam', 'refused reason');
      } else if (ending === 'timedOut') {
        flow.store.armPersistentLoginTimeout('Steam', time.now - 1, messages);
      } else {
        flow.store.resetPersistentLoginState('Steam');
      }
      flow.render();
      const state = flow.render().state;
      assert.equal(state.password, '');
      assert.equal(state.twoFactorCode, '');
      assert.equal(state.emailCode, '');
      assert.equal(state.authorizationCode, '');
      assert.equal(state.useManualCode, false);
      assert.equal(state.username, '');
      if (ending === 'refused') assert.equal(state.error, 'refused reason');
      if (ending === 'timedOut') assert.equal(state.error, messages.timedOut);
    } finally {
      flow?.close();
      time.restore();
    }
  });
}

test('D4 start failing before the first prompt keeps the password', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage(), 'Steam');
    flow.startReply = async () => {
      throw new Error('offline');
    };
    const view = flow.render();
    view.actions.setUsername('alice');
    view.actions.setPassword('keep-me');
    await flow.start();
    const state = flow.render().state;
    assert.equal(state.password, 'keep-me');
    assert.equal(state.error, 'offline');
  } finally {
    flow?.close();
    time.restore();
  }
});

test('D5 Epic empty code shows authCodeRequired and sends no request', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage(), 'Epic');
    const container = await containerAtCodeStep(flow, 'Epic', 'authorization-url');
    try {
      flow.calls.length = 0;
      assert.equal(await container.render().actions.handleAuthenticate(), false);
      assert.equal(
        flow.store.getPersistentLoginState('Epic').error?.text,
        'prefill.auth.errors.authCodeRequired'
      );
      assert.equal(flow.calls.filter(([name]) => name === 'submit').length, 0);
    } finally {
      container.unmount();
    }
  } finally {
    flow?.close();
    time.restore();
  }
});

test('D6 failed phone confirm shows confirmationSendFailed and resends on next push and read', async () => {
  const time = clock();
  let flow;
  try {
    flow = await persistent(new MemoryStorage(), 'Steam');
    flow.reply = { ...challenge('phone-d6', 'device-confirmation'), sessionId: 'session' };
    flow.provide = async () => {
      throw new Error('network');
    };
    await flow.start();
    await turn();
    assert.equal(
      flow.store.getPersistentLoginState('Steam').error?.text,
      'prefill.auth.errors.confirmationSendFailed'
    );
    flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: flow.reply });
    await turn();
    assert.equal(
      flow.calls.filter(
        ([name, , c, cred]) =>
          name === 'submit' && c.challengeId === 'phone-d6' && cred === 'confirm'
      ).length,
      2
    );
    flow.provide = async () => undefined;
    flow.reconnect();
    await turn();
    assert.equal(
      flow.calls.filter(
        ([name, , c, cred]) =>
          name === 'submit' && c.challengeId === 'phone-d6' && cred === 'confirm'
      ).length,
      3
    );
    assert.equal(flow.store.getPersistentLoginState('Steam').error, null);
  } finally {
    flow?.close();
    time.restore();
  }
});
