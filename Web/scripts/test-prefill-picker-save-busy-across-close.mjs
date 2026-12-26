import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, turn } from './component-hooks.mjs';
import { elementsIn, featureTree, inert } from './component-tree.mjs';
import { changeFailure } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { t } from './prefill-panel.mjs';
import { ordersOf } from './transpile-module.mjs';

/**
 * Closing and reopening the game picker while "Save selection" is still on the server must keep
 * the save control busy until that save answers, ignore repeat Save clicks while busy, report a
 * failure even after the picker closed, and never close a reopened picker when the earlier save
 * finishes.
 */

const MODAL = 'src/components/features/prefill/GameSelectionModal.tsx';
const Button = inert('Button');
const ConfirmationModal = inert('ConfirmationModal');

const LIBRARY = [
  { appId: '10', name: 'Portal 2' },
  { appId: '20', name: 'Half-Life 2' }
];

test('GameSelectionModal keeps Save busy across close and reopen, ignores repeat clicks, and reports failure after close', async () => {
  const wrong = [];

  for (const outcome of ['answered', 'refused']) {
    const orders = ordersOf(['answerSave', 'closePicker', 'reopenPicker']).filter(
      (order) => order.indexOf('closePicker') < order.indexOf('reopenPicker')
    );

    for (const order of orders) {
      const saveCalls = [];
      const { hooks, draw, unmount } = hookStore();
      const notified = [];
      let opened = true;
      let drawn = [];
      const { Root: GameSelectionModal } = await featureTree(MODAL, 'GameSelectionModal', {
        React: { ...React, ...hooks },
        ...hooks,
        useTranslation: () => ({ t }),
        useErrorHandler: () => ({
          notifyError: (message, error) => notified.push({ message, error })
        }),
        Button,
        ConfirmationModal,
        formatBytes: (bytes) => String(bytes),
        changeFailure,
        isUnansweredError: () => false
      });
      const render = () => {
        drawn = elementsIn(
          draw(() =>
            GameSelectionModal({
              serviceId: 'steam',
              games: LIBRARY,
              selectedAppIds: ['10'],
              opened,
              onClose: () => {
                opened = false;
              },
              onSave: (appIds) => {
                const gate = deferred();
                saveCalls.push({ appIds, gate });
                return gate.promise;
              }
            })
          ),
          () => undefined
        );
      };
      const settle = async () => {
        for (let pass = 0; pass < 6; pass += 1) {
          await turn();
          render();
        }
      };
      const saveButton = () =>
        drawn.find(
          (element) =>
            element.type === Button &&
            element.props.children === 'prefill.gameSelection.saveSelection'
        );
      const savingStatus = () =>
        drawn.find(
          (element) =>
            element.props?.role === 'status' &&
            [element.props.children].flat().includes('prefill.gameSelection.saving')
        );
      const label = `${outcome}, ${order.join(' -> ')}`;

      try {
        render();
        await settle();

        const firstClick = saveButton().props.onClick();
        await settle();
        assert.equal(saveCalls.length, 1, `${label}: initial save did not fire`);
        assert.equal(
          saveButton().props['aria-disabled'],
          true,
          `${label}: save button was not marked busy`
        );

        // A repeat click while open and saving must not send a second save.
        void saveButton().props.onClick();
        await settle();
        if (saveCalls.length !== 1) {
          wrong.push(`${label}: repeat click while open sent ${saveCalls.length} saves`);
        }

        let saveOut = true;
        for (const step of order) {
          if (step === 'closePicker') {
            opened = false;
            await settle();
          } else if (step === 'reopenPicker') {
            opened = true;
            await settle();
            const busy = Boolean(saveButton().props['aria-disabled']);
            if (busy !== saveOut) {
              wrong.push(
                `${label}: reopened picker shows Save ${busy ? 'busy' : 'ready'} while save is ${saveOut ? 'still out' : 'settled'}`
              );
            }
            if (saveOut && !savingStatus()) {
              wrong.push(`${label}: reopened picker hides the saving status while save is out`);
            }
            if (saveOut) {
              void saveButton().props.onClick();
              await settle();
              if (saveCalls.length !== 1) {
                wrong.push(
                  `${label}: reopened picker allowed a second save (${saveCalls.length}) while the first was still out`
                );
              }
            }
          } else {
            if (outcome === 'answered') saveCalls[0].gate.resolve(undefined);
            else saveCalls[0].gate.reject(new Error('save failed'));
            await firstClick;
            saveOut = false;
            await settle();
          }
        }

        // Once settled, Save must be idle again and able to start a new save.
        if (saveButton().props['aria-disabled']) {
          wrong.push(`${label}: Save stayed busy after the in-flight save settled`);
        }
        if (savingStatus()) {
          wrong.push(`${label}: saving status stayed visible after the save settled`);
        }
        if (outcome === 'refused' && notified.length === 0) {
          wrong.push(`${label}: failed save notified nobody`);
        }
        if (outcome === 'answered' && order.indexOf('reopenPicker') < order.indexOf('answerSave')) {
          if (!opened) {
            wrong.push(`${label}: earlier save answering closed the reopened picker`);
          }
        }

        const beforeRetry = saveCalls.length;
        const retryClick = saveButton().props.onClick();
        await settle();
        if (saveCalls.length !== beforeRetry + 1) {
          wrong.push(`${label}: Save could not start again after the first save settled`);
        } else {
          saveCalls[saveCalls.length - 1].gate.resolve(undefined);
          await retryClick;
          await settle();
        }
      } finally {
        unmount();
      }
    }
  }

  assert.deepEqual(wrong, [], `save busy state broke across close and reopen: ${wrong.join('; ')}`);
});

test('GameSelectionModal ignores Clear all confirmation while isClearingAllCache is true', async () => {
  let clearCalls = 0;
  const { hooks, draw, unmount } = hookStore();
  let drawn = [];
  const { Root: GameSelectionModal } = await featureTree(MODAL, 'GameSelectionModal', {
    React: { ...React, ...hooks },
    ...hooks,
    useTranslation: () => ({ t }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    Button,
    ConfirmationModal,
    formatBytes: (bytes) => String(bytes),
    changeFailure,
    isUnansweredError: () => false
  });
  const render = () => {
    drawn = elementsIn(
      draw(() =>
        GameSelectionModal({
          serviceId: 'steam',
          games: LIBRARY,
          selectedAppIds: ['10'],
          opened: true,
          onClose: () => undefined,
          onSave: async () => undefined,
          cachedAppIds: ['10'],
          isClearingAllCache: true,
          onClearAllCache: async () => {
            clearCalls += 1;
          }
        })
      ),
      () => undefined
    );
  };

  try {
    render();
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      render();
    }
    const confirmModal = drawn.find(
      (element) =>
        element.type === ConfirmationModal && element.props.title === 'prefill.confirm.clearDbTitle'
    );
    assert.ok(confirmModal, 'clear confirmation modal was not drawn');
    confirmModal.props.onConfirm();
    for (let pass = 0; pass < 6; pass += 1) {
      await turn();
      render();
    }
    assert.equal(clearCalls, 0, 'confirm fired a second clear while isClearingAllCache was true');
  } finally {
    unmount();
  }
});
