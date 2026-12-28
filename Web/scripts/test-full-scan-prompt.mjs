import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, stubTimeout } from './component-hooks.mjs';
import {
  ApiError,
  failedWith,
  isAbortError,
  isTimeoutError,
  isUnansweredError,
  slot
} from './failure-attempt.mjs';
import { LOST_ANSWERS } from './lost-answers.mjs';
import {
  bindLifted,
  liftConstArrow,
  liftHookCallback,
  loadApi,
  MemoryStorage
} from './transpile-module.mjs';

const path = 'src/App.tsx';
const cancelSource = liftHookCallback(path, 'useCallback', 'fullScanRequestRef.current?.abort()');
const wasDismissedSource = liftHookCallback(
  path,
  'useCallback',
  "sessionStore.getItem('fullScanModalDismissed')"
);
const markDismissedSource = liftHookCallback(
  path,
  'useCallback',
  "sessionStore.setItem('fullScanModalDismissed'"
);
const openSource = liftHookCallback(path, 'useCallback', 'setFullScanFailure(null)');
const refreshSource = liftHookCallback(path, 'useCallback', 'ApiService.getSchedules');
const failureSource = liftConstArrow(path, 'showFullScanFailure');
const eventsSource = liftHookCallback(path, 'useEffect', "signalR.on('AutomaticScanSkipped'");
const sessionSource = liftHookCallback(
  path,
  'useEffect',
  'setShowFullScanRequiredModal(false);\n    fullScanActionRunningRef.current = false;'
);
const dismissSource = liftConstArrow(path, 'handleFullScanModalDismiss');
const scanSource = liftConstArrow(path, 'handleRunFullScan');
const downloadSource = liftConstArrow(path, 'handleDownloadFromGitHub');

const settled = async () => {
  for (let i = 0; i < 5; i++) await Promise.resolve();
};
const required = (isRunning = false) => [
  {
    key: 'depotMapping',
    isRunning,
    pendingFullScan: { changeGap: 1234, estimatedAppsToScan: 2468 }
  }
];
const current = [{ key: 'depotMapping', isRunning: false, pendingFullScan: null }];

const mount = (
  authMode = 'authenticated',
  getSchedules = undefined,
  sessionId = 'session-a',
  sessionStore = new MemoryStorage()
) => {
  const state = { visible: false, gap: undefined, apps: undefined };
  // Every value the prompt's visibility was set to, the button that is busy and the failure drawn.
  const shown = [];
  const busy = { action: null };
  const failure = slot(null);
  // The one start or download request that is out; a test ends it by hand.
  const action = {};
  const askServer = () => Object.assign(action, Promise.withResolvers()).promise;
  const handlers = new Map();
  const windowHandlers = new Map();
  const requests = [];
  const errors = [];
  const fullScanActionRunningRef = { current: false };
  const fullScanRequestRef = { current: null };
  const bindings = {
    authMode,
    sessionId,
    fullScanActionRunningRef,
    fullScanRequestRef,
    fullScanPromptOwedRef: { current: false },
    fullScanPromptOpenRef: {
      get current() {
        return state.visible;
      }
    },
    setFullScanFailure: failure.set,
    failedWith,
    getErrorMessage: (error) => error.message,
    ApiError,
    isAbortError,
    isTimeoutError,
    isUnansweredError,
    sessionStore,
    setShowFullScanRequiredModal: (value) => {
      state.visible = value;
      shown.push(value);
    },
    setFullScanAction: (value) => {
      busy.action = value;
    },
    setFullScanModalChangeGap: (value) => {
      state.gap = value;
    },
    setFullScanModalEstimatedApps: (value) => {
      state.apps = value;
    },
    ApiService: {
      getSchedules:
        getSchedules ??
        ((signal) => new Promise((resolve, reject) => requests.push({ signal, resolve, reject }))),
      triggerSteamKitRebuild: askServer,
      downloadPrecreatedDepotData: askServer
    },
    notifyError: (...args) => errors.push(args),
    t: (key) => key,
    signalR: {
      on: (name, handler) => handlers.set(name, handler),
      off: (name, handler) => {
        if (handlers.get(name) === handler) handlers.delete(name);
      }
    },
    window: {
      addEventListener: (name, handler) => windowHandlers.set(name, handler),
      removeEventListener: (name, handler) => {
        if (windowHandlers.get(name) === handler) windowHandlers.delete(name);
      }
    },
    APP_EVENTS: { SHOW_FULL_SCAN_MODAL: 'show-full-scan-modal' }
  };
  bindings.cancelFullScanCheck = bindLifted(cancelSource, bindings);
  bindings.wasModalDismissed = bindLifted(wasDismissedSource, bindings);
  bindings.markModalDismissed = bindLifted(markDismissedSource, bindings);
  bindings.openFullScanPrompt = bindLifted(openSource, bindings);
  bindings.refreshFullScanPrompt = bindLifted(refreshSource, bindings);
  bindings.showFullScanFailure = bindLifted(failureSource, bindings);
  let cleanup;
  const render = () => {
    cleanup?.();
    cleanup = bindLifted(eventsSource, { ...bindings, showFullScanRequiredModal: state.visible })();
  };
  const resetSession = bindLifted(sessionSource, bindings);
  render();
  return {
    state,
    shown,
    busy,
    failure,
    requests,
    errors,
    fullScanActionRunningRef,
    fullScanRequestRef,
    sessionStore,
    render,
    emit: (name, event) => handlers.get(name)?.(event),
    reopen: () => windowHandlers.get('show-full-scan-modal')?.(),
    action,
    download: bindLifted(downloadSource, bindings),
    scan: bindLifted(scanSource, bindings),
    dismiss: bindLifted(dismissSource, bindings),
    resetSession,
    setSession: (nextSessionId) => {
      bindings.sessionId = nextSessionId;
      bindings.wasModalDismissed = bindLifted(wasDismissedSource, bindings);
      bindings.markModalDismissed = bindLifted(markDismissedSource, bindings);
      bindings.refreshFullScanPrompt = bindLifted(refreshSource, bindings);
      resetSession();
      render();
    },
    unmount: () => cleanup?.()
  };
};

test('a delayed skipped event cannot open the prompt after mappings were imported', async () => {
  const app = mount();
  app.emit('DepotMappingComplete', { success: true, status: 'completed' });
  app.emit('AutomaticScanSkipped', { context: { changeGap: 999999 } });
  assert.equal(app.state.visible, false);
  app.requests[0].resolve(current);
  await settled();
  assert.equal(app.state.visible, false);
});

test('a current requirement opens with the latest server figures', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped', { context: { changeGap: 999999 } });
  app.requests[0].resolve(required());
  await settled();
  assert.deepEqual(app.state, { visible: true, gap: 1234, apps: 2468 });
});

test('an import completion rejects an older response even when abort is ignored', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.emit('DepotMappingComplete', { success: true, status: 'completed' });
  assert.equal(app.requests[0].signal.aborted, true);
  app.requests[0].resolve(required());
  await settled();
  assert.equal(app.state.visible, false);
});

test('a completed import dismisses an already open prompt', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.requests[0].resolve(required());
  await settled();
  app.render();
  app.emit('DepotMappingComplete', { success: true, status: 'completed' });
  assert.equal(app.state.visible, false);
});

test('only the latest request can publish a requirement', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.emit('AutomaticScanSkipped');
  app.requests[1].resolve(current);
  await settled();
  app.requests[0].resolve(required());
  await settled();
  assert.equal(app.state.visible, false);
});

test('a genuine skipped scan opens after the schedule has stopped running', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.requests[0].resolve(required(true));
  await settled();
  assert.equal(app.state.visible, false);
  app.emit('DepotMappingComplete', { success: false, status: 'skipped' });
  app.emit('SchedulesUpdated', required());
  app.requests[1].resolve(required());
  await settled();
  assert.equal(app.state.visible, true);
});

test('a newer schedule hint revalidates an open prompt', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.requests[0].resolve(required());
  await settled();
  app.render();
  app.emit('SchedulesUpdated', current);
  app.requests[1].resolve(current);
  await settled();
  assert.equal(app.state.visible, false);
});

test('dismissal cancels an in-flight check and automatic events respect it', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.dismiss();
  app.requests[0].resolve(required());
  await settled();
  app.emit('AutomaticScanSkipped');
  app.emit('SchedulesUpdated', required());
  assert.equal(app.requests.length, 1);
  assert.equal(app.state.visible, false);
  app.reopen();
  app.requests[1].resolve(current);
  await settled();
  assert.equal(app.state.visible, false);
});

test('mapping start, account change and unmount invalidate pending checks', async () => {
  for (const invalidate of [
    (app) => app.emit('DepotMappingStarted'),
    (app) => app.resetSession(),
    (app) => app.unmount()
  ]) {
    const app = mount();
    app.emit('AutomaticScanSkipped');
    invalidate(app);
    app.requests[0].resolve(required());
    await settled();
    assert.equal(app.state.visible, false);
    assert.equal(app.requests[0].signal.aborted, true);
  }
});

test('failed verification never fabricates a full-scan requirement', async () => {
  for (const manual of [false, true]) {
    const app = mount();
    if (manual) app.reopen();
    else app.emit('AutomaticScanSkipped');
    app.requests[0].reject(new Error('Server unavailable'));
    await settled();
    assert.equal(app.state.visible, false);
    assert.equal(app.errors.length, 1);
    assert.equal(app.errors[0][2].silent, !manual);
  }
});

test('an action failure can expose a still-current requirement and success releases the action', async () => {
  const app = mount();
  app.fullScanActionRunningRef.current = true;
  app.emit('AutomaticScanSkipped');
  assert.equal(app.requests.length, 0);
  app.emit('DepotMappingComplete', { success: false, status: 'failed' });
  app.requests[0].resolve(required());
  await settled();
  assert.equal(app.state.visible, true);
  app.emit('DepotMappingComplete', { success: true, status: 'completed' });
  assert.equal(app.fullScanActionRunningRef.current, false);
  assert.equal(app.state.visible, false);
});

test('a skipped run releases the full-scan action and leaves an open prompt open', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.requests[0].resolve(required());
  await settled();
  assert.equal(app.state.visible, true);
  // Set by hand: it stands for a full-scan click whose start request is still open when the
  // skipped run ends.
  app.fullScanActionRunningRef.current = true;
  // The server reports a skipped run as successful, with its typed status.
  app.emit('DepotMappingComplete', { success: true, status: 'skipped' });
  assert.equal(app.fullScanActionRunningRef.current, false);
  assert.equal(app.state.visible, true);
});

const failAction = (app, error = new Error('GitHub did not answer')) =>
  quietConsole(async () => {
    app.action.reject(error);
    await settled();
  });

/**
 * The app after the run `action` started has closed the prompt and failed, and before the schedule
 * read that follows has answered.
 */
const afterFailedAction = async (action, getSchedules) => {
  const app = mount('authenticated', getSchedules);
  void app[action]();
  app.emit('DepotMappingStarted');
  await failAction(app);
  // The popup of a failed scan start.
  app.errors.length = 0;
  return app;
};

/** The app with the prompt open and the request of `action` out. */
const duringAction = async (action) => {
  const app = mount();
  app.reopen();
  app.requests[0].resolve(required());
  await settled();
  app.render();
  app.shown.length = 0;
  void app[action]();
  await settled();
  assert.equal(app.busy.action, action, 'the clicked button is not busy');
  return app;
};

const conflict = () =>
  new ApiError({ status: 409, kind: 'conflict', body: null, message: 'A run holds the lock' });

/** A refusal that gives no reason: the server answered, so nothing started. */
const emptyRefusal = () =>
  new ApiError({ status: 401, kind: 'http', body: null, message: 'HTTP 401' });

for (const action of ['download', 'scan']) {
  test(`the prompt stays open while the ${action} request is out and closes once its run started`, async () => {
    for (const start of [
      (app) => app.emit('DepotMappingStarted'),
      (app) => app.action.resolve({ started: true })
    ]) {
      const app = await duringAction(action);
      app.emit('SchedulesUpdated', required());
      await settled();
      assert.deepEqual(app.shown, [], 'the prompt changed before the run started');
      start(app);
      await settled();
      assert.deepEqual(app.shown, [false]);
      app.action.resolve({ started: true });
      await settled();
      assert.equal(app.state.visible, false);
      assert.equal(app.busy.action, null);
      assert.deepEqual(app.errors, []);
      app.unmount();
    }
  });

  test(`a ${action} that never started says why inside the prompt, which stays open the whole time`, async () => {
    const failed = 'management.schedules.runNowFailed';
    const reasons = [
      [conflict(), { title: failed, text: 'A run holds the lock' }],
      [new Error('No route to the server'), { title: failed, text: 'No route to the server' }],
      [emptyRefusal(), { title: failed, text: 'HTTP 401' }],
      ...Object.values(LOST_ANSWERS).map((lost) => [
        lost(),
        { text: 'common.errors.changeNoAnswer' }
      ])
    ];
    for (const [error, reason] of reasons) {
      // The schedules are read again after a failure; a refusal needs no read.
      for (const end of [
        (read) => read.resolve(required()),
        (read) => read.reject(LOST_ANSWERS['the answer took too long']()),
        (read) => read.reject(new Error('Server unavailable'))
      ]) {
        const app = await duringAction(action);
        await failAction(app, error);
        if (app.requests[1]) end(app.requests[1]);
        await settled();
        assert.ok(!app.shown.includes(false), 'the prompt closed and came back');
        assert.equal(app.state.visible, true);
        assert.equal(app.busy.action, null, 'the button is still busy');
        assert.deepEqual(app.failure.value, { ...reason, attempt: 1 });
        const loud = app.errors.filter(([, , options]) => !options?.silent);
        assert.deepEqual(loud, [], 'a popup beside the open prompt');
        app.unmount();
      }
    }
  });

  test(`the reason a ${action} did not start stays until the next answer, and a new prompt opens without it`, async () => {
    const app = await duringAction(action);
    await failAction(app, conflict());
    app.failure.writes.length = 0;
    void app[action]();
    await settled();
    assert.deepEqual(app.failure.writes, [], 'the retry click took the reason away');
    await failAction(app, conflict());
    assert.equal(app.failure.value.attempt, 2, 'the second failure is not a new alert');
    void app[action]();
    app.emit('DepotMappingStarted');
    app.action.resolve({ started: true });
    await settled();
    assert.equal(app.failure.value.attempt, 2, 'the box went while the prompt was closing');
    app.render();
    app.reopen();
    app.requests.at(-1).resolve(required());
    await settled();
    assert.equal(app.state.visible, true);
    assert.equal(app.failure.value, null, 'the old reason is in the new prompt');
    app.unmount();
  });

  test(`a prompt closed by the person while the ${action} request is out stays closed when it fails`, async () => {
    const app = await duringAction(action);
    app.dismiss();
    await failAction(app);
    app.render();
    assert.equal(app.requests.length, 1, 'the closed prompt is read again');
    assert.deepEqual(app.shown, [false]);
    assert.equal(app.errors.length, 1, 'the failure is not told');
    assert.equal(app.errors[0][0], 'management.schedules.runNowFailed');
    assert.equal(app.failure.value, null, 'the reason went into the closed prompt');
    app.unmount();
  });

  test(`a ${action} that got no answer after the person closed the prompt says so in its popup`, async () => {
    const expectedTitle =
      action === 'scan' ? 'modals.fullScan.full.startButton' : 'modals.fullScan.github.title';
    for (const [name, lost] of Object.entries(LOST_ANSWERS)) {
      const app = await duringAction(action);
      app.dismiss();
      await failAction(app, lost());
      assert.deepEqual(app.errors, [[expectedTitle, 'common.errors.changeNoAnswer']], name);
      app.unmount();
    }
  });
}

test('a scan the server did not start leaves the prompt open and says so in it', async () => {
  const app = await duringAction('scan');
  app.action.resolve({ started: false });
  await settled();
  assert.deepEqual(app.shown, []);
  assert.deepEqual(app.failure.value, { text: 'management.schedules.runNowFailed', attempt: 1 });
  assert.deepEqual(app.errors, []);
  app.unmount();
});

test('a download that fails after its run started leaves the message to the card of the run', async () => {
  const app = await duringAction('download');
  app.emit('DepotMappingStarted');
  await failAction(app);
  assert.deepEqual(app.errors, []);
  app.unmount();
});

for (const action of ['download', 'scan']) {
  const between = {
    'nothing happens': () => undefined,
    'the schedules change': (app) => app.emit('SchedulesUpdated', current),
    'a failed run ends': (app) =>
      app.emit('DepotMappingComplete', { success: false, status: 'failed' }),
    'the connection comes back': (app) => app.render()
  };
  for (const [name, happen] of Object.entries(between)) {
    test(`a failed ${action} brings the prompt back when its schedule read runs out and ${name} before`, async () => {
      const app = await afterFailedAction(action);
      happen(app);
      const last = app.requests.at(-1);
      assert.equal(last.signal.aborted, false, 'no read is out');
      last.reject(LOST_ANSWERS['the answer took too long']());
      await settled();
      assert.equal(app.state.visible, true, 'the prompt stays away');
      assert.deepEqual(app.errors, []);
      app.unmount();
    });
  }

  test(`a read that answers after a failed ${action} decides, and no later connection reads again`, async () => {
    for (const [answer, visible] of [
      [required(), true],
      [current, false]
    ]) {
      const app = await afterFailedAction(action);
      app.requests[0].resolve(answer);
      await settled();
      assert.equal(app.state.visible, visible);
      app.render();
      assert.equal(app.requests.length, 1, 'the prompt is still owed after the answer');
      app.unmount();
    }
  });
}

test('a prompt the person dismissed does not come back by itself', async () => {
  const app = await afterFailedAction('download');
  app.requests[0].reject(LOST_ANSWERS['the answer took too long']());
  await settled();
  app.dismiss();
  app.emit('AutomaticScanSkipped');
  app.emit('SchedulesUpdated', required());
  app.emit('DepotMappingComplete', { success: false, status: 'failed' });
  app.render();
  await settled();
  assert.equal(app.requests.length, 1, 'a dismissed prompt is read again');
  assert.equal(app.state.visible, false);
});

test('a new action, a started run, a succeeded run and a new session each end the owed prompt', async () => {
  const ends = {
    'a new action': async (app) => {
      void app.download();
      app.action.resolve();
      await settled();
    },
    'a started run': (app) => app.emit('DepotMappingStarted'),
    'a succeeded run': (app) =>
      app.emit('DepotMappingComplete', { success: true, status: 'completed' }),
    'a new session': (app) => app.resetSession()
  };
  for (const [name, end] of Object.entries(ends)) {
    const app = await afterFailedAction('download');
    await end(app);
    assert.equal(app.requests[0].signal.aborted, true, `${name}: the read goes on`);
    app.render();
    assert.equal(app.requests.length, 1, `${name}: the prompt is still owed`);
    app.requests[0].reject(LOST_ANSWERS['the answer took too long']());
    await settled();
    assert.equal(app.state.visible, false, name);
  }
});

test('an owed read that fails opens the prompt and shows no popup', async () => {
  for (const error of [
    new Error('Server unavailable'),
    new ApiError({ status: 502, kind: 'http', body: null, message: 'HTTP 502' })
  ]) {
    const app = await afterFailedAction('download');
    app.requests[0].reject(error);
    await settled();
    assert.equal(app.state.visible, true);
    assert.deepEqual(app.errors, []);
    app.unmount();
  }
});

test('a failed import completion event clears the download busy state while the request stays open', async () => {
  const app = await duringAction('download');
  app.emit('DepotMappingStarted');
  assert.equal(app.state.visible, false);
  app.emit('DepotMappingComplete', { success: false, status: 'failed' });
  app.requests.at(-1).resolve(required());
  await settled();
  assert.equal(app.state.visible, true);
  assert.equal(app.busy.action, null, 'download stayed busy after DepotMappingComplete failed');
  app.unmount();
});

test('dismissing the prompt stays dismissed after reload in the same session and opens in another session', async () => {
  const sessionStore = new MemoryStorage();
  const app = mount('authenticated', undefined, 'a', sessionStore);
  app.emit('AutomaticScanSkipped');
  app.requests[0].resolve(required());
  await settled();
  assert.equal(app.state.visible, true);
  app.dismiss();
  assert.equal(app.state.visible, false);

  app.setSession('b');
  app.emit('AutomaticScanSkipped');
  assert.equal(app.requests.length, 2, 'switching to session b did not check the full scan prompt');
  app.requests[1].resolve(required());
  await settled();
  assert.equal(app.state.visible, true, 'switching to session b left the prompt dismissed');
  app.unmount();

  const reloaded = mount('authenticated', undefined, 'a', sessionStore);
  reloaded.emit('AutomaticScanSkipped');
  assert.equal(reloaded.requests.length, 0, 'reloading session a lost the dismissal');
  assert.equal(reloaded.state.visible, false);
  reloaded.unmount();
});

test('a skipped scan whose schedule read runs out opens nothing', async () => {
  const app = mount();
  app.emit('AutomaticScanSkipped');
  app.requests[0].reject(LOST_ANSWERS['the answer took too long']());
  await settled();
  assert.equal(app.state.visible, false);
  assert.equal(app.errors[0][2].silent, true);
});

test("the owed read ends by its own limit, or with the page, on the app's api", async (t) => {
  const { timeouts, controllers } = stubTimeout(t);
  const reads = [];
  t.mock.method(
    globalThis,
    'fetch',
    (_url, { signal }) =>
      new Promise((_resolve, reject) => {
        reads.push(signal);
        signal.addEventListener('abort', () => reject(signal.reason));
      })
  );
  const { any } = AbortSignal;
  const api = await loadApi('full-scan-prompt');
  const getSchedules = (signal) => api.getSchedules(signal);
  try {
    for (const browser of ['with AbortSignal.any', 'without AbortSignal.any']) {
      if (browser.startsWith('without')) AbortSignal.any = undefined;
      timeouts.length = 0;
      controllers.length = 0;
      const app = await afterFailedAction('download', getSchedules);
      assert.deepEqual(timeouts, [30000], `${browser}: the limits of the read`);
      await quietConsole(async () => {
        controllers[0].abort(LOST_ANSWERS['the answer took too long']());
        await settled();
      });
      assert.equal(app.state.visible, true, `${browser}: the prompt stays away`);

      const closed = await afterFailedAction('download', getSchedules);
      closed.unmount();
      assert.equal(reads.at(-1).aborted, true, `${browser}: the read outlives the page`);
      assert.equal(reads.at(-1).reason.name, 'AbortError');
      await quietConsole(settled);
      assert.equal(closed.state.visible, false);
      assert.deepEqual(closed.errors, []);
    }
  } finally {
    AbortSignal.any = any;
  }
});

test('the start of a game scan waits 15 seconds for its answer', async (t) => {
  const { timeouts } = stubTimeout(t);
  t.mock.method(globalThis, 'fetch', async () => Response.json({ operationId: 'scan' }));
  await (await loadApi('game-scan-start')).startGameCacheDetection();
  assert.deepEqual(timeouts, [15000]);
});

test('unauthenticated sessions do not subscribe to the prompt events', () => {
  const app = mount('guest');
  app.emit('AutomaticScanSkipped');
  app.reopen();
  assert.equal(app.requests.length, 0);
});
