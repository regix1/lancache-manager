import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { heldPage, hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * The Docker socket probe tells the Prefill page whether it can run, and its failure fills the
 * page's error box. A newer probe starts while the first one waits: the socket comes up after the
 * app mounted, or the person clicks Retry on the error box. Only the newest probe writes: while it
 * waits, the replaced probe's answer or failure reaches nothing, and once it ends the page shows its
 * answer, or its own failure with the last answer kept.
 *
 * The shipped Docker socket context runs on the shared hook store with the shipped reconnect hook,
 * each probe held until the test ends it. Both triggers are run with the two probes ending in both
 * orders, each probe answering or failing.
 */

const COMPONENT = 'src/contexts/DockerSocketContext.tsx';
const RECONNECT = 'src/hooks/useReconnectRefetch.ts';

/** A probe answer saying whether the Docker socket is there. */
const answer = (available) => ({ dockerSocket: { available } });
const messageOf = (probe) => `probe ${probe} failed`;

/**
 * The shipped Docker socket context for a signed-in browser.
 *
 * @param {boolean} connectedAtMount Whether the socket is up when the context mounts.
 * @returns {object} The context's `heldPage` (its `reads` are the held probes), `connect()`,
 *   which brings the socket up, and `shown()`, which draws it once and returns what it hands the
 *   app.
 */
const mountDockerStatus = (connectedAtMount) => {
  const { hooks, draw, unmount } = hookStore();
  const signalR = { isConnected: connectedAtMount };
  let page;
  const DockerStatus = make(
    COMPONENT,
    'DockerSocketProvider',
    withStubs(COMPONENT, {
      React: { ...React, ...hooks },
      ...hooks,
      DockerSocketContext: { Provider: 'Provider' },
      useAuth: () => ({ authMode: 'authenticated', isLoading: false }),
      useSignalR: () => signalR,
      useReconnectRefetch: make(RECONNECT, 'useReconnectRefetch', hooks),
      ApiService: {
        getDirectoryPermissions: (...args) => page.held('getDirectoryPermissions')(...args)
      },
      getErrorMessage: (error) => error.message,
      console: { error: () => undefined }
    })
  );
  const shown = () => draw(() => DockerStatus({ children: null })).props.value;
  page = heldPage(shown, unmount);
  return {
    ...page,
    shown,
    connect: () => {
      signalR.isConnected = true;
    }
  };
};

const triggers = [
  {
    name: 'the socket comes up after the app mounted',
    connectedAtMount: false,
    start: (status) => status.connect()
  },
  {
    name: 'Retry is clicked during the first probe',
    connectedAtMount: true,
    start: (status) => void status.shown().refreshDockerStatus()
  }
];

// The probes by when they started: 0 is the first probe, 1 the newer one.
const orders = [
  [0, 1],
  [1, 0]
];
const endings = [
  ['answers', 'answers'],
  ['fails', 'answers'],
  ['answers', 'fails'],
  ['fails', 'fails']
];

test('only the newest Docker socket probe reaches the Prefill page', async () => {
  for (const trigger of triggers) {
    for (const order of orders) {
      for (const ending of endings) {
        const label = `(${trigger.name}; ${order[0] === 0 ? 'first' : 'newer'} probe ends first; first probe ${ending[0]}, newer probe ${ending[1]})`;
        const status = mountDockerStatus(trigger.connectedAtMount);
        try {
          await status.settle();
          assert.equal(status.reads.length, 1, `${label} the app sent no first probe`);
          trigger.start(status);
          await status.settle();
          assert.equal(status.reads.length, 2, `${label} the app sent no newer probe`);

          let newestEnded = false;
          for (const probe of order) {
            // The first probe would say the socket is there, the newer one that it is gone.
            if (ending[probe] === 'fails') status.reads[probe].reject(new Error(messageOf(probe)));
            else status.reads[probe].resolve(answer(probe === 0));
            newestEnded ||= probe === 1;
            await status.settle();
            const { isDockerAvailable, isLoading, error } = status.shown();
            const seen = { isDockerAvailable, isLoading, error };
            if (!newestEnded)
              assert.deepEqual(
                seen,
                { isDockerAvailable: false, isLoading: true, error: null },
                `${label} the replaced first probe's ending reached the page while the newer probe was waiting`
              );
            else
              assert.deepEqual(
                seen,
                {
                  isDockerAvailable: false,
                  isLoading: false,
                  error: ending[1] === 'fails' ? messageOf(1) : null
                },
                `${label} after the newest probe ended, the page does not show its answer or its own failure`
              );
          }
        } finally {
          status.unmount();
        }
      }
    }
  }
});
