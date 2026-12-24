import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, mount, reconnectHub } from './component-hooks.mjs';
import { errorAlertsIn, ofType } from './component-tree.mjs';
import { ApiError, isAbortError, isTimeoutError } from './failure-attempt.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Status Check shows the failure of the last check until another check runs. A check that another
 * browser or the schedule started reaches this page as a progress event or as a status read, and
 * either one takes the old failure away. While nothing new runs, the failure stays.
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
  const server = { status: idle };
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
    isTimeoutError,
    getErrorMessage,
    ApiService: {
      getStatusCheck: async () => server.status,
      getCacheDomains: async () => ({ services: [], domainsSource: null })
    }
  });
  const page = heldPage(() => draw({}), unmount);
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
