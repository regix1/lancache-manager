import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { loadApi } from './transpile-module.mjs';
import { ACCOUNT_WRITES, openUsersPage } from './users-page.mjs';

const SAVE_DEADLINE_MS = 30000;

const schedule = {
  id: 'schedule-1',
  name: 'Evening',
  enabled: true,
  intervalHours: 24,
  customSchedule: null,
  preset: 'All',
  selectedAppIds: [],
  topCount: null,
  operatingSystems: ['Windows'],
  force: false,
  maxConcurrency: { mode: 'Auto' }
};

const customSchedule = { expression: '0 2 * * *', timeZoneId: 'UTC' };

const holdUntilAbort = (_url, options = {}) =>
  new Promise((_resolve, reject) => {
    options.signal?.addEventListener('abort', () => reject(options.signal.reason), { once: true });
  });

const checkUnansweredSave = async (name, timeouts, controllers, run, verifiesUnlock) => {
  timeouts.length = 0;
  controllers.length = 0;
  const saved = run().then(
    () => 'settled',
    (error) => error?.name ?? String(error)
  );
  await turns(3);
  for (const controller of controllers) {
    controller.abort(new DOMException('The operation timed out.', 'TimeoutError'));
  }
  await turns(4);
  const outcome = await Promise.race([saved, turns(8).then(() => 'still hanging')]);
  const issues = [];
  if (timeouts.length !== 1 || timeouts[0] !== SAVE_DEADLINE_MS) {
    issues.push(
      `${name}: expected AbortSignal.timeout(${SAVE_DEADLINE_MS}), got [${timeouts.join(', ')}]`
    );
  }
  if (outcome === 'still hanging') {
    issues.push(`${name}: unanswered save did not end when its deadline aborted`);
  } else if (!verifiesUnlock && outcome !== 'TimeoutError') {
    issues.push(`${name}: expected TimeoutError, got ${outcome}`);
  }
  if (verifiesUnlock && !verifiesUnlock()) {
    issues.push(`${name}: busy state remained set after timeout`);
  }
  return issues;
};

test('every custom schedule, event, prefill schedule, and account save has a 30 s deadline', async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const api = await loadApi('dialog-save-timeout');
  const shippedFetch = globalThis.fetch;
  const users = await openUsersPage();
  const failures = [];

  try {
    globalThis.fetch = holdUntilAbort;
    const cases = [
      {
        name: 'ApiService.setScheduleCustomSchedule',
        run: () => api.setScheduleCustomSchedule('cacheReconciliation', customSchedule)
      },
      {
        name: 'ApiService.setScheduledPrefillScheduleTiming',
        run: () => api.setScheduledPrefillScheduleTiming('Steam', schedule.id, 24, customSchedule)
      },
      {
        name: 'ApiService.createEvent',
        run: () => api.createEvent({ name: 'LAN', startTime: 1000, endTime: 2000, colorIndex: 1 })
      },
      {
        name: 'ApiService.updateEvent',
        run: () =>
          api.updateEvent(7, { name: 'LAN', startTime: 1000, endTime: 2000, colorIndex: 1 })
      },
      {
        name: 'ApiService.createScheduledPrefillSchedule',
        run: () => api.createScheduledPrefillSchedule('Steam', schedule)
      },
      {
        name: 'ApiService.updateScheduledPrefillSchedule',
        run: () => api.updateScheduledPrefillSchedule('Steam', schedule, schedule)
      },
      {
        name: 'useUserAccounts.saveAccount (create)',
        run: () => ACCOUNT_WRITES[1].save(users.page.drawOnce())
      },
      {
        name: 'useUserAccounts.saveAccount (edit)',
        run: () => ACCOUNT_WRITES[0].save(users.page.drawOnce())
      },
      {
        name: 'useUserAccounts.setAccountDisabled',
        run: async () => {
          ACCOUNT_WRITES[2].save(users.page.drawOnce());
          await turns(4);
        },
        verifiesUnlock: () => users.page.drawOnce().disablingAccountId === null
      }
    ];
    assert.ok(cases.length > 0, 'no save methods were checked');

    await quietConsole(async () => {
      for (const entry of cases) {
        failures.push(
          ...(await checkUnansweredSave(
            entry.name,
            timeouts,
            controllers,
            entry.run,
            entry.verifiesUnlock
          ))
        );
      }
    });
  } finally {
    users.page.unmount();
    globalThis.fetch = shippedFetch;
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});
