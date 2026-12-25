import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileToUrl, make } from './transpile-module.mjs';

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

/**
 * The picker, drawn as a browser draws it. A state set by a layout effect is drawn again before
 * anyone can click. A plain effect runs only after that, so a click can come before it. `firstDraw`
 * returns the first draw a person can click on, and `render` the draw once every effect has run.
 */
const mountPicker = (onSave, onClose = () => undefined) => {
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
      useErrorHandler: () => ({ notifyError: () => undefined }),
      Modal,
      Button,
      ConfirmationModal,
      noAutofill: {},
      formatBytes: (bytes) => String(bytes),
      isTimeoutError: () => false,
      CACHE_REASON_KEYS,
      resolveCacheStatus,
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
  return { firstDraw, render, unmount };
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
