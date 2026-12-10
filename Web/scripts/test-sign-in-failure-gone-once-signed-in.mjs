import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { quietConsole } from './component-hooks.mjs';
import { epic, steam, xbox } from './sign-in-ending.mjs';
import {
  collectNodes,
  isTranslationCall,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';

/**
 * A sign-in dialog whose last ending read decided nothing (the read failed, or the server still named the attempt at
 * its deadline) ends with "the sign-in attempt expired". The server may still have saved that sign-in. Once a later
 * status read shows the account signed in, the dialog must not keep saying the sign-in failed. When the status read
 * that follows the undecided ending already finds the account signed in, the dialog shows that sign-in and no failure.
 * Every sign-in hook that ends an attempt as expired is checked, each with its undecided endings.
 */

const EXPIRED = 'errors.integration.attemptExpired';

/**
 * Each hook file the rule covers, with the undecided endings it has; `true` marks an ending whose status read finds
 * the sign-in.
 */
const drivers = {
  'Web/src/hooks/useEpicMappingAuth.ts': [
    ['failed', (t) => epic(t, 'failed'), true],
    ['failed, status read fails', (t) => epic(t, 'failed, status read fails')],
    ['still running', (t) => epic(t, 'still running')]
  ],
  'Web/src/hooks/useXboxMappingAuth.ts': [['failed', (t) => xbox(t)]],
  'Web/src/hooks/useSteamLoginFlow.ts': [
    ['failed', (t) => steam(t, 'failed')],
    ['still running', (t) => steam(t, 'still running')]
  ]
};

/** Every hook that ends a sign-in attempt as expired: the members of this rule. */
const expiringHooks = () =>
  sourceFiles()
    .map(({ file, text }) => ({ shown: normalizePath(path.relative(repository, file)), text }))
    .filter(({ shown }) => shown.startsWith('Web/src/hooks/'))
    .filter(({ shown, text }) =>
      collectNodes(
        parseSource(shown, text),
        (node) =>
          ts.isCallExpression(node) &&
          isTranslationCall(node) &&
          ts.isStringLiteral(node.arguments[0]) &&
          node.arguments[0].text === EXPIRED
      ).some(Boolean)
    )
    .map(({ shown }) => shown);

test('a sign-in ended as expired drops that failure once a status read shows the account signed in', async (t) => {
  const members = expiringHooks();
  assert.ok(members.length > 0, 'no sign-in hook ends an attempt as expired');
  assert.deepEqual(
    members.filter((member) => !(member in drivers)),
    [],
    'a sign-in hook ends attempts as expired and has no case here'
  );
  const wrong = [];
  for (const member of members) {
    for (const [ending, run, endsSignedIn = false] of drivers[member]) {
      const { ended, endedSignedIn, after, signedIn } = await quietConsole(() => run(t));
      t.mock.timers.reset();
      if (endsSignedIn) {
        if (ended !== null || endedSignedIn !== true)
          wrong.push(
            `${member}, ${ending}: the status read after the ending found the account signed in, but the dialog showed ${String(ended)} and signed in ${String(endedSignedIn)}`
          );
      } else if (ended !== EXPIRED)
        wrong.push(`${member}, ${ending}: the undecided ending showed ${String(ended)}`);
      else if (signedIn !== true)
        wrong.push(
          `${member}, ${ending}: the later status read did not show the account signed in`
        );
      else if (after !== null)
        wrong.push(
          `${member}, ${ending}: after a status read shows the account signed in, the dialog still shows "${after}"`
        );
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
