import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, setup, steamContext, useSteamAuthentication } from './integration-sign-in.mjs';
import { settle } from './sign-in-ending.mjs';
import { CODE_BUTTON, CODE_INPUT, drawModal, mounts } from './steam-auth-modal.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The manager's own Steam sign-in with an account whose codes come by email. The person opens the
 * code box while the phone wait shows, and Steam then asks for the emailed code. However the page
 * learns of that ask, the email step takes the code and Verify sends it.
 */

const ATTEMPT = 'attempt-1';
const EMAIL_CODE = 'EMAIL';
const CONFIRM = 'modals.steamAuth.actions.confirm';
const VERIFY = 'modals.steamAuth.actions.verify';
const window = mounts.find(({ file }) => file.endsWith('SteamLoginManager.tsx'));

const json = (body, status = 200) =>
  new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' }
  });

/** The sign-in window past the password, waiting for the phone approval. */
const openPhoneWait = async (codeAnswer) => {
  setup();
  globalThis.hubConnected = true;
  globalThis.steamSignIn = steamContext({ saved: false });
  const server = { posts: [], pendingPrompt: undefined };
  const shippedFetch = globalThis.fetch;
  globalThis.fetch = async (url, options) => {
    if (url.startsWith('/api/steam-auth/status'))
      return json({ attemptId: ATTEMPT, canCancel: true, pendingPrompt: server.pendingPrompt });
    const body = JSON.parse(options.body);
    server.posts.push(body);
    if (body.twoFactorCode && codeAnswer) return codeAnswer();
    return new Promise((_resolve, reject) => {
      options.signal.addEventListener('abort', () => reject(options.signal.reason));
    });
  };
  const view = await mount(() => useSteamAuthentication());
  const drawn = () => {
    const { state, actions } = view.render();
    return drawModal(window, state, actions).elements;
  };
  const button = (label) => drawn().find((element) => element.props.children === label);
  const press = async (label) => {
    const found = button(label);
    assert.ok(found, `the window draws no ${label}`);
    found.props.onClick();
    await settle(view);
  };
  const type = async (value) => {
    drawn()
      .find((element) => element.type === 'input' && element.props.placeholder === CODE_INPUT)
      .props.onChange({ target: { value } });
    await settle(view);
  };
  view.read().actions.setUsername('user');
  view.read().actions.setPassword('password');
  view.render();
  void view.read().actions.handleAuthenticate();
  await settle(view);
  assert.ok(view.render().state.waitingForMobileConfirmation, 'the phone wait never started');
  return {
    server,
    view,
    button,
    press,
    type,
    close: () => {
      view.unmount();
      globalThis.fetch = shippedFetch;
    }
  };
};

/** Steam asks for the emailed code, and the server announces it. */
const steamAsks = async (page) => {
  page.server.pendingPrompt = 'email';
  globalThis.hubEmit('IntegrationLoginEnded', { attemptId: ATTEMPT });
  await settle(page.view);
};

/** The person opens the code box and sends the code of an authenticator app. */
const sendAppCode = async (page) => {
  await page.press(CODE_BUTTON);
  await page.type('GUARD');
  await page.press(CONFIRM);
};

const emailAsk = { attemptId: ATTEMPT, requiresEmailCode: true };
const cases = [
  ...ordersOf(['the code box opens', 'Steam asks']).map((order) => ({
    name: `the page reads the ask, ${order.join(' then ')}`,
    drive: async (page) => {
      for (const step of order) {
        if (step === 'Steam asks') await steamAsks(page);
        else await page.press(CODE_BUTTON);
      }
    }
  })),
  {
    name: 'the answer to the code box asks for the emailed code',
    codeAnswer: () => json(emailAsk),
    drive: sendAppCode
  },
  {
    name: 'the refusal of the code box asks for the emailed code',
    codeAnswer: () =>
      json({ ...emailAsk, stageKey: 'modals.steamAuth.errors.authenticationFailed' }, 400),
    drive: sendAppCode
  }
];

test('an emailed Steam code can be sent after the code box was opened first', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const stuck = [];
  for (const { name, codeAnswer, drive } of cases) {
    const page = await openPhoneWait(codeAnswer);
    try {
      await drive(page);
      assert.ok(page.view.render().state.needsEmailCode, `${name}: the email step never opened`);
      await page.type(EMAIL_CODE);
      const { disabled } = page.button(VERIFY).props;
      if (!disabled) await page.press(VERIFY);
      const sent = page.server.posts.some(({ emailCode }) => emailCode === EMAIL_CODE);
      if (disabled || !sent)
        stuck.push(`${name}: Verify is ${disabled ? 'disabled' : 'enabled'}, code sent ${sent}`);
    } finally {
      page.close();
    }
  }
  assert.deepEqual(stuck, [], `the emailed code cannot be sent:\n${stuck.join('\n')}`);
});
