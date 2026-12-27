import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, quietConsole, stubTimeout, turn, turns } from './component-hooks.mjs';
import { errorBlockOn, inert as stub, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Schedules history and Display preferences each show an error block with Retry after a failed
 * read. A read can already be out when the user clicks Retry: a schedule change or a reconnect
 * starts one, and the reconnect case puts the box back on screen at the moment that read starts.
 * Retry then has to show busy until the read that will replace the box settles, in either order
 * of the two steps: the other read first and then the click, or the click first and then the
 * other read.
 *
 * The shipped components, the shipped provider and the shipped error block run here on small hook
 * stores; every other component is a stub, and the test reads the props the Retry button is drawn
 * with, so it does not care whether the component or the error block keeps the busy state.
 */

const SCHEDULE_HISTORY = 'src/components/features/management/schedules/ScheduleHistory.tsx';
const SESSION_PREFERENCES = 'src/contexts/SessionPreferencesContext.tsx';
const DISPLAY_PREFERENCES = 'src/components/features/management/sections/DisplayPreferences.tsx';
const SESSION = 'session-1';
const MESSAGE = 'The read failed';

const Button = stub('Button');

/** The shipped error block on its own hook store, and the Retry buttons a drawn tree holds. */
const errorBlockHarness = () => {
  // The error block's own effects never ran here, and the test reads only the props it draws.
  const blockStore = hookStore({ effects: false });
  const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });
  const retryButtons = (tree) => {
    const found = [];
    const walk = (node) => {
      if (Array.isArray(node)) {
        node.forEach(walk);
        return;
      }
      if (!React.isValidElement(node)) return;
      if (node.type === ErrorBlock) {
        walk(blockStore.draw(() => ErrorBlock(node.props)));
        return;
      }
      if (node.type === Button && node.props.children === 'common.retry') found.push(node.props);
      Object.values(node.props).forEach(walk);
    };
    walk(tree);
    return found;
  };
  return { ErrorBlock, retryButtons };
};

/** Reads the test answers when it chooses; an aborted one rejects the way `fetch` does. */
const heldReads = () => {
  const out = [];
  const start = (signal) =>
    new Promise((_, reject) => {
      const read = { fail: (message) => reject(new Error(message)), aborted: false };
      signal?.addEventListener('abort', () => {
        read.aborted = true;
        reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
      });
      out.push(read);
    });
  /** The newest read still out. */
  const newest = () => out.filter((read) => !read.aborted).at(-1);
  return { start, newest };
};

/** Schedules history, its schedule-change broadcast and its reconnect read. */
const mountScheduleHistory = () => {
  const reads = heldReads();
  const block = errorBlockHarness();
  const store = hookStore();
  const handlers = {};
  let reconnect = () => undefined;
  const ScheduleHistory = make(SCHEDULE_HISTORY, 'ScheduleHistory', {
    ...withStubs(SCHEDULE_HISTORY, {}),
    React: { ...React, ...store.hooks },
    ...store.hooks,
    useTranslation: () => ({ t: (key) => key, i18n: { exists: () => false } }),
    useSignalR: () => ({
      on: (name, handler) => {
        handlers[name] = handler;
      },
      off: () => undefined,
      isConnected: true
    }),
    useReconnectRefetch: (_isConnected, onReconnect) => {
      reconnect = onReconnect;
    },
    ApiService: { getScheduleHistory: (_query, signal) => reads.start(signal) },
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => error?.name === 'AbortError',
    formatCount: (value) => String(value),
    formatWarningCounts: () => ({}),
    rowToggleHandlers: () => ({}),
    formatServiceLabel: (key) => key,
    translateStageKeyMessage: (text) => text,
    VARIANT_BY_STATUS: {},
    SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY: {},
    scheduleTitleKey: () => null,
    SCHEDULED_PREFILL_PLATFORM_TO_SERVICE_KEY: {},
    SCHEDULE_HISTORY_PAGE_SIZE: 20,
    ErrorBlock: block.ErrorBlock
  });
  const retryButtons = () => block.retryButtons(store.draw(() => ScheduleHistory()));
  return {
    reads,
    retryButtons,
    otherReads: {
      'a schedule change broadcast': () => handlers.SchedulesUpdated([]),
      'a reconnect': () => reconnect()
    }
  };
};

/** Display preferences under the shipped session preferences provider, and its reconnect read. */
const mountDisplayPreferences = () => {
  const reads = heldReads();
  globalThis.fetch = (_url, options) => reads.start(options?.signal);
  const block = errorBlockHarness();
  const preferencesStore = hookStore();
  let reconnect = () => undefined;
  const SessionPreferences = make(SESSION_PREFERENCES, 'SessionPreferencesProvider', {
    ...withStubs(SESSION_PREFERENCES, {}),
    React: { ...React, ...preferencesStore.hooks },
    ...preferencesStore.hooks,
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useAuth: () => ({ isAdmin: true, hasSession: true, sessionId: SESSION, isLoading: false }),
    useReconnectRefetch: (_isConnected, onReconnect) => {
      reconnect = onReconnect;
    },
    ApiService: { getFetchOptions: (options) => options ?? {} },
    assertOk: async () => undefined,
    getErrorMessage: (error) => error.message,
    SessionPreferencesContext: { Provider: stub('SessionPreferencesContext') }
  });
  let preferences = null;
  // The page's own effects never ran here; the provider above it starts every read.
  const pageStore = hookStore({ effects: false });
  const DisplayPreferences = make(DISPLAY_PREFERENCES, 'DisplayPreferences', {
    ...withStubs(DISPLAY_PREFERENCES, {}),
    React: { ...React, ...pageStore.hooks },
    ...pageStore.hooks,
    useTranslation: () => ({ t: (key) => key }),
    useSessionPreferences: () => preferences,
    useErrorHandler: () => ({ notifyError: () => undefined }),
    APP_EVENTS: { PREFERENCE_CHANGED: 'preference-changed' },
    ErrorBlock: block.ErrorBlock
  });
  const retryButtons = () => {
    preferences = preferencesStore.draw(() => SessionPreferences({ children: null })).props.value;
    return block.retryButtons(pageStore.draw(() => DisplayPreferences()));
  };
  return { reads, retryButtons, otherReads: { 'a reconnect': () => reconnect() } };
};

/** Each page, and the reads other than Retry that can already be out on it. */
const PAGES = {
  'Schedules history': {
    mount: mountScheduleHistory,
    otherReads: ['a schedule change broadcast', 'a reconnect']
  },
  'Display preferences': { mount: mountDisplayPreferences, otherReads: ['a reconnect'] }
};

for (const [page, { mount, otherReads }] of Object.entries(PAGES)) {
  for (const otherRead of otherReads) {
    for (const order of ['the other read, then the click', 'the click, then the other read']) {
      test(`on ${page}, Retry shows busy until the read settles when ${otherRead} and the click come in the order ${order}`, async () => {
        const originalError = console.error;
        const originalFetch = globalThis.fetch;
        console.error = () => undefined;
        try {
          const view = mount();
          view.retryButtons();
          await turn();
          view.reads.newest().fail(MESSAGE);
          await turn();
          await turn();

          const [failed] = view.retryButtons();
          assert.ok(failed, `a failed read on ${page} draws no Retry button`);
          assert.ok(!failed.loading, 'Retry shows busy before it was clicked');

          const steps = {
            other: () => view.otherReads[otherRead](),
            click: () => view.retryButtons()[0].onClick()
          };
          const sequence =
            order === 'the other read, then the click' ? ['other', 'click'] : ['click', 'other'];
          for (const step of sequence) {
            steps[step]();
            await turn();
          }
          await turn();

          const [running] = view.retryButtons();
          assert.ok(
            running,
            `clicking Retry on ${page} removes the Retry button while a read is out`
          );
          assert.ok(view.reads.newest(), `no read is out on ${page} after ${otherRead} and Retry`);
          assert.equal(
            running.loading,
            true,
            `on ${page}, after ${order} (${otherRead}), the Retry button is drawn with loading ${String(running.loading)} while the read that will replace the box is still out`
          );

          const replaced = view.reads.newest();
          replaced.fail(MESSAGE);
          await turn();
          await turn();
          await turn();
          if (view.reads.newest() !== replaced) {
            const [queued] = view.retryButtons();
            assert.equal(
              queued?.loading,
              true,
              `Retry on ${page} stopped showing busy before the queued read settled`
            );
            view.reads.newest().fail(MESSAGE);
            await turn();
            await turn();
            await turn();
          }
          const [again] = view.retryButtons();
          assert.ok(again, `a read that failed again on ${page} draws no Retry button`);
          assert.ok(
            !again.loading,
            `Retry on ${page} still shows busy after the read failed again`
          );
        } finally {
          console.error = originalError;
          globalThis.fetch = originalFetch;
        }
      });
    }
  }
}

// A Retry, and a read after a change, wait for the read already out, so a read nothing answers
// would keep Display preferences busy for as long as the tab lives. Its deadline ends it.
test('on Display preferences, a read nothing answers ends by its deadline and Retry stops showing busy', async (t) => {
  const { controllers: deadlines } = stubTimeout(t);
  const originalFetch = globalThis.fetch;
  try {
    await quietConsole(async () => {
      const view = mountDisplayPreferences();
      view.retryButtons();
      await turn();
      view.reads.newest().fail(MESSAGE);
      await turns(2);

      view.retryButtons()[0].onClick();
      await turns(2);
      const [running] = view.retryButtons();
      assert.equal(running?.loading, true, 'Retry does not show busy while its read is out');

      for (const deadline of deadlines)
        deadline.abort(new DOMException('The operation timed out.', 'TimeoutError'));
      await turns(3);
      const [after] = view.retryButtons();
      assert.ok(after, 'a read that ran out of time draws no Retry button');
      assert.ok(
        !after.loading,
        'Retry on Display preferences still shows busy after its read ran out of time'
      );
    });
  } finally {
    globalThis.fetch = originalFetch;
  }
});
