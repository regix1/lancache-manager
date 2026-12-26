import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, quietConsole, turns } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { ApiError, deferred, openTabOn } from './login-hook-drivers.mjs';
import { runningRun, sessionNamed } from './prefill-page.mjs';
import { SHOWN_MS } from './refused-sign-in.mjs';
import {
  cardOn,
  containersOn,
  importedFrom,
  SERVICE,
  steamContainer
} from './scheduled-containers.mjs';
import { compileToUrl, make, MemoryStorage, ordersOf } from './transpile-module.mjs';

/**
 * A Log in is refused because something else holds the container, and the page says what. That text
 * is about the other thing, so it leaves when that one ends: at once when an update after the refusal
 * had named it, and otherwise within the few seconds the click needs to be read. It stays while the
 * other thing runs. The end reaches the page by push, or by the read after a lost connection comes
 * back.
 *
 * Two refusals name another sign-in. `errors.prefill.loginInProgress` is about the container's own
 * session, on the card of an always-on container and on the Prefill page.
 * `errors.integration.loginInProgress` is the answer to "Use saved login" on the card, about the
 * app's own login for that service, so the session says nothing about it and the saved login's
 * availability does.
 *
 * `errors.prefill.prefillRunning` names a running prefill, which every update of the session lists.
 * `errors.prefill.persistentContainerBusy` is the answer during a log out of the container. No update
 * names a log out, and only the card can get it, because the server marks a log out on always-on
 * containers alone. So this text leaves at once with an update that says the container is signed out.
 * A log out that fails leaves the container signed in and sends no update, and then the text leaves
 * by itself, within the same few seconds.
 *
 * `errors.integration.releaseInProgress` is the other answer to "Use saved login": the app's own login
 * for that service is signing out. The saved login's availability names it while it runs.
 */

const EVENT_HANDLERS = 'src/components/features/prefill/hooks/usePrefillEventHandlers.ts';
const { getEventName } = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillConstants.ts')
);
const prefillConstants = await import(
  await compileToUrl('../src/components/features/prefill/persistentPrefillConstants.ts')
);
const SERVICES = prefillConstants.PERSISTENT_PREFILL_SERVICES.filter(({ key }) =>
  ['steam', 'epic', 'xbox'].includes(key)
);

const REFUSED = 'the Log in is refused';
const NAMED = 'an update names what holds the container';
const ENDED = 'what holds it ends';

const ORDERS = [
  ...ordersOf([REFUSED, ENDED]),
  ...ordersOf([REFUSED, NAMED, ENDED]).filter(
    (order) => order.indexOf(NAMED) < order.indexOf(ENDED)
  )
];
const DELIVERIES = ['by push', 'after a lost connection'];

/** Long enough to tell a text that stays from one that leaves by itself. */
const LONG_MS = 60_000;

const RUNNING = { authState: 'LoggingIn', loginAttempt: 8 };
const ending = (status) => ({ loginAttempt: 8, status, stageKey: `ended-${status}` });
/** The session as the server describes it once the other sign-in is over. */
const ENDINGS = {
  canceled: {
    authState: 'NotAuthenticated',
    loginAttempt: 8,
    loginEnding: ending('canceled')
  },
  failed: { authState: 'NotAuthenticated', loginAttempt: 8, loginEnding: ending('failed') },
  'signed out': { authState: 'NotAuthenticated', loginAttempt: 8 },
  'signed in': { authState: 'Authenticated', loginAttempt: 8 }
};

const refusal = (stageKey) => new ApiError(409, { error: stageKey, stageKey });

/**
 * The card of the always-on `service` container, its sign-in window and the list hook behind them, on
 * one sign-in store. `availability` is what the server says of the saved login; `press` clicks a Log
 * in, `update` hands over the session as the server pushes it or as the reads after a reconnect find
 * it, `integrationEnded` tells the page that a sign-in of the app's own login ended, and `signedOut`
 * that its sign-out did. The shared card draws the Steam container, so the other services show their
 * text in the sign-in window alone.
 */
const containerSurface = async (t, { key, service }) => {
  const flow = await openTabOn(t, new MemoryStorage(), service);
  const container = { ...steamContainer('session'), service };
  const list = containersOn(flow, container);
  t.after(list.unmount);
  const surface = { availability: { available: true, account: 'owner', reason: null } };
  list.api.getPersistentIntegrationLoginAvailability = async () => surface.availability;
  const card = service === SERVICE ? cardOn(flow) : null;
  let state;
  const settle = async () => {
    await turns(4);
    state = await list.settle();
    flow.render();
    await turns(4);
  };
  await settle();
  const deliver = (event, body) => {
    flow.handlers.get(event)?.(body);
    list.emit(event, body);
  };
  return Object.assign(surface, {
    settle,
    press: (savedLogin) => {
      flow.store.setPersistentLoginStartSessionId(service, 'session', savedLogin);
      return flow.render().actions.start();
    },
    answerStart: (start) => {
      flow.startReply = start;
    },
    update: async (delivery, session) => {
      const { runs = [], activeRunCount = 0 } = session;
      const isAuthenticated = session.authState === 'Authenticated';
      const listed = [{ ...container, isAuthenticated, runs, activeRunCount }];
      if (delivery === 'by push') {
        const { authState, loginAttempt } = session;
        flow.handlers.get(`auth:${service}`)({ sessionId: 'session', authState, loginAttempt });
        list.emit(getEventName('AuthStateChanged', key), {
          sessionId: 'session',
          authState,
          loginAttempt
        });
        flow.handlers.get(`session:${service}`)({ id: 'session', ...session });
        list.emit(getEventName('DaemonSessionUpdated', key), { id: 'session', ...session });
        // Each of these pushes makes the page read the container list again.
        await list.reload(state, listed);
      } else {
        flow.sessions = async () => [{ id: 'session', ...session }];
        flow.reconnect();
        await list.reconnect(listed);
      }
    },
    integrationEnded: async () => {
      if (key === 'xbox') {
        deliver('XboxMappingAuthStateChanged', {
          operationId: 'other',
          status: 'canceled',
          stageKey: 'ended-canceled'
        });
        return;
      }
      deliver('IntegrationLoginEnded', { attemptId: 'other' });
      // `SteamAuthContext` moves its revision on this event, and the list hook then reads again.
      await state.loadIntegrationLoginAvailability();
    },
    signedOut: async () => {
      deliver(`${service}AuthStatusChanged`);
      // Of the three events, only the Steam one moves the revision of `SteamAuthContext`.
      if (key === 'steam') await state.loadIntegrationLoginAvailability();
    },
    shown: () => {
      const texts = card?.().failedAlerts.map((alert) => alert.props.children) ?? [];
      const { error } = flow.render().state;
      return error ? [...texts, error] : texts;
    }
  });
};

/** The sign-in window of the Prefill page's `service` session, fed by the page's shipped hub handlers. */
const pageSurface = async (t, { key, service }) => {
  const flow = await openTabOn(t, new MemoryStorage(), service);
  const page = await flow.sessionDriver(service);
  const hub = eventHub();
  const register = make(
    EVENT_HANDLERS,
    'registerPrefillEventHandlers',
    withStubs(EVENT_HANDLERS, {
      ...importedFrom(EVENT_HANDLERS, prefillConstants),
      ...importedFrom(EVENT_HANDLERS, flow.store),
      getEventName,
      i18n: { t: (text) => text },
      supportsConcurrentPrefill: () => false,
      handleLoginAuthState: (_key, { authState, loginAttempt }) =>
        page.state(authState, loginAttempt),
      handleLoginSession: (_key, session) => page.session(session)
    })
  );
  const noop = () => undefined;
  const connection = {
    ...hub,
    onreconnecting: noop,
    onreconnected: noop,
    onclose: noop
  };
  register(connection, {
    addLog: noop,
    onAuthStateChanged: noop,
    setSession: noop,
    setTimeRemaining: noop,
    setIsLoggedIn: noop,
    setCreateSessionError: noop,
    endSession: noop,
    sessionRef: { current: sessionNamed(page.sessionId, 'Active') },
    serviceId: key,
    rehydratePrefillProgress: async () => undefined
  });
  // The question of somebody else's sign-in is not this page's, so its read finds none.
  flow.poll = async () => undefined;
  return {
    settle: async () => {
      await turns(6);
      page.render();
      await turns(2);
    },
    press: () => page.logIn(),
    answerStart: (start) => {
      flow.startReply = start;
    },
    update: (delivery, fields) => {
      const session = { ...sessionNamed(page.sessionId, 'Active'), ...fields };
      if (delivery === 'by push') {
        hub.deliver(getEventName('AuthStateChanged', key), {
          sessionId: session.id,
          authState: session.authState,
          loginAttempt: session.loginAttempt
        });
        hub.deliver(getEventName('DaemonSessionUpdated', key), session);
      }
      // The page subscribes again when its connection comes back, and the answer holds the session.
      else hub.deliver(getEventName('SessionSubscribed', key), session);
    },
    shown: () => {
      const { error } = page.render().state;
      return error ? [error] : [];
    }
  };
};

const RUNNING_AVAILABILITY = { available: false, account: null, reason: 'login-in-progress' };
const FREE_AVAILABILITY = { available: true, account: 'owner', reason: null };
const SIGNED_OUT = { authState: 'NotAuthenticated', loginAttempt: 7 };

/** Only a read of the saved login names what it does. The container is signed out all the while. */
const availabilityNamed = (availability) => async (surface) => {
  surface.availability = availability;
  await surface.update('after a lost connection', SIGNED_OUT);
  await surface.settle();
  await surface.update('by push', SIGNED_OUT);
};

/** What each refusal is called, where it shows, and how the server tells of the other sign-in. */
const PLACES = {
  'container card, Log in': {
    stageKey: 'errors.prefill.loginInProgress',
    open: containerSurface,
    named: (surface, delivery) => surface.update(delivery, RUNNING),
    ended: (surface, delivery, session) => surface.update(delivery, session)
  },
  'Prefill page, Log in': {
    stageKey: 'errors.prefill.loginInProgress',
    open: pageSurface,
    named: (surface, delivery) => surface.update(delivery, RUNNING),
    ended: (surface, delivery, session) => surface.update(delivery, session)
  },
  'container card, Use saved login': {
    stageKey: 'errors.integration.loginInProgress',
    savedLogin: true,
    open: containerSurface,
    named: availabilityNamed(RUNNING_AVAILABILITY),
    ended: async (surface, delivery) => {
      surface.availability = FREE_AVAILABILITY;
      if (delivery === 'by push') await surface.integrationEnded();
      else await surface.update(delivery, SIGNED_OUT);
    }
  }
};

/** The signed-out session with a prefill in `state`, as every update of it lists the run. */
const withRun = (state) => {
  const run = runningRun();
  const snapshot = { ...run.snapshot, state };
  return {
    ...SIGNED_OUT,
    runs: [{ ...run, sessionId: 'session', snapshot }],
    activeRunCount: state === 'completed' ? 0 : 1
  };
};
const PREFILL_RUNNING = {
  stageKey: 'errors.prefill.prefillRunning',
  named: (surface, delivery) => surface.update(delivery, withRun('downloading')),
  ended: (surface, delivery) => surface.update(delivery, withRun('completed'))
};
const LOG_OUT_RUNNING = {
  stageKey: 'errors.prefill.persistentContainerBusy',
  open: containerSurface
};
const HOLDS = {
  'container card, a prefill runs': { ...PREFILL_RUNNING, open: containerSurface },
  'Prefill page, a prefill runs': { ...PREFILL_RUNNING, open: pageSurface },
  'container card, a log out runs': {
    ...LOG_OUT_RUNNING,
    orders: ordersOf([REFUSED, ENDED]),
    endsUnnamed: true,
    ended: (surface, delivery) => surface.update(delivery, SIGNED_OUT)
  },
  'container card, a log out fails': {
    ...LOG_OUT_RUNNING,
    deliveries: ['nothing'],
    orders: [[REFUSED]],
    before: (surface) => surface.update('by push', { ...SIGNED_OUT, authState: 'Authenticated' })
  }
};
const SAVED_LOGIN_SIGNS_OUT = {
  'container card, Use saved login': {
    stageKey: 'errors.integration.releaseInProgress',
    savedLogin: true,
    open: containerSurface,
    named: availabilityNamed({ available: false, account: null, reason: 'release-in-progress' }),
    // Nobody is signed in to the app's own login once it has signed out.
    ended: async (surface, delivery) => {
      surface.availability = {
        available: false,
        account: null,
        reason: 'integration-sign-in-required'
      };
      if (delivery === 'by push') await surface.signedOut();
      else await surface.update(delivery, SIGNED_OUT);
    }
  }
};

/** Every order of `places`, for each service and each way the page can be told. */
const casesOf = (places) =>
  Object.entries(places).flatMap(([name, place]) =>
    SERVICES.flatMap((service) =>
      (place.deliveries ?? DELIVERIES).flatMap((delivery) =>
        (place.orders ?? ORDERS).map((order) => ({
          name,
          place,
          service,
          delivery,
          order,
          end: 'canceled'
        }))
      )
    )
  );

/** All orders for a canceled sign-in, and the other endings right after the refusal. */
const SIGN_IN_CASES = casesOf(PLACES).flatMap((entry) =>
  entry.place.savedLogin || entry.order !== ORDERS[0]
    ? [entry]
    : Object.keys(ENDINGS).map((end) => ({ ...entry, end }))
);

/** Runs one case and returns what is wrong with what it showed, or null. */
const wrongIn = async (t, { place, service, delivery, order, end }) => {
  const { stageKey, savedLogin = false, open, named, ended } = place;
  const surface = await open(t, service);
  await place.before?.(surface);
  await surface.settle();
  const start = deferred();
  surface.answerStart(() => start.promise);
  const pressed = surface.press(savedLogin);
  await surface.settle();

  const pass = async (milliseconds) => {
    t.mock.timers.tick(milliseconds);
    await surface.settle();
  };
  const steps = {
    [REFUSED]: async () => {
      start.reject(refusal(stageKey));
      await pressed;
    },
    [NAMED]: () => named(surface, delivery),
    [ENDED]: () => ended(surface, delivery, ENDINGS[end])
  };
  for (const [index, step] of order.entries()) {
    await steps[step]();
    await surface.settle();
    if (step === REFUSED && surface.shown().length === 0)
      return 'the refused click shows no reason';
    if (step === NAMED && order.indexOf(REFUSED) < index) {
      await pass(LONG_MS);
      if (surface.shown().length === 0) return 'the text left while it was still true';
    }
  }
  const since = order.slice(order.indexOf(REFUSED) + 1);
  const leavesAtOnce = since.includes(NAMED) || (place.endsUnnamed && since.includes(ENDED));
  if (!leavesAtOnce) await pass(SHOWN_MS);
  const left = surface.shown();
  return left.length === 0 ? null : `still shows ${[...new Set(left)].join(' and ')}`;
};

/** Runs every case, then fails with a line for each one that showed the wrong thing. */
const checkAll = async (t, cases, over) => {
  assert.equal(SERVICES.length, 3);
  const failures = [];
  for (const entry of cases) {
    const { name, service, delivery, order } = entry;
    const end = cases === SIGN_IN_CASES ? ` ${entry.end},` : '';
    const label = `${name}, ${service.service},${end} told ${delivery}: ${order.join(', then ')}`;
    await t.test(label, async (inner) => {
      inner.mock.timers.enable({ apis: ['setTimeout', 'Date'], now: Date.now() });
      const wrong = await quietConsole(() => wrongIn(inner, entry));
      if (wrong !== null) failures.push(`${label}: ${wrong}`);
    });
  }
  assert.deepEqual(
    failures,
    [],
    `${over} and ${failures.length} of ${cases.length} cases are wrong:\n${failures.join('\n')}`
  );
};

test('a text that says another sign-in runs leaves once that sign-in has ended', (t) =>
  checkAll(t, SIGN_IN_CASES, 'the other sign-in is over'));

test('a text that a prefill or a log out holds the container leaves once that has ended', (t) =>
  checkAll(t, casesOf(HOLDS), 'the prefill or the log out is over'));

test('a text that the saved login is signing out leaves once that sign-out has ended', (t) =>
  checkAll(t, casesOf(SAVED_LOGIN_SIGNS_OUT), "the saved login's sign-out is over"));
