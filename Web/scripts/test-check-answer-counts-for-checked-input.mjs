import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { createComponent, hookStore, reactUrl, turn } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, withStubs } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { compileToUrl, compileTree, make, moduleUrl } from './transpile-module.mjs';

/**
 * A check of what the person typed (the database connection, the Steam Web API key) unlocks the
 * action that uses it. An edit made while the check runs leaves an input nobody checked, so the
 * check's answer must not unlock the action for it. Each form is the shipped one, and the test
 * runs every order of the two steps: the edit, and the held check's answer.
 */

const ORDERS = [
  ['edit', 'answer'],
  ['answer', 'edit']
];

const IMPORT_FORM = 'src/components/features/management/data/DatabaseImportForm.tsx';

/** The shipped database import form, its connection checks held until the test answers them. */
const mountImportForm = () => {
  const checks = [];
  const { hooks, draw, unmount } = hookStore();
  const Form = make(
    IMPORT_FORM,
    'DatabaseImportForm',
    withStubs(IMPORT_FORM, {
      React: { ...React, ...hooks },
      ...hooks,
      useTranslation: () => ({ t: (key) => key }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined }),
      noAutofill: {},
      formatCount: String,
      getErrorMessage: (error) => error.message,
      ApiService: {
        validateMigrationConnection: () => {
          const answer = deferred();
          checks.push(answer);
          return answer.promise;
        }
      }
    })
  );
  const view = () => draw(() => Form({ onImportComplete: () => undefined }));
  return {
    name: 'database import',
    action: 'Import',
    unmount,
    check: () => buttonLabeled(view(), 'initialization.importHistorical.validate').props.onClick(),
    edit() {
      const fields = elementsIn(view()).find(
        (element) => element.type.name === 'PostgresConnectionFields'
      );
      if (fields.props.disabled) return false;
      fields.props.onFieldChange('host', 'other-server');
      return true;
    },
    answer: () => checks.at(-1).resolve({ valid: true, message: '', stageKey: 'ok' }),
    locked: () =>
      buttonLabeled(view(), 'management.dataImporter.buttons.importRecords').props.disabled
  };
};

const STEAM_STEP = 'src/components/initialization/steps/SteamApiKeyStep.tsx';
const steamServer = { tests: [] };
globalThis.__checkedInputServer = steamServer;
const errorUrl = await compileTree('../src/utils/error.ts', {
  '@/i18n': moduleUrl('export default { t: (key) => key };')
});
const forwarded = await import(reactUrl);
const { useSteamApiKey } = await import(
  await compileToUrl('../src/hooks/useSteamApiKey.ts', {
    react: reactUrl,
    'react-i18next': moduleUrl('const t=key=>key; export const useTranslation=()=>({t});'),
    '@services/api.service': moduleUrl(`
const server = globalThis.__checkedInputServer;
export default {
  testSteamApiKey: () => {
    let resolve;
    const promise = new Promise((done) => { resolve = done; });
    server.tests.push({ resolve });
    return promise;
  },
  saveSteamApiKey: async () => undefined
};`),
    '@utils/error': moduleUrl(
      `export { isUnansweredError } from '${errorUrl}'; export const getErrorMessage = (error) => error.message;`
    ),
    '@contexts/useAuth': moduleUrl(
      "const auth={authenticationEnabled:false,authMode:'authenticated',accountId:null,sessionId:null,isLoading:false};export const useAuth=()=>auth;"
    ),
    '@contexts/useSteamWebApiStatus': moduleUrl(
      'const status={status:{canManage:true},error:null,refresh:async()=>{}};export const useSteamWebApiStatus=()=>status;'
    ),
    '../types': moduleUrl('export const getIntegrationReasonKey=reason=>reason;'),
    '@contexts/notifications': moduleUrl(
      "const n={addNotification:()=>'card',updateNotification(){},removeNotification(){},scheduleAutoDismiss(){}};export const useNotifications=()=>n;"
    )
  })
);

/** The shipped setup wizard's Steam Web API key step, its key tests held until answered. */
const mountSteamKeyStep = () => {
  steamServer.tests = [];
  const component = createComponent();
  const Step = make(
    STEAM_STEP,
    'SteamApiKeyStep',
    withStubs(STEAM_STEP, {
      React: { ...React, useEffect: forwarded.useEffect },
      useEffect: forwarded.useEffect,
      useTranslation: () => ({ t: (key) => key }),
      noAutofill: {},
      storage: { removeItem: () => undefined },
      useSteamApiKey
    })
  );
  const view = () => component.render(() => Step({ onComplete: () => undefined }));
  const input = () => elementsIn(view(), {}).find((element) => element.type === 'input');
  input().props.onChange({ target: { value: 'checked-key' } });
  return {
    name: 'Steam Web API key',
    action: 'Save',
    unmount: component.unmount,
    check: () =>
      buttonLabeled(view(), 'initialization.steamWebApiKey.testConnection').props.onClick(),
    edit() {
      const shown = input();
      if (shown.props.disabled) return false;
      shown.props.onChange({ target: { value: 'edited-key' } });
      return true;
    },
    answer: () => steamServer.tests.at(-1).resolve({ valid: true }),
    locked: () =>
      buttonLabeled(view(), 'initialization.steamWebApiKey.saveAndContinue').props.disabled
  };
};

test('a check that answers after the input was edited does not unlock the action for the edited input', async () => {
  const wrong = [];
  let mounted = 0;
  for (const mount of [mountImportForm, mountSteamKeyStep])
    for (const order of ORDERS) {
      const form = mount();
      mounted += 1;
      try {
        const running = form.check();
        await turn();
        let edited = true;
        for (const step of order) {
          if (step === 'edit') edited = form.edit();
          else {
            form.answer();
            await running;
            await turn();
            if (order[0] === 'answer')
              assert.equal(
                form.locked(),
                false,
                `${form.name}: a checked input unlocks the action`
              );
          }
        }
        // A form that refuses the edit while the check runs never holds an unchecked input.
        if (edited && !form.locked())
          wrong.push(
            `${form.name} (${order.join(', then ')}): ${form.action} is unlocked for an input the check never saw`
          );
      } finally {
        form.unmount();
      }
    }
  assert.equal(mounted, 4);
  assert.deepEqual(wrong, [], 'a check answer unlocked the action for an edited input');
});
