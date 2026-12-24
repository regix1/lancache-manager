import assert from 'node:assert/strict';
import test from 'node:test';
import { turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, errorAlertsIn, textsIn } from './component-tree.mjs';
import { mountKeyModal, SAVE_LABEL } from './steam-api-key-modal.mjs';

const TEST_LABEL = 'modals.steamWebApi.actions.testConnection';
const NO_ANSWER = 'common.errors.changeNoAnswer';

test('an unanswered Steam Web API key save keeps Save enabled while a failed Test still disables it', async () => {
  const invalidModal = mountKeyModal({ testReply: async () => ({ valid: false }) });
  try {
    const keyInput = elementsIn(invalidModal.render(), {}).find((el) => el.type === 'input');
    assert.ok(keyInput, 'API key input was not drawn');
    keyInput.props.onChange({ target: { value: 'KEY' } });
    await buttonLabeled(invalidModal.render(), TEST_LABEL).props.onClick();
    await turns(3);
    assert.equal(
      buttonLabeled(invalidModal.render(), SAVE_LABEL).props.disabled,
      true,
      'Save button should stay disabled after a failed Test Connection'
    );
  } finally {
    invalidModal.unmount();
  }

  const timeoutModal = mountKeyModal();
  try {
    const { pending } = await timeoutModal.startSave();
    timeoutModal.saves[0].reject(new DOMException('The operation timed out.', 'TimeoutError'));
    await pending;
    await turns(3);

    const view = timeoutModal.render();
    const alerts = errorAlertsIn(view).flatMap((alert) => textsIn(alert));
    assert.ok(
      alerts.includes(NO_ANSWER),
      `expected alert ${NO_ANSWER} after unanswered save, got ${JSON.stringify(alerts)}`
    );
    const saveButton = buttonLabeled(view, SAVE_LABEL);
    assert.ok(saveButton, 'Save button was not drawn');
    assert.equal(
      saveButton.props.disabled,
      false,
      'Save button stayed disabled after an unanswered save'
    );
  } finally {
    timeoutModal.unmount();
  }
});
