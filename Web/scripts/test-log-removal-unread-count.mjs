import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn } from './component-tree.mjs';
import { heldTimers, logRemovalManagerOn } from './removal-managers.mjs';

/**
 * The Log Removal card reads each datasource's service counts. A datasource whose counts could not
 * be read (a missing or stalled log directory, or a failed count) is answered with `countFailed`.
 * The card shows that row as a failure with a Retry, never as "0 entries" or "No services with log
 * entries", and does not tell the person that no service has log entries.
 */

const drawCard = async (rows) => {
  const { hooks, draw, unmount } = hookStore();
  const Manager = logRemovalManagerOn(hooks, heldTimers(), {
    ApiService: { getServiceLogCountsByDatasource: async () => rows }
  });
  const render = () =>
    draw(() => Manager({ authMode: 'authenticated', mockMode: false, onError: () => undefined }));
  try {
    render();
    await turns(4);
    return elementsIn(render(), () => undefined);
  } finally {
    unmount();
  }
};

const row = (datasource, countFailed, serviceCounts) => ({
  datasource,
  logsPath: `/logs/${datasource}`,
  logsWritable: !countFailed,
  enabled: true,
  countFailed,
  serviceCounts
});

test('a datasource whose log counts could not be read shows a failure, not an empty log', async () => {
  for (const rows of [
    [row('alpha', true, {})],
    [row('alpha', true, {}), row('beta', false, { steam: 3 })]
  ]) {
    const elements = await quietConsole(() => drawCard(rows));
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
