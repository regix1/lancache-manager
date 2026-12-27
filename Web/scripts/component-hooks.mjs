/**
 * A component run by hand: its hooks keep their slots and their dependency lists between draws, and
 * each draw runs the effects whose dependencies changed, so a test drives the shipped component
 * through mount, answers and clicks and reads what it hands its children after each one.
 */

import assert from 'node:assert/strict';
import React from 'react';
import { withStubs } from './component-tree.mjs';
import { ApiError, isAbortError, isErrorWithoutReason } from './failure-attempt.mjs';
import { compileTree, declaredValue, make, moduleUrl } from './transpile-module.mjs';

const changed = (previous, next) =>
  !previous || !next || next.some((value, index) => !Object.is(value, previous[index]));

/** Waits one turn of the event loop, so answered promises run their continuations. */
export const turn = () => new Promise((resolve) => setImmediate(resolve));

/** Waits `count` turns of the event loop, so a chain of answered promises runs to its end. */
export const turns = async (count) => {
  for (let step = 0; step < count; step += 1) await turn();
};

/** Lets the clock move on, so that the next change is later than every read so far. */
export const later = () => new Promise((resolve) => setTimeout(resolve, 5));

/** Steps the fake clock one second at a time: `onTick` before each step, `onSecond` once its work has run. */
export const advanceSeconds = async (t, seconds, onTick, onSecond) => {
  for (let second = 1; second <= seconds; second += 1) {
    onTick(second);
    t.mock.timers.tick(1000);
    await turns(6);
    await onSecond(second);
  }
};

/** Replaces `AbortSignal.timeout` for one test: `timeouts` holds each limit asked for, `controllers` the deadline to end by hand. */
export const stubTimeout = (t) => {
  const timeouts = [];
  const controllers = [];
  t.mock.method(AbortSignal, 'timeout', (ms) => {
    timeouts.push(ms);
    const controller = new AbortController();
    controllers.push(controller);
    return controller.signal;
  });
  return { timeouts, controllers };
};

/**
 * Replaces `fetch` for one test: the returned list holds each request for `path` until the test
 * answers it. Any other request goes to `others`, or fails the test without one.
 */
export const holdFetch = (t, path, others = null) => {
  const requests = [];
  t.mock.method(globalThis, 'fetch', (url, options) => {
    if (url !== path && others !== null) return others(url, options);
    assert.equal(url, path);
    const request = Promise.withResolvers();
    requests.push(request);
    return request.promise;
  });
  return requests;
};

/** Runs `run` with the console's error and warning lines held back, and returns what it returns. */
export const quietConsole = async (run) => {
  const consoleError = console.error;
  const consoleWarn = console.warn;
  console.error = () => undefined;
  console.warn = () => undefined;
  try {
    return await run();
  } finally {
    console.error = consoleError;
    console.warn = consoleWarn;
  }
};

/**
 * Starts a mounted page: the reads it sends are held until the test answers them, and the page is
 * drawn again after every answered read.
 *
 * @param {() => unknown} drawOnce Draws the page once and returns what it hands its screens.
 * @param {() => void} unmount Runs every effect's cleanup.
 */
export const heldPage = (drawOnce, unmount) => {
  const reads = [];
  const held =
    (api) =>
    (...args) => {
      const { promise, resolve, reject } = Promise.withResolvers();
      reads.push({ api, args, resolve, reject });
      return promise;
    };
  const settle = async () => {
    for (let step = 0; step < 6; step += 1) {
      await turn();
      drawOnce();
    }
  };
  /** Answers each held read in `chosen` with `rows`, leaving every other read held. */
  const answer = async (chosen, rows) => {
    for (const read of chosen) {
      reads.splice(reads.indexOf(read), 1);
      read.resolve(rows);
    }
    await settle();
  };
  return { reads, held, settle, answer, drawOnce, unmount };
};

/** Holds each promise returned by `start` in `reads` until the test resolves or rejects it. */
export const heldReads = () => {
  const reads = [];
  const start = () =>
    new Promise((resolve, reject) => {
      reads.push({ resolve, reject });
    });
  return { reads, start };
};

/** The reads `run` sends on `page`, a `heldPage`. */
export const readsSentBy = async (page, run) => {
  const before = [...page.reads];
  run();
  await page.settle();
  return page.reads.filter((read) => !before.includes(read));
};

const LOAD_LIFECYCLE = 'src/hooks/useLoadLifecycle.ts';

/** The shipped `useLoadLifecycle`, run on `hooks`. */
export const loadLifecycle = (hooks) =>
  make(LOAD_LIFECYCLE, 'useLoadLifecycle', {
    ...hooks,
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => error?.name === 'AbortError'
  });

/** The shipped `useSaveFailure`, run on `hooks`; `notifyError` gets a failure that outlived its pane. */
export const saveFailure = (hooks, notifyError = () => undefined) =>
  make('src/hooks/useSaveFailure.ts', 'useSaveFailure', {
    ...hooks,
    useErrorHandler: () => ({ notifyError })
  });

/**
 * A fresh hook store.
 *
 * @param {{ effects?: boolean }} [options] `effects: false` runs no effect at all, for a test that
 *   starts every read itself and must not start the component's timers.
 * @returns {{ hooks: Record<string, Function>, draw: (body: () => unknown) => unknown,
 *   unmount: () => void }} The hooks to bind in place of React's, a draw that runs the component
 *   body once and then its effects, and the unmount that runs every effect's cleanup.
 */
export const hookStore = ({ effects: runsEffects = true } = {}) => {
  const slots = [];
  let cursor = 0;
  let effects = [];
  const hooks = {
    useState: (initial) => {
      const slot = (slots[cursor++] ??= {
        value: typeof initial === 'function' ? initial() : initial
      });
      return [
        slot.value,
        (next) => {
          slot.value = typeof next === 'function' ? next(slot.value) : next;
        }
      ];
    },
    useRef: (initial) => (slots[cursor++] ??= { current: initial }),
    useMemo: (build, deps) => {
      const slot = (slots[cursor++] ??= {});
      if (!('value' in slot) || changed(slot.deps, deps)) {
        slot.value = build();
        slot.deps = deps;
      }
      return slot.value;
    },
    useCallback: (callback, deps) => {
      const slot = (slots[cursor++] ??= {});
      if (!slot.callback || changed(slot.deps, deps)) {
        slot.callback = callback;
        slot.deps = deps;
      }
      return slot.callback;
    },
    useEffect: (effect, deps) => {
      const slot = (slots[cursor++] ??= {});
      if (runsEffects && (!slot.ran || changed(slot.deps, deps))) {
        slot.ran = true;
        slot.deps = deps;
        effects.push({ slot, effect });
      }
    },
    useId: () => {
      cursor++;
      return 'id';
    },
    // Without a scheduler there is no later render to defer to, so the value is current at once.
    useDeferredValue: (value) => value
  };
  hooks.useLayoutEffect = hooks.useEffect;

  const draw = (body) => {
    cursor = 0;
    effects = [];
    const output = body();
    for (const { slot, effect } of effects) {
      if (typeof slot.cleanup === 'function') slot.cleanup();
      slot.cleanup = effect();
    }
    return output;
  };
  /** Runs every effect's cleanup, as React does when the component leaves the screen. */
  const unmount = () => {
    for (const slot of slots) if (typeof slot?.cleanup === 'function') slot.cleanup();
  };
  return { hooks, draw, unmount };
};

// The `react` a hook compiled to a data URL imports: each hook runs on the store of the component
// being drawn.
export const reactUrl = moduleUrl(`
export const runtime = { hooks: null };
export const useRef = (...args) => runtime.hooks.useRef(...args);
export const useState = (...args) => runtime.hooks.useState(...args);
export const useCallback = (...args) => runtime.hooks.useCallback(...args);
export const useMemo = (...args) => runtime.hooks.useMemo(...args);
export const useEffect = (...args) => runtime.hooks.useEffect(...args);
export const useLayoutEffect = (...args) => runtime.hooks.useLayoutEffect(...args);
export const useSyncExternalStore = (_subscribe, read) => read();
// A stand-in context carries the value its provider would hand down.
export const useContext = (context) => context.value;
// An element is handed back as it was built, so a test reads the props a provider published.
export const createElement = (type, props, ...children) => ({ type, props, children });
export default { createElement };
`);
const { runtime } = await import(reactUrl);
/** A component with its own hook store: `render` draws a body on it, `unmount` runs its cleanups. */
export const createComponent = () => {
  const { hooks, draw, unmount } = hookStore();
  return {
    render(body) {
      runtime.hooks = hooks;
      return draw(body);
    },
    unmount
  };
};

/** A SignalR hub that keeps every handler and hands an event to all of them. */
export const eventHub = () => {
  const handlers = new Map();
  return {
    on: (name, handler) => {
      if (!handlers.has(name)) handlers.set(name, new Set());
      handlers.get(name).add(handler);
    },
    off: (name, handler) => handlers.get(name)?.delete(handler),
    deliver: (name, event) => {
      for (const handler of handlers.get(name) ?? []) handler(event);
    },
    events: () => [...handlers.keys()],
    isConnected: true
  };
};

/**
 * Drops `hub` for one draw of `page` and brings it back, so a reconnect hook on the page fires its
 * read, then lets the page settle.
 */
export const reconnectHub = async (hub, page) => {
  hub.isConnected = false;
  page.drawOnce();
  hub.isConnected = true;
  page.drawOnce();
  await page.settle();
};

const DOWNLOAD_LABELS = 'src/contexts/DownloadAssociationsContext.tsx';

/**
 * The event labels on download rows, mounted for a signed-in account on `socket`, with each label
 * read held as a `heldPage` read.
 *
 * @param {object} socket The hub the provider subscribes on.
 * @param {Record<string, unknown>} [bindings] Imported names to bind beyond the mount's own.
 * @returns {object} The `heldPage` of the provider, and `shown`, which draws it once and returns
 *   what it hands the rows.
 */
export const mountDownloadLabels = (socket, bindings = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const notifyError = () => undefined;
  let page;
  const Labels = make(
    DOWNLOAD_LABELS,
    'DownloadAssociationsProvider',
    withStubs(DOWNLOAD_LABELS, {
      React: { ...React, ...hooks },
      ...hooks,
      DownloadAssociationsContext: { Provider: 'Provider' },
      ApiService: {
        getBatchDownloadEvents: (...args) => page.held('getBatchDownloadEvents')(...args)
      },
      useSignalR: () => socket,
      useAuth: () => ({ authMode: 'authenticated' }),
      useMockMode: () => ({ mockMode: false }),
      useErrorHandler: () => ({ notifyError }),
      useReconnectRefetch: () => undefined,
      ...bindings
    })
  );
  const shown = () => draw(() => Labels({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return { ...page, shown };
};

export const EDGE_HOOK = 'src/hooks/useReconnectRefetch.ts';

const EVICTION_MODE = 'src/hooks/useEvictionMode.ts';

/**
 * The shipped eviction-mode hook on `hooks`, with the shipped reconnect hook.
 *
 * @param {object} options
 * @param {object} options.hooks The hook store's hooks.
 * @param {object} options.hub The SignalR hub the hook subscribes on.
 * @param {EventTarget} options.window The window the in-tab save event is raised on.
 * @param {object} options.api The `ApiService` the hook reads the settings from.
 * @param {boolean} options.mockMode Whether the app runs on generated data.
 * @param {boolean} [options.isAdmin] Whether an account reads the page; false for a guest.
 * @returns {Function} `useEvictionMode`.
 */
export const evictionModeHook = ({ hooks, hub, window, api, mockMode, isAdmin = true }) =>
  make(
    EVICTION_MODE,
    'useEvictionMode',
    withStubs(EVICTION_MODE, {
      ...hooks,
      useSignalR: () => hub,
      useAuth: () => ({ isAdmin }),
      useMockMode: () => ({ mockMode }),
      useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', hooks),
      ApiService: api,
      getErrorMessage: (error) => error.message,
      isAbortError: (error) => error?.name === 'AbortError',
      EVICTION_SETTINGS_CHANGED_EVENT: declaredValue(
        'src/components/features/management/sections/managementStorageKeys.ts',
        'EVICTION_SETTINGS_CHANGED_EVENT'
      ),
      window
    })
  );

/**
 * `file`'s component `name` on its own hook store; `draw(props)` draws it once and `unmount()` runs
 * its effect cleanups.
 */
export const mount = (file, name, bindings) => {
  const store = hookStore();
  const Component = make(file, name, {
    ...withStubs(file, {}),
    React: { ...React, ...store.hooks },
    ...store.hooks,
    useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', store.hooks),
    ...bindings
  });
  return { draw: (props) => store.draw(() => Component(props)), unmount: store.unmount };
};

const SESSION_PREFERENCES = 'src/contexts/SessionPreferencesContext.tsx';

/** The modules the session preferences provider imports that run as they ship. */
const sessionPreferenceModules = () =>
  Promise.all(
    [
      '../src/contexts/SignalRContext/types.ts',
      '../src/utils/pendingPreferences.ts',
      '../src/utils/guestDefaultPreferenceGate.ts',
      '../src/types/userPreferences.ts'
    ].map(async (file) => import(await compileTree(file)))
  );

/**
 * The session preferences provider for the signed-in admin of `sessionId`, or for its guest with
 * `guest: true`, with every preference read held until the test answers it (`reads`, from `heldPage`).
 * A change of a guest default is meant to arrive during a read: no guest default is known before it.
 * `reconnects: true` runs the shipped reconnect hook, so a test that drops `socket.isConnected` and
 * brings it back sees the provider read again. A test signs someone else in by changing `viewer`.
 */
export const mountSessionPreferences = async (
  sessionId,
  { reconnects = false, guest = false } = {}
) => {
  const [signalRTypes, pending, guestGate, preferenceTypes] = await sessionPreferenceModules();
  const { hooks, draw, unmount } = hookStore();
  const socket = eventHub();
  const viewer = { isAdmin: !guest, hasSession: true, sessionId, isLoading: false };
  let page;
  const SessionPreferences = make(
    SESSION_PREFERENCES,
    'SessionPreferencesProvider',
    withStubs(SESSION_PREFERENCES, {
      ...signalRTypes,
      ...pending,
      ...guestGate,
      ...preferenceTypes,
      React: { ...React, ...hooks },
      ...hooks,
      useSignalR: () => socket,
      useAuth: () => viewer,
      useReconnectRefetch: reconnects
        ? make(EDGE_HOOK, 'useReconnectRefetch', hooks)
        : () => undefined,
      ApiService: { getFetchOptions: () => ({}) },
      assertOk: async (response) => response,
      getErrorMessage: (error) => error.message,
      getCachedDefaultGuestPreferences: () => ({}),
      applyDefaultGuestPreferencesChange: () => ({ previous: {} }),
      applyAllowedTimeFormatsChange: () => ({ previous: {} }),
      APP_EVENTS: { PREFERENCE_CHANGED: 'preference-changed' },
      SessionPreferencesContext: { Provider: 'Provider' }
    })
  );
  const shown = () => draw(() => SessionPreferences({ children: null })).props.value;
  page = heldPage(shown, unmount);
  const shipped = globalThis.fetch;
  globalThis.fetch = (url) => page.held('fetch')(String(url));
  return {
    ...page,
    socket,
    viewer,
    shown,
    unmount: () => {
      unmount();
      globalThis.fetch = shipped;
    }
  };
};

const CONFIG = 'src/contexts/ConfigContext.tsx';

export const mountConfigContext = () => {
  const hub = eventHub();
  const requests = [];
  const scheduled = [];
  const fetch = (url, options) =>
    new Promise((resolve, reject) => {
      requests.push({ url: String(url), options, resolve, reject });
    });

  let t = (key) => key;
  const schedule = (fn) => {
    scheduled.push(fn);
  };
  const { draw, unmount } = mount(CONFIG, 'ConfigProvider', {
    useTranslation: () => ({ t }),
    useSignalR: () => hub,
    useTimeoutCallback: () => schedule,
    ConfigContext: { Provider: 'ConfigContext.Provider' },
    DatabaseUpgradeCard: 'DatabaseUpgradeCard',
    StartupErrorCard: 'StartupErrorCard',
    LoadingSpinner: 'LoadingSpinner',
    ApiError,
    isAbortError,
    isErrorWithoutReason,
    ApiService: {
      getFetchOptions: (options) => options,
      handleResponse: async (response) => {
        if (!response.ok) {
          const status = response.status ?? 500;
          const message =
            typeof response.error === 'string' && response.error.trim()
              ? response.error
              : `HTTP ${status}`;
          throw new ApiError({
            message,
            status,
            kind: 'http',
            body: response.body ?? null
          });
        }
        return response.body;
      }
    },
    API_BASE: '/api',
    getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
    setServerTimezone: () => undefined,
    window: { setTimeout: () => 1, clearTimeout: () => undefined },
    fetch
  });

  const render = () => draw({ children: 'app-body' });
  const runScheduled = () => {
    const pending = scheduled.splice(0);
    for (const fn of pending) fn();
  };
  const reconnect = async () => {
    hub.isConnected = false;
    render();
    hub.isConnected = true;
    render();
    await turns(2);
  };

  return {
    hub,
    requests,
    render,
    reconnect,
    runScheduled,
    setTranslator: (next) => {
      t = next;
    },
    unmount
  };
};
