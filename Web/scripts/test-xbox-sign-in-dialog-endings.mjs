import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, heldPage, hookStore } from './component-hooks.mjs';
import {
  buttonLabeled,
  elementsIn,
  featureTree,
  inert,
  textsIn,
  withStubs
} from './component-tree.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

/**
 * The Xbox sign-in dialog of Management > Integrations, drawn by its shipped host
 * (`XboxDaemonStatus`), hook (`useXboxMappingAuth`) and dialog (`XboxAuthModal`). The person signs
 * in, the device code shows with the time left on it, and the sign-in then ends. A dialog that
 * closes keeps drawing the step it showed while it fades out, and a sign-in that failed stops
 * counting down the time left on its code.
 */

const HOST = 'src/components/features/management/xbox/XboxDaemonStatus.tsx';
const HOOK = 'src/hooks/useXboxMappingAuth.ts';
const DIALOG = 'src/components/modals/auth/XboxAuthModal.tsx';
const STATUS_STRIP = 'src/components/modals/auth/LoginAttemptStatus.tsx';
const COUNTDOWN = 'src/components/modals/auth/PersistentLoginCountdown.tsx';
const HELD_VALUE = 'src/hooks/useHeldValue.ts';

const CODE_STEP = 'modals.xboxAuth.enterCodeTitle';
const SIGN_IN_STEP = 'modals.xboxAuth.signInTitle';
const TIME_LEFT = 'prefill.persistent.loginTimeRemaining';
const ATTEMPT = 'attempt-1';
const CODE_LIFETIME_MS = 15 * 60_000;

const t = (key) => key;
const { cancelAuthModalLogin } = await import(
  await compileToUrl('../src/components/modals/auth/authModalCancel.ts')
);

/**
 * Mounts the Xbox card with its sign-in dialog over a server that answers at once. `view()` draws
 * the page once and says what the dialog shows: whether it is open, the step headings it draws, the
 * time left on the code, and the failure it shows.
 */
const mountSignIn = async () => {
  const host = hookStore();
  const dialog = hookStore();
  const hub = eventHub();
  const server = {
    status: {
      isAuthenticated: false,
      canManage: true,
      canSignIn: true,
      canCancel: false,
      loginInProgress: false,
      attemptId: null,
      ownershipReason: null
    },
    endings: {},
    cancels: []
  };
  const api = {
    getXboxMappingAuthStatus: async (attemptId) => ({
      ...server.status,
      loginEnding: server.endings[attemptId] ?? null
    }),
    startXboxMappingLogin: async (_signal, request) => {
      server.status = {
        ...server.status,
        canSignIn: false,
        canCancel: true,
        loginInProgress: true,
        attemptId: request.attemptId
      };
      return {
        attemptId: request.attemptId,
        userCode: 'ABCD-EFGH',
        verificationUri: 'https://microsoft.com/link',
        expiresAtUtc: new Date(Date.now() + CODE_LIFETIME_MS).toISOString()
      };
    },
    cancelXboxMappingLogin: async (attemptId) => {
      server.cancels.push(attemptId);
    },
    logoutXboxMapping: async () => undefined
  };
  const getIntegrationReasonKey = (reason) => `errors.integration.${reason}`;
  const errorHandler = { notifyError: () => undefined };
  const useXboxMappingAuth = make(
    HOOK,
    'useXboxMappingAuth',
    withStubs(HOOK, {
      ...host.hooks,
      useTranslation: () => ({ t }),
      useSignalR: () => hub,
      ApiService: api,
      // One handler for every draw, as the app's context hands out, so the hook's reads keep their identity.
      useErrorHandler: () => errorHandler,
      useReconnectRefetch: () => undefined,
      useAuth: () => ({
        authenticationEnabled: false,
        authMode: 'authenticated',
        accountId: 'account',
        sessionId: 'session',
        isLoading: false
      }),
      getErrorMessage: (error) => error.message,
      createUuid: () => ATTEMPT,
      getIntegrationReasonKey,
      useHeldValue: make(HELD_VALUE, 'useHeldValue', host.hooks)
    })
  );
  const Countdown = make(
    COUNTDOWN,
    'PersistentLoginCountdown',
    withStubs(COUNTDOWN, {
      // The file draws with the automatic JSX runtime, so it imports no React of its own.
      React,
      memo: (component) => component,
      useTranslation: () => ({ t }),
      useCountdownTimer: (iso) =>
        iso === null ? 0 : Math.round((Date.parse(iso) - Date.now()) / 1000),
      formatTimeRemaining: (seconds) => `${seconds}s`
    })
  );
  const stripStore = hookStore();
  const StatusStrip = make(
    STATUS_STRIP,
    'LoginAttemptStatus',
    withStubs(STATUS_STRIP, {
      React,
      ...stripStore.hooks,
      useReconnectRefetch: () => undefined,
      PersistentLoginCountdown: Countdown
    })
  );
  const Dialog = make(
    DIALOG,
    'XboxAuthModal',
    withStubs(DIALOG, {
      // The dialog calls its hooks through `React.`, so those come from its own store.
      React: { ...React, ...dialog.hooks },
      ...dialog.hooks,
      useTranslation: () => ({ t }),
      useCopyFeedback: () => [false, () => undefined],
      copyText: async () => true,
      cancelAuthModalLogin,
      getIntegrationReasonKey,
      LoginAttemptStatus: StatusStrip,
      useHeldValue: make(HELD_VALUE, 'useHeldValue', dialog.hooks)
    })
  );
  const { Root, draw } = await featureTree(HOST, 'XboxDaemonStatus', {
    React: { ...React, ...host.hooks },
    ...host.hooks,
    useTranslation: () => ({ t }),
    useSignalR: () => hub,
    useReconnectRefetch: () => undefined,
    ApiService: api,
    useXboxMappingAuth,
    useActiveExpiry: () => null,
    parseUtcDate: (value) => new Date(value),
    isTimeoutError: () => false,
    useHeldValue: make(HELD_VALUE, 'useHeldValue', host.hooks),
    getIntegrationReasonKey,
    DaemonStatusCard: inert('DaemonStatusCard'),
    XboxGameMappings: inert('XboxGameMappings'),
    XboxIcon: inert('XboxIcon'),
    XboxAuthModal: Dialog
  });

  const shown = [];
  const view = () => {
    const page = host.draw(() => draw(Root({ authMode: 'authenticated', mockMode: false })));
    const card = elementsIn(page).find((element) => element.type.name === 'DaemonStatusCard');
    const placed = elementsIn(page).find((element) => element.type === Dialog);
    const drawn = dialog.draw(() => Dialog(placed.props));
    const strips = elementsIn(drawn).filter((element) => element.type === StatusStrip);
    const strip = strips.map((element) => stripStore.draw(() => StatusStrip(element.props)));
    const countdowns = elementsIn(strip)
      .filter((element) => element.type === Countdown)
      .map((element) => Countdown(element.props));
    const frame = {
      opened: elementsIn(drawn).find((element) => element.type.name === 'Modal').props.opened,
      steps: textsIn(drawn).filter((text) => text === CODE_STEP || text === SIGN_IN_STEP),
      timeLeft: textsIn(countdowns).includes(TIME_LEFT),
      failure:
        elementsIn(strip).find((element) => element.type.name === 'Alert')?.props.children ?? null,
      card,
      drawn,
      state: placed.props.state
    };
    shown.push(frame);
    return frame;
  };
  const page = heldPage(view, () => {
    host.unmount();
    dialog.unmount();
  });
  return { server, hub, view, shown, ...page };
};

/** Signs in up to the device code, and checks the dialog shows the code with its time left. */
const waitOnTheCode = async (signIn) => {
  signIn.view();
  await signIn.settle();
  void signIn.view().card.props.auth.onLogin();
  await signIn.settle();
  const waiting = signIn.view();
  assert.ok(waiting.opened, 'the sign-in dialog did not open on the Log in click');
  assert.deepEqual(
    waiting.steps,
    [CODE_STEP],
    `the dialog does not show the device code step (sign-in state ${JSON.stringify(waiting.state)})`
  );
  assert.ok(waiting.timeLeft, 'the dialog does not show the time left on the device code');
};

/** The ways a shown device code ends with the dialog closing. */
const CLOSINGS = {
  'Microsoft approves the code': async (signIn) => {
    signIn.server.status = {
      ...signIn.server.status,
      isAuthenticated: true,
      canSignIn: false,
      canCancel: false,
      loginInProgress: false,
      attemptId: null
    };
    signIn.server.endings[ATTEMPT] = {
      attemptId: ATTEMPT,
      status: 'completed',
      stageKey: 'signalr.xboxMapping.signedIn'
    };
    signIn.hub.deliver('XboxMappingAuthStateChanged', { status: 'completed' });
  },
  'the person presses Cancel': async (signIn) => {
    buttonLabeled(signIn.view().drawn, 'common.cancel').props.onClick();
  }
};

test('a closing Xbox sign-in dialog keeps drawing the device code step while it fades out', async () => {
  const broken = [];
  for (const [closing, close] of Object.entries(CLOSINGS)) {
    const signIn = await mountSignIn();
    try {
      await waitOnTheCode(signIn);
      const before = signIn.shown.length;
      await close(signIn);
      await signIn.settle();
      const fading = signIn.shown.slice(before).filter((frame) => !frame.opened);
      assert.ok(fading.length > 0, `the dialog did not close when ${closing}`);
      const steps = [...new Set(fading.flatMap((frame) => frame.steps))];
      if (steps.length !== 1 || steps[0] !== CODE_STEP)
        broken.push(`${closing}: the closing dialog draws ${JSON.stringify(steps)}`);
    } finally {
      signIn.unmount();
    }
  }
  assert.deepEqual(
    broken,
    [],
    'a closing Xbox sign-in dialog jumps back to its first step instead of fading out on the code it showed'
  );
});

/** The ways a shown device code ends in a failure the dialog stays open to show. */
const FAILURES = {
  'the server records the sign-in as failed': (signIn) => {
    signIn.server.status = {
      ...signIn.server.status,
      canSignIn: true,
      canCancel: false,
      loginInProgress: false,
      attemptId: null
    };
    signIn.server.endings[ATTEMPT] = {
      attemptId: ATTEMPT,
      status: 'failed',
      stageKey: 'modals.xboxAuth.errors.loginFailed'
    };
  },
  'the server no longer knows the sign-in': (signIn) => {
    signIn.server.status = {
      ...signIn.server.status,
      canSignIn: true,
      canCancel: false,
      loginInProgress: false,
      attemptId: null
    };
  }
};

test('a failed Xbox sign-in stops counting down the time left on its device code', async () => {
  const broken = [];
  for (const [failure, fail] of Object.entries(FAILURES)) {
    const signIn = await mountSignIn();
    try {
      await waitOnTheCode(signIn);
      fail(signIn);
      signIn.hub.deliver('XboxMappingAuthStateChanged', { status: 'failed' });
      await signIn.settle();
      const ended = signIn.view();
      assert.ok(ended.opened, `the dialog closed when ${failure}, so its failure is not shown`);
      assert.ok(ended.failure, `the dialog shows no failure when ${failure}`);
      if (ended.timeLeft)
        broken.push(
          `${failure}: the dialog shows ${JSON.stringify(ended.failure)} beside the time left`
        );
    } finally {
      signIn.unmount();
    }
  }
  assert.deepEqual(
    broken,
    [],
    'a failed Xbox sign-in keeps counting down "Expires in" beside "Failed to sign in to Xbox"'
  );
});
