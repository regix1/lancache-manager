import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import React from 'react';
import { createComponent, hookStore, turn } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import {
  challenge,
  codeDuringPhoneWait,
  guest,
  persistent,
  useGuest
} from './login-hook-drivers.mjs';
import {
  attributesOf,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';
import { make, MemoryStorage } from './transpile-module.mjs';

/**
 * Every Steam sign-in window offers a Steam Guard code while it waits for the phone approval, and
 * the phone approval keeps waiting meanwhile. A window of the manager's own sign-in can always take
 * a code. A prefill window can take one only while the daemon has asked for it during the phone
 * wait (a `2fa` challenge with `duringPhoneApproval`); without that ask it stays phone-only, which
 * is what an older daemon gets.
 */

const MODAL = 'src/components/modals/auth/SteamAuthModal.tsx';
const CODE_BUTTON = 'modals.steamAuth.actions.enterCodeManually';
const CODE_INPUT = 'modals.steamAuth.placeholders.guardCode';
const noop = () => undefined;

/** Every `<SteamAuthModal>` in the shipped web sources, with the file it is in and its literal props. */
const mounts = sourceFiles()
  .filter(({ file }) => file.endsWith('.tsx'))
  .flatMap(({ file, text }) => {
    // The line of each `<SteamAuthModal`, in the order the parser meets them.
    const lines = [...text.matchAll(/<SteamAuthModal\b/g)].map(
      (match) => text.slice(0, match.index).split('\n').length
    );
    return attributesOf(parseSource(file, text), 'SteamAuthModal').map((props, index) => ({
      file: normalizePath(path.relative(repository, file)).replace(/^Web\//, ''),
      line: lines[index],
      props: Object.fromEntries(
        Object.entries(props).map(([name, value]) => [
          name,
          value === null ? true : value.replace(/^\{(.*)\}$/s, '$1')
        ])
      )
    }));
  });

/**
 * Draws the modal as `mount` draws it, with `state` and `actions`, and says what it offers; `elements` is
 * every element it drew, so a test can press its controls.
 */
const drawModal = (mount, state, actions) => {
  const store = hookStore();
  const Modal = make(
    MODAL,
    'SteamAuthModal',
    withStubs(MODAL, {
      // The modal calls some hooks through `React.`, so those come from the same store.
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: noop, off: noop })
    })
  );
  const elements = elementsIn(
    store.draw(() =>
      Modal({
        opened: true,
        onClose: noop,
        state,
        actions,
        isPrefillMode: mount.props.isPrefillMode === 'true',
        dismissBehavior: mount.props.dismissBehavior?.replace(/^"(.*)"$/, '$1'),
        disableAutoLogoutClose: mount.props.disableAutoLogoutClose === true,
        onCancelLogin: noop
      })
    ),
    // FormField hands its input the field props through a render-prop child.
    {}
  );
  store.unmount();
  return {
    elements,
    phoneWait: state.waitingForMobileConfirmation === true,
    code: elements.some(
      (element) =>
        element.props.children === CODE_BUTTON ||
        (element.type === 'input' && element.props.placeholder === CODE_INPUT)
    )
  };
};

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

/** The prefill window (`usePrefillSteamAuth`) after the phone wait starts, then after the daemon asks for a code. */
const prefillWindow = async (mount) => {
  const flow = guest(useGuest, 'steam');
  try {
    const waiting = (await flow.start()).state;
    const phoneOnly = drawModal(mount, waiting, flow.render().actions);
    await flow.socket.handlers.get('CredentialChallenge')({
      sessionId: 'session',
      challenge: codeDuringPhoneWait()
    });
    await turn();
    const asked = flow.render();
    return { phoneOnly, offeredWhenAsked: drawModal(mount, asked.state, asked.actions) };
  } finally {
    flow.unmount();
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

const LOGIN_FLOW = 'src/hooks/useSteamLoginFlow.ts';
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

/**
 * The manager's own sign-in (`useSteamLoginFlow`) on a hook store. Every request it sends is held, and
 * the server's cancel of a sign-in is recorded.
 */
const integrationFlow = () => {
  const store = hookStore();
  const requests = [];
  const cancels = [];
  const fetch = (url, options) =>
    new Promise((_resolve, reject) => {
      requests.push({ url, body: JSON.parse(options.body) });
      options.signal?.addEventListener('abort', () =>
        reject(Object.assign(new Error('aborted'), { name: 'AbortError' }))
      );
    });
  const useFlow = make(
    LOGIN_FLOW,
    'useSteamLoginFlow',
    withStubs(LOGIN_FLOW, {
      ...store.hooks,
      useTranslation: () => ({ t: (key) => key }),
      useNotifications: () => ({ addNotification: noop }),
      useSignInEndingWait: noop,
      ApiService: {
        getFetchOptions: () => ({}),
        getJsonFetchOptions: (body, options) => ({ ...options, body: JSON.stringify(body) }),
        handleResponse: async (response) => response.json(),
        cancelSteamLogin: async (attemptId) => {
          cancels.push(attemptId);
        }
      },
      getErrorMessage: (error) => error.message,
      createUuid: () => 'attempt-1',
      getIntegrationReasonKey: (reason) => reason,
      STEAM_DEVICE_CONFIRMATION_TIMEOUT_MS: 120000,
      // The request's own two-minute timer is not what this test waits on.
      setTimeout: () => 0,
      clearTimeout: noop,
      fetch
    })
  );
  const integration = {
    identity: 'admin',
    access: { canSignIn: true },
    refresh: async () => undefined
  };
  const view = () => store.draw(() => useFlow({ loginUrl: '/api/steam-auth/login', integration }));
  return { view, requests, cancels, unmount: store.unmount };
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
      const flow = guest(useGuest, 'steam');
      try {
        await flow.start();
        await flow.socket.handlers.get('CredentialChallenge')({
          sessionId: 'session',
          challenge: codeDuringPhoneWait()
        });
        await turn();
        let view = flow.render();
        let drawn = await openCodeBox(
          mount,
          drawModal(mount, view.state, view.actions),
          flow.render
        );
        const box = codeInput(drawn);
        if (box === undefined) {
          broken.push(`${where}: no code box was drawn after the daemon asked for a code`);
          continue;
        }
        box.props.onChange({ target: { value: 'abcde' } });
        const askedAgain = codeDuringPhoneWait('code-again');
        if (order === ASKED_BY_THE_WAIT) flow.wait(askedAgain);
        view = flow.render();
        drawn = drawModal(mount, view.state, view.actions);
        codeInput(drawn).props.onKeyPress({ key: 'Enter' });
        await turn();
        await turn();
        if (order === ASKED_BY_A_PUSH) {
          await flow.socket.handlers.get('CredentialChallenge')({
            sessionId: 'session',
            challenge: askedAgain
          });
          await turn();
        }

        view = flow.render();
        drawn = drawModal(mount, view.state, view.actions);
        const sent = flow.calls.some(
          ([name, , , credential]) => name === 'ProvideCredentialAsync' && credential === 'ABCDE'
        );
        // The exact sentence is not asserted: only that one is shown.
        if (!sent || codeInput(drawn) === undefined || !view.state.error) {
          broken.push(
            `${where}: code sent ${sent}, the code box is ${codeInput(drawn) ? 'open' : 'gone'} ` +
              `(phone wait ${drawn.phoneWait ? 'shown' : 'not shown'}), error ${JSON.stringify(view.state.error)}`
          );
        }
      } finally {
        flow.unmount();
      }
    }
  }
  assert.deepEqual(
    broken,
    [],
    'a code asked for again after one was sent keeps the code box open and says the code did not work'
  );
});
