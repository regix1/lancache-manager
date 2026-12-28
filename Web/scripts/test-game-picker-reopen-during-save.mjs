import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, withStubs } from './component-tree.mjs';
import { changeFailure, failedWith, isUnansweredError } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { mountPanel } from './prefill-panel.mjs';
import { compileToUrl, make } from './transpile-module.mjs';
import { sameStoredValue } from '../src/components/features/user/preferenceDraftUtils.ts';

const MODAL = 'src/components/features/prefill/GameSelectionModal.tsx';
const { CACHE_REASON_KEYS } = await import(
  await compileToUrl('../src/components/features/prefill/cacheStatus.ts')
);
const { resolveCacheStatus } = await import(
  await compileToUrl('../src/components/features/prefill/cachedApps.ts')
);
const { shownGameName } = await import(await compileToUrl('../src/utils/shownGameName.ts'));

const GAMES = [
  { appId: '1', name: 'Alpha' },
  { appId: '2', name: 'Beta' },
  { appId: '3', name: 'Gamma' }
];

function Modal({ opened, children }) {
  return opened ? React.createElement('div', null, children) : null;
}

function Button({ children, ...props }) {
  return React.createElement('button', props, children);
}

function ConfirmationModal() {
  return null;
}

function Alert() {
  return null;
}

/**
 * The picker, drawn as a browser draws it. A state set by a layout effect is drawn again before
 * anyone can click. A plain effect runs only after that, so a click can come before it. `firstDraw`
 * returns the first draw a person can click on, and `render` the draw once every effect has run.
 * `popups` lists the app-wide error popups the picker raised.
 */
const mountPicker = (onSave, onClose = () => undefined) => {
  const popups = [];
  const { hooks: store, draw, unmount } = hookStore();
  let stale = false;
  const plainEffects = [];
  const runPlainEffects = () => {
    for (const run of plainEffects.splice(0)) run();
  };
  const hooks = {
    ...store,
    useState: (initial) => {
      const [value, set] = store.useState(initial);
      return [
        value,
        (next) => {
          stale = true;
          set(next);
        }
      ];
    },
    useEffect: (effect, deps) =>
      store.useEffect(() => {
        let cleanup;
        plainEffects.push(() => {
          cleanup = effect();
        });
        return () => cleanup?.();
      }, deps)
  };
  const Picker = make(
    MODAL,
    'GameSelectionModal',
    withStubs(MODAL, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useErrorHandler: () => ({
        notifyError: (...popup) => {
          if (!popup[2]?.silent) popups.push([popup[0], popup[1]]);
        }
      }),
      Alert,
      Modal,
      Button,
      ConfirmationModal,
      noAutofill: {},
      formatBytes: (bytes) => String(bytes),
      isUnansweredError,
      changeFailure,
      failedWith,
      CACHE_REASON_KEYS,
      resolveCacheStatus,
      sameStoredValue,
      shownGameName
    })
  );
  const firstDraw = (props) => {
    let drawn;
    do {
      // React runs the plain effects still waiting before it draws again.
      runPlainEffects();
      stale = false;
      drawn = draw(() =>
        Picker({
          serviceId: 'steam',
          games: GAMES,
          onSave,
          onClose,
          ...props
        })
      );
    } while (stale);
    return elementsIn(drawn);
  };
  const render = (props) => {
    let tree = firstDraw(props);
    runPlainEffects();
    while (stale) {
      tree = firstDraw(props);
      runPlainEffects();
    }
    return tree;
  };
  return { firstDraw, render, unmount, popups };
};

const gameRow = (tree, appId) =>
  tree.find((element) => element.props['data-game-app-id'] === appId);

const sortedIds = (ids) => [...ids].sort();

/**
 * Reopening the game picker while a save is still out must carry the stored selection once it lands,
 * keeping any additions or removals made after reopening and moving the discard baseline with it.
 * Save works again on the very draw that brings the stored selection, so it is pressed there.
 */
test('reopened game picker applies the parent selection update once an earlier save finishes', async () => {
  const scenarios = [
    { name: 'no edit after reopen', editAfterReopen: null, expected: ['1', '2'] },
    { name: 'added a game after reopen', editAfterReopen: '3', expected: ['1', '2', '3'] },
    { name: 'removed a game after reopen', editAfterReopen: '1', expected: ['2'] }
  ];

  const failures = [];
  for (const scenario of scenarios) {
    const firstSave = deferred();
    const savedCalls = [];
    const picker = mountPicker((ids) => {
      savedCalls.push(ids);
      return savedCalls.length === 1 ? firstSave.promise : Promise.resolve();
    });
    try {
      let selected = ['1'];
      let tree = picker.render({ opened: true, selectedAppIds: selected });
      gameRow(tree, '2').props.onClick();
      tree = picker.render({ opened: true, selectedAppIds: selected });

      const firstSaveClick = buttonLabeled(
        tree,
        'prefill.gameSelection.saveSelection'
      ).props.onClick();
      await turns(4);
      assert.deepEqual(sortedIds(savedCalls[0]), ['1', '2'], `${scenario.name}: first save`);

      picker.render({ opened: false, selectedAppIds: selected });
      tree = picker.render({ opened: true, selectedAppIds: selected });

      if (scenario.editAfterReopen !== null) {
        gameRow(tree, scenario.editAfterReopen).props.onClick();
        tree = picker.render({ opened: true, selectedAppIds: selected });
      }

      selected = ['1', '2'];
      firstSave.resolve(undefined);
      await firstSaveClick;
      await turns(4);
      tree = picker.firstDraw({ opened: true, selectedAppIds: selected });

      await buttonLabeled(tree, 'prefill.gameSelection.saveSelection').props.onClick();
      await turns(4);

      assert.equal(savedCalls.length, 2, `${scenario.name}: second save did not run`);
      const actual = sortedIds(savedCalls[1]);
      if (JSON.stringify(actual) !== JSON.stringify(scenario.expected)) {
        failures.push(
          `${scenario.name}: second save posted ${JSON.stringify(actual)}, expected ${JSON.stringify(scenario.expected)}`
        );
      }
    } finally {
      picker.unmount();
    }
  }

  for (const moment of ['firstDraw', 'render']) {
    let closed = 0;
    const discardPicker = mountPicker(
      async () => undefined,
      () => {
        closed += 1;
      }
    );
    try {
      discardPicker.render({ opened: true, selectedAppIds: ['1'], confirmDiscard: true });
      const stored = { opened: true, selectedAppIds: ['1', '2'], confirmDiscard: true };
      const tree = discardPicker[moment](stored);
      const modal = tree.find((element) => element.type === Modal);
      assert.ok(modal, 'expected open Modal');
      modal.props.onClose();
      const afterCancel = discardPicker.render(stored);
      const discardModal = afterCancel.find((element) => element.type === ConfirmationModal);
      if (closed !== 1 || discardModal?.props.opened === true) {
        failures.push(
          `discard baseline on ${moment}: expected dismiss to close without prompting (closed=${closed}, promptOpened=${discardModal?.props.opened})`
        );
      }
    } finally {
      discardPicker.unmount();
    }
  }

  assert.deepEqual(failures, [], failures.join('\n'));
});

const SAVE = 'prefill.gameSelection.saveSelection';

const pickedIn = (tree) =>
  GAMES.map(({ appId }) => appId).filter((appId) => gameRow(tree, appId).props['aria-pressed']);

/**
 * The picker, open with game 1 stored and game 2 picked, and a save of both on its way. The host
 * hands in the stored picks right before the answer or only after it, as `hostFirst` says.
 */
const savingPicker = async (hostFirst) => {
  const saves = [];
  let selectedAppIds = ['1'];
  let closed = 0;
  const picker = mountPicker(
    (appIds) => {
      const answer = deferred();
      saves.push({ appIds, answer });
      return answer.promise;
    },
    () => {
      closed += 1;
    }
  );
  const drawn = (opened = true) => picker.render({ opened, selectedAppIds });
  const toggle = (appId) => {
    gameRow(drawn(), appId).props.onClick();
    drawn();
  };
  let saving;
  const save = async () => {
    saving = buttonLabeled(drawn(), SAVE).props.onClick();
    await turns(2);
  };
  drawn();
  toggle('2');
  await save();
  return {
    picker,
    saves,
    drawn,
    toggle,
    save,
    closed: () => closed,
    alert: () => drawn().find((element) => element.type === Alert),
    store: async () => {
      const { appIds, answer } = saves.at(-1);
      if (hostFirst) {
        selectedAppIds = appIds;
        drawn();
      }
      answer.resolve(undefined);
      await saving;
      selectedAppIds = appIds;
      drawn();
    },
    fail: async (error) => {
      saves.at(-1).answer.reject(error);
      await saving;
    }
  };
};

test('a game picked or removed while the selection is being saved stays, and the next Save sends it', async () => {
  for (const hostFirst of [true, false]) {
    for (const [name, clicked, expected] of [
      ['nothing clicked', null, null],
      ['a game added', '3', ['1', '2', '3']],
      ['a new pick removed', '2', ['1']],
      ['a stored pick removed', '1', ['2']]
    ]) {
      const label = `${name}, stored picks ${hostFirst ? 'before' : 'after'} the answer`;
      const page = await savingPicker(hostFirst);
      try {
        if (clicked) page.toggle(clicked);
        await page.store();
        assert.deepEqual(sortedIds(page.saves[0].appIds), ['1', '2'], label);
        assert.equal(page.closed(), clicked ? 0 : 1, `${label}: times closed after the first save`);
        if (!clicked) continue;

        assert.deepEqual(pickedIn(page.drawn()), expected, `${label}: picks on screen`);
        const button = buttonLabeled(page.drawn(), SAVE);
        assert.equal(Boolean(button.props['aria-disabled']), false, `${label}: Save is off`);
        await page.save();
        await page.store();
        assert.deepEqual(sortedIds(page.saves[1].appIds), expected, `${label}: second save`);
        assert.equal(page.closed(), 1, `${label}: times closed after the second save`);
      } finally {
        page.picker.unmount();
      }
    }
  }
});

test('a failed selection save keeps the picks and shows its error inside the picker', async () => {
  const lost = new DOMException('The operation timed out.', 'TimeoutError');
  for (const [name, error, title, text] of [
    ['refused', new Error('no session'), 'prefill.errors.saveSelectionFailed', 'no session'],
    ['no answer', lost, undefined, 'common.errors.changeNoAnswer']
  ]) {
    const page = await savingPicker(true);
    try {
      page.toggle('3');
      await page.fail(error);
      const first = page.alert();
      assert.equal(first?.props.children, text, `${name}: the picker shows no reason`);
      assert.equal(first.props.title, title, name);
      assert.deepEqual(pickedIn(page.drawn()), ['1', '2', '3'], `${name}: picks on screen`);
      assert.equal(page.closed(), 0, name);
      assert.deepEqual(page.picker.popups, [], `${name}: a popup repeats the error`);

      await page.save();
      assert.ok(page.alert(), `${name}: the error left at the click`);
      await page.fail(error);
      assert.notEqual(page.alert().key, first.key, `${name}: the second failure is not announced`);

      await page.save();
      await page.store();
      assert.equal(page.alert(), undefined, `${name}: the error stays after a stored save`);
      assert.equal(page.closed(), 1, name);
    } finally {
      page.picker.unmount();
    }

    const left = await savingPicker(true);
    try {
      left.drawn(false);
      await left.fail(error);
      assert.deepEqual(
        left.picker.popups,
        [
          name === 'no answer'
            ? ['prefill.gameSelection.title', 'common.errors.changeNoAnswer']
            : ['prefill.errors.saveSelectionFailed', error]
        ],
        `${name}: nobody hears of it after the close`
      );
      assert.equal(left.alert(), undefined, `${name}: a later opening shows an old error`);
    } finally {
      left.picker.unmount();
    }
  }
});

/** The Prefill page and the real picker it opens, with every save of the picks held. */
const pageWithPicker = async () => {
  const saves = [];
  const session = (id) => ({ id, status: 'Active', loginAttempt: null, maxConcurrentRuns: 1 });
  const panel = await mountPanel({
    signalR: {
      session: session('session-1'),
      hubConnection: { current: { invoke: async () => undefined } }
    },
    fetch: async (url, options = {}) => {
      if (String(url).endsWith('/games')) return { ok: true, json: async () => GAMES };
      if (String(url).endsWith('/selected-apps') && options.method === 'POST') {
        const answer = deferred();
        saves.push(answer);
        return answer.promise;
      }
      return { ok: true, json: async () => ({ appIds: [] }) };
    },
    api: {
      getJsonFetchOptions: (body, options) => ({ ...options, body: JSON.stringify(body) }),
      getPrefillCachedApps: async () => [],
      getPrefillCacheStatus: async () => ({ outdatedAppIds: [], unknownAppIds: [] })
    }
  });
  const picker = mountPicker();
  const drawn = async () => {
    await panel.settle();
    return picker.render(panel.propsOf('GameSelectionModal'));
  };
  const open = async () => {
    await panel.propsOf('PrefillCommandButtons').onCommandClick('select-apps');
    await drawn();
    assert.equal(panel.propsOf('GameSelectionModal').opened, true, 'the picker did not open');
  };
  return {
    panel,
    saves,
    drawn,
    open,
    isOpen: () => panel.propsOf('GameSelectionModal').opened,
    toggle: async (appId) => {
      gameRow(await drawn(), appId).props.onClick();
      await drawn();
    },
    save: async () => {
      const saving = buttonLabeled(await drawn(), SAVE).props.onClick();
      await drawn();
      return saving;
    },
    startSession: async (id) => {
      panel.signalR.session = session(id);
      await drawn();
    },
    unmount: () => {
      picker.unmount();
      panel.unmount();
    }
  };
};

const STORED = { ok: true, status: 200, json: async () => ({}) };

test('the Prefill page keeps its picker open over a game picked during the save', async () => {
  for (const typed of [true, false]) {
    const page = await pageWithPicker();
    try {
      await page.open();
      await page.toggle('1');
      void page.save();
      await page.drawn();
      if (typed) await page.toggle('2');
      page.saves[0].resolve(STORED);
      const tree = await page.drawn();
      assert.equal(page.isOpen(), typed, `a game picked during the save: ${typed}`);
      if (typed) assert.deepEqual(pickedIn(tree), ['1', '2']);
    } finally {
      page.unmount();
    }
  }
});

test('a save answered after the session or its library changed closes no picker opened since', async () => {
  for (const [name, change] of [
    ['a new session', (page) => page.startSession('session-2')],
    [
      'signed out, closed and opened again',
      async (page) => {
        page.panel.signalR.isLoggedIn = false;
        await page.drawn();
        page.panel.propsOf('GameSelectionModal').onClose();
        await page.drawn();
        page.panel.signalR.isLoggedIn = true;
        await page.drawn();
      }
    ]
  ]) {
    const page = await pageWithPicker();
    try {
      await page.open();
      await page.toggle('1');
      void page.save();
      await page.drawn();
      await change(page);
      assert.equal(page.isOpen(), false, `${name}: the old picker is still open`);
      await page.open();
      // The same pick again, so the picks on screen cannot tell the two openings apart.
      await page.toggle('1');
      page.saves[0].resolve(STORED);
      await page.drawn();
      assert.equal(page.isOpen(), true, `${name}: the late answer closed the new picker`);
    } finally {
      page.unmount();
    }
  }
});
