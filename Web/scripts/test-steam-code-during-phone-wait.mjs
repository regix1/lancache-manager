import assert from 'node:assert/strict';
import test from 'node:test';
import { createComponent, turn, turns } from './component-hooks.mjs';
import { ask, challenge, codeDuringPhoneWait, persistent } from './login-hook-drivers.mjs';
import {
  CODE_BUTTON,
  CODE_INPUT,
  drawModal,
  integrationFlow,
  mounts
} from './steam-auth-modal.mjs';
import { MemoryStorage } from './transpile-module.mjs';

/**
 * Every Steam sign-in window offers a Steam Guard code while it waits for the phone approval, and
 * the phone approval keeps waiting meanwhile. A window of the manager's own sign-in can always take
 * a code. A prefill window can take one only while the daemon has asked for it during the phone
 * wait (a `2fa` challenge with `duringPhoneApproval`); without that ask it stays phone-only, which
 * is what an older daemon gets.
 */

const noop = () => undefined;

/** The manager's own sign-in waiting for the phone approval, as its hook leaves it. */
const integrationWindow = (mount) => {
  const state = {
    loading: true,
    needsTwoFactor: false,
    needsEmailCode: false,
    waitingForMobileConfirmation: true,
    useManualCode: false,
    username: 'user',
    password: 'password',
    twoFactorCode: '',
    emailCode: '',
    canAuthenticate: true
  };
  const actions = new Proxy({}, { get: () => noop });
  return { offeredWhenAsked: drawModal(mount, state, actions) };
};

/** The Prefill page window (`usePersistentSteamAuth` on a page key) across phone wait and code ask. */
const prefillWindow = async (mount) => {
  const flow = await persistent(new MemoryStorage(), 'Steam');
  try {
    const page = await flow.sessionDriver('Steam');
    flow.startReply = async () => ask('first', 'device-confirmation');
    void page.logIn();
    await turns(2);
    const waiting = page.render();
    const phoneOnly = drawModal(mount, waiting.state, waiting.actions);
    page.prompt(ask('code', '2fa', { duringPhoneApproval: true }));
    await turn();
    const asked = page.render();
    return { phoneOnly, offeredWhenAsked: drawModal(mount, asked.state, asked.actions) };
  } finally {
    flow.close();
  }
};

/** The persistent-container window (`usePersistentSteamAuth`), the same two steps. */
const persistentWindow = async (mount) => {
  const flow = await persistent(new MemoryStorage(), 'Steam');
  const component = createComponent();
  try {
    flow.reply = { ...challenge('first', 'device-confirmation'), sessionId: 'session' };
    await flow.start();
    const steam = await flow.steamHook();
    const read = () => component.render(() => steam.usePersistentSteamAuth());
    const waiting = read();
    const phoneOnly = drawModal(mount, waiting.state, waiting.actions);
    flow.handlers.get('challenge:Steam')({
      sessionId: 'session',
      challenge: { ...codeDuringPhoneWait(), sessionId: 'session' }
    });
    await turn();
    const asked = read();
    return { phoneOnly, offeredWhenAsked: drawModal(mount, asked.state, asked.actions) };
  } finally {
    component.unmount();
    flow.close();
  }
};

/** Which hook draws each window, by the file it is mounted in. */
const WINDOWS = {
  'src/components/features/management/steam/SteamLoginManager.tsx': integrationWindow,
  'src/components/initialization/steps/SteamPicsAuthStep.tsx': integrationWindow,
  'src/components/features/prefill/PrefillPanel.tsx': prefillWindow,
  'src/components/features/management/schedules/scheduled-prefill/login/SteamPersistentLogin.tsx':
    persistentWindow
};

test('every Steam sign-in window offers a code while the phone approval keeps waiting', async () => {
  assert.ok(mounts.length > 0, 'no SteamAuthModal mount was found');
  const broken = [];
  for (const mount of mounts) {
    const where = `${mount.file}:${mount.line}`;
    const window = WINDOWS[mount.file];
    if (window === undefined) {
      broken.push(`${where}: a Steam sign-in window this test does not know how to drive`);
      continue;
    }
    const { phoneOnly, offeredWhenAsked } = await window(mount);
    if (!offeredWhenAsked.phoneWait || !offeredWhenAsked.code) {
      broken.push(
        `${where}: when a code can be taken, the phone wait is ${offeredWhenAsked.phoneWait ? 'shown' : 'gone'} ` +
          `and a code is ${offeredWhenAsked.code ? 'offered' : 'not offered'}`
      );
    }
    if (phoneOnly !== undefined && (!phoneOnly.phoneWait || phoneOnly.code)) {
      broken.push(
        `${where}: before the daemon asks for a code, the phone wait is ${phoneOnly.phoneWait ? 'shown' : 'gone'} ` +
          `and a code is ${phoneOnly.code ? 'offered' : 'not offered'}`
      );
    }
  }
  assert.deepEqual(broken, [], 'every Steam sign-in window offers a code during the phone wait');
});

const CONFIRM = 'modals.steamAuth.actions.confirm';

/** The drawn code box, or undefined when the window shows none. */
const codeInput = (drawn) =>
  drawn.elements.find(
    (element) => element.type === 'input' && element.props.placeholder === CODE_INPUT
  );

/** Presses the code button when the window offers one, so the code box opens, and draws the window again. */
const openCodeBox = async (mount, drawn, view) => {
  const button = drawn.elements.find((element) => element.props.children === CODE_BUTTON);
  if (button === undefined) return drawn;
  button.props.onClick();
  await turn();
  const next = view();
  return drawModal(mount, next.state, next.actions);
};

const INTEGRATION_FILES = Object.entries(WINDOWS)
  .filter(([, window]) => window === integrationWindow)
  .map(([file]) => file);

test('a code typed on the manager sign-in window is sent while the phone approval keeps waiting', async () => {
  const integrationMounts = mounts.filter((mount) => INTEGRATION_FILES.includes(mount.file));
  assert.ok(integrationMounts.length > 0, 'no manager sign-in window was found');
  const seen = [];
  for (const mount of integrationMounts) {
    const flow = integrationFlow();
    try {
      flow.view();
      let view = flow.view();
      view.actions.setUsername('user');
      view.actions.setPassword('password');
      view = flow.view();
      void view.actions.handleAuthenticate();
      await turn();
      view = flow.view();
      assert.ok(
        view.state.waitingForMobileConfirmation,
        'the sign-in never reached the phone wait'
      );

      let drawn = await openCodeBox(mount, drawModal(mount, view.state, view.actions), flow.view);
      const box = codeInput(drawn);
      assert.ok(box, `${mount.file}:${mount.line}: no code box was drawn during the phone wait`);
      box.props.onChange({ target: { value: 'abcde' } });
      view = flow.view();
      drawn = drawModal(mount, view.state, view.actions);
      const status = drawn.elements.find((element) => element.type?.name === 'LoginAttemptStatus');
      const confirm = drawn.elements.find((element) => element.props.children === CONFIRM);
      codeInput(drawn).props.onKeyPress({ key: 'Enter' });
      await turn();
      await turn();

      seen.push({
        window: `${mount.file}:${mount.line}`,
        serverToldToEndThePhoneWait: flow.cancels.length > 0,
        codeBoxDrawnBusy: status?.props.busy === true || confirm?.props.disabled === true,
        codeSent: flow.requests.some((request) => request.body.twoFactorCode === 'ABCDE')
      });
    } finally {
      flow.unmount();
    }
  }
  assert.deepEqual(
    seen,
    integrationMounts.map((mount) => ({
      window: `${mount.file}:${mount.line}`,
      serverToldToEndThePhoneWait: false,
      codeBoxDrawnBusy: false,
      codeSent: true
    })),
    'a code typed during the phone wait is sent into it, with the wait still running and the code box not busy'
  );
});

const LEAVE_EMPTY_HINT = 'modals.steamAuth.twoFactor.leaveEmptyHint';

test('a daemon that asks for a code without a phone approval gets one, and no window says to leave it empty', async () => {
  const daemonMounts = mounts.filter((mount) => !INTEGRATION_FILES.includes(mount.file));
  assert.equal(daemonMounts.length, 2, 'the two daemon sign-in windows were not found');
  const flow = await persistent(new MemoryStorage(), 'Steam');
  try {
    const page = await flow.sessionDriver('Steam');
    flow.startReply = async () => ask('first', '2fa');
    void page.logIn();
    await turns(2);
    for (const typed of ['', 'ABCDE']) {
      page.render().actions.setTwoFactorCode(typed);
      const { state, actions } = page.render();
      for (const mount of daemonMounts) {
        const { elements } = drawModal(mount, state, actions);
        const confirm = elements.find((element) => element.props.children === CONFIRM);
        assert.equal(confirm.props.disabled, typed === '', `${mount.file}: code "${typed}"`);
        assert.equal(
          elements.some((element) => [element.props.children].flat().includes(LEAVE_EMPTY_HINT)),
          false,
          `${mount.file}: the window says to leave the code empty`
        );
      }
    }
  } finally {
    flow.close();
  }
});

const PREFILL_FILE = 'src/components/features/prefill/PrefillPanel.tsx';
const ASKED_BY_THE_WAIT = 'the daemon asks again in its answer to the wait after the code';
const ASKED_BY_A_PUSH = 'the daemon asks again in a push after the code was taken';

test('a daemon that asks for a code again after one was sent keeps the code box open with an error', async () => {
  const prefillMounts = mounts.filter((mount) => mount.file === PREFILL_FILE);
  assert.ok(prefillMounts.length > 0, 'no prefill sign-in window was found');
  const broken = [];
  for (const mount of prefillMounts) {
    for (const order of [ASKED_BY_THE_WAIT, ASKED_BY_A_PUSH]) {
      const where = `${mount.file}:${mount.line} (${order})`;
      const flow = await persistent(new MemoryStorage(), 'Steam');
      try {
        const page = await flow.sessionDriver('Steam');
        flow.startReply = async () => ask('first', 'device-confirmation');
        void page.logIn();
        await turns(2);
        page.prompt(ask('code-1', '2fa', { duringPhoneApproval: true }));
        await turn();
        let view = page.render();
        let drawn = await openCodeBox(
          mount,
          drawModal(mount, view.state, view.actions),
          page.render
        );
        const box = codeInput(drawn);
        if (box === undefined) {
          broken.push(`${where}: no code box was drawn after the daemon asked for a code`);
          continue;
        }
        box.props.onChange({ target: { value: 'abcde' } });
        const askedAgain = ask('code-again', '2fa', { duringPhoneApproval: true });
        view = page.render();
        drawn = drawModal(mount, view.state, view.actions);
        codeInput(drawn).props.onKeyPress({ key: 'Enter' });
        await turns(2);
        if (order === ASKED_BY_THE_WAIT) {
          flow.poll = async () => askedAgain;
          await page.read();
        } else {
          page.prompt(askedAgain);
        }
        await turns(2);

        view = page.render();
        drawn = drawModal(mount, view.state, view.actions);
        const sent = page.sent('submit').some(([, , , credential]) => credential === 'ABCDE');
        // The exact sentence is not asserted: only that one is shown.
        if (!sent || codeInput(drawn) === undefined || !view.state.error) {
          broken.push(
            `${where}: code sent ${sent}, the code box is ${codeInput(drawn) ? 'open' : 'gone'} ` +
              `(phone wait ${drawn.phoneWait ? 'shown' : 'not shown'}), error ${JSON.stringify(view.state.error)}`
          );
        }
      } finally {
        flow.close();
      }
    }
  }
  assert.deepEqual(
    broken,
    [],
    'a code asked for again after one was sent keeps the code box open and says the code did not work'
  );
});
