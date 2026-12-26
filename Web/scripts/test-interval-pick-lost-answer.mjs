import assert from 'node:assert/strict';
import test from 'node:test';
import { isUnansweredError } from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import { bindLifted, liftHookCallback } from './transpile-module.mjs';

/**
 * Picking an interval for a job saves in more than one request. When one of them fails, or is stored
 * and its answer is lost, the job has to go on as it ran before or as the person just picked. It may
 * never fall back to its old interval, and it may never be left without any run at all.
 */

const intervalPick = liftHookCallback(
  'src/components/features/management/schedules/SchedulesSection.tsx',
  'useCallback',
  'ApiService.updateSchedule(key, intervalHours)'
);

const CUSTOM = { kind: 'daily', time: '02:00' };

const JOBS = {
  'a job with a custom schedule': {
    intervalHours: 24,
    customSchedule: CUSTOM,
    runOnStartup: false
  },
  'a job with only an interval': { intervalHours: 24, customSchedule: null, runOnStartup: false }
};

/** What starts the job: a custom schedule goes before the interval, and -1 means no interval. */
const timingOf = (job) => {
  if (job.customSchedule) return 'by its custom schedule';
  if (job.intervalHours > 0) return `every ${job.intervalHours} hours`;
  return job.runOnStartup ? 'at startup only' : 'never';
};

/** Picks `intervalHours` against a server whose request number `failing` fails. */
const pick = async ({ job, intervalHours, failing, stored, failure }) => {
  const server = { key: 'cacheReconciliation', ...job };
  let requests = 0;
  let notices = 0;
  const save = (change) => async () => {
    requests += 1;
    if (requests !== failing || stored) change();
    if (requests === failing) throw failure();
    return { status: 'saved' };
  };
  const handler = bindLifted(intervalPick, {
    schedulesRef: { current: [{ ...server }] },
    ApiService: {
      setScheduleCustomSchedule: (_key, schedule) =>
        save(() => (server.customSchedule = schedule))(),
      updateSchedule: (_key, hours) => save(() => (server.intervalHours = hours))(),
      setScheduleRunOnStartup: (_key, runOnStartup) =>
        save(() => (server.runOnStartup = runOnStartup))()
    },
    fetchSchedules: async () => undefined,
    isUnansweredError,
    notifyError: () => (notices += 1),
    t: (key) => key
  });
  await handler(server.key, intervalHours);
  return { timing: timingOf(server), requests, notices };
};

test('an interval pick whose request fails leaves the job on its old or its new timing', async () => {
  const wrong = new Set();
  let failuresTried = 0;
  for (const [name, job] of Object.entries(JOBS)) {
    for (const intervalHours of [12, -1]) {
      const picked = await pick({ job, intervalHours });
      const wanted = intervalHours === -1 ? 'at startup only' : `every ${intervalHours} hours`;
      assert.equal(picked.timing, wanted, `${name}: the pick itself was not saved`);
      assert.equal(picked.notices, 0);

      for (let failing = 1; failing <= picked.requests; failing += 1) {
        for (const stored of [true, false]) {
          for (const [lost, failure] of Object.entries(LOST_ANSWERS)) {
            const { timing, notices } = await pick({
              job,
              intervalHours,
              failing,
              stored,
              failure
            });
            failuresTried += 1;
            const steps =
              `${name}, picked ${wanted}, request ${failing} of ${picked.requests} was ` +
              `${stored ? 'stored but' : 'not stored and'} ${lost}`;
            assert.equal(notices, 1, `${steps}: the person is told once`);
            if (timing !== timingOf(job) && timing !== wanted) {
              wrong.add(`${steps}: it ran ${timingOf(job)} and now runs ${timing}`);
            }
          }
        }
      }
    }
  }

  assert.ok(failuresTried > 0);
  assert.deepEqual([...wrong], []);
});
