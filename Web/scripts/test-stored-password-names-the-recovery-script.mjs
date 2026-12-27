import assert from 'node:assert/strict';
import test from 'node:test';
import { openForm } from './lifted-handlers.mjs';
import { methodBody, readApi } from './live-refetch-harness.mjs';
import { appTranslator, locales } from './transpile-module.mjs';

/**
 * The access setup stored the main administrator's first password, and the person then wants another
 * one. The Users page gives the main administrator no action and the server refuses the edit there,
 * so the only way is the recovery script on the host. Every text that says where to change that
 * password names the script, as the sign-in screen's "Forgot the main administrator password?" does.
 */

const [, RECOVERY_SCRIPT] = /<code>([^<]+)<\/code>/.exec(
  appTranslator.t('auth.help.forgotPassword')
);
const STORED = 'accessSetup.passwordStoredBeforeChange';

/** What the form shows after its password was stored, the owner typed another and the mode was refused. */
const shownAfterRetyping = async () => {
  const form = openForm({
    switchMode: (_attempt, type) => {
      type({ localPassword: 'Another-horse-8', localConfirm: 'Another-horse-8' });
      throw new Error('The database is unavailable');
    }
  });
  await form.save();
  return form.shown.error;
};

test('every text about a stored main administrator password names the recovery script', async () => {
  assert.match(RECOVERY_SCRIPT, /reset-main-admin-password\.sh$/);

  const [, refusal] =
    /account\.PasswordHash != passwordHash\)\s*\{\s*return Conflict\(ApiResponse\.Error\("([^"]+)"/.exec(
      methodBody(readApi('Controllers/Auth/AccountSetupController.cs'), 'SetMainAdminPasswordAsync')
    ) ?? [];
  assert.ok(refusal, 'the server no longer refuses a second first password with a sentence');

  const texts = {
    'the setup form': await shownAfterRetyping(),
    "the server's refusal": refusal
  };
  const languages = Object.keys(locales);
  assert.ok(languages.length > 1, 'only one language was found');
  for (const language of languages)
    texts[`the sentence in ${language}`] = appTranslator.getFixedT(language)(STORED, {
      username: 'owner'
    });

  assert.deepEqual(
    Object.entries(texts).filter(([, text]) => !text.includes(RECOVERY_SCRIPT)),
    [],
    `these texts send the main administrator to a place that cannot change the password, not to ${RECOVERY_SCRIPT}`
  );
  // The form shows the sentence as plain text, so a tag in it would be read as it is written.
  assert.deepEqual(
    Object.entries(texts).filter(([, text]) => /<\/?\w+>/.test(text)),
    [],
    'these texts show a tag'
  );
});
