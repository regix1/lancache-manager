import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { ask, deferred, persistent } from './login-hook-drivers.mjs';
import { compileToUrl, englishI18n, MemoryStorage, moduleUrl } from './transpile-module.mjs';

const errorUrl = await compileToUrl('../src/utils/error.ts', {
  '@/i18n': englishI18n,
  '../services/apiError': moduleUrl(
    'export class ApiError extends Error { constructor(status, body) { super(body?.error); this.status = status; this.body = body; } }'
  )
});

const requestCanceled = () => {
  const error = new Error('Request canceled');
  error.name = 'AbortError';
  return error;
};

const CANCEL_STAGE_KEY = 'common.notifications.warnings.signInCanceled';

const runCase = async ({ actor, step, order }) => {
  const flow = await persistent(new MemoryStorage(), 'Steam', false, errorUrl);
  try {
    const isPage = actor === 'page';
    const target = isPage ? await flow.sessionDriver('Steam', 'page') : flow;
    const key = isPage ? 'Steam:page' : 'Steam';
    const sessionId = isPage ? 'page' : 'session';
    const loginAttempt = isPage ? 8 : 7;

    const pushCanceled = () => {
      const loginEnding = {
        status: 'canceled',
        loginAttempt,
        stageKey: CANCEL_STAGE_KEY
      };
      if (isPage) {
        target.session({ authState: 'NotAuthenticated', loginAttempt, loginEnding });
      } else {
        flow.handlers.get('session:Steam')?.({
          id: sessionId,
          authState: 'NotAuthenticated',
          loginAttempt,
          loginEnding
        });
      }
    };

    const gate = deferred();
    let errorAfterAbort = null;
    let loadingAfterAbort = false;
    let deadlineAfterAbort = null;
    let hasChallengeAfterAbort = false;
    const captureAfterAbort = () => {
      const state = target.render().state;
      const entry = flow.store.getPersistentLoginState(key);
      errorAfterAbort = state.error;
      loadingAfterAbort = state.loading;
      deadlineAfterAbort = entry.loginDeadline;
      hasChallengeAfterAbort = state.hasChallenge;
    };

    if (step === 'start') {
      if (!isPage) flow.store.setPersistentLoginStartSessionId('Steam', sessionId);
      flow.startReply = () => gate.promise;
      const run = target.render().actions.start();
      await turns(2);
      if (order === 'push-first') {
        pushCanceled();
        await turns(2);
        gate.reject(requestCanceled());
        await run;
        await turns(2);
        captureAfterAbort();
      } else {
        gate.reject(requestCanceled());
        await run;
        await turns(2);
        captureAfterAbort();
        pushCanceled();
      }
    } else if (step === 'submit') {
      flow.startReply = async () => ask('code-1', '2fa', { sessionId, attempt: loginAttempt });
      if (!isPage) flow.store.setPersistentLoginStartSessionId('Steam', sessionId);
      await target.render().actions.start();
      target.render().actions.setTwoFactorCode('123456');
      flow.provide = () => gate.promise;
      const run = target.render().actions.handleAuthenticate();
      await turns(2);
      if (order === 'push-first') {
        pushCanceled();
        await turns(2);
        gate.reject(requestCanceled());
        await run;
        await turns(2);
        captureAfterAbort();
      } else {
        gate.reject(requestCanceled());
        await run;
        await turns(2);
        captureAfterAbort();
        pushCanceled();
      }
    } else {
      flow.startReply = async () => ask('user-1', 'username', { sessionId, attempt: loginAttempt });
      if (!isPage) flow.store.setPersistentLoginStartSessionId('Steam', sessionId);
      await target.render().actions.start();
      target.render().actions.setUsername('alice');
      target.render().actions.setPassword('secret');
      flow.provide = () => gate.promise;
      const run = target.render().actions.handleAuthenticate();
      await turns(2);
      if (order === 'push-first') {
        pushCanceled();
        await turns(2);
        gate.reject(requestCanceled());
        await run;
        await turns(2);
        captureAfterAbort();
      } else {
        gate.reject(requestCanceled());
        await run;
        await turns(2);
        captureAfterAbort();
        pushCanceled();
      }
    }

    await turns(2);
    const state = target.render().state;
    return {
      errorAfterAbort,
      loadingAfterAbort,
      deadlineAfterAbort,
      hasChallengeAfterAbort,
      finalError: state.error
    };
  } finally {
    flow.close();
  }
};

/**
 * When a sign-in is canceled on its run card (HTTP 499 / AbortError), the dialog must clear cleanly
 * with no error instead of showing "Request canceled" in red.
 */
test('sign-in canceled with AbortError ends with no error in every step, actor, and arrival order', async () => {
  const failures = [];
  for (const actor of ['container', 'page']) {
    for (const step of ['start', 'submit', 'handleAuthenticate']) {
      for (const order of ['abort-first', 'push-first']) {
        const result = await runCase({ actor, step, order });
        const expectedError = step !== 'start' && order === 'push-first' ? CANCEL_STAGE_KEY : null;
        if (result.errorAfterAbort !== expectedError) {
          failures.push(
            `${actor}/${step}/${order}: expected error=${JSON.stringify(expectedError)}, got ${JSON.stringify(result.errorAfterAbort)}`
          );
        }
        if (result.loadingAfterAbort) {
          failures.push(`${actor}/${step}/${order}: loading stayed true`);
        }
        if (
          step === 'start' &&
          (result.deadlineAfterAbort !== null || result.hasChallengeAfterAbort)
        ) {
          failures.push(
            `${actor}/${step}/${order}: start left deadline=${result.deadlineAfterAbort} hasChallenge=${result.hasChallengeAfterAbort}`
          );
        }
        if (result.finalError === 'Request canceled') {
          failures.push(`${actor}/${step}/${order}: final error remained "Request canceled"`);
        }
      }
    }
  }

  const control = await persistent(new MemoryStorage(), 'Steam', false, errorUrl);
  try {
    control.store.setPersistentLoginStartSessionId('Steam', 'session');
    control.startReply = async () => {
      throw new Error('Daemon rejected login');
    };
    await control.render().actions.start();
    assert.equal(control.render().state.error, 'Daemon rejected login');
  } finally {
    control.close();
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});
