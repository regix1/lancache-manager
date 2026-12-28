import assert from 'node:assert/strict';
import test from 'node:test';
import { mountPanel } from './prefill-panel.mjs';

/**
 * Pressing Start Session on the Prefill home page for the currently shown service must act even
 * while the connection box or the lost-start box is showing for that service. Pressing a different
 * service still only selects it through `onServiceStart`.
 */

const openHomePanel = async (signalRFields) => {
  const counts = { created: 0, retried: 0, started: [] };
  const page = await mountPanel({
    serviceId: 'steam',
    signalR: {
      session: null,
      isConnected: false,
      hubConnectFailed: false,
      startResultLost: false,
      createSession: async () => {
        counts.created += 1;
      },
      retryConnection: async () => {
        counts.retried += 1;
      },
      ...signalRFields
    }
  });
  page.panelProps.onPendingServiceHandled = () => {
    page.panelProps.pendingService = null;
  };
  page.panelProps.onServiceStart = (id) => {
    counts.started.push(id);
    page.panelProps.pendingService = id;
  };
  await page.settle();
  return { page, counts };
};

test('start session on the shown service retries when the connection or lost-start box is shown', async () => {
  const failures = [];

  for (const scenario of [
    {
      name: 'connection box only',
      signalR: { hubConnectFailed: true, startResultLost: false },
      expected: { created: 0, retried: 1 }
    },
    {
      name: 'lost-start box only',
      signalR: { hubConnectFailed: false, startResultLost: true },
      expected: { created: 1, retried: 0 }
    },
    {
      name: 'both boxes shown',
      signalR: { hubConnectFailed: true, startResultLost: true },
      expected: { created: 1, retried: 0 }
    },
    {
      name: 'no error box (control)',
      signalR: { hubConnectFailed: false, startResultLost: false },
      expected: { created: 1, retried: 0 }
    }
  ]) {
    const { page, counts } = await openHomePanel(scenario.signalR);
    try {
      page.propsOf('PrefillHomePage').onServiceStart('steam');
      await page.settle();
      if (
        counts.created !== scenario.expected.created ||
        counts.retried !== scenario.expected.retried
      ) {
        failures.push(
          `${scenario.name}: expected created=${scenario.expected.created} retried=${scenario.expected.retried}, got created=${counts.created} retried=${counts.retried}`
        );
      }
    } finally {
      page.unmount();
    }
  }

  // Another service card still goes to `onServiceStart` without starting or retrying Steam.
  const { page: otherPage, counts: otherCounts } = await openHomePanel({
    hubConnectFailed: true,
    startResultLost: true
  });
  try {
    otherPage.propsOf('PrefillHomePage').onServiceStart('epic');
    await otherPage.settle();
    if (
      otherCounts.created !== 0 ||
      otherCounts.retried !== 0 ||
      otherCounts.started.length !== 1 ||
      otherCounts.started[0] !== 'epic'
    ) {
      failures.push(
        `different service: expected onServiceStart(['epic']) with no create/retry, got started=${JSON.stringify(otherCounts.started)} created=${otherCounts.created} retried=${otherCounts.retried}`
      );
    }
  } finally {
    otherPage.unmount();
  }

  assert.deepEqual(failures, []);
});
