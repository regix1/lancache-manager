import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import {
  dialogNames,
  failureClears,
  failureSetters,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';

/**
 * A dialog draws the failure of its last attempt inside itself, and a retry runs from a button in
 * the same dialog. That failure stays on screen until the retry answers: clearing it at the click and
 * drawing it again when the retry fails too makes the dialog shrink and grow back. A dialog is any
 * element drawn with an `opened` prop; a component drawn inside one (a setup step inside the setup
 * gate) is dialog content too, and so is a value it draws from a hook of the app (a key test
 * result the hook keeps). A failure state is one named as an error, failure or refusal, or one
 * the file writes on a failure path (a `{ failed: true }` outcome, a `countFailed` flag). For every
 * failure state such a dialog draws, no async handler of the file may set it back to empty before
 * its first wait, and no effect that starts a request with `.then` may clear the failure that
 * request draws before it answers.
 */

test('every dialog keeps its last failure on screen until the retry answers', () => {
  // Every component, and every hook a dialog may draw a failure from.
  const components = sourceFiles()
    .filter(({ file }) => file.endsWith('.tsx') || /^use[A-Z]\w*\.ts$/.test(path.basename(file)))
    .map(({ file, text }) => ({ file, sourceFile: parseSource(file, text) }));

  const wrong = [];
  let checked = 0;
  for (const [{ file, sourceFile }, names] of dialogNames(components)) {
    const relative = normalizePath(path.relative(repository, file));
    const setters = failureSetters(sourceFile, names);
    checked += setters.length;
    if (!setters.length) continue;
    for (const clear of failureClears(sourceFile, setters)) {
      const { line } = sourceFile.getLineAndCharacterOfPosition(clear.getStart(sourceFile));
      wrong.push(
        `${relative}:${line + 1} clears the failure its dialog shows (${clear.getText(sourceFile)}) at the click, before the retry answers`
      );
    }
  }
  assert.ok(checked > 0, 'no dialog draws a failure state, so the rule checked nothing');
  assert.deepEqual(wrong, [], `a retry click removes the visible failure: ${wrong.join('; ')}`);
});
