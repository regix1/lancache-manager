import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, loadLifecycle, quietConsole, saveFailure, turn } from './component-hooks.mjs';
import { errorBlockOn, inert as stub, passThrough, withStubs } from './component-tree.mjs';
import { compileToUrl, inert, make } from './transpile-module.mjs';
import {
  dropPendingPreference,
  getPendingValue,
  setPendingPreference,
  subscribe
} from '../src/utils/pendingPreferences.ts';

/**
 * A Retry in an error box stays busy until the read it stands for has answered. Three boxes start
 * that read in a way the box cannot see:
 * - Session preferences: Retry clicked while a switch's save is still being written waits for the
 *   save, and the read runs once the save ends.
 * - Excluded clients and orphaned downloads: both reload on `DownloadsRefresh`, which the server sends
 *   after every log-ingest run that saved rows. A reload that starts while Retry's read is out
 *   replaces that read, so the box keeps waiting on the newer one.
 * - The nickname list (`useLoadLifecycle`): a nickname change raised by the server forces a new load
 *   that replaces the one Retry started or joined, so Retry keeps waiting on the newer load. A
 *   sign-out while Retry waits drops the load, and Retry then stops waiting rather than staying busy.
 *
 * Each shipped component is drawn whole on a small hook store that keeps effect and callback
 * dependencies, every read held until the test answers it, and the shipped error block drawn from its
 * own source with state that lasts as long as its box is drawn, so the busy state is the one its
 * Retry button shows. Imports the test does not bind stand in as inert values.
 */

const SESSION_PREFERENCES = 'src/components/features/user/SessionPreferences.tsx';
const CLIENT_GROUPS = 'src/contexts/ClientGroupContext.tsx';
const CLIENTS = 'src/components/features/management/sections/ClientsSection.tsx';
const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';
const CORRUPTION_HISTORY = 'src/components/features/management/cache/CorruptionScanHistory.tsx';

const { DEFAULT_PREFERENCES } = await import(await compileToUrl('../src/types/userPreferences.ts'));
const { sameStoredValue } = await import(
  await compileToUrl('../src/components/features/user/preferenceDraftUtils.ts')
);

const Button = stub('Button');
const SaveBar = stub('SaveBar');
const ErrorBlockElement = stub('ErrorBlock');

/** Reads the test answers when it chooses, oldest first. */
const heldReads = () => {
  const out = [];
  const start = () =>
    new Promise((resolve, reject) => {
      out.push({ succeed: resolve, fail: (message) => reject(new Error(message)) });
    });
  return { start, out };
};

/** Every element in a drawn tree, children and element-valued props included. */
const elementsOf = (tree) => {
  const found = [];
  const seen = new Set();
  const walk = (node) => {
    if (node === null || typeof node !== 'object' || seen.has(node)) return;
    seen.add(node);
    if (Array.isArray(node)) {
      node.forEach(walk);
      return;
    }
    if (!React.isValidElement(node)) return;
    found.push(node);
    Object.values(node.props).forEach(walk);
  };
  walk(tree);
  return found;
};

/**
 * Mounts `name` from `path` with the test's live connection, held debounce and bindings.
 *
 * @returns {{ tree: () => unknown, retry: () => object | null, deliver: (eventName: string) => void,
 *   fireDebounced: () => void, settle: () => Promise<void> }} The component drawn now; the Retry the
 *   error box titled `boxTitle` draws now, or null when no such box is drawn; a server event
 *   delivered to the component; the debounced reloads it scheduled, run now; a wait for pending work.
 */
const mountWhole = (path, name, boxTitle, props, bindings) => {
  const store = hookStore();
  const handlers = new Map();
  const debounced = [];
  const signalR = {
    on: (eventName, handler) => {
      handlers.set(eventName, [...(handlers.get(eventName) ?? []), handler]);
    },
    off: (eventName, handler) => {
      handlers.set(
        eventName,
        (handlers.get(eventName) ?? []).filter((registered) => registered !== handler)
      );
    },
    isConnected: true
  };
  const scheduleDebounced = (callback) => {
    debounced.push(callback);
  };
  const translation = { t: (key) => key, i18n: { exists: () => false, language: 'en' } };
  const Component = make(
    path,
    name,
    withStubs(
      path,
      {
        React: { ...React, ...store.hooks },
        ...store.hooks,
        useTranslation: () => translation,
        useSignalR: () => signalR,
        useTimeoutCallback: () => scheduleDebounced,
        useReconnectRefetch: () => undefined,
        getErrorMessage: (error) => error.message,
        isAbortError: (error) => error?.name === 'AbortError',
        ErrorBlock: ErrorBlockElement,
        Button,
        ...(typeof bindings === 'function' ? bindings(store.hooks) : bindings)
      },
      () => inert()
    )
  );

  // The error block drawn in the box, with its own state while the box stays drawn.
  let block = null;
  const tree = () => store.draw(() => Component(props));
  const retry = () => {
    const box = elementsOf(tree()).find(
      (element) => element.type === ErrorBlockElement && element.props.title === boxTitle
    );
    if (!box) {
      block = null;
      return null;
    }
    if (!block) {
      const blockStore = hookStore();
      block = { blockStore, component: errorBlockOn(blockStore.hooks, { Button }) };
    }
    const drawn = block.blockStore.draw(() => block.component(box.props));
    return (
      elementsOf(drawn).find(
        (element) => element.type === Button && element.props.children === 'common.retry'
      )?.props ?? null
    );
  };
  const settle = async () => {
    for (let step = 0; step < 8; step += 1) {
      await turn();
      retry();
    }
  };
  return {
    tree,
    retry,
    settle,
    deliver: (eventName) => (handlers.get(eventName) ?? []).forEach((handler) => handler({})),
    fireDebounced: () => debounced.splice(0).forEach((callback) => callback())
  };
};

/** Clicks a drawn Retry the way a browser does: a busy button is disabled, so it takes no click. */
const click = (retry) => {
  if (!retry.loading) retry.onClick();
};

/** Every other service call of a component: held forever, so nothing else it starts answers. */
const quietApi = (overrides) =>
  new Proxy(overrides, {
    get: (target, key) => (key in target ? target[key] : () => new Promise(() => undefined))
  });

test('session preferences: a Retry clicked while a switch is saving stays busy until its read answers', async () => {
  await quietConsole(async () => {
    const reads = heldReads();
    const writes = heldReads();
    const pane = mountWhole(
      SESSION_PREFERENCES,
      'SessionPreferences',
      'user.panes.prefs.loadFailed',
      {
        session: { id: 'session-1', sessionType: 'user', isCurrentSession: false },
        availableThemes: [],
        defaultGuestTheme: 'dark-default',
        defaultGuestRefreshRate: 'STANDARD',
        guestDefaultsLoaded: true
      },
      (hooks) => ({
        DEFAULT_PREFERENCES,
        sameStoredValue,
        useSyncExternalStore: (_subscribe, read) => read(),
        getPendingValue,
        setPendingPreference,
        dropPendingPreference,
        subscribe,
        PREFILL_SERVICES: [],
        prefillServiceRecord: () => ({}),
        refreshRateOptions: [],
        useErrorHandler: () => ({ notifyError: () => undefined }),
        useSaveFailure: saveFailure(hooks),
        useDefaultGuestPreferences: () => ({ prefs: { allowedTimeFormats: [] } }),
        useSessionPreferences: () => ({ getSessionPreferences: () => null }),
        SaveBar,
        ApiService: quietApi({
          getSessionPreferences: reads.start,
          updateSessionPreference: writes.start,
          setSessionRefreshRate: writes.start
        })
      })
    );

    // The rows load, then a reload the server pushed fails, so the error box shows above them.
    await pane.settle();
    reads.out.shift().succeed({ ...DEFAULT_PREFERENCES });
    await pane.settle();
    pane.deliver('UserPreferencesReset');
    await pane.settle();
    reads.out.shift().fail('The read failed');
    await pane.settle();
    assert.ok(pane.retry(), 'the failed reload draws no Retry');

    // A switch is flipped and saved; its per-key write is held.
    const sharpCorners = elementsOf(pane.tree()).find(
      (element) =>
        typeof element.props.onChange === 'function' &&
        String(element.props.onChange).includes("'sharpCorners'")
    );
    assert.ok(sharpCorners, 'the pane draws no sharp corners switch');
    sharpCorners.props.onChange('on');
    await pane.settle();
    const save = elementsOf(pane.tree()).find(
      (element) => element.type === SaveBar && element.props.label === 'common.save'
    );
    assert.ok(save, 'the pane draws no Save button');
    save.props.onSave();
    await pane.settle();
    assert.equal(writes.out.length, 1, 'the switch save is not being written');

    // Retry while the save is still being written.
    click(pane.retry());
    await pane.settle();
    const whileSaving = pane.retry();
    assert.ok(whileSaving, 'the error box went away before its read answered');
    assert.equal(
      whileSaving.loading,
      true,
      `Retry clicked while a switch was saving is drawn with loading ${String(whileSaving.loading)}, though the read it stands for has not run yet`
    );
  });
});

const NEWER_FIRST = 'the DownloadsRefresh read answers first, then the Retry read';
const RETRY_FIRST = 'the Retry read answers first, then the DownloadsRefresh read';

/**
 * Fails the first read, clicks Retry, lets `DownloadsRefresh` start a reload during it, and answers
 * the two reads in the order `order` ends with. Returns what was wrong with the Retry on the way.
 */
const retryDuringDownloadsRefresh = async (mount, reads, answer, order) => {
  const section = mount();
  await section.settle();
  reads.out.shift().fail('The read failed');
  await section.settle();
  const failed = section.retry();
  assert.ok(failed, `${order}: the failed read draws no Retry`);

  click(failed);
  await section.settle();
  section.deliver('DownloadsRefresh');
  section.fireDebounced();
  await section.settle();
  assert.equal(
    reads.out.length,
    2,
    `${order}: Retry and DownloadsRefresh did not leave two reads out`
  );
  const [retryRead, refreshRead] = reads.out.splice(0, 2);

  const wrong = [];
  const retryAnswersFirst = order.endsWith(RETRY_FIRST);
  const first = retryAnswersFirst ? retryRead : refreshRead;
  const second = retryAnswersFirst ? refreshRead : retryRead;
  first.succeed(answer);
  await section.settle();
  const between = section.retry();
  if (between && !between.loading)
    wrong.push(`${order}: with one read still out, Retry is drawn as not busy`);
  second.succeed(answer);
  await section.settle();
  return wrong;
};

test('excluded clients and orphaned downloads: Retry stays busy when DownloadsRefresh lands during its read', async () => {
  await quietConsole(async () => {
    const wrong = [];
    for (const order of [RETRY_FIRST, NEWER_FIRST]) {
      const exclusionReads = heldReads();
      wrong.push(
        ...(await retryDuringDownloadsRefresh(
          () =>
            mountWhole(
              CLIENTS,
              'ClientsSection',
              'management.sections.clients.errors.failedToLoadExcluded',
              {
                isAdmin: true,
                authMode: 'authenticated',
                mockMode: false,
                onError: () => undefined,
                onSuccess: () => undefined
              },
              {
                ApiService: quietApi({ getStatsExclusions: exclusionReads.start }),
                // The nicknames and the known addresses have loaded; only the rule list fails.
                useClientGroups: () => ({
                  clientGroups: [],
                  loading: false,
                  error: null,
                  deleteClientGroup: async () => undefined,
                  refreshGroups: async () => undefined
                }),
                useKnownClientIps: () => ({ clientIps: [], loading: false, error: null })
              }
            ),
          exclusionReads,
          { rules: [] },
          `excluded clients, ${order}`
        ))
      );

      const orphanedReads = heldReads();
      wrong.push(
        ...(await retryDuringDownloadsRefresh(
          () =>
            mountWhole(
              STORAGE,
              'StorageSectionContent',
              'management.sections.data.orphanedDownloadsLoadError',
              {
                isAdmin: true,
                authMode: 'authenticated',
                mockMode: false,
                gameCacheRefreshKey: 0,
                onError: () => undefined,
                onSuccess: () => undefined,
                onDataRefresh: () => undefined
              },
              {
                ApiService: quietApi({ getOrphanedDownloads: orphanedReads.start }),
                useSectionExpanded: (_key, initial) => [initial, () => undefined]
              }
            ),
          orphanedReads,
          { groups: [] },
          `orphaned downloads, ${order}`
        ))
      );
    }

    assert.deepEqual(
      wrong,
      [],
      `a reload DownloadsRefresh started ended the Retry's busy state early: ${wrong.join('; ')}`
    );
  });
});

const RETRY_STARTS_THE_LOAD = 'Retry starts the load, then a nickname change forces another';
const RETRY_JOINS_THE_LOAD =
  'a nickname change forces a load, Retry joins it, then a second change forces another';
const SIGN_OUT_WHILE_WAITING = 'Retry joins a forced load, then the viewer signs out';

/** The nickname list for a signed-in viewer, its reads held until answered and dropped on abort. */
const mountNicknames = () => {
  const reads = [];
  const auth = { authMode: 'authenticated', isLoading: false };
  const managerLoading = {
    isLoading: false,
    beginLoad: () => undefined,
    markLoaded: () => undefined,
    markFailed: () => undefined,
    clearLoaded: () => undefined
  };
  const heldGroupsRead = (signal) =>
    new Promise((resolve, reject) => {
      const read = { succeed: resolve, fail: (message) => reject(new Error(message)) };
      reads.push(read);
      signal?.addEventListener('abort', () => {
        reads.splice(reads.indexOf(read), 1);
        reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
      });
    });
  const bindings = (hooks) => ({
    useAuth: () => auth,
    useMockMode: () => ({ mockMode: false }),
    useManagerLoading: () => managerLoading,
    ClientGroupContext: { Provider: stub('ClientGroupContext') },
    useLoadLifecycle: loadLifecycle(hooks),
    ApiService: quietApi({ getClientGroups: heldGroupsRead })
  });
  const list = mountWhole(CLIENT_GROUPS, 'ClientGroupProvider', null, {}, bindings);
  return { list, reads, auth, value: () => list.tree().props.value };
};

/** Clicks the nickname list's Retry; the returned flag reads whether its busy state has ended. */
const clickNicknameRetry = (nicknames) => {
  let ended = false;
  void nicknames
    .value()
    .refreshGroups()
    .finally(() => {
      ended = true;
    });
  return () => ended;
};

test('nickname list: a Retry stays busy until the newest load ends, and a sign-out ends its wait', async () => {
  await quietConsole(async () => {
    const wrong = [];
    for (const order of [RETRY_STARTS_THE_LOAD, RETRY_JOINS_THE_LOAD, SIGN_OUT_WHILE_WAITING]) {
      const nicknames = mountNicknames();
      await nicknames.list.settle();
      nicknames.reads.shift().fail('The read failed');
      await nicknames.list.settle();
      assert.equal(
        nicknames.value().error,
        'The read failed',
        `${order}: the failed read shows no error`
      );

      const forceLoad = async () => {
        nicknames.list.deliver('ClientGroupUpdated');
        nicknames.list.fireDebounced();
        await nicknames.list.settle();
      };
      let retryEnded;
      if (order === RETRY_STARTS_THE_LOAD) {
        retryEnded = clickNicknameRetry(nicknames);
        await nicknames.list.settle();
        await forceLoad();
      } else {
        await forceLoad();
        retryEnded = clickNicknameRetry(nicknames);
        await nicknames.list.settle();
        if (order === RETRY_JOINS_THE_LOAD) await forceLoad();
      }

      if (order === SIGN_OUT_WHILE_WAITING) {
        nicknames.auth.authMode = 'unauthenticated';
        await nicknames.list.settle();
        if (!retryEnded())
          wrong.push(`${order}: Retry is still busy after the sign-out dropped its load`);
        continue;
      }

      assert.equal(nicknames.reads.length, 1, `${order}: more than the newest load is still out`);
      if (retryEnded())
        wrong.push(`${order}: Retry stopped being busy while the newest load is out`);
      nicknames.reads.shift().succeed([]);
      await nicknames.list.settle();
      if (!retryEnded()) wrong.push(`${order}: Retry is still busy after the newest load ended`);
    }

    assert.deepEqual(
      wrong,
      [],
      `the nickname list's Retry does not follow the newest load: ${wrong.join('; ')}`
    );
  });
});

test('corruption scan history: Retry stays busy when refreshKey starts a newer read', async () => {
  await quietConsole(async () => {
    const reads = heldReads();
    const errorHandler = { notifyError: () => undefined };
    const successNotifier = { notifySuccess: () => undefined };
    const props = {
      authMode: 'authenticated',
      mockMode: false,
      refreshKey: 0,
      deletionLocked: false,
      onCurrentSnapshotDeleted: () => undefined
    };
    const history = mountWhole(
      CORRUPTION_HISTORY,
      'CorruptionScanHistory',
      'management.corruption.history.loadError',
      props,
      {
        useErrorHandler: () => errorHandler,
        useNotifySuccess: () => successNotifier,
        validateCorruptionScanHistory: (response) => response,
        AccordionSection: passThrough,
        HeldHeight: passThrough,
        ApiService: quietApi({ getCorruptionScanHistory: reads.start })
      }
    );

    await history.settle();
    reads.out.shift().fail('The read failed');
    await history.settle();
    const failed = history.retry();
    assert.ok(failed, 'the failed history read draws no Retry');

    click(failed);
    await history.settle();
    props.refreshKey = 1;
    await history.settle();
    assert.equal(reads.out.length, 2, 'Retry and refreshKey did not leave two reads out');
    const [retryRead, refreshRead] = reads.out.splice(0, 2);

    retryRead.succeed([]);
    await history.settle();
    const between = history.retry();
    assert.ok(between, 'the error box left before the newer read answered');
    assert.equal(
      between.loading,
      true,
      'Retry stopped being busy while the newer refreshKey read was still out'
    );

    refreshRead.succeed([]);
    await history.settle();
    assert.equal(history.retry(), null, 'the error box stayed after the newer read answered');
  });
});
