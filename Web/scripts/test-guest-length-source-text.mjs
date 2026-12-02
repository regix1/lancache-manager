import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { inert as stub } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { translator } from './transpile-module.mjs';

/**
 * The Guest access pane's Session length row says, in its help, where the length comes from: set on
 * this page, set in the config file, or the built-in default. The server's answer names the origin
 * in `source`, so the help shown must follow `source`: a length from the config file must not read
 * "Uses the built-in default" because the config file happens to name the same hours.
 *
 * The whole shipped pane runs here on a small hook store with a translator that reads the shipped
 * en.json, and the test reads the text drawn in the Session length row's help.
 */

const translate = translator('en');

const PaneSettingRow = stub('PaneSettingRow');

/** The text drawn in the Session length row's help when the server answers `guestDuration`. */
const sessionLengthHelp = (guestDuration) => {
  const Pane = guestPane(hookStore({ effects: false }).hooks, translate, { PaneSettingRow });
  const rows = [];
  const findRows = (node) => {
    if (Array.isArray(node)) {
      node.forEach(findRows);
      return;
    }
    if (!React.isValidElement(node)) return;
    if (
      node.type === PaneSettingRow &&
      node.props.label === translate('user.panes.prefs.sessionLength')
    )
      rows.push(node.props);
    Object.values(node.props).forEach(findRows);
  };
  findRows(Pane(guestProps(guestDuration)));
  assert.equal(rows.length, 1, 'the pane does not draw one Session length row');

  const texts = [];
  const collectText = (node) => {
    if (Array.isArray(node)) node.forEach(collectText);
    else if (typeof node === 'string') texts.push(node);
    else if (React.isValidElement(node)) Object.values(node.props).forEach(collectText);
  };
  collectText(rows[0].help);
  return texts.join(' ');
};

const ORIGINS = [
  {
    name: 'a length from the config file',
    answer: { durationHours: 12, source: 'config', canEdit: true, envVarValue: 12 },
    shows: /config file/i,
    neverShows: /built-in default|set on this page/i
  },
  {
    name: 'a length the config file sets to the built-in hours',
    answer: { durationHours: 6, source: 'config', canEdit: true, envVarValue: 6 },
    shows: /config file/i,
    neverShows: /built-in default|set on this page/i
  },
  {
    name: 'the built-in default',
    answer: { durationHours: 6, source: 'default', canEdit: true, envVarValue: 6 },
    shows: /built-in default/i,
    neverShows: /comes from the config file|set on this page/i
  },
  {
    name: 'a length set on this page',
    answer: { durationHours: 12, source: 'ui', canEdit: true, envVarValue: 6 },
    shows: /set on this page/i,
    neverShows: /built-in default|comes from the config file/i
  }
];

for (const origin of ORIGINS) {
  test(`the Session length help names where ${origin.name} comes from`, () => {
    const help = sessionLengthHelp(origin.answer);
    assert.doesNotMatch(help, /no en text for/, help);
    assert.match(
      help,
      origin.shows,
      `for ${origin.name} (source "${origin.answer.source}") the Session length help reads "${help}"`
    );
    assert.doesNotMatch(
      help,
      origin.neverShows,
      `for ${origin.name} (source "${origin.answer.source}") the Session length help reads "${help}"`
    );
  });
}
