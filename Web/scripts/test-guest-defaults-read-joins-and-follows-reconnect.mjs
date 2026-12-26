import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, turns } from './component-hooks.mjs';
import { declaredValue, make } from './transpile-module.mjs';

// The shipped guest-defaults hook module, run on a faked `fetch` that holds every GET of the
// guest defaults until the test answers it and counts them. Each mounted instance has its own hook
// store; a reconnect is the moment SignalR hands every instance a new connection id and each
// instance's reconnect callback runs, as React runs their effects in one commit.

const HOOK = 'src/hooks/useDefaultGuestPreferences.ts';

const answerBody = (overrides = {}) => ({
  useLocalTimezone: false,
  useUtcTimezone: false,
  use24HourFormat: true,
  sharpCorners: false,
  disableTooltips: false,
  showDatasourceLabels: true,
  showClientNicknames: false,
  allowedTimeFormats: ['server-24h'],
  ...overrides
});

/** A fresh copy of the module with its own module state, and the harness that drives it. */
const harness = () => {
  const env = {
    hooks: null,
    connectionId: 'connection-1',
    reads: [],
    reconnectCallbacks: new Map(),
    instance: null
  };
  const dispatch =
    (name) =>
    (...args) =>
      env.hooks[name](...args);
  const module = make(
    HOOK,
    '{ useDefaultGuestPreferences, applyDefaultGuestPreferencesChange, applyAllowedTimeFormatsChange }',
    {
      useState: dispatch('useState'),
      useEffect: dispatch('useEffect'),
      useCallback: dispatch('useCallback'),
      useRef: dispatch('useRef'),
      useMemo: dispatch('useMemo'),
      ApiService: { getFetchOptions: () => ({}) },
      assertOk: async (response) => {
        if (!response.ok) throw new Error('read refused');
      },
      getErrorMessage: (error) => error.message,
      useAuth: () => ({ hasSession: true, isLoading: false }),
      useSignalR: () => ({ isConnected: true, connectionId: env.connectionId }),
      useReconnectRefetch: (_isConnected, callback) => {
        env.reconnectCallbacks.set(env.instance, callback);
      },
      useErrorHandler: () => ({ notifyError: () => undefined }),
      TIME_SETTING_VALUES: declaredValue(
        'src/contexts/TimezoneContext.types.ts',
        'TIME_SETTING_VALUES'
      ),
      CLOCK_KEYS: declaredValue('src/types/userPreferences.ts', 'CLOCK_KEYS'),
      fetch: (url) => {
        assert.equal(url, '/api/system/default-guest-preferences');
        return new Promise((resolve) => {
          env.reads.push({
            answer: (body) => resolve({ ok: true, json: async () => body }),
            fail: () => resolve({ ok: false, json: async () => ({}) })
          });
        });
      }
    }
  );

  /** Mounts one instance; `read()` draws it again and returns what the hook hands back. */
  const mount = () => {
    const store = hookStore();
    const instance = {};
    instance.read = () => {
      env.hooks = store.hooks;
      env.instance = instance;
      const output = store.draw(() => module.useDefaultGuestPreferences());
      env.hooks = null;
      return output;
    };
    instance.read();
    return instance;
  };

  /** The socket came back on a new connection: every instance redraws, then each one's callback runs. */
  const reconnect = (instances) => {
    env.connectionId = `connection-${Number(env.connectionId.split('-')[1]) + 1}`;
    for (const instance of instances) instance.read();
    for (const instance of instances) env.reconnectCallbacks.get(instance)();
  };

  return { env, module, mount, reconnect };
};

test('instances mounted while the guest defaults are read share one GET', async () => {
  const { env, mount } = harness();
  const first = mount();
  const second = mount();
  await turns(5);
  assert.equal(env.reads.length, 1, 'two instances sent one GET between them');
  env.reads[0].answer(answerBody({ showClientNicknames: true }));
  await turns(10);
  assert.equal(first.read().prefs.showClientNicknames, true);
  assert.equal(second.read().prefs.showClientNicknames, true);
  assert.equal(first.read().loading, false, 'the read ended the loading flag');
});

test('a push that lands while the page-load read is out keeps its value; the other defaults take the answer', async () => {
  const { env, module, mount } = harness();
  const page = mount();
  await turns(5);
  assert.equal(env.reads.length, 1);
  module.applyDefaultGuestPreferencesChange({ key: 'showClientNicknames', value: true });
  module.applyDefaultGuestPreferencesChange({
    key: 'clock',
    clock: { useUtcTimezone: true, useLocalTimezone: false, use24HourFormat: false },
    previousClock: { useUtcTimezone: false, useLocalTimezone: false, use24HourFormat: true }
  });
  module.applyAllowedTimeFormatsChange({ formats: ['utc'] });
  // Built before the pushes reached the server.
  env.reads[0].answer(answerBody({ sharpCorners: true }));
  await turns(10);
  const { prefs, loading } = page.read();
  assert.equal(prefs.showClientNicknames, true, 'the pushed switch stays');
  assert.equal(prefs.useUtcTimezone, true, 'the pushed clock stays');
  assert.equal(prefs.use24HourFormat, false, 'the pushed clock stays');
  assert.deepEqual(prefs.allowedTimeFormats, ['utc'], 'the pushed formats stay');
  assert.equal(prefs.sharpCorners, true, 'a default no push wrote takes the answer');
  assert.equal(loading, false, 'the read ended the loading flag');
});

test('a read sent before the socket dropped never stands in for the reconnect read', async () => {
  const { env, mount, reconnect } = harness();
  const header = mount();
  const list = mount();
  await turns(5);
  assert.equal(env.reads.length, 1, 'the page-load read');
  // The switch is turned off while the socket is down; the page-load read was built before that.
  reconnect([header, list]);
  await turns(5);
  env.reads[0].answer(answerBody({ showClientNicknames: true }));
  await turns(10);
  assert.equal(
    env.reads.length,
    2,
    'one reconnect read for both instances, sent after the older one'
  );
  env.reads[1].answer(answerBody({ showClientNicknames: false }));
  await turns(10);
  assert.equal(
    header.read().prefs.showClientNicknames,
    false,
    'the page ends on the reconnect answer'
  );
  assert.equal(
    list.read().prefs.showClientNicknames,
    false,
    'the page ends on the reconnect answer'
  );
});

test('an instance that mounts after the older read settled joins the reconnect read', async () => {
  const { env, mount, reconnect } = harness();
  const header = mount();
  await turns(5);
  assert.equal(env.reads.length, 1, 'the page-load read');
  reconnect([header]);
  await turns(5);
  // The page-load read fails, so nothing is loaded yet while the reconnect read is out.
  env.reads[0].fail();
  await turns(10);
  assert.equal(env.reads.length, 2, 'the reconnect read is out');
  const late = mount();
  await turns(10);
  assert.equal(env.reads.length, 2, 'the late instance sent no third GET');
  env.reads[1].answer(answerBody({ showClientNicknames: true }));
  await turns(10);
  assert.equal(
    late.read().prefs.showClientNicknames,
    true,
    'the late instance got the reconnect answer'
  );
  assert.equal(late.read().loading, false, 'the late instance stopped loading');
});
