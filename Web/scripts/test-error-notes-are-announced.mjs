import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  attributeOf,
  collectNodes,
  elementOpening,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';

/**
 * Some failures are drawn as a line of error-colored text instead of the shared `Alert` box: a
 * field's own message, a row whose save failed, a lookup that found nothing, a Retry that started
 * nothing. A screen reader is told about such a line only when it carries a live role, so every
 * `<p>` drawn in the error text color is a `role="alert"` line.
 */

/**
 * A class list written as one literal holding the error text color. A list that picks the color
 * from a tone (`tone === 'error' ? ... : ...`) is a status line in any tone, not a failure line.
 */
const isErrorLine = (initializer) =>
  initializer !== undefined &&
  ts.isStringLiteral(initializer) &&
  initializer.text.split(/\s+/).includes('text-themed-error');

test('a line drawn in the error text color is read out', () => {
  const wrong = [];
  let checked = 0;
  for (const { file, text } of sourceFiles().filter(({ file }) => file.endsWith('.tsx'))) {
    const sourceFile = parseSource(file, text);
    const relative = normalizePath(path.relative(repository, file));
    const lines = collectNodes(
      sourceFile,
      (node) =>
        (ts.isJsxElement(node) || ts.isJsxSelfClosingElement(node)) &&
        elementOpening(node).tagName.getText(sourceFile) === 'p' &&
        isErrorLine(attributeOf(sourceFile, node, 'className')?.initializer)
    );
    for (const line of lines) {
      checked += 1;
      if (attributeOf(sourceFile, line, 'role')?.initializer?.getText(sourceFile) !== '"alert"')
        wrong.push(
          `${relative}:${sourceFile.getLineAndCharacterOfPosition(line.getStart(sourceFile)).line + 1}`
        );
    }
  }
  assert.ok(checked > 0, 'no line is drawn in the error text color, so the rule checked nothing');
  assert.deepEqual(wrong, [], `an error line a screen reader never hears: ${wrong.join(', ')}`);
});
