import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { errorBlockOn, inert as stub, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * Management > Storage > Cache slice size shows an error block with Retry when the size cannot be
 * read. While the read that Retry started is still out, the Retry button shows that it is busy, so
 * a Retry that fails with the same message still shows the user that it ran.
 *
 * The shipped card and the shipped error block run here on small hook stores; every other component
 * is a stub, and the test reads the props the Retry button is drawn with, so it does not care
 * whether the card or the error block keeps the busy state.
 */

const CARD = 'src/components/features/management/cache/CacheSettings.tsx';

const Button = stub('Button');

/** Runs the card with the slice size reads answered, in order, by `reads`. */
const mountCard = (reads) => {
  const blockStore = hookStore();
  const ErrorBlock = errorBlockOn(blockStore.hooks, { Button });

  const cardStore = hookStore();
  const Card = make(CARD, 'CacheSettings', {
    ...withStubs(CARD, {}),
    React: { ...React, ...cardStore.hooks },
    ...cardStore.hooks,
    useTranslation: () => ({ t: (key) => key }),
    useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
    useReconnectRefetch: () => undefined,
    useSectionExpanded: () => [true, () => undefined],
    useAccordionGroupItem: () => undefined,
    getErrorMessage: (error) => error.message,
    getChangeErrorMessage: (error) => error.message,
    isUnansweredError: () => false,
    formatBytes: (bytes) => `${bytes} B`,
    ApiService: {
      getCacheSliceSize: () => reads.shift()(),
      setCacheSliceSize: async () => undefined,
      getCacheRemovalMode: async () => 'thorough',
      setCacheRemovalMode: async () => undefined
    },
    ErrorBlock
  });
  const props = { authMode: 'authenticated', mockMode: false, onError: () => undefined };

  /** The Retry buttons drawn now, with the error block drawn out. */
  const retryButtons = () => {
    const found = [];
    const walk = (node) => {
      if (Array.isArray(node)) {
        node.forEach(walk);
        return;
      }
      if (!React.isValidElement(node)) return;
      if (node.type === ErrorBlock) {
        walk(blockStore.draw(() => ErrorBlock(node.props)));
        return;
      }
      if (node.type === Button && node.props.children === 'common.retry') found.push(node.props);
      Object.values(node.props).forEach(walk);
    };
    walk(cardStore.draw(() => Card(props)));
    return { found };
  };
  return { retryButtons };
};

/** A read the test answers when it chooses. */
const heldRead = () => {
  let fail;
  const promise = new Promise((_, reject) => {
    fail = reject;
  });
  return { read: () => promise, fail };
};

test('a running Retry on the Cache slice size card shows busy until its read fails again', async () => {
  const message = 'The cache slice size could not be read';
  const retried = heldRead();
  const card = mountCard([async () => Promise.reject(new Error(message)), retried.read]);
  const originalError = console.error;
  console.error = () => undefined;
  try {
    card.retryButtons();
    await turn();
    await turn();

    const [failed] = card.retryButtons().found;
    assert.ok(failed, 'a failed slice size read draws no Retry button');
    assert.ok(!failed.loading, 'Retry shows busy before it was clicked');

    failed.onClick();
    await turn();
    const [running] = card.retryButtons().found;
    assert.ok(running, 'clicking Retry removes the Retry button while the read is out');
    assert.equal(
      running.loading,
      true,
      `while the read Retry started is still out, the Retry button is drawn with loading ${String(running.loading)}, so a Retry that fails with the same message changes nothing on screen`
    );

    retried.fail(new Error(message));
    await turn();
    await turn();
    const [again] = card.retryButtons().found;
    assert.ok(again, 'a Retry that failed again draws no Retry button');
    assert.ok(!again.loading, 'a Retry that failed again still shows busy');
  } finally {
    console.error = originalError;
  }
});
