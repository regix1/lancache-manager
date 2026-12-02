import assert from 'node:assert/strict';
import test from 'node:test';
import {
  DESK,
  DESK_ADDRESS,
  DESK_ID,
  NOT_COUNTED,
  group,
  mountClients,
  rule
} from './clients-page.mjs';

/**
 * The Not counted tab's count is read from the same rule test as its list: a client is counted
 * there only for an all-traffic rule on one of its addresses. The prefill setting covers every
 * address at once, so it never adds a client to the count, and neither does a prefill rule stored
 * on the client's own address.
 */

const PREFILL_RULES = [rule('', 'hide', 'prefill'), rule(DESK_ADDRESS, 'hide', 'prefill')];

test('the Not counted count follows all-traffic rules, never the prefill setting', async () => {
  for (const { rules, count } of [
    { rules: PREFILL_RULES, count: 0 },
    { rules: [...PREFILL_RULES, rule(DESK_ADDRESS, 'exclude')], count: 1 }
  ]) {
    const page = mountClients({ groups: [group(DESK_ID, DESK, [DESK_ADDRESS])], rules });
    await page.settle();
    const option = page
      .notCountedFilter()
      .props.options.find((entry) => entry.value === NOT_COUNTED);
    const badge = option.label.props.children.find(
      (child) => child?.props?.className === 'badge-count'
    );
    assert.equal(badge.props.children, count, `the Not counted count for ${JSON.stringify(rules)}`);
  }
});
