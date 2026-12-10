import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { ERROR_COLORS } from './component-tree.mjs';
import {
  FAILURE_NAME,
  attributeOf,
  collectNodes,
  elementOpening,
  failureSetters,
  isMarkup,
  namesReadIn,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  stateSetters
} from './source-contracts.mjs';

/**
 * A screen draws an attempt's failure in a `role="alert"` box, so a screen reader reads it out
 * when it appears, and the access wizard also moves keyboard focus to it and scrolls it into view.
 * The person retries and the retry fails with the same message. The box stays on screen through
 * the retry, so React keeps the same element with the same text: nothing is read out and focus
 * stays where it was, as if the retry had not failed. Each failure has to be a new alert: the box
 * (or the element it is drawn in, or one inside it) carries a `key` that changes with every
 * attempt, which the text itself does not, and an effect that moves focus to the box runs again
 * when that key changes.
 *
 * Checked for every `role="alert"` element of a component drawn from an attempt's failure: a state
 * named as an error, failure or refusal, a state the file writes on a failure path, or a value the
 * component builds under such a name. The shared `Alert` drawn in an error color announces itself,
 * so it counts as such a box too. An alert drawn from a prop (a form field's own message) or from
 * fixed text is left out.
 */

/** Is `node` the shared `Alert` drawn in an error color (`color="error"`, `color={'error'}`)? */
const isErrorAlert = (sourceFile, node) => {
  if (elementOpening(node).tagName.getText(sourceFile) !== 'Alert') return false;
  const color = attributeOf(sourceFile, node, 'color')?.initializer;
  const value = color && ts.isJsxExpression(color) ? color.expression : color;
  return value !== undefined && ts.isStringLiteral(value) && ERROR_COLORS.includes(value.text);
};

test('a repeat failure with the same text is announced again', () => {
  const components = sourceFiles()
    .filter(({ file }) => file.endsWith('.tsx'))
    .map(({ file, text }) => ({ file, sourceFile: parseSource(file, text) }));

  const wrong = [];
  let checked = 0;
  for (const { file, sourceFile } of components) {
    const relative = normalizePath(path.relative(repository, file));
    const lineOf = (node) =>
      sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile)).line + 1;
    const states = stateSetters(sourceFile);
    // Values the component declares itself (its parameters, the props, are not among them).
    const declared = new Set(
      collectNodes(
        sourceFile,
        (node) =>
          (ts.isVariableDeclaration(node) || ts.isBindingElement(node)) &&
          ts.isIdentifier(node.name) &&
          !ts.isParameter(
            ts.findAncestor(node, (a) => ts.isParameter(a) || ts.isVariableDeclaration(a))
          )
      ).map((node) => node.name.text)
    );
    const alerts = collectNodes(
      sourceFile,
      (node) =>
        (ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node)) &&
        (attributeOf(sourceFile, node, 'role')?.initializer?.getText(sourceFile) === '"alert"' ||
          isErrorAlert(sourceFile, node))
    );
    for (const alert of alerts) {
      // What the box reads out: the names its content reads, not its id or ref.
      const names = new Set(
        (ts.isJsxElement(alert) ? [...alert.children] : []).flatMap((child) => [
          ...namesReadIn(sourceFile, child)
        ])
      );
      const bySetter = new Set(failureSetters(sourceFile, names));
      const failures = [...names].filter(
        (name) =>
          (states.has(name) && bySetter.has(states.get(name))) ||
          (!states.has(name) && FAILURE_NAME.test(name) && declared.has(name))
      );
      if (!failures.length) continue;
      checked += 1;

      // The elements whose key decides whether the box is a new alert: the box, the elements it is
      // drawn inside up to the expression that draws it, and the elements inside it.
      const keyed = [alert, ...collectNodes(alert, isMarkup)];
      for (let parent = alert.parent; parent && !ts.isJsxExpression(parent); parent = parent.parent)
        if (isMarkup(parent)) keyed.push(parent);
      const keys = keyed
        .map((node) => attributeOf(sourceFile, node, 'key')?.initializer)
        .filter((initializer) => initializer !== undefined)
        .map((initializer) =>
          ts.isJsxExpression(initializer) ? initializer.expression : initializer
        )
        .filter(
          (expression) =>
            expression !== undefined &&
            !ts.isStringLiteral(expression) &&
            !ts.isNumericLiteral(expression) &&
            !ts.isNoSubstitutionTemplateLiteral(expression) &&
            !(ts.isIdentifier(expression) && failures.includes(expression.text))
        );
      if (!keys.length)
        wrong.push(
          `${relative}:${lineOf(alert)} draws ${failures.join(', ')} in an alert that stays the same element when the next attempt fails with the same text, so nothing is read out`
        );

      // An effect that moves focus to the box runs again with each new alert.
      const ref = attributeOf(sourceFile, alert, 'ref')?.initializer;
      const refName =
        ref && ts.isJsxExpression(ref) && ref.expression && ts.isIdentifier(ref.expression)
          ? ref.expression.text
          : null;
      if (refName === null) continue;
      const keyNames = new Set(keys.flatMap((key) => [...namesReadIn(sourceFile, key)]));
      for (const effect of collectNodes(
        sourceFile,
        (node) =>
          ts.isCallExpression(node) &&
          /\buse(Layout)?Effect$/.test(node.expression.getText(sourceFile)) &&
          node.arguments.length === 2 &&
          collectNodes(
            node.arguments[0],
            (inner) =>
              ts.isPropertyAccessExpression(inner) &&
              inner.name.text === 'focus' &&
              inner.expression.getText(sourceFile) === `${refName}.current`
          ).length > 0
      )) {
        const deps = effect.arguments[1];
        const reruns =
          ts.isArrayLiteralExpression(deps) &&
          deps.elements.some((element) =>
            [...namesReadIn(sourceFile, element)].some((name) => keyNames.has(name))
          );
        if (!reruns)
          wrong.push(
            `${relative}:${lineOf(effect)} moves focus to that alert only when ${deps.getText(sourceFile)} changes, so a repeat failure with the same text leaves focus where it was`
          );
      }
    }
  }
  assert.ok(checked > 0, 'no alert is drawn from a failure, so the rule checked nothing');
  assert.deepEqual(wrong, [], `a repeat failure is not announced: ${wrong.join('; ')}`);
});
