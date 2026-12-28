import assert from 'node:assert/strict';
import test from 'node:test';
import { quietConsole, stubTimeout, turns } from './component-hooks.mjs';
import { buttonLabeled, elementsIn, failuresIn } from './component-tree.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  cleanupModalIn,
  customTheme,
  dialogIn,
  mountManager,
  openDeleteAll,
  SELECTED_THEME,
  themePage,
  withBrowserGlobals
} from './theme-page.mjs';
import { declaredValue } from './transpile-module.mjs';

// Covers the remaining cases for editing or deleting a theme in use and timing out delete dialogs:
// refused and unanswered preference saves, preview interaction during edit or failed delete choice,
// cleanup loop exit on timeout after an earlier HTTP 500, and delete confirmation dialogs staying
// closeable while the follow-up list read is still pending.

const SAVE_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');

const communityTheme = (id) => {
  const base = customTheme(id);
  return { ...base, meta: { ...base.meta, isCommunityTheme: true } };
};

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

test('editing a chosen community theme handles refused saves, unanswered saves, and active previews', async () => {
  await withBrowserGlobals(async () => {
    const original = communityTheme('Community-Neon');
    const copy = customTheme('community-neon-custom');
    const other = customTheme('other-theme');

    for (const [label, saveResult, activePreview, expectReload, expectMessage] of [
      ['refused choice', 'failed', null, false, 'management.themes.notifications.failedToSave'],
      ['unanswered choice', 'noAnswer', null, false, 'common.notifications.runNameWithTarget'],
      ['another theme previewed', 'saved', other.meta.id, true, null]
    ]) {
      const page = await themePage();
      globalThis.window = new EventTarget();
      page.store.setItem(SELECTED_THEME, original.meta.id);
      if (activePreview) {
        page.themeService.setOriginalThemeBeforePreview(original.meta.id);
        page.themeService.setPreviewTheme(activePreview);
      }
      page.themeService.currentTheme = activePreview ? other : original;

      const manager = mountManager({
        page,
        themes: () => [original, other],
        selectedTheme: original.meta.id,
        previewTheme: activePreview,
        onSetPreference: async () => saveResult
      });
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/upload' && (options.method ?? 'GET') === 'POST') {
          return reply(200, { version: 'v2' });
        }
        if (pathname === `/api/themes/${copy.meta.id}`) return reply(200, copy);
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        const listReadsBefore = manager.getListReads();
        manager.card(original.meta.id).props.onEdit(original);
        const editor = dialogIn(manager, 'EditThemeModal');

        await quietConsole(async () => {
          await editor.onSave();
          await turns(4);
        });

        assert.deepEqual(manager.preferenceSaves, [['selectedTheme', copy.meta.id]], label);
        assert.equal(manager.getReloads(), expectReload ? 1 : 0, label);
        if (expectMessage) {
          assert.deepEqual(manager.notified, [expectMessage], label);
          assert.ok(manager.getListReads() > listReadsBefore, `${label}: reloads theme list`);
        }
        if (saveResult === 'noAnswer') {
          assert.equal(manager.getResyncs(), 1, `${label}: resyncs preferences`);
          assert.equal(page.painted.at(-1), copy.meta.id, `${label}: paints copy while waiting`);
        }
        if (saveResult === 'failed') {
          assert.equal(manager.getServerSelected(), original.meta.id, label);
          assert.equal(page.painted.length, 0, `${label}: does not repaint refused copy`);
        }
        if (activePreview) {
          assert.equal(page.themeService.getPreviewTheme(), null, `${label}: ends preview`);
          assert.equal(
            page.themeService.getOriginalThemeBeforePreview(),
            null,
            `${label}: clears original theme before preview`
          );
          assert.equal(page.painted.at(-1), copy.meta.id, `${label}: paints copy`);
        }
      } finally {
        manager.unmount();
      }
    }
  });
});

test('partial cleanup keeps the dialog open after moving off a deleted active theme, and stops on timeout after HTTP 500', async (t) => {
  await withBrowserGlobals(async () => {
    {
      const one = customTheme('one');
      const two = customTheme('two');
      const files = new Map([
        ['one', one],
        ['two', two]
      ]);
      const page = await themePage();
      page.themeService.currentTheme = one;
      const manager = mountManager({
        page,
        themes: () => [...files.values()],
        selectedTheme: 'one'
      });
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/one' && (options.method ?? 'GET') === 'DELETE') {
          files.delete('one');
          return reply(200, { success: true });
        }
        if (pathname === '/api/themes/two' && (options.method ?? 'GET') === 'DELETE') {
          return bareAnswer(500);
        }
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        openDeleteAll(manager.drawn());
        const modal = cleanupModalIn(manager.drawn());
        assert.equal(modal.props.opened, true);

        await quietConsole(async () => {
          await modal.props.onConfirm();
          await turns(4);
        });

        assert.equal(manager.getServerSelected(), 'dark-default');
        assert.equal(page.painted.at(-1), 'dark-default');
        assert.deepEqual(manager.notified, [], 'a popup repeats what the open dialog says');
        assert.equal(manager.getReloads(), 0);
        const afterModal = cleanupModalIn(manager.drawn());
        assert.equal(afterModal.props.opened, true, 'dialog stays open after partial failure');
        assert.deepEqual(failuresIn(afterModal), [
          ['management.themes.notifications.cleanupFailed', 'common.errors.requestFailed']
        ]);
        assert.equal(afterModal.props.loading, false);
      } finally {
        manager.unmount();
      }
    }

    {
      const { timeouts, controllers } = stubTimeout(t);
      const timeoutError = new DOMException('The operation timed out.', 'TimeoutError');
      const one = customTheme('one');
      const two = customTheme('two');
      const three = customTheme('three');
      const page = await themePage();
      page.themeService.currentTheme = page.themeService
        .getBuiltInThemes()
        .find((theme) => theme.meta.id === 'dark-default');
      const manager = mountManager({
        page,
        themes: () => [one, two, three],
        selectedTheme: 'dark-default'
      });
      const called = [];
      const timeoutsBefore = timeouts.length;
      const controllersBefore = controllers.length;
      globalThis.fetch = (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        called.push(pathname);
        if (pathname === '/api/themes/one') return Promise.resolve(bareAnswer(500));
        return new Promise((_resolve, reject) => {
          const signal = options.signal;
          const abort = () => reject(signal.reason ?? timeoutError);
          if (signal?.aborted) abort();
          else signal?.addEventListener('abort', abort, { once: true });
        });
      };

      try {
        manager.drawn();
        await turns(4);
        const listReadsBefore = manager.getListReads();
        openDeleteAll(manager.drawn());
        const run = cleanupModalIn(manager.drawn()).props.onConfirm();
        await turns(2);

        const usedTimeouts = timeouts.slice(timeoutsBefore);
        const usedControllers = controllers.slice(controllersBefore);
        assert.deepEqual(usedTimeouts, [SAVE_TIMEOUT_MS], 'one shared timeout for cleanup');

        await quietConsole(async () => {
          usedControllers[0].abort(timeoutError);
          await run;
          await turns(4);
        });

        assert.deepEqual(called, ['/api/themes/one', '/api/themes/two'], 'stops before third');
        assert.deepEqual(manager.notified, []);
        assert.equal(manager.getReloads(), 0);
        assert.ok(manager.getListReads() > listReadsBefore);
        const afterModal = cleanupModalIn(manager.drawn());
        assert.equal(afterModal.props.opened, true);
        assert.deepEqual(failuresIn(afterModal), [[undefined, 'common.errors.changeNoAnswer']]);
        assert.equal(afterModal.props.loading, false);
      } finally {
        manager.unmount();
      }
    }

    {
      const { controllers } = stubTimeout(t);
      const timeoutError = new DOMException('The operation timed out.', 'TimeoutError');
      const one = customTheme('one');
      const two = customTheme('two');
      const page = await themePage();
      page.themeService.currentTheme = page.themeService
        .getBuiltInThemes()
        .find((theme) => theme.meta.id === 'dark-default');
      const manager = mountManager({
        page,
        themes: () => [one, two],
        selectedTheme: 'dark-default'
      });
      const called = [];
      const controllersBefore = controllers.length;
      globalThis.fetch = async (url) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        called.push(pathname);
        if (pathname === '/api/themes/one') {
          controllers[controllersBefore].abort(timeoutError);
          return reply(200, { success: true });
        }
        return bareAnswer(500);
      };

      try {
        manager.drawn();
        await turns(4);
        openDeleteAll(manager.drawn());

        await quietConsole(async () => {
          await cleanupModalIn(manager.drawn()).props.onConfirm();
          await turns(4);
        });

        assert.deepEqual(called, ['/api/themes/one'], 'skips second delete after signal aborted');
        assert.deepEqual(manager.notified, []);
        assert.equal(manager.getReloads(), 0);
        const afterModal = cleanupModalIn(manager.drawn());
        assert.equal(afterModal.props.opened, true);
        assert.deepEqual(failuresIn(afterModal), [[undefined, 'common.errors.changeNoAnswer']]);
      } finally {
        manager.unmount();
      }
    }
  });
});

test('deleting the active theme clears a live preview when the preference save fails and skips reload when unanswered', async () => {
  await withBrowserGlobals(async () => {
    {
      const foo = customTheme('foo');
      const bar = customTheme('bar');
      const page = await themePage();
      globalThis.window = new EventTarget();
      page.themeService.setOriginalThemeBeforePreview('foo');
      page.themeService.setPreviewTheme('bar');
      page.themeService.currentTheme = bar;

      const manager = mountManager({
        page,
        themes: () => [foo, bar],
        selectedTheme: 'foo',
        previewTheme: 'bar',
        onSetPreference: async () => 'failed'
      });
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/foo' && (options.method ?? 'GET') === 'DELETE') {
          return reply(200, { success: true });
        }
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        manager.card('foo').props.onDelete('foo', 'foo');
        await quietConsole(async () => {
          await singleDeleteModalIn(manager.drawn()).props.onConfirm();
          await turns(4);
        });

        assert.equal(page.themeService.getPreviewTheme(), null, 'clears preview theme');
        assert.equal(
          page.themeService.getOriginalThemeBeforePreview(),
          null,
          'clears original theme before preview'
        );
        assert.equal(page.painted.at(-1), 'dark-default');
        assert.equal(manager.getServerSelected(), 'foo');
        assert.deepEqual(manager.notified, ['management.themes.notifications.failedToSave']);
      } finally {
        manager.unmount();
      }
    }

    {
      const foo = customTheme('foo');
      const page = await themePage();
      page.themeService.currentTheme = foo;
      const manager = mountManager({
        page,
        themes: () => [foo],
        selectedTheme: 'foo',
        onSetPreference: async () => 'noAnswer'
      });
      globalThis.fetch = async (url, options = {}) => {
        const pathname = new URL(String(url), 'http://localhost').pathname;
        if (pathname === '/api/themes/foo' && (options.method ?? 'GET') === 'DELETE') {
          return reply(200, { success: true });
        }
        return bareAnswer(404);
      };

      try {
        manager.drawn();
        await turns(4);
        const listReadsBefore = manager.getListReads();
        openDeleteAll(manager.drawn());

        await quietConsole(async () => {
          await cleanupModalIn(manager.drawn()).props.onConfirm();
          await turns(4);
        });

        assert.equal(manager.getReloads(), 0, 'does not reload over changeNoAnswer notice');
        assert.equal(manager.getResyncs(), 1, 'resyncs preferences after noAnswer');
        assert.ok(manager.getListReads() > listReadsBefore);
        assert.deepEqual(manager.notified, ['management.themes.deleteAllCustom']);
        assert.equal(page.painted.at(-1), 'dark-default');
        assert.equal(cleanupModalIn(manager.drawn()).props.opened, false);
      } finally {
        manager.unmount();
      }
    }
  });
});

test('timed-out delete, edit, and create requests show changeNoAnswer, reload the list, and unlock dialogs before the list read finishes', async (t) => {
  await withBrowserGlobals(async () => {
    const { timeouts, controllers } = stubTimeout(t);
    const timeoutError = new DOMException('The operation timed out.', 'TimeoutError');

    for (const mode of ['delete', 'edit', 'create']) {
      const theme = customTheme('custom-neon');
      const page = await themePage();
      page.themeService.currentTheme = theme;
      const pendingList = deferred();
      const manager = mountManager({
        page,
        themes: () => [theme],
        selectedTheme: theme.meta.id,
        onLoadThemes: (count) =>
          count === 1
            ? Promise.resolve({
                themes: [...page.themeService.getBuiltInThemes(), theme],
                loadError: null
              })
            : pendingList.promise
      });
      const timeoutsBefore = timeouts.length;
      const controllersBefore = controllers.length;
      globalThis.fetch = (_url, options = {}) =>
        new Promise((_resolve, reject) => {
          const signal = options.signal;
          const abort = () => reject(signal.reason ?? timeoutError);
          if (signal?.aborted) abort();
          else signal?.addEventListener('abort', abort, { once: true });
        });

      try {
        manager.drawn();
        await turns(4);
        const listReadsBefore = manager.getListReads();

        let actionPromise;
        if (mode === 'delete') {
          manager.card(theme.meta.id).props.onDelete(theme.meta.id, theme.meta.name);
          actionPromise = singleDeleteModalIn(manager.drawn()).props.onConfirm();
        } else if (mode === 'edit') {
          manager.card(theme.meta.id).props.onEdit(theme);
          actionPromise = dialogIn(manager, 'EditThemeModal').onSave();
        } else {
          buttonLabeled(
            manager.drawn(),
            'management.themes.customize.createNewTheme'
          ).props.onClick();
          const createModal = dialogIn(manager, 'CreateThemeModal');
          createModal.setNewTheme({ ...createModal.newTheme, name: 'Slow Theme' });
          actionPromise = dialogIn(manager, 'CreateThemeModal').onSave();
        }

        await turns(2);
        assert.deepEqual(timeouts.slice(timeoutsBefore), [SAVE_TIMEOUT_MS], mode);

        await quietConsole(async () => {
          controllers[controllersBefore].abort(timeoutError);
          if (mode === 'delete') {
            await turns(4);
          } else {
            await actionPromise;
            await turns(2);
          }
        });

        assert.ok(manager.getListReads() > listReadsBefore, `${mode}: starts list reload`);
        if (mode === 'delete') {
          const modal = singleDeleteModalIn(manager.drawn());
          assert.equal(modal.props.loading, false, 'delete modal unlocks while list read hangs');
          assert.deepEqual(manager.notified, []);
          assert.deepEqual(failuresIn(modal), [[undefined, 'common.errors.changeNoAnswer']]);
          modal.props.onClose();
          assert.equal(singleDeleteModalIn(manager.drawn()).props.opened, false);
          pendingList.resolve({
            themes: [...page.themeService.getBuiltInThemes(), theme],
            loadError: null
          });
          await actionPromise;
        } else {
          const modalName = mode === 'edit' ? 'EditThemeModal' : 'CreateThemeModal';
          const modal = dialogIn(manager, modalName);
          assert.equal(modal.loading, false, `${mode}: modal unlocks`);
          assert.equal(modal.saveError.text, 'common.errors.changeNoAnswer', mode);
          pendingList.resolve({
            themes: [...page.themeService.getBuiltInThemes(), theme],
            loadError: null
          });
          await turns(2);
        }
      } finally {
        manager.unmount();
      }
    }
  });
});

test('a replaced file is painted only for the theme on screen, keeps saved storage during preview, and reports a failed paint', async () => {
  const mine = customTheme('mine');
  // The server tells every page of an upload, the page that sent it included.
  const announce = () => globalThis.window.dispatchEvent(new CustomEvent('themes-changed'));
  const upload = (drawn) =>
    drawn
      .find((el) => el.props?.type === 'file')
      .props.onChange({ target: { files: [new File(['x'], 'mine.toml')] } });
  const communityUpdate = (drawn) => {
    drawn.find((el) => el.type?.name === 'CommunityThemeImporter').props.onThemeImported('mine');
    announce();
  };
  const refresh = (drawn) => {
    const menu = drawn.find((el) => el.type?.name === 'SectionActionsMenu');
    elementsIn(menu.props.children(() => undefined))
      .find((el) => el.props?.children === 'management.themes.refreshThemes')
      .props.onClick();
  };

  for (const [label, act, onScreen, status, newerPaint, painted, notified, options] of [
    ['upload', upload, 'mine', 200, null, ['mine'], [], {}],
    ['community update', communityUpdate, 'mine', 200, null, ['mine'], [], {}],
    ['refresh', refresh, 'mine', 200, null, ['mine'], [], {}],
    [
      'refresh after failed initial load',
      refresh,
      'mine',
      200,
      null,
      ['mine'],
      [],
      { onlyBuiltInsInList: true }
    ],
    [
      'upload while previewing the replaced theme',
      upload,
      'mine',
      200,
      null,
      ['mine'],
      [],
      { previewSavedTheme: 'dark-default' }
    ],
    [
      'upload while another window previews the replaced theme',
      upload,
      'mine',
      200,
      null,
      ['mine'],
      [],
      { previewSavedTheme: 'dark-default', previewElsewhere: true }
    ],
    ['upload of another theme', upload, 'dark-default', 200, null, [], [], {}],
    ['refresh on a built-in theme', refresh, 'dark-default', 200, null, [], [], {}],
    ['another theme painted meanwhile', upload, 'mine', 200, 'newer', [], [], {}],
    [
      'failed download',
      upload,
      'mine',
      503,
      null,
      [],
      ['management.themes.notifications.updateFailed'],
      {}
    ]
  ]) {
    await withBrowserGlobals(async () => {
      const page = await themePage();
      globalThis.window = new EventTarget();
      if (options.previewSavedTheme) {
        page.store.setItem(SELECTED_THEME, options.previewSavedTheme);
        page.store.setItem('lancache_theme_css', '/* saved */');
        page.themeService.setOriginalThemeBeforePreview(options.previewSavedTheme);
        page.themeService.setPreviewTheme(onScreen, !options.previewElsewhere);
        globalThis.document = {
          head: { appendChild: () => undefined },
          createElement: () => ({ id: '', textContent: '', remove: () => undefined }),
          getElementById: () => null,
          documentElement: {
            setAttribute: () => undefined,
            style: { backgroundColor: '' }
          }
        };
        const shippedApplyTheme = Object.getPrototypeOf(page.themeService).applyTheme;
        page.themeService.applyTheme = (theme, applyOptions) => {
          shippedApplyTheme.call(page.themeService, theme, applyOptions);
          page.painted.push(theme.meta.id);
        };
      }
      const manager = mountManager({
        page,
        themes: () => (options.onlyBuiltInsInList ? [] : [mine]),
        selectedTheme: options.previewSavedTheme ?? onScreen,
        previewTheme: options.previewSavedTheme ? onScreen : null
      });
      page.themeService.currentTheme = customTheme(onScreen);
      const messages = [];
      globalThis.window.addEventListener('show-toast', ({ detail }) =>
        messages.push(detail.message)
      );
      page.themeService.setupPreferenceListeners();
      globalThis.fetch = async (url) => {
        if (String(url).endsWith('/themes/upload')) {
          announce();
          return reply(200, { themeId: 'mine' });
        }
        if (newerPaint) page.themeService.currentTheme = customTheme(newerPaint);
        return status === 200 ? reply(200, mine) : bareAnswer(status);
      };

      try {
        manager.drawn();
        await turns(4);
        await quietConsole(async () => {
          act(manager.drawn());
          await turns(12);
        });
        assert.deepEqual(page.painted, painted, label);
        assert.deepEqual([...manager.notified, ...messages], notified, label);
        if (options.previewSavedTheme) {
          if (options.previewElsewhere) {
            assert.equal(page.store.getItem(SELECTED_THEME), onScreen, label);
            assert.notEqual(page.store.getItem('lancache_theme_css'), '/* saved */', label);
          } else {
            assert.equal(page.store.getItem(SELECTED_THEME), options.previewSavedTheme, label);
            assert.equal(page.store.getItem('lancache_theme_css'), '/* saved */', label);
          }
        }
      } finally {
        manager.unmount();
      }
    });
  }
});
