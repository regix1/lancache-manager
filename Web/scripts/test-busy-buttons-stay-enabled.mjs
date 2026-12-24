import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import typescript from 'typescript';
import { hookStore } from './component-hooks.mjs';
import { withStubs } from './component-tree.mjs';
import { attributeOf, elementOpening } from './source-contracts.mjs';
import { bindLifted, collectNodes, findSoleNode, make, parseSource } from './transpile-module.mjs';

/**
 * A `<Button>` whose own action is running must keep DOM `disabled` false so Chromium does not drop
 * keyboard focus to `BODY` on activation, while `Button` marks `aria-disabled` and ignores repeat
 * clicks through `loading` or `aria-disabled`.
 */

const BUTTON_FILE = 'src/components/ui/Button.tsx';

const BUSY_BUTTON_SITES = [
  {
    file: 'src/components/initialization/AccessSetup.tsx',
    label: 'AccessSetup configure submit',
    match: 'key="configure"',
    state: {
      busy: true,
      modeBlocked: false,
      apiKey: 'secret-key',
      needsSignIn: true,
      mode: 'oidc',
      acknowledged: true
    }
  },
  {
    file: 'src/components/initialization/AccessSetup.tsx',
    label: 'AccessSetup test sign-in',
    match: 'key="test"',
    state: {
      busy: true,
      testBlocked: false,
      apiKey: 'secret-key'
    }
  },
  {
    file: 'src/components/initialization/AccessSetup.tsx',
    label: 'AccessSetup test connection',
    match: ['form="access-setup-form"', "'accessSetup.testConnection'"],
    state: {
      busy: true,
      modeBlocked: false,
      apiKey: 'secret-key'
    }
  },
  {
    file: 'src/components/initialization/steps/AdminAccountStep.tsx',
    label: 'AdminAccountStep submit',
    match: 'type="submit"',
    state: {
      isSubmitting: true,
      recovering: false
    }
  },
  {
    file: 'src/components/initialization/steps/DatabaseSetupStep.tsx',
    label: 'DatabaseSetupStep submit',
    match: 'type="submit"',
    state: {
      isSubmitting: true
    }
  },
  {
    file: 'src/components/initialization/steps/DepotInitStep.tsx',
    label: 'DepotInitStep download',
    match: ['onClick={handleDownload}', "'initialization.depotInit.download'"],
    state: {
      initializing: true,
      selectedMethod: 'cloud',
      usingSteamAuth: false
    }
  },
  {
    file: 'src/components/initialization/steps/DepotInitStep.tsx',
    label: 'DepotInitStep retry',
    match: ['onClick={handleDownload}', "'common.retry'"],
    state: {
      initializing: true,
      selectedMethod: 'cloud'
    }
  },
  {
    file: 'src/components/initialization/steps/DepotInitStep.tsx',
    label: 'DepotInitStep generate',
    match: 'onClick={handleGenerate}',
    state: {
      initializing: true,
      selectedMethod: 'generate'
    }
  },
  {
    file: 'src/components/initialization/steps/DepotInitStep.tsx',
    label: 'DepotInitStep continue update',
    match: 'onClick={handleContinueUpdate}',
    state: {
      initializing: true,
      selectedMethod: 'continue'
    }
  },
  {
    file: 'src/components/initialization/steps/EpicAuthStep.tsx',
    label: 'EpicAuthStep submit code',
    match: 'onClick={handleAuthenticate}',
    state: {
      state: { loading: true, canAuthenticate: true, authorizationCode: 'auth-code' }
    }
  },
  {
    file: 'src/components/initialization/steps/EpicAuthStep.tsx',
    label: 'EpicAuthStep connect',
    match: 'onClick={handleStartLogin}',
    state: {
      state: { loading: true, canAuthenticate: true }
    }
  },
  {
    file: 'src/components/initialization/steps/XboxAuthStep.tsx',
    label: 'XboxAuthStep connect',
    match: 'onClick={handleStartLogin}',
    state: {
      state: { loading: true, canAuthenticate: true }
    }
  },
  {
    file: 'src/components/initialization/steps/LogProcessingStep.tsx',
    label: 'LogProcessingStep process all',
    match: 'onClick={handleProcessAll}',
    state: {
      actionLoading: 'all',
      processing: false
    }
  },
  {
    file: 'src/components/initialization/steps/LogProcessingStep.tsx',
    label: 'LogProcessingStep process datasource',
    match: 'handleProcessDatasource(ds.name)',
    state: {
      actionLoading: 'alpha',
      processing: false,
      ds: { name: 'alpha', enabled: true }
    }
  },
  {
    file: 'src/components/initialization/steps/PicsProgressStep.tsx',
    label: 'PicsProgressStep cancel',
    match: 'onClick={handleCancel}',
    state: {
      cancelInFlight: true
    }
  },
  {
    file: 'src/components/modals/auth/AuthenticationModal.tsx',
    label: 'AuthenticationModal submit',
    match: "'modals.auth.actions.authenticate'",
    state: {
      authenticating: true,
      credentialsFilled: true,
      accountMode: 'apiKeyPassword',
      usesOidc: () => false
    }
  },
  {
    file: 'src/components/features/management/data/DatabaseImportForm.tsx',
    label: 'DatabaseImportForm validate',
    match: 'onClick={handleValidate}',
    state: {
      validating: true,
      hasValidInput: true,
      importing: false,
      disabled: false
    }
  },
  {
    file: 'src/components/features/management/data/DatabaseImportForm.tsx',
    label: 'DatabaseImportForm import',
    match: 'onClick={handleImport}',
    state: {
      importing: true,
      validating: false,
      validationResult: { valid: true, recordCount: 10 },
      formatCount: String,
      disabled: false
    }
  },
  {
    file: 'src/components/features/management/sections/DataSection.tsx',
    label: 'DataSection clear selected',
    match: 'onClick={handleClearSelected}',
    state: {
      loading: true,
      mockMode: false,
      authMode: 'authenticated',
      selectedTables: ['Downloads']
    }
  },
  {
    file: 'src/components/features/management/sections/PrefillSessionsSection.tsx',
    label: 'PrefillSessionsSection lift ban',
    match: 'onClick={onLiftBan}',
    state: {
      isLifting: true,
      mockMode: false
    }
  },
  {
    file: 'src/components/features/management/sections/StorageSection.tsx',
    label: 'StorageSection recheck permissions',
    match: 'onClick={handleRecheckPermissions}',
    state: {
      isRechecking: true
    }
  },
  {
    file: 'src/components/features/management/sections/StorageSection.tsx',
    label: 'StorageSection save eviction',
    match: 'onClick={handleSaveEviction}',
    state: {
      isEvictionDirty: true,
      evictionSaving: true,
      mockMode: false
    }
  },
  {
    file: 'src/components/features/management/sections/StorageSection.tsx',
    label: 'StorageSection remove orphaned opener',
    match: 'setConfirmRemoveOrphaned(true)',
    state: {
      removingOrphaned: true,
      isUnmappedRemovalRunning: false,
      selectedOrphanedCount: 2
    }
  },
  {
    file: 'src/components/features/management/theme/CommunityThemeImporter.tsx',
    label: 'CommunityThemeImporter import',
    match: 'handleImportTheme(theme)',
    state: {
      isAdmin: true,
      isImporting: true,
      isImported: false,
      isInstalled: false,
      theme: {},
      mockMode: false
    }
  },
  {
    file: 'src/components/features/management/theme/ThemeManager.tsx',
    label: 'ThemeManager browse files',
    match: "'management.themes.browseFiles'",
    state: {
      isUploading: true,
      fileInputRef: { current: null },
      mockMode: false
    }
  },
  {
    file: 'src/components/features/prefill/PrefillProgressCard.tsx',
    label: 'PrefillProgressCard cancel run',
    match: "'prefill.runs.cancel'",
    state: {
      disabled: false,
      isCanceling: true,
      name: 'Steam',
      onCancel: () => undefined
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

test('every action Button keeps DOM disabled false while its own busy flag is active', () => {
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
      if (elementOpening(node).tagName.getText(sourceFile) !== 'Button') return false;
      const text = node.getText(sourceFile);
      const needles = Array.isArray(site.match) ? site.match : [site.match];
      return needles.every((needle) => text.includes(needle));
    });

    const disabled = evaluateAttribute(sourceFile, element, 'disabled', site.state);
    const loading = evaluateAttribute(sourceFile, element, 'loading', site.state);
    const ariaDisabled = evaluateAttribute(sourceFile, element, 'aria-disabled', site.state);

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

    const inlineSpinners = typescript.isJsxElement(element)
      ? collectNodes(
          element,
          (child) =>
            (typescript.isJsxElement(child) || typescript.isJsxSelfClosingElement(child)) &&
            elementOpening(child).tagName.getText(sourceFile) === 'LoadingSpinner'
        ).length
      : 0;

    if (rendered.props.disabled) {
      violations.push(`${site.label} (${site.file}): DOM disabled is true while busy`);
    }
    if (!rendered.props['aria-disabled'] || clicks !== 0) {
      violations.push(
        `${site.label} (${site.file}): busy Button must set aria-disabled and ignore repeat clicks`
      );
    }
    if (inlineSpinners > 0) {
      violations.push(
        `${site.label} (${site.file}): Button must use loading instead of an inline LoadingSpinner`
      );
    }
  }

  assert.deepEqual(violations, []);
});
