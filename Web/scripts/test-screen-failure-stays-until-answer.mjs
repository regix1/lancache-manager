import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import {
  collectNodes,
  dialogNames,
  failureClears,
  failureSetters,
  isMarkup,
  namesReadIn,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';

/**
 * A page, card or startup screen outside any dialog draws the failure of its last attempt, and the
 * person retries from the same screen (Sign in again, Test again, Retry, Start scan). That failure
 * stays on screen until the retry answers: clearing it at the click and drawing it again when the
 * retry fails too makes the screen jump, and a screen that swaps itself out for a spinner loses
 * what was typed into it. A failure state is one named as an error, failure or refusal, or one the
 * file writes on a failure path. For every failure state a component draws outside its dialogs
 * (dialogs have their own rule test), no async handler of the file may set it back to empty before
 * its first wait, and no effect that starts a request with `.then` may clear the failure that
 * request draws before it answers.
 */

test('every screen keeps its last failure shown until the retry answers', () => {
  // Every component, and the hooks, so a failure a dialog draws from a hook is left to that rule.
  const components = sourceFiles()
    .filter(({ file }) => file.endsWith('.tsx') || /^use[A-Z]\w*\.ts$/.test(path.basename(file)))
    .map(({ file, text }) => ({ file, sourceFile: parseSource(file, text) }));
  const inDialogs = dialogNames(components);

  const wrong = [];
  let checked = 0;
  for (const component of components) {
    const { file, sourceFile } = component;
    const dialog = inDialogs.get(component) ?? new Set();
    const names = new Set();
    for (const markup of collectNodes(
      sourceFile,
      (node) => isMarkup(node) && !ts.findAncestor(node.parent, isMarkup)
    ))
      for (const name of namesReadIn(sourceFile, markup)) if (!dialog.has(name)) names.add(name);
    const setters = failureSetters(sourceFile, names);
    checked += setters.length;
    if (!setters.length) continue;
    const relative = normalizePath(path.relative(repository, file));
    for (const clear of failureClears(sourceFile, setters)) {
      const { line } = sourceFile.getLineAndCharacterOfPosition(clear.getStart(sourceFile));
      wrong.push(
        `${relative}:${line + 1} hides the failure its screen shows (${clear.getText(sourceFile)}) at the click, before the retry answers`
      );
    }
  }
  assert.ok(checked > 0, 'no screen draws a failure state, so the rule checked nothing');
  assert.deepEqual(wrong, [], `a retry click removes the visible failure: ${wrong.join('; ')}`);
});
