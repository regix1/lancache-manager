import assert from 'node:assert/strict';
import test from 'node:test';
import { hookStore, mount, quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn } from './component-tree.mjs';
import { assertOk, failedAttempt } from './failure-attempt.mjs';
import { bareAnswer, noAnswer, reply } from './sign-out-auth-service.mjs';
import {
  customTheme,
  openDeleteAll,
  PREVIEW_THEME_ID,
  SELECTED_THEME,
  themeManagerOn,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { compileTree, declaredValue, moduleUrl } from './transpile-module.mjs';

// Checks ThemeManager save repaint errors, active and previewed community theme edits across reload,
// failed delete-all cleanup requests, stored theme preference clearing on delete, and save request
// timeouts releasing the Create and Edit dialogs.

const SAVE_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');
const { toPreviewTheme } = await import(
  await compileTree('../src/components/modals/theme/constants.ts')
);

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
    ApiService: { getFetchOptions: (options) => options },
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
        const editor = manager.drawn().find((el) => el.type?.name === 'EditThemeModal');

        let rejected = null;
        await quietConsole(async () => {
          try {
            await editor.props.onSave();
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
        const editor = manager.drawn().find((el) => el.type?.name === 'EditThemeModal');

        await quietConsole(async () => {
          await editor.props.onSave();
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

test('unanswered theme edit and create saves time out and let the dialog close', async (t) => {
  await withBrowserGlobals(async () => {
    const { timeouts, controllers } = stubTimeout(t);
    const failures = [];
    const timeoutError = new DOMException('The operation timed out.', 'TimeoutError');

    const mountEditorView = (file, name, page) =>
      mount(file, name, {
        THEME_MODAL_CONTROL_SIZE: 'md',
        THEME_PREVIEW_SETTLE_MS: 0,
        PREVIEW_THEME_ID,
        toPreviewTheme,
        themeService: page.themeService,
        useTranslation: () => ({ t: (key) => key }),
        useColorHistory: () => ({
          commitColor: () => undefined,
          restoreColor: () => undefined,
          hasHistory: () => false
        }),
        useScrollAreaHeight: () => [() => undefined, 400],
        useErrorHandler: () => ({ notifyError: () => undefined })
      });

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
