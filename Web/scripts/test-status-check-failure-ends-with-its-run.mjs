import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { errorAlertsIn, ofType } from './component-tree.mjs';
import { ApiError, isAbortError, isUnansweredError } from './failure-attempt.mjs';
import { refusal } from './status-check-cancel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Status Check shows the failure of the last check until another check runs. A check that another
 * browser or the schedule started reaches this page as a progress event or as a status read, and
 * either one takes the old failure away. While nothing new runs, the failure stays.
 *
 * A start that fails is followed by a status read. A check that begins or ends while that read is
 * out is newer than it, so the page asks again and never hides the check.
 */

const FOLDER = 'src/components/features/management/status-check';
const FAILED = 'signalr.statusCheck.failed';
const useTranslation = () => ({ t: (key) => key });
const getErrorMessage = (error) => error.message;

const idle = {
  lastResult: null,
  domainsSource: null,
  isRunning: false,
  operationId: null,
  resolverMode: 'auto'
};

const progressOf = (operationId) => ({
  operationId,
  currentService: null,
  completedDomains: 0,
  totalDomains: 10,
  percentComplete: 0
});

/** The section on its own hub; `shown()` reads the verdict card the way the person sees it. */
const openSection = async () => {
  const hub = eventHub();
  const server = { status: idle, reads: 0 };
  let page;
  const { draw, unmount } = mount(`${FOLDER}/StatusCheckSection.tsx`, 'StatusCheckSection', {
    useTranslation,
    useSignalR: () => hub,
    useMockMode: () => ({ mockMode: false }),
    useSelectionSet: () => ({ selected: new Set() }),
    useClientProbe: () => ({}),
    getCachedStatus: () => null,
    getCachedDomainGroups: () => null,
    RESOLVER_MODE_OPTIONS: [],
    ApiError,
    isAbortError,
    isUnansweredError,
    getErrorMessage,
    ApiService: {
      getStatusCheck: () => {
        server.reads += 1;
        return server.held ? page.held('status')() : Promise.resolve(server.status);
      },
      runStatusCheck: async () => {
        throw server.startFailure;
      },
      getCacheDomains: async () => ({ services: [], domainsSource: null })
    }
  });
  page = heldPage(() => draw({}), unmount);
  await page.settle();
  return {
    hub,
    server,
    unmount,
    push: async (name, event) => {
      hub.deliver(name, event);
      await page.settle();
    },
    read: () => reconnectHub(hub, page),
    start: async () => {
      ofType(page.drawOnce(), 'VerdictCard')[0].props.onRun();
      await page.settle();
    },
    answerStatus: async (status) => {
      server.held = false;
      await page.answer([...page.reads], status);
    },
    mode: () => ofType(page.drawOnce(), 'VerdictCard')[0].props.resolverControl.props.value,
    shown: () => {
      const [{ props }] = ofType(page.drawOnce(), 'VerdictCard');
      const card = mount(`${FOLDER}/VerdictCard.tsx`, 'VerdictCard', {
        useTranslation,
        getErrorMessage
      });
      const failures = errorAlertsIn(card.draw(props)).map((alert) => alert.props.children);
      card.unmount();
      return { running: props.isRunning, failures };
    }
  };
};

test('a failed Status Check leaves its text only until another check runs', async () => {
  const stale = [];
  for (const order of ordersOf(['progress event', 'status read'])) {
    const section = await openSection();
    await section.push('StatusCheckProgress', progressOf('run-a'));
    await section.push('StatusCheckComplete', {
      operationId: 'run-a',
      success: false,
      canceled: false,
      result: null,
      stageKey: FAILED,
      context: { errorDetail: 'boom' }
    });
    await section.push('StatusCheckProgress', progressOf('run-a'));
    await section.read();
    assert.deepEqual(
      section.shown(),
      { running: false, failures: [FAILED] },
      'the failure stays while no check runs'
    );

    section.server.status = { ...idle, isRunning: true, operationId: 'run-b' };
    for (const step of order) {
      if (step === 'progress event') await section.push('StatusCheckProgress', progressOf('run-b'));
      else await section.read();
      const { running, failures } = section.shown();
      assert.equal(running, true, `${step}: the new check is not shown as running`);
      if (failures.length > 0)
        stale.push(`${order.join(' then ')}, after the ${step}: ${failures.join()}`);
    }
    section.unmount();
  }
  assert.deepEqual(stale, [], `the old failure stands beside a new check:\n${stale.join('\n')}`);
});

test('twenty progress events of one check start no further status read', async () => {
  const section = await openSection();
  section.server.held = true;
  await section.read();
  const before = section.server.reads;
  for (let count = 0; count < 20; count += 1)
    await section.push('StatusCheckProgress', progressOf('run-a'));
  assert.equal(section.server.reads, before, 'an event sent a read');

  section.server.status = { ...idle, isRunning: true, operationId: 'run-a' };
  await section.answerStatus(idle);
  assert.equal(section.server.reads, before + 1, 'the older read is asked again once');
  assert.equal(section.shown().running, true);
  section.unmount();
});

test('the status read after a failed start does not hide a check that has begun since', async () => {
  const section = await openSection();
  section.server.startFailure = refusal();
  section.server.held = true;
  await section.start();
  await section.push('StatusCheckProgress', progressOf('run-b'));
  section.server.status = { ...idle, isRunning: true, operationId: 'run-b' };
  await section.answerStatus(idle);
  assert.deepEqual(section.shown(), { running: true, failures: [] });
  section.unmount();
});

test('a check that ends during the status read after an unanswered start keeps its own ending', async () => {
  const section = await openSection();
  section.server.startFailure = new DOMException('signal timed out', 'TimeoutError');
  section.server.held = true;
  await section.start();
  await section.push('StatusCheckProgress', progressOf('run-b'));
  await section.push('StatusCheckComplete', {
    operationId: 'run-b',
    success: true,
    canceled: false,
    result: null
  });
  await section.answerStatus({ ...idle, isRunning: true, operationId: 'run-b' });
  assert.deepEqual(section.shown(), { running: false, failures: [] });
  section.unmount();
});

test('the status read after a failed start keeps a mode that was announced meanwhile', async () => {
  const section = await openSection();
  section.server.startFailure = refusal();
  section.server.held = true;
  await section.start();
  await section.push('StatusCheckResolverModeChanged', { resolverMode: 'bridge' });
  section.server.status = { ...idle, resolverMode: 'bridge' };
  await section.answerStatus(idle);
  assert.equal(section.mode(), 'bridge');
  section.unmount();
});
