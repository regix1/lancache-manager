import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  clearsBeforeFirstWait,
  collectNodes,
  namesReadIn,
  normalizePath,
  parseSource,
  repository,
  sourceFiles,
  stateSetters
} from './source-contracts.mjs';
import { localFunction } from './transpile-module.mjs';

/**
 * A pane whose settings save together draws its last save failure above its Save button through
 * `SaveBar`. When the person clicks Save again, that error stays on screen until the new save answers;
 * clearing it at the click and adding it back when the save fails again makes the pane jump on every
 * retried save. Checked for every component that draws a `SaveBar`: the handler its Save runs must not
 * set the state its failure is drawn from back to null before the handler first waits on the server.
 */

const textOf = (sourceFile, node) => node.getText(sourceFile);

/** The handlers the Save click runs: the file's own functions the `onSave` value calls. */
const saveHandlers = (sourceFile, onSave) => {
  const handlers = [];
  const visit = (node) => {
    if (ts.isArrowFunction(node) || ts.isFunctionExpression(node)) {
      for (const call of collectNodes(node, ts.isCallExpression)) {
        if (!ts.isIdentifier(call.expression)) continue;
        const declared = localFunction(sourceFile, call.expression.text);
        if (declared !== null) handlers.push({ name: call.expression.text, body: declared });
      }
      return;
    }
    if (ts.isIdentifier(node)) {
      const declared = localFunction(sourceFile, node.text);
      if (declared !== null) handlers.push({ name: node.text, body: declared });
    }
  };
  visit(onSave);
  return handlers;
};

const members = () =>
  sourceFiles().filter(
    ({ file, text }) =>
      file.endsWith('.tsx') && /<SaveBar\b/.test(text) && !file.endsWith('SaveBar.tsx')
  );

test('every Save bar keeps its last failure on screen until the new save answers', () => {
  const found = members();
  assert.ok(found.length > 0, 'no component draws a SaveBar, so the rule checked nothing');
  const wrong = [];
  for (const { file, text } of found) {
    const relative = normalizePath(path.relative(repository, file));
    const sourceFile = parseSource(file, text);
    const setters = stateSetters(sourceFile);
    const bars = collectNodes(
      sourceFile,
      (node) =>
        (ts.isJsxSelfClosingElement(node) || ts.isJsxOpeningElement(node)) &&
        textOf(sourceFile, node.tagName) === 'SaveBar'
    );
    for (const bar of bars) {
      const attribute = (name) =>
        bar.attributes.properties.find(
          (property) => ts.isJsxAttribute(property) && property.name.getText(sourceFile) === name
        )?.initializer?.expression;
      const failure = attribute('failure');
      const onSave = attribute('onSave');
      assert.ok(failure && onSave, `${relative}: a SaveBar without a failure or an onSave`);
      const failureSetters = [...namesReadIn(sourceFile, failure)]
        .filter((name) => setters.has(name))
        .map((name) => setters.get(name));
      for (const handler of saveHandlers(sourceFile, onSave)) {
        for (const clear of clearsBeforeFirstWait(sourceFile, handler.body, failureSetters)) {
          const { line } = sourceFile.getLineAndCharacterOfPosition(clear.getStart(sourceFile));
          wrong.push(
            `${relative}:${line + 1} ${handler.name} clears the shown save failure (${textOf(sourceFile, clear)}) at the click, before the save answers`
          );
        }
      }
    }
  }
  assert.deepEqual(wrong, [], `a Save click removes the visible save error: ${wrong.join('; ')}`);
});
