import assert from 'node:assert/strict';
import test from 'node:test';
import { stubTimeout } from './component-hooks.mjs';
import { elementsIn, inert, textsIn } from './component-tree.mjs';
import { mountSignInPane } from './sign-in-pane.mjs';
import { bareAnswer, loadAuthService, reply } from './sign-out-auth-service.mjs';
import { compileTree, loadApi, moduleUrl } from './transpile-module.mjs';

const REMOVE_TITLE = 'accessSetup.removeService';
const FAILURE_TITLE = 'accessSetup.removeFailed';
const NO_ANSWER = 'common.errors.changeNoAnswer';

const ConfirmationModal = inert('ConfirmationModal');
const Alert = inert('Alert');
const Button = inert('Button');
const PasswordField = inert('PasswordField');

const connection = {
  id: 'service-1',
  kind: 'oidc',
  displayName: 'Company sign-in',
  environmentFields: []
};

const statusBody = {
  isAuthenticated: true,
  authenticationEnabled: true,
  authenticationSetupRequired: false,
  sessionType: 'admin',
  sessionId: 's1',
  guestAccessEnabled: true,
  guestDurationHours: 6
};

const { getErrorMessage } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);

const mountRemoveDialog = async (refreshAuth) => {
  const authService = await loadAuthService('en');
  const auth = {
    isMainAdmin: true,
    authenticationEnabled: true,
    accountMode: 'oidc',
    signInModeFromEnvironment: false,
    loginServices: [connection],
    refreshAuth
  };
  const pane = mountSignInPane(() => auth, {
    ConfirmationModal,
    Alert,
    Button,
    PasswordField,
    authService,
    getErrorMessage
  });
  const dialog = () => {
    const found = elementsIn(pane.drawOnce()).filter(
      (element) => element.type === ConfirmationModal && element.props.title === REMOVE_TITLE
    );
    assert.equal(found.length, 1, 'the Sign-in pane draws no remove-login dialog');
    return found[0].props;
  };
  const removeWithKey = async () => {
    const opener = elementsIn(pane.drawOnce()).find(
      (element) =>
        element.type === Button &&
        element.props.children === 'accessSetup.remove' &&
        typeof element.props.onClick === 'function'
    );
    assert.ok(opener, "the connection's row draws no Remove button");
    opener.props.onClick();
    const field = elementsIn(dialog().children).find((element) => element.type === PasswordField);
    assert.ok(field, 'the remove-login dialog draws no API key field');
    field.props.onChange({ target: { value: 'api-key' } });
    await dialog().onConfirm();
    await pane.settle();
  };
  return { ...pane, dialog, removeWithKey };
};

const shownFailure = (props) => {
  const box = elementsIn(props.children).find(
    (element) => element.type === Alert && element.props.title === FAILURE_TITLE
  );
  return box === undefined ? null : textsIn(box).join(' ');
};

test('a removed login connection or deleted session reports done on 404 and changeNoAnswer on an unanswered timeout', async (t) => {
  stubTimeout(t);
  const originalFetch = globalThis.fetch;
  const failures = [];
  try {
    let refreshes = 0;
    globalThis.fetch = async (url, options = {}) => {
      if (String(url).includes('/api/auth/status')) return reply(200, statusBody);
      assert.equal(options.method, 'DELETE');
      return reply(404, { error: 'Login service was not found' });
    };
    const gonePane = await mountRemoveDialog(async () => {
      refreshes += 1;
      return { ...statusBody, loginServices: [] };
    });
    try {
      await gonePane.removeWithKey();
      const props = gonePane.dialog();
      const failure = shownFailure(props);
      if (props.opened || failure !== null || refreshes !== 1) {
        failures.push(
          `removeLoginService 404: opened=${props.opened}, failure=${JSON.stringify(failure)}, refreshes=${refreshes}`
        );
      }
    } finally {
      gonePane.unmount();
    }

    globalThis.fetch = async (url) => {
      if (String(url).includes('/api/auth/status')) return reply(200, statusBody);
      throw new DOMException('The operation timed out.', 'TimeoutError');
    };
    const timeoutPane = await mountRemoveDialog(async () => null);
    try {
      await timeoutPane.removeWithKey();
      const failure = shownFailure(timeoutPane.dialog());
      if (failure !== NO_ANSWER) {
        failures.push(
          `removeLoginService timeout with null status read: expected ${NO_ANSWER}, got ${JSON.stringify(failure)}`
        );
      }
    } finally {
      timeoutPane.unmount();
    }

    const api = await loadApi('revoke-session-gone');
    globalThis.fetch = async () => bareAnswer(404);
    try {
      await api.revokeSession('session-1');
    } catch (error) {
      failures.push(`revokeSession 404 rejected with ${error.message}`);
    }
    globalThis.fetch = async () => bareAnswer(500);
    await assert.rejects(
      () => api.revokeSession('session-1'),
      'revokeSession 500 must still reject'
    );
  } finally {
    globalThis.fetch = originalFetch;
  }
  assert.deepEqual(failures, [], failures.join('\n'));
});
