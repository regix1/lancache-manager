import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { createComponent, eventHub, heldPage, hookStore, turns } from './component-hooks.mjs';
import {
  buttonLabeled,
  elementsIn,
  featureTree,
  inert,
  newestReadOn,
  retryOn,
  textsIn,
  withStubs
} from './component-tree.mjs';
import { ask, challenge, openTabOn } from './login-hook-drivers.mjs';
import { compileToUrl, make, MemoryStorage } from './transpile-module.mjs';

/**
 * The Xbox sign-in dialog of Management > Integrations, drawn by its shipped host
 * (`XboxDaemonStatus`), hook (`useXboxMappingAuth`) and dialog (`XboxAuthModal`). The person signs
 * in, the device code shows with the time left on it, and the sign-in then ends. A dialog that
 * closes keeps drawing the step it showed while it fades out, and a sign-in that failed stops
 * counting down the time left on its code.
 *
 * The same dialog also draws a container's sign-in, on Schedules and on the Prefill page. There the
 * question goes from the login store through `usePersistentPrefillAuth` and `usePersistentXboxAuth`,
 * and a code the container asks for because Xbox refused the saved account says so above it.
 */

const HOST = 'src/components/features/management/xbox/XboxDaemonStatus.tsx';
const HOOK = 'src/hooks/useXboxMappingAuth.ts';
const DIALOG = 'src/components/modals/auth/XboxAuthModal.tsx';
const STATUS_STRIP = 'src/components/modals/auth/LoginAttemptStatus.tsx';
const COUNTDOWN = 'src/components/modals/auth/PersistentLoginCountdown.tsx';
const HELD_VALUE = 'src/hooks/useHeldValue.ts';
const ENDED_ACCESS = 'src/hooks/useEndedAttemptAccess.ts';

const CODE_STEP = 'modals.xboxAuth.enterCodeTitle';
const SIGN_IN_STEP = 'modals.xboxAuth.signInTitle';
const TIME_LEFT = 'prefill.persistent.loginTimeRemaining';
const ATTEMPT = 'attempt-1';
const CODE_LIFETIME_MS = 15 * 60_000;

const t = (key) => key;
const { cancelAuthModalLogin } = await import(
  await compileToUrl('../src/components/modals/auth/authModalCancel.ts')
);
const typesUrl = await compileToUrl('../src/types.ts');
const { getIntegrationReasonKey } = await import(typesUrl);
const { accessReasonKey, signInRefusalKey } = await import(
  await compileToUrl('../src/components/modals/auth/accessReason.ts', {
    '../../../types': typesUrl
  })
);

/**
 * The shipped dialog with its status strip and countdown on hook stores of their own. `read(props)`
 * draws it once and says what it shows; `region` is the live region that holds the notice.
 */
const mountDialog = () => {
  const dialog = hookStore();
  const stripStore = hookStore();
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
      accessReasonKey,
      LoginAttemptStatus: StatusStrip,
      useHeldValue: make(HELD_VALUE, 'useHeldValue', dialog.hooks),
      useRetry: retryOn(dialog.hooks)
    })
  );
  const read = (props) => {
    const drawn = dialog.draw(() => Dialog(props));
    const strips = elementsIn(drawn).filter((element) => element.type === StatusStrip);
    const strip = strips.map((element) => stripStore.draw(() => StatusStrip(element.props)));
    const countdowns = elementsIn(strip)
      .filter((element) => element.type === Countdown)
      .map((element) => Countdown(element.props));
    return {
      opened: elementsIn(drawn).find((element) => element.type.name === 'Modal').props.opened,
      steps: textsIn(drawn).filter((text) => text === CODE_STEP || text === SIGN_IN_STEP),
      timeLeft: textsIn(countdowns).includes(TIME_LEFT),
      failure:
        elementsIn(strip).find((element) => element.type.name === 'Alert')?.props.children ?? null,
      region: elementsIn(drawn).find((element) => element.props.role === 'status') ?? null,
      drawn
    };
  };
  return { Dialog, read, unmount: dialog.unmount };
};

/**
 * Mounts the Xbox card with its sign-in dialog over a server that answers at once. `view()` draws
 * the page once and says what the dialog shows: whether it is open, the step headings it draws, the
 * time left on the code, and the failure it shows.
 */
const mountSignIn = async () => {
  const host = hookStore();
  const dialog = mountDialog();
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
        attemptId: request.attemptId,
        ownershipReason: 'login-in-progress'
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
      useNewestRead: newestReadOn(host.hooks),
      useAuth: () => ({
        authenticationEnabled: false,
        authMode: 'authenticated',
        accountId: 'account',
        sessionId: 'session',
        isLoading: false
      }),
      getErrorMessage: (error) => error.message,
      createUuid: () => ATTEMPT,
      signInRefusalKey,
      useEndedAttemptAccess: make(ENDED_ACCESS, 'useEndedAttemptAccess', host.hooks),
      isOwnSignInSaved: make(ENDED_ACCESS, 'isOwnSignInSaved', {}),
      useHeldValue: make(HELD_VALUE, 'useHeldValue', host.hooks)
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
    isUnansweredError: () => false,
    useHeldValue: make(HELD_VALUE, 'useHeldValue', host.hooks),
    getIntegrationReasonKey,
    DaemonStatusCard: inert('DaemonStatusCard'),
    XboxGameMappings: inert('XboxGameMappings'),
    XboxIcon: inert('XboxIcon'),
    XboxAuthModal: dialog.Dialog
  });

  const shown = [];
  const view = () => {
    const page = host.draw(() => draw(Root({ authMode: 'authenticated', mockMode: false })));
    const card = elementsIn(page).find((element) => element.type.name === 'DaemonStatusCard');
    const placed = elementsIn(page).find((element) => element.type === dialog.Dialog);
    const frame = { ...dialog.read(placed.props), card, state: placed.props.state };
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

const REFUSED_ACCOUNT = 'prefill.auth.xboxAccountRefused';
const NEW_CODE = { userCode: 'WXYZ-9876', verificationUri: 'https://microsoft.com/link' };
const messagesOf = (flow, key) => flow.store.persistentLoginMessages(t, key);

/**
 * A container's Xbox sign-in in the tab `flow`, by the page that shows it: how the person starts it, how
 * the server pushes a question, how the page reads it again after a reload, and what the page hands the
 * dialog.
 */
const CONTAINER_PAGES = {
  Schedules: async (flow) => {
    const { usePersistentXboxAuth } = await flow.platformHook(
      '../src/hooks/usePersistentXboxAuth.ts'
    );
    const host = createComponent();
    return {
      question: (fields) => ({ ...challenge('new-code', 'device-code'), ...NEW_CODE, ...fields }),
      start: () => flow.start(),
      push: (question) =>
        flow.handlers.get('challenge:Xbox')({ sessionId: 'session', challenge: question }),
      reread: () => {
        flow.store.restorePersistentLoginClock('Xbox', 'session', messagesOf(flow, 'Xbox'));
        return flow.restore();
      },
      entry: () => flow.store.getPersistentLoginState('Xbox'),
      state: () => host.render(() => usePersistentXboxAuth()).state
    };
  },
  Prefill: async (flow) => {
    const page = await flow.sessionDriver('Xbox');
    return {
      question: (fields) => ask('new-code', 'device-code', { ...NEW_CODE, ...fields }),
      start: () => page.logIn(),
      push: (question) => page.prompt(question),
      reread: () => {
        flow.store.restorePersistentLoginClock(page.key, 'page', messagesOf(flow, page.key));
        return page.read();
      },
      entry: () => page.entry,
      state: () => page.render().state
    };
  }
};

/** Draws the dialog as both pages place it: the hook's state with the store's own deadline. */
const readDialog = (dialog, page, opened = true) =>
  dialog.read({
    opened,
    onClose: () => undefined,
    state: page.state(),
    actions: {},
    dismissBehavior: 'keep-pending',
    loginDeadline: page.entry().loginDeadline
  });

/** Starts the sign-in in a new tab, with the server's first question still to come. */
const startedOn = async (t, place, storage) => {
  const flow = await openTabOn(t, storage, 'Xbox');
  flow.startReply = () => new Promise(() => undefined);
  const page = await CONTAINER_PAGES[place](flow);
  void page.start();
  await turns(2);
  return { flow, page };
};

/** The code shows with its running clock, and nothing says that the sign-in failed. */
const assertOpenQuestion = (frame) => {
  assert.deepEqual(frame.steps, [CODE_STEP]);
  assert.ok(textsIn(frame.drawn).includes(NEW_CODE.userCode), 'the new code is not shown');
  assert.ok(frame.timeLeft, 'the time left on the new code does not show');
  assert.equal(frame.failure, null, 'an open question is drawn as a failed sign-in');
};

/** The one notice in the live region, right above the code, without a title. */
const assertRefusedNotice = (frame) => {
  const notice = elementsIn(frame.region.props.children);
  assert.deepEqual(
    notice.map(({ type, props }) => [type.name, props.color, props.title, props.children]),
    [['Alert', 'warning', undefined, REFUSED_ACCOUNT]]
  );
  const elements = elementsIn(frame.drawn);
  const container = elements.find(({ props }) => [props.children].flat().includes(frame.region));
  const siblings = container.props.children.filter((child) => React.isValidElement(child));
  const below = siblings[siblings.indexOf(frame.region) + 1];
  assert.ok(
    textsIn(below).includes(NEW_CODE.userCode),
    'the notice does not stand right above the new code'
  );
};

/** An empty live region is an element with nothing in it, so it takes no gap. */
const assertEmptyRegion = (frame) => {
  assert.ok(frame.region, 'the live region is not in the dialog');
  assert.equal(frame.region.props.className, 'login-task');
  assert.ok(!frame.region.props.children, 'the live region holds something');
};

for (const place of Object.keys(CONTAINER_PAGES)) {
  test(`${place}: a code asked for because Xbox refused the saved account says so above it`, async (t) => {
    const { page } = await startedOn(t, place, new MemoryStorage());
    const dialog = mountDialog();
    t.after(() => dialog.unmount());
    assertEmptyRegion(readDialog(dialog, page));

    page.push(page.question({ reasonCode: 'account-refused' }));
    const asked = readDialog(dialog, page);
    assertOpenQuestion(asked);
    assertRefusedNotice(asked);
    assert.equal(page.state().error, null);
    assertRefusedNotice(readDialog(dialog, { ...page, state: () => ({}) }, false));
  });

  test(`${place}: the refused account is named again when a reload reads the question`, async (t) => {
    const storage = new MemoryStorage();
    const { flow: left, page: before } = await startedOn(t, place, storage);
    before.push(before.question({ reasonCode: 'account-refused' }));
    left.hide();
    left.depart();

    const flow = await openTabOn(t, storage, 'Xbox');
    const page = await CONTAINER_PAGES[place](flow);
    const dialog = mountDialog();
    t.after(() => dialog.unmount());
    assertEmptyRegion(readDialog(dialog, page));
    flow.poll = async () => page.question({ reasonCode: 'account-refused' });
    assert.equal(await page.reread(), 'challenge');
    const asked = readDialog(dialog, page);
    assertOpenQuestion(asked);
    assertRefusedNotice(asked);
  });

  for (const [reason, fields] of Object.entries({
    'no reason': {},
    'an unknown reason': { reasonCode: 'something-newer' }
  }))
    test(`${place}: a code with ${reason} shows no notice`, async (t) => {
      const { page } = await startedOn(t, place, new MemoryStorage());
      const dialog = mountDialog();
      t.after(() => dialog.unmount());
      page.push(page.question(fields));
      const asked = readDialog(dialog, page);
      assertOpenQuestion(asked);
      assertEmptyRegion(asked);
    });
}
