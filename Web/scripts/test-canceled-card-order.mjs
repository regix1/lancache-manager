import assert from 'node:assert/strict';
import test from 'node:test';
import {
  appTranslator,
  english,
  englishI18n,
  loadNotificationModules,
  MemoryStorage,
  nextRunRevision,
  operationRunRow
} from './transpile-module.mjs';
import { loadCancel } from './status-word-mounts.mjs';

/**
 * What a card shows after its X is pressed: "Canceling...", then the job's own canceled text in
 * gray, and nothing else, whichever of the server's two endings arrives first. The run's row ends
 * the card and the job's ending message words it. A removal whose cache repair still runs is the
 * one card that says so in between. The jobs come from the shipped registry, and the shipped
 * handlers and run store draw every card, in the app's own English.
 */

globalThis.sessionStorage = new MemoryStorage();
const modules = await loadNotificationModules(englishI18n);
const { getNotificationVariant } = (await loadCancel('canceled-card-order')).cancel;

const CANCELING = english('common.notifications.canceling');
const NO_MESSAGE = english('signalr.generic.canceled');
const REPAIRING = english('common.notifications.repairing.canceled');
/** A detail line of the work that was going on, which no card may keep once its X was pressed. */
const LAST_LINE = 'Finished 9 of 9 files';
const DETECTION_FAILED = english('signalr.gameDetect.error.fatal');

/** A job whose progress and ending events carry a stage key: the last stage it showed, then its canceled key. */
const staged = (stageKey, canceledKey, context = {}, canceled = english(canceledKey, context)) => ({
  progress: { stageKey, context },
  ending: { stageKey: canceledKey, context },
  canceled
});
/** A maintenance job: the server sends its `.complete` key on a cancel too. */
const maintenance = (name) => ({
  progress: {
    stageKey: `signalr.scheduledRun.${name}.running`,
    context: { processed: 9, total: 9 }
  },
  ending: { stageKey: `signalr.scheduledRun.${name}.complete`, context: null },
  canceled: english(`signalr.scheduledRun.${name}.canceled`)
});

/**
 * Every job with a cancel. `progress` is its last progress event, `ending` the event the server
 * sends when it was canceled, and `canceled` the text that event words. A job with no `ending` has
 * no ending message: its card is drawn from its row alone.
 */
const JOBS = {
  game_detection: staged('signalr.gameDetect.db.complete', 'signalr.gameDetect.canceled'),
  eviction_scan: {
    ...staged('signalr.evictionScan.refreshingSummary', 'signalr.evictionScan.canceled', {
      detectionError: 'The detection failed'
    }),
    ending: { stageKey: 'signalr.evictionScan.canceled', context: null },
    // Its detail line warns that its detection phase failed. It tells no progress, so it stays.
    warning: DETECTION_FAILED
  },
  cache_size_scan: staged('signalr.cacheSizeScan.counting', 'signalr.cacheSizeScan.canceled'),
  depot_mapping: staged('signalr.depotMapping.finalized', 'signalr.depotMapping.canceled'),
  epic_game_mapping: staged('signalr.epicMapping.mappingDone', 'signalr.epicMapping.canceled', {
    count: 9
  }),
  xbox_game_mapping: staged('signalr.xboxMapping.mappingDone', 'signalr.xboxMapping.canceled', {
    count: 9
  }),
  battle_net_game_mapping: staged(
    'signalr.battleNetMapping.saving',
    'signalr.battleNetMapping.canceled'
  ),
  riot_game_mapping: staged('signalr.riotMapping.resolving', 'signalr.riotMapping.canceled'),
  scheduled_prefill: {
    row: { serviceId: 'Steam', scheduleId: 'S1' },
    progress: {
      serviceId: 'Steam',
      scheduleId: 'S1',
      stage: 'running',
      stageKey: 'signalr.scheduledPrefill.runningWithCounts',
      stageContext: { completed: 9, total: 9 }
    },
    ending: { serviceId: 'Steam', scheduleId: 'S1' },
    canceled: english('management.schedules.services.scheduledPrefill.events.canceled', {
      service: 'Steam'
    })
  },
  log_rotation: maintenance('logRotation'),
  game_image_fetch: maintenance('gameImageFetch'),
  cache_snapshot: maintenance('cacheSnapshot'),
  operation_history_cleanup: maintenance('operationHistoryCleanup'),
  dashboard_cache_warmer: maintenance('dashboardCacheWarmer'),
  cache_clearing: staged('signalr.cacheClear.completed', 'signalr.cacheClear.canceled'),
  corruption_detection: staged(
    'signalr.corruptionDetect.scanningFull',
    'signalr.corruptionDetect.canceled'
  ),
  corruption_removal: {
    row: { target: 'steam' },
    progress: { service: 'steam', stageKey: 'signalr.corruptionRemove.deletingDb', context: {} },
    ending: { service: 'steam', stageKey: 'signalr.corruptionRemove.canceled', context: {} },
    canceled: english('signalr.corruptionRemove.canceled')
  },
  game_removal: {
    progress: {
      gameName: 'Portal',
      stageKey: 'signalr.gameRemove.finalizing',
      context: { gameName: 'Portal' }
    },
    ending: {
      gameName: 'Portal',
      steamAppId: 400,
      epicAppId: null,
      stageKey: 'signalr.gameRemove.canceled',
      context: { gameName: 'Portal' }
    },
    canceled: english('signalr.gameRemove.canceled', { gameName: 'Portal' })
  },
  service_removal: {
    progress: { serviceName: 'steam', stageKey: 'signalr.serviceRemove.finalizing', context: {} },
    ending: {
      serviceName: 'steam',
      stageKey: 'signalr.serviceRemove.canceled',
      context: { name: 'steam' }
    },
    canceled: english('signalr.serviceRemove.canceled', { name: 'Steam' })
  },
  eviction_removal: staged(
    'signalr.evictionRemove.finalizingRemoval',
    'signalr.evictionRemove.canceled'
  ),
  log_removal: staged(
    'signalr.logRemoval.completeNoFiles',
    'signalr.generic.canceled',
    {},
    NO_MESSAGE
  ),
  log_processing: {
    progress: { mbProcessed: 9, mbTotal: 9 },
    ending: { message: 'signalr.generic.canceled', entriesProcessed: 0, linesProcessed: 0 },
    canceled: NO_MESSAGE
  },
  data_import: {
    progress: { recordsProcessed: 9, totalRecords: 9 },
    ending: { stageKey: 'signalr.dataImport.canceled', context: {} },
    canceled: english('signalr.dataImport.canceled')
  },
  database_reset: staged('signalr.dbReset.cleanup', 'signalr.dbReset.canceled'),
  // A sign-in waits on a person, so it keeps the sentence that says so while it is being canceled.
  prefill_login: {
    row: { serviceId: 'Steam' },
    canceling: english('prefill.auth.waitingForSignIn', {
      service: english('prefill.persistent.services.steam')
    })
  },
  download_history_upgrade: {},
  unmapped_file_removal: { row: { target: 'steam' } },
  cache_file_count: { row: { target: 'steam' } }
};

const CANCELABLE = modules.NOTIFICATION_REGISTRY.filter((entry) => entry.cancelKind === 'serverOp');
// The two maps the page's schedules have a card for but no row.
const NOT_ON_THE_PAGE = ['battleNetMapping', 'riotMapping'];
const SCHEDULES = [
  ...new Set(Object.values(modules.SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY))
].filter((key) => !NOT_ON_THE_PAGE.includes(key));

/** One run in one browser tab: what the server sends and what the card then says. */
class Tab {
  constructor(entry, { keepSuccessVisible = false } = {}) {
    this.entry = entry;
    this.job = JOBS[entry.type];
    this.id = `run-${nextRunRevision()}`;
    this.options = { keepSuccessVisible, localCards: [], sessionId: null };
    this.requestSeq = 0;
    this.state = modules.createRunStoreState();
    this.drawn = [];
    [this.operationType] = Object.entries(modules.OPERATION_WIRE_TYPE_TO_NOTIFICATION_TYPE).find(
      ([, type]) => type === entry.type
    );
  }

  #draw() {
    const [card] = modules.deriveNotifications(this.state, []);
    this.drawn.push(
      card && {
        status: card.status,
        message: card.message,
        line: card.detailMessage,
        // What a screen reader hears in place of the message.
        spoken: card.progressAriaValueText,
        color: getNotificationVariant(card),
        ended: modules.isTerminalNotificationStatus(this.state.entries.get(this.id).run.status)
      }
    );
  }

  #row(status, repairing) {
    return operationRunRow(this.id, {
      operationType: this.operationType,
      name: this.entry.type,
      status,
      repairing,
      message: ['canceling', 'canceled'].includes(status)
        ? `signalr.generic.${status}`
        : 'signalr.generic.starting',
      ...this.job.row
    });
  }

  #dispatch = (operationId, build, source) => {
    this.state = modules.applyDetail(this.state, operationId, build, source, {
      requestSeq: this.requestSeq
    });
  };

  /** The run shows its last progress text and detail line, then its X is pressed. */
  press() {
    this.state = modules.applyRun(this.state, this.#row('running'), {
      ...this.options,
      pushed: true
    }).next;
    const { progress, warning } = this.job;
    if (progress)
      modules.buildProgressHandler(
        this.entry,
        this.entry.progress,
        this.#dispatch
      )({ operationId: this.id, status: 'running', percentComplete: 99, ...progress });
    this.#dispatch(
      this.id,
      () => ({
        progressAriaValueText: LAST_LINE,
        ...(warning ? {} : { detailMessage: LAST_LINE })
      }),
      'event'
    );
    [{ message: this.progressText }] = modules.deriveNotifications(this.state, []);
    this.state = modules.setRunCancel(this.state, this.id, {
      cancelRequested: true,
      cancelSent: true
    });
    this.#draw();
    return this;
  }

  row(status, repairing = false) {
    this.state = modules.applyRun(this.state, this.#row(status, repairing), {
      ...this.options,
      pushed: true
    }).next;
    this.#draw();
    return this;
  }

  /** The run list a reconnect or a reload reads, holding this run as `status`. */
  snapshot(status, repairing = false) {
    this.requestSeq += 1;
    this.state = modules.applySnapshot(
      this.state,
      { revision: nextRunRevision(), runs: [this.#row(status, repairing)] },
      { ...this.options, requestSeq: this.requestSeq, issuedSeq: this.requestSeq }
    ).next;
    this.#draw();
    return this;
  }

  reconnect() {
    this.state = modules.nextGeneration(this.state);
    return this;
  }

  /** A reloaded page starts with an empty store. */
  reload() {
    this.state = modules.createRunStoreState();
    return this;
  }

  message() {
    if (!this.job.ending) return this;
    modules.buildCompleteHandler(
      this.entry,
      this.entry.complete,
      this.#dispatch
    )({
      operationId: this.id,
      success: false,
      canceled: true,
      status: 'canceled',
      error: null,
      ...this.job.ending
    });
    this.#draw();
    return this;
  }
}

/** What is wrong with the states a tab drew after its X was pressed; empty when the card read right. */
const faults = (tab, { last, repaired = false, warned = true }) => {
  const { job, entry, progressText } = tab;
  const wrong = [];
  const removal = modules.REMOVAL_TYPES.includes(entry.type);
  const order = tab.drawn.map((card) => card?.status).filter((s, i, all) => s !== all[i - 1]);
  const expected =
    repaired && removal ? ['canceling', 'repairing', 'canceled'] : ['canceling', 'canceled'];
  if (order.join() !== expected.join()) wrong.push(`states ${order.join(' > ')}`);
  for (const card of tab.drawn.filter(Boolean)) {
    const texts = {
      canceling: card.ended ? [CANCELING] : [job.canceling ?? CANCELING],
      repairing: [REPAIRING],
      canceled: [NO_MESSAGE, job.canceled]
    }[card.status];
    const colors = { canceling: 'info', repairing: 'repairing', canceled: 'neutral' };
    const at = `[${card.status}]`;
    if (!texts?.includes(card.message)) wrong.push(`${at} reads "${card.message}"`);
    if (card.message === progressText && card.message !== job.canceling)
      wrong.push(`${at} shows its last progress text`);
    if (card.color !== colors[card.status]) wrong.push(`${at} is drawn ${card.color}`);
    if ([card.line, card.spoken].includes(LAST_LINE)) wrong.push(`${at} keeps "${LAST_LINE}"`);
    if (job.warning && warned && card.line !== job.warning)
      wrong.push(`${at} lost "${job.warning}"`);
  }
  if (tab.drawn.at(-1)?.message !== last) wrong.push(`it ends on "${tab.drawn.at(-1)?.message}"`);
  return wrong.map((fault) => `${entry.type}: ${fault}`);
};

/** Plays one order of the server's rows and messages for every job, and fails with each wrong card. */
const everyJob = (play, { options, described = true, repaired, warned } = {}) => {
  const wrong = CANCELABLE.flatMap((entry) => {
    const tab = new Tab(entry, options);
    play(tab);
    const last = described && tab.job.canceled ? tab.job.canceled : NO_MESSAGE;
    return faults(tab, { last, repaired, warned });
  });
  assert.deepEqual(wrong, [], wrong.join('\n'));
};

test('every job with a cancel is played here, the 12 schedules among them', () => {
  assert.deepEqual(
    CANCELABLE.map((entry) => entry.type).sort(),
    Object.keys(JOBS).sort(),
    'a job with a cancel needs its last progress event and its ending message here'
  );
  for (const entry of CANCELABLE)
    assert.equal(
      Boolean(JOBS[entry.type].ending),
      Boolean(entry.complete),
      `${entry.type}: only a job with no completion handler has no ending message`
    );
  assert.equal(SCHEDULES.length, 12);
  const played = CANCELABLE.map(
    (entry) => modules.SCHEDULED_NOTIFICATION_TYPE_TO_SERVICE_KEY[entry.type]
  );
  assert.deepEqual(
    SCHEDULES.filter((key) => !played.includes(key)),
    []
  );
});

// The order every job but the scheduled prefill sends.
for (const keepSuccessVisible of [true, false])
  test(`the row that ends the run arrives first, Keep Notifications Visible ${keepSuccessVisible}`, () => {
    everyJob((tab) => tab.press().row('canceling').row('canceled').message(), {
      options: { keepSuccessVisible }
    });
  });

// The order a scheduled prefill sends.
test('the ending message arrives first', () => {
  everyJob((tab) => tab.press().row('canceling').message().row('canceled'));
});

test('a force stop ends the run with no canceling row', () => {
  everyJob((tab) => tab.press().row('canceled').message());
});

test('the run list is read again in the middle', () => {
  const play = (interrupt) => (tab) => {
    tab.press();
    interrupt(tab).snapshot('canceling').snapshot('canceled', true).snapshot('canceled').message();
  };
  const sameConnection = play((tab) => tab);
  const reconnected = play((tab) => tab.reconnect());
  const reloaded = play((tab) => tab.reload());
  everyJob(sameConnection, { repaired: true });
  // A new connection keeps only the details of a card, and a reload keeps nothing: its warning is
  // read back by detail recovery, which is not played here.
  everyJob(reconnected, { repaired: true, warned: false });
  everyJob(reloaded, { repaired: true, warned: false });
});

test('the ending message never comes', () => {
  everyJob((tab) => tab.press().row('canceling').row('canceled'), { described: false });
  everyJob((tab) => tab.press().row('canceled'), { described: false });
});

test('the ending message comes after the card began to leave', () => {
  everyJob((tab) => {
    tab.press().row('canceling').row('canceled');
    assert.equal(tab.state.entries.get(tab.id).leaving, true, tab.entry.type);
    tab.message();
  });
});

test('a cache repair runs between the two', () => {
  everyJob((tab) => tab.press().row('canceling').row('canceled', true).message().row('canceled'), {
    repaired: true
  });
  everyJob((tab) => tab.press().row('canceling').message().row('canceled', true).row('canceled'), {
    repaired: true
  });
  everyJob((tab) => tab.press().row('canceled', true).row('canceled').message(), {
    repaired: true
  });
});

test('a canceled maintenance job says it was canceled, in English and Chinese', async () => {
  const finished = { en: /complete|updated|cleaned up|warmed/i, zh: /完成|已更新|已清理|已预热/ };
  const canceled = { en: /canceled$/, zh: /已取消$/ };
  const maintenanceJobs = CANCELABLE.filter((entry) =>
    JOBS[entry.type].ending?.stageKey?.startsWith('signalr.scheduledRun.')
  );
  assert.equal(maintenanceJobs.length, 5);
  try {
    for (const language of ['en', 'zh']) {
      await appTranslator.changeLanguage(language);
      for (const entry of maintenanceJobs) {
        const { message } = new Tab(entry).press().row('canceled').message().drawn.at(-1);
        assert.match(message, canceled[language], entry.type);
        assert.doesNotMatch(message, finished[language], entry.type);
      }
    }
  } finally {
    await appTranslator.changeLanguage('en');
  }
});
