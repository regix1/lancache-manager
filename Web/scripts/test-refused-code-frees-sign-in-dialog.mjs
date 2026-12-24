import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import {
  ask,
  challenge,
  CODE_STEPS,
  deferred,
  openTabOn,
  sendCode
} from './login-hook-drivers.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * When the daemon refuses an app code without a phone approval, an email code, or an Epic code, it
 * asks for the same stage again with a new challenge id. Both the Prefill page and Scheduled Prefill
 * must end the busy state, show a reason, empty the submitted code box, and allow the next code to
 * go out, whether the new ask lands before or after the submit reply.
 */

const BOX_FIELDS = {
  '2fa': 'twoFactorCode',
  steamguard: 'emailCode',
  'authorization-url': 'authorizationCode'
};

const openSignIn = async (t, scope, type) => {
  const service = CODE_STEPS[type][0];
  const flow = await openTabOn(t, new MemoryStorage(), service);
  const extra = type === 'authorization-url' ? { authUrl: 'https://epic.example/auth' } : {};
  if (scope === 'page') {
    const page = await flow.sessionDriver(service);
    flow.startReply = async () => ask('first', type, extra);
    void page.logIn();
    await turns(3);
    return { flow, signIn: page };
  }
  flow.reply = { ...challenge('first', type), sessionId: 'session', ...extra };
  await flow.start();
  return {
    flow,
    signIn: {
      render: flow.render,
      sent: (request) => flow.calls.filter(([call, key]) => call === request && key === service),
      prompt: (next) =>
        flow.handlers.get(`challenge:${service}`)({ sessionId: 'session', challenge: next })
    }
  };
};

test('a refused email, app or Epic code ends busy, shows a reason, empties the box and lets the next code send', async (t) => {
  const broken = [];
  for (const scope of ['page', 'container']) {
    for (const type of Object.keys(CODE_STEPS)) {
      for (const order of ['ask-before-reply', 'ask-after-reply']) {
        const where = `${scope} ${type} (${order})`;
        const { flow, signIn } = await openSignIn(t, scope, type);
        try {
          const send = deferred();
          flow.provide = () => send.promise;
          const submitting = sendCode(signIn, type);
          await turns(1);
          const second =
            scope === 'page'
              ? ask('second', type)
              : { ...challenge('second', type), sessionId: 'session' };
          if (order === 'ask-before-reply') {
            signIn.prompt(second);
            await turns(2);
            send.resolve();
          } else {
            send.resolve();
            await turns(2);
            signIn.prompt(second);
          }
          await turns(3);

          const beforeNext = signIn.render().state;
          const boxField = BOX_FIELDS[type];
          const setter = CODE_STEPS[type][1];
          signIn.render().actions[setter]('67890');
          const nextSend = deferred();
          flow.provide = () => nextSend.promise;
          void signIn.render().actions.handleAuthenticate();
          await turns(2);
          const nextSent = signIn.sent('submit').some(([, , , code]) => code === '67890');
          nextSend.resolve();

          if (beforeNext.loading || !beforeNext.error || beforeNext[boxField] !== '' || !nextSent) {
            broken.push(
              `${where}: loading=${beforeNext.loading}, error=${JSON.stringify(beforeNext.error)}, ` +
                `${boxField}=${JSON.stringify(beforeNext[boxField])}, nextSent=${nextSent}`
            );
          }
          // Release any pending wait so the test exits promptly when the defect keeps the step open.
          flow.close();
          await submitting;
        } finally {
          flow.close();
        }
      }
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
