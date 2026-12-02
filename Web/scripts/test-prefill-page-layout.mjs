import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { commandCard, markupOf, mountPanel, runCard } from './prefill-panel.mjs';

/**
 * The Prefill page layout and its settings picks. A Steam admin switches Download mode between Full
 * and Incremental, read from and saved to the prefill defaults; a guest never sees it. A refused
 * save of the mode, the platforms or the connections puts the stored value back on the control,
 * while a newer pick, or a pick a defaults read lands under, stays. A guest's pick stays local and
 * reads nothing back. The card says each number once: the running run gives the total size and the
 * connection count, the item count shows only for several items, and the capacity lines are an
 * admin's. The network status is one header line with its details behind a help button.
 */

const NETWORK = 'src/components/features/prefill/NetworkStatusSection.tsx';

const GUEST = { isAdmin: false, sessionType: 'guest' };

const commands = (page) => page.propsOf('PrefillCommandButtons');

test('a Steam admin reads the stored download mode and saves a new pick as the mode alone', async () => {
  const page = await mountPanel({ stored: { mode: 'incremental' } });
  assert.equal(commands(page).mode, 'incremental', 'the stored mode is not on the control');
  commands(page).onModeChange('full');
  await page.settle();
  assert.equal(commands(page).mode, 'full');
  assert.deepEqual(
    page.server.sent.map((save) => save.body),
    [{ mode: 'full' }]
  );
  await page.answer(page.server.sent[0]);
  assert.equal(commands(page).mode, 'full', 'the stored pick did not stay after the reload');
  page.unmount();
});

test('a guest page has no download mode row', async () => {
  const page = await mountPanel({ auth: GUEST, stored: { mode: 'incremental' } });
  assert.equal(commands(page).mode, null);
  page.unmount();
});

test('a refused save puts the stored mode, platforms or connections back on the control', async () => {
  const cases = [
    {
      pick: (props) => props.onSelectedOSChange(['linux']),
      shows: (props) => props.selectedOS.join('+'),
      stored: 'windows'
    },
    {
      pick: (props) => props.onMaxConcurrencyChange('8'),
      shows: (props) => props.maxConcurrency,
      stored: 'auto'
    },
    {
      pick: (props) => props.onModeChange('incremental'),
      shows: (props) => props.mode,
      stored: 'full'
    }
  ];
  const wrong = [];
  for (const [at, item] of cases.entries()) {
    const page = await mountPanel();
    item.pick(commands(page));
    await page.settle();
    await page.fail(page.server.sent[0]);
    const shown = item.shows(commands(page));
    if (shown !== item.stored) wrong.push(`case ${at + 1} shows ${shown}, stored ${item.stored}`);
    page.unmount();
  }
  assert.deepEqual(wrong, []);
});

test('a defaults read that lands while the mode save runs keeps the picked mode', async () => {
  const page = await mountPanel();
  commands(page).onModeChange('incremental');
  await page.settle();
  await page.broadcast('PrefillDefaultsChanged');
  assert.equal(commands(page).mode, 'incremental');
  page.unmount();
});

test('a newer connections pick stays when the older pick save is refused', async () => {
  const page = await mountPanel();
  commands(page).onMaxConcurrencyChange('4');
  commands(page).onMaxConcurrencyChange('8');
  await page.settle();
  await page.fail(page.server.sent[0]);
  assert.equal(commands(page).maxConcurrency, '8');
  assert.deepEqual(
    page.server.pending.map((save) => save.body),
    [{ maxConcurrency: '8' }],
    'the newer pick is not being saved'
  );
  page.unmount();
});

test('a guest pick stays on the control and reads nothing back', async () => {
  const page = await mountPanel({ auth: GUEST });
  const reads = page.server.reads;
  commands(page).onMaxConcurrencyChange('8');
  await page.settle();
  assert.equal(commands(page).maxConcurrency, '8');
  assert.equal(page.server.reads, reads, 'a guest pick read the defaults again');
  assert.deepEqual(page.server.sent, []);
  page.unmount();
});

test('the download mode row shows only when the page hands a mode', () => {
  assert.match(commandCard({ mode: 'incremental' }), /<x-segmentedcontrol[^>]*value="incremental"/);
  assert.doesNotMatch(commandCard({ mode: null }), /x-segmentedcontrol/);
});

test('the capacity lines are an admin line, never a guest one', () => {
  const admin = commandCard({ maxConcurrentRuns: 4, activeRunCount: 1 });
  const guest = commandCard({
    maxConcurrentRuns: 4,
    activeRunCount: 1,
    isUserAuthenticated: false
  });
  assert.match(admin, /prefill\.runs\.capacity /);
  assert.match(admin, /prefill\.runs\.capacityHelp/);
  assert.doesNotMatch(guest, /prefill\.runs\.capacity/);
});

test('while a run is going the card leaves the size to the run', () => {
  const running = commandCard({ isPrefillActive: true });
  assert.doesNotMatch(running, /estimatedSizeValue/);
  assert.match(commandCard({}), /estimatedSizeValue/);
});

const runningRun = (totalApps) => ({
  runId: 'run-a',
  sessionId: 'session',
  daemonInstanceId: 'daemon',
  options: { selection: 'selected', appIds: ['220'], operatingSystems: [], maxConcurrency: 8 },
  autoConcurrencyCap: null,
  currentMaxConcurrency: 8,
  snapshot: {
    startedAt: '2026-11-19T15:20:00Z',
    state: 'downloading',
    totalApps,
    completedApps: 0,
    cachedApps: 0,
    failedApps: 0,
    skippedApps: 0,
    canceledApps: 0,
    bytesTransferred: 165,
    totalBytes: 1060,
    bytesPerSecond: 34,
    currentItem: { appId: '220', name: 'Half-Life 2', state: 'downloading' }
  },
  progress: {
    state: 'downloading',
    currentAppId: '220',
    currentAppName: 'Half-Life 2',
    percentComplete: 15,
    bytesDownloaded: 165,
    totalBytes: 1060,
    bytesPerSecond: 34,
    elapsedSeconds: 10,
    totalApps,
    updatedApps: 0
  },
  recovering: false,
  cancelRequested: false,
  historyIncomplete: false
});

test('a running card is titled with its game, gives each number once and has a quiet Cancel', () => {
  for (const totalApps of [1, 3]) {
    const card = runCard(runningRun(totalApps));
    assert.match(
      card,
      /<h4[^>]*>Half-Life 2<\/h4>/,
      `${totalApps} items: the title is not the game`
    );
    assert.doesNotMatch(
      card,
      /prefill\.runs\.connections/,
      `${totalApps} items: connections shown`
    );
    assert.equal(card.split('1060 B').length - 1, 1, `${totalApps} items: the total shows twice`);
    assert.match(card, /<x-button[^>]*variant="default"[^>]*>common\.cancel/);
    if (totalApps === 1) assert.doesNotMatch(card, /prefill\.runs\.items/);
    else assert.match(card, /prefill\.runs\.items/);
  }
});

test('a run card has a neutral border on every page', () => {
  const css = readFileSync(new URL('../src/styles/features/prefill.css', import.meta.url), 'utf8');
  const base = css.match(/\n {2}\.prefill-progress-card(?:\.themed-card)? \{([^}]*)\}/);
  assert.ok(base, 'no base .prefill-progress-card rule');
  assert.match(base[1], /border-color: var\(--theme-border-secondary\)/);
});

test('the network status is one line with its details behind a help button', () => {
  const markup = markupOf(
    NETWORK,
    'NetworkStatusSection',
    {},
    {
      diagnostics: {
        useHostNetworking: false,
        internetConnectivity: true,
        dnsFinished: true,
        lancacheIpInjected: '10.0.0.2',
        dnsResults: [
          {
            domain: 'lancache.steamcontent.com',
            success: true,
            isPrivateIp: true,
            resolvedIps: ['10.0.0.2']
          }
        ]
      }
    }
  );
  assert.doesNotMatch(markup, /x-card/, 'the status still draws its own card');
  const popover = markup.indexOf('<x-helppopover');
  assert.ok(popover > 0, 'no help button');
  assert.ok(
    markup.slice(0, popover).includes('prefill.network.allChecksPassed'),
    'the status line is not before the help button'
  );
  assert.ok(
    markup.slice(popover).includes('prefill.network.groupDns'),
    'the details are not in the popover'
  );
});
