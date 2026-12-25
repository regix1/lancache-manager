import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { flush, openPage } from './status-check-cancel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Status Check: the person cancels a running sweep, the cancel request times out without an
 * answer, and the sweep finishes while the connection is down so reconnect calls `loadAll` and
 * reads the finished result. Once `loadAll` applies that finished result, "The server did not
 * answer in time" must clear in every order of the timeout, reconnect, status read, and domain
 * list read.
 */

const finishedResult = {
  services: [{ service: 'steam', status: 'resolved', domains: [] }],
  summary: { resolvedServices: 1, partialServices: 0, unresolvedServices: 0, disabledServices: 0 },
  expectedCacheIps: [],
  completedAtUtc: '2026-12-23T12:00:00Z'
};

const finishedStatus = {
  lastResult: finishedResult,
  domainsSource: null,
  isRunning: false,
  operationId: null,
  resolverMode: 'auto'
};

const timeoutError = LOST_ANSWERS['the answer took too long'];

const validOrders = () => {
  const steps = ['timeout', 'reconnect', 'statusAnswers', 'domainsAnswers'];
  return ordersOf(steps).filter(
    (order) =>
      order.indexOf('reconnect') < order.indexOf('statusAnswers') &&
      order.indexOf('reconnect') < order.indexOf('domainsAnswers')
  );
};

test('a finished Status Check read after reconnect clears the cancel no-answer message in every order', async () => {
  const stale = [];
  for (const order of validOrders()) {
    const statusRead = deferred();
    const domainsRead = deferred();
    let reconnectRead = null;
    const { page, replies, handleCancel, loadAll } = openPage({
      getStatusCheck: () => statusRead.promise,
      getCacheDomains: () => domainsRead.promise
    });

    void handleCancel();
    await flush();

    for (const step of order) {
      if (step === 'timeout') {
        replies[0].reject(timeoutError());
      } else if (step === 'reconnect') {
        reconnectRead = loadAll();
      } else if (step === 'statusAnswers') {
        statusRead.resolve(finishedStatus);
      } else if (step === 'domainsAnswers') {
        domainsRead.resolve({ services: [], domainsSource: null });
      }
      await flush();
    }

    await reconnectRead;
    await flush();

    if (
      page.runError !== null ||
      page.isRunning !== false ||
      page.canceling !== false ||
      page.status?.lastResult !== finishedResult
    ) {
      stale.push(
        `${order.join(' -> ')}: runError=${page.runError?.stageKey ?? 'null'}, isRunning=${page.isRunning}, canceling=${page.canceling}, hasResult=${page.status?.lastResult === finishedResult}`
      );
    }
  }

  assert.deepEqual(
    stale,
    [],
    `finished Status Check kept stale state after cancel timed out:\n${stale.join('\n')}`
  );
});
