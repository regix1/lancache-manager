import assert from 'node:assert/strict';
import test from 'node:test';
import React from 'react';
import { hookStore, quietConsole, turns } from './component-hooks.mjs';
import { elementsIn, passThrough, withStubs } from './component-tree.mjs';
import { customTheme } from './theme-page.mjs';
import {
  compileTree,
  loadThemeService,
  make,
  MemoryStorage,
  moduleUrl
} from './transpile-module.mjs';

/**
 * When fetching a custom theme from `/api/themes/<id>` fails, previewing or exiting preview from
 * `ThemePreviewBanner` or `ThemeManager` must catch and report the failure via `notifyError` with a
 * `management.themes.notifications.*` key without raising an unhandled rejection, and closing
 * `CreateThemeModal` or `EditThemeModal` after a draft preview must restore a built-in fallback
 * theme instead of leaving draft colors painted.
 */

const BANNER = 'src/components/ui/ThemePreviewBanner.tsx';
const MANAGER = 'src/components/features/management/theme/ThemeManager.tsx';
const CREATE_MODAL = 'src/components/modals/theme/CreateThemeModal.tsx';
const EDIT_MODAL = 'src/components/modals/theme/EditThemeModal.tsx';
const MANAGER_LOADING = 'src/hooks/useManagerLoading.ts';

const { PREVIEW_THEME_ID, toPreviewTheme } = await import(
  await compileTree('../src/components/modals/theme/constants.ts')
);

const NOTIFICATION_KEY = /^management\.themes\.notifications\.(previewFailed|restoreFailed)$/;

const trackRejectedCall = (promise, label, unhandled) => {
  let caught = false;
  const settled = promise.then(
    (value) => ({ ok: true, value }),
    (error) => {
      queueMicrotask(() => {
        if (!caught) unhandled.push(label);
      });
      return { ok: false, error };
    }
  );
  const wrap = (source) => ({
    then(onFulfilled, onRejected) {
      if (typeof onRejected === 'function') caught = true;
      return wrap(
        source.then((outcome) => {
          if (outcome.ok) {
            return typeof onFulfilled === 'function'
              ? { ok: true, value: onFulfilled(outcome.value) }
              : outcome;
          }
          if (typeof onRejected === 'function') {
            return { ok: true, value: onRejected(outcome.error) };
          }
          return outcome;
        })
      );
    },
    catch(onRejected) {
      return this.then(undefined, onRejected);
    },
    finally(onFinally) {
      return wrap(
        source.then((outcome) => {
          if (typeof onFinally === 'function') onFinally();
          return outcome;
        })
      );
    }
  });
  return wrap(settled);
};

const createThemeRuntime = async (unhandled) => {
  const store = new MemoryStorage();
  const applied = [];
  const themeService = await loadThemeService({
    '@utils/storage': moduleUrl(
      `export const storage = {
        getItem: (k) => globalThis.__themeStore.getItem(k),
        setItem: (k, v) => globalThis.__themeStore.setItem(k, v),
        removeItem: (k) => globalThis.__themeStore.removeItem(k)
      };`
    )
  });
  globalThis.__themeStore = store;
  themeService.applyTheme = (theme) => {
    themeService.currentTheme = theme;
    applied.push(theme.meta.id);
  };
  const baseGetTheme = themeService.getTheme.bind(themeService);
  const baseSetTheme = themeService.setTheme.bind(themeService);
  const baseStopPreview = themeService.stopPreview.bind(themeService);
  themeService.getTheme = (id) => trackRejectedCall(baseGetTheme(id), `getTheme(${id})`, unhandled);
  themeService.setTheme = (id) => trackRejectedCall(baseSetTheme(id), `setTheme(${id})`, unhandled);
  themeService.stopPreview = () => trackRejectedCall(baseStopPreview(), 'stopPreview()', unhandled);
  return { themeService, store, applied };
};

const runObserved = async (unhandled, work) => {
  unhandled.length = 0;
  await quietConsole(work);
  await turns(6);
  return [...unhandled];
};

test('custom theme fetch failures during preview or editor cancel report i18n error keys without unhandled rejections or stranded draft colors', async () => {
  const originalFetch = globalThis.fetch;
  const originalWindow = globalThis.window;
  const originalEvent = globalThis.Event;
  globalThis.window = { dispatchEvent: () => true };
  globalThis.Event = class {
    constructor(type) {
      this.type = type;
    }
  };
  globalThis.fetch = async () => ({
    ok: false,
    status: 503,
    text: async () => 'unavailable'
  });

  try {
    const failures = [];

    {
      const unhandled = [];
      const { themeService } = await createThemeRuntime(unhandled);
      themeService.setOriginalThemeBeforePreview('custom-saved');
      themeService.setPreviewTheme('custom-neon');
      const notified = [];
      const { hooks, draw, unmount } = hookStore();
      const Banner = make(
        BANNER,
        'ThemePreviewBanner',
        withStubs(BANNER, {
          React: { ...React, ...hooks },
          ...hooks,
          Tooltip: passThrough,
          themeService,
          useTranslation: () => ({ t: (key) => key }),
          useThemePreview: () => 'custom-neon',
          useErrorHandler: () => ({ notifyError: (...args) => notified.push(args) })
        })
      );

      try {
        let tree;
        const mountUnhandled = await runObserved(unhandled, async () => {
          tree = draw(() => Banner({ iconOnly: false }));
        });
        if (mountUnhandled.length > 0) {
          failures.push('ThemePreviewBanner mount getTheme rejection went unhandled');
        }

        const stopButton = elementsIn(tree).find((el) => el.type?.name === 'Button');
        let threwSynchronously = false;
        const exitUnhandled = await runObserved(unhandled, async () => {
          try {
            await stopButton.props.onClick();
          } catch {
            threwSynchronously = true;
          }
        });
        if (threwSynchronously || exitUnhandled.length > 0) {
          failures.push('ThemePreviewBanner exitPreview rejected without catching stopPreview');
        }
        if (!notified.some(([msg]) => NOTIFICATION_KEY.test(String(msg)))) {
          failures.push(
            `ThemePreviewBanner exitPreview did not report a theme notification key, got: ${JSON.stringify(notified.map(([m]) => m))}`
          );
        }
      } finally {
        unmount();
      }
    }

    {
      const unhandled = [];
      const { themeService } = await createThemeRuntime(unhandled);
      themeService.loadThemes = async () => ({
        themes: [...themeService.getBuiltInThemes(), customTheme('custom-neon')],
        loadError: null
      });
      let activePreview = null;
      const notified = [];
      const { hooks, draw, unmount } = hookStore();
      const Manager = make(
        MANAGER,
        'ThemeManager',
        withStubs(MANAGER, {
          React: { ...React, ...hooks },
          ...hooks,
          AccordionSection: passThrough,
          SectionHeaderActions: passThrough,
          colorGroups: [],
          themeService,
          authService: { authMode: 'authenticated' },
          preferencesService: { setPreference: async () => 'saved' },
          useManagerLoading: make(MANAGER_LOADING, 'useManagerLoading', hooks),
          useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', hooks),
          useTranslation: () => ({ t: (key) => key }),
          useNotifications: () => ({ addNotification: () => undefined }),
          useErrorHandler: () => ({ notifyError: (...args) => notified.push(args) }),
          useNotifySuccess: () => ({ notifySuccess: () => undefined }),
          useSessionPreferences: () => ({
            currentPreferences: { selectedTheme: 'dark-default' },
            setOptimisticPreference: () => undefined
          }),
          useThemePreview: () => activePreview,
          useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
          useReconnectRefetch: () => undefined,
          useAccordionGroupItem: () => undefined,
          getErrorMessage: (error) => (error instanceof Error ? error.message : String(error))
        })
      );

      const render = () => draw(() => Manager({ isAdmin: true }));
      try {
        render();
        await turns(4);
        const card = elementsIn(render()).find((el) => el.type?.name === 'ThemeCard');

        let startThrew = false;
        const startUnhandled = await runObserved(unhandled, async () => {
          try {
            await card.props.onPreview('custom-neon');
          } catch {
            startThrew = true;
          }
        });
        if (startThrew || startUnhandled.length > 0) {
          failures.push('ThemeManager handlePreview(start) rejected without catching setTheme');
        }
        if (themeService.getPreviewTheme() === 'custom-neon') {
          failures.push(
            'ThemeManager handlePreview(start) marked preview active after setTheme failed'
          );
        }
        if (!notified.some(([msg]) => NOTIFICATION_KEY.test(String(msg)))) {
          failures.push(
            'ThemeManager handlePreview(start) did not call notifyError with a theme notification key'
          );
        }

        notified.length = 0;
        activePreview = 'custom-neon';
        themeService.setOriginalThemeBeforePreview('custom-saved');
        themeService.setPreviewTheme('custom-neon');
        const stopCard = elementsIn(render()).find((el) => el.type?.name === 'ThemeCard');
        let stopThrew = false;
        const stopUnhandled = await runObserved(unhandled, async () => {
          try {
            await stopCard.props.onPreview('custom-neon');
          } catch {
            stopThrew = true;
          }
        });
        if (stopThrew || stopUnhandled.length > 0) {
          failures.push('ThemeManager handlePreview(stop) rejected without catching stopPreview');
        }
        if (!notified.some(([msg]) => NOTIFICATION_KEY.test(String(msg)))) {
          failures.push(
            'ThemeManager handlePreview(stop) did not call notifyError with a theme notification key'
          );
        }
      } finally {
        unmount();
      }
    }

    for (const [label, modalFile, modalName, buildProps] of [
      [
        'CreateThemeModal',
        CREATE_MODAL,
        'CreateThemeModal',
        (opened, draft) => ({
          opened,
          onClose: () => undefined,
          onSave: () => undefined,
          isAdmin: true,
          newTheme: draft,
          setNewTheme: () => undefined,
          loading: false
        })
      ],
      [
        'EditThemeModal',
        EDIT_MODAL,
        'EditThemeModal',
        (opened, draft) => ({
          opened,
          onClose: () => undefined,
          onSave: () => undefined,
          isAdmin: true,
          editingTheme: { meta: { id: 'custom-saved', name: 'Saved', isDark: true }, colors: {} },
          editedTheme: draft,
          setEditedTheme: () => undefined,
          loading: false
        })
      ]
    ]) {
      const unhandled = [];
      const { themeService, applied } = await createThemeRuntime(unhandled);
      themeService.currentTheme = {
        meta: { id: 'custom-saved', name: 'Saved', isDark: true },
        colors: {}
      };
      const notified = [];
      const { hooks, draw, unmount } = hookStore();
      const EditorModal = make(
        modalFile,
        modalName,
        withStubs(modalFile, {
          React: { ...React, ...hooks },
          ...hooks,
          THEME_MODAL_CONTROL_SIZE: 'md',
          THEME_PREVIEW_SETTLE_MS: 0,
          PREVIEW_THEME_ID,
          toPreviewTheme,
          themeService,
          useTranslation: () => ({ t: (key) => key }),
          useColorHistory: () => ({
            commitColor: () => undefined,
            restoreColor: () => undefined,
            hasHistory: () => false
          }),
          useScrollAreaHeight: () => [() => undefined, 400],
          useErrorHandler: () => ({ notifyError: (...args) => notified.push(args) })
        })
      );

      const baseDraft = {
        name: 'Draft',
        description: '',
        author: '',
        version: '1.0.0',
        isDark: true,
        customCSS: '',
        primaryColor: '#112233'
      };
      const editedDraft = { ...baseDraft, primaryColor: '#ff0055' };

      try {
        draw(() => EditorModal(buildProps(true, baseDraft)));
        draw(() => EditorModal(buildProps(true, editedDraft)));
        await new Promise((resolve) => setTimeout(resolve, 15));
        assert.equal(applied.at(-1), 'theme-draft-preview');

        const cancelUnhandled = await runObserved(unhandled, async () => {
          draw(() => EditorModal(buildProps(false, editedDraft)));
        });
        if (cancelUnhandled.length > 0) {
          failures.push(`${label} close restore raised an unhandled rejection`);
        }
        if (applied.at(-1) === 'theme-draft-preview') {
          failures.push(
            `${label} close restore left draft preview colors applied after custom theme fetch failed`
          );
        }
        if (
          !notified.some(([msg]) => String(msg) === 'management.themes.notifications.restoreFailed')
        ) {
          failures.push(
            `${label} close restore did not notify management.themes.notifications.restoreFailed`
          );
        }
      } finally {
        unmount();
      }
    }

    assert.deepEqual(failures, []);
  } finally {
    delete globalThis.__themeStore;
    globalThis.fetch = originalFetch;
    globalThis.window = originalWindow;
    globalThis.Event = originalEvent;
  }
});
