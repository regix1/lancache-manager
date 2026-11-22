import assert from 'node:assert/strict';
import test from 'node:test';
import { elementsIn, inert as stub } from './component-tree.mjs';
import { mountSignInPane } from './sign-in-pane.mjs';

/**
 * The Sign-in pane's Change button opens the sign-in wizard. A dialog fades in and out: it is drawn
 * with `opened` set while it is open, and when the user closes it, it stays drawn with
 * `opened={false}` so the fade-out plays. A wizard that is simply removed on close vanishes at once.
 *
 * The whole shipped pane runs here on the shared hook store; every component it draws is a stub,
 * and the test reads the props the wizard element is drawn with, so it does not care how the pane
 * keeps its open state.
 */

const AccessSetup = stub('AccessSetup');
const Button = stub('Button');

/** Runs the pane as the primary administrator of an installation with sign-in on. */
const mountPane = () => {
  const { drawOnce } = mountSignInPane(
    () => ({
      isMainAdmin: true,
      authenticationEnabled: true,
      accountMode: 'password',
      signInModeFromEnvironment: false,
      loginServices: [],
      refreshAuth: async () => undefined,
      logout: async () => undefined
    }),
    { AccessSetup, Button }
  );

  /** The props of each element of `type` the pane draws now. */
  const drawn = (type) =>
    elementsIn(drawOnce())
      .filter((element) => element.type === type)
      .map((element) => element.props);
  return { drawn };
};

test('the Sign-in wizard stays drawn with opened false when it closes, so its fade-out plays', () => {
  const pane = mountPane();
  const change = pane.drawn(Button).find((props) => props.children === 'accessSetup.change');
  assert.ok(change, 'the Sign-in pane draws no Change button');

  change.onClick();
  const whileOpen = pane.drawn(AccessSetup);
  assert.equal(whileOpen.length, 1, 'clicking Change does not draw the Sign-in wizard');
  assert.equal(
    typeof whileOpen[0].onClose,
    'function',
    'the open Sign-in wizard has no way to close'
  );

  whileOpen[0].onClose();
  const afterClose = pane.drawn(AccessSetup);
  assert.equal(
    afterClose.length,
    1,
    'closing the Sign-in wizard removes it at once, so it vanishes with no fade-out'
  );
  assert.equal(
    afterClose[0].opened,
    false,
    `the closed Sign-in wizard is drawn with opened ${String(afterClose[0].opened)}, not false`
  );
  assert.equal(
    whileOpen[0].opened,
    true,
    `the open Sign-in wizard is drawn with opened ${String(whileOpen[0].opened)}, not true`
  );
});
