import assert from 'node:assert/strict';
import test from 'node:test';
import typescript from 'typescript';
import { evictionModeHook, eventHub, heldPage, hookStore } from './component-hooks.mjs';
import { attributeOf, tagNameOf } from './source-contracts.mjs';
import { bindLifted, collectNodes, findSoleNode, parseSource } from './transpile-module.mjs';

/**
 * The Dashboard's Downloads card and the eviction mode the Dashboard reads beside it.
 *
 * The mode decides whether the "evicted included" badge shows. It arrives three ways: the settings
 * read, the server's push when any browser saves, and the in-tab event the Storage card raises on
 * its own save. The newest one wins, so a read sent before a save cannot answer after it and put
 * the old mode back.
 */

const DASHBOARD = 'src/components/features/dashboard/Dashboard.tsx';
const PANEL = 'src/components/features/dashboard/RecentDownloadsPanel.tsx';
const SAVED_HERE = 'eviction-settings-changed';

const panel = parseSource(PANEL, typescript.ScriptKind.TSX);

/** Every JSX element drawn under `node` whose tag is `tag`. */
const drawn = (node, tag) => collectNodes(node, (child) => tagNameOf(child) === tag);

/** The arrow `const name = ...` declares in the panel file. */
const componentNamed = (name) =>
  findSoleNode(
    panel,
    `${name} declaration`,
    (node) => typescript.isVariableDeclaration(node) && node.name.getText(panel) === name
  ).initializer;

/** The text of a JSX attribute's value, quotes and braces included. */
const attributeText = (element, name) =>
  attributeOf(panel, element, name)?.initializer?.getText(panel);

test('both tabs draw one row: the service icon, the hit bar, and no colored percent', () => {
  for (const name of ['RecentDownloadItem', 'ActiveDownloadItem']) {
    assert.equal(drawn(componentNamed(name), 'DownloadRow').length, 1, `${name} draws DownloadRow`);
    assert.equal(
      collectNodes(componentNamed(name), (node) => node.getText?.(panel) === "'rdl-row'").length,
      0,
      `${name} draws no row markup of its own`
    );
  }
  const row = componentNamed('DownloadRow');
  assert.equal(drawn(row, 'ServiceIcon').length, 1, 'one icon per row');
  assert.equal(drawn(row, 'HitBar').length, 1);
  const text = panel.getFullText();
  for (const gone of ['HIT_TIER_CLASS', 'efficiencyTier', 'rdl-live-dot']) {
    assert.equal(text.includes(gone), false, `${gone} is gone from the card`);
  }
});

test('the list sits in the Dashboard well with a line between rows, and the card ends on its stat strip', () => {
  const text = panel.getFullText();
  for (const kept of ['well-surface dash-well', 'divided-list']) {
    assert.equal(text.includes(kept), true, `the list is drawn with ${kept}`);
  }
  assert.equal(text.includes('dash-readout'), true, 'the card ends on its dash-readout stat strip');
  const showAll = drawn(panel, 'Button').filter((button) =>
    button.getText(panel).includes("'dashboard.downloads.showAll'")
  );
  assert.equal(showAll.length, 1, 'one Show all link under the list');
  assert.equal(attributeText(showAll[0], 'variant'), '"transparent"');
});

test('the list view and both filters sit in one settings menu, and the title line has no dot', () => {
  assert.equal(drawn(panel, 'SettingsMenu').length, 1, 'one settings menu holds them');
  assert.equal(
    drawn(panel, 'EnhancedDropdown').length,
    0,
    'the filters are choices inside the menu, never a picker field'
  );
  const filterRows = drawn(panel, 'div').filter(
    (element) => attributeText(element, 'className') === '"rdl-filters"'
  );
  assert.equal(filterRows.length, 0, 'no filter row sits under the tabs');

  const titleRow = drawn(panel, 'div').find(
    (element) => attributeText(element, 'className') === '"rdl-title-row"'
  );
  assert.ok(titleRow, 'the title line');
  assert.equal(drawn(titleRow, 'StatusDot').length, 0, 'the title line draws no dot');
});

/** The statements of the Dashboard body that decide `evictedDataMode`, lifted as they ship. */
const evictionModeSource = () => {
  const sourceFile = parseSource(DASHBOARD, typescript.ScriptKind.TSX);
  const statementDeclaring = (name) =>
    findSoleNode(
      sourceFile,
      `${name} statement`,
      (node) =>
        typescript.isVariableStatement(node) &&
        node.declarationList.declarations.some(
          (declaration) => declaration.name.getText(sourceFile) === name
        )
    );
  // Everything between the subtitle line and the evicted count that follows the mode.
  const first = statementDeclaring('failedToLoadSubtitle');
  const last = statementDeclaring('evictedGamesCount');
  const { statements } = first.parent;
  const body = statements
    .slice(statements.indexOf(first) + 1, statements.indexOf(last))
    .map((statement) => statement.getText(sourceFile))
    .join('\n');
  return `() => {\n${body}\nreturn evictedDataMode;\n}`;
};

/** The Dashboard's mode on its own hook store, with every settings read held until answered. */
const mountEvictionMode = ({ mockMode = false } = {}) => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const window = new EventTarget();
  let page;
  const ApiService = {
    getEvictionSettings: (...args) => page.held('getEvictionSettings')(...args)
  };
  const shared = { ...hooks, ApiService, EVICTION_SETTINGS_CHANGED_EVENT: SAVED_HERE, window };
  const useEvictionMode = evictionModeHook({ hooks, hub, window, api: ApiService, mockMode });
  const readMode = bindLifted(evictionModeSource(), {
    ...shared,
    useEvictionMode,
    mockMode,
    isConnected: true,
    on: hub.on,
    off: hub.off
  });
  page = heldPage(() => draw(readMode), unmount);
  page.drawOnce();
  return { ...page, hub, window };
};

test('an older eviction-mode read answering after a newer push keeps the newer mode', async () => {
  const dashboard = mountEvictionMode();
  assert.equal(dashboard.reads.length, 1, 'the Dashboard reads the mode once');

  dashboard.hub.deliver('EvictionSettingsChanged', { evictedDataMode: 'hide' });
  await dashboard.settle();
  assert.equal(dashboard.drawOnce(), 'hide', 'the push shows at once');

  dashboard.reads[0].resolve({ evictedDataMode: 'show' });
  await dashboard.settle();
  assert.equal(dashboard.drawOnce(), 'hide', 'the read sent before the save does not undo it');
  dashboard.unmount();
});

test("this tab's own save beats an older read the same way", async () => {
  const dashboard = mountEvictionMode();
  dashboard.window.dispatchEvent(
    new CustomEvent(SAVED_HERE, { detail: { evictedDataMode: 'showClean' } })
  );
  dashboard.reads[0].resolve({ evictedDataMode: 'hide' });
  await dashboard.settle();
  assert.equal(dashboard.drawOnce(), 'showClean');
  dashboard.unmount();
});

test('a failed read shows no mode, and mock mode shows evicted games without a read', async () => {
  const failed = mountEvictionMode();
  failed.reads[0].reject(new Error('offline'));
  await failed.settle();
  assert.equal(failed.drawOnce(), null, 'no "evicted included" badge from a read that failed');
  failed.unmount();

  const mock = mountEvictionMode({ mockMode: true });
  await mock.settle();
  assert.equal(mock.drawOnce(), 'show');
  assert.equal(mock.reads.length, 0, 'mock mode has no stored setting to read');
  mock.unmount();
});
