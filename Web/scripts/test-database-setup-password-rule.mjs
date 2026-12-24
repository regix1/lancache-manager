import assert from 'node:assert/strict';
import test from 'node:test';
import { mount, turns } from './component-hooks.mjs';
import { ofType, textsIn } from './component-tree.mjs';
import { failedAttempt } from './failure-attempt.mjs';
import { compileToUrl, locales, translator } from './transpile-module.mjs';

/**
 * The database password step of the first setup. `SetupController.CheckNewRolePassword` refuses a
 * password under 12 characters or with fewer than three kinds of characters, so the step names that
 * rule in every language and checks it before it sends the password.
 */

const { validateAccountCredentials } = await import(
  await compileToUrl('../src/utils/accountCredentials.ts')
);

const TEXT = 'initialization.databaseSetup';

/** The step in one language, with every request it sends recorded. */
const openStep = (language) => {
  const sent = [];
  const t = translator(language);
  const { draw } = mount(
    'src/components/initialization/steps/DatabaseSetupStep.tsx',
    'DatabaseSetupStep',
    {
      validateAccountCredentials,
      failedAttempt,
      useTranslation: () => ({ t }),
      useAuth: () => ({ authenticationEnabled: true }),
      API_BASE: '/api',
      getChangeErrorMessage: String,
      setTimeout: () => 0,
      fetch: async (url, options) => sent.push({ url, options }),
      ApiService: {
        getJsonFetchOptions: (body) => body,
        handleResponse: async () => ({ success: true })
      }
    }
  );
  const shown = () => draw({ onSetupComplete: () => undefined });
  const field = (label) =>
    ofType(shown(), 'PasswordField').find(({ props }) => props.label === t(`${TEXT}.${label}`));
  /** Types `password` in both fields, presses the button and returns the error under the field. */
  const submit = async (password) => {
    for (const label of ['passwordLabel', 'confirmPasswordLabel'])
      field(label).props.onChange({ target: { value: password } });
    shown().props.onSubmit({ preventDefault: () => undefined });
    await turns(3);
    return field('passwordLabel')?.props.error ?? null;
  };
  return { sent, shown, submit };
};

test('the database password step names and checks the password rule the server holds', async () => {
  const wrong = [];
  for (const language of Object.keys(locales)) {
    const texts = textsIn(openStep(language).shown()).join(' ');
    if (!/(?<!\d)12(?!\d)/.test(texts) || /(?<!\d)8(?!\d)/.test(texts))
      wrong.push(`${language}: the step does not ask for at least 12 characters`);

    for (const [refused, password] of [
      ['8 characters', 'Abcdef1!'],
      ['11 characters', 'Abcdefghi1!'],
      ['12 characters of two kinds', 'abcdefghijk1']
    ]) {
      const step = openStep(language);
      const error = await step.submit(password);
      if (step.sent.length > 0) wrong.push(`${language}: a password of ${refused} is sent`);
      else if (!error) wrong.push(`${language}: a password of ${refused} shows no error`);
      else if (password.length < 12 && !error.includes('12'))
        wrong.push(`${language}: a password of ${refused} shows "${error}"`);
    }

    const step = openStep(language);
    await step.submit('Abcdefghij1!');
    assert.equal(step.sent.length, 1, `${language}: a password the server takes is sent`);
  }
  assert.deepEqual(wrong, [], `the step and the server disagree: ${wrong.join('; ')}`);
});
