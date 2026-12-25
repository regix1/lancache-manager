import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { abortableHold, cachedOnCard, mountPanel } from './prefill-panel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * A change of platforms reads the library again, because a game can be complete in the cache for
 * Windows and not for Linux. Closing the game picker cancels the read that is on its way, and the
 * Games row still has to end on the cached count of the platforms now chosen.
 */

const BOTH = ['windows', 'linux'];

/**
 * One picked game that is current on Windows and lacks its Linux files. Every answer takes
 * `answerTurns` turns of the event loop, so a page can draw between two answers.
 */
const mountPicked = async (answerTurns = 0) => {
  const reads = { slow: false, held: [], library: 0 };
  const page = await mountPanel({
    signalR: {
      session: {
        id: 'session-1',
        status: 'Active',
        expiresAt: '2999-01-01T00:00:00Z',
        loginAttempt: null,
        maxConcurrentRuns: 1
      },
      hubConnection: { current: { state: 'Connected', invoke: async () => undefined } }
    },
    api: {
      getPrefillCachedApps: async () => {
        await turns(answerTurns);
        return [{ appId: '1' }];
      },
      getPrefillCacheStatus: async (_session, _appIds, _service, platforms, signal) => {
        if (reads.slow) {
          const read = abortableHold(signal);
          reads.held.push(read);
          await read.promise;
        }
        await turns(answerTurns);
        return {
          upToDateAppIds: platforms.includes('linux') ? [] : ['1'],
          outdatedAppIds: platforms.includes('linux') ? ['1'] : [],
          unknownAppIds: [],
          message: null
        };
      }
    },
    fetch: async (url) => {
      const library = String(url).endsWith('/games');
      if (library) reads.library += 1;
      await turns(answerTurns);
      return { ok: true, json: async () => (library ? [{ appId: '1', name: 'Game 1' }] : {}) };
    }
  });
  return { page, reads };
};

const CHANGES = {
  'on this page': async (page) => {
    page.propsOf('PrefillCommandButtons').onSelectedOSChange(BOTH);
    await page.settle();
    await page.answer(page.server.pending[0]);
  },
  'on another page': async (page) => {
    page.server.stored.operatingSystems = BOTH;
    await page.broadcast('PrefillDefaultsChanged');
  }
};

test('the Games row counts by the new platforms when the picker closes during the reload', async () => {
  const orders = ordersOf(['change', 'answer', 'open', 'close']).filter(
    (order) =>
      order.indexOf('change') < order.indexOf('answer') &&
      order.indexOf('open') < order.indexOf('close')
  );
  const wrong = [];
  for (const [where, change] of Object.entries(CHANGES)) {
    for (const order of orders) {
      const { page, reads } = await mountPicked();
      const steps = {
        change: async () => {
          reads.slow = true;
          await change(page);
          assert.ok(reads.held.length > 0, `${where}, ${order.join(', ')}: no reload began`);
        },
        answer: () => {
          reads.slow = false;
          for (const read of reads.held) read.resolve();
        },
        open: () => page.propsOf('PrefillCommandButtons').onCommandClick('select-apps'),
        close: () => page.propsOf('GameSelectionModal').onClose()
      };
      try {
        page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
        await page.settle();
        await page.propsOf('GameSelectionModal').onSave(['1']);
        await page.settle();
        // The picker closes itself once its save is stored.
        steps.close();
        await page.settle();
        assert.equal(page.propsOf('GameSelectionModal').opened, false);
        assert.equal(cachedOnCard(page), 1, 'the game is not cached on Windows');

        for (const step of order) {
          // The click that opens the picker answers only after its read, which can be a held one.
          const done = steps[step]();
          if (step === 'change') await done;
          await page.settle();
        }

        const shown = cachedOnCard(page);
        if (shown !== 0) {
          wrong.push(
            `platforms changed ${where}, ${order.join(', ')}: the Games row still counts ${shown} ` +
              'game as cached, which has no Linux files'
          );
        }
      } finally {
        page.unmount();
      }
    }
  }

  assert.equal(orders.length, 6);
  assert.deepEqual(wrong, []);
});

test('two reload requests during one reload read the library twice and then stop', async () => {
  const platforms = (operatingSystems) => async (page) => {
    page.server.stored.operatingSystems = operatingSystems;
    await page.broadcast('PrefillDefaultsChanged');
  };
  const cacheEvent = (page) => page.broadcast('PrefillCacheChanged');
  // The two requests, and the cached count of the platforms chosen at the end.
  const requests = {
    'two cache events': [[cacheEvent, cacheEvent], 1],
    'two platform changes': [[platforms(BOTH), platforms(['windows'])], 1],
    'a platform change, then a cache event': [[platforms(BOTH), cacheEvent], 0],
    'a cache event, then a platform change': [[cacheEvent, platforms(BOTH)], 0]
  };
  const wrong = [];
  for (const [name, [asks, cached]] of Object.entries(requests)) {
    for (const pickerOpen of [false, true]) {
      const { page, reads } = await mountPicked(3);
      const settleLong = async () => {
        for (let pass = 0; pass < 10; pass += 1) await page.settle();
      };
      try {
        page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
        await settleLong();
        await page.propsOf('GameSelectionModal').onSave(['1']);
        await settleLong();
        if (pickerOpen) {
          page.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
          await settleLong();
        }
        assert.equal(cachedOnCard(page), 1, 'the game is not cached on Windows');
        const before = reads.library;

        reads.slow = true;
        for (const ask of asks) {
          await ask(page);
          await settleLong();
          assert.equal(reads.held.length, 1, `${name}: the first reload is not the one on its way`);
        }
        reads.slow = false;
        reads.held[0].resolve();
        await settleLong();

        const read = reads.library - before;
        const shown = cachedOnCard(page);
        if (read !== 2 || shown !== cached) {
          wrong.push(
            `${name}, picker ${pickerOpen ? 'open' : 'closed'}: ${read} library reads instead of 2, ` +
              `and the Games row counts ${shown} cached instead of ${cached}`
          );
        }
      } finally {
        page.unmount();
      }
    }
  }

  assert.deepEqual(wrong, []);
});
