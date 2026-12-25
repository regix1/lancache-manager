import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { drawLogRemoval } from './removal-managers.mjs';

/**
 * The Log Removal card reads each datasource's service counts. A datasource whose counts could not
 * be read (a missing or stalled log directory, or a failed count) is answered with `countFailed`.
 * The card shows that row as a failure with a Retry, never as "0 entries" or "No services with log
 * entries", and does not tell the person that no service has log entries.
 */

const row = (datasource, countFailed, serviceCounts) => ({
  datasource,
  logsPath: `/logs/${datasource}`,
  logsWritable: !countFailed,
  enabled: true,
  countFailed,
  serviceCounts,
  unreadableLogs: []
});

test('a datasource whose log counts could not be read shows a failure, not an empty log', async () => {
  for (const rows of [
    [row('alpha', true, {})],
    [row('alpha', true, {}), row('beta', false, { steam: 3 })]
  ]) {
    const elements = elementsIn(await quietConsole(() => drawLogRemoval(rows)), () => undefined);
    const failed = elements.find(
      (el) => el.type?.name === 'DatasourceListItem' && el.props.name === 'alpha'
    );
    const label = `${rows.length} datasource(s), alpha unread`;
    assert.ok(failed, `${label}: the unread datasource is not listed`);
    assert.equal(
      failed.props.statusBadge,
      'management.logRemoval.labels.countUnavailable',
      `${label}: its badge reads ${failed.props.statusBadge}`
    );
    assert.ok(
      elements.some(
        (el) =>
          el.type?.name === 'ErrorBlock' &&
          el.props.title === 'management.logRemoval.errors.countFailedTitle' &&
          typeof el.props.onRetry === 'function'
      ),
      `${label}: no failure box with Retry is drawn for it`
    );
    assert.ok(
      !elements.some((el) => el.type?.name === 'EmptyState'),
      `${label}: the card says no service has log entries`
    );
  }
});
