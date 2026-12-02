import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import { normalizePath, repository, sourceFiles, tokens } from './source-contracts.mjs';

/**
 * The sign-in button names the login a person signs in with, from the `oidcDisplayName` the server
 * sends. A display name is never wrapped in a fallback (`name || 'other text'`, `name ?? ''`): it is
 * checked where it enters the app, and the label is picked from what that check found. Every read of
 * the field in the shipped app is checked, wherever it is.
 */

const FIELD = 'oidcDisplayName';
const FALLBACKS = new Set(['||', '??']);

test('no read of the sign-in display name falls back to other text', () => {
  const reads = [];
  const wrong = [];
  for (const { file, text } of sourceFiles()) {
    if (!/\.tsx?$/.test(file) || !text.includes(FIELD)) continue;
    const shown = normalizePath(path.relative(repository, file));
    const words = tokens(text, shown);
    words.forEach((word, index) => {
      if (word.text !== FIELD) return;
      reads.push(`${shown}:${word.line}`);
      const next = words[index + 1];
      if (next && FALLBACKS.has(next.text)) {
        const line = text.split('\n')[word.line - 1].trim();
        wrong.push(`${shown}:${word.line}: ${line}`);
      }
    });
  }
  assert.ok(reads.length > 0, `no read of ${FIELD} was found, so this check reads nothing`);
  assert.deepEqual(
    wrong,
    [],
    `the sign-in display name falls back to other text where it is read:\n${wrong.join('\n')}`
  );
});
