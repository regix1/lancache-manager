import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn } from './component-tree.mjs';
import { assertOk, failedAttempt } from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bareAnswer, noAnswer, reply } from './sign-out-auth-service.mjs';
import {
  customTheme,
  dialogIn,
  mountEditorView,
  openDeleteAll,
  SELECTED_THEME,
  themeManagerOn,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { nameOf } from './stored-theme-files.mjs';
import { declaredValue, moduleUrl } from './transpile-module.mjs';

// Checks ThemeManager save repaint errors, active and previewed community theme edits across reload,
// failed delete-all cleanup requests, stored theme preference clearing on delete, and save request
// timeouts releasing the Create and Edit dialogs.

const SAVE_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');

const EDIT_MODAL = 'src/components/modals/theme/EditThemeModal.tsx';
const CREATE_MODAL = 'src/components/modals/theme/CreateThemeModal.tsx';

let reloadLoads = 0;

const communityTheme = (id) => {
  const base = customTheme(id);
  return { ...base, meta: { ...base.meta, isCommunityTheme: true } };
};

const cleanupModalIn = (tree) =>
  elementsIn(tree).find(
    (el) =>
      el.type?.name === 'ConfirmationModal' &&
      elementsIn(el.props.children).some(
        (child) =>
          child.type?.name === 'Trans' &&
          child.props.values?.name === 'modals.theme.delete.allCustomThemes'
      )
  );

const singleDeleteModalIn = (tree) =>
  elementsIn(tree).find(
    (el) =>
      el.type?.name === 'ConfirmationModal' &&
      elementsIn(el.props.children).some(
        (child) =>
          child.type?.name === 'Trans' &&
          child.props.values?.name !== 'modals.theme.delete.allCustomThemes'
      )
  );

const mountManager = ({
  page,
  themes,
  selectedTheme,
  previewTheme = null,
  onSetPreference,
  onSetOptimisticPreference = () => undefined
}) => {
  const notified = [];
  let reloads = 0;
  let listReads = 0;
  let serverSelected = selectedTheme;
  let optimisticSelected = null;
  const preferenceSaves = [];

  globalThis.window = Object.assign(new EventTarget(), {
    location: { reload: () => (reloads += 1) }
  });

  page.themeService.loadThemes = async () => {
    listReads += 1;
    return {
      themes: [...page.themeService.getBuiltInThemes(), ...themes()],
      loadError: null
    };
  };

  const { hooks, draw, unmount } = hookStore();
  const Manager = themeManagerOn(hooks, {
    themeService: page.themeService,
    preferencesService: {
      setPreference: async (key, value) => {
        preferenceSaves.push([key, value]);
        if (onSetPreference) return onSetPreference(key, value);
        if (key === 'selectedTheme') serverSelected = value;
        return 'saved';
      }
    },
    ApiService: {
      getFetchOptions: (options) => options,
      readRefusedSave: async (response) => {
        const { error, current } = await response.clone().json();
        return error === 'changed-elsewhere' ? current : null;
      }
    },
    API_BASE: '/api',
    assertOk,
    failedAttempt,
    useNotifications: () => ({
      addNotification: (notice) => notified.push([notice.message, notice.details])
    }),
    useErrorHandler: () => ({
      notifyError: (...args) => notified.push(args)
    }),
    useSessionPreferences: () => ({
      currentPreferences: { selectedTheme: serverSelected },
      setOptimisticPreference: (key, value) => {
        if (key === 'selectedTheme') optimisticSelected = value;
        onSetOptimisticPreference(key, value);
      }
    }),
    useThemePreview: () => previewTheme
  });

  const drawn = () => elementsIn(draw(() => Manager({ isAdmin: true })));
  const card = (id) =>
    drawn().find((el) => el.type?.name === 'ThemeCard' && el.props.theme.meta.id === id);

  return {
    drawn,
    card,
    notified,
    preferenceSaves,
    getReloads: () => reloads,
    getListReads: () => listReads,
    getServerSelected: () => serverSelected,
    // Another window of this account picks a theme: the stored choice moves and its push arrives.
    chooseElsewhere: (themeId) => {
      serverSelected = themeId;
    },
    getOptimisticSelected: () => optimisticSelected,
    unmount
  };
};

// Loads a fresh theme service reading the same storage and server preference as before reload.
const reloadPaintedTheme = async (priorStore, serverSelected, serveFetch) => {
  globalThis.__reloadThemeStore = priorStore;
  globalThis.__reloadServerPreferences = { selectedTheme: serverSelected };
  try {
    const reloaded = await themePage({
      '@utils/storage': moduleUrl(
        `// reload ${++reloadLoads}
        export const storage = {
          getItem: (k) => globalThis.__reloadThemeStore.getItem(k),
          setItem: (k, v) => globalThis.__reloadThemeStore.setItem(k, v),
          removeItem: (k) => globalThis.__reloadThemeStore.removeItem(k)
        };`
      ),
      './preferences.service': moduleUrl(
        `export default {
          readPreferences: async () => globalThis.__reloadServerPreferences
        };`
      )
    });
    globalThis.window = new EventTarget();
    globalThis.fetch = serveFetch;
    await quietConsole(() => reloaded.themeService.reloadThemeAfterAuth(true));
    return reloaded.painted.at(-1);
  } finally {
    delete globalThis.__reloadThemeStore;
    delete globalThis.__reloadServerPreferences;
  }
};

const themeRouteFor = (files) => async (url) => {
  const id = String(url).split('/themes/').at(-1);
  return files.has(id) ? reply(200, files.get(id)) : bareAnswer(404);
};

test('saving the active theme reports updateFailed and reloads the list when the repaint read fails', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];
    const cases = [
      {
        label: 'custom theme with network failure',
        edited: customTheme('custom-neon'),
        savedId: 'custom-neon',
        failRead: () => noAnswer()
      },
      {
        label: 'custom theme with HTTP 503',
        edited: customTheme('custom-neon'),
        savedId: 'custom-neon',
        failRead: () => bareAnswer(503)
      },
      {
        label: 'community theme with network failure',
        edited: communityTheme('community-neon'),
        savedId: 'community-neon-custom',
        failRead: () => noAnswer()
      },
      {
        label: 'community theme with HTTP 503',
        edited: communityTheme('community-neon'),
        savedId: 'community-neon-custom',
        failRead: () => bareAnswer(503)
      }
    ];

    for (const entry of cases) {
      const page = await themePage();
      page.themeService.currentTheme = entry.edited;
      let uploads = 0;
      const manager = mountManager({
        page,
        themes: () => [entry.edited],
        selectedTheme: entry.edited.meta.id
      });
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
          uploads += 1;
          return reply(200, { version: 'v2' });
        }
        if (pathname === `/api/themes/${entry.savedId}`) {
          return entry.failRead();
        }
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        const listReadsBefore = manager.getListReads();
        manager.card(entry.edited.meta.id).props.onEdit(entry.edited);
        const editor = dialogIn(manager, 'EditThemeModal');

        let rejected = null;
        await quietConsole(async () => {
          try {
            await editor.onSave();
          } catch (error) {
            rejected = error;
          }
          await turns(4);
        });

        assert.equal(uploads, 1, `${entry.label}: edit upload must be sent once`);
        if (rejected !== null) {
          failures.push(`${entry.label}: onSave rejected with ${rejected}`);
        }
        if (manager.getReloads() > 0) {
          failures.push(`${entry.label}: reloaded the page after failed repaint read`);
        }
        const shown = manager.notified.map(([message]) => message);
        if (!shown.includes('management.themes.notifications.updateFailed')) {
          failures.push(
            `${entry.label}: showed ${JSON.stringify(shown)} instead of management.themes.notifications.updateFailed`
          );
        }
        if (manager.getListReads() <= listReadsBefore) {
          failures.push(`${entry.label}: did not reload the theme list after failed repaint read`);
        }
      } finally {
        manager.unmount();
      }
    }

    assert.deepEqual(failures, []);
  });
});

test('editing a community theme that is chosen or previewed keeps the edited copy after reload', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];
    const original = communityTheme('community-neon');
    const copy = customTheme('community-neon-custom');
    const files = new Map([
      [original.meta.id, original],
      [copy.meta.id, copy]
    ]);

    for (const mode of ['chosen', 'previewed']) {
      const page = await themePage();
      globalThis.window = new EventTarget();
      const selectedTheme = mode === 'chosen' ? original.meta.id : 'dark-default';
      const previewTheme = mode === 'previewed' ? original.meta.id : null;
      page.store.setItem(SELECTED_THEME, selectedTheme);
      if (mode === 'previewed') {
        page.themeService.setOriginalThemeBeforePreview('dark-default');
        page.themeService.setPreviewTheme(original.meta.id);
      }
      page.themeService.currentTheme = original;

      const manager = mountManager({
        page,
        themes: () => [original],
        selectedTheme,
        previewTheme
      });
      let uploads = 0;
      const serveThemes = themeRouteFor(files);
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
          uploads += 1;
          return reply(200, { version: 'v2' });
        }
        return serveThemes(url);
      };

      try {
        manager.drawn();
        await turns(4);
        manager.card(original.meta.id).props.onEdit(original);
        const editor = dialogIn(manager, 'EditThemeModal');

        await quietConsole(async () => {
          await editor.onSave();
          await turns(4);
        });

        assert.equal(uploads, 1, `${mode}: edit upload must be sent once`);
        const serverSelected = manager.getServerSelected();
        const previewAfterSave = page.themeService.getPreviewTheme();
        const reloadedTheme = await reloadPaintedTheme(page.store, serverSelected, serveThemes);

        if (mode === 'chosen') {
          if (serverSelected !== copy.meta.id) {
            failures.push(
              `chosen community theme kept server selectedTheme '${serverSelected}' instead of '${copy.meta.id}'`
            );
          }
          if (reloadedTheme !== copy.meta.id) {
            failures.push(
              `chosen community theme painted '${reloadedTheme}' after reload instead of '${copy.meta.id}'`
            );
          }
        } else {
          if (serverSelected !== 'dark-default') {
            failures.push(
              `previewed community theme overwrote server selectedTheme with '${serverSelected}'`
            );
          }
          if (previewAfterSave !== copy.meta.id) {
            failures.push(
              `previewed community theme kept preview '${previewAfterSave}' instead of '${copy.meta.id}'`
            );
          }
          if (reloadedTheme !== copy.meta.id) {
            failures.push(
              `previewed community theme painted '${reloadedTheme}' after reload instead of '${copy.meta.id}'`
            );
          }
        }
      } finally {
        manager.unmount();
      }
    }

    assert.deepEqual(failures, []);
  });
});

test('delete all custom themes reports cleanupFailed, avoids reload, and keeps list accurate when deletes return HTTP 500', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];
    const cases = [
      {
        label: 'all deletes return 500 while a custom theme is active',
        selectedTheme: 'one',
        statuses: { one: 500, two: 500 }
      },
      {
        label: 'first delete succeeds and second returns 500',
        selectedTheme: 'dark-default',
        statuses: { one: 200, two: 500 }
      }
    ];

    for (const entry of cases) {
      const one = customTheme('one');
      const two = customTheme('two');
      const files = new Map([
        ['one', one],
        ['two', two]
      ]);
      const page = await themePage();
      page.themeService.currentTheme =
        entry.selectedTheme === 'one'
          ? one
          : page.themeService.getBuiltInThemes().find((theme) => theme.meta.id === 'dark-default');

      const manager = mountManager({
        page,
        themes: () => [...files.values()],
        selectedTheme: entry.selectedTheme
      });
      const deleted = [];
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname.startsWith('/api/themes/') && (options.method ?? 'GET') === 'DELETE') {
          const id = pathname.slice('/api/themes/'.length);
          const status = entry.statuses[id];
          deleted.push([id, status]);
          if (status === 200) {
            files.delete(id);
            return reply(200, { success: true, filesDeleted: [`${id}.toml`], errors: [] });
          }
          return bareAnswer(status);
        }
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        const listReadsBefore = manager.getListReads();
        openDeleteAll(manager.drawn());
        const modal = cleanupModalIn(manager.drawn());
        assert.ok(modal, `${entry.label}: cleanup confirmation modal must exist`);

        await quietConsole(async () => {
          await modal.props.onConfirm();
          await turns(4);
        });

        assert.ok(deleted.length >= 1, `${entry.label}: at least one DELETE must be sent`);
        const shown = manager.notified.map(([message]) => message);
        if (!shown.includes('management.themes.notifications.cleanupFailed')) {
          failures.push(
            `${entry.label}: showed ${JSON.stringify(shown)} instead of management.themes.notifications.cleanupFailed`
          );
        }
        if (manager.getReloads() > 0) {
          failures.push(`${entry.label}: reloaded the page after refused DELETE`);
        }
        if (entry.selectedTheme === 'one' && page.painted.includes('dark-default')) {
          failures.push(
            `${entry.label}: repainted dark-default even though active theme 'one' was refused`
          );
        }
        if (entry.statuses.one === 200) {
          if (manager.getListReads() <= listReadsBefore) {
            failures.push(`${entry.label}: did not reload the theme list after partial delete`);
          }
          const cardIds = manager
            .drawn()
            .filter((el) => el.type?.name === 'ThemeCard')
            .map((el) => el.props.theme.meta.id);
          if (cardIds.includes('one') || !cardIds.includes('two')) {
            failures.push(
              `${entry.label}: expected only 'two' after reload, got ${JSON.stringify(cardIds)}`
            );
          }
        }
      } finally {
        manager.unmount();
      }
    }

    assert.deepEqual(failures, []);
  });
});

test('deleting the active theme or all custom themes updates stored selectedTheme without overwriting a built-in choice', async () => {
  await withBrowserGlobals(async () => {
    const failures = [];

    const runDeleteCase = async ({
      label,
      action,
      initialThemes,
      selectedTheme,
      expectedStored,
      expectOptimistic,
      recreateAfterDelete,
      expectedReloadTheme
    }) => {
      const files = new Map(initialThemes.map((theme) => [theme.meta.id, theme]));
      const page = await themePage();
      page.store.setItem(SELECTED_THEME, selectedTheme);
      const activeBuiltIn = page.themeService
        .getBuiltInThemes()
        .find((theme) => theme.meta.id === selectedTheme);
      page.themeService.currentTheme = files.get(selectedTheme) ?? activeBuiltIn;

      const manager = mountManager({
        page,
        themes: () => [...files.values()],
        selectedTheme
      });
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname.startsWith('/api/themes/') && (options.method ?? 'GET') === 'DELETE') {
          const id = pathname.slice('/api/themes/'.length);
          files.delete(id);
          return reply(200, { success: true, filesDeleted: [`${id}.toml`], errors: [] });
        }
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        await quietConsole(async () => {
          if (action === 'delete-foo') {
            manager.card('foo').props.onDelete('foo', 'foo');
            const modal = singleDeleteModalIn(manager.drawn());
            assert.ok(modal, `${label}: delete confirmation modal must exist`);
            await modal.props.onConfirm();
          } else {
            openDeleteAll(manager.drawn());
            const modal = cleanupModalIn(manager.drawn());
            assert.ok(modal, `${label}: cleanup confirmation modal must exist`);
            await modal.props.onConfirm();
          }
          await turns(4);
        });

        const serverSelected = manager.getServerSelected();
        if (serverSelected !== expectedStored) {
          failures.push(
            `${label}: stored selectedTheme was '${serverSelected}' instead of '${expectedStored}'`
          );
        }
        if (expectOptimistic && manager.getOptimisticSelected() !== expectedStored) {
          failures.push(
            `${label}: optimistic selectedTheme was '${manager.getOptimisticSelected()}' instead of '${expectedStored}'`
          );
        }

        if (recreateAfterDelete) {
          files.set(recreateAfterDelete.meta.id, recreateAfterDelete);
        }
        const reloadedTheme = await reloadPaintedTheme(
          page.store,
          serverSelected,
          themeRouteFor(files)
        );
        if (reloadedTheme !== expectedReloadTheme) {
          failures.push(
            `${label}: reload painted '${reloadedTheme}' instead of '${expectedReloadTheme}'`
          );
        }
      } finally {
        manager.unmount();
      }
    };

    await runDeleteCase({
      label: 'deleting active custom theme foo',
      action: 'delete-foo',
      initialThemes: [customTheme('foo')],
      selectedTheme: 'foo',
      expectedStored: 'dark-default',
      expectOptimistic: true,
      recreateAfterDelete: customTheme('foo'),
      expectedReloadTheme: 'dark-default'
    });

    await runDeleteCase({
      label: 'deleting non-active custom theme foo while light-default is chosen',
      action: 'delete-foo',
      initialThemes: [customTheme('foo')],
      selectedTheme: 'light-default',
      expectedStored: 'light-default',
      expectOptimistic: false,
      recreateAfterDelete: null,
      expectedReloadTheme: 'light-default'
    });

    await runDeleteCase({
      label: 'deleting all custom themes while foo is chosen',
      action: 'cleanup',
      initialThemes: [customTheme('foo'), customTheme('bar')],
      selectedTheme: 'foo',
      expectedStored: 'dark-default',
      expectOptimistic: false,
      recreateAfterDelete: customTheme('foo'),
      expectedReloadTheme: 'dark-default'
    });

    await runDeleteCase({
      label: 'deleting all custom themes while light-default is chosen',
      action: 'cleanup',
      initialThemes: [customTheme('foo')],
      selectedTheme: 'light-default',
      expectedStored: 'light-default',
      expectOptimistic: false,
      recreateAfterDelete: null,
      expectedReloadTheme: 'light-default'
    });

    assert.deepEqual(failures, []);
  });
});

/**
 * A server that holds theme files as `ThemeController.UploadThemeAsync` does: a create of a name
 * that is taken is numbered, or refused when it has to keep its id, and an edit is taken only from
 * the version it expects. `hold` keeps the next upload's answer back.
 */
const themesServer = (themes, themeService) => {
  const files = new Map(
    themes.map((theme) => [theme.meta.id, { theme, content: themeService.exportTheme(theme) }])
  );
  let versions = 0;
  for (const file of files.values()) file.version = file.theme.fileVersion;
  const server = { files, uploads: [], hold: null };
  server.fetch = async (url, options = {}) => {
    const pathname = new URL(String(url), 'http://localhost').pathname;
    if (pathname !== '/api/themes/upload') {
      const file = files.get(pathname.split('/').at(-1));
      return file ? reply(200, file.theme) : bareAnswer(404);
    }
    const { body } = options;
    const file = body.get('file');
    const content = await file.text();
    const expected = body.get('expectedVersion');
    let id = file.name.replace(/\.toml$/, '');
    server.uploads.push({ id, expected, createOnly: body.get('createOnly') === 'true' });
    const held = server.hold;
    server.hold = null;
    if (held) await held.promise;
    if (body.get('createOnly') === 'true' && files.has(id)) {
      if (body.get('keepId') === 'true') return reply(409, { error: 'That name is taken' });
      id = `${id}-1`;
    }
    if (expected !== null && files.get(id)?.version !== expected)
      return reply(409, { error: 'changed-elsewhere', current: files.get(id) });
    const version = `saved-${++versions}`;
    files.set(id, { theme: customTheme(id), content, version });
    return reply(200, { success: true, themeId: id, version });
  };
  return server;
};

test('text typed while a theme is being saved stays, and the next Save stores it on the same theme', async () => {
  await withBrowserGlobals(async () => {
    for (const mode of ['edit', 'create']) {
      for (const typing of [true, false]) {
        const label = `${mode}, ${typing ? 'typed during the save' : 'nothing typed'}`;
        const mine = { ...customTheme('mine'), fileVersion: 'opened' };
        const page = await themePage();
        page.themeService.currentTheme = page.themeService.getBuiltInThemes()[0];
        const server = themesServer([mine], page.themeService);
        const manager = mountManager({
          page,
          themes: () => [mine],
          selectedTheme: 'dark-default'
        });
        globalThis.fetch = server.fetch;
        try {
          manager.drawn();
          await turns(4);
          const [name, form, setForm] =
            mode === 'edit'
              ? ['EditThemeModal', 'editedTheme', 'setEditedTheme']
              : ['CreateThemeModal', 'newTheme', 'setNewTheme'];
          if (mode === 'edit') manager.card('mine').props.onEdit(mine);
          else
            buttonLabeled(
              manager.drawn(),
              'management.themes.customize.createNewTheme'
            ).props.onClick();
          const write = (changes) =>
            dialogIn(manager, name)[setForm]((prev) => ({ ...prev, ...changes }));
          write({ name: 'First', description: 'first text' });
          const answer = deferred();
          server.hold = answer;
          const first = dialogIn(manager, name).onSave();
          await turns(2);
          if (typing) write({ description: 'second text', primaryColor: '#123456' });
          manager.drawn();
          answer.resolve();
          await first;
          await turns(4);
          const id = mode === 'edit' ? 'mine' : 'first';
          assert.equal(server.uploads.length, 1, label);
          if (!typing) {
            assert.equal(dialogIn(manager, name).opened, false, `${label}: did not close`);
            continue;
          }

          const shown = dialogIn(manager, name);
          assert.equal(shown.opened, true, `${label}: the dialog closed over the newer text`);
          assert.equal(shown[form].description, 'second text', label);
          assert.equal(shown[form].primaryColor, '#123456', label);
          assert.equal(shown.loading, false, label);
          await shown.onSave();
          await turns(4);
          assert.equal(dialogIn(manager, name).opened, false, `${label}: second save stays open`);
          assert.deepEqual(
            server.uploads[1],
            { id, expected: 'saved-1', createOnly: false },
            `${label}: the second save did not edit the stored theme`
          );
          assert.deepEqual(
            [...server.files.keys()],
            mode === 'edit' ? ['mine'] : ['mine', 'first'],
            label
          );
          assert.match(server.files.get(id).content, /second text/, label);
          assert.match(server.files.get(id).content, /#123456/, label);
          assert.equal(manager.getReloads(), 0, label);
        } finally {
          manager.unmount();
        }
      }
    }
  });
});

test('a create that stays open keeps the typed text and says so when another admin edits the theme', async () => {
  await withBrowserGlobals(async () => {
    const page = await themePage();
    page.themeService.currentTheme = page.themeService.getBuiltInThemes()[0];
    const server = themesServer([], page.themeService);
    const manager = mountManager({ page, themes: () => [], selectedTheme: 'dark-default' });
    globalThis.fetch = server.fetch;
    try {
      manager.drawn();
      await turns(4);
      buttonLabeled(manager.drawn(), 'management.themes.customize.createNewTheme').props.onClick();
      const write = (changes) =>
        dialogIn(manager, 'CreateThemeModal').setNewTheme((prev) => ({ ...prev, ...changes }));
      write({ name: 'First' });
      const answer = deferred();
      server.hold = answer;
      const first = dialogIn(manager, 'CreateThemeModal').onSave();
      await turns(2);
      write({ description: 'typed later' });
      manager.drawn();
      answer.resolve();
      await first;
      const stored = server.files.get('first');
      Object.assign(stored, { version: 'of-another-admin', content: 'name = "Theirs"' });
      await quietConsole(() => dialogIn(manager, 'CreateThemeModal').onSave());
      const shown = dialogIn(manager, 'CreateThemeModal');
      assert.equal(shown.opened, true);
      assert.equal(shown.newTheme.description, 'typed later');
      assert.equal(shown.saveError.text, 'common.changedElsewhere.title');
      assert.equal(nameOf(server.files.get('first').content), 'Theirs');
    } finally {
      manager.unmount();
    }
  });
});

test('a community theme in use ends on its stored copy after save, type, save and after save, type, discard', async () => {
  await withBrowserGlobals(async () => {
    for (const mode of ['chosen', 'previewed', 'not in use', 'another theme chosen meanwhile']) {
      for (const end of ['save', 'discard']) {
        const label = `${mode}, save, type, ${end}`;
        const original = { ...communityTheme('neon'), fileVersion: 'opened' };
        const other = customTheme('other');
        const page = await themePage();
        const server = themesServer([original, other], page.themeService);
        const selectedTheme =
          mode === 'chosen' || mode === 'another theme chosen meanwhile' ? 'neon' : 'dark-default';
        page.store.setItem(SELECTED_THEME, selectedTheme);
        if (mode === 'previewed') {
          globalThis.window = new EventTarget();
          page.themeService.setOriginalThemeBeforePreview('dark-default');
          page.themeService.setPreviewTheme('neon');
        }
        page.themeService.currentTheme =
          mode === 'not in use' ? page.themeService.getBuiltInThemes()[0] : original;
        const manager = mountManager({
          page,
          themes: () => [original, other],
          selectedTheme,
          previewTheme: mode === 'previewed' ? 'neon' : null
        });
        globalThis.fetch = server.fetch;
        try {
          manager.drawn();
          await turns(4);
          manager.card('neon').props.onEdit(original);
          const editor = () => dialogIn(manager, 'EditThemeModal');
          const write = (changes) => editor().setEditedTheme((prev) => ({ ...prev, ...changes }));
          write({ primaryColor: '#111111' });
          const answer = deferred();
          server.hold = answer;
          const first = editor().onSave();
          await turns(2);
          write({ primaryColor: '#222222' });
          manager.drawn();
          answer.resolve();
          await first;
          await turns(4);
          assert.equal(editor().opened, true, `${label}: the dialog closed over the newer text`);
          assert.equal(manager.getReloads(), 0, `${label}: reloaded over the newer text`);
          assert.deepEqual(manager.preferenceSaves, [], `${label}: chose the copy too early`);
          assert.deepEqual(page.painted, [], `${label}: painted over the open draft`);
          assert.equal(editor().editingTheme.meta.id, 'neon-custom', label);
          assert.equal(editor().editedTheme.name, 'neon (Custom)', label);
          assert.equal(editor().editedTheme.primaryColor, '#222222', label);

          if (mode === 'another theme chosen meanwhile') {
            manager.chooseElsewhere('other');
            manager.drawn();
            manager.drawn();
          }
          await quietConsole(async () => {
            if (end === 'save') await editor().onSave();
            else editor().onClose();
            await turns(8);
          });
          assert.equal(editor().opened, false, `${label}: the dialog stays open`);
          assert.deepEqual([...server.files.keys()], ['neon', 'other', 'neon-custom'], label);
          const { content } = server.files.get('neon-custom');
          assert.equal(nameOf(content), 'neon (Custom)', label);
          assert.match(content, end === 'save' ? /#222222/ : /#111111/, label);

          const inUse = mode === 'chosen' || mode === 'previewed';
          assert.equal(manager.getReloads(), inUse ? 1 : 0, `${label}: page reloads`);
          assert.equal(
            manager.getServerSelected(),
            {
              chosen: 'neon-custom',
              previewed: 'dark-default',
              'not in use': 'dark-default',
              'another theme chosen meanwhile': 'other'
            }[mode],
            `${label}: stored choice`
          );
          if (inUse) assert.equal(page.painted.at(-1), 'neon-custom', `${label}: on screen`);
          assert.equal(
            page.themeService.getPreviewTheme(),
            mode === 'previewed' ? 'neon-custom' : null,
            `${label}: preview`
          );
        } finally {
          manager.unmount();
        }
      }
    }
  });
});

test('closing a theme editor that stored nothing changes neither the choice nor the page', async () => {
  await withBrowserGlobals(async () => {
    const original = communityTheme('neon');
    const page = await themePage();
    page.themeService.currentTheme = original;
    const manager = mountManager({ page, themes: () => [original], selectedTheme: 'neon' });
    try {
      manager.drawn();
      await turns(4);
      manager.card('neon').props.onEdit(original);
      dialogIn(manager, 'EditThemeModal').setEditedTheme((prev) => ({ ...prev, name: 'Typed' }));
      dialogIn(manager, 'EditThemeModal').onClose();
      await turns(4);
      assert.equal(dialogIn(manager, 'EditThemeModal').opened, false);
      assert.equal(manager.getReloads(), 0);
      assert.deepEqual(manager.preferenceSaves, []);
      assert.deepEqual(page.painted, []);
    } finally {
      manager.unmount();
    }
  });
});

test('closing the theme editor asks after a save without an answer, and only for text newer than the last save', async () => {
  await withBrowserGlobals(async () => {
    const asks = (drawn) => drawn.find((el) => el.type?.name === 'ConfirmationModal').props.opened;
    for (const [outcome, expected] of [
      ['no answer, old colors back', true],
      ['refused, old colors back', false],
      ['saved, newer text left', true],
      ['saved, saved text back', false]
    ]) {
      const mine = { ...customTheme('mine'), fileVersion: 'opened' };
      const page = await themePage();
      page.themeService.currentTheme = page.themeService.getBuiltInThemes()[0];
      const manager = mountManager({
        page,
        themes: () => [mine],
        selectedTheme: 'dark-default'
      });
      const editorView = mountEditorView(EDIT_MODAL, 'EditThemeModal', page);
      const props = () => dialogIn(manager, 'EditThemeModal');
      const view = () => elementsIn(editorView.draw(props()));
      const show = () => {
        view();
        return view();
      };
      const write = (primaryColor) => {
        props().setEditedTheme((prev) => ({ ...prev, primaryColor }));
        show();
      };
      const answer = deferred();
      globalThis.fetch = () => answer.promise;
      try {
        manager.drawn();
        await turns(4);
        show();
        manager.card('mine').props.onEdit(mine);
        show();
        const opened = props().editedTheme.primaryColor;
        write('#111111');
        const saving = props().onSave();
        await turns(2);
        show();
        if (outcome.startsWith('saved')) write('#222222');
        await quietConsole(async () => {
          if (outcome.startsWith('no answer')) answer.reject(new TypeError('Failed to fetch'));
          else if (outcome.startsWith('refused')) answer.resolve(reply(400, { error: 'Refused' }));
          else answer.resolve(reply(200, { themeId: 'mine', version: 'v2' }));
          await saving;
        });
        show();
        if (outcome.endsWith('old colors back')) write(opened);
        if (outcome.endsWith('saved text back')) write('#111111');
        const save = buttonLabeled(editorView.draw(props()), 'modals.theme.edit.saveButton');
        assert.equal(save.props.disabled, false, `${outcome}: Save is off`);
        show()
          .find((el) => el.type?.name === 'Modal')
          .props.onClose();
        assert.equal(asks(show()), expected, `${outcome}: closing asks first`);
        assert.equal(props().opened, expected, `${outcome}: the dialog`);
      } finally {
        editorView.unmount();
        manager.unmount();
      }
    }
  });
});

test('unanswered theme edit and create saves time out and let the dialog close', async (t) => {
  await withBrowserGlobals(async () => {
    const { timeouts, controllers } = stubTimeout(t);
    const failures = [];
    const timeoutError = new DOMException('The operation timed out.', 'TimeoutError');

    for (const mode of ['edit', 'create']) {
      const theme = customTheme('custom-neon');
      const page = await themePage();
      page.themeService.currentTheme = theme;
      const manager = mountManager({
        page,
        themes: () => [theme],
        selectedTheme: theme.meta.id
      });
      const requests = [];
      globalThis.fetch = (url, options = {}) => {
        requests.push({ url: String(url), options });
        return new Promise((_resolve, reject) => {
          const signal = options.signal;
          if (!signal) return;
          const abort = () => {
            reject(signal.reason ?? timeoutError);
          };
          if (signal.aborted) abort();
          else signal.addEventListener('abort', abort, { once: true });
        });
      };

      const modalFile = mode === 'edit' ? EDIT_MODAL : CREATE_MODAL;
      const modalName = mode === 'edit' ? 'EditThemeModal' : 'CreateThemeModal';
      const editorView = mountEditorView(modalFile, modalName, page);
      const timeoutsBefore = timeouts.length;
      const controllersBefore = controllers.length;

      try {
        manager.drawn();
        await turns(4);

        if (mode === 'edit') {
          manager.card(theme.meta.id).props.onEdit(theme);
        } else {
          const createButton = buttonLabeled(
            manager.drawn(),
            'management.themes.customize.createNewTheme'
          );
          assert.ok(createButton, 'create theme button must exist');
          createButton.props.onClick();
          const initialCreate = manager.drawn().find((el) => el.type?.name === modalName);
          initialCreate.props.setNewTheme({ ...initialCreate.props.newTheme, name: 'Slow Theme' });
        }

        const propsBefore = manager.drawn().find((el) => el.type?.name === modalName).props;
        const savePromise = propsBefore.onSave();
        await turns(2);

        const uploadRequest = requests.find((request) =>
          request.url.endsWith('/api/themes/upload')
        );
        assert.ok(uploadRequest, `${mode}: upload request must be sent`);

        if (!uploadRequest.options.signal) {
          failures.push(
            `${mode}: POST /api/themes/upload has no AbortSignal timeout, so an unanswered save locks ${modalName} open`
          );
          continue;
        }

        const usedTimeouts = timeouts.slice(timeoutsBefore);
        const usedControllers = controllers.slice(controllersBefore);
        if (usedTimeouts.length === 0 || usedTimeouts[0] !== SAVE_TIMEOUT_MS) {
          failures.push(
            `${mode}: expected AbortSignal.timeout(${SAVE_TIMEOUT_MS}), got ${JSON.stringify(usedTimeouts)}`
          );
          continue;
        }

        await quietConsole(async () => {
          usedControllers[0].abort(timeoutError);
          await savePromise;
          await turns(2);
        });

        const propsAfter = manager.drawn().find((el) => el.type?.name === modalName).props;
        if (propsAfter.loading !== false) {
          failures.push(`${mode}: ${modalName} stayed loading after timeout`);
        }
        if (propsAfter.saveError === null) {
          failures.push(`${mode}: ${modalName} showed no saveError after timeout`);
        }
        if (propsAfter.opened !== true) {
          failures.push(
            `${mode}: ${modalName} closed itself on timeout instead of letting the user retry or close`
          );
        }

        const modal = elementsIn(editorView.draw(propsAfter)).find(
          (el) => el.type?.name === 'Modal'
        );
        assert.ok(modal, `${mode}: ${modalName} must draw Modal`);
        modal.props.onClose();
        // The edit may have been stored, so leaving it asks first.
        if (mode === 'edit') {
          const question = elementsIn(editorView.draw(propsAfter)).find(
            (el) => el.type?.name === 'ConfirmationModal'
          );
          assert.equal(question.props.opened, true, 'closing did not ask after a lost answer');
          question.props.onConfirm();
        }

        const propsClosed = manager.drawn().find((el) => el.type?.name === modalName).props;
        if (propsClosed.opened !== false) {
          failures.push(`${mode}: ${modalName} refused to close after timeout`);
        }
      } finally {
        editorView.unmount();
        manager.unmount();
      }
    }

    assert.deepEqual(failures, []);
  });
});
