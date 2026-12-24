import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, turn, turns } from './component-hooks.mjs';
import { buttonLabeled, textsIn } from './component-tree.mjs';
import { ask, challenge, persistent } from './login-hook-drivers.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { drawModal, integrationFlow, mounts } from './steam-auth-modal.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * A Steam code step must not tell the person to leave the code box empty and leave Confirm enabled
 * when submitting an empty code is refused instead of starting phone approval.
 */

const LEAVE_EMPTY_HINT = 'modals.steamAuth.twoFactor.leaveEmptyHint';
const CONFIRM_LABEL = 'modals.steamAuth.actions.confirm';

const openManagerCodeStep = async () => {
  const flow = integrationFlow(() => {
    if (flow.requests.length === 1) {
      return Promise.resolve(reply(200, { requiresTwoFactor: true, attemptId: 'attempt-1' }));
    }
    return new Promise(() => undefined);
  });
  let view = flow.view();
  view.actions.setUsername('user');
  view.actions.setPassword('password');
  view = flow.view();
  await view.actions.handleAuthenticate();
  await turn();
  return {
    view: flow.view,
    acceptedEmpty: () =>
      flow.requests.length === 2 &&
      flow.requests[1].body.allowMobileConfirmation === true &&
      !flow.view().state.error,
    close: flow.unmount
  };
};

const openPrefillCodeStep = async () => {
  const flow = await persistent(new MemoryStorage(), 'Steam');
  const page = await flow.sessionDriver('Steam');
  flow.startReply = async () => ask('code-1', '2fa');
  void page.logIn();
  await turns(3);
  return {
    view: page.render,
    acceptedEmpty: () =>
      !page.render().state.error && page.render().state.waitingForMobileConfirmation,
    close: flow.close
  };
};

const openPersistentCodeStep = async () => {
  const flow = await persistent(new MemoryStorage(), 'Steam');
  const component = createComponent();
  flow.reply = { ...challenge('code-1', '2fa'), sessionId: 'session' };
  await flow.start();
  const steam = await flow.steamHook();
  const view = () => component.render(() => steam.usePersistentSteamAuth());
  return {
    view,
    acceptedEmpty: () => !view().state.error && view().state.waitingForMobileConfirmation,
    close: () => {
      component.unmount();
      flow.close();
    }
  };
};

const CODE_STEP_WINDOWS = {
  'src/components/features/management/steam/SteamLoginManager.tsx': openManagerCodeStep,
  'src/components/initialization/steps/SteamPicsAuthStep.tsx': openManagerCodeStep,
  'src/components/features/prefill/PrefillPanel.tsx': openPrefillCodeStep,
  'src/components/features/management/schedules/scheduled-prefill/login/SteamPersistentLogin.tsx':
    openPersistentCodeStep
};

test('every Steam code step only shows the leave-empty hint and enables Confirm when an empty code starts phone approval', async () => {
  assert.ok(mounts.length > 0, 'no SteamAuthModal mount was found');
  const broken = [];
  for (const mount of mounts) {
    const where = `${mount.file}:${mount.line}`;
    const open = CODE_STEP_WINDOWS[mount.file];
    if (open === undefined) {
      broken.push(`${where}: unknown SteamAuthModal mount`);
      continue;
    }
    const handle = await open();
    try {
      const current = handle.view();
      assert.equal(current.state.needsTwoFactor, true, `${where}: did not reach the 2FA code step`);
      const drawn = drawModal(mount, current.state, current.actions);
      const root = drawn.elements[0];
      const showsHint = textsIn(root).some((text) => text.includes(LEAVE_EMPTY_HINT));
      const confirm = buttonLabeled(root, CONFIRM_LABEL);
      const confirmEnabled = confirm !== undefined && !confirm.props.disabled;
      if (showsHint || confirmEnabled) {
        void current.actions.handleAuthenticate();
        await turns(2);
        if (!handle.acceptedEmpty()) {
          const after = handle.view().state;
          broken.push(
            `${where}: showsHint=${showsHint}, confirmEnabled=${confirmEnabled}, ` +
              `error=${JSON.stringify(after.error)}, phoneWait=${after.waitingForMobileConfirmation}`
          );
        }
      }
    } finally {
      handle.close();
    }
  }
  assert.deepEqual(broken, [], broken.join('\n'));
});
