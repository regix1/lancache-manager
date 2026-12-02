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
 * Prefill traffic is one setting for every address, shown on the list's pinned Prefill traffic
 * row, so a client's row speaks only for its all-traffic rule. The pinned row reads the one
 * setting: Count with no prefill rule stored, else that rule's mode. A client with no all-traffic
 * rule shows no word and is not under Not counted, whatever the prefill setting is, also when a
 * prefill rule is stored on the client's own address. The shipped
 * page is drawn on the shared Clients renderer.
 */

const PREFILL_TRAFFIC = 'management.sections.clients.list.prefillTraffic';

/**
 * The list drawn for one nickname with `rules` saved: the pinned Prefill traffic row's value, the
 * nickname row's word, and whether the Not counted filter lists the nickname.
 */
const listFor = async (rules) => {
  const page = mountClients({ groups: [group(DESK_ID, DESK, [DESK_ADDRESS])], rules });
  await page.settle();
  const prefill = page
    .of(page.stubFor('ListRow'))
    .find((entry) => entry.props.title === PREFILL_TRAFFIC).props.trailing;
  const word = page.groupRow(DESK_ID).trailing;
  page.notCountedFilter().props.onChange(NOT_COUNTED);
  await page.settle();
  return { prefill, word, notCounted: page.groupRows(DESK_ID).length > 0 };
};

test('the Clients list words describe the one prefill setting and each client only by its all-traffic rule', async () => {
  const cases = [
    {
      rules: [],
      shown: {
        prefill: 'management.sections.clients.modeCount',
        word: undefined,
        notCounted: false
      }
    },
    {
      rules: [rule('', 'hide', 'prefill'), rule(DESK_ADDRESS, 'hide', 'prefill')],
      shown: { prefill: 'management.sections.clients.modeHide', word: undefined, notCounted: false }
    },
    {
      rules: [
        rule('', 'exclude', 'prefill'),
        rule(DESK_ADDRESS, 'exclude', 'prefill'),
        rule(DESK_ADDRESS, 'hide')
      ],
      shown: {
        prefill: 'management.sections.clients.modeExclude',
        word: 'management.sections.clients.modeHide',
        notCounted: true
      }
    }
  ];
  for (const { rules, shown } of cases) {
    assert.deepEqual(await listFor(rules), shown, `the list for ${JSON.stringify(rules)}`);
  }
});
