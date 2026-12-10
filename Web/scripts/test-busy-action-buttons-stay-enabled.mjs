import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { attributeOf, elementOpening } from './source-contracts.mjs';
import { bindLifted, findSoleNode, make, parseSource } from './transpile-module.mjs';

/**
 * Action buttons whose own async operation is running must keep native DOM `disabled` false so
 * Chromium does not drop keyboard focus to `document.body` on activation, while still marking
 * `aria-disabled` and ignoring repeat clicks.
 */

const BUTTON_FILE = 'src/components/ui/Button.tsx';

const BUSY_BUTTON_SITES = [
  {
    file: 'src/components/modals/auth/XboxAuthModal.tsx',
    label: 'XboxAuthModal continue',
    tag: 'Button',
    match: "'modals.xboxAuth.actions.continue'",
    state: {
      shown: { canAuthenticate: true, loading: true },
      isSubmitting: true
    }
  },
  {
    file: 'src/components/initialization/steps/ExternalDatabaseSetupStep.tsx',
    label: 'ExternalDatabaseSetupStep submit',
    tag: 'Button',
    match: 'onClick={handleSubmit}',
    state: {
      isSubmitting: true
    }
  },
  {
    file: 'src/components/common/UnifiedNotificationItem.tsx',
    label: 'UnifiedNotificationItem retry repair',
    tag: 'Button',
    match: "'common.retry'",
    state: {
      retryPending: true
    }
  },
  {
    file: 'src/components/common/UnifiedNotificationItem.tsx',
    label: 'UnifiedNotificationItem raw cancel',
    tag: 'button',
    match: ['onCancel(notification)', 'cancelPending'],
    state: {
      notification: { details: { cancelPending: true } }
    }
  },
  {
    file: 'src/components/common/UnifiedNotificationItem.tsx',
    label: 'UnifiedNotificationItem condensed cancel',
    tag: 'Button',
    match: 'background-task-control-row__cancel',
    state: {
      notification: { details: { cancelPending: true, cancelRequested: true } },
      canForceStop: false
    }
  },
  {
    file: 'src/components/features/prefill/GameSelectionModal.tsx',
    label: 'GameSelectionModal save selection',
    tag: 'Button',
    match: "'prefill.gameSelection.saveSelection'",
    state: {
      isSaving: true
    }
  },
  {
    file: 'src/components/features/prefill/GameSelectionModal.tsx',
    label: 'GameSelectionModal rescan',
    tag: 'Button',
    match: 'onClick={handleRescan}',
    state: {
      isRescanning: true
    }
  },
  {
    file: 'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillSharedSettingsModal.tsx',
    label: 'ScheduledPrefillSharedSettingsModal save',
    tag: 'Button',
    match: '.settings.save',
    state: {
      saving: true,
      clearing: false,
      dirty: { current: { days: true, mode: false } },
      clearPending: false
    }
  },
  {
    file: 'src/components/modals/auth/SteamAuthModal.tsx',
    label: 'SteamAuthModal submit',
    tag: 'Button',
    match: 'onClick={handleSubmit}',
    state: {
      awaitingChallenge: false,
      state: { canAuthenticate: true },
      loading: true,
      isSubmitting: true,
      needsTwoFactor: false,
      needsEmailCode: false,
      username: 'user',
      password: 'secret',
      useManualCode: false,
      twoFactorCode: ''
    }
  },
  {
    file: 'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillPlatformSection.tsx',
    label: 'ScheduledPrefillPlatformSection select games',
    tag: 'Button',
    match: 'scheduled-prefill-record-games__select',
    state: {
      fieldsDisabled: false,
      gameSelectionLoading: true,
      gameSelectionBlocked: null
    }
  },
  {
    file: 'src/components/features/management/schedules/scheduled-prefill/ScheduledPrefillScheduleDetail.tsx',
    label: 'ScheduledPrefillScheduleDetail run all',
    tag: 'Button',
    match: '.runAll',
    state: {
      runNowDisabled: false,
      backendUpdateRequired: false,
      runNowLoading: true
    }
  }
];

const evaluateAttribute = (sourceFile, element, name, state) => {
  const attribute = attributeOf(sourceFile, element, name);
  if (!attribute) return undefined;
  if (!attribute.initializer) return true;
  const raw = attribute.initializer.getText(sourceFile);
  const expression = raw.startsWith('{') ? raw.slice(1, -1) : raw;
  return bindLifted(`() => (${expression})`, state)();
};

test('action buttons keep native DOM disabled false while their own busy flag is active', () => {
  const store = hookStore();
  const Button = make(
    BUTTON_FILE,
    'Button',
    withStubs(BUTTON_FILE, {
      React: { ...React, ...store.hooks, forwardRef: (render) => (props) => render(props, null) },
      useOptionalDirectoryPermissionsContext: () => null
    })
  );

  const violations = [];
  for (const site of BUSY_BUTTON_SITES) {
    const sourceFile = parseSource(site.file, typescript.ScriptKind.TSX);
    const element = findSoleNode(sourceFile, site.label, (node) => {
      if (!typescript.isJsxElement(node) && !typescript.isJsxSelfClosingElement(node)) {
        return false;
      }
      if (elementOpening(node).tagName.getText(sourceFile) !== site.tag) return false;
      const text = node.getText(sourceFile);
      const needles = Array.isArray(site.match) ? site.match : [site.match];
      return needles.every((needle) => text.includes(needle));
    });

    const disabled = evaluateAttribute(sourceFile, element, 'disabled', site.state);
    const ariaDisabled = evaluateAttribute(sourceFile, element, 'aria-disabled', site.state);

    if (site.tag === 'button') {
      if (disabled) {
        violations.push(`${site.label} (${site.file}): native DOM disabled is true while busy`);
      }
      if (!ariaDisabled) {
        violations.push(`${site.label} (${site.file}): busy raw button must set aria-disabled`);
      }
      let cancelCalls = 0;
      const onClick = evaluateAttribute(sourceFile, element, 'onClick', {
        ...site.state,
        onCancel: () => {
          cancelCalls += 1;
        }
      });
      if (typeof onClick === 'function') {
        onClick({ preventDefault: () => undefined });
      }
      if (cancelCalls !== 0) {
        violations.push(`${site.label} (${site.file}): busy raw button must ignore repeat clicks`);
      }
      continue;
    }

    const loading = evaluateAttribute(sourceFile, element, 'loading', site.state);
    let clicks = 0;
    const rendered = store.draw(() =>
      Button({
        disabled,
        loading,
        'aria-disabled': ariaDisabled,
        onClick: () => {
          clicks += 1;
        },
        children: 'Action'
      })
    );
    rendered.props.onClick({ preventDefault: () => undefined });

    if (rendered.props.disabled) {
      violations.push(`${site.label} (${site.file}): native DOM disabled is true while busy`);
    }
    if (!rendered.props['aria-disabled'] || clicks !== 0) {
      violations.push(
        `${site.label} (${site.file}): busy Button must set aria-disabled and ignore repeat clicks`
      );
    }
  }

  assert.deepEqual(violations, []);
});
