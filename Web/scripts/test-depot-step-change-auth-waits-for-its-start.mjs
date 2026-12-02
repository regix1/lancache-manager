import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { attributesOf, parseSource, repository, shippedProps } from './source-contracts.mjs';

/**
 * The depot step's "Change auth method" leaves the step. While this window's own crawl start is
 * out (Generate or Update pressed, its answer not back), leaving would let that start begin a crawl
 * the person walked away from, so the button is off for that time, like the other choices in the
 * step. A rebuild the status check found running elsewhere sets no chosen method and leaves it on.
 */

const FILE = 'Web/src/components/initialization/steps/DepotInitStep.tsx';

const changeAuthButton = () => {
  const sourceFile = parseSource(FILE, readFileSync(`${repository}${FILE}`, 'utf8'));
  const buttons = attributesOf(sourceFile, 'Button').filter(
    (attributes) => attributes.onClick === '{onBackToSteamAuth}'
  );
  assert.equal(buttons.length, 1, 'the step draws one "Change auth method" button');
  return buttons[0];
};

test('Change auth method is off while this window starts a crawl, and on otherwise', () => {
  const button = changeAuthButton();
  const disabledWhen = (initializing, selectedMethod) =>
    shippedProps(button, { initializing, selectedMethod, onBackToSteamAuth: () => undefined })
      .disabled === true;

  const broken = [];
  for (const method of ['generate', 'continue']) {
    if (!disabledWhen(true, method)) {
      broken.push(`clickable while the ${method} start is out`);
    }
  }
  if (disabledWhen(true, null)) broken.push('off while a rebuild found by the status check runs');
  if (disabledWhen(false, null)) broken.push('off with nothing running');
  assert.deepEqual(broken, [], `"Change auth method": ${broken.join('; ')}`);
});
