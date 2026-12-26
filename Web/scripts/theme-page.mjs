import assert from 'node:assert/strict';
import React from 'react';
import { hookStore, mount, turns } from './component-hooks.mjs';
import { elementsIn, passThrough, withStubs } from './component-tree.mjs';
import {
  ApiError,
  assertOk,
  assertOkOrGone,
  changeFailure,
  failedAttempt,
  failedWith,
  isUnansweredError
} from './failure-attempt.mjs';
import { deferred } from './login-hook-drivers.mjs';
import { heldTimers } from './removal-managers.mjs';
import { bareAnswer, reply } from './sign-out-auth-service.mjs';
import {
  compileTree,
  declaredValue,
  loadThemeService,
  make,
  MemoryStorage,
  moduleUrl
} from './transpile-module.mjs';

/**
 * Management > Themes in a test: a custom theme, the shipped theme service on its own storage with
 * every custom theme fetch held, and ThemeManager drawn on a hook store.
 */

const MANAGER = 'src/components/features/management/theme/ThemeManager.tsx';
const MANAGER_LOADING = 'src/hooks/useManagerLoading.ts';
export const SELECTED_THEME = 'lancache_selected_theme';

export const customTheme = (id) => ({
  meta: { id, name: id, isDark: true },
  colors: {
    primaryColor: '#00ffcc',
    bgPrimary: '#101018',
    textPrimary: '#ffffff',
    bgSecondary: '#181824'
  }
});

let loads = 0;

/** What the server sends for theme `id` with HTTP `status`. */
const themeAnswer = (id, status) =>
  status === 200 ? reply(200, customTheme(id)) : bareAnswer(status);

/**
 * A fresh theme service on its own storage. Every custom theme fetch is held until the test answers
 * its theme; `painted` lists the themes the page drew, in order. `aliases` replaces any of the
 * service's other imports. A page given the `store` of another one is a second window of the same
 * browser, or that page after a reload; the newest page answers the fetches of all of them.
 */
export const themePage = async (aliases = {}, store = new MemoryStorage()) => {
  const fetches = [];
  const answers = new Map();
  globalThis.__themeStore = store;
  globalThis.fetch = (url) => {
    const id = String(url).split('/themes/').at(-1).split('?')[0];
    if (answers.has(id)) return Promise.resolve(themeAnswer(id, answers.get(id)));
    const answer = deferred();
    fetches.push({ id, answer });
    return answer.promise;
  };
  const themeService = await loadThemeService({
    '@utils/storage': moduleUrl(
      `// load ${++loads}
      const store = globalThis.__themeStore;
      export const storage = {
        getItem: (k) => store.getItem(k),
        setItem: (k, v) => store.setItem(k, v),
        removeItem: (k) => store.removeItem(k)
      };`
    ),
    '@utils/constants': moduleUrl(
      `export const APP_EVENTS = {
        SHOW_TOAST: 'show-toast',
        PREFERENCE_CHANGED: 'preference-changed',
        PREFERENCES_RESET: 'preferences-reset',
        THEME_CHANGE: 'themechange',
        THEME_PREVIEW_CHANGE: 'themepreviewchange',
        THEMES_CHANGED: 'themes-changed'
      };
      export const PREVIEW_THEME_ID = 'theme-draft-preview';`
    ),
    toml: moduleUrl('export const parse = (text) => JSON.parse(text);'),
    ...aliases
  });
  const painted = [];
  themeService.applyTheme = (theme, options) => {
    themeService.currentTheme = theme;
    painted.push(theme.meta.id);
    if (options?.persist !== false) store.setItem(SELECTED_THEME, theme.meta.id);
  };
  // From here on the server answers theme `id` with `status`: a fetch already out gets it now, and
  // one the page sends later, or never, is answered when it is sent.
  const answerFetch = (id, status) => {
    answers.set(id, status);
    for (const held of fetches.filter((entry) => entry.id === id)) {
      held.answer.resolve(themeAnswer(id, status));
    }
  };
  return { themeService, store, painted, answerFetch };
};

/**
 * ThemeManager on `hooks` with the stand-ins every theme page test draws it with; `bindings` give
 * each test's theme service, preference save, notifications and preview, and replace any stand-in.
 */
export const themeManagerOn = (hooks, bindings) =>
  make(
    MANAGER,
    'ThemeManager',
    withStubs(MANAGER, {
      React: { ...React, ...hooks },
      ...hooks,
      AccordionSection: passThrough,
      SectionHeaderActions: passThrough,
      colorGroups: [],
      authService: { authMode: 'authenticated' },
      useManagerLoading: make(MANAGER_LOADING, 'useManagerLoading', hooks),
      useRefusedSave: make('src/hooks/useRefusedSave.ts', 'useRefusedSave', {
        ...hooks,
        ApiError
      }),
      toTheme,
      uploadBody: make('src/components/features/management/theme/uploadBody.ts', 'uploadBody', {}),
      useTranslation: () => ({ t: (key) => key }),
      useNotifySuccess: () => ({ notifySuccess: () => undefined }),
      useSessionPreferences: () => ({
        currentPreferences: { selectedTheme: 'dark-default' },
        setOptimisticPreference: () => undefined
      }),
      useSignalR: () => ({ on: () => undefined, off: () => undefined, isConnected: true }),
      useReconnectRefetch: () => undefined,
      useAccordionGroupItem: () => undefined,
      useHeldValue: make('src/hooks/useHeldValue.ts', 'useHeldValue', hooks),
      changeFailure,
      failedWith,
      getErrorMessage: (error) => (error instanceof Error ? error.message : String(error)),
      isTimeoutError,
      isUnansweredError,
      assertOkOrGone,
      ApiError,
      SAVE_TIMEOUT_MS,
      ...bindings
    })
  );

const SLIDER_FILE = 'src/components/features/management/theme/ThemeSlider.tsx';
const RANGE_FILE = 'src/components/ui/Slider.tsx';

// The shipped range input, so a test sends its events to the element the browser sends them to.
const Slider = make(RANGE_FILE, 'Slider', { React });

export const SLIDER_STOPS = ['dark-default', 'slate-mid', 'light-default'].map(customTheme);

/** A touch pointer event as the browser hands it to a React handler. */
export const touch = (value) => ({
  pointerType: 'touch',
  isPrimary: true,
  pointerId: 1,
  target: { value: String(value) },
  currentTarget: { value: String(value) },
  preventDefault: () => undefined,
  stopPropagation: () => undefined
});

/**
 * The theme slider over `SLIDER_STOPS` resting on `activeId`, drawn with the shipped Slider and
 * reduced motion on; `bindings` replace any stand-in. Every save answers at once and is listed in
 * `commits` (a test may replace `props.onCommit` and `props.onScrub`); `input()` draws it once and
 * returns the stop under the thumb, the thumb's value, the range input's handlers (`on`), the props
 * the slider hands its Slider (`slider`) and every drawn element (`elements`); `drawn()` draws it and
 * returns every element.
 */
export const mountThemeSlider = (activeId, bindings = {}) => {
  const commits = [];
  const { draw, unmount } = mount(SLIDER_FILE, 'ThemeSlider', {
    useId: () => 'theme-slider-heading',
    useTranslation: () => ({ t: (key) => key }),
    Slider,
    prefersReducedMotion: () => true,
    ...bindings
  });
  const props = {
    stops: SLIDER_STOPS,
    activeThemeId: activeId,
    activeTheme: SLIDER_STOPS.find((stop) => stop.meta.id === activeId),
    disabled: false,
    onScrub: () => undefined,
    onCommit: async (themeId) => {
      commits.push(themeId);
      return true;
    }
  };
  const drawn = () => elementsIn(draw(props));
  // The drawn range input: the Slider element ThemeSlider draws, drawn by the shipped Slider.
  const input = () => {
    const elements = drawn();
    const slider = elements.find((el) => el.type === Slider);
    assert.ok(slider, 'ThemeSlider must draw the range slider');
    const element = Slider(slider.props);
    assert.equal(element.type, 'input', 'the slider draws a range input');
    return {
      thumb: SLIDER_STOPS[Math.round(slider.props.value)].meta.id,
      value: slider.props.value,
      on: element.props,
      slider: slider.props,
      elements
    };
  };
  const settle = async () => {
    input();
    await turns(2);
    return input();
  };
  return { props, commits, input, drawn, settle, unmount };
};

const BANNER = 'src/components/ui/ThemePreviewBanner.tsx';
const CREATE_MODAL = 'src/components/modals/theme/CreateThemeModal.tsx';
const EDIT_MODAL = 'src/components/modals/theme/EditThemeModal.tsx';

const PREVIEW_THEME_ID = declaredValue('src/utils/constants.ts', 'PREVIEW_THEME_ID');
const { toPreviewTheme, toTheme } = await import(
  await compileTree('../src/components/modals/theme/constants.ts')
);
const { isTimeoutError } = await import(
  await compileTree('../src/utils/error.ts', {
    '@/i18n': moduleUrl('export default { t: (key) => key };')
  })
);
const SAVE_TIMEOUT_MS = declaredValue('src/utils/saveQueue.ts', 'SAVE_TIMEOUT_MS');
export { PREVIEW_THEME_ID };

// The window is Node's own EventTarget and the events Node's own Event and CustomEvent, so a
// listener the page adds hears what another window sends, as in the browser.
export const withBrowserGlobals = async (run) => {
  const shipped = {
    fetch: globalThis.fetch,
    window: globalThis.window,
    document: globalThis.document
  };
  try {
    return await run();
  } finally {
    delete globalThis.__themeStore;
    Object.assign(globalThis, shipped);
  }
};

export const cleanupModalIn = (tree) =>
  elementsIn(tree).find(
    (el) =>
      el.type?.name === 'ConfirmationModal' &&
      elementsIn(el.props.children).some(
        (child) =>
          child.type?.name === 'Trans' &&
          child.props.values?.name === 'modals.theme.delete.allCustomThemes'
      )
  );

/** Opens "Delete all custom themes" from the section's menu, in the elements of a drawn theme page. */
export const openDeleteAll = (elements) => {
  const menu = elements.find((el) => el.type?.name === 'SectionActionsMenu');
  elementsIn(menu.props.children(() => undefined))
    .find((el) => el.type?.name === 'ActionMenuDangerItem')
    .props.onClick();
};

export const mountManager = ({
  page,
  themes,
  selectedTheme,
  previewTheme = null,
  onSetPreference,
  onLoadThemes
}) => {
  const notified = [];
  const preferenceSaves = [];
  let reloads = 0;
  let listReads = 0;
  let resyncs = 0;
  let serverSelected = selectedTheme;

  globalThis.window = Object.assign(new EventTarget(), {
    location: { reload: () => (reloads += 1) }
  });

  page.themeService.loadThemes = async () => {
    listReads += 1;
    if (onLoadThemes) return onLoadThemes(listReads);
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
      addNotification: (notice) => notified.push(notice.message)
    }),
    useErrorHandler: () => ({
      notifyError: (message, _error, options) => {
        if (!options?.silent) notified.push(message);
      }
    }),
    useSessionPreferences: () => ({
      currentPreferences: { selectedTheme: serverSelected },
      setOptimisticPreference: () => undefined,
      resyncPreferences: () => {
        resyncs += 1;
      }
    }),
    useThemePreview: () => previewTheme ?? page.themeService.getPreviewShownHere()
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
    getResyncs: () => resyncs,
    getServerSelected: () => serverSelected,
    unmount
  };
};

/** Management > Themes with the preference save of each Apply held until the test answers it. */
export const mountThemeManager = (page) => {
  const saves = [];
  const { hooks, draw, unmount } = hookStore();
  const Manager = themeManagerOn(hooks, {
    themeService: page.themeService,
    preferencesService: {
      setPreference: () => {
        const save = deferred();
        saves.push(save);
        return save.promise;
      }
    },
    useNotifications: () => ({ addNotification: () => undefined }),
    useErrorHandler: () => ({ notifyError: () => undefined }),
    useThemePreview: () => page.themeService.getPreviewShownHere()
  });
  const drawn = () => elementsIn(draw(() => Manager({ isAdmin: true })));
  const card = (id) =>
    drawn().find((el) => el.type?.name === 'ThemeCard' && el.props.theme.meta.id === id);
  const slider = () => drawn().find((el) => el.type?.name === 'ThemeSlider');
  return { card, slider, saves, unmount };
};

/** The header's preview banner; its button stops the preview. */
export const bannerStop = (page) => {
  const { draw, unmount } = mount(BANNER, 'ThemePreviewBanner', {
    Tooltip: passThrough,
    themeService: page.themeService,
    useTranslation: () => ({ t: (key) => key }),
    useThemePreview: () => page.themeService.getPreviewShownHere(),
    useErrorHandler: () => ({ notifyError: () => undefined })
  });
  const button = elementsIn(draw({ iconOnly: false })).find((el) => el.type?.name === 'Button');
  return { stop: () => button.props.onClick(), unmount };
};

export const EDITORS = [
  {
    label: 'EditThemeModal',
    file: EDIT_MODAL,
    props: (opened, draft) => ({
      opened,
      onClose: () => undefined,
      onSave: () => undefined,
      isAdmin: true,
      editingTheme: customTheme('custom-saved'),
      editedTheme: draft,
      setEditedTheme: () => undefined,
      loading: false
    })
  },
  {
    label: 'CreateThemeModal',
    file: CREATE_MODAL,
    props: (opened, draft) => ({
      opened,
      onClose: () => undefined,
      onSave: () => undefined,
      isAdmin: true,
      newTheme: draft,
      setNewTheme: () => undefined,
      loading: false
    })
  }
];

/** A theme editor on `themeService`, drawn from its shipped file; `bindings` replace any stand-in. */
export const mountEditorView = (file, name, { themeService }, bindings = {}) =>
  mount(file, name, {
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
    useErrorHandler: () => ({ notifyError: () => undefined }),
    ...bindings
  });

/** The props of the dialog `name` in the drawn theme manager. */
export const dialogIn = (manager, name) =>
  manager.drawn().find((el) => el.type?.name === name).props;

/**
 * A theme editor opened on the custom theme `custom-saved`, its draft previewed, with the theme
 * service listening for other windows' theme choices. `close` closes it, which sends the restore.
 * Given an `opened` page, the editor opens on what that page shows.
 */
export const openEditorOnDraft = async (editor, opened = null) => {
  let page = opened;
  if (!page) {
    globalThis.window = new EventTarget();
    page = await themePage();
    page.themeService.setupPreferenceListeners();
    page.themeService.currentTheme = customTheme('custom-saved');
    page.store.setItem(SELECTED_THEME, 'custom-saved');
  }
  const timers = heldTimers();
  const { draw, unmount } = mountEditorView(editor.file, editor.label, page, {
    setTimeout: timers.setTimeout,
    clearTimeout: timers.clearTimeout
  });
  const draft = {
    name: 'Draft',
    description: '',
    author: '',
    version: '1.0.0',
    isDark: true,
    customCSS: '',
    primaryColor: '#112233'
  };
  const edited = { ...draft, primaryColor: '#ff0055' };
  draw(editor.props(true, draft));
  draw(editor.props(true, edited));
  timers.fireAll();
  assert.equal(page.painted.at(-1), toPreviewTheme(edited).meta.id, 'the draft must be previewed');
  const close = async () => {
    draw(editor.props(false, edited));
    await turns(2);
  };
  return { page, close, unmount };
};
