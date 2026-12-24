import assert from 'node:assert/strict';
import test from 'node:test';
import {
  MemoryStorage,
  appTranslator,
  loadNotificationModules,
  moduleUrl,
  operationRunRow
} from './transpile-module.mjs';

/**
 * Service removal ending cards and failed log removal cards must format the raw service key
 * (`xboxlive` -> `Xbox`) the same way their start and progress lines do, both on live completion
 * events and when rebuilt from server run rows. Refusal stage keys on service removal must keep
 * their refusal wording.
 */

const RAW = 'xboxlive';
const LABEL = 'Xbox';

const i18nUrl = moduleUrl(
  `import { appTranslator } from '${new URL('./transpile-module.mjs', import.meta.url).href}';
  export default {
    t: (key, options) => appTranslator.t(key, options),
    exists: (key, options) => appTranslator.exists(key, options)
  };`
);

globalThis.localStorage = new MemoryStorage();
globalThis.sessionStorage = new MemoryStorage();
const modules = await loadNotificationModules(i18nUrl);
const {
  NOTIFICATION_REGISTRY: notificationEntries,
  applyDetail,
  applyRun,
  buildCompleteHandler,
  createRunStoreState,
  deriveNotifications
} = modules;

const entryFor = (type) => {
  const found = notificationEntries.find((entry) => entry.type === type);
  assert.ok(found, `${type} missing from NOTIFICATION_REGISTRY`);
  return found;
};

const cardFromComplete = (type, operationType, event) => {
  const entry = entryFor(type);
  let state = createRunStoreState();
  state = applyRun(
    state,
    operationRunRow(event.operationId, {
      operationType,
      status: 'running',
      target: RAW
    }),
    { keepSuccessVisible: false, localCards: [], pushed: true, sessionId: null }
  ).next;
  const dispatchDetail = (operationId, build, source) => {
    state = applyDetail(state, operationId, build, source, { requestSeq: 0 });
  };
  buildCompleteHandler(entry, entry.complete, dispatchDetail)(event);
  return deriveNotifications(state, []).find((card) => card.id === event.operationId);
};

const cardFromRow = (operationId, overrides) => {
  let state = createRunStoreState();
  state = applyRun(state, operationRunRow(operationId, { retained: true, ...overrides }), {
    keepSuccessVisible: false,
    localCards: [],
    pushed: true,
    sessionId: null
  }).next;
  return deriveNotifications(state, []).find((card) => card.id === operationId);
};

const checkLabel = (issues, label, text, expected) => {
  if (typeof text !== 'string') {
    issues.push(`${label}: expected string message, got ${String(text)}`);
    return;
  }
  if (text !== expected) {
    issues.push(`${label}: got "${text}", expected "${expected}"`);
  }
};

test('failed log removals and ending service removals print the service label instead of the raw key', () => {
  const issues = [];
  const t = (key, values) => appTranslator.t(key, values);

  const serviceSuccess = cardFromComplete('service_removal', 'serviceRemoval', {
    operationId: 'sr-ok',
    success: true,
    serviceName: RAW,
    stageKey: 'signalr.serviceRemove.success',
    context: { name: RAW },
    filesDeleted: 2,
    bytesFreed: 1024,
    logEntriesRemoved: 3
  });
  checkLabel(
    issues,
    'service_removal complete (success)',
    serviceSuccess?.message,
    t('signalr.serviceRemove.success', { name: LABEL })
  );

  const serviceCanceled = cardFromComplete('service_removal', 'serviceRemoval', {
    operationId: 'sr-cancel',
    success: false,
    canceled: true,
    serviceName: RAW,
    stageKey: 'signalr.serviceRemove.canceled',
    context: { name: RAW }
  });
  checkLabel(
    issues,
    'service_removal complete (canceled)',
    serviceCanceled?.message,
    t('signalr.serviceRemove.canceled', { name: LABEL })
  );

  const serviceFailedDefault = cardFromComplete('service_removal', 'serviceRemoval', {
    operationId: 'sr-fail-default',
    success: false,
    status: 'failed',
    serviceName: RAW,
    stageKey: 'signalr.serviceRemove.error.default',
    context: { name: RAW, errorDetail: 'boom' }
  });
  checkLabel(
    issues,
    'service_removal complete (failed default)',
    serviceFailedDefault?.message,
    t('signalr.serviceRemove.error.default', { name: LABEL })
  );

  const serviceFailedGeneric = cardFromComplete('service_removal', 'serviceRemoval', {
    operationId: 'sr-fail-generic',
    success: false,
    status: 'failed',
    serviceName: RAW,
    stageKey: 'signalr.serviceRemove.failed.generic',
    context: { name: RAW }
  });
  checkLabel(
    issues,
    'service_removal complete (failed generic)',
    serviceFailedGeneric?.message,
    t('signalr.serviceRemove.failed.generic', { name: LABEL })
  );

  const serviceFailedErrorKey = cardFromComplete('service_removal', 'serviceRemoval', {
    operationId: 'sr-fail-err-key',
    success: false,
    status: 'failed',
    serviceName: RAW,
    stageKey: 'signalr.serviceRemove.error.default',
    error: 'signalr.serviceRemove.error.default',
    context: { name: RAW }
  });
  checkLabel(
    issues,
    'service_removal complete (error === stageKey)',
    serviceFailedErrorKey?.message,
    t('signalr.serviceRemove.error.default', { name: LABEL })
  );

  const serviceRefusal = cardFromComplete('service_removal', 'serviceRemoval', {
    operationId: 'sr-refuse',
    success: false,
    status: 'failed',
    serviceName: RAW,
    stageKey: 'signalr.serviceRemove.noLogNeedsCount',
    context: { name: RAW }
  });
  const refusalExpected = t('signalr.serviceRemove.noLogNeedsCount');
  if (serviceRefusal?.message !== refusalExpected) {
    issues.push(
      `service_removal complete (refusal): got "${serviceRefusal?.message}", expected "${refusalExpected}"`
    );
  }

  const logFailedStageKey = cardFromComplete('log_removal', 'logRemoval', {
    operationId: 'lr-fail-key',
    success: false,
    status: 'failed',
    stageKey: 'signalr.logRemoval.error.exitCode',
    context: { service: RAW, datasource: 'main', exitCode: 1 }
  });
  checkLabel(
    issues,
    'log_removal complete (failed stageKey)',
    logFailedStageKey?.message,
    t('signalr.logRemoval.error.exitCode', { service: LABEL, datasource: 'main', exitCode: 1 })
  );

  const logFailedErrorKey = cardFromComplete('log_removal', 'logRemoval', {
    operationId: 'lr-fail-err-key',
    success: false,
    status: 'failed',
    stageKey: 'signalr.logRemoval.error.exitCode',
    error: 'signalr.logRemoval.error.exitCode',
    context: { service: RAW, datasource: 'main', exitCode: 1 }
  });
  checkLabel(
    issues,
    'log_removal complete (error === stageKey)',
    logFailedErrorKey?.message,
    t('signalr.logRemoval.error.exitCode', { service: LABEL, datasource: 'main', exitCode: 1 })
  );

  const serviceRowFailed = cardFromRow('row-sr-fail', {
    operationType: 'serviceRemoval',
    status: 'failed',
    target: RAW,
    message: 'signalr.serviceRemove.error.default',
    error: 'signalr.serviceRemove.error.default',
    failureReason: {
      stageKey: 'signalr.serviceRemove.error.default',
      context: { name: RAW }
    }
  });
  checkLabel(
    issues,
    'runStore serviceRemoval failed message',
    serviceRowFailed?.message,
    t('signalr.serviceRemove.error.default', { name: LABEL })
  );
  checkLabel(
    issues,
    'runStore serviceRemoval failed error',
    serviceRowFailed?.error,
    t('signalr.serviceRemove.error.default', { name: LABEL })
  );

  const logRowFailed = cardFromRow('row-lr-fail', {
    operationType: 'logRemoval',
    status: 'failed',
    target: RAW,
    message: 'signalr.logRemoval.error.exitCode',
    error: 'signalr.logRemoval.error.exitCode',
    failureReason: {
      stageKey: 'signalr.logRemoval.error.exitCode',
      context: { service: RAW, datasource: 'main', exitCode: 1 }
    }
  });
  checkLabel(
    issues,
    'runStore logRemoval failed message',
    logRowFailed?.message,
    t('signalr.logRemoval.error.exitCode', { service: LABEL, datasource: 'main', exitCode: 1 })
  );
  checkLabel(
    issues,
    'runStore logRemoval failed error',
    logRowFailed?.error,
    t('signalr.logRemoval.error.exitCode', { service: LABEL, datasource: 'main', exitCode: 1 })
  );

  const serviceRepairFailed = cardFromRow('row-sr-repair', {
    operationType: 'serviceRemoval',
    status: 'completed',
    target: RAW,
    repairError: 'signalr.serviceRemove.error.default',
    repairFailureReason: {
      stageKey: 'signalr.serviceRemove.error.default',
      context: { name: RAW }
    }
  });
  checkLabel(
    issues,
    'runStore serviceRemoval repairFailed message',
    serviceRepairFailed?.message,
    t('common.notifications.repairFailed', {
      reason: t('signalr.serviceRemove.error.default', { name: LABEL })
    })
  );

  const logRepairFailed = cardFromRow('row-lr-repair', {
    operationType: 'logRemoval',
    status: 'completed',
    target: RAW,
    repairError: 'signalr.logRemoval.error.exitCode',
    repairFailureReason: {
      stageKey: 'signalr.logRemoval.error.exitCode',
      context: { service: RAW, datasource: 'main', exitCode: 1 }
    }
  });
  checkLabel(
    issues,
    'runStore logRemoval repairFailed message',
    logRepairFailed?.message,
    t('common.notifications.repairFailed', {
      reason: t('signalr.logRemoval.error.exitCode', {
        service: LABEL,
        datasource: 'main',
        exitCode: 1
      })
    })
  );

  assert.deepEqual(issues, []);
});
