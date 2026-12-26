import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import {
  EDGE_HOOK,
  evictionModeHook,
  eventHub,
  heldPage,
  hookStore,
  quietConsole
} from './component-hooks.mjs';
import { elementsIn, withStubs } from './component-tree.mjs';
import { declaredValue, make } from './transpile-module.mjs';

/**
 * Management > Storage edits the evicted-data mode behind a Save button. The mode in force comes
 * from the shared eviction-mode hook (the settings read, the server's push when any browser saves,
 * and the in-tab event the card raises on its own save), and the page ends every load, push and
 * save showing the server's mode with the Save button off, unless the admin holds an unsaved pick.
 *
 * The shipped Storage card runs on the shared hook store with the shipped hook, the shipped
 * reconnect hook, a stand-in hub and a stand-in window. Every settings read and every save is held
 * until the test answers it.
 */

const STORAGE = 'src/components/features/management/sections/StorageSection.tsx';
const SELECTION = 'src/hooks/useSelectionSet.ts';
const SETTINGS_CHANGED = declaredValue(
  'src/components/features/management/sections/managementStorageKeys.ts',
  'EVICTION_SETTINGS_CHANGED_EVENT'
);
const PUSH = 'EvictionSettingsChanged';
const SAVE_LABEL = 'management.sections.clients.saveChanges';
const MODES = ['show', 'showClean', 'hide', 'remove'];

/** Calls that never answer, for every read the card sends besides the held ones. */
const quietApi = (overrides) =>
  new Proxy(overrides, {
    get: (target, key) => (key in target ? target[key] : () => new Promise(() => undefined))
  });

/**
 * The Storage card, mounted for an admin.
 *
 * @returns {object} Its `heldPage` (`reads` holds the settings reads and the saves, by `api`), and
 *   `radio()`, `pick(mode)`, `saveButton()`, `savedMode()`, `push(mode)`, `reconnect()`.
 */
const mountStorage = () => {
  const { hooks, draw, unmount } = hookStore();
  const hub = eventHub();
  const window = new EventTarget();
  let page;
  const api = quietApi({
    getEvictionSettings: (...args) => page.held('getEvictionSettings')(...args),
    updateEvictionSettings: (...args) => page.held('updateEvictionSettings')(...args)
  });
  const shared = {
    useSignalR: () => hub,
    useMockMode: () => ({ mockMode: false }),
    useReconnectRefetch: make(EDGE_HOOK, 'useReconnectRefetch', hooks),
    ApiService: api,
    getErrorMessage: (error) => error.message,
    isAbortError: (error) => error?.name === 'AbortError',
    EVICTION_SETTINGS_CHANGED_EVENT: SETTINGS_CHANGED,
    window
  };
  const useEvictionMode = evictionModeHook({ hooks, hub, window, api, mockMode: false });
  const Storage = make(
    STORAGE,
    'StorageSectionContent',
    withStubs(STORAGE, {
      React: { ...React, ...hooks },
      ...hooks,
      ...shared,
      useEvictionMode,
      useSelectionSet: make(SELECTION, 'useSelectionSet', withStubs(SELECTION, hooks)),
      useTranslation: () => ({ t: (key) => key }),
      useDirectoryPermissionsContext: () => ({
        logsReadOnly: false,
        cacheReadOnly: false,
        logsExist: true,
        cacheExist: true,
        checkingPermissions: false,
        reload: () => undefined
      }),
      useConfig: () => ({ config: { dataSources: [] } }),
      useNotifications: () => ({ addNotification: () => undefined }),
      useErrorHandler: () => ({ notifyError: () => undefined }),
      useCacheRemovalActive: () => false,
      useDiskObjectCapability: () => ({ available: true, denialMessage: '' }),
      useCacheScanBlocked: () => ({ blocked: false }),
      useTimeoutCallback: () => () => undefined,
      useScheduledRemovalRefresh: () => () => undefined,
      useRepairEnd: () => undefined,
      useCompletedRemovalPruning: () => undefined,
      useHeldValue: (value) => value,
      useOperationBusy: () => false,
      useSectionExpanded: (_key, initial) => [initial, () => undefined],
      useAccordionGroupItem: () => undefined,
      useBulkRemoval: () => ({
        runEvictedRemoval: async () => undefined,
        isEvictedRemovalRunning: false
      }),
      getNginxReopenGate: () => ({ available: true, messageKey: null }),
      getNginxReopenGateForEntities: () => ({ available: true, messageKey: null }),
      MANAGEMENT_STORAGE_KEYS: {}
    })
  );
  const tree = () =>
    draw(() =>
      Storage({
        isAdmin: true,
        authMode: 'authenticated',
        mockMode: false,
        gameCacheRefreshKey: 0,
        onError: () => undefined,
        onSuccess: () => undefined,
        onDataRefresh: () => undefined
      })
    );
  page = heldPage(tree, unmount);

  const radios = () =>
    elementsIn(tree()).filter(
      (element) => element.type === 'input' && element.props.name === 'evictionMode'
    );
  /** The mode the radio shows, or null while the card draws no radio. */
  const radio = () => radios().find((input) => input.props.checked)?.props.value ?? null;
  const pick = (mode) => {
    radios()
      .find((input) => input.props.value === mode)
      .props.onChange();
    tree();
  };
  /** Whether all four choices are off; fails when only some are. */
  const modesOff = () => {
    const off = radios().filter((input) => input.props['aria-disabled'] === true).length;
    assert.ok(off === 0 || off === MODES.length, `${off} of the choices are off`);
    return off > 0;
  };
  const saveButton = () =>
    elementsIn(tree()).find(
      (element) => element.type?.name === 'Button' && element.props.children === SAVE_LABEL
    );
  /** The saved mode: the one pick that leaves the Save button off. The radio's pick is kept. */
  const savedMode = () => {
    const shown = radio();
    const saved = MODES.filter((mode) => {
      pick(mode);
      return saveButton().props.disabled;
    });
    pick(shown);
    assert.equal(saved.length, 1, `the Save button is off for ${saved.length} picks`);
    return saved[0];
  };
  return {
    ...page,
    radio,
    pick,
    modesOff,
    saveButton,
    savedMode,
    push: (mode) => hub.deliver(PUSH, { evictedDataMode: mode }),
    reconnect: async () => {
      hub.isConnected = false;
      await page.settle();
      hub.isConnected = true;
      await page.settle();
    },
    /** The held calls to `name`, oldest first. */
    callsTo: (name) => page.reads.filter((read) => read.api === name)
  };
};

/** Mounts the card, answers its first settings read with `mode` and returns it settled. */
const loadedStorage = async (mode) => {
  const storage = mountStorage();
  await storage.settle();
  storage.callsTo('getEvictionSettings')[0].resolve({ evictedDataMode: mode });
  await storage.settle();
  return storage;
};

/** Picks `mode` and clicks Save; the save stays held. */
const startSave = async (storage, mode) => {
  storage.pick(mode);
  void storage.saveButton().props.onClick();
  await storage.settle();
};

test('a first answer of hide shows hide with the Save button off', async () => {
  await quietConsole(async () => {
    const storage = await loadedStorage('hide');
    try {
      assert.equal(storage.radio(), 'hide');
      assert.equal(storage.saveButton().props.disabled, true, 'the Save button is on');
    } finally {
      storage.unmount();
    }
  });
});

test('an older read answering after a newer push leaves the pushed mode saved and shown', async () => {
  await quietConsole(async () => {
    const storage = mountStorage();
    try {
      await storage.settle();
      storage.push('remove');
      await storage.settle();
      storage.callsTo('getEvictionSettings')[0].resolve({ evictedDataMode: 'show' });
      await storage.settle();
      assert.equal(storage.radio(), 'remove');
      assert.equal(storage.saveButton().props.disabled, true, 'the Save button is on');
    } finally {
      storage.unmount();
    }
  });
});

test('an older read answering after a newer push keeps an unsaved pick', async () => {
  await quietConsole(async () => {
    const storage = await loadedStorage('show');
    try {
      storage.pick('hide');
      await storage.reconnect();
      const reads = storage.callsTo('getEvictionSettings');
      assert.equal(reads.length, 2, 'the reconnect sent no settings read');
      storage.push('remove');
      await storage.settle();
      reads[1].resolve({ evictedDataMode: 'show' });
      await storage.settle();
      assert.equal(storage.radio(), 'hide', 'the unsaved pick was replaced');
      assert.equal(storage.savedMode(), 'remove');
    } finally {
      storage.unmount();
    }
  });
});

test('a push during a save leaves the pushed mode shown with the Save button off', async () => {
  await quietConsole(async () => {
    const storage = await loadedStorage('show');
    try {
      await startSave(storage, 'hide');
      storage.push('remove');
      await storage.settle();
      storage.callsTo('updateEvictionSettings')[0].resolve({ evictedDataMode: 'hide' });
      await storage.settle();
      assert.equal(storage.radio(), 'remove');
      assert.equal(storage.saveButton().props.disabled, true, 'the Save button is on');
    } finally {
      storage.unmount();
    }
  });
});

test('a save no push overtakes ends on its answer with the Save button off', async () => {
  await quietConsole(async () => {
    const storage = await loadedStorage('show');
    try {
      await startSave(storage, 'hide');
      storage.callsTo('updateEvictionSettings')[0].resolve({ evictedDataMode: 'hide' });
      await storage.settle();
      assert.equal(storage.radio(), 'hide');
      assert.equal(storage.saveButton().props.disabled, true, 'the Save button is on');
    } finally {
      storage.unmount();
    }
  });
});

test('starting a save leaves the radio on the pick', async () => {
  await quietConsole(async () => {
    const storage = await loadedStorage('show');
    try {
      await startSave(storage, 'hide');
      assert.equal(storage.callsTo('updateEvictionSettings').length, 1, 'no save was sent');
      assert.equal(storage.radio(), 'hide');
    } finally {
      storage.unmount();
    }
  });
});

// The card hears its own in-tab event through the hook, which moves the hook's request counter. A
// save that read the counter after raising that event would take itself for overtaken and skip
// its own answer, so a server answer that differs from the pick would leave the pick shown.
test("a save's own in-tab event does not count as a push", async () => {
  await quietConsole(async () => {
    const storage = await loadedStorage('show');
    try {
      await startSave(storage, 'hide');
      storage.callsTo('updateEvictionSettings')[0].resolve({ evictedDataMode: 'showClean' });
      await storage.settle();
      assert.equal(storage.radio(), 'showClean');
      assert.equal(storage.saveButton().props.disabled, true, 'the Save button is on');
    } finally {
      storage.unmount();
    }
  });
});

for (const answered of [true, false])
  test(`the mode cannot be changed during a save, and can be after it ${answered ? 'was stored' : 'failed'}`, async () => {
    await quietConsole(async () => {
      const storage = await loadedStorage('show');
      try {
        await startSave(storage, 'hide');
        assert.equal(storage.modesOff(), true, 'the choices are on during the save');
        storage.pick('remove');
        assert.equal(storage.radio(), 'hide', 'a pick during the save changed the mode');

        const [save] = storage.callsTo('updateEvictionSettings');
        if (answered) save.resolve({ evictedDataMode: 'hide' });
        else save.reject(new Error('disk full'));
        await storage.settle();
        assert.equal(storage.modesOff(), false, 'the choices stayed off');
        assert.equal(storage.radio(), 'hide');
        assert.equal(storage.savedMode(), answered ? 'hide' : 'show');
      } finally {
        storage.unmount();
      }
    });
  });
