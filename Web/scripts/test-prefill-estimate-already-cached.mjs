import assert from 'node:assert/strict';
import test from 'node:test';
import { commandCard, confirmOpen, runCard, t } from './prefill-panel.mjs';

/**
 * A size estimate for games already in the cache never reads as 0 B. With only cached games picked,
 * the command card, the confirm dialog total and the Activity Log say there is nothing to download,
 * and each cached confirm row says it is cached; with some cached, the line gives the size once with
 * the count of cached games left out. A game the daemon could not size shows the reason its typed
 * code names, never the daemon's own sentence. A finished run whose every game was already cached
 * says so where it would show "Transferred 0 B". The translator returns keys, and bytes print as
 * "<n> B", so the checks read keys and byte counts.
 */

const ALL_CACHED = {
  totalDownloadSize: 0,
  apps: [
    { appId: '242920', name: 'Banished', downloadSize: 0, isUpToDate: true },
    { appId: '730', name: 'Counter-Strike 2', downloadSize: 0, isUpToDate: true }
  ]
};

const SOME_CACHED = {
  totalDownloadSize: 5000,
  apps: [
    { appId: '242920', name: 'Banished', downloadSize: 0, isUpToDate: true },
    { appId: '440', name: 'Team Fortress 2', downloadSize: 5000, isUpToDate: false }
  ]
};

const DAEMON_TEXT = 'No depots available for the selected platforms';

const UNSIZED = {
  totalDownloadSize: 7000,
  apps: [
    {
      appId: '1',
      name: 'Old image unsupported',
      downloadSize: 0,
      isUpToDate: false,
      isUnsupportedOs: true,
      unavailableReason: DAEMON_TEXT
    },
    {
      appId: '2',
      name: 'Unsupported',
      downloadSize: 0,
      isUpToDate: false,
      isUnsupportedOs: true,
      unavailableReason: DAEMON_TEXT,
      unavailableReasonCode: 'unsupported-os'
    },
    {
      appId: '3',
      name: 'No depots',
      downloadSize: 0,
      isUpToDate: false,
      unavailableReason: DAEMON_TEXT,
      unavailableReasonCode: 'no-depots'
    },
    {
      appId: '4',
      name: 'Size failed',
      downloadSize: 0,
      isUpToDate: false,
      unavailableReason: DAEMON_TEXT,
      unavailableReasonCode: 'size-failed'
    },
    { appId: '5', name: 'Plain', downloadSize: 7000, isUpToDate: false }
  ]
};

test('an all-cached pick says nothing to download in the confirm dialog and the Activity Log, never 0 B', async () => {
  const shown = await confirmOpen(ALL_CACHED);
  assert.ok(
    shown.texts.includes('prefill.commands.alreadyCached'),
    `the confirm total does not say already cached: ${JSON.stringify(shown.texts)}`
  );
  for (const app of ALL_CACHED.apps)
    assert.deepEqual(
      shown.rowTexts(app.appId).filter((text) => text !== app.name),
      ['prefill.confirm.alreadyCached'],
      `the ${app.name} row does not say already cached`
    );
  assert.ok(
    !shown.texts.some((text) => text.includes('0 B')),
    `the confirm dialog shows 0 B: ${JSON.stringify(shown.texts)}`
  );
  assert.ok(
    shown.logs.includes('prefill.log.estimateAllCached'),
    `the Activity Log does not say everything is cached: ${JSON.stringify(shown.logs)}`
  );
  assert.ok(
    !shown.logs.some((line) => line.includes('0 B')),
    `the Activity Log shows 0 B: ${JSON.stringify(shown.logs)}`
  );
});

test('a partly cached pick gives the size once with the cached count in the confirm total', async () => {
  const shown = await confirmOpen(SOME_CACHED);
  const line = 'prefill.commands.cachedSkipped {"size":"5000 B","count":1}';
  assert.ok(shown.texts.includes(line), `no cached-skipped total: ${JSON.stringify(shown.texts)}`);
  assert.ok(
    !shown.texts.includes('5000 B') || shown.rowTexts('440').includes('5000 B'),
    'the total shows the size a second time'
  );
  assert.ok(shown.rowTexts('242920').includes('prefill.confirm.alreadyCached'));
});

test('each confirm row names the reason its code gives and never the daemon sentence', async () => {
  const shown = await confirmOpen(UNSIZED);
  const expected = {
    1: 'prefill.confirm.unsupportedOs',
    2: 'prefill.confirm.unsupportedOs',
    3: 'prefill.confirm.noDepots',
    4: 'prefill.confirm.sizeFailed',
    5: '7000 B'
  };
  for (const [appId, text] of Object.entries(expected)) {
    const row = shown.rowTexts(appId);
    const app = UNSIZED.apps.find((item) => item.appId === appId);
    assert.deepEqual(
      row.filter((item) => item !== app.name),
      [text],
      `row ${app.name} shows ${JSON.stringify(row)}`
    );
  }
  assert.ok(
    ![...shown.texts, ...shown.tooltips].some((text) => String(text).includes(DAEMON_TEXT)),
    'the daemon sentence is shown'
  );
  assert.ok(
    !shown.texts.some((text) => text === '0 B'),
    `a row with a reason shows 0 B: ${JSON.stringify(shown.texts)}`
  );
});

test('a pick with no size that could be read says so in the confirm total, on the card and in the Activity Log', async () => {
  const failed = UNSIZED.apps.find((app) => app.unavailableReasonCode === 'size-failed');
  const picks = {
    'every size failed': [failed, { ...failed, appId: '6', name: 'Failed too' }],
    'one cached, one failed': [failed, ALL_CACHED.apps[0]]
  };
  for (const [name, apps] of Object.entries(picks)) {
    const shown = await confirmOpen({ totalDownloadSize: 0, apps });
    const failedRows = apps.filter((app) => app.unavailableReasonCode === 'size-failed').length;
    assert.equal(
      shown.texts.filter((text) => text === 'prefill.confirm.sizeFailed').length,
      failedRows + 1,
      `${name}: the confirm dialog shows ${JSON.stringify(shown.texts)}`
    );
    assert.ok(
      shown.logs.includes('prefill.confirm.sizeFailed'),
      `${name}: the Activity Log shows ${JSON.stringify(shown.logs)}`
    );
    const card = pickCard({ bytes: 0, loading: false, apps });
    assert.ok(card.includes('prefill.confirm.sizeFailed'), `${name}: ${card}`);
    for (const text of [...shown.texts, ...shown.logs, card])
      assert.ok(!text.includes('0 B'), `${name}: 0 B is shown in ${text}`);
  }

  const partly = await confirmOpen(UNSIZED);
  const line = t('prefill.commands.sizesUnread', { size: '7000 B', count: 1 });
  assert.ok(partly.logs.includes(t('prefill.log.estimatedSizeReady', { size: line })));
  assert.ok(pickCard({ bytes: 7000, loading: false, apps: UNSIZED.apps }).includes('7000 B'));
});

test('a confirm row of a game without a name shows its app number, in its tooltip too', async () => {
  const apps = ['', '  ', null, undefined, 'Portal 2'].map((name, index) => ({
    appId: String(index + 1),
    name,
    downloadSize: 1000,
    isUpToDate: false
  }));
  const shown = await confirmOpen({ totalDownloadSize: 5000, apps });
  const names = [
    ...['1', '2', '3', '4'].map((appId) => t('prefill.log.unnamedApp', { appId })),
    'Portal 2'
  ];
  assert.deepEqual(
    apps.map((app) => shown.rowTexts(app.appId)),
    names.map((name) => [name, '1000 B'])
  );
  for (const name of names)
    assert.ok(shown.tooltips.includes(name), `no tooltip ${name}: ${shown.tooltips}`);
});

/** The command card for a pick of exactly the games this estimate sizes. */
const pickCard = (estimatedSize) =>
  commandCard({ estimatedSize, selectedAppIds: estimatedSize.apps.map((app) => app.appId) });

test('the command card says already cached for an all-cached pick and the skipped count for a partly cached one', () => {
  const all = pickCard({ bytes: 0, loading: false, apps: ALL_CACHED.apps });
  assert.ok(all.includes('prefill.commands.alreadyCached'), `all cached card: ${all}`);
  assert.ok(!all.includes('0 B'), `the all-cached card shows 0 B: ${all}`);
  const some = pickCard({ bytes: 5000, loading: false, apps: SOME_CACHED.apps });
  assert.ok(
    some.includes(
      'prefill.commands.cachedSkipped {&quot;size&quot;:&quot;5000 B&quot;,&quot;count&quot;:1}'
    ),
    `partly cached card: ${some}`
  );
  assert.equal(some.split('5000 B').length - 1, 1, `the size shows more than once: ${some}`);
});

const finishedRun = (counts) => ({
  runId: 'run-a',
  sessionId: 'session',
  daemonInstanceId: 'daemon',
  options: { selection: 'selected', appIds: ['10', '20'], operatingSystems: [], maxConcurrency: 8 },
  autoConcurrencyCap: null,
  currentMaxConcurrency: 8,
  snapshot: {
    startedAt: '2026-11-19T15:20:00Z',
    state: 'completed',
    totalApps: 2,
    completedApps: 0,
    cachedApps: 0,
    failedApps: 0,
    skippedApps: 0,
    canceledApps: 0,
    bytesTransferred: 0,
    ...counts
  },
  recovering: false,
  cancelRequested: false,
  historyIncomplete: false
});

test('a finished run whose every game was already cached says so instead of Transferred 0 B', () => {
  const allCached = runCard(finishedRun({ cachedApps: 2 }), { history: true });
  assert.ok(allCached.includes('prefill.commands.alreadyCached'), `all-cached card: ${allCached}`);
  assert.ok(!allCached.includes('0 B'), `the all-cached card shows 0 B: ${allCached}`);
  const downloadedNothing = runCard(finishedRun({ completedApps: 1, cachedApps: 1 }), {
    history: true
  });
  assert.ok(
    downloadedNothing.includes('0 B'),
    `a mixed finished card lost its 0 B: ${downloadedNothing}`
  );
  assert.ok(!downloadedNothing.includes('prefill.commands.alreadyCached'));
});
