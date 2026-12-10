import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore } from './component-hooks.mjs';
import { elementsIn, textsIn, withStubs } from './component-tree.mjs';
import { make } from './transpile-module.mjs';

/**
 * The Xbox mapping card under its Connected headline says how long the Microsoft sign-in is
 * expected to last. The server's estimate can pass while the sign-in still works (90 days with no
 * successful collection and no token refused), and the headline still says Connected then; the
 * card must still say something about the sign-in's life, not drop the line.
 */

const XBOX_STATUS = 'src/components/features/management/xbox/XboxDaemonStatus.tsx';
const DAY_MS = 86_400_000;
const CONNECTED = 'management.sections.integrations.xboxDaemonStatus.connected';

/** The page translator: the key, then the values it was given. */
const t = (key, values) => (values ? `${key} ${JSON.stringify(values)}` : key);

/** The Xbox card's headline and the texts of the line under it, for a sign-in estimated to end at `expiresAtUtc`. */
const cardFor = (expiresAtUtc) => {
  const { hooks, draw, unmount } = hookStore();
  const Status = make(
    XBOX_STATUS,
    'XboxDaemonStatus',
    withStubs(XBOX_STATUS, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      parseUtcDate: (value) => new Date(value),
      getIntegrationReasonKey: (reason) => `errors.integration.${reason}`,
      useXboxMappingAuth: () => ({
        state: { attemptId: null },
        actions: {},
        startLogin: () => undefined,
        cancelLogin: () => undefined,
        authStatus: {
          canManage: true,
          isAuthenticated: true,
          displayName: null,
          canSignIn: false,
          canRecover: false,
          canLogout: true,
          ownershipReason: null,
          expiresAtUtc
        },
        refreshStatus: () => undefined,
        statusLoading: false,
        statusError: null,
        loginDeadline: null,
        identity: 'admin'
      })
    })
  );
  try {
    const tree = draw(() => Status({ authMode: 'authenticated', mockMode: false }));
    const card = elementsIn(tree).find((element) => typeof element.props.headline === 'string');
    assert.notEqual(card, undefined, 'the Xbox card draws no headline');
    return {
      headline: card.props.headline,
      line: card.props.extraDetail ? textsIn(card.props.extraDetail) : []
    };
  } finally {
    unmount();
  }
};

test('the Xbox card keeps a line about the sign-in once the server estimate has passed', () => {
  const ahead = cardFor(new Date(Date.now() + 10 * DAY_MS).toISOString());
  assert.equal(ahead.headline, CONNECTED);
  assert.ok(ahead.line.length > 0, 'a sign-in estimated to last 10 more days shows no line');

  const passed = cardFor(new Date(Date.now() - DAY_MS).toISOString());
  assert.equal(passed.headline, CONNECTED, 'a passed estimate no longer shows Connected');
  assert.ok(
    passed.line.length > 0,
    'the card says Connected but shows no line about the sign-in once its estimated end passed a day ago'
  );
});
