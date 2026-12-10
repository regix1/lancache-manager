import assert from 'node:assert/strict';
import path from 'node:path';
import test from 'node:test';
import ts from 'typescript';
import { quietConsole } from './component-hooks.mjs';
import {
  loseSteamAnswer,
  mappingSignedIn,
  mount,
  setup,
  startEndingIn,
  steamContext,
  useSteamAuthentication,
  useWaitingEpicMappingAuth,
  useXboxMappingAuth,
  waitingAliases
} from './integration-sign-in.mjs';
import {
  EPIC_WINDOW_MS,
  FAILED_FETCH,
  STEAM_ENDING_WAIT_MS,
  XBOX_WINDOW_MS,
  settle
} from './sign-in-ending.mjs';
import {
  collectNodes,
  normalizePath,
  parseSource,
  repository,
  sourceFiles
} from './source-contracts.mjs';

/**
 * A sign-in dialog whose attempt ended undecided shows "the sign-in attempt expired" and reads the status again until
 * a read answers, a bounded number of times, a fixed wait apart. Every hook that tries those reads again is checked on
 * three rules: the chain goes on when a failed read takes longer than the wait to fail, it makes as many tries as it
 * promises, and a try left over from the old attempt sends nothing once the person has started a new one.
 */

const { ENDING_STATUS_RETRIES, ENDING_STATUS_RETRY_MS } = await import(
  waitingAliases['./useSignInEndingWait']
);
const EXPIRED = 'errors.integration.attemptExpired';
// How long the person leaves the dialog open once the server answers again.
const LEFT_OPEN_MS = 5 * 60 * 1000;

/** The Epic and Xbox status answer for an account that is signed out and free to sign in. */
const SIGNED_OUT = {
  canManage: true,
  canSignIn: true,
  canCancel: false,
  canLogout: false,
  isAuthenticated: false,
  attemptId: null
};

/**
 * The Epic or Xbox dialog in `view` on `server`. Status reads answer from `server.status` until `fail` or `hold`;
 * `hold` keeps each read until `release` fails it, and reads fail from then on.
 */
const mappingRig = (server, platform, view) => {
  const sent = [];
  const held = [];
  let starts = 0;
  let meet = (read) => read.resolve(server.status);
  server.api[`get${platform}MappingAuthStatus`] = () => {
    const read = Promise.withResolvers();
    sent.push(read);
    meet(read);
    return read.promise;
  };
  const start = server.api[`start${platform}MappingLogin`];
  server.api[`start${platform}MappingLogin`] = (...args) => {
    starts += 1;
    return start(...args);
  };
  const fail = () => {
    meet = (read) => read.reject(FAILED_FETCH());
  };
  return {
    view,
    reads: () => sent.length,
    starts: () => starts,
    answer: (signedIn) => {
      server.status = signedIn ? mappingSignedIn('attempt-1') : { ...SIGNED_OUT };
      meet = (read) => read.resolve(server.status);
    },
    fail,
    hold: () => {
      meet = (read) => held.push(read);
    },
    release: async () => {
      fail();
      for (const read of held.splice(0)) read.reject(FAILED_FETCH());
      await settle(view);
    },
    read: async () => {
      await view.read().refreshStatus();
      await settle(view);
    },
    start: async () => {
      await view.read().startLogin();
      await settle(view);
    },
    error: () => view.render().state.error,
    close: () => view.unmount()
  };
};

/**
 * Epic: the code's answer is lost and the server's ending push makes the next read final. That read fails, and so does
 * the status read after it, or that status read is held when `holdFirst` is set.
 */
const epic = async (t, holdFirst) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const server = setup();
  globalThis.hubConnected = true;
  startEndingIn(server, 'Epic', EPIC_WINDOW_MS);
  server.api.completeEpicMappingAuth = async () => {
    throw FAILED_FETCH();
  };
  const rig = mappingRig(server, 'Epic', await mount(() => useWaitingEpicMappingAuth()));
  const { view } = rig;
  await view.read().startLogin();
  await settle(view);
  view.read().actions.setAuthorizationCode('code-1');
  view.render();
  rig.fail();
  await view.read().actions.handleAuthenticate();
  await settle(view);
  globalThis.hubEmit('IntegrationLoginEnded', { attemptId: 'attempt-1' });
  // The ending's own read went out with the push; the status read after the ending is the one held.
  if (holdFirst) rig.hold();
  await settle(view);
  return rig;
};

/** Xbox: the read at the device code's deadline ends the attempt undecided. It fails, or is held when `holdFirst`. */
const xbox = async (t, holdFirst) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const server = setup();
  startEndingIn(server, 'Xbox', XBOX_WINDOW_MS);
  const rig = mappingRig(server, 'Xbox', await mount(() => useXboxMappingAuth()));
  await rig.view.read().startLogin();
  await settle(rig.view);
  if (holdFirst) rig.hold();
  else rig.fail();
  t.mock.timers.tick(XBOX_WINDOW_MS);
  await settle(rig.view);
  return rig;
};

/**
 * Steam: the password's answer is lost and every ending read fails, so the attempt's deadline ends it undecided. The
 * sign-in status read the dialog asks of its owner at the window's end fails, or is held when `holdFirst` is set; while
 * held, the owner still shows its last answer, as `SteamAuthContext` does.
 */
const steam = async (t, holdFirst) => {
  const server = { saved: false };
  const context = steamContext(server);
  globalThis.steamSignIn = context;
  const refresh = context.refreshSteamAuth;
  let reads = 0;
  const held = [];
  let meet;
  const answer = (signedIn) => {
    server.saved = signedIn;
    meet = () => {
      server.readsFail = false;
      return refresh();
    };
  };
  answer(false);
  context.refreshSteamAuth = () => {
    reads += 1;
    return meet();
  };
  const fail = () => {
    meet = () => {
      server.readsFail = true;
      return refresh();
    };
  };
  const dialog = await loseSteamAnswer(t, [null, null, null], ({ onSuccess }) =>
    useSteamAuthentication({ onSuccess })
  );
  const { view } = dialog;
  let starts = 0;
  const lostFetch = globalThis.fetch;
  // A new attempt's sign-in request stays out for the rest of the test; status reads answer as before.
  globalThis.fetch = (url, init) => {
    if (url.startsWith('/api/steam-auth/status')) return lostFetch(url, init);
    starts += 1;
    return new Promise(() => undefined);
  };
  await settle(view);
  t.mock.timers.tick(STEAM_ENDING_WAIT_MS);
  await settle(view);
  if (holdFirst)
    meet = () => {
      const read = Promise.withResolvers();
      held.push(read);
      return read.promise;
    };
  else fail();
  t.mock.timers.tick(STEAM_ENDING_WAIT_MS);
  await settle(view);
  return {
    view,
    reads: () => reads,
    starts: () => starts,
    answer,
    fail,
    release: async () => {
      fail();
      for (const read of held.splice(0)) {
        server.readsFail = true;
        await refresh();
        read.resolve();
      }
      await settle(view);
    },
    read: async () => {
      await context.refreshSteamAuth();
      await settle(view);
    },
    start: async () => {
      view.read().actions.setPassword('password');
      view.render();
      void view.read().actions.handleAuthenticate();
      await settle(view);
    },
    error: () => view.render().state.error,
    close: () => dialog.restore()
  };
};

/** Each hook file the rules cover, with the undecided ending it is driven to. */
const platforms = {
  'Web/src/hooks/useEpicMappingAuth.ts': epic,
  'Web/src/hooks/useXboxMappingAuth.ts': xbox,
  'Web/src/hooks/useSteamLoginFlow.ts': steam
};

/** Every hook that tries a failed status read of an undecided ending again: the members of these rules. */
const retryingHooks = () =>
  sourceFiles()
    .map(({ file, text }) => ({ shown: normalizePath(path.relative(repository, file)), text }))
    .filter(({ shown }) => shown.startsWith('Web/src/'))
    .filter(({ shown, text }) =>
      collectNodes(
        parseSource(shown, text),
        (node) =>
          ts.isIdentifier(node) &&
          node.text === 'ENDING_STATUS_RETRIES' &&
          !ts.isImportSpecifier(node.parent) &&
          !ts.isVariableDeclaration(node.parent)
      ).some(Boolean)
    )
    .map(({ shown }) => shown);

/** Lets `ms` pass on the mocked clock one retry wait at a time, drawing the dialog after each. */
const pass = async (t, rig, ms) => {
  for (let passed = 0; passed < ms; passed += ENDING_STATUS_RETRY_MS) {
    t.mock.timers.tick(ENDING_STATUS_RETRY_MS);
    await settle(rig.view);
  }
};

/** Runs `check` on a dialog of every member, each driven by `holdFirst`, and fails with every line it returns. */
const everyMember = async (t, holdFirst, check) => {
  const members = retryingHooks();
  assert.ok(members.length > 0, 'no sign-in hook tries a failed status read again');
  assert.deepEqual(
    members.filter((member) => !(member in platforms)),
    [],
    'a sign-in hook tries failed status reads again and has no case here'
  );
  const wrong = [];
  for (const member of members) {
    for (const [name, run] of check) {
      const found = await quietConsole(async () => {
        const rig = await platforms[member](t, holdFirst);
        try {
          return await run(rig);
        } finally {
          rig.close();
          t.mock.timers.reset();
        }
      });
      if (found !== null) wrong.push(`${member}, ${name}: ${found}`);
    }
  }
  assert.deepEqual(wrong, [], wrong.join('\n'));
};

test('an undecided ending reads again when a failed status read takes longer than the retry wait to fail', async (t) => {
  // Both orders of the two steps: the held read fails, and one retry wait passes.
  const orders = [
    [
      'the read fails before the retry wait passes',
      async (rig) => {
        await rig.release();
        await pass(t, rig, ENDING_STATUS_RETRY_MS);
      }
    ],
    [
      'the retry wait passes before the read fails',
      async (rig) => {
        await pass(t, rig, ENDING_STATUS_RETRY_MS);
        await rig.release();
      }
    ]
  ].map(([name, steps]) => [
    name,
    async (rig) => {
      await steps(rig);
      const ended = rig.error();
      if (ended !== EXPIRED) return `the undecided ending showed ${String(ended)}`;
      rig.answer(true);
      await pass(t, rig, LEFT_OPEN_MS);
      const after = rig.error();
      return after === null
        ? null
        : `the server answers again with the account signed in, but after ${LEFT_OPEN_MS / 60000} minutes the dialog still shows "${after}" and reads nothing more`;
    }
  ]);
  await everyMember(t, true, orders);
});

test('an undecided ending tries a failed status read again as many times as it promises', async (t) => {
  await everyMember(t, false, [
    [
      'every read fails',
      async (rig) => {
        const ended = rig.error();
        if (ended !== EXPIRED) return `the undecided ending showed ${String(ended)}`;
        const before = rig.reads();
        await pass(t, rig, 4 * ENDING_STATUS_RETRIES * ENDING_STATUS_RETRY_MS);
        const tries = rig.reads() - before;
        return tries === ENDING_STATUS_RETRIES
          ? null
          : `after the first status read past the ending failed, the dialog read the status ${tries} more times while every read failed, not ${ENDING_STATUS_RETRIES}`;
      }
    ]
  ]);
});

test('a retry left over from an undecided ending sends nothing once a new attempt has started', async (t) => {
  const due = [
    ['the first retry is due', 0],
    ['a later retry is due', 1]
  ];
  await everyMember(
    t,
    false,
    due.map(([name, failedTries]) => [
      name,
      async (rig) => {
        const ended = rig.error();
        if (ended !== EXPIRED) return `the undecided ending showed ${String(ended)}`;
        await pass(t, rig, failedTries * ENDING_STATUS_RETRY_MS);
        // The card's own read answers that the account is signed out and free, and the person signs in again.
        rig.answer(false);
        await rig.read();
        const startsBefore = rig.starts();
        await rig.start();
        if (rig.starts() !== startsBefore + 1) return 'the new attempt did not start';
        const before = rig.reads();
        await pass(t, rig, ENDING_STATUS_RETRY_MS);
        const stray = rig.reads() - before;
        return stray === 0
          ? null
          : `the person started a new attempt, and when the old attempt's retry came due the dialog still sent ${stray} status read(s) during it`;
      }
    ])
  );
});
