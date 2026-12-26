import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import ts from 'typescript';
import { shownGameName } from './prefill-panel.mjs';
import {
  appTranslator,
  compileToUrl,
  declaredValue,
  findSoleNode,
  parseSource,
  transpile
} from './transpile-module.mjs';

const { PRESENCE_LEVEL, VARIANT_BY_STATUS } = await import(
  await compileToUrl('../src/utils/statusVariant.ts')
);
const statusBadgeKey = declaredValue(
  'src/components/features/management/sections/PrefillSessionsSection.tsx',
  'STATUS_BADGE_KEY'
);

const prefillTypes = await import(
  await compileToUrl('../src/components/features/prefill/hooks/prefillTypes.ts')
);
const pushOrder = await import(
  await compileToUrl('../src/components/features/prefill/hooks/sessionPushOrder.ts')
);

const source = parseSource(
  'src/components/features/management/sections/PrefillSessionsSection.tsx',
  ts.ScriptKind.TSX
);
const component = findSoleNode(
  source,
  'persistent container',
  (node) =>
    ts.isVariableDeclaration(node) && node.name.getText(source) === 'PersistentContainerCard'
);
const sessionComponent = findSoleNode(
  source,
  'session card',
  (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === 'SessionCard'
);
const historyBadgeComponent = findSoleNode(
  source,
  'history status badge',
  (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === 'HistoryStatusBadge'
);
const compiled = transpile(
  `const PersistentContainerCard = ${component.initializer.getText(source)};`,
  ts.ModuleKind.CommonJS,
  { jsx: ts.JsxEmit.React, jsxFactory: 'h' }
);
const sessionCompiled = transpile(
  `const SessionCard = ${sessionComponent.initializer.getText(source)};`,
  ts.ModuleKind.CommonJS,
  { jsx: ts.JsxEmit.React, jsxFactory: 'h', jsxFragmentFactory: 'Fragment' }
);
const historyBadgeCompiled = transpile(
  `const HistoryStatusBadge = ${historyBadgeComponent.initializer.getText(source)};`,
  ts.ModuleKind.CommonJS,
  { jsx: ts.JsxEmit.React, jsxFactory: 'h' }
);
const dot = Symbol('dot');
const runs = Symbol('runs');
const badge = Symbol('badge');
const timestamp = Symbol('timestamp');
const region = Symbol('region');
const walk = (node, type) => [
  ...(node?.type === type ? [node] : []),
  ...(node?.children ?? []).flatMap((child) => walk(child, type))
];
const render = (props, { t } = {}) =>
  new Function(
    'currentPrefillRun',
    'useTranslation',
    'useActivityStatus',
    'useState',
    'resolveServiceId',
    'isAnonymousServiceId',
    'serviceDisplayName',
    'rowToggleHandlers',
    'formatBytes',
    'scheduleIntervalLabel',
    'VARIANT_BY_STATUS',
    'StatusDot',
    'Badge',
    'Button',
    'ChevronDown',
    'CollapsibleRegion',
    'PrefillRuns',
    'FormattedTimestamp',
    'EmptyState',
    'h',
    `${compiled}\nreturn PersistentContainerCard;`
  )(
    prefillTypes.currentPrefillRun,
    () => ({ t: t ?? ((key) => key) }),
    () => ({ isActive: () => false }),
    () => [true, () => undefined],
    (service) => service,
    (service) => service === 'Riot',
    (service) => service,
    () => ({}),
    String,
    () => 'paused',
    VARIANT_BY_STATUS,
    dot,
    badge,
    Symbol('button'),
    Symbol('chevron'),
    region,
    runs,
    timestamp,
    Symbol('empty'),
    (type, attributes, ...children) => ({
      type,
      props: attributes ?? {},
      children: children.flat().filter(Boolean)
    })
  )(props);

const renderSession = (
  session,
  { isLive = true, t, history = [], isHistoryExpanded = false } = {}
) => {
  const translate =
    t ?? ((key, values = {}) => (values.service ? `${key}:${values.service}` : key));
  const createElement = (type, attributes, ...children) => {
    const flatChildren = children.flat().filter(Boolean);
    if (typeof type === 'function') {
      return type({ ...(attributes ?? {}), children: flatChildren });
    }
    return {
      type,
      props: attributes ?? {},
      children: flatChildren
    };
  };
  const HistoryStatusBadge = new Function(
    'useTranslation',
    'VARIANT_BY_STATUS',
    'Badge',
    'h',
    `${historyBadgeCompiled}\nreturn HistoryStatusBadge;`
  )(() => ({ t: translate }), VARIANT_BY_STATUS, badge, createElement);

  return new Function(
    'currentPrefillRun',
    'useTranslation',
    'useState',
    'useActivityStatus',
    'resolveServiceId',
    'isAnonymousServiceId',
    'serviceDisplayName',
    'usePaginatedList',
    'getStatusBadgeLabelKey',
    'rowToggleHandlers',
    'VARIANT_BY_STATUS',
    'PRESENCE_LEVEL',
    'StatusDot',
    'Badge',
    'Button',
    'ChevronDown',
    'CollapsibleRegion',
    'PrefillRuns',
    'FormattedTimestamp',
    'LoadingSpinner',
    'Pagination',
    'HistoryStatusBadge',
    'formatBytes',
    'cleanIpAddress',
    'shownGameName',
    'translateStageKeyMessage',
    'RowActionsMenu',
    'ActionMenuItem',
    'ActionMenuDangerItem',
    'ActionMenuDivider',
    'StopCircle',
    'Ban',
    'XCircle',
    'Fragment',
    'h',
    `${sessionCompiled}\nreturn SessionCard;`
  )(
    prefillTypes.currentPrefillRun,
    () => ({ t: translate }),
    () => [false, () => undefined],
    () => ({ isActive: () => false }),
    (platform) => {
      const service = platform.toLowerCase();
      return service === 'blizzard' ? 'battlenet' : service;
    },
    (service) => service === 'battlenet' || service === 'riot',
    (service) =>
      ({ xbox: 'Xbox', riot: 'Riot Games', battlenet: 'Battle.net' })[service] ?? service,
    ({ items }) => ({ paginatedItems: items, totalPages: 1 }),
    (status) => statusBadgeKey[status.toLowerCase()] ?? null,
    () => ({}),
    VARIANT_BY_STATUS,
    PRESENCE_LEVEL,
    dot,
    badge,
    Symbol('button'),
    Symbol('chevron'),
    region,
    runs,
    timestamp,
    Symbol('spinner'),
    Symbol('pagination'),
    HistoryStatusBadge,
    String,
    String,
    shownGameName,
    String,
    Symbol('row-actions'),
    Symbol('action'),
    Symbol('danger'),
    Symbol('divider'),
    Symbol('stop'),
    Symbol('ban'),
    Symbol('error'),
    Symbol('fragment'),
    createElement
  )({
    session,
    isLive,
    isAdmin: false,
    historyData: history,
    isHistoryExpanded,
    isLoadingHistory: false,
    onToggleHistory: () => undefined,
    historyPage: 1,
    onHistoryPageChange: () => undefined
  });
};

test('session titles preserve account identity and anonymous service labels', () => {
  const cases = [
    {
      platform: 'Xbox',
      username: 'NamedXboxPlayer',
      isPersistent: true,
      authState: 'Authenticated',
      title: 'NamedXboxPlayer',
      badges: ['Xbox', 'management.prefillSessions.labels.persistentBadge']
    },
    {
      platform: 'Xbox',
      isPersistent: true,
      authState: 'Authenticated',
      title: 'management.prefillSessions.labels.authenticatedAccount:Xbox',
      badges: ['Xbox', 'management.prefillSessions.labels.persistentBadge']
    },
    {
      platform: 'Xbox',
      isPersistent: true,
      authState: 'NotAuthenticated',
      title: 'management.prefillSessions.labels.notLoggedInSession',
      badges: ['Xbox', 'management.prefillSessions.labels.persistentBadge']
    },
    {
      platform: 'Riot',
      authState: 'Authenticated',
      title: 'management.prefillSessions.labels.anonymousAccount:Riot Games',
      badges: ['Riot Games']
    },
    {
      platform: 'BattleNet',
      authState: 'Authenticated',
      title: 'management.prefillSessions.labels.anonymousAccount:Battle.net',
      badges: ['Battle.net']
    },
    {
      platform: 'Riot',
      accountUsername: 'RiotPlayer',
      authState: 'Authenticated',
      title: 'RiotPlayer',
      badges: ['Riot Games']
    },
    {
      platform: 'BattleNet',
      username: 'BattlePlayer',
      authState: 'Authenticated',
      title: 'BattlePlayer',
      badges: ['Battle.net']
    }
  ];

  for (const entry of cases) {
    const tree = renderSession({
      id: `${entry.platform}-${entry.title}`,
      status: 'Active',
      createdAt: '2026-09-27T00:00:00Z',
      activeRunCount: 0,
      runs: [],
      ...entry
    });
    const title = walk(tree, 'span').find((node) =>
      node.props.className?.includes('mgmt-row__title')
    );
    assert.equal(title.children[0], entry.title);
    assert.deepEqual(
      walk(tree, badge).map((node) => node.children[0]),
      entry.badges
    );
    assert.notEqual(title.children[0], 'management.prefillSessions.labels.persistentContainer');
  }
});

const prefillRun = (runId, state, patch = {}) => ({
  runId,
  snapshot: {
    state,
    startedAt: '2026-10-28T16:00:00Z',
    bytesTransferred: 0,
    currentItem: null,
    ...patch.snapshot
  },
  completedAtUtc: patch.completedAtUtc
});

test('persistent session activity and schedule counts have separate owners', () => {
  const entries = [prefillRun('first', 'downloading'), prefillRun('second', 'completed')];
  const tree = render({
    container: {
      service: 'Steam',
      sessionId: 'session',
      isRunning: true,
      activeRunCount: 1,
      runs: entries
    },
    schedules: [
      { id: 'one', name: 'Daily', enabled: true },
      { id: 'two', name: 'Weekly', enabled: false }
    ]
  });
  assert.equal(walk(tree, runs)[0].props.runs, entries);
  assert.equal(walk(tree, runs)[0].props.activeCount, 1);
  assert.equal(walk(tree, runs)[0].props.onCancel, undefined);
  const schedules = walk(tree, 'section').find(
    (node) => node.props.className === 'prefill-session-detail__schedules'
  );
  assert.equal(
    walk(schedules, badge).find((node) => node.props.className === 'badge-count'),
    undefined
  );
  assert.equal(walk(tree, region)[0].children[0].props.inert, false);
});

test('login expiry is labeled inside details and only appears for a signed-in container', () => {
  for (const isAuthenticated of [false, true]) {
    const tree = render({
      container: {
        service: 'Steam',
        sessionId: 'session',
        isRunning: true,
        isAuthenticated,
        authExpiresAtUtc: '2026-12-12T10:00:00Z'
      },
      schedules: []
    });
    const details = walk(tree, 'dl')[0];
    assert.deepEqual(
      walk(details, 'dt').map((node) => node.children[0]),
      [
        'activeSessions.labels.sessionId',
        ...(isAuthenticated ? ['prefill.persistent.reloginRequiredBy'] : [])
      ]
    );
    assert.equal(walk(details, timestamp).length, isAuthenticated ? 1 : 0);
    assert.equal(walk(tree, timestamp).length, walk(details, timestamp).length);
  }
});

test('a container whose sign-in state could not be read is not labeled as logged out', () => {
  const loginBadgeLabel = (patch) => {
    const tree = render({
      container: {
        service: 'Steam',
        sessionId: 'session',
        isRunning: true,
        isAuthenticated: false,
        needsRelogin: false,
        ...patch
      },
      schedules: []
    });
    const titleLine = walk(tree, 'div').find(
      (node) => node.props.className === 'session-row__titleline'
    );
    return walk(titleLine, badge)[0].children;
  };
  const base = 'management.prefillSessions.persistentSessions.status';
  assert.deepEqual(loginBadgeLabel({ authUnknown: true }), ['status.words.unknown']);
  assert.deepEqual(loginBadgeLabel({ authUnknown: false }), [`${base}.notLoggedIn`]);
  assert.deepEqual(loginBadgeLabel({ authUnknown: true, isAuthenticated: true }), [
    `${base}.authenticated`
  ]);
});

test('neutral buttons have no decorative ring and retain keyboard focus styling', () => {
  const css = readFileSync(
    new URL('../src/styles/components/buttons.css', import.meta.url),
    'utf8'
  );
  assert.match(css, /\.btn-field-surface\s*\{[^}]*box-shadow: none;/);
  assert.doesNotMatch(css, /box-shadow:\s*inset/);
  assert.match(css, /button:focus-visible,[\s\S]*?outline: 2px solid var\(--theme-border-focus\);/);
  assert.doesNotMatch(css, /\.btn-icon-square:focus-visible\s*\{[^}]*outline:\s*none/);
});

test('active prefill progress is the shared thin ProgressBar, not a styled native progress', () => {
  const css = readFileSync(new URL('../src/styles/features/prefill.css', import.meta.url), 'utf8');
  const card = readFileSync(
    new URL('../src/components/features/prefill/PrefillProgressCard.tsx', import.meta.url),
    'utf8'
  );
  assert.match(card, /<ProgressBar[^>]*height="sm"/);
  assert.doesNotMatch(card, /<progress\b/);
  assert.doesNotMatch(css, /prefill-run-progress/);
});

test('a container row names the game and bytes of the run it describes', () => {
  const text = (node) =>
    typeof node === 'object' && node !== null ? node.children.flatMap(text) : [String(node)];
  const meta = (container) =>
    text(
      walk(
        render({
          container: { service: 'Steam', sessionId: 'session', ...container },
          schedules: []
        }),
        'div'
      ).find((node) => node.props.className === 'mgmt-row__meta session-row__meta')
    ).join('');
  const game = { snapshot: { currentItem: { name: 'Portal' }, bytesTransferred: 2048 } };
  assert.match(
    meta({ isRunning: true, activeRunCount: 1, runs: [prefillRun('a', 'downloading', game)] }),
    /prefilling.*2048/s
  );
  // The server still counts a run active for a moment after it ends; the row then names no game.
  const ended = meta({
    isRunning: true,
    activeRunCount: 1,
    runs: [prefillRun('a', 'completed', { ...game, completedAtUtc: '2026-10-28T16:01:00Z' })]
  });
  assert.match(ended, /prefillingGeneric/);
  assert.doesNotMatch(ended, /Portal/);
  assert.doesNotMatch(meta({ isRunning: true, activeRunCount: 0, runs: [] }), /prefilling/);
});

const liftSectionFunction = (name, pick) => {
  const declaration = findSoleNode(
    source,
    `${name} declaration`,
    (node) => ts.isVariableDeclaration(node) && node.name.getText(source) === name
  );
  const js = transpile(
    `const lifted = ${pick(declaration.initializer).getText(source)};`,
    ts.ModuleKind.CommonJS
  );
  return (scope) =>
    new Function(...Object.keys(scope), `${js}\nreturn lifted;`)(...Object.values(scope));
};
const liftLoadHistory = liftSectionFunction('loadHistory', (node) => node.arguments[0]);
const liftLoadSessions = liftSectionFunction('loadSessions', (node) => node.arguments[0]);
const liftHistoryHandler = liftSectionFunction('handlePrefillHistoryUpdated', (node) => node);
const liftStoreHistory = liftSectionFunction('storeHistory', (node) => node.arguments[0]);
const liftFinishHistoryRead = liftSectionFunction('finishHistoryRead', (node) => node.arguments[0]);

// The two helpers every history reader calls; they read the scope's refs and setters.
const withHistoryHelpers = (scope) => {
  scope.storeHistory = liftStoreHistory(scope);
  scope.finishHistoryRead = liftFinishHistoryRead(scope);
  return scope;
};

const settle = () => new Promise((resolve) => setImmediate(resolve));

// One section's worth of state, with every history read held open until the test answers it.
const historySection = () => {
  const reads = [];
  const stored = { current: {} };
  const errors = [];
  const scheduled = [];
  const newestHistoryReadRef = { current: new Map() };
  const scope = withHistoryHelpers({
    ApiService: {
      getPrefillSessionHistory: (sessionId) =>
        new Promise((resolve, reject) => reads.push({ sessionId, resolve, reject })),
      getPrefillSessions: async () => ({
        sessions: [{ sessionId: 'session' }],
        totalCount: 1
      }),
      getActivePrefillSessions: async () => []
    },
    t: (key) => key,
    onError: (message, error) => errors.push({ message, error }),
    setHistoryData: (update) => {
      stored.current = typeof update === 'function' ? update(stored.current) : update;
    },
    setLoadingHistory: () => undefined,
    setExpandedHistory: () => undefined,
    setSessions: () => undefined,
    setAnsweredFilters: () => undefined,
    setActiveSessions: () => undefined,
    setTotalCount: () => undefined,
    setCacheRoute: () => undefined,
    setHasLoadedSessions: () => undefined,
    setLoadingSessions: () => undefined,
    setSessionsError: () => undefined,
    getErrorMessage: String,
    mockMode: false,
    page: 1,
    pageSize: 10,
    statusFilter: '',
    platformFilter: 'all',
    sessionsRequestRef: { current: 0 },
    sessionPushesRef: { current: new Map() },
    ...pushOrder,
    newestHistoryReadRef,
    pendingHistoryRef: { current: new Set() },
    failingHistoryRef: { current: new Set() },
    scheduleHistoryRefresh: (callback) => scheduled.push(callback)
  });
  const onEvent = liftHistoryHandler(scope);
  return {
    reads,
    stored,
    errors,
    scheduled,
    newestHistoryReadRef,
    loadHistory: liftLoadHistory(scope),
    loadSessions: liftLoadSessions(scope),
    // An event, then the refresh the section schedules for it.
    async event(sessionId) {
      void onEvent({ sessionId });
      const callbacks = scheduled.splice(0);
      callbacks.at(-1)?.();
      await settle();
    },
    rows: (label) => [{ appName: label }]
  };
};

test('an older history read answered last never replaces a newer one', async () => {
  const section = historySection();
  void section.loadHistory('session');
  await section.event('session');
  assert.equal(section.reads.length, 2);
  section.reads[1].resolve(section.rows('event'));
  await settle();
  section.reads[0].resolve(section.rows('expand'));
  await settle();
  assert.deepEqual(section.stored.current.session, section.rows('event'));
});

test('the page-load read answered after an event read does not replace it', async () => {
  const section = historySection();
  await section.loadSessions();
  await settle();
  assert.equal(section.reads.length, 1);
  await section.event('session');
  assert.equal(section.reads.length, 2);
  section.reads[1].resolve(section.rows('event'));
  await settle();
  section.reads[0].resolve(section.rows('page load'));
  await settle();
  assert.deepEqual(section.stored.current.session, section.rows('event'));
});

test('an event read that never answers does not stop the next one', async () => {
  const section = historySection();
  await section.event('session');
  await section.event('session');
  assert.equal(section.reads.length, 2);
  section.reads[1].resolve(section.rows('second'));
  await settle();
  assert.deepEqual(section.stored.current.session, section.rows('second'));
});

test('events schedule one refresh each and a refresh reads each waiting session once', async () => {
  const section = historySection();
  const onEvent = liftHistoryHandler(
    withHistoryHelpers({
      pendingHistoryRef: { current: new Set() },
      scheduleHistoryRefresh: (callback) => section.scheduled.push(callback),
      newestHistoryReadRef: section.newestHistoryReadRef,
      failingHistoryRef: { current: new Set() },
      ApiService: {
        getPrefillSessionHistory: (sessionId) =>
          new Promise((resolve, reject) => section.reads.push({ sessionId, resolve, reject }))
      },
      setHistoryData: () => undefined,
      setLoadingHistory: () => undefined,
      onError: () => undefined,
      t: (key) => key
    })
  );
  void onEvent({ sessionId: 'first' });
  void onEvent({ sessionId: 'first' });
  void onEvent({ sessionId: 'second' });
  assert.equal(section.scheduled.length, 3);
  section.scheduled.at(-1)();
  assert.deepEqual(
    section.reads.map((read) => read.sessionId),
    ['first', 'second']
  );
});

test('a run of failed history reads reports once, and a read that answers re-arms the report', async () => {
  const section = historySection();
  for (let attempt = 0; attempt < 3; attempt++) {
    await section.event('session');
    section.reads[attempt].reject(new Error('down'));
    await settle();
  }
  assert.equal(section.errors.length, 1);
  assert.equal(section.errors[0].message, 'management.prefillSessions.errors.loadHistory');
  await section.event('session');
  section.reads[3].resolve(section.rows('back'));
  await settle();
  await section.event('session');
  section.reads[4].reject(new Error('down again'));
  await settle();
  assert.equal(section.errors.length, 2);
});

test('reads still open when the section closes store nothing and report nothing', async () => {
  const section = historySection();
  await section.event('session');
  await section.event('session');
  section.newestHistoryReadRef.current.clear();
  section.reads[0].reject(new Error('down'));
  section.reads[1].resolve(section.rows('late'));
  await settle();
  assert.equal(section.errors.length, 0);
  assert.deepEqual(section.stored.current, {});
});

test('ended session rows show a status badge with the map level and no dot; never both together', () => {
  const historyRow = (status, isLive = false) => ({
    id: 1,
    sessionId: `hist-${status}`,
    containerName: `prefill-${status}`,
    platform: 'Steam',
    username: 'steamuser',
    status,
    isAuthenticated: isLive,
    isLive,
    createdAtUtc: '2026-12-08T10:00:00Z',
    endedAtUtc: isLive ? undefined : '2026-12-08T10:30:00Z',
    expiresAtUtc: '2026-12-08T14:00:00Z'
  });

  const isStatusBadge = (node) => {
    const label = String(node.children[0]);
    return (
      label.startsWith('management.prefillSessions.statusBadges.') ||
      label.startsWith('status.words.')
    );
  };

  const endedCases = [
    { status: 'Failed', key: 'status.words.failed', level: 'error' },
    { status: 'Canceled', key: 'status.words.canceled', level: 'neutral' },
    {
      status: 'Orphaned',
      key: 'management.prefillSessions.statusBadges.orphaned',
      level: 'neutral'
    },
    { status: 'Cleaned', key: 'management.prefillSessions.statusBadges.cleaned', level: 'neutral' }
  ];

  for (const { status, key, level } of endedCases) {
    const tree = renderSession(historyRow(status, false), { isLive: false });
    const dots = walk(tree, dot);
    const statusBadges = walk(tree, badge).filter(isStatusBadge);
    assert.equal(dots.length, 0, `${status} row must not draw a dot`);
    assert.equal(statusBadges.length, 1, `${status} row must draw one status badge`);
    assert.equal(statusBadges[0].props.variant, level);
    assert.equal(statusBadges[0].children[0], key);
  }

  // A live sessions/active row in Failed still shows the red Failed badge and no dot.
  const activeFailedTree = renderSession(
    {
      id: 'daemon-err',
      containerName: 'prefill-daemon-err',
      platform: 'Steam',
      username: 'steamuser',
      status: 'Failed',
      authState: 'Authenticated',
      createdAt: '2026-12-08T10:00:00Z',
      activeRunCount: 0,
      runs: []
    },
    { isLive: true }
  );
  assert.equal(walk(activeFailedTree, dot).length, 0);
  const activeFailedBadges = walk(activeFailedTree, badge).filter(isStatusBadge);
  assert.equal(activeFailedBadges.length, 1);
  assert.equal(activeFailedBadges[0].props.variant, 'error');
  assert.equal(activeFailedBadges[0].children[0], 'status.words.failed');

  // A history row with isLive: true in Failed still checks status before liveness.
  const liveHistoryFailedTree = renderSession(historyRow('Failed', true), { isLive: true });
  assert.equal(walk(liveHistoryFailedTree, dot).length, 0);
  const liveHistoryFailedBadges = walk(liveHistoryFailedTree, badge).filter(isStatusBadge);
  assert.equal(liveHistoryFailedBadges.length, 1);
  assert.equal(liveHistoryFailedBadges[0].props.variant, 'error');
  assert.equal(liveHistoryFailedBadges[0].children[0], 'status.words.failed');

  // A history row with isLive: false in Active draws the neutral dot and no status badge.
  const nonLiveActiveTree = renderSession(historyRow('Active', false), { isLive: false });
  const nonLiveActiveDots = walk(nonLiveActiveTree, dot);
  const nonLiveActiveStatusBadges = walk(nonLiveActiveTree, badge).filter(isStatusBadge);
  assert.equal(nonLiveActiveDots.length, 1);
  assert.equal(nonLiveActiveDots[0].props.tone, 'neutral');
  assert.equal(nonLiveActiveDots[0].props.state, undefined);
  assert.equal(nonLiveActiveStatusBadges.length, 0);

  // A live Active row draws a green presence dot (or blue info dot while prefilling) and no status badge.
  const liveActiveTree = renderSession(
    {
      id: 'daemon-live',
      platform: 'Steam',
      username: 'steamuser',
      status: 'Active',
      authState: 'Authenticated',
      createdAt: '2026-12-08T10:00:00Z',
      activeRunCount: 0,
      runs: []
    },
    { isLive: true }
  );
  assert.equal(walk(liveActiveTree, dot).length, 1);
  assert.equal(walk(liveActiveTree, dot)[0].props.tone, 'success');
  assert.equal(walk(liveActiveTree, badge).filter(isStatusBadge).length, 0);

  const prefillingTree = renderSession(
    {
      id: 'daemon-prefilling',
      platform: 'Steam',
      username: 'steamuser',
      status: 'Active',
      authState: 'Authenticated',
      createdAt: '2026-12-08T10:00:00Z',
      activeRunCount: 1,
      runs: []
    },
    { isLive: true }
  );
  assert.equal(walk(prefillingTree, dot).length, 1);
  assert.equal(walk(prefillingTree, dot)[0].props.tone, 'info');
  assert.equal(walk(prefillingTree, badge).filter(isStatusBadge).length, 0);
});

test('ended and active session rows render shared status words in English and Chinese', () => {
  const historyRow = (status, isLive = false) => ({
    id: 1,
    sessionId: `hist-${status}`,
    containerName: `prefill-${status}`,
    platform: 'Steam',
    username: 'steamuser',
    status,
    isAuthenticated: isLive,
    isLive,
    createdAtUtc: '2026-12-08T10:00:00Z',
    endedAtUtc: isLive ? undefined : '2026-12-08T10:30:00Z',
    expiresAtUtc: '2026-12-08T14:00:00Z'
  });

  const expectedByLang = {
    en: {
      Failed: 'Failed',
      Canceled: 'Canceled',
      Orphaned: 'Orphaned',
      Cleaned: 'Cleaned',
      Active: 'Active'
    },
    zh: {
      Failed: '失败',
      Canceled: '已取消',
      Orphaned: '孤儿',
      Cleaned: '已清理',
      Active: '活跃'
    }
  };

  for (const lang of ['en', 'zh']) {
    const t = appTranslator.getFixedT(lang);
    for (const status of ['Failed', 'Canceled', 'Orphaned', 'Cleaned']) {
      const tree = renderSession(historyRow(status, false), { isLive: false, t });
      const badges = walk(tree, badge).map((node) => node.children[0]);
      assert.equal(
        badges.at(-1),
        expectedByLang[lang][status],
        `${lang}: ${status} history row status badge`
      );
    }

    const activeFailedTree = renderSession(
      {
        id: 'daemon-err',
        containerName: 'prefill-daemon-err',
        platform: 'Steam',
        username: 'steamuser',
        status: 'Failed',
        authState: 'Authenticated',
        createdAt: '2026-12-08T10:00:00Z',
        activeRunCount: 0,
        runs: []
      },
      { isLive: true, t }
    );
    assert.equal(
      walk(activeFailedTree, badge).at(-1).children[0],
      expectedByLang[lang].Failed,
      `${lang}: live Failed row reads Failed`
    );

    const liveActiveTree = renderSession(
      {
        id: 'daemon-live',
        platform: 'Steam',
        username: 'steamuser',
        status: 'Active',
        authState: 'Authenticated',
        createdAt: '2026-12-08T10:00:00Z',
        activeRunCount: 0,
        runs: []
      },
      { isLive: true, t }
    );
    assert.equal(
      walk(liveActiveTree, dot)[0].props.label,
      expectedByLang[lang].Active,
      `${lang}: live Active dot label`
    );

    const runningPersistent = render(
      {
        container: { service: 'Steam', sessionId: 'session', isRunning: true },
        schedules: []
      },
      { t }
    );
    assert.equal(
      walk(runningPersistent, dot)[0].props.label,
      t('status.words.running'),
      `${lang}: running persistent container label`
    );
    const stoppedPersistent = render(
      {
        container: { service: 'Steam', sessionId: 'session', isRunning: false },
        schedules: []
      },
      { t }
    );
    assert.equal(
      walk(stoppedPersistent, dot)[0].props.label,
      t('prefill.persistent.stopped'),
      `${lang}: stopped persistent container label`
    );
  }
});

test('expanded history row renders Running in English and Chinese and treats completed Running rows as Completed', () => {
  const expectedByLang = {
    en: { running: 'Running', completed: 'Completed' },
    zh: { running: '运行中', completed: '已完成' }
  };

  for (const lang of ['en', 'zh']) {
    const t = appTranslator.getFixedT(lang);
    const runningTree = renderSession(
      {
        id: 'daemon-history',
        platform: 'Steam',
        username: 'steamuser',
        status: 'Active',
        authState: 'Authenticated',
        createdAt: '2026-12-08T10:00:00Z',
        activeRunCount: 1,
        runs: []
      },
      {
        isLive: true,
        t,
        isHistoryExpanded: true,
        history: [
          {
            id: 1,
            appId: '730',
            appName: 'Counter-Strike 2',
            status: 'Running',
            bytesDownloaded: 512,
            totalBytes: 1024,
            startedAtUtc: '2026-12-08T10:05:00Z'
          },
          {
            id: 2,
            appId: '440',
            appName: 'Team Fortress 2',
            status: 'Running',
            bytesDownloaded: 1024,
            totalBytes: 1024,
            startedAtUtc: '2026-12-08T10:00:00Z',
            completedAtUtc: '2026-12-08T10:04:00Z'
          }
        ]
      }
    );
    const historyRegion = walk(runningTree, region)[0];
    const historyBadges = walk(historyRegion, badge);
    assert.equal(historyBadges.length, 2, `${lang}: expected two history badges`);
    assert.equal(historyBadges[0].props.variant, 'info');
    assert.equal(historyBadges[0].children[0], expectedByLang[lang].running);
    assert.equal(historyBadges[1].props.variant, 'success');
    assert.equal(historyBadges[1].children[0], expectedByLang[lang].completed);
  }
});

test('a game without a name shows its app number in the session history and in the running row', () => {
  const session = {
    id: 'unnamed-games',
    platform: 'Steam',
    username: 'steamuser',
    status: 'Active',
    authState: 'Authenticated',
    createdAt: '2026-12-08T10:00:00Z',
    activeRunCount: 1
  };
  const text = (node) =>
    typeof node === 'object' && node !== null ? node.children.flatMap(text) : [String(node)];
  const names = ['', '  ', null, undefined, 'Portal 2'];
  const shown = ['App 30', 'App 30', 'App 30', 'App 30', 'Portal 2'];
  const t = appTranslator.getFixedT('en');

  const tree = renderSession(
    { ...session, runs: [] },
    {
      t,
      isHistoryExpanded: true,
      history: names.map((appName, index) => ({
        id: index + 1,
        appId: '30',
        appName,
        status: 'Completed',
        bytesDownloaded: 1024,
        totalBytes: 1024,
        startedAtUtc: '2026-12-08T10:00:00Z',
        completedAtUtc: '2026-12-08T10:04:00Z'
      }))
    }
  );
  assert.deepEqual(
    walk(walk(tree, region)[0], 'span')
      .filter((node) => node.props.className?.includes('mgmt-row__title'))
      .map((node) => text(node).join('')),
    shown
  );

  const runningRow = (run) =>
    text(
      walk(renderSession({ ...session, runs: [run] }, { t }), 'div').find(
        (node) => node.props.className === 'mgmt-row__meta session-row__meta'
      ).children[0]
    ).join('');
  const running = (currentItem, patch = {}) =>
    prefillRun('run', 'downloading', { snapshot: { currentItem, bytesTransferred: 12 }, ...patch });
  assert.deepEqual(
    names.map((name) => runningRow(running({ appId: '30', name }))),
    shown.map((name) => `${name} · 12`)
  );
  // Without a game, and after the run ended, the row says that it is loading.
  const loading = `${t('management.prefillSessions.labels.loading')} · 12`;
  assert.equal(runningRow(running(null)), loading);
  assert.equal(
    runningRow(running({ appId: '30', name: '' }, { completedAtUtc: '2026-12-08T10:05:00Z' })),
    loading
  );
});
