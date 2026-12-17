import assert from 'node:assert/strict';
import test from 'node:test';
import { eventHub, heldPage, hookStore, readsSentBy } from './component-hooks.mjs';
import { elementsIn, inert, ofType } from './component-tree.mjs';
import { countsRow, mountLogRemoval } from './removal-managers.mjs';
import { themeManagerOn } from './theme-page.mjs';
import { make } from './transpile-module.mjs';

const AccordionSection = inert('AccordionSection');
const DatasourceListItem = inert('DatasourceListItem');

const loadedThemes = {
  themes: [{ meta: { id: 'dark-default', name: 'Dark Default', isDefault: true }, colors: {} }],
  loadError: null
};

test('ThemeManager keeps loading up when a mount read ends before a reconnect read', async () => {
  for (const mountEnding of ['answers', 'fails']) {
    const { hooks, draw, unmount } = hookStore();
    const hub = eventHub();
    hub.isConnected = false;
    const noop = () => undefined;
    const notifications = { addNotification: noop };
    const errorHandler = { notifyError: noop };
    let page;
    const Manager = themeManagerOn(hooks, {
      AccordionSection,
      useSignalR: () => hub,
      useReconnectRefetch: make('src/hooks/useReconnectRefetch.ts', 'useReconnectRefetch', hooks),
      useNotifications: () => notifications,
      useErrorHandler: () => errorHandler,
      useThemePreview: () => null,
      themeService: {
        loadThemes: (...args) => page.held('loadThemes')(...args),
        getCurrentThemeId: () => 'dark-default',
        getOriginalThemeBeforePreview: () => null,
        getPreviewTheme: () => null
      }
    });
    const drawOnce = () => draw(() => Manager({ isAdmin: true }));
    page = heldPage(drawOnce, unmount);
    const screen = () => {
      const tree = page.drawOnce();
      const elements = elementsIn(tree, () => undefined);
      const refreshItem = elements.find(
        (element) =>
          element.type?.name === 'ActionMenuItem' &&
          element.props.children === 'management.themes.refreshThemes'
      );
      return {
        loadingState: elements.some((element) => element.type?.name === 'LoadingState'),
        refreshDisabled: refreshItem?.props.disabled
      };
    };

    try {
      await page.settle();
      assert.equal(page.reads.length, 1, `(${mountEnding}) mount sent no theme read`);
      assert.deepEqual(
        screen(),
        { loadingState: true, refreshDisabled: true },
        `(${mountEnding}) loading should stay up while mount read is in flight`
      );

      const reconnectReads = await readsSentBy(page, () => {
        hub.isConnected = true;
      });
      assert.equal(reconnectReads.length, 1, `(${mountEnding}) reconnect sent no theme read`);
      const [mountRead] = page.reads;
      const [reconnectRead] = reconnectReads;

      if (mountEnding === 'fails') {
        mountRead.reject(new Error('stale theme load failed'));
        await page.settle();
      } else {
        await page.answer([mountRead], loadedThemes);
      }

      assert.deepEqual(
        screen(),
        { loadingState: true, refreshDisabled: true },
        `(${mountEnding}) mount read settling cleared loading while the reconnect read was still out`
      );

      await page.answer([reconnectRead], loadedThemes);
      assert.deepEqual(
        screen(),
        { loadingState: false, refreshDisabled: false },
        `(${mountEnding}) loading did not clear after the newest reconnect read answered`
      );
    } finally {
      page.unmount();
    }
  }
});

test('LogRemovalManager re-reads counts on DirectoryPermissionsChanged and clears a failed row', async () => {
  const card = mountLogRemoval({ DatasourceListItem });
  const failedRow = [
    {
      ...countsRow(false, 0),
      countFailed: true,
      serviceCounts: {}
    }
  ];
  const countedRow = [countsRow(false, 1200)];
  const inspect = () => {
    const tree = card.drawOnce();
    const item = elementsIn(tree).find((element) => element.type === DatasourceListItem);
    return {
      statusBadge: item?.props.statusBadge,
      errorBlocks: ofType(tree, 'ErrorBlock').length
    };
  };

  try {
    await card.settle();
    assert.equal(card.reads.length, 1, 'initial counts read was not sent');
    await card.answer([card.reads[0]], failedRow);
    assert.deepEqual(inspect(), {
      statusBadge: 'management.logRemoval.labels.countUnavailable',
      errorBlocks: 1
    });

    const reads = await readsSentBy(card, () =>
      card.hub.deliver('DirectoryPermissionsChanged', {})
    );
    assert.equal(reads.length, 1, 'DirectoryPermissionsChanged did not start one counts read');

    await card.answer([reads[0]], countedRow);
    assert.deepEqual(inspect(), {
      statusBadge: '1200 management.logRemoval.labels.entries',
      errorBlocks: 0
    });
  } finally {
    card.unmount();
  }
});
