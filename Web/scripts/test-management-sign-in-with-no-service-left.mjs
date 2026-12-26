import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, ofType, textsIn } from './component-tree.mjs';
import { GITHUB, openDialog } from './sign-in-forms.mjs';

/**
 * Management > Settings, signed out in single sign-on, after the only sign-in service came from
 * environment variables that are gone. The dialog asks the primary administrator for the password
 * the server still takes. While a service is left, the dialog offers that service.
 */

for (const [mode, boxes, key] of [
  ['oidc', 'password', ''],
  ['apiKeyOidc', 'apiKeyPassword', 'installation-key']
]) {
  test(`the dialog takes the owner's password in ${mode} with no service`, async () => {
    const { content, sent } = await openDialog(mode, []);
    const fields = ofType(await content(), 'CredentialFields')[0].props;
    assert.equal(fields.accountMode, boxes, 'the dialog draws the wrong boxes');
    const [intro] = elementsIn(await content()).filter((element) => element.type === 'p');
    assert.equal(intro.props.children, 'accessSetup.login.noService');

    if (key) fields.onChange('apiKey', key);
    fields.onChange('username', 'owner');
    fields.onChange('password', 'Correct-horse-7');
    const submit = ofType(await content(), 'Button').find((button) =>
      textsIn(button).includes('management.auth.authenticate')
    );
    assert.ok(submit, 'the dialog draws no sign-in button');
    assert.equal(submit.props.disabled, false, 'the filled form cannot be sent');
    await submit.props.onClick();
    assert.deepEqual(sent, [['login', key, 'owner', 'Correct-horse-7']]);
  });

  test(`the dialog offers the service that is left in ${mode}`, async () => {
    const { content } = await openDialog(mode, [GITHUB]);
    const tree = await content();
    assert.equal(ofType(tree, 'CredentialFields')[0].props.accountMode, mode);
    assert.deepEqual(ofType(tree, 'LoginServiceButtons')[0].props.services, [GITHUB]);
    const [intro] = elementsIn(tree).filter((element) => element.type === 'p');
    assert.equal(intro.props.children, `accessSetup.login.${mode}`);
  });
}
