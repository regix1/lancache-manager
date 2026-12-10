import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { quietConsole } from './component-hooks.mjs';
import { epic, steam, xbox } from './sign-in-ending.mjs';
import {
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';

/**
 * A sign-in dialog whose attempt ended undecided shows "the sign-in attempt expired" and reads the status once more,
 * so a sign-in the server saved still shows. When that read fails as well while the live connection stays up, no push,
 * reconnect or click comes to read it again. The dialog must read the status again by itself, so once the server
 * answers again the failure does not stay on screen beside an account that is signed in. Every hook that ends an
 * attempt undecided is checked.
 */

const EXPIRED = 'errors.integration.attemptExpired';
// How long the person leaves the dialog open once the server answers again.
const LEFT_OPEN_MS = 5 * 60 * 1000;

/** Each hook file the rule covers, with the undecided ending whose reads all fail. */
const drivers = {
  'Web/src/hooks/useEpicMappingAuth.ts': [
    [
      'the final ending read, the status read on the ending push and the status read after the ending fail',
      (t) => epic(t, 'failed, status read fails', LEFT_OPEN_MS)
    ]
  ],
  'Web/src/hooks/useXboxMappingAuth.ts': [
    ['the read at the device code deadline fails', (t) => xbox(t, LEFT_OPEN_MS)]
  ],
  'Web/src/hooks/useSteamLoginFlow.ts': [
    [
      'every ending read and the access read one wait after the ending fail',
      (t) => steam(t, 'failed', LEFT_OPEN_MS)
    ]
  ]
};

/** Every hook that marks an attempt's ending undecided: the members of this rule. */
const undecidedEndings = () =>
  sourceFiles()
    .map(({ file, text }) => ({ shown: normalizePath(path.relative(repository, file)), text }))
    .filter(({ shown }) => shown.startsWith('Web/src/'))
    .filter(({ shown, text }) =>
      collectNodes(
        parseSource(shown, text),
        (node) =>
          ts.isBinaryExpression(node) &&
          node.operatorToken.kind === ts.SyntaxKind.EqualsToken &&
          ts.isPropertyAccessExpression(node.left) &&
          ts.isIdentifier(node.left.expression) &&
          node.left.expression.text === 'uncertainEndingRef' &&
          node.right.kind === ts.SyntaxKind.TrueKeyword
      ).some(Boolean)
    )
    .map(({ shown }) => shown);

test('a sign-in whose ending stayed undecided reads the status again after that read failed', async (t) => {
  const members = undecidedEndings();
  assert.ok(members.length > 0, 'no sign-in hook ends an attempt undecided');
  assert.deepEqual(
    members.filter((member) => !(member in drivers)),
    [],
    'a sign-in hook ends attempts undecided and has no case here'
  );
  const wrong = [];
  for (const member of members) {
    for (const [ending, run] of drivers[member]) {
      const { ended, after } = await quietConsole(() => run(t));
      t.mock.timers.reset();
      if (ended !== EXPIRED)
        wrong.push(`${member}, ${ending}: the undecided ending showed ${String(ended)}`);
      else if (after !== null)
        wrong.push(
          `${member}, ${ending}: the server answers again with the account signed in, but after ${LEFT_OPEN_MS / 60000} minutes with the connection up the dialog still shows "${after}"`
        );
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
