import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { turn } from './component-hooks.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bindLifted, findSoleNode, liftConstArrow, parseSource } from './transpile-module.mjs';

/**
 * An edit to the connection string or the Steam Web API key ends the check that was running for
 * the old input: its button is free at once for the new input, the old answer writes nothing, and
 * a check of the new input still draws its own answer.
 */

const IMPORT_FORM = 'src/components/features/management/data/DatabaseImportForm.tsx';
const KEY_HOOK = 'src/hooks/useSteamApiKey.ts';

/** The form's Validate and edit handlers, sharing one request counter and the shown state. */
const importForm = () => {
  const shown = { validating: false, result: null };
  const checks = [];
  const bindings = {
    validationRequestRef: { current: 0 },
    getEffectiveConnectionString: () => 'Host=db',
    pgConfig: { port: '5432' },
    showRawConnectionString: false,
    setValidating: (value) => {
      shown.validating = value;
    },
    setValidationResult: (value) => {
      shown.result = value;
    },
    ApiService: {
      validateMigrationConnection: () => {
        const answer = deferred();
        checks.push(answer);
        return answer.promise;
      }
    },
    getErrorMessage: (error) => error.message
  };
  bindings.resetValidation = bindLifted(liftConstArrow(IMPORT_FORM, 'resetValidation'), bindings);
  const validate = bindLifted(liftConstArrow(IMPORT_FORM, 'handleValidate'), bindings);
  return { shown, checks, validate, edit: bindings.resetValidation };
};

test('an edit ends the running connection check, and a check of the new string still answers', async () => {
  const form = importForm();
  const old = form.validate();
  await turn();
  assert.equal(form.shown.validating, true);
  form.edit();
  assert.equal(form.shown.validating, false, 'Validate stays busy for a string no longer shown');
  const next = form.validate();
  form.checks[0].resolve({ valid: true, message: '', stageKey: 'ok' });
  await old;
  assert.equal(form.shown.result, null, 'the old string answer was drawn');
  assert.equal(form.shown.validating, true, 'the old answer ended the new check');
  form.checks[1].resolve({ valid: true, message: '', stageKey: 'ok' });
  await next;
  assert.equal(form.shown.result.valid, true);
  assert.equal(form.shown.validating, false);
});

test('an edit drops a failure the old connection check returns', async () => {
  const form = importForm();
  const old = form.validate();
  await turn();
  form.edit();
  form.checks[0].reject(new Error('refused'));
  await old;
  assert.equal(form.shown.result, null);
  assert.equal(form.shown.validating, false);
});

test('switching between the fields and the connection string voids the last check', () => {
  const sourceFile = parseSource(IMPORT_FORM, typescript.ScriptKind.TSX);
  const toggle = findSoleNode(
    sourceFile,
    'fields and connection string switch',
    (node) =>
      typescript.isJsxAttribute(node) &&
      node.name.getText(sourceFile) === 'onClick' &&
      node.initializer?.getText(sourceFile).includes('setShowRawConnectionString')
  );
  const calls = [];
  bindLifted(toggle.initializer.expression.getText(sourceFile), {
    setShowRawConnectionString: () => calls.push('switch'),
    resetValidation: () => calls.push('reset')
  })();
  assert.deepEqual(calls, ['switch', 'reset']);
});

/** The key hook's Test, cancel and edit handlers, sharing one request counter and shown state. */
const keyForm = () => {
  const shown = { testing: false, result: null, cards: [] };
  const tests = [];
  const bindings = {
    identity: 'a',
    identityRef: { current: 'a' },
    canManage: true,
    busyRef: { current: false },
    requestRef: { current: 0 },
    apiKey: 'old-key',
    setTesting: (value) => {
      shown.testing = value;
    },
    setSaving: () => undefined,
    setTestResult: (value) => {
      shown.result = value;
    },
    upsertWebApiCard: () => undefined,
    settleWebApiCard: (status, message) => shown.cards.push(message),
    ApiService: {
      testSteamApiKey: () => {
        const answer = deferred();
        tests.push(answer);
        return answer.promise;
      }
    },
    t: (key) => key,
    getErrorMessage: (error) => error.message
  };
  bindings.cancelWebApiCard = bindLifted(liftConstArrow(KEY_HOOK, 'cancelWebApiCard'), bindings);
  const handleTest = bindLifted(liftConstArrow(KEY_HOOK, 'handleTest'), bindings);
  // The screen draws again after each write, so the edit handler sees the current `testing`.
  const edit = () =>
    bindLifted(liftConstArrow(KEY_HOOK, 'resetTestResult'), {
      ...bindings,
      testing: shown.testing
    })();
  return { shown, tests, bindings, test: () => handleTest('enter a key'), edit };
};

test('an edit ends the running key Test, and a Test of the new key still answers', async () => {
  const form = keyForm();
  const old = form.test();
  await turn();
  assert.equal(form.shown.testing, true);
  form.edit();
  assert.equal(form.shown.testing, false, 'Test stays busy for a key no longer shown');
  assert.deepEqual(form.shown.cards, ['signalr.steamWebApi.canceled']);
  const next = form.test();
  form.tests[0].resolve({ valid: true });
  await old;
  assert.equal(form.shown.result, null, 'the old key verdict was drawn');
  assert.equal(form.shown.testing, true, 'the old answer ended the new Test');
  form.tests[1].resolve({ valid: true });
  await next;
  assert.equal(form.shown.result.valid, true);
  assert.equal(form.shown.testing, false);
});

test('an edit with no Test running only clears the shown verdict', () => {
  const form = keyForm();
  form.shown.result = { valid: true, message: 'valid' };
  form.edit();
  assert.equal(form.shown.result, null);
  assert.equal(form.bindings.requestRef.current, 0);
  assert.deepEqual(form.shown.cards, []);
});
