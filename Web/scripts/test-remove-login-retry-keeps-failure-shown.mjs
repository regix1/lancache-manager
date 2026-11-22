import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, inert, textsIn } from './component-tree.mjs';
import { mountSignInPane } from './sign-in-pane.mjs';

/**
 * The primary admin opens Remove on a login connection in the Sign-in pane of the Users page,
 * enters a wrong API key and clicks Remove. The server refuses, and the dialog shows the refusal
 * below the key field. The admin clicks Remove again. Until that retry answers, the refusal stays
 * in the dialog: the box is the only content below the key field, so hiding it at the click makes
 * the dialog shrink and grow back when the retry is refused too. The retry is run to both of its
 * endings, a second refusal and an accepted key.
 *
 * The shipped pane runs on the shared hook store, its remove request held until the test answers.
 */

const REMOVE_TITLE = 'accessSetup.removeService';
const FAILURE_TITLE = 'accessSetup.removeFailed';
const FIRST_REFUSAL = 'The API key is not valid.';
const SECOND_REFUSAL = 'The API key is still not valid.';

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

/**
 * The shipped pane, signed in as the primary admin with one removable login connection.
 *
 * @returns {object} The `heldPage` of the pane (its `reads` are the held remove requests), and
 *   `dialog()`, which draws the pane once and returns the props of its remove-login dialog.
 */
const mountPane = () => {
  const auth = {
    isMainAdmin: true,
    authenticationEnabled: true,
    accountMode: 'oidc',
    signInModeFromEnvironment: false,
    loginServices: [connection],
    refreshAuth: async () => undefined
  };
  const page = mountSignInPane(() => auth, {
    ConfirmationModal,
    Alert,
    Button,
    PasswordField,
    authService: {
      removeLoginService: (...args) => page.held('removeLoginService')(...args)
    }
  });
  const { drawOnce } = page;
  const dialog = () => {
    const found = elementsIn(drawOnce()).filter(
      (element) => element.type === ConfirmationModal && element.props.title === REMOVE_TITLE
    );
    assert.equal(found.length, 1, 'the Sign-in pane draws no remove-login dialog');
    return found[0].props;
  };
  const openRemove = () => {
    const opener = elementsIn(drawOnce()).find(
      (element) =>
        element.type === Button &&
        element.props.children === 'accessSetup.remove' &&
        typeof element.props.onClick === 'function'
    );
    assert.ok(opener, "the connection's row draws no Remove button");
    opener.props.onClick();
  };
  const typeKey = (key) => {
    const field = elementsIn(dialog().children).find((element) => element.type === PasswordField);
    assert.ok(field, 'the remove-login dialog draws no API key field');
    field.props.onChange({ target: { value: key } });
  };
  return { ...page, dialog, openRemove, typeKey };
};

/** The failure the remove-login dialog shows below the key field now, or null when it shows none. */
const shownFailure = (props) => {
  const box = elementsIn(props.children).find(
    (element) => element.type === Alert && element.props.title === FAILURE_TITLE
  );
  return box === undefined ? null : textsIn(box).join(' ');
};

const endings = [
  {
    name: 'refused again',
    answer: (read) => read.reject(new Error(SECOND_REFUSAL)),
    check: (props) =>
      assert.equal(
        shownFailure(props),
        SECOND_REFUSAL,
        'after the retry was refused, the dialog does not show its refusal'
      )
  },
  {
    name: 'accepted',
    answer: (read) => read.resolve(undefined),
    check: (props) =>
      assert.equal(props.opened, false, 'after the retry was accepted, the dialog stays open')
  }
];

test("a retried Remove keeps the dialog's refusal shown until the retry answers", async () => {
  for (const ending of endings) {
    const pane = mountPane();
    try {
      pane.openRemove();
      assert.equal(pane.dialog().opened, true, 'clicking Remove on the row opens no dialog');
      pane.typeKey('wrong-key');

      pane.dialog().onConfirm();
      await pane.settle();
      assert.equal(pane.reads.length, 1, 'clicking Remove sent no remove request');
      pane.reads[0].reject(new Error(FIRST_REFUSAL));
      await pane.settle();
      assert.equal(
        shownFailure(pane.dialog()),
        FIRST_REFUSAL,
        'the refused Remove shows no refusal in the dialog'
      );

      pane.dialog().onConfirm();
      await pane.settle();
      assert.equal(pane.reads.length, 2, 'clicking Remove again sent no second remove request');
      const waiting = pane.dialog();
      assert.equal(waiting.opened, true, 'the dialog closed while the retry was waiting');
      assert.equal(
        shownFailure(waiting),
        FIRST_REFUSAL,
        `(retry ${ending.name}) the dialog hid the refusal it showed at the retry click, before the retry answered, so the dialog shrinks below the key field and grows back when the retry is refused`
      );

      ending.answer(pane.reads[1]);
      await pane.settle();
      ending.check(pane.dialog());
    } finally {
      pane.unmount();
    }
  }
});
