import assert from 'node:assert/strict';
import test from 'node:test';
import { DESK, DESK_ADDRESS, DESK_ID, group, mountClients } from './clients-page.mjs';

/**
 * Management > Clients on a desktop with nothing picked opens on its first client. While the
 * nickname list and the rule list are still being read, the page already draws its list rows, so
 * any row it marks selected in that time is one the user sees. That row must be the one still
 * selected once both lists have landed: a selection that jumps from one row to another as the page
 * loads is a visible change on load. A frame with no row selected is allowed.
 */

const LANDING_ORDERS = [
  ['nicknames', 'rules'],
  ['rules', 'nicknames']
];

// A client row by its row key, a settings row by the localization key of its title.
const selectedRows = (page) =>
  page
    .of(page.stubFor('ListRow'))
    .filter((entry) => entry.props.selected === true)
    .map((entry) => entry.key ?? entry.props.title);

for (const order of LANDING_ORDERS) {
  test(`the row selected while the lists load stays selected once they land (${order.join(' then ')})`, async () => {
    const page = mountClients({ holdReads: true, groups: [] });
    page.nicknames.loading = true;
    await page.settle();
    const frames = [{ step: 'loading', selected: selectedRows(page) }];

    const land = {
      nicknames: () => {
        page.nicknames.groups = [group(DESK_ID, DESK, [DESK_ADDRESS])];
        page.nicknames.loading = false;
      },
      rules: () => {
        page.server.holdReads = false;
        for (const read of page.server.reads.splice(0)) read.succeed([]);
      }
    };
    for (const step of order) {
      land[step]();
      await page.settle();
      frames.push({ step: `${step} landed`, selected: selectedRows(page) });
    }

    const settled = frames[frames.length - 1].selected;
    assert.deepEqual(settled, [`group:${DESK_ID}`], 'the page opens on its first client');
    for (const frame of frames) {
      assert.ok(
        frame.selected.every((row) => settled.includes(row)),
        `while the lists load (${frame.step}) the page draws ${frame.selected.join(', ')} selected, ` +
          `then the selection moves to ${settled.join(', ')} once they land`
      );
    }
  });
}
