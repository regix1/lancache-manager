import assert from 'node:assert/strict';
import { mock, test } from 'node:test';
import { ofType, textsIn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { runningRun } from './prefill-page.mjs';
import { cachedOnCard, cardText, countOf, mountPanel } from './prefill-panel.mjs';

/**
 * The Prefill page follows what happened after it last asked: a joined session uses up the start
 * request, the cached counts leave out games that need an update or whose state is unknown, the
 * picker's marks belong to the chosen platforms, and the size estimate is read again once the cache
 * it was computed from has changed. The translator returns keys, and bytes print as "<n> B".
 */

const SESSION = {
  id: 'session-1',
  status: 'Active',
  expiresAt: '2999-01-01T00:00:00Z',
  loginAttempt: null,
  maxConcurrentRuns: 1
};
const GAMES = ['1', '2', '3', '4'].map((appId) => ({ appId, name: `Game ${appId}` }));
/** The page waits 400 ms after a change before it reads the size. */
const ESTIMATE_WAIT_MS = 500;

/** The page of a signed-in session whose library is `GAMES`, with games 1 to 3 on record as cached. */
const mountLibrary = ({ api, invoke = async () => undefined }) =>
  mountPanel({
    signalR: {
      session: SESSION,
      hubConnection: { current: { state: 'Connected', invoke } },
      refreshRuns: async () => undefined
    },
    api: {
      getPrefillCachedApps: async () => [{ appId: '1' }, { appId: '2' }, { appId: '3' }],
      ...api
    },
    fetch: async (url) => ({
      ok: true,
      json: async () => (String(url).endsWith('/games') ? GAMES : {})
    })
  });

const openPicker = async (page) => {
  page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
  await page.settle();
};
const closePicker = async (page) => {
  page.propsOf('GameSelectionModal').onClose();
  await page.settle();
};
const pick = async (page, appIds) => {
  await page.propsOf('GameSelectionModal').onSave(appIds);
  await page.settle();
};

test('End session after joining a running session goes home and starts no other session', async () => {
  const steps = {
    joined: (page) => {
      page.signalR.session = SESSION;
    },
    loaded: (page) => {
      page.signalR.isInitializing = false;
    },
    ended: (page) => {
      page.signalR.session = null;
    }
  };
  /** Start was clicked for Epic while the page still looks for a running session. */
  const startEpic = async (order) => {
    let started = 0;
    const page = await mountPanel({
      serviceId: 'epic',
      signalR: {
        session: null,
        isInitializing: true,
        createSession: async () => {
          started += 1;
        }
      }
    });
    try {
      page.panelProps.onPendingServiceHandled = () => {
        page.panelProps.pendingService = null;
      };
      page.panelProps.pendingService = 'epic';
      await page.settle();
      for (const step of order) {
        steps[step](page);
        await page.settle();
      }
      return { started, home: ofType(page.drawn(), 'PrefillHomePage').length > 0 };
    } finally {
      page.unmount();
    }
  };

  assert.equal((await startEpic(['loaded'])).started, 1, 'Start opened no session');
  for (const order of [
    ['joined', 'loaded', 'ended'],
    ['joined', 'ended', 'loaded']
  ]) {
    assert.deepEqual(
      await startEpic(order),
      { started: 0, home: true },
      `${order.join(', ')}: End session opened a new session by itself`
    );
  }
});

test('the card and the Activity Log count only games whose cached copy is current as cached', async () => {
  const answers = {
    'game 2 needs an update and game 3 is unknown': {
      read: async () => ({
        upToDateAppIds: ['1'],
        outdatedAppIds: ['2'],
        unknownAppIds: ['3'],
        message: null
      }),
      cached: 1
    },
    'the check failed, so every game is unknown': {
      read: async () => {
        throw new Error('no answer');
      },
      cached: 0
    }
  };
  for (const [name, { read, cached }] of Object.entries(answers)) {
    const page = await mountLibrary({ api: { getPrefillCacheStatus: read } });
    try {
      await openPicker(page);
      await pick(page, ['1', '2', '3', '4']);
      const log = page.logs.map((line) => line.message).join('\n');
      assert.deepEqual(
        { card: cachedOnCard(page), log: countOf('prefill.log.gamesCached', log) },
        { card: cached, log: cached },
        `${name}: a game without a current copy counts as cached`
      );
    } finally {
      page.unmount();
    }
  }
});

test('after a change of platforms the picker and the card show the marks of the new platforms', async () => {
  const BOTH = ['windows', 'linux'];
  /** Game 1 lacks its Linux files, and game 2 needs an update on every platform. */
  const mountPlatforms = async () => {
    const gate = { hold: null };
    const page = await mountLibrary({
      api: {
        getPrefillCacheStatus: async (_session, _appIds, _service, platforms) => {
          await gate.hold?.promise;
          return {
            upToDateAppIds: [],
            outdatedAppIds: platforms.includes('linux') ? ['1', '2'] : ['2'],
            unknownAppIds: [],
            message: null
          };
        }
      }
    });
    return { page, gate };
  };
  const pickHere = async (page) => {
    page.propsOf('PrefillCommandButtons').onSelectedOSChange(BOTH);
    await page.settle();
    await page.answer(page.server.pending[0]);
  };
  const changeElsewhere = async (page) => {
    page.server.stored.operatingSystems = BOTH;
    await page.broadcast('PrefillDefaultsChanged');
  };
  const orders = {
    'picked on this page after the library was read': async (page) => {
      await openPicker(page);
      await closePicker(page);
      await pickHere(page);
    },
    'changed on another page after the library was read': async (page) => {
      await openPicker(page);
      await closePicker(page);
      await changeElsewhere(page);
    },
    'changed on another page while the library was read': async (page, gate) => {
      gate.hold = deferred();
      await openPicker(page);
      await changeElsewhere(page);
      gate.hold.resolve();
      await page.settle();
      await closePicker(page);
    }
  };
  for (const [name, run] of Object.entries(orders)) {
    const { page, gate } = await mountPlatforms();
    try {
      await run(page, gate);
      await openPicker(page);
      assert.deepEqual(
        [...page.propsOf('GameSelectionModal').outdatedAppIds].sort(),
        ['1', '2'],
        `${name}: the picker shows the marks of the old platforms`
      );
    } finally {
      page.unmount();
    }
  }

  for (const change of [pickHere, changeElsewhere]) {
    const { page } = await mountPlatforms();
    try {
      await openPicker(page);
      await pick(page, ['1']);
      assert.equal(cachedOnCard(page), 1, 'game 1 is current on Windows');
      await change(page);
      assert.equal(cachedOnCard(page), 0, 'the card counts game 1 by the old platforms');
    } finally {
      page.unmount();
    }
  }
});

test('the size beside Prefill and in the confirm dialog follows every change of the cache', async () => {
  const NOTHING_LEFT = 'nothing to download';
  const sizeIn = (text) =>
    text.includes('prefill.commands.alreadyCached')
      ? NOTHING_LEFT
      : (text.match(/\b\d+ B\b/)?.[0] ?? 'no size');
  const run = { ...runningRun(), sessionId: SESSION.id };
  const startRun = (page) => {
    page.signalR.runs = [run];
    page.signalR.isPrefillActive = true;
  };
  const endRun = (page) => {
    page.signalR.runs = [{ ...run, snapshot: { ...run.snapshot, state: 'completed' } }];
    page.signalR.isPrefillActive = false;
  };
  /** Each step gives the bytes the server would answer from then on, and what tells the page. */
  const changes = {
    'a run ended': {
      before: 5000,
      steps: [
        [5000, startRun],
        [0, endRun]
      ]
    },
    'a game finished, then its run ended': {
      before: 5000,
      steps: [
        [5000, startRun],
        [2500, (page) => page.broadcast('PrefillCacheChanged')],
        [0, endRun]
      ]
    },
    'a run ended, then its game was recorded': {
      before: 5000,
      steps: [
        [5000, startRun],
        [5000, endRun],
        [0, (page) => page.broadcast('PrefillCacheChanged')]
      ]
    },
    'a game finished in another session': {
      before: 5000,
      steps: [[0, (page) => page.broadcast('PrefillCacheChanged')]]
    },
    'a table reset failed after its delete': {
      before: 0,
      steps: [
        [
          5000,
          (page) =>
            page.broadcast('DatabaseResetProgress', {
              status: 'failed',
              resetTables: ['PrefillCachedDepots']
            })
        ]
      ]
    },
    'the connection came back': { before: 5000, steps: [[0, (page) => page.reconnect()]] },
    'the page cleared the cache records': {
      before: 0,
      steps: [[5000, (page) => page.propsOf('GameSelectionModal').onClearAllCache()]]
    }
  };

  const stale = [];
  mock.timers.enable({ apis: ['setTimeout'] });
  try {
    for (const [name, { before, steps }] of Object.entries(changes)) {
      let bytes = before;
      const page = await mountLibrary({
        api: {
          getPrefillCacheStatus: async () => ({
            upToDateAppIds: ['1', '2', '3'],
            outdatedAppIds: [],
            unknownAppIds: [],
            message: null
          }),
          clearAllPrefillCache: async () => undefined
        },
        invoke: async (method) =>
          method === 'GetSelectedAppsStatusAsync'
            ? {
                totalDownloadSize: bytes,
                apps: [{ ...GAMES[0], downloadSize: bytes, isUpToDate: bytes === 0 }]
              }
            : undefined
      });
      const readSize = async () => {
        await page.settle();
        mock.timers.tick(ESTIMATE_WAIT_MS);
        await page.settle();
      };
      const shown = async () => {
        const card = sizeIn(cardText(page));
        page.propsOf('PrefillCommandButtons').onCommandClick('prefill');
        await page.settle();
        const modal = page.propsOf('ConfirmationModal');
        const dialog = sizeIn(textsIn(modal.children).join('\n'));
        modal.onClose();
        await page.settle();
        return { card, dialog };
      };
      const expected = () => {
        const size = bytes === 0 ? NOTHING_LEFT : `${bytes} B`;
        return { card: size, dialog: size };
      };
      try {
        await pick(page, ['1']);
        await readSize();
        assert.deepEqual(await shown(), expected(), `${name}: the first size was not drawn`);
        for (const [next, tell] of steps) {
          bytes = next;
          await tell(page);
          await readSize();
        }
        const now = await shown();
        for (const place of ['card', 'dialog'])
          if (now[place] !== expected()[place])
            stale.push(`${name}: the ${place} says "${now[place]}", not "${expected()[place]}"`);
      } finally {
        page.unmount();
      }
    }
  } finally {
    mock.timers.reset();
  }
  assert.deepEqual(stale, [], 'the size is the one from before the cache changed');
});
