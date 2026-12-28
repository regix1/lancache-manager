import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole } from './component-hooks.mjs';
import { ask, deferred, openTabOn } from './login-hook-drivers.mjs';
import { refusedChange } from './lost-answers.mjs';
import {
  hubServer,
  leavePage,
  mountPage,
  RUN_ID,
  runningRun,
  runningSession,
  sessionNamed
} from './prefill-page.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { cardOn, containersOn, importedFrom, steamContainer } from './scheduled-containers.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A change of the Prefill page or of an always-on container whose request gets no answer in time may
 * still go through on the server. The page then says so, and what it shows follows the server once the
 * change shows: the picks and their size name the same games, and the "did not answer" text leaves.
 * The translator returns keys.
 */

const PANEL = 'src/components/features/prefill/PrefillPanel.tsx';
const NO_ANSWER = 'common.errors.changeNoAnswer';
const noAnswer = () => new DOMException('The operation timed out.', 'TimeoutError');

const SIZES = { 10: 530, 20: 530, 30: 7000 };

/**
 * The page with games 10 and 20 saved and a save of game 30 on its way. The stand-in daemon keeps the
 * picks and sizes the ones it keeps; `store` and `lose` are the two ends of the second save.
 */
const savingPicks = async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const daemon = { picks: [] };
  const answer = deferred();
  let saves = 0;
  const panel = await mountPanel({
    signalR: {
      session: sessionNamed('session-1', 'Active'),
      hubConnection: {
        current: {
          state: 'Connected',
          invoke: async () => ({
            totalDownloadSize: daemon.picks.reduce((total, appId) => total + SIZES[appId], 0),
            apps: daemon.picks.map((appId) => ({
              appId,
              name: `Game ${appId}`,
              downloadSize: SIZES[appId],
              isUpToDate: false
            }))
          })
        }
      }
    },
    api: {
      getJsonFetchOptions: (body, options) => ({ ...options, body: JSON.stringify(body) }),
      getPrefillCachedApps: async () => []
    },
    fetch: async (url, options = {}) => {
      if (!String(url).endsWith('/selected-apps')) return { ok: true, json: async () => [] };
      if (options.method !== 'POST')
        return { ok: true, json: async () => ({ appIds: daemon.picks }) };
      saves += 1;
      if (saves === 2) return answer.promise;
      daemon.picks = JSON.parse(options.body).appIds;
      return { ok: true, json: async () => ({}) };
    }
  });
  t.after(panel.unmount);
  /** Lets every size read that waits on a timer run. */
  const readSizes = async () => {
    for (let pass = 0; pass < 4; pass += 1) {
      t.mock.timers.tick(5000);
      await panel.settle();
    }
  };
  const picker = () => panel.propsOf('GameSelectionModal');
  panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
  await panel.settle();
  await picker().onSave(['10', '20']);
  await readSizes();
  panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
  await panel.settle();
  const saving = picker()
    .onSave(['30'])
    .catch(() => undefined);
  return {
    panel,
    daemon,
    readSizes,
    steps: {
      'the daemon stores the picks': async () => {
        daemon.picks = ['30'];
      },
      'the answer runs out of time': async () => {
        answer.reject(noAnswer());
        await saving;
      },
      'the picker is closed': async () => picker().onClose()
    }
  };
};

/** What makes the page read the size again. */
const SIZE_READS = {
  'the hub reconnects': async ({ panel }) => {
    panel.signalR.isConnected = false;
    await panel.settle();
    panel.signalR.isConnected = true;
    await panel.settle();
  },
  'another platform is picked': async ({ panel }) => {
    panel.propsOf('PrefillCommandButtons').onSelectedOSChange(['linux']);
    await panel.settle();
  }
};

test('picks whose save got no answer read as the server keeps them, with the size of the same games', async (t) => {
  const failures = [];
  const steps = [
    'the daemon stores the picks',
    'the answer runs out of time',
    'the picker is closed'
  ];
  for (const order of [...ordersOf(steps), steps.slice(1)])
    for (const [read, trigger] of Object.entries(SIZE_READS))
      await t.test(`${order.join(', ')}, ${read}`, async (inner) => {
        const page = await savingPicks(inner);
        for (const step of order) {
          await page.steps[step]();
          await page.panel.settle();
        }
        await trigger(page);
        await page.readSizes();
        const card = page.panel.propsOf('PrefillCommandButtons');
        const shown = {
          picks: card.selectedAppIds,
          sized: (card.estimatedSize.apps ?? []).map((app) => app.appId)
        };
        if (
          shown.picks.join() !== page.daemon.picks.join() ||
          shown.sized.join() !== page.daemon.picks.join()
        )
          failures.push(
            `${order.join(', ')}, ${read}: the page names games ${shown.picks} with the size of games ${shown.sized}, the server keeps ${page.daemon.picks}`
          );
      });
  assert.deepEqual(failures, [], failures.join('\n'));
});

/** The buttons of a run card, each with the request it sends. */
const RUN_ACTIONS = {
  Cancel: { method: 'cancelPrefill', request: 'cancelRun', recovering: false },
  End: { method: 'endReconnectingRun', request: 'endRun', recovering: true }
};

test('the no-answer text leaves a run card once the run has ended', async (t) => {
  const failures = [];
  for (const [button, { method, request, recovering }] of Object.entries(RUN_ACTIONS))
    for (const order of ordersOf(['the answer runs out of time', 'the run ends']))
      for (const state of ['canceled', 'completed', 'failed']) {
        const run = { ...runningRun(), recovering };
        let listed = [run];
        t.mock.method(globalThis, 'fetch', async () => listed);
        const answer = deferred();
        const page = await mountPage({
          ...hubServer({ listed: [{ ...runningSession(), runs: listed }] }),
          [request]: () => answer.promise
        });
        const panel = await mountPanel({ signalR: page.shown });
        const settle = async () => {
          await page.settle();
          Object.assign(panel.signalR, page.shown);
          await panel.settle();
        };
        const steps = {
          'the answer runs out of time': async (clicked) => {
            answer.reject(noAnswer());
            await clicked;
          },
          'the run ends': async () => {
            listed = [
              { ...run, recovering: false, snapshot: { ...run.snapshot, sequence: 2, state } }
            ];
            await page.shown.refreshRuns();
          }
        };
        try {
          await quietConsole(async () => {
            const clicked = page.shown[method](RUN_ID);
            await settle();
            for (const step of order) {
              await steps[step](clicked);
              await settle();
              if (step === order[0] && step === 'the answer runs out of time')
                assert.equal(
                  panel.propsOf('PrefillProgressCard').error,
                  NO_ANSWER,
                  `${button}: the card of a run still going does not say that no answer came`
                );
            }
          });
          const card = panel.propsOf('PrefillProgressCard');
          assert.equal(card.run.snapshot.state, state);
          if (card.error) failures.push(`${button}, ${order.join(', ')}, ${state}: ${card.error}`);
        } finally {
          panel.unmount();
          leavePage(page);
        }
      }
  assert.deepEqual(failures, [], `a run that has ended still shows:\n${failures.join('\n')}`);
});

test('the no-answer text of a Logout leaves the card once the account shows as signed out', async (t) => {
  const failures = [];
  const signedIn = { ...steamContainer('session'), isAuthenticated: true };
  for (const order of ordersOf(['the answer runs out of time', 'the list shows the sign-out']))
    await t.test(order.join(', '), async (inner) => {
      const card = containersOn(await openTabOn(inner), signedIn);
      inner.after(card.unmount);
      const answer = deferred();
      card.api.logoutPersistentPrefillContainer = () => answer.promise;
      let state = await card.settle();
      const leaving = state.handleLogoutPersistent('steam');
      state = await card.settle();
      for (const step of order) {
        if (step === 'the answer runs out of time') {
          answer.reject(noAnswer());
          await leaving;
          state = await card.settle();
          if (step === order[0]) assert.equal(state.errors.steam, NO_ANSWER);
        } else state = await card.reload(state, [{ ...signedIn, isAuthenticated: false }]);
      }
      state = await card.settle();
      if (state.errors.steam) failures.push(`${order.join(', ')}: ${state.errors.steam}`);
    });
  assert.deepEqual(failures, [], `a signed-out account still shows:\n${failures.join('\n')}`);
});

test('the container card calls a Logout failed when it was refused, and not when no answer came', async (t) => {
  const FAILED = 'management.schedules.services.scheduledPrefill.config.persistentContainer.error';
  for (const [failure, text] of [
    [noAnswer, NO_ANSWER],
    [refusedChange, FAILED]
  ]) {
    const flow = await openTabOn(t);
    const containers = containersOn(flow, { ...steamContainer('session'), isAuthenticated: true });
    t.after(containers.unmount);
    containers.api.logoutPersistentPrefillContainer = () => Promise.reject(failure());
    let state = await containers.settle();
    await state.handleLogoutPersistent('steam');
    state = await containers.settle();
    const { untitledAlerts } = cardOn(flow)({ actionError: state.failures.steam });
    assert.deepEqual(
      untitledAlerts.map((alert) => alert.props.children),
      [text]
    );
  }
});

/**
 * The schedules' activity window with one run going: `list` sets what the server lists of that run,
 * `read` reads that list, `click` presses Cancel or End and ends its request with `error`, and `error`
 * is the text the window draws on the run.
 */
const windowWithRun = async (t, fields = {}) => {
  let run = { ...runningRun(), sessionId: 'session', ...fields };
  const container = () => ({ ...steamContainer('session'), isAuthenticated: true, runs: [run] });
  const card = containersOn(await openTabOn(t), container());
  t.after(card.unmount);
  let reads = 0;
  card.api.getPersistentPrefillContainers = async () => {
    reads += 1;
    return [container()];
  };
  let state = await card.settle();
  return {
    list: (next) => {
      run = { ...run, ...next, snapshot: { ...run.snapshot, ...next.snapshot } };
    },
    read: async () => {
      await state.loadPersistentContainers();
      state = await card.settle();
    },
    click: async (button, error, meanwhile = () => undefined) => {
      const answer = deferred();
      const [request, handler] = {
        Cancel: ['cancelPersistentPrefill', 'handleCancelPersistentDownload'],
        End: ['endReconnectingPersistentRun', 'handleEndReconnectingRun']
      }[button];
      card.api[request] = () => answer.promise;
      const clicked = state[handler]('steam', RUN_ID);
      state = await card.settle();
      meanwhile();
      if (error) answer.reject(error);
      else answer.resolve();
      await clicked;
      state = await card.settle();
    },
    reads: () => reads,
    run: () => state.persistentContainers[0].runs[0],
    error: () => state.runErrors[RUN_ID]?.text ?? null
  };
};

test('the no-answer text of a cancel leaves the activity window once the server shows the cancel or the end', async (t) => {
  for (const shown of [
    { cancelRequested: true },
    { snapshot: { sequence: 2, state: 'completed' } }
  ]) {
    const activity = await windowWithRun(t);
    await activity.click('Cancel', noAnswer());
    assert.equal(activity.error(), NO_ANSWER);
    await activity.read();
    assert.equal(activity.error(), NO_ANSWER, 'a list without the cancel took the text away');
    activity.list(shown);
    await activity.read();
    assert.equal(activity.error(), null, JSON.stringify(shown));
  }
});

test('the no-answer text of a cancel the server had accepted leaves the activity window by itself', async (t) => {
  const activity = await windowWithRun(t);
  const reads = activity.reads();
  await activity.click('Cancel', noAnswer(), () => activity.list({ cancelRequested: true }));
  assert.equal(activity.reads(), reads + 1, 'the containers were not read once after the limit');
  assert.equal(activity.run().cancelRequested, true);
  assert.equal(activity.error(), null);
});

test('the text of a refused cancel stays in the activity window beside a cancel from elsewhere', async (t) => {
  for (const clicks of [[new Error('refused')], [noAnswer(), new Error('refused')]]) {
    const activity = await windowWithRun(t);
    for (const error of clicks) await activity.click('Cancel', error);
    const text = activity.error();
    assert.notEqual(text, null);
    assert.notEqual(text, NO_ANSWER);
    activity.list({ cancelRequested: true });
    await activity.read();
    assert.equal(activity.error(), text);
  }
});

test('the no-answer text of an End stays in the activity window beside Canceling until an End is answered', async (t) => {
  for (const buttons of [['End'], ['Cancel', 'End']]) {
    const activity = await windowWithRun(t, { recovering: true });
    for (const button of buttons) await activity.click(button, noAnswer());
    activity.list({ cancelRequested: true });
    await activity.read();
    assert.equal(activity.run().cancelRequested, true);
    assert.equal(activity.error(), NO_ANSWER, `${buttons.join(', ')}: the text of the End left`);
    await activity.click('End', null);
    assert.equal(activity.error(), null);
  }
});

test('a sign-in cancel without an answer says that no answer came, on the Prefill page and on a container card', async (t) => {
  const shown = {};
  const prompts = { steam: '2fa', epic: 'authorization-url', xbox: 'device-code' };
  for (const [serviceId, prompt] of Object.entries(prompts))
    for (const sessionType of ['admin', 'guest'])
      await t.test(`${serviceId} page, ${sessionType}`, async (inner) => {
        const platform = serviceId[0].toUpperCase() + serviceId.slice(1);
        const flow = await openTabOn(inner);
        const signIn = await flow.sessionDriver(platform, 'session-1');
        signIn.prompt(ask('code', prompt, { sessionId: 'session-1' }));
        flow.cancel = async () => {
          throw noAnswer();
        };
        const panel = await mountPanel({
          serviceId,
          auth: { isAdmin: sessionType === 'admin', sessionType },
          signalR: { session: sessionNamed('session-1', 'Active'), isLoggedIn: false },
          bindings: {
            ...importedFrom(PANEL, flow.store),
            [`usePersistent${platform}Auth`]: () => signIn.render()
          }
        });
        inner.after(panel.unmount);
        panel.propsOf(`${platform}AuthModal`).onCancelLogin();
        await panel.settle();
        assert.equal(signIn.sent('cancel').length, 1, 'the cancel was not sent');
        shown[`${serviceId} page, ${sessionType}`] = [
          ...panel.notified,
          ...panel.logs.filter(({ type }) => type === 'error').map(({ message }) => message)
        ];
      });
  await t.test('container card', async (inner) => {
    const flow = await openTabOn(inner);
    await flow.start();
    flow.cancel = async () => {
      throw noAnswer();
    };
    const card = containersOn(flow, steamContainer('session'));
    inner.after(card.unmount);
    let state = await card.settle();
    await state.handleLogoutPersistent('steam');
    state = await card.settle();
    // The account was signed out all along, so a later list does not say that the cancel went through.
    state = await card.reload(state, [steamContainer('session')]);
    shown['container card'] = [state.errors.steam];
  });
  assert.deepEqual(
    shown,
    Object.fromEntries(
      Object.keys(shown).map((place) => [
        place,
        [place.endsWith(', admin') ? 'common.notifications.cancelPrefillLogin' : NO_ANSWER]
      ])
    )
  );
  assert.equal(Object.keys(shown).length, 7);
});
