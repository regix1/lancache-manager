import assert from 'node:assert/strict';
import test from 'node:test';
import { EDGE_HOOK, hookStore, mount, turn } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, errorBlockOn, inert } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * A failure that comes back with the same text as before must be read out again. The error box and
 * the sign-in status strip both draw their failure inside an Alert with role="alert"; a screen
 * reader announces a node added to it, never a text node whose text did not change. So after each
 * attempt the node holding the failure carries a new key, and React mounts it again. The Retry
 * button keeps its key, so it keeps keyboard focus. A background refresh that flips the busy flag
 * with no Retry click leaves the key alone, so a refresh nobody asked for announces nothing. The
 * first failed sign-in of a dialog is read out once: its Alert keeps its key on the next draw.
 *
 * The shipped components and the shipped `useReconnectRefetch` run on a hook store; the test reads
 * the `key` of the drawn elements, which is what decides whether React mounts a new node.
 */

const STATUS_STRIP = 'src/components/modals/auth/LoginAttemptStatus.tsx';
const MESSAGE = 'The server could not be reached.';

const errorBlock = () => {
  const store = hookStore();
  const ErrorBlock = errorBlockOn(store.hooks, {
    useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', store.hooks)
  });
  return { draw: (props) => store.draw(() => ErrorBlock(props)) };
};

const blockProps = (props) => ({
  title: 'Could not load',
  message: MESSAGE,
  retryLabel: 'Retry',
  onRetry: () => undefined,
  ...props
});

/** The element that holds the message, and the Retry button, of a drawn error box. */
const parts = (tree) => {
  const elements = elementsIn(tree);
  const message = elements.find(
    (element) => element.type === 'p' && element.props.children === MESSAGE
  );
  const retry = buttonLabeled(tree, 'Retry');
  assert.ok(message, 'the error box drew no message');
  assert.ok(retry, 'the error box drew no Retry button');
  return { message, retry };
};

test('a Retry whose read fails again with the same text draws the message as a new node', async () => {
  const block = errorBlock();
  let answer;
  const onRetry = () =>
    new Promise((resolve) => {
      answer = resolve;
    });
  const before = parts(block.draw(blockProps({ onRetry })));
  before.retry.props.onClick();
  block.draw(blockProps({ onRetry }));
  answer();
  await turn();
  block.draw(blockProps({ onRetry }));
  const after = parts(block.draw(blockProps({ onRetry })));
  assert.notEqual(
    after.message.key,
    before.message.key,
    'the message node kept its key, so a screen reader is not told the Retry failed again'
  );
  assert.equal(after.retry.key, before.retry.key, 'the Retry button was mounted again');
});

test('a Retry the caller reports busy through `retrying` draws the message as a new node once it ends', () => {
  const block = errorBlock();
  const before = parts(block.draw(blockProps({ retrying: false })));
  before.retry.props.onClick();
  block.draw(blockProps({ retrying: true }));
  block.draw(blockProps({ retrying: false }));
  const after = parts(block.draw(blockProps({ retrying: false })));
  assert.notEqual(after.message.key, before.message.key);
  assert.equal(after.retry.key, before.retry.key, 'the Retry button was mounted again');
});

test('a background refresh that ends with the same failure, with no Retry click, keeps the node', () => {
  const block = errorBlock();
  const before = parts(block.draw(blockProps({ retrying: false })));
  block.draw(blockProps({ retrying: true }));
  block.draw(blockProps({ retrying: false }));
  const after = parts(block.draw(blockProps({ retrying: false })));
  assert.equal(
    after.message.key,
    before.message.key,
    'a refresh nobody asked for announced the old failure again'
  );
});

const statusStrip = () =>
  mount(STATUS_STRIP, 'LoginAttemptStatus', {
    LoadingSpinner: inert('LoadingSpinner'),
    PersistentLoginCountdown: inert('PersistentLoginCountdown')
  });

/** The status strip's props: an attempt running or not, ended with `error` or none. */
const props = (busy, error) => ({
  label: '',
  busy,
  deadline: null,
  error,
  errorTitle: 'Failed to sign in'
});

/** The error Alert of a drawn status strip. */
const alertOf = (tree) => {
  const found = elementsIn(tree).find((element) => element.type?.name === 'Alert');
  assert.ok(found, 'the strip drew no error Alert');
  return found;
};

test('a sign-in attempt that ends with the same error text draws its Alert as a new node', () => {
  const strip = statusStrip();
  const before = alertOf(strip.draw(props(false, 'Wrong password')));
  strip.draw(props(true, 'Wrong password'));
  strip.draw(props(false, 'Wrong password'));
  const after = alertOf(strip.draw(props(false, 'Wrong password')));
  assert.notEqual(
    after.key,
    before.key,
    'the Alert kept its key, so a screen reader is not told the attempt failed again'
  );
});

test('the first failed sign-in draws its Alert once, not again on the next draw', () => {
  const strip = statusStrip();
  strip.draw(props(false, null));
  strip.draw(props(true, null));
  const failed = alertOf(strip.draw(props(false, 'Wrong password')));
  const next = alertOf(strip.draw(props(false, 'Wrong password')));
  assert.equal(
    next.key,
    failed.key,
    'the Alert of the first failure was mounted again one draw later, so a screen reader reads it twice'
  );
});
