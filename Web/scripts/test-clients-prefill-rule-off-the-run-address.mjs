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
  rule,
  textOf
} from './clients-page.mjs';

/**
 * A prefill download is marked only at an address one of its runs was recorded under, so a prefill
 * rule acts only when the address it is on is a run address. A nickname may hold a run address and
 * another address, with its prefill rule only on the other one (a per-address pick of Count for
 * the run address and Hide for the other, or a ruled unnamed client added to the nickname later).
 * That rule hides nothing, so the Clients list has to say the rule has no runs yet, the Not counted
 * filter and its count must leave the nickname out, and the pane's Prefill traffic row has to say
 * no run came from the ruled address, as each does for a nickname holding no run address at all.
 *
 * Runs are recorded under the cache host's alias in host mode and under the Docker gateway in
 * bridge mode, so both are checked. The shipped page is drawn on the shared Clients renderer.
 */

const NOT_COUNTED_TITLE = `management.sections.clients.filters.${NOT_COUNTED}`;
const NO_RUN_WORD = 'management.sections.clients.list.prefillNoRun';
const NO_RUN_LINE = 'management.sections.clients.prefill.noRunAddress';

test("a nickname's prefill rule only on an address no run was recorded under is listed and shown as acting on nothing", async () => {
  const wrong = [];
  for (const { mode, runAddress } of MODES) {
    const page = mountClients({
      groups: [group(DESK_ID, DESK, [runAddress, DESK_ADDRESS])],
      rules: [rule(DESK_ADDRESS, 'hide', 'prefill')],
      prefillRunAddresses: [runAddress]
    });
    await page.settle();

    const word = page.groupRow(DESK_ID).trailing;
    if (word !== NO_RUN_WORD)
      wrong.push(
        `${mode} mode: the row's word is "${word}", not the no-runs-yet note, although the rule on ` +
          `${DESK_ADDRESS} hides nothing`
      );

    page.groupRow(DESK_ID).onSelect();
    await page.settle();
    const line = page.trafficRow('prefill').props.line;
    if (!line.startsWith(NO_RUN_LINE))
      wrong.push(
        `${mode} mode: the pane's Prefill traffic row reads "${line}", with no note that no run ` +
          `came from ${DESK_ADDRESS}`
      );

    const filters = page.notCountedFilter();
    const counted = textOf(
      filters.props.options.find((option) => option.value === NOT_COUNTED).label
    ).slice(NOT_COUNTED_TITLE.length);
    if (counted !== '0')
      wrong.push(`${mode} mode: the Not counted filter counts ${counted} clients, not 0`);
    filters.props.onChange(NOT_COUNTED);
    await page.settle();
    if (page.groupRows(DESK_ID).length > 0)
      wrong.push(
        `${mode} mode: the Not counted filter lists ${DESK}, whose prefill rule hides nothing`
      );
  }
  assert.deepEqual(
    wrong,
    [],
    'the Clients list and pane say when a prefill rule is on no run address'
  );
});
