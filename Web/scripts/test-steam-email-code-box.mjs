import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn } from './component-tree.mjs';
import { mount, setup, steamContext, useSteamAuthentication } from './integration-sign-in.mjs';
import { ask, challenge, deferred, persistent } from './login-hook-drivers.mjs';
import { settle } from './sign-in-ending.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { CODE_INPUT, drawModal, mounts } from './steam-auth-modal.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * The email code step of the Steam dialog, on each hook that draws it. Nothing can be sent while the code box is
 * empty, so an empty box is never reported as a failed sign-in. A sent code stays in its box until Steam answers, a
 * refused one leaves it, and one typed since it was sent stays.
 */

const VERIFY = 'modals.steamAuth.actions.verify';
const REFUSED = 'modals.steamAuth.errors.emailCodeRejected';

/** Management > Integrations, and the setup wizard, which draws the same hook. */
const openIntegration = async () => {
  setup();
  globalThis.hubConnected = true;
  globalThis.steamSignIn = steamContext({ saved: false });
  const shippedFetch = globalThis.fetch;
  const sent = [];
  let answer = null;
  globalThis.fetch = async (_url, options) => {
    const { attemptId, emailCode } = JSON.parse(options.body);
    if (emailCode === undefined) return reply(200, { requiresEmailCode: true, attemptId });
    sent.push(emailCode);
    answer = deferred();
    await answer.promise;
    return reply(400, { requiresEmailCode: true, stageKey: REFUSED, attemptId });
  };
  const view = await mount(() => useSteamAuthentication());
  view.read().actions.setUsername('user');
  view.read().actions.setPassword('password');
  view.render();
  await view.read().actions.handleAuthenticate();
  return {
    view: view.render,
    settle: () => settle(view),
    sent: () => sent,
    failures: () => globalThis.integrationTest.notifications ?? [],
    refuse: () => answer.resolve(),
    close: () => {
      view.unmount();
      globalThis.fetch = shippedFetch;
    }
  };
};

/** A daemon's sign-in: `prompt` hands the page the daemon's next ask. */
const daemonStep = (flow, view, prompt, next) => ({
  view,
  settle: () => turns(3),
  sent: () => flow.calls.filter(([call]) => call === 'submit').map(([, , , code]) => code),
  failures: () => [],
  refuse: () => prompt(next),
  close: flow.close
});

const openPrefillPage = async () => {
  const flow = await persistent(new MemoryStorage(), 'Steam');
  const page = await flow.sessionDriver('Steam');
  flow.startReply = async () => ask('email-1', 'steamguard');
  void page.logIn();
  await turns(3);
  return daemonStep(flow, page.render, page.prompt, ask('email-2', 'steamguard'));
};

const openContainer = async () => {
  const flow = await persistent(new MemoryStorage(), 'Steam');
  const component = createComponent();
  flow.reply = { ...challenge('email-1', 'steamguard'), sessionId: 'session' };
  await flow.start();
  const steam = await flow.steamHook();
  const step = daemonStep(
    flow,
    () => component.render(() => steam.usePersistentSteamAuth()),
    (next) => flow.handlers.get('challenge:Steam')({ sessionId: 'session', challenge: next }),
    challenge('email-2', 'steamguard')
  );
  return {
    ...step,
    close: () => {
      component.unmount();
      flow.close();
    }
  };
};

const OPENERS = {
  'src/components/features/management/steam/SteamLoginManager.tsx': openIntegration,
  'src/components/initialization/steps/SteamPicsAuthStep.tsx': openIntegration,
  'src/components/features/prefill/PrefillPanel.tsx': openPrefillPage,
  'src/components/features/management/schedules/scheduled-prefill/login/SteamPersistentLogin.tsx':
    openContainer
};

test('every Steam dialog has a case here', () => {
  assert.deepEqual(mounts.map(({ file }) => file).sort(), Object.keys(OPENERS).sort());
});

for (const window of mounts) {
  const open = async () => {
    const step = await OPENERS[window.file]();
    assert.equal(step.view().state.needsEmailCode, true, 'the email code step never opened');
    const drawn = () => {
      const { state, actions } = step.view();
      return drawModal(window, state, actions).elements[0];
    };
    return {
      ...step,
      verify: () => buttonLabeled(drawn(), VERIFY),
      box: () =>
        elementsIn(drawn(), {}).find(
          (element) => element.type === 'input' && element.props.placeholder === CODE_INPUT
        ),
      code: () => step.view().state.emailCode
    };
  };

  test(`${window.file}: an empty email code cannot be sent, and says no sign-in failed`, async () => {
    const step = await open();
    try {
      for (const typed of ['', '  ']) {
        step.box().props.onChange({ target: { value: typed } });
        await step.settle();
        assert.equal(step.verify().props.disabled, true, `Verify is lit with "${typed}" typed`);
        step.box().props.onKeyPress({ key: 'Enter' });
        await step.settle();
        assert.deepEqual(step.sent(), []);
        assert.deepEqual(step.failures(), []);
        assert.equal(step.view().state.error, null);
      }
      step.box().props.onChange({ target: { value: 'ABCDE' } });
      await step.settle();
      assert.equal(step.verify().props.disabled, false);
    } finally {
      step.close();
    }
  });

  test(`${window.file}: a refused email code leaves its box when Steam answers, not at the click`, async () => {
    for (const retyped of [null, 'NEWER']) {
      const step = await open();
      try {
        step.box().props.onChange({ target: { value: 'WRONG' } });
        await step.settle();
        step.verify().props.onClick();
        await step.settle();
        assert.deepEqual(step.sent(), ['WRONG']);
        assert.equal(step.code(), 'WRONG', 'the click emptied the box');
        if (retyped) step.box().props.onChange({ target: { value: retyped } });
        step.refuse();
        await step.settle();
        assert.equal(step.view().state.error, REFUSED);
        assert.equal(step.view().state.needsEmailCode, true);
        assert.equal(step.code(), retyped ?? '');
      } finally {
        step.close();
      }
    }
  });
}
