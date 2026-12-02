import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, inert as stub } from './component-tree.mjs';
import { guestPane, guestProps } from './guest-pane.mjs';
import { translator } from './transpile-module.mjs';

/**
 * On an install where nobody set a guest session length in the config file or an environment
 * variable, an admin picks a length on the Users page. The Session length help then says where
 * Reset goes. Reset clears the page's length, and with nothing configured the length goes back to
 * the built-in 6 hours, so the help must not say that Reset goes back to the length from the config
 * file.
 *
 * The whole shipped pane runs here on a small hook store with a translator that reads the shipped
 * locale file, and the test reads the text drawn in the Session length row's help.
 */

const PaneSettingRow = stub('PaneSettingRow');

/** The props of the Session length row the pane draws in `language` for `guestDuration`. */
const sessionLengthRowIn = (language, guestDuration) => {
  const translate = translator(language);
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
  assert.equal(rows.length, 1, `the ${language} pane does not draw one Session length row`);
  return rows[0];
};

/** The text drawn in the Session length row's help in `language` for `guestDuration`. */
const sessionLengthHelpIn = (language, guestDuration) => {
  const texts = [];
  const collectText = (node) => {
    if (Array.isArray(node)) node.forEach(collectText);
    else if (typeof node === 'string') texts.push(node);
    else if (React.isValidElement(node)) Object.values(node.props).forEach(collectText);
  };
  collectText(sessionLengthRowIn(language, guestDuration).help);
  return texts.join(' ');
};

/**
 * What today's server answers on an install with no configured length after an admin picked 12
 * hours on the page: the page's length, and the built-in 6 hours as the length under it.
 */
const SET_ON_THE_PAGE_WITH_NOTHING_CONFIGURED = {
  durationHours: 12,
  source: 'ui',
  canEdit: true,
  envVarValue: 6
};

const LANGUAGES = [
  {
    language: 'en',
    namesTheConfigFile: /config file/i,
    namesTheDefault: /default|built-in|\b6\b/i
  },
  {
    language: 'zh',
    namesTheConfigFile: /配置文件/,
    namesTheDefault: /默认|内置|6/
  }
];

for (const { language, namesTheConfigFile, namesTheDefault } of LANGUAGES) {
  test(`with no length configured, the ${language} Session length help does not say Reset returns to the config file length`, () => {
    const help = sessionLengthHelpIn(language, SET_ON_THE_PAGE_WITH_NOTHING_CONFIGURED);
    assert.doesNotMatch(help, /^no (en|zh) text for| no (en|zh) text for/, help);
    assert.ok(
      !namesTheConfigFile.test(help) || namesTheDefault.test(help),
      `with no length configured, a length set on this page shows the ${language} help "${help}", which says Reset goes back to the length from the config file, but Reset goes back to the built-in 6 hours`
    );
  });
}

test('the Session length row draws the length first and Reset after it', () => {
  const row = sessionLengthRowIn('en', SET_ON_THE_PAGE_WITH_NOTHING_CONFIGURED);
  const drawn = elementsIn(row.children);
  const reset = buttonLabeled(row.children, translator('en')('common.reset'));
  assert.ok(reset, 'a length set on this page draws no Reset beside it');
  const length = drawn.find((element) => element.type.name === 'EnhancedDropdown');
  assert.ok(length, 'the Session length row draws no length dropdown');
  assert.ok(
    drawn.indexOf(length) < drawn.indexOf(reset),
    'the Session length row draws Reset before the length it resets'
  );
});
