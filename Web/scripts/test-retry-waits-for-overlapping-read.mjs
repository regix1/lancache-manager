import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { eventHub, hookStore, quietConsole, saveFailure, turn, turns } from './component-hooks.mjs';
import {
  elementsIn,
  errorBlockOn,
  featureTree,
  inert,
  newestReadOn,
  withStubs
} from './component-tree.mjs';
import { failedWith } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import {
  DEFAULT_PREFERENCES,
  PREFILL_SERVICES,
  prefillServiceRecord
} from './session-preferences-pane.mjs';
import { reply } from './sign-out-auth-service.mjs';
import { compileTree, declaredValue, make, moduleUrl } from './transpile-module.mjs';

/**
 * When a user clicks Retry on an error box and a reconnect or broadcast starts a newer read before
 * Retry's read ends, Retry stays busy until the newest read finishes. A sign-out while Retry waits
 * on the events read ends its wait instead of hanging forever.
 */

const GUEST_PREFS_HOOK = 'src/hooks/useDefaultGuestPreferences.ts';
const SESSION_PREFS = 'src/components/features/user/SessionPreferences.tsx';
const EVENT_CONTEXT = 'src/contexts/EventContext.tsx';
const GUEST_PREFS_ERROR = 'user.guest.errors.loadPreferences';
const PREFILL_SETTINGS_ERROR = 'prefill.errors.failedLoadSettings';

const { changeFailure, getErrorMessage, isUnansweredError } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

/** Loads an isolated instance of `useDefaultGuestPreferences` with its own module cache. */
const guestPrefsHarness = () => {
  const env = {
    hooks: null,
    connectionId: 'conn-1',
    reads: [],
    notifications: [],
    reconnectCallbacks: new Map(),
    instance: null
  };
  const dispatch =
    (name) =>
    (...args) =>
      env.hooks[name](...args);
  const module = make(GUEST_PREFS_HOOK, '{ useDefaultGuestPreferences }', {
    useState: dispatch('useState'),
    useEffect: dispatch('useEffect'),
    useCallback: dispatch('useCallback'),
    useRef: dispatch('useRef'),
    useMemo: dispatch('useMemo'),
    ApiService: { getFetchOptions: () => ({}) },
    assertOk: async (response) => {
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
    },
    getErrorMessage: (error) => error.message,
    useAuth: () => ({ hasSession: true, isLoading: false }),
    useSignalR: () => ({ isConnected: true, connectionId: env.connectionId }),
    useReconnectRefetch: (_connected, callback) => {
      env.reconnectCallbacks.set(env.instance, callback);
    },
    useErrorHandler: () => ({
      notifyError: (message, err) => env.notifications.push({ message, error: err.message })
    }),
    TIME_SETTING_VALUES: declaredValue(
      'src/contexts/TimezoneContext.types.ts',
      'TIME_SETTING_VALUES'
    ),
    CLOCK_KEYS: declaredValue('src/types/userPreferences.ts', 'CLOCK_KEYS'),
    fetch: () => {
      const gate = deferred();
      env.reads.push(gate);
      return gate.promise;
    }
  });
  const mount = () => {
    const store = hookStore();
    const instance = {};
    instance.read = () => {
      env.hooks = store.hooks;
      env.instance = instance;
      const result = store.draw(() => module.useDefaultGuestPreferences());
      env.hooks = null;
      return result;
    };
    instance.read();
    return { instance, unmount: () => store.unmount() };
  };
  const reconnect = (instances) => {
    env.connectionId = `conn-${Number(env.connectionId.split('-')[1]) + 1}`;
    for (const item of instances) item.instance.read();
    for (const item of instances) env.reconnectCallbacks.get(item.instance)();
  };
  return { env, mount, reconnect };
};

test('guest defaults reload stays pending until a queued reconnect read ends and swallows the newer read error', async () => {
  await quietConsole(async () => {
    const harness = guestPrefsHarness();
    const consumer = harness.mount();
    await turns(5);
    assert.equal(harness.env.reads.length, 1);
    harness.env.reads.shift().resolve(reply(500, {}));
    await turns(8);
    assert.equal(consumer.instance.read().error, 'HTTP 500');

    // Click Retry, then reconnect so a second read chains behind the first.
    let retryDone = false;
    let retryRejected = false;
    const retryPromise = consumer.instance
      .read()
      .reload()
      .then(
        () => {
          retryDone = true;
        },
        () => {
          retryRejected = true;
          retryDone = true;
        }
      );
    await turns(4);
    assert.equal(harness.env.reads.length, 1, 'Retry read is out');

    harness.reconnect([consumer]);
    await turns(4);

    // Fail the Retry read; the reconnect read now starts and is still running.
    harness.env.reads.shift().resolve(reply(500, {}));
    await turns(8);
    assert.equal(harness.env.reads.length, 1, 'queued reconnect read is now out');
    assert.equal(
      retryDone,
      false,
      'reload resolved while the newer reconnect read was still running'
    );

    const notificationsBefore = harness.env.notifications.length;
    harness.env.reads.shift().resolve(reply(502, {}));
    await retryPromise;
    await turns(4);
    assert.equal(retryDone, true, 'reload settles once the newer read finishes');
    assert.equal(retryRejected, false, 'reload swallows the newer read error');
    assert.equal(consumer.instance.read().error, 'HTTP 502');
    assert.equal(
      harness.env.notifications.length - notificationsBefore,
      1,
      'only the newer read caller reports its error'
    );
    consumer.unmount();
  });
});

test('SessionPreferences Retry stays busy while a reconnect guest defaults read replaces Retry', async () => {
  await quietConsole(async () => {
    const store = hookStore();
    const blockStore = hookStore();
    const Button = inert('Button');
    const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });
    const hub = eventHub();
    let reconnect = () => undefined;
    let connectionId = 'conn-1';
    const reads = [];
    const useDefaultGuestPreferences = make(GUEST_PREFS_HOOK, 'useDefaultGuestPreferences', {
      ...store.hooks,
      ApiService: { getFetchOptions: () => ({}) },
      assertOk: async (response) => {
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
      },
      getErrorMessage: (error) => error.message,
      useAuth: () => ({ hasSession: true, isLoading: false }),
      useSignalR: () => ({ isConnected: true, connectionId }),
      useReconnectRefetch: (_connected, callback) => {
        reconnect = callback;
      },
      useErrorHandler: () => ({ notifyError: () => undefined }),
      TIME_SETTING_VALUES: declaredValue(
        'src/contexts/TimezoneContext.types.ts',
        'TIME_SETTING_VALUES'
      ),
      CLOCK_KEYS: declaredValue('src/types/userPreferences.ts', 'CLOCK_KEYS'),
      fetch: () => {
        const gate = deferred();
        reads.push(gate);
        return gate.promise;
      }
    });
    const { Root: Pane } = await featureTree(SESSION_PREFS, 'SessionPreferences', {
      React: { ...React, ...store.hooks },
      ...store.hooks,
      useSyncExternalStore: store.hooks.useSyncExternalStore ?? ((_s, read) => read()),
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => hub,
      useReconnectRefetch: () => undefined,
      useActiveExpiry: make('src/hooks/useActiveExpiry.ts', 'useActiveExpiry', store.hooks),
      useSessionPreferences: () => ({ getSessionPreferences: () => null }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useSaveFailure: saveFailure(store.hooks, () => undefined),
      useDefaultGuestPreferences,
      useAuth: () => ({ sessionType: 'admin' }),
      useRefreshRate: () => ({
        systemRate: 'STANDARD',
        error: null,
        reload: async () => undefined
      }),
      changeFailure,
      getErrorMessage,
      isUnansweredError,
      failedWith,
      assertOk: async () => undefined,
      isAccountHolder: (sessionType) => sessionType === 'admin' || sessionType === 'user',
      ApiService: {
        getSessionPreferences: async () => ({ ...DEFAULT_PREFERENCES })
      },
      themeService: {},
      DEFAULT_PREFERENCES,
      PREFILL_SERVICES,
      prefillServiceRecord,
      ErrorBlock,
      Button
    });
    const props = {
      session: { id: 'admin-1', sessionType: 'admin', isCurrentSession: false },
      availableThemes: [],
      defaultGuestTheme: 'dark-default',
      defaultGuestRefreshRate: 'STANDARD',
      guestRefreshRateLocked: false,
      guestDefaultsLoaded: true,
      guestThreadDefaults: {
        values: prefillServiceRecord(() => null),
        error: null,
        retrying: false,
        retry: async () => undefined
      }
    };
    const draw = () => store.draw(() => Pane(props));
    const settle = async () => {
      for (let step = 0; step < 8; step += 1) {
        await turn();
        draw();
      }
    };
    const retryButton = () => {
      const box = elementsIn(draw()).find(
        (element) => element.type === ErrorBlock && element.props.title === GUEST_PREFS_ERROR
      );
      if (!box) return null;
      const drawn = blockStore.draw(() => ErrorBlock(box.props));
      return elementsIn(drawn).find(
        (element) => element.type === Button && element.props.children === 'common.retry'
      )?.props;
    };

    await settle();
    reads.shift().resolve(reply(500, {}));
    await settle();
    assert.ok(retryButton(), 'failed guest prefs read shows Retry');

    retryButton().onClick();
    await settle();
    connectionId = 'conn-2';
    draw();
    reconnect();
    await settle();

    reads.shift().resolve(reply(500, {}));
    await settle();
    assert.equal(
      retryButton()?.loading,
      true,
      'Retry button must stay busy while the reconnect read runs'
    );

    reads.shift().resolve(reply(502, {}));
    await settle();
    assert.equal(
      retryButton()?.loading,
      false,
      'Retry button becomes idle once the reconnect read ends'
    );
    blockStore.unmount();
    store.unmount();
  });
});

test('PrefillPanel settings Retry stays busy while a newer broadcast read is still out', async () => {
  await quietConsole(async () => {
    const blockStore = hookStore();
    const Button = inert('Button');
    const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });
    const reads = [];
    const page = await mountPanel({
      api: {
        getPrefillDefaults: () => {
          const gate = deferred();
          reads.push(gate);
          return gate.promise;
        }
      },
      bindings: { ErrorBlock, Button }
    });
    const retryButton = () => {
      const box = page
        .drawn()
        .find(
          (element) => element.type === ErrorBlock && element.props.title === PREFILL_SETTINGS_ERROR
        );
      if (!box) return null;
      const drawn = blockStore.draw(() => ErrorBlock(box.props));
      return elementsIn(drawn).find(
        (element) => element.type === Button && element.props.children === 'common.retry'
      )?.props;
    };

    // Fail the initial read so the settings error box appears.
    reads.shift().reject(new Error('HTTP 500'));
    await page.settle();
    assert.ok(retryButton(), 'failed settings read shows Retry');
    assert.equal(retryButton().loading, false);

    // Click Retry, then deliver a broadcast so a newer read starts while Retry's read is still out.
    retryButton().onClick();
    await page.settle();
    void page.broadcast('PrefillDefaultsChanged');
    await page.settle();
    assert.equal(reads.length, 2, 'Retry and broadcast left two reads out');
    const [retryRead, broadcastRead] = reads.splice(0, 2);

    retryRead.reject(new Error('HTTP 500'));
    await page.settle();
    assert.equal(
      retryButton()?.loading,
      true,
      'Retry must stay busy while the newer broadcast read is still out'
    );

    broadcastRead.reject(new Error('HTTP 502'));
    await page.settle();
    assert.equal(
      retryButton()?.loading,
      false,
      'Retry goes idle once the newer broadcast read settles'
    );

    blockStore.unmount();
    page.unmount();
  });
});

/** Mounts the real EventProvider with held event reads and a switchable auth session. */
const mountEvents = () => {
  const store = hookStore();
  const blockStore = hookStore();
  const hub = eventHub();
  const Button = inert('Button');
  const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });
  const auth = { hasSession: true, authMode: 'authenticated', sessionId: 's1', isLoading: false };
  const reads = [];
  const EventContext = { Provider: inert('EventContextHost') };
  const EventsHost = make(EVENT_CONTEXT, 'EventProvider', {
    ...withStubs(EVENT_CONTEXT, {}),
    React: { ...React, ...store.hooks },
    ...store.hooks,
    EventContext,
    useAuth: () => auth,
    useSignalR: () => hub,
    useTimeFilter: () => ({
      selectedEventIds: [],
      setSelectedEventIds: () => undefined,
      timeRange: 'live',
      setTimeRange: () => undefined
    }),
    useReconnectRefetch: () => undefined,
    useNewestRead: newestReadOn(store.hooks),
    useActiveExpiry: () => null,
    getErrorMessage: (error) => error.message,
    pruneMissingEventIds: (selected) => selected,
    filterActiveEvents: (items) => items,
    nextFutureTimestamp: () => null,
    parseUtcDate: (value) => new Date(value),
    failedResetIncludes: () => false,
    ApiService: {
      getEvents: () => {
        const gate = deferred();
        reads.push(gate);
        return gate.promise;
      },
      getActiveEvents: async () => []
    }
  });
  const value = () => store.draw(() => EventsHost({ children: null })).props.value;
  const settle = async () => {
    for (let step = 0; step < 8; step += 1) {
      await turn();
      value();
    }
  };
  return {
    auth,
    hub,
    reads,
    value,
    settle,
    blockStore,
    ErrorBlock,
    Button,
    unmount: () => {
      blockStore.unmount();
      store.unmount();
    }
  };
};

test('EventContext refreshEvents keeps Retry busy across overlapping reads and ends on sign-out', async () => {
  await quietConsole(async () => {
    // 1. Overlapping reads (three deep): Retry waits until the newest finishes.
    const events = mountEvents();
    await events.settle();
    events.reads.shift().reject(new Error('HTTP 500'));
    await events.settle();
    assert.equal(events.value().error, 'HTTP 500');

    const drawErrorBlock = () =>
      events.blockStore.draw(() =>
        events.ErrorBlock({
          title: 'events.errors.fetchFailed',
          message: events.value().error,
          retryLabel: 'common.retry',
          onRetry: events.value().refreshEvents
        })
      );
    const retryButton = () =>
      elementsIn(drawErrorBlock()).find(
        (element) => element.type === events.Button && element.props.children === 'common.retry'
      )?.props;

    retryButton().onClick();
    await events.settle();
    events.hub.deliver('EventCreated', {});
    await events.settle();
    assert.equal(events.reads.length, 2, 'Retry and push left two reads out');
    const [retryRead, secondRead] = events.reads.splice(0, 2);

    retryRead.reject(new Error('HTTP 500'));
    await events.settle();
    assert.equal(
      retryButton()?.loading,
      true,
      'events Retry must stay busy when a push read replaces it'
    );

    events.hub.deliver('EventUpdated', {});
    await events.settle();
    const [thirdRead] = events.reads.splice(0, 1);
    secondRead.reject(new Error('HTTP 502'));
    await events.settle();
    assert.equal(
      retryButton()?.loading,
      true,
      'events Retry must stay busy until the third chained read finishes'
    );

    thirdRead.resolve([]);
    await events.settle();
    assert.equal(events.value().error, null, 'error clears after the newest read answers');
    assert.equal(retryButton()?.loading, false, 'events Retry goes idle after the newest read');

    // 2. Sign-out while Retry waits on a superseded read: Retry settles once its own read returns.
    let settledAfterSignOut = false;
    const retryCall = events
      .value()
      .refreshEvents()
      .then(() => {
        settledAfterSignOut = true;
      });
    await events.settle();
    const [beforeSignOut] = events.reads.splice(0, 1);
    events.hub.deliver('EventCreated', {});
    await events.settle();
    const [stillHanging] = events.reads.splice(0, 1);
    assert.ok(stillHanging, 'second read is still pending');

    events.auth.hasSession = false;
    events.auth.authMode = 'unauthenticated';
    events.auth.sessionId = null;
    await events.settle();

    beforeSignOut.reject(new Error('aborted'));
    await retryCall;
    assert.equal(
      settledAfterSignOut,
      true,
      'sign-out ends Retry without waiting for the abandoned read'
    );
    stillHanging.resolve([]);
    await events.settle();

    // 3. Sign-out with only Retry's own read in flight: Retry settles when it returns.
    events.auth.hasSession = true;
    events.auth.authMode = 'authenticated';
    events.auth.sessionId = 's2';
    await events.settle();
    events.reads.shift().resolve([]);
    await events.settle();

    let singleSettled = false;
    const singleRetry = events
      .value()
      .refreshEvents()
      .then(() => {
        singleSettled = true;
      });
    await events.settle();
    const [singleRead] = events.reads.splice(0, 1);
    events.auth.hasSession = false;
    events.auth.authMode = 'unauthenticated';
    events.auth.sessionId = null;
    await events.settle();
    singleRead.reject(new Error('signed out'));
    await singleRetry;
    assert.equal(singleSettled, true, 'single Retry resolves after sign-out');

    events.unmount();
  });
});
