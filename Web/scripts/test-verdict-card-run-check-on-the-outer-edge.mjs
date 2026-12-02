import assert from 'node:assert/strict';
import test from 'node:test';
import ts from 'typescript';
import { attributeOf, tagNameOf } from './source-contracts.mjs';
import { collectNodes, parseSource } from './transpile-module.mjs';

/**
 * While a status check sweep runs, the actions row shows a plain Cancel button and the filled Run
 * Check button. The filled button of a row sits on the outer edge, last in reading order, so Cancel
 * is drawn before it.
 */

const verdictCard = parseSource('src/components/features/management/status-check/VerdictCard.tsx');

/** The text of a JSX element's string attribute `name`, or undefined for any other node. */
const attributeText = (node, name) => {
  if (tagNameOf(node) === null) return undefined;
  const initializer = attributeOf(verdictCard, node, name)?.initializer;
  return initializer !== undefined && ts.isStringLiteral(initializer)
    ? initializer.text
    : undefined;
};

test('the filled Run Check button sits on the outer edge of the status check actions, after Cancel', () => {
  const actions = collectNodes(
    verdictCard,
    (node) => attributeText(node, 'className') === 'status-check-verdict-actions'
  );
  assert.ok(actions.length > 0, 'the card draws no status check actions row');

  // The empty card's row and the verdict row each end on their filled button.
  const wrong = actions.flatMap((row) => {
    const variants = collectNodes(row, (node) => tagNameOf(node) === 'Button').map((button) =>
      attributeText(button, 'variant')
    );
    const filledAt = variants.indexOf('filled');
    assert.ok(filledAt >= 0, 'an actions row draws no filled button, so this check reads nothing');
    const buttonsAfter = variants.length - filledAt - 1;
    const line = verdictCard.getLineAndCharacterOfPosition(row.getStart()).line + 1;
    return buttonsAfter === 0
      ? []
      : [
          `the row at line ${line} draws its filled Run Check button before ${buttonsAfter} other button(s), so it is not on the outer edge`
        ];
  });
  assert.deepEqual(wrong, [], wrong.join('; '));
});
