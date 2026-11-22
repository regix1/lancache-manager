import assert from 'node:assert/strict';
import test from 'node:test';
import {
  DESK,
  DESK_ADDRESS,
  DESK_ID,
  MODES,
  NOT_COUNTED,
  group,
  mountClients,
  rule
} from './clients-page.mjs';

/**
 * The Not counted tab's count is read from the same rule test as its list, so a nickname whose
 * prefill rule sits on an address no run was recorded under is left out of both, and its row says
 * the rule has no runs yet.
 */

test('the Not counted count leaves out a prefill rule no run can match', async () => {
  const { runAddress } = MODES.find(({ mode }) => mode === 'host');
  for (const { address, count, word } of [
    { address: DESK_ADDRESS, count: 0, word: 'management.sections.clients.list.prefillNoRun' },
    {
      address: runAddress,
      count: 1,
      word: 'management.sections.clients.list.prefillOnlyRule {"mode":"management.sections.clients.modeHide"}'
    }
  ]) {
    const page = mountClients({
      groups: [group(DESK_ID, DESK, [address])],
      rules: [rule(address, 'hide', 'prefill')],
      prefillRunAddresses: [runAddress]
    });
    await page.settle();
    const option = page
      .notCountedFilter()
      .props.options.find((entry) => entry.value === NOT_COUNTED);
    const badge = option.label.props.children.find(
      (child) => child?.props?.className === 'badge-count'
    );
    assert.equal(badge.props.children, count, `${address}: the Not counted count`);
    assert.equal(page.groupRow(DESK_ID).trailing, word, `${address}: the row's word`);
  }
});
