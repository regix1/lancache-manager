import assert from 'node:assert/strict';
import test from 'node:test';
import { compileToUrl } from './transpile-module.mjs';

const moduleUrl = (source) =>
  `data:text/javascript;base64,${Buffer.from(source).toString('base64')}`;

// Only the custom range reads the clock, and none of these cases is a custom range.
const { pruneMissingEventIds } = await import(
  await compileToUrl('../src/contexts/TimeFilterContext.utils.ts', {
    '@utils/timezone': moduleUrl(
      `export const getDayBoundsInTimezone = () => ({ end: new Date(0) });
       export const getEffectiveTimezone = () => 'UTC';`
    )
  })
);

const event = (overrides = {}) => ({
  id: 1,
  name: 'Event',
  startTimeUtc: '2026-08-03T00:00:00Z',
  endTimeUtc: '2026-08-03T01:00:00Z',
  startTimeLocal: '2026-08-03T00:00:00',
  endTimeLocal: '2026-08-03T01:00:00',
  colorIndex: 1,
  createdAtUtc: '2026-08-03T00:00:00Z',
  ...overrides
});

test('every event gone removes every selected id', () => {
  const result = pruneMissingEventIds([1, 2], []);
  assert.deepEqual(result, []);
});

test('a partial removal keeps the survivors in their original order', () => {
  const input = [3, 2, 1];
  const result = pruneMissingEventIds(input, [event({ id: 1 }), event({ id: 3 })]);
  assert.deepEqual(result, [3, 1]);
  assert.notStrictEqual(result, input);
});

test('nothing removed returns the identical array reference', () => {
  const input = [2, 3];
  const result = pruneMissingEventIds(input, [event({ id: 2 }), event({ id: 3 })]);
  assert.strictEqual(result, input);
});

test('an empty selection is a no-op and returns the identical reference', () => {
  const input = [];
  const result = pruneMissingEventIds(input, [event({ id: 2 })]);
  assert.strictEqual(result, input);
});
