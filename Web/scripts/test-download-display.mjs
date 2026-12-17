import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import {
  bindLifted,
  compileTree,
  findSoleNode,
  liftConstArrow,
  liftHookCallback,
  parseSource
} from './transpile-module.mjs';

const DOWNLOADS_TAB = 'src/components/features/downloads/DownloadsTab.tsx';

const serviceNames = await import(await compileTree('../src/utils/serviceDisplayName.ts'));
const liveNames = await import(
  await compileTree('../src/components/features/downloads/liveDownloadPreviews.ts')
);
const downloadGrouping = await import(
  await compileTree('../src/components/features/downloads/downloadGrouping.ts')
);
const gameDetection = await import(await compileTree('../src/utils/gameDetection.ts'));

class MemoryStorage {
  constructor(entries = []) {
    this.values = new Map(entries);
  }

  getItem(key) {
    return this.values.has(key) ? this.values.get(key) : null;
  }
}

const currentSource = parseSource(DOWNLOADS_TAB, typescript.ScriptKind.TSX);
const storageKeysNode = findSoleNode(
  currentSource,
  'STORAGE_KEYS declaration',
  (node) =>
    typescript.isVariableDeclaration(node) &&
    node.name.getText(currentSource) === 'STORAGE_KEYS' &&
    node.initializer !== undefined
);
const storageKeys = bindLifted(
  `() => (${storageKeysNode.initializer.getText(currentSource)})`,
  {}
)();

const loadHideSmallFilesSource = liftConstArrow(DOWNLOADS_TAB, 'loadHideSmallFiles');
const serviceOptionsSource = liftHookCallback(DOWNLOADS_TAB, 'useMemo', 'const groups = new Map');
const availableServicesSource = liftHookCallback(
  DOWNLOADS_TAB,
  'useMemo',
  'serviceFilterOptions.map'
);
const exportFilterNode = findSoleNode(currentSource, 'download export filter', (node) => {
  if (!typescript.isCallExpression(node) || node.arguments.length !== 1) return false;
  if (!typescript.isPropertyAccessExpression(node.expression)) return false;
  const [argument] = node.arguments;
  return (
    node.expression.name.getText(currentSource) === 'filter' &&
    typescript.isArrowFunction(argument) &&
    argument.getText(currentSource).includes('settings.hideSmallFiles')
  );
});
const exportFilterSource = exportFilterNode.arguments[0].getText(currentSource);

const getInitializer = (sourceFile, name, contains = '') => {
  const declaration = findSoleNode(sourceFile, `${name} initializer`, (node) => {
    if (!typescript.isVariableDeclaration(node) || node.name.getText(sourceFile) !== name) {
      return false;
    }
    if (node.initializer === undefined) return false;
    return contains === '' || node.initializer.getText(sourceFile).includes(contains);
  });
  return declaration.initializer.getText(sourceFile);
};

const runInitializer = (sourceFile, name, bindings, contains = '') =>
  bindLifted(`() => (${getInitializer(sourceFile, name, contains)})`, bindings)();

const translate = (key, values = {}) => {
  if (key === 'downloads.active.depotLabel') return `Depot ${values.depotId}`;
  if (key === 'downloads.tab.groups.unknownOther') return 'Unknown/Other';
  if (key === 'downloads.tab.groups.steamApp') return `Steam App ${values.appId}`;
  if (key === 'downloads.tab.groups.serviceDownloads') return `${values.service} Downloads`;
  if (key === 'dashboard.downloadsPanel.serviceGroup') return `${values.service} Downloads`;
  if (key === 'downloads.tab.retro.gameFallback') return 'Unknown Game';
  return key;
};

const recentSource = parseSource(
  'src/components/features/dashboard/RecentDownloadsPanel.tsx',
  typescript.ScriptKind.TSX
);

const currentTitle = (game) =>
  runInitializer(
    recentSource,
    'displayName',
    {
      game,
      getLiveGameDisplayName: liveNames.getLiveGameDisplayName,
      formatServiceLabel: serviceNames.formatServiceLabel,
      formatDownloadTitle: serviceNames.formatDownloadTitle,
      t: translate
    },
    'getLiveGameDisplayName'
  );

const makeServiceOptions = (serviceFilterOptions) => {
  const availableServices = bindLifted(availableServicesSource, { serviceFilterOptions })();
  const t = (key) => (key === 'downloads.tab.filters.allServices' ? 'All Services' : key);
  const options = bindLifted(serviceOptionsSource, {
    availableServices,
    getServiceFilterKey: serviceNames.getServiceFilterKey,
    formatServiceLabel: serviceNames.formatServiceLabel,
    t
  })();
  return { availableServices, options };
};

test('service options keep every service, fold aliases once, and never add a divider', () => {
  const cases = [
    {
      name: 'all large',
      input: [
        { service: 'steam', hasLargeFiles: true },
        { service: 'wsus', hasLargeFiles: true }
      ],
      expected: [
        { value: 'all', label: 'All Services' },
        { value: 'steam', label: 'Steam' },
        { value: 'wsus', label: 'Wsus' }
      ]
    },
    {
      name: 'all small',
      input: [
        { service: 'steam', hasLargeFiles: false },
        { service: 'wsus', hasLargeFiles: false }
      ],
      expected: [
        { value: 'all', label: 'All Services' },
        { value: 'steam', label: 'Steam' },
        { value: 'wsus', label: 'Wsus' }
      ]
    },
    {
      name: 'mixed aliases',
      input: [
        { service: 'xboxlive', hasLargeFiles: false },
        { service: 'steam', hasLargeFiles: true },
        { service: 'microsoft', hasLargeFiles: false },
        { service: 'xbox', hasLargeFiles: true },
        { service: 'steam', hasLargeFiles: false }
      ],
      expected: [
        { value: 'all', label: 'All Services' },
        { value: 'xbox', label: 'Xbox' },
        { value: 'steam', label: 'Steam' }
      ]
    }
  ];

  for (const scenario of cases) {
    const before = structuredClone(scenario.input);
    const { options } = makeServiceOptions(scenario.input);
    assert.deepEqual(options, scenario.expected, scenario.name);
    assert.ok(
      options.every((option) => option.value !== 'divider'),
      scenario.name
    );
    assert.deepEqual(scenario.input, before, `${scenario.name} input stays unchanged`);
  }
});

test('every Blizzard service name, a region suffix included, is Blizzard and no other is', () => {
  for (const service of ['blizzard', 'Blizzard', 'blizzard-eu', 'battlenet', 'battle.net']) {
    assert.equal(serviceNames.isBlizzardService(service), true, service);
  }
  for (const service of ['steam', 'riot', 'wsus', 'epicgames', 'xboxlive']) {
    assert.equal(serviceNames.isBlizzardService(service), false, service);
  }
});

test('every Blizzard check of the normal view draws a blizzard-eu group as Blizzard', () => {
  const normalViewPath = 'src/components/features/downloads/NormalView.tsx';
  const normalView = parseSource(normalViewPath, typescript.ScriptKind.TSX);
  const initializers = [];
  const visit = (node) => {
    if (
      typescript.isVariableDeclaration(node) &&
      node.name.getText(normalView) === 'isBlizzard' &&
      node.initializer !== undefined
    ) {
      initializers.push(node.initializer.getText(normalView));
    }
    typescript.forEachChild(node, visit);
  };
  visit(normalView);
  assert.equal(initializers.length, 3, 'the normal view has three Blizzard checks');
  for (const initializer of initializers) {
    const isBlizzard = bindLifted(`() => (${initializer})`, {
      serviceLower: 'blizzard-eu',
      isBlizzardService: serviceNames.isBlizzardService
    })();
    assert.equal(isBlizzard, true, initializer);
  }
});

test('hide-small-files storage keeps current and legacy semantics', () => {
  const load = (entries) =>
    bindLifted(loadHideSmallFilesSource, {
      storage: new MemoryStorage(entries),
      STORAGE_KEYS: storageKeys
    })();

  assert.equal(load([]), false);
  assert.equal(load([[storageKeys.HIDE_SMALL_FILES, 'true']]), true);
  assert.equal(load([[storageKeys.HIDE_SMALL_FILES, 'false']]), false);
  assert.equal(load([[storageKeys.LEGACY_SHOW_SMALL_FILES, 'false']]), true);
  assert.equal(load([[storageKeys.LEGACY_SHOW_SMALL_FILES, 'true']]), false);
  assert.equal(
    load([
      [storageKeys.HIDE_SMALL_FILES, 'false'],
      [storageKeys.LEGACY_SHOW_SMALL_FILES, 'false']
    ]),
    false,
    'the current key takes precedence over the legacy key'
  );
});

test('the shipped export filter still removes only positive files below one MiB', () => {
  const rows = [
    { id: 1, totalBytes: 0, clientIp: '10.0.0.1', service: 'steam', cacheHitPercent: 0 },
    { id: 2, totalBytes: 512_000, clientIp: '10.0.0.1', service: 'steam', cacheHitPercent: 0 },
    { id: 3, totalBytes: 1_048_575, clientIp: '10.0.0.1', service: 'steam', cacheHitPercent: 0 },
    { id: 4, totalBytes: 1_048_576, clientIp: '10.0.0.1', service: 'steam', cacheHitPercent: 0 },
    { id: 5, totalBytes: 2_000_000, clientIp: '10.0.0.1', service: 'steam', cacheHitPercent: 0 }
  ];
  const settings = {
    hideMetadata: false,
    hideSmallFiles: true,
    hideLocalhost: false,
    hideEvicted: false,
    hideUnknownGames: false,
    hitMissFilter: 'all',
    selectedService: 'all'
  };
  const predicate = bindLifted(exportFilterSource, {
    settings,
    evictedDataMode: 'show',
    isUnmappedSteam: () => false,
    getServiceFilterKey: serviceNames.getServiceFilterKey,
    selectedClientIps: null,
    query: '',
    queryMatchesUnknownLabel: false
  });

  assert.deepEqual(
    rows.filter(predicate).map((row) => row.id),
    [1, 4, 5]
  );
  settings.hideSmallFiles = false;
  assert.deepEqual(
    rows.filter(predicate).map((row) => row.id),
    [1, 2, 3, 4, 5]
  );
});

test('the shared helper preserves real titles and lowercases recognized service placeholders', () => {
  const cases = [
    ['Xbox Live', 'microsoft', 'Existing', 'xbox'],
    [undefined, 'xboxlive', 'Existing', 'xbox'],
    ['Windows Update', 'wsus', 'Existing', 'wsus'],
    ['Epic Games', 'epicgames', 'Existing', 'epicgames'],
    ['Riot Games', 'riot', 'Existing', 'riot'],
    ['Steam App 730', 'steam', 'Existing', 'Steam App 730'],
    [undefined, 'steam', 'Depot 731', 'Depot 731'],
    ['Forza Horizon 5', 'xboxlive', 'Existing', 'Forza Horizon 5'],
    ['Xbox Live Arcade Collection', 'microsoft', 'Existing', 'Xbox Live Arcade Collection'],
    ['Windows Update', 'steam', 'Existing', 'Windows Update']
  ];
  for (const [gameName, service, emptyName, expected] of cases) {
    assert.equal(liveNames.getGameDisplayName(gameName, service, emptyName), expected);
  }
});

test('a live preview takes its resolved state and title from the tracker flag', () => {
  const epicGame = (gameNameResolved) => ({
    key: `epic|10.0.0.9|${gameNameResolved ? 'name:epic games' : 'service'}`,
    depotId: 0,
    gameName: 'Epic Games',
    gameNameResolved,
    steamAppId: null,
    service: 'epic',
    clientIp: '10.0.0.9',
    bytesPerSecond: 1_000,
    totalBytes: 2_000,
    requestCount: 1,
    cacheHitBytes: 0,
    cacheMissBytes: 2_000,
    cacheHitPercent: 0,
    isEvicted: false,
    firstSeenUtc: '2026-09-30T12:00:00.000Z',
    lastSeenUtc: '2026-09-30T12:00:05.000Z',
    activeUntilUtc: '2026-09-30T12:00:20.000Z',
    sources: [{ datasources: ['primary'], depotIds: [] }]
  });
  const preview = (gameNameResolved) =>
    liveNames.reconcileLivePreviews({
      gameSpeeds: [epicGame(gameNameResolved)],
      windowSeconds: 2,
      downloads: []
    })[0];

  assert.equal(preview(true).displayName, 'Epic Games');
  assert.equal(preview(true).hasResolvedGame, true);
  assert.equal(preview(false).displayName, 'epic');
  assert.equal(preview(false).hasResolvedGame, false);
});

test('single-download grouping changes only the visible title', () => {
  const source = {
    id: 71,
    gameName: 'Windows Update',
    service: 'wsus',
    totalBytes: 2_000_000,
    cacheHitBytes: 1_500_000,
    cacheMissBytes: 500_000,
    clientIp: '10.0.0.7',
    startTimeUtc: '2026-09-25T12:00:00Z',
    isEvicted: false
  };
  const before = structuredClone(source);
  const group = downloadGrouping.toGroup(source);

  assert.equal(group.name, 'Wsus');
  assert.equal(group.service, 'wsus');
  assert.equal(group.hasRealGameName, false);
  assert.deepEqual(group.downloadIds, [71]);
  assert.deepEqual(source, before);
});

test('event grouping executes the shipped name expression without changing group identity', () => {
  const groupSource = liftConstArrow(
    'src/components/features/events/EventList.tsx',
    'groupDownloadsByGame'
  );
  const groupDownloadsByGame = bindLifted(groupSource, {
    getServiceFilterKey: serviceNames.getServiceFilterKey,
    getGameDisplayName: liveNames.getGameDisplayName,
    formatDownloadTitle: serviceNames.formatDownloadTitle,
    downloadGameKey: gameDetection.downloadGameKey
  });
  const rows = [
    { service: 'wsus', gameName: 'Windows Update', totalBytes: 10 },
    { service: 'wsus', gameName: 'Windows Update', totalBytes: 20 },
    { service: 'xboxlive', gameName: 'Forza Horizon 5', xboxAppId: '9N1', totalBytes: 30 }
  ];
  const groups = groupDownloadsByGame(rows, 'Unknown');

  // A nameless group reads its service's label, as every other download list does.
  assert.deepEqual(groups, [
    { name: 'Wsus', service: 'wsus', totalBytes: 30, count: 2 },
    { name: 'Forza Horizon 5', service: 'xboxlive', totalBytes: 30, count: 1 }
  ]);
});

test('DownloadsTab conversion corrects ordinary titles and preserves special branches', () => {
  const toDownloadGroupSource = liftHookCallback(DOWNLOADS_TAB, 'useCallback', 'let name: string');
  const toDownloadGroup = bindLifted(toDownloadGroupSource, {
    t: translate,
    formatDownloadTitle: serviceNames.formatDownloadTitle,
    formatServiceLabel: serviceNames.formatServiceLabel,
    getServiceFilterKey: serviceNames.getServiceFilterKey,
    getGameDisplayName: liveNames.getGameDisplayName
  });
  const baseRow = {
    id: 'game-wsus',
    appName: 'Windows Update',
    service: 'wsus',
    steamAppId: null,
    groupType: 'game',
    downloadIds: [1],
    totalBytes: 10,
    cacheHitBytes: 5,
    cacheMissBytes: 5,
    clientIps: ['10.0.0.1'],
    startTimeUtc: '2026-09-25T12:00:00Z',
    lastStartTimeUtc: '2026-09-25T12:00:00Z',
    requestCount: 1,
    isEvicted: false,
    isPartiallyEvicted: false,
    hasRealGameName: false
  };
  assert.equal(toDownloadGroup(baseRow, []).name, 'Wsus');
  assert.equal(toDownloadGroup({ ...baseRow, id: 'unknown-other' }, []).name, 'Unknown/Other');
  assert.equal(
    toDownloadGroup({ ...baseRow, id: 'service-wsus', appName: 'wsus' }, []).name,
    'Wsus Downloads'
  );
  assert.equal(
    toDownloadGroup(
      { ...baseRow, id: 'steam-730', service: 'steam', steamAppId: 730, appName: 'Steam' },
      []
    ).name,
    'Steam App 730'
  );
});

test('dashboard title expressions execute the shared decision for active, recent, and grouped rows', () => {
  const activeSource = parseSource(
    'src/components/features/downloads/ActiveDownloadsView.tsx',
    typescript.ScriptKind.TSX
  );
  // A game whose title is its service's label keeps that title when the tracker resolved it.
  const resolvedEpic = {
    gameName: 'Epic Games',
    gameNameResolved: true,
    service: 'epic',
    depotId: 0
  };
  // The Downloads page Active tab draws the same title as the Dashboard row for each game,
  // including a nameless steam row with no depot, which reads "Steam" on both.
  for (const game of [
    { gameName: 'Xbox Live', gameNameResolved: false, service: 'microsoft', depotId: 0 },
    resolvedEpic,
    { ...resolvedEpic, gameNameResolved: false },
    { gameName: '', gameNameResolved: false, service: 'wsus', depotId: 0 },
    { gameName: '', gameNameResolved: false, service: 'steam', depotId: 0 }
  ]) {
    assert.equal(
      runInitializer(
        activeSource,
        'displayName',
        {
          game,
          getLiveGameDisplayName: liveNames.getLiveGameDisplayName,
          formatServiceLabel: serviceNames.formatServiceLabel,
          formatDownloadTitle: serviceNames.formatDownloadTitle,
          t: translate
        },
        'getLiveGameDisplayName'
      ),
      currentTitle(game)
    );
  }
  assert.equal(
    currentTitle({ gameName: '', gameNameResolved: false, service: 'steam', depotId: 0 }),
    'Steam'
  );

  assert.equal(
    currentTitle({
      gameName: 'Windows Update',
      gameNameResolved: false,
      service: 'wsus',
      depotId: 0
    }),
    'Wsus'
  );
  assert.equal(currentTitle(resolvedEpic), 'Epic Games');

  const singleItem = {
    service: 'wsus',
    gameName: 'Windows Update',
    depotId: 0,
    totalBytes: 10,
    cacheHitPercent: 0,
    cacheHitBytes: 0,
    startTimeUtc: '2026-09-25T12:00:00Z',
    clientIp: '10.0.0.1',
    isEvicted: false
  };
  const singleDisplay = runInitializer(recentSource, 'display', {
    isGroup: false,
    isServiceBucket: false,
    item: singleItem,
    t: translate,
    getGameDisplayName: liveNames.getGameDisplayName,
    formatServiceLabel: serviceNames.formatServiceLabel,
    formatDownloadTitle: serviceNames.formatDownloadTitle
  });
  assert.equal(singleDisplay.name, 'Wsus');

  const groupedDisplay = runInitializer(recentSource, 'display', {
    isGroup: true,
    isServiceBucket: false,
    item: {
      ...singleItem,
      id: 'game-wsus',
      name: 'Windows Update',
      downloadIds: [1],
      lastSeen: '2026-09-25T12:00:00Z',
      clientIps: ['10.0.0.1'],
      count: 1,
      isPartiallyEvicted: false
    },
    t: translate,
    getGameDisplayName: liveNames.getGameDisplayName,
    formatServiceLabel: serviceNames.formatServiceLabel,
    formatDownloadTitle: serviceNames.formatDownloadTitle,
    downloadGameKey: gameDetection.downloadGameKey
  });
  assert.equal(groupedDisplay.name, 'Wsus');
});

test('dashboard live preview rows format raw service keys to match active rows and keep real titles', () => {
  const livePreviewTitle = (preview) =>
    runInitializer(
      recentSource,
      'displayName',
      {
        preview,
        formatDownloadTitle: serviceNames.formatDownloadTitle,
        t: translate
      },
      'preview.displayName'
    );

  const wsusGame = {
    key: 'wsus|10.0.0.9|service',
    depotId: 0,
    gameName: 'Windows Update',
    gameNameResolved: false,
    steamAppId: null,
    service: 'wsus',
    clientIp: '10.0.0.9',
    bytesPerSecond: 1_000,
    totalBytes: 2_000,
    requestCount: 1,
    cacheHitBytes: 0,
    cacheMissBytes: 2_000,
    cacheHitPercent: 0,
    isEvicted: false,
    firstSeenUtc: '2026-09-30T12:00:00.000Z',
    lastSeenUtc: '2026-09-30T12:00:05.000Z',
    activeUntilUtc: '2026-09-30T12:00:20.000Z',
    sources: [{ datasources: ['primary'], depotIds: [] }]
  };
  const wsusPreview = liveNames.reconcileLivePreviews({
    gameSpeeds: [wsusGame],
    windowSeconds: 2,
    downloads: []
  })[0];
  const wsusActiveTitle = currentTitle(wsusGame);
  const wsusLiveTitle = livePreviewTitle(wsusPreview);
  assert.equal(wsusLiveTitle, 'Wsus');
  assert.equal(wsusLiveTitle, wsusActiveTitle);

  assert.equal(
    livePreviewTitle({
      displayName: 'Forza Horizon 5',
      displayNameKey: null,
      service: 'xboxlive',
      depotId: 0
    }),
    'Forza Horizon 5'
  );
  assert.equal(
    livePreviewTitle({
      displayName: 'raw fallback',
      displayNameKey: 'downloads.active.depotLabel',
      service: 'steam',
      depotId: 731
    }),
    'Depot 731'
  );
});

test('Retro rendered, alt, and measurement expressions produce the same title', () => {
  const rowSource = parseSource(
    'src/components/features/downloads/RetroRow.tsx',
    typescript.ScriptKind.TSX
  );
  const bindings = {
    data: { gameName: 'Windows Update', service: 'wsus' },
    getGameDisplayName: liveNames.getGameDisplayName,
    formatDownloadTitle: serviceNames.formatDownloadTitle,
    formatServiceLabel: serviceNames.formatServiceLabel,
    t: translate
  };
  const title = runInitializer(rowSource, 'title', bindings, 'getGameDisplayName');
  const imageTitle = runInitializer(rowSource, 'imageTitle', bindings, 'getGameDisplayName');
  assert.equal(title, 'Wsus');
  assert.equal(imageTitle, 'Wsus');

  const altUses = [];
  const visit = (node) => {
    if (
      typescript.isJsxAttribute(node) &&
      node.name.getText(rowSource) === 'alt' &&
      node.initializer?.getText(rowSource) === '{imageTitle}'
    ) {
      altUses.push(node);
    }
    typescript.forEachChild(node, visit);
  };
  visit(rowSource);
  assert.equal(altUses.length, 2);

  const viewSource = parseSource(
    'src/components/features/downloads/RetroView.tsx',
    typescript.ScriptKind.TSX
  );
  const appNameNode = findSoleNode(
    viewSource,
    'measured appName',
    (node) =>
      typescript.isPropertyAssignment(node) &&
      node.name.getText(viewSource) === 'appName' &&
      node.initializer.getText(viewSource).includes('getGameDisplayName')
  );
  const appName = bindLifted(`() => (${appNameNode.initializer.getText(viewSource)})`, bindings)();
  assert.equal(appName, title);

  // Unidentified Steam content arrives named "Unknown/Other" in English. The row draws the
  // reader's label from its flag instead, and a non-Steam title that reads the same is kept.
  const zhTranslate = (key, values = {}) =>
    key === 'downloads.tab.groups.unknownOther' ? '未知/其他' : translate(key, values);
  const titlesFor = (row) => {
    const rowBindings = { ...bindings, data: row, t: zhTranslate };
    return [
      runInitializer(rowSource, 'title', rowBindings, 'getGameDisplayName'),
      runInitializer(rowSource, 'imageTitle', rowBindings, 'getGameDisplayName'),
      bindLifted(`() => (${appNameNode.initializer.getText(viewSource)})`, rowBindings)()
    ];
  };
  assert.deepEqual(
    titlesFor({
      gameName: 'Unknown/Other',
      service: 'steam',
      steamAppId: null,
      hasRealGameName: false
    }),
    ['未知/其他', '未知/其他', '未知/其他']
  );
  assert.deepEqual(
    titlesFor({
      gameName: 'Unknown/Other',
      service: 'wsus',
      steamAppId: null,
      hasRealGameName: true
    }),
    ['Unknown/Other', 'Unknown/Other', 'Unknown/Other']
  );
});
