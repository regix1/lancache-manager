import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { bindLifted, findSoleNode, liftHookCallback, parseSource } from './transpile-module.mjs';

/**
 * Mock mode shows generated data, so the Clients page writes nothing real while it is on: every
 * pane's Save is drawn dark, and the handlers send nothing when called anyway. Each runs here as
 * the component ships it, with every name it reads bound to a fake that records any write.
 */

const SECTIONS = 'src/components/features/management/sections';
const CLIENTS = `${SECTIONS}/ClientsSection.tsx`;
const HOSTNAMES = `${SECTIONS}/HostnameLookupPane.tsx`;

/** The `dirty` expression of the one SaveBar in `path`, which is what lights its Save button. */
const dirtyExpression = (path) => {
  const sourceFile = parseSource(path, typescript.ScriptKind.TSX);
  const bar = findSoleNode(
    sourceFile,
    `SaveBar in ${path}`,
    (node) =>
      typescript.isJsxSelfClosingElement(node) && node.tagName.getText(sourceFile) === 'SaveBar'
  );
  const dirty = bar.attributes.properties.find(
    (attribute) =>
      typescript.isJsxAttribute(attribute) && attribute.name.getText(sourceFile) === 'dirty'
  );
  return dirty.initializer.expression.getText(sourceFile);
};

const evaluate = (expression, bindings) => bindLifted(`() => (${expression})`, bindings)();

test('every Clients pane draws its Save dark in mock mode', () => {
  const panes = [
    [HOSTNAMES, { hostnamesChanged: true, saveFailure: null }],
    [`${SECTIONS}/ClientPane.tsx`, { dirty: true, failure: null, reviewNeeded: false }],
    [`${SECTIONS}/PrefillTrafficPane.tsx`, { dirty: true, failure: null, reviewNeeded: false }]
  ];
  for (const [path, shown] of panes) {
    assert.equal(
      evaluate(dirtyExpression(path), { ...shown, mockMode: false }),
      true,
      `${path}: Save is dark with a change waiting and mock mode off`
    );
    assert.equal(
      evaluate(dirtyExpression(path), { ...shown, mockMode: true }),
      false,
      `${path}: Save lights up in mock mode`
    );
  }
});

test('Delete nickname is off in mock mode', () => {
  const path = `${SECTIONS}/ClientPane.tsx`;
  const sourceFile = parseSource(path, typescript.ScriptKind.TSX);
  const item = findSoleNode(
    sourceFile,
    'Delete nickname menu item',
    (node) =>
      typescript.isJsxElement(node) &&
      node.openingElement.tagName.getText(sourceFile) === 'ActionMenuDangerItem' &&
      node.getText(sourceFile).includes('management.sections.clients.deleteNickname')
  );
  const attribute = item.openingElement.attributes.properties.find(
    (property) =>
      typescript.isJsxAttribute(property) && property.name.getText(sourceFile) === 'disabled'
  );
  assert.ok(attribute, 'Delete nickname is never off');
  const disabled = attribute.initializer.expression.getText(sourceFile);
  assert.equal(evaluate(disabled, { mockMode: true }), true);
  assert.equal(evaluate(disabled, { mockMode: false }), false);
});

test('the hostname Save handler sends nothing in mock mode', async () => {
  const writes = [];
  const save = bindLifted(liftHookCallback(HOSTNAMES, 'useCallback', 'setHostnameSettings({'), {
    mockMode: true,
    savingHostnamesRef: { current: false },
    setSavingHostnames: () => undefined,
    setSaveFailure: () => undefined,
    setHostnameSettings: async (settings) => {
      writes.push({ settings });
    },
    setHostnamesEnabled: async (enabled) => {
      writes.push({ enabled });
    },
    hostnameForm: {
      enabled: true,
      guestAccess: false,
      routerLookup: true,
      dockerLookup: true,
      resolver: '10.0.0.53'
    },
    hostnamesEnabled: false,
    onSuccess: () => undefined,
    getErrorMessage: () => '',
    t: (key) => key
  });
  await save();
  assert.deepEqual(writes, [], `the mock-mode hostname Save sent ${JSON.stringify(writes)}`);
});

test('the rule chain sends nothing in mock mode', async () => {
  const writes = [];
  const saveRules = bindLifted(liftHookCallback(CLIENTS, 'useCallback', 'buildRuleList('), {
    mockMode: true,
    ruleChainRef: { current: Promise.resolve() },
    savingExcludedRef: { current: false },
    savesStartedRef: { current: 0 },
    savedRulesRef: { current: [] },
    buildRuleList: (baseline) => baseline,
    ApiService: {
      updateStatsExclusionRules: async (sent) => {
        writes.push(sent);
        return { rules: sent };
      }
    },
    setSavedExcludedRules: () => undefined,
    refreshStats: async () => undefined,
    refreshDownloads: async () => undefined,
    reloadExclusions: () => undefined
  });
  const answer = await saveRules([
    {
      from: { ip: '192.168.1.40', traffic: 'all', services: [] },
      to: { ip: '192.168.1.40', mode: 'exclude', traffic: 'all', services: [] }
    }
  ]);
  assert.equal(answer, null, 'a mock-mode save reports that nothing was sent');
  assert.deepEqual(writes, [], `the mock-mode rule save sent ${JSON.stringify(writes)}`);
});
