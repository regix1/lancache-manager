import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';

import { assertOkOrGone } from './failure-attempt.mjs';
import { bindLifted, declaredValue, findSoleNode, parseSource } from './transpile-module.mjs';

const SERVICE_PATH = 'src/services/api.service.ts';
const SAVE_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');
const source = parseSource(SERVICE_PATH);

test('narrow writes send only their own scope and return the committed configuration', async () => {
  assert.ok(source.statements.length > 0);
  assert.equal(source.parseDiagnostics.length, 0);
  const apiService = findSoleNode(
    source,
    'ApiService',
    (node) => ts.isClassDeclaration(node) && node.name?.text === 'ApiService'
  );
  const saved = {
    version: 7,
    steam: {
      serviceId: 'Steam',
      schedules: [
        {
          id: '00000000-0000-4000-8000-000000000001',
          name: 'Evening',
          enabled: true,
          intervalHours: 24,
          customSchedule: null,
          preset: 'All',
          selectedAppIds: [],
          operatingSystems: ['Windows'],
          force: false,
          maxConcurrency: { mode: 'Auto' }
        }
      ]
    }
  };
  const schedule = saved.steam.schedules[0];
  const cases = [
    [
      'createScheduledPrefillSchedule',
      ['Steam', schedule],
      'services/Steam/schedules',
      'POST',
      schedule
    ],
    [
      'updateScheduledPrefillSchedule',
      ['Steam', schedule, schedule],
      'services/Steam/schedules/' + schedule.id,
      'PUT',
      { ...schedule, expected: schedule }
    ],
    [
      'setScheduledPrefillScheduleEnabled',
      ['Steam', schedule.id, false],
      'services/Steam/schedules/' + schedule.id + '/enabled',
      'PUT',
      { enabled: false }
    ],
    [
      'setScheduledPrefillScheduleTiming',
      ['Steam', schedule.id, 6, null, { intervalHours: 24, customSchedule: null }],
      'services/Steam/schedules/' + schedule.id + '/timing',
      'PUT',
      {
        intervalHours: 6,
        customSchedule: null,
        expected: { intervalHours: 24, customSchedule: null }
      }
    ],
    [
      'deleteScheduledPrefillSchedule',
      ['Steam', schedule.id],
      'services/Steam/schedules/' + schedule.id,
      'DELETE',
      undefined
    ],
    [
      'setScheduledPrefillSchedulesEnabled',
      [false],
      'schedules/enabled',
      'PUT',
      { enabled: false }
    ],
    [
      'setScheduledPrefillPersistence',
      ['fullPersistence'],
      'settings',
      'PUT',
      { mode: 'fullPersistence' }
    ]
  ];
  for (const [name, args, route, verb, body] of cases) {
    const method = apiService.members.find(
      (node) => ts.isMethodDeclaration(node) && node.name.getText(source) === name
    );
    assert.ok(method, name);
    const calls = [];
    const callable = bindLifted(
      '(' + method.getText(source).replace(/^static\s+async\s+\w+\(/, 'async function(') + ')',
      {
        API_BASE: '/api',
        SAVE_TIMEOUT_MS,
        assertOkOrGone,
        fetch: async (...args) => {
          calls.push(args);
          return Response.json(saved);
        }
      }
    );
    const result = await callable.call(
      {
        getFetchOptions: (value) => value,
        getJsonFetchOptions: (value, options) => ({ ...options, body: JSON.stringify(value) }),
        readRefusedSave: async () => null,
        handleResponse: async (response) => response.json()
      },
      ...args
    );
    if (name === 'updateScheduledPrefillSchedule' || name === 'setScheduledPrefillScheduleTiming') {
      assert.deepEqual(result, { status: 'saved', saved });
    } else if (name === 'deleteScheduledPrefillSchedule') {
      // A schedule that is gone already (404) counts as deleted, and that answer has no configuration.
      assert.equal(result, undefined);
    } else {
      assert.deepEqual(result, saved);
    }
    assert.equal(calls.length, 1);
    assert.equal(calls[0][0], '/api/system/schedules/scheduledPrefill/' + route);
    assert.equal(calls[0][1].method, verb);
    assert.deepEqual(
      calls[0][1].body === undefined ? undefined : JSON.parse(calls[0][1].body),
      body
    );
  }
});

test('immediate runs send the saved schedule identity to the server-owned run contract', async () => {
  const apiService = findSoleNode(
    source,
    'ApiService',
    (node) => ts.isClassDeclaration(node) && node.name?.text === 'ApiService'
  );
  const method = apiService.members.find(
    (node) =>
      ts.isMethodDeclaration(node) && node.name.getText(source) === 'runScheduledPrefillService'
  );
  assert.ok(method, 'runScheduledPrefillService');
  const calls = [];
  const callable = bindLifted(
    '(' +
      method
        .getText(source)
        .replace(/^static\s+async\s+runScheduledPrefillService\(/, 'async function(') +
      ')',
    {
      API_BASE: '/api',
      fetch: async (...args) => {
        calls.push(args);
        return { status: calls.length === 1 ? 202 : 409 };
      }
    }
  );
  const target = {
    getFetchOptions: (value) => value,
    handleResponse: async (value) => value
  };

  assert.deepEqual(await callable.call(target, 'Steam', 'schedule-a'), {
    alreadyRunning: false
  });
  assert.deepEqual(await callable.call(target, 'Steam', 'schedule-a'), {
    alreadyRunning: true
  });
  assert.equal(calls.length, 2);
  for (const [url, options] of calls) {
    assert.equal(
      url,
      '/api/system/schedules/scheduledPrefill/services/Steam/schedules/schedule-a/run'
    );
    assert.deepEqual(options, { method: 'POST' });
  }
});

test('refused record and timing saves return stale with the newer value', async () => {
  const apiService = findSoleNode(
    source,
    'ApiService',
    (node) => ts.isClassDeclaration(node) && node.name?.text === 'ApiService'
  );
  const schedule = {
    id: '00000000-0000-4000-8000-000000000001',
    name: 'Evening',
    enabled: true,
    intervalHours: 24,
    customSchedule: null,
    preset: 'All',
    selectedAppIds: [],
    operatingSystems: ['Windows'],
    force: false,
    maxConcurrency: { mode: 'Auto' }
  };
  const newerRecord = { ...schedule, name: 'Weekend', intervalHours: 6 };
  const newerTiming = { intervalHours: 6, customSchedule: null };
  for (const [name, args, current] of [
    ['updateScheduledPrefillSchedule', ['Steam', schedule, schedule], newerRecord],
    [
      'setScheduledPrefillScheduleTiming',
      ['Steam', schedule.id, 12, null, { intervalHours: 24, customSchedule: null }],
      newerTiming
    ]
  ]) {
    const method = apiService.members.find(
      (node) => ts.isMethodDeclaration(node) && node.name.getText(source) === name
    );
    assert.ok(method, name);
    const callable = bindLifted(
      '(' + method.getText(source).replace(/^static\s+async\s+\w+\(/, 'async function(') + ')',
      {
        API_BASE: '/api',
        SAVE_TIMEOUT_MS,
        fetch: async () => ({ status: 409 })
      }
    );
    const result = await callable.call(
      {
        getJsonFetchOptions: (value, options) => ({ ...options, body: JSON.stringify(value) }),
        readRefusedSave: async () => current,
        handleResponse: async () => assert.fail('handleResponse must not run on a stale refusal')
      },
      ...args
    );
    assert.deepEqual(result, { status: 'stale', current });
  }
});
