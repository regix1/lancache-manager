import test from 'node:test';
import assert from 'node:assert/strict';
import ts from 'typescript';
import {
  assertClean,
  attributeOf,
  collectNodes,
  location,
  parseSource,
  sourceFiles,
  tagNameOf
} from './source-contracts.mjs';

/**
 * While a `<Button>` has `loading` set, `Button` lays its busy sign over the label and hides the
 * label, which still sizes the box. So a busy button keeps the label it has at rest: a label that
 * swaps to a longer busy word on the same flag is never seen, shows a lone spinner, and widens the
 * button under the pointer (the Cancel of a running prefill turning into "Canceling..."). Every
 * shipped `<Button>` that sets `loading` from an expression is read, and its label must not read
 * that same expression.
 */

const NON_SPACE = /\s+/g;

const busyButtons = () =>
  sourceFiles()
    .filter(({ file }) => file.endsWith('.tsx'))
    .flatMap(({ file, text }) => {
      const sourceFile = parseSource(file, text);
      return collectNodes(
        sourceFile,
        (node) =>
          tagNameOf(node) === 'Button' &&
          attributeOf(sourceFile, node, 'loading')?.initializer !== undefined &&
          ts.isJsxExpression(attributeOf(sourceFile, node, 'loading').initializer)
      ).map((button) => ({ sourceFile, button }));
    });

test('a busy Button keeps the label it has at rest', () => {
  const buttons = busyButtons();
  assert.ok(buttons.length > 0, 'no shipped <Button> sets loading from an expression');
  const swapped = [];
  for (const { sourceFile, button } of buttons) {
    if (!ts.isJsxElement(button)) continue;
    const flag = attributeOf(sourceFile, button, 'loading').initializer.expression;
    const flagText = flag.getText(sourceFile).replace(NON_SPACE, '');
    const readsFlag = button.children.some(
      (child) =>
        collectNodes(
          child,
          (node) =>
            ts.isExpression(node) &&
            !(ts.isJsxAttribute(node.parent) && node.parent.name === node) &&
            node.getText(sourceFile).replace(NON_SPACE, '') === flagText
        ).length > 0
    );
    if (readsFlag)
      swapped.push(
        `${location(sourceFile, button)}: the label changes with loading={${flag.getText(sourceFile)}}, so the busy button hides a different word than it shows at rest and changes its width`
      );
  }
  assertClean(swapped);
});
