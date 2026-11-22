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
 * A prefill download is marked only at an address one of its runs was recorded under, so a
 * nickname's prefill rule on other addresses hides nothing, and its pane says the rule matches
 * nothing yet. The Clients list beside that pane has to agree: the row's word must not read as the
 * rule in force, and the Not counted filter must not list the client, while the same rule on an
 * address a run was recorded under keeps both.
 *
 * Runs are recorded under the cache host's alias in host mode and under the Docker gateway in
 * bridge mode, so both are checked. The shipped page is drawn on the shared Clients renderer.
 */

/**
 * The list drawn for one nickname holding `address` with a saved prefill-only Hide rule on it,
 * while prefill runs were recorded only under `runAddress`: the row's word, and whether the Not
 * counted filter lists the nickname.
 */
const listFor = async (address, runAddress) => {
  const page = mountClients({
    groups: [group(DESK_ID, DESK, [address])],
    rules: [rule(address, 'hide', 'prefill')],
    prefillRunAddresses: [runAddress]
  });
  await page.settle();
  const word = page.groupRow(DESK_ID).trailing;
  page.notCountedFilter().props.onChange(NOT_COUNTED);
  await page.settle();
  const notCounted = page.groupRows(DESK_ID).length > 0;
  return { word, notCounted };
};

test("a nickname's prefill rule on an address no run was recorded under is not listed as in force", async () => {
  const wrong = [];
  for (const { mode, runAddress } of MODES) {
    const inForce = await listFor(runAddress, runAddress);
    assert.ok(
      inForce.word !== undefined && inForce.notCounted,
      `${mode} mode: a prefill rule on the run's own address reads as in force and is not counted, ` +
        'or this check cannot see the list'
    );

    const shown = await listFor(DESK_ADDRESS, runAddress);
    if (shown.word === inForce.word)
      wrong.push(
        `${mode} mode: the row's word is "${shown.word}", the same as a rule a run's address makes ` +
          'take effect, while the pane says the rule matches nothing yet'
      );
    if (shown.notCounted)
      wrong.push(
        `${mode} mode: the Not counted filter lists ${DESK}, whose prefill rule hides nothing`
      );
  }
  assert.deepEqual(wrong, [], 'the Clients list agrees with the pane about a rule with no run');
});
