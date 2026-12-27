import React from 'react';
import ts from 'typescript';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, newestReadOn, retryOn, withStubs } from './component-tree.mjs';
import { failedAttempt, failedWith, isUnansweredError, shownTexts } from './failure-attempt.mjs';
import {
  compileToUrl,
  compileTree,
  declaredValue,
  findSoleNode,
  make,
  moduleUrl,
  parseSource,
  transpile
} from './transpile-module.mjs';

/**
 * The always-on prefill containers of the Schedules page: the shipped `useScheduledPrefillContainers`
 * mounted whole, the card that draws one container, and the pieces that lift a component out of a
 * parsed file and run it on a hook store. Moved from `test-scheduled-prefill-actions.mjs`.
 */

export const containerSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/useScheduledPrefillContainers.ts'
);
export const containerSignalRSource = parseSource(
  'src/components/features/management/schedules/scheduled-prefill/usePersistentPrefillContainerSignalR.ts'
);
export const refreshThrottleSource = parseSource('src/hooks/useRefreshThrottle.ts');
export const order = ['steam', 'epic', 'xbox', 'battleNet', 'riot'];
export const flush = async () => {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
};
export const h = (type, props, ...children) =>
  typeof type === 'function'
    ? type({ ...props, children: children.flat(Infinity) })
    : {
        type,
        props: props ?? {},
        children: children.flat(Infinity).filter((child) => child != null && child !== false)
      };
export function component(source, name, bindings) {
  const declaration = findSoleNode(
    source,
    `${name} component`,
    (node) =>
      (ts.isFunctionDeclaration(node) && node.name?.text === name) ||
      (ts.isVariableDeclaration(node) && node.name.getText(source) === name)
  );
  const componentText = ts.isFunctionDeclaration(declaration)
    ? declaration.getText(source).replace(/^export /, '')
    : `const ${name} = ${declaration.initializer.getText(source)};`;
  const compiled = transpile(componentText, ts.ModuleKind.CommonJS, {
    jsx: ts.JsxEmit.React,
    jsxFactory: 'h',
    jsxFragmentFactory: 'Fragment'
  });
  return new Function(...Object.keys(bindings), 'h', 'Fragment', compiled + '\nreturn ' + name)(
    ...Object.values(bindings),
    h,
    'fragment'
  );
}

export function hooks() {
  const base = hookStore({ effects: false });
  const slots = new Set();
  let effects = [];
  let idCount = 0;
  const changed = (previous, next) =>
    !previous ||
    !next ||
    previous.length !== next.length ||
    next.some((value, index) => value !== previous[index]);
  const runtime = {
    ...base.hooks,
    useId() {
      const slot = base.hooks.useRef(null);
      slot.current ??= `test-id-${++idCount}`;
      return slot.current;
    },
    useEffect(callback, dependencies) {
      const slot = base.hooks.useRef(null);
      slots.add(slot);
      if (changed(slot.current?.dependencies, dependencies)) {
        effects.push(() => {
          slot.current?.cleanup?.();
          slot.current = { dependencies, cleanup: callback() };
        });
      }
    },
    flushEffects() {
      const pending = effects;
      effects = [];
      pending.forEach((effect) => effect());
    },
    render(render, props, commit, flushPending = true) {
      const tree = base.draw(() => render(props));
      commit?.(tree);
      if (flushPending) runtime.flushEffects();
      return tree;
    },
    unmount() {
      slots.forEach((slot) => slot.current?.cleanup?.());
      base.unmount();
    }
  };
  runtime.useLayoutEffect = runtime.useEffect;
  return runtime;
}

/** The shipped wait for the container list after an action, on the page's timers or the pair in `clock`. */
export const containerListWait = (clock = {}) =>
  component(containerSource, 'waitForContainerList', {
    SAVE_TIMEOUT_MS: declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS'),
    ...clock
  });

/**
 * Mounts the whole container hook over a list the test controls and a SignalR stub it can emit on.
 * `bindings` replace any name the hook imports, for a test that runs the shipped sign-in store or
 * the shipped error texts.
 */
export const mountContainers = (initial, bindings = {}) => {
  const runtime = hooks();
  const listeners = new Map();
  let listed = initial;
  // The refetches the latest render registered, which a SignalR reconnect runs.
  let reconnectRefetches = [];
  const common = {
    ...runtime,
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => ({
      on: (event, handler) => {
        if (!listeners.has(event)) listeners.set(event, new Set());
        listeners.get(event).add(handler);
      },
      off: (event, handler) => listeners.get(event)?.delete(handler),
      isConnected: true
    }),
    useReconnectRefetch: (_isConnected, refetch) => {
      reconnectRefetches.push(refetch);
    }
  };
  const api = {
    getPersistentPrefillContainers: async () => listed,
    getPersistentIntegrationLoginAvailability: async () => ({
      available: false,
      reason: 'not-signed-in'
    }),
    startPersistentPrefillContainer: async () => undefined,
    stopPersistentPrefillContainer: async () => {
      throw new Error('removal failed');
    }
  };
  const serviceIds = ['Steam', 'Epic', 'Xbox', 'BattleNet', 'Riot'];
  const getPersistentServiceId = (key) => serviceIds[order.indexOf(key)];
  const hook = component(containerSource, 'useScheduledPrefillContainers', {
    ...common,
    useNewestRead: newestReadOn(runtime),
    ApiService: api,
    useAuth: () => ({ authenticationEnabled: false, isLoading: false }),
    useSteamAuth: () => ({ revision: 0 }),
    getPersistentServiceId,
    SCHEDULED_PREFILL_ACCOUNT_SERVICE_IDS: ['steam', 'epic', 'xbox'],
    SCHEDULED_PREFILL_SERVICE_RUN_ORDER: order,
    PERSISTENT_PREFILL_SERVICES: order.map((key) => ({
      key,
      service: getPersistentServiceId(key)
    })),
    hasActivePersistentLogin: () => false,
    isPersistentLoginDismissed: () => true,
    restorePersistentLoginClock: () => false,
    persistentLoginMessages: () => ({}),
    resetPersistentLoginState: () => undefined,
    usePersistentLoginStoreVersion: () => undefined,
    usePersistentPrefillContainerSignalR: component(
      containerSignalRSource,
      'usePersistentPrefillContainerSignalR',
      {
        ...common,
        useRefreshRate: () => ({ getRefreshInterval: () => 500 }),
        useRefreshThrottle: component(refreshThrottleSource, 'useRefreshThrottle', {
          ...common,
          MIN_REFRESH_INTERVAL_MS: 500
        }),
        PERSISTENT_PREFILL_CONTAINER_SIGNALR_EVENTS: ['SteamDaemonSessionUpdated']
      }
    ),
    usePersistentLoginChallengeSignalR: () => undefined,
    noteSavedLogin: () => undefined,
    isAbortError: () => false,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    failedAttempt,
    failedWith,
    isUnansweredError,
    waitForContainerList: containerListWait(),
    ...bindings
  });
  const draw = () => {
    reconnectRefetches = [];
    const drawn = runtime.render(() => hook(null));
    // `failures` holds what the container card is given, `errors` only its texts.
    return { ...drawn, errors: shownTexts(drawn.errors), failures: drawn.errors };
  };
  return {
    api,
    draw,
    settle: async () => {
      draw();
      await flush();
      draw();
      return draw();
    },
    reload: async (state, next) => {
      listed = next;
      await state.loadPersistentContainers();
      draw();
      return draw();
    },
    reconnect: async (next) => {
      listed = next;
      for (const refetch of reconnectRefetches) refetch();
      await flush();
      draw();
      return draw();
    },
    emit: (event, body) => listeners.get(event)?.forEach((handler) => handler(body)),
    unmount: runtime.unmount
  };
};
export const steamContainer = (sessionId) => ({
  service: 'Steam',
  sessionId,
  isRunning: true,
  isAuthenticated: false
});

/** A sign-in store with no sign-in in it, for a test that presses Log out or a login. */
export const NO_LOGIN_STORE = {
  getPersistentLoginState: () => ({ sessionId: null, authenticated: false }),
  getPersistentLoginStartRequest: () => undefined,
  isPersistentLoginIntegrationReuse: () => false,
  readPersistentLoginClock: () => null
};

const errorTexts = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

const runHelpers = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts')
);

/** The exports of `module` that `file` imports, by name. */
export const importedFrom = (file, module) =>
  Object.fromEntries(
    Object.entries(
      withStubs(file, {}, (local) => (Object.hasOwn(module, local) ? module[local] : undefined))
    ).filter(([, value]) => value !== undefined)
  );

/** The container list hook on the shipped sign-in store of `flow`, the shipped error texts and run helpers. */
export const containersOn = (flow, container) =>
  mountContainers([container], {
    ...importedFrom(containerSource.fileName, errorTexts),
    ...importedFrom(containerSource.fileName, runHelpers),
    ...importedFrom(containerSource.fileName, flow.store)
  });

const CARD =
  'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPersistentCard.tsx';
const SIGN_IN_FAILED = 'common.errors.signInFailed';
export const SERVICE = 'Steam';

// The status rules are the shipped ones; the service icons they name draw nothing here.
const icons = Object.fromEntries(
  ['BlizzardIcon', 'EpicIcon', 'RiotIcon', 'SteamIcon', 'XboxIcon'].map((name) => [
    `@components/ui/${name}`,
    moduleUrl(`export const ${name} = () => null;`)
  ])
);
const platformUi = await import(
  await compileTree(
    '../src/components/features/management/schedules/scheduled-prefill/scheduledPrefillPlatformUi.ts',
    icons
  )
);
const t = (key) => key;
const noop = () => undefined;

/** The container's card, drawn on the sign-in driver's store, as its dialog draws it. */
export const cardOn = (flow) => {
  const store = hookStore();
  const Card = make(
    CARD,
    'ScheduledPrefillPersistentCard',
    withStubs(CARD, {
      // The card draws with the automatic JSX runtime, so it imports no React of its own.
      React,
      ...store.hooks,
      useTranslation: () => ({ t }),
      useFormattedDateTime: () => '',
      useCountdownTimer: () => 0,
      useRetry: retryOn(store.hooks),
      formatTimeRemaining: () => '',
      loginAttemptTimeoutMs: () => 600_000,
      SCHEDULED_PREFILL_BUTTON_SIZE: 'sm',
      SCHEDULED_PREFILL_PLATFORM_UI: platformUi.SCHEDULED_PREFILL_PLATFORM_UI,
      getPersistentServiceId: platformUi.getPersistentServiceId,
      getScheduledPrefillServiceStatus: platformUi.getScheduledPrefillServiceStatus,
      getScheduledPrefillStatusFact: platformUi.getScheduledPrefillStatusFact,
      isScheduledPrefillAnonymousService: platformUi.isScheduledPrefillAnonymousService,
      getPersistentLoginFailure: flow.store.getPersistentLoginFailure,
      isPersistentLoginIntegrationReuse: flow.store.isPersistentLoginIntegrationReuse,
      usePersistentLoginCanceling: flow.store.usePersistentLoginCanceling,
      usePersistentLoginStoreState: flow.store.usePersistentLoginStoreState,
      getIntegrationReasonKey: (reason) => `errors.integration.${reason}`,
      failedWith
    })
  );
  // `loginDialogOpen` is what the container dialog passes while the sign-in dialog is over it; the
  // two failures are the container dialog's last action failure and saved sign-in read failure.
  return ({ loginDialogOpen = false, actionError, integrationLoginError } = {}) => {
    // The dialog marks the account as signing in while its sign-in runs and was not dismissed.
    const authenticating =
      flow.store.hasActivePersistentLogin(SERVICE) &&
      !flow.store.isPersistentLoginDismissed(SERVICE);
    // React draws a component again at once when its draw sets its own state; the store does not,
    // so the card is drawn twice and the second drawing is the one React would show.
    const draw = () =>
      store.draw(() =>
        Card({
          serviceKey: 'steam',
          container: {
            isRunning: true,
            isAuthenticated: false,
            activeRunCount: 0,
            sessionId: 'session'
          },
          listLoaded: true,
          listFailed: false,
          loginDialogOpen,
          actionError,
          integrationLoginError,
          authenticating,
          onStart: noop,
          onStop: noop,
          onLogout: noop,
          onLogin: noop
        })
      );
    draw();
    const drawn = elementsIn(draw());
    return {
      authenticating,
      failedAlerts: drawn.filter(
        (element) => element.type.name === 'Alert' && element.props.title === SIGN_IN_FAILED
      ),
      untitledAlerts: drawn.filter(
        (element) => element.type.name === 'Alert' && element.props.title === undefined
      )
    };
  };
};
