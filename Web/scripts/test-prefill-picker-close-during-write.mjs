import assert from 'node:assert/strict';
import test from 'node:test';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * The game picker sends two writes: "Clear all cached" and "Save selection". The person can close
 * the picker while either is still on the server. Closing the picker only closes a dialog: the
 * write still lands, so the page must still apply its answer (the cached badges, the selection a
 * later Prefill sends, the error it reports), and must keep Clear all busy until the clear answers.
 */

const LIBRARY = [
  { appId: '10', name: 'Portal 2' },
  { appId: '20', name: 'Half-Life 2' }
];

const ACTIVE_SESSION = {
  session: {
    id: 'session-1',
    status: 'Active',
    expiresAt: new Date(Date.now() + 3600000).toISOString(),
    loginAttempt: null,
    maxConcurrentRuns: 1
  },
  hubConnection: { current: { invoke: async () => undefined } }
};

const answered = { ok: true, status: 200, json: async () => ({}) };

/**
 * The Prefill page with one Steam session, a two-game library with Portal 2 cached, and the clear
 * and every selection save held until the test answers them.
 */
const mountPicker = async () => {
  const clear = deferred();
  const saves = [];
  let cachedOnServer = [{ appId: '10' }];
  const panel = await mountPanel({
    signalR: ACTIVE_SESSION,
    fetch: async (url) => {
      if (String(url).endsWith('/games')) return { ok: true, json: async () => LIBRARY };
      if (String(url).endsWith('/selected-apps')) {
        const save = deferred();
        saves.push(save);
        return save.promise;
      }
      return answered;
    },
    api: {
      getPrefillCachedApps: () => Promise.resolve(structuredClone(cachedOnServer)),
      getPrefillCacheStatus: () => Promise.resolve({ outdatedAppIds: [], unknownAppIds: [] }),
      clearAllPrefillCache: () => clear.promise
    }
  });
  const openPicker = async () => {
    await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await panel.settle();
    assert.equal(panel.propsOf('GameSelectionModal').opened, true, 'the picker did not open');
  };
  return {
    panel,
    clear,
    saves,
    openPicker,
    /** The server clears every cached row, then answers the clear. */
    clearOnServer: () => {
      cachedOnServer = [];
      clear.resolve(undefined);
    }
  };
};

/** Whether the page told the person about a failure since `logsBefore` and `notifiedBefore`. */
const reportedFailure = (panel, logsBefore, notifiedBefore) =>
  panel.notified.length > notifiedBefore ||
  panel.logs.slice(logsBefore).some((entry) => entry.type === 'error');

test('a clear or selection save the person closed the game picker during still reaches the page', async () => {
  const wrong = [];

  for (const member of ['clear answered', 'clear refused', 'save answered', 'save refused']) {
    for (const order of ordersOf(['answerWrite', 'closePicker'])) {
      const { panel, clear, saves, openPicker, clearOnServer } = await mountPicker();
      const name = `${member}, ${order.join(' -> ')}`;

      try {
        await openPicker();
        assert.deepEqual(panel.propsOf('GameSelectionModal').cachedAppIds, ['10']);

        if (member.startsWith('save')) {
          // The person already saved Portal 2 alone, and that save answered.
          const first = panel.propsOf('GameSelectionModal').onSave(['10']);
          await panel.settle();
          saves[0].resolve(answered);
          await first;
          await panel.settle();
          await openPicker();
        }

        const logsBefore = panel.logs.length;
        const notifiedBefore = panel.notified.length;
        const writing = member.startsWith('clear')
          ? panel.propsOf('GameSelectionModal').onClearAllCache()
          : panel.propsOf('GameSelectionModal').onSave(['10', '20']);
        await panel.settle();

        // A refused clear is reported in the picker while it is open, in a popup after it closed.
        let shownInPicker = false;
        for (const step of order) {
          if (step === 'closePicker') {
            const { onClose, clearCacheError } = panel.propsOf('GameSelectionModal');
            shownInPicker = clearCacheError?.text === 'refused';
            onClose();
          } else if (member === 'clear answered') {
            clearOnServer();
          } else if (member === 'clear refused') {
            clear.reject(new Error('refused'));
          } else if (member === 'save answered') {
            saves[1].resolve(answered);
          } else {
            saves[1].reject(new Error('refused'));
          }
          if (step === 'answerWrite') await writing.catch(() => undefined);
          await panel.settle();
        }

        if (member.endsWith('refused')) {
          const reported = reportedFailure(panel, logsBefore, notifiedBefore);
          if (!reported && !shownInPicker) {
            wrong.push(
              `${name}: the ${member.split(' ')[0]} failed and the page told the person nothing`
            );
          }
          if (reported && shownInPicker) wrong.push(`${name}: the failure is reported twice`);
        } else if (member === 'clear answered') {
          if (
            !panel.logs
              .slice(logsBefore)
              .some((entry) => entry.message === 'prefill.log.clearedAllFromCache')
          ) {
            wrong.push(`${name}: the activity log never says the cache was cleared`);
          }
          // The socket is down, so no PrefillCacheChanged arrives; the person opens the picker again.
          await openPicker();
          const shown = panel.propsOf('GameSelectionModal').cachedAppIds;
          if (shown.length > 0) {
            wrong.push(
              `${name}: the reopened picker shows ${JSON.stringify(shown)} as cached after the cache was cleared`
            );
          }
        } else {
          // The person clicks "Prefill selected" and confirms.
          const requestsBefore = panel.server.requests.length;
          panel.propsOf('PrefillCommandButtons').onCommandClick('prefill');
          await panel.settle();
          panel.propsOf('ConfirmationModal').onConfirm();
          await panel.settle();
          const start = panel.server.requests
            .slice(requestsBefore)
            .find((request) => request.body?.appIds);
          const sent = start ? JSON.stringify(start.body.appIds) : 'no Start';
          if (sent !== JSON.stringify(['10', '20'])) {
            wrong.push(
              `${name}: the server stored ["10","20"], but Prefill selected sends ${sent}`
            );
          }
        }
      } finally {
        panel.unmount();
      }
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `closing the game picker threw away the answer of a write that still landed: ${wrong.join('; ')}`
  );
});

test('a reopened game picker keeps Clear all busy while the clear sent before the close is still out', async () => {
  const wrong = [];

  for (const outcome of ['answered', 'refused']) {
    const orders = ordersOf(['answerClear', 'closePicker', 'reopenPicker']).filter(
      (order) => order.indexOf('closePicker') < order.indexOf('reopenPicker')
    );
    for (const order of orders) {
      const { panel, clear, openPicker, clearOnServer } = await mountPicker();
      const name = `${outcome}, ${order.join(' -> ')}`;

      try {
        await openPicker();
        const clearing = panel.propsOf('GameSelectionModal').onClearAllCache();
        await panel.settle();
        assert.equal(
          panel.propsOf('GameSelectionModal').isClearingAllCache,
          true,
          'the clear did not start, so this case proves nothing'
        );

        let clearOut = true;
        for (const step of order) {
          if (step === 'answerClear') {
            if (outcome === 'answered') clearOnServer();
            else clear.reject(new Error('refused'));
            await clearing.catch(() => undefined);
            clearOut = false;
          } else if (step === 'closePicker') {
            panel.propsOf('GameSelectionModal').onClose();
          } else {
            await openPicker();
            const busy = panel.propsOf('GameSelectionModal').isClearingAllCache;
            if (busy !== clearOut) {
              wrong.push(
                `${name}: the reopened picker shows Clear all ${busy ? 'busy' : 'ready'} while the clear is ${clearOut ? 'still out' : 'answered'}`
              );
            }
          }
          await panel.settle();
        }
      } finally {
        panel.unmount();
      }
    }
  }

  assert.deepEqual(
    wrong,
    [],
    `a second Clear all can be sent while the first is still on the server: ${wrong.join('; ')}`
  );
});
