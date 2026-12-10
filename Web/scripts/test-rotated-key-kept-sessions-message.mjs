import assert from 'node:assert/strict';
import test from 'node:test';
import { SESSIONS_KEPT, drawDialog } from './rotated-key-card.mjs';
import { translator } from './transpile-module.mjs';

/**
 * A key rotation that could not end every session still answers with the new key, and its answer
 * carries a key saying the sessions were kept (`ApiKeysController.RegenerateApiKeyAsync`). People
 * who signed in before the rotation can then stay signed in, so the new-key dialog must not also tell
 * the owner that everyone has been signed out, in either shipped language.
 */

const SIGNED_OUT_MESSAGE = 'management.auth.rotatedModal.message';

test('the new-key dialog does not say everyone was signed out when the sessions were kept', () => {
  const wrong = [];
  for (const locale of ['en', 'zh']) {
    const shown = drawDialog(locale, SESSIONS_KEPT);
    assert.ok(
      shown.includes(translator(locale)(SESSIONS_KEPT)),
      `the ${locale} dialog does not say the sessions were kept; it shows ${JSON.stringify(shown)}`
    );
    if (shown.includes(translator(locale)(SIGNED_OUT_MESSAGE)))
      wrong.push(
        `the ${locale} dialog says everyone was signed out beside the notice that sessions were kept: ${JSON.stringify(shown)}`
      );
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
});
