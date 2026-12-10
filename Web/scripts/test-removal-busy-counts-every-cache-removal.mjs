import assert from 'node:assert/strict';
import test from 'node:test';
import { readApi, wireOf } from './live-refetch-harness.mjs';
import { bindLifted, compileToUrl, liftHookCallback } from './transpile-module.mjs';

/**
 * While any removal that changes the cache runs, the page's removal-busy flag is true, so the corruption
 * Scan, Load and Refresh, the scan pickers, the scan history delete, the delete-mode switch and the log
 * removal Refresh are disabled, and the log controls name the removal that holds them. The removals that
 * change the cache are the ones the server lists in `IsCacheMutatingRemoval`, read here from its source so
 * a removal type added there is checked too.
 */

const CONFLICT_CHECKER = 'Core/Services/Operations/OperationConflictChecker.cs';

/** The wire names (`ToWireString`) of the operation types the server counts as cache-changing removals. */
const cacheChangingWireTypes = () => {
  const body = readApi(CONFLICT_CHECKER).match(
    /bool IsCacheMutatingRemoval\(OperationType type\)\s*=>([^;]+);/
  );
  assert.ok(body, `IsCacheMutatingRemoval is not in ${CONFLICT_CHECKER}`);
  return [...body[1].matchAll(/OperationType\.(\w+)/g)].map(([, member]) => wireOf(member));
};

test('every removal the server counts as changing the cache marks a removal running while it runs or cancels', async () => {
  const { OPERATION_WIRE_TYPE_TO_NOTIFICATION_TYPE, REMOVAL_TYPES } = await import(
    await compileToUrl('../src/contexts/notifications/constants.ts')
  );
  const removalRunning = liftHookCallback(
    'src/contexts/notifications/NotificationsContext.tsx',
    'useMemo',
    'REMOVAL_TYPES.includes'
  );
  const removalNamed = bindLifted(
    liftHookCallback(
      'src/components/features/management/log-processing/LogRemovalManager.tsx',
      'find',
      'REMOVAL_TYPES.includes'
    ),
    { REMOVAL_TYPES }
  );

  const wireTypes = cacheChangingWireTypes();
  assert.ok(wireTypes.length > 0, 'the server lists at least one cache-changing removal');
  const wrong = [];
  for (const wireType of wireTypes) {
    const type = OPERATION_WIRE_TYPE_TO_NOTIFICATION_TYPE[wireType];
    assert.ok(type, `${wireType} draws a run card`);
    for (const status of ['running', 'canceling']) {
      const runs = [{ id: `${wireType}-run`, type, status, details: {} }];
      if (!bindLifted(removalRunning, { runs, REMOVAL_TYPES })())
        wrong.push(`${wireType} ${status}: the cache page controls stay enabled`);
      if (runs.find(removalNamed) !== runs[0])
        wrong.push(`${wireType} ${status}: the log controls do not name the removal`);
    }
  }
  assert.deepEqual(wrong, [], 'a cache-changing removal is not counted as a running removal');
});
