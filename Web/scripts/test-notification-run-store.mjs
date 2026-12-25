import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test, { mock } from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import {
  bindLifted,
  bulkRemovalCard,
  compileTree,
  entityBusyFor,
  liftHookCallback,
  loadNotificationModules,
  MemoryStorage,
  moduleUrl,
  nextRunRevision,
  operationRunRow as row,
  prefillRunFields,
  pushRun
} from './transpile-module.mjs';

/**
 * The run store decides every run card: one card per run, opened by a run row and ended by a run
 * row, with the per-type events only filling in its text. These cases replay the rows and events
 * of each reported sequence against the real reducers and assert the drawn list after every step,
 * because the defects this store replaces showed up between steps (a second row mid-run, a card
 * left at "queued"), never only at the end.
 */

const logProcessingTexts = JSON.parse(
  readFileSync(new URL('../src/i18n/locales/en.json', import.meta.url))
).signalr.logProcessing;

const TEMPLATES = {
  'signalr.logProcessing.failedForDatasourceWithError':
    logProcessingTexts.failedForDatasourceWithError,
  'common.errors.signInFailed': 'Failed to sign in to {{platform}}',
  'common.notifications.failedTimesInRow': 'Failed {{formattedCount}} times in a row.',
  'common.notifications.latestRunSucceeded': 'The latest run completed.',
  'common.notifications.operationWaitingNamed': '{{name}} is waiting',
  'common.notifications.operationWaitingOn': 'Waiting for {{blocker}} to finish...',
  'common.notifications.operationWaitingOnNamed': '{{name}} is waiting for {{blocker}}',
  'common.notifications.blockerDownloads': '下载',
  'management.schedules.services.epicMapping.displayName': 'Epic 游戏映射',
  'common.notifications.titles.evictionRemoval': '淘汰移除',
  'management.schedules.services.cacheReconciliation.displayName': '淘汰扫描',
  'common.notifications.titles.logProcessing': '日志处理',
  'common.notifications.titles.logRemoval': '日志移除',
  'common.notifications.titles.cacheClearing': '缓存清理',
  'common.notifications.titles.corruptionRemoval': '可疑缓存文件移除',
  'common.notifications.titles.serviceRemoval': '服务缓存移除',
  'common.notifications.titles.corruptionDetection': '损坏扫描',
  'management.schedules.services.scheduledPrefill.displayName': '计划预填充',
  'common.notifications.titles.cacheRepair': '缓存修复',
  'common.notifications.runQualifiers.scanLimits': '阈值 {{threshold}}，回溯 {{days}} 天',
  'common.notifications.titles.statusCheck': '状态检查',
  'common.notifications.titles.cacheFileCount': '缓存文件计数',
  'management.schedules.services.gameDetection.displayName': '游戏检测',
  'common.notifications.titles.gameRemoval': '游戏缓存移除',
  'common.notifications.runQualifiers.all': '全部',
  'common.notifications.runQualifiers.allServices': '所有服务',
  'common.notifications.runQualifiers.full': '全面',
  'common.notifications.runQualifiers.incremental': '增量',
  'common.notifications.runQualifiers.serviceOnDatasource': '{{service}} @ {{datasource}}',
  'common.notifications.runNameWithTarget': '{{title}}（{{target}}）',
  'common.notifications.canceling': 'Canceling...',
  'common.notifications.repairFailed': 'Repair failed: {{reason}}',
  'errors.unmappedRemoval.logsBehind': '日志处理尚未读取所有访问日志。',
  'errors.logs.windowsDockerUnsupported': '此实现不支持原生 Windows Manager 修改日志。',
  'errors.logs.mountNotAnswering': '日志目录 {{path}} 没有响应。请检查日志挂载，然后重试。',
  'common.notifications.warnings.datasourcesNotRepaired':
    'The repair finished but skipped these datasources because they were removed or their folders changed: {{datasources}}.',
  'common.notifications.warnings.logFilesSkipped':
    'Log files with errors were skipped: {{fileNames}}. {{entriesSaved}} entries from the other files were saved.',
  'prefill.auth.waitingForSignIn': 'Waiting for {{service}} sign-in',
  'prefill.persistent.services.steam': 'Steam',
  'signalr.gameDetect.error.fatal': 'Game detection failed. The server log has the details.',
  'signalr.depotMapping.skippedSteamUnreachable':
    'Depot mapping did not run: could not reach Steam',
  'signalr.depotMapping.github.httpFailed': 'GitHub 对仓库映射下载返回了 HTTP {{errorDetail}}',
  'signalr.generic.canceled': 'Operation canceled',
  'signalr.generic.detailsInLog': 'The server log has the details.',
  'signalr.generic.failed': 'Operation failed',
  'signalr.generic.interruptedByRestart': 'Operation interrupted by application restart',
  'signalr.generic.nothingToDo': 'Nothing to do',
  'signalr.generic.skipped': 'Operation skipped',
  'signalr.generic.unknown': 'Operation in progress...',
  'signalr.cacheClear.error.fatal': 'Cache clear failed. The server log has the details.',
  'signalr.cacheClear.failedAfterClearing':
    'Cache clear failed after clearing {{datasources}}. The server log has the details.',
  'signalr.evictionRemove.failedToStart': 'Could not start eviction removal.',
  'signalr.scheduledPrefill.failed': 'Scheduled prefill failed',
  'signalr.logRemoval.otherLogsGone':
    'Deleted outside the app during this removal: {{fileNames}}. That log will be read again once.',
  'signalr.downloadHistoryUpgrade.merging': 'Merging split download rows',
  'signalr.downloadHistoryUpgrade.failedWithRemaining':
    'Download history upgrade failed. Rows still waiting to merge: {{count}}. It tries again at the next start. The server log has the details.',
  'signalr.logRemoval.error.fatal': 'Log removal failed. The server log has the details.'
};
// English titles, which the run store compares with the server's English run names. The
// reader's titles in TEMPLATES differ from these, so a test can tell which one a line used.
// Setting `globalThis.readerLanguage` to 'en' makes the reader an English one.
const ENGLISH_TITLES = {
  'management.schedules.services.epicMapping.displayName': 'Epic Game Mapping',
  'common.notifications.titles.evictionRemoval': 'Eviction Removal',
  'management.schedules.services.gameDetection.displayName': 'Game Detection',
  'common.notifications.titles.gameRemoval': 'Game Cache Removal',
  'common.notifications.titles.logRemoval': 'Log Removal',
  'errors.logs.mountNotAnswering':
    'The log directory {{path}} did not answer. Check the log mount, then try again.',
  'common.notifications.runNameWithTarget': '{{title}} ({{target}})'
};
const I18N = moduleUrl(`
const templates = ${JSON.stringify(TEMPLATES)};
const english = ${JSON.stringify(ENGLISH_TITLES)};
export default {
  t: (key, options = {}) =>
    (((options.lng ?? globalThis.readerLanguage) === 'en' && key in english
      ? english[key]
      : templates[key]) ?? key).replace(
      /{{(\\w+)}}/g,
      (token, name) => (options[name] === undefined ? token : String(options[name]))
    ),
  exists: (key) => key in templates || key.startsWith('signalr.')
};`);

// What the server sends for an eviction scan whose game detection failed with "boom".
const DETECTION_WARNING = [
  { stageKey: 'signalr.gameDetect.error.fatal', context: { errorDetail: 'boom' } }
];

// The store keeps the repairing cards hidden in this tab in sessionStorage, and decides once, when
// it loads, whether that storage works; a test that hides one installs a fresh storage first.
globalThis.sessionStorage = new MemoryStorage();
const modules = await loadNotificationModules(I18N);
const {
  NOTIFICATION_REGISTRY: notificationEntries,
  applyDetail,
  applyRun,
  applySnapshot,
  buildCompleteHandler,
  buildProgressHandler,
  buildStartedHandler,
  changeSession,
  createRecoveryRunner,
  createRunStoreState,
  deriveNotifications,
  deriveRepairingRuns,
  deriveRuns,
  hideRun,
  locateRun,
  nextGeneration,
  readOperationRun,
  readOperationRunsSnapshot,
  releaseKeptSuccess,
  removeRuns,
  setRunCancel,
  settleBulkCards
} = modules;

// ── Rows as the server sends them (`operationRunRow`, shared with the other store tests) ──

/** The server keeps these endings until someone closes them. */
const kept = (operationId, fields) => row(operationId, { retained: true, ...fields });

/**
 * One browser: its store, its own cards, the auth session it is signed in with, and the request
 * numbers its provider would issue.
 */
class Browser {
  constructor({ keepSuccessVisible = false, localCards = [], sessionId = null } = {}) {
    this.state = createRunStoreState();
    this.keepSuccessVisible = keepSuccessVisible;
    this.localCards = localCards;
    this.sessionId = sessionId;
    this.issued = 0;
    this.ended = [];
    this.merged = [];
  }

  record(result) {
    this.state = result.next;
    this.ended.push(...result.ended);
    this.merged.push(...result.merged);
    return result;
  }

  push(value) {
    return this.record(
      applyRun(this.state, value, {
        keepSuccessVisible: this.keepSuccessVisible,
        localCards: this.localCards,
        pushed: true,
        sessionId: this.sessionId
      })
    );
  }

  /** A snapshot request issued now; `apply` delivers its response. */
  request() {
    const requestSeq = ++this.issued;
    return (runs, snapshotRevision = nextRunRevision()) =>
      this.record(
        applySnapshot(
          this.state,
          { runs, revision: snapshotRevision },
          {
            keepSuccessVisible: this.keepSuccessVisible,
            localCards: this.localCards,
            requestSeq,
            issuedSeq: this.issued,
            sessionId: this.sessionId
          }
        )
      );
  }

  snapshot(runs, snapshotRevision) {
    return this.request()(runs, snapshotRevision);
  }

  reconnect() {
    this.state = nextGeneration(this.state);
  }

  /** Signed out (`null`) or signed in as another session; no run list is read here. */
  changeSession(sessionId) {
    this.state = changeSession(this.state, sessionId);
    this.sessionId = sessionId;
  }

  detail(operationId, patch, source = 'event') {
    this.state = applyDetail(this.state, operationId, () => patch, source, {
      requestSeq: this.issued
    });
  }

  /** The provider's hold and 300 ms fade finishing for every card that is leaving. */
  fade() {
    const leaving = [...this.state.entries.values()]
      .filter((entry) => entry.leaving)
      .map((entry) => entry.run.operationId);
    this.state = removeRuns(this.state, leaving);
  }

  cards() {
    return deriveNotifications(this.state, this.localCards);
  }

  card(id) {
    return this.cards().find((card) => card.id === id);
  }

  drawn() {
    return this.cards().map(
      (card) => `${card.id}:${card.type}:${card.status}${card.controlOnly ? ':row' : ''}`
    );
  }
}

// ── The reported sequences (context/diagnostic.md, Reproduction) ────────────

test('eviction continued on its waiting id shows one row that waits, runs, and is gone', () => {
  const browser = new Browser();
  const waiting = { status: 'queued', visibility: 'background' };
  browser.push(row('W', { ...waiting, blockedByName: 'Cache File Scan' }));
  assert.deepEqual(browser.drawn(), ['W:eviction_scan:queued:row']);
  // The row prints the run's name beside its message, so the message names only the blocker.
  assert.equal(browser.card('W').message, 'Waiting for Cache File Scan to finish...');
  browser.push(row('W', { ...waiting, blockedByName: 'Game Removal' }));
  assert.equal(browser.card('W').message, 'Waiting for Game Removal to finish...');

  // A full waiting card prints the run's title in its header, so its message names only the blocker.
  const full = new Browser();
  full.push(row('C', { status: 'queued', blockedByName: 'Game Removal' }));
  assert.equal(full.card('C').message, 'Waiting for Game Removal to finish...');

  browser.push(row('W', { visibility: 'background', percentComplete: 20 }));
  assert.deepEqual(browser.drawn(), ['W:eviction_scan:running:row']);

  browser.push(row('W', { status: 'completed', visibility: 'background', percentComplete: 100 }));
  assert.deepEqual(browser.drawn(), [], 'a finished background row leaves at once');
  browser.fade();
  assert.deepEqual(browser.drawn(), []);
  assert.equal(browser.state.entries.size, 0, 'nothing is left behind');
});

for (const operationType of ['cacheSizeScan', 'gameDetection']) {
  test(`${operationType} promoted to a new id keeps one row the whole time`, () => {
    const browser = new Browser();
    browser.push(row('W', { operationType, status: 'queued', visibility: 'background' }));
    assert.deepEqual(browser.drawn().length, 1);

    browser.push(row('N', { operationType, visibility: 'background', previousOperationId: 'W' }));
    assert.equal(browser.cards().length, 1);
    const card = browser.cards()[0];
    assert.equal(card.id, 'W', 'the card keeps the first operation id of the chain');
    assert.equal(card.details.operationId, 'N', 'details.operationId follows the work');
    assert.deepEqual(card.details.operationIds, ['W', 'N']);
    assert.deepEqual(browser.merged, [{ from: 'W', to: 'N' }]);

    // The waiting run's own terminal row arrives after the merge and changes nothing.
    browser.push(
      row('W', {
        operationType,
        status: 'completed',
        visibility: 'background',
        nextOperationId: 'N'
      })
    );
    assert.equal(browser.cards().length, 1);
    assert.equal(browser.cards()[0].id, 'W');

    browser.push(row('N', { operationType, status: 'completed', visibility: 'background' }));
    browser.fade();
    assert.deepEqual(browser.drawn(), []);
  });
}

test('a handoff row seen before its successor merges when the successor arrives', () => {
  const browser = new Browser();
  browser.push(row('W', { operationType: 'gameDetection', status: 'queued' }));
  browser.push(
    row('W', { operationType: 'gameDetection', status: 'completed', nextOperationId: 'N' })
  );
  assert.deepEqual(
    browser.drawn(),
    ['W:game_detection:queued'],
    'the card stays as it was while the browser is unsure where the work went'
  );
  assert.deepEqual(browser.state.links.get('N'), ['W']);

  browser.push(row('N', { operationType: 'gameDetection' }));
  assert.deepEqual(browser.drawn(), ['W:game_detection:running']);
  assert.equal(browser.card('W').details.operationId, 'N');
  assert.deepEqual(browser.merged, [{ from: 'W', to: 'N' }]);
});

test('canceling a Silent run while it waits removes its row and leaves nothing', () => {
  const browser = new Browser();
  browser.push(row('W', { status: 'queued', visibility: 'background' }));
  browser.push(row('W', { status: 'canceled', visibility: 'background' }));
  assert.deepEqual(browser.drawn(), [], 'a fading row is not drawn');
  browser.fade();
  assert.equal(browser.state.entries.size, 0);
  assert.deepEqual(browser.ended, [{ operationId: 'W', status: 'canceled', error: undefined }]);
});

test('a waiting card keeps its blocker while it is canceled, then says how it ended', () => {
  const browser = new Browser();
  const waiting = { status: 'queued', blockedByName: 'Game Removal' };
  browser.push(row('W', waiting));
  assert.equal(browser.card('W').message, 'Waiting for Game Removal to finish...');

  // The tracker's own generic keys: no worker ever describes a parked run.
  browser.push(row('W', { ...waiting, status: 'canceling', message: 'signalr.generic.canceling' }));
  assert.deepEqual(browser.drawn(), ['W:eviction_scan:canceling']);
  assert.equal(browser.card('W').message, 'Waiting for Game Removal to finish...');

  browser.push(row('W', { ...waiting, status: 'canceled', message: 'signalr.generic.canceled' }));
  assert.deepEqual(browser.drawn(), ['W:eviction_scan:canceled']);
  assert.equal(browser.card('W').message, 'Operation canceled');

  for (const [status, message, shown] of [
    // A skip's row message is the reason the server kept, the same text the live card showed.
    ['skipped', 'No downloads in database', 'No downloads in database'],
    ['failed', 'Disk read failed', 'Operation failed'],
    // The eviction scan's Run Now that found no downloads: its only text is the row's stage key.
    ['skipped', 'signalr.generic.nothingToDo', 'Nothing to do']
  ]) {
    const ended = new Browser();
    ended.push(row('E', { status: 'queued' }));
    ended.push(kept('E', { status, message }));
    assert.equal(ended.card('E').message, shown, message);
  }
});

test("a waiting line omits the card's own title and never parses the server name", () => {
  const browser = new Browser();
  browser.push(
    row('L', {
      operationType: 'logProcessing',
      name: 'Log Processing (renamed)',
      status: 'queued',
      blockedByName: 'Eviction Scan'
    })
  );
  assert.equal(browser.card('L').message, 'Waiting for Eviction Scan to finish...');

  const epic = {
    operationType: 'epicMapping',
    name: 'Epic Game Mapping',
    status: 'queued',
    blockedByName: 'Depot Mapping'
  };
  browser.push(row('E', epic));
  assert.equal(browser.card('E').message, 'Waiting for Depot Mapping to finish...');
  // A parked run being canceled keeps the sentence it carried in.
  browser.push(row('E', { ...epic, status: 'canceling', message: 'signalr.generic.canceling' }));
  assert.equal(browser.card('E').message, 'Waiting for Depot Mapping to finish...');

  // The name is never parsed: a run that sends no target omits the target instead of slicing name.
  browser.push(
    row('G', {
      operationType: 'gameRemoval',
      name: 'Game Removal (Portal 2)',
      status: 'queued',
      blockedByName: 'Eviction Scan'
    })
  );
  assert.equal(browser.card('G').message, 'Waiting for Eviction Scan to finish...');
});

test("a schedule run's waiting line is named by its schedule key", () => {
  const browser = new Browser();
  browser.push(
    row('S', {
      operationType: 'gameDetection',
      scheduleKey: 'cacheReconciliation',
      name: 'Eviction Scan (renamed)',
      status: 'queued',
      blockedByName: 'Eviction Scan'
    })
  );
  assert.equal(browser.card('S').message, '淘汰扫描 is waiting for Eviction Scan');
});

test('a blocker is named by its operation type and target', () => {
  const blockerLine = (blocker) => {
    const browser = new Browser();
    browser.push(
      row('B', {
        operationType: 'evictionScan',
        name: 'Eviction Scan',
        status: 'queued',
        ...blocker
      })
    );
    return browser.card('B').message;
  };
  assert.equal(
    blockerLine({
      blockedByName: 'Game Removal (Portal 2)',
      blockedByOperationType: 'gameRemoval',
      blockedByTarget: 'Portal 2'
    }),
    'Waiting for 游戏缓存移除（Portal 2） to finish...'
  );
  assert.equal(
    blockerLine({
      blockedByName: 'Scheduled Prefill (nightly)',
      blockedByOperationType: 'scheduledPrefill'
    }),
    'Waiting for 计划预填充 to finish...'
  );
  // Operations that draw no card still have a title, so a run waiting behind one names it.
  assert.equal(
    blockerLine({ blockedByName: 'Status Check', blockedByOperationType: 'statusCheck' }),
    'Waiting for 状态检查 to finish...'
  );
  // A cache file count draws a card only once it is kept in the background, and a run waiting
  // behind it is named by its title either way.
  assert.equal(
    blockerLine({ blockedByName: 'Cache File Count', blockedByOperationType: 'cacheFileCount' }),
    'Waiting for 缓存文件计数 to finish...'
  );
  // A full cache repair arrives as a cache clearing with the repair flag; it is titled as the repair.
  assert.equal(
    blockerLine({
      blockedByName: 'Cache Clearing',
      blockedByOperationType: 'cacheClearing',
      blockedByFullRepair: true
    }),
    'Waiting for 缓存修复 to finish...'
  );
  assert.equal(
    blockerLine({
      blockedByName: 'Cache Clearing',
      blockedByOperationType: 'cacheClearing',
      blockedByFullRepair: false
    }),
    'Waiting for 缓存清理 to finish...'
  );
  // Control: a blocker with no type prints the name as sent.
  assert.equal(
    blockerLine({ blockedByName: 'Game Removal (Portal 2)' }),
    'Waiting for Game Removal (Portal 2) to finish...'
  );
  // A service removal blocker sends its service key with the service kind, and the line names
  // the service by its label.
  assert.equal(
    blockerLine({
      operationType: 'corruptionRemoval',
      name: 'Corruption Removal',
      target: null,
      targetKind: null,
      targetKey: null,
      blockedByName: 'Service Removal (steam)',
      blockedByOperationType: 'serviceRemoval',
      blockedByTarget: 'steam',
      blockedByTargetKind: 'service'
    }),
    '所有服务 is waiting for 服务缓存移除（Steam）'
  );
  // A log removal blocker with a target and datasource names both in both languages.
  const logRemovalBlocker = {
    blockedByName: 'Log Removal (steam @ default)',
    blockedByOperationType: 'logRemoval',
    blockedByTarget: 'steam',
    blockedByTargetKind: 'service',
    blockedByDatasource: 'default'
  };
  assert.equal(
    blockerLine(logRemovalBlocker),
    'Waiting for 日志移除（Steam @ default） to finish...'
  );
  const previousLanguage = globalThis.readerLanguage;
  globalThis.readerLanguage = 'en';
  try {
    assert.equal(
      blockerLine(logRemovalBlocker),
      'Waiting for Log Removal (Steam @ default) to finish...'
    );
    assert.equal(
      blockerLine({ ...logRemovalBlocker, blockedByDatasource: null }),
      'Waiting for Log Removal (Steam) to finish...'
    );
  } finally {
    globalThis.readerLanguage = previousLanguage;
  }
  assert.equal(
    blockerLine({ ...logRemovalBlocker, blockedByDatasource: null }),
    'Waiting for 日志移除（Steam） to finish...'
  );
  assert.equal(
    blockerLine({
      blockedByName: 'Service Removal (steam)',
      blockedByOperationType: 'serviceRemoval',
      blockedByTarget: 'steam',
      blockedByTargetKind: 'service',
      blockedByDatasource: 'default'
    }),
    'Waiting for 服务缓存移除（Steam） to finish...'
  );
  const quiet = mock.method(console, 'error', () => undefined);
  try {
    assert.equal(readOperationRun(row('BAD_DS', { blockedByDatasource: 7 })), null);
  } finally {
    quiet.mock.restore();
  }
  assert.ok(readOperationRun(row('OK_DS', { blockedByDatasource: 'default' })));
  assert.ok(readOperationRun(row('NULL_DS', { blockedByDatasource: null })));
});

test('a run held by a download says it waits for downloads unless a blocker is named', () => {
  const heldLine = (fields) => {
    const browser = new Browser();
    browser.push(
      row('H', {
        operationType: 'evictionScan',
        name: 'Eviction Scan',
        status: 'queued',
        ...fields
      })
    );
    return browser.card('H').message;
  };
  assert.equal(heldLine({ waitingForDownload: true }), 'Waiting for 下载 to finish...');
  // The prefill, named as the only client, is the blocker the line names instead.
  assert.equal(
    heldLine({
      waitingForDownload: true,
      blockedByName: 'Scheduled Prefill (nightly)',
      blockedByOperationType: 'scheduledPrefill'
    }),
    'Waiting for 计划预填充 to finish...'
  );
  assert.equal(heldLine({}), 'common.notifications.operationWaiting');
  for (const locale of ['en', 'zh']) {
    const strings = JSON.parse(
      readFileSync(new URL(`../src/i18n/locales/${locale}.json`, import.meta.url))
    );
    assert.equal(typeof strings.common.notifications.blockerDownloads, 'string');
  }
});

test('a waiting line keeps its qualifier from typed fields', () => {
  const lineOf = (fields) => {
    const browser = new Browser();
    browser.push(row('Q', { status: 'queued', blockedByName: 'Log Import', ...fields }));
    return browser.card('Q').message;
  };
  assert.equal(
    lineOf({ operationType: 'cacheClearing', name: 'Cache Clear (All)' }),
    '全部 is waiting for Log Import'
  );
  assert.equal(
    lineOf({ operationType: 'cacheClearing', name: 'Cache Clear (All)', target: 'steam' }),
    'steam is waiting for Log Import'
  );
  assert.equal(
    lineOf({ operationType: 'corruptionRemoval', name: 'Corruption Removal' }),
    '所有服务 is waiting for Log Import'
  );
  // A "Remove all" corruption removal sends no target and no kind, so it keeps "all services".
  assert.equal(
    lineOf({
      operationType: 'corruptionRemoval',
      name: 'Corruption Removal',
      target: null,
      targetKind: null,
      targetKey: null
    }),
    '所有服务 is waiting for Log Import'
  );
  // A log removal names the service by its label and the datasource it works in.
  assert.equal(
    lineOf({
      operationType: 'logRemoval',
      name: 'Log Removal (steam @ a)',
      target: 'steam',
      targetKind: 'service',
      targetKey: 'steam',
      datasource: 'a'
    }),
    'Steam @ a is waiting for Log Import'
  );
  assert.equal(
    lineOf({
      operationType: 'corruptionDetection',
      name: 'Structural Corruption Detection (full)',
      scanMode: 'incremental'
    }),
    '增量 is waiting for Log Import'
  );
  assert.equal(
    lineOf({ operationType: 'corruptionDetection', name: 'Scan', scanMode: 'full' }),
    '全面 is waiting for Log Import'
  );
  assert.equal(
    lineOf({ operationType: 'evictionRemoval', name: 'Eviction Removal' }),
    '全部 is waiting for Log Import'
  );
  // A repeated-miss scan sends its settings and no mode, and two of them with different settings
  // read differently.
  const repeatedMissLine = (settings) =>
    lineOf({ operationType: 'corruptionDetection', name: 'Scan', ...settings });
  assert.equal(
    repeatedMissLine({ scanThreshold: 3, scanLookbackDays: 7 }),
    '阈值 3，回溯 7 天 is waiting for Log Import'
  );
  assert.equal(
    repeatedMissLine({ scanThreshold: 5, scanLookbackDays: 30 }),
    '阈值 5，回溯 30 天 is waiting for Log Import'
  );
  // A structural scan sends its mode and no settings, so its line shows no threshold.
  assert.equal(
    lineOf({
      operationType: 'corruptionDetection',
      name: 'Scan',
      scanMode: 'full',
      scanThreshold: null,
      scanLookbackDays: null
    }),
    '全面 is waiting for Log Import'
  );
  // A game detection carries its mode too.
  assert.equal(
    lineOf({ operationType: 'gameDetection', name: 'Game Detection', scanMode: 'incremental' }),
    '增量 is waiting for Log Import'
  );
  // A running job held at its log step, such as a removal restored after a restart, has no target
  // because it was lost, so no target there never means all.
  for (const operationType of ['corruptionRemoval', 'evictionRemoval']) {
    assert.equal(
      lineOf({ operationType, name: 'Job', status: 'running' }),
      'Waiting for Log Import to finish...',
      operationType
    );
  }
});

test('a waiting line shows a title-named blocker and a run target in the reader language', () => {
  const lines = (readerLanguage) => {
    globalThis.readerLanguage = readerLanguage;
    try {
      const browser = new Browser();
      browser.push(
        row('B', {
          operationType: 'epicMapping',
          name: 'Epic Game Mapping',
          status: 'queued',
          blockedByName: 'Game Detection',
          blockedByOperationType: 'gameDetection'
        })
      );
      browser.push(
        row('G', {
          operationType: 'gameRemoval',
          name: 'Game Removal (Portal 2)',
          target: 'Portal 2',
          status: 'queued',
          blockedByName: 'Eviction Scan'
        })
      );
      return [browser.card('B').message, browser.card('G').message];
    } finally {
      delete globalThis.readerLanguage;
    }
  };

  assert.deepEqual(lines('zh'), [
    'Waiting for 游戏检测 to finish...',
    'Portal 2 is waiting for Eviction Scan'
  ]);
  assert.deepEqual(lines('en'), [
    'Waiting for Game Detection to finish...',
    'Portal 2 is waiting for Eviction Scan'
  ]);
});

test('a missed game detection end never blocks the next run, and the stale card ends on return', () => {
  for (const returnKind of ['reconnect', 'tab return']) {
    const browser = new Browser();
    browser.push(row('A', { operationType: 'gameDetection' }));
    // A's end is missed; B is a separate run and gets its own card.
    browser.push(row('B', { operationType: 'gameDetection' }));
    assert.deepEqual(browser.drawn(), ['A:game_detection:running', 'B:game_detection:running']);

    if (returnKind === 'reconnect') browser.reconnect();
    browser.snapshot([row('B', { operationType: 'gameDetection', percentComplete: 40 })]);
    assert.deepEqual(browser.drawn(), ['B:game_detection:running'], returnKind);
    assert.ok(browser.ended.some((end) => end.operationId === 'A' && end.status === 'gone'));

    browser.push(row('B', { operationType: 'gameDetection', status: 'completed' }));
    browser.fade();
    assert.deepEqual(
      browser.drawn(),
      [],
      'no card stays at running after the server said it ended'
    );
  }
});

// ── Endings and notification modes ──────────────────────────────

test('with Keep Notifications Visible off, only red and amber cards stay, and no timer ends a card', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const browser = new Browser();
    browser.push(row('OK'));
    browser.push(row('OK', { status: 'completed' }));
    assert.equal(browser.card('OK').status, 'completed');
    assert.equal(browser.state.entries.get('OK').leaving, true, 'the success starts its fade');

    // Unscheduled types, so the one-card-per-schedule rule does not fold these together.
    browser.push(row('F', { operationType: 'cacheClearing' }));
    browser.push(
      kept('F', { operationType: 'cacheClearing', status: 'failed', error: 'Disk full' })
    );
    browser.push(row('C', { operationType: 'dataImport' }));
    browser.push(row('C', { operationType: 'dataImport', status: 'canceled' }));
    assert.equal(browser.card('C').details.canceled, true);
    assert.equal(browser.state.entries.get('C').leaving, true, 'the cancel starts its fade');
    browser.push(row('S', { operationType: 'gameRemoval' }));
    browser.push(kept('S', { operationType: 'gameRemoval', status: 'skipped' }));
    browser.push(row('WARN'));
    browser.push(kept('WARN', { status: 'completed', warnings: DETECTION_WARNING }));

    mock.timers.tick(10 * 60 * 1000);
    browser.fade();
    assert.deepEqual(browser.drawn(), [
      'F:cache_clearing:failed',
      'S:game_removal:skipped',
      'WARN:eviction_scan:completed'
    ]);
    assert.equal(browser.card('F').error, 'The server log has the details.');
    assert.equal(browser.card('WARN').details.notificationType, 'warning');
  } finally {
    mock.timers.reset();
  }
});

test('with Keep Notifications Visible on, every finished card stays until the setting is turned off', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const browser = new Browser({ keepSuccessVisible: true });
    browser.push(row('OK'));
    browser.push(row('OK', { status: 'completed' }));
    browser.push(row('F', { operationType: 'cacheClearing' }));
    browser.push(kept('F', { operationType: 'cacheClearing', status: 'failed' }));
    browser.push(row('C', { operationType: 'dataImport' }));
    browser.push(row('C', { operationType: 'dataImport', status: 'canceled' }));
    mock.timers.tick(10 * 60 * 1000);
    assert.deepEqual(browser.drawn(), [
      'OK:eviction_scan:completed',
      'F:cache_clearing:failed',
      'C:data_import:canceled'
    ]);

    browser.state = releaseKeptSuccess(browser.state);
    assert.equal(browser.state.entries.get('OK').leaving, true);
    assert.equal(browser.state.entries.get('C').leaving, true);
    browser.fade();
    assert.deepEqual(browser.drawn(), ['F:cache_clearing:failed']);
  } finally {
    mock.timers.reset();
  }
});

test('each notification mode draws its card, row or nothing, and a failure is a red card in every mode', () => {
  const expected = {
    card: {
      live: ['R:{type}:running'],
      completed: ['R:{type}:completed'],
      failed: ['R:{type}:failed'],
      canceled: ['R:{type}:canceled'],
      skipped: ['R:{type}:skipped']
    },
    background: {
      live: ['R:{type}:running:row'],
      completed: [],
      failed: ['R:{type}:failed'],
      canceled: [],
      skipped: []
    },
    hidden: { live: [], completed: [], failed: ['R:{type}:failed'], canceled: [], skipped: [] }
  };
  for (const [operationType, type] of [
    ['evictionScan', 'eviction_scan'],
    // The eviction scan's own silent cleanup: hidden while it runs, a red card if it fails.
    ['evictionRemoval', 'eviction_removal']
  ]) {
    for (const visibility of ['card', 'background', 'hidden']) {
      for (const outcome of ['live', 'completed', 'failed', 'canceled', 'skipped']) {
        const browser = new Browser();
        browser.push(row('R', { operationType, visibility }));
        if (outcome !== 'live')
          browser.push(
            row('R', {
              operationType,
              visibility,
              status: outcome,
              // The server keeps what stays until closed; the browser never recomputes it.
              retained: outcome === 'failed' || (outcome === 'skipped' && visibility === 'card')
            })
          );
        const want = expected[visibility][outcome].map((text) => text.replace('{type}', type));
        assert.deepEqual(browser.drawn(), want, `${operationType} ${visibility} ${outcome}`);
        if (outcome === 'live')
          assert.equal(deriveRuns(browser.state).length, 1, 'a live run keeps its buttons busy');
      }
    }
  }
});

test('a run that succeeded with a warning is an amber card in every mode, first seen or not', () => {
  for (const visibility of ['card', 'background', 'hidden']) {
    for (const keepSuccessVisible of [false, true]) {
      for (const seenStart of [true, false]) {
        mock.timers.enable({ apis: ['setTimeout'] });
        try {
          const browser = new Browser({ keepSuccessVisible });
          if (seenStart) browser.push(row('R', { visibility }));
          const ending = kept('R', {
            visibility,
            status: 'completed',
            warnings: DETECTION_WARNING
          });
          if (seenStart) browser.push(ending);
          else browser.snapshot([ending]);
          mock.timers.tick(10 * 60 * 1000);
          browser.state = releaseKeptSuccess(browser.state);
          browser.fade();
          const label = `${visibility} keep=${keepSuccessVisible} seen=${seenStart}`;
          assert.deepEqual(browser.drawn(), ['R:eviction_scan:completed'], label);
          const card = browser.card('R');
          assert.equal(card.details.notificationType, 'warning', label);
          assert.equal(
            card.detailMessage,
            'Game detection failed. The server log has the details.',
            label
          );
        } finally {
          mock.timers.reset();
        }
      }
    }
  }

  const plain = new Browser();
  plain.push(row('R'));
  plain.push(row('R', { status: 'completed' }));
  plain.fade();
  assert.deepEqual(plain.drawn(), [], 'a success without a warning follows the plain rule');
});

// ── Kept endings and one card per schedule ────────────────────────

test('a failure missed while disconnected is drawn from the snapshot and closes everywhere', () => {
  for (const arrival of ['reconnect', 'reload']) {
    const browser = new Browser();
    if (arrival === 'reconnect') browser.reconnect();
    const failure = kept('F', { status: 'failed', error: 'Boom' });
    browser.snapshot([failure]);
    assert.deepEqual(browser.drawn(), ['F:eviction_scan:failed'], arrival);
    assert.deepEqual(browser.card('F').details.closeOperationIds, ['F']);

    // Another admin closed it.
    browser.push({ ...failure, closed: true, revision: nextRunRevision() });
    browser.fade();
    assert.deepEqual(browser.drawn(), [], arrival);
  }

  const missed = new Browser();
  missed.snapshot([kept('K', { status: 'skipped' })]);
  assert.deepEqual(missed.drawn(), ['K:eviction_scan:skipped']);
  // Its closed row was missed; the next snapshot no longer holds it.
  missed.snapshot([]);
  missed.fade();
  assert.deepEqual(missed.drawn(), [], 'a kept card missing from a later snapshot is removed');
});

test('a kept ending updates in place, and a closed id this browser recorded ignores its row', () => {
  const browser = new Browser();
  browser.push(row('F', { operationType: 'gameDetection' }));
  const first = kept('F', { operationType: 'gameDetection', status: 'failed' });
  browser.push(first);
  browser.push({ ...first, consecutiveFailures: 2, revision: nextRunRevision() });
  assert.deepEqual(browser.drawn(), ['F:game_detection:failed']);
  assert.equal(browser.card('F').detailMessage, 'Failed 2 times in a row.');

  // The dismiss closed it on the server; the store records exactly that id.
  browser.state = removeRuns(browser.state, ['F']);
  browser.push({ ...first, closed: true, revision: nextRunRevision() });
  browser.push({ ...first, revision: nextRunRevision() });
  assert.deepEqual(browser.drawn(), []);
});

test('a card a cancel removed as already finished comes back when the server kept its ending', () => {
  // The run failed on the server; its terminal row was still on the way when the cancel's
  // "already finished" answer removed the live card.
  const pushed = new Browser();
  pushed.push(row('R'));
  pushed.state = removeRuns(pushed.state, ['R']);
  assert.deepEqual(pushed.drawn(), []);
  pushed.push(kept('R', { status: 'failed', error: 'Boom' }));
  assert.deepEqual(pushed.drawn(), ['R:eviction_scan:failed']);

  const snapshotted = new Browser();
  snapshotted.push(row('S'));
  snapshotted.state = removeRuns(snapshotted.state, ['S']);
  snapshotted.snapshot([kept('S', { status: 'failed' })]);
  assert.deepEqual(snapshotted.drawn(), ['S:eviction_scan:failed']);

  // A plain success removed the same way stays gone.
  snapshotted.push(row('P'));
  snapshotted.state = removeRuns(snapshotted.state, ['P']);
  snapshotted.push(row('P', { status: 'completed' }));
  assert.deepEqual(snapshotted.drawn(), ['S:eviction_scan:failed']);

  // A late copy of a kept row, stamped before a snapshot that no longer held the run (closed and
  // reaped), stays out.
  const late = new Browser();
  late.push(row('L'));
  const lateFailure = kept('L', { status: 'failed' });
  late.snapshot([]);
  late.push(lateFailure);
  assert.deepEqual(late.drawn(), []);
});

test('one kept card per schedule: the older ending is gone in the same apply', () => {
  const browser = new Browser();
  const schedule = { operationType: 'gameDetection' };
  browser.push(row('A', schedule));
  const endA = kept('A', { ...schedule, status: 'failed' });
  browser.push(endA);
  assert.deepEqual(browser.drawn(), ['A:game_detection:failed']);

  browser.push(row('B', schedule));
  const endB = kept('B', { ...schedule, status: 'failed' });
  browser.push(endB);
  assert.deepEqual(browser.drawn(), ['B:game_detection:failed'], 'never two failure cards');

  browser.push({ ...endB, consecutiveFailures: 2, revision: nextRunRevision() });
  assert.equal(browser.card('B').detailMessage, 'Failed 2 times in a row.');

  browser.push({ ...endA, closed: true, revision: nextRunRevision() });
  assert.deepEqual(browser.drawn(), ['B:game_detection:failed'], "A's closed row changes nothing");

  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    browser.push({
      ...endB,
      consecutiveFailures: 2,
      latestRunSucceeded: true,
      revision: nextRunRevision()
    });
    mock.timers.tick(10 * 60 * 1000);
    assert.deepEqual(browser.drawn(), ['B:game_detection:failed']);
    assert.equal(
      browser.card('B').detailMessage,
      'Failed 2 times in a row. The latest run completed.'
    );
  } finally {
    mock.timers.reset();
  }
});

test('a reloaded failed log processing run names its datasource and database error from typed fields', () => {
  const browser = new Browser();
  const key = 'signalr.logProcessing.failedForDatasourceWithError';
  const failed = (id, fields) =>
    kept(id, {
      operationType: 'logProcessing',
      name: 'Log Processing',
      status: 'failed',
      message: key,
      error: key,
      ...fields
    });
  browser.push(failed('D1', { failedDatasource: 'alpha', databaseError: 'pool timed out' }));
  const line = browser.card('D1').error;
  assert.equal(line, 'Log processing failed for datasource alpha. The server log has the details.');
  assert.ok(!line.includes('pool timed out'));
  assert.ok(!line.includes('{{'));
  assert.equal(
    browser.card('D1').message,
    'Log processing failed for datasource alpha. The server log has the details.',
    'the headline reads the same as the live card'
  );
});

test('a reloaded failed run hides raw error text, translates keys, and writes the log sentence once', () => {
  const browser = new Browser();
  browser.push(
    kept('RAW', {
      operationType: 'epicMapping',
      name: 'Epic Game Mapping',
      status: 'failed',
      message: 'signalr.generic.failed',
      error: 'Disk exploded'
    })
  );
  assert.equal(browser.card('RAW').message, 'Operation failed');
  assert.equal(browser.card('RAW').error, 'The server log has the details.');
  assert.ok(!browser.card('RAW').error.includes('Disk exploded'));

  browser.push(
    kept('KEYED', {
      operationType: 'epicMapping',
      name: 'Epic Game Mapping',
      status: 'failed',
      message: 'signalr.generic.failed',
      error: 'signalr.generic.interruptedByRestart'
    })
  );
  assert.equal(browser.card('KEYED').error, 'Operation interrupted by application restart');

  browser.push(
    kept('ONCE', {
      operationType: 'cacheClearing',
      name: 'Cache Clearing',
      status: 'failed',
      message: 'signalr.cacheClear.error.fatal',
      error: 'signalr.cacheClear.error.fatal'
    })
  );
  assert.equal(browser.card('ONCE').message, 'Cache clear failed. The server log has the details.');
  assert.equal(browser.card('ONCE').error, browser.card('ONCE').message);

  browser.push(
    kept('ONCE_DS', {
      operationType: 'logProcessing',
      name: 'Log Processing',
      status: 'failed',
      message: 'signalr.logProcessing.failedForDatasourceWithError',
      failedDatasource: 'alpha',
      error: 'signalr.logProcessing.failedForDatasourceWithError'
    })
  );
  assert.equal(
    browser.card('ONCE_DS').message,
    'Log processing failed for datasource alpha. The server log has the details.'
  );
  assert.equal(browser.card('ONCE_DS').error, browser.card('ONCE_DS').message);
  assert.ok(!browser.card('ONCE_DS').error.includes('{{'));

  browser.push(
    kept('MISSING_CTX', {
      operationType: 'cacheClearing',
      name: 'Cache Clearing',
      status: 'failed',
      message: 'signalr.cacheClear.failedAfterClearing',
      error: 'Disk exploded'
    })
  );
  assert.equal(browser.card('MISSING_CTX').message, 'Operation failed');
  assert.equal(browser.card('MISSING_CTX').error, 'The server log has the details.');
  assert.ok(!browser.card('MISSING_CTX').message.includes('{{'));

  browser.push(
    kept('EVICT_START', {
      operationType: 'evictionRemoval',
      name: 'Eviction Removal',
      status: 'failed',
      message: 'signalr.evictionRemove.failedToStart',
      error: 'Disk exploded'
    })
  );
  assert.equal(browser.card('EVICT_START').message, 'Could not start eviction removal.');
  assert.equal(browser.card('EVICT_START').error, 'The server log has the details.');

  browser.push(
    kept('PREFILL', {
      operationType: 'scheduledPrefill',
      name: 'Scheduled Prefill',
      status: 'failed',
      serviceId: 'Steam',
      scheduleId: 'S1',
      message: 'signalr.scheduledPrefill.failed',
      error: 'Disk exploded'
    })
  );
  assert.equal(browser.card('PREFILL').message, 'Scheduled prefill failed');
  assert.equal(browser.card('PREFILL').error, 'The server log has the details.');
});

test('prefill schedules are told apart by schedule id', () => {
  const browser = new Browser();
  const prefill = (id, scheduleId) =>
    kept(id, {
      operationType: 'scheduledPrefill',
      status: 'failed',
      serviceId: 'Steam',
      scheduleId
    });
  browser.push(prefill('P1', 'S1'));
  browser.push(prefill('P2', 'S2'));
  assert.deepEqual(browser.drawn(), ['P1:scheduled_prefill:failed', 'P2:scheduled_prefill:failed']);
  browser.push(prefill('P3', 'S1'));
  assert.deepEqual(browser.drawn(), ['P2:scheduled_prefill:failed', 'P3:scheduled_prefill:failed']);
});

test('live log ingest keeps one red card, replaced in the same apply, and marks nothing busy', () => {
  const browser = new Browser();
  const ingest = {
    operationType: 'logProcessing',
    name: 'Log Processing',
    visibility: 'hidden',
    liveIngest: true
  };
  const failure = (id) =>
    kept(id, {
      ...ingest,
      status: 'failed',
      message: 'Log processing failed with exit code 1',
      error: 'Log processing failed with exit code 1'
    });
  const first = failure('L1');
  browser.push(first);
  assert.deepEqual(browser.drawn(), ['L1:log_processing:failed']);
  assert.equal(browser.card('L1').message, 'Operation failed');
  assert.deepEqual(deriveRuns(browser.state), [], 'no page button is busy');

  browser.push(failure('L2'));
  assert.deepEqual(browser.drawn(), ['L2:log_processing:failed'], 'never two ingest failure cards');
  browser.push({ ...first, closed: true, revision: nextRunRevision() });
  assert.deepEqual(
    browser.drawn(),
    ['L2:log_processing:failed'],
    "L1's closed row changes nothing"
  );
  assert.deepEqual(deriveRuns(browser.state), []);

  // A log processing run someone started keeps its own failure card, Hidden or not: only the
  // row's live-ingest flag groups a failure with the ingest card.
  for (const [id, visibility] of [
    ['U', 'card'],
    ['H', 'hidden']
  ]) {
    const started = { operationType: 'logProcessing', name: 'Log Processing', visibility };
    browser.push(row(id, started));
    assert.equal(
      deriveRuns(browser.state).length,
      1,
      `a ${visibility} run someone started keeps its buttons busy`
    );
    browser.push(kept(id, { ...started, status: 'failed' }));
  }
  assert.deepEqual(browser.drawn(), [
    'L2:log_processing:failed',
    'U:log_processing:failed',
    'H:log_processing:failed'
  ]);
});

test('live log ingest keeps no record of a pass, and a live pass is never drawn or busy', () => {
  const browser = new Browser();
  const ingest = {
    operationType: 'logProcessing',
    name: 'Log Processing',
    visibility: 'hidden',
    liveIngest: true
  };
  browser.push(row('R', { operationType: 'gameDetection' }));
  const entries = browser.state.entries.size;
  const ended = browser.state.ended.size;
  // A tab left open through hours of downloads sees a pass every few seconds.
  for (let pass = 0; pass < 500; pass++) {
    browser.push(row(`P${pass}`, ingest));
    assert.deepEqual(browser.drawn(), ['R:game_detection:running']);
    assert.deepEqual(
      deriveRuns(browser.state).map((run) => run.id),
      ['R'],
      'a live pass marks no button busy'
    );
    browser.push(row(`P${pass}`, { ...ingest, status: 'completed' }));
  }
  assert.equal(browser.state.entries.size, entries);
  assert.equal(browser.state.ended.size, ended);

  browser.push(kept('F', { ...ingest, status: 'failed' }));
  assert.deepEqual(browser.drawn(), ['R:game_detection:running', 'F:log_processing:failed']);
  assert.equal(browser.state.entries.size, entries + 1, 'a kept failure is stored');
});

test('a kept skip or warning of a schedule leaves its failure card in place', () => {
  const schedule = { operationType: 'gameDetection' };
  for (const later of [
    { status: 'skipped' },
    { status: 'completed', warnings: DETECTION_WARNING }
  ]) {
    const browser = new Browser();
    browser.push(kept('F', { ...schedule, status: 'failed' }));
    browser.push(kept('L', { ...schedule, ...later }));
    assert.deepEqual(
      browser.drawn(),
      ['F:game_detection:failed', `L:game_detection:${later.status}`],
      later.status
    );

    // A newer ending of the same kind replaces the older one, so a schedule never collects a card
    // per run, and the failure card stays.
    browser.push(kept('M', { ...schedule, ...later }));
    assert.deepEqual(
      browser.drawn(),
      ['F:game_detection:failed', `M:game_detection:${later.status}`],
      later.status
    );

    // A newer failure still replaces the failure card, and only that one.
    browser.push(kept('N', { ...schedule, status: 'failed' }));
    assert.deepEqual(
      browser.drawn(),
      [`M:game_detection:${later.status}`, 'N:game_detection:failed'],
      later.status
    );
  }
});

test('the ending order is the server one, whatever order the rows arrive in', () => {
  const schedule = { operationType: 'gameDetection' };
  // A started first but ended last: B was waiting, failed and kept before A finished.
  const endB = kept('B', { ...schedule, status: 'failed', completedRevision: 30 });
  const endA = kept('A', { ...schedule, status: 'failed', completedRevision: 40 });

  const pushed = new Browser();
  pushed.push(endB);
  pushed.push(endA);
  assert.deepEqual(pushed.drawn(), ['A:game_detection:failed']);
  pushed.push({ ...endB, closed: true, revision: nextRunRevision() });
  assert.deepEqual(pushed.drawn(), ['A:game_detection:failed'], "B's closed row changes nothing");
  pushed.reconnect();
  pushed.snapshot([endA]);
  assert.deepEqual(pushed.drawn(), ['A:game_detection:failed']);

  for (const order of [
    [endA, endB],
    [endB, endA]
  ]) {
    const reloaded = new Browser();
    reloaded.snapshot(order);
    assert.deepEqual(reloaded.drawn(), ['A:game_detection:failed'], 'both in one snapshot');
  }

  const closedFirst = new Browser();
  closedFirst.push(endB);
  closedFirst.push({ ...endB, closed: true, revision: nextRunRevision() });
  closedFirst.push(endA);
  closedFirst.fade();
  assert.deepEqual(closedFirst.drawn(), ['A:game_detection:failed']);
});

test('a schedule keeps one kept ending of each kind, and an ending never closes another kind', () => {
  const schedule = { operationType: 'gameDetection' };
  const endings = {
    skip: { status: 'skipped' },
    warning: { status: 'completed', warnings: DETECTION_WARNING },
    failure: { status: 'failed' }
  };
  for (const steps of [
    [
      ['skip', ['E0:game_detection:skipped']],
      ['warning', ['E0:game_detection:skipped', 'E1:game_detection:completed']]
    ],
    [
      ['warning', ['E0:game_detection:completed']],
      ['skip', ['E0:game_detection:completed', 'E1:game_detection:skipped']]
    ],
    [
      ['failure', ['E0:game_detection:failed']],
      ['skip', ['E0:game_detection:failed', 'E1:game_detection:skipped']],
      ['failure', ['E1:game_detection:skipped', 'E2:game_detection:failed']]
    ]
  ]) {
    const browser = new Browser();
    const label = steps.map(([kind]) => kind).join(', ');
    steps.forEach(([kind, want], index) => {
      browser.push(kept(`E${index}`, { ...schedule, ...endings[kind] }));
      assert.deepEqual(browser.drawn(), want, `${label}: after ${kind} ${index}`);
    });
  }
});

test('a mapping sign-in failure and its schedule failure are two kept cards, in either order', () => {
  const mapping = { operationType: 'xboxMapping', name: 'Xbox Mapping', status: 'failed' };
  const signIn = kept('S', { ...mapping, integrationLogin: true, error: 'Sign-in failed' });
  const schedule = kept('F', { ...mapping, consecutiveFailures: 2 });
  for (const order of [
    [signIn, schedule],
    [schedule, signIn]
  ]) {
    const browser = new Browser();
    for (const ending of order) browser.push(ending);
    const want = order.map((ending) => `${ending.operationId}:xbox_game_mapping:failed`);
    assert.deepEqual(browser.drawn(), want, `${want[0]} first`);
    assert.equal(browser.card('F').detailMessage, 'Failed 2 times in a row.');
    assert.equal(browser.card('S').detailMessage, undefined);

    // The schedule's next failure replaces only the schedule's card.
    browser.push(kept('F2', mapping));
    assert.deepEqual(
      browser.drawn(),
      [...want.filter((card) => !card.startsWith('F:')), 'F2:xbox_game_mapping:failed'],
      `${want[0]} first`
    );
  }
});

// ── Prefill sign-in, drawn only by the browser that started it ─────────

const signIn = {
  operationType: 'prefillLogin',
  name: 'Prefill Login',
  message: 'Waiting for sign-in',
  serviceId: 'Steam',
  ownerSessionId: 'session-a',
  // A sign-in has no percentage, whatever the row carries.
  percentComplete: 40
};

test('a prefill sign-in draws one card from its row, in the browser whose session started it', () => {
  for (const arrival of ['push', 'reload']) {
    const owner = new Browser({ sessionId: 'session-a' });
    if (arrival === 'push') owner.push(row('L', signIn));
    else owner.snapshot([row('L', signIn)]);
    assert.deepEqual(owner.drawn(), ['L:prefill_login:running'], arrival);
    const card = owner.card('L');
    assert.equal(card.message, 'Waiting for Steam sign-in');
    assert.equal(card.progress, undefined, 'no bar on the full card');
    assert.equal(card.progressMode, undefined);
    assert.deepEqual(
      deriveRuns(owner.state).map((run) => run.id),
      ['L']
    );
  }

  for (const sessionId of ['session-b', null]) {
    const other = new Browser({ sessionId });
    other.push(row('L', signIn));
    other.snapshot([row('L', signIn)]);
    assert.deepEqual(other.drawn(), [], `session ${sessionId}`);
    assert.deepEqual(deriveRuns(other.state), [], 'no button turns busy there');
    assert.equal(other.state.entries.size, 0);
  }
});

test('a prefill sign-in stays after a failure, and otherwise leaves unless kept visible', () => {
  for (const status of ['completed', 'canceled']) {
    for (const keepSuccessVisible of [false, true]) {
      const browser = new Browser({ sessionId: 'session-a', keepSuccessVisible });
      browser.push(row('L', signIn));
      browser.push(row('L', { ...signIn, status }));
      browser.fade();
      assert.deepEqual(
        browser.drawn(),
        keepSuccessVisible ? [`L:prefill_login:${status}`] : [],
        `${status} keep=${keepSuccessVisible}`
      );
    }
  }
  const failed = new Browser({ sessionId: 'session-a' });
  failed.push(row('L', signIn));
  failed.push(kept('L', { ...signIn, status: 'failed', error: 'Sign-in failed' }));
  failed.fade();
  assert.deepEqual(failed.drawn(), ['L:prefill_login:failed']);
});

test('a sign-in the daemon refused names its platform, with the server reason below', () => {
  const failed = new Browser({ sessionId: 'session-a' });
  failed.push(row('L', signIn));
  failed.push(kept('L', { ...signIn, status: 'failed', error: 'Wrong password' }));
  assert.equal(failed.card('L').message, 'Failed to sign in to Steam');
  assert.equal(failed.card('L').error, 'The server log has the details.');
});

test('the download history upgrade draws its card, names its stage and keeps its failure', () => {
  const browser = new Browser();
  browser.push(
    row('U', {
      operationType: 'downloadHistoryUpgrade',
      name: 'Upgrading download history',
      status: 'running',
      message: 'signalr.downloadHistoryUpgrade.merging'
    })
  );
  assert.deepEqual(browser.drawn(), ['U:download_history_upgrade:running']);
  assert.equal(browser.card('U').message, 'Merging split download rows');

  const sentence =
    'Download history upgrade failed. Rows still waiting to merge: 1200. It tries again at the next start. The server log has the details.';
  browser.push(
    kept('U', {
      operationType: 'downloadHistoryUpgrade',
      name: 'Upgrading download history',
      status: 'failed',
      message: 'signalr.downloadHistoryUpgrade.failedWithRemaining',
      error: 'signalr.downloadHistoryUpgrade.failedWithRemaining',
      failureReason: {
        stageKey: 'signalr.downloadHistoryUpgrade.failedWithRemaining',
        context: { errorDetail: 'timeout', count: 1200 }
      }
    })
  );
  browser.fade();
  assert.deepEqual(browser.drawn(), ['U:download_history_upgrade:failed']);
  assert.equal(browser.card('U').message, sentence);
  assert.equal(browser.card('U').error, sentence);
  assert.ok(!browser.card('U').message.includes('timeout'));
  assert.equal(
    notificationEntries.find((entry) => entry.type === 'download_history_upgrade')?.cancelKind,
    'serverOp'
  );
});

test('a session change ends the earlier session sign-in card with no run list read', () => {
  for (const nextSession of ['session-b', null]) {
    for (const retained of [false, true]) {
      const label = `to ${nextSession}, ${retained ? 'kept failure' : 'waiting'}`;
      const browser = new Browser({ sessionId: 'session-a' });
      browser.push(row('R', { operationType: 'gameDetection' }));
      browser.push(row('L', signIn));
      if (retained) browser.push(kept('L', { ...signIn, status: 'failed' }));
      assert.equal(browser.drawn().length, 2, label);

      browser.changeSession(nextSession);
      assert.deepEqual(browser.drawn(), ['R:game_detection:running'], label);
      assert.deepEqual(
        deriveRuns(browser.state).map((run) => run.id),
        ['R'],
        label
      );

      // Signing in as the owner again draws the row the next run list holds.
      browser.changeSession('session-a');
      browser.snapshot([
        row('R', { operationType: 'gameDetection' }),
        retained ? kept('L', { ...signIn, status: 'failed' }) : row('L', signIn)
      ]);
      assert.deepEqual(
        browser.drawn(),
        ['R:game_detection:running', `L:prefill_login:${retained ? 'failed' : 'running'}`],
        label
      );
    }
  }
});

// ── A card closed on this screen while the server is unreachable ──

test('a card closed while disconnected stays busy and comes back only while the server still runs it', () => {
  const browser = new Browser();
  const epic = { ...prefillRunFields, serviceId: 'Epic', scheduleId: 'S2' };
  browser.push(row('P1', prefillRunFields));
  browser.push(row('P2', epic));
  browser.push(row('P3'));
  for (const id of ['P1', 'P2', 'P3']) browser.state = hideRun(browser.state, id);
  assert.deepEqual(browser.drawn(), []);
  assert.deepEqual(
    deriveRuns(browser.state).map((run) => run.id),
    ['P1', 'P2', 'P3'],
    'every run keeps its page busy'
  );

  browser.reconnect();
  browser.snapshot([row('P1', prefillRunFields), kept('P2', { ...epic, status: 'failed' })]);
  assert.deepEqual(browser.drawn(), [
    'P1:scheduled_prefill:running',
    'P2:scheduled_prefill:failed'
  ]);
  assert.deepEqual(
    deriveRuns(browser.state).map((run) => run.id),
    ['P1'],
    'a run the list no longer holds is gone'
  );
  assert.ok(browser.ended.some((end) => end.operationId === 'P3' && end.status === 'gone'));
});

test('closing a card that already ended, or an unknown one, changes nothing', () => {
  const browser = new Browser();
  browser.push(row('F'));
  browser.push(kept('F', { status: 'failed' }));
  for (const id of ['F', 'NOPE']) assert.equal(hideRun(browser.state, id), browser.state, id);
});

test('a card closed while its cancel was in flight comes back without the cancel', () => {
  const browser = new Browser();
  browser.push(row('P1', prefillRunFields));
  browser.state = setRunCancel(browser.state, 'P1', {
    cancelRequested: true,
    cancelSent: true,
    cancelPending: true
  });
  assert.deepEqual(browser.drawn(), ['P1:scheduled_prefill:canceling']);
  browser.state = hideRun(browser.state, 'P1');
  browser.reconnect();
  browser.snapshot([row('P1', prefillRunFields)]);
  assert.deepEqual(browser.drawn(), ['P1:scheduled_prefill:running']);
  assert.notEqual(browser.card('P1').details.cancelPending, true);
});

test('(q) a progress detail brings back a card closed while disconnected', () => {
  const browser = new Browser();
  browser.push(row('P'));
  browser.state = hideRun(browser.state, 'P');
  assert.deepEqual(browser.drawn(), []);
  browser.detail('P', { message: 'Scanning' });
  assert.deepEqual(browser.drawn(), ['P:eviction_scan:running']);
});

test('a completion detail leaves a closed card hidden until the run row says how it ended', () => {
  const browser = new Browser();
  browser.push(row('P'));
  browser.state = hideRun(browser.state, 'P');
  // The run list read after the reconnect failed, so no row has spoken for the run yet.
  browser.reconnect();
  browser.detail('P', { message: 'Done' }, 'completion');
  assert.deepEqual(browser.drawn(), []);
  browser.push(row('P', { status: 'completed' }));
  assert.deepEqual(browser.drawn(), ['P:eviction_scan:completed']);
});

// ── Bulk removal ───────────────────────────────────────────────────────

test('a bulk removal owns its items: one purple card while an item waits, no item card', () => {
  const browser = new Browser({
    localCards: [bulkRemovalCard({ currentOperationId: 'I1', itemOperationIds: ['I1'] })]
  });
  browser.push(
    row('I1', {
      operationType: 'gameRemoval',
      name: 'Game Removal',
      status: 'queued',
      blockedByName: 'Eviction Scan'
    })
  );
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:queued']);
  assert.equal(browser.card('bulk').message, '游戏缓存移除 is waiting for Eviction Scan');

  browser.push(
    row('I1', { operationType: 'gameRemoval', name: 'Game Removal', blockedByName: 'Log Import' })
  );
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:queued']);

  browser.push(row('I1', { operationType: 'gameRemoval' }));
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:running']);
  assert.equal(browser.card('bulk').message, 'Removing 1 of 3');
  assert.equal(deriveRuns(browser.state).length, 1, 'the item still keeps its row busy');
});

test('a bulk removal card names its waiting item the way a run card does', () => {
  const browser = new Browser({
    localCards: [bulkRemovalCard({ currentOperationId: 'I1', itemOperationIds: ['I1'] })]
  });
  browser.push(
    row('I1', {
      operationType: 'evictionRemoval',
      name: 'Eviction Removal',
      status: 'queued',
      blockedByName: 'Eviction Scan'
    })
  );
  assert.equal(browser.card('bulk').message, '淘汰移除（全部） is waiting for Eviction Scan');
});

test('a failed item stays folded in its batch card after the batch moves on and ends', () => {
  const browser = new Browser({
    localCards: [bulkRemovalCard({ currentOperationId: 'I1', itemOperationIds: ['I1'] })]
  });
  browser.push(row('I1', { operationType: 'gameRemoval' }));
  browser.push(kept('I1', { operationType: 'gameRemoval', status: 'failed' }));
  let settled = settleBulkCards(browser.state, browser.localCards);
  browser.state = settled.next;
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:running']);
  assert.deepEqual(browser.card('bulk').details.closeOperationIds, ['I1']);

  browser.localCards = [
    bulkRemovalCard({ currentOperationId: 'I2', itemOperationIds: ['I1', 'I2'] })
  ];
  browser.push(row('I2', { operationType: 'gameRemoval' }));
  browser.push(row('I2', { operationType: 'gameRemoval', status: 'completed' }));
  browser.fade();
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:running']);
  assert.deepEqual(browser.card('bulk').details.closeOperationIds, ['I1']);

  browser.localCards = [bulkRemovalCard({ itemOperationIds: ['I1', 'I2'] }, { status: 'failed' })];
  settled = settleBulkCards(browser.state, browser.localCards);
  browser.state = settled.next;
  assert.deepEqual(settled.release, [], 'a kept failure still folded keeps the batch card');
  assert.deepEqual(browser.card('bulk').details.closeOperationIds, ['I1']);

  // Another admin closes the last kept item: the finished batch card leaves.
  browser.push({
    ...kept('I1', { operationType: 'gameRemoval', status: 'failed' }),
    closed: true
  });
  settled = settleBulkCards(browser.state, browser.localCards);
  assert.deepEqual(settled.release, ['bulk']);
});

test('the last kept item closed elsewhere while the batch still runs releases it when it ends', () => {
  for (const failedWithoutRun of [false, true]) {
    const browser = new Browser({
      localCards: [bulkRemovalCard({ currentOperationId: 'I1', itemOperationIds: ['I1'] })]
    });
    browser.push(kept('I1', { operationType: 'gameRemoval', status: 'failed' }));
    browser.state = settleBulkCards(browser.state, browser.localCards).next;
    browser.push({
      ...kept('I1', { operationType: 'gameRemoval', status: 'failed' }),
      closed: true
    });
    let settled = settleBulkCards(browser.state, browser.localCards);
    browser.state = settled.next;
    assert.deepEqual(settled.release, [], 'a running batch never leaves');

    browser.localCards = [
      bulkRemovalCard({ itemOperationIds: ['I1', 'I2'], failedWithoutRun }, { status: 'failed' })
    ];
    settled = settleBulkCards(browser.state, browser.localCards);
    assert.deepEqual(
      settled.release,
      failedWithoutRun ? [] : ['bulk'],
      failedWithoutRun
        ? 'a failure that never reached the server keeps the card'
        : 'the card leaves when it turns terminal'
    );
  }

  const neverKept = new Browser({
    localCards: [bulkRemovalCard({ itemOperationIds: ['I1'] }, { status: 'failed' })]
  });
  assert.deepEqual(settleBulkCards(neverKept.state, neverKept.localCards).release, []);
});

test('an item promoted onto a removal that was already running stays folded', () => {
  const browser = new Browser({ localCards: [] });
  browser.push(row('R', { operationType: 'gameRemoval' }));
  browser.localCards = [bulkRemovalCard({ currentOperationId: 'I3', itemOperationIds: ['I3'] })];
  browser.push(row('I3', { operationType: 'gameRemoval', status: 'queued' }));
  browser.push(
    row('I3', { operationType: 'gameRemoval', status: 'completed', nextOperationId: 'R' })
  );
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:running']);
  assert.deepEqual(browser.state.entries.get('R').aliases, ['I3', 'R']);
});

// ── Scheduled prefill ──────────────────────────────────────────────────

test('scheduled prefill draws one card per platform and nothing for the run as a whole', () => {
  const browser = new Browser();
  browser.push(row('P1', prefillRunFields));
  browser.push(row('P2', { ...prefillRunFields, serviceId: 'Epic', scheduleId: 'S2' }));
  // A run-level event names the container, which has no row.
  browser.detail('RUN', { message: 'Scheduled prefill started' });
  assert.deepEqual(browser.drawn(), [
    'P1:scheduled_prefill:running',
    'P2:scheduled_prefill:running'
  ]);
});

test('a prefill card carries its platform and schedule from its row alone', () => {
  const live = new Browser();
  live.push(row('P1', prefillRunFields));
  live.push(row('P2', { ...prefillRunFields, status: 'queued' }));
  live.push(row('P3', { ...prefillRunFields, visibility: 'hidden' }));
  for (const id of ['P1', 'P2']) {
    assert.equal(live.card(id).details.service, 'Steam');
    assert.equal(live.card(id).details.scheduleId, 'S1');
  }
  const hidden = deriveRuns(live.state).find((run) => run.id === 'P3');
  assert.equal(hidden.details.service, 'Steam', 'a Hidden run in `runs` has it too');

  const reloaded = new Browser();
  reloaded.snapshot([
    kept('P4', {
      operationType: 'scheduledPrefill',
      status: 'failed',
      serviceId: 'Epic',
      scheduleId: 'S9'
    })
  ]);
  assert.equal(reloaded.card('P4').details.service, 'Epic');
  assert.equal(reloaded.card('P4').details.scheduleId, 'S9');
});

test('prefill events keep their daemon order, and a new series waits for the run status', () => {
  const browser = new Browser();
  browser.push(row('P1', prefillRunFields));
  const versioned = (series, sequence, message, daemonInstanceId = 'D1') => ({
    message,
    details: { eventEpoch: series, eventSequence: sequence, daemonInstanceId }
  });
  browser.detail('P1', versioned('E1', 2, 'two'));
  browser.detail('P1', versioned('E1', 1, 'one, late'));
  assert.equal(browser.card('P1').message, 'two', 'an older sequence is dropped');
  browser.detail('P1', { message: 'unversioned' });
  assert.equal(browser.card('P1').message, 'two', 'an unversioned event after a versioned one');
  browser.detail('P1', versioned('E1', 3, 'other daemon', 'D2'));
  assert.equal(browser.card('P1').message, 'two', 'another daemon instance');

  browser.detail('P1', versioned('E2', 5, 'new series'));
  assert.equal(browser.card('P1').message, 'two', 'a new series is held');
  assert.equal(browser.state.entries.get('P1').stream.pending.series, 'E2');

  const entry = browser.state.entries.get('P1');
  browser.state = applyDetail(
    browser.state,
    'P1',
    () => versioned('E2', 4, 'run status'),
    'recovery',
    {
      requestSeq: 50,
      generation: browser.state.generation,
      detailRevision: entry.detailRevision
    }
  );
  const adopted = browser.state.entries.get('P1').stream;
  assert.equal(adopted.series, 'E2');
  assert.ok(adopted.retired.has('E1'));
  assert.equal(adopted.sequence, 5);
  assert.equal(
    browser.card('P1').message,
    'new series',
    'the held event of the adopted series applies'
  );
  browser.detail('P1', versioned('E1', 9, 'retired series'));
  assert.equal(browser.card('P1').message, 'new series');
});

test('a live service or log removal carries its service, so its page button stays busy', () => {
  const browser = new Browser();
  const dispatchDetail = (operationId, build, source) => {
    browser.state = applyDetail(browser.state, operationId, build, source, { requestSeq: 0 });
  };
  const entryFor = (type) => notificationEntries.find((entry) => entry.type === type);
  const serviceOf = (id) => deriveRuns(browser.state).find((run) => run.id === id).details.service;

  const serviceRemoval = entryFor('service_removal');
  browser.push(row('SR', { operationType: 'serviceRemoval', name: 'Service Removal' }));
  buildStartedHandler(
    serviceRemoval.started,
    dispatchDetail
  )({
    operationId: 'SR',
    serviceName: 'steam',
    stageKey: 'signalr.serviceRemove.starting.default',
    message: 'Starting removal of steam'
  });
  assert.equal(serviceOf('SR'), 'steam', 'set by the Started event, with no seed card');
  buildProgressHandler(
    serviceRemoval,
    serviceRemoval.progress,
    dispatchDetail
  )({
    operationId: 'SR',
    serviceName: 'steam',
    stageKey: 'signalr.serviceRemove.progress',
    percentComplete: 40
  });
  assert.equal(serviceOf('SR'), 'steam');

  // The log removal Started event names its service only inside its stage context.
  const logRemoval = entryFor('log_removal');
  browser.push(row('LR', { operationType: 'logRemoval', name: 'Log Removal' }));
  buildStartedHandler(
    logRemoval.started,
    dispatchDetail
  )({
    operationId: 'LR',
    stageKey: 'signalr.logRemoval.starting.default',
    context: { service: 'epic' }
  });
  assert.equal(serviceOf('LR'), 'epic');
  buildProgressHandler(
    logRemoval,
    logRemoval.progress,
    dispatchDetail
  )({
    operationId: 'LR',
    status: 'running',
    service: 'epic',
    stageKey: 'signalr.logRemoval.removing',
    context: { service: 'epic' },
    percentComplete: 30
  });
  assert.equal(serviceOf('LR'), 'epic');
});

test('a failed log removal card shows the reason the server gave', () => {
  const browser = new Browser();
  const dispatchDetail = (operationId, build, source) => {
    browser.state = applyDetail(browser.state, operationId, build, source, { requestSeq: 0 });
  };
  const logRemoval = notificationEntries.find((entry) => entry.type === 'log_removal');
  const reason = 'Could not prove that the selected logs have no active writer';
  const context = { errorDetail: reason };
  browser.push(row('LR', { operationType: 'logRemoval', name: 'Log Removal' }));
  // The server sends the run's ending key and puts the child's reason in its values.
  buildCompleteHandler(
    logRemoval,
    logRemoval.complete,
    dispatchDetail
  )({
    operationId: 'LR',
    success: false,
    status: 'failed',
    stageKey: 'signalr.logRemoval.error.fatal',
    canceled: false,
    service: 'steam',
    context
  });
  browser.push(
    row('LR', {
      operationType: 'logRemoval',
      name: 'Log Removal',
      status: 'failed',
      message: 'signalr.logRemoval.error.fatal',
      error: 'signalr.logRemoval.error.fatal',
      failureReason: { stageKey: 'signalr.logRemoval.error.fatal', context },
      retained: true
    })
  );
  assert.equal(browser.card('LR').message, 'Log removal failed. The server log has the details.');
  assert.ok(!browser.card('LR').message.includes(reason));
});

test('a log removal that found another log deleted outside the app is an amber card naming that log', () => {
  const text =
    'Deleted outside the app during this removal: blizzard-access.log. That log will be read again once.';
  const live = new Browser();
  const dispatchDetail = (operationId, build, source) => {
    live.state = applyDetail(live.state, operationId, build, source, { requestSeq: 0 });
  };
  const logRemoval = notificationEntries.find((entry) => entry.type === 'log_removal');
  live.push(row('LR', { operationType: 'logRemoval', name: 'Log Removal' }));
  buildCompleteHandler(
    logRemoval,
    logRemoval.complete,
    dispatchDetail
  )({
    operationId: 'LR',
    success: true,
    status: 'completed',
    message: 'signalr.logRemoval.complete',
    canceled: false,
    service: 'steam',
    stageKey: 'signalr.logRemoval.complete',
    context: { service: 'steam', datasourceName: 'default', linesRemoved: 1 }
  });
  // The ending is built after the live row so its revision is the newer one.
  const ending = kept('LR', {
    operationType: 'logRemoval',
    name: 'Log Removal',
    status: 'completed',
    warnings: [
      {
        stageKey: 'signalr.logRemoval.otherLogsGone',
        context: { fileNames: 'blizzard-access.log' }
      }
    ]
  });
  live.push(ending);
  assert.equal(live.card('LR').details.notificationType, 'warning');
  assert.equal(live.card('LR').detailMessage, text);

  // After a reload only the row is known.
  const reloaded = new Browser();
  reloaded.snapshot([ending]);
  assert.equal(reloaded.card('LR').details.notificationType, 'warning');
  assert.equal(reloaded.card('LR').detailMessage, text);
});

test('a canceled run whose repair skipped a datasource names it, live and after a reload', () => {
  const text =
    'The repair finished but skipped these datasources because they were removed or their folders changed: alpha.';
  const live = new Browser();
  live.push(row('CL', { operationType: 'cacheClearing', name: 'Cache Clear' }));
  // The ending is built after the live row so its revision is the newer one.
  const ending = kept('CL', {
    operationType: 'cacheClearing',
    name: 'Cache Clear',
    status: 'canceled',
    warnings: [
      {
        stageKey: 'common.notifications.warnings.datasourcesNotRepaired',
        context: { datasources: 'alpha' }
      }
    ]
  });
  live.push(ending);
  assert.equal(live.card('CL').details.notificationType, 'warning');
  assert.equal(live.card('CL').detailMessage, text);

  const reloaded = new Browser();
  reloaded.snapshot([ending]);
  assert.equal(reloaded.card('CL').details.notificationType, 'warning');
  assert.equal(reloaded.card('CL').detailMessage, text);
});

test('a failed run with a warning stays red and still shows the warning', () => {
  const browser = new Browser();
  browser.snapshot([
    kept('FL', {
      operationType: 'cacheClearing',
      name: 'Cache Clear',
      status: 'failed',
      error: 'Disk full',
      warnings: [
        {
          stageKey: 'common.notifications.warnings.datasourcesNotRepaired',
          context: { datasources: 'alpha' }
        }
      ]
    })
  ]);
  const card = browser.card('FL');
  assert.equal(card.status, 'failed');
  assert.equal(card.details.notificationType, undefined);
  assert.equal(
    card.detailMessage,
    'The repair finished but skipped these datasources because they were removed or their folders changed: alpha.'
  );
});

test("a warning's counts print with thousands separators", () => {
  const browser = new Browser();
  browser.snapshot([
    kept('LP', {
      operationType: 'logProcessing',
      name: 'Process Logs',
      status: 'completed',
      warnings: [
        {
          stageKey: 'common.notifications.warnings.logFilesSkipped',
          context: { fileNames: 'access.log.1', entriesSaved: 1234567 }
        }
      ]
    })
  ]);
  assert.equal(
    browser.card('LP').detailMessage,
    'Log files with errors were skipped: access.log.1. 1,234,567 entries from the other files were saved.'
  );
});

// ── Reload, reconnect, tab return (criteria 12, 13) ─────────────────────────

test('after a reload the bar shows exactly the runs the server has, each once', () => {
  const browser = new Browser();
  const waiting = row('W', {
    operationType: 'gameRemoval',
    name: 'Game Removal',
    status: 'queued',
    blockedByName: 'Eviction Scan'
  });
  const running = row('R', { percentComplete: 40 });
  const result = browser.snapshot([waiting, running]);
  assert.deepEqual(browser.drawn(), ['W:game_removal:queued', 'R:eviction_scan:running']);
  assert.equal(browser.card('R').progress, 40);
  assert.equal(browser.card('W').message, 'Waiting for Eviction Scan to finish...');
  assert.deepEqual(result.recover, ['W', 'R'], 'both still need their event detail');

  browser.snapshot([waiting, running]);
  browser.reconnect();
  browser.snapshot([waiting, running]);
  assert.deepEqual(browser.drawn(), ['W:game_removal:queued', 'R:eviction_scan:running']);

  // A finished run the user closed does not come back from a replayed row.
  browser.push(row('R', { status: 'completed' }));
  browser.fade();
  browser.snapshot([waiting, { ...running, status: 'completed', revision: nextRunRevision() }]);
  browser.fade();
  assert.deepEqual(browser.drawn(), ['W:game_removal:queued']);
});

test('a waiting card names its blocker, follows a new one, and still names it after a reload', () => {
  const browser = new Browser();
  const fields = { operationType: 'gameRemoval', name: 'Game Removal', status: 'queued' };
  browser.push(row('W', { ...fields, blockedByName: 'Eviction Scan' }));
  assert.equal(browser.card('W').message, 'Waiting for Eviction Scan to finish...');
  const renamed = row('W', { ...fields, blockedByName: 'Cache Clear' });
  browser.push(renamed);
  assert.equal(browser.card('W').message, 'Waiting for Cache Clear to finish...');

  const reloaded = new Browser();
  reloaded.snapshot([renamed]);
  assert.equal(reloaded.card('W').message, 'Waiting for Cache Clear to finish...');
});

test('detail recovery fills a card seen only from its row, and an unknown id changes nothing', async () => {
  const browser = new Browser();
  browser.snapshot([row('R', { percentComplete: 10 })]);
  const answers = {
    '/api/stats/eviction/scan/status': {
      isProcessing: true,
      operationId: 'R',
      stageKey: 'signalr.evictionScan.progress',
      context: { totalProcessed: 5, totalEstimate: 10 },
      percentComplete: 50
    }
  };
  const fetchWithAuth = async (url) => ({
    ok: true,
    status: 200,
    json: async () => answers[url]
  });
  const recover = createRecoveryRunner(fetchWithAuth);
  const applied = [];
  const complete = await recover(new Set(['eviction_scan']), (type, operationId, detail) => {
    applied.push([type, operationId]);
    browser.state = applyDetail(browser.state, operationId, () => detail, 'recovery', {
      requestSeq: 1,
      generation: browser.state.generation,
      detailRevision: 0
    });
  });
  assert.equal(complete, true);
  assert.deepEqual(applied, [['eviction_scan', 'R']]);
  assert.equal(browser.card('R').message, 'signalr.evictionScan.progress');
  assert.equal(browser.card('R').progress, 50);

  const before = browser.state;
  browser.state = applyDetail(browser.state, 'UNKNOWN', () => ({ message: 'x' }), 'recovery', {
    requestSeq: 2,
    generation: browser.state.generation,
    detailRevision: 0
  });
  assert.equal(browser.state, before);

  const failing = createRecoveryRunner(async () => ({ ok: false, status: 500 }));
  assert.equal(await failing(new Set(['eviction_scan']), () => undefined), false);
});

/**
 * A reload mid-removal: the run list, then detail recovery, and no event since. Returns the
 * recovered card's details and the `runs` the busy hook reads.
 */
const reloadRemoval = async (id, operationType, removals) => {
  const browser = new Browser();
  browser.snapshot([row(id, { operationType, name: 'Removal' })]);
  const recover = createRecoveryRunner(async (url) => {
    assert.equal(url, '/api/cache/removals/active');
    return { ok: true, status: 200, json: async () => ({ isProcessing: true, ...removals }) };
  });
  const type = operationType === 'gameRemoval' ? 'game_removal' : 'eviction_removal';
  const complete = await recover(new Set([type]), (_, operationId, detail) => {
    browser.state = applyDetail(browser.state, operationId, () => detail, 'recovery', {
      requestSeq: 1,
      generation: browser.state.generation,
      detailRevision: 0
    });
  });
  assert.equal(complete, true);
  return { details: browser.card(id).details, runs: deriveRuns(browser.state) };
};

test('a game removal recovered after a reload is still the only game shown busy', async () => {
  const named = await reloadRemoval('G', 'gameRemoval', {
    gameRemovals: [
      {
        operationId: 'G',
        gameName: 'Diablo IV',
        entityKind: 'named',
        service: 'xboxlive',
        gameKey: '9P1'
      }
    ]
  });
  assert.equal(named.details.service, 'xboxlive');
  assert.equal(named.details.gameName, 'Diablo IV');
  assert.equal(named.details.gameKey, '9P1');
  for (const [identifier, busy] of [
    [{ kind: 'namedGame', service: 'xboxlive', gameName: 'Diablo IV', gameKey: '9P1' }, true],
    [{ kind: 'namedGame', service: 'xboxlive', gameName: 'Diablo IV', gameKey: null }, false],
    [{ kind: 'namedGame', service: 'blizzard', gameName: 'Diablo IV', gameKey: '9P1' }, false],
    [{ kind: 'service', service: 'xboxlive' }, false]
  ])
    assert.equal(await entityBusyFor(identifier, named.runs), busy, JSON.stringify(identifier));

  const epic = await reloadRemoval('E', 'gameRemoval', {
    gameRemovals: [
      {
        operationId: 'E',
        entityKind: 'epic',
        epicAppId: 'fn',
        gameName: 'Fortnite',
        service: 'epicgames'
      }
    ]
  });
  assert.equal(epic.details.service, 'epicgames');
  for (const [identifier, busy] of [
    [{ kind: 'epicGame', epicAppId: 'fn', gameName: 'Fortnite' }, true],
    [{ kind: 'epicGame', gameName: 'Fortnite' }, false],
    [{ kind: 'namedGame', service: 'xboxlive', gameName: 'Fortnite', gameKey: '9P2' }, false],
    [{ kind: 'service', service: 'epicgames' }, false]
  ])
    assert.equal(await entityBusyFor(identifier, epic.runs), busy, JSON.stringify(identifier));
});

test('an evicted-data removal recovered after a reload marks only its game busy', async () => {
  const named = await reloadRemoval('V', 'evictionRemoval', {
    evictionRemovals: [
      {
        operationId: 'V',
        scope: 'named',
        key: 'blizzard',
        gameName: 'Diablo IV',
        gameKey: 'fenris'
      }
    ]
  });
  assert.equal(named.details.service, 'blizzard');
  for (const [identifier, busy] of [
    [{ kind: 'namedGame', service: 'blizzard', gameName: 'Diablo IV', gameKey: 'fenris' }, true],
    [{ kind: 'namedGame', service: 'blizzard', gameName: 'Diablo IV', gameKey: null }, false],
    [{ kind: 'namedGame', service: 'xboxlive', gameName: 'Diablo IV', gameKey: 'fenris' }, false],
    [{ kind: 'service', service: 'blizzard' }, false]
  ])
    assert.equal(await entityBusyFor(identifier, named.runs), busy, JSON.stringify(identifier));

  const epic = await reloadRemoval('V2', 'evictionRemoval', {
    evictionRemovals: [{ operationId: 'V2', scope: 'epic', key: 'abc', gameName: 'Fortnite' }]
  });
  assert.equal(epic.details.service, 'epicgames');
  for (const [identifier, busy] of [
    [{ kind: 'epicGame', epicAppId: 'abc' }, true],
    [{ kind: 'epicGame', gameName: 'Fortnite' }, false],
    [{ kind: 'namedGame', service: 'xboxlive', gameName: 'Fortnite', gameKey: '9P2' }, false],
    [{ kind: 'service', service: 'epicgames' }, false]
  ])
    assert.equal(await entityBusyFor(identifier, epic.runs), busy, JSON.stringify(identifier));

  const service = await reloadRemoval('V3', 'evictionRemoval', {
    evictionRemovals: [{ operationId: 'V3', scope: 'service', key: 'blizzard' }]
  });
  assert.equal(service.details.service, 'blizzard');
  for (const [identifier, busy] of [
    [{ kind: 'service', service: 'blizzard' }, true],
    [{ kind: 'namedGame', service: 'blizzard', gameName: 'Diablo IV', gameKey: 'fenris' }, false]
  ])
    assert.equal(await entityBusyFor(identifier, service.runs), busy, JSON.stringify(identifier));
});

test('a Steam evicted-data removal recovered after a reload holds its Steam id as a number', async () => {
  const steam = await reloadRemoval('V4', 'evictionRemoval', {
    evictionRemovals: [{ operationId: 'V4', scope: 'steam', key: '570', gameName: 'Dota 2' }]
  });
  assert.equal(steam.details.steamAppId, 570);
  assert.deepEqual(
    Object.keys(steam.details).filter((key) => key.endsWith('AppId')),
    ['steamAppId']
  );
  assert.equal(await entityBusyFor({ kind: 'steamGame', steamAppId: 570 }, steam.runs), true);
});

test('after a reload, removing one of two same-titled editions keeps only that edition busy', async () => {
  const halo1 = { kind: 'namedGame', service: 'xboxlive', gameName: 'Halo', gameKey: '9N1' };
  const halo2 = { kind: 'namedGame', service: 'xboxlive', gameName: 'Halo', gameKey: '9N2' };
  const named = { operationId: 'G', gameName: 'Halo', entityKind: 'named', service: 'xboxlive' };
  const evicted = { operationId: 'V', scope: 'named', key: 'xboxlive', gameName: 'Halo' };
  for (const [operationType, removals] of [
    ['gameRemoval', { gameRemovals: [{ ...named, gameKey: '9N1' }] }],
    ['evictionRemoval', { evictionRemovals: [{ ...evicted, gameKey: '9N1' }] }]
  ]) {
    const id = operationType === 'gameRemoval' ? 'G' : 'V';
    const keyed = await reloadRemoval(id, operationType, removals);
    assert.equal(keyed.details.gameKey, '9N1', operationType);
    assert.equal(await entityBusyFor(halo1, keyed.runs), true, operationType);
    assert.equal(await entityBusyFor(halo2, keyed.runs), false, operationType);
  }

  // A removal started without a key matches no card: neither edition is busy.
  for (const [operationType, removals] of [
    ['gameRemoval', { gameRemovals: [named] }],
    ['evictionRemoval', { evictionRemovals: [evicted] }]
  ]) {
    const id = operationType === 'gameRemoval' ? 'G' : 'V';
    const keyless = await reloadRemoval(id, operationType, removals);
    assert.equal('gameKey' in keyless.details, false, operationType);
    assert.equal(await entityBusyFor(halo1, keyless.runs), false, operationType);
    assert.equal(await entityBusyFor(halo2, keyless.runs), false, operationType);
  }
});

// ── Store merge rules, one case per letter a-o ─────────────────────────

test('(a) a row not newer than the last accepted one is ignored, also after the card left', () => {
  const browser = new Browser();
  const first = row('R', { percentComplete: 10 });
  browser.push(first);
  const second = row('R', { percentComplete: 20 });
  browser.push(second);
  browser.push({ ...first, percentComplete: 90 });
  assert.equal(browser.card('R').progress, 20, 'an older row is ignored');

  browser.push(row('R', { status: 'completed' }));
  browser.fade();
  browser.push({ ...second, revision: second.revision });
  browser.push(row('R', { status: 'completed' }));
  assert.deepEqual(browser.drawn(), [], 'a delayed row never brings the card back');

  // A dismissed failure stays dismissed.
  const failure = kept('F', { status: 'failed' });
  browser.push(failure);
  browser.state = removeRuns(browser.state, ['F']);
  browser.push({ ...failure, revision: nextRunRevision() });
  assert.deepEqual(browser.drawn(), []);

  // A pushed row for a run the newest snapshot did not hold is a late copy of a reaped run.
  const late = row('LATE');
  browser.snapshot([], nextRunRevision() + 5);
  browser.push(late);
  assert.deepEqual(browser.drawn(), []);
});

test('(a) an ended run is forgotten only after a request started after its first absence', () => {
  const browser = new Browser();
  browser.push(row('R'));
  const end = row('R', { status: 'completed' });
  browser.push(end);
  browser.fade();
  browser.snapshot([]);
  assert.ok(browser.state.ended.has('R'), 'one absence is not enough');
  browser.snapshot([]);
  assert.ok(!browser.state.ended.has('R'));
  browser.push(end);
  assert.deepEqual(browser.drawn(), [], 'its late row is below the snapshot boundary');
});

test('(c, d) rows after a reconnect win over that reconnect snapshot', () => {
  const browser = new Browser();
  browser.push(row('R', { percentComplete: 10 }));
  browser.reconnect();
  const pending = browser.request();
  const captured = row('R', { percentComplete: 20 });
  const fresh = row('R', { percentComplete: 60 });
  browser.push(fresh);
  const newer = row('N');
  pending([captured], captured.revision);
  assert.equal(browser.card('R').progress, 60, 'the snapshot row is older than the push');

  browser.push(newer);
  const another = browser.request();
  another([fresh], fresh.revision);
  assert.deepEqual(
    browser.drawn(),
    ['R:eviction_scan:running', 'N:eviction_scan:running'],
    'a push newer than the snapshot capture survives its absence'
  );
});

test('(e, n) a snapshot refreshes the percent a push never carries', () => {
  const browser = new Browser();
  const first = row('R', { percentComplete: 10, message: 'signalr.evictionScan.scanning' });
  browser.push(first);
  browser.snapshot([{ ...first, percentComplete: 60, message: 'signalr.evictionScan.finalizing' }]);
  assert.equal(browser.card('R').progress, 60);
  assert.equal(browser.card('R').message, 'signalr.evictionScan.finalizing');

  browser.detail('R', { message: 'Scanning 3 of 10', progress: 30 });
  assert.equal(browser.card('R').progress, 30);
  browser.snapshot([{ ...first, percentComplete: 70 }]);
  assert.equal(browser.card('R').progress, 70, 'no event overtook this snapshot');
  assert.equal(browser.card('R').message, 'Scanning 3 of 10', 'the event text stays');

  const pending = browser.request();
  browser.detail('R', { message: 'Scanning 8 of 10', progress: 80 });
  pending([{ ...first, percentComplete: 75 }], first.revision);
  assert.equal(browser.card('R').progress, 80, 'an event after the request started is newer');
});

test('a failed run row with its reason shows the sentence with its value in message and error line', () => {
  const reason = {
    stageKey: 'signalr.depotMapping.github.httpFailed',
    context: { errorDetail: '503', isReconnecting: false, reconnectAttempt: null }
  };
  const failed = kept('D', {
    operationType: 'depotMapping',
    name: 'Depot Mapping',
    status: 'failed',
    message: reason.stageKey,
    error: reason.stageKey,
    failureReason: reason
  });
  const browser = new Browser();
  browser.push(failed);
  const card = browser.card('D');
  assert.equal(card.message, 'GitHub 对仓库映射下载返回了 HTTP 503');
  assert.equal(card.error, 'GitHub 对仓库映射下载返回了 HTTP 503');
  assert.doesNotMatch(card.message, /\{\{/);
  assert.doesNotMatch(card.error, /\{\{/);

  const errors = [];
  const original = console.error;
  console.error = (...args) => errors.push(args[0]);
  try {
    assert.deepEqual(readOperationRun(failed), failed);
    assert.ok(readOperationRun({ ...failed, failureReason: null }));
    assert.equal(readOperationRun({ ...failed, failureReason: { stageKey: '' } }), null);
    assert.equal(
      readOperationRun({ ...failed, failureReason: { stageKey: 'k', context: 3 } }),
      null
    );
  } finally {
    console.error = original;
  }
});

test('(f) a malformed row or snapshot is dropped and logged, never drawn', () => {
  const errors = [];
  const original = console.error;
  console.error = (...args) => errors.push(args[0]);
  try {
    const good = row('R');
    assert.equal(readOperationRun({ ...good, status: 7 }), null);
    const { operationId, ...missingId } = good;
    assert.equal(operationId, 'R');
    assert.equal(readOperationRun(missingId), null);
    assert.equal(readOperationRun({ ...good, startedAt: 'not a date' }), null);
    assert.equal(readOperationRun({ ...good, revision: 0 }), null);
    assert.equal(readOperationRun([good]), null);
    assert.deepEqual(readOperationRun(good), good);
    assert.equal(
      readOperationRunsSnapshot({ runs: [good, { ...good, visibility: 'loud' }], revision: 4 }),
      null
    );
    for (const bad of [
      { ...good, target: 7 },
      { ...good, scheduleKey: 7 },
      { ...good, blockedByOperationType: 7 },
      { ...good, blockedByTarget: 7 },
      { ...good, scanMode: 7 },
      { ...good, scanMode: 'deep' },
      { ...good, blockedByFullRepair: 'yes' },
      { ...good, scanThreshold: '3' },
      { ...good, scanLookbackDays: '7' }
    ]) {
      assert.equal(readOperationRun(bad), null);
      assert.equal(readOperationRunsSnapshot({ runs: [good, bad], revision: 4 }), null);
    }
    const typed = {
      ...good,
      target: 'Portal 2',
      scheduleKey: 'cacheReconciliation',
      blockedByOperationType: 'gameRemoval',
      blockedByTarget: 'Portal 2',
      scanMode: 'full',
      blockedByFullRepair: true,
      scanThreshold: 3,
      scanLookbackDays: 7
    };
    assert.deepEqual(readOperationRun(typed), typed);
    assert.deepEqual(readOperationRunsSnapshot({ runs: [typed], revision: 4 }), {
      runs: [typed],
      revision: 4
    });
    assert.equal(readOperationRunsSnapshot({ runs: {}, revision: 4 }), null);
    assert.deepEqual(readOperationRunsSnapshot({ runs: [good], revision: 4 }), {
      runs: [good],
      revision: 4
    });
    assert.ok(errors.includes('[notifications] dropped malformed run row'));
    assert.ok(errors.includes('[notifications] dropped malformed runs snapshot'));
  } finally {
    console.error = original;
  }
});

test('(j) a completion after the terminal row fills the text, not the status or how long it stays', () => {
  const browser = new Browser();
  browser.push(row('R'));
  browser.push(kept('R', { status: 'failed', error: 'signalr.generic.failed' }));
  browser.detail('R', { message: 'Scanning' }, 'event');
  assert.equal(browser.card('R').message, 'signalr.evictionScan.scanning');
  browser.detail(
    'R',
    { message: 'Scan failed: disk gone', error: 'Scan failed: disk gone' },
    'completion'
  );
  const card = browser.card('R');
  assert.equal(card.status, 'failed');
  assert.equal(card.message, 'Scan failed: disk gone');
  assert.equal(card.error, 'Scan failed: disk gone');
  assert.equal(browser.state.entries.get('R').retained, true);
});

test('(k) detail from before a reconnect is recovered after it, and a stale recovery changes nothing', () => {
  const browser = new Browser();
  browser.push(row('R'));
  browser.detail('R', { message: 'Scanning 3 of 10', progress: 30 });
  const staleGeneration = browser.state.generation;
  browser.reconnect();
  const result = browser.snapshot([row('R')]);
  assert.deepEqual(result.recover, ['R']);
  assert.equal(browser.card('R').message, 'signalr.evictionScan.scanning');

  const recoverWith = (requestSeq, generation, message) => {
    browser.state = applyDetail(browser.state, 'R', () => ({ message }), 'recovery', {
      requestSeq,
      generation,
      detailRevision: 0
    });
  };
  recoverWith(10, staleGeneration, 'from before the reconnect');
  assert.equal(browser.card('R').message, 'signalr.evictionScan.scanning');
  recoverWith(12, browser.state.generation, 'newer recovery');
  recoverWith(11, browser.state.generation, 'older recovery');
  assert.equal(browser.card('R').message, 'newer recovery');
});

test('(l) a handoff whose successor already ended resolves the waiting card at once', () => {
  const browser = new Browser();
  browser.push(row('N'));
  browser.push(row('N', { status: 'completed' }));
  browser.fade();
  browser.push(row('W', { status: 'queued' }));
  browser.push(row('W', { status: 'completed', nextOperationId: 'N' }));
  assert.deepEqual(browser.drawn(), []);
  assert.deepEqual(locateRun(browser.state, 'W').terminal, {
    operationId: 'N',
    status: 'completed'
  });

  const unsure = new Browser();
  unsure.push(row('W2', { status: 'queued' }));
  unsure.push(row('W2', { status: 'completed', nextOperationId: 'GONE' }));
  assert.deepEqual(unsure.drawn(), ['W2:eviction_scan:queued']);
  unsure.snapshot([]);
  assert.deepEqual(unsure.drawn(), []);
  assert.deepEqual(locateRun(unsure.state, 'W2').terminal, { operationId: 'GONE', status: 'gone' });
});

test('(m) two overlapping snapshots that both miss an ended run keep its record', () => {
  const browser = new Browser();
  browser.push(row('R'));
  const end = row('R', { status: 'completed' });
  browser.push(end);
  browser.fade();
  const first = browser.request();
  const second = browser.request();
  first([]);
  second([]);
  assert.ok(browser.state.ended.has('R'));
  browser.push({ ...end, revision: nextRunRevision() });
  assert.deepEqual(browser.drawn(), []);
});

test('handoffs converge: two predecessors merge into one card drawn as its row says', () => {
  const browser = new Browser();
  browser.push(row('CW1', { status: 'queued' }));
  browser.push(row('CW2', { status: 'queued', visibility: 'background' }));
  browser.push(row('CN', { visibility: 'background' }));
  browser.push(row('CW1', { status: 'completed', nextOperationId: 'CN' }));
  browser.push(row('CW2', { status: 'completed', nextOperationId: 'CN' }));
  assert.deepEqual(
    browser.drawn(),
    ['CW1:eviction_scan:running:row'],
    'the merged card is as visible as the successor row, never more'
  );
  // The server raises the successor for the full card it absorbed.
  browser.push(row('CN'));
  assert.deepEqual(browser.drawn(), ['CW1:eviction_scan:running']);
  assert.deepEqual(browser.state.entries.get('CN').aliases, ['CW2', 'CW1', 'CN']);
  assert.deepEqual(browser.merged, [
    { from: 'CW1', to: 'CN' },
    { from: 'CW2', to: 'CN' }
  ]);
});

test('a handoff card is drawn as visible as the last row says, never a value of its own', () => {
  // A Manual-only schedule: the run someone started waits as a full card and hands its work to
  // the scheduled run, a background row until the server raises it.
  const promoted = new Browser();
  promoted.push(row('W', { status: 'queued' }));
  promoted.push(row('N', { visibility: 'background', previousOperationId: 'W' }));
  assert.deepEqual(promoted.drawn(), ['W:eviction_scan:running:row']);
  promoted.push(row('N'));
  assert.deepEqual(promoted.drawn(), ['W:eviction_scan:running']);
  promoted.push(row('N', { visibility: 'background' }));
  assert.deepEqual(promoted.drawn(), ['W:eviction_scan:running:row']);

  // The same work continued on the waiting id, and a successor seen before the handoff row.
  const continued = new Browser();
  continued.push(row('C', { status: 'queued' }));
  continued.push(row('C', { visibility: 'background' }));
  assert.deepEqual(continued.drawn(), ['C:eviction_scan:running:row']);

  const linked = new Browser();
  linked.push(row('LW', { status: 'queued' }));
  linked.push(row('LN', { visibility: 'background' }));
  linked.push(row('LW', { status: 'completed', nextOperationId: 'LN' }));
  assert.deepEqual(linked.drawn(), ['LW:eviction_scan:running:row']);
  linked.push(row('LN'));
  assert.deepEqual(linked.drawn(), ['LW:eviction_scan:running']);
});

test('a waiter finds how a run ended, following every merge', () => {
  const browser = new Browser();
  browser.push(row('W', { status: 'queued' }));
  browser.push(row('N', { previousOperationId: 'W' }));
  assert.deepEqual(locateRun(browser.state, 'W'), {
    operationId: 'N',
    known: true,
    terminal: undefined
  });
  browser.push(row('N', { status: 'failed', error: 'Boom', retained: true }));
  assert.deepEqual(locateRun(browser.state, 'W').terminal, {
    operationId: 'N',
    status: 'failed',
    error: 'Boom',
    warned: undefined
  });
  assert.deepEqual(browser.ended, [{ operationId: 'N', status: 'failed', error: 'Boom' }]);
  assert.deepEqual(locateRun(browser.state, 'NEVER'), { operationId: 'NEVER', known: false });
});

test('a waiter learns that a run completed with a warning', () => {
  const browser = new Browser();
  browser.push(row('W'));
  browser.push(row('W', { status: 'completed', warnings: DETECTION_WARNING, retained: true }));
  assert.equal(locateRun(browser.state, 'W').terminal.warned, true);

  const clean = new Browser();
  clean.push(row('C'));
  clean.push(row('C', { status: 'completed', retained: true }));
  assert.equal(locateRun(clean.state, 'C').terminal.warned, undefined);

  const failed = new Browser();
  failed.push(row('F'));
  failed.push(row('F', { status: 'failed', warnings: DETECTION_WARNING, retained: true }));
  assert.equal(locateRun(failed.state, 'F').terminal.warned, undefined);
});

// ── The provider's snapshot request, lifted from NotificationsContext.tsx ───

const CONTEXT_PATH = 'src/contexts/notifications/NotificationsContext.tsx';

const flush = async () => {
  for (let i = 0; i < 10; i++) await Promise.resolve();
};

/** The shipped request and push handlers bound to one browser's refs. */
const liftRunHandlers = ({ invoke, fetchWithAuth, sessionId = null }) => {
  const refs = {
    storeRef: { current: createRunStoreState() },
    localRef: { current: [] },
    requestSeqRef: { current: 0 },
    appliedSeqRef: { current: 0 },
    resyncPendingRef: { current: false },
    sessionIdRef: { current: sessionId },
    snapshotRetryRef: { current: undefined },
    isAdminRef: { current: true },
    isConnectedRef: { current: true },
    mountedRef: { current: true }
  };
  const applied = [];
  // The retry timers the request scheduled and cleared; none of them runs unless a test calls it.
  const retries = [];
  const cleared = [];
  const commitApply = (result) => {
    refs.storeRef.current = result.next;
    applied.push(result);
  };
  const requestSnapshot = bindLifted(
    liftHookCallback(CONTEXT_PATH, 'useCallback', 'JoinAuthenticatedGroupAsync'),
    {
      ...refs,
      invoke,
      fetchWithAuth,
      readOperationRunsSnapshot,
      applySnapshot,
      shouldAutoDismiss: () => true,
      commitApply,
      recoverDetails: async () => undefined,
      RUN_LIST_RETRY_DELAY_MS: 5000,
      setTimeout: (callback, delay) => {
        retries.push({ callback, delay });
        return retries.length;
      },
      clearTimeout: (id) => cleared.push(id),
      // The retry calls the request itself.
      requestSnapshot: () => requestSnapshot()
    }
  );
  const handleRun = bindLifted(
    liftHookCallback(CONTEXT_PATH, 'useCallback', 'readOperationRun(value)'),
    {
      ...refs,
      readOperationRun,
      applyRun,
      requestSnapshot,
      shouldAutoDismiss: () => true,
      commitApply
    }
  );
  return { ...refs, applied, retries, cleared, requestSnapshot, handleRun };
};

const response = (runs, snapshotRevision = nextRunRevision()) => ({
  ok: true,
  status: 200,
  json: async () => ({ runs, revision: snapshotRevision })
});

test('(i) every snapshot request waits for the admin group join, resolved or rejected', async () => {
  for (const outcome of ['resolve', 'reject']) {
    const join = deferred();
    const fetched = [];
    const handlers = liftRunHandlers({
      invoke: () => join.promise,
      fetchWithAuth: async (url) => {
        fetched.push(url);
        return response([row('R')]);
      }
    });
    const request = handlers.requestSnapshot();
    await flush();
    assert.deepEqual(fetched, [], `no fetch before the join settles (${outcome})`);
    if (outcome === 'resolve') join.resolve();
    else join.reject(new Error('connection dropped'));
    await request;
    assert.deepEqual(fetched, ['/api/operations/runs'], outcome);
    assert.equal(handlers.applied.length, 1);
  }

  // Mount, connect and tab return all go through this one function.
  const source = (await import('node:fs')).readFileSync(
    new URL(`../${CONTEXT_PATH}`, import.meta.url),
    'utf8'
  );
  assert.equal(source.match(/JoinAuthenticatedGroupAsync/g).length, 1);
  assert.match(source, /if \(isAdmin\) void requestSnapshot\(\);/);
  assert.match(source, /if \(isAdminRef\.current\) void requestSnapshot\(\);/);
  assert.match(
    source,
    /document\.visibilityState === 'visible' && isAdminRef\.current\) void requestSnapshot\(\)/
  );
});

test('(b) a response older than one applied, or from before a reconnect, is dropped whole', async () => {
  const answers = [deferred(), deferred()];
  let call = 0;
  const handlers = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: () => answers[call++].promise
  });
  const older = handlers.requestSnapshot();
  const newer = handlers.requestSnapshot();
  await flush();
  answers[1].resolve(response([row('NEW')]));
  await newer;
  answers[0].resolve(response([row('OLD')]));
  await older;
  assert.deepEqual([...handlers.storeRef.current.entries.keys()], ['NEW']);

  const across = deferred();
  const reconnecting = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: () => across.promise
  });
  const pending = reconnecting.requestSnapshot();
  await flush();
  reconnecting.storeRef.current = nextGeneration(reconnecting.storeRef.current);
  across.resolve(response([row('R')]));
  await pending;
  assert.equal(reconnecting.applied.length, 0);
});

test('a run list requested before a session change is refused whole', async () => {
  const answer = deferred();
  const handlers = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: () => answer.promise,
    sessionId: 'session-a'
  });
  handlers.handleRun(row('L', signIn));
  assert.ok(handlers.storeRef.current.entries.has('L'), 'the owner browser drew it');
  const pending = handlers.requestSnapshot();
  await flush();
  handlers.storeRef.current = changeSession(handlers.storeRef.current, 'session-b');
  handlers.sessionIdRef.current = 'session-b';
  assert.equal(handlers.storeRef.current.entries.size, 0, 'gone before any answer');
  answer.resolve(response([row('L', signIn), row('R')]));
  await pending;
  assert.equal(handlers.applied.length, 1, 'only the push was applied, never the late list');
  assert.equal(handlers.storeRef.current.entries.size, 0);
});

test('the session effect ends the earlier session cards first, then asks for the run list', () => {
  const calls = [];
  const effect = (sessionBefore, sessionId, isAdmin) => {
    const refs = {
      storeRef: {
        current: pushRun(
          modules,
          createRunStoreState(),
          row('R', { operationType: 'gameDetection' })
        )
      },
      sessionBeforeRef: { current: sessionBefore },
      isAdminRef: { current: isAdmin }
    };
    bindLifted(liftHookCallback(CONTEXT_PATH, 'useEffect', 'changeSession('), {
      ...refs,
      sessionId,
      changeSession: (state, id) => {
        calls.push(['changeSession', id]);
        return changeSession(state, id);
      },
      commit: () => calls.push(['commit']),
      requestSnapshot: async () => calls.push(['requestSnapshot'])
    })();
    return refs;
  };

  effect('session-a', 'session-a', true);
  assert.deepEqual(calls, [], 'the first render and an unchanged session do nothing');
  const refs = effect('session-a', 'session-b', true);
  assert.deepEqual(calls, [['changeSession', 'session-b'], ['commit'], ['requestSnapshot']]);
  assert.equal(refs.sessionBeforeRef.current, 'session-b');
  calls.length = 0;
  effect('session-a', null, false);
  assert.deepEqual(calls, [['changeSession', null], ['commit']], 'a sign-out asks for nothing');
});

// ── The provider's exit for a run card that leaves on its own ───────────────

/**
 * The shipped `fadeLeavingRuns`, Keep Notifications Visible handler and unmount cleanup bound to
 * one browser's store, recording each fade started. The browser's `keepSuccessVisible` is the
 * setting.
 */
const liftFadeLeavingRuns = (browser) => {
  const removing = [];
  const listeners = new Map();
  const autoDismissTimersRef = { current: new Map() };
  const storeRef = {
    get current() {
      return browser.state;
    },
    set current(state) {
      browser.state = state;
    }
  };
  const window = {
    dispatchEvent: (event) => removing.push(event.detail.notificationId),
    addEventListener: (name, handler) => listeners.set(name, handler),
    removeEventListener: () => undefined
  };
  const APP_EVENTS = {
    NOTIFICATION_REMOVING: 'removing',
    NOTIFICATION_VISIBILITY_CHANGE: 'visibility-change'
  };
  const shouldAutoDismiss = () => !browser.keepSuccessVisible;
  const lift = (hook, marker, bindings) =>
    bindLifted(liftHookCallback(CONTEXT_PATH, hook, marker), bindings);
  const fadeLeavingRuns = lift('useCallback', 'turned on during the hold keeps the card', {
    storeRef,
    autoDismissTimersRef,
    fadingRef: { current: new Set() },
    window,
    APP_EVENTS,
    AUTO_DISMISS_DELAY_MS: modules.AUTO_DISMISS_DELAY_MS,
    NOTIFICATION_ANIMATION_DURATION_MS: modules.NOTIFICATION_ANIMATION_DURATION_MS,
    removeRuns,
    commit: () => undefined,
    shouldAutoDismiss
  });
  lift('useEffect', 'handleNotificationVisibilityChange', {
    shouldAutoDismiss,
    storeRef,
    autoDismissTimersRef,
    releaseKeptSuccess,
    localRef: { current: [] },
    isTerminalNotificationStatus: modules.isTerminalNotificationStatus,
    scheduleAutoDismiss: () => undefined,
    fadeLeavingRuns,
    commit: () => undefined,
    window,
    APP_EVENTS
  })();
  const unmount = lift('useEffect', 'mountedRef.current = false', {
    autoDismissTimersRef,
    snapshotRetryRef: { current: undefined },
    waitersRef: { current: new Set() },
    mountedRef: { current: true }
  })();
  return {
    fadeLeavingRuns,
    removing,
    /** The setting changed on this screen: the provider's handler runs as it does in the app. */
    setKeepVisible: (on) => {
      browser.keepSuccessVisible = on;
      listeners.get(APP_EVENTS.NOTIFICATION_VISIBILITY_CHANGE)();
    },
    unmount
  };
};

test('a finished run card that leaves on its own stays for the popup time, then fades', () => {
  const hold = modules.AUTO_DISMISS_DELAY_MS;
  const fade = modules.NOTIFICATION_ANIMATION_DURATION_MS;
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const status of ['completed', 'canceled']) {
      for (const keepSuccessVisible of [false, true]) {
        const label = `${status} keep=${keepSuccessVisible}`;
        const browser = new Browser({ keepSuccessVisible });
        const exit = liftFadeLeavingRuns(browser);
        browser.push(row('R'));
        browser.push(row('R', { status }));
        exit.fadeLeavingRuns();
        mock.timers.tick(hold - 1);
        assert.deepEqual(browser.drawn(), [`R:eviction_scan:${status}`], `${label} at ${hold - 1}`);
        assert.deepEqual(exit.removing, [], `${label}: no fade yet`);
        // Two ticks: a timer the hold's callback starts does not fire inside the same tick.
        mock.timers.tick(1);
        mock.timers.tick(fade);
        assert.deepEqual(
          browser.drawn(),
          keepSuccessVisible ? [`R:eviction_scan:${status}`] : [],
          `${label} after the hold and the fade`
        );
      }
    }
  } finally {
    mock.timers.reset();
  }
});

test('a leaving run card taken over by a newer run, or closed by hand, is not faded again', () => {
  const hold = modules.AUTO_DISMISS_DELAY_MS;
  const fade = modules.NOTIFICATION_ANIMATION_DURATION_MS;
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    // The next run absorbs the card while it is held: the card lights up again and stays.
    const relit = new Browser();
    const relitExit = liftFadeLeavingRuns(relit);
    relit.push(row('W'));
    relit.push(row('W', { status: 'completed' }));
    relitExit.fadeLeavingRuns();
    mock.timers.tick(1000);
    relit.push(row('N', { previousOperationId: 'W' }));
    relitExit.fadeLeavingRuns();
    mock.timers.tick(hold);
    mock.timers.tick(fade);
    assert.deepEqual(relit.drawn(), ['W:eviction_scan:running']);
    assert.deepEqual(relitExit.removing, []);

    // Taken over, then ended again inside the first hold: the card gets a full hold from its new
    // ending, not what was left of the first one.
    const again = new Browser();
    const againExit = liftFadeLeavingRuns(again);
    again.push(row('A1'));
    again.push(row('A1', { status: 'completed' }));
    againExit.fadeLeavingRuns();
    mock.timers.tick(1000);
    again.push(row('A2', { previousOperationId: 'A1' }));
    againExit.fadeLeavingRuns();
    mock.timers.tick(1000);
    again.push(row('A2', { status: 'completed' }));
    againExit.fadeLeavingRuns();
    mock.timers.tick(hold - 1);
    assert.deepEqual(again.drawn(), ['A1:eviction_scan:completed'], 'held a full hold again');
    assert.deepEqual(againExit.removing, []);
    mock.timers.tick(1);
    mock.timers.tick(fade);
    assert.deepEqual(again.drawn(), []);
    assert.deepEqual(againExit.removing, ['A1']);

    // Closed by hand while held: the bar played its own fade, so none starts here.
    const closed = new Browser();
    const closedExit = liftFadeLeavingRuns(closed);
    closed.push(row('C'));
    closed.push(row('C', { status: 'completed' }));
    closedExit.fadeLeavingRuns();
    mock.timers.tick(1000);
    closed.state = removeRuns(closed.state, ['C']);
    mock.timers.tick(hold);
    mock.timers.tick(fade);
    assert.deepEqual(closedExit.removing, []);
  } finally {
    mock.timers.reset();
  }
});

test('a leaving run card stays when Keep Notifications Visible is turned on during its hold', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const browser = new Browser();
    const exit = liftFadeLeavingRuns(browser);
    browser.push(row('R'));
    browser.push(row('R', { status: 'completed' }));
    exit.fadeLeavingRuns();
    mock.timers.tick(2000);
    browser.keepSuccessVisible = true;
    mock.timers.tick(modules.AUTO_DISMISS_DELAY_MS);
    mock.timers.tick(modules.NOTIFICATION_ANIMATION_DURATION_MS);
    assert.deepEqual(browser.drawn(), ['R:eviction_scan:completed']);
    assert.deepEqual(exit.removing, []);
  } finally {
    mock.timers.reset();
  }
});

test('a card closed on another screen leaves at once, whatever Keep Notifications Visible says', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const keepSuccessVisible of [true, false]) {
      for (const how of ['closed row', 'missing from a snapshot']) {
        const label = `${how}, keep=${keepSuccessVisible}`;
        const browser = new Browser({ keepSuccessVisible });
        const exit = liftFadeLeavingRuns(browser);
        const failure = kept('F', { status: 'failed' });
        browser.push(failure);
        if (how === 'closed row')
          browser.push({ ...failure, closed: true, revision: nextRunRevision() });
        else browser.snapshot([]);
        exit.fadeLeavingRuns();
        mock.timers.tick(1);
        mock.timers.tick(modules.NOTIFICATION_ANIMATION_DURATION_MS);
        assert.deepEqual(browser.drawn(), [], label);
        assert.deepEqual(exit.removing, ['F'], label);
      }
    }
  } finally {
    mock.timers.reset();
  }
});

test('Keep Notifications Visible turned on, then off, gives a leaving card a fresh hold', () => {
  const hold = modules.AUTO_DISMISS_DELAY_MS;
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const browser = new Browser();
    const exit = liftFadeLeavingRuns(browser);
    browser.push(row('R'));
    browser.push(row('R', { status: 'completed' }));
    exit.fadeLeavingRuns();
    mock.timers.tick(1000);
    exit.setKeepVisible(true);
    mock.timers.tick(1000);
    exit.setKeepVisible(false);
    mock.timers.tick(hold - 1);
    assert.deepEqual(
      browser.drawn(),
      ['R:eviction_scan:completed'],
      'a full hold from turning off'
    );
    assert.deepEqual(exit.removing, []);
    mock.timers.tick(1);
    mock.timers.tick(modules.NOTIFICATION_ANIMATION_DURATION_MS);
    assert.deepEqual(browser.drawn(), []);
  } finally {
    mock.timers.reset();
  }
});

test('an older fade never removes the newer run that took over its card', () => {
  const hold = modules.AUTO_DISMISS_DELAY_MS;
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const browser = new Browser();
    const exit = liftFadeLeavingRuns(browser);
    browser.push(row('W'));
    browser.push(row('W', { status: 'completed' }));
    exit.fadeLeavingRuns();
    mock.timers.tick(hold);
    mock.timers.tick(100);
    assert.deepEqual(exit.removing, ['W'], 'the old run is fading');
    browser.push(row('N', { previousOperationId: 'W' }));
    exit.fadeLeavingRuns();
    mock.timers.tick(100);
    browser.push(row('N', { status: 'completed' }));
    exit.fadeLeavingRuns();
    mock.timers.tick(200);
    assert.deepEqual(browser.drawn(), ['W:eviction_scan:completed'], 'the old fade has run out');
    mock.timers.tick(hold - 201);
    assert.deepEqual(
      browser.drawn(),
      ['W:eviction_scan:completed'],
      'a full hold after its ending'
    );
    mock.timers.tick(1);
    mock.timers.tick(modules.NOTIFICATION_ANIMATION_DURATION_MS);
    assert.deepEqual(browser.drawn(), []);
  } finally {
    mock.timers.reset();
  }
});

test('an unmount during a run card fade stops the fade', () => {
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    const browser = new Browser();
    const exit = liftFadeLeavingRuns(browser);
    browser.push(row('R'));
    browser.push(row('R', { status: 'completed' }));
    exit.fadeLeavingRuns();
    mock.timers.tick(modules.AUTO_DISMISS_DELAY_MS);
    mock.timers.tick(100);
    assert.deepEqual(exit.removing, ['R'], 'the fade started');
    exit.unmount();
    mock.timers.tick(modules.NOTIFICATION_ANIMATION_DURATION_MS);
    assert.ok(browser.state.entries.has('R'), 'no timer ran after the unmount');
  } finally {
    mock.timers.reset();
  }
});

test('(h, o) a dropped row or a failed request asks again on the next push', async () => {
  const fetched = [];
  let fail = true;
  const handlers = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: async (url) => {
      fetched.push(url);
      return fail ? { ok: false, status: 500 } : response([]);
    }
  });
  await handlers.requestSnapshot();
  assert.equal(handlers.resyncPendingRef.current, true);
  fail = false;
  handlers.handleRun(row('R'));
  await flush();
  assert.equal(fetched.length, 2, 'exactly one new snapshot request');
  assert.equal(handlers.resyncPendingRef.current, false);

  const errors = console.error;
  console.error = () => undefined;
  try {
    handlers.handleRun({ operationId: 'R', status: 7 });
  } finally {
    console.error = errors;
  }
  await flush();
  assert.equal(fetched.length, 3, 'a row this browser dropped asks for a snapshot at once');
});

test('(p) a failed run-list read is asked again after 5 s while connected, and ends a run that finished meanwhile', async () => {
  const fetched = [];
  let fail = true;
  const handlers = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: async (url) => {
      fetched.push(url);
      return fail ? { ok: false, status: 500 } : response([]);
    }
  });
  handlers.handleRun(row('R'));
  await handlers.requestSnapshot();
  assert.deepEqual(
    handlers.retries.map((retry) => retry.delay),
    [5000]
  );

  fail = false;
  handlers.retries[0].callback();
  await flush();
  assert.equal(fetched.length, 2);
  assert.ok(handlers.cleared.includes(1), 'a new request replaces the scheduled retry');
  assert.deepEqual(handlers.applied.at(-1).ended, [{ operationId: 'R', status: 'gone' }]);
  assert.deepEqual(deriveNotifications(handlers.storeRef.current, []), []);

  fail = true;
  await handlers.requestSnapshot();
  assert.equal(handlers.retries.length, 2);
  handlers.isConnectedRef.current = false;
  handlers.retries[1].callback();
  await flush();
  assert.equal(fetched.length, 3, 'no request while the connection is down');
});

test('a run-list read that fails after the provider unmounted schedules no retry', async () => {
  const answer = deferred();
  const handlers = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: () => answer.promise
  });
  const pending = handlers.requestSnapshot();
  await flush();
  bindLifted(liftHookCallback(CONTEXT_PATH, 'useEffect', 'mountedRef.current = false'), {
    autoDismissTimersRef: { current: new Map() },
    snapshotRetryRef: handlers.snapshotRetryRef,
    waitersRef: { current: new Set() },
    mountedRef: handlers.mountedRef,
    clearTimeout: (id) => handlers.cleared.push(id)
  })()();
  answer.resolve({ ok: false, status: 500 });
  await pending;
  assert.equal(handlers.retries.length, 0, 'no retry outlives the provider');
});

test('a handoff to an unknown successor asks for a snapshot once', async () => {
  const fetched = [];
  const handlers = liftRunHandlers({
    invoke: async () => undefined,
    fetchWithAuth: async (url) => {
      fetched.push(url);
      return response([row('N')]);
    }
  });
  handlers.handleRun(row('W', { status: 'queued' }));
  handlers.handleRun(row('W', { status: 'completed', nextOperationId: 'N' }));
  await flush();
  assert.equal(fetched.length, 1);
  assert.equal(handlers.storeRef.current.entries.get('N').cardId, 'W');
});

// ── The provider's waiter, lifted from NotificationsContext.tsx ─────────────

test('a waiter follows a promotion before it reads a status, and a later 404 releases it', async () => {
  class ApiError extends Error {
    constructor(status) {
      super(`status ${status}`);
      this.status = status;
    }
  }
  const answers = [];
  const storeRef = { current: createRunStoreState() };
  const follow = bindLifted(liftHookCallback(CONTEXT_PATH, 'useMemo', 'probeRun'), {
    storeRef,
    locateRun,
    ApiService: {
      getTrackedOperation: async (id) => {
        const answer = answers.shift();
        assert.equal(id, answer.id);
        if (answer.throws) throw answer.throws;
        return answer.body;
      }
    },
    ApiError,
    isTerminalNotificationStatus: (status) =>
      ['completed', 'failed', 'canceled', 'skipped'].includes(status),
    endStatus: (status) => status
  })();
  const settled = [];
  const waiter = { target: 'W', probing: false, settle: (end) => settled.push(end) };

  answers.push(
    { id: 'W', body: { id: 'W', status: 'completed', nextOperationId: 'N' } },
    { id: 'N', body: { id: 'N', status: 'running' } }
  );
  follow(waiter, true);
  await flush();
  assert.deepEqual(settled, [], 'a live successor keeps the waiter');
  assert.equal(waiter.target, 'N');

  answers.push({ id: 'N', throws: new ApiError(404) });
  follow(waiter, true);
  await flush();
  assert.deepEqual(settled, [{ operationId: 'N', status: 'gone' }]);

  // A run that ended before anyone waited for it answers with its terminal status.
  const late = { target: 'DONE', probing: false, settle: (end) => settled.push(end) };
  answers.push({ id: 'DONE', body: { id: 'DONE', status: 'failed', error: 'Boom' } });
  follow(late, true);
  await flush();
  assert.deepEqual(settled.at(-1), { operationId: 'DONE', status: 'failed', error: 'Boom' });

  // A run the store already knows is followed from the store, with no request.
  storeRef.current = pushRun(modules, storeRef.current, row('KNOWN', { status: 'queued' }));
  const known = { target: 'KNOWN', probing: false, settle: (end) => settled.push(end) };
  follow(known, true);
  await flush();
  assert.equal(answers.length, 0);
  assert.equal(known.target, 'KNOWN');
});

// ── A job's cache repair after it ended ─────────────────────────────────────

/** A terminal row of a job whose cache repair still runs. */
const repairingRow = (operationId, fields = {}) =>
  row(operationId, { status: 'canceled', repairing: true, repairError: null, ...fields });
/** The row of a job whose repair gave up: the server keeps it, with the reason. */
const failedOutRow = (operationId, fields = {}) =>
  row(operationId, {
    status: 'canceled',
    repairing: false,
    retained: true,
    repairError: 'disk busy',
    ...fields
  });
const HIDDEN_REPAIRS_KEY = 'lancache_hidden_repairing_runs';
/** A removal: the one kind of canceled job whose card names its repair. */
const CLEAR = { operationType: 'cacheClearing', name: 'Cache Clearing' };

test('a job that ends while its repair runs keeps its card, teal, until the repair ends', () => {
  // A canceled scan or import still says it is canceling; a canceled removal names its repair.
  for (const [fields, type, status, message] of [
    [{}, 'eviction_scan', 'canceling', 'Canceling...'],
    [
      { operationType: 'logProcessing', name: 'Log Processing' },
      'log_processing',
      'canceling',
      'Canceling...'
    ],
    [CLEAR, 'cache_clearing', 'repairing', 'common.notifications.repairing.canceled']
  ]) {
    globalThis.sessionStorage = new MemoryStorage();
    const browser = new Browser();
    browser.push(row('R', fields));
    browser.state = setRunCancel(browser.state, 'R', { cancelRequested: true, cancelSent: true });
    browser.push(repairingRow('R', fields));
    assert.deepEqual(browser.drawn(), [`R:${type}:${status}`]);
    const card = browser.card('R');
    assert.equal(card.message, message);
    assert.equal(card.progress, undefined);
    assert.equal(card.details.repairing, true, 'its X hides the card and cancels nothing');
    assert.equal(card.details.canceled, undefined, 'it is not drawn gray before its repair ends');
    assert.equal(
      card.details.cancelRequested,
      undefined,
      'an ended job carries no cancel to force'
    );
    const entry = browser.state.entries.get('R');
    assert.equal(entry.retained, false, 'a repairing card is not a kept ending');
    assert.equal(entry.leaving, false);
    assert.deepEqual(
      browser.ended,
      [{ operationId: 'R', status: 'canceled', error: undefined }],
      'the job ended, so its waiters resolve'
    );

    browser.push(row('R', { ...fields, status: 'canceled', repairing: false, repairError: null }));
    assert.deepEqual(browser.drawn(), [`R:${type}:canceled`], 'then it ends as it does today');
    assert.equal(browser.card('R').details.repairing, undefined);
    assert.equal(browser.state.entries.get('R').leaving, true);
  }

  for (const status of ['completed', 'failed', 'skipped']) {
    const fresh = new Browser();
    fresh.snapshot([repairingRow('S', { status })]);
    assert.deepEqual(fresh.drawn(), ['S:eviction_scan:repairing'], 'a snapshot creates the card');
    assert.equal(fresh.card('S').message, `common.notifications.repairing.${status}`);
  }
});

test('a run row carries repairing, repairError and fullRepair only in their wire types', () => {
  const quiet = mock.method(console, 'error', () => undefined);
  try {
    assert.equal(readOperationRun(row('A', { repairing: 'yes' })), null);
    assert.equal(readOperationRun(row('A', { repairError: 5 })), null);
    assert.equal(readOperationRun(row('A', { fullRepair: 1 })), null);
  } finally {
    quiet.mock.restore();
  }
  assert.ok(readOperationRun(row('A', { repairing: true, repairError: null, fullRepair: false })));
  assert.ok(readOperationRun(row('A', { repairError: 'disk busy' })));

  // A row whose repair did not fail sends null: no red repair card and no Retry.
  const browser = new Browser();
  browser.push(row('N'));
  browser.push(kept('N', { status: 'failed', error: 'Boom', repairing: false, repairError: null }));
  assert.deepEqual(browser.drawn(), ['N:eviction_scan:failed']);
  assert.equal(browser.card('N').details.repairFailed, undefined);
  assert.doesNotMatch(browser.card('N').message, /Repair failed/);
});

test('a repair that fails out turns its card red with Retry, and Retry turns it teal again', () => {
  globalThis.sessionStorage = new MemoryStorage();
  const browser = new Browser({ keepSuccessVisible: true });
  browser.push(row('R', CLEAR));
  browser.push(repairingRow('R', CLEAR));
  browser.push(failedOutRow('R', CLEAR));
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:failed']);
  const red = browser.card('R');
  assert.equal(red.message, 'Repair failed: disk busy');
  assert.equal(red.details.repairFailed, true);
  assert.deepEqual(red.details.closeOperationIds, ['R']);

  // A refusal reaches the card as its key, in the reader's language.
  const refused = new Browser({ keepSuccessVisible: true });
  refused.push(row('K'));
  refused.push(repairingRow('K'));
  refused.push(failedOutRow('K', { repairError: 'errors.unmappedRemoval.logsBehind' }));
  assert.equal(refused.card('K').message, 'Repair failed: 日志处理尚未读取所有访问日志。');
  // The Windows Docker writer refusal, which a removal's log step can raise.
  refused.push(row('W'));
  refused.push(repairingRow('W'));
  refused.push(failedOutRow('W', { repairError: 'errors.logs.windowsDockerUnsupported' }));
  assert.equal(
    refused.card('W').message,
    'Repair failed: 此实现不支持原生 Windows Manager 修改日志。'
  );
  // A removal it refused, drawn from its row after a reload, shows the same reason.
  refused.push(row('G', { operationType: 'gameRemoval' }));
  refused.push(
    kept('G', {
      operationType: 'gameRemoval',
      status: 'failed',
      error: 'errors.logs.windowsDockerUnsupported'
    })
  );
  assert.equal(refused.card('G').error, '此实现不支持原生 Windows Manager 修改日志。');

  // Retry: the server runs the repair again under the same id.
  browser.push(repairingRow('R', CLEAR));
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:repairing']);
  assert.equal(browser.card('R').details.repairFailed, undefined);
  // Turning Keep Notifications Visible off releases kept successes, never a repairing card.
  browser.state = releaseKeptSuccess(browser.state);
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:repairing']);
  browser.push(failedOutRow('R', CLEAR));
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:failed']);
  assert.equal(browser.card('R').details.repairFailed, true);

  // Retry of a canceled scan's repair says it is canceling again.
  refused.push(repairingRow('K'));
  assert.equal(refused.card('K').status, 'canceling');
  assert.equal(refused.card('K').message, 'Canceling...');
  assert.equal(refused.card('K').details.repairFailed, undefined);
});

test('a failed-out repair with a reason fills its folder in both languages and drops bad rows', () => {
  const quiet = mock.method(console, 'error', () => undefined);
  try {
    assert.equal(
      readOperationRun(
        row('M_NO_KEY', { repairFailureReason: { context: { path: '/logs/lan2' } } })
      ),
      null
    );
    assert.equal(
      readOperationRun(
        row('M_EMPTY_KEY', {
          repairFailureReason: { stageKey: '', context: { path: '/logs/lan2' } }
        })
      ),
      null
    );
    assert.equal(
      readOperationRun(
        row('M_NO_CTX', { repairFailureReason: { stageKey: 'errors.logs.mountNotAnswering' } })
      ),
      null
    );
    assert.equal(
      readOperationRun(
        row('M_BAD_CTX', {
          repairFailureReason: { stageKey: 'errors.logs.mountNotAnswering', context: 'bad' }
        })
      ),
      null
    );
  } finally {
    quiet.mock.restore();
  }
  assert.ok(readOperationRun(row('M_NULL', { repairFailureReason: null })));

  const mountFailureFields = {
    repairError: 'errors.logs.mountNotAnswering',
    repairFailureReason: {
      stageKey: 'errors.logs.mountNotAnswering',
      context: { path: '/logs/lan2' }
    }
  };
  const browser = new Browser({ keepSuccessVisible: true });
  browser.push(row('M', CLEAR));
  browser.push(repairingRow('M', CLEAR));
  browser.push(failedOutRow('M', { ...CLEAR, ...mountFailureFields }));
  assert.equal(
    browser.card('M').message,
    'Repair failed: 日志目录 /logs/lan2 没有响应。请检查日志挂载，然后重试。'
  );
  assert.ok(!browser.card('M').message.includes('{{'));

  const previousLanguage = globalThis.readerLanguage;
  globalThis.readerLanguage = 'en';
  try {
    const english = new Browser({ keepSuccessVisible: true });
    english.push(row('M'));
    english.push(repairingRow('M'));
    english.push(failedOutRow('M', mountFailureFields));
    assert.equal(
      english.card('M').message,
      'Repair failed: The log directory /logs/lan2 did not answer. Check the log mount, then try again.'
    );
    assert.ok(!english.card('M').message.includes('{{'));
  } finally {
    globalThis.readerLanguage = previousLanguage;
  }

  browser.push(repairingRow('M', { ...CLEAR, repairFailureReason: null }));
  assert.deepEqual(browser.drawn(), ['M:cache_clearing:repairing']);
  assert.equal(browser.card('M').details.repairFailed, undefined);
  assert.equal(browser.state.entries.get('M').run.repairFailureReason, null);
});

test('a repair row after a cancel answered "already finished" brings the card back, teal', () => {
  const browser = new Browser();
  browser.push(row('R', CLEAR));
  browser.state = removeRuns(browser.state, ['R']);
  assert.deepEqual(browser.drawn(), []);
  browser.push(repairingRow('R', CLEAR));
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:repairing']);

  // A copy older than a snapshot applied since changes nothing: that snapshot did not hold it.
  const late = new Browser();
  late.push(row('L'));
  late.state = removeRuns(late.state, ['L']);
  const stale = repairingRow('L');
  late.snapshot([]);
  late.push(stale);
  assert.deepEqual(late.drawn(), []);
});

test('closing a repairing card hides it to the strip until its repair ends, through reconnects and reloads', () => {
  // A canceled scan's card hides the same way while it still says it is canceling.
  for (const [fields, drawn] of [
    [CLEAR, 'R:cache_clearing:repairing'],
    [{}, 'R:eviction_scan:canceling']
  ]) {
    globalThis.sessionStorage = new MemoryStorage();
    const browser = new Browser();
    browser.push(row('R', fields));
    browser.push(repairingRow('R', fields));
    browser.state = hideRun(browser.state, 'R');
    assert.deepEqual(browser.drawn(), [drawn]);
    assert.equal(browser.card('R').stripOnly, true);
    assert.equal(globalThis.sessionStorage.getItem(HIDDEN_REPAIRS_KEY), '["R"]');

    browser.reconnect();
    browser.snapshot([repairingRow('R', fields)]);
    assert.equal(browser.card('R').stripOnly, true, 'a new connection keeps it hidden');
    const reloaded = new Browser();
    reloaded.snapshot([repairingRow('R', fields)]);
    assert.equal(reloaded.card('R').stripOnly, true, 'a reload of the same tab keeps it hidden');

    // The repair succeeds: the card does not come back, Keep Notifications Visible or not.
    browser.keepSuccessVisible = true;
    browser.push(row('R', { ...fields, status: 'canceled', repairing: false, repairError: null }));
    assert.deepEqual(browser.drawn(), []);
    assert.equal(browser.state.entries.size, 0);
    assert.equal(globalThis.sessionStorage.getItem(HIDDEN_REPAIRS_KEY), '[]');
  }
});

test("a hidden repair of a failed job shows the job's red card when the repair ends", () => {
  globalThis.sessionStorage = new MemoryStorage();
  const browser = new Browser();
  browser.push(row('F'));
  browser.push(repairingRow('F', { status: 'failed', error: 'Boom', retained: true }));
  assert.equal(browser.card('F').message, 'common.notifications.repairing.failed');
  browser.state = hideRun(browser.state, 'F');
  browser.push(kept('F', { status: 'failed', error: 'Boom', repairing: false, repairError: null }));
  assert.deepEqual(browser.drawn(), ['F:eviction_scan:failed']);
  assert.equal(browser.card('F').stripOnly, undefined);
});

test('a hidden repair that fails out shows its red card, and its Retry shows the full teal card', () => {
  globalThis.sessionStorage = new MemoryStorage();
  const browser = new Browser();
  browser.push(row('R', CLEAR));
  browser.push(repairingRow('R', CLEAR));
  browser.state = hideRun(browser.state, 'R');
  browser.push(failedOutRow('R', CLEAR));
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:failed']);
  assert.equal(browser.card('R').stripOnly, undefined);
  assert.equal(globalThis.sessionStorage.getItem(HIDDEN_REPAIRS_KEY), '[]');
  browser.push(repairingRow('R', CLEAR));
  assert.deepEqual(browser.drawn(), ['R:cache_clearing:repairing']);
  assert.equal(browser.card('R').stripOnly, undefined);
});

test('a bulk item still repairing shows its own teal card once the bulk card has left', () => {
  const bulk = bulkRemovalCard({ currentOperationId: 'I1', itemOperationIds: ['I1'] });
  const browser = new Browser({ localCards: [bulk] });
  const item = { operationType: 'gameRemoval', name: 'Game Removal' };
  browser.push(row('I1', item));
  browser.push(repairingRow('I1', { ...item, status: 'completed' }));
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:running']);
  browser.localCards = [{ ...bulk, status: 'completed' }];
  assert.deepEqual(browser.drawn(), ['bulk:bulk_removal:completed'], 'the bulk card ends as today');
  browser.localCards = [];
  assert.deepEqual(browser.drawn(), ['I1:game_removal:repairing']);
});

test('a phase whose repair fails out shows its own red card while its parent card is kept', () => {
  const browser = new Browser();
  const phase = { operationType: 'gameDetection', parentOperationId: 'P', visibility: 'hidden' };
  browser.push(row('P'));
  browser.push(row('C', phase));
  browser.push(kept('P', { status: 'failed', error: 'Boom' }));
  browser.push(repairingRow('C', { ...phase, status: 'completed' }));
  assert.deepEqual(browser.drawn(), ['P:eviction_scan:failed'], 'only repairing, it stays folded');
  browser.push(failedOutRow('C', { ...phase, status: 'completed' }));
  assert.deepEqual(browser.drawn(), ['P:eviction_scan:failed', 'C:game_detection:failed']);
  assert.equal(browser.card('C').details.repairFailed, true);
});

test('a phase that is only repairing keeps its own visibility once its parent card has left', () => {
  for (const [visibility, drawn] of [
    ['hidden', []],
    ['background', ['C:game_detection:repairing:row']]
  ]) {
    const browser = new Browser();
    const phase = { operationType: 'gameDetection', parentOperationId: 'P', visibility };
    browser.push(row('P'));
    browser.push(row('C', phase));
    browser.push(repairingRow('C', { ...phase, status: 'completed' }));
    browser.push(row('P', { status: 'completed' }));
    browser.fade();
    assert.deepEqual(browser.drawn(), drawn, visibility);
  }
});

test('the startup full repair draws a Cache Repair card that leaves the moment the repair succeeds', () => {
  const full = {
    operationType: 'cacheClearing',
    name: 'Cache Clearing',
    status: 'canceled',
    fullRepair: true
  };
  for (const keepSuccessVisible of [false, true]) {
    for (const hidden of [false, true]) {
      const label = `keep ${keepSuccessVisible}, hidden ${hidden}`;
      globalThis.sessionStorage = new MemoryStorage();
      const browser = new Browser({ keepSuccessVisible });
      browser.snapshot([row('D', { ...full, repairing: true, repairError: null })]);
      assert.deepEqual(browser.drawn(), ['D:cache_repair:repairing'], label);
      assert.equal(browser.card('D').message, 'common.notifications.repairing.fullRepair');
      if (hidden) browser.state = hideRun(browser.state, 'D');
      browser.push(row('D', { ...full, repairing: false, repairError: null }));
      assert.deepEqual(browser.drawn(), [], label);
      assert.equal(browser.state.entries.size, 0, label);
    }
  }

  const failing = new Browser();
  failing.snapshot([row('D', { ...full, repairing: true })]);
  failing.push(row('D', { ...full, repairing: false, retained: true, repairError: 'unreadable' }));
  assert.deepEqual(failing.drawn(), ['D:cache_repair:failed']);
  assert.equal(failing.card('D').details.repairFailed, true);
  assert.equal(failing.card('D').message, 'Repair failed: unreadable');

  const job = new Browser();
  job.snapshot([row('J', { ...full, fullRepair: undefined, repairing: true })]);
  assert.deepEqual(job.drawn(), ['J:cache_clearing:repairing']);
  assert.equal(job.card('J').message, 'common.notifications.repairing.canceled');
});

test('a later failed run of the same schedule leaves an older red repair card and its Retry', () => {
  const failed = { status: 'failed', error: 'Boom' };
  const browser = new Browser();
  browser.push(row('A'));
  browser.push(failedOutRow('A', failed));
  browser.push(row('B'));
  browser.push(kept('B', failed));
  assert.deepEqual(browser.drawn(), ['A:eviction_scan:failed', 'B:eviction_scan:failed']);
  assert.equal(browser.card('A').details.repairFailed, true);

  // The other order: the older run's repair fails out after the newer run already failed.
  const late = new Browser();
  late.push(row('C'));
  const firstEnding = repairingRow('C', failed);
  late.push(firstEnding);
  late.push(row('D'));
  late.push(kept('D', failed));
  late.push(failedOutRow('C', { ...failed, completedRevision: firstEnding.revision }));
  assert.deepEqual(late.drawn(), ['C:eviction_scan:failed', 'D:eviction_scan:failed']);

  // Control: an older plain failure is replaced as before.
  const control = new Browser();
  control.push(row('E'));
  control.push(kept('E', failed));
  control.push(row('F'));
  control.push(kept('F', failed));
  assert.deepEqual(control.drawn(), ['F:eviction_scan:failed']);
});

test('a retried repair keeps its card when a later run of its schedule fails', () => {
  globalThis.sessionStorage = new MemoryStorage();
  const browser = new Browser();
  browser.push(row('C'));
  const firstEnding = repairingRow('C', { status: 'failed', error: 'Boom', retained: true });
  browser.push(firstEnding);
  // Every later row of C is the same kept failure, ordered by its first ending.
  const ending = {
    status: 'failed',
    error: 'Boom',
    retained: true,
    completedRevision: firstEnding.revision
  };
  browser.push(failedOutRow('C', ending));
  // Retry clears the repair's error and runs the repair again under the same id.
  browser.push(repairingRow('C', ending));
  browser.push(row('D'));
  browser.push(kept('D', { status: 'failed', error: 'Boom' }));
  assert.deepEqual(browser.drawn(), ['C:eviction_scan:repairing', 'D:eviction_scan:failed']);

  browser.push(failedOutRow('C', ending));
  assert.deepEqual(browser.drawn(), ['C:eviction_scan:failed', 'D:eviction_scan:failed']);
  assert.equal(browser.card('C').details.repairFailed, true);
});

test('every run whose repair still runs is listed, folded and Hidden ones included', () => {
  globalThis.sessionStorage = new MemoryStorage();
  const bulk = bulkRemovalCard({ currentOperationId: 'I1', itemOperationIds: ['I1'] });
  const browser = new Browser({ localCards: [bulk] });
  const item = { operationType: 'gameRemoval', name: 'Game Removal' };
  browser.push(row('I1', item));
  browser.push(repairingRow('I1', item));
  browser.push(row('H', { visibility: 'hidden' }));
  browser.push(repairingRow('H', { visibility: 'hidden' }));
  browser.push(row('C'));
  browser.push(repairingRow('C'));
  // A live row can carry the flag before its job ends; the job's own row decides then.
  browser.push(row('L', { repairing: true }));
  browser.push(row('E'));
  browser.push(repairingRow('E'));
  browser.push(row('E', { status: 'canceled', repairing: false, repairError: null }));

  assert.deepEqual(
    browser
      .cards()
      .filter((card) => card.details?.repairing)
      .map((card) => card.id),
    ['C'],
    'only the card run draws its repair'
  );
  assert.deepEqual(
    deriveRepairingRuns(browser.state).map((run) => `${run.id}:${run.type}:${run.status}`),
    ['I1:game_removal:repairing', 'H:eviction_scan:canceling', 'C:eviction_scan:canceling']
  );
});

test('a failed-out repair under a failed batch card does not keep that card', () => {
  globalThis.sessionStorage = new MemoryStorage();
  const browser = new Browser({
    localCards: [bulkRemovalCard({ itemOperationIds: ['I1', 'I2'] }, { status: 'failed' })]
  });
  const item = { operationType: 'gameRemoval', name: 'Game Removal' };
  const failed = { ...item, status: 'failed', error: 'Boom' };
  browser.push(row('I1', item));
  browser.push(row('I2', item));
  browser.push(failedOutRow('I1', failed));
  browser.push(kept('I2', failed));
  let settled = settleBulkCards(browser.state, browser.localCards);
  browser.state = settled.next;
  assert.deepEqual(settled.release, []);
  assert.deepEqual(browser.drawn(), ['I1:game_removal:failed', 'bulk:bulk_removal:failed']);
  assert.deepEqual(browser.card('bulk').details.closeOperationIds, ['I2']);

  // The other item is closed elsewhere: the batch card can close nothing more, so it leaves.
  browser.push({ ...kept('I2', failed), closed: true });
  settled = settleBulkCards(browser.state, browser.localCards);
  assert.deepEqual(settled.release, ['bulk']);
  assert.equal(browser.card('I1').details.repairFailed, true, 'the red repair card stays');
});

test('hiding a live card whose row already says repairing hides it like any live card', () => {
  globalThis.sessionStorage = new MemoryStorage();
  const browser = new Browser();
  browser.push(row('B', CLEAR));
  browser.push(row('B', { ...CLEAR, repairing: true }));
  assert.deepEqual(browser.drawn(), ['B:cache_clearing:running']);
  browser.state = hideRun(browser.state, 'B');
  assert.deepEqual(browser.drawn(), []);
  assert.equal(globalThis.sessionStorage.getItem(HIDDEN_REPAIRS_KEY), null);

  // The job's ending row draws the card again, teal.
  browser.push(repairingRow('B', CLEAR));
  assert.deepEqual(browser.drawn(), ['B:cache_clearing:repairing']);
  assert.equal(browser.card('B').stripOnly, undefined);
});

test('a running job held at its log step names what holds it, then shows its own progress', () => {
  for (const operationType of ['gameRemoval', 'logProcessing']) {
    const browser = new Browser();
    const fields = { operationType, name: 'Job' };
    browser.push(row('J', fields));
    browser.detail('J', { message: 'Removing files' });
    browser.push(row('J', { ...fields, blockedByName: 'Log Import' }));
    assert.equal(browser.card('J').message, 'Waiting for Log Import to finish...', operationType);
    // A job held at its log step draws the purple waiting card.
    assert.equal(browser.card('J').status, 'queued');
    // The page gates read the run's own status, so a held job still counts as running there.
    assert.equal(
      deriveRuns(browser.state).find((run) => run.id === 'J').status,
      'running',
      operationType
    );
    browser.push(row('J', fields));
    assert.equal(browser.card('J').message, 'Removing files', operationType);
  }
  const waiting = new Browser();
  waiting.push(row('W', { status: 'queued', blockedByName: 'Game Removal' }));
  assert.equal(waiting.card('W').message, 'Waiting for Game Removal to finish...');
});

test("a depot mapping reason sent as a locale key reads in the reader's language", () => {
  const browser = new Browser();
  browser.push(
    kept('D', {
      operationType: 'depotMapping',
      name: 'Depot Mapping',
      status: 'failed',
      error: 'signalr.depotMapping.skippedSteamUnreachable'
    })
  );
  assert.equal(browser.card('D').error, 'Depot mapping did not run: could not reach Steam');
});

test('a card being canceled says so instead of its last progress line', () => {
  const browser = new Browser();
  browser.push(row('R'));
  browser.detail('R', { message: 'Scanning 45%' });
  assert.equal(browser.card('R').message, 'Scanning 45%');
  browser.state = setRunCancel(browser.state, 'R', { cancelRequested: true, cancelSent: true });
  assert.deepEqual(browser.drawn(), ['R:eviction_scan:canceling']);
  assert.equal(browser.card('R').message, 'Canceling...');
  browser.push(row('R', { status: 'canceling' }));
  assert.equal(browser.card('R').message, 'Canceling...');
});

test('a parked scan promoted to a running one says it is canceling, not its waiting line', () => {
  const promoted = new Browser();
  promoted.push(row('W', { status: 'queued', blockedByName: 'Game Removal' }));
  promoted.push(row('N', { previousOperationId: 'W' }));
  promoted.push(row('N', { status: 'canceling', previousOperationId: 'W' }));
  assert.deepEqual(promoted.drawn(), ['W:eviction_scan:canceling']);
  assert.equal(promoted.card('W').message, 'Canceling...');
});

test('a promoted scan canceled from its card says so before the canceling row arrives', () => {
  const clicked = new Browser();
  clicked.push(row('W', { status: 'queued', blockedByName: 'Game Removal' }));
  clicked.push(row('N', { previousOperationId: 'W' }));
  clicked.state = setRunCancel(clicked.state, 'W', { cancelRequested: true, cancelSent: true });
  assert.equal(clicked.card('W').message, 'Canceling...');
});

test('a card that took over a running scan says it is canceling, not the scan line', () => {
  const handedOff = new Browser();
  handedOff.push(row('R'));
  handedOff.detail('R', { message: 'Scanning 45%' });
  handedOff.push(row('S', { status: 'canceling', previousOperationId: 'R' }));
  const [handedOffCard] = handedOff.cards();
  assert.deepEqual(handedOff.drawn(), [`${handedOffCard.id}:eviction_scan:canceling`]);
  assert.equal(handedOffCard.message, 'Canceling...');
});

test('a promoted scan still says it is canceling after a reload that holds its parked row', () => {
  const reloaded = new Browser();
  reloaded.snapshot([
    row('W', { status: 'queued', blockedByName: 'Game Removal' }),
    row('N', { status: 'canceling', previousOperationId: 'W' })
  ]);
  assert.equal(reloaded.card('W').message, 'Canceling...');
});

test('each scheduled operation takes its Schedules page name as its card title', async () => {
  const { NOTIFICATION_TITLE_KEYS } = await import(
    await compileTree('../src/contexts/notifications/notificationTitleKeys.ts')
  );
  // Battle.net and Riot have no Schedules page entry, so they keep their own titles.
  const unscheduled = new Set(['battle_net_game_mapping', 'riot_game_mapping']);
  for (const [type, serviceKey] of Object.entries(
    modules.SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY
  )) {
    if (unscheduled.has(type)) continue;
    assert.equal(
      NOTIFICATION_TITLE_KEYS[type],
      `management.schedules.services.${serviceKey}.displayName`,
      type
    );
  }
});
