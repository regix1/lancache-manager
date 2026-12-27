import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import ts from 'typescript';
import { heldReads, hookStore, turn, turns } from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { changeFailure, failedWith, isUnansweredError } from './failure-attempt.mjs';
import {
  bindLifted,
  collectNodes,
  findSoleNode,
  liftHookCallback,
  make,
  parseSource
} from './transpile-module.mjs';

const pushOrder = {
  recordSessionPush: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'recordSessionPush',
    {}
  ),
  snapshotSessionPushes: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'snapshotSessionPushes',
    {}
  ),
  pushedSessionsSince: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'pushedSessionsSince',
    {}
  ),
  overlayPushedSessions: make(
    'src/components/features/prefill/hooks/sessionPushOrder.ts',
    'overlayPushedSessions',
    {}
  )
};

const path = 'src/components/features/management/sections/PrefillSessionsSection.tsx';
const source = parseSource(path, ts.ScriptKind.TSX);

// The title each action shows when its request fails, with the reason under it: in the dialog that
// asked for it, and for the one session ended without a dialog in a popup.
const FAILURE_TITLES = {
  handleTerminateSession: 'management.prefillSessions.errors.terminateSession',
  handleTerminateAll: 'management.prefillSessions.errors.terminateAll',
  handleBanBySession: 'management.prefillSessions.errors.banUser'
};

for (const action of ['handleTerminateSession', 'handleTerminateAll', 'handleBanBySession']) {
  test(`${action} refreshes committed partial results before releasing its retry control`, async () => {
    for (const failed of [true, false]) {
      const events = [];
      let release;
      const refresh = new Promise((resolve) => {
        release = resolve;
      });
      const failure = Object.assign(new Error('Access changed; cleanup is incomplete. Retry.'), {
        status: 503
      });
      const request = async () => {
        events.push('request');
        if (failed) throw failure;
        return { count: 2 };
      };
      const declaration = findSoleNode(
        source,
        action,
        (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === action
      );
      const run = bindLifted(declaration.initializer.getText(source), {
        setTerminatingSession: (value) => events.push(['terminating', value]),
        setTerminatingAll: (value) => events.push(['all', value]),
        setBanningSession: (value) => events.push(['banning', value]),
        setTerminateAllConfirm: (value) => events.push(['confirm', value]),
        setBanConfirm: (value) => {
          if (typeof value !== 'function') return events.push(['confirm', value]);
          const { error } = value({ sessionId: 'guest-steam', reason: '' });
          return events.push(['error', error.title, error.text]);
        },
        setTerminateAllError: (update) => {
          const { title, text } = update(null);
          events.push(['error', title, text]);
        },
        changeFailure,
        failedWith,
        banConfirm: { sessionId: 'guest-steam', reason: '' },
        ApiError: Error,
        ApiService: {
          terminatePrefillSession: request,
          terminateAllPrefillSessions: request,
          banPrefillUserBySession: request
        },
        onSuccess: (message) => events.push(['success', message]),
        onError: (message, error) => {
          assert.equal(action, 'handleTerminateSession', 'a popup repeats what the dialog says');
          events.push(['error', message, error.message]);
        },
        isUnansweredError: () => false,
        t: (key) => key,
        loadSessions: async () => {
          events.push('sessions');
          await refresh;
        },
        loadBans: async () => {
          events.push('bans');
          await refresh;
        }
      });
      const pending = run('guest-steam');
      await Promise.resolve();
      await Promise.resolve();
      assert.ok(events.includes('sessions'));
      assert.equal(events.includes('bans'), action === 'handleBanBySession');
      assert.equal(
        events.some((event) => Array.isArray(event) && event[0] === 'success'),
        !failed
      );
      assert.deepEqual(
        events.filter((event) => Array.isArray(event) && event[0] === 'error'),
        failed ? [['error', FAILURE_TITLES[action], failure.message]] : []
      );
      assert.equal(
        events.some((event) => Array.isArray(event) && event[0] === 'confirm'),
        !failed && action !== 'handleTerminateSession',
        'a dialog closes when its task succeeds and stays open, with its retry, when it fails'
      );
      const busy = events[0][0];
      assert.equal(events.filter((event) => Array.isArray(event) && event[0] === busy).length, 1);
      release();
      await pending;
      assert.deepEqual(events.at(-1), [busy, action === 'handleTerminateAll' ? false : null]);
    }
  });
}

// The source of a callback the component keeps under `name`, or nothing when the component has no
// such callback. The history helpers are looked up this way so the same tests run against a
// component that reads and stores history inline.
const callbackNamed = (name) => {
  const [declaration] = collectNodes(
    source,
    (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === name
  );
  return declaration?.initializer.arguments[0].getText(source);
};

// What the component keeps for a session's history: the reads in flight, the stored answers, the
// loading and expanded rows, and the popups. Every history reader below shares one world.
const historyWorld = (history = {}, popups = []) => {
  const world = { history, loading: new Set(), expanded: new Set(), popups };
  const bindings = {
    newestHistoryReadRef: { current: new Map() },
    pendingHistoryRef: { current: new Set() },
    failingHistoryRef: { current: new Set() },
    setHistoryData: (update) => {
      world.history = update(world.history);
    },
    setLoadingHistory: (update) => {
      world.loading = update(world.loading);
    },
    setExpandedHistory: (update) => {
      world.expanded = update(world.expanded);
    },
    onError: (message, error) => popups.push([message, error]),
    t: (key) => key
  };
  for (const name of ['storeHistory', 'finishHistoryRead']) {
    const callback = callbackNamed(name);
    bindings[name] = callback && bindLifted(callback, bindings);
  }
  world.bindings = bindings;
  return world;
};

const flush = async () => {
  for (let turn = 0; turn < 5; turn += 1) await new Promise((resolve) => setImmediate(resolve));
};

// The session list load, with one session whose history read fails and one whose read succeeds.
const loadSessionsWith = ({
  sessionsRequest,
  historyRequest,
  history,
  popups,
  sessionErrors,
  activeRequest = async () => [],
  world = historyWorld(history, popups),
  shown = { page: 1, statusFilter: '', platformFilter: 'all' }
}) => {
  const state = {
    sessions: [],
    totals: [],
    active: [],
    loading: [],
    get history() {
      return world.history;
    }
  };
  const setActiveSessions = (update) => {
    state.active = typeof update === 'function' ? update(state.active) : update;
  };
  const sessionPushesRef = { current: new Map() };
  const load = bindLifted(liftHookCallback(path, 'useCallback', 'Promise.allSettled'), {
    mockMode: false,
    pageSize: 20,
    ...shown,
    sessionsRequestRef: { current: 0 },
    sessionPushesRef,
    ...pushOrder,
    ...world.bindings,
    ApiService: {
      getPrefillSessions: sessionsRequest,
      getActivePrefillSessions: activeRequest,
      getPrefillSessionHistory: historyRequest
    },
    setLoadingSessions: (value) => state.loading.push(value),
    setSessionsError: (value) => sessionErrors.push(value),
    setSessions: (value) => state.sessions.push(value),
    setAnsweredFilters: () => undefined,
    setTotalCount: (value) => state.totals.push(value),
    setActiveSessions,
    setCacheRoute: () => undefined,
    setHasLoadedSessions: () => undefined,
    getErrorMessage: (error) => `reason: ${error.message}`
  });
  // Delivers a live session event through the component's own handler.
  const push = (handlerName, session) => {
    const [declaration] = collectNodes(
      source,
      (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === handlerName
    );
    bindLifted(declaration.initializer.getText(source), {
      sessionPushesRef,
      setActiveSessions,
      loadSessions: load,
      ...pushOrder
    })(session);
  };
  return { load, state, push };
};

test('a failed background history read keeps the last confirmed history', async () => {
  const popups = [];
  const sessionErrors = [];
  const { load, state } = loadSessionsWith({
    sessionsRequest: async () => ({
      sessions: [{ sessionId: 'fresh' }, { sessionId: 'kept' }],
      totalCount: 2,
      lastPrefillCacheIp: null,
      lastPrefillCacheIpSource: null
    }),
    historyRequest: async (sessionId) => {
      if (sessionId === 'kept') throw new Error('history read failed');
      return [{ appName: 'new' }];
    },
    history: { kept: [{ appName: 'confirmed' }] },
    popups,
    sessionErrors
  });

  await load();
  // The history reads settle after the list load returns.
  await new Promise((resolve) => setImmediate(resolve));

  assert.deepEqual(state.history, {
    fresh: [{ appName: 'new' }],
    kept: [{ appName: 'confirmed' }]
  });
  assert.deepEqual(popups, []);
});

test('a failed session list load fills the section box and raises no popup', async () => {
  const popups = [];
  const sessionErrors = [];
  const { load } = loadSessionsWith({
    sessionsRequest: async () => {
      throw new Error('server down');
    },
    historyRequest: assert.fail,
    history: {},
    popups,
    sessionErrors
  });

  await load();

  assert.deepEqual(sessionErrors, ['reason: server down']);
  assert.deepEqual(popups, [], 'the section box is the one place a failed load is shown');
});

test('an older session list read that lands last never replaces the newer page', async () => {
  const sessionErrors = [];
  const { reads, start: request } = heldReads();
  const { load, state } = loadSessionsWith({
    sessionsRequest: request,
    historyRequest: async () => [],
    history: {},
    popups: [],
    sessionErrors
  });

  const older = load();
  const newer = load();
  reads[1].resolve({ sessions: [{ sessionId: 'newer-page' }], totalCount: 1 });
  await newer;
  reads[0].resolve({ sessions: [{ sessionId: 'older-page' }], totalCount: 1 });
  await older;

  assert.deepEqual(state.sessions, [[{ sessionId: 'newer-page' }]]);
  assert.equal(state.loading.at(-1), false);

  const failing = heldReads();
  const second = loadSessionsWith({
    sessionsRequest: failing.start,
    historyRequest: async () => [],
    history: {},
    popups: [],
    sessionErrors
  });
  const olderFailure = second.load();
  const newerSuccess = second.load();
  failing.reads[1].resolve({ sessions: [], totalCount: 0 });
  await newerSuccess;
  failing.reads[0].reject(new Error('stale read failed'));
  await olderFailure;

  assert.deepEqual(
    sessionErrors.filter((value) => value !== null),
    [],
    'the stale failure never reaches the section'
  );
});

test('live session events during a list read survive its answer', async () => {
  const active = heldReads();
  const { load, state, push } = loadSessionsWith({
    sessionsRequest: async () => ({ sessions: [], totalCount: 0 }),
    activeRequest: active.start,
    historyRequest: async () => [],
    history: {},
    popups: [],
    sessionErrors: []
  });
  state.active = [
    { id: 'changed', prefillRuns: 1 },
    { id: 'ended', prefillRuns: 0 }
  ];

  // The read starts, then a session is created and another one's run ends before the answer.
  const read = load();
  push('handleSessionCreated', { id: 'created', prefillRuns: 0 });
  push('handleSessionUpdated', { id: 'changed', prefillRuns: 0 });
  // The created session started a newer read, whose answer is the one the lists take.
  for (const { resolve } of active.reads)
    resolve([
      { id: 'changed', prefillRuns: 1 },
      { id: 'listed', prefillRuns: 0 }
    ]);
  await read;
  await flush();

  // The answer's stale row and its missing new session yield to the pushes; a row nothing pushed
  // and the answer left out has ended, so it goes.
  assert.deepEqual(state.active, [
    { id: 'changed', prefillRuns: 0 },
    { id: 'listed', prefillRuns: 0 },
    { id: 'created', prefillRuns: 0 }
  ]);
});

// The lists on page 2 with both filters set, read once, before a guest starts a session. `starts`
// delivers that session and checks that it sent the second read.
const listsBeforeAGuestStarts = async () => {
  const sent = [];
  const listed = heldReads();
  const active = heldReads();
  const { load, state, push } = loadSessionsWith({
    sessionsRequest: (...args) => {
      sent.push(args);
      return listed.start();
    },
    activeRequest: active.start,
    historyRequest: async () => [],
    history: {},
    popups: [],
    sessionErrors: [],
    shown: { page: 2, statusFilter: 'Active', platformFilter: 'Epic' }
  });
  const answer = async (read, sessions, totalCount, running) => {
    listed.reads[read].resolve({ sessions, totalCount });
    active.reads[read].resolve(running);
    await flush();
  };
  void load();
  await answer(0, [{ sessionId: 'earlier' }], 21, [{ id: 'earlier' }]);
  assert.deepEqual([state.totals.at(-1), state.active], [21, [{ id: 'earlier' }]]);
  const starts = async () => {
    push('handleSessionCreated', { id: 'guest' });
    await flush();
    assert.equal(sent.length, 2, 'the new session started no read of the lists');
  };
  return { state, sent, answer, starts };
};

test('a session a guest starts stands in both lists and in the total without a reload', async () => {
  const { state, sent, answer, starts } = await listsBeforeAGuestStarts();
  await starts();
  assert.deepEqual(state.active, [{ id: 'earlier' }, { id: 'guest' }], 'the live row waits');
  assert.deepEqual(sent[1], [2, 20, 'Active', 'Epic'], 'the read left the page or its filters');

  const rows = [{ sessionId: 'guest' }, { sessionId: 'earlier' }];
  await answer(1, rows, 22, [{ id: 'guest' }, { id: 'earlier' }]);
  assert.deepEqual(state.sessions.at(-1), rows);
  assert.equal(state.totals.at(-1), 22);
  assert.deepEqual(state.active, [{ id: 'guest' }, { id: 'earlier' }]);
});

test('a live row a guest just started stays when the answer does not hold it yet', async () => {
  const { state, answer, starts } = await listsBeforeAGuestStarts();
  await starts();
  await answer(1, [{ sessionId: 'earlier' }], 21, [{ id: 'earlier' }]);
  assert.deepEqual(state.active, [{ id: 'earlier' }, { id: 'guest' }]);
});

test('an older load whose history prefetch lands last never replaces the newer history', async () => {
  const history = heldReads();
  const { load, state } = loadSessionsWith({
    sessionsRequest: async () => ({ sessions: [{ sessionId: 'session-s' }], totalCount: 1 }),
    historyRequest: history.start,
    history: {},
    popups: [],
    sessionErrors: []
  });

  // Each load publishes its list and leaves its history read running on its own.
  await load();
  await load();
  history.reads[1].resolve([{ appName: 'completed run' }]);
  await new Promise((resolve) => setImmediate(resolve));
  history.reads[0].resolve([]);
  await new Promise((resolve) => setImmediate(resolve));

  assert.deepEqual(
    state.history,
    { 'session-s': [{ appName: 'completed run' }] },
    'the older empty answer would stay cached, and expanding the row would not read it again'
  );
});

// The count a section header shows, evaluated from the expression the component ships.
const headerCount = (titleKey, bindings) => {
  const section = findSoleNode(
    source,
    `${titleKey} section`,
    (node) =>
      ts.isJsxOpeningElement(node) &&
      node.tagName.getText(source) === 'AccordionSection' &&
      node.attributes.properties.some(
        (attribute) =>
          ts.isJsxAttribute(attribute) &&
          attribute.name.getText(source) === 'title' &&
          attribute.initializer.getText(source).includes(`'${titleKey}'`)
      )
  );
  const count = section.attributes.properties.find(
    (attribute) => ts.isJsxAttribute(attribute) && attribute.name.getText(source) === 'count'
  );
  // Persistent Sessions and Session History carry no count prop at all.
  if (count === undefined) return undefined;
  return bindLifted(`() => (${count.initializer.expression.getText(source)})`, bindings)();
};

const SECTION_TITLES = [
  'management.prefillSessions.liveSessions',
  'management.prefillSessions.persistentSessions.title',
  'management.prefillSessions.sessionHistory',
  'management.prefillSessions.bannedUsers.title'
];

test('a section header shows no count until its list has been read once', () => {
  const unread = {
    hasLoadedSessions: false,
    guestActiveSessions: [],
    scheduledPrefillConfig: null,
    persistentContainers: [],
    totalCount: 0,
    hasLoadedBans: false,
    activeBansCount: 0
  };
  for (const titleKey of SECTION_TITLES) {
    assert.equal(headerCount(titleKey, unread), undefined, `${titleKey} would claim 0 unread`);
  }

  const read = {
    hasLoadedSessions: true,
    guestActiveSessions: [{ id: 'a' }, { id: 'b' }],
    scheduledPrefillConfig: { version: 7 },
    persistentContainers: [{ sessionId: 'container-1' }],
    totalCount: 7,
    hasLoadedBans: true,
    activeBansCount: 3
  };
  assert.deepEqual(
    SECTION_TITLES.map((titleKey) => headerCount(titleKey, read)),
    [2, undefined, undefined, 3]
  );
});

test('an older bans read that fails after a newer one succeeded shows no error', async () => {
  const state = { bans: [], errors: [], loading: [], loaded: [] };
  const { reads, start: request } = heldReads();
  const loadBans = bindLifted(liftHookCallback(path, 'useCallback', 'getPrefillBans'), {
    mockMode: false,
    sessionType: 'admin',
    bansRequestRef: { current: 0 },
    ApiService: { getPrefillBans: request },
    setLoadingBans: (value) => state.loading.push(value),
    setBansError: (value) => state.errors.push(value),
    setBans: (value) => state.bans.push(value),
    setHasLoadedBans: (value) => state.loaded.push(value),
    getErrorMessage: (error) => `reason: ${error.message}`
  });

  const older = loadBans();
  const newer = loadBans();
  reads[1].resolve([{ id: 1 }]);
  await newer;
  reads[0].reject(new Error('stale read failed'));
  await older;

  assert.deepEqual(state.bans, [[{ id: 1 }]]);
  assert.deepEqual(
    state.errors.filter((value) => value !== null),
    [],
    'the stale failure never reaches the section'
  );
  assert.equal(state.loading.at(-1), false);
  assert.deepEqual(state.loaded, [true], 'only the read that answered marks the list as read');
});

test('an older persistent containers read that fails after a newer one succeeded shows no error', async () => {
  const state = { containers: [], errors: [], loading: [] };
  const { reads, start: request } = heldReads();
  const loadPersistentContainers = bindLifted(
    liftHookCallback(path, 'useCallback', 'getPersistentPrefillContainers'),
    {
      mockMode: false,
      persistentRequestRef: { current: 0 },
      ApiService: {
        getPersistentPrefillContainers: request,
        getScheduledPrefillConfig: async () => ({ version: 7 })
      },
      setLoadingPersistent: (value) => state.loading.push(value),
      setPersistentError: (value) => state.errors.push(value),
      setPersistentContainers: (value) => state.containers.push(value),
      setScheduledPrefillConfig: () => undefined,
      getErrorMessage: (error) => `reason: ${error.message}`
    }
  );

  const older = loadPersistentContainers();
  const newer = loadPersistentContainers();
  reads[1].resolve([{ sessionId: 'container-1' }]);
  await newer;
  reads[0].reject(new Error('stale read failed'));
  await older;

  assert.deepEqual(state.containers, [[{ sessionId: 'container-1' }]]);
  assert.deepEqual(
    state.errors.filter((value) => value !== null),
    [],
    'the stale failure never reaches the section'
  );
  assert.equal(state.loading.at(-1), false);
});

// loadHistory, the way a row's expand calls it.
const expandReader = (world, historyRequest) =>
  bindLifted(
    liftHookCallback(
      path,
      'useCallback',
      'setLoadingHistory((prev) => new Set(prev).add(sessionId))'
    ),
    { ...world.bindings, ApiService: { getPrefillSessionHistory: historyRequest } }
  );

// The history-updated handler, the way the effect that wires the live events registers it.
const eventReader = (world, historyRequest) => {
  const handlers = new Map();
  bindLifted(liftHookCallback(path, 'useEffect', "on('DaemonSessionCreated'"), {
    ...world.bindings,
    ...pushOrder,
    on: (name, handler) => handlers.set(name, handler),
    off: () => undefined,
    loadSessions: () => undefined,
    scheduleHistoryRefresh: (run) => run(),
    setActiveSessions: () => undefined,
    ApiService: { getPrefillSessionHistory: historyRequest }
  })();
  return { emit: (sessionId) => handlers.get('PrefillHistoryUpdated')({ sessionId }) };
};

test('a failed history expand raises one popup and closes the row so the next expand fetches', async () => {
  const failure = new Error('history read failed');
  const world = historyWorld();
  world.expanded = new Set(['guest-steam', 'other']);
  const loadHistory = expandReader(world, async () => {
    throw failure;
  });

  await loadHistory('guest-steam');

  assert.deepEqual(world.popups, [['management.prefillSessions.errors.loadHistory', failure]]);
  assert.deepEqual([...world.expanded], ['other']);
  assert.deepEqual([...world.loading], []);
  assert.deepEqual(
    world.history,
    {},
    'no empty history is recorded, so the next expand fetches again'
  );
});

test('a failure after a full reload read the session is reported again', async () => {
  const world = historyWorld();
  const held = heldReads();
  const events = eventReader(world, held.start);

  events.emit('a');
  held.reads[0].reject(new Error('first event read failed'));
  await flush();
  assert.equal(world.popups.length, 1);

  const { load } = loadSessionsWith({
    sessionsRequest: async () => ({ sessions: [{ sessionId: 'a' }], totalCount: 1 }),
    historyRequest: async () => [{ appName: 'reloaded' }],
    sessionErrors: [],
    world
  });
  await load();
  await flush();
  assert.deepEqual(world.history, { a: [{ appName: 'reloaded' }] });

  events.emit('a');
  held.reads[1].reject(new Error('second event read failed'));
  await flush();
  assert.equal(world.popups.length, 2, 'the reload answered, so the next failure is news again');
});

test('an expanded row keeps its loading mark until the newest read of the session answers', async () => {
  const world = historyWorld();
  const held = heldReads();
  const expand = expandReader(world, held.start)('a');
  const events = eventReader(world, held.start);

  events.emit('a');
  held.reads[0].reject(new Error('expand read failed'));
  await expand;
  assert.ok(world.loading.has('a'), 'a newer read is still running, so the row is still loading');

  held.reads[1].resolve([{ appName: 'completed run' }]);
  await flush();
  assert.equal(world.loading.has('a'), false);
  assert.deepEqual(world.history, { a: [{ appName: 'completed run' }] });
});

test('an expand read that succeeded is kept when the newer event read fails', async () => {
  const world = historyWorld();
  const held = heldReads();
  const expand = expandReader(world, held.start)('a');
  const events = eventReader(world, held.start);

  events.emit('a');
  held.reads[0].resolve([{ appName: 'expand answer' }]);
  await expand;
  held.reads[1].reject(new Error('event read failed'));
  await flush();

  assert.deepEqual(world.history, { a: [{ appName: 'expand answer' }] });
  assert.equal(world.popups.length, 1);
  assert.equal(world.loading.has('a'), false);
});

test('an older read that lands after the newer answer never replaces it', async () => {
  const world = historyWorld();
  const held = heldReads();
  const expand = expandReader(world, held.start)('a');
  const events = eventReader(world, held.start);

  events.emit('a');
  held.reads[1].resolve([{ appName: 'newer answer' }]);
  await flush();
  held.reads[0].resolve([{ appName: 'older answer' }]);
  await expand;

  assert.deepEqual(world.history, { a: [{ appName: 'newer answer' }] });
});

test('a history read still open when the section closes stores nothing', async () => {
  const world = historyWorld();
  const held = heldReads();
  const expand = expandReader(world, held.start)('a');

  world.bindings.newestHistoryReadRef.current.clear();
  held.reads[0].resolve([{ appName: 'late answer' }]);
  await expand;

  assert.deepEqual(world.history, {});
});

// A list that failed keeps showing its error while the next read is on the wire; only an answer
// clears it, so the error does not vanish and come back.
const errorStaysUntilAnswered = async ({ reads, errors, read, answer }) => {
  const failed = read();
  reads[0].reject(new Error('down'));
  await failed;
  const retry = read();
  assert.deepEqual(errors, ['reason: down'], 'the error stays while the retry is on the wire');
  answer(reads[1]);
  await retry;
  assert.deepEqual(errors, ['reason: down', null], 'the retry that answers clears it');
};

test('the sessions list keeps its error until the next read answers', async () => {
  const errors = [];
  const { reads, start: request } = heldReads();
  const { load } = loadSessionsWith({
    sessionsRequest: request,
    historyRequest: async () => [],
    history: {},
    popups: [],
    sessionErrors: errors
  });
  await errorStaysUntilAnswered({
    reads,
    errors,
    read: load,
    answer: (held) => held.resolve({ sessions: [], totalCount: 0 })
  });
});

test('the bans list keeps its error until the next read answers', async () => {
  const errors = [];
  const { reads, start: request } = heldReads();
  const loadBans = bindLifted(liftHookCallback(path, 'useCallback', 'getPrefillBans'), {
    mockMode: false,
    sessionType: 'admin',
    bansRequestRef: { current: 0 },
    ApiService: { getPrefillBans: request },
    setLoadingBans: () => undefined,
    setBansError: (value) => errors.push(value),
    setBans: () => undefined,
    setHasLoadedBans: () => undefined,
    getErrorMessage: (error) => `reason: ${error.message}`
  });
  await errorStaysUntilAnswered({
    reads,
    errors,
    read: loadBans,
    answer: (held) => held.resolve([])
  });
});

test('the persistent containers list keeps its error until the next read answers', async () => {
  const errors = [];
  const { reads, start: request } = heldReads();
  const loadPersistentContainers = bindLifted(
    liftHookCallback(path, 'useCallback', 'getPersistentPrefillContainers'),
    {
      mockMode: false,
      persistentRequestRef: { current: 0 },
      ApiService: {
        getPersistentPrefillContainers: request,
        getScheduledPrefillConfig: async () => ({ version: 7 })
      },
      setLoadingPersistent: () => undefined,
      setPersistentError: (value) => errors.push(value),
      setPersistentContainers: () => undefined,
      setScheduledPrefillConfig: () => undefined,
      getErrorMessage: (error) => `reason: ${error.message}`
    }
  );
  await errorStaysUntilAnswered({
    reads,
    errors,
    read: loadPersistentContainers,
    answer: (held) => held.resolve([])
  });
});

test('a history row shows the stored stop reason through its translation key', () => {
  const declaration = findSoleNode(
    source,
    'HistoryReason component',
    (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === 'HistoryReason'
  );
  const render = (reason) =>
    renderToStaticMarkup(
      React.createElement(
        bindLifted(
          declaration.initializer.getText(source),
          {
            React,
            useTranslation: () => ({
              t: (key) => `shown:${key}`,
              i18n: { exists: (key) => key.startsWith('signalr.') || key.startsWith('errors.') }
            }),
            getPrefillRunReasonKey: (code) =>
              code === 'outcome-unknown' ? 'errors.prefill.outcomeUnknown' : null
          },
          { jsx: ts.JsxEmit.React }
        ),
        { reason, serviceId: 'steam' }
      )
    );

  assert.match(render('signalr.prefillSession.banned'), /shown:signalr\.prefillSession\.banned/);
  assert.match(render('outcome-unknown'), /shown:errors\.prefill\.outcomeUnknown/);
  assert.equal(render('some-daemon-token'), '', 'a reason no key names is not printed raw');

  const row = findSoleNode(
    source,
    'history row reason',
    (node) => ts.isJsxSelfClosingElement(node) && node.tagName.getText(source) === 'HistoryReason'
  );
  assert.match(row.parent.getText(source), /entry\.reason/);
});

test('one failed sessions read shows one box: History shows it only while Live Sessions is closed', () => {
  const historyBox = findSoleNode(
    source,
    'Session History error box',
    (node) =>
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken &&
      node.right.getText(source).includes('<ErrorBlock') &&
      node.right.getText(source).includes('errors.loadHistory')
  );
  const shows = (liveSessionsExpanded) =>
    Boolean(
      bindLifted(`() => (${historyBox.left.getText(source)})`, {
        sessionsError: 'reason: server down',
        liveSessionsExpanded
      })()
    );

  assert.equal(shows(true), false, 'the open Live Sessions section already shows the box');
  assert.equal(shows(false), true);
});

/** The section with one live guest, its ban dialog open and every ban request held. */
const openBanDialog = async () => {
  const { hooks, draw, unmount } = hookStore();
  const bans = [];
  const popups = [];
  const Section = make(
    path,
    'PrefillSessionsSection',
    withStubs(path, {
      React: { ...React, ...hooks },
      ...hooks,
      ...pushOrder,
      useTranslation: () => ({ t: (key) => key }),
      useAuth: () => ({ sessionType: 'admin' }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useRefreshRate: () => ({ getRefreshInterval: () => 0 }),
      useRefreshThrottle: () => () => undefined,
      noAutofill: {},
      GAME_SERVICES: [],
      isUnansweredError,
      getErrorMessage: (error) => error.message,
      changeFailure,
      failedWith,
      ApiService: {
        getPrefillSessions: async () => ({ sessions: [], totalCount: 0 }),
        getActivePrefillSessions: async () => [{ id: 'guest-1', isPersistent: false }],
        getPrefillSessionHistory: async () => [],
        getPrefillBans: async () => [],
        getPersistentPrefillContainers: async () => [],
        getScheduledPrefillConfig: async () => ({}),
        banPrefillUserBySession: (sessionId, reason) => {
          const answer = Promise.withResolvers();
          bans.push({ sessionId, reason, ...answer });
          return answer.promise;
        }
      }
    })
  );
  const drawn = () =>
    elementsIn(
      draw(() =>
        Section({
          isAdmin: true,
          onError: (message) => popups.push(message),
          onSuccess: () => undefined
        })
      )
    );
  const settle = async () => {
    for (let pass = 0; pass < 4; pass += 1) {
      await turns(2);
      drawn();
    }
  };
  const dialog = () =>
    drawn().find(
      (element) => element.props.title === 'management.prefillSessions.modals.ban.title'
    );
  const inDialog = (name) => elementsIn(dialog()).filter((element) => element.type === name);
  await settle();
  drawn()
    .find((element) => element.type?.name === 'SessionCard')
    .props.onBan();
  return {
    bans,
    popups,
    settle,
    unmount,
    dialog,
    field: () => inDialog('input')[0],
    errors: () =>
      elementsIn(dialog()).filter(
        (element) =>
          element.type?.name === 'Alert' && element.props.color === 'error' && element.key !== null
      )
  };
};

test('the ban reason is held while the ban is sent, and a refused ban keeps it beside its error', async () => {
  const lost = new DOMException('The operation timed out.', 'TimeoutError');
  for (const [name, error, title, text] of [
    [
      'refused',
      new Error('cleanup is incomplete'),
      'management.prefillSessions.errors.banUser',
      'cleanup is incomplete'
    ],
    ['no answer', lost, undefined, 'common.errors.changeNoAnswer']
  ]) {
    const page = await openBanDialog();
    try {
      assert.equal(Boolean(page.field().props.readOnly), false, `${name}: held before the ban`);
      page.field().props.onChange({ target: { value: 'shares the login' } });
      page.dialog().props.onConfirm();
      await page.settle();
      assert.equal(page.field().props.readOnly, true, `${name}: editable while the ban is sent`);
      assert.equal(page.field().props.disabled, undefined, `${name}: a disabled field looks gray`);

      page.bans[0].reject(error);
      await page.settle();
      assert.equal(page.dialog().props.opened, true, `${name}: the dialog closed`);
      assert.equal(page.field().props.value, 'shares the login', `${name}: the reason is gone`);
      assert.equal(page.field().props.readOnly, false, `${name}: the reason stays held`);
      const [shown] = page.errors();
      assert.equal(shown?.props.children, text, `${name}: the dialog shows no reason`);
      assert.equal(shown.props.title, title, name);
      assert.deepEqual(page.popups, [], `${name}: a popup repeats the error`);

      page.dialog().props.onConfirm();
      await page.settle();
      assert.equal(page.errors()[0]?.key, shown.key, `${name}: the error left at the click`);
      page.bans[1].resolve({});
      await page.settle();
      assert.equal(page.bans[1].reason, 'shares the login', name);
      assert.equal(page.dialog().props.opened, false, `${name}: the dialog stays open`);
      assert.deepEqual(page.errors(), [], `${name}: the next ban would open with this error`);
    } finally {
      page.unmount();
    }
  }
});

test('the ban warning box carries no icon of its own under the dialog title icon', () => {
  const warning = findSoleNode(
    source,
    'ban warning box',
    (node) =>
      ts.isJsxElement(node) &&
      node.openingElement.tagName.getText(source) === 'Alert' &&
      node.getText(source).includes('modals.ban.warning')
  );
  const icon = warning.openingElement.attributes.properties.find(
    (attribute) => ts.isJsxAttribute(attribute) && attribute.name.getText(source) === 'icon'
  );
  assert.equal(icon?.initializer.expression.kind, ts.SyntaxKind.NullKeyword);
});

// The markup a section body renders, from the children the component ships. `held` marks the room
// of the loading rows, which a list without rows keeps.
const sectionBody = (titleKey, bindings) => {
  const section = findSoleNode(
    source,
    `${titleKey} section body`,
    (node) =>
      ts.isJsxElement(node) &&
      node.openingElement.tagName.getText(source) === 'AccordionSection' &&
      node.openingElement.attributes.properties.some(
        (attribute) =>
          ts.isJsxAttribute(attribute) &&
          attribute.name.getText(source) === 'title' &&
          attribute.initializer.getText(source).includes(`'${titleKey}'`)
      )
  );
  const children = section.children.map((child) => child.getText(source)).join('');
  // The loading rows and the error boxes the bodies draw, as the component declares them.
  const pieces = Object.fromEntries(
    collectNodes(
      source,
      (node) =>
        ts.isVariableDeclaration(node) &&
        /^(live|persistent|history|bans)(Loading|ErrorBlock)$/.test(node.name.getText(source))
    ).map((node) => [
      node.name.getText(source),
      bindLifted(
        `() => (${node.initializer.getText(source)})`,
        { React, ...bindings },
        { jsx: ts.JsxEmit.React }
      )()
    ])
  );
  return renderToStaticMarkup(
    bindLifted(
      `() => (<>${children}</>)`,
      { React, ...bindings, ...pieces },
      { jsx: ts.JsxEmit.React }
    )()
  );
};

// Every list failed and nothing was ever read. `ErrorBlock` is whatever the box renders.
const failedWithNoRows = (ErrorBlock, connectionLost = false) => ({
  ErrorBlock,
  EmptyState: ({ variant, title }) => React.createElement('div', { 'data-empty': variant }, title),
  HeldHeight: ({ children }) => React.createElement('div', { className: 'held' }, children),
  LoadingState: () => null,
  t: (key) => key,
  connectionLost,
  loadingSessions: false,
  hasLoadedSessions: true,
  sessionsError: 'reason: server down',
  guestActiveSessions: [],
  sessions: [],
  liveSessionsExpanded: true,
  loadingPersistent: false,
  persistentError: 'reason: server down',
  persistentContainers: [],
  loadingBans: false,
  bansError: 'reason: server down',
  hasVisibleBans: false,
  loadSessions: () => undefined,
  loadPersistentContainers: () => undefined,
  loadBans: () => undefined,
  EnhancedDropdown: () => null,
  statusFilter: '',
  setStatusFilter: () => undefined,
  platformFilter: 'all',
  setPlatformFilter: () => undefined,
  setPage: () => undefined
});

test('under the connection banner a failed list with no rows keeps only its room', () => {
  // ErrorBlock renders nothing while the connection banner is up.
  const bodies = failedWithNoRows(function ErrorBlock() {
    return null;
  }, true);

  const room = '<div class="held"></div>';
  assert.equal(sectionBody('management.prefillSessions.liveSessions', bodies), room);
  assert.equal(sectionBody('management.prefillSessions.persistentSessions.title', bodies), room);
  assert.equal(sectionBody('management.prefillSessions.bannedUsers.title', bodies), room);
  assert.equal(
    sectionBody('management.prefillSessions.sessionHistory', bodies),
    `<div class="prefill-history-filters"></div>${room}`,
    'History keeps its filters and its room'
  );
});

test('while Live Sessions shows the failure, History keeps its room and shows the muted sentence with no second box', () => {
  const bodies = failedWithNoRows(function ErrorBlock() {
    return React.createElement('div', { role: 'alert' });
  });

  assert.equal(
    sectionBody('management.prefillSessions.sessionHistory', bodies),
    '<div class="prefill-history-filters"></div><div class="held"><div data-empty="text">management.prefillSessions.errors.loadHistory</div></div>'
  );
  assert.equal(
    sectionBody('management.prefillSessions.liveSessions', bodies),
    '<div class="held"><div role="alert"></div></div>',
    'connected, the box stands in the room of the rows'
  );
});

test('the role user sees no Banned Users section, sends no bans request and Refresh re-enables', async () => {
  const { hooks, draw, unmount } = hookStore();
  let bansCalls = 0;
  const Section = make(
    path,
    'PrefillSessionsSection',
    withStubs(path, {
      React: { ...React, ...hooks },
      ...hooks,
      ...pushOrder,
      useTranslation: () => ({ t: (key) => key }),
      useAuth: () => ({ sessionType: 'user' }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useRefreshRate: () => ({ getRefreshInterval: () => 0 }),
      useRefreshThrottle: () => () => undefined,
      noAutofill: {},
      GAME_SERVICES: [],
      isUnansweredError,
      getErrorMessage: (error) => error.message,
      changeFailure,
      failedWith,
      ApiService: {
        getPrefillSessions: async () => ({ sessions: [], totalCount: 0 }),
        getActivePrefillSessions: async () => [],
        getPrefillSessionHistory: async () => [],
        getPrefillBans: async () => {
          bansCalls += 1;
          return [];
        },
        getPersistentPrefillContainers: async () => [],
        getScheduledPrefillConfig: async () => ({})
      }
    })
  );
  const drawTree = () =>
    elementsIn(
      draw(() =>
        Section({
          isAdmin: true,
          onError: () => undefined,
          onSuccess: () => undefined
        })
      )
    );
  try {
    drawTree();
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      drawTree();
    }
    const tree = drawTree();
    const bannedSection = tree.find(
      (element) =>
        element.type?.name === 'AccordionSection' &&
        element.props.title === 'management.prefillSessions.bannedUsers.title'
    );
    assert.equal(bannedSection, undefined, 'the role user still sees the Banned Users section');
    assert.equal(bansCalls, 0, 'the role user still requested the bans list');

    const menu = tree.find((element) => element.type?.name === 'SectionActionsMenu');
    assert.ok(menu, 'Live Sessions actions menu is missing');
    const menuItems = elementsIn(menu.props.children(() => undefined)).filter(
      (element) => element.type?.name === 'ActionMenuItem'
    );
    const refresh = menuItems.find((element) => element.props.children === 'common.refresh');
    assert.ok(refresh, 'Refresh item is missing');
    assert.equal(refresh.props.disabled, false, 'Refresh stayed disabled without reading bans');
  } finally {
    unmount();
  }
});
